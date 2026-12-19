using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Buffers;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace DriveForge;

public partial class MainWindow
{
	// Content verification thresholds: files <= 64 MB are compared in full; larger files are spot-checked
	// on their first/middle/last 4 MB.
	private const long ContentVerifyFullThreshold = 64L * 1024 * 1024;

	private const int ContentVerifyRegionBytes = 4 * 1024 * 1024;

	// Sampled verify: every file's presence + size is always checked (cheap, catches missing/truncated files);
	// a full byte-compare runs for boot-critical files + 1 in this many of the rest (catches corruption, far faster).
	private const int ContentVerifySampleEvery = 8;

	/// <summary>
	/// What the wimlib engine leaves out: the [ExclusionList] it was given, read back as patterns. The missing-file
	/// check needs THIS list for the source side - the engine excludes more than <see cref="IsNtfsCloneExcluded"/>
	/// (dev caches, antivirus data), and judging it by the shorter list would call correctly skipped files "missing".
	/// '*' matches any run of characters, backslash included, which can only excuse more, never accuse more.
	/// </summary>
	private static Func<string, bool, bool> WimlibCaptureExclusion()
	{
		var patterns = new List<Regex>();
		foreach (string raw in BuildCaptureConfig().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
		{
			string line = raw.Trim();
			if (line.Length == 0 || line.StartsWith("[", StringComparison.Ordinal) || line.StartsWith(";", StringComparison.Ordinal)) continue;
			string regex = "^" + Regex.Escape(line).Replace("\\*", ".*").Replace("\\?", ".") + "$";
			patterns.Add(new Regex(regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
		}
		return (relativePath, isDirectory) =>
		{
			string path = "\\" + relativePath.Replace('/', '\\').TrimStart('\\');
			foreach (Regex p in patterns) if (p.IsMatch(path)) return true;
			return false;
		};
	}

	private void VerifyCloneContent(string targetRoot, string sourceRoot, Func<string, bool, bool>? shouldExclude,
		out long verifiedFiles, out long verifiedBytes, out long mismatches, out long unverifiable, List<string> sampleMismatches, List<string> sampleUnverifiable, bool detectMissing,
		Func<string, bool, bool>? sourceExclude = null)
	{
		sourceExclude ??= shouldExclude;
		verifiedFiles = 0;
		verifiedBytes = 0;
		mismatches = 0;
		unverifiable = 0;
		var pending = new Stack<(string Target, string Source)>();
		pending.Push((targetRoot, sourceRoot));
		var options = new EnumerationOptions { IgnoreInaccessible = false, RecurseSubdirectories = false, ReturnSpecialDirectories = false, AttributesToSkip = 0 };
		long sinceLog = 0;
		long processed = 0; // drives the UI progress bar/ETA during verification (read by the dispatcher timer)
		long contentSampleIndex = 0; // rotates so 1-in-N non-critical files get a full content byte-compare
		while (pending.Count > 0)
		{
			if (stopRequested || internalOperationStopped) break;
			(string currentTarget, string currentSource) = pending.Pop();
			try
			{
				foreach (FileSystemInfo entry in new DirectoryInfo(currentTarget).EnumerateFileSystemInfos("*", options))
				{
					if (stopRequested || internalOperationStopped) break;
					bool isDir = (entry.Attributes & FileAttributes.Directory) != 0;
					if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
					{
						// A link on the target is not followed. But where the source holds an ORDINARY folder or file under that name, the link stands in for
						// something that was not copied (it hides a whole subtree behind one existing name), and that is a difference, not a skip.
						try
						{
							string sp = Path.Combine(currentSource, entry.Name);
							string rp = GetRelativeNtfsPath(targetRoot, entry.FullName);
							if ((shouldExclude == null || !shouldExclude(rp, isDir)) && (Directory.Exists(sp) || File.Exists(sp)) && (File.GetAttributes(sp) & FileAttributes.ReparsePoint) == 0)
							{
								mismatches++;
								AddSampleError(sampleMismatches, entry.FullName + " -> is a link on the target but an ordinary item on the source");
							}
						}
						catch { }
						continue;
					}
					string relativePath = GetRelativeNtfsPath(targetRoot, entry.FullName);
					if (shouldExclude != null && shouldExclude(relativePath, isDir)) continue;
					string sourcePath = Path.Combine(currentSource, entry.Name);
					if (isDir)
					{
						pending.Push((entry.FullName, sourcePath));
						continue;
					}
					var targetFile = (FileInfo)entry;
					bool bootCritical = false;
					try
					{
						if (!File.Exists(sourcePath))
						{
							// Present on target but not on source — bcdboot/registry edits run AFTER verify,
							// so at this point this is unexpected. Flag it rather than silently passing.
							mismatches++;
							AddSampleError(sampleMismatches, entry.FullName + " -> not found on source snapshot");
						}
						else if (new FileInfo(sourcePath).Length != targetFile.Length)
						{
							// Size mismatch = truncated/incomplete copy. Always checked (cheap metadata read).
							mismatches++;
							AddSampleError(sampleMismatches, entry.FullName + " -> size differs from source");
						}
						else if (ContentComparisonDue(bootCritical = IsBootCriticalVerifyPath(relativePath), targetFile.Length, ref contentSampleIndex)
							&& !FileContentMatches(sourcePath, entry.FullName, targetFile.Length, wholeFile: bootCritical))
						{
							// Full byte-compare only for boot-critical files + a 1-in-N sample (the rest passed on size).
							mismatches++;
							AddSampleError(sampleMismatches, entry.FullName + " -> content differs from source");
						}
						else
						{
							verifiedFiles++;
							verifiedBytes += targetFile.Length;
						}
					}
					catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException)
					{
						// WHICH side failed decides everything here. FileContentMatches reads both, and a TARGET that
						// cannot be read back is a bad block on the drive just written - the precise failure this option
						// exists to catch. An unreadable SOURCE is a protected file (DPAPI, Windows Hello NGC, CSC, UWP
						// app state) that wimlib captured correctly and is not a mismatch. Filing both as "unverifiable"
						// - which the caller explicitly treats as not an error - reported a failing drive as a clean clone.
						bool sourceReadable = false;
						try { using (File.OpenRead(sourcePath)) { } sourceReadable = true; } catch { }
						if (sourceReadable)
						{
							mismatches++;
							AddSampleError(sampleMismatches, entry.FullName + " -> could not be READ BACK from the target (" + ex.GetType().Name + ")");
						}
						else
						{
							unverifiable++;
							AddSampleError(sampleUnverifiable, entry.FullName + " -> could not read source to verify (" + ex.GetType().Name + ")");
						}
					}
					catch (Exception ex)
					{
						mismatches++;
						AddSampleError(sampleMismatches, entry.FullName + " verify -> " + ex.Message);
					}
					processed += targetFile.Length;
					Volatile.Write(ref _progressDoneBytes, processed); // UI timer renders verify GiB/speed/ETA
					sinceLog += targetFile.Length;
					if (sinceLog >= 4L * 1024 * 1024 * 1024)
					{
						sinceLog = 0;
						Log($"Content verify progress: {verifiedFiles:N0} files OK ({FormatBytes(verifiedBytes)})...");
					}
				}
			}
			catch (UnauthorizedAccessException ex)
			{
				// A folder this account may not list was skipped without a word before: whatever is missing inside it could not be seen either.
				unverifiable++;
				AddSampleError(sampleUnverifiable, currentTarget + " -> not allowed to list the folder (" + ex.GetType().Name + ")");
			}
			catch (Exception ex)
			{
				// A subtree that fails to enumerate (bad sector on the target, dir removed mid-run) is NOT verified —
				// count it so the clone is not falsely reported as fully verified.
				mismatches++;
				AddSampleError(sampleMismatches, currentTarget + " verify-enumerate -> " + ex.Message);
			}
			// Detect entries MISSING from the target: the walk above is target-driven, so anything the copy engine
			// dropped (present on the source snapshot, absent on the target) would be invisible. Enumerate the SOURCE
			// side of this directory and flag every non-excluded entry that has no counterpart on the target. Each engine
			// is judged by ITS OWN exclusion list: the raw engine by `shouldExclude` (IsNtfsCloneExcluded), the wimlib
			// engine by what it was really told to skip (WimlibCaptureExclusion - a superset: dev caches, antivirus
			// data), passed as `sourceExclude`. Judged by the shorter list, correctly skipped files would be "missing".
			if (detectMissing)
			try
			{
				foreach (FileSystemInfo sEntry in new DirectoryInfo(currentSource).EnumerateFileSystemInfos("*", options))
				{
					if (stopRequested || internalOperationStopped) break;
					if ((sEntry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
					bool sIsDir = (sEntry.Attributes & FileAttributes.Directory) != 0;
					string sRel = GetRelativeNtfsPath(sourceRoot, sEntry.FullName);
					if (sourceExclude != null && sourceExclude(sRel, sIsDir)) continue;
					string tPath = Path.Combine(currentTarget, sEntry.Name);
					if (sIsDir ? !Directory.Exists(tPath) : !File.Exists(tPath))
					{
						mismatches++;
						AddSampleError(sampleMismatches, sEntry.FullName + " -> MISSING from the clone");
					}
				}
			}
			catch (UnauthorizedAccessException ex) { unverifiable++; AddSampleError(sampleUnverifiable, currentSource + " -> not allowed to list the source folder (" + ex.GetType().Name + ")"); }
			catch (Exception ex) { mismatches++; AddSampleError(sampleMismatches, currentSource + " verify-source-enumerate -> " + ex.Message); }
		}
	}

	/// <summary>
	/// Does this file get a content compare, beyond its size? Boot-critical files always (whole file). Every file over the full-compare
	/// threshold too, as three regions: there are few of them, they are the disk images, databases and archives where damage is most
	/// likely and most costly, and a 1-in-N lottery over them left most of those unread. The rest follow the rotating 1-in-N sample;
	/// <paramref name="sampleIndex"/> counts only those, so the rotation is not shifted by the files decided here.
	/// </summary>
	internal static bool ContentComparisonDue(bool bootCritical, long length, ref long sampleIndex) =>
		bootCritical || length > ContentVerifyFullThreshold || sampleIndex++ % ContentVerifySampleEvery == 0;

	// Files whose corruption would stop the clone from booting — always fully byte-verified, never just sampled.
	private static bool IsBootCriticalVerifyPath(string relativePath)
	{
		string p = relativePath.Replace('/', '\\');
		return p.StartsWith("\\Windows\\System32\\config\\", StringComparison.OrdinalIgnoreCase)   // registry hives
			|| p.StartsWith("\\Windows\\System32\\drivers\\", StringComparison.OrdinalIgnoreCase)  // boot/system drivers
			|| p.IndexOf("\\Windows\\System32\\winload", StringComparison.OrdinalIgnoreCase) >= 0
			|| p.IndexOf("ntoskrnl.exe", StringComparison.OrdinalIgnoreCase) >= 0
			|| p.IndexOf("bootmgr", StringComparison.OrdinalIgnoreCase) >= 0
			|| p.IndexOf("bootmgfw.efi", StringComparison.OrdinalIgnoreCase) >= 0;
	}

	/// <summary>
	/// <paramref name="wholeFile"/> reads every byte however large: a registry hive or a driver that is damaged
	/// anywhere stops the clone booting, and three 4 MB windows over a 100 MB hive cannot promise otherwise.
	/// </summary>
	private static bool FileContentMatches(string sourcePath, string targetPath, long targetLength, bool wholeFile = false)
	{
		using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan);
		using var dst = new FileStream(targetPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan);
		if (src.Length != dst.Length) return false;
		long length = targetLength;
		if (wholeFile || length <= ContentVerifyFullThreshold)
			return RegionsEqual(src, dst, 0, length);
		long mid = Math.Max(0, length / 2 - ContentVerifyRegionBytes / 2);
		long lastStart = Math.Max(0, length - ContentVerifyRegionBytes);
		return RegionsEqual(src, dst, 0, ContentVerifyRegionBytes)
			&& RegionsEqual(src, dst, mid, ContentVerifyRegionBytes)
			&& RegionsEqual(src, dst, lastStart, ContentVerifyRegionBytes);
	}

	private static bool RegionsEqual(FileStream a, FileStream b, long offset, long count)
	{
		a.Position = offset;
		b.Position = offset;
		byte[] bufA = ArrayPool<byte>.Shared.Rent(1024 * 1024);
		byte[] bufB = ArrayPool<byte>.Shared.Rent(1024 * 1024);
		try
		{
			long remaining = count;
			while (remaining > 0)
			{
				int want = (int)Math.Min(bufA.Length, remaining);
				int readA = ReadExactly(a, bufA, want);
				int readB = ReadExactly(b, bufB, want);
				if (readA != readB) return false;
				if (!bufA.AsSpan(0, readA).SequenceEqual(bufB.AsSpan(0, readB))) return false;
				// Both ended early with the same bytes: the sizes were equal a moment ago, so a file that now runs
				// out before the region does has changed underfoot. That is not a match.
				if (readA < want) return false;
				remaining -= readA;
			}
			return true;
		}
		finally
		{
			ArrayPool<byte>.Shared.Return(bufA);
			ArrayPool<byte>.Shared.Return(bufB);
		}
	}

	private static int ReadExactly(FileStream stream, byte[] buffer, int want)
	{
		int total = 0;
		while (total < want)
		{
			int read = stream.Read(buffer, total, want - total);
			if (read == 0) break;
			total += read;
		}
		return total;
	}

	private static string GetRelativeNtfsPath(string sourceRoot, string fullPath)
	{
		string root = sourceRoot.TrimEnd('\\') + "\\";
		string relative = fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? fullPath.Substring(root.Length) : fullPath;
		return "\\" + relative.TrimStart('\\');
	}

	private static bool IsNtfsCloneExcluded(string relativePath, bool isDirectory)
	{
		string path = relativePath.Replace('/', '\\');
		string lower = path.ToLowerInvariant();
		string name = Path.GetFileName(path.TrimEnd('\\')).ToLowerInvariant();
		if (name is "$recycle.bin" or "system volume information" or "pagefile.sys" or "hiberfil.sys" or "swapfile.sys" or "memory.dmp" or "dumpstack.log.tmp")
		{
			return true;
		}
		if (lower.StartsWith("\\$recycle.bin\\", StringComparison.Ordinal) ||               // exclude the WHOLE subtree, not just the top folder — else deleted files in the Recycle Bin are resurrected on the clone (privacy)
			lower.StartsWith("\\system volume information\\", StringComparison.Ordinal) ||   // restore-point / USN journal data — large and source-machine-specific
			lower.StartsWith("\\$windows.~bt\\", StringComparison.Ordinal) ||
			lower.StartsWith("\\$windows.~ws\\", StringComparison.Ordinal) ||
			lower.StartsWith("\\windows\\temp\\", StringComparison.Ordinal) ||
			lower.StartsWith("\\windows\\logs\\", StringComparison.Ordinal) ||
			lower.StartsWith("\\windows\\panther\\", StringComparison.Ordinal) ||
			lower.StartsWith("\\windows\\prefetch\\", StringComparison.Ordinal) ||
			lower.StartsWith("\\windows\\minidump\\", StringComparison.Ordinal) ||           // crash minidumps from source machine — irrelevant on clone
			lower.StartsWith("\\windows\\livekernelreports\\", StringComparison.Ordinal) ||   // kernel reliability reports — source-machine-specific
			lower.StartsWith("\\windows\\system32\\winevt\\logs\\", StringComparison.Ordinal) || // event logs — 200-500 MB, machine-specific, auto-rebuilt by Event Log service
			lower.StartsWith("\\windows\\system32\\sru\\", StringComparison.Ordinal) ||      // SRUDB.dat System Resource Usage DB — 100+ MB, machine-specific, auto-rebuilt
			lower.StartsWith("\\windows\\system32\\logfiles\\", StringComparison.Ordinal) ||          // IIS/DHCP/DNS/WMI logs — machine-specific, auto-rebuilt, can be 100+ MB
			lower.StartsWith("\\windows\\softwaredistribution\\download\\", StringComparison.Ordinal) ||
			lower.StartsWith("\\windows\\softwaredistribution\\datastore\\", StringComparison.Ordinal) || // WU database (DataStore.edb ~100-200 MB) + Logs — machine-specific Update IDs
			lower.StartsWith("\\programdata\\nvidia corporation\\downloader\\", StringComparison.Ordinal) || // NVIDIA partial driver downloads — cache, can be several GB
			lower.StartsWith("\\programdata\\microsoft\\windows\\wer\\", StringComparison.Ordinal) ||
			lower.StartsWith("\\programdata\\microsoft\\windows\\deliveryoptimization\\cache\\", StringComparison.Ordinal) ||
			lower.StartsWith("\\programdata\\microsoft\\search\\data\\", StringComparison.Ordinal) ||
			lower.StartsWith("\\programdata\\package cache\\", StringComparison.Ordinal) ||
			lower.StartsWith("\\amd\\", StringComparison.Ordinal) ||
			lower.StartsWith("\\windows\\winsxs\\temp\\pendingdeletes\\", StringComparison.Ordinal) || // pending-delete WinSxS files — marked for deletion by Windows Update, useless on clone
			lower.StartsWith("\\windows\\system32\\webthreatdefsvc\\", StringComparison.Ordinal) ||   // Defender WebThreat sensor runtime data — volatile, auto-rebuilt on first boot
			lower.Contains("\\appdata\\local\\amd\\dxccache\\", StringComparison.Ordinal))            // AMD GPU shader cache — recompiled automatically on first GPU use
		{
			return true;
		}
		if ((name.StartsWith("thumbcache_", StringComparison.Ordinal) && name.EndsWith(".db", StringComparison.Ordinal) &&
				lower.Contains("\\appdata\\local\\microsoft\\windows\\explorer\\", StringComparison.Ordinal)) || // thumbnail DB per-profile
			lower.Contains("\\appdata\\local\\temp\\", StringComparison.Ordinal) ||
			lower.Contains("\\appdata\\local\\microsoft\\windows\\inetcache\\", StringComparison.Ordinal) ||
			lower.Contains("\\appdata\\local\\microsoft\\windows\\webcache\\", StringComparison.Ordinal) ||
			lower.Contains("\\appdata\\local\\microsoft\\edge\\user data\\default\\cache\\", StringComparison.Ordinal) ||
			lower.Contains("\\appdata\\local\\microsoft\\edge\\user data\\default\\code cache\\", StringComparison.Ordinal) ||
			lower.Contains("\\appdata\\local\\microsoft\\edge\\user data\\default\\gpucache\\", StringComparison.Ordinal) ||
			lower.Contains("\\appdata\\local\\google\\chrome\\user data\\default\\cache\\", StringComparison.Ordinal) ||
			lower.Contains("\\appdata\\local\\google\\chrome\\user data\\default\\code cache\\", StringComparison.Ordinal) ||
			lower.Contains("\\appdata\\local\\google\\chrome\\user data\\default\\gpucache\\", StringComparison.Ordinal) ||
			lower.Contains("\\appdata\\local\\bravesoftware\\brave-browser\\user data\\default\\cache\\", StringComparison.Ordinal) ||  // Brave cache
			lower.Contains("\\appdata\\local\\bravesoftware\\brave-browser\\user data\\default\\code cache\\", StringComparison.Ordinal) || // Brave code cache
			(lower.Contains("\\appdata\\local\\mozilla\\firefox\\profiles\\", StringComparison.Ordinal) && lower.Contains("\\cache2\\", StringComparison.Ordinal)) || // Firefox cache
			lower.Contains("\\appdata\\local\\packages\\", StringComparison.Ordinal) && lower.Contains("\\ac\\temp\\", StringComparison.Ordinal))
		{
			return true;
		}
		return false;
	}

	private static void AddSampleError(List<string> sampleErrors, string message)
	{
		if (sampleErrors.Count < 25)
		{
			sampleErrors.Add(message);
		}
	}

}
