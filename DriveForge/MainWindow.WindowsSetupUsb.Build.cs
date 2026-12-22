using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace DriveForge;

// Windows Setup USB, phase 2 - the flow that builds the stick.
//
// Order is the design (see Addendum 6 in PLAN-WINDOWS-SETUP-USB.md):
//   read and plan (nothing written) -> stage the split if there is room -> confirm -> erase and lay out an INACTIVE FAT32 partition
//   -> copy the payload -> flush and re-read it -> boot code -> copy the boot files -> flush and re-read them -> activate -> check the sectors.
// The new volume is found independently after diskpart and everything is written through its volume GUID path, never through a
// drive letter; the letter is only used by the two tools that cannot take anything else (wimlib's direct split and bootsect), and
// only right after the letter has been proven again to belong to the target disk.
public partial class MainWindow
{
	private sealed class SetupRun
	{
		public required DiskItem Disk;
		public required string Iso;
		public bool EjectWhenDone;
		public string MountRoot = "";
		public bool MountAttempted;
		public string Wimlib = "";
		public string? AnswerFile;   // the text of autounattend.xml when options were ticked; null otherwise
		public bool Bypass;           // the requirements bypass, only when the image is Windows 11
		public string? AccountName;  // the local account the answer file creates; null when it creates none
		public SetupPlan Plan = null!;
		public IReadOnlyList<SetupEntry> Output = Array.Empty<SetupEntry>();
		public readonly Dictionary<string, string> Sources = new(StringComparer.OrdinalIgnoreCase);
		public string? ScratchDir;
		public bool DirectSplit;
		public bool Erased;
		public char Letter;
		public string VolumeRoot = "";
		public long StartSector;
		public long SectorCount;
		public string? BootsectDir;
		public Dictionary<string, string> Hashes = new(StringComparer.OrdinalIgnoreCase);
		public int VolPartition;
		public long VolOffset;
		public long VolSize;
	}

	private sealed record SetupVolume(int DiskNumber, int PartitionNumber, long Offset, long Size, string FileSystem, string Path, int SectorSize);

