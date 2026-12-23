// 2026-12-23, 4.0, PurplePhoenixTGT, Deepseek
// 多片管理：主片与数据片的命名、片号 CAS 抢占、allocatedBytes 计量、按需懒映射与销毁。

using System;
using System.Collections.Generic;
using System.Threading;

namespace Synchrotron.Internal;

/// <summary>
/// 一个段的所有片的本地集合。主片名为 <c>name</c>，数据片为 <c>name.1</c>、<c>name.2</c>……
/// <br/>非线程安全；由 <see cref="RingChannel"/> 单线程使用。
/// </summary>
internal sealed unsafe class MemoryRegionSet : IDisposable
{
	private readonly string _name;
	private readonly int _dataRegionBytes;
	private readonly Dictionary<uint, MemoryRegion> _mapped = [];

	/// <summary>主片（片号 0）。</summary>
	public MemoryRegion Main { get; }

	private MemoryRegionSet(string name, MemoryRegion main, int dataRegionBytes)
	{
		_name = name;
		Main = main;
		_dataRegionBytes = dataRegionBytes;
		_mapped[0] = main;
	}

	/// <summary>段名字（主片名）。</summary>
	public string Name => _name;

	/// <summary>本进程已映射的片数（含主片）。</summary>
	public int Count => _mapped.Count;

	/// <summary>数据片总字节数（来自主片头页）。</summary>
	public int DataRegionBytes => _dataRegionBytes;

	/// <summary>按片号取已映射的片。</summary>
	/// <param name="regionIndex">片号。</param>
	/// <returns>片实例；未映射返回 null。</returns>
	public MemoryRegion? this[uint regionIndex] =>
		_mapped.TryGetValue(regionIndex, out MemoryRegion? region) ? region : null;

	/// <summary>某个片名。</summary>
	/// <param name="index">片号。</param>
	/// <returns>命名共享内存名。</returns>
	public string RegionName(uint index) => index == 0 ? _name : $"{_name}.{index}";

	/// <summary>创建段：只创建主片。</summary>
	/// <param name="name">段名。</param>
	/// <param name="options">已归一化的段参数。</param>
	/// <param name="set">成功时的实例。</param>
	/// <returns><see cref="SynStatus.Ok"/> 或错误码。</returns>
	public static SynStatus TryCreate(string name, ChannelOptions options, out MemoryRegionSet? set)
	{
		set = null;
		if (SharedMemory.Exists(name))
			return SynStatus.BadState;

		MemoryRegion? main = MemoryRegion.TryCreateMain(name, options);
		if (main is null)
			return SynStatus.BadState;

		set = new MemoryRegionSet(name, main, options.RegionBytes);
		return SynStatus.Ok;
	}

	/// <summary>打开已有段的主片并认领对端位置（<c>openerPid</c> CAS 0→自身 PID）。</summary>
	/// <param name="name">段名。</param>
	/// <param name="expectedOptions">本地预期参数；非 null 时校验环与数据片参数。</param>
	/// <param name="set">成功时的实例。</param>
	/// <returns><see cref="SynStatus.Ok"/> 或错误码。</returns>
	public static SynStatus TryOpen(string name, ChannelOptions? expectedOptions, out MemoryRegionSet? set)
	{
		set = null;

		MemoryRegion? main = MemoryRegion.TryOpen(name, out SynStatus status, expectedIndex: 0, requireMain: true);
		if (main is null)
			return status;

		int ringBytes = *(int*)main.FieldPtr(MemoryLayout.OffsetRingBytes);
		int dataRegionBytes = *(int*)main.FieldPtr(MemoryLayout.OffsetDataRegionBytes);
		if (ringBytes < MemoryLayout.CacheLineBytes
			|| ringBytes > MemoryLayout.MaxRingBytes
			|| dataRegionBytes < MemoryLayout.MinRegionBytes
			|| dataRegionBytes > MemoryLayout.MaxRegionBytes)
		{
			main.Dispose();
			return SynStatus.InvalidArgument;
		}

		if (expectedOptions is not null)
		{
			ChannelOptions normalized = expectedOptions.Normalize();
			if (normalized.RingBytes != ringBytes || normalized.RegionBytes != dataRegionBytes)
			{
				main.Dispose();
				return SynStatus.InvalidArgument;
			}
		}

		// 握手：只有第一个打开方能把 openerPid 从 0 改成自己的 PID。
		int claimed = Interlocked.CompareExchange(
			ref *(int*)main.FieldPtr(MemoryLayout.OffsetOpenerPid),
			unchecked((int)(uint)Environment.ProcessId),
			0);
		if (claimed != 0)
		{
			main.Dispose();
			return SynStatus.BadState;
		}

		set = new MemoryRegionSet(name, main, dataRegionBytes);
		return SynStatus.Ok;
	}

