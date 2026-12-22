// 2026-12-23, 4.0
// 本侧数据面：拥有的片（临时/持久）、本地洞表、批次与懒映射。

using System;
using System.Collections.Generic;
using System.Threading;
using Synchrotron.Internal.Collections;

namespace Synchrotron.Internal;

/// <summary>
/// 本侧 Arena：管理本侧拥有的片、本地空闲洞表、批次记录、租用/归还/压缩，并委托对端片的懒映射。
/// <br/>非线程安全；由 <see cref="RingChannel"/> 单线程使用。
/// </summary>
internal sealed unsafe class SharedArena
{
	private readonly MemoryRegionSet _set;
	private readonly ChannelRole _role;
	private readonly ChannelOptions _options;
	private readonly int _maxPayload;
	private readonly List<OwnedRegion> _owned = [];
	private readonly Dictionary<uint, BatchEntry> _batches = [];
	private uint _nextBatchId = 1;
	private uint _generationCounter;

	public SharedArena(MemoryRegionSet set, ChannelRole role, ChannelOptions options)
	{
		_set = set;
		_role = role;
		_options = options;
		_maxPayload = Math.Max(
			MemoryLayout.MaxBlockPayload(set.DataRegionBytes),
			MemoryLayout.MaxMainBlockPayload(options.MainDataBytes));
	}

	/// <summary>主片数据区作为持久片登记时使用（仅创建方、MainDataBytes &gt; 0）。</summary>
	public void RegisterOwnedRegion(MemoryRegion region)
	{
		OwnedRegion owned = new(region, isPersistent: true);
		owned.AddHole(region.DataOffset, region.DataBytes);
		_owned.Add(owned);
	}

	/// <summary>本进程拥有的数据片数量。</summary>
	public int OwnedDataRegionCount
	{
		get
		{
			int count = 0;
			foreach (OwnedRegion owned in _owned)
			{
				if (owned.Region.Index != 0)
					count++;
			}
			return count;
		}
	}

	/// <summary>开始一个新批次。</summary>
	public SynStatus TryBeginBatch(out RecordBatch batch)
	{
		batch = default;
		if (!_set.Main.Alive)
			return SynStatus.BadState;

		uint id = _nextBatchId++;
		if (id == 0)
			id = _nextBatchId++;
		_batches[id] = new BatchEntry(id);
		batch = new RecordBatch(id);
		return SynStatus.Ok;
	}

	/// <summary>从本侧片内租用一块记录；提供批次时只从临时片中分配并记入批次。</summary>
	public SynStatus TryRent(in RecordBatch batch, bool hasBatch, int payloadBytes, out RecordRef record, out RecordView view)
	{
		record = default;
		view = default;

		if (!_set.Main.Alive)
			return SynStatus.BadState;
		if (payloadBytes <= 0)
			return SynStatus.InvalidArgument;
		if (payloadBytes > _maxPayload)
			return SynStatus.PayloadTooLarge;

		BatchEntry? entry = null;
		if (hasBatch)
		{
			if (batch.IsEmpty || !_batches.TryGetValue(batch.Id, out entry) || entry.Released)
				return SynStatus.BadState;
		}

		int need = MemoryLayout.AlignBlock(MemoryLayout.BlockHeaderBytes + payloadBytes);
		bool candidatePersistent = !hasBatch;

		OwnedRegion? best = null;
		int bestSlot = -1;
		int bestLength = int.MaxValue;

		for (int i = 0; i < _owned.Count; i++)
		{
			OwnedRegion owned = _owned[i];
			if (!owned.Region.Alive)
				continue;
			if (!candidatePersistent && owned.IsPersistent)
				continue;

			for (int slot = owned.Holes.FirstSlot; slot >= 0; slot = owned.Holes.GetNext(slot))
			{
				Hole candidate = owned.Holes[slot];
				if (candidate.Length >= need && candidate.Length < bestLength)
				{
					best = owned;
					bestSlot = slot;
					bestLength = candidate.Length;
				}
			}
		}

		if (best is null)
		{
			if (!_options.AutoGrow)
				return SynStatus.NoPage;

			SynStatus added = AddRegionCore(isPersistent: false, out OwnedRegion? newOwned);
			if (added == SynStatus.Full)
				return SynStatus.Full;
			if (added != SynStatus.Ok || newOwned is null)
				return SynStatus.NoPage;

			if (entry is not null)
				entry.NewRegions.Add(newOwned.Region.Index);

			best = newOwned;
			bestSlot = newOwned.Holes.FirstSlot;
		}

		Hole hole = best.Holes[bestSlot];
		int offset = hole.Offset;
		Hole remaining = new(hole.Offset + need, hole.Length - need);
		if (remaining.Length == 0)
			best.Holes.Remove(bestSlot);
		else
			best.Holes[bestSlot] = remaining;

		uint generation = NextGeneration();
		byte* block = best.Region.Base + offset;
		*(uint*)block = (uint)payloadBytes;
		*(uint*)(block + 4) = generation;

		record = new RecordRef(best.Region.Index, offset, payloadBytes, generation);
		view = new RecordView(block + MemoryLayout.BlockHeaderBytes, payloadBytes, record);
		if (entry is not null)
			entry.Records.Add(record);
		return SynStatus.Ok;
	}

