// SPDX-FileCopyrightText: 2026 PurplePhoenixTGT
// SPDX-License-Identifier: LicenseRef-Proprietary
// 2026-09-29, 1.1, PurplePhoenixTGT

// 本文件属于 Synchrotron 项目的一部分，采用项目范围许可：
// - 允许在本项目（含 fork、衍生版）中查看、修改、编译、测试和随项目再分发；
// - 修改或再分发时须保留本版权与许可声明；
// - 未经版权所有者书面许可，禁止将本文件或其内容抽取、剥离为独立库、
//   模板或代码片段，用于 Synchrotron 以外的其他项目。

using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace FiveEYEs.Collections;

/// <summary>
/// 槽位复用型双向链表：节点在 List 中以槽位索引定位，删除后槽位进入自由链可复用。
/// <br/>从 FiveEYEs 个人库复制，用于有序空闲洞表。
/// </summary>
public class SlotLinkedList<T> : ICollection<T>, IEnumerable<T>, IReadOnlyCollection<T>, IList<T>
{
	private struct Node(int next, int prev, T value = default!)
	{
		public T Value = value;
		public int Next = next;   // 没有则为-1, 兼作回收链
		public int Prev = prev;   // 没有则为-1，墓碑为-2

		/// <summary>
		/// Marks this node as a tombstone, clears its value and links it into the free chain. No traversal.
		/// <br/>将该节点标记为墓碑，清空其值并将其挂入自由链。不涉及遍历。
		/// </summary>
		/// <param name="nextRemoved">The previous free-chain head to link to. / 要链接的原自由链头。</param>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public void Removing(int nextRemoved)
		{
			Value = default!;
			Next = nextRemoved;
			Prev = -2;
		}
	}

	readonly List<Node> _nodes = [];
	int _start = -1;
	int _freeHead = -1;// 没有则为-1
	int _last = -1;// 尾槽位，没有则为-1
	int _count = 0;// 有效节点数，O(1) 维护

	/// <summary>
	/// Gets the value of the first node, or default if the list is empty. Does not traverse.
	/// <br/>获取头节点的值，列表为空时返回 default。不涉及遍历。
	/// </summary>
	public T? FirstValue => _start == -1 ? default : _nodes[_start].Value;

	/// <summary>
	/// Gets the slot index of the first node, or -1 if the list is empty. Does not traverse.
	/// <br/>获取头节点的槽位索引，列表为空时为 -1。不涉及遍历。
	/// </summary>
	public int FirstSlot => _start;

	/// <summary>
	/// Gets the value of the last node, or default if the list is empty. Does not traverse.
	/// <br/>获取尾节点的值，列表为空时返回 default。不涉及遍历。
	/// </summary>
	public T? LastValue => _last == -1 ? default : _nodes[_last].Value;

	/// <summary>
	/// Gets the slot index of the last node, or -1 if the list is empty. Does not traverse.
	/// <br/>获取尾节点的槽位索引，列表为空时为 -1。不涉及遍历。
	/// </summary>
	public int LastSlot => _last;

	#region IList<T>
	/// <summary>
	/// Gets or sets the value of the node in the given slot. Does not traverse (direct slot access).
	/// <br/>获取或设置指定槽位节点的值。不涉及遍历（按槽位直接访问）。
	/// </summary>
	/// <param name="slot">The slot index. / 槽位索引。</param>
	/// <returns>The value stored in the slot. / 该槽位存储的值。</returns>
	public T this[int slot]
	{
		get => _nodes[slot].Value;
		set => _nodes.AsSpan()[slot].Value = value;
	}

	/// <summary>
	/// Gets the slot of the next live node after the given slot, or -1 if this is the tail. Does not traverse (O(1)).
	/// <br/>获取指定槽位的下一个有效节点槽位，若为尾节点则返回 -1。不涉及遍历（O(1)）。
	/// </summary>
	public int GetNext(int slot) => (uint)slot < (uint)_nodes.Count ? _nodes[slot].Next : -1;

