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

	private const int ModeWindowsSetupUsb = 6;

	private const int ToolHealth = 0;

	private const int ToolSpeed = 1;

	private const int ToolSmart = 2;

	private const int ToolScan = 3;

	private const int ToolRepair = 4;

	private const int ToolKit = 5;

	private readonly List<DiskItem> disks = new List<DiskItem>();

	// The measured speed of each drive, by disk number. Numbers are recycled when removable drives are swapped, so the cache
	// keeps the drive's identity with each result and drops it when the number starts pointing somewhere else (DiskResultCache).
	private readonly DiskResultCache<SpeedResult> speedResults = new();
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
	private BackupOutcome? _lastBackup;       // set only when a backup run made AND verified a file; null otherwise
	private bool _headlessFinished;   // set only by the run itself, just before it shuts the app down

	private bool isBusy;

	private volatile bool stopRequested; // polled in worker-thread hot loops; volatile so Stop is always observed

	private bool _pauseBusy;   // Pause/Resume is mid-way: further clicks are ignored
	private IReadOnlyList<(int Pid, DateTime Start)>? _pausedTree;   // what Pause froze, with start times; null when nothing is frozen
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
	// Set while wimlib is reporting the bytes it writes: the used space of the target is then not counted.
	private volatile bool _realByteProgress;
	// Set while the bytes counted are being read back and checked, so the stats line does not call them copied data.
	private bool _checkingBytes;
	private double _capacityPassGiB;   // > 0 only during the capacity test: the size of ONE of its two passes (write, read back)

	// When true (e.g. secure wipe), the bar shows the TRUE 0–100% fraction of bytes done, not the 40–82%
	// "data copy" band used by clone/install.
	private volatile bool _progressFullRange;

	// While set, byte progress moves the bar only inside this band (Lo..Hi percent) instead of the 40..82 "data copy" band.
	// For read-only passes that have their own bytes but sit inside a stage (verifying an image before the wipe). Cleared by
	// SetStage and SetBusy, so it can never leak into the next stage or operation. UI thread only.
	private (double Lo, double Hi)? _progressBand;
	private double _verifyPassDoneGiB, _verifyPassTotalGiB;   // the CURRENT wimlib verify pass on its own (the bar and ETA use the two joined)
	private double _verifyIntegrityGiB, _verifyExpectedGiB;   // wimlib verify's first pass, and the caller's idea of the second pass's size (0 = unknown)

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
		_ = RemoveStrandedSnapshotsAsync();   // ...and a snapshot left by a power cut
		ModeBox.Items.Clear();
		ModeBox.Items.Add("Portable Windows USB (ISO / WIM / ESD)");
		ModeBox.Items.Add("Advanced: restore full disk image");
		ModeBox.Items.Add("Clone This PC → portable USB / external drive");
		ModeBox.Items.Add("Clone This PC → internal disk (normal Windows install)");
		ModeBox.Items.Add("Back up this PC to an image file (.wim)");
		ModeBox.Items.Add("Write ISO to USB (Linux / other, as a disk image)");
		ModeBox.Items.Add("Windows Setup USB: make a stick that installs Windows");
		// Open on "Windows Setup USB": it is the first task in the sidebar, the one most people arrive for (make a stick that
		// installs Windows), and it touches nothing until the user asks: "Check ISO and USB" only reads, and Start asks for
		// confirmation first. Landing on a clone task instead put a destructive operation - "the selected disk will be
		// formatted" - under the cursor before the user had asked for it.
		// A user who prefers otherwise has Settings -> remember the last task, which overrides this below.
		ModeBox.SelectedIndex = ModeWindowsSetupUsb;
		ShowWorkflowView();
		HighlightNav(NavWindowsSetup);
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
		if (TryGetAutoBackupRequest(Environment.GetCommandLineArgs(), out string backupFolder, out int keepBackups)) { await RunHeadlessBackupAsync(backupFolder, keepBackups); return; }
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
		await OfferInterruptedMoveAsync();   // a move a power cut interrupted is finished before anything else touches that disk
		await OfferScheduledCloneManualRunAsync();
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
		else if (ModeBox.SelectedIndex is ModeCloneCurrentWindows or ModeCloneInternal or ModeBackupImage)
			ModeBox.SelectedIndex = ModeInstallFromImage;
		sourcePath = file;
		SourcePathBox.Text = file;
		Log("Source set by drag & drop: " + file);
		ClearSetupResult();   // the verdict on screen belongs to the previous ISO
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
		string bcdbootArgs = QuoteArgument(windowsFolder) + $" /s {bootLetter}: /f {firmware} /v";
		ProcessResult bootFiles = await RunProcessInternalAsync("bcdboot.exe", bcdbootArgs);
		if (bootFiles.ExitCode == 0) return bootFiles.Output;
		// This PC's bcdboot is newer than the Windows being written when that Windows is an older ISO: the newer tool
		// looks for boot files the older image does not carry (Boot\EFI_EX\bootmgfw_EX.efi) and stops with "Failed to
		// validate boot manager checksum", exit 193. Measured 2026-12-13: a Windows 10 22H2 ISO written from a
		// Windows 11 PC. The image's OWN bcdboot knows exactly what that image carries, so try it once before giving
		// up. Only after a failure, so every run that works today is unchanged.
		string imageBcdboot = Path.Combine(windowsFolder, "System32", "bcdboot.exe");
		if (File.Exists(imageBcdboot))
		{
			if (stopRequested) return bootFiles.Output;   // Stop ended the first run: a second boot-file writer must not start after it
			Log("bcdboot from this PC failed (exit " + bootFiles.ExitCode + "); retrying with the bcdboot inside the image.");
			ProcessResult again = await RunProcessInternalAsync(imageBcdboot, bcdbootArgs);
			if (again.ExitCode == 0) return again.Output;
			bootFiles = again.Output.Contains("Error", StringComparison.OrdinalIgnoreCase) ? again : bootFiles;
		}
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
	// A clone is not one long sequential write: it copies hundreds of thousands of files, so the speed test's
	// 80 MB burst says little about it. Measured 2026-12-20 on a 123 GB clone to a USB SSD: the dialog
	// promised 12 minutes (burst speed), the copy took 55. So a clone is capped: at the rate of the last
	// clone this PC finished when there is one (_lastCloneMbps, recorded by RawNtfsWriteCloneAsync), else at
	// the flat typical rate below.
	private const double CloneTypicalMbps = 60;

	private string EstimateOperationTime(DiskItem disk, long bytes, bool isClone = false)
	{
		double mbps = 0;
		if (speedResults.TryGet(disk.Number, out SpeedResult? sr) && sr.SequentialWriteMb > 1)
			mbps = sr.SequentialWriteMb;
		bool measured = mbps > 1;
		if (mbps <= 1) mbps = 60; // conservative default when no speed test yet
		double minutes = (bytes / 1024.0 / 1024.0) / mbps / 60.0 * 1.25; // +25% for overhead/verification
		string howLong = minutes < 1 ? L("EstMinute")
			: minutes < 90 ? string.Format(L("EstMinutes"), Math.Ceiling(minutes))
			: string.Format(L("EstHours"), Math.Round(minutes / 60.0, 1));
		string ending = L(measured ? "EstFromBurst" : "EstNoTest");
		if (isClone)
		{
			bool haveLast = _lastCloneMbps >= 1;
			double ceiling = haveLast ? _lastCloneMbps : CloneTypicalMbps;
			if (ceiling < mbps)
			{
				minutes = (bytes / 1024.0 / 1024.0) / ceiling / 60.0 * 1.25;
				howLong = minutes < 1 ? L("EstMinute")
					: minutes < 90 ? string.Format(L("EstMinutes"), Math.Ceiling(minutes))
					: string.Format(L("EstHours"), Math.Round(minutes / 60.0, 1));
				ending = haveLast ? string.Format(L("EstFromLastClone"), Math.Round(_lastCloneMbps)) : L("EstCloneCapped");
			}
		}
		return howLong + ending;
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


	private bool _optionsBelongToSetup;   // which task the bypass checkboxes were last ticked for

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
		// A drive the flow is going to refuse as too small is refused HERE, with the same test: asking someone to confirm
		// an erase that will not happen shows them a picture of a result that cannot exist. A restore has its own gates.
		if (!isFfu && !HasEnoughSpace(disk, out string tooSmall))
		{
			MessageBox.Show(tooSmall, "DriveForge", MessageBoxButton.OK, MessageBoxImage.Exclamation);
			return false;
		}

		ErasePreview? preview = await ReadErasePreviewAsync(disk.Number);
		string contents = preview != null ? DescribeErasePreview(preview) : await GetDiskContentsAsync(disk.Number);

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
			disk.FriendlyName, FormatBytes(disk.Size), contents, options, EstimateOperationTime(disk, bytes, isClone), slow);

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

		body += BatteryWarning();   // a laptop that runs flat half way leaves the target unfinished
		// The "after" bar names what goes on the disk and draws NO partition boundaries: they are decided later, from
		// facts this method does not have. The size estimate is of Windows alone, and is written as that.
		string extra = ModeBox.SelectedIndex == ModeCloneInternal ? L("CoOptWholeDisk")
			: Offered(CloneOtherPartitionsCheck) ? L("CoOptOtherParts") : Offered(DataPartitionCheck) ? L("CoOptDataPart") : "";
		string windows = isFfu ? "" : "\u2248 " + FormatBytes(bytes);
		string newName = isFfu ? Path.GetFileName(sourcePath ?? "") : extra.Length > 0 ? "Windows (" + windows + ") + " + extra : "Windows";
		string detail = isFfu ? "" : extra.Length > 0 ? FormatBytes(disk.Size) : windows + " / " + FormatBytes(disk.Size);
		var result = new[] { (newName, detail, disk.Size) };
		if (!ShowEraseConfirmation(L("CoTitle"), body, preview, disk, result, MessageBoxButton.YesNo))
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
				"[pscustomobject]@{ Size=[int64]$d.Size; Serial=$d.SerialNumber; Name=$d.FriendlyName; Path=$d.Path; IsBoot=$d.IsBoot; IsSystem=$d.IsSystem } | ConvertTo-Json -Compress";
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
			// "Not the system disk" was read once, when the list was built, and every protection of the running Windows
			// rests on that copy. Windows is asked again here, with the same rule the list used (a flag it did not
			// answer plainly counts as system): a disk the person reviewed as an ordinary drive that is now the system
			// or boot disk is not the disk they reviewed.
			if (!disk.IsSystem && DiskQuery.IsSystemDisk(root)) return FailTargetDiskChanged(silent);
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

	/// <summary>
	/// The same check as VerifyTargetDiskUnchangedAsync, for the middle of a flow: a disk is addressed by its NUMBER from the clean to the
	/// last write, and Windows hands a number to whatever disk arrives next. Verifying once at the start proves nothing about the stages after
	/// a clean that can take a minute. Throws, so the caller's own catch ends the flow and reports it; the dialog is not shown twice.
	/// </summary>
	private async Task RequireSameDiskAsync(DiskItem disk)
	{
		if (await VerifyTargetDiskUnchangedAsync(disk, silent: true)) return;
		if (stopRequested) throw new StoppedException(L("OpStoppedPartial"));
		throw new UserFacingIoException(L("MbDiskChanged"));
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
			// The script reports facts only ("V|letter|size|used|label" or "P|size"); the words are added here,
			// in the chosen language.
			string script =
				"$p = Get-Partition -DiskNumber " + diskNumber + " -ErrorAction SilentlyContinue;" +
				"if(-not $p){ 'EMPTY'; return };" +
				"foreach($x in $p){" +
				" $v = $null; if($x.DriveLetter){ $v = Get-Volume -DriveLetter $x.DriveLetter -ErrorAction SilentlyContinue };" +
				" if($v){ 'V|' + $x.DriveLetter + '|' + [math]::Round($v.Size/1GB,1) + '|' + [math]::Round(($v.Size-$v.SizeRemaining)/1GB,1) + '|' + $v.FileSystemLabel }" +
				" elseif($x.Size -gt 64MB){ 'P|' + [math]::Round($x.Size/1GB,1) }" +
				"}";
			string outp = (await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(script))).Trim();
			if (outp == "EMPTY") return "   " + L("DiskEmpty");
			var lines = new List<string>();
			foreach (string line in outp.Split('\n'))
			{
				string[] f = line.Trim().Split('|', 5);
				if (f.Length == 5 && f[0] == "V") lines.Add("   " + string.Format(L("DiskVolume"), f[1], f[4].Length > 0 ? f[4] : L("DiskNoLabel"), f[2], f[3]));
				else if (f.Length == 2 && f[0] == "P") lines.Add("   " + string.Format(L("DiskPartNoLetter"), f[1]));
			}
			return lines.Count > 0 ? string.Join("\n", lines) : "   " + L("DiskNoVolume");
		}
		catch
		{
			return "   " + L("DiskUnreadable");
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
					if (!WaitWhilePaused()) throw new StoppedException(L("OpStopped"));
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
		if (headlessRun) { e.Cancel = !_headlessFinished; return; }   // a click on the window must not end the unattended run under it
		// A disk rescan (after a device change, e.g. right after a restore) also raises busy but writes nothing: not worth a prompt.
		if ((isBusy && !_refreshOwnsBusy) || _cleanBusy || _analyzerBusy)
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

	private void UpdateAdminStatus()
	{
		bool flag = IsAdministrator();
		AdminDot.Fill = new SolidColorBrush(flag ? Color.FromRgb(22, 163, 74) : Color.FromRgb(220, 38, 38));
		AdminStatusText.Text = L(flag ? "AdminActive" : "AdminRequired");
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
				speedResults.Prune(number => disks.FirstOrDefault(d => d.Number == number) is { } nowAt ? DiskIdentityKey(nowAt) : null);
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
	private static IEnumerable<System.Windows.Controls.TextBlock> NavTextBlocks(DependencyObject root)
	{
		foreach (object child in LogicalTreeHelper.GetChildren(root))
		{
			if (child is System.Windows.Controls.TextBlock tb) yield return tb;
			if (child is DependencyObject d) foreach (var inner in NavTextBlocks(d)) yield return inner;
		}
	}

	private void HighlightNav(System.Windows.Controls.Button active)
	{
		var all = new[] { NavWindowsSetup, NavCreate, NavClonePortable, NavCloneInternal, NavExportVhdx, NavBackup, NavRestore, NavLinux, NavDownloadIso, NavMultiBoot, NavTools, NavRecover, NavClean };
		var accent = (System.Windows.Media.Brush)FindResource("BlueBrush");
		foreach (var b in all)
		{
			if (b == null) continue;
			b.Background = b == active ? accent : System.Windows.Media.Brushes.Transparent;
			b.BorderBrush = b == active ? accent : System.Windows.Media.Brushes.Transparent;
			// Text on the accent is white whatever the theme: the theme's own text colour (dark on the light theme)
			// disappears on a blue band. Off the accent the original colours come back.
			foreach (var tb in NavTextBlocks(b))
			{
				if (b == active) tb.Foreground = System.Windows.Media.Brushes.White;
				else if (tb.FontSize <= 11.5) tb.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "MutedBrush");   // the one-line subtitle
				else tb.ClearValue(System.Windows.Controls.TextBlock.ForegroundProperty);
			}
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
			: ModeBox.SelectedIndex == ModeWindowsSetupUsb ? L("TaskTitleSetup")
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
			bool setupMode = ModeBox.SelectedIndex == ModeWindowsSetupUsb;

			SourceHelpText.Text = setupMode ? L("DescSetup") : isoWriteMode ? L("DescIsoWrite")
				: backupMode ? L("DescBackup") : cloneMode ? L("DescClone") : restoreMode ? L("DescRestore") : L("DescInstall");
			// Section 2 heading reflects what the source actually is for the current task.
			Step2Title.Text = isoWriteMode ? L("Step2IsoImage") : restoreMode ? L("Step2ImageFile") : L("Step2Title");

			// Browse for a file only when a file is the source: ISO install, restore, or writing an ISO image.
			SourceFileRow.Visibility = (installMode || restoreMode || isoWriteMode || setupMode) ? Visibility.Visible : Visibility.Collapsed;
			EditionLabel.Visibility = installMode ? Visibility.Visible : Visibility.Collapsed;
			EditionBox.Visibility = installMode ? Visibility.Visible : Visibility.Collapsed;
			EditionLabel.IsEnabled = installMode;
			EditionBox.IsEnabled = installMode;
			VerifyIsoButton.Visibility = installMode ? Visibility.Visible : Visibility.Collapsed;
			// Backup writes to a file you choose — it needs no target disk. Everything else does.
			TargetSection.Visibility = backupMode ? Visibility.Collapsed : Visibility.Visible;
			BackupSourceSection.Visibility = backupMode ? Visibility.Visible : Visibility.Collapsed;
			if (backupMode) FillBackupSources();
			// Options only apply to a fresh ISO setup or a clone. Restore applies an image as-is; backup makes a file.
			OptionsSection.Visibility = (installMode || cloneMode || setupMode) ? Visibility.Visible : Visibility.Collapsed;
			// The Setup task offers only the answer-file options; everything else in the section belongs to the other tasks.
			BootModeText.Visibility = BitLockerCheck.Visibility = BitLockerResumeCheck.Visibility = setupMode ? Visibility.Collapsed : Visibility.Visible;
			if (_optionsBelongToSetup != setupMode)
			{
				// The same two checkboxes serve the Setup task (they steer Windows Setup) and the Portable task (they edit the new Windows).
				// A tick made for one must not silently apply to the other.
				_optionsBelongToSetup = setupMode;
				BypassRequirementsCheck.IsChecked = false;
				BypassAccountCheck.IsChecked = false;
			}
			UpdateSetupOptionTips();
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
			BypassRequirementsCheck.Visibility = (installMode || setupMode) ? Visibility.Visible : Visibility.Collapsed;
			BypassAccountCheck.Visibility = (installMode || setupMode) ? Visibility.Visible : Visibility.Collapsed;
			DebloatCheck.Visibility = installMode ? Visibility.Visible : Visibility.Collapsed;
			AddNetworkDriversCheck.Visibility = installMode ? Visibility.Visible : Visibility.Collapsed;
			AddAllDriversCheck.Visibility = installMode ? Visibility.Visible : Visibility.Collapsed;
			// It lives in TargetSection, which is visible for every task that has a target disk - OptionsSection is
			// collapsed for the raw image write, so the write flow used to read a checkbox nobody could see and
			// ejected (or did not) on whatever the user last left it at during another task.
			EjectWhenDoneCheck.Visibility = (installMode || cloneMode || isoWriteMode || setupMode) ? Visibility.Visible : Visibility.Collapsed;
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
			ScheduleBackupButton.Visibility = ModeBox.SelectedIndex == ModeBackupImage ? Visibility.Visible : Visibility.Collapsed;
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
			BypassRequirementsCheck.IsEnabled = installMode || setupMode;
			BypassAccountCheck.IsEnabled = installMode || setupMode;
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

			StartButton.Content = setupMode ? L("StartSetup") : isoWriteMode ? L("StartWriteIso") : backupMode ? L("StartBackup") : cloneMode ? L("StartClone") : restoreMode ? L("StartRestore") : L("StartInstall");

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
			ShowSetupControls(setupMode);
			Log("Mode selected: " + ModeBox.SelectedItem);
			// Keep the sidebar highlight in sync with the selected task (covers settings-restored task too).
			if (NavCreate != null)
			{
				int i = ModeBox.SelectedIndex;
				HighlightNav(i == ModeInstallFromImage ? NavCreate
					: i == ModeCloneInternal ? NavCloneInternal
					: i == ModeBackupImage ? NavBackup
					: i == ModeRestoreSavedClone ? NavRestore
					: i == ModeWindowsSetupUsb ? NavWindowsSetup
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
		if (_pauseBusy) return;   // a second click while the first is still reading the process tree would act on a stale list
		_pauseBusy = true;
		try
		{
			// Resume thaws exactly what Pause froze (with the start times it recorded), not a fresh look at the tree.
			IReadOnlyList<(int Pid, DateTime Start)> ids = isPaused && _pausedTree != null ? _pausedTree : await GetProcessTreeIdsAsync(process!.Id);   // alive (above) implies non-null
			if (!isPaused)
			{
				foreach (var (id, start) in ids)
				{
					SuspendProcessById(id, start);
				}
				_pausedTree = ids;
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
				foreach (var (id, start) in ids)
				{
					ResumeProcessById(id, start);
				}
				_pausedTree = null;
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
		finally { _pauseBusy = false; }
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
				// Already asked to stop and waiting for the engine to notice: another press adds nothing, and used to
				// raise the same confirmation again. (Not applied while a child process is alive: there a second press
				// can still kill one that survived the first.)
				if (stopRequested) { Log("Stop already requested; waiting for the operation to stop."); return; }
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
				: ModeBox.SelectedIndex == ModeWindowsSetupUsb ? string.Join("|", L("FltInstallImage").Split('|').Skip(2).Take(2))   // the ISO entry only
				: L("FltInstallImage"),
			Title = L("DlgSelectSource")
		};
		if (openFileDialog.ShowDialog() == true)
		{
			sourcePath = openFileDialog.FileName;
			SourcePathBox.Text = sourcePath;
			Log("Source selected: " + sourcePath);
			ClearSetupResult();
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
			string tip = txt + (used > 0 ? "  " + string.Format(L("MapUsed"), FormatBytes(used)) : "");
			AddSegment(psize, txt, tip, colors[idx % colors.Length], psize > 0 ? (double)used / psize : 0);
			shown += psize; idx++;
		}
		long free = diskSize - shown;
		// When the partition query returned nothing, "the rest is unallocated" would paint a full disk as empty.
		if (!string.IsNullOrWhiteSpace(outp) && free > diskSize * 0.01)
			AddSegment(free, L("MapUnallocated") + "  " + FormatBytes(free), L("MapUnallocated") + "  " + FormatBytes(free), System.Windows.Media.Color.FromRgb(51,65,85), 0);
		if (PartitionMapGrid.ColumnDefinitions.Count == 0)
			AddSegment(1, L("MapNoPartitions"), L("MapEmptyDisk"), System.Windows.Media.Color.FromRgb(51,65,85), 0);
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
		ClearSetupResult();   // a Setup USB answer was for the stick that was selected when it was asked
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
		// Writing a disk image (Linux, rescue tools) never runs Windows from the stick either, so it gets no speed warning.
		bool slow = NeedsStrongPerformanceWarning(disk) && ModeBox.SelectedIndex != ModeCloneInternal && ModeBox.SelectedIndex != ModeWriteIsoImage && ModeBox.SelectedIndex != ModeWindowsSetupUsb;
		Color green = Color.FromRgb(22, 163, 74);
		Color amber = Color.FromRgb(180, 120, 10);
		Color red = Color.FromRgb(180, 40, 40);
		if (!healthy)
		{
			DriveVerdictBorder.Background = new SolidColorBrush(red);
			DriveVerdictText.Text = L("VerdictBad");
		}
		else if (ModeBox.SelectedIndex == ModeCloneInternal && disk.BusType.Contains("USB", StringComparison.OrdinalIgnoreCase))
		{
			// "Good for an internal install" would be untrue of a stick: this mode makes an ordinary install for THIS PC, not a portable one.
			DriveVerdictBorder.Background = new SolidColorBrush(amber);
			DriveVerdictText.Text = L("VerdictInternalIsUsb");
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
			hint = ModeBox.SelectedIndex == ModeWindowsSetupUsb ? L("SetupErrNeedIso") : L("HintSource");   // Setup takes an ISO only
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
				await RunFullRootCloneFlowAsync(diskItem);
				return;
			}
			if (ModeBox.SelectedIndex == ModeWriteIsoImage)
			{
				await WriteIsoImageFlowAsync(diskItem);
				return;
			}
			if (ModeBox.SelectedIndex == ModeWindowsSetupUsb)
			{
				await RunWindowsSetupUsbFlowAsync(diskItem);
				return;
			}
			await RunImageWriteFlowAsync(diskItem);
		}
		}
		finally { _startInProgress = false; }
	}

	private static bool IsExperimentalNtfsMode(int mode)
	{
		return mode == ModeExperimentalNtfsFullRootUsbClone || mode == ModeCloneInternal;
	}
	private async Task DetachVhdxAsync(string vhdPath)
	{
		string detachScriptPath = Path.Combine(ElevatedTemp.Path, $"driveforge-detach-vhdx-{Guid.NewGuid():N}.txt");
		try
		{
			await File.WriteAllTextAsync(detachScriptPath, DiskpartScript.BuildDetachVhdxDiskpartScript(vhdPath), Encoding.ASCII);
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
		File.WriteAllText(Path.Combine(text, "01-create-full-clone-file.cmd"), "@echo off\nsetlocal\ntitle DriveForge - Create full clone file\necho.\necho This script must be run from Windows PE as administrator.\necho It creates a complete clone file. Do not save it to the same disk you are cloning.\necho.\necho Available disks:\necho list disk | diskpart\necho.\nset /p SRC=Enter source disk number to capture:\nset /p OUT=Enter full clone file path, for example E:\\CurrentWindows.ffu:\necho.\necho Capturing PhysicalDrive%SRC% to %OUT%\ndism /Capture-FFU /ImageFile:\"%OUT%\" /CaptureDrive:\\\\.\\PhysicalDrive%SRC% /Name:\"DriveForge Full Disk Clone\" /Description:\"Captured by DriveForge from WinPE\"\nif errorlevel 1 goto failed\necho.\necho Optimizing full clone file...\ndism /Optimize-FFU /ImageFile:\"%OUT%\"\nif errorlevel 1 goto failed\necho.\necho Capture completed.\npause\nexit /b 0\n:failed\necho.\necho Capture failed.\npause\nexit /b 1", Encoding.ASCII);
		File.WriteAllText(Path.Combine(text, "02-restore-full-clone-to-disk.cmd"), "@echo off\nsetlocal\ntitle DriveForge - Restore full clone to disk\necho.\necho WARNING: This will format the destination disk.\necho.\necho list disk | diskpart\necho.\nset /p FFU=Enter full clone file path:\nif \"%FFU%\"==\"\" (echo No clone file path entered. & pause & exit /b 1)\nset /p DST=Enter destination disk number:\nif \"%DST%\"==\"\" (echo No destination disk number entered. & pause & exit /b 1)\necho.\necho You are about to restore %FFU% to PhysicalDrive%DST%.\nchoice /m \"Format destination disk and continue\"\nif errorlevel 2 exit /b 1\ndism /Apply-FFU /ImageFile:\"%FFU%\" /ApplyDrive:\\\\.\\PhysicalDrive%DST%\nif errorlevel 1 goto failed\necho.\necho Apply completed.\npause\nexit /b 0\n:failed\necho.\necho Apply failed.\npause\nexit /b 1", Encoding.ASCII);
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
				num = int.TryParse(match.Groups[1].Value, out int parsedIndex) ? parsedIndex : 0;   // "Index : 99999999999" is not an index: skipped, not an OverflowException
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
			bool ejected = await EjectDiskAsync(disk.Number);
			MessageBox.Show(ejected ? L("Mb019") : L("MbEjectNone"),
				"DriveForge", MessageBoxButton.OK, ejected ? MessageBoxImage.Information : MessageBoxImage.Warning);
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
	// Between two child processes a Stop has nothing to kill and only sets the flag, so ask before erasing.
	private void ThrowIfStoppedBeforeErase()
	{
		if (stopRequested) throw new StoppedException(L("OpStoppedUntouched"));
	}

	private async Task<string> CleanDiskAsync(int diskNumber)
	{
		string script = DiskpartScript.CleanDisk(diskNumber);
		var log = new StringBuilder();
		bool refused = false;
		bool stoppedOnEntry = stopRequested;   // the flag is sticky; only a press made during this erase counts
		try { log.Append(await RunDiskpartAsync(script)); }
		catch (Exception ex) { refused = true; log.AppendLine(ex.Message); }
		// Stop kills diskpart, which reads as a refusal: without this the fallbacks erased anyway and the run went on.
		if (stopRequested && !stoppedOnEntry) throw new StoppedException(L("OpStoppedPartial"));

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
		if (stopRequested && !stoppedOnEntry) throw new StoppedException(L("OpStoppedPartial"));   // Stop during the pause before the last attempt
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
		catch (Exception ex) when (!stopRequested)   // a stopped diskpart is a stop, not a formatting failure to repair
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
	/// <summary>True when at least one volume with a drive letter was asked to eject; false when the disk had none.</summary>
	private async Task<bool> EjectDiskAsync(int diskNumber)
	{
		string script =
			"$n=" + diskNumber + ";" +
			"$v=Get-Partition -DiskNumber $n -ErrorAction SilentlyContinue | Where-Object {$_.DriveLetter} | ForEach-Object {[string]$_.DriveLetter};" +
			"$sh=New-Object -ComObject Shell.Application;" +
			"foreach($l in $v){ try { $sh.Namespace(17).ParseName(\"$l`:\").InvokeVerb('Eject') } catch {} };" +
			"Start-Sleep -Milliseconds 600; 'OK:'+($v -join ',')";
		string outp = await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(script));
		Log("Eject requested for Disk " + diskNumber + ": " + outp.Trim());
		return outp.Contains("OK:") && outp.Substring(outp.IndexOf("OK:", StringComparison.Ordinal) + 3).Trim().Length > 0;
	}

	// Logs and reports are written to the Desktop. Open it in Explorer.
	private void OpenLogsFolder_Click(object sender, RoutedEventArgs e)
	{
		try
		{
			Directory.CreateDirectory(LogFolderPath());   // nothing has written there yet if logging never started
			Process.Start(new ProcessStartInfo(LogFolderPath()) { UseShellExecute = true });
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
			try { Process.Start(new ProcessStartInfo(ResolveSystemTool("explorer.exe"), "/select,\"" + path + "\"") { UseShellExecute = true }); } catch { }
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
		_barWindow.Clear();   // a stage jump is not speed (see BarPercentPerSecond)
		_progressBand = null; _verifyIntegrityGiB = 0.0; _verifyExpectedGiB = 0.0; _verifyPassDoneGiB = 0.0; _verifyPassTotalGiB = 0.0; _realByteProgress = false;
		if (progress < 100.0) _checkingBytes = false;   // the finished line still describes the last phase
		Log(text);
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
		_progressBand = null; _verifyIntegrityGiB = 0.0; _verifyExpectedGiB = 0.0; _verifyPassDoneGiB = 0.0; _verifyPassTotalGiB = 0.0;   // a band belongs to one stage of one operation (see _progressBand)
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
		string line = $"[{DateTime.Now:HH:mm:ss}] {RedactForLog(message)}";
		WriteSessionLog(line);
		LogBox.AppendText(line + Environment.NewLine);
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
		if (headlessRun) return;   // nobody is there to answer a dialog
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
		MessageBox.Show(title + ":" + Environment.NewLine + UnreadableDataHint(ex)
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
		return "'" + Regex.Replace(value, "['\\u2018\\u2019\\u201A\\u201B]", "$0$0") + "'";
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
			// A Panther folder on the new drive that is a link would have the answer file written wherever it leads - the host's own folder, say.
			if (!(Directory.Exists(pantherDir) && IsReparseDirectory(pantherDir)))
			{
				Directory.CreateDirectory(pantherDir);
				File.WriteAllText(Path.Combine(pantherDir, "unattend.xml"), xml, new UTF8Encoding(false));
				any = true;
			}
		}
		catch { }
		try
		{
			string sysprepDir = Path.Combine(windowsFolder, "System32", "Sysprep");
			if (Directory.Exists(sysprepDir) && !IsReparseDirectory(sysprepDir))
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
