// 2026-12-23, 4.0, PurplePhoenixTGT, Deepseek
// 片的本地封装：映射、v5 头页初始化与校验、数据区地址。

using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Synchrotron.Internal;

/// <summary>
/// 一个片：一片命名共享内存，开头 512 字节为头页，其后为数据区（主片另含两个环）。
/// <br/>非线程安全；由 <see cref="RingChannel"/> 单线程使用。
/// </summary>
internal sealed unsafe class MemoryRegion : IDisposable
{
	private readonly SharedMemory _memory;

	private MemoryRegion(SharedMemory memory, uint index, int regionBytes, int dataOffset, ChannelRole owner)
	{
		_memory = memory;
		Index = index;
		RegionBytes = regionBytes;
		DataOffset = dataOffset;
		Owner = owner;
	}

	/// <summary>本片序号；主片为 0。</summary>
	public uint Index { get; }

	/// <summary>本片总字节数。</summary>
	public int RegionBytes { get; }

	/// <summary>数据区相对片基址的偏移。</summary>
	public int DataOffset { get; }

	/// <summary>本片的数据区属主（头页 <c>owner</c> 字段）。</summary>
	public ChannelRole Owner { get; }

	/// <summary>映射是否仍有效。</summary>
	public bool Alive => _memory.Alive;

	/// <summary>片基址。</summary>
	public byte* Base => _memory.Base;

	/// <summary>数据区字节数。</summary>
	public int DataBytes => RegionBytes - DataOffset;

	/// <summary>头页内某个字段的地址。</summary>
	/// <param name="offset">头页内的字节偏移。</param>
	/// <returns>字段地址。</returns>
	public byte* FieldPtr(int offset) => _memory.Base + offset;

	/// <summary>读取头页的一致性快照。</summary>
	/// <returns>头页 512 字节副本。</returns>
	public ChannelHeader Snapshot() => Unsafe.Read<ChannelHeader>(_memory.Base);

	/// <summary>创建并初始化主片（名字 <c>name</c>）。</summary>
	/// <param name="name">共享内存名。</param>
	/// <param name="options">已归一化的段参数。</param>
	/// <returns>成功返回实例；同名已存在或系统拒绝时返回 null。</returns>
	public static MemoryRegion? TryCreateMain(string name, ChannelOptions options)
	{
		int mainBytes = MemoryLayout.MainBytes(options.RingBytes, options.MainDataBytes);
		SharedMemory? memory = SharedMemory.TryCreate(name, mainBytes);
		if (memory is null)
			return null;

		MemoryRegion region = new(memory, 0, mainBytes, MemoryLayout.MainDataOffset(options.RingBytes), ChannelRole.Creator);
		region.InitializeMain(options);
		return region;
	}

	/// <summary>创建并初始化一个数据片（名字 <c>name.N</c>）。</summary>
	/// <param name="name">共享内存名。</param>
	/// <param name="index">片号。</param>
	/// <param name="owner">本片属主。</param>
	/// <param name="regionBytes">数据片总字节数。</param>
	/// <returns>成功返回实例；同名已存在或系统拒绝时返回 null。</returns>
	public static MemoryRegion? TryCreateData(string name, uint index, ChannelRole owner, int regionBytes)
	{
		SharedMemory? memory = SharedMemory.TryCreate(name, regionBytes);
		if (memory is null)
			return null;

		MemoryRegion region = new(memory, index, regionBytes, MemoryLayout.HeaderBytes, owner);
		region.InitializeData();
		return region;
	}

