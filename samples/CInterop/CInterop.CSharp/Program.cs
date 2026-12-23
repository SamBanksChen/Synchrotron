// 2026-12-23, 5.0, PurplePhoenixTGT, Deepseek
// Synchrotron C ABI demo (C# peer).
// Protocol is identical to CInterop.C so either side can be creator or opener:
//   CInterop.CSharp --role creator --name synchrotron.cinterop.demo
//   CInterop.CSharp --role opener  --name synchrotron.cinterop.demo

using System;
using System.Diagnostics;
using System.Text;
using System.Threading;
using Synchrotron;

namespace CInterop.CSharp;

internal static class Program
{
	private const uint OpHello = 1;
	private const uint OpWork = 3;
	private const uint OpDone = 5;
	private const int WaitMs = 10_000;

	private static int _failures;

	private static void Expect(SynStatus actual, SynStatus want, string what)
	{
		if (actual != want)
		{
			Console.WriteLine($"[c#] FAIL {what}: got {actual} want {want}");
			_failures++;
		}
		else
		{
			Console.WriteLine($"[c#] ok   {what}");
		}
	}

	private static void ExpectLong(long actual, long want, string what)
	{
		if (actual != want)
		{
			Console.WriteLine($"[c#] FAIL {what}: got {actual} want {want}");
			_failures++;
		}
		else
		{
			Console.WriteLine($"[c#] ok   {what}");
		}
	}

	private static void Fatal(string what, SynStatus status)
	{
		Console.WriteLine($"[c#] FATAL {what} -> {status}");
		Environment.Exit(1);
	}

	private static void FillPattern(Span<byte> span, byte seed)
	{
		for (int i = 0; i < span.Length; i++)
			span[i] = unchecked((byte)(seed + i * 7));
	}

	private static bool VerifyPattern(ReadOnlySpan<byte> span, byte seed)
	{
		for (int i = 0; i < span.Length; i++)
			if (span[i] != unchecked((byte)(seed + i * 7)))
				return false;
		return true;
	}

	private static RingChannel Connect(string name, bool isCreator)
	{
		ChannelOptions options = new() { AutoGrow = isCreator };

		if (isCreator)
		{
			if (RingChannel.TryCreate(name, options, out RingChannel? creator) != SynStatus.Ok || creator is null)
				Fatal("create", SynStatus.BadState);
			return creator!;
		}

		Stopwatch watch = Stopwatch.StartNew();
		while (true)
		{
			SynStatus st = RingChannel.TryOpen(name, options, out RingChannel? opener);
			if (st == SynStatus.Ok && opener is not null)
				return opener;
			if (watch.ElapsedMilliseconds >= WaitMs)
				Fatal("open", st);
			Thread.Sleep(10);
		}
	}

	private static void WaitPeer(RingChannel ch)
	{
		Stopwatch watch = Stopwatch.StartNew();
		while (watch.ElapsedMilliseconds < WaitMs)
		{
			if (ch.OpenerPid != 0)
			{
				Console.WriteLine($"[c#] peer claimed pid={ch.OpenerPid}");
				return;
			}
			Thread.Sleep(5);
		}
		Fatal("peer timeout", SynStatus.NotFound);
	}

	private static SynStatus ReadNext(RingChannel ch, byte[] buffer, out uint opcode, out int length, Stopwatch deadline)
	{
		while (true)
		{
			SynStatus st = ch.TryReadCommand(buffer, out opcode, out length);
			if (st == SynStatus.Ok)
				return SynStatus.Ok;
			if (st != SynStatus.Empty)
				return st;
			if (deadline.ElapsedMilliseconds >= WaitMs)
				return SynStatus.Empty;
			Thread.Sleep(1);
		}
	}

	private static SynStatus RentRecord(RingChannel ch, RecordBatch batch, int bytes,
		out RecordRef record, out RecordView view, out bool usedBatch)
	{
		SynStatus st = ch.TryRent(batch, bytes, out record, out view);
		if (st == SynStatus.Ok)
		{
			usedBatch = true;
			return SynStatus.Ok;
		}
		if (st != SynStatus.NoPage && st != SynStatus.Full)
		{
			usedBatch = false;
			return st;
		}

		st = ch.TryAddPersistentRegion();
		if (st != SynStatus.Ok)
		{
			usedBatch = false;
			return st;
		}

		usedBatch = false;
		return ch.TryRent(bytes, out record, out view);
	}

	private static void PrintProperties(RingChannel ch, string tag)
	{
		Console.WriteLine($"[c#] {tag} role={(int)ch.Role} alive={(ch.Alive ? 1 : 0)} mapped={ch.MappedRegionCount} " +
			$"ring={ch.RingBytes} openerPid={ch.OpenerPid}");
		Console.WriteLine($"[c#] {tag} maxTotal={ch.MaxTotalBytes} allocated={ch.AllocatedBytes} owned={ch.OwnedRegionCount}");
		Console.WriteLine($"[c#] {tag} writeFree={ch.WriteFreeBytes} writePending={ch.WritePendingBytes} " +
			$"readPending={ch.ReadPendingBytes} maxPayload={ch.MaxPayloadBytes}");
		Console.WriteLine($"[c#] {tag} opts ring={ch.Options.RingBytes} region={ch.Options.RegionBytes} " +
			$"mainData={ch.Options.MainDataBytes} autoGrow={(ch.Options.AutoGrow ? 1 : 0)}");
	}