	/// <summary>
	/// Gets the slot of the previous live node before the given slot, or -1 if this is the head. Does not traverse (O(1)).
	/// <br/>获取指定槽位的前一个有效节点槽位，若为头节点则返回 -1。不涉及遍历（O(1)）。
	/// </summary>
	public int GetPrev(int slot) => (uint)slot < (uint)_nodes.Count ? _nodes[slot].Prev : -1;

	/// <summary>
	/// Returns the value of the node at the given logical index, counting from the head. Head/tail hits O(1) fast paths; otherwise traverses from the nearer end (O(min(index, Count-1-index))).
	/// <br/>返回从头计数第 index 个节点的值。头/尾命中 O(1) 快速路径；其余从较近的一端遍历（O(min(index, Count-1-index))）。
	/// </summary>
	/// <param name="index">The logical index from the head. / 从头开始的逻辑索引。</param>
	/// <returns>The value, or default if out of range. / 值；越界时返回 default。</returns>
	public T? FindAt(int index)
	{
		if ((uint)index >= (uint)_count) return default;

		var nodes = _nodes.AsSpan();
		int current;
		if (index <= (_count >> 1))
		{
			current = _start;
			for (int i = 0; i < index; i++)
				current = nodes[current].Next;
		}
		else
		{
			current = _last;
			for (int back = _count - 1 - index; back > 0; back--)
				current = nodes[current].Prev;
		}
		return nodes[current].Value;
	}

	/// <summary>
	/// Returns the logical index of the first occurrence of the item, or -1 if not found. Traverses the list (O(n)).
	/// <br/>返回首个匹配项的从头逻辑索引，未找到返回 -1。涉及遍历（O(n)）。
	/// </summary>
	int IList<T>.IndexOf(T item)
	{
		if (_start == -1) return -1;
		var nodes = _nodes.AsSpan();
		int current = _start;
		int idx = 0;
		while (current >= 0)
		{
			if (EqualityComparer<T>.Default.Equals(nodes[current].Value, item))
			{
				return idx;
			}
			current = nodes[current].Next;
			idx++;
		}
		return -1;
	}

	/// <summary>
	/// Inserts an item at the given logical index, shifting following nodes. Head/tail hits O(1) fast paths; otherwise traverses from the nearer end (O(min(index, Count-index))).
	/// <br/>在指定逻辑索引处插入项并后移后续节点。头/尾命中 O(1) 快速路径；其余从较近的一端遍历（O(min(index, Count-index))）。
	/// </summary>
	void IList<T>.Insert(int index, T item)
	{
		ArgumentOutOfRangeException.ThrowIfNegative(index);

		// 空表或越界：尾插（O(1)，无需遍历）
		if (_start == -1 || index >= _count)
		{
			AddLast(item);
			return;
		}

		// 头插：O(1) 快速路径，无需遍历
		if (index == 0)
		{
			AddFirst(item);
			return;
		}

		// 其余：从较近的一端遍历定位
		var nodes = _nodes.AsSpan();
		int current;
		if (index <= (_count >> 1))
		{
			current = _start;
			for (int i = 0; i < index; i++)
				current = nodes[current].Next;
		}
		else
		{
			current = _last;
			for (int back = _count - 1 - index; back > 0; back--)
				current = nodes[current].Prev;
		}

		// 复用 AddBefore，统一维护头/尾/计数
		AddBefore(current, item);
	}

	/// <summary>
	/// Removes the node at the given logical index and recycles its slot. Head/tail hits O(1) fast paths; otherwise traverses from the nearer end (O(min(index, Count-1-index))).
	/// <br/>移除指定逻辑索引处的节点并回收其槽位。头/尾命中 O(1) 快速路径；其余从较近的一端遍历（O(min(index, Count-1-index))）。
	/// </summary>
	void IList<T>.RemoveAt(int index)
	{
		if ((uint)index >= (uint)_count)
			throw new ArgumentOutOfRangeException(nameof(index));

		// 首/尾：O(1) 快速路径，无需遍历
		if (index == 0)
		{
			RemoveFirst();
			return;
		}
		if (index == _count - 1)
		{
			RemoveLast();
			return;
		}

		// 其余：从较近的一端遍历定位
		var nodes = _nodes.AsSpan();
		int current;
		if (index <= (_count >> 1))
		{
			current = _start;
			for (int i = 0; i < index; i++)
				current = nodes[current].Next;
		}
		else
		{
			current = _last;
			for (int back = _count - 1 - index; back > 0; back--)
				current = nodes[current].Prev;
		}

		// 复用 RemoveSlot，统一维护头/尾/计数
		RemoveSlot(current);
	}

