// 2026-12-10, 2.0, PurplePhoenixTGT, Deepseek
// 指令帧格式常量（仅内部使用）。

namespace Synchrotron.Internal;

/// <summary>
/// 指令帧格式常量。指令为变长：固定 8 字节帧头 + 任意长度载荷，整帧向上对齐到 8 字节。
/// <br/>环尾剩余空间不足时写入 8 字节跳过标记，下一帧从环起点开始。
/// </summary>
internal static class CommandFormat
{
	/// <summary>帧头字节数：payloadLength(4) + opcode(4)。</summary>
	public const int FrameHeaderBytes = 8;

	/// <summary>帧对齐粒度。</summary>
	public const int FrameAlignment = 8;

	/// <summary>跳过标记的字节数。</summary>
	public const int SkipMarkerBytes = 8;

	/// <summary>跳过标记的 opcode 值。读方遇到它时跳过该标记。</summary>
	public const uint SkipOpcode = 0xFFFFFFFE;

	/// <summary>把长度向上对齐到 <see cref="FrameAlignment"/> 的整数倍。</summary>
	/// <param name="value">原始长度。</param>
	/// <returns>对齐后的长度。</returns>
	public static int AlignFrame(int value) => (value + FrameAlignment - 1) & ~(FrameAlignment - 1);

	/// <summary>给定载荷长度，计算整帧（帧头 + 载荷 + 对齐填充）占用的字节数。</summary>
	/// <param name="payloadLength">载荷字节数。</param>
	/// <returns>整帧字节数。</returns>
	public static int FrameBytes(int payloadLength) => AlignFrame(FrameHeaderBytes + payloadLength);

	/// <summary>给定环容量，计算单帧载荷上限（预留帧头与一个跳过标记）。</summary>
	/// <param name="capacity">环形缓冲容量。</param>
	/// <returns>允许的最大载荷字节数；容量过小时返回 0。</returns>
	public static int MaxPayloadBytes(int capacity)
	{
		int max = capacity - FrameHeaderBytes - SkipMarkerBytes;
		return max > 0 ? max : 0;
	}
}
