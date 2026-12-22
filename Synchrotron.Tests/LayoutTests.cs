namespace Synchrotron.Tests;

/// <summary>
/// 布局常量与尺寸计算。
/// 契约来源：API §2.1/§2.3/§2.4/§4.4。
/// </summary>
public sealed class LayoutTests
{
	// 契约：API §2.1 —— 头页 512 B、页表 56 项 × 8 B、页起点按 64 B 对齐
	[Fact]
	public void LayoutConstants_MatchApiSection21()
	{
		Assert.Equal(512, Convert.ToInt32(MemoryLayout.HeaderBytes));
		Assert.Equal(64, Convert.ToInt32(MemoryLayout.CacheLineBytes));
		Assert.Equal(64, Convert.ToInt32(MemoryLayout.StaticBytes));
		Assert.Equal(64, Convert.ToInt32(MemoryLayout.PageTableOffset));
		Assert.Equal(8, Convert.ToInt32(MemoryLayout.PageTableStride));
		Assert.Equal(56, Convert.ToInt32(MemoryLayout.PagesPerRegion));
	}

	// 契约：API §2.1 —— 页表位于头页 64–511，恰好覆盖剩余 448 B
	[Fact]
	public void PageTable_ExactlyCoversHeaderTail()
	{
		int tableBytes = Convert.ToInt32(MemoryLayout.PagesPerRegion)
			* Convert.ToInt32(MemoryLayout.PageTableStride);

		Assert.Equal(
			Convert.ToInt32(MemoryLayout.HeaderBytes),
			Convert.ToInt32(MemoryLayout.PageTableOffset) + tableBytes);
	}

	// 契约：API §2.1 —— magic = 0x434E5953（ASCII "SYNC" 小端）、versionMajor = 1、versionMinor = 0
	[Fact]
	public void HeaderMagicAndVersion_MatchApiSection21()
	{
		Assert.Equal(0x434E5953u, Convert.ToUInt32(MemoryLayout.Magic));
		Assert.Equal(1, Convert.ToInt32(MemoryLayout.VersionMajor));
		Assert.Equal(0, Convert.ToInt32(MemoryLayout.VersionMinor));
	}

	// 契约：API §2.1 —— 头页静态区字段偏移
	[Fact]
	public void HeaderFieldOffsets_MatchApiSection21()
	{
		Assert.Equal(0, Convert.ToInt32(MemoryLayout.OffsetMagic));
		Assert.Equal(4, Convert.ToInt32(MemoryLayout.OffsetVersionMajor));
		Assert.Equal(6, Convert.ToInt32(MemoryLayout.OffsetVersionMinor));
		Assert.Equal(8, Convert.ToInt32(MemoryLayout.OffsetHeaderBytes));
		Assert.Equal(12, Convert.ToInt32(MemoryLayout.OffsetRegionBytes));
		Assert.Equal(16, Convert.ToInt32(MemoryLayout.OffsetRegionIndex));
		Assert.Equal(20, Convert.ToInt32(MemoryLayout.OffsetRegionCount));
		Assert.Equal(24, Convert.ToInt32(MemoryLayout.OffsetPeerRegionCount));
		Assert.Equal(28, Convert.ToInt32(MemoryLayout.OffsetPageBytes));
		Assert.Equal(32, Convert.ToInt32(MemoryLayout.OffsetPageHeaderOffset));
		Assert.Equal(36, Convert.ToInt32(MemoryLayout.OffsetPageCount));
		Assert.Equal(40, Convert.ToInt32(MemoryLayout.OffsetPageNext));
		Assert.Equal(44, Convert.ToInt32(MemoryLayout.OffsetCreatorPid));
		Assert.Equal(48, Convert.ToInt32(MemoryLayout.OffsetPeerPid));
		Assert.Equal(52, Convert.ToInt32(MemoryLayout.OffsetState));
		Assert.Equal(56, Convert.ToInt32(MemoryLayout.OffsetEpoch));
	}

	// 契约：API §2.1 —— chunkBytes = 512 + 56 × pageBytes
	[Fact]
	public void RegionBytes_IsHeaderPlusFixedPageCount()
	{
		Assert.Equal(512 + 56 * 4096, MemoryLayout.RegionBytes(4096));
		Assert.Equal(512 + 56 * 128, MemoryLayout.RegionBytes(128));
	}

	// 契约：API §2.1 —— pageOffset(i) = 512 + i × pageBytes
	[Fact]
	public void PageOffset_IsHeaderPlusIndexTimesPageBytes()
	{
		Assert.Equal(512, MemoryLayout.PageOffset(0, 4096));
		Assert.Equal(512 + 4096, MemoryLayout.PageOffset(1, 4096));
		Assert.Equal(512 + 55 * 4096, MemoryLayout.PageOffset(55, 4096));
	}

