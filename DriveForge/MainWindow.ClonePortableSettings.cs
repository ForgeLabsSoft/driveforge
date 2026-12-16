using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Buffers;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace DriveForge;

public partial class MainWindow
{
	private async Task<List<string>> GetLoadedControlSetsAsync(string hiveRoot)
	{
		ProcessResult result = await RunProcessInternalAsync("reg.exe", "query " + QuoteArgument(hiveRoot));
		List<string> controlSets = result.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
			.Select((string line) => line.Trim())
			.Select((string line) => Regex.Match(line, @"\\(ControlSet\d{3})$", RegexOptions.IgnoreCase))
			.Where((Match match) => match.Success)
			.Select((Match match) => match.Groups[1].Value)
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.OrderBy((string value) => value, StringComparer.OrdinalIgnoreCase)
			.ToList();
		if (controlSets.Count == 0)
		{
			controlSets.Add("ControlSet001");
		}
		return controlSets;
	}

	private async Task<string> QueryRegistryValueForReportAsync(string keyPath, string valueName)
	{
		string args = valueName == "(default)"
			? "query " + QuoteArgument(keyPath) + " /ve"
			: "query " + QuoteArgument(keyPath) + " /v " + QuoteArgument(valueName);
		ProcessResult result = await RunProcessInternalAsync("reg.exe", args);
		if (result.ExitCode != 0)
		{
			string firstError = result.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "missing";
			return "QUERY MISSING: " + keyPath + " :: " + valueName + " -> " + firstError;
		}
		string valueLine = result.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
			.Select((string line) => line.Trim())
			.FirstOrDefault((string line) => line.StartsWith(valueName, StringComparison.OrdinalIgnoreCase) || (valueName == "(default)" && line.StartsWith("(Default)", StringComparison.OrdinalIgnoreCase))) ?? "value present";
		return "QUERY OK: " + keyPath + " :: " + valueName + " -> " + valueLine;
	}

	// Returns the display name of the antivirus actively protecting in REAL TIME (any vendor, via the Windows
	// Security Center), or null if none is active / it can't be determined. Never throws.
	private async Task<string?> GetActiveRealtimeAntivirusAsync()
	{
		try
		{
			string script =
				// 1) Security Center reports real-time protection ON → definitive ("RTP|name").
				"$avs = Get-CimInstance -Namespace root/SecurityCenter2 -ClassName AntiVirusProduct -ErrorAction SilentlyContinue;" +
				"foreach($a in $avs){ if( ($a.productState -band 0x1000) -ne 0 ){ 'RTP|' + $a.displayName; return } };" +
				// 2) No RTP per Security Center — but a third-party AV may be installed with its scanning driver still
				//    loaded ("PAUSED|name"). Bitdefender 'paused' deregisters from Security Center yet keeps intercepting
				//    file reads, so we also look for a running AV service (excluding Defender's own passive services).
				"$pat = 'bdredline|bdvpn|vsserv|bdservicehost|bitdefender|trufos|gzflt|kavfs|klif|kaspersky|ekrn|eset|avastsvc|avgsvc|mcafee|mfevtp|mbamservice|malwarebytes|sepmaster|norton|wrsvc|webroot|savservice|sophos|fshoster|f-secure';" +
				"$svc = Get-Service -ErrorAction SilentlyContinue | Where-Object { $_.Status -eq 'Running' -and ($_.Name -match $pat -or $_.DisplayName -match $pat) -and $_.Name -notmatch 'WinDefend|Sense|SecurityHealth' };" +
				"if($svc){ $n = ($avs | ForEach-Object { $_.displayName } | Select-Object -First 1); if(-not $n){ $n = ($svc | Select-Object -First 1).DisplayName }; 'PAUSED|' + $n }";
			ProcessResult r = await RunProcessInternalAsync("powershell.exe", "-NoProfile -Command " + QuoteArgument(script));
			string name = (r.Output ?? "").Replace("\r", "").Trim();
			if (name.Length == 0) return null;
			return name.Split('\n')[0].Trim();
		}
		catch { return null; }
	}

