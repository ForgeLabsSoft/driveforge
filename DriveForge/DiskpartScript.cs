namespace DriveForge;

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
}
