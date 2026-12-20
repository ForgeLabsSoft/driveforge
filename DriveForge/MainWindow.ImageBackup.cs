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
	private async Task<ShadowCopyInfo> CreateShadowCopyAsync(string systemDrive)
	{
		string driveRoot = systemDrive.TrimEnd('\\');
		if (!driveRoot.EndsWith(":", StringComparison.Ordinal))
		{
			driveRoot += ":";
		}
		driveRoot += "\\";
		string script = "$volume = " + PsQuote(driveRoot) + "\n" +
			"$class = Get-WmiObject -List Win32_ShadowCopy\n" +
			"$result = $class.Create($volume, 'ClientAccessible')\n" +
			"if ($result.ReturnValue -ne 0) { throw ('VSS snapshot failed with code ' + $result.ReturnValue) }\n" +
			"$sid = $result.ShadowID\n" +
			"$shadow = Get-WmiObject Win32_ShadowCopy | Where-Object { $_.ID -eq $sid } | Select-Object -First 1\n" +
			"if ($null -eq $shadow) { $shadow = Get-WmiObject Win32_ShadowCopy | Where-Object { $_.ID.Trim('{','}') -ieq $sid.Trim('{','}') } | Select-Object -First 1 }\n" +
			"if ($null -eq $shadow) { try { & vssadmin delete shadows /shadow=$sid /quiet | Out-Null } catch {}; throw 'VSS snapshot was created but could not be found (deleted it to avoid an orphan).' }\n" +
			"[pscustomobject]@{ Id = $shadow.ID; DeviceObject = $shadow.DeviceObject } | ConvertTo-Json -Compress";
		string json = ExtractJsonPayload(await RunSnapshotScriptAsync(
			() => RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(script)), () => stopRequested, Log));
		using JsonDocument jsonDocument = JsonDocument.Parse(json);
		string id = GetJsonString(jsonDocument.RootElement, "Id", "");
		string deviceObject = GetJsonString(jsonDocument.RootElement, "DeviceObject", "");
		if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(deviceObject))
		{
			throw new InvalidOperationException("VSS snapshot did not return a usable device path.");
		}
		NoteSnapshot(SnapshotNoteFolder, id);
		Log("VSS snapshot created: " + deviceObject);
		return new ShadowCopyInfo(id, deviceObject);
	}

	private async Task DeleteShadowCopyAsync(string id)
	{
		try
		{
			string script = "$id = " + PsQuote(id) + "\n" +
				"$ErrorActionPreference = 'Stop'\n" +
				"$shadow = Get-WmiObject Win32_ShadowCopy | Where-Object { $_.ID -eq $id } | Select-Object -First 1\n" +
				"if ($null -ne $shadow) { $shadow.Delete() | Out-Null }";
			await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(script));
			ForgetSnapshot(SnapshotNoteFolder, id);   // only once it is really gone
			Log("VSS snapshot deleted.");
		}
		catch (Exception ex)
		{
			Log("VSS cleanup skipped: " + ex.Message);
		}
	}

	private static string GetDosDeviceTarget(string deviceObject)
	{
		string target = deviceObject.TrimEnd('\\');
		const string prefix = "\\\\?\\GLOBALROOT";
		if (target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
		{
			target = target.Substring(prefix.Length);
		}
		if (!target.StartsWith("\\Device\\", StringComparison.OrdinalIgnoreCase))
		{
			throw new InvalidOperationException("Unexpected VSS snapshot path: " + deviceObject);
		}
		return target;
	}

	private void MapSnapshotDrive(char driveLetter, string target)
	{
		string deviceName = char.ToUpperInvariant(driveLetter) + ":";
		if (!DefineDosDevice(DddRawTargetPath, deviceName, target))
		{
			throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not map VSS snapshot to drive " + deviceName);
		}
		Log("VSS snapshot mapped as " + deviceName + "\\");
	}

	// What a RUNNING operation has set up on this machine and owes the user an undo for: a VSS shadow copy, the
	// drive letter it is mapped behind, and the partial capture file it is writing. Each operation's finally
	// already does this - unless the window is closed mid-run, which the user is explicitly allowed to do. That
	// path kills the child process and tears the Dispatcher down, so no finally ever runs: the shadow copy stays
	// registered and keeps consuming shadow storage, the mapped letter survives the process (Explorer shows it
	// as a second, full copy of Windows), and a .wim.dfnew of up to half the used space sits on the backup
	// drive that nothing will ever resume or clean. Mirrored here so Window_Closing can undo all three.
	private string? _liveShadowId;

	private string? _liveShadowDosTarget;

	private char _liveShadowLetter;

	private string? _liveCapturePath;

	private void NoteLiveSnapshot(string? shadowId, char letter, string? dosTarget)
	{
		_liveShadowId = shadowId; _liveShadowLetter = letter; _liveShadowDosTarget = dosTarget;
	}

	private void ClearLiveSnapshot() { _liveShadowId = null; _liveShadowDosTarget = null; _liveCapturePath = null; }

	// Best-effort, synchronous and bounded: Window_Closing cannot await, and the process is seconds from exiting.
	private void ReleaseLiveOperationStateOnClose()
	{
		string? dos = _liveShadowDosTarget; char letter = _liveShadowLetter;
		string? id = _liveShadowId; string? partial = _liveCapturePath;
		ClearLiveSnapshot();
		if (!string.IsNullOrWhiteSpace(dos)) { try { UnmapSnapshotDrive(letter, dos!); } catch { } }
		if (!string.IsNullOrWhiteSpace(id))
		{
			try
			{
				string script = "$s = Get-WmiObject Win32_ShadowCopy | Where-Object { $_.ID -eq " + PsQuote(id!)
					+ " } | Select-Object -First 1; if ($null -ne $s) { $s.Delete() | Out-Null }";
				var psi = new ProcessStartInfo(ResolveSystemTool("powershell.exe"), "-NoProfile -Command " + QuoteArgument(script))
					{ UseShellExecute = false, CreateNoWindow = true };
				using Process? p = Process.Start(psi);
				p?.WaitForExit(20000);
			}
			catch { }
		}
		if (!string.IsNullOrWhiteSpace(partial)) { try { if (File.Exists(partial)) File.Delete(partial); } catch { } }
	}

	private void UnmapSnapshotDrive(char driveLetter, string target)
	{
		string deviceName = char.ToUpperInvariant(driveLetter) + ":";
		try
		{
			if (DefineDosDevice(DddRemoveDefinition | DddExactMatchOnRemove | DddRawTargetPath, deviceName, target))
			{
				Log("VSS snapshot drive unmapped: " + deviceName);
			}
		}
		catch (Exception ex)
		{
			Log("Snapshot drive cleanup skipped: " + ex.Message);
		}
	}

	// Restore a .wim backup (made by "Back up this PC to an image file") onto a drive and make it bootable.
	// Reuses the same layout + boot + portable-settings steps as the clone, but the source is a WIM file.
	private async Task RestoreWimToDriveAsync(string wimPath, DiskItem disk)
	{
		if (!File.Exists(wimPath))
		{
			throw new UserFacingException(L("ErrImageGone"));
		}
		if (PhysicalDiskOfPath(wimPath) == disk.Number)
		{
			throw new UserFacingException(L("ErrImageOnTarget"));
		}
		char currentTargetLetter = GetFirstUsableDriveLetter(disk);
		char bootLetter = GetFreeDriveLetter(currentTargetLetter);
		char windowsLetter = GetFreeDriveLetter(currentTargetLetter, bootLetter);
		string realRoot = windowsLetter + ":\\";
		string realWindowsFolder = Path.Combine(realRoot, "Windows");

		TryEnablePrivilege("SeBackupPrivilege");
		TryEnablePrivilege("SeRestorePrivilege");

		// Inspect the image BEFORE touching the disk: pick the latest restore point and learn how much
		// data it holds, so we can refuse a too-small target instead of formatting and then failing.
		SetStage(L("StgReadImage"), 2.0);
		string wimlibPath = await EnsureWimlibAsync();
		int imageIndex = 1;
		long imageBytes = 0, imageHardLinkBytes = 0, imageFileCount = 0;
		try
		{
			string info = await RunProcessCaptureAsync(wimlibPath, "info " + QuoteArgument(wimPath));
			var m = Regex.Match(info, @"Image Count:[ \t]*(\d+)", RegexOptions.IgnoreCase);
			if (m.Success && int.TryParse(m.Groups[1].Value, out int cnt) && cnt >= 1) imageIndex = cnt;
			string detail = await RunProcessCaptureAsync(wimlibPath, "info " + QuoteArgument(wimPath) + " " + imageIndex);
			var b = Regex.Match(detail, @"Total Bytes:[ \t]*([\d,]+)", RegexOptions.IgnoreCase);
			if (b.Success && long.TryParse(b.Groups[1].Value.Replace(",", ""), out long tb)) imageBytes = tb;
			var hl = Regex.Match(detail, @"Hard Link Bytes:[ \t]*([\d,]+)", RegexOptions.IgnoreCase);
			if (hl.Success && long.TryParse(hl.Groups[1].Value.Replace(",", ""), out long hlb)) imageHardLinkBytes = hlb;
			var fc = Regex.Match(detail, @"File Count:[ \t]*([\d,]+)", RegexOptions.IgnoreCase);
			if (fc.Success && long.TryParse(fc.Groups[1].Value.Replace(",", ""), out long fcount)) imageFileCount = fcount;
		}
		catch { }
		// Without the size and the restore-point count the capacity gate and the 2 TB gate do nothing and point 1 is restored whatever the file holds;
		// a failed query used to leave exactly those defaults and carry on to the erase.
		if (imageBytes <= 0) throw new UserFacingException(L("ErrWimInfoUnreadable"));

		// Capacity gate. The target is formatted with 64K NTFS clusters (see BuildRealNtfsUsbLayoutDiskpartScript), so
		// hundreds of thousands of Windows files each round up to a 64K cluster — the on-disk footprint runs well above
		// the image's logical "Total Bytes". Use a generous margin (25% + 512 MB for the boot partition) so a target
		// only marginally larger than the image isn't formatted and then failed with ENOSPC mid-apply.
		// The estimate itself (and why it is no longer a flat 1.25x) lives in WimApplyRequiredBytes. The message shows
		// what was REQUIRED, not the image size, so "Needed" is never smaller than the drive it refuses.
		long wimRequired = WimApplyRequiredBytes(imageBytes, imageHardLinkBytes, imageFileCount);
		if (imageBytes > 0 && disk.Size < wimRequired)
		{
			throw new UserFacingException(string.Format(L("ErrDriveTooSmall"),
				FormatBytes(wimRequired), FormatBytes(disk.Size)));
		}

		// The restore builds an MBR layout (BuildRealNtfsUsbLayoutDiskpartScript), whose single Windows partition tops out
		// near 2 TiB ((2^32-1)*512, minus the boot partition) no matter how big the target disk is. Compare the image's
		// LOGICAL content — the bytes actually written — against that partition ceiling, NOT the capacity gate's 1.25x
		// disk-headroom margin (which would wrongly reject a ~1.8 TiB image that fits fine). Content past the ceiling would
		// pass the disk.Size gate and then ENOSPC AFTER the wipe, so reject it here, before anything destructive.
		if (imageBytes > 0 && imageBytes > 2199023255040L - 512L * 1024 * 1024)
			throw new UserFacingException(L("ErrMbrTooBig"));

		// Target health gate before the destructive format.
		if (!await ConfirmTargetHealthAsync(disk))
		{
			Log("WIM restore cancelled by user after target health warning.");
			operationAbortedBeforeWrite = true;
			SetStage(L("StgCancelHealth"), 0.0);
			return;
		}

		// Verify the image's integrity BEFORE formatting the target — finding a corrupt backup AFTER erasing the
		// destination (often a dead-PC recovery) is the worst possible ordering. Read-only pass; throws on corruption.
		// The verify reads the whole image (16 minutes for 134 GB), so it gets its own slice of the bar (3..18%) and real
		// bytes from wimlib's progress lines, instead of one fixed 8% with an invented countdown.
		SetStage(L("StgVerifyBeforeWrite"), 3.0);
		_progressBand = (3.0, 18.0);
		_verifyExpectedGiB = imageBytes / 1073741824.0;   // the second pass reads the image's uncompressed content
		progressDoneGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
		try { await RunProcessCaptureAsync(wimlibPath, "verify " + QuoteArgument(wimPath)); }
		catch (Exception vex)
		{
			ThrowIfStoppedBeforeErase();   // a Stop killed the check: say so, do not blame the image
			throw new UserFacingException(L("ErrImageBadCheck") + Environment.NewLine + Environment.NewLine + L("ErrDetail") + Environment.NewLine + vex.Message);
		}
		progressDoneGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();   // the verify's bytes must not drive the format stage

		// The steps above take long enough for the drive to be unplugged and another to inherit its number.
		if (!await VerifyTargetDiskUnchangedAsync(disk)) { operationAbortedBeforeWrite = true; SetStage(L("StgCancelDiskChanged"), 0.0); return; }

		SetStage(L("StgFormatTarget"), 19.0);
		// Empty the disk first, and check it: a clean refused inside the script below would abort
		// everything after it and leave the drive blank. See CleanDiskAsync.
		ThrowIfStoppedBeforeErase();
		await RequireSameDiskAsync(disk);   // the check made before the confirmation is old by now
		await CleanDiskAsync(disk.Number);
		await RequireSameDiskAsync(disk);
		await RunDiskpartAsync(DiskpartScript.BuildRealNtfsUsbLayoutDiskpartScript(disk.Number, bootLetter, windowsLetter));   // deletes its temp script even if diskpart throws

		SetStage(L("StgRestoreToDrive"), 20.0);
		progressDoneGiB = 0.0;
		// imageBytes is the image's OWN uncompressed content size, read from it above for the capacity gate.
		// The old estimate - the compressed file's size times 1.8 - was 159.5 GiB for an image that wrote
		// 141.2 GB, so the bar stalled short of its band's top and the remaining-time countdown was computed
		// against a total a fifth too large. Fall back to the old guess only when the image would not say.
		progressTotalGiB = imageBytes > 0
			? Math.Max(1.0, imageBytes / 1073741824.0)
			: Math.Max(1.0, new FileInfo(wimPath).Length / 1073741824.0 * 1.8);
		progressSpeedMb = 0.0; _speedWindow.Clear();
		using (var pollCts = new CancellationTokenSource())
		{
			Task poll = PollPartitionUsedSpaceAsync(realRoot, pollCts.Token);
			// Target uses ":\\." (trailing dot), matching the internal-clone apply path, so the quoted path never ends
			// in '\' — belt-and-suspenders alongside the QuoteArgument fix (wimlib is known to accept this form).
			try { await RunProcessAsync(wimlibPath, "apply " + QuoteArgument(wimPath) + " " + imageIndex + " " + QuoteArgument(windowsLetter + ":\\.") + " --recover-data"); }
			finally { pollCts.Cancel(); try { await poll; } catch { } }
		}
		bool ok = File.Exists(Path.Combine(realWindowsFolder, "System32", "winload.efi")) &&
			File.Exists(Path.Combine(realWindowsFolder, "System32", "config", "SYSTEM"));
		if (!ok)
		{
			throw new InvalidOperationException("The image did not restore a complete Windows root (winload.efi / SYSTEM missing). The drive was formatted.");
		}

		// 82, not 80: the copy phase advances through the 40..82 band, and SetStage assigns the bar absolutely,
		// so any post-copy stage below 82 makes the bar visibly walk backwards at the very end of a long copy.
		SetStage(L("StgApplyPortable"), 82.0);
		string restoreRegOut = await ApplyPortableRegistrySettingsToRealCloneAsync(realWindowsFolder, BypassRequirementsWanted, BypassAccountWanted, portableMode: true);
		if (restoreRegOut.Contains("FAILED", StringComparison.OrdinalIgnoreCase))
			throw new InvalidOperationException("Portable registry preparation failed after restore — the drive would boot mis-configured:\r\n" + restoreRegOut);

		SetStage(L("StgMakeBootable"), 90.0);
		await RunBcdbootAsync(realWindowsFolder, bootLetter);
		EnsureUefiRemovableFallback(bootLetter);
		await FlushVolumesAsync(bootLetter, windowsLetter);
		Log("Image restored to Disk " + disk.Number + " and made bootable (BIOS + UEFI).");
	}

	// Attaches a VHDX/VHD READ-ONLY and mounts its Windows partition (the largest partition) at a free drive letter, so
	// the raw engine can read the backup image with no chance of modifying it. Throws on failure.
	// Live handle of the restore's read-only image attach. The attach is opened WITHOUT a permanent lifetime,
	// so closing this handle (or the process exiting, even on a crash) detaches the image — a leaked mount can
	// never keep the backup file locked again. The letter is remembered so cleanup can release it.
	private SafeFileHandle? vhdxRestoreHandle;

	private char vhdxRestoreLetter = '\0';

	private async Task<char> AttachVhdxReadOnlyAndAssignAsync(string vhdPath, char winLetter)
	{
		return await Task.Run(() =>
		{
			// A leftover mount (an interrupted run, or the user double-clicking the .vhdx in Explorer) holds the
			// file and would fail the attach with a sharing violation — clear it first, best-effort.
			VirtDisk.TryDetachByPath(vhdPath);
			SafeFileHandle handle = VirtDisk.AttachReadOnly(vhdPath, out int imageDiskNumber);
			try
			{
				// Volume arrival after the attach is asynchronous, and a multi-partition image can surface a data
				// partition before (or larger than) the Windows partition — so keep polling until the actual Windows
				// volume appears, and only give up (taking the largest volume) after the timeout so the caller's own
				// SYSTEM-hive check can report a precise message.
				string? volume = null;
				bool hasWindows = false;
				for (int i = 0; i < 40; i++)
				{
					volume = VirtDisk.FindWindowsVolumeOnDisk(imageDiskNumber, 1L << 30, out hasWindows);
					if (hasWindows) break;
					if (i == 6 && volume == null) VirtDisk.TryBringDiskOnline(imageDiskNumber);   // an offline SAN policy hides every volume
					Thread.Sleep(250);
				}
				if (volume == null)
					throw new UserFacingException(L("ErrVhdxNoWinPart"));
				// The attach suppressed automount (NO_DRIVE_LETTER), so the volume has no active letter — always
				// assign our own reserved letter (GetFreeDriveLetter picks Z..G, never a system letter like C:).
				VirtDisk.AssignDriveLetter(winLetter, volume);
				vhdxRestoreHandle = handle;
				vhdxRestoreLetter = winLetter;
				Log("VHDX attached read-only (native VirtDisk API): disk " + imageDiskNumber + " -> " + winLetter + ":");
				return winLetter;
			}
			catch
			{
				handle.Dispose(); // closing the handle detaches — a failed attach never leaks a mount
				throw;
			}
		});
	}

	private Task DetachDiskImageAsync(string vhdPath)
	{
		return Task.Run(() =>
		{
			if (vhdxRestoreLetter != '\0')
			{
				VirtDisk.RemoveDriveLetter(vhdxRestoreLetter); // also clears the mount manager's remembered assignment
				vhdxRestoreLetter = '\0';
			}
			if (vhdxRestoreHandle != null)
			{
				VirtDisk.Detach(vhdxRestoreHandle);
				vhdxRestoreHandle.Dispose();
				vhdxRestoreHandle = null;
			}
			VirtDisk.TryDetachByPath(vhdPath); // fallback for any mount this run did not create
		});
	}

	// Restore a VHDX/VHD backup (made by "Export VHDX") onto a drive and make it bootable. Unlike the .wim restore
	// (file-level wimlib/DISM, which antivirus can block per-file), this reads the image with the RAW engine — the same
	// engine that makes "Clone This PC" faithful: AV-transparent, and it preserves ACLs, hardlinks, reparse points,
	// alternate data streams, EFS and WOF-compressed files bit-faithfully. Reuses the clone's layout + boot steps.
	private async Task RestoreVhdxToDriveAsync(string vhdPath, DiskItem disk)
	{
		if (!File.Exists(vhdPath))
			throw new UserFacingException(L("ErrImageGone"));
		if (PhysicalDiskOfPath(vhdPath) == disk.Number)
			throw new UserFacingException(L("ErrImageOnTarget"));

		char currentTargetLetter = GetFirstUsableDriveLetter(disk);
		char bootLetter = GetFreeDriveLetter(currentTargetLetter);
		char windowsLetter = GetFreeDriveLetter(currentTargetLetter, bootLetter);
		char vhdxWinLetter = GetFreeDriveLetter(currentTargetLetter, bootLetter, windowsLetter);
		string realRoot = windowsLetter + ":\\";
		string realWindowsFolder = Path.Combine(realRoot, "Windows");

		TryEnablePrivilege("SeBackupPrivilege");
		TryEnablePrivilege("SeRestorePrivilege");
		TryEnablePrivilege("SeSecurityPrivilege");
		TryEnablePrivilege("SeTakeOwnershipPrivilege");
		TryEnablePrivilege("SeCreateSymbolicLinkPrivilege");

		// The real capacity + MBR-ceiling gate runs AFTER the read-only attach below, where the VHDX's ACTUAL used data can
		// be measured. The .vhdx file size is wrong for a FIXED VHDX (its file is the full provisioned size), so gating on
		// it here would refuse a large-but-nearly-empty image that easily fits. imageBytes is kept only for the progress total.
		long imageBytes = 0; try { imageBytes = new FileInfo(vhdPath).Length; } catch { }

		if (!await ConfirmTargetHealthAsync(disk))
		{
			Log("VHDX restore cancelled by user after target health warning.");
			operationAbortedBeforeWrite = true;
			SetStage(L("StgCancelHealth"), 0.0);
			return;
		}

		internalOperationStopped = false;
		bool attached = false;
		try
		{
			// 1. Attach the VHDX READ-ONLY and mount its Windows volume — the source we copy FROM. Read-only guarantees
			//    the backup image is never modified by the restore.
			SetStage(L("StgOpenVhdx"), 8.0);
			attached = true; // set BEFORE the call: if the image mounts but a later attach step throws, the finally must still detach it
			vhdxWinLetter = await AttachVhdxReadOnlyAndAssignAsync(vhdPath, vhdxWinLetter);
			string vhdxWinRoot = vhdxWinLetter + ":\\";
			if (!File.Exists(Path.Combine(vhdxWinRoot, "Windows", "System32", "config", "SYSTEM")))
				throw new UserFacingException(L("ErrImageNoWindows"));

			// Capacity + MBR-ceiling gate, now that the image is mounted so we can measure its ACTUAL used data (not the
			// .vhdx file size — a fixed VHDX's file is its full provisioned size, far bigger than the data the raw engine
			// actually copies). Reject a too-small target OR content past the ~2 TiB single-partition MBR ceiling BEFORE the
			// destructive format, so the copy can't ENOSPC after the wipe. If used space can't be read, fall through — the
			// post-copy DiskFull check still guards it.
			long vhdxUsedBytes = 0;
			try
			{
				var vhdxWinDrive = new DriveInfo(vhdxWinLetter + ":\\");
				vhdxUsedBytes = vhdxWinDrive.TotalSize - vhdxWinDrive.TotalFreeSpace;
				if (vhdxUsedBytes > 0 && disk.Size < (long)(vhdxUsedBytes * 1.25) + 512L * 1024 * 1024)
					throw new UserFacingException(string.Format(L("ErrDriveTooSmall"),
						FormatBytes(vhdxUsedBytes), FormatBytes(disk.Size)));
				if (vhdxUsedBytes > 2199023255040L - 512L * 1024 * 1024)
					throw new UserFacingException(L("ErrMbrTooBig"));
			}
			catch (InvalidOperationException) { throw; }
			catch { }

			// 2. Format the target with the same GPT layout the WIM restore / clone use.
			// The steps above take long enough for the drive to be unplugged and another to inherit its number.
			if (!await VerifyTargetDiskUnchangedAsync(disk)) { operationAbortedBeforeWrite = true; SetStage(L("StgCancelDiskChanged"), 0.0); return; }

			SetStage(L("StgFormatTarget"), 12.0);
			// Empty the disk first, and check it: a clean refused inside the script below would abort
			// everything after it and leave the drive blank. See CleanDiskAsync.
			ThrowIfStoppedBeforeErase();
			await RequireSameDiskAsync(disk);   // the check made before the confirmation is old by now
			await CleanDiskAsync(disk.Number);
			await RequireSameDiskAsync(disk);
			await RunDiskpartAsync(DiskpartScript.BuildRealNtfsUsbLayoutDiskpartScript(disk.Number, bootLetter, windowsLetter));
			if (!Directory.Exists(realRoot))
				throw new InvalidOperationException("The target Windows partition (" + windowsLetter + ":) did not mount after formatting.");

			// 3. FAITHFUL raw copy from the VHDX's Windows volume to the target's Windows partition.
			SetStage(L("StgRestoreRaw"), 20.0);
			progressDoneGiB = 0.0; progressPrevGiB = 0.0;
			// Prefer the VHDX's real used data for the progress total; imageBytes (the .vhdx file size) over-states a fixed
			// VHDX, leaving the bar stuck low. Fall back to imageBytes if the used space couldn't be read above.
			progressTotalGiB = Math.Max(1.0, (vhdxUsedBytes > 0 ? vhdxUsedBytes : imageBytes) / 1073741824.0); _progressBand = (20.0, 90.0);
			ProgressBar.Value = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
			operationStopwatch.Restart(); operationTimer.Start();
			RawCloneStats? rawStats = null;
			using (var rawPollCts = new CancellationTokenSource())
			{
				Task rawPoll = PollPartitionUsedSpaceAsync(realRoot, rawPollCts.Token, rawEngine: true);
				_suppressLineProgress = true;
				try { rawStats = await RawNtfsWriteCloneAsync(vhdxWinLetter, windowsLetter, realRoot); }
				finally { _suppressLineProgress = false; rawPollCts.Cancel(); try { await rawPoll; } catch { } }
			}
			if (stopRequested || internalOperationStopped)
				throw new StoppedException(L("OpStoppedPartial"));
			if (rawStats != null && rawStats.DiskFull > 0)
				throw new UserFacingException(L("ErrOutOfSpaceTarget"));
			bool copyOk = File.Exists(Path.Combine(realWindowsFolder, "System32", "winload.efi"))
				&& File.Exists(Path.Combine(realWindowsFolder, "System32", "config", "SYSTEM"));
			if (!copyOk)
				throw new InvalidOperationException("The restore did not produce a complete Windows root (winload.efi / SYSTEM missing). The drive was formatted.");
			ProgressBar.Value = 88.0;

			// 4. Portable-registry post-processing + first-boot answer file (same pass as the clone / WIM restore).
			SetStage(L("StgApplyPortable"), 90.0);
			string regOut = await ApplyPortableRegistrySettingsToRealCloneAsync(realWindowsFolder,
				BypassRequirementsWanted, BypassAccountWanted, portableMode: true);
			if (regOut.Contains("FAILED", StringComparison.OrdinalIgnoreCase))
				throw new InvalidOperationException("Portable registry preparation failed after restore — the drive would boot mis-configured:\r\n" + regOut);
			WritePortableUnattend(realWindowsFolder);

			// 5. Make the drive bootable (BIOS + UEFI).
			SetStage(L("StgMakeBootable"), 95.0);
			await RunBcdbootAsync(realWindowsFolder, bootLetter);
			EnsureUefiRemovableFallback(bootLetter);

			// 6. Apply owners/ACLs LAST (after registry + bcdboot), read from the VHDX source.
			try { await RawNtfsApplySecurityAsync(vhdxWinLetter, realRoot); }
			catch (Exception secEx) { Log("WARNING: Fast Clone permission pass failed: " + secEx.Message + " (the drive is usable; permissions may be default)."); }

			await FlushVolumesAsync(bootLetter, windowsLetter);
			progressDoneGiB = progressTotalGiB;
			ProgressBar.Value = 100.0;
			if (ProgressPercentText != null) ProgressPercentText.Text = "100%";
			// Regions the raw engine couldn't read from the VHDX source and zero-filled — the restore is complete in size
			// but those bytes are lost, so don't claim a "faithful" copy, and warn the user (restore has no dialog of its
			// own; the shared success tail would otherwise report a plain success).
			long restoreZeroFilled = rawStats != null ? rawStats.RunShortfalls + rawStats.ReadShortfalls : 0;
			Log("VHDX image restored to Disk " + disk.Number + (restoreZeroFilled > 0 ? $" (WITH {restoreZeroFilled} zero-filled unreadable region(s) — NOT byte-faithful)" : " (faithful raw copy)") + " and made bootable (BIOS + UEFI).");
			if (restoreZeroFilled > 0)
				MessageBox.Show(string.Format(L("MbRawZeroFilled"), restoreZeroFilled), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Warning);
			// rawStats.Errors counts files the engine could NOT copy at all — a different failure from the zero-filled
			// regions above, and the one the winload.efi/SYSTEM spot-check cannot see (it only proves those two files
			// arrived). The clone path already surfaces this via MbCloneFilesSkipped; restore was silent, so a drive
			// missing an arbitrary set of files was reported as a plain success.
			long restoreErrors = rawStats?.Errors ?? 0;
			if (restoreErrors > 0)
			{
				Log($"WARNING: {restoreErrors} file(s) could not be restored (torn source records / write errors) — the drive is INCOMPLETE and may not boot correctly.");
				MessageBox.Show(string.Format(L("MbCloneFilesSkipped"), restoreErrors).TrimStart(), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Warning);
			}
		}
		finally
		{
			operationTimer.Stop(); operationStopwatch.Stop();
			if (attached)
			{
				try { await DetachDiskImageAsync(vhdPath); }
				catch (Exception dex) { Log("WARNING: could not detach the VHDX image cleanly: " + dex.Message); }
			}
		}
	}

	private async Task ApplyFfuAsync(string path, DiskItem disk)
	{
		if (!Path.GetExtension(path).Equals(".ffu", StringComparison.OrdinalIgnoreCase))
		{
			throw new UserFacingException(L("ErrFfuExtension"));
		}

		// The .ffu must NOT live on the disk we're about to rewrite: DISM /Apply-FFU cleans the whole PhysicalDrive,
		// which would erase the image mid-restore — destroying the backup AND corrupting the target. (The WIM path
		// already guards this at RestoreWimToDriveAsync; the FFU path was missing it.)
		if (PhysicalDiskOfPath(path) == disk.Number)
		{
			throw new UserFacingException(L("ErrImageOnTarget"));
		}

		// Validate the .ffu parses as a real FFU BEFORE the destructive apply. DISM /Apply-FFU cleans the whole
		// PhysicalDrive first, so discovering an unreadable/incomplete image AFTER the wipe is the worst ordering. This
		// reads only the FFU header/metadata — a lighter check than the WIM path's full-data wimlib-verify — but it still
		// catches a truncated or non-FFU file before any damage. A non-zero exit throws, so we abort before the wipe.
		SetStage(L("StgVerifyBeforeWrite"), 4.0);
		// FFU (like VHDX) requires /Index:1 with /Get-ImageInfo — without it DISM errors on a valid single-image FFU.
		try { await RunProcessCaptureAsync("dism.exe", "/Get-ImageInfo /ImageFile:" + QuoteArgument(path) + " /Index:1"); }
		catch (Exception vex)
		{
			ThrowIfStoppedBeforeErase();   // a Stop killed the check: say so, do not blame the image
			throw new UserFacingException(L("ErrFfuUnreadable")
				+ Environment.NewLine + Environment.NewLine + L("ErrDetail") + Environment.NewLine
				+ vex.Message);
		}

		// Capacity: an FFU is a whole-disk block image that DISM restores at the ORIGINAL captured disk's geometry, so the
		// target must be at least as large as THAT disk — not the (far smaller) compressed .ffu file. DriveForge can't read
		// the captured-disk size from an arbitrary .ffu, so a byte gate here would give false reassurance; make it the
		// user's informed decision. If the target is too small, DISM fails AFTER the clean (target already wiped), so this
		// confirmation is the only safeguard.
		if (!headlessRun && MessageBox.Show(
				string.Format(L("MbFfuSizeWarn"), FormatBytes(disk.Size)),
				"DriveForge", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
		{
			Log("FFU restore cancelled at the size confirmation.");
			operationAbortedBeforeWrite = true;
			SetStage(L("StgCancelHealth"), 0.0);
			return;
		}

		// Target health gate before the destructive write.
		if (!await ConfirmTargetHealthAsync(disk))
		{
			Log("FFU restore cancelled by user after target health warning.");
			operationAbortedBeforeWrite = true;
			SetStage(L("StgCancelHealth"), 0.0);
			return;
		}

		SetStage(L("StgRestoreFullClone"), 8.0);
		// DISM /Apply-FFU emits no line-based progress, so show an honest moving (indeterminate) bar with a ticking Elapsed during the write.
		// try/finally: on a DISM failure (the documented common one — a target smaller than the captured disk — fails
		// AFTER the clean) the bar used to stay indeterminate, and UpdateProgressStats blanks the percent label in that
		// mode, so the error dialog appeared beside a completely empty label.
		ProgressBar.IsIndeterminate = true;
		ThrowIfStoppedBeforeErase();
		await RequireSameDiskAsync(disk);   // DISM addresses the disk by number and erases it whole: prove it is still the one that was confirmed
		try { await RunProcessAsync("dism.exe", $"/Apply-FFU /ImageFile:\"{path}\" /ApplyDrive:\\\\.\\PhysicalDrive{disk.Number}"); }
		finally { ProgressBar.IsIndeterminate = false; }

		// Post-restore check: rescan and confirm the image produced partitions on the target.
		SetStage(L("StgVerifyRestoredClone"), 90.0);
		string partCheck = await RunProcessCaptureAsync("powershell.exe",
			"-NoProfile -Command " + QuoteArgument(
				$"(Get-Partition -DiskNumber {disk.Number} -ErrorAction SilentlyContinue | Measure-Object).Count"));
		bool restoredOk = int.TryParse(partCheck.Trim(), out int partCount) && partCount > 0;
		if (!restoredOk)
		{
			throw new UserFacingException(L("ErrFfuNoPartitions"));
		}
		Log($"Full clone restored to PhysicalDrive{disk.Number} — {partCount} partition(s) present after restore.");
	}

	// wimlib is cached under %LOCALAPPDATA%, which every program running as this user can write to - and DriveForge
	// is requireAdministrator, so it starts wimlib-imagex.exe ELEVATED. The old code hashed the zip once, on the
	// first extraction, and from then on handed back whatever exe it found in that folder without ever looking at it
	// again. A program with no privileges at all could drop its own binary there and wait for the next clone to run
	// it as Administrator.
	//
	// Hashing only the exe would not have closed it either: wimlib-imagex.exe imports libwim-15.dll, Windows
	// resolves that from the exe's own directory before anywhere else, and replacing the DLL alone buys the same
	// elevated execution with the exe left untouched and still matching. Both files are therefore pinned, and both
	// are checked on EVERY call, at fixed paths rather than by searching the tree for anything named
	// wimlib-imagex.exe - that search returned the first match in enumeration order, which an attacker chooses.
	//
	// The check reads each file through a handle opened with FileShare.Read, which denies writes and deletes to
	// everyone else, and those handles stay open for the rest of the session. That is what makes the answer still
	// true by the time CreateProcess opens the file: without it there is a gap between "we hashed it" and "Windows
	// executed it", and the whole point of the fix is that no such gap exists. Measured, because it is not obvious:
	// holding both handles this way does NOT stop the exe running or the DLL loading.
	//
	// Anything that fails the check is not repaired in place. The folder is deleted whole and laid down again from
	// the copy embedded in this executable, because a directory someone has tampered with may hold more than the two
	// files we know to look at.
	private const string WimlibImagexSha256 = "401BF99D6DEC2B749B464183F71D146327AE0856A968C309955F71A0C398A348";

	private const string WimlibDllSha256 = "6480B53D4ECD4423AF9E100FE15E3D2C3D114EFF33FBA07977E46C1AB124342E";

	private FileStream? wimlibExeHandle;

	private FileStream? wimlibDllHandle;

	private string? wimlibVerifiedPath;

	private async Task<string> EnsureWimlibAsync()
	{
		string toolRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DriveForge", "Tools", "wimlib");
		string exePath = Path.Combine(toolRoot, "wimlib-imagex.exe");
		string dllPath = Path.Combine(toolRoot, "libwim-15.dll");

		// Verified earlier in this session AND still held open, so it cannot have changed since. No re-hash needed:
		// the handles are the guarantee, not the memory of having checked.
		if (wimlibVerifiedPath != null && wimlibExeHandle != null && wimlibDllHandle != null) return wimlibVerifiedPath;

		if (TryLockVerifiedWimlib(exePath, dllPath))
		{
			Log("Clone engine verified against its pinned SHA-256 and locked against modification.");
			return wimlibVerifiedPath!;
		}

		// Missing, incomplete, or not what we shipped. Start again from nothing.
		ReleaseWimlibHandles();
		if (Directory.Exists(toolRoot))
		{
			Log("Cached clone engine failed its integrity check - discarding it and extracting a fresh copy.");
			TryDeleteDirectory(toolRoot);
		}
		Directory.CreateDirectory(toolRoot);
		string zipPath = Path.Combine(toolRoot, "wimlib.zip");
		SetStage(L("StgPrepStream"), 5.0);
		const string ExpectedWimlibSha256 = "6D99E242BFBC6D36FC987D433D63772180551B7F2D8DE43E9561535A3E2C16D8";

		// Offline-first: wimlib ships embedded inside the app, so no download is needed. Extract it from the
		// embedded resource; only fall back to a one-time download if the embedded copy is somehow missing.
		bool fromEmbedded = false;
		using (Stream? res = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("DriveForge.wimlib.zip"))
		{
			if (res != null)
			{
				using (var fileOut = File.Create(zipPath)) { await res.CopyToAsync(fileOut); }
				fromEmbedded = true;
				Log("Clone engine loaded from the embedded copy (no download needed).");
			}
		}
		if (!fromEmbedded)
		{
			Log("Embedded clone engine not found — downloading once from wimlib.net.");
			using HttpClient client = new HttpClient();
			client.Timeout = TimeSpan.FromMinutes(10L);
			await File.WriteAllBytesAsync(zipPath, await client.GetByteArrayAsync("https://wimlib.net/downloads/wimlib-1.14.4-windows-x86_64-bin.zip"));
		}
		string actualSha256;
		using (var sha = System.Security.Cryptography.SHA256.Create())
		using (var stream = File.OpenRead(zipPath))
		{
			actualSha256 = Convert.ToHexString(sha.ComputeHash(stream));
		}
		if (!string.Equals(actualSha256, ExpectedWimlibSha256, StringComparison.OrdinalIgnoreCase))
		{
			TryDeleteFile(zipPath);
			throw new UserFacingException(L("ErrEngineChecksum")
				+ Environment.NewLine + Environment.NewLine + L("ErrDetail") + Environment.NewLine
				+ "Expected SHA-256: " + ExpectedWimlibSha256 + Environment.NewLine
				+ "Actual SHA-256: " + actualSha256);
		}
		Log("Clone engine integrity verified (SHA-256 matches the official wimlib 1.14.4 build).");
		ZipFile.ExtractToDirectory(zipPath, toolRoot, overwriteFiles: true);
		if (!TryLockVerifiedWimlib(exePath, dllPath))
		{
			throw new UserFacingIoException(string.Format(L("ErrEngineExtract"), toolRoot));
		}
		Log("Streaming clone engine prepared and locked: " + wimlibVerifiedPath);
		return wimlibVerifiedPath!;
	}

	// Opens both files denying write and delete to everyone else, hashes them THROUGH those same handles, and keeps
	// the handles only if both match. Reading through the locked handle is the point: a separate File.ReadAllBytes
	// would hash one copy of the file and execute whatever happened to be there afterwards.
	//
	// A failure here is never an error to report - it only means "not the copy we shipped", whether because the file
	// is absent, truncated, replaced, or held open for writing by someone else. Every one of those is answered the
	// same way, by throwing the folder away and extracting again.
	private bool TryLockVerifiedWimlib(string exePath, string dllPath)
	{
		FileStream? exe = null;
		FileStream? dll = null;
		try
		{
			if (!File.Exists(exePath) || !File.Exists(dllPath)) return false;
			exe = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read);
			dll = new FileStream(dllPath, FileMode.Open, FileAccess.Read, FileShare.Read);
			if (!FileHashMatches(exe, WimlibImagexSha256)) return false;
			if (!FileHashMatches(dll, WimlibDllSha256)) return false;
			ReleaseWimlibHandles();
			wimlibExeHandle = exe;
			wimlibDllHandle = dll;
			wimlibVerifiedPath = exePath;
			exe = null;
			dll = null;
			return true;
		}
		catch (IOException) { return false; }
		catch (UnauthorizedAccessException) { return false; }
		finally
		{
			exe?.Dispose();
			dll?.Dispose();
		}
	}

	private static bool FileHashMatches(FileStream stream, string expectedSha256)
	{
		stream.Position = 0L;
		using var sha = System.Security.Cryptography.SHA256.Create();
		string actual = Convert.ToHexString(sha.ComputeHash(stream));
		stream.Position = 0L;
		return string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase);
	}

	private void ReleaseWimlibHandles()
	{
		wimlibExeHandle?.Dispose();
		wimlibDllHandle?.Dispose();
		wimlibExeHandle = null;
		wimlibDllHandle = null;
		wimlibVerifiedPath = null;
	}

	private async Task StreamCloneWithWimlibAsync(string wimlibPath, string sourceRoot, char windowsLetter, string configPath)
	{
		string source = sourceRoot.TrimEnd('\\') + "\\.";
		string target = windowsLetter + ":\\.";
		int threadCount = Math.Max(2, Math.Min(Environment.ProcessorCount, 8));
		// Run capture and apply as two processes joined by an IN-PROCESS pipe (capture stdout -> apply stdin) so we can
		// check BOTH exit codes. A cmd `A | B` only exposes B's (apply's) code, and apply's --recover-data downgrades a
		// truncated stream to a non-fatal success — so a wimlib CAPTURE failure would otherwise finalize an INCOMPLETE
		// clone as a success. Here a nonzero CAPTURE code fails the whole clone. ProcessStartInfo.ArgumentList quotes
		// each argument for CreateProcess, so paths with spaces need no manual quoting.
		var capPsi = new ProcessStartInfo { FileName = wimlibPath, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
		foreach (var a in new[] { "capture", source, "-", "Current Windows", "Captured by DriveForge", "--pipable", "--compress=none", "--threads=" + threadCount, "--config=" + configPath }) capPsi.ArgumentList.Add(a);
		var appPsi = new ProcessStartInfo { FileName = wimlibPath, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
		foreach (var a in new[] { "apply", "-", "1", target, "--recover-data" }) appPsi.ArgumentList.Add(a);
		using var cap = Process.Start(capPsi) ?? throw new InvalidOperationException("Could not start wimlib capture.");
		using var app = Process.Start(appPsi) ?? throw new InvalidOperationException("Could not start wimlib apply.");
		// Join the activeProcess contract with APPLY — the half that writes to the target disk. Neither process was
		// registered before, so for the whole multi-hundred-gigabyte clone both Stop and Window_Closing's kill path
		// (line 888) had nothing to reach: Stop showed "Stopping..." and the clone carried on writing, and closing
		// the app left two wimlib processes still writing to the drive. Killing apply breaks the pipe, which brings
		// capture down with it; the finally makes sure of it either way.
		Process? previousActive = activeProcess;
		activeProcess = app;
		string capStdErr, appStdErr;
		try
		{
			// Drain both stderr streams concurrently so neither process blocks on a full pipe, and pump capture -> apply.
			Task<string> capErr = cap.StandardError.ReadToEndAsync();
			Task<string> appErr = app.StandardError.ReadToEndAsync();
			Task appOut = TrackApplyOutputAsync(app.StandardOutput);
			try { await cap.StandardOutput.BaseStream.CopyToAsync(app.StandardInput.BaseStream); }
			catch (IOException)
			{
				// apply exited early (broken pipe) — its exit code below tells the real story. Kill capture HERE,
				// not in the finally: nothing drains its stdout once the pump stops, so it blocks on a full pipe
				// and the WaitForExitAsync just below never returns. That would hang the whole operation on the
				// one path this most needs to work — the user pressing Stop.
				try { if (!cap.HasExited) cap.Kill(entireProcessTree: true); } catch { }
			}
			finally { try { app.StandardInput.Close(); } catch { } }
			await cap.WaitForExitAsync();
			await app.WaitForExitAsync();
			await appOut;
			capStdErr = await capErr; appStdErr = await appErr;
		}
		finally
		{
			// Capture has no owner of its own, so a Stop that killed apply must not leave it orphaned.
			try { if (!cap.HasExited) cap.Kill(entireProcessTree: true); } catch { }
			if (ReferenceEquals(activeProcess, app)) activeProcess = previousActive;
		}
		if (cap.ExitCode != 0)
			throw new InvalidOperationException($"wimlib capture failed (exit {cap.ExitCode}) — the clone would be incomplete, so it was aborted. {capStdErr.Trim()}");
		if (app.ExitCode != 0)
			throw new InvalidOperationException($"wimlib apply failed (exit {app.ExitCode}). {appStdErr.Trim()}");
	}

	// The apply half of the piped clone prints what it has written; without reading it the clone only has a guess.
	private async Task TrackApplyOutputAsync(StreamReader output)
	{
		while (await output.ReadLineAsync() is { } line)
			_ = Dispatcher.BeginInvoke((Action)(() => TrackExtractedBytes(line)));
	}

	// Microsoft-engine (DISM/WIMGAPI) CAPTURE — the classic image-capture approach. Reads the VSS snapshot into a temporary WIM on
	// a scratch drive. DISM is a signed Windows component, so real-time antivirus does NOT scan its reads the way it
	// scans third-party wimlib — this does not crawl on WinSxS with an AV active. It runs BEFORE the target is
	// formatted and verifies the image before returning, so a bad/incomplete capture is caught while the target is
	// still untouched (never leaves the user with a wiped drive and no image). File-level, so it fits a smaller target.
	private async Task<string> DismCaptureToWimAsync(string sourceRoot, string scratchDir)
	{
		string wimPath = Path.Combine(scratchDir, $"driveforge-clone-{Guid.NewGuid():N}.wim");
		string configPath = Path.Combine(ElevatedTemp.Path, $"driveforge-dism-config-{Guid.NewGuid():N}.ini");
		await File.WriteAllTextAsync(configPath, BuildCaptureConfig(), Encoding.ASCII); // WimScript.ini [ExclusionList] is DISM's native /ConfigFile format
		try
		{
			SetStage(L("StgCaptureMs"), 12.0);
			Log("DISM engine: capturing the VSS snapshot to " + wimPath + " — Microsoft's imaging is not slowed by antivirus. This runs before the target is touched.");
			// Keep the bar in a low band during capture: DISM prints its own %, but letting it drive the bar to 82%
			// then rewinding when apply starts reads as a malfunction. Poll nothing here (the target isn't written yet).
			_suppressLineProgress = true;
			try
			{
				// NOTE: /CaptureDir must NOT be quoted. It's a single-letter DOS device (e.g. "X:\"), and quoting a
				// path that ends in '\' makes the trailing \" escape the closing quote — DISM then mis-parses every
				// later argument (error 87). Unquoted is safe here (no spaces).
				await RunProcessAsync("dism.exe",
					"/Capture-Image /ImageFile:" + QuoteArgument(wimPath) +
					" /CaptureDir:" + sourceRoot.TrimEnd('\\') + "\\" +
					" /Name:" + QuoteArgument("Current Windows") +
					" /ConfigFile:" + QuoteArgument(configPath) + " /Compress:fast");
			}
			finally { _suppressLineProgress = false; }
			// Verify the captured image BEFORE the caller formats the target — a bad capture must not wipe the drive.
			SetStage(L("StgVerifyCaptured"), 16.0);
			await RunProcessAsync("dism.exe", "/Get-WimInfo /WimFile:" + QuoteArgument(wimPath) + " /Index:1");
			Log("DISM engine: capture finished and its header and image list were read; every stream is checked next.");
			return wimPath;
		}
		catch
		{
			TryDeleteFile(wimPath); // capture failed — drop the partial WIM (the target is still untouched)
			throw;
		}
		finally { TryDeleteFile(configPath); }
	}

	// `dism /Get-WimInfo` reads an image's header and metadata and nothing else: a capture whose compressed file data
	// is damaged passes it. The captured image is therefore read back in full with `wimlib verify` - the same check a
	// backup gets - before the caller formats the target, so a bad capture is still found while the drive is untouched.
	// The copy tool is the one the apply step needs anyway, and it is already verified and locked before the erase.
	private async Task VerifyDismCaptureAsync(FullRootCloneState st)
	{
		SetStage(L("StgVerifyCaptured"), 16.0);
		st.WimlibPath = await EnsureWimlibAsync();
		Log("DISM engine: reading back every stream of the captured image (wimlib verify). The target is still untouched.");
		if (await WimIsValidAsync(st.WimlibPath, st.DismWimPath!))
		{
			Log("DISM engine: captured image verified in full. Safe to format the target now.");
			return;
		}
		TryDeleteFile(st.DismWimPath!); st.DismWimPath = null;
		throw new UserFacingIoException(L("ErrDismWimVerify"));
	}

	// Apply the DISM-captured WIM onto the target with WIMLIB, not dism.exe. wimlib's apply tolerates the
	// security-descriptor / integrity-label quirks that make dism.exe /Apply-Image fail with error 1299 on some
	// live-captured Windows installs, and --recover-data continues past a non-fatal file. The antivirus-crawl problem
	// was on the CAPTURE (reading the source's WinSxS) — which DISM already handled — not on writing a local WIM to a
	// fresh target, so this stays fast. Polls the target's growing used-space for a live bar.
	private async Task DismApplyWimAsync(string wimPath, string wimlibPath, char windowsLetter, string targetRoot)
	{
		SetStage(L("StgApplyWin"), 45.0);
		progressDoneGiB = 0.0;
		progressTotalGiB = CopyTotalGiB();
		progressSpeedMb = 0.0; _speedWindow.Clear();
		using var pollCts = new CancellationTokenSource();
		Task poll = PollPartitionUsedSpaceAsync(targetRoot, pollCts.Token);
		_suppressLineProgress = true;
		try
		{
			// Target dir uses ":\\." (trailing dot, not "X:\") — a quoted path ending in '\' would have its \" escape
			// the closing quote, so wimlib would see "X:\" --recover-data"" as one bad dir name (status c0000033).
			await RunProcessAsync(wimlibPath,
				"apply " + QuoteArgument(wimPath) + " 1 " + QuoteArgument(windowsLetter + ":\\.") + " --recover-data");
		}
		finally { _suppressLineProgress = false; pollCts.Cancel(); try { await poll; } catch { } }
	}

	// Pick a folder for the temporary capture WIM: a fixed (non-removable) drive, NOT on the clone TARGET disk
	// (compared by physical disk number, so a freshly-created empty target partition can't win on free space), that
	// has at least requiredBytes free. Returns "" when no drive has room — the caller then falls back to the no-temp
	// wimlib pipe engine so a nearly-full PC can still clone.
	private static string PickScratchDirForWim(int targetDiskNumber, long requiredBytes)
	{
		try
		{
			DriveInfo? best = DriveInfo.GetDrives()
				.Where(d => d.DriveType == DriveType.Fixed && d.IsReady
					&& PhysicalDiskOfPath(d.RootDirectory.FullName) != targetDiskNumber
					&& d.AvailableFreeSpace >= requiredBytes)
				.OrderByDescending(d => d.AvailableFreeSpace)
				.FirstOrDefault();
			return best?.RootDirectory.FullName ?? "";
		}
		catch { return ""; }
	}

	// True when a wimlib capture aborted because it couldn't OPEN/READ a file (exit 47 / Access Denied). Real-time
	// antivirus commonly blocks the third-party wimlib exe from reading a protected / being-scanned file; an EFS file
	// or an exclusively-locked file causes the same. Used to decide whether to retry the capture with DISM (AV-trusted).
	private static bool IsWimlibReadFailure(Exception ex) =>
		ex.Message.Contains("code 47") || ex.Message.Contains("Failed to open", StringComparison.OrdinalIgnoreCase)
		|| ex.Message.Contains("Can't open", StringComparison.OrdinalIgnoreCase)
		|| ex.Message.Contains("denied", StringComparison.OrdinalIgnoreCase);   // wimlib "Access Denied" AND DISM "Access is denied"

	// After a DISM /Capture-Image access-denied failure, dism.log names the exact file it couldn't read (wimlib only
	// logs an opaque inode number). Extract the most recent such path so the failure message can tell the user WHICH
	// file to unquarantine / exclude / delete — typically an unsigned build artifact the antivirus has locked (e.g. a
	// freshly-built .exe under bin\Release\...\publish).
	private static string TryGetDismBlockedPath(char shadowLetter, string? realDrive = null)
	{
		try
		{
			string dismLog = Path.Combine(Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows", "Logs", "DISM", "dism.log");
			if (!File.Exists(dismLog) || new FileInfo(dismLog).Length > 64L * 1024 * 1024) return "";
			string found = "";
			foreach (string line in File.ReadLines(dismLog))
			{
				var m = Regex.Match(line, @"PID=\d+\s+(.+?)\s+\(HRESULT=0x80070005\)");
				if (m.Success) found = m.Groups[1].Value.Trim();   // keep the last (most recent) match
			}
			// Map the VSS snapshot drive letter back to the real system drive so the path is recognizable to the user.
			if (found.Length > 2 && char.ToUpperInvariant(found[0]) == char.ToUpperInvariant(shadowLetter) && found[1] == ':')
				found = (realDrive ?? Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd('\\') + found.Substring(2);
			return found;
		}
		catch { return ""; }
	}

	// FAT32 stops at 4 GB per file. Without this an image capture runs for a long time and then fails on the limit.
	private static bool TooBigForFileSystem(string? fileSystem, long bytes) =>
		string.Equals(fileSystem, "FAT32", StringComparison.OrdinalIgnoreCase) && bytes > uint.MaxValue;

	private bool BlockedByFat32(string path, long bytes)
	{
		string? fileSystem = null;
		try { fileSystem = new DriveInfo(Path.GetPathRoot(path) ?? "").DriveFormat; } catch { }
		if (!TooBigForFileSystem(fileSystem, bytes)) return false;
		MessageBox.Show(L("MbFat32FileLimit"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation);
		return true;
	}

	// Backup: capture the running Windows to a compressed .wim image file (VSS snapshot). Uses wimlib (LZX + incremental
	// append); on a wimlib read-failure (typically real-time antivirus blocking its reads) a full backup retries with the
	// AV-trusted Microsoft engine (DISM). No disk is formatted. Restorable from the sidebar's "Restore image"
	// task (SbRestoreT) - NOT via the ModeBox item of that name, which no user can see.
	private async Task BackupThisPcToImageAsync(string? unattendedPath = null)
	{
		_lastBackup = null;
		if (!IsAdministrator())
		{
			Tell(L("Mb011"), MessageBoxImage.Exclamation);
			return;
		}
		// An unattended (scheduled) run always saves this Windows; only a person at the screen picks another drive.
		string sourceVolume = unattendedPath == null ? SelectedBackupSourceVolume() : SystemVolumeRoot();
		// The letter is only a name: pin the VOLUME it means. A drive taken out and another given its letter while the list was
		// open (or while the destination dialog is) must not be imaged under the first one's name.
		string? sourcePin = unattendedPath == null ? SelectedBackupSourceVolumeId() : null;
		string? sourceNow = VolumeIdOf(sourceVolume);
		if (sourcePin != null && !string.Equals(sourcePin, sourceNow, StringComparison.OrdinalIgnoreCase))
		{
			Tell(string.Format(L("PtIdentityChanged"), char.ToUpperInvariant(sourceVolume[0])), MessageBoxImage.Warning);
			return;
		}
		sourcePin ??= sourceNow;
		bool sourceIsSystem = string.Equals(sourceVolume, SystemVolumeRoot(), StringComparison.OrdinalIgnoreCase);
		long usedBytes = sourceIsSystem ? GetCurrentWindowsUsedBytes() : UsedBytesOfVolume(sourceVolume);
		(string? outPath, bool incremental) = unattendedPath == null ? ChooseBackupTarget(usedBytes) : (unattendedPath, false);
		if (outPath == null) return;
		if (sourcePin != null && !string.Equals(sourcePin, VolumeIdOf(sourceVolume), StringComparison.OrdinalIgnoreCase))
		{
			Tell(string.Format(L("PtIdentityChanged"), char.ToUpperInvariant(sourceVolume[0])), MessageBoxImage.Warning);   // changed while the destination was being chosen
			return;
		}

		ShadowCopyInfo? shadowCopy = null;
		string? shadowDosTarget = null;
		char shadowLetter = GetFreeDriveLetter();
		bool failed = false;
		bool usedDismFallback = false;
		// A full capture is written to a TEMP file and swapped in only after it VERIFIES — so a failed/interrupted/corrupt
		// overwrite can never destroy the existing backup. An incremental "append" must modify the existing .wim in place.
		string capturePath = incremental ? outPath : outPath + ".dfnew";
		if (!incremental) _liveCapturePath = capturePath;   // the staging file only, never the user's real backup
		try
		{
			stopRequested = false;
			isPaused = false;
			bitLockerEncrypting = false;
			PauseButton.Content = L("BtnPause");
			progressTotalGiB = Math.Max(1.0, usedBytes / 1073741824.0 * 0.6);
			progressDoneGiB = 0.0;
			progressPrevGiB = 0.0;
			progressSpeedMb = 0.0;
			_speedWindow.Clear();
			lastProcessOutputUtc = DateTime.UtcNow;
			lastHeartbeatLogUtc = DateTime.UtcNow;
			operationStopwatch.Restart();
			operationTimer.Start();
			SetBusy(busy: true, L("BzBackup"));
			ProgressBar.Value = 0.0;

			SetStage(L("StgVssSnapshot"), 4.0);
			string systemDrive = sourceIsSystem ? (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:") : sourceVolume;
			shadowCopy = await CreateShadowCopyAsync(systemDrive);
			shadowDosTarget = GetDosDeviceTarget(shadowCopy.DeviceObject);
			MapSnapshotDrive(shadowLetter, shadowDosTarget);
			NoteLiveSnapshot(shadowCopy.Id, shadowLetter, shadowDosTarget);   // so closing the window can still undo it
			string sourceRoot = shadowLetter + ":\\";

			SetStage(incremental ? L("StgIncremental") : L("StgCompressing"), 12.0);
			string wimlibPath = await EnsureWimlibAsync();
			string captureConfigPath = Path.Combine(ElevatedTemp.Path, $"driveforge-backup-config-{Guid.NewGuid():N}.ini");
			await File.WriteAllTextAsync(captureConfigPath, BuildCaptureConfig() + OwnBackupExclusions, Encoding.ASCII);
			if (!incremental) TryDeleteFile(capturePath);   // clear a stale temp from a prior interrupted run — the real backup is left untouched
			int threads = Math.Max(2, Math.Min(Environment.ProcessorCount, 8));
			string imageName = (incremental ? "Backup " : "DriveForge backup ") + (sourceIsSystem ? "" : sourceVolume.TrimEnd('\\') + " ") + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
			// "append" deduplicates against the existing images (true incremental); "capture" makes a fresh file.
			string verb = incremental ? "append" : "capture";
			string args = verb + " " + QuoteArgument(sourceRoot.TrimEnd('\\') + "\\.") + " " + QuoteArgument(capturePath) +
				" " + QuoteArgument(imageName) + " " + QuoteArgument("Created by DriveForge") +
				(incremental ? "" : " --compress=LZX") + " --threads=" + threads + " --config=" + QuoteArgument(captureConfigPath) + " --check";
			// The bar and "Remaining" follow the byte counts wimlib prints, which are real totals of the data to read.
			_progressBand = (14.0, 82.0); _progressFixedTotal = true;
			try { await RunProcessAsync(wimlibPath, args); }
			catch (Exception wex) when (!incremental && !stopRequested && IsWimlibReadFailure(wex))
			{
				// Real-time antivirus blocks the third-party wimlib exe from reading a file, so wimlib aborts the
				// whole capture (exit 47). DISM is a signed Windows component that AV trusts — and it warns+skips a
				// file it can't read instead of aborting — so retry the full capture with DISM (LZX /Compress:max
				// matches the wimlib backup's compression). Same rationale as the clone's Microsoft engine.
				Log("wimlib capture failed to read a file (exit 47 — usually real-time antivirus blocking its reads). Retrying with the Microsoft engine (DISM), which antivirus trusts and which skips unreadable files.");
				SetStage(L("StgRetryBackupMs"), 12.0);
				TryDeleteFile(capturePath);   // drop wimlib's incomplete partial before DISM writes a fresh one
				usedDismFallback = true;
				await RunProcessAsync("dism.exe",
					"/Capture-Image /ImageFile:" + QuoteArgument(capturePath) +
					" /CaptureDir:" + sourceRoot.TrimEnd('\\') + "\\" +
					" /Name:" + QuoteArgument(imageName) +
					" /ConfigFile:" + QuoteArgument(captureConfigPath) + " /Compress:max /CheckIntegrity");
				Log("DISM backup capture completed.");
			}
			finally { TryDeleteFile(captureConfigPath); }

			// Read-back verify BEFORE trusting the image. A full capture is verified in its temp file and only then
			// atomically swapped over the old backup; an incremental append is verified in place.
			SetStage(L("StgVerifyBackup"), 82.0);
			_progressBand = (82.0, 99.0); _verifyExpectedGiB = progressTotalGiB; progressDoneGiB = 0.0; _speedWindow.Clear(); progressSpeedMb = 0.0;
			if (!await WimIsValidAsync(wimlibPath, capturePath))
			{
				if (!incremental) TryDeleteFile(capturePath);   // discard the bad new image; the existing backup is left untouched
				// Both of these are the app's own verdict on its own artefact, with the action a person takes next
				// baked in - not a tool's stderr - so both are keys. The incremental branch reuses MbBackupIncFailed,
				// which the catch below already shows for this case and which says exactly this; it was duplicated here
				// in English and thrown away. UserFacingException so ShowError prints it WITHOUT the
				// "Technical detail:" label, which is for text the app did not write.
				throw new UserFacingException(incremental ? L("MbBackupIncFailed") : L("ErrBackupVerifyFull"));
			}
			if (!incremental)
			{
				// An image DISM captured with files skipped never takes the place of a backup that is already there: the old one may hold the very files
				// the new one lacks, and it is the only copy. It is saved beside it under a name that says so, and the warning below tells the person.
				if (usedDismFallback && File.Exists(outPath))
				{
					string beside = Path.Combine(Path.GetDirectoryName(outPath) ?? "", Path.GetFileNameWithoutExtension(outPath) + " (incomplete)" + Path.GetExtension(outPath));
					File.Move(capturePath, beside, overwrite: true);
					outPath = beside;
				}
				else File.Move(capturePath, outPath, overwrite: true);   // replace the old backup only now that the new one verified
			}
			bool ok = File.Exists(outPath) && new FileInfo(outPath).Length > 0;
			progressDoneGiB = progressTotalGiB;
			operationTimer.Stop();
			operationStopwatch.Stop();
			UpdateProgressStats();
			SetStage(ok ? L("StgBackupDone") : L("StgBackupNoFile"), 100.0);
			SetBusy(busy: false);
			NotifyOperationDone(ok);
			// Force the bar to full AFTER the timer is stopped and isBusy is cleared. The live progress caps the copy in
			// a 40–82% band and keeps inflating the estimated total, so without this explicit set the bar froze at ~82%
			// when the backup actually finished (the operation succeeded — only the bar looked stuck).
			if (ok) { ProgressBar.Value = 100.0; if (ProgressPercentText != null) ProgressPercentText.Text = "100%"; UpdateProgressStats(); }
			if (ok)
			{
				SetLastReport(outPath);
				_lastBackup = new BackupOutcome(outPath, usedDismFallback);   // the one word a scheduled run trusts: THIS run made and verified it, and whether DISM skipped files it could not read
				if (usedDismFallback) Tell(L("MbBackupDismSkipped"), MessageBoxImage.Warning);   // AV blocked wimlib -> DISM skipped unreadable files -> image may be missing files
				Tell(string.Format(L("MbBackupCreated"), outPath, FormatBytes(new FileInfo(outPath).Length)), MessageBoxImage.Information);
				// NotifyOperationDone armed the offer; it waits for this dialog to close. Asking again here is
				// what made the saved counter advance two per run.
			}
			else
			{
				throw new UserFacingException(L("ErrBackupNotCreated"));
			}
		}
		catch (Exception ex)
		{
			failed = true;
			// Full capture writes to a TEMP file, so on any failure just drop the temp — the existing backup is untouched.
			// Incremental append modifies the existing .wim in place, so it is kept (it may still hold prior restore points).
			if (!incremental) TryDeleteFile(capturePath);
			StatusText.Text = L(stopRequested ? "SxStopped" : "SxBackupFailed");
			NotifyOperationDone(false);
			SaveLogToDesktop();
			// A stopped FULL capture is the one interruption on this screen that costs the user nothing: the
			// capture goes to <name>.wim.dfnew and is swapped over the real file only after it verifies, so the
			// TryDeleteFile above is the whole of the damage. Saying so is the point - what the user is actually
			// weighing is whether the backup they already had survived. The incremental branch says the opposite,
			// correctly, because an append rewrites the real file in place; it is tested FIRST for that reason.
			if (incremental)
			{
				// The append rewrites the existing image in place; an interrupted/failed append can leave it damaged, and
				// it was NOT discarded. Be honest so the user re-verifies it / makes a fresh full backup.
				Tell(L("MbBackupIncFailed"), MessageBoxImage.Warning);
			}
			else if (stopRequested)
			{
				Tell(L("MbBackupStopped"), MessageBoxImage.Information);
			}
			else if (IsWimlibReadFailure(ex))
			{
				// Turn the cryptic "exited with code 47" (AV blocked wimlib AND the DISM fallback) into an actionable note.
				string blocked = TryGetDismBlockedPath(shadowLetter, sourceVolume);
				string msg = L("MbBackupReadFail") + (blocked.Length > 0 ? "\n\n→  " + blocked : "");
				Tell(msg, MessageBoxImage.Exclamation);
			}
			else
				ShowError(L("ErrBackup"), ex);
		}
		finally
		{
			operationTimer.Stop();
			operationStopwatch.Stop();
			// Dead run: keep the partial bar, drop the phantom countdown (see the wipe flow).
			_progressNoEta = true;
			if (failed) UpdateProgressStats();
			_progressNoEta = false; _progressFixedTotal = false;
			if (!string.IsNullOrWhiteSpace(shadowDosTarget)) UnmapSnapshotDrive(shadowLetter, shadowDosTarget);
			if (shadowCopy != null) await DeleteShadowCopyAsync(shadowCopy.Id);
			ClearLiveSnapshot();   // this finally did the work; nothing is left for the close path to undo
			SetBusy(busy: false);
		}
	}

	// Read-back integrity check of a produced .wim: `wimlib verify` re-reads every stream and validates the --check
	// integrity table, catching a truncated / corrupt / interrupted capture (or a half-committed in-place append) that
	// `File.Exists && Length>0` would miss. Returns false on any failure (RunProcessCaptureAsync throws on non-zero exit).
	private async Task<bool> WimIsValidAsync(string wimlibPath, string wimPath)
	{
		try { await RunProcessCaptureAsync(wimlibPath, "verify " + QuoteArgument(wimPath)); return true; }
		catch (Exception ex) { Log("Backup verify failed: " + ex.Message); return false; }
	}

}
