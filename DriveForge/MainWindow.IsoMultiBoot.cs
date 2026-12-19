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
	// ---------- Multi-boot USB (powered by the open-source Ventoy engine) ----------
	// Turns a USB drive into a Ventoy multi-boot drive: install once, then just drop ISO files onto it and
	// pick one from a menu at boot. DriveForge drives Ventoy2Disk.exe in its command-line (VTOYCLI) mode.

	private void NavMultiBoot_Click(object sender, RoutedEventArgs e)
	{
		ShowMultiBootView();
		HighlightNav(NavMultiBoot);
	}

	private void MultiBootStartButton_Click(object sender, RoutedEventArgs e) => _ = MultiBootFlowAsync();

	private void ShowDownloadIsoView()
	{
		if (LeftPanelScroll == null) return;
		_toolsView = false;
		LeftPanelScroll.Visibility = Visibility.Collapsed;
		DiagnosticPanel.Visibility = Visibility.Collapsed;
		if (MultiBootPanel != null) MultiBootPanel.Visibility = Visibility.Collapsed;
		if (ExportVhdxPanel != null) ExportVhdxPanel.Visibility = Visibility.Collapsed;
		if (DownloadIsoPanel != null) DownloadIsoPanel.Visibility = Visibility.Visible;
		if (RecoverPanel != null) RecoverPanel.Visibility = Visibility.Collapsed;
		if (CleanPanel != null) CleanPanel.Visibility = Visibility.Collapsed;
		StartButton.Visibility = Visibility.Collapsed;
		// Pause and Stop stay VISIBLE here. This view's work - a multi-gigabyte ISO download, the Ventoy
		// fetch, a whole-PC VHDX export - checks stopRequested and isPaused throughout, and the view has no
		// stop control of its own, so collapsing these left killing the app as the only way out of a download
		// going nowhere. SetBusy already enables them only while something is running.
		PauseButton.Visibility = Visibility.Visible;
		StopButton.Visibility = Visibility.Visible;
		StartHintText.Visibility = Visibility.Collapsed;
	}

	private void NavDownloadIso_Click(object sender, RoutedEventArgs e)
	{
		ShowDownloadIsoView();
		HighlightNav(NavDownloadIso);
		PopulateDistroBox();
	}

	private static readonly IsoEntry[] IsoCatalog =
	{
		// TwoStep, not Index, and no version anywhere. The directory pattern keeps only LTS releases (an EVEN
		// major with .04, so the 25.10 / 26.10 interims are skipped) and NaturalSortKey picks the highest,
		// which is the newest point release. This entry used to pin 24.04 TWICE — in the directory it indexed
		// and in the filename pattern — so "Get latest" could not return anything newer than a 24.04 point
		// release, under a comment two lines up claiming the catalog has no hard-coded versions. Measured
		// 2026-10-12 by running the app's own ResolveCatalog over the real indexes: the server was already
		// serving 26.04.1 LTS, and this pattern resolves to ubuntu-26.04.1-desktop-amd64.iso. The label drops
		// the version with it, because a label naming a version is the same pin wearing a different hat.
		new IsoEntry { Label = "Ubuntu LTS — Desktop (64-bit)", Kind = IsoKind.TwoStep, A = "https://releases.ubuntu.com/", B = "[0-9]*[02468]\\.04(?:\\.[0-9]+)*/", C = "ubuntu-[0-9.]+-desktop-amd64\\.iso" },
		// "*", nu "?", si pe directoarele lui Mint. Un "?" admite UN singur grup de puncte, deci tiparul
		// nu poate EXPRIMA o versiune cu patru grupuri - si asta e a doua jumatate a defectului raportat pe
		// 2026-10-13: intrarea Ubuntu livrata in v4.4.5 indexa /24.04/, al carui index CHIAR contine
		// ubuntu-24.04.5.1-desktop-amd64.iso, dar "ubuntu-24\\.04(?:\\.\\d+)?-desktop-amd64\\.iso" nu-l poate
		// potrivi, asa ca servea 24.04.4 dintr-un director care avea deja .5.1 in el. Masurat azi peste
		// indexul real. Mint foloseste doua grupuri azi (22.3), deci largirea nu schimba nimic acum - de
		// asta e ieftina: scoate ultima aparitie a formei care a ascuns un punct de lansare intreg.
		new IsoEntry { Label = "Linux Mint — Cinnamon (64-bit)", Kind = IsoKind.TwoStep, A = "https://mirrors.edge.kernel.org/linuxmint/stable/", B = "[0-9]+(?:\\.[0-9]+)*/", C = "linuxmint-[0-9.]+-cinnamon-64bit\\.iso" },
		new IsoEntry { Label = "Linux Mint — Xfce (64-bit)", Kind = IsoKind.TwoStep, A = "https://mirrors.edge.kernel.org/linuxmint/stable/", B = "[0-9]+(?:\\.[0-9]+)*/", C = "linuxmint-[0-9.]+-xfce-64bit\\.iso" },
		new IsoEntry { Label = "Debian — Live GNOME (64-bit)", Kind = IsoKind.Index, A = "https://cdimage.debian.org/debian-cd/current-live/amd64/iso-hybrid/", B = "debian-live-[0-9.]+-amd64-gnome\\.iso" },
		new IsoEntry { Label = "Debian — Live Xfce (64-bit)", Kind = IsoKind.Index, A = "https://cdimage.debian.org/debian-cd/current-live/amd64/iso-hybrid/", B = "debian-live-[0-9.]+-amd64-xfce\\.iso" },
		new IsoEntry { Label = "Arch Linux (64-bit)", Kind = IsoKind.Direct, A = "https://geo.mirror.pkgbuild.com/iso/latest/archlinux-x86_64.iso" },
	};

	private void PopulateDistroBox()
	{
		if (DistroBox == null || DistroBox.Items.Count > 0) return;
		foreach (var c in IsoCatalog) DistroBox.Items.Add(c.Label);
		DistroBox.SelectedIndex = 0;
	}

	private async void FetchLatestIso_Click(object sender, RoutedEventArgs e)
	{
		// Guard against running while another operation (incl. a download already in progress) owns the busy state:
		// otherwise this handler's finally SetBusy(false) clears it, and the DownloadIsoAsync call below — whose own
		// isBusy guard would then see false — starts a SECOND concurrent download sharing the same progress/stop state.
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		int i = DistroBox?.SelectedIndex ?? -1;
		if (i < 0 || i >= IsoCatalog.Length) { MessageBox.Show(L("Mb033"), L("MbDownloadTitle"), MessageBoxButton.OK, MessageBoxImage.Information); return; }
		var entry = IsoCatalog[i];
		string url;
		try
		{
			SetBusy(busy: true, L("BzFindLatest") + entry.Label + "...");
			url = await ResolveCatalog(entry);
		}
		catch (Exception ex) { SetBusy(busy: false); ShowError(L("ErrLatest"), ex); return; }
		finally { SetBusy(busy: false); }

		if (string.IsNullOrEmpty(url))
		{ MessageBox.Show(L("Mb034"), L("MbDownloadTitle"), MessageBoxButton.OK, MessageBoxImage.Warning); return; }
		if (IsoUrlBox != null) IsoUrlBox.Text = url;
		await DownloadIsoAsync(url);
	}

	// Resolves the newest ISO URL for a catalog entry: a fixed URL, a single directory index, or a two-level
	// index (newest version sub-directory → newest file inside it).
	private static async Task<string> ResolveCatalog(IsoEntry e)
	{
		using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
		http.DefaultRequestHeaders.UserAgent.ParseAdd("DriveForge");
		if (e.Kind == IsoKind.Direct) return e.A;
		if (e.Kind == IsoKind.Index) return await PickFromIndex(http, e.A, e.B);
		string parentHtml = await http.GetStringAsync(e.A);
		// Trim the trailing '/' from each dir href BEFORE sorting: NaturalSortKey('22/')='..22/' vs NaturalSortKey('22.1/')='..22.00000001/'
		// compare '/' (0x2F) > '.' (0x2E), so the OLDER base '22/' sorted AFTER '22.1/' and .Last() picked the base over the point release.
		var dirs = Regex.Matches(parentHtml, "href=\"(" + e.B + ")\"", RegexOptions.IgnoreCase).Select(m => m.Groups[1].Value.Trim('/')).Distinct().ToList();
		if (dirs.Count == 0) return "";
		string dir = dirs.OrderBy(NaturalSortKey, StringComparer.Ordinal).Last();
		string child = e.A.TrimEnd('/') + "/" + dir + "/";
		return await PickFromIndex(http, child, e.C);
	}

	private static async Task<string> PickFromIndex(HttpClient http, string indexUrl, string pattern)
	{
		string html = await http.GetStringAsync(indexUrl);
		var names = Regex.Matches(html, pattern, RegexOptions.IgnoreCase).Select(m => m.Value).Distinct().ToList();
		if (names.Count == 0) return "";
		string best = names.OrderBy(NaturalSortKey, StringComparer.Ordinal).Last();
		return indexUrl.TrimEnd('/') + "/" + best;
	}

	// Pads digit groups so a plain string sort orders versions correctly (24.04.10 > 24.04.9).
	private static string NaturalSortKey(string s) => Regex.Replace(s, "[0-9]+", m => m.Value.PadLeft(8, '0'));

	private void OpenIsoSource_Click(object sender, RoutedEventArgs e)
	{
		if (sender is System.Windows.Controls.Button b && b.Tag is string url && !string.IsNullOrWhiteSpace(url))
			try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
	}

	private void DownloadIsoButton_Click(object sender, RoutedEventArgs e) => _ = DownloadIsoAsync(IsoUrlBox?.Text);

	// Streams a direct ISO URL to the Downloads folder, keeping the original file name, with live progress.
	private async Task DownloadIsoAsync(string? url)
	{
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		url = (url ?? "").Trim();
		if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
		{
			MessageBox.Show(L("Mb035"), L("MbDownloadTitle"), MessageBoxButton.OK, MessageBoxImage.Exclamation);
			return;
		}
		// Warn before fetching over an unencrypted http:// link (a user-pasted URL) — the ISO could be tampered with in
		// transit and there is no checksum verification. The catalog's own "fetch latest" entries are all https.
		if (uri.Scheme == Uri.UriSchemeHttp &&
			MessageBox.Show(L("DlHttpWarn"), L("MbDownloadTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
			return;

		string name = Path.GetFileName(uri.LocalPath);
		if (string.IsNullOrWhiteSpace(name)) name = "download.iso";
		name = string.Concat(name.Split(Path.GetInvalidFileNameChars()));
		string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
		if (!Directory.Exists(folder)) folder = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
		string dest = Path.Combine(folder, name);
		string part = dest + ".part"; // download here, rename to the real name only after a complete download

		// Only a file that was there when the person was asked (and said yes) may be replaced at the end; one that appears meanwhile may not.
		bool mayReplace = File.Exists(dest);
		if (File.Exists(dest) &&
			MessageBox.Show(string.Format(L("DlOverwrite"), name, folder), L("MbDownloadTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK)
			return;

		bool failed = false;
		try
		{
			stopRequested = false; isPaused = false;
			_progressFullRange = true;
			SetBusy(busy: true, L("BzDownloading") + name + "...");
			ProgressBar.Value = 0.0;
			progressTotalGiB = 0.0; progressDoneGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
			operationStopwatch.Restart(); operationTimer.Start();
			if (DlSaveHint != null) DlSaveHint.Text = string.Format(L("DlSaveTo"), dest);

			// Timeout covers connect + response headers (ResponseHeadersRead); the streaming body below is guarded by a
			// per-read idle timeout instead, so a mirror that connects and then stalls can't hang the download forever.
			using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(100) };
			http.DefaultRequestHeaders.UserAgent.ParseAdd("DriveForge");
			using var resp = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
			resp.EnsureSuccessStatusCode();
			long? total = resp.Content.Headers.ContentLength;
			// A 206 is a piece of the file (nothing here asks for a range), so what follows would be a fragment taken for the whole.
			if (resp.StatusCode == System.Net.HttpStatusCode.PartialContent)
				throw new UserFacingIoException(string.Format(L("ErrDownloadIncomplete"), FormatBytes(0), FormatBytes(resp.Content.Headers.ContentRange?.Length ?? total ?? 0)));
			using var src = await resp.Content.ReadAsStreamAsync();
			using var fs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
			byte[] buf = new byte[1 << 20];
			long done = 0; int read;
			while (true)
			{
				if (stopRequested) throw new StoppedException(L("OpStopped"));
				while (isPaused && !stopRequested) await Task.Delay(150);   // honor the Pause button
				if (stopRequested) throw new StoppedException(L("OpStopped"));
				// Idle/stall guard: abort this read if no bytes arrive within 60s (a dead mirror), so Stop stays responsive.
				using (var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
					read = await src.ReadAsync(buf, 0, buf.Length, readCts.Token);
				if (read <= 0) break;
				await fs.WriteAsync(buf, 0, read);
				done += read;
				if (total.HasValue && total.Value > 0)
				{
					double pct = Math.Min(100.0, done * 100.0 / total.Value);
					ProgressBar.Value = pct;
					StatusText.Text = string.Format(L("DlProgress"), name, FormatBytes(done), FormatBytes(total.Value), pct.ToString("F0"));
				}
				else StatusText.Text = string.Format(L("DlProgressNoTotal"), name, FormatBytes(done));
			}
			await fs.FlushAsync();
			fs.Dispose();
			if (done == 0)   // an empty body is not an image, whatever Content-Length said
				throw new UserFacingIoException(string.Format(L("ErrDownloadIncomplete"), FormatBytes(0), FormatBytes(total ?? 0)));
			if (total.HasValue && total.Value > 0 && done != total.Value)
				throw new UserFacingIoException(string.Format(L("ErrDownloadIncomplete"), FormatBytes(done), FormatBytes(total.Value)));
			File.Move(part, dest, mayReplace);   // a file that turned up during the download is never silently replaced (the download stays as the .part file)
			ProgressBar.Value = 100.0;
			SetBusy(busy: false);
			NotifyOperationDone(true);
			if (DlSaveHint != null) DlSaveHint.Text = string.Format(L("DlSaved"), dest);
			if (!total.HasValue) MessageBox.Show(L("DlSizeUnverified"), L("MbDownloadTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);   // no Content-Length -> a truncated body can look complete; tell the user to verify the ISO
			// The checksum check is offered HERE, which is the moment it means anything: a multi-gigabyte OS
			// image has just come off a mirror and is about to be written to a disk and booted. The app has
			// always had the check — it was reachable only from the Create-USB and write-ISO screens, whose
			// panel this view collapses — and DlHttpWarn used to tell the person outright there was none.
			// Cancelling the menu does nothing, which is the third option and needs no row of its own.
			int? next = ShowActionMenu(L("MbDownloadTitle"), string.Format(L("MbDownloaded"), dest),
				new[] { L("DlVerifyNow"), L("DlOpenFolder") },
				new[] { 0xE73E, 0xE8B7 }, new[] { false, false }, 0);
			if (next == 0)
			{
				// Its own try: a Stop during the hash, or an unreadable file, must not reach the download's
				// catch — which would report the DOWNLOAD as failed and delete nothing, having already moved
				// the finished file into place.
				try { ShowIsoChecksumDialog(Path.GetFileName(dest), await HashFileForChecksumAsync(dest)); }
				catch (OperationCanceledException) { Log("Checksum stopped by user."); }
				catch (Exception cex) { ShowError(L("ErrChecksum"), cex); }
			}
			else if (next == 1)
				try { Process.Start(new ProcessStartInfo(ResolveSystemTool("explorer.exe"), "/select,\"" + dest + "\"") { UseShellExecute = true }); } catch { }
		}
		catch (Exception ex)
		{
			failed = true; NotifyOperationDone(false);
			try { if (File.Exists(part)) File.Delete(part); } catch { } // never leave a truncated/partial file behind
			{ if (ex is OperationCanceledException) { if (!stopRequested) ShowError(L("ErrDownload"), new UserFacingException(L("ErrDownloadStalled"))); else Log("Download stopped by user; partial file removed."); } else ShowError(L("ErrDownload"), ex); }
		}
		finally
		{
			operationTimer.Stop(); operationStopwatch.Stop();
			_progressFullRange = false;
			// ALWAYS hand SetBusy a status, not only on failure. The per-block progress writes
			// "Downloading x.iso — 1.2 GB / 4.0 GB (30%)" straight into StatusText, so a stopped or failed download
			// (which shows no dialog by design) was left claiming a live download next to a zeroed bar - and the line
			// never matches what SetBusy(true, ...) recorded, so its restore-to-Ready cannot fire on success either.
			// A download that had finished and verified was measured still reading "Downloading ... (100%)" fourteen
			// minutes later.
			SetBusy(busy: false, L("SxReady"));
			if (failed && DlSaveHint != null) DlSaveHint.Text = "";
		}
	}

	private async Task MultiBootFlowAsync()
	{
		if (isBusy || _toolOpStarting) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (!IsAdministrator()) { MessageBox.Show(L("Mb036"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		_toolOpStarting = true;   // synchronous reentrancy guard: the whole pre-write phase (dialogs + the multi-minute Ventoy download) runs with isBusy still false
		try
		{
		await RefreshDisksAsync();
		var candidates = disks.Where(d => !d.IsSystem).ToList();
		if (candidates.Count == 0) { MessageBox.Show(L("Mb037"), L("MbMultiBootTitle"), MessageBoxButton.OK, MessageBoxImage.Information); return; }

		// Say which of these is not a USB stick. The only filter above is !IsSystem, so this list offers every
		// disk that is not the running Windows - on an ordinary PC, the second internal drive with the user's
		// data on it - under a prompt that asks for "the USB drive". The ordering already puts removable
		// drives first so the default is safe, and the confirmation that follows names what will be erased;
		// what was missing was any way to tell, in the list itself, that one of these lines is an internal disk.
		string[] opts = candidates.Select(d => $"Disk {d.Number} — {d.FriendlyName} — {FormatBytes(d.Size)}"
			+ (d.DriveLetters.Count > 0 ? " (" + string.Join(", ", d.DriveLetters.Select(c => c + ":")) + ")" : "")
			+ (d.IsLikelyUsbOrExternal ? "" : "  ⚠ " + L("DkInternalDisk"))).ToArray();
		int? pick = ShowChooserDialog(L("MbMultiBootTitle"), L("AmMbPickUsb"), opts, 0);
		if (pick == null) return;
		DiskItem disk = candidates[pick.Value];

		bool hasVentoy = await DiskHasVentoyAsync(disk.Number);
		bool update = false;

		if (hasVentoy)
		{
			int? act = ShowActionMenu(L("MbMultiBootTitle"),
				string.Format(L("AmMbExistsPrompt"), disk.Number),
				new[]
				{
					L("AmMbOpen"),
					L("AmMbUpdate"),
					L("AmMbReinstall")
				},
				new[] { 0xE8B7, 0xE72C, 0xEA99 },
				new[] { false, false, true }, 0);
			if (act == null) return;
			if (act == 0) { await OpenVentoyDataPartitionAsync(disk.Number); return; }
			if (act == 1) update = true;
			else if (MessageBox.Show(string.Format(L("MbReinstallConfirm"), disk.Number),
					L("MbMultiBootTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
		}
		else
		{
			string contents = await GetDiskContentsAsync(disk.Number);
			if (MessageBox.Show(string.Format(L("MbMultiBootSetup"), disk.Number, disk.FriendlyName, FormatBytes(disk.Size), contents),
					L("MbMultiBootTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
		}

		string? exe;
		try { exe = await EnsureVentoyAsync(); }
		catch (Exception ex) { ShowError(L("ErrVentoy"), ex); return; }
		if (exe == null) return; // user declined the download
		// A Stop pressed DURING the engine download is accepted on screen ("Stopping...") and was then thrown
		// away by the reset below - so the user's abort was acknowledged and the whole-disk erase ran anyway.
		// Nothing has been touched at this point, so honour it here, before anything is cleared.
		if (stopRequested)
		{
			stopRequested = false; isPaused = false;
			Log("Multi-boot setup stopped during the engine download - the disk was not touched.");
			SetBusy(busy: false, L("SxReady"));
			return;
		}

		// Not a failure flag: the disk-changed guard below returns from inside the try WITHOUT throwing, so the
		// catch never sees it. Only a confirmed install sets this, and everything else is treated as a bad end.
		bool success = false;
		try
		{
			stopRequested = false; isPaused = false; bitLockerEncrypting = false;
			_progressFullRange = true; PauseButton.Content = L("BtnPause");
			// Clear the byte counters like every other progress-driving flow. Nothing here feeds them (Ventoy reports its
			// own percentage), so leaving the PREVIOUS operation's done/total in place made UpdateProgressStats drive the
			// bar from stale bytes: after e.g. an ISO write it read done == total, inflated the ceiling and slammed the bar
			// to ~89% within a second — then fought the real percentage RunVentoyAsync writes every 400 ms, so it visibly
			// oscillated between the true value and 89% for the whole install.
			progressTotalGiB = 0.0; progressDoneGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
			operationStopwatch.Restart(); operationTimer.Start();
			// The one status line in the app typed in English - 1 of 147 - and invisible to
			// NoStatusLineIsWrittenInEnglishFromCode, which matches `<Name>Text.Text = "..."` and not the
			// status argument SetBusy forwards to exactly that TextBlock.
			SetBusy(busy: true, string.Format(L(update ? "BzMultiBootUpdate" : "BzMultiBootSetup"), disk.Number));
			ProgressBar.Value = 0.0;
			if (!await VerifyTargetDiskUnchangedAsync(disk)) return;   // the disk can renumber during the (multi-minute) Ventoy download — re-confirm identity (size/serial/name) before the whole-disk wipe
			await RunVentoyAsync(exe, disk.Number, install: !update);
			// A fresh install just repartitioned the disk; the new "Ventoy" volume can take a moment to be enumerated/mounted
			// by Windows (and DiskHasVentoyAsync returns false on any transient PowerShell hiccup), so POLL a few times
			// before treating its absence as a real failure — otherwise a genuinely successful wipe+install false-fails.
			bool ventoyOk = false;
			for (int vi = 0; vi < 6 && !ventoyOk; vi++) { if (vi > 0) await Task.Delay(500); ventoyOk = await DiskHasVentoyAsync(disk.Number); }
			if (!ventoyOk) throw new InvalidOperationException("Ventoy reported success but no Ventoy data partition was found — the install did not complete.");
			operationTimer.Stop(); operationStopwatch.Stop();
			ProgressBar.Value = 100.0;
			// Pin the LABEL and refresh the stats LINE as well: the timer has already stopped, so both would otherwise
			// keep whatever the last tick sampled (e.g. "60%" beside a full bar on a short install).
			if (ProgressPercentText != null) ProgressPercentText.Text = "100%";
			UpdateProgressStats();
			success = true;
			SetBusy(busy: false);
			NotifyOperationDone(true);
			await RefreshDisksAsync();
			await OpenVentoyDataPartitionAsync(disk.Number);
			MessageBox.Show(string.Format(L("MbMultiBootDone"), disk.Number),
				L("MbMultiBootTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
		}
		// Stop the clocks before the modal, the way the success path does at 12693. ShowError blocks but the pump
		// keeps running, so a live timer spends the whole dialog advertising an install that RunVentoyAsync has
		// already disowned - the bar frozen at Ventoy's last percentage while 15198 derives a Remaining that counts
		// UP once a second - and it poisons the Elapsed the finally then renders. The row itself is cleared in the
		// finally, which also covers the disk-changed return that never reaches this catch.
		catch (Exception ex)
		{
			operationTimer.Stop(); operationStopwatch.Stop();
			NotifyOperationDone(false); SaveLogToDesktop(); ShowError(L("ErrMultiBoot"), ex);
		}
		finally
		{
			_progressFullRange = false; operationTimer.Stop(); operationStopwatch.Stop();
			// Pass a status on the way out, like the ISO download at 12617: nothing else here writes StatusText when
			// the flow ends badly, so a failed install - or the disk-changed return, which throws nothing - left
			// "Setting up multi-boot engine on Disk N..." on screen with the operation long gone. Clear the row too: the
			// bar still holds whatever percentage Ventoy last wrote. Only a completed install passes null and keeps
			// its row - RefreshDisksAsync has written its own status and the 100% is pinned on purpose.
			SetBusy(busy: false, success ? null : L("SxReady"));
			if (!success) ResetProgressWidgets();
		}
		}
		finally { _toolOpStarting = false; }
	}

	// True if the disk already carries a Ventoy data partition (exFAT/NTFS volume labelled "Ventoy").
	private async Task<bool> DiskHasVentoyAsync(int number)
	{
		try
		{
			string o = await RunProcessCaptureAsync("powershell.exe",
				"-NoProfile -Command \"(Get-Disk -Number " + number +
				" | Get-Partition | Get-Volume | Where-Object { $_.FileSystemLabel -eq 'Ventoy' } | Measure-Object).Count\"");
			return int.TryParse(o.Trim(), out int c) && c > 0;
		}
		catch { return false; }
	}

	// Opens the Ventoy data partition (where ISOs live) in Explorer, if it has a drive letter.
	private async Task OpenVentoyDataPartitionAsync(int number)
	{
		try
		{
			string letter = (await RunProcessCaptureAsync("powershell.exe",
				"-NoProfile -Command \"(Get-Disk -Number " + number +
				" | Get-Partition | Get-Volume | Where-Object { $_.FileSystemLabel -eq 'Ventoy' } | Select-Object -First 1).DriveLetter\"")).Trim();
			if (letter.Length >= 1 && char.IsLetter(letter[0]))
				Process.Start(new ProcessStartInfo(letter[0] + ":\\") { UseShellExecute = true });
		}
		catch { }
	}

	// Ensures the Ventoy engine is available locally (cached in LocalAppData). Downloads the latest Windows
	// release on first use after asking the user. Returns the path to Ventoy2Disk.exe, or null if declined.
	// The SHA-256 the publisher published for one release asset, taken from the release JSON this flow
	// has already downloaded - no extra request, and the same TLS connection that produced the URL.
	//
	// Ventoy publishes them twice: as a sha256.txt asset and as lines in the release body, of the shape
	//     082c478e...a9  ventoy-1.1.18-windows.zip
	// Matching on the FILE NAME rather than on position is what keeps this correct when the release adds
	// or reorders assets - there are four of them, and only one is the Windows zip.
	private static string? ExpectedSha256For(string releaseJson, string fileName)
	{
		if (string.IsNullOrWhiteSpace(releaseJson) || string.IsNullOrWhiteSpace(fileName)) return null;
		var m = Regex.Match(releaseJson, @"\b([0-9a-fA-F]{64})\b[^0-9a-fA-F\n\r]{1,8}" + Regex.Escape(fileName));
		return m.Success ? m.Groups[1].Value.ToLowerInvariant() : null;
	}

	private async Task<string?> EnsureVentoyAsync()
	{
		string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DriveForge", "Tools", "ventoy");
		string? found = FindVentoyExe(root);
		if (found != null) return await EnsureVentoyTrustedAsync(found) ? found : null;   // re-verify the cached binary each run (guards cache-poisoning) before running it elevated

		// A translated body under an English title. MbMultiBootTitle is what every other dialog in this flow
		// already uses.
		if (MessageBox.Show(L("Mb038"),
				L("MbMultiBootTitle"), MessageBoxButton.YesNo, MessageBoxImage.Information) != MessageBoxResult.Yes)
			return null;

		Directory.CreateDirectory(root);
		SetBusy(busy: true, L("BzVentoy"));
		try
		{
			using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(8) };
			http.DefaultRequestHeaders.UserAgent.ParseAdd("DriveForge");
			string api = await http.GetStringAsync("https://api.github.com/repos/ventoy/Ventoy/releases/latest");
			var m = Regex.Match(api, "\"browser_download_url\"\\s*:\\s*\"([^\"]*windows\\.zip)\"", RegexOptions.IgnoreCase);
			if (!m.Success) throw new InvalidOperationException("Could not find the Ventoy Windows download on GitHub.");
			string url = m.Groups[1].Value;
			if (!url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://objects.githubusercontent.com/", StringComparison.OrdinalIgnoreCase))
				throw new InvalidOperationException("Unexpected Ventoy download host (not github.com): " + url);
			Log("Downloading Ventoy: " + url);
			byte[] bytes = await http.GetByteArrayAsync(url);
			// Verify the bytes against the hash the publisher published, BEFORE extracting and before anything
			// is run. Measured 2026-10-14: Ventoy2Disk.exe is NotSigned, so the Authenticode gate further down
			// can never succeed - it asks the person the same question whether the file is genuine or planted,
			// which is a question nobody can answer from what they are shown. This one has an answer.
			//
			// A release that publishes no hash is not treated as a failure: that would break the feature on a
			// future release that drops the practice. It is written to the log instead, so the difference
			// between 'verified' and 'nothing to verify against' is visible rather than assumed.
			string assetName = url.Substring(url.LastIndexOf('/') + 1);
			string? expected = ExpectedSha256For(api, assetName);
			if (expected == null)
				Log("WARNING: the Ventoy release publishes no SHA-256 for " + assetName + "; the download could "
					+ "not be checked against a published hash.");
			else
			{
				string actual;
				using (var sha = System.Security.Cryptography.SHA256.Create())
					actual = Convert.ToHexString(sha.ComputeHash(bytes)).ToLowerInvariant();
				if (!string.Equals(actual, expected, StringComparison.Ordinal))
					throw new InvalidOperationException("The downloaded Ventoy engine does not match the checksum "
						+ "its publisher published, so it was not used.\r\n\r\nFile: " + assetName
						+ "\r\nPublished: " + expected + "\r\nDownloaded: " + actual);
				Log("Ventoy download verified against the published SHA-256 (" + expected.Substring(0, 16) + "...).");
			}
			string zip = Path.Combine(root, "ventoy-windows.zip");
			// The archive unpacks into a folder named after its version, so extracting beside what is already there
			// leaves two engines - which FindVentoyExe refuses, on this run and on every one after it.
			Directory.Delete(root, recursive: true);
			Directory.CreateDirectory(root);
			await File.WriteAllBytesAsync(zip, bytes);
			ZipFile.ExtractToDirectory(zip, root, overwriteFiles: true);
			try { File.Delete(zip); } catch { }
			found = FindVentoyExe(root);
			if (found == null) throw new InvalidOperationException("Ventoy2Disk.exe was not found after extracting the download.");
			return await EnsureVentoyTrustedAsync(found) ? found : null;
		}
		finally { SetBusy(busy: false); }
	}

	// EXACTLY one, or nothing.
	//
	// This used to be `.FirstOrDefault()` over a recursive search, and EnsureWimlibAsync carries the reason
	// that is wrong, in its own words, about its own loader: "at fixed paths rather than by searching the tree
	// for anything named wimlib-imagex.exe — that search returned the first match in enumeration order, which
	// an attacker chooses." Both tools live under %LOCALAPPDATA%, which every program running as this user can
	// write to, and both are then started ELEVATED. The lesson was learnt for one of them and not for its
	// sibling; a planted copy only has to sort earlier than the real one.
	//
	// A second match is not repaired in place either — the caller throws the folder away and extracts again,
	// which is what the wimlib loader does for the same reason.
	//
	// No longer static, so the refusal can reach the log: a guard that declines in silence looks exactly like
	// a cache that was simply empty, and the difference is the whole point of it.
	private string? FindVentoyExe(string root)
	{
		try
		{
			if (!Directory.Exists(root)) return null;
			string[] found = Directory.GetFiles(root, "Ventoy2Disk.exe", SearchOption.AllDirectories);
			if (found.Length == 1) return found[0];
			if (found.Length > 1) Log("Refusing the cached multi-boot engine: " + found.Length
				+ " copies of Ventoy2Disk.exe under " + root + ". Re-extracting from the official download.");
			return null;
		}
		catch { return null; }
	}

	// True when the file carries a VALID Authenticode signature (full trust-chain check via Get-AuthenticodeSignature).
	private async Task<bool> IsAuthenticodeValidAsync(string path)
	{
		try
		{
			string o = await RunProcessCaptureAsync("powershell.exe",
				"-NoProfile -Command \"(Get-AuthenticodeSignature -LiteralPath '" + path.Replace("'", "''") + "').Status\"");
			return o.Trim().Equals("Valid", StringComparison.OrdinalIgnoreCase);
		}
		catch { return false; }
	}

	// Gate before running the (elevated, whole-disk-destructive) Ventoy binary: require a valid Authenticode signature,
	// else make the user explicitly accept running an unverified binary. Guards a MITM'd download or a poisoned cache.
	private async Task<bool> EnsureVentoyTrustedAsync(string exe)
	{
		if (await IsAuthenticodeValidAsync(exe)) return true;
		return MessageBox.Show(string.Format(L("MbVentoyUnsigned"), exe),
			L("MbMultiBootTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;
	}

	// Runs Ventoy2Disk.exe in command-line mode and reports progress from its cli_percent.txt / cli_done.txt files.
	private async Task RunVentoyAsync(string exePath, int physicalDrive, bool install)
	{
		string dir = Path.GetDirectoryName(exePath)!;
		foreach (var f in new[] { "cli_done.txt", "cli_percent.txt", "cli_log.txt" })
			try { File.Delete(Path.Combine(dir, f)); } catch { }
		// A completion file left from an earlier run that could not be removed says nothing about THIS run: then only the exit code counts.
		bool staleDone = File.Exists(Path.Combine(dir, "cli_done.txt"));

		string args = install
			? $"VTOYCLI /I /PhyDrive:{physicalDrive} /GPT /NOUSBCheck"
			: $"VTOYCLI /U /PhyDrive:{physicalDrive}";

		var result = await Task.Run(() =>
		{
			var psi = new ProcessStartInfo
			{
				FileName = exePath, Arguments = args, WorkingDirectory = dir,
				UseShellExecute = false, CreateNoWindow = true,
				RedirectStandardOutput = true, RedirectStandardError = true
			};
			var sbOut = new StringBuilder();
			using var p = new Process { StartInfo = psi };
			p.OutputDataReceived += (_, ev) => { if (ev.Data != null) lock (sbOut) sbOut.AppendLine(ev.Data); };
			p.ErrorDataReceived += (_, ev) => { if (ev.Data != null) lock (sbOut) sbOut.AppendLine(ev.Data); };
			p.Start(); p.BeginOutputReadLine(); p.BeginErrorReadLine();
			// Join the activeProcess contract. Ventoy repartitions the WHOLE disk, and without this it was the one
			// child process Stop could not reach and Window_Closing's kill path (line 888) could not see: pressing
			// Stop did nothing, and closing the app left Ventoy running on, and still writing to, the disk.
			activeProcess = p;
			try
			{
				string pctFile = Path.Combine(dir, "cli_percent.txt");
				while (!p.WaitForExit(400))
				{
					if (stopRequested)
					{
						try { p.Kill(entireProcessTree: true); } catch { }
						break;
					}
					try
					{
						if (File.Exists(pctFile) && int.TryParse(File.ReadAllText(pctFile).Trim(), out int pct))
						{
							int v = Math.Max(0, Math.Min(100, pct));
							Dispatcher.Invoke(() => ProgressBar.Value = v);
						}
					}
					catch { }
				}
				p.WaitForExit();
			}
			finally
			{
				// Only hand back ownership if it is still ours — a later operation may already have claimed it.
				if (ReferenceEquals(activeProcess, p)) activeProcess = null;
			}
			string done = ""; try { done = File.ReadAllText(Path.Combine(dir, "cli_done.txt")).Trim(); } catch { }
			string log = ""; try { log = File.ReadAllText(Path.Combine(dir, "cli_log.txt")); } catch { }
			bool ok = staleDone ? p.ExitCode == 0 : done.StartsWith("0") || (done.Length == 0 && p.ExitCode == 0);
			return (ok, done, log, output: sbOut.ToString().Trim());
		});

		if (!string.IsNullOrEmpty(result.output)) Log("Ventoy: " + result.output);
		if (!string.IsNullOrEmpty(result.log)) Log("Ventoy log:\r\n" + result.log);
		if (!result.ok)
			throw new InvalidOperationException("Ventoy reported a failure (status=" + (result.done.Length == 0 ? "none" : result.done) + ").\r\n" + result.log);
	}

}
