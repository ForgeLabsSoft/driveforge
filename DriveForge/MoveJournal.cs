using System;
using System.IO;
using System.Text.Json;

namespace DriveForge;

/// <summary>
/// The record of a partition move that is in progress. A move whose destination overlaps its own source rewrites the partition
/// as it goes, so an interruption (power cut, unplugged cable, crash) leaves part of the data in the new place and the
/// partition table still pointing at the old one: nothing to go back to. With this record the move can be FINISHED instead.
/// It lives on the computer's own disk (never on the disk being moved) and is rewritten, flushed, after each durable step.
/// </summary>
internal sealed class MoveJournal
{
	public int Version { get; set; } = 1;
	/// <summary>"mbr" or "gpt": what has to be done to the partition table once the data is in place.</summary>
	public string Kind { get; set; } = "mbr";
	public int DiskNumber { get; set; }
	/// <summary>Identity of the disk (serial or name, plus size): the number alone can be given to another disk.</summary>
	public string DiskKey { get; set; } = "";
	public string DiskName { get; set; } = "";
	/// <summary>Source, length and destination in 512-byte sectors.</summary>
	public long Src { get; set; }
	public long Sectors { get; set; }
	public long Dst { get; set; }
	/// <summary>Sectors durably copied, counted in copy order (from the start when moving left, from the end when moving right).</summary>
	public long Done { get; set; }
	public int EntryIndex { get; set; }
	/// <summary>GPT only: the partition's new first LBA and its length, in the disk's own sectors.</summary>
	public long NewFirst { get; set; }
	public long Count { get; set; }
	/// <summary>"copy" while data is moving, "table" once it is all in place and only the table remains.</summary>
	public string Phase { get; set; } = "copy";
	/// <summary>Where this record lives; null means the default place. Tests point it somewhere else.</summary>
	[System.Text.Json.Serialization.JsonIgnore] public string? Path { get; set; }

	public static string DefaultPath =>
		System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DriveForge", "move-journal.json");

	/// <summary>Sector 34 is the first a GPT can hand out (MBR, header and 32 sectors of entries come before it); an MBR partition starts later still.</summary>
	internal const long MinPartitionStart = 34;

	public int PercentDone => Sectors <= 0 ? 0 : (int)Math.Min(100, Done * 100 / Sectors);

	/// <summary>Written to a temporary file, flushed to the device, then swapped in: a power cut leaves the old record or the new one, never half of one.</summary>
	public void Save(string? path = null)
	{
		path ??= Path ?? DefaultPath;
		Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
		string temp = path + ".tmp";
		using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
		{
			JsonSerializer.Serialize(fs, this, new JsonSerializerOptions { WriteIndented = true });
			fs.Flush(true);
		}
		if (File.Exists(path)) File.Replace(temp, path, null);
		else File.Move(temp, path);
	}

	/// <summary>The saved record, or null when there is none or it is not one we can trust (unreadable, impossible numbers).</summary>
	public static MoveJournal? Load(string? path = null)
	{
		path ??= DefaultPath;
		try
		{
			if (!File.Exists(path)) return null;
			var j = JsonSerializer.Deserialize<MoveJournal>(BoundedText.Read(path, 1L << 20));
			if (j == null || j.Version != 1) return null;
			if (j.Kind != "mbr" && j.Kind != "gpt") return null;
			if (j.Phase != "copy" && j.Phase != "table") return null;
			if (j.DiskNumber < 0 || j.Src < 0 || j.Dst < 0 || j.Sectors <= 0 || j.Done < 0 || j.Done > j.Sectors) return null;
			if (j.Src > long.MaxValue / 512 - j.Sectors || j.Dst > long.MaxValue / 512 - j.Sectors) return null;
			// No partition starts inside the first sectors of a disk (the boot sector and the partition tables live there), so a record that
			// copies to or from them is not a record of a partition move, whoever wrote it. And "all the data is in place" has to be true:
			// a table-phase record that says nothing was copied would repoint a partition at sectors that were never filled.
			if (j.Src < MinPartitionStart || j.Dst < MinPartitionStart) return null;
			if (j.Phase == "table" && j.Done != j.Sectors) return null;
			if (j.EntryIndex < 0 || j.EntryIndex > 128) return null;
			if (j.Kind == "gpt" && (j.NewFirst < 0 || j.Count <= 0)) return null;
			return j;
		}
		catch { return null; }
	}

