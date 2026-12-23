namespace Synchrotron.Tests;

/// <summary>
/// 攻击性测试：回收后读取、伪造/越界引用、越权操作、容量耗尽。
/// 契约来源：docs/Api/API_CSharp.md 的 RingChannel / SynStatus / RecordRef / RecordView 条目；
/// 以及 docs/Guide/MEMORY_CONTRACT.md §1。
/// 只使用公开 API（namespace Synchrotron）。
/// </summary>
public sealed class AdversarialTests
{
    private static string NewName() => "synchrotron.test." + Guid.NewGuid().ToString("N");

    private static ChannelOptions MakeOptions(
        bool autoGrow = false,
        int regionBytes = 4096,
        ulong maxTotalBytes = 0,
        int ringBytes = 16384) => new()
        {
            RingBytes = ringBytes,
            RegionBytes = regionBytes,
            MainDataBytes = 0,
            MaxTotalBytes = maxTotalBytes,
            AutoGrow = autoGrow,
        };

    private static RingChannel MustCreate(string name, ChannelOptions options)
    {
        Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, options, out RingChannel? channel));
        Assert.NotNull(channel);
        return channel!;
    }

    private static RingChannel MustOpen(string name)
    {
        Assert.Equal(SynStatus.Ok, RingChannel.TryOpen(name, null, out RingChannel? channel));
        Assert.NotNull(channel);
        return channel!;
    }

    private static byte[] Pattern(int length, byte seed = 1)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++)
            data[i] = (byte)(seed + i * 7);
        return data;
    }

    // ==================================================================
    // 一、回收后读取 / 使用已失效引用
    // ==================================================================

    // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 块头校验失败（已释放）→ TryReleaseRecord 返回 BadState
    [Fact]
    public void AfterBatchRelease_TryReleaseRecordStaleRef_ReturnsBadState()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 100, out RecordRef record, out _));
            Assert.Equal(SynStatus.Ok, creator.TryReleaseBatch(batch));

            // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 批次释放清除 generation 后，旧引用 TryReleaseRecord 返回 BadState
            Assert.Equal(SynStatus.BadState, creator.TryReleaseRecord(record));
        }
        finally
        {
            creator.Dispose();
        }
    }

    // 契约：API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand – API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch – API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 段已释放后，指令、批次与记录操作一律返回 BadState
    [Fact]
    public void AfterDispose_RecordAndBatchOperations_ReturnBadState()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
        Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 100, out RecordRef record, out _));

        creator.Dispose();

        // 契约：API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch —— 段已释放 → TryBeginBatch / TryRent / TryReleaseBatch 返回 BadState
        Assert.Equal(SynStatus.BadState, creator.TryBeginBatch(out _));
        Assert.Equal(SynStatus.BadState, creator.TryRent(batch, 100, out _, out _));
        Assert.Equal(SynStatus.BadState, creator.TryRent(100, out _, out _));
        Assert.Equal(SynStatus.BadState, creator.TryReleaseBatch(batch));
        // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 段已释放 → TryGetRecord / TryReleaseRecord 返回 BadState
        Assert.Equal(SynStatus.BadState, creator.TryGetRecord(record, out _));
        Assert.Equal(SynStatus.BadState, creator.TryReleaseRecord(record));
    }

    // 契约：API RingChannel.TryAddPersistentRegion/TryCompact —— 段已释放 → TryAddPersistentRegion / TryCompact 返回 BadState
    [Fact]
    public void AfterDispose_RegionOperations_ReturnBadState()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        creator.Dispose();

        Assert.Equal(SynStatus.BadState, creator.TryAddPersistentRegion());
        Assert.Equal(SynStatus.BadState, creator.TryCompact());
    }

    // ==================================================================
    // 二、伪造与越界 RecordRef
    // ==================================================================

    // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 引用片不存在/未就绪 → TryGetRecord 返回 NoRegion
    [Fact]
    public void ForgedRef_UnknownRegion_ReturnsNoRegion()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 100, out RecordRef record, out _));

            RecordRef forged = new(record.RegionIndex + 1000u, record.Offset, record.Length, record.Generation);
            Assert.Equal(SynStatus.NoRegion, creator.TryGetRecord(forged, out _));
        }
        finally
        {
            creator.Dispose();
        }
    }

    // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— TryGetRecord 引用参数校验：Length <= 0 / Offset < 0 / Offset % 16 != 0 → InvalidArgument
    [Fact]
    public void ForgedRef_ZeroLength_ReturnsInvalidArgument()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 100, out RecordRef record, out _));

            RecordRef forged = new(record.RegionIndex, record.Offset, 0, record.Generation);
            Assert.Equal(SynStatus.InvalidArgument, creator.TryGetRecord(forged, out _));
        }
        finally
        {
            creator.Dispose();
        }
    }

    // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 引用参数校验：Length <= 0 → InvalidArgument
    [Fact]
    public void ForgedRef_NegativeLength_ReturnsInvalidArgument()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 100, out RecordRef record, out _));

            RecordRef forged = new(record.RegionIndex, record.Offset, -16, record.Generation);
            Assert.Equal(SynStatus.InvalidArgument, creator.TryGetRecord(forged, out _));
        }
        finally
        {
            creator.Dispose();
        }
    }

    // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 引用参数校验：Offset < 0 → InvalidArgument
    [Fact]
    public void ForgedRef_NegativeOffset_ReturnsInvalidArgument()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 100, out RecordRef record, out _));

            RecordRef forged = new(record.RegionIndex, -16, record.Length, record.Generation);
            Assert.Equal(SynStatus.InvalidArgument, creator.TryGetRecord(forged, out _));
        }
        finally
        {
            creator.Dispose();
        }
    }

    // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 引用参数校验：Offset % 16 != 0 → InvalidArgument
    [Fact]
    public void ForgedRef_UnalignedOffset_ReturnsInvalidArgument()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 100, out RecordRef record, out _));

            int unaligned = record.Offset % 16 == 0 ? record.Offset + 8 : record.Offset + 1;
            RecordRef forged = new(record.RegionIndex, unaligned, record.Length, record.Generation);
            Assert.Equal(SynStatus.InvalidArgument, creator.TryGetRecord(forged, out _));
        }
        finally
        {
            creator.Dispose();
        }
    }

    // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 块超出所在片范围 → InvalidArgument
    [Fact]
    public void ForgedRef_OffsetBeyondRegion_ReturnsInvalidArgument()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 100, out RecordRef record, out _));

            RecordRef forged = new(record.RegionIndex, 4096, 16, record.Generation);
            Assert.Equal(SynStatus.InvalidArgument, creator.TryGetRecord(forged, out _));
        }
        finally
        {
            creator.Dispose();
        }
    }

    // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 块超出所在片范围 → InvalidArgument
    [Fact]
    public void ForgedRef_LengthBeyondRegion_ReturnsInvalidArgument()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 100, out RecordRef record, out _));

            RecordRef forged = new(record.RegionIndex, record.Offset, 4096, record.Generation);
            Assert.Equal(SynStatus.InvalidArgument, creator.TryGetRecord(forged, out _));
        }
        finally
        {
            creator.Dispose();
        }
    }

    // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 块头校验：generation == 0 → BadState
    [Fact]
    public void ForgedRef_ZeroGeneration_ReturnsBadState()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 100, out RecordRef record, out _));

            RecordRef forged = new(record.RegionIndex, record.Offset, record.Length, 0);
            Assert.Equal(SynStatus.BadState, creator.TryGetRecord(forged, out _));
        }
        finally
        {
            creator.Dispose();
        }
    }

    // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 块头校验：generation != record.Generation → BadState
    [Fact]
    public void ForgedRef_WrongGeneration_ReturnsBadState()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 100, out RecordRef record, out _));

            RecordRef forged = new(record.RegionIndex, record.Offset, record.Length, record.Generation + 1);
            Assert.Equal(SynStatus.BadState, creator.TryGetRecord(forged, out _));
        }
        finally
        {
            creator.Dispose();
        }
    }

    // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 块头校验：size != record.Length → BadState
    [Fact]
    public void ForgedRef_WrongLength_ReturnsBadState()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 100, out RecordRef record, out _));

            RecordRef forged = new(record.RegionIndex, record.Offset, record.Length + 16, record.Generation);
            Assert.Equal(SynStatus.BadState, creator.TryGetRecord(forged, out _));
        }
        finally
        {
            creator.Dispose();
        }
    }

    // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 块头校验：偏移指向载荷内部时 generation 不符 → BadState
    [Fact]
    public void ForgedRef_PointsIntoPayload_ReturnsBadState()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 64, out RecordRef record, out RecordView view));
            view.AsWritableSpan().Clear();

            // 块起点 + 16 仍在 16 字节对齐上，但位于载荷内部；载荷全 0，读到的 "generation" 为 0
            RecordRef forged = new(record.RegionIndex, record.Offset + 16, record.Length, record.Generation);
            Assert.Equal(SynStatus.BadState, creator.TryGetRecord(forged, out _));
        }
        finally
        {
            creator.Dispose();
        }
    }

    // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord / API RecordRef —— default(RecordRef) 的 Length 为 0，TryGetRecord / TryReleaseRecord 返回 InvalidArgument
    [Fact]
    public void ForgedRef_DefaultReference_ReturnsInvalidArgument()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        try
        {
            RecordRef empty = default;
            Assert.Equal(SynStatus.InvalidArgument, creator.TryGetRecord(empty, out _));
            Assert.Equal(SynStatus.InvalidArgument, creator.TryReleaseRecord(empty));
        }
        finally
        {
            creator.Dispose();
        }
    }

    // ==================================================================
    // 三、越权操作
    // ==================================================================

    // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 只有块的属主可以归还：引用所在片不属于本实例 → InvalidArgument
    [Fact]
    public void Creator_TryReleaseRecord_OpenerRecord_ReturnsInvalidArgument()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: false, regionBytes: 4096));
        RingChannel? opener = null;
        try
        {
            opener = MustOpen(name);
            Assert.Equal(SynStatus.Ok, opener.TryAddPersistentRegion());
            Assert.Equal(SynStatus.Ok, opener.TryRent(100, out RecordRef openerRecord, out _));
            Assert.Equal(SynStatus.Ok, creator.TryGetRecord(openerRecord, out _));

            // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 创建方归还打开方的块 → InvalidArgument
            Assert.Equal(SynStatus.InvalidArgument, creator.TryReleaseRecord(openerRecord));
        }
        finally
        {
            opener?.Dispose();
            creator.Dispose();
        }
    }

    // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 打开方归还创建方的块（未映射也先按属主拒绝）→ InvalidArgument
    [Fact]
    public void Opener_TryReleaseRecord_CreatorRecordWithoutMapping_ReturnsInvalidArgument()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 4096));
        RingChannel? opener = null;
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 100, out RecordRef record, out _));
            opener = MustOpen(name);

            Assert.Equal(SynStatus.InvalidArgument, opener.TryReleaseRecord(record));
        }
        finally
        {
            opener?.Dispose();
            creator.Dispose();
        }
    }

    // 契约：API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch / API RecordBatch —— 批次句柄只在本实例内有效，其他实例的句柄 → BadState
    [Fact]
    public void CrossInstanceBatchHandle_ReturnsBadState()
    {
        string nameA = NewName();
        string nameB = NewName();
        RingChannel a = MustCreate(nameA, MakeOptions(autoGrow: false, regionBytes: 4096));
        RingChannel b = MustCreate(nameB, MakeOptions(autoGrow: false, regionBytes: 4096));
        try
        {
            Assert.Equal(SynStatus.Ok, a.TryBeginBatch(out _));
            Assert.Equal(SynStatus.Ok, a.TryBeginBatch(out RecordBatch batchA2));
            Assert.Equal(SynStatus.Ok, b.TryBeginBatch(out _));

            Assert.Equal(SynStatus.BadState, b.TryRent(batchA2, 100, out _, out _));
            Assert.Equal(SynStatus.BadState, b.TryReleaseBatch(batchA2));
        }
        finally
        {
            b.Dispose();
            a.Dispose();
        }
    }

    // 契约：API RingChannel.TryOpen / API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch / API RingChannel.TryAddPersistentRegion/TryCompact —— 打开方 AutoGrow 恒为 false；无临时片时批次与无批次租用均 NoPage；持久片不参与批次分配
    [Fact]
    public void Opener_RentWithoutTempRegion_ReturnsNoPage()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: false, regionBytes: 4096));
        RingChannel? opener = null;
        try
        {
            opener = MustOpen(name);
            Assert.Equal(SynStatus.Ok, opener.TryBeginBatch(out RecordBatch batch));

            Assert.Equal(SynStatus.NoPage, opener.TryRent(batch, 100, out _, out _));
            Assert.Equal(SynStatus.NoPage, opener.TryRent(100, out _, out _));

            Assert.Equal(SynStatus.Ok, opener.TryAddPersistentRegion());
            Assert.Equal(SynStatus.Ok, opener.TryRent(100, out _, out _));
            // 持久片存在且有空闲洞，但批次租用只在临时片分配 → 仍为 NoPage
            Assert.Equal(SynStatus.NoPage, opener.TryRent(batch, 100, out _, out _));
            Assert.Equal(1, opener.OwnedRegionCount);
        }
        finally
        {
            opener?.Dispose();
            creator.Dispose();
        }
    }

    // ==================================================================
    // 四、容量与资源耗尽
    // ==================================================================

    // 契约：MEMORY_CONTRACT §1.4 / API RingChannel / API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand —— 极小环（64 B）下 MaxPayloadBytes = 48；49 字节被拒且不产生待读字节，48 字节可读回
    [Fact]
    public void TinyRing_OverMaxPayloadTooLarge_ExactMaxOk()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(ringBytes: 64));
        RingChannel? opener = null;
        try
        {
            opener = MustOpen(name);
            Assert.Equal(64, creator.RingBytes);
            Assert.Equal(48, creator.MaxPayloadBytes);

            Assert.Equal(SynStatus.PayloadTooLarge, creator.TryWriteCommand(1, new byte[49]));
            Assert.Equal(0, creator.WritePendingBytes);

            byte[] exact = Pattern(48, 3);
            Assert.Equal(SynStatus.Ok, creator.TryWriteCommand(2, exact));
            Assert.Equal(SynStatus.Ok, opener.TryReadCommand(out Command cmd));
            Assert.Equal(2u, cmd.Opcode);
            Assert.Equal(exact, cmd.Payload);
        }
        finally
        {
            opener?.Dispose();
            creator.Dispose();
        }
    }

    // 契约：API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand —— 环满写入被拒返回 Full，已有待读字节与数据不受影响
    [Fact]
    public void RingFull_RejectedWritePreservesPendingBytesAndData()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(ringBytes: 256));
        RingChannel? opener = null;
        try
        {
            opener = MustOpen(name);
            // 载荷 20 B → 整帧 align8(28) = 32 B；8 × 32 = 256 B 恰好填满
            for (int i = 0; i < 8; i++)
                Assert.Equal(SynStatus.Ok, creator.TryWriteCommand(2000u + (uint)i, Pattern(20, (byte)i)));

            Assert.Equal(0, creator.WriteFreeBytes);
            Assert.Equal(256, creator.WritePendingBytes);
            Assert.Equal(256, opener.ReadPendingBytes);

            Assert.Equal(SynStatus.Full, creator.TryWriteCommand(2999, Pattern(20, 99)));
            Assert.Equal(256, creator.WritePendingBytes);
            Assert.Equal(256, opener.ReadPendingBytes);

            for (int i = 0; i < 8; i++)
            {
                Assert.Equal(SynStatus.Ok, opener.TryReadCommand(out Command cmd));
                Assert.Equal(2000u + (uint)i, cmd.Opcode);
                Assert.Equal(Pattern(20, (byte)i), cmd.Payload);
            }
            Assert.Equal(SynStatus.Empty, opener.TryReadCommand(out _));
        }
        finally
        {
            opener?.Dispose();
            creator.Dispose();
        }
    }

    // 契约：MEMORY_CONTRACT §1.4 / API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand —— 尾部放不下整帧时需额外容纳跳过标记；总空间不足 → Full 且不破坏已有帧
    [Fact]
    public void TailJumpInsufficientSpace_ReturnsFullWithoutAlteringPending()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(ringBytes: 256));
        RingChannel? opener = null;
        try
        {
            opener = MustOpen(name);
            byte[] first = Pattern(192, 5);
            Assert.Equal(SynStatus.Ok, creator.TryWriteCommand(3000, first));
            Assert.Equal(200, creator.WritePendingBytes);

            // 写指针在 200，尾剩 56；56 字节载荷的整帧为 64 → 需 56 + 64 = 120；200 + 120 > 256 → Full
            Assert.Equal(SynStatus.Full, creator.TryWriteCommand(3001, Pattern(56, 7)));
            Assert.Equal(200, creator.WritePendingBytes);

            Assert.Equal(SynStatus.Ok, opener.TryReadCommand(out Command cmd));
            Assert.Equal(3000u, cmd.Opcode);
            Assert.Equal(first, cmd.Payload);
            Assert.Equal(SynStatus.Empty, opener.TryReadCommand(out _));
        }
        finally
        {
            opener?.Dispose();
            creator.Dispose();
        }
    }

    // 契约：MEMORY_CONTRACT §1.3 / API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch —— 单块最大载荷 = RegionBytes - 512 - 8；恰好等于可租用，+1 返回 PayloadTooLarge
    [Fact]
    public void SingleBlock_ExactMaxPayloadOk_PlusOneTooLarge()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 1024));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 504, out _, out _));
            Assert.Equal(SynStatus.PayloadTooLarge, creator.TryRent(batch, 505, out _, out _));
            Assert.Equal(1, creator.OwnedRegionCount);
        }
        finally
        {
            creator.Dispose();
        }
    }

    // 契约：API RingChannel.MaxPayloadBytes/MaxTotalBytes / API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch —— AutoGrow 按上限精确填满后，下一次加片返回 Full 且计量不变
    [Fact]
    public void AutoGrow_UntilMaxTotalBytes_ExactFillThenFull()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 1024, maxTotalBytes: 3072));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            for (int i = 0; i < 3; i++)
                Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 504, out _, out _));

            Assert.Equal(3, creator.OwnedRegionCount);
            Assert.Equal(3072UL, creator.AllocatedBytes);

            Assert.Equal(SynStatus.Full, creator.TryRent(batch, 504, out _, out _));
            Assert.Equal(3, creator.OwnedRegionCount);
            Assert.Equal(3072UL, creator.AllocatedBytes);
        }
        finally
        {
            creator.Dispose();
        }
    }

    // 契约：API RingChannel.MaxPayloadBytes/MaxTotalBytes —— 上限不是片大小整数倍时，最后一次加片超过上限 → Full 且不加片
    [Fact]
    public void MaxTotalBytes_NotMultipleOfRegionBytes_LastAddReturnsFull()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: true, regionBytes: 1024, maxTotalBytes: 1500));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, 504, out _, out _));
            Assert.Equal(1024UL, creator.AllocatedBytes);

            // 1024 + 1024 = 2048 > 1500 → Full
            Assert.Equal(SynStatus.Full, creator.TryRent(batch, 504, out _, out _));
            Assert.Equal(1, creator.OwnedRegionCount);
            Assert.Equal(1024UL, creator.AllocatedBytes);
        }
        finally
        {
            creator.Dispose();
        }
    }

    // 契约：API RingChannel.TryAddPersistentRegion/TryCompact —— 持久片同样受 MaxTotalBytes 约束，反复申请到上限后返回 Full
    [Fact]
    public void PersistentRegions_UntilMaxTotalBytes_ThenFull()
    {
        string name = NewName();
        RingChannel creator = MustCreate(name, MakeOptions(autoGrow: false, regionBytes: 1024, maxTotalBytes: 2048));
        try
        {
            Assert.Equal(SynStatus.Ok, creator.TryAddPersistentRegion());
            Assert.Equal(SynStatus.Ok, creator.TryAddPersistentRegion());
            Assert.Equal(2, creator.OwnedRegionCount);
            Assert.Equal(2048UL, creator.AllocatedBytes);

            Assert.Equal(SynStatus.Full, creator.TryAddPersistentRegion());
            Assert.Equal(2, creator.OwnedRegionCount);
            Assert.Equal(2048UL, creator.AllocatedBytes);
        }
        finally
        {
            creator.Dispose();
        }
    }
}
