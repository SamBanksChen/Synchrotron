namespace Synchrotron.Tests;

/// <summary>
/// 页分配、查询与栈式回收。
/// 契约来源：API §2.3/§4.7。
/// </summary>
public sealed class PageGrantTests
{
	// 契约：API §2.3/§4.7 —— 数据页从 2k 开始；TryGrantPages 返回连续页，pageNext 单调递增
	[Fact]
	public void GrantPages_Creator_ReturnsContiguousPagesAndAdvancesPageNext()
	{
		string name = TestSupport.NewSegmentName();
		using var creator = TestSupport.Create(name, TestSupport.DefaultOptions());
		uint dataStart = (uint)(2 * creator.Options.RingPageCount);

		Assert.Equal(SynStatus.Ok, creator.TryGrantPages(3, PageKind.Data, PageOwner.Creator, out uint chunk0, out uint first0));
		Assert.Equal(0u, chunk0);
		Assert.Equal(dataStart, first0);
		Assert.Equal(dataStart + 3, Convert.ToUInt32(creator.Snapshot().PageNext));

		Assert.Equal(SynStatus.Ok, creator.TryGrantPages(2, PageKind.Data, PageOwner.Creator, out uint chunk1, out uint first1));
		Assert.Equal(0u, chunk1);
		Assert.Equal(dataStart + 3, first1);
		Assert.Equal(dataStart + 5, Convert.ToUInt32(creator.Snapshot().PageNext));
	}

	// 契约：API §4.7 —— 打开方调用 TryGrantPages 返回 InvalidArgument
	[Fact]
	public void GrantPages_Opener_ReturnsInvalidArgument()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		using var creator = TestSupport.Create(name, options);
		using var opener = TestSupport.Open(name, options);

