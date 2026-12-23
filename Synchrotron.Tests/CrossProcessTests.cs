namespace Synchrotron.Tests;

/// <summary>
/// 跨进程契约测试（Synchrotron API v5.2 + TESTHOST_CONTRACT v5）。
/// 宿主行为断言只依据 docs/Test/TESTHOST_CONTRACT.md；库行为断言只依据 docs/Api/API_CSharp.md。
/// </summary>
public sealed class CrossProcessTests
{
    private const uint OpEcho = 1;
    private const uint OpShutdown = 3;
    private const uint OpReadRecord = 4;

    // 契约：TESTHOST_CONTRACT §1/§5/§6.4/§6.6 —— 宿主作为 opener 加入服务模式；
    //       Echo 的参数来自命令行 --arg，回复 opcode 0xFFFFFFFF + int64 args[0]。
    // 契约：API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand —— 创建方写本进程写环，打开方读本进程读环；TESTHOST_CONTRACT §4 环方向。
    [Fact]
    public void HostAsOpener_ServiceMode_Echo_RepliesArg123()
    {
        string name = TestSupport.NewSegmentName();
        RingChannel? creator = null;
        HostProcess? host = null;
        try
        {
            // 契约：API RingChannel.TryCreate —— TryCreate 仅创建主片
            creator = TestSupport.Create(name, TestSupport.DefaultOptions());

            host = TestSupport.StartHost(
                "--role", "opener", "--name", name,
                "--ring-bytes", "16384", "--region-bytes", "262144",
                "--wait-peer-ms", "15000", "--serve-ms", "15000",
                "--arg", "123");

            // 契约：TESTHOST_CONTRACT §6.4/§6.5 —— opener 打开成功即握手完成，打印 PEER_PRESENT
            TestSupport.WaitForLine(host, "PEER_PRESENT", 15000);

            // 契约：API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand —— TryWriteCommand 写本进程写环，成功返回 Ok
            SynStatus writeStatus = creator.TryWriteCommand(OpEcho, ReadOnlySpan<byte>.Empty);
            Assert.Equal(SynStatus.Ok, writeStatus);

            // 契约：TESTHOST_CONTRACT §5 —— Echo 回复 args[0]（此处为 --arg 123）；
            //       §5 回复统一使用 opcode 0xFFFFFFFF，载荷 8 B int64 小端
            long reply = TestSupport.WaitForReply(creator, 15000, "宿主 opener 服务模式处理 Echo");
            Assert.Equal(123, reply);

            // 契约：TESTHOST_CONTRACT §2 —— 服务模式收到调用打印 CALL opcode=<n> len=<n>
            TestSupport.WaitForLine(host, "CALL opcode=1 len=0", 15000);
        }
        finally
        {
            host?.Dispose();
            creator?.Dispose();
        }
    }

    // 契约：TESTHOST_CONTRACT §5 —— ReadRecord 请求载荷为 16 B RecordRef 序列化，回复记录字节之和；
    //       §7 推荐用法「记录跨进程可读」。
    // 契约：API RecordRef —— RecordRef 16 B 小端布局；API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— TryGetRecord 懒映射对端数据片。
    [Fact]
    public void HostAsOpener_ReadRecord_ReturnsByteSum()
    {
        string name = TestSupport.NewSegmentName();
        RingChannel? creator = null;
        HostProcess? host = null;
        try
        {
            // 契约：API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch；API RingChannel.TryRent/TryGetRecord/TryReleaseRecord —— AutoGrow 开启时 TryRent 可在无洞时自动加临时片
            ChannelOptions options = TestSupport.CreateOptions(autoGrow: true);
            creator = TestSupport.Create(name, options);

            // 宿主 opener 只传 RingBytes/RegionBytes，AutoGrow 保持 false；
            // 契约：API RingChannel.TryOpen —— expectedOptions 只比较 RingBytes 与 RegionBytes，不比较 AutoGrow
            host = TestSupport.StartHost(
                "--role", "opener", "--name", name,
                "--ring-bytes", "16384", "--region-bytes", "262144",
                "--wait-peer-ms", "15000", "--serve-ms", "15000");

            // 契约：TESTHOST_CONTRACT §6.4/§6.5 —— opener 打开成功即握手完成
            TestSupport.WaitForLine(host, "PEER_PRESENT", 15000);

            // 契约：API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch —— TryBeginBatch 返回 Ok 且句柄非空
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            Assert.False(batch.IsEmpty);

            byte[] data = new byte[300];
            for (int i = 0; i < data.Length; i++)
            {
                data[i] = (byte)(i % 251);
            }

            // 契约：API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch —— TryRent(batch, ...) 成功返回非空引用：Generation != 0、Offset 16 对齐、Length == payloadBytes
            SynStatus rentStatus = creator.TryRent(batch, data.Length, out RecordRef record, out RecordView view);
            Assert.Equal(SynStatus.Ok, rentStatus);
            Assert.True(record.Generation != 0, "契约：API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch 租用成功的 RecordRef.Generation 非 0");
            Assert.True(record.Offset % 16 == 0, "契约：API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch 租用成功的 RecordRef.Offset 16 字节对齐");
            Assert.Equal(data.Length, record.Length);

            data.AsSpan().CopyTo(view.AsWritableSpan());

            // 契约：TESTHOST_CONTRACT §5 —— opcode 4 请求载荷为 16 B RecordRef 小端序列化
            byte[] request = TestSupport.EncodeRecordRef(record);
            Assert.Equal(SynStatus.Ok, creator.TryWriteCommand(OpReadRecord, request));

            // 契约：TESTHOST_CONTRACT §5 —— 宿主对记录各字节（0-255）求和作为 int64 回复
            long expectedSum = 0;
            foreach (byte b in data)
            {
                expectedSum += b;
            }

            long reply = TestSupport.WaitForReply(creator, 15000, "宿主 opener 读取跨进程记录");
            Assert.Equal(expectedSum, reply);
        }
        finally
        {
            host?.Dispose();
            creator?.Dispose();
        }
    }

