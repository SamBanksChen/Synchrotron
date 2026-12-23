// 2026-12-23, 4.0, PurplePhoenixTGT, Deepseek
// v5 布局常量与头页快照（仅内部使用）。

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Synchrotron.Internal;

/// <summary>
/// v5 头页与块头的布局常量，以及片尺寸的计算规则。
/// </summary>
internal static class MemoryLayout
{
	/// <summary>头页魔数：ASCII <c>SYNC</c> 的小端值。</summary>
	public const uint Magic = 0x434E5953;

	/// <summary>头页主版本。</summary>
	public const ushort VersionMajor = 1;

	/// <summary>头页次版本。</summary>
	public const ushort VersionMinor = 0;

	/// <summary>头页字节数，固定。</summary>
	public const int HeaderBytes = 512;

	/// <summary>对齐粒度（cache line）。</summary>
	public const int CacheLineBytes = 64;

	/// <summary>块头字节数：<c>size</c>(4) + <c>generation</c>(4)。</summary>
	public const int BlockHeaderBytes = 8;

	/// <summary>块起点相对片基址的对齐粒度。</summary>
	public const int BlockAlignment = 16;

	/// <summary>环开头的写指针区偏移（相对环起点）。</summary>
	public const int RingWriteIndexOffset = 0;

	/// <summary>环开头的读指针区偏移（相对环起点）。</summary>
	public const int RingReadIndexOffset = CacheLineBytes;

	/// <summary>环开头被读写指针占用的字节数；其余为环形缓冲容量。</summary>
	public const int RingControlBytes = 2 * CacheLineBytes;

	/// <summary>单个环的缓冲字节数默认值。</summary>
	public const int RingBytesDefault = 16384;

	/// <summary>数据片总字节数默认值（含头页）。</summary>
	public const int RegionBytesDefault = 262144;

	/// <summary>环缓冲字节数上限。</summary>
	public const int MaxRingBytes = 1 << 26;

	/// <summary>数据片总字节数下限：头页 + 块头 + 最小对齐载荷。</summary>
	public const int MinRegionBytes = HeaderBytes + BlockHeaderBytes + BlockAlignment;

	/// <summary>数据片总字节数上限。</summary>
	public const int MaxRegionBytes = 1 << 30;

	/// <summary>主片数据区字节数上限。</summary>
	public const int MaxMainDataBytes = 1 << 30;

	/// <summary><c>magic</c> 偏移（片创建者最后写入的发布点）。</summary>
	public const int OffsetMagic = 0;

	/// <summary><c>versionMajor</c> 偏移。</summary>
	public const int OffsetVersionMajor = 4;

	/// <summary><c>versionMinor</c> 偏移。</summary>
	public const int OffsetVersionMinor = 6;

	/// <summary><c>headerBytes</c> 偏移。</summary>
	public const int OffsetHeaderBytes = 8;

	/// <summary><c>chunkBytes</c> 偏移（本片总字节数）。</summary>
	public const int OffsetRegionBytes = 12;

	/// <summary><c>chunkIndex</c> 偏移。</summary>
	public const int OffsetRegionIndex = 16;

	/// <summary><c>owner</c> 偏移（<see cref="ChannelRole"/> 取值）。</summary>
	public const int OffsetOwner = 20;

	/// <summary><c>nextChunkIndex</c> 偏移（仅主片有效，双方 CAS 抢占）。</summary>
	public const int OffsetNextRegionIndex = 24;

	/// <summary><c>openerPid</c> 偏移（仅主片有效，打开方 CAS 0 → 自身 PID）。</summary>
	public const int OffsetOpenerPid = 28;

	/// <summary><c>ringBytes</c> 偏移（仅主片有效）。</summary>
	public const int OffsetRingBytes = 32;

	/// <summary><c>ring0Offset</c> 偏移（仅主片有效）。</summary>
	public const int OffsetRing0Offset = 36;

	/// <summary><c>ring1Offset</c> 偏移（仅主片有效）。</summary>
	public const int OffsetRing1Offset = 40;

	/// <summary><c>dataOffset</c> 偏移（数据区相对片基址的字节偏移）。</summary>
	public const int OffsetDataOffset = 44;

	/// <summary><c>maxTotalBytes</c> 偏移（仅主片有效，初始化后不变）。</summary>
	public const int OffsetMaxTotalBytes = 48;

	/// <summary><c>dataRegionBytes</c> 偏移（仅主片有效：数据片总字节数）。</summary>
	public const int OffsetDataRegionBytes = 56;

	/// <summary><c>allocatedBytes</c> 偏移（仅主片有效：已创建数据片总字节数，双方 CAS 维护）。</summary>
	public const int OffsetAllocatedBytes = 64;

	/// <summary><c>nextChunkIndex</c> 的初始值：主片固定为 0，数据片从 1 起。</summary>
	public const uint FirstDataRegionIndex = 1;

