using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using System.Threading.Tasks;

namespace DriveForge;

/// <summary>
/// DriveForge's command line. Read-only on purpose: it lists disks and reports their health, so it can be run from a
/// script or Task Scheduler with nothing to confirm and nothing to erase. The destructive jobs stay in the window
/// (and in the existing --auto-clone Task Scheduler entry), where they ask first.
///
///   DriveForge list-disks [--json | --csv] [--out FILE]
///   DriveForge health [--disk N] [--smart] [--json | --html] [--out FILE]
///   DriveForge version | help
///
/// Exit codes: 0 ok; 1 usage error; 2 a disk reports a health problem; 3 the disks could not be read; 4 no such disk; 5 a report file could not be written.
///
/// <see cref="Run"/> takes the text writers and a disk source as arguments, so the whole command line is testable
/// without a console, PowerShell or a real disk.
/// </summary>
internal static class Cli
{
	internal const int ExitOk = 0, ExitUsage = 1, ExitProblem = 2, ExitNoDisks = 3, ExitNoSuchDisk = 4, ExitIo = 5;

	private static readonly string[] Verbs = { "list-disks", "health", "version", "--version", "help", "--help", "-h", "/?" };

	/// <summary>True when the first argument is a command-line verb rather than a flag meant for the window.</summary>
	internal static bool IsCliRequest(string[] args) =>
		args.Length > 0 && Verbs.Contains(args[0], StringComparer.OrdinalIgnoreCase);

	internal static int Run(string[] args, TextWriter output, TextWriter error, Func<string> readDiskJson, Func<string>? readSmartJson = null, Func<DateTime>? now = null)
	{
		string verb = args.Length > 0 ? args[0].ToLowerInvariant() : "help";
		string[] rest = args.Skip(1).ToArray();
		switch (verb)
		{
			case "help": case "--help": case "-h": case "/?":
				output.Write(Usage());
				return ExitOk;
			case "version": case "--version":
				output.WriteLine("DriveForge " + Version());
				return ExitOk;
			case "list-disks":
				return ListDisks(rest, output, error, readDiskJson);
			case "health":
				return Health(rest, output, error, readDiskJson, readSmartJson, now ?? (() => DateTime.Now));
			default:
				error.WriteLine("Unknown command: " + args[0]);
				error.Write(Usage());
				return ExitUsage;
		}
	}

	private static int ListDisks(string[] rest, TextWriter output, TextWriter error, Func<string> readDiskJson)
	{
		if (!ParseFlags(rest, error, allowHealthOptions: false, out Options o)) return ExitUsage;
		bool json = o.Json, csv = o.Csv;
		if (!TryRead(readDiskJson, error, out List<DiskInfo> disks)) return ExitNoDisks;
		if (json) return Emit(o.OutFile, ToJson(disks) + "\r\n", output, error);
		if (csv) return Emit(o.OutFile, ToCsv(disks), output, error);
		WriteTable(output, disks);
		return ExitOk;
	}

	private static int Health(string[] rest, TextWriter output, TextWriter error, Func<string> readDiskJson, Func<string>? readSmartJson, Func<DateTime> now)
	{
		if (!ParseFlags(rest, error, allowHealthOptions: true, out Options o)) return ExitUsage;
		bool json = o.Json, smart = o.Smart || o.Html;   // a report without SMART would say nothing a list does not
		int? only = o.Disk;
		if (!TryRead(readDiskJson, error, out List<DiskInfo> disks)) return ExitNoDisks;
		if (only is int n)
		{
			disks = disks.Where(d => d.Number == n).ToList();
			if (disks.Count == 0) { error.WriteLine("No disk numbered " + n + "."); return ExitNoSuchDisk; }
		}

		// --smart adds the drive's reliability counters and a failure prediction from the same rules the window uses.
		// A disk that exposes no counters is reported as such, never as healthy: no data is not good news.
		var smartByDisk = new Dictionary<int, SmartInfo>();
		if (smart)
		{
			if (!TryReadSmart(readSmartJson, error, out List<SmartInfo> infos)) return ExitNoDisks;
			foreach (SmartInfo s in infos) smartByDisk[s.Number] = s;
		}
		SmartVerdict? Predict(DiskInfo d) => smart ? SmartQuery.Assess(d, smartByDisk.GetValueOrDefault(d.Number)) : null;

		bool problem = disks.Any(d => Classify(d.HealthStatus) == HealthVerdict.Problem || Predict(d)?.Level == 2);
		if (o.Html)
		{
			int written = Emit(o.OutFile, HealthReport.Build(disks, smartByDisk, now(), Version()), output, error);
			if (written != ExitOk) return written;
		}
		else if (json)
		{
			int written = Emit(o.OutFile, ToJson(disks, includeVerdict: true, smart ? smartByDisk : null) + "\r\n", output, error);
			if (written != ExitOk) return written;
		}
		else
		{
			foreach (DiskInfo d in disks)
			{
				output.WriteLine($"Disk {d.Number}  {d.FriendlyName}  {d.HealthStatus}  [{Verdict(d.HealthStatus)}]");
				if (!smart) continue;
				smartByDisk.TryGetValue(d.Number, out SmartInfo? info);
				output.WriteLine("        SMART: " + DescribeSmart(info));
				output.WriteLine("        Prediction: " + DescribePrediction(Predict(d)!));
			}
		}
		return problem ? ExitProblem : ExitOk;
	}