    // 契约：API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch —— 释放批次后旧 RecordRef 失效，TryGetRecord 返回 BadState；
    // 契约：TESTHOST_CONTRACT §5 —— ReadRecord 读取失败时回复 -1。
    [Fact]
    public void HostAsOpener_ReadRecord_AfterReleaseBatch_ReturnsMinusOne()
    {
        string name = TestSupport.NewSegmentName();
        RingChannel? creator = null;
        HostProcess? host = null;
        try
        {
            creator = TestSupport.Create(name, TestSupport.CreateOptions(autoGrow: true));

            host = TestSupport.StartHost(
                "--role", "opener", "--name", name,
                "--ring-bytes", "16384", "--region-bytes", "262144",
                "--wait-peer-ms", "15000", "--serve-ms", "15000");

            // 契约：TESTHOST_CONTRACT §6.4/§6.5 —— 握手完成
            TestSupport.WaitForLine(host, "PEER_PRESENT", 15000);

            // 契约：API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch —— 批次租用
            Assert.Equal(SynStatus.Ok, creator.TryBeginBatch(out RecordBatch batch));
            byte[] data = [1, 2, 3, 4, 5, 6, 7, 8];
            Assert.Equal(SynStatus.Ok, creator.TryRent(batch, data.Length, out RecordRef record, out RecordView view));
            data.AsSpan().CopyTo(view.AsWritableSpan());

            byte[] request = TestSupport.EncodeRecordRef(record);

            // 先确认释放前记录可被宿主读到（建立基线）
            Assert.Equal(SynStatus.Ok, creator.TryWriteCommand(OpReadRecord, request));
            long beforeRelease = TestSupport.WaitForReply(creator, 15000, "释放批次前的 ReadRecord");
            Assert.Equal(36, beforeRelease); // 1+2+3+4+5+6+7+8，契约：TESTHOST_CONTRACT §5

            // 契约：API RingChannel.TryBeginBatch/TryRent/TryReleaseBatch —— TryReleaseBatch 清除块头 generation，旧 RecordRef 失效
            Assert.Equal(SynStatus.Ok, creator.TryReleaseBatch(batch));

            // 契约：TESTHOST_CONTRACT §5 —— 同一 ReadRecord 在 TryGetRecord 非 Ok 时回复 -1
            Assert.Equal(SynStatus.Ok, creator.TryWriteCommand(OpReadRecord, request));
            long afterRelease = TestSupport.WaitForReply(creator, 15000, "释放批次后的 ReadRecord");
            Assert.Equal(-1, afterRelease);
        }
        finally
        {
            host?.Dispose();
            creator?.Dispose();
        }
    }

