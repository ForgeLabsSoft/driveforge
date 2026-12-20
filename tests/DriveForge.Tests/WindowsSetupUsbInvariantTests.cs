using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace DriveForge.Tests;

/// <summary>
/// Windows Setup USB is, for now, a task that only CHECKS. These pin the two promises that make that safe: adding it moved no
/// existing task, and nothing reachable from it writes to a drive. They fail when the source changes, which is the point:
/// whoever makes the task write has to change them on purpose.
/// </summary>
public sealed class WindowsSetupUsbInvariantTests
{
	private static string Read(string name) => File.ReadAllText(Path.Combine(Mw.RepoRoot, "DriveForge", name));
	private static string Main => Read("MainWindow.cs");

	[Theory]
	[InlineData("ModeInstallFromImage", 0)]
	[InlineData("ModeRestoreSavedClone", 1)]
	[InlineData("ModeCloneCurrentWindows", 2)]
	[InlineData("ModeCloneInternal", 3)]
	[InlineData("ModeBackupImage", 4)]
	[InlineData("ModeWriteIsoImage", 5)]
	[InlineData("ModeWindowsSetupUsb", 6)]
	public void No_existing_task_changed_its_index_and_Setup_is_appended_last(string name, int value) =>
		Assert.Matches(new Regex(@"private const int " + name + @" = " + value + ";"), Main);

	[Fact]
	public void The_mode_list_has_one_item_per_constant_in_that_order()
	{
		string[] items = Regex.Matches(Main, @"ModeBox\.Items\.Add\(""([^""]+)""\);").Select(m => m.Groups[1].Value).ToArray();
		Assert.Equal(7, items.Length);
		Assert.StartsWith("Create Windows USB", items[0]);
		Assert.StartsWith("Create bootable USB from an ISO image", items[5]);
		Assert.StartsWith("Windows Setup USB", items[6]);
	}

	[Fact]
	public void The_sidebar_buttons_open_the_task_their_tag_names()
	{
		string xaml = File.ReadAllText(Path.Combine(Mw.RepoRoot, "MainWindow.xaml"));
		foreach ((string button, int tag) in new[] { ("NavCreate", 0), ("NavRestore", 1), ("NavClonePortable", 2), ("NavCloneInternal", 3), ("NavBackup", 4), ("NavLinux", 5), ("NavWindowsSetup", 6) })
			Assert.Matches(new Regex(@"<Button Name=""" + button + @""" Tag=""" + tag + @""""), xaml);
		Assert.True(xaml.IndexOf("Name=\"NavWindowsSetup\"", StringComparison.Ordinal) < xaml.IndexOf("Name=\"NavCreate\"", StringComparison.Ordinal),
			"Windows Setup USB sits above Create Windows USB in the sidebar");
	}

	[Fact]
	public void Start_returns_for_the_Setup_task_before_any_write_path_is_reached()
	{
		string src = Main;
		int start = src.IndexOf("private async void StartButton_Click", StringComparison.Ordinal);
		Assert.True(start > 0);
		int guard = src.IndexOf("if (ModeBox.SelectedIndex == ModeWindowsSetupUsb) return;", start, StringComparison.Ordinal);
		int firstDispatch = src.IndexOf("ModeBox.SelectedIndex == ModeBackupImage", start, StringComparison.Ordinal);
		Assert.True(guard > start && guard < firstDispatch, "the guard must come before the first task dispatch in StartButton_Click");
	}

	[Fact]
	public void Start_stays_disabled_for_the_Setup_task_whatever_else_is_ready()
	{
		string src = Main;
		int fn = src.IndexOf("private void UpdateStartReadiness()", StringComparison.Ordinal);
		int setup = src.IndexOf("ModeBox.SelectedIndex == ModeWindowsSetupUsb", fn, StringComparison.Ordinal);
		int admin = src.IndexOf("!IsAdministrator()", fn, StringComparison.Ordinal);
		Assert.True(setup > fn && setup < admin, "the Setup hint is decided before any other hint, so it always wins");
		Assert.Contains("hint = L(\"HintSetupSoon\")", src);
	}

	[Theory]
	[InlineData("diskpart")]
	[InlineData("bootsect")]
	[InlineData("Format-Volume")]
	[InlineData("Clear-Disk")]
	[InlineData("Initialize-Disk")]
	[InlineData("Set-Partition")]
	[InlineData("PhysicalDrive")]
	[InlineData("CleanDiskAsync")]
	[InlineData("File.Copy")]
	[InlineData("File.Write")]
	[InlineData("File.Create")]
	[InlineData("FileMode.Create")]
	[InlineData("Directory.Create")]
	[InlineData("split ")]
	public void The_Setup_check_has_no_way_to_write_to_a_drive(string banned) =>
		Assert.DoesNotContain(banned, Read("MainWindow.WindowsSetupUsb.cs"), StringComparison.OrdinalIgnoreCase);

	[Fact]
	public void The_check_reads_only_through_the_mount_the_unmount_and_wimlib_info()
	{
		string src = Read("MainWindow.WindowsSetupUsb.cs");
		Assert.Contains("MountIsoAsync(", src);
		Assert.Contains("TryUnmountIsoAsync(", src);
		Assert.Contains("\"info \"", src);
		// Whatever was mounted is unmounted again on every path, including a failed read.
		Assert.Matches(new Regex(@"finally\s*\{\s*if \(mounted\) await TryUnmountIsoAsync"), src);
	}

	[Fact]
	public void A_check_whose_inputs_changed_is_discarded_not_shown()
	{
		string src = Read("MainWindow.WindowsSetupUsb.cs");
		Assert.Equal(2, Regex.Matches(src, @"if \(token == _setupCheckToken\)").Count);   // the answer and the error
		string main = Main;
		foreach (string where in new[] { "Source selected:", "UpdateDiskSummary();" })
			Assert.Contains("ClearSetupResult();", main.Substring(main.IndexOf(where, StringComparison.Ordinal) - 200, 400));
		Assert.Contains("ShowSetupControls(setupMode);", main);
	}
}
