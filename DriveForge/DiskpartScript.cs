using System;
using System.Collections.Generic;
using System.Linq;
namespace DriveForge;

// One extra NTFS partition to create after Windows. SizeMb <= 0 means "use the remaining space"
// (valid only for the last extra). Letter is the temporary drive letter; Label is the volume label.
internal sealed record ExtraPartitionSpec(int SizeMb, char Letter, string Label);

/// <summary>
/// The diskpart scripts DriveForge sends, one named builder each. They were string literals repeated across the
/// window code (the "online and clear read-only" script alone appeared seven times), so a fix to one copy could
/// miss the others. Pure functions with no UI or process access, so they are unit-tested for their exact text.
///
/// Every script ends with "exit" and uses CRLF line endings, as diskpart's script mode expects.
/// Only commands whose words diskpart itself defines are built here; nothing in this file parses diskpart's
/// output, which is translated on non-English Windows (see issue #3).
/// </summary>
internal static class DiskpartScript
{
	/// <summary>Brings a disk online and clears its read-only attribute.</summary>
	internal static string OnlineDisk(int disk) =>
		$"select disk {disk}\r\nonline disk\r\nattributes disk clear readonly\r\nexit\r\n";

	internal static string OfflineDisk(int disk) =>
		$"select disk {disk}\r\noffline disk\r\nexit\r\n";

	internal static string CleanDisk(int disk) =>
		$"select disk {disk}\r\nclean\r\nexit\r\n";

	internal static string Rescan() => "rescan\r\nexit\r\n";

	/// <summary>Marks the first partition on the disk active.</summary>
	internal static string SetFirstPartitionActive(int disk) =>
		$"select disk {disk}\r\nselect partition 1\r\nactive\r\nexit\r\n";

	internal static string DeleteVolumeOverride(char letter) =>
		$"select volume {letter}\r\ndelete volume override\r\nexit\r\n";

	/// <summary>Creates a primary partition (<paramref name="sizeClause"/> is empty or " size=N"), formats and assigns it.</summary>
	internal static string CreateAndFormatPrimary(int disk, string sizeClause, string fs, string label) =>
		$"select disk {disk}\r\ncreate partition primary{sizeClause}\r\nformat fs={fs} quick label={label}\r\nassign\r\nexit\r\n";

	internal static string FormatPartition(int disk, int partition, string fs, string label) =>
		$"select disk {disk}\r\nselect partition {partition}\r\nformat fs={fs} quick label={label}\r\nassign\r\nexit\r\n";

	/// <summary>Shrinks the volume holding <paramref name="letter"/> by <paramref name="megabytes"/>. Disk-agnostic: it selects by letter.</summary>
	internal static string ShrinkVolume(char letter, long megabytes) =>
		$"select volume {letter}\r\nshrink desired={megabytes}\r\nexit\r\n";

	/// <summary>Extends the volume holding <paramref name="letter"/>. <paramref name="extendClause"/> is "extend" (all adjacent free space) or "extend size=N".</summary>
	internal static string ExtendVolume(char letter, string extendClause) =>
		$"select volume {letter}\r\n{extendClause}\r\nexit\r\n";
	/// <summary>
	/// The layout of a Windows Setup USB: MBR, ONE FAT32 primary partition of an explicit size, left INACTIVE (it is activated only
	/// after the files are written and checked). No `clean` here and no `active`, on purpose: the caller empties the disk first through
	/// CleanDiskAsync, and activates last so a half-written stick is never one the firmware will try to start.
	/// </summary>
	internal static string BuildSetupUsbDiskpartScript(int diskNumber, char letter, long partitionMiB) =>
		string.Join("\r\n", new[]
		{
			$"select disk {diskNumber}",
			"convert mbr noerr",
			$"create partition primary size={partitionMiB} align=1024",
			$"format quick fs=fat32 label=\"{WindowsSetupUsbLayout.Label}\"",
			$"assign letter={letter}",
			"exit"
		}) + "\r\n";

	internal static string BuildWindowsToGoDiskpartScript(int diskNumber, char bootLetter, char windowsLetter, int windowsSizeMb = 0, char dataLetter = '\0')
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

	internal static string BuildDetachVhdxDiskpartScript(string vhdPath)
	{
		return string.Join(Environment.NewLine, new string[3]
		{
			$"select vdisk file=\"{vhdPath}\"",
			"detach vdisk",
			"exit"
		});
	}

