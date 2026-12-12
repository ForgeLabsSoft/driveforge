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

	private async Task<string> ApplyPortableRegistrySettingsToRealCloneAsync(string windowsFolder, bool bypassRequirements, bool bypassAccount, bool faithfulMode = false, bool portableMode = true, bool keepHostDisksOffline = false)
	{
		// faithfulMode: the clone was produced by a WIM/image apply that preserves ACLs, hardlinks and the
		// AppX state perfectly (a faithful clone), so the whole first-boot AppX repair subsystem — and the
		// temporary antivirus disabling that exists only to let that repair run — are NOT needed and are skipped.
		// We still apply the portable-OS settings and the universal-hardware boot drivers.
		StringBuilder output = new StringBuilder();
		string configRoot = Path.Combine(windowsFolder, "System32", "config");
		string systemHive = Path.Combine(configRoot, "SYSTEM");
		string softwareHive = Path.Combine(configRoot, "SOFTWARE");
		if (!faithfulMode)
		{
			output.AppendLine(CreateFirstBootAppRepairFiles(windowsFolder));
		}
		output.AppendLine(await ApplySystemPortableSettingsAsync(systemHive, bypassRequirements, faithfulMode, portableMode, keepHostDisksOffline));
		output.AppendLine(await ApplySoftwarePortableSettingsAsync(softwareHive, bypassAccount, faithfulMode));
		output.AppendLine(await ApplyUserProfileRunOnceAppRepairAsync(windowsFolder));
		return output.ToString();
	}

	private async Task<string> ApplySystemPortableSettingsAsync(string systemHive, bool bypassRequirements, bool faithfulMode = false, bool portableMode = true, bool keepHostDisksOffline = false)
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
				// Register DriveForgeRepairSvc as a delayed-auto-start Windows Service.
				// Runs at boot AS SYSTEM (before any user logs in) to silently re-register system AppX packages.
				// Skipped in faithfulMode: a WIM-applied clone keeps AppX state intact, so no repair is needed.
				if (!faithfulMode)
				{
					string svcKey = hiveRoot + "\\" + controlSet + "\\Services\\DriveForgeRepairSvc";
					string svcImagePath = "%SystemRoot%\\System32\\WindowsPowerShell\\v1.0\\powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File \"C:\\ProgramData\\DriveForge\\DriveForgeRepairSvc.ps1\"";
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(svcKey) + " /v Type          /t REG_DWORD    /d 16     /f");  // SERVICE_WIN32_OWN_PROCESS
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(svcKey) + " /v Start         /t REG_DWORD    /d 2      /f");  // SERVICE_AUTO_START
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(svcKey) + " /v ErrorControl  /t REG_DWORD    /d 0      /f");  // SERVICE_ERROR_IGNORE
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(svcKey) + " /v DelayedAutoStart /t REG_DWORD  /d 1      /f");  // start after boot settled
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(svcKey) + " /v ObjectName    /t REG_SZ       /d LocalSystem /f");
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(svcKey) + " /v DisplayName   /t REG_SZ       /d " + QuoteArgument("DriveForge First Boot Repair") + " /f");
					await RunProcessAsync("reg.exe", "add " + QuoteArgument(svcKey) + " /v ImagePath     /t REG_EXPAND_SZ /d " + QuoteArgument(svcImagePath) + " /f");
				}
				// Universal-hardware boot: force inbox storage + USB drivers to boot-start so this clone
				// can boot on a DIFFERENT PC, not just the one it was cloned from (universal-hardware boot).
				await ApplyUniversalBootStorageDriversAsync(hiveRoot, controlSet);
			}
			if (keepHostDisksOffline)
				output.AppendLine(await KeepHostDisksOfflineAsync(hiveRoot, controlSets, (Path.GetPathRoot(systemHive) ?? " ")[0]));
			// Temporarily disable third-party antivirus only when the first-boot repair needs it disabled (a
			// generated Re-Enable-Antivirus.cmd restores it). faithfulMode leaves antivirus fully working.
			if (!faithfulMode)
			{
				string realCloneRoot = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(systemHive) ?? "", "..", "..", ".."));
				await NeutralizeAntivirusInHiveAsync(hiveRoot, controlSets, realCloneRoot, autoRestoreInstalled: true);
			}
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

	private async Task<string> ApplySoftwarePortableSettingsAsync(string softwareHive, bool bypassAccount, bool faithfulMode = false)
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
			// Per-user first-boot AppX repair via ACTIVE SETUP — the standard Microsoft mechanism that
			// runs a command once per user at first interactive logon, BEFORE Explorer starts (so package
			// re-registration never hits "currently in use"). This replaces the old Winlogon\Shell +
			// SetupScreen.ps1 + Startup VBS chain, which used intrusive shell-replacement and hidden-startup
			// techniques that security software may flag and quarantine together with its RunOnce
			// autostart. Active Setup is a standard, non-intrusive mechanism, and a single HKLM entry automatically
			// covers every existing and future user profile (no per-user NTUSER.DAT editing needed).
			if (!faithfulMode)
			{
				string activeSetupKey = hiveRoot + "\\Microsoft\\Active Setup\\Installed Components\\{B8E7A1F4-9C3D-4E5A-8F2B-1D6C7A9E4B30}";
				string stubPath = "powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"C:\\ProgramData\\DriveForge\\FirstBootAppRepair.ps1\" -UserMode";
				await RunProcessAsync("reg.exe", "add " + QuoteArgument(activeSetupKey) + " /ve /t REG_SZ /d " + QuoteArgument("DriveForge First Boot App Repair") + " /f");
				await RunProcessAsync("reg.exe", "add " + QuoteArgument(activeSetupKey) + " /v Version /t REG_SZ /d 1 /f");
				await RunProcessAsync("reg.exe", "add " + QuoteArgument(activeSetupKey) + " /v StubPath /t REG_EXPAND_SZ /d " + QuoteArgument(stubPath) + " /f");
				output.AppendLine(await QueryRegistryValueForReportAsync(activeSetupKey, "StubPath"));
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

	// Disable every third-party-AV service that exists in the offline SYSTEM hive (across all control sets)
	// and emit a Re-Enable-Antivirus.cmd onto the clone so the user can restore exact original Start values
	// later. Captures each service's original Start so re-enabling is a faithful restore, not a guess.
	private async Task NeutralizeAntivirusInHiveAsync(string hiveRoot, IReadOnlyList<string> controlSets, string cloneRoot, bool autoRestoreInstalled)
	{
		var restored = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // service -> original Start
		var toDisable = new List<string>(); // full service keys that exist AND whose original Start we captured
		// Pass 1: capture the original Start for every AV service present. We ONLY disable what we can restore.
		foreach (string controlSet in controlSets)
		{
			string servicesPrefix = hiveRoot + "\\" + controlSet + "\\Services\\";
			foreach (string service in AntivirusBootServices)
			{
				string serviceKey = servicesPrefix + service;
				ProcessResult query = await RunProcessInternalAsync("reg.exe", "query " + QuoteArgument(serviceKey) + " /v Start");
				if (query.ExitCode != 0)
				{
					continue; // this AV is not on the image
				}
				Match m = Regex.Match(query.Output, @"Start\s+REG_DWORD\s+0x([0-9a-fA-F]+)", RegexOptions.IgnoreCase);
				if (!m.Success)
				{
					// Can't read the original value -> can't faithfully restore it -> don't disable it.
					Log("Antivirus neutralization: could not read the original Start value for '" + service + "'; leaving it enabled to avoid an unrecoverable disable.");
					continue;
				}
				if (!restored.ContainsKey(service)) { restored[service] = Convert.ToInt32(m.Groups[1].Value, 16); }
				toDisable.Add(serviceKey); // 4 = SERVICE_DISABLED, applied below only after the restore scripts exist
			}
		}
		if (restored.Count == 0)
		{
			Log("Antivirus neutralization: no third-party AV services found on the image (nothing to disable).");
			return;
		}
		if (!autoRestoreInstalled)
		{
			// This path (e.g. Windows To Go from a WIM) installs no SYSTEM first-boot service to re-enable AV and
			// runs no first-boot AppX repair that needs AV off — so leave AV ENABLED rather than disable it forever.
			Log($"Antivirus neutralization: found {restored.Count} AV service(s) but left them ENABLED — this path has no automatic re-enable mechanism.");
			return;
		}
		try
		{
			string repairFolder = Path.Combine(cloneRoot, "ProgramData", "DriveForge");
			Directory.CreateDirectory(repairFolder);
			StringBuilder cmd = new StringBuilder();
			cmd.AppendLine("@echo off");
			cmd.AppendLine("REM Re-enables the antivirus that DriveForge disabled on this clone so the first-boot");
			cmd.AppendLine("REM app repair could run. Run as Administrator, then reboot. (Or just reinstall your AV.)");
			cmd.AppendLine("net session >nul 2>&1 || (echo Right-click this file and choose \"Run as administrator\". & pause & exit /b)");
			foreach (KeyValuePair<string, int> kv in restored)
			{
				cmd.AppendLine("reg add \"HKLM\\SYSTEM\\CurrentControlSet\\Services\\" + kv.Key + "\" /v Start /t REG_DWORD /d " + kv.Value + " /f >nul 2>&1");
			}
			cmd.AppendLine("echo Antivirus services restored. Reboot to re-activate protection.");
			cmd.AppendLine("pause");
			string cmdPath = Path.Combine(repairFolder, "Re-Enable-Antivirus.cmd");
			File.WriteAllText(cmdPath, cmd.ToString(), Encoding.ASCII);
			// Also drop a copy on the all-users Desktop so the user can find it easily.
			string publicDesktop = Path.Combine(cloneRoot, "Users", "Public", "Desktop");
			if (Directory.Exists(publicDesktop))
			{
				File.WriteAllText(Path.Combine(publicDesktop, "Re-Enable-Antivirus.cmd"), cmd.ToString(), Encoding.ASCII);
			}
			// Non-interactive twin used by the first-boot SYSTEM service to re-enable the antivirus
			// AUTOMATICALLY and UNCONDITIONALLY (no admin-check, no pause) regardless of whether the AppX
			// repair succeeded. Changing a service's Start value takes effect on the next reboot.
			StringBuilder auto = new StringBuilder();
			auto.AppendLine("@echo off");
			auto.AppendLine("REM Auto-restore of the third-party antivirus DriveForge temporarily disabled on this clone.");
			foreach (KeyValuePair<string, int> kv in restored)
			{
				auto.AppendLine("reg add \"HKLM\\SYSTEM\\CurrentControlSet\\Services\\" + kv.Key + "\" /v Start /t REG_DWORD /d " + kv.Value + " /f >nul 2>&1");
			}
			File.WriteAllText(Path.Combine(repairFolder, "Restore-Antivirus-Auto.cmd"), auto.ToString(), Encoding.ASCII);
		}
		catch (Exception ex)
		{
			// If we cannot lay down the auto-restore, do NOT disable anything — never leave AV off with no way back.
			Log("Antivirus neutralization: restore script not written, so the disable was skipped entirely: " + ex.Message);
			return;
		}
		// Restore scripts are in place — only now is it safe to commit the disable.
		foreach (string serviceKey in toDisable)
		{
			await RunProcessAsync("reg.exe", "add " + QuoteArgument(serviceKey) + " /v Start /t REG_DWORD /d 4 /f", allowFailure: true);
		}
		Log($"Antivirus neutralization: disabled {restored.Count} third-party AV service(s) on the clone so first-boot repair is not blocked. The clone's SYSTEM first-boot service re-enables them automatically and unconditionally (takes effect after a reboot); a manual Re-Enable-Antivirus.cmd is also placed on the clone Desktop as a fallback.");
	}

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
			// Neutralize any third-party antivirus on the clone so the first-boot AppX repair runs unblocked.
			await NeutralizeAntivirusInHiveAsync(hiveRoot, new[] { "ControlSet001", "ControlSet002" }, $"{windowsLetter}:\\", autoRestoreInstalled: false);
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