    // 契约：TESTHOST_CONTRACT §6.7 —— 调用模式先写一条调用（opcode 1、空载荷），等 opcode 0xFFFFFFFF 回复；
    //       §5 —— Echo 回复 args[0]（--arg 42）；§2/§3 —— 收到回复打印 REPLY 42 并正常退出 0。
    // 契约：API RingChannel.TryOpen —— 段未就绪时 TryOpen 返回 NotFound，可重试；成功即认领对端位置。
    [Fact]
    public void HostAsCreator_CallEcho_TestReplies42_HostExitsZeroAndPrintsReply42()
    {
        string name = TestSupport.NewSegmentName();
        RingChannel? opener = null;
        HostProcess? host = null;
        try
        {
            host = TestSupport.StartHost(
                "--role", "creator", "--name", name,
                "--ring-bytes", "16384", "--region-bytes", "262144",
                "--wait-peer-ms", "15000", "--serve-ms", "15000",
                "--call", "1", "--arg", "42");

            // 契约：API RingChannel.TryOpen —— TryOpen 对未就绪段返回 NotFound；TESTHOST_CONTRACT §2 —— BOUND 后等待 opener 认领
            opener = TestSupport.OpenWithRetry(name, TestSupport.DefaultOptions(), 15000);

            // 契约：TESTHOST_CONTRACT §6.7 —— 调用模式写 TryWriteCommand(opcode=1, 空载荷)
            Command call = TestSupport.WaitForCommand(opener, OpEcho, 15000, "宿主 creator 调用模式发起 Echo");
            Assert.Empty(call.Payload);

            // 契约：TESTHOST_CONTRACT §5 —— 回复 opcode 0xFFFFFFFF + int64 42
            TestSupport.WriteReply(opener, 42);

            // 契约：TESTHOST_CONTRACT §2/§6.7 —— 收到回复打印 REPLY 42，退出 0
            int exitCode = TestSupport.WaitForExitAndGetCode(host, 15000);
            Assert.Equal(0, exitCode);
            TestSupport.WaitForLine(host, "REPLY 42", 15000);
        }
        finally
        {
            host?.Dispose();
            opener?.Dispose();
        }
    }

    // 契约：TESTHOST_CONTRACT §6.4 —— creator 轮询 OpenerPid，--wait-peer-ms 超时后 PEER_TIMEOUT；
    //       §3 —— 退出码 4。
    [Fact]
    public void HostAsCreator_WaitPeerTimeout_Exits4WithPeerTimeout()
    {
        string name = TestSupport.NewSegmentName();
        HostProcess? host = null;
        try
        {
            host = TestSupport.StartHost(
                "--role", "creator", "--name", name,
                "--ring-bytes", "16384", "--region-bytes", "262144",
                "--wait-peer-ms", "200", "--serve-ms", "1000");

            // 契约：TESTHOST_CONTRACT §3 —— PEER_TIMEOUT 退出码 4
            int exitCode = TestSupport.WaitForExitAndGetCode(host, 15000);
            Assert.Equal(4, exitCode);
            Assert.Contains(host.StderrLines, line => line.Trim() == "PEER_TIMEOUT");
        }
        finally
        {
            host?.Dispose();
        }
    }

    // 契约：TESTHOST_CONTRACT §6.2 —— TryOpen 失败输出 BIND_FAILED <status>；
    //       §3 —— 退出码 3；API RingChannel.TryOpen —— 段不存在返回 NotFound。
    [Fact]
    public void HostAsOpener_UnknownSegment_Exits3WithBindFailedNotFound()
    {
        string name = TestSupport.NewSegmentName();
        HostProcess? host = null;
        try
        {
            // 不创建该段：宿主 opener 的 TryOpen 应得到 NotFound
            host = TestSupport.StartHost(
                "--role", "opener", "--name", name,
                "--ring-bytes", "16384", "--region-bytes", "262144",
                "--wait-peer-ms", "1000", "--serve-ms", "1000");

            // 契约：TESTHOST_CONTRACT §3 —— BIND_FAILED NotFound，退出码 3
            int exitCode = TestSupport.WaitForExitAndGetCode(host, 15000);
            Assert.Equal(3, exitCode);
            Assert.Contains(host.StderrLines, line => line.Trim() == "BIND_FAILED NotFound");
        }
        finally
        {
            host?.Dispose();
        }
    }

