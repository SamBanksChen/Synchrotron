using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;

namespace Synchrotron.Tests;

/// <summary>
/// v5.2 布局不变量测试：通过操作系统命名映射直接读取共享内存原始字节，
/// 断言 MEMORY_CONTRACT.md §1.1–§1.4 规定的头页、环控制区、帧与块布局。
/// </summary>
public sealed class LayoutTests
{
    private const uint ExpectedMagic = 0x434E5953;
    private const int RingControlBytes = 128;

    private static string NewName() => "synchrotron.test." + Guid.NewGuid().ToString("N");

    private static byte[] ReadRaw(string name, long offset, int count)
    {
        using MemoryMappedFile mmf = MemoryMappedFile.OpenExisting(name);
        using MemoryMappedViewAccessor accessor = mmf.CreateViewAccessor();
        byte[] buffer = new byte[count];
        accessor.ReadArray(offset, buffer, 0, count);
        return buffer;
    }

    private static uint ReadU32(string name, long offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(ReadRaw(name, offset, 4));

    private static ushort ReadU16(string name, long offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(ReadRaw(name, offset, 2));

    private static ulong ReadU64(string name, long offset) =>
        BinaryPrimitives.ReadUInt64LittleEndian(ReadRaw(name, offset, 8));

    [Fact]
    public void MainHeader_IdentityFields_MatchSpec()
    {
        string name = NewName();
        RingChannel? channel = null;
        try
        {
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, new ChannelOptions(), out channel));
            Assert.NotNull(channel);

            // 契约：MEMORY_CONTRACT §1.2 —— 偏移 0：magic = 0x434E5953（ASCII "SYNC" 小端）
            Assert.Equal(ExpectedMagic, ReadU32(name, 0));
            // 契约：MEMORY_CONTRACT §1.2 —— 偏移 4：versionMajor = 1
            Assert.Equal((ushort)1, ReadU16(name, 4));
            // 契约：MEMORY_CONTRACT §1.2 —— 偏移 6：versionMinor = 0
            Assert.Equal((ushort)0, ReadU16(name, 6));
            // 契约：MEMORY_CONTRACT §1.2 —— 偏移 8：headerBytes = 512
            Assert.Equal(512u, ReadU32(name, 8));
            // 契约：MEMORY_CONTRACT §1.2 —— 偏移 12：regionBytes = 本片总字节数，主片 = 512 + 2×(128 + RingBytes) + MainDataBytes
            Assert.Equal((uint)(512 + 2 * (128 + 16384)), ReadU32(name, 12));
            // 契约：MEMORY_CONTRACT §1.2 —— 偏移 16：regionIndex，主片固定 0
            Assert.Equal(0u, ReadU32(name, 16));
            // 契约：MEMORY_CONTRACT §1.2 / API ChannelRole —— 偏移 20：owner = ChannelRole.Creator（0）
            Assert.Equal(0u, ReadU32(name, 20));
            // 契约：MEMORY_CONTRACT §1.2 —— 偏移 24：nextRegionIndex，主片初始 1
            Assert.Equal(1u, ReadU32(name, 24));
            // 契约：MEMORY_CONTRACT §1.2 —— 偏移 28：openerPid，创建后尚无打开方为 0
            Assert.Equal(0u, ReadU32(name, 28));
        }
        finally
        {
            channel?.Dispose();
        }
    }

    [Fact]
    public void MainHeader_RingFields_MatchSpec()
    {
        const int ringBytes = 4096;
        string name = NewName();
        RingChannel? channel = null;
        try
        {
            var options = new ChannelOptions { RingBytes = ringBytes };
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, options, out channel));

