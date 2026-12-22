namespace Synchrotron.Tests;

/// <summary>
/// 记录写入、零拷贝视图、跨页拷贝与释放。
/// 契约来源：API §4.7/§4.8/§7、QUICKSTART §3。
/// </summary>
public sealed class RecordTests
{
	// 契约：API §4.8/§7 —— 单页记录写入与读回一致，视图可零拷贝访问
	[Fact]
	public void WriteRecord_SinglePage_ReadsBackSameContent()
	{
		string name = TestSupport.NewSegmentName();
		using var creator = TestSupport.Create(name, TestSupport.DefaultOptions());
		byte[] data = new byte[100];
		for (int i = 0; i < data.Length; i++)
			data[i] = (byte)(i * 3 + 1);

		Assert.Equal(SynStatus.Ok, creator.TryWriteRecord(data, out RecordRef record));
		Assert.Equal(0u, record.RegionIndex);
		Assert.Equal(data.Length, record.Length);
		Assert.NotEqual(0UL, (ulong)record.Generation);

		Assert.Equal(SynStatus.Ok, creator.TryGetRecord(record, out RecordView view));
		Assert.Equal(data.Length, view.Length);
		Assert.True(view.Alive);
		Assert.True(view.IsContiguous);
		Assert.Equal(1, view.ChunkCount);
		Assert.True(view.AsSpan().SequenceEqual(data), "契约：单页记录 AsSpan() 可读出完整数据。");

		Assert.Equal(data, view.ToArray());
	}

	// 契约：API §4.8 —— TryCopyRecord 两个重载都能拷贝出原数据
	[Fact]
	public void CopyRecord_CopiesWholePayload()
	{
		string name = TestSupport.NewSegmentName();
		using var creator = TestSupport.Create(name, TestSupport.DefaultOptions());
		byte[] data = new byte[300];
		Random.Shared.NextBytes(data);
		Assert.Equal(SynStatus.Ok, creator.TryWriteRecord(data, out RecordRef record));

		byte[] destination = new byte[data.Length];
		Assert.Equal(SynStatus.Ok, creator.TryCopyRecord(record, destination));
		Assert.Equal(data, destination);

		Assert.Equal(SynStatus.Ok, creator.TryCopyRecord(record, out byte[] payload));
		Assert.Equal(data, payload);
	}

	// 契约：API §4.8/§7 + QUICKSTART §3 —— 跨页记录 ChunkCount > 1，拷贝内容一致
	[Fact]
	public void WriteRecord_CrossPage_CopiesConsistently()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		options.PageBytes = 4096;
		using var creator = TestSupport.Create(name, options);
		byte[] data = new byte[9000];
		for (int i = 0; i < data.Length; i++)
			data[i] = (byte)(i * 7 + 5);

		Assert.Equal(SynStatus.Ok, creator.TryWriteRecord(data, out RecordRef record));
		Assert.Equal(SynStatus.Ok, creator.TryGetRecord(record, out RecordView view));

		Assert.True(view.ChunkCount > 1, "契约：9000 字节记录在 4096 字节页上必须跨页。");
		Assert.False(view.IsContiguous);
		Assert.Equal(data.Length, view.Length);
		Assert.Equal(data, view.ToArray());

