using System;
using System.Collections.Generic;
using System.Linq;

namespace DriveForge;

// Windows Setup USB - the PLANNING layer (phase 1).
//
// Everything here is a pure function of two inputs the window will read from a mounted ISO without writing anything:
// the list of files (relative path + exact length) and the text `wimlib-imagex info` printed for the install image,
// plus the size of the stick. It never touches a disk, a process, WPF or a translation: that is what lets a
// table of tests state, for each real ISO, what the app must say about it on an 8, 16 or 32 GB stick.
//
// The decision about WHAT to do with a source (copy, split, refuse) lives here; the part that will one day write
// to the stick does not exist yet and must not be reachable from this file.

internal enum SetupCpu { X86, X64, Other }

internal enum SetupFirmware { BiosOnly, BiosAndUefi }

internal enum SetupStrategy { Copy, Split, Reject }

internal enum SetupVerdict { Supported, SupportedBiosOnly, NeedsSplit, TooLargeForStick, Refused }

internal enum SetupReason
{
	None,
	/// <summary>Windows XP style (NT5) text-mode setup: a different boot chain this feature does not build.</summary>
	XpNt5,
	MissingImage,
	/// <summary>Both install.wim and install.esd, or an already split set.</summary>
	AmbiguousImage,
	/// <summary>The image listing could not be read or contradicts itself.</summary>
	InvalidMetadata,
	UnsupportedVersion,
	UnsupportedArchitecture,
	MissingBootFiles,
	/// <summary>An install.esd over the FAT32 limit: splitting an ESD is not supported.</summary>
	OversizedEsd,
	/// <summary>A file other than the install image is over the FAT32 limit.</summary>
	OversizedFile,
	InvalidManifest,
	InvalidCapacity,
	/// <summary>A file or folder name FAT32 cannot store (reserved device name, forbidden character, trailing dot or space).</summary>
	InvalidFileName,
	/// <summary>The install image needs splitting but the Windows is older than 10: split sets are only trusted for 10 and 11.</summary>
	SplitNeedsNewerWindows
}

internal sealed record SetupEntry(string Path, long Bytes);

internal sealed record SetupEdition(int Index, string Name, Version Version, SetupCpu Architecture);

internal sealed record SetupSource(
	SetupEntry? Image, IReadOnlyList<SetupEdition> Editions, SetupFirmware Firmware, SetupReason Error, Version? Version, SetupCpu Cpu);

internal sealed record SetupSpace(long Payload, long Allocated, long Overhead, long Required, int EstimatedParts, bool RequiresStaging);

internal sealed record SetupPlan(
	SetupVerdict Verdict, SetupReason Reason, SetupSource Source, SetupStrategy Strategy, SetupSpace Space, long UsableBytes, int? RecommendedGB);

internal static class WindowsSetupUsbPlanner
{
	/// <summary>FAT32's largest file: 4 GiB minus one byte. A file of exactly this size fits.</summary>
	internal const long Fat32MaxFileBytes = 4_294_967_295L;

	/// <summary>Size asked of wimlib for each part (3800 MiB). Microsoft's own instructions use the same figure.</summary>
	internal const long SplitPartBytes = 3800L * 1024 * 1024;

	/// <summary>The largest FAT32 partition the plan will make, however big the stick is.</summary>
	internal const long PartitionCapBytes = 32L * 1024 * 1024 * 1024;

	/// <summary>Cluster size assumed for planning. Windows picks 4-32 KiB by volume size; the largest is the safe one.</summary>
	internal const long ClusterBytes = 32L * 1024;

	private const long MiB = 1024L * 1024;
	private const long SplitGrowthReserve = 64 * MiB;
	private const long SafetyMargin = 64 * MiB;

	/// <summary>The stick sizes offered as a recommendation, in decimal GB as they are sold.</summary>
	private static readonly int[] StickSizesGB = { 4, 8, 16, 32, 64 };   // 64 gives the full 32 GiB partition the plan can use

	// ---------- the manifest ----------

	/// <summary>Path of an entry in one spelling: backslashes, no leading separator.</summary>
	internal static string Normalize(string path) => path.Replace('/', '\\');

