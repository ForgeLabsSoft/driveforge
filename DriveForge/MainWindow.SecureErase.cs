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
	// SSD-appropriate erase: clean + quick-format (TRIMs on SSDs) + a full ReTrim so the controller discards
	// every block. The right approach for flash, where raw overwrite is defeated by wear-levelling.
	private async Task SsdSecureEraseFlow(DiskItem disk)
	{
		if (!GuardSystemDisk(disk)) return;
		// "SSD Secure Erase" only quick-formats + issues TRIM; on an HDD or a USB flash / SD card whose controller
		// ignores TRIM, ReTrim is a no-op so NOTHING is overwritten while the success message claims the blocks were
		// discarded — the data stays fully recoverable. Warn + steer to the full-overwrite wipe unless it's really an SSD.
		if (DetectWipeMedia(disk) != WipeMedia.Ssd &&
			MessageBox.Show(L("SsdNotSsdWarn"), "DriveForge", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
			return;
		string contents = await GetDiskContentsAsync(disk.Number);
		if (MessageBox.Show(string.Format(L("SsdConfirm"), disk.Number, disk.FriendlyName, FormatBytes(disk.Size), contents), "DriveForge", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
		if (!await VerifyTargetDiskUnchangedAsync(disk)) return; // make sure this is still the same physical drive
		try
		{
			SetBusy(busy: true, string.Format(L("SsdWorking"), disk.Number));
			// Three steps rather than one script, so the partition style is OBTAINED and CHECKED instead of being
			// asked of `convert`, which refuses a just-cleaned disk on some builds and aborts everything after it.
			await CleanDiskAsync(disk.Number);
			await RequireSameDiskAsync(disk);
			if (!await EnsureDiskPartitionStyleAsync(disk.Number, "GPT"))
				throw new InvalidOperationException(string.Format(L("ErrSsdInit"), disk.Number));
			await RequireSameDiskAsync(disk);
			await CreateAndFormatAsync(disk.Number, "ntfs", "DriveForge");
			await RefreshDisksAsync();
			var d2 = disks.FirstOrDefault(x => x.Number == disk.Number);
			char letter = d2?.DriveLetters?.FirstOrDefault() ?? '\0';
			string outp = "";
			bool reTrimRan = false;
			if (letter != '\0')
			{
				// Best effort, and deliberately NOT fatal. Measured on a plain USB flash drive: the drive answers
				// "The volume optimization operation requested is not supported by the hardware backing the"
				// "volume", powershell exits 1, and the whole erase was reported as FAILED - on a disk that had
				// just been cleaned, formatted, mounted and was perfectly usable. Reproduced three times out of
				// three. A drive that cannot TRIM is not an error; it is the case SsdDoneNoTrim exists for, so
				// leave reTrimRan false and fall through to that warning instead of a stack trace. The refusal
				// still goes into the tool output, so nothing is hidden from anyone who looks.
				try
				{
					outp = await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument($"Optimize-Volume -DriveLetter {letter} -ReTrim -Verbose"));
					reTrimRan = true;
				}
				catch (Exception ex)
				{
					outp = ex.Message;
					Log($"Disk {disk.Number}: the drive would not accept a ReTrim, so nothing was discarded - the erase was a quick format only, and the warning below says so.");
				}
			}
			SetToolOutput("SSD erase (clean + quick format + ReTrim)\r\n\r\n" + outp);
			// Only claim the controller actually DISCARDED the old blocks when this is really a TRIM-capable SSD AND ReTrim
			// ran AND it is on an INTERNAL bus. DetectWipeMedia keys off the model name ("SSD"/"NVMe") with no bus check, so
			// an EXTERNAL USB/FireWire/SD/MMC-bridged SSD (e.g. a portable "T7 SSD") classifies as Ssd and SKIPS the
			// SsdNotSsdWarn gate — but its bridge may not pass TRIM through, leaving the data PHYSICALLY PRESENT after the
			// quick-format. The codebase already refuses to trust USB for SSD inference; apply the same caution here. On a
			// bridge bus, on non-SSD media, or when no volume letter was assigned so ReTrim never ran, fall through to the
			// honest SsdDoneNoTrim warning that steers the user to the full-overwrite Wipe.
			string bus = disk.BusType ?? "";
			bool bridgeBus = bus.Contains("USB", StringComparison.OrdinalIgnoreCase)
				|| bus.Contains("1394", StringComparison.OrdinalIgnoreCase)
				|| bus.Equals("SD", StringComparison.OrdinalIgnoreCase)
				|| bus.Equals("MMC", StringComparison.OrdinalIgnoreCase);
			// Supersedes the bus-only rule described above, which was measured wrong on a USB-bridged SSD: the
			// ReTrim discarded 236 of 238 GB and the user would still have been told the data might be there.
			// Ask the device; keep the old guess only when it will not answer, because an unanswered query must
			// never turn into a claim that the data is gone.
			bool? deviceTrim = DeviceReportsTrimSupport(disk.Number);
			bool trimEffective = reTrimRan && (deviceTrim ?? (DetectWipeMedia(disk) == WipeMedia.Ssd && !bridgeBus));
			string trimAnswer = deviceTrim.HasValue ? (deviceTrim.Value ? "yes" : "no") : "unknown";
			Log($"SSD erase on Disk {disk.Number}: ReTrim ran={reTrimRan}, media={DetectWipeMedia(disk)}, bus={bus}, bridge={bridgeBus}, device-reports-trim={trimAnswer}, discard-claimed={trimEffective}.");
			MessageBox.Show(string.Format(L(trimEffective ? "SsdDone" : "SsdDoneNoTrim"), disk.Number),
				"DriveForge", MessageBoxButton.OK, trimEffective ? MessageBoxImage.Information : MessageBoxImage.Warning);
		}
		catch (Exception ex) { ShowError(L("ErrSsd"), ex); }
		finally { SetBusy(busy: false); }
	}

	// Securely erase specific files or a whole folder: overwrite each file's contents (1..multi-pass), rename it
	// to obscure the name, then delete it. Operates only on the chosen files — never the rest of the drive.
	private async void ShredFiles_Click(object sender, RoutedEventArgs e)
	{
		if (isBusy || _toolOpStarting) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		// Arm the guard for the WHOLE pre-write window. This handler CHECKED _toolOpStarting but never set it, so the
		// guard was inert: the confirm dialogs below pump the message loop, and the adjacent always-enabled tool
		// buttons could start a second operation on the same disk. Cleared in the outer finally.
		_toolOpStarting = true;
		try
		{

		int? what = ShowActionMenu(L("MbShredTitle"), L("AmShredWhatPrompt"),
			new[] { L("AmShredFiles"), L("AmShredFolder") },
			new[] { 0xE7C3, 0xE8B7 }, null, 0);
		if (what == null) return;

		var files = new List<string>();
		var unreadableDirs = new List<string>();
		string? baseFolder = null;
		if (what == 0)
		{
			var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = L("DlgShredPickFiles") };
			if (dlg.ShowDialog() != true) return;
			files.AddRange(dlg.FileNames);
		}
		else
		{
			using var fb = new Forms.FolderBrowserDialog { Description = L("DlgShredPickFolder") };
			if (fb.ShowDialog() != Forms.DialogResult.OK) return;
			baseFolder = fb.SelectedPath;
			// Reparse-safe enumeration: never follow junctions/symlinks, so a junction planted inside the chosen folder
			// can't lead the shredder OUT to files on another drive and destroy them, and a cyclic reparse point can't
			// hang the walk the way EnumerateFiles(AllDirectories) would. (Unlike SafeFiles this does NOT apply the temp-
			// cleanup IsUnsafeCleanRoot guard — the user picked this exact folder to shred, so respect that choice.)
			try { files.AddRange(EnumerateFilesReparseSafe(baseFolder, d => unreadableDirs.Add(d))); }
			catch (Exception ex) { ShowError(L("ErrListFolder"), ex); return; }
		}
		if (files.Count == 0) { MessageBox.Show(L("Mb041"), L("MbShredTitle"), MessageBoxButton.OK, MessageBoxImage.Information); return; }

		string[] methods = { L("AmFreeZero"), L("AmFreeRandom"), L("AmFree3"), L("AmMethod7") };
		int? sel = ShowActionMenu(L("MbShredTitle"), string.Format(L("AmShredMethodPrompt"), files.Count), methods,
			new[] { 0xEA99, 0xE9CE, 0xE730, 0xE730 }, new[] { true, true, true, true }, 0);
		if (sel == null) return;
		int[] fills = sel.Value switch { 1 => new[] { 2 }, 2 => new[] { 0, 2, 0 }, 3 => new[] { 0, 1, 2, 0, 1, 2, 2 }, _ => new[] { 0 } };

		// Name what is about to be destroyed. This is the only irreversible action in the app whose confirmation
		// showed a bare count: every disk-level gate prints the disk, its size and its contents, while the shredder
		// - overwrite then delete, no Recycle Bin, nothing for a recovery tool to find - said only "4,812 file(s)".
		// A plausible number is not a warning when the folder above the intended one yields one just as plausible.
		long totalBytes = 0;
		foreach (var f in files) { try { totalBytes += new FileInfo(f).Length; } catch { } }
		string shredRoot = baseFolder ?? (Path.GetDirectoryName(files[0]) ?? "");
		string shredSample = string.Join(Environment.NewLine, files.Take(4).Select(f => "  " + Path.GetFileName(f)))
			+ (files.Count > 4 ? Environment.NewLine + "  ..." : "");
		if (MessageBox.Show(string.Format(L("MbShredWhat"), shredRoot, FormatBytes(totalBytes), files.Count, shredSample)
			+ string.Format(L("MbShredConfirm"), files.Count, fills.Length),
				L("MbShredTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
			return;


		bool failed = false; int done = 0, fail = 0, noReach = 0, skippedLinks = 0;
		fail += unreadableDirs.Distinct(StringComparer.OrdinalIgnoreCase).Count();   // what sits in a folder that could not be opened was not erased
		try
		{
			// _progressFixedTotal: the total is the measured size of the selected files x passes — real, not a
			// projection, so the clone-only 12%-inflation heuristic must stay out of it (it would stop the bar at ~89%).
			stopRequested = false; isPaused = false; _progressFullRange = true; _progressFixedTotal = true; PauseButton.Content = L("BtnPause");
			// A floor of 1 GiB (the house default for whole-disk work) is wrong here: shredding is usually a handful of
			// files. The floor made the bar crawl to a fraction of a percent and then jump, and - because completion pins
			// done to the total - ended on "100.0% (1.0 / 1.0 GiB)" for 2.9 MB of work. Keep only enough of a floor to
			// keep the percentage division safe; the size is shown only above 0.5 GiB, so small jobs now simply omit it.
			progressTotalGiB = Math.Max(0.0001, totalBytes / 1073741824.0 * Math.Max(1, fills.Length));
			progressDoneGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
			operationStopwatch.Restart(); operationTimer.Start();
			SetBusy(busy: true, string.Format(L("BzShred"), files.Count));
			ProgressBar.Value = 0.0;
			long[] acc = { 0 };
			await Task.Run(() =>
			{
				foreach (var f in files)
				{
					if (stopRequested) break;
					// NTFS relocates compressed, sparse and EFS-encrypted files on write, so the passes land on NEW
					// clusters and the original data stays on the platter untouched. The single-file flow already
					// knows this (CleanSecureDelete_Click shows SecureDelNoReachNote); the folder shredder counted
					// them as "securely erased" like everything else. Still delete them — the user asked to erase the
					// folder — but count them apart so the summary does not claim an erasure that did not happen.
					// A link reaching this loop can only come from the "erase specific files" picker — the folder walk
					// already filters them out. The user named that file explicitly, so it must not silently vanish
					// from every count: ShredOne refuses it (overwriting would hit the target on another drive) and
					// it is reported as skipped rather than as erased.
					if (IsFileLink(f)) { skippedLinks++; continue; }
					bool unreachable = OverwriteCannotReachClusters(f);
					try { if (ShredOne(f, fills, acc, baseFolder)) { if (unreachable) noReach++; else done++; } } catch { fail++; }
				}
				if (baseFolder != null && !stopRequested)
				{
					try
					{
						// Reparse-safe cleanup: remove any junction/symlink as a LINK only (never recurse into its target),
						// and delete emptied REAL subdirectories bottom-up — so a junction can't get the shredder to delete
						// files or folders on another drive.
						var realDirs = new List<string>();
						var dstack = new Stack<string>();
						dstack.Push(baseFolder);
						while (dstack.Count > 0)
						{
							string cur = dstack.Pop();
							// File symlinks were deliberately NOT shredded (overwriting one would have written onto its
							// target, possibly on another drive), but the link itself is inside the folder the user asked
							// to erase — and a leftover entry also blocks the non-recursive Directory.Delete below.
							// Deleting a link removes only the link.
							try
							{
								// IsFileLink, not the ReparsePoint attribute: deleting on the attribute would also have
								// removed OneDrive placeholders, deduplicated files and CompactOS-compressed files —
								// real files, deleted without ever being overwritten, and counted in nothing.
								foreach (var lf in Directory.GetFiles(cur))
									if (IsFileLink(lf)) { try { File.Delete(lf); } catch { } }
							}
							catch { }
							string[] subs;
							try { subs = Directory.GetDirectories(cur); } catch { subs = Array.Empty<string>(); }
							foreach (var s in subs)
							{
								bool reparse = false;
								try { reparse = (File.GetAttributes(s) & FileAttributes.ReparsePoint) != 0; } catch { }
								if (reparse) { try { Directory.Delete(s, false); } catch { } }   // drop the junction link, keep its target
								else { realDirs.Add(s); dstack.Push(s); }
							}
						}
						foreach (var d in realDirs.OrderByDescending(x => x.Length))
							try { Directory.Delete(d, false); } catch { }
						try { Directory.Delete(baseFolder, false); } catch { }
					}
					catch { }
				}
			});
			operationTimer.Stop(); operationStopwatch.Stop();
			// Pin the BAR, not just the byte counters: below 0.5 GiB the bar's own advance gate never fires (by
			// design - it exists to ignore a fresh NTFS target's metadata), so a small shred would otherwise end
			// reading 0%. This is also why the total must not be inflated to clear that gate: doing so made a
			// 2.9 MB erasure report "100.0% (1.0 / 1.0 GiB)" - a claim about how much was overwritten, from a tool
			// whose whole job is overwriting. With the real total the size is simply omitted until it is worth showing.
			progressDoneGiB = progressTotalGiB; ProgressBar.Value = 100.0; UpdateProgressStats();
			SetBusy(busy: false); NotifyOperationDone(true);   // a Stop is sorted out inside, for every caller
			// Three separate outcomes, reported separately: overwritten and deleted, deleted but NOT overwritten
			// (compressed / sparse / EFS — the original clusters could not be reached), and not erased at all.
			// Folding the middle group into "securely erased" is what made the summary dishonest. These were also
			// the last hardcoded English strings in this flow.
			string shredMsg = (stopRequested ? string.Format(L("MbShredStopped"), done) : string.Format(L("MbShredDone"), done))
				+ (noReach > 0 ? string.Format(L("MbShredNoReach"), noReach) : "")
				+ (fail > 0 ? string.Format(L("MbShredFailed"), fail) : "")
				+ (skippedLinks > 0 ? string.Format(L("MbShredLinks"), skippedLinks) : "");
			MessageBox.Show(shredMsg, L("MbShredTitle"), MessageBoxButton.OK,
				(noReach > 0 || fail > 0 || skippedLinks > 0) ? MessageBoxImage.Warning : MessageBoxImage.Information);
		}
		catch (Exception ex) { failed = true; NotifyOperationDone(false); ShowError(L("ErrShred"), ex); }
		finally { operationTimer.Stop(); operationStopwatch.Stop(); _progressNoEta = true; if (failed) UpdateProgressStats(); _progressNoEta = false; _progressFullRange = false; _progressFixedTotal = false; SetBusy(busy: false); } // refresh BEFORE clearing the flags — clearing first jumps a failed run's bar forward
		}
		finally { _toolOpStarting = false; }
	}

	// Overwrites one file in place with the given passes (0=zeros, 1=ones, 2=random), then renames + deletes it.
	/// <summary>True only for a real symbolic link or junction — never for other kinds of reparse point.</summary>
	/// <remarks>
	/// FileAttributes.ReparsePoint is a FAMILY marker, not a link marker. It is also set on OneDrive Files
	/// On-Demand placeholders, on NTFS-deduplicated files, and on WOF/CompactOS-compressed files — all of which
	/// are ordinary files holding ordinary data. This file already knows that elsewhere: NtfsRawClone.cs branches
	/// on ReparseTag == ReparseTagWof precisely because those are real files. Testing the attribute made the
	/// shredder skip an entire common class of file and then plain-delete it, uncounted and unshredded, while
	/// reporting the folder securely erased. ResolveLinkTarget resolves only IO_REPARSE_TAG_SYMLINK and
	/// IO_REPARSE_TAG_MOUNT_POINT, which is exactly the set that can lead out of the chosen folder.
	/// </remarks>
	private static bool IsFileLink(string path)
	{
		try { return File.ResolveLinkTarget(path, returnFinalTarget: false) != null; }
		catch { return false; }
	}

	// True when a folder between the chosen root and the file has become a junction or symlink since the walk listed
	// the file. Only the folder directly above it was re-checked before; a link swapped in higher up carried the passes
	// just the same. The root and what lies above it are the person's own choice and are not judged.
	private static bool IsBehindLinkUnder(string path, string root)
	{
		string r = root.TrimEnd('\\');
		for (string? d = Path.GetDirectoryName(path); d != null && d.TrimEnd('\\').Length > r.Length && d.StartsWith(r, StringComparison.OrdinalIgnoreCase); d = Path.GetDirectoryName(d))
			if (IsReparseDirectory(d)) return true;
		return false;
	}

	private bool ShredOne(string path, int[] fills, long[] acc, string? root = null)
	{
		// Second line of defence behind EnumerateFilesReparseSafe. Overwriting through a link writes the passes onto
		// its target, which may be on another drive entirely — irreversibly destroying a file the user never selected.
		// Anything reaching here that is still a link is refused outright rather than shredded in the wrong place.
		if (IsFileLink(path)) return false;
		// A file with a second name is the same data under another folder: overwriting it here empties the one
		// the user did not select. Counted as a failure, so the summary does not call it shredded.
		if (HardLinkCount(path) > 1) throw new IOException(path);
		// The folder above may have been swapped for a junction since the walk listed this file, which would carry the passes to the junction's target.
		if (Path.GetDirectoryName(path) is { Length: > 0 } parentDir && IsReparseDirectory(parentDir)) return false;
		if (root != null && IsBehindLinkUnder(path, root)) return false;
		string fileKey = PhysicalFileKey(path);   // which file this is now: the same one has to be the one renamed and deleted below
		try { File.SetAttributes(path, FileAttributes.Normal); } catch { }
		int[] passes = fills.Length == 0 ? new[] { 0 } : fills;
		// Overwrite the default $DATA stream AND every alternate data stream (ADS). An ADS (file:stream) keeps its data
		// in its OWN clusters, which File.Delete frees WITHOUT overwriting — so shredding only the main stream would
		// leave the hidden ADS content fully recoverable. Enumerate and overwrite each named stream too.
		OverwriteStream(path, passes, acc);
		bool streamNotOverwritten = false;
		if (!stopRequested)
			foreach (string adsPath in EnumerateAdsOpenPaths(path))
			{
				if (stopRequested) break;
				try { OverwriteStream(adsPath, passes, acc); } catch { streamNotOverwritten = true; }
			}
		// Stop pressed mid-shred: the file is only partially overwritten — deleting it now would lose it AND leave
		// its remaining data recoverable. Keep it; the user was told it was not shredded.
		if (stopRequested) return false;   // interrupted mid-shred: the (partial) file is deliberately kept — do NOT count it as shredded
		if (fileKey.Length > 0 && PhysicalFileKey(path) != fileKey) return false;   // the name now belongs to another file: it is not ours to rename or delete
		string masked = Path.Combine(Path.GetDirectoryName(path) ?? "", Guid.NewGuid().ToString("N"));
		bool renamed = false;
		try
		{
			File.Move(path, masked);
			renamed = true;
			File.Delete(masked);
		}
		// After a successful rename `path` may already be a DIFFERENT file made by someone else: only the renamed one is ours to delete.
		catch { try { File.Delete(renamed ? masked : path); } catch { } }
		if (streamNotOverwritten) throw new IOException(path);   // a hidden stream still holds the old data: not "shredded"
		// A file that would not go (held open, no delete right on the folder) is a failure to report, not one more
		// "securely erased" in the summary: its name - or the renamed copy - is still there.
		if (File.Exists(path) || File.Exists(masked)) throw new IOException(path);   // only counted by the caller, never shown
		return true;
	}

	// Enumerates every file under an explicitly-chosen shred target, recursing into REAL subfolders only and never
	// following a junction/symlink out of the tree (which would destroy files on another drive). No IsUnsafeCleanRoot
	// guard: the user picked this folder deliberately, so unlike SafeFiles (built for temp cleanup) it does not refuse
	// profile/special folders. Never throws mid-walk.
	private static IEnumerable<string> EnumerateFilesReparseSafe(string root, Action<string>? onUnreadable = null)
	{
		if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) yield break;
		if (IsReparseDirectory(root)) yield break;   // the chosen folder is itself a link: what it points at was never chosen
		var stack = new Stack<string>();
		stack.Push(root);
		while (stack.Count > 0)
		{
			string cur = stack.Pop();
			string[] files;
			try { files = Directory.GetFiles(cur); } catch { files = Array.Empty<string>(); onUnreadable?.Invoke(cur); }   // a folder that cannot be listed is reported, not skipped in silence
			foreach (var f in files)
			{
				// A FILE symlink carries ReparsePoint but not Directory, so Directory.GetFiles returns it like any
				// ordinary file and the directory check below never sees it. OverwriteStream opens by path with no
				// FILE_FLAG_OPEN_REPARSE_POINT, so Windows follows the link and the passes land on the TARGET — which
				// can sit on a completely different drive, outside the folder the user chose. Skip links here; the
				// cleanup pass in ShredFiles_Click removes the link itself without touching what it points at.
				// IsFileLink, NOT the ReparsePoint attribute: that attribute is also set on OneDrive placeholders,
				// deduplicated files and CompactOS-compressed files, which are ordinary files that must still be
				// shredded normally.
				if (!IsFileLink(f)) yield return f;
			}
			string[] subs;
			try { subs = Directory.GetDirectories(cur); } catch { subs = Array.Empty<string>(); onUnreadable?.Invoke(cur); }
			foreach (var s in subs)
			{
				try { if ((File.GetAttributes(s) & FileAttributes.ReparsePoint) != 0) continue; } catch { }
				stack.Push(s);
			}
		}
	}

	// Overwrites one NTFS data stream in place — the file itself, or a "file:stream" ADS path — with the given passes.
	// Honors Stop/Pause. Throws if the stream can't be opened (the caller decides how to handle that).
	private void OverwriteStream(string openPath, int[] passes, long[] acc)
	{
		using var fs = new FileStream(openPath, FileMode.Open, FileAccess.Write, FileShare.None);
		long len = fs.Length;
		int bufSize = (int)Math.Min(4 * 1024 * 1024, Math.Max(4096, len == 0 ? 4096 : len));
		byte[] buf = new byte[bufSize];
		using var rng = System.Security.Cryptography.RandomNumberGenerator.Create();
		foreach (int fill in passes)
		{
			if (stopRequested) break;
			if (fill == 0) Array.Clear(buf, 0, buf.Length);
			else if (fill == 1) { for (int i = 0; i < buf.Length; i++) buf[i] = 0xFF; }
			fs.Seek(0, SeekOrigin.Begin);
			long rem = len;
			while (rem > 0 && !stopRequested)
			{
				while (isPaused && !stopRequested) System.Threading.Thread.Sleep(150);
				if (stopRequested) break;   // Stop pressed during the pause ends the pass: it must not write one more block
				int w = (int)Math.Min(buf.Length, rem);
				if (fill == 2) rng.GetBytes(buf.AsSpan(0, w));
				fs.Write(buf, 0, w);
				rem -= w; acc[0] += w; Volatile.Write(ref _progressDoneBytes, acc[0]);
			}
			fs.Flush(flushToDisk: true);
		}
	}

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern IntPtr FindFirstStreamW(string lpFileName, int InfoLevel, out WIN32_FIND_STREAM_DATA lpFindStreamData, uint dwFlags);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool FindNextStreamW(IntPtr hFindStream, out WIN32_FIND_STREAM_DATA lpFindStreamData);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool FindClose(IntPtr hFindFile);

	// False at the end of the list; a failure other than the end of the list throws, so a half-read list is never taken for the whole.
	private static bool NextStream(IntPtr h, ref WIN32_FIND_STREAM_DATA data, string path)
	{
		if (FindNextStreamW(h, out data)) return true;
		int e = Marshal.GetLastWin32Error();
		if (e == 38) return false;
		throw new IOException(path, unchecked((int)(0x80070000u | (uint)e)));
	}

	// Yields an openable path ("file:stream") for every NAMED alternate data stream of the file. The default "::$DATA"
	// stream is skipped (the caller overwrites that via the plain path). Yields nothing on a non-NTFS volume or error.
	private static IEnumerable<string> EnumerateAdsOpenPaths(string path)
	{
		IntPtr h = FindFirstStreamW(path, 0 /*FindStreamInfoStandard*/, out WIN32_FIND_STREAM_DATA data, 0);
		if (h == new IntPtr(-1))
		{
			int e0 = Marshal.GetLastWin32Error();
			// 38 = no streams to list, 87 = a volume that has no streams (not NTFS): both mean "none". Anything else means the list could not be read, which is not "none".
			if (e0 == 38 || e0 == 87 || e0 == 1) yield break;
			throw new IOException(path, unchecked((int)(0x80070000u | (uint)e0)));
		}
		try
		{
			do
			{
				string name = data.cStreamName;   // e.g. "::$DATA" (default) or ":notes:$DATA" (named)
				if (!string.IsNullOrEmpty(name) && !name.Equals("::$DATA", StringComparison.OrdinalIgnoreCase))
				{
					string streamPart = name.EndsWith(":$DATA", StringComparison.OrdinalIgnoreCase)
						? name.Substring(0, name.Length - 6) : name;   // ":notes:$DATA" -> ":notes"
					yield return path + streamPart;
				}
			} while (NextStream(h, ref data, path));
		}
		finally { FindClose(h); }
	}

	// Securely erase the selected drive by overwriting every sector so data cannot be recovered.
	private async void WipeDrive_Click(object sender, RoutedEventArgs e)
	{
		if (isBusy || _toolOpStarting) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (!(DiskBox.SelectedItem is DiskItem disk)) { MessageBox.Show(L("Mb020"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (disk.IsSystem) { MessageBox.Show(L("Mb021"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Hand); return; }
		if (!IsAdministrator()) { MessageBox.Show(L("Mb022"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		// Hold the reentrancy guard across the whole flow (the mode / confirm / method-menu / GetDiskContents / verify
		// awaits all run before SetBusy sets isBusy) so a second destructive tool can't start on this disk while a wipe
		// is being set up. Cleared in the outer finally on every path (returns, cancels, exceptions).
		_toolOpStarting = true;
		try
		{
		int? wmode = ShowActionMenu(L("AmWipeTitle"), string.Format(L("AmWipePrompt"), disk.Number),
			new[]
			{
				L("AmWipeEntire"),
				L("AmWipeFreeOpt"),
				L("WipeSsd")
			},
			new[] { 0xEA99, 0xE9D9, 0xEDA2 },
			new[] { true, true, true }, 0);
		if (wmode == null) return;
		if (wmode == 1) { await WipeFreeSpaceFlow(disk); return; }
		if (wmode == 2) { await SsdSecureEraseFlow(disk); return; }

		// The METHOD is chosen first, and only then is the operation confirmed - because the confirmation
		// has to describe what will actually happen. It used to run the other way round: the user accepted
		// "Every sector will be OVERWRITTEN. Data will NOT be recoverable", and was THEN offered "Quick -
		// clear partition table only (fast, recoverable)", which does neither. The ending was already fixed
		// to say which of the two had happened; this fixes the promise itself, which is the half the person
		// is actually asked to agree to. It also means cancelling at the method list costs them nothing.
		//
		// Each method maps to a list of overwrite passes (0 = zeros, 1 = ones/0xFF, 2 = random).
		string[] methods = {
			L("AmMethodQuick"),
			L("AmMethodZero"),
			L("AmMethodRandom"),
			L("AmMethod3"),
			L("AmMethod7"),
			L("AmMethodGutmann")
		};
		int? sel = ShowActionMenu(L("AmWipeMethodTitle"), string.Format(L("AmWipeMethodPrompt"), disk.Number), methods,
			new[] { 0xE777, 0xEA99, 0xE9CE, 0xE730, 0xE730, 0xE730 },
			new[] { true, true, true, true, true, true }, 1);
		if (sel == null) return;
		int[] fills;
		switch (sel.Value)
		{
			case 0: fills = new int[0]; break;                       // Quick (clean only)
			case 2: fills = new[] { 2 }; break;                      // Random 1
			case 3: fills = new[] { 0, 2, 0 }; break;                // 3-pass
			case 4: fills = new[] { 0, 1, 2, 0, 1, 2, 2 }; break;    // 7-pass
			case 5: fills = new int[35]; for (int i = 0; i < 35; i++) fills[i] = 2; break; // 35 random passes - NOT Gutmann's patterns, and no longer named after them
			default: fills = new[] { 0 }; break;                     // Zero 1
		}
		string label = methods[sel.Value].Split('—')[0].Trim();
		// Quick overwrites nothing at all, so it gets a confirmation that says so rather than one promising
		// that every sector will be written over.
		bool overwrote = fills.Length > 0;

		string contents = await GetDiskContentsAsync(disk.Number);
		if (MessageBox.Show(string.Format(L(overwrote ? "MbWipeConfirm" : "MbWipeConfirmQuick"), disk.Number, disk.FriendlyName, FormatBytes(disk.Size), contents) + BatteryWarning(),
				L("MbWipeTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
			return;
		if (!await VerifyTargetDiskUnchangedAsync(disk)) return; // make sure this is still the same physical drive

		bool failed = false;
		try
		{
			stopRequested = false; isPaused = false; bitLockerEncrypting = false;
			// _progressFixedTotal: a wipe writes EXACTLY disk.Size x passCount bytes — the total is real, not a
			// projection, so the clone-only "actuals exceeded the estimate" inflation must not apply. Without it the
			// ceiling jumped 12% ahead the moment we reached 97%, so the completion update below could never reach
			// 100%: it stopped at ~89% and the stats line claimed a total bigger than the drive itself.
			_progressFullRange = true; _progressFixedTotal = true;
			PauseButton.Content = L("BtnPause");
			int passCount = Math.Max(1, fills.Length);
			progressTotalGiB = Math.Max(1.0, disk.Size / 1073741824.0 * passCount);
			progressDoneGiB = 0.0; progressPrevGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
			operationStopwatch.Restart(); operationTimer.Start();
			SetBusy(busy: true, string.Format(L("BzWiping"), disk.Number, label));
			ProgressBar.Value = 0.0;
			await RawWipeDiskAsync(disk, fills);
			operationTimer.Stop(); operationStopwatch.Stop();
			progressDoneGiB = progressTotalGiB; UpdateProgressStats();
			SetBusy(busy: false);
			NotifyOperationDone(true);   // a Stop is sorted out inside, for every caller
			await RefreshDisksAsync();
			// Quick (sel 0) passes an EMPTY fills array: it runs diskpart clean and overwrites nothing at all. The
			// confirm dialog shown before the method was chosen promises "Every sector will be OVERWRITTEN. Data will
			// NOT be recoverable", so telling the user afterwards that the disk "was wiped" turns that promise into a
			// false assurance — someone selling or donating the drive believes it is unreadable when every file is
			// still there for any undelete tool. Say plainly which of the two actually happened.
			// (These messages were also the last hardcoded English left in this flow.)
			MessageBox.Show(stopRequested
				? string.Format(L("MbWipeStopped"), disk.Number)
				: string.Format(L(overwrote ? "MbWipeDoneOverwrite" : "MbWipeDoneQuick"), disk.Number, label),
				"DriveForge", MessageBoxButton.OK,
				overwrote || stopRequested ? MessageBoxImage.Information : MessageBoxImage.Warning);
		}
		catch (Exception ex)
		{
			failed = true; NotifyOperationDone(false); SaveLogToDesktop(); ShowError(L("ErrWipe"), ex);
		}
		finally
		{
			operationTimer.Stop(); operationStopwatch.Stop();
			// Refresh BEFORE clearing the flags: UpdateProgressStats reads them, and with _progressFullRange already
			// false it switches to the 40..82 banded formula — which, since the bar only ever advances, JUMPS a run
			// that failed at 50% up to 61% at the exact moment the error is reported.
			// The operation is dead and both clocks are already stopped, so the Remaining estimate below can only quote
			// a countdown that will never move - its elapsed/percent branch needs no live byte counters. Keep the partial
			// bar, which is the only figure on screen that says how far the write got, and suppress just the estimate,
			// the way the surface test does for its stopped ending.
			_progressNoEta = true;
			if (failed) UpdateProgressStats();
			_progressNoEta = false;
			// Clear BOTH — leaking _progressFixedTotal=true into a later clone/install would disable the inflation
			// heuristic that flow genuinely relies on.
			_progressFullRange = false; _progressFixedTotal = false;
			SetBusy(busy: false);
		}
		}
		finally { _toolOpStarting = false; }
	}

	// Overwrites the whole physical disk N times. Removes partitions first (diskpart clean) so the raw sectors
	// are writable, then writes directly to \\.\PhysicalDriveN. Honours Stop/Pause and reports live progress.
	// fills: list of passes — 0 = zeros, 1 = ones (0xFF), 2 = random. Empty = Quick (clean only).
	private async Task RawWipeDiskAsync(DiskItem disk, int[] fills)
	{
		// Remove partitions/volumes so the physical sectors are free to overwrite (and = Quick wipe). Through
		// CleanDiskAsync, which checks that the disk really was emptied: a refused clean used to abort the wipe
		// with a hex code AFTER the partition table was gone - and this is the tool the SSD-erase warning sends
		// flash drives to, so it is the last place that may fail that way.
		SetStage(L("StgPrepDiskRemove"), 2.0);
		ThrowIfStoppedBeforeErase();
		await CleanDiskAsync(disk.Number);
		await RequireSameDiskAsync(disk);

		if (fills == null || fills.Length == 0) { Volatile.Write(ref _progressDoneBytes, (long)(progressTotalGiB * 1073741824.0)); return; } // Quick

		long size = disk.Size;
		int chunk = 8 * 1024 * 1024; // 8 MiB, multiple of 512 — fewer syscalls, faster on quick drives
		long doneTotal = 0;
		using var rng = System.Security.Cryptography.RandomNumberGenerator.Create();

		await Task.Run(() =>
		{
			using SafeFileHandle h = CreateFile($"\\\\.\\PhysicalDrive{disk.Number}",
				0x40000000u /*GENERIC_WRITE*/, 0x3u /*share R/W*/, IntPtr.Zero, 3u /*OPEN_EXISTING*/, 0u, IntPtr.Zero);
			if (h.IsInvalid) throw new UserFacingIoException(string.Format(L("ErrOpenDiskWrite"), Marshal.GetLastWin32Error()));
			using var fs = new FileStream(h, FileAccess.Write);
			byte[] buffer = new byte[chunk];
			foreach (int fill in fills)
			{
				if (stopRequested) break;
				if (fill == 0) Array.Clear(buffer, 0, buffer.Length);
				else if (fill == 1) { for (int i = 0; i < buffer.Length; i++) buffer[i] = 0xFF; }
				fs.Seek(0, SeekOrigin.Begin);
				long written = 0;
				while (written < size && !stopRequested)
				{
					while (isPaused && !stopRequested) System.Threading.Thread.Sleep(200);
					int toWrite = (int)Math.Min(chunk, size - written);
					if (fill == 2) rng.GetBytes(buffer, 0, toWrite);
					try { fs.Write(buffer, 0, toWrite); }
					catch (IOException ex) when (size - written <= chunk)
					{
						// The reported capacity often exceeds the addressable byte count by a little, so a failure on the LAST chunk can be benign - or a genuine
						// write error at the tail. Told apart by trying again in single sectors: whatever cannot be written is counted, and more than a
						// megabyte of it means the wipe did not reach the end of the disk.
						long left = size - written, okBytes = 0;
						try { fs.Seek(written, SeekOrigin.Begin); } catch { }
						for (long off = 0; off < left; off += 4096)
						{
							int piece = (int)Math.Min(4096, left - off);
							try { fs.Write(buffer, (int)off, piece); okBytes += piece; } catch (IOException) { break; }
						}
						written += okBytes; doneTotal += okBytes;
						if (left - okBytes > (1L << 20)) throw new UserFacingIoException(string.Format(L("ErrWipeTail"), FormatBytes(left - okBytes), ex.Message));
						break;
					}
					written += toWrite; doneTotal += toWrite;
					Volatile.Write(ref _progressDoneBytes, doneTotal);
				}
				fs.Flush();
				if (!FlushFileBuffers(h)) throw new UserFacingIoException(string.Format(L("ErrWipeFlush"), Marshal.GetLastWin32Error()));
			}
		});
	}

	// Conservative media detection for the free-space wipe. We do NOT infer "SSD" from BusType=USB (USB enclosures
	// often hold spinning HDDs); if we genuinely can't tell, we say so rather than guessing.
	private static WipeMedia DetectWipeMedia(DiskItem d)
	{
		string mt = d.MediaType ?? "", fn = d.FriendlyName ?? "";
		if (mt.Contains("SSD", StringComparison.OrdinalIgnoreCase) || fn.Contains("SSD", StringComparison.OrdinalIgnoreCase) || fn.Contains("NVMe", StringComparison.OrdinalIgnoreCase)) return WipeMedia.Ssd;
		if (mt.Contains("HDD", StringComparison.OrdinalIgnoreCase) || mt.Contains("Hard", StringComparison.OrdinalIgnoreCase)) return WipeMedia.Hdd;
		return WipeMedia.Unknown; // Unspecified / Unknown / blank
	}

	private async Task WipeFreeSpaceFlow(DiskItem disk)
	{
		char letter = disk.DriveLetters.Select(char.ToUpperInvariant).FirstOrDefault(l => l >= 'A' && l <= 'Z');
		if (letter == '\0') { MessageBox.Show(L("Mb016"), L("MbWipeFreeTitle"), MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		long free; try { free = new DriveInfo(letter + ":").AvailableFreeSpace; } catch { free = 0; }
		if (free < 1L << 20) { MessageBox.Show(string.Format(L("MbNoFreeWipe"), letter), L("MbWipeFreeTitle"), MessageBoxButton.OK, MessageBoxImage.Information); return; }

		// On flash media, overwriting free space is unreliable (wear-levelling/TRIM) and wears the drive — be honest.
		var media = DetectWipeMedia(disk);
		if (media == WipeMedia.Ssd && MessageBox.Show(L("WipeSsdWarn"), L("MbWipeFreeTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
		if (media == WipeMedia.Unknown && MessageBox.Show(L("WipeUnknownWarn"), L("MbWipeFreeTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;

		// Single zero pass is sufficient on any modern drive (NIST SP 800-88) — flag it recommended, multi-pass as not safer.
		string[] methods = { L("AmFreeZero") + " — " + L("WipeRecommended"), L("AmFreeRandom"), L("AmFree3") + " — " + L("WipeNotMoreSecure") };
		int? sel = ShowActionMenu(L("MbWipeFreeTitle"), string.Format(L("AmFreePrompt"), letter, FormatBytes(free)), methods,
			new[] { 0xEA99, 0xE9CE, 0xE730 }, new[] { false, true, true }, 0);
		if (sel == null) return;
		int[] fills = sel.Value switch { 1 => new[] { 2 }, 2 => new[] { 0, 2, 0 }, _ => new[] { 0 } };

		// Leave a reserve so the volume never hits 0 bytes (which hangs the OS, corrupts open files, and purges
		// System Restore points on the system drive). Bigger reserve on the system volume.
		long reserve = disk.IsSystem ? (1L << 30) : (64L << 20);
		long cap = Math.Max(0, free - reserve);
		if (cap <= 0) { MessageBox.Show(string.Format(L("MbNoFreeWipe"), letter), L("MbWipeFreeTitle"), MessageBoxButton.OK, MessageBoxImage.Information); return; } // too little free to wipe while keeping a reserve
		// Filling free space purges shadow copies on ANY volume that has them — System Protection and File History can
		// both be enabled on a DATA drive. Gating this warning on IsSystem made it unreachable exactly where the user
		// is least likely to expect losing their Previous Versions. Warn always, with wording true for each case.
		string confirmBody = string.Format(L("MbWipeFreeConfirm"), letter, FormatBytes(free), fills.Length)
			+ "\n\n" + L(disk.IsSystem ? "WipeVssWarn" : "WipeVssWarnAny");
		if (MessageBox.Show(confirmBody, L("MbWipeFreeTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Information, MessageBoxResult.Cancel) != MessageBoxResult.OK)
			return;

		// The letter was read before the menu and the confirmation. Fill files are written to whatever volume holds it NOW, with a size worked out for this one.
		if (!await VerifyTargetDiskUnchangedAsync(disk)) return;
		if ((await PartitionIdentityAsync(letter))?.Disk != disk.Number) { MessageBox.Show(L("MbDiskChanged"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Warning); return; }

		bool failed = false;
		try
		{
			// _progressFixedTotal tells UpdateProgressStats the total is REAL and must not be inflated by the clone-only
			// "we're at 97% but not done" heuristic — without it the wipe's bar froze at ~97% for the last stretch and
			// the ETA counted upward instead of down.
			stopRequested = false; isPaused = false; _progressFullRange = true; _progressFixedTotal = true; PauseButton.Content = L("BtnPause");
			progressTotalGiB = Math.Max(1.0, cap / 1073741824.0 * Math.Max(1, fills.Length));
			progressDoneGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
			operationStopwatch.Restart(); operationTimer.Start();
			SetBusy(busy: true, string.Format(L("BzWipeFree"), letter));
			ProgressBar.Value = 0.0;
			await Task.Run(() => WipeFreeSpaceCore(letter, fills, cap));
			operationTimer.Stop(); operationStopwatch.Stop();
			progressDoneGiB = progressTotalGiB; UpdateProgressStats();
			SetBusy(busy: false); NotifyOperationDone(true);   // a Stop is sorted out inside, for every caller
			await RefreshDisksAsync();
			// Honesty: on flash the app already warned that overwriting free space does NOT reliably erase old data
			// (wear-levelling keeps copies the OS can't reach). Claiming "can no longer be recovered" here retracted
			// that warning — and the last message is the one the user remembers. Also these were the only strings in
			// the flow that bypassed L(), so it ended in English for everyone.
			MessageBox.Show(stopRequested
				? string.Format(L("MbWipeFreeStopped"), letter)
				: string.Format(L(DetectWipeMedia(disk) == WipeMedia.Hdd ? "MbWipeFreeDoneHdd" : "MbWipeFreeDoneFlash"), letter),
				L("MbWipeFreeTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
		}
		catch (Exception ex) { failed = true; NotifyOperationDone(false); ShowError(L("ErrFreeWipe"), ex); }
		finally { operationTimer.Stop(); operationStopwatch.Stop(); _progressNoEta = true; if (failed) UpdateProgressStats(); _progressNoEta = false; _progressFullRange = false; _progressFixedTotal = false; SetBusy(busy: false); } // refresh BEFORE clearing the flags — clearing first jumps a failed run's bar forward
	}

	[System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle h, uint ctl, ref ushort inB, uint inS, IntPtr outB, uint outS, out uint ret, IntPtr ovl);

	// The name of the temporary fill directory a free-space wipe creates at a volume root. Kept in one place so the
	// startup sweep can find and remove one that a crash / kill / power loss left behind.
	private const string WipeFillDirName = "__driveforge_freespace__";

	// NTFS propagates the "compressed" attribute from a directory onto every file created inside it. On a volume with
	// compression enabled (the "Compress this drive to save disk space" checkbox), our all-zero fill files would be
	// stored compressed — and NTFS keeps an all-zero compression unit as a sparse hole, allocating ZERO clusters. The
	// wipe would then "write" its whole cap at memory speed, free space would never drop, not one deleted file would
	// be overwritten, and we would still tell the user the data is gone. Clear compression on the fill directory so
	// the fills are written for real.
	private static void TryDisableCompression(string dir)
	{
		try
		{
			const uint FSCTL_SET_COMPRESSION = 0x9C040;
			const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000; // required to open a DIRECTORY handle
			using var h = CreateFile(dir, 0xC0000000u /* GENERIC_READ | GENERIC_WRITE */, 0x3u, IntPtr.Zero, 3u /* OPEN_EXISTING */, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
			if (h.IsInvalid) return;
			ushort fmt = 0; // COMPRESSION_FORMAT_NONE
			DeviceIoControl(h, FSCTL_SET_COMPRESSION, ref fmt, sizeof(ushort), IntPtr.Zero, 0, out _, IntPtr.Zero);
		}
		catch { }
	}

	/// <summary>True when the folder still passes compression on to the files made in it: zeros written there would be kept as holes.</summary>
	private static bool FillFolderIsCompressed(string dir)
	{
		try { return (File.GetAttributes(dir) & FileAttributes.Compressed) != 0; }
		catch { return false; }
	}

	// Removes a fill directory stranded by a crash / kill / power loss during a previous wipe. The cleanup in
	// WipeFreeSpaceCore runs on a thread-pool thread, so process death skips it and can leave hundreds of GB behind
	// with nothing to ever reclaim them. Best-effort, fire-and-forget at startup; the folder name is ours alone.
	// Set while a free-space wipe is filling a drive, so the startup sweep of a SECOND instance can tell a stranded
	// folder from one that is being written right now. Cross-process: the app is NOT single-instance (no mutex), and
	// a second instance's sweep would otherwise delete a live wipe's fill files — silently gutting the wipe while it
	// still reported "free space overwritten".
	// One marker PER PROCESS: a single shared file was deleted by whichever instance finished first, which told a later start-up that a wipe still running was a stray.
	private static readonly string WipeActiveMarker = Path.Combine(Path.GetTempPath(), "driveforge-wipe-active-" + Environment.ProcessId + ".lock");

	private static void SweepStrandedWipeFiles()
	{
		try
		{
			// A wipe is running (this or another instance) — its fill files are NOT strays. Leave them alone.
			try { if (Directory.GetFiles(Path.GetTempPath(), "driveforge-wipe-active*.lock").Any(m => (DateTime.UtcNow - File.GetLastWriteTimeUtc(m)).TotalMinutes < 10)) return; } catch { return; }
			foreach (var d in DriveInfo.GetDrives())
			{
				try
				{
					if (!d.IsReady || (d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable)) continue;
					string dir = Path.Combine(d.RootDirectory.FullName, WipeFillDirName);
					RemoveFillFolder(dir);   // only the wipe's own fill files; a folder holding anything else stays
				}
				catch { }
			}
		}
		catch { }
	}

	private void WipeFreeSpaceCore(char letter, int[] fills, long capBytes)
	{
		string dir = letter + ":\\" + WipeFillDirName;
		int bufSize = 4 * 1024 * 1024;
		byte[] b = new byte[bufSize];
		using var rng = System.Security.Cryptography.RandomNumberGenerator.Create();
		long acc = 0;
		// A folder of this name that is already there is either an earlier run's leftovers (its fill files are
		// removed) or somebody's own folder (the wipe refuses, before writing or deleting anything of theirs).
		if (Directory.Exists(dir))
		{
			RemoveFillFolder(dir);
			if (Directory.Exists(dir))
				throw new UserFacingException(string.Format(L("FillFolderExists"), WipeFillDirName));
		}
		try
		{
			foreach (int fill in (fills.Length == 0 ? new[] { 0 } : fills))
			{
				if (stopRequested) break;
				Directory.CreateDirectory(dir);
				TryDisableCompression(dir); // else zeros compress to nothing and the "wipe" allocates no clusters at all
				if (FillFolderIsCompressed(dir)) throw new UserFacingException(L("WipeCompressionStuck"));   // said, not claimed: nothing would be overwritten
				// Tell any other instance's startup sweep that these fill files are LIVE, not strays. Timestamped and
				// refreshed below, so a crashed run's marker goes stale (10 min) instead of blocking the sweep forever.
				try { File.WriteAllText(WipeActiveMarker, letter.ToString()); } catch { }
				if (fill == 0) Array.Clear(b, 0, b.Length);
				int idx = 0;
				long passWritten = 0; // stop this pass at capBytes so we never fill the volume to 0 free
				try
				{
					while (!stopRequested && (capBytes <= 0 || passWritten < capBytes))
					{
						using var fs = new FileStream(Path.Combine(dir, $"fs{idx:D5}.tmp"), FileMode.CreateNew, FileAccess.Write, FileShare.None, bufSize);
						long fileMax = 1L << 30, fw = 0; // 1 GiB per file
						while (fw < fileMax && !stopRequested && (capBytes <= 0 || passWritten < capBytes))
						{
							while (isPaused && !stopRequested) System.Threading.Thread.Sleep(150);
							if (stopRequested) break;   // Stop pressed during the pause ends the pass: it must not write one more block
							if (fill == 2) rng.GetBytes(b);
							fs.Write(b, 0, b.Length);
							fw += b.Length; acc += b.Length; passWritten += b.Length; Volatile.Write(ref _progressDoneBytes, acc);
							// Keep the live-wipe marker fresh (cheap: once per 1 GiB file boundary is enough).
							if (fw >= fileMax) { try { File.SetLastWriteTimeUtc(WipeActiveMarker, DateTime.UtcNow); } catch { } }
						}
						fs.Flush(flushToDisk: true);
						idx++;
					}
				}
				catch (IOException ex)
					{
						// Only a genuine "disk full" means the pass actually finished overwriting the free space.
						int code = ex.HResult & 0xFFFF; // ERROR_DISK_FULL=0x70, ERROR_HANDLE_DISK_FULL=0x27
						if (code != 0x70 && code != 0x27) throw; // real I/O error → surface it, don't claim success
					}
				RemoveFillFolder(dir);
			}
		}
		finally
		{
			RemoveFillFolder(dir);
			try { if (File.Exists(WipeActiveMarker)) File.Delete(WipeActiveMarker); } catch { }
		}
	}

}
