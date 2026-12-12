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
	private sealed record ProcessResult(int ExitCode, string Output);

	// StatusKind ("good"/"warn"/"bad"/"info") is a stable, language-independent token that drives the
	// Status column's colour (via XAML DataTriggers), so the visible Status text can be localized freely.
	private sealed record SmartRow(string Id, string Name, string Value, string Status, string StatusKind);

	private sealed record EditionItem(int Index, string Name)
	{
		public override string ToString()
		{
			return $"{Index}: {Name}";
		}
	}

	private sealed record DiskItem(int Number, string FriendlyName, string BusType, string MediaType, string HealthStatus, string OperationalStatus, long Size, string PartitionStyle, bool IsSystem, IReadOnlyList<char> DriveLetters)
	{
		// Captured at scan time so a destructive write can re-check the disk number still points to the same
		// physical drive (numbers can shift when drives are unplugged/replugged between the scan and the write).
		public string Serial { get; init; } = "";

		// The device INSTANCE path (Get-Disk's .Path), e.g. \\?\usbstor#disk&ven_...#7&1a2b3c&0&3#{...}.
		// It encodes the port the drive is plugged into, so it is the only field that tells two identical
		// sticks out of one bulk pack apart: they share size, friendly name and, very often, an empty serial.
		// Empty when Windows exposes none - every comparison below is skipped in that case rather than failing.
		public string DevicePath { get; init; } = "";

		// Ranks the disk pickers, so that the DEFAULT selection is a drive it is safe to erase.
		//
		// This used to answer yes for anything on SATA and for anything with "SSD" in its model name. Both are
		// how INTERNAL drives present themselves: a desktop's own disks are SATA, and internal NVMe drives are
		// called "INTEL SSDPEKNU010TZ" or "Samsung SSD 970 EVO". Measured on the machine this was found on, that
		// put its internal 954 GB NVMe first in the list and pre-selected for Create Windows USB, Clone, Restore,
		// Format and Wipe - the one place a destructive default must never land. Only a bus that means "attached
		// by cable" counts now; a model name may still say so for itself.
		public bool IsLikelyUsbOrExternal
		{
			get
			{
				if (BusType.Contains("USB", StringComparison.OrdinalIgnoreCase)
					|| BusType.Contains("1394", StringComparison.OrdinalIgnoreCase)
					|| BusType.Equals("SD", StringComparison.OrdinalIgnoreCase)
					|| BusType.Equals("MMC", StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}
				return FriendlyName.Contains("Portable", StringComparison.OrdinalIgnoreCase)
					|| FriendlyName.Contains("External", StringComparison.OrdinalIgnoreCase);
			}
		}

		public string HealthText
		{
			get
			{
				if (!string.Equals(HealthStatus, "Healthy", StringComparison.OrdinalIgnoreCase))
				{
					return string.Format(L("DkHealth"), (HealthStatus + "/" + OperationalStatus).TrimEnd('/'));
				}
				return L("DkHealthOk");
			}
		}

		// The status exactly as Windows reports it - "Healthy"/"Warning"/"Unhealthy" from the storage layer, plus
		// OperationalStatus ("OK", "Degraded", ...) - which is English whatever the interface language is.
		//
		// EVERY DECISION about this drive reads this. HealthText above is a TRANSLATED label and is for display only.
		// Deciding from it is how a perfectly healthy drive came to be reported as failing in Chinese, Japanese and
		// Hindi: those three translate the healthy label outright ("health: OK" -> "健康：正常"), so a check looking for
		// the English word "OK" found none and concluded the drive was bad. The other fourteen languages happen to
		// leave "OK" inside the translation, which is the only reason this went unnoticed - and exactly why no new
		// translation may be trusted to keep it.
		public string RawHealth => (HealthStatus + "/" + OperationalStatus).Trim('/');

		public override string ToString()
		{
			string value = ((DriveLetters.Count == 0) ? L("DkNoLetter") : string.Join(", ", DriveLetters.Select((char letter) => letter + ":")));
			string value2 = (IsSystem ? " - " + L("DkSystemDisk") : "");
			return $"{string.Format(L("DkRow"), Number)} - {FriendlyName} - {FormatBytes(Size)} - {BusType}/{MediaType} - {HealthText} - {value}{value2}";
		}
	}

	// How ONE drive ended. There is deliberately no batch-wide "it succeeded" anywhere in this code: with
	// several targets a single verdict is always a lie about the others, so the run is a list of these.
	private enum DriveWriteOutcome
	{
		NotAttempted,      // never reached - nothing was offlined, cleaned or written on it
		IdentityChanged,   // this disk number no longer points at the drive that was reviewed
		Rejected,          // refused before it was touched (system disk, too small, holds the image)
		Written,           // the image is on it; no read-back was asked for
		Verified,          // read back byte for byte and identical
		VerifyFailed,      // read back and DIFFERENT - the drive took the bytes but did not keep them
		VerifyStopped,     // written, then the read-back was stopped part-way
		Stopped,           // stopped mid-write: the image on it is partial
		Failed             // threw
	}

	private sealed record DriveWriteResult(int DiskNumber, string FriendlyName, long Size, DriveWriteOutcome Outcome)
	{
		public long VerifyMismatchAt { get; init; } = -1L;   // byte offset of the first difference, when Outcome is VerifyFailed
		public TimeSpan Elapsed { get; init; }
		public string? Reason { get; init; }                 // already-localised sentence, for the outcomes that have one
		public Exception? Error { get; init; }               // the throw itself, so the caller can show it the usual way
		public bool LeftOffline { get; init; }               // BOTH online attempts failed: Windows still has this disk offline
		public string Identity { get; init; } = "";   // the drive's serial, when it has one: the disk NUMBER is stale the moment the run ends

		// Narrow on purpose - this gates the success chime and the donation offer, and a run the user stopped,
		// or one whose read-back differed, is not a success even though bytes reached the drive.
		public bool Ok => Outcome is DriveWriteOutcome.Written or DriveWriteOutcome.Verified;

		// True when the whole image reached the drive, whatever happened afterwards.
		public bool Wrote => Outcome is DriveWriteOutcome.Written or DriveWriteOutcome.Verified
			or DriveWriteOutcome.VerifyFailed or DriveWriteOutcome.VerifyStopped;
	}

	// One row of the duplicator's drive list. Mirrors CleanCategory: a small INotifyPropertyChanged model
	// rendered by a DataTemplate, so the rows carry no x:Name and no English literal of their own.
	private sealed class DupTarget : System.ComponentModel.INotifyPropertyChanged
	{
		public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
		private void OnPC(string n) => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(n));
		public DiskItem Disk = null!;
		public string Key = "";
		public Action<DupTarget>? OnToggled;
		private string _row = ""; public string Row { get => _row; set { _row = value; OnPC(nameof(Row)); } }
		private string? _reason; public string? Reason { get => _reason; set { _reason = value; OnPC(nameof(Reason)); OnPC(nameof(ReasonVisibility)); } }
		public Visibility ReasonVisibility => string.IsNullOrEmpty(_reason) ? Visibility.Collapsed : Visibility.Visible;
		private bool _eligible; public bool Eligible { get => _eligible; set { _eligible = value; OnPC(nameof(Eligible)); } }
		private bool _checked; public bool IsChecked { get => _checked; set { if (_checked != value) { _checked = value; OnPC(nameof(IsChecked)); OnToggled?.Invoke(this); } } }
	}

	private sealed record SpeedResult(double SequentialWriteMb, double Random4KWriteMb, SpeedRating Rating, string Message);

	private sealed record ShadowCopyInfo(string Id, string DeviceObject);

	private sealed record NtfsCopyTestResult(string Source, string Target, long Files, long Directories, long Bytes, long Skipped, long ResumeSkippedFiles, long ResumeSkippedBytes, bool StopRequested, bool ResumeMode, long SecurityCopied, long SecurityErrors, long HardlinksDetected, long HardlinksRecreated, long HardlinkFallbackCopied, long ReparseCopied, long ReparseSkipped, long BackupFallbackCopied, long BackupFallbackFailed, long ValidatedFiles, long ValidatedDirectories, long ValidatedBytes, long ValidationMismatches, long ValidationTransientDifferences, int Errors, List<string> SampleErrors, List<string> SampleRecoveries, List<string> SampleWarnings, List<string> SampleValidationErrors, List<string> SampleTransientValidation);

	private enum SpeedRating
	{
		Unknown,
		Bad,
		Usable,
		Good
	}

	private sealed class AppSettings
	{
		public bool BypassRequirements { get; set; }
		public bool BypassAccount { get; set; }
		public bool DataPartition { get; set; }
		public bool VerifyContent { get; set; } = true;
		public bool VerifyImageWrite { get; set; } = true;
		public bool CompactImage { get; set; } = true;
		public bool HasRunBefore { get; set; }
		public bool SoundOnFinish { get; set; } = true;
		public bool FlashOnFinish { get; set; } = true;
		public bool RememberLastTask { get; set; }
		public int LastTask { get; set; } = ModeExperimentalNtfsFullRootUsbClone;
		public bool ShowDonatePrompt { get; set; } = true;
		public int SuccessCount { get; set; }
		public double WinLeft { get; set; } = double.NaN;
		public double WinTop { get; set; } = double.NaN;
		public double WinWidth { get; set; } = double.NaN;
		public double WinHeight { get; set; } = double.NaN;
		public bool WinMaximized { get; set; } = true;
	}

	// One extra NTFS partition to create after Windows. SizeMb <= 0 means "use the remaining space"
	// (valid only for the last extra). Letter is the temporary drive letter; Label is the volume label.
	private sealed record ExtraPartitionSpec(int SizeMb, char Letter, string Label);

	private sealed record SourceDataPartition(char Letter, string Label, long UsedBytes, long SizeBytes);

	private sealed class HealthSnap { public string Serial { get; set; } = ""; public DateTime Date { get; set; } public string Health { get; set; } = ""; public string Temp { get; set; } = ""; }

	// Overwrites only the FREE space of a volume so already-deleted files become unrecoverable, while leaving the
	// existing files untouched. Fills the free space with overwrite data, then removes it.
	private enum WipeMedia { Hdd, Ssd, Unknown }

	// One row in the cleaner: its key, the checkbox/size labels, and special-action flags.
	// Data-driven cleanable category: pure data + INotifyPropertyChanged so new categories are just rows, and the
	// UI (grouped, risk-badged tree) binds straight to a list. Risk: 0 green (safe), 1 amber (regenerates / costs
	// something), 2 red (advanced / privacy action). RegKeys = HKCU subkeys whose values are cleared.
	private sealed class CleanCategory : System.ComponentModel.INotifyPropertyChanged
	{
		public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
		private void OnPC(string n) => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(n));
		public string Key = "";
		public string LabelKey = "";
		public string GroupKey = "";
		public string DescKey = "";
		public int Risk;
		public bool RecycleBin, DnsCache, Clipboard;
		public string[] RegKeys = System.Array.Empty<string>();
		private string _label = ""; public string Label { get => _label; set { _label = value; OnPC(nameof(Label)); } }
		private string _group = ""; public string Group { get => _group; set { _group = value; OnPC(nameof(Group)); } }
		private string _desc = ""; public string Desc { get => _desc; set { _desc = value; OnPC(nameof(Desc)); } }
		private long _size = -1; public long Size { get => _size; set { _size = value; OnPC(nameof(Size)); } }
		private string _sizeText = ""; public string SizeText { get => _sizeText; set { _sizeText = value; OnPC(nameof(SizeText)); } }
		private bool _checked; public bool IsChecked { get => _checked; set { if (_checked != value) { _checked = value; OnPC(nameof(IsChecked)); } } }
	}

	// ---------- Disk space analyzer (largest files + duplicates + folder treemap) ----------

	private sealed class BigFileRow
	{
		public bool Selected { get; set; }
		public string Name { get; set; } = "";
		public string Folder { get; set; } = "";
		public string SizeText { get; set; } = "";
		public long Size { get; set; }
		public string FullPath { get; set; } = "";
		public DateTime Modified { get; set; }
		public string DateText { get; set; } = "";
	}

	private sealed class DupRow : System.ComponentModel.INotifyPropertyChanged
	{
		public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
		private void OnPC(string n) => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(n));
		private bool _selected, _keep, _isReference;
		// Notify so the green/red row colour updates live when the user (or a rule) ticks a box.
		public bool Selected { get => _selected; set { if (_selected != value) { _selected = value; OnPC(nameof(Selected)); } } }
		public bool Keep { get => _keep; set { if (_keep != value) { _keep = value; OnPC(nameof(Keep)); } } }
		// A file inside the user's "protected" (master) folder: always kept, can never be ticked for deletion.
		public bool IsReference { get => _isReference; set { if (_isReference != value) { _isReference = value; OnPC(nameof(IsReference)); OnPC(nameof(CanDelete)); } } }
		public bool CanDelete => !_isReference;
		public int Group { get; set; }
		public string Name { get; set; } = "";
		public string Folder { get; set; } = "";
		public string SizeText { get; set; } = "";
		public long Size { get; set; }
		public string FullPath { get; set; } = "";
		public DateTime Modified { get; set; }
		public string DateText { get; set; } = "";
	}

	private sealed class AnalyzeResult
	{
		public long TotalSize; public int FileCount;
		public List<(string Name, long Size)> Folders = new();
		public List<BigFileRow> Big = new();
		public List<DupRow> Dupes = new();
		public int RedundantCount; public long RedundantBytes;
		public bool Truncated; // true when caps were hit during the walk -> results may be incomplete
		public string Root = "";
		// Per-folder roll-ups (full path -> value), accumulated up the tree for the drill-down treemap + colour lenses.
		public Dictionary<string, long> FolderSize = new(StringComparer.OrdinalIgnoreCase);
		public Dictionary<string, DateTime> FolderNewest = new(StringComparer.OrdinalIgnoreCase);
		public Dictionary<string, long[]> FolderCat = new(StringComparer.OrdinalIgnoreCase);
	}

	// Distros whose latest ISO is resolved live from a stable source (durable — no hard-coded versions).
	private enum IsoKind { Direct, Index, TwoStep }

	private sealed class IsoEntry { public string Label = ""; public IsoKind Kind; public string A = ""; public string B = ""; public string C = ""; }

	// ---- Move a partition (MBR data disks): relocate its sectors and rewrite the table entry ----
	// Windows can't move partitions; this is the "dedicated manager" piece. Experimental, MBR-only, heavily gated.
	private sealed class MbrEntry { public int Index; public byte Type; public long StartLBA; public long Sectors; public string Fs = ""; }

	private sealed class GptInfo
	{
		public int SectorSize;
		public long BackupHeaderLBA;
		public long FirstUsableLBA, LastUsableLBA;
		public long PrimaryEntriesLBA, BackupEntriesLBA;
		public int NumEntries, EntrySize, HeaderSize;
		public byte[] PrimaryHeader = Array.Empty<byte>();
		public byte[] BackupHeader = Array.Empty<byte>();
		public byte[] Entries = Array.Empty<byte>();
		public bool Verified;
	}

	// ---- Find lost partitions (read-only): scan the raw disk for volume boot records ----
	private sealed class FoundPart { public long Offset; public long Bytes; public string Fs = ""; public string Label = ""; public bool Mounted; }

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	private struct ReasonContext
	{
		public uint Version;
		public uint Flags;
		[MarshalAs(UnmanagedType.LPWStr)]
		public string SimpleReasonString;   // overlays the first member of the REASON_CONTEXT union
	}

	/// <summary>Marks a failure whose message is already in the user's language, so ShowError prints it
	/// as it is - with no technical-detail label - and offers no bug report.</summary>
	private interface IUserFacingMessage { }

	/// <summary>A refusal the user can act on, already translated. It stays an InvalidOperationException
	/// because flows like the VHDX restore use that type to tell a refusal apart from a probe failure
	/// (`catch (InvalidOperationException) { throw; } catch { }`): a refusal that changed type would be
	/// swallowed by that second catch and the restore would run on to a drive it had just refused.</summary>
	private sealed class UserFacingException : InvalidOperationException, IUserFacingMessage
	{
		public UserFacingException(string message) : base(message) { }
	}

	/// <summary>The same, for the disk-access refusals thrown as IOException, which keep that type so
	/// every `catch (IOException)` around them behaves exactly as before.</summary>
	private sealed class UserFacingIoException : IOException, IUserFacingMessage
	{
		public UserFacingIoException(string message) : base(message) { }
	}

	/// <summary>A stop the user asked for, carrying a translated message. Derives from
	/// OperationCanceledException so the typed catches that already recognise a cancel still do.</summary>
	private sealed class StoppedException : OperationCanceledException, IUserFacingMessage
	{
		public StoppedException(string message) : base(message) { }
	}

	// A row with no recovery payload at all. Its own type because the recovery writes this one into the
	// row that caused it: the advice it carries - scan the drive again - is useless inside a failure
	// count, which is where the bare catch in RecoverPickedToDir had been putting it since it was
	// written. It inherits from the exception RecoverOne already threw, so nothing upstream changes
	// behaviour because of it.
	private sealed class NoRecoveryPayloadException : InvalidOperationException, IUserFacingMessage
	{
		public NoRecoveryPayloadException(string message) : base(message) { }
	}

}