	#endregion

	#region ICollection<T>
	/// <summary>
	/// Gets the number of live nodes in the list. Does not traverse (maintained in O(1)).
	/// <br/>获取列表中有效节点的数量。不涉及遍历（O(1) 维护）。
	/// </summary>
	public int Count => _count;

	/// <summary>
	/// Gets a value indicating whether the list is read-only. Always false. Does not traverse.
	/// <br/>获取一个值，指示列表是否只读。恒为 false。不涉及遍历。
	/// </summary>
	public bool IsReadOnly => false;

	/// <summary>
	/// Adds a value to the end of the list. Does not traverse.
	/// <br/>将值添加到列表末尾。不涉及遍历。
	/// </summary>
	void ICollection<T>.Add(T value) => AddLast(value);

	/// <summary>
	/// Removes all nodes and resets the list. Does not traverse.
	/// <br/>移除所有节点并重置列表。不涉及遍历。
	/// </summary>
	public void Clear()
	{
		_nodes.Clear();
		_start = -1;
		_freeHead = -1;
		_last = -1;
		_count = 0;
	}

	/// <summary>
	/// Determines whether the list contains the specified value. Traverses the live list (O(n)).
	/// <br/>判断列表是否包含指定值。遍历有效链（O(n)）。
	/// </summary>
	public bool Contains(T item) => Find(item) >= 0;

	/// <summary>
	/// Copies the live nodes to an array, starting at the given index. Traverses the list (O(n)).
	/// <br/>从指定起始索引起将有效节点复制到数组。涉及遍历（O(n)）。
	/// </summary>
	public void CopyTo(T[] array, int arrayIndex)
	{
		ArgumentNullException.ThrowIfNull(array);
		ArgumentOutOfRangeException.ThrowIfNegative(arrayIndex);
		if (array.Length - arrayIndex < Count)
			throw new ArgumentException("Destination array is not long enough.");

		int current = _start;
		int i = arrayIndex;
		while (current >= 0)
		{
			array[i++] = _nodes[current].Value;
			current = _nodes[current].Next;
		}
	}

	/// <summary>
	/// Removes the first occurrence of the specified value. Traverses the live list to locate it (O(n)); the removal itself is O(1).
	/// <br/>移除指定值的首个匹配项。先遍历有效链定位（O(n)）；移除本身为 O(1)。
	/// </summary>
	public bool Remove(T item)
	{
		int slot = Find(item);
		if (slot < 0) return false;
		RemoveSlot(slot);
		return true;
	}
	#endregion

	#region LinkedList
	/// <summary>
	/// Adds a value to the head of the list and returns its slot. Does not traverse (O(1)).
	/// <br/>将值添加到链表头部并返回其槽位。不涉及遍历（O(1)）。
	/// </summary>
	/// <param name="value">The value to add. / 要添加的值。</param>
	/// <returns>The slot of the new node. / 新节点的槽位。</returns>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public int AddFirst(T value)
	{
		int slot = AllocateSlot();
		var nodes = _nodes.AsSpan();
		ref Node node = ref nodes[slot];
		node.Value = value;
		node.Prev = -1;
		node.Next = _start;
		if (_start >= 0)
			nodes[_start].Prev = slot;
		else
			_last = slot;
		_start = slot;
		_count++;
		return slot;
	}

