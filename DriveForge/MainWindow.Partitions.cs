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
	// Quick-format the selected drive (erases everything). Choose NTFS or exFAT. System disk is protected.
	private async void FormatDrive_Click(object sender, RoutedEventArgs e)
	{
		if (isBusy || _toolOpStarting) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (!(DiskBox.SelectedItem is DiskItem disk)) { MessageBox.Show(L("Mb042"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (disk.IsSystem) { MessageBox.Show(L("Mb043"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Hand); return; }
		if (!IsAdministrator()) { MessageBox.Show(L("Mb044"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		// Hold the reentrancy guard across the WHOLE flow (incl. the confirm / fs-menu / GetDiskContentsAsync awaits that
		// run before SetBusy sets isBusy), so a second destructive tool can't start concurrently in that window.
		_toolOpStarting = true;
		string scriptPath = "";
		bool busyRaised = false;   // true once SetBusy(true) has written the "Formatting Disk N..." status line
		try
		{
			string contents = await GetDiskContentsAsync(disk.Number);
			if (MessageBox.Show(string.Format(L("MbFormatConfirm"), disk.Number, disk.FriendlyName, FormatBytes(disk.Size), contents),
					L("MbFormatTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
				return;

			string[] fsOptions = { L("AmFsNtfs"), L("AmFsExfat"), L("AmFsFat32") };
			int? fsSel = ShowActionMenu(L("AmFormatTitle"), string.Format(L("AmFormatPrompt"), disk.Number), fsOptions,
				new[] { 0xEDA2, 0xEDA2, 0xEDA2 }, null, 0);
			if (fsSel == null) return;
			string fs = fsSel.Value == 0 ? "ntfs" : fsSel.Value == 1 ? "exfat" : "fat32";
			// FAT32 above 32 GB is a limit of Windows' own format UI, not of diskpart and not of FAT32.
			// Measured: diskpart formatted a 476.9 GB partition as FAT32, exit 0, and Windows mounted it and
			// reported FAT32. The comment that used to sit here said the opposite - that the format fails while
			// diskpart still exits 0 - and all three of these guards were built on it. It is wrong on this build.
			//
			// The ADVICE was right and is kept: FAT32 cannot hold a file over 4 GB, and exFAT is the better
			// choice at this size. So the refusal became a warning the user may overrule, and if the format does
			// fail on some other build, the file-system read-back at the end of this flow now says so.
			if (fs == "fat32" && disk.Size > 32L * 1024 * 1024 * 1024
				&& MessageBox.Show(string.Format(L("MbFat32TooBig"), FormatBytes(disk.Size)), L("MbFormatTitle"),
					MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel)
					!= MessageBoxResult.OK)
				return;

			scriptPath = Path.Combine(ElevatedTemp.Path, $"winforge-format-{Guid.NewGuid():N}.txt");
			SetBusy(busy: true, string.Format(L("BzFormat"), disk.Number, fs.ToUpperInvariant()));
			busyRaised = true;
			if (!await VerifyTargetDiskUnchangedAsync(disk)) return; // make sure this is still the same physical drive
			// `create partition` on a disk with NO partition table initialises it as MBR, silently - so a 4 TB
			// drive would come back as a 2 TB volume and be reported as a success. Decide the style, obtain it
			// with the call meant for an uninitialised disk, and check it, before anything is created. Same rule
			// as Quick partition so the two tools cannot disagree: keep GPT if the disk already had it, require
			// GPT above the 2 TB MBR ceiling, otherwise MBR - the friendlier default for removable media.
			string style = disk.Size > 2L * 1024 * 1024 * 1024 * 1024
				|| disk.PartitionStyle?.Equals("GPT", StringComparison.OrdinalIgnoreCase) == true ? "gpt" : "mbr";
			string outp = await CleanDiskAsync(disk.Number);
			await RequireSameDiskAsync(disk);
			if (!await EnsureDiskPartitionStyleAsync(disk.Number, style))
				throw new InvalidOperationException(string.Format(L("ErrInitStyle"), disk.Number, style.ToUpperInvariant()));
			await RequireSameDiskAsync(disk);
			outp += await CreateAndFormatAsync(disk.Number, fs, "DriveForge");
			SetToolOutput("diskpart format\r\n\r\n" + outp);
			await RefreshDisksAsync();
			// The partition STYLE is checked above; the file system was not. diskpart's `format` fails while
			// still exiting 0 - the FAT32-over-32-GB guard in the Create flow exists because of exactly that -
			// and what it leaves behind is a partition with no file system. "ready to use" needs reading back.
			string fsSeen = await FileSystemsOnDiskAsync(disk.Number);
			bool unknown = fsSeen.Length == 0;   // Windows named no file system at all: nothing was confirmed, so nothing may be announced
			bool ok = !unknown && fsSeen.Contains(fs, StringComparison.OrdinalIgnoreCase);
			Log($"Disk {disk.Number}: asked for {fs}, Windows reports {(fsSeen.Length > 0 ? fsSeen : "nothing")} (ok={ok}).");
			MessageBox.Show(unknown ? L("PtUnconfirmed") : ok ? string.Format(L("MbFormatDone"), disk.Number, fs.ToUpperInvariant())
					: string.Format(L("MbFormatNoFs"), disk.Number, fs.ToUpperInvariant()),
				"DriveForge", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
		}
		catch (Exception ex)
		{
			ShowError(L("ErrFormat"), ex);
		}
		finally
		{
			_toolOpStarting = false;   // clear FIRST, so an (unlikely) throw from the cleanup below can't strand the guard
			TryDeleteFile(scriptPath);
			// Pass a status out, like the multi-boot install: SetBusy(false) leaves StatusText alone and nothing else
			// here rewrites it, so the disk-changed return (which throws nothing) - and even a completed format - left
			// "Formatting Disk N as NTFS..." on screen. Exits taken before the status was written pass null, so
			// cancelling the confirm cannot overwrite the previous operation's line.
			SetBusy(busy: false, busyRaised ? L("SxReady") : null);
		}
	}

	// ---------- Partition tools (initialize / convert / check / active / quick-partition / find lost) ----------

	private async Task<string> RunDiskpartAsync(string script)
	{
		string path = Path.Combine(ElevatedTemp.Path, $"driveforge-dp-{Guid.NewGuid():N}.txt");
		try { await File.WriteAllTextAsync(path, script, Encoding.ASCII); return await RunProcessCaptureAsync("diskpart.exe", "/s " + QuoteArgument(path)); }
		finally { TryDeleteFile(path); }
	}

	// Largest unallocated extent on a disk, in bytes (0 if it can't be read) — the size an unsized `create partition
	// primary` will actually consume. Used to size-check FAT32 against the real hole instead of the whole disk.
	private async Task<long> LargestFreeExtentBytesAsync(int diskNumber)
	{
		try
		{
			string s = await RunProcessCaptureAsync("powershell.exe",
				"-NoProfile -Command " + QuoteArgument($"(Get-Disk -Number {diskNumber} -ErrorAction SilentlyContinue).LargestFreeExtent"));
			return long.TryParse(s.Trim(), out long v) ? v : 0;
		}
		catch { return 0; }
	}

	// Start offsets (bytes) of the partitions currently in a disk's live table. Used to tell a found VBR that IS a
	// known partition from one that is genuinely lost (not in the table).
	private async Task<List<long>> LivePartitionOffsetsAsync(int diskNumber)
	{
		var offsets = new List<long>();
		try
		{
			string s = await RunProcessCaptureAsync("powershell.exe",
				"-NoProfile -Command " + QuoteArgument($"Get-Partition -DiskNumber {diskNumber} -ErrorAction SilentlyContinue | ForEach-Object {{ $_.Offset }}"));
			foreach (var line in (s ?? "").Split('\n'))
				if (long.TryParse(line.Trim(), out long o) && o > 0) offsets.Add(o);
		}
		catch { }
		return offsets;
	}

	// 0 when it cannot be read.
	// 64 TiB, in MB: far past any real disk, small enough that no size or sector count computed from it can wrap.
	private const long MaxPartitionMegabytes = 1L << 26;

	private async Task<int> LogicalSectorSizeAsync(int diskNumber)
	{
		try
		{
			string s = await RunProcessCaptureAsync("powershell.exe",
				"-NoProfile -Command " + QuoteArgument($"(Get-Disk -Number {diskNumber} -ErrorAction SilentlyContinue).LogicalSectorSize"));
			return int.TryParse(s.Trim(), out int v) ? v : 0;
		}
		catch { return 0; }
	}

	// Real size of a mounted volume, in bytes (0 if it can't be read). Used to tell whether a diskpart shrink/extend
	// actually changed anything — diskpart exits 0 even when it declines the operation, and its text is localized.
	private async Task<long> VolumeSizeBytesAsync(char letter)
	{
		try
		{
			string s = await RunProcessCaptureAsync("powershell.exe",
				"-NoProfile -Command " + QuoteArgument($"(Get-Volume -DriveLetter {letter} -ErrorAction SilentlyContinue).Size"));
			return long.TryParse(s.Trim(), out long v) ? v : 0;
		}
		catch { return 0; }
	}

	private bool GuardSystemDisk(DiskItem disk)
	{
		if (disk.IsSystem) { MessageBox.Show(L("PtSystemBlocked"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Hand); return false; }
		return true;
	}

	private async Task<bool> ConfirmDestructive(DiskItem disk, string action)
	{
		string contents = await GetDiskContentsAsync(disk.Number);
		if (MessageBox.Show(string.Format(L("PtConfirmBody"), action, disk.Number, disk.FriendlyName, FormatBytes(disk.Size), contents),
			"DriveForge", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
			return false;
		// Last line of defence: make sure the disk at this number is still the exact one the user just reviewed,
		// before any destructive diskpart 'clean' runs.
		return await VerifyTargetDiskUnchangedAsync(disk);
	}

	private async void PartitionTool_Click(object sender, RoutedEventArgs e)
	{
		if (isBusy || _toolOpStarting) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		_toolOpStarting = true;
		try
		{
			if (!(DiskBox.SelectedItem is DiskItem disk)) { MessageBox.Show(L("PtNoDisk"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
			if (!IsAdministrator()) { MessageBox.Show(L("Mb045"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
			int? a = ShowActionMenu(L("PtTitle"), string.Format(L("PtPrompt"), disk.Number),
				new[] { L("PtResize"), L("MvPartOption"), L("PtCreate"), L("PtDelete"), L("PtQuickPart"), L("PtInit"), L("PtConvert"), L("PtCheck"), L("PtActive"), L("PtFindLost") },
				new[] { 0xE9D9, 0xE90F, 0xE710, 0xE74D, 0xE777, 0xEDA2, 0xE72C, 0xE8FE, 0xE7C1, 0xE721 },
				new[] { false, false, false, true, true, true, true, false, false, false }, 0);
			if (a == null) return;
			switch (a.Value)
			{
				case 0: await ResizePartitionFlow(disk); break;
				case 1: await MovePartitionFlow(disk); break;
				case 2: await CreatePartitionFlow(disk); break;
				case 3: await DeletePartitionFlow(disk); break;
				case 4: await QuickPartitionFlow(disk); break;
				case 5: await InitializeDiskFlow(disk); break;
				case 6: await ConvertPartStyleFlow(disk); break;
				case 7: await CheckFsFlow(disk); break;
				case 8: await SetActiveFlow(disk); break;
				case 9: await FindLostPartitionsFlow(disk); break;
			}
		}
		finally { _toolOpStarting = false; }
	}

	private async Task QuickPartitionFlow(DiskItem disk)
	{
		if (!GuardSystemDisk(disk)) return;
		int? cnt = ShowChooserDialog(L("PtQuickPart"), string.Format(L("PtCountPrompt"), disk.Number), new[] { "1", "2", "3", "4" }, 0);
		if (cnt == null) return;
		int n = cnt.Value + 1;
		int? fsSel = ShowActionMenu(L("PtQuickPart"), L("PtFsPrompt"), new[] { "NTFS", "exFAT", "FAT32" },
			new[] { 0xEDA2, 0xEDA2, 0xEDA2 }, null, 0);
		if (fsSel == null) return;
		string fs = fsSel.Value == 0 ? "ntfs" : fsSel.Value == 1 ? "exfat" : "fat32";
		// FAT32 above 32 GB is a limit of Windows' own format UI, not of diskpart and not of FAT32.
		// Measured: diskpart formatted a 476.9 GB partition as FAT32, exit 0, and Windows mounted it and
		// reported FAT32. The comment that used to sit here said the opposite - that the format fails while
		// diskpart still exits 0 - and all three of these guards were built on it. It is wrong on this build.
		//
		// The ADVICE was right and is kept: FAT32 cannot hold a file over 4 GB, and exFAT is the better
		// choice at this size. So the refusal became a warning the user may overrule, and if the format does
		// fail on some other build, the file-system read-back at the end of this flow now says so.
		//
		// It still measures the BIGGEST partition the script will create, because that is the one the
		// warning is about: partitions 1..n-1 get an explicit size=each, but the LAST one is emitted
		// unsized, so it swallows the remainder (the 200 MB reserve + the division remainder) and is
		// always larger than `each` - looking at `each` would describe the wrong partition.
		long usableMb = disk.Size / (1024 * 1024) - 200;
		long each = usableMb / n;
		long lastMb = disk.Size / (1024 * 1024) - (n - 1) * each;
		if (fs == "fat32" && lastMb > 32L * 1024
			&& MessageBox.Show(string.Format(L("MbFat32TooBig"), FormatBytes(lastMb * 1024 * 1024)), L("PtQuickPart"),
				MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel)
				!= MessageBoxResult.OK)
		{
			return;
		}
		// FAT32 has a MINIMUM too: Windows needs at least 65527 clusters for a FAT32 volume, so below
		// roughly 32 MB it cannot make one. The generic PtTooSmall check below only requires 16 MB, so
		// bound it here for FAT32.
		//
		// This used to add that the failure is silent because diskpart exits 0. That was the same claim
		// measured false for the 32 GB maximum (diskpart formatted 476.9 GB as FAT32, exit 0, and Windows
		// mounted it), and the minimum case has NOT been measured either way - so the guard stays on the
		// strength of the cluster limit, which is documented, and claims nothing about the exit code.
		if (fs == "fat32" && each < 33)
		{
			MessageBox.Show(string.Format(L("PtTooSmall"), n), L("PtQuickPart"), MessageBoxButton.OK, MessageBoxImage.Exclamation);
			return;
		}
		if (!await ConfirmDestructive(disk, L("PtQuickPart"))) return;
		string style = disk.Size > 2L * 1024 * 1024 * 1024 * 1024 || disk.PartitionStyle?.Equals("GPT", StringComparison.OrdinalIgnoreCase) == true ? "gpt" : "mbr";
		var sb = new StringBuilder();
		sb.Append($"select disk {disk.Number}\r\n");
		if (n > 1 && (usableMb <= 0 || each < 16)) // multiple partitions need an explicit size=; a too-small disk would yield an invalid diskpart script (after 'clean' already wiped it)
		{
			MessageBox.Show(string.Format(L("PtTooSmall"), n), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation);
			return;
		}
		for (int i = 0; i < n; i++)
		{
			sb.Append(i < n - 1 ? $"create partition primary size={each}\r\n" : "create partition primary\r\n");
			sb.Append($"format fs={fs} quick label=DriveForge{(n > 1 ? (i + 1).ToString() : "")}\r\nassign\r\n");
		}
		sb.Append("exit\r\n");
		try
		{
			SetBusy(busy: true, string.Format(L("PtWorking"), L("PtQuickPart")));
			// `clean` first, then the style obtained and CHECKED, then the partitions: asking `convert` for it
			// fails on a disk with no partition table, and diskpart abandons the rest of the script at the first
			// error - leaving the disk wiped with nothing on it.
			string outp = await CleanDiskAsync(disk.Number);
			await RequireSameDiskAsync(disk);
			if (!await EnsureDiskPartitionStyleAsync(disk.Number, style))
				throw new InvalidOperationException(string.Format(L("ErrInitStyle"), disk.Number, style.ToUpperInvariant()));
			await RequireSameDiskAsync(disk);
			outp += await RunDiskpartAsync(sb.ToString());
			SetToolOutput("diskpart quick partition\r\n\r\n" + outp);
			await RefreshDisksAsync();
			// The script above is n create+format pairs, and the comment three lines up says what happens when
			// one of them fails: diskpart abandons the rest and still exits 0. This message names a COUNT and a
			// file system, so count them and read the file systems back.
			int made = await PartitionCountAsync(disk.Number);
			string fsSeen = await FileSystemsOnDiskAsync(disk.Number);
			// Every partition asked for must carry the file system asked for: "NTFS,RAW" has one NTFS among two, not two.
			int withFs = fsSeen.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries).Count(x => string.Equals(x, fs, StringComparison.OrdinalIgnoreCase));
			bool unknown = made < 0;
			bool ok = !unknown && made >= n && withFs >= n;
			Log($"Quick partition: Disk {disk.Number} asked {n} x {fs}, has {made} partition(s), file systems: {(fsSeen.Length > 0 ? fsSeen : "none")} (ok={ok}).");
			MessageBox.Show((unknown ? L("PtUnconfirmed") : ok ? string.Format(L("PtQuickDone"), disk.Number, n, fs.ToUpperInvariant())
					: string.Format(L("PtQuickPartial"), disk.Number, Math.Max(made, 0), n,
						fsSeen.Length > 0 ? fsSeen : "-"))
				+ "\r\n\r\n" + (outp.Length > 600 ? outp.Substring(outp.Length - 600) : outp),
				"DriveForge", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
		}
		catch (Exception ex) { ShowError(L("ErrQuickPart"), ex); }
		finally { SetBusy(busy: false); }
	}

	// The largest this volume could be grown to, in bytes, or -1 when Windows will not say. Windows can only
	// extend into unallocated space that DIRECTLY follows the partition, which is exactly what
	// Get-PartitionSupportedSize reports - so this answers "is there anywhere to grow?" without asking
	// diskpart to try and fail.
	private async Task<long> VolumeMaxSizeBytesAsync(char letter)
	{
		try
		{
			string script = "$s = Get-PartitionSupportedSize -DriveLetter " + letter + " -ErrorAction Stop; [int64]$s.SizeMax";
			string raw = await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(script));
			foreach (string line in raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
				if (long.TryParse(line.Trim(), out long v) && v > 0) return v;
		}
		catch { }
		return -1L;
	}

	/// <summary>
	/// The smallest the volume can be made, from Get-PartitionSupportedSize - so "how much can be freed" is
	/// now - min. diskpart's own `shrink querymax` was asked this before and answered 0 MB on a volume where
	/// Windows reported 622 MB of headroom (measured), and that 0 went straight into the prompt the user reads.
	/// </summary>
	private async Task<long> VolumeMinSizeBytesAsync(char letter)
	{
		try
		{
			string script = "$s = Get-PartitionSupportedSize -DriveLetter " + letter + " -ErrorAction Stop; [int64]$s.SizeMin";
			string raw = await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(script));
			foreach (string line in raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
				if (long.TryParse(line.Trim(), out long v) && v > 0) return v;
		}
		catch { }
		return -1L;
	}


	/// <summary>
	/// Deletes the volume with Windows' own partition API. Returns "" on success, else the reason.
	///
	/// Same measured reason as its resize sibling: on a virtual disk diskpart's `delete volume override`
	/// refuses with 0x80070002 ("The system cannot find the file specified") and leaves the volume where it
	/// was, while Remove-Partition deletes it and leaves the neighbouring partition untouched.
	/// </summary>
	private async Task<string> RemoveVolumeApiAsync(PartitionIdentity id)
	{
		try
		{
			// By identity, never by drive letter: the partition is looked up by disk, start and length, and removed only
			// if exactly that one is found. A letter names whatever holds it NOW.
			string script = "$ErrorActionPreference = 'Stop'; try { $p = @(" + PartitionSelector(id) + "); "
				+ "if ($p.Count -ne 1) { throw 'the partition is no longer where it was' }; "
				+ "$p | Remove-Partition -Confirm:$false; 'DF-DELETE-OK' } catch { 'DF-DELETE-FAIL: ' + $_.Exception.Message }";
			string raw = await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(script));
			if (raw.Contains("DF-DELETE-OK", StringComparison.Ordinal)) return "";
			string why = raw.Trim();
			return why.Length == 0 ? "Remove-Partition produced no output" : why;
		}
		catch (Exception ex) { return ex.Message; }
	}


	/// <summary>
	/// Resizes the volume with Windows' own partition API. Returns "" on success, else the reason.
	///
	/// MEASURED on a virtual disk with a fresh NTFS volume: diskpart refuses BOTH directions with
	/// "The system cannot find the file specified" - which names no file and explains nothing - while
	/// Resize-Partition shrinks 1008 MB to 808 MB and grows it back. The old engine stays as a fallback,
	/// so nothing that worked before stops working.
	/// </summary>
	private async Task<string> ResizeVolumeApiAsync(PartitionIdentity id, long targetBytes)
	{
		try
		{
			// $ErrorActionPreference, not -ErrorAction: a terminating error prints to stderr and that is what
			// gets captured; a silent cmdlet would look like success to the caller. The partition is found by
			// disk, start and length - not by a drive letter that may have moved to its neighbour.
			string script = "$ErrorActionPreference = 'Stop'; try { $p = @(" + PartitionSelector(id) + "); "
				+ "if ($p.Count -ne 1) { throw 'the partition is no longer where it was' }; "
				+ "$p | Resize-Partition -Size " + targetBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)
				+ "; 'DF-RESIZE-OK' } catch { 'DF-RESIZE-FAIL: ' + $_.Exception.Message }";
			string raw = await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(script));
			if (raw.Contains("DF-RESIZE-OK", StringComparison.Ordinal)) return "";
			string why = raw.Trim();
			return why.Length == 0 ? "Resize-Partition produced no output" : why;
		}
		catch (Exception ex) { return ex.Message; }
	}


	// Grow or shrink a partition without destroying data. Windows' own partition API does the work, with
	// diskpart shrink/extend kept as a fallback. Extend only fills unallocated space immediately AFTER the
	// volume; shrink frees space at its end.
	private async Task ResizePartitionFlow(DiskItem disk)
	{
		if (!GuardSystemDisk(disk)) return;   // never shrink/extend the running Windows volume (e.g. C:)
		var letters = disk.DriveLetters?.ToList() ?? new List<char>();
		if (letters.Count == 0) { MessageBox.Show(L("PtNoVolumes"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Information); return; }
		char letter;
		if (letters.Count == 1) letter = letters[0];
		else { int? pick = ShowChooserDialog(L("PtResize"), L("PtPickVolume"), letters.Select(l => l + ":").ToArray(), 0); if (pick == null) return; letter = letters[pick.Value]; }
		// Pinned before any question is asked: this disk, this start, this length. See DeletePartitionFlow.
		PartitionIdentity? chosen = await PartitionIdentityAsync(letter);
		if (chosen == null || chosen.Value.Disk != disk.Number)
		{
			MessageBox.Show(string.Format(L("PtIdentityChanged"), letter), L("PtResize"), MessageBoxButton.OK, MessageBoxImage.Exclamation);
			return;
		}

		int? mode = ShowActionMenu(L("PtResize"), string.Format(L("PtResizePrompt"), letter), new[] { L("PtGrow"), L("PtShrink") },
			new[] { 0xE710, 0xE738 }, null, 0);
		if (mode == null) return;

		string cmd; string working;
		// The size to resize TO, for the API engine; 0 means "could not work it out, use diskpart only".
		long targetBytes = 0;
		if (mode.Value == 1) // shrink
		{
			// How much can be freed, from WINDOWS, not from diskpart. Measured on a fresh 1008 MB NTFS volume:
			// Get-PartitionSupportedSize said 622 MB could go, diskpart's `shrink querymax` said 0 - and that 0
			// was what the prompt below showed the person, who would read it as "nothing can be freed here".
			long nowBytes = await VolumeSizeBytesAsync(letter);
			long minBytes = await VolumeMinSizeBytesAsync(letter);
			long maxMb = (nowBytes > 0 && minBytes > 0 && nowBytes > minBytes)
				? (nowBytes - minBytes) / (1024 * 1024)
				: 0;
			string? amt = ShowInputDialog(L("PtShrink"), string.Format(L("PtShrinkPrompt"), letter, maxMb), maxMb > 0 ? maxMb.ToString() : "1024");
			if (amt == null) return;
			if (!long.TryParse(amt.Trim(), out long mb) || mb <= 0 || mb > MaxPartitionMegabytes) { MessageBox.Show(L("PtBadAmount"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
			if (MessageBox.Show(string.Format(L("PtShrinkConfirm"), letter, mb), "DriveForge", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
			if (nowBytes > 0) targetBytes = nowBytes - mb * 1024L * 1024L;
			cmd = DiskpartScript.ShrinkVolume(letter, mb);
			working = string.Format(L("PtResizeWorking"), letter);
		}
		else // grow / extend
		{
			// Ask BEFORE the amount prompt and before diskpart. Windows can only extend a partition into free
			// space that DIRECTLY follows it, and when there is none diskpart fails with "The system cannot find
			// the file specified" - which names no file, explains nothing, and made the app offer a bug report
			// for a disk that is simply full. Get-PartitionSupportedSize answers the question exactly.
			long growNow = await VolumeSizeBytesAsync(letter);
			long growMax = await VolumeMaxSizeBytesAsync(letter);
			// 8 MiB of slack: the supported size is rounded to alignment, and a few megabytes of padding is not
			// room worth offering. Both reads must have succeeded - an unreadable size is not evidence of no room.
			if (growNow > 0 && growMax > 0 && growMax - growNow < 8L * 1024 * 1024)
			{
				MessageBox.Show(string.Format(L("PtGrowNoRoom"), letter), L("PtGrow"), MessageBoxButton.OK, MessageBoxImage.Information);
				return;
			}
			string? amt = ShowInputDialog(L("PtGrow"), string.Format(L("PtGrowPrompt"), letter), "");
			if (amt == null) return;
			amt = amt.Trim();
			string extend;
			if (amt.Length == 0) extend = "extend";
			else if (long.TryParse(amt, out long mb) && mb > 0 && mb <= MaxPartitionMegabytes) extend = $"extend size={mb}";
			else { MessageBox.Show(L("PtBadAmount"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
			if (MessageBox.Show(string.Format(L("PtGrowConfirm"), letter), "DriveForge", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
			// Empty means "all the free space right after it", which is exactly the API's SizeMax.
			if (amt.Length == 0) { if (growMax > 0) targetBytes = growMax; }
			else if (growNow > 0 && long.TryParse(amt, out long addMb) && addMb > 0 && addMb <= MaxPartitionMegabytes) targetBytes = growNow + addMb * 1024L * 1024L;
			cmd = DiskpartScript.ExtendVolume(letter, extend);
			working = string.Format(L("PtResizeWorking"), letter);
		}

		// The questions took time; the letter may have moved to another partition meanwhile.
		if (await PartitionIdentityAsync(letter) != chosen)
		{
			MessageBox.Show(string.Format(L("PtIdentityChanged"), letter), L("PtResize"), MessageBoxButton.OK, MessageBoxImage.Exclamation);
			return;
		}
		PartitionIdentity target = chosen.Value;
		try
		{
			SetBusy(busy: true, working);
			long sizeBefore = await VolumeSizeBytesAsync(letter);   // baseline for the before/after check below
			// Windows' own API first, diskpart only if that could not be used or did not take. On a virtual disk
			// diskpart refuses both directions outright (measured), so leading with it meant the tool simply did
			// not work there - and a non-zero exit code THROWS, which turned an ordinary refusal into the crash
			// dialog with a bug-report invitation. A refusal is not a crash: it is caught here and left to the
			// before/after measurement below, which is the only arbiter either engine gets.
			string outp = "";
			bool apiOk = false;
			if (targetBytes > 0)
			{
				string why = await ResizeVolumeApiAsync(target, targetBytes);
				apiOk = why.Length == 0;
				outp = "Resize-Partition (disk " + target.Disk + ", offset " + target.Offset + ") -Size " + targetBytes
					+ (apiOk ? "  ->  OK" : "  ->  " + why);
			}
			if (!apiOk)
			{
				// diskpart names the volume by letter only, so the letter is checked once more against what was confirmed.
				if (await PartitionIdentityAsync(letter) != chosen)
					outp += (outp.Length > 0 ? "\r\n\r\n" : "") + string.Format(L("PtIdentityChanged"), letter);
				else
				{
					try { outp += (outp.Length > 0 ? "\r\n\r\n" : "") + await RunDiskpartAsync(cmd); }
					catch (Exception dex) { outp += "\r\n\r\ndiskpart: " + dex.Message; }
				}
			}
			SetToolOutput("resize\r\n\r\n" + outp);
			Log($"Resize volume {letter}: ({(mode.Value == 1 ? "shrink" : "extend")}).");
			await RefreshDisksAsync();
			// diskpart exits 0 even when it DECLINED the shrink/extend (not enough reclaimable space, no adjacent free
			// space) or applied only part of it, and its result text is localized so it can't be parsed. The only
			// locale-safe way to know whether anything actually changed is to compare the real volume size before/after —
			// otherwise a no-op is reported as a green success and the user plans around space that was never freed.
			long sizeAfter = await VolumeSizeBytesAsync(letter);
			bool measured = sizeBefore > 0 && sizeAfter > 0;
			// Not measured is not "worked": a size that could not be read on either side leaves the result unknown.
			bool ok = measured && (mode.Value == 1 ? sizeAfter < sizeBefore : sizeAfter > sizeBefore);
			string deltaNote = measured ? "\r\n\r\n" + FormatBytes(sizeBefore) + "  ->  " + FormatBytes(sizeAfter) : "";
			Log($"Volume {letter}: {sizeBefore} -> {sizeAfter} bytes (measured={measured}, ok={ok}).");
			MessageBox.Show((!measured ? L("PtUnconfirmed") : ok ? string.Format(L("PtResizeDone"), letter) : L("PtResizeFailed")) + deltaNote + "\r\n\r\n" + (outp.Length > 600 ? outp.Substring(outp.Length - 600) : outp),
				"DriveForge", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
		}
		catch (Exception ex) { ShowError(L("ErrResize"), ex); }
		finally { SetBusy(busy: false); }
	}

	private static void ReadFull(FileStream fs, byte[] buf, int count)
	{
		int g = 0; while (g < count) { int r = fs.Read(buf, g, count - g); if (r <= 0) break; g += r; }
		if (g < count) throw new EndOfStreamException($"Short read from the disk: got {g} of {count} bytes. Aborting to avoid writing stale data."); // never write a partially-filled buffer over a partition/MBR
	}

	private static string PartTypeName(byte t) => t switch
	{
		0x07 => "NTFS/exFAT", 0x0B or 0x0C => "FAT32", 0x06 or 0x0E or 0x04 or 0x01 => "FAT", 0x83 => "Linux", 0x82 => "Linux swap", _ => $"type 0x{t:X2}"
	};

	/// <summary>
	/// The partitions of a plain MBR disk, or null when sector 0 is not a plain MBR partition table. Moving a partition rewrites
	/// bytes of sector 0 as though they were a table entry, so "it looks like one" is not enough: the 55 AA signature must be
	/// there, every boot flag must be 00 or 80 (a boot sector's bytes at 446 are not), a GPT protective entry (EE) or a GPT
	/// header at LBA 1 means the disk is not plain MBR, and an extended container (05, 0F, 85) is not a partition that can be
	/// moved by itself - its logical partitions keep absolute positions.
	/// </summary>
	internal static List<MbrEntry>? ParseMbrTable(byte[] sector0, byte[] sector1)
	{
		if (sector0.Length < 512 || sector0[510] != 0x55 || sector0[511] != 0xAA) return null;
		if (sector1.Length >= 8 && Encoding.ASCII.GetString(sector1, 0, 8) == "EFI PART") return null;
		var list = new List<MbrEntry>();
		for (int i = 0; i < 4; i++)
		{
			int eo = 446 + i * 16;
			byte flag = sector0[eo];
			if (flag != 0x00 && flag != 0x80) return null;
			byte type = sector0[eo + 4];
			if (type == 0xEE || type == 0xEF) return null;
			long start = BitConverter.ToUInt32(sector0, eo + 8);
			long cnt = BitConverter.ToUInt32(sector0, eo + 12);
			if (type == 0 || cnt == 0) continue;
			if (type == 0x05 || type == 0x0F || type == 0x85) continue;
			list.Add(new MbrEntry { Index = i, Type = type, StartLBA = start, Sectors = cnt, Fs = "" });
		}
		return list;
	}

	/// <summary>
	/// The extended containers of an MBR (types 05, 0F, 85), as the space they claim. They are not offered to move, so ParseMbrTable leaves them
	/// out, but they hold the logical volumes: a move whose destination reached into one would overwrite them, and nothing else in the move
	/// checks that.
	/// </summary>
	internal static List<MbrEntry> ParseMbrContainers(byte[] sector0)
	{
		var list = new List<MbrEntry>();
		if (sector0.Length < 512 || sector0[510] != 0x55 || sector0[511] != 0xAA) return list;
		for (int i = 0; i < 4; i++)
		{
			int eo = 446 + i * 16;
			byte type = sector0[eo + 4];
			if (type != 0x05 && type != 0x0F && type != 0x85) continue;
			long cnt = BitConverter.ToUInt32(sector0, eo + 12);
			if (cnt == 0) continue;
			list.Add(new MbrEntry { Index = i, Type = type, StartLBA = BitConverter.ToUInt32(sector0, eo + 8), Sectors = cnt, Fs = "" });
		}
		return list;
	}

	private List<MbrEntry> ReadMbrContainers(int diskNumber)
	{
		using var h = CreateFile($"\\\\.\\PhysicalDrive{diskNumber}", GenericRead, 0x3u, IntPtr.Zero, 3u, 0u, IntPtr.Zero);
		if (h.IsInvalid) throw new UserFacingIoException(L("ErrOpenDiskRead"));
		using var fs = new FileStream(h, FileAccess.Read);
		byte[] mbr = new byte[512]; fs.Seek(0, SeekOrigin.Begin); ReadFull(fs, mbr, 512);
		return ParseMbrContainers(mbr);
	}

	private List<MbrEntry> ReadMbrEntries(int diskNumber)
	{
		var list = new List<MbrEntry>();
		using var h = CreateFile($"\\\\.\\PhysicalDrive{diskNumber}", GenericRead, 0x3u, IntPtr.Zero, 3u, 0u, IntPtr.Zero);
		if (h.IsInvalid) throw new UserFacingIoException(L("ErrOpenDiskRead"));
		using var fs = new FileStream(h, FileAccess.Read);
		byte[] mbr = new byte[512]; fs.Seek(0, SeekOrigin.Begin); ReadFull(fs, mbr, 512);
		byte[] lba1 = new byte[512]; fs.Seek(512, SeekOrigin.Begin); ReadFull(fs, lba1, 512);
		foreach (var raw in ParseMbrTable(mbr, lba1) ?? throw new UserFacingIoException(L("MvNotPlainMbr")))
		{
			int i = raw.Index; byte type = raw.Type; long start = raw.StartLBA; long cnt = raw.Sectors;
			string fsName;
			try { byte[] vbr = new byte[512]; fs.Seek(start * 512L, SeekOrigin.Begin); ReadFull(fs, vbr, 512); fsName = IdentifyVbr(vbr, 0)?.Fs ?? PartTypeName(type); }
			catch { fsName = PartTypeName(type); }
			list.Add(new MbrEntry { Index = i, Type = type, StartLBA = start, Sectors = cnt, Fs = fsName });
		}
		return list;
	}

	// Saves the disk's current 512-byte MBR (partition table + boot code) to the Desktop before a destructive raw move,
	// so the original layout can be restored if the move is interrupted. Best-effort: returns the path, or null.
	/// <summary>Pushes written data to the device and FAILS when the device says it could not: a flush that is ignored lets a record or a
	/// partition table claim data is on the disk that is still only in a cache. The message is the system's own, in the user's language.</summary>
	internal static void FlushToDevice(FileStream fs, Microsoft.Win32.SafeHandles.SafeFileHandle h)
	{
		fs.Flush();
		if (!FlushFileBuffers(h)) throw new IOException(new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message);
	}

	private string? SaveMbrBackup(int diskNumber)
	{
		try
		{
			byte[] mbr = new byte[512];
			using (var h = CreateFile($"\\\\.\\PhysicalDrive{diskNumber}", GenericRead, 0x3u, IntPtr.Zero, 3u, 0u, IntPtr.Zero))
			{
				if (h.IsInvalid) return null;
				using var fs = new FileStream(h, FileAccess.Read);
				ReadFull(fs, mbr, 512);
			}
			string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
				$"DriveForge-MBR-backup-Disk{diskNumber}-{DateTime.Now:yyyyMMdd-HHmmss}.bin");
			File.WriteAllBytes(path, mbr);
			return path;
		}
		catch { return null; }
	}

	private void UpdateMbrEntryStart(int diskNumber, int entryIndex, long newStartLBA)
	{
		using var h = CreateFile($"\\\\.\\PhysicalDrive{diskNumber}", 0xC0000000u, 0x3u, IntPtr.Zero, 3u, 0u, IntPtr.Zero);
		if (h.IsInvalid) throw new UserFacingIoException(string.Format(L("ErrOpenDiskWrite"), Marshal.GetLastWin32Error()));
		using var fs = new FileStream(h, FileAccess.ReadWrite);
		byte[] mbr = new byte[512]; fs.Seek(0, SeekOrigin.Begin); ReadFull(fs, mbr, 512);
		int eo = 446 + entryIndex * 16;
		uint v = (uint)newStartLBA;
		mbr[eo + 8] = (byte)(v & 0xFF); mbr[eo + 9] = (byte)((v >> 8) & 0xFF); mbr[eo + 10] = (byte)((v >> 16) & 0xFF); mbr[eo + 11] = (byte)((v >> 24) & 0xFF);
		fs.Seek(0, SeekOrigin.Begin); fs.Write(mbr, 0, 512); FlushToDevice(fs, h);
	}

	// A moved partition keeps its old start sector in its own boot sector ("hidden sectors", offset 0x1C). The Windows
	// boot code on an MBR disk adds that number to every read, so a moved boot partition no longer starts. NTFS and FAT
	// only; returns how many boot sectors (primary and backup copy) were rewritten.
	internal static int SetHiddenSectors(Stream disk, long partStartBytes, long partBytes, long startSector, int sectorSize)
	{
		if (startSector < 0 || startSector > uint.MaxValue) return 0;
		byte[] boot = new byte[sectorSize];
		disk.Seek(partStartBytes, SeekOrigin.Begin); disk.ReadExactly(boot);
		bool Is(byte[] b, int at, string text) => Encoding.ASCII.GetString(b, at, text.Length) == text;
		bool ntfs = Is(boot, 3, "NTFS    "), fat32 = Is(boot, 0x52, "FAT32   "), fat = Is(boot, 0x36, "FAT1");
		if (!ntfs && !fat32 && !fat) return 0;
		if (boot.Length < 512 || boot[510] != 0x55 || boot[511] != 0xAA) return 0;   // not a boot sector at all: leave it alone
		long bytesPerSector = BitConverter.ToUInt16(boot, 0x0B);
		// A count read from a boot sector times the sector size can wrap past 2^63 into a small positive number that lands inside the partition,
		// so the count is bounded by the partition's own length BEFORE it is multiplied.
		long backupSectors = ntfs ? BitConverter.ToInt64(boot, 0x28) : fat32 ? BitConverter.ToUInt16(boot, 0x32) : 0;
		long backupAt = bytesPerSector > 0 && backupSectors > 0 && backupSectors <= partBytes / bytesPerSector ? backupSectors * bytesPerSector : 0;
		int written = 0;
		foreach (long at in new[] { 0L, backupAt })
		{
			if (at != 0 && (at < 0 || at % sectorSize != 0 || at + sectorSize > partBytes)) continue;
			if (at == 0 && written > 0) continue;
			byte[] sector = new byte[sectorSize];
			disk.Seek(partStartBytes + at, SeekOrigin.Begin); disk.ReadExactly(sector);
			if (ntfs ? !Is(sector, 3, "NTFS    ") : fat32 ? !Is(sector, 0x52, "FAT32   ") : !Is(sector, 0x36, "FAT1")) continue;
			if (at != 0)
			{
				// A second copy is believed only when it AGREES with the first: the same signature and geometry, and (FAT32) a place
				// inside the reserved area. A sector that merely says "FAT32" at the right offset can be ordinary file data.
				if (sector[510] != 0x55 || sector[511] != 0xAA) continue;
				if (!sector.AsSpan(0x0B, 3).SequenceEqual(boot.AsSpan(0x0B, 3))) continue;
				if (fat32)
				{
					int reserved = BitConverter.ToUInt16(boot, 0x0E);
					long backupSector = at / bytesPerSector;
					if (backupSector <= 0 || backupSector >= reserved) continue;
					if (!sector.AsSpan(0x0E, 2).SequenceEqual(boot.AsSpan(0x0E, 2)) || !sector.AsSpan(0x24, 4).SequenceEqual(boot.AsSpan(0x24, 4))) continue;
				}
			}
			WriteUInt32(sector, 0x1C, (uint)startSector);
			disk.Seek(partStartBytes + at, SeekOrigin.Begin); disk.Write(sector, 0, sector.Length);
			written++;
		}
		return written;
	}

	// A partition that boots from its own boot sector keeps the OLD start position there until this runs, so a failure is a failed move:
	// it throws, the record of the move stays, and the next start offers to finish it (the table step is safe to repeat).
	private void UpdateHiddenSectors(int diskNumber, long startSector, long sectors, int sectorSize)
	{
		using var h = CreateFile($"\\\\.\\PhysicalDrive{diskNumber}", 0xC0000000u, 0x3u, IntPtr.Zero, 3u, 0u, IntPtr.Zero);
		if (h.IsInvalid) throw new UserFacingIoException(string.Format(L("ErrOpenDiskWrite"), Marshal.GetLastWin32Error()));
		using var fs = new FileStream(h, FileAccess.ReadWrite, 1);
		int written = SetHiddenSectors(fs, startSector * sectorSize, sectors * sectorSize, startSector, sectorSize);
		FlushToDevice(fs, h);
		Log("Boot sector start position updated in " + written + " place(s).");
	}

	private async Task MovePartitionFlow(DiskItem disk)
	{
		if (!GuardSystemDisk(disk)) return;
		// Detect the partition style LIVE from the disk (not the possibly-stale cached DiskItem), so a disk
		// converted outside the app still routes correctly.
		if (IsGptDisk(disk.Number)) { await MoveGptFlow(disk); return; }

		// Everything below counts in 512-byte sectors; on another size it would move the wrong bytes.
		int sector = await LogicalSectorSizeAsync(disk.Number);
		if (sector <= 0) { MessageBox.Show(L("MvSectorUnknown"), L("MvTitle"), MessageBoxButton.OK, MessageBoxImage.Warning); return; }   // unknown is not 512: the offsets below would be off by the real size
		if (sector > 512) { MessageBox.Show(string.Format(L("MvMbrSector"), sector), L("MvTitle"), MessageBoxButton.OK, MessageBoxImage.Warning); return; }

		List<MbrEntry> entries, containers;
		try { entries = ReadMbrEntries(disk.Number); containers = ReadMbrContainers(disk.Number); } catch (Exception ex) { ShowError(L("ErrMoveMbrRead"), ex); return; }
		if (entries.Count == 0) { MessageBox.Show(L("MvNoParts"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Information); return; }

		int? pick = ShowChooserDialog(L("MvTitle"), L("MvPickPart"),
			entries.Select((e, i) => $"#{i + 1}: {e.Fs} {FormatBytes(e.Sectors * 512L)} @ {FormatBytes(e.StartLBA * 512L)}").ToArray(), 0);
		if (pick == null) return;
		var p = entries[pick.Value];

		int? dir = ShowActionMenu(L("MvTitle"), L("MvDirPrompt"), new[] { L("MvLeft"), L("MvRight") },
			new[] { 0xE76B, 0xE76C }, null, 0);
		if (dir == null) return;
		string? amt = ShowInputDialog(L("MvTitle"), L("MvAmountPrompt"), "1024");
		if (amt == null) return;
		if (!long.TryParse(amt.Trim(), out long mb) || mb <= 0 || mb > MaxPartitionMegabytes) { MessageBox.Show(L("PtBadAmount"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }

		long shift = mb * 2048; // MB -> 512-byte sectors
		long total = disk.Size / 512;
		long newStart = dir.Value == 0 ? p.StartLBA - shift : p.StartLBA + shift;
		// An MBR entry stores the start LBA in 32 bits and UpdateMbrEntryStart casts to uint, so a start (or end) beyond
		// 2^32-1 sectors — reachable on a >2 TB disk that is still MBR-partitioned — would silently TRUNCATE and leave the
		// entry pointing somewhere else entirely, losing the partition. Refuse anything the table cannot represent.
		if (newStart < 2048 || newStart + p.Sectors > total || newStart + p.Sectors > 0xFFFFFFFFL)
		{ MessageBox.Show(L("MvOutOfRange"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		foreach (var o in entries.Concat(containers))   // the extended container's logical volumes are in the way too
		{
			if (o.Index == p.Index) continue;
			if (newStart < o.StartLBA + o.Sectors && newStart + p.Sectors > o.StartLBA)
			{ MessageBox.Show(L("MvOverlap"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		}

		if (MessageBox.Show(string.Format(L("MvConfirm"), pick.Value + 1, p.Fs + " " + FormatBytes(p.Sectors * 512L), FormatBytes(p.StartLBA * 512L), FormatBytes(newStart * 512L)),
				L("MvTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
		// When the destination overlaps the partition's CURRENT location (any shift smaller than the partition), the copy
		// rewrites the partition's own sectors as it goes. If it is then interrupted (I/O error, power loss, kill), the
		// original data is already partly overwritten AND the table still points at it — there is nothing to roll back to.
		// A non-overlapping move can be abandoned safely, so make this specific risk explicit before committing.
		bool overlappingMove = newStart < p.StartLBA + p.Sectors && newStart + p.Sectors > p.StartLBA;
		if (overlappingMove && MessageBox.Show(L("MvOverlapWarn"), L("MvTitle"),
				MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
		if (!await VerifyTargetDiskUnchangedAsync(disk)) return; // disks can renumber between refresh and click — confirm identity before moving raw sectors
		if (!MbrLayoutUnchanged(disk.Number, entries, containers)) { MessageBox.Show(L("MvLayoutChanged"), L("MvTitle"), MessageBoxButton.OK, MessageBoxImage.Warning); return; }
		// Keep a copy of the original 512-byte partition table before anything destructive: if the move is interrupted the
		// table can at least be restored to describe the original layout while recovery tools work on the data.
		string? mbrBackup = SaveMbrBackup(disk.Number);
		if (mbrBackup != null) Log("Saved the original MBR partition table to: " + mbrBackup);
		else Log("WARNING: could not save an MBR partition-table backup before the move.");

		bool moved = false;
		try
		{
			// Reset stopRequested like every other progress-driving flow: the flag is global and sticky, so a Stop
			// pressed on ANY earlier operation would still be set here — and SetBusy(false) zeroes the bar when it is,
			// leaving a SUCCESSFUL move announcing itself over an empty 0% bar.
			stopRequested = false;
			_progressFullRange = true;
			SetBusy(busy: true, L("MvWorking"));
			ProgressBar.Value = 0.0;
			progressTotalGiB = 0.0; progressDoneGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
			operationStopwatch.Restart(); operationTimer.Start();
			await RunDiskpartAsync(DiskpartScript.OfflineDisk(disk.Number));
			int idx = p.Index; long src = p.StartLBA, secs = p.Sectors, dst = newStart, dn = disk.Number;
			var journal = new MoveJournal { Kind = "mbr", DiskNumber = (int)dn, DiskKey = DiskIdentityKey(disk), DiskName = disk.FriendlyName, Src = src, Sectors = secs, Dst = dst, EntryIndex = idx };
			journal.Save();   // from here an interruption can be finished, not just lamented
			moved = await Task.Run(() => RunJournaledMove(journal, pr => Dispatcher.Invoke(() => ProgressBar.Value = pr))); // the table is rewritten ONLY after a full, flushed copy
			await RunDiskpartAsync(DiskpartScript.OnlineDisk(disk.Number));
			// A partition move is deliberately NOT interruptible: abandoning it part-way leaves half-overwritten
			// sectors with the table still pointing at them and nothing to roll back to. So a Stop pressed mid-move is
			// ignored by design — but the flag stays set, and SetBusy(false) zeroes the bar when it is, which left a
			// fully-completed move announcing "moved successfully" over an empty 0% bar. Say so, then clear it.
			// Remembered before the reset, because the ending has to mention it: a button the person pressed
			// that did nothing visible needs an explanation, or the natural reading is that the operation is
			// still running - and that is how a drive gets pulled out mid-move.
			bool stopIgnored = stopRequested;
			if (stopIgnored) { Log("Stop was ignored: a partition move cannot be interrupted safely — it ran to completion."); stopRequested = false; }
			ProgressBar.Value = 100.0;
			SetBusy(busy: false);
			await RefreshDisksAsync();
			Log($"Moved MBR partition #{pick.Value + 1} on Disk {disk.Number}: LBA {src} -> {dst}.");
			MessageBox.Show((moved ? string.Format(L("MvDone"), pick.Value + 1) : L("MvFailed"))
				+ (stopIgnored ? "\n\n" + L("MvStopIgnored") : ""),
				L("MvTitle"), MessageBoxButton.OK, moved ? MessageBoxImage.Information : MessageBoxImage.Warning);
		}
		catch (Exception ex)
		{
			SetBusy(busy: false);
			// Stop the clocks and clear the row here, before the disk is put back online and before the dialog: both
			// await or block while the pump keeps running, and the bar would spend that time frozen mid-move with an
			// invented countdown under it. The SetBusy above is pre-existing and already suppresses the report offer.
			operationTimer.Stop(); operationStopwatch.Stop();
			ResetProgressWidgets();
			StatusText.Text = L("SxReady");
			// With a record kept, the disk's table may still point at data the copy has half overwritten: it stays OFFLINE until the move is finished
			// (the message below says so), so Windows cannot mount or write to it in that state.
			if (MoveJournal.Load() == null) { try { await RunDiskpartAsync(DiskpartScript.OnlineDisk(disk.Number)); } catch { } }
			ShowError(L("ErrMoveMbr"), ex);
			if (MoveJournal.Load() != null) MessageBox.Show(L("MvResumeKept"), L("MvTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
		}
		finally { operationTimer.Stop(); operationStopwatch.Stop(); _progressFullRange = false; SetBusy(busy: false); }
	}

	// ---- GPT partition move: relocate data + rebuild both GPT copies (CRC32). A read-time self-check that
	// recomputes the EXISTING GPT's checksums and aborts on any mismatch guarantees the rewrite math is correct
	// for this disk before a single byte is written. ----
	private static uint Crc32(byte[] data, int offset, int length)
	{
		uint crc = 0xFFFFFFFFu;
		for (int i = 0; i < length; i++)
		{
			crc ^= data[offset + i];
			for (int j = 0; j < 8; j++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
		}
		return crc ^ 0xFFFFFFFFu;
	}

	private static void WriteUInt32(byte[] b, int off, uint v) { b[off] = (byte)v; b[off + 1] = (byte)(v >> 8); b[off + 2] = (byte)(v >> 16); b[off + 3] = (byte)(v >> 24); }

	private static void WriteInt64(byte[] b, int off, long v) { for (int i = 0; i < 8; i++) b[off + i] = (byte)(v >> (8 * i)); }

	private static bool VerifyGptHeader(byte[] hdr, byte[] entries, int headerSize)
	{
		if (headerSize < 92 || headerSize > hdr.Length) return false;
		if (Crc32(entries, 0, entries.Length) != BitConverter.ToUInt32(hdr, 88)) return false;
		byte[] tmp = new byte[headerSize]; Array.Copy(hdr, tmp, headerSize);
		tmp[16] = tmp[17] = tmp[18] = tmp[19] = 0;
		return Crc32(tmp, 0, headerSize) == BitConverter.ToUInt32(hdr, 16);
	}

	// Recomputes the partition-array CRC and a header's own CRC, in place.
	private static void FixGptHeaderCrc(byte[] hdr, byte[] entries, int headerSize)
	{
		WriteUInt32(hdr, 88, Crc32(entries, 0, entries.Length));
		WriteUInt32(hdr, 16, 0);
		WriteUInt32(hdr, 16, Crc32(hdr, 0, headerSize));
	}

	// Live check: is this physical disk GPT? (protective-MBR 0xEE entry, or "EFI PART" at LBA 1). Read-only.
	private bool IsGptDisk(int diskNumber)
	{
		try
		{
			using var h = CreateFile($"\\\\.\\PhysicalDrive{diskNumber}", GenericRead, 0x3u, IntPtr.Zero, 3u, 0u, IntPtr.Zero);
			if (h.IsInvalid) return false;
			using var fs = new FileStream(h, FileAccess.Read);
			byte[] s0 = new byte[512]; ReadFull(fs, s0, 512);
			for (int i = 0; i < 4; i++) if (s0[446 + i * 16 + 4] == 0xEE) return true;
			foreach (int off in new[] { 512, 4096 })
			{
				byte[] hd = new byte[8]; fs.Seek(off, SeekOrigin.Begin); ReadFull(fs, hd, 8);
				if (Encoding.ASCII.GetString(hd, 0, 8) == "EFI PART") return true;
			}
			return false;
		}
		catch { return false; }
	}

	private GptInfo ReadGpt(int diskNumber)
	{
		var g = new GptInfo();
		using var h = CreateFile($"\\\\.\\PhysicalDrive{diskNumber}", GenericRead, 0x3u, IntPtr.Zero, 3u, 0u, IntPtr.Zero);
		if (h.IsInvalid) throw new UserFacingIoException(L("ErrOpenDiskRead"));
		using var fs = new FileStream(h, FileAccess.Read);
		// ONE aligned read covering both candidate layouts, then probe in memory. Reading 512 bytes from offset 512
		// is not sector-aligned on a 4Kn disk, and this handle does unbuffered I/O — so the 512 attempt did not just
		// fail to match, it THREW, and the 4096 branch below it was never reached on exactly the disks it exists for.
		// 8192 from offset 0 is a whole number of sectors at both 512 and 4096, so it is valid on either.
		byte[] head = new byte[8192];
		fs.Seek(0, SeekOrigin.Begin); ReadFull(fs, head, head.Length);
		int ss = 0;
		foreach (int cand in new[] { 512, 4096 })
		{
			if (Encoding.ASCII.GetString(head, cand, 8) != "EFI PART") continue;
			byte[] hdr = new byte[cand];
			Array.Copy(head, cand, hdr, 0, cand);
			ss = cand; g.PrimaryHeader = hdr; break;
		}
		if (ss == 0) throw new UserFacingIoException(L("ErrNoGptHeader"));
		g.SectorSize = ss;
		var ph = g.PrimaryHeader;
		g.HeaderSize = (int)BitConverter.ToUInt32(ph, 12);
		g.BackupHeaderLBA = BitConverter.ToInt64(ph, 32);
		g.FirstUsableLBA = BitConverter.ToInt64(ph, 40);
		g.LastUsableLBA = BitConverter.ToInt64(ph, 48);
		g.PrimaryEntriesLBA = BitConverter.ToInt64(ph, 72);
		g.NumEntries = (int)BitConverter.ToUInt32(ph, 80);
		g.EntrySize = (int)BitConverter.ToUInt32(ph, 84);
		if (g.NumEntries <= 0 || g.NumEntries > 4096 || g.EntrySize < 128 || g.EntrySize > 4096) throw new IOException("Unexpected GPT entry table.");
		int arrBytes = g.NumEntries * g.EntrySize;
		g.Entries = new byte[arrBytes];
		fs.Seek(checked(g.PrimaryEntriesLBA * ss), SeekOrigin.Begin); ReadFull(fs, g.Entries, arrBytes);
		// Construct the backup header from the primary instead of READING the last sector: a buffered read that
		// lands on end-of-device makes some USB bridges return ERROR_INVALID_FUNCTION. Exact-size writes are fine.
		long entriesSectors = (arrBytes + ss - 1) / ss;
		g.BackupEntriesLBA = g.BackupHeaderLBA - entriesSectors;
		g.BackupHeader = (byte[])ph.Clone();
		WriteInt64(g.BackupHeader, 24, g.BackupHeaderLBA); // MyLBA = backup (last sector)
		WriteInt64(g.BackupHeader, 32, 1);                 // AlternateLBA = primary
		WriteInt64(g.BackupHeader, 72, g.BackupEntriesLBA);
		g.Verified = VerifyGptHeader(ph, g.Entries, g.HeaderSize);
		string? geometry = GptGeometryProblem(g);
		if (geometry != null) { Log("GPT geometry refused: " + geometry); throw new UserFacingIoException(L("ErrGptGeometry")); }
		return g;
	}

	// true = the sectors at `lba` hold exactly `expected`; false = they hold something else; null = they could not be read.
	private static bool? GptCopyMatches(SafeFileHandle h, long lba, byte[] expected, int len, int sectorSize)
	{
		int readLen = (len + sectorSize - 1) / sectorSize * sectorSize;
		var buf = new byte[readLen];
		var pin = GCHandle.Alloc(buf, GCHandleType.Pinned);
		try
		{
			if (!SetFilePointerEx(h, checked(lba * sectorSize), out _, 0)) return null;
			if (!ReadFile(h, pin.AddrOfPinnedObject(), (uint)readLen, out uint got, IntPtr.Zero) || got != readLen) return null;
			return buf.AsSpan(0, len).SequenceEqual(expected.AsSpan(0, len));
		}
		catch { return null; }
		finally { pin.Free(); }
	}

	private void WriteGpt(int diskNumber, GptInfo g)
	{
		using var h = CreateFile($"\\\\.\\PhysicalDrive{diskNumber}", 0xC0000000u, 0x3u, IntPtr.Zero, 3u, 0u, IntPtr.Zero);
		if (h.IsInvalid) throw new IOException("open r/w failed (err " + Marshal.GetLastWin32Error() + ")");
		using var fs = new FileStream(h, FileAccess.ReadWrite);
		int ss = g.SectorSize;
		void W(long lba, byte[] data, int len, string what)
		{
			try { fs.Seek(checked(lba * ss), SeekOrigin.Begin); fs.Write(data, 0, len); }
			catch (Exception ex) { throw new IOException($"GPT write [{what} @LBA {lba}, {len} B]: {ex.Message}", ex); }
		}
		void Flush() => FlushToDevice(fs, h);   // the system's own message, in the user's language, says why
		W(g.PrimaryEntriesLBA, g.Entries, g.Entries.Length, "primary-entries");
		W(1, g.PrimaryHeader, ss, "primary-header");
		Flush();   // one good copy is durable before the other is touched
		W(g.BackupEntriesLBA, g.Entries, g.Entries.Length, "backup-entries");
		W(g.BackupHeaderLBA, g.BackupHeader, ss, "backup-header");
		Flush();
		// Read the backup copy BACK, straight through the handle (the FileStream's own buffer would answer from memory): it is the one copy nothing
		// else ever reads, and a bridge that quietly dropped it would leave a disk whose two tables disagree. A read the bridge refuses is only logged.
		bool? hdrOk = GptCopyMatches(h, g.BackupHeaderLBA, g.BackupHeader, ss, ss);
		bool? entOk = GptCopyMatches(h, g.BackupEntriesLBA, g.Entries, g.Entries.Length, ss);
		if (hdrOk == false || entOk == false) throw new UserFacingIoException(L("MvGptBackupDiffers"));
		if (hdrOk == null || entOk == null) Log("Note: the backup GPT could not be read back to confirm it (this drive's bridge refuses reads at its end).");
	}

	// Saves the disk's CURRENT (pre-move) GPT structures as separate named-by-LBA files, so a technician can
	// manually restore them with a hex/disk editor if an interrupted move leaves the disk unreadable. Mirrors
	// SaveMbrBackup's "best-effort disaster-recovery aid" role for the MBR move path.
	private string? SaveGptBackup(int diskNumber, GptInfo g)
	{
		try
		{
			string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
				$"DriveForge-GPT-backup-Disk{diskNumber}-{DateTime.Now:yyyyMMdd-HHmmss}");
			Directory.CreateDirectory(dir);
			File.WriteAllBytes(Path.Combine(dir, "primary-header-LBA1.bin"), g.PrimaryHeader);
			File.WriteAllBytes(Path.Combine(dir, $"primary-entries-LBA{g.PrimaryEntriesLBA}.bin"), g.Entries);
			// ReadGpt never actually READS the on-disk backup header/entries (avoids ERROR_INVALID_FUNCTION some USB
			// bridges throw on a buffered read at end-of-device) — g.BackupHeader is a clone of the primary with only
			// MyLBA/AlternateLBA/PartitionEntryLBA patched, so its CRC fields are still the PRIMARY's (stale/wrong for
			// this header). Fix the CRC on a COPY before saving — g.BackupHeader/g.Entries themselves must stay
			// untouched here, since the actual move later calls FixGptHeaderCrc on THEM with the POST-move entries.
			byte[] backupHeaderCopy = (byte[])g.BackupHeader.Clone();
			FixGptHeaderCrc(backupHeaderCopy, g.Entries, (int)BitConverter.ToUInt32(backupHeaderCopy, 12));
			File.WriteAllBytes(Path.Combine(dir, $"backup-header-LBA{g.BackupHeaderLBA}.bin"), backupHeaderCopy);
			File.WriteAllBytes(Path.Combine(dir, $"backup-entries-LBA{g.BackupEntriesLBA}.bin"), g.Entries);
			File.WriteAllText(Path.Combine(dir, "README.txt"),
				"DriveForge GPT backup (pre-move)\r\n" +
				$"Disk {diskNumber}, sector size {g.SectorSize} bytes.\r\n\r\n" +
				"primary-header-LBA1.bin and primary-entries-*.bin: the EXACT bytes read from the disk before the move\r\n" +
				"started.\r\n\r\n" +
				"backup-header-*.bin and backup-entries-*.bin: this tool does not read the disk's actual backup GPT copy\r\n" +
				"(some USB bridges error on that read) — these are instead a RECONSTRUCTED, CRC-valid mirror of the\r\n" +
				"primary table, matching what a normal GPT write on this disk already assumes. If the disk's real backup\r\n" +
				"copy had already diverged from the primary before the move, that difference is NOT preserved here.\r\n\r\n" +
				"If the move was interrupted and the disk is now unreadable, a technician can write each file back to\r\n" +
				"its named LBA with a disk/hex editor (or dd) to restore a self-consistent GPT table. Data sectors are\r\n" +
				"NOT included here — only the partition table.\r\n");
			return dir;
		}
		catch { return null; }
	}

	// Points one table entry at the partition's new place, rewrites both copies of the table and the start position
	// recorded inside the volume. Call only after the data has been copied.
	private void WriteMovedGptEntry(int diskNumber, GptInfo g, int entryIndex, long newFirst, long count)
	{
		int entryBase = entryIndex * g.EntrySize;
		WriteInt64(g.Entries, entryBase + 32, newFirst);
		WriteInt64(g.Entries, entryBase + 40, newFirst + count - 1);
		FixGptHeaderCrc(g.PrimaryHeader, g.Entries, g.HeaderSize);
		FixGptHeaderCrc(g.BackupHeader, g.Entries, (int)BitConverter.ToUInt32(g.BackupHeader, 12));
		WriteGpt(diskNumber, g);
		UpdateHiddenSectors(diskNumber, newFirst, count, g.SectorSize);
	}

	// The table the person chose a move from was read before two dialogs and a confirmation. The disk is the same
	// disk by then (VerifyTargetDiskUnchangedAsync), but another tool - or Windows - may have rewritten its table, and
	// the move's start, end and overlap checks were made against the old one. It is read again right before the first
	// write and compared; any difference ends the flow with nothing moved.
	private bool MbrLayoutUnchanged(int diskNumber, List<MbrEntry> entries, List<MbrEntry> containers)
	{
		try
		{
			static bool Same(List<MbrEntry> a, List<MbrEntry> b) =>
				a.Count == b.Count && a.Zip(b).All(t => t.First.Index == t.Second.Index && t.First.Type == t.Second.Type
					&& t.First.StartLBA == t.Second.StartLBA && t.First.Sectors == t.Second.Sectors);
			return Same(entries, ReadMbrEntries(diskNumber)) && Same(containers, ReadMbrContainers(diskNumber));
		}
		catch { return false; }
	}

	private bool GptLayoutUnchanged(int diskNumber, GptInfo before)
	{
		try
		{
			GptInfo now = ReadGpt(diskNumber);
			return now.Verified && now.FirstUsableLBA == before.FirstUsableLBA && now.LastUsableLBA == before.LastUsableLBA
				&& now.NumEntries == before.NumEntries && now.EntrySize == before.EntrySize
				&& now.Entries.AsSpan().SequenceEqual(before.Entries);
		}
		catch { return false; }
	}

	private async Task MoveGptFlow(DiskItem disk)
	{
		GptInfo g;
		try { g = ReadGpt(disk.Number); } catch (Exception ex) { ShowError(L("ErrMoveGptRead"), ex); return; }
		if (!g.Verified) { MessageBox.Show(L("MvGptVerifyFail"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Warning); return; }

		var used = new List<(int idx, long first, long last, string name)>();
		for (int i = 0; i < g.NumEntries; i++)
		{
			int b = i * g.EntrySize;
			bool empty = true;
			for (int k = 0; k < 16; k++) if (g.Entries[b + k] != 0) { empty = false; break; }
			if (empty) continue;
			long first = BitConverter.ToInt64(g.Entries, b + 32);
			long last = BitConverter.ToInt64(g.Entries, b + 40);
			string name = Encoding.Unicode.GetString(g.Entries, b + 56, 72).TrimEnd('\0');
			used.Add((i, first, last, string.IsNullOrWhiteSpace(name) ? "partition" : name));
		}
		if (used.Count == 0) { MessageBox.Show(L("MvNoParts"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Information); return; }

		int? pick = ShowChooserDialog(L("MvTitle"), L("MvPickPart"),
			used.Select((e, i) => $"#{i + 1}: {e.name} {FormatBytes((e.last - e.first + 1) * g.SectorSize)} @ {FormatBytes(e.first * g.SectorSize)}").ToArray(), 0);
		if (pick == null) return;
		var p = used[pick.Value];

		int? dir = ShowActionMenu(L("MvTitle"), L("MvDirPrompt"), new[] { L("MvLeft"), L("MvRight") },
			new[] { 0xE76B, 0xE76C }, null, 0);
		if (dir == null) return;
		string? amt = ShowInputDialog(L("MvTitle"), L("MvAmountPrompt"), "1024");
		if (amt == null) return;
		if (!long.TryParse(amt.Trim(), out long mb) || mb <= 0 || mb > MaxPartitionMegabytes) { MessageBox.Show(L("PtBadAmount"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }

		long perMb = 1048576L / g.SectorSize;
		long shift = mb * perMb;
		long count = p.last - p.first + 1;
		long newFirst = dir.Value == 0 ? p.first - shift : p.first + shift;
		long newLast = newFirst + count - 1;
		if (newFirst < g.FirstUsableLBA || newLast > g.LastUsableLBA) { MessageBox.Show(L("MvOutOfRange"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		foreach (var o in used)
		{
			if (o.idx == p.idx) continue;
			if (newFirst <= o.last && newLast >= o.first) { MessageBox.Show(L("MvOverlap"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		}

		if (MessageBox.Show(string.Format(L("MvConfirm"), pick.Value + 1, p.name + " " + FormatBytes(count * g.SectorSize), FormatBytes(p.first * g.SectorSize), FormatBytes(newFirst * g.SectorSize)),
				L("MvTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
		// Same risk as the MBR move path: when the destination overlaps the partition's CURRENT sectors, the raw copy
		// rewrites its own source as it goes, and an interruption leaves the data partly overwritten with the table
		// still pointing at it — nothing to roll back to. Warn explicitly before committing, exactly like MBR does.
		bool overlappingMove = newFirst <= p.last && newLast >= p.first;
		if (overlappingMove && MessageBox.Show(L("MvOverlapWarn"), L("MvTitle"),
				MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
		if (!await VerifyTargetDiskUnchangedAsync(disk)) return; // disks can renumber between refresh and click — confirm identity before moving raw sectors
		if (!GptLayoutUnchanged(disk.Number, g)) { MessageBox.Show(L("MvLayoutChanged"), L("MvTitle"), MessageBoxButton.OK, MessageBoxImage.Warning); return; }
		// Keep a copy of the original GPT table before anything destructive, same as the MBR move path.
		string? gptBackup = SaveGptBackup(disk.Number, g);
		if (gptBackup != null) Log("Saved the original GPT partition table to: " + gptBackup);
		else Log("WARNING: could not save a GPT partition-table backup before the move.");

		bool moved = false;
		try
		{
			// Reset stopRequested like every other progress-driving flow: the flag is global and sticky, so a Stop
			// pressed on ANY earlier operation would still be set here — and SetBusy(false) zeroes the bar when it is,
			// leaving a SUCCESSFUL move announcing itself over an empty 0% bar.
			stopRequested = false;
			_progressFullRange = true;
			SetBusy(busy: true, L("MvWorking"));
			ProgressBar.Value = 0.0;
			progressTotalGiB = 0.0; progressDoneGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
			operationStopwatch.Restart(); operationTimer.Start();
			await RunDiskpartAsync(DiskpartScript.OfflineDisk(disk.Number));
			int conv = g.SectorSize / 512;
			long src512 = p.first * conv, cnt512 = count * conv, dst512 = newFirst * conv;
			int dn = disk.Number;
			_lastMovePhase = "copy";
			var journal = new MoveJournal { Kind = "gpt", DiskNumber = dn, DiskKey = DiskIdentityKey(disk), DiskName = disk.FriendlyName, Src = src512, Sectors = cnt512, Dst = dst512, EntryIndex = p.idx, NewFirst = newFirst, Count = count };
			journal.Save();
			moved = await Task.Run(() => RunJournaledMove(journal, pr => Dispatcher.Invoke(() => ProgressBar.Value = pr)));
			await RunDiskpartAsync(DiskpartScript.OnlineDisk(disk.Number));
			// See the MBR move: the copy is deliberately uninterruptible, so a mid-move Stop is ignored by design and
			// must not leave a completed move showing a zeroed bar.
			// Remembered before the reset, because the ending has to mention it: a button the person pressed
			// that did nothing visible needs an explanation, or the natural reading is that the operation is
			// still running - and that is how a drive gets pulled out mid-move.
			bool stopIgnored = stopRequested;
			if (stopIgnored) { Log("Stop was ignored: a partition move cannot be interrupted safely — it ran to completion."); stopRequested = false; }
			ProgressBar.Value = 100.0; SetBusy(busy: false);
			await RefreshDisksAsync();
			Log($"Moved GPT partition #{pick.Value + 1} on Disk {disk.Number}: LBA {p.first} -> {newFirst}.");
			MessageBox.Show((moved ? string.Format(L("MvDone"), pick.Value + 1) : L("MvFailed"))
				+ (stopIgnored ? "\n\n" + L("MvStopIgnored") : ""),
				L("MvTitle"), MessageBoxButton.OK, moved ? MessageBoxImage.Information : MessageBoxImage.Warning);
		}
		catch (Exception ex)
		{
			SetBusy(busy: false);
			// GPT twin of the MBR move: same ending, same reason.
			operationTimer.Stop(); operationStopwatch.Stop();
			ResetProgressWidgets();
			StatusText.Text = L("SxReady");
			if (MoveJournal.Load() == null) { try { await RunDiskpartAsync(DiskpartScript.OnlineDisk(disk.Number)); } catch { } }
			ShowError(L("ErrMovePhase") + _lastMovePhase + "]", ex);
			if (MoveJournal.Load() != null) MessageBox.Show(L("MvResumeKept"), L("MvTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
		}
		finally { operationTimer.Stop(); operationStopwatch.Stop(); _progressFullRange = false; SetBusy(busy: false); }
	}

	private string _lastMovePhase = "";

	// Create a new partition in the disk's UNALLOCATED space (existing partitions are untouched).
	private async Task CreatePartitionFlow(DiskItem disk)
	{
		if (!GuardSystemDisk(disk)) return;
		string? amt = ShowInputDialog(L("PtCreate"), L("PtCreatePrompt"), "");
		if (amt == null) return;
		amt = amt.Trim();
		string sizeClause;
		long requestedMb = 0;
		if (amt.Length == 0) sizeClause = "";
		else if (long.TryParse(amt, out long mb) && mb > 0 && mb <= MaxPartitionMegabytes) { sizeClause = $" size={mb}"; requestedMb = mb; }
		else { MessageBox.Show(L("PtBadAmount"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		int? fsSel = ShowActionMenu(L("PtCreate"), L("PtFsPrompt"), new[] { "NTFS", "exFAT", "FAT32" },
			new[] { 0xEDA2, 0xEDA2, 0xEDA2 }, null, 0);
		if (fsSel == null) return;
		string fs = fsSel.Value == 0 ? "ntfs" : fsSel.Value == 1 ? "exfat" : "fat32";
		// FAT32 above 32 GB is a limit of Windows' own format UI, not of diskpart and not of FAT32.
		// Measured: diskpart formatted a 476.9 GB partition as FAT32, exit 0, and Windows mounted it and
		// reported FAT32. The comment that used to sit here said the opposite - that the format fails while
		// diskpart still exits 0 - and all three of these guards were built on it. It is wrong on this build.
		//
		// The ADVICE was right and is kept: FAT32 cannot hold a file over 4 GB, and exFAT is the better
		// choice at this size. So the refusal became a warning the user may overrule, and if the format does
		// fail on some other build, the file-system read-back at the end of this flow now says so.
		//
		// With no explicit size the partition fills the largest unallocated EXTENT, so ask Windows how
		// big that really is - the whole-disk size would warn about a size the partition will not have,
		// and a legitimate 8 GB FAT32 hole on a 500 GB drive deserves no warning at all. If the query
		// fails there is nothing to warn about, so it goes ahead.
		if (fs == "fat32")
		{
			long fat32Mb = requestedMb;
			if (fat32Mb == 0)
			{
				long freeBytes = await LargestFreeExtentBytesAsync(disk.Number);
				fat32Mb = freeBytes > 0 ? freeBytes / (1024 * 1024) : 0;
			}
			if (fat32Mb > 32L * 1024
				&& MessageBox.Show(string.Format(L("MbFat32TooBig"), FormatBytes(fat32Mb * 1024 * 1024)), L("PtCreate"),
					MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel)
					!= MessageBoxResult.OK)
				return;
		}
		if (MessageBox.Show(string.Format(L("PtCreateConfirm"), disk.Number), L("PtCreate"), MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
		if (!await VerifyTargetDiskUnchangedAsync(disk)) return; // disks can renumber between the scan and the click — re-confirm identity before create+format
		try
		{
			SetBusy(busy: true, string.Format(L("PtWorking"), L("PtCreate")));
			int partsBefore = await PartitionCountAsync(disk.Number);
			string outp = await RunDiskpartAsync(DiskpartScript.CreateAndFormatPrimary(disk.Number, sizeClause, fs, "DriveForge"));
			SetToolOutput("diskpart create partition\r\n\r\n" + outp);
			Log($"Create partition on Disk {disk.Number} ({fs}): diskpart finished.");
			await RefreshDisksAsync();
			// The exit code is the only signal this gets, and reading the disk back is the cheap second one.
			//
			// Measured on real hardware, diskpart 10.0.26100.1150: every refusal that could be produced came
			// back NON-zero and therefore threw - no usable space 0x8004240F, uninitialised disk 0x80042417,
			// a fifth primary partition on an MBR table 0x80070057. So this is defence in depth and not the
			// repair of a false success anybody has reproduced; saying otherwise would be inventing evidence.
			//
			// What makes it worth the one query: the exit code is the ONLY thing standing between a refusal
			// and a Done message, the text that would say more is localized in sixteen languages, and the
			// reading is locale-independent and costs one PowerShell call on an operation already waited for.
			int partsAfter = await PartitionCountAsync(disk.Number);
			// A table change can lag the diskpart exit by a moment, and a false failure is a wrong claim too.
			if (partsBefore >= 0 && partsAfter >= 0 && !(partsAfter > partsBefore))
			{
				await Task.Delay(1500);
				partsAfter = await PartitionCountAsync(disk.Number);
			}
			bool measured = partsBefore >= 0 && partsAfter >= 0;
			bool ok = measured && partsAfter > partsBefore;   // not measured is not "created"
			Log($"Disk {disk.Number}: {partsBefore} -> {partsAfter} partitions (measured={measured}, ok={ok}).");
			MessageBox.Show((!measured ? L("PtUnconfirmed") : ok ? string.Format(L("PtCreateDone"), disk.Number) : L("PtCreateFailed")) + "\r\n\r\n" + (outp.Length > 600 ? outp.Substring(outp.Length - 600) : outp),
				L("PtCreate"), MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
		}
		catch (Exception ex) { ShowError(L("ErrCreate"), ex); }
		finally { SetBusy(busy: false); }
	}

	// Delete a volume, turning its space back into unallocated (frees room for create / grow).
	private async Task DeletePartitionFlow(DiskItem disk)
	{
		if (!GuardSystemDisk(disk)) return;
		var letters = disk.DriveLetters?.ToList() ?? new List<char>();
		if (letters.Count == 0) { MessageBox.Show(L("PtNoVolumes"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Information); return; }
		char letter;
		if (letters.Count == 1) letter = letters[0];
		else { int? pick = ShowChooserDialog(L("PtDelete"), L("PtPickVolume"), letters.Select(l => l + ":").ToArray(), 0); if (pick == null) return; letter = letters[pick.Value]; }
		// What the person is confirming, pinned down BEFORE the question: this disk, this start, this length. A drive
		// letter only says "whatever holds E: when the command runs" - two letters exchanged in between would still
		// be on this very disk, pass a disk-level check, and delete the neighbour.
		PartitionIdentity? chosen = await PartitionIdentityAsync(letter);
		if (chosen == null || chosen.Value.Disk != disk.Number)
		{
			MessageBox.Show(string.Format(L("PtDeleteMoved"), letter), L("PtDelete"), MessageBoxButton.OK, MessageBoxImage.Exclamation);
			return;
		}
		if (MessageBox.Show(string.Format(L("PtDeleteConfirm"), letter), L("PtDelete"), MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
		if (!await VerifyTargetDiskUnchangedAsync(disk)) return; // confirm this is still the same physical disk before deleting a volume on it
		if (await PartitionIdentityAsync(letter) != chosen)
		{
			MessageBox.Show(string.Format(L("PtIdentityChanged"), letter), L("PtDelete"), MessageBoxButton.OK, MessageBoxImage.Exclamation);
			return;
		}
		PartitionIdentity target = chosen.Value;
		try
		{
			SetBusy(busy: true, string.Format(L("PtWorking"), L("PtDelete")));
			int partsBefore = await PartitionCountAsync(disk.Number);
			// Windows' own API first, diskpart only as a fallback - the same order, and the same measured
			// reason, as the resize tool one screen over. On a virtual disk `delete volume override` refuses
			// with 0x80070002 and the volume stays put, while Remove-Partition removes it and leaves the
			// neighbour untouched. A refusal is also not a crash: a non-zero diskpart exit THROWS, which turned
			// an ordinary refusal into "Delete failed:" with a bug-report invitation. It is caught here and
			// left to the partition count below - the only arbiter either engine gets.
			string outp;
			string why = await RemoveVolumeApiAsync(target);
			bool apiOk = why.Length == 0;
			outp = "Remove-Partition (disk " + target.Disk + ", offset " + target.Offset + ")" + (apiOk ? "  ->  OK" : "  ->  " + why);
			if (!apiOk)
			{
				// diskpart can only name the volume by letter, so the letter is checked once more against the identity
				// the person confirmed: if it has moved since, the fallback does not run.
				if (await PartitionIdentityAsync(letter) != chosen)
					outp += "\r\n\r\n" + string.Format(L("PtIdentityChanged"), letter);
				else
				{
					try { outp += "\r\n\r\n" + await RunDiskpartAsync(DiskpartScript.DeleteVolumeOverride(letter)); }
					catch (Exception dex) { outp += "\r\n\r\ndiskpart: " + dex.Message; }
				}
			}
			SetToolOutput("delete volume\r\n\r\n" + outp);
			Log($"Delete volume {letter}: on Disk {disk.Number}: diskpart finished.");
			await RefreshDisksAsync();
			// The exit code is the only signal this gets, and reading the disk back is the cheap second one.
			//
			// Measured on real hardware, diskpart 10.0.26100.1150: every refusal that could be produced came
			// back NON-zero and therefore threw - no usable space 0x8004240F, uninitialised disk 0x80042417,
			// a fifth primary partition on an MBR table 0x80070057. So this is defence in depth and not the
			// repair of a false success anybody has reproduced; saying otherwise would be inventing evidence.
			//
			// What makes it worth the one query: the exit code is the ONLY thing standing between a refusal
			// and a Done message, the text that would say more is localized in sixteen languages, and the
			// reading is locale-independent and costs one PowerShell call on an operation already waited for.
			int partsAfter = await PartitionCountAsync(disk.Number);
			// A table change can lag the diskpart exit by a moment, and a false failure is a wrong claim too.
			if (partsBefore >= 0 && partsAfter >= 0 && !(partsAfter < partsBefore))
			{
				await Task.Delay(1500);
				partsAfter = await PartitionCountAsync(disk.Number);
			}
			bool measured = partsBefore >= 0 && partsAfter >= 0;
			// The partition that was meant to go is asked about directly: the count of partitions on the disk can fall for
			// another reason, or fail to be read, and neither is proof that THIS one is gone. Only when it cannot be asked
			// does the count stand in - and when neither can be read the result is unconfirmed, not a success.
			int still = await PartitionsAtAsync(target);
			bool ok = still >= 0 ? still == 0 : (measured && partsAfter < partsBefore);
			bool unconfirmed = still < 0 && !measured;
			Log($"Disk {disk.Number}: {partsBefore} -> {partsAfter} partitions; the partition at offset {target.Offset} is {(still < 0 ? "unreadable" : still == 0 ? "gone" : "still there")} (ok={ok}).");
			// ...and a failed deletion gets a message about deletion. This branch pointed at PtResizeFailed,
			// which it could never reach to be noticed.
			MessageBox.Show((unconfirmed ? L("PtUnconfirmed") : ok ? string.Format(L("PtDeleteDone"), letter) : string.Format(L("PtDeleteFailed"), letter)) + "\r\n\r\n" + (outp.Length > 600 ? outp.Substring(outp.Length - 600) : outp),
				L("PtDelete"), MessageBoxButton.OK, ok && !unconfirmed ? MessageBoxImage.Information : MessageBoxImage.Warning);
		}
		catch (Exception ex) { ShowError(L("ErrDelete"), ex); }
		finally { SetBusy(busy: false); }
	}

	private async Task InitializeDiskFlow(DiskItem disk)
	{
		if (!GuardSystemDisk(disk)) return;
		int? st = ShowActionMenu(L("PtInit"), string.Format(L("PtInitPrompt"), disk.Number), new[] { L("PtGpt"), L("PtMbr") },
			new[] { 0xEDA2, 0xEDA2 }, null, 0);
		if (st == null) return;
		string style = st.Value == 0 ? "gpt" : "mbr";
		if (!await ConfirmDestructive(disk, L("PtInit"))) return;
		try
		{
			SetBusy(busy: true, string.Format(L("PtWorking"), L("PtInit")));
			// Three steps, not one script. `clean` leaves the disk RAW, and `convert` wants an EMPTY MBR disk, so on
			// some builds it refuses and diskpart abandons everything after it - the disk is wiped and nothing is
			// created, which is the failure a user reported. The style is obtained with the call meant for an
			// uninitialised disk, and then CHECKED. Note this is the tool people are sent to in order to RECOVER a
			// disk left in that state, so it is the last place that may carry the fault.
			string outp = await CleanDiskAsync(disk.Number);
			await RequireSameDiskAsync(disk);
			if (!await EnsureDiskPartitionStyleAsync(disk.Number, style))
				throw new InvalidOperationException(string.Format(L("ErrInitStyle"), disk.Number, style.ToUpperInvariant()));
			await RequireSameDiskAsync(disk);
			outp += await CreateAndFormatAsync(disk.Number, "ntfs", "DriveForge");
			SetToolOutput("diskpart initialize\r\n\r\n" + outp);
			await RefreshDisksAsync();
			// Same as Format: the style is checked above, and "and formatted (NTFS)" was not. This is the tool
			// people are sent to in order to RECOVER a disk that was left partitioned-but-empty, so it is the
			// last place that may announce a format it did not get.
			string fsSeen = await FileSystemsOnDiskAsync(disk.Number);
			bool unknown = fsSeen.Length == 0;
			bool ok = !unknown && fsSeen.Contains("NTFS", StringComparison.OrdinalIgnoreCase);
			Log($"Disk {disk.Number}: initialized as {style}, Windows reports {(fsSeen.Length > 0 ? fsSeen : "nothing")} (ok={ok}).");
			MessageBox.Show(unknown ? L("PtUnconfirmed") : ok ? string.Format(L("PtInitDone"), disk.Number)
					: string.Format(L("MbFormatNoFs"), disk.Number, "NTFS"),
				"DriveForge", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
		}
		catch (Exception ex) { ShowError(L("ErrInit"), ex); }
		finally { SetBusy(busy: false); }
	}

	private async Task ConvertPartStyleFlow(DiskItem disk)
	{
		if (!GuardSystemDisk(disk)) return;
		bool toGpt = !(disk.PartitionStyle?.Equals("GPT", StringComparison.OrdinalIgnoreCase) == true);
		string target = toGpt ? "gpt" : "mbr";
		// Route through the shared helper, like every other disk-erasing flow. The old dialog named the target only
		// by NUMBER — and a disk number is the one property that changes when a drive is plugged, unplugged or
		// re-enumerated, which is exactly what makes "Disk 2" ambiguous at the moment it matters. PtConfirmBody adds
		// the friendly name, the size and what the disk currently contains, so the user can see it is the right one.
		// The action keeps this flow's own detail (which way the conversion goes).
		string convertAction = $"{L("PtConvert")} ({disk.PartitionStyle} → {target.ToUpperInvariant()})";
		if (!await ConfirmDestructive(disk, convertAction)) return;
		try
		{
			SetBusy(busy: true, string.Format(L("PtWorking"), L("PtConvert")));
			// `clean` removes the partition table, so there is nothing left for `convert` to convert and it refuses
			// on some builds. The new style is written with the call meant for an uninitialised disk, and verified.
			string outp = await CleanDiskAsync(disk.Number);
			await RequireSameDiskAsync(disk);
			if (!await EnsureDiskPartitionStyleAsync(disk.Number, target))
				throw new InvalidOperationException(string.Format(L("ErrInitStyle"), disk.Number, target.ToUpperInvariant()));
			SetToolOutput("diskpart convert\r\n\r\n" + outp);
			Log($"Converted Disk {disk.Number} to {target}.");
			await RefreshDisksAsync();
			MessageBox.Show(string.Format(L("PtConvertDone"), disk.Number, target.ToUpperInvariant()), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Information);
		}
		catch (Exception ex) { ShowError(L("ErrConvert"), ex); }
		finally { SetBusy(busy: false); }
	}

	private async Task CheckFsFlow(DiskItem disk)
	{
		var letters = disk.DriveLetters?.ToList() ?? new List<char>();
		if (letters.Count == 0) { MessageBox.Show(L("PtNoVolumes"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Information); return; }
		char letter;
		if (letters.Count == 1) letter = letters[0];
		else { int? pick = ShowChooserDialog(L("PtCheck"), L("PtPickVolume"), letters.Select(l => l + ":").ToArray(), 0); if (pick == null) return; letter = letters[pick.Value]; }
		try
		{
			SetBusy(busy: true, string.Format(L("PtChecking"), letter));
			// /scan is NTFS only; without a switch chkdsk reads FAT32/exFAT and changes nothing.
			string check = string.Equals(RecoverableFsName(letter), "NTFS", StringComparison.OrdinalIgnoreCase) ? $"{letter}: /scan" : $"{letter}:";
			var r = await RunProcessInternalAsync("cmd.exe", "/c chkdsk " + check); // online, read-only-safe, no reboot
			string outp = r.Output ?? "";
			SetToolOutput("chkdsk " + check + "\r\n\r\n" + outp);
			string tail = outp.Length > 700 ? outp.Substring(outp.Length - 700) : outp;
			// chkdsk /scan exits non-zero when it finds problems (0 = clean). Showing the same "done" + Information icon
			// regardless made a volume WITH filesystem errors look identical to a clean one.
			bool clean = r.ExitCode == 0;
			MessageBox.Show(string.Format(L(clean ? "PtCheckDone" : "PtCheckErrors"), letter) + "\r\n\r\n" + tail,
				"DriveForge", MessageBoxButton.OK, clean ? MessageBoxImage.Information : MessageBoxImage.Warning);
		}
		catch (Exception ex) { ShowError(L("ErrCheck"), ex); }
		finally { SetBusy(busy: false); }
	}

	private async Task SetActiveFlow(DiskItem disk)
	{
		if (!GuardSystemDisk(disk)) return;
		if (disk.PartitionStyle?.Equals("GPT", StringComparison.OrdinalIgnoreCase) == true) { MessageBox.Show(L("PtActiveGpt"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Information); return; }
		if (MessageBox.Show(string.Format(L("PtActiveConfirm"), disk.Number), "DriveForge", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
		if (!await VerifyTargetDiskUnchangedAsync(disk)) return; // disks can renumber between the scan and the click — re-confirm identity before flipping the active/boot partition
		try
		{
			SetBusy(busy: true, string.Format(L("PtWorking"), L("PtActive")));
			string outp = await RunDiskpartAsync(DiskpartScript.SetFirstPartitionActive(disk.Number));
			SetToolOutput("diskpart active\r\n\r\n" + outp);
			// `select partition 1` on a disk that has none, and `active` itself, both fail while diskpart still
			// exits 0 - so the flag is read back. This flow had no check of any kind: it announced the new state
			// unconditionally. 0 is Windows saying the flag is NOT set; -1 is Windows declining to say, which is
			// not evidence of failure.
			int active = await PartitionIsActiveAsync(disk.Number);
			bool ok = active > 0;   // -1 is Windows declining to say: that is not "set"
			Log($"Disk {disk.Number}: partition 1 IsActive = {active} (ok={ok}).");
			MessageBox.Show((active < 0 ? L("PtUnconfirmed") : ok ? string.Format(L("PtActiveDone"), disk.Number)
					: string.Format(L("PtActiveNotSet"), disk.Number))
				+ "\r\n\r\n" + (outp.Length > 600 ? outp.Substring(outp.Length - 600) : outp),
				"DriveForge", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
		}
		catch (Exception ex) { ShowError(L("ErrSetActive"), ex); }
		finally { SetBusy(busy: false); }
	}

	private async Task FindLostPartitionsFlow(DiskItem disk)
	{
		try
		{
			stopRequested = false; _progressFullRange = true;
			SetBusy(busy: true, string.Format(L("PtScanningLost"), disk.Number));
			ProgressBar.Value = 0.0;
			progressTotalGiB = 0.0; progressDoneGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
			operationStopwatch.Restart(); operationTimer.Start();
			var found = await Task.Run(() => ScanPhysicalForPartitions(disk.Number, disk.Size, p => Dispatcher.Invoke(() => ProgressBar.Value = p)));
			ProgressBar.Value = 100.0;
			// Mark which found VBRs correspond to a partition that IS in the live partition table (a normal, known
			// partition) vs one that is NOT (genuinely possibly-lost). The old code left this detection DEAD (an unused
			// HashSet) and labelled every found partition by offset==0 alone, so healthy mounted partitions were all
			// shown as "possibly lost". Match by start offset (within 1 MiB, the scan's step).
			// The disk that was scanned must still be the one the table is read from: a stick swapped in the meantime keeps its number.
			if (!await VerifyTargetDiskUnchangedAsync(disk)) { SetBusy(busy: false); return; }
			var liveOffsets = await LivePartitionOffsetsAsync(disk.Number);
			foreach (var p in found) p.Mounted = liveOffsets.Any(o => Math.Abs(o - p.Offset) < 1048576);
			SetBusy(busy: false);
			// The scan loop exits early on BOTH a Stop and its 128-find cap, and returns the partial list either
			// way. Saying "no partition signatures were found on Disk N" about a disk that was scanned to 3% is
			// the most load-bearing negative answer this tool gives - and it is the one a user presses Stop on,
			// because the scan takes minutes. stopRequested is cleared here: it is this flow's to consume.
			bool lostScanPartial = stopRequested || found.Count >= 128;
			// A stretch of the disk that could not be READ is not a stretch with no partition in it. Each such
			// 1 MiB step used to be swallowed, so a failing disk answered "no partition signatures were found".
			int unreadable = _lostScanUnreadable;
			stopRequested = false;
			string lostNote = (lostScanPartial ? L("PtLostStopped") : "")
				+ (unreadable > 0 ? string.Format(L("PtLostUnreadable"), unreadable) : "");
			lostScanPartial |= unreadable > 0;
			if (found.Count == 0) { MessageBox.Show(string.Format(L("PtLostNone"), disk.Number) + lostNote, "DriveForge", MessageBoxButton.OK, lostScanPartial ? MessageBoxImage.Warning : MessageBoxImage.Information); return; }
			var sb = new StringBuilder();
			foreach (var p in found)
				sb.Append($"• {p.Fs} @ {FormatBytes(p.Offset)} — {FormatBytes(p.Bytes)}{(string.IsNullOrEmpty(p.Label) ? "" : " — \"" + p.Label + "\"")} — {(p.Mounted ? L("PtLostKnown") : L("PtLostUnmounted"))}\r\n");
			SetToolOutput("Find lost partitions — Disk " + disk.Number + "\r\n\r\n" + sb);
			MessageBox.Show(string.Format(L("PtLostFound"), found.Count, disk.Number) + "\r\n\r\n" + sb + "\r\n" + L("PtLostHint") + lostNote, "DriveForge", MessageBoxButton.OK, lostScanPartial ? MessageBoxImage.Warning : MessageBoxImage.Information);
		}
		// Clear the row before the dialog, like the other failure paths: the scan bar otherwise stays where the
		// scan died, captioned with the disk it was scanning.
		catch (Exception ex)
		{
			SetBusy(busy: false);
			operationTimer.Stop(); operationStopwatch.Stop();
			ResetProgressWidgets();
			StatusText.Text = L("SxReady");
			ShowError(L("ErrFindLost"), ex);
		}
		finally { operationTimer.Stop(); operationStopwatch.Stop(); _progressFullRange = false; SetBusy(busy: false); }
	}

	// 1 MiB steps of the last lost-partition scan that returned fewer than 512 bytes (read error or short read).
	private int _lostScanUnreadable;

	private List<FoundPart> ScanPhysicalForPartitions(int diskNumber, long diskSize, Action<int> progress)
	{
		var list = new List<FoundPart>();
		using var h = CreateFile($"\\\\.\\PhysicalDrive{diskNumber}", GenericRead, 0x3u, IntPtr.Zero, 3u, 0u, IntPtr.Zero);
		if (h.IsInvalid) throw new UserFacingIoException(L("ErrOpenDiskRead"));
		using var fs = new FileStream(h, FileAccess.Read);
		long step = 1L << 20; // partitions align to 1 MiB on modern disks
		long total = diskSize > 0 ? diskSize : 256L << 30;
		// 4096, not 512: this handle reads whole physical sectors, and on a 4Kn drive a 512-byte read is refused,
		// which was swallowed below and ended as "no partitions found" on a disk that was never actually read.
		byte[] sec = new byte[4096];
		var seen = new HashSet<long>();
		int unreadable = 0;
		for (long pos = 0; pos + 512 <= total && !stopRequested && list.Count < 128; pos += step)
		{
			int got;
			try { fs.Seek(pos, SeekOrigin.Begin); got = 0; while (got < sec.Length) { int r = fs.Read(sec, got, sec.Length - got); if (r <= 0) break; got += r; } }
			catch { got = 0; }
			if (got < 512) unreadable++;
			if (got >= 512)
			{
				var fp = IdentifyVbr(sec, pos);
				if (fp != null && fp.Bytes > 0 && fp.Bytes <= total - pos && seen.Add(pos)) list.Add(fp);
			}
			if ((pos & ((1L << 30) - 1)) == 0) progress(total > 0 ? (int)Math.Min(99, pos * 100 / total) : 0);
		}
		_lostScanUnreadable = unreadable;
		return list;
	}

	// Identifies a volume boot record (NTFS / exFAT / FAT32 / FAT16) and its size from a 512-byte sector.
	private static FoundPart? IdentifyVbr(byte[] b, long offset)
	{
		if (b.Length < 512 || b[510] != 0x55 || b[511] != 0xAA) return null;
		int bps = BitConverter.ToUInt16(b, 0x0B);
		if (bps != 512 && bps != 1024 && bps != 2048 && bps != 4096) bps = 512;
		if (b[3] == 'N' && b[4] == 'T' && b[5] == 'F' && b[6] == 'S')
		{
			long sectors = BitConverter.ToInt64(b, 0x28);
			return new FoundPart { Offset = offset, Bytes = sectors > 0 && sectors <= long.MaxValue / bps ? sectors * bps : 0, Fs = "NTFS" };
		}
		if (b[3] == 'E' && b[4] == 'X' && b[5] == 'F' && b[6] == 'A' && b[7] == 'T')
		{
			long vol = BitConverter.ToInt64(b, 0x48);
			int shift = b[0x6C]; int xbps = shift >= 9 && shift <= 12 ? (1 << shift) : 512;
			return new FoundPart { Offset = offset, Bytes = vol > 0 && vol <= long.MaxValue / xbps ? vol * xbps : 0, Fs = "exFAT" };
		}
		if (b[0x52] == 'F' && b[0x53] == 'A' && b[0x54] == 'T' && b[0x55] == '3' && b[0x56] == '2')
		{
			long sec = BitConverter.ToUInt32(b, 0x20); if (sec == 0) sec = BitConverter.ToUInt16(b, 0x13);
			return new FoundPart { Offset = offset, Bytes = sec * (long)bps, Fs = "FAT32", Label = AsciiLabel(b, 0x47) };
		}
		if (b[0x36] == 'F' && b[0x37] == 'A' && b[0x38] == 'T')
		{
			long sec = BitConverter.ToUInt16(b, 0x13); if (sec == 0) sec = BitConverter.ToUInt32(b, 0x20);
			return new FoundPart { Offset = offset, Bytes = sec * (long)bps, Fs = "FAT16", Label = AsciiLabel(b, 0x2B) };
		}
		return null;
	}

	private static string AsciiLabel(byte[] b, int at)
	{
		if (at + 11 > b.Length) return "";
		string s = Encoding.ASCII.GetString(b, at, 11).Trim();
		return s == "NO NAME" ? "" : s;
	}

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool DeviceIoControl(SafeFileHandle h, uint ctl, ref STORAGE_PROPERTY_QUERY inB, uint inS,
		ref DEVICE_TRIM_DESCRIPTOR outB, uint outS, out uint ret, IntPtr ovl);

	/// <summary>
	/// Whether the DEVICE itself reports that it accepts TRIM, or null when it will not say.
	///
	/// Measured on a USB-bridged SSD: a ReTrim really did discard 236 of its 238 GB, while the bus-type rule
	/// in the erase called the discard unconfirmed. Guessing from the model name and the bus can be wrong in
	/// both directions; this asks the storage stack instead. It answers with a flag rather than a sentence,
	/// so unlike reading Optimize-Volume's output it does not depend on the system language.
	/// </summary>
	private static bool? DeviceReportsTrimSupport(int diskNumber)
	{
		const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x2D1400;
		const uint StorageDeviceTrimProperty = 8;
		const uint PropertyStandardQuery = 0;
		try
		{
			using SafeFileHandle h = CreateFile($"\\\\.\\PhysicalDrive{diskNumber}", GenericRead, 0x3u, IntPtr.Zero, 3u, 0u, IntPtr.Zero);
			if (h.IsInvalid) return null;
			var q = new STORAGE_PROPERTY_QUERY { PropertyId = StorageDeviceTrimProperty, QueryType = PropertyStandardQuery };
			var d = new DEVICE_TRIM_DESCRIPTOR();
			if (!DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, ref q, (uint)Marshal.SizeOf<STORAGE_PROPERTY_QUERY>(),
				ref d, (uint)Marshal.SizeOf<DEVICE_TRIM_DESCRIPTOR>(), out _, IntPtr.Zero))
				return null;
			return d.TrimEnabled != 0;
		}
		catch { return null; }
	}

	// Number of partitions currently on a disk, or -1 when Windows will not say. The flows that empty a
	// disk use it to CHECK that the clean really emptied it, instead of trusting diskpart's exit code.
	/// <summary>
	/// 1 when partition 1 of this disk carries the MBR active flag, 0 when it does not, -1 when Windows
	/// will not say. Measured against real hardware before being relied on: the value arrives as the
	/// text "True" or "False".
	/// </summary>
	private async Task<int> PartitionIsActiveAsync(int diskNumber)
	{
		try
		{
			string s = (await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command "
				+ QuoteArgument($"(Get-Partition -DiskNumber {diskNumber} -PartitionNumber 1"
					+ " -ErrorAction SilentlyContinue).IsActive"))).Trim();
			return s.Equals("True", StringComparison.OrdinalIgnoreCase) ? 1
				: s.Equals("False", StringComparison.OrdinalIgnoreCase) ? 0 : -1;
		}
		catch { return -1; }
	}

	/// <summary>
	/// The file systems Windows reports for the volumes on this disk, comma-separated, or "" when there
	/// are none to report (or Windows declines to say).
	///
	/// A partition whose format failed still HAS a volume - with no file system on it - so an empty
	/// FileSystem is reported here as RAW rather than dropped. That distinction is the whole point: it is
	/// what separates "formatted" from "partitioned and left unusable", which is the state diskpart
	/// leaves behind when `format` fails and still exits 0.
	/// </summary>
	private async Task<string> FileSystemsOnDiskAsync(int diskNumber)
	{
		try
		{
			return (await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command "
				+ QuoteArgument($"@(Get-Partition -DiskNumber {diskNumber} -ErrorAction SilentlyContinue"
					+ " | Get-Volume -ErrorAction SilentlyContinue"
					+ " | ForEach-Object { if ($_.FileSystem) { $_.FileSystem } else { 'RAW' } })"
					+ " -join ','"))).Trim();
		}
		catch { return ""; }
	}

	private async Task<int> PartitionCountAsync(int diskNumber)
	{
		try
		{
			string s = await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command "
				+ QuoteArgument($"@(Get-Partition -DiskNumber {diskNumber} -ErrorAction SilentlyContinue).Count"));
			return int.TryParse(s.Trim(), out int v) ? v : -1;
		}
		catch { return -1; }
	}

}
