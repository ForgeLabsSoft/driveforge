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
	private async void ScheduleCloneButton_Click(object sender, RoutedEventArgs e)
	{
		// This button's IsEnabled is never managed by SetBusy, so it stays live during a running clone — and the
		// schtasks.exe it launches becomes `activeProcess`, overwriting the clone's own. schtasks exits in about a
		// second and nulls the field, after which Stop can no longer kill the running dism/robocopy tree and the
		// stall watchdog goes dead for the rest of the clone. Same guard every other operation handler opens with.
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (!(DiskBox.SelectedItem is DiskItem disk) || disk.IsSystem)
		{
			MessageBox.Show(L("Mb001"), L("MbSchedTitle"), MessageBoxButton.OK, MessageBoxImage.Exclamation);
			return;
		}
		bool internalMode = ModeBox.SelectedIndex == ModeCloneInternal;
		// MbSchedTitle is what the two sibling dialogs in this same method already use. The body also now says
		// that every unattended run ERASES the drive, which nothing said before and nothing says later either:
		// a scheduled run is headless, and the health gate skips itself when headlessRun is set.
		MessageBoxResult freq = MessageBox.Show(
			string.Format(L("MbSchedAskFreq"), disk.FriendlyName),
			L("MbSchedTitle"), MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
		if (freq == MessageBoxResult.Cancel) return;
		string exe = "";
		try { exe = Process.GetCurrentProcess().MainModule?.FileName ?? ""; } catch { }
		if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
		{
			MessageBox.Show(L("Mb002"), L("MbSchedTitle"), MessageBoxButton.OK, MessageBoxImage.Exclamation);
			return;
		}
		// Strip any double-quotes from the name so they can't break the quoted command line or the --auto-clone re-parse.
		string safeName = (disk.FriendlyName ?? "").Replace("\"", "");
		string arguments = $"--auto-clone --diskname=\"{safeName}\" --disksize={disk.Size} --diskserial=\"{disk.Serial}\" --mode={(internalMode ? "internal" : "portable")}";
		// Created from an XML definition: schtasks refuses a /TR longer than 261 characters, and an exe in an ordinary
		// deep folder plus the drive's name and serial is past that - the schedule could not be created at all.
		string xmlPath = Path.Combine(ElevatedTemp.Path, $"driveforge-task-{Guid.NewGuid():N}.xml");
		try
		{
			using var me = WindowsIdentity.GetCurrent();
			string xml = BuildCloneTaskXml(exe, arguments, freq == MessageBoxResult.Yes, me.User?.Value ?? me.Name, DateTime.Today);
			await File.WriteAllTextAsync(xmlPath, xml, Encoding.Unicode);   // schtasks /XML expects UTF-16
			await RunProcessWithArgumentListAsync("schtasks.exe", new[] { "/Create", "/TN", "DriveForge Auto Clone", "/XML", xmlPath, "/F" });
			MessageBox.Show(string.Format(L("MbSchedCreated"), disk.FriendlyName, (freq == MessageBoxResult.Yes ? L("MbSchedDaily") : L("MbSchedWeekly"))),
				L("MbSchedTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
		}
		catch (Exception ex)
		{
			ShowError(L("ErrSchedTask"), ex);
		}
		finally
		{
			try { File.Delete(xmlPath); } catch { }
		}
	}

	// The task definition: 02:00 daily or every Sunday, highest privileges, only while that user is logged on. The
	// settings left out keep Task Scheduler's defaults, which are what the former /SC command line produced.
	private static string BuildCloneTaskXml(string exe, string arguments, bool daily, string userId, DateTime startDate)
	{
		System.Xml.Linq.XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
		System.Xml.Linq.XElement E(string name, params object[] content) => new(ns + name, content);
		var schedule = daily
			? E("ScheduleByDay", E("DaysInterval", 1))
			: E("ScheduleByWeek", E("DaysOfWeek", E("Sunday")), E("WeeksInterval", 1));
		return E("Task", new System.Xml.Linq.XAttribute("version", "1.2"),
			E("Triggers", E("CalendarTrigger",
				E("StartBoundary", startDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T02:00:00"),
				schedule)),
			E("Principals", E("Principal", new System.Xml.Linq.XAttribute("id", "Author"),
				E("UserId", userId), E("LogonType", "InteractiveToken"), E("RunLevel", "HighestAvailable"))),
			E("Actions", new System.Xml.Linq.XAttribute("Context", "Author"),
				E("Exec", E("Command", exe), E("Arguments", arguments)))).ToString();
	}

	// If the user has set up an automatic clone (Task Scheduler job) and that target drive is connected right
	// now, offer to run the same clone manually on the spot — no need to wait for the scheduled time.
	private async Task OfferScheduledCloneManualRunAsync()
	{
		string query;
		try
		{
			// Query as XML: the /FO LIST /V field labels (e.g. "Task To Run:") are localized to the Windows UI language,
			// so regexing the English label silently disabled this offer on every non-English install. XML element names
			// (Command / Arguments) are schema-fixed and locale-independent.
			query = await RunProcessCaptureAsync("schtasks.exe", "/Query /TN " + QuoteArgument("DriveForge Auto Clone") + " /XML");
		}
		catch { return; } // no scheduled clone task → nothing to offer
		if (string.IsNullOrWhiteSpace(query)) return;
		string cmd;
		try
		{
			var xml = System.Xml.Linq.XDocument.Parse(query.TrimStart('﻿', '\r', '\n', ' ', '\t'));
			System.Xml.Linq.XNamespace ns = xml.Root?.GetDefaultNamespace() ?? System.Xml.Linq.XNamespace.None;
			var exec = xml.Descendants(ns + "Exec").FirstOrDefault();
			cmd = ((exec?.Element(ns + "Command")?.Value ?? "") + " " + (exec?.Element(ns + "Arguments")?.Value ?? "")).Trim();
		}
		catch { return; }
		if (string.IsNullOrWhiteSpace(cmd)) return;
		if (cmd.IndexOf("--auto-clone", StringComparison.OrdinalIgnoreCase) < 0) return;
		string name = Regex.Match(cmd, "--diskname=\"([^\"]*)\"").Groups[1].Value;
		if (string.IsNullOrWhiteSpace(name)) name = Regex.Match(cmd, @"--diskname=(\S+)").Groups[1].Value.Trim('"');
		bool internalMode = Regex.Match(cmd, @"--mode=(\w+)").Groups[1].Value.Equals("internal", StringComparison.OrdinalIgnoreCase);
		if (string.IsNullOrWhiteSpace(name)) return;
		// The size and serial are in the same command line this just parsed, and they are what tells two drives of
		// the same model apart. Reading only the name here - and taking the FIRST match - is how this offer came to
		// announce a 32 MB disk as "the drive your scheduled clone writes to" for a 1 GB schedule.
		string serial = Regex.Match(cmd, "--diskserial=\"([^\"]*)\"").Groups[1].Value;
		if (string.IsNullOrWhiteSpace(serial)) serial = Regex.Match(cmd, @"--diskserial=(\S+)").Groups[1].Value.Trim('"');
		long.TryParse(Regex.Match(cmd, @"--disksize=(\d+)").Groups[1].Value, out long size);

		// The same resolver the unattended run uses: one question, one answer. Quiet when it cannot be sure -
		// an offer to erase the wrong drive is worse than no offer.
		DiskItem? target = ResolveScheduledTarget(name, serial, size, null);
		if (target == null) return; // not connected, or not identifiable with certainty → stay quiet

		// Pre-select the scheduled mode + drive so the green Start button is ready either way.
		ModeBox.SelectedIndex = internalMode ? ModeCloneInternal : ModeCloneCurrentWindows;
		DiskBox.SelectedItem = target;
		UpdateDriveVerdict();
		UpdateStartReadiness();

		// This prompt said "back up", and the Yes branch runs StartButton_Click in CLONE mode, which FORMATS
		// the target - "Back up to image" is a different task in this app, and it writes a .wim instead. The key
		// says clone, and says it erases. (The full confirmation still follows, which the text now promises.)
		var choice = MessageBox.Show(
			string.Format(L("MbSchedDriveFound"), target.FriendlyName, FormatBytes(target.Size)),
			L("MbSchedTitle"), MessageBoxButton.YesNo, MessageBoxImage.Question);
		if (choice == MessageBoxResult.Yes)
		{
			StartButton_Click(this, new RoutedEventArgs());
		}
	}

	// Parses --auto-clone --diskname="..." --disksize=N --mode=portable|internal and resolves the disk.
	private bool TryGetAutoCloneRequest(out DiskItem? disk, out bool internalMode)
	{
		disk = null;
		internalMode = false;
		string[] argv = Environment.GetCommandLineArgs();
		if (!argv.Any(a => a.Equals("--auto-clone", StringComparison.OrdinalIgnoreCase))) return false;
		string GetArg(string key)
		{
			string? a = argv.FirstOrDefault(x => x.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase));
			return a == null ? "" : a.Substring(key.Length + 1).Trim('"');
		}
		internalMode = GetArg("--mode").Equals("internal", StringComparison.OrdinalIgnoreCase);
		string name = GetArg("--diskname");
		string serial = GetArg("--diskserial").Trim();
		long.TryParse(GetArg("--disksize"), out long size);
		disk = ResolveScheduledTarget(name, serial, size, Log);
		return true;
	}

	/// <summary>
	/// How close a connected disk's size must be to the size recorded when the clone was scheduled for it to be
	/// the SAME drive.
	///
	/// Measured: the old window was ±1 GiB, flat. A 32 MB virtual disk therefore answered for a 1 GB one -
	/// |33,554,432 - 1,073,741,824| is under a gibibyte - and the unattended run took it as its target and went
	/// on; it survived only because Windows does not fit on 32 MB. A tolerance wider than the thing it measures
	/// is not a check. Both numbers come from the same property of the same API, so the slack only has to absorb
	/// reporting jitter: one percent of the recorded size, never more than 64 MiB and never less than 1 MiB.
	/// </summary>
	private static bool ScheduledSizeMatches(long actual, long recorded)
	{
		if (recorded <= 0) return true;   // only old schedules, which recorded no size at all
		long slack = Math.Min(64L * 1024 * 1024, Math.Max(1L * 1024 * 1024, recorded / 100));
		return Math.Abs(actual - recorded) <= slack;
	}

	/// <summary>
	/// The ONE place that decides which connected disk a scheduled clone belongs to. Both the unattended run and
	/// the offer shown at startup go through it, because they are the same question and a wrong answer to either
	/// one erases a drive.
	///
	/// NEVER the running system disk, and prefer the serial number (the only strong identity) so an unattended
	/// clone can't erase a different, same-named/same-size drive that happens to be connected. Resolve to EXACTLY
	/// ONE matching disk - never FirstOrDefault. Cheap USB sticks / card readers often report an empty or
	/// model-shared (VID/PID-derived) serial, and identical sticks also share FriendlyName+size, so a lone match
	/// could be the wrong physical drive. If two or more connected disks match the recorded identity, the target
	/// is ambiguous → refuse (erasing the wrong data drive unattended is unrecoverable).
	///
	/// Measured, and the reason this is shared: the startup offer used to match on FriendlyName ALONE, with
	/// FirstOrDefault, ignoring the size and serial sitting in the very command line it had just parsed. With a
	/// 1 GB drive scheduled, it announced "The drive your scheduled clone writes to is connected: Msft Virtual
	/// Disk - 32.0 MB ... It ERASES this drive" - a different disk entirely, pre-selected and one Yes away.
	/// </summary>
	private DiskItem? ResolveScheduledTarget(string name, string serial, long size, Action<string>? note)
	{
		serial = (serial ?? "").Trim();
		if (serial.Length > 0)
		{
			// Serial AND the recorded size: cheap USB/card-reader controllers report a model-shared serial across
			// physically different drives, so a same-serial drive of a DIFFERENT capacity would otherwise be wiped.
			var bySerial = disks.Where(d => !d.IsSystem && !string.IsNullOrEmpty(d.Serial)
				&& string.Equals(d.Serial.Trim(), serial, StringComparison.OrdinalIgnoreCase)
				&& ScheduledSizeMatches(d.Size, size)).ToList();
			if (bySerial.Count == 1) return bySerial[0];
			note?.Invoke(bySerial.Count == 0
				? "Scheduled clone: no connected disk matches the saved serial number AND size. Refusing to guess a target. Nothing to do."
				: "Scheduled clone: " + bySerial.Count + " connected disks share the saved serial+size (non-unique / identical drives). Refusing to erase an ambiguous target. Nothing to do.");
			return null;
		}
		// No serial was captured when scheduling (drive exposes none): fall back to friendly name + size. Do NOT add
		// a size-less fallback (a same-named drive of a DIFFERENT size would be erased), and refuse if the
		// (name,size) match is ambiguous across two identical sticks.
		var byName = disks.Where(d => !d.IsSystem && string.Equals(d.FriendlyName, name, StringComparison.OrdinalIgnoreCase)
			&& size > 0 && ScheduledSizeMatches(d.Size, size)).ToList();
		if (byName.Count == 1) return byName[0];
		if (byName.Count > 1)
		{
			note?.Invoke("Scheduled clone: " + byName.Count + " connected disks share the saved name+size (identical drives, no serial). Refusing to erase an ambiguous target. Nothing to do.");
			return null;
		}
		note?.Invoke("Scheduled clone: target disk '" + name + "' not found / not connected. Nothing to do.");
		return null;
	}

	// Runs a clone with no dialogs (for Task Scheduler) and then exits the app.
	private async Task RunHeadlessCloneAsync(DiskItem disk, bool internalMode)
	{
		headlessRun = true;
		Hide();   // nobody is meant to watch a scheduled run, and nobody can close what they cannot see
		try
		{
			ModeBox.SelectedIndex = internalMode ? ModeCloneInternal : ModeCloneCurrentWindows;
			stopRequested = false; isPaused = false; internalOperationStopped = false; bitLockerEncrypting = false;
			progressTotalGiB = Math.Max(1.0, GetCurrentWindowsUsedBytes() / 1024.0 / 1024.0 / 1024.0 * 1.25);
			progressDoneGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
			operationStopwatch.Restart(); operationTimer.Start();
			SetBusy(busy: true, L("BzSchedClone"));
			// Re-verify the disk's identity immediately before erasing it (headless: logs + aborts, no dialog).
			if (!await VerifyTargetDiskUnchangedAsync(disk))
			{
				Log("Scheduled clone aborted: the target disk's identity changed since it was scheduled.");
				return;
			}
			await RunExperimentalFullRootUsbCloneAsync(disk);
			Log("Scheduled clone finished.");
		}
		catch (Exception ex)
		{
			Log("Scheduled clone failed: " + ex.Message);
			SaveLogToDesktop();
		}
		finally
		{
			operationTimer.Stop(); operationStopwatch.Stop();
			isBusy = false;   // clear busy BEFORE Shutdown, else Window_Closing's "operation running?" modal blocks an unattended run forever
			UpdateSleepBlock();   // headless runs skip Window_Closing's teardown, so release the sleep block here
			_headlessFinished = true;
			Application.Current.Shutdown();
		}
	}

}