		Assert.Equal(
			SynStatus.InvalidArgument,
			opener.TryGrantPages(1, PageKind.Data, PageOwner.Opener, out _, out _));
	}

	// 契约：API §4.7 —— 查询归属/用途/首段页数
	[Fact]
	public void GetPageInfo_ReportsOwnerKindAndSpan()
	{
		string name = TestSupport.NewSegmentName();
		using var creator = TestSupport.Create(name, TestSupport.DefaultOptions());

		Assert.Equal(SynStatus.Ok, creator.TryGetPageInfo(0, 0, out PageOwner ring0Owner, out PageKind ring0Kind, out int ring0Span));
		Assert.Equal(PageOwner.Creator, ring0Owner);
		Assert.Equal(PageKind.Ring, ring0Kind);
		Assert.Equal(4, ring0Span);

		Assert.Equal(SynStatus.Ok, creator.TryGetPageInfo(0, 4, out PageOwner ring1Owner, out PageKind ring1Kind, out int ring1Span));
		Assert.Equal(PageOwner.Opener, ring1Owner);
		Assert.Equal(PageKind.Ring, ring1Kind);
		Assert.Equal(4, ring1Span);

		Assert.Equal(SynStatus.Ok, creator.TryGrantPages(3, PageKind.Data, PageOwner.Creator, out _, out uint first));
		Assert.Equal(SynStatus.Ok, creator.TryGetPageInfo(0, first, out PageOwner dataOwner, out PageKind dataKind, out int dataSpan));
		Assert.Equal(PageOwner.Creator, dataOwner);
		Assert.Equal(PageKind.Data, dataKind);
		Assert.Equal(3, dataSpan);
	}

	// 契约：API §6 —— 页耗尽返回 NoPage
	[Fact]
	public void GrantPages_Exhausted_ReturnsNoPage()
	{
		string name = TestSupport.NewSegmentName();
		using var creator = TestSupport.Create(name, TestSupport.DefaultOptions());
		int dataPageCount = Convert.ToInt32(MemoryLayout.PagesPerRegion) - 2 * creator.Options.RingPageCount;

		Assert.Equal(SynStatus.Ok, creator.TryGrantPages(dataPageCount, PageKind.Data, PageOwner.Creator, out _, out _));
		Assert.Equal(SynStatus.NoPage, creator.TryGrantPages(1, PageKind.Data, PageOwner.Creator, out _, out _));
	}

	// 契约：API §4.7 —— 释放栈顶页后 pageNext 回退，可再次分配到同一页
	[Fact]
	public void FreePages_TopSegment_RewindsPageNextAndAllowsReuse()
	{
		string name = TestSupport.NewSegmentName();
		using var creator = TestSupport.Create(name, TestSupport.DefaultOptions());
		uint dataStart = (uint)(2 * creator.Options.RingPageCount);

		Assert.Equal(SynStatus.Ok, creator.TryGrantPages(2, PageKind.Data, PageOwner.Creator, out _, out uint first));
		Assert.Equal(dataStart, first);
		Assert.Equal(SynStatus.Ok, creator.TryGrantPages(2, PageKind.Data, PageOwner.Creator, out _, out uint top));
		Assert.Equal(dataStart + 2, top);

		Assert.Equal(SynStatus.Ok, creator.TryFreePages(0, top, 2));
		Assert.Equal(top, Convert.ToUInt32(creator.Snapshot().PageNext));

		Assert.Equal(SynStatus.Ok, creator.TryGrantPages(2, PageKind.Data, PageOwner.Creator, out _, out uint reused));
		Assert.Equal(top, reused);
	}

	// 契约：API §4.7 —— 释放中间段只标记 Free，pageNext 不回退、空间不被 bump 复用
	[Fact]
	public void FreePages_MiddleSegment_LeavesHoleWithoutRewinding()
	{
		string name = TestSupport.NewSegmentName();
		using var creator = TestSupport.Create(name, TestSupport.DefaultOptions());
		uint dataStart = (uint)(2 * creator.Options.RingPageCount);

		Assert.Equal(SynStatus.Ok, creator.TryGrantPages(3, PageKind.Data, PageOwner.Creator, out _, out uint middle));
		Assert.Equal(dataStart, middle);
		Assert.Equal(SynStatus.Ok, creator.TryGrantPages(2, PageKind.Data, PageOwner.Creator, out _, out _));
		uint pageNextBefore = Convert.ToUInt32(creator.Snapshot().PageNext);

		Assert.Equal(SynStatus.Ok, creator.TryFreePages(0, middle, 3));

		Assert.Equal(pageNextBefore, Convert.ToUInt32(creator.Snapshot().PageNext));
		Assert.Equal(SynStatus.Ok, creator.TryGetPageInfo(0, middle, out _, out PageKind kind, out _));
		Assert.Equal(PageKind.Free, kind);

		Assert.Equal(SynStatus.Ok, creator.TryGrantPages(1, PageKind.Data, PageOwner.Creator, out _, out uint nextAllocated));
		Assert.Equal(pageNextBefore, nextAllocated);
	}

	// 契约：API §4.7/§6 —— 引用本进程未映射的片返回 NoRegion
	[Fact]
	public void GetPageInfo_UnmappedChunk_ReturnsNoRegion()
	{
		string name = TestSupport.NewSegmentName();
		using var creator = TestSupport.Create(name, TestSupport.DefaultOptions());

		Assert.Equal(
			SynStatus.NoRegion,
			creator.TryGetPageInfo(1, 0, out _, out _, out _));
	}

	// 契约：API §4.7 —— 页表只有一个写者：打开方调用 TryFreePages 返回 InvalidArgument，页表项不变
	[Fact]
	public void FreePages_Opener_ReturnsInvalidArgument()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		using var creator = TestSupport.Create(name, options);
		using var opener = TestSupport.Open(name, options);

		Assert.Equal(SynStatus.Ok, creator.TryGrantPages(2, PageKind.Data, PageOwner.Opener, out uint chunkIndex, out uint first));
		uint pageNextBefore = Convert.ToUInt32(creator.Snapshot().PageNext);

		Assert.Equal(SynStatus.InvalidArgument, opener.TryFreePages(chunkIndex, first, 2));

		Assert.Equal(pageNextBefore, Convert.ToUInt32(creator.Snapshot().PageNext));
		Assert.Equal(SynStatus.Ok, creator.TryGetPageInfo(chunkIndex, first, out PageOwner owner, out PageKind kind, out int span));
		Assert.Equal(PageOwner.Opener, owner);
		Assert.Equal(PageKind.Data, kind);
		Assert.Equal(2, span);
	}

	// 契约：API §4.7 —— 创建方可代打开方回收：清页表项，栈顶则回退 pageNext
	[Fact]
	public void FreePages_CreatorCollectsOpenerRange_RewindsAndClears()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		using var creator = TestSupport.Create(name, options);
		using var opener = TestSupport.Open(name, options);

		Assert.Equal(SynStatus.Ok, creator.TryGrantPages(2, PageKind.Data, PageOwner.Opener, out uint chunkIndex, out uint first));

		Assert.Equal(SynStatus.Ok, creator.TryFreePages(chunkIndex, first, 2));

		Assert.Equal(first, Convert.ToUInt32(creator.Snapshot().PageNext));
		Assert.Equal(SynStatus.Ok, creator.TryGetPageInfo(chunkIndex, first, out _, out PageKind kind, out _));
		Assert.Equal(PageKind.Free, kind);
	}

	// 契约：API §4.7 —— count 必须等于授予时的页数；大于或小于都返回 InvalidArgument 且不破坏页表
	[Fact]
	public void FreePages_CountMismatch_ReturnsInvalidArgument()
	{
		string name = TestSupport.NewSegmentName();
		using var creator = TestSupport.Create(name, TestSupport.DefaultOptions());

		Assert.Equal(SynStatus.Ok, creator.TryGrantPages(2, PageKind.Data, PageOwner.Creator, out uint chunkIndex, out uint first));
		uint pageNextBefore = Convert.ToUInt32(creator.Snapshot().PageNext);

		Assert.Equal(SynStatus.InvalidArgument, creator.TryFreePages(chunkIndex, first, 3));
		Assert.Equal(SynStatus.InvalidArgument, creator.TryFreePages(chunkIndex, first, 1));

		Assert.Equal(pageNextBefore, Convert.ToUInt32(creator.Snapshot().PageNext));
		Assert.Equal(SynStatus.Ok, creator.TryGetPageInfo(chunkIndex, first, out _, out PageKind kind, out int span));
		Assert.Equal(PageKind.Data, kind);
		Assert.Equal(2, span);
	}

	// 契约：API §4.7 —— 从续页起释放不合法（不是首项，flags 为 0），返回 InvalidArgument
	[Fact]
	public void FreePages_ContinuationPage_ReturnsInvalidArgument()
	{
		string name = TestSupport.NewSegmentName();
		using var creator = TestSupport.Create(name, TestSupport.DefaultOptions());

		Assert.Equal(SynStatus.Ok, creator.TryGrantPages(3, PageKind.Data, PageOwner.Creator, out uint chunkIndex, out uint first));

		Assert.Equal(SynStatus.InvalidArgument, creator.TryFreePages(chunkIndex, first + 1, 2));
		Assert.Equal(SynStatus.Ok, creator.TryGetPageInfo(chunkIndex, first, out _, out PageKind kind, out int span));
		Assert.Equal(PageKind.Data, kind);
		Assert.Equal(3, span);
	}

	// 契约：API §4.7 —— 登记时 count 必须等于授予的连续页数
	[Fact]
	public void RegisterOwnPages_WrongCount_ReturnsInvalidArgument()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		using var creator = TestSupport.Create(name, options);
		using var opener = TestSupport.Open(name, options);

		Assert.Equal(SynStatus.Ok, creator.TryGrantPages(2, PageKind.Data, PageOwner.Opener, out uint chunkIndex, out uint first));

		Assert.Equal(SynStatus.InvalidArgument, opener.TryRegisterOwnPages(chunkIndex, first, 3));
		Assert.Equal(SynStatus.InvalidArgument, opener.TryRegisterOwnPages(chunkIndex, first, 1));
		Assert.Equal(SynStatus.Ok, opener.TryRegisterOwnPages(chunkIndex, first, 2));
		Assert.Equal(SynStatus.Ok, opener.TryRegisterOwnPages(chunkIndex, first, 2));	// 重复登记幂等
	}

	// 契约：API §4.7 —— 只能登记页表项已标记为本进程所有的页
	[Fact]
	public void RegisterOwnPages_NotOwned_ReturnsInvalidArgument()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		using var creator = TestSupport.Create(name, options);
		using var opener = TestSupport.Open(name, options);

		Assert.Equal(SynStatus.Ok, creator.TryGrantPages(2, PageKind.Data, PageOwner.Creator, out uint chunkIndex, out uint first));

		Assert.Equal(SynStatus.InvalidArgument, opener.TryRegisterOwnPages(chunkIndex, first, 2));
	}

	// 契约：API §4.7 —— 未登记的区间不可移除
	[Fact]
	public void UnregisterOwnPages_NotRegistered_ReturnsInvalidArgument()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		using var creator = TestSupport.Create(name, options);
		using var opener = TestSupport.Open(name, options);

		Assert.Equal(SynStatus.Ok, creator.TryGrantPages(1, PageKind.Data, PageOwner.Opener, out uint chunkIndex, out uint first));

		Assert.Equal(SynStatus.InvalidArgument, opener.TryUnregisterOwnPages(chunkIndex, first));
	}
}
