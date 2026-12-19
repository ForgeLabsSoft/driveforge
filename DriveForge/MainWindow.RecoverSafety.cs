using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace DriveForge;

public partial class MainWindow
{
	/// <summary>Sum of sizes that cannot wrap or throw: a damaged record can claim any number, and a sum that
	/// throws inside a selection handler takes the whole screen with it.</summary>
	private static long SaturatingSum(IEnumerable<long> sizes)
	{
		long total = 0;
		foreach (long size in sizes)
		{
			long s = Math.Max(0, size);
			total = total > long.MaxValue - s ? long.MaxValue : total + s;
		}
		return total;
	}

	/// <summary>An ordinary file: not a folder, not a link to somewhere else.</summary>
	private static bool IsPlainFile(string path)
	{
		try { return (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0; }
		catch { return false; }
	}

	/// <summary>Did creating the file fail because something already exists at that path (ERROR_FILE_EXISTS or ERROR_ALREADY_EXISTS)?</summary>
	internal static bool IsNameAlreadyTaken(Exception ex) =>
		ex is IOException && ((ex.HResult & 0xFFFF) is 80 or 183);

	/// <summary>
	/// Is the file at <paramref name="path"/> still the one the scan listed? The scan keeps a path, a size and a modified time. A path
	/// alone names whatever is there NOW: after a disk is swapped and the letter reused, or a file is replaced, it is a different
	/// file that the confirmation (which showed the old size) never described. Two seconds of slack cover FAT's timestamp rounding.
	/// </summary>
	internal static bool StillTheScannedFile(string path, long size, DateTime modifiedLocal)
	{
		try
		{
			if (!IsPlainFile(path)) return false;
			var fi = new FileInfo(path);
			return fi.Length == size && Math.Abs((fi.LastWriteTime - modifiedLocal).TotalSeconds) <= 2.0;
		}
		catch { return false; }
	}

	private static long SaturatingDouble(long value) => value > long.MaxValue / 2 ? long.MaxValue : value * 2;

	private static bool IsSameFile(string a, string b)
	{
		try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
		catch { return false; }
	}

	/// <summary>True when <paramref name="path"/> lives on the volume behind drive <paramref name="letter"/> - including
	/// through a folder mounted from it (C:\Mount\Damaged), which the drive letter of the path alone never shows.
	/// When the volumes cannot be told apart this answers true: a refused save is cheaper than an image written
	/// into its own source.</summary>
	private static bool IsOnVolumeOf(string path, char letter)
	{
		try
		{
			var root = new StringBuilder(320);
			var wanted = new StringBuilder(320);
			var actual = new StringBuilder(320);
			if (GetVolumePathName(path, root, (uint)root.Capacity)
				&& GetVolumeNameForVolumeMountPoint(letter + ":\\", wanted, (uint)wanted.Capacity)
				&& GetVolumeNameForVolumeMountPoint(root.ToString().EndsWith("\\") ? root.ToString() : root + "\\", actual, (uint)actual.Capacity))
				return string.Equals(wanted.ToString(), actual.ToString(), StringComparison.OrdinalIgnoreCase);
		}
		catch { /* falls through to the letter comparison */ }
		// The volumes could not be told apart. A network share is plainly not the scanned volume; anything else is refused, as the summary above says -
		// a folder of this volume mounted under another letter looks exactly like another volume to a comparison of letters.
		return !path.StartsWith("\\\\", StringComparison.Ordinal);
	}

	/// <summary>True if any folder between <paramref name="root"/> and <paramref name="folder"/> is a junction or
	/// symbolic link: writing through it lands somewhere the same-disk check never looked at.</summary>
	private static bool CrossesReparsePoint(string root, string folder)
	{
		try
		{
			string stop = Path.GetFullPath(root).TrimEnd('\\');
			var dir = new DirectoryInfo(Path.GetFullPath(folder));
			while (dir != null && !string.Equals(dir.FullName.TrimEnd('\\'), stop, StringComparison.OrdinalIgnoreCase))
			{
				if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0) return true;
				dir = dir.Parent;
			}
			return false;
		}
		catch { return true; }
	}
}
