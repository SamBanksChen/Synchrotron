// 2026-12-28, 1.0
// SignalScope 示例协议：Source 与 View 唯一共享的东西。
// 库不解释 opcode 与载荷（见 docs/Api/API_CSharp.md 共性契约），语义完全由示例约定；
// 这里只放 opcode 表与载荷编解码，不含任何库实现细节。
// 两个 C# 工程通过 <Compile Include> 链接本文件；C 版按同样的字节布局实现。

using System;
using System.Buffers.Binary;
using Synchrotron;

namespace SignalScope;

/// <summary>本示例约定的 opcode。0xFFFFFFFF（Reply）由示例自己占用。</summary>
internal static class Opcodes
{
	/// <summary>Source → View：一帧双通道波形已写入数据页；载荷 36 B（序号 4 B + 2×RecordRef 16 B）。</summary>
	public const uint FrameReady = 1;

	/// <summary>View → Source：该帧已读完；载荷 4 B 帧序号。</summary>
	public const uint FrameConsumed = 2;

	/// <summary>View → Source：调整增益；载荷 4 B 百分比。</summary>
	public const uint SetGain = 3;

	/// <summary>View → Source：测量结果记录已写入；载荷 16 B RecordRef。</summary>
	public const uint MeasurementReady = 4;

	/// <summary>View → Source：结束会话；空载荷。</summary>
	public const uint Shutdown = 5;

	/// <summary>回执：8 B int64（小端）。</summary>
	public const uint Reply = 0xFFFFFFFF;
}

/// <summary>载荷编解码与记录布局。全部小端，与平台无关。</summary>
internal static class Protocol
{
	/// <summary>每帧通道数。</summary>
	public const int Channels = 2;

	/// <summary>每条通道的采样点数。</summary>
	public const int SamplesPerChannel = 128;

	/// <summary>每条通道记录的字节数（128 × f32）。</summary>
	public const int ChannelBytes = SamplesPerChannel * sizeof(float);

	/// <summary>一条记录引用的字节数（RegionIndex / Offset / Length / Generation）。</summary>
	public const int RecordRefBytes = 16;

	/// <summary>FrameReady 载荷字节数：4 B 序号 + 2 × 16 B 记录引用。</summary>
	public const int FramePayloadBytes = sizeof(int) + Channels * RecordRefBytes;

	/// <summary>测量记录字节数：帧数 int32 + rmsA/rmsB/peakA/peakB 四个 f32。</summary>
	public const int MeasurementBytes = sizeof(int) + 4 * sizeof(float);

