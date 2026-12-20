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
	// All the locals of the full-root clone, in one place so the steps below can share them. Everything here was a
	// local of RunExperimentalFullRootUsbCloneAsync before it was split; the names and meanings are unchanged.
	private sealed class FullRootCloneState
	{
		// Snapshot of the options, read once at the start of the run (see RunExperimentalFullRootUsbCloneAsync).
		public bool OptCloneOtherPartitions;
		public bool OptDataPartition;
		public bool OptVerifyContent;
		public bool OptBypassRequirements;
		public bool OptBypassAccount;
		public bool OptBitLocker;
		public bool OptBitLockerResume;
		public bool OptEjectWhenDone;
		public bool OptRawEngine;
		public bool OptDismEngine;
		public bool OptInternalTarget;

		public char CurrentTargetLetter;
		public char BootLetter;
		public char WindowsLetter;
		public char ShadowLetter;
		public string ReportRoot = "";
		public string DiskpartPath = "";
		public string RealRoot = "";
		public string RealWindowsFolder = "";
		public string BcdStore = "";
		public string DiskpartOutput = "";
		public string RegistryOutput = "";
		public string BcdbootOutput = "";
		public string BcdEnumOutput = "";
		public NtfsCopyTestResult? CopyResult = null;
		public string? DismWimPath; // Microsoft-engine (DISM) path: the snapshot is captured to this scratch WIM before the target is formatted
		public ShadowCopyInfo? ShadowCopy;
		public string? ShadowDosTarget;
		public bool DiskpartOk;
		public bool CopyOk;
		public bool RegistryOk;
		public bool BcdbootOk;
		public bool BcdStoreOk;
		public bool Bootx64Ok;
		public bool LoaderPathOk;
		public bool VerifyRan;
		public long VerifyVerifiedFiles;
		public long VerifyVerifiedBytes;
		public long VerifyMismatches;
		public long VerifyUnverifiable;
		public List<string> VerifySamples = new List<string>();
		public List<string> VerifyUnverifiableSamples = new List<string>();
		public bool UnattendWritten;
		public string SourceRoot = "";
		public bool ForceDism; // set true if the user opts into the DISM engine at the antivirus prompt

		// Decided by the steps as the run goes on.
		public bool UseRawEngine;
		public bool UseDismEngine;
		public int WindowsSizeMb;
		public List<ExtraPartitionSpec> ExtraPartitions = new List<ExtraPartitionSpec>();
		public List<(char Source, char Target, string Label)> DataCloneJobs = new List<(char Source, char Target, string Label)>();
		public Dictionary<char, string?> DataSourceVolumes = new Dictionary<char, string?>();   // the volume each data source letter meant when the job was planned
		public string WimlibPath = "";
		public RawCloneStats? RawStats;
		public int DataCloneFailures;
		/// <summary>The permission pass of the raw engine failed part-way: some files keep default owners and ACLs.</summary>
		public bool SecurityPassFailed;
		/// <summary>Data partitions the confirmation promised but the layout could not hold were left off.</summary>
		public bool PartitionsCapped;
		public bool BitLockerRequestedButFailed;
	}

	private async Task<bool> FullRootPromptAntivirusEngineAsync(FullRootCloneState st)
	{
			// Real-time antivirus scans every file the standard clone engine reads, which
			// can make it crawl. Offer the Microsoft (DISM) engine — which antivirus does not slow down — as the
			// recommended fix. Skipped in headless mode, when the DISM engine is already chosen, and when the raw
			// NTFS engine is selected (that path is a read-only capture dump — it uses neither clone engine, so the
			// antivirus question is irrelevant and would only block the dump from starting).
			if (!headlessRun && !st.OptDismEngine && !st.OptRawEngine)
			{
				string? avRaw = await GetActiveRealtimeAntivirusAsync();
				if (!string.IsNullOrEmpty(avRaw))
				{
					int bar = avRaw.IndexOf('|');
					string avName = bar >= 0 ? avRaw.Substring(bar + 1).Trim() : avRaw.Trim();
					if (avName.Length == 0) avName = "Your antivirus";
					MessageBoxResult avChoice = MessageBox.Show(string.Format(L("MbAvOfferDism"), avName), L("MbAvWarnTitle"),
						MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Yes);
					if (avChoice == MessageBoxResult.Cancel)
					{
						Log($"Clone cancelled at the antivirus prompt ({avName} active).");
						SetStage(L("StgCloneCancelled"), 0.0);
						return false;
					}
					st.ForceDism = avChoice == MessageBoxResult.Yes;
					Log(st.ForceDism
						? $"Using the Microsoft (DISM) engine to avoid the {avName} slowdown."
						: $"Proceeding with the standard engine despite {avName} active — the clone may be very slow.");
				}
			}
		return true;
	}

	private async Task FullRootPrepareSnapshotAsync(DiskItem targetDisk, FullRootCloneState st)
	{
			bool backupPrivilege = TryEnablePrivilege("SeBackupPrivilege");
			bool restorePrivilege = TryEnablePrivilege("SeRestorePrivilege");
			// The raw engine reproduces owners/SACLs, which need these two extra privileges (harmless for the other engines).
			bool securityPrivilege = TryEnablePrivilege("SeSecurityPrivilege");
			bool takeOwnershipPrivilege = TryEnablePrivilege("SeTakeOwnershipPrivilege");
			TryEnablePrivilege("SeCreateSymbolicLinkPrivilege");   // raw engine replays symlink reparse points
			Log($"Full root USB clone privileges: SeBackupPrivilege={(backupPrivilege ? "enabled" : "not available")}, SeRestorePrivilege={(restorePrivilege ? "enabled" : "not available")}, SeSecurityPrivilege={(securityPrivilege ? "enabled" : "not available")}, SeTakeOwnershipPrivilege={(takeOwnershipPrivilege ? "enabled" : "not available")}");

			SetStage(L("StgPrepClone"), 4.0);
			string systemDrive = Environment.GetEnvironmentVariable("SystemDrive") ?? "C:";
			st.ShadowCopy = await CreateShadowCopyAsync(systemDrive);
			st.ShadowDosTarget = GetDosDeviceTarget(st.ShadowCopy.DeviceObject);
			MapSnapshotDrive(st.ShadowLetter, st.ShadowDosTarget);
			NoteLiveSnapshot(st.ShadowCopy.Id, st.ShadowLetter, st.ShadowDosTarget);   // so closing the window can still undo it
			st.SourceRoot = st.ShadowLetter + ":\\";

			long requiredBytes = EstimateRequiredBytes();
			if (requiredBytes > 0 && targetDisk.Size < requiredBytes)
			{
				throw new UserFacingException(string.Format(L("ErrDriveTooSmall"),
					FormatBytes(requiredBytes), FormatBytes(targetDisk.Size)));
			}
	}

	private async Task FullRootChooseEngineAndCaptureAsync(DiskItem targetDisk, FullRootCloneState st)
	{
			// Raw NTFS engine (experimental): reads the snapshot MFT directly (antivirus-transparent, no scratch WIM,
			// fits a smaller target) and writes files onto the freshly-formatted target. It takes priority over DISM.
			// The disk-erase warning was already shown and confirmed ONCE, up front, by ConfirmOperationSummary before
			// this method was even called — no second confirmation here, just an informational log line.
			st.UseRawEngine = st.OptRawEngine;
			if (st.UseRawEngine && !headlessRun)
			{
				Log("Fast Clone (raw NTFS) engine selected — direct copy, not slowed by antivirus, no scratch WIM. Copies files, timestamps, hardlinks, permissions (ACLs/owners), junctions/reparse points, alternate data streams, EFS-encrypted files (raw, via the backup API), and decompresses NTFS-compressed and WOF/CompactOS files.");
			}

			// Microsoft-engine (DISM) path: capture the snapshot to a scratch WIM BEFORE we format the target, so a
			// capture failure never leaves an erased drive. DISM is a signed Windows component, so real-time antivirus
			// does not scan its reads the way it scans third-party wimlib — and it fits a target smaller than the source.
			// optDismEngine, not the box: the snapshot at the top of this method exists for exactly this read,
			// and this was the one line that still went back to the live control - 115 lines and a VSS snapshot
			// later, with the Options panel never disabled, so the engine that writes the disk could be swapped
			// after the antivirus prompt had already been answered for the other one.
			st.UseDismEngine = !st.UseRawEngine && (st.ForceDism || st.OptDismEngine);
			if (st.UseDismEngine)
			{
				// DISM writes an intermediate WIM (~half the used data). If no fixed drive has room for it (a nearly-
				// full PC), fall back to the standard wimlib PIPE engine, which streams capture→apply with NO temporary
				// file at all — so it still clones even when the disk is almost full (just re-exposed to antivirus).
				long scratchNeed = (long)(GetCurrentWindowsUsedBytes() * 0.5) + 2L * 1024 * 1024 * 1024;
				string scratchDir = PickScratchDirForWim(targetDisk.Number, scratchNeed);
				if (string.IsNullOrEmpty(scratchDir))
				{
					Log($"Microsoft engine needs ~{FormatBytes(scratchNeed)} of free space for its temporary image, but no drive has room. Falling back to the standard engine, which needs no temporary file.");
					SetStage(L("StgLowSpaceStd"), 6.0);
					st.UseDismEngine = false;
				}
				else
				{
					st.DismWimPath = await DismCaptureToWimAsync(st.SourceRoot, scratchDir);
					await VerifyDismCaptureAsync(st);
				}
			}
	}

	private async Task FullRootPlanPartitionsAsync(DiskItem targetDisk, FullRootCloneState st)
	{
			SetStage(L("StgFormatTarget"), 10.0);
			st.WindowsSizeMb = 0;
			st.ExtraPartitions = new List<ExtraPartitionSpec>();
			st.DataCloneJobs = new List<(char Source, char Target, string Label)>();
			// Found by the rule below, not by reading: the same flat 64 GiB floor, in the clone's partition
			// plan. The number with a reason here is the data this clone will copy, inflated for VSS and
			// hardlinks; the floor only has to catch a used-bytes read that came back empty.
			long winBytesPlan = Math.Max(MinimumWindowsTargetBytes(),
				(long)(GetCurrentWindowsUsedBytes() * 1.4) + 12L * 1024 * 1024 * 1024);
			long bootSlack = 350L * 1024 * 1024 + 200L * 1024 * 1024;
			// A faithful clone builds an MBR target (BuildRealNtfsUsbLayoutDiskpartScript uses no `convert gpt`), which
			// addresses at most ~2 TiB; diskpart silently caps the trailing partition there. Size the data partitions from
			// the MBR-usable span, not the raw disk size, and warn when the target is larger so space isn't over-promised.
			long mbrUsable = Math.Min(targetDisk.Size, 2199023255040L);
			if (targetDisk.Size > 2199023255040L)
				Log("Note: the target is larger than ~2 TB; an MBR clone layout can use only the first ~2 TB — the remainder is left unallocated.");
			var reservedLetters = new List<char> { st.CurrentTargetLetter, st.BootLetter, st.WindowsLetter, st.ShadowLetter };

			// Internal-disk mode clones the WHOLE disk (all data partitions) automatically; portable mode
			// makes it an optional checkbox.
			if (st.OptCloneOtherPartitions || st.OptInternalTarget)
			{
				// Clone the source PC's other data partitions, each into its own NTFS partition on the target.
				List<SourceDataPartition> srcParts = await GetSourceDataPartitionsAsync();
				if (srcParts.Count == 0)
				{
					Log("Clone other partitions: no additional data partitions found on this PC's disk.");
				}
				else
				{
					var sized = new List<(SourceDataPartition Src, long Bytes)>();
					foreach (SourceDataPartition sp in srcParts)
					{
						long b = Math.Max(1L * 1024 * 1024 * 1024, (long)(sp.UsedBytes * 1.3) + 2L * 1024 * 1024 * 1024);
						sized.Add((sp, b));
					}
					// MBR (BuildRealNtfsUsbLayoutDiskpartScript uses no `convert gpt`) holds at most 4 PRIMARY partitions;
					// the layout already uses 2 (boot + Windows), so only 2 data partitions can be created. A 5th
					// `create partition` fails mid-script and leaves diskpart focused on the previous partition, so the
					// following `format`/`assign` would hit the WRONG volume. Cap the extras and warn about the rest.
					const int MaxExtraDataPartitions = 2;
					if (sized.Count > MaxExtraDataPartitions)
					{
						Log($"NOTE: this disk has {sized.Count} data partitions but an MBR clone can hold only {MaxExtraDataPartitions} extra (plus boot + Windows). Cloning the first {MaxExtraDataPartitions}; clone the rest separately.");
						// The confirmation said "the whole disk" (internal) or "also clone the other data partitions"
						// (portable). Neither is what happens when the layout runs out of primaries, and the completion
						// dialog counted only the partitions that were ATTEMPTED - so the ones left behind appeared nowhere.
						NotePromiseWithheld(string.Format(L("MbExtraPartsCapped"), MaxExtraDataPartitions, sized.Count));
						st.PartitionsCapped = true;
						sized = sized.GetRange(0, MaxExtraDataPartitions);
					}
					long need = winBytesPlan + bootSlack;
					foreach (var s in sized) need += s.Bytes;
					if (need > mbrUsable)
					{
						throw new UserFacingException(string.Format(L("ErrTargetTooSmallExtra"),
							FormatBytes(need), FormatBytes(targetDisk.Size)));
					}
					st.WindowsSizeMb = (int)(winBytesPlan / (1024 * 1024));
					for (int i = 0; i < sized.Count; i++)
					{
						char tLetter = GetFreeDriveLetter(reservedLetters.ToArray());
						reservedLetters.Add(tLetter);
						bool last = i == sized.Count - 1;
						int sizeMb = last ? 0 : (int)(sized[i].Bytes / (1024 * 1024)); // last fills remaining space
						string label = string.IsNullOrWhiteSpace(sized[i].Src.Label) ? ("Data" + sized[i].Src.Letter) : sized[i].Src.Label;
						st.ExtraPartitions.Add(new ExtraPartitionSpec(sizeMb, tLetter, label));
						st.DataCloneJobs.Add((sized[i].Src.Letter, tLetter, label));
						st.DataSourceVolumes[sized[i].Src.Letter] = VolumeIdOf(sized[i].Src.Letter + ":\\");
						Log($"Will clone data partition {sized[i].Src.Letter}: ('{label}', {FormatBytes(sized[i].Src.UsedBytes)} used) -> {tLetter}:.");
					}
				}
			}
			else if (st.OptDataPartition)
			{
				// Empty data partition from leftover space. Same floor, same refusal, one owner: this copy had the
				// 8 GB test and the log line but not the answer to the person, which the install's copy grew.
				if (DataPartitionFitsInLeftover(mbrUsable, winBytesPlan, bootSlack, out long leftover))
				{
					st.WindowsSizeMb = (int)(winBytesPlan / (1024 * 1024));
					char dl = GetFreeDriveLetter(reservedLetters.ToArray());
					st.ExtraPartitions.Add(new ExtraPartitionSpec(0, dl, "Data"));
					Log($"Data partition enabled: Windows capped at {FormatBytes(winBytesPlan)}, data partition gets ~{FormatBytes(leftover)} ({dl}:).");
				}
			}
	}

	private async Task<bool> FullRootFormatTargetAsync(DiskItem targetDisk, FullRootCloneState st)
	{
			// TOCTOU guard: the health/identity gate ran before the (possibly multi-minute) DISM capture + the raw-engine
			// confirm modal above, and the diskpart script selects the target purely by disk NUMBER. Re-verify the
			// target's identity ONE more time immediately before the destructive clean, so a disk that was unplugged and
			// renumbered during the capture is never the one we wipe. FailTargetDiskChanged already shows the dialog.
			if (!await VerifyTargetDiskUnchangedAsync(targetDisk))
			{
				Log("Faithful clone aborted: the target disk's identity changed since the confirmation.");
				SetStage(L("StgCloneCancelHealth"), 0.0);
				return false;
			}
			// Empty the disk first, and check it: a clean refused inside the script below would abort
			// everything after it and leave the drive blank. See CleanDiskAsync.
			// The copy tool is fetched and verified BEFORE the disk is emptied: needing a download after the erase,
			// with no network, would leave a blank drive and a clone that never started.
			st.WimlibPath = await EnsureWimlibAsync();
			ThrowIfStoppedBeforeErase();
			await RequireSameDiskAsync(targetDisk);   // the check made before the confirmation is old by now
			await CleanDiskAsync(targetDisk.Number);
			await RequireSameDiskAsync(targetDisk);
			await File.WriteAllTextAsync(st.DiskpartPath, DiskpartScript.BuildRealNtfsUsbLayoutDiskpartScript(targetDisk.Number, st.BootLetter, st.WindowsLetter, st.WindowsSizeMb, st.ExtraPartitions), Encoding.ASCII);
			st.DiskpartOutput = await RunProcessCaptureAsync("diskpart.exe", "/s " + QuoteArgument(st.DiskpartPath));
			st.DiskpartOk = true;
			await RestoreUnicodeLabelsAsync(st.ExtraPartitions);

			// Speed: stop NTFS from generating a legacy 8.3 short name for each of the ~100k+ files the apply
			// creates — pure metadata overhead on a clone. Per-volume (does NOT touch the host system), best-effort.
			await RunProcessAsync("fsutil.exe", $"8dot3name set {st.WindowsLetter}: 1", allowFailure: true);
		return true;
	}

	private async Task FullRootCopyWindowsAsync(DiskItem targetDisk, FullRootCloneState st)
	{
			SetStage(L("StgCloningWin"), 18.0);
			Log("Faithful clone engine: wimlib captures the VSS snapshot and applies it onto the USB Windows");
			Log("partition. A WIM image apply preserves ACLs, owners, hardlinks, reparse points AND the AppX");
			Log("state EXACTLY (the standard faithful-clone approach), so the clone needs no first-boot AppX repair.");
			Log("Source root: " + st.SourceRoot);
			Log("Target root: " + st.RealRoot);
			// wimlib is needed for the wimlib capture, for data-partition clones, AND to APPLY the DISM-captured WIM
			// (wimlib's apply tolerates the security-label quirks that trip dism.exe /Apply-Image with error 1299).
			st.WimlibPath = await EnsureWimlibAsync();
			string captureConfigPath = Path.Combine(ElevatedTemp.Path, $"driveforge-fullroot-config-{Guid.NewGuid():N}.ini");
			await File.WriteAllTextAsync(captureConfigPath, BuildCaptureConfig(), Encoding.ASCII);
			// wimlib runs as an external piped process with no progress hook, so the clone phase used to sit
			// frozen. Re-point the bar/ETA at this phase (total = source used bytes) and poll the target
			// partition's growing used-space while the apply runs, so the bar and speed move in real time.
			progressDoneGiB = 0.0;
			progressTotalGiB = CopyTotalGiB();
			progressSpeedMb = 0.0; _speedWindow.Clear();
			st.RawStats = null;
			_progressBand = (18.0, 70.0);
			if (st.UseRawEngine)
			using (var rawPollCts = new CancellationTokenSource())
			{
				// Raw NTFS engine (experimental): walk the snapshot MFT off the raw device (antivirus never sees a
				// file open) and write each file directly to the target. No scratch WIM, no antivirus slowdown, and
				// it fits a smaller target. Stage 1 fidelity = data + timestamps + hardlinks (no ACL/reparse/WOF yet).
				// A poller drives the bar/ETA off the target partition's growing used space (like the wimlib path).
				Task rawPoll = PollPartitionUsedSpaceAsync(st.RealRoot, rawPollCts.Token, rawEngine: true);
				_suppressLineProgress = true;
				try { st.RawStats = await RawNtfsWriteCloneAsync(st.ShadowLetter, st.WindowsLetter, st.RealRoot); }
				finally { _suppressLineProgress = false; rawPollCts.Cancel(); try { await rawPoll; } catch { } TryDeleteFile(captureConfigPath); }
			}
			else if (st.UseDismEngine)
			{
				// Hybrid engine: the snapshot was captured to dismWimPath by DISM (antivirus-transparent) BEFORE the
				// format. Apply that local WIM with wimlib, which tolerates the security-label quirks that make
				// dism.exe /Apply-Image fail with error 1299 on some live-captured Windows installs.
				await DismApplyWimAsync(st.DismWimPath!, st.WimlibPath, st.WindowsLetter, st.RealRoot);
				TryDeleteFile(captureConfigPath);
			}
			else
			using (var clonePollCts = new CancellationTokenSource())
			{
				Task pollTask = PollPartitionUsedSpaceAsync(st.RealRoot, clonePollCts.Token);
				_suppressLineProgress = true; // poller is the single progress source for the piped clone
				try
				{
					await StreamCloneWithWimlibAsync(st.WimlibPath, st.SourceRoot, st.WindowsLetter, captureConfigPath);
				}
				finally
				{
					_suppressLineProgress = false;
					clonePollCts.Cancel();
					try { await pollTask; } catch { }
					TryDeleteFile(captureConfigPath);
				}
			}
			// A stopped RAW copy returns normally (no external process to kill), unlike the wimlib/DISM paths which
			// throw. Without this guard, a user Stop mid-copy would fall through and finalize a half-written tree as a
			// "completed" clone (st.CopyOk only checks a few early boot files/dirs that are created first).
			if (st.UseRawEngine && (stopRequested || internalOperationStopped))
			{
				throw new StoppedException(L("OpStoppedPartial"));
			}
			// A mid-copy disk-full leaves the tree partial while the few early boot files still pass copyOk — fail loudly
			// instead of finalizing an incomplete clone as "completed".
			if (st.UseRawEngine && st.RawStats != null && st.RawStats.DiskFull > 0)
			{
				throw new UserFacingException(L("ErrOutOfSpaceTarget"));
			}
			st.CopyOk = File.Exists(Path.Combine(st.RealWindowsFolder, "System32", "winload.efi")) &&
				File.Exists(Path.Combine(st.RealWindowsFolder, "System32", "config", "SYSTEM")) &&
				Directory.Exists(Path.Combine(st.RealRoot, "Program Files")) &&
				Directory.Exists(Path.Combine(st.RealRoot, "ProgramData")) &&
				Directory.Exists(Path.Combine(st.RealRoot, "Users"));
			if (!st.CopyOk)
			{
				string failureReportPath = WriteFullRootUsbCloneReport(targetDisk, st.ReportRoot, st.DiskpartPath, st.ShadowLetter, st.SourceRoot, st.RealRoot, st.RealWindowsFolder, st.BootLetter, st.WindowsLetter, st.DiskpartOk, st.CopyOk, st.RegistryOk, st.BcdbootOk, st.BcdStoreOk, st.Bootx64Ok, st.LoaderPathOk, st.CopyResult, st.DiskpartOutput, st.RegistryOutput, st.BcdbootOutput, st.BcdEnumOutput, st.VerifyRan, st.VerifyVerifiedFiles, st.VerifyVerifiedBytes, st.VerifyMismatches, st.VerifyUnverifiable, st.VerifySamples, st.VerifyUnverifiableSamples, st.UnattendWritten, overallOk: false);
				SetToolOutput(File.ReadAllText(failureReportPath, Encoding.UTF8));
				Log("Full root clone report written before failure: " + failureReportPath);
				throw new InvalidOperationException("Faithful WIM clone did not produce a complete Windows root.\n\nReport: " + failureReportPath);
			}
	}

	private async Task RestoreUnicodeLabelsAsync(IEnumerable<ExtraPartitionSpec> partitions)
	{
		foreach (ExtraPartitionSpec p in partitions.Where(p => p.Label.Any(c => c > 127)))
			await RunProcessAsync("powershell.exe", "-NoProfile -Command "
				+ QuoteArgument($"Set-Volume -DriveLetter {p.Letter} -NewFileSystemLabel {PsQuote(p.Label)}"), allowFailure: true);
	}

	private async Task FullRootCloneDataPartitionsAsync(FullRootCloneState st)
	{
			// Clone the source PC's other data partitions, each into its target partition (VSS snapshot + wimlib).
			st.DataCloneFailures = 0;
			if (st.DataCloneJobs.Count > 0)
			{
				string dataConfigPath = Path.Combine(ElevatedTemp.Path, $"driveforge-data-config-{Guid.NewGuid():N}.ini");
				await File.WriteAllTextAsync(dataConfigPath, "[ExclusionList]\r\n\\System Volume Information\r\n\\$Recycle.Bin\r\n\\pagefile.sys\r\n\\hiberfil.sys\r\n\\swapfile.sys\r\n", Encoding.ASCII);
				try
				{
					int jobNum = 0;
					foreach (var job in st.DataCloneJobs)
					{
						jobNum++;
						SetStage(string.Format(L("StgCloningDataPart"), job.Source, job.Target, jobNum, st.DataCloneJobs.Count), 70.0);
						_progressBand = (70.0, 74.0);
						Log($"Cloning data partition {job.Source}: -> {job.Target}: (VSS snapshot + wimlib).");
						ShadowCopyInfo? dataShadow = null;
						string? dataShadowDos = null;
						char dataShadowLetter = GetFreeDriveLetter(st.CurrentTargetLetter, st.BootLetter, st.WindowsLetter, st.ShadowLetter, job.Target);
						try
						{
							// An hour or more can pass between planning and here: the letter must still mean the same volume.
							if (!st.DataSourceVolumes.TryGetValue(job.Source, out string? plannedVolume) || plannedVolume == null
								|| !string.Equals(plannedVolume, VolumeIdOf(job.Source + ":\\"), StringComparison.OrdinalIgnoreCase))
								throw new IOException(string.Format(L("PtIdentityChanged"), job.Source));
							dataShadow = await CreateShadowCopyAsync(job.Source + ":\\");
							dataShadowDos = GetDosDeviceTarget(dataShadow.DeviceObject);
							MapSnapshotDrive(dataShadowLetter, dataShadowDos);
							await StreamCloneWithWimlibAsync(st.WimlibPath, dataShadowLetter + ":\\", job.Target, dataConfigPath);
							Log($"Data partition {job.Source}: cloned to {job.Target}:.");
						}
						catch (Exception) when (stopRequested || internalOperationStopped)
						{
							throw new StoppedException(L("OpStoppedPartial"));
						}
						catch (Exception dpEx)
						{
							st.DataCloneFailures++;
							Log($"WARNING: cloning data partition {job.Source}: failed: {dpEx.Message} (Windows clone is unaffected).");
						}
						finally
						{
							if (!string.IsNullOrWhiteSpace(dataShadowDos)) UnmapSnapshotDrive(dataShadowLetter, dataShadowDos);
							if (dataShadow != null) await DeleteShadowCopyAsync(dataShadow.Id);
						}
					}
				}
				finally
				{
					TryDeleteFile(dataConfigPath);
				}
			}
	}

	private async Task FullRootVerifyContentAsync(FullRootCloneState st)
	{
			if (st.UseDismEngine)
			{
				// The DISM engine already verified the captured WIM (dism /Get-WimInfo) before applying. A content
				// re-verify would RE-READ the source (WinSxS) through file APIs, which the antivirus scans — re-
				// introducing the very slowdown the DISM engine avoids. Skip it; the structural checks above already
				// confirm a complete, bootable Windows root.
				Log("Content verification skipped in Microsoft-engine mode: the captured image was already verified, and re-reading the source here would be scanned by antivirus (slow).");
				// "Verify cloned data after writing" was ticked and listed in the confirmation, and what DISM checked
				// is its own captured image, not the files this run wrote onto the target. The engine can also be
				// chosen FOR the person - answering Yes at the antivirus prompt sets it - so the one thing they asked
				// for could be dropped by a dialog that only mentioned speed, and `ok` stays true either way because
				// st.VerifyRan is false. Say which check ran instead of leaving "Finished" to imply this one did.
				if (st.OptVerifyContent) NotePromiseWithheld(L("MbVerifySkippedDism"));
			}
			else if (st.OptVerifyContent)
			{
				SetStage(L("StgVerifyCloned"), 74.0);
				Log("Content verification (sampled): every file's presence + size is checked; boot-critical files plus a 1-in-8 sample of the rest are byte-compared against the VSS snapshot.");
				Log("Sampled files <= 64 MB are compared in full; every file larger than that is spot-checked on its first/middle/last 4 MB.");
				// Re-point the live progress bar/ETA at the verification phase: total = bytes actually on the
				// Windows partition, done resets to 0 so the timer shows verify GiB, speed and remaining time.
				long verifyTotalBytes = 0;
				try { var di = new DriveInfo(st.RealRoot); verifyTotalBytes = Math.Max(0L, di.TotalSize - di.TotalFreeSpace); } catch { }
				progressDoneGiB = 0.0;
				progressTotalGiB = Math.Max(0.5, verifyTotalBytes / 1073741824.0);
				progressSpeedMb = 0.0; _speedWindow.Clear();   // verify is a new phase: its first ETA must not come from the copy speed
				_progressBand = (74.0, 82.0); _checkingBytes = true;
				await Task.Run(() => VerifyCloneContent(st.RealRoot, st.SourceRoot, IsNtfsCloneExcluded, out st.VerifyVerifiedFiles, out st.VerifyVerifiedBytes, out st.VerifyMismatches, out st.VerifyUnverifiable, st.VerifySamples, st.VerifyUnverifiableSamples, detectMissing: true,
					sourceExclude: st.UseRawEngine ? null : WimlibCaptureExclusion()));
				st.VerifyRan = !stopRequested && !internalOperationStopped;
				Log(st.VerifyRan
					? $"Content verification finished: {st.VerifyVerifiedFiles:N0} files OK ({FormatBytes(st.VerifyVerifiedBytes)}), {st.VerifyMismatches:N0} mismatches, {st.VerifyUnverifiable:N0} unverifiable (protected source files)."
					: "Content verification was interrupted before completing.");
			}
			else
			{
				Log("Content verification skipped (disabled in Options).");
			}
	}

	private async Task FullRootApplyRegistryAndUnattendAsync(FullRootCloneState st)
	{
			// 82, not 80: the copy phase advances through the 40..82 band, and SetStage assigns the bar absolutely,
			// so any post-copy stage below 82 makes the bar visibly walk backwards at the very end of a long copy.
			SetStage(L("StgApplyPortable"), 82.0);
			// The raw engine now preserves ACLs, hardlinks and the copied AppX state (registry hives + package files)
			// faithfully — like the WIM/DISM image apply — so it uses faithfulMode too: skip the AppX re-registration
			// (which reset the ms-screenclip URI association) and leave antivirus working (no Re-Enable script needed).
			st.RegistryOutput = await ApplyPortableRegistrySettingsToRealCloneAsync(st.RealWindowsFolder, st.OptBypassRequirements, st.OptBypassAccount, portableMode: !st.OptInternalTarget, keepHostDisksOffline: !st.OptInternalTarget);
			st.RegistryOk = !st.RegistryOutput.Contains("FAILED", StringComparison.OrdinalIgnoreCase);
			if (!st.RegistryOk)
			{
				throw new InvalidOperationException("Portable registry preparation failed. See the Step 20 report.");
			}

			SetStage(L("StgWriteUnattend"), 86.0);
			st.UnattendWritten = WritePortableUnattend(st.RealWindowsFolder);
			Log(st.UnattendWritten
				? "First-boot answer file written (unattend.xml) — SanPolicy=4, PersistAllDeviceInstalls, OOBE skip."
				: "WARNING: could not write the first-boot answer file (unattend.xml).");
	}

	private async Task FullRootMakeBootableAsync(FullRootCloneState st)
	{
			SetStage(L("StgMakeCloneBootable"), 88.0);
			// /f ALL writes BOTH the BIOS boot files (bootmgr + \Boot\BCD) and the UEFI boot files onto the
			// active FAT32 partition, so the single stick boots on legacy-BIOS PCs AND on UEFI PCs.
			st.BcdbootOutput = await RunBcdbootAsync(st.RealWindowsFolder, st.BootLetter);
			st.BcdbootOk = true;
			st.BcdStoreOk = File.Exists(st.BcdStore);
			EnsureUefiRemovableFallback(st.BootLetter);
			// Check the arch-correct UEFI fallback name (EnsureUefiRemovableFallback writes bootia32/aa64/x64 per the
			// image's architecture) instead of a hardcoded bootx64.efi — else a valid ARM64/x86 clone is flagged failed.
			st.Bootx64Ok = File.Exists(st.BootLetter + ":\\EFI\\Boot\\" + UefiFallbackNameFor(st.BootLetter + ":\\EFI\\Microsoft\\Boot\\bootmgfw.efi"));
			if (st.BcdStoreOk)
			{
				st.BcdEnumOutput = await RunProcessCaptureAsync("bcdedit.exe", "/store " + QuoteArgument(st.BcdStore) + " /enum all");
				st.LoaderPathOk = st.BcdEnumOutput.Contains(@"path                    \Windows\system32\winload.efi", StringComparison.OrdinalIgnoreCase)
					&& st.BcdEnumOutput.Contains("osdevice                partition=" + st.WindowsLetter + ":", StringComparison.OrdinalIgnoreCase)
					&& st.BcdEnumOutput.Contains(@"systemroot              \Windows", StringComparison.OrdinalIgnoreCase);
			}
	}

	private async Task FullRootApplyPermsAndBitLockerAsync(FullRootCloneState st)
	{
			// Raw engine: apply owners/ACLs LAST — after registry + bcdboot post-processing — so a restrictive source
			// ACL on the hive files / config dir can't block the portable-registry step (which failed when ACLs were
			// applied during the copy). The snapshot is still mapped here; it is released in the finally block.
			if (st.UseRawEngine)
			{
				SetStage(L("StgApplyPerms"), 92.0);
				try { await RawNtfsApplySecurityAsync(st.ShadowLetter, st.RealRoot); }
				catch (Exception secEx) { st.SecurityPassFailed = true; Log("WARNING: raw-engine permission pass failed: " + secEx.Message + " (clone is usable; permissions may be default).") ; }
			}

			st.BitLockerRequestedButFailed = false;
			if (st.OptBitLocker)
			{
				try
				{
					await EnableBitLockerAsync(st.WindowsLetter, st.OptBitLockerResume);
				}
				catch (Exception blEx)
				{
					// A clone without encryption is still bootable, so this is not fatal — but the user asked for BitLocker
					// so flag it into `ok` and warn in the dialog instead of
					// reporting a plain success. Note a recovery-key file exists only if the run got as far as `-on`: a
					// failure at `-protectors -add` (what Windows Home does) throws before that file is written.
					st.BitLockerRequestedButFailed = true;
					Log("WARNING: BitLocker step failed on the clone: " + blEx.Message + " (the clone is still usable; encryption was NOT applied).");
				}
			}
	}

	private async Task FullRootReportAndFinishAsync(DiskItem targetDisk, FullRootCloneState st)
	{
			SetStage(L("StgWriteReport"), 96.0);
			// A raw-engine clone that skipped files (unreadable/torn source records or target write errors) is INCOMPLETE
			// even though the few boot files copyOk checks exist. And a Stop during verify/registry/bcdboot leaves
			// verifyRan=false, which would otherwise NOT block ok. Treat both as review-needed, never a clean success.
			bool rawIncomplete = st.RawStats != null && st.RawStats.Errors > 0;
			// Regions of real file data that could NOT be read from the source (bad sectors / a truncated run-list) and
			// were filled with zeros to keep the file length correct. The clone is complete in size but those bytes are
			// LOST — that is not a byte-faithful clone, so treat it as review-needed like a dropped-file error.
			long rawZeroFilled = st.RawStats != null ? st.RawStats.RunShortfalls + st.RawStats.ReadShortfalls : 0;
			bool ok = st.DiskpartOk && st.CopyOk && st.RegistryOk && st.BcdbootOk && st.BcdStoreOk && st.Bootx64Ok && st.LoaderPathOk && st.DataCloneFailures == 0 && !st.SecurityPassFailed && !st.PartitionsCapped && !st.BitLockerRequestedButFailed && !rawIncomplete && rawZeroFilled == 0 && !stopRequested && !internalOperationStopped && (!st.VerifyRan || st.VerifyMismatches == 0);
			// A report is only SAVED TO DISK (Desktop folder + .txt) when the clone needs review — a clean success is
			// shown in-app below and leaves nothing behind on the Desktop.
			string? reportPath = null;
			string reportText;
			if (ok)
			{
				reportText = BuildFullRootUsbCloneReportText(targetDisk, persisted: false, null, null, st.ShadowLetter, st.SourceRoot, st.RealRoot, st.RealWindowsFolder, st.BootLetter, st.WindowsLetter, st.DiskpartOk, st.CopyOk, st.RegistryOk, st.BcdbootOk, st.BcdStoreOk, st.Bootx64Ok, st.LoaderPathOk, st.CopyResult, st.DiskpartOutput, st.RegistryOutput, st.BcdbootOutput, st.BcdEnumOutput, st.VerifyRan, st.VerifyVerifiedFiles, st.VerifyVerifiedBytes, st.VerifyMismatches, st.VerifyUnverifiable, st.VerifySamples, st.VerifyUnverifiableSamples, st.UnattendWritten, overallOk: ok);
			}
			else
			{
				reportPath = WriteFullRootUsbCloneReport(targetDisk, st.ReportRoot, st.DiskpartPath, st.ShadowLetter, st.SourceRoot, st.RealRoot, st.RealWindowsFolder, st.BootLetter, st.WindowsLetter, st.DiskpartOk, st.CopyOk, st.RegistryOk, st.BcdbootOk, st.BcdStoreOk, st.Bootx64Ok, st.LoaderPathOk, st.CopyResult, st.DiskpartOutput, st.RegistryOutput, st.BcdbootOutput, st.BcdEnumOutput, st.VerifyRan, st.VerifyVerifiedFiles, st.VerifyVerifiedBytes, st.VerifyMismatches, st.VerifyUnverifiable, st.VerifySamples, st.VerifyUnverifiableSamples, st.UnattendWritten, overallOk: ok);
				reportText = File.ReadAllText(reportPath, Encoding.UTF8);
			}
			progressDoneGiB = ok ? progressTotalGiB : Math.Max(progressTotalGiB * 0.85, 0.85);
			SetStage(ok ? L("StgCloneDone") : L("StgCloneDoneReview"), 100.0);
			SetToolOutput(reportText);
			// Show the report that SetToolOutput just filled - it lives on the Details tab - and say the clone
			// finished. This used to go through SelectDriveTool, which made three mistakes at once: it asked
			// for tab 5 (there are four), it set the selected DIAGNOSTIC tool to SMART as a side effect of
			// finishing a clone (so the next press of Start ran SMART details), and it passed the status line
			// in English. StgCloneDone/StgCloneDoneReview already say it in all seventeen languages.
			SelectDriveToolTab(3);
			SetToolStatus(L(ok ? "StgCloneDone" : "StgCloneDoneReview"));
			Log(reportText);
			// A clean success has no report on disk this run — clear any stale pointer from an earlier failed run so
			// "Open Report" never opens an unrelated old report.
			if (reportPath != null) SetLastReport(reportPath);
			else { lastReportPath = ""; OpenReportButton.IsEnabled = false; }
			// Flush the target volumes so it is safe to unplug as soon as the dialog is dismissed.
			await FlushVolumesAsync(st.BootLetter, st.WindowsLetter);
			// Freeze the timer and clear the busy state BEFORE the modal dialog so the elapsed time stops
			// at completion (not when the dialog is dismissed) and closing the app afterwards does not warn.
			operationTimer.Stop();
			operationStopwatch.Stop();
			UpdateProgressStats();
			SetBusy(busy: false);
			NotifyOperationDone(ok);
			if (headlessRun) return;
			bool cloneDialogOk = ok;
			// Surface data-partition clone failures in the completion dialog — the Windows checks alone can't reflect them.
			string dataCloneNote = st.DataCloneFailures > 0 ? "\n\n" + string.Format(L("MbCloneDataFail"), st.DataCloneFailures, st.DataCloneJobs.Count) : "";
			string bitLockerFailNote = st.BitLockerRequestedButFailed ? "\n\n" + L("MbCloneBitlockerFailed") : "";
			string rawErrorsNote = rawIncomplete ? "\n\n" + string.Format(L("MbCloneFilesSkipped"), st.RawStats!.Errors) : "";
			string rawZeroNote = rawZeroFilled > 0 ? "\n\n" + string.Format(L("MbRawZeroFilled"), rawZeroFilled) : "";
			string reportNote = reportPath != null ? "\n\n" + L("MbCloneReportLabel") + "\n" + reportPath : "";
			MessageBox.Show((ok ? L("MbCloneDoneOk") : L("MbCloneDoneReview")) + dataCloneNote + bitLockerFailNote + rawErrorsNote + rawZeroNote + "\n\n" + L("MbCloneBody") + "\n\n" +(bitLockerEncrypting ? L("MbCloneBitlockerBusy") : L("MbCloneSafeRemove")) + "\n\n" + L("MbCloneBootHelp") + reportNote + BuildWithheldPromiseSummary() + BuildSkippedHiveSummary() + "\n\n" + L("MbAvCloneNote"), "DriveForge", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Exclamation);
			// No MaybeOfferDonation() here any more: NotifyOperationDone above already armed it, and the offer
			// now waits for this dialog to close by itself. Asking twice is what advanced the saved counter
			// two per run.
			if (st.OptEjectWhenDone && !bitLockerEncrypting && await VerifyTargetDiskUnchangedAsync(targetDisk, silent: true)) await EjectDiskAsync(targetDisk.Number);   // a dialog may have been open for any length of time: never eject whichever disk holds the number now
	}
}
