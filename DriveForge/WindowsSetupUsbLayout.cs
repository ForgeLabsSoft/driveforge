using System;
using System.Collections.Generic;
using System.Linq;

namespace DriveForge;

// Windows Setup USB, phase 2 - the PURE rules of the write: what FAT32 can hold, in which order files go onto the
// stick, what a good split set looks like and what a good boot sector looks like in bytes. No disk, no process,
// no window: the flow in MainWindow.WindowsSetupUsb.Build.cs only carries these decisions out, so each one can be
// tested without hardware.
internal static class WindowsSetupUsbLayout
{
	/// <summary>Volume label of the stick. 8 uppercase ASCII letters: valid for FAT32 and for diskpart without quoting rules to remember.</summary>
	internal const string Label = "WINSETUP";

	private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
	{
		"CON", "PRN", "AUX", "NUL",
		"COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
		"LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
		"COM\u00B9", "COM\u00B2", "COM\u00B3", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3"   // Windows treats the superscript digits as device names too
	};

	// ---------- names ----------

	/// <summary>
	/// Whether every part of a relative path can be stored on FAT32 and opened by Win32: no reserved device names, none of
	/// <c>&lt; &gt; : " | ? *</c> or a control character, no trailing dot or space, and no part longer than 255 characters.
	/// </summary>
	internal static bool IsFat32Safe(string relativePath)
	{
		if (string.IsNullOrEmpty(relativePath)) return false;
		foreach (string part in relativePath.Replace('/', '\\').Split('\\'))
		{
			if (part.Length == 0 || part.Length > 255) return false;
			if (part.EndsWith('.') || part.EndsWith(' ')) return false;
			if (part.Any(c => c < ' ' || "<>:\"|?*".Contains(c))) return false;
			string stem = part.Split('.')[0].TrimEnd(' ');
			if (ReservedNames.Contains(stem)) return false;
		}
		return true;
	}

	// ---------- order of writing ----------

	private static string Key(SetupEntry e) => WindowsSetupUsbPlanner.Normalize(e.Path);

