using System.Diagnostics;
using System.Text;

namespace Synchrotron.Tests;

/// <summary>
/// 测试公共设施：唯一段名、段创建/打开、轮询等待，以及跨进程测试宿主的启动与输出等待。
/// 只使用公开 API；宿主行为按 docs/Test/TESTHOST_CONTRACT.md 约定。
/// </summary>
internal static class TestSupport
{
	/// <summary>契约：TEST_GUIDANCE §5.4 —— 每例唯一段名。</summary>
	internal static string NewSegmentName() => "synchrotron.test." + Guid.NewGuid().ToString("N");

	/// <summary>契约：API §5 —— 默认参数（PageBytes 4096、RingPageCount 4、InitialRegionCount 1）。</summary>
	internal static ChannelOptions DefaultOptions() => new ChannelOptions
	{
		PageBytes = 4096,
		RingPageCount = 4,
		InitialRegionCount = 1,
		MaxRegionCount = 64,
	};

	internal static RingChannel Create(string name, ChannelOptions? options)
	{
		SynStatus status = RingChannel.TryCreate(name, options, out RingChannel? segment);
		Assert.Equal(SynStatus.Ok, status);
		Assert.NotNull(segment);
		return segment!;
	}

	internal static RingChannel Open(string name, ChannelOptions? expectedOptions)
	{
		SynStatus status = RingChannel.TryOpen(name, expectedOptions, out RingChannel? segment);
		Assert.Equal(SynStatus.Ok, status);
		Assert.NotNull(segment);
		return segment!;
	}

	/// <summary>
	/// 轮询等待。契约：API §1 —— 等待与超时由调用方实现。
	/// </summary>
	internal static bool WaitUntil(Func<bool> condition, int timeoutMs)
	{
		long deadline = Environment.TickCount64 + timeoutMs;
		while (Environment.TickCount64 < deadline)
		{
			if (condition())
				return true;

			// 库不提供等待原语，调用方需要退避轮询（API §1）。
			Thread.Sleep(2);
		}

		return condition();
	}
}

/// <summary>
/// 以子进程方式运行的 <c>Synchrotron.TestHost</c>。
/// 契约：TESTHOST_CONTRACT §1 命令行、§2 标准输出、§3 退出码。
/// </summary>
internal sealed class TestHostProcess : IDisposable
{
	private readonly Process _process;
	private readonly List<string> _stdout = [];
	private readonly List<string> _stderr = [];
	private readonly object _gate = new();
	private readonly ManualResetEventSlim _outputChanged = new(false);
	private readonly Task _stdoutPump;
	private readonly Task _stderrPump;

	private TestHostProcess(Process process)
	{
		_process = process;
		_stdoutPump = PumpAsync(process.StandardOutput, _stdout);
		_stderrPump = PumpAsync(process.StandardError, _stderr);
	}

	internal static TestHostProcess Start(params string[] arguments)
	{
		string executable = LocateHostExecutable();
		var startInfo = new ProcessStartInfo(executable)
		{
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			CreateNoWindow = true,
			StandardOutputEncoding = Encoding.UTF8,
			StandardErrorEncoding = Encoding.UTF8,
		};

		foreach (string argument in arguments)
			startInfo.ArgumentList.Add(argument);

		var process = new Process { StartInfo = startInfo };
		process.Start();
		return new TestHostProcess(process);
	}

	internal int ExitCode => _process.ExitCode;

	internal bool WaitForLine(string prefix, int timeoutMs)
	{
		long deadline = Environment.TickCount64 + timeoutMs;
		int scanned = 0;

		while (true)
		{
			lock (_gate)
			{
				for (; scanned < _stdout.Count; scanned++)
				{
					if (_stdout[scanned].StartsWith(prefix, StringComparison.Ordinal))
						return true;
				}
			}

			int remaining = (int)Math.Max(0, deadline - Environment.TickCount64);
			if (remaining == 0)
				return false;

			_outputChanged.Wait(Math.Min(remaining, 100));
			_outputChanged.Reset();
		}
	}

	internal bool WaitForExit(int timeoutMs)
	{
		bool exited = _process.WaitForExit(timeoutMs);
		if (!exited)
			return false;

		_process.WaitForExit();
		try
		{
			Task.WaitAll([_stdoutPump, _stderrPump], 5000);
		}
		catch (AggregateException)
		{
			// 输出泵异常不影响断言；Describe() 仍会给出已有输出。
		}

		return true;
	}

	internal string Describe()
	{
		lock (_gate)
		{
			var builder = new StringBuilder();
			builder.AppendLine($"宿主退出={SafeHasExited()}");
			builder.AppendLine("stdout:");
			foreach (string line in _stdout)
				builder.AppendLine("  " + line);
			builder.AppendLine("stderr:");
			foreach (string line in _stderr)
				builder.AppendLine("  " + line);
			return builder.ToString();
		}
	}

	private bool SafeHasExited()
	{
		try
		{
			return _process.HasExited;
		}
		catch (InvalidOperationException)
		{
			return false;
		}
	}

	private async Task PumpAsync(StreamReader reader, List<string> sink)
	{
		string? line;
		while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) is not null)
		{
			lock (_gate)
			{
				sink.Add(line);
			}

			_outputChanged.Set();
		}
	}

	/// <summary>
	/// 测试 bin 位于 <c>Synchrotron.Tests\bin\&lt;配置&gt;\net11.0-windows\</c>，
	/// 向上 4 层是仓库根（TEST_GUIDANCE §6 的工程结构）。
	/// </summary>
	private static string LocateHostExecutable()
	{
		var platformDir = new DirectoryInfo(AppContext.BaseDirectory);
		DirectoryInfo configDir = platformDir.Parent
			?? throw new InvalidOperationException($"无法从 {AppContext.BaseDirectory} 推导配置目录。");
		DirectoryInfo binDir = configDir.Parent
			?? throw new InvalidOperationException($"无法从 {AppContext.BaseDirectory} 推导 bin 目录。");
		DirectoryInfo projectDir = binDir.Parent
			?? throw new InvalidOperationException($"无法从 {AppContext.BaseDirectory} 推导测试工程目录。");
		DirectoryInfo repositoryRoot = projectDir.Parent
			?? throw new InvalidOperationException($"无法从 {AppContext.BaseDirectory} 推导仓库根。");

		string hostBinRoot = Path.Combine(repositoryRoot.FullName, "Synchrotron.TestHost", "bin", configDir.Name);
		if (Directory.Exists(hostBinRoot))
		{
			foreach (string candidate in Directory.EnumerateFiles(hostBinRoot, "Synchrotron.TestHost.exe", SearchOption.AllDirectories))
				return candidate;
		}

		throw new InvalidOperationException(
			$"未找到 Synchrotron.TestHost.exe（查找根：{hostBinRoot}）。请先构建 Synchrotron.TestHost。");
	}

	public void Dispose()
	{
		try
		{
			if (!SafeHasExited())
			{
				_process.Kill(entireProcessTree: true);
				_process.WaitForExit(5000);
			}
		}
		catch (InvalidOperationException)
		{
			// 进程已退出。
		}
		catch (System.ComponentModel.Win32Exception)
		{
			// 进程已退出或无权终止；不影响测试结果。
		}
		finally
		{
			_process.Dispose();
			_outputChanged.Dispose();
		}
	}
}
