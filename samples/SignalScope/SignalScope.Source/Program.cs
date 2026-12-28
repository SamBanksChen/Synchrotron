// 2026-12-28, 1.0
// 示例：SignalScope 信号源（创建方）。
// 做什么：建段 → 等显示端 → 周期性生成双通道波形（每帧一个批次、两条记录）写入数据页 →
//         把两个记录引用发进环 → 收到消费回执后整批回收 → 响应调增益、读取测量记录、关停 →
//         收尾做容量探针（MaxTotalBytes 顶到 Full）与压缩。
// 设计取舍：
//   - AutoGrow = true：无空洞时自动新增临时片，帧与帧之间复用同一片。
//   - 一次只在途一帧：收到 FrameConsumed 才回收批次并产生下一帧，演示批次整批回收（含幂等等待）。
//   - 对 View 写来的测量记录只做零拷贝读取，不碰对端片的所有权。

using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Threading;
using Synchrotron;

namespace SignalScope.Source;

internal static class Program
{
	private const string DefaultSegmentName = "synchrotron.signalscope.demo";
	private const int WaitPeerMilliseconds = 20_000;
	private const int SessionMilliseconds = 20_000;
	private const int FrameLimit = 40;
	private const int FramePeriodMilliseconds = 100;
	private const int ReportEvery = 5;
	private const int MaxProbeRents = 1000;

	// 段参数：两片总上限（32768 × 2 = 65536），供容量探针触发 Full。
	private const int RingBytes = 16384;
	private const int RegionBytes = 32768;
	private const ulong MaxTotalBytes = 65536;
	private const int ProbeRentBytes = 8192;

	private static int _failures;

	private static void Check(bool condition, string what)
	{
		if (!condition)
		{
			Console.WriteLine($"[source] FAIL {what}");
			_failures++;
		}
	}

	private static void CheckStatus(SynStatus actual, SynStatus want, string what)
	{
		if (actual != want)
		{
			Console.WriteLine($"[source] FAIL {what}: got {actual} want {want}");
			_failures++;
		}
	}

	private static void Fatal(string what, SynStatus status)
	{
		Console.Error.WriteLine($"[source] FATAL {what}: {status}");
		Environment.Exit(1);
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
			MaxTotalBytes = MaxTotalBytes,
			AutoGrow = true,
		};

		SynStatus status = RingChannel.TryCreate(name, options, out RingChannel? channel);
		if (status != SynStatus.Ok || channel is null)
		{
			Console.Error.WriteLine($"[source] create failed: {status}");
			return 3;
		}

		using (channel)
		{
			Console.WriteLine($"[source] segment created pid={Environment.ProcessId} name={name}");

			if (!WaitForPeer(channel))
			{
				Console.Error.WriteLine("[source] peer timeout");
				return 4;
			}

			Console.WriteLine($"[source] view connected pid={channel.OpenerPid}");
			PrintProperties(channel, "initial");

			int session = RunSession(channel);
			if (session != 0)
				return session;

			RunCapacityProbe(channel);
			PrintProperties(channel, "final");
		}

		if (_failures > 0)
		{
			Console.WriteLine($"[source] FAILED {_failures} check(s)");
			return 1;
		}