	private static bool TryReadSmart(Func<string>? readSmartJson, TextWriter error, out List<SmartInfo> infos)
	{
		infos = new List<SmartInfo>();
		try
		{
			if (readSmartJson == null) { error.WriteLine("SMART data is not available in this build."); return false; }
			string raw = readSmartJson();
			string payload = DiskQuery.ExtractJsonPayload(raw);
			if (DiskQuery.LooksLikeNoAnswer(raw, payload))
			{
				error.WriteLine("Windows did not return SMART data. Run this from an elevated prompt.");
				return false;
			}
			infos = SmartQuery.Parse(payload);
			return true;
		}
		catch (Exception ex)
		{
			error.WriteLine("Could not read SMART data: " + ex.Message);
			return false;
		}
	}

	internal static string DescribeSmart(SmartInfo? s)
	{
		if (s == null || s.Status == "none") return "not exposed by this drive or its controller";
		if (s.Status == "denied") return "access denied - run from an elevated (Administrator) prompt";
		var parts = new List<string>();
		if (s.Temperature is long t) parts.Add($"temperature {t} C");
		if (s.Wear is long w) parts.Add($"wear {w}%");
		if (s.PowerOnHours is long h) parts.Add($"power-on {h} h");
		if (s.ReadErrorsTotal is long re) parts.Add($"read errors {re}" + (s.ReadErrorsUncorrected is long ru ? $" ({ru} uncorrected)" : ""));
		if (s.WriteErrorsTotal is long we) parts.Add($"write errors {we}" + (s.WriteErrorsUncorrected is long wu ? $" ({wu} uncorrected)" : ""));
		return parts.Count == 0 ? "the drive reports no counters" : string.Join(", ", parts);
	}

	/// <summary>The window's prediction texts (PredReplace, PredWatch, PredHealthy, PredReason*), in English and ASCII.</summary>
	internal static string DescribePrediction(SmartVerdict v)
	{
		if (v.Level < 0) return "not enough SMART data to predict";
		string verdict = v.Level == 2 ? "REPLACE SOON" : v.Level == 1 ? "watch this drive" : "no failure signs";
		if (v.Reasons.Count == 0) return verdict;
		return verdict + " - " + string.Join("; ", v.Reasons.Select(r => string.Format(ReasonFormat(r.Key), r.Args)));
	}

	private static string ReasonFormat(string key) => key switch
	{
		"PredReasonHealth" => "reported {0}",
		"PredReasonUncorrected" => "{0} read / {1} write uncorrectable errors",
		"PredReasonWear" => "{0}% wear",
		"PredReasonErrors" => "{0} logged errors",
		"PredReasonTemp" => "running hot ({0} C)",
		_ => key,
	};

	internal enum HealthVerdict { Ok, Unknown, Problem }

	/// <summary>
	/// "Healthy" is fine, "Unknown" is not a finding, anything else (Warning, Unhealthy, Degraded...) is a problem.
	/// Compared whole and case-insensitively: "Unhealthy" CONTAINS "Healthy", so a substring test would call a failing
	/// disk healthy. The values are Windows' enumeration names, not translated text.
	/// </summary>
	internal static HealthVerdict Classify(string healthStatus)
	{
		string h = (healthStatus ?? "").Trim();
		if (h.Equals("Healthy", StringComparison.OrdinalIgnoreCase)) return HealthVerdict.Ok;
		if (h.Length == 0 || h.Equals("Unknown", StringComparison.OrdinalIgnoreCase)) return HealthVerdict.Unknown;
		return HealthVerdict.Problem;
	}

