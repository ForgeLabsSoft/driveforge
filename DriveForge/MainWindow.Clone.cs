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
	// Exports this PC's drivers (network-only, or ALL third-party drivers) and injects them into the freshly-
	// applied Windows on the USB, so they work on first boot (e.g. Wi-Fi during OOBE). Best-effort; never fatal.
	private async Task InjectCurrentPcDriversAsync(char windowsLetter, bool allDrivers)
	{
		string? dest = null;
		try
		{
			SetStage(allDrivers ? L("StgAddDriversAll") : L("StgAddDriversNet"), 84.0);
			dest = Path.Combine(Path.GetTempPath(), $"winforge-drv-{Guid.NewGuid():N}");
			Directory.CreateDirectory(dest);
			// The temp path contains the user profile folder, which can hold an apostrophe (e.g. C:\Users\O'Brien\...); an
			// unescaped ' would terminate the single-quoted PowerShell literals below early — breaking the driver export
			// (drivers silently NOT injected) or allowing injection. Double it for safe embedding in '...' literals.
			string destPs = dest.Replace("'", "''");
			string ps;
			if (allDrivers)
			{
				// Export-WindowsDriver dumps every third-party (OEM) driver, each into its own subfolder.
				ps = "$ErrorActionPreference='SilentlyContinue';" +
					"Export-WindowsDriver -Online -Destination '" + destPs + "' | Out-Null;" +
					"'EXPORTED:' + (@(Get-ChildItem -Path '" + destPs + "' -Recurse -Filter *.inf).Count)";
			}
			else
			{
				ps = "$ErrorActionPreference='SilentlyContinue';" +
					"$d='" + destPs + "';" +
					"$nets=Get-WindowsDriver -Online | Where-Object { $_.ClassName -eq 'Net' };" +
					"$i=0;" +
					"foreach($n in $nets){ $sub=Join-Path $d ('net'+$i); New-Item -ItemType Directory -Force $sub | Out-Null;" +
					" pnputil /export-driver $n.Driver $sub | Out-Null; $i++ };" +
					"'EXPORTED:'+$i";
			}
			string outp = await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(ps));
			var m = Regex.Match(outp, @"EXPORTED:(\d+)");
			int count = m.Success ? int.Parse(m.Groups[1].Value) : 0;
			if (count > 0)
			{
				try
				{
					await RunProcessCaptureAsync("dism.exe", $"/Image:{windowsLetter}:\\ /Add-Driver /Driver:{QuoteArgument(dest)} /Recurse");
					_lastDriversAdded = count;
					Log($"{(allDrivers ? "All" : "Network")} drivers added to the USB Windows ({count} package(s) from this PC).");
				}
				catch (Exception dex)
				{
					// DISM returned non-zero — say so explicitly instead of the generic non-fatal message below.
					_lastDriversAdded = -1;
					Log($"DISM /Add-Driver did not complete cleanly ({dex.Message}); some or all of this PC's drivers may be missing from the USB.");
				}
			}
			else
			{
				_lastDriversAdded = 0;
				Log("No matching drivers found on this PC to add — skipped.");
			}
		}
		catch (Exception ex)
		{
			if (_lastDriversAdded < 0) _lastDriversAdded = -1;
			Log("Could not add this PC's drivers (non-fatal): " + ex.Message);
		}
		finally
		{
			if (!string.IsNullOrEmpty(dest)) TryDeleteDirectory(dest);
		}
	}

	private async Task CreateWindowsToGoFromImageAsync(string path, DiskItem disk)
	{
		_lastDriversAdded = -2; _lastDebloatApplied = false; _promisesWithheld.Clear(); // reset per-run so the completion summary is accurate
		// Snapshot every option this run depends on, before anything is written. SetBusy disables four
		// buttons and nothing else - the Options panel stays live for the whole run, and this one runs for
		// tens of minutes. Measured against the source order: CompactImageCheck was read AFTER diskpart had
		// already partitioned the disk, and both driver boxes and both BitLocker boxes AFTER dism had
		// finished applying the image. So a box ticked while watching the progress bar changed what the run
		// did, long after the confirmation had said otherwise - drivers injected that were never promised,
		// or encryption dropped that was. Same shape, and same reason, as the clone's block.
		bool optDataPartition = DataPartitionCheck?.IsChecked == true;
		bool optCompactImage = CompactImageCheck?.IsChecked == true;
		bool optAllDrivers = AddAllDriversCheck?.IsChecked == true;
		bool optNetworkDrivers = AddNetworkDriversCheck?.IsChecked == true;
		bool optBitLocker = BitLockerCheck?.IsChecked == true;
		bool optBitLockerResume = BitLockerResumeCheck?.IsChecked == true;
		string? mountedIso = null;
		string? diskpartPath = null;
		try
		{
			// The source image must NOT live on the disk we're about to wipe: diskpart 'clean' force-dismounts and
			// erases the whole target, destroying the source image (and invalidating an ISO mount). This is the same
			// guard the WIM-restore and FFU paths already have; the Windows-To-Go path was missing it.
			if (PhysicalDiskOfPath(path) == disk.Number)
				throw new UserFacingException(L("ErrImageOnTarget"));

			string imageFile = path;
			if (Path.GetExtension(path).Equals(".iso", StringComparison.OrdinalIgnoreCase))
			{
				SetStage(L("StgMountIso"), 4.0);
				mountedIso = path;
				imageFile = FindInstallImage(await MountIsoAsync(path));
			}
			// Choose the boot/Windows drive letters AFTER mounting the ISO: Mount-DiskImage auto-assigns the first free
			// letter, so picking these before the mount could hand back the letter the ISO then takes, breaking the
			// diskpart 'assign letter=' step. Choosing them post-mount guarantees GetFreeDriveLetter skips the ISO letter.
			char bootLetter = GetFreeDriveLetter();
			char windowsLetter = GetFreeDriveLetter(bootLetter);
			int index = ((!(EditionBox.SelectedItem is EditionItem editionItem)) ? 1 : editionItem.Index);

			// Capacity gate before the destructive format.
			long requiredBytes = EstimateRequiredBytes();
			if (requiredBytes > 0 && disk.Size < requiredBytes)
			{
				throw new UserFacingException(string.Format(L("ErrDriveTooSmall"),
					FormatBytes(requiredBytes), FormatBytes(disk.Size)));
			}

			// Target health gate before the destructive format (same as the faithful clone).
			if (!await ConfirmTargetHealthAsync(disk))
			{
				Log("Windows To Go creation cancelled by user after target health warning.");
				operationAbortedBeforeWrite = true;
				SetStage(L("StgCancelHealth"), 0.0);
				return;
			}

			// A Windows-To-Go layout uses MBR (for BIOS+UEFI boot compatibility), which addresses at most ~2 TB; warn
			// when the target is larger so the user understands the space beyond ~2 TB is left unpartitioned.
			if (disk.Size > 2199023255040L)
				Log("Note: the target is larger than ~2 TB; a Windows-To-Go MBR layout can use only the first ~2 TB — the remainder is left unallocated.");

			// Optional data partition: cap Windows and give the rest to an NTFS "Data" partition.
			int windowsSizeMb = 0;
			char dataLetter = '\0';
			if (optDataPartition)
			{
				// Size Windows from the actual image (~3× the compressed WIM/ESD) + 8 GiB headroom, not the flat 64 GB
				// estimate — so the requested data partition survives on modest drives. Keep a 40 GiB floor.
				// The same question as the capacity gate, so the same answer: this is where the estimate was
				// first written down with its reason, and it now lives in EstimateImagePayloadBytes. imageFile
				// is the mounted install.wim, so this one has the better input of the two.
				long imgLen = 0; try { imgLen = new FileInfo(imageFile).Length; } catch { }
				long winBytes = EstimateImagePayloadBytes(imgLen);
				// Size the data partition from the MBR-usable span (~2 TiB max, 2^32 sectors × 512 B), not the full disk:
				// diskpart silently caps the trailing 'create partition primary' at the MBR limit, so basing the reported
				// size on disk.Size would over-promise (log a size that is never created) on a >2 TB target.
				long mbrUsable = Math.Min(disk.Size, 2199023255040L);
				if (DataPartitionFitsInLeftover(mbrUsable, winBytes, 300L * 1024 * 1024 + 200L * 1024 * 1024, out long leftover))
				{
					windowsSizeMb = (int)(winBytes / (1024 * 1024));
					dataLetter = GetFreeDriveLetter(bootLetter, windowsLetter);
					Log($"Data partition enabled: Windows capped at {FormatBytes(winBytes)}, data partition gets ~{FormatBytes(leftover)} ({dataLetter}:).");
				}
			}

			SetStage(L("StgPartitionTarget"), 10.0);
			diskpartPath = Path.Combine(Path.GetTempPath(), $"driveforge-diskpart-{Guid.NewGuid():N}.txt");
			// Empty the disk first, and check it: a clean refused inside the script below would abort
			// everything after it and leave the drive blank. See CleanDiskAsync.
			await CleanDiskAsync(disk.Number);
			await File.WriteAllTextAsync(diskpartPath, BuildWindowsToGoDiskpartScript(disk.Number, bootLetter, windowsLetter, windowsSizeMb, dataLetter), Encoding.ASCII);
			await RunProcessAsync("diskpart.exe", "/s \"" + diskpartPath + "\"");
			SetStage(L("StgApplyDism"), 20.0);
			string compactArg = optCompactImage ? " /Compact" : "";
			await RunProcessAsync("dism.exe", $"/Apply-Image /ImageFile:\"{imageFile}\" /Index:{index} /ApplyDir:{windowsLetter}:\\{compactArg}");

			// Post-apply integrity check: confirm DISM produced a complete, bootable Windows root.
			SetStage(L("StgVerifyApplied"), 84.0);
			bool imageOk = File.Exists($"{windowsLetter}:\\Windows\\System32\\winload.efi")
				&& File.Exists($"{windowsLetter}:\\Windows\\System32\\config\\SYSTEM")
				&& Directory.Exists($"{windowsLetter}:\\Windows\\System32\\drivers");
			if (!imageOk)
			{
				throw new InvalidOperationException("DISM apply did not produce a complete Windows root (winload.efi / SYSTEM hive / drivers missing). The drive was formatted; re-run with a valid image.");
			}
			Log("Applied image verified: Windows boot loader, SYSTEM hive and driver store present.");

			SetStage(L("StgMarkPortable"), 86.0);
			await MarkPortableWindowsAsync(windowsLetter);
			await ConfigurePortablePagefileAsync(windowsLetter);
			await ApplyInstallBypassOptionsAsync(windowsLetter);
			if (optAllDrivers)
			{
				await InjectCurrentPcDriversAsync(windowsLetter, allDrivers: true);
			}
			else if (optNetworkDrivers)
			{
				await InjectCurrentPcDriversAsync(windowsLetter, allDrivers: false);
			}
			bool unattendWritten = WritePortableUnattend($"{windowsLetter}:\\Windows", localAccountName, localAccountPassword);
			Log(unattendWritten ? "First-boot answer file (unattend.xml) written." : "WARNING: could not write the first-boot answer file.");
			SetStage(L("StgCreateBoot"), 92.0);
			await RunBcdbootAsync($"{windowsLetter}:\\Windows", bootLetter);
			// Guarantee the UEFI removable fallback \EFI\Boot\bootx64.efi so the stick UEFI-boots on any PC
			// (bcdboot only writes it for media it detects as removable; many USB SSDs report as fixed).
			EnsureUefiRemovableFallback(bootLetter);
			if (optBitLocker)
			{
				// A BitLocker start-failure must NOT abort an already-complete, bootable Windows To Go as a total failure
				// (which would also skip the volume flush below). Mirror the clone path: keep the drive, flush, and warn.
				try { await EnableBitLockerAsync(windowsLetter, optBitLockerResume); }
				catch (Exception blEx)
				{
					bitLockerFailedThisRun = true;
					Log("WARNING: BitLocker did not encrypt the Windows To Go drive: " + blEx.Message + " (the drive is bootable but NOT encrypted).");
				}
			}
			await FlushVolumesAsync(bootLetter, windowsLetter);
			Log($"Windows To Go created on Disk {disk.Number}. Boot partition: {bootLetter}:, Windows partition: {windowsLetter}:."
				+ (bitLockerEncrypting
					? " BitLocker is STILL ENCRYPTING — keep the drive connected until 'manage-bde -status' shows 100%."
					: " The drive is flushed and safe to remove."));
		}
		finally
		{
			if (!string.IsNullOrWhiteSpace(mountedIso))
			{
				await TryUnmountIsoAsync(mountedIso);
			}
			if (!string.IsNullOrWhiteSpace(diskpartPath) && File.Exists(diskpartPath))
			{
				TryDeleteFile(diskpartPath);
			}
		}
	}

	private async Task<List<string>> GetLoadedControlSetsAsync(string hiveRoot)
	{
		ProcessResult result = await RunProcessInternalAsync("reg.exe", "query " + QuoteArgument(hiveRoot));
		List<string> controlSets = result.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
			.Select((string line) => line.Trim())
			.Select((string line) => Regex.Match(line, @"\\(ControlSet\d{3})$", RegexOptions.IgnoreCase))
			.Where((Match match) => match.Success)
			.Select((Match match) => match.Groups[1].Value)
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.OrderBy((string value) => value, StringComparer.OrdinalIgnoreCase)
			.ToList();
		if (controlSets.Count == 0)
		{
			controlSets.Add("ControlSet001");
		}
		return controlSets;
	}

	private async Task<string> QueryRegistryValueForReportAsync(string keyPath, string valueName)
	{
		string args = valueName == "(default)"
			? "query " + QuoteArgument(keyPath) + " /ve"
			: "query " + QuoteArgument(keyPath) + " /v " + QuoteArgument(valueName);
		ProcessResult result = await RunProcessInternalAsync("reg.exe", args);
		if (result.ExitCode != 0)
		{
			string firstError = result.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "missing";
			return "QUERY MISSING: " + keyPath + " :: " + valueName + " -> " + firstError;
		}
		string valueLine = result.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
			.Select((string line) => line.Trim())
			.FirstOrDefault((string line) => line.StartsWith(valueName, StringComparison.OrdinalIgnoreCase) || (valueName == "(default)" && line.StartsWith("(Default)", StringComparison.OrdinalIgnoreCase))) ?? "value present";
		return "QUERY OK: " + keyPath + " :: " + valueName + " -> " + valueLine;
	}

	private static string BuildRealNtfsUsbLayoutDiskpartScript(int diskNumber, char bootLetter, char windowsLetter, int windowsSizeMb = 0, IReadOnlyList<ExtraPartitionSpec>? extraPartitions = null)
	{
		// Universal boot layout (standard Windows-To-Go shape): MBR disk with an ACTIVE FAT32 boot partition
		// plus the NTFS Windows partition. With bcdboot /f ALL this carries BOTH the BIOS boot files
		// (bootmgr in \) and the UEFI boot files (\EFI\Boot\bootx64.efi) on one FAT32 partition, so the
		// clone boots on legacy-BIOS PCs AND on UEFI PCs. With windowsSizeMb > 0 the Windows partition is
		// capped and extra NTFS partitions follow (an empty data partition, or partitions cloned from the
		// source PC's other data partitions).
		var lines = new List<string>
		{
			// `san policy=OnlineAll` was the first line of this script. It does not do what it looks like: the
			// SAN policy governs disks DISCOVERED LATER, not the one selected below, so it never brought this
			// target online - and it is PERSISTENT and machine-wide (SanPolicy under partmgr), so it outlived
			// the run, the app and the reboot.
			//
			// Worse, it is the very setting this app writes as 4 - "keep host disks offline" - into every
			// portable Windows it builds, re-asserts in unattend.xml at every specialize pass, and reports as a
			// feature. A host that is itself a portable Windows therefore had its own protection rewritten to 1
			// by building a stick, and would auto-mount the next PC's internal disks read-write. Three flows
			// reach this script.
			//
			// The two lines after `select` are the per-disk, non-persistent way to the same end, and they are
			// what the other six places in this file already use - including BuildAttachBlankVhdxDiskpartScript,
			// whose comment spells out why the policy must not be used. readonly is cleared twice because the
			// attribute can come back when a disk onlines.
			$"select disk {diskNumber}",
			"attributes disk clear readonly noerr",
			"online disk noerr",
			"attributes disk clear readonly noerr",
			"detail disk",
			// `clean` is NOT in this script, on purpose: inside a script a refused clean aborts every line after
			// it, so the stick is left emptied with nothing created on it. The caller empties the disk first,
			// through CleanDiskAsync, which checks the result and escalates instead of giving up.
			"rem MBR layout (no 'convert gpt') so legacy BIOS can boot it too",
			"rem align=1024 forces a 1 MiB partition offset = 4K-aligned, for full SSD write performance",
			"create partition primary size=350 align=1024",
			"format quick fs=fat32 label=\"WINUSB-BOOT\"",
			$"assign letter={bootLetter}",
			"active",
			windowsSizeMb > 0 ? $"create partition primary size={windowsSizeMb} align=1024" : "create partition primary align=1024",
			// 64K NTFS clusters: far fewer metadata updates for the many-small-file Windows apply => faster write on
			// USB (a Windows-To-Go staple). Windows boots fine from 64K; the only tradeoff is a little slack space and
			// that classic NTFS-compressed files restore uncompressed (Windows uses cluster-independent WOF anyway).
			"format quick fs=ntfs unit=64K label=\"Windows\"",
			$"assign letter={windowsLetter}"
		};
		if (windowsSizeMb > 0 && extraPartitions != null)
		{
			foreach (ExtraPartitionSpec ex in extraPartitions)
			{
				lines.Add(ex.SizeMb > 0 ? $"create partition primary size={ex.SizeMb} align=1024" : "create partition primary align=1024");
				string safeLabel = (string.IsNullOrWhiteSpace(ex.Label) ? "Data" : ex.Label).Replace("\"", "");
				lines.Add($"format quick fs=ntfs label=\"{safeLabel}\"");
				lines.Add($"assign letter={ex.Letter}");
			}
		}
		lines.Add("list volume");
		lines.Add("exit");
		return string.Join(Environment.NewLine, lines);
	}

	// Returns the display name of the antivirus actively protecting in REAL TIME (any vendor, via the Windows
	// Security Center), or null if none is active / it can't be determined. Never throws.
	private async Task<string?> GetActiveRealtimeAntivirusAsync()
	{
		try
		{
			string script =
				// 1) Security Center reports real-time protection ON → definitive ("RTP|name").
				"$avs = Get-CimInstance -Namespace root/SecurityCenter2 -ClassName AntiVirusProduct -ErrorAction SilentlyContinue;" +
				"foreach($a in $avs){ if( ($a.productState -band 0x1000) -ne 0 ){ 'RTP|' + $a.displayName; return } };" +
				// 2) No RTP per Security Center — but a third-party AV may be installed with its scanning driver still
				//    loaded ("PAUSED|name"). Bitdefender 'paused' deregisters from Security Center yet keeps intercepting
				//    file reads, so we also look for a running AV service (excluding Defender's own passive services).
				"$pat = 'bdredline|bdvpn|vsserv|bdservicehost|bitdefender|trufos|gzflt|kavfs|klif|kaspersky|ekrn|eset|avastsvc|avgsvc|mcafee|mfevtp|mbamservice|malwarebytes|sepmaster|norton|wrsvc|webroot|savservice|sophos|fshoster|f-secure';" +
				"$svc = Get-Service -ErrorAction SilentlyContinue | Where-Object { $_.Status -eq 'Running' -and ($_.Name -match $pat -or $_.DisplayName -match $pat) -and $_.Name -notmatch 'WinDefend|Sense|SecurityHealth' };" +
				"if($svc){ $n = ($avs | ForEach-Object { $_.displayName } | Select-Object -First 1); if(-not $n){ $n = ($svc | Select-Object -First 1).DisplayName }; 'PAUSED|' + $n }";
			ProcessResult r = await RunProcessInternalAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(script));
			string name = (r.Output ?? "").Replace("\r", "").Trim();
			if (name.Length == 0) return null;
			return name.Split('\n')[0].Trim();
		}
		catch { return null; }
	}

	private async Task RunExperimentalFullRootUsbCloneAsync(DiskItem targetDisk)
	{
		// Snapshot every option this clone depends on, ONCE, before any work starts. The controls stay live for the
		// whole run — the sidebar can switch task, and the Options checkboxes are not among the controls SetBusy
		// disables — so reading them again later means the operation can change its own parameters halfway through:
		// a clone that began as "portable USB" could finish applying internal-disk registry settings, or the reverse,
		// producing a drive configured for a machine the user never asked for. The confirm summary the user approved
		// described THESE values, so these are the ones that must be used to the end.
		bool optCloneOtherPartitions = CloneOtherPartitionsCheck?.IsChecked == true;
		bool optDataPartition = DataPartitionCheck?.IsChecked == true;
		bool optVerifyContent = VerifyContentCheck?.IsChecked == true;
		// Collapsed for the clone task, so these were last set on the Create-USB screen.
		bool optBypassRequirements = BypassRequirementsWanted;
		bool optBypassAccount = BypassAccountWanted;
		bool optBitLocker = BitLockerCheck?.IsChecked == true;
		bool optBitLockerResume = BitLockerResumeCheck?.IsChecked == true;
		bool optEjectWhenDone = EjectWhenDoneCheck?.IsChecked == true;
		// The engine choice too: it decides which code path writes the disk, so flipping it mid-run is the most
		// consequential live read of the lot.
		bool optRawEngine = UseNtfsRawEngineCheck?.IsChecked == true;
		bool optDismEngine = UseDismEngineCheck?.IsChecked == true;
		bool optInternalTarget = ModeBox.SelectedIndex == ModeCloneInternal;

		char currentTargetLetter = GetFirstUsableDriveLetter(targetDisk);
		char bootLetter = GetFreeDriveLetter(currentTargetLetter);
		char windowsLetter = GetFreeDriveLetter(currentTargetLetter, bootLetter);
		char shadowLetter = GetFreeDriveLetter(currentTargetLetter, bootLetter, windowsLetter);
		string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
		string runId = DateTime.Now.ToString("yyyyMMdd-HHmmss");
		// Report folder + diskpart-script artifact are only written to disk when the clone needs review (see the
		// end of this method) — a clean success no longer litters the Desktop. The script itself is staged in TEMP
		// (it must exist as a real file for diskpart.exe /s to read) and copied into reportRoot only on failure.
		string reportRoot = Path.Combine(desktop, "DriveForge-NTFS-FullRootClone-" + runId);
		string diskpartPath = Path.Combine(Path.GetTempPath(), $"driveforge-fullroot-diskpart-{Guid.NewGuid():N}.txt");
		string realRoot = windowsLetter + ":\\";
		string realWindowsFolder = Path.Combine(realRoot, "Windows");
		string bcdStore = bootLetter + ":\\EFI\\Microsoft\\Boot\\BCD";
		string diskpartOutput = "";
		string registryOutput = "";
		string bcdbootOutput = "";
		string bcdEnumOutput = "";
		NtfsCopyTestResult? copyResult = null;
		string? dismWimPath = null; // Microsoft-engine (DISM) path: the snapshot is captured to this scratch WIM before the target is formatted
		ShadowCopyInfo? shadowCopy = null;
		string? shadowDosTarget = null;
		bool diskpartOk = false;
		bool copyOk = false;
		bool registryOk = false;
		bool bcdbootOk = false;
		bool bcdStoreOk = false;
		bool bootx64Ok = false;
		bool loaderPathOk = false;
		bool verifyRan = false;
		long verifyVerifiedFiles = 0;
		long verifyVerifiedBytes = 0;
		long verifyMismatches = 0;
		long verifyUnverifiable = 0;
		var verifySamples = new List<string>();
		var verifyUnverifiableSamples = new List<string>();
		bool unattendWritten = false;
		string sourceRoot = "";
		bool forceDism = false; // set true if the user opts into the DISM engine at the antivirus prompt

		try
		{
			// Real-time antivirus scans every file the standard clone engine reads, which
			// can make it crawl. Offer the Microsoft (DISM) engine — which antivirus does not slow down — as the
			// recommended fix. Skipped in headless mode, when the DISM engine is already chosen, and when the raw
			// NTFS engine is selected (that path is a read-only capture dump — it uses neither clone engine, so the
			// antivirus question is irrelevant and would only block the dump from starting).
			if (!headlessRun && !optDismEngine && !optRawEngine)
			{
				string? avRaw = await GetActiveRealtimeAntivirusAsync();
				if (!string.IsNullOrEmpty(avRaw))
				{
					int bar = avRaw.IndexOf('|');
					string avName = bar >= 0 ? avRaw.Substring(bar + 1).Trim() : avRaw.Trim();
					if (avName.Length == 0) avName = "Your antivirus";
					MessageBoxResult avChoice = MessageBox.Show(string.Format(L("MbAvOfferDism"), avName), L("MbAvWarnTitle"),
						MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Yes);
					if (avChoice == MessageBoxResult.Cancel)
					{
						Log($"Clone cancelled at the antivirus prompt ({avName} active).");
						SetStage(L("StgCloneCancelled"), 0.0);
						return;
					}
					forceDism = avChoice == MessageBoxResult.Yes;
					Log(forceDism
						? $"Using the Microsoft (DISM) engine to avoid the {avName} slowdown."
						: $"Proceeding with the standard engine despite {avName} active — the clone may be very slow.");
				}
			}
			bool backupPrivilege = TryEnablePrivilege("SeBackupPrivilege");
			bool restorePrivilege = TryEnablePrivilege("SeRestorePrivilege");
			// The raw engine reproduces owners/SACLs, which need these two extra privileges (harmless for the other engines).
			bool securityPrivilege = TryEnablePrivilege("SeSecurityPrivilege");
			bool takeOwnershipPrivilege = TryEnablePrivilege("SeTakeOwnershipPrivilege");
			TryEnablePrivilege("SeCreateSymbolicLinkPrivilege");   // raw engine replays symlink reparse points
			Log($"Full root USB clone privileges: SeBackupPrivilege={(backupPrivilege ? "enabled" : "not available")}, SeRestorePrivilege={(restorePrivilege ? "enabled" : "not available")}, SeSecurityPrivilege={(securityPrivilege ? "enabled" : "not available")}, SeTakeOwnershipPrivilege={(takeOwnershipPrivilege ? "enabled" : "not available")}");

			SetStage(L("StgPrepClone"), 4.0);
			string systemDrive = Environment.GetEnvironmentVariable("SystemDrive") ?? "C:";
			shadowCopy = await CreateShadowCopyAsync(systemDrive);
			shadowDosTarget = GetDosDeviceTarget(shadowCopy.DeviceObject);
			MapSnapshotDrive(shadowLetter, shadowDosTarget);
			NoteLiveSnapshot(shadowCopy.Id, shadowLetter, shadowDosTarget);   // so closing the window can still undo it
			sourceRoot = shadowLetter + ":\\";

			long requiredBytes = EstimateRequiredBytes();
			if (requiredBytes > 0 && targetDisk.Size < requiredBytes)
			{
				throw new UserFacingException(string.Format(L("ErrDriveTooSmall"),
					FormatBytes(requiredBytes), FormatBytes(targetDisk.Size)));
			}

			if (!await ConfirmTargetHealthAsync(targetDisk))
			{
				Log("Faithful clone cancelled by user after target health warning.");
				SetStage(L("StgCloneCancelHealth"), 0.0);
				return;
			}

			// Raw NTFS engine (experimental): reads the snapshot MFT directly (antivirus-transparent, no scratch WIM,
			// fits a smaller target) and writes files onto the freshly-formatted target. It takes priority over DISM.
			// The disk-erase warning was already shown and confirmed ONCE, up front, by ConfirmOperationSummary before
			// this method was even called — no second confirmation here, just an informational log line.
			bool useRawEngine = optRawEngine;
			if (useRawEngine && !headlessRun)
			{
				Log("Fast Clone (raw NTFS) engine selected — direct copy, not slowed by antivirus, no scratch WIM. Copies files, timestamps, hardlinks, permissions (ACLs/owners), junctions/reparse points, alternate data streams, EFS-encrypted files (raw, via the backup API), and decompresses NTFS-compressed and WOF/CompactOS files.");
			}

			// Microsoft-engine (DISM) path: capture the snapshot to a scratch WIM BEFORE we format the target, so a
			// capture failure never leaves an erased drive. DISM is a signed Windows component, so real-time antivirus
			// does not scan its reads the way it scans third-party wimlib — and it fits a target smaller than the source.
			// optDismEngine, not the box: the snapshot at the top of this method exists for exactly this read,
			// and this was the one line that still went back to the live control - 115 lines and a VSS snapshot
			// later, with the Options panel never disabled, so the engine that writes the disk could be swapped
			// after the antivirus prompt had already been answered for the other one.
			bool useDismEngine = !useRawEngine && (forceDism || optDismEngine);
			if (useDismEngine)
			{
				// DISM writes an intermediate WIM (~half the used data). If no fixed drive has room for it (a nearly-
				// full PC), fall back to the standard wimlib PIPE engine, which streams capture→apply with NO temporary
				// file at all — so it still clones even when the disk is almost full (just re-exposed to antivirus).
				long scratchNeed = (long)(GetCurrentWindowsUsedBytes() * 0.5) + 2L * 1024 * 1024 * 1024;
				string scratchDir = PickScratchDirForWim(targetDisk.Number, scratchNeed);
				if (string.IsNullOrEmpty(scratchDir))
				{
					Log($"Microsoft engine needs ~{FormatBytes(scratchNeed)} of free space for its temporary image, but no drive has room. Falling back to the standard engine, which needs no temporary file.");
					SetStage(L("StgLowSpaceStd"), 6.0);
					useDismEngine = false;
				}
				else
				{
					dismWimPath = await DismCaptureToWimAsync(sourceRoot, scratchDir);
				}
			}

			SetStage(L("StgFormatTarget"), 10.0);
			int windowsSizeMb = 0;
			var extraPartitions = new List<ExtraPartitionSpec>();
			var dataCloneJobs = new List<(char Source, char Target, string Label)>();
			// Found by the rule below, not by reading: the same flat 64 GiB floor, in the clone's partition
			// plan. The number with a reason here is the data this clone will copy, inflated for VSS and
			// hardlinks; the floor only has to catch a used-bytes read that came back empty.
			long winBytesPlan = Math.Max(MinimumWindowsTargetBytes(),
				(long)(GetCurrentWindowsUsedBytes() * 1.4) + 12L * 1024 * 1024 * 1024);
			long bootSlack = 350L * 1024 * 1024 + 200L * 1024 * 1024;
			// A faithful clone builds an MBR target (BuildRealNtfsUsbLayoutDiskpartScript uses no `convert gpt`), which
			// addresses at most ~2 TiB; diskpart silently caps the trailing partition there. Size the data partitions from
			// the MBR-usable span, not the raw disk size, and warn when the target is larger so space isn't over-promised.
			long mbrUsable = Math.Min(targetDisk.Size, 2199023255040L);
			if (targetDisk.Size > 2199023255040L)
				Log("Note: the target is larger than ~2 TB; an MBR clone layout can use only the first ~2 TB — the remainder is left unallocated.");
			var reservedLetters = new List<char> { currentTargetLetter, bootLetter, windowsLetter, shadowLetter };

			// Internal-disk mode clones the WHOLE disk (all data partitions) automatically; portable mode
			// makes it an optional checkbox.
			if (optCloneOtherPartitions || optInternalTarget)
			{
				// Clone the source PC's other data partitions, each into its own NTFS partition on the target.
				List<SourceDataPartition> srcParts = await GetSourceDataPartitionsAsync();
				if (srcParts.Count == 0)
				{
					Log("Clone other partitions: no additional data partitions found on this PC's disk.");
				}
				else
				{
					var sized = new List<(SourceDataPartition Src, long Bytes)>();
					foreach (SourceDataPartition sp in srcParts)
					{
						long b = Math.Max(1L * 1024 * 1024 * 1024, (long)(sp.UsedBytes * 1.3) + 2L * 1024 * 1024 * 1024);
						sized.Add((sp, b));
					}
					// MBR (BuildRealNtfsUsbLayoutDiskpartScript uses no `convert gpt`) holds at most 4 PRIMARY partitions;
					// the layout already uses 2 (boot + Windows), so only 2 data partitions can be created. A 5th
					// `create partition` fails mid-script and leaves diskpart focused on the previous partition, so the
					// following `format`/`assign` would hit the WRONG volume. Cap the extras and warn about the rest.
					const int MaxExtraDataPartitions = 2;
					if (sized.Count > MaxExtraDataPartitions)
					{
						Log($"NOTE: this disk has {sized.Count} data partitions but an MBR clone can hold only {MaxExtraDataPartitions} extra (plus boot + Windows). Cloning the first {MaxExtraDataPartitions}; clone the rest separately.");
						// The confirmation said "the whole disk" (internal) or "also clone the other data partitions"
						// (portable). Neither is what happens when the layout runs out of primaries, and the completion
						// dialog counted only the partitions that were ATTEMPTED - so the ones left behind appeared nowhere.
						NotePromiseWithheld(string.Format(L("MbExtraPartsCapped"), MaxExtraDataPartitions, sized.Count));
						sized = sized.GetRange(0, MaxExtraDataPartitions);
					}
					long need = winBytesPlan + bootSlack;
					foreach (var s in sized) need += s.Bytes;
					if (need > mbrUsable)
					{
						throw new UserFacingException(string.Format(L("ErrTargetTooSmallExtra"),
							FormatBytes(need), FormatBytes(targetDisk.Size)));
					}
					windowsSizeMb = (int)(winBytesPlan / (1024 * 1024));
					for (int i = 0; i < sized.Count; i++)
					{
						char tLetter = GetFreeDriveLetter(reservedLetters.ToArray());
						reservedLetters.Add(tLetter);
						bool last = i == sized.Count - 1;
						int sizeMb = last ? 0 : (int)(sized[i].Bytes / (1024 * 1024)); // last fills remaining space
						string label = string.IsNullOrWhiteSpace(sized[i].Src.Label) ? ("Data" + sized[i].Src.Letter) : sized[i].Src.Label;
						extraPartitions.Add(new ExtraPartitionSpec(sizeMb, tLetter, label));
						dataCloneJobs.Add((sized[i].Src.Letter, tLetter, label));
						Log($"Will clone data partition {sized[i].Src.Letter}: ('{label}', {FormatBytes(sized[i].Src.UsedBytes)} used) -> {tLetter}:.");
					}
				}
			}
			else if (optDataPartition)
			{
				// Empty data partition from leftover space. Same floor, same refusal, one owner: this copy had the
				// 8 GB test and the log line but not the answer to the person, which the install's copy grew.
				if (DataPartitionFitsInLeftover(mbrUsable, winBytesPlan, bootSlack, out long leftover))
				{
					windowsSizeMb = (int)(winBytesPlan / (1024 * 1024));
					char dl = GetFreeDriveLetter(reservedLetters.ToArray());
					extraPartitions.Add(new ExtraPartitionSpec(0, dl, "Data"));
					Log($"Data partition enabled: Windows capped at {FormatBytes(winBytesPlan)}, data partition gets ~{FormatBytes(leftover)} ({dl}:).");
				}
			}
			// TOCTOU guard: the health/identity gate ran before the (possibly multi-minute) DISM capture + the raw-engine
			// confirm modal above, and the diskpart script selects the target purely by disk NUMBER. Re-verify the
			// target's identity ONE more time immediately before the destructive clean, so a disk that was unplugged and
			// renumbered during the capture is never the one we wipe. FailTargetDiskChanged already shows the dialog.
			if (!await VerifyTargetDiskUnchangedAsync(targetDisk))
			{
				Log("Faithful clone aborted: the target disk's identity changed since the confirmation.");
				SetStage(L("StgCloneCancelHealth"), 0.0);
				return;
			}
			// Empty the disk first, and check it: a clean refused inside the script below would abort
			// everything after it and leave the drive blank. See CleanDiskAsync.
			await CleanDiskAsync(targetDisk.Number);
			await File.WriteAllTextAsync(diskpartPath, BuildRealNtfsUsbLayoutDiskpartScript(targetDisk.Number, bootLetter, windowsLetter, windowsSizeMb, extraPartitions), Encoding.ASCII);
			diskpartOutput = await RunProcessCaptureAsync("diskpart.exe", "/s " + QuoteArgument(diskpartPath));
			diskpartOk = true;

			// Speed: stop NTFS from generating a legacy 8.3 short name for each of the ~100k+ files the apply
			// creates — pure metadata overhead on a clone. Per-volume (does NOT touch the host system), best-effort.
			await RunProcessAsync("fsutil.exe", $"8dot3name set {windowsLetter}: 1", allowFailure: true);

			SetStage(L("StgCloningWin"), 18.0);
			Log("Faithful clone engine: wimlib captures the VSS snapshot and applies it onto the USB Windows");
			Log("partition. A WIM image apply preserves ACLs, owners, hardlinks, reparse points AND the AppX");
			Log("state EXACTLY (the standard faithful-clone approach), so the clone needs no first-boot AppX repair.");
			Log("Source root: " + sourceRoot);
			Log("Target root: " + realRoot);
			// wimlib is needed for the wimlib capture, for data-partition clones, AND to APPLY the DISM-captured WIM
			// (wimlib's apply tolerates the security-label quirks that trip dism.exe /Apply-Image with error 1299).
			string wimlibPath = await EnsureWimlibAsync();
			string captureConfigPath = Path.Combine(Path.GetTempPath(), $"driveforge-fullroot-config-{Guid.NewGuid():N}.ini");
			await File.WriteAllTextAsync(captureConfigPath, BuildCaptureConfig(), Encoding.ASCII);
			// wimlib runs as an external piped process with no progress hook, so the clone phase used to sit
			// frozen. Re-point the bar/ETA at this phase (total = source used bytes) and poll the target
			// partition's growing used-space while the apply runs, so the bar and speed move in real time.
			progressDoneGiB = 0.0;
			progressTotalGiB = Math.Max(1.0, GetCurrentWindowsUsedBytes() / 1073741824.0);
			progressSpeedMb = 0.0; _speedWindow.Clear();
			RawCloneStats? rawStats = null;
			if (useRawEngine)
			using (var rawPollCts = new CancellationTokenSource())
			{
				// Raw NTFS engine (experimental): walk the snapshot MFT off the raw device (antivirus never sees a
				// file open) and write each file directly to the target. No scratch WIM, no antivirus slowdown, and
				// it fits a smaller target. Stage 1 fidelity = data + timestamps + hardlinks (no ACL/reparse/WOF yet).
				// A poller drives the bar/ETA off the target partition's growing used space (like the wimlib path).
				Task rawPoll = PollPartitionUsedSpaceAsync(realRoot, rawPollCts.Token, rawEngine: true);
				_suppressLineProgress = true;
				try { rawStats = await RawNtfsWriteCloneAsync(shadowLetter, windowsLetter, realRoot); }
				finally { _suppressLineProgress = false; rawPollCts.Cancel(); try { await rawPoll; } catch { } TryDeleteFile(captureConfigPath); }
			}
			else if (useDismEngine)
			{
				// Hybrid engine: the snapshot was captured to dismWimPath by DISM (antivirus-transparent) BEFORE the
				// format. Apply that local WIM with wimlib, which tolerates the security-label quirks that make
				// dism.exe /Apply-Image fail with error 1299 on some live-captured Windows installs.
				await DismApplyWimAsync(dismWimPath!, wimlibPath, windowsLetter, realRoot);
				TryDeleteFile(captureConfigPath);
			}
			else
			using (var clonePollCts = new CancellationTokenSource())
			{
				Task pollTask = PollPartitionUsedSpaceAsync(realRoot, clonePollCts.Token);
				_suppressLineProgress = true; // poller is the single progress source for the piped clone
				try
				{
					await StreamCloneWithWimlibAsync(wimlibPath, sourceRoot, windowsLetter, captureConfigPath);
				}
				finally
				{
					_suppressLineProgress = false;
					clonePollCts.Cancel();
					try { await pollTask; } catch { }
					TryDeleteFile(captureConfigPath);
				}
			}
			// A stopped RAW copy returns normally (no external process to kill), unlike the wimlib/DISM paths which
			// throw. Without this guard, a user Stop mid-copy would fall through and finalize a half-written tree as a
			// "completed" clone (copyOk only checks a few early boot files/dirs that are created first).
			if (useRawEngine && (stopRequested || internalOperationStopped))
			{
				throw new StoppedException(L("OpStoppedPartial"));
			}
			// A mid-copy disk-full leaves the tree partial while the few early boot files still pass copyOk — fail loudly
			// instead of finalizing an incomplete clone as "completed".
			if (useRawEngine && rawStats != null && rawStats.DiskFull > 0)
			{
				throw new UserFacingException(L("ErrOutOfSpaceTarget"));
			}
			copyOk = File.Exists(Path.Combine(realWindowsFolder, "System32", "winload.efi")) &&
				File.Exists(Path.Combine(realWindowsFolder, "System32", "config", "SYSTEM")) &&
				Directory.Exists(Path.Combine(realRoot, "Program Files")) &&
				Directory.Exists(Path.Combine(realRoot, "ProgramData")) &&
				Directory.Exists(Path.Combine(realRoot, "Users"));
			if (!copyOk)
			{
				string failureReportPath = WriteFullRootUsbCloneReport(targetDisk, reportRoot, diskpartPath, shadowLetter, sourceRoot, realRoot, realWindowsFolder, bootLetter, windowsLetter, diskpartOk, copyOk, registryOk, bcdbootOk, bcdStoreOk, bootx64Ok, loaderPathOk, copyResult, diskpartOutput, registryOutput, bcdbootOutput, bcdEnumOutput, verifyRan, verifyVerifiedFiles, verifyVerifiedBytes, verifyMismatches, verifyUnverifiable, verifySamples, verifyUnverifiableSamples, unattendWritten, overallOk: false);
				SetToolOutput(File.ReadAllText(failureReportPath, Encoding.UTF8));
				Log("Full root clone report written before failure: " + failureReportPath);
				throw new InvalidOperationException("Faithful WIM clone did not produce a complete Windows root.\n\nReport: " + failureReportPath);
			}

			// Clone the source PC's other data partitions, each into its target partition (VSS snapshot + wimlib).
			int dataCloneFailures = 0;
			if (dataCloneJobs.Count > 0)
			{
				string dataConfigPath = Path.Combine(Path.GetTempPath(), $"driveforge-data-config-{Guid.NewGuid():N}.ini");
				await File.WriteAllTextAsync(dataConfigPath, "[ExclusionList]\r\n\\System Volume Information\r\n\\$Recycle.Bin\r\n\\pagefile.sys\r\n\\hiberfil.sys\r\n\\swapfile.sys\r\n", Encoding.ASCII);
				try
				{
					int jobNum = 0;
					foreach (var job in dataCloneJobs)
					{
						jobNum++;
						SetStage(string.Format(L("StgCloningDataPart"), job.Source, job.Target, jobNum, dataCloneJobs.Count), 70.0);
						Log($"Cloning data partition {job.Source}: -> {job.Target}: (VSS snapshot + wimlib).");
						ShadowCopyInfo? dataShadow = null;
						string? dataShadowDos = null;
						char dataShadowLetter = GetFreeDriveLetter(currentTargetLetter, bootLetter, windowsLetter, shadowLetter, job.Target);
						try
						{
							dataShadow = await CreateShadowCopyAsync(job.Source + ":\\");
							dataShadowDos = GetDosDeviceTarget(dataShadow.DeviceObject);
							MapSnapshotDrive(dataShadowLetter, dataShadowDos);
							await StreamCloneWithWimlibAsync(wimlibPath, dataShadowLetter + ":\\", job.Target, dataConfigPath);
							Log($"Data partition {job.Source}: cloned to {job.Target}:.");
						}
						catch (Exception dpEx)
						{
							dataCloneFailures++;
							Log($"WARNING: cloning data partition {job.Source}: failed: {dpEx.Message} (Windows clone is unaffected).");
						}
						finally
						{
							if (!string.IsNullOrWhiteSpace(dataShadowDos)) UnmapSnapshotDrive(dataShadowLetter, dataShadowDos);
							if (dataShadow != null) await DeleteShadowCopyAsync(dataShadow.Id);
						}
					}
				}
				finally
				{
					TryDeleteFile(dataConfigPath);
				}
			}

			if (useDismEngine)
			{
				// The DISM engine already verified the captured WIM (dism /Get-WimInfo) before applying. A content
				// re-verify would RE-READ the source (WinSxS) through file APIs, which the antivirus scans — re-
				// introducing the very slowdown the DISM engine avoids. Skip it; the structural checks above already
				// confirm a complete, bootable Windows root.
				Log("Content verification skipped in Microsoft-engine mode: the captured image was already verified, and re-reading the source here would be scanned by antivirus (slow).");
				// "Verify cloned data after writing" was ticked and listed in the confirmation, and what DISM checked
				// is its own captured image, not the files this run wrote onto the target. The engine can also be
				// chosen FOR the person - answering Yes at the antivirus prompt sets it - so the one thing they asked
				// for could be dropped by a dialog that only mentioned speed, and `ok` stays true either way because
				// verifyRan is false. Say which check ran instead of leaving "Finished" to imply this one did.
				if (optVerifyContent) NotePromiseWithheld(L("MbVerifySkippedDism"));
			}
			else if (optVerifyContent)
			{
				SetStage(L("StgVerifyCloned"), 74.0);
				Log("Content verification (sampled): every file's presence + size is checked; boot-critical files plus a 1-in-8 sample of the rest are byte-compared against the VSS snapshot.");
				Log("Sampled files <= 64 MB are compared in full; larger ones are spot-checked on their first/middle/last 4 MB.");
				// Re-point the live progress bar/ETA at the verification phase: total = bytes actually on the
				// Windows partition, done resets to 0 so the timer shows verify GiB, speed and remaining time.
				long verifyTotalBytes = 0;
				try { var di = new DriveInfo(realRoot); verifyTotalBytes = Math.Max(0L, di.TotalSize - di.TotalFreeSpace); } catch { }
				progressDoneGiB = 0.0;
				progressTotalGiB = Math.Max(0.5, verifyTotalBytes / 1073741824.0);
				progressSpeedMb = 0.0; _speedWindow.Clear();   // verify is a new phase: its first ETA must not come from the copy speed
				await Task.Run(() => VerifyCloneContent(realRoot, sourceRoot, IsNtfsCloneExcluded, out verifyVerifiedFiles, out verifyVerifiedBytes, out verifyMismatches, out verifyUnverifiable, verifySamples, verifyUnverifiableSamples, useRawEngine));
				verifyRan = !stopRequested && !internalOperationStopped;
				Log(verifyRan
					? $"Content verification finished: {verifyVerifiedFiles:N0} files OK ({FormatBytes(verifyVerifiedBytes)}), {verifyMismatches:N0} mismatches, {verifyUnverifiable:N0} unverifiable (protected source files)."
					: "Content verification was interrupted before completing.");
			}
			else
			{
				Log("Content verification skipped (disabled in Options).");
			}

			// 82, not 80: the copy phase advances through the 40..82 band, and SetStage assigns the bar absolutely,
			// so any post-copy stage below 82 makes the bar visibly walk backwards at the very end of a long copy.
			SetStage(L("StgApplyPortable"), 82.0);
			// The raw engine now preserves ACLs, hardlinks and the copied AppX state (registry hives + package files)
			// faithfully — like the WIM/DISM image apply — so it uses faithfulMode too: skip the AppX re-registration
			// (which reset the ms-screenclip URI association) and leave antivirus working (no Re-Enable script needed).
			registryOutput = await ApplyPortableRegistrySettingsToRealCloneAsync(realWindowsFolder, optBypassRequirements, optBypassAccount, faithfulMode: true, portableMode: !optInternalTarget, keepHostDisksOffline: !optInternalTarget);
			registryOk = !registryOutput.Contains("FAILED", StringComparison.OrdinalIgnoreCase);
			if (!registryOk)
			{
				throw new InvalidOperationException("Portable registry preparation failed. See the Step 20 report.");
			}

			SetStage(L("StgWriteUnattend"), 86.0);
			unattendWritten = WritePortableUnattend(realWindowsFolder);
			Log(unattendWritten
				? "First-boot answer file written (unattend.xml) — SanPolicy=4, PersistAllDeviceInstalls, OOBE skip."
				: "WARNING: could not write the first-boot answer file (unattend.xml).");

			SetStage(L("StgMakeCloneBootable"), 88.0);
			// /f ALL writes BOTH the BIOS boot files (bootmgr + \Boot\BCD) and the UEFI boot files onto the
			// active FAT32 partition, so the single stick boots on legacy-BIOS PCs AND on UEFI PCs.
			bcdbootOutput = await RunBcdbootAsync(realWindowsFolder, bootLetter);
			bcdbootOk = true;
			bcdStoreOk = File.Exists(bcdStore);
			EnsureUefiRemovableFallback(bootLetter);
			// Check the arch-correct UEFI fallback name (EnsureUefiRemovableFallback writes bootia32/aa64/x64 per the
			// image's architecture) instead of a hardcoded bootx64.efi — else a valid ARM64/x86 clone is flagged failed.
			bootx64Ok = File.Exists(bootLetter + ":\\EFI\\Boot\\" + UefiFallbackNameFor(bootLetter + ":\\EFI\\Microsoft\\Boot\\bootmgfw.efi"));
			if (bcdStoreOk)
			{
				bcdEnumOutput = await RunProcessCaptureAsync("bcdedit.exe", "/store " + QuoteArgument(bcdStore) + " /enum all");
				loaderPathOk = bcdEnumOutput.Contains(@"path                    \Windows\system32\winload.efi", StringComparison.OrdinalIgnoreCase)
					&& bcdEnumOutput.Contains("osdevice                partition=" + windowsLetter + ":", StringComparison.OrdinalIgnoreCase)
					&& bcdEnumOutput.Contains(@"systemroot              \Windows", StringComparison.OrdinalIgnoreCase);
			}

			// Raw engine: apply owners/ACLs LAST — after registry + bcdboot post-processing — so a restrictive source
			// ACL on the hive files / config dir can't block the portable-registry step (which failed when ACLs were
			// applied during the copy). The snapshot is still mapped here; it is released in the finally block.
			if (useRawEngine)
			{
				SetStage(L("StgApplyPerms"), 92.0);
				try { await RawNtfsApplySecurityAsync(shadowLetter, realRoot); }
				catch (Exception secEx) { Log("WARNING: raw-engine permission pass failed: " + secEx.Message + " (clone is usable; permissions may be default)."); }
			}

			bool bitLockerRequestedButFailed = false;
			if (optBitLocker)
			{
				try
				{
					await EnableBitLockerAsync(windowsLetter, optBitLockerResume);
				}
				catch (Exception blEx)
				{
					// A clone without encryption is still bootable, so this is not fatal — but the user asked for BitLocker
					// so flag it into `ok` and warn in the dialog instead of
					// reporting a plain success. Note a recovery-key file exists only if the run got as far as `-on`: a
					// failure at `-protectors -add` (what Windows Home does) throws before that file is written.
					bitLockerRequestedButFailed = true;
					Log("WARNING: BitLocker step failed on the clone: " + blEx.Message + " (the clone is still usable; encryption was NOT applied).");
				}
			}

			SetStage(L("StgWriteReport"), 96.0);
			// A raw-engine clone that skipped files (unreadable/torn source records or target write errors) is INCOMPLETE
			// even though the few boot files copyOk checks exist. And a Stop during verify/registry/bcdboot leaves
			// verifyRan=false, which would otherwise NOT block ok. Treat both as review-needed, never a clean success.
			bool rawIncomplete = rawStats != null && rawStats.Errors > 0;
			// Regions of real file data that could NOT be read from the source (bad sectors / a truncated run-list) and
			// were filled with zeros to keep the file length correct. The clone is complete in size but those bytes are
			// LOST — that is not a byte-faithful clone, so treat it as review-needed like a dropped-file error.
			long rawZeroFilled = rawStats != null ? rawStats.RunShortfalls + rawStats.ReadShortfalls : 0;
			bool ok = diskpartOk && copyOk && registryOk && bcdbootOk && bcdStoreOk && bootx64Ok && loaderPathOk && !bitLockerRequestedButFailed && !rawIncomplete && rawZeroFilled == 0 && !stopRequested && !internalOperationStopped && (!verifyRan || verifyMismatches == 0);
			// A report is only SAVED TO DISK (Desktop folder + .txt) when the clone needs review — a clean success is
			// shown in-app below and leaves nothing behind on the Desktop.
			string? reportPath = null;
			string reportText;
			if (ok)
			{
				reportText = BuildFullRootUsbCloneReportText(targetDisk, persisted: false, null, null, shadowLetter, sourceRoot, realRoot, realWindowsFolder, bootLetter, windowsLetter, diskpartOk, copyOk, registryOk, bcdbootOk, bcdStoreOk, bootx64Ok, loaderPathOk, copyResult, diskpartOutput, registryOutput, bcdbootOutput, bcdEnumOutput, verifyRan, verifyVerifiedFiles, verifyVerifiedBytes, verifyMismatches, verifyUnverifiable, verifySamples, verifyUnverifiableSamples, unattendWritten, overallOk: ok);
			}
			else
			{
				reportPath = WriteFullRootUsbCloneReport(targetDisk, reportRoot, diskpartPath, shadowLetter, sourceRoot, realRoot, realWindowsFolder, bootLetter, windowsLetter, diskpartOk, copyOk, registryOk, bcdbootOk, bcdStoreOk, bootx64Ok, loaderPathOk, copyResult, diskpartOutput, registryOutput, bcdbootOutput, bcdEnumOutput, verifyRan, verifyVerifiedFiles, verifyVerifiedBytes, verifyMismatches, verifyUnverifiable, verifySamples, verifyUnverifiableSamples, unattendWritten, overallOk: ok);
				reportText = File.ReadAllText(reportPath, Encoding.UTF8);
			}
			progressDoneGiB = ok ? progressTotalGiB : Math.Max(progressTotalGiB * 0.85, 0.85);
			SetStage(ok ? L("StgCloneDone") : L("StgCloneDoneReview"), 100.0);
			SetToolOutput(reportText);
			// Show the report that SetToolOutput just filled - it lives on the Details tab - and say the clone
			// finished. This used to go through SelectDriveTool, which made three mistakes at once: it asked
			// for tab 5 (there are four), it set the selected DIAGNOSTIC tool to SMART as a side effect of
			// finishing a clone (so the next press of Start ran SMART details), and it passed the status line
			// in English. StgCloneDone/StgCloneDoneReview already say it in all seventeen languages.
			SelectDriveToolTab(3);
			SetToolStatus(L(ok ? "StgCloneDone" : "StgCloneDoneReview"));
			Log(reportText);
			// A clean success has no report on disk this run — clear any stale pointer from an earlier failed run so
			// "Open Report" never opens an unrelated old report.
			if (reportPath != null) SetLastReport(reportPath);
			else { lastReportPath = ""; OpenReportButton.IsEnabled = false; }
			// Flush the target volumes so it is safe to unplug as soon as the dialog is dismissed.
			await FlushVolumesAsync(bootLetter, windowsLetter);
			// Freeze the timer and clear the busy state BEFORE the modal dialog so the elapsed time stops
			// at completion (not when the dialog is dismissed) and closing the app afterwards does not warn.
			operationTimer.Stop();
			operationStopwatch.Stop();
			UpdateProgressStats();
			SetBusy(busy: false);
			NotifyOperationDone(ok);
			if (headlessRun) return;
			bool cloneDialogOk = ok;
			// Surface data-partition clone failures in the completion dialog — the Windows checks alone can't reflect them.
			string dataCloneNote = dataCloneFailures > 0 ? "\n\n" + string.Format(L("MbCloneDataFail"), dataCloneFailures, dataCloneJobs.Count) : "";
			string bitLockerFailNote = bitLockerRequestedButFailed ? "\n\n" + L("MbCloneBitlockerFailed") : "";
			string rawErrorsNote = rawIncomplete ? "\n\n" + string.Format(L("MbCloneFilesSkipped"), rawStats!.Errors) : "";
			string rawZeroNote = rawZeroFilled > 0 ? "\n\n" + string.Format(L("MbRawZeroFilled"), rawZeroFilled) : "";
			string reportNote = reportPath != null ? "\n\n" + L("MbCloneReportLabel") + "\n" + reportPath : "";
			MessageBox.Show((ok ? L("MbCloneDoneOk") : L("MbCloneDoneReview")) + dataCloneNote + bitLockerFailNote + rawErrorsNote + rawZeroNote + "\n\n" + L("MbCloneBody") + "\n\n" +(bitLockerEncrypting ? L("MbCloneBitlockerBusy") : L("MbCloneSafeRemove")) + "\n\n" + L("MbCloneBootHelp") + reportNote + BuildWithheldPromiseSummary() + BuildSkippedHiveSummary() + "\n\n" + L("MbAvCloneNote"), "DriveForge", MessageBoxButton.OK, (ok && dataCloneFailures == 0) ? MessageBoxImage.Information : MessageBoxImage.Exclamation);
			// No MaybeOfferDonation() here any more: NotifyOperationDone above already armed it, and the offer
			// now waits for this dialog to close by itself. Asking twice is what advanced the saved counter
			// two per run.
			if (optEjectWhenDone && !bitLockerEncrypting) await EjectDiskAsync(targetDisk.Number);
		}
		finally
		{
			if (dismWimPath != null) TryDeleteFile(dismWimPath); // drop the scratch capture WIM on any exit (success, cancel, or a failure between capture and apply)
			TryDeleteFile(diskpartPath); // drop the TEMP diskpart script — it was already copied into the report folder if a report was persisted (failure/review path)
			if (!string.IsNullOrWhiteSpace(shadowDosTarget))
			{
				UnmapSnapshotDrive(shadowLetter, shadowDosTarget);
			}
			if (shadowCopy != null)
			{
				await DeleteShadowCopyAsync(shadowCopy.Id);
			}
			ClearLiveSnapshot();   // this finally did the work; nothing is left for the close path to undo
		}
	}

	private async Task<string> ApplyPortableRegistrySettingsToRealCloneAsync(string windowsFolder, bool bypassRequirements, bool bypassAccount, bool faithfulMode = false, bool portableMode = true, bool keepHostDisksOffline = false)
	{
		// faithfulMode: the clone was produced by a WIM/image apply that preserves ACLs, hardlinks and the
		// AppX state perfectly (a faithful clone), so the whole first-boot AppX repair subsystem — and the
		// temporary antivirus disabling that exists only to let that repair run — are NOT needed and are skipped.
		// We still apply the portable-OS settings and the universal-hardware boot drivers.
		StringBuilder output = new StringBuilder();
		string configRoot = Path.Combine(windowsFolder, "System32", "config");
		string systemHive = Path.Combine(configRoot, "SYSTEM");
		string softwareHive = Path.Combine(configRoot, "SOFTWARE");
		if (!faithfulMode)
		{
			output.AppendLine(CreateFirstBootAppRepairFiles(windowsFolder));
		}
		output.AppendLine(await ApplySystemPortableSettingsAsync(systemHive, bypassRequirements, faithfulMode, portableMode, keepHostDisksOffline));
		output.AppendLine(await ApplySoftwarePortableSettingsAsync(softwareHive, bypassAccount, faithfulMode));
		output.AppendLine(await ApplyUserProfileRunOnceAppRepairAsync(windowsFolder));
		return output.ToString();
	}

	private static string CreateFirstBootAppRepairFiles(string windowsFolder)
	{
		try
		{
			string root = Path.GetPathRoot(windowsFolder) ?? "";
			if (string.IsNullOrWhiteSpace(root))
			{
				return "FIRST BOOT APPX REPAIR: FAILED - could not find clone root.";
			}
			string repairFolder = Path.Combine(root, "ProgramData", "DriveForge");
			string startupFolder = Path.Combine(root, "ProgramData", "Microsoft", "Windows", "Start Menu", "Programs", "Startup");
			Directory.CreateDirectory(repairFolder);
			Directory.CreateDirectory(startupFolder);
			string scriptPath = Path.Combine(repairFolder, "FirstBootAppRepair.ps1");
			string cmdPath = Path.Combine(startupFolder, "DriveForge First Boot App Repair.cmd");
			string vbsPath = Path.Combine(startupFolder, "DriveForge First Boot App Repair.vbs");
			string script = @"param([switch]$UserMode, [switch]$Detached)
$ErrorActionPreference = 'Continue'
$repairRoot = Join-Path $env:ProgramData 'DriveForge'
$modeName = if ($UserMode) { 'User-' + $env:USERNAME } else { 'System' }
$modeName = $modeName -replace '[\\/:*?""<>|]', '_'
$logPath = Join-Path $repairRoot ('FirstBootAppRepair.' + $modeName + '.log')
$donePath = Join-Path $repairRoot ('FirstBootAppRepair.' + $modeName + '.done')
$startupCmd = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Startup\DriveForge First Boot App Repair.cmd'
$startupVbs = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Startup\DriveForge First Boot App Repair.vbs'
New-Item -ItemType Directory -Force -Path $repairRoot | Out-Null
if (Test-Path $donePath) {
  Add-Content -Path $logPath -Value ""[$modeName] Already completed: $(Get-Date -Format o)""
  if (Test-Path $startupCmd) { Remove-Item -LiteralPath $startupCmd -Force -ErrorAction SilentlyContinue }
  if (Test-Path $startupVbs) { Remove-Item -LiteralPath $startupVbs -Force -ErrorAction SilentlyContinue }
  exit 0
}
# Active Setup runs StubPath SYNCHRONOUSLY during logon and terminates it once a logon timeout elapses —
# before the (slow, hundreds-of-packages) repair can finish (observed: log cut off, no summary, no .done).
# So in UserMode we relaunch ourselves DETACHED and return immediately: the StubPath parent exits fast,
# Active Setup/logon is satisfied, and the real work runs in the background to completion in its own
# process that the logon timeout cannot kill.
if ($UserMode -and -not $Detached) {
  try {
    Start-Process powershell.exe -WindowStyle Hidden -ArgumentList @('-NoProfile','-ExecutionPolicy','Bypass','-File',('""' + $PSCommandPath + '""'),'-UserMode','-Detached')
  } catch {}
  exit 0
}
Add-Content -Path $logPath -Value ""[$modeName] DriveForge AppX/SystemApps repair started: $(Get-Date -Format o)""
# NOTE: an earlier design armed an HKCU\Run 'retry' entry here. Writing an autostart entry from a running
# repair script is unreliable: security software commonly treats Run-key persistence as suspicious and may
# block or remove it, which would stop the repair. Removed. Robustness now comes from (1) processing
# SystemApps FIRST below, so the user-visible apps are fixed before any framework package, and (2) the
# detached SYSTEM service doing the all-users system pass.
# Reset stale Windows Search index so SearchHost does not crash on first portable boot
if (-not $UserMode) {
  $searchIndexPath = Join-Path $env:ProgramData 'Microsoft\Search\Data\Applications\Windows'
  if (Test-Path -LiteralPath $searchIndexPath) {
    try {
      Stop-Service WSearch -Force -ErrorAction SilentlyContinue
      Start-Sleep -Seconds 1
      Remove-Item -LiteralPath $searchIndexPath -Recurse -Force -ErrorAction SilentlyContinue
      Add-Content -Path $logPath -Value ""[$modeName] Search index reset OK (will rebuild automatically)""
    } catch {
      Add-Content -Path $logPath -Value ""[$modeName] Search index reset warning: $($_.Exception.Message)""
    }
  }
}
if (-not $UserMode) {
  try {
    Start-Service AppXSvc -ErrorAction SilentlyContinue
    Start-Service ClipSVC -ErrorAction SilentlyContinue
    Start-Service StateRepository -ErrorAction SilentlyContinue
  } catch {
    Add-Content -Path $logPath -Value ""[$modeName] Service start warning: $($_.Exception.Message)""
  }
}
# Close idle UWP *app* hosts so re-registration does not hit 'currently in use'.
# Runs via Active Setup at logon, BEFORE Explorer starts, so these are usually not even running yet
# (killing them is a harmless no-op then). CRITICAL: do NOT kill logon-infrastructure processes
# (sihost, taskhostw, RuntimeBroker, backgroundTaskHost, ApplicationFrameHost) — during the Active
# Setup logon phase those belong to the session that is being set up, and killing them tears down the
# logon and terminates THIS script mid-run (observed: User repair log cut off with no summary).
$explorerRunning = [bool](Get-Process explorer -ErrorAction SilentlyContinue)
if ($UserMode -and -not $explorerRunning) {
  $processesToClose = @(
    'SearchHost', 'StartMenuExperienceHost', 'ShellExperienceHost', 'TextInputHost',
    'Widgets', 'WidgetService', 'PhoneExperienceHost', 'YourPhone', 'CrossDeviceResume',
    'WindowsTerminal', 'DuckDuckGo'
  )
  foreach ($processName in $processesToClose) {
    try { Stop-Process -Name $processName -Force -ErrorAction SilentlyContinue } catch {}
  }
  Start-Sleep -Seconds 2
}
# Build the manifest list in PRIORITY ORDER and dedupe while preserving that order.
# Sort-Object -Unique (the old approach) sorted alphabetically by full path, which put
# 'C:\Program Files\WindowsApps\...' BEFORE 'C:\Windows\SystemApps\...'. The script could die part-way
# through the big WindowsApps framework set (e.g. on a WindowsAppRuntime re-register) and NEVER reach
# SystemApps — leaving exactly the apps that throw the visible first-boot errors (CrossDeviceResume,
# SearchHost, StartMenu, ShellExperienceHost) unrepaired. So: SystemApps FIRST, frameworks LAST.
$manifestPaths = New-Object System.Collections.Generic.List[string]
$seenManifests = New-Object 'System.Collections.Generic.HashSet[string]'([System.StringComparer]::OrdinalIgnoreCase)
function Add-RepairManifest($p) {
  if ($p -and (Test-Path -LiteralPath $p) -and $seenManifests.Add($p)) { $manifestPaths.Add($p) | Out-Null }
}
# PRIORITY 1: SystemApps — the shell/system apps that produce the visible first-boot error dialogs.
$sysAppsRoot = Join-Path $env:windir 'SystemApps'
if (Test-Path -LiteralPath $sysAppsRoot) {
  Get-ChildItem -LiteralPath $sysAppsRoot -Filter AppxManifest.xml -Recurse -Force -ErrorAction SilentlyContinue | ForEach-Object { Add-RepairManifest $_.FullName }
}
# PRIORITY 2: registered packages for this user (or all users in system mode).
try {
  $packages = if ($UserMode) { Get-AppxPackage -ErrorAction SilentlyContinue } else { Get-AppxPackage -AllUsers -ErrorAction SilentlyContinue }
  $packages | ForEach-Object {
    # Guard null/empty InstallLocation (partially uninstalled package) — Join-Path would throw.
    if ($_.InstallLocation) { Add-RepairManifest (Join-Path $_.InstallLocation 'AppxManifest.xml') }
  }
} catch {
  Add-Content -Path $logPath -Value ""[$modeName] Get-AppxPackage warning: $($_.Exception.Message)""
}
# PRIORITY 3 (LAST): WindowsApps store packages — the big framework/runtime set most likely to abort
# the host when re-registered. By the time we get here the user-visible apps are already done.
$winAppsRoot = Join-Path $env:ProgramFiles 'WindowsApps'
if (Test-Path -LiteralPath $winAppsRoot) {
  Get-ChildItem -LiteralPath $winAppsRoot -Filter AppxManifest.xml -Recurse -Force -ErrorAction SilentlyContinue | ForEach-Object { Add-RepairManifest $_.FullName }
}
$uniqueManifests = $manifestPaths
$ok = 0
$failed = 0
$skippedHigher = 0
$busy = 0
$warnAppContainer = 0
foreach ($manifest in $uniqueManifests) {
  $retries = 0
  $done = $false
  while (-not $done -and $retries -le 2) {
    try {
      # -ForceTargetApplicationShutdown forces Windows to close running instances before re-registering
      Add-AppxPackage -DisableDevelopmentMode -Register $manifest -ForceTargetApplicationShutdown -ErrorAction Stop
      $ok++
      $done = $true
    } catch {
      $errorText = $_.Exception.ToString()
      if ($errorText -match '0x80073D06|higher version') {
        $skippedHigher++
        Add-Content -Path $logPath -Value ""[$modeName] SKIP higher version: $manifest""
        $done = $true
      } elseif ($errorText -match '0x80073CF6|AppContainer|0x80070005') {
        # AppContainer/registration broken on the clone. First try the clean repair: remove the broken
        # registration and re-register fresh from the manifest.
        $pkgFull = Split-Path (Split-Path $manifest -Parent) -Leaf
        try {
          Get-AppxPackage | Where-Object { $_.PackageFullName -eq $pkgFull } | Remove-AppxPackage -ErrorAction SilentlyContinue
          Add-AppxPackage -DisableDevelopmentMode -Register $manifest -ForceTargetApplicationShutdown -ErrorAction Stop
          $ok++
          Add-Content -Path $logPath -Value ""[$modeName] RECOVERED AppContainer via remove+reregister: $manifest""
          $done = $true
        } catch {
          # Still unrepairable. These are non-essential apps (OEM bloat, optional store apps) whose
          # security container is corrupted by the clone in a way registration cannot fix. Leaving them
          # makes Windows throw a startup error dialog every boot, so REMOVE them — a removed app cannot
          # error. Try current-user removal; in system mode (-AllUsers) it clears them for everyone.
          $removed = $false
          try {
            if ($UserMode) {
              Get-AppxPackage | Where-Object { $_.PackageFullName -eq $pkgFull } | Remove-AppxPackage -ErrorAction SilentlyContinue
            } else {
              Get-AppxPackage -AllUsers | Where-Object { $_.PackageFullName -eq $pkgFull } | Remove-AppxPackage -AllUsers -ErrorAction SilentlyContinue
            }
            $removed = $true
          } catch {}
          $warnAppContainer++
          if ($removed) {
            Add-Content -Path $logPath -Value ""[$modeName] REMOVED unrepairable broken app (stops its error dialog): $pkgFull""
          } else {
            Add-Content -Path $logPath -Value ""[$modeName] WARN AppContainer broken (reinstall app manually): $manifest""
          }
          $done = $true
        }
      } elseif ($errorText -match '0x80073D02|currently in use|need to be closed') {
        $retries++
        if ($retries -le 2) {
          Start-Sleep -Seconds 4
        } else {
          $busy++
          Add-Content -Path $logPath -Value ""[$modeName] BUSY after retries, will retry next logon: $manifest :: $($_.Exception.Message)""
          $done = $true
        }
      } else {
        $failed++
        Add-Content -Path $logPath -Value ""[$modeName] FAILED: $manifest :: $($_.Exception.Message)""
        $done = $true
      }
    }
  }
}
# Neutralize non-essential apps that crash on a clone with 'parameter is incorrect' / unknown exception
# (their host/AppContainer state breaks and re-registration does NOT heal it). Removing/blocking them is
# the only thing that stops their recurring first-boot error dialogs. All are optional (phone link,
# cross-device resume, OEM assistant, 3rd-party browser) so removal loses nothing important.
$junkApps = @('Microsoft.YourPhone','MicrosoftWindows.CrossDevice','B9ECED6F.ASUSPCAssistant','DuckDuckGo.DesktopBrowser')
foreach ($j in $junkApps) {
  try {
    if ($UserMode) { Get-AppxPackage -Name $j -ErrorAction SilentlyContinue | Remove-AppxPackage -ErrorAction SilentlyContinue }
    else { Get-AppxPackage -AllUsers -Name $j -ErrorAction SilentlyContinue | Remove-AppxPackage -AllUsers -ErrorAction SilentlyContinue }
  } catch {}
}
if ($UserMode) {
  # Stop the PrintScreen hotkey from invoking the (clone-broken) ms-screenclip handler.
  try { & ""$env:SystemRoot\System32\reg.exe"" add ""HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced"" /v PrintScreenKeyForSnippingEnabled /t REG_DWORD /d 0 /f | Out-Null } catch {}
} else {
  # System (elevated) mode: hard-block the launchers that crash, disable cross-device, hide crash dialogs.
  try {
    $ifeo = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options'
    foreach ($exe in @('CrossDeviceResume.exe','PhoneExperienceHost.exe')) {
      $k = Join-Path $ifeo $exe
      New-Item -Path $k -Force | Out-Null
      Set-ItemProperty -Path $k -Name Debugger -Value 'C:\Windows\System32\systray.exe' -Force
    }
    & ""$env:SystemRoot\System32\reg.exe"" add ""HKLM\SOFTWARE\Policies\Microsoft\Windows\System"" /v EnableCdp /t REG_DWORD /d 0 /f | Out-Null
    & ""$env:SystemRoot\System32\reg.exe"" add ""HKLM\SOFTWARE\Microsoft\Windows\Windows Error Reporting"" /v DontShowUI /t REG_DWORD /d 1 /f | Out-Null
  } catch {}
}
# Restart shell host processes so they pick up the newly-registered packages.
# Only safe in shell-replacement mode (Explorer not yet running).
# In a live session (HKCU RunOnce) this causes taskbar flicker — skip it; the processes
# will pick up the registration automatically on next Explorer restart or reboot.
if (-not $explorerRunning) {
  try {
    Stop-Process -Name SearchHost,StartMenuExperienceHost,ShellExperienceHost -Force -ErrorAction SilentlyContinue
  } catch {}
}
Add-Content -Path $logPath -Value ""[$modeName] Registered: $ok; skipped-higher: $skippedHigher; appcontainer-warn: $warnAppContainer; busy: $busy; failed: $failed; finished: $(Get-Date -Format o)""
if ($failed -eq 0) {
  # 'busy' packages are frameworks already in use (a working higher version is registered); they do NOT
  # block completion. Only a hard 'failed' does. This prevents the repair from never finishing just
  # because VCLibs/WinAppRuntime were in use during a live session.
  New-Item -ItemType File -Force -Path $donePath | Out-Null
  if (Test-Path $startupCmd) { Remove-Item -LiteralPath $startupCmd -Force -ErrorAction SilentlyContinue }
  if (Test-Path $startupVbs) { Remove-Item -LiteralPath $startupVbs -Force -ErrorAction SilentlyContinue }
  # Repair finished. Re-enable the antivirus we disabled on the clone (redundant with the boot service's
  # guaranteed restore) using the NON-INTERACTIVE script so it can never hang on a prompt. SYSTEM mode only.
  if (-not $UserMode) {
    $reenable = Join-Path $repairRoot 'Restore-Antivirus-Auto.cmd'
    if (Test-Path $reenable) {
      try { & ""$env:SystemRoot\System32\cmd.exe"" /c ""$reenable"" | Out-Null } catch {}
      Add-Content -Path $logPath -Value ""[$modeName] Antivirus re-enabled after repair (reboot to activate).""
    }
  }
} else {
  Add-Content -Path $logPath -Value ""[$modeName] Repair will run again on next logon because some packages failed.""
}
";
			string setupScreenPath = Path.Combine(repairFolder, "DriveForgeSetupScreen.ps1");
			string setupScreen = @"param([switch]$UserMode)
$repairRoot = Join-Path $env:ProgramData 'DriveForge'
$modeTag = if ($UserMode) { 'User-' + ($env:USERNAME -replace '[\\/:*?""<>|]','_') } else { 'System' }
$donePath = Join-Path $repairRoot ('DriveForgeSetupScreen.' + $modeTag + '.done')
$repairScript = Join-Path $repairRoot 'FirstBootAppRepair.ps1'

# Detect shell-replacement mode: we are the Windows Shell (Explorer not yet running)
$isShellMode = -not (Get-Process explorer -ErrorAction SilentlyContinue)
if ($isShellMode) {
    # Delete Shell override immediately so it does not loop on next boot
    try { Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows NT\CurrentVersion\Winlogon' -Name Shell -ErrorAction SilentlyContinue } catch {}
}
# Determine which done file governs early exit.
# Shell mode MUST check the User done file, not $donePath (System.done).
# Reason: RunOnce on boot 1 already creates DriveForgeSetupScreen.System.done.
# If shell mode checked that same file it would exit immediately on boot 2 without
# ever running user-mode repair (Get-AppxPackage per-user). The User done file is
# only created after shell mode itself has completed user repair.
$earlyExitDone = if ($isShellMode) {
    Join-Path $repairRoot ('DriveForgeSetupScreen.User-' + ($env:USERNAME -replace '[\\/:*?""<>|]','_') + '.done')
} else {
    $donePath
}
if ((Test-Path $earlyExitDone) -or -not (Test-Path $repairScript)) {
    # Remove the Startup-folder fallback shortcuts — they are no longer needed once repair is done.
    # The repair script removes them from its own cleanup path, but only when all packages succeed.
    # If some were busy on first run (boot 2 shell mode), the shortcuts would remain and run every
    # boot forever. Removing them here ensures they are cleaned up on the first subsequent logon.
    try {
        $startupVbsPath = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Startup\DriveForge First Boot App Repair.vbs'
        $startupCmdPath = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Startup\DriveForge First Boot App Repair.cmd'
        Remove-Item -LiteralPath $startupVbsPath -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $startupCmdPath -Force -ErrorAction SilentlyContinue
    } catch {}
    if ($isShellMode) { Start-Process explorer.exe }
    exit 0
}
# First-run RunOnce path: set Shell for the NEXT login so repair runs before Explorer on boot 2+.
# This is set at runtime (not in the offline hive), which avoids static AV Winlogon\Shell triggers.
# The condition excludes shell mode (already running as Shell — don't re-set it).
# -UserMode is NOT excluded: HKCU\RunOnce fires with -UserMode for secondary users; they also
# need the Shell set so their per-session repair runs before Explorer on the next boot.
if (-not $isShellMode) {
    $selfCmd = 'powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File C:\ProgramData\DriveForge\DriveForgeSetupScreen.ps1 -UserMode'
    try { Set-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows NT\CurrentVersion\Winlogon' -Name Shell -Value $selfCmd -Force -ErrorAction SilentlyContinue } catch {}
}
try {
  Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase
  [xml]$xaml = @'
<Window xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation""
        WindowStyle=""None"" WindowState=""Maximized"" Background=""#0a0e1a""
        ShowInTaskbar=""False"" Topmost=""True"">
  <Grid>
    <StackPanel VerticalAlignment=""Center"" HorizontalAlignment=""Center"" Width=""500"">
      <TextBlock Text=""DriveForge"" FontSize=""20"" FontWeight=""Light""
                 Foreground=""#4fc3f7"" HorizontalAlignment=""Center"" Margin=""0,0,0,4""/>
      <TextBlock Name=""Title"" Text=""Preparing your Windows installation""
                 FontSize=""17"" FontWeight=""SemiBold"" Foreground=""#e3f2fd""
                 HorizontalAlignment=""Center"" Margin=""0,0,0,4"" TextWrapping=""Wrap"" TextAlignment=""Center""/>
      <TextBlock Name=""Sub"" Text=""Registering system apps and restoring shortcuts - this may take a minute...""
                 FontSize=""12"" Foreground=""#6e8a99"" HorizontalAlignment=""Center""
                 Margin=""0,0,0,28"" TextWrapping=""Wrap"" TextAlignment=""Center""/>
      <ProgressBar Name=""Bar"" IsIndeterminate=""True"" Height=""4"" BorderThickness=""0""
                   Foreground=""#4fc3f7"" Background=""#1a2a3a""/>
      <TextBlock Name=""Detail"" Text=""Starting..."" FontSize=""10"" Foreground=""#3d5566""
                 HorizontalAlignment=""Center"" Margin=""0,10,0,0"" TextWrapping=""Wrap"" TextAlignment=""Center""/>
    </StackPanel>
  </Grid>
</Window>
'@
  $window = [System.Windows.Markup.XamlReader]::Load([System.Xml.XmlNodeReader]::new($xaml))
  $titleBlock = $window.FindName('Title')
  $subBlock    = $window.FindName('Sub')
  $detailBlock = $window.FindName('Detail')
  $bar         = $window.FindName('Bar')
  $dispatcher  = $window.Dispatcher
  $sync = [hashtable]::Synchronized(@{ Done = $false; Detail = 'Starting...' })
  $th = [System.Threading.Thread]::new([System.Threading.ThreadStart]{
    try {
      $sync.Detail = 'Registering system apps...'
      if ($isShellMode) {
        # Shell-replacement: run both system and user repair before Explorer starts.
        # Skip system repair only if it FULLY SUCCEEDED — use FirstBootAppRepair.System.done,
        # NOT DriveForgeRepairSvc.done (the service creates that file unconditionally on first
        # run, even when some packages failed; using it here would silently skip a retry when
        # the service run had busy/failed packages).
        $repairSystemDone = Join-Path $repairRoot 'FirstBootAppRepair.System.done'
        if (-not (Test-Path $repairSystemDone)) {
          $sync.Detail = 'Registering system apps...'
          & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $repairScript
        }
        $sync.Detail = 'Configuring user apps...'
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $repairScript -UserMode
        # Mark user done so RunOnce safety-net skips
        $userDone = Join-Path $repairRoot ('DriveForgeSetupScreen.User-' + ($env:USERNAME -replace '[\\/:*?""<>|]','_') + '.done')
        New-Item -ItemType File -Force -Path $userDone | Out-Null
      } else {
        $args2 = if ($UserMode) { @('-UserMode') } else { @() }
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $repairScript @args2
      }
      $sync.Detail = 'Done.'
    } catch { $sync.Detail = ""Warning: $($_.Exception.Message)"" }
    $sync.Done = $true
    $dispatcher.Invoke([System.Action]{
      $bar.IsIndeterminate = $false
      $bar.Value = 100
      $titleBlock.Text = 'Your Windows installation is ready.'
      $subBlock.Text = if ($isShellMode) { 'Starting Windows...' } else { 'All system apps have been configured successfully.' }
    })
    Start-Sleep -Milliseconds 1200
    $dispatcher.Invoke([System.Action]{ $window.Close() })
  })
  $th.IsBackground = $true
  $th.Start()
  $timer = New-Object System.Windows.Threading.DispatcherTimer
  $timer.Interval = [TimeSpan]::FromMilliseconds(600)
  $timer.Add_Tick({ $detailBlock.Text = $sync.Detail; if ($sync.Done) { $timer.Stop() } })
  $timer.Start()
  $window.ShowDialog() | Out-Null
} catch {
  # WPF not available - fall back to silent repair
  if ($isShellMode) {
    $repairSystemDone = Join-Path $repairRoot 'FirstBootAppRepair.System.done'
    if (-not (Test-Path $repairSystemDone)) {
      & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $repairScript
    }
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $repairScript -UserMode
    $userDone = Join-Path $repairRoot ('DriveForgeSetupScreen.User-' + ($env:USERNAME -replace '[\\/:*?""<>|]','_') + '.done')
    New-Item -ItemType File -Force -Path $userDone | Out-Null
  } else {
    $args2 = if ($UserMode) { @('-UserMode') } else { @() }
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $repairScript @args2
  }
}
New-Item -ItemType File -Force -Path $donePath | Out-Null
if ($isShellMode) { Start-Process explorer.exe }
";
			// VBS wrapper: call the setup screen (shows UI + repair), not the repair script directly
			string vbs = "Set shell = CreateObject(\"WScript.Shell\")\r\nsetupScreen = shell.ExpandEnvironmentStrings(\"%ProgramData%\\DriveForge\\DriveForgeSetupScreen.ps1\")\r\nshell.Run \"powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"\"\" & setupScreen & \"\"\" -UserMode\", 0, False\r\n";
			// Service script: runs as SYSTEM at boot (delayed auto-start), before any user logs in.
			// Handles system-level AppX re-registration silently. Self-deletes on first run.
			string svcScriptPath = Path.Combine(repairFolder, "DriveForgeRepairSvc.ps1");
			string svcScript = @"# DriveForgeRepairSvc.ps1 - launched by the Service Control Manager as SYSTEM at boot.
# IMPORTANT: powershell.exe is NOT a real service, so SCM terminates this process once
# ServicesPipeTimeout elapses (it never reports SERVICE_RUNNING). The OLD design ran the long
# AppX repair INLINE here, so SCM frequently killed it before it finished — which is why the
# system repair never completed on cloned drives. A dedicated compiled portability service avoids this
# by being a real service; we get the same reliability by NOT doing the work inline: we self-delete the
# service and spawn the repair as a DETACHED background process that keeps running as SYSTEM after
# SCM tears down this short-lived service shell.
$repairRoot = 'C:\ProgramData\DriveForge'
$svcDone   = Join-Path $repairRoot 'DriveForgeRepairSvc.done'
$repairScript = Join-Path $repairRoot 'FirstBootAppRepair.ps1'
try { & ""$env:SystemRoot\System32\sc.exe"" delete DriveForgeRepairSvc 2>$null | Out-Null } catch {}
New-Item -ItemType File -Force -Path $svcDone -ErrorAction SilentlyContinue | Out-Null
# Re-enable the third-party antivirus we temporarily disabled on this clone. Done HERE, as SYSTEM,
# guaranteed at first boot and INDEPENDENTLY of the AppX repair result, so protection is never left off
# (even if the repair fails or only the per-user pass runs). Changing a service's Start value takes effect
# on the next reboot - it does not start the service now, so it does not interfere with this boot's repair.
$avRestore = Join-Path $repairRoot 'Restore-Antivirus-Auto.cmd'
$avDone    = Join-Path $repairRoot 'RestoreAntivirus.done'
$avLog     = Join-Path $repairRoot 'DriveForge-antivirus.log'
if ((Test-Path $avRestore) -and -not (Test-Path $avDone)) {
    try {
        & ""$env:SystemRoot\System32\cmd.exe"" /c ""$avRestore"" | Out-Null
        New-Item -ItemType File -Force -Path $avDone -ErrorAction SilentlyContinue | Out-Null
        Add-Content -Path $avLog -Value ""[Service] Antivirus re-enabled (reboot to activate protection): $(Get-Date -Format o)""
    } catch {
        Add-Content -Path $avLog -Value ""[Service] Antivirus re-enable failed: $($_.Exception.Message)""
    }
}
if (-not (Test-Path $repairScript)) { exit 0 }
# Spawn the real system-level AppX repair detached. It is its own process (not tied to this
# service's lifetime), so SCM terminating the service does not kill it. FirstBootAppRepair.ps1
# starts AppXSvc/ClipSVC/StateRepository itself, so no inline wait is needed here.
try {
    Start-Process -FilePath 'powershell.exe' -WindowStyle Hidden -ArgumentList @(
        '-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',('""' + $repairScript + '""')
    )
} catch {}
exit 0
";
			File.WriteAllText(scriptPath, script, Encoding.UTF8);
			File.WriteAllText(svcScriptPath, svcScript, Encoding.UTF8);
			// Do NOT drop the Winlogon\Shell setup screen or the hidden Startup VBS: replacing the user
			// shell and adding a hidden startup script are intrusive autostart techniques that security
			// software reasonably treats as suspicious and may quarantine. Per-user repair now runs
			// via the standard Active Setup mechanism (see ApplySoftwarePortableSettingsAsync).
			// Proactively delete any artifacts an older build may have written to this clone.
			TryDeleteFile(cmdPath);
			TryDeleteFile(vbsPath);
			TryDeleteFile(setupScreenPath);
			_ = setupScreen; _ = vbs; // intentionally NOT written to disk (replaced by Active Setup); retained for reference
			return "FIRST BOOT APPX REPAIR: scripts created (repair + service). Per-user repair via Active Setup; no Winlogon\\Shell screen or Startup VBS.";
		}
		catch (Exception ex)
		{
			return "FIRST BOOT APPX REPAIR: FAILED - " + ex.Message;
		}
	}

	private Task<string> ApplyUserProfileRunOnceAppRepairAsync(string windowsFolder)
	{
		// Per-user first-boot repair is now armed by a single Active Setup entry written to the SOFTWARE
		// hive (see ApplySoftwarePortableSettingsAsync). Active Setup is evaluated by Windows against
		// every user profile automatically at first interactive logon, so there is no longer any need to
		// load each NTUSER.DAT offline and write a per-user RunOnce. That old approach was both flaky
		// (the per-user hive frequently failed to unload, discarding the edit) and relied on the
		// Winlogon\Shell setup screen that security software may quarantine. Kept as a no-op for call-site stability.
		_ = windowsFolder;
		return Task.FromResult("USER APPX REPAIR: handled by Active Setup (covers all existing and future user profiles automatically).");
	}

	// Builds the full report TEXT with no disk I/O (used for the in-app view on every run). Pass persisted=false and
	// null report-folder/script-path when nothing has been (or will be) written to disk, e.g. a clean success.
	private string BuildFullRootUsbCloneReportText(DiskItem targetDisk, bool persisted, string? reportRoot, string? diskpartScriptPath, char shadowLetter, string sourceRoot, string realRoot, string realWindowsFolder, char bootLetter, char windowsLetter, bool diskpartOk, bool copyOk, bool registryOk, bool bcdbootOk, bool bcdStoreOk, bool bootx64Ok, bool loaderPathOk, NtfsCopyTestResult? copyResult, string diskpartOutput, string registryOutput, string bcdbootOutput, string bcdEnumOutput, bool verifyRan, long verifyVerifiedFiles, long verifyVerifiedBytes, long verifyMismatches, long verifyUnverifiable, List<string> verifySamples, List<string> verifyUnverifiableSamples, bool unattendWritten, bool overallOk)
	{
		bool verifyOk = !verifyRan || verifyMismatches == 0;
		// The CALLER's verdict, not a second opinion computed from a shorter list. This method used to weigh only
		// its own eight checks and omit five the caller weighs - a BitLocker request that failed, a raw copy that
		// dropped files, regions zero-filled because the source could not be read, a user Stop, an internal stop -
		// so a clone the app had just told the user "needs review" was written to the Desktop as "Result: pass".
		// The report outlives the dialog, so it is the one that must not be wrong.
		bool ok = overallOk && diskpartOk && copyOk && registryOk && bcdbootOk && bcdStoreOk && bootx64Ok && loaderPathOk && verifyOk;
		bool windowsOk = File.Exists(Path.Combine(realWindowsFolder, "System32", "winload.efi")) && File.Exists(Path.Combine(realWindowsFolder, "System32", "config", "SYSTEM"));
		bool programFilesOk = Directory.Exists(Path.Combine(realRoot, "Program Files"));
		bool programDataOk = Directory.Exists(Path.Combine(realRoot, "ProgramData"));
		bool usersOk = Directory.Exists(Path.Combine(realRoot, "Users"));
		StringBuilder report = new StringBuilder();
		report.AppendLine("DriveForge - Faithful Full Clone (Clone this PC)");
		report.AppendLine("==================================================");
		report.AppendLine();
		report.AppendLine("Mode: faithful full clone of the current Windows. The selected target disk was formatted. The entire Windows root is cloned from a VSS snapshot with a WIM image apply, which preserves apps, ACLs, hardlinks and the AppX state (so no first-boot app repair is needed), excluding volatile cache/temp/pagefile data.");
		report.AppendLine("Target disk: Disk " + targetDisk.Number + " - " + targetDisk.FriendlyName + " - " + FormatBytes(targetDisk.Size));
		report.AppendLine("Report folder: " + (persisted ? reportRoot : "(not saved — this clone completed successfully; a report is only saved to disk when something needs review)"));
		report.AppendLine("DiskPart script that was executed: " + (persisted ? diskpartScriptPath : "(not saved — see the DiskPart output below)"));
		report.AppendLine("VSS snapshot mapped as: " + shadowLetter + ":");
		report.AppendLine("Source root: " + sourceRoot);
		report.AppendLine("EFI partition letter: " + bootLetter + ":");
		report.AppendLine("Windows partition letter: " + windowsLetter + ":");
		report.AppendLine("Real root: " + realRoot);
		report.AppendLine("Real Windows folder: " + realWindowsFolder);
		report.AppendLine();
		report.AppendLine("Result: " + (ok ? "pass" : "needs review"));
		report.AppendLine("- DiskPart real layout: " + (diskpartOk ? "OK" : "FAILED"));
		report.AppendLine("- Full root copied: " + (copyOk ? "OK" : "FAILED"));
		report.AppendLine("- Windows boot files and SYSTEM hive present: " + (windowsOk ? "OK" : "FAILED"));
		report.AppendLine("- Program Files present: " + (programFilesOk ? "OK" : "FAILED"));
		report.AppendLine("- ProgramData present: " + (programDataOk ? "OK" : "FAILED"));
		report.AppendLine("- Users present: " + (usersOk ? "OK" : "FAILED"));
		report.AppendLine("- Portable registry settings applied: " + (registryOk ? "OK" : "FAILED"));
		report.AppendLine("- bcdboot executed: " + (bcdbootOk ? "OK" : "FAILED"));
		report.AppendLine("- BCD store created: " + (bcdStoreOk ? "OK" : "FAILED"));
		report.AppendLine("- EFI fallback bootx64.efi created: " + (bootx64Ok ? "OK" : "FAILED"));
		report.AppendLine("- BCD loader points to \\Windows on the new Windows partition: " + (loaderPathOk ? "OK" : "FAILED"));
		report.AppendLine("- Dual BIOS + UEFI boot files written (bcdboot /f ALL): " + (bcdbootOk ? "OK" : "FAILED"));
		report.AppendLine("- First-boot answer file (unattend.xml) written: " + (unattendWritten ? "OK" : "NOT WRITTEN"));
		report.AppendLine("- Cloned data content verified against source: " + (!verifyRan ? "NOT RUN" : (verifyMismatches == 0 ? "OK" : "MISMATCHES (" + verifyMismatches.ToString("N0") + ")")));
		if (verifyRan && verifyUnverifiable > 0)
		{
			report.AppendLine("- Protected source files that could not be re-read for verification: " + verifyUnverifiable.ToString("N0") + " (not errors — copied correctly by the image engine)");
		}
		report.AppendLine();
		report.AppendLine("Boot compatibility");
		report.AppendLine("- Layout: MBR with an active FAT32 boot partition + NTFS Windows partition.");
		report.AppendLine("- bcdboot /f ALL writes both the BIOS (bootmgr) and UEFI boot files, so the stick boots on legacy-BIOS PCs and on UEFI PCs.");
		report.AppendLine("- UEFI removable fallback \\EFI\\Boot\\bootx64.efi: " + (bootx64Ok ? "present (UEFI-boots on any PC)" : "MISSING"));
		report.AppendLine();
		report.AppendLine("First-boot configuration (unattend.xml)");
		if (unattendWritten)
		{
			report.AppendLine("- Written to \\Windows\\Panther\\unattend.xml (and Sysprep if present).");
			report.AppendLine("- specialize: SanPolicy=4 (keep host disks offline); PersistAllDeviceInstalls + DoNotCleanUpNonPresentDevices (keep drivers when moving between PCs).");
			report.AppendLine("- oobeSystem: skip EULA / OEM / online-account / wireless screens if OOBE ever runs.");
		}
		else
		{
			report.AppendLine("- Could not be written. The offline registry edits still apply the portable settings.");
		}
		report.AppendLine();
		report.AppendLine("Copy result");
		if (copyResult == null)
		{
			// The WIM image-apply engines (wimlib pipe, or DISM capture + wimlib apply) don't emit the legacy
			// per-file copy counters; the structural checks above (winload.efi, SYSTEM hive, Program Files, Users…)
			// are what confirm a complete Windows root.
			report.AppendLine(copyOk
				? "- Windows was cloned by the WIM image-apply engine; the checks above confirm a complete Windows root (per-file counters are only collected by the legacy file-copy engine)."
				: "(copy did not start)");
		}
		else
		{
			report.AppendLine("- Copied files: " + copyResult.Files.ToString("N0"));
			report.AppendLine("- Copied directories: " + copyResult.Directories.ToString("N0"));
			report.AppendLine("- Copied data: " + FormatBytes(copyResult.Bytes));
			report.AppendLine("- Excluded volatile/reparse items: " + copyResult.Skipped.ToString("N0"));
			report.AppendLine("- Reparse points copied as links: " + copyResult.ReparseCopied.ToString("N0"));
			report.AppendLine("- Reparse points skipped: " + copyResult.ReparseSkipped.ToString("N0"));
			report.AppendLine("- Backup fallback copied: " + copyResult.BackupFallbackCopied.ToString("N0"));
			report.AppendLine("- Copy errors: " + copyResult.Errors.ToString("N0"));
			if (copyResult.SampleRecoveries.Count > 0)
			{
				report.AppendLine();
				report.AppendLine("Sample backup-mode recoveries");
				foreach (string recovery in copyResult.SampleRecoveries.Take(30))
				{
					report.AppendLine("- " + recovery);
				}
			}
			if (copyResult.SampleErrors.Count > 0)
			{
				report.AppendLine();
				report.AppendLine("Sample copy errors");
				foreach (string error in copyResult.SampleErrors.Take(30))
				{
					report.AppendLine("- " + error);
				}
			}
			if (copyResult.SampleWarnings.Count > 0)
			{
				report.AppendLine();
				report.AppendLine("Sample warnings");
				foreach (string warning in copyResult.SampleWarnings.Take(30))
				{
					report.AppendLine("- " + warning);
				}
			}
		}
		report.AppendLine();
		report.AppendLine("Content verification");
		if (!verifyRan)
		{
			report.AppendLine("- Verification did not run or was interrupted before completing.");
		}
		else
		{
			// What the verifier ACTUALLY does. It checked every file for presence and size, and byte-compared the
			// boot-critical ones plus a rotating 1-in-N sample of the rest (ContentVerifySampleEvery). The old
			// wording promised a byte-compare of every file, and the verdict below then claimed no silent
			// corruption exists - a guarantee a size check cannot give.
			report.AppendLine("- Method: every file on the USB was re-read and checked for presence and exact size against the VSS snapshot.");
			report.AppendLine("- Byte-for-byte comparison: boot-critical files, plus 1 file in " + ContentVerifySampleEvery + " of the rest.");
			report.AppendLine("- Of those compared: files <= 64 MB in full; larger files on their first/middle/last 4 MB.");
			report.AppendLine("- Files verified OK: " + verifyVerifiedFiles.ToString("N0"));
			report.AppendLine("- Data verified OK: " + FormatBytes(verifyVerifiedBytes));
			report.AppendLine("- Mismatches: " + verifyMismatches.ToString("N0"));
			report.AppendLine("- Unverifiable protected source files: " + verifyUnverifiable.ToString("N0"));
			if (verifyMismatches == 0)
			{
				report.AppendLine("- Result: no differences found. Every file is present at the right size, and none of the files that were byte-compared differ from the source.");
			}
			else
			{
				report.AppendLine("- Result: some files differ from the source. The USB may have bad sectors or the");
				report.AppendLine("  files changed on disk during the clone. Re-run the clone to fix the listed files.");
				if (verifySamples.Count > 0)
				{
					report.AppendLine();
					report.AppendLine("Sample content mismatches");
					foreach (string sample in verifySamples.Take(30))
					{
						report.AppendLine("- " + sample);
					}
				}
			}
			if (verifyUnverifiable > 0)
			{
				report.AppendLine();
				report.AppendLine("Unverifiable protected files (NOT errors — captured correctly by the image engine, but");
				report.AppendLine("the verifier cannot re-read them without backup privilege: DPAPI, Windows Hello NGC,");
				report.AppendLine("Offline Files cache (CSC), UWP app state):");
				foreach (string sample in verifyUnverifiableSamples.Take(15))
				{
					report.AppendLine("- " + sample);
				}
			}
		}
		report.AppendLine();
		report.AppendLine("Root clone exclusions");
		report.AppendLine("- Excludes pagefile.sys, hiberfil.sys, swapfile.sys, MEMORY.DMP, Recycle Bin, System Volume Information, Windows temp/log/download/prefetch caches, browser caches, and common user temp folders.");
		report.AppendLine("- These files are intentionally not cloned because Windows can recreate them and they slow or destabilize live cloning.");
		report.AppendLine();
		report.AppendLine("DiskPart output");
		report.AppendLine(string.IsNullOrWhiteSpace(diskpartOutput) ? "(no output)" : diskpartOutput.Trim());
		report.AppendLine();
		report.AppendLine("Registry output");
		report.AppendLine(string.IsNullOrWhiteSpace(registryOutput) ? "(no output)" : registryOutput.Trim());
		report.AppendLine();
		report.AppendLine("Bcdboot output");
		report.AppendLine(string.IsNullOrWhiteSpace(bcdbootOutput) ? "(no output)" : FilterBcdbootOutput(bcdbootOutput));
		report.AppendLine();
		report.AppendLine("BCD enum output");
		report.AppendLine(string.IsNullOrWhiteSpace(bcdEnumOutput) ? "(BCD enum skipped or empty)" : bcdEnumOutput.Trim());
		report.AppendLine();
		report.AppendLine("Next steps");
		report.AppendLine("1. If this report says pass, the clone is ready - boot the selected drive.");
		report.AppendLine("2. On a different PC, set the BIOS/UEFI to boot from the USB/SSD.");
		report.AppendLine("3. The first boot may take a few minutes while Windows settles drivers for the new hardware.");
		return report.ToString();
	}

	// Persists the report to disk — ONLY called when the clone needs review (failed/incomplete), so a clean success
	// never creates a Desktop folder or report file. Copies the diskpart script (staged in TEMP) into the report
	// folder for the same audit trail the report used to keep inline.
	private string WriteFullRootUsbCloneReport(DiskItem targetDisk, string reportRoot, string diskpartPath, char shadowLetter, string sourceRoot, string realRoot, string realWindowsFolder, char bootLetter, char windowsLetter, bool diskpartOk, bool copyOk, bool registryOk, bool bcdbootOk, bool bcdStoreOk, bool bootx64Ok, bool loaderPathOk, NtfsCopyTestResult? copyResult, string diskpartOutput, string registryOutput, string bcdbootOutput, string bcdEnumOutput, bool verifyRan, long verifyVerifiedFiles, long verifyVerifiedBytes, long verifyMismatches, long verifyUnverifiable, List<string> verifySamples, List<string> verifyUnverifiableSamples, bool unattendWritten, bool overallOk)
	{
		Directory.CreateDirectory(reportRoot);
		string persistedScriptPath = Path.Combine(reportRoot, "01-real-usb-layout-diskpart-ran.txt");
		try { File.Copy(diskpartPath, persistedScriptPath, true); } catch { }
		string text = BuildFullRootUsbCloneReportText(targetDisk, persisted: true, reportRoot, persistedScriptPath, shadowLetter, sourceRoot, realRoot, realWindowsFolder, bootLetter, windowsLetter, diskpartOk, copyOk, registryOk, bcdbootOk, bcdStoreOk, bootx64Ok, loaderPathOk, copyResult, diskpartOutput, registryOutput, bcdbootOutput, bcdEnumOutput, verifyRan, verifyVerifiedFiles, verifyVerifiedBytes, verifyMismatches, verifyUnverifiable, verifySamples, verifyUnverifiableSamples, unattendWritten, overallOk);
		string reportPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "DriveForge-NTFS-FullRootClone-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt");
		File.WriteAllText(reportPath, text, Encoding.UTF8);
		return reportPath;
	}

	// The source PC's internal disks, as device ids, from a listing of "TARGET|<number of the clone's disk>" followed
	// by "<number>|<bus type>|<device id>" per disk. Only the buses an internal disk sits on are accepted, never the
	// clone's own disk, and nothing at all when that disk is unknown: marking the wrong one is worse than none.
	private static List<string> HostInternalDiskIds(string listing)
	{
		var ids = new List<string>();
		List<string> lines = listing.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
		string? targetLine = lines.FirstOrDefault(line => line.StartsWith("TARGET|", StringComparison.Ordinal));
		if (targetLine == null || !int.TryParse(targetLine.Substring(7), NumberStyles.None, CultureInfo.InvariantCulture, out int target)) return ids;
		foreach (string line in lines)
		{
			string[] parts = line.Split('|');
			if (parts.Length != 3 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number == target) continue;
			if (parts[1] != "SATA" && parts[1] != "NVMe" && parts[1] != "SAS" && parts[1] != "RAID" && parts[1] != "ATA") continue;
			// enumerator\device\instance, and nothing that could end the quoted argument it travels in
			if (Regex.IsMatch(parts[2], @"^(SCSI|IDE|STORAGE)\\[A-Za-z0-9_&.{}\-]*[A-Za-z0-9_&{}][A-Za-z0-9_&.{}\-]*\\[A-Za-z0-9_&.{}\-]*[A-Za-z0-9_&{}][A-Za-z0-9_&.{}\-]*$"))
				ids.Add(parts[2]);
		}
		return ids;
	}

	// Writes "offline" into the CLONE's saved state of each of the source PC's internal disks. SanPolicy=4 alone does
	// not do it: the policy governs disks Windows has not met, and the clone's registry already knows these as
	// online, so they came up online when booting the clone. Nothing on the running PC is changed. Best-effort: a
	// problem here is reported in words and never costs the user a finished clone.
	private async Task<string> KeepHostDisksOfflineAsync(string hiveRoot, List<string> controlSets, char cloneLetter)
	{
		const string warning = "WARNING: the source PC's internal disks could not all be marked offline in the clone. Check Disk Management after the first boot from it.";
		try
		{
			string script = "$t=(Get-Partition -DriveLetter '" + cloneLetter + "' -ErrorAction Stop).DiskNumber; 'TARGET|' + $t; "
				+ "$w=Get-CimInstance Win32_DiskDrive; Get-Disk | ForEach-Object { $n=$_.Number; "
				+ "[string]$n + '|' + [string]$_.BusType + '|' + ($w | Where-Object { $_.Index -eq $n }).PNPDeviceID }";
			List<string> ids = HostInternalDiskIds(await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(script)));
			int marked = 0;
			foreach (string id in ids)
			{
				bool found = false;
				foreach (string controlSet in controlSets)
				{
					string device = hiveRoot + "\\" + controlSet + "\\Enum\\" + id;
					// only a disk the clone already remembers; a key is never invented for one it does not
					if ((await RunProcessInternalAsync("reg.exe", "query " + QuoteArgument(device))).ExitCode != 0) continue;
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(device + "\\Device Parameters\\Partmgr") + " /v Attributes /t REG_DWORD /d 1 /f");
					found = true;
				}
				if (found) { marked++; Log("The clone will keep this internal disk offline: " + id); }
			}
			string summary = $"HOST DISKS KEPT OFFLINE: {marked} of {ids.Count} internal";
			if (marked == ids.Count) return summary;
			Log(warning);
			return summary + Environment.NewLine + warning;
		}
		catch (Exception ex)
		{
			Log(warning + " (" + OneLine(ex.Message) + ")");
			return warning;
		}
	}

	private async Task<string> ApplySystemPortableSettingsAsync(string systemHive, bool bypassRequirements, bool faithfulMode = false, bool portableMode = true, bool keepHostDisksOffline = false)
	{
		StringBuilder output = new StringBuilder();
		string hiveName = "DriveForgeRealCloneSYSTEM" + Guid.NewGuid().ToString("N");
		string hiveRoot = "HKLM\\" + hiveName;
		bool loaded = false;
		output.AppendLine("SYSTEM hive: " + systemHive);
		try
		{
			// Deliberately still fatal, unlike the USB path: the caller reads this report as a gate, and a clone
			// whose SYSTEM hive was never touched keeps the source PC's MountedDevices and mounts the host's disks.
			// What changes here is only that the report says what happened in words a person can act on.
			try { await RunProcessAsync("reg.exe", "load " + QuoteArgument(hiveRoot) + " " + QuoteArgument(systemHive)); }
			catch (Exception ex)
			{
				output.AppendLine("FAILED: could not open the SYSTEM hive in the clone. " + HiveBlockedReason + " (" + OneLine(ex.Message) + ")");
				return output.ToString();
			}
			loaded = true;
			output.AppendLine("LOAD: OK");
			List<string> controlSets = await GetLoadedControlSetsAsync(hiveRoot);
			output.AppendLine("CONTROL SETS: " + string.Join(", ", controlSets));
			// Clear stale drive-letter mappings from the source disk.
			// MountedDevices stores per-disk-GUID mappings; on the clone the disk has a new GUID
			// (DiskPart formatted it fresh), so old entries cause drive-letter confusion or delays.
			// Windows rebuilds MountedDevices cleanly at first boot from actual disk state.
			await RunProcessAsync("reg.exe", "delete " + QuoteArgument(hiveRoot + "\\MountedDevices") + " /f", allowFailure: true);
			foreach (string controlSet in controlSets)
			{
				if (portableMode)
				{
					// Portable / Windows To Go: mark as portable OS and keep host disks offline (SanPolicy=4).
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(hiveRoot + "\\" + controlSet + "\\Control") + " /v PortableOperatingSystem /t REG_DWORD /d 1 /f");
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(hiveRoot + "\\" + controlSet + "\\Services\\partmgr\\Parameters") + " /v SanPolicy /t REG_DWORD /d 4 /f");
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(hiveRoot + "\\" + controlSet + "\\Policies\\Microsoft\\PortableOperatingSystem") + " /v Sleep /t REG_DWORD /d 1 /f");
				}
				else
				{
					// Internal disk (normal install): NOT a portable OS, and all disks come up ONLINE (SanPolicy=1).
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(hiveRoot + "\\" + controlSet + "\\Control") + " /v PortableOperatingSystem /t REG_DWORD /d 0 /f", allowFailure: true);
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(hiveRoot + "\\" + controlSet + "\\Services\\partmgr\\Parameters") + " /v SanPolicy /t REG_DWORD /d 1 /f");
				}
				await RunProcessAsync("reg.exe", "add " + QuoteArgument(hiveRoot + "\\" + controlSet + "\\Control\\Session Manager\\Memory Management") + " /v PagingFiles /t REG_MULTI_SZ /d " + QuoteArgument(@"C:\pagefile.sys 0 0") + " /f");
				// ServicesPipeTimeout: 60 s — prevents service-start failures on slow USB 2.0 drives (default 30 s)
				await RunProcessAsync("reg.exe", "add " + QuoteArgument(hiveRoot + "\\" + controlSet + "\\Control") + " /v ServicesPipeTimeout /t REG_DWORD /d 60000 /f");
				// Disable crash dump only for portable drives (avoids multi-GB MEMORY.DMP on a USB); keep it for internal.
				if (portableMode)
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(hiveRoot + "\\" + controlSet + "\\Control\\CrashControl") + " /v CrashDumpEnabled /t REG_DWORD /d 0 /f");
				// Register DriveForgeRepairSvc as a delayed-auto-start Windows Service.
				// Runs at boot AS SYSTEM (before any user logs in) to silently re-register system AppX packages.
				// Skipped in faithfulMode: a WIM-applied clone keeps AppX state intact, so no repair is needed.
				if (!faithfulMode)
				{
					string svcKey = hiveRoot + "\\" + controlSet + "\\Services\\DriveForgeRepairSvc";
					string svcImagePath = "%SystemRoot%\\System32\\WindowsPowerShell\\v1.0\\powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File \"C:\\ProgramData\\DriveForge\\DriveForgeRepairSvc.ps1\"";
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(svcKey) + " /v Type          /t REG_DWORD    /d 16     /f");  // SERVICE_WIN32_OWN_PROCESS
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(svcKey) + " /v Start         /t REG_DWORD    /d 2      /f");  // SERVICE_AUTO_START
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(svcKey) + " /v ErrorControl  /t REG_DWORD    /d 0      /f");  // SERVICE_ERROR_IGNORE
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(svcKey) + " /v DelayedAutoStart /t REG_DWORD  /d 1      /f");  // start after boot settled
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(svcKey) + " /v ObjectName    /t REG_SZ       /d LocalSystem /f");
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(svcKey) + " /v DisplayName   /t REG_SZ       /d " + QuoteArgument("DriveForge First Boot Repair") + " /f");
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(svcKey) + " /v ImagePath     /t REG_EXPAND_SZ /d " + QuoteArgument(svcImagePath) + " /f");
				}
				// Universal-hardware boot: force inbox storage + USB drivers to boot-start so this clone
				// can boot on a DIFFERENT PC, not just the one it was cloned from (universal-hardware boot).
				await ApplyUniversalBootStorageDriversAsync(hiveRoot, controlSet);
			}
			if (keepHostDisksOffline)
				output.AppendLine(await KeepHostDisksOfflineAsync(hiveRoot, controlSets, (Path.GetPathRoot(systemHive) ?? " ")[0]));
			// Temporarily disable third-party antivirus only when the first-boot repair needs it disabled (a
			// generated Re-Enable-Antivirus.cmd restores it). faithfulMode leaves antivirus fully working.
			if (!faithfulMode)
			{
				string realCloneRoot = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(systemHive) ?? "", "..", "..", ".."));
				await NeutralizeAntivirusInHiveAsync(hiveRoot, controlSets, realCloneRoot, autoRestoreInstalled: true);
			}
			if (bypassRequirements)
			{
				string labConfig = hiveRoot + "\\Setup\\LabConfig";
				await RunProcessAsync("reg.exe", "add " + QuoteArgument(labConfig) + " /v BypassTPMCheck /t REG_DWORD /d 1 /f");
				await RunProcessAsync("reg.exe", "add " + QuoteArgument(labConfig) + " /v BypassSecureBootCheck /t REG_DWORD /d 1 /f");
				await RunProcessAsync("reg.exe", "add " + QuoteArgument(labConfig) + " /v BypassRAMCheck /t REG_DWORD /d 1 /f");
				await RunProcessAsync("reg.exe", "add " + QuoteArgument(labConfig) + " /v BypassCPUCheck /t REG_DWORD /d 1 /f");
			}
			foreach (string controlSet in controlSets)
			{
				output.AppendLine(await QueryRegistryValueForReportAsync(hiveRoot + "\\" + controlSet + "\\Control", "PortableOperatingSystem"));
				output.AppendLine(await QueryRegistryValueForReportAsync(hiveRoot + "\\" + controlSet + "\\Services\\partmgr\\Parameters", "SanPolicy"));
				output.AppendLine(await QueryRegistryValueForReportAsync(hiveRoot + "\\" + controlSet + "\\Policies\\Microsoft\\PortableOperatingSystem", "Sleep"));
				output.AppendLine(await QueryRegistryValueForReportAsync(hiveRoot + "\\" + controlSet + "\\Control\\Session Manager\\Memory Management", "PagingFiles"));
				output.AppendLine(await QueryRegistryValueForReportAsync(hiveRoot + "\\" + controlSet + "\\Control", "ServicesPipeTimeout"));
				output.AppendLine(await QueryRegistryValueForReportAsync(hiveRoot + "\\" + controlSet + "\\Control\\CrashControl", "CrashDumpEnabled"));
			}
		}
		catch (Exception ex)
		{
			output.AppendLine("FAILED: " + ex.Message);
		}
		finally
		{
			if (loaded)
			{
				// Robust unload: a silently-failed unload would DISCARD every edit above
				// (this is what dropped the first-boot RunOnce values on earlier clones).
				// Report FAILED so the caller aborts instead of shipping a half-configured clone.
				bool unloaded = await UnloadRegistryHiveRobustAsync(hiveRoot);
				output.AppendLine(unloaded ? "UNLOAD: OK" : "FAILED: hive unload did not commit (edits may be lost): " + hiveRoot);
			}
		}
		return output.ToString();
	}

	private async Task<string> ApplySoftwarePortableSettingsAsync(string softwareHive, bool bypassAccount, bool faithfulMode = false)
	{
		StringBuilder output = new StringBuilder();
		string hiveName = "DriveForgeRealCloneSOFTWARE" + Guid.NewGuid().ToString("N");
		string hiveRoot = "HKLM\\" + hiveName;
		bool loaded = false;
		output.AppendLine("SOFTWARE hive: " + softwareHive);
		try
		{
			try { await RunProcessAsync("reg.exe", "load " + QuoteArgument(hiveRoot) + " " + QuoteArgument(softwareHive)); }
			catch (Exception ex)
			{
				output.AppendLine("FAILED: could not open the SOFTWARE hive in the clone. " + HiveBlockedReason + " (" + OneLine(ex.Message) + ")");
				return output.ToString();
			}
			loaded = true;
			output.AppendLine("LOAD: OK");
			if (bypassAccount)
			{
				await RunProcessAsync("reg.exe", "add " + QuoteArgument(hiveRoot + "\\Microsoft\\Windows\\CurrentVersion\\OOBE") + " /v BypassNRO /t REG_DWORD /d 1 /f");
			}
			// Per-user first-boot AppX repair via ACTIVE SETUP — the standard Microsoft mechanism that
			// runs a command once per user at first interactive logon, BEFORE Explorer starts (so package
			// re-registration never hits "currently in use"). This replaces the old Winlogon\Shell +
			// SetupScreen.ps1 + Startup VBS chain, which used intrusive shell-replacement and hidden-startup
			// techniques that security software may flag and quarantine together with its RunOnce
			// autostart. Active Setup is a standard, non-intrusive mechanism, and a single HKLM entry automatically
			// covers every existing and future user profile (no per-user NTUSER.DAT editing needed).
			if (!faithfulMode)
			{
				string activeSetupKey = hiveRoot + "\\Microsoft\\Active Setup\\Installed Components\\{B8E7A1F4-9C3D-4E5A-8F2B-1D6C7A9E4B30}";
				string stubPath = "powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"C:\\ProgramData\\DriveForge\\FirstBootAppRepair.ps1\" -UserMode";
				await RunProcessAsync("reg.exe", "add " + QuoteArgument(activeSetupKey) + " /ve /t REG_SZ /d " + QuoteArgument("DriveForge First Boot App Repair") + " /f");
				await RunProcessAsync("reg.exe", "add " + QuoteArgument(activeSetupKey) + " /v Version /t REG_SZ /d 1 /f");
				await RunProcessAsync("reg.exe", "add " + QuoteArgument(activeSetupKey) + " /v StubPath /t REG_EXPAND_SZ /d " + QuoteArgument(stubPath) + " /f");
				output.AppendLine(await QueryRegistryValueForReportAsync(activeSetupKey, "StubPath"));
			}
			// Defensive: strip the legacy RunOnce trigger if a previous build wrote it (it pointed at the
			// now-removed SetupScreen.ps1, so it would only spawn an error on first logon).
			await RunProcessAsync("reg.exe", "delete " + QuoteArgument(hiveRoot + "\\Microsoft\\Windows\\CurrentVersion\\RunOnce") + " /v DriveForgeFirstBootAppRepair /f", allowFailure: true);
			output.AppendLine(await QueryRegistryValueForReportAsync(hiveRoot + "\\Microsoft\\Windows\\CurrentVersion\\OOBE", "BypassNRO"));
			output.AppendLine(await QueryRegistryValueForReportAsync(hiveRoot + "\\Microsoft\\Windows\\CurrentVersion\\Appx", "(default)"));
		}
		catch (Exception ex)
		{
			output.AppendLine("FAILED: " + ex.Message);
		}
		finally
		{
			if (loaded)
			{
				// Robust unload: a silently-failed unload would DISCARD every edit above
				// (this is what dropped the first-boot RunOnce values on earlier clones).
				// Report FAILED so the caller aborts instead of shipping a half-configured clone.
				bool unloaded = await UnloadRegistryHiveRobustAsync(hiveRoot);
				output.AppendLine(unloaded ? "UNLOAD: OK" : "FAILED: hive unload did not commit (edits may be lost): " + hiveRoot);
			}
		}
		return output.ToString();
	}

	// Content verification thresholds: files <= 64 MB are compared in full; larger files are spot-checked
	// on their first/middle/last 4 MB.
	private const long ContentVerifyFullThreshold = 64L * 1024 * 1024;

	private const int ContentVerifyRegionBytes = 4 * 1024 * 1024;

	// Sampled verify: every file's presence + size is always checked (cheap, catches missing/truncated files);
	// a full byte-compare runs for boot-critical files + 1 in this many of the rest (catches corruption, far faster).
	private const int ContentVerifySampleEvery = 8;

	private void VerifyCloneContent(string targetRoot, string sourceRoot, Func<string, bool, bool>? shouldExclude,
		out long verifiedFiles, out long verifiedBytes, out long mismatches, out long unverifiable, List<string> sampleMismatches, List<string> sampleUnverifiable, bool detectMissing)
	{
		verifiedFiles = 0;
		verifiedBytes = 0;
		mismatches = 0;
		unverifiable = 0;
		var pending = new Stack<(string Target, string Source)>();
		pending.Push((targetRoot, sourceRoot));
		var options = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = false, ReturnSpecialDirectories = false, AttributesToSkip = 0 };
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
					if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
					bool isDir = (entry.Attributes & FileAttributes.Directory) != 0;
					string relativePath = GetRelativeNtfsPath(targetRoot, entry.FullName);
					if (shouldExclude != null && shouldExclude(relativePath, isDir)) continue;
					string sourcePath = Path.Combine(currentSource, entry.Name);
					if (isDir)
					{
						pending.Push((entry.FullName, sourcePath));
						continue;
					}
					var targetFile = (FileInfo)entry;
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
						else if ((IsBootCriticalVerifyPath(relativePath) || contentSampleIndex++ % ContentVerifySampleEvery == 0)
							&& !FileContentMatches(sourcePath, entry.FullName, targetFile.Length))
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
			catch (Exception ex)
			{
				// A subtree that fails to enumerate (bad sector on the target, dir removed mid-run) is NOT verified —
				// count it so the clone is not falsely reported as fully verified.
				mismatches++;
				AddSampleError(sampleMismatches, currentTarget + " verify-enumerate -> " + ex.Message);
			}
			// Detect entries MISSING from the target: the walk above is target-driven, so anything the copy engine
			// dropped (present on the source snapshot, absent on the target) would be invisible. Enumerate the SOURCE
			// side of this directory and flag every non-excluded entry that has no counterpart on the target. ONLY for
			// the RAW engine: its copy-exclusion set is exactly this verify's `shouldExclude` (IsNtfsCloneExcluded). The
			// wimlib engine excludes a SUPERSET (BuildCaptureConfig: .nuget/npm/pip/cargo caches + AV dirs), so a
			// source-driven check there would false-flag correctly-excluded files as MISSING.
			if (detectMissing)
			try
			{
				foreach (FileSystemInfo sEntry in new DirectoryInfo(currentSource).EnumerateFileSystemInfos("*", options))
				{
					if (stopRequested || internalOperationStopped) break;
					if ((sEntry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
					bool sIsDir = (sEntry.Attributes & FileAttributes.Directory) != 0;
					string sRel = GetRelativeNtfsPath(sourceRoot, sEntry.FullName);
					if (shouldExclude != null && shouldExclude(sRel, sIsDir)) continue;
					string tPath = Path.Combine(currentTarget, sEntry.Name);
					if (sIsDir ? !Directory.Exists(tPath) : !File.Exists(tPath))
					{
						mismatches++;
						AddSampleError(sampleMismatches, sEntry.FullName + " -> MISSING from the clone");
					}
				}
			}
			catch (Exception ex) { mismatches++; AddSampleError(sampleMismatches, currentSource + " verify-source-enumerate -> " + ex.Message); }
		}
	}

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

	private static bool FileContentMatches(string sourcePath, string targetPath, long targetLength)
	{
		using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan);
		using var dst = new FileStream(targetPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan);
		if (src.Length != dst.Length) return false;
		long length = targetLength;
		if (length <= ContentVerifyFullThreshold)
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
				if (readA < want) break; // reached EOF on both (sizes already equal)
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

	private static bool TryEnablePrivilege(string privilegeName)
	{
		try
		{
			if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out SafeFileHandle tokenHandle))
			{
				return false;
			}
			using (tokenHandle)
			{
				if (!LookupPrivilegeValue(null, privilegeName, out Luid luid))
				{
					return false;
				}
				TokenPrivileges privileges = new TokenPrivileges
				{
					PrivilegeCount = 1,
					Luid = luid,
					Attributes = SePrivilegeEnabled
				};
				if (!AdjustTokenPrivileges(tokenHandle, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero))
				{
					return false;
				}
				return Marshal.GetLastWin32Error() == 0;
			}
		}
		catch
		{
			return false;
		}
	}

	// Returns the disk's first existing drive letter, or '\0' if it has none (a blank / freshly-installed disk). The
	// result is only ever used as a RESERVED letter when picking free letters for the clone/restore, so '\0' (never a
	// real drive letter) is a harmless "nothing to reserve" sentinel. This lets a restore/clone target a fresh,
	// unpartitioned disk — the whole point of a backup restore — instead of forcing the user to pre-assign a letter.
	private static char GetFirstUsableDriveLetter(DiskItem disk)
	{
		return disk.DriveLetters.Select(char.ToUpperInvariant).FirstOrDefault(value => value >= 'A' && value <= 'Z');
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

	// Sets every EXISTING driver from UniversalBootStorageDrivers to Start=0 (boot-start) in one control
	// set of an offline SYSTEM hive. Never creates a service key — only flips drivers already present on
	// the image, so it can't introduce a phantom boot driver that would itself bugcheck.
	private async Task ApplyUniversalBootStorageDriversAsync(string hiveRoot, string controlSet)
	{
		int flipped = 0;
		string servicesPrefix = hiveRoot + "\\" + controlSet + "\\Services\\";
		foreach (string driver in UniversalBootStorageDrivers)
		{
			string driverKey = servicesPrefix + driver;
			ProcessResult exists = await RunProcessInternalAsync("reg.exe", "query " + QuoteArgument(driverKey) + " /v Start");
			if (exists.ExitCode != 0)
			{
				continue; // driver not present on this image — skip (do NOT create it)
			}
			await RunProcessAsync("reg.exe", "add " + QuoteArgument(driverKey) + " /v Start /t REG_DWORD /d 0 /f", allowFailure: true);
			flipped++;
		}
		Log($"Universal boot: set {flipped} storage/USB drivers to boot-start in {controlSet} (portable Windows can boot on other hardware).");
	}

	// Third-party antivirus service/driver key names. On the CLONE these would wake up at first boot and
	// interrupt the AppX first-boot repair (behavioral protection may quarantine the repair scripts before
	// the packages are re-registered). We temporarily disable them OFFLINE (Start=4) so the first boots run
	// unblocked; a generated Re-Enable-Antivirus.cmd lets the user turn protection back on (or reinstall)
	// once the clone is set up. We deliberately do NOT touch Windows Defender. Editing the offline hive only
	// changes the clone's startup configuration and does not affect any running system; Windows Defender is
	// left fully intact.
	private static readonly string[] AntivirusBootServices = new[]
	{
		// Bitdefender
		"bdservicehost", "vsserv", "VSSERV", "bdredline", "BDPredeploy", "gzserv", "UpdateSrv", "bdfwfpf",
		"bdfsfltr", "bdvedisk", "trufos", "gzflt", "AvcKf", "BDSandBox", "bdelam", "BdfNdisf", "bddci",
		"EPSecurityService", "EPRedline", "EPProtectedService", "EPIntegrationService", "ProductAgentService",
		// Kaspersky
		"AVP", "klam", "klflt", "klif", "klbackupflt", "klkbdflt", "klmouflt", "kltap", "klpd", "klhk", "klupd", "klpnpflt",
		// Norton / Symantec
		"NortonSecurity", "nsly", "SymELAM", "BHDrvx64", "ccSetMgr", "ccEvtMgr", "SepMasterService", "SymEvent",
		"SRTSP", "SYMEFA", "eeCtrl", "EraserUtilRebootDrv",
		// McAfee
		"McAfeeFramework", "mfemms", "mfevtp", "McAPExe", "mfeelamk", "mfewfpk", "mfefirek", "McShield", "mfehidk",
		// Avast
		"avastsvc", "aswbIDSAgent", "aswSP", "aswSnx", "aswStm", "aswMonFlt", "aswbidsdriver", "aswbidsh", "aswelam",
		"aswArPot", "aswbuniv", "aswVmm", "aswRvrt",
		// AVG
		"avgsvc", "avgsvca", "avgwd", "AvgArPbk", "avgSP", "avgbIDSAgent", "avgbidsdriver", "avgbidsh", "avgArPot",
		// ESET
		"ekrn", "eelam", "eamonm", "edevmon", "ehdrv", "epfwwfp", "epfw",
		// Malwarebytes
		"MBAMService", "MBAMProtection", "mbam", "mbae", "MBAMSwissArmy", "mbamchameleon", "MBAMWebProtection", "mwac", "farflt",
		// Webroot
		"WRSVC", "WRkrn", "WRBoot", "WRCore",
		// Sophos
		"SophosAgent", "savservice", "sophosssp", "hmpalertsvc", "SAVOnAccess", "sophosWa", "Sophos Endpoint Defense Service", "SntpService",
		// Trend Micro
		"Amsp", "AMSP", "TmFilter", "TMLWCSService", "tmcomm", "tmevtmgr", "tmactmon", "coreServiceShell", "TmPreFilter",
		// Avira
		"Avira.ServiceHost", "Avira.Spotlight.Service", "antivirservice", "avgntflt", "avipbb", "avkmgr", "avnetflt",
		// F-Secure / WithSecure
		"FSMA", "fsbts", "fsdfw", "FSORSPClient", "fshoster", "F-Secure Gatekeeper Handler Starter",
		// Comodo
		"cmdAgent", "cmdvirth", "CmdCSS", "inspect", "cmderd", "cmdguard", "cmdhlp",
		// Panda
		"PSHost", "PavFnSvr", "PavPrSrv", "PSANHost", "NanoServiceMain"
	};

	// Disable every third-party-AV service that exists in the offline SYSTEM hive (across all control sets)
	// and emit a Re-Enable-Antivirus.cmd onto the clone so the user can restore exact original Start values
	// later. Captures each service's original Start so re-enabling is a faithful restore, not a guess.
	private async Task NeutralizeAntivirusInHiveAsync(string hiveRoot, IReadOnlyList<string> controlSets, string cloneRoot, bool autoRestoreInstalled)
	{
		var restored = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // service -> original Start
		var toDisable = new List<string>(); // full service keys that exist AND whose original Start we captured
		// Pass 1: capture the original Start for every AV service present. We ONLY disable what we can restore.
		foreach (string controlSet in controlSets)
		{
			string servicesPrefix = hiveRoot + "\\" + controlSet + "\\Services\\";
			foreach (string service in AntivirusBootServices)
			{
				string serviceKey = servicesPrefix + service;
				ProcessResult query = await RunProcessInternalAsync("reg.exe", "query " + QuoteArgument(serviceKey) + " /v Start");
				if (query.ExitCode != 0)
				{
					continue; // this AV is not on the image
				}
				Match m = Regex.Match(query.Output, @"Start\s+REG_DWORD\s+0x([0-9a-fA-F]+)", RegexOptions.IgnoreCase);
				if (!m.Success)
				{
					// Can't read the original value -> can't faithfully restore it -> don't disable it.
					Log("Antivirus neutralization: could not read the original Start value for '" + service + "'; leaving it enabled to avoid an unrecoverable disable.");
					continue;
				}
				if (!restored.ContainsKey(service)) { restored[service] = Convert.ToInt32(m.Groups[1].Value, 16); }
				toDisable.Add(serviceKey); // 4 = SERVICE_DISABLED, applied below only after the restore scripts exist
			}
		}
		if (restored.Count == 0)
		{
			Log("Antivirus neutralization: no third-party AV services found on the image (nothing to disable).");
			return;
		}
		if (!autoRestoreInstalled)
		{
			// This path (e.g. Windows To Go from a WIM) installs no SYSTEM first-boot service to re-enable AV and
			// runs no first-boot AppX repair that needs AV off — so leave AV ENABLED rather than disable it forever.
			Log($"Antivirus neutralization: found {restored.Count} AV service(s) but left them ENABLED — this path has no automatic re-enable mechanism.");
			return;
		}
		try
		{
			string repairFolder = Path.Combine(cloneRoot, "ProgramData", "DriveForge");
			Directory.CreateDirectory(repairFolder);
			StringBuilder cmd = new StringBuilder();
			cmd.AppendLine("@echo off");
			cmd.AppendLine("REM Re-enables the antivirus that DriveForge disabled on this clone so the first-boot");
			cmd.AppendLine("REM app repair could run. Run as Administrator, then reboot. (Or just reinstall your AV.)");
			cmd.AppendLine("net session >nul 2>&1 || (echo Right-click this file and choose \"Run as administrator\". & pause & exit /b)");
			foreach (KeyValuePair<string, int> kv in restored)
			{
				cmd.AppendLine("reg add \"HKLM\\SYSTEM\\CurrentControlSet\\Services\\" + kv.Key + "\" /v Start /t REG_DWORD /d " + kv.Value + " /f >nul 2>&1");
			}
			cmd.AppendLine("echo Antivirus services restored. Reboot to re-activate protection.");
			cmd.AppendLine("pause");
			string cmdPath = Path.Combine(repairFolder, "Re-Enable-Antivirus.cmd");
			File.WriteAllText(cmdPath, cmd.ToString(), Encoding.ASCII);
			// Also drop a copy on the all-users Desktop so the user can find it easily.
			string publicDesktop = Path.Combine(cloneRoot, "Users", "Public", "Desktop");
			if (Directory.Exists(publicDesktop))
			{
				File.WriteAllText(Path.Combine(publicDesktop, "Re-Enable-Antivirus.cmd"), cmd.ToString(), Encoding.ASCII);
			}
			// Non-interactive twin used by the first-boot SYSTEM service to re-enable the antivirus
			// AUTOMATICALLY and UNCONDITIONALLY (no admin-check, no pause) regardless of whether the AppX
			// repair succeeded. Changing a service's Start value takes effect on the next reboot.
			StringBuilder auto = new StringBuilder();
			auto.AppendLine("@echo off");
			auto.AppendLine("REM Auto-restore of the third-party antivirus DriveForge temporarily disabled on this clone.");
			foreach (KeyValuePair<string, int> kv in restored)
			{
				auto.AppendLine("reg add \"HKLM\\SYSTEM\\CurrentControlSet\\Services\\" + kv.Key + "\" /v Start /t REG_DWORD /d " + kv.Value + " /f >nul 2>&1");
			}
			File.WriteAllText(Path.Combine(repairFolder, "Restore-Antivirus-Auto.cmd"), auto.ToString(), Encoding.ASCII);
		}
		catch (Exception ex)
		{
			// If we cannot lay down the auto-restore, do NOT disable anything — never leave AV off with no way back.
			Log("Antivirus neutralization: restore script not written, so the disable was skipped entirely: " + ex.Message);
			return;
		}
		// Restore scripts are in place — only now is it safe to commit the disable.
		foreach (string serviceKey in toDisable)
		{
			await RunProcessAsync("reg.exe", "add " + QuoteArgument(serviceKey) + " /v Start /t REG_DWORD /d 4 /f", allowFailure: true);
		}
		Log($"Antivirus neutralization: disabled {restored.Count} third-party AV service(s) on the clone so first-boot repair is not blocked. The clone's SYSTEM first-boot service re-enables them automatically and unconditionally (takes effect after a reboot); a manual Re-Enable-Antivirus.cmd is also placed on the clone Desktop as a fallback.");
	}

	private async Task MarkPortableWindowsAsync(char windowsLetter)
	{
		string value = $"{windowsLetter}:\\Windows\\System32\\config\\SYSTEM";
		string text = "DriveForgeSystem" + Guid.NewGuid().ToString("N");
		string hiveRoot = "HKLM\\" + text;
		bool loaded = false;
		try
		{
			if (!await TryLoadRegistryHiveAsync(hiveRoot, value, L("HiveStepPortable"))) return;
			loaded = true;
			// Clear stale drive-letter mappings — on the clone the disk has a new GUID so old entries
			// cause drive-letter confusion. Windows rebuilds MountedDevices cleanly at first boot.
			await RunProcessAsync("reg.exe", $"delete \"{hiveRoot}\\MountedDevices\" /f", allowFailure: true);
			string[] array = new string[2] { "ControlSet001", "ControlSet002" };
			foreach (string controlSet in array)
			{
				await RunProcessAsync("reg.exe", $"add \"{hiveRoot}\\{controlSet}\\Control\" /v PortableOperatingSystem /t REG_DWORD /d 1 /f", allowFailure: true);
				await RunProcessAsync("reg.exe", $"add \"{hiveRoot}\\{controlSet}\\Services\\partmgr\\Parameters\" /v SanPolicy /t REG_DWORD /d 4 /f", allowFailure: true);
				await RunProcessAsync("reg.exe", $"add \"{hiveRoot}\\{controlSet}\\Policies\\Microsoft\\PortableOperatingSystem\" /v Sleep /t REG_DWORD /d 1 /f", allowFailure: true);
				// ServicesPipeTimeout: 60 s — prevents service-start failures on slow USB 2.0 drives (default 30 s)
				await RunProcessAsync("reg.exe", $"add \"{hiveRoot}\\{controlSet}\\Control\" /v ServicesPipeTimeout /t REG_DWORD /d 60000 /f", allowFailure: true);
				// Disable crash dump — prevents Windows writing multi-GB MEMORY.DMP files to the USB drive
				await RunProcessAsync("reg.exe", $"add \"{hiveRoot}\\{controlSet}\\Control\\CrashControl\" /v CrashDumpEnabled /t REG_DWORD /d 0 /f", allowFailure: true);
				// Universal-hardware boot: force inbox storage + USB drivers to boot-start (portable Windows on any PC).
				await ApplyUniversalBootStorageDriversAsync(hiveRoot, controlSet);
			}
			// Neutralize any third-party antivirus on the clone so the first-boot AppX repair runs unblocked.
			await NeutralizeAntivirusInHiveAsync(hiveRoot, new[] { "ControlSet001", "ControlSet002" }, $"{windowsLetter}:\\", autoRestoreInstalled: false);
			Log("PortableOperatingSystem, SAN policy, portable sleep, service timeout, and crash-dump settings applied.");
		}
		finally
		{
			if (loaded)
			{
				if (!await UnloadRegistryHiveRobustAsync(hiveRoot)) Log("WARNING: could not unload the portable SYSTEM hive '" + hiveRoot + "' after retries — the portable settings may not have committed.");
			}
		}
	}

	private async Task ConfigurePortablePagefileAsync(char windowsLetter)
	{
		string systemHive = $"{windowsLetter}:\\Windows\\System32\\config\\SYSTEM";
		string hiveName = "DriveForgePaging" + Guid.NewGuid().ToString("N");
		string hiveRoot = "HKLM\\" + hiveName;
		bool loaded = false;
		try
		{
			if (!await TryLoadRegistryHiveAsync(hiveRoot, systemHive, L("HiveStepPortable"))) return;
			loaded = true;
			foreach (string controlSet in new[] { "ControlSet001", "ControlSet002" })
			{
				string memoryManagement = $"{hiveRoot}\\{controlSet}\\Control\\Session Manager\\Memory Management";
				await RunProcessAsync("reg.exe", $"add \"{memoryManagement}\" /v PagingFiles /t REG_MULTI_SZ /d \"C:\\pagefile.sys 0 0\" /f", allowFailure: true);
				await RunProcessAsync("reg.exe", $"delete \"{memoryManagement}\" /v ExistingPageFiles /f", allowFailure: true);
				await RunProcessAsync("reg.exe", $"add \"{memoryManagement}\" /v TempPageFile /t REG_DWORD /d 0 /f", allowFailure: true);
			}
			Log("Portable pagefile configured. The cloned Windows will create a fresh pagefile on first boot.");
		}
		finally
		{
			if (loaded)
			{
				if (!await UnloadRegistryHiveRobustAsync(hiveRoot)) Log("WARNING: could not unload the portable SYSTEM hive '" + hiveRoot + "' after retries — the portable settings may not have committed.");
			}
		}
	}

}