	/// <summary>Whether the listing can be trusted: relative paths, no traversal, no repeats, no negative sizes.</summary>
	internal static SetupReason ValidateManifest(IReadOnlyList<SetupEntry> files)
	{
		if (files == null || files.Count == 0) return SetupReason.InvalidManifest;
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (SetupEntry f in files)
		{
			if (f == null || string.IsNullOrWhiteSpace(f.Path) || f.Bytes < 0) return SetupReason.InvalidManifest;
			string p = Normalize(f.Path);
			if (p.StartsWith('\\') || (p.Length >= 2 && p[1] == ':')) return SetupReason.InvalidManifest;
			if (p.Split('\\').Any(s => s.Length == 0 || s == "." || s == "..")) return SetupReason.InvalidManifest;
			if (!seen.Add(p)) return SetupReason.InvalidManifest;
		}
		return SetupReason.None;
	}

	private static bool HasNonEmpty(IReadOnlyList<SetupEntry> files, string path) =>
		files.Any(f => f.Bytes > 0 && string.Equals(Normalize(f.Path), path, StringComparison.OrdinalIgnoreCase));

	private static bool Has(IReadOnlyList<SetupEntry> files, string path) =>
		files.Any(f => string.Equals(Normalize(f.Path), path, StringComparison.OrdinalIgnoreCase));

	/// <summary>True for a Windows XP style CD: setup lives in I386 and there is no boot.wim to start from.</summary>
	internal static bool IsNt5Setup(IReadOnlyList<SetupEntry> files) =>
		Has(files, @"I386\ntldr") && !Has(files, @"sources\boot.wim");

	// ---------- the install image ----------

	/// <summary>The one install image to carry across: exactly one of install.wim / install.esd, and no split set already.</summary>
	internal static (SetupEntry? Image, SetupReason Error) FindSetupImage(IReadOnlyList<SetupEntry> files)
	{
		List<SetupEntry> images = files.Where(f => IsInstallImage(Normalize(f.Path))).ToList();
		if (images.Count == 0) return (null, SetupReason.MissingImage);
		bool alreadySplit = files.Any(f => System.Text.RegularExpressions.Regex.IsMatch(Normalize(f.Path), @"^sources\\install[0-9]*\.swm\z",
			System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant));   // not sources\installation-tools\x.swm
		if (images.Count > 1 || alreadySplit) return (null, SetupReason.AmbiguousImage);
		return (images[0], SetupReason.None);
	}

	private static bool IsInstallImage(string p) =>
		string.Equals(p, @"sources\install.wim", StringComparison.OrdinalIgnoreCase)
		|| string.Equals(p, @"sources\install.esd", StringComparison.OrdinalIgnoreCase);

	/// <summary>Copy a file that fits; split a WIM that does not; refuse an ESD that does not (it cannot be split).</summary>
	internal static (SetupStrategy Action, SetupReason Error) ChooseInstallImageStrategy(SetupEntry image)
	{
		if (image.Bytes <= Fat32MaxFileBytes) return (SetupStrategy.Copy, SetupReason.None);
		bool wim = Normalize(image.Path).EndsWith(".wim", StringComparison.OrdinalIgnoreCase);
		return wim ? (SetupStrategy.Split, SetupReason.None) : (SetupStrategy.Reject, SetupReason.OversizedEsd);
	}

	/// <summary>How many parts wimlib is asked for: the image divided by the part size, rounded up.</summary>
	internal static int EstimateSplitPartCount(long wimBytes) =>
		wimBytes <= 0 ? 0 : (int)((wimBytes + SplitPartBytes - 1) / SplitPartBytes);

	/// <summary>
	/// What will be written to the stick: every file as it is, except that a split image is replaced by its parts
	/// (install.swm, install2.swm, ...). The parts' sizes are an ESTIMATE; real ones are only known after splitting.
	/// </summary>
	internal static IReadOnlyList<SetupEntry> BuildSetupCopyManifest(IReadOnlyList<SetupEntry> files, SetupEntry image, SetupStrategy action)
	{
		if (action != SetupStrategy.Split) return files.ToList();
		var output = files.Where(f => !string.Equals(Normalize(f.Path), Normalize(image.Path), StringComparison.OrdinalIgnoreCase)).ToList();
		int parts = EstimateSplitPartCount(image.Bytes);
		long left = image.Bytes;
		for (int i = 1; i <= parts; i++)
		{
			long size = Math.Min(SplitPartBytes, left);
			left -= size;
			output.Add(new SetupEntry(@"sources\install" + (i == 1 ? "" : i.ToString()) + ".swm", size));
		}
		return output;
	}

	// ---------- what wimlib says about the image ----------