	/// <summary>
	/// Adds a value to the tail of the list and returns its slot. Does not traverse (O(1)).
	/// <br/>将值添加到链表尾部并返回其槽位。不涉及遍历（O(1)）。
	/// </summary>
	/// <param name="value">The value to add. / 要添加的值。</param>
	/// <returns>The slot of the new node. / 新节点的槽位。</returns>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public int AddLast(T value)
	{
		int slot = AllocateSlot();
		var nodes = _nodes.AsSpan();
		ref Node node = ref nodes[slot];
		node.Value = value;
		node.Next = -1;
		node.Prev = _last;
		if (_last >= 0)
			nodes[_last].Next = slot;
		else
			_start = slot;
		_last = slot;
		_count++;
		return slot;
	}

	/// <summary>
	/// Inserts a value immediately before the node at the given slot and returns the new slot. Does not traverse (O(1)).
	/// <br/>在指定槽位节点之前插入一个值并返回新槽位。不涉及遍历（O(1)）。
	/// </summary>
	/// <param name="slot">The slot of the node to insert before. / 在其之前插入的节点槽位。</param>
	/// <param name="value">The value to insert. / 要插入的值。</param>
	/// <returns>The slot of the new node. / 新节点的槽位。</returns>
	public int AddBefore(int slot, T value)
	{
		ValidateSlot(slot);
		int newSlot = AllocateSlot();
		var nodes = _nodes.AsSpan();
		ref Node node = ref nodes[slot];
		int prev = node.Prev;
		ref Node newNode = ref nodes[newSlot];
		newNode.Value = value;
		newNode.Prev = prev;
		newNode.Next = slot;
		node.Prev = newSlot;
		if (prev >= 0)
			nodes[prev].Next = newSlot;
		else
			_start = newSlot;
		_count++;
		return newSlot;
	}

	/// <summary>
	/// Inserts a value immediately after the node at the given slot and returns the new slot. Does not traverse (O(1)).
	/// <br/>在指定槽位节点之后插入一个值并返回新槽位。不涉及遍历（O(1)）。
	/// </summary>
	/// <param name="slot">The slot of the node to insert after. / 在其之后插入的节点槽位。</param>
	/// <param name="value">The value to insert. / 要插入的值。</param>
	/// <returns>The slot of the new node. / 新节点的槽位。</returns>
	public int AddAfter(int slot, T value)
	{
		ValidateSlot(slot);
		int newSlot = AllocateSlot();
		var nodes = _nodes.AsSpan();
		ref Node node = ref nodes[slot];
		int next = node.Next;
		ref Node newNode = ref nodes[newSlot];
		newNode.Value = value;
		newNode.Prev = slot;
		newNode.Next = next;
		node.Next = newSlot;
		if (next >= 0)
			nodes[next].Prev = newSlot;
		else
			_last = newSlot;
		_count++;
		return newSlot;
	}

	/// <summary>
	/// Removes the head node. Does not traverse (O(1)). Throws if the list is empty.
	/// <br/>移除头节点。不涉及遍历（O(1)）。列表为空时抛出异常。
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void RemoveFirst()
	{
		if (_start == -1)
			throw new InvalidOperationException("The list is empty.");
		RemoveSlot(_start);
	}

	/// <summary>
	/// Removes the tail node. Does not traverse (O(1)). Throws if the list is empty.
	/// <br/>移除尾节点。不涉及遍历（O(1)）。列表为空时抛出异常。
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void RemoveLast()
	{
		if (_last == -1)
			throw new InvalidOperationException("The list is empty.");
		RemoveSlot(_last);
	}

	/// <summary>
	/// Removes the node at the given slot. Does not traverse (O(1)). Throws if the slot is invalid or already removed.
	/// <br/>移除指定槽位处的节点。不涉及遍历（O(1)）。槽位无效或已被移除时抛出异常。
	/// </summary>
	/// <param name="slot">The slot of the node to remove. / 要移除的节点槽位。</param>
	public void Remove(int slot)
	{
		ValidateSlot(slot);
		RemoveSlot(slot);
	}

