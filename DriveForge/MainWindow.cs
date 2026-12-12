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

public partial class MainWindow : Window, IComponentConnector
{
	private const uint DddRawTargetPath = 1;

	private const uint DddRemoveDefinition = 2;

	private const uint DddExactMatchOnRemove = 4;

	private const uint ProcessSuspendResume = 0x0800;

	private const uint TokenAdjustPrivileges = 0x0020;

	private const uint TokenQuery = 0x0008;

	private const uint SePrivilegeEnabled = 0x00000002;

	private const uint GenericRead = 0x80000000;

	private const uint GenericWrite = 0x40000000;

	private const uint FileAttributeNormal = 0x00000080;

	private const uint FileFlagBackupSemantics = 0x02000000;

	private const uint FileFlagOpenReparsePoint = 0x00200000;

	private const uint FileFlagSequentialScan = 0x08000000;

	private const uint FsctlGetReparsePoint = 0x000900A8;

	private const uint FsctlSetReparsePoint = 0x000900A4;

	private const int MaxReparseBuffer = 16 * 1024;

	private const int ModeInstallFromImage = 0;

	private const int ModeCloneCurrentWindows = 2;

	private const int ModeRestoreSavedClone = 1;

	private const int ModeExperimentalNtfsFullRootUsbClone = 2;

	private const int ModeCloneInternal = 3;

	private const int ModeBackupImage = 4;

	private const int ModeWriteIsoImage = 5;

	private const int ToolHealth = 0;

	private const int ToolSpeed = 1;

	private const int ToolSmart = 2;

	private const int ToolScan = 3;

	private const int ToolRepair = 4;

	private const int ToolKit = 5;

	private readonly List<DiskItem> disks = new List<DiskItem>();

	private readonly Dictionary<int, SpeedResult> speedResults = new Dictionary<int, SpeedResult>();
	// Windows RECYCLES disk numbers when a removable drive is unplugged and another is inserted, so a number-keyed speed
	// cache would hand the fast drive's measured MB/s — and its green "good for Windows To Go" verdict — to a slow stick
	// that was never tested, and would even let the pre-flight skip measuring it. Remember which physical drive each
	// cached result belongs to and drop it when the number starts pointing somewhere else.
	private readonly Dictionary<int, string> speedResultIdentity = new Dictionary<int, string>();
	private static string DiskIdentityKey(DiskItem d)
	{
		string serialText = (d.Serial ?? "").Trim();
		return (serialText.Length > 0 ? serialText : (d.FriendlyName ?? "?")) + "|" + d.Size;
	}

	// The EXTRA drives the duplicator will write, beyond the one selected in DiskBox, keyed by device path
	// (see DupKey). Held here rather than on the rows so a rescan - the device-change debounce fires one every
	// 900 ms while a hub enumerates - rebuilds the list without losing what the user ticked.
	private readonly HashSet<string> _dupSelected = new(StringComparer.OrdinalIgnoreCase);
	private readonly System.Collections.ObjectModel.ObservableCollection<DupTarget> _dupTargets = new();
	private bool _dupRebuilding;

	private string? sourcePath;

	private string? bitLockerRecoveryFolder;

	private string bitLockerPassword = "";

	private string localAccountName = "";
	private string localAccountPassword = "";

	// True while BitLocker is still encrypting at the end of an operation — used to avoid telling the user
	// the drive is "safe to remove" mid-encryption.
	private bool bitLockerEncrypting = false;

	// True when launched by Task Scheduler for an unattended clone — suppresses all dialogs.
	private bool headlessRun = false;

	private bool isBusy;

	private volatile bool stopRequested; // polled in worker-thread hot loops; volatile so Stop is always observed

	private volatile bool isPaused; // polled in worker-thread hot loops; volatile so Pause is always observed

	/// <summary>
	/// Blocks a worker thread for as long as the user has the operation paused. Returns false when Stop was pressed
	/// (so callers can use it in place of a bare <c>if (stopRequested)</c> check).
	/// </summary>
	/// <remarks>
	/// Pause is implemented by SUSPENDING the child process tree, which does nothing for engines that run inside
	/// DriveForge itself. The raw NTFS clone is one of those and is the DEFAULT clone engine, so pressing Pause set
	/// the flag, stopped the stopwatch, relabelled the button "Resume" and wrote "Operation paused." to the log
	/// while the copy carried on writing to the disk at full speed — and the stopped stopwatch then corrupted the
	/// ETA for the rest of the run. The engine's existing stop checks are the natural place to also honour a pause.
	/// </remarks>
	private bool WaitWhilePaused()
	{
		while (isPaused && !stopRequested) Thread.Sleep(150);
		return !stopRequested;
	}

	private bool internalOperationStopped;

	// Set true by an image/restore operation when a PRE-WRITE safety gate (target-health warning declined, or the
	// identity re-verify detecting a changed/renumbered disk) aborts before anything is written. The shared success
	// tail checks it so it never falsely reports "finished successfully" / ejects a drive that was never touched.
	private bool operationAbortedBeforeWrite;

	// Set true when the user asked for BitLocker but encryption did not actually start. The caller keeps the created
	// drive but reports it as NOT encrypted (a warning) instead of a silent success, so the user is never handed an
	// unencrypted stick they believe is protected.
	private bool bitLockerFailedThisRun;

	// Reentry guard for StartButton_Click: set synchronously before its async pre-write phase (during which isBusy is
	// still false) so a double-click cannot launch two concurrent destructive operations on the same disk.
	private bool _startInProgress;
	// Synchronous reentrancy guard for the destructive TOOL handlers (Partition / Format / Wipe): each sets isBusy only
	// AFTER its pre-SetBusy confirm + identity-verify awaits (which spawn a slow powershell.exe with no modal up), so
	// during that ~1-2s window a second click on any of these always-enabled tool buttons would slip past the isBusy
	// check and start a concurrent diskpart op on the same disk. This flag is set SYNCHRONOUSLY at entry to close it,
	// mirroring _startInProgress for StartButton_Click.
	private bool _toolOpStarting;

	private int selectedDriveTool = ToolHealth;

	private Process? activeProcess;

	private readonly Stopwatch operationStopwatch = new Stopwatch();

	private readonly DispatcherTimer operationTimer;

	private double progressTotalGiB;

	// Raw bytes written by worker threads (Volatile for safe cross-thread reads from UI thread).
	// Stored as long (not double) because Volatile.Read/Write only supports blittable types on all platforms.
	// UI thread converts to GiB on read: Volatile.Read(ref _progressDoneBytes) / 1073741824.0
	private long _progressDoneBytes;

	// When true, the live-output parser must NOT drive the bar or byte counter. Used during the streaming
	// capture|apply clone, where two wimlib processes interleave their progress lines on one stdout (which made
	// the bar bounce 40%↔19% and the GiB counter stick). The partition-used-space poller is the single source then.
	private volatile bool _suppressLineProgress;

	// When true (e.g. secure wipe), the bar shows the TRUE 0–100% fraction of bytes done, not the 40–82%
	// "data copy" band used by clone/install.
	private volatile bool _progressFullRange;

	// When true the operation's total is FIXED (e.g. a full-disk deep scan): disables the clone-only "inflate the
	// total when near completion" heuristic so the bar/ETA run smoothly to 100% instead of stalling near 97%.
	private volatile bool _progressFixedTotal;

	// Convenience property for UI thread reads — always use this instead of direct field access
	private double progressDoneGiB
	{
		get => Volatile.Read(ref _progressDoneBytes) / 1073741824.0;
		set => Volatile.Write(ref _progressDoneBytes, (long)(value * 1073741824.0));
	}

	private double progressSpeedMb;

	// Suppresses the "Remaining" estimate for a single UpdateProgressStats call. Set it when the call is rendering
	// the FINAL state of an operation that has already ended: a countdown computed there is not a prediction, it is
	// a number that will sit on screen forever without ever counting down. Cleared again in SetBusy(busy: true) so a
	// throw between set and clear cannot silence the ETA for every later operation.
	private bool _progressNoEta;

	// False once any operation has written the stats row. ApplyLanguage re-localizes that row only while it is
	// still the untouched XAML default: doing it on `!isBusy` instead wiped the end-of-run line that SurfaceTest_Click
	// deliberately restores after a Stop, and skipped the refresh during a background disk rescan.
	private bool _progressRowIsXamlDefault = true;

	// Previous-tick GiB value — used to compute per-second instant speed instead of average-from-start
	private double progressPrevGiB;

	// Sliding-window speed samples: each entry is (timestamp, cumulativeGiB) pushed every timer tick.
	// Speed is derived from the oldest surviving sample in the window, giving a stable 30-second average
	// that reacts to real speed changes (e.g. USB throttling) without EWA lag.
	private readonly Queue<(DateTime Time, double GiB)> _speedWindow = new Queue<(DateTime Time, double GiB)>();
	private const int SpeedWindowSeconds = 30;

	private DateTime lastProcessOutputUtc = DateTime.MinValue;

	private DateTime lastHeartbeatLogUtc = DateTime.MinValue;

	public MainWindow()
	{
		InitializeComponent();
		operationTimer = new DispatcherTimer
		{
			Interval = TimeSpan.FromSeconds(1.0)
		};
		operationTimer.Tick += delegate
		{
			UpdateProgressStats();
			UpdateLongRunningHeartbeat();
		};
	}

