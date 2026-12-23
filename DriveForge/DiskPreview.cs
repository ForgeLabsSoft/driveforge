using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace DriveForge;

/// <summary>One partition as it is now. <see cref="Letter"/> is empty when Windows gave it none.</summary>
internal sealed record PreviewPartition(long Size, string Letter, string FileSystem, string Label, long Used);

/// <summary>A disk the operation does not write to.</summary>
internal sealed record PreviewOtherDisk(int Number, string Name, long Size, string Letters);

internal sealed record PreviewLayout(IReadOnlyList<PreviewPartition> Partitions, IReadOnlyList<PreviewOtherDisk> Others);

/// <summary>What a walk of one volume found. <see cref="Complete"/> is false when anything was skipped or time ran out: the numbers are then a floor.</summary>
internal sealed record PreviewScan(long Files, long Bytes, IReadOnlyList<(string Name, long Bytes)> TopFolders, bool Complete);

/// <summary>Read-only facts for the "now / after" picture shown before an erase. Nothing here writes to any disk.</summary>
internal static class DiskPreview
{
	/// <summary>Only facts, one per line: "P|size|letter|fs|used|label" for the target, "D|number|size|letters|name" for every other disk.</summary>
	internal static string Script(int diskNumber) =>
		"$ErrorActionPreference='SilentlyContinue';" +
		"'N|'+(Get-Disk -Number " + diskNumber.ToString(CultureInfo.InvariantCulture) + ").NumberOfPartitions;" +
		"foreach($x in @(Get-Partition -DiskNumber " + diskNumber.ToString(CultureInfo.InvariantCulture) + " | Sort-Object Offset)){" +
		" $v=$null; if($x.DriveLetter){ $v=Get-Volume -DriveLetter $x.DriveLetter };" +
		" $u=0; if($v){ $u=$v.Size-$v.SizeRemaining };" +
		" 'P|'+$x.Size+'|'+([string]$x.DriveLetter).Trim([char]0)+'|'+$v.FileSystem+'|'+$u+'|'+$v.FileSystemLabel };" +
		"foreach($d in @(Get-Disk | Where-Object { $_.Number -ne " + diskNumber.ToString(CultureInfo.InvariantCulture) + " } | Sort-Object Number)){" +
		" $l=(@(Get-Partition -DiskNumber $d.Number | Where-Object DriveLetter | ForEach-Object { $_.DriveLetter + ':' }) -join ' ');" +
		" 'D|'+$d.Number+'|'+$d.Size+'|'+$l+'|'+$d.FriendlyName }";

	/// <summary>False when Windows did not say how many partitions there are, or listed fewer than it says exist: a disk must never look empty because a query failed.</summary>
	internal static bool ListsPartitions(string output, PreviewLayout layout)
	{
		string? line = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("N|", StringComparison.Ordinal));
		return line != null && int.TryParse(line.AsSpan(2), NumberStyles.Integer, CultureInfo.InvariantCulture, out int count) && layout.Partitions.Count >= count;
	}

	internal static PreviewLayout Parse(string output)
	{
		var parts = new List<PreviewPartition>();
		var others = new List<PreviewOtherDisk>();
		foreach (string raw in output.Split('\n'))
		{
			string line = raw.Trim();
			if (line.StartsWith("P|", StringComparison.Ordinal))
			{
				string[] f = line.Split('|', 6);
				if (f.Length == 6 && long.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long size) && size > 0)
				{
					long.TryParse(f[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out long used);
					parts.Add(new PreviewPartition(size, f[2].Trim(), f[3].Trim(), f[5], Math.Clamp(used, 0, size)));
				}
			}
			else if (line.StartsWith("D|", StringComparison.Ordinal))
			{
				string[] f = line.Split('|', 5);
				if (f.Length == 5 && int.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int number)
					&& long.TryParse(f[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long size))
					others.Add(new PreviewOtherDisk(number, f[4], size, f[3].Trim()));
			}
		}
		return new PreviewLayout(parts, others);
	}

	/// <summary>A volume whose files can be listed: it has a letter and Windows recognises its file system.</summary>
	internal static bool IsReadable(PreviewPartition p) =>
		p.Letter.Length == 1 && p.FileSystem.Length > 0 && !p.FileSystem.Equals("RAW", StringComparison.OrdinalIgnoreCase);

	private static bool IsSystemTree(string name) =>
		name.Equals("Windows", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Program Files", StringComparison.OrdinalIgnoreCase)
		|| name.Equals("ProgramData", StringComparison.OrdinalIgnoreCase);

	/// <summary>Counts files and sizes the first-level folders. Links and junctions are not followed. Never throws for an unreadable folder.</summary>
	internal static PreviewScan Scan(string root, TimeSpan budget, Func<bool> stop, int top = 3)
	{
		var clock = System.Diagnostics.Stopwatch.StartNew();
		long files = 0, bytes = 0;
		bool complete = true;
		var folders = new Dictionary<string, long>(StringComparer.Ordinal);
		var pending = new Stack<(string Path, string? Top)>();
		pending.Push((root, null));
		var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = 0, RecurseSubdirectories = false };
		while (pending.Count > 0)
		{
			if (stop() || clock.Elapsed > budget) { complete = false; break; }
			var (path, owner) = pending.Pop();
			var subfolders = new List<(string Path, string? Top)>();
			try
			{
				foreach (FileSystemInfo entry in new DirectoryInfo(path).EnumerateFileSystemInfos("*", options))
				{
					if (stop() || clock.Elapsed > budget) { complete = false; break; }
					if (entry is DirectoryInfo dir)
					{
						if ((dir.Attributes & FileAttributes.ReparsePoint) != 0 && dir.LinkTarget != null) continue;
						// Windows' own bookkeeping, not the person's files. The recycle bin IS counted: what is in it is still theirs.
						if (owner == null && (dir.Name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase))) continue;
						subfolders.Add((dir.FullName, owner ?? dir.Name));
					}
					else if (entry is FileInfo file)
					{
						long length = file.Length;
						files++; bytes += length;
						if (owner != null) folders[owner] = folders.GetValueOrDefault(owner) + length;
					}
				}
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { complete = false; }
			// A stack: what is pushed first is walked last.
			foreach (var next in subfolders.OrderBy(f => owner == null && IsSystemTree(f.Top!) ? 0 : 1)) pending.Push(next);
		}
		var largest = folders.Where(p => p.Value >= 1024 * 1024 || !p.Key.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase)).OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
			.Take(top).Select(p => (p.Key, p.Value)).ToList();
		return new PreviewScan(files, bytes, largest, complete);
	}
}
