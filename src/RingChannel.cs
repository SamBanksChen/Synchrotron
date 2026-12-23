// 2026-12-23, 4.0, PurplePhoenixTGT, Deepseek
// 段对象：创建、打开、环收发、批次与持久片/压缩入口，以及对 SharedArena 的门面委托。

using System;
using System.Threading;
using Synchrotron.Internal;

namespace Synchrotron;

/// <summary>
/// 一段命名共享内存的使用者入口：创建、打开、指令收发、按批次租用/归还记录、持久片与压缩。
/// <br/>两侧 API 完全对称：每侧只在自己的片内分配，并以本地空闲洞表（不进入共享内存）管理空间；
/// 对端的片只读映射、按 <see cref="RecordRef"/> 懒加载。
/// <br/>非线程安全：同一实例不应被多线程并发使用。
/// </summary>
public sealed unsafe class RingChannel : IDisposable
{
	private readonly MemoryRegionSet _set;
	private readonly ChannelOptions _options;
	private readonly ChannelRole _role;
	private readonly SharedArena _arena;
	private readonly byte* _writeRingBase;
	private readonly byte* _readRingBase;
	private readonly int _ringBytes;

	private RingChannel(MemoryRegionSet set, ChannelOptions options, ChannelRole role, MemoryRegion main)
	{
		_set = set;
		_options = options;
		_role = role;
		_arena = new SharedArena(set, role, options);
		_ringBytes = options.RingBytes;

		if (role == ChannelRole.Creator)
		{
			_writeRingBase = main.Base + MemoryLayout.MainRing0Offset;
			_readRingBase = main.Base + MemoryLayout.MainRing1Offset(_ringBytes);
			if (options.MainDataBytes > 0)
				_arena.RegisterOwnedRegion(main);
		}
		else
		{
			// 创建方写环 0 读环 1；打开方写环 1 读环 0。
			_writeRingBase = main.Base + MemoryLayout.MainRing1Offset(_ringBytes);
			_readRingBase = main.Base + MemoryLayout.MainRing0Offset;
		}
	}

	/// <summary>本进程在该段中的角色。</summary>
	public ChannelRole Role => _role;

	/// <summary>本机的段参数。</summary>
	public ChannelOptions Options => _options;

	/// <summary>是否仍持有有效映射。</summary>
	public bool Alive => _set.Main.Alive;

	/// <summary>当前已映射的片数（含主片与对端片）。</summary>
	public int MappedRegionCount => _set.Count;

	/// <summary>每个环的缓冲字节数。</summary>
	public int RingBytes => _ringBytes;

	/// <summary>已认领的对端进程 ID，来自主片头页；0 表示尚无对端认领。</summary>
	public uint OpenerPid => Volatile.Read(ref *(uint*)_set.Main.FieldPtr(MemoryLayout.OffsetOpenerPid));

	/// <summary>数据片总字节上限（0 表示不限），来自主片头页，初始化后不变。</summary>
	public ulong MaxTotalBytes => _set.MaxTotalBytes;

	/// <summary>当前已创建的数据片总字节数，来自主片头页。</summary>
	public ulong AllocatedBytes => _set.AllocatedBytes;

	/// <summary>本进程拥有的数据片数（不含主片数据区）。</summary>
	public int OwnedRegionCount => _arena.OwnedDataRegionCount;

	/// <summary>创建并初始化一段命名共享内存（只创建主片：头页 + 两个环 + 可选创建方数据区）。</summary>
	/// <param name="name">共享内存名，进程间全局唯一。</param>
	/// <param name="options">段参数；null 表示使用默认值。</param>
	/// <param name="segment">成功时的实例；失败为 null。</param>
	/// <returns><see cref="SynStatus.Ok"/> 或错误码。</returns>
	public static SynStatus TryCreate(string name, ChannelOptions? options, out RingChannel? segment)
	{
		segment = null;
		if (string.IsNullOrWhiteSpace(name))
			return SynStatus.InvalidArgument;

		ChannelOptions opts = options ?? new ChannelOptions();
		if (!opts.IsValid)
			return SynStatus.InvalidArgument;
		opts = opts.Normalize();

		SynStatus status = MemoryRegionSet.TryCreate(name, opts, out MemoryRegionSet? set);
		if (status != SynStatus.Ok || set is null)
			return status;

		segment = new RingChannel(set, opts, ChannelRole.Creator, set.Main);
		return SynStatus.Ok;
	}