	private async Task RunWindowsSetupUsbFlowAsync(DiskItem disk)
	{
		// Captured once: sourcePath is a live field and two dialogs run before the first write.
		string? iso = sourcePath;
		if (string.IsNullOrWhiteSpace(iso) || !File.Exists(iso) || !iso.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
		{ MessageBox.Show(L("SetupErrNeedIso"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (!disk.IsLikelyUsbOrExternal)
		{ MessageBox.Show(L("SetupErrNotUsb"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		long isoLength;
		try { isoLength = new FileInfo(iso).Length; }
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MessageBox.Show(L("SetupErrNeedIso"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		string? rejection = ImageTargetRejection(disk, iso, isoLength);
		if (rejection != null) { MessageBox.Show(rejection, "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }

		var run = new SetupRun { Disk = disk, Iso = iso, EjectWhenDone = EjectWhenDoneCheck.IsChecked == true };   // options read ONCE, here
		bool failed = false;
		try
		{
			stopRequested = false; operationAbortedBeforeWrite = false; isPaused = false;
			progressTotalGiB = 1.0; progressDoneGiB = 0.0; progressPrevGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
			lastProcessOutputUtc = DateTime.UtcNow; lastHeartbeatLogUtc = DateTime.UtcNow;
			operationStopwatch.Restart(); operationTimer.Start();
			SetBusy(busy: true, L("BzSetupCheck"));
			PauseButton.IsEnabled = false;   // no stage of this flow can be paused honestly: a half-copied file is not a state to wait in
			ProgressBar.Value = 0.0;
			if (!await PrepareSetupRunAsync(run)) return;
			await WriteSetupUsbAsync(run);
			await CleanUpSetupRunAsync(run);   // the ISO is released BEFORE the success dialog: nothing may stay mounted while that window is open
			ProgressBar.Value = 100.0; StatusText.Text = L("SxDone");
			Log("Windows Setup USB created on Disk " + disk.Number + ".");
			operationTimer.Stop(); operationStopwatch.Stop(); UpdateProgressStats();
			NotifyOperationDone(true);
			string firmware = L(run.Plan.Source.Firmware == SetupFirmware.BiosAndUefi ? "SetupRepUefi" : "SetupRepBios");
			string done = string.Format(L("SetupDone"), firmware);
			// Windows asks for a new password at the first sign-in of an account created without one, on a form with an old-password box.
			if (run.AccountName != null) done += "\n\n" + string.Format(L("SetupDonePassword"), run.AccountName);
			MessageBox.Show(done, "DriveForge", MessageBoxButton.OK, MessageBoxImage.Information);
			// The stick is done and checked: a failure to eject is only a log line, never a failed run.
			try
			{
				if (run.EjectWhenDone && await VerifyTargetDiskUnchangedAsync(disk, silent: true)) await EjectDiskAsync(disk.Number);
			}
			catch (Exception ejectEx) { Log("Could not eject the drive: " + ejectEx.Message); }
		}
		catch (Exception ex)
		{
			failed = true;
			if (stopRequested && ex is not OperationCanceledException and not StoppedException) Log("Error reported while stopping: " + ex);   // Stop must not hide a real failure from the log
			if (stopRequested && ex is not OperationCanceledException) ex = new StoppedException(L("SetupStopped"));
			// Once the disk has been erased the stick is not an installer, whatever stopped the run; before that nothing changed.
			string message = ex is IUserFacingMessage ? ex.Message : L("ErrDetail") + " " + ex.Message;
			if (run.Erased) { await NeutralizeFailedSetupStickAsync(run); message += "\n\n" + L("SetupNotUsable"); }
			StatusText.Text = L(stopRequested ? "SxStopped" : "SxFailed");
			NotifyOperationDone(false);
			SaveLogToDesktop();
			ShowError(L("ErrCreateUsb"), run.Erased || ex is IUserFacingMessage ? new UserFacingException(message) : ex);
		}
		finally
		{
			await CleanUpSetupRunAsync(run);
			operationTimer.Stop(); operationStopwatch.Stop(); UpdateProgressStats();
			SetBusy(busy: false);
			if (failed) { ProgressStatsText.Text = string.Format(L(stopRequested ? "ProgStopped" : "ProgFailed"), FormatDuration(operationStopwatch.Elapsed)); stopRequested = false; }
		}
	}

	/// <summary>Releases what this run owns and nothing else: its ISO mount, its scratch folder and its copy of bootsect.</summary>
	private async Task CleanUpSetupRunAsync(SetupRun run)
	{
		// Each release is isolated: one failing must not leave the others, or the busy state, behind.
		try { if (run.ScratchDir != null) TryDeleteDirectory(run.ScratchDir); } catch (Exception ex) { Log("Could not remove the scratch folder: " + ex.Message); }
		try { if (run.BootsectDir != null) TryDeleteDirectory(run.BootsectDir); } catch (Exception ex) { Log("Could not remove the boot tool copy: " + ex.Message); }
		try { if (run.MountAttempted) await TryUnmountIsoAsync(run.Iso); } catch (Exception ex) { Log("Could not unmount the ISO: " + ex.Message); }
		run.ScratchDir = null; run.BootsectDir = null; run.MountAttempted = false;   // idempotent: it runs once on success and again in finally
	}

	// ---------- phase A: read, plan, stage, confirm. Nothing is written to the stick. ----------

	/// <summary>Returns false when the run must not go on (refused, no room, or the person said no). Nothing has been erased in any of those cases.</summary>
	private async Task<bool> PrepareSetupRunAsync(SetupRun run)
	{
		DiskItem disk = run.Disk;
		SetupStage(L("StgMountIso"), 2.0);
		run.MountAttempted = true;   // set BEFORE the call: a mount that half-succeeds must still be released
		run.MountRoot = await MountIsoAsync(run.Iso);
		List<SetupEntry> files = await Task.Run(() => ListSetupFiles(run.MountRoot));
		string info = await ReadSetupImageInfoAsync(run.MountRoot, files);
		SetupPlan plan = WindowsSetupUsbPlanner.BuildSetupPlan(files, info, disk.Size);
		run.Plan = plan;
		if (plan.Verdict is SetupVerdict.Refused or SetupVerdict.TooLargeForStick)
		{ MessageBox.Show(BuildSetupReport(plan), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return false; }

		SetupEntry image = plan.Source.Image!;
		run.Output = WindowsSetupUsbPlanner.BuildSetupCopyManifest(files, image, plan.Strategy);
		foreach (SetupEntry f in files) run.Sources[WindowsSetupUsbPlanner.Normalize(f.Path)] = Path.Combine(run.MountRoot, f.Path);
		if (!AskSetupAnswerFile(run, files)) return false;   // before the long staging step, so a refusal or a Cancel costs nothing
		if (plan.Strategy == SetupStrategy.Split)
		{
			run.Wimlib = await EnsureWimlibAsync();   // resolved before anything is erased: no download or extraction may happen while a letter waits to be used
			if (!await StageSetupSplitAsync(run, image)) return false;
			SetupStage(L("BzSetupCheck"), 5.0);   // the staging step's own status and byte counters must not stay on screen behind the confirmation
		}

		await RequireSector512Async(disk);   // a 4Kn drive is refused HERE, before the confirmation, not after the erase
		string note = plan.Strategy != SetupStrategy.Split ? ""
			: run.DirectSplit ? string.Format(L("SetupNoteSplit"), plan.Space.EstimatedParts) + " " + L("SetupNoteDirect")
			: string.Format(L("SetupNoteSplit"), run.Output.Count(e => e.Path.EndsWith(".swm", StringComparison.OrdinalIgnoreCase)));
		if (run.AnswerFile != null)
			note = (note.Length == 0 ? "" : note + "\n\n") + string.Format(L("SetupNoteAnswer"), string.Join(", ", SetupAnswerFile.Describe(run.Bypass, BypassAccountWanted, L)));
		SetupSource s = plan.Source;
		string windows = string.Format(L("SetupRepWindows"), WindowsSetupUsbLayout.WindowsName(s.Version!), s.Version!.Build, s.Cpu == SetupCpu.X64 ? "x64" : "x86", s.Editions.Count);
		string firmware = L(s.Firmware == SetupFirmware.BiosAndUefi ? "SetupRepUefi" : "SetupRepBios");
		ErasePreview? preview = await ReadErasePreviewAsync(disk.Number);
		if (stopRequested) throw new StoppedException(L("OpStoppedUntouched"));
		string contents = preview != null ? DescribeErasePreview(preview) : await GetDiskContentsAsync(disk.Number);
		string question = string.Format(L("MbSetupConfirm"), Path.GetFileName(run.Iso), FormatBytes(new FileInfo(run.Iso).Length), windows, firmware,
				disk.Number, disk.FriendlyName, FormatBytes(disk.Size), note, contents);
		if (!ShowEraseConfirmation(L("SetupConfirmTitle"), question, preview, disk,
				new[] { (WindowsSetupUsbLayout.Label, FormatBytes(run.Output.Sum(e => e.Bytes)) + " / " + FormatBytes(plan.UsableBytes), plan.UsableBytes) }))
			return false;
		if (!await ConfirmTargetHealthAsync(disk)) return false;
		if (!await VerifyTargetDiskUnchangedAsync(disk)) return false;
		return true;
	}

	/// <summary>
	/// Splits the install image into a scratch folder BEFORE anything is erased, when there is room, so that the real part sizes are known and the
	/// capacity check can be made again with them, and so that a damaged image is found while the stick is still intact. With no room the split
	/// happens straight onto the stick later (DirectSplit) and the planner's estimate stands.
	/// </summary>
	private async Task<bool> StageSetupSplitAsync(SetupRun run, SetupEntry image)
	{
		string scratch = Path.Combine(ElevatedTemp.Path, "setup-split-" + Guid.NewGuid().ToString("N"));
		long free = 0;
		try { free = new DriveInfo(Path.GetPathRoot(scratch) ?? "C:\\").AvailableFreeSpace; } catch { }
		if (free < image.Bytes + 1024L * 1024 * 1024 || PhysicalDiskOfPath(scratch) == run.Disk.Number) { run.DirectSplit = true; return true; }
		run.ScratchDir = scratch;
		Directory.CreateDirectory(scratch);
		SetupStage(L("SetupStgSplit"), 4.0);
		string source = Path.Combine(run.MountRoot, image.Path);
		await RunProcessAsync(run.Wimlib, "split " + QuoteArgument(source) + " " + QuoteArgument(Path.Combine(scratch, "install.swm")) + " 3800");
		if (stopRequested) throw new StoppedException(L("OpStoppedUntouched"));
		// The set is proven whole HERE, before anything is erased: a damaged part must not be copied and then "verified" against its own hash.
		await RunProcessAsync(run.Wimlib, "verify " + QuoteArgument(Path.Combine(scratch, "install.swm")) + " " + QuoteArgument("--ref=" + Path.Combine(scratch, "install*.swm")));
		if (stopRequested) throw new StoppedException(L("OpStoppedUntouched"));
		var parts = Directory.GetFiles(scratch, "install*.swm").Select(p => new SetupEntry(p, new FileInfo(p).Length)).ToList();
		string? problem = WindowsSetupUsbLayout.ValidateSwmSet(parts);
		if (problem != null) { Log("Split set rejected: " + problem); throw new UserFacingException(L("SetupErrSplit")); }
		run.Output = WindowsSetupUsbLayout.WithRealSplitParts(run.Output, parts);
		foreach (SetupEntry p in parts) run.Sources[@"sources\" + Path.GetFileName(p.Path)] = p.Path;
		SetupStage(L("SetupStgSplit"), 4.0);
		SetupSpace space = WindowsSetupUsbPlanner.EstimateSetupSpace(run.Output, 0, run.Plan.UsableBytes);
		if (space.Required > run.Plan.UsableBytes)
			throw new UserFacingException(string.Format(L("SetupErrNoRoom"), FormatBytes(space.Required), FormatBytes(run.Plan.UsableBytes)));
		return true;
	}

	/// <summary>A new stage with nothing counted yet. Counters left at "all done" by the previous stage are drawn by the next timer tick as 82 %.</summary>
	private void SetupStage(string text, double progress)
	{
		progressTotalGiB = 1.0; progressDoneGiB = 0.0; progressPrevGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
		SetStage(text, progress);
	}

	// ---------- phase B: write ----------

	private async Task WriteSetupUsbAsync(SetupRun run)
	{
		DiskItem disk = run.Disk;
		run.Letter = GetFreeDriveLetter();   // chosen AFTER the ISO was mounted, so it cannot be the ISO's letter
		ThrowIfStoppedBeforeErase();
		SetupStage(L("SetupStgPartition"), 6.0);
		await RequireSameDiskAsync(disk);
		await RequireSector512Async(disk);   // checked again right before the erase
		ThrowIfStoppedBeforeErase();   // a Stop pressed during the check above must still win
		run.Erased = true;
		await CleanDiskAsync(disk.Number);
		await RequireSameDiskAsync(disk);
		await RunDiskpartAsync(DiskpartScript.BuildSetupUsbDiskpartScript(disk.Number, run.Letter, run.Plan.UsableBytes / (1024 * 1024)));
		await FindSetupVolumeAsync(run);

		var (payload, boot) = WindowsSetupUsbLayout.SplitCopyOrder(run.Output);
		var directParts = run.DirectSplit ? payload.Where(IsSwmEntry).ToList() : new List<SetupEntry>();
		List<SetupCopyItem> payloadItems = payload.Except(directParts).Select(e => SetupItem(run, e)).ToList();
		SetupStage(L("SetupStgCopy"), 8.0);
		await RequireVolumeStillTargetAsync(run);
		run.Hashes = await CopySetupFilesAsync(payloadItems, run.VolumeRoot, 8.0, 48.0);
		if (run.DirectSplit) await SplitDirectlyOntoStickAsync(run);
		SetupStage(L("SetupStgVerify"), 50.0);
		await FlushVolumesAsync(run.Letter);
		await VerifySetupFilesAsync(payloadItems, run.VolumeRoot, run.Hashes, 50.0, 72.0);
		if (run.DirectSplit) await VerifySplitSetOnStickAsync(run);

		if (run.AnswerFile != null) await WriteSetupAnswerFileAsync(run);
		SetupStage(L("SetupStgBootcode"), 74.0);
		await InstallSetupBootCodeAsync(run);
		SetupStage(L("SetupStgBootFiles"), 78.0);
		await RequireVolumeStillTargetAsync(run);
		List<SetupCopyItem> bootItems = boot.Select(e => SetupItem(run, e)).ToList();
		var bootHashes = await CopySetupFilesAsync(bootItems, run.VolumeRoot, 78.0, 84.0);
		await FlushVolumesAsync(run.Letter);
		await VerifySetupFilesAsync(bootItems, run.VolumeRoot, bootHashes, 84.0, 88.0);

		if (stopRequested) throw new StoppedException(L("SetupStopped"));   // last point to stop: after this the stick becomes startable
		SetupStage(L("SetupStgActivate"), 90.0);
		await RequireSameDiskAsync(disk);
		if (stopRequested) throw new StoppedException(L("SetupStopped"));   // a Stop pressed during the identity check must still win
		await RunDiskpartAsync(DiskpartScript.SetFirstPartitionActive(disk.Number));
		SetupStage(L("SetupStgFinal"), 94.0);
		await FlushVolumesAsync(run.Letter);
		if (stopRequested) throw new StoppedException(L("SetupStopped"));
		await CheckSetupSectorsAsync(run);
	}

	/// <summary>
	/// Reads the ticked options and, when there are any, prepares the answer file. Returns false (nothing changed) when they cannot be honoured:
	/// an older Windows would reject the file, or the ISO already has its own and must not be overridden behind the person's back.
	/// </summary>
	private bool AskSetupAnswerFile(SetupRun run, List<SetupEntry> files)
	{
		run.AnswerFile = null;
		bool bypass = BypassRequirementsWanted, account = BypassAccountWanted;
		if (!bypass && !account) return true;
		SetupSource s = run.Plan.Source;
		if (!SetupAnswerFile.AppliesTo(s.Version!))
		{ MessageBox.Show(L("SetupErrAnswerVersion") + "\n\n• " + string.Join("\n• ", SetupAnswerFile.Describe(bypass, account, L)), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return false; }
		bypass &= s.Editions.Any(e => SetupAnswerFile.BypassApplies(e.Version));   // Windows 10 has no such checks; a mixed ISO with any 11 edition does
		run.Bypass = bypass;
		// Checked even when nothing is left to write (only the bypass ticked, on Windows 10): the ticks promise this refusal.
		if (files.Any(f => string.Equals(WindowsSetupUsbPlanner.Normalize(f.Path), SetupAnswerFile.FileName, StringComparison.OrdinalIgnoreCase)))
		{ MessageBox.Show(L("SetupErrAnswerExists"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return false; }
		if (!bypass && !account) return true;
		string name = "";
		if (account)
		{
			PromptLocalAccount(askPassword: false);
			name = localAccountName;
			localAccountName = ""; localAccountPassword = "";   // never left over for another task
			if (name.Length == 0) return false;   // the dialog was closed: the run is cancelled, nothing was changed
			if (!SetupAnswerFile.IsValidAccountName(name))
			{ MessageBox.Show(L("SetupErrAnswerName"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return false; }
		}
		run.AnswerFile = SetupAnswerFile.Build(s.Cpu, bypass, account, name);
		run.AccountName = account ? name : null;
		return true;
	}

	/// <summary>Writes autounattend.xml to the root of the stick through the volume's own path and reads it back: the one file on the stick that is not from the ISO.</summary>
	private async Task WriteSetupAnswerFileAsync(SetupRun run)
	{
		SetupStage(L("SetupStgAnswer"), 73.0);
		await RequireVolumeStillTargetAsync(run);
		if (stopRequested) throw new StoppedException(L("SetupStopped"));   // a Stop pressed during the identity check must still win
		string path = Path.Combine(run.VolumeRoot, SetupAnswerFile.FileName);
		byte[] expected = new System.Text.UTF8Encoding(false).GetBytes(run.AnswerFile!);   // bytes, not text: a reader that detects a BOM must not hide a different encoding
		await File.WriteAllBytesAsync(path, expected);
		await FlushVolumesAsync(run.Letter);
		byte[] back = await File.ReadAllBytesAsync(path);
		if (stopRequested) throw new StoppedException(L("SetupStopped"));
		if (!back.AsSpan().SequenceEqual(expected)) throw new UserFacingException(L("SetupErrAnswerWrite"));
	}

	private static bool IsSwmEntry(SetupEntry e) => WindowsSetupUsbLayout.IsGeneratedSwmPart(e.Path);   // only what wimlib will generate, never an .swm that belongs to the ISO

	private SetupCopyItem SetupItem(SetupRun run, SetupEntry e) =>
		new(WindowsSetupUsbPlanner.Normalize(e.Path), run.Sources[WindowsSetupUsbPlanner.Normalize(e.Path)], e.Bytes);

	/// <summary>Best effort after a failure once the stick was erased: take away what firmware could still pick up (the UEFI folder, the boot manager, the active flag). Never throws.</summary>
	private async Task NeutralizeFailedSetupStickAsync(SetupRun run)
	{
		if (run.VolumeRoot.Length == 0) return;
		bool wasStopped = stopRequested;
		stopRequested = false;   // a Stop must not also stop the clean-up of what Stop left behind
		bool stopWasEnabled = StopButton.IsEnabled;
		StopButton.IsEnabled = false;   // and a second Stop must not kill the clean-up's own diskpart
		try
		{
			await RequireVolumeStillTargetAsync(run);   // nothing is deleted unless this is provably still the volume that was made
			TryDeleteDirectory(Path.Combine(run.VolumeRoot, "efi"));
			TryDeleteFile(Path.Combine(run.VolumeRoot, "bootmgr"));
			TryDeleteFile(Path.Combine(run.VolumeRoot, "bootmgr.efi"));
			TryDeleteFile(Path.Combine(run.VolumeRoot, SetupAnswerFile.FileName));   // Setup reads an answer file from ANY removable drive, startable or not
			await RequireSameDiskAsync(run.Disk);
			await RunDiskpartAsync("select disk " + run.Disk.Number + "\r\nselect partition 1\r\ninactive\r\nexit\r\n");
		}
		catch (Exception ex) { Log("Could not neutralise the unfinished stick: " + ex.Message); }
		finally { stopRequested = wasStopped; StopButton.IsEnabled = stopWasEnabled; }
	}

	/// <summary>Setup sticks need 512-byte sectors (the boot sector and the MBR are laid out for them). Proven from Windows, for this exact disk.</summary>
	private async Task RequireSector512Async(DiskItem disk)
	{
		string text;
		try { text = (await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument("(Get-Disk -Number " + disk.Number + ").LogicalSectorSize"))).Trim(); }
		catch (InvalidOperationException) { throw new UserFacingException(L("SetupErrSector")); }
		if (text != "512") throw new UserFacingException(L("SetupErrSector"));
	}

	// ---------- finding and proving the volume ----------

	/// <summary>What Windows says about the volume holding this letter: its disk, partition, extent, filesystem, GUID path and sector size. Null when there is none.</summary>
	private async Task<SetupVolume?> QuerySetupVolumeAsync(char letter)
	{
		// One partition, then its volume FROM that partition (never a second lookup by letter, which could land on another disk), each exactly once.
		string script = "$ErrorActionPreference='Stop'; $ps = @(Get-Partition -DriveLetter " + letter + "); if ($ps.Count -ne 1) { throw 'partition' }; $p = $ps[0]; $vs = @(Get-Volume -Partition $p); if ($vs.Count -ne 1) { throw 'volume' }; $v = $vs[0]"
			+ "; $d = Get-Disk -Number $p.DiskNumber; '{0}|{1}|{2}|{3}|{4}|{5}|{6}' -f $p.DiskNumber,$p.PartitionNumber,$p.Offset,$p.Size,$v.FileSystem,$v.Path,$d.LogicalSectorSize";
		try
		{
			string[] f = (await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(script))).Trim().Split('|');
			if (f.Length != 7 || !f[5].StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase)) return null;
			return new SetupVolume(int.Parse(f[0]), int.Parse(f[1]), long.Parse(f[2]), long.Parse(f[3]), f[4], f[5], int.Parse(f[6]));
		}
		catch (Exception ex) when (ex is InvalidOperationException or FormatException) { return null; }
	}

	/// <summary>After diskpart: the partition must exist, be on the target disk, be FAT32, be the size that was asked for and sit on 512-byte sectors.</summary>
	private async Task FindSetupVolumeAsync(SetupRun run)
	{
		SetupVolume? v = null;
		for (int attempt = 0; attempt < 10 && v == null; attempt++)
		{
			v = await QuerySetupVolumeAsync(run.Letter);
			if (v == null) await Task.Delay(1000);
		}
		long wanted = run.Plan.UsableBytes / (1024 * 1024) * (1024 * 1024);
		if (v == null || v.DiskNumber != run.Disk.Number || v.PartitionNumber != 1 || !string.Equals(v.FileSystem, "FAT32", StringComparison.OrdinalIgnoreCase)
			|| Math.Abs(v.Size - wanted) > 1024 * 1024)
			throw new UserFacingException(L("SetupErrVolume"));
		if (v.SectorSize != 512) throw new UserFacingException(L("SetupErrSector"));
		run.VolumeRoot = v.Path;
		run.VolPartition = v.PartitionNumber; run.VolOffset = v.Offset; run.VolSize = v.Size;
		run.StartSector = v.Offset / 512;
		run.SectorCount = v.Size / 512;
		Log($"Setup USB volume: disk {v.DiskNumber}, partition {v.PartitionNumber}, {v.Path}, letter {run.Letter}:");
	}

	/// <summary>Proves again, right before a write that goes through the letter, that the letter still names the volume that was created on the target disk.</summary>
	private async Task RequireVolumeStillTargetAsync(SetupRun run)
	{
		await RequireSameDiskAsync(run.Disk);
		SetupVolume? v = await QuerySetupVolumeAsync(run.Letter);
		if (v == null || v.DiskNumber != run.Disk.Number || !string.Equals(v.Path, run.VolumeRoot, StringComparison.OrdinalIgnoreCase)
			|| v.PartitionNumber != run.VolPartition || v.Offset != run.VolOffset || v.Size != run.VolSize)
			throw new UserFacingException(L("SetupErrVolume"));
	}

	// ---------- the install image, split straight onto the stick ----------

	private async Task SplitDirectlyOntoStickAsync(SetupRun run)
	{
		SetupStage(L("SetupStgSplit"), 48.0);
		SetupEntry image = run.Plan.Source.Image!;
		string source = Path.Combine(run.MountRoot, image.Path);
		Directory.CreateDirectory(Path.Combine(run.VolumeRoot, "sources"));
		await RequireVolumeStillTargetAsync(run);   // immediately before the one call that takes the letter
		await RunProcessAsync(run.Wimlib, "split " + QuoteArgument(source) + " " + QuoteArgument(run.Letter + @":\sources\install.swm") + " 3800");
		if (stopRequested) throw new StoppedException(L("SetupStopped"));
		string dir = Path.Combine(run.VolumeRoot, "sources");
		var parts = Directory.GetFiles(dir, "install*.swm").Where(p => WindowsSetupUsbLayout.IsGeneratedSwmPart(@"sources\" + Path.GetFileName(p))).Select(p => new SetupEntry(p, new FileInfo(p).Length)).ToList();
		string? problem = WindowsSetupUsbLayout.ValidateSwmSet(parts);
		if (problem != null) { Log("Split set rejected: " + problem); throw new UserFacingException(L("SetupErrSplit")); }
		run.Output = WindowsSetupUsbLayout.WithRealSplitParts(run.Output, parts);
	}

	/// <summary>The parts written by wimlib have no hash taken while copying, so the whole set is verified by wimlib itself.</summary>
	private async Task VerifySplitSetOnStickAsync(SetupRun run)
	{
		await RequireVolumeStillTargetAsync(run);
		string first = run.Letter + @":\sources\install.swm";
		// Explicit references, not a wildcard: an unrelated sources\installation.swm from the ISO must not be taken for a part of the set.
		string refs = string.Join(" ", run.Output.Where(IsSwmEntry).Select(e => QuoteArgument("--ref=" + run.Letter + @":\" + e.Path)));
		await RunProcessAsync(run.Wimlib, "verify " + QuoteArgument(first) + " " + refs);
		if (stopRequested) throw new StoppedException(L("SetupStopped"));
	}

	// ---------- boot code ----------

	/// <summary>
	/// BIOS boot code: bootsect from the ISO, copied to the protected temp folder, run from there only when Windows says its signature is
	/// valid and its signer is Microsoft. It is never forced. The letter is proven to be the stick right before it is used.
	/// </summary>
	private async Task InstallSetupBootCodeAsync(SetupRun run)
	{
		string source = Path.Combine(run.MountRoot, "boot", "bootsect.exe");
		run.BootsectDir = Path.Combine(ElevatedTemp.Path, "setup-bootsect-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(run.BootsectDir);
		string exe = Path.Combine(run.BootsectDir, "bootsect.exe");
		File.Copy(source, exe);   // checked AFTER the copy: it is the copy that will run
		if (!await IsMicrosoftSignedAsync(exe))
		{
			// No embedded signature (Windows 7): acceptable only when it is byte for byte a known Microsoft build.
			string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(exe)));
			Log("bootsect has no embedded signature; SHA-256 " + hash);
			if (!WindowsSetupUsbLayout.IsKnownUnsignedBootsect(hash))
			{
				// Neither signed nor a build we know: it is never run. The boot code written when the stick was formatted stays,
				// and the sector check at the end still has to prove it.
				Log("bootsect on the ISO is not run (not Microsoft-signed, not a known build); keeping the boot code written when the stick was formatted.");
				return;
			}
		}
		await RequireVolumeStillTargetAsync(run);
		try { await RunProcessAsync(exe, WindowsSetupUsbLayout.BootsectArguments(run.Letter)); }
		catch (InvalidOperationException ex) when (WindowsSetupUsbLayout.IsBootsectBiosOnlyRefusal(ex.Message))
		{
			// The Windows 7 tool will not run on a PC that itself started in UEFI mode. The partition was just laid out and formatted by Windows,
			// which already wrote the standard MBR code and a BOOTMGR boot sector (the method Microsoft documents for Windows 7 sticks): the
			// sector check at the end still has to prove both, so nothing is taken on trust.
			Log("bootsect refused to run on a UEFI-started PC; keeping the boot code written when the stick was formatted.");
		}
		await FlushVolumesAsync(run.Letter);
	}

	/// <summary>True when the file has a valid Authenticode signature AND the signer is Microsoft Corporation.</summary>
	private async Task<bool> IsMicrosoftSignedAsync(string path)
	{
		string script = "$s = Get-AuthenticodeSignature -LiteralPath " + PsQuote(path)
			+ "; $o = (Get-Item -LiteralPath " + PsQuote(path) + ").VersionInfo.OriginalFilename"
			+ "; if ($s.Status -eq 'Valid' -and $s.SignerCertificate -and $s.SignerCertificate.Subject -match 'O=Microsoft Corporation(,|$)' -and $o -match '^bootsect') { 'OK' } else { 'NO' }";
		try { return (await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(script))).Trim() == "OK"; }
		catch (InvalidOperationException) { return false; }
	}

	// ---------- the sectors ----------

	/// <summary>Reads the disk's first sector and the partition's first sector and checks their structure (WindowsSetupUsbLayout.CheckBootStructures).</summary>
	private async Task CheckSetupSectorsAsync(SetupRun run)
	{
		await RequireSameDiskAsync(run.Disk);
		byte[] mbr = await Task.Run(() => ReadPhysicalBytes(run.Disk.Number, 0, 512));
		byte[] vbr = await Task.Run(() => ReadPhysicalBytes(run.Disk.Number, run.StartSector * 512, 512));
		if (stopRequested) throw new StoppedException(L("SetupStopped"));   // a Stop that arrived while the sectors were being read still wins
		string? problem = WindowsSetupUsbLayout.CheckBootStructures(mbr, vbr, run.StartSector, run.SectorCount, expectActive: true);
		if (problem != null) { Log("Boot sector check: " + problem); throw new UserFacingException(string.Format(L("SetupErrBootCheck"), problem)); }
		Log("Boot sectors checked: MBR and FAT32 boot sector are as expected.");
	}

	private static byte[] ReadPhysicalBytes(int diskNumber, long offset, int count)
	{
		using Microsoft.Win32.SafeHandles.SafeFileHandle h = File.OpenHandle($@"\\.\PhysicalDrive{diskNumber}", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Write);
		var buffer = new byte[count];
		int got = RandomAccess.Read(h, buffer, offset);
		return got == count ? buffer : Array.Empty<byte>();
	}
}