	// 契约：API §2.1 —— 页表项从偏移 64 起，步长 8
	[Fact]
	public void PageEntryOffset_IsTableOffsetPlusStrideTimesIndex()
	{
		Assert.Equal(64, MemoryLayout.PageEntryOffset(0));
		Assert.Equal(72, MemoryLayout.PageEntryOffset(1));
		Assert.Equal(64 + 55 * 8, MemoryLayout.PageEntryOffset(55));
	}

	// 契约：API §2.3 —— 环开头 128 B 为指针区
	[Fact]
	public void RingControlArea_Is128Bytes()
	{
		Assert.Equal(128, Convert.ToInt32(MemoryLayout.RingControlBytes));
		Assert.Equal(0, Convert.ToInt32(MemoryLayout.RingWriteIndexOffset));
		Assert.Equal(64, Convert.ToInt32(MemoryLayout.RingReadIndexOffset));
	}

	// 契约：API §4.4 —— 环缓冲容量 = k × pageBytes - 128
	[Fact]
	public void Capacity_IsPagesTimesPageBytesMinusControl()
	{
		Assert.Equal(4 * 4096 - 128, MemoryLayout.Capacity(4096, 4));
		Assert.Equal(1 * 1024 - 128, MemoryLayout.Capacity(1024, 1));
	}

	// 契约：API §5 —— pageBytes 向上对齐到 64
	[Fact]
	public void AlignUp_RoundsToCacheLine()
	{
		Assert.Equal(128, MemoryLayout.AlignUp(100, 64));
		Assert.Equal(128, MemoryLayout.AlignUp(128, 64));
		Assert.Equal(192, MemoryLayout.AlignUp(129, 64));
		Assert.Equal(0, MemoryLayout.AlignUp(0, 64));
	}

	// 契约：API §5 / MemoryLayout.MaxPageBytes —— 保证 512 + 56 × PageBytes 不溢出 Int32
	[Fact]
	public void MaxPageBytes_DoesNotOverflowChunkSize()
	{
		long chunkBytes = (long)Convert.ToInt32(MemoryLayout.HeaderBytes)
			+ (long)Convert.ToInt32(MemoryLayout.PagesPerRegion) * Convert.ToInt32(MemoryLayout.MaxPageBytes);

		Assert.True(chunkBytes <= int.MaxValue, "契约：MaxPageBytes 必须保证片尺寸不溢出 Int32。");
	}

	// 契约：API §5 —— 默认 PageBytes = 4096、RingPageCount = 4
	[Fact]
	public void Defaults_MatchApiSection5()
	{
		Assert.Equal(4096, Convert.ToInt32(MemoryLayout.PageBytesDefault));
		Assert.Equal(4, Convert.ToInt32(MemoryLayout.RingPageCountDefault));
	}

	// 契约：API §2.4 —— 帧头 payloadLength(4) + opcode(4) = 8 B
	[Fact]
	public void CommandFrameHeader_Is8Bytes()
	{
		Assert.Equal(8, Convert.ToInt32(CommandFormat.FrameHeaderBytes));
		Assert.Equal(8, Convert.ToInt32(CommandFormat.FrameAlignment));
		Assert.Equal(8, Convert.ToInt32(CommandFormat.SkipMarkerBytes));
	}

	// 契约：API §2.4 —— SkipOpcode 是库唯一保留的 opcode（0xFFFFFFFE）
	[Fact]
	public void SkipOpcode_IsReservedValue()
	{
		Assert.Equal(0xFFFFFFFEu, Convert.ToUInt32(CommandFormat.SkipOpcode));
	}

	// 契约：API §2.4 —— FrameBytes(payloadLength) = align8(8 + payloadLength)
	[Fact]
	public void FrameBytes_AlignsHeaderPlusPayloadTo8()
	{
		Assert.Equal(8, CommandFormat.FrameBytes(0));
		Assert.Equal(16, CommandFormat.FrameBytes(1));
		Assert.Equal(16, CommandFormat.FrameBytes(8));
		Assert.Equal(24, CommandFormat.FrameBytes(9));
		Assert.Equal(16248, CommandFormat.FrameBytes(16240));
	}

	// 契约：API §2.4 —— 对齐粒度 8
	[Fact]
	public void AlignFrame_RoundsTo8()
	{
		Assert.Equal(8, CommandFormat.AlignFrame(5));
		Assert.Equal(8, CommandFormat.AlignFrame(8));
		Assert.Equal(16, CommandFormat.AlignFrame(9));
	}

	// 契约：API §4.4 —— MaxPayloadBytes = 环容量 - 8（帧头）- 8（跳过标记）
	[Fact]
	public void MaxPayloadBytes_ReservesHeaderAndSkipMarker()
	{
		Assert.Equal(16256 - 8 - 8, CommandFormat.MaxPayloadBytes(16256));
		Assert.Equal(0, CommandFormat.MaxPayloadBytes(16));
	}
}
