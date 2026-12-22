// 2026-12-10, 3.0
// 跨进程测试宿主（对应 Synchrotron.CSharp v3，契约见 docs/Test/TESTHOST_CONTRACT.md）。
// 用法：
//   Synchrotron.TestHost --role creator|opener --name <段名>
//       [--page-bytes N] [--ring-pages N] [--serve-ms N] [--wait-peer-ms N]
//       [--call <opcode>] [--arg <long> ...]
// 行为：
//   creator 用 TryCreate、opener 用 TryOpen，两者都等待对端认领完成。
//   环方向：WriteRing 为本进程的写环，ReadRing 为读环（由页归属决定）。
//   带 --call 时：先向写环写一条调用，再轮询读环直到收到 opcode=0xFFFFFFFF 的回复，打印 "REPLY <值>"。
//   不带 --call 时：在 --serve-ms 内服务对端调用并回复，遇到 Shutdown 回复后退出 0。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;

namespace Synchrotron.TestHost;

internal static class Program
{
	private const int ExitOk = 0;
	private const int ExitUsage = 2;
	private const int ExitBindFailed = 3;
	private const int ExitPeerTimeout = 4;
	private const int ExitCallFailed = 5;

	private static int Main(string[] args)
	{
		HostOptions? options = HostOptions.Parse(args);
		if (options is null)
		{
			Console.Error.WriteLine(
				"用法: --role creator|opener --name <段名> [--page-bytes N] [--ring-pages N] " +
				"[--serve-ms N] [--wait-peer-ms N] [--call <opcode>] [--arg <long> ...]");
			return ExitUsage;
		}

		ChannelOptions segmentOptions = new()
		{
			PageBytes = options.PageBytes,
			RingPageCount = options.RingPages,
		};

		RingChannel? segment;
		SynStatus status = options.IsCreator
			? RingChannel.TryCreate(options.Name, segmentOptions, out segment)
			: RingChannel.TryOpen(options.Name, segmentOptions, out segment);

		if (status != SynStatus.Ok || segment is null)
		{
			Console.Error.WriteLine($"BIND_FAILED {status}");
			return ExitBindFailed;
		}

		using (segment)
		{
			Console.WriteLine($"BOUND role={options.Role} pid={Environment.ProcessId}");

			if (!WaitForPeer(segment, options.WaitPeerMilliseconds))
			{
				Console.Error.WriteLine("PEER_TIMEOUT");
				return ExitPeerTimeout;
			}

			Console.WriteLine("PEER_PRESENT");

			// 环的方向由页归属决定：创建方持有第一个环的写权，打开方反之。
			Ring writeRing = segment.WriteRing;
			Ring readRing = segment.ReadRing;

			FunctionTable functions = FunctionTable.CreateDefault(options.Arguments);

			if (options.CallOpcode is uint opcode)
			{
				if (!functions.Contains(opcode))
				{
					Console.Error.WriteLine($"UNKNOWN_OPCODE {opcode}");
					return ExitCallFailed;
				}

				return Call(segment, writeRing, readRing, functions, opcode, options.ServeMilliseconds);
			}

			Serve(segment, writeRing, readRing, functions, options.ServeMilliseconds);
			return ExitOk;
		}
	}

	/// <summary>等待对端认领（握手）完成。</summary>
	/// <param name="segment">段实例。</param>
	/// <param name="timeoutMilliseconds">超时毫秒数。</param>
	/// <returns>对端已出现返回 true；超时返回 false。</returns>
	private static bool WaitForPeer(RingChannel segment, int timeoutMilliseconds)
	{
		Stopwatch watch = Stopwatch.StartNew();
		SpinWait spin = new();

		while (!segment.IsPeerPresent)
		{
			SyncEpochIfNeeded(segment);

			if (watch.ElapsedMilliseconds > timeoutMilliseconds)
				return false;

			spin.SpinOnce();
		}

		return true;
	}