	internal static string BuildRealNtfsUsbLayoutDiskpartScript(int diskNumber, char bootLetter, char windowsLetter, int windowsSizeMb = 0, IReadOnlyList<ExtraPartitionSpec>? extraPartitions = null)
	{
		// Universal boot layout (standard Windows-To-Go shape): MBR disk with an ACTIVE FAT32 boot partition
		// plus the NTFS Windows partition. With bcdboot /f ALL this carries BOTH the BIOS boot files
		// (bootmgr in \) and the UEFI boot files (\EFI\Boot\bootx64.efi) on one FAT32 partition, so the
		// clone boots on legacy-BIOS PCs AND on UEFI PCs. With windowsSizeMb > 0 the Windows partition is
		// capped and extra NTFS partitions follow (an empty data partition, or partitions cloned from the
		// source PC's other data partitions).
		var lines = new List<string>
		{
			// `san policy=OnlineAll` was the first line of this script. It does not do what it looks like: the
			// SAN policy governs disks DISCOVERED LATER, not the one selected below, so it never brought this
			// target online - and it is PERSISTENT and machine-wide (SanPolicy under partmgr), so it outlived
			// the run, the app and the reboot.
			//
			// Worse, it is the very setting this app writes as 4 - "keep host disks offline" - into every
			// portable Windows it builds, re-asserts in unattend.xml at every specialize pass, and reports as a
			// feature. A host that is itself a portable Windows therefore had its own protection rewritten to 1
			// by building a stick, and would auto-mount the next PC's internal disks read-write. Three flows
			// reach this script.
			//
			// The two lines after `select` are the per-disk, non-persistent way to the same end, and they are
			// what the other six places in this file already use - including BuildAttachBlankVhdxDiskpartScript,
			// whose comment spells out why the policy must not be used. readonly is cleared twice because the
			// attribute can come back when a disk onlines.
			$"select disk {diskNumber}",
			"attributes disk clear readonly noerr",
			"online disk noerr",
			"attributes disk clear readonly noerr",
			"detail disk",
			// `clean` is NOT in this script, on purpose: inside a script a refused clean aborts every line after
			// it, so the stick is left emptied with nothing created on it. The caller empties the disk first,
			// through CleanDiskAsync, which checks the result and escalates instead of giving up.
			"rem MBR layout (no 'convert gpt') so legacy BIOS can boot it too",
			"rem align=1024 forces a 1 MiB partition offset = 4K-aligned, for full SSD write performance",
			"create partition primary size=350 align=1024",
			"format quick fs=fat32 label=\"WINUSB-BOOT\"",
			$"assign letter={bootLetter}",
			"active",
			windowsSizeMb > 0 ? $"create partition primary size={windowsSizeMb} align=1024" : "create partition primary align=1024",
			// 64K NTFS clusters: far fewer metadata updates for the many-small-file Windows apply => faster write on
			// USB (a Windows-To-Go staple). Windows boots fine from 64K; the only tradeoff is a little slack space and
			// that classic NTFS-compressed files restore uncompressed (Windows uses cluster-independent WOF anyway).
			"format quick fs=ntfs unit=64K label=\"Windows\"",
			$"assign letter={windowsLetter}"
		};
		if (windowsSizeMb > 0 && extraPartitions != null)
		{
			foreach (ExtraPartitionSpec ex in extraPartitions)
			{
				lines.Add(ex.SizeMb > 0 ? $"create partition primary size={ex.SizeMb} align=1024" : "create partition primary align=1024");
				string safeLabel = (string.IsNullOrWhiteSpace(ex.Label) ? "Data" : ex.Label).Replace("\"", "");
				if (safeLabel.Any(c => c > 127)) safeLabel = "Data";   // the script is ASCII; the real name is set afterwards
				lines.Add($"format quick fs=ntfs label=\"{safeLabel}\"");
				lines.Add($"assign letter={ex.Letter}");
			}
		}
		lines.Add("list volume");
		lines.Add("exit");
		return string.Join(Environment.NewLine, lines);
	}

	// GPT layout for a self-contained bootable VHDX: ESP (FAT32, holds \EFI\Microsoft\Boot\bootmgfw.efi + BCD) +
	// MSR + a 64K-cluster NTFS Windows partition. The vdisk is created expandable so the file only grows with data.
	// Step 1 of the export: make the vdisk and bring it online. It stops before any partition is created, because
	// a freshly attached vdisk is RAW and the layout below needs GPT — see BuildLayOutBootableVhdxDiskpartScript.
	// `detail vdisk` is only there so a failure report shows what diskpart attached. Its text is localised, so
	// nothing is parsed from it: the caller asks the Virtual Disk API for the disk number.
	internal static string BuildAttachBlankVhdxDiskpartScript(string vhdPath, long maximumMb)
	{
		return string.Join(Environment.NewLine, new string[]
		{
			// NOTE: no "san policy=OnlineAll" here — that writes the PERSISTENT machine-wide VDS SAN policy and would
			// outlive the export (auto-onlining deliberately-offline SAN/iSCSI LUNs on Server/offline-policy hosts). The
			// explicit "online disk noerr" below already brings THIS freshly-attached vdisk online regardless of policy.
			$"create vdisk file=\"{vhdPath}\" maximum={maximumMb} type=expandable",
			$"select vdisk file=\"{vhdPath}\"",
			"attach vdisk",
			"attributes disk clear readonly noerr",
			"online disk noerr",
			"attributes disk clear readonly noerr",
			"detail vdisk",
			"exit"
		});
	}

	// Step 2: the GPT layout — ESP + MSR + Windows. Only called once the disk is known to BE GPT, because
	// `create partition efi` on anything else fails with 0x80070057 ("MSR and EFI partitions are only supported on
	// GPT disks"), which is the same failure a user hit on the SSD erase.
	internal static string BuildLayOutBootableVhdxDiskpartScript(int diskNumber, char espLetter, char windowsLetter)
	{
		return string.Join(Environment.NewLine, new string[]
		{
			$"select disk {diskNumber}",
			"create partition efi size=100",
			"format quick fs=fat32 label=\"System\"",
			$"assign letter={espLetter}",
			"create partition msr size=128",
			"create partition primary",
			// Default 4K NTFS clusters to MATCH the source volume (Windows is 4K). 64K would round every one of the
			// ~hundreds-of-thousands of small Windows files up to a 64K cluster, writing far MORE than the source uses.
			"format quick fs=ntfs label=\"Windows\"",
			$"assign letter={windowsLetter}",
			"exit"
		});
	}

}
