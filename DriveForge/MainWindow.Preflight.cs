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
	// Polls a partition's used space (TotalSize - free) and publishes it as copy progress while an external
	// tool (wimlib) writes to it. The dispatcher timer turns this into a live bar, speed and ETA.
	private async Task PollPartitionUsedSpaceAsync(string root, CancellationToken token, bool rawEngine = false)
	{
		long lastUsed = 0;
		DateTime lastAdvanceUtc = DateTime.UtcNow;
		DateTime lastWarnUtc = DateTime.MinValue;
		double lastEngineCpuSec = -1.0; DateTime lastEngineCpuUtc = DateTime.MinValue; // rolling wimlib CPU sample, to tell "engine busy" from "drive slow" on a stall
		const long AdvanceThreshold = 200L * 1024 * 1024; // 200 MB counts as real progress
		while (!token.IsCancellationRequested)
		{
			try
			{
				var di = new DriveInfo(root);
				long used = Math.Max(0L, di.TotalSize - di.TotalFreeSpace);
				if (!_realByteProgress) Volatile.Write(ref _progressDoneBytes, used);

				// Stall/low-speed watchdog: if the target stops growing for a while, the write has
				// effectively stalled — tell the user the likely cause instead of leaving them guessing.
				DateTime now = DateTime.UtcNow;
				// Rolling sample of the imaging engine's CPU so a stall can be attributed correctly: high CPU with no
				// disk writes = the engine is grinding through metadata/dedup (keep waiting), not a slow/full drive.
				// Only sample the engine's CPU once the target has been flat for a while (approaching the stall
				// threshold). Enumerating every process each tick on the UI thread would needlessly jank a long clone.
				double engineCores = 0.0;
				if ((now - lastAdvanceUtc).TotalSeconds > 120)
				{
					try
					{
						double engineSec = 0.0;
						foreach (Process ep in Process.GetProcesses())
						{
							try { if (ep.ProcessName.StartsWith("wimlib", StringComparison.OrdinalIgnoreCase) || ep.ProcessName.StartsWith("dism", StringComparison.OrdinalIgnoreCase)) engineSec += ep.TotalProcessorTime.TotalSeconds; }
							catch { }
							finally { ep.Dispose(); }
						}
						// The raw engine runs IN-PROCESS (no wimlib/dism), so attribute THIS process's CPU — otherwise its
						// metadata phases (dir tree, hardlink dedup) look like a stalled/slow drive and falsely warn the user.
						if (rawEngine) { try { using var self = Process.GetCurrentProcess(); engineSec += self.TotalProcessorTime.TotalSeconds; } catch { } }
						if (lastEngineCpuSec >= 0.0)
						{
							double dt = (now - lastEngineCpuUtc).TotalSeconds;
							if (dt > 0.2) engineCores = Math.Max(0.0, (engineSec - lastEngineCpuSec) / dt);
						}
						lastEngineCpuSec = engineSec; lastEngineCpuUtc = now;
					}
					catch { }
				}
				if (used > lastUsed + AdvanceThreshold)
				{
					lastUsed = used;
					lastAdvanceUtc = now;
					lastEngineCpuSec = -1.0; // reset the CPU baseline so the next stall window samples fresh
				}
				// Not while PAUSED. Registering the pipe clone's apply process made Pause genuinely suspend it, so
				// written bytes legitimately stop advancing — and this watchdog would then accuse a perfectly
				// healthy drive of stalling, for as long as the user left it paused.
				else if (used > 0
					&& !isPaused
					&& (now - lastAdvanceUtc).TotalSeconds > 150
					&& (now - lastProcessOutputUtc).TotalSeconds > 60 // AND the engine has gone silent — a real stall, not a legit long scan that's still emitting progress lines
					&& (now - lastWarnUtc).TotalSeconds > 180)
				{
					lastWarnUtc = now;
					double mbPerSec = used / 1024.0 / 1024.0 / Math.Max(1.0, operationStopwatch.Elapsed.TotalSeconds);
					int stalledMin = (int)Math.Max(1, (now - lastAdvanceUtc).TotalMinutes);
					string onScreen;
					if (engineCores > 0.5)
					{
						// The engine is pegging CPU with no disk writes: grinding through metadata / dedup on a large or
						// file-heavy image. This is slow, not dead — advise patience instead of blaming the drive.
						Log($"NOTE: the imaging engine is busy on CPU (~{engineCores * 100.0:F0}%) with no disk writes — building metadata / deduplicating a large or file-heavy image.");
						Log("This can take many minutes on installs with huge numbers of small files (dev caches, node_modules, .git). It is slow, not stalled.");
						onScreen = $"⚙ Engine busy (~{engineCores * 100.0:F0}% CPU), not writing yet — normal for very large / file-heavy images. Keep waiting; press Stop only if it never advances.";
					}
					else
					{
						Log($"WARNING: write has stalled (~{mbPerSec:F1} MB/s overall) — less than 200 MB written in the last {stalledMin} min.");
						Log("Likely causes: the target drive is too slow or nearly full (USB 2.0 port/hub, a slow/overheating QLC portable SSD, or a drive that is almost out of space), OR an unreadable file / bad sector on the source is stalling the read.");
						Log("Tips: use a USB 3.x port directly (no hub); use a larger/faster or emptier target; add a Defender exclusion for the target; or run 'chkdsk C: /scan' on the source.");
						onScreen = $"⚠ Stalled: no new data for {stalledMin} min (~{mbPerSec:F0} MB/s). The target may be too slow/full, or the source is hard to read — see the log. Keep waiting or press Stop.";
					}
					// Surface it ON SCREEN too — otherwise the frozen 'Scanning…/indexed' line looks like a dead app.
					_ = Dispatcher.BeginInvoke((Action)(() => { if (isBusy) StatusText.Text = onScreen; }));
				}
			}
			catch { }
			try { await Task.Delay(1500, token); }
			catch (TaskCanceledException) { break; }
		}
	}

	private static string BuildCaptureConfig()
	{
		return string.Join(Environment.NewLine, new[]
		{
			"[ExclusionList]",
			"\\$Recycle.Bin",
			"\\System Volume Information",
			"\\$Windows.~BT",       // Windows upgrade staging — can be several GB
			"\\$Windows.~BT\\*",
			"\\$Windows.~WS",       // Windows Setup workspace
			"\\$Windows.~WS\\*",
			"\\pagefile.sys",
			"\\hiberfil.sys",
			"\\swapfile.sys",
			"\\MEMORY.DMP",
			"\\Windows\\Temp\\*",
			"\\Windows\\Logs\\*",
			"\\Windows\\Panther\\*",
			"\\Windows\\Minidump\\*",
			"\\Windows\\LiveKernelReports\\*",
			"\\Windows\\System32\\LogFiles\\*",
			"\\Windows\\System32\\winevt\\Logs\\*",        // event logs — 200-500 MB, machine-specific, auto-rebuilt by Event Log service
			"\\Windows\\System32\\SRU\\*",                 // SRUDB.dat System Resource Usage DB — 100+ MB, machine-specific, auto-rebuilt
			"\\Windows\\SoftwareDistribution\\Download\\*",
			"\\Windows\\SoftwareDistribution\\DataStore\\*",  // DataStore.edb (~100-200 MB) + Logs — machine-specific WU state, auto-rebuilt
			"\\Windows\\Prefetch\\*",
			"\\ProgramData\\Microsoft\\Windows\\WER\\*",
			"\\ProgramData\\Microsoft\\Windows\\DeliveryOptimization\\Cache\\*",
			"\\ProgramData\\Microsoft\\Search\\Data\\*",    // Windows Search index — 1-4 GB, machine-specific, auto-rebuilt by WSearch service
			"\\ProgramData\\Package Cache\\*",
			// --- Developer / build CACHES under the user profile: regenerable, machine-specific, large file counts.
			//     Anchored to cache locations only — deliberately NOT bare names like "node_modules"/".vs", which
			//     would also strip the copies bundled inside installed apps (VS Code, Slack, …) under Program Files
			//     and break them on the clone. ---
			"\\Users\\*\\.nuget\\packages\\*",           // NuGet package cache — restore with 'dotnet restore'
			"\\Users\\*\\AppData\\Local\\npm-cache\\*",
			"\\Users\\*\\AppData\\Roaming\\npm-cache\\*",
			"\\Users\\*\\AppData\\Local\\pip\\Cache\\*",
			"\\Users\\*\\.cargo\\registry\\*",           // Rust crate cache
			"\\Users\\*\\.cargo\\git\\*",
			// --- Third-party antivirus DATA / quarantine: self-protected (they lock the scan and stall the capture),
			//     machine-specific, and auto-rebuilt. NOT their \Program Files\ binaries, which the clone still needs. ---
			"\\ProgramData\\Bitdefender\\*",
			"\\ProgramData\\Kaspersky Lab\\*",
			"\\ProgramData\\Norton\\*",
			"\\ProgramData\\NortonLifeLock\\*",
			"\\ProgramData\\ESET\\*",
			"\\ProgramData\\AVAST Software\\*",
			"\\ProgramData\\AVG\\*",
			"\\ProgramData\\McAfee\\*",
			"\\ProgramData\\Malwarebytes\\*",
			"\\ProgramData\\NVIDIA Corporation\\Downloader\\*",
			"\\AMD\\*",
			"\\Program Files\\dotnet\\packs\\Microsoft.NET.Runtime.MonoAOTCompiler.Task",
			"\\Program Files\\dotnet\\packs\\Microsoft.NET.Runtime.MonoAOTCompiler.Task\\*",
			"\\Users\\*\\AppData\\Local\\Temp\\*",
			"\\Users\\*\\AppData\\Local\\Microsoft\\Windows\\INetCache\\*",
			"\\Users\\*\\AppData\\Local\\Microsoft\\Windows\\WebCache\\*",
			"\\Users\\*\\AppData\\Local\\Microsoft\\Windows\\Explorer\\thumbcache_*.db",
			"\\Users\\*\\AppData\\Local\\Microsoft\\Edge\\User Data\\Default\\Cache\\*",
			"\\Users\\*\\AppData\\Local\\Microsoft\\Edge\\User Data\\Default\\Code Cache\\*",
			"\\Users\\*\\AppData\\Local\\Microsoft\\Edge\\User Data\\Default\\GPUCache\\*",
			"\\Users\\*\\AppData\\Local\\Google\\Chrome\\User Data\\Default\\Cache\\*",
			"\\Users\\*\\AppData\\Local\\Google\\Chrome\\User Data\\Default\\Code Cache\\*",
			"\\Users\\*\\AppData\\Local\\Google\\Chrome\\User Data\\Default\\GPUCache\\*",
			"\\Users\\*\\AppData\\Local\\BraveSoftware\\Brave-Browser\\User Data\\Default\\Cache\\*",
			"\\Users\\*\\AppData\\Local\\BraveSoftware\\Brave-Browser\\User Data\\Default\\Code Cache\\*",
			"\\Users\\*\\AppData\\Local\\Mozilla\\Firefox\\Profiles\\*\\cache2\\*",
			"\\Users\\*\\AppData\\Local\\Packages\\*\\AC\\Temp\\*"
		}) + Environment.NewLine;
	}

	// What a copy will really write: the space in use without the paging and hibernation files, which are never copied.
	private double CopyTotalGiB()
	{
		long bytes = GetCurrentWindowsUsedBytes();
		string root = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
		foreach (string name in new[] { "pagefile.sys", "hiberfil.sys", "swapfile.sys" })
		{
			try { var file = new FileInfo(root + name); if (file.Exists) bytes -= file.Length; }
			catch { /* left in the total: the estimate is then a little high */ }
		}
		return Math.Max(1.0, bytes / 1073741824.0);
	}

	private long GetCurrentWindowsUsedBytes()
	{
		// The folder Windows runs from, not an environment variable that any launcher can set to anything.
		DriveInfo driveInfo = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\");
		return Math.Max(0L, driveInfo.TotalSize - driveInfo.AvailableFreeSpace);
	}

	// Finds the OTHER data partitions on the same physical disk as Windows (e.g. a D: data partition):
	// NTFS, has a drive letter, not the system drive. These can optionally be cloned alongside Windows.
	private async Task<List<SourceDataPartition>> GetSourceDataPartitionsAsync()
	{
		var result = new List<SourceDataPartition>();
		// One letter from the real Windows folder: it is pasted into a PowerShell script below.
		string sys = char.ToUpperInvariant((Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\")[0]).ToString();
		if (sys[0] < 'A' || sys[0] > 'Z') return result;
		string script =
			"$sys='" + sys + "'; " +
			"$d=(Get-Partition -DriveLetter $sys -ErrorAction SilentlyContinue).DiskNumber; " +
			"Get-Partition -DiskNumber $d -ErrorAction SilentlyContinue | Where-Object { $_.DriveLetter -and ([string]$_.DriveLetter) -ne $sys } | ForEach-Object { " +
			"$v=Get-Volume -DriveLetter $_.DriveLetter -ErrorAction SilentlyContinue; " +
			"if ($v -and $v.FileSystem -eq 'NTFS') { [pscustomobject]@{ Letter=[string]$_.DriveLetter; Label=$v.FileSystemLabel; Used=($v.Size-$v.SizeRemaining); Size=$v.Size } } } | ConvertTo-Json -Compress";
		string json;
		try { json = (await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(script))).Trim(); }
		catch { return result; }
		if (string.IsNullOrWhiteSpace(json)) return result;
		try
		{
			using JsonDocument doc = JsonDocument.Parse(json.StartsWith("[") ? json : "[" + json + "]");
			foreach (JsonElement el in doc.RootElement.EnumerateArray())
			{
				string letterStr = el.TryGetProperty("Letter", out var l) ? l.GetString() ?? "" : "";
				if (letterStr.Length == 0) continue;
				char letter = char.ToUpperInvariant(letterStr[0]);
				string label = el.TryGetProperty("Label", out var lb) && lb.ValueKind == JsonValueKind.String ? lb.GetString() ?? "" : "";
				long used = el.TryGetProperty("Used", out var u) && u.TryGetInt64(out long uv) ? uv : 0;
				long size = el.TryGetProperty("Size", out var s) && s.TryGetInt64(out long sv) ? sv : 0;
				result.Add(new SourceDataPartition(letter, label, used, size));
			}
		}
		catch { }
		return result;
	}

	/// <summary>
	/// Runs the checks the Start button requires. Returns false when the drive is refused, having already
	/// told the user why.
	///
	/// It used to THROW the health refusal, and StartButton_Click's try has only a finally - so nothing
	/// caught it and App's DispatcherUnhandledException handler took over: refusing to write to an
	/// unhealthy drive answered with the crash dialog ("DriveForge hit an unexpected error"), a path to
	/// crash.log and an invitation to open an issue, all in English. A refusal now reads like the four
	/// refusals above it in StartButton_Click: a plain translated message, and no operation.
	/// </summary>
	private async Task<bool> RunRequiredPreflightAsync(DiskItem disk)
	{
		Log("Preflight: checking disk type, health, space, and speed.");
		UpdateDiskSummary();
		if (!speedResults.Contains(disk.Number))
		{
			await RunSpeedTestAsync(auto: true, forDisk: disk);
		}
		if (!string.Equals(disk.HealthStatus, "Healthy", StringComparison.OrdinalIgnoreCase) && !string.Equals(disk.HealthStatus, "Unknown", StringComparison.OrdinalIgnoreCase))
		{
			MessageBox.Show(string.Format(L("PfHealthNotOk"), disk.RawHealth), "DriveForge",
				MessageBoxButton.OK, MessageBoxImage.Warning);
			return false;
		}
		return true;
	}

	// Health gate before the destructive diskpart 'clean': reads SMART/reliability counters and, if the
	// target shows signs of wear or failure, asks the user to confirm before erasing it. A clone can
	// "succeed" on paper yet be unbootable on a dying USB stick — a well-known Windows-To-Go failure mode.
	// Returns true to proceed, false to abort. Never blocks when SMART is simply unavailable (many USB
	// bridges do not expose it).
	private async Task<bool> ConfirmTargetHealthAsync(DiskItem disk)
	{
		string report;
		try
		{
			report = await GetSmartDetailsAsync(disk);
		}
		catch
		{
			// Cannot read SMART — do not block, but STILL re-verify the target's identity right before the wipe.
			return await VerifyTargetDiskUnchangedAsync(disk);
		}

		var warnings = new List<string>();
		string health = ExtractReportValue(report, "HealthStatus");
		// Test the BAD values FIRST. "Unhealthy" CONTAINS "Healthy", so the old `!health.Contains("Healthy")` test was
		// false for it and this gate — the last thing standing in front of a destructive wipe — was structurally blind to
		// the one status that means the storage stack has already declared the media failed. MSFT_PhysicalDisk.HealthStatus
		// is Healthy / Warning / Unhealthy, so only "Warning" was ever caught. IsHealthy() already orders it this way.
		if (!string.IsNullOrWhiteSpace(health)
			&& (health.Contains("Unhealthy", StringComparison.OrdinalIgnoreCase)
				|| health.Contains("Degraded", StringComparison.OrdinalIgnoreCase)
				|| health.Contains("Warning", StringComparison.OrdinalIgnoreCase)
				|| health.Contains("Fail", StringComparison.OrdinalIgnoreCase)
				|| (!health.Contains("Healthy", StringComparison.OrdinalIgnoreCase)
					&& !health.Contains("Unknown", StringComparison.OrdinalIgnoreCase))))
		{
			warnings.Add(L("SmHealth") + ": " + health);
		}

		string wearText = ExtractReportValue(report, "Wear");
		if (int.TryParse(wearText, out int wear) && wear >= 80)
		{
			warnings.Add(L("SmWear") + $": {wear}%");
		}

		string readErrText = ExtractReportValue(report, "ReadErrorsTotal");
		if (long.TryParse(readErrText, out long readErrors) && readErrors > 0)
		{
			warnings.Add(L("SmReadTotal") + $": {readErrors:N0}");
		}

		string writeErrText = ExtractReportValue(report, "WriteErrorsTotal");
		if (long.TryParse(writeErrText, out long writeErrors) && writeErrors > 0)
		{
			warnings.Add(L("SmWriteTotal") + $": {writeErrors:N0}");
		}

		if (long.TryParse(ExtractReportValue(report, "ReadErrorsUncorrected"), out long ruc) && ruc > 0) warnings.Add(L("SmReadUnc") + $": {ruc:N0}");
			if (long.TryParse(ExtractReportValue(report, "WriteErrorsUncorrected"), out long wuc) && wuc > 0) warnings.Add(L("SmWriteUnc") + $": {wuc:N0}");
			if (warnings.Count == 0)
		{
			Log("Target health gate: SMART/reliability counters look OK.");
			// Re-verify the target's size+serial immediately before the caller's diskpart wipe: this is the LAST gate,
			// and the target could have been renumbered since the primary confirm (ISO mount / disk hot-plug in between).
			return await VerifyTargetDiskUnchangedAsync(disk);
		}

		string details = string.Join("\n- ", warnings);
		Log("Target health gate flagged the drive: " + string.Join("; ", warnings));
		// Proceeding is allowed, but the last look at WHICH disk this is must still happen: every other way out of
		// this method makes it, and a drive that dropped off during the health query is exactly the case it is for.
		if (headlessRun) { Log("Headless run: proceeding despite health warnings."); return await VerifyTargetDiskUnchangedAsync(disk); }
		// "This operation", not "Cloning": this gate is shared by the clone, the Windows-USB build and all
		// three restore paths, so naming one of them was wrong four times out of five.
		MessageBoxResult choice = MessageBox.Show(
			string.Format(L("MbTargetHealthWarn"), details, disk.Number, disk.FriendlyName),
			L("MbTargetHealthTitle"),
			MessageBoxButton.YesNo,
			MessageBoxImage.Warning,
			MessageBoxResult.No); // default to the SAFE button (safety contract) — Enter/Space must NOT erase the drive
		if (choice != MessageBoxResult.Yes) return false;
		// This modal can sit open a while, and a failing USB (the very reason it's shown) can drop off the bus and let
		// Windows hand its disk number to another drive. Re-verify size+serial right before the caller's diskpart wipe.
		return await VerifyTargetDiskUnchangedAsync(disk);
	}

	private bool HasEnoughSpace(DiskItem disk, out string message)
	{
		long required = EstimateRequiredBytes();
		if (required > 0 && disk.Size < required)
		{
			// ErrDriveTooSmall, not a second copy of it in English. This is the FIRST refusal the Create-USB
		// screen can show: it runs in StartButton_Click, before the flow that carries the translated one, so
		// the refusal a person actually meets was the untranslated copy and the key was unreachable for this
		// path. Its tail - "nothing was changed, the drive was not formatted" - is true here too, because
		// this gate runs before anything is touched.
		message = string.Format(L("ErrDriveTooSmall"), FormatBytes(required), FormatBytes(disk.Size));
			return false;
		}
		message = "";   // never read: the caller only shows this when the answer is false
		return true;
	}

	// A VHD/VHDX file IS its provisioned size - a fixed one from the moment it is created, an expandable
	// one from its high-water mark, which does not shrink when the contents do. Every estimate taken from
	// a file length needs to know this, and the two that exist disagreed: EstimateRequiredBytes spelt the
	// fact out in a comment and acted on it, while ConfirmOperationSummary multiplied the same file by 3 as
	// though it were a compressed archive - so the last dialog before the disk is erased announced a 256 GB
	// image holding 60 GB as 768 GB of work. One owner, asked by both.
	private static bool ImageFileSizeIsItsProvisionedSize(string path)
	{
		string ext = Path.GetExtension(path).ToLowerInvariant();
		return ext == ".vhd" || ext == ".vhdx";
	}

	// How much room an image install needs on the target. There were TWO answers to this question
	// inside one run, 24 GiB apart: this gate returned a flat 64 GiB, while the data-partition sizer a
	// few lines into CreateWindowsToGoFromImageAsync used max(40 GiB, image * 3 + 8 GiB) and wrote down
	// why. The one with the reason wins, and both ask here now.
	//
	// What the flat 64 GiB cost: this app's "GB" is GiB, so 64 GB meant 68.7e9 bytes, and a nominal
	// 64 GB stick is 64.0e9 bytes = 59.6 GiB. EVERY 64 GB drive - the commonest size bought for this
	// job - was refused outright, with "Needed: 64.0 GB" under it. Measured on hardware: a 60 GiB
	// target refused for an image that, applied with Compact, occupies 13.57 GB (Windows 11 Pro 26H2).
	// 64 GiB is Microsoft's figure for system storage on a NORMAL install; it is not what a portable
	// Windows needs, and it was never what this image writes.
	//
	// The 40 GiB floor is kept deliberately: an installed Windows needs room to take updates and hold a
	// pagefile, so the floor is about running, not about copying. It still refuses a nominal 32 GB stick
	// (29.8 GiB), which is a judgement the measurement above is now available to revisit.
	// The floor, on its own name because it answers its own question: how much room an installed Windows
	// needs in order to RUN - updates, a pagefile, temp - as opposed to how much the copy needs in order
	// to land. Three places had this as a flat 64 GiB and one of them was found by the rule, not by
	// reading. 64 GiB is 68.7e9 bytes, which no drive sold as 64 GB (64.0e9 = 59.6 GiB) can satisfy.
	private static long MinimumWindowsTargetBytes() => 40L * 1024L * 1024L * 1024L;

	// Room a WIM needs once applied to the 64K-cluster NTFS the restore creates. wimlib's "Total Bytes" counts every hard link
	// as a full file, but they are written once on disk (WinSxS is mostly hard links: 18 GB of a 214 GB image here), and each
	// file wastes on average half a 64K cluster. So: (total - hard links) + files x 32 KiB, plus 5% for the MFT and metadata
	// and 512 MiB for the boot partition. Measured: a 199.2 GiB "Total Bytes" image with 301,940 files needs ~215 GB, which
	// the old flat 1.25x (249.5 GiB) refused on a 238.5 GiB disk. When wimlib did not report the two extra figures, keep 1.25x.
	internal static long WimApplyRequiredBytes(long totalBytes, long hardLinkBytes, long fileCount)
	{
		long boot = 512L * 1024 * 1024;
		if (totalBytes <= 0) return 0;
		if (fileCount <= 0 || hardLinkBytes < 0 || hardLinkBytes >= totalBytes) return (long)(totalBytes * 1.25) + boot;
		long physical = totalBytes - hardLinkBytes + fileCount * 32L * 1024;
		return (long)(physical * 1.05) + boot;
	}

	private static long EstimateImagePayloadBytes(long imageFileBytes)
	{
		return Math.Max(MinimumWindowsTargetBytes(), imageFileBytes * 3 + 8L * 1024L * 1024L * 1024L);
	}

	private long EstimateRequiredBytes()
	{
		long margin = 12L * 1024L * 1024L * 1024L;
		if (ModeBox.SelectedIndex == ModeCloneCurrentWindows || ModeBox.SelectedIndex == ModeCloneInternal)
		{
			// Same floor, same place: the clone's own number (the data it will copy, plus headroom) is the one
			// with a reason, and the floor only has to catch a used-bytes read that failed.
			return Math.Max(MinimumWindowsTargetBytes(), GetCurrentWindowsUsedBytes() + margin);
		}
		if (ModeBox.SelectedIndex == ModeRestoreSavedClone && !string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath))
		{
			// NOT for a VHD/VHDX. A fixed-size image's FILE is its full provisioned size, and an expandable one keeps
			// its high-water mark after the contents shrink - so a 256 GB image holding 60 GB was refused for a
			// 128 GB drive it fits on easily, with "the selected drive is too small". RestoreVhdxToDriveAsync says
			// exactly this in its own comment and defers the check to after the read-only attach, where the real
			// used size is known - and this gate, which runs first, made that deferral unreachable.
			if (ImageFileSizeIsItsProvisionedSize(sourcePath)) return 0L;
			return new FileInfo(sourcePath).Length + margin;
		}
		// The image install. Mounting has not happened yet here, so this is the length of the file the
		// person picked (an .iso) rather than the install.wim inside it - which reaches the same answer for
		// every real image, because of the floor.
		long pickedBytes = 0;
		try
		{
			if (!string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath))
				pickedBytes = new FileInfo(sourcePath).Length;
		}
		catch { }
		return EstimateImagePayloadBytes(pickedBytes);
	}

}