	public static void Delete(string? path = null)
	{
		path ??= DefaultPath;
		// A record that cannot be deleted (another program holds it open) would be offered again at the next start, after the layout may have
		// changed. Emptying it does the same job: an empty file is not a record Load will trust.
		try { if (File.Exists(path)) File.Delete(path); }
		catch { try { File.WriteAllText(path, ""); } catch { } }
		try { if (File.Exists(path + ".tmp")) File.Delete(path + ".tmp"); } catch { }
	}
}

/// <summary>
/// Moves a run of sectors so that it can be stopped at ANY instant and continued from the last durable mark.
///
/// When the destination overlaps the source, a chunk's write can destroy sectors that a later chunk (or a re-done earlier one)
/// still has to read. Re-doing the chunks written since the last mark is only safe if none of them was overwritten by what
/// came after it, which holds while the amount written since the mark never exceeds the distance moved. So the chunk is at
/// most half that distance and a mark is made before the pending amount can reach it. Marks are made after the device has been
/// flushed, so a mark never claims more than is really on the disk.
/// </summary>
internal static class OverlapSafeCopy
{
	internal const int SectorSize = 512;
	internal const int MaxChunkSectors = 16384;      // 8 MiB
	internal const long MaxMarkSectors = 131072;     // 64 MiB between marks, however far the move

	internal static (int Chunk, long MarkEvery) Plan(long src, long dst, long sectors, int maxChunk = MaxChunkSectors, int align = 1)
	{
		long distance = Math.Abs(dst - src);
		if (align < 1) align = 1;
		long whole = maxChunk / align * align;
		if (whole < align) whole = align;
		if (distance >= sectors) return ((int)whole, MaxMarkSectors);   // no overlap: the source is never touched before the table changes
		long half = Math.Min(whole, distance / 2) / align * align;
		if (half < align)
		{
			// too close to halve on whole sectors of the device: one chunk the size of the distance, marked after every chunk
			long one = Math.Min(whole, distance) / align * align;
			if (one < 1) throw new InvalidOperationException();   // unreachable: a move is chosen in whole megabytes
			return ((int)one, one);
		}
		long markEvery = Math.Max(half, Math.Min(MaxMarkSectors, distance - half));
		return ((int)half, markEvery);
	}

	/// <summary>Continues the move from <paramref name="alreadyDone"/> sectors; <paramref name="mark"/> is told how many are durably done.</summary>
	internal static void Run(Stream disk, long src, long sectors, long dst, long alreadyDone,
		Action<long> mark, Action flushDevice, Action<long>? progress = null, int maxChunk = MaxChunkSectors, int align = 1)
	{
		if (src == dst) { mark(sectors); return; }
		var (chunk, markEvery) = Plan(src, dst, sectors, maxChunk, align);
		bool backward = dst > src;   // moving toward the end: copy from the tail so the overlap is not clobbered
		byte[] buf = new byte[(long)chunk * SectorSize];
		long done = alreadyDone, pending = 0;
		while (done < sectors)
		{
			long n = Math.Min(chunk, sectors - done);
			long off = backward ? sectors - done - n : done;
			int bytes = (int)(n * SectorSize);
			disk.Seek(checked((src + off) * SectorSize), SeekOrigin.Begin);
			disk.ReadExactly(buf, 0, bytes);
			disk.Seek(checked((dst + off) * SectorSize), SeekOrigin.Begin);
			disk.Write(buf, 0, bytes);
			done += n; pending += n;
			progress?.Invoke(done);
			if (pending >= markEvery || done >= sectors) { flushDevice(); mark(done); pending = 0; }
		}
	}
}
