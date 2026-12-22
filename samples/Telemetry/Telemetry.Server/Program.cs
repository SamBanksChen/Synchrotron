// 2026-12-11, 1.0
// 示例：遥测采集服务端（创建方）。
// 做什么：建段 → 等客户端 → 周期性生成传感器波形写入数据页 → 把记录引用发进环 →
//         响应客户端命令（调周期、申请页、提交配置、关停）。
// 设计取舍：
//   - 先启动谁都可以，服务端只等待对端认领，不关心客户端进程怎么启动。
//   - 环空间不足（Full）按设计错误处理：打印后结束，不做重试背压（API §4.5）。
//   - 所有等待循环都检查 IsResetPending 并 TrySyncEpoch（API §4.9）。

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using Synchrotron;
using Telemetry;

namespace Telemetry.Server;

internal static class Program
{
	private const string SegmentName = "synchrotron.telemetry.demo";
	private const int WaitPeerMilliseconds = 20_000;
	private const int SessionMilliseconds = 20_000;
	private const int PeerExitWaitMilliseconds = 3_000;
	private const int FrameLimit = 40;
	private const int FrameReportEvery = 5;

	private static int Main()
	{
		Console.OutputEncoding = Encoding.UTF8;
		Console.WriteLine("[server] Synchrotron 遥测采集服务端（创建方）");
		Console.WriteLine($"[server] 段名 {SegmentName}，等待客户端最多 {WaitPeerMilliseconds / 1000} 秒");

		ChannelOptions options = new()
		{
			PageBytes = 4096,
			RingPageCount = 4,
			InitialRegionCount = 1,
			MaxRegionCount = 64,
		};

		// API §4.1：创建失败只通过返回值表达，不抛异常。
		SynStatus status = RingChannel.TryCreate(SegmentName, options, out RingChannel? channel);
		if (status != SynStatus.Ok || channel is null)
		{
			Console.Error.WriteLine($"[server] 创建段失败：{status}（若已有同名服务端在运行，请先关闭它）");
			return 3;
		}

		using (channel)
		{
			Console.WriteLine($"[server] 段已创建 pid={Environment.ProcessId}，state={channel.State}，epoch={channel.Epoch}");

			if (!WaitForPeer(channel))
			{
				Console.Error.WriteLine("[server] 等待客户端超时");
				return 4;
			}

			Console.WriteLine($"[server] 客户端已连接 pid={channel.PeerPid}");
			bool peerExitedInSession = RunSession(channel);

			// API §4.9：创建方在检测到对端退出后会重置整段；这里把结果打印出来。
			bool exited = peerExitedInSession;
			if (!exited)
			{
				Stopwatch watch = Stopwatch.StartNew();
				while (watch.ElapsedMilliseconds < PeerExitWaitMilliseconds)
				{
					if (channel.TryPollPeer(out bool peerExited) == SynStatus.Ok && peerExited)
					{
						exited = true;
						break;
					}

					Thread.Sleep(5);
				}
			}

			Console.WriteLine(exited
				? $"[server] 检测到客户端退出，段已重置：epoch={channel.Epoch}，state={channel.State}"
				: "[server] 客户端仍在运行，服务端直接退出");
		}

		Console.WriteLine("[server] 完成");
		return 0;
	}

	/// <summary>等待客户端认领（握手）完成。</summary>
	/// <param name="channel">段实例。</param>
	/// <returns>对端已出现返回 true。</returns>
	private static bool WaitForPeer(RingChannel channel)
	{
		Stopwatch watch = Stopwatch.StartNew();
		while (watch.ElapsedMilliseconds < WaitPeerMilliseconds)
		{
			SyncEpochIfNeeded(channel);

			if (channel.IsPeerPresent)
				return true;

			Thread.Sleep(5);
		}

		return channel.IsPeerPresent;
	}

