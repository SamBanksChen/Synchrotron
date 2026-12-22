// 2026-12-11, 1.0
// 示例：遥测监视器（打开方）。
// 做什么：打开段并认领 → 收帧后零拷贝读取数据页 → 在控制台画波形 →
//         向创建方申请数据页、写入自己的配置记录 → 调采样周期 → 关停。
// 设计取舍：
//   - 打开失败（段还没建好）自动重试，不要求服务端先启动。
//   - 打开方不能分配页，必须申请 + TryRegisterOwnPages（API §4.7）。
//   - 等待循环检查 IsResetPending，服务端退出则用 TryPollPeer 提前收尾。

using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Threading;
using Synchrotron;
using Telemetry;

namespace Telemetry.Client;

internal static class Program
{
	private const string SegmentName = "synchrotron.telemetry.demo";
	private const int OpenRetryMilliseconds = 20_000;
	private const int SessionMilliseconds = 20_000;
	private const int ReplyWaitMilliseconds = 3_000;
	private const int FrameLimit = 30;
	private const int SparkColumns = 48;
	private const int RequestedPages = 2;

	private static readonly string[] Levels = ["▁", "▂", "▃", "▄", "▅", "▆", "▇", "█"];

	private static int Main()
	{
		Console.OutputEncoding = Encoding.UTF8;
		Console.WriteLine("[client] Synchrotron 遥测监视器（打开方）");
		Console.WriteLine($"[client] 段名 {SegmentName}，等待服务端最多 {OpenRetryMilliseconds / 1000} 秒");

		ChannelOptions options = new()
		{
			PageBytes = 4096,
			RingPageCount = 4,
			InitialRegionCount = 1,
			MaxRegionCount = 64,
		};

		SynStatus status = OpenWithRetry(options, out RingChannel? channel);
		if (status != SynStatus.Ok || channel is null)
		{
			Console.Error.WriteLine($"[client] 打开段失败：{status}");
			return 3;
		}

		using (channel)
		{
			// PeerPid 是「对端认领的位置」，在打开方这一侧就是本进程自己；
			// 想知道创建方是谁要看 CreatorPid（API §4.3）。
			Console.WriteLine($"[client] 已连接 pid={Environment.ProcessId}，服务端 pid={channel.CreatorPid}，epoch={channel.Epoch}");
			return RunSession(channel);
		}
	}

	/// <summary>打开段；段尚未创建或创建方还没发布 Ready 时重试。</summary>
	/// <param name="options">期望参数。</param>
	/// <param name="channel">打开成功的段。</param>
	/// <returns>最终状态码。</returns>
	private static SynStatus OpenWithRetry(ChannelOptions options, out RingChannel? channel)
	{
		Stopwatch watch = Stopwatch.StartNew();
		SynStatus status;

		while (true)
		{
			status = RingChannel.TryOpen(SegmentName, options, out channel);
			if (status == SynStatus.Ok)
				return status;

			// API §4.2：NotFound = 段还没建；BadState = 主片尚未 Ready 或对端位置已被占用。
			if (status is not (SynStatus.NotFound or SynStatus.BadState))
				return status;

			if (watch.ElapsedMilliseconds > OpenRetryMilliseconds)
				return status;

			Thread.Sleep(100);
		}
	}

