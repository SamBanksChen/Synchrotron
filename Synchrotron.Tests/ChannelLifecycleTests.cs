using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;

namespace Synchrotron.Tests;

/// <summary>
/// 段生命周期 / ChannelOptions 契约测试（API RingChannel.TryCreate、TryOpen、Dispose；API ChannelOptions）。
/// v5.2 无对端退出检测与段内重置，因此不覆盖已被移除的行为。
/// </summary>
public sealed class ChannelLifecycleTests
{
    private const int DefaultRingBytes = 16384;
    private const int DefaultRegionBytes = 262144;
    private const int ForgedMainCapacity = 512 + 2 * (128 + DefaultRingBytes);

    private static string NewName() => "synchrotron.test." + Guid.NewGuid().ToString("N");

    // ---------- ChannelOptions ----------

    [Fact]
    public void Options_Defaults_MatchSpec()
    {
        var options = new ChannelOptions();

        // 契约：API ChannelOptions —— 各属性默认值
        Assert.Equal(16384, options.RingBytes);
        Assert.Equal(262144, options.RegionBytes);
        Assert.Equal(0, options.MainDataBytes);
        Assert.Equal(0UL, options.MaxTotalBytes);
        Assert.False(options.AutoGrow);
        // 契约：API ChannelOptions —— 默认值位于允许范围内
        Assert.True(options.IsValid);
    }

    [Fact]
    public void Options_IsValid_RangeBoundaries()
    {
        // 契约：API ChannelOptions —— RingBytes 范围 64..67108864
        Assert.True(new ChannelOptions { RingBytes = 64 }.IsValid);
        Assert.False(new ChannelOptions { RingBytes = 63 }.IsValid);
        Assert.True(new ChannelOptions { RingBytes = 67_108_864 }.IsValid);
        Assert.False(new ChannelOptions { RingBytes = 67_108_865 }.IsValid);

        // 契约：API ChannelOptions —— RegionBytes 范围 536..1073741824（不做对齐要求）
        Assert.True(new ChannelOptions { RegionBytes = 536 }.IsValid);
        Assert.False(new ChannelOptions { RegionBytes = 535 }.IsValid);
        Assert.True(new ChannelOptions { RegionBytes = 1_073_741_824 }.IsValid);
        Assert.False(new ChannelOptions { RegionBytes = 1_073_741_825 }.IsValid);

        // 契约：API ChannelOptions —— MainDataBytes 范围 0..1073741824
        Assert.True(new ChannelOptions { MainDataBytes = 0 }.IsValid);
        Assert.True(new ChannelOptions { MainDataBytes = 1_073_741_824 }.IsValid);
        Assert.False(new ChannelOptions { MainDataBytes = -1 }.IsValid);
        Assert.False(new ChannelOptions { MainDataBytes = 1_073_741_825 }.IsValid);

        // 契约：API ChannelOptions —— IsValid 不检查 MaxTotalBytes
        Assert.True(new ChannelOptions { MaxTotalBytes = ulong.MaxValue }.IsValid);
    }

    [Fact]
    public void Options_Normalize_AlignsUp64AndPreservesOtherFields()
    {
        var raw = new ChannelOptions
        {
            RingBytes = 1000,        // -> 1024
            RegionBytes = 100_000,   // -> 100032
            MainDataBytes = 1,       // -> 64
            MaxTotalBytes = 12_345UL,
            AutoGrow = true,
        };

        ChannelOptions normalized = raw.Normalize();

        // 契约：API ChannelOptions —— RingBytes 向上对齐到 64
        Assert.Equal(1024, normalized.RingBytes);
        // 契约：API ChannelOptions —— RegionBytes 向上对齐到 64
        Assert.Equal(100_032, normalized.RegionBytes);
        // 契约：API ChannelOptions —— MainDataBytes 向上对齐到 64
        Assert.Equal(64, normalized.MainDataBytes);
        // 契约：API ChannelOptions —— MaxTotalBytes 原样保留
        Assert.Equal(12_345UL, normalized.MaxTotalBytes);
        // 契约：API ChannelOptions —— AutoGrow 原样保留
        Assert.True(normalized.AutoGrow);
        // 契约：API ChannelOptions —— Normalize 返回新实例，不修改原值
        Assert.Equal(1000, raw.RingBytes);
    }