	/// <summary>一次会话：产帧、发帧、处理客户端命令。</summary>
	/// <param name="channel">段实例。</param>
	/// <returns>对端在会话期间退出返回 true。</returns>
	private static bool RunSession(RingChannel channel)
	{
		Ring writeRing = channel.WriteRing;
		Ring readRing = channel.ReadRing;
		byte[] frame = new byte[Protocol.FrameBytes];
		Random random = new Random(7);
		Stopwatch watch = Stopwatch.StartNew();
		long frameIndex = 0;
		long nextFrameAt = 0;
		int periodMilliseconds = 100;

		// 已发出、但客户端尚未确认消费的记录。客户端确认后才能释放（API §4.8）。
		List<RecordRef> outstanding = [];
		int released = 0;

		while (frameIndex < FrameLimit && watch.ElapsedMilliseconds < SessionMilliseconds)
		{
			SyncEpochIfNeeded(channel);

			// 先把对端命令清空；返回 true 表示收到关停。
			bool shutdown = false;
			while (channel.TryReadCommand(readRing, out Command command) == SynStatus.Ok)
			{
				if (HandleCommand(channel, writeRing, command, outstanding, ref released, ref periodMilliseconds))
				{
					shutdown = true;
					break;
				}
			}

			if (shutdown)
				break;

			if (watch.ElapsedMilliseconds >= nextFrameAt)
			{
				FillWaveform(frame, frameIndex, random);

				// API §4.8：创建方写记录时，库会在已有页里找位置，找不到就自动分配。
				SynStatus writeStatus = channel.TryWriteRecord(frame, out RecordRef record);
				if (writeStatus != SynStatus.Ok)
				{
					Console.Error.WriteLine($"[server] 写数据页失败：{writeStatus}（数据页可能已用完）");
					return false;
				}

				SynStatus sendStatus = channel.TryWriteCommand(writeRing, Opcodes.FrameReady, Protocol.EncodeRecordRef(record));
				if (sendStatus != SynStatus.Ok)
				{
					// API §4.5：Full 是设计错误信号，不是「稍后重试」。
					Console.Error.WriteLine($"[server] 发帧失败：{sendStatus}");
					return false;
				}

				if (frameIndex % FrameReportEvery == 0 || frameIndex == FrameLimit - 1)
				{
					Console.WriteLine(
						$"[server] 已发第 {frameIndex + 1} 帧（{Protocol.FrameSamples} 点 / {Protocol.FrameBytes} B，" +
						$"记录 {record.RegionIndex}:{record.PageIndex}+{record.Offset}） 写环余量 {channel.FreeBytes(writeRing)} B");
				}

				outstanding.Add(record);
				frameIndex++;
				nextFrameAt += periodMilliseconds;
			}

			// API §4.9：客户端提前退出时不要空等到时限。
			if (channel.TryPollPeer(out bool peerExited) == SynStatus.Ok && peerExited)
			{
				Console.WriteLine("[server] 客户端已退出，会话结束");
				return true;
			}

			Thread.Sleep(1);
		}

		// 收尾：客户端来不及回执的帧记录由创建方自己释放，避免页泄漏。
		if (outstanding.Count > 0)
		{
			foreach (RecordRef pending in outstanding)
				channel.TryReleaseRecord(pending);

			Console.WriteLine($"[server] 收尾释放 {outstanding.Count} 条未确认的记录");
			outstanding.Clear();
		}

		Console.WriteLine($"[server] 会话结束，共发送 {frameIndex} 帧，回收 {released} 条记录");
		return false;
	}

