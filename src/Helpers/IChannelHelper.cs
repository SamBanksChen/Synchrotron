// 2026-12-23, 4.0, PurplePhoenixTGT, Deepseek
// Helper 插槽预留接口：当前不实现具体语言辅助类。

using System;

namespace Synchrotron.Helpers;

/// <summary>
/// 面向动态语言（Node.js / Python 等）的辅助插槽预留接口。
/// <br/>用于让使用者按语言友好类型（字符串/字节块等）读写记录，而无需直接按字节数 <c>TryRent</c>。
/// <br/>当前仅预留接口，不提供实现类。
/// </summary>
internal interface IChannelHelper
{
	/// <summary>在批次内租用一块字符串记录。</summary>
	/// <param name="batch">批次句柄。</param>
	/// <param name="value">字符串值。</param>
	/// <param name="record">成功时的记录引用。</param>
	/// <returns><see cref="SynStatus.Ok"/> 或错误码。</returns>
	SynStatus RentString(in RecordBatch batch, string value, out RecordRef record);

	/// <summary>读取一条字符串记录。</summary>
	/// <param name="record">记录引用。</param>
	/// <param name="value">读出的字符串。</param>
	/// <returns><see cref="SynStatus.Ok"/> 或错误码。</returns>
	SynStatus ReadString(in RecordRef record, out string value);

	/// <summary>在批次内租用一块字节记录。</summary>
	/// <param name="batch">批次句柄。</param>
	/// <param name="value">字节内容。</param>
	/// <param name="record">成功时的记录引用。</param>
	/// <returns><see cref="SynStatus.Ok"/> 或错误码。</returns>
	SynStatus RentBytes(in RecordBatch batch, ReadOnlySpan<byte> value, out RecordRef record);

	/// <summary>读取一条字节记录。</summary>
	/// <param name="record">记录引用。</param>
	/// <param name="destination">目标缓冲区。</param>
	/// <returns><see cref="SynStatus.Ok"/> 或错误码。</returns>
	SynStatus ReadBytes(in RecordRef record, Span<byte> destination);
}