	private async Task<string> ApplyPortableRegistrySettingsToRealCloneAsync(string windowsFolder, bool bypassRequirements, bool bypassAccount, bool portableMode = true, bool keepHostDisksOffline = false)
	{
		// The clone is a faithful image apply (ACLs, hardlinks and app state kept), so only the portable-OS settings
		// and the universal-hardware boot drivers are applied.
		StringBuilder output = new StringBuilder();
		string configRoot = Path.Combine(windowsFolder, "System32", "config");
		string systemHive = Path.Combine(configRoot, "SYSTEM");
		string softwareHive = Path.Combine(configRoot, "SOFTWARE");
		output.AppendLine(await ApplySystemPortableSettingsAsync(systemHive, bypassRequirements, portableMode, keepHostDisksOffline));
		output.AppendLine(await ApplySoftwarePortableSettingsAsync(softwareHive, bypassAccount));
		return output.ToString();
	}

	private async Task<string> ApplySystemPortableSettingsAsync(string systemHive, bool bypassRequirements, bool portableMode = true, bool keepHostDisksOffline = false)
	{
		StringBuilder output = new StringBuilder();
		string hiveName = "DriveForgeRealCloneSYSTEM" + Guid.NewGuid().ToString("N");
		string hiveRoot = "HKLM\\" + hiveName;
		bool loaded = false;
		output.AppendLine("SYSTEM hive: " + systemHive);
		try
		{
			// Deliberately still fatal, unlike the USB path: the caller reads this report as a gate, and a clone
			// whose SYSTEM hive was never touched keeps the source PC's MountedDevices and mounts the host's disks.
			// What changes here is only that the report says what happened in words a person can act on.
			try { await RunProcessAsync("reg.exe", "load " + QuoteArgument(hiveRoot) + " " + QuoteArgument(systemHive)); }
			catch (Exception ex)
			{
				output.AppendLine("FAILED: could not open the SYSTEM hive in the clone. " + HiveBlockedReason + " (" + OneLine(ex.Message) + ")");
				return output.ToString();
			}
			loaded = true;
			output.AppendLine("LOAD: OK");
			List<string> controlSets = await GetLoadedControlSetsAsync(hiveRoot);
			output.AppendLine("CONTROL SETS: " + string.Join(", ", controlSets));
			// Clear stale drive-letter mappings from the source disk.
			// MountedDevices stores per-disk-GUID mappings; on the clone the disk has a new GUID
			// (DiskPart formatted it fresh), so old entries cause drive-letter confusion or delays.
			// Windows rebuilds MountedDevices cleanly at first boot from actual disk state.
			await RunProcessAsync("reg.exe", "delete " + QuoteArgument(hiveRoot + "\\MountedDevices") + " /f", allowFailure: true);
			foreach (string controlSet in controlSets)
			{
				if (portableMode)
				{
					// Portable / Windows To Go: mark as portable OS and keep host disks offline (SanPolicy=4).
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(hiveRoot + "\\" + controlSet + "\\Control") + " /v PortableOperatingSystem /t REG_DWORD /d 1 /f");
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(hiveRoot + "\\" + controlSet + "\\Services\\partmgr\\Parameters") + " /v SanPolicy /t REG_DWORD /d 4 /f");
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(hiveRoot + "\\" + controlSet + "\\Policies\\Microsoft\\PortableOperatingSystem") + " /v Sleep /t REG_DWORD /d 1 /f");
				}
				else
				{
					// Internal disk (normal install): NOT a portable OS, and all disks come up ONLINE (SanPolicy=1).
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(hiveRoot + "\\" + controlSet + "\\Control") + " /v PortableOperatingSystem /t REG_DWORD /d 0 /f", allowFailure: true);
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(hiveRoot + "\\" + controlSet + "\\Services\\partmgr\\Parameters") + " /v SanPolicy /t REG_DWORD /d 1 /f");
				}
				await RunProcessAsync("reg.exe", "add " + QuoteArgument(hiveRoot + "\\" + controlSet + "\\Control\\Session Manager\\Memory Management") + " /v PagingFiles /t REG_MULTI_SZ /d " + QuoteArgument(@"C:\pagefile.sys 0 0") + " /f");
				// ServicesPipeTimeout: 60 s — prevents service-start failures on slow USB 2.0 drives (default 30 s)
				await RunProcessAsync("reg.exe", "add " + QuoteArgument(hiveRoot + "\\" + controlSet + "\\Control") + " /v ServicesPipeTimeout /t REG_DWORD /d 60000 /f");
				// Disable crash dump only for portable drives (avoids multi-GB MEMORY.DMP on a USB); keep it for internal.
				if (portableMode)
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(hiveRoot + "\\" + controlSet + "\\Control\\CrashControl") + " /v CrashDumpEnabled /t REG_DWORD /d 0 /f");
				// Universal-hardware boot: force inbox storage + USB drivers to boot-start so this clone
				// can boot on a DIFFERENT PC, not just the one it was cloned from (universal-hardware boot).
				await ApplyUniversalBootStorageDriversAsync(hiveRoot, controlSet);
			}
			if (keepHostDisksOffline)
				output.AppendLine(await KeepHostDisksOfflineAsync(hiveRoot, controlSets, (Path.GetPathRoot(systemHive) ?? " ")[0]));
			if (bypassRequirements)
			{
				string labConfig = hiveRoot + "\\Setup\\LabConfig";
				await RunProcessAsync("reg.exe", "add " + QuoteArgument(labConfig) + " /v BypassTPMCheck /t REG_DWORD /d 1 /f");
				await RunProcessAsync("reg.exe", "add " + QuoteArgument(labConfig) + " /v BypassSecureBootCheck /t REG_DWORD /d 1 /f");
				await RunProcessAsync("reg.exe", "add " + QuoteArgument(labConfig) + " /v BypassRAMCheck /t REG_DWORD /d 1 /f");
				await RunProcessAsync("reg.exe", "add " + QuoteArgument(labConfig) + " /v BypassCPUCheck /t REG_DWORD /d 1 /f");
			}
			foreach (string controlSet in controlSets)
			{
				output.AppendLine(await QueryRegistryValueForReportAsync(hiveRoot + "\\" + controlSet + "\\Control", "PortableOperatingSystem"));
				output.AppendLine(await QueryRegistryValueForReportAsync(hiveRoot + "\\" + controlSet + "\\Services\\partmgr\\Parameters", "SanPolicy"));
				output.AppendLine(await QueryRegistryValueForReportAsync(hiveRoot + "\\" + controlSet + "\\Policies\\Microsoft\\PortableOperatingSystem", "Sleep"));
				output.AppendLine(await QueryRegistryValueForReportAsync(hiveRoot + "\\" + controlSet + "\\Control\\Session Manager\\Memory Management", "PagingFiles"));
				output.AppendLine(await QueryRegistryValueForReportAsync(hiveRoot + "\\" + controlSet + "\\Control", "ServicesPipeTimeout"));
				output.AppendLine(await QueryRegistryValueForReportAsync(hiveRoot + "\\" + controlSet + "\\Control\\CrashControl", "CrashDumpEnabled"));
			}
		}
		catch (Exception ex)
		{
			output.AppendLine("FAILED: " + ex.Message);
		}
		finally
		{
			if (loaded)
			{
				// Robust unload: a silently-failed unload would DISCARD every edit above
				// (this is what dropped the first-boot RunOnce values on earlier clones).
				// Report FAILED so the caller aborts instead of shipping a half-configured clone.
				bool unloaded = await UnloadRegistryHiveRobustAsync(hiveRoot);
				output.AppendLine(unloaded ? "UNLOAD: OK" : "FAILED: hive unload did not commit (edits may be lost): " + hiveRoot);
			}
		}
		return output.ToString();
	}

	private async Task<string> ApplySoftwarePortableSettingsAsync(string softwareHive, bool bypassAccount)
	{
		StringBuilder output = new StringBuilder();
		string hiveName = "DriveForgeRealCloneSOFTWARE" + Guid.NewGuid().ToString("N");
		string hiveRoot = "HKLM\\" + hiveName;
		bool loaded = false;
		output.AppendLine("SOFTWARE hive: " + softwareHive);
		try
		{
			try { await RunProcessAsync("reg.exe", "load " + QuoteArgument(hiveRoot) + " " + QuoteArgument(softwareHive)); }
			catch (Exception ex)
			{
				output.AppendLine("FAILED: could not open the SOFTWARE hive in the clone. " + HiveBlockedReason + " (" + OneLine(ex.Message) + ")");
				return output.ToString();
			}
			loaded = true;
			output.AppendLine("LOAD: OK");
			if (bypassAccount)
			{
				await RunProcessAsync("reg.exe", "add " + QuoteArgument(hiveRoot + "\\Microsoft\\Windows\\CurrentVersion\\OOBE") + " /v BypassNRO /t REG_DWORD /d 1 /f");
			}
			// Defensive: strip the legacy RunOnce trigger if a previous build wrote it (it pointed at the
			// now-removed SetupScreen.ps1, so it would only spawn an error on first logon).
			await RunProcessAsync("reg.exe", "delete " + QuoteArgument(hiveRoot + "\\Microsoft\\Windows\\CurrentVersion\\RunOnce") + " /v DriveForgeFirstBootAppRepair /f", allowFailure: true);
			output.AppendLine(await QueryRegistryValueForReportAsync(hiveRoot + "\\Microsoft\\Windows\\CurrentVersion\\OOBE", "BypassNRO"));
			output.AppendLine(await QueryRegistryValueForReportAsync(hiveRoot + "\\Microsoft\\Windows\\CurrentVersion\\Appx", "(default)"));
		}
		catch (Exception ex)
		{
			output.AppendLine("FAILED: " + ex.Message);
		}
		finally
		{
			if (loaded)
			{
				// Robust unload: a silently-failed unload would DISCARD every edit above
				// (this is what dropped the first-boot RunOnce values on earlier clones).
				// Report FAILED so the caller aborts instead of shipping a half-configured clone.
				bool unloaded = await UnloadRegistryHiveRobustAsync(hiveRoot);
				output.AppendLine(unloaded ? "UNLOAD: OK" : "FAILED: hive unload did not commit (edits may be lost): " + hiveRoot);
			}
		}
		return output.ToString();
	}

	// Sets every EXISTING driver from UniversalBootStorageDrivers to Start=0 (boot-start) in one control
	// set of an offline SYSTEM hive. Never creates a service key — only flips drivers already present on
	// the image, so it can't introduce a phantom boot driver that would itself bugcheck.
	private async Task ApplyUniversalBootStorageDriversAsync(string hiveRoot, string controlSet)
	{
		int flipped = 0;
		string servicesPrefix = hiveRoot + "\\" + controlSet + "\\Services\\";
		foreach (string driver in UniversalBootStorageDrivers)
		{
			string driverKey = servicesPrefix + driver;
			ProcessResult exists = await RunProcessInternalAsync("reg.exe", "query " + QuoteArgument(driverKey) + " /v Start");
			if (exists.ExitCode != 0)
			{
				continue; // driver not present on this image — skip (do NOT create it)
			}
			await RunProcessAsync("reg.exe", "add " + QuoteArgument(driverKey) + " /v Start /t REG_DWORD /d 0 /f", allowFailure: true);
			flipped++;
		}
		Log($"Universal boot: set {flipped} storage/USB drivers to boot-start in {controlSet} (portable Windows can boot on other hardware).");
	}

	// Third-party antivirus service/driver key names. On the CLONE these would wake up at first boot and
	// interrupt the AppX first-boot repair (behavioral protection may quarantine the repair scripts before
	// the packages are re-registered). We temporarily disable them OFFLINE (Start=4) so the first boots run
	// unblocked; a generated Re-Enable-Antivirus.cmd lets the user turn protection back on (or reinstall)
	// once the clone is set up. We deliberately do NOT touch Windows Defender. Editing the offline hive only
	// changes the clone's startup configuration and does not affect any running system; Windows Defender is
	// left fully intact.
	private static readonly string[] AntivirusBootServices = new[]
	{
		// Bitdefender
		"bdservicehost", "vsserv", "VSSERV", "bdredline", "BDPredeploy", "gzserv", "UpdateSrv", "bdfwfpf",
		"bdfsfltr", "bdvedisk", "trufos", "gzflt", "AvcKf", "BDSandBox", "bdelam", "BdfNdisf", "bddci",
		"EPSecurityService", "EPRedline", "EPProtectedService", "EPIntegrationService", "ProductAgentService",
		// Kaspersky
		"AVP", "klam", "klflt", "klif", "klbackupflt", "klkbdflt", "klmouflt", "kltap", "klpd", "klhk", "klupd", "klpnpflt",
		// Norton / Symantec
		"NortonSecurity", "nsly", "SymELAM", "BHDrvx64", "ccSetMgr", "ccEvtMgr", "SepMasterService", "SymEvent",
		"SRTSP", "SYMEFA", "eeCtrl", "EraserUtilRebootDrv",
		// McAfee
		"McAfeeFramework", "mfemms", "mfevtp", "McAPExe", "mfeelamk", "mfewfpk", "mfefirek", "McShield", "mfehidk",
		// Avast
		"avastsvc", "aswbIDSAgent", "aswSP", "aswSnx", "aswStm", "aswMonFlt", "aswbidsdriver", "aswbidsh", "aswelam",
		"aswArPot", "aswbuniv", "aswVmm", "aswRvrt",
		// AVG
		"avgsvc", "avgsvca", "avgwd", "AvgArPbk", "avgSP", "avgbIDSAgent", "avgbidsdriver", "avgbidsh", "avgArPot",
		// ESET
		"ekrn", "eelam", "eamonm", "edevmon", "ehdrv", "epfwwfp", "epfw",
		// Malwarebytes
		"MBAMService", "MBAMProtection", "mbam", "mbae", "MBAMSwissArmy", "mbamchameleon", "MBAMWebProtection", "mwac", "farflt",
		// Webroot
		"WRSVC", "WRkrn", "WRBoot", "WRCore",
		// Sophos
		"SophosAgent", "savservice", "sophosssp", "hmpalertsvc", "SAVOnAccess", "sophosWa", "Sophos Endpoint Defense Service", "SntpService",
		// Trend Micro
		"Amsp", "AMSP", "TmFilter", "TMLWCSService", "tmcomm", "tmevtmgr", "tmactmon", "coreServiceShell", "TmPreFilter",
		// Avira
		"Avira.ServiceHost", "Avira.Spotlight.Service", "antivirservice", "avgntflt", "avipbb", "avkmgr", "avnetflt",
		// F-Secure / WithSecure
		"FSMA", "fsbts", "fsdfw", "FSORSPClient", "fshoster", "F-Secure Gatekeeper Handler Starter",
		// Comodo
		"cmdAgent", "cmdvirth", "CmdCSS", "inspect", "cmderd", "cmdguard", "cmdhlp",
		// Panda
		"PSHost", "PavFnSvr", "PavPrSrv", "PSANHost", "NanoServiceMain"
	};

	private async Task MarkPortableWindowsAsync(char windowsLetter)
	{
		string value = $"{windowsLetter}:\\Windows\\System32\\config\\SYSTEM";
		string text = "DriveForgeSystem" + Guid.NewGuid().ToString("N");
		string hiveRoot = "HKLM\\" + text;
		bool loaded = false;
		try
		{
			if (!await TryLoadRegistryHiveAsync(hiveRoot, value, L("HiveStepPortable"))) return;
			loaded = true;
			// Clear stale drive-letter mappings — on the clone the disk has a new GUID so old entries
			// cause drive-letter confusion. Windows rebuilds MountedDevices cleanly at first boot.
			await RunProcessAsync("reg.exe", $"delete \"{hiveRoot}\\MountedDevices\" /f", allowFailure: true);
			string[] array = new string[2] { "ControlSet001", "ControlSet002" };
			foreach (string controlSet in array)
			{
				await RunProcessAsync("reg.exe", $"add \"{hiveRoot}\\{controlSet}\\Control\" /v PortableOperatingSystem /t REG_DWORD /d 1 /f", allowFailure: true);
				await RunProcessAsync("reg.exe", $"add \"{hiveRoot}\\{controlSet}\\Services\\partmgr\\Parameters\" /v SanPolicy /t REG_DWORD /d 4 /f", allowFailure: true);
				await RunProcessAsync("reg.exe", $"add \"{hiveRoot}\\{controlSet}\\Policies\\Microsoft\\PortableOperatingSystem\" /v Sleep /t REG_DWORD /d 1 /f", allowFailure: true);
				// ServicesPipeTimeout: 60 s — prevents service-start failures on slow USB 2.0 drives (default 30 s)
				await RunProcessAsync("reg.exe", $"add \"{hiveRoot}\\{controlSet}\\Control\" /v ServicesPipeTimeout /t REG_DWORD /d 60000 /f", allowFailure: true);
				// Disable crash dump — prevents Windows writing multi-GB MEMORY.DMP files to the USB drive
				await RunProcessAsync("reg.exe", $"add \"{hiveRoot}\\{controlSet}\\Control\\CrashControl\" /v CrashDumpEnabled /t REG_DWORD /d 0 /f", allowFailure: true);
				// Universal-hardware boot: force inbox storage + USB drivers to boot-start (portable Windows on any PC).
				await ApplyUniversalBootStorageDriversAsync(hiveRoot, controlSet);
			}
			Log("PortableOperatingSystem, SAN policy, portable sleep, service timeout, and crash-dump settings applied.");
		}
		finally
		{
			if (loaded)
			{
				if (!await UnloadRegistryHiveRobustAsync(hiveRoot)) Log("WARNING: could not unload the portable SYSTEM hive '" + hiveRoot + "' after retries — the portable settings may not have committed.");
			}
		}
	}

	private async Task ConfigurePortablePagefileAsync(char windowsLetter)
	{
		string systemHive = $"{windowsLetter}:\\Windows\\System32\\config\\SYSTEM";
		string hiveName = "DriveForgePaging" + Guid.NewGuid().ToString("N");
		string hiveRoot = "HKLM\\" + hiveName;
		bool loaded = false;
		try
		{
			if (!await TryLoadRegistryHiveAsync(hiveRoot, systemHive, L("HiveStepPortable"))) return;
			loaded = true;
			foreach (string controlSet in new[] { "ControlSet001", "ControlSet002" })
			{
				string memoryManagement = $"{hiveRoot}\\{controlSet}\\Control\\Session Manager\\Memory Management";
				await RunProcessAsync("reg.exe", $"add \"{memoryManagement}\" /v PagingFiles /t REG_MULTI_SZ /d \"C:\\pagefile.sys 0 0\" /f", allowFailure: true);
				await RunProcessAsync("reg.exe", $"delete \"{memoryManagement}\" /v ExistingPageFiles /f", allowFailure: true);
				await RunProcessAsync("reg.exe", $"add \"{memoryManagement}\" /v TempPageFile /t REG_DWORD /d 0 /f", allowFailure: true);
			}
			Log("Portable pagefile configured. The cloned Windows will create a fresh pagefile on first boot.");
		}
		finally
		{
			if (loaded)
			{
				if (!await UnloadRegistryHiveRobustAsync(hiveRoot)) Log("WARNING: could not unload the portable SYSTEM hive '" + hiveRoot + "' after retries — the portable settings may not have committed.");
			}
		}
	}

}
