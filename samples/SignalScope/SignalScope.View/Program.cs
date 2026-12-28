// 2026-12-28, 1.0
// 示例：SignalScope 显示端（打开方）。
// 做什么：打开段 → 演示打开方限制（批次租用 NoPage）→ 申请持久片 → 收帧零拷贝读并画波形 →
//         回消费回执 → 第 3 帧把测量结果写入自己的持久片记录并让源端确认 → 调增益 → 关停。
// 设计取舍：
//   - 打开方 AutoGrow 恒为 false 且没有临时片，批次内租用必然 NoPage；写入改用持久片 + 手动租还。
//   - 持久片不参与 TryCompact：压缩后 OwnedRegionCount 不变。

using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Threading;
using Synchrotron;

namespace SignalScope.View;

internal static class Program
{
	private const string DefaultSegmentName = "synchrotron.signalscope.demo";
	private const int OpenRetryMilliseconds = 20_000;
	private const int SessionMilliseconds = 20_000;
	private const int ReplyWaitMilliseconds = 3_000;
	private const int FrameLimit = 30;
	private const int SparkColumns = 32;
	private const int RingBytes = 16384;
	private const int RegionBytes = 32768;
	private const int MeasurementFrame = 3;
	private const int GainFrame = 12;
	private const int RequestedGain = 150;

	private static readonly string[] Levels = ["▁", "▂", "▃", "▄", "▅", "▆", "▇", "█"];

	private static int _failures;

	private static void Check(bool condition, string what)
	{
		if (!condition)
		{
			Console.WriteLine($"[view] FAIL {what}");
			_failures++;
		}
	}

	private static void CheckStatus(SynStatus actual, SynStatus want, string what)
	{
		if (actual != want)
		{
			Console.WriteLine($"[view] FAIL {what}: got {actual} want {want}");
			_failures++;
		}
	}

	private static string ParseName(string[] args)
	{
		string name = DefaultSegmentName;
		for (int i = 0; i < args.Length; i++)
		{
			if (args[i] == "--name" && i + 1 < args.Length)
				name = args[++i];
		}
		return name;
	}

	private static int Main(string[] args)
	{
		Console.OutputEncoding = Encoding.UTF8;
		string name = ParseName(args);

		ChannelOptions options = new()
		{
			RingBytes = RingBytes,
			RegionBytes = RegionBytes,
		};

		SynStatus status = OpenWithRetry(name, options, out RingChannel? channel);
		if (status != SynStatus.Ok || channel is null)
		{
			Console.Error.WriteLine($"[view] open failed: {status}");
			return 3;
		}

		int session;
		using (channel)
		{
			Console.WriteLine($"[view] connected pid={Environment.ProcessId} name={name} role={channel.Role}");
			PrintProperties(channel, "initial");
			session = RunSession(channel);
		}

		if (session != 0)
			return session;
		if (_failures > 0)
		{
			Console.WriteLine($"[view] FAILED {_failures} check(s)");
			return 1;
		}

		Console.WriteLine("[view] all checks passed");
		return 0;
	}

	/// <summary>打开段；段尚不存在或创建方未就绪（NotFound）时重试。</summary>
	/// <param name="name">段名。</param>
	/// <param name="options">本地预期参数。</param>
	/// <param name="channel">打开成功的段实例。</param>
	/// <returns>最终状态码。</returns>
	private static SynStatus OpenWithRetry(string name, ChannelOptions options, out RingChannel? channel)
	{
		Stopwatch watch = Stopwatch.StartNew();
		SynStatus status;
		while (true)
		{
			status = RingChannel.TryOpen(name, options, out channel);
			if (status == SynStatus.Ok)
				return status;

			// 仅 NotFound 可重试（段还没建或尚未就绪）；BadState 表示已有打开方认领，直接失败。
			if (status != SynStatus.NotFound)
				return status;
			if (watch.ElapsedMilliseconds >= OpenRetryMilliseconds)
				return status;

			Thread.Sleep(100);
		}
	}