	/// <summary>Reads the per-image blocks of `wimlib-imagex info`: Index, Name, Architecture, Major/Minor Version, Build.</summary>
	internal static IReadOnlyList<SetupEdition> ParseWimInfo(string text)
	{
		var editions = new List<SetupEdition>();
		if (string.IsNullOrWhiteSpace(text)) return editions;
		int index = 0; string? name = null, arch = null; int? major = null, minor = null, build = null; bool open = false;
		bool broken = false;   // a block with a field missing makes the whole listing untrustworthy
		void Close()
		{
			if (open && name != null && arch != null && major != null && minor != null && build != null)
				editions.Add(new SetupEdition(index, name, new Version(major.Value, minor.Value, build.Value), CpuOf(arch)));
			else if (open) broken = true;
			open = false; name = arch = null; major = minor = build = null;
		}
		foreach (string raw in text.Split('\n'))
		{
			string line = raw.Trim();
			int colon = line.IndexOf(':');
			if (colon <= 0) continue;
			string key = line.Substring(0, colon).Trim(), val = line.Substring(colon + 1).Trim();
			switch (key)
			{
				case "Index": Close(); open = int.TryParse(val, out index); break;
				case "Name" when open: name = val; break;
				case "Architecture" when open: arch = val; break;
				case "Major Version" when open: major = ToInt(val); break;
				case "Minor Version" when open: minor = ToInt(val); break;
				case "Build" when open: build = ToInt(val); break;
			}
		}
		Close();
		return broken ? new List<SetupEdition>() : editions;
	}

	private static int? ToInt(string s) => int.TryParse(s, out int v) && v >= 0 ? v : null;

	private static SetupCpu CpuOf(string arch) =>
		string.Equals(arch, "x86_64", StringComparison.OrdinalIgnoreCase) || string.Equals(arch, "amd64", StringComparison.OrdinalIgnoreCase) ? SetupCpu.X64
		: string.Equals(arch, "x86", StringComparison.OrdinalIgnoreCase) ? SetupCpu.X86 : SetupCpu.Other;

	/// <summary>The editions must exist, agree on architecture and version, and be a Windows this feature knows (7, 8.1, 10, 11).</summary>
	internal static SetupReason ValidateEditions(IReadOnlyList<SetupEdition> editions)
	{
		if (editions.Count == 0) return SetupReason.InvalidMetadata;
		SetupEdition first = editions[0];
		if (editions.Any(e => e.Architecture != first.Architecture || e.Version.Major != first.Version.Major || e.Version.Minor != first.Version.Minor))
			return SetupReason.InvalidMetadata;
		if (first.Architecture == SetupCpu.Other) return SetupReason.UnsupportedArchitecture;
		if (first.Architecture == SetupCpu.X86 && first.Version.Major == 6 && first.Version.Minor == 1) return SetupReason.UnsupportedArchitecture;   // Windows 7 is supported as 64-bit only: that is the build the stick was tested with
		return IsSupportedVersion(first.Version) ? SetupReason.None : SetupReason.UnsupportedVersion;
	}

	private static bool IsSupportedVersion(Version v) =>
		(v.Major == 6 && (v.Minor == 1 || v.Minor == 3)) || (v.Major == 10 && v.Minor == 0);

	// ---------- boot files ----------

	private static readonly string[] RequiredBootFiles =
		{ "setup.exe", "bootmgr", @"boot\BCD", @"boot\boot.sdi", @"boot\bootsect.exe", @"sources\boot.wim" };

	/// <summary>
	/// Whether the stick can start a PC, and how. The legacy files are required; UEFI is promised only for 64-bit Windows 8.1 and
	/// later that carries efi\boot\bootx64.efi. Windows 7 and every 32-bit image are BIOS-only here, by decision.
	/// </summary>
	internal static (SetupFirmware Mode, SetupReason Error) ValidateSetupBootFiles(IReadOnlyList<SetupEntry> files, SetupCpu cpu, Version version)
	{
		if (RequiredBootFiles.Any(p => !HasNonEmpty(files, p))) return (SetupFirmware.BiosOnly, SetupReason.MissingBootFiles);   // an empty boot file is as good as a missing one
		bool uefi = cpu == SetupCpu.X64 && !(version.Major == 6 && version.Minor == 1)
			&& HasNonEmpty(files, @"efi\boot\bootx64.efi") && HasNonEmpty(files, @"efi\microsoft\boot\bcd");   // the loader alone cannot start without the UEFI store
		return (uefi ? SetupFirmware.BiosAndUefi : SetupFirmware.BiosOnly, SetupReason.None);
	}

