namespace Synchrotron.Tests;

/// <summary>
/// 段创建、打开与握手。
/// 契约来源：API §4.1/§4.2/§4.3/§4.10、QUICKSTART §1。
/// </summary>
public sealed class SegmentLifecycleTests
{
	// 契约：API §4.1 —— 创建成功返回 Ok，角色为 Creator，段处于 Ready
	[Fact]
	public void Create_ValidName_ReturnsOkAndCreatorRole()
	{
		string name = TestSupport.NewSegmentName();
		using var segment = TestSupport.Create(name, TestSupport.DefaultOptions());

		Assert.Equal(ChannelRole.Creator, segment.Role);
		Assert.True(segment.Alive);
		Assert.Equal(ChannelState.Ready, segment.State);
		Assert.Equal(1, segment.MemoryRegionCount);
		Assert.Equal(4096, segment.PageBytes);
		Assert.Equal((uint)Environment.ProcessId, segment.CreatorPid);
	}

	// 契约：API §4.1 —— 名字为空/全空白返回 InvalidArgument
	[Theory]
	[InlineData("")]
	[InlineData("   ")]
	public void Create_EmptyOrWhitespaceName_ReturnsInvalidArgument(string name)
	{
		Assert.Equal(
			SynStatus.InvalidArgument,
			RingChannel.TryCreate(name, TestSupport.DefaultOptions(), out RingChannel? segment));

		Assert.Null(segment);
	}

	// 契约：API §4.1 + §5 —— options.IsValid == false 返回 InvalidArgument（PageBytes 必须 ≥ 512）
	[Fact]
	public void Create_PageBytesBelowMinimum_ReturnsInvalidArgument()
	{
		var options = new ChannelOptions { PageBytes = 100 };

		Assert.Equal(
			SynStatus.InvalidArgument,
			RingChannel.TryCreate(TestSupport.NewSegmentName(), options, out RingChannel? segment));

		Assert.Null(segment);
	}

	// 契约：API §5 —— RingPageCount 必须 ≥ 1 且 2 × RingPageCount < 56
	[Fact]
	public void Create_RingPageCountLeavesNoDataPages_ReturnsInvalidArgument()
	{
		var options = TestSupport.DefaultOptions();
		options.RingPageCount = 28;

		Assert.Equal(
			SynStatus.InvalidArgument,
			RingChannel.TryCreate(TestSupport.NewSegmentName(), options, out RingChannel? segment));

		Assert.Null(segment);
	}

	// 契约：API §4.1 —— options 为 null 时使用默认值
	[Fact]
	public void Create_NullOptions_UsesDefaults()
	{
		string name = TestSupport.NewSegmentName();
		using var segment = TestSupport.Create(name, options: null);

		Assert.Equal(4096, segment.PageBytes);
		Assert.Equal(4, segment.Options.RingPageCount);
		Assert.Equal(1, segment.MemoryRegionCount);
	}

	// 契约：API §4.1 —— 参数先归一化，头页存归一化后的 PageBytes（向上对齐 64）
	[Fact]
	public void Create_UnalignedPageBytes_StoresNormalizedValue()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		options.PageBytes = 520;

		using var segment = TestSupport.Create(name, options);