	/// <summary>打开一段已存在的命名共享内存并认领对端位置（完成握手）。</summary>
	/// <param name="name">共享内存名。</param>
	/// <param name="expectedOptions">本地预期参数；非 null 时校验环与数据片参数。</param>
	/// <param name="segment">成功时的实例；失败为 null。</param>
	/// <returns><see cref="SynStatus.Ok"/> 或错误码。</returns>
	public static SynStatus TryOpen(string name, ChannelOptions? expectedOptions, out RingChannel? segment)
	{
		segment = null;
		if (string.IsNullOrWhiteSpace(name))
			return SynStatus.InvalidArgument;

		SynStatus status = MemoryRegionSet.TryOpen(name, expectedOptions, out MemoryRegionSet? set);
		if (status != SynStatus.Ok || set is null)
			return status;

		MemoryRegion main = set.Main;
		int ringBytes = *(int*)main.FieldPtr(MemoryLayout.OffsetRingBytes);

		ChannelOptions actual = new()
		{
			RingBytes = ringBytes,
			RegionBytes = set.DataRegionBytes,
			MainDataBytes = main.RegionBytes - main.DataOffset,
			MaxTotalBytes = set.MaxTotalBytes,
		};

		segment = new RingChannel(set, actual, ChannelRole.Opener, main);
		return SynStatus.Ok;
	}

	/// <summary>解除本地全部映射。</summary>
	public void Dispose() => _set.Dispose();

	// ---------------------------------------------------------------- 环与指令

	/// <summary>本进程写环当前剩余可写字节数。</summary>
	public int WriteFreeBytes => FreeBytes(_writeRingBase);

	/// <summary>本进程写环中尚未被读走的字节数。</summary>
	public int WritePendingBytes => PendingBytes(_writeRingBase);

	/// <summary>本进程读环中尚未被读走的字节数。</summary>
	public int ReadPendingBytes => PendingBytes(_readRingBase);

	/// <summary>单帧载荷上限。</summary>
	public int MaxPayloadBytes => CommandFormat.MaxPayloadBytes(_ringBytes);

