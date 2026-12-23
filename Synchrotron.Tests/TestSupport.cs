using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

namespace Synchrotron.Tests;

/// <summary>
/// 跨进程测试公共支撑（v5.2 API + v5 测试宿主契约）。
/// 只使用 <c>namespace Synchrotron</c> 的公开 API；不引用任何 internal 类型。
/// </summary>
internal static class TestSupport
{
    /// <summary>TESTHOST_CONTRACT §5：所有回复统一使用该 opcode，载荷为 1 个 int64（小端）。</summary>
    public const uint ReplyOpcode = 0xFFFFFFFFu;

    // ---------------------------------------------------------------- 段名与选项

    /// <summary>TEST_GUIDANCE §5.4：每例唯一段名。</summary>
    public static string NewSegmentName() => "synchrotron.test." + Guid.NewGuid().ToString("N");

    /// <summary>唯一段名的别名。</summary>
    public static string UniqueName() => NewSegmentName();

    /// <summary>v5 默认选项：RingBytes = 16384、RegionBytes = 262144（API ChannelOptions）。</summary>
    public static ChannelOptions DefaultOptions() => new()
    {
        RingBytes = 16384,
        RegionBytes = 262144,
    };

    /// <summary>基于 v5 默认选项创建参数，可选开启 AutoGrow（API ChannelOptions）。</summary>
    public static ChannelOptions CreateOptions(bool autoGrow = false)
    {
        ChannelOptions options = DefaultOptions();
        options.AutoGrow = autoGrow;
        return options;
    }

    // ---------------------------------------------------------------- 创建 / 打开包装

    /// <summary>API RingChannel.TryCreate：TryCreate 成功必须返回 Ok 且实例非空。</summary>
    public static RingChannel Create(string name, ChannelOptions? options = null)
    {
        SynStatus status = RingChannel.TryCreate(name, options ?? DefaultOptions(), out RingChannel? segment);
        Assert.True(status == SynStatus.Ok && segment is not null,
            $"TryCreate 应返回 Ok，实际 {status}（契约：API RingChannel.TryCreate）");
        return segment!;
    }

    /// <summary>API RingChannel.TryOpen：TryOpen 成功必须返回 Ok 且实例非空。</summary>
    public static RingChannel Open(string name, ChannelOptions? expectedOptions = null)
    {
        SynStatus status = RingChannel.TryOpen(name, expectedOptions ?? DefaultOptions(), out RingChannel? segment);
        Assert.True(status == SynStatus.Ok && segment is not null,
            $"TryOpen 应返回 Ok，实际 {status}（契约：API RingChannel.TryOpen）");
        return segment!;
    }

    /// <summary>
    /// API RingChannel.TryOpen / RingChannel.TryCreate：段尚未由对端创建或头页 magic 尚未发布时 TryOpen 返回 NotFound，可稍后重试。
    /// 其余非 Ok 状态不属于可重试条件，直接断言失败。
    /// </summary>
    public static RingChannel OpenWithRetry(string name, ChannelOptions? expectedOptions, int timeoutMs)
    {
        Stopwatch sw = Stopwatch.StartNew();
        SpinWait spin = new();
        while (true)
        {
            SynStatus status = RingChannel.TryOpen(name, expectedOptions ?? DefaultOptions(), out RingChannel? segment);
            if (status == SynStatus.Ok)
            {
                Assert.NotNull(segment);
                return segment!;
            }

            Assert.True(status == SynStatus.NotFound,
                $"TryOpen 期望 Ok 或 NotFound，实际 {status}（契约：API RingChannel.TryOpen）");

            if (sw.ElapsedMilliseconds >= timeoutMs)
            {
                Assert.Fail($"等待段 {name} 可打开超时（{timeoutMs} ms），最后状态 {status}（契约：API RingChannel.TryOpen）");
            }

            spin.SpinOnce();
        }
    }

    // ---------------------------------------------------------------- 指令轮询 / 回复编码

    /// <summary>轮询本进程读环，直到读到指定 opcode 的指令或超时（API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand）。</summary>
    public static Command WaitForCommand(RingChannel channel, uint opcode, int timeoutMs, string because)
    {
        Command found = default;
        bool ok = SpinWait.SpinUntil(() =>
        {
            if (channel.TryReadCommand(out Command command) == SynStatus.Ok && command.Opcode == opcode)
            {
                found = command;
                return true;
            }

            return false;
        }, timeoutMs);

        Assert.True(ok, $"等待指令 opcode=0x{opcode:X} 超时（{because}）（契约：API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand）");
        return found;
    }