		Assert.Equal(576, segment.PageBytes);
		Assert.Equal(576, segment.Options.PageBytes);
		Assert.Equal(576, Convert.ToInt32(segment.Snapshot().PageBytes));
	}

	// 契约：API §5 —— 归一化把 100 向上对齐到 128
	[Fact]
	public void Normalize_UnalignedPageBytes_RoundsUpToCacheLine()
	{
		var options = new ChannelOptions { PageBytes = 100 };

		ChannelOptions normalized = options.Normalize();

		Assert.Equal(128, normalized.PageBytes);
		Assert.Equal(100, options.PageBytes);
	}

	// 契约：API §4.1 —— 同名段已存在返回 BadState
	[Fact]
	public void Create_DuplicateName_ReturnsBadState()
	{
		string name = TestSupport.NewSegmentName();
		using var first = TestSupport.Create(name, TestSupport.DefaultOptions());

		Assert.Equal(
			SynStatus.BadState,
			RingChannel.TryCreate(name, TestSupport.DefaultOptions(), out RingChannel? second));

		Assert.Null(second);
	}

	// 契约：API §4.2 —— 段不存在返回 NotFound
	[Fact]
	public void Open_NonExistingSegment_ReturnsNotFound()
	{
		Assert.Equal(
			SynStatus.NotFound,
			RingChannel.TryOpen(TestSupport.NewSegmentName(), TestSupport.DefaultOptions(), out RingChannel? segment));

		Assert.Null(segment);
	}

	// 契约：API §4.2 —— expectedOptions 的 PageBytes 与头页不一致返回 InvalidArgument
	[Fact]
	public void Open_PageBytesMismatch_ReturnsInvalidArgument()
	{
		string name = TestSupport.NewSegmentName();
		using var creator = TestSupport.Create(name, TestSupport.DefaultOptions());

		var wrongOptions = TestSupport.DefaultOptions();
		wrongOptions.PageBytes = 2048;

		Assert.Equal(
			SynStatus.InvalidArgument,
			RingChannel.TryOpen(name, wrongOptions, out RingChannel? opener));

		Assert.Null(opener);
	}

	// 契约：API §4.2 —— 一段只能被成功打开一次，第二次返回 BadState
	[Fact]
	public void Open_SecondTime_ReturnsBadState()
	{
		string name = TestSupport.NewSegmentName();
		using var creator = TestSupport.Create(name, TestSupport.DefaultOptions());
		using var opener = TestSupport.Open(name, TestSupport.DefaultOptions());

		Assert.Equal(
			SynStatus.BadState,
			RingChannel.TryOpen(name, TestSupport.DefaultOptions(), out RingChannel? second));

		Assert.Null(second);
	}

	// 契约：QUICKSTART §1 + API §4.2/§4.3 —— 打开即完成握手，两端 IsPeerPresent 为真
	[Fact]
	public void Open_CompletesHandshake_PeerPresentOnBothSides()
	{
		string name = TestSupport.NewSegmentName();
		using var creator = TestSupport.Create(name, TestSupport.DefaultOptions());
		Assert.False(creator.IsPeerPresent);
		Assert.Equal(0u, creator.PeerPid);

		using var opener = TestSupport.Open(name, TestSupport.DefaultOptions());

		Assert.True(creator.IsPeerPresent);
		Assert.True(opener.IsPeerPresent);
		Assert.Equal(ChannelRole.Opener, opener.Role);
		Assert.Equal((uint)Environment.ProcessId, creator.PeerPid);
		Assert.Equal((uint)Environment.ProcessId, opener.CreatorPid);
	}

	// 契约：API §4.2 —— expectedOptions 为 null 时不校验 PageBytes，打开成功
	[Fact]
	public void Open_NullExpectedOptions_Succeeds()
	{
		string name = TestSupport.NewSegmentName();
		using var creator = TestSupport.Create(name, TestSupport.DefaultOptions());
		using var opener = TestSupport.Open(name, expectedOptions: null);

		Assert.True(opener.Alive);
		Assert.True(opener.IsPeerPresent);
	}

	// 契约：API §4.10 —— 主片头页快照字段
	[Fact]
	public void Snapshot_MainChunk_ReportsHeaderFields()
	{
		string name = TestSupport.NewSegmentName();
		using var creator = TestSupport.Create(name, TestSupport.DefaultOptions());

		ChannelHeader header = creator.Snapshot();

		Assert.Equal(0x434E5953u, Convert.ToUInt32(header.Magic));
		Assert.Equal(1, Convert.ToInt32(header.VersionMajor));
		Assert.Equal(0, Convert.ToInt32(header.VersionMinor));
		Assert.Equal(512, Convert.ToInt32(header.HeaderBytes));
		Assert.Equal(0, Convert.ToInt32(header.RegionIndex));
		Assert.Equal(1, Convert.ToInt32(header.RegionCount));
		Assert.Equal(0, Convert.ToInt32(header.PeerRegionCount));
		Assert.Equal(4096, Convert.ToInt32(header.PageBytes));
		Assert.Equal(64, Convert.ToInt32(header.PageHeaderOffset));
		Assert.Equal(56, Convert.ToInt32(header.PageCount));
		Assert.Equal(2 * 4, Convert.ToInt32(header.PageNext));
		Assert.Equal((uint)Environment.ProcessId, Convert.ToUInt32(header.CreatorPid));
		Assert.Equal(ChannelState.Ready, header.State);
		Assert.Equal(512 + 56 * 4096, Convert.ToInt32(header.RegionBytes));
	}
}
