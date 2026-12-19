using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;

namespace DriveForge;

public partial class MainWindow
{
	/// <summary>
	/// Runs a partition move from its journal: the data copy (continuing from <c>Done</c>), then the partition table. The record is
	/// rewritten after each durable step and removed only when the table points at the new place. Used for the first run and for a
	/// resumed one alike, so the two cannot drift apart.
	/// </summary>
	private bool RunJournaledMove(MoveJournal j, Action<int> progress)
	{
		if (j.Phase == "copy")
		{
			CopyForJournal(j, progress);
			j.Phase = "table"; j.Done = j.Sectors; j.Save();
		}
		ApplyMovedTable(j);
		MoveJournal.Delete(j.Path);
		return true;
	}

	/// <summary>Called after each durable mark; a test throws from it to stand in for a power cut at that exact point.</summary>
	internal Action<long>? MoveMarkHook;

	private void CopyForJournal(MoveJournal j, Action<int> progress)
	{
		using var h = CreateFile($"\\\\.\\PhysicalDrive{j.DiskNumber}", 0xC0000000u /*GENERIC_READ|WRITE*/, 0x3u, IntPtr.Zero, 3u, 0u, IntPtr.Zero);
		if (h.IsInvalid) throw new UserFacingIoException(string.Format(L("ErrOpenDiskWrite"), Marshal.GetLastWin32Error()));
		using var fs = new FileStream(h, FileAccess.ReadWrite);
		// 8 sectors of 512 bytes = 4096: whole sectors on a 4Kn device too, whatever the distance
		OverlapSafeCopy.Run(fs, j.Src, j.Sectors, j.Dst, j.Done,
			mark: m => { j.Done = m; j.Save(); MoveMarkHook?.Invoke(m); },
			flushDevice: () => { fs.Flush(); FlushFileBuffers(h); },
			progress: d => progress((int)Math.Min(100, d * 100 / j.Sectors)),
			align: 8);
	}

	private void ApplyMovedTable(MoveJournal j)
	{
		if (j.Kind == "mbr")
		{
			UpdateMbrEntryStart(j.DiskNumber, j.EntryIndex, j.Dst);   // one sector: it is either the old table or the new one
			UpdateHiddenSectors(j.DiskNumber, j.Dst, j.Sectors, 512);
			return;
		}
		var g = ReadGpt(j.DiskNumber);
		if (!g.Verified)
		{
			// A cut in the middle of writing the table leaves the entries new and the header's checksum old. That state is ours
			// only if the entry already holds the NEW position; then rewriting it with the same values is safe.
			long first = j.EntryIndex < g.NumEntries ? BitConverter.ToInt64(g.Entries, j.EntryIndex * g.EntrySize + 32) : -1;
			if (first != j.NewFirst) throw new UserFacingIoException(L("MvGptVerifyFail"));
		}
		WriteMovedGptEntry(j.DiskNumber, g, j.EntryIndex, j.NewFirst, j.Count);
	}

	/// <summary>Called once the disk list is loaded: offers to finish a move that a power cut or a crash interrupted.</summary>
	private async Task OfferInterruptedMoveAsync()
	{
		var j = MoveJournal.Load();
		if (j == null) return;
		var disk = disks.FirstOrDefault(d => DiskIdentityKey(d) == j.DiskKey);
		if (disk == null)
		{
			Log($"An interrupted partition move is recorded for a disk that is not connected ({j.DiskName}).");
			MessageBox.Show(string.Format(L("MvResumeNoDisk"), j.DiskName), L("MvTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
			return;
		}
		if (disk.IsSystem) { Log("An interrupted move is recorded for the system disk: not resumed from inside Windows."); return; }
		if (MessageBox.Show(string.Format(L("MvResumeAsk"), disk.Number, j.DiskName, j.Phase == "table" ? 100 : j.PercentDone),
				L("MvTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
		j.DiskNumber = disk.Number;   // the number may have changed since the move began; the identity is what matched
		bool ok = false;
		try
		{
			_progressFullRange = true;
			SetBusy(busy: true, L("MvWorking"));
			ProgressBar.Value = j.PercentDone;
			operationStopwatch.Restart(); operationTimer.Start();
			// the disk was taken offline by the interrupted run and stays so across a replug; diskpart refuses to offline it twice
			var state = await RunPowerShellScriptAsync("$ErrorActionPreference='Stop'\r\n(Get-Disk -Number " + disk.Number + ").IsOffline\r\n");
			if (state.ExitCode != 0 || !state.Output.Trim().Equals("True", StringComparison.OrdinalIgnoreCase)) await RunDiskpartAsync(DiskpartScript.OfflineDisk(disk.Number));
			ok = await Task.Run(() => RunJournaledMove(j, pr => Dispatcher.Invoke(() => ProgressBar.Value = pr)));
			await RunDiskpartAsync(DiskpartScript.OnlineDisk(disk.Number));
			ProgressBar.Value = 100.0; SetBusy(busy: false);
			await RefreshDisksAsync();
			Log($"Finished the interrupted partition move on Disk {disk.Number}.");
			MessageBox.Show(string.Format(L("MvDone"), j.EntryIndex + 1), L("MvTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
		}
		catch (Exception ex)
		{
			SetBusy(busy: false);
			operationTimer.Stop(); operationStopwatch.Stop(); ResetProgressWidgets(); StatusText.Text = L("SxReady");
			ShowError(L("ErrMovePhase") + (ok ? "table" : j.Phase) + "]", ex);
		}
		finally { operationTimer.Stop(); operationStopwatch.Stop(); _progressFullRange = false; SetBusy(busy: false); }
	}
}
