// 2026-12-11, 1.0
// 示例协议：服务端与客户端唯一共享的东西。
// 库本身不解释 opcode 与载荷（见 docs/Api/API_CSharp.md §2.4），语义完全由使用方约定，
// 所以这里只放「opcode 表 + 载荷编解码」，不含任何库实现细节。
// 两个工程通过 <Compile Include> 链接本文件，保证协议只有一份。

using System;
using System.Buffers.Binary;
using Synchrotron;

namespace Telemetry;

/// <summary>本示例约定的 opcode。0xFFFFFFFF（Reply）由示例自己占用。</summary>
internal static class Opcodes
{
	/// <summary>服务端 → 客户端：一帧数据已写入数据页，载荷为 20 字节记录引用。</summary>
	public const uint FrameReady = 1;

	/// <summary>客户端 → 服务端：调整采样周期，载荷为 4 字节毫秒数。</summary>
	public const uint SetPeriod = 2;

	/// <summary>客户端 → 服务端：申请数据页，载荷为 4 字节页数。</summary>
	public const uint RequestBuffer = 3;

	/// <summary>服务端 → 客户端：页已授予，载荷为 12 字节（片号、首页号、页数）。</summary>
	public const uint BufferGranted = 4;

	/// <summary>客户端 → 服务端：配置记录已写入，载荷为 20 字节记录引用。</summary>
	public const uint ConfigWritten = 5;

	/// <summary>客户端 → 服务端：结束会话。</summary>
	public const uint Shutdown = 6;

	/// <summary>客户端 → 服务端：一帧已消费完毕，载荷为 20 字节记录引用。</summary>
	public const uint FrameConsumed = 7;

	/// <summary>回执：8 字节 int64（小端）。</summary>
	public const uint Reply = 0xFFFFFFFF;
}

/// <summary>载荷编解码。全部小端，与服务端/客户端无关。</summary>
internal static class Protocol
{
	/// <summary>一帧包含的采样点数。</summary>
	public const int FrameSamples = 256;

	/// <summary>一帧的字节数（256 × f64）。</summary>
	public const int FrameBytes = FrameSamples * sizeof(double);

	/// <summary>一条记录引用的字节数：片号 / 页号 / 偏移 / 长度 / 代数。</summary>
	public const int RecordRefBytes = 5 * sizeof(uint);

	/// <summary>配置记录的字节数：通道数 / 窗口 / 滤波 / 阈值。</summary>
	public const int ConfigBytes = 4 * sizeof(int);

	/// <summary>把记录引用编码为 20 字节小端载荷。</summary>
	/// <param name="record">记录引用。</param>
	/// <returns>20 字节载荷。</returns>
	public static byte[] EncodeRecordRef(in RecordRef record)
	{
		byte[] payload = new byte[RecordRefBytes];
		BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0), record.RegionIndex);
		BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), record.PageIndex);
		BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(8), record.Offset);
		BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(12), record.Length);
		BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(16), record.Generation);
		return payload;
	}

	/// <summary>从 20 字节小端载荷解码记录引用。</summary>
	/// <param name="payload">载荷。</param>
	/// <returns>记录引用；载荷不足 20 字节时返回空引用。</returns>
	public static RecordRef DecodeRecordRef(ReadOnlySpan<byte> payload)
	{
		if (payload.Length < RecordRefBytes)
			return default;

		return new RecordRef(
			BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]),
			BinaryPrimitives.ReadUInt32LittleEndian(payload[4..8]),
			BinaryPrimitives.ReadInt32LittleEndian(payload[8..12]),
			BinaryPrimitives.ReadInt32LittleEndian(payload[12..16]),
			BinaryPrimitives.ReadUInt32LittleEndian(payload[16..20]));
	}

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
	/// <returns>回执值；载荷不足 8 字节时返回 0。</returns>
	public static long DecodeReply(ReadOnlySpan<byte> payload) =>
		payload.Length >= sizeof(long) ? BinaryPrimitives.ReadInt64LittleEndian(payload) : 0;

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
	/// <param name="offset">起始偏移。</param>
	/// <returns>解码值；长度不足时返回 0。</returns>
	public static int DecodeInt32(ReadOnlySpan<byte> payload, int offset = 0) =>
		payload.Length >= offset + sizeof(int) ? BinaryPrimitives.ReadInt32LittleEndian(payload[offset..]) : 0;

	/// <summary>把授予的页区间编码为 12 字节载荷。</summary>
	/// <param name="regionIndex">片号。</param>
	/// <param name="firstPage">首页号。</param>
	/// <param name="count">页数。</param>
	/// <returns>12 字节载荷。</returns>
	public static byte[] EncodeGrant(uint regionIndex, uint firstPage, int count)
	{
		byte[] payload = new byte[3 * sizeof(uint)];
		BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0), regionIndex);
		BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), firstPage);
		BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(8), count);
		return payload;
	}

	/// <summary>解码授予的页区间。</summary>
	/// <param name="payload">载荷。</param>
	/// <param name="regionIndex">片号。</param>
	/// <param name="firstPage">首页号。</param>
	/// <param name="count">页数。</param>
	/// <returns>载荷足够时返回 true。</returns>
	public static bool TryDecodeGrant(ReadOnlySpan<byte> payload, out uint regionIndex, out uint firstPage, out int count)
	{
		if (payload.Length < 3 * sizeof(uint))
		{
			regionIndex = 0;
			firstPage = 0;
			count = 0;
			return false;
		}

		regionIndex = BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]);
		firstPage = BinaryPrimitives.ReadUInt32LittleEndian(payload[4..8]);
		count = BinaryPrimitives.ReadInt32LittleEndian(payload[8..12]);
		return true;
	}

	/// <summary>构造客户端的配置记录（4 个 int32）。</summary>
	/// <param name="channels">通道数。</param>
	/// <param name="window">滤波窗口。</param>
	/// <param name="filter">滤波类型。</param>
	/// <param name="threshold">告警阈值。</param>
	/// <returns>16 字节配置记录。</returns>
	public static byte[] EncodeConfig(int channels, int window, int filter, int threshold)
	{
		byte[] payload = new byte[ConfigBytes];
		BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(0), channels);
		BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(4), window);
		BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(8), filter);
		BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(12), threshold);
		return payload;
	}
}
