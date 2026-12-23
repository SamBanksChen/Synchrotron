// SPDX-FileCopyrightText: 2026 PurplePhoenixTGT
// SPDX-License-Identifier: LicenseRef-Proprietary
// 2026-09-21, 1.2, PurplePhoenixTGT

// 本文件属于 Synchrotron 项目的一部分，采用项目范围许可：
// - 允许在本项目（含 fork、衍生版）中查看、修改、编译、测试和随项目再分发；
// - 修改或再分发时须保留本版权与许可声明；
// - 未经版权所有者书面许可，禁止将本文件或其内容抽取、剥离为独立库、模板或代码片段，用于 Synchrotron 以外的其他项目。

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace FiveEYEs.Collections;

/// <summary>
/// List 扩展辅助方法（内部使用）。
/// </summary>
public static class CollectionsExtension
{
	extension<T>(List<T> list)
	{
		/// <summary>
		/// Returns a reference to the element at the specified index in the list.
		/// 返回对列表中指定索引处元素的引用。
		/// </summary>
		/// <param name="index">The zero-based index of the element. 元素的从零开始的索引。</param>
		/// <returns>A reference to the element at <paramref name="index"/>. 对 <paramref name="index"/> 处元素的引用。</returns>
		/// <remarks>
		/// <para>This method exposes the list's internal storage. The returned span must not
		/// outlive a resize of the list; calling <see cref="List{T}.Add"/>, <see cref="List{T}.RemoveAt"/>,
		/// or any operation that changes <see cref="List{T}.Capacity"/> may invalidate it.
		/// Do not mutate the list while the span is in use.</para>
		/// <para>此方法会暴露列表的内部存储。返回的引用不得在列表调整大小后继续存活；
		/// 调用 <see cref="List{T}.Add"/>、<see cref="List{T}.RemoveAt"/> 或任何改变
		/// <see cref="List{T}.Capacity"/> 的操作都可能使其失效。引用使用期间请勿修改列表。</para>
		/// </remarks>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public ref T GetRef(int index) => ref CollectionsMarshal.AsSpan(list)[index];
		/// <summary>
		/// Returns a span over the current contents of the list.
		/// 返回一个涵盖列表当前内容的 span。
		/// </summary>
		/// <returns>A span over the elements currently in the list. 涵盖列表中当前元素的 span。</returns>
		/// <remarks>
		/// <para>This method exposes the list's internal storage. The returned span must not
		/// outlive a resize of the list; calling <see cref="List{T}.Add"/>, <see cref="List{T}.RemoveAt"/>,
		/// or any operation that changes <see cref="List{T}.Capacity"/> may invalidate it.
		/// Do not mutate the list while the span is in use.</para>
		/// <para>此方法会暴露列表的内部存储。返回的 span 不得在列表调整大小后继续存活；
		/// 调用 <see cref="List{T}.Add"/>、<see cref="List{T}.RemoveAt"/> 或任何改变
		/// <see cref="List{T}.Capacity"/> 的操作都可能使其失效。span 使用期间请勿修改列表。</para>
		/// </remarks>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public Span<T> AsSpan() => CollectionsMarshal.AsSpan(list);
	}
}