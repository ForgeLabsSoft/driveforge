using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using Forms = System.Windows.Forms;

namespace DriveForge;

/// <summary>Backing up this PC on a schedule, keeping only the newest few.</summary>
public partial class MainWindow
{
	private const string AutoBackupTask = "DriveForge Auto Backup";

	/// <summary>DriveForge's own images are left out, or a backup kept on C: would swallow the earlier ones.</summary>
	private static readonly string OwnBackupExclusions = Environment.NewLine + string.Join(Environment.NewLine,
		"DriveForge-backup-*.wim", "DriveForge-auto-*.wim", "*.wim.dfnew") + Environment.NewLine;

	// Only names this feature writes are ever deleted. A backup made by hand, or renamed, is not one of them.
	private static readonly Regex AutoBackupName = new(@"^DriveForge-auto-\d{8}-\d{6}\.wim(\.dfnew)?$", RegexOptions.IgnoreCase);

	private static string NewAutoBackupName(DateTime when) =>
		"DriveForge-auto-" + when.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".wim";

	/// <summary>Everything past the newest <paramref name="keep"/>, and the half-written files of runs cut off.</summary>
	private static List<string> OldAutoBackups(string folder, int keep)
	{
		List<string> mine = Directory.GetFiles(folder).Where(f => AutoBackupName.IsMatch(Path.GetFileName(f))).ToList();
		return mine.Where(f => f.EndsWith(".wim", StringComparison.OrdinalIgnoreCase))
			.OrderByDescending(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase).Skip(Math.Max(1, keep))
			.Concat(mine.Where(f => f.EndsWith(".dfnew", StringComparison.OrdinalIgnoreCase))).ToList();
	}

	/// <summary>A run that happens at 02:00 is missed by a PC that was off: run it at the next chance instead.</summary>
	private static string WithCatchUp(string taskXml)
	{
		System.Xml.Linq.XElement task = System.Xml.Linq.XElement.Parse(taskXml);
		System.Xml.Linq.XNamespace ns = task.Name.Namespace;
		task.Element(ns + "Actions")!.AddBeforeSelf(new System.Xml.Linq.XElement(ns + "Settings",
			new System.Xml.Linq.XElement(ns + "StartWhenAvailable", true)));
		return task.ToString();
	}

	/// <summary>A dialog for a person, a line in the log for a run nobody is watching.</summary>
	private void Tell(string text, MessageBoxImage icon)
	{
		if (headlessRun) Log(text);
		else MessageBox.Show(text, "DriveForge", MessageBoxButton.OK, icon);
	}

