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
	private void SetLastReport(string path)
	{
		if (string.IsNullOrWhiteSpace(path)) return;
		lastReportPath = path;
		OpenReportButton.IsEnabled = true;
	}

	private void OpenReportButton_Click(object sender, RoutedEventArgs e)
	{
		try
		{
			if (string.IsNullOrWhiteSpace(lastReportPath) || !File.Exists(lastReportPath))
			{
				MessageBox.Show(L("Mb015"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Information);
				return;
			}
			// Open Explorer with the report file selected.
			Process.Start(new ProcessStartInfo(ResolveSystemTool("explorer.exe"), "/select,\"" + lastReportPath + "\"") { UseShellExecute = true });
		}
		catch (Exception ex)
		{
			ShowError(L("ErrReport"), ex);
		}
	}

	private const string DonateUrl = "https://ko-fi.com/driveforge";

	// The app is GPLv3 and had no way to reach its own source: two outbound links, Ko-fi and the bug form,
	// and neither led to the code or the licence.
	private const string RepositoryUrl = "https://github.com/ForgeLabsSoft/driveforge";

	// ---------- Reporting a problem ----------
	// Nothing is ever sent automatically. The app promises "no telemetry, no data collection", and that promise is
	// part of why people trust a tool that erases disks — so every path below only OPENS something the user then
	// chooses to submit. Two channels on purpose: GitHub is structured and searchable, but most of this app's users
	// are rescuing a broken PC and have no GitHub account, so email has to exist too.
	private const string SupportEmail = "support@forgelabssoft.com";

	private const string IssuesUrl = "https://github.com/ForgeLabsSoft/driveforge/issues/new?template=bug_report.yml";

	// The issue template makes version and Windows build mandatory, and those are exactly the two fields people
	// get wrong or omit, so they are filled in from the assembly and the OS rather than asked for.
	private static string WindowsVersionString()
	{
		try { return System.Runtime.InteropServices.RuntimeInformation.OSDescription.Trim(); }
		catch { return Environment.OSVersion.VersionString; }
	}

	// The session log — the thing the issue template calls the most useful attachment — is written to the DESKTOP
	// by SaveLogToDesktop, which every failure path calls immediately before ShowError. %LocalAppData%\DriveForge
	// holds only settings and crash.log. Pointing "open the log folder" at LocalAppData opened the wrong place and
	// created it empty on a machine that had never crashed.
	/// <summary>Replaces the user profile path with %UserProfile%, so the Windows account holder's real name
	/// does not travel with a problem report. Windows puts it in every C:\Users\&lt;Name&gt;\... path and this
	/// app quotes paths constantly.</summary>
	private static string ScrubUserProfile(string text) =>
		text.Replace(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "%UserProfile%",
			StringComparison.OrdinalIgnoreCase);

	private static string LogFolderPath() =>
		SessionLogFolder;

	private static string CrashLogFolderPath() =>
		Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DriveForge");

	// context: a short line describing what just failed, when we already know it (empty when opened from Settings).
	private void ReportProblem(string context)
	{
		int? pick = ShowActionMenu(L("ReportProblemButton"), L("RepPrompt"),
			new[] { L("RepGitHub"), L("RepEmail"), L("RepLogFolder") },
			new[] { 0xE8BD, 0xE715, 0xE8B7 }, new[] { false, false, false }, 0);
		if (pick == null) return;
		try
		{
			string ver = AppVersionString(), win = WindowsVersionString();
			// The error text is scrubbed of the user profile path and capped. Windows puts the account holder's real
			// name in every C:\Users\<Name>\... path, and this app's exceptions quote paths constantly — including
			// the BitLocker recovery-key filename and the user's own document folders.
			string safe = ScrubUserProfile(context);
			// Tool failures embed the whole captured stdout+stderr, which runs to tens of KB; escaping inflates it
			// 2-3x. Past ~2 KB ShellExecute fails outright and a mailto body is silently truncated by the mail client.
			// Keep the head — that is where the "<tool> exited with code N" line is; the rest is in the attached log.
			if (safe.Length > 600) safe = safe.Substring(0, 600) + " ...";
			if (pick == 0)
			{
				// Deliberately NOT sending the error text. Opening a URL transmits its query string to GitHub
				// immediately — before the user sees the form and whether or not they ever submit it — and this is a
				// PUBLIC issue tracker. Only the version and OS build travel, and neither identifies anyone.
				string url = IssuesUrl
					+ "&version=" + Uri.EscapeDataString(ver)
					+ "&windows=" + Uri.EscapeDataString(win);
				Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
			}
			else if (pick == 1)
			{
				// Keep the body short: some mail clients truncate a long mailto body, and the log is attached by hand.
				string body = "DriveForge " + ver + Environment.NewLine + win + Environment.NewLine + Environment.NewLine
					+ (safe.Length > 0 ? safe + Environment.NewLine + Environment.NewLine : "")
					+ L("RepEmailHint") + Environment.NewLine
					// Two lines above, `safe` had the user profile path replaced by %UserProfile% precisely so the
					// Windows account name does not travel. Appending the absolute log path put it straight back.
					+ ScrubUserProfile(CrashLogFolderPath()) + Environment.NewLine + Environment.NewLine;
				Process.Start(new ProcessStartInfo("mailto:" + SupportEmail
					+ "?subject=" + Uri.EscapeDataString("DriveForge " + ver + " problem report")
					+ "&body=" + Uri.EscapeDataString(body)) { UseShellExecute = true });
			}
			else
			{
				string dir = LogFolderPath();
				Directory.CreateDirectory(dir);
				Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
			}
		}
		catch (Exception ex) { ShowError(L("ErrRepOpen"), ex); }
	}

	private void ReportProblem_Click(object sender, RoutedEventArgs e) => ReportProblem("");

	private int _successCount;

	// MB/s of the last clone this PC finished (bytes copied / seconds of the raw copy); 0 = none yet. It
	// replaces the speed test's burst figure in the clone confirmation, see EstimateOperationTime.
	private double _lastCloneMbps;

	// One support offer per run is pending at a time, whichever flow armed it.
	private bool _supportOfferArmed;

	private void OpenDonate_Click(object sender, RoutedEventArgs e) => OpenDonatePage();

	private void OpenSource_Click(object sender, RoutedEventArgs e)
	{
		try { Process.Start(new ProcessStartInfo(RepositoryUrl) { UseShellExecute = true }); }
		catch (Exception ex) { ShowError(L("ErrOpenSource"), ex); }
	}

	private void OpenDonatePage()
	{
		try { Process.Start(new ProcessStartInfo(DonateUrl) { UseShellExecute = true }); }
		catch (Exception ex) { ShowError(L("ErrDonate"), ex); }
	}

	// Offered after a successful operation — politely and rarely. Only on the 1st success and then every 5th,
	// respects the Settings toggle, and never runs in unattended/scheduled mode.
	//
	// It used to put its MessageBox up right here, and every flow calls NotifyOperationDone - which asks this
	// - immediately BEFORE showing its own result. So on the first success the person got "Support DriveForge"
	// over a finished operation whose outcome they had not been shown yet, with the real report waiting behind
	// it. Measured on a duplicator run: the report sat behind the prompt for as long as it was left up.
	// Now the offer is ARMED here and shown once the flow's own windows are gone, so the order is the one the
	// two call sites that already asked after their dialog were written for.
	//
	// Counting moved ahead of the throttle for the same reason the offer did: the clone and the backup asked
	// twice per run (once through NotifyOperationDone, once explicitly after their dialog), so _successCount -
	// which is SAVED - advanced two per run and "every 5th" arrived at every other run. One ask per run now,
	// however many times a flow calls this.
	private void MaybeOfferDonation()
	{
		if (headlessRun) return;
		if (ShowDonatePromptCheck?.IsChecked != true) return;
		if (_supportOfferArmed) return;
		_successCount++;
		SaveUserSettings();
		if (_successCount != 1 && _successCount % 5 != 0) return;
		_supportOfferArmed = true;
		ShowSupportOfferWhenIdleAsync();
	}

	// Waits for the flow to stop showing its own windows, then asks. "Is one of ours up?" is answered two
	// ways because the app shows both kinds: ComponentDispatcher.IsThreadModal covers a WPF ShowDialog (the
	// duplicator's report and confirmation), and GetActiveWindow - which is per-THREAD, so it is our own
	// dialog or our own window, never another app's - covers a Win32 MessageBox, which does not push a WPF
	// modal frame. Capped: a dialog nobody dismisses must not leave this waiting for the life of the process,
	// and a support prompt is the one thing in here that is fine to drop.
	private async void ShowSupportOfferWhenIdleAsync()
	{
		try
		{
			IntPtr mine = new System.Windows.Interop.WindowInteropHelper(this).Handle;
			for (int i = 0; i < 600 && OwnWindowIsUp(mine); i++) await Task.Delay(200);
			if (OwnWindowIsUp(mine) || !IsLoaded) return;   // still blocked after two minutes: drop the offer
			if (MessageBox.Show(L("MbSupportAsk"), L("MbSupportTitle"),
				MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes) OpenDonatePage();
		}
		catch (Exception ex) { Log("Support prompt skipped: " + OneLine(ex.Message)); }
		finally { _supportOfferArmed = false; }
	}

	private static bool OwnWindowIsUp(IntPtr mainWindow)
	{
		if (System.Windows.Interop.ComponentDispatcher.IsThreadModal) return true;
		IntPtr active = GetActiveWindow();
		return active != IntPtr.Zero && active != mainWindow;
	}

}