            // 契约：MEMORY_CONTRACT §1.2 —— 偏移 32：ringBytes，仅主片有效
            Assert.Equal((uint)ringBytes, ReadU32(name, 32));
            // 契约：MEMORY_CONTRACT §1.2/§1.4 —— 偏移 36：ring0Offset 固定 512
            Assert.Equal(512u, ReadU32(name, 36));
            // 契约：MEMORY_CONTRACT §1.2/§1.4 —— 偏移 40：ring1Offset = 512 + 128 + ringBytes
            Assert.Equal((uint)(512 + RingControlBytes + ringBytes), ReadU32(name, 40));
            // 契约：MEMORY_CONTRACT §1.1/§1.2 —— 偏移 44：dataOffset = 512 + 2 × (128 + RingBytes)
            Assert.Equal((uint)(512 + 2 * (RingControlBytes + ringBytes)), ReadU32(name, 44));
        }
        finally
        {
            channel?.Dispose();
        }
    }

    [Fact]
    public void MainHeader_CapacityFields_MatchSpec()
    {
        const uint maxTotalBytes = 4_194_304;
        string name = NewName();
        RingChannel? channel = null;
        try
        {
            var options = new ChannelOptions { MaxTotalBytes = maxTotalBytes };
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, options, out channel));

            // 契约：MEMORY_CONTRACT §1.2 —— 偏移 48：maxTotalBytes = 选项 MaxTotalBytes
            Assert.Equal((ulong)maxTotalBytes, ReadU64(name, 48));
            // 契约：MEMORY_CONTRACT §1.2 —— 偏移 56：dataRegionBytes = 选项 RegionBytes
            Assert.Equal(262144u, ReadU32(name, 56));
            // 契约：MEMORY_CONTRACT §1.2 / API RingChannel.TryCreate —— 偏移 64：allocatedBytes 初始为 0
            Assert.Equal(0UL, ReadU64(name, 64));
        }
        finally
        {
            channel?.Dispose();
        }
    }

    [Fact]
    public void MainHeader_NormalizedOptions_WrittenToHeader()
    {
        string name = NewName();
        RingChannel? channel = null;
        try
        {
            var options = new ChannelOptions
            {
                RingBytes = 1000,        // 归一化 -> 1024
                RegionBytes = 10000,     // 归一化 -> 10048
                MainDataBytes = 128,
                MaxTotalBytes = 1_048_576,
            };
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, options, out channel));

            // 契约：API ChannelOptions + API RingChannel.TryCreate —— TryCreate 先归一化再写头页
            Assert.Equal(1024u, ReadU32(name, 32));
            // 契约：MEMORY_CONTRACT §1.2 —— regionBytes 为主片总字节数：512 + 2×(128 + 1024) + 128
            Assert.Equal((uint)(512 + 2 * (128 + 1024) + 128), ReadU32(name, 12));
            Assert.Equal(10048u, ReadU32(name, 56));
            Assert.Equal((uint)(512 + RingControlBytes + 1024), ReadU32(name, 40));
            Assert.Equal((uint)(512 + 2 * (RingControlBytes + 1024)), ReadU32(name, 44));
            Assert.Equal(1_048_576UL, ReadU64(name, 48));
        }
        finally
        {
            channel?.Dispose();
        }
    }

    [Fact]
    public void MainHeader_OpenerPid_UpdatedToCurrentProcessOnTryOpen()
    {
        string name = NewName();
        RingChannel? creator = null;
        RingChannel? opener = null;
        try
        {
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, new ChannelOptions(), out creator));
            Assert.Equal(SynStatus.Ok, RingChannel.TryOpen(name, null, out opener));

            uint pid = (uint)Environment.ProcessId;
            // 契约：MEMORY_CONTRACT §1.2 / API RingChannel.TryOpen —— 打开成功即把主片 openerPid 由 0 认领为当前进程 PID
            Assert.Equal(pid, ReadU32(name, 28));
            // 契约：API RingChannel.TryOpen / API RingChannel —— 创建方通过 OpenerPid 观察认领结果
            Assert.Equal(pid, creator!.OpenerPid);
        }
        finally
        {
            opener?.Dispose();
            creator?.Dispose();
        }
    }

    [Fact]
    public void PersistentRegion_HeaderAndMainAccounting_MatchSpec()
    {
        string name = NewName();
        RingChannel? channel = null;
        try
        {
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, new ChannelOptions(), out channel));
            Assert.Equal(SynStatus.Ok, channel!.TryAddPersistentRegion());

            // 契约：API RingChannel.TryAddPersistentRegion/TryCompact —— 成功后 AllocatedBytes 加 RegionBytes
            Assert.Equal(262144UL, ReadU64(name, 64));
            // 契约：MEMORY_CONTRACT §1.1/§1.2 —— 数据片号由 nextRegionIndex 抢占，首个为 1，抢占后递增到 2
            Assert.Equal(2u, ReadU32(name, 24));

            string regionName = name + ".1";
            // 契约：MEMORY_CONTRACT §1.2 —— 数据片头页同样 512 B、magic/版本相同
            Assert.Equal(ExpectedMagic, ReadU32(regionName, 0));
            Assert.Equal((ushort)1, ReadU16(regionName, 4));
            Assert.Equal((ushort)0, ReadU16(regionName, 6));
            Assert.Equal(512u, ReadU32(regionName, 8));
            // 契约：MEMORY_CONTRACT §1.1/§1.2 —— 数据片 regionBytes = 选项 RegionBytes，regionIndex = 1
            Assert.Equal(262144u, ReadU32(regionName, 12));
            Assert.Equal(1u, ReadU32(regionName, 16));
            // 契约：MEMORY_CONTRACT §1.1/§1.2 / API ChannelRole —— 数据片 owner = 当前属主角色（创建方 = Creator = 0）
            Assert.Equal(0u, ReadU32(regionName, 20));
            // 契约：MEMORY_CONTRACT §1.1/§1.2 —— 数据片 dataOffset = 512
            Assert.Equal(512u, ReadU32(regionName, 44));
        }
        finally
        {
            channel?.Dispose();
        }
    }

    [Fact]
    public void RingControl_WritePointerAtOffset0_AdvancesAfterWrite()
    {
        string name = NewName();
        RingChannel? creator = null;
        try
        {
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, new ChannelOptions(), out creator));

            const long ring0Start = 512;
            // 契约：MEMORY_CONTRACT §1.4 —— 环内偏移 0 为写指针，初始为 0
            Assert.Equal(0UL, ReadU64(name, ring0Start + 0));
            // 契约：MEMORY_CONTRACT §1.4 —— 环内偏移 64 为读指针，尚无读取时为 0
            Assert.Equal(0UL, ReadU64(name, ring0Start + 64));

            // 契约：MEMORY_CONTRACT §1.4 / API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand —— 创建方写环 0；载荷 4 B 的帧 = align8(8 + 4) = 16 B
            Assert.Equal(SynStatus.Ok, creator!.TryWriteCommand(0x1234, new byte[4]));

            // 契约：MEMORY_CONTRACT §1.4 —— 写指针为单调递增字节计数（不取模），写入后前进 16
            Assert.Equal(16UL, ReadU64(name, ring0Start + 0));
            // 契约：MEMORY_CONTRACT §1.4 —— 未读取前读指针不动
            Assert.Equal(0UL, ReadU64(name, ring0Start + 64));
        }
        finally
        {
            creator?.Dispose();
        }
    }

    [Fact]
    public void RingControl_ReadPointerAtOffset64_AdvancesAfterRead()
    {
        string name = NewName();
        RingChannel? creator = null;
        RingChannel? opener = null;
        try
        {
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, new ChannelOptions(), out creator));
            Assert.Equal(SynStatus.Ok, RingChannel.TryOpen(name, null, out opener));
            Assert.Equal(SynStatus.Ok, creator!.TryWriteCommand(0x1234, new byte[4]));

            const long ring0ReadPointer = 512 + 64;
            // 契约：MEMORY_CONTRACT §1.4 —— 读取前环 0 读指针为 0
            Assert.Equal(0UL, ReadU64(name, ring0ReadPointer));

            // 契约：MEMORY_CONTRACT §1.4 / API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand —— 打开方读环 0，读完帧后推进读指针
            Assert.Equal(SynStatus.Ok, opener!.TryReadCommand(out Command cmd));
            Assert.Equal(0x1234u, cmd.Opcode);
            Assert.Equal(16UL, ReadU64(name, ring0ReadPointer));
        }
        finally
        {
            opener?.Dispose();
            creator?.Dispose();
        }
    }

    [Fact]
    public void RingFrame_BufferStart_MatchesFrameFormat()
    {
        const uint opcode = 0x11223344;
        byte[] payload = [1, 2, 3];
        string name = NewName();
        RingChannel? creator = null;
        try
        {
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, new ChannelOptions(), out creator));
            Assert.Equal(SynStatus.Ok, creator!.TryWriteCommand(opcode, payload));

            long frameStart = 512 + RingControlBytes;
            // 契约：MEMORY_CONTRACT §1.4 —— 帧偏移 0：payloadLength（4 B）
            Assert.Equal((uint)payload.Length, ReadU32(name, frameStart + 0));
            // 契约：MEMORY_CONTRACT §1.4 —— 帧偏移 4：opcode（4 B）
            Assert.Equal(opcode, ReadU32(name, frameStart + 4));
            // 契约：MEMORY_CONTRACT §1.4 —— 帧偏移 8 起为载荷字节
            Assert.Equal(payload, ReadRaw(name, frameStart + 8, payload.Length));
        }
        finally
        {
            creator?.Dispose();
        }
    }

    [Fact]
    public void BlockHeader_AtRecordOffset_MatchesBlockFormat()
    {
        const int payloadBytes = 64;
        byte[] payload = new byte[payloadBytes];
        payload[0] = 0xAA;
        string name = NewName();
        RingChannel? channel = null;
        try
        {
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, new ChannelOptions(), out channel));
            Assert.Equal(SynStatus.Ok, channel!.TryAddPersistentRegion());
            Assert.Equal(SynStatus.Ok, channel.TryRent(payloadBytes, out RecordRef record, out RecordView view));

            // 契约：MEMORY_CONTRACT §1.3 —— 块起点相对片基址 16 字节对齐
            Assert.Equal(0, record.Offset % 16);
            // 契约：API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— 成功时 Generation != 0
            Assert.NotEqual(0u, record.Generation);
            payload.CopyTo(view.AsWritableSpan());

            string regionName = name + "." + record.RegionIndex;
            // 契约：MEMORY_CONTRACT §1.3 —— 块头偏移 0：size = 载荷字节数（4 B）
            Assert.Equal((uint)payloadBytes, ReadU32(regionName, record.Offset + 0));
            // 契约：MEMORY_CONTRACT §1.3 —— 块头偏移 4：generation = 块代数（4 B），非 0 表示占用
            Assert.Equal(record.Generation, ReadU32(regionName, record.Offset + 4));
            // 契约：MEMORY_CONTRACT §1.3 —— 载荷从块起点 + 8 开始
            Assert.Equal((byte)0xAA, ReadRaw(regionName, record.Offset + 8, 1)[0]);
        }
        finally
        {
            channel?.Dispose();
        }
    }
}
