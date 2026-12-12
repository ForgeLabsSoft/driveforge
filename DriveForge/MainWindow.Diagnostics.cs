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
	private string CreateDriveDiagnosticKit()
	{
		string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "DriveForge-Drive-Diagnostic-Kit-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
		string[] folders =
		{
			"Benchmark",
			"Surface Scan",
			"Repair Recovery"
		};
		foreach (string folder in folders)
		{
			Directory.CreateDirectory(Path.Combine(root, folder));
		}
		File.WriteAllText(Path.Combine(root, "README.txt"), BuildDiagnosticKitReadme(), Encoding.UTF8);
		File.WriteAllText(Path.Combine(root, "Benchmark", "run-basic-write-test.cmd"), "@echo off\r\necho This is a simple Windows write test. For a professional benchmark, use a dedicated third-party benchmark tool.\r\necho.\r\necho WARNING: this WRITES about 512 MB to the drive's free space. Do NOT run it on a drive you are trying to\r\necho recover deleted files from - the writes can overwrite the very data you want back.\r\necho.\r\nset /p DRIVE=Enter drive letter to test, for example E:\r\nif \"%DRIVE%\"==\"\" (echo No drive entered. & pause & exit /b 1)\r\nchoice /m \"Write about 512 MB of test data to %DRIVE%\"\r\nif errorlevel 2 exit /b 1\r\npowershell -NoProfile -Command \"$p='%DRIVE%\\driveforge-test.bin'; $b=New-Object byte[] (1MB); (New-Object Random).NextBytes($b); $sw=[Diagnostics.Stopwatch]::StartNew(); $fs=[IO.File]::Open($p,[IO.FileMode]::Create,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None); try { for($i=0;$i -lt 512;$i++){ $fs.Write($b,0,$b.Length) }; $fs.Flush($true) } finally { $fs.Close(); Remove-Item $p -Force -ErrorAction SilentlyContinue }; $sw.Stop(); '{0:N1} MB/s' -f (512/$sw.Elapsed.TotalSeconds)\"\r\npause\r\n", Encoding.ASCII);
		File.WriteAllText(Path.Combine(root, "Surface Scan", "run-chkdsk-scan.cmd"), "@echo off\r\nset /p DRIVE=Enter drive letter to scan, for example E:\r\nif \"%DRIVE%\"==\"\" (echo No drive entered. & pause & exit /b 1)\r\nchkdsk %DRIVE% /scan\r\npause\r\n", Encoding.ASCII);
		File.WriteAllText(Path.Combine(root, "Repair Recovery", "run-chkdsk-repair.cmd"), "@echo off\r\necho WARNING: This can take a long time and may lock the drive.\r\nset /p DRIVE=Enter drive letter to repair, for example E:\r\nif \"%DRIVE%\"==\"\" (echo No drive entered. & pause & exit /b 1)\r\nchoice /m \"Run CHKDSK repair on %DRIVE%\"\r\nif errorlevel 2 exit /b 1\r\nchkdsk %DRIVE% /r /x\r\npause\r\n", Encoding.ASCII);
		return root;
	}

	private static string BuildDiagnosticKitReadme()
	{
		return "DriveForge Drive Diagnostic Kit\r\n" +
			"================================\r\n\r\n" +
			"Recommended workflow for HDD / SSD / USB diagnosis:\r\n\r\n" +
			"1. Quick health: DriveForge's Health (SMART) report, or a dedicated third-party SMART tool.\r\n" +
			"2. SMART extended self-test: a dedicated third-party SMART tool.\r\n" +
			"3. Speed benchmark: DriveForge's speed test, or a dedicated third-party benchmark tool.\r\n" +
			"4. Surface / file-system scan: DriveForge's surface test, the CHKDSK /scan script in this folder, or a dedicated surface-scan tool.\r\n" +
			"5. Repair / recovery: the CHKDSK /r script for file-system and bad-sector remap attempts; DriveForge's Recover feature, or a dedicated data-recovery tool, for lost files.\r\n\r\n" +
			"Important:\r\n" +
			"No software can truly repair physical media damage. Tools can detect bad sectors, trigger remapping, recover data, or repair file-system structures. If SMART health is bad or unstable, replace the drive.\r\n\r\n" +
			"This folder contains ready-to-run CHKDSK scan/repair scripts and a simple write-speed test. For SMART health, benchmarking, surface scanning and file recovery, use DriveForge's built-in tools or a dedicated third-party utility of your choice.\r\n";
	}

	private bool NeedsStrongPerformanceWarning(DiskItem disk)
	{
		// Only trust a speed result that actually measured something. A 0 MB/s reading means the test could
		// not run (e.g. no mounted volume on a system/unformatted disk) — that is NOT evidence the drive is slow.
		if (speedResults.TryGetValue(disk.Number, out SpeedResult value) && value.SequentialWriteMb > 0.5)
		{
			return value.Rating != SpeedRating.Good;
		}
		if (disk.BusType.Contains("USB", StringComparison.OrdinalIgnoreCase) && !disk.MediaType.Contains("SSD", StringComparison.OrdinalIgnoreCase))
		{
			return !disk.FriendlyName.Contains("SSD", StringComparison.OrdinalIgnoreCase);
		}
		return false;
	}

	private void UpdateDiskSummary()
	{
		if (!(DiskBox.SelectedItem is DiskItem diskItem))
		{
			DiskSummaryText.Text = L("DSumNoDisk");
			SpeedSummaryText.Text = L("DSpdNotTested");
			RecommendationText.Text = L("DSumSelectDisk");
			WarningBox.Visibility = Visibility.Collapsed;
			return;
		}
		DiskSummaryText.Text = string.Format(L("DkRow"), diskItem.Number) + $": {diskItem.FriendlyName}\n{FormatBytes(diskItem.Size)} | {diskItem.BusType} | {diskItem.MediaType}";
		if (speedResults.TryGetValue(diskItem.Number, out SpeedResult value))
		{
			SpeedSummaryText.Text = string.Format(L("DSpdSummary"), value.SequentialWriteMb.ToString("F1"), value.Random4KWriteMb.ToString("F1"));
			RecommendationText.Text = value.Message;
			// A 0 MB/s reading means the test could not run (no mounted volume / system disk), not a slow drive —
			// don't show the "slow" warning in that case. Only warn on a real, non-Good measurement.
			bool measured = value.SequentialWriteMb > 0.5;
			WarningBox.Visibility = (!measured || value.Rating == SpeedRating.Good) ? Visibility.Collapsed : Visibility.Visible;
			WarningText.Text = (value.Rating == SpeedRating.Bad) ? L("DWarnBad") : L("DWarnSlow");
		}
		else
		{
			SpeedSummaryText.Text = L("DSpdNotTested");
			RecommendationText.Text = (diskItem.IsSystem ? L("DSumBlockedSys") : string.Format(L("DSumSpeedRec"), diskItem.HealthText));
			WarningBox.Visibility = Visibility.Collapsed;
		}
	}

	// Colour for the big Health Status card, from the OS health label alone: green = good, amber = caution, grey =
	// unknown, red = bad. Shared so every path that renders the card (full report, placeholder, no-selection) agrees —
	// the card is INSIDE the same border as ToolHealthText, so leaving a stale colour there produces a self-contradicting
	// card such as a green box labelled "Unhealthy".
	// Takes the RAW status (DiskItem.RawHealth). The words below are Windows' own and are English in every locale;
	// matching them against a translated label painted healthy drives red in the languages that translate it.
	private System.Windows.Media.Color HealthCardColor(string healthText)
	{
		string h = (healthText ?? "").ToLowerInvariant();
		// Test the BAD words FIRST. A status like "Health: Unhealthy/Unknown" also contains "unknown", so checking that
		// earlier would paint the card GREY while the label inside the very same card reads "Unhealthy" — the same
		// substring trap that made the destructive-op health gate blind ("Unhealthy" contains "Healthy").
		if (h.Contains("unhealthy") || h.Contains("degraded") || h.Contains("fail")) return System.Windows.Media.Color.FromRgb(180, 40, 40);
		if (h.Contains("warn") || h.Contains("caution")) return System.Windows.Media.Color.FromRgb(180, 120, 10);
		if (IsHealthy(healthText)) return System.Windows.Media.Color.FromRgb(22, 163, 74);
		if (string.IsNullOrWhiteSpace(h) || h.Contains("unknown")) return System.Windows.Media.Color.FromRgb(71, 85, 105);
		return System.Windows.Media.Color.FromRgb(180, 40, 40);
	}

	// The physical disk (identity, not object reference) the "Drive tools" overview card currently reflects. A
	// background/post-operation disk-list refresh re-selects the SAME physical disk under a NEW DiskItem instance
	// (e.g. right after Wipe's diskpart clean fires a device-change refresh) — without this guard that re-render
	// the card even though the user never touched a diagnostic tool, which reads as an unrequested "Health" popping
	// up mid-Erase. Only a genuine switch to a DIFFERENT disk (or none) updates the card.
	private string _lastOverviewDiskKey = "\0uninitialized";

	private void UpdateDriveToolOverview()
	{
		string overviewKey = DiskBox.SelectedItem is DiskItem selDisk ? DiskIdentityKey(selDisk) : "";
		if (overviewKey == _lastOverviewDiskKey) return;
		_lastOverviewDiskKey = overviewKey;
		// The transcript and the status line describe an operation on a drive, so they stop being true the
		// moment a different drive is selected - a "Format completed." line and a diskpart transcript,
		// standing under a drive nothing has been done to. Thirteen of the twenty-one transcripts carry no
		// drive in their header at all.
		// Keyed on the drive the output was WRITTEN for, not on "the selection changed": seven tools call
		// RefreshDisksAsync immediately after writing their output, and that rebuild changes the selection -
		// so clearing on any change would erase the very result the tool had just produced.
		// ...and not while the disk list is being rebuilt. Adding items to an emptied ComboBox makes it
		// select the first row on its own, which reaches here looking exactly like a deliberate change of
		// drive - measured: a Refresh took the transcript from 1864 characters to 0. _syncingDisk is
		// _rebuildingDiskList says exactly that and nothing else.
		if (!_rebuildingDiskList && overviewKey.Length > 0 && _toolOutputDiskKey.Length > 0
			&& !string.Equals(overviewKey, _toolOutputDiskKey, StringComparison.OrdinalIgnoreCase))
		{
			ToolOutputBox.Text = "";
			_toolOutputDiskKey = "";
			ToolStatusText.Text = L("ToolStatusText");   // the XAML default, translated under its control name
		}
		if (!(DiskBox.SelectedItem is DiskItem disk))
		{
			ToolDriveTitleText.Text = L("DToolNoDrive");
			ToolHealthText.Text = L("DHlUnknown");
			ToolTemperatureText.Text = "-- °C";
			ToolFirmwareText.Text = L("DToolFwUnknown");
			ToolSerialText.Text = L("DToolSerUnknown");
			ToolInterfaceText.Text = L("DToolIfUnknown");
			ToolSizeText.Text = L("DToolSizeUnknown");
			ToolRecommendationDetailText.Text = L("DToolSelectBegin");
			SmartGrid.ItemsSource = Array.Empty<SmartRow>();
			HealthStatusCard.Background = new System.Windows.Media.SolidColorBrush(HealthCardColor(""));   // grey, matches "Unknown"
			if (HealthTrendText != null) HealthTrendText.Text = "";
			if (HealthTrendBox != null) HealthTrendBox.Visibility = Visibility.Collapsed;
			ShowSpeedFor(null);
			return;
		}
		// If we already hold a health/SMART report for this disk (e.g. a Refresh or re-selection rebuilt the
		// combo), re-render the full detailed view instead of the placeholder — otherwise the SMART table
		// gets wiped every time the disk list refreshes.
		// Match on IDENTITY, not just the number: disk numbers are recycled when removable drives are swapped, and this
		// cached report now carries the previous drive's reliability counters — which drive the failure verdict directly.
		// Re-rendering it for a different physical drive would show that drive's counters (red "replace" on a healthy
		// stick, or a green "no failure signs" on a dying one) plus its trend note, under the new drive's name.
		if (_diagDisk != null && _diagReport != null && _diagDisk.Number == disk.Number
			&& string.Equals(DiskIdentityKey(_diagDisk), DiskIdentityKey(disk), StringComparison.OrdinalIgnoreCase))
		{
			UpdateHealthVisuals(disk, _diagReport, recordTrend: false);
			ShowSpeedFor(disk);
			return;
		}
		// No report yet for this disk — clear any stale SMART rows left over from a previously selected disk.
		SmartGrid.ItemsSource = Array.Empty<SmartRow>();
		// The trend note and temperature sparkline sit directly under the drive title, so leaving the PREVIOUS drive's
		// text there reads as a verdict about THIS one — e.g. a dying drive's "back up your data" warning under a healthy
		// SSD's name, or worse, a reassuring "status stable" line under the dying drive. Clear both with the SMART rows.
		if (HealthTrendText != null) HealthTrendText.Text = "";
		if (HealthTrendBox != null) HealthTrendBox.Visibility = Visibility.Collapsed;
		_trendSerial = "";
		ToolDriveTitleText.Text = string.Format(L("DkRow"), disk.Number) + $" - {disk.FriendlyName}";
		ToolHealthText.Text = LHealth(disk.RawHealth);
		// Recolour the card for THIS drive from its OS health label (no report yet, so no predictive escalation). Without
		// this the previous drive's red/green verdict colour stays behind the freshly-updated label inside the same card.
		HealthStatusCard.Background = new System.Windows.Media.SolidColorBrush(HealthCardColor(disk.RawHealth));
		ToolTemperatureText.Text = "-- °C";
		ToolFirmwareText.Text = L("DToolFwNotExposed");
		ToolSerialText.Text = L("DToolSerByHealth");
		ToolInterfaceText.Text = string.Format(L("DToolIfFmt"), disk.BusType, disk.MediaType);
		ToolSizeText.Text = string.Format(L("DToolSizeLetters"), FormatBytes(disk.Size), FormatDriveLetters(disk));
		ToolRecommendationDetailText.Text = disk.IsSystem ? L("DToolSysBlocked") : L("DToolRunDetails");
		ShowSpeedFor(disk);
	}

	// Last health/SMART report rendered — kept so the diagnostics view can be re-rendered in a new
	// language without re-running the (side-effecting) report query.
	private DiskItem? _diagDisk;

	private string? _diagReport;

	// recordTrend: true for a live health/SMART read (appends to the persisted history). false when merely
	// re-rendering the cached report after a disk-list refresh, so we don't log a phantom "check".
	private void UpdateHealthVisuals(DiskItem disk, string report, bool recordTrend = true)
	{
		_diagDisk = disk; _diagReport = report;
		ToolDriveTitleText.Text = string.Format(L("DkRow"), disk.Number) + $" - {disk.FriendlyName}";
		ToolHealthText.Text = LHealth(disk.RawHealth);
		ToolTemperatureText.Text = ExtractReportValue(report, "Temperature") is string temperature && !string.IsNullOrWhiteSpace(temperature) ? temperature + " °C" : "-- °C";
		ToolFirmwareText.Text = string.Format(L("DToolFwFmt"), ExtractReportValue(report, "FirmwareVersion", L("DToolNotExposed")));
		ToolSerialText.Text = string.Format(L("DToolSerFmt"), ExtractReportValue(report, "SerialNumber", L("DToolNotExposed")));
		ToolInterfaceText.Text = string.Format(L("DToolIfFmt"), disk.BusType, disk.MediaType);
		ToolSizeText.Text = string.Format(L("DToolSizePartition"), FormatBytes(disk.Size), disk.PartitionStyle);
		var pred = FailurePrediction(disk, report);
		ToolRecommendationDetailText.Text = pred.Text + "\n" + BuildHealthRecommendation(disk);
		SmartGrid.ItemsSource = BuildSmartRows(disk, report);
		// Colour the Health Status card: green = good, amber = caution, red = bad, grey = unknown.
		System.Windows.Media.Color card = HealthCardColor(disk.RawHealth);
		// Escalate the card if the predictive verdict is worse than the OS health label (uncorrectable errors / high wear).
		if (pred.Level == 2) card = System.Windows.Media.Color.FromRgb(180, 40, 40);
		else if (pred.Level == 1 && IsHealthy(disk.RawHealth)) card = System.Windows.Media.Color.FromRgb(180, 120, 10);
		HealthStatusCard.Background = new System.Windows.Media.SolidColorBrush(card);
		if (recordTrend)
		{
			string trendSerial = ExtractReportValue(report, "SerialNumber", "");
			_trendNoteDiskKey = DiskIdentityKey(disk);
			HealthTrendText.Text = RecordHealthTrend(trendSerial, disk.RawHealth, ToolTemperatureText.Text);
			DrawHealthTrend(trendSerial);
		}
		else
		{
			// Redrawing (a language change, a disk-list refresh) must not append a check — but the sentence still has
			// to follow the language, or it sits in the previous one under a card that has just been translated.
			HealthTrendText.Text = RenderTrendNote(DiskIdentityKey(disk));
		}
	}

	// Predictive failure verdict from Windows per-disk reliability counters (uncorrectable errors, wear, health,
	// temperature) — the controller-independent signal that works on SATA, NVMe and many USB bridges, unlike raw
	// ATA attribute IDs. Returns (level: 0 healthy / 1 watch / 2 replace / -1 unknown, localized text).
	private (int Level, string Text) FailurePrediction(DiskItem disk, string report)
	{
		long Get(string k) => long.TryParse(ExtractReportValue(report, k)?.Trim(), out long n) ? n : -1;
		long ruc = Get("ReadErrorsUncorrected"), wuc = Get("WriteErrorsUncorrected");
		long rtot = Get("ReadErrorsTotal"), wtot = Get("WriteErrorsTotal");
		// NOTE: classic ATA SMART "Reallocated Sector Count" / "Current Pending Sector Count" (attrs 5/197) are NOT
		// exposed by MSFT_StorageReliabilityCounter (confirmed against real Get-StorageReliabilityCounter output —
		// it has no ReallocatedSectors/PendingSectors property on any bus), so a lookup for them here would always
		// return the "not present" sentinel and never actually escalate anything. Not attempted; the app already
		// points users at a dedicated third-party SMART tool for attribute-level detail it doesn't have access to.
		int wear = (int)Get("Wear"), temp = (int)Get("Temperature");
		string h = disk.RawHealth.ToLowerInvariant();
		// Require REAL reliability data before returning a confident verdict. This once read DiskItem.HealthText, a
		// computed property that is NEVER empty (it always starts with "Health: "), so including it here made anyData
		// unconditionally true, turned the "not enough data" branch below into dead code, and let a drive that exposes
		// NO counters at all — a USB bridge that hides SMART, say — be painted green with "No failure signs". A bad OS
		// health label still counts as data (it alone is enough to say "replace"), but a good one no longer substitutes
		// for counters we never read.
		//
		// It reads the RAW status now, which keeps that property: a drive reporting no status at all gives an empty
		// string here rather than a translated "Health: ..." sentence, so it correctly counts as no data.
		bool badHealthLabel = h.Contains("unhealthy") || h.Contains("warn") || h.Contains("caution") || h.Contains("fail");
		bool anyData = ruc >= 0 || wuc >= 0 || rtot >= 0 || wtot >= 0 || wear >= 0 || temp >= 0 || badHealthLabel;
		var reasons = new List<string>();
		bool replace = false, watch = false;

		if (h.Contains("unhealthy") || h.Contains("warn") || h.Contains("caution") || h.Contains("fail"))
		{ replace = true; reasons.Add(string.Format(L("PredReasonHealth"), disk.HealthText)); }
		if (ruc > 0 || wuc > 0) { replace = true; reasons.Add(string.Format(L("PredReasonUncorrected"), Math.Max(ruc, 0), Math.Max(wuc, 0))); }
		if (wear >= 90) { replace = true; reasons.Add(string.Format(L("PredReasonWear"), wear)); }
		else if (wear >= 70) { watch = true; reasons.Add(string.Format(L("PredReasonWear"), wear)); }
		if (!replace && (rtot > 100 || wtot > 100)) { watch = true; reasons.Add(string.Format(L("PredReasonErrors"), Math.Max(rtot, 0) + Math.Max(wtot, 0))); }
		if (temp >= 60) { watch = true; reasons.Add(string.Format(L("PredReasonTemp"), temp)); }

		if (!anyData) return (-1, L("PredUnknown"));
		int level = replace ? 2 : watch ? 1 : 0;
		string verdict = level == 2 ? "⚠ " + L("PredReplace") : level == 1 ? "● " + L("PredWatch") : "✓ " + L("PredHealthy");
		return (level, reasons.Count > 0 ? verdict + " — " + string.Join("; ", reasons) : verdict);
	}

	private string _trendSerial = "";

	private void HealthTrendCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => DrawHealthTrend(_trendSerial);

	// Reads the saved temperature history for a drive serial (oldest → newest).
	private List<(DateTime Date, double Temp)> ReadTempHistory(string serial)
	{
		var result = new List<(DateTime, double)>();
		try
		{
			if (string.IsNullOrWhiteSpace(serial)) return result;
			string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DriveForge", "health-history.json");
			if (!File.Exists(path)) return result;
			var list = JsonSerializer.Deserialize<List<HealthSnap>>(File.ReadAllText(path)) ?? new List<HealthSnap>();
			foreach (var s in list.Where(s => s.Serial == serial).OrderBy(s => s.Date))
			{
				var m = Regex.Match(s.Temp ?? "", "\\d+");
				if (m.Success && int.TryParse(m.Value, out int t) && t > 0 && t < 150) result.Add((s.Date, t));
			}
		}
		catch { }
		return result;
	}

	// Draws a small temperature sparkline for the selected drive from its recorded health history.
	private void DrawHealthTrend(string serial)
	{
		if (HealthTrendCanvas == null) return;
		_trendSerial = serial;
		HealthTrendCanvas.Children.Clear();
		var pts = ReadTempHistory(serial);
		if (pts.Count < 2)
		{
			if (HealthTrendBox != null) HealthTrendBox.Visibility = Visibility.Collapsed;
			return;
		}
		if (HealthTrendBox != null) HealthTrendBox.Visibility = Visibility.Visible;

		double w = HealthTrendCanvas.ActualWidth; if (w < 10) w = 540;
		double h = HealthTrendCanvas.ActualHeight; if (h < 10) h = 66;
		double pad = 8;
		double minT = pts.Min(p => p.Temp), maxT = pts.Max(p => p.Temp);
		if (maxT - minT < 1) maxT = minT + 1;
		if (HealthTrendRangeText != null) HealthTrendRangeText.Text = $"{minT:F0}–{maxT:F0} °C ({pts.Count})";

		var line = (System.Windows.Media.Brush)FindResource("BlueBrush");
		var muted = (System.Windows.Media.Brush)FindResource("Border2Brush");
		// baseline
		var baseLine = new System.Windows.Shapes.Line { X1 = pad, Y1 = h - pad, X2 = w - pad, Y2 = h - pad, Stroke = muted, StrokeThickness = 1 };
		HealthTrendCanvas.Children.Add(baseLine);

		var poly = new System.Windows.Shapes.Polyline { Stroke = line, StrokeThickness = 2, StrokeLineJoin = System.Windows.Media.PenLineJoin.Round };
		int n = pts.Count;
		for (int i = 0; i < n; i++)
		{
			double x = pad + (w - 2 * pad) * (n == 1 ? 0 : (double)i / (n - 1));
			double y = (h - pad) - (h - 2 * pad) * ((pts[i].Temp - minT) / (maxT - minT));
			poly.Points.Add(new System.Windows.Point(x, y));
		}
		HealthTrendCanvas.Children.Add(poly);

		var lastPt = poly.Points[poly.Points.Count - 1];
		var dot = new System.Windows.Shapes.Ellipse { Width = 7, Height = 7, Fill = line };
		System.Windows.Controls.Canvas.SetLeft(dot, lastPt.X - 3.5);
		System.Windows.Controls.Canvas.SetTop(dot, lastPt.Y - 3.5);
		HealthTrendCanvas.Children.Add(dot);
	}

	// What the trend sentence says, kept so it can be re-rendered in a new language without recording a new check.
	// Storing the finished STRING would freeze it in the language it was first written in, which is the bug this
	// exists to fix; storing the ingredients lets L() do its job every time the card is redrawn.
	//
	// It carries the identity of the drive it describes, and is only rendered for that drive. The first attempt
	// cleared it defensively in the "no drive selected" branch instead — and a language change rebuilds the disk
	// list, so SelectedItem is briefly null and the note was discarded a moment before the redraw that needed it.
	// Measured: the sentence vanished on every language change. An identity check cannot be mistimed that way.
	private (string DiskKey, string Kind, int Count, DateTime First, DateTime Prev, string Health)? _lastTrendNote;

	private string _trendNoteDiskKey = "";

	/// <summary>The trend sentence for this drive in the CURRENT language, or "" if we hold none for it.</summary>
	private string RenderTrendNote(string diskKey)
	{
		if (!_lastTrendNote.HasValue) return "";
		var t = _lastTrendNote.Value;
		if (!string.Equals(t.DiskKey, diskKey, StringComparison.OrdinalIgnoreCase)) return "";
		return t.Kind switch
		{
			"first" => L("DTrendFirst"),
			"changed" => string.Format(L("DTrendChanged"), t.Health, t.Prev.ToLocalTime().ToString("yyyy-MM-dd")),
			_ => string.Format(L("DTrendStable"), t.Count, t.First.ToLocalTime().ToString("yyyy-MM-dd"), LHealth(t.Health)),
		};
	}

	// Records a health snapshot per drive serial and returns a short trend note (stable / degrading).
	private string RecordHealthTrend(string serial, string health, string temp)
	{
		try
		{
			if (string.IsNullOrWhiteSpace(serial) || serial.Equals("not exposed", StringComparison.OrdinalIgnoreCase)) return "";
			string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DriveForge", "health-history.json");
			List<HealthSnap> list = new List<HealthSnap>();
			try { if (File.Exists(path)) list = JsonSerializer.Deserialize<List<HealthSnap>>(File.ReadAllText(path)) ?? new List<HealthSnap>(); } catch { }
			var mine = list.Where(s => s.Serial == serial).OrderBy(s => s.Date).ToList();
			list.Add(new HealthSnap { Serial = serial, Date = DateTime.UtcNow, Health = health, Temp = temp });
			if (list.Count > 1000) list = list.Skip(list.Count - 1000).ToList();
			// Atomic write: a crash mid-write must not truncate the whole history file.
			try { Directory.CreateDirectory(Path.GetDirectoryName(path)); string tmp = path + ".tmp"; File.WriteAllText(tmp, JsonSerializer.Serialize(list)); File.Move(tmp, path, true); } catch { }

			int count = mine.Count + 1;
			if (mine.Count == 0)
			{
				_lastTrendNote = (_trendNoteDiskKey, "first", count, DateTime.UtcNow, DateTime.UtcNow, health);
				return RenderTrendNote(_trendNoteDiskKey);
			}
			var first = mine.First();
			var prev = mine.Last();
			// Compare against the most recent prior check, and report when THAT transition happened (not the first-ever date).
			if (IsHealthy(prev.Health) && !IsHealthy(health))
			{
				_lastTrendNote = (_trendNoteDiskKey, "changed", count, first.Date, prev.Date, health);
				return RenderTrendNote(_trendNoteDiskKey);
			}
			_lastTrendNote = (_trendNoteDiskKey, "stable", count, first.Date, prev.Date, health);
			return RenderTrendNote(_trendNoteDiskKey);
		}
		catch { return ""; }
	}

	private void UpdateSmartVisuals(DiskItem disk, string report)
	{
		UpdateHealthVisuals(disk, report);
		ToolRecommendationDetailText.Text = L("DSmartLoaded");
	}

	// The speed panel belongs to the drive it was measured on. It had ONE writer, UpdateSpeedVisuals,
	// reachable only when a cached result exists - so after the first test the panel could never go back
	// to the idle state, which is why selecting a drive that has not been tested left the previous
	// drive's MB/s and its verdict sitting under the new drive's name. The dangerous direction is the
	// flattering one: a fast NVMe's "Good for Windows To Go" reading, left standing over a cheap stick.
	// The idle texts are the XAML defaults, already translated in all 17 languages under their control
	// names, so nothing new is needed - the code simply never returned to them.
	private void ShowSpeedFor(DiskItem? disk)
	{
		if (disk != null && speedResults.TryGetValue(disk.Number, out SpeedResult cached))
			{ UpdateSpeedVisuals(cached); return; }
		SequentialSpeedBar.Value = 0;
		RandomSpeedBar.Value = 0;
		SpeedVisualText.Text = L("SpeedVisualText");
		SpeedAdviceText.Text = L("SpeedAdviceText");
	}

	private void UpdateSpeedVisuals(SpeedResult speedResult)
	{
		SequentialSpeedBar.Value = Math.Min(SequentialSpeedBar.Maximum, Math.Max(0.0, speedResult.SequentialWriteMb));
		RandomSpeedBar.Value = Math.Min(RandomSpeedBar.Maximum, Math.Max(0.0, speedResult.Random4KWriteMb));
		SpeedVisualText.Text = string.Format(L("DSpdVisual"), speedResult.SequentialWriteMb.ToString("F1"), speedResult.Random4KWriteMb.ToString("F1"));
		SpeedAdviceText.Text = BuildSpeedRecommendation(speedResult);
	}

	private IReadOnlyList<SmartRow> BuildSmartRows(DiskItem disk, string report)
	{
		bool healthy = IsHealthy(disk.RawHealth);
		bool operOk = disk.OperationalStatus.Contains("OK", StringComparison.OrdinalIgnoreCase);
		List<SmartRow> rows = new List<SmartRow>
		{
			new SmartRow("01", L("SmHealth"), LHealth(disk.RawHealth), healthy ? L("SmStGood") : L("SmStCheck"), healthy ? "good" : "warn"),
			new SmartRow("02", L("SmOper"), disk.OperationalStatus, operOk ? L("SmStGood") : L("SmStInfo"), operOk ? "good" : "info"),
			new SmartRow("03", L("SmBus"), disk.BusType, L("SmStInfo"), "info"),
			new SmartRow("04", L("SmMedia"), disk.MediaType, L("SmStInfo"), "info"),
			new SmartRow("05", L("SmPart"), disk.PartitionStyle, L("SmStInfo"), "info"),
			new SmartRow("06", L("SmLetters"), FormatDriveLetters(disk), L("SmStInfo"), "info")
		};
		// The lookup key (2nd arg) is the English field name in the PowerShell report and must NOT be localized;
		// only the visible label (3rd arg) is.
		AddReliabilityRow(rows, report, "Temperature", L("SmTemp"));
		AddReliabilityRow(rows, report, "PowerOnHours", L("SmPowerOn"));
		// MSFT_StorageReliabilityCounter's real property is StartStopCycleCount — "PowerCycleCount" is not a field
		// this class exposes, so the lookup below always failed silently and this row never appeared.
		AddReliabilityRow(rows, report, "StartStopCycleCount", L("SmPowerCycles"));
		AddReliabilityRow(rows, report, "ReadErrorsTotal", L("SmReadTotal"));
		AddReliabilityRow(rows, report, "ReadErrorsUncorrected", L("SmReadUnc"));
		AddReliabilityRow(rows, report, "WriteErrorsTotal", L("SmWriteTotal"));
		AddReliabilityRow(rows, report, "WriteErrorsUncorrected", L("SmWriteUnc"));
		AddReliabilityRow(rows, report, "Wear", L("SmWear"));
		AddReliabilityRow(rows, report, "DeviceId", L("SmDeviceId"));
		return rows;
	}

	private void AddReliabilityRow(List<SmartRow> rows, string report, string key, string label)
	{
		string value = ExtractReportValue(report, key);
		if (!string.IsNullOrWhiteSpace(value))
		{
			rows.Add(new SmartRow((rows.Count + 1).ToString("00"), label, value, L("SmStInfo"), "info"));
		}
	}

	private static string ExtractReportValue(string report, string key, string fallback = "")
	{
		Match match = Regex.Match(report ?? "", @"^\s*" + Regex.Escape(key) + @"\s*:\s*(.+?)\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline);
		return match.Success ? match.Groups[1].Value.Trim() : fallback;
	}

	private string BuildHealthRecommendation(DiskItem disk)
	{
		if (!IsHealthy(disk.RawHealth))
		{
			return L("DHealthRecBad");
		}
		return L("DHealthRecOk");
	}

	// Localized health label for the prominent UI and the SMART table's Health Status value. Takes the RAW status
	// and translates it for display - never the other way round. The bad branch formats the raw status through the
	// same "Health: {0}" key DiskItem.HealthText uses, so the wording is unchanged.
	private string LHealth(string? rawHealth)
		=> IsHealthy(rawHealth) ? L("DHlGood")
			: string.IsNullOrWhiteSpace(rawHealth) ? L("DHlUnknown")
			: string.Format(L("DkHealth"), rawHealth);

	// Takes the RAW status from DiskItem.RawHealth, never a translated label: the words matched below are the ones
	// Windows itself reports, and they are English in every locale.
	private static bool IsHealthy(string? healthText)
	{
		if (string.IsNullOrWhiteSpace(healthText)) return false;
		// A drive that reports ANY degradation is not healthy, even if the text also carries an "OK"
		// OperationalStatus — otherwise a Warning drive gets painted green and the alert is suppressed.
		if (healthText.Contains("Warning", StringComparison.OrdinalIgnoreCase) || healthText.Contains("Unhealthy", StringComparison.OrdinalIgnoreCase)
			|| healthText.Contains("Degraded", StringComparison.OrdinalIgnoreCase) || healthText.Contains("Caution", StringComparison.OrdinalIgnoreCase)
			|| healthText.Contains("Bad", StringComparison.OrdinalIgnoreCase) || healthText.Contains("Fail", StringComparison.OrdinalIgnoreCase))
			return false;
		return healthText.Contains("OK", StringComparison.OrdinalIgnoreCase) || healthText.Contains("Healthy", StringComparison.OrdinalIgnoreCase) || healthText.Contains("Good", StringComparison.OrdinalIgnoreCase);
	}

	private string FormatDriveLetters(DiskItem disk)
	{
		return disk.DriveLetters.Count == 0 ? L("SmNoLetter") : string.Join(", ", disk.DriveLetters.Select(letter => letter + ":"));
	}

	private SpeedResult MeasureDiskSpeed(DiskItem disk, Action<int> progress)
	{
		char? c = disk.DriveLetters.Select(char.ToUpperInvariant).FirstOrDefault((char letter) => letter >= 'A' && letter <= 'Z');
		if (!c.HasValue || c.Value == '\0')
		{
			return new SpeedResult(0.0, 0.0, SpeedRating.Unknown, L("DSpdMsgNoVol"));
		}
		string path = Path.Combine($"{c.Value}:\\", "DriveForge-speed-test-" + Guid.NewGuid().ToString("N") + ".bin");
		byte[] array = new byte[1048576];
		new Random(7).NextBytes(array);
		try
		{
			progress(2);
			Stopwatch stopwatch = Stopwatch.StartNew();
			using (FileStream fileStream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1048576, FileOptions.WriteThrough))
			{
				for (int num = 0; num < 64; num++)
				{
					if (stopRequested) throw new OperationCanceledException();
					fileStream.Write(array, 0, array.Length);
					progress(2 + num * 44 / 64); // sequential phase → ~2..46%
				}
				fileStream.Flush(flushToDisk: true);
			}
			stopwatch.Stop();
			double num2 = 64.0 / Math.Max(stopwatch.Elapsed.TotalSeconds, 0.001);
			progress(48);
			byte[] array2 = new byte[4096];
			new Random(11).NextBytes(array2);
			stopwatch.Restart();
			using (FileStream fileStream2 = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.WriteThrough))
			{
				for (int num3 = 0; num3 < 4096; num3++)
				{
					if (stopRequested) throw new OperationCanceledException();
					long position = (long)(num3 * 7919 % 16384) * 4096L; // keep random writes inside the 64 MB already written — don't double the temp file (risks a false 'Bad'/IOException on a near-full drive)
					fileStream2.Position = position;
					fileStream2.Write(array2, 0, array2.Length);
					if ((num3 & 0xFF) == 0) progress(48 + num3 * 48 / 4096); // random phase → ~48..96%
				}
				fileStream2.Flush(flushToDisk: true);
			}
			stopwatch.Stop();
			progress(98);
			double num4 = 16.0 / Math.Max(stopwatch.Elapsed.TotalSeconds, 0.001);
			SpeedRating speedRating = ((num2 >= 80.0 && num4 >= 8.0) ? SpeedRating.Good : ((!(num2 >= 25.0) || !(num4 >= 2.0)) ? SpeedRating.Bad : SpeedRating.Usable));
			return new SpeedResult(num2, num4, speedRating, speedRating switch
			{
				SpeedRating.Good => L("DSpdMsgGood"),
				SpeedRating.Usable => L("DSpdMsgUsable"),
				_ => L("DSpdMsgBad"),
			});
		}
		finally
		{
			TryDeleteFile(path);
		}
	}

	private string BuildSpeedRecommendation(SpeedResult speedResult)
	{
		return speedResult.Rating switch
		{
			SpeedRating.Good => L("DSpdRecGood"),
			SpeedRating.Usable => L("DSpdRecUsable"),
			SpeedRating.Bad => L("DSpdRecBad"),
			_ => L("DSpdRecUnknown")
		};
	}

	private async Task RunChkdskForSelectedDriveAsync(bool repair)
	{
		// chkdsk is allowed on the running-system disk: /scan runs online read-only and /f only schedules a
		// boot-time check — neither erases data. Whole-disk-destructive tools still block IsSystem elsewhere.
		if (!(DiskBox.SelectedItem is DiskItem disk))
		{
			MessageBox.Show(L("DScanNeedDisk"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation);
			return;
		}
		char? driveLetter = disk.DriveLetters.Select(char.ToUpperInvariant).FirstOrDefault(letter => letter >= 'A' && letter <= 'Z');
		if (!driveLetter.HasValue || driveLetter.Value == '\0')
		{
			MessageBox.Show(L("DScanNeedLetter"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation);
			return;
		}
		// Safe default: Yes runs `chkdsk /r /x`, which force-dismounts the volume and can relocate data into found.000.
		if (repair && MessageBox.Show(string.Format(L("DScanRepairConfirm"), driveLetter), L("DScanRepairTitle"), MessageBoxButton.YesNo, MessageBoxImage.Exclamation, MessageBoxResult.No) != MessageBoxResult.Yes)
		{
			return;
		}
		try
		{
			SetBusy(busy: true, repair ? L("DScanBusyRepair") : L("DScanBusyScan"));
			SetToolStatus(repair ? string.Format(L("DScanRunRepair"), driveLetter) : string.Format(L("DScanRunScan"), driveLetter));
			ScanStatusText.Text = repair ? string.Format(L("DScanStatRepair"), driveLetter) : string.Format(L("DScanStatScan"), driveLetter);
			// chkdsk does not report parseable progress, so show an honest moving (indeterminate) bar instead of a fake fixed percentage.
			ScanProgressBar.IsIndeterminate = true;
			string args = repair ? $"{driveLetter}: /r /x" : $"{driveLetter}: /scan";
			ProcessResult result = await RunProcessInternalAsync("chkdsk.exe", args);
			SetToolOutput($"CHKDSK {args}\r\n{L("DScanExitCode")}: {result.ExitCode}\r\n\r\n{result.Output}");
			ScanProgressBar.IsIndeterminate = false; ScanProgressBar.Value = 100;
			bool offlineRepairRequired =
				result.Output.Contains("offline scan and fix", StringComparison.OrdinalIgnoreCase)
				|| result.Output.Contains("snapshot error", StringComparison.OrdinalIgnoreCase)
				|| result.Output.Contains("Shadow copying the specified volume is not supported", StringComparison.OrdinalIgnoreCase)
				|| result.Output.Contains("Cannot lock current drive", StringComparison.OrdinalIgnoreCase)
				|| result.Output.Contains("in use by another process", StringComparison.OrdinalIgnoreCase)
				|| result.Output.Contains("schedule this volume to be checked", StringComparison.OrdinalIgnoreCase)
				// The running-system volume can NEVER be locked for an online /r /x, so a nonzero exit there means
				// "couldn't run online" (schedule at reboot), NOT corruption. This signal is locale-independent, so it
				// also fixes the false "Issues found" report on non-English Windows. (Was hard-gated to !repair before,
				// which made the repair path ALWAYS fall through to the damage report.)
				|| (result.ExitCode != 0 && disk.IsSystem);
			// chkdsk's documented repair-mode exit codes: 0 = no errors; 1 = errors were found AND FIXED (only
			// meaningful with /r /x, i.e. repair=true — /scan alone never fixes anything). The old code only ever
			// treated exit 0 as success, so a REPAIR THAT WORKED (exit 1) fell through to the "issues found, back up
			// your data" branch below — reporting a successful fix as a failure, every time repair actually worked.
			bool repairSucceeded = repair && result.ExitCode == 1;
			// Single source of truth for the verdict, computed ONCE and reused for BOTH the status panel below and
			// the completion MessageBox — a prior version of this fix left the MessageBox's text/icon as SEPARATE
			// ternaries that re-evaluated ExitCode==0/offlineRepairRequired independently, and re-verify caught real
			// cases where they disagreed with the panel (e.g. ExitCode==0 co-occurring with an offlineRepairRequired
			// text-match produced a "needs offline check" popup with a green success icon over a "healthy" panel).
			// 0=ok, 1=offline-required, 2=repaired, 3=issues. ExitCode==0 wins first (unchanged from before this fix):
			// immune to the text-match clauses, none of which require ExitCode!=0, so a genuinely clean run can never
			// be misrouted by them. offlineRepairRequired is next: its disk.IsSystem clause is an invariant about the
			// RUNNING system disk — ANY nonzero exit there (including 1) means chkdsk could not run online and was
			// scheduled for the next reboot, NOT that it fixed anything live, so it must outrank repairSucceeded.
			int verdict = result.ExitCode == 0 ? 0 : offlineRepairRequired ? 1 : repairSucceeded ? 2 : 3;
			switch (verdict)
			{
				case 0:
					ScanStatusText.Text = string.Format(L("DScanOk"), driveLetter);
					ScanAdviceText.Text = L("DScanOkAdvice");
					SetToolStatus(L("DScanOkTool"));
					break;
				case 1:
					ScanStatusText.Text = string.Format(L("DScanOffline"), driveLetter);
					// The generic offline advice says "press Repair" as the next step — wrong wording when repair was
					// the very thing that just ran and still couldn't lock the drive; use the repair-aware variant then.
					ScanAdviceText.Text = repair ? L("DScanOfflineAdviceRepair") : string.Format(L("DScanOfflineAdvice"), driveLetter);
					SetToolStatus(L("DScanOfflineTool"));
					break;
				case 2:
					ScanStatusText.Text = string.Format(L("DScanRepaired"), driveLetter);
					ScanAdviceText.Text = L("DScanRepairedAdvice");
					SetToolStatus(L("DScanOkTool"));
					break;
				default:
					ScanStatusText.Text = string.Format(L("DScanIssues"), driveLetter, result.ExitCode);
					// The English-text signals above can't match chkdsk's LOCALIZED console output on a non-English
					// Windows install, so on a non-system drive a merely busy/locked drive (common, benign) is
					// indistinguishable here from real corruption. Don't assert "read-only scan" when repair was
					// actually attempted (it isn't read-only), and be honest that a busy drive can look like this too —
					// the raw CHKDSK output above (in the user's own language) is the real source of truth.
					ScanAdviceText.Text = repair ? L("DScanIssuesAdviceRepair") : L("DScanIssuesAdvice");
					SetToolStatus(L("DScanIssuesTool"));
					break;
			}
			Log((repair ? "Repair scan finished for " : "Error scan finished for ") + driveLetter + ":");
			MessageBox.Show(verdict == 1 ? string.Format(L("DScanMsgOffline"), driveLetter) : ScanStatusText.Text,
				L("DScanMsgTitle"), MessageBoxButton.OK,
				(verdict == 0 || verdict == 2) ? MessageBoxImage.Information : MessageBoxImage.Exclamation);
		}
		catch (Exception ex)
		{
			ShowError(L("DScanFailed"), ex);
		}
		finally
		{
			ScanProgressBar.IsIndeterminate = false;
			// chkdsk's own output drives the MAIN bar through the live-output parser, so a finished scan left the
			// bottom row reading "Progress: 82.0%" - the top of the banded range - for the rest of the session,
			// next to a scan panel that correctly said 100%. The speed test next door already clears it this way.
			// Safe to clear unconditionally here: the scan is READ-ONLY, so there is no partial write whose extent
			// the bar would be the only record of.
			ResetProgressWidgets();
			SetBusy(busy: false);
		}
	}

	private async Task<string> GetDriveHealthReportAsync(DiskItem disk)
	{
		string script = "$disk = Get-Disk -Number " + disk.Number + " -ErrorAction SilentlyContinue\n" +
			"$parts = @(Get-Partition -DiskNumber $disk.Number -ErrorAction SilentlyContinue)\n" +
			"$vols = @($parts | Where-Object DriveLetter | ForEach-Object { Get-Volume -DriveLetter $_.DriveLetter -ErrorAction SilentlyContinue })\n" +
			"'DriveForge Drive Health Report'\n" +
			"'============================='\n" +
			"''\n" +
			"'Disk'\n" +
			"$disk | Format-List Number,FriendlyName,SerialNumber,BusType,MediaType,HealthStatus,OperationalStatus,PartitionStyle,@{n='SizeGB';e={[math]::Round($_.Size/1GB,2)}} | Out-String\n" +
			"'Partitions'\n" +
			"$parts | Select-Object PartitionNumber,DriveLetter,Type,GptType,IsBoot,IsSystem,Size | Format-Table -AutoSize | Out-String\n" +
			"'Volumes'\n" +
			"$vols | Select-Object DriveLetter,FileSystemLabel,FileSystem,HealthStatus,OperationalStatus,SizeRemaining,Size | Format-Table -AutoSize | Out-String\n" +
			"'Physical disk match'\n" +
			"$physical = Get-PhysicalDisk -ErrorAction SilentlyContinue | Where-Object { $_.DeviceId -eq [string]$disk.Number } | Select-Object -First 1\n" +
			"if (-not $physical) { $physical = Get-PhysicalDisk -ErrorAction SilentlyContinue | Where-Object { $_.FriendlyName -eq $disk.FriendlyName } | Select-Object -First 1 }\n" +
			"if ($physical) { $physical | Format-List FriendlyName,MediaType,BusType,HealthStatus,OperationalStatus,Usage,Size,SpindleSpeed,CanPool | Out-String } else { 'No matching PhysicalDisk entry found.' }\n" +
			// The predictive verdict (FailurePrediction) is computed from THIS text. Without the reliability counters every
			// one of its failure rules silently evaluates against -1 and can never fire, so a worn-out or error-throwing
			// drive came back as a confident green "No failure signs". Emit the same counters the SMART view collects.
			"''\n" +
			"'Reliability counters'\n" +
			"if ($physical) { try { $physical | Get-StorageReliabilityCounter | Format-List * | Out-String } catch { 'Reliability counters are not available for this drive/controller: ' + $_.Exception.Message } } else { 'Reliability counters are not available (no matching PhysicalDisk).' }";
		return await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(script));
	}

	private async Task<string> GetSmartDetailsAsync(DiskItem disk)
	{
		string script = "$disk = Get-Disk -Number " + disk.Number + " -ErrorAction SilentlyContinue\n" +
			"$physical = Get-PhysicalDisk -ErrorAction SilentlyContinue | Where-Object { $_.DeviceId -eq [string]$disk.Number } | Select-Object -First 1\n" +
			"if (-not $physical) { $physical = Get-PhysicalDisk -ErrorAction SilentlyContinue | Where-Object { $_.FriendlyName -eq $disk.FriendlyName } | Select-Object -First 1 }\n" +
			"'DriveForge SMART / Reliability Report'\n" +
			"'====================================='\n" +
			"''\n" +
			"'Selected disk: Disk ' + $disk.Number + ' - ' + $disk.FriendlyName\n" +
			"''\n" +
			"if ($physical) {\n" +
			"  'PhysicalDisk'\n" +
			"  $physical | Format-List FriendlyName,SerialNumber,MediaType,BusType,HealthStatus,OperationalStatus,Usage,Size,SpindleSpeed | Out-String\n" +
			"  'Reliability counters'\n" +
			"  try { $physical | Get-StorageReliabilityCounter | Format-List * | Out-String } catch { 'Reliability counters are not available for this drive/controller: ' + $_.Exception.Message }\n" +
			"} else {\n" +
			"  'No matching PhysicalDisk entry found. Some USB adapters do not expose SMART data to Windows.'\n" +
			"}\n" +
			"''\n" +
			"'Note: For deeper SMART tests, a dedicated third-party SMART tool can be used.'";
		return await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(script));
	}

	private void SelectHealthTool_Click(object sender, RoutedEventArgs e)
	{
		SelectDriveTool(ToolHealth, 0);
	}

	private void SelectSpeedTool_Click(object sender, RoutedEventArgs e)
	{
		SelectDriveTool(ToolSpeed, 1);
	}

	private void SelectScanTool_Click(object sender, RoutedEventArgs e)
	{
		SelectDriveTool(ToolScan, 2);
	}

	// These three were removed as dead code earlier today, and the dead part was the BUTTON, not the
	// tool: ToolStartButton_Click has always dispatched to SMART, Repair and the diagnostic kit, and
	// DScanOfflineAdvice tells the user in so many words to "press Repair". git shows MainWindow.xaml
	// never referenced these handlers in the repo's history, so the three features shipped with no way
	// in at all.
	private void SelectSmartTool_Click(object sender, RoutedEventArgs e)
	{
		SelectDriveTool(ToolSmart, 3);
	}

	private void SelectRepairTool_Click(object sender, RoutedEventArgs e)
	{
		SelectDriveTool(ToolRepair, 2);
	}

	private void SelectKitTool_Click(object sender, RoutedEventArgs e)
	{
		SelectDriveTool(ToolKit, 3);
	}

	private async void SpeedTest_Click(object sender, RoutedEventArgs e)
	{
		// "Check drive" is bound straight to this handler, bypassing ToolStartButton_Click's guard — and the analyzer
		// flows raise busy without greying the button out. The guard belongs HERE and not in RunSpeedTestAsync, which
		// is also called with auto:true from the pre-flight INSIDE an operation, where busy is legitimately true.
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		SelectDriveTool(ToolSpeed, 1, again: true);
		await RunSpeedTestAsync(auto: false);
	}

	private async void HealthCheck_Click(object sender, RoutedEventArgs e)
	{
		SelectDriveTool(ToolHealth, 0, again: true);
		if (!(DiskBox.SelectedItem is DiskItem disk))
		{
			return;
		}
		try
		{
			SetBusy(busy: true, L("BzReadHealth"));
			// The health read is the one tool that never touches the progress row, so the row kept showing whatever
			// the LAST operation left there - measured reading "Progress: 100.0% (5.7 / 5.7 GiB) | Elapsed: 00:00:20"
			// from an image write, underneath a health report that had copied nothing at all.
			ResetProgressWidgets();
			SetToolStatus(L("StHealthReadingDisk") + disk.Number + "...");
			string report = await GetDriveHealthReportAsync(disk);
			// The disk pickers stay interactive during this ~1-3s PowerShell round trip. If the user switched to a
			// DIFFERENT disk while it was in flight, painting THIS disk's data over the now-selected one would show
			// the wrong drive's health/SMART under the wrong name, with no visual sign of the mismatch. Discard —
			// UpdateHealthVisuals is not called, so nothing overwrites what's currently shown.
			if (!(DiskBox.SelectedItem is DiskItem curDisk) || !string.Equals(DiskIdentityKey(curDisk), DiskIdentityKey(disk), StringComparison.OrdinalIgnoreCase))
			{
				Log($"Health report for Disk {disk.Number} arrived after the selection changed — discarded.");
				SetToolStatus(L("StHealthDone"));
				return;
			}
			SetToolOutput(report);
			UpdateHealthVisuals(disk, report);
			Log($"Health Disk {disk.Number}: {disk.RawHealth}; status: {disk.OperationalStatus}; bus: {disk.BusType}; media: {disk.MediaType}");
			await RefreshDisksAsync();
			SetToolStatus(L("StHealthDone"));
		}
		catch (Exception ex)
		{
			SetToolStatus(L("StHealthFailed"));
			ShowError(L("ErrHealth"), ex);
		}
		finally
		{
			SetBusy(busy: false);
		}
	}

	private async void ScanErrors_Click(object sender, RoutedEventArgs e)
	{
		SelectDriveTool(ToolScan, 2, again: true);
		await RunChkdskForSelectedDriveAsync(repair: false);
	}

	private async void RepairSectors_Click(object sender, RoutedEventArgs e)
	{
		SelectDriveTool(ToolRepair, 2, again: true);
		await RunChkdskForSelectedDriveAsync(repair: true);
	}

	private async void SmartDetails_Click(object sender, RoutedEventArgs e)
	{
		SelectDriveTool(ToolSmart, 3, again: true);
		if (!(DiskBox.SelectedItem is DiskItem disk))
		{
			return;
		}
		try
		{
			SetBusy(busy: true, L("BzReadSmart"));
			SetToolStatus(L("StSmartReadingDisk") + disk.Number + "...");
			string report = await GetSmartDetailsAsync(disk);
			// Same stale-selection race as HealthCheck_Click: the disk pickers stay interactive during this PowerShell
			// round trip, so re-verify the selection is still THIS disk before painting its data over whatever the
			// user switched to in the meantime.
			if (!(DiskBox.SelectedItem is DiskItem curDisk) || !string.Equals(DiskIdentityKey(curDisk), DiskIdentityKey(disk), StringComparison.OrdinalIgnoreCase))
			{
				Log($"SMART report for Disk {disk.Number} arrived after the selection changed — discarded.");
				SetToolStatus(L("StSmartDone"));
				return;
			}
			SetToolOutput(report);
			UpdateSmartVisuals(disk, report);
			SetToolStatus(L("StSmartDone"));
		}
		catch (Exception ex)
		{
			SetToolStatus(L("StSmartFailed"));
			ShowError(L("ErrSmart"), ex);
		}
		finally
		{
			SetBusy(busy: false);
		}
	}

	private void CreateDiagnosticKit_Click(object sender, RoutedEventArgs e)
	{
		SelectDriveTool(ToolKit, 3, again: true);
		try
		{
			SetToolStatus(L("StKitCreating"));
			string path = CreateDriveDiagnosticKit();
			SetToolOutput(string.Format(L("KitOutputBody"), path));
			Log("Drive diagnostic kit created: " + path);
			MessageBox.Show(string.Format(L("MbKitCreated"), path), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Information);
		}
		catch (Exception ex)
		{
			SetToolStatus(L("StKitFailed"));
			ShowError(L("ErrKit"), ex);
		}
	}

	private void SelectDriveToolTab(int tabIndex)
	{
		if (DriveToolsTabs != null && tabIndex >= 0 && tabIndex < DriveToolsTabs.Items.Count)
		{
			DriveToolsTabs.SelectedIndex = tabIndex;
		}
	}

	/// <summary>The key the tool's own button is labelled from. The status line uses the same one, so the
	/// two cannot drift apart.</summary>
	private static string ToolLabelKey(int tool) => tool switch
	{
		ToolSpeed => "TbSpeed",
		ToolSmart => "TbSmart",
		ToolScan => "TbScan",
		ToolRepair => "TbRepair",
		ToolKit => "TbKit",
		_ => "TbHealth",
	};

	/// <summary>
	/// Selects a diagnostic tool: remembers it for the Start button, opens the tab its output lands on,
	/// names it in the status line and rings its button.
	///
	/// The status line used to be a sentence passed in by each caller, and all nine of them were English
	/// literals - so with the app in Romanian, pressing Scan said "Scan selected. Press Start to run a
	/// safe file-system scan." in English. Found by driving the live app in Romanian;
	/// NoStatusLineIsWrittenInEnglishFromCode could not see it, because it matches a literal assigned to
	/// a widget and this one travelled through a method first.
	/// </summary>
	private void SelectDriveTool(int tool, int tabIndex, bool again = false)
	{
		selectedDriveTool = tool;
		SelectDriveToolTab(tabIndex);
		SetToolStatus(string.Format(L(again ? "DToolSelectedAgain" : "DToolSelected"),
			L(ToolLabelKey(tool))));
		HighlightToolButton(tool);
	}

	// Show which diagnostic tool is currently selected with a white ring on its button.
	private void HighlightToolButton(int tool)
	{
		var blue = FindResource("BlueBrush") as System.Windows.Media.Brush;
		var map = new (System.Windows.Controls.Button? btn, int t)[]
		{
			(HealthToolButton, ToolHealth), (SpeedToolButton, ToolSpeed), (ScanToolButton, ToolScan),
			(SmartToolButton, ToolSmart), (RepairToolButton, ToolRepair), (KitToolButton, ToolKit)
		};
		foreach (var (btn, t) in map)
		{
			if (btn == null) continue;
			bool active = t == tool;
			btn.BorderBrush = active ? System.Windows.Media.Brushes.White : blue;
			btn.BorderThickness = new Thickness(active ? 2.0 : 1.0);
		}
	}

	private void ToolStartButton_Click(object sender, RoutedEventArgs e)
	{
		// The three disk-analyzer flows raise `isBusy` with a raw write, which — unlike SetBusy — never greys this
		// button out. So without this guard a chkdsk /r /x could be launched during a Space-Analyzer scan, and when
		// the scan finished its SetBusy(false) would null `activeProcess` (leaving the running chkdsk unkillable by
		// Stop), re-enable Start on a disk being repaired, and release the keep-awake block mid-repair. Same guard
		// StartButton_Click has opened with for exactly this reason.
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		switch (selectedDriveTool)
		{
			case ToolSpeed:
				SpeedTest_Click(sender, e);
				break;
			case ToolSmart:
				SmartDetails_Click(sender, e);
				break;
			case ToolScan:
				ScanErrors_Click(sender, e);
				break;
			case ToolRepair:
				RepairSectors_Click(sender, e);
				break;
			case ToolKit:
				CreateDiagnosticKit_Click(sender, e);
				break;
			default:
				HealthCheck_Click(sender, e);
				break;
		}
	}

	private void ToolPauseButton_Click(object sender, RoutedEventArgs e)
	{
		PauseButton_Click(sender, e);
	}

	private void ToolStopButton_Click(object sender, RoutedEventArgs e)
	{
		StopButton_Click(sender, e);
	}

	private async Task RunSpeedTestAsync(bool auto)
	{
		object selectedItem = DiskBox.SelectedItem;
		DiskItem disk = selectedItem as DiskItem;
		// Speed test is safe on the running-system disk (it writes a small temp benchmark file to free space and
		// deletes it), so it is allowed there — only whole-disk-destructive operations block IsSystem.
		if ((object)disk == null)
		{
			return;
		}
		// This "diagnostic" WRITES ~80 MB into the drive's free space to measure real write speed. Its neighbours in the
		// same panel are labelled read-only, so that is not what a user expects — and on a drive someone is about to run
		// Recover on, those writes land in exactly the free clusters still holding their deleted files. Disclose it and
		// ask. (The automatic pre-flight run is exempt: there the drive is the target of an operation that erases it.)
		if (!auto && MessageBox.Show(L("MbSpeedWritesWarn"), "DriveForge",
				MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
			return;
		try
		{
			stopRequested = false; isPaused = false;
			SetBusy(busy: true, auto ? L("DSpdBusyAuto") : L("DSpdBusyManual"));
			SetToolStatus(auto ? L("DSpdRunAuto") : L("DSpdRunManual"));
			StartLiveTest(L("LiveSpeedTest"));
			ProgressBar.Value = 0.0; progressTotalGiB = 0.0; progressDoneGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
			operationStopwatch.Restart(); operationTimer.Start();
			SpeedResult speedResult = await Task.Run(() => MeasureDiskSpeed(disk, p => Dispatcher.Invoke(() =>
			{
				liveTestTimer?.Stop(); // real progress takes over from the animated placeholder
				ProgressBar.Value = p; // mirror onto the global bar so the bottom Elapsed/ETA line works
				if (LiveTestBar != null) { LiveTestBar.Value = p; LiveTestPercentText.Text = string.Format(L("LivePercent"), p); }
			})));
			StopLiveTest(success: true);
			speedResults[disk.Number] = speedResult;
			speedResultIdentity[disk.Number] = DiskIdentityKey(disk);   // so a swapped drive reusing this number can't inherit it
			UpdateDiskSummary();
			UpdateSpeedVisuals(speedResult);
			SetToolOutput(string.Format(L("DSpdReport"), disk.Number, disk.FriendlyName, speedResult.SequentialWriteMb.ToString("F1"), speedResult.Random4KWriteMb.ToString("F1"), speedResult.Message, BuildSpeedRecommendation(speedResult)));
			SetToolStatus(L("DSpdDone"));
			Log($"Speed test Disk {disk.Number}: sequential {speedResult.SequentialWriteMb:F1} MB/s, random 4K {speedResult.Random4KWriteMb:F1} MB/s. {speedResult.Message}");
		}
		catch (Exception ex)
		{
			StopLiveTest(success: false);
			SetToolStatus(L("DSpdFail"));
			Log("Speed test skipped: " + ex.Message);
		}
		finally
		{
			operationTimer.Stop(); operationStopwatch.Stop();
			ResetProgressWidgets();   // bar AND label AND stats line — zeroing only the bar left "100%" beside an empty one
			SetBusy(busy: false);
		}
	}

	private async void CreateKitButton_Click(object sender, RoutedEventArgs e)
	{
		// See ToolStartButton_Click: the analyzer flows raise busy without greying this button out, so it needs the
		// same explicit guard or it can start a second operation on top of a running one.
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		try
		{
			SetBusy(busy: true, L("BzCloneHelper"));
			string text = CreateWinPeCloneKit();
			Log("Current computer clone helper files created: " + text);
			MessageBox.Show(string.Format(L("MbCloneHelperCreated"), text), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Asterisk);
		}
		catch (Exception ex)
		{
			ShowError(L("ErrCloneHelper"), ex);
		}
		finally
		{
			SetBusy(busy: false);
		}
	}

}