	/// <summary>一次会话：自动剧本（收帧 → 申请页 → 写配置 → 调周期 → 关停）。</summary>
	/// <param name="channel">段实例。</param>
	/// <returns>退出码。</returns>
	private static int RunSession(RingChannel channel)
	{
		Ring writeRing = channel.WriteRing;
		Ring readRing = channel.ReadRing;
		Stopwatch watch = Stopwatch.StartNew();

		int frames = 0;
		bool bufferRequested = false;
		bool configSent = false;
		bool periodSent = false;
		bool shutdownSent = false;
		long shutdownDeadline = 0;
		(uint RegionIndex, uint FirstPage, int Count) grant = default;
		RecordRef? pendingConfigRecord = null;

		while (true)
		{
			long elapsed = watch.ElapsedMilliseconds;
			if (shutdownSent && elapsed > shutdownDeadline)
			{
				Console.Error.WriteLine("[client] 等待关停回执超时");
				return 5;
			}

			if (!shutdownSent && (frames >= FrameLimit || elapsed > SessionMilliseconds))
			{
				// 自动剧本收尾：发关停，等服务端回执。
				if (!Send(channel, writeRing, Opcodes.Shutdown, ReadOnlySpan<byte>.Empty))
					return 5;

				shutdownSent = true;
				shutdownDeadline = elapsed + ReplyWaitMilliseconds;
				Console.WriteLine("[client] 已请求服务端关停");
			}

			SyncEpochIfNeeded(channel);

			// 剧本第 1 步：收够 3 帧后申请数据页（打开方无页可写）。
			if (!bufferRequested && frames >= 3)
			{
				if (Send(channel, writeRing, Opcodes.RequestBuffer, Protocol.EncodeInt32(RequestedPages)))
				{
					bufferRequested = true;
					Console.WriteLine($"[client] 向服务端申请 {RequestedPages} 页数据页");
				}
			}

			// 剧本第 2 步：拿到页后登记，再用自己的页写配置记录。
			if (!shutdownSent && !configSent && grant.Count > 0)
			{
				// API §4.7：打开方只能登记创建方授予的页。
				SynStatus register = channel.TryRegisterOwnPages(grant.RegionIndex, grant.FirstPage, grant.Count);
				if (register != SynStatus.Ok)
				{
					Console.Error.WriteLine($"[client] 登记页失败：{register}");
					return 5;
				}

				byte[] config = Protocol.EncodeConfig(channels: 4, window: 16, filter: 1, threshold: 120);
				SynStatus write = channel.TryWriteRecord(config, out RecordRef record);
				if (write != SynStatus.Ok)
				{
					Console.Error.WriteLine($"[client] 写配置记录失败：{write}");
					return 5;
				}

				if (!Send(channel, writeRing, Opcodes.ConfigWritten, Protocol.EncodeRecordRef(record)))
					return 5;

				pendingConfigRecord = record;
				configSent = true;
				Console.WriteLine($"[client] 配置记录已写入本进程的页（{record.RegionIndex}:{record.PageIndex}+{record.Offset}），等待服务端确认");
			}

			// 剧本第 3 步：收够 12 帧后把采样周期调快。
			if (!periodSent && frames >= 12)
			{
				if (Send(channel, writeRing, Opcodes.SetPeriod, Protocol.EncodeInt32(60)))
				{
					periodSent = true;
					Console.WriteLine("[client] 请求把采样周期改为 60 ms");
				}
			}

			// 收命令。
			while (channel.TryReadCommand(readRing, out Command command) == SynStatus.Ok)
			{
				switch (command.Opcode)
				{
					case Opcodes.FrameReady:
					{
						if (command.Payload.Length < Protocol.RecordRefBytes)
							break;

						RecordRef frameRecord = Protocol.DecodeRecordRef(command.Payload);
						if (!RenderFrame(channel, frameRecord, ++frames))
							break;

						// 读完立即回执：记录属于服务端，只有它收到回执后才能释放（API §4.8）。
						if (!Send(channel, writeRing, Opcodes.FrameConsumed, command.Payload))
							return 5;
						break;
					}

					case Opcodes.BufferGranted:
						if (Protocol.TryDecodeGrant(command.Payload, out uint regionIndex, out uint firstPage, out int count))
						{
							grant = (regionIndex, firstPage, count);
							Console.WriteLine($"[client] 服务端授予 {count} 页：片 {regionIndex} / 首页 {firstPage}");
						}
						break;

					case Opcodes.Reply:
						if (shutdownSent)
						{
							Console.WriteLine($"[client] 服务端确认关停（回执 {Protocol.DecodeReply(command.Payload)}）");
							return 0;
						}

						Console.WriteLine("[client] 服务端已接收配置");

						// 本进程自己的记录：服务端拿到副本后即可释放（API §4.8）。
						if (pendingConfigRecord is RecordRef configRecord)
						{
							SynStatus release = channel.TryReleaseRecord(configRecord);
							Console.WriteLine(release == SynStatus.Ok
								? "[client] 已释放配置记录占用的页"
								: $"[client] 释放配置记录失败：{release}");
							pendingConfigRecord = null;
						}
						break;

					default:
						Console.WriteLine($"[client] 忽略未约定的 opcode={command.Opcode}");
						break;
				}
			}

			if (channel.TryPollPeer(out bool peerExited) == SynStatus.Ok && peerExited)
			{
				Console.Error.WriteLine("[client] 服务端已退出");
				return 6;
			}

			Thread.Sleep(1);
		}
	}