	/// <summary>一次会话：自动剧本（演示 NoPage → 持久片写测量 → 读帧 → 调增益 → 关停）。</summary>
	/// <param name="channel">段实例。</param>
	/// <returns>退出码（0 正常）。</returns>
	private static int RunSession(RingChannel channel)
	{
		// 打开方没有临时片且 AutoGrow 恒为 false：批次内租用返回 NoPage。
		SynStatus status = channel.TryBeginBatch(out RecordBatch probeBatch);
		CheckStatus(status, SynStatus.Ok, "begin batch");
		if (status == SynStatus.Ok)
		{
			SynStatus rentStatus = channel.TryRent(probeBatch, 64, out _, out _);
			CheckStatus(rentStatus, SynStatus.NoPage, "opener batch rent is NoPage");
			CheckStatus(channel.TryReleaseBatch(probeBatch), SynStatus.Ok, "release empty batch");
			Console.WriteLine("[view] opener has no temp region and AutoGrow is false: batch rent -> NoPage (expected)");
		}

		CheckStatus(channel.TryAddPersistentRegion(), SynStatus.Ok, "add persistent region");
		Check(channel.OwnedRegionCount == 1, "opener owns one persistent region");

		Stopwatch watch = Stopwatch.StartNew();
		int frames = 0;
		bool measurementSent = false;
		bool measurementDone = false;
		bool gainSent = false;
		bool shutdownSent = false;
		bool shutdownAcknowledged = false;
		long shutdownDeadline = 0;
		RecordRef measurementRecord = default;
		float rmsA = 0;
		float rmsB = 0;
		float peakA = 0;
		float peakB = 0;

		while (!shutdownAcknowledged)
		{
			long elapsed = watch.ElapsedMilliseconds;
			if (shutdownSent && elapsed > shutdownDeadline)
			{
				Console.Error.WriteLine("[view] shutdown reply timeout");
				return 5;
			}

			if (!shutdownSent && (frames >= FrameLimit || elapsed > SessionMilliseconds))
			{
				if (!Send(channel, Opcodes.Shutdown, ReadOnlySpan<byte>.Empty))
					return 5;

				shutdownSent = true;
				shutdownDeadline = elapsed + ReplyWaitMilliseconds;
				Console.WriteLine("[view] requested shutdown");
			}

			while (channel.TryReadCommand(out Command command) == SynStatus.Ok)
			{
				switch (command.Opcode)
				{
					case Opcodes.FrameReady:
					{
						if (!Protocol.TryDecodeFrameReady(command.Payload, out int sequence, out RecordRef a, out RecordRef b))
						{
							Check(false, "frame payload length");
							break;
						}

						Check(sequence == frames, "frame sequence order");
						if (!ReadChannel(channel, a, out string sparkA, out float frameRmsA, out float framePeakA))
							break;
						if (!ReadChannel(channel, b, out string sparkB, out float frameRmsB, out float framePeakB))
							break;

						frames++;
						rmsA = frameRmsA;
						rmsB = frameRmsB;
						peakA = framePeakA;
						peakB = framePeakB;
						Console.WriteLine(
							$"[view] frame {frames:D3} A {sparkA} B {sparkB} " +
							$"rmsA={rmsA:F2} rmsB={rmsB:F2} peakA={peakA:F2} peakB={peakB:F2}");

						// 读完立即回执：记录属于源端，只有它收到回执后才能整批回收。
						if (!Send(channel, Opcodes.FrameConsumed, Protocol.EncodeInt32(sequence)))
							return 5;

						if (!measurementSent && frames >= MeasurementFrame)
						{
							if (SendMeasurement(channel, frames, rmsA, rmsB, peakA, peakB, out measurementRecord))
								measurementSent = true;
						}
						else if (!gainSent && frames >= GainFrame)
						{
							if (!Send(channel, Opcodes.SetGain, Protocol.EncodeInt32(RequestedGain)))
								return 5;
							gainSent = true;
							Console.WriteLine($"[view] requested gain {RequestedGain}%");
						}
						break;
					}

					case Opcodes.Reply:
					{
						long value = Protocol.DecodeReply(command.Payload);
						if (shutdownSent)
						{
							Console.WriteLine($"[view] shutdown acknowledged ({value})");
							shutdownAcknowledged = true;
						}
						else if (measurementSent && !measurementDone)
						{
							HandleMeasurementAck(channel, measurementRecord);
							measurementDone = true;
						}
						break;
					}

					default:
						Console.WriteLine($"[view] ignore unknown opcode={command.Opcode}");
						break;
				}

				if (shutdownAcknowledged)
					break;
			}

			Thread.Sleep(1);
		}

		PrintProperties(channel, "final");
		Console.WriteLine($"[view] session finished: {frames} frames");
		return 0;
	}

	/// <summary>在自己的持久片里手动租一条记录写测量结果并发给源端。</summary>
	/// <param name="channel">段实例。</param>
	/// <param name="framesSeen">已读帧数。</param>
	/// <param name="rmsA">通道 A 均方根。</param>
	/// <param name="rmsB">通道 B 均方根。</param>
	/// <param name="peakA">通道 A 峰值。</param>
	/// <param name="peakB">通道 B 峰值。</param>
	/// <param name="record">测量记录引用。</param>
	/// <returns>成功发出返回 true。</returns>
	private static bool SendMeasurement(
		RingChannel channel,
		int framesSeen,
		float rmsA,
		float rmsB,
		float peakA,
		float peakB,
		out RecordRef record)
	{
		SynStatus status = channel.TryRent(Protocol.MeasurementBytes, out record, out RecordView view);
		if (status != SynStatus.Ok)
		{
			CheckStatus(status, SynStatus.Ok, "rent measurement record");
			return false;
		}

		Check(view.Length == Protocol.MeasurementBytes, "measurement view length");
		byte[] payload = Protocol.EncodeMeasurement(framesSeen, rmsA, rmsB, peakA, peakB);
		payload.AsSpan().CopyTo(view.AsWritableSpan());

		if (!Send(channel, Opcodes.MeasurementReady, Protocol.EncodeRecordRef(record)))
			return false;

		Console.WriteLine($"[view] measurement record written: {record.RegionIndex}:{record.Offset} len={record.Length}");
		return true;
	}

