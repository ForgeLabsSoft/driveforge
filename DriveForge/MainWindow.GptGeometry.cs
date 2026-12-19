using System;
using System.IO;

namespace DriveForge;

public partial class MainWindow
{
	/// <summary>
	/// A GPT whose checksums are right is not thereby a GPT whose addresses are right. Every number below is read
	/// from the disk and then used as a place to WRITE (the rebuilt backup table, the moved partition), so a table
	/// that puts its metadata over a partition, or whose usable range reaches the metadata, would have the move
	/// overwrite data it never meant to touch. Returns null when the layout is sound, else what is wrong.
	/// </summary>
	private static string? GptGeometryProblem(GptInfo g)
	{
		int ss = g.SectorSize;
		if (ss != 512 && ss != 4096) return "sector size " + ss;
		if (g.HeaderSize < 92 || g.HeaderSize > ss) return "header size " + g.HeaderSize;
		// Far below any real disk, far enough below long.MaxValue that LBA * sector size cannot wrap into another place.
		const long MaxLba = 1L << 45;
		long[] lbas = { g.BackupHeaderLBA, g.FirstUsableLBA, g.LastUsableLBA, g.PrimaryEntriesLBA, g.BackupEntriesLBA };
		foreach (long lba in lbas) if (lba < 0 || lba > MaxLba) return "address out of range " + lba;
		long arrayBytes = (long)g.NumEntries * g.EntrySize;
		long arraySectors = (arrayBytes + ss - 1) / ss;
		if (g.PrimaryEntriesLBA < 2) return "entry table overlaps the header";
		if (g.PrimaryEntriesLBA + arraySectors > g.FirstUsableLBA) return "usable range starts inside the entry table";
		if (g.LastUsableLBA >= g.BackupEntriesLBA) return "usable range reaches the backup table";
		if (g.BackupEntriesLBA + arraySectors > g.BackupHeaderLBA) return "backup table overlaps its header";
		if (g.FirstUsableLBA > g.LastUsableLBA) return "empty usable range";
		for (int i = 0; i < g.NumEntries; i++)
		{
			int at = i * g.EntrySize;
			bool used = false;
			for (int b = 0; b < 16; b++) if (g.Entries[at + b] != 0) { used = true; break; }
			if (!used) continue;
			long first = BitConverter.ToInt64(g.Entries, at + 32), last = BitConverter.ToInt64(g.Entries, at + 40);
			if (first < g.FirstUsableLBA || last > g.LastUsableLBA || first > last) return $"partition {i + 1} lies outside the usable range";
		}
		return null;
	}
}
