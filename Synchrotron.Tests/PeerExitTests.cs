namespace Synchrotron.Tests;

/// <summary>
/// 对端退出检测与创建方重置。
/// 契约来源：API §4.9、QUICKSTART §5、TESTHOST_CONTRACT §6/§7。
/// </summary>
public sealed class PeerExitTests
{
	// 契约：API §4.9 —— 打开方退出后，创建方 TryPollPeer 报告 peerExited 并完成重置
	[Fact]
	public void PollPeer_AfterHostOpenerExits_ReportsExitAndResetsEpoch()
	{
		string name = TestSupport.NewSegmentName();
		var options = TestSupport.DefaultOptions();
		using var creator = TestSupport.Create(name, options);
		uint epochBefore = creator.Epoch;

		// 契约：TESTHOST_CONTRACT §6.6 —— 服务循环超时后正常退出 0。
		using var host = TestHostProcess.Start(
			"--role", "opener",
			"--name", name,
			"--page-bytes", "4096",
			"--ring-pages", "4",
			"--wait-peer-ms", "15000",
			"--serve-ms", "300");

		Assert.True(host.WaitForLine("BOUND", 15000), host.Describe());
		Assert.True(TestSupport.WaitUntil(() => creator.IsPeerPresent, 15000), "契约：握手完成后创建方才能观察到对端 PID。\n" + host.Describe());
		Assert.True(host.WaitForLine("PEER_PRESENT", 15000), host.Describe());
		Assert.True(host.WaitForExit(15000), "契约：宿主服务超时后应退出。\n" + host.Describe());
		Assert.Equal(0, host.ExitCode);

		bool exited = TestSupport.WaitUntil(
			() => creator.TryPollPeer(out bool peerExited) == SynStatus.Ok && peerExited,
			15000);

		Assert.True(exited, "契约：TryPollPeer 应报告对端已退出。\n" + host.Describe());
		Assert.True(creator.Epoch > epochBefore, "契约：创建方重置后 epoch + 1。");
		Assert.Equal(0u, creator.PeerPid);
		Assert.False(creator.IsPeerPresent);
		Assert.Equal(ChannelState.Ready, creator.State);
	}
}