    /// <summary>
    /// TESTHOST_CONTRACT §5：回复统一为 opcode 0xFFFFFFFF、载荷为 1 个 int64（小端）。
    /// </summary>
    public static long WaitForReply(RingChannel channel, int timeoutMs, string because)
    {
        Command reply = WaitForCommand(channel, ReplyOpcode, timeoutMs, because);
        Assert.True(reply.Payload is { Length: 8 },
            $"回复载荷应为 8 B int64，实际 {reply.Payload?.Length ?? -1} B（契约：TESTHOST_CONTRACT §5）");
        return BinaryPrimitives.ReadInt64LittleEndian(reply.Payload);
    }

    /// <summary>TESTHOST_CONTRACT §5：写回复（opcode 0xFFFFFFFF + int64 小端载荷）。</summary>
    public static void WriteReply(RingChannel channel, long value)
    {
        byte[] payload = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(payload, value);
        SynStatus status = channel.TryWriteCommand(ReplyOpcode, payload);
        Assert.True(status == SynStatus.Ok,
            $"写回复失败：{status}（契约：API RingChannel.TryWriteCommand/TryPeekCommand/TryReadCommand / TESTHOST_CONTRACT §5）");
    }

    /// <summary>API RecordRef：RecordRef 序列化为 regionIndex(4) offset(4) length(4) generation(4)，全部小端。</summary>
    public static byte[] EncodeRecordRef(RecordRef record)
    {
        byte[] payload = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0), record.RegionIndex);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(4), record.Offset);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(8), record.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(12), record.Generation);
        return payload;
    }

    // ---------------------------------------------------------------- 测试宿主进程

    /// <summary>按 TESTHOST_CONTRACT §7 启动测试宿主。</summary>
    public static HostProcess StartHost(params string[] args) => HostProcess.Start(args);

    public static string WaitForLine(HostProcess host, string expectedLineOrPrefix, int timeoutMs = 15000)
        => host.WaitForLine(expectedLineOrPrefix, timeoutMs);

    public static bool WaitForExit(HostProcess host, int timeoutMs = 15000) => host.WaitForExit(timeoutMs);

    /// <summary>等待宿主退出并断言其在超时内退出，返回退出码。</summary>
    public static int WaitForExitAndGetCode(HostProcess host, int timeoutMs = 15000)
    {
        bool exited = host.WaitForExit(timeoutMs);
        Assert.True(exited, $"宿主未在 {timeoutMs} ms 内退出。{host.Describe()}");
        return host.ExitCode;
    }

    public static string Describe(HostProcess host) => host.Describe();

    public static void Dispose(HostProcess host) => host.Dispose();
}

/// <summary>
/// 测试宿主进程包装：收集 stdout/stderr 行、按行等待与超时杀进程。
/// 契约来源：docs/Test/TESTHOST_CONTRACT.md。
/// </summary>
internal sealed class HostProcess : IDisposable
{
    private const string HostExeName = "Synchrotron.TestHost.exe";
    private const string HostProjectDirName = "Synchrotron.TestHost";
    private const string HostTargetFramework = "net11.0-windows";

    private readonly Process _process;
    private readonly object _gate = new();
    private readonly List<string> _stdout = new();
    private readonly List<string> _stderr = new();
    private readonly Task _stdoutTask;
    private readonly Task _stderrTask;

    private HostProcess(Process process)
    {
        _process = process;
        _stdoutTask = Task.Run(() => ReadLoop(process.StandardOutput, _stdout));
        _stderrTask = Task.Run(() => ReadLoop(process.StandardError, _stderr));
    }

    public static HostProcess Start(string[] args)
    {
        string exePath = FindHostExecutable();
        ProcessStartInfo startInfo = new()
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        Process process = new() { StartInfo = startInfo };
        bool started = process.Start();
        Assert.True(started, $"无法启动测试宿主：{exePath}");
        return new HostProcess(process);
    }

    public int ExitCode => _process.ExitCode;