	/// <summary>映射一片已存在的命名共享内存，并按头页校验。</summary>
	/// <param name="name">共享内存名。</param>
	/// <param name="status">失败原因。</param>
	/// <param name="expectedIndex">期望的片号。</param>
	/// <param name="expectedRegionBytes">期望的片字节数（数据片校验用；&lt;= 0 表示不校验）。</param>
	/// <param name="requireMain">是否要求本片为主片。</param>
	/// <returns>成功返回实例；不存在、尚未发布、校验不符时返回 null。</returns>
	public static MemoryRegion? TryOpen(
		string name,
		out SynStatus status,
		uint expectedIndex,
		int expectedRegionBytes = 0,
		bool requireMain = false)
	{
		status = SynStatus.Ok;
		SharedMemory? memory = SharedMemory.TryOpen(name);
		if (memory is null)
		{
			status = SynStatus.NotFound;
			return null;
		}

		if (memory.Length < MemoryLayout.HeaderBytes)
		{
			memory.Dispose();
			status = SynStatus.BadMagic;
			return null;
		}

		byte* baseAddress = memory.Base;
		uint magic = Volatile.Read(ref *(uint*)(baseAddress + MemoryLayout.OffsetMagic));
		if (magic != MemoryLayout.Magic)
		{
			memory.Dispose();
			// magic 最后写：仍为 0 说明创建者尚未完成头页，按「尚未就绪」报告由调用方重试；
			// 非 0 且不符说明目标不是本库的段。
			status = magic == 0 ? SynStatus.NotFound : SynStatus.BadMagic;
			return null;
		}

		if (*(ushort*)(baseAddress + MemoryLayout.OffsetVersionMajor) != MemoryLayout.VersionMajor)
		{
			memory.Dispose();
			status = SynStatus.BadVersion;
			return null;
		}

		int headerBytes = *(int*)(baseAddress + MemoryLayout.OffsetHeaderBytes);
		uint index = *(uint*)(baseAddress + MemoryLayout.OffsetRegionIndex);
		ChannelRole owner = (ChannelRole)(*(int*)(baseAddress + MemoryLayout.OffsetOwner));
		int regionBytes = *(int*)(baseAddress + MemoryLayout.OffsetRegionBytes);
		int dataOffset = *(int*)(baseAddress + MemoryLayout.OffsetDataOffset);

		bool valid = headerBytes == MemoryLayout.HeaderBytes
			&& index == expectedIndex
			&& (owner == ChannelRole.Creator || owner == ChannelRole.Opener)
			&& regionBytes >= MemoryLayout.HeaderBytes + MemoryLayout.BlockHeaderBytes
			&& memory.Length >= regionBytes
			&& dataOffset >= MemoryLayout.HeaderBytes
			&& dataOffset <= regionBytes
			&& (!requireMain || index == 0);
		if (valid && expectedRegionBytes > 0)
			valid = regionBytes == expectedRegionBytes;

		if (!valid)
		{
			memory.Dispose();
			status = SynStatus.InvalidArgument;
			return null;
		}

		return new MemoryRegion(memory, index, regionBytes, dataOffset, owner);
	}

	/// <summary>解除本片映射。</summary>
	public void Dispose() => _memory.Dispose();

	private void InitializeMain(ChannelOptions options)
	{
		new Span<byte>(_memory.Base, MemoryLayout.HeaderBytes).Clear();

		*(ushort*)(_memory.Base + MemoryLayout.OffsetVersionMajor) = MemoryLayout.VersionMajor;
		*(ushort*)(_memory.Base + MemoryLayout.OffsetVersionMinor) = MemoryLayout.VersionMinor;
		*(int*)(_memory.Base + MemoryLayout.OffsetHeaderBytes) = MemoryLayout.HeaderBytes;
		*(int*)(_memory.Base + MemoryLayout.OffsetRegionBytes) = RegionBytes;
		*(uint*)(_memory.Base + MemoryLayout.OffsetRegionIndex) = 0;
		*(int*)(_memory.Base + MemoryLayout.OffsetOwner) = (int)ChannelRole.Creator;
		*(uint*)(_memory.Base + MemoryLayout.OffsetNextRegionIndex) = MemoryLayout.FirstDataRegionIndex;
		*(int*)(_memory.Base + MemoryLayout.OffsetRingBytes) = options.RingBytes;
		*(int*)(_memory.Base + MemoryLayout.OffsetRing0Offset) = MemoryLayout.MainRing0Offset;
		*(int*)(_memory.Base + MemoryLayout.OffsetRing1Offset) = MemoryLayout.MainRing1Offset(options.RingBytes);
		*(int*)(_memory.Base + MemoryLayout.OffsetDataOffset) = DataOffset;
		*(ulong*)(_memory.Base + MemoryLayout.OffsetMaxTotalBytes) = options.MaxTotalBytes;
		*(int*)(_memory.Base + MemoryLayout.OffsetDataRegionBytes) = options.RegionBytes;
		*(ulong*)(_memory.Base + MemoryLayout.OffsetAllocatedBytes) = 0;

		// magic 最后写，作为本片就绪的发布点。
		Volatile.Write(ref *(uint*)(_memory.Base + MemoryLayout.OffsetMagic), MemoryLayout.Magic);
	}

	private void InitializeData()
	{
		new Span<byte>(_memory.Base, MemoryLayout.HeaderBytes).Clear();

		*(ushort*)(_memory.Base + MemoryLayout.OffsetVersionMajor) = MemoryLayout.VersionMajor;
		*(ushort*)(_memory.Base + MemoryLayout.OffsetVersionMinor) = MemoryLayout.VersionMinor;
		*(int*)(_memory.Base + MemoryLayout.OffsetHeaderBytes) = MemoryLayout.HeaderBytes;
		*(int*)(_memory.Base + MemoryLayout.OffsetRegionBytes) = RegionBytes;
		*(uint*)(_memory.Base + MemoryLayout.OffsetRegionIndex) = Index;
		*(int*)(_memory.Base + MemoryLayout.OffsetOwner) = (int)Owner;
		*(int*)(_memory.Base + MemoryLayout.OffsetDataOffset) = DataOffset;

		Volatile.Write(ref *(uint*)(_memory.Base + MemoryLayout.OffsetMagic), MemoryLayout.Magic);
	}
}
