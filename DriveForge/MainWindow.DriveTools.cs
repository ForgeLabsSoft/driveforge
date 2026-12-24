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
	// Read-only surface test: reads every sector of the selected disk to find bad / unreadable blocks. Detects
	// a failing drive that still reports "healthy". Writes nothing — safe to run on any disk, including the system one.
	private async void SurfaceTest_Click(object sender, RoutedEventArgs e)
	{
		if (isBusy || _toolOpStarting) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		// Arm the guard for the WHOLE pre-write window. This handler CHECKED _toolOpStarting but never set it, so the
		// guard was inert: the confirm dialogs below pump the message loop, and the adjacent always-enabled tool
		// buttons could start a second operation on the same disk. Cleared in the outer finally.
		_toolOpStarting = true;
		try
		{
		var disk = (DiagDiskBox?.SelectedItem ?? DiskBox?.SelectedItem) as DiskItem;
		if (disk == null) { MessageBox.Show(L("Mb039"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (!IsAdministrator()) { MessageBox.Show(L("Mb040"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (MessageBox.Show(string.Format(L("MbSurfaceConfirm"), disk.Number, disk.FriendlyName, FormatBytes(disk.Size)),
				L("MbSurfaceTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK)
			return;

		try
		{
			stopRequested = false; isPaused = false; bitLockerEncrypting = false;
			// When the size is known the total is REAL, so it must not be inflated by the clone-only "near completion"
			// heuristic in UpdateProgressStats (which rewrites the total x1.12 at 97% and would freeze the bar there) — the
			// other full-range ops (free-space wipe, deep scan, resume scan) all set _progressFixedTotal for that reason.
			// But when the size is UNKNOWN (empty card reader, uninitialised disk) there is no real total to fix: pinning a
			// fake 1 GiB total would peg the bar at a false 100% within seconds, contradicting the "coverage could not be
			// verified" verdict — so run indeterminate instead. Both flags cleared in the finally so they can't leak.
			bool sizeKnown = disk.Size > 0;
			_progressFullRange = true; _progressFixedTotal = sizeKnown; PauseButton.Content = L("BtnPause");
			progressTotalGiB = Math.Max(1.0, disk.Size / 1073741824.0);
			progressDoneGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
			operationStopwatch.Restart(); operationTimer.Start();
			if (ToolStopButton != null) ToolStopButton.IsEnabled = true;
			SetBusy(busy: true, string.Format(L("BzSurface"), disk.Number));
			ProgressBar.Value = 0.0;
			ProgressBar.IsIndeterminate = !sizeKnown;   // no known total -> no meaningful percentage; SetBusy(false) resets this

			var res = await Task.Run(() => RunSurfaceScanCore(disk));
			operationTimer.Stop(); operationStopwatch.Stop();
			double secs = Math.Max(0.001, operationStopwatch.Elapsed.TotalSeconds);
			double avgMb = res.readBytes / 1048576.0 / secs;
			// The scan stops early on a 0-byte read. That is usually just the end of the device, but it is ALSO how a dying
			// USB/SD controller behaves when it stops responding — so a scan that covered 0.5% of the drive must never be
			// reported as "no bad blocks, the surface looks healthy". Compare what was actually read against the disk size.
			// A disk whose size we don't know (empty card-reader slot, uninitialised disk) gives us nothing to compare
			// against, so coverage is UNVERIFIABLE — that must not count as "fully covered" either.
			bool covered = SurfaceFullyRead(res.readBytes, disk.Size);   // every whole sector, not "within 8 MiB": an unread tail is unread
			string coverageNote = disk.Size > 0
				? string.Format(L("SfCoverage"), FormatBytes(res.readBytes), FormatBytes(disk.Size), (res.readBytes * 100.0 / disk.Size).ToString("F1"))
				: string.Format(L("SfCoverageNoSize"), FormatBytes(res.readBytes));
			// Don't slam the bar to 100% for a scan that ended early — a full bar was itself part of the false
			// "the whole drive was checked" impression. This MUST run before SetBusy(false): UpdateProgressStats only
			// moves ProgressBar.Value while isBusy is true, so doing it afterwards would silently do nothing.
			ProgressBar.IsIndeterminate = false;
			// covered -> full; known-size partial -> the true fraction; unknown size -> 0 (there is no meaningful fraction).
			// The unknown case MUST be 0, not readBytes/fakeTotal: progressTotalGiB was floored to 1 GiB, so any real bytes
			// read would drive UpdateProgressStats' byte block back up and re-fill the bar we just zeroed.
			progressDoneGiB = covered ? progressTotalGiB
				: sizeKnown ? Math.Min(progressTotalGiB, res.readBytes / 1073741824.0)
				: 0.0;
			// Set the bar BEFORE the update call: UpdateProgressStats writes the percent label from the value it sampled
			// at entry, so without this the label would lag a tick and read 97% on a finished scan. A scan with no verified
			// coverage (partial, or unknown size) must NOT end on a full bar — that was itself the false-"all checked" cue.
			if (covered) ProgressBar.Value = 100.0;
			else if (!sizeKnown) ProgressBar.Value = 0.0;
			// This call renders the FINAL state of a scan that has ended, and the block below snapshots the line it
			// produces and restores it after SetBusy(false) blanks the row. Without the flag, a scan stopped part-way
			// left a real "Remaining" behind — computed from an honest partial percentage and a real read speed — and
			// that frozen countdown then stayed on screen next to a dialog saying the scan had stopped.
			_progressNoEta = true;
			UpdateProgressStats();
			_progressNoEta = false;
			// SetBusy(false) blanks the whole row when the user pressed Stop — which would throw away the honest
			// end-state just computed above, including the case this method goes out of its way to get right: a Stop
			// landing on the very LAST block still leaves a fully covered, clean scan, and the dialog says so. Snapshot
			// the three widgets and put them back, so the row agrees with the verdict the user is reading.
			double endBar = ProgressBar.Value;
			string endPercent = ProgressPercentText?.Text ?? "";
			string endStats = ProgressStatsText?.Text ?? "";
			SetBusy(busy: false);
			if (stopRequested)
			{
				ProgressBar.Value = endBar;
				if (ProgressPercentText != null) ProgressPercentText.Text = endPercent;
				if (ProgressStatsText != null) ProgressStatsText.Text = endStats;
				// The scan is over and has published its verdict — drop the sticky flag, or the SECOND
				// SetBusy(false) in this method's own finally (and any later one, e.g. a device-change refresh)
				// re-runs the stop-reset and blanks the row again the moment the dialog is dismissed.
				stopRequested = false;
			}
			// Match the chime to the verdict: a Stop on the very last block still leaves a covered, clean scan.
			NotifyOperationDone(res.bad == 0 && covered);

			// Distinguish "the USER cancelled" from "the drive stopped answering". Both leave the scan short, but blaming
			// the hardware for a deliberate Stop is a false alarm on a perfectly healthy drive.
			// Every one of these was typed in English, under a confirmation, a progress row and an error message
			// that are all translated. A drive that may be dying has to say so in the language the window is in.
			string verdict = res.bad > 0
				? string.Format(L("SfBad"), res.bad, FormatBytes(res.badBytes))
				: covered
					? string.Format(L("SfClean"), coverageNote, avgMb.ToString("F0"))
					: res.stopped
						? L("SfStoppedHead") + "\n\n" + string.Format(L("SfStoppedBody"), coverageNote, avgMb.ToString("F0"))
						: disk.Size <= 0
							? string.Format(L("SfNoSize"), coverageNote, avgMb.ToString("F0"))
							: string.Format(L("SfPartial"), coverageNote, avgMb.ToString("F0"));
			if (res.stopped && res.bad > 0) verdict = L("SfStoppedHead") + "\n\n" + verdict;
			ToolRecommendationDetailText.Text = verdict.Replace("\n", " ");
			SetToolOutput($"Surface test — Disk {disk.Number} ({disk.FriendlyName})\r\nRead: {FormatBytes(res.readBytes)} of {FormatBytes(disk.Size)}\r\nAverage read: {avgMb:F0} MB/s\r\nBad blocks: {res.bad}" +
				(res.detail.Length > 0 ? "\r\nFirst bad regions:\r\n" + res.detail : ""));
			MessageBox.Show(verdict, L("MbSurfaceTitle"), MessageBoxButton.OK,
				(res.bad > 0 || (!covered && !res.stopped && disk.Size > 0)) ? MessageBoxImage.Warning : MessageBoxImage.Information);
		}
		// The STOPPED ending already suppresses its countdown (_progressNoEta above); the failed one never did,
		// so a scan that died kept a partial bar and a live ETA. There is no verdict to preserve here, so clear it.
		catch (Exception ex)
		{
			operationTimer.Stop(); operationStopwatch.Stop();
			ResetProgressWidgets();
			StatusText.Text = L("SxReady");
			NotifyOperationDone(false); ShowError(L("ErrSurface"), ex);
		}
		finally
		{
			// Must clear BOTH: leaking _progressFixedTotal=true into a later clone/install would disable the inflation
			// heuristic those operations rely on.
			_progressFullRange = false; _progressFixedTotal = false; operationTimer.Stop(); operationStopwatch.Stop();
			if (ToolStopButton != null) ToolStopButton.IsEnabled = false;
			SetBusy(busy: false);
		}
		}
		finally { _toolOpStarting = false; }
	}

	/// <summary>Whether a surface scan read the disk to its end: every whole 512-byte sector of a disk of known size. The old test forgave the last 8 MiB, so a disk that returned nothing at all (8 MiB or less) and a disk whose tail would not read both came out clean.</summary>
	internal static bool SurfaceFullyRead(long readBytes, long diskSize) => diskSize > 0 && readBytes >= diskSize - diskSize % 512;

	private (long readBytes, int bad, long badBytes, bool stopped, string detail) RunSurfaceScanCore(DiskItem disk)
	{
		using var h = CreateFile($"\\\\.\\PhysicalDrive{disk.Number}", GenericRead, 0x3u, IntPtr.Zero, 3u, 0u, IntPtr.Zero);
		if (h.IsInvalid) throw new UserFacingIoException(L("ErrOpenDiskRead"));
		using var fs = new FileStream(h, FileAccess.Read);
		int block = 8 * 1024 * 1024;
		byte[] buf = new byte[block];
		long total = disk.Size > 0 ? disk.Size : long.MaxValue;
		long pos = 0, readBytes = 0, badBytes = 0;
		int bad = 0;
		int readFail = 0;   // consecutive read exceptions — bails out of an unknown-size (long.MaxValue) scan of an empty/not-ready device
		var regions = new List<string>();
		while (pos < total && !stopRequested)
		{
			while (isPaused && !stopRequested) System.Threading.Thread.Sleep(150);
			if (stopRequested) break;   // Stop pressed while paused must not let one more block be written or read
			long remain = total - pos;
			int want = (int)Math.Min(block, remain);
			want -= want % 512;
			if (want <= 0) break;
			try
			{
				fs.Seek(pos, SeekOrigin.Begin);
				int got = 0;
				while (got < want) { int r = fs.Read(buf, got, want - got); if (r <= 0) break; got += r; }
				readBytes += got;
				// A 0-byte read means we're past the physical end of the device — stop. This also bounds the loop when
				// the disk misreports its size as <= 0 (empty card-reader slot / uninitialized disk), where `total` was
				// set to long.MaxValue and every read would otherwise be counted as a fake bad region forever.
				if (got == 0)
				{
					// On a disk of KNOWN size, "nothing came back" before its end is a region that would not read, not the end of the device.
					if (disk.Size > 0) { bad++; badBytes += want; if (regions.Count < 50) regions.Add("  at " + FormatBytes(pos)); }
					break;
				}
				readFail = 0;
				// A short read in the MIDDLE of the disk is an unreadable region, not the benign tail.
				if (got < want && (disk.Size > 0 || pos + want < total))
				{
					bad++; badBytes += want - got;
					if (regions.Count < 50) regions.Add("  at " + FormatBytes(pos));
				}
			}
			catch
			{
				bad++; badBytes += want;
				if (regions.Count < 50) regions.Add("  at " + FormatBytes(pos));
				// On an unknown-size device (total == long.MaxValue) an empty slot / not-ready reader makes EVERY read
				// throw, which would otherwise invent bad blocks forever against the fake huge total. Bail after a run of
				// consecutive failures so it stops instead of reporting endless bad regions.
				if (disk.Size <= 0 && ++readFail >= 8) break;
				// A KNOWN size is not proof the device can answer: a controller that reports an absurd size and fails every read would otherwise run
				// billions of failing blocks. Thousands in a row (tens of GiB) is a dead drive, not a bad area; the failures already counted stand.
				if (disk.Size > 0 && ++readFail >= 4096) break;
			}
			pos += want;
			Volatile.Write(ref _progressDoneBytes, pos);
		}
		return (readBytes, bad, badBytes, stopRequested, string.Join("\r\n", regions));
	}

	// Verify a drive's REAL capacity by writing self-identifying test data across the free space and reading
	// it back — detects counterfeit USB drives that report a larger size than they physically have.
	private async void CapacityTest_Click(object sender, RoutedEventArgs e)
	{
		if (isBusy || _toolOpStarting) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		// The identity checks below await, and the busy state is only raised after them: arm the guard for that whole window so a second click cannot start another run on the same disk.
		_toolOpStarting = true;
		try
		{
		if (!(DiskBox.SelectedItem is DiskItem disk)) { MessageBox.Show(L("Mb027"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (disk.IsSystem) { MessageBox.Show(L("Mb028"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Hand); return; }
		char letter = disk.DriveLetters.Select(char.ToUpperInvariant).FirstOrDefault(l => l >= 'A' && l <= 'Z');
		if (letter == '\0') { MessageBox.Show(L("Mb029"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }

		long free;
		try { free = new DriveInfo(letter + ":").AvailableFreeSpace; } catch { free = 0; }
		free -= free % 4096; // page align
		if (free < 16L * 1024 * 1024) { MessageBox.Show(L("Mb030"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }

		// The letter can be handed to another disk while the confirmation is open: remember which partition it was now, compare after.
		PartitionIdentity? pinnedVolume = await PartitionIdentityAsync(letter);
		if (MessageBox.Show(string.Format(L("MbCapacityConfirm"), disk.FriendlyName, letter, FormatBytes(disk.Size), FormatBytes(free)),
				L("MbCapacityTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Information, MessageBoxResult.Cancel) != MessageBoxResult.OK)
			return;

		string dir = letter + ":\\__driveforge_captest__";
		{
			PartitionIdentity? nowVolume = await PartitionIdentityAsync(letter);
			if (pinnedVolume == null || nowVolume == null || !nowVolume.Value.Equals(pinnedVolume.Value) || nowVolume.Value.Disk != disk.Number || !await VerifyTargetDiskUnchangedAsync(disk))
			{ MessageBox.Show(string.Format(L("PtIdentityChanged"), letter), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
		}
		// A folder with this name that is not ours (or a junction to another volume) is never written into or deleted.
		if ((Directory.Exists(dir) || File.Exists(dir)) && !ClearLeftoverCapacityFolder(dir)) return;
		bool ownsDir = false, busyOn = false;
		async Task CleanUpAsync()
		{
			if (!ownsDir) return;
			ownsDir = false;
			// Only if the letter still means the partition that was tested: a disk inserted meanwhile may have a folder of this name.
			PartitionIdentity? still = await PartitionIdentityAsync(letter);
			if (pinnedVolume == null || still == null || !still.Value.Equals(pinnedVolume.Value)) { Log("Capacity test: " + dir + " was left alone because " + letter + ": is no longer the tested partition."); return; }
			try { if (Directory.Exists(dir)) RemoveCapacityTestFiles(dir); }
			catch (Exception ex) { Log("WARNING: the capacity test files in " + dir + " could not be removed (" + ex.Message + "). Delete that folder yourself to get the space back."); }
		}
		try
		{
			stopRequested = false; isPaused = false; bitLockerEncrypting = false;
			// _progressFixedTotal: the target is the measured free space (written once, read back once) — a real total,
			// not a projection. Without it the clone-only inflation heuristic pushed the ceiling 12% ahead at 97%, so
			// the completion update below stalled the bar at ~89% forever.
			_progressFullRange = true; _progressFixedTotal = true; PauseButton.Content = L("BtnPause");
			progressTotalGiB = Math.Max(1.0, free / 1073741824.0 * 2.0); // write + read
			_capacityPassGiB = free / 1073741824.0;
			progressDoneGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
			operationStopwatch.Restart(); operationTimer.Start();
			busyOn = true;
			SetBusy(busy: true, string.Format(L("BzCapacity"), letter));
			ProgressBar.Value = 0.0;
			ownsDir = true;   // the folder did not exist a moment ago: from here on it is ours to fill and to remove
			var (written, verifiedOk, fake) = await Task.Run(() => RunCapacityTestCore(dir, free));
			operationTimer.Stop(); operationStopwatch.Stop();
			bool wasStopped = stopRequested;
			if (!wasStopped) { progressDoneGiB = progressTotalGiB; UpdateProgressStats(); }   // a stopped test did not reach the end
			await CleanUpAsync();   // BEFORE the busy state is released and before any dialog: nothing may start on top of it, and the disk cannot be swapped meanwhile
			SetBusy(busy: false); busyOn = false;
			NotifyOperationDone(!fake && !wasStopped);

			// The test can only write what the file system hands it, which is the FREE space - so on a drive
			// with files on it, most of the claimed capacity is never touched. Saying "the capacity is real"
			// then retracts the caveat the confirmation had just made ("for a complete check, run it on an
			// empty drive"), and the last message is the one that is remembered. This is the one tool whose
			// whole purpose is catching a drive that lies about its size; it must not round its own coverage
			// up. 90% leaves room for file-system overhead on an otherwise empty drive.
			// The decision lives in CapacityAssessment (tested without a window): coverage, not the bare read-back, picks the sentence.
			CapacityVerdict capacity = CapacityAssessment.Evaluate(stopRequested, fake, verifiedOk, disk.Size);
			bool wholeDrive = capacity == CapacityVerdict.Genuine;
			string verdict = capacity switch
			{
				CapacityVerdict.Stopped => L("CapStopped"),
				CapacityVerdict.Fake => string.Format(L("CapFake"), FormatBytes(verifiedOk), FormatBytes(written), FormatBytes(disk.Size)),
				CapacityVerdict.Genuine => string.Format(L("CapGenuine"), FormatBytes(verifiedOk)),
				_ => string.Format(L("CapGenuinePartial"), FormatBytes(verifiedOk), FormatBytes(disk.Size)),
			};
			ToolRecommendationDetailText.Text = verdict.Replace("\n", " ");
			SetToolOutput($"Capacity test on {letter}: — claimed {FormatBytes(disk.Size)}\r\nWritten: {FormatBytes(written)}\r\nVerified OK: {FormatBytes(verifiedOk)}\r\nResult: {(stopRequested ? "STOPPED" : fake ? "FAKE/FAULTY" : wholeDrive ? "GENUINE" : "NO FAULT FOUND IN THE TESTED PART (PARTIAL TEST)")}");
			MessageBox.Show(verdict, L("MbCapacityTitle"), MessageBoxButton.OK, fake ? MessageBoxImage.Warning : MessageBoxImage.Information);
		}
		// Unlike the wipe and shred flows, this bar says nothing about the drive once the run has failed: it
		// measures a write-then-read pass against free space, and the finally below deletes the very directory it
		// was measuring. So clear the row rather than keep a percentage that now refers to nothing - and do it
		// here, before the modal, so the elapsed time it leaves is the test's own.
		catch (Exception ex)
		{
			operationTimer.Stop(); operationStopwatch.Stop();
			ResetProgressWidgets();
			StatusText.Text = L("SxReady");
			NotifyOperationDone(false); ShowError(L("ErrCapacity"), ex);
		}
		finally
		{
			operationTimer.Stop(); operationStopwatch.Stop();
			_progressFullRange = false; _progressFixedTotal = false; // clear BOTH — must not leak into a later clone/install
			_capacityPassGiB = 0.0;
			await CleanUpAsync();
			if (busyOn) SetBusy(busy: false);
		}
		}
		finally { _toolOpStarting = false; }
	}

	// A capacity test that was cut short (a crash, a power cut) leaves its test files on the drive, filling it, and the next test refuses to
	// start on top of them. When the folder holds nothing but files with the names this test gives its own, the person is asked whether to
	// remove them; anything else in that folder is not ours and is left alone, as before. True = the way is clear.
	internal static bool IsLeftoverCapacityFolder(string dir)
	{
		try
		{
			var folder = new DirectoryInfo(dir);
			if (!folder.Exists || folder.Attributes.HasFlag(FileAttributes.ReparsePoint) || folder.GetDirectories().Length > 0) return false;
			return folder.GetFiles().All(f => !f.Attributes.HasFlag(FileAttributes.ReparsePoint) && System.Text.RegularExpressions.Regex.IsMatch(f.Name, @"^cap\d{5}\.bin$"));
		}
		catch { return false; }
	}

	// Removes the test's own files (cap00000.bin ...) and then the folder, but never anything else: a program that dropped a file in here
	// meanwhile keeps it, because the folder is removed only if it is empty by then (a plain, non-recursive delete). The match is on the
	// names the test gives its files, checked again here, so a confirmation given a moment ago cannot cover a folder that was swapped.
	internal static void RemoveCapacityTestFiles(string dir)
	{
		var folder = new DirectoryInfo(dir);
		if (!folder.Exists || folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
		foreach (var f in folder.GetFiles())
			if (!f.Attributes.HasFlag(FileAttributes.ReparsePoint) && System.Text.RegularExpressions.Regex.IsMatch(f.Name, @"^cap\d{5}\.bin$")) f.Delete();
		folder.Delete();   // throws when something else is inside: the folder stays, and so does that something
	}

	private bool ClearLeftoverCapacityFolder(string dir)
	{
		if (File.Exists(dir) || !IsLeftoverCapacityFolder(dir))
		{ MessageBox.Show(string.Format(L("CapDirExists"), dir), L("MbCapacityTitle"), MessageBoxButton.OK, MessageBoxImage.Warning); return false; }
		var files = new DirectoryInfo(dir).GetFiles();
		if (MessageBox.Show(string.Format(L("CapLeftoverAsk"), dir, files.Length, FormatBytes(files.Sum(f => f.Length))), L("MbCapacityTitle"),
				MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return false;
		try { RemoveCapacityTestFiles(dir); return true; }
		catch (Exception ex) { ShowError(string.Format(L("CapDirExists"), dir), ex); return false; }
	}

	// One page of the capacity test: 512 words from a xorshift sequence seeded by the page's own index, so no two pages are equal and every
	// byte of a page is checked on the way back.
	internal static void CapacityPageFill(byte[] buffer, int offset, long pageIndex)
	{
		var w = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(buffer.AsSpan(offset, 4096));
		ulong x = (((ulong)pageIndex * 0x9E3779B97F4A7C15UL) ^ 0xD1B54A32D192ED03UL) | 1UL;
		for (int i = 0; i < w.Length; i++) { x ^= x << 13; x ^= x >> 7; x ^= x << 17; w[i] = x; }
	}

	internal static bool CapacityPageIsIntact(byte[] buffer, int offset, long pageIndex)
	{
		var w = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(buffer.AsSpan(offset, 4096));
		ulong x = (((ulong)pageIndex * 0x9E3779B97F4A7C15UL) ^ 0xD1B54A32D192ED03UL) | 1UL;
		for (int i = 0; i < w.Length; i++) { x ^= x << 13; x ^= x >> 7; x ^= x << 17; if (w[i] != x) return false; }
		return true;
	}

	// Writes self-identifying pages (each 4 KiB page stamped with its page number) to fill the free space,
	// then reads back and verifies. First mismatch = real capacity boundary (fake drives wrap around).
	private (long written, long verifiedOk, bool fake) RunCapacityTestCore(string dir, long target)
	{
		const int page = 4096;
		int buf = 4 * 1024 * 1024; // 4 MiB (multiple of page) — faster write/read
		long fileSize = 1L * 1024 * 1024 * 1024; // 1 GiB per file
		byte[] b = new byte[buf];
		Directory.CreateDirectory(dir);
		// Round the target DOWN to a whole page so every cap file (except one that a real disk-full truncates) is a whole
		// number of sectors — the NO_BUFFERING read-back below reads whole pages only.
		target = target / page * page;

		// Every byte of the page is derived from its index, not just its first eight: a device that keeps the start of each page and garbles the
		// rest would otherwise pass with about 0.2% of what was written actually compared.
		void Stamp(long baseOff, int len) { for (int o = 0; o < len; o += page) CapacityPageFill(b, o, (baseOff + o) / page); }

		long globalOffset = 0;
		int fileIdx = 0;
		bool writeFailed = false;
		bool flushFailed = false;      // the device would not commit what it was given
		bool fileSystemFull = false;   // the write stopped because the volume really ran out of room, not because the drive refused data
		bool unverifiable = false;     // a test file could not be opened or read back: that is a failure of the test, not a pass
		try
		{
			long remaining = target;
			while (remaining > 0 && !stopRequested)
			{
				long thisFile = Math.Min(fileSize, remaining);
				using var fs = new FileStream(Path.Combine(dir, $"cap{fileIdx:D5}.bin"), FileMode.Create, FileAccess.Write, FileShare.None, buf);
				long fw = 0;
				try
				{
					while (fw < thisFile && !stopRequested)
					{
						while (isPaused && !stopRequested) System.Threading.Thread.Sleep(200);
						if (stopRequested) break;   // Stop pressed while paused must not let one more block be written or read
						int toW = (int)Math.Min(buf, thisFile - fw);
						Stamp(globalOffset, toW);
						fs.Write(b, 0, toW);
						fw += toW; globalOffset += toW; remaining -= toW;
						Volatile.Write(ref _progressDoneBytes, globalOffset);
					}
				}
				finally { try { fs.Flush(true); } catch { flushFailed = true; } }   // force to the DEVICE even if a write threw (disk full) — otherwise a genuine but truncated last file's tail stays dirty-in-cache and the NO_BUFFERING read-back below reads stale sectors and false-flags FAKE
				fileIdx++;
			}
		}
		catch (IOException)
		{
			writeFailed = true;   // the drive refused data before the free space it reported; verify what we wrote
			// If the FILE SYSTEM itself is now out of room, the space went to something else (another program, a sync client) and the drive
			// did nothing wrong. A counterfeit refuses data while the file system still believes there is plenty.
			try { fileSystemFull = FreeBytesAt(dir) < (64L << 20); } catch { }
		}

		long written = globalOffset;
		// The file system said `target` bytes were free and the drive refused data well short of that. A genuine drive
		// takes what it reported (give or take file-system overhead); one that stops at its real size while claiming
		// far more is the counterfeit this test exists to catch, so the early stop is a verdict, not a "real boundary".
		bool stoppedShort = writeFailed && !fileSystemFull && !stopRequested && written < target - Math.Max(256L * 1024 * 1024, target / 100);
		long verified = 0;
		// Read the cap files back with FILE_FLAG_NO_BUFFERING so the bytes come from the ACTUAL flash, not the FS cache —
		// a counterfeit drive that reports more capacity than it has would otherwise serve the just-written data from RAM
		// and pass. One sector-aligned buffer, reused across files; whole pages only.
		byte[] rbRaw = new byte[buf + page];
		var rbGc = System.Runtime.InteropServices.GCHandle.Alloc(rbRaw, System.Runtime.InteropServices.GCHandleType.Pinned);
		try
		{
			long rbBase = rbGc.AddrOfPinnedObject().ToInt64();
			long rbAligned = (rbBase + page - 1) & ~((long)page - 1);
			int rbOff = (int)(rbAligned - rbBase);
			IntPtr rbPtr = new IntPtr(rbAligned);
			// The files THIS run wrote, by name: no directory listing to hold in memory or sort, and a leftover cap file from an earlier run is not mistaken for one.
			foreach (int capIdx in Enumerable.Range(0, fileIdx + 1))
			{
				if (stopRequested) break;
				string f = Path.Combine(dir, $"cap{capIdx:D5}.bin");
				// A file this run wrote and that is gone cannot vouch for its share: it makes the verdict unverifiable. Only the LAST index may legitimately be
				// missing (the run ended exactly at a file boundary, so that file was never started).
				if (!File.Exists(f)) { if (capIdx < fileIdx || written > (long)fileIdx * fileSize) unverifiable = true; continue; }
				// The global offset where THIS file's data begins — derived from its index in the name (cap{N:D5}) times the
				// fixed 1 GiB file size, NOT a running counter. So a file we can't open/read (an AV/indexer lock, a transient
				// error) can't shift the expected stamps of the FOLLOWING files and cause a FALSE "fake" verdict on a genuine
				// drive. (Every full file is exactly fileSize; only the last can be shorter, and it starts at N*fileSize too.)
				string nm = Path.GetFileNameWithoutExtension(f);
				long fileStart = (nm.Length > 3 && long.TryParse(nm.Substring(3), out long fileNo) ? fileNo : 0) * fileSize;
				long len; try { len = new FileInfo(f).Length; } catch { unverifiable = true; continue; }
				using SafeFileHandle fh = CreateFile(f, GenericRead, 0x1u /*FILE_SHARE_READ*/, IntPtr.Zero, 3u /*OPEN_EXISTING*/, FileFlagNoBuffering, IntPtr.Zero);
				if (fh.IsInvalid) { unverifiable = true; continue; }
				long fpos = 0;
				while (fpos < len && !stopRequested)
				{
					while (isPaused && !stopRequested) System.Threading.Thread.Sleep(200);
					if (stopRequested) break;   // Stop pressed while paused must not let one more block be written or read
					int readLen = (int)Math.Min((long)buf, len - fpos) / page * page;   // whole pages only (a sub-page tail from a truncated file has no complete stamp)
					if (readLen <= 0) break;
					if (!SetFilePointerEx(fh, fpos, out _, 0 /*FILE_BEGIN*/)) { unverifiable = true; break; }
					uint got;
					if (!ReadFile(fh, rbPtr, (uint)readLen, out got, IntPtr.Zero)) got = 0;
					int usable = (int)Math.Min((long)got, (long)readLen);
					for (int o = 0; o + page <= usable; o += page)
						if (!CapacityPageIsIntact(rbRaw, rbOff + o, (fileStart + fpos + o) / page))
							return (written, fileStart + fpos + o, true); // stamp mismatch → fake/faulty
					if (usable < readLen)   // the device could not read complete pages the file holds -> past a counterfeit's real capacity / faulty
						return (written, fileStart + fpos + (usable / page) * page, true);
					verified += usable; fpos += usable;
					Volatile.Write(ref _progressDoneBytes, written + verified);
				}
			}
		}
		finally { rbGc.Free(); }
		// Nothing could be verified, a file would not read back, or the device refused to commit its writes: none of that is a clean result.
		bool faulty = (flushFailed && !writeFailed) || (!stopRequested && (unverifiable || (writeFailed && verified == 0)));
		return (written, verified, stoppedShort || faulty);
	}

	// "Test boot": spin up a throw-away Hyper-V VM that boots straight from the selected physical drive so the
	// user can SEE it boot, without rebooting their own PC. The disk is taken offline for the duration (required
	// for a Hyper-V pass-through disk) and put back online when the test is cleaned up. Nothing here installs or
	// formats anything — it just boots the drive in a VM. Requires Hyper-V.
	private const string TestBootVmName = "DriveForge-BootTest";

	private async void TestBoot_Click(object sender, RoutedEventArgs e)
	{
		if (isBusy || _toolOpStarting) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (!(DiskBox.SelectedItem is DiskItem disk)) { MessageBox.Show(L("Mb027"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (disk.IsSystem) { MessageBox.Show(L("Mb031"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Hand); return; }
		if (!IsAdministrator()) { MessageBox.Show(L("Mb032"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		// Hold the reentrancy guard across the WHOLE flow: SetBusy(true) is not reached until after the Hyper-V probe
		// await + firmware menu + confirm, and this op takes the disk OFFLINE and boots an OS from it, so a concurrent
		// destructive tool starting in that window must be blocked (mirrors _startInProgress for StartButton).
		_toolOpStarting = true;
		try
		{
			// Hyper-V must be installed (cmdlets present).
			bool hyperV = false;
			try
			{
				string probe = await RunProcessCaptureAsync("powershell.exe",
					"-NoProfile -Command \"if (Get-Command New-VM -ErrorAction SilentlyContinue) { 'OK' }\"");
				hyperV = probe.Contains("OK");
			}
			catch { hyperV = false; }
			if (!hyperV)
			{
				if (MessageBox.Show(L("MbHyperV"),
						L("MbHyperVTitle"), MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
				{
					try { Process.Start(new ProcessStartInfo(ResolveSystemTool("optionalfeatures.exe")) { UseShellExecute = true }); } catch { }
				}
				return;
			}

			int? fw = ShowActionMenu(L("MbTestBootTitle"),
				string.Format(L("AmTestBootPrompt"), disk.Number, disk.FriendlyName),
				new[]
				{
					L("AmFwUefi"),
					L("AmFwBios")
				},
				new[] { 0xE768, 0xEC58 }, null, 0);
			if (fw == null) return;
			bool uefi = fw.Value == 0;

			if (MessageBox.Show(string.Format(L("MbBootTestConfirm"), disk.Number, disk.FriendlyName, FormatBytes(disk.Size), (uefi ? "UEFI" : "Legacy BIOS")),
					L("MbTestBootTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Information, MessageBoxResult.Cancel) != MessageBoxResult.OK)
				return;

			// This offlines the disk on the host and boots an OS from it (the guest WRITES to it). Re-confirm the disk
			// number still maps to the same physical disk before touching it — every other raw-disk op does this, and the
			// disks can renumber during the probe/menu/confirm above (isBusy was false the whole time).
			if (!await VerifyTargetDiskUnchangedAsync(disk)) return;
			// Breadcrumb so a crash/kill/power-loss before the finally re-onlines the disk can be recovered at next launch.
			WriteTestBootOfflineMarker(disk);

			string startScript =
				"$ErrorActionPreference='Stop'\r\n" +
				"$vm='" + TestBootVmName + "'\r\n" +
				"$n=" + disk.Number + "\r\n" +
				"Get-VM -Name $vm -ErrorAction SilentlyContinue | ForEach-Object { Stop-VM -VM $_ -TurnOff -Force -ErrorAction SilentlyContinue; Remove-VM -VM $_ -Force -ErrorAction SilentlyContinue }\r\n" +
				"Set-Disk -Number $n -IsOffline $true\r\n" +
				"New-VM -Name $vm -MemoryStartupBytes 2GB -Generation " + (uefi ? "2" : "1") + " | Out-Null\r\n" +
				"Set-VM -Name $vm -AutomaticCheckpointsEnabled $false -ErrorAction SilentlyContinue\r\n" +
				"Add-VMHardDiskDrive -VMName $vm -DiskNumber $n\r\n" +
				(uefi
					? "Set-VMFirmware -VMName $vm -EnableSecureBoot Off\r\n$hd = Get-VMHardDiskDrive -VMName $vm\r\nSet-VMFirmware -VMName $vm -FirstBootDevice $hd\r\n"
					: "") +
				"Start-VM -Name $vm\r\n";

			bool started = false;
			try
			{
				SetBusy(busy: true, string.Format(L("BzBootVm"), disk.Number));
				Log($"Test boot: creating {(uefi ? "UEFI" : "BIOS")} VM for disk {disk.Number}");
				var res = await RunPowerShellScriptAsync(startScript);
				if (res.ExitCode != 0)
					throw new InvalidOperationException(res.Output);
				started = true;

				// Open the VM console so the user can watch it boot. The whole feature is VISUAL, so if the console can't
				// open (Hyper-V PowerShell present but the GUI tools / vmconnect.exe not installed) do NOT claim a window
				// opened — tell the user to connect via Hyper-V Manager instead.
				bool consoleOpened = false;
				try
				{
					Process.Start(new ProcessStartInfo(ResolveSystemTool("vmconnect.exe"), "localhost \"" + TestBootVmName + "\"") { UseShellExecute = true });
					consoleOpened = true;
				}
				catch { /* console is optional; the VM still runs */ }

				SetBusy(busy: false);
				MessageBox.Show(L(consoleOpened ? "MbVmRunning" : "MbVmRunningNoConsole"),
					L("MbTestBootTitle"), MessageBoxButton.OK, consoleOpened ? MessageBoxImage.Information : MessageBoxImage.Warning);
			}
			catch (Exception ex)
			{
				SetBusy(busy: false);
				ShowError(L("ErrTestBoot"), ex);
			}
			finally
			{
				// Always tear down: stop + delete the VM and bring the disk back online, whether it started or not.
				bool stillSame = false;   // the disk is brought back online BY NUMBER, so only while the number is shown to be this disk's
				try
				{
					SetBusy(busy: true, L("BzCleanVm"));
					stillSame = await VerifyTargetDiskUnchangedAsync(disk, silent: true);
					var cleanup = await RunPowerShellScriptAsync(
						// $ErrorActionPreference='Stop' so a FAILED Set-Disk -IsOffline $false (disk held by a stuck VM, a
						// CIM error) is TERMINATING -> non-zero exit -> the warning below fires. Without it the re-online
						// failure is non-terminating, powershell exits 0, and the disk is left silently offline.
						"$ErrorActionPreference='Stop'\r\n" +
						"$vm='" + TestBootVmName + "'\r\n" +
						"Get-VM -Name $vm -ErrorAction SilentlyContinue | ForEach-Object { Stop-VM -VM $_ -TurnOff -Force -ErrorAction SilentlyContinue; Remove-VM -VM $_ -Force -ErrorAction SilentlyContinue }\r\n" +
						(stillSame ? "Set-Disk -Number " + disk.Number + " -IsOffline $false\r\n" : ""));
					// If bringing the disk back online failed, the user must know — otherwise it silently vanishes from Explorer.
					if (!stillSame) Log("Test-boot cleanup: Disk " + disk.Number + " is not the disk that was test-booted any more, so it was not brought online; the recovery marker is kept.");
					else if (cleanup.ExitCode != 0)
					{
						Log("Test-boot cleanup returned " + cleanup.ExitCode + ": " + cleanup.Output);
						MessageBox.Show(string.Format(L("MbBootTestOfflineWarn"), disk.Number),
							L("MbTestBootTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
					}
					else
					{
						ClearTestBootOfflineMarker();   // re-online confirmed — the crash-recovery breadcrumb is no longer needed
					}
				}
				catch (Exception cex)
				{
					// The cleanup script itself threw (powershell launch / temp write / await fault) — the disk is still
					// offline. Try once more to re-online it, and warn the user so it doesn't silently vanish.
					Log("Test-boot cleanup error: " + cex.Message);
					if (stillSame) { try { await RunPowerShellScriptAsync("$ErrorActionPreference='SilentlyContinue'\r\nSet-Disk -Number " + disk.Number + " -IsOffline $false\r\n"); } catch { } }
					MessageBox.Show(string.Format(L("MbBootTestOfflineWarn"), disk.Number),
						L("MbTestBootTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
				}
				SetBusy(busy: false);
				if (started) { try { await RefreshDisksAsync(); } catch { } }
			}
		}
		finally { _toolOpStarting = false; }
	}

	private static string TestBootMarkerPath =>
		Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DriveForge", "testboot-offline.txt");

	// Records (disk number | serial) before Test-boot takes the disk offline, so a crash/kill before the re-online can
	// be reconciled at the next launch. Best-effort.
	private void WriteTestBootOfflineMarker(DiskItem disk)
	{
		try
		{
			string p = TestBootMarkerPath;
			Directory.CreateDirectory(Path.GetDirectoryName(p)!);
			File.WriteAllText(p, disk.Number + "|" + (disk.Serial ?? "").Trim());
		}
		catch { }
	}

	private void ClearTestBootOfflineMarker() { try { File.Delete(TestBootMarkerPath); } catch { } }

	// At startup: if a previous Test-boot was interrupted before it could re-online the disk, remove any stranded
	// boot-test VM and bring that disk back online (prefer matching by serial — numbers can change). Best-effort.
	private async Task RecoverStrandedTestBootDiskAsync()
	{
		bool keepMarker = false;
		try
		{
			string p = TestBootMarkerPath;
			if (!File.Exists(p)) return;
			string content = "";
			try { content = BoundedText.Read(p, 64 << 10).Trim(); } catch { }
			var parts = content.Split('|');
			string num = parts.Length > 0 ? parts[0].Trim() : "";
			string serial = parts.Length > 1 ? parts[1].Trim() : "";
			// The serial is the identity: a disk NUMBER can name a different drive after a replug, so it is used only when no serial was recorded.
			string match = serial.Length > 0
				? "Get-Disk | Where-Object { $_.SerialNumber.Trim() -eq '" + serial.Replace("'", "''") + "' }"
				: int.TryParse(num, out _) ? "Get-Disk -Number " + num : "";
			string script = "$ErrorActionPreference='SilentlyContinue'\r\n" +
				"$vm='" + TestBootVmName + "'\r\n" +
				"Get-VM -Name $vm | ForEach-Object { Stop-VM -VM $_ -TurnOff -Force; Remove-VM -VM $_ -Force }\r\n" +
				(match.Length > 0 ? OnlineAndVerifyScript(match, readOnlyToo: false) : "exit 0\r\n");
			var res = await RunPowerShellScriptAsync(script);
			if (res.ExitCode != 0 && res.ExitCode != 2) { keepMarker = true; Log("WARNING: a disk left offline by an interrupted Test-boot could not be brought back online (exit " + res.ExitCode + "); it will be tried again at the next start."); }
			else if (res.ExitCode == 2) Log("The disk recorded by an interrupted Test-boot is not connected; nothing to bring back online.");
			else Log("Recovered a disk left offline by a previous, interrupted Test-boot.");
		}
		catch (Exception ex) { keepMarker = true; Log("Test-boot startup recovery error: " + ex.Message); }
		finally { if (!keepMarker) ClearTestBootOfflineMarker(); }
	}

	private static string ImageWriteMarkerPath =>
		Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DriveForge", "imagewrite-offline.txt");

	// Records (disk number | device path) before the raw image write takes the disk offline. The PATH is what
	// recovery actually uses; the number is kept only as a fallback for a drive that exposes no path.
	// Best-effort: a breadcrumb that cannot be written must not stop a write the user asked for.
	private void WriteImageOfflineMarker(DiskItem disk)
	{
		try
		{
			string p = ImageWriteMarkerPath;
			Directory.CreateDirectory(Path.GetDirectoryName(p)!);
			File.WriteAllText(p, disk.Number + "|" + (disk.DevicePath ?? "").Trim());
		}
		catch { }
	}

	private void ClearImageOfflineMarker() { try { File.Delete(ImageWriteMarkerPath); } catch { } }

	// At startup: if a raw image write was interrupted before it could re-online the disk, bring that disk back.
	// Matched by DEVICE PATH first. After an interrupted multi-drive run the recorded NUMBER can point at a
	// completely different drive, and onlining an innocent disk while leaving the stranded one hidden is worse
	// than doing nothing. The marker is kept only while the disk is connected and still offline, so the next start tries again; a disk that
	// is not connected no longer holds it. Best-effort.
	private async Task RecoverStrandedImageWriteDiskAsync()
	{
		bool keepMarker = false;
		try
		{
			string p = ImageWriteMarkerPath;
			if (!File.Exists(p)) return;
			string content = "";
			try { content = BoundedText.Read(p, 64 << 10).Trim(); } catch { }
			var parts = content.Split('|');
			string num = parts.Length > 0 ? parts[0].Trim() : "";
			string devicePath = parts.Length > 1 ? parts[1].Trim() : "";
			// A bare disk NUMBER is not an identity: after a reboot it can name a different drive, one that is offline or read-only on purpose
			// (like a clone kept hidden to avoid a signature clash). With no device path recorded nothing is touched; the person is told.
			if (devicePath.Length == 0) { Log("A disk was left offline by an interrupted image write, but the drive could not be identified (only the number #" + num + " was recorded), so nothing was changed. Check Disk Management."); return; }
			string match = "Get-Disk | Where-Object { $_.Path -eq '" + devicePath.Replace("'", "''") + "' }";
			// Read-only as well as offline: the write clears both on the way out, so a run that died mid-way can have
			// left either set.
			var res = await RunPowerShellScriptAsync("$ErrorActionPreference='SilentlyContinue'\r\n" + OnlineAndVerifyScript(match, readOnlyToo: true));
			if (res.ExitCode != 0 && res.ExitCode != 2) { keepMarker = true; Log("WARNING: a disk left offline by an interrupted image write could not be brought back online (exit " + res.ExitCode + "); it will be tried again at the next start."); }
			else if (res.ExitCode == 2) Log("The disk recorded by an interrupted image write is not connected; nothing to bring back online.");
			else Log("Re-onlined a disk left offline by a previous, interrupted image write.");
		}
		catch (Exception ex) { keepMarker = true; Log("Image-write startup recovery error: " + ex.Message); }
		finally { if (!keepMarker) ClearImageOfflineMarker(); }
	}

	// The script half of a startup recovery: bring the disk(s) matched by `match` online (and writable when asked), then CHECK. Exit 0 = back
	// online, 2 = no such disk is connected, 3 = it is there and still offline/read-only. Without the check a refused Set-Disk (the errors
	// are silenced on purpose) would be reported as a recovery and the marker thrown away, leaving the disk hidden with nothing to retry.
	private static string OnlineAndVerifyScript(string match, bool readOnlyToo) =>
		match + " | Set-Disk -IsOffline $false\r\n" +
		(readOnlyToo ? match + " | Set-Disk -IsReadOnly $false\r\n" : "") +
		"$d = @(" + match + ")\r\n" +
		"if ($d.Count -eq 0) { exit 2 }\r\n" +
		"if (@($d | Where-Object { $_.IsOffline" + (readOnlyToo ? " -or $_.IsReadOnly" : "") + " }).Count -gt 0) { exit 3 }\r\n" +
		"exit 0\r\n";

	// Runs a small PowerShell script (written to a temp .ps1) and returns its exit code + combined output.
	private async Task<ProcessResult> RunPowerShellScriptAsync(string script)
	{
		string path = Path.Combine(ElevatedTemp.Path, $"driveforge-ps-{Guid.NewGuid():N}.ps1");
		script = "[Console]::OutputEncoding=[Text.Encoding]::UTF8\r\n" + script;   // see WithUtf8PowerShellOutput
		// UTF-8 WITH BOM: Windows PowerShell 5.1 reads a BOM-less .ps1 as ANSI, which corrupts any non-ASCII byte
		// (e.g. an em-dash) and breaks string parsing. The BOM makes 5.1 (and PowerShell 7) read it as UTF-8.
		await File.WriteAllTextAsync(path, script, new UTF8Encoding(true));
		try
		{
			return await RunProcessInternalAsync("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -File " + QuoteArgument(path));
		}
		finally
		{
			try { File.Delete(path); } catch { }
		}
	}

	// ---------- Export this PC to a bootable VHDX (Hyper-V Gen 2 / UEFI) ----------
	// Produces a single self-contained bootable .vhdx (GPT: ESP + MSR + Windows, with an internal BCD) that a
	// Hyper-V Generation 2 VM boots directly. Reuses the clone machinery: VSS snapshot -> wimlib capture/apply ->
	// portable-registry post-processing (which flips the inbox storage drivers, incl. the Hyper-V synthetic
	// vmbus/storvsc, to boot-start so the guest doesn't bugcheck 0x7B) -> bcdboot /f UEFI into the VHDX's own ESP.
	// The host PC is never modified; the whole capture runs off a read-only VSS snapshot.
	private async void ExportVhdx_Click(object sender, RoutedEventArgs e)
	{
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (!IsAdministrator()) { MessageBox.Show(L("Mb032"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }

		// Hold the busy state across the WHOLE flow, including the confirm / save / size modals below. Those modals
		// pump the WPF Dispatcher, so without this a WM_DEVICECHANGE during them would let the passive auto-refresh
		// timer run RefreshDisksAsync and clear busy mid-export. Cleared on every early-return here and in the finally.
		SetBusy(true, L("BzExportVhdx"));

		if (MessageBox.Show(L("MbExportVhdxConfirm"), "DriveForge", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK)
		{ SetBusy(false); return; }

		var dlg = new Microsoft.Win32.SaveFileDialog
		{
			Title = L("TbExportVhdx"),
			// The file-type dropdown IS the format chooser: VHDX (Hyper-V), VHD (VirtualBox / QEMU), VMDK (VMware).
			Filter = L("FltExportVhdx"),
			DefaultExt = ".vhdx",
			AddExtension = true,
			OverwritePrompt = true,
			FileName = "DriveForge-" + Environment.MachineName + "-" + DateTime.Now.ToString("yyyyMMdd") + ".vhdx",
			InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
		};
		if (dlg.ShowDialog() != true) { SetBusy(false); return; }
		string vhdPath = dlg.FileName;
		string chosenExt = Path.GetExtension(vhdPath).ToLowerInvariant();
		if (chosenExt != ".vhdx" && chosenExt != ".vhd" && chosenExt != ".vmdk") { vhdPath = NextFreeName(vhdPath + ".vhdx"); chosenExt = ".vhdx"; }   // the overwrite prompt covered the name typed, not this one
		// Network / UNC destinations can't be built by diskpart's create vdisk — reject up front with a clear message.
		if (vhdPath.StartsWith(@"\\", StringComparison.Ordinal))
		{ MessageBox.Show(L("MbExportVhdxNoUnc"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); SetBusy(false); return; }
		if (BlockedByFat32(vhdPath, EstimateExportVhdxMaximumMb() * 1024 * 1024)) { SetBusy(false); return; }
		// A VMDK is converted from a .vhd that stays on the same drive until the conversion ends: room for both.
		if (BlockedByFreeSpace(vhdPath, GetCurrentWindowsUsedBytes() * (chosenExt == ".vmdk" ? 2 : 1))) { SetBusy(false); return; }

		// Virtual-disk size cap. The VHDX is expandable, so a bigger cap does NOT use more disk now — it only lets the
		// VM's Windows grow larger later. "Auto" = current used data + 40 GB headroom (never smaller than the data).
		// "Auto" was a bare English literal, and the prompt beside it explains the option in each language's
		// OWN word — which for eight of the seventeen is a different word (ru «Авто», tr "Otomatik", zh 自动,
		// ja 自動, hi ऑटो, id "Otomatis", ar تلقائي, uk «Авто»). So the prompt named a button that was not
		// there: the mirror of the reference sweep, in the one place [[Key]] had never reached, because a
		// chooser option is not a keyed control — it is a literal in an array. The sizes stay literal: they
		// are numbers and a unit.
		// Do not offer a size the run will silently replace. The core computes
		// Math.Max(maxMbOverride, EstimateExportVhdxMaximumMb()), so any choice under that estimate was
		// never honoured. Measured on a machine with 442.6 GB of data: "128 GB" picked from this list,
		// 483.5 GB created - read back from Get-Disk, not from the app - and nothing on screen said so.
		// The only record was a log line, which lives on the diagnostics page inside a collapsed
		// expander: a surface the person is not looking at while choosing a size.
		//
		// Dropping the impossible sizes and giving Auto its real number needs no new translated text:
		// both are a number and a unit. The prompt beside them already explains what Auto means.
		long autoMb = EstimateExportVhdxMaximumMb();
		var sizeLabels = new List<string> { L("AmExportSizeAuto") + " (" + (autoMb / 1024) + " GB)" };
		var sizeValues = new List<long> { 0 };
		foreach (long gb in new[] { 128L, 256L, 512L, 1024L })
		{
			if (gb * 1024 < autoMb) continue;
			sizeLabels.Add(gb + " GB");
			sizeValues.Add(gb * 1024);
		}
		int? sizePick = ShowChooserDialog(L("TbExportVhdx"), L("MbExportVhdxSizePrompt"), sizeLabels.ToArray(), 0);
		if (sizePick == null) { SetBusy(false); return; }
		long maxMbChoice = sizeValues[sizePick.Value];

		// NOTE: do NOT delete an existing destination file up front. The VHDX is built at a fresh-GUID WORK path and
		// only renamed onto the user's path (File.Move overwrite:true) AFTER it is complete — so a failed export can
		// never destroy the user's existing file. (The old code deleted here because diskpart used to create directly
		// at the final path; that is no longer the case.)

		// diskpart's script writer is ASCII, which corrupts any non-ASCII destination path (e.g. an accented profile
		// folder like C:\Users\Ștefan, or a typed name like Clonă.vhdx) into '?'. So build the VHDX at an ASCII-only
		// temp path on the SAME volume, then rename it to the user's chosen path at the end (File.Move is Unicode-safe;
		// same volume = instant rename). This keeps every diskpart script pure-ASCII regardless of the user's path.
		// diskpart only creates .vhd/.vhdx. For a .vmdk target, build a .vhd work file and convert it afterwards.
		string workExt = (chosenExt == ".vhdx") ? ".vhdx" : ".vhd";
		string workVhdPath = BuildAsciiWorkVhdPath(vhdPath, workExt);

		// Clear any stale Stop left over from an earlier operation in this session, exactly like every other
		// operation's entry point (e.g. the clone at ~2450). Otherwise a leftover stopRequested would make the
		// export throw "stopped" AFTER the full snapshot + multi-GB apply, discarding all the work.
		stopRequested = false;
		internalOperationStopped = false;
		// The export panel hides the whole footer; show the Stop button so a running export can be cancelled
		// (the raw engine polls stopRequested). Restore it hidden in the finally.
		StopButton.Visibility = Visibility.Visible;
		bool exportStopped = false;
		try
		{
			await ExportBootableVhdxCoreAsync(workVhdPath, vhdPath, maxMbChoice);
		}
		catch (Exception ex)
		{
			// A failed export otherwise sits at its last stage percentage (88 / 95), still captioned as an export in
			// progress, with an ETA the stats line invents from the bar alone. Deliberately no SetBusy here: the
			// core leaves busy raised so the report offer still appears, and the caller's finally lowers it.
			operationTimer.Stop(); operationStopwatch.Stop();
			ResetProgressWidgets();
			exportStopped = stopRequested;
			StatusText.Text = L(exportStopped ? "SxStopped" : "SxReady");
			ShowError(L("ErrExportVhdx"), ex);
		}
		finally
		{
			// isBusy is held true across the whole chain (core + VM offer); release it only here so a second
			// Export click can't slip in during the VM-offer's async Hyper-V probe and launch a concurrent pipeline.
			SetBusy(false);
			StopButton.Visibility = Visibility.Collapsed;
			// AFTER SetBusy, like every other flow: its stop-branch resets the stats line. Without this a stopped
			// export ended on "Ready." and "Progress: 0.0%", with nothing to say it had been stopped.
			if (exportStopped)
			{
				ProgressStatsText.Text = string.Format(L("ProgStopped"), FormatDuration(operationStopwatch.Elapsed));
				stopRequested = false;
			}
		}
	}

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern bool GetVolumePathName(string lpszFileName, System.Text.StringBuilder lpszVolumePathName, uint cchBufferLength);

	private static bool IsPureAscii(string s) { foreach (char c in s) if (c > '\x7f') return false; return true; }

	// Builds the ASCII-only WORK path for the VHDX build. Two hard constraints: (1) diskpart's script writer is ASCII,
	// so the path must contain no non-ASCII characters; (2) it must sit on the SAME PHYSICAL VOLUME as the final
	// destination, so the closing File.Move is an instant same-volume rename instead of a slow cross-volume copy that
	// could fill the wrong disk. Path.GetPathRoot is purely lexical — it returns "C:\" even when the destination folder
	// is a mount point for a different physical disk (e.g. a 2 TB HDD mounted at C:\Storage), which would put the work
	// file on the system SSD. GetVolumePathName resolves the true volume mount root; we use it when it is ASCII and fall
	// back to the drive-letter root (always ASCII) otherwise.
	// The VHD is attached as a disk NUMBER and reached through drive LETTERS, both of which Windows can hand to something else if the VHD is detached
	// during a copy that lasts hours. Before each step that writes through a letter, check the VHD is still the disk it was.
	private static void EnsureExportDiskStillAttached(string vhdPath, int expectedDisk)
	{
		int now;
		string why = "";
		// The reason is kept: swallowing it made a refused query look exactly like a disk that had gone.
		try { now = VirtDisk.GetAttachedDiskNumber(vhdPath); }
		catch (Exception ex) { now = -1; why = "\r\n\r\n" + ex.Message; }
		if (now != expectedDisk) throw new UserFacingIoException(L("ErrExportDiskMoved") + why);
	}

	// "name.ext" if free, else "name (2).ext", "name (3).ext" ...
	private static string NextFreeName(string path)
	{
		if (!File.Exists(path)) return path;
		string dir = Path.GetDirectoryName(path) ?? "", stem = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
		for (int n = 2; ; n++) { string p = Path.Combine(dir, stem + " (" + n + ")" + ext); if (!File.Exists(p)) return p; }
	}

	private static string? VolumeMountOf(string path)
	{
		try { var sb = new System.Text.StringBuilder(1024); return GetVolumePathName(path, sb, 1024) && sb.Length > 0 ? sb.ToString() : null; }
		catch { return null; }
	}

	private static string BuildAsciiWorkVhdPath(string finalPath, string workExt)
	{
		string full = Path.GetFullPath(finalPath);
		string root = Path.GetPathRoot(full) ?? @"C:\";
		string dir = VolumeMountOf(full) ?? root;   // the real volume root (handles folder mount points)
		// diskpart needs an ASCII path. A non-ASCII mount point is no reason to put the work file on the OTHER volume the drive letter
		// names (typically the system disk): refuse, so a large export cannot fill the wrong disk.
		if (!IsPureAscii(dir))
		{
			if (!string.Equals(dir, VolumeMountOf(root) ?? root, StringComparison.OrdinalIgnoreCase)) throw new UserFacingIoException(L("ErrExportWorkPath"));
			dir = root;
		}
		return Path.Combine(dir, "DriveForge-export-" + Guid.NewGuid().ToString("N") + workExt);
	}

	// vhdPath = the ASCII WORK path (all diskpart/detach ops use it); finalVhdPath = the user's chosen (possibly
	// non-ASCII) path the finished VHDX is renamed to on success.
	private async Task ExportBootableVhdxCoreAsync(string vhdPath, string finalVhdPath, long maxMbOverride = 0)
	{
		char shadowLetter = GetFreeDriveLetter();
		char espLetter = GetFreeDriveLetter(shadowLetter);
		char windowsLetter = GetFreeDriveLetter(shadowLetter, espLetter);
		string realRoot = windowsLetter + ":\\";
		string realWindowsFolder = Path.Combine(realRoot, "Windows");
		ShadowCopyInfo? shadowCopy = null;
		string? shadowDosTarget = null;
		bool attached = false;
		bool success = false;
		long efsSkipped = 0;
		long rawErrors = 0;
		long rawZeroFilled = 0;
		bool permsFailed = false;
		try
		{
			TryEnablePrivilege("SeBackupPrivilege");
			TryEnablePrivilege("SeRestorePrivilege");
			TryEnablePrivilege("SeSecurityPrivilege");            // Fast Clone reproduces SACLs
			TryEnablePrivilege("SeTakeOwnershipPrivilege");       // Fast Clone restores owners
			TryEnablePrivilege("SeCreateSymbolicLinkPrivilege");  // Fast Clone replays symlink reparse points
			SetBusy(true, L("BzExportVhdx"));
			Log("Export bootable VHDX -> " + vhdPath);

			// 1. Read-only VSS snapshot of the running Windows (consistent, open-file safe; the host is untouched).
			string systemDrive = Environment.GetEnvironmentVariable("SystemDrive") ?? "C:";
			shadowCopy = await CreateShadowCopyAsync(systemDrive);
			shadowDosTarget = GetDosDeviceTarget(shadowCopy.DeviceObject);
			MapSnapshotDrive(shadowLetter, shadowDosTarget);
			NoteLiveSnapshot(shadowCopy.Id, shadowLetter, shadowDosTarget);   // so closing the window can still undo it
			string sourceRoot = shadowLetter + ":\\";

			// 2. Create + attach an expandable VHDX, laid out GPT: ESP (FAT32) + MSR + Windows (NTFS) — self-contained.
			// User-chosen virtual size (0 = auto), but never smaller than the data + headroom so the copy always fits.
			long maxMb = Math.Max(maxMbOverride, EstimateExportVhdxMaximumMb());
			// The .vhd format (used for .vhd and the intermediate for .vmdk) is capped at 2 TB — clamp so create vdisk succeeds.
			if (!vhdPath.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase)) maxMb = Math.Min(maxMb, 2040L * 1024);
			// Set BEFORE the diskpart call: the script attaches the vdisk early, so if a later (non-noerr) command
			// fails and diskpart throws, the finally must still try to detach it. DetachVhdxAsync is harmless (and
			// caught) if the vdisk was never actually attached.
			attached = true;
			string createOut = await RunDiskpartAsync(DiskpartScript.BuildAttachBlankVhdxDiskpartScript(vhdPath, maxMb));
			// A new vdisk is RAW, and `convert gpt` refuses a disk with no partition table on some builds. Measured:
			// tolerating that leaves the disk MBR and the EFI partition below fails with 0x80070057. So the style is
			// obtained explicitly and checked before anything is created on it.
			int vhdDiskNumber;
			try { vhdDiskNumber = VirtDisk.GetAttachedDiskNumber(vhdPath); }
			catch (Exception ex)
			{
				throw new InvalidOperationException("DriveForge could not tell which disk number Windows gave the new "
					+ "virtual disk, so it stopped rather than partition the wrong one.\r\n\r\n" + ex.Message
					+ "\r\n\r\ndiskpart output:\r\n" + createOut, ex);
			}
			if (!await EnsureDiskPartitionStyleAsync(vhdDiskNumber, "GPT"))
				throw new InvalidOperationException("The new virtual disk could not be given a GPT partition table, "
					+ "which the bootable layout requires.\r\n\r\ndiskpart output:\r\n" + createOut);
			createOut += await RunDiskpartAsync(DiskpartScript.BuildLayOutBootableVhdxDiskpartScript(vhdDiskNumber, espLetter, windowsLetter));
			Log("VHDX created + attached (GPT ESP+MSR+Windows), virtual size " + (maxMb / 1024) + " GB.");
			if (!Directory.Exists(realRoot))
				throw new InvalidOperationException("The VHDX Windows partition (" + windowsLetter + ":) did not mount.\r\n\r\ndiskpart output:\r\n" + createOut);

			// Suppress NTFS 8.3 short-name creation on the target for the many-small-file apply (pure metadata overhead).
			await RunProcessAsync("fsutil.exe", $"8dot3name set {windowsLetter}: 1", allowFailure: true);

			// 3. Apply the current Windows into the VHDX with the Fast Clone (raw NTFS) engine: it reads the file table
			//    straight off the VSS snapshot (no per-file open, so antivirus never scans it and there is no slow wimlib
			//    metadata scan pass) and writes files directly to the VHDX. A poller drives the live progress bar / ETA
			//    off the VHDX partition's growing used space. Much faster than wimlib on a USB source with antivirus on.
			SetBusy(true, L("BzExportVhdx"));
			Log("Applying Windows into the VHDX (Fast Clone raw engine, antivirus-transparent). " + sourceRoot + " -> " + realRoot);
			progressDoneGiB = 0.0;
			progressPrevGiB = 0.0;
			progressTotalGiB = CopyTotalGiB();
			ProgressBar.Value = 0.0; _progressBand = (0.0, 88.0); _realByteProgress = false;   // start empty; the copy fills to 88%, registry, boot files and permissions take the rest
			progressSpeedMb = 0.0; _speedWindow.Clear();
			operationStopwatch.Restart();
			operationTimer.Start();
			RawCloneStats? rawStats = null;
			using (var rawPollCts = new CancellationTokenSource())
			{
				Task rawPoll = PollPartitionUsedSpaceAsync(realRoot, rawPollCts.Token, rawEngine: true);
				_suppressLineProgress = true;
				try { rawStats = await RawNtfsWriteCloneAsync(shadowLetter, windowsLetter, realRoot); }
				finally { _suppressLineProgress = false; rawPollCts.Cancel(); try { await rawPoll; } catch { } }
			}

			if (stopRequested || internalOperationStopped)
				throw new StoppedException(L("OpStoppedPartial"));
			if (rawStats != null && rawStats.DiskFull > 0)
				throw new UserFacingException(L("ErrOutOfSpaceTarget"));
			// The Fast Clone engine cannot read EFS-encrypted files (it has no key), so it SKIPS them. Surface the
			// count so the user is warned the VHDX is missing those files instead of silently losing them.
			efsSkipped = rawStats?.EfsSkipped ?? 0;
			if (efsSkipped > 0)
				Log($"WARNING: {efsSkipped} EFS-encrypted file(s) were skipped by the Fast Clone engine — they are NOT in the VHDX.");
			// A raw-engine copy that DROPPED files (unreadable/torn source records or target write errors -> stats.Errors)
			// produced an INCOMPLETE VHDX that may be missing arbitrary system files and may not boot. The 3-anchor copyOk
			// spot-check below cannot detect that. Mirror the portable USB-clone path (which folds rawStats.Errors into its
			// "review, not clean success" gate at ~3213): keep the file but warn the user loudly in the completion dialog —
			// and before the VM offer — instead of reporting a plain success and auto-booting an incomplete image.
			rawErrors = rawStats?.Errors ?? 0;
			if (rawErrors > 0)
				Log($"WARNING: {rawErrors} file(s) could not be copied into the VHDX (torn source records / write errors) — the VHDX is INCOMPLETE and may not boot correctly.");
			// Regions of real data that couldn't be read from the SOURCE (bad sectors / truncated run-list) and were
			// zero-filled to keep file lengths correct — the VHDX is complete in size but those bytes are lost/corrupt.
			rawZeroFilled = rawStats != null ? rawStats.RunShortfalls + rawStats.ReadShortfalls : 0;
			if (rawZeroFilled > 0)
				Log($"WARNING: {rawZeroFilled} region(s) could not be read from the source and were zero-filled — the source drive may have bad sectors; the VHDX is not byte-faithful.");
			bool copyOk = File.Exists(Path.Combine(realWindowsFolder, "System32", "winload.efi"))
				&& File.Exists(Path.Combine(realWindowsFolder, "System32", "config", "SYSTEM"))
				&& Directory.Exists(Path.Combine(realRoot, "Users"));
			if (!copyOk)
				throw new InvalidOperationException("The Windows apply did not produce a complete root inside the VHDX.");

			// The copy poller caps below 100% because the source's reported "used" includes pagefile/hiberfil/temp/
			// caches that are EXCLUDED from the copy — so drive the bar up through the finalization steps to reach 100%.
			// The raw-copy poller maps progress through a partial write-band (never 100%), so set the bar explicitly
			// through the finalization steps (UpdateProgressStats' advance-only guard keeps these higher values).
			ProgressBar.Value = 88.0;

			// 4. Portable-registry post-processing: mark the image as a portable OS and force the inbox storage drivers
			//    (incl. the Hyper-V synthetic vmbus/storvsc) to boot-start, so the guest boots on the VM's virtual
			//    controller instead of bugchecking INACCESSIBLE_BOOT_DEVICE (0x7B). Same pass the portable USB clone uses.
			SetBusy(true, L("BzExportVhdx"));
			EnsureExportDiskStillAttached(vhdPath, vhdDiskNumber);   // a letter is only a name: if the VHD went away, it may now be another volume
			string regOut = await ApplyPortableRegistrySettingsToRealCloneAsync(realWindowsFolder,
				// This panel collapses the whole left column, so neither option is on screen here.
				BypassRequirementsWanted, BypassAccountWanted,
				portableMode: true);
			if (regOut.Contains("FAILED", StringComparison.OrdinalIgnoreCase))
				throw new InvalidOperationException("Portable registry preparation failed:\r\n" + regOut);

			// 5. First-boot answer file (keep every device install, skip the OOBE hardware re-detect prompts).
			WritePortableUnattend(realWindowsFolder);

			// 6. Make the VHDX self-bootable: write the UEFI boot files + BCD into the VHDX's OWN ESP.
			ProgressBar.Value = 95.0;
			Log("Making the VHDX bootable (UEFI). bcdboot -> ESP " + espLetter + ":");
			EnsureExportDiskStillAttached(vhdPath, vhdDiskNumber);
			string bcdOut = await RunBcdbootAsync(realWindowsFolder, espLetter, "UEFI");
			EnsureUefiRemovableFallback(espLetter);
			if (!File.Exists(espLetter + ":\\EFI\\Microsoft\\Boot\\bootmgfw.efi"))
				throw new InvalidOperationException("bcdboot did not write the UEFI boot files to the VHDX ESP.\r\n" + bcdOut);

			// 7. Fast Clone engine: apply owners/ACLs LAST — after registry + bcdboot — so a restrictive source ACL on
			//    the hive/config files can't block those steps. The snapshot is still mapped (released in the finally).
			SetBusy(true, L("BzExportVhdx"));
			if (stopRequested || internalOperationStopped)
				throw new StoppedException(L("OpStoppedPartial"));   // Stop is honoured through the finishing steps too, not only the copy
			EnsureExportDiskStillAttached(vhdPath, vhdDiskNumber);
			try { await RawNtfsApplySecurityAsync(shadowLetter, realRoot); }
			catch (Exception secEx)
			{
				permsFailed = true;   // the image is delivered, but the completion dialog says its owners and permissions are not the original ones
				Log("WARNING: Fast Clone permission pass failed: " + secEx.Message + " (the VHDX boots, but file owners and permissions may differ from the source).");
			}
			if (stopRequested || internalOperationStopped)
				throw new StoppedException(L("OpStoppedPartial"));
			// The total was only ever an estimate - the used space of C: - and the engine skips the pagefile, the
			// hibernation file and the temp tree, so it ran high (measured: 418.7 GiB estimated, 219.7 GiB written).
			// The poller has been measuring the real used space inside the image all along, and the copy has now
			// stopped, so that measurement is simply the better number. Pin the TOTAL to it rather than overwriting
			// it with the guess, and the finished line reports the size that was actually written.
			double measuredGiB = progressDoneGiB;
			if (measuredGiB > 0.5) progressTotalGiB = measuredGiB;   // a plausible measurement wins
			else progressDoneGiB = progressTotalGiB;                 // nothing was measured: keep the old behaviour
			ProgressBar.Value = 100.0;                                              // finished — show a full bar
			if (ProgressPercentText != null) ProgressPercentText.Text = "100%";
			success = true;                     // a complete, bootable VHDX was produced — keep the file
		}
		finally
		{
			operationTimer.Stop();
			operationStopwatch.Stop();
			UpdateProgressStats();
			// Detach the VHDX FIRST (flushes the file, frees the esp/windows letters), then release the snapshot.
			if (attached)
			{
				try { await DetachVhdxAsync(vhdPath); }
				catch (Exception dex) { Log("WARNING: could not detach the VHDX cleanly: " + dex.Message); }
			}
			// On failure/cancel the .vhdx is an incomplete, non-bootable multi-GB orphan (and diskpart already
			// detached it above), so delete it — otherwise failed attempts pile up and can fill the disk. Only the
			// fully-built VHDX (success) is kept for the VM.
			if (!success)
			{
				try { File.Delete(vhdPath); Log("Deleted the incomplete VHDX: " + vhdPath); }
				catch (Exception delEx) { Log("Note: could not delete the incomplete VHDX '" + vhdPath + "': " + delEx.Message); }
			}
			if (!string.IsNullOrWhiteSpace(shadowDosTarget)) UnmapSnapshotDrive(shadowLetter, shadowDosTarget);
			if (shadowCopy != null) await DeleteShadowCopyAsync(shadowCopy.Id);
			ClearLiveSnapshot();   // this finally did the work; nothing is left for the close path to undo
			// NOTE: SetBusy(false) is deliberately NOT called here. isBusy must stay true through the Hyper-V VM
			// offer below (which awaits an out-of-process PowerShell probe) so the "if (isBusy) return" guard keeps
			// blocking a second Export click. The caller (ExportVhdx_Click) clears busy in its own finally.
		}

		// Success (an exception above would have propagated past the finally, skipping this). Deliver in the user's
		// chosen format: .vhdx/.vhd = rename the ASCII work file to the user's (possibly non-ASCII) path (the disk is
		// already detached; File.Move is Unicode-safe, same volume => instant); .vmdk = convert the work .vhd.
		var (readyPath, finalExt) = await DeliverExportAsync(vhdPath, finalVhdPath, rawErrors + efsSkipped + (permsFailed ? 1 : 0), rawZeroFilled);   // skipped files or lost permissions: not a replacement for an earlier good copy
		Log("Bootable virtual disk ready: " + readyPath);
		if (finalExt == ".vhdx")
		{
			await MaybeCreateHyperVGen2VmAsync(readyPath, efsSkipped, rawErrors, rawZeroFilled, permsFailed);   // only VHDX gets the Hyper-V Gen 2 auto-VM offer
		}
		else
		{
			string efsNote = (rawErrors > 0 ? string.Format(L("MbExportFilesSkipped"), rawErrors) : "")
				+ (rawZeroFilled > 0 ? string.Format(L("MbRawZeroFilled"), rawZeroFilled) : "")
				+ (efsSkipped > 0 ? string.Format(L("MbExportVhdxEfsWarn"), efsSkipped) : "")
				+ (permsFailed ? L("MbExportPermsWarn") : "");
			bool warn = rawErrors > 0 || rawZeroFilled > 0 || efsSkipped > 0 || permsFailed;
			MessageBox.Show(string.Format(L("MbExportOtherDone"), readyPath) + efsNote, "DriveForge", MessageBoxButton.OK, warn ? MessageBoxImage.Warning : MessageBoxImage.Information);
		}
	}

	// Offers to spin up a persistent Hyper-V Generation 2 VM from the freshly-built VHDX. If Hyper-V is not
	// installed, just tells the user how to attach the VHDX themselves. The VHDX is already complete either way.
	// Puts the finished work file where the person asked, in the format they asked for. An export that is known to be incomplete never
	// replaces a file already at that path. Returns where it ended up and the chosen extension.
	private async Task<(string ReadyPath, string FinalExt)> DeliverExportAsync(string vhdPath, string finalVhdPath, long rawErrors, long rawZeroFilled)
	{
		// An export that dropped files or zero-filled unreadable regions must never replace an intact earlier copy at the same path: the
		// person confirmed overwriting a backup, not swapping a good one for a damaged one. It is saved beside it under a name that says so.
		if ((rawErrors > 0 || rawZeroFilled > 0) && File.Exists(finalVhdPath))
		{
			string dir = Path.GetDirectoryName(finalVhdPath) ?? "", stem = Path.GetFileNameWithoutExtension(finalVhdPath), ext = Path.GetExtension(finalVhdPath);
			string alt = Path.Combine(dir, stem + " (incomplete)" + ext);
			for (int n = 2; File.Exists(alt); n++) alt = Path.Combine(dir, stem + " (incomplete " + n + ")" + ext);
			Log("WARNING: this export is incomplete, so the existing file was left untouched and the new one was saved as " + alt);
			finalVhdPath = alt;
		}
		string finalExt = Path.GetExtension(finalVhdPath).ToLowerInvariant();
		string readyPath = finalVhdPath;
		if (finalExt == ".vmdk")
		{
			SetBusy(true, L("BzExportVhdx"));
			Log("Converting the VHD to a VMware VMDK...");
			if (await ConvertVhdToVmdkAsync(vhdPath, finalVhdPath)) TryDeleteFile(vhdPath);
			else
			{
				// No qemu-img: keep the .vhd, but deliver it at the user's chosen name/location — NOT the GUID work
				// path at the volume root (which they'd never find). VMware can import a .vhd directly, or they can
				// install qemu and re-run to get a true .vmdk.
				// Never clobber a pre-existing unrelated .vhd here: the SaveFileDialog's OverwritePrompt only validated the
				// .vmdk name the user typed, NOT this derived .vhd path. Pick a free name so an earlier export at the same
				// base name is preserved, and move with overwrite:false as a belt-and-suspenders guard.
				string keptVhd = Path.ChangeExtension(finalVhdPath, ".vhd");
				for (int n = 1; File.Exists(keptVhd); n++)
					keptVhd = Path.Combine(Path.GetDirectoryName(finalVhdPath) ?? "", Path.GetFileNameWithoutExtension(finalVhdPath) + " (" + n + ").vhd");
				try { File.Move(vhdPath, keptVhd, overwrite: false); readyPath = keptVhd; }
				catch (Exception mvEx) { readyPath = vhdPath; Log("Could not move the .vhd to '" + keptVhd + "': " + mvEx.Message + " — it remains at " + vhdPath); }
				Log("No VMDK converter (qemu-img) found — kept a .vhd instead: " + readyPath + " (VMware can import it, or install qemu and re-run).");
			}
		}
		else
		{
			try { File.Move(vhdPath, finalVhdPath, overwrite: true); }
			catch (Exception mvEx) { Log("WARNING: could not rename to '" + finalVhdPath + "': " + mvEx.Message + " — it remains at " + vhdPath); readyPath = vhdPath; }
		}
		return (readyPath, finalExt);
	}

	private async Task MaybeCreateHyperVGen2VmAsync(string vhdPath, long efsSkipped = 0, long rawErrors = 0, long rawZeroFilled = 0, bool permsFailed = false)
	{
		// Warn the user so missing/corrupt data isn't a silent surprise: rawErrors = files the Fast Clone engine could NOT
		// copy (torn source records / write errors -> INCOMPLETE); rawZeroFilled = regions unreadable from the source and
		// zero-filled (bad sectors -> not byte-faithful); efsSkipped = EFS-encrypted files it can't read. Each note carries
		// a leading blank line, so they stack cleanly after any message and show BEFORE the VM offer.
		string efsNote = (rawErrors > 0 ? string.Format(L("MbExportFilesSkipped"), rawErrors) : "")
			+ (rawZeroFilled > 0 ? string.Format(L("MbRawZeroFilled"), rawZeroFilled) : "")
			+ (efsSkipped > 0 ? string.Format(L("MbExportVhdxEfsWarn"), efsSkipped) : "")
			+ (permsFailed ? L("MbExportPermsWarn") : "");
		bool warn = rawErrors > 0 || rawZeroFilled > 0 || efsSkipped > 0 || permsFailed;
		bool hyperV = false;
		try
		{
			string probe = await RunProcessCaptureAsync("powershell.exe",
				"-NoProfile -Command \"if (Get-Command New-VM -ErrorAction SilentlyContinue) { 'OK' }\"");
			hyperV = probe.Contains("OK");
		}
		catch { hyperV = false; }

		if (!hyperV || MessageBox.Show(string.Format(L("MbExportVhdxVmOffer"), vhdPath) + efsNote, "DriveForge",
				MessageBoxButton.YesNo, warn ? MessageBoxImage.Warning : MessageBoxImage.Question) != MessageBoxResult.Yes)
		{
			MessageBox.Show(string.Format(L("MbExportVhdxDone"), vhdPath) + efsNote, "DriveForge", MessageBoxButton.OK, warn ? MessageBoxImage.Warning : MessageBoxImage.Information);
			return;
		}

		string vmName = "DriveForge " + Path.GetFileNameWithoutExtension(vhdPath);
		string vmNameEsc = vmName.Replace("'", "''");
		string vhdEsc = vhdPath.Replace("'", "''");
		string script =
			"$ErrorActionPreference='Stop'\r\n" +
			"$vm='" + vmNameEsc + "'\r\n" +
			"if (Get-VM -Name ([System.Management.Automation.WildcardPattern]::Escape($vm)) -ErrorAction SilentlyContinue) { throw \"A virtual machine named '$vm' already exists - remove it or rename the VHDX.\" }\r\n" +
			"$v = New-VM -Name $vm -Generation 2 -MemoryStartupBytes 4GB -VHDPath '" + vhdEsc + "'\r\n" +
			"Set-VM -VM $v -AutomaticCheckpointsEnabled $false -ErrorAction SilentlyContinue\r\n" +
			"Set-VMProcessor -VM $v -Count 2 -ErrorAction SilentlyContinue\r\n" +
			"Set-VMMemory -VM $v -DynamicMemoryEnabled $true -MinimumBytes 2GB -MaximumBytes 8GB -ErrorAction SilentlyContinue\r\n" +
			"Set-VMFirmware -VM $v -EnableSecureBoot Off\r\n" +
			"$hd = $v | Get-VMHardDiskDrive\r\n" +
			"Set-VMFirmware -VM $v -FirstBootDevice $hd\r\n" +
			"Start-VM -VM $v\r\n";
		// isBusy is already held true by the caller for the whole export chain, so the async PowerShell calls
		// below can't be re-entered by a second Export click. Busy is released in ExportVhdx_Click's finally.
		try
		{
			var res = await RunPowerShellScriptAsync(script);
			if (res.ExitCode != 0)
			{
				MessageBox.Show(string.Format(L("MbExportVhdxDone"), vhdPath) + efsNote + "\r\n\r\n(" + res.Output.Trim() + ")",
					"DriveForge", MessageBoxButton.OK, MessageBoxImage.Warning);
				return;
			}
			try { Process.Start(new ProcessStartInfo(ResolveSystemTool("vmconnect.exe"), "localhost \"" + vmName + "\"") { UseShellExecute = true }); } catch { }
			MessageBox.Show(string.Format(L("MbExportVhdxVmDone"), vmName, vhdPath) + efsNote, "DriveForge", MessageBoxButton.OK, warn ? MessageBoxImage.Warning : MessageBoxImage.Information);
		}
		catch (Exception ex)
		{
			MessageBox.Show(string.Format(L("MbExportVhdxDone"), vhdPath) + efsNote + "\r\n\r\n(" + ex.Message + ")",
				"DriveForge", MessageBoxButton.OK, MessageBoxImage.Warning);
		}
	}

	// Converts the just-built .vhd to a VMware .vmdk using qemu-img if it is installed (the clean, standard tool).
	// Not bundled — if qemu-img isn't found the caller keeps the .vhd (VMware can import a VHD, or the user installs qemu).
	private async Task<bool> ConvertVhdToVmdkAsync(string vhdPath, string vmdkPath)
	{
		// Probe FIRST — never touch the user's existing destination unless we can actually produce a replacement.
		string? qemu = FindExternalTool("qemu-img.exe", new[] { @"C:\Program Files\qemu", @"C:\Program Files (x86)\qemu" });
		if (qemu == null) { Log("qemu-img not found (PATH or C:\\Program Files\\qemu) — cannot produce a .vmdk."); return false; }
		// Convert to an ASCII temp path on the same volume, then move onto the destination ONLY after a verified
		// convert — so a missing qemu-img / failed convert can never destroy an existing .vmdk at vmdkPath.
		string tmpVmdk = BuildAsciiWorkVhdPath(vmdkPath, ".vmdk");   // on the destination's own volume, not the lexical drive root
		try
		{
			// monolithicSparse = a single growable .vmdk that VMware Workstation/Player opens directly.
			string args = "convert -O vmdk -o subformat=monolithicSparse " + QuoteArgument(vhdPath) + " " + QuoteArgument(tmpVmdk);
			string outp = await RunProcessCaptureAsync(qemu, args);
			if (!string.IsNullOrWhiteSpace(outp)) Log("qemu-img: " + outp.Trim());
			if (File.Exists(tmpVmdk) && new FileInfo(tmpVmdk).Length > 0 && HasVmdkMagic(tmpVmdk))
			{
				File.Move(tmpVmdk, vmdkPath, overwrite: true);   // replace the destination only now that a valid .vmdk exists
				return true;
			}
			return false;
		}
		catch (Exception ex) { Log("qemu-img convert failed: " + ex.Message); return false; }
		finally { try { if (File.Exists(tmpVmdk)) File.Delete(tmpVmdk); } catch { } }
	}

	// A monolithic sparse VMDK starts with the bytes "KDMV". A non-empty file without them is not a disk image, whatever a tool left behind.
	private static bool HasVmdkMagic(string path)
	{
		try
		{
			using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			var head = new byte[4];
			return fs.Read(head, 0, 4) == 4 && head[0] == (byte)'K' && head[1] == (byte)'D' && head[2] == (byte)'M' && head[3] == (byte)'V';
		}
		catch { return false; }
	}

	// True for a folder only an administrator can put files into. DriveForge runs elevated, so an .exe picked up from
	// a folder anyone can write to (a user's own PATH entry, or C:\qemu, which any account may create) would be run
	// with administrator rights on behalf of whoever put it there.
	private static bool IsAdminOnlyFolder(string dir)
	{
		string full;
		try { full = Path.GetFullPath(dir).TrimEnd('\\') + "\\"; } catch { return false; }
		foreach (var special in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
		{
			string root = Environment.GetFolderPath(special);
			if (root.Length > 0 && full.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return true;
		}
		return false;
	}

	// A folder's NAME says where it is, not who can write to it: C:\Windows\Temp, or any folder an installer left under Program Files with
	// loose permissions, passes the prefix test and is open to every standard user. So the tool counts as trusted only when the folder and
	// the file are inside an admin-only root AND neither one grants write, delete or permission rights to Everyone, Authenticated Users
	// or Users, with links resolved first so a shortcut cannot point out of the trusted place.
	internal static bool IsTrustedToolFile(string file)
	{
		try
		{
			string real = File.ResolveLinkTarget(file, true)?.FullName ?? file;
			string? dir = Path.GetDirectoryName(real);
			if (dir == null || !IsAdminOnlyFolder(dir)) return false;
			FileSystemInfo folder = new DirectoryInfo(dir);
			if (((DirectoryInfo)folder).ResolveLinkTarget(true) is { } linked)
			{
				if (!IsAdminOnlyFolder(linked.FullName)) return false;
				folder = linked;
			}
			if (GrantsStandardUsersWrite(new DirectoryInfo(folder.FullName).GetAccessControl(), forFolder: true)) return false;
			return !GrantsStandardUsersWrite(new FileInfo(real).GetAccessControl(), forFolder: false);
		}
		catch { return false; }   // a permission set that cannot be read is not one that can be trusted
	}

	private static bool GrantsStandardUsersWrite(System.Security.AccessControl.FileSystemSecurity security, bool forFolder)
	{
		const System.Security.AccessControl.FileSystemRights writes =
			System.Security.AccessControl.FileSystemRights.WriteData | System.Security.AccessControl.FileSystemRights.AppendData
			| System.Security.AccessControl.FileSystemRights.Delete | System.Security.AccessControl.FileSystemRights.DeleteSubdirectoriesAndFiles
			| System.Security.AccessControl.FileSystemRights.ChangePermissions | System.Security.AccessControl.FileSystemRights.TakeOwnership;
		foreach (System.Security.AccessControl.FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)))
		{
			if (rule.AccessControlType != System.Security.AccessControl.AccessControlType.Allow) continue;
			// A rule that only flows down to what is created later does not apply to the folder itself.
			if (forFolder && rule.PropagationFlags.HasFlag(System.Security.AccessControl.PropagationFlags.InheritOnly)) continue;
			var sid = (System.Security.Principal.SecurityIdentifier)rule.IdentityReference;
			bool everyoneish = sid.IsWellKnown(System.Security.Principal.WellKnownSidType.WorldSid)
				|| sid.IsWellKnown(System.Security.Principal.WellKnownSidType.AuthenticatedUserSid)
				|| sid.IsWellKnown(System.Security.Principal.WellKnownSidType.BuiltinUsersSid);
			if (everyoneish && (rule.FileSystemRights & writes) != 0) return true;
		}
		return false;
	}

	// Locates an external .exe: first on PATH, then in a few common install directories (shallow recursive). Null if absent.
	// A candidate counts only where IsAdminOnlyFolder AND the real permissions (IsTrustedToolFile) say so.
	private static string? FindExternalTool(string exeName, string[] dirs)
	{
		try
		{
			foreach (string d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
			{
				try { if (!string.IsNullOrWhiteSpace(d) && IsAdminOnlyFolder(d.Trim())) { string cand = Path.Combine(d.Trim(), exeName); if (File.Exists(cand) && IsTrustedToolFile(cand)) return cand; } } catch { }
			}
		}
		catch { }
		foreach (string dir in dirs)
		{
			try
			{
				if (!Directory.Exists(dir)) continue;
				string direct = Path.Combine(dir, exeName);
				if (File.Exists(direct) && IsTrustedToolFile(direct)) return direct;
				string? hit = Directory.GetFiles(dir, exeName, SearchOption.AllDirectories).FirstOrDefault(IsTrustedToolFile);
				if (hit != null) return hit;
			}
			catch { }
		}
		return null;
	}

	// Virtual size cap for the expandable VHDX: current Windows used space + 40 GB headroom, at least 64 GB.
	/// <summary>The image grows to about the size of what Windows uses. Checked before anything starts: the default destination is the
	/// Desktop, and running the system volume out of space halfway is worse than refusing.</summary>
	private bool BlockedByFreeSpace(string path, long bytes)
	{
		// Asked of the folder, not the drive letter: a folder can be the mount point of another volume.
		if (!GetDiskFreeSpaceEx(Path.GetDirectoryName(path) ?? path, out ulong available, out _, out _))
		{ Log("Could not read the free space of the destination; continuing."); return false; }
		long free = (long)Math.Min(available, long.MaxValue);
		if (free >= bytes) return false;
		MessageBox.Show(string.Format(L("MbBackupNoSpace"), FormatBytes(bytes), FormatBytes(free)), L("MbNoSpaceTitle"), MessageBoxButton.OK, MessageBoxImage.Exclamation);
		return true;
	}

	[System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
	private static extern bool GetDiskFreeSpaceEx(string directory, out ulong freeForCaller, out ulong total, out ulong free);

	private long EstimateExportVhdxMaximumMb()
	{
		long gib = 1024L * 1024 * 1024;
		long bytes = Math.Max(64L * gib, GetCurrentWindowsUsedBytes() + 40L * gib);
		return bytes / (1024L * 1024L);
	}

}
