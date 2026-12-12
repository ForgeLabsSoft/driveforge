using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace DriveForge;

/// <summary>
/// DriveForge's command line. Read-only on purpose: it lists disks and reports their health, so it can be run from a
/// script or Task Scheduler with nothing to confirm and nothing to erase. The destructive jobs stay in the window
/// (and in the existing --auto-clone Task Scheduler entry), where they ask first.
///
///   DriveForge list-disks [--json]
///   DriveForge health [--disk N] [--json]
///   DriveForge version | help
///
/// Exit codes: 0 ok; 1 usage error; 2 a disk reports a health problem; 3 the disks could not be read; 4 no such disk.
///
/// <see cref="Run"/> takes the text writers and a disk source as arguments, so the whole command line is testable
/// without a console, PowerShell or a real disk.
/// </summary>
internal static class Cli
{
	internal const int ExitOk = 0, ExitUsage = 1, ExitProblem = 2, ExitNoDisks = 3, ExitNoSuchDisk = 4;

	private static readonly string[] Verbs = { "list-disks", "health", "version", "--version", "help", "--help", "-h", "/?" };

	/// <summary>True when the first argument is a command-line verb rather than a flag meant for the window.</summary>
	internal static bool IsCliRequest(string[] args) =>
		args.Length > 0 && Verbs.Contains(args[0], StringComparer.OrdinalIgnoreCase);

	internal static int Run(string[] args, TextWriter output, TextWriter error, Func<string> readDiskJson)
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
				return Health(rest, output, error, readDiskJson);
			default:
				error.WriteLine("Unknown command: " + args[0]);
				error.Write(Usage());
				return ExitUsage;
		}
	}

	private static int ListDisks(string[] rest, TextWriter output, TextWriter error, Func<string> readDiskJson)
	{
		if (!ParseFlags(rest, error, allowDisk: false, out bool json, out _)) return ExitUsage;
		if (!TryRead(readDiskJson, error, out List<DiskInfo> disks)) return ExitNoDisks;
		if (json) { output.WriteLine(ToJson(disks)); return ExitOk; }
		WriteTable(output, disks);
		return ExitOk;
	}

	private static int Health(string[] rest, TextWriter output, TextWriter error, Func<string> readDiskJson)
	{
		if (!ParseFlags(rest, error, allowDisk: true, out bool json, out int? only)) return ExitUsage;
		if (!TryRead(readDiskJson, error, out List<DiskInfo> disks)) return ExitNoDisks;
		if (only is int n)
		{
			disks = disks.Where(d => d.Number == n).ToList();
			if (disks.Count == 0) { error.WriteLine("No disk numbered " + n + "."); return ExitNoSuchDisk; }
		}
		bool problem = disks.Any(d => Classify(d.HealthStatus) == HealthVerdict.Problem);
		if (json) output.WriteLine(ToJson(disks, includeVerdict: true));
		else
		{
			foreach (DiskInfo d in disks)
				output.WriteLine($"Disk {d.Number}  {d.FriendlyName}  {d.HealthStatus}  [{Verdict(d.HealthStatus)}]");
		}
		return problem ? ExitProblem : ExitOk;
	}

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

	private static bool ParseFlags(string[] rest, TextWriter error, bool allowDisk, out bool json, out int? disk)
	{
		json = false; disk = null;
		for (int i = 0; i < rest.Length; i++)
		{
			string a = rest[i];
			if (a.Equals("--json", StringComparison.OrdinalIgnoreCase)) { json = true; continue; }
			if (allowDisk && a.Equals("--disk", StringComparison.OrdinalIgnoreCase))
			{
				if (i + 1 >= rest.Length || !int.TryParse(rest[i + 1], out int n) || n < 0)
				{
					error.WriteLine("--disk needs a disk number, for example: --disk 1");
					return false;
				}
				disk = n; i++; continue;
			}
			error.WriteLine("Unknown option: " + a);
			return false;
		}
		return true;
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

	internal static string FormatSize(long bytes)
	{
		string[] unit = { "B", "KB", "MB", "GB", "TB" };
		double v = bytes; int u = 0;
		while (v >= 1000 && u < unit.Length - 1) { v /= 1000; u++; }
		return u == 0 ? bytes + " B" : v.ToString(v >= 100 ? "0" : "0.#", System.Globalization.CultureInfo.InvariantCulture) + " " + unit[u];
	}

	internal static string ToJson(IReadOnlyList<DiskInfo> disks, bool includeVerdict = false)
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
			return o;
		});
		return JsonSerializer.Serialize(items, new JsonSerializerOptions { WriteIndented = true });
	}

	internal static string Usage() =>
		"DriveForge command line (read-only)\r\n" +
		"\r\n" +
		"  DriveForge list-disks [--json]          List the disks Windows reports.\r\n" +
		"  DriveForge health [--disk N] [--json]   Report each disk's health status.\r\n" +
		"  DriveForge version                      Print the version.\r\n" +
		"  DriveForge help                         Print this text.\r\n" +
		"\r\n" +
		"Exit codes: 0 ok, 1 usage error, 2 a disk reports a health problem, 3 disks could not be read, 4 no such disk.\r\n" +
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
		return Run(args, stdout, stderr, ReadDiskJsonFromPowerShell);
	}

	private static string ReadDiskJsonFromPowerShell()
	{
		var psi = new ProcessStartInfo("powershell.exe")
		{
			UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
			StandardOutputEncoding = Encoding.UTF8,
		};
		psi.ArgumentList.Add("-NoProfile");
		psi.ArgumentList.Add("-Command");
		psi.ArgumentList.Add("[Console]::OutputEncoding = [System.Text.Encoding]::UTF8\n" + DiskQuery.EnumerationScript);
		using Process p = Process.Start(psi) ?? throw new InvalidOperationException("powershell.exe did not start.");
		Task<string> err = p.StandardError.ReadToEndAsync();
		string text = p.StandardOutput.ReadToEnd();
		if (!p.WaitForExit(60_000)) { try { p.Kill(true); } catch { } throw new TimeoutException("PowerShell took longer than 60 seconds."); }
		return text;
	}

	// A WinExe starts with no console. When it is run from one, attach to it and point stdout/stderr at it unless the
	// caller already redirected them (a pipe or a file keeps working untouched).
	private static void AttachParentConsole()
	{
		const int AttachParentProcess = -1, StdOutput = -11, StdError = -12;
		bool needOut = GetStdHandle(StdOutput) == IntPtr.Zero, needErr = GetStdHandle(StdError) == IntPtr.Zero;
		if (!needOut && !needErr) return;
		if (!AttachConsole(AttachParentProcess)) return;
		IntPtr conout = CreateFile("CONOUT$", 0x40000000 /*GENERIC_WRITE*/, 2 /*FILE_SHARE_WRITE*/, IntPtr.Zero, 3 /*OPEN_EXISTING*/, 0, IntPtr.Zero);
		if (conout == new IntPtr(-1)) return;
		if (needOut) SetStdHandle(StdOutput, conout);
		if (needErr) SetStdHandle(StdError, conout);
	}

	[DllImport("kernel32.dll", SetLastError = true)] private static extern bool AttachConsole(int processId);
	[DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int handle);
	[DllImport("kernel32.dll")] private static extern bool SetStdHandle(int handle, IntPtr value);
	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
}