    // ---------- TryCreate ----------

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void TryCreate_EmptyOrWhitespaceName_ReturnsInvalidArgument(string badName)
    {
        // 契约：API RingChannel.TryCreate —— name 为空/全空白 → InvalidArgument
        Assert.Equal(SynStatus.InvalidArgument, RingChannel.TryCreate(badName, null, out RingChannel? seg));
        // 契约：API RingChannel.TryCreate —— 失败只通过返回值表达，segment 为 null
        Assert.Null(seg);
    }

    [Fact]
    public void TryCreate_InvalidOptions_ReturnsInvalidArgumentAndNullSegment()
    {
        string name = NewName();
        var badOptions = new ChannelOptions { RingBytes = 32 };

        // 契约：API RingChannel.TryCreate —— options.IsValid == false → InvalidArgument
        Assert.Equal(SynStatus.InvalidArgument, RingChannel.TryCreate(name, badOptions, out RingChannel? seg));
        // 契约：API RingChannel.TryCreate —— 失败时 segment 为 null
        Assert.Null(seg);
    }

    [Fact]
    public void TryCreate_Valid_PropertiesMatchContract()
    {
        const uint maxTotalBytes = 1_048_576;
        string name = NewName();
        RingChannel? channel = null;
        try
        {
            var options = new ChannelOptions { MaxTotalBytes = maxTotalBytes };

            // 契约：API RingChannel.TryCreate —— 合法参数创建成功
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, options, out channel));
            Assert.NotNull(channel);
            RingChannel ch = channel!;

