namespace Synchrotron.Tests;

/// <summary>
/// 指令环契约测试（MEMORY_CONTRACT.md §1.4 环与帧；API_CSharp.md 的 RingChannel 属性/指令收发条目、SynStatus、Command）。
/// 只使用公开 API（namespace Synchrotron），不读取实现。
/// </summary>
public class CommandRingTests
{
    private const uint SkipOpcode = 0xFFFFFFFE;

    private static string NewName() => "synchrotron.test." + Guid.NewGuid().ToString("N");

    private static byte[] Pattern(int length, byte seed = 1)
    {
        var data = new byte[length];
        for (int i = 0; i < length; i++) data[i] = (byte)(seed + i * 7);
        return data;
    }

    // ── 1. 空环 ────────────────────────────────────────────────────────────

    [Fact]
    public void ReadAndPeek_EmptyRing_ReturnsEmptyWithZeroCounters()
    {
        string name = NewName();
        RingChannel? creator = null;
        RingChannel? opener = null;
        try
        {
            // 契约：API RingChannel.TryCreate / RingChannel.TryOpen —— 创建与打开成功返回 Ok
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, null, out creator));
            Assert.Equal(SynStatus.Ok, RingChannel.TryOpen(name, null, out opener));
            Assert.NotNull(creator);
            Assert.NotNull(opener);