	/// <summary>处理一条客户端命令。</summary>
	/// <param name="channel">段实例。</param>
	/// <param name="writeRing">服务端写环（用于回执）。</param>
	/// <param name="command">收到的命令。</param>
	/// <param name="outstanding">已发出但尚未确认消费的记录。</param>
	/// <param name="released">已回收的记录数。</param>
	/// <param name="periodMilliseconds">当前采样周期。</param>
	/// <returns>收到关停返回 true。</returns>
	private static bool HandleCommand(
		RingChannel channel,
		Ring writeRing,
		in Command command,
		List<RecordRef> outstanding,
		ref int released,
		ref int periodMilliseconds)
	{
		switch (command.Opcode)
		{
			case Opcodes.SetPeriod:
				if (command.Payload.Length >= sizeof(int))
				{
					periodMilliseconds = Math.Clamp(Protocol.DecodeInt32(command.Payload), 10, 1000);
					Console.WriteLine($"[server] 客户端把采样周期改为 {periodMilliseconds} ms");
				}
				return false;

			case Opcodes.RequestBuffer:
			{
				int count = command.Payload.Length >= sizeof(int)
					? Math.Clamp(Protocol.DecodeInt32(command.Payload), 1, 8)
					: 1;

				// API §4.7：只有创建方能分配页；打开方要页必须走这条路。
				SynStatus grant = channel.TryGrantPages(count, PageKind.Data, PageOwner.Opener, out uint regionIndex, out uint firstPage);
				if (grant == SynStatus.Ok)
				{
					channel.TryWriteCommand(writeRing, Opcodes.BufferGranted, Protocol.EncodeGrant(regionIndex, firstPage, count));
					Console.WriteLine(
						$"[server] 授予客户端 {count} 页：片 {regionIndex} / 首页 {firstPage}" +
						"（从空闲池取出，登记后归属客户端；创建方不再写入该区间）");
				}
				else
				{
					Console.Error.WriteLine($"[server] 授予数据页失败：{grant}");
					WriteReply(channel, writeRing, -1);
				}
				return false;
			}

			case Opcodes.ConfigWritten:
			{
				if (command.Payload.Length < Protocol.RecordRefBytes)
					return false;

				RecordRef record = Protocol.DecodeRecordRef(command.Payload);
				SynStatus read = channel.TryGetRecord(record, out RecordView view);
				if (read != SynStatus.Ok || !view.Alive)
				{
					Console.Error.WriteLine($"[server] 读取客户端配置记录失败：{read}");
					WriteReply(channel, writeRing, -1);
					return false;
				}

				// 配置记录很小，直接拷贝一份解析即可；大记录应逐段遍历（API §8）。
				byte[] config = view.ToArray();
				if (config.Length >= Protocol.ConfigBytes)
				{
					Console.WriteLine(
						$"[server] 收到客户端配置：通道 {Protocol.DecodeInt32(config, 0)}，" +
						$"窗口 {Protocol.DecodeInt32(config, 4)}，" +
						$"滤波 {Protocol.DecodeInt32(config, 8)}，" +
						$"阈值 {Protocol.DecodeInt32(config, 12)}");
				}

				WriteReply(channel, writeRing, 1);
				return false;
			}

			case Opcodes.FrameConsumed:
			{
				// API §4.8：释放只应由记录的所有者（这里是创建方）执行。
				RecordRef record = Protocol.DecodeRecordRef(command.Payload);
				int index = outstanding.IndexOf(record);
				if (index < 0)
				{
					Console.Error.WriteLine("[server] 收到未知记录的消费回执，忽略");
					return false;
				}

				outstanding.RemoveAt(index);

				// 记录释放后，其页区间回到创建方的空闲池（若是分配水位线顶端则 pageNext 回退），
				// 下一帧很可能再次使用同一片页——这是栈式回收的正常结果。
				SynStatus release = channel.TryReleaseRecord(record);
				if (release == SynStatus.Ok)
				{
					released++;
					if (released == 1 || released % FrameReportEvery == 0)
					{
						Console.WriteLine(
							$"[server] 已回收 {released} 条帧记录（最近一条 {record.RegionIndex}:{record.PageIndex}+{record.Offset}）——" +
							"记录出池后 pageNext 回退，下一帧会在同一位置重新写入，这是栈式回收的设计行为");
					}
				}
				else
				{
					Console.Error.WriteLine($"[server] 释放帧记录失败：{release}");
				}

				return false;
			}

			case Opcodes.Shutdown:
				Console.WriteLine("[server] 收到关停请求，回执后结束会话");
				WriteReply(channel, writeRing, 1);
				return true;

			default:
				Console.WriteLine($"[server] 忽略未约定的 opcode={command.Opcode}");
				return false;
		}
	}

	/// <summary>写一条回执。</summary>
	/// <param name="channel">段实例。</param>
	/// <param name="writeRing">服务端写环。</param>
	/// <param name="value">回执值。</param>
	private static void WriteReply(RingChannel channel, Ring writeRing, long value)
	{
		SynStatus status = channel.TryWriteCommand(writeRing, Opcodes.Reply, Protocol.EncodeReply(value));
		if (status != SynStatus.Ok)
			Console.Error.WriteLine($"[server] 回执发送失败：{status}");
	}

	/// <summary>生成一帧模拟传感器波形（正弦 + 轻微的幅值起伏与噪声）。</summary>
	/// <param name="frame">帧缓冲区。</param>
	/// <param name="frameIndex">第几帧。</param>
	/// <param name="random">噪声源。</param>
	private static void FillWaveform(byte[] frame, long frameIndex, Random random)
	{
		double phase = frameIndex * 0.18;
		double envelope = 0.82 + 0.14 * Math.Sin(frameIndex * 0.11);

		for (int i = 0; i < Protocol.FrameSamples; i++)
		{
			double t = i / (double)Protocol.FrameSamples;
			double value = Math.Sin(2 * Math.PI * (t * 2 + phase)) * envelope;
			value += (random.NextDouble() - 0.5) * 0.04;
			BinaryPrimitives.WriteDoubleLittleEndian(frame.AsSpan(i * sizeof(double)), value);
		}
	}

	/// <summary>段被重置时同步本地状态，避免死等。</summary>
	/// <param name="channel">段实例。</param>
	private static void SyncEpochIfNeeded(RingChannel channel)
	{
		if (channel.IsResetPending)
			channel.TrySyncEpoch(out _);
	}
}
