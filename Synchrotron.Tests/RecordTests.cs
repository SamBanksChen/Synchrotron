namespace Synchrotron.Tests;

/// <summary>
/// 契约来源：docs/Api/API_CSharp.md 的 RingChannel（TryCreate / TryOpen / 属性 / 批次 / 记录 / 持久片与压缩）条目、RecordBatch、RecordRef；
/// 以及 docs/Guide/MEMORY_CONTRACT.md §1。
/// </summary>
public sealed class RecordTests
{
    // ------------------------------------------------------------------
    // 帮助方法
    // ------------------------------------------------------------------

    private static string NewName() => "synchrotron.test." + Guid.NewGuid().ToString("N");

    private static ChannelOptions MakeOptions(bool autoGrow = false, int regionBytes = 4096, ulong maxTotalBytes = 0) => new()
    {
        RingBytes = 16384,
        RegionBytes = regionBytes,
        MainDataBytes = 0,
        MaxTotalBytes = maxTotalBytes,
        AutoGrow = autoGrow,
    };

    private static RingChannel MustCreate(string name, ChannelOptions options)
    {
        SynStatus status = RingChannel.TryCreate(name, options, out RingChannel? channel);
        Assert.Equal(SynStatus.Ok, status);
        Assert.NotNull(channel);
        return channel!;
    }

    private static RingChannel MustOpen(string name, ChannelOptions? expected = null)
    {
        SynStatus status = RingChannel.TryOpen(name, expected, out RingChannel? channel);
        Assert.Equal(SynStatus.Ok, status);
        Assert.NotNull(channel);
        return channel!;
    }