	/// <summary>主片中环 0 相对片基址的偏移。</summary>
	public const int MainRing0Offset = HeaderBytes;

	/// <summary>把 <paramref name="value"/> 向上取整到 <paramref name="alignment"/> 的整数倍。</summary>
	/// <param name="value">原始值。</param>
	/// <param name="alignment">对齐粒度，必须是 2 的幂。</param>
	/// <returns>对齐后的值。</returns>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static int AlignUp(int value, int alignment) => (value + alignment - 1) & ~(alignment - 1);

	/// <summary>把块占用字节数向上对齐到 <see cref="BlockAlignment"/>。</summary>
	/// <param name="value">原始值。</param>
	/// <returns>对齐后的值。</returns>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static int AlignBlock(int value) => AlignUp(value, BlockAlignment);

	/// <summary>主片字节数：头页 + 两个环 + 可选创建方数据区。</summary>
	/// <param name="ringBytes">单个环的缓冲字节数。</param>
	/// <param name="mainDataBytes">主片数据区字节数。</param>
	/// <returns>主片总字节数。</returns>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static int MainBytes(int ringBytes, int mainDataBytes) =>
		HeaderBytes + 2 * (RingControlBytes + ringBytes) + mainDataBytes;

	/// <summary>主片中环 1 相对片基址的偏移。</summary>
	/// <param name="ringBytes">单个环的缓冲字节数。</param>
	/// <returns>环 1 的字节偏移。</returns>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static int MainRing1Offset(int ringBytes) => HeaderBytes + RingControlBytes + ringBytes;

	/// <summary>主片数据区相对片基址的偏移（<c>MainDataBytes == 0</c> 时等于主片字节数）。</summary>
	/// <param name="ringBytes">单个环的缓冲字节数。</param>
	/// <returns>主片数据区的字节偏移。</returns>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static int MainDataOffset(int ringBytes) => HeaderBytes + 2 * (RingControlBytes + ringBytes);

	/// <summary>数据片数据区的字节数（扣除头页）。</summary>
	/// <param name="regionBytes">数据片总字节数。</param>
	/// <returns>数据区字节数。</returns>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static int DataBytes(int regionBytes) => regionBytes - HeaderBytes;

	/// <summary>数据片单块载荷上限。</summary>
	/// <param name="regionBytes">数据片总字节数。</param>
	/// <returns>最大载荷字节数。</returns>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static int MaxBlockPayload(int regionBytes) => DataBytes(regionBytes) - BlockHeaderBytes;

	/// <summary>主片数据区单块载荷上限（<c>mainDataBytes == 0</c> 时为 0）。</summary>
	/// <param name="mainDataBytes">主片数据区字节数。</param>
	/// <returns>最大载荷字节数；无数据区时返回 0。</returns>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static int MaxMainBlockPayload(int mainDataBytes) =>
		mainDataBytes > BlockHeaderBytes ? mainDataBytes - BlockHeaderBytes : 0;
}

/// <summary>
/// 头页的一致性快照结构，字段偏移与 <see cref="MemoryLayout"/> 中的常量一致。
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = MemoryLayout.HeaderBytes)]
internal readonly struct ChannelHeader
{
	[FieldOffset(MemoryLayout.OffsetMagic)] public readonly uint Magic;
	[FieldOffset(MemoryLayout.OffsetVersionMajor)] public readonly ushort VersionMajor;
	[FieldOffset(MemoryLayout.OffsetVersionMinor)] public readonly ushort VersionMinor;
	[FieldOffset(MemoryLayout.OffsetHeaderBytes)] public readonly int HeaderBytes;
	[FieldOffset(MemoryLayout.OffsetRegionBytes)] public readonly int RegionBytes;
	[FieldOffset(MemoryLayout.OffsetRegionIndex)] public readonly uint RegionIndex;
	[FieldOffset(MemoryLayout.OffsetOwner)] public readonly ChannelRole Owner;
	[FieldOffset(MemoryLayout.OffsetNextRegionIndex)] public readonly uint NextRegionIndex;
	[FieldOffset(MemoryLayout.OffsetOpenerPid)] public readonly uint OpenerPid;
	[FieldOffset(MemoryLayout.OffsetRingBytes)] public readonly int RingBytes;
	[FieldOffset(MemoryLayout.OffsetRing0Offset)] public readonly int Ring0Offset;
	[FieldOffset(MemoryLayout.OffsetRing1Offset)] public readonly int Ring1Offset;
	[FieldOffset(MemoryLayout.OffsetDataOffset)] public readonly int DataOffset;
	[FieldOffset(MemoryLayout.OffsetMaxTotalBytes)] public readonly ulong MaxTotalBytes;
	[FieldOffset(MemoryLayout.OffsetDataRegionBytes)] public readonly int DataRegionBytes;
	[FieldOffset(MemoryLayout.OffsetAllocatedBytes)] public readonly ulong AllocatedBytes;
}
