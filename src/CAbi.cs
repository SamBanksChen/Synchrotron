// 2026-12-23, 5.0, PurplePhoenixTGT, Deepseek
// C ABI 导出层：仅在 SYNCHROTRON_CABI 形态下编译，把公开托管 API 映射为纯 C 基础类型。

#if SYNCHROTRON_CABI

using System;
using System.Runtime.InteropServices;

namespace Synchrotron;

[StructLayout(LayoutKind.Sequential)]
internal struct CAbiOptions
{
	public int RingBytes;
	public int RegionBytes;
	public int MainDataBytes;
	public int AutoGrow;
	public ulong MaxTotalBytes;
}

[StructLayout(LayoutKind.Sequential)]
internal struct CAbiInfo
{
	public uint StructSize;
	public uint AbiVersion;
	public uint OptionsSize;
	public uint RecordRefSize;
	public uint RecordViewSize;
	public uint PointerSize;
	public uint Endianness;
	public uint Reserved;
}

/// <summary>C ABI 导出函数。参数只用整数、指针与长度；句柄为不透明指针。</summary>
internal static unsafe class CAbi
{
	private const uint AbiVersion = 1;
	private const uint EndianLittle = 1;
	// ---------------------------------------------------------------- 助手

	private static bool TryGet(IntPtr handle, out RingChannel? channel)
	{
		channel = null;
		if (handle == IntPtr.Zero)
			return false;

		try
		{
			channel = GCHandle.FromIntPtr(handle).Target as RingChannel;
		}
		catch (Exception)
		{
			channel = null;
		}

		return channel is not null;
	}

	private static ChannelOptions ToOptions(CAbiOptions* options) => new()
	{
		RingBytes = options->RingBytes,
		RegionBytes = options->RegionBytes,
		MainDataBytes = options->MainDataBytes,
		MaxTotalBytes = options->MaxTotalBytes,
		AutoGrow = options->AutoGrow != 0,
	};

	private static CAbiOptions ToAbi(in ChannelOptions options) => new()
	{
		RingBytes = options.RingBytes,
		RegionBytes = options.RegionBytes,
		MainDataBytes = options.MainDataBytes,
		AutoGrow = options.AutoGrow ? 1 : 0,
		MaxTotalBytes = options.MaxTotalBytes,
	};

	// ---------------------------------------------------------------- 生命周期