	/// <summary>向本进程的写环写入一条变长指令。不阻塞。</summary>
	/// <param name="opcode">操作码，含义由调用方约定；库的跳过标记为保留值。</param>
	/// <param name="payload">载荷字节。</param>
	/// <returns>
	/// <see cref="SynStatus.Ok"/> 已发布；
	/// <see cref="SynStatus.Full"/> 环内剩余空间不足；
	/// <see cref="SynStatus.PayloadTooLarge"/> 载荷超过单帧上限；
	/// <see cref="SynStatus.InvalidArgument"/> opcode 非法；
	/// <see cref="SynStatus.BadState"/> 段已释放。
	/// </returns>
	public SynStatus TryWriteCommand(uint opcode, ReadOnlySpan<byte> payload)
	{
		if (!Alive)
			return SynStatus.BadState;
		if (opcode == CommandFormat.SkipOpcode)
			return SynStatus.InvalidArgument;
		if (payload.Length > CommandFormat.MaxPayloadBytes(_ringBytes))
			return SynStatus.PayloadTooLarge;

		byte* ringBase = _writeRingBase;
		ref ulong writeIndex = ref *(ulong*)(ringBase + MemoryLayout.RingWriteIndexOffset);
		ref ulong readIndex = ref *(ulong*)(ringBase + MemoryLayout.RingReadIndexOffset);

		ulong write = Volatile.Read(ref writeIndex);
		ulong consumed = write - Volatile.Read(ref readIndex);
		int offset = (int)(write % (ulong)_ringBytes);
		int remaining = _ringBytes - offset;

		int frameBytes = CommandFormat.FrameBytes(payload.Length);
		int needed = remaining < frameBytes ? remaining + frameBytes : frameBytes;
		if (consumed + (ulong)needed > (ulong)_ringBytes)
			return SynStatus.Full;

		if (remaining < frameBytes)
		{
			byte* skip = ringBase + MemoryLayout.RingControlBytes + offset;
			*(uint*)skip = (uint)remaining;
			*(uint*)(skip + 4) = CommandFormat.SkipOpcode;
			write += (ulong)remaining;
			offset = 0;
		}

		byte* frame = ringBase + MemoryLayout.RingControlBytes + offset;
		*(uint*)frame = (uint)payload.Length;
		*(uint*)(frame + 4) = opcode;
		payload.CopyTo(new Span<byte>(frame + CommandFormat.FrameHeaderBytes, payload.Length));

		int padding = CommandFormat.AlignFrame(CommandFormat.FrameHeaderBytes + payload.Length)
			- CommandFormat.FrameHeaderBytes - payload.Length;
		if (padding > 0)
			new Span<byte>(frame + CommandFormat.FrameHeaderBytes + payload.Length, padding).Clear();

		Volatile.Write(ref writeIndex, write + (ulong)frameBytes);
		return SynStatus.Ok;
	}

	/// <summary>预览本进程读环的下一条指令，不推进读指针。</summary>
	/// <param name="opcode">下一条指令的操作码。</param>
	/// <param name="payloadLength">下一条指令的载荷字节数。</param>
	/// <returns><see cref="SynStatus.Ok"/> / <see cref="SynStatus.Empty"/> / 其他错误码。</returns>
	public SynStatus TryPeekCommand(out uint opcode, out int payloadLength)
	{
		opcode = 0;
		payloadLength = 0;

		SynStatus located = LocateNextFrame(out byte* frame, out _);
		if (located != SynStatus.Ok)
			return located;

		payloadLength = (int)*(uint*)frame;
		opcode = *(uint*)(frame + 4);
		return SynStatus.Ok;
	}

	/// <summary>读取本进程读环的下一条指令，返回载荷的独立副本，并推进读指针。</summary>
	/// <param name="command">读到的指令。</param>
	/// <returns>同 <see cref="TryPeekCommand"/>。</returns>
	public SynStatus TryReadCommand(out Command command)
	{
		command = default;

		SynStatus located = LocateNextFrame(out byte* frame, out int frameBytes);
		if (located != SynStatus.Ok)
			return located;

		int payloadLength = (int)*(uint*)frame;
		uint opcode = *(uint*)(frame + 4);
		byte[] payload = new ReadOnlySpan<byte>(frame + CommandFormat.FrameHeaderBytes, payloadLength).ToArray();

		AdvanceReadIndex(frameBytes);
		command = new Command(opcode, payload);
		return SynStatus.Ok;
	}

	/// <summary>读取本进程读环的下一条指令到调用方缓冲区，并推进读指针。</summary>
	/// <param name="destination">载荷缓冲区。</param>
	/// <param name="opcode">读到的操作码。</param>
	/// <param name="payloadLength">实际载荷字节数。</param>
	/// <returns>同 <see cref="TryPeekCommand"/>，另含 <see cref="SynStatus.PayloadTooLarge"/>（缓冲区不足，读指针不推进）。</returns>
	public SynStatus TryReadCommand(Span<byte> destination, out uint opcode, out int payloadLength)
	{
		opcode = 0;
		payloadLength = 0;

		SynStatus located = LocateNextFrame(out byte* frame, out int frameBytes);
		if (located != SynStatus.Ok)
			return located;

		int length = (int)*(uint*)frame;
		if (length > destination.Length)
			return SynStatus.PayloadTooLarge;

		opcode = *(uint*)(frame + 4);
		payloadLength = length;
		new ReadOnlySpan<byte>(frame + CommandFormat.FrameHeaderBytes, length).CopyTo(destination);

		AdvanceReadIndex(frameBytes);
		return SynStatus.Ok;
	}