            // 契约：API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand —— 空环 TryReadCommand(out Command) 返回 Empty
            Assert.Equal(SynStatus.Empty, opener!.TryReadCommand(out _));
            // 契约：API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand —— 空环 TryPeekCommand 返回 Empty
            Assert.Equal(SynStatus.Empty, opener.TryPeekCommand(out _, out _));
            // 契约：API RingChannel —— ReadPendingBytes 为读环中尚未被读走的字节数，空环为 0
            Assert.Equal(0, opener.ReadPendingBytes);
            // 契约：API RingChannel —— WritePendingBytes 为写环中尚未被读走的字节数，空环为 0
            Assert.Equal(0, opener.WritePendingBytes);
            Assert.Equal(0, creator!.WritePendingBytes);
            // 契约：API RingChannel —— WriteFreeBytes 为写环当前剩余可写字节数，空环为整个 RingBytes
            Assert.Equal(creator.RingBytes, creator.WriteFreeBytes);
            // 契约：API RingChannel —— 剩余可写字节数不小于 0
            Assert.True(creator.WriteFreeBytes >= 0);
        }
        finally
        {
            opener?.Dispose();
            creator?.Dispose();
        }
    }

    // ── 1. 零分配读取的失败路径 ───────────────────────────────────────────

    [Fact]
    public void ReadInto_BufferTooSmall_ReturnsPayloadTooLargeWithoutAdvancing()
    {
        string name = NewName();
        RingChannel? creator = null;
        RingChannel? opener = null;
        try
        {
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, null, out creator));
            Assert.Equal(SynStatus.Ok, RingChannel.TryOpen(name, null, out opener));

            byte[] payload = Pattern(10, 17);
            Assert.Equal(SynStatus.Ok, creator!.TryWriteCommand(600, payload));
            int pendingBefore = opener!.ReadPendingBytes;

            byte[] tooSmall = new byte[4];
            // 契约：API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand —— destination 长度小于下一条载荷 → PayloadTooLarge 且不推进
            Assert.Equal(SynStatus.PayloadTooLarge, opener.TryReadCommand(tooSmall, out _, out _));
            Assert.Equal(pendingBefore, opener.ReadPendingBytes);

            // 契约：API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand —— 读指针不推进，更大缓冲区仍能读出同一条
            byte[] enough = new byte[payload.Length];
            Assert.Equal(SynStatus.Ok, opener.TryReadCommand(enough, out uint opcode, out int payloadLength));
            Assert.Equal(600u, opcode);
            Assert.Equal(payload.Length, payloadLength);
            Assert.Equal(payload, enough[..payloadLength]);
        }
        finally
        {
            opener?.Dispose();
            creator?.Dispose();
        }
    }

    // ── 5. 写参数校验 ──────────────────────────────────────────────────────

    [Fact]
    public void WriteCommand_SkipOpcode_ReturnsInvalidArgument()
    {
        string name = NewName();
        RingChannel? creator = null;
        try
        {
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, null, out creator));

            // 契约：API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand —— opcode == SkipOpcode（0xFFFFFFFE）→ InvalidArgument
            Assert.Equal(SynStatus.InvalidArgument, creator!.TryWriteCommand(SkipOpcode, ReadOnlySpan<byte>.Empty));
            // 契约：API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand 返回值表 —— 仅 Ok 表示已发布，被拒绝的写入不产生待读字节
            Assert.Equal(0, creator.WritePendingBytes);
        }
        finally
        {
            creator?.Dispose();
        }
    }

    [Fact]
    public void MaxPayloadBytes_EqualsRingBytesMinus16()
    {
        string name = NewName();
        RingChannel? creator = null;
        RingChannel? created = null;
        try
        {
            // 契约：API RingChannel / MEMORY_CONTRACT §1.4 —— MaxPayloadBytes = RingBytes - 8 - 8
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, new ChannelOptions { RingBytes = 256 }, out creator));
            Assert.Equal(256, creator!.RingBytes);
            Assert.Equal(256 - 16, creator.MaxPayloadBytes);

            string name2 = NewName();
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name2, null, out created));
            // 契约：API RingChannel.MaxPayloadBytes/MaxTotalBytes —— 默认 RingBytes 16384，单帧最大载荷 16368
            Assert.Equal(16384, created!.RingBytes);
            Assert.Equal(16368, created.MaxPayloadBytes);
        }
        finally
        {
            created?.Dispose();
            creator?.Dispose();
        }
    }

    [Fact]
    public void WriteCommand_PayloadLargerThanMax_ReturnsPayloadTooLarge()
    {
        string name = NewName();
        RingChannel? creator = null;
        try
        {
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, new ChannelOptions { RingBytes = 256 }, out creator));
            Assert.Equal(240, creator!.MaxPayloadBytes);

            byte[] over = new byte[241];
            // 契约：API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand —— 载荷超过 MaxPayloadBytes → PayloadTooLarge
            Assert.Equal(SynStatus.PayloadTooLarge, creator.TryWriteCommand(700, over));
            // 契约：API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand —— 未发布则无待读字节
            Assert.Equal(0, creator.WritePendingBytes);
        }
        finally
        {
            creator?.Dispose();
        }
    }

    [Fact]
    public void WriteCommand_ExactMaxPayload_ReturnsOk()
    {
        string name = NewName();
        RingChannel? creator = null;
        RingChannel? opener = null;
        try
        {
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, new ChannelOptions { RingBytes = 256 }, out creator));
            Assert.Equal(SynStatus.Ok, RingChannel.TryOpen(name, null, out opener));

            byte[] payload = Pattern(240, 19);
            Assert.Equal(240, creator!.MaxPayloadBytes);
            // 契约：API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand —— 载荷恰好等于 MaxPayloadBytes（未超过）应写入成功
            Assert.Equal(SynStatus.Ok, creator.TryWriteCommand(710, payload));

            Assert.Equal(SynStatus.Ok, opener!.TryReadCommand(out Command cmd));
            Assert.Equal(710u, cmd.Opcode);
            Assert.Equal(payload, cmd.Payload);
        }
        finally
        {
            opener?.Dispose();
            creator?.Dispose();
        }
    }

    [Fact]
    public void WriteCommand_EmptyPayload_IsValidAndOccupiesEightByteFrame()
    {
        string name = NewName();
        RingChannel? creator = null;
        RingChannel? opener = null;
        try
        {
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, new ChannelOptions { RingBytes = 256 }, out creator));
            Assert.Equal(SynStatus.Ok, RingChannel.TryOpen(name, null, out opener));

            // 契约：MEMORY_CONTRACT §1.4 —— 整帧 = align8(8 + payloadLength)，空载荷帧占 8 B；API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand 未禁止空载荷
            Assert.Equal(SynStatus.Ok, creator!.TryWriteCommand(720, ReadOnlySpan<byte>.Empty));
            Assert.Equal(8, creator.WritePendingBytes);
            Assert.Equal(8, opener!.ReadPendingBytes);

            Assert.Equal(SynStatus.Ok, opener.TryReadCommand(out Command cmd));
            Assert.Equal(720u, cmd.Opcode);
            Assert.Empty(cmd.Payload);
        }
        finally
        {
            opener?.Dispose();
            creator?.Dispose();
        }
    }

    // ── 6. 环满 ────────────────────────────────────────────────────────────

    [Fact]
    public void WriteCommand_RingFull_ReturnsFullAndRecoversAfterRead()
    {
        string name = NewName();
        RingChannel? creator = null;
        RingChannel? opener = null;
        try
        {
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, new ChannelOptions { RingBytes = 256 }, out creator));
            Assert.Equal(SynStatus.Ok, RingChannel.TryOpen(name, null, out opener));
            Assert.Equal(256, creator!.RingBytes);

            // 契约：MEMORY_CONTRACT §1.4 —— 空载荷帧 8 B；256 / 8 = 32 条恰好填满环
            for (int i = 0; i < 32; i++)
            {
                Assert.Equal(SynStatus.Ok, creator.TryWriteCommand(800u + (uint)i, ReadOnlySpan<byte>.Empty));
            }
            Assert.Equal(0, creator.WriteFreeBytes);

            // 契约：API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand —— 环内剩余空间装不下整帧 → Full
            Assert.Equal(SynStatus.Full, creator.TryWriteCommand(900, ReadOnlySpan<byte>.Empty));

            // 契约：API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand —— 读走一条后腾出空间，再写恢复 Ok
            Assert.Equal(SynStatus.Ok, opener!.TryReadCommand(out Command first));
            Assert.Equal(800u, first.Opcode);
            Assert.Empty(first.Payload);
            Assert.Equal(SynStatus.Ok, creator.TryWriteCommand(900, ReadOnlySpan<byte>.Empty));

            // 契约：API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand —— 读端随后仍可读回剩余帧并按序读到新写入的帧
            for (int i = 1; i < 32; i++)
            {
                Assert.Equal(SynStatus.Ok, opener.TryReadCommand(out Command c));
                Assert.Equal(800u + (uint)i, c.Opcode);
            }
            Assert.Equal(SynStatus.Ok, opener.TryReadCommand(out Command tail));
            Assert.Equal(900u, tail.Opcode);
            Assert.Equal(SynStatus.Empty, opener.TryReadCommand(out _));
        }
        finally
        {
            opener?.Dispose();
            creator?.Dispose();
        }
    }

    // ── 7. 环尾跳过标记 ────────────────────────────────────────────────────

    [Fact]
    public void Read_AutoSkipsTailMarker_WhenNextFrameDoesNotFitAtTail()
    {
        string name = NewName();
        RingChannel? creator = null;
        RingChannel? opener = null;
        try
        {
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, new ChannelOptions { RingBytes = 256 }, out creator));
            Assert.Equal(SynStatus.Ok, RingChannel.TryOpen(name, null, out opener));

            // 第一帧：载荷 192 B → 整帧 align8(8 + 192) = 200 B；写后用掉整个环（读走后写指针停在 200）
            // 契约：MEMORY_CONTRACT §1.4 —— 写指针停在偏移 200，环尾剩余 56 B
            byte[] first = Pattern(192, 23);
            Assert.Equal(SynStatus.Ok, creator!.TryWriteCommand(1000, first));
            Assert.Equal(SynStatus.Ok, opener!.TryReadCommand(out Command c1));
            Assert.Equal(1000u, c1.Opcode);
            Assert.Equal(first, c1.Payload);

            // 第二帧：载荷 56 B → 整帧 align8(8 + 56) = 64 B > 56 B（放不下环尾）
            // 总空闲 = 256 - 0 = 256 ≥ 剩余 56 + 整帧 64，契约：MEMORY_CONTRACT §1.4 / API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand —— 写跳过标记（56 B），从环起点写入
            byte[] second = Pattern(56, 29);
            Assert.Equal(SynStatus.Ok, creator.TryWriteCommand(1001, second));

            // 契约：MEMORY_CONTRACT §1.4 / API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand —— 读方自动跳过标记并读回完整帧
            Assert.Equal(SynStatus.Ok, opener.TryReadCommand(out Command c2));
            Assert.Equal(1001u, c2.Opcode);
            Assert.Equal(second.Length, c2.Payload.Length);
            Assert.Equal(second, c2.Payload);
            Assert.Equal(SynStatus.Empty, opener.TryReadCommand(out _));
        }
        finally
        {
            opener?.Dispose();
            creator?.Dispose();
        }
    }

    // ── 8. 释放后的状态 ────────────────────────────────────────────────────

    [Fact]
    public void Dispose_SetsAliveFalseAndOperationsReturnBadState()
    {
        string name = NewName();
        RingChannel? creator = null;
        try
        {
            Assert.Equal(SynStatus.Ok, RingChannel.TryCreate(name, null, out creator));
            // 契约：API RingChannel —— 未释放时 Alive == true
            Assert.True(creator!.Alive);

            creator.Dispose();

            // 契约：API RingChannel —— Dispose 后 Alive == false
            Assert.False(creator.Alive);
            // 契约：API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand —— 段已释放（Alive == false）→ TryWriteCommand 返回 BadState
            Assert.Equal(SynStatus.BadState, creator.TryWriteCommand(1200, ReadOnlySpan<byte>.Empty));
            // 契约：API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand —— 段已释放 → TryPeekCommand / TryReadCommand 返回 BadState
            Assert.Equal(SynStatus.BadState, creator.TryPeekCommand(out _, out _));
            Assert.Equal(SynStatus.BadState, creator.TryReadCommand(out _));
            Assert.Equal(SynStatus.BadState, creator.TryReadCommand(new byte[16], out _, out _));
        }
        finally
        {
            creator?.Dispose();
        }
    }
}