	/// <summary>
	/// Finds the slot of the first node equal to the given value, or -1 if not found. Traverses the live list (O(n)).
	/// <br/>查找首个等于给定值的节点槽位，未找到返回 -1。遍历有效链（O(n)）。
	/// </summary>
	/// <param name="value">The value to locate. / 要定位的值。</param>
	/// <returns>The slot of the first match, or -1. / 首个匹配的槽位，未找到为 -1。</returns>
	public int Find(T value)
	{
		var nodes = _nodes.AsSpan();
		int current = _start;
		while (current >= 0)
		{
			if (EqualityComparer<T>.Default.Equals(nodes[current].Value, value))
				return current;
			current = nodes[current].Next;
		}
		return -1;
	}

	/// <summary>
	/// Finds the slot of the last node equal to the given value, or -1 if not found. Traverses the live list (O(n)).
	/// <br/>查找最后一个等于给定值的节点槽位，未找到返回 -1。遍历有效链（O(n)）。
	/// </summary>
	/// <param name="value">The value to locate. / 要定位的值。</param>
	/// <returns>The slot of the last match, or -1. / 最后一个匹配的槽位，未找到为 -1。</returns>
	public int FindLast(T value)
	{
		var nodes = _nodes.AsSpan();
		int current = _start;
		int found = -1;
		while (current >= 0)
		{
			if (EqualityComparer<T>.Default.Equals(nodes[current].Value, value))
				found = current;
			current = nodes[current].Next;
		}
		return found;
	}
	#endregion

	#region 内部辅助
	/// <summary>
	/// Acquires a free slot from the free chain or grows the backing list. Does not traverse. Does not modify list structure.
	/// <br/>从自由链获取一个空槽位，或扩容底层列表。不涉及遍历。不修改链表结构。
	/// </summary>
	/// <returns>A reusable slot index. / 可复用的槽位索引。</returns>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	int AllocateSlot()
	{
		if (_freeHead >= 0)
		{
			int slot = _freeHead;
			_freeHead = _nodes[slot].Next;
			return slot;
		}
		_nodes.Add(new(-1, -1, default!));
		return _nodes.Count - 1;
	}

	/// <summary>
	/// Verifies that the slot refers to a live node. Does not traverse (O(1)).
	/// <br/>校验槽位是否指向有效节点。不涉及遍历（O(1)）。
	/// </summary>
	/// <param name="slot">The slot to validate. / 要校验的槽位。</param>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void ValidateSlot(int slot)
	{
		if ((uint)slot >= (uint)_nodes.Count || _nodes[slot].Prev == -2)
			throw new ArgumentOutOfRangeException(nameof(slot), "The slot is invalid or has been removed.");
	}

	/// <summary>
	/// Unlinks the node at the given slot and recycles it into the free chain, updating head/tail/count. Does not traverse (O(1)).
	/// <br/>摘除指定槽位节点并回收进自由链，同时更新头/尾/计数。不涉及遍历（O(1)）。
	/// </summary>
	/// <param name="slot">The slot of a live node to remove. / 要移除的有效节点槽位。</param>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	void RemoveSlot(int slot)
	{
		var nodes = _nodes.AsSpan();
		ref Node node = ref nodes[slot];
		int prev = node.Prev;
		int next = node.Next;
		if (prev >= 0)
			nodes[prev].Next = next;
		else
			_start = next;
		if (next >= 0)
			nodes[next].Prev = prev;
		else
			_last = prev;
		node.Removing(_freeHead);
		_freeHead = slot;
		_count--;
	}
	#endregion

	/// <summary>
	/// Returns an enumerator that iterates the live nodes from head to tail. Traverses the list.
	/// <br/>返回从头到尾遍历有效节点的枚举器。涉及遍历。
	/// </summary>
	public IEnumerator<T> GetEnumerator()
	{
		int current = _start;
		while (current >= 0)
		{
			yield return _nodes[current].Value;
			current = _nodes[current].Next;
		}
	}

	/// <summary>
	/// Returns a non-generic enumerator that iterates the live nodes. Traverses the list.
	/// <br/>返回遍历有效节点的非泛型枚举器。涉及遍历。
	/// </summary>
	IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