	/// <summary>Reads the source: image, editions, version, architecture and firmware. Error says why it cannot be used.</summary>
	internal static SetupSource InspectSetupSource(IReadOnlyList<SetupEntry> files, string info)
	{
		SetupSource Fail(SetupReason r) => new(null, Array.Empty<SetupEdition>(), SetupFirmware.BiosOnly, r, null, SetupCpu.Other);
		SetupReason manifest = ValidateManifest(files);
		if (manifest != SetupReason.None) return Fail(manifest);
		if (IsNt5Setup(files)) return Fail(SetupReason.XpNt5);
		if (files.Any(f => !WindowsSetupUsbLayout.IsFat32Safe(f.Path))) return Fail(SetupReason.InvalidFileName);
		(SetupEntry? image, SetupReason imageError) = FindSetupImage(files);
		if (image == null) return Fail(imageError);
		IReadOnlyList<SetupEdition> editions = ParseWimInfo(info);
		SetupReason meta = ValidateEditions(editions);
		if (meta != SetupReason.None) return Fail(meta);
		SetupEdition head = editions[0];
		(SetupFirmware mode, SetupReason bootError) = ValidateSetupBootFiles(files, head.Architecture, head.Version);
		return new SetupSource(image, editions, mode, bootError, head.Version, head.Architecture);
	}

	// ---------- how much room it takes ----------

	internal static long RoundUp(long bytes, long unit) =>
		unit <= 0 ? throw new ArgumentOutOfRangeException(nameof(unit)) : checked((bytes + unit - 1) / unit * unit);

	/// <summary>The FAT32 partition the plan would make: the stick minus 1 MiB of alignment, in whole MiB, never over 32 GiB.</summary>
	internal static long CalculateFat32PartitionBytes(long diskBytes)
	{
		if (diskBytes <= MiB) return 0;
		long whole = (diskBytes - MiB) / MiB * MiB;
		return Math.Min(PartitionCapBytes, whole);
	}

