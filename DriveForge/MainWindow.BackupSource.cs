using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace DriveForge;

// "Back up to image" used to save only the running Windows. This is the choice of WHICH drive: the system
// drive (the default, and the only one a scheduled run ever uses) or any other fixed NTFS volume.
public partial class MainWindow
{
	/// <summary>"C:\" - the drive Windows runs from, taken from the real system folder.</summary>
	private static string SystemVolumeRoot() => Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";

	/// <summary>Bytes in use on a volume, 0 when it cannot be read.</summary>
	private static long UsedBytesOfVolume(string root)
	{
		try { var d = new DriveInfo(root); return Math.Max(0L, d.TotalSize - d.AvailableFreeSpace); }
		catch { return 0L; }
	}

	/// <summary>Only a fixed, ready NTFS volume can be snapshotted and read as a whole.</summary>
	private static bool CanBeBackedUp(DriveInfo d)
	{
		try { return d.DriveType == DriveType.Fixed && d.IsReady && string.Equals(d.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase); }
		catch { return false; }
	}

	private void FillBackupSources()
	{
		string keep = SelectedBackupSourceVolume();
		string? keepId = SelectedBackupSourceVolumeId();   // the volume the person had picked, not just its letter
		bool hadPick = BackupSourceBox.SelectedItem is ComboBoxItem;
		string system = SystemVolumeRoot();
		BackupSourceBox.Items.Clear();
		foreach (DriveInfo d in DriveInfo.GetDrives())
		{
			if (!CanBeBackedUp(d)) continue;
			string root = d.RootDirectory.FullName;
			bool isSystem = string.Equals(root, system, StringComparison.OrdinalIgnoreCase);
			string label = "";
			try { label = d.VolumeLabel; } catch { }
			long used;
			try { used = Math.Max(0L, d.TotalSize - d.AvailableFreeSpace); } catch { continue; }   // unplugged while the list is built
			string text = root.TrimEnd('\\') + (label.Length > 0 ? " " + label : "")
				+ " - " + FormatBytes(used)
				+ (isSystem ? " (" + L("BackupSourceThisWindows") + ")" : "");
			string? volumeId = VolumeIdOf(root);   // the volume behind the letter now: compared again right before the snapshot
			var item = new ComboBoxItem { Content = text, Tag = root, DataContext = volumeId };
			BackupSourceBox.Items.Add(item);
			// Keep a pick only when it is still the same, KNOWN volume: another drive that took the letter - or a pick whose volume
			// could never be read - is listed, but not chosen for them. With no pick, the letter is just the Windows drive.
			if (string.Equals(root, keep, StringComparison.OrdinalIgnoreCase)
				&& (!hadPick || (keepId != null && string.Equals(keepId, volumeId, StringComparison.OrdinalIgnoreCase)))) BackupSourceBox.SelectedItem = item;
		}
		if (BackupSourceBox.SelectedItem == null)
			foreach (ComboBoxItem it in BackupSourceBox.Items)
				if (string.Equals((string?)it.Tag, system, StringComparison.OrdinalIgnoreCase)) { BackupSourceBox.SelectedItem = it; break; }
		// A pick that was refused above stays refused: choosing the first drive in its place would be the same mistake. Nothing picked = this Windows.
		if (BackupSourceBox.SelectedItem == null && !hadPick && BackupSourceBox.Items.Count > 0) BackupSourceBox.SelectedIndex = 0;
	}

	/// <summary>
	/// Is the drive behind this letter still the volume that was picked? A drive picked on screen needs BOTH the remembered and the
	/// current volume to be known and equal - an unreadable id is not a pass. Otherwise a pin, when there is one, must still match.
	/// (A scheduled run saves this Windows, whose own letter cannot move while it runs.) Tells the person when it does not.
	/// </summary>
	private bool SourceVolumeMatchesPin(string sourceVolume, string? pin, string? now, bool mustBePinned)
	{
		bool same = pin != null && now != null && string.Equals(pin, now, StringComparison.OrdinalIgnoreCase);
		if (mustBePinned ? same : (pin == null || same)) return true;
		Tell(string.Format(L("PtIdentityChanged"), char.ToUpperInvariant(sourceVolume[0])), MessageBoxImage.Warning);
		return false;
	}

	/// <summary>The volume (not the letter) the picked entry stood for when the list was built; null when it could not be read.</summary>
	private string? SelectedBackupSourceVolumeId() => (BackupSourceBox?.SelectedItem as ComboBoxItem)?.DataContext as string;

	/// <summary>The drive picked on screen as "X:\"; this Windows when nothing is picked.</summary>
	private string SelectedBackupSourceVolume() =>
		(BackupSourceBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? SystemVolumeRoot();
}
