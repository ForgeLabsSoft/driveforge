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
	private void RecoverVolumeBox_DropDownOpened(object sender, EventArgs e) => PopulateRecoverVolumes();

	private void PopulateRecoverVolumes()
	{
		if (RecoverVolumeBox == null) return;
		char prevLetter = ParseVolumeLetter(RecoverVolumeBox.SelectedItem as string);
		RecoverVolumeBox.Items.Clear();
		int selectIndex = -1;
		try
		{
			foreach (var d in DriveInfo.GetDrives())
			{
				try
				{
					// Fixed and removable only. A CD/DVD was already out; a mapped network drive was in fact being
					// OFFERED - SMB reports NTFS and IsReady - and \\.\Z: cannot be opened for one, so Scan answered
					// ErrOpenVolumeRead on something that was never scannable. NoRootDirectory is a letter with
					// nothing behind it. Stopping here also keeps the device handle below off drives where a volume
					// with no file system cannot arise.
					if (d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable) continue;
					char dl = ParseVolumeLetter(d.Name);
					string? fmt = dl == (char)0 ? null : RecoverableFsName(dl);
					if (fmt == null)
					{
						// A volume Windows cannot mount is not a volume to hide - it is the one this screen exists
						// for. Deep scan carves it by content and the whole-drive image copies it sector by sector;
						// neither needs a file system, and both were unreachable, because every action on this
						// screen starts from this list. Its size has to come from the device: there is no file
						// system left to ask. A slot that cannot even be opened - an empty card reader - is still
						// nothing to offer, so it stays out.
						long raw = dl == (char)0 ? 0L : VolumeLengthBytes(dl);
						if (raw <= 0L) continue;
						RecoverVolumeBox.Items.Add(d.Name.TrimEnd(System.IO.Path.DirectorySeparatorChar) + "  (" + L("RfVolNoFs") + ", " + FormatBytes(raw) + ")");
					}
					else
					{
						string label = "";
						try { label = d.VolumeLabel; } catch { }
						if (string.IsNullOrWhiteSpace(label)) label = L("RfVolNoLabel");
						RecoverVolumeBox.Items.Add($"{d.Name.TrimEnd('\\')}  ({label}, {fmt}, {FormatBytes(d.TotalSize)})");
					}
					if (ParseVolumeLetter(RecoverVolumeBox.Items[^1] as string) == prevLetter && prevLetter != '\0')
						selectIndex = RecoverVolumeBox.Items.Count - 1;
				}
				catch { }
			}
		}
		catch { }
		if (RecoverVolumeBox.Items.Count > 0)
			RecoverVolumeBox.SelectedIndex = selectIndex >= 0 ? selectIndex : 0;
	}

	private static char ParseVolumeLetter(string? item)
	{
		if (string.IsNullOrWhiteSpace(item)) return '\0';
		foreach (char c in item) if (char.IsLetter(c)) return char.ToUpperInvariant(c);
		return '\0';
	}

	private CancellationTokenSource? _recoverCts;

	private bool _ssdRecoverWarned;

	private volatile bool _recoverPaused;

	private int _previewGen; // bumped per selection so a slow earlier preview read can't overwrite a newer one

	// Pause/Resume a running deep scan (the worker loop waits while _recoverPaused is set).
	private void RecoverPause_Click(object sender, RoutedEventArgs e)
	{
		_recoverPaused = !_recoverPaused;
		if (RecoverPauseButton != null) RecoverPauseButton.Content = _recoverPaused ? L("BtnResume") : L("BtnPause");
		if (_recoverPaused && RecoverStatusText != null) RecoverStatusText.Text = L("RfPaused");
	}

	// Honest one-time heads-up: on a TRIM-enabled SSD, deleted files are erased by the drive within seconds, so
	// raw undelete/carving usually finds nothing — no tool can change that. The Recycle Bin path still works.
	private bool SsdRecoveryBlocked(char letter)
	{
		if (_ssdRecoverWarned) return false;
		if (MediaForPath(letter + ":\\") != WipeMedia.Ssd) return false;
		_ssdRecoverWarned = true;
		return MessageBox.Show(L("RfSsdTrimWarn"), L("RfFilesTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK;
	}

	private async void RecoverScanButton_Click(object sender, RoutedEventArgs e)
	{
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (!IsAdministrator()) { MessageBox.Show(L("RfAdminScan"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		char letter = ParseVolumeLetter(RecoverVolumeBox?.SelectedItem as string);
		if (letter == '\0') { MessageBox.Show(L("RfPickDrive"), L("RfFilesTitle"), MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		// Nothing to read a file LIST from. Say so here rather than letting the scan open the volume and
		// come back with ErrUnsupportedVolume, and name the one scan that does not need a file system.
		if (RecoverableFsName(letter) == null)
		{ MessageBox.Show(string.Format(L("RfNoFsUseDeep"), letter), L("RfFilesTitle"), MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (SsdRecoveryBlocked(letter)) return;

		if (!TryEnterRecoverScan()) return;   // before the CTS below is replaced: it belongs to a scan that may be running
		_recoverCts?.Dispose(); _recoverCts = new CancellationTokenSource();
		bool failed = false;
		try
		{
			RecoverButton.IsEnabled = false;
			RecoverScanButton.IsEnabled = false;
			RecoverDeepScanButton.IsEnabled = false;
			RecoverStopButton.IsEnabled = true;
			RecoverGrid.ItemsSource = null;
			_lastScan = null;   // the grid is empty now: the scan behind it must not stay recoverable if this one fails
			_scannedVolume = await PartitionIdentityAsync(letter);
			if (RecoverPreviewImage != null) RecoverPreviewImage.Source = null;
			stopRequested = false; _progressFullRange = true;
			SetBusy(busy: true, string.Format(L("RfScanBusy"), letter));
			ProgressBar.Value = 0.0;
			progressTotalGiB = 0.0; progressDoneGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
			operationStopwatch.Restart(); operationTimer.Start();
			if (RecoverStatusText != null) RecoverStatusText.Text = L("RfScanning");

			var token = _recoverCts.Token;
			var scan = await Task.Run(() => ScanDeletedFiles(letter, token,
				p => Dispatcher.Invoke(() => ProgressBar.Value = p)));
			_lastScan = scan;
			RecoverGrid.ItemsSource = scan.Files;
			ApplyRecoverFilter();
			WatchRecoverRows(scan.Files);
			ProgressBar.Value = 100.0;
			if (ProgressPercentText != null) ProgressPercentText.Text = "100%";
			UpdateProgressStats();   // the timer already stopped: without this the stats LINE keeps the last tick's percent next to a full bar
			SetBusy(busy: false);
		}
		catch (Exception ex) { failed = true; ShowError(L("RfScanFailed"), ex); }
		finally
		{
			_recoverScanEntered = false;
			operationTimer.Stop(); operationStopwatch.Stop();
			_progressFullRange = false; SetBusy(busy: false);
			RecoverScanButton.IsEnabled = true; RecoverDeepScanButton.IsEnabled = true; RecoverStopButton.IsEnabled = false;
			if (failed && RecoverStatusText != null) RecoverStatusText.Text = "";
			UpdateRecoverSelectionInfo();
		}
	}

	// A recovery scan owns the shared cancellation source, the result grid and the scan's volume identity from the
	// moment its button is pressed, but `isBusy` only turns true after the first await (the volume-identity lookup).
	// In that gap a second scan could enter - the Recycle Bin button was not even disabled by the quick scan - and
	// replace and dispose the cancellation source under the first, or finish and re-enable every button while the
	// first was still reading. This is claimed synchronously, in the same turn as the `isBusy` test, and released in
	// the scan's finally.
	private bool _recoverScanEntered;

	private bool TryEnterRecoverScan()
	{
		if (_recoverScanEntered || isBusy)
		{
			MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation);
			return false;
		}
		_recoverScanEntered = true;
		return true;
	}

	private void RecoverStopButton_Click(object sender, RoutedEventArgs e)
	{
		_recoverPaused = false; // let a paused scan exit its wait so it can stop
		stopRequested = true;
		try { _recoverCts?.Cancel(); } catch { }
		RecoverStopButton.IsEnabled = false;
		if (RecoverPauseButton != null) { RecoverPauseButton.IsEnabled = false; RecoverPauseButton.Content = L("BtnPause"); }
	}

	// Recycle Bin scan: lists files still sitting in the Recycle Bin (intact data, original name/path/date).
	// This is the most common — and 100% safe — recovery, so it gets its own one-click button.
	private async void RecoverRecycle_Click(object sender, RoutedEventArgs e)
	{
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (!IsAdministrator()) { MessageBox.Show(L("RfAdminScan"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		char letter = ParseVolumeLetter(RecoverVolumeBox?.SelectedItem as string);
		if (letter == '\0') { MessageBox.Show(L("RfPickDrive"), L("RfFilesTitle"), MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		// Nothing to read a file LIST from. Say so here rather than letting the scan open the volume and
		// come back with ErrUnsupportedVolume, and name the one scan that does not need a file system.
		if (RecoverableFsName(letter) == null)
		{ MessageBox.Show(string.Format(L("RfNoFsUseDeep"), letter), L("RfFilesTitle"), MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (!TryEnterRecoverScan()) return;
		bool failed = false;
		try
		{
			RecoverButton.IsEnabled = false; RecoverScanButton.IsEnabled = false; RecoverDeepScanButton.IsEnabled = false;
			if (RecoverRecycleButton != null) RecoverRecycleButton.IsEnabled = false;
			RecoverGrid.ItemsSource = null;
			_lastScan = null;   // the grid is empty now: the scan behind it must not stay recoverable if this one fails
			_scannedVolume = await PartitionIdentityAsync(letter);
			if (RecoverPreviewImage != null) RecoverPreviewImage.Source = null;
			stopRequested = false;
			SetBusy(busy: true, L("RfRecycleBusy"));
			if (RecoverStatusText != null) RecoverStatusText.Text = L("RfRecycleBusy");
			var scan = await Task.Run(() => ScanRecycleBin(letter));
			_lastScan = scan;
			RecoverGrid.ItemsSource = scan.Files;
			ApplyRecoverFilter();
			WatchRecoverRows(scan.Files);
			if (RecoverStatusText != null) RecoverStatusText.Text = string.Format(L("RfRecycleFound"), scan.Files.Count);
			SetBusy(busy: false);
		}
		catch (Exception ex) { failed = true; ShowError(L("RfScanFailed"), ex); }
		finally
		{
			_recoverScanEntered = false;
			SetBusy(busy: false);
			RecoverScanButton.IsEnabled = true; RecoverDeepScanButton.IsEnabled = true;
			if (RecoverRecycleButton != null) RecoverRecycleButton.IsEnabled = true;
			RecoverStopButton.IsEnabled = false;
			if (failed && RecoverStatusText != null) RecoverStatusText.Text = "";
			UpdateRecoverSelectionInfo();
		}
	}

	private async void RecoverDeepScan_Click(object sender, RoutedEventArgs e)
	{
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (!IsAdministrator()) { MessageBox.Show(L("RfAdminDeep"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		char letter = ParseVolumeLetter(RecoverVolumeBox?.SelectedItem as string);
		if (letter == '\0') { MessageBox.Show(L("RfPickDriveShort"), L("RfFilesTitle"), MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (SsdRecoveryBlocked(letter)) return;

		if (!TryEnterRecoverScan()) return;   // before the CTS below is replaced: it belongs to a scan that may be running
		_recoverCts?.Dispose(); _recoverCts = new CancellationTokenSource();
		bool failed = false;
		try
		{
			RecoverButton.IsEnabled = false; RecoverScanButton.IsEnabled = false; RecoverDeepScanButton.IsEnabled = false; RecoverStopButton.IsEnabled = true;
			_recoverPaused = false;
			if (RecoverPauseButton != null) { RecoverPauseButton.IsEnabled = true; RecoverPauseButton.Content = L("BtnPause"); }
			RecoverGrid.ItemsSource = null;
			_lastScan = null;   // the grid is empty now: the scan behind it must not stay recoverable if this one fails
			_scannedVolume = await PartitionIdentityAsync(letter);   // which partition this letter meant when the scan began
			if (RecoverPreviewImage != null) RecoverPreviewImage.Source = null;
			stopRequested = false; _progressFullRange = true; _progressFixedTotal = true;
			// Byte-based progress so the bar runs smoothly to 100% with a real ETA + MB/s (no 99% plateau).
			long dtotal = VolumeTotalBytes(letter);
			if (dtotal <= 0) dtotal = 256L << 30;
			progressTotalGiB = dtotal / 1073741824.0; progressDoneGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
			operationStopwatch.Restart(); operationTimer.Start();
			SetBusy(busy: true, string.Format(L("RfDeepBusy"), letter));
			ProgressBar.Value = 0.0;
			if (RecoverStatusText != null) RecoverStatusText.Text = L("RfDeepRunning");

			var token = _recoverCts.Token;
			var scan = await Task.Run(() => DeepScan(letter, token, _ => { })); // bar is driven by byte progress, not this callback
			operationTimer.Stop(); operationStopwatch.Stop();
			_lastScan = scan;
			RecoverGrid.ItemsSource = scan.Files;
			ApplyRecoverFilter();
			WatchRecoverRows(scan.Files);
			// A stopped scan only searched part of the drive — never claim 100% or a complete result for it, or the
			// user reads "12 files found" as "that's all there is" and stops looking for the file that IS there.
			if (scan.DeepPartial)
			{
				if (RecoverStatusText != null) RecoverStatusText.Text = string.Format(L("RfDeepFoundPartial"), scan.Files.Count, FormatBytes(scan.ResumeOffset));
			}
			else
			{
				progressDoneGiB = progressTotalGiB;
				if (RecoverStatusText != null) RecoverStatusText.Text = string.Format(L("RfDeepFound"), scan.Files.Count);
				if (ProgressPercentText != null) ProgressPercentText.Text = "100%";
				ProgressBar.Value = 100.0;
				UpdateProgressStats();   // refresh the stats LINE too — the timer has stopped, so nothing else will
			}
			SetBusy(busy: false);
		}
		catch (Exception ex) { failed = true; ShowError(L("RfDeepFailed"), ex); }
		finally
		{
			_recoverScanEntered = false;
			operationTimer.Stop(); operationStopwatch.Stop();
			_progressFullRange = false; _progressFixedTotal = false; _recoverPaused = false; SetBusy(busy: false);
			RecoverScanButton.IsEnabled = true; RecoverDeepScanButton.IsEnabled = true; RecoverStopButton.IsEnabled = false;
			if (RecoverPauseButton != null) { RecoverPauseButton.IsEnabled = false; RecoverPauseButton.Content = L("BtnPause"); }
			if (failed && RecoverStatusText != null) RecoverStatusText.Text = "";
			UpdateRecoverSelectionInfo();
		}
	}

	private void RecoverSearch_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e) => ApplyRecoverFilter();

	// Extension sets for the recovery type filter (index matches RecoverTypeBox: 0=All,1=Pictures,…).
	private static readonly string[][] RecoverTypeExts =
	{
		System.Array.Empty<string>(), // All
		new[] { ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".tif", ".tiff", ".heic", ".raw", ".cr2", ".nef" },
		new[] { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".rtf", ".odt", ".ods", ".csv" },
		new[] { ".mp3", ".wav", ".flac", ".aac", ".ogg", ".m4a", ".wma" },
		new[] { ".mp4", ".avi", ".mkv", ".mov", ".wmv", ".webm", ".flv", ".m4v" },
		new[] { ".zip", ".rar", ".7z", ".tar", ".gz", ".iso" },
	};

	private void RecoverType_Changed(object sender, SelectionChangedEventArgs e) => ApplyRecoverFilter();

	// Fills the type-filter dropdown with localized category names, preserving the current selection.
	private void PopulateRecoverTypes()
	{
		if (RecoverTypeBox == null) return;
		int prev = RecoverTypeBox.SelectedIndex;
		RecoverTypeBox.Items.Clear();
		foreach (var key in new[] { "RecTypeAll", "RecTypePictures", "RecTypeDocuments", "RecTypeAudio", "RecTypeVideo", "RecTypeArchives" })
			RecoverTypeBox.Items.Add(L(key));
		RecoverTypeBox.SelectedIndex = prev >= 0 && prev < RecoverTypeBox.Items.Count ? prev : 0;
	}

	// How many rows the filter is letting through, or -1 when no filter is on. The Filter box used to
	// give no feedback at all: one wrong letter emptied the grid while the line above it still read
	// "12,431 deleted files" - two widgets, two answers, and the file looking lost.
	private int _recoverShown = -1;

	private void ApplyRecoverFilter()
	{
		_recoverShown = -1;
		if (RecoverGrid?.ItemsSource == null) return;
		var view = System.Windows.Data.CollectionViewSource.GetDefaultView(RecoverGrid.ItemsSource);
		if (view == null) return;
		string q = (RecoverSearchBox?.Text ?? "").Trim();
		int ti = RecoverTypeBox?.SelectedIndex ?? 0;
		string[] exts = ti > 0 && ti < RecoverTypeExts.Length ? RecoverTypeExts[ti] : System.Array.Empty<string>();
		if (string.IsNullOrEmpty(q) && exts.Length == 0) { view.Filter = null; view.Refresh(); UpdateRecoverSelectionInfo(); return; }
		view.Filter = o =>
		{
			var f = o as DeletedFile;
			if (f == null) return false;
			bool textOk = string.IsNullOrEmpty(q) || (f.Name?.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) || (f.Path?.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
			bool typeOk = exts.Length == 0 || exts.Any(x => f.Name != null && f.Name.EndsWith(x, StringComparison.OrdinalIgnoreCase));
			return textOk && typeOk;
		};
		view.Refresh();
		_recoverShown = VisibleRecoverFiles().Count();
		UpdateRecoverSelectionInfo();
	}

	// One owner for "what the recovery will act on". Three places spelled this out, and the gallery
	// spelled out a FOURTH answer by leaving Recoverable off: its tiles offered to recover rows the
	// recovery would never look at, so ticking one lit the tile's border up and moved no number anywhere.
	private IEnumerable<DeletedFile> PickedRecoverFiles() =>
		_lastScan == null ? Enumerable.Empty<DeletedFile>() : _lastScan.Files.Where(f => f.Selected && f.Recoverable);

	// Every scan wires its rows the same way, and six handlers spelled the wiring out. The handler also
	// tests WHICH property changed now that a row's status changes after the grid is bound: it is the
	// SELECTION line, and it walks the whole scan three times, so two thousand status stamps would
	// otherwise set off two thousand of those walks.
	private void WatchRecoverRows(IEnumerable<DeletedFile> rows)
	{
		foreach (var f in rows)
			f.PropertyChanged += (_, ev) =>
			{
				if (ev.PropertyName == nameof(DeletedFile.Selected)) UpdateRecoverSelectionInfo();
			};
	}

	private IEnumerable<DeletedFile> VisibleRecoverFiles()
	{
		if (RecoverGrid?.ItemsSource == null) yield break;
		var view = System.Windows.Data.CollectionViewSource.GetDefaultView(RecoverGrid.ItemsSource);
		foreach (var o in view) if (o is DeletedFile f) yield return f;
	}

	// While a bulk select/deselect runs, suppress the per-row PropertyChanged→UpdateRecoverSelectionInfo callback
	// (which does several full-list passes). Otherwise selecting all of 100k+ carved files is O(n^2) and freezes.
	private bool _suppressRecoverSelUpdate;

	private void RecoverSelectAll_Click(object sender, RoutedEventArgs e)
	{
		_suppressRecoverSelUpdate = true;
		try { foreach (var f in VisibleRecoverFiles()) if (f.Recoverable) f.Selected = true; }
		finally { _suppressRecoverSelUpdate = false; }
		UpdateRecoverSelectionInfo();
	}

	private void RecoverSelectNone_Click(object sender, RoutedEventArgs e)
	{
		_suppressRecoverSelUpdate = true;
		try { foreach (var f in VisibleRecoverFiles()) f.Selected = false; }
		finally { _suppressRecoverSelUpdate = false; }
		UpdateRecoverSelectionInfo();
	}

	private void UpdateRecoverSelectionInfo()
	{
		if (_suppressRecoverSelUpdate) return;
		if (_lastScan == null || RecoverStatusText == null) return;
		var sel = PickedRecoverFiles().ToList();
		int del = _lastScan.Files.Count(f => f.Deleted);
		int onDrive = _lastScan.Files.Count - del;
		RecoverButton.IsEnabled = sel.Count > 0 && !isBusy;
		string txt = sel.Count > 0
			? string.Format(L("RfSelInfo"), sel.Count, FormatBytes(SaturatingSum(sel.Select(f => f.Size))))
			: onDrive > 0 ? string.Format(L("RfSelDelOnDrive"), del, onDrive) : string.Format(L("RfSelDel"), del);
		// A stopped deep scan searched only part of the drive. This runs on every selection change AND in the scan's
		// finally, so it is the one place that reliably keeps the "partial — rest not searched" warning visible;
		// otherwise the one-shot message set right after the scan is instantly overwritten here.
		if (_lastScan.DeepPartial) txt += " " + string.Format(L("RfDeepPartialSuffix"), FormatBytes(_lastScan.ResumeOffset));
		// Same reasoning, same line: a result that stopped at the entry cap has an unknown amount missing,
		// and "200000 files found." reads as "that is all there is" just as loudly as a stopped scan would.
		if (_lastScan.Truncated) txt += " " + string.Format(L("RfCappedSuffix"), MaxRecoverEntries);
		if (_lastScan.TornRecords > 0) txt += " " + string.Format(L("RfTornSuffix"), _lastScan.TornRecords);
		if (_lastScan.UnreadableMftBytes > 0) txt += " " + string.Format(L("RfUnreadSuffix"), FormatBytes(_lastScan.UnreadableMftBytes));
		if (_lastScan.MftGuessed) txt += " " + L("RfMftGuessSuffix");
		if (_lastScan.BitmapUnavailable) txt += " " + L("RfBitmapSuffix");
		if (_lastScan.RecycleBinIssue) txt += " " + L("RfBinSuffix");
		if (_recoverShown >= 0) txt += " " + string.Format(L("RfFilterShown"), _recoverShown, _lastScan.Files.Count);
		RecoverStatusText.Text = txt;
	}

	private async void CreateImage_Click(object sender, RoutedEventArgs e)
	{
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (!IsAdministrator()) { MessageBox.Show(L("RfAdminImage"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		char letter = ParseVolumeLetter(RecoverVolumeBox?.SelectedItem as string);
		if (letter == '\0') { MessageBox.Show(L("RfImgPick"), L("RfImgTitle"), MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		long total = VolumeTotalBytes(letter);
		if (total <= 0) { MessageBox.Show(L("RfImgNoSize"), L("RfImgTitle"), MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		var pinned = await PartitionIdentityAsync(letter);   // which partition this letter means now; checked again after the dialogs

		var dlg = new Microsoft.Win32.SaveFileDialog { Filter = L("RfFltDiskImage") + " (*.img)|*.img", FileName = $"{letter}-image.img", Title = L("RfImgSaveTitle") };
		if (dlg.ShowDialog() != true) return;
		string dest = dlg.FileName;
		if (BlockedByFat32(dest, total)) return;
		if (IsOnVolumeOf(dest, letter))   // by VOLUME, so a folder mounted from the source is caught too
		{ MessageBox.Show(L("RfImgDiffDrive"), L("RfImgTitle"), MessageBoxButton.OK, MessageBoxImage.Warning); return; }
		try
		{
			string? destRoot = Path.GetPathRoot(dest);
			if (!string.IsNullOrEmpty(destRoot))
			{
				long destFree = new DriveInfo(destRoot).AvailableFreeSpace;
				if (destFree < total)
				{ MessageBox.Show(string.Format(L("RfImgNoSpace"), FormatBytes(total), FormatBytes(destFree), destRoot), L("RfImgTitle"), MessageBoxButton.OK, MessageBoxImage.Warning); return; }
			}
		}
		catch { }
		if (MessageBox.Show(string.Format(L("RfImgConfirm"), letter, FormatBytes(total), dest),
				L("RfImgTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return;
		if (pinned is PartitionIdentity was && await PartitionIdentityAsync(letter) != was) { MessageBox.Show(string.Format(L("PtIdentityChanged"), letter), L("RfImgTitle"), MessageBoxButton.OK, MessageBoxImage.Warning); return; }
		if (IsOnVolumeOf(dest, letter)) { MessageBox.Show(L("RfImgDiffDrive"), L("RfImgTitle"), MessageBoxButton.OK, MessageBoxImage.Warning); return; }

		try
		{
			stopRequested = false; _progressFullRange = true;
			// progressSpeedMb must be cleared like every other flow does: this one drives the bar through its own
			// callback and never feeds the byte counter, so the speed can never be recomputed here — the PREVIOUS
			// operation's rate was used to invent a "Remaining" that then never moved for the whole imaging run.
			progressTotalGiB = Math.Max(1.0, total / 1073741824.0); progressDoneGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
			operationStopwatch.Restart(); operationTimer.Start();
			RecoverStopButton.IsEnabled = true;
			SetBusy(busy: true, string.Format(L("RfImgBusy"), letter, Path.GetFileName(dest)));
			ProgressBar.Value = 0.0;
			long badSectors = await Task.Run(() => CreateDiskImage(letter, dest, total, p => Dispatcher.Invoke(() => ProgressBar.Value = p)));
			operationTimer.Stop(); operationStopwatch.Stop();
			if (!stopRequested) { ProgressBar.Value = 100.0; if (ProgressPercentText != null) ProgressPercentText.Text = "100%"; }   // a stopped copy is not a complete one
			UpdateProgressStats();   // refresh the stats LINE too — the timer has stopped, so nothing else will
			SetBusy(busy: false); NotifyOperationDone(true);   // a Stop is sorted out inside, for every caller
			// Unreadable sectors are now skipped rather than aborting the image, but the user must be told how much
			// of the copy is zeros — recovery run against it will silently come up short in exactly those regions.
			if (badSectors > 0)
				Log($"WARNING: {badSectors} sector(s) could not be read and were written to the image as zeros — the image is INCOMPLETE in those regions.");
			// The bad-sector note belongs on BOTH endings. Hanging it off the completed branch only meant a run the
			// user STOPPED said nothing about the regions it had already had to zero-fill, and a partial image is
			// exactly the case where knowing that matters.
			string badNote = (badSectors > 0 ? "\n\n" + string.Format(L("RfImgBadSectors"), badSectors) : "");
			MessageBox.Show((stopRequested
				? (_imageKeptThePreviousOne ? string.Format(L("RfImgStoppedKept"), dest) : string.Format(L("RfImgStopped"), dest))
				: string.Format(L("RfImgDone"), dest)) + badNote,
				L("RfImgTitle"), MessageBoxButton.OK,
				badSectors > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
		}
		// Same ending as a failed recovery: a dead imaging run should not keep a partial bar and a countdown
		// while the dialog explains that it failed.
		catch (Exception ex)
		{
			operationTimer.Stop(); operationStopwatch.Stop();
			ResetProgressWidgets();
			StatusText.Text = L("SxReady");
			NotifyOperationDone(false); ShowError(L("RfImgFailed"), ex);
		}
		finally { _progressFullRange = false; operationTimer.Stop(); operationStopwatch.Stop(); RecoverStopButton.IsEnabled = false; SetBusy(busy: false); }
	}

	// The sibling of CreateImage_Click, for the other question. That one images a VOLUME, which is right for recovery:
	// you freeze one partition and carve from the copy. It is the wrong thing for duplicating a drive, because a volume
	// image has no partition table and no boot sector, so every stick written from it holds the files and boots none of
	// them. This images the whole physical drive instead, and the resulting .img goes straight into "Create bootable USB
	// from an ISO image" with "Write this image to several drives" ticked - which is the duplicator, already built.
	private async void CreateWholeDiskImage_Click(object sender, RoutedEventArgs e)
	{
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (!IsAdministrator()) { MessageBox.Show(L("RfAdminImage"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		char letter = ParseVolumeLetter(RecoverVolumeBox?.SelectedItem as string);
		if (letter == '\0') { MessageBox.Show(L("RfImgPick"), L("RfImgTitle"), MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }

		int diskNumber = PhysicalDiskOfVolume(letter);
		if (diskNumber < 0) { MessageBox.Show(L("RfImgWholeNoDisk"), L("RfImgTitle"), MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }

		// The size has to be the DEVICE's, not the volume's - a stick with one 8 GB partition on a 16 GB device would
		// otherwise be imaged half-way and the copy would be truncated mid-filesystem. Take it from the disk list,
		// which already has it; refuse rather than guess if this disk is not in the list.
		DiskItem? src = disks.FirstOrDefault(d => d.Number == diskNumber);
		if (src == null || src.Size <= 0L) { MessageBox.Show(L("RfImgNoSize"), L("RfImgTitle"), MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		long total = src.Size;

		var dlg = new Microsoft.Win32.SaveFileDialog { Filter = L("RfFltDiskImage") + " (*.img)|*.img", FileName = $"disk{diskNumber}-whole.img", Title = L("RfImgSaveTitle") };
		if (dlg.ShowDialog() != true) return;
		string dest = dlg.FileName;
		if (BlockedByFat32(dest, total)) return;

		// Compare PHYSICAL DISKS, not drive letters. The volume check in CreateImage_Click cannot see that D: and E:
		// are two partitions of the same stick, and writing the image onto the drive being imaged grows the file into
		// its own source: the read never reaches the end, and the disk fills up on the way.
		int destDisk = PhysicalDiskOfPath(dest);
		if (destDisk == diskNumber)
		{ MessageBox.Show(L("RfImgDiffDrive"), L("RfImgTitle"), MessageBoxButton.OK, MessageBoxImage.Warning); return; }
		// Unknown is not "different": a share or a mount that could not be traced must be confirmed, not waved through.
		if (destDisk < 0 && MessageBox.Show(L("RfSameDiskUnsure"), L("RfImgTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
		try
		{
			string? destRoot = Path.GetPathRoot(dest);
			if (!string.IsNullOrEmpty(destRoot))
			{
				long destFree = new DriveInfo(destRoot).AvailableFreeSpace;
				if (destFree < total)
				{ MessageBox.Show(string.Format(L("RfImgNoSpace"), FormatBytes(total), FormatBytes(destFree), destRoot), L("RfImgTitle"), MessageBoxButton.OK, MessageBoxImage.Warning); return; }
			}
		}
		catch { }
		if (MessageBox.Show(string.Format(L("RfImgWholeConfirm"), diskNumber, src.FriendlyName, FormatBytes(total), dest),
				L("RfImgTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return;

		// The list, the letter and the destination were all read BEFORE the dialogs; a stick pulled and another one plugged in meanwhile
		// would inherit the number. Ask again, now, and image only the disk that was listed.
		if (PhysicalDiskOfVolume(letter) != diskNumber) { MessageBox.Show(string.Format(L("PtIdentityChanged"), letter), L("RfImgTitle"), MessageBoxButton.OK, MessageBoxImage.Warning); return; }
		if (!await VerifyTargetDiskUnchangedAsync(src)) return;
		if (PhysicalDiskOfPath(dest) == diskNumber) { MessageBox.Show(L("RfImgDiffDrive"), L("RfImgTitle"), MessageBoxButton.OK, MessageBoxImage.Warning); return; }

		try
		{
			stopRequested = false; _progressFullRange = true;
			progressTotalGiB = Math.Max(1.0, total / 1073741824.0); progressDoneGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
			operationStopwatch.Restart(); operationTimer.Start();
			RecoverStopButton.IsEnabled = true;
			SetBusy(busy: true, string.Format(L("RfImgWholeBusy"), diskNumber, Path.GetFileName(dest)));
			ProgressBar.Value = 0.0;
			long badSectors = await Task.Run(() => CreateWholeDiskImage(diskNumber, dest, total, p => Dispatcher.Invoke(() => ProgressBar.Value = p)));
			operationTimer.Stop(); operationStopwatch.Stop();
			if (!stopRequested) { ProgressBar.Value = 100.0; if (ProgressPercentText != null) ProgressPercentText.Text = "100%"; }
			UpdateProgressStats();
			SetBusy(busy: false); NotifyOperationDone(true);   // a Stop is sorted out inside, for every caller
			if (badSectors > 0)
				Log($"WARNING: {badSectors} sector(s) could not be read and were written to the image as zeros — the image is INCOMPLETE in those regions.");
			// A stopped run matters more here than on the volume path: a half-read drive image is not a short file, it
			// is a drive whose later partitions are missing, and writing it to a stick produces something that mounts
			// and is wrong. Both endings therefore carry the bad-sector note.
			string badNote = (badSectors > 0 ? "\n\n" + string.Format(L("RfImgBadSectors"), badSectors) : "");
			MessageBox.Show((stopRequested
				? (_imageKeptThePreviousOne ? string.Format(L("RfImgStoppedKept"), dest) : string.Format(L("RfImgStopped"), dest))
				: string.Format(L("RfImgDone"), dest)) + badNote,
				L("RfImgTitle"), MessageBoxButton.OK,
				badSectors > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
		}
		catch (Exception ex)
		{
			operationTimer.Stop(); operationStopwatch.Stop();
			ResetProgressWidgets();
			StatusText.Text = L("SxReady");
			NotifyOperationDone(false); ShowError(L("RfImgFailed"), ex);
		}
		finally { _progressFullRange = false; operationTimer.Stop(); operationStopwatch.Stop(); RecoverStopButton.IsEnabled = false; SetBusy(busy: false); }
	}

	private async void OpenImage_Click(object sender, RoutedEventArgs e)
	{
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		var dlg = new Microsoft.Win32.OpenFileDialog { Filter = L("RfFltDiskImage") + " (*.img;*.bin;*.raw;*.dd)|*.img;*.bin;*.raw;*.dd|" + L("RfFltAllFiles") + " (*.*)|*.*", Title = L("RfOpenImgFileTitle") };
		if (dlg.ShowDialog() != true) return;
		string path = dlg.FileName;
		int? mode = ShowActionMenu(L("RfOpenImgTitle"), L("RfOpenImgPrompt"),
			new[] { L("RfOpenImgQuick"), L("RfOpenImgDeep") },
			new[] { 0xE8FE, 0xE773 }, null, 0);
		if (mode == null) return;
		bool deep = mode == 1;

		if (!TryEnterRecoverScan()) return;   // before the CTS below is replaced: it belongs to a scan that may be running
		_recoverCts?.Dispose(); _recoverCts = new CancellationTokenSource();
		bool failed = false;
		try
		{
			RecoverButton.IsEnabled = false; RecoverScanButton.IsEnabled = false; RecoverDeepScanButton.IsEnabled = false; RecoverStopButton.IsEnabled = true;
			RecoverGrid.ItemsSource = null;
			_lastScan = null;   // the grid is empty now: the scan behind it must not stay recoverable if this one fails
			_scannedVolume = null;   // an image has no volume to go missing
			if (RecoverPreviewImage != null) RecoverPreviewImage.Source = null;
			stopRequested = false; _progressFullRange = true;
			// Clear the byte counters: the scan drives the bar through its own callback, so the previous operation's
			// leftover done/total would otherwise slam the bar to ~89% and fight that callback (and, on the deep path,
			// compute the percentage against the WRONG denominator — the previous image's size).
			progressTotalGiB = 0.0; progressDoneGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
			operationStopwatch.Restart(); operationTimer.Start();
			SetBusy(busy: true, string.Format(L("RfImgScanBusy"), Path.GetFileName(path)));
			ProgressBar.Value = 0.0;
			var token = _recoverCts.Token;
			var scan = await Task.Run(() => deep
				? DeepScanImage(path, token, p => Dispatcher.Invoke(() => ProgressBar.Value = p))
				: ScanDeletedFilesImage(path, token, p => Dispatcher.Invoke(() => ProgressBar.Value = p)));
			operationTimer.Stop(); operationStopwatch.Stop();
			_lastScan = scan;
			RecoverGrid.ItemsSource = scan.Files;
			ApplyRecoverFilter();
			WatchRecoverRows(scan.Files);
			// Don't paint a full bar for a scan the user STOPPED — it only searched part of the image. The partial
			// warning is appended by UpdateRecoverSelectionInfo (called in the finally), since scan.DeepPartial is set.
			if (!scan.DeepPartial) { ProgressBar.Value = 100.0; if (ProgressPercentText != null) ProgressPercentText.Text = "100%"; }
			UpdateProgressStats();   // refresh the stats LINE too — the timer has stopped, so nothing else will
			SetBusy(busy: false);
		}
		catch (Exception ex) { failed = true; ShowError(L("RfImgScanFailed"), ex); }
		finally
		{
			_recoverScanEntered = false;
			operationTimer.Stop(); operationStopwatch.Stop();
			_progressFullRange = false; SetBusy(busy: false);
			RecoverScanButton.IsEnabled = true; RecoverDeepScanButton.IsEnabled = true; RecoverStopButton.IsEnabled = false;
			if (failed && RecoverStatusText != null) RecoverStatusText.Text = "";
			UpdateRecoverSelectionInfo();
		}
	}

	private static bool IsPreviewableImage(string name)
	{
		string n = (name ?? "").ToLowerInvariant();
		return n.EndsWith(".jpg") || n.EndsWith(".jpeg") || n.EndsWith(".jpe") || n.EndsWith(".png") || n.EndsWith(".gif")
			|| n.EndsWith(".bmp") || n.EndsWith(".dib") || n.EndsWith(".tif") || n.EndsWith(".tiff") || n.EndsWith(".ico") || n.EndsWith(".webp");
	}

	private static bool IsPreviewableText(string name)
	{
		string n = (name ?? "").ToLowerInvariant();
		foreach (var ext in new[] { ".txt", ".log", ".csv", ".xml", ".json", ".ini", ".cfg", ".md", ".html", ".htm", ".bat", ".cmd", ".ps1", ".sql", ".srt", ".reg", ".yml", ".yaml" })
			if (n.EndsWith(ext)) return true;
		return false;
	}

	// Show a thumbnail of the selected file when it is an image, or the first lines when it is a text file —
	// invaluable for identifying deep-scan results that have no original name.
	/// <summary>
	/// Bounds the decoded picture on BOTH sides. Setting only the width lets the height follow the image's own proportions, so a
	/// one-pixel-wide, billion-pixel-tall header (a damaged or hostile file) decodes to a huge bitmap. The larger side is fixed
	/// instead, so the other can only be smaller. Reads the size from the header; the stream is left at its start.
	/// </summary>
	internal static void FitDecodeTo(System.Windows.Media.Imaging.BitmapImage bmp, Stream data, int side)
	{
		var frame = System.Windows.Media.Imaging.BitmapDecoder.Create(data, System.Windows.Media.Imaging.BitmapCreateOptions.DelayCreation | System.Windows.Media.Imaging.BitmapCreateOptions.IgnoreColorProfile,
			System.Windows.Media.Imaging.BitmapCacheOption.None).Frames[0];
		int w = frame.PixelWidth, h = frame.PixelHeight;
		data.Position = 0;
		if (w <= 0 || h <= 0) throw new InvalidDataException();
		if (h > w) bmp.DecodePixelHeight = side; else bmp.DecodePixelWidth = side;
	}

	private async void RecoverGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (RecoverPreviewImage == null) return;
		var f = RecoverGrid.SelectedItem as DeletedFile;
		if (f == null || _lastScan == null)
		{
			_previewGen++;   // a read still in flight for the old selection must not paint after it was cleared
			RecoverPreviewImage.Source = null;
			if (RecHexText != null) RecHexText.Text = "";
			if (RecPreviewHint != null) RecPreviewHint.Text = L("PreviewSelect");
			return;
		}
		var snap = _lastScan;
		int gen = ++_previewGen; // a newer selection invalidates slower earlier reads
		// Hex / header inspector: the first 256 bytes of whatever is selected (collapsible, for power users).
		if (RecHexText != null)
		{
			try { byte[] hd = await Task.Run(() => ReadFileBytes(f, snap, 256)); if (gen != _previewGen) return; RecHexText.Text = FormatHexDump(hd); }
			catch { if (gen == _previewGen) RecHexText.Text = ""; }
		}
		if (IsPreviewableText(f.Name))
		{
			RecoverPreviewImage.Source = null;
			try
			{
				byte[] data = await Task.Run(() => ReadFileBytes(f, snap, 8192));
				if (gen != _previewGen) return;
				string text = Encoding.UTF8.GetString(data).Replace("\0", "");
				if (text.Length > 800) text = text.Substring(0, 800) + "…";
				if (RecPreviewHint != null) RecPreviewHint.Text = $"{f.Name}\n\n{text}";
			}
			catch { if (gen == _previewGen && RecPreviewHint != null) RecPreviewHint.Text = L("PreviewFail"); }
			return;
		}
		if (!IsPreviewableImage(f.Name))
		{
			RecoverPreviewImage.Source = null;
			if (RecPreviewHint != null) RecPreviewHint.Text = L("PreviewNone");
			return;
		}
		int max = (int)Math.Min(f.Size <= 0 ? 8_000_000 : f.Size, 8_000_000);
		try
		{
			byte[] data = await Task.Run(() => ReadFileBytes(f, snap, max));
			if (gen != _previewGen) return;
			var bmp = new System.Windows.Media.Imaging.BitmapImage();
			using (var ms = new MemoryStream(data))
			{
				bmp.BeginInit();
				bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
				bmp.CreateOptions = System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat;
				FitDecodeTo(bmp, ms, 480);
				bmp.StreamSource = ms;
				bmp.EndInit();
			}
			bmp.Freeze();
			RecoverPreviewImage.Source = bmp;
			if (RecPreviewHint != null) RecPreviewHint.Text = $"{f.Name} — {f.SizeText}";
		}
		catch
		{
			if (gen != _previewGen) return;   // an older read failing late must not wipe the newer preview
			RecoverPreviewImage.Source = null;
			if (RecPreviewHint != null) RecPreviewHint.Text = L("PreviewFail");
		}
	}

	// Reads up to maxBytes of a recoverable file's content into memory (used for the preview thumbnail).
	private byte[] ReadFileBytes(DeletedFile f, NtfsScanResult g, int maxBytes)
	{
		// Recycle Bin row: the payload is a real $R file on disk. The volume walk below has NO payload for these
		// (no runs, not carved/resident), so without this branch every preview, hex dump and thumbnail came back
		// empty — and said "Preview failed" — for files that are perfectly intact.
		if (!string.IsNullOrEmpty(f.SourcePath))
		{
			try
			{
				if (Directory.Exists(f.SourcePath)) return Array.Empty<byte>();   // a folder has nothing to preview
				using var src = new FileStream(f.SourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
				byte[] buf = new byte[(int)Math.Min(maxBytes, src.Length)];
				int total = 0, r;
				while (total < buf.Length && (r = src.Read(buf, total, buf.Length - total)) > 0) total += r;
				return total == buf.Length ? buf : buf.AsSpan(0, total).ToArray();
			}
			catch { return Array.Empty<byte>(); }
		}
		if (f.Resident && f.ResidentData != null) return maxBytes >= 0 && f.ResidentData.Length > maxBytes ? f.ResidentData.AsSpan(0, maxBytes).ToArray() : f.ResidentData;
		using var vr = OpenSource(g);
		using var ms = new MemoryStream();
		int cs = g.ClusterSize;
		if (f.Carved)
		{
			long remaining = Math.Min(f.Size, maxBytes); long off = f.ByteOffset;
			while (remaining > 0) { int chunk = (int)Math.Min(1 << 20, remaining); ms.Write(vr.Read(off, chunk), 0, chunk); off = checked(off + chunk); remaining -= chunk; }
			return ms.ToArray();
		}
		if (f.ExFat)
		{
			long remaining = Math.Min(f.Size, maxBytes), cl = f.FirstCluster; int guard = 0; var seen = new HashSet<long>();
			while (remaining > 0 && cl >= 2 && guard++ < 200000 && seen.Add(cl))
			{
				int chunk = (int)Math.Min(cs, remaining);
				ms.Write(vr.Read(g.DataAreaOffset + (cl - 2) * (long)cs, chunk), 0, chunk);
				remaining -= chunk;
				if (f.Contiguous) cl++;
				else { long next = BitConverter.ToUInt32(vr.Read(g.FatOffset + cl * 4, 4), 0); if (next >= 0xFFFFFFF7 || next < 2) break; cl = next; }
			}
			return ms.ToArray();
		}
		long rem = Math.Min(f.Size, maxBytes);
		foreach (var (lcn, count) in f.Runs)
		{
			if (rem <= 0 || lcn < 0) break;
			long off = checked(lcn * (long)cs), take = Math.Min(checked(count * (long)cs), rem), pos = 0;
			while (take > 0) { int chunk = (int)Math.Min(1 << 20, take); ms.Write(vr.Read(checked(off + pos), chunk), 0, chunk); pos += chunk; take -= chunk; rem -= chunk; }
		}
		return ms.ToArray();
	}

	[System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle h, uint ctl, IntPtr inB, uint inS, ref STORAGE_DEVICE_NUMBER outB, uint outS, out uint ret, IntPtr ovl);

	// Physical disk number behind a volume letter (so we can block recovering onto the SAME physical disk being
	// scanned — the #1 way to overwrite the very data being recovered). Returns -1 if unknown.
	private static int PhysicalDiskOfVolume(char letter)
	{
		try
		{
			using var h = CreateFile($"\\\\.\\{char.ToUpperInvariant(letter)}:", GenericRead, 0x3u, IntPtr.Zero, 3u, 0u, IntPtr.Zero);
			if (h.IsInvalid) return -1;
			var sdn = new STORAGE_DEVICE_NUMBER();
			const uint IOCTL_STORAGE_GET_DEVICE_NUMBER = 0x2D1080;
			if (DeviceIoControl(h, IOCTL_STORAGE_GET_DEVICE_NUMBER, IntPtr.Zero, 0, ref sdn, (uint)System.Runtime.InteropServices.Marshal.SizeOf<STORAGE_DEVICE_NUMBER>(), out _, IntPtr.Zero))
				return sdn.DeviceNumber;
		}
		catch { }
		return -1;
	}

	// The volume's length in bytes, asked of the DEVICE. DriveInfo.TotalSize comes from the file system,
	// so it throws for exactly the volume this screen exists for - an unformatted or damaged one - and
	// the deep scan then fell back to a guessed 256 GB: it would stop two thirds of the way down a 1 TB
	// drive and report a finished scan, or run off the end of an 8 GB one.
	private static long VolumeLengthBytes(char letter)
	{
		const uint IOCTL_DISK_GET_LENGTH_INFO = 0x0007405Cu;
		try
		{
			using var h = CreateFile($"\\\\.\\{char.ToUpperInvariant(letter)}:", GenericRead, 0x3u, IntPtr.Zero, 3u, 0u, IntPtr.Zero);
			if (h.IsInvalid) return 0L;
			byte[] outBuf = new byte[8];
			if (DeviceIoControl(h, IOCTL_DISK_GET_LENGTH_INFO, null, 0, outBuf, outBuf.Length, out int got, IntPtr.Zero) && got >= 8)
				return Math.Max(0L, BitConverter.ToInt64(outBuf, 0));
		}
		catch { }
		return 0L;
	}

	/// <summary>A volume's total size: the device's number, the file system's when the device cannot be asked.</summary>
	private static long VolumeTotalBytes(char letter)
	{
		// The volume first: DriveInfo reports the space for files, which on FAT32/exFAT leaves out the FATs -
		// an image or deep scan of that length stops short of the end of the partition.
		long length = VolumeLengthBytes(letter);
		if (length > 0L) return length;
		try { return new DriveInfo(letter + ":").TotalSize; } catch { return 0L; }
	}

	// One answer to "can a list of files be read off this volume", returning the file system's name when
	// yes and null when no. The picker used to hold the only copy of this test and simply dropped every
	// volume that failed it - a RAW or unformatted one included, which is the case this screen exists for.
	private static string? RecoverableFsName(char letter)
	{
		try
		{
			var d = new DriveInfo(letter + ":");
			if (!d.IsReady) return null;
			string fmt = d.DriveFormat;
			foreach (string known in new[] { "NTFS", "exFAT", "FAT32", "FAT" })
				if (string.Equals(fmt, known, StringComparison.OrdinalIgnoreCase)) return fmt;
		}
		catch { }
		return null;
	}

	[System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
	private static extern bool GetVolumeNameForVolumeMountPoint(string lpszVolumeMountPoint, StringBuilder lpszVolumeName, uint cchBufferLength);

	private static int PhysicalDiskOfPath(string path)
	{
		// Resolve the path's REAL volume, not just its drive letter: a destination under a mounted folder (e.g.
		// C:\Mount\Data, where Data is a different volume) used to resolve to C:'s disk, so the same-disk check
		// compared the wrong disks and stayed silent.
		string? resolvedRoot = null;
		try
		{
			var root = new StringBuilder(320);
			if (GetVolumePathName(path, root, (uint)root.Capacity) && root.Length > 0)
			{
				string mountRoot = root.ToString();
				resolvedRoot = mountRoot;
				if (!mountRoot.EndsWith("\\")) mountRoot += "\\";
				var guid = new StringBuilder(320);
				if (GetVolumeNameForVolumeMountPoint(mountRoot, guid, (uint)guid.Capacity) && guid.Length > 0)
				{
					using var h = CreateFile(guid.ToString().TrimEnd('\\'), GenericRead, 0x3u, IntPtr.Zero, 3u, 0u, IntPtr.Zero);
					if (!h.IsInvalid)
					{
						var sdn = new STORAGE_DEVICE_NUMBER();
						const uint IOCTL_STORAGE_GET_DEVICE_NUMBER = 0x2D1080;
						if (DeviceIoControl(h, IOCTL_STORAGE_GET_DEVICE_NUMBER, IntPtr.Zero, 0, ref sdn, (uint)System.Runtime.InteropServices.Marshal.SizeOf<STORAGE_DEVICE_NUMBER>(), out _, IntPtr.Zero))
							return sdn.DeviceNumber;
					}
				}
			}
		}
		catch { }
		// Falling back to the drive letter is only honest when the path IS that letter's own volume. A folder mounted
		// from another volume (C:\Mount\Recovery) or a network share would otherwise be reported as C:'s disk - a
		// confident wrong answer in place of "unknown", which is what the callers' fail-safe is built for.
		char letter = char.ToUpperInvariant(Path.GetPathRoot(path)?.FirstOrDefault() ?? '\0');
		if (letter < 'A' || letter > 'Z') return -1;
		if (resolvedRoot != null && resolvedRoot.TrimEnd('\\').Length > 2) return -1;
		return PhysicalDiskOfVolume(letter);
	}

	// Warns (with an override) if dest is on the SAME physical disk as the scanned source. Returns true only if the
	// user cancels — recovering onto the same disk is risky but must stay POSSIBLE (many users have only one disk).
	private bool BlocksSamePhysicalDisk(string destPath)
	{
		if (_lastScan == null || !string.IsNullOrEmpty(_lastScan.ImagePath)) return false; // image source: nothing to overwrite
		int src = PhysicalDiskOfVolume(_lastScan.Letter);
		int dst = PhysicalDiskOfPath(destPath);
		// Fail SAFE, not open. `src >= 0 && src == dst` skipped the warning entirely whenever a device number was
		// unknown (-1) — e.g. a Storage Spaces / dynamic or spanned source — which is precisely the case where the
		// recovery can overwrite the very data being recovered. Warn unless we can PROVE the disks are different;
		// the dialog still has an override, so a single-disk user is never blocked.
		bool provenSame = src >= 0 && src == dst;
		if (provenSame || src < 0 || dst < 0)
			// Use the softer "could not confirm" wording when a device number is UNKNOWN — the old text asserted as
			// FACT that the destination is the same disk, which is a lie when we simply couldn't tell them apart.
			return MessageBox.Show(L(provenSame ? "RfSameDiskBlocked" : "RfSameDiskUnsure"), L("RfFilesTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK;
		return false;
	}

	// Classic offset | hex | ascii dump of the first bytes of a selected file.
	private static string FormatHexDump(byte[] b)
	{
		var sb = new StringBuilder();
		for (int i = 0; i < b.Length; i += 16)
		{
			sb.Append(i.ToString("X4")).Append("  ");
			int n = Math.Min(16, b.Length - i);
			for (int j = 0; j < 16; j++) sb.Append(j < n ? b[i + j].ToString("X2") + " " : "   ");
			sb.Append(' ');
			for (int j = 0; j < n; j++) { byte c = b[i + j]; sb.Append(c >= 32 && c < 127 ? (char)c : '.'); }
			sb.Append('\n');
		}
		return sb.ToString();
	}

	// ---- Thumbnail gallery: see recovered/carved photos as pictures instead of "deepscan_00012.jpg" ----
	private void RecoverGallery_Click(object sender, RoutedEventArgs e)
	{
		if (_lastScan == null) { return; }
		// Recoverable, like every other answer to what can be picked - and say which kind of empty this is:
		// "no photos here" and "photos whose data is gone" are different news.
		var photos = VisibleRecoverFiles().Where(f => IsPreviewableImage(f.Name)).ToList();
		var media = photos.Where(f => f.Recoverable).ToList();
		if (media.Count == 0)
		{
			if (RecoverStatusText != null)
				RecoverStatusText.Text = L(photos.Count > 0 ? "RfGalleryNoneLeft" : "RfGalleryNone");
			return;
		}
		ShowRecoverGallery(media);
	}

	private void ShowRecoverGallery(List<DeletedFile> media)
	{
		const int CAP = 400;
		bool capped = media.Count > CAP;
		var show = capped ? media.Take(CAP).ToList() : media;
		var snap = _lastScan!;
		var white = System.Windows.Media.Brushes.White;
		var muted = (System.Windows.Media.Brush)FindResource("MutedBrush");
		var accent = (System.Windows.Media.Brush)FindResource("BlueBrush");
		var clearB = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(40, 255, 255, 255));
		var outer = new StackPanel();
		if (capped) outer.Children.Add(new TextBlock { Text = string.Format(L("AnGalleryCap"), CAP, media.Count), Foreground = (System.Windows.Media.Brush)FindResource("OrangeBrush"), FontSize = 12, Margin = new Thickness(2, 0, 0, 8), TextWrapping = TextWrapping.Wrap });
		outer.Children.Add(new TextBlock { Text = L("RfGalleryTip"), Foreground = muted, FontSize = 12, Margin = new Thickness(2, 0, 0, 6), TextWrapping = TextWrapping.Wrap });
		var wrap = new WrapPanel();
		outer.Children.Add(wrap);
		var win = new System.Windows.Window { Title = L("RfGalleryTitle"), Width = 980, Height = 700, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x0B, 0x12, 0x20)) };
		var handlers = new List<(DeletedFile f, System.ComponentModel.PropertyChangedEventHandler h)>();
		var toLoad = new List<(DeletedFile f, Image img)>();
		foreach (var f in show)
		{
			var img = new Image { Height = 140, Stretch = System.Windows.Media.Stretch.Uniform, Margin = new Thickness(0, 0, 0, 6) };
			var sp = new StackPanel();
			sp.Children.Add(img);
			sp.Children.Add(new TextBlock { Text = f.Name, Foreground = white, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 156 });
			sp.Children.Add(new TextBlock { Text = f.SizeText, Foreground = muted, FontSize = 10 });
			var chk = new CheckBox { Content = L("RfGalleryRecover"), Foreground = white, FontSize = 11, Margin = new Thickness(0, 4, 0, 0) };
			chk.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, new System.Windows.Data.Binding("Selected") { Source = f, Mode = System.Windows.Data.BindingMode.TwoWay });
			sp.Children.Add(chk);
			var tile = new Border { Width = 170, Margin = new Thickness(6), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(3), Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0x29, 0x3B)), Padding = new Thickness(6), Child = sp };
			var fr = f;
			void Upd() => tile.BorderBrush = fr.Selected ? accent : clearB;
			Upd();
			System.ComponentModel.PropertyChangedEventHandler h = (_, ev) => { if (ev.PropertyName == "Selected") win.Dispatcher.Invoke(Upd); };
			fr.PropertyChanged += h; handlers.Add((fr, h));
			tile.MouseLeftButtonDown += (_, ev) => { if (ev.ClickCount == 2) RecoverGrid.SelectedItem = fr; };
			wrap.Children.Add(tile);
			toLoad.Add((f, img));
		}
		win.Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(12), Content = outer };
		var cts = new System.Threading.CancellationTokenSource();
		_ = LoadRecoverThumbsAsync(toLoad, snap, cts.Token);
		win.Closed += (_, __) => { try { cts.Cancel(); } catch { } foreach (var (ff, hh) in handlers) ff.PropertyChanged -= hh; UpdateRecoverSelectionInfo(); };
		win.Show();
	}

	// Decodes carved/recovered image bytes into thumbnails one at a time (serial -> bounded random I/O on a
	// possibly-failing drive); truncated/garbage carves simply fail to decode and stay blank.
	private async Task LoadRecoverThumbsAsync(List<(DeletedFile f, Image img)> items, NtfsScanResult snap, System.Threading.CancellationToken ct)
	{
		foreach (var (f, img) in items)
		{
			if (ct.IsCancellationRequested) return;
			try
			{
				int max = (int)Math.Min(f.Size <= 0 ? 600_000 : f.Size, 600_000);
				byte[] data = await Task.Run(() => ReadFileBytes(f, snap, max), ct);
				if (ct.IsCancellationRequested) return;
				var bmp = new System.Windows.Media.Imaging.BitmapImage();
				using (var ms = new MemoryStream(data))
				{
					bmp.BeginInit();
					bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
					bmp.CreateOptions = System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat;
					FitDecodeTo(bmp, ms, 160);
					bmp.StreamSource = ms;
					bmp.EndInit();
				}
				bmp.Freeze();
				img.Dispatcher.Invoke(() => img.Source = bmp);
			}
			catch { }
		}
	}

	private async void RecoverButton_Click(object sender, RoutedEventArgs e)
	{
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (_lastScan == null) return;
		if (!await ScannedVolumeStillThereAsync()) return;
		var picked = PickedRecoverFiles().ToList();
		if (picked.Count == 0) { MessageBox.Show(L("RfPickFile"), L("RfFilesTitle"), MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }

		string outDir;
		using (var dlg = new Forms.FolderBrowserDialog { Description = L("RfFolderDesc") })
		{
			if (dlg.ShowDialog() != Forms.DialogResult.OK) return;
			outDir = dlg.SelectedPath;
		}
		if (string.IsNullOrWhiteSpace(outDir)) return;
		if (BlocksSamePhysicalDisk(outDir)) return; // warn (with override) if the destination is the same physical disk

		int ok = 0, fail = 0;
		try
		{
			stopRequested = false; _progressFullRange = true;
			// RecoverPickedToDir already honours stopRequested per file, but the Stop button stayed greyed out — so
			// a long recovery off a failing drive (seconds of retries per unreadable run) could not be stopped at all.
			RecoverStopButton.IsEnabled = true;
			SetBusy(busy: true, string.Format(L("RfRecBusy"), picked.Count));
			ProgressBar.Value = 0.0;
			progressTotalGiB = 0.0; progressDoneGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
			operationStopwatch.Restart(); operationTimer.Start();
			Directory.CreateDirectory(outDir);
			var scan = _lastScan;

			var rr = await Task.Run(() => RecoverPickedToDir(picked, scan, outDir));
			ok = rr.Ok; fail = rr.Fail;
			int partialCount = rr.Partial;
			int emptyCount = rr.Empty;
			// Files after a Stop are never attempted: they are not ok, not partial, not failed. Without this the
			// message read "Recovered 3 of 50 files" and nothing else, and a person reads that as "the other 47"
			// could not be recovered - when they were never tested. The deep scan one step earlier already
			// refuses to let a stopped run look like a complete one; this is the same thing for the recovery.
			bool stopped = stopRequested;
			int skipped = Math.Max(0, picked.Count - (rr.Ok + rr.Partial + rr.Fail));

			if (!stopRequested) ProgressBar.Value = 100.0;
			SetBusy(busy: false);
			NotifyOperationDone(ok > emptyCount);   // a file recovered as nothing but zeros is not a success worth announcing
			if (MessageBox.Show(string.Format(L("RfRecDoneHead"), ok, picked.Count, outDir)
					+ (stopped && skipped > 0 ? string.Format(L("RfRecStoppedNote"), skipped) : "")
					+ (emptyCount > 0 ? string.Format(L("RfRecEmptyNote"), emptyCount) : "")
					+ (partialCount > 0 ? string.Format(L("RfRecPartialNote"), partialCount) : "")
					+ (fail > 0 ? string.Format(L("RfRecFailNote"), fail) : "")
					+ (rr.Clean < picked.Count ? L("RfRecRetryNote") : "") + L("RfRecOpenFolder"),
					L("RfFilesTitle"), MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
				try { Process.Start(new ProcessStartInfo(outDir) { UseShellExecute = true }); } catch { }
		}
		// Tidy the row HERE, not in the finally. A failure ends the run abnormally, exactly like the Stop that
		// SetBusy already resets for (14682) - but ShowError is modal TWICE (the error, then the report offer) and
		// both pump messages, so anything left to the finally happens after the user has read them: the timer keeps
		// repainting a Remaining derived from elapsed and the bar percentage alone (15198) behind the dialogs, and
		// the Elapsed the reset would render ends up inflated by however long they stayed open. Clearing StatusText
		// as well is what the checksum flow does (837); without it "Recovering N files..." sits directly above a
		// zeroed bar - the three-widget contradiction SetBusy's own comment condemns.
		catch (Exception ex)
		{
			operationTimer.Stop(); operationStopwatch.Stop();
			ResetProgressWidgets();
			StatusText.Text = L("SxReady");
			NotifyOperationDone(false); ShowError(L("RfRecFailed"), ex);
		}
		finally { operationTimer.Stop(); operationStopwatch.Stop(); _progressFullRange = false; RecoverStopButton.IsEnabled = false; SetBusy(busy: false); }
	}

	// Recovers the picked files into outDir, rebuilding their original folder structure. Runs on a worker thread.
	private (int Ok, int Partial, int Fail, int Empty, int Clean) RecoverPickedToDir(List<DeletedFile> picked, NtfsScanResult scan, string outDir)
	{
		int ok = 0, partial = 0, fail = 0, empty = 0;
		var recovered = new List<DeletedFile>();   // the clean ones, unticked in one pass at the end
		using var vr = OpenSource(scan);
		var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		for (int i = 0; i < picked.Count; i++)
		{
			if (stopRequested) break;
			var f = picked[i];
			string relDir = SanitizeRelativeDir(f.Path);
			string targetDir = string.IsNullOrEmpty(relDir) ? outDir : Path.Combine(outDir, relDir);
			// A junction or link already inside the chosen folder would carry the file to wherever it points - possibly
			// the volume being recovered from, which the same-disk check never looked at. Keep it in the chosen folder.
			if (!string.Equals(targetDir, outDir, StringComparison.OrdinalIgnoreCase) && CrossesReparsePoint(outDir, targetDir)) targetDir = outDir;
		// Checked BEFORE the folder is made: creating missing folders through a junction would build them on the far side (the volume being recovered, say).
			try { Directory.CreateDirectory(targetDir); } catch { targetDir = outDir; }
			if (!string.Equals(targetDir, outDir, StringComparison.OrdinalIgnoreCase) && CrossesReparsePoint(outDir, targetDir)) targetDir = outDir;
			string safe = string.Concat((f.Name ?? "recovered").Split(Path.GetInvalidFileNameChars()));
			if (string.IsNullOrWhiteSpace(safe)) safe = "recovered_" + i;
			safe = MakeNonReservedFileName(safe);   // NUL/CON/AUX/PRN/COM1.../LPT1... open a DEVICE, not a file — prefix them
			string outPath = Path.Combine(targetDir, safe);
			int dup = 1;
			// Directory.Exists too: a recovered Recycle Bin FOLDER would otherwise merge into an existing folder of
			// the same name and overwrite its files instead of getting a " (1)" suffix like a colliding file does.
			while (used.Contains(outPath) || File.Exists(outPath) || Directory.Exists(outPath))
			{
				string baseName = Path.GetFileNameWithoutExtension(safe);
				string ext = Path.GetExtension(safe);
				outPath = Path.Combine(targetDir, $"{baseName} ({dup++}){ext}");
			}
			used.Add(outPath);
			// What this row will say once the recovery has touched it. The four counters the caller prints
			// cannot name a row, and this column was still showing the estimate from before the recovery ran,
			// so a file that came back empty looked exactly like one that came out whole.
			string key; string kind; int percent; bool clean = false;
			try
			{
				long written = RecoverOne(vr, f, scan, outPath, out bool allZero);
				// A short write means the data was unreadable or already overwritten. KEEP the partial file (half a
				// photo still beats nothing) but never count it as a clean recovery — reporting truncated data as
				// "recovered" is exactly what makes a user delete the only surviving copy.
				bool whole = f.Size <= 0 || written >= f.Size;
				if (!whole) partial++; else ok++;
				// Counted SEPARATELY, not instead: the file was written at its full length, so it is not a partial
				// recovery - it is a full-length recovery of nothing, and the user has to be told which one they got.
				if (allZero) empty++;
				// A full-length file of zeros is not a recovery either, so it does not get a clean row. It keeps its
				// tick for the same reason a partial one does: the same row off a disk image of a failing drive is
				// a different attempt, and the tick is what carries it there. RfStEmptyOut, not RfStEmpty: that one
				// means the file was zero bytes before anyone deleted it, which is the opposite news.
				key = allZero ? "RfStEmptyOut" : whole ? "RfStDone" : "RfStPartialOut";
				// The percentage after a recovery is the fraction of the expected length that was actually written -
				// a statement about the read, not a promise that a carved photo decodes.
				kind = allZero ? "bad" : whole ? "good" : "warn";
				percent = allZero ? 0 : whole ? 100 : (int)(f.Size > 0 ? written * 100L / f.Size : 0L);
				clean = whole && !allZero;
			}
			catch (Exception rex)
			{
				// Keep whatever reached the disk. A read that FAILS part-way is the same situation as one that comes
				// up short - a dying drive - and the short-read path above deliberately keeps its partial file for
				// exactly that reason. Deleting here discarded the only bytes that had been rescued, off the very
				// drive this tool exists for, and then reported the file as unrecoverable.
				long salvaged = 0;
				if (!IsNameAlreadyTaken(rex)) { try { if (File.Exists(outPath)) salvaged = new FileInfo(outPath).Length; } catch { } }
				if (salvaged > 0) { partial++; key = "RfStPartialOut"; kind = "warn"; percent = (int)(f.Size > 0 ? Math.Min(99L, salvaged * 100L / f.Size) : 0L); }
				else
				{
					fail++;
					// Delete only what this run created. The name was free when it was chosen; if another program took it since, CreateNew
					// refused and the file at outPath is theirs, not a half-written copy of ours.
					if (!IsNameAlreadyTaken(rex)) { try { if (File.Exists(outPath)) File.Delete(outPath); } catch { } }
					// RecoverOne's own refusal, in the row that caused it. It carries the one piece of advice that
					// can fix this row - scan the drive again - and it has never reached anybody, because this
					// catch turned it into fail++ and the counter has nowhere to put a sentence.
					key = rex is NoRecoveryPayloadException ? "RfStNoPayload" : "RfStFailOut";
					kind = "bad"; percent = 0;
				}
			}
			if (clean) recovered.Add(f);
			int pct = (int)((i + 1) * 100.0 / picked.Count);
			// The stamp rides along in the round trip the progress bar already costs. Status raises its own
			// PropertyChanged but not the selection line's, which only listens for Selected.
			Dispatcher.Invoke(() =>
			{
				ProgressBar.Value = pct;
				f.StatusKey = key; f.StatusKind = kind; f.RecoverPercent = percent;
			});
		}
		// Untick the clean ones in ONE bulk pass, the way Select all/none already do: each untick raises
		// PropertyChanged, and the selection line behind it walks the whole scan three times, so unticking
		// 2,000 rows of a 200,000-row deep scan one at a time is the same O(n^2) freeze _suppressRecoverSelUpdate
		// was introduced for. What stays ticked afterwards is exactly the set worth another attempt - which is
		// what RfRecStoppedNote has been telling the user to do all along, while a stopped run in fact left
		// every row ticked, the recovered ones included.
		if (recovered.Count > 0)
			Dispatcher.Invoke(() =>
			{
				_suppressRecoverSelUpdate = true;
				try { foreach (var done in recovered) done.Selected = false; }
				finally { _suppressRecoverSelUpdate = false; }
				UpdateRecoverSelectionInfo();
			});
		// Clean, not Ok: a write that is WHOLE but all zeros counts as ok and is NOT clean, and the caller's
		// retry hint has to agree with what is left ticked - which is this same list.
		return (ok, partial, fail, empty, recovered.Count);
	}

	// Recover selected files straight into a single .zip archive (recovers to a temp folder, then compresses).
	private async void RecoverZip_Click(object sender, RoutedEventArgs e)
	{
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (_lastScan == null) return;
		if (!await ScannedVolumeStillThereAsync()) return;
		var picked = PickedRecoverFiles().ToList();
		if (picked.Count == 0) { MessageBox.Show(L("RfPickFile"), L("RfFilesTitle"), MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }

		string zipPath;
		var dlg = new Microsoft.Win32.SaveFileDialog { Filter = L("RfFltZip") + " (*.zip)|*.zip", FileName = "DriveForge-recovered.zip", Title = L("RecoverZipTitle") };
		if (dlg.ShowDialog(this) != true) return;
		zipPath = dlg.FileName;
		// A raw image opened as the source is picked from a list of all files, so "recovered.zip" can BE the image. The
		// archive step deletes whatever sits at this path first - that would be the only complete copy of the disk.
		if (!string.IsNullOrEmpty(_lastScan.ImagePath) && IsSameFile(_lastScan.ImagePath, zipPath))
		{ MessageBox.Show(L("ZipIsSource"), L("RfFilesTitle"), MessageBoxButton.OK, MessageBoxImage.Warning); return; }
		if (BlocksSamePhysicalDisk(zipPath)) return; // warn (with override) if writing onto the same physical disk

		// The selection is staged to a temp folder beside the zip and then compressed, so the destination needs
		// room for roughly the data twice (temp copy + zip). Warn before filling the drive.
		try
		{
			long need = SaturatingSum(picked.Select(f => f.Size));
			string root = Path.GetPathRoot(zipPath) ?? "";
			if (!string.IsNullOrEmpty(root))
			{
				long free = new DriveInfo(root).AvailableFreeSpace;
				if (free < SaturatingDouble(need))
				{
					if (MessageBox.Show(string.Format(L("RfZipMayNotFit"), FormatBytes(need), FormatBytes(SaturatingDouble(need)), FormatBytes(free)),
							L("RfFilesTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
						return;
				}
			}
		}
		catch { }

		string temp = Path.Combine(Path.GetDirectoryName(zipPath) ?? Path.GetTempPath(), "DriveForge-zip-" + Guid.NewGuid().ToString("N"));
		int ok = 0, fail = 0, partialCount = 0;   // partialCount lives OUT here so the catch can see it (temp holds the only copies)
		bool keepTemp = false;   // set if the ZIP step fails — the recovered files live in temp and are the only copies
		try
		{
			stopRequested = false; _progressFullRange = true;
			RecoverStopButton.IsEnabled = true;   // the copy loop honours stopRequested — let the user actually reach it
			SetBusy(busy: true, string.Format(L("RfZipBusy"), picked.Count));
			ProgressBar.Value = 0.0;
			progressTotalGiB = 0.0; progressDoneGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
			operationStopwatch.Restart(); operationTimer.Start();
			Directory.CreateDirectory(temp);
			var scan = _lastScan;
			var rr = await Task.Run(() => RecoverPickedToDir(picked, scan, temp));
			ok = rr.Ok; fail = rr.Fail; partialCount = rr.Partial;
			int emptyCount = rr.Empty;
			// Same as the folder recovery: the files after a Stop are never attempted, and saying only how many
			// came back invites the reader to treat the rest as unrecoverable. They were not tested.
			bool stopped = stopRequested;
			int skipped = Math.Max(0, picked.Count - (rr.Ok + rr.Partial + rr.Fail));
			// Partial files are real files on disk — archive them too, and report them separately from clean ones.
			// Zip whatever was recovered EVEN IF the user hit Stop: the temp folder holds the only copies, and the
			// finally deletes it — skipping the zip on stop would silently destroy every file recovered so far.
			bool zipMade = false;
			if (ok + partialCount > 0)
			{
				SetBusy(busy: true, L("RfZipCompress"));
				// Built beside the target and moved over it only when complete: deleting the old archive first meant a full
				// disk or a pulled cable in the middle left neither the old archive nor the new one.
				string building = zipPath + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".dfnew";   // a name nothing else has: never a file that was already there (the image being recovered from, say)
				try
				{
					await Task.Run(() =>
					{
						System.IO.Compression.ZipFile.CreateFromDirectory(temp, building, System.IO.Compression.CompressionLevel.Optimal, false);
						File.Move(building, zipPath, overwrite: true);
					});
				}
				catch { try { if (File.Exists(building)) File.Delete(building); } catch { } throw; }
				zipMade = true;
			}
			ProgressBar.Value = stopped ? ProgressBar.Value : 100.0;
			SetBusy(busy: false);
			NotifyOperationDone(ok > emptyCount);   // a file recovered as nothing but zeros is not a success worth announcing
			if (!zipMade)
			{
				// Nothing was archived, so there is no file to show: pointing Explorer at the path would select an OLD archive.
				MessageBox.Show(L("ZipNothingMade") + (fail > 0 ? string.Format(L("RfRecFailNote"), fail) : ""), L("RfFilesTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
				return;
			}
			if (MessageBox.Show(string.Format(L("RfZipDoneHead"), ok, picked.Count, zipPath)
					+ (stopped && skipped > 0 ? string.Format(L("RfRecStoppedNote"), skipped) : "")
					+ (emptyCount > 0 ? string.Format(L("RfRecEmptyNote"), emptyCount) : "")
					+ (partialCount > 0 ? string.Format(L("RfRecPartialNote"), partialCount) : "")
					+ (fail > 0 ? string.Format(L("RfRecFailNote"), fail) : "")
					+ (rr.Clean < picked.Count ? L("RfRecRetryNote") : "") + L("RfZipShowExplorer"),
					L("RfFilesTitle"), MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
				try { Process.Start(new ProcessStartInfo(ResolveSystemTool("explorer.exe"), $"/select,\"{zipPath}\"") { UseShellExecute = true }); } catch { }
		}
		catch (Exception ex)
			{
				// Row first, before the modal - the zip step can fail long after the bar last moved. The keepTemp rescue
				// below is untouched: those files are the only recovered copies.
				operationTimer.Stop(); operationStopwatch.Stop();
				ResetProgressWidgets();
				StatusText.Text = L("SxReady");
				NotifyOperationDone(false);
				// The files were already recovered into temp; only the ZIP step failed (usually a full disk). Deleting
				// temp in the finally would destroy the ONLY recovered copies — keep it and open it for the user.
				// Judged by what is IN the folder, not by the counters: those are only filled in when the copy step returns, so
				// an error part-way through left them at zero and the finally below deleted every file already recovered.
				// Failed outputs are deleted as they fail, so anything that is there is a real file.
				keepTemp = Directory.Exists(temp) && Directory.EnumerateFileSystemEntries(temp).Any();
				ShowError(L("RfZipFailed"), ex);
				if (keepTemp) { try { Process.Start(new ProcessStartInfo(temp) { UseShellExecute = true }); } catch { } }
			}
		finally { operationTimer.Stop(); operationStopwatch.Stop(); _progressFullRange = false; RecoverStopButton.IsEnabled = false; SetBusy(busy: false); try { if (!keepTemp && Directory.Exists(temp)) Directory.Delete(temp, true); } catch { } }
	}

	// Save the current scan results to a .dfscan file so they can be reopened later without re-scanning.
	private void RecoverSaveSession_Click(object sender, RoutedEventArgs e)
	{
		// A scan still in flight — even a PAUSED one — has not published its result to _lastScan yet (that happens
		// only when the scan task returns). Saving here silently wrote the PREVIOUS scan and threw the running one
		// away. Require Stop first: stopping publishes the partial scan together with its resume checkpoint, which
		// is exactly what makes save-now / continue-later work.
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (_lastScan == null || _lastScan.Files.Count == 0) { if (RecoverStatusText != null) RecoverStatusText.Text = L("SessionNothing"); return; }
		var dlg = new Microsoft.Win32.SaveFileDialog { Filter = L("RfFltScan") + " (*.dfscan)|*.dfscan", FileName = "recovery-session.dfscan", Title = L("SessionSaveTitle") };
		if (dlg.ShowDialog(this) != true) return;
		// Saving over the opened disk image would destroy it; saving onto the scanned drive can overwrite the very
		// deleted data the session is about. The second is a warning with an override, like every other write here.
		if (!string.IsNullOrEmpty(_lastScan.ImagePath) && IsSameFile(_lastScan.ImagePath, dlg.FileName))
		{ MessageBox.Show(L("ZipIsSource"), L("RfFilesTitle"), MessageBoxButton.OK, MessageBoxImage.Warning); return; }
		if (BlocksSamePhysicalDisk(dlg.FileName)) return;
		try { SaveSession(dlg.FileName); if (RecoverStatusText != null) RecoverStatusText.Text = string.Format(L("SessionSaved"), _lastScan.Files.Count); }
		catch (Exception ex) { ShowError(L("RfSessionSaveFail"), ex); }
	}

	// Reopen a saved .dfscan file and repopulate the grid; recovery works again because it reopens the same source.
	// If the saved scan was a deep scan that was paused/stopped partway, offer to CONTINUE it from the checkpoint.
	private async void RecoverOpenSession_Click(object sender, RoutedEventArgs e)
	{
		// Without this guard a session load could replace _lastScan and the grid WHILE a scan was running, so the
		// running scan's rows and the loaded ones mixed and a recovery could read from the wrong source.
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		var dlg = new Microsoft.Win32.OpenFileDialog { Filter = L("RfFltScan") + " (*.dfscan)|*.dfscan", Title = L("SessionOpenTitle") };
		if (dlg.ShowDialog(this) != true) return;
		NtfsScanResult scan;
		try
		{
			scan = LoadSession(dlg.FileName);
			_lastScan = scan; _scannedVolume = null;
			RecoverGrid.ItemsSource = scan.Files;
			ApplyRecoverFilter();
			WatchRecoverRows(scan.Files);
			PopulateRecoverTypes();
			UpdateRecoverSelectionInfo();
			if (RecoverStatusText != null) RecoverStatusText.Text = string.Format(L("SessionLoaded"), scan.Files.Count, string.IsNullOrEmpty(scan.ImagePath) ? scan.Letter + ":" : Path.GetFileName(scan.ImagePath))
				+ (scan.DeepPartial ? " " + string.Format(L("RfDeepPartialSuffix"), FormatBytes(scan.ResumeOffset)) : "")
				+ (scan.Truncated ? " " + string.Format(L("RfCappedSuffix"), MaxRecoverEntries) : "");
		}
		catch (Exception ex) { ShowError(L("RfSessionOpenFail"), ex); return; }

		// An older session has no record of which drive it came from, so the letter alone cannot say it is still the same one. Ask, and
		// only on a yes does anything get read from that letter; a no leaves the list to look at but refuses every read.
		if (scan.NeedsConfirmation)
		{
			string described = "-";
			try { var di = new DriveInfo(scan.Letter + ":"); if (di.IsReady) described = $"\"{di.VolumeLabel}\", {FormatBytes(di.TotalSize)}, {di.DriveFormat}"; } catch { }
			if (MessageBox.Show(this, string.Format(L("RfNoFingerprintAsk"), scan.Letter, described), L("RfFilesTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
				scan.NeedsConfirmation = false;
			else return;   // no resume offer either: that would read the same unconfirmed drive
		}

		if (scan.DeepPartial && scan.ResumeOffset > 0 && (scan.Letter != '\0' || !string.IsNullOrEmpty(scan.ImagePath)) && !isBusy)
		{
			if (MessageBox.Show(this, string.Format(L("RfResumePrompt"), FormatBytes(scan.ResumeOffset)), L("RfFilesTitle"), MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
				await ResumeDeepScanAsync(scan);
		}
	}

	// Continues a paused/stopped deep scan from its saved byte offset, appending newly-carved files to the loaded set.
	private async Task ResumeDeepScanAsync(NtfsScanResult loaded)
	{
		bool isImage = !string.IsNullOrEmpty(loaded.ImagePath);
		if (!isImage && !IsAdministrator()) { MessageBox.Show(L("RfAdminDeep"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		int startCount = loaded.Files.Count(f => f.Carved);
		long startOffset = loaded.ResumeOffset;
		if (!TryEnterRecoverScan()) return;   // before the CTS below is replaced: it belongs to a scan that may be running
		_recoverCts?.Dispose(); _recoverCts = new CancellationTokenSource();
		bool failed = false;
		try
		{
			RecoverButton.IsEnabled = false; RecoverScanButton.IsEnabled = false; RecoverDeepScanButton.IsEnabled = false; RecoverStopButton.IsEnabled = true;
			_recoverPaused = false;
			if (RecoverPauseButton != null) { RecoverPauseButton.IsEnabled = true; RecoverPauseButton.Content = L("BtnPause"); }
			stopRequested = false; _progressFullRange = true; _progressFixedTotal = true;
			long dtotal;
			if (isImage) { try { dtotal = new FileInfo(loaded.ImagePath).Length; } catch { dtotal = 0; } }
			else dtotal = VolumeTotalBytes(loaded.Letter);
			if (dtotal <= 0) dtotal = 256L << 30;
			// The bar only ever ADVANCES (UpdateProgressStats never retreats it), so a resume started after any
			// operation that ended at 100% used to show a full bar and "100%" for the entire scan — and because
			// percent >= 99.95 also suppresses the ETA, "Remaining" stayed --:--:-- the whole time. Start it at zero
			// and let the first tick lift it to the true resume fraction. Clearing progressSpeedMb matters for the
			// same reason every other progress-driving flow in this file clears it: otherwise the first estimate is
			// derived from the PREVIOUS operation's throughput.
			ProgressBar.Value = 0.0;
			progressTotalGiB = dtotal / 1073741824.0; progressDoneGiB = startOffset / 1073741824.0;
			progressSpeedMb = 0.0; _speedWindow.Clear();
			operationStopwatch.Restart(); operationTimer.Start();
			SetBusy(busy: true, L("RfDeepRunning"));
			var token = _recoverCts.Token;
			var more = isImage
				? await Task.Run(() => DeepScanImage(loaded.ImagePath, token, _ => { }, startOffset, startCount, CarvedUntil(loaded.Files, startOffset)))
				: await Task.Run(() => DeepScan(loaded.Letter, token, _ => { }, startOffset, startCount, loaded.BootSig, CarvedUntil(loaded.Files, startOffset)));
			operationTimer.Stop(); operationStopwatch.Stop();
			// The resumed pass runs with its OWN independent MaxRecoverEntries budget, so appending it whole could
			// take the grid to twice the cap the limit exists to enforce. Only take what still fits.
			int room = Math.Max(0, MaxRecoverEntries - loaded.Files.Count);
			var added = more.Files.Count > room ? more.Files.Take(room).ToList() : more.Files;
			if (more.Files.Count > room || more.Truncated) loaded.Truncated = true;   // results were left out: say so
			loaded.Files.AddRange(added);
			loaded.ResumeOffset = more.ResumeOffset; loaded.DeepPartial = more.DeepPartial;
			_lastScan = loaded; _scannedVolume = null;   // a saved session was made earlier: nothing to compare the volume with
			RecoverGrid.ItemsSource = loaded.Files;
			ApplyRecoverFilter();
			WatchRecoverRows(added);
			// Same honesty rule as the first pass: a stopped resume did not finish the drive either.
			if (more.DeepPartial)
			{
				if (RecoverStatusText != null) RecoverStatusText.Text = string.Format(L("RfDeepFoundPartial"), loaded.Files.Count, FormatBytes(more.ResumeOffset));
			}
			else
			{
				progressDoneGiB = progressTotalGiB;
				if (RecoverStatusText != null) RecoverStatusText.Text = string.Format(L("RfDeepFound"), loaded.Files.Count);
				ProgressBar.Value = 100.0; if (ProgressPercentText != null) ProgressPercentText.Text = "100%";
				UpdateProgressStats();   // refresh the stats LINE too — the timer has stopped, so nothing else will
			}
			SetBusy(busy: false);
		}
		catch (Exception ex) { failed = true; ShowError(L("RfDeepFailed"), ex); }
		finally
		{
			_recoverScanEntered = false;
			operationTimer.Stop(); operationStopwatch.Stop();
			_progressFullRange = false; _progressFixedTotal = false; _recoverPaused = false; SetBusy(busy: false);
			RecoverScanButton.IsEnabled = true; RecoverDeepScanButton.IsEnabled = true; RecoverStopButton.IsEnabled = false;
			if (RecoverPauseButton != null) { RecoverPauseButton.IsEnabled = false; RecoverPauseButton.Content = L("BtnPause"); }
			if (failed && RecoverStatusText != null) RecoverStatusText.Text = "";
			UpdateRecoverSelectionInfo();
		}
	}

	// Win32 reserved device names: writing to "aux.jpg" opens the AUX device, not a file, so the recovered data goes
	// nowhere (or throws). Prefix any name whose base is a reserved device (with or without extension) with '_'.
	private static readonly HashSet<string> _reservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
	{
		"CON","PRN","AUX","NUL","COM1","COM2","COM3","COM4","COM5","COM6","COM7","COM8","COM9",
		"LPT1","LPT2","LPT3","LPT4","LPT5","LPT6","LPT7","LPT8","LPT9",
	};

	private static string MakeNonReservedFileName(string name)
	{
		int dot = name.IndexOf('.');
		string stem = dot < 0 ? name : name.Substring(0, dot);
		if (_reservedDeviceNames.Contains(stem.TrimEnd(' ', '.'))) return "_" + name;
		if (name.EndsWith(".") || name.EndsWith(" ")) name = name.TrimEnd('.', ' ') + "_"; // trailing dot/space is also illegal
		return string.IsNullOrEmpty(name) ? "recovered" : name;
	}

	// Cleans a recovered file's folder path into a safe relative directory (drops drive letters, invalid chars).
	private static string SanitizeRelativeDir(string? path)
	{
		if (string.IsNullOrWhiteSpace(path)) return "";
		int slash = path.LastIndexOf('\\');
		string dir = slash > 0 ? path.Substring(0, slash) : "";
		if (string.IsNullOrEmpty(dir)) return "";
		var bad = Path.GetInvalidFileNameChars();
		var parts = dir.Split('\\', StringSplitOptions.RemoveEmptyEntries)
			.Select(seg => string.Concat(seg.Split(bad)).Trim())
			.Where(seg => seg.Length > 0 && seg != "." && seg != "..");
		return string.Join("\\", parts);
	}

}