	/// <summary>Room taken by the directory entries: each directory is at least one cluster, and each name costs 32 bytes per 13 characters.</summary>
	internal static long EstimateDirectoryBytes(IReadOnlyList<SetupEntry> output)
	{
		var entryBytes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase) { [""] = 0 };
		var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (SetupEntry f in output)
		{
			string p = Normalize(f.Path);
			int cut = p.LastIndexOf('\\');
			string dir = cut < 0 ? "" : p.Substring(0, cut);
			entryBytes[dir] = entryBytes.GetValueOrDefault(dir) + NameBytes(p.Substring(cut + 1));
			RegisterDirectory(dir, directories, entryBytes);
		}
		long total = 0;
		foreach (long bytes in entryBytes.Values) total += RoundUp(Math.Max(bytes + 64, 1), ClusterBytes);   // + "." and ".."
		return total;
	}

	/// <summary>A directory costs one entry in its parent, and so does each of its own ancestors, once.</summary>
	private static void RegisterDirectory(string dir, HashSet<string> directories, Dictionary<string, long> entryBytes)
	{
		while (dir.Length > 0 && directories.Add(dir))
		{
			int cut = dir.LastIndexOf('\\');
			string parent = cut < 0 ? "" : dir.Substring(0, cut);
			entryBytes[parent] = entryBytes.GetValueOrDefault(parent) + NameBytes(dir.Substring(cut + 1));
			if (!entryBytes.ContainsKey(dir)) entryBytes[dir] = 0;
			dir = parent;
		}
	}

	/// <summary>One short entry plus one long-name entry per 13 characters.</summary>
	private static long NameBytes(string name) => 32L * (1 + (name.Length + 12) / 13);

	/// <summary>The two copies of the allocation table plus 1 MiB for the reserved area, for a partition of this size.</summary>
	internal static long EstimateFatBytes(long partitionBytes)
	{
		long clusters = (partitionBytes + ClusterBytes - 1) / ClusterBytes + 2;
		return 2 * RoundUp(clusters * 4, 512) + MiB;
	}

	/// <summary>Everything the stick must hold for this source, or zero parts and an unusable plan when the source is refused.</summary>
	internal static SetupSpace EstimateSetupSpace(IReadOnlyList<SetupEntry> output, int parts, long partitionBytes)
	{
		long payload = 0, allocated = 0;
		foreach (SetupEntry f in output) { payload += f.Bytes; allocated += RoundUp(f.Bytes, ClusterBytes); }
		long overhead = EstimateDirectoryBytes(output) + EstimateFatBytes(partitionBytes) + (parts > 0 ? SplitGrowthReserve : 0) + SafetyMargin;
		return new SetupSpace(payload, allocated, overhead, allocated + overhead, parts, parts > 0);
	}

	/// <summary>The smallest stick on offer (decimal GB) the source fits on, or null when none of them is enough.</summary>
	internal static int? RecommendStickGB(IReadOnlyList<SetupEntry> output, int parts)
	{
		foreach (int gb in StickSizesGB)
		{
			long p = CalculateFat32PartitionBytes(gb * 1_000_000_000L);
			if (EstimateSetupSpace(output, parts, p).Required <= p) return gb;
		}
		return null;
	}

	// ---------- the plan ----------

	/// <summary>
	/// The whole decision for one ISO and one stick. Order of precedence: refused, too large for the stick, needs splitting,
	/// BIOS-only, supported. Splitting is only an estimate until a real split has been measured.
	/// </summary>
	internal static SetupPlan BuildSetupPlan(IReadOnlyList<SetupEntry> files, string info, long diskBytes)
	{
		SetupSource source = InspectSetupSource(files, info);
		var none = new SetupSpace(0, 0, 0, 0, 0, false);
		SetupPlan Refuse(SetupReason r) => new(SetupVerdict.Refused, r, source, SetupStrategy.Reject, none, 0, null);
		if (source.Error != SetupReason.None || source.Image == null) return Refuse(source.Error);
		if (diskBytes <= 0) return Refuse(SetupReason.InvalidCapacity);
		(SetupStrategy action, SetupReason strategyError) = ChooseInstallImageStrategy(source.Image);
		if (strategyError != SetupReason.None) return Refuse(strategyError);
		if (action == SetupStrategy.Split && source.Version != null && source.Version.Major < 10) return Refuse(SetupReason.SplitNeedsNewerWindows);
		bool bigOther = files.Any(f => f != source.Image && f.Bytes > Fat32MaxFileBytes);
		if (bigOther) return Refuse(SetupReason.OversizedFile);

		IReadOnlyList<SetupEntry> output = BuildSetupCopyManifest(files, source.Image, action);
		int parts = action == SetupStrategy.Split ? EstimateSplitPartCount(source.Image.Bytes) : 0;
		long partition = CalculateFat32PartitionBytes(diskBytes);
		SetupSpace space = EstimateSetupSpace(output, parts, partition);
		int? recommended = RecommendStickGB(output, parts);
		SetupVerdict verdict = space.Required > partition ? SetupVerdict.TooLargeForStick
			: action == SetupStrategy.Split ? SetupVerdict.NeedsSplit
			: source.Firmware == SetupFirmware.BiosOnly ? SetupVerdict.SupportedBiosOnly : SetupVerdict.Supported;
		return new SetupPlan(verdict, SetupReason.None, source, action, space, partition, recommended);
	}

	// ---------- words ----------

	/// <summary>The translation key for the headline of a plan. The window supplies the text; nothing here is shown as it is.</summary>
	internal static string VerdictKey(SetupPlan plan) => plan.Verdict switch
	{
		SetupVerdict.Supported => "SetupSupported",
		SetupVerdict.SupportedBiosOnly => "SetupBiosOnly",
		SetupVerdict.NeedsSplit => "SetupNeedsSplit",
		SetupVerdict.TooLargeForStick => "SetupTooLarge",
		_ => plan.Reason switch
		{
			SetupReason.XpNt5 => "SetupRefusedXpNt5",
			SetupReason.MissingImage => "SetupRefusedMissingImage",
			SetupReason.AmbiguousImage => "SetupRefusedAmbiguousImage",
			SetupReason.InvalidMetadata => "SetupRefusedInvalidMetadata",
			SetupReason.UnsupportedVersion => "SetupRefusedUnsupportedVersion",
			SetupReason.UnsupportedArchitecture => "SetupRefusedUnsupportedArchitecture",
			SetupReason.MissingBootFiles => "SetupRefusedMissingBootFiles",
			SetupReason.OversizedEsd => "SetupRefusedOversizedEsd",
			SetupReason.OversizedFile => "SetupRefusedOversizedFile",
			SetupReason.InvalidManifest => "SetupRefusedInvalidManifest",
			SetupReason.InvalidCapacity => "SetupRefusedInvalidCapacity",
			SetupReason.InvalidFileName => "SetupRefusedInvalidFileName",
			SetupReason.SplitNeedsNewerWindows => "SetupRefusedSplitNeedsNewerWindows",
			_ => "SetupRefusedInvalidMetadata"   // None cannot be a refusal; the safe reading is that the image could not be trusted
		}
	};
}
