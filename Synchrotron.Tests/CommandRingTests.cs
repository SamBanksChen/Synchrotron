namespace Synchrotron.Tests;

/// <summary>
/// 指令环读写。
/// 契约来源：API §2.4/§4.4/§4.5/§4.6。
/// </summary>
public sealed class CommandRingTests
{
	// 契约：API §4.5/§4.6 —— 写后读内容与 opcode 一致
	[Fact]
	public void WriteThenRead_ReturnsSameOpcodeAndPayload()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		using var creator = TestSupport.Create(name, options);
		using var opener = TestSupport.Open(name, options);
		byte[] payload = [1, 2, 3, 4, 5];

		Assert.Equal(SynStatus.Ok, creator.TryWriteCommand(creator.WriteRing, 100, payload));
		Assert.Equal(SynStatus.Ok, opener.TryReadCommand(opener.ReadRing, out Command command));

		Assert.Equal(100u, command.Opcode);
		Assert.Equal(payload, command.Payload);
	}

	// 契约：API §4.6 —— TryPeekCommand 不推进读指针
	[Fact]
	public void PeekCommand_DoesNotAdvanceReadPointer()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		using var creator = TestSupport.Create(name, options);
		using var opener = TestSupport.Open(name, options);
		byte[] payload = [7, 8, 9];
		Assert.Equal(SynStatus.Ok, creator.TryWriteCommand(creator.WriteRing, 55, payload));

		Assert.Equal(SynStatus.Ok, opener.TryPeekCommand(opener.ReadRing, out uint firstOpcode, out int firstLength));
		Assert.Equal(SynStatus.Ok, opener.TryPeekCommand(opener.ReadRing, out uint secondOpcode, out int secondLength));
		Assert.Equal(55u, firstOpcode);
		Assert.Equal(3, firstLength);
		Assert.Equal(55u, secondOpcode);
		Assert.Equal(3, secondLength);

		Assert.Equal(SynStatus.Ok, opener.TryReadCommand(opener.ReadRing, out Command command));
		Assert.Equal(55u, command.Opcode);
		Assert.Equal(payload, command.Payload);
	}

	// 契约：API §4.6 —— 读空返回 Empty
	[Fact]
	public void ReadCommand_EmptyRing_ReturnsEmpty()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		using var creator = TestSupport.Create(name, options);
		using var opener = TestSupport.Open(name, options);

		Assert.Equal(SynStatus.Empty, opener.TryReadCommand(opener.ReadRing, out _));
		Assert.Equal(SynStatus.Empty, opener.TryPeekCommand(opener.ReadRing, out _, out _));
	}

	// 契约：API §2.3/§4.5 —— 环 0 由创建方写、环 1 由打开方写；反向写为 InvalidArgument
	[Fact]
	public void WriteCommand_WrongDirection_ReturnsInvalidArgument()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		using var creator = TestSupport.Create(name, options);
		using var opener = TestSupport.Open(name, options);

		Assert.False(creator.IsWriteRing(creator.ReadRing));
		Assert.True(creator.IsWriteRing(creator.WriteRing));
		Assert.False(opener.IsWriteRing(opener.ReadRing));
		Assert.True(opener.IsWriteRing(opener.WriteRing));

		Assert.Equal(SynStatus.InvalidArgument, creator.TryWriteCommand(creator.ReadRing, 1, []));
		Assert.Equal(SynStatus.InvalidArgument, opener.TryWriteCommand(opener.ReadRing, 1, []));
	}

	// 契约：API §4.5 —— opcode == SkipOpcode 返回 InvalidArgument
	[Fact]
	public void WriteCommand_ReservedSkipOpcode_ReturnsInvalidArgument()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		using var creator = TestSupport.Create(name, options);

		uint skipOpcode = Convert.ToUInt32(CommandFormat.SkipOpcode);

		Assert.Equal(SynStatus.InvalidArgument, creator.TryWriteCommand(creator.WriteRing, skipOpcode, []));
	}

	// 契约：API §4.4/§4.5 —— 载荷超过 MaxPayloadBytes 返回 PayloadTooLarge
	[Fact]
	public void WriteCommand_PayloadOverLimit_ReturnsPayloadTooLarge()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		using var creator = TestSupport.Create(name, options);
		int maxPayload = creator.MaxPayloadBytes(creator.WriteRing);
		byte[] payload = new byte[maxPayload + 1];

		Assert.Equal(SynStatus.PayloadTooLarge, creator.TryWriteCommand(creator.WriteRing, 1, payload));
		Assert.Equal(0, creator.PendingBytes(creator.WriteRing));
	}

	// 契约：API §4.4/§4.5 —— 恰好等于 MaxPayloadBytes 的载荷可以写入
	[Fact]
	public void WriteCommand_PayloadAtLimit_Succeeds()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		using var creator = TestSupport.Create(name, options);
		int maxPayload = creator.MaxPayloadBytes(creator.WriteRing);
		byte[] payload = new byte[maxPayload];

		Assert.Equal(SynStatus.Ok, creator.TryWriteCommand(creator.WriteRing, 1, payload));
		Assert.True(creator.PendingBytes(creator.WriteRing) > 0, "契约：写入即发布，待读字节数应大于 0。");
	}

	// 契约：API §4.5 —— 写满返回 Full，且不自动等待
	[Fact]
	public void WriteCommand_RingFull_ReturnsFullWithoutWaiting()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		using var creator = TestSupport.Create(name, options);
		byte[] payload = new byte[8];
		int capacity = creator.Capacity(creator.WriteRing);
		int frameBytes = CommandFormat.FrameBytes(payload.Length);
		int maxFrames = capacity / frameBytes + 2;

		SynStatus status = SynStatus.Ok;
		int written = 0;
		for (int i = 0; i < maxFrames && status == SynStatus.Ok; i++)
		{
			status = creator.TryWriteCommand(creator.WriteRing, 1, payload);
			if (status == SynStatus.Ok)
				written++;
		}

		Assert.Equal(SynStatus.Full, status);
		Assert.True(written > 0, "契约：环容量至少能容纳一帧。");
		Assert.Equal(0, creator.FreeBytes(creator.WriteRing));
	}

	// 契约：API §4.4 —— FreeBytes = capacity - (write - read)，PendingBytes = write - read
	[Fact]
	public void CapacityQueries_TrackWrittenBytes()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		using var creator = TestSupport.Create(name, options);
		int capacity = creator.Capacity(creator.WriteRing);

		Assert.Equal(capacity, creator.FreeBytes(creator.WriteRing));
		Assert.Equal(0, creator.PendingBytes(creator.WriteRing));

		byte[] payload = [1, 2, 3, 4, 5];
		int frameBytes = CommandFormat.FrameBytes(payload.Length);
		Assert.Equal(SynStatus.Ok, creator.TryWriteCommand(creator.WriteRing, 1, payload));

		Assert.Equal(frameBytes, creator.PendingBytes(creator.WriteRing));
		Assert.Equal(capacity - frameBytes, creator.FreeBytes(creator.WriteRing));
	}

	// 契约：API §4.6 —— 目标缓冲区不足返回 PayloadTooLarge 且不推进读指针
	[Fact]
	public void ReadCommand_DestinationTooSmall_ReturnsPayloadTooLargeAndKeepsPointer()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		using var creator = TestSupport.Create(name, options);
		using var opener = TestSupport.Open(name, options);
		byte[] payload = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
		Assert.Equal(SynStatus.Ok, creator.TryWriteCommand(creator.WriteRing, 1, payload));
		int pendingBefore = opener.PendingBytes(opener.ReadRing);

		Span<byte> small = stackalloc byte[4];
		Assert.Equal(
			SynStatus.PayloadTooLarge,
			opener.TryReadCommand(opener.ReadRing, small, out _, out _));

		Assert.Equal(pendingBefore, opener.PendingBytes(opener.ReadRing));
		Assert.Equal(SynStatus.Ok, opener.TryReadCommand(opener.ReadRing, out Command command));
		Assert.Equal(payload, command.Payload);
	}

	// 契约：API §4.6 —— 零分配变体读回载荷
	[Fact]
	public void ReadCommand_IntoDestination_ReturnsPayload()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		using var creator = TestSupport.Create(name, options);
		using var opener = TestSupport.Open(name, options);
		byte[] payload = [11, 12, 13, 14];
		Assert.Equal(SynStatus.Ok, creator.TryWriteCommand(creator.WriteRing, 9, payload));

		Span<byte> destination = stackalloc byte[32];
		Assert.Equal(
			SynStatus.Ok,
			opener.TryReadCommand(opener.ReadRing, destination, out uint opcode, out int payloadLength));

		Assert.Equal(9u, opcode);
		Assert.Equal(payload.Length, payloadLength);
		Assert.Equal(payload, destination[..payloadLength].ToArray());
	}

	// 契约：API §2.3 —— 两个环互相独立
	[Fact]
	public void TwoRings_AreIndependent()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		using var creator = TestSupport.Create(name, options);
		using var opener = TestSupport.Open(name, options);

		Assert.Equal(SynStatus.Ok, creator.TryWriteCommand(creator.WriteRing, 10, [1]));
		Assert.True(opener.PendingBytes(opener.ReadRing) > 0, "契约：环 0 有待读指令。");
		Assert.Equal(0, opener.PendingBytes(opener.WriteRing));

		Assert.Equal(SynStatus.Ok, opener.TryWriteCommand(opener.WriteRing, 20, [2]));
		Assert.True(creator.PendingBytes(creator.ReadRing) > 0, "契约：环 1 有待读指令。");

		Assert.Equal(SynStatus.Ok, opener.TryReadCommand(opener.ReadRing, out Command fromCreator));
		Assert.Equal(10u, fromCreator.Opcode);
		Assert.Equal(SynStatus.Ok, creator.TryReadCommand(creator.ReadRing, out Command fromOpener));
		Assert.Equal(20u, fromOpener.Opcode);
	}
}
