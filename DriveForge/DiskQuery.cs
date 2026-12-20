using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace DriveForge;

/// <summary>One physical disk as Windows reports it. Plain data: shared by the window and the command line.</summary>
internal sealed record DiskInfo(
	int Number, string FriendlyName, string BusType, string MediaType, string HealthStatus, string OperationalStatus,
	long Size, string PartitionStyle, bool IsSystem, IReadOnlyList<char> DriveLetters, string Serial, string DevicePath);

/// <summary>
/// How DriveForge lists the machine's disks: the PowerShell script, and the parse of what it prints. It lived inside
/// the main window, which made it unreachable without a window; the command line needs the same list, and one copy
/// means the two can never disagree about what a disk is.
/// </summary>
internal static class DiskQuery
{
	// MediaType MUST come from Get-PhysicalDisk, not Get-Disk: MSFT_Disk reports "Unknown"/"Unspecified" for
	// virtually every real drive (verified on this machine: an Intel NVMe SSD and USB SSDs ALL reported
	// MediaType=Unknown via Get-Disk, while Get-PhysicalDisk correctly said SSD). Reading the Get-Disk value
	// meant DetectWipeMedia could never return Hdd, so secure-delete's overwrite pass was unreachable on every
	// spinning disk, and the free-space wipe showed the "flash is unreliable" banner even on a real HDD.
	internal const string EnumerationScript = "$phys = @(Get-PhysicalDisk -ErrorAction SilentlyContinue)\n$disks = Get-Disk | Sort-Object Number | ForEach-Object {\n  $d = $_\n  $parts = @(Get-Partition -DiskNumber $d.Number -ErrorAction SilentlyContinue)\n  $p = $phys | Where-Object { $_.DeviceId -eq [string]$d.Number } | Select-Object -First 1\n  if (-not $p) { $p = $phys | Where-Object { $_.FriendlyName -eq $d.FriendlyName } | Select-Object -First 1 }\n  $mt = 'Unknown'\n  if ($p -and $null -ne $p.MediaType) { $mt = $p.MediaType.ToString() }\n  if ($mt -eq 'Unspecified' -or $mt -eq '0') { $mt = 'Unknown' }\n  if ($mt -eq 'Unknown' -and $null -ne $d.MediaType) { $mt = $d.MediaType.ToString() }\n  [pscustomobject]@{\n    Number = $d.Number\n    FriendlyName = if ($null -ne $d.FriendlyName) { $d.FriendlyName.ToString() } else { ('Disk ' + $d.Number) }\n    SerialNumber = $d.SerialNumber\n    DevicePath = if ($null -ne $d.Path) { $d.Path.ToString() } else { '' }\n    BusType = if ($null -ne $d.BusType) { $d.BusType.ToString() } else { 'Unknown' }\n    MediaType = $mt\n    HealthStatus = if ($null -ne $d.HealthStatus) { $d.HealthStatus.ToString() } else { 'Unknown' }\n    OperationalStatus = ($d.OperationalStatus | ForEach-Object { if ($null -ne $_) { $_.ToString() } }) -join ', '\n    Size = [int64]$d.Size\n    IsBoot = [bool]$d.IsBoot\n    IsSystem = [bool]$d.IsSystem\n    PartitionStyle = if ($null -ne $d.PartitionStyle) { $d.PartitionStyle.ToString() } else { 'Unknown' }\n    DriveLetters = @($parts | Where-Object DriveLetter | ForEach-Object { $_.DriveLetter.ToString() })\n  }\n}\n$disks | ConvertTo-Json -Depth 4";

	/// <summary>
	/// PowerShell can print a warning/verbose line (which may contain a stray '{' or '[') BEFORE the JSON.
	/// ConvertTo-Json is always the last statement, so take from the first line that actually STARTS with a
	/// bracket - this skips such prefixes instead of latching onto a bracket buried in a warning message.
	/// </summary>
	internal static string ExtractJsonPayload(string output)
	{
		string[] lines = output.Replace("\r\n", "\n").Split('\n');
		for (int i = 0; i < lines.Length; i++)
		{
			string t = lines[i].TrimStart();
			if (t.StartsWith("{") || t.StartsWith("["))
				return string.Join("\n", lines.Skip(i)).Trim();
		}
		return "[]";
	}

	/// <summary>True when the output carries no JSON at all, as opposed to a JSON list that is genuinely empty.</summary>
	internal static bool LooksLikeNoAnswer(string raw, string extractedPayload) =>
		extractedPayload == "[]" && !raw.TrimStart().StartsWith("[") && !raw.TrimStart().StartsWith("{");

	/// <summary>Parses the script's JSON (an array, or one object when there is a single disk). Not sorted.</summary>
	internal static List<DiskInfo> Parse(string json)
	{
		var list = new List<DiskInfo>();
		using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
		JsonElement root = doc.RootElement;
		IEnumerable<JsonElement> items = root.ValueKind != JsonValueKind.Array ? new[] { root } : root.EnumerateArray();
		foreach (JsonElement item in items)
		{
			int number = item.GetProperty("Number").GetInt32();
			var letters = new List<char>();
			if (item.TryGetProperty("DriveLetters", out var dl))
			{
				if (dl.ValueKind == JsonValueKind.Array)
					foreach (JsonElement e in dl.EnumerateArray()) AddLetter(letters, e.GetString());
				else if (dl.ValueKind == JsonValueKind.String)
					AddLetter(letters, dl.GetString());
			}
			list.Add(new DiskInfo(
				number,
				GetString(item, "FriendlyName", "Disk " + number),
				GetString(item, "BusType", "Unknown"),
				GetString(item, "MediaType", "Unknown"),
				GetString(item, "HealthStatus", "Unknown"),
				GetString(item, "OperationalStatus", "Unknown"),
				item.GetProperty("Size").GetInt64(),
				GetString(item, "PartitionStyle", "Unknown"),
				IsSystemDisk(item),
				letters,
				GetString(item, "SerialNumber", "").Trim(),
				GetString(item, "DevicePath", "").Trim()));
		}
		return list;
	}

	private static void AddLetter(List<char> letters, string? text)
	{
		if (string.IsNullOrWhiteSpace(text)) return;
		char c = char.ToUpperInvariant(text.Trim()[0]);
		if (c >= 'A' && c <= 'Z') letters.Add(c);
	}

	private static string GetString(JsonElement element, string name, string fallback) =>
		!element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null ? fallback : value.ToString();

	/// <summary>A disk is the system disk unless Windows said, in plain `false` on both flags, that it is not. A missing or null flag (a query that half-failed) is not a "no": the protections that keep the system disk safe depend on this answer.</summary>
	internal static bool IsSystemDisk(JsonElement item)
	{
		bool Known(string name, out bool value)
		{
			value = false;
			if (!item.TryGetProperty(name, out var v)) return false;
			if (v.ValueKind == JsonValueKind.True) { value = true; return true; }
			return v.ValueKind == JsonValueKind.False;
		}
		bool boot = Known("IsBoot", out bool isBoot), system = Known("IsSystem", out bool isSystem);
		return isBoot || isSystem || !boot || !system;
	}

}