	private static string Verdict(string healthStatus) => Classify(healthStatus) switch
	{
		HealthVerdict.Ok => "ok",
		HealthVerdict.Unknown => "unknown",
		_ => "PROBLEM",
	};

	// A file name may start with a dash; only a real option name in that place means the file name was forgotten.
	private static readonly string[] KnownOptions = { "--json", "--csv", "--smart", "--html", "--out", "--disk" };
	private static bool IsKnownOption(string a) => KnownOptions.Contains(a, StringComparer.OrdinalIgnoreCase);

	private sealed class Options { public bool Json, Csv, Smart, Html; public int? Disk; public string? OutFile; }

	private static bool ParseFlags(string[] rest, TextWriter error, bool allowHealthOptions, out Options o)
	{
		o = new Options();
		for (int i = 0; i < rest.Length; i++)
		{
			string a = rest[i];
			if (a.Equals("--json", StringComparison.OrdinalIgnoreCase)) { o.Json = true; continue; }
			if (!allowHealthOptions && a.Equals("--csv", StringComparison.OrdinalIgnoreCase)) { o.Csv = true; continue; }
			if (allowHealthOptions && a.Equals("--smart", StringComparison.OrdinalIgnoreCase)) { o.Smart = true; continue; }
			if (allowHealthOptions && a.Equals("--html", StringComparison.OrdinalIgnoreCase)) { o.Html = true; continue; }
			if (a.Equals("--out", StringComparison.OrdinalIgnoreCase))
			{
				if (i + 1 >= rest.Length || IsKnownOption(rest[i + 1])) { error.WriteLine("--out needs a file name, for example: --out report.html"); return false; }
				o.OutFile = rest[++i]; continue;
			}
			if (allowHealthOptions && a.Equals("--disk", StringComparison.OrdinalIgnoreCase))
			{
				if (i + 1 >= rest.Length || !int.TryParse(rest[i + 1], out int n) || n < 0)
				{
					error.WriteLine("--disk needs a disk number, for example: --disk 1");
					return false;
				}
				o.Disk = n; i++; continue;
			}
			error.WriteLine("Unknown option: " + a);
			return false;
		}
		if (o.Json && o.Csv) { error.WriteLine("Use --json or --csv, not both."); return false; }
		if (o.Json && o.Html) { error.WriteLine("Use --json or --html, not both."); return false; }
		if (o.OutFile != null && !o.Html && !o.Json && !o.Csv) { error.WriteLine("--out goes with --json, --csv or --html."); return false; }
		return true;
	}
	/// <summary>Writes a report to standard output, or with --out to a UTF-8 file (no BOM) and says so.</summary>
	private static int Emit(string? outFile, string text, TextWriter output, TextWriter error)
	{
		if (outFile == null) { output.Write(text); return ExitOk; }
		try { File.WriteAllText(outFile, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)); }
		catch (Exception ex) { error.WriteLine("Could not write " + outFile + ": " + ex.Message); return ExitIo; }
		output.WriteLine("Wrote " + outFile);
		return ExitOk;
	}

	private static bool TryRead(Func<string> readDiskJson, TextWriter error, out List<DiskInfo> disks)
	{
		disks = new List<DiskInfo>();
		try
		{
			string raw = readDiskJson();
			string payload = DiskQuery.ExtractJsonPayload(raw);
			// "[]" with no JSON at all means the script never answered; a real machine always has a disk.
			if (DiskQuery.LooksLikeNoAnswer(raw, payload))
			{
				error.WriteLine("Windows did not return a disk list. Run this from an elevated prompt, or check that the Storage service is running.");
				return false;
			}
			disks = DiskQuery.Parse(payload).OrderBy(d => d.Number).ToList();
			return true;
		}
		catch (Exception ex)
		{
			error.WriteLine("Could not read the disks: " + ex.Message);
			return false;
		}
	}

	private static void WriteTable(TextWriter output, List<DiskInfo> disks)
	{
		var rows = new List<string[]> { new[] { "Disk", "Name", "Size", "Bus", "Media", "Health", "Style", "Letters", "System" } };
		foreach (DiskInfo d in disks)
			rows.Add(new[]
			{
				d.Number.ToString(), d.FriendlyName, FormatSize(d.Size), d.BusType, d.MediaType, d.HealthStatus,
				d.PartitionStyle, d.DriveLetters.Count == 0 ? "-" : string.Join(",", d.DriveLetters), d.IsSystem ? "yes" : "",
			});
		int[] width = Enumerable.Range(0, rows[0].Length).Select(c => rows.Max(r => r[c].Length)).ToArray();
		foreach (string[] r in rows)
			output.WriteLine(string.Join("  ", r.Select((cell, c) => cell.PadRight(width[c]))).TrimEnd());
	}

	/// <summary>
	/// RFC 4180 CSV, one row per disk, sizes in bytes and booleans as true/false so a spreadsheet can sort and sum them.
	/// A text cell that starts with = + - or @ is prefixed with an apostrophe: a device name is not under our control, and
	/// a spreadsheet would run it as a formula.
	/// </summary>
	internal static string ToCsv(IReadOnlyList<DiskInfo> disks)
	{
		var sb = new System.Text.StringBuilder();
		sb.Append("number,name,sizeBytes,bus,media,health,partitionStyle,driveLetters,isSystem,serial\r\n");
		foreach (DiskInfo d in disks)
			sb.Append(string.Join(",", new[]
			{
				d.Number.ToString(System.Globalization.CultureInfo.InvariantCulture), Csv(d.FriendlyName),
				d.Size.ToString(System.Globalization.CultureInfo.InvariantCulture), Csv(d.BusType), Csv(d.MediaType),
				Csv(d.HealthStatus), Csv(d.PartitionStyle), Csv(string.Join(";", d.DriveLetters)),
				d.IsSystem ? "true" : "false", Csv(d.Serial),
			})).Append("\r\n");
		return sb.ToString();
	}

	private static string Csv(string? s)
	{
		s ??= "";
		if (s.Length > 0 && "=+-@\t\r".IndexOf(s[0]) >= 0) s = "'" + s;
		return s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
	}

	internal static string FormatSize(long bytes)
	{
		string[] unit = { "B", "KB", "MB", "GB", "TB" };
		double v = bytes; int u = 0;
		while (v >= 1000 && u < unit.Length - 1) { v /= 1000; u++; }
		return u == 0 ? bytes + " B" : v.ToString(v >= 100 ? "0" : "0.#", System.Globalization.CultureInfo.InvariantCulture) + " " + unit[u];
	}

	internal static string ToJson(IReadOnlyList<DiskInfo> disks, bool includeVerdict = false, IReadOnlyDictionary<int, SmartInfo>? smart = null)
	{
		var items = disks.Select(d =>
		{
			var o = new Dictionary<string, object?>
			{
				["number"] = d.Number, ["name"] = d.FriendlyName, ["sizeBytes"] = d.Size, ["bus"] = d.BusType,
				["media"] = d.MediaType, ["health"] = d.HealthStatus, ["operationalStatus"] = d.OperationalStatus,
				["partitionStyle"] = d.PartitionStyle, ["isSystem"] = d.IsSystem,
				["driveLetters"] = d.DriveLetters.Select(c => c.ToString()).ToArray(), ["serial"] = d.Serial,
			};
			if (includeVerdict) o["verdict"] = Verdict(d.HealthStatus).ToLowerInvariant();
			if (smart != null)
			{
				smart.TryGetValue(d.Number, out SmartInfo? s);
				SmartVerdict v = SmartQuery.Assess(d, s);
				o["smart"] = new Dictionary<string, object?>
				{
					["status"] = s?.Status ?? "none", ["temperatureC"] = s?.Temperature, ["temperatureMaxC"] = s?.TemperatureMax,
					["wearPercent"] = s?.Wear, ["powerOnHours"] = s?.PowerOnHours,
					["readErrorsTotal"] = s?.ReadErrorsTotal, ["readErrorsUncorrected"] = s?.ReadErrorsUncorrected,
					["writeErrorsTotal"] = s?.WriteErrorsTotal, ["writeErrorsUncorrected"] = s?.WriteErrorsUncorrected,
				};
				o["prediction"] = new Dictionary<string, object?>
				{
					["level"] = v.Level == 2 ? "replace" : v.Level == 1 ? "watch" : v.Level == 0 ? "ok" : "unknown",
					["text"] = DescribePrediction(v),
				};
			}
			return o;
		});
		return JsonSerializer.Serialize(items, new JsonSerializerOptions { WriteIndented = true });
	}
	internal static string Usage() =>
		"DriveForge command line (read-only)\r\n" +
		"\r\n" +
		"  DriveForge list-disks [--json | --csv] [--out FILE]  List the disks Windows reports.\r\n" +
		"  DriveForge health [--disk N] [--smart] [--json | --html] [--out FILE]\r\n" +
		"                                          Report each disk's health status. --smart adds temperature,\r\n" +
		"                                          wear, errors and a failure prediction (exit 2 on REPLACE SOON).\r\n" +
		"                                          --html makes a standalone report page and includes SMART (--out FILE saves any report as UTF-8 instead of printing it).\r\n" +
		"  DriveForge version                      Print the version.\r\n" +
		"  DriveForge help                         Print this text.\r\n" +
		"\r\n" +
		"Exit codes: 0 ok, 1 usage error, 2 a disk reports a health problem, 3 disks could not be read, 4 no such disk,\r\n" +
		"            5 a report file could not be written.\r\n" +
		"\r\n" +
		"DriveForge is a Windows application, so a shell does not wait for it. To see the output and get the exit code:\r\n" +
		"  cmd:         start /wait \"\" DriveForge.exe health & echo %errorlevel%\r\n" +
		"  PowerShell:  (Start-Process .\\DriveForge.exe health -Wait -PassThru).ExitCode   (output goes to the new console)\r\n" +
		"  or pipe it:  .\\DriveForge.exe list-disks --json | Out-String\r\n";

	private static string Version() =>
		typeof(Cli).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "unknown";

	// ---------------------------------------------------------------- the real entry point

	/// <summary>Called from Main before any window exists. Returns the process exit code.</summary>
	internal static int RunFromMain(string[] args)
	{
		AttachParentConsole();
		using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
		using var stderr = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true };
		return Run(args, stdout, stderr, () => ReadFromPowerShell(DiskQuery.EnumerationScript), () => ReadFromPowerShell(SmartQuery.Script));
	}

	private static string ReadFromPowerShell(string script)
	{
		var psi = new ProcessStartInfo("powershell.exe")
		{
			UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
			StandardOutputEncoding = Encoding.UTF8,
		};
		psi.ArgumentList.Add("-NoProfile");
		psi.ArgumentList.Add("-Command");
		psi.ArgumentList.Add("[Console]::OutputEncoding = [System.Text.Encoding]::UTF8\n" + script);
		using Process p = Process.Start(psi) ?? throw new InvalidOperationException("powershell.exe did not start.");
		Task<string> err = p.StandardError.ReadToEndAsync();
		// Read while waiting, not before: a ReadToEnd first blocks until the child closes its output, so a hung
		// storage query never reached the timeout and the script calling us waited for ever.
		Task<string> text = p.StandardOutput.ReadToEndAsync();
		if (!p.WaitForExit(60_000)) { try { p.Kill(true); } catch { } throw new TimeoutException("PowerShell took longer than 60 seconds."); }
		return text.GetAwaiter().GetResult();
	}

	// A WinExe starts with no console. When it is run from one, attach to it and point stdout/stderr at it unless the
	// caller already redirected them (a pipe or a file keeps working untouched).
	private static SafeFileHandle? _consoleOut;

	private static void AttachParentConsole()
	{
		const int AttachParentProcess = -1, StdOutput = -11, StdError = -12;
		bool needOut = GetStdHandle(StdOutput) == IntPtr.Zero, needErr = GetStdHandle(StdError) == IntPtr.Zero;
		if (!needOut && !needErr) return;
		if (!AttachConsole(AttachParentProcess)) return;
		SafeFileHandle conout = CreateFile("CONOUT$", 0x40000000 /*GENERIC_WRITE*/, 2 /*FILE_SHARE_WRITE*/, IntPtr.Zero, 3 /*OPEN_EXISTING*/, 0, IntPtr.Zero);
		if (conout.IsInvalid) return;
		_consoleOut = conout;   // kept for the life of the process: the std handles now point at it
		if (needOut) SetStdHandle(StdOutput, conout.DangerousGetHandle());
		if (needErr) SetStdHandle(StdError, conout.DangerousGetHandle());
	}

	[DllImport("kernel32.dll", SetLastError = true)] private static extern bool AttachConsole(int processId);
	[DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int handle);
	[DllImport("kernel32.dll")] private static extern bool SetStdHandle(int handle, IntPtr value);
	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
}
