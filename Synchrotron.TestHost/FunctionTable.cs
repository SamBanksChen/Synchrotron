// 2026-12-10, 3.0
// 函数表：opcode → 本地函数。这是「双方各自维护函数表」的示例实现；
// 库本身不解释 opcode，只负责把 opcode 与载荷原样送达。
// 契约见 docs/Test/TESTHOST_CONTRACT.md：
//   Echo / Add 的参数来自宿主命令行 --arg，不从请求载荷解析；
//   ReadRecord 的参数来自请求载荷（20 字节记录引用）；
//   所有回复统一为 opcode 0xFFFFFFFF + 1 个 int64（小端）。

using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Synchrotron.TestHost;

/// <summary>宿主与对端约定的 opcode。</summary>
internal static class Opcodes
{
	/// <summary>回显：回复 args[0]。</summary>
	public const uint Echo = 1;

	/// <summary>求和：回复所有 args 之和。</summary>
	public const uint Add = 2;

	/// <summary>停机：回复 1，随后宿主退出。</summary>
	public const uint Shutdown = 3;

	/// <summary>读记录：请求载荷为 20 字节记录引用，回复字节和。</summary>
	public const uint ReadRecord = 4;

	/// <summary>回复专用 opcode。</summary>
	public const uint Reply = 0xFFFFFFFF;
}

/// <summary>一条调用的本地实现。载荷为请求携带的原始字节。</summary>
/// <param name="segment">本进程的段实例。</param>
/// <param name="payload">请求载荷。</param>
/// <returns>要回复的 int64 值。</returns>
internal delegate long HostFunction(RingChannel segment, ReadOnlySpan<byte> payload);

/// <summary>
/// 按 opcode 分发到本地函数的最小实现。
/// Echo / Add 使用宿主命令行参数，ReadRecord 使用请求载荷。
/// </summary>
internal sealed class FunctionTable
{
	/// <summary>ReadRecord 请求载荷：chunkIndex / pageIndex / offset / length / generation，各 4 字节。</summary>
	private const int RecordRefBytes = 20;

	private readonly Dictionary<uint, HostFunction> _functions = [];

	/// <summary>注册一个函数。</summary>
	/// <param name="opcode">操作码。</param>
	/// <param name="function">本地实现。</param>
	public void Register(uint opcode, HostFunction function) => _functions[opcode] = function;

	/// <summary>是否注册了该 opcode。</summary>
	/// <param name="opcode">操作码。</param>
	/// <returns>注册过返回 true。</returns>
	public bool Contains(uint opcode) => _functions.ContainsKey(opcode);

	/// <summary>执行一条调用。</summary>
	/// <param name="segment">本进程的段实例。</param>
	/// <param name="opcode">操作码。</param>
	/// <param name="payload">请求载荷。</param>
	/// <param name="value">回复值。</param>
	/// <returns>opcode 已注册并执行返回 true；未注册返回 false。</returns>
	public bool TryInvoke(RingChannel segment, uint opcode, byte[] payload, out long value)
	{
		if (!_functions.TryGetValue(opcode, out HostFunction? function))
		{
			value = 0;
			return false;
		}

		value = function(segment, payload);
		return true;
	}

	/// <summary>构建内置函数表。</summary>
	/// <param name="arguments">宿主命令行 <c>--arg</c> 收集到的参数。</param>
	/// <returns>已注册 Echo / Add / Shutdown / ReadRecord 的函数表。</returns>
	public static FunctionTable CreateDefault(long[] arguments)
	{
		FunctionTable table = new();
		table.Register(Opcodes.Echo, (_, _) => arguments.Length > 0 ? arguments[0] : 0);
		table.Register(Opcodes.Add, (_, _) => Sum(arguments));
		table.Register(Opcodes.Shutdown, static (_, _) => 1);
		table.Register(Opcodes.ReadRecord, static (segment, payload) => SumRecord(segment, payload));
		return table;
	}

	/// <summary>把回复值编码为 1 个 int64 小端载荷。</summary>
	/// <param name="value">回复值。</param>
	/// <returns>8 字节载荷。</returns>
	public static byte[] EncodeReply(long value)
	{
		byte[] payload = new byte[sizeof(long)];
		BinaryPrimitives.WriteInt64LittleEndian(payload, value);
		return payload;
	}

	/// <summary>解码回复载荷。</summary>
	/// <param name="payload">回复载荷。</param>
	/// <returns>解码结果；长度不足 8 字节时返回 0。</returns>
	public static long DecodeReply(ReadOnlySpan<byte> payload) =>
		payload.Length >= sizeof(long) ? BinaryPrimitives.ReadInt64LittleEndian(payload) : 0;

	private static long Sum(long[] values)
	{
		long sum = 0;
		foreach (long value in values)
			sum += value;
		return sum;
	}

	/// <summary>按记录引用取视图，逐段累加字节；任何一步失败返回 -1。</summary>
	private static unsafe long SumRecord(RingChannel segment, ReadOnlySpan<byte> payload)
	{
		if (payload.Length < RecordRefBytes)
			return -1;

		RecordRef record = new(
			BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]),
			BinaryPrimitives.ReadUInt32LittleEndian(payload[4..8]),
			BinaryPrimitives.ReadInt32LittleEndian(payload[8..12]),
			BinaryPrimitives.ReadInt32LittleEndian(payload[12..16]),
			BinaryPrimitives.ReadUInt32LittleEndian(payload[16..20]));

		if (segment.TryGetRecord(record, out RecordView view) != SynStatus.Ok)
			return -1;

		long sum = 0;
		for (int i = 0; i < view.ChunkCount; i++)
		{
			if (!view.TryGetChunk(i, out byte* pointer, out int length))
				return -1;

			for (int j = 0; j < length; j++)
				sum += pointer[j];
		}

		return sum;
	}
}