	/// <summary>按批次整批强制回收（幂等）。</summary>
	public SynStatus TryReleaseBatch(in RecordBatch batch)
	{
		if (!_set.Main.Alive)
			return SynStatus.BadState;
		if (batch.IsEmpty || !_batches.TryGetValue(batch.Id, out BatchEntry? entry))
			return SynStatus.BadState;
		if (entry.Released)
			return SynStatus.Ok;

		foreach (RecordRef record in entry.Records)
		{
			OwnedRegion? owned = FindOwned(record.RegionIndex);
			if (owned is null || !owned.Region.Alive)
				continue;
			SynStatus valid = ValidateBlock(owned.Region, record, out byte* block);
			if (valid != SynStatus.Ok)
				continue;

			*(uint*)(block + 4) = 0;
			owned.AddHole(record.Offset, MemoryLayout.AlignBlock(MemoryLayout.BlockHeaderBytes + record.Length));
		}

		entry.Records.Clear();
		entry.NewRegions.Clear();	// 新建片只记录不销毁，保留复用
		entry.Released = true;
		return SynStatus.Ok;
	}

	/// <summary>读取一条记录，必要时懒映射所在片。</summary>
	public SynStatus TryGetRecord(in RecordRef record, out RecordView view)
	{
		view = default;
		if (!_set.Main.Alive)
			return SynStatus.BadState;
		if (record.Length <= 0 || record.Offset < 0 || record.Offset % MemoryLayout.BlockAlignment != 0)
			return SynStatus.InvalidArgument;

		SynStatus mapped = _set.EnsureMapped(record.RegionIndex, out MemoryRegion? region);
		if (mapped != SynStatus.Ok || region is null)
			return mapped;

		SynStatus valid = ValidateBlock(region, record, out byte* block);
		if (valid != SynStatus.Ok)
			return valid;

		view = new RecordView(block + MemoryLayout.BlockHeaderBytes, record.Length, record);
		return SynStatus.Ok;
	}

	/// <summary>归还本进程拥有的一个块。</summary>
	public SynStatus TryReleaseRecord(in RecordRef record)
	{
		if (!_set.Main.Alive)
			return SynStatus.BadState;
		if (record.Length <= 0 || record.Offset < 0 || record.Offset % MemoryLayout.BlockAlignment != 0)
			return SynStatus.InvalidArgument;

		OwnedRegion? owned = FindOwned(record.RegionIndex);
		if (owned is null || !owned.Region.Alive)
			return SynStatus.InvalidArgument;

		SynStatus valid = ValidateBlock(owned.Region, record, out byte* block);
		if (valid != SynStatus.Ok)
			return valid;

		*(uint*)(block + 4) = 0;
		owned.AddHole(record.Offset, MemoryLayout.AlignBlock(MemoryLayout.BlockHeaderBytes + record.Length));
		return SynStatus.Ok;
	}

	/// <summary>手动申请一片持久片。</summary>
	public SynStatus TryAddPersistentRegion()
	{
		if (!_set.Main.Alive)
			return SynStatus.BadState;
		SynStatus status = AddRegionCore(isPersistent: true, out _);
		return status;
	}