		byte[] destination = new byte[data.Length];
		Assert.Equal(SynStatus.Ok, creator.TryCopyRecord(record, destination));
		Assert.Equal(data, destination);
	}

	// 契约：API §7 + 常见坑 #5 —— 跨页记录调用 AsSpan() 抛 InvalidOperationException
	[Fact]
	public void RecordView_AsSpan_CrossPage_ThrowsInvalidOperation()
	{
		string name = TestSupport.NewSegmentName();
		using var creator = TestSupport.Create(name, TestSupport.DefaultOptions());
		byte[] data = new byte[9000];

		Assert.Equal(SynStatus.Ok, creator.TryWriteRecord(data, out RecordRef record));
		Assert.Equal(SynStatus.Ok, creator.TryGetRecord(record, out RecordView view));

		Assert.Throws<InvalidOperationException>(() =>
		{
			_ = view.AsSpan();
		});
	}

	// 契约：API §4.8/§7 —— 释放后 TryGetRecord 返回 BadState，既有视图 Alive 变 false
	[Fact]
	public void ReleaseRecord_ThenGetRecord_ReturnsBadStateAndViewNotAlive()
	{
		string name = TestSupport.NewSegmentName();
		using var creator = TestSupport.Create(name, TestSupport.DefaultOptions());
		byte[] data = new byte[64];
		Assert.Equal(SynStatus.Ok, creator.TryWriteRecord(data, out RecordRef record));
		Assert.Equal(SynStatus.Ok, creator.TryGetRecord(record, out RecordView view));
		Assert.True(view.Alive);

		Assert.Equal(SynStatus.Ok, creator.TryReleaseRecord(record));

		Assert.False(view.Alive, "契约：释放后视图实时读到首页代数不匹配。");
		Assert.Equal(SynStatus.BadState, creator.TryGetRecord(record, out _));
	}

	// 契约：API §4.7/§4.8 —— 区间最后一条记录释放后整段页回收（栈顶则 pageNext 回退）
	[Fact]
	public void ReleaseRecord_LastInRange_ReclaimsPages()
	{
		string name = TestSupport.NewSegmentName();
		using var creator = TestSupport.Create(name, TestSupport.DefaultOptions());
		uint dataStart = (uint)(2 * creator.Options.RingPageCount);
		byte[] data = new byte[32];

		Assert.Equal(SynStatus.Ok, creator.TryWriteRecord(data, out RecordRef record));
		Assert.True(Convert.ToUInt32(creator.Snapshot().PageNext) > dataStart);

		Assert.Equal(SynStatus.Ok, creator.TryReleaseRecord(record));

		Assert.Equal(dataStart, Convert.ToUInt32(creator.Snapshot().PageNext));
	}

	// 契约：API §4.8/§6 —— 引用未映射片返回 NoRegion
	[Fact]
	public void GetRecord_UnmappedRegion_ReturnsNoRegion()
	{
		string name = TestSupport.NewSegmentName();
		using var creator = TestSupport.Create(name, TestSupport.DefaultOptions());
		var record = new RecordRef(regionIndex: 3, pageIndex: 8, offset: 0, length: 16, generation: 1);

		Assert.Equal(SynStatus.NoRegion, creator.TryGetRecord(record, out _));
	}

	// 契约：API §4.8 —— TryCopyRecord 目标缓冲区不足返回 PayloadTooLarge
	[Fact]
	public void TryCopyRecord_DestinationTooSmall_ReturnsPayloadTooLarge()
	{
		string name = TestSupport.NewSegmentName();
		using var creator = TestSupport.Create(name, TestSupport.DefaultOptions());
		byte[] data = new byte[100];
		Assert.Equal(SynStatus.Ok, creator.TryWriteRecord(data, out RecordRef record));

		byte[] small = new byte[50];
		Assert.Equal(SynStatus.PayloadTooLarge, creator.TryCopyRecord(record, small));
	}

	// 契约：API §4.8 —— 数据为空返回 InvalidArgument
	[Fact]
	public void WriteRecord_EmptyData_ReturnsInvalidArgument()
	{
		string name = TestSupport.NewSegmentName();
		using var creator = TestSupport.Create(name, TestSupport.DefaultOptions());

		Assert.Equal(SynStatus.InvalidArgument, creator.TryWriteRecord(ReadOnlySpan<byte>.Empty, out _));
	}

	// 契约：API §4.8 分配策略第 2 步 —— 打开方无已登记页时写记录返回 NoPage
	[Fact]
	public void WriteRecord_OpenerWithoutRegisteredPages_ReturnsNoPage()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		using var creator = TestSupport.Create(name, options);
		using var opener = TestSupport.Open(name, options);

		Assert.Equal(SynStatus.NoPage, opener.TryWriteRecord(new byte[16], out _));
	}

	// 契约：API §4.7/§4.8 + QUICKSTART §4 —— 打开方登记创建方授予的页后可写记录，创建方可读回
	[Fact]
	public void WriteRecord_OpenerAfterRegisteringGrantedPages_Succeeds()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		using var creator = TestSupport.Create(name, options);
		using var opener = TestSupport.Open(name, options);
		byte[] data = [9, 8, 7, 6, 5];

		Assert.Equal(
			SynStatus.Ok,
			creator.TryGrantPages(1, PageKind.Data, PageOwner.Opener, out uint chunkIndex, out uint firstPage));
		Assert.Equal(SynStatus.Ok, opener.TryRegisterOwnPages(chunkIndex, firstPage, 1));

		Assert.Equal(SynStatus.Ok, opener.TryWriteRecord(data, out RecordRef record));
		Assert.Equal(SynStatus.Ok, creator.TryGetRecord(record, out RecordView view));
		Assert.Equal(data, view.ToArray());
	}

	// 契约：API §4.7/§4.8 —— 打开方释放记录只移除本地登记，不写共享页表；记录本身仍可被创建方读取
	[Fact]
	public void ReleaseRecord_Opener_OnlyUnregistersLocally()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		using var creator = TestSupport.Create(name, options);
		using var opener = TestSupport.Open(name, options);
		byte[] data = [1, 2, 3, 4];

		Assert.Equal(
			SynStatus.Ok,
			creator.TryGrantPages(1, PageKind.Data, PageOwner.Opener, out uint chunkIndex, out uint firstPage));
		Assert.Equal(SynStatus.Ok, opener.TryRegisterOwnPages(chunkIndex, firstPage, 1));
		Assert.Equal(SynStatus.Ok, opener.TryWriteRecord(data, out RecordRef record));
		uint pageNextBefore = Convert.ToUInt32(creator.Snapshot().PageNext);

		Assert.Equal(SynStatus.Ok, opener.TryReleaseRecord(record));

		// 页表项未变：创建方仍需读回该记录，回收由调用方协议通知创建方代办。
		Assert.Equal(pageNextBefore, Convert.ToUInt32(creator.Snapshot().PageNext));
		Assert.Equal(SynStatus.Ok, creator.TryGetRecord(record, out RecordView view));
		Assert.Equal(data, view.ToArray());
		Assert.Equal(SynStatus.InvalidArgument, opener.TryUnregisterOwnPages(chunkIndex, firstPage));	// 已放手
	}

	// 契约：API §4.7/§4.8 —— 创建方回收打开方区间后，打开方再次写记录不会写进别人的页
	[Fact]
	public void WriteRecord_OpenerAfterCreatorReclaimedPages_ReturnsNoPage()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		using var creator = TestSupport.Create(name, options);
		using var opener = TestSupport.Open(name, options);

		Assert.Equal(
			SynStatus.Ok,
			creator.TryGrantPages(1, PageKind.Data, PageOwner.Opener, out uint chunkIndex, out uint firstPage));
		Assert.Equal(SynStatus.Ok, opener.TryRegisterOwnPages(chunkIndex, firstPage, 1));
		Assert.Equal(SynStatus.Ok, creator.TryFreePages(chunkIndex, firstPage, 1));

		Assert.Equal(SynStatus.NoPage, opener.TryWriteRecord(new byte[16], out _));
		Assert.Equal(SynStatus.NoPage, opener.TryWriteRecord(new byte[16], out _));
	}
}