	// ---------------------------------------------------------------- 记录

	/// <summary>开始一个批次：批次内租用的记录，在收到对端回执后一次整批回收。</summary>
	/// <param name="batch">成功时的批次句柄。</param>
	/// <returns><see cref="SynStatus.Ok"/> 或错误码。</returns>
	public SynStatus TryBeginBatch(out RecordBatch batch) => _arena.TryBeginBatch(out batch);

	/// <summary>
	/// 在指定批次内租用一块连续内存（只从临时片中分配），返回引用与可写视图。
	/// <br/>该记录会在 <see cref="TryReleaseBatch"/> 时随整批一起回收。
	/// </summary>
	/// <param name="batch">批次句柄。</param>
	/// <param name="payloadBytes">载荷字节数。</param>
	/// <param name="record">成功时的记录引用，随指令发给对端。</param>
	/// <param name="view">成功时的可写视图。</param>
	/// <returns>同 <see cref="TryRent(int, out RecordRef, out RecordView)"/>。</returns>
	public SynStatus TryRent(in RecordBatch batch, int payloadBytes, out RecordRef record, out RecordView view) =>
		_arena.TryRent(batch, hasBatch: true, payloadBytes, out record, out view);

	/// <summary>
	/// 收到对端回执后调用：整批强制回收本批次内的记录，旧引用随即失效。
	/// <br/>重复调用同一批次返回 <see cref="SynStatus.Ok"/>（幂等）；批次内新建的片只记录不销毁。
	/// </summary>
	/// <param name="batch">批次句柄。</param>
	/// <returns><see cref="SynStatus.Ok"/> / <see cref="SynStatus.BadState"/>（句柄无效或段已释放）。</returns>
	public SynStatus TryReleaseBatch(in RecordBatch batch) => _arena.TryReleaseBatch(batch);

	/// <summary>
	/// 从本进程拥有的片内租一块载荷为 <paramref name="payloadBytes"/> 字节的连续内存，返回引用与可写视图。
	/// <br/>不参与批次回收；空间不足且开启 <c>AutoGrow</c> 时自动加临时片。
	/// </summary>
	/// <param name="payloadBytes">载荷字节数。</param>
	/// <param name="record">成功时的记录引用。</param>
	/// <param name="view">成功时的可写视图。</param>
	/// <returns>
	/// <see cref="SynStatus.Ok"/> 已租用；
	/// <see cref="SynStatus.InvalidArgument"/> 长度非正；
	/// <see cref="SynStatus.PayloadTooLarge"/> 超过单块容量；
	/// <see cref="SynStatus.Full"/> 自动加片会超过 <c>maxTotalBytes</c>；
	/// <see cref="SynStatus.NoPage"/> 无可用洞且未开启自动加片，或加片失败；
	/// <see cref="SynStatus.BadState"/> 段已释放。
	/// </returns>
	public SynStatus TryRent(int payloadBytes, out RecordRef record, out RecordView view) =>
		_arena.TryRent(default, hasBatch: false, payloadBytes, out record, out view);

	/// <summary>读取一条记录：按引用懒映射所在片，校验块头后返回连续只读视图。</summary>
	/// <param name="record">记录引用。</param>
	/// <param name="view">成功时的只读视图。</param>
	/// <returns>
	/// <see cref="SynStatus.Ok"/> 有效；
	/// <see cref="SynStatus.NoRegion"/> 引用的片尚未映射或尚未就绪；
	/// <see cref="SynStatus.InvalidArgument"/> 引用参数非法；
	/// <see cref="SynStatus.BadState"/> 块头校验失败（已释放、已复用、长度不符或段已释放）。
	/// </returns>
	public SynStatus TryGetRecord(in RecordRef record, out RecordView view) =>
		_arena.TryGetRecord(record, out view);