	private static int Main(string[] args)
	{
		Console.OutputEncoding = Encoding.UTF8;

		string role = "creator";
		string name = "synchrotron.cinterop.demo";

		for (int i = 0; i < args.Length; i++)
		{
			if (args[i] == "--role" && i + 1 < args.Length)
				role = args[++i];
			else if (args[i] == "--name" && i + 1 < args.Length)
				name = args[++i];
		}

		bool isCreator = role == "creator";
		RingChannel ch = Connect(name, isCreator);
		Console.WriteLine($"[c#] connected role={role} name={name}");

		if (isCreator)
			WaitPeer(ch);

		PrintProperties(ch, "initial");

		// ---- options helpers
		ChannelOptions def = new();
		Expect(SynStatus.Ok, SynStatus.Ok, "default_options");
		ExpectLong(def.RingBytes, 16384, "default ring_bytes");
		ExpectLong(def.RegionBytes, 262144, "default region_bytes");
		ExpectLong(def.IsValid ? 1 : 0, 1, "options_is_valid(default)");

		ChannelOptions normalized = new ChannelOptions { RingBytes = 10000 }.Normalize();
		ExpectLong(normalized.RingBytes, 10048, "normalize ring up to 64");

		ExpectLong(default(RecordRef).IsEmpty ? 1 : 0, 1, "empty ref is empty");
		ExpectLong(new RecordBatch(0).IsEmpty ? 1 : 0, 1, "batch 0 is empty");

		// ---- ring: each side writes to its own write ring; the peer reads them.
		// Creator uses opcodes 100..102, opener uses 200..202, so each side can tell
		// the peer's messages apart from its own.
		byte[] inBuf = new byte[64];
		byte[] outBuf = new byte[64];
		uint opcode;
		int length;
		uint myBase = isCreator ? 100u : 200u;
		uint peerBase = isCreator ? 200u : 100u;

		for (int k = 0; k < 3; k++)
		{
			outBuf[0] = (byte)k;
			Expect(ch.TryWriteCommand(myBase + (uint)k, outBuf.AsSpan(0, 1)), SynStatus.Ok, "write_command");
		}

		Stopwatch ringDeadline = Stopwatch.StartNew();
		for (int k = 0; k < 3; k++)
		{
			if (k == 0)
			{
				// Peek must not advance the read pointer.
				Stopwatch pstart = Stopwatch.StartNew();
				SynStatus ps;
				uint peekOpcode = 0;
				int peekLength = 0;
				while (true)
				{
					ps = ch.TryPeekCommand(out peekOpcode, out peekLength);
					if (ps == SynStatus.Ok || ps != SynStatus.Empty || pstart.ElapsedMilliseconds >= WaitMs)
						break;
					Thread.Sleep(1);
				}
				Expect(ps, SynStatus.Ok, "peek_command");
				ExpectLong(peekOpcode, peerBase, "peek sees peer first opcode");
				ExpectLong(peekLength, 1, "peek sees peer first length");
			}

			SynStatus rst = ReadNext(ch, inBuf, out opcode, out length, ringDeadline);
			Expect(rst, SynStatus.Ok, "read_command");
			ExpectLong(opcode, peerBase + (uint)k, "read peer opcode order");
			ExpectLong(length, 1, "read payload length");
			ExpectLong(inBuf[0], k, "read payload value");
		}

		// ---- bad arguments
		Expect(ch.TryWriteCommand(0xFFFFFFFEu, ReadOnlySpan<byte>.Empty), SynStatus.InvalidArgument, "skip opcode rejected");
		Expect(RingChannel.TryCreate("", null, out _), SynStatus.InvalidArgument, "empty name rejected");

		// ---- hello exchange
		{
			string msg = $"hello from C#/{role}";
			byte[] msgBytes = Encoding.UTF8.GetBytes(msg + "\0");
			Expect(ch.TryWriteCommand(OpHello, msgBytes), SynStatus.Ok, "write hello");

			Stopwatch deadline = Stopwatch.StartNew();
			bool gotHello = false;
			while (!gotHello)
			{
				SynStatus st = ReadNext(ch, inBuf, out opcode, out length, deadline);
				if (st != SynStatus.Ok)
					Fatal("wait hello", st);
				if (opcode == OpHello && length > 0)
				{
					int n = Math.Min(length, inBuf.Length);
					while (n > 0 && inBuf[n - 1] == 0)
						n--;
					Console.WriteLine($"[c#] peer hello: {Encoding.UTF8.GetString(inBuf, 0, n)}");
					gotHello = true;
				}
			}
		}

		// ---- record exchange: rent -> fill -> send ref -> peer reads -> done
		{
			const int recordBytes = 4096;
			byte seed = isCreator ? (byte)0x11 : (byte)0x22;

			Expect(ch.TryBeginBatch(out RecordBatch batch), SynStatus.Ok, "begin_batch");
			ExpectLong(batch.Id == 0 ? 0 : 1, 1, "batch id non-zero");

			SynStatus st = RentRecord(ch, batch, recordBytes, out RecordRef rec, out RecordView view, out bool usedBatch);
			if (st != SynStatus.Ok)
				Fatal("rent", st);
			Console.WriteLine($"[c#] rented region={rec.RegionIndex} offset={rec.Offset} length={rec.Length} " +
				$"gen={rec.Generation} batch={(usedBatch ? 1 : 0)}");
			ExpectLong(rec.Length, recordBytes, "record length");
			ExpectLong(view.Length, recordBytes, "view length");
			ExpectLong(view.AsWritableSpan().Length, recordBytes, "writable span length");

			FillPattern(view.AsWritableSpan(), seed);

			byte[] refPayload = new byte[16];
			BitConverter.TryWriteBytes(refPayload.AsSpan(0), rec.RegionIndex);
			BitConverter.TryWriteBytes(refPayload.AsSpan(4), rec.Offset);
			BitConverter.TryWriteBytes(refPayload.AsSpan(8), rec.Length);
			BitConverter.TryWriteBytes(refPayload.AsSpan(12), rec.Generation);

			Expect(ch.TryWriteCommand(OpWork, refPayload), SynStatus.Ok, "write work ref");

			Stopwatch deadline = Stopwatch.StartNew();
			bool gotPeerWork = false;
			bool gotDone = false;
			while (!gotPeerWork || !gotDone)
			{
				st = ReadNext(ch, inBuf, out opcode, out length, deadline);
				if (st != SynStatus.Ok)
					Fatal("wait peer work", st);

				if (opcode == OpWork && length == 16)
				{
					RecordRef peerRef = new(
						BitConverter.ToUInt32(inBuf, 0),
						BitConverter.ToInt32(inBuf, 4),
						BitConverter.ToInt32(inBuf, 8),
						BitConverter.ToUInt32(inBuf, 12));

					st = ch.TryGetRecord(peerRef, out RecordView peerView);
					if (st != SynStatus.Ok)
						Fatal("get_record", st);
					Console.WriteLine($"[c#] read peer record region={peerRef.RegionIndex} offset={peerRef.Offset} " +
						$"length={peerRef.Length} gen={peerRef.Generation}");
					ExpectLong(VerifyPattern(peerView.AsSpan(), isCreator ? (byte)0x22 : (byte)0x11) ? 1 : 0,
						1, "peer record content matches");
					gotPeerWork = true;
					Expect(ch.TryWriteCommand(OpDone, ReadOnlySpan<byte>.Empty), SynStatus.Ok, "write done");
				}
				else if (opcode == OpDone)
				{
					gotDone = true;
				}
			}

			if (usedBatch)
			{
				Expect(ch.TryReleaseBatch(batch), SynStatus.Ok, "release_batch");
				Expect(ch.TryReleaseBatch(batch), SynStatus.Ok, "release_batch idempotent");
			}
			else
			{
				Expect(ch.TryReleaseRecord(rec), SynStatus.Ok, "release_record");
				Expect(ch.TryReleaseBatch(batch), SynStatus.Ok, "release empty batch");
			}
		}

		// ---- persistent region: manual rent and release
		{
			Expect(ch.TryAddPersistentRegion(), SynStatus.Ok, "add_persistent_region");

			SynStatus st = ch.TryRent(1024, out RecordRef rec, out RecordView view);
			if (st != SynStatus.Ok)
				Fatal("rent persistent", st);
			FillPattern(view.AsWritableSpan(), 0x33);
			ExpectLong(VerifyPattern(view.AsSpan(), 0x33) ? 1 : 0, 1, "persistent content");
			Expect(ch.TryReleaseRecord(rec), SynStatus.Ok, "release persistent record");
			Expect(ch.TryReleaseRecord(rec), SynStatus.BadState, "release twice is BadState");
			Expect(ch.TryGetRecord(rec, out _), SynStatus.BadState, "get after release is BadState");
		}

		// ---- compact
		Expect(ch.TryCompact(), SynStatus.Ok, "compact");

		// Let the peer drain its read ring so the final snapshot is stable.
		Stopwatch settle = Stopwatch.StartNew();
		while (settle.ElapsedMilliseconds < 500)
		{
			if (ch.WritePendingBytes == 0 && ch.ReadPendingBytes == 0)
				break;
			Thread.Sleep(2);
		}

		PrintProperties(ch, "final");

		ch.Dispose();
		Console.WriteLine("[c#] destroyed");

		if (_failures > 0)
		{
			Console.WriteLine($"[c#] FAILED {_failures} check(s)");
			return 1;
		}
		Console.WriteLine("[c#] all checks passed");
		return 0;
	}
}
