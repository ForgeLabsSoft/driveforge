using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace DriveForge;

/// <summary>Checks that stop a deleting or overwriting tool from reaching a file it was never pointed at.</summary>
public partial class MainWindow
{
	/// <summary>
	/// How many names an NTFS file has. A second name is the same data: overwriting through one of them
	/// empties the other, which sits in a folder nobody selected. 1 when Windows will not say - the overwrite
	/// itself would then fail on the same file.
	/// </summary>
	/// <summary>The identity of the file behind an open handle (volume and file index), in the form <see cref="PhysicalFileKey"/> gives for a path.</summary>
	private static string PhysicalFileKeyOfHandle(Microsoft.Win32.SafeHandles.SafeFileHandle h)
	{
		return GetFileInformationByHandle(h, out var inf) ? inf.dwVolumeSerialNumber.ToString("X8") + ":" + inf.nFileIndexHigh.ToString("X8") + inf.nFileIndexLow.ToString("X8") : "";
	}

	/// <summary>
	/// Writes a small state file so that a failure or a power cut leaves the previous one whole, and so that a file which is really a link to
	/// something else is refused instead of having that something else overwritten with settings (this runs with administrator rights).
	/// </summary>
	private static void WriteStateFileSafely(string path, string content, System.Text.Encoding encoding)
	{
		if (File.Exists(path) && (IsFileLink(path) || HardLinkCount(path) > 1)) throw new IOException(path);
		string staging = path + ".new";
		try
		{
			File.WriteAllText(staging, content, encoding);
			if (File.Exists(path)) File.Replace(staging, path, null);
			else File.Move(staging, path);
		}
		finally { try { if (File.Exists(staging)) File.Delete(staging); } catch { } }
	}

	private static int HardLinkCount(string path)
	{
		try
		{
			using SafeFileHandle h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			return GetFileInformationByHandle(h, out BY_HANDLE_FILE_INFORMATION info) ? (int)info.nNumberOfLinks : 1;
		}
		catch { return 1; }
	}

	/// <summary>A folder that is really a link to somewhere else. Unreadable counts as a link: when in doubt, do not walk it.</summary>
	private static bool IsReparseDirectory(string path)
	{
		try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
		catch { return true; }
	}

	private static readonly Regex WipeFillFile = new(@"^fs[0-9]{5}\.tmp$", RegexOptions.IgnoreCase);

	/// <summary>
	/// Removes the free-space wipe's own fill files and then the folder - and nothing else. A folder that
	/// holds anything but fill files is left where it is: the name is DriveForge's, but a file in it is not
	/// necessarily. Never recursive, never through a link.
	/// </summary>
	private static void RemoveFillFolder(string dir)
	{
		try
		{
			if (!Directory.Exists(dir)) return;
			if (IsReparseDirectory(dir)) { Directory.Delete(dir, recursive: false); return; }   // the link itself, not what it points at
			foreach (string f in Directory.GetFiles(dir))
			{
				if (!WipeFillFile.IsMatch(Path.GetFileName(f))) continue;
				try { File.SetAttributes(f, FileAttributes.Normal); File.Delete(f); } catch { }
			}
			Directory.Delete(dir, recursive: false);   // throws, and so stays, when something else is in there
		}
		catch { }
	}
}