	/// <summary>发起一次调用并等待回复。等待期间继续服务对端的调用。</summary>
	/// <param name="segment">段实例。</param>
	/// <param name="writeRing">本进程的写环。</param>
	/// <param name="readRing">本进程的读环。</param>
	/// <param name="functions">函数表。</param>
	/// <param name="opcode">要调用的 opcode。</param>
	/// <param name="timeoutMilliseconds">等待回复的超时毫秒数。</param>
	/// <returns>退出码。</returns>
	private static int Call(
		RingChannel segment,
		Ring writeRing,
		Ring readRing,
		FunctionTable functions,
		uint opcode,
		int timeoutMilliseconds)
	{
		// 参数在宿主本地（--arg），请求载荷为空。
		SynStatus writeStatus = segment.TryWriteCommand(writeRing, opcode, ReadOnlySpan<byte>.Empty);
		if (writeStatus != SynStatus.Ok)
		{
			Console.Error.WriteLine($"WRITE_FAILED {writeStatus}");
			return ExitCallFailed;
		}

		Stopwatch watch = Stopwatch.StartNew();
		SpinWait spin = new();

		while (watch.ElapsedMilliseconds <= timeoutMilliseconds)
		{
			SyncEpochIfNeeded(segment);

			SynStatus readStatus = segment.TryReadCommand(readRing, out Command command);
			if (readStatus != SynStatus.Ok)
			{
				spin.SpinOnce();
				continue;
			}

			if (command.Opcode == Opcodes.Reply)
			{
				Console.WriteLine($"REPLY {FunctionTable.DecodeReply(command.Payload)}");
				return ExitOk;
			}

			// 对端也发来了调用：按服务模式处理；若收到 Shutdown 则回复后立即退出。
			if (ServeCommand(segment, writeRing, functions, command))
				return ExitOk;
		}

		Console.Error.WriteLine("REPLY_TIMEOUT");
		return ExitCallFailed;
	}

	/// <summary>服务模式：在时限内读取并处理对端调用。</summary>
	/// <param name="segment">段实例。</param>
	/// <param name="writeRing">本进程的写环。</param>
	/// <param name="readRing">本进程的读环。</param>
	/// <param name="functions">函数表。</param>
	/// <param name="serveMilliseconds">服务时长（毫秒）。</param>
	private static void Serve(
		RingChannel segment,
		Ring writeRing,
		Ring readRing,
		FunctionTable functions,
		int serveMilliseconds)
	{
		Stopwatch watch = Stopwatch.StartNew();
		SpinWait spin = new();

		while (watch.ElapsedMilliseconds <= serveMilliseconds)
		{
			SyncEpochIfNeeded(segment);

			SynStatus status = segment.TryReadCommand(readRing, out Command command);
			if (status != SynStatus.Ok)
			{
				spin.SpinOnce();
				continue;
			}

			if (ServeCommand(segment, writeRing, functions, command))
				return;
		}
	}

	/// <summary>执行一条收到的调用并回复。</summary>
	/// <param name="segment">段实例。</param>
	/// <param name="writeRing">本进程的写环。</param>
	/// <param name="functions">函数表。</param>
	/// <param name="command">收到的调用。</param>
	/// <returns>已服务 Shutdown（调用方应退出）时返回 true。</returns>
	private static bool ServeCommand(
		RingChannel segment,
		Ring writeRing,
		FunctionTable functions,
		in Command command)
	{
		Console.WriteLine($"CALL opcode={command.Opcode} len={command.Payload.Length}");

		if (!functions.TryInvoke(segment, command.Opcode, command.Payload, out long value))
		{
			Console.Error.WriteLine($"UNKNOWN_OPCODE {command.Opcode}");
			return false;
		}

		WriteReply(segment, writeRing, value);
		return command.Opcode == Opcodes.Shutdown;
	}

	/// <summary>写一条回复指令。</summary>
	/// <param name="segment">段实例。</param>
	/// <param name="writeRing">本进程的写环。</param>
	/// <param name="value">回复值。</param>
	private static void WriteReply(RingChannel segment, Ring writeRing, long value)
	{
		SynStatus status = segment.TryWriteCommand(writeRing, Opcodes.Reply, FunctionTable.EncodeReply(value));
		if (status != SynStatus.Ok)
			Console.Error.WriteLine($"WRITE_FAILED {status}");
	}