	/// <summary>收到一帧：零拷贝读记录，计算统计量并画波形。</summary>
	/// <param name="channel">段实例。</param>
	/// <param name="record">帧记录引用。</param>
	/// <param name="index">第几帧（从 1 开始）。</param>
	/// <returns>成功渲染返回 true。</returns>
	private static bool RenderFrame(RingChannel channel, in RecordRef record, int index)
	{
		// API §4.8：TryGetRecord 只取视图，不拷贝。
		SynStatus status = channel.TryGetRecord(record, out RecordView view);
		if (status != SynStatus.Ok || !view.Alive)
		{
			Console.Error.WriteLine($"[client] 记录不可读：{status}");
			return false;
		}

		byte[]? copy = null;
		ReadOnlySpan<byte> span;
		if (view.IsContiguous)
		{
			span = view.AsSpan();
		}
		else
		{
			// API §8：跨页记录不能用 AsSpan，改用 ToArray/CopyTo/GetChunk。
			copy = view.ToArray();
			span = copy;
		}

		int samples = span.Length / sizeof(double);
		if (samples == 0)
			return false;

		double sumSquares = 0;
		double minimum = double.MaxValue;
		double maximum = double.MinValue;
		for (int i = 0; i < samples; i++)
		{
			double value = BinaryPrimitives.ReadDoubleLittleEndian(span.Slice(i * sizeof(double), sizeof(double)));
			sumSquares += value * value;
			minimum = Math.Min(minimum, value);
			maximum = Math.Max(maximum, value);
		}

		double rms = Math.Sqrt(sumSquares / samples);
		StringBuilder spark = new(SparkColumns);
		for (int column = 0; column < SparkColumns; column++)
		{
			int from = column * samples / SparkColumns;
			int to = Math.Max(from + 1, (column + 1) * samples / SparkColumns);
			double peak = 0;
			for (int i = from; i < to && i < samples; i++)
			{
				double value = BinaryPrimitives.ReadDoubleLittleEndian(span.Slice(i * sizeof(double), sizeof(double)));
				peak = Math.Max(peak, Math.Abs(value));
			}

			int level = Math.Clamp((int)Math.Round(peak * Levels.Length), 0, Levels.Length - 1);
			spark.Append(Levels[level]);
		}

		Console.WriteLine($"[client] 帧 {index:D3} {spark} rms={rms:F2} p2p={maximum - minimum:F2}");
		return true;
	}

	/// <summary>发一条指令并检查返回码。</summary>
	/// <param name="channel">段实例。</param>
	/// <param name="writeRing">客户端写环。</param>
	/// <param name="opcode">操作码。</param>
	/// <param name="payload">载荷。</param>
	/// <returns>写入成功返回 true。</returns>
	private static bool Send(RingChannel channel, Ring writeRing, uint opcode, ReadOnlySpan<byte> payload)
	{
		SynStatus status = channel.TryWriteCommand(writeRing, opcode, payload);
		if (status == SynStatus.Ok)
			return true;

		Console.Error.WriteLine($"[client] 发送 opcode={opcode} 失败：{status}");
		return false;
	}

	/// <summary>段被重置时同步本地状态，避免死等。</summary>
	/// <param name="channel">段实例。</param>
	private static void SyncEpochIfNeeded(RingChannel channel)
	{
		if (channel.IsResetPending)
			channel.TrySyncEpoch(out _);
	}
}
