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
	// The full-root clone ("Clone to USB / external drive" and "Clone to internal disk"): confirm, optional BitLocker
	// prompts, then the clone itself with its own busy / error / finally handling. Split out of StartButton_Click;
	// the order of the steps is unchanged.
	private async Task RunFullRootCloneFlowAsync(DiskItem diskItem)
	{
		if (!await ConfirmOperationSummary(diskItem))
		{
			return;
		}
		// BitLocker on the faithful clone: pick the recovery-key folder and (optionally) a password
		// up front, just like the ISO path. Cancelling the folder picker turns BitLocker off.
		if (BitLockerCheck.IsChecked == true && !EnsureBitLockerRecoveryFolder(diskItem))
		{
			return;
		}
		if (BitLockerCheck.IsChecked == true)
		{
			PromptBitLockerPassword();
		}
		bool cloneFailed = false;
		try
		{
			stopRequested = false;
			bitLockerEncrypting = false;
			isPaused = false;
			internalOperationStopped = false;
			PauseButton.Content = L("BtnPause");
			progressTotalGiB = Math.Max(1.0, GetCurrentWindowsUsedBytes() / 1024.0 / 1024.0 / 1024.0 * 1.25);
			progressDoneGiB = 0.0;
			progressPrevGiB = 0.0;
			progressSpeedMb = 0.0;
			_speedWindow.Clear();
			lastProcessOutputUtc = DateTime.UtcNow;
			lastHeartbeatLogUtc = DateTime.UtcNow;
			operationStopwatch.Restart();
			operationTimer.Start();
			SetBusy(busy: true, L("BzClone"));
			ProgressBar.Value = 0.0;
			await RunExperimentalFullRootUsbCloneAsync(diskItem);
		}
		catch (Exception ex)
		{
			cloneFailed = true;
			// The clone's DIALOG has always answered a Stop properly - it throws StoppedException, which
			// ShowError types as information. The status line did not: it read "Clone failed." behind an
			// "Stopped at your request." dialog, and the line is what stays on screen after the dialog is
			// dismissed. Same assignment, same question, in all four places that write a failure there.
			StatusText.Text = L(stopRequested ? "SxStopped" : "SxCloneFailed");
			NotifyOperationDone(false);
			SaveLogToDesktop();
			ShowError(L("ErrCloneThisPc"), ex);
		}
		finally
		{
			operationTimer.Stop();
			operationStopwatch.Stop();
			UpdateProgressStats();
			SetBusy(busy: false);
			// AFTER SetBusy: its stop-branch resets the stats line, and the most common way to reach
			// cloneFailed IS the user's Stop (killing the child process throws) — writing first meant the
			// "Failed after hh:mm:ss" message was immediately overwritten with a bare "Progress: 0.0%".
			if (cloneFailed)
			{
				ProgressStatsText.Text = string.Format(L(stopRequested ? "ProgStopped" : "ProgFailed"), FormatDuration(operationStopwatch.Elapsed));
				// The op is over and has reported its verdict — drop the flag. It is global and sticky, so
				// leaving it set meant the NEXT SetBusy(false) from anywhere (a device-change refresh when
				// the user unplugs the stick, the Refresh button, a health read) re-ran the stop-reset and
				// silently wiped this "Failed" line.
				stopRequested = false;
			}
		}
	}

	// Every other write mode: ISO install, WIM / VHDX / FFU restore. Space check, BitLocker and local-account prompts,
	// confirmation, then the run. Split out of StartButton_Click; the order of the steps is unchanged.
	private async Task RunImageWriteFlowAsync(DiskItem diskItem)
	{
		if (!HasEnoughSpace(diskItem, out string spaceMessage))
		{
			MessageBox.Show(spaceMessage, L("MbNoSpaceTitle"), MessageBoxButton.OK, MessageBoxImage.Exclamation);
			return;
		}
		if (BitLockerCheck.IsChecked == true && !EnsureBitLockerRecoveryFolder(diskItem))
		{
			return;
		}
		if (BypassAccountWanted)   // visibility implies the ISO-install task, so the old mode re-check is in here now
		{
			PromptLocalAccount();
		}
		else
		{
			// Clear any local-account values left from a previous in-session run so an earlier account/password is
			// never baked into this stick's unattend.xml when the bypass box is unchecked.
			localAccountName = ""; localAccountPassword = "";
		}
		if (BitLockerCheck.IsChecked == true)
		{
			PromptBitLockerPassword();
		}
		if (!await ConfirmOperationSummary(diskItem))
		{
			return;
		}
		bool operationFailed = false;
		try
		{
			stopRequested = false;
			operationAbortedBeforeWrite = false;
			bitLockerFailedThisRun = false;
			bitLockerEncrypting = false;
			isPaused = false;
			PauseButton.Content = L("BtnPause");
			// VSS snapshots + hardlinks inflate actual copied bytes by ~25% vs Windows disk-usage report.
			// Multiply by 1.25 so the bar doesn't hit 100% early and freeze.
			progressTotalGiB = Math.Max(1.0, GetCurrentWindowsUsedBytes() / 1024.0 / 1024.0 / 1024.0 * 1.25);
			progressDoneGiB = 0.0;
			progressPrevGiB = 0.0;
			progressSpeedMb = 0.0;
			_speedWindow.Clear();
			lastProcessOutputUtc = DateTime.UtcNow;
			lastHeartbeatLogUtc = DateTime.UtcNow;
			operationStopwatch.Restart();
			operationTimer.Start();
			SetBusy(busy: true, L("BzStartOp"));
			ProgressBar.Value = 0.0;
			// The start checks above already refused an empty source for every mode that reaches this point; the field is nullable only because it is empty until a file is chosen.
			string image = sourcePath!;
			if (ModeBox.SelectedIndex == ModeInstallFromImage)
			{
				await CreateWindowsToGoFromImageAsync(image, diskItem);
			}
			else if (Path.GetExtension(image).Equals(".wim", StringComparison.OrdinalIgnoreCase))
			{
				await RestoreWimToDriveAsync(image, diskItem);
			}
			else if (Path.GetExtension(image).Equals(".vhdx", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(image).Equals(".vhd", StringComparison.OrdinalIgnoreCase))
			{
				// Faithful restore: the VHDX was built by "Export VHDX" with the raw engine, so restore it with the
				// raw engine too (AV-transparent, preserves ACLs/hardlinks/reparse/ADS/EFS/WOF) — unlike the .wim path.
				await RestoreVhdxToDriveAsync(image, diskItem);
			}
			else
			{
				await ApplyFfuAsync(image, diskItem);
			}
			if (operationAbortedBeforeWrite)
			{
				// A pre-write safety gate (target-health warning declined, or the identity re-verify catching a
				// changed/renumbered disk) aborted before anything was written. The operation already set its
				// "cancelled" stage message — do NOT claim success, notify success, pop the "USB created" dialog,
				// or eject a drive that was never touched.
				Log("Operation aborted before any write — no changes were made to the target drive.");
				operationTimer.Stop();
				operationStopwatch.Stop();
				UpdateProgressStats();
			}
			else
			{
				ProgressBar.Value = 100.0;
				StatusText.Text = L("SxDone");
				Log("Operation finished successfully.");
				// Freeze the timer/stopwatch BEFORE the modal dialog so elapsed time stops at completion,
				// not when the user dismisses the dialog (the DispatcherTimer keeps ticking while it is open).
				operationTimer.Stop();
				operationStopwatch.Stop();
				UpdateProgressStats();
				NotifyOperationDone(!bitLockerFailedThisRun);   // a requested encryption that failed is not a plain success
				string bootHelp = L("MbBootHelp");
				// The antivirus-reinstall note only makes sense when restoring an actual PC backup/clone (WIM,
				// VHDX, FFU) — that image can genuinely carry an installed, hardware-bound security suite. A
				// fresh install from an official Windows ISO (ModeInstallFromImage) has no antivirus on it at
				// all, so the note was pure noise there — worse, it read as if something HAD been carried over.
				string avNote = ModeBox.SelectedIndex == ModeInstallFromImage ? "" : "\n\n" + L("MbAvCloneNote");
				// Restoring a saved image is not making a USB stick, and this dialog is shared by every mode the
				// Start button dispatches - so a full PC backup written back onto a drive used to finish with
				// "USB creation finished."
				string doneHead = ModeBox.SelectedIndex == ModeRestoreSavedClone ? L("MbRestoreDone") : L("MbUsbDone");
				MessageBox.Show(doneHead + bootHelp + (bitLockerEncrypting ? L("MbBitLockerNote") : "") + (bitLockerFailedThisRun ? "\n\n" + L("MbUsbBitlockerFailed") : "") + BuildDriverDebloatSummary() + BuildWithheldPromiseSummary() + BuildSkippedHiveSummary() + avNote, "DriveForge", MessageBoxButton.OK, bitLockerFailedThisRun ? MessageBoxImage.Exclamation : MessageBoxImage.Asterisk);
				if (EjectWhenDoneCheck.IsChecked == true && !bitLockerEncrypting && await VerifyTargetDiskUnchangedAsync(diskItem, silent: true))
				{
					// The image is written and verified: a drive that will not eject is a note in the log, not a failed write.
					try { await EjectDiskAsync(diskItem.Number); } catch (Exception ejectEx) { Log("Could not eject the drive: " + ejectEx.Message); }
				}
			}
		}
		catch (Exception ex)
		{
			operationFailed = true;
			// A Stop is answered here for every engine behind this button, because a Stop reaches them all the
			// same way: StopButton_Click kills the child, the child exits non-zero, and RunProcessAsync turns that
			// into an exception carrying its exit code. Printed raw, that read as a red failure naming "wimlib-
			// imagex.exe exited with code -1" - and said nothing about the target, which every path behind this
			// button cleans and formats BEFORE it writes. The clone and the .vhdx restore already threw
			// StoppedException themselves; the .wim restore, the .ffu restore and the Windows-USB build did not, so
			// the same key press got two different answers depending on which file the user had picked. Rewritten
			// only when the exception is not ALREADY a cancellation, so a path that words its own stop keeps its words.
			if (stopRequested && ex is not OperationCanceledException) ex = new StoppedException(L("OpStoppedPartial"));
			StatusText.Text = L(stopRequested ? "SxStopped" : "SxFailed");
			NotifyOperationDone(false);
			SaveLogToDesktop();
			ShowError(L("ErrCreateUsb"), ex);
		}
		finally
		{
			operationTimer.Stop();
			operationStopwatch.Stop();
			UpdateProgressStats();
			SetBusy(busy: false);
			// AFTER SetBusy — see the clone path above: its stop-branch resets the stats line, and a user Stop is
			// the most common route to operationFailed.
			if (operationFailed)
			{
				ProgressStatsText.Text = string.Format(L(stopRequested ? "ProgStopped" : "ProgFailed"), FormatDuration(operationStopwatch.Elapsed));
				stopRequested = false;   // see the clone path: the sticky flag would let a later refresh wipe this line
			}
		}
	}


	/// <summary>True when the folder lies on one of these drive letters. A network (UNC) path has none.</summary>
	private static bool IsFolderOnDrive(string folder, IEnumerable<char> letters)
	{
		string root = Path.GetPathRoot(folder) ?? "";
		if (root.Length >= 2 && root[1] == ':' && letters.Any(l => char.ToUpperInvariant(l) == char.ToUpperInvariant(root[0]))) return true;
		// A folder mounted from the target's volume (C:\Mount\Keys) has another letter and the same volume.
		string? here = VolumeIdOf(folder);
		return here != null && letters.Any(l => VolumeIdOf(char.ToUpperInvariant(l) + ":\\") == here);
	}

	private static string? VolumeIdOf(string path)
	{
		try
		{
			var root = new StringBuilder(320);
			if (!GetVolumePathName(path, root, (uint)root.Capacity) || root.Length == 0) return null;
			string mount = root.ToString(); if (!mount.EndsWith("\\")) mount += "\\";
			var guid = new StringBuilder(320);
			return GetVolumeNameForVolumeMountPoint(mount, guid, (uint)guid.Capacity) && guid.Length > 0 ? guid.ToString() : null;
		}
		catch { return null; }
	}

	// The folder is remembered between runs, so it is checked against THIS target every time: a key saved on the drive
	// being erased is destroyed with it, or ends up only inside the volume it is meant to unlock.
	private bool EnsureBitLockerRecoveryFolder(DiskItem target)
	{
		if (string.IsNullOrWhiteSpace(bitLockerRecoveryFolder) && !ChooseBitLockerRecoveryFolder()) return false;
		if (!IsFolderOnDrive(bitLockerRecoveryFolder!, target.DriveLetters)) return true;
		bitLockerRecoveryFolder = "";
		MessageBox.Show(L("MbKeyFolderOnTarget"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation);
		return false;
	}
}
