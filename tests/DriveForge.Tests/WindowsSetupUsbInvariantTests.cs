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
		Assert.StartsWith("Portable Windows USB", items[0]);
		Assert.StartsWith("Write ISO to USB", items[5]);
		Assert.StartsWith("Windows Setup USB", items[6]);
	}

	[Fact]
	public void The_sidebar_buttons_open_the_task_their_tag_names()
	{
		string xaml = File.ReadAllText(Path.Combine(Mw.RepoRoot, "MainWindow.xaml"));
		foreach ((string button, int tag) in new[] { ("NavCreate", 0), ("NavRestore", 1), ("NavClonePortable", 2), ("NavCloneInternal", 3), ("NavBackup", 4), ("NavLinux", 5), ("NavWindowsSetup", 6) })
			Assert.Matches(new Regex(@"<Button Name=""" + button + @""" Tag=""" + tag + @""""), xaml);
		Assert.True(xaml.IndexOf("Name=\"NavWindowsSetup\"", StringComparison.Ordinal) < xaml.IndexOf("Name=\"NavCreate\"", StringComparison.Ordinal),
			"Windows Setup USB sits above Portable Windows USB in the sidebar");
	}

	[Fact]
	public void Start_reaches_the_Setup_flow_only_through_the_same_gates_as_every_other_write()
	{
		string src = Main;
		int start = src.IndexOf("private async void StartButton_Click", StringComparison.Ordinal);
		int noDisk = src.IndexOf("DiskBox.SelectedItem is DiskItem diskItem", start, StringComparison.Ordinal);
		int system = src.IndexOf("diskItem.IsSystem", start, StringComparison.Ordinal);
		int admin = src.IndexOf("!IsAdministrator()", start, StringComparison.Ordinal);
		int preflight = src.IndexOf("RunRequiredPreflightAsync(diskItem)", start, StringComparison.Ordinal);
		int dispatch = src.IndexOf("RunWindowsSetupUsbFlowAsync(diskItem)", start, StringComparison.Ordinal);
		Assert.True(start > 0 && noDisk > start && system > noDisk && admin > system && preflight > admin && dispatch > preflight,
			"a disk must be chosen, not be the system disk, the app must be elevated and the preflight must pass BEFORE the Setup flow is called");
	}

	[Fact]
	public void The_Setup_flow_refuses_a_non_USB_target_and_vets_it_before_it_mounts_or_writes_anything()
	{
		string src = Read("MainWindow.WindowsSetupUsb.Build.cs");
		int flow = src.IndexOf("private async Task RunWindowsSetupUsbFlowAsync", StringComparison.Ordinal);
		int usb = src.IndexOf("disk.IsLikelyUsbOrExternal", flow, StringComparison.Ordinal);
		int reject = src.IndexOf("ImageTargetRejection(disk", flow, StringComparison.Ordinal);
		int prepare = src.IndexOf("PrepareSetupRunAsync(run)", flow, StringComparison.Ordinal);
		Assert.True(flow > 0 && usb > flow && reject > usb && prepare > reject);
	}

	[Fact]
	public void Pause_is_off_for_the_Setup_flow_because_no_stage_can_be_paused_honestly()
	{
		string src = Read("MainWindow.WindowsSetupUsb.Build.cs");
		Assert.Matches(new Regex(@"SetBusy\(busy: true[^;]*\);\s*PauseButton\.IsEnabled = false;"), src);
	}

	[Fact]
	public void Nothing_is_erased_before_the_person_has_confirmed_and_the_disk_was_proven_unchanged()
	{
		string src = Read("MainWindow.WindowsSetupUsb.Build.cs");
		int prepare = src.IndexOf("private async Task<bool> PrepareSetupRunAsync", StringComparison.Ordinal);
		int confirm = src.IndexOf("MessageBoxResult.Cancel) != MessageBoxResult.OK", prepare, StringComparison.Ordinal);
		int health = src.IndexOf("ConfirmTargetHealthAsync(disk)", prepare, StringComparison.Ordinal);
		int same = src.IndexOf("VerifyTargetDiskUnchangedAsync(disk)", prepare, StringComparison.Ordinal);
		int clean = src.IndexOf("CleanDiskAsync(", StringComparison.Ordinal);
		int write = src.IndexOf("private async Task WriteSetupUsbAsync", StringComparison.Ordinal);
		Assert.True(prepare > 0 && confirm > prepare && health > confirm && same > health, "confirm, then health, then identity");
		Assert.True(write > same && clean > write, "the erase lives only in the write phase, after the confirmation phase");
		Assert.Single(Regex.Matches(src, @"CleanDiskAsync\("));
	}

	[Fact]
	public void The_erase_is_bracketed_by_identity_checks_and_the_Erased_flag_is_set_before_it()
	{
		string src = Read("MainWindow.WindowsSetupUsb.Build.cs");
		int erased = src.IndexOf("run.Erased = true;", StringComparison.Ordinal);
		int clean = src.IndexOf("await CleanDiskAsync(", StringComparison.Ordinal);
		int before = src.LastIndexOf("RequireSameDiskAsync(disk)", clean, StringComparison.Ordinal);
		int after = src.IndexOf("RequireSameDiskAsync(disk)", clean, StringComparison.Ordinal);
		int partition = src.IndexOf("BuildSetupUsbDiskpartScript", clean, StringComparison.Ordinal);
		Assert.True(before > 0 && before < erased && erased < clean && after > clean && after < partition);
	}

	[Fact]
	public void The_partition_is_activated_last_after_the_boot_files_were_checked_and_before_the_final_sector_check()
	{
		string src = Read("MainWindow.WindowsSetupUsb.Build.cs");
		int payload = src.IndexOf("CopySetupFilesAsync(payloadItems", StringComparison.Ordinal);
		int verifyPayload = src.IndexOf("VerifySetupFilesAsync(payloadItems", StringComparison.Ordinal);
		int bootcode = src.IndexOf("InstallSetupBootCodeAsync(run)", StringComparison.Ordinal);
		int bootCopy = src.IndexOf("CopySetupFilesAsync(bootItems", StringComparison.Ordinal);
		int verifyBoot = src.IndexOf("VerifySetupFilesAsync(bootItems", StringComparison.Ordinal);
		int activate = src.IndexOf("SetFirstPartitionActive(", StringComparison.Ordinal);
		int sectors = src.IndexOf("await CheckSetupSectorsAsync(run)", StringComparison.Ordinal);
		Assert.True(payload > 0 && payload < verifyPayload && verifyPayload < bootcode && bootcode < bootCopy && bootCopy < verifyBoot && verifyBoot < activate && activate < sectors);
		Assert.Single(Regex.Matches(src, @"SetFirstPartitionActive\("));
	}

	[Fact]
	public void Everything_is_written_through_the_volume_GUID_path_and_the_letter_is_proven_before_the_tools_that_need_it()
	{
		string src = Read("MainWindow.WindowsSetupUsb.Build.cs");
		Assert.Contains("CopySetupFilesAsync(payloadItems, run.VolumeRoot", src);
		Assert.Contains("CopySetupFilesAsync(bootItems, run.VolumeRoot", src);
		// Each use of the letter by an outside tool comes right after RequireVolumeStillTargetAsync.
		foreach (string tool in new[] { "await RunProcessAsync(exe, WindowsSetupUsbLayout.BootsectArguments(run.Letter))", "await RunProcessAsync(run.Wimlib, \"split \" + QuoteArgument(source) + \" \" + QuoteArgument(run.Letter" })
		{
			int at = src.IndexOf(tool, StringComparison.Ordinal);
			Assert.True(at > 0, tool);
			Assert.True(src.LastIndexOf("RequireVolumeStillTargetAsync(run)", at, StringComparison.Ordinal) > src.LastIndexOf("private async Task", at, StringComparison.Ordinal), "proof must precede: " + tool);
		}
	}

	[Fact]
	public void Bootsect_runs_from_a_protected_copy_only_when_Microsoft_signed_and_is_never_forced()
	{
		string src = Read("MainWindow.WindowsSetupUsb.Build.cs");
		int copy = src.IndexOf("File.Copy(source, exe)", StringComparison.Ordinal);
		int sign = src.IndexOf("IsMicrosoftSignedAsync(exe)", StringComparison.Ordinal);
		int run = src.IndexOf("BootsectArguments(run.Letter)", StringComparison.Ordinal);
		Assert.True(copy > 0 && copy < sign && sign < run);
		Assert.Contains("ElevatedTemp.Path", src.Substring(src.IndexOf("run.BootsectDir = Path.Combine", StringComparison.Ordinal), 120));
		Assert.DoesNotContain("/force", src, StringComparison.OrdinalIgnoreCase);
		Assert.Contains("O=Microsoft Corporation", src);
	}

	[Fact]
	public void An_unsigned_bootsect_is_checked_against_the_pinned_hash_after_the_copy_and_before_it_runs()
	{
		string src = Read("MainWindow.WindowsSetupUsb.Build.cs");
		int copy = src.IndexOf("File.Copy(source, exe)", StringComparison.Ordinal);
		int pin = src.IndexOf("IsKnownUnsignedBootsect(hash)", StringComparison.Ordinal);
		int run = src.IndexOf("BootsectArguments(run.Letter)", StringComparison.Ordinal);
		Assert.True(copy > 0 && copy < pin && pin < run);
	}

	[Fact]
	public void The_UEFI_host_fallback_still_ends_in_the_sector_check()
	{
		string src = Read("MainWindow.WindowsSetupUsb.Build.cs");
		int method = src.IndexOf("private async Task InstallSetupBootCodeAsync", StringComparison.Ordinal);
		int fallback = src.IndexOf("IsBootsectBiosOnlyRefusal(ex.Message)", StringComparison.Ordinal);
		Assert.True(method > 0 && fallback > method, "the fallback lives inside the boot-code step");
		int write = src.IndexOf("private async Task WriteSetupUsbAsync", StringComparison.Ordinal);
		int call = src.IndexOf("await InstallSetupBootCodeAsync(run)", write, StringComparison.Ordinal);
		int activate = src.IndexOf("SetFirstPartitionActive(", write, StringComparison.Ordinal);
		int sectors = src.IndexOf("await CheckSetupSectorsAsync(run)", write, StringComparison.Ordinal);
		Assert.True(call > write && call < activate && activate < sectors, "boot code, then activation, then the sector check");
		Assert.Single(Regex.Matches(src, @"catch \(InvalidOperationException ex\) when \(WindowsSetupUsbLayout\.IsBootsectBiosOnlyRefusal"));
	}

	[Fact]
	public void The_sector_size_is_proven_before_the_confirmation_and_again_before_the_erase()
	{
		string src = Read("MainWindow.WindowsSetupUsb.Build.cs");
		int prepare = src.IndexOf("private async Task<bool> PrepareSetupRunAsync", StringComparison.Ordinal);
		int first = src.IndexOf("await RequireSector512Async(disk)", prepare, StringComparison.Ordinal);
		int dialog = src.IndexOf("MessageBoxResult.Cancel) != MessageBoxResult.OK", prepare, StringComparison.Ordinal);
		int write = src.IndexOf("private async Task WriteSetupUsbAsync", StringComparison.Ordinal);
		int second = src.IndexOf("await RequireSector512Async(disk)", write, StringComparison.Ordinal);
		int clean = src.IndexOf("await CleanDiskAsync(", write, StringComparison.Ordinal);
		Assert.True(prepare > 0 && first > prepare && first < dialog && second > write && second < clean);
	}

	[Fact]
	public void An_unknown_unsigned_bootsect_is_never_run_and_clean_up_proves_the_volume_before_deleting()
	{
		string src = Read("MainWindow.WindowsSetupUsb.Build.cs");
		int pin = src.IndexOf("IsKnownUnsignedBootsect(hash))", StringComparison.Ordinal);
		int skip = src.IndexOf("return;", pin, StringComparison.Ordinal);
		int run = src.IndexOf("BootsectArguments(run.Letter)", StringComparison.Ordinal);
		Assert.True(pin > 0 && skip > pin && skip < run);
		Assert.DoesNotContain("SetupErrBootsect", src);
		int neutral = src.IndexOf("private async Task NeutralizeFailedSetupStickAsync", StringComparison.Ordinal);
		int prove = src.IndexOf("await RequireVolumeStillTargetAsync(run);", neutral, StringComparison.Ordinal);
		int delete = src.IndexOf("TryDeleteDirectory(Path.Combine(run.VolumeRoot", neutral, StringComparison.Ordinal);
		Assert.True(neutral > 0 && prove > neutral && prove < delete);
	}

	[Fact]
	public void A_Stop_pressed_during_the_last_identity_check_still_prevents_activation()
	{
		string src = Read("MainWindow.WindowsSetupUsb.Build.cs");
		int activate = src.IndexOf("SetFirstPartitionActive(", StringComparison.Ordinal);
		int stage = src.LastIndexOf("SetupStage(L(\"SetupStgActivate\")", activate, StringComparison.Ordinal);
		int stop = src.IndexOf("if (stopRequested) throw", stage, StringComparison.Ordinal);
		int ident = src.IndexOf("await RequireSameDiskAsync(disk);", stage, StringComparison.Ordinal);
		Assert.True(stage > 0 && ident > stage && stop > ident && stop < activate);
	}

	[Fact]
	public void Every_sidebar_button_is_reset_and_highlighted_by_HighlightNav()
	{
		// The ghost style gives every button a blue border; only HighlightNav makes the inactive ones transparent. A button that is
		// missing from its list keeps that border for ever and never shows as selected.
		string xaml = File.ReadAllText(Path.Combine(Mw.RepoRoot, "MainWindow.xaml"));
		// A button that sets its own transparent border (the file-extraction shortcut) is not part of the highlighted list.
		var buttons = Regex.Matches(xaml, @"<Button Name=""(Nav\w+)""[^>]*>").Where(m => !m.Value.Contains("BorderBrush=\"Transparent\"")).Select(m => m.Groups[1].Value).ToList();
		Assert.NotEmpty(buttons);
		string src = Main;
		int at = src.IndexOf("private void HighlightNav(", StringComparison.Ordinal);
		int open = src.IndexOf("new[] {", at, StringComparison.Ordinal);
		string list = src.Substring(open, src.IndexOf("};", open, StringComparison.Ordinal) - open);
		foreach (string b in buttons) Assert.True(Regex.IsMatch(list, @"\b" + b + @"\b"), b + " is not in HighlightNav's list");
	}

	[Fact]
	public void Stop_is_honoured_during_the_sector_reads_and_cannot_kill_the_failure_clean_up()
	{
		string src = Read("MainWindow.WindowsSetupUsb.Build.cs");
		int check = src.IndexOf("private async Task CheckSetupSectorsAsync", StringComparison.Ordinal);
		int stop = src.IndexOf("if (stopRequested) throw", check, StringComparison.Ordinal);
		int verdict = src.IndexOf("CheckBootStructures(", check, StringComparison.Ordinal);
		Assert.True(check > 0 && stop > check && stop < verdict);
		int neutral = src.IndexOf("private async Task NeutralizeFailedSetupStickAsync", StringComparison.Ordinal);
		int off = src.IndexOf("StopButton.IsEnabled = false", neutral, StringComparison.Ordinal);
		int back = src.IndexOf("StopButton.IsEnabled = stopWasEnabled", neutral, StringComparison.Ordinal);
		int diskpart = src.IndexOf("await RunDiskpartAsync(", neutral, StringComparison.Ordinal);
		Assert.True(neutral > 0 && off > neutral && off < diskpart && back > diskpart);
	}

	[Fact]
	public void The_final_progress_report_of_a_phase_runs_at_once_on_the_UI_thread()
	{
		Assert.Contains("if (Dispatcher.CheckAccess()) Apply();", Read("MainWindow.WindowsSetupUsb.Copy.cs"));
	}

	[Fact]
	public void The_answer_file_is_decided_before_any_staging_and_written_through_the_volume_path_before_the_boot_code()
	{
		string src = Read("MainWindow.WindowsSetupUsb.Build.cs");
		int prepare = src.IndexOf("private async Task<bool> PrepareSetupRunAsync", StringComparison.Ordinal);
		int ask = src.IndexOf("AskSetupAnswerFile(run, files)", prepare, StringComparison.Ordinal);
		int stage = src.IndexOf("StageSetupSplitAsync(run, image)", prepare, StringComparison.Ordinal);
		Assert.True(prepare > 0 && ask > prepare && ask < stage);
		int ver = src.IndexOf("SetupAnswerFile.AppliesTo(", StringComparison.Ordinal);
		int exists = src.IndexOf("SetupErrAnswerExists", StringComparison.Ordinal);
		int prompt = src.IndexOf("PromptLocalAccount(askPassword: false)", StringComparison.Ordinal);
		Assert.Contains("if (name.Length == 0) return false;", src);
		Assert.Contains("SetupErrAnswerName", src);
		Assert.True(ver > 0 && exists > ver && prompt > exists);   // refusals come before the person is asked for anything
		int write = src.IndexOf("await WriteSetupAnswerFileAsync(run)", StringComparison.Ordinal);
		int boot = src.IndexOf("await InstallSetupBootCodeAsync(run)", StringComparison.Ordinal);
		Assert.True(write > 0 && write < boot);
		int body = src.IndexOf("private async Task WriteSetupAnswerFileAsync", StringComparison.Ordinal);
		string method = src.Substring(body, src.IndexOf("private static bool IsSwmEntry", body, StringComparison.Ordinal) - body);
		Assert.Contains("RequireVolumeStillTargetAsync(run)", method);
		Assert.Contains("Path.Combine(run.VolumeRoot, SetupAnswerFile.FileName)", method);
		Assert.Contains("ReadAllBytesAsync", method);   // read back and compared
		Assert.True(Regex.Matches(method, @"if \(stopRequested\) throw new StoppedException").Count >= 2);   // before the write and after the read-back
		int neutral = src.IndexOf("private async Task NeutralizeFailedSetupStickAsync", StringComparison.Ordinal);
		int prove = src.IndexOf("await RequireVolumeStillTargetAsync(run);", neutral, StringComparison.Ordinal);
		int del = src.IndexOf("TryDeleteFile(Path.Combine(run.VolumeRoot, SetupAnswerFile.FileName))", neutral, StringComparison.Ordinal);
		Assert.True(neutral > 0 && prove > neutral && del > prove);   // a failed stick must not keep an answer file other installs would pick up
		Assert.DoesNotContain("run.Letter + \":", method);   // never through a drive letter
	}

	[Fact]
	public void The_Setup_task_shows_only_the_answer_file_options_and_never_stores_a_password()
	{
		Assert.DoesNotContain("SetupPrivacyCheck", Main);   // removed: it could not keep its promise on Windows 10
		Assert.Contains("OptionsSection.Visibility = (installMode || cloneMode || setupMode)", Main);
		Assert.Contains("BitLockerCheck.Visibility = BitLockerResumeCheck.Visibility = setupMode", Main);
		string answer = Read("WindowsSetupUsbAnswerFile.cs");
		Assert.DoesNotContain("<Password", answer);
		Assert.DoesNotContain("localAccountPassword", Read("MainWindow.WindowsSetupUsb.Build.cs").Replace("localAccountName = \"\"; localAccountPassword = \"\";", ""));
	}

	[Fact]
	public void The_answer_file_is_compared_byte_for_byte_and_the_options_do_not_carry_over_between_tasks()
	{
		string write = Read("MainWindow.WindowsSetupUsb.Build.cs");
		Assert.Contains("ReadAllBytesAsync(path)", write);
		Assert.Contains("SequenceEqual(expected)", write);
		Assert.Contains("_optionsBelongToSetup != setupMode", Main);
		string settings = Read("MainWindow.Settings.cs");
		Assert.Contains("BypassRequirementsCheck.IsChecked == true && ModeBox.SelectedIndex != ModeWindowsSetupUsb", settings);
		// Restored only AFTER the remembered task, and never into Setup: switching away from the startup task clears the ticks.
		int task = settings.IndexOf("ModeBox.SelectedIndex = s.LastTask", StringComparison.Ordinal);
		int tick = settings.IndexOf("BypassRequirementsCheck.IsChecked = s.BypassRequirements", StringComparison.Ordinal);
		Assert.True(task > 0 && tick > task);
		Assert.Contains("if (ModeBox.SelectedIndex != ModeWindowsSetupUsb)", settings);
		string dialog = Read("MainWindow.TargetPrep.cs");
		Assert.Contains("!askPassword && !SetupAnswerFile.IsValidAccountName(name)", dialog);
	}

	[Fact]
	public void The_copy_progress_sets_its_own_band_so_the_bar_cannot_jump_to_82()
		=> Assert.Contains("_progressBand = (barFrom, barTo);", Read("MainWindow.WindowsSetupUsb.Copy.cs"));

	[Fact]
	public void The_ISO_is_released_before_the_success_dialog_is_shown()
	{
		string src = Read("MainWindow.WindowsSetupUsb.Build.cs");
		int write = src.IndexOf("await WriteSetupUsbAsync(run);", StringComparison.Ordinal);
		int cleanup = src.IndexOf("await CleanUpSetupRunAsync(run);", write, StringComparison.Ordinal);
		int dialog = src.IndexOf("L(\"SetupDone\")", write, StringComparison.Ordinal);
		Assert.True(write > 0 && cleanup > write && dialog > cleanup);
	}

	[Fact]
	public void Wimlib_split_progress_never_reaches_the_generic_percent_rule()
	{
		string src = Read("MainWindow.Process.cs");
		int split = src.IndexOf("StartsWith(\"Splitting WIM\"", StringComparison.Ordinal);
		int generic = src.IndexOf("Match applied = Regex.Match(line, @\"(?<percent>", StringComparison.Ordinal);
		Assert.True(split > 0 && generic > split);
	}

	[Fact]
	public void The_run_cleans_up_its_mount_scratch_and_bootsect_copy_in_finally_and_reports_an_unusable_stick_once_erased()
	{
		string src = Read("MainWindow.WindowsSetupUsb.Build.cs");
		Assert.Matches(new Regex(@"finally\s*\{\s*await CleanUpSetupRunAsync\(run\);"), src);
		Assert.Contains("if (run.Erased) { await NeutralizeFailedSetupStickAsync(run); message += ", src);
		Assert.Contains("TryUnmountIsoAsync(run.Iso)", src);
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