	private async void Window_Loaded(object sender, RoutedEventArgs e)
	{
		InitializeUiCustomization();
		UpdateAdminStatus();
		SetupDeviceChangeAutoRefresh();   // rescan the disk list automatically when a drive is plugged in / removed
		_ = Task.Run(SweepStrandedWipeFiles); // reclaim fill files a crash/kill left behind during a previous wipe
		_ = RecoverStrandedTestBootDiskAsync(); // re-online a disk a crash/kill left offline during a previous Test-boot
		_ = RecoverStrandedImageWriteDiskAsync(); // ...and one a crash/kill left offline during a previous image write
		ModeBox.Items.Clear();
		ModeBox.Items.Add("Create Windows USB (ISO / WIM / ESD)");
		ModeBox.Items.Add("Advanced: restore full disk image");
		ModeBox.Items.Add("Clone This PC → portable USB / external drive");
		ModeBox.Items.Add("Clone This PC → internal disk (normal Windows install)");
		ModeBox.Items.Add("Back up this PC to an image file (.wim)");
		ModeBox.Items.Add("Create bootable USB from an ISO image (Linux / other)");
		// Open on "Create Windows USB": it is the first task in the sidebar, the one most people arrive for, and the
		// only one that touches nothing until a file is chosen. Landing on a clone task instead put a destructive
		// operation - "the selected disk will be formatted" - under the cursor before the user had asked for it.
		// A user who prefers otherwise has Settings -> remember the last task, which overrides this below.
		ModeBox.SelectedIndex = ModeInstallFromImage;
		ShowWorkflowView();
		HighlightNav(NavCreate);
		// Rescue mode: when booted from a WinPE USB there is no running Windows to clone/back up, so hide those
		// tasks and land on Drive tools.
		if (IsRunningInWinPE())
		{
			AppSubtitleText.Text = L("AppSubWinPE");
			NavClonePortable.Visibility = Visibility.Collapsed;
			NavCloneInternal.Visibility = Visibility.Collapsed;
			NavExportVhdx.Visibility = Visibility.Collapsed;   // no running Windows to export under WinPE (would snapshot the X: RAM disk)
			NavBackup.Visibility = Visibility.Collapsed;
			ShowDiagnosticsView();
			HighlightNav(NavTools);
		}
		Log("Program started. Recommended mode uses DISM image apply. Clone mode uses VSS snapshot + native-boot VHDX.");
		LoadUserSettings();
		await RefreshDisksAsync();
		UpdateDriveVerdict();
		UpdateStartReadiness();
		// Scheduled / unattended clone: launched by a Task Scheduler job with --auto-clone arguments.
		if (TryGetAutoCloneRequest(out DiskItem? autoDisk, out bool autoInternal))
		{
			if (autoDisk != null)
			{
				await RunHeadlessCloneAsync(autoDisk, autoInternal);
			}
			else
			{
				// Target drive not connected at the scheduled time — log and exit instead of leaving a window open.
				SaveLogToDesktop();
				Application.Current.Shutdown();
			}
			return;
		}
		if (isFirstRun)
		{
			HelpButton_Click(this, new RoutedEventArgs());
		}
		await OfferScheduledCloneManualRunAsync();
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
			Application.Current.Shutdown();
		}
	}

	private void Window_DragOver(object sender, DragEventArgs e)
	{
		e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
		e.Handled = true;
	}

	private async void Window_Drop(object sender, DragEventArgs e)
	{
		if (isBusy || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
		var files = e.Data.GetData(DataFormats.FileDrop) as string[];
		string? file = files?.FirstOrDefault(f =>
		{
			string ext = Path.GetExtension(f).ToLowerInvariant();
			// Raw disk images (.img/.bin/.raw/.dd) belong here too: the write-image task copies bytes straight to
			// the drive and has never cared what the container is. Without them, dropping the very file the task
			// is for was silently ignored.
			return ext is ".iso" or ".wim" or ".esd" or ".ffu" or ".vhdx" or ".vhd"
				or ".img" or ".bin" or ".raw" or ".dd";
		});
		if (file == null)
		{
			Log("Dropped item ignored — drop a Windows .iso / .wim / .esd (or .ffu), or a raw disk image (.img / .bin / .raw / .dd).");
			return;
		}
		// Switch to a matching mode automatically.
		string dropped = Path.GetExtension(file).ToLowerInvariant();
		if (dropped is ".ffu" or ".vhdx" or ".vhd")
			ModeBox.SelectedIndex = ModeRestoreSavedClone;
		// A raw image can only be written raw — there is no install/clone path for it, so send it to the task
		// that can actually use it rather than leaving it on whatever was selected.
		else if (dropped is ".img" or ".bin" or ".raw" or ".dd")
			ModeBox.SelectedIndex = ModeWriteIsoImage;
		else if (ModeBox.SelectedIndex == ModeCloneCurrentWindows)
			ModeBox.SelectedIndex = ModeInstallFromImage;
		sourcePath = file;
		SourcePathBox.Text = file;
		Log("Source set by drag & drop: " + file);
		UpdateStartReadiness();
		if (ModeBox.SelectedIndex == ModeInstallFromImage)
		{
			await LoadEditionsAsync(file);
		}
	}

	// Plays a sound and flashes the taskbar when a long operation finishes, so the user can step away.
	private void NotifyOperationDone(bool success)
	{
		// A Stop is neither ending, and this took a bool to answer two different questions: which
		// sound, and whether a task finished well enough to ask the person for support. Measured: the
		// two write flows pass false on a Stop, so pressing the button a person pressed on purpose
		// plays the Windows ERROR sound (the box is ticked out of the factory); five other flows pass
		// !stopRequested, so a stopped wipe plays the SUCCESS chime and is then followed by a request
		// for support for a task that was cancelled. Both wrong, in opposite directions, from the same
		// missing third state.
		//
		// Read here rather than added to every call site: every caller is the tail of an operation, and
		// the flag still says what the person asked for - the flows that publish a verdict clear it
		// after, not before. One place, and all thirty call sites become honest at once - five of them
		// had worked this out for themselves and twenty-five had not.
		bool stopped = stopRequested;
		if (SoundOnFinishCheck?.IsChecked == true && !stopped)
			try { (success ? System.Media.SystemSounds.Asterisk : System.Media.SystemSounds.Hand).Play(); } catch { }
		if (FlashOnFinishCheck?.IsChecked == true)
		{
			try
			{
				if (!IsActive)
				{
					var helper = new System.Windows.Interop.WindowInteropHelper(this);
					var fw = new FLASHWINFO
					{
						cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
						hwnd = helper.Handle,
						dwFlags = 0x3 /*FLASHW_ALL*/ | 0x4 /*FLASHW_TIMERNOFG*/,
						uCount = uint.MaxValue,
						dwTimeout = 0
					};
					FlashWindowEx(ref fw);
				}
			}
			catch { }
		}
		// Offer the support prompt after EVERY completed task (not just Create-USB). MaybeOfferDonation()
		// itself respects the Settings toggle and the "1st + every 5th" throttle, and skips headless runs.
		if (success && !stopped) MaybeOfferDonation();
	}

	// Outcome of the optional driver-inject + debloat steps, surfaced in the completion dialog so the user can
	// verify they actually ran. _lastDriversAdded: -2 not requested, -1 failed, 0 none found, >0 packages added.
	private int _lastDriversAdded = -2;
	private bool _lastDebloatApplied = false;

	// Options the confirmation listed and the run then dropped. The option is named in the last dialog before
	// the disk is erased, and the run can drop it afterwards - which it recorded in the log and nowhere the
	// user would look. Same treatment as _lastDriversAdded and _hiveEditsSkipped: carry the answer out to the
	// completion dialog, so an option that was promised is always accounted for.
	//
	// This was a single bool for a single flow. The CLONE announces four options and can withdraw three of
	// them - the data partition for the same lack of space, the extra data partitions to the clone layout's
	// four-primary limit, and the content verification whenever the Microsoft engine runs - and it had neither
	// the flag nor the call, so all three went to the log alone while the dialog reported a clean success.
	// A list, like _hiveEditsSkipped next door, because the reason differs per option: each entry is a
	// finished translated sentence, not a key.
	private readonly List<string> _promisesWithheld = new List<string>();

	// The one way to record it. Everything the run drops goes through here, so the dialog below needs to ask
	// one question, and the log keeps its own copy for the report.
	private void NotePromiseWithheld(string sentence)
	{
		if (!_promisesWithheld.Contains(sentence)) _promisesWithheld.Add(sentence);
		Log("Promised option withheld: " + OneLine(sentence));
	}

	// Why an offline hive can refuse to open, in one sentence, for logs and reports (English, like every
	// other Log() line). reg.exe reports the refusal as "The filename or extension is too long", which is
	// true of nothing here and sends people looking at their paths; measured on a machine with Bitdefender,
	// where EVERY reg load fails that way - including one of a hive reg save had just written.
	private const string HiveBlockedReason = "This PC refuses to mount an offline registry hive; that is almost always a security suite (antivirus) blocking it, not a problem with the image.";

	// The offline-registry steps that could not run in THIS operation, so the completion message can name
	// what is missing instead of claiming a fully configured drive. Cleared per operation in ConfirmOperationSummary.
	private readonly List<string> _hiveEditsSkipped = new List<string>();

	// reg.exe load, as a value instead of an exception.
	//
	// Every caller that uses this is applying OPTIONAL tuning to an image that is already written, and it runs
	// BEFORE bcdboot - so letting the refusal propagate ended the whole build at 86% and left a drive carrying a
	// full Windows and no boot files at all. A drive that boots without the portable flags beats a drive that
	// does not boot. The clone's own registry preparation deliberately does NOT use this: there the settings are
	// load-bearing and its caller treats a failure as a gate.
	private async Task<bool> TryLoadRegistryHiveAsync(string hiveRoot, string hiveFile, string what)
	{
		try
		{
			await RunProcessAsync("reg.exe", "load " + QuoteArgument(hiveRoot) + " " + QuoteArgument(hiveFile));
			return true;
		}
		catch (Exception ex)
		{
			if (!_hiveEditsSkipped.Contains(what)) _hiveEditsSkipped.Add(what);
			Log("Could not open the offline registry in " + hiveFile + ": " + OneLine(ex.Message));
			Log("Skipped: " + what + ". " + HiveBlockedReason);
			return false;
		}
	}

	private static string OneLine(string s) => (s ?? "").Replace("\r\n", " ").Replace("\n", " ").Trim();

	// Named in the completion dialog when some offline-registry tuning had to be skipped, so "finished" never
	// stands alone over a drive that is missing settings the user ticked.
	// Options that were listed in the confirmation and then not carried out say so, next to the drivers
	// and hive-edit answers in the same dialog.
	private string BuildWithheldPromiseSummary() =>
		_promisesWithheld.Count == 0 ? "" : "\n\n" + string.Join("\n\n", _promisesWithheld);

	// Is there room after Windows for the optional data partition, and if not, has the person been told?
	// Both the fresh install and the clone size it from what is left over and both drop it under the same
	// 8 GB floor - two copies of one rule, and the answer to the person had grown in only one of them.
	// The boot slack differs between the two layouts, so that is the caller's to pass; the floor and the
	// refusal are not.
	private bool DataPartitionFitsInLeftover(long usableBytes, long windowsBytes, long bootSlack, out long leftover)
	{
		leftover = usableBytes - windowsBytes - bootSlack;
		if (leftover >= 8L * 1024 * 1024 * 1024) return true;
		NotePromiseWithheld(L("MbDataPartSkipped"));
		return false;
	}

	private string BuildSkippedHiveSummary()
	{
		if (_hiveEditsSkipped.Count == 0) return "";
		return "\n\n" + string.Format(L("HiveBlockedDone"), string.Join(", ", _hiveEditsSkipped));
	}

	// Can this machine mount an offline registry hive at all? Asked BEFORE anything is erased, with a scratch
	// copy of a small key of our own - read-only against the live registry - so the answer reaches the user
	// while the drive is still theirs. Fails OPEN: if the sample cannot even be taken, nothing is claimed.
	private async Task<bool> CanLoadOfflineRegistryAsync()
	{
		string probe = Path.Combine(Path.GetTempPath(), "DriveForge-hive-probe-" + Guid.NewGuid().ToString("N") + ".hiv");
		string root = "HKLM\\DriveForgeHiveProbe" + Guid.NewGuid().ToString("N");
		try
		{
			try
			{
				await RunProcessAsync("reg.exe", "save " + QuoteArgument("HKLM\\SYSTEM\\CurrentControlSet\\Control\\CrashControl") + " " + QuoteArgument(probe) + " /y");
			}
			catch (Exception ex)
			{
				Log("Offline-registry check skipped - could not take a sample hive: " + OneLine(ex.Message));
				return true;
			}
			try
			{
				await RunProcessAsync("reg.exe", "load " + QuoteArgument(root) + " " + QuoteArgument(probe));
			}
			catch (Exception ex)
			{
				Log("Offline-registry check: " + HiveBlockedReason + " (" + OneLine(ex.Message) + ")");
				return false;
			}
			await UnloadRegistryHiveRobustAsync(root);
			return true;
		}
		finally { try { if (File.Exists(probe)) File.Delete(probe); } catch { } }
	}

	// bcdboot reports a failure as an exit code plus sixty lines of BFSVC trace, which buries the one line that
	// matters. Name the signatures worth naming and return "" for anything else, so an unrecognised failure still
	// shows its own output instead of a guess.
	private static string ExplainBcdbootFailure(string output)
	{
		if (string.IsNullOrEmpty(output)) return "";
		// c0000035 is STATUS_OBJECT_NAME_COLLISION, raised while bcdboot mounts the new boot store as a registry
		// hive. Measured on a machine where every hive mount is refused: `reg load` fails there too (as its own
		// misleading "the filename or extension is too long"), and bcdboot fails identically against a brand-new,
		// freshly formatted partition - so it is the machine, not the drive and not the image.
		if (output.Contains("c0000035", StringComparison.OrdinalIgnoreCase)
			&& (output.Contains("system store", StringComparison.OrdinalIgnoreCase)
				|| output.Contains("BcdOpenStore", StringComparison.OrdinalIgnoreCase)))
			return L("BcdStoreCollision");
		return "";
	}

	// Every flow that makes a drive bootable ends here. Sharing this is not tidiness: bcdboot's failure is an exit
	// code plus sixty lines of BFSVC trace, and only the Windows-To-Go path ever translated it - so a restore, the
	// flow someone reaches for standing in front of a dead PC, answered the one failure this machine actually
	// produces with "bcdboot.exe exited with code 1". Same failure, same sentence, wherever it happens.
	// firmware is ALL for anything that must boot a real PC (BIOS bootmgr + UEFI), UEFI for a VHDX, which only ever
	// starts on a virtual machine's UEFI firmware.
	private async Task<string> RunBcdbootAsync(string windowsFolder, char bootLetter, string firmware = "ALL")
	{
		ProcessResult bootFiles = await RunProcessInternalAsync("bcdboot.exe",
			QuoteArgument(windowsFolder) + $" /s {bootLetter}: /f {firmware} /v");
		if (bootFiles.ExitCode == 0) return bootFiles.Output;
		// Fatal - a drive carrying a full Windows and no boot record starts nothing - but say so in words, and keep
		// only the lines that carry the failure. The whole trace is in the log either way.
		string why = ExplainBcdbootFailure(bootFiles.Output);
		string detail = string.Join(Environment.NewLine, bootFiles.Output
			.Split('\n').Select(line => line.Trim())
			.Where(line => line.Contains("Error", StringComparison.OrdinalIgnoreCase)).Distinct().Take(4));
		throw new InvalidOperationException(L("BcdbootFailed")
			+ (why.Length > 0 ? Environment.NewLine + Environment.NewLine + why : "")
			+ Environment.NewLine + Environment.NewLine + $"bcdboot.exe exited with code {bootFiles.ExitCode}."
			+ (detail.Length > 0 ? Environment.NewLine + detail : ""));
	}

	private string BuildDriverDebloatSummary()
	{
		string s = "";
		if (_lastDriversAdded > 0) s += "\n\n" + string.Format(L("MbDriversAdded"), _lastDriversAdded);
		else if (_lastDriversAdded == 0 || _lastDriversAdded == -1) s += "\n\n" + L("MbDriversNone");
		if (_lastDebloatApplied) s += "\n" + L("MbDebloatApplied");
		return s;
	}

	// Rough estimate of how long the write will take, from the data size and the drive's measured speed.
	//
	// Both inputs are weaker than the sentence that quotes them, in opposite ways, and the two used to come
	// out identical. The speed test writes 80 MB; dividing a 20 GB clone by that figure assumes the drive
	// holds its opening speed for two hundred and fifty times as long, which is exactly what a flash drive
	// with a write cache does not do - a stick that opens at 180 MB/s and settles at 12 quotes two minutes
	// for half an hour of work. And with no measurement at all the 60 below is a guess, which read as
	// confidently as a measurement. The number stays; what is said about it now matches where it came
	// from. (MbConfirmSummary's old "(depends on the drive)" went with this: it implied the drive had been
	// consulted, when the uncertainty is whether the drive can keep it up.)
	private string EstimateOperationTime(DiskItem disk, long bytes)
	{
		double mbps = 0;
		if (speedResults.TryGetValue(disk.Number, out SpeedResult? sr) && sr.SequentialWriteMb > 1)
			mbps = sr.SequentialWriteMb;
		bool measured = mbps > 1;
		if (mbps <= 1) mbps = 60; // conservative default when no speed test yet
		double minutes = (bytes / 1024.0 / 1024.0) / mbps / 60.0 * 1.25; // +25% for overhead/verification
		string howLong = minutes < 1 ? L("EstMinute")
			: minutes < 90 ? string.Format(L("EstMinutes"), Math.Ceiling(minutes))
			: string.Format(L("EstHours"), Math.Round(minutes / 60.0, 1));
		return howLong + L(measured ? "EstFromBurst" : "EstNoTest");
	}

	// An option the person cannot SEE was not offered, so it must not be applied — and must not be announced
	// either.
	//
	// These two checkboxes are visible and enabled only for the fresh ISO install, and they are the ONLY two
	// options in the app read by flows that cannot show them. Measured: of twelve conditionally-visible
	// option checkboxes, every other one is read only where its own task displays it; these two are read by
	// the portable clone, both restores, and the VHDX export. The export is the starkest — its panel
	// collapses the whole left column — so the bypasses that reach the produced image are whatever was last
	// ticked on ANOTHER screen, possibly in an earlier session, because the setting is saved and restored.
	//
	// The repair is not a new idea here; it is written four lines into ConfirmOperationSummary below, for the
	// three options underneath these two: "Visibility is the honest test: it is exactly 'could the user see
	// and tick this for what they are about to do'." These two were left on `!isClone`, which answers for the
	// clone and not for a restore or an export. EjectWhenDoneCheck and BitLockerCheck carry the same lesson
	// in their own comments.
	//
	// IsVisible, not Visibility: it is false when ANY ancestor is collapsed, which is what the panel views
	// (Export, Download, Multi-boot, Recover, Clean) do — and those switch the view without touching ModeBox
	// at all, so a reset hung off a mode change would never fire for them.
	private static bool Offered(System.Windows.Controls.CheckBox? box) =>
		box?.IsVisible == true && box.IsChecked == true;

	private bool BypassRequirementsWanted => Offered(BypassRequirementsCheck);

	private bool BypassAccountWanted => Offered(BypassAccountCheck);

	// One clear "here is what will happen" confirmation instead of several pop-ups.
	private async Task<bool> ConfirmOperationSummary(DiskItem disk)
	{
		_hiveEditsSkipped.Clear();   // one operation's worth: this runs exactly once, before each Create / Clone / Restore
		// Same reason, same place. These are reset inside CreateWindowsToGoFromImageAsync only, but the completion
		// dialog that reads them is the shared success tail for the RESTORE paths too - so restoring an image in
		// the same session as an earlier USB build announced "Drivers from this PC: 12 package(s) added" about a
		// run that injected nothing. -2 is the "not requested" sentinel.
		_lastDriversAdded = -2; _lastDebloatApplied = false; _promisesWithheld.Clear();
		bool isClone = ModeBox.SelectedIndex == ModeCloneCurrentWindows || IsExperimentalNtfsMode(ModeBox.SelectedIndex);
		bool isFfu = ModeBox.SelectedIndex == ModeRestoreSavedClone;
		// x3 approximates an LZX archive's uncompressed content, which is right for a .wim/.esd/.ffu and wrong
		// for a VHD/VHDX - see ImageFileSizeIsItsProvisionedSize.
		long bytes = isClone ? GetCurrentWindowsUsedBytes()
			: (!string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath)
				? new FileInfo(sourcePath).Length * (ImageFileSizeIsItsProvisionedSize(sourcePath) ? 1 : 3)
				: 30L * 1024 * 1024 * 1024);

		// Show what is currently ON the target disk so the user can be 100% sure they picked the right one.
		string contents = await GetDiskContentsAsync(disk.Number);

		// Every option asks Offered(...) — "could the person see and tick this for what they are about to
		// do" — which is the test the comment below this block already prescribed, now applied to all of
		// them instead of three. Both of these were MISSING from the summary while doing exactly what they
		// say: a run with them ticked removed apps from the image and injected six driver packages, and the
		// last review before the disk was erased listed neither. The checkbox labels are already translated,
		// and repeating the words the user actually ticked reads better here than a paraphrase.
		//
		// What the five hand-written mode conditions hid, found by making them all one test:
		//   - DataPartitionCheck had NO condition, so a restore listed "create an extra data partition";
		//   - the two bypasses used `!isClone`, which answers for the clone and not for a restore or export;
		//   - VerifyContentCheck is read only by the clone and CompactImageCheck only by the ISO install,
		//     yet OptionsSection shows both to both — so each sat on a screen where nothing read it, and
		//     only this list's mode guard kept it from being announced there. They have their own
		//     Visibility now, beside UseDismEngineCheck's, and the guard is no longer load-bearing.
		var opts = new List<string>();
		if (Offered(BitLockerCheck)) opts.Add(L("CoOptBitLocker"));
		if (Offered(BypassAccountCheck)) opts.Add(L("CoOptLocalAcct"));
		if (Offered(BypassRequirementsCheck)) opts.Add(L("CoOptBypassReq"));
		if (Offered(DebloatCheck)) opts.Add(L("DebloatCheck"));
		if (Offered(AddAllDriversCheck)) opts.Add(L("AddAllDriversCheck"));
		else if (Offered(AddNetworkDriversCheck)) opts.Add(L("AddNetworkDriversCheck"));
		if (ModeBox.SelectedIndex == ModeCloneInternal) opts.Add(L("CoOptWholeDisk"));
		else if (Offered(CloneOtherPartitionsCheck)) opts.Add(L("CoOptOtherParts"));
		else if (Offered(DataPartitionCheck)) opts.Add(L("CoOptDataPart"));
		if (Offered(VerifyContentCheck)) opts.Add(L("CoOptVerify"));
		if (Offered(CompactImageCheck)) opts.Add(L("CoOptCompact"));

		// One composite key per confirmation, like MbFormatConfirm and MbWipeConfirm next door: the moving parts
		// are placeholders so a translator sees the whole sentence. This dialog gates Clone, Create USB and
		// Restore - the three flows that erase the disk - and it was the last of them still speaking only English.
		string action = isClone ? L("CoActClone") : isFfu ? L("CoActRestore") : L("CoActCreate");
		string options = opts.Count > 0 ? string.Format(L("CoOptions"), string.Join(", ", opts)) : L("CoOptionsNone");
		string slow = (NeedsStrongPerformanceWarning(disk) && ModeBox.SelectedIndex != ModeCloneInternal) ? L("CoSlowNote") : "";
		string body = string.Format(L("MbConfirmSummary"), action, string.Format(L("DkRow"), disk.Number),
			disk.FriendlyName, FormatBytes(disk.Size), contents, options, EstimateOperationTime(disk, bytes), slow);

		// Everything that personalises an image after it is written - the portable-Windows flags, the Windows 11
		// requirement bypass, the local-account bypass, debloat, and the clone's whole registry preparation - is an
		// edit to a registry hive mounted from the target. A security suite can refuse that machine-wide, and
		// finding out at 80-86%, with the drive already erased, helps nobody. Ask now, while it is still theirs.
		if (!await CanLoadOfflineRegistryAsync()) body += "\n\n" + L("HiveBlockedWarn");

		// Same lesson, different feature. BitLocker is turned on at 96%, so a Windows Home owner could tick the box,
		// wait out an hour of cloning, and only then be told that manage-bde refused with 0x8031005A - the one thing
		// they asked for being the one thing their edition cannot do. Say it here, before anything is erased.
		// Offered(...) here too: warning that this Windows edition cannot turn BitLocker on is noise when
		// BitLocker was not on offer for this task in the first place. BitLockerCheck is also CLEARED when it
		// cannot apply, which made a bare read honest — but one shape for every option beats two.
		if (Offered(BitLockerCheck) && !HostEditionCanTurnOnBitLocker()) body += "\n\n" + L("BitLockerEditionWarn");

		if (MessageBox.Show(body, L("CoTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
			return false;
		// Last line of defence: make sure the drive at this number is still the exact one the user reviewed.
		return await VerifyTargetDiskUnchangedAsync(disk);
	}

	// Disks are addressed by number, but Windows can renumber them if a drive is unplugged/replugged between the
	// scan and the write. Re-read the target's identity immediately before erasing it and refuse if it changed.
	// `silent` is for a queue: with several targets the refusal belongs in that drive's row of the report, not
	// in a modal that stops every drive behind it. The default keeps all the existing call sites unchanged.
	private async Task<bool> VerifyTargetDiskUnchangedAsync(DiskItem disk, bool silent = false)
	{
		try
		{
			string script =
				"$d = Get-Disk -Number " + disk.Number + " -ErrorAction SilentlyContinue;" +
				"if(-not $d){ 'MISSING'; return };" +
				"[pscustomobject]@{ Size=[int64]$d.Size; Serial=$d.SerialNumber; Name=$d.FriendlyName; Path=$d.Path } | ConvertTo-Json -Compress";
			string raw = await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(script));
			if (string.IsNullOrWhiteSpace(raw) || raw.Trim().Equals("MISSING", StringComparison.Ordinal)) return FailTargetDiskChanged(silent); // script prints bare 'MISSING' only when the disk is gone; a FriendlyName containing "MISSING" must not false-trigger
			string outp = ExtractJsonPayload(raw);
			if (string.IsNullOrWhiteSpace(outp)) return FailTargetDiskChanged(silent);
			using JsonDocument doc = JsonDocument.Parse(outp);
			JsonElement root = doc.RootElement;
			long curSize = root.TryGetProperty("Size", out var sz) && sz.ValueKind == JsonValueKind.Number ? sz.GetInt64() : -1L;
			string curSerial = GetJsonString(root, "Serial", "").Trim();
			string curName = GetJsonString(root, "Name", "").Trim();
			string curPath = GetJsonString(root, "Path", "").Trim();
			// Size is the strongest always-present signal; the serial confirms identity when the drive exposes one.
			if (curSize != disk.Size) return FailTargetDiskChanged(silent);
			// The device instance path is checked FIRST and independently of the serial, because it is the only
			// signal that survives the case this whole check exists for: identical drives out of one bulk pack.
			// They report the same size, the same friendly name and often no serial at all, so a stick that browns
			// out and lets a sibling inherit its number passes every other comparison here. Skipped when either
			// side exposes no path, so a bus that reports none keeps exactly today's behaviour.
			if (disk.DevicePath.Length > 0 && curPath.Length > 0
				&& !string.Equals(curPath, disk.DevicePath, StringComparison.OrdinalIgnoreCase))
				return FailTargetDiskChanged(silent);
			if (disk.Serial.Length > 0 && curSerial.Length > 0)
			{
				if (!string.Equals(curSerial, disk.Serial, StringComparison.OrdinalIgnoreCase)) return FailTargetDiskChanged(silent);
			}
			else if (curName.Length > 0 && !string.Equals(curName, (disk.FriendlyName ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
			{
				// No serial to compare — also require the friendly name to match WHEN the disk exposes one, as a weak
				// extra guard against a same-size disk swapped in at the last moment. Skip when no name is exposed
				// (some Storage Spaces / VHD / USB-bridge disks report a null name that the scan substitutes to 'Disk N').
				return FailTargetDiskChanged(silent);
			}
			return true;
		}
		catch
		{
			// If we truly cannot re-verify, fail safe — cancelling is always better than writing to the wrong disk.
			return FailTargetDiskChanged(silent);
		}
	}

	private bool FailTargetDiskChanged(bool silent = false)
	{
		// A Stop pressed WHILE this check is running kills the powershell it is waiting on, and the failure then
		// looks exactly like a swapped drive. Measured on a real run: press Stop 1.3 s after the confirm and the
		// app announced "a different drive may now be in that position" - false, and alarming, when the user is
		// the one who stopped it. The refusal itself is still correct and still fail-safe; only the story was wrong.
		if (stopRequested) { Log("Target disk check interrupted by Stop - nothing was written."); return false; }
		// Headless/scheduled runs have no one to click a dialog — log instead so the run can abort cleanly.
		if (!headlessRun && !silent) MessageBox.Show(L("MbDiskChanged"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Warning);
		else Log("Target disk changed since it was reviewed — refusing to write.");
		return false;
	}

	// Lists the partitions/volumes currently on a disk (letter, label, size, used) for the confirm dialog,
	// so the user can recognise the drive before it is erased. Best-effort; never throws.
	private async Task<string> GetDiskContentsAsync(int diskNumber)
	{
		try
		{
			string script =
				"$p = Get-Partition -DiskNumber " + diskNumber + " -ErrorAction SilentlyContinue;" +
				"if(-not $p){ 'EMPTY'; return };" +
				"$any=$false;" +
				"foreach($x in $p){" +
				" $v = $null; if($x.DriveLetter){ $v = Get-Volume -DriveLetter $x.DriveLetter -ErrorAction SilentlyContinue };" +
				" if($v){ $any=$true;" +
				"  $lbl = if($v.FileSystemLabel){ $v.FileSystemLabel } else { 'No label' };" +
				"  $used = [math]::Round(($v.Size-$v.SizeRemaining)/1GB,1);" +
				"  $tot = [math]::Round($v.Size/1GB,1);" +
				"  '   ' + $x.DriveLetter + \": '\" + $lbl + \"' - \" + $tot + ' GB (' + $used + ' GB used)'" +
				" } elseif($x.Size -gt 64MB){ $any=$true; '   Partition - ' + [math]::Round($x.Size/1GB,1) + ' GB (no drive letter)' }" +
				"};" +
				"if(-not $any){ 'A partition with no readable Windows volume.' }";
			string outp = await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(script));
			outp = outp.Trim();
			if (string.IsNullOrWhiteSpace(outp) || outp == "EMPTY")
				return "   (empty or unformatted — no partitions)";
			return outp;
		}
		catch
		{
			return "   (could not read the drive's contents)";
		}
	}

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
		string trElem = $"\"{exe}\" --auto-clone --diskname=\"{safeName}\" --disksize={disk.Size} --diskserial=\"{disk.Serial}\" --mode={(internalMode ? "internal" : "portable")}";
		var args = new List<string> { "/Create", "/TN", "DriveForge Auto Clone", "/TR", trElem };
		if (freq == MessageBoxResult.Yes) { args.Add("/SC"); args.Add("DAILY"); }
		else { args.Add("/SC"); args.Add("WEEKLY"); args.Add("/D"); args.Add("SUN"); }
		args.Add("/ST"); args.Add("02:00");
		args.Add("/RL"); args.Add("HIGHEST");
		args.Add("/F");
		try
		{
			await RunProcessWithArgumentListAsync("schtasks.exe", args);
			MessageBox.Show(string.Format(L("MbSchedCreated"), disk.FriendlyName, (freq == MessageBoxResult.Yes ? L("MbSchedDaily") : L("MbSchedWeekly"))),
				L("MbSchedTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
		}
		catch (Exception ex)
		{
			ShowError(L("ErrSchedTask"), ex);
		}
	}

	private void HelpButton_Click(object sender, RoutedEventArgs e)
	{
		MessageBox.Show(
			string.Format(L("HelpBody"), AppVersionString()),
			L("HelpTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
	}

	private async void VerifyIsoButton_Click(object sender, RoutedEventArgs e)
	{
		// This handler is visible+enabled during a running ISO write; without this guard it would SetBusy(false) in
		// its finally and disable the live write's Stop/Pause (and re-enable Start) mid-operation.
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
		{
			MessageBox.Show(L("Mb003"), L("DlgIsoChecksum"), MessageBoxButton.OK, MessageBoxImage.Exclamation);
			return;
		}
		string path = sourcePath;
		try
		{
			ShowIsoChecksumDialog(Path.GetFileName(path), await HashFileForChecksumAsync(path));
		}
		catch (OperationCanceledException) { Log("Checksum stopped by user."); }
		catch (Exception ex)
		{
			ShowError(L("ErrChecksum"), ex);
		}
	}

	/// <summary>
	/// The one place the app hashes a file FOR THE USER, so every screen where a file arrives can offer the
	/// check instead of only the screen that happens to own <c>sourcePath</c>.
	///
	/// It was written inside VerifyIsoButton_Click, which is why the Download-an-ISO screen — where a freshly
	/// fetched OS image is exactly what wants checking, and which collapses the panel that button lives in —
	/// had nothing to offer, under a warning that told the user outright there was no checksum check.
	///
	/// Raises and clears the busy state itself, because both callers reach it with nothing else running: the
	/// button guards on isBusy, and the download has already called SetBusy(false) by then. Throws
	/// StoppedException if the person presses Stop, which both callers already handle.
	/// </summary>
	private async Task<string> HashFileForChecksumAsync(string path)
	{
		try
		{
			SetBusy(busy: true, L("BzSha"));
			stopRequested = false; isPaused = false;   // Stop is enabled during hashing; reset the flag so the loop below can honor it
			ProgressBar.Value = 0.0;
			progressTotalGiB = 0.0; progressDoneGiB = 0.0; progressSpeedMb = 0.0; _speedWindow.Clear();
			operationStopwatch.Restart(); operationTimer.Start();
			long total = new FileInfo(path).Length;
			return await Task.Run(() =>
			{
				using var sha = System.Security.Cryptography.SHA256.Create();
				using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
				byte[] buf = new byte[1 << 20];
				long done = 0;
				int read;
				int lastPct = -1;
				while ((read = fs.Read(buf, 0, buf.Length)) > 0)
				{
					if (stopRequested) throw new StoppedException(L("OpStopped"));
					sha.TransformBlock(buf, 0, read, null, 0);
					done += read;
					int pct = total > 0 ? (int)(done * 100 / total) : 0;
					if (pct != lastPct)
					{
						lastPct = pct;
						Dispatcher.BeginInvoke((Action)(() => { ProgressBar.Value = pct; ProgressPercentText.Text = pct + "%"; }));
					}
				}
				sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
				return Convert.ToHexString(sha.Hash ?? Array.Empty<byte>());
			});
		}
		finally
		{
			operationTimer.Stop(); operationStopwatch.Stop();
			SetBusy(busy: false);
			ResetProgressWidgets();   // the stats line too — it was left reading "Progress: 100.0%" beside an empty bar
			StatusText.Text = L("SxReady");
		}
	}

	private void ShowIsoChecksumDialog(string fileName, string sha256)
	{
		var dialog = new Window
		{
			Title = L("DlgIsoChecksum"),
			Width = 600,
			SizeToContent = SizeToContent.Height,
			WindowStartupLocation = WindowStartupLocation.CenterOwner,
			Owner = this,
			ResizeMode = ResizeMode.NoResize,
			Background = (Brush)FindResource("NavyBrush")
		};
		var panel = new StackPanel { Margin = new Thickness(16) };
		panel.Children.Add(new TextBlock { Text = string.Format(L("ChkHashOf"), fileName), Foreground = (Brush)FindResource("TextBrush"), Margin = new Thickness(0, 0, 0, 6) });
		var hashBox = new TextBox { Text = sha256, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, FontFamily = new System.Windows.Media.FontFamily("Consolas"), Margin = new Thickness(0, 0, 0, 10) };
		panel.Children.Add(hashBox);
		panel.Children.Add(new TextBlock { Text = L("ChkCompareHint"), Foreground = (Brush)FindResource("MutedBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) });
		var expectedBox = new TextBox { FontFamily = new System.Windows.Media.FontFamily("Consolas"), Margin = new Thickness(0, 0, 0, 8) };
		panel.Children.Add(expectedBox);
		var resultText = new TextBlock { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
		panel.Children.Add(resultText);
		var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
		var compareBtn = new Button { Content = L("ChkCheckBtn"), Width = 110, Margin = new Thickness(0, 0, 8, 0) };
		var closeBtn = new Button { Content = L("ChkClose"), Width = 90 };
		buttons.Children.Add(compareBtn);
		buttons.Children.Add(closeBtn);
		panel.Children.Add(buttons);
		dialog.Content = panel;
		compareBtn.Click += delegate
		{
			// Extract a BOUNDED 64-hex SHA-256 token: tolerates a full "<hash>  filename" checksum-file line and a
			// "sha256:" prefix, and does NOT match a 32/40/128-hex MD5/SHA-1/SHA-512 (those get a distinct "not a
			// SHA-256" note instead of a scary false "corrupt" verdict on a genuinely good ISO). Old code stripped all
			// whitespace and compared the whole thing, so any pasted filename/prefix/wrong-algo falsely read as no-match.
			var mm = System.Text.RegularExpressions.Regex.Matches(expectedBox.Text ?? "", "(?<![0-9a-fA-F])[0-9a-fA-F]{64}(?![0-9a-fA-F])");
			if (mm.Count == 0)
			{
				resultText.Text = string.IsNullOrWhiteSpace(expectedBox.Text) ? L("ChkPasteFirst") : L("ChkNotSha256");
				resultText.Foreground = (Brush)FindResource("MutedBrush");
				return;
			}
			// Match if ANY 64-hex token equals the file's hash — handles a bare hash, a "<hash>  file" line, AND a whole
			// multi-line SHA256SUMS pasted in (the user's ISO may not be the first entry). Cannot false-match: sha256 is
			// the file's real hash, so a token only matches when a listed hash genuinely equals it.
			bool match = mm.Cast<System.Text.RegularExpressions.Match>().Any(x => string.Equals(x.Value, sha256, StringComparison.OrdinalIgnoreCase));
			resultText.Text = match ? L("ChkMatch") : L("ChkNoMatch");
			resultText.Foreground = new SolidColorBrush(match ? Color.FromRgb(22, 163, 74) : Color.FromRgb(220, 60, 60));
		};
		closeBtn.Click += delegate { dialog.Close(); };
		dialog.ShowDialog();
	}

	private static string AppVersionString()
	{
		try
		{
			var v = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
			return v != null ? $"v{v.Major}.{v.Minor}.{v.Build}" : "";
		}
		catch { return ""; }
	}

	private void Window_Closing(object? sender, CancelEventArgs e)
	{
		// A headless (Task Scheduler) run drives its own shutdown and has no user to answer a prompt — never block it.
		if (headlessRun) return;
		if (isBusy || _cleanBusy || _analyzerBusy)
		{
			MessageBoxResult messageBoxResult = MessageBox.Show(L("Mb004"), "DriveForge", MessageBoxButton.YesNo, MessageBoxImage.Exclamation, MessageBoxResult.No);
			e.Cancel = messageBoxResult != MessageBoxResult.Yes;
			// If the user confirms close, signal the background workers to stop AND kill the running external tool
			// (diskpart/dism/wimlib) before teardown — otherwise it keeps writing to the disk after the app has exited.
			if (!e.Cancel)
			{
				_analyzerStop = true; stopRequested = true; _recoverPaused = false;
				if (activeProcess != null) { try { activeProcess.Kill(entireProcessTree: true); } catch { } }
				// The operation's own finally will never run from here - the Dispatcher is going away - so undo what
				// it had set up on the machine before this window disappears and takes the knowledge with it.
				ReleaseLiveOperationStateOnClose();
			}
		}
		if (!e.Cancel)
		{
			SaveUserSettings();
			// Hygiene: the kernel drops the request when the process dies anyway, but a torn-down window whose
			// operation `finally` never gets to run (the Dispatcher is going away) should not be the only thing
			// standing between this machine and a normal sleep.
			ReleasePowerRequest();
			_sleepBlocked = false;
			// "Clean up all request objects and associated handles before the process exits" — the kernel would
			// reclaim it anyway, but closing it here keeps the documented contract.
			if (_powerRequest != IntPtr.Zero) { try { CloseHandle(_powerRequest); } catch { } _powerRequest = IntPtr.Zero; }
		}
	}

	private static string UserSettingsPath =>
		Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DriveForge", "settings.json");

	private bool isFirstRun = false;

	// Persist the option checkboxes and window placement between runs.
	private void SaveUserSettings()
	{
		try
		{
			var bounds = (WindowState == WindowState.Normal)
				? new Rect(Left, Top, Width, Height)
				: RestoreBounds;
			var settings = new AppSettings
			{
				BypassRequirements = BypassRequirementsCheck.IsChecked == true,
				BypassAccount = BypassAccountCheck.IsChecked == true,
				DataPartition = DataPartitionCheck.IsChecked == true,
				VerifyContent = VerifyContentCheck.IsChecked == true,
				VerifyImageWrite = VerifyImageWriteCheck.IsChecked == true,
				CompactImage = CompactImageCheck.IsChecked == true,
				HasRunBefore = true,
				SoundOnFinish = SoundOnFinishCheck.IsChecked == true,
				FlashOnFinish = FlashOnFinishCheck.IsChecked == true,
				RememberLastTask = RememberTaskCheck.IsChecked == true,
				LastTask = ModeBox.SelectedIndex,
				ShowDonatePrompt = ShowDonatePromptCheck.IsChecked == true,
				SuccessCount = _successCount,
				WinLeft = bounds.Left,
				WinTop = bounds.Top,
				WinWidth = bounds.Width,
				WinHeight = bounds.Height,
				WinMaximized = WindowState == WindowState.Maximized
			};
			Directory.CreateDirectory(Path.GetDirectoryName(UserSettingsPath)!);
			File.WriteAllText(UserSettingsPath, JsonSerializer.Serialize(settings), Encoding.UTF8);
		}
		catch { }
	}

	private void LoadUserSettings()
	{
		try
		{
			if (!File.Exists(UserSettingsPath))
			{
				isFirstRun = true;
				return;
			}
			var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(UserSettingsPath, Encoding.UTF8));
			if (s == null) return;
			BypassRequirementsCheck.IsChecked = s.BypassRequirements;
			BypassAccountCheck.IsChecked = s.BypassAccount;
			DataPartitionCheck.IsChecked = s.DataPartition;
			VerifyContentCheck.IsChecked = s.VerifyContent;
			VerifyImageWriteCheck.IsChecked = s.VerifyImageWrite;
			CompactImageCheck.IsChecked = s.CompactImage;
			SoundOnFinishCheck.IsChecked = s.SoundOnFinish;
			FlashOnFinishCheck.IsChecked = s.FlashOnFinish;
			RememberTaskCheck.IsChecked = s.RememberLastTask;
			ShowDonatePromptCheck.IsChecked = s.ShowDonatePrompt;
			_successCount = s.SuccessCount;
			// Restore the last task only if the user opted in and the saved index is valid.
			if (s.RememberLastTask && s.LastTask >= 0 && s.LastTask < ModeBox.Items.Count)
				ModeBox.SelectedIndex = s.LastTask;
			isFirstRun = !s.HasRunBefore;
			// Restore window placement if it was saved and is on-screen.
			if (!double.IsNaN(s.WinWidth) && s.WinWidth > 200 && !double.IsNaN(s.WinHeight) && s.WinHeight > 200)
			{
				double vw = SystemParameters.VirtualScreenWidth, vh = SystemParameters.VirtualScreenHeight;
				if (!double.IsNaN(s.WinLeft) && !double.IsNaN(s.WinTop) && s.WinLeft > -50 && s.WinTop > -50 && s.WinLeft < vw - 100 && s.WinTop < vh - 100)
				{
					WindowStartupLocation = WindowStartupLocation.Manual;
					Left = s.WinLeft; Top = s.WinTop;
				}
				Width = s.WinWidth; Height = s.WinHeight;
			}
			WindowState = s.WinMaximized ? WindowState.Maximized : WindowState.Normal;
		}
		catch { }
	}

	private void UpdateAdminStatus()
	{
		bool flag = IsAdministrator();
		AdminDot.Fill = new SolidColorBrush(flag ? Color.FromRgb(22, 163, 74) : Color.FromRgb(220, 38, 38));
		AdminStatusText.Text = L(flag ? "AdminActive" : "AdminRequired");
	}

	// ---------- Auto-refresh the disk list on USB plug/unplug (WM_DEVICECHANGE) ----------
	private const int WM_DEVICECHANGE = 0x0219;
	private const int WM_POWERBROADCAST = 0x0218;         // resume notifications — a suspend can drop a held power request
	private const int PBT_APMRESUMESUSPEND = 0x0007;
	private const int PBT_APMRESUMEAUTOMATIC = 0x0012;
	private const int DBT_DEVICEARRIVAL = 0x8000;         // a device or piece of media has been inserted
	private const int DBT_DEVICEREMOVECOMPLETE = 0x8004;  // a device or piece of media has been removed
	private System.Windows.Threading.DispatcherTimer? _deviceChangeDebounce;

	// Hooks the window message loop so the disk list refreshes itself when a drive is connected or removed,
	// instead of the user having to click Refresh. Best-effort: if the hook fails, the manual button still works.
	private void SetupDeviceChangeAutoRefresh()
	{
		try
		{
			IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
			System.Windows.Interop.HwndSource.FromHwnd(hwnd)?.AddHook(DeviceChangeWndProc);
		}
		catch { /* non-fatal — the Refresh button remains available */ }
	}

	private IntPtr DeviceChangeWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
	{
		if (msg == WM_DEVICECHANGE)
		{
			int evt = wParam.ToInt32();
			if (evt == DBT_DEVICEARRIVAL || evt == DBT_DEVICEREMOVECOMPLETE)
				ScheduleDiskAutoRefresh();
		}
		else if (msg == WM_POWERBROADCAST)
		{
			// Coming back from a suspend can drop a held power request (this is why PowerToys' Awake re-applies it on
			// resume). If an operation somehow survived, re-take the request rather than silently running unprotected.
			//
			// RELEASE FIRST. The kernel REFCOUNTS PowerSetRequest per handle per type, so simply zeroing our own
			// bookkeeping and setting again would leave the count at 2 while teardown only ever decrements once —
			// stranding a request for the life of the process, i.e. a PC that never idle-sleeps again. That is the
			// exact opposite of what this feature is for. PowerClearRequest against a request Windows already
			// cancelled just returns false, which is harmless.
			// Only genuine RESUME events belong here: an AC<->battery change (PBT_APMPOWERSTATUSCHANGE) is not a
			// resume and does not disturb the request, so re-asserting on it was pure risk for no benefit.
			int evt = wParam.ToInt32();
			// Gate on the busy flags, NOT on _sleepBlocked: the single most useful thing this branch can do is leave
			// evidence that the machine suspended mid-operation, and that must be recorded even when the request was
			// never held (an admin override neutralises the request at policy level while PowerSetRequest still
			// returns true — exactly the case where a PC sleeps anyway and nothing else would say so).
			if (evt == PBT_APMRESUMEAUTOMATIC || evt == PBT_APMRESUMESUSPEND)
			{
				// Log on the FIRST event only: Windows sends PBT_APMRESUMEAUTOMATIC and then, if it sees user
				// activity, PBT_APMRESUMESUSPEND — so logging on both printed one wake as two suspends, in the one
				// place this is meant to be unambiguous evidence. Re-assert on both, which is harmless and balanced.
				if (evt == PBT_APMRESUMEAUTOMATIC && (isBusy || _cleanBusy || _analyzerBusy))
					Log("This PC suspended and resumed while an operation was running — re-applying the keep-awake request.");
				if (_sleepBlocked)
				{
					_sleepHeldTicks += UnbiasedTicksNow() - _sleepBlockStartTicks;   // bank the segment before rebasing
					ReleasePowerRequest();
					_sleepBlocked = false;   // so UpdateSleepBlock re-asserts instead of seeing "already held"
					_sleepReasserting = true;
					try { UpdateSleepBlock(); } finally { _sleepReasserting = false; }
				}
				else if (isBusy || _cleanBusy || _analyzerBusy)
				{
					// Nothing was held — this is the state left behind when acquiring FAILED earlier. A resume is a
					// natural retry point (the failure may well have been transient) and, without this, the message
					// above would promise a re-apply that never happened and no other attempt would occur before the
					// operation ends.
					UpdateSleepBlock();
				}
			}
		}
		return IntPtr.Zero;
	}

	// A single plug/unplug fires several WM_DEVICECHANGE messages; coalesce them into ONE refresh ~900 ms after the
	// last event. Never rescans while an operation is running (it uses SetBusy + the disk list) — retries after.
	private void ScheduleDiskAutoRefresh()
	{
		if (_deviceChangeDebounce == null)
		{
			_deviceChangeDebounce = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
			_deviceChangeDebounce.Tick += async (_, __) =>
			{
				_deviceChangeDebounce!.Stop();
				if (isBusy) { _deviceChangeDebounce!.Start(); return; }   // busy — retry after the operation finishes
				try { await RefreshDisksAsync(silent: true); } catch { }   // passive: never pop a modal from a background rescan
			};
		}
		_silentRescanRetries = 0;   // a genuine new device event earns a fresh auto-retry budget
		_deviceChangeDebounce.Stop();
		_deviceChangeDebounce.Start();
	}

	private async void RefreshDisks_Click(object sender, RoutedEventArgs e)
	{
		// Don't rescan while an operation owns the busy state: a manual refresh clears DiskBox and, via
		// RefreshDisksAsync's finally, would SetBusy(false) — stomping the running op (its Stop button, activeProcess).
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		await RefreshDisksAsync();
	}

	// NOTE: several operations (format, health, partition ops) legitimately call this at the END of their own work
	// while they still hold the busy state, so this method must NOT bail on isBusy — that would break those refreshes.
	// The guard against a passive/manual refresh stomping a DIFFERENT running operation lives at the two standalone
	// entry points instead: the device-change timer (checks isBusy) and RefreshDisks_Click (checks isBusy).
	private async Task RefreshDisksAsync(bool silent = false)
	{
		// ...and because of that, it must not TOUCH the busy state when it is called nested. It used to raise and then
		// clear it unconditionally, so a refresh issued near the end of an operation switched the whole app back to
		// "idle" while the operation was still running: Stop/Pause got disabled, `activeProcess` was nulled (so Stop
		// could no longer kill the external tool), the status text was overwritten with "Scanning disks…" and never
		// restored — and now it would also have released the sleep block. SsdSecureEraseFlow is the worst case: it
		// refreshes and THEN runs a multi-minute Optimize-Volume ReTrim. Only own the busy state when nothing else does.
		//
		// Ownership is a TOKEN, not a snapshot taken at entry. The scan awaits a multi-second PowerShell enumeration,
		// and a real operation can start during that window — SetBusy clears the token whenever anyone else raises
		// busy, so this method hands back only a busy state it still owns. With an entry snapshot instead, a refresh
		// that began while idle would release busy in the middle of the operation that started meanwhile: Stop would
		// go dead, Start would re-enable on a disk being written, and the sleep block would drop. That is reachable
		// today — the Write-ISO flow clears busy for its "verify?" prompt, and the just-repartitioned stick fires
		// device-change events that start exactly such a refresh behind the modal.
		bool wasBusy = isBusy;
		long myScan = ++_diskScanSeq;   // identifies THIS scan, so a failing one cannot blank a newer scan's good list
		try
		{
			// A SILENT rescan is the device-change one, and it is passive by design everywhere else - its failures
			// are logged instead of shown - so it must not take the status line either. It fires moments after an
			// operation ends, because the app's own teardown makes a volume disappear (the backup deleting its VSS
			// snapshot does exactly that), finds nothing holding busy, claims it, and announces "Scanning disks…"
			// over the verdict the operation had just written. Measured: stopping a backup left "Ready." on the
			// line, and with this rescan silenced it leaves "Stopped." The Ready reset further down then has a
			// verdict to preserve rather than its own announcement to tidy away.
			// `status: null` also leaves _operationStatusText alone, which is what both reset guards compare against.
			if (!wasBusy) { SetBusy(busy: true, silent ? null : L("BzScanDisks")); _refreshOwnsBusy = true; _refreshBusyScan = myScan; }   // set AFTER: SetBusy(true) clears the token
			// Enumerate FIRST, then swap the lists in one synchronous block. Clearing before the await let two
			// overlapping refreshes interleave as clear(A) -> clear(B) -> add(A) -> add(B), leaving every physical
			// drive listed twice (reachable from Eject, which refreshes after a modal while a device-change refresh
			// is already in flight).
			List<DiskItem> found = await GetDisksAsync();
			// Completion order is NOT start order — each scan spawns its own powershell.exe, and one that stalls on a
			// settling/removed device can return long after a later scan already published good results. Publishing
			// then would put the REMOVED drive back in `disks` and drive the ticket backwards, leaving exactly the
			// stale list this method works to avoid. An overtaken scan drops its findings and just tidies up.
			if (myScan > _diskListScan)
			{
				// Capture the selection AFTER the scan, not before it. The list now stays live for the 1-3 s the
				// enumeration takes, and neither picker is disabled while busy — so a user who selects a different disk
				// during a background refresh had their choice silently reverted when the rebuild restored the old one.
				int? selectedDiskNumber = (DiskBox.SelectedItem as DiskItem)?.Number;
				disks.Clear();
				_syncingDisk = true;
				_rebuildingDiskList = true;   // the selection churn below is the app's, not the person's
				DiskBox.Items.Clear();
				if (DiagDiskBox != null) DiagDiskBox.Items.Clear();
				foreach (DiskItem item in found)
				{
					disks.Add(item);
					DiskBox.Items.Add(item);
					if (DiagDiskBox != null) DiagDiskBox.Items.Add(item);
				}
				_syncingDisk = false;
				// Drop any cached speed result whose disk number no longer points at the drive it was measured on (numbers are
				// recycled when removable drives are swapped) — otherwise the new drive inherits the old one's MB/s and verdict.
				foreach (int cachedNumber in speedResults.Keys.ToList())
				{
					DiskItem? nowAt = disks.FirstOrDefault(d => d.Number == cachedNumber);
					string wanted = speedResultIdentity.TryGetValue(cachedNumber, out string? id) ? id : "";
					if (nowAt == null || !string.Equals(wanted, DiskIdentityKey(nowAt), StringComparison.OrdinalIgnoreCase))
					{
						speedResults.Remove(cachedNumber);
						speedResultIdentity.Remove(cachedNumber);
					}
				}
				// Same treatment for the cached health/SMART report: it holds reliability counters that feed the failure
				// verdict, so it must never survive onto a different physical drive that inherited the same disk number.
				if (_diagDisk != null)
				{
					DiskItem? diagNowAt = disks.FirstOrDefault(d => d.Number == _diagDisk.Number);
					if (diagNowAt == null || !string.Equals(DiskIdentityKey(diagNowAt), DiskIdentityKey(_diagDisk), StringComparison.OrdinalIgnoreCase))
					{ _diagDisk = null; _diagReport = null; }
				}
				if (DiskBox.Items.Count > 0)
				{
					DiskItem? previousSelection = selectedDiskNumber.HasValue ? disks.FirstOrDefault((DiskItem disk) => disk.Number == selectedDiskNumber.Value) : null;
					DiskBox.SelectedItem = previousSelection ?? DiskBox.Items[0];
					if (DiagDiskBox != null) DiagDiskBox.SelectedItem = DiskBox.SelectedItem;
				}
				Log($"Disks found: {disks.Count}");
				_diskListScan = myScan;   // this scan's results are what the lists now hold
			}
			_silentRescanRetries = 0;   // a scan got through: the auto-retry budget is spent only on consecutive failures
			// Only claim "Ready" if THIS invocation owns the busy state. The token alone is not enough — two refreshes
			// can be in flight at once, and a straggler would otherwise speak for the one that actually holds it.
			// Comparing the ticket gives true per-invocation identity, so a nested or overtaken scan stays quiet
			// instead of painting "Ready" over a running operation — worst case SsdSecureEraseFlow, which refreshes
			// and then runs a multi-minute ReTrim.
			//
			// ...and only over the rescan's OWN line. The purpose here is to clear "Scanning disks…", not to have
			// the last word: a rescan that the app itself provokes — deleting the backup's VSS snapshot makes a
			// volume disappear — fires just AFTER the operation ends, finds nothing holding busy, claims it, and
			// wrote "Ready." over "Stopped." about two seconds after the user read it. Measured: the status line
			// after stopping a backup said "Ready.", and it said "Backup failed." for exactly as long before this
			// screen was looked at. SetBusy draws the same distinction with the same comparison against the same
			// field, five lines of its own, and for the same reason.
			if (_refreshOwnsBusy && _refreshBusyScan == myScan
					&& string.Equals(StatusText.Text, _operationStatusText, StringComparison.Ordinal))
				StatusText.Text = L("SxReady");
		}
		catch (Exception ex)
		{
			// Drop the stale list when the scan fails. Enumerating before clearing (above) means a throw would
			// otherwise leave the PRE-operation entries on screen and, worse, in `disks` — and SsdSecureEraseFlow
			// reads `disks` right after its wipe to find the drive letter to TRIM. With a stale entry it would
			// TRIM a letter the disk no longer has, the non-terminating PowerShell error would go unnoticed, and
			// the flow would claim the controller discarded the blocks when no TRIM was ever issued. An empty list
			// makes that path fail honestly instead.
			// ...but only if nothing NEWER has populated the lists meanwhile: two refreshes can overlap, and a
			// straggler that fails must not wipe out the good results a later scan already delivered.
			bool cleared = _diskListScan < myScan;
			if (cleared)
			{
				disks.Clear();
				_syncingDisk = true;
				_rebuildingDiskList = true;   // the selection churn below is the app's, not the person's
				DiskBox.Items.Clear();
				if (DiagDiskBox != null) DiagDiskBox.Items.Clear();
				PartitionMapGrid?.Children.Clear();   // else the vanished disk's map stays drawn beside an empty picker
				_partitionMapDisk = -1;               // and stop an in-flight BuildPartitionMapAsync from redrawing it
				// The EMPTY list is this scan's published state. Leaving the ticket at the older value would let a
				// scan that started BEFORE this failure — one still stalled in powershell.exe on the settling device —
				// come back and republish the removed drive, undoing the clear and defeating its whole purpose.
				_diskListScan = myScan;
			}
			// A device-change auto-refresh is passive — log a transient scan failure instead of popping a modal.
			if (silent) Log(L("ErrDiskScan") + ": " + ex.Message);
			else ShowError(L("ErrDiskScan"), ex);
			// Say so in the status bar as well. Without this the bar keeps reading "Scanning disks…" for ever, which
			// next to a now-empty picker (and, when silent, no dialog at all) looks exactly like a hung app.
			// A failed scan next to an emptied picker is worth saying over anything else that was there.
			if (_refreshOwnsBusy && _refreshBusyScan == myScan) StatusText.Text = L("ErrDiskScan");
			// A silent scan is the device-change rescan, and its timer already stopped itself, so re-arming here is
			// the only way a transient failure during a plug/unplug storm heals without a manual Refresh. BOUND it:
			// the retry feeds itself (tick -> scan -> throw -> re-arm -> tick), so on a PERMANENT failure — WinPE
			// images without the PowerShell component, a wedged Storage service — an unbounded version would spawn a
			// powershell.exe every 900 ms for ever, appending the whole captured output to the log each time.
			// Skip it entirely when a newer scan already published good results: that failure changed nothing.
			if (silent && cleared && _silentRescanRetries < 3)
			{
				_silentRescanRetries++;
				_deviceChangeDebounce?.Start();
			}
		}
		finally
		{
			_syncingDisk = false;   // never leave the selection-sync suppressor stranded true if the scan threw mid
			_rebuildingDiskList = false;   // same reason, and a stranded true would silently disable the clear-rebuild
			// Release only a busy state THIS invocation still owns. Both conditions are needed: the ticket says WE
			// took it (a nested refresh, or a straggler from an earlier scan, must never release another refresh's
			// state), and the token says nobody has taken over since (a real operation that started during the scan
			// owns it now, and clearing here would strand it with the controls wrong and the sleep block dropped).
			if (_refreshOwnsBusy && _refreshBusyScan == myScan) { _refreshOwnsBusy = false; SetBusy(busy: false); }
		}
	}

	// Sidebar: pick a task → switch the (hidden) ModeBox and show the workflow view.
	private void NavTask_Click(object sender, RoutedEventArgs e)
	{
		if (sender is System.Windows.Controls.Button b && int.TryParse(b.Tag as string, out int idx)
			&& idx >= 0 && idx < ModeBox.Items.Count)
		{
			ShowWorkflowView();
			ModeBox.SelectedIndex = idx;
			HighlightNav(b);
		}
	}

	private void NavTools_Click(object sender, RoutedEventArgs e)
	{
		ShowDiagnosticsView();
		HighlightNav(NavTools);
	}

	private bool _toolsView;

	// True when running inside Windows PE (the rescue boot environment).
	private static bool IsRunningInWinPE()
	{
		try { using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\MiniNT"); if (k != null) return true; } catch { }
		try { return string.Equals(Path.GetPathRoot(Environment.SystemDirectory), "X:\\", StringComparison.OrdinalIgnoreCase); } catch { }
		return false;
	}

	private void ShowMultiBootView()
	{
		if (LeftPanelScroll == null) return;
		_toolsView = false;
		LeftPanelScroll.Visibility = Visibility.Collapsed;
		DiagnosticPanel.Visibility = Visibility.Collapsed;
		if (MultiBootPanel != null) MultiBootPanel.Visibility = Visibility.Visible;
		if (ExportVhdxPanel != null) ExportVhdxPanel.Visibility = Visibility.Collapsed;
		if (DownloadIsoPanel != null) DownloadIsoPanel.Visibility = Visibility.Collapsed;
		if (RecoverPanel != null) RecoverPanel.Visibility = Visibility.Collapsed;
		if (CleanPanel != null) CleanPanel.Visibility = Visibility.Collapsed;
		// Multi-boot has its own button; hide the workflow footer controls.
		StartButton.Visibility = Visibility.Collapsed;
		// Pause and Stop stay VISIBLE here. This view's work - a multi-gigabyte ISO download, the Ventoy
		// fetch, a whole-PC VHDX export - checks stopRequested and isPaused throughout, and the view has no
		// stop control of its own, so collapsing these left killing the app as the only way out of a download
		// going nowhere. SetBusy already enables them only while something is running.
		PauseButton.Visibility = Visibility.Visible;
		StopButton.Visibility = Visibility.Visible;
		StartHintText.Visibility = Visibility.Collapsed;
	}

	// Export-to-VHDX has its own landing panel + button (like multi-boot), not a target-disk workflow.
	private void ShowExportVhdxView()
	{
		if (LeftPanelScroll == null) return;
		_toolsView = false;
		LeftPanelScroll.Visibility = Visibility.Collapsed;
		DiagnosticPanel.Visibility = Visibility.Collapsed;
		if (MultiBootPanel != null) MultiBootPanel.Visibility = Visibility.Collapsed;
		if (ExportVhdxPanel != null) ExportVhdxPanel.Visibility = Visibility.Collapsed;
		if (DownloadIsoPanel != null) DownloadIsoPanel.Visibility = Visibility.Collapsed;
		if (RecoverPanel != null) RecoverPanel.Visibility = Visibility.Collapsed;
		if (CleanPanel != null) CleanPanel.Visibility = Visibility.Collapsed;
		if (ExportVhdxPanel != null) ExportVhdxPanel.Visibility = Visibility.Visible;
		StartButton.Visibility = Visibility.Collapsed;
		// Pause and Stop stay VISIBLE here. This view's work - a multi-gigabyte ISO download, the Ventoy
		// fetch, a whole-PC VHDX export - checks stopRequested and isPaused throughout, and the view has no
		// stop control of its own, so collapsing these left killing the app as the only way out of a download
		// going nowhere. SetBusy already enables them only while something is running.
		PauseButton.Visibility = Visibility.Visible;
		StopButton.Visibility = Visibility.Visible;
		StartHintText.Visibility = Visibility.Collapsed;
		// Localize the panel from existing keys (no new translation strings needed).
		if (ExPanelTitle != null) ExPanelTitle.Text = L("TbExportVhdx");
		if (ExPanelDesc != null) ExPanelDesc.Text = L("SbExportVhdxS") + "\n\n" + L("ExportVhdxBackupHint");
		if (ExportVhdxRunButton != null) ExportVhdxRunButton.Content = L("TbExportVhdx");
	}

	private void NavExportVhdx_Click(object sender, RoutedEventArgs e)
	{
		ShowExportVhdxView();
		HighlightNav(NavExportVhdx);
	}

	private void ShowWorkflowView()
	{
		if (LeftPanelScroll == null) return;
		_toolsView = false;
		LeftPanelScroll.Visibility = Visibility.Visible;
		DiagnosticPanel.Visibility = Visibility.Collapsed;
		if (MultiBootPanel != null) MultiBootPanel.Visibility = Visibility.Collapsed;
		if (ExportVhdxPanel != null) ExportVhdxPanel.Visibility = Visibility.Collapsed;
		if (DownloadIsoPanel != null) DownloadIsoPanel.Visibility = Visibility.Collapsed;
		if (RecoverPanel != null) RecoverPanel.Visibility = Visibility.Collapsed;
		if (CleanPanel != null) CleanPanel.Visibility = Visibility.Collapsed;
		// Footer Start/Pause/Stop belong to the main workflow.
		StartButton.Visibility = Visibility.Visible;
		PauseButton.Visibility = Visibility.Visible;
		StopButton.Visibility = Visibility.Visible;
		UpdateStartReadiness();
	}

	private void ShowDiagnosticsView()
	{
		if (LeftPanelScroll == null) return;
		_toolsView = true;
		LeftPanelScroll.Visibility = Visibility.Collapsed;
		if (MultiBootPanel != null) MultiBootPanel.Visibility = Visibility.Collapsed;
		if (ExportVhdxPanel != null) ExportVhdxPanel.Visibility = Visibility.Collapsed;
		if (DownloadIsoPanel != null) DownloadIsoPanel.Visibility = Visibility.Collapsed;
		if (RecoverPanel != null) RecoverPanel.Visibility = Visibility.Collapsed;
		if (CleanPanel != null) CleanPanel.Visibility = Visibility.Collapsed;
		DiagnosticPanel.Visibility = Visibility.Visible;
		// The diagnostic panel has its own Start/Pause/Stop ("Diagnostic controls") — hide the footer set
		// and the workflow hint so the Drive tools screen is clean.
		StartButton.Visibility = Visibility.Collapsed;
		PauseButton.Visibility = Visibility.Collapsed;
		StopButton.Visibility = Visibility.Collapsed;
		StartHintText.Visibility = Visibility.Collapsed;
	}

	// Highlight the active sidebar item.
	private void HighlightNav(System.Windows.Controls.Button active)
	{
		var all = new[] { NavCreate, NavClonePortable, NavCloneInternal, NavExportVhdx, NavBackup, NavRestore, NavLinux, NavDownloadIso, NavMultiBoot, NavTools, NavRecover, NavClean };
		var accent = (System.Windows.Media.Brush)FindResource("BlueBrush");
		foreach (var b in all)
		{
			if (b == null) continue;
			b.Background = b == active ? accent : System.Windows.Media.Brushes.Transparent;
			b.BorderBrush = b == active ? accent : System.Windows.Media.Brushes.Transparent;
		}

		// The progress row belongs to the operation that wrote it, not to the page being shown. Leaving a page while
		// nothing is running used to carry the last run's finished bar along: after shredding seven small files,
		// "Create Windows USB" opened with a full bar reading 100% about work that page had never done. Doing it here,
		// at the one point every navigation passes through, retires the whole defect instead of one flow's share of it.
		// A RUNNING operation keeps its row - navigating away mid-run is allowed, and its progress must follow.
		if (!isBusy && ProgressBar != null) ResetProgressWidgets();
	}

	/// <summary>
	/// The header title for the currently selected task, in the current language.
	/// </summary>
	/// <remarks>
	/// Extracted so the two callers cannot drift: ModeBox_SelectionChanged sets it when the task changes, and
	/// RefreshLocalizedDynamicText sets it when the LANGUAGE changes. The second caller was missing, and the
	/// generic FindName loop in ApplyLanguage cannot cover it — that loop matches a control's x:Name against a
	/// string key, and this one is `TaskTitleText` holding `TaskTitleClonePortable`. So the header kept whatever
	/// language was active the last time the task was selected: start in English, switch to German, and the whole
	/// window turned German except this line.
	/// </remarks>
	private string LocalizedTaskTitle() =>
		ModeBox.SelectedIndex == ModeInstallFromImage ? L("TaskTitleInstall")
			: ModeBox.SelectedIndex == ModeCloneCurrentWindows ? L("TaskTitleClonePortable")
			: ModeBox.SelectedIndex == ModeCloneInternal ? L("TaskTitleCloneInternal")
			: ModeBox.SelectedIndex == ModeBackupImage ? L("TaskTitleBackup")
			: ModeBox.SelectedIndex == ModeWriteIsoImage ? L("TaskTitleIsoWrite")
			: L("TaskTitleRestore");

	private void ModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (SourceHelpText != null && EditionBox != null && StartButton != null && SourcePathBox != null)
		{
			bool cloneMode = ModeBox.SelectedIndex == ModeCloneCurrentWindows || ModeBox.SelectedIndex == ModeCloneInternal;
			bool installMode = ModeBox.SelectedIndex == ModeInstallFromImage;
			bool restoreMode = ModeBox.SelectedIndex == ModeRestoreSavedClone;
			bool backupMode = ModeBox.SelectedIndex == ModeBackupImage;
			bool isoWriteMode = ModeBox.SelectedIndex == ModeWriteIsoImage;

			SourceHelpText.Text = isoWriteMode ? L("DescIsoWrite")
				: backupMode ? L("DescBackup") : cloneMode ? L("DescClone") : restoreMode ? L("DescRestore") : L("DescInstall");
			// Section 2 heading reflects what the source actually is for the current task.
			Step2Title.Text = isoWriteMode ? L("Step2IsoImage") : restoreMode ? L("Step2ImageFile") : L("Step2Title");

			// Browse for a file only when a file is the source: ISO install, restore, or writing an ISO image.
			SourceFileRow.Visibility = (installMode || restoreMode || isoWriteMode) ? Visibility.Visible : Visibility.Collapsed;
			EditionLabel.Visibility = installMode ? Visibility.Visible : Visibility.Collapsed;
			EditionBox.Visibility = installMode ? Visibility.Visible : Visibility.Collapsed;
			EditionLabel.IsEnabled = installMode;
			EditionBox.IsEnabled = installMode;
			VerifyIsoButton.Visibility = installMode ? Visibility.Visible : Visibility.Collapsed;
			// Backup writes to a file you choose — it needs no target disk. Everything else does.
			TargetSection.Visibility = backupMode ? Visibility.Collapsed : Visibility.Visible;
			// Options only apply to a fresh ISO setup or a clone. Restore applies an image as-is; backup makes a file.
			OptionsSection.Visibility = (installMode || cloneMode) ? Visibility.Visible : Visibility.Collapsed;
			// Backup writes a single file — the disk Diagnostic Center (and the step that points to it) are
			// irrelevant there, so hide them and let the task panel use the full width.
			// Header title for the current task (the sidebar is the task selector now).
			TaskTitleText.Text = LocalizedTaskTitle();
			// (the write-image caption is set with the rest of them below; setting it here only to overwrite it was
			// what let a hardcoded English literal win over the localized key)
			VerifyIsoButton.Visibility = (installMode || isoWriteMode) ? Visibility.Visible : Visibility.Collapsed;
			// The "extra data partition" option makes no sense for the whole-disk internal clone.
			DataPartitionCheck.Visibility = (installMode || ModeBox.SelectedIndex == ModeCloneCurrentWindows) ? Visibility.Visible : Visibility.Collapsed;
			SourcePathBox.IsEnabled = !cloneMode;
			// The Win11-requirement and Microsoft-account bypasses only do anything during a fresh ISO setup
			// (and even then the account one relies on the unattend.xml). On a clone of an already-installed
			// Windows they are no-ops, so hide them entirely there instead of showing a dead checkbox.
			BypassRequirementsCheck.Visibility = installMode ? Visibility.Visible : Visibility.Collapsed;
			BypassAccountCheck.Visibility = installMode ? Visibility.Visible : Visibility.Collapsed;
			DebloatCheck.Visibility = installMode ? Visibility.Visible : Visibility.Collapsed;
			AddNetworkDriversCheck.Visibility = installMode ? Visibility.Visible : Visibility.Collapsed;
			AddAllDriversCheck.Visibility = installMode ? Visibility.Visible : Visibility.Collapsed;
			// It lives in TargetSection, which is visible for every task that has a target disk - OptionsSection is
			// collapsed for the raw image write, so the write flow used to read a checkbox nobody could see and
			// ejected (or did not) on whatever the user last left it at during another task.
			EjectWhenDoneCheck.Visibility = (installMode || cloneMode || isoWriteMode) ? Visibility.Visible : Visibility.Collapsed;
			// Only the raw image write reads anything back off the drive, so the choice only belongs to that task.
			VerifyImageWriteCheck.Visibility = isoWriteMode ? Visibility.Visible : Visibility.Collapsed;
			DuplicateToManyCheck.Visibility = isoWriteMode ? Visibility.Visible : Visibility.Collapsed;
			// Leaving the task closes the list as well as hiding the checkbox: a selection of drives to erase must
			// never stay armed on a screen where it cannot be seen.
			if (!isoWriteMode) { DuplicateToManyCheck.IsChecked = false; _dupSelected.Clear(); }
			DupTargetsBox.Visibility = (isoWriteMode && DuplicateToManyCheck.IsChecked == true) ? Visibility.Visible : Visibility.Collapsed;
			// Optional only for the portable clone. The internal-disk clone copies all data partitions
			// automatically (whole-disk clone), so the checkbox is hidden there.
			CloneOtherPartitionsCheck.Visibility = (ModeBox.SelectedIndex == ModeCloneCurrentWindows) ? Visibility.Visible : Visibility.Collapsed;
			ScheduleCloneButton.Visibility = cloneMode ? Visibility.Visible : Visibility.Collapsed;
			// Only RunExperimentalFullRootUsbCloneAsync (the clone flow) ever reads these two — a fresh ISO install
			// applies install.wim directly and has no "engine" choice, so the checkboxes did nothing there but sit
			// on screen looking like a decision the user needed to make. Same treatment as the bypass checkboxes above.
			UseDismEngineCheck.Visibility = cloneMode ? Visibility.Visible : Visibility.Collapsed;
			UseNtfsRawEngineCheck.Visibility = cloneMode ? Visibility.Visible : Visibility.Collapsed;
			// Same treatment, for the same reason, for the two that had none: "Verify cloned data after
			// writing" is read ONLY by the clone and "Compact image" ONLY by the fresh ISO install, yet
			// OptionsSection showed both to both tasks — so each sat on a screen where nothing would ever
			// read it, looking like a decision the person needed to make. Giving them their own visibility
			// is also what lets ConfirmOperationSummary ask one question about every option instead of
			// keeping five mode conditions in step with Visibility lines two hundred lines away.
			VerifyContentCheck.Visibility = cloneMode ? Visibility.Visible : Visibility.Collapsed;
			CompactImageCheck.Visibility = installMode ? Visibility.Visible : Visibility.Collapsed;
			UseDismEngineCheck.IsEnabled = cloneMode;
			UseNtfsRawEngineCheck.IsEnabled = cloneMode;
			BypassRequirementsCheck.IsEnabled = installMode;
			BypassAccountCheck.IsEnabled = installMode;
			DebloatCheck.IsEnabled = installMode;
			// Disabling alone left the box CHECKED, and nothing downstream re-checks the mode: switching from Clone to
			// Restore with BitLocker ticked still prompted for a recovery folder and a password, still listed
			// "Encrypt with BitLocker (recovery key saved)" in the confirm summary, and still reported a plain
			// success — but EnableBitLockerAsync is only ever called on the install and clone paths, so the restored
			// drive was never encrypted. Three separate promises of encryption, no encryption, and nothing telling
			// the user. Clear the option when it cannot apply, so every downstream read is honest by construction.
			BitLockerCheck.IsEnabled = installMode || cloneMode;
			if (!BitLockerCheck.IsEnabled) BitLockerCheck.IsChecked = false;

			BootModeText.Text = L("BootModeText");

			StartButton.Content = isoWriteMode ? L("StartWriteIso") : backupMode ? L("StartBackup") : cloneMode ? L("StartClone") : restoreMode ? L("StartRestore") : L("StartInstall");

			// Always "", and the assignment is still needed for that: switching away from Restore has to clear
			// the path shown here before `sourcePath = null` below drops the file it pointed at, or the box keeps
			// naming a source the app no longer has.
			//
			// It used to read `cloneMode ? "Current Windows on this computer" : backupMode ? "This PC (saved to a
			// file you choose)" : ""` - two English literals with no key anywhere in the table. They were never on
			// screen: SourceFileRow, the Grid holding this box, is collapsed for precisely those two modes (see
			// its Visibility a few lines up), because neither of them has a file to browse for. Dead text, and
			// translating text into a control nobody can see is what NoSentenceNamesAControlNobodyCanSee forbids.
			SourcePathBox.Text = "";
			sourcePath = null;
			EditionBox.Items.Clear();
			CreateKitButton.Visibility = Visibility.Collapsed;
			Log("Mode selected: " + ModeBox.SelectedItem);
			// Keep the sidebar highlight in sync with the selected task (covers settings-restored task too).
			if (NavCreate != null)
			{
				int i = ModeBox.SelectedIndex;
				HighlightNav(i == ModeInstallFromImage ? NavCreate
					: i == ModeCloneInternal ? NavCloneInternal
					: i == ModeBackupImage ? NavBackup
					: i == ModeRestoreSavedClone ? NavRestore
					: i == ModeWriteIsoImage ? NavLinux
					: NavClonePortable);
			}
			UpdateDriveVerdict();
			UpdateStartReadiness();
		}
	}

	private async void PauseButton_Click(object sender, RoutedEventArgs e)
	{
		Process? process = activeProcess;
		// Same hazard StopButton_Click already guards against: the runner can exit AND dispose this Process on
		// another thread between the read above and the check here, so HasExited throws ObjectDisposedException.
		// Treat any failure as "already gone" rather than letting it reach the global handler as an error dialog.
		bool alive; try { alive = process != null && !process.HasExited; } catch { alive = false; }
		if (!alive)
		{
			if (isBusy)
			{
				isPaused = !isPaused;
				if (isPaused)
				{
					operationStopwatch.Stop();
					PauseButton.Content = L("BtnResume");
					ToolPauseButton.Content = L("BtnResume");
					StatusText.Text = L("SxPaused");
					SetToolStatus(L("StPaused"));
					Log("Operation paused.");
				}
				else
				{
					operationStopwatch.Start();
					lastProcessOutputUtc = DateTime.UtcNow;   // resume: restart the stall clock, or the watchdog fires on the paused gap
					PauseButton.Content = L("BtnPause");
					ToolPauseButton.Content = L("BtnPause");
					StatusText.Text = L("SxResumed");
					SetToolStatus(L("StResumed"));
					Log("Operation resumed.");
				}
			}
			return;
		}
		try
		{
			IReadOnlyList<int> ids = await GetProcessTreeIdsAsync(process!.Id);   // alive (above) implies non-null
			if (!isPaused)
			{
				foreach (int id in ids)
				{
					SuspendProcessById(id);
				}
				isPaused = true;
				operationStopwatch.Stop();
				PauseButton.Content = L("BtnResume");
				ToolPauseButton.Content = L("BtnResume");
				StatusText.Text = L("SxPaused");
				SetToolStatus(L("StDiagPaused"));
				Log("Operation paused.");
			}
			else
			{
				foreach (int id in ids)
				{
					ResumeProcessById(id);
				}
				isPaused = false;
				operationStopwatch.Start();
				lastProcessOutputUtc = DateTime.UtcNow;   // resume: restart the stall clock, or the watchdog fires on the paused gap
				PauseButton.Content = L("BtnPause");
				ToolPauseButton.Content = L("BtnPause");
				StatusText.Text = L("SxResumed");
				SetToolStatus(L("StDiagResumed"));
				Log("Operation resumed.");
			}
		}
		catch (Exception ex)
		{
			ShowError(L("ErrPauseResume"), ex);
		}
	}

	/// <summary>
	/// What the Stop confirmation says: the running operation's OWN words.
	///
	/// Measured - stopping a backup into a FILE asked "Stop the current operation? The USB may be unfinished
	/// and need to be formatted again." There is no USB in a backup. One of two fixed sentences was picked by
	/// whether a child process happened to be alive, which says nothing about what is running, and the tools
	/// page forwards to this same handler - so a read-only surface test asked it too.
	///
	/// _operationStatusText is set by SetBusy, kept current by SetStage and CLEARED by SetBusy(false), so it is
	/// the live operation's label and never a previous run's. The old sentences stay as the net for the one
	/// case that has no label at all (a silent refresh holding busy).
	/// </summary>
	private string StopPromptBody(string fallbackKey) =>
		string.IsNullOrWhiteSpace(_operationStatusText) ? L(fallbackKey) : _operationStatusText;

	private async void StopButton_Click(object sender, RoutedEventArgs e)
	{
		Process? process = activeProcess;
		// The process can exit AND be disposed by its runner on another thread between here and the checks below,
		// so touching HasExited/Id can throw — treat any failure as "already gone".
		bool alive; try { alive = process != null && !process.HasExited; } catch { alive = false; }
		if (!alive)
		{
			if (isBusy)
			{
				if (MessageBox.Show(StopPromptBody("Mb005"), L("MbStopTitle"), MessageBoxButton.YesNo, MessageBoxImage.Exclamation) != MessageBoxResult.Yes)
				{
					return;
				}
				// The modal pumps the message loop, so the operation can FINISH while the user is deciding.
				// stopRequested is global and sticky: setting it now would leave it armed for whatever the user
				// starts next, which would then stop itself the moment it checked the flag.
				if (!isBusy) return;
				stopRequested = true;
				isPaused = false;
				PauseButton.Content = L("BtnPause");
				ToolPauseButton.Content = L("BtnPause");
				StatusText.Text = L("SxStopping");
				SetToolStatus(L("StStopWaitEngine"));
				Log("Stop requested for internal operation.");
			}
			return;
		}
		if (MessageBox.Show(StopPromptBody("Mb006"), L("MbStopTitle"), MessageBoxButton.YesNo, MessageBoxImage.Exclamation) != MessageBoxResult.Yes)
		{
			return;
		}
		// Re-check after the modal: both the process and the operation can move on while the confirmation is on
		// screen. Arming and killing are separated deliberately — requiring BOTH before doing EITHER made Stop
		// silently do nothing in the common case where the child finishes (or the operation starts its next
		// child) mid-dialog: the user answers Yes, and the operation keeps running with nothing to show for it.
		// isBusy is per-operation, so it is the right evidence for "the thing you asked to stop is still going".
		if (!isBusy) return;
		stopRequested = true;
		try
		{
			// Kill only if this is still the same child. If it is not, the flag above is what stops the operation —
			// killing whatever now holds activeProcess would take down a process the user never looked at.
			if (ReferenceEquals(activeProcess, process))
			{
				await KillProcessTreeAsync(process!.Id);   // ReferenceEquals(activeProcess, process) with a live process implies non-null
				Log("Stop requested. Active process tree terminated.");
			}
			else
			{
				Log("Stop requested. The process that was running has already finished; the operation will stop at its next check.");
			}
			StatusText.Text = L("SxStopping");
			SetToolStatus(L("StStopWaitOp"));
		}
		catch (Exception ex)
		{
			ShowError(L("ErrStop"), ex);
		}
	}

	private async void BrowseSource_Click(object sender, RoutedEventArgs e)
	{
		// Block a second Browse while a prior pick's LoadEditionsAsync (mount + dism) is still running: two concurrent
		// loads can leave EditionBox showing one ISO's editions while sourcePath points at another, so the wrong
		// edition index would be applied after the destructive diskpart clean. LoadEditionsAsync holds isBusy.
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		OpenFileDialog openFileDialog = new OpenFileDialog
		{
			// The raw-write task gets its own filter. FltInstallImage was wrong for it in both directions: it offered
			// .wim/.esd, which are file-level archives and produce nothing bootable when written to a drive raw, and
			// it excluded the raw formats that DO work — .img/.bin/.raw/.dd, which this engine has always been able
			// to write (it copies bytes to \\.\PhysicalDriveN without looking at the file at all). The app already
			// reads those same extensions on the recovery side.
			Filter = ModeBox.SelectedIndex == ModeRestoreSavedClone ? L("FltRestoreImage")
				: ModeBox.SelectedIndex == ModeWriteIsoImage ? L("FltRawDiskImage")
				: L("FltInstallImage"),
			Title = L("DlgSelectSource")
		};
		if (openFileDialog.ShowDialog() == true)
		{
			sourcePath = openFileDialog.FileName;
			SourcePathBox.Text = sourcePath;
			Log("Source selected: " + sourcePath);
			UpdateStartReadiness();
			if (ModeBox.SelectedIndex == ModeInstallFromImage)
			{
				await LoadEditionsAsync(sourcePath);
			}
		}
	}

	private async Task LoadEditionsAsync(string path)
	{
		string? mountedIso = null;
		try
		{
			_ = 1;
			try
			{
				SetBusy(busy: true, L("BzReadEditions"));
				EditionBox.Items.Clear();
				string imageFile = path;
				if (Path.GetExtension(path).Equals(".iso", StringComparison.OrdinalIgnoreCase))
				{
					mountedIso = path;
					imageFile = FindInstallImage(await MountIsoAsync(path));
				}
				foreach (EditionItem item in await GetImageEditionsAsync(imageFile))
				{
					EditionBox.Items.Add(item);
				}
				if (EditionBox.Items.Count == 0)
				{
					EditionBox.Items.Add(new EditionItem(1, string.Format(L("EdImageIndexFallback"), 1)));
				}
				EditionBox.SelectedIndex = 0;
				Log($"Editions found: {EditionBox.Items.Count}");
			}
			catch (Exception ex)
			{
				ShowError(L("ErrEditions"), ex);
			}
		}
		finally
		{
			if (!string.IsNullOrWhiteSpace(mountedIso))
			{
				await TryUnmountIsoAsync(mountedIso);
			}
			SetBusy(busy: false);
		}
	}

	private bool _syncingDisk;
	private int _partitionMapDisk = -1;

	// Draws a proportional, colored bar of the disk's partitions (with used-space shading) in the Overview.
	private async Task BuildPartitionMapAsync(int diskNumber, long diskSize)
	{
		if (PartitionMapGrid == null) return;
		_partitionMapDisk = diskNumber;
		string outp;
		try
		{
			string ps = "Get-Partition -DiskNumber " + diskNumber + " -ErrorAction SilentlyContinue | ForEach-Object {" +
				" $l=$_.DriveLetter; $v=$null; if($l){ $v=Get-Volume -DriveLetter $l -ErrorAction SilentlyContinue };" +
				" $used = if($v){ $v.Size - $v.SizeRemaining } else { 0 };" +
				" $lbl = if($v -and $v.FileSystemLabel){ $v.FileSystemLabel } else { '' };" +
				" \"$($_.Size)|$l|$lbl|$used|$($_.Type)\" }";
			outp = await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(ps));
		}
		catch { outp = ""; }
		if (_partitionMapDisk != diskNumber) return; // selection changed while querying

		PartitionMapGrid.Children.Clear();
		PartitionMapGrid.ColumnDefinitions.Clear();
		var colors = new[] {
			System.Windows.Media.Color.FromRgb(37,99,235), System.Windows.Media.Color.FromRgb(13,148,136),
			System.Windows.Media.Color.FromRgb(124,58,237), System.Windows.Media.Color.FromRgb(202,138,4),
			System.Windows.Media.Color.FromRgb(190,80,40)
		};
		long shown = 0; int idx = 0;
		var rows = (outp ?? "").Split('\n');
		void AddSegment(long size, string text, string tip, System.Windows.Media.Color col, double usedFrac)
		{
			PartitionMapGrid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(Math.Max(1, size), GridUnitType.Star) });
			int c = PartitionMapGrid.ColumnDefinitions.Count - 1;
			var seg = new System.Windows.Controls.Border { Background = new System.Windows.Media.SolidColorBrush(col), BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(11,18,32)), BorderThickness = new Thickness(0,0,1,0), ToolTip = tip };
			var inner = new System.Windows.Controls.Grid();
			if (usedFrac > 0)
			{
				inner.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(usedFrac, GridUnitType.Star) });
				inner.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(Math.Max(0.0001,1-usedFrac), GridUnitType.Star) });
				var usedBar = new System.Windows.Controls.Border { Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(90,0,0,0)) };
				System.Windows.Controls.Grid.SetColumn(usedBar, 0); inner.Children.Add(usedBar);
			}
			var lbl = new System.Windows.Controls.TextBlock { Text = text, Foreground = System.Windows.Media.Brushes.White, FontSize = 11, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(2,0,2,0) };
			System.Windows.Controls.Grid.SetColumnSpan(lbl, 2); inner.Children.Add(lbl);
			seg.Child = inner;
			System.Windows.Controls.Grid.SetColumn(seg, c);
			PartitionMapGrid.Children.Add(seg);
		}
		foreach (var line in rows)
		{
			var p = line.Trim().Split('|');
			if (p.Length < 5 || !long.TryParse(p[0], out long psize) || psize <= 0) continue;
			string letter = p[1].Trim(); string label = p[2].Trim();
			long used = long.TryParse(p[3], out long u) ? u : 0;
			string head = (!string.IsNullOrEmpty(letter) ? letter + ":" : p[4].Trim());
			string txt = head + (string.IsNullOrEmpty(label) ? "" : " " + label) + "  " + FormatBytes(psize);
			string tip = txt + (used > 0 ? $"  ({FormatBytes(used)} used)" : "");
			AddSegment(psize, txt, tip, colors[idx % colors.Length], psize > 0 ? (double)used / psize : 0);
			shown += psize; idx++;
		}
		long free = diskSize - shown;
		if (free > diskSize * 0.01)
			AddSegment(free, "Unallocated  " + FormatBytes(free), "Unallocated space  " + FormatBytes(free), System.Windows.Media.Color.FromRgb(51,65,85), 0);
		if (PartitionMapGrid.ColumnDefinitions.Count == 0)
			AddSegment(1, "No partitions", "Empty / unformatted disk", System.Windows.Media.Color.FromRgb(51,65,85), 0);
	}

	// The Diagnostic Center has its own disk picker (DiagDiskBox). Keep it in sync with the workflow DiskBox
	// so picking a drive in either place selects it everywhere; the diagnostic tools read DiskBox.
	private void DiagDiskBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (_syncingDisk || DiagDiskBox.SelectedItem == null) return;
		_syncingDisk = true;
		try { DiskBox.SelectedItem = DiagDiskBox.SelectedItem; }
		finally { _syncingDisk = false; }
	}

	private async void DiskBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (!_syncingDisk && DiagDiskBox != null && !ReferenceEquals(DiagDiskBox.SelectedItem, DiskBox.SelectedItem))
		{
			_syncingDisk = true;
			try { DiagDiskBox.SelectedItem = DiskBox.SelectedItem; }
			finally { _syncingDisk = false; }
		}
		UpdateDiskSummary();
		UpdateDriveToolOverview();
		UpdateDriveVerdict();
		UpdateStartReadiness();
		if (DiskBox.SelectedItem is DiskItem mapDisk) _ = BuildPartitionMapAsync(mapDisk.Number, mapDisk.Size);
		// Speed test runs only on demand now (press "Check drive" or the Speed tool) — selecting a disk no
		// longer writes a benchmark to it automatically.
		await Task.CompletedTask;
	}

	// Big green/red verdict on the chosen drive so a non-technical user instantly knows if it is suitable.
	private void UpdateDriveVerdict()
	{
		if (DriveVerdictBorder == null) return;
		if (!(DiskBox.SelectedItem is DiskItem disk))
		{
			DriveVerdictBorder.Visibility = Visibility.Collapsed;
			return;
		}
		DriveVerdictBorder.Visibility = Visibility.Visible;
		bool healthy = IsHealthy(disk.RawHealth);
		// The "slow for Windows To Go" warning only applies to portable use. For a normal internal install
		// (or non-clone modes) the drive runs like any system disk, so don't show the WTG speed warning.
		bool slow = NeedsStrongPerformanceWarning(disk) && ModeBox.SelectedIndex != ModeCloneInternal;
		Color green = Color.FromRgb(22, 163, 74);
		Color amber = Color.FromRgb(180, 120, 10);
		Color red = Color.FromRgb(180, 40, 40);
		if (!healthy)
		{
			DriveVerdictBorder.Background = new SolidColorBrush(red);
			DriveVerdictText.Text = L("VerdictBad");
		}
		else if (slow)
		{
			DriveVerdictBorder.Background = new SolidColorBrush(amber);
			DriveVerdictText.Text = L("VerdictSlow");
		}
		else
		{
			DriveVerdictBorder.Background = new SolidColorBrush(green);
			// "Windows To Go" only makes sense for the portable clone. For an internal install or a plain
			// USB-install drive, show a wording that matches what the drive is actually for.
			DriveVerdictText.Text = ModeBox.SelectedIndex == ModeCloneInternal
				? L("VerdictGoodInternal")
				: ModeBox.SelectedIndex == ModeCloneCurrentWindows
					? L("VerdictGood")
					: L("VerdictGoodGeneric");
		}
	}

	// Enables Start only when everything needed is present, and shows a friendly inline hint about what is
	// missing instead of a pop-up on click.
	private void UpdateStartReadiness()
	{
		// The duplicator's drive list depends on exactly the three inputs this method is called for - the task,
		// the source image and the DiskBox target - so it is rebuilt from here instead of being wired to three
		// handlers separately. Its own try: a list that cannot be built must not take the Start hint down with it.
		try { RebuildDupTargets(); } catch (Exception ex) { Log("Duplicator list rebuild: " + ex.Message); }
		if (StartButton == null || StartHintText == null) return;
		// The orange "Start" readiness hint belongs ONLY to the Create-USB view. In every other view (Recover,
		// Clean, Drive tools, Download, Multi-boot) the main left panel is hidden — suppress the hint there so it
		// can't bleed into those panels' footer.
		if (_toolsView || (LeftPanelScroll != null && LeftPanelScroll.Visibility != Visibility.Visible))
		{ StartHintText.Visibility = Visibility.Collapsed; return; }
		string hint = "";
		if (!IsAdministrator())
		{
			hint = L("HintAdmin");
		}
		else if (ModeBox.SelectedIndex == ModeBackupImage)
		{
			hint = ""; // backup-to-file needs no target disk
		}
		else if (!(DiskBox.SelectedItem is DiskItem disk))
		{
			hint = L("HintDisk");
		}
		else if (disk.IsSystem)
		{
			hint = L("HintSystem");
		}
		else if (ModeBox.SelectedIndex != ModeCloneCurrentWindows && !IsExperimentalNtfsMode(ModeBox.SelectedIndex) && (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath)))
		{
			hint = L("HintSource");
		}
		bool ready = hint.Length == 0;
		StartButton.IsEnabled = ready && !isBusy;
		StartHintText.Text = hint;
		StartHintText.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
	}

	private async void StartButton_Click(object sender, RoutedEventArgs e)
	{
		// Reentry guard: this handler runs an async pre-write phase (RunRequiredPreflightAsync + ConfirmOperationSummary)
		// during which isBusy is still false and StartButton stays enabled, so a double-click / second click could launch
		// two concurrent destructive ops on the same disk. Set the flag synchronously (before any await); clear it in the
		// finally below. Matches the isBusy guard every other operation handler opens with.
		if (isBusy || _startInProgress) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		_startInProgress = true;
		try
		{
		// Backup-to-image needs no target disk — it writes a file. Handle it first.
		if (ModeBox.SelectedIndex == ModeBackupImage)
		{
			await BackupThisPcToImageAsync();
			return;
		}
		if (!(DiskBox.SelectedItem is DiskItem diskItem))
		{
			MessageBox.Show(L("Mb007"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation);
		}
		else if (diskItem.IsSystem)
		{
			MessageBox.Show(L("Mb008"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Hand);
		}
		else if (ModeBox.SelectedIndex != ModeCloneCurrentWindows && !IsExperimentalNtfsMode(ModeBox.SelectedIndex) && (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath)))
		{
			MessageBox.Show(L("Mb009"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation);
		}
		else if (!IsAdministrator())
		{
			MessageBox.Show(L("Mb010"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation);
		}
		else
		{
			if (!await RunRequiredPreflightAsync(diskItem)) return;
			if (IsExperimentalNtfsMode(ModeBox.SelectedIndex))
			{
					if (!await ConfirmOperationSummary(diskItem))
					{
						return;
					}
					// BitLocker on the faithful clone: pick the recovery-key folder and (optionally) a password
					// up front, just like the ISO path. Cancelling the folder picker turns BitLocker off.
					if (BitLockerCheck.IsChecked == true && string.IsNullOrWhiteSpace(bitLockerRecoveryFolder) && !ChooseBitLockerRecoveryFolder())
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
					return;
			}
			if (ModeBox.SelectedIndex == ModeWriteIsoImage)
			{
				await WriteIsoImageFlowAsync(diskItem);
				return;
			}
			if (!HasEnoughSpace(diskItem, out string spaceMessage))
			{
				MessageBox.Show(spaceMessage, L("MbNoSpaceTitle"), MessageBoxButton.OK, MessageBoxImage.Exclamation);
				return;
			}
			if (BitLockerCheck.IsChecked == true && string.IsNullOrWhiteSpace(bitLockerRecoveryFolder) && !ChooseBitLockerRecoveryFolder())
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
					NotifyOperationDone(true);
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
					if (EjectWhenDoneCheck.IsChecked == true && !bitLockerEncrypting) await EjectDiskAsync(diskItem.Number);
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
		}
		finally { _startInProgress = false; }
	}

	private static bool IsExperimentalNtfsMode(int mode)
	{
		return mode == ModeExperimentalNtfsFullRootUsbClone || mode == ModeCloneInternal;
	}

	// Polls a partition's used space (TotalSize - free) and publishes it as copy progress while an external
	// tool (wimlib) writes to it. The dispatcher timer turns this into a live bar, speed and ETA.
	private async Task PollPartitionUsedSpaceAsync(string root, CancellationToken token, bool rawEngine = false)
	{
		long lastUsed = 0;
		DateTime lastAdvanceUtc = DateTime.UtcNow;
		DateTime lastWarnUtc = DateTime.MinValue;
		double lastEngineCpuSec = -1.0; DateTime lastEngineCpuUtc = DateTime.MinValue; // rolling wimlib CPU sample, to tell "engine busy" from "drive slow" on a stall
		const long AdvanceThreshold = 200L * 1024 * 1024; // 200 MB counts as real progress
		while (!token.IsCancellationRequested)
		{
			try
			{
				var di = new DriveInfo(root);
				long used = Math.Max(0L, di.TotalSize - di.TotalFreeSpace);
				Volatile.Write(ref _progressDoneBytes, used);

				// Stall/low-speed watchdog: if the target stops growing for a while, the write has
				// effectively stalled — tell the user the likely cause instead of leaving them guessing.
				DateTime now = DateTime.UtcNow;
				// Rolling sample of the imaging engine's CPU so a stall can be attributed correctly: high CPU with no
				// disk writes = the engine is grinding through metadata/dedup (keep waiting), not a slow/full drive.
				// Only sample the engine's CPU once the target has been flat for a while (approaching the stall
				// threshold). Enumerating every process each tick on the UI thread would needlessly jank a long clone.
				double engineCores = 0.0;
				if ((now - lastAdvanceUtc).TotalSeconds > 120)
				{
					try
					{
						double engineSec = 0.0;
						foreach (Process ep in Process.GetProcesses())
						{
							try { if (ep.ProcessName.StartsWith("wimlib", StringComparison.OrdinalIgnoreCase) || ep.ProcessName.StartsWith("dism", StringComparison.OrdinalIgnoreCase)) engineSec += ep.TotalProcessorTime.TotalSeconds; }
							catch { }
							finally { ep.Dispose(); }
						}
						// The raw engine runs IN-PROCESS (no wimlib/dism), so attribute THIS process's CPU — otherwise its
						// metadata phases (dir tree, hardlink dedup) look like a stalled/slow drive and falsely warn the user.
						if (rawEngine) { try { using var self = Process.GetCurrentProcess(); engineSec += self.TotalProcessorTime.TotalSeconds; } catch { } }
						if (lastEngineCpuSec >= 0.0)
						{
							double dt = (now - lastEngineCpuUtc).TotalSeconds;
							if (dt > 0.2) engineCores = Math.Max(0.0, (engineSec - lastEngineCpuSec) / dt);
						}
						lastEngineCpuSec = engineSec; lastEngineCpuUtc = now;
					}
					catch { }
				}
				if (used > lastUsed + AdvanceThreshold)
				{
					lastUsed = used;
					lastAdvanceUtc = now;
					lastEngineCpuSec = -1.0; // reset the CPU baseline so the next stall window samples fresh
				}
				// Not while PAUSED. Registering the pipe clone's apply process made Pause genuinely suspend it, so
				// written bytes legitimately stop advancing — and this watchdog would then accuse a perfectly
				// healthy drive of stalling, for as long as the user left it paused.
				else if (used > 0
					&& !isPaused
					&& (now - lastAdvanceUtc).TotalSeconds > 150
					&& (now - lastProcessOutputUtc).TotalSeconds > 60 // AND the engine has gone silent — a real stall, not a legit long scan that's still emitting progress lines
					&& (now - lastWarnUtc).TotalSeconds > 180)
				{
					lastWarnUtc = now;
					double mbPerSec = used / 1024.0 / 1024.0 / Math.Max(1.0, operationStopwatch.Elapsed.TotalSeconds);
					int stalledMin = (int)Math.Max(1, (now - lastAdvanceUtc).TotalMinutes);
					string onScreen;
					if (engineCores > 0.5)
					{
						// The engine is pegging CPU with no disk writes: grinding through metadata / dedup on a large or
						// file-heavy image. This is slow, not dead — advise patience instead of blaming the drive.
						Log($"NOTE: the imaging engine is busy on CPU (~{engineCores * 100.0:F0}%) with no disk writes — building metadata / deduplicating a large or file-heavy image.");
						Log("This can take many minutes on installs with huge numbers of small files (dev caches, node_modules, .git). It is slow, not stalled.");
						onScreen = $"⚙ Engine busy (~{engineCores * 100.0:F0}% CPU), not writing yet — normal for very large / file-heavy images. Keep waiting; press Stop only if it never advances.";
					}
					else
					{
						Log($"WARNING: write has stalled (~{mbPerSec:F1} MB/s overall) — less than 200 MB written in the last {stalledMin} min.");
						Log("Likely causes: the target drive is too slow or nearly full (USB 2.0 port/hub, a slow/overheating QLC portable SSD, or a drive that is almost out of space), OR an unreadable file / bad sector on the source is stalling the read.");
						Log("Tips: use a USB 3.x port directly (no hub); use a larger/faster or emptier target; add a Defender exclusion for the target; or run 'chkdsk C: /scan' on the source.");
						onScreen = $"⚠ Stalled: no new data for {stalledMin} min (~{mbPerSec:F0} MB/s). The target may be too slow/full, or the source is hard to read — see the log. Keep waiting or press Stop.";
					}
					// Surface it ON SCREEN too — otherwise the frozen 'Scanning…/indexed' line looks like a dead app.
					_ = Dispatcher.BeginInvoke((Action)(() => { if (isBusy) StatusText.Text = onScreen; }));
				}
			}
			catch { }
			try { await Task.Delay(1500, token); }
			catch (TaskCanceledException) { break; }
		}
	}

	private static string BuildCaptureConfig()
	{
		return string.Join(Environment.NewLine, new[]
		{
			"[ExclusionList]",
			"\\$Recycle.Bin",
			"\\System Volume Information",
			"\\$Windows.~BT",       // Windows upgrade staging — can be several GB
			"\\$Windows.~BT\\*",
			"\\$Windows.~WS",       // Windows Setup workspace
			"\\$Windows.~WS\\*",
			"\\pagefile.sys",
			"\\hiberfil.sys",
			"\\swapfile.sys",
			"\\MEMORY.DMP",
			"\\Windows\\Temp\\*",
			"\\Windows\\Logs\\*",
			"\\Windows\\Panther\\*",
			"\\Windows\\Minidump\\*",
			"\\Windows\\LiveKernelReports\\*",
			"\\Windows\\System32\\LogFiles\\*",
			"\\Windows\\System32\\winevt\\Logs\\*",        // event logs — 200-500 MB, machine-specific, auto-rebuilt by Event Log service
			"\\Windows\\System32\\SRU\\*",                 // SRUDB.dat System Resource Usage DB — 100+ MB, machine-specific, auto-rebuilt
			"\\Windows\\SoftwareDistribution\\Download\\*",
			"\\Windows\\SoftwareDistribution\\DataStore\\*",  // DataStore.edb (~100-200 MB) + Logs — machine-specific WU state, auto-rebuilt
			"\\Windows\\Prefetch\\*",
			"\\ProgramData\\Microsoft\\Windows\\WER\\*",
			"\\ProgramData\\Microsoft\\Windows\\DeliveryOptimization\\Cache\\*",
			"\\ProgramData\\Microsoft\\Search\\Data\\*",    // Windows Search index — 1-4 GB, machine-specific, auto-rebuilt by WSearch service
			"\\ProgramData\\Package Cache\\*",
			// --- Developer / build CACHES under the user profile: regenerable, machine-specific, large file counts.
			//     Anchored to cache locations only — deliberately NOT bare names like "node_modules"/".vs", which
			//     would also strip the copies bundled inside installed apps (VS Code, Slack, …) under Program Files
			//     and break them on the clone. ---
			"\\Users\\*\\.nuget\\packages\\*",           // NuGet package cache — restore with 'dotnet restore'
			"\\Users\\*\\AppData\\Local\\npm-cache\\*",
			"\\Users\\*\\AppData\\Roaming\\npm-cache\\*",
			"\\Users\\*\\AppData\\Local\\pip\\Cache\\*",
			"\\Users\\*\\.cargo\\registry\\*",           // Rust crate cache
			"\\Users\\*\\.cargo\\git\\*",
			// --- Third-party antivirus DATA / quarantine: self-protected (they lock the scan and stall the capture),
			//     machine-specific, and auto-rebuilt. NOT their \Program Files\ binaries, which the clone still needs. ---
			"\\ProgramData\\Bitdefender\\*",
			"\\ProgramData\\Kaspersky Lab\\*",
			"\\ProgramData\\Norton\\*",
			"\\ProgramData\\NortonLifeLock\\*",
			"\\ProgramData\\ESET\\*",
			"\\ProgramData\\AVAST Software\\*",
			"\\ProgramData\\AVG\\*",
			"\\ProgramData\\McAfee\\*",
			"\\ProgramData\\Malwarebytes\\*",
			"\\ProgramData\\NVIDIA Corporation\\Downloader\\*",
			"\\AMD\\*",
			"\\Program Files\\dotnet\\packs\\Microsoft.NET.Runtime.MonoAOTCompiler.Task",
			"\\Program Files\\dotnet\\packs\\Microsoft.NET.Runtime.MonoAOTCompiler.Task\\*",
			"\\Users\\*\\AppData\\Local\\Temp\\*",
			"\\Users\\*\\AppData\\Local\\Microsoft\\Windows\\INetCache\\*",
			"\\Users\\*\\AppData\\Local\\Microsoft\\Windows\\WebCache\\*",
			"\\Users\\*\\AppData\\Local\\Microsoft\\Windows\\Explorer\\thumbcache_*.db",
			"\\Users\\*\\AppData\\Local\\Microsoft\\Edge\\User Data\\Default\\Cache\\*",
			"\\Users\\*\\AppData\\Local\\Microsoft\\Edge\\User Data\\Default\\Code Cache\\*",
			"\\Users\\*\\AppData\\Local\\Microsoft\\Edge\\User Data\\Default\\GPUCache\\*",
			"\\Users\\*\\AppData\\Local\\Google\\Chrome\\User Data\\Default\\Cache\\*",
			"\\Users\\*\\AppData\\Local\\Google\\Chrome\\User Data\\Default\\Code Cache\\*",
			"\\Users\\*\\AppData\\Local\\Google\\Chrome\\User Data\\Default\\GPUCache\\*",
			"\\Users\\*\\AppData\\Local\\BraveSoftware\\Brave-Browser\\User Data\\Default\\Cache\\*",
			"\\Users\\*\\AppData\\Local\\BraveSoftware\\Brave-Browser\\User Data\\Default\\Code Cache\\*",
			"\\Users\\*\\AppData\\Local\\Mozilla\\Firefox\\Profiles\\*\\cache2\\*",
			"\\Users\\*\\AppData\\Local\\Packages\\*\\AC\\Temp\\*"
		}) + Environment.NewLine;
	}

	private long GetCurrentWindowsUsedBytes()
	{
		string systemDrive = Environment.GetEnvironmentVariable("SystemDrive") ?? "C:";
		DriveInfo driveInfo = new DriveInfo(systemDrive);
		return Math.Max(0L, driveInfo.TotalSize - driveInfo.AvailableFreeSpace);
	}

	// Finds the OTHER data partitions on the same physical disk as Windows (e.g. a D: data partition):
	// NTFS, has a drive letter, not the system drive. These can optionally be cloned alongside Windows.
	private async Task<List<SourceDataPartition>> GetSourceDataPartitionsAsync()
	{
		var result = new List<SourceDataPartition>();
		string sys = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:").TrimEnd(':');
		string script =
			"$sys='" + sys + "'; " +
			"$d=(Get-Partition -DriveLetter $sys -ErrorAction SilentlyContinue).DiskNumber; " +
			"Get-Partition -DiskNumber $d -ErrorAction SilentlyContinue | Where-Object { $_.DriveLetter -and ([string]$_.DriveLetter) -ne $sys } | ForEach-Object { " +
			"$v=Get-Volume -DriveLetter $_.DriveLetter -ErrorAction SilentlyContinue; " +
			"if ($v -and $v.FileSystem -eq 'NTFS') { [pscustomobject]@{ Letter=[string]$_.DriveLetter; Label=$v.FileSystemLabel; Used=($v.Size-$v.SizeRemaining); Size=$v.Size } } } | ConvertTo-Json -Compress";
		string json;
		try { json = (await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(script))).Trim(); }
		catch { return result; }
		if (string.IsNullOrWhiteSpace(json)) return result;
		try
		{
			using JsonDocument doc = JsonDocument.Parse(json.StartsWith("[") ? json : "[" + json + "]");
			foreach (JsonElement el in doc.RootElement.EnumerateArray())
			{
				string letterStr = el.TryGetProperty("Letter", out var l) ? l.GetString() ?? "" : "";
				if (letterStr.Length == 0) continue;
				char letter = char.ToUpperInvariant(letterStr[0]);
				string label = el.TryGetProperty("Label", out var lb) && lb.ValueKind == JsonValueKind.String ? lb.GetString() ?? "" : "";
				long used = el.TryGetProperty("Used", out var u) && u.TryGetInt64(out long uv) ? uv : 0;
				long size = el.TryGetProperty("Size", out var s) && s.TryGetInt64(out long sv) ? sv : 0;
				result.Add(new SourceDataPartition(letter, label, used, size));
			}
		}
		catch { }
		return result;
	}

	/// <summary>
	/// Runs the checks the Start button requires. Returns false when the drive is refused, having already
	/// told the user why.
	///
	/// It used to THROW the health refusal, and StartButton_Click's try has only a finally - so nothing
	/// caught it and App's DispatcherUnhandledException handler took over: refusing to write to an
	/// unhealthy drive answered with the crash dialog ("DriveForge hit an unexpected error"), a path to
	/// crash.log and an invitation to open an issue, all in English. A refusal now reads like the four
	/// refusals above it in StartButton_Click: a plain translated message, and no operation.
	/// </summary>
	private async Task<bool> RunRequiredPreflightAsync(DiskItem disk)
	{
		Log("Preflight: checking disk type, health, space, and speed.");
		UpdateDiskSummary();
		if (!speedResults.ContainsKey(disk.Number))
		{
			await RunSpeedTestAsync(auto: true);
		}
		if (!string.Equals(disk.HealthStatus, "Healthy", StringComparison.OrdinalIgnoreCase) && !string.Equals(disk.HealthStatus, "Unknown", StringComparison.OrdinalIgnoreCase))
		{
			MessageBox.Show(string.Format(L("PfHealthNotOk"), disk.RawHealth), "DriveForge",
				MessageBoxButton.OK, MessageBoxImage.Warning);
			return false;
		}
		return true;
	}

	// Health gate before the destructive diskpart 'clean': reads SMART/reliability counters and, if the
	// target shows signs of wear or failure, asks the user to confirm before erasing it. A clone can
	// "succeed" on paper yet be unbootable on a dying USB stick — a well-known Windows-To-Go failure mode.
	// Returns true to proceed, false to abort. Never blocks when SMART is simply unavailable (many USB
	// bridges do not expose it).
	private async Task<bool> ConfirmTargetHealthAsync(DiskItem disk)
	{
		string report;
		try
		{
			report = await GetSmartDetailsAsync(disk);
		}
		catch
		{
			// Cannot read SMART — do not block, but STILL re-verify the target's identity right before the wipe.
			return await VerifyTargetDiskUnchangedAsync(disk);
		}

		var warnings = new List<string>();
		string health = ExtractReportValue(report, "HealthStatus");
		// Test the BAD values FIRST. "Unhealthy" CONTAINS "Healthy", so the old `!health.Contains("Healthy")` test was
		// false for it and this gate — the last thing standing in front of a destructive wipe — was structurally blind to
		// the one status that means the storage stack has already declared the media failed. MSFT_PhysicalDisk.HealthStatus
		// is Healthy / Warning / Unhealthy, so only "Warning" was ever caught. IsHealthy() already orders it this way.
		if (!string.IsNullOrWhiteSpace(health)
			&& (health.Contains("Unhealthy", StringComparison.OrdinalIgnoreCase)
				|| health.Contains("Degraded", StringComparison.OrdinalIgnoreCase)
				|| health.Contains("Warning", StringComparison.OrdinalIgnoreCase)
				|| health.Contains("Fail", StringComparison.OrdinalIgnoreCase)
				|| (!health.Contains("Healthy", StringComparison.OrdinalIgnoreCase)
					&& !health.Contains("Unknown", StringComparison.OrdinalIgnoreCase))))
		{
			warnings.Add(L("SmHealth") + ": " + health);
		}

		string wearText = ExtractReportValue(report, "Wear");
		if (int.TryParse(wearText, out int wear) && wear >= 80)
		{
			warnings.Add(L("SmWear") + $": {wear}%");
		}

		string readErrText = ExtractReportValue(report, "ReadErrorsTotal");
		if (long.TryParse(readErrText, out long readErrors) && readErrors > 0)
		{
			warnings.Add(L("SmReadTotal") + $": {readErrors:N0}");
		}

		string writeErrText = ExtractReportValue(report, "WriteErrorsTotal");
		if (long.TryParse(writeErrText, out long writeErrors) && writeErrors > 0)
		{
			warnings.Add(L("SmWriteTotal") + $": {writeErrors:N0}");
		}

		if (long.TryParse(ExtractReportValue(report, "ReadErrorsUncorrected"), out long ruc) && ruc > 0) warnings.Add(L("SmReadUnc") + $": {ruc:N0}");
			if (long.TryParse(ExtractReportValue(report, "WriteErrorsUncorrected"), out long wuc) && wuc > 0) warnings.Add(L("SmWriteUnc") + $": {wuc:N0}");
			if (warnings.Count == 0)
		{
			Log("Target health gate: SMART/reliability counters look OK.");
			// Re-verify the target's size+serial immediately before the caller's diskpart wipe: this is the LAST gate,
			// and the target could have been renumbered since the primary confirm (ISO mount / disk hot-plug in between).
			return await VerifyTargetDiskUnchangedAsync(disk);
		}

		string details = string.Join("\n- ", warnings);
		Log("Target health gate flagged the drive: " + string.Join("; ", warnings));
		if (headlessRun) { Log("Headless run: proceeding despite health warnings."); return true; }
		// "This operation", not "Cloning": this gate is shared by the clone, the Windows-USB build and all
		// three restore paths, so naming one of them was wrong four times out of five.
		MessageBoxResult choice = MessageBox.Show(
			string.Format(L("MbTargetHealthWarn"), details, disk.Number, disk.FriendlyName),
			L("MbTargetHealthTitle"),
			MessageBoxButton.YesNo,
			MessageBoxImage.Warning,
			MessageBoxResult.No); // default to the SAFE button (safety contract) — Enter/Space must NOT erase the drive
		if (choice != MessageBoxResult.Yes) return false;
		// This modal can sit open a while, and a failing USB (the very reason it's shown) can drop off the bus and let
		// Windows hand its disk number to another drive. Re-verify size+serial right before the caller's diskpart wipe.
		return await VerifyTargetDiskUnchangedAsync(disk);
	}

	private bool HasEnoughSpace(DiskItem disk, out string message)
	{
		long required = EstimateRequiredBytes();
		if (required > 0 && disk.Size < required)
		{
			// ErrDriveTooSmall, not a second copy of it in English. This is the FIRST refusal the Create-USB
		// screen can show: it runs in StartButton_Click, before the flow that carries the translated one, so
		// the refusal a person actually meets was the untranslated copy and the key was unreachable for this
		// path. Its tail - "nothing was changed, the drive was not formatted" - is true here too, because
		// this gate runs before anything is touched.
		message = string.Format(L("ErrDriveTooSmall"), FormatBytes(required), FormatBytes(disk.Size));
			return false;
		}
		message = "";   // never read: the caller only shows this when the answer is false
		return true;
	}

	// A VHD/VHDX file IS its provisioned size - a fixed one from the moment it is created, an expandable
	// one from its high-water mark, which does not shrink when the contents do. Every estimate taken from
	// a file length needs to know this, and the two that exist disagreed: EstimateRequiredBytes spelt the
	// fact out in a comment and acted on it, while ConfirmOperationSummary multiplied the same file by 3 as
	// though it were a compressed archive - so the last dialog before the disk is erased announced a 256 GB
	// image holding 60 GB as 768 GB of work. One owner, asked by both.
	private static bool ImageFileSizeIsItsProvisionedSize(string path)
	{
		string ext = Path.GetExtension(path).ToLowerInvariant();
		return ext == ".vhd" || ext == ".vhdx";
	}

	// How much room an image install needs on the target. There were TWO answers to this question
	// inside one run, 24 GiB apart: this gate returned a flat 64 GiB, while the data-partition sizer a
	// few lines into CreateWindowsToGoFromImageAsync used max(40 GiB, image * 3 + 8 GiB) and wrote down
	// why. The one with the reason wins, and both ask here now.
	//
	// What the flat 64 GiB cost: this app's "GB" is GiB, so 64 GB meant 68.7e9 bytes, and a nominal
	// 64 GB stick is 64.0e9 bytes = 59.6 GiB. EVERY 64 GB drive - the commonest size bought for this
	// job - was refused outright, with "Needed: 64.0 GB" under it. Measured on hardware: a 60 GiB
	// target refused for an image that, applied with Compact, occupies 13.57 GB (Windows 11 Pro 26H2).
	// 64 GiB is Microsoft's figure for system storage on a NORMAL install; it is not what a portable
	// Windows needs, and it was never what this image writes.
	//
	// The 40 GiB floor is kept deliberately: an installed Windows needs room to take updates and hold a
	// pagefile, so the floor is about running, not about copying. It still refuses a nominal 32 GB stick
	// (29.8 GiB), which is a judgement the measurement above is now available to revisit.
	// The floor, on its own name because it answers its own question: how much room an installed Windows
	// needs in order to RUN - updates, a pagefile, temp - as opposed to how much the copy needs in order
	// to land. Three places had this as a flat 64 GiB and one of them was found by the rule, not by
	// reading. 64 GiB is 68.7e9 bytes, which no drive sold as 64 GB (64.0e9 = 59.6 GiB) can satisfy.
	private static long MinimumWindowsTargetBytes() => 40L * 1024L * 1024L * 1024L;

	private static long EstimateImagePayloadBytes(long imageFileBytes)
	{
		return Math.Max(MinimumWindowsTargetBytes(), imageFileBytes * 3 + 8L * 1024L * 1024L * 1024L);
	}

	private long EstimateRequiredBytes()
	{
		long margin = 12L * 1024L * 1024L * 1024L;
		if (ModeBox.SelectedIndex == ModeCloneCurrentWindows || ModeBox.SelectedIndex == ModeCloneInternal)
		{
			// Same floor, same place: the clone's own number (the data it will copy, plus headroom) is the one
			// with a reason, and the floor only has to catch a used-bytes read that failed.
			return Math.Max(MinimumWindowsTargetBytes(), GetCurrentWindowsUsedBytes() + margin);
		}
		if (ModeBox.SelectedIndex == ModeRestoreSavedClone && !string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath))
		{
			// NOT for a VHD/VHDX. A fixed-size image's FILE is its full provisioned size, and an expandable one keeps
			// its high-water mark after the contents shrink - so a 256 GB image holding 60 GB was refused for a
			// 128 GB drive it fits on easily, with "the selected drive is too small". RestoreVhdxToDriveAsync says
			// exactly this in its own comment and defers the check to after the read-only attach, where the real
			// used size is known - and this gate, which runs first, made that deferral unreachable.
			if (ImageFileSizeIsItsProvisionedSize(sourcePath)) return 0L;
			return new FileInfo(sourcePath).Length + margin;
		}
		// The image install. Mounting has not happened yet here, so this is the length of the file the
		// person picked (an .iso) rather than the install.wim inside it - which reaches the same answer for
		// every real image, because of the floor.
		long pickedBytes = 0;
		try
		{
			if (!string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath))
				pickedBytes = new FileInfo(sourcePath).Length;
		}
		catch { }
		return EstimateImagePayloadBytes(pickedBytes);
	}

	private static string BuildWindowsToGoDiskpartScript(int diskNumber, char bootLetter, char windowsLetter, int windowsSizeMb = 0, char dataLetter = '\0')
	{
		var lines = new List<string>
		{
			$"select disk {diskNumber}",
			// `clean` is NOT in this script, on purpose: inside a script a refused clean aborts every line after
			// it, so the stick is left emptied with nothing created on it. The caller empties the disk first,
			// through CleanDiskAsync, which checks the result and escalates instead of giving up.
			// noerr because `convert mbr` has nothing to convert on a just-cleaned disk and refuses on some builds,
			// aborting everything below. Tolerating it is safe HERE and only here: MBR is the layout this script
			// wants, and MBR is exactly what `create partition` falls back to on an uninitialised disk. Do not copy
			// this to a `convert gpt` — there the fallback is MBR too, which is the wrong answer, silently.
			"convert mbr noerr",
			"create partition primary size=300 align=1024",
			"format quick fs=fat32 label=\"WINTOGO\"",
			"active",
			$"assign letter={bootLetter}",
			windowsSizeMb > 0 ? $"create partition primary size={windowsSizeMb} align=1024" : "create partition primary align=1024",
			// 64K NTFS clusters: far fewer metadata updates for the many-small-file Windows apply => faster write on
			// USB (a Windows-To-Go staple). Windows boots fine from 64K; the only tradeoff is a little slack space and
			// that classic NTFS-compressed files restore uncompressed (Windows uses cluster-independent WOF anyway).
			"format quick fs=ntfs unit=64K label=\"Windows\"",
			$"assign letter={windowsLetter}"
		};
		if (windowsSizeMb > 0 && dataLetter != '\0')
		{
			lines.Add("create partition primary align=1024");
			lines.Add("format quick fs=ntfs label=\"Data\"");
			lines.Add($"assign letter={dataLetter}");
		}
		lines.Add("exit");
		return string.Join(Environment.NewLine, lines);
	}

	private static string BuildDetachVhdxDiskpartScript(string vhdPath)
	{
		return string.Join(Environment.NewLine, new string[3]
		{
			$"select vdisk file=\"{vhdPath}\"",
			"detach vdisk",
			"exit"
		});
	}
	private async Task DetachVhdxAsync(string vhdPath)
	{
		string detachScriptPath = Path.Combine(Path.GetTempPath(), $"driveforge-detach-vhdx-{Guid.NewGuid():N}.txt");
		try
		{
			await File.WriteAllTextAsync(detachScriptPath, BuildDetachVhdxDiskpartScript(vhdPath), Encoding.ASCII);
			await RunProcessAsync("diskpart.exe", "/s \"" + detachScriptPath + "\"", allowFailure: true);
			// Belt-and-suspenders: a diskpart "detach vdisk" can silently fail (e.g. a shell handle from a
			// double-click still holds the volume). Clear any mount diskpart missed with the native VirtDisk API.
			// We deliberately do NOT probe the file with an exclusive open afterward: a transient antivirus / Search
			// indexer read handle on the freshly-closed .vhdx would fail that probe and raise a FALSE "still locked"
			// alarm even though the mount is fully gone — and a later "Restore from VHDX" self-heals regardless, since
			// it pre-cleans any leftover mount (TryDetachByPath) before it attaches.
			VirtDisk.TryDetachByPath(vhdPath);
			Log("VHDX detached: " + vhdPath);
		}
		finally
		{
			if (File.Exists(detachScriptPath))
			{
				TryDeleteFile(detachScriptPath);
			}
		}
	}

	// Inbox storage + USB controller drivers that must be BOOT-START (Start=0) for a portable Windows
	// to mount its system volume on arbitrary hardware. By default Windows only boot-starts the storage
	// driver of the machine it was installed on; on a different PC the boot disk's controller driver is
	// loaded too late → 0x7B INACCESSIBLE_BOOT_DEVICE. Forcing this set to boot-start is the core
	// "Windows To Go portability" fix (a standard universal-hardware boot service).
	private static readonly string[] UniversalBootStorageDrivers = new[]
	{
		// AHCI / SATA / NVMe / IDE / generic storage port
		"storahci", "storport", "stornvme", "nvme", "msahci", "pciide", "atapi", "intelide", "intelpep",
		"sdstor", "sdbus", "spaceport", "rdyboost", "EhStorClass",
		// RAID / SCSI controllers (Intel RST, AMD, LSI/Broadcom, NVIDIA, VIA, SiS, HP, Marvell, VMs)
		"iaStorV", "iaStorAV", "iaStorAVC", "iaStorAC", "amdsata", "amdxata", "amdide", "aliide", "cmdide", "viaide",
		"LSI_SAS", "LSI_SAS2i", "LSI_SAS3i", "LSI_SCSI", "megasas", "megasas2i", "megasas35i",
		"percsas2i", "percsas3i", "nvraid", "nvstor", "vsmraid", "sisraid2", "sisraid4", "arcsas",
		"HpSAMD", "SmartSAMD", "stexstor", "vstxraid", "vmbus", "vmci", "storvsc", "3ware",
		// USB controller stack + USB mass storage (essential for booting from a USB drive/enclosure)
		"usbohci", "usbuhci", "usbehci", "usbxhci", "USBXHCI", "usbhub", "usbhub3", "usbccgp", "usbport",
		"usbstor", "USBSTOR", "UASPStor", "uaspstor",
		// disk / volume / snapshot / mount / BitLocker filter stack
		"disk", "partmgr", "volmgr", "volmgrx", "volsnap", "mountmgr", "fvevol"
	};

	private string CreateWinPeCloneKit()
	{
		string text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "DriveForge-FullCloneKit-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
		Directory.CreateDirectory(text);
		File.WriteAllText(Path.Combine(text, "README.txt"), "DriveForge Current Computer Clone Helper\n\nWhy this exists:\nThe safest complete copy of the current computer must be captured outside the Windows that is currently running.\nThese helper files create a full clone file (.ffu) from Windows PE.\n\nRecommended workflow:\n1. Boot into Windows PE.\n2. Run 01-create-full-clone-file.cmd.\n3. Save the full clone file to a separate external drive with enough free space.\n4. Boot back into Windows.\n5. Open DriveForge, choose \"Restore a full computer clone\", select the .ffu file, and restore it to the target USB/SSD.\n\nWarning:\nThe restore script and DriveForge restore mode format the selected destination disk.", Encoding.UTF8);
		File.WriteAllText(Path.Combine(text, "01-create-full-clone-file.cmd"), "@echo off\nsetlocal\ntitle DriveForge - Create full clone file\necho.\necho This script must be run from Windows PE as administrator.\necho It creates a complete clone file. Do not save it to the same disk you are cloning.\necho.\necho Available disks:\nwmic diskdrive get index,model,size\necho.\nset /p SRC=Enter source disk number to capture:\nset /p OUT=Enter full clone file path, for example E:\\CurrentWindows.ffu:\necho.\necho Capturing PhysicalDrive%SRC% to %OUT%\ndism /Capture-FFU /ImageFile:\"%OUT%\" /CaptureDrive:\\\\.\\PhysicalDrive%SRC% /Name:\"DriveForge Full Disk Clone\" /Description:\"Captured by DriveForge from WinPE\"\nif errorlevel 1 goto failed\necho.\necho Optimizing full clone file...\ndism /Optimize-FFU /ImageFile:\"%OUT%\"\nif errorlevel 1 goto failed\necho.\necho Capture completed.\npause\nexit /b 0\n:failed\necho.\necho Capture failed.\npause\nexit /b 1", Encoding.ASCII);
		File.WriteAllText(Path.Combine(text, "02-restore-full-clone-to-disk.cmd"), "@echo off\nsetlocal\ntitle DriveForge - Restore full clone to disk\necho.\necho WARNING: This will format the destination disk.\necho.\nwmic diskdrive get index,model,size\necho.\nset /p FFU=Enter full clone file path:\nif \"%FFU%\"==\"\" (echo No clone file path entered. & pause & exit /b 1)\nset /p DST=Enter destination disk number:\nif \"%DST%\"==\"\" (echo No destination disk number entered. & pause & exit /b 1)\necho.\necho You are about to restore %FFU% to PhysicalDrive%DST%.\nchoice /m \"Format destination disk and continue\"\nif errorlevel 2 exit /b 1\ndism /Apply-FFU /ImageFile:\"%FFU%\" /ApplyDrive:\\\\.\\PhysicalDrive%DST%\nif errorlevel 1 goto failed\necho.\necho Apply completed.\npause\nexit /b 0\n:failed\necho.\necho Apply failed.\npause\nexit /b 1", Encoding.ASCII);
		return text;
	}

	private async Task<List<DiskItem>> GetDisksAsync()
	{
		string value = DiskQuery.EnumerationScript;
		string raw = await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(value));
		string text = ExtractJsonPayload(raw);
		// Distinguish "enumerated zero disks" from "no JSON ever came back". PowerShell exits 0 when a cmdlet in a
		// non-final statement does not exist, so on a WinPE image with WinPE-PowerShell but WITHOUT WinPE-StorageWMI
		// — or a box whose Virtual Disk service is broken — `Get-Disk` errors non-terminatingly, nothing is written to
		// stdout, RunProcessCaptureAsync does not throw, and ExtractJsonPayload falls back to "[]". That was then
		// treated as a perfectly successful scan of a machine with no disks: empty picker, "Ready" in the status bar,
		// no error, no retry, and the only clue buried in the log. Throw instead, so the caller's honest failure path
		// (error status + bounded auto-retry) runs. A real machine running Windows always has at least one disk.
		if (text == "[]" && !raw.TrimStart().StartsWith("[") && !raw.TrimStart().StartsWith("{"))
			throw new UserFacingException(L("ErrNoDiskInfo") + Environment.NewLine + Environment.NewLine + L("ErrDetail") + Environment.NewLine + raw.Trim());
		List<DiskItem> list = DiskQuery.Parse(text)
			.Select(d => new DiskItem(d.Number, d.FriendlyName, d.BusType, d.MediaType, d.HealthStatus, d.OperationalStatus, d.Size, d.PartitionStyle, d.IsSystem, d.DriveLetters) { Serial = d.Serial, DevicePath = d.DevicePath })
			.ToList();
		// System / currently-running disks are SHOWN (so diagnostics, recover, clean traces and clone-as-source work
		// on them) but sorted LAST so a safe non-system disk stays the default selection. Every destructive path
		// (StartButton target, Format, Wipe, Shred, Partition, Capacity, Test boot, Multi-boot) independently blocks
		// disk.IsSystem, so making them visible cannot format/erase the running Windows.
		return (from disk in list
			orderby disk.IsSystem, disk.IsLikelyUsbOrExternal descending, disk.Number
			select disk).ToList();
	}

	private async Task<string> MountIsoAsync(string path)
	{
		string value = "Mount-DiskImage -ImagePath " + PsQuote(path) + " -PassThru | Get-Volume | Where-Object DriveLetter | Select-Object -First 1 -ExpandProperty DriveLetter";
		string text = (await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(value))).Split(new char[2] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? "";
		if (text.Length == 0)
		{
			throw new UserFacingException(L("ErrIsoMountFailed"));
		}
		Log("ISO mounted at " + text + ":\\");
		return text + ":\\";
	}

	private async Task TryUnmountIsoAsync(string path)
	{
		try
		{
			string value = "Dismount-DiskImage -ImagePath " + PsQuote(path);
			await RunProcessAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(value), allowFailure: true);
			Log("ISO unmounted.");
		}
		catch (Exception ex)
		{
			Log("ISO unmount skipped: " + ex.Message);
		}
	}

	private static string FindInstallImage(string root)
	{
		string text = Path.Combine(root, "sources", "install.wim");
		string text2 = Path.Combine(root, "sources", "install.esd");
		if (File.Exists(text))
		{
			return text;
		}
		if (File.Exists(text2))
		{
			return text2;
		}
		throw new UserFacingIoException(L("ErrNoInstallImage"));
	}

	private async Task<List<EditionItem>> GetImageEditionsAsync(string imageFile)
	{
		string obj = await RunProcessCaptureAsync("dism.exe", "/English /Get-WimInfo /WimFile:\"" + imageFile + "\"");
		List<EditionItem> list = new List<EditionItem>();
		int num = 0;
		string[] array = obj.Split(new char[2] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
		foreach (string input in array)
		{
			Match match = Regex.Match(input, "^\\s*Index\\s*:\\s*(\\d+)", RegexOptions.IgnoreCase);
			if (match.Success)
			{
				num = int.Parse(match.Groups[1].Value);
				continue;
			}
			Match match2 = Regex.Match(input, "^\\s*Name\\s*:\\s*(.+)", RegexOptions.IgnoreCase);
			if (match2.Success && num > 0)
			{
				list.Add(new EditionItem(num, match2.Groups[1].Value.Trim()));
				num = 0;
			}
		}
		return list;
	}

	private char GetFreeDriveLetter(params char[] reserved)
	{
		HashSet<char> hashSet = (from drive in DriveInfo.GetDrives()
			select char.ToUpperInvariant(drive.Name[0])).Concat(reserved.Select(char.ToUpperInvariant)).ToHashSet();
		for (char c = 'Z'; c >= 'G'; c = (char)(c - 1))
		{
			if (!hashSet.Contains(c))
			{
				return c;
			}
		}
		throw new UserFacingException(L("ErrNoDriveLetters"));
	}

	private string lastReportPath = "";

	// Flush + eject the selected drive so the user can unplug it safely (USB / external).
	private async void EjectDrive_Click(object sender, RoutedEventArgs e)
	{
		if (isBusy) { MessageBox.Show(L("MsgBusyWait"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (!(DiskBox.SelectedItem is DiskItem disk)) { MessageBox.Show(L("Mb017"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation); return; }
		if (disk.IsSystem) { MessageBox.Show(L("Mb018"), "DriveForge", MessageBoxButton.OK, MessageBoxImage.Hand); return; }
		try
		{
			await EjectDiskAsync(disk.Number);
			MessageBox.Show(L("Mb019"),
				"DriveForge", MessageBoxButton.OK, MessageBoxImage.Information);
			await RefreshDisksAsync();
		}
		catch (Exception ex)
		{
			ShowError(L("ErrEject"), ex);
		}
	}

	// ---------- Recover deleted files (native NTFS undelete) ----------

	private void ShowRecoverView()
	{
		if (LeftPanelScroll == null) return;
		_toolsView = false;
		LeftPanelScroll.Visibility = Visibility.Collapsed;
		DiagnosticPanel.Visibility = Visibility.Collapsed;
		if (MultiBootPanel != null) MultiBootPanel.Visibility = Visibility.Collapsed;
		if (ExportVhdxPanel != null) ExportVhdxPanel.Visibility = Visibility.Collapsed;
		if (DownloadIsoPanel != null) DownloadIsoPanel.Visibility = Visibility.Collapsed;
		if (RecoverPanel != null) RecoverPanel.Visibility = Visibility.Visible;
		if (CleanPanel != null) CleanPanel.Visibility = Visibility.Collapsed;
		StartButton.Visibility = Visibility.Collapsed;
		PauseButton.Visibility = Visibility.Collapsed;
		StopButton.Visibility = Visibility.Collapsed;
		StartHintText.Visibility = Visibility.Collapsed;
	}

	private void NavRecover_Click(object sender, RoutedEventArgs e)
	{
		ShowRecoverView();
		HighlightNav(NavRecover);
		PopulateRecoverVolumes();
		PopulateRecoverTypes();
	}

	/// <summary>
	/// Empties a disk - and, when Windows refuses halfway, does not walk away from a drive it has already
	/// emptied.
	///
	/// `clean` is diskpart asking VDS to zero the start and the end of the disk. Measured on a plain 4 GB USB
	/// flash drive: it is refused with ERROR_ACCESS_DENIED most times it runs while the stick still has a
	/// mounted volume, and the System log says why - "Cannot zero sectors on disk ... Error code: 5". What
	/// matters is the state it leaves behind: a canary file written before a refused clean was GONE after it,
	/// with zero partitions on the disk. So the flows reported a hex error code for an operation that had
	/// already destroyed the volume and created nothing to replace it - which is the same thing that happens
	/// to a user as the bug v4.4.3 exists to fix, reached by a different route.
	///
	/// Measured ways through, in the order used here: carry on when the table is already gone (it is, and the
	/// job can still be finished); then Clear-Disk, which reaches the disk through the storage provider
	/// instead of diskpart; then a second `clean`, which succeeds straight after a refused one. Two things
	/// that look like fixes are not, and are deliberately absent: dropping the drive letter first
	/// (mountvol /p) leaves the device answering ERROR_NOT_READY until it is physically unplugged, and
	/// `Set-Disk -IsOffline` is refused outright on removable media.
	/// </summary>
	private async Task<string> CleanDiskAsync(int diskNumber)
	{
		string script = DiskpartScript.CleanDisk(diskNumber);
		var log = new StringBuilder();
		bool refused = false;
		try { log.Append(await RunDiskpartAsync(script)); }
		catch (Exception ex) { refused = true; log.AppendLine(ex.Message); }

		int left = await PartitionCountAsync(diskNumber);
		if (left == 0)
		{
			// The refusal lands AFTER the partition table is gone. Stopping here is what handed the user an
			// emptied drive and an error code; the operation they asked for can still be carried out.
			if (refused) Log($"Disk {diskNumber}: clean reported an error, but the partition table is already gone - finishing the job instead of leaving the disk empty.");
			return log.ToString();
		}
		// Nothing to verify with and no error either: the exit code is all there is, as before.
		if (!refused && left < 0) return log.ToString();

		log.AppendLine($"[DriveForge] clean left {left} partition(s) on Disk {diskNumber} - trying Clear-Disk.");
		try
		{
			log.AppendLine(await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command "
				+ QuoteArgument($"Clear-Disk -Number {diskNumber} -RemoveData -RemoveOEM -Confirm:$false")));
		}
		catch (Exception ex) { log.AppendLine(ex.Message); }
		if (await PartitionCountAsync(diskNumber) == 0)
		{
			Log($"Disk {diskNumber}: emptied by Clear-Disk after diskpart was refused.");
			return log.ToString();
		}

		// A refused clean is followed by a successful one - measured, twice. Give the storage stack a moment.
		await Task.Delay(2000);
		log.AppendLine($"[DriveForge] Clear-Disk did not empty Disk {diskNumber} either - one more clean.");
		try { log.Append(await RunDiskpartAsync(script)); }
		catch (Exception ex) { log.AppendLine(ex.Message); }
		if (await PartitionCountAsync(diskNumber) == 0)
		{
			Log($"Disk {diskNumber}: emptied on the second clean.");
			return log.ToString();
		}

		throw new InvalidOperationException(string.Format(L("ErrCleanDisk"), diskNumber)
			+ Environment.NewLine + Environment.NewLine + log.ToString().Trim());
	}

	// The number of the biggest partition on a disk, once Windows has actually surfaced a volume for it,
	// or -1 if it never does. Only the repair below uses it, and only when diskpart has already created a
	// partition it could not format.
	private async Task<int> WaitForFormattablePartitionAsync(int diskNumber)
	{
		for (int i = 0; i < 30; i++)
		{
			try
			{
				string s = await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command "
					+ QuoteArgument($"$p = Get-Partition -DiskNumber {diskNumber} -ErrorAction SilentlyContinue | Where-Object {{ $_.Size -gt 64MB }} | Sort-Object Size | Select-Object -Last 1; if ($p -and (Get-Volume -Partition $p -ErrorAction SilentlyContinue)) {{ $p.PartitionNumber }}"));
				if (int.TryParse(s.Trim(), out int found) && found > 0) return found;
			}
			catch { }
			await Task.Delay(500);
		}
		return -1;
	}

	/// <summary>
	/// Creates the partition a flow asked for and formats it - and when diskpart creates the partition but
	/// cannot format it, finishes the job instead of leaving a drive carrying an unreadable volume.
	///
	/// Measured by driving the app on a plain USB flash drive, in roughly one run in three and only ever
	/// in a run where the partition style had to be rewritten first: `create partition primary` succeeds
	/// and the `format` on the next line answers "There is no volume selected". The volume for that
	/// partition exists 0.2 s later. The person is left with a volume that has no file system, a drive
	/// letter on it, and a hex code - the same shape of harm as the rest of this release.
	///
	/// The repair waits for the volume to exist rather than sleeping for a guessed interval, and formats
	/// the partition by the number Windows reports. Never a hardcoded 1: on a disk initialised as GPT,
	/// partition 1 is the 15 MB Microsoft Reserved partition and formatting that would be wrong.
	/// </summary>
	private async Task<string> CreateAndFormatAsync(int diskNumber, string fs, string label)
	{
		string create = DiskpartScript.CreateAndFormatPrimary(diskNumber, "", fs, label);
		try { return await RunDiskpartAsync(create); }
		catch (Exception ex)
		{
			int part = await WaitForFormattablePartitionAsync(diskNumber);
			if (part < 0) throw;   // nothing was created, or Windows never surfaced it - that is a real failure
			Log($"Disk {diskNumber}: diskpart created the partition but could not format it; formatting partition {part} now that its volume exists.");
			return ex.Message + Environment.NewLine + await RunDiskpartAsync(
				DiskpartScript.FormatPartition(diskNumber, part, fs, label));
		}
	}

	private async Task<bool> EnsureDiskPartitionStyleAsync(int diskNumber, string style)
	{
		async Task<string> Current() => (await RunProcessCaptureAsync("powershell.exe",
			"-NoProfile -Command " + QuoteArgument($"(Get-Disk -Number {diskNumber}).PartitionStyle"))).Trim();

		string now = await Current();
		// A lenient build may already have done it, and Initialize-Disk refuses a disk that is not RAW.
		if (string.Equals(now, style, StringComparison.OrdinalIgnoreCase)) return true;
		if (now.Length == 0 || now.Equals("RAW", StringComparison.OrdinalIgnoreCase))
		{
			await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command "
				+ QuoteArgument($"Initialize-Disk -Number {diskNumber} -PartitionStyle {style} -Confirm:$false"));
			now = await Current();
		}
		else if (await PartitionCountAsync(diskNumber) == 0)
		{
			// An emptied disk does not have to read RAW. Measured on a plain USB flash drive: after a clean that
			// removed everything, Get-Disk still answered MBR with zero partitions - and it is not a stale
			// reading, the host storage cache refresh agrees. Initialize-Disk then refuses the disk with "The
			// disk has already been initialized", so this method used to give up and report that Windows would
			// not give the drive a GPT table... on a drive that was blank by then. That is the same thing that
			// happens to a user as the bug this release is about, one step further along.
			//
			// Set-Disk writes the table on an already-initialised disk. It is gated on the disk having NO
			// partitions, so it can never rewrite the table of a disk that still holds something. The rescan
			// after it is not decorative: measured, a create+format issued straight afterwards failed with
			// ERROR_INVALID_PARAMETER and left an unformatted volume; with the rescan it succeeds and mounts.
			//
			// Zeroing the start of the disk to force RAW was tried and rejected: on that stick the table came
			// back as MBR with a partition in it, and every step after it failed.
			try
			{
				await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command "
					+ QuoteArgument($"Set-Disk -Number {diskNumber} -PartitionStyle {style}"));
				try { await RunDiskpartAsync(DiskpartScript.Rescan()); } catch { }
				await Task.Delay(2000);
			}
			catch (Exception ex) { Log($"Disk {diskNumber}: Set-Disk could not write a {style} table - {ex.Message}"); }
			now = await Current();
		}
		Log($"Disk {diskNumber}: partition style is '{now}' after asking for {style}.");
		return string.Equals(now, style, StringComparison.OrdinalIgnoreCase);
	}

	// Flush + eject all volumes of a physical disk via the Explorer "Eject" verb. Best-effort.
	private async Task EjectDiskAsync(int diskNumber)
	{
		string script =
			"$n=" + diskNumber + ";" +
			"$v=Get-Partition -DiskNumber $n -ErrorAction SilentlyContinue | Where-Object {$_.DriveLetter} | ForEach-Object {[string]$_.DriveLetter};" +
			"$sh=New-Object -ComObject Shell.Application;" +
			"foreach($l in $v){ try { $sh.Namespace(17).ParseName(\"$l`:\").InvokeVerb('Eject') } catch {} };" +
			"Start-Sleep -Milliseconds 600; 'OK:'+($v -join ',')";
		string outp = await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(script));
		Log("Eject requested for Disk " + diskNumber + ": " + outp.Trim());
	}

	// Logs and reports are written to the Desktop. Open it in Explorer.
	private void OpenLogsFolder_Click(object sender, RoutedEventArgs e)
	{
		try
		{
			Process.Start(new ProcessStartInfo("explorer.exe",
				Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)) { UseShellExecute = true });
		}
		catch (Exception ex)
		{
			ShowError(L("ErrLogsFolder"), ex);
		}
	}

	// Manually save the current session log to the Desktop (auto-save only happens on a failure). Lets the user grab a
	// full log after a SUCCESSFUL operation too, then opens Explorer with the saved file selected.
	private void SaveLog_Click(object sender, RoutedEventArgs e)
	{
		// The one caller that is a request, not a reaction: it must write even right after a Stop, which is
		// exactly when someone wants the log of what happened.
		string? path = SaveLogToDesktop(userAsked: true);
		if (path != null)
		{
			try { Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"") { UseShellExecute = true }); } catch { }
		}
		else
		{
			ShowError(L("ErrLogsFolder"), new UserFacingException(L("ErrLogWriteFailed")));
		}
	}

	// Flushes the file-system write cache of the given drive letters so the drive is safe to unplug
	// immediately after a clone (no programmatic eject, just a clean flush). Best-effort.
	private async Task FlushVolumesAsync(params char[] letters)
	{
		foreach (char letter in letters)
		{
			if (letter == '\0') continue;
			await RunProcessAsync("powershell.exe",
				"-NoProfile -Command " + QuoteArgument($"Write-VolumeCache -DriveLetter {letter}"),
				allowFailure: true);
		}
	}

	private void SetStage(string text, double progress)
	{
		StatusText.Text = text;
		_operationStatusText = text;   // so the flows that narrate their stages are cleaned up too, not just the quiet ones
		ProgressBar.Value = Math.Max(0.0, Math.Min(100.0, progress));
		Log(text);
	}

	// ---------- Keep the machine awake while an operation is running ----------
	// A wipe, clone, surface scan or backup can run for hours. If Windows idles into sleep or hibernation half-way
	// through, the operation dies with a disk left in an indeterminate state — a partially overwritten drive, a
	// half-written clone. So hold a power request for as long as ANY operation is in flight.
	//
	// Why PowerCreateRequest and not the older SetThreadExecutionState: the legacy call is per-THREAD (it must be
	// cleared from the exact thread that set it, and is dropped when that thread ends) and the OS keeps no count for
	// it, so overlapping/unbalanced calls have to be hand-tracked. A power request is a process-wide handle that any
	// thread can drive, the kernel refcounts it, and it carries a reason string that `powercfg /requests` prints — so
	// an admin asking "why won't this PC sleep?" gets a direct answer instead of a bare exe path.
	//
	// SystemRequired holds the system idle timer, which gates idle-sleep AND idle-hibernate — one flag covers both.
	// ExecutionRequired additionally stops Modern Standby from suspending the process once the screen goes dark.
	// DisplayRequired is deliberately NOT taken: the screen is allowed to turn off, only sleep is held off.
	//
	// Two things this CANNOT do, by OS design — do not promise them: it does not block a sleep the user ASKS for
	// (lid close, power button, Start > Sleep), and on a Modern Standby laptop running on BATTERY Windows terminates
	// the request 5 minutes after the sleep timeout expires regardless. Long jobs belong on mains power.
	private const uint PowerRequestContextVersion = 0;
	private const uint PowerRequestContextSimpleString = 0x1;
	private const int PowerRequestSystemRequired = 1;
	private const int PowerRequestExecutionRequired = 3;   // Windows 8+; ignored gracefully if refused

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern IntPtr PowerCreateRequest(ref ReasonContext context);
	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool PowerSetRequest(IntPtr powerRequest, int requestType);
	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool PowerClearRequest(IntPtr powerRequest, int requestType);

	private IntPtr _powerRequest = IntPtr.Zero;   // process-wide request handle, created on first use
	private bool _sleepBlocked;                   // mirrors whether the requests below are currently held
	private bool _powerSysHeld, _powerExecHeld;   // which request types actually took, so teardown clears only those
	// UNBIASED time, not wall-clock and not tick count. This feature cannot block a sleep the USER asks for, so a hold
	// genuinely can span a suspend — and both DateTime.UtcNow AND Environment.TickCount64 would count the hours the
	// machine spent asleep as time it was "kept awake", which is the opposite of the truth. (On .NET 10
	// Environment.TickCount64 is GetTickCount64, which IS biased; it only becomes unbiased on Windows in .NET 11.)
	// QueryUnbiasedInterruptTime excludes sleep by definition. Units are 100 ns — one TimeSpan tick.
	[DllImport("kernel32.dll")]
	private static extern bool QueryUnbiasedInterruptTime(out ulong unbiasedTime);

	private static long UnbiasedTicksNow()
	{
		if (QueryUnbiasedInterruptTime(out ulong t)) return (long)t;
		return Environment.TickCount64 * TimeSpan.TicksPerMillisecond;   // same units, biased — only if the call fails
	}

	private long _sleepBlockStartTicks;           // unbiased tick at the start of the CURRENT hold segment
	private long _sleepHeldTicks;                 // segments already banked, so a re-assert across a resume still totals correctly
	private bool _sleepReasserting;               // set by the resume path: keep the running total instead of restarting it
	private bool _powerUnavailableLogged;         // the "cannot keep this PC awake" note is worth saying once, not per operation

	// Re-derives the desired state from the busy flags instead of counting set/clear calls. That is deliberate:
	// SetBusy's true/false calls are NOT balanced across the app (the VHDX export re-asserts busy five times with one
	// matching release; the clone and several other flows release twice), so any counter would either stick above
	// zero and block sleep forever, or underflow and release mid-operation. Re-evaluating three booleans is immune to
	// both, and makes every redundant call a no-op.
	private void UpdateSleepBlock()
	{
		bool keepAwake = isBusy || _cleanBusy || _analyzerBusy;
		if (keepAwake == _sleepBlocked) return;
		if (keepAwake)
		{
			IntPtr h = EnsurePowerRequest();
			// Both failure modes report ONCE per session, not per operation: unreported, the feature would be silently
			// off forever; reported every time, a single affected machine gets one line per disk refresh, per USB
			// plug/unplug and per health read — which is the log-drowning the release-side threshold exists to avoid.
			if (h == IntPtr.Zero)
			{
				NotePowerRequestUnavailable("Windows would not create the keep-awake request");
				return;   // leave _sleepBlocked false so the next operation retries
			}
			_powerSysHeld = PowerSetRequest(h, PowerRequestSystemRequired);
			_powerExecHeld = PowerSetRequest(h, PowerRequestExecutionRequired);
			if (!_powerSysHeld && !_powerExecHeld)
			{
				// An administrator can neutralise power requests (powercfg /requestsoverride). Never fail the
				// operation over it — just say so, so a sleep mid-wipe is not a mystery afterwards.
				NotePowerRequestUnavailable("Windows refused the keep-awake request");
				return;
			}
			_sleepBlocked = true;
			// Do NOT announce the hold here. Every trivial operation transitions this — a disk refresh, a health
			// read, each USB plug/unplug — so logging on acquire buried the log in pairs of lines, starting with a
			// pair at startup before the user had done anything, which reads like a bug. Report it on release
			// instead, and only when the hold actually lasted long enough to have mattered.
			if (!_sleepReasserting) _sleepHeldTicks = 0;   // a fresh hold starts the total over; a resume re-assert continues it
			_sleepBlockStartTicks = UnbiasedTicksNow();
		}
		else
		{
			ReleasePowerRequest();
			_sleepBlocked = false;
			TimeSpan held = TimeSpan.FromTicks(Math.Max(0, _sleepHeldTicks + (UnbiasedTicksNow() - _sleepBlockStartTicks)));
			_sleepHeldTicks = 0;
			if (held >= TimeSpan.FromMinutes(1))
				Log($"Kept this PC awake for {FormatDuration(held)} while the operation ran; normal sleep behaviour is restored.");
		}
	}

	private void NotePowerRequestUnavailable(string what)
	{
		if (_powerUnavailableLogged) return;
		_powerUnavailableLogged = true;
		Log($"Note: {what} — this PC may still go to sleep during a long operation. Check `powercfg /requests` from an elevated prompt.");
	}

	private IntPtr EnsurePowerRequest()
	{
		if (_powerRequest != IntPtr.Zero) return _powerRequest;
		try
		{
			ReasonContext ctx = new ReasonContext
			{
				Version = PowerRequestContextVersion,
				Flags = PowerRequestContextSimpleString,
				SimpleReasonString = "DriveForge: a disk operation is running"
			};
			IntPtr h = PowerCreateRequest(ref ctx);
			// Failure is reported as INVALID_HANDLE_VALUE (-1), NOT a null handle.
			if (h == IntPtr.Zero || h == new IntPtr(-1)) return IntPtr.Zero;
			_powerRequest = h;
		}
		catch { return IntPtr.Zero; }   // unsupported OS — degrade to "the PC may sleep", never break the operation
		return _powerRequest;
	}

	private void ReleasePowerRequest()
	{
		if (_powerRequest == IntPtr.Zero) return;
		try
		{
			if (_powerExecHeld) { PowerClearRequest(_powerRequest, PowerRequestExecutionRequired); _powerExecHeld = false; }
			if (_powerSysHeld) { PowerClearRequest(_powerRequest, PowerRequestSystemRequired); _powerSysHeld = false; }
		}
		catch { }
	}

	// True only while a disk refresh is the thing holding the busy state. Anyone else raising busy takes ownership
	// from it, so a slow refresh cannot hand back a busy state that now belongs to a real operation.
	private bool _refreshOwnsBusy;
	private long _diskScanSeq;    // ticket handed to each disk scan
	private long _diskListScan;   // ticket of the scan whose results the disk lists currently hold
	private long _refreshBusyScan;   // ticket of the scan that holds busy, so only IT can hand the state back
	private int _silentRescanRetries;   // bounds the auto-retry after a failed device-change rescan

	// The last text an OPERATION put on the status line, so lowering busy can tell a line nobody cleaned up from
	// a verdict a flow deliberately left there. Written by SetBusy(true, ...) and by SetStage.
	private string _operationStatusText = "";

	private void SetBusy(bool busy, string? status = null)
	{
		if (busy) _refreshOwnsBusy = false;   // a real operation is taking over (RefreshDisksAsync re-claims after its own call)
		if (busy) _reportOffered = false;     // per OPERATION, not per session: one declined offer must not silence the rest
		if (busy) _progressNoEta = false;     // safety net: a throw between set and clear must not silence the ETA for good
		if (busy && !string.IsNullOrWhiteSpace(status)) _operationStatusText = status;
		isBusy = busy;
		StartButton.IsEnabled = !busy;
		CreateKitButton.IsEnabled = !busy;
		CheckDriveButton.IsEnabled = !busy;
		ToolStartButton.IsEnabled = !busy;
		PauseButton.IsEnabled = busy;
		StopButton.IsEnabled = busy;
		ToolPauseButton.IsEnabled = busy;
		ToolStopButton.IsEnabled = busy;
		if (!busy)
		{
			isPaused = false;
			ProgressBar.IsIndeterminate = false; // safety net: never leave an indeterminate op's bar spinning after it ends
			if (TaskbarInfo != null) TaskbarInfo.ProgressState = System.Windows.Shell.TaskbarItemProgressState.None;
			PauseButton.Content = L("BtnPause");
			ToolPauseButton.Content = L("BtnPause");
			activeProcess = null;
			// A user Stop aborts the operation partway through — leave the bar at its last (partial) percentage looked
			// stuck/broken for every subsequent idle moment (only a handful of handlers reset it themselves). A
			// successful/failed-but-not-stopped completion is NOT touched here: several handlers deliberately set the
			// bar to 100% and call SetBusy(false) BEFORE showing their "done" dialog, and resetting it here would make
			// that 100% flash back to 0 before the user ever sees it.
			// Reset the WHOLE row, not just the bar. Several flows pin `progressDoneGiB = progressTotalGiB`
			// unconditionally on the way out — including after a Stop — so the stats line was left reading
			// "Progress: 100.0% (476.9 / 476.9 GiB)" next to an empty bar and a "0%" label: three widgets
			// contradicting each other while the dialog said the disk was only partially processed.
			if (stopRequested) ResetProgressWidgets();
			// The operation's own "...in progress" line outlives the operation. SetBusy(false) resets the progress
			// row but has never touched the status text, so the app sits there reading "Scanning drive errors..."
			// or "Reading drive health..." indefinitely after the work is done - measured across thirty flows.
			// Restored ONLY when the line is still exactly what this operation wrote: a flow that has already put
			// its own verdict there ("Clone failed.") keeps it, which is why this is not an unconditional reset.
			if (string.IsNullOrWhiteSpace(status) && StatusText != null
				&& _operationStatusText.Length > 0 && string.Equals(StatusText.Text, _operationStatusText, StringComparison.Ordinal))
				StatusText.Text = L("SxReady");
			_operationStatusText = "";
		}
		if (!string.IsNullOrWhiteSpace(status) && StatusText != null)
		{
			StatusText.Text = status;
		}
		if (!busy)
		{
			// Re-apply the readiness gate so Start stays disabled if prerequisites are still missing.
			UpdateStartReadiness();
		}
		UpdateSleepBlock();   // hold off / release sleep to match the new busy state
	}

	// A BitLocker recovery password: eight groups of six digits. `manage-bde -protectors -add -RecoveryPassword`
	// PRINTS the key it just created, and every line of a child process's output goes through LogProcessLine into
	// the log — so the one secret that decrypts the volume outright was landing in a file the app then offers to
	// the user as "Open the log folder" for attaching to a PUBLIC GitHub issue. It cannot be rotated without
	// re-encrypting, so a single disclosure is permanent. The key is still written to the recovery-key FILE the
	// user chose; only the log copy is masked.
	private static readonly Regex RecoveryKeyPattern = new(@"\b\d{6}(?:-\d{6}){7}\b", RegexOptions.Compiled);

	/// <summary>Masks secrets that must never reach the log. Applied at the single choke point every log line passes.</summary>
	private static string RedactForLog(string message) =>
		string.IsNullOrEmpty(message) ? message : RecoveryKeyPattern.Replace(message, "<recovery key hidden>");

	private void Log(string message)
	{
		// Marshal to the UI thread — Log is called from background copy/verify/poll tasks too.
		if (!Dispatcher.CheckAccess())
		{
			Dispatcher.BeginInvoke((Action)(() => Log(message)));
			return;
		}
		LogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {RedactForLog(message)}{Environment.NewLine}");
		LogBox.ScrollToEnd();
	}

	// On failure, dump the full in-memory log to the desktop so the user keeps the diagnostics even after
	// closing the app. Best-effort; returns the path written or null.
	/// <summary>
	/// Writes the session log to the Desktop. <paramref name="userAsked"/> is true for the one caller that is a
	/// request rather than a reaction: the "save the log" menu item.
	///
	/// A Stop is not a failure, and this is a failure action. Nine of the ten callers are catch blocks, which a
	/// Stop reaches by design - killing the child process throws - so every Stop dropped an ~850 KB file on the
	/// person's Desktop with nothing on screen to explain it. Measured here: three stopped backups, three logs.
	/// ShowError already draws exactly this distinction one method away, suppressing the bug-report offer when
	/// stopRequested because "asking them to file a bug for something they cancelled on purpose is pure noise" -
	/// and the log is the attachment that offer would have asked for.
	///
	/// Safe on the stale-flag question, which is worth stating because the flag is global: every flow that can
	/// reach a catch here arms stopRequested = false on its own way in (StartButton_Click, the backup, the wipe,
	/// the image-write queue, the multi-boot flow - thirty-seven such resets in all), so the flag read here
	/// always belongs to the run being reported.
	/// </summary>
	private string? SaveLogToDesktop(bool userAsked = false)
	{
		if (!userAsked && stopRequested)
		{
			Log("Stopped at your request, so no log file was written to the Desktop. Use the log menu to save one.");
			return null;
		}
		try
		{
			string path = Path.Combine(
				Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
				"DriveForge-log-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt");
			File.WriteAllText(path, LogBox.Text, Encoding.UTF8);
			Log("Full log saved to: " + path);
			SetLastReport(path);
			return path;
		}
		catch
		{
			return null;
		}
	}

	// Low-level tool output (wimlib/diskpart/bcdboot) is logged line-by-line. Some of it is internal noise
	// that is irrelevant — and even alarming — to the user (e.g. wimlib's "pipable WIM is incompatible with
	// Microsoft's software" warning, which is expected because we stream the image). Drop those lines.
	private static readonly string[] NoiseLogFragments = new[]
	{
		"Setting the DESCRIPTION property",
		"Creating a pipable WIM",
		"incompatible with Microsoft",
		"WIMGAPI",
		"ImageX/DISM",
	};

	private void LogProcessLine(string line)
	{
		if (string.IsNullOrWhiteSpace(line)) { return; }
		foreach (string fragment in NoiseLogFragments)
		{
			if (line.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0) { return; }
		}
		Log(line);
	}

	private void SetToolStatus(string message)
	{
		ToolStatusText.Text = message;
		Log("Tool: " + message);
	}

	// Raised only while the disk list is being rebuilt. NOT _syncingDisk: that one is raised on every
	// selection the person makes in the diagnostics combo too, because mirroring it onto DiskBox fires
	// DiskBox_SelectionChanged synchronously - so using it here suppressed the clear always.
	private bool _rebuildingDiskList;

	// Which drive the transcript is about, so a disk-list rebuild cannot be mistaken for the person
	// picking a different drive. Empty means "nothing worth keeping".
	private string _toolOutputDiskKey = "";

	private void SetToolOutput(string output)
	{
		ToolOutputBox.Text = output ?? "";
		ToolOutputBox.ScrollToEnd();
		_toolOutputDiskKey = DiskBox.SelectedItem is DiskItem outDisk ? DiskIdentityKey(outDisk) : "";
	}

	private void ShowError(string title, Exception ex)
	{
		Log(title + ": " + ex.Message);
		// A Stop is not a failure. Three flows unwound by throwing OperationCanceledException with no typed
		// catch ahead of the broad one, so Stop answered with a red error box and then asked for a bug report
		// about something the user cancelled on purpose. stopRequested is required: a cancellation nobody
		// asked for - the download stall guard's 60-second token - is a real failure and must still look it.
		if (ex is OperationCanceledException && stopRequested)
		{
			MessageBox.Show(ex is StoppedException ? ex.Message : L("OpStopped"), "DriveForge",
				MessageBoxButton.OK, MessageBoxImage.Information);
			return;
		}
		// ex.Message is printed verbatim and most of it cannot be translated: a framework message, a Win32
		// message, the output of a tool that failed. The title above it IS translated, so without a label the
		// dialog reads as though the English sentence were the app speaking. Naming that line in the user's
		// own language is the only fix that reaches all of them.
		bool translated = ex is IUserFacingMessage;
		MessageBox.Show(title + ":" + Environment.NewLine
				+ (translated ? "" : Environment.NewLine + L("ErrDetail") + Environment.NewLine)
				+ ex.Message, "DriveForge", MessageBoxButton.OK,
			translated ? MessageBoxImage.Warning : MessageBoxImage.Hand);
		// Offer to report ONLY when an operation was actually running. A catch block runs before its finally, so
		// isBusy is still true for a genuine operation failure, and false for the trivial ones (a page that would
		// not open, a dialog that was declined) which must not nag. This is where the useful reports come from:
		// the user is looking at a real failure with the details in front of them.
		// stopRequested: the most common way to reach a failure here is the user pressing Stop — killing the child
		// process throws — and asking them to file a bug for something they cancelled on purpose is pure noise.
		// _refreshOwnsBusy: a disk rescan raises busy but is not an operation the user started; a failing scan at
		// startup would otherwise ask for a bug report before they had done anything at all.
		// headlessRun: a scheduled unattended clone must never block on a dialog nobody is there to answer.
		// IUserFacingMessage: a refusal is the app working correctly. Asking for a bug report about
		// "The selected image file no longer exists." trains people to ignore the offer.
		if (!isBusy || stopRequested || headlessRun || _refreshOwnsBusy || _reportOffered
				|| ex is IUserFacingMessage) return;
		_reportOffered = true;   // one offer per operation — a failing loop cannot queue up a stack of prompts
		if (MessageBox.Show(L("RepOffer"), "DriveForge", MessageBoxButton.YesNo, MessageBoxImage.Question,
				MessageBoxResult.No) == MessageBoxResult.Yes)
			ReportProblem(title + ": " + ex.Message);
	}

	private bool _reportOffered;

	private static bool IsAdministrator()
	{
		using WindowsIdentity ntIdentity = WindowsIdentity.GetCurrent();
		return new WindowsPrincipal(ntIdentity).IsInRole(WindowsBuiltInRole.Administrator);
	}

	private static string QuoteArgument(string value)
	{
		// Correct CommandLineToArgvW/MSVCRT quoting: a run of backslashes is literal UNLESS it precedes a '"' (or the
		// closing quote), in which case it must be doubled. The old version only escaped embedded quotes, so an argument
		// ending in '\' (e.g. a drive root "X:\") had its trailing backslash escape the closing quote — merging it with
		// the next argument. This general fix hardens every call site that can pass a trailing-backslash path.
		var sb = new System.Text.StringBuilder();
		sb.Append('"');
		int backslashes = 0;
		foreach (char c in value)
		{
			if (c == '\\') { backslashes++; continue; }
			if (c == '"') { sb.Append('\\', backslashes * 2 + 1); sb.Append('"'); backslashes = 0; continue; }
			if (backslashes > 0) { sb.Append('\\', backslashes); backslashes = 0; }
			sb.Append(c);
		}
		if (backslashes > 0) sb.Append('\\', backslashes * 2);   // double a trailing run so it can't escape the closing quote
		sb.Append('"');
		return sb.ToString();
	}

	private static string PsQuote(string value)
	{
		return "'" + value.Replace("'", "''") + "'";
	}

	// UEFI firmware boots removable media from the hardcoded fallback path \EFI\Boot\bootx64.efi.
	// bcdboot creates that automatically only when it detects the target as REMOVABLE media; many USB
	// SSDs (like the SSK Portable) report as FIXED, so bcdboot writes only \EFI\Microsoft\Boot\bootmgfw.efi
	// and the stick fails to UEFI-boot on a different PC (no NVRAM entry there). Copying bootmgfw.efi into
	// the fallback path guarantees the clone UEFI-boots on any machine — the standard Windows-To-Go approach.
	private static bool EnsureUefiRemovableFallback(char bootLetter)
	{
		try
		{
			string source = bootLetter + ":\\EFI\\Microsoft\\Boot\\bootmgfw.efi";
			if (!File.Exists(source)) return false;
			string fallbackDir = bootLetter + ":\\EFI\\Boot";
			// Name the removable fallback after the image's REAL architecture: a 32-bit (x86) or ARM64 Windows dropped
			// as bootx64.efi would never UEFI-boot. bcdboot itself writes bootia32.efi / bootaa64.efi for those.
			string fallback = Path.Combine(fallbackDir, UefiFallbackNameFor(source));
			if (File.Exists(fallback)) return true;
			Directory.CreateDirectory(fallbackDir);
			File.Copy(source, fallback, overwrite: true);
			return File.Exists(fallback);
		}
		catch
		{
			return false;
		}
	}

	// Returns the UEFI removable-media fallback filename (\EFI\Boot\boot*.efi) for the architecture of an EFI binary,
	// read from its PE header machine field. Defaults to bootx64.efi on any read error (the overwhelmingly common case).
	private static string UefiFallbackNameFor(string efiPath) => ReadPeMachine(efiPath) switch
	{
		0x014c => "bootia32.efi",   // IMAGE_FILE_MACHINE_I386 (x86)
		0xAA64 => "bootaa64.efi",   // IMAGE_FILE_MACHINE_ARM64
		_ => "bootx64.efi",          // 0x8664 (x64), 0 (read error) and anything unexpected
	};

	// Windows Setup only applies an unattend component whose processorArchitecture matches the applied image, so derive
	// it from winload.efi's PE machine field. Defaults to amd64 on any read error (the overwhelmingly common case).
	private static string UnattendArchForWindows(string windowsFolder) => ReadPeMachine(Path.Combine(windowsFolder, "System32", "winload.efi")) switch
	{
		0x014c => "x86",
		0xAA64 => "arm64",
		_ => "amd64",
	};

	// Reads the COFF machine field from a PE binary's header (e_lfanew -> PE sig -> machine). Returns 0 on any error.
	private static ushort ReadPeMachine(string path)
	{
		try
		{
			using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
			using var br = new BinaryReader(fs);
			if (fs.Length < 0x40) return 0;
			fs.Seek(0x3C, SeekOrigin.Begin);            // e_lfanew: offset to the PE signature
			int peOff = br.ReadInt32();
			if (peOff <= 0 || (long)peOff + 6 > fs.Length) return 0;
			fs.Seek(peOff, SeekOrigin.Begin);
			if (br.ReadUInt32() != 0x00004550) return 0; // "PE\0\0"
			return br.ReadUInt16();
		}
		catch { return 0; }
	}

	// First-boot answer file (a standard unattended-setup approach). For a faithful clone the OS is already
	// past OOBE, so this is a safety net: it skips OOBE if it ever runs (e.g. a reset profile), and during
	// any specialize pass it re-asserts the WinToGo essentials — keep host disks offline (SanPolicy=4) and
	// preserve all device installs so moving the stick between PCs does not strip drivers for absent devices.
	private static string BuildPortableUnattendXml(string localAccountName = "", string localAccountPassword = "", string arch = "amd64")
	{
		// When a local account is requested, create it in oobeSystem so OOBE never demands a Microsoft account
		// (the reliable bypass on 24H2/25H2). The password is encoded the way Windows Setup expects
		// (Base64 of UTF-16LE(password + "Password")) so it is not stored as casual plaintext in the file.
		string accountBlock = "";
		if (!string.IsNullOrWhiteSpace(localAccountName))
		{
			string pwElement;
			if (string.IsNullOrEmpty(localAccountPassword))
			{
				pwElement = "";
			}
			else
			{
				string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(localAccountPassword + "Password"));
				pwElement =
					"          <Password>\r\n" +
					"            <Value>" + encoded + "</Value>\r\n" +
					"            <PlainText>false</PlainText>\r\n" +
					"          </Password>\r\n";
			}
			accountBlock =
				"      <UserAccounts>\r\n" +
				"        <LocalAccounts>\r\n" +
				"          <LocalAccount wcm:action=\"add\">\r\n" +
				"            <Name>" + SecurityElementEscape(localAccountName) + "</Name>\r\n" +
				"            <Group>Administrators</Group>\r\n" +
				"            <DisplayName>" + SecurityElementEscape(localAccountName) + "</DisplayName>\r\n" +
				pwElement.Replace("          <Password>", "            <Password>").Replace("          </Password>", "            </Password>") +
				"          </LocalAccount>\r\n" +
				"        </LocalAccounts>\r\n" +
				"      </UserAccounts>\r\n";
		}
		return "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" +
			"<unattend xmlns=\"urn:schemas-microsoft-com:unattend\">\r\n" +
			"  <settings pass=\"specialize\">\r\n" +
			"    <component name=\"Microsoft-Windows-PartitionManager\" processorArchitecture=\"" + arch + "\" publicKeyToken=\"31bf3856ad364e35\" language=\"neutral\" versionScope=\"nonSxS\" xmlns:wcm=\"http://schemas.microsoft.com/WMIConfig/2002/State\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">\r\n" +
			"      <SanPolicy>4</SanPolicy>\r\n" +
			"    </component>\r\n" +
			"    <component name=\"Microsoft-Windows-PnpSysprep\" processorArchitecture=\"" + arch + "\" publicKeyToken=\"31bf3856ad364e35\" language=\"neutral\" versionScope=\"nonSxS\" xmlns:wcm=\"http://schemas.microsoft.com/WMIConfig/2002/State\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">\r\n" +
			"      <PersistAllDeviceInstalls>true</PersistAllDeviceInstalls>\r\n" +
			"      <DoNotCleanUpNonPresentDevices>true</DoNotCleanUpNonPresentDevices>\r\n" +
			"    </component>\r\n" +
			"  </settings>\r\n" +
			"  <settings pass=\"oobeSystem\">\r\n" +
			"    <component name=\"Microsoft-Windows-Shell-Setup\" processorArchitecture=\"" + arch + "\" publicKeyToken=\"31bf3856ad364e35\" language=\"neutral\" versionScope=\"nonSxS\" xmlns:wcm=\"http://schemas.microsoft.com/WMIConfig/2002/State\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">\r\n" +
			accountBlock +
			"      <OOBE>\r\n" +
			"        <HideEULAPage>true</HideEULAPage>\r\n" +
			"        <HideOEMRegistrationScreen>true</HideOEMRegistrationScreen>\r\n" +
			"        <HideOnlineAccountScreens>true</HideOnlineAccountScreens>\r\n" +
			"        <HideWirelessSetupInOOBE>true</HideWirelessSetupInOOBE>\r\n" +
			"        <ProtectYourPC>3</ProtectYourPC>\r\n" +
			"      </OOBE>\r\n" +
			"    </component>\r\n" +
			"  </settings>\r\n" +
			"</unattend>\r\n";
	}

	private static string SecurityElementEscape(string value)
	{
		return value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
	}

	// Drops the answer file where Windows auto-detects it on the cloned volume.
	private static bool WritePortableUnattend(string windowsFolder, string localAccountName = "", string localAccountPassword = "")
	{
		string arch = UnattendArchForWindows(windowsFolder);
		string xml = BuildPortableUnattendXml(localAccountName, localAccountPassword, arch);
		bool any = false;
		try
		{
			string pantherDir = Path.Combine(windowsFolder, "Panther");
			Directory.CreateDirectory(pantherDir);
			File.WriteAllText(Path.Combine(pantherDir, "unattend.xml"), xml, new UTF8Encoding(false));
			any = true;
		}
		catch { }
		try
		{
			string sysprepDir = Path.Combine(windowsFolder, "System32", "Sysprep");
			if (Directory.Exists(sysprepDir))
			{
				File.WriteAllText(Path.Combine(sysprepDir, "unattend.xml"), xml, new UTF8Encoding(false));
				any = true;
			}
		}
		catch { }
		return any;
	}

	// Bcdboot /v produces hundreds of "Unable to open file ... because the file or path does not exist"
	// lines when bootstrapping a fresh EFI partition — these are expected (it tries existing files first,
	// fails, then creates them) and add no diagnostic value. Strip them to keep the report readable.
	private static string FilterBcdbootOutput(string raw)
	{
		if (string.IsNullOrWhiteSpace(raw)) return raw;
		var lines = raw.Split('\n');
		var kept = new System.Text.StringBuilder();
		int suppressed = 0;
		foreach (string line in lines)
		{
			if (line.Contains("Unable to open file", StringComparison.OrdinalIgnoreCase) &&
				line.Contains("because the file or path does not exist", StringComparison.OrdinalIgnoreCase))
			{
				suppressed++;
				continue;
			}
			kept.AppendLine(line.TrimEnd('\r'));
		}
		string result = kept.ToString().Trim();
		if (suppressed > 0)
			result += $"\n({suppressed} expected \"Unable to open file\" bootstrap lines suppressed)";
		return result;
	}

	private static string FormatBytes(long bytes)
	{
		string[] array = new string[5] { "B", "KB", "MB", "GB", "TB" };
		double num = bytes;
		int num2 = 0;
		while (num >= 1024.0 && num2 < array.Length - 1)
		{
			num /= 1024.0;
			num2++;
		}
		return $"{num:F1} {array[num2]}";
	}

	private static string GetJsonString(JsonElement element, string name, string fallback)
	{
		if (!element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
		{
			return fallback;
		}
		return value.ToString();
	}

	private static string ExtractJsonPayload(string output) => DiskQuery.ExtractJsonPayload(output);

	private static void TryDeleteFile(string path)
	{
		try
		{
			if (File.Exists(path))
			{
				File.Delete(path);
			}
		}
		catch
		{
		}
	}

	private static void TryDeleteDirectory(string path)
	{
		try
		{
			if (Directory.Exists(path))
			{
				Directory.Delete(path, recursive: true);
			}
		}
		catch
		{
		}
	}
}