	/// <summary>手动压缩：销毁本侧完全空闲的临时数据片。</summary>
	public SynStatus TryCompact()
	{
		if (!_set.Main.Alive)
			return SynStatus.BadState;

		for (int i = _owned.Count - 1; i >= 0; i--)
		{
			OwnedRegion owned = _owned[i];
			if (owned.Region.Index == 0 || owned.IsPersistent)
				continue;
			if (!IsCompletelyFree(owned))
				continue;

			_owned.RemoveAt(i);
			_set.DestroyRegion(owned.Region);
		}

		return SynStatus.Ok;
	}

	/// <summary>按片号查找本进程拥有的片。</summary>
	public OwnedRegion? FindOwned(uint regionIndex)
	{
		foreach (OwnedRegion owned in _owned)
		{
			if (owned.Region.Index == regionIndex)
				return owned;
		}
		return null;
	}

	private SynStatus AddRegionCore(bool isPersistent, out OwnedRegion? owned)
	{
		owned = null;
		SynStatus status = _set.TryAddRegion(_role, out MemoryRegion? region);
		if (status != SynStatus.Ok || region is null)
			return status;

		OwnedRegion added = new(region, isPersistent);
		added.AddHole(region.DataOffset, region.DataBytes);
		_owned.Add(added);
		owned = added;
		return SynStatus.Ok;
	}

	private uint NextGeneration()
	{
		uint next;
		do
		{
			next = unchecked(++_generationCounter);
		}
		while (next == 0);
		return next;
	}

	private static SynStatus ValidateBlock(MemoryRegion region, in RecordRef record, out byte* block)
	{
		block = null;

		if (record.Offset < region.DataOffset)
			return SynStatus.InvalidArgument;
		int need = MemoryLayout.AlignBlock(MemoryLayout.BlockHeaderBytes + record.Length);
		if ((long)record.Offset + need > region.RegionBytes)
			return SynStatus.InvalidArgument;

		byte* candidate = region.Base + record.Offset;
		uint size = *(uint*)candidate;
		uint generation = Volatile.Read(ref *(uint*)(candidate + 4));
		if (generation == 0 || generation != record.Generation || size != (uint)record.Length)
			return SynStatus.BadState;

		block = candidate;
		return SynStatus.Ok;
	}

	private static bool IsCompletelyFree(OwnedRegion owned)
	{
		if (owned.Holes.Count != 1)
			return false;
		int slot = owned.Holes.FirstSlot;
		if (slot < 0)
			return false;
		Hole hole = owned.Holes[slot];
		return hole.Offset == owned.Region.DataOffset && hole.Length == owned.Region.DataBytes;
	}

	/// <summary>本进程拥有的一片及其本地空闲洞表（按 offset 升序）。</summary>
	public sealed class OwnedRegion(MemoryRegion region, bool isPersistent)
	{
		public MemoryRegion Region { get; } = region;
		public bool IsPersistent { get; } = isPersistent;
		public SlotLinkedList<Hole> Holes { get; } = [];

		/// <summary>把一段空闲区间插回洞表，并与前/后相邻洞合并。</summary>
		public void AddHole(int offset, int length)
		{
			if (length <= 0)
				return;

			int prev = -1;
			int cur = Holes.FirstSlot;
			while (cur >= 0)
			{
				if (Holes[cur].Offset > offset)
					break;
				prev = cur;
				cur = Holes.GetNext(cur);
			}

			// 与后一个洞相邻 → 合并
			if (cur >= 0 && offset + length == Holes[cur].Offset)
			{
				length += Holes[cur].Length;
				Holes.Remove(cur);
			}

			// 与前一个洞相邻 → 合并
			if (prev >= 0 && Holes[prev].Offset + Holes[prev].Length == offset)
			{
				Holes[prev] = new Hole(Holes[prev].Offset, offset + length - Holes[prev].Offset);
				return;
			}

			if (prev >= 0)
				Holes.AddAfter(prev, new Hole(offset, length));
			else
				Holes.AddFirst(new Hole(offset, length));
		}
	}

	/// <summary>本地空闲洞：片内偏移与长度。</summary>
	public readonly record struct Hole(int Offset, int Length);

	private sealed class BatchEntry(uint id)
	{
		public uint Id { get; } = id;
		public List<RecordRef> Records { get; } = [];
		public List<uint> NewRegions { get; } = [];
		public bool Released { get; set; }
	}
}