		Console.WriteLine("[source] all checks passed");
		return 0;
	}

	/// <summary>等待打开方认领（握手）：OpenerPid != 0。</summary>
	/// <param name="channel">段实例。</param>
	/// <returns>对端已出现返回 true。</returns>
	private static bool WaitForPeer(RingChannel channel)
	{
		Stopwatch watch = Stopwatch.StartNew();
		while (watch.ElapsedMilliseconds < WaitPeerMilliseconds)
		{
			if (channel.OpenerPid != 0)
				return true;
			Thread.Sleep(5);
		}

		return channel.OpenerPid != 0;
	}

	/// <summary>一次会话：产帧、发帧、处理显示端命令。</summary>
	/// <param name="channel">段实例。</param>
	/// <returns>退出码（0 正常）。</returns>
	private static int RunSession(RingChannel channel)
	{
		Stopwatch watch = Stopwatch.StartNew();
		long nextFrameAt = 0;
		int gainPercent = 100;
		int sequence = 0;
		bool frameOutstanding = false;
		RecordBatch outstandingBatch = default;
		bool idempotentChecked = false;
		int released = 0;
		bool shutdownReceived = false;

		while (watch.ElapsedMilliseconds < SessionMilliseconds && sequence < FrameLimit)
		{
			bool shutdown = false;
			while (channel.TryReadCommand(out Command command) == SynStatus.Ok)
			{
				switch (command.Opcode)
				{
					case Opcodes.FrameConsumed:
					{
						int ackSequence = Protocol.DecodeInt32(command.Payload);
						Check(frameOutstanding && ackSequence == sequence - 1, "frame consumed sequence");
						if (frameOutstanding)
						{
							CheckStatus(channel.TryReleaseBatch(outstandingBatch), SynStatus.Ok, "release batch");
							if (!idempotentChecked)
							{
								// 幂等：已释放的批次再释放一次仍返回 Ok。
								CheckStatus(channel.TryReleaseBatch(outstandingBatch), SynStatus.Ok, "release batch idempotent");
								idempotentChecked = true;
							}

							frameOutstanding = false;
							released++;
							if (released == 1 || released % ReportEvery == 0)
							{
								Console.WriteLine(
									$"[source] batch released ({released} frames), " +
									$"allocated={channel.AllocatedBytes} owned={channel.OwnedRegionCount}");
							}
						}
						break;
					}

					case Opcodes.SetGain:
						gainPercent = Math.Clamp(Protocol.DecodeInt32(command.Payload), 10, 400);
						Console.WriteLine($"[source] gain set to {gainPercent}%");
						break;

					case Opcodes.MeasurementReady:
						if (Protocol.TryDecodeRecordRef(command.Payload, out RecordRef measurement))
							HandleMeasurement(channel, measurement);
						else
							Check(false, "measurement payload length");
						WriteReply(channel, 1);
						break;

					case Opcodes.Shutdown:
						Console.WriteLine("[source] shutdown requested");
						WriteReply(channel, 1);
						shutdown = true;
						shutdownReceived = true;
						break;

					default:
						Console.WriteLine($"[source] ignore unknown opcode={command.Opcode}");
						break;
				}

				if (shutdown)
					break;
			}

			if (shutdown)
				break;

			if (!frameOutstanding && watch.ElapsedMilliseconds >= nextFrameAt)
			{
				outstandingBatch = SendFrame(channel, sequence, gainPercent);
				frameOutstanding = true;
				sequence++;
				nextFrameAt = watch.ElapsedMilliseconds + FramePeriodMilliseconds;
			}

			Thread.Sleep(1);
		}

		if (frameOutstanding)
		{
			Console.WriteLine("[source] release outstanding batch at session end");
			channel.TryReleaseBatch(outstandingBatch);
		}

		if (!shutdownReceived)
		{
			Console.Error.WriteLine("[source] view did not request shutdown in time");
			return 5;
		}

		Console.WriteLine($"[source] session finished: {sequence} frames sent, {released} batches released");
		return 0;
	}

	/// <summary>取一个批次、在其中租用两条通道记录、写波形并发出 FrameReady。</summary>
	/// <param name="channel">段实例。</param>
	/// <param name="sequence">帧序号。</param>
	/// <param name="gainPercent">增益百分比。</param>
	/// <returns>本次帧的批次句柄。</returns>
	private static RecordBatch SendFrame(RingChannel channel, int sequence, int gainPercent)
	{
		SynStatus status = channel.TryBeginBatch(out RecordBatch batch);
		if (status != SynStatus.Ok)
			Fatal("begin batch", status);

		status = channel.TryRent(batch, Protocol.ChannelBytes, out RecordRef a, out RecordView viewA);
		if (status != SynStatus.Ok)
			Fatal("rent channel A", status);

		status = channel.TryRent(batch, Protocol.ChannelBytes, out RecordRef b, out RecordView viewB);
		if (status != SynStatus.Ok)
			Fatal("rent channel B", status);

		Check(viewA.Length == Protocol.ChannelBytes && viewB.Length == Protocol.ChannelBytes, "channel view length");
		FillChannel(viewA.AsWritableSpan(), sequence, gainPercent, channelB: false);
		FillChannel(viewB.AsWritableSpan(), sequence, gainPercent, channelB: true);

		byte[] payload = Protocol.EncodeFrameReady(sequence, a, b);
		status = channel.TryWriteCommand(Opcodes.FrameReady, payload);
		if (status != SynStatus.Ok)
			Fatal("write frame ready", status);

		if (sequence % ReportEvery == 0)
		{
			Console.WriteLine(
				$"[source] frame {sequence:D3} written: A={a.RegionIndex}:{a.Offset} B={b.RegionIndex}:{b.Offset} " +
				$"free={channel.WriteFreeBytes} B");
		}

		return batch;
	}

	/// <summary>生成一条通道的模拟波形（正弦 / 余弦 + 相位推进，受增益影响）。</summary>
	/// <param name="destination">可写视图跨度。</param>
	/// <param name="sequence">帧序号。</param>
	/// <param name="gainPercent">增益百分比。</param>
	/// <param name="channelB">true 生成通道 B（余弦），false 生成通道 A（正弦）。</param>
	private static void FillChannel(Span<byte> destination, int sequence, int gainPercent, bool channelB)
	{
		double gain = gainPercent / 100.0;
		double phase = sequence * 0.18;
		for (int i = 0; i < Protocol.SamplesPerChannel; i++)
		{
			double t = i / (double)Protocol.SamplesPerChannel;
			double value = channelB
				? Math.Cos(2 * Math.PI * (t * 3 + phase)) * 0.6 * gain
				: Math.Sin(2 * Math.PI * (t * 2 + phase)) * gain;
			BinaryPrimitives.WriteSingleLittleEndian(destination.Slice(i * sizeof(float), sizeof(float)), (float)value);
		}
	}

	/// <summary>零拷贝读取 View 写在其持久片里的测量记录并校验。</summary>
	/// <param name="channel">段实例。</param>
	/// <param name="record">测量记录引用。</param>
	private static void HandleMeasurement(RingChannel channel, in RecordRef record)
	{
		SynStatus status = channel.TryGetRecord(record, out RecordView view);
		CheckStatus(status, SynStatus.Ok, "get view measurement");
		if (status != SynStatus.Ok)
			return;

		if (!Protocol.TryDecodeMeasurement(
				view.AsSpan(),
				out int framesSeen,
				out float rmsA,
				out float rmsB,
				out float peakA,
				out float peakB))
		{
			Check(false, "measurement record length");
			return;
		}

		Console.WriteLine(
			$"[source] view measurement {record.RegionIndex}:{record.Offset} len={record.Length} " +
			$"frames={framesSeen} rmsA={rmsA:F2} rmsB={rmsB:F2} peakA={peakA:F2} peakB={peakB:F2}");
		Check(framesSeen >= 1, "measurement frames seen");
		Check(rmsA > 0 && rmsB > 0 && peakA > 0 && peakB > 0, "measurement values positive");

		Console.WriteLine($"[source] mapped regions={channel.MappedRegionCount} (view region mapped on demand)");
		Check(channel.MappedRegionCount >= 2, "view region mapped");
	}

	/// <summary>容量探针：把批次租用顶到 MaxTotalBytes 的 Full，再整批释放并压缩回收。</summary>
	/// <param name="channel">段实例。</param>
	private static void RunCapacityProbe(RingChannel channel)
	{
		Console.WriteLine(
			$"[source] capacity probe: maxTotal={channel.MaxTotalBytes} region={channel.Options.RegionBytes} " +
			$"allocated={channel.AllocatedBytes} owned={channel.OwnedRegionCount}");

		SynStatus status = channel.TryBeginBatch(out RecordBatch probeBatch);
		if (status != SynStatus.Ok)
			Fatal("probe begin batch", status);

		int rented = 0;
		SynStatus last = SynStatus.Ok;
		while (rented < MaxProbeRents)
		{
			last = channel.TryRent(probeBatch, ProbeRentBytes, out _, out _);
			if (last != SynStatus.Ok)
				break;
			rented++;
		}

		CheckStatus(last, SynStatus.Full, "probe reaches Full");
		Console.WriteLine(
			$"[source] probe rented {rented} x {ProbeRentBytes} B then {last}: " +
			$"allocated={channel.AllocatedBytes} owned={channel.OwnedRegionCount}");
		Check(channel.AllocatedBytes == MaxTotalBytes, "allocated reaches maxTotal");
		Check(channel.OwnedRegionCount == 1, "owned temp region at maxTotal");

		CheckStatus(channel.TryReleaseBatch(probeBatch), SynStatus.Ok, "probe release batch");
		CheckStatus(channel.TryCompact(), SynStatus.Ok, "compact after probe");
		Console.WriteLine($"[source] after compact: allocated={channel.AllocatedBytes} owned={channel.OwnedRegionCount}");
		Check(channel.OwnedRegionCount == 0, "compact reclaims idle temp regions");
		Check(channel.AllocatedBytes == (ulong)RegionBytes, "allocated leaves view persistent region");
		CheckStatus(channel.TryCompact(), SynStatus.Ok, "compact idempotent");
	}

	/// <summary>写一条回执。</summary>
	/// <param name="channel">段实例。</param>
	/// <param name="value">回执值。</param>
	private static void WriteReply(RingChannel channel, long value)
	{
		SynStatus status = channel.TryWriteCommand(Opcodes.Reply, Protocol.EncodeReply(value));
		if (status != SynStatus.Ok)
			Console.Error.WriteLine($"[source] reply failed: {status}");
	}

	/// <summary>打印全部公开属性。</summary>
	/// <param name="channel">段实例。</param>
	/// <param name="tag">标签。</param>
	private static void PrintProperties(RingChannel channel, string tag)
	{
		Console.WriteLine(
			$"[source] {tag} role={channel.Role} alive={(channel.Alive ? 1 : 0)} mapped={channel.MappedRegionCount} " +
			$"ring={channel.RingBytes} openerPid={channel.OpenerPid}");
		Console.WriteLine(
			$"[source] {tag} maxTotal={channel.MaxTotalBytes} allocated={channel.AllocatedBytes} owned={channel.OwnedRegionCount}");
		Console.WriteLine(
			$"[source] {tag} writeFree={channel.WriteFreeBytes} writePending={channel.WritePendingBytes} " +
			$"readPending={channel.ReadPendingBytes} maxPayload={channel.MaxPayloadBytes}");
		ChannelOptions options = channel.Options;
		Console.WriteLine(
			$"[source] {tag} options ring={options.RingBytes} region={options.RegionBytes} " +
			$"mainData={options.MainDataBytes} autoGrow={(options.AutoGrow ? 1 : 0)} maxTotal={options.MaxTotalBytes}");
	}
}