            // 契约：API RingChannel.TryCreate —— Role == Creator
            Assert.Equal(ChannelRole.Creator, ch.Role);
            // 契约：API RingChannel.Alive —— 存活实例 Alive == true
            Assert.True(ch.Alive);
            // 契约：API RingChannel.TryCreate —— MappedRegionCount == 1（只创建主片）
            Assert.Equal(1, ch.MappedRegionCount);
            // 契约：API RingChannel.TryCreate —— OwnedRegionCount == 0
            Assert.Equal(0, ch.OwnedRegionCount);
            // 契约：API RingChannel.TryCreate —— AllocatedBytes == 0
            Assert.Equal(0UL, ch.AllocatedBytes);
            // 契约：API RingChannel.TryCreate —— MaxTotalBytes == options.MaxTotalBytes
            Assert.Equal((ulong)maxTotalBytes, ch.MaxTotalBytes);
            // 契约：API RingChannel.TryCreate —— OpenerPid == 0
            Assert.Equal(0u, ch.OpenerPid);
            // 契约：API RingChannel.RingBytes —— RingBytes 为每个环的缓冲字节数
            Assert.Equal(DefaultRingBytes, ch.RingBytes);
            // 契约：API RingChannel.MaxPayloadBytes/MaxTotalBytes —— MaxPayloadBytes = RingBytes - 8 - 8
            Assert.Equal(DefaultRingBytes - 16, ch.MaxPayloadBytes);
        }
        finally
        {
            channel?.Dispose();
        }
    }

    [Fact]
    public void TryCreate_NameAlreadyExists_ReturnsBadState()
    {
        string name = NewName();
        RingChannel? first = null;
        RingChannel? second = null;
        try
        {
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, null, out first));

            // 契约：API RingChannel.TryCreate —— 同名段已存在 → BadState
            Assert.Equal(SynStatus.BadState, RingChannel.TryCreate(name, null, out second));
            // 契约：API RingChannel.TryCreate —— 失败时 segment 为 null
            Assert.Null(second);
        }
        finally
        {
            second?.Dispose();
            first?.Dispose();
        }
    }

    // ---------- TryOpen ----------

    [Fact]
    public void TryOpen_NonExistingName_ReturnsNotFound()
    {
        string name = NewName();

        // 契约：API RingChannel.TryOpen —— 段不存在 → NotFound
        Assert.Equal(SynStatus.NotFound, RingChannel.TryOpen(name, null, out RingChannel? seg));
        // 契约：API RingChannel.TryOpen —— 失败只通过返回值表达，segment 为 null
        Assert.Null(seg);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void TryOpen_EmptyOrWhitespaceName_ReturnsInvalidArgument(string badName)
    {
        // 契约：API RingChannel.TryOpen —— name 为空/全空白 → InvalidArgument
        Assert.Equal(SynStatus.InvalidArgument, RingChannel.TryOpen(badName, null, out RingChannel? seg));
        // 契约：API RingChannel.TryOpen —— 失败时 segment 为 null
        Assert.Null(seg);
    }

    [Fact]
    public void TryOpen_MismatchedRingBytes_ReturnsInvalidArgument()
    {
        string name = NewName();
        RingChannel? creator = null;
        RingChannel? opener = null;
        try
        {
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, new ChannelOptions(), out creator));

            // 契约：API RingChannel.TryOpen —— expectedOptions 非 null 时归一化后比较 RingBytes，不符 → InvalidArgument
            var expected = new ChannelOptions { RingBytes = 2048 };
            Assert.Equal(SynStatus.InvalidArgument, RingChannel.TryOpen(name, expected, out opener));
            // 契约：API RingChannel.TryOpen —— 失败时 segment 为 null
            Assert.Null(opener);
        }
        finally
        {
            opener?.Dispose();
            creator?.Dispose();
        }
    }

    [Fact]
    public void TryOpen_MismatchedRegionBytes_ReturnsInvalidArgument()
    {
        string name = NewName();
        RingChannel? creator = null;
        RingChannel? opener = null;
        try
        {
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, new ChannelOptions(), out creator));

            // 契约：API RingChannel.TryOpen —— expectedOptions 归一化后比较 RegionBytes，不符 → InvalidArgument
            var expected = new ChannelOptions { RegionBytes = 131072 };
            Assert.Equal(SynStatus.InvalidArgument, RingChannel.TryOpen(name, expected, out opener));
            // 契约：API RingChannel.TryOpen —— 失败时 segment 为 null
            Assert.Null(opener);
        }
        finally
        {
            opener?.Dispose();
            creator?.Dispose();
        }
    }

    [Fact]
    public void TryOpen_NullExpectedOptions_Succeeds()
    {
        string name = NewName();
        RingChannel? creator = null;
        RingChannel? opener = null;
        try
        {
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, new ChannelOptions(), out creator));

            // 契约：API RingChannel.TryOpen —— expectedOptions 为 null 时不比对参数，直接打开
            Assert.Equal(SynStatus.Ok, RingChannel.TryOpen(name, null, out opener));
            Assert.NotNull(opener);
            RingChannel o = opener!;

            // 契约：API RingChannel.TryOpen —— Role == Opener
            Assert.Equal(ChannelRole.Opener, o.Role);
            // 契约：API RingChannel.TryOpen —— MappedRegionCount == 1、OwnedRegionCount == 0
            Assert.Equal(1, o.MappedRegionCount);
            Assert.Equal(0, o.OwnedRegionCount);
            // 契约：API RingChannel.TryOpen —— Options 由头页还原
            Assert.Equal(DefaultRingBytes, o.Options.RingBytes);
            Assert.Equal(DefaultRegionBytes, o.Options.RegionBytes);
            Assert.Equal(0, o.Options.MainDataBytes);
            Assert.Equal(0UL, o.Options.MaxTotalBytes);
            // 契约：API RingChannel.TryOpen；API ChannelOptions —— AutoGrow 不随头页还原，恒为 false
            Assert.False(o.Options.AutoGrow);
        }
        finally
        {
            opener?.Dispose();
            creator?.Dispose();
        }
    }

    [Fact]
    public void TryOpen_NormalizedMatchingOptions_SucceedsAndRestoresHeaderOptions()
    {
        string name = NewName();
        RingChannel? creator = null;
        RingChannel? opener = null;
        try
        {
            var creatorOptions = new ChannelOptions { RingBytes = 1024, RegionBytes = 262144 };
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, creatorOptions, out creator));

            var expected = new ChannelOptions
            {
                RingBytes = 1000,        // 归一化 -> 1024，与头页一致
                RegionBytes = 262144,
                MainDataBytes = 64,      // 不参与比较
                MaxTotalBytes = 9999UL,  // 不参与比较
                AutoGrow = true,         // 不参与比较
            };

            // 契约：API RingChannel.TryOpen —— 归一化后 RingBytes/RegionBytes 相符即成功；不比较其它字段
            Assert.Equal(SynStatus.Ok, RingChannel.TryOpen(name, expected, out opener));
            Assert.NotNull(opener);
            RingChannel o = opener!;

            // 契约：API RingChannel.TryOpen —— 打开方 Options 由头页还原（非本机 expectedOptions）
            Assert.Equal(1024, o.Options.RingBytes);
            Assert.Equal(262144, o.Options.RegionBytes);
            Assert.Equal(0, o.Options.MainDataBytes);
            Assert.Equal(0UL, o.Options.MaxTotalBytes);
            // 契约：API RingChannel.TryOpen；API ChannelOptions —— AutoGrow 恒为 false，不随预期参数还原
            Assert.False(o.Options.AutoGrow);
        }
        finally
        {
            opener?.Dispose();
            creator?.Dispose();
        }
    }

    [Fact]
    public void TryOpen_SecondOpener_ReturnsBadState()
    {
        string name = NewName();
        RingChannel? creator = null;
        RingChannel? firstOpener = null;
        RingChannel? secondOpener = null;
        try
        {
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, new ChannelOptions(), out creator));
            Assert.Equal(SynStatus.Ok, RingChannel.TryOpen(name, null, out firstOpener));

            // 契约：API RingChannel.TryOpen；API RingChannel.Dispose —— 一段只能被成功打开一次；已有 opener 时再打开 → BadState
            Assert.Equal(SynStatus.BadState, RingChannel.TryOpen(name, null, out secondOpener));
            // 契约：API RingChannel.TryOpen —— 失败时 segment 为 null
            Assert.Null(secondOpener);
        }
        finally
        {
            secondOpener?.Dispose();
            firstOpener?.Dispose();
            creator?.Dispose();
        }
    }

    [Fact]
    public void TryOpen_MainDataBytes_NotComparedAndRestoredFromHeader()
    {
        string name = NewName();
        RingChannel? creator = null;
        RingChannel? opener = null;
        try
        {
            var creatorOptions = new ChannelOptions { MainDataBytes = 256, MaxTotalBytes = 1_048_576 };
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, creatorOptions, out creator));
            // 契约：API RingChannel.TryOpen；API ChannelOptions —— 创建方 Options 保存归一化后的参数，MainDataBytes 生效
            Assert.Equal(256, creator!.Options.MainDataBytes);

            var expected = new ChannelOptions { MainDataBytes = 0, MaxTotalBytes = 0 };
            // 契约：API RingChannel.TryOpen —— 不比较 MainDataBytes / MaxTotalBytes
            Assert.Equal(SynStatus.Ok, RingChannel.TryOpen(name, expected, out opener));
            Assert.NotNull(opener);

            // 契约：API RingChannel.TryOpen —— 打开方 Options 由头页还原 MainDataBytes 与 MaxTotalBytes
            Assert.Equal(256, opener!.Options.MainDataBytes);
            Assert.Equal(1_048_576UL, opener.Options.MaxTotalBytes);
        }
        finally
        {
            opener?.Dispose();
            creator?.Dispose();
        }
    }

    // ---------- 伪造头页（用原始 MemoryMappedFile 写入） ----------

    private static byte[] BuildMainHeader(
        uint magic = 0x434E5953u,
        ushort major = 1,
        ushort minor = 0,
        uint headerBytes = 512,
        uint regionBytes = DefaultRegionBytes,
        uint regionIndex = 0,
        uint owner = 0,
        uint nextRegionIndex = 1,
        uint openerPid = 0,
        uint ringBytes = DefaultRingBytes,
        uint ring0Offset = 512,
        uint ring1Offset = 512 + 128 + DefaultRingBytes,
        uint dataOffset = 512 + 2 * (128 + DefaultRingBytes),
        ulong maxTotalBytes = 0,
        uint dataRegionBytes = DefaultRegionBytes,
        ulong allocatedBytes = 0)
    {
        byte[] header = new byte[512];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0), magic);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), major);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), minor);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), headerBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), regionBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), regionIndex);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), owner);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24), nextRegionIndex);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28), openerPid);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(32), ringBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(36), ring0Offset);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40), ring1Offset);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(44), dataOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(48), maxTotalBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(56), dataRegionBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(64), allocatedBytes);
        return header;
    }

    private static MemoryMappedFile CreateRawNamed(string name, byte[] header)
    {
        MemoryMappedFile mmf = MemoryMappedFile.CreateNew(name, ForgedMainCapacity);
        using (MemoryMappedViewAccessor accessor = mmf.CreateViewAccessor())
        {
            accessor.WriteArray(0, header, 0, header.Length);
            accessor.Flush();
        }
        return mmf;
    }

    [Fact]
    public void TryOpen_RawHeaderZeroMagic_ReturnsNotFound()
    {
        string name = NewName();
        using MemoryMappedFile raw = CreateRawNamed(name, BuildMainHeader(magic: 0));

        // 契约：API RingChannel.TryOpen —— 头页 magic == 0（尚未发布）→ NotFound
        Assert.Equal(SynStatus.NotFound, RingChannel.TryOpen(name, null, out RingChannel? seg));
        // 契约：API RingChannel.TryOpen —— 失败时 segment 为 null
        Assert.Null(seg);
    }

    [Fact]
    public void TryOpen_RawHeaderWrongMagic_ReturnsBadMagic()
    {
        string name = NewName();
        using MemoryMappedFile raw = CreateRawNamed(name, BuildMainHeader(magic: 0xDEADBEEF));

        // 契约：API RingChannel.TryOpen —— magic 非 0 且不符 → BadMagic
        Assert.Equal(SynStatus.BadMagic, RingChannel.TryOpen(name, null, out RingChannel? seg));
        // 契约：API RingChannel.TryOpen —— 失败时 segment 为 null
        Assert.Null(seg);
    }

    [Fact]
    public void TryOpen_RawHeaderWrongMajorVersion_ReturnsBadVersion()
    {
        string name = NewName();
        using MemoryMappedFile raw = CreateRawNamed(name, BuildMainHeader(major: 2));

        // 契约：API RingChannel.TryOpen —— 主版本不符 → BadVersion
        Assert.Equal(SynStatus.BadVersion, RingChannel.TryOpen(name, null, out RingChannel? seg));
        // 契约：API RingChannel.TryOpen —— 失败时 segment 为 null
        Assert.Null(seg);
    }

    [Fact]
    public void TryOpen_RawHeaderInvalidHeaderBytes_ReturnsInvalidArgument()
    {
        string name = NewName();
        using MemoryMappedFile raw = CreateRawNamed(name, BuildMainHeader(headerBytes: 256));

        // 契约：API RingChannel.TryOpen —— 头页字段非法（headerBytes != 512）→ InvalidArgument
        Assert.Equal(SynStatus.InvalidArgument, RingChannel.TryOpen(name, null, out RingChannel? seg));
        // 契约：API RingChannel.TryOpen —— 失败时 segment 为 null
        Assert.Null(seg);
    }

    [Fact]
    public void TryOpen_RawHeaderInvalidDataOffset_ReturnsInvalidArgument()
    {
        string name = NewName();
        using MemoryMappedFile raw = CreateRawNamed(name, BuildMainHeader(dataOffset: 256));

        // 契约：API RingChannel.TryOpen —— 头页字段非法（dataOffset < 512）→ InvalidArgument
        Assert.Equal(SynStatus.InvalidArgument, RingChannel.TryOpen(name, null, out RingChannel? seg));
        // 契约：API RingChannel.TryOpen —— 失败时 segment 为 null
        Assert.Null(seg);
    }

    // ---------- Dispose 与重建 ----------

    [Fact]
    public void Dispose_AliveBecomesFalse()
    {
        string name = NewName();
        RingChannel? channel = null;
        try
        {
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, new ChannelOptions(), out channel));
            Assert.True(channel!.Alive);

            channel.Dispose();

            // 契约：API RingChannel.Alive —— Dispose 后 Alive == false
            Assert.False(channel.Alive);
        }
        finally
        {
            channel?.Dispose();
        }
    }

    [Fact]
    public void Dispose_BothInstances_AllowsSameNameTryCreateAgain()
    {
        string name = NewName();
        RingChannel? creator = null;
        RingChannel? opener = null;
        RingChannel? recreated = null;
        try
        {
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, new ChannelOptions(), out creator));
            Assert.Equal(SynStatus.Ok, RingChannel.TryOpen(name, null, out opener));

            opener!.Dispose();
            creator!.Dispose();
            opener = null;
            creator = null;

            // 契约：API RingChannel.Dispose —— 重建同名段前释放全部旧实例后，可重新 TryCreate 成功
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, new ChannelOptions(), out recreated));
            Assert.NotNull(recreated);
        }
        finally
        {
            recreated?.Dispose();
            opener?.Dispose();
            creator?.Dispose();
        }
    }
}