	/// <summary>把记录引用写到 16 B 目标。</summary>
	/// <param name="destination">目标（至少 16 B）。</param>
	/// <param name="record">记录引用。</param>
	public static void WriteRecordRef(Span<byte> destination, in RecordRef record)
	{
		BinaryPrimitives.WriteUInt32LittleEndian(destination, record.RegionIndex);
		BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(4), record.Offset);
		BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(8), record.Length);
		BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(12), record.Generation);
	}

	/// <summary>从 16 B 源读取记录引用。</summary>
	/// <param name="source">源（至少 16 B）。</param>
	/// <returns>记录引用。</returns>
	public static RecordRef ReadRecordRef(ReadOnlySpan<byte> source) => new(
		BinaryPrimitives.ReadUInt32LittleEndian(source),
		BinaryPrimitives.ReadInt32LittleEndian(source.Slice(4)),
		BinaryPrimitives.ReadInt32LittleEndian(source.Slice(8)),
		BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(12)));

	/// <summary>编码 FrameReady 载荷。</summary>
	/// <param name="sequence">帧序号。</param>
	/// <param name="a">通道 A 记录引用。</param>
	/// <param name="b">通道 B 记录引用。</param>
	/// <returns>36 字节载荷。</returns>
	public static byte[] EncodeFrameReady(int sequence, in RecordRef a, in RecordRef b)
	{
		byte[] payload = new byte[FramePayloadBytes];
		BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(0), sequence);
		WriteRecordRef(payload.AsSpan(4), a);
		WriteRecordRef(payload.AsSpan(20), b);
		return payload;
	}

	/// <summary>解码 FrameReady 载荷。</summary>
	/// <param name="payload">载荷。</param>
	/// <param name="sequence">帧序号。</param>
	/// <param name="a">通道 A 记录引用。</param>
	/// <param name="b">通道 B 记录引用。</param>
	/// <returns>载荷足够时返回 true。</returns>
	public static bool TryDecodeFrameReady(ReadOnlySpan<byte> payload, out int sequence, out RecordRef a, out RecordRef b)
	{
		if (payload.Length < FramePayloadBytes)
		{
			sequence = 0;
			a = default;
			b = default;
			return false;
		}

		sequence = BinaryPrimitives.ReadInt32LittleEndian(payload);
		a = ReadRecordRef(payload.Slice(4));
		b = ReadRecordRef(payload.Slice(20));
		return true;
	}

	/// <summary>把记录引用编码为 16 字节载荷。</summary>
	/// <param name="record">记录引用。</param>
	/// <returns>16 字节载荷。</returns>
	public static byte[] EncodeRecordRef(in RecordRef record)
	{
		byte[] payload = new byte[RecordRefBytes];
		WriteRecordRef(payload, record);
		return payload;
	}

	/// <summary>从载荷解码记录引用。</summary>
	/// <param name="payload">载荷。</param>
	/// <param name="record">记录引用。</param>
	/// <returns>载荷不少于 16 字节时返回 true。</returns>
	public static bool TryDecodeRecordRef(ReadOnlySpan<byte> payload, out RecordRef record)
	{
		if (payload.Length < RecordRefBytes)
		{
			record = default;
			return false;
		}

		record = ReadRecordRef(payload);
		return true;
	}

	/// <summary>把 int32 编码为 4 字节小端载荷。</summary>
	/// <param name="value">要编码的值。</param>
	/// <returns>4 字节载荷。</returns>
	public static byte[] EncodeInt32(int value)
	{
		byte[] payload = new byte[sizeof(int)];
		BinaryPrimitives.WriteInt32LittleEndian(payload, value);
		return payload;
	}

	/// <summary>解码 int32 载荷。</summary>
	/// <param name="payload">载荷。</param>
	/// <returns>解码值；长度不足时返回 0。</returns>
	public static int DecodeInt32(ReadOnlySpan<byte> payload) =>
		payload.Length >= sizeof(int) ? BinaryPrimitives.ReadInt32LittleEndian(payload) : 0;

	/// <summary>把回执值编码为 8 字节小端载荷。</summary>
	/// <param name="value">回执值。</param>
	/// <returns>8 字节载荷。</returns>
	public static byte[] EncodeReply(long value)
	{
		byte[] payload = new byte[sizeof(long)];
		BinaryPrimitives.WriteInt64LittleEndian(payload, value);
		return payload;
	}

	/// <summary>解码回执载荷。</summary>
	/// <param name="payload">载荷。</param>
	/// <returns>回执值；长度不足时返回 0。</returns>
	public static long DecodeReply(ReadOnlySpan<byte> payload) =>
		payload.Length >= sizeof(long) ? BinaryPrimitives.ReadInt64LittleEndian(payload) : 0;

	/// <summary>编码 View 测量记录。</summary>
	/// <param name="framesSeen">已读帧数。</param>
	/// <param name="rmsA">通道 A 均方根。</param>
	/// <param name="rmsB">通道 B 均方根。</param>
	/// <param name="peakA">通道 A 峰值绝对值。</param>
	/// <param name="peakB">通道 B 峰值绝对值。</param>
	/// <returns>20 字节载荷。</returns>
	public static byte[] EncodeMeasurement(int framesSeen, float rmsA, float rmsB, float peakA, float peakB)
	{
		byte[] payload = new byte[MeasurementBytes];
		BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(0), framesSeen);
		BinaryPrimitives.WriteSingleLittleEndian(payload.AsSpan(4), rmsA);
		BinaryPrimitives.WriteSingleLittleEndian(payload.AsSpan(8), rmsB);
		BinaryPrimitives.WriteSingleLittleEndian(payload.AsSpan(12), peakA);
		BinaryPrimitives.WriteSingleLittleEndian(payload.AsSpan(16), peakB);
		return payload;
	}

	/// <summary>解码 View 测量记录。</summary>
	/// <param name="payload">载荷。</param>
	/// <param name="framesSeen">已读帧数。</param>
	/// <param name="rmsA">通道 A 均方根。</param>
	/// <param name="rmsB">通道 B 均方根。</param>
	/// <param name="peakA">通道 A 峰值绝对值。</param>
	/// <param name="peakB">通道 B 峰值绝对值。</param>
	/// <returns>载荷不少于 20 字节时返回 true。</returns>
	public static bool TryDecodeMeasurement(
		ReadOnlySpan<byte> payload,
		out int framesSeen,
		out float rmsA,
		out float rmsB,
		out float peakA,
		out float peakB)
	{
		if (payload.Length < MeasurementBytes)
		{
			framesSeen = 0;
			rmsA = 0;
			rmsB = 0;
			peakA = 0;
			peakB = 0;
			return false;
		}

		framesSeen = BinaryPrimitives.ReadInt32LittleEndian(payload);
		rmsA = BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(4));
		rmsB = BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(8));
		peakA = BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(12));
		peakB = BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(16));
		return true;
	}
}