    public IReadOnlyList<string> StdoutLines
    {
        get
        {
            lock (_gate)
            {
                return _stdout.ToArray();
            }
        }
    }

    public IReadOnlyList<string> StderrLines
    {
        get
        {
            lock (_gate)
            {
                return _stderr.ToArray();
            }
        }
    }

    /// <summary>
    /// 等待宿主输出某行：整行相等，或以「expected + 空格」开头（用于 <c>CALL ...</c> 等带参数行）。
    /// 这是外层进程交互的等待，契约行名见 TESTHOST_CONTRACT §2。
    /// </summary>
    public string WaitForLine(string expected, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        lock (_gate)
        {
            while (true)
            {
                foreach (string line in _stdout)
                {
                    if (MatchesLine(line, expected))
                    {
                        return line;
                    }
                }

                long remaining = deadline - Environment.TickCount64;
                if (remaining <= 0)
                {
                    Assert.Fail($"等待宿主输出 \"{expected}\" 超时（{timeoutMs} ms）。{DescribeLocked()}");
                }

                Monitor.Wait(_gate, (int)remaining);
            }
        }
    }

    /// <summary>等待宿主进程退出；退出后等待输出读取任务结束，保证行已入表。</summary>
    public bool WaitForExit(int timeoutMs)
    {
        bool exited;
        try
        {
            exited = _process.WaitForExit(timeoutMs);
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        if (exited)
        {
            try
            {
                Task.WaitAll(new[] { _stdoutTask, _stderrTask }, 5000);
            }
            catch
            {
                // 读取任务异常不影响退出判定。
            }
        }

        return exited;
    }

    public string Describe()
    {
        lock (_gate)
        {
            return DescribeLocked();
        }
    }

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(5000);
            }
        }
        catch
        {
            // 清理阶段忽略异常。
        }

        try
        {
            Task.WaitAll(new[] { _stdoutTask, _stderrTask }, 2000);
        }
        catch
        {
            // 忽略读取任务异常。
        }

        try
        {
            _process.Dispose();
        }
        catch
        {
            // 忽略进程句柄释放异常。
        }
    }

    private void ReadLoop(StreamReader reader, List<string> target)
    {
        try
        {
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                lock (_gate)
                {
                    target.Add(line);
                    Monitor.PulseAll(_gate);
                }
            }
        }
        catch
        {
            // 进程退出或流被关闭时结束读取。
        }
    }

    private string DescribeLocked()
    {
        string state;
        try
        {
            state = _process.HasExited ? $"exit={_process.ExitCode}" : "running";
        }
        catch (Exception ex)
        {
            state = "unknown(" + ex.GetType().Name + ")";
        }

        return $"host state={state}; stdout=[{string.Join(" | ", _stdout)}]; stderr=[{string.Join(" | ", _stderr)}]";
    }

    private static bool MatchesLine(string line, string expected)
        => string.Equals(line, expected, StringComparison.Ordinal)
           || line.StartsWith(expected + " ", StringComparison.Ordinal);

    private static string FindHostExecutable()
    {
        string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        DirectoryInfo? current = new(baseDir);

        // 测试 bin：<root>/Synchrotron.Tests/bin/<配置>/net11.0-windows/；向上 4 层为仓库根。
        for (int i = 0; i < 4 && current is not null; i++)
        {
            current = current.Parent;
        }

        Assert.True(current is not null,
            $"无法从 {baseDir} 向上定位仓库根（契约：测试工程目录布局）");

        string config = new DirectoryInfo(baseDir).Parent?.Name ?? "Debug";
        string root = current!.FullName;
        string hostDir = Path.Combine(root, HostProjectDirName);

        string direct = Path.Combine(hostDir, "bin", config, HostTargetFramework, HostExeName);
        if (File.Exists(direct))
        {
            return direct;
        }

        if (Directory.Exists(hostDir))
        {
            string[] candidates = Directory.GetFiles(hostDir, HostExeName, SearchOption.AllDirectories);
            foreach (string candidate in candidates)
            {
                if (candidate.Contains(Path.DirectorySeparatorChar + config + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }

            if (candidates.Length > 0)
            {
                return candidates[0];
            }
        }

        Assert.Fail($"未找到测试宿主可执行文件（期望 {direct}）。");
        throw new FileNotFoundException("Synchrotron.TestHost.exe not found", direct);
    }
}