	[UnmanagedCallersOnly(EntryPoint = "syn_create")]
	public static int Create(byte* name, CAbiOptions* options, IntPtr* outHandle)
	{
		if (outHandle == null)
			return (int)SynStatus.InvalidArgument;
		*outHandle = IntPtr.Zero;

		try
		{
			string? text = Marshal.PtrToStringUTF8((nint)name);
			if (string.IsNullOrWhiteSpace(text))
				return (int)SynStatus.InvalidArgument;

			ChannelOptions? opts = options == null ? null : ToOptions(options);
			SynStatus status = RingChannel.TryCreate(text, opts, out RingChannel? channel);
			if (status != SynStatus.Ok || channel is null)
				return (int)status;

			*outHandle = GCHandle.ToIntPtr(GCHandle.Alloc(channel));
			return (int)SynStatus.Ok;
		}
		catch (Exception)
		{
			return (int)SynStatus.BadState;
		}
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_open")]
	public static int Open(byte* name, CAbiOptions* expectedOptions, IntPtr* outHandle)
	{
		if (outHandle == null)
			return (int)SynStatus.InvalidArgument;
		*outHandle = IntPtr.Zero;

		try
		{
			string? text = Marshal.PtrToStringUTF8((nint)name);
			if (string.IsNullOrWhiteSpace(text))
				return (int)SynStatus.InvalidArgument;

			ChannelOptions? expected = expectedOptions == null ? null : ToOptions(expectedOptions);
			SynStatus status = RingChannel.TryOpen(text, expected, out RingChannel? channel);
			if (status != SynStatus.Ok || channel is null)
				return (int)status;

			*outHandle = GCHandle.ToIntPtr(GCHandle.Alloc(channel));
			return (int)SynStatus.Ok;
		}
		catch (Exception)
		{
			return (int)SynStatus.BadState;
		}
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_destroy")]
	public static void Destroy(IntPtr handle)
	{
		if (handle == IntPtr.Zero)
			return;

		try
		{
			GCHandle gc = GCHandle.FromIntPtr(handle);
			if (gc.Target is RingChannel channel)
				channel.Dispose();
			gc.Free();
		}
		catch (Exception)
		{
			// 销毁过程中的异常不得穿透到 C。
		}
	}

	// ---------------------------------------------------------------- ABI 自检

	[UnmanagedCallersOnly(EntryPoint = "syn_get_abi_info")]
	public static int GetAbiInfo(CAbiInfo* outInfo)
	{
		if (outInfo == null)
			return (int)SynStatus.InvalidArgument;

		*outInfo = new CAbiInfo
		{
			StructSize = (uint)sizeof(CAbiInfo),
			AbiVersion = AbiVersion,
			OptionsSize = (uint)sizeof(CAbiOptions),
			RecordRefSize = (uint)sizeof(RecordRef),
			RecordViewSize = (uint)sizeof(RecordView),
			PointerSize = (uint)sizeof(void*),
			Endianness = EndianLittle,
			Reserved = 0,
		};
		return (int)SynStatus.Ok;
	}

	// ---------------------------------------------------------------- 选项

	[UnmanagedCallersOnly(EntryPoint = "syn_default_options")]
	public static int DefaultOptions(CAbiOptions* outOptions)
	{
		if (outOptions == null)
			return (int)SynStatus.InvalidArgument;

		*outOptions = ToAbi(new ChannelOptions());
		return (int)SynStatus.Ok;
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_options_is_valid")]
	public static int OptionsIsValid(CAbiOptions* options)
	{
		if (options == null)
			return 0;
		return ToOptions(options).IsValid ? 1 : 0;
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_normalize_options")]
	public static int NormalizeOptions(CAbiOptions* input, CAbiOptions* output)
	{
		if (input == null || output == null)
			return (int)SynStatus.InvalidArgument;

		*output = ToAbi(ToOptions(input).Normalize());
		return (int)SynStatus.Ok;
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_record_ref_is_empty")]
	public static int RecordRefIsEmpty(RecordRef* record)
	{
		if (record == null)
			return 1;
		return record->IsEmpty ? 1 : 0;
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_batch_is_empty")]
	public static int BatchIsEmpty(uint batchId) => batchId == 0 ? 1 : 0;

	// ---------------------------------------------------------------- 属性

	[UnmanagedCallersOnly(EntryPoint = "syn_get_role")]
	public static int GetRole(IntPtr handle, int* outRole)
	{
		if (outRole == null || !TryGet(handle, out RingChannel? channel))
			return (int)SynStatus.InvalidArgument;

		*outRole = (int)channel!.Role;
		return (int)SynStatus.Ok;
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_get_options")]
	public static int GetOptions(IntPtr handle, CAbiOptions* outOptions)
	{
		if (outOptions == null || !TryGet(handle, out RingChannel? channel))
			return (int)SynStatus.InvalidArgument;

		*outOptions = ToAbi(channel!.Options);
		return (int)SynStatus.Ok;
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_get_alive")]
	public static int GetAlive(IntPtr handle, int* outAlive)
	{
		if (outAlive == null || !TryGet(handle, out RingChannel? channel))
			return (int)SynStatus.InvalidArgument;

		*outAlive = channel!.Alive ? 1 : 0;
		return (int)SynStatus.Ok;
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_get_mapped_region_count")]
	public static int GetMappedRegionCount(IntPtr handle, int* outCount)
	{
		if (outCount == null || !TryGet(handle, out RingChannel? channel))
			return (int)SynStatus.InvalidArgument;

		*outCount = channel!.MappedRegionCount;
		return (int)SynStatus.Ok;
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_get_ring_bytes")]
	public static int GetRingBytes(IntPtr handle, int* outRingBytes)
	{
		if (outRingBytes == null || !TryGet(handle, out RingChannel? channel))
			return (int)SynStatus.InvalidArgument;

		*outRingBytes = channel!.RingBytes;
		return (int)SynStatus.Ok;
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_get_opener_pid")]
	public static int GetOpenerPid(IntPtr handle, uint* outPid)
	{
		if (outPid == null || !TryGet(handle, out RingChannel? channel))
			return (int)SynStatus.InvalidArgument;

		*outPid = channel!.OpenerPid;
		return (int)SynStatus.Ok;
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_get_max_total_bytes")]
	public static int GetMaxTotalBytes(IntPtr handle, ulong* outBytes)
	{
		if (outBytes == null || !TryGet(handle, out RingChannel? channel))
			return (int)SynStatus.InvalidArgument;

		*outBytes = channel!.MaxTotalBytes;
		return (int)SynStatus.Ok;
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_get_allocated_bytes")]
	public static int GetAllocatedBytes(IntPtr handle, ulong* outBytes)
	{
		if (outBytes == null || !TryGet(handle, out RingChannel? channel))
			return (int)SynStatus.InvalidArgument;

		*outBytes = channel!.AllocatedBytes;
		return (int)SynStatus.Ok;
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_get_owned_region_count")]
	public static int GetOwnedRegionCount(IntPtr handle, int* outCount)
	{
		if (outCount == null || !TryGet(handle, out RingChannel? channel))
			return (int)SynStatus.InvalidArgument;

		*outCount = channel!.OwnedRegionCount;
		return (int)SynStatus.Ok;
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_get_write_free_bytes")]
	public static int GetWriteFreeBytes(IntPtr handle, int* outBytes)
	{
		if (outBytes == null || !TryGet(handle, out RingChannel? channel))
			return (int)SynStatus.InvalidArgument;

		*outBytes = channel!.WriteFreeBytes;
		return (int)SynStatus.Ok;
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_get_write_pending_bytes")]
	public static int GetWritePendingBytes(IntPtr handle, int* outBytes)
	{
		if (outBytes == null || !TryGet(handle, out RingChannel? channel))
			return (int)SynStatus.InvalidArgument;

		*outBytes = channel!.WritePendingBytes;
		return (int)SynStatus.Ok;
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_get_read_pending_bytes")]
	public static int GetReadPendingBytes(IntPtr handle, int* outBytes)
	{
		if (outBytes == null || !TryGet(handle, out RingChannel? channel))
			return (int)SynStatus.InvalidArgument;

		*outBytes = channel!.ReadPendingBytes;
		return (int)SynStatus.Ok;
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_get_max_payload_bytes")]
	public static int GetMaxPayloadBytes(IntPtr handle, int* outBytes)
	{
		if (outBytes == null || !TryGet(handle, out RingChannel? channel))
			return (int)SynStatus.InvalidArgument;

		*outBytes = channel!.MaxPayloadBytes;
		return (int)SynStatus.Ok;
	}

	// ---------------------------------------------------------------- 指令环

	[UnmanagedCallersOnly(EntryPoint = "syn_write_command")]
	public static int WriteCommand(IntPtr handle, uint opcode, byte* payload, int payloadLength)
	{
		if (!TryGet(handle, out RingChannel? channel))
			return (int)SynStatus.InvalidArgument;
		if (payloadLength < 0 || (payloadLength > 0 && payload == null))
			return (int)SynStatus.InvalidArgument;

		ReadOnlySpan<byte> data = payloadLength == 0
			? ReadOnlySpan<byte>.Empty
			: new ReadOnlySpan<byte>(payload, payloadLength);
		return (int)channel!.TryWriteCommand(opcode, data);
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_peek_command")]
	public static int PeekCommand(IntPtr handle, uint* outOpcode, int* outPayloadLength)
	{
		if (outOpcode == null || outPayloadLength == null || !TryGet(handle, out RingChannel? channel))
			return (int)SynStatus.InvalidArgument;

		SynStatus status = channel!.TryPeekCommand(out uint opcode, out int payloadLength);
		*outOpcode = opcode;
		*outPayloadLength = payloadLength;
		return (int)status;
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_read_command")]
	public static int ReadCommand(
		IntPtr handle,
		byte* destination,
		int destinationLength,
		uint* outOpcode,
		int* outPayloadLength)
	{
		if (outOpcode == null || outPayloadLength == null || !TryGet(handle, out RingChannel? channel))
			return (int)SynStatus.InvalidArgument;
		if (destinationLength < 0 || (destinationLength > 0 && destination == null))
			return (int)SynStatus.InvalidArgument;

		Span<byte> buffer = destinationLength == 0
			? Span<byte>.Empty
			: new Span<byte>(destination, destinationLength);
		SynStatus status = channel!.TryReadCommand(buffer, out uint opcode, out int payloadLength);
		*outOpcode = opcode;
		*outPayloadLength = payloadLength;
		return (int)status;
	}

	// ---------------------------------------------------------------- 批次与记录

	[UnmanagedCallersOnly(EntryPoint = "syn_begin_batch")]
	public static int BeginBatch(IntPtr handle, uint* outBatchId)
	{
		if (outBatchId == null || !TryGet(handle, out RingChannel? channel))
			return (int)SynStatus.InvalidArgument;

		SynStatus status = channel!.TryBeginBatch(out RecordBatch batch);
		*outBatchId = status == SynStatus.Ok ? batch.Id : 0;
		return (int)status;
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_rent_batch")]
	public static int RentBatch(
		IntPtr handle,
		uint batchId,
		int payloadBytes,
		RecordRef* outRecord,
		RecordView* outView)
	{
		if (outRecord == null || outView == null || !TryGet(handle, out RingChannel? channel))
			return (int)SynStatus.InvalidArgument;

		SynStatus status = channel!.TryRent(new RecordBatch(batchId), payloadBytes, out RecordRef record, out RecordView view);
		if (status != SynStatus.Ok)
			return (int)status;

		*outRecord = record;
		*outView = view;
		return (int)SynStatus.Ok;
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_release_batch")]
	public static int ReleaseBatch(IntPtr handle, uint batchId)
	{
		if (!TryGet(handle, out RingChannel? channel))
			return (int)SynStatus.InvalidArgument;

		return (int)channel!.TryReleaseBatch(new RecordBatch(batchId));
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_rent")]
	public static int Rent(
		IntPtr handle,
		int payloadBytes,
		RecordRef* outRecord,
		RecordView* outView)
	{
		if (outRecord == null || outView == null || !TryGet(handle, out RingChannel? channel))
			return (int)SynStatus.InvalidArgument;

		SynStatus status = channel!.TryRent(payloadBytes, out RecordRef record, out RecordView view);
		if (status != SynStatus.Ok)
			return (int)status;

		*outRecord = record;
		*outView = view;
		return (int)SynStatus.Ok;
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_get_record")]
	public static int GetRecord(IntPtr handle, RecordRef* record, RecordView* outView)
	{
		if (record == null || outView == null || !TryGet(handle, out RingChannel? channel))
			return (int)SynStatus.InvalidArgument;

		SynStatus status = channel!.TryGetRecord(*record, out RecordView view);
		if (status != SynStatus.Ok)
			return (int)status;

		*outView = view;
		return (int)SynStatus.Ok;
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_get_record_copy")]
	public static int GetRecordCopy(
		IntPtr handle,
		RecordRef* record,
		byte* destination,
		int destinationLength,
		int* outLength)
	{
		if (record == null || outLength == null || !TryGet(handle, out RingChannel? channel))
			return (int)SynStatus.InvalidArgument;
		if (destinationLength < 0 || (destinationLength > 0 && destination == null))
			return (int)SynStatus.InvalidArgument;

		SynStatus status = channel!.TryGetRecord(*record, out RecordView view);
		if (status != SynStatus.Ok)
			return (int)status;

		*outLength = view.Length;
		if (view.Length > destinationLength)
			return (int)SynStatus.PayloadTooLarge;

		if (view.Length > 0)
			view.AsSpan().CopyTo(new Span<byte>(destination, destinationLength));
		return (int)SynStatus.Ok;
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_release_record")]
	public static int ReleaseRecord(IntPtr handle, RecordRef* record)
	{
		if (record == null || !TryGet(handle, out RingChannel? channel))
			return (int)SynStatus.InvalidArgument;

		return (int)channel!.TryReleaseRecord(*record);
	}

	// ---------------------------------------------------------------- 持久片与压缩

	[UnmanagedCallersOnly(EntryPoint = "syn_add_persistent_region")]
	public static int AddPersistentRegion(IntPtr handle)
	{
		if (!TryGet(handle, out RingChannel? channel))
			return (int)SynStatus.InvalidArgument;

		return (int)channel!.TryAddPersistentRegion();
	}

	[UnmanagedCallersOnly(EntryPoint = "syn_compact")]
	public static int Compact(IntPtr handle)
	{
		if (!TryGet(handle, out RingChannel? channel))
			return (int)SynStatus.InvalidArgument;

		return (int)channel!.TryCompact();
	}
}

#endif
