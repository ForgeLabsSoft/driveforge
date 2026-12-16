using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace DriveForge;

/// <summary>
/// One disk's reliability counters. A counter Windows did not report is null. <see cref="Status"/> says why there
/// may be none: "ok", "denied" (not elevated) or "none" (no matching physical disk, or a controller, such as many USB
/// bridges, that does not expose SMART to Windows).
/// </summary>
internal sealed record SmartInfo(
	int Number, string Status, long? Temperature, long? TemperatureMax, long? Wear, long? PowerOnHours,
	long? ReadErrorsTotal, long? ReadErrorsUncorrected, long? WriteErrorsTotal, long? WriteErrorsUncorrected);

/// <summary>
/// Reads Get-StorageReliabilityCounter for every disk as JSON. The window reads the same cmdlet as Format-List text
/// and picks values out of it; numbers as JSON need no text matching, so the command line has nothing that a
/// translated Windows could change.
/// </summary>
internal static class SmartQuery
{
	internal const string Script = @"$phys = @(Get-PhysicalDisk -ErrorAction SilentlyContinue)
$out = @(Get-Disk | Sort-Object Number | ForEach-Object {
  $d = $_
  $p = $phys | Where-Object { $_.DeviceId -eq [string]$d.Number } | Select-Object -First 1
  if (-not $p) { $same = @($phys | Where-Object { $_.FriendlyName -eq $d.FriendlyName }); if ($same.Count -eq 1) { $p = $same[0] } }
  $c = $null
  $status = 'none'
  if ($p) {
    try { $c = $p | Get-StorageReliabilityCounter -ErrorAction Stop; if ($c) { $status = 'ok' } }
    catch { $c = $null; if ($_.CategoryInfo.Category -eq 'PermissionDenied') { $status = 'denied' } }
  }
  [pscustomobject]@{
    Number = $d.Number
    Status = $status
    Temperature = $c.Temperature
    TemperatureMax = $c.TemperatureMax
    Wear = $c.Wear
    PowerOnHours = $c.PowerOnHours
    ReadErrorsTotal = $c.ReadErrorsTotal
    ReadErrorsUncorrected = $c.ReadErrorsUncorrected
    WriteErrorsTotal = $c.WriteErrorsTotal
    WriteErrorsUncorrected = $c.WriteErrorsUncorrected
  }
})
ConvertTo-Json -InputObject $out -Depth 3";

	internal static List<SmartInfo> Parse(string json)
	{
		var list = new List<SmartInfo>();
		using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
		JsonElement root = doc.RootElement;
		IEnumerable<JsonElement> items = root.ValueKind != JsonValueKind.Array ? new[] { root } : root.EnumerateArray();
		foreach (JsonElement item in items)
		{
			string status = item.TryGetProperty("Status", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() ?? "none" : "none";
			list.Add(new SmartInfo(
				item.GetProperty("Number").GetInt32(), status,
				Temp(item, "Temperature"), Temp(item, "TemperatureMax"), Num(item, "Wear"), Num(item, "PowerOnHours"),
				Num(item, "ReadErrorsTotal"), Num(item, "ReadErrorsUncorrected"),
				Num(item, "WriteErrorsTotal"), Num(item, "WriteErrorsUncorrected")));
		}
		return list;
	}

	// A USB bridge that has no sensor still answers 0. No drive is at 0 C, so it means "not measured", not a reading.
	private static long? Temp(JsonElement e, string name) => Num(e, name) is long n && n > 0 ? n : null;

	private static long? Num(JsonElement e, string name) =>
		e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n) ? n : null;

	/// <summary>The verdict for one disk. Counters that were not read are passed as -1, the sentinel the rules expect.</summary>
	internal static SmartVerdict Assess(DiskInfo disk, SmartInfo? smart) => SmartAssessment.Evaluate(
		disk.HealthStatus, disk.HealthStatus,
		smart?.ReadErrorsUncorrected ?? -1, smart?.WriteErrorsUncorrected ?? -1,
		smart?.ReadErrorsTotal ?? -1, smart?.WriteErrorsTotal ?? -1,
		smart?.Wear ?? -1, smart?.Temperature ?? -1);
}
