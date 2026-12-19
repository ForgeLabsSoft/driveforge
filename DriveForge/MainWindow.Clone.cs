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
			dest = Path.Combine(ElevatedTemp.Path, $"winforge-drv-{Guid.NewGuid():N}");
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
		bool optBypassRequirements = BypassRequirementsWanted;
		bool optBypassAccount = BypassAccountWanted;
		bool optDebloat = DebloatCheck?.IsChecked == true;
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
			diskpartPath = Path.Combine(ElevatedTemp.Path, $"driveforge-diskpart-{Guid.NewGuid():N}.txt");
			// Empty the disk first, and check it: a clean refused inside the script below would abort
			// everything after it and leave the drive blank. See CleanDiskAsync.
			ThrowIfStoppedBeforeErase();
			await RequireSameDiskAsync(disk);   // the check made before the confirmation is old by now
			await CleanDiskAsync(disk.Number);
			await RequireSameDiskAsync(disk);
			await File.WriteAllTextAsync(diskpartPath, DiskpartScript.BuildWindowsToGoDiskpartScript(disk.Number, bootLetter, windowsLetter, windowsSizeMb, dataLetter), Encoding.ASCII);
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
			await ApplyInstallBypassOptionsAsync(windowsLetter, optBypassRequirements, optBypassAccount, optDebloat);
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

	private async Task RunExperimentalFullRootUsbCloneAsync(DiskItem targetDisk)
	{
		var st = new FullRootCloneState();
		// Snapshot every option this clone depends on, ONCE, before any work starts. The controls stay live for the
		// whole run — the sidebar can switch task, and the Options checkboxes are not among the controls SetBusy
		// disables — so reading them again later means the operation can change its own parameters halfway through:
		// a clone that began as "portable USB" could finish applying internal-disk registry settings, or the reverse,
		// producing a drive configured for a machine the user never asked for. The confirm summary the user approved
		// described THESE values, so these are the ones that must be used to the end.
		st.OptCloneOtherPartitions = CloneOtherPartitionsCheck?.IsChecked == true;
		st.OptDataPartition = DataPartitionCheck?.IsChecked == true;
		st.OptVerifyContent = VerifyContentCheck?.IsChecked == true;
		// Collapsed for the clone task, so these were last set on the Create-USB screen.
		st.OptBypassRequirements = BypassRequirementsWanted;
		st.OptBypassAccount = BypassAccountWanted;
		st.OptBitLocker = BitLockerCheck?.IsChecked == true;
		st.OptBitLockerResume = BitLockerResumeCheck?.IsChecked == true;
		st.OptEjectWhenDone = EjectWhenDoneCheck?.IsChecked == true;
		// The engine choice too: it decides which code path writes the disk, so flipping it mid-run is the most
		// consequential live read of the lot.
		st.OptRawEngine = UseNtfsRawEngineCheck?.IsChecked == true;
		st.OptDismEngine = UseDismEngineCheck?.IsChecked == true;
		st.OptInternalTarget = ModeBox.SelectedIndex == ModeCloneInternal;

		st.CurrentTargetLetter = GetFirstUsableDriveLetter(targetDisk);
		st.BootLetter = GetFreeDriveLetter(st.CurrentTargetLetter);
		st.WindowsLetter = GetFreeDriveLetter(st.CurrentTargetLetter, st.BootLetter);
		st.ShadowLetter = GetFreeDriveLetter(st.CurrentTargetLetter, st.BootLetter, st.WindowsLetter);
		string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
		string runId = DateTime.Now.ToString("yyyyMMdd-HHmmss");
		// Report folder + diskpart-script artifact are only written to disk when the clone needs review (see the
		// end of this method) — a clean success no longer litters the Desktop. The script itself is staged in TEMP
		// (it must exist as a real file for diskpart.exe /s to read) and copied into reportRoot only on failure.
		st.ReportRoot = Path.Combine(desktop, "DriveForge-NTFS-FullRootClone-" + runId);
		st.DiskpartPath = Path.Combine(ElevatedTemp.Path, $"driveforge-fullroot-diskpart-{Guid.NewGuid():N}.txt");
		st.RealRoot = st.WindowsLetter + ":\\";
		st.RealWindowsFolder = Path.Combine(st.RealRoot, "Windows");
		st.BcdStore = st.BootLetter + ":\\EFI\\Microsoft\\Boot\\BCD";
		st.DiskpartOutput = "";
		st.RegistryOutput = "";
		st.BcdbootOutput = "";
		st.BcdEnumOutput = "";
		st.CopyResult = null;
		st.DismWimPath = null; // Microsoft-engine (DISM) path: the snapshot is captured to this scratch WIM before the target is formatted
		st.ShadowCopy = null;
		st.ShadowDosTarget = null;
		st.DiskpartOk = false;
		st.CopyOk = false;
		st.RegistryOk = false;
		st.BcdbootOk = false;
		st.BcdStoreOk = false;
		st.Bootx64Ok = false;
		st.LoaderPathOk = false;
		st.VerifyRan = false;
		st.VerifyVerifiedFiles = 0;
		st.VerifyVerifiedBytes = 0;
		st.VerifyMismatches = 0;
		st.VerifyUnverifiable = 0;
		st.UnattendWritten = false;
		st.SourceRoot = "";
		st.ForceDism = false; // set true if the user opts into the DISM engine at the antivirus prompt

		try
		{
			if (!await FullRootPromptAntivirusEngineAsync(st)) return;
			await FullRootPrepareSnapshotAsync(targetDisk, st);

			if (!await ConfirmTargetHealthAsync(targetDisk))
			{
				Log("Faithful clone cancelled by user after target health warning.");
				SetStage(L("StgCloneCancelHealth"), 0.0);
				return;
			}

			await FullRootChooseEngineAndCaptureAsync(targetDisk, st);
			await FullRootPlanPartitionsAsync(targetDisk, st);
			if (!await FullRootFormatTargetAsync(targetDisk, st)) return;
			await FullRootCopyWindowsAsync(targetDisk, st);

			await FullRootCloneDataPartitionsAsync(st);
			await FullRootVerifyContentAsync(st);
			await FullRootApplyRegistryAndUnattendAsync(st);
			await FullRootMakeBootableAsync(st);
			await FullRootApplyPermsAndBitLockerAsync(st);
			await FullRootReportAndFinishAsync(targetDisk, st);
		}
		finally
		{
			if (st.DismWimPath != null) TryDeleteFile(st.DismWimPath); // drop the scratch capture WIM on any exit (success, cancel, or a failure between capture and apply)
			TryDeleteFile(st.DiskpartPath); // drop the TEMP diskpart script — it was already copied into the report folder if a report was persisted (failure/review path)
			if (!string.IsNullOrWhiteSpace(st.ShadowDosTarget))
			{
				UnmapSnapshotDrive(st.ShadowLetter, st.ShadowDosTarget);
			}
			if (st.ShadowCopy != null)
			{
				await DeleteShadowCopyAsync(st.ShadowCopy.Id);
			}
			ClearLiveSnapshot();   // this finally did the work; nothing is left for the close path to undo
		}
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
			report.AppendLine("- Byte-for-byte comparison: boot-critical files, every file larger than 64 MB (partly, see below), plus 1 file in " + ContentVerifySampleEvery + " of the rest.");
			report.AppendLine("- Of those compared: boot-critical and files <= 64 MB in full; larger files on their first/middle/last 4 MB only, so damage elsewhere inside a large file is not covered.");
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
		try { File.Copy(diskpartPath, persistedScriptPath, false); } catch { }   // never over a file that was already in the folder
		string text = BuildFullRootUsbCloneReportText(targetDisk, persisted: true, reportRoot, persistedScriptPath, shadowLetter, sourceRoot, realRoot, realWindowsFolder, bootLetter, windowsLetter, diskpartOk, copyOk, registryOk, bcdbootOk, bcdStoreOk, bootx64Ok, loaderPathOk, copyResult, diskpartOutput, registryOutput, bcdbootOutput, bcdEnumOutput, verifyRan, verifyVerifiedFiles, verifyVerifiedBytes, verifyMismatches, verifyUnverifiable, verifySamples, verifyUnverifiableSamples, unattendWritten, overallOk);
		string reportBase = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "DriveForge-NTFS-FullRootClone-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
		string reportPath = reportBase + ".txt";
		// CreateNew: a file already on the Desktop with this name (two failures in one second) is never replaced.
		for (int n = 1; ; n++)
		{
			try { using var rfs = new FileStream(reportPath, FileMode.CreateNew, FileAccess.Write, FileShare.None); using var rw = new StreamWriter(rfs, Encoding.UTF8); rw.Write(text); break; }
			catch (IOException ex) when (IsNameAlreadyTaken(ex) && n < 1000) { reportPath = reportBase + "-" + n + ".txt"; }
		}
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

}
