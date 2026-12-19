using System;
using System.Globalization;
using System.Threading.Tasks;

namespace DriveForge;

public partial class MainWindow
{
	/// <summary>
	/// Which partition the person meant, in terms that survive a drive letter being swapped: the disk it is on, where
	/// it starts and how long it is. A letter names "whatever holds E: right now"; two letters exchanged between the
	/// confirmation and the delete would pass every check that asks only which DISK a letter is on, and take the
	/// neighbour instead.
	/// </summary>
	private readonly record struct PartitionIdentity(int Disk, long Offset, long Size);

	internal static bool TryParsePartitionIdentity(string? text, out int disk, out long offset, out long size)
	{
		disk = -1; offset = -1; size = -1;
		string[] part = (text ?? "").Trim().Split('|');
		return part.Length == 3
			&& int.TryParse(part[0], NumberStyles.None, CultureInfo.InvariantCulture, out disk)
			&& long.TryParse(part[1], NumberStyles.None, CultureInfo.InvariantCulture, out offset)
			&& long.TryParse(part[2], NumberStyles.None, CultureInfo.InvariantCulture, out size)
			&& size > 0;
	}

	/// <summary>PowerShell that yields exactly the partition with this identity, or nothing. The operation is piped from
	/// it, so a partition that is no longer there is not touched at all - nothing falls back to a drive letter.</summary>
	private static string PartitionSelector(PartitionIdentity id) =>
		"Get-Partition -DiskNumber " + id.Disk.ToString(CultureInfo.InvariantCulture)
		+ " | Where-Object { $_.Offset -eq " + id.Offset.ToString(CultureInfo.InvariantCulture)
		+ " -and $_.Size -eq " + id.Size.ToString(CultureInfo.InvariantCulture) + " }";

	/// <summary>How many partitions sit exactly at this disk and start: 1 = still there, 0 = gone, -1 = could not be read.
	/// Deletion is judged by THIS, the one thing that was meant to disappear, not by the count of partitions on the disk.</summary>
	private async Task<int> PartitionsAtAsync(PartitionIdentity id)
	{
		try
		{
			string raw = await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(
				"$ErrorActionPreference = 'Stop'; try { 'DF-COUNT:' + @(Get-Partition -DiskNumber " + id.Disk.ToString(CultureInfo.InvariantCulture)
				+ " | Where-Object { $_.Offset -eq " + id.Offset.ToString(CultureInfo.InvariantCulture) + " }).Count } catch { 'DF-COUNT:?' }"));
			int at = raw.IndexOf("DF-COUNT:", StringComparison.Ordinal);
			return at >= 0 && int.TryParse(raw.AsSpan(at + 9).ToString().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : -1;
		}
		catch { return -1; }
	}

	/// <summary>Where the partition holding this drive letter is right now, or null when that cannot be read.</summary>
	private async Task<PartitionIdentity?> PartitionIdentityAsync(char letter)
	{
		if (letter < 'A' || letter > 'Z') return null;
		try
		{
			string raw = await RunProcessCaptureAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(
				$"$p = Get-Partition -DriveLetter {letter} -ErrorAction SilentlyContinue | Select-Object -First 1; if ($p) {{ '{{0}}|{{1}}|{{2}}' -f $p.DiskNumber, $p.Offset, $p.Size }}"));
			return TryParsePartitionIdentity(raw, out int disk, out long offset, out long size) ? new PartitionIdentity(disk, offset, size) : null;
		}
		catch { return null; }
	}
}