	/// <summary>读取主片头页的 <c>allocatedBytes</c>（仅主片有效）。</summary>
	public ulong AllocatedBytes => Volatile.Read(ref *(ulong*)Main.FieldPtr(MemoryLayout.OffsetAllocatedBytes));

	/// <summary>读取主片头页的 <c>maxTotalBytes</c>（仅主片有效）。</summary>
	public ulong MaxTotalBytes => *(ulong*)Main.FieldPtr(MemoryLayout.OffsetMaxTotalBytes);

	/// <summary>
	/// 抢占一个新片号并创建对应的数据片。
	/// <br/>先通过 <c>allocatedBytes</c> CAS 预占额度，创建失败时回滚；片号由 <c>nextChunkIndex</c> CAS 分配。
	/// </summary>
	/// <param name="owner">本片属主。</param>
	/// <param name="region">成功时的片实例。</param>
	/// <returns>
	/// <see cref="SynStatus.Ok"/> 已创建；
	/// <see cref="SynStatus.Full"/> 加片会超过 <c>maxTotalBytes</c>；
	/// <see cref="SynStatus.BadState"/> 命名对象创建失败（片号已消耗，成为空洞）。
	/// </returns>
	public SynStatus TryAddRegion(ChannelRole owner, out MemoryRegion? region)
	{
		region = null;

		ulong maxTotalBytes = MaxTotalBytes;
		int chunkBytes = _dataRegionBytes;
		ref ulong allocated = ref *(ulong*)Main.FieldPtr(MemoryLayout.OffsetAllocatedBytes);

		// 先预占 allocatedBytes 额度，超限直接 Full。
		if (maxTotalBytes != 0)
		{
			while (true)
			{
				ulong current = Volatile.Read(ref allocated);
				if (current + (ulong)chunkBytes > maxTotalBytes)
					return SynStatus.Full;
				if (Interlocked.CompareExchange(ref allocated, current + (ulong)chunkBytes, current) == current)
					break;
			}
		}
		else
		{
			while (true)
			{
				ulong current = Volatile.Read(ref allocated);
				if (Interlocked.CompareExchange(ref allocated, current + (ulong)chunkBytes, current) == current)
					break;
			}
		}

		ref uint next = ref *(uint*)Main.FieldPtr(MemoryLayout.OffsetNextRegionIndex);
		uint index;
		while (true)
		{
			uint current = Volatile.Read(ref next);
			if (Interlocked.CompareExchange(ref next, current + 1, current) == current)
			{
				index = current;
				break;
			}
		}

		MemoryRegion? created = MemoryRegion.TryCreateData(RegionName(index), index, owner, chunkBytes);
		if (created is null)
		{
			SubAllocated(ref allocated, (ulong)chunkBytes);
			return SynStatus.BadState;
		}

		_mapped[index] = created;
		region = created;
		return SynStatus.Ok;
	}

	/// <summary>销毁指定数据片的本地映射与命名对象，并扣减 <c>allocatedBytes</c>。</summary>
	/// <param name="region">要销毁的片；主片不可销毁。</param>
	/// <returns>成功返回 true。</returns>
	public bool DestroyRegion(MemoryRegion region)
	{
		if (region.Index == 0)
			return false;
		if (!_mapped.Remove(region.Index))
			return false;

		SubAllocated(ref *(ulong*)Main.FieldPtr(MemoryLayout.OffsetAllocatedBytes), (ulong)region.RegionBytes);
		region.Dispose();
		return true;
	}

	private static void SubAllocated(ref ulong allocated, ulong bytes)
	{
		while (true)
		{
			ulong current = Volatile.Read(ref allocated);
			ulong next = current > bytes ? current - bytes : 0;
			if (Interlocked.CompareExchange(ref allocated, next, current) == current)
				return;
		}
	}

	/// <summary>确保指定片号的片已映射（懒加载）；主片始终视为已映射。</summary>
	/// <param name="index">片号。</param>
	/// <param name="region">成功时的片实例。</param>
	/// <returns><see cref="SynStatus.Ok"/> / <see cref="SynStatus.NoRegion"/> / <see cref="SynStatus.BadMagic"/> / <see cref="SynStatus.BadVersion"/>。</returns>
	public SynStatus EnsureMapped(uint index, out MemoryRegion? region)
	{
		region = this[index];
		if (region is not null)
			return SynStatus.Ok;

		MemoryRegion? opened = MemoryRegion.TryOpen(
			RegionName(index),
			out SynStatus status,
			expectedIndex: index,
			expectedRegionBytes: _dataRegionBytes);
		if (opened is null)
			return status == SynStatus.NotFound ? SynStatus.NoRegion : status;

		_mapped[index] = opened;
		region = opened;
		return SynStatus.Ok;
	}

	/// <summary>解除全部片映射。</summary>
	public void Dispose()
	{
		foreach (MemoryRegion region in _mapped.Values)
			region.Dispose();
		_mapped.Clear();
	}
}