	/// <summary>源端确认测量记录后：手动归还、验证失效引用、压缩且持久片保留。</summary>
	/// <param name="channel">段实例。</param>
	/// <param name="record">测量记录引用。</param>
	private static void HandleMeasurementAck(RingChannel channel, in RecordRef record)
	{
		Console.WriteLine("[view] source acknowledged measurement record");
		Check(!record.IsEmpty, "measurement record not empty");
		CheckStatus(channel.TryReleaseRecord(record), SynStatus.Ok, "release measurement record");
		CheckStatus(channel.TryReleaseRecord(record), SynStatus.BadState, "release measurement record twice is BadState");
		CheckStatus(channel.TryGetRecord(record, out _), SynStatus.BadState, "get released measurement is BadState");
		CheckStatus(channel.TryCompact(), SynStatus.Ok, "compact after measurement");
		Console.WriteLine($"[view] after compact: owned={channel.OwnedRegionCount} allocated={channel.AllocatedBytes}");
		Check(channel.OwnedRegionCount == 1, "persistent region survives compact");
	}

	/// <summary>零拷贝读取一条通道记录，计算统计量并生成 ASCII 波形。</summary>
	/// <param name="channel">段实例。</param>
	/// <param name="record">通道记录引用。</param>
	/// <param name="spark">波形字符串。</param>
	/// <param name="rms">均方根。</param>
	/// <param name="peak">峰值绝对值。</param>
	/// <returns>成功返回 true。</returns>
	private static bool ReadChannel(
		RingChannel channel,
		in RecordRef record,
		out string spark,
		out float rms,
		out float peak)
	{
		spark = string.Empty;
		rms = 0;
		peak = 0;

		SynStatus status = channel.TryGetRecord(record, out RecordView view);
		if (status != SynStatus.Ok)
		{
			CheckStatus(status, SynStatus.Ok, "get frame record");
			return false;
		}

		ReadOnlySpan<byte> span = view.AsSpan();
		if (span.Length != Protocol.ChannelBytes)
		{
			Check(false, "channel bytes");
			return false;
		}

		double sumSquares = 0;
		double maxAbs = 0;
		for (int i = 0; i < Protocol.SamplesPerChannel; i++)
		{
			float value = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(i * sizeof(float), sizeof(float)));
			sumSquares += value * value;
			maxAbs = Math.Max(maxAbs, Math.Abs(value));
		}

		StringBuilder line = new(SparkColumns);
		for (int column = 0; column < SparkColumns; column++)
		{
			int from = column * Protocol.SamplesPerChannel / SparkColumns;
			int to = Math.Max(from + 1, (column + 1) * Protocol.SamplesPerChannel / SparkColumns);
			double columnPeak = 0;
			for (int i = from; i < to && i < Protocol.SamplesPerChannel; i++)
			{
				float value = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(i * sizeof(float), sizeof(float)));
				columnPeak = Math.Max(columnPeak, Math.Abs(value));
			}

			int level = Math.Clamp((int)Math.Round(columnPeak * (Levels.Length - 1) / 1.5), 0, Levels.Length - 1);
			line.Append(Levels[level]);
		}

		spark = line.ToString();
		rms = (float)Math.Sqrt(sumSquares / Protocol.SamplesPerChannel);
		peak = (float)maxAbs;
		return true;
	}

	/// <summary>发一条指令并检查返回码。</summary>
	/// <param name="channel">段实例。</param>
	/// <param name="opcode">操作码。</param>
	/// <param name="payload">载荷。</param>
	/// <returns>写入成功返回 true。</returns>
	private static bool Send(RingChannel channel, uint opcode, ReadOnlySpan<byte> payload)
	{
		SynStatus status = channel.TryWriteCommand(opcode, payload);
		if (status == SynStatus.Ok)
			return true;

		CheckStatus(status, SynStatus.Ok, "write command");
		return false;
	}

	/// <summary>打印全部公开属性。</summary>
	/// <param name="channel">段实例。</param>
	/// <param name="tag">标签。</param>
	private static void PrintProperties(RingChannel channel, string tag)
	{
		Console.WriteLine(
			$"[view] {tag} role={channel.Role} alive={(channel.Alive ? 1 : 0)} mapped={channel.MappedRegionCount} " +
			$"ring={channel.RingBytes} openerPid={channel.OpenerPid}");
		Console.WriteLine(
			$"[view] {tag} maxTotal={channel.MaxTotalBytes} allocated={channel.AllocatedBytes} owned={channel.OwnedRegionCount}");
		Console.WriteLine(
			$"[view] {tag} writeFree={channel.WriteFreeBytes} writePending={channel.WritePendingBytes} " +
			$"readPending={channel.ReadPendingBytes} maxPayload={channel.MaxPayloadBytes}");
		ChannelOptions options = channel.Options;
		Console.WriteLine(
			$"[view] {tag} options ring={options.RingBytes} region={options.RegionBytes} " +
			$"mainData={options.MainDataBytes} autoGrow={(options.AutoGrow ? 1 : 0)} maxTotal={options.MaxTotalBytes}");
	}
}
