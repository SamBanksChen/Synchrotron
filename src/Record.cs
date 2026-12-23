// 2026-12-23, 4.0, PurplePhoenixTGT, Deepseek
// 记录引用、连续记录视图与批次句柄。

using System;
using System.Runtime.InteropServices;

namespace Synchrotron;

/// <summary>
/// 一条记录（块）在共享内存中的位置。由租用方产生，连同指令发给对端；双方都用它定位同一段数据。
/// <br/>只含原始类型字段，可直接映射为 C ABI 结构体。
/// </summary>
/// <remarks>构造记录引用。</remarks>
/// <param name="regionIndex">所在片号。</param>
/// <param name="offset">块起点相对片基址的偏移（16 字节对齐）。</param>
/// <param name="length">载荷字节数。</param>
/// <param name="generation">块头代数。</param>
[StructLayout(LayoutKind.Sequential)]
public readonly struct RecordRef(uint regionIndex, int offset, int length, uint generation) : IEquatable<RecordRef>
{
	// 显式字段而非自动属性：让 Sequential 布局的字段顺序由声明保证（16 B，直接对应 C 结构体）。
	private readonly uint _regionIndex = regionIndex;
	private readonly int _offset = offset;
	private readonly int _length = length;
	private readonly uint _generation = generation;

	/// <summary>记录所在的片号。</summary>
	public uint RegionIndex => _regionIndex;

	/// <summary>块起点相对片基址的偏移，16 字节对齐。</summary>
	public int Offset => _offset;

	/// <summary>载荷的字节数。</summary>
	public int Length => _length;

	/// <summary>块头代数；0 表示空闲或未初始化。</summary>
	public uint Generation => _generation;

	/// <summary>是否为空引用（未初始化）。</summary>
	public bool IsEmpty => Generation == 0;

	/// <inheritdoc/>
	public bool Equals(RecordRef other) =>
		RegionIndex == other.RegionIndex && Offset == other.Offset
		&& Length == other.Length && Generation == other.Generation;

	/// <inheritdoc/>
	public override bool Equals(object? obj) => obj is RecordRef other && Equals(other);

	/// <inheritdoc/>
	public override int GetHashCode() => HashCode.Combine(RegionIndex, Offset, Length, Generation);

	/// <summary>比较两个引用是否指向同一条记录。</summary>
	/// <param name="left">左值。</param>
	/// <param name="right">右值。</param>
	/// <returns>相等返回 true。</returns>
	public static bool operator ==(RecordRef left, RecordRef right) => left.Equals(right);

	/// <summary>比较两个引用是否不同。</summary>
	/// <param name="left">左值。</param>
	/// <param name="right">右值。</param>
	/// <returns>不同返回 true。</returns>
	public static bool operator !=(RecordRef left, RecordRef right) => !left.Equals(right);

	/// <inheritdoc/>
	public override string ToString() =>
		$"RecordRef[region={RegionIndex}, offset={Offset}, length={Length}, gen={Generation}]";
}

/// <summary>
/// 一条记录的零拷贝视图，直接映射共享内存；载荷连续，没有跨页分段。
/// <br/>写方通过 <c>TryRent</c> 取得的视图调用 <see cref="AsWritableSpan"/> 写入；
/// 读方通过 <see cref="AsSpan"/> 读取。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly unsafe struct RecordView : IEquatable<RecordView>
{
	// 字段顺序即 C ABI 布局：pointer(8)@0 + record(16)@8 + length(4)@24，共 32 B（4 B 尾部填充，无内部填充）。
	private readonly byte* _pointer;
	private readonly RecordRef _record;
	private readonly int _length;

	internal RecordView(byte* pointer, int length, in RecordRef record)
	{
		_pointer = pointer;
		_record = record;
		_length = length;
	}

	/// <summary>载荷起点（块起点 + 块头字节数）。</summary>
	public byte* Pointer => _pointer;

	/// <summary>载荷字节数。</summary>
	public int Length => _length;

	/// <summary>关联引用（含片号、块起点、代数）。</summary>
	public RecordRef Record => _record;

	/// <summary>只读视图。</summary>
	/// <returns>指向共享内存的只读跨度。</returns>
	public ReadOnlySpan<byte> AsSpan() => new(_pointer, _length);

	/// <summary>可写视图，仅由 <c>TryRent</c> 得到的视图应调用写接口并填充。</summary>
	/// <returns>指向共享内存的可写跨度。</returns>
	public Span<byte> AsWritableSpan() => new(_pointer, _length);

	/// <inheritdoc/>
	public bool Equals(RecordView other) =>
		_pointer == other._pointer && _length == other._length && _record == other._record;

	/// <inheritdoc/>
	public override bool Equals(object? obj) => obj is RecordView other && Equals(other);

	/// <inheritdoc/>
	public override int GetHashCode() => HashCode.Combine((nint)_pointer, _length, _record);

	/// <summary>比较两个视图是否指向同一块内存。</summary>
	/// <param name="left">左值。</param>
	/// <param name="right">右值。</param>
	/// <returns>相等返回 true。</returns>
	public static bool operator ==(RecordView left, RecordView right) => left.Equals(right);

	/// <summary>比较两个视图是否不同。</summary>
	/// <param name="left">左值。</param>
	/// <param name="right">右值。</param>
	/// <returns>不同返回 true。</returns>
	public static bool operator !=(RecordView left, RecordView right) => !left.Equals(right);

	/// <inheritdoc/>
	public override string ToString() => $"RecordView[ptr=0x{(nint)_pointer:X}, length={_length}, {_record}]";
}

/// <summary>
/// 批次句柄：本侧批次内租用的记录，在收到对端回执后一次整批回收。
/// <br/>纯本地句柄，0 表示无效。
/// </summary>
/// <remarks>构造批次句柄。</remarks>
/// <param name="id">批次编号；0 表示无效。</param>
public readonly struct RecordBatch(uint id) : IEquatable<RecordBatch>
{

	/// <summary>批次编号；0 表示无效。</summary>
	public uint Id { get; } = id;

	/// <summary>是否为空句柄。</summary>
	public bool IsEmpty => Id == 0;

	/// <inheritdoc/>
	public bool Equals(RecordBatch other) => Id == other.Id;

	/// <inheritdoc/>
	public override bool Equals(object? obj) => obj is RecordBatch other && Equals(other);

	/// <inheritdoc/>
	public override int GetHashCode() => (int)Id;

	/// <summary>比较两个批次句柄是否相同。</summary>
	/// <param name="left">左值。</param>
	/// <param name="right">右值。</param>
	/// <returns>相同返回 true。</returns>
	public static bool operator ==(RecordBatch left, RecordBatch right) => left.Equals(right);

	/// <summary>比较两个批次句柄是否不同。</summary>
	/// <param name="left">左值。</param>
	/// <param name="right">右值。</param>
	/// <returns>不同返回 true。</returns>
	public static bool operator !=(RecordBatch left, RecordBatch right) => !left.Equals(right);

	/// <inheritdoc/>
	public override string ToString() => $"RecordBatch[{Id}]";
}
