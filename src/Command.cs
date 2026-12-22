// 2026-12-10, 2.0
// 指令读取结果类型。

namespace Synchrotron;

/// <summary>
/// 一条已读出的指令。<see cref="Payload"/> 是载荷的独立副本，调用方可以安全保留。
/// </summary>
public readonly struct Command
{
	/// <summary>构造一条指令。</summary>
	/// <param name="opcode">操作码，含义完全由调用方约定。</param>
	/// <param name="payload">载荷副本。</param>
	public Command(uint opcode, byte[] payload)
	{
		Opcode = opcode;
		Payload = payload;
	}

	/// <summary>操作码。除 <c>SkipOpcode</c> 外，含义由调用方约定。</summary>
	public uint Opcode { get; }

	/// <summary>载荷字节副本。</summary>
	public byte[] Payload { get; }
}