    private static byte[] MakePattern(int length)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < data.Length; i++)
            data[i] = (byte)((i * 37 + 11) & 0xFF);
        return data;
    }

    // ------------------------------------------------------------------
    // 方向 1：默认 AutoGrow=false，TryCreate 只建主片
    // ------------------------------------------------------------------

    [Fact]
    public void Create_DefaultOptions_BuildsOnlyMainRegion()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions());
        try
        {
            // 契约：API RingChannel.TryCreate —— TryCreate 只创建主片（不预创建数据片）；成功时 Role==Creator、MappedRegionCount==1、OwnedRegionCount==0、AllocatedBytes==0
            Assert.Equal(ChannelRole.Creator, creator.Role);
            Assert.Equal(1, creator.MappedRegionCount);
            Assert.Equal(0, creator.OwnedRegionCount);
            Assert.Equal(0UL, creator.AllocatedBytes);
        }
        finally
        {
            creator.Dispose();
        }
    }

    [Fact]
    public void RentBatch_NoHoleAndAutoGrowFalse_ReturnsNoPage()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: false));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));

            // 契约：API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch —— 分配失败：无洞且 AutoGrow == false 返回 NoPage
            SynStatus status = creator.TryRent(batch, 100, out _, out _);
            Assert.Equal(SynStatus.NoPage, status);
        }
        finally
        {
            creator.Dispose();
        }
    }

    [Fact]
    public void RentNoBatch_NoRegionAndAutoGrowFalse_ReturnsNoPage()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: false));
        try
        {
            // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 无批次 TryRent：无洞且 AutoGrow == false 返回 NoPage
            SynStatus status = creator.TryRent(100, out _, out _);
            Assert.Equal(SynStatus.NoPage, status);
        }
        finally
        {
            creator.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // 方向 2：AutoGrow=true 自动加临时片，记录与视图形态
    // ------------------------------------------------------------------

    // ------------------------------------------------------------------
    // 方向 3：TryRent 参数校验
    // ------------------------------------------------------------------

    [Fact]
    public void RentBatch_NonPositivePayload_ReturnsInvalidArgument()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));

            // 契约：API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch —— TryRent(batch, ...) 中 payloadBytes <= 0 返回 InvalidArgument
            Assert.Equal(SynStatus.InvalidArgument, creator.TryRent(batch, 0, out _, out _));
            Assert.Equal(SynStatus.InvalidArgument, creator.TryRent(batch, -1, out _, out _));
        }
        finally
        {
            creator.Dispose();
        }
    }

    [Fact]
    public void RentBatch_PayloadOverMaxBlock_ReturnsPayloadTooLarge()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 1024));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));

            // 契约：MEMORY_CONTRACT §1.3 / API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch —— 数据片单块最大载荷 = RegionBytes - 512 - 8 = 504；超过返回 PayloadTooLarge
            int payloadBytes = 1024 - 512 - 8 + 1;
            SynStatus status = creator.TryRent(batch, payloadBytes, out _, out _);
            Assert.Equal(SynStatus.PayloadTooLarge, status);
        }
        finally
        {
            creator.Dispose();
        }
    }

    [Fact]
    public void RentNoBatch_NonPositivePayload_ReturnsInvalidArgument()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 无批次 TryRent：payloadBytes <= 0 返回 InvalidArgument
            Assert.Equal(SynStatus.InvalidArgument, creator.TryRent(0, out _, out _));
            Assert.Equal(SynStatus.InvalidArgument, creator.TryRent(-1, out _, out _));
        }
        finally
        {
            creator.Dispose();
        }
    }

    [Fact]
    public void RentNoBatch_PayloadOverMaxBlock_ReturnsPayloadTooLarge()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 1024));
        try
        {
            // 契约：MEMORY_CONTRACT §1.3 / API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 数据片单块最大载荷 = RegionBytes - 512 - 8 = 504；超过返回 PayloadTooLarge
            int payloadBytes = 1024 - 512 - 8 + 1;
            SynStatus status = creator.TryRent(payloadBytes, out _, out _);
            Assert.Equal(SynStatus.PayloadTooLarge, status);
        }
        finally
        {
            creator.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // 方向 4：TryReleaseBatch
    // ------------------------------------------------------------------

    [Fact]
    public void ReleaseBatch_ThenGetRecord_ReturnsBadState()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 100, out RecordRef record, out _));
            Assert.Equal(SynStatus.Ok, creator.TryReleaseBatch(batch));

            // 契约：API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch —— 释放后旧 RecordRef 失效：TryGetRecord 返回 BadState
            Assert.Equal(SynStatus.BadState, creator.TryGetRecord(record, out _));
        }
        finally
        {
            creator.Dispose();
        }
    }

    [Fact]
    public void ReleaseBatch_RepeatedCall_ReturnsOk()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 100, out _, out _));
            Assert.Equal(SynStatus.Ok, creator.TryReleaseBatch(batch));

            // 契约：API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch —— 同一批次重复调用 TryReleaseBatch 返回 Ok（幂等）
            Assert.Equal(SynStatus.Ok, creator.TryReleaseBatch(batch));
        }
        finally
        {
            creator.Dispose();
        }
    }

    [Fact]
    public void ReleaseBatch_ReleasedBatch_RentReturnsBadState()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 100, out _, out _));
            Assert.Equal(SynStatus.Ok, creator.TryReleaseBatch(batch));

            // 契约：API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch —— 已释放批次再传给 TryRent 返回 BadState
            Assert.Equal(SynStatus.BadState, creator.TryRent(batch, 100, out _, out _));
        }
        finally
        {
            creator.Dispose();
        }
    }

    [Fact]
    public void ReleaseBatch_TempRegion_NotDestroyed()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 100, out _, out _));
            Assert.Equal(SynStatus.Ok, creator.TryReleaseBatch(batch));

            // 契约：API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch / RingChannel.TryAddPersistentRegion/TryCompact —— 批次内新建的临时片只记录不销毁，留给手动 TryCompact 回收
            Assert.Equal(1, creator.OwnedRegionCount);
            Assert.Equal((ulong)4096, creator.AllocatedBytes);
        }
        finally
        {
            creator.Dispose();
        }
    }

    [Fact]
    public void Batch_EmptyOrUnknownHandle_RentAndReleaseReturnBadState()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            RecordBatch empty = default;
            RecordBatch unknown = new RecordBatch(uint.MaxValue);

            // 契约：API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch / RecordBatch —— 批次句柄为空、未知或已释放 → TryRent / TryReleaseBatch 返回 BadState
            Assert.Equal(SynStatus.BadState, creator.TryRent(empty, 100, out _, out _));
            Assert.Equal(SynStatus.BadState, creator.TryRent(unknown, 100, out _, out _));
            Assert.Equal(SynStatus.BadState, creator.TryReleaseBatch(empty));
            Assert.Equal(SynStatus.BadState, creator.TryReleaseBatch(unknown));
        }
        finally
        {
            creator.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // 方向 5：TryReleaseRecord
    // ------------------------------------------------------------------

    [Fact]
    public void ReleaseRecord_ThenGetRecord_ReturnsBadState()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryRent(100, out RecordRef record, out _));

            // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 属主手动归还返回 Ok
            Assert.Equal(SynStatus.Ok, creator.TryReleaseRecord(record));
            // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 归还后同一 RecordRef 的 TryGetRecord 返回 BadState
            Assert.Equal(SynStatus.BadState, creator.TryGetRecord(record, out _));
        }
        finally
        {
            creator.Dispose();
        }
    }

    [Fact]
    public void ReleaseRecord_RepeatedCall_ReturnsBadState()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryRent(100, out RecordRef record, out _));
            Assert.Equal(SynStatus.Ok, creator.TryReleaseRecord(record));

            // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 块头校验失败（重复归还）返回 BadState
            Assert.Equal(SynStatus.BadState, creator.TryReleaseRecord(record));
        }
        finally
        {
            creator.Dispose();
        }
    }

    [Fact]
    public void ReleaseRecord_NonOwner_ReturnsInvalidArgument()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        RingChannel? opener = null;
        try
        {
            opener = MustOpen(name, null);
            Assert.Equal(SynStatus.Ok, creator.TryRent(100, out RecordRef record, out _));
            // 先让打开方完成对该片的懒映射，排除“片尚未映射”的干扰
            Assert.Equal(SynStatus.Ok, opener.TryGetRecord(record, out _));

            // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 只有块的属主可以归还：引用所在片不属于本实例 → InvalidArgument
            Assert.Equal(SynStatus.InvalidArgument, opener.TryReleaseRecord(record));
        }
        finally
        {
            opener?.Dispose();
            creator.Dispose();
        }
    }

    [Fact]
    public void ReleaseRecord_InvalidReferenceArguments_ReturnsInvalidArgument()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryRent(100, out RecordRef record, out _));
            uint region = record.RegionIndex;

            RecordRef zeroLength = new RecordRef(region, record.Offset, 0, record.Generation);
            RecordRef negativeOffset = new RecordRef(region, -16, 16, record.Generation);
            RecordRef unalignedOffset = new RecordRef(region, 520, 16, record.Generation);

            // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 引用参数校验：Length <= 0、Offset < 0、Offset % 16 != 0 → InvalidArgument
            Assert.Equal(SynStatus.InvalidArgument, creator.TryReleaseRecord(zeroLength));
            Assert.Equal(SynStatus.InvalidArgument, creator.TryReleaseRecord(negativeOffset));
            Assert.Equal(SynStatus.InvalidArgument, creator.TryReleaseRecord(unalignedOffset));
        }
        finally
        {
            creator.Dispose();
        }
    }

    [Fact]
    public void RecordRef_Default_IsEmpty()
    {
        // 契约：API RecordRef —— default(RecordRef) 的 IsEmpty == true；Generation == 0 表示空闲或未初始化
        Assert.True(default(RecordRef).IsEmpty);
        Assert.True(new RecordRef(1, 512, 16, 0).IsEmpty);
    }

    // ------------------------------------------------------------------
    // 方向 7：批次回收跳过已手动释放的块且不误伤新块
    // ------------------------------------------------------------------

    [Fact]
    public void ReleaseBatch_SkipsManuallyReleasedBlock_KeepsNewBlockReadable()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 100, out RecordRef recordA, out _));
            Assert.Equal(SynStatus.Ok, creator.TryReleaseRecord(recordA));
            // 无批次租用，可能复用 recordA 所在位置（同一 offset 但新代数）
            Assert.Equal(SynStatus.Ok, creator.TryRent(100, out RecordRef recordB, out _));
            Assert.Equal(SynStatus.Ok, creator.TryReleaseBatch(batch));

            // 契约：API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch —— 批次回收遍历记录：已被手动释放或已被复用的块（校验不符）跳过，不动块头
            Assert.Equal(SynStatus.Ok, creator.TryGetRecord(recordB, out _));
        }
        finally
        {
            creator.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // 方向 8：持久片
    // ------------------------------------------------------------------

    [Fact]
    public void RentBatch_WithOnlyPersistentRegionAndAutoGrowFalse_ReturnsNoPage()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: false, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryAddPersistentRegion());
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));

            // 契约：API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch / RingChannel.TryAddPersistentRegion/TryCompact —— TryRent(batch, ...) 只在临时片分配，不会选中持久片；无临时片且 AutoGrow==false → NoPage
            SynStatus status = creator.TryRent(batch, 100, out _, out _);
            Assert.Equal(SynStatus.NoPage, status);
        }
        finally
        {
            creator.Dispose();
        }
    }

    [Fact]
    public void RentBatch_PersistentRegionWithAutoGrowTrue_AllocatesInTempRegion()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryAddPersistentRegion());
            // 此时唯一拥有的片是持久片，无批次租用只能落在持久片中
            Assert.Equal(SynStatus.Ok, creator.TryRent(100, out RecordRef persistentRecord, out _));
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));

            // 契约：API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch / RingChannel.TryAddPersistentRegion/TryCompact —— 批次租用不会选中持久片（即使其有空闲洞）；AutoGrow 新建临时片，片号不同
            SynStatus status = creator.TryRent(batch, 100, out RecordRef batchRecord, out _);
            Assert.Equal(SynStatus.Ok, status);
            Assert.NotEqual(persistentRecord.RegionIndex, batchRecord.RegionIndex);
            Assert.Equal(2, creator.OwnedRegionCount);
        }
        finally
        {
            creator.Dispose();
        }
    }

    [Fact]
    public void Compact_PersistentRegion_NotDestroyed()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: false, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryAddPersistentRegion());
            Assert.Equal(SynStatus.Ok, creator.TryRent(100, out RecordRef record, out _));
            Assert.Equal(SynStatus.Ok, creator.TryReleaseRecord(record));

            // 契约：API RingChannel.TryAddPersistentRegion/TryCompact —— 持久片永不参与 TryCompact 销毁（即便完全空闲）
            Assert.Equal(SynStatus.Ok, creator.TryCompact());
            Assert.Equal(1, creator.OwnedRegionCount);
            Assert.Equal((ulong)4096, creator.AllocatedBytes);
        }
        finally
        {
            creator.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // 方向 9：压缩
    // ------------------------------------------------------------------

    [Fact]
    public void Compact_FreeTempRegion_DestroyedAndAccountingReset()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 100, out _, out _));
            Assert.Equal(SynStatus.Ok, creator.TryReleaseBatch(batch));

            // 契约：API RingChannel.TryAddPersistentRegion/TryCompact —— TryCompact 销毁本侧完全空闲的临时片并原子扣减 AllocatedBytes
            Assert.Equal(SynStatus.Ok, creator.TryCompact());
            Assert.Equal(0, creator.OwnedRegionCount);
            Assert.Equal(0UL, creator.AllocatedBytes);
        }
        finally
        {
            creator.Dispose();
        }
    }

    [Fact]
    public void Compact_LiveBlock_RegionKept()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 100, out RecordRef record, out _));

            // 契约：API RingChannel.TryAddPersistentRegion/TryCompact —— 仅片完全空闲（无任何存活块）时才销毁；仍有存活块时保留该片
            Assert.Equal(SynStatus.Ok, creator.TryCompact());
            Assert.Equal(1, creator.OwnedRegionCount);
            Assert.Equal((ulong)4096, creator.AllocatedBytes);
            Assert.Equal(SynStatus.Ok, creator.TryGetRecord(record, out _));
        }
        finally
        {
            creator.Dispose();
        }
    }

    [Fact]
    public void Compact_OldRecordRef_GetRecordNotOk()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 100, out RecordRef record, out _));
            Assert.Equal(SynStatus.Ok, creator.TryReleaseBatch(batch));
            Assert.Equal(SynStatus.Ok, creator.TryCompact());

            // 契约：API RingChannel.TryAddPersistentRegion/TryCompact —— 压缩后对该片的旧引用，TryGetRecord 通常返回 NoRegion 或 BadState（不为 Ok）
            Assert.NotEqual(SynStatus.Ok, creator.TryGetRecord(record, out _));
        }
        finally
        {
            creator.Dispose();
        }
    }

    [Fact]
    public void Compact_ThenRent_UsesNewRegionIndex()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch1));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch1, 100, out RecordRef oldRecord, out _));
            Assert.Equal(SynStatus.Ok, creator.TryReleaseBatch(batch1));
            Assert.Equal(SynStatus.Ok, creator.TryCompact());

            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch2));
            SynStatus status = creator.TryRent(batch2, 100, out RecordRef newRecord, out _);

            // 契约：API RingChannel.TryAddPersistentRegion/TryCompact / MEMORY_CONTRACT §1.1 —— 压缩后可再次加片；压缩销毁的片号不复用（片号单调递增）
            Assert.Equal(SynStatus.Ok, status);
            Assert.NotEqual(oldRecord.RegionIndex, newRecord.RegionIndex);
            Assert.Equal(1, creator.OwnedRegionCount);
        }
        finally
        {
            creator.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // 方向 9：MaxTotalBytes
    // ------------------------------------------------------------------

    [Fact]
    public void MaxTotalBytes_AutoGrowExceeded_ReturnsFull()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 1024, maxTotalBytes: 1024));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            // 第一块 400B 占用 align16(8+400)=416B，片内数据区 512B 仅剩 96B，放不下第二块 416B，必须加片
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 400, out _, out _));

            // 契约：API RingChannel.MaxPayloadBytes/MaxTotalBytes / RingChannel.TryBeginBatch/TryRent/TryReleaseBatch —— 加片会超过 MaxTotalBytes 返回 Full，不加片也不改变 AllocatedBytes
            SynStatus status = creator.TryRent(batch, 400, out _, out _);
            Assert.Equal(SynStatus.Full, status);
            Assert.Equal(1, creator.OwnedRegionCount);
            Assert.Equal((ulong)1024, creator.AllocatedBytes);
        }
        finally
        {
            creator.Dispose();
        }
    }

    [Fact]
    public void MaxTotalBytes_AddPersistentRegionExceeded_ReturnsFull()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: false, regionBytes: 1024, maxTotalBytes: 1024));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryAddPersistentRegion());

            // 契约：API RingChannel.TryAddPersistentRegion/TryCompact —— TryAddPersistentRegion 同样受 MaxTotalBytes 约束：AllocatedBytes + RegionBytes > MaxTotalBytes → Full（不创建）
            SynStatus status = creator.TryAddPersistentRegion();
            Assert.Equal(SynStatus.Full, status);
            Assert.Equal(1, creator.OwnedRegionCount);
            Assert.Equal((ulong)1024, creator.AllocatedBytes);
        }
        finally
        {
            creator.Dispose();
        }
    }

    [Fact]
    public void MaxTotalBytes_AfterReleaseAndCompact_AllowsNewRegion()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 1024, maxTotalBytes: 1024));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 400, out _, out _));
            Assert.Equal(SynStatus.Full, creator.TryRent(batch, 400, out _, out _));
            Assert.Equal(SynStatus.Ok, creator.TryReleaseBatch(batch));
            Assert.Equal(SynStatus.Ok, creator.TryCompact());

            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch2));
            // 契约：API RingChannel.MaxPayloadBytes/MaxTotalBytes / RingChannel.TryAddPersistentRegion/TryCompact —— 压缩销毁空闲临时片并扣减 AllocatedBytes 后，可再次按上限加片
            SynStatus status = creator.TryRent(batch2, 400, out _, out _);
            Assert.Equal(SynStatus.Ok, status);
            Assert.Equal(1, creator.OwnedRegionCount);
        }
        finally
        {
            creator.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // 方向 11：打开方行为
    // ------------------------------------------------------------------

    [Fact]
    public void Open_Options_AutoGrowIsFalse()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        RingChannel? opener = null;
        try
        {
            opener = MustOpen(name, null);

            // 契约：API RingChannel.TryOpen / ChannelOptions —— 打开方 Options 由头页还原（RegionBytes）；AutoGrow 不随头页还原，恒为 false
            Assert.Equal(ChannelRole.Opener, opener.Role);
            Assert.False(opener.Options.AutoGrow);
            Assert.Equal(4096, opener.Options.RegionBytes);
        }
        finally
        {
            opener?.Dispose();
            creator.Dispose();
        }
    }

    [Fact]
    public void Opener_GetRecord_AfterCreatorReleaseBatch_ReturnsBadState()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        RingChannel? opener = null;
        try
        {
            opener = MustOpen(name, null);
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 100, out RecordRef record, out _));
            Assert.Equal(SynStatus.Ok, opener.TryGetRecord(record, out _));
            Assert.Equal(SynStatus.Ok, creator.TryReleaseBatch(batch));

            // 契约：API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch / RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 批次释放清除块头 generation 后，旧 RecordRef 的对端 TryGetRecord 返回 BadState
            Assert.Equal(SynStatus.BadState, opener.TryGetRecord(record, out _));
        }
        finally
        {
            opener?.Dispose();
            creator.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // 方向 12：无批次 TryRent 不参与批次回收
    // ------------------------------------------------------------------

    [Fact]
    public void RentNoBatch_AutoGrowTrue_AddsTempRegionOutsideBatch()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));

            // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 无批次 TryRent 在 AutoGrow 下无洞自动新增临时片，且不记入任何批次
            SynStatus status = creator.TryRent(100, out RecordRef record, out _);
            Assert.Equal(SynStatus.Ok, status);
            Assert.Equal(1, creator.OwnedRegionCount);
            Assert.Equal((ulong)4096, creator.AllocatedBytes);

            Assert.Equal(SynStatus.Ok, creator.TryReleaseBatch(batch));
            // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 无批次租用不参与批次回收：释放批次后记录与片均不受影响
            Assert.Equal(SynStatus.Ok, creator.TryGetRecord(record, out _));
            Assert.Equal(1, creator.OwnedRegionCount);
        }
        finally
        {
            creator.Dispose();
        }
    }
}
