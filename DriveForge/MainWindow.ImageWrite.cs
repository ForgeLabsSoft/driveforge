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
	// Write a bootable ISO (Linux or any isohybrid image) to the USB as a raw disk image (dd-style).
	private async Task WriteIsoImageFlowAsync(DiskItem disk)
	{
		// Capture the source ONCE. sourcePath is a live field - the drop handler and the file picker both
		// reassign it - and two modal dialogs run between the size check and the write. Read live, the confirm
		// could name one image while the drive received another, whose size was never checked against it.
		string? src = sourcePath;
		if (string.IsNullOrWhiteSpace(src) || !File.Exists(src))
		{ MessageBox.Show(L("Mb024"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		long isoSize = new FileInfo(src).Length;
		// An empty file passes every size test, erases the drive, writes nothing and then "verifies" nothing against nothing.
		if (isoSize <= 0) { MessageBox.Show(L("Mb024"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		// ImageTargetRejection, not a copy of two of its tests. This is the DiskBox drive, and it used to be
		// vetted here by its own inline size check and its own source-on-target check - the same two lines, the
		// same comment, in a method whose owner says it exists so the rule cannot drift. What the copy did NOT
		// have is the ambiguity test: two identical drives that report no serial and no device path cannot be
		// told apart, so the duplicator greys them both out - and the one picked here was written to by NUMBER,
		// which is the exact thing that refusal exists to prevent. VerifyTargetDiskUnchangedAsync cannot close
		// it either; its own comment says the device path is "the only signal that survives" this case.
		string? rejection = ImageTargetRejection(disk, src, isoSize);
		if (rejection != null)
		{ MessageBox.Show(rejection, "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }

		// A Windows / WinPE ISO is not "isohybrid" — writing it raw usually won't boot. Warn and point to the
		// proper task. Only meaningful for an actual ISO: the probe works by mounting the file with
		// Mount-DiskImage, which cannot open a raw .img/.bin/.raw/.dd, so on those it would spend a PowerShell
		// launch to always answer "no". Skip it rather than pay for an answer we already know.
		bool sourceIsIso = string.Equals(Path.GetExtension(src), ".iso", StringComparison.OrdinalIgnoreCase);
		if (sourceIsIso && await LooksLikeWindowsIsoAsync(src))
		{
			if (MessageBox.Show(L("Mb025"),
					"DriveForge", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
				return;
		}

		// Several targets get their own confirmation. MbWriteIsoConfirm names ONE disk and bakes the erase warning
		// into its tail, so generalising it would mean retranslating a safety string in 17 languages; the
		// enumerating window replaces it, and the single-drive path below is untouched.
		if (DuplicateToManyCheck.IsChecked == true && _dupSelected.Count > 0)
		{
			await WriteIsoImageToManyFlowAsync(disk, src, isoSize);
			return;
		}

		string contents = await GetDiskContentsAsync(disk.Number);
		if (MessageBox.Show(string.Format(L("MbWriteIsoConfirm"), Path.GetFileName(src), FormatBytes(isoSize), disk.Number, disk.FriendlyName, FormatBytes(disk.Size), contents),
				L("MbWriteIsoTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
			return;

		// Re-confirm identity BEFORE the busy window. This bail is not an exception, so the catch never sees it and
		// the finally cannot tell it from a clean run: it used to leave "Writing the image to Disk N..." on screen
		// for an operation that never started. Checked here it leaves the UI exactly as the cancel returns above do,
		// and it is still the last thing before the write - nothing between here and RawWriteImageToDiskAsync awaits,
		// so no disk can renumber in the gap.
		if (!await VerifyTargetDiskUnchangedAsync(disk)) return; // make sure this is still the same physical drive

		// Read the read-back choice ONCE, here, while the UI is still idle. Everything below holds the busy state
		// from end to end and must never stop to ask a question.
		bool verifyAfterWrite = VerifyImageWriteCheck.IsChecked == true;
		// A single drive is a queue of ONE. The offline/write/online sequence, the progress accounting and the busy
		// state all live in exactly one place below, so adding more targets later cannot grow a second copy of them -
		// seventeen near-identical flows is how the last defect class got in.
		await RunImageWriteQueueAsync(new List<DiskItem> { disk }, src, isoSize, verifyAfterWrite,
			EjectWhenDoneCheck.IsChecked == true);
	}

	// Writes ONE image to ONE disk and puts that disk back. NEVER throws: every outcome, a failure included, comes
	// back as a value, so a queue can record it and move on without leaving this drive stranded offline. It owns
	// NOTHING process-wide except the offline/online pair for its own duration - not the busy state, not the
	// stopwatch, not the paired progress flags, not the completion chime, and no dialog of any kind. Everything
	// that must happen once per RUN rather than once per drive is in RunImageWriteQueueAsync.
	private async Task<DriveWriteResult> WriteImageToOneDiskAsync(DiskItem disk, string src, long isoSize,
		bool verifyAfterWrite, bool ejectWhenDone, bool silentIdentity, long doneBase, Action<bool> announce)
	{
		var watch = System.Diagnostics.Stopwatch.StartNew();
		string identity = (disk.Serial ?? "").Trim();
		DriveWriteResult Result(DriveWriteOutcome outcome) =>
			new DriveWriteResult(disk.Number, disk.FriendlyName, disk.Size, outcome) { Elapsed = watch.Elapsed, Identity = identity };

		// Re-confirm identity at THIS drive's turn, and ABOVE the try. The bail is not an exception, so the catch
		// never sees it and the finally cannot tell it from a clean run; `tookOffline` must stay false for a disk
		// nothing disturbed, because recovering a disk we never touched means changing someone else's drive state.
		// Nothing awaits between here and the write, so no disk can renumber in the gap.
		if (!await VerifyTargetDiskUnchangedAsync(disk, silentIdentity))
			return Result(stopRequested ? DriveWriteOutcome.NotAttempted : DriveWriteOutcome.IdentityChanged);
		// The prep step below issues `select disk N / clean / offline disk` with no stop check of its own - the
		// writer's first read of stopRequested is its loop condition, seconds later. The identity check above is a
		// full powershell launch and StopButton_Click puts its own confirm up before arming the flag, so without
		// this test a Stop pressed to SAVE the next drive is exactly what cleans it.
		if (stopRequested) return Result(DriveWriteOutcome.NotAttempted);

		bool ejected = false;      // set when we deliberately eject on the success path, so the finally net does not re-online (undo) the eject
		bool tookOffline = false;  // only once this drive is committed: the net below must never touch a disk we did not disturb
		bool onlined = false;
		bool leftOffline = false;
		DriveWriteResult result;
		try
		{
			announce(false);   // "Writing the image to Disk N..."
			tookOffline = true;   // from here on the disk really is ours to put back
			// Breadcrumb for a crash, a kill or a power cut between here and the re-online below: nothing runs this
			// method's finally then, and the drive stays hidden with no way for the user to know why. Written
			// synchronously on purpose - an await here would put a yield inside the gap this flow promises has none.
			// One line is enough: at most one disk in the queue is ever offline at a time.
			WriteImageOfflineMarker(disk);
			await RawWriteImageToDiskAsync(disk, src, isoSize, doneBase, () => announce(false));
			if (stopRequested)
			{
				result = Result(DriveWriteOutcome.Stopped);
			}
			else if (!verifyAfterWrite)
			{
				result = Result(DriveWriteOutcome.Written);
			}
			else
			{
				announce(true);   // "Verifying Disk N..."
				// VerifyRawWrite is synchronous and reads gigabytes: run on the UI thread it would freeze the window,
				// which is where Stop is clicked. The read-back is the SECOND half of this drive's slot, hence +isoSize.
				var (vok, mismatchAt) = await Task.Run(() => VerifyRawWrite(disk, src, isoSize, doneBase + isoSize));
				result = stopRequested ? Result(DriveWriteOutcome.VerifyStopped)
					: vok ? Result(DriveWriteOutcome.Verified)
					: (Result(DriveWriteOutcome.VerifyFailed) with { VerifyMismatchAt = mismatchAt });
			}

			// RawWriteImageToDiskAsync took the disk OFFLINE so Windows would not auto-mount the ISO's own ESP mid-
			// write/verify (corrupts the image + false-fails the read-back). Bring it back online (best-effort: a
			// diskpart hiccup here must not turn a good, flushed write into a failure - the finally net retries).
			// By number, so only once the number is shown to still be this disk: onlining whichever disk holds it now would override an offline state somebody chose.
			try { if (await VerifyTargetDiskUnchangedAsync(disk, silent: true)) { await RunDiskpartAsync(DiskpartScript.OnlineDisk(disk.Number)); onlined = true; } } catch { }
			// Eject only once it is online; mark it so the finally net does NOT re-online (silently undo) the eject.
			// A drive that failed its read-back stays plugged in: ejected, it would look exactly like the good ones.
			if (onlined && ejectWhenDone && !stopRequested && result.Outcome != DriveWriteOutcome.VerifyFailed) { await EjectDiskAsync(disk.Number); ejected = true; }
		}
		catch (Exception ex)
		{
			// Swallowed ON PURPOSE, and only here: one dead drive must not abandon the ones behind it in the queue,
			// and the finally below still puts THIS one back before the next drive is touched.
			Log("Disk " + disk.Number + ": " + ex.Message);
			result = stopRequested ? Result(DriveWriteOutcome.Stopped) : Result(DriveWriteOutcome.Failed) with { Error = ex };
		}
		finally
		{
			// Safety net: if we bailed (exception/stop/online-hiccup) before onlining, never leave the disk offline - but
			// do NOT re-online a disk we deliberately ejected on the success path (that would silently undo the eject).
			if (!ejected && tookOffline)
			{
				try { if (await VerifyTargetDiskUnchangedAsync(disk, silent: true)) await RunDiskpartAsync(DiskpartScript.OnlineDisk(disk.Number)); else throw new IOException(); }   // not this disk any more: it is not ours to online
				// Both attempts failed, so this disk really is still offline. The old code swallowed that and showed a
				// green dialog over a drive Windows had hidden; record it instead so the run can say which one.
				catch { leftOffline = !onlined; }
			}
			// Cleared only when at least one online attempt came back clean. The Test-boot marker this mirrors
			// deletes itself unconditionally in a finally, which throws away the record of exactly the case it
			// exists for.
			if (tookOffline && !leftOffline) ClearImageOfflineMarker();
		}
		return result with { Elapsed = watch.Elapsed, LeftOffline = leftOffline };
	}

	// The duplicator's identity for a drive: its device instance path when Windows exposes one. DiskIdentityKey
	// is deliberately NOT used - it is serial-or-name plus size, and eight identical serial-less sticks collapse
	// into ONE key under it, so ticking one would tick all eight. The honest cost of using the path instead is
	// that moving a serial-less stick to another hub port clears its tick rather than silently inheriting one.
	private static string DupKey(DiskItem d) =>
		(d.DevicePath ?? "").Trim() is { Length: > 0 } devicePath ? devicePath : DiskIdentityKey(d);

	// null when this disk can take this image; otherwise a ready-to-show, already-localised reason. The picker
	// greys a row with it, the confirm lists it, and the queue re-tests it at that drive's turn - one rule in
	// three places instead of three copies that drift apart.
	private string? ImageTargetRejection(DiskItem disk, string src, long isoSize)
	{
		if (disk.IsSystem) return L("Mb008");
		// The raw writer sector-pads the final chunk (up to +4095 bytes; 4096 covers 4Kn disks too), so reject
		// anything whose padded size would run past the device end - else the last write throws after diskpart wiped it.
		if ((isoSize + 4095) / 4096 * 4096 > disk.Size)
			return string.Format(L("MbIsoTooBig"), FormatBytes(isoSize), FormatBytes(disk.Size));
		// The source image must not live on the disk we are about to wipe, or we destroy the very file we write.
		if (PhysicalDiskOfPath(src) == disk.Number) return L("MbSrcOnTarget");
		// RunRequiredPreflightAsync refuses a non-Healthy disk, but it runs only for the DiskBox target and it writes
		// ~80 MB per drive to measure speed. The health half is already on the record and costs nothing.
		if (!string.Equals(disk.HealthStatus, "Healthy", StringComparison.OrdinalIgnoreCase)
			&& !string.Equals(disk.HealthStatus, "Unknown", StringComparison.OrdinalIgnoreCase))
			return L("DupRowUnhealthy");
		// Folded in, so "can this disk take this image" has ONE entry point. It was a separate call that every
		// caller had to remember to chain with `?? AmbiguousTargetReason(d)` - and the DiskBox target, which
		// went through neither, is the one drive the app actually writes to in every other task too.
		return AmbiguousTargetReason(disk);
	}

	// Fail CLOSED on the case the scheduled clone already refuses (see the note above DiskIdentityKey): two or more
	// connected drives that are identical AND expose neither a serial nor a device path cannot be told apart, so a
	// queue would be writing to whichever one Windows happens to number that way at the time.
	private string? AmbiguousTargetReason(DiskItem d)
	{
		if ((d.DevicePath ?? "").Trim().Length > 0 || (d.Serial ?? "").Trim().Length > 0) return null;
		int twins = disks.Count(x => (x.DevicePath ?? "").Trim().Length == 0 && (x.Serial ?? "").Trim().Length == 0
			&& x.Size == d.Size
			&& string.Equals(x.FriendlyName, d.FriendlyName, StringComparison.OrdinalIgnoreCase));
		return twins > 1 ? L("DupRowAmbiguous") : null;
	}

	// Rebuilds the drive list from the live scan, restoring ticks from _dupSelected. Never pre-ticks anything: the
	// list is sorted with internal disks LAST but they are still in it, and a picker that arrives with drives
	// already selected for erasure is the wrong default however the sort is arranged.
	private void RebuildDupTargets()
	{
		if (DupTargetItems == null || DupTargetsBox == null) return;
		string src = sourcePath ?? "";
		long isoSize = 0L;
		try { if (src.Length > 0 && File.Exists(src)) isoSize = new FileInfo(src).Length; } catch { }
		DiskItem? primary = DiskBox.SelectedItem as DiskItem;
		_dupRebuilding = true;
		try
		{
			_dupTargets.Clear();
			foreach (DiskItem d in disks)
			{
				if (primary != null && d.Number == primary.Number) continue;   // that one is the DiskBox target already
				string key = DupKey(d);
				// With no image chosen yet nothing can be judged against it, so every row says so and none is tickable.
				string? why = isoSize > 0 ? ImageTargetRejection(d, src, isoSize) : L("Mb024");
				var row = new DupTarget { Disk = d, Key = key, Row = d.ToString(), Reason = why, Eligible = why == null };
				row.IsChecked = why == null && _dupSelected.Contains(key);
				row.OnToggled = DupTargetToggled;
				_dupTargets.Add(row);
			}
			if (!ReferenceEquals(DupTargetItems.ItemsSource, _dupTargets)) DupTargetItems.ItemsSource = _dupTargets;
		}
		finally { _dupRebuilding = false; }
		RefreshDupLabels();
	}

	private void DupTargetToggled(DupTarget row)
	{
		// A rebuild sets IsChecked FROM _dupSelected; writing back during one would be the set arguing with itself.
		if (_dupRebuilding) return;
		if (row.IsChecked) _dupSelected.Add(row.Key); else _dupSelected.Remove(row.Key);
		RefreshDupLabels();
	}

	private void RefreshDupLabels()
	{
		if (DupTargetsSummaryText == null || DupSelectAllButton == null) return;
		int ticked = _dupTargets.Count(x => x.IsChecked);
		DupTargetsSummaryText.Text = string.Format(L("DupTargetsSummary"), ticked);
		DupSelectAllButton.Content = ticked > 0 ? L("RecSelectNoneButton") : L("RecSelectAllButton");
	}

	private void DupSelectAll_Click(object sender, RoutedEventArgs e)
	{
		// One control, both directions. It can only ever tick rows that are ELIGIBLE, and the confirmation still
		// enumerates every drive, so this is never the only thing between one click and twenty erased disks.
		bool clearing = _dupTargets.Any(x => x.IsChecked);
		foreach (DupTarget row in _dupTargets)
			if (row.Eligible || clearing) row.IsChecked = !clearing && row.Eligible;
		RefreshDupLabels();
	}

	// Wired to Checked/Unchecked, NOT to Click. Click is a mouse-and-keyboard gesture: a screen reader or any
	// other tool that flips this box through the automation Toggle pattern changes IsChecked without ever
	// raising it, and the panel below then stays invisible while the box says it is on. Found exactly that way.
	private void DuplicateToMany_Toggled(object sender, RoutedEventArgs e)
	{
		bool on = DuplicateToManyCheck.IsChecked == true;
		DupTargetsBox.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
		// Unticking it is a decision, not a fold: leaving the set armed behind a collapsed panel would mean the next
		// run writes to drives nobody can see listed.
		if (!on) { _dupSelected.Clear(); RebuildDupTargets(); }
		RefreshDupLabels();
	}

	// Cheap liveness probe for the image file. File.Exists cannot see a file whose medium has gone away mid-run -
	// the stick holding the ISO pulled out of the same hub - which is exactly the case this guards.
	private static bool CanStillReadSource(string path)
	{
		try
		{
			using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			if (fs.ReadByte() < 0) return false;
			// The first byte can be fine while the file is damaged further in (a bad region, a medium that went away after the start). Sixty-four
			// samples spread over the whole length, the last block included, are still cheap and catch a source that is broken for every drive behind this one.
			long len = fs.Length;
			var buf = new byte[4096];
			for (int i = 1; i <= 64 && len > 8192; i++)
			{
				long at = i == 64 ? len - buf.Length : (len - buf.Length) / 64 * i;
				fs.Seek(at, SeekOrigin.Begin);
				if (fs.Read(buf, 0, buf.Length) <= 0) return false;
			}
			return true;
		}
		catch { return false; }
	}

	// The duplicator's confirmation and its end-of-run report are the SAME window: both scroll a list of drives,
	// and both must keep their summary where it cannot scroll out of sight. With `goText` it is the confirmation
	// and returns true only when the user ticks the acknowledgement AND presses it; without, it is the report.
	private bool ShowDuplicatorWindow(string headline, bool headlineIsBad, string? warning,
		IReadOnlyList<(string Row, string? Note, bool Bad)> rows, string? footerNote, string? ackText, string? goText)
	{
		// A scheduled/headless run has nobody to click either of these and ShowDialog would block it for ever.
		// Refusing is the safe direction: never erase a LIST of drives unattended.
		if (headlessRun) return false;
		var win = new Window
		{
			Title = L("MbWriteIsoTitle"),
			SizeToContent = SizeToContent.Height,
			Width = 560,
			MaxHeight = 700,
			WindowStartupLocation = WindowStartupLocation.CenterOwner,
			Owner = this,
			ResizeMode = ResizeMode.NoResize,
			ShowInTaskbar = false,
			Background = (System.Windows.Media.Brush)FindResource("PanelBrush")
		};
		var root = new System.Windows.Controls.DockPanel();
		var muted = (System.Windows.Media.Brush)FindResource("MutedBrush");
		var txtb = (System.Windows.Media.Brush)FindResource("TextBrush");
		var badFg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF2, 0xC0, 0xC0));

		var hdr = new System.Windows.Controls.Border
		{
			Background = (System.Windows.Media.Brush)FindResource(headlineIsBad ? "RedBrush" : "BlueBrush"),
			Padding = new Thickness(16, 12, 16, 12)
		};
		hdr.Child = new System.Windows.Controls.TextBlock
		{
			Text = headline, Foreground = System.Windows.Media.Brushes.White,
			FontSize = 15, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap
		};
		System.Windows.Controls.DockPanel.SetDock(hdr, System.Windows.Controls.Dock.Top);
		root.Children.Add(hdr);

		if (!string.IsNullOrWhiteSpace(warning))
		{
			// DOCKED, not inside the scroller below: an erase warning you can scroll out of sight is not a warning.
			var warn = new System.Windows.Controls.Border
			{
				Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2C, 0x17, 0x17)),
				Padding = new Thickness(14, 9, 14, 9)
			};
			warn.Child = new System.Windows.Controls.TextBlock
			{ Text = warning, Foreground = badFg, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
			System.Windows.Controls.DockPanel.SetDock(warn, System.Windows.Controls.Dock.Top);
			root.Children.Add(warn);
		}

		bool proceed = false;
		var ftr = new System.Windows.Controls.Border
		{
			Padding = new Thickness(14, 10, 14, 12),
			BorderBrush = (System.Windows.Media.Brush)FindResource("Border2Brush"),
			BorderThickness = new Thickness(0, 1, 0, 0)
		};
		var ftrStack = new System.Windows.Controls.StackPanel();
		if (!string.IsNullOrWhiteSpace(footerNote))
			ftrStack.Children.Add(new System.Windows.Controls.TextBlock
			{ Text = footerNote, Foreground = muted, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
		var cancelBtn = new System.Windows.Controls.Button
		{
			Content = goText == null ? L("ChkClose") : L("BtnCancel"),
			MinWidth = 110, MinHeight = 30, Style = (Style)FindResource("GhostButtonStyle")
		};
		var buttons = new System.Windows.Controls.StackPanel
		{ Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
		if (goText != null)
		{
			// Two deliberate acts, and the second one names the count. OKCancel is ONE act - right for one drive, not
			// for eight, where the number is the thing the user has to agree to.
			var go = new System.Windows.Controls.Button
			{
				Content = goText, MinWidth = 180, MinHeight = 30, IsEnabled = false, Margin = new Thickness(0, 0, 8, 0),
				Background = (System.Windows.Media.Brush)FindResource("RedBrush"),
				Foreground = System.Windows.Media.Brushes.White
			};
			var ack = new System.Windows.Controls.CheckBox
			{ Content = ackText, Foreground = txtb, Margin = new Thickness(0, 0, 0, 8) };
			ack.Checked += (_, __) => go.IsEnabled = true;
			ack.Unchecked += (_, __) => go.IsEnabled = false;
			go.Click += (_, __) => { proceed = true; win.DialogResult = true; };
			ftrStack.Children.Add(ack);
			buttons.Children.Add(go);
		}
		// The SAFE button is both the Escape key and the focused one. "Enter/Space must NOT erase the drive" is a
		// contract this codebase already states for MessageBox, and it matters more here: Enter would erase the list.
		// IsCancel alone closes the dialog with DialogResult=false, so `proceed` stays false; adding a Click handler
		// on top of it would try to set DialogResult a second time on a window that has already closed.
		cancelBtn.IsCancel = true;
		buttons.Children.Add(cancelBtn);
		ftrStack.Children.Add(buttons);
		ftr.Child = ftrStack;
		System.Windows.Controls.DockPanel.SetDock(ftr, System.Windows.Controls.Dock.Bottom);
		root.Children.Add(ftr);

		var sv = new System.Windows.Controls.ScrollViewer { VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto };
		var list = new System.Windows.Controls.StackPanel { Margin = new Thickness(14, 10, 14, 10) };
		for (int i = 0; i < rows.Count; i++)
		{
			var cell = new System.Windows.Controls.StackPanel { Margin = new Thickness(0, i == 0 ? 0 : 9, 0, 0) };
			cell.Children.Add(new System.Windows.Controls.TextBlock
			{ Text = rows[i].Row, Foreground = rows[i].Bad ? badFg : txtb, TextWrapping = TextWrapping.Wrap });
			if (!string.IsNullOrWhiteSpace(rows[i].Note))
				cell.Children.Add(new System.Windows.Controls.TextBlock
				{
					Text = rows[i].Note, Foreground = muted, FontSize = 12, TextWrapping = TextWrapping.Wrap,
					Margin = new Thickness(0, 2, 0, 0)
				});
			list.Children.Add(cell);
		}
		sv.Content = list;
		root.Children.Add(sv);
		win.Content = root;
		win.Loaded += (_, __) => cancelBtn.Focus();
		win.ShowDialog();
		return proceed;
	}

	// The multi-target front end. WriteIsoImageFlowAsync has already vetted the image and the DiskBox drive; this
	// adds the ticked ones, enumerates every target with what is currently ON it, and hands the whole list to the
	// same queue the single drive uses.
	private async Task WriteIsoImageToManyFlowAsync(DiskItem primary, string src, long isoSize)
	{
		var targets = new List<DiskItem> { primary };
		var skipped = new List<(string Row, string? Note, bool Bad)>();
		// Every drive the person ticked that this run will NOT write, carried through to the end-of-run report.
		var refused = new List<DriveWriteResult>();
		// Walk `disks`, not the set: the queue then runs in the order the picker SHOWS, which GetDisksAsync sorts
		// with the hub sticks first and system disks last. A HashSet has no order at all, so the confirmation and
		// the run would have listed the drives differently on every launch.
		int found = 0;
		foreach (DiskItem d in disks)
		{
			if (!_dupSelected.Contains(DupKey(d))) continue;
			found++;
			if (d.Number == primary.Number) continue;   // already target #1
			string? why = ImageTargetRejection(d, src, isoSize);
			if (why != null)
			{
				skipped.Add((d.ToString(), why, true));
				// ...and into the REPORT, not only into the confirmation. DriveWriteOutcome.Rejected and
				// DriveWriteResult.Reason were declared for exactly this, and both report paths already render
				// them - nothing ever produced one. So a run over eight ticked drives that refused two ended
				// with "6 of 6 drives written", and the two the person ticked were in no list they could still
				// see. The count is the whole point of that header.
				refused.Add(new DriveWriteResult(d.Number, d.FriendlyName, d.Size, DriveWriteOutcome.Rejected)
					{ Reason = why, Identity = (d.Serial ?? "").Trim() });
				continue;
			}
			targets.Add(d);
		}
		int missing = _dupSelected.Count - found;
		if (missing > 0) skipped.Add((string.Format(L("DupNotConnected"), missing), null, true));

		// Contents are read ONLY for drives that have a mounted volume. GetDiskContentsAsync launches one
		// powershell.exe per disk, and on a hub of blank sticks that is twenty launches to print "empty" twenty
		// times - with isBusy still false, so Stop is greyed and the window simply looks hung. A letterless drive's
		// own row already says it has no mounted volume, and the drives that could hold the user's data are exactly
		// the ones that do have a letter.
		StatusText.Text = L("DupReading"); Log(StatusText.Text);
		var rows = new List<(string Row, string? Note, bool Bad)>();
		foreach (DiskItem d in targets)
			rows.Add((d.ToString(), d.DriveLetters.Count > 0 ? await GetDiskContentsAsync(d.Number) : null, false));
		rows.AddRange(skipped);
		StatusText.Text = L("SxReady");

		var opts = new List<string>();
		// Read ONCE, here, and used both for the promise below and for the work at the bottom. They were
		// read twice - once to build this list, once again as arguments to RunImageWriteQueueAsync - with a
		// duplicator window and a per-target identity re-check in between. Nothing destructive runs in that
		// gap, so this is not a story about a drive; it is the same shape as every other defect in this
		// campaign - a second read of one source, which can only ever agree by luck.
		bool optVerifyWrite = VerifyImageWriteCheck.IsChecked == true;
		bool optEjectWhenDone = EjectWhenDoneCheck.IsChecked == true;
		if (optVerifyWrite) opts.Add(L("VerifyImageWriteCheck"));
		if (optEjectWhenDone) opts.Add(L("EjectWhenDoneCheck"));
		string footer = opts.Count > 0 ? string.Format(L("CoOptions"), string.Join(", ", opts)) : L("CoOptionsNone");

		if (!ShowDuplicatorWindow(
				string.Format(L("DupConfirmIntro"), Path.GetFileName(src), FormatBytes(isoSize), targets.Count),
				headlineIsBad: false, L("DupConfirmErase"), rows, footer,
				string.Format(L("DupConfirmAck"), targets.Count),
				string.Format(L("DupConfirmGo"), targets.Count)))
			return;

		// isBusy is still false while the confirmation is on screen, so the device-change debounce can rebuild `disks`
		// behind it. Re-resolve against the list as it stands NOW. The per-drive identity check inside the queue is
		// the last line of defence, but there is no reason to dequeue a drive we already know has gone.
		var live = new Dictionary<string, DiskItem>(StringComparer.OrdinalIgnoreCase);
		foreach (DiskItem d in disks) live[DupKey(d)] = d;
		var finalTargets = new List<DiskItem>();
		foreach (DiskItem d in targets)
		{
			if (live.TryGetValue(DupKey(d), out DiskItem? now)) { finalTargets.Add(now); continue; }
			// Unplugged while the confirmation was on screen. Dequeuing it is right; dropping it from the
			// report was not - it left the header counting a smaller run than the one that was agreed to.
			refused.Add(new DriveWriteResult(d.Number, d.FriendlyName, d.Size, DriveWriteOutcome.Rejected)
				{ Reason = L("DupRowChanged"), Identity = (d.Serial ?? "").Trim() });
		}
		if (finalTargets.Count == 0)
		{ MessageBox.Show(L("Mb007"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }

		await RunImageWriteQueueAsync(finalTargets, src, isoSize, optVerifyWrite, optEjectWhenDone, refused, missing);
	}

	// Runs the image write over its targets, one after another, and owns EVERY process-wide thing exactly once per
	// run: the busy state, the stop/pause/BitLocker flags, the stopwatch and its timer, the paired progress flags,
	// the batch total, the completion chime, the log copy, the rescan and the report. Lowering busy between drives
	// is the obvious way to write this and it is wrong: SetBusy(false) greys Stop and Pause, force-clears isPaused,
	// nulls activeProcess and unlocks every other destructive tool on this queue's own next target.
	// `refused` are drives the person ticked that this run will not write, already carrying their reason;
	// they are part of the report and of its count, and of nothing else - not the bar's total, which measures
	// work, and not the failure flag, because nothing was attempted on them. `notConnected` is the count of
	// ticks with no drive to name at all.
	private async Task RunImageWriteQueueAsync(IReadOnlyList<DiskItem> targets, string src, long isoSize,
		bool verifyAfterWrite, bool ejectWhenDone,
		IReadOnlyList<DriveWriteResult>? refused = null, int notConnected = 0)
	{
		if (targets.Count == 0) return;
		var results = new List<DriveWriteResult>();
		// One drive's share of the bar: the write pass, plus the read-back pass when it is going to run.
		long unit = verifyAfterWrite ? isoSize * 2L : isoSize;
		long batchTotal = Math.Max(1L, unit * targets.Count);
		bool failed = false;
		bool sourceGone = false;
		try
		{
			stopRequested = false; isPaused = false; bitLockerEncrypting = false;
			// _progressFixedTotal: we write EXACTLY `unit` bytes per drive, so the total is real, not a projection. Without
			// it the clone-only "actuals exceeded the estimate" heuristic inflates the ceiling by 12% the moment we reach
			// 97%, so the completion update (progressDoneGiB = progressTotalGiB) could never reach 100%.
			// Both flags are raised HERE and cleared in THIS method's finally - the per-drive core never touches them,
			// which is what keeps them from straddling the seam.
			_progressFullRange = true; _progressFixedTotal = true; PauseButton.Content = L("BtnPause");
			progressTotalGiB = Math.Max(1.0, batchTotal / 1073741824.0);
			progressDoneGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
			operationStopwatch.Restart(); operationTimer.Start();
			SetBusy(busy: true, string.Format(L("BzWriteIso"), targets[0].Number));
			ProgressBar.Value = 0.0;

			long doneBase = 0L;
			for (int i = 0; i < targets.Count && !stopRequested; i++)
			{
				DiskItem target = targets[i];
				// Pause holds the queue BETWEEN drives as well as inside a write. This gate only works because busy is
				// never lowered in here: SetBusy(false) force-clears isPaused and disables the Pause button.
				while (isPaused && !stopRequested) await Task.Delay(200);
				if (stopRequested) break;
				long slotBase = doneBase;   // by value - the core must not see the accumulator move under it
				int slot = i;               // ditto, for the lambda below
				results.Add(await WriteImageToOneDiskAsync(target, src, isoSize, verifyAfterWrite, ejectWhenDone,
					silentIdentity: targets.Count > 1, slotBase,
					isVerifyPass =>
					{
						// The running tally lives INSIDE the key, not appended to it: a literal glued onto a localised
						// string lands on the wrong side of the sentence in Arabic, whose layout the app flips. It is also
						// what lets someone read an unattended run from across the room.
						StatusText.Text = targets.Count == 1
							? string.Format(L(isVerifyPass ? "BzVerify" : "BzWriteIso"), target.Number)
							: string.Format(L(isVerifyPass ? "DupVerifying" : "DupWriting"),
								slot + 1, targets.Count, target.Number, results.Count(x => x.Ok), results.Count(x => !x.Ok));
						Log(StatusText.Text);
					}));
				// Credit the FULL slot however this drive ended: the bar measures work DISPATCHED, the report measures
				// work DONE. Crediting only what succeeded leaves a hole the bar could never close.
				//
				// EXCEPT for a drive the user stopped. Measured on a real USB write: Stop at 28% credited the whole
				// slot, the bar went to 100%, and it sat there at 100% while the dialog said the image was only
				// partially written and might not boot. That contradiction between the row and the dialog is the exact
				// defect class the previous release was spent removing. A stopped drive leaves the bar where the
				// writer left it, because that is how far the writing actually got.
				if (results[^1].Outcome is not DriveWriteOutcome.Stopped and not DriveWriteOutcome.VerifyStopped)
				{
					doneBase += unit;
					progressDoneGiB = Math.Min(progressTotalGiB, doneBase / 1073741824.0);
				}
				UpdateProgressStats();
				// A drive that failed AND a source that can no longer be read means every drive behind it would fail the
				// same way, after a multi-minute diskpart clean each. Triggered off the drive's OWN outcome, not off a
				// bare File.Exists, which cannot see a file that is present but half-readable.
				if (results[^1].Outcome == DriveWriteOutcome.Failed && !CanStillReadSource(src))
				{
					sourceGone = true;
					Log("The image file can no longer be read - abandoning the rest of the queue.");
					break;
				}
			}
			// Whatever the loop never reached is reported as untouched, because it is: nothing was offlined, cleaned
			// or written on those drives.
			for (int i = results.Count; i < targets.Count; i++)
				results.Add(new DriveWriteResult(targets[i].Number, targets[i].FriendlyName, targets[i].Size, DriveWriteOutcome.NotAttempted)
					{ Identity = (targets[i].Serial ?? "").Trim() });

			// The refused drives go in LAST, so the drives the run worked on stay in queue order at the top -
			// but BEFORE anything reads `results`. Appending them after the chime meant a run that turned a
			// ticked drive away still rang the success sound and offered the support prompt.
			if (refused != null) results.AddRange(refused);
			operationTimer.Stop(); operationStopwatch.Stop();
			failed = results.Any(r => r.Outcome == DriveWriteOutcome.Failed);
			// Pin the row to 100% only when the run really did all of it. After a Stop or a failure the partial bar
			// is the only thing on screen saying how far the writing actually got, and a row reading 100% beside a
			// report that says the run was abandoned is the defect class v4.3.3 was spent closing.
			if (!stopRequested && !failed) progressDoneGiB = progressTotalGiB;
			UpdateProgressStats();
			if (failed) SaveLogToDesktop();
			// ONE chime for the whole run, at the end. Per drive it would also mean MaybeOfferDonation - a BLOCKING
			// modal - stopping the queue behind it on the first drive.
			NotifyOperationDone(results.All(r => r.Ok));
			await RefreshDisksAsync();
			// Its own try: ShowDialog throws if the main window is already closing, and landing in the catch below
			// would turn a finished run into an error dialog about a write that actually succeeded.
			try { ShowImageWriteResult(results, sourceGone, notConnected); }
			catch (Exception ex) { Log("Could not show the result window: " + ex.Message); }
		}
		catch (Exception ex) { failed = true; NotifyOperationDone(false); SaveLogToDesktop(); ShowError(L("ErrWriteIso"), ex); }
		finally
		{
			operationTimer.Stop(); operationStopwatch.Stop();
			// Refresh BEFORE clearing the flags (see the wipe flow): clearing first switches the bar to the banded
			// formula and jumps a failed run forward instead of leaving it where it stopped.
			// Dead run: keep the partial bar, drop the phantom countdown (see the wipe flow).
			_progressNoEta = true;
			if (failed) UpdateProgressStats();
			_progressNoEta = false;
			// Clear BOTH: leaking _progressFixedTotal=true into a later clone/install would disable the inflation
			// heuristic that flow genuinely relies on.
			_progressFullRange = false; _progressFixedTotal = false;
			SetBusy(busy: false);
			// StopButton_Click writes "Stopping..." and nothing ever writes over it: measured on a real run, the
			// status line still read "Stopping..." a hundred seconds after the operation had finished and Start was
			// back. SetBusy(false) resets the progress row but never the status text.
			// Unconditional, not only after a Stop: a finished run left "Drive 3 of 3 - checking Disk 7" on screen
			// with Start already back and the bar at 100%. The report window carries the outcome; the status line's
			// job is to say what is happening NOW, and by then nothing is.
			StatusText.Text = L("SxReady");
			// AFTER SetBusy, whose stop-branch still needs the flag to reset the row: it is global and sticky, so
			// leaving it armed makes the NEXT SetBusy(false) from anywhere re-run that reset on someone else's row.
			stopRequested = false;
		}
	}

	// Reports the run. With one target this is the dialog this flow has always shown, driven now by that drive's
	// own outcome instead of by reading stopRequested twice.
	private void ShowImageWriteResult(IReadOnlyList<DriveWriteResult> results, bool sourceGone, int notConnected = 0)
	{
		if (headlessRun || results.Count == 0) return;
		if (results.Count > 1)
		{
			// A COUNT, never a verdict: with eight drives a single "it worked" is a lie about the other seven, and
			// the header sits above the scroller so it can never be read with the enumeration off screen.
			int good = results.Count(x => x.Ok);
			var report = new List<(string Row, string? Note, bool Bad)>();
			foreach (DriveWriteResult x in results)
			{
				string head = string.Format(L("DkRow"), x.DiskNumber) + " - " + x.FriendlyName
					+ " - " + FormatBytes(x.Size)
					+ (x.Identity.Length > 0 ? " - " + x.Identity : "");
				string note = x.Outcome switch
				{
					DriveWriteOutcome.Verified => L("IsoVerifyOk"),
					DriveWriteOutcome.Written => L("DupRowOk"),
					DriveWriteOutcome.VerifyFailed => string.Format(L("IsoVerifyFailed"), FormatBytes(x.VerifyMismatchAt)),
					DriveWriteOutcome.VerifyStopped => L("DupRowOk") + " " + L("IsoVerifyStopped"),
					DriveWriteOutcome.Stopped => string.Format(L("IsoWriteStopped"), x.DiskNumber),
					DriveWriteOutcome.NotAttempted => L("DupRowNotAttempted"),
					DriveWriteOutcome.IdentityChanged => L("DupRowChanged"),
					DriveWriteOutcome.Rejected => x.Reason ?? "",
					_ => L("ErrWriteIso") + ": " + (x.Error?.Message ?? "")
				};
				if (x.LeftOffline) note += "  " + L("DupRowLeftOffline");
				report.Add((head, note, !x.Ok));
			}
			// The footer slot the confirmation uses for its options: here it carries the ticks that had no drive
			// behind them at all, which have no row to sit in and were otherwise said only before the run began.
			string? footer = notConnected > 0 ? string.Format(L("DupNotConnectedDone"), notConnected) : null;
			ShowDuplicatorWindow(string.Format(L("DupReportHead"), good, results.Count),
				good != results.Count, sourceGone ? L("DupSourceGone") : null, report, footer, null, null);
			return;
		}
		DriveWriteResult r = results[0];
		if (r.Outcome == DriveWriteOutcome.Failed)
		{
			ShowError(L("ErrWriteIso"), r.Error ?? new InvalidOperationException(r.Reason ?? ""));
			return;
		}
		// The identity check has already said its piece in a dialog of its own, and a drive the run never reached
		// has nothing to report.
		if (r.Outcome is DriveWriteOutcome.IdentityChanged or DriveWriteOutcome.NotAttempted or DriveWriteOutcome.Rejected) return;
		string verifyNote = r.Outcome switch
		{
			DriveWriteOutcome.Verified => "\n\n" + L("IsoVerifyOk"),
			DriveWriteOutcome.VerifyStopped => "\n\n" + L("IsoVerifyStopped"),
			DriveWriteOutcome.VerifyFailed => "\n\n" + string.Format(L("IsoVerifyFailed"), FormatBytes(r.VerifyMismatchAt)),
			_ => ""
		};
		// Both online attempts failed, so Windows still has this disk hidden. The multi-drive report has said
		// this since the outcome was first recorded ("record it instead so the run can say which one"); the
		// one-drive dialog never did, so the single most common case showed "Done... plug it into the target
		// PC" with an information icon over a drive the person would not find in Explorer.
		string offlineNote = r.LeftOffline ? "\n\n" + L("DupRowLeftOffline") : "";
		MessageBox.Show((r.Wrote
			? string.Format(L("IsoWriteDone"), r.DiskNumber) + verifyNote
			: string.Format(L("IsoWriteStopped"), r.DiskNumber)) + offlineNote,
			"DriveForge", MessageBoxButton.OK, r.LeftOffline ? MessageBoxImage.Exclamation : MessageBoxImage.Information);
	}

	// Mounts the ISO read-only and checks for Windows setup files (boot.wim/install.*) to detect a non-isohybrid
	// Windows/WinPE image. Best-effort; returns false on any error.
	private async Task<bool> LooksLikeWindowsIsoAsync(string isoPath)
	{
		try
		{
			string p = isoPath.Replace("'", "''");
			string ps = "$ErrorActionPreference='SilentlyContinue';" +
				"try { $m = Mount-DiskImage -ImagePath '" + p + "' -PassThru; Start-Sleep -Milliseconds 500;" +
				" $dl = ($m | Get-Volume).DriveLetter; $win=$false;" +
				" if($dl){ if((Test-Path \"$dl`:\\sources\\boot.wim\") -or (Test-Path \"$dl`:\\sources\\install.wim\") -or (Test-Path \"$dl`:\\sources\\install.esd\")){ $win=$true } } }" +
				" finally { Dismount-DiskImage -ImagePath '" + p + "' | Out-Null }; if($win){'WINDOWS'}else{'OTHER'}";
			string o = await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(ps));
			return o.IndexOf("WINDOWS", StringComparison.OrdinalIgnoreCase) >= 0;
		}
		catch { return false; }
	}

	// Per-THREAD active window: while one of our own dialogs is up it is that dialog, otherwise our
	// window - it never names another application's, which is what makes it usable as "is one of ours up".
	[System.Runtime.InteropServices.DllImport("user32.dll")]
	private static extern IntPtr GetActiveWindow();

	[System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool FlushFileBuffers(SafeFileHandle hFile);

	// `doneBase` is the number of bytes earlier drives in a queue have already banked; the progress counter is
	// batch-wide, so this writer reports its own bytes ON TOP of that. Zero for a single drive, which keeps the
	// arithmetic here exactly as it was.
	// `announceWriting` is called once the prep is over. Without it the status line said "Preparing disk..."
	// for the ENTIRE write: the caller announces the drive, then this method's own prep text lands on top of
	// it and nothing ever replaces it. Measured on a three-drive run - the write phase never named its drive.
	private async Task RawWriteImageToDiskAsync(DiskItem disk, string isoPath, long isoSize, long doneBase = 0L, Action? announceWriting = null)
	{
		// The image is opened - and held open - BEFORE anything on the drive is touched. Opened afterwards, a
		// source that had gone away (a network share, a pulled stick) left a drive that was already emptied.
		// Holding it also stops the file being swapped for another one while the drive is written, and the size
		// is compared with the one that was checked against the drive's capacity.
		if (isoSize <= 0) throw new UserFacingException(L("Mb024"));
		using var src = new FileStream(isoPath, FileMode.Open, FileAccess.Read, FileShare.Read, 8 * 1024 * 1024);
		if (src.Length != isoSize) throw new UserFacingException(L("ImgChanged"));
		{
			// Text only: SetStage assigns the bar ABSOLUTELY, so in a queue the second drive's prep would drag the
			// batch bar back to 2%. The caller owns the bar for the whole run.
			StatusText.Text = L("StgPrepDisk"); Log(StatusText.Text);
			// offline disk: stop Windows auto-mounting the ISO's own ESP as the raw write lays it down (a mounted FAT
			// driver would write dirty-bit/FSINFO back over our bytes -> corrupt image + false verify FAIL). Back online in the caller.
			// The clean is its own step now, and a checked one: when it was the first line of this script a
			// refusal took `offline disk` down with it, so the stick was left emptied and the write never ran.
			await RequireSameDiskAsync(disk);   // the check made before the confirmation is old by now
			await CleanDiskAsync(disk.Number);
			await RequireSameDiskAsync(disk);
			// RunDiskpartAsync writes the script to a temp file and deletes it even if diskpart throws.
			await RunDiskpartAsync(DiskpartScript.OfflineDisk(disk.Number));
		}

		// The disk is prepared; say what is actually happening now.
		announceWriting?.Invoke();

		await Task.Run(() =>
		{
			using SafeFileHandle h = CreateFile($"\\\\.\\PhysicalDrive{disk.Number}",
				0x40000000u /*GENERIC_WRITE*/, 0x3u, IntPtr.Zero, 3u /*OPEN_EXISTING*/, 0u, IntPtr.Zero);
			if (h.IsInvalid) throw new UserFacingIoException(string.Format(L("ErrOpenDiskWrite"), Marshal.GetLastWin32Error()));
			using var dst = new FileStream(h, FileAccess.Write);
			int chunk = 8 * 1024 * 1024;
			byte[] buffer = new byte[chunk];
			long done = 0;
			while (!stopRequested)
			{
				while (isPaused && !stopRequested) System.Threading.Thread.Sleep(200);
				if (stopRequested) break;   // Stop pressed while paused must not let one more block through
				// Fill the whole buffer before writing so a short mid-file read can never shift the image; only the
				// true final chunk at EOF is ever partial (and only that one gets sector-padded below).
				int got = 0;
				while (got < chunk) { int r = src.Read(buffer, got, chunk - got); if (r <= 0) break; got += r; }
				if (got <= 0) break;
				int toWrite = got;
				if (toWrite % 4096 != 0) { int pad = 4096 - (toWrite % 4096); Array.Clear(buffer, toWrite, pad); toWrite += pad; } // sector-align tail (4096 covers 512e + 4Kn; buffer size is 4096-aligned so no overflow)
				WriteChunkWithRetry(dst, buffer, toWrite, done, () => stopRequested, Log);
				done += got;
				Volatile.Write(ref _progressDoneBytes, doneBase + done);
			}
			dst.Flush();
			// push the OS cache to the actual media; a failure here means the image may not be fully written to flash
			if (!FlushFileBuffers(h)) throw new IOException("Flushing the write to the drive failed (error " + Marshal.GetLastWin32Error() + "). The image may not be fully on the media.");
			// The loop above ends on a short read as well as at EOF, and the caller's only completeness test is
			// whether the user pressed Stop - so a truncated or half-readable source wrote part of an image and the
			// run still finished green, with the bar pinned to 100%. The drive would simply not boot, for no stated
			// reason. Say it here, where the byte count is known.
			if (!stopRequested && done < isoSize)
				throw new IOException($"Only {FormatBytes(done)} of {FormatBytes(isoSize)} reached the drive - the image on it is incomplete.");
		});
	}

	// A USB link drops a write now and then and takes the next one fine. The handle and the offset are the same on
	// every try, so a retry can only rewrite the block that failed; a drive that is really gone fails all of them.
	private const int WriteAttempts = 4;

	private static void WriteChunkWithRetry(Stream target, byte[] buffer, int count, long offset, Func<bool> stopped, Action<string> log, int delayMs = 1000)
	{
		for (int attempt = 1; ; attempt++)
		{
			try
			{
				if (attempt > 1) target.Seek(offset, SeekOrigin.Begin);   // a failed write leaves the position unknown
				target.Write(buffer, 0, count);
				return;
			}
			catch (IOException ex) when (attempt < WriteAttempts && !stopped())
			{
				log($"Write failed at byte {offset} (try {attempt} of {WriteAttempts}): {ex.Message.Trim()} - trying again.");
				System.Threading.Thread.Sleep(delayMs * attempt);
				if (stopped()) return;   // Stop during the wait: no further write
			}
		}
	}

	// Reads the written image back from the raw disk and compares it byte-for-byte with the source ISO.
	// Returns (ok, mismatchByteOffset). ok is false on the first differing byte (or a short read).
	private (bool ok, long mismatchAt) VerifyRawWrite(DiskItem disk, string isoPath, long isoSize, long doneBase = 0L)
	{
		const int block = 8 * 1024 * 1024;   // multiple of 4096
		const int align = 4096;
		// Open the device with FILE_FLAG_NO_BUFFERING so the read-back comes from the ACTUAL flash, not the OS cache — a
		// counterfeit/fake-capacity or failing drive whose just-written bytes are still cached would otherwise verify OK.
		// The device offset (pos), read length (aligned) and buffer address are all kept 4096-aligned as NO_BUFFERING needs.
		using SafeFileHandle h = CreateFile($"\\\\.\\PhysicalDrive{disk.Number}", GenericRead, 0x3u, IntPtr.Zero, 3u, FileFlagNoBuffering, IntPtr.Zero);
		if (h.IsInvalid) throw new IOException("Could not open the disk for verification (error " + Marshal.GetLastWin32Error() + ").");
		using var src = new FileStream(isoPath, FileMode.Open, FileAccess.Read, FileShare.Read, block);
		byte[] a = new byte[block];               // ISO bytes (a normal buffered file read of the source is fine)
		byte[] rawDev = new byte[block + align];  // device bytes; the sector-aligned window inside this pinned array is used
		var gc = System.Runtime.InteropServices.GCHandle.Alloc(rawDev, System.Runtime.InteropServices.GCHandleType.Pinned);
		try
		{
			long baseAddr = gc.AddrOfPinnedObject().ToInt64();
			long alignedAddr = (baseAddr + align - 1) & ~((long)align - 1);
			int devOff = (int)(alignedAddr - baseAddr);   // 0..4095 offset of the aligned window inside rawDev
			IntPtr devPtr = new IntPtr(alignedAddr);
			long pos = 0;
			while (pos < isoSize && !stopRequested)
			{
				while (isPaused && !stopRequested) System.Threading.Thread.Sleep(150);
				int want = (int)Math.Min(block, isoSize - pos);
				int ar = 0; while (ar < want) { int r = src.Read(a, ar, want - ar); if (r <= 0) break; ar += r; }
				if (ar <= 0) break;
				int aligned = ((ar + align - 1) / align) * align;   // read a whole number of sectors from the device
				// pos is always a multiple of block (hence 4096) except it never advances past the final short read, so the
				// seek is always sector-aligned; the padded ISO was checked to fit the device, so pos+aligned stays in range.
				if (!SetFilePointerEx(h, pos, out _, 0 /*FILE_BEGIN*/))
					throw new IOException("Seek failed during verification (error " + Marshal.GetLastWin32Error() + ").");
				uint got;
				if (!ReadFile(h, devPtr, (uint)aligned, out got, IntPtr.Zero))
					got = 0;   // a NO_BUFFERING read that runs past a fake/short drive's real end fails -> 0, and the compare flags it
				int br = (int)got;
				int cmp = Math.Min(ar, br);
				for (int i = 0; i < cmp; i++) if (a[i] != rawDev[devOff + i]) return (false, pos + i);
				if (br < ar) return (false, pos + br);
				pos += ar;
				Volatile.Write(ref _progressDoneBytes, doneBase + pos);
			}
			return (!stopRequested && pos >= isoSize, pos);
		}
		finally { gc.Free(); }
	}

}