	/// <summary>归还本进程片内的一块记录（仅 owner 可调用）。</summary>
	/// <param name="record">记录引用。</param>
	/// <returns>
	/// <see cref="SynStatus.Ok"/> 已归还；
	/// <see cref="SynStatus.InvalidArgument"/> 非本进程拥有的片或引用参数非法；
	/// <see cref="SynStatus.BadState"/> 块头校验失败（重复归还、已释放、已复用、长度不符）或段已释放。
	/// </returns>
	public SynStatus TryReleaseRecord(in RecordRef record) => _arena.TryReleaseRecord(record);

	/// <summary>手动申请一片持久片：不参与自动加片、批次自动回收与压缩。</summary>
	/// <returns>
	/// <see cref="SynStatus.Ok"/> 已添加；
	/// <see cref="SynStatus.Full"/> 加片会超过 <c>maxTotalBytes</c>；
	/// <see cref="SynStatus.BadState"/> 段已释放或新建命名对象失败。
	/// </returns>
	public SynStatus TryAddPersistentRegion() => _arena.TryAddPersistentRegion();

	/// <summary>手动压缩：销毁本侧完全空闲的临时数据片（主片与持久片不参与）。</summary>
	/// <returns><see cref="SynStatus.Ok"/> 或 <see cref="SynStatus.BadState"/>（段已释放）。</returns>
	public SynStatus TryCompact() => _arena.TryCompact();

	// ---------------------------------------------------------------- 内部

	private int FreeBytes(byte* ringBase)
	{
		ulong used = Volatile.Read(ref *(ulong*)(ringBase + MemoryLayout.RingWriteIndexOffset))
			- Volatile.Read(ref *(ulong*)(ringBase + MemoryLayout.RingReadIndexOffset));
		long free = _ringBytes - (long)used;
		return free > 0 ? (int)free : 0;
	}

	private int PendingBytes(byte* ringBase)
	{
		ulong used = Volatile.Read(ref *(ulong*)(ringBase + MemoryLayout.RingWriteIndexOffset))
			- Volatile.Read(ref *(ulong*)(ringBase + MemoryLayout.RingReadIndexOffset));
		return used > 0 && used <= (ulong)_ringBytes ? (int)used : 0;
	}

	private SynStatus LocateNextFrame(out byte* frame, out int frameBytes)
	{
		frame = null;
		frameBytes = 0;

		if (!Alive)
			return SynStatus.BadState;

		byte* ringBase = _readRingBase;
		byte* buffer = ringBase + MemoryLayout.RingControlBytes;

		ulong read = Volatile.Read(ref *(ulong*)(ringBase + MemoryLayout.RingReadIndexOffset));
		ulong write = Volatile.Read(ref *(ulong*)(ringBase + MemoryLayout.RingWriteIndexOffset));
		int consumed = 0;

		while (read < write)
		{
			int offset = (int)(read % (ulong)_ringBytes);
			byte* candidate = buffer + offset;
			uint length = *(uint*)candidate;
			uint opcode = *(uint*)(candidate + 4);

			if (opcode == CommandFormat.SkipOpcode)
			{
				if (length < CommandFormat.SkipMarkerBytes
					|| (long)read + length > (long)write)
					return SynStatus.BadState;

				read += length;
				consumed += (int)length;
				continue;
			}

			if (length > CommandFormat.MaxPayloadBytes(_ringBytes))
				return SynStatus.BadState;

			frame = candidate;
			frameBytes = consumed + CommandFormat.FrameBytes((int)length);
			return SynStatus.Ok;
		}

		return SynStatus.Empty;
	}

	private void AdvanceReadIndex(int frameBytes)
	{
		ref ulong readIndex = ref *(ulong*)(_readRingBase + MemoryLayout.RingReadIndexOffset);
		Volatile.Write(ref readIndex, Volatile.Read(ref readIndex) + (ulong)frameBytes);
	}
}
