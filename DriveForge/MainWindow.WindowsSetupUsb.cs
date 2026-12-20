using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;

namespace DriveForge;

// Windows Setup USB, phase 1: CHECK ONLY.
//
// This task reads an ISO and the size of a stick and says what building a Setup USB would take. It writes nothing:
// it does not partition, format, make bootable or copy anything. The ISO is mounted (read-only by nature) and unmounted again, the
// install image is read with wimlib's `info`, and WindowsSetupUsbPlanner turns both into a verdict. Start stays
// disabled for this task (see UpdateStartReadiness) and StartButton_Click returns before it reads anything.
public partial class MainWindow
{
	/// <summary>Bumped whenever the ISO, the stick or the task changes, so a check still running cannot show its answer for the old inputs.</summary>
	private int _setupCheckToken;

	/// <summary>Shows the check controls for the Setup USB task only, and drops any answer left from another task.</summary>
	private void ShowSetupControls(bool setupMode)
	{
		if (CheckSetupButton == null || SetupNotAvailable == null) return;
		CheckSetupButton.Visibility = setupMode ? Visibility.Visible : Visibility.Collapsed;
		SetupNotAvailable.Visibility = setupMode ? Visibility.Visible : Visibility.Collapsed;
		// "Selected disk will be formatted" is false for a task that only reads the stick.
		if (Step3Desc != null) Step3Desc.Visibility = setupMode ? Visibility.Collapsed : Visibility.Visible;
		ClearSetupResult();
	}

	/// <summary>Removes the last answer: it was for an ISO or stick that is no longer the one selected.</summary>
	private void ClearSetupResult()
	{
		_setupCheckToken++;
		if (SetupResultText == null) return;
		SetupResultText.Text = "";
		SetupResultText.Visibility = Visibility.Collapsed;
	}

	private void ShowSetupResult(string text)
	{
		SetupResultText.Text = text;
		SetupResultText.Visibility = Visibility.Visible;
	}

	private async void CheckSetupButton_Click(object sender, RoutedEventArgs e)
	{
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		string? iso = sourcePath;
		if (string.IsNullOrWhiteSpace(iso) || !File.Exists(iso)) { ShowSetupResult(L("SetupErrNeedIso")); return; }
		if (!iso.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)) { ShowSetupResult(L("SetupErrNotIso")); return; }
		if (!(DiskBox.SelectedItem is DiskItem disk)) { ShowSetupResult(L("SetupErrNeedDisk")); return; }
		int token = ++_setupCheckToken;
		bool mounted = false;
		try
		{
			SetBusy(busy: true, L("BzSetupCheck"));
			string root = await MountIsoAsync(iso);
			mounted = true;
			List<SetupEntry> files = await System.Threading.Tasks.Task.Run(() => ListSetupFiles(root));
			string info = await ReadSetupImageInfoAsync(root, files);
			SetupPlan plan = WindowsSetupUsbPlanner.BuildSetupPlan(files, info, disk.Size);
			if (token == _setupCheckToken) ShowSetupResult(BuildSetupReport(plan));
		}
		catch (Exception ex)
		{
			Log("Setup USB check failed: " + ex.Message);
			if (token == _setupCheckToken) ShowSetupResult(string.Format(L("SetupErrRead"), ex.Message));
		}
		finally
		{
			if (mounted) await TryUnmountIsoAsync(iso);
			SetBusy(busy: false);
		}
	}

	/// <summary>Every file of the mounted ISO with its exact length, as paths relative to the ISO's root.</summary>
	private static List<SetupEntry> ListSetupFiles(string root)
	{
		var list = new List<SetupEntry>();
		foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
			list.Add(new SetupEntry(Path.GetRelativePath(root, file), new FileInfo(file).Length));
		return list;
	}

	/// <summary>What wimlib's `info` prints for the install image, or "" when there is none to read (the planner then says why).</summary>
	private async System.Threading.Tasks.Task<string> ReadSetupImageInfoAsync(string root, IReadOnlyList<SetupEntry> files)
	{
		if (WindowsSetupUsbPlanner.ValidateManifest(files) != SetupReason.None || WindowsSetupUsbPlanner.IsNt5Setup(files)) return "";
		SetupEntry? image = WindowsSetupUsbPlanner.FindSetupImage(files).Image;
		if (image == null) return "";
		string wimlib = await EnsureWimlibAsync();
		return await RunProcessCaptureAsync(wimlib, "info " + QuoteArgument(Path.Combine(root, image.Path)));
	}

	/// <summary>The answer shown under the buttons: the verdict first, then what was found and what it would take.</summary>
	private string BuildSetupReport(SetupPlan plan)
	{
		var lines = new List<string> { L(WindowsSetupUsbPlanner.VerdictKey(plan)) };
		SetupSource source = plan.Source;
		if (source.Version != null)
		{
			string cpu = source.Cpu == SetupCpu.X64 ? "x64" : "x86";
			lines.Add(string.Format(L("SetupRepWindows"), source.Version.Major, source.Version.Minor, source.Version.Build, cpu, source.Editions.Count));
		}
		if (plan.Verdict == SetupVerdict.Refused) return string.Join("\n", lines);
		lines.Add(L(source.Firmware == SetupFirmware.BiosAndUefi ? "SetupRepUefi" : "SetupRepBios"));
		if (plan.Strategy == SetupStrategy.Split) lines.Add(string.Format(L("SetupRepSplit"), plan.Space.EstimatedParts));
		lines.Add(string.Format(L("SetupRepSpace"), FormatBytes(plan.Space.Required), FormatBytes(plan.UsableBytes)));
		lines.Add(plan.RecommendedGB is int gb ? string.Format(L("SetupRepRecommend"), gb) : L("SetupRepNoStick"));
		return string.Join("\n", lines);
	}
}