    // 契约：TESTHOST_CONTRACT §3/§6.7 —— 调用模式下不支持的 opcode 输出 UNKNOWN_OPCODE <n>，退出码 5。
    [Fact]
    public void HostAsCreator_CallUnknownOpcode99_Exits5WithUnknownOpcode()
    {
        string name = TestSupport.NewSegmentName();
        RingChannel? opener = null;
        HostProcess? host = null;
        try
        {
            host = TestSupport.StartHost(
                "--role", "creator", "--name", name,
                "--ring-bytes", "16384", "--region-bytes", "262144",
                "--wait-peer-ms", "15000", "--serve-ms", "15000",
                "--call", "99");

            // 契约：TESTHOST_CONTRACT §6.4 —— creator 需 opener 认领后才进入调用模式
            opener = TestSupport.OpenWithRetry(name, TestSupport.DefaultOptions(), 15000);

            // 契约：TESTHOST_CONTRACT §3 —— UNKNOWN_OPCODE 99，退出码 5
            int exitCode = TestSupport.WaitForExitAndGetCode(host, 15000);
            Assert.Equal(5, exitCode);
            Assert.Contains(host.StderrLines, line => line.Trim() == "UNKNOWN_OPCODE 99");
        }
        finally
        {
            host?.Dispose();
            opener?.Dispose();
        }
    }

    // 契约：TESTHOST_CONTRACT §5 —— Shutdown 回复 1；
    //       §6.7/§2 —— 调用模式收到回复打印 REPLY 1 并退出 0。
    [Fact]
    public void HostAsCreator_CallShutdown_TestReplies1_HostExitsZeroAndPrintsReply1()
    {
        string name = TestSupport.NewSegmentName();
        RingChannel? opener = null;
        HostProcess? host = null;
        try
        {
            host = TestSupport.StartHost(
                "--role", "creator", "--name", name,
                "--ring-bytes", "16384", "--region-bytes", "262144",
                "--wait-peer-ms", "15000", "--serve-ms", "15000",
                "--call", "3");

            opener = TestSupport.OpenWithRetry(name, TestSupport.DefaultOptions(), 15000);

            // 契约：TESTHOST_CONTRACT §6.7 —— 调用模式先写调用（opcode 3、空载荷，来自 §5 表）
            Command call = TestSupport.WaitForCommand(opener, OpShutdown, 15000, "宿主 creator 调用模式发起 Shutdown");
            Assert.Empty(call.Payload);

            // 契约：TESTHOST_CONTRACT §5 —— Shutdown 回复 1
            TestSupport.WriteReply(opener, 1);

            // 契约：TESTHOST_CONTRACT §2/§6.7 —— 打印 REPLY 1，退出 0
            int exitCode = TestSupport.WaitForExitAndGetCode(host, 15000);
            Assert.Equal(0, exitCode);
            TestSupport.WaitForLine(host, "REPLY 1", 15000);
        }
        finally
        {
            host?.Dispose();
            opener?.Dispose();
        }
    }

    // 契约：API RingChannel.Dispose —— 库不检测对端退出、不提供段内重置；对端退出后调用方 Dispose 现有实例并按同名重建段。
    // 契约：API RingChannel.TryCreate —— 同名重建成功后 TryCreate 返回 Ok；TESTHOST_CONTRACT §6.6 —— 宿主 Shutdown 后退出 0。
    [Fact]
    public void HostExit_DisposeOpener_RecreateSameName_Succeeds()
    {
        string name = TestSupport.NewSegmentName();
        RingChannel? opener = null;
        RingChannel? recreated = null;
        HostProcess? host = null;
        try
        {
            host = TestSupport.StartHost(
                "--role", "creator", "--name", name,
                "--ring-bytes", "16384", "--region-bytes", "262144",
                "--wait-peer-ms", "15000", "--serve-ms", "15000",
                "--call", "3");

            opener = TestSupport.OpenWithRetry(name, TestSupport.DefaultOptions(), 15000);

            // 契约：TESTHOST_CONTRACT §6.7 —— 调用模式发出 Shutdown；§5 —— 回复 1 后宿主退出 0
            Command call = TestSupport.WaitForCommand(opener, OpShutdown, 15000, "宿主 creator 再次发起 Shutdown");
            Assert.Empty(call.Payload);
            TestSupport.WriteReply(opener, 1);
            Assert.Equal(0, TestSupport.WaitForExitAndGetCode(host, 15000));

            // 契约：API RingChannel.Dispose —— 重建同名段前必须释放所有旧映射句柄
            opener.Dispose();
            opener = null;

            // 契约：API RingChannel.TryCreate；API RingChannel.Dispose —— 旧句柄全部释放后同名 TryCreate 返回 Ok
            SynStatus status = RingChannel.TryCreate(name, TestSupport.DefaultOptions(), out recreated);
            Assert.True(status == SynStatus.Ok, $"同名重建应返回 Ok，实际 {status}（契约：API RingChannel.Dispose）");
            Assert.NotNull(recreated);
        }
        finally
        {
            recreated?.Dispose();
            host?.Dispose();
            opener?.Dispose();
        }
    }
}