	/// <summary>Files that make a stick start a PC: the BIOS boot manager, everything under boot\ and everything under efi\.</summary>
	internal static bool IsBootEntry(string relativePath)
	{
		string p = WindowsSetupUsbPlanner.Normalize(relativePath);
		return p.Equals("bootmgr", StringComparison.OrdinalIgnoreCase)
			|| p.Equals("bootmgr.efi", StringComparison.OrdinalIgnoreCase)
			|| p.StartsWith(@"boot\", StringComparison.OrdinalIgnoreCase)
			|| p.StartsWith(@"efi\", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>The removable-media UEFI loaders (efi\boot\bootx64.efi and friends): firmware looks for these first, so they are the very last thing written.</summary>
	internal static bool IsUefiFallbackLoader(string relativePath)
	{
		string p = WindowsSetupUsbPlanner.Normalize(relativePath);
		return p.StartsWith(@"efi\boot\boot", StringComparison.OrdinalIgnoreCase) && p.EndsWith(".efi", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// Splits what goes onto the stick into the payload (written first, install image last of it) and the boot files
	/// (written only after the payload has been verified; the UEFI fallback loaders at the very end). A run that stops
	/// halfway therefore never leaves a stick that looks startable.
	/// </summary>
	internal static (IReadOnlyList<SetupEntry> Payload, IReadOnlyList<SetupEntry> Boot) SplitCopyOrder(IReadOnlyList<SetupEntry> output)
	{
		static bool IsImage(SetupEntry e) => Key(e).StartsWith(@"sources\install", StringComparison.OrdinalIgnoreCase)
			&& (Key(e).EndsWith(".wim", StringComparison.OrdinalIgnoreCase) || Key(e).EndsWith(".esd", StringComparison.OrdinalIgnoreCase)
				|| Key(e).EndsWith(".swm", StringComparison.OrdinalIgnoreCase));
		var payload = output.Where(e => !IsBootEntry(e.Path)).OrderBy(IsImage).ThenBy(Key, StringComparer.OrdinalIgnoreCase).ToList();
		var boot = output.Where(e => IsBootEntry(e.Path))
			.OrderBy(e => IsUefiFallbackLoader(e.Path)).ThenBy(e => Key(e).StartsWith("efi\\", StringComparison.OrdinalIgnoreCase))
			.ThenBy(e => Key(e).StartsWith("boot\\", StringComparison.OrdinalIgnoreCase)).ThenBy(Key, StringComparer.OrdinalIgnoreCase).ToList();
		return (payload, boot);
	}

	// ---------- the split set ----------

	/// <summary>Name of part <paramref name="number"/> (1-based) as wimlib writes it from "install.swm": install.swm, install2.swm, ... install10.swm.</summary>
	internal static string SwmName(int number) => number <= 1 ? "install.swm" : "install" + number + ".swm";

	/// <summary>
	/// Whether a split set can be installed from: parts named install.swm, install2.swm, ... without a gap, each non-empty
	/// and within FAT32's file limit. Returns the first problem as a log line, or null when the set is sound.
	/// </summary>
	internal static string? ValidateSwmSet(IReadOnlyList<SetupEntry> parts)
	{
		if (parts.Count == 0) return "no parts were written";
		var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (SetupEntry p in parts)
			if (!names.Add(System.IO.Path.GetFileName(p.Path))) return "a part is listed twice";
		for (int i = 1; i <= parts.Count; i++)
			if (!names.Contains(SwmName(i))) return "part " + SwmName(i) + " is missing (parts must be numbered without a gap)";
		foreach (SetupEntry p in parts)
		{
			if (p.Bytes <= 0) return System.IO.Path.GetFileName(p.Path) + " is empty";
			if (p.Bytes > WindowsSetupUsbPlanner.Fat32MaxFileBytes) return System.IO.Path.GetFileName(p.Path) + " is over the FAT32 file limit";
		}
		return null;
	}

	/// <summary>True for exactly the names the split produces, in sources\: install.swm, install2.swm, install3.swm ...</summary>
	/// <summary>Windows 11 still calls itself 10.0; only the build number tells them apart.</summary>
	internal static string WindowsName(Version v) => v.Major == 10 ? (v.Build >= 22000 ? "Windows 11" : "Windows 10") : "Windows " + v.Major + "." + v.Minor;

	internal static bool IsGeneratedSwmPart(string path)
	{
		string key = Key(new SetupEntry(path, 0));
		if (!key.StartsWith(@"sources\", StringComparison.OrdinalIgnoreCase)) return false;
		string name = key.Substring(@"sources\".Length);
		if (name.Contains('\\')) return false;
		if (name.Equals("install.swm", StringComparison.OrdinalIgnoreCase)) return true;
		if (!name.StartsWith("install", StringComparison.OrdinalIgnoreCase) || !name.EndsWith(".swm", StringComparison.OrdinalIgnoreCase)) return false;
		string digits = name.Substring(7, name.Length - 11);
		return digits.Length > 0 && digits.All(char.IsAsciiDigit) && digits[0] != '0' && digits != "1";
	}

	/// <summary>The manifest with the planner's ESTIMATED install*.swm entries replaced by the parts that were really produced.</summary>
	internal static IReadOnlyList<SetupEntry> WithRealSplitParts(IReadOnlyList<SetupEntry> output, IReadOnlyList<SetupEntry> realParts)
	{
		// Only the planner's own placeholders go: a file of the ISO that merely looks similar (installation.swm) stays.
		var kept = output.Where(e => !IsGeneratedSwmPart(e.Path)).ToList();
		kept.AddRange(realParts.Select(p => new SetupEntry(@"sources\" + System.IO.Path.GetFileName(p.Path), p.Bytes)));
		return kept;
	}

	// ---------- bootsect ----------

	/// <summary>
	/// Microsoft's own boot-code tools that carry NO embedded signature (Windows 7 signed its files through catalogs that are not on the ISO),
	/// recognised by the exact SHA-256 of the file. Anything else that is not Microsoft-signed is still refused. Add a hash only after checking
	/// that the file comes from an official image: name, version, company and the hash itself.
	/// </summary>
	private static readonly HashSet<string> KnownUnsignedBootsect = new(StringComparer.OrdinalIgnoreCase)
	{
		"44F6A4A6B40416FDB8D642AF0C36A44D70EF25A5B87F4E9A9BB4DBE0C1CEE653",   // Windows 7 SP1 x64 (6.1.7601.17514, win7sp1_rtm)
	};

	/// <summary>The Windows 7 bootsect checks the firmware it runs on and exits with this message on a PC that started in UEFI mode.</summary>
	internal static bool IsBootsectBiosOnlyRefusal(string? message) => message != null && message.Contains("PC/AT BIOS", StringComparison.OrdinalIgnoreCase);

	internal static bool IsKnownUnsignedBootsect(string sha256Hex) => !string.IsNullOrWhiteSpace(sha256Hex) && KnownUnsignedBootsect.Contains(sha256Hex.Trim());


	/// <summary>Arguments for bootsect: the BOOTMGR-compatible boot sector on this volume and boot code in its disk's MBR. Never /force.</summary>
	internal static string BootsectArguments(char letter)
	{
		if (!(letter >= 'A' && letter <= 'Z')) throw new ArgumentOutOfRangeException(nameof(letter));
		return "/nt60 " + letter + ": /mbr";
	}

	// ---------- structure of the written sectors ----------

	private static uint U32(byte[] b, int at) => BitConverter.ToUInt32(b, at);
	private static ushort U16(byte[] b, int at) => BitConverter.ToUInt16(b, at);

	/// <summary>
	/// Checks the first sector of the disk and the first sector of the partition: MBR signature, exactly one partition entry
	/// (FAT32, at the expected start and length, active or not as expected), real boot code, and a FAT32 boot sector whose
	/// geometry agrees with the partition and that carries the BOOTMGR loader text. Returns the first problem, or null.
	/// It proves the structure, not that the stick boots: only a real start of a PC proves that.
	/// </summary>
	internal static string? CheckBootStructures(byte[] mbr, byte[] vbr, long startSector, long sectorCount, bool expectActive)
	{
		if (mbr == null || mbr.Length < 512) return "the first sector of the disk could not be read";
		if (vbr == null || vbr.Length < 512) return "the first sector of the partition could not be read";
		if (mbr[510] != 0x55 || mbr[511] != 0xAA) return "the MBR has no 55AA signature";
		if (mbr.Take(440).All(b => b == 0)) return "the MBR holds no boot code";
		if (mbr[0] != 0x33 || mbr[1] != 0xC0) return "the MBR boot code is not the Windows boot code";   // every NT6 MBR starts xor ax,ax
		if (mbr.Take(440).Count(b => b != 0) < 200 || System.Text.Encoding.ASCII.GetString(mbr, 0, 440).IndexOf("Invalid partition table", StringComparison.Ordinal) < 0)
			return "the MBR boot code is damaged or incomplete";   // the real code is ~380 bytes and carries the standard Windows messages
		int active = 0;
		for (int i = 0; i < 4; i++)
		{
			int at = 446 + i * 16;
			bool used = mbr[at + 4] != 0 || U32(mbr, at + 8) != 0 || U32(mbr, at + 12) != 0;
			if (i > 0) { if (mbr.Skip(at).Take(16).Any(b => b != 0)) return "the MBR has more than one partition"; continue; }   // a lone active flag counts too
			if (!used) return "the first MBR partition entry is empty";
			if (mbr[at] != 0x00 && mbr[at] != 0x80) return "the MBR active flag is invalid";
			if (mbr[at] == 0x80) active++;
			if (mbr[at + 4] != 0x0B && mbr[at + 4] != 0x0C) return "the partition type is not FAT32";
			if (U32(mbr, at + 8) != startSector) return "the partition does not start where it was created";
			if (U32(mbr, at + 12) != sectorCount) return "the partition is not the size it was created with";
		}
		if ((active == 1) != expectActive) return expectActive ? "the partition is not marked active" : "the partition is already marked active";
		if (vbr[510] != 0x55 || vbr[511] != 0xAA) return "the boot sector has no 55AA signature";
		if (vbr[0] != 0xEB && vbr[0] != 0xE9) return "the boot sector does not start with a jump";
		if (U16(vbr, 0x0B) != 512) return "the sector size is not 512 bytes";
		int perCluster = vbr[0x0D];
		if (perCluster == 0 || (perCluster & (perCluster - 1)) != 0) return "the cluster size is not a power of two";
		if (U16(vbr, 0x0E) == 0) return "the boot sector reserves no sectors";
		if (vbr[0x10] != 2) return "the volume does not have two FAT copies";
		if (U16(vbr, 0x11) != 0 || U16(vbr, 0x13) != 0 || U16(vbr, 0x16) != 0) return "the boot sector is not FAT32";   // FAT32 keeps the 16-bit sector totals at zero
		if (U32(vbr, 0x20) != sectorCount) return "the boot sector size disagrees with the partition";
		if (U32(vbr, 0x1C) != startSector) return "the boot sector hidden-sector count does not match where the partition starts";
		if (U32(vbr, 0x24) == 0) return "the boot sector declares an empty FAT";
		if ((ulong)U16(vbr, 0x0E) + 2UL * U32(vbr, 0x24) >= (ulong)sectorCount) return "the boot sector's reserved area and FATs do not fit the partition";
		ulong dataSectors = (ulong)sectorCount - U16(vbr, 0x0E) - 2UL * U32(vbr, 0x24);
		ulong clusters = dataSectors / (ulong)perCluster;
		if (clusters < 65525UL || clusters > 0x0FFFFFEEUL) return "the boot sector's cluster count is not a FAT32 one";
		if ((ulong)U32(vbr, 0x24) * 128UL < clusters + 2) return "the FAT is too small for the data area";
		if (U32(vbr, 0x2C) < 2 || U32(vbr, 0x2C) > clusters + 1) return "the boot sector has no valid root cluster";
		if (vbr.Skip(0x5A).Take(0x1A4).Count(b => b != 0) < 150) return "the boot sector holds no boot code";
		if (System.Text.Encoding.ASCII.GetString(vbr, 0x52, 8) != "FAT32   ") return "the boot sector does not name FAT32";
		if (System.Text.Encoding.ASCII.GetString(vbr).IndexOf("BOOTMGR", StringComparison.Ordinal) < 0) return "the boot sector has no BOOTMGR loader";
		return null;
	}
}