	/// <summary>Where the backup goes, after the checks that can refuse it. Null means do nothing.</summary>
	private (string? Path, bool Incremental) ChooseBackupTarget(long usedBytes)
	{
		bool incremental = false;
		var save = new Microsoft.Win32.SaveFileDialog
		{
			Title = L("DlgSaveBackup"),
			Filter = L("FltWim") + " (*.wim)|*.wim",
			FileName = "DriveForge-backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".wim"
		};
		if (save.ShowDialog() != true) return default;
		string outPath = save.FileName;

		// Incremental backup: if the chosen .wim already exists, offer to APPEND a new snapshot. wimlib stores
		// only the file data that changed since the existing image(s) — much faster and smaller than a full one.
		if (File.Exists(outPath) && new FileInfo(outPath).Length > 0)
		{
			MessageBoxResult choice = MessageBox.Show(
				L("MbBackupOverwritePrompt"),
				"DriveForge", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
			if (choice == MessageBoxResult.Cancel) return default;
			incremental = choice == MessageBoxResult.Yes;
		}
		if (BlockedByFat32(outPath, incremental ? new FileInfo(outPath).Length + (long)(usedBytes * 0.15) : (long)(usedBytes * 0.6))) return default;
		// Refuse if the destination drive can't hold the image. A fresh full image is ~60% of used bytes
		// (LZX-compressed). An incremental "append" only stores what changed, so require a small headroom
		// (~15%) instead of room for a whole second full image.
		// A full overwrite captures to a temp file (.dfnew) and swaps it in only AFTER it verifies, so the old
		// backup stays on disk for the whole capture — its space is NOT reclaimable up-front. Require the full need of
		// real free space (both files coexist during capture). Incremental appends in place, so no coexistence there.
		long need = (long)(usedBytes * (incremental ? 0.15 : 0.6));
		long? free = FreeSpaceOn(outPath);
		if (free < need)
		{
			MessageBox.Show(string.Format(L("MbBackupNoSpace"), FormatBytes(need), FormatBytes(free.Value)), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation);
			return default;
		}
		return (outPath, incremental);
	}

	/// <summary>Null when Windows cannot say, a network path for one.</summary>
	private static long? FreeSpaceOn(string path)
	{
		try { return new DriveInfo(Path.GetPathRoot(path) ?? "C:\\").AvailableFreeSpace; }
		catch { return null; }
	}

	private async void ScheduleBackupButton_Click(object sender, RoutedEventArgs e)
	{
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		int? when = ShowChooserDialog(L("SbkTitle"), L("SbkWhen"), new[] { L("SbkDaily"), L("SbkWeekly"), L("SbkOff") }, 1);
		if (when == null) return;
		string xmlPath = Path.Combine(ElevatedTemp.Path, $"driveforge-task-{Guid.NewGuid():N}.xml");
		try
		{
			if (when == 2)
			{
				await RunProcessAsync("schtasks.exe", "/Delete /TN " + QuoteArgument(AutoBackupTask) + " /F", allowFailure: true);
				MessageBox.Show(L("SbkRemoved"), L("SbkTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
				return;
			}
			using var folder = new Forms.FolderBrowserDialog { Description = L("SbkFolder"), UseDescriptionForTitle = true };
			if (folder.ShowDialog() != Forms.DialogResult.OK) return;
			int[] choices = { 2, 3, 5, 10 };
			int? keep = ShowChooserDialog(L("SbkTitle"), L("SbkKeep"), choices.Select(n => n.ToString()).ToArray(), 1);
			if (keep == null) return;
			string exe = Environment.ProcessPath ?? "";
			if (!File.Exists(exe)) { MessageBox.Show(L("Mb002"), L("SbkTitle"), MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
			// A trailing backslash (a drive root) would escape the closing quote on the command line.
			string arguments = $"--auto-backup --folder=\"{folder.SelectedPath.TrimEnd('\\')}\\.\" --keep={choices[keep.Value]}";
			using var me = WindowsIdentity.GetCurrent();
			string xml = WithCatchUp(BuildCloneTaskXml(exe, arguments, when == 0, me.User?.Value ?? me.Name, DateTime.Today));
			await File.WriteAllTextAsync(xmlPath, xml, Encoding.Unicode);
			await RunProcessWithArgumentListAsync("schtasks.exe", new[] { "/Create", "/TN", AutoBackupTask, "/XML", xmlPath, "/F" });
			MessageBox.Show(string.Format(L("SbkCreated"), folder.SelectedPath, L(when == 0 ? "SbkDaily" : "SbkWeekly"), choices[keep.Value]),
				L("SbkTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
		}
		catch (Exception ex) { ShowError(L("ErrSchedTask"), ex); }
		finally { TryDeleteFile(xmlPath); }
	}

	private static bool TryGetAutoBackupRequest(string[] argv, out string folder, out int keep)
	{
		string Value(string key) => argv.FirstOrDefault(a => a.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase))?.Substring(key.Length + 1).Trim('"') ?? "";
		folder = Value("--folder");
		keep = int.TryParse(Value("--keep"), out int n) && n > 0 ? n : 3;
		return argv.Any(a => a.Equals("--auto-backup", StringComparison.OrdinalIgnoreCase));
	}

	/// <summary>The scheduled run: no dialogs, and the old backups go only once a new verified one is in place.</summary>
	private async Task RunHeadlessBackupAsync(string folder, int keep)
	{
		headlessRun = true;
		Hide();   // nobody is meant to watch a scheduled run, and nobody can close what they cannot see
		try
		{
			long need = (long)(GetCurrentWindowsUsedBytes() * 0.6);
			string path = Path.Combine(Path.GetFullPath(folder), NewAutoBackupName(DateTime.Now));
			if (!Directory.Exists(folder)) Log("Scheduled backup: the folder is not there (is the drive connected?): " + folder);
			else if (FreeSpaceOn(path) < need) Log("Scheduled backup: not enough free space, " + FormatBytes(need) + " are needed. Nothing was deleted.");
			else
			{
				await BackupThisPcToImageAsync(path);
				if (File.Exists(path))
				{
					foreach (string old in OldAutoBackups(Path.GetDirectoryName(path)!, keep))
					{
						Log("Scheduled backup: removing the old " + Path.GetFileName(old));
						TryDeleteFile(old);
					}
					return;
				}
			}
			SaveLogToDesktop();   // the only thing a failed unattended run can leave for someone to see
		}
		catch (Exception ex)
		{
			Log("Scheduled backup failed: " + ex.Message);
			SaveLogToDesktop();
		}
		finally { _headlessFinished = true; Application.Current.Shutdown(); }
	}
}
