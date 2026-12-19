using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;

namespace DriveForge;

/// <summary>
/// The health report as one standalone HTML page: no script, no external file, so it can be mailed, archived or
/// printed. Every value that came from a device (name, serial, status text) is HTML-encoded, and the page carries a
/// Content-Security-Policy that forbids script anyway. The verdict is always written in words as well as colour.
/// </summary>
internal static class HealthReport
{
	internal static string Build(IReadOnlyList<DiskInfo> disks, IReadOnlyDictionary<int, SmartInfo> smart, DateTime generatedLocal, string version)
	{
		static string E(string? s) => WebUtility.HtmlEncode(s ?? "");

		var rows = new List<(DiskInfo Disk, SmartInfo? Info, SmartVerdict Verdict, string Overall)>();
		foreach (DiskInfo d in disks)
		{
			smart.TryGetValue(d.Number, out SmartInfo? info);
			SmartVerdict v = SmartQuery.Assess(d, info);
			rows.Add((d, info, v, Overall(d, v)));
		}
		string worst = rows.Count == 0 ? "none" : rows.Any(r => r.Overall == "problem") ? "problem" : rows.Any(r => r.Overall == "watch") ? "watch" : rows.Any(r => r.Overall == "unknown") ? "unknown" : "ok";
		string summary = worst switch
		{
			"problem" => "At least one drive needs attention.",
			"watch" => "No drive is failing, but at least one should be watched.",
			"unknown" => "No drive reports a problem, but not every drive exposes SMART data.",
			"none" => "No drives were found, so nothing could be checked. This is not a clean result.",
			_ => "No drive shows failure signs.",
		};

		var sb = new StringBuilder();
		sb.Append("<!DOCTYPE html>\n<html lang=\"en\"><head><meta charset=\"utf-8\">\n");
		sb.Append("<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'\">\n");
		sb.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n");
		sb.Append("<title>DriveForge health report</title>\n<style>\n").Append(Css).Append("</style></head><body>\n");
		sb.Append("<h1>Drive health report</h1>\n");
		sb.Append("<p class=\"meta\">Generated ").Append(E(generatedLocal.ToString("yyyy-MM-dd HH:mm"))).Append(" by DriveForge ").Append(E(version)).Append("</p>\n");
		sb.Append("<p class=\"banner ").Append(worst).Append("\"><strong>").Append(Label(worst)).Append(".</strong> ").Append(E(summary)).Append("</p>\n");

		foreach (var r in rows)
		{
			DiskInfo d = r.Disk;
			sb.Append("<section class=\"disk ").Append(r.Overall).Append("\">\n");
			sb.Append("<h2>Disk ").Append(d.Number).Append(" &ndash; ").Append(E(d.FriendlyName)).Append(" <span class=\"badge ").Append(r.Overall).Append("\">").Append(Label(r.Overall)).Append("</span></h2>\n<dl>\n");
			void Row(string k, string v) => sb.Append("<dt>").Append(E(k)).Append("</dt><dd>").Append(E(v)).Append("</dd>\n");
			Row("Size", Cli.FormatSize(d.Size));
			Row("Bus / media", d.BusType + " / " + d.MediaType);
			Row("Windows health status", d.HealthStatus + " (" + d.OperationalStatus + ")");
			Row("Partition style", d.PartitionStyle);
			Row("Drive letters", d.DriveLetters.Count == 0 ? "none" : string.Join(", ", d.DriveLetters));
			if (!string.IsNullOrWhiteSpace(d.Serial)) Row("Serial number", d.Serial);
			Row("SMART", Cli.DescribeSmart(r.Info));
			Row("Prediction", Cli.DescribePrediction(r.Verdict));
			sb.Append("</dl></section>\n");
		}
		sb.Append("<p class=\"foot\">SMART values come from Windows' storage reliability counters. Drives behind some USB adapters do not expose them; that is reported as <em>unknown</em>, never as healthy.</p>\n");
		sb.Append("</body></html>\n");
		return sb.ToString();
	}

	/// <summary>problem / watch / unknown / ok for one disk: the worse of Windows' own label and the SMART prediction.</summary>
	private static string Overall(DiskInfo d, SmartVerdict v)
	{
		if (Cli.Classify(d.HealthStatus) == Cli.HealthVerdict.Problem || v.Level == 2) return "problem";
		if (v.Level == 1) return "watch";
		if (v.Level < 0) return "unknown";
		return "ok";
	}

	private static string Label(string overall) => overall switch
	{
		"problem" => "Needs attention",
		"watch" => "Watch",
		"unknown" => "Unknown",
		_ => "OK",
	};

	private const string Css = @":root{color-scheme:light dark;--ok:#1b7f3b;--watch:#9a6700;--problem:#b42318;--unknown:#555}
body{font:15px/1.5 system-ui,Segoe UI,sans-serif;max-width:52rem;margin:2rem auto;padding:0 1rem}
h1{margin-bottom:.2rem}.meta,.foot{color:#666;font-size:.9rem}
.banner{padding:.7rem 1rem;border-left:6px solid;border-radius:4px;background:rgba(128,128,128,.12)}
.disk{border:1px solid rgba(128,128,128,.4);border-left:6px solid;border-radius:6px;padding:.2rem 1rem;margin:1rem 0;break-inside:avoid}
.ok{border-color:var(--ok)}.watch{border-color:var(--watch)}.problem{border-color:var(--problem)}.unknown{border-color:var(--unknown)}
h2{font-size:1.1rem}.badge{font-size:.75rem;border:1px solid currentColor;border-radius:1rem;padding:.05rem .6rem;vertical-align:middle;font-weight:600}
.badge.ok{color:var(--ok)}.badge.watch{color:var(--watch)}.badge.problem{color:var(--problem)}.badge.unknown{color:var(--unknown)}
dl{display:grid;grid-template-columns:11rem 1fr;gap:.15rem 1rem}dt{color:#666}dd{margin:0}
@media print{body{margin:0}}
";
}