	/// <summary>段已被重置时同步本地状态，避免等待无限挂起。</summary>
	/// <param name="segment">段实例。</param>
	private static void SyncEpochIfNeeded(RingChannel segment)
	{
		if (segment.IsResetPending)
			segment.TrySyncEpoch(out _);
	}
}

/// <summary>命令行参数。</summary>
internal sealed class HostOptions
{
	private HostOptions(
		string role,
		string name,
		int pageBytes,
		int ringPages,
		int serveMilliseconds,
		int waitPeerMilliseconds,
		uint? callOpcode,
		long[] arguments)
	{
		Role = role;
		Name = name;
		PageBytes = pageBytes;
		RingPages = ringPages;
		ServeMilliseconds = serveMilliseconds;
		WaitPeerMilliseconds = waitPeerMilliseconds;
		CallOpcode = callOpcode;
		Arguments = arguments;
	}

	public string Role { get; }

	public string Name { get; }

	public int PageBytes { get; }

	public int RingPages { get; }

	public int ServeMilliseconds { get; }

	public int WaitPeerMilliseconds { get; }

	public uint? CallOpcode { get; }

	public long[] Arguments { get; }

	public bool IsCreator => Role == "creator";

	/// <summary>解析命令行。</summary>
	/// <param name="args">原始参数。</param>
	/// <returns>参数对象；缺失或非法时返回 null。</returns>
	public static HostOptions? Parse(string[] args)
	{
		string? role = null;
		string? name = null;
		int pageBytes = 4096;
		int ringPages = 4;
		int serveMilliseconds = 5000;
		int waitPeerMilliseconds = 10000;
		uint? callOpcode = null;
		List<long> arguments = [];

		for (int i = 0; i < args.Length; i++)
		{
			switch (args[i])
			{
				case "--role":
					if (!TryReadString(args, ref i, out role))
						return null;
					break;
				case "--name":
					if (!TryReadString(args, ref i, out name))
						return null;
					break;
				case "--page-bytes":
					if (!TryReadInt32(args, ref i, out pageBytes))
						return null;
					break;
				case "--ring-pages":
					if (!TryReadInt32(args, ref i, out ringPages))
						return null;
					break;
				case "--serve-ms":
					if (!TryReadInt32(args, ref i, out serveMilliseconds))
						return null;
					break;
				case "--wait-peer-ms":
					if (!TryReadInt32(args, ref i, out waitPeerMilliseconds))
						return null;
					break;
				case "--call":
					if (!TryReadUInt32(args, ref i, out uint opcode))
						return null;
					callOpcode = opcode;
					break;
				case "--arg":
					if (!TryReadInt64(args, ref i, out long argument))
						return null;
					arguments.Add(argument);
					break;
				default:
					return null;
			}
		}

		if (string.IsNullOrWhiteSpace(name))
			return null;

		if (role is not ("creator" or "opener"))
			return null;

		if (pageBytes <= 0 || ringPages <= 0 || serveMilliseconds < 0 || waitPeerMilliseconds < 0)
			return null;

		return new HostOptions(role, name, pageBytes, ringPages, serveMilliseconds, waitPeerMilliseconds, callOpcode, [.. arguments]);
	}

	private static bool TryReadString(string[] args, ref int index, out string? value)
	{
		if (index + 1 >= args.Length)
		{
			value = null;
			return false;
		}

		value = args[++index];
		return true;
	}

	private static bool TryReadInt32(string[] args, ref int index, out int value)
	{
		value = 0;
		return index + 1 < args.Length
			&& int.TryParse(args[++index], NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
	}

	private static bool TryReadUInt32(string[] args, ref int index, out uint value)
	{
		value = 0;
		return index + 1 < args.Length
			&& uint.TryParse(args[++index], NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
	}

	private static bool TryReadInt64(string[] args, ref int index, out long value)
	{
		value = 0;
		return index + 1 < args.Length
			&& long.TryParse(args[++index], NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
	}
}
