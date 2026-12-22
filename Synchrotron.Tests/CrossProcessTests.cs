namespace Synchrotron.Tests;

/// <summary>
/// 跨进程验证：测试进程作创建方，<c>Synchrotron.TestHost</c> 作打开方。
/// 契约来源：TESTHOST_CONTRACT §1–§7、API §4.5/§4.6/§4.8。
/// </summary>
public sealed class CrossProcessTests
{
	// 契约：TESTHOST_CONTRACT §4/§5/§7 —— 测试写 WriteRing，宿主收到 CALL 并经 ReadRing 回复
	[Fact]
	public void Command_CreatorToHostOpener_HostPrintsCallAndReplies()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		using var creator = TestSupport.Create(name, options);
		using var host = TestHostProcess.Start(
			"--role", "opener",
			"--name", name,
			"--page-bytes", "4096",
			"--ring-pages", "4",
			"--wait-peer-ms", "15000",
			"--serve-ms", "15000",
			"--arg", "42");

		Assert.True(host.WaitForLine("BOUND", 15000), host.Describe());
		Assert.True(TestSupport.WaitUntil(() => creator.IsPeerPresent, 15000), "契约：TryOpen 认领对端位置后 IsPeerPresent 为真。\n" + host.Describe());
		Assert.True(host.WaitForLine("PEER_PRESENT", 15000), host.Describe());

		// opcode 1 = Echo，宿主回复自己的 args[0]（TESTHOST_CONTRACT §5）。
		Assert.Equal(SynStatus.Ok, creator.TryWriteCommand(creator.WriteRing, 1, ReadOnlySpan<byte>.Empty));
		Assert.True(host.WaitForLine("CALL opcode=1", 15000), host.Describe());

		Command? reply = WaitForCommand(creator, creator.ReadRing, 15000);
		Assert.True(reply is not null, "契约：宿主回复 opcode 0xFFFFFFFF + int64 载荷。\n" + host.Describe());
		Command command = reply.GetValueOrDefault();
		Assert.Equal(0xFFFFFFFFu, command.Opcode);
		Assert.Equal(sizeof(long), command.Payload.Length);
		Assert.Equal(42L, BitConverter.ToInt64(command.Payload, 0));
	}

	// 契约：TESTHOST_CONTRACT §5 opcode 4（ReadRecord）/§7 —— 创建方写的数据页记录可被宿主读回
	[Fact]
	public void Record_WrittenByCreator_ReadableByHostOpener()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		using var creator = TestSupport.Create(name, options);
		using var host = TestHostProcess.Start(
			"--role", "opener",
			"--name", name,
			"--page-bytes", "4096",
			"--ring-pages", "4",
			"--wait-peer-ms", "15000",
			"--serve-ms", "15000");

		Assert.True(host.WaitForLine("BOUND", 15000), host.Describe());
		Assert.True(TestSupport.WaitUntil(() => creator.IsPeerPresent, 15000), "契约：TryOpen 认领对端位置后 IsPeerPresent 为真。\n" + host.Describe());
		Assert.True(host.WaitForLine("PEER_PRESENT", 15000), host.Describe());

		byte[] data = new byte[512];
		for (int i = 0; i < data.Length; i++)
			data[i] = (byte)(i * 11 + 3);
		long expectedSum = 0;
		foreach (byte value in data)
			expectedSum += value;

		Assert.Equal(SynStatus.Ok, creator.TryWriteRecord(data, out RecordRef record));

		// 契约：TESTHOST_CONTRACT §5 —— ReadRecord 载荷 20 字节，全部小端
		byte[] request = new byte[20];
		BitConverter.TryWriteBytes(request.AsSpan(0), record.RegionIndex);
		BitConverter.TryWriteBytes(request.AsSpan(4), record.PageIndex);
		BitConverter.TryWriteBytes(request.AsSpan(8), (uint)record.Offset);
		BitConverter.TryWriteBytes(request.AsSpan(12), (uint)record.Length);
		BitConverter.TryWriteBytes(request.AsSpan(16), record.Generation);
		Assert.Equal(SynStatus.Ok, creator.TryWriteCommand(creator.WriteRing, 4, request));
		Assert.True(host.WaitForLine("CALL opcode=4 len=20", 15000), host.Describe());

		Command? reply = WaitForCommand(creator, creator.ReadRing, 15000);
		Assert.True(reply is not null, "契约：宿主应回复 ReadRecord 的字节和。\n" + host.Describe());
		Command command = reply.GetValueOrDefault();
		Assert.Equal(0xFFFFFFFFu, command.Opcode);
		Assert.Equal(sizeof(long), command.Payload.Length);
		Assert.Equal(expectedSum, BitConverter.ToInt64(command.Payload, 0));
	}

	/// <summary>
	/// 轮询读环直到拿到一条指令。契约：API §1「库不做等待循环，轮询与超时由调用方实现」；
	/// API §4.9「等待循环中必须周期性检查 IsResetPending」。
	/// </summary>
	private static Command? WaitForCommand(RingChannel reader, Ring ring, int timeoutMs)
	{
		long deadline = Environment.TickCount64 + timeoutMs;
		while (Environment.TickCount64 < deadline)
		{
			if (reader.IsResetPending)
				reader.TrySyncEpoch(out _);

			if (reader.TryReadCommand(ring, out Command command) == SynStatus.Ok)
				return command;

			if (reader.TryPollPeer(out bool peerExited) == SynStatus.Ok && peerExited)
				return null;

			Thread.Sleep(2);
		}

		return null;
	}
}
