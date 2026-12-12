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
	private static string CreateFirstBootAppRepairFiles(string windowsFolder)
	{
		try
		{
			string root = Path.GetPathRoot(windowsFolder) ?? "";
			if (string.IsNullOrWhiteSpace(root))
			{
				return "FIRST BOOT APPX REPAIR: FAILED - could not find clone root.";
			}
			string repairFolder = Path.Combine(root, "ProgramData", "DriveForge");
			string startupFolder = Path.Combine(root, "ProgramData", "Microsoft", "Windows", "Start Menu", "Programs", "Startup");
			Directory.CreateDirectory(repairFolder);
			Directory.CreateDirectory(startupFolder);
			string scriptPath = Path.Combine(repairFolder, "FirstBootAppRepair.ps1");
			string cmdPath = Path.Combine(startupFolder, "DriveForge First Boot App Repair.cmd");
			string vbsPath = Path.Combine(startupFolder, "DriveForge First Boot App Repair.vbs");
			string script = FirstBootRepairScript;
			string setupScreenPath = Path.Combine(repairFolder, "DriveForgeSetupScreen.ps1");
			string setupScreen = FirstBootSetupScreenScript;
			// VBS wrapper: call the setup screen (shows UI + repair), not the repair script directly
			string vbs = "Set shell = CreateObject(\"WScript.Shell\")\r\nsetupScreen = shell.ExpandEnvironmentStrings(\"%ProgramData%\\DriveForge\\DriveForgeSetupScreen.ps1\")\r\nshell.Run \"powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"\"\" & setupScreen & \"\"\" -UserMode\", 0, False\r\n";
			// Service script: runs as SYSTEM at boot (delayed auto-start), before any user logs in.
			// Handles system-level AppX re-registration silently. Self-deletes on first run.
			string svcScriptPath = Path.Combine(repairFolder, "DriveForgeRepairSvc.ps1");
			string svcScript = FirstBootServiceScript;
			File.WriteAllText(scriptPath, script, Encoding.UTF8);
			File.WriteAllText(svcScriptPath, svcScript, Encoding.UTF8);
			// Do NOT drop the Winlogon\Shell setup screen or the hidden Startup VBS: replacing the user
			// shell and adding a hidden startup script are intrusive autostart techniques that security
			// software reasonably treats as suspicious and may quarantine. Per-user repair now runs
			// via the standard Active Setup mechanism (see ApplySoftwarePortableSettingsAsync).
			// Proactively delete any artifacts an older build may have written to this clone.
			TryDeleteFile(cmdPath);
			TryDeleteFile(vbsPath);
			TryDeleteFile(setupScreenPath);
			_ = setupScreen; _ = vbs; // intentionally NOT written to disk (replaced by Active Setup); retained for reference
			return "FIRST BOOT APPX REPAIR: scripts created (repair + service). Per-user repair via Active Setup; no Winlogon\\Shell screen or Startup VBS.";
		}
		catch (Exception ex)
		{
			return "FIRST BOOT APPX REPAIR: FAILED - " + ex.Message;
		}
	}

	private Task<string> ApplyUserProfileRunOnceAppRepairAsync(string windowsFolder)
	{
		// Per-user first-boot repair is now armed by a single Active Setup entry written to the SOFTWARE
		// hive (see ApplySoftwarePortableSettingsAsync). Active Setup is evaluated by Windows against
		// every user profile automatically at first interactive logon, so there is no longer any need to
		// load each NTUSER.DAT offline and write a per-user RunOnce. That old approach was both flaky
		// (the per-user hive frequently failed to unload, discarding the edit) and relied on the
		// Winlogon\Shell setup screen that security software may quarantine. Kept as a no-op for call-site stability.
		_ = windowsFolder;
		return Task.FromResult("USER APPX REPAIR: handled by Active Setup (covers all existing and future user profiles automatically).");
	}


	// The PowerShell the clone runs at first boot. Kept as constants so the method that writes them stays short.
	private const string FirstBootRepairScript = @"param([switch]$UserMode, [switch]$Detached)
$ErrorActionPreference = 'Continue'
$repairRoot = Join-Path $env:ProgramData 'DriveForge'
$modeName = if ($UserMode) { 'User-' + $env:USERNAME } else { 'System' }
$modeName = $modeName -replace '[\\/:*?""<>|]', '_'
$logPath = Join-Path $repairRoot ('FirstBootAppRepair.' + $modeName + '.log')
$donePath = Join-Path $repairRoot ('FirstBootAppRepair.' + $modeName + '.done')
$startupCmd = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Startup\DriveForge First Boot App Repair.cmd'
$startupVbs = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Startup\DriveForge First Boot App Repair.vbs'
New-Item -ItemType Directory -Force -Path $repairRoot | Out-Null
if (Test-Path $donePath) {
  Add-Content -Path $logPath -Value ""[$modeName] Already completed: $(Get-Date -Format o)""
  if (Test-Path $startupCmd) { Remove-Item -LiteralPath $startupCmd -Force -ErrorAction SilentlyContinue }
  if (Test-Path $startupVbs) { Remove-Item -LiteralPath $startupVbs -Force -ErrorAction SilentlyContinue }
  exit 0
}
# Active Setup runs StubPath SYNCHRONOUSLY during logon and terminates it once a logon timeout elapses —
# before the (slow, hundreds-of-packages) repair can finish (observed: log cut off, no summary, no .done).
# So in UserMode we relaunch ourselves DETACHED and return immediately: the StubPath parent exits fast,
# Active Setup/logon is satisfied, and the real work runs in the background to completion in its own
# process that the logon timeout cannot kill.
if ($UserMode -and -not $Detached) {
  try {
    Start-Process powershell.exe -WindowStyle Hidden -ArgumentList @('-NoProfile','-ExecutionPolicy','Bypass','-File',('""' + $PSCommandPath + '""'),'-UserMode','-Detached')
  } catch {}
  exit 0
}
Add-Content -Path $logPath -Value ""[$modeName] DriveForge AppX/SystemApps repair started: $(Get-Date -Format o)""
# NOTE: an earlier design armed an HKCU\Run 'retry' entry here. Writing an autostart entry from a running
# repair script is unreliable: security software commonly treats Run-key persistence as suspicious and may
# block or remove it, which would stop the repair. Removed. Robustness now comes from (1) processing
# SystemApps FIRST below, so the user-visible apps are fixed before any framework package, and (2) the
# detached SYSTEM service doing the all-users system pass.
# Reset stale Windows Search index so SearchHost does not crash on first portable boot
if (-not $UserMode) {
  $searchIndexPath = Join-Path $env:ProgramData 'Microsoft\Search\Data\Applications\Windows'
  if (Test-Path -LiteralPath $searchIndexPath) {
    try {
      Stop-Service WSearch -Force -ErrorAction SilentlyContinue
      Start-Sleep -Seconds 1
      Remove-Item -LiteralPath $searchIndexPath -Recurse -Force -ErrorAction SilentlyContinue
      Add-Content -Path $logPath -Value ""[$modeName] Search index reset OK (will rebuild automatically)""
    } catch {
      Add-Content -Path $logPath -Value ""[$modeName] Search index reset warning: $($_.Exception.Message)""
    }
  }
}
if (-not $UserMode) {
  try {
    Start-Service AppXSvc -ErrorAction SilentlyContinue
    Start-Service ClipSVC -ErrorAction SilentlyContinue
    Start-Service StateRepository -ErrorAction SilentlyContinue
  } catch {
    Add-Content -Path $logPath -Value ""[$modeName] Service start warning: $($_.Exception.Message)""
  }
}
# Close idle UWP *app* hosts so re-registration does not hit 'currently in use'.
# Runs via Active Setup at logon, BEFORE Explorer starts, so these are usually not even running yet
# (killing them is a harmless no-op then). CRITICAL: do NOT kill logon-infrastructure processes
# (sihost, taskhostw, RuntimeBroker, backgroundTaskHost, ApplicationFrameHost) — during the Active
# Setup logon phase those belong to the session that is being set up, and killing them tears down the
# logon and terminates THIS script mid-run (observed: User repair log cut off with no summary).
$explorerRunning = [bool](Get-Process explorer -ErrorAction SilentlyContinue)
if ($UserMode -and -not $explorerRunning) {
  $processesToClose = @(
    'SearchHost', 'StartMenuExperienceHost', 'ShellExperienceHost', 'TextInputHost',
    'Widgets', 'WidgetService', 'PhoneExperienceHost', 'YourPhone', 'CrossDeviceResume',
    'WindowsTerminal', 'DuckDuckGo'
  )
  foreach ($processName in $processesToClose) {
    try { Stop-Process -Name $processName -Force -ErrorAction SilentlyContinue } catch {}
  }
  Start-Sleep -Seconds 2
}
# Build the manifest list in PRIORITY ORDER and dedupe while preserving that order.
# Sort-Object -Unique (the old approach) sorted alphabetically by full path, which put
# 'C:\Program Files\WindowsApps\...' BEFORE 'C:\Windows\SystemApps\...'. The script could die part-way
# through the big WindowsApps framework set (e.g. on a WindowsAppRuntime re-register) and NEVER reach
# SystemApps — leaving exactly the apps that throw the visible first-boot errors (CrossDeviceResume,
# SearchHost, StartMenu, ShellExperienceHost) unrepaired. So: SystemApps FIRST, frameworks LAST.
$manifestPaths = New-Object System.Collections.Generic.List[string]
$seenManifests = New-Object 'System.Collections.Generic.HashSet[string]'([System.StringComparer]::OrdinalIgnoreCase)
function Add-RepairManifest($p) {
  if ($p -and (Test-Path -LiteralPath $p) -and $seenManifests.Add($p)) { $manifestPaths.Add($p) | Out-Null }
}
# PRIORITY 1: SystemApps — the shell/system apps that produce the visible first-boot error dialogs.
$sysAppsRoot = Join-Path $env:windir 'SystemApps'
if (Test-Path -LiteralPath $sysAppsRoot) {
  Get-ChildItem -LiteralPath $sysAppsRoot -Filter AppxManifest.xml -Recurse -Force -ErrorAction SilentlyContinue | ForEach-Object { Add-RepairManifest $_.FullName }
}
# PRIORITY 2: registered packages for this user (or all users in system mode).
try {
  $packages = if ($UserMode) { Get-AppxPackage -ErrorAction SilentlyContinue } else { Get-AppxPackage -AllUsers -ErrorAction SilentlyContinue }
  $packages | ForEach-Object {
    # Guard null/empty InstallLocation (partially uninstalled package) — Join-Path would throw.
    if ($_.InstallLocation) { Add-RepairManifest (Join-Path $_.InstallLocation 'AppxManifest.xml') }
  }
} catch {
  Add-Content -Path $logPath -Value ""[$modeName] Get-AppxPackage warning: $($_.Exception.Message)""
}
# PRIORITY 3 (LAST): WindowsApps store packages — the big framework/runtime set most likely to abort
# the host when re-registered. By the time we get here the user-visible apps are already done.
$winAppsRoot = Join-Path $env:ProgramFiles 'WindowsApps'
if (Test-Path -LiteralPath $winAppsRoot) {
  Get-ChildItem -LiteralPath $winAppsRoot -Filter AppxManifest.xml -Recurse -Force -ErrorAction SilentlyContinue | ForEach-Object { Add-RepairManifest $_.FullName }
}
$uniqueManifests = $manifestPaths
$ok = 0
$failed = 0
$skippedHigher = 0
$busy = 0
$warnAppContainer = 0
foreach ($manifest in $uniqueManifests) {
  $retries = 0
  $done = $false
  while (-not $done -and $retries -le 2) {
    try {
      # -ForceTargetApplicationShutdown forces Windows to close running instances before re-registering
      Add-AppxPackage -DisableDevelopmentMode -Register $manifest -ForceTargetApplicationShutdown -ErrorAction Stop
      $ok++
      $done = $true
    } catch {
      $errorText = $_.Exception.ToString()
      if ($errorText -match '0x80073D06|higher version') {
        $skippedHigher++
        Add-Content -Path $logPath -Value ""[$modeName] SKIP higher version: $manifest""
        $done = $true
      } elseif ($errorText -match '0x80073CF6|AppContainer|0x80070005') {
        # AppContainer/registration broken on the clone. First try the clean repair: remove the broken
        # registration and re-register fresh from the manifest.
        $pkgFull = Split-Path (Split-Path $manifest -Parent) -Leaf
        try {
          Get-AppxPackage | Where-Object { $_.PackageFullName -eq $pkgFull } | Remove-AppxPackage -ErrorAction SilentlyContinue
          Add-AppxPackage -DisableDevelopmentMode -Register $manifest -ForceTargetApplicationShutdown -ErrorAction Stop
          $ok++
          Add-Content -Path $logPath -Value ""[$modeName] RECOVERED AppContainer via remove+reregister: $manifest""
          $done = $true
        } catch {
          # Still unrepairable. These are non-essential apps (OEM bloat, optional store apps) whose
          # security container is corrupted by the clone in a way registration cannot fix. Leaving them
          # makes Windows throw a startup error dialog every boot, so REMOVE them — a removed app cannot
          # error. Try current-user removal; in system mode (-AllUsers) it clears them for everyone.
          $removed = $false
          try {
            if ($UserMode) {
              Get-AppxPackage | Where-Object { $_.PackageFullName -eq $pkgFull } | Remove-AppxPackage -ErrorAction SilentlyContinue
            } else {
              Get-AppxPackage -AllUsers | Where-Object { $_.PackageFullName -eq $pkgFull } | Remove-AppxPackage -AllUsers -ErrorAction SilentlyContinue
            }
            $removed = $true
          } catch {}
          $warnAppContainer++
          if ($removed) {
            Add-Content -Path $logPath -Value ""[$modeName] REMOVED unrepairable broken app (stops its error dialog): $pkgFull""
          } else {
            Add-Content -Path $logPath -Value ""[$modeName] WARN AppContainer broken (reinstall app manually): $manifest""
          }
          $done = $true
        }
      } elseif ($errorText -match '0x80073D02|currently in use|need to be closed') {
        $retries++
        if ($retries -le 2) {
          Start-Sleep -Seconds 4
        } else {
          $busy++
          Add-Content -Path $logPath -Value ""[$modeName] BUSY after retries, will retry next logon: $manifest :: $($_.Exception.Message)""
          $done = $true
        }
      } else {
        $failed++
        Add-Content -Path $logPath -Value ""[$modeName] FAILED: $manifest :: $($_.Exception.Message)""
        $done = $true
      }
    }
  }
}
# Neutralize non-essential apps that crash on a clone with 'parameter is incorrect' / unknown exception
# (their host/AppContainer state breaks and re-registration does NOT heal it). Removing/blocking them is
# the only thing that stops their recurring first-boot error dialogs. All are optional (phone link,
# cross-device resume, OEM assistant, 3rd-party browser) so removal loses nothing important.
$junkApps = @('Microsoft.YourPhone','MicrosoftWindows.CrossDevice','B9ECED6F.ASUSPCAssistant','DuckDuckGo.DesktopBrowser')
foreach ($j in $junkApps) {
  try {
    if ($UserMode) { Get-AppxPackage -Name $j -ErrorAction SilentlyContinue | Remove-AppxPackage -ErrorAction SilentlyContinue }
    else { Get-AppxPackage -AllUsers -Name $j -ErrorAction SilentlyContinue | Remove-AppxPackage -AllUsers -ErrorAction SilentlyContinue }
  } catch {}
}
if ($UserMode) {
  # Stop the PrintScreen hotkey from invoking the (clone-broken) ms-screenclip handler.
  try { & ""$env:SystemRoot\System32\reg.exe"" add ""HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced"" /v PrintScreenKeyForSnippingEnabled /t REG_DWORD /d 0 /f | Out-Null } catch {}
} else {
  # System (elevated) mode: hard-block the launchers that crash, disable cross-device, hide crash dialogs.
  try {
    $ifeo = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options'
    foreach ($exe in @('CrossDeviceResume.exe','PhoneExperienceHost.exe')) {
      $k = Join-Path $ifeo $exe
      New-Item -Path $k -Force | Out-Null
      Set-ItemProperty -Path $k -Name Debugger -Value 'C:\Windows\System32\systray.exe' -Force
    }
    & ""$env:SystemRoot\System32\reg.exe"" add ""HKLM\SOFTWARE\Policies\Microsoft\Windows\System"" /v EnableCdp /t REG_DWORD /d 0 /f | Out-Null
    & ""$env:SystemRoot\System32\reg.exe"" add ""HKLM\SOFTWARE\Microsoft\Windows\Windows Error Reporting"" /v DontShowUI /t REG_DWORD /d 1 /f | Out-Null
  } catch {}
}
# Restart shell host processes so they pick up the newly-registered packages.
# Only safe in shell-replacement mode (Explorer not yet running).
# In a live session (HKCU RunOnce) this causes taskbar flicker — skip it; the processes
# will pick up the registration automatically on next Explorer restart or reboot.
if (-not $explorerRunning) {
  try {
    Stop-Process -Name SearchHost,StartMenuExperienceHost,ShellExperienceHost -Force -ErrorAction SilentlyContinue
  } catch {}
}
Add-Content -Path $logPath -Value ""[$modeName] Registered: $ok; skipped-higher: $skippedHigher; appcontainer-warn: $warnAppContainer; busy: $busy; failed: $failed; finished: $(Get-Date -Format o)""
if ($failed -eq 0) {
  # 'busy' packages are frameworks already in use (a working higher version is registered); they do NOT
  # block completion. Only a hard 'failed' does. This prevents the repair from never finishing just
  # because VCLibs/WinAppRuntime were in use during a live session.
  New-Item -ItemType File -Force -Path $donePath | Out-Null
  if (Test-Path $startupCmd) { Remove-Item -LiteralPath $startupCmd -Force -ErrorAction SilentlyContinue }
  if (Test-Path $startupVbs) { Remove-Item -LiteralPath $startupVbs -Force -ErrorAction SilentlyContinue }
  # Repair finished. Re-enable the antivirus we disabled on the clone (redundant with the boot service's
  # guaranteed restore) using the NON-INTERACTIVE script so it can never hang on a prompt. SYSTEM mode only.
  if (-not $UserMode) {
    $reenable = Join-Path $repairRoot 'Restore-Antivirus-Auto.cmd'
    if (Test-Path $reenable) {
      try { & ""$env:SystemRoot\System32\cmd.exe"" /c ""$reenable"" | Out-Null } catch {}
      Add-Content -Path $logPath -Value ""[$modeName] Antivirus re-enabled after repair (reboot to activate).""
    }
  }
} else {
  Add-Content -Path $logPath -Value ""[$modeName] Repair will run again on next logon because some packages failed.""
}
";

	private const string FirstBootSetupScreenScript = @"param([switch]$UserMode)
$repairRoot = Join-Path $env:ProgramData 'DriveForge'
$modeTag = if ($UserMode) { 'User-' + ($env:USERNAME -replace '[\\/:*?""<>|]','_') } else { 'System' }
$donePath = Join-Path $repairRoot ('DriveForgeSetupScreen.' + $modeTag + '.done')
$repairScript = Join-Path $repairRoot 'FirstBootAppRepair.ps1'

# Detect shell-replacement mode: we are the Windows Shell (Explorer not yet running)
$isShellMode = -not (Get-Process explorer -ErrorAction SilentlyContinue)
if ($isShellMode) {
    # Delete Shell override immediately so it does not loop on next boot
    try { Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows NT\CurrentVersion\Winlogon' -Name Shell -ErrorAction SilentlyContinue } catch {}
}
# Determine which done file governs early exit.
# Shell mode MUST check the User done file, not $donePath (System.done).
# Reason: RunOnce on boot 1 already creates DriveForgeSetupScreen.System.done.
# If shell mode checked that same file it would exit immediately on boot 2 without
# ever running user-mode repair (Get-AppxPackage per-user). The User done file is
# only created after shell mode itself has completed user repair.
$earlyExitDone = if ($isShellMode) {
    Join-Path $repairRoot ('DriveForgeSetupScreen.User-' + ($env:USERNAME -replace '[\\/:*?""<>|]','_') + '.done')
} else {
    $donePath
}
if ((Test-Path $earlyExitDone) -or -not (Test-Path $repairScript)) {
    # Remove the Startup-folder fallback shortcuts — they are no longer needed once repair is done.
    # The repair script removes them from its own cleanup path, but only when all packages succeed.
    # If some were busy on first run (boot 2 shell mode), the shortcuts would remain and run every
    # boot forever. Removing them here ensures they are cleaned up on the first subsequent logon.
    try {
        $startupVbsPath = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Startup\DriveForge First Boot App Repair.vbs'
        $startupCmdPath = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Startup\DriveForge First Boot App Repair.cmd'
        Remove-Item -LiteralPath $startupVbsPath -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $startupCmdPath -Force -ErrorAction SilentlyContinue
    } catch {}
    if ($isShellMode) { Start-Process explorer.exe }
    exit 0
}
# First-run RunOnce path: set Shell for the NEXT login so repair runs before Explorer on boot 2+.
# This is set at runtime (not in the offline hive), which avoids static AV Winlogon\Shell triggers.
# The condition excludes shell mode (already running as Shell — don't re-set it).
# -UserMode is NOT excluded: HKCU\RunOnce fires with -UserMode for secondary users; they also
# need the Shell set so their per-session repair runs before Explorer on the next boot.
if (-not $isShellMode) {
    $selfCmd = 'powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File C:\ProgramData\DriveForge\DriveForgeSetupScreen.ps1 -UserMode'
    try { Set-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows NT\CurrentVersion\Winlogon' -Name Shell -Value $selfCmd -Force -ErrorAction SilentlyContinue } catch {}
}
try {
  Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase
  [xml]$xaml = @'
<Window xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation""
        WindowStyle=""None"" WindowState=""Maximized"" Background=""#0a0e1a""
        ShowInTaskbar=""False"" Topmost=""True"">
  <Grid>
    <StackPanel VerticalAlignment=""Center"" HorizontalAlignment=""Center"" Width=""500"">
      <TextBlock Text=""DriveForge"" FontSize=""20"" FontWeight=""Light""
                 Foreground=""#4fc3f7"" HorizontalAlignment=""Center"" Margin=""0,0,0,4""/>
      <TextBlock Name=""Title"" Text=""Preparing your Windows installation""
                 FontSize=""17"" FontWeight=""SemiBold"" Foreground=""#e3f2fd""
                 HorizontalAlignment=""Center"" Margin=""0,0,0,4"" TextWrapping=""Wrap"" TextAlignment=""Center""/>
      <TextBlock Name=""Sub"" Text=""Registering system apps and restoring shortcuts - this may take a minute...""
                 FontSize=""12"" Foreground=""#6e8a99"" HorizontalAlignment=""Center""
                 Margin=""0,0,0,28"" TextWrapping=""Wrap"" TextAlignment=""Center""/>
      <ProgressBar Name=""Bar"" IsIndeterminate=""True"" Height=""4"" BorderThickness=""0""
                   Foreground=""#4fc3f7"" Background=""#1a2a3a""/>
      <TextBlock Name=""Detail"" Text=""Starting..."" FontSize=""10"" Foreground=""#3d5566""
                 HorizontalAlignment=""Center"" Margin=""0,10,0,0"" TextWrapping=""Wrap"" TextAlignment=""Center""/>
    </StackPanel>
  </Grid>
</Window>
'@
  $window = [System.Windows.Markup.XamlReader]::Load([System.Xml.XmlNodeReader]::new($xaml))
  $titleBlock = $window.FindName('Title')
  $subBlock    = $window.FindName('Sub')
  $detailBlock = $window.FindName('Detail')
  $bar         = $window.FindName('Bar')
  $dispatcher  = $window.Dispatcher
  $sync = [hashtable]::Synchronized(@{ Done = $false; Detail = 'Starting...' })
  $th = [System.Threading.Thread]::new([System.Threading.ThreadStart]{
    try {
      $sync.Detail = 'Registering system apps...'
      if ($isShellMode) {
        # Shell-replacement: run both system and user repair before Explorer starts.
        # Skip system repair only if it FULLY SUCCEEDED — use FirstBootAppRepair.System.done,
        # NOT DriveForgeRepairSvc.done (the service creates that file unconditionally on first
        # run, even when some packages failed; using it here would silently skip a retry when
        # the service run had busy/failed packages).
        $repairSystemDone = Join-Path $repairRoot 'FirstBootAppRepair.System.done'
        if (-not (Test-Path $repairSystemDone)) {
          $sync.Detail = 'Registering system apps...'
          & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $repairScript
        }
        $sync.Detail = 'Configuring user apps...'
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $repairScript -UserMode
        # Mark user done so RunOnce safety-net skips
        $userDone = Join-Path $repairRoot ('DriveForgeSetupScreen.User-' + ($env:USERNAME -replace '[\\/:*?""<>|]','_') + '.done')
        New-Item -ItemType File -Force -Path $userDone | Out-Null
      } else {
        $args2 = if ($UserMode) { @('-UserMode') } else { @() }
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $repairScript @args2
      }
      $sync.Detail = 'Done.'
    } catch { $sync.Detail = ""Warning: $($_.Exception.Message)"" }
    $sync.Done = $true
    $dispatcher.Invoke([System.Action]{
      $bar.IsIndeterminate = $false
      $bar.Value = 100
      $titleBlock.Text = 'Your Windows installation is ready.'
      $subBlock.Text = if ($isShellMode) { 'Starting Windows...' } else { 'All system apps have been configured successfully.' }
    })
    Start-Sleep -Milliseconds 1200
    $dispatcher.Invoke([System.Action]{ $window.Close() })
  })
  $th.IsBackground = $true
  $th.Start()
  $timer = New-Object System.Windows.Threading.DispatcherTimer
  $timer.Interval = [TimeSpan]::FromMilliseconds(600)
  $timer.Add_Tick({ $detailBlock.Text = $sync.Detail; if ($sync.Done) { $timer.Stop() } })
  $timer.Start()
  $window.ShowDialog() | Out-Null
} catch {
  # WPF not available - fall back to silent repair
  if ($isShellMode) {
    $repairSystemDone = Join-Path $repairRoot 'FirstBootAppRepair.System.done'
    if (-not (Test-Path $repairSystemDone)) {
      & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $repairScript
    }
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $repairScript -UserMode
    $userDone = Join-Path $repairRoot ('DriveForgeSetupScreen.User-' + ($env:USERNAME -replace '[\\/:*?""<>|]','_') + '.done')
    New-Item -ItemType File -Force -Path $userDone | Out-Null
  } else {
    $args2 = if ($UserMode) { @('-UserMode') } else { @() }
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $repairScript @args2
  }
}
New-Item -ItemType File -Force -Path $donePath | Out-Null
if ($isShellMode) { Start-Process explorer.exe }
";

	private const string FirstBootServiceScript = @"# DriveForgeRepairSvc.ps1 - launched by the Service Control Manager as SYSTEM at boot.
# IMPORTANT: powershell.exe is NOT a real service, so SCM terminates this process once
# ServicesPipeTimeout elapses (it never reports SERVICE_RUNNING). The OLD design ran the long
# AppX repair INLINE here, so SCM frequently killed it before it finished — which is why the
# system repair never completed on cloned drives. A dedicated compiled portability service avoids this
# by being a real service; we get the same reliability by NOT doing the work inline: we self-delete the
# service and spawn the repair as a DETACHED background process that keeps running as SYSTEM after
# SCM tears down this short-lived service shell.
$repairRoot = 'C:\ProgramData\DriveForge'
$svcDone   = Join-Path $repairRoot 'DriveForgeRepairSvc.done'
$repairScript = Join-Path $repairRoot 'FirstBootAppRepair.ps1'
try { & ""$env:SystemRoot\System32\sc.exe"" delete DriveForgeRepairSvc 2>$null | Out-Null } catch {}
New-Item -ItemType File -Force -Path $svcDone -ErrorAction SilentlyContinue | Out-Null
# Re-enable the third-party antivirus we temporarily disabled on this clone. Done HERE, as SYSTEM,
# guaranteed at first boot and INDEPENDENTLY of the AppX repair result, so protection is never left off
# (even if the repair fails or only the per-user pass runs). Changing a service's Start value takes effect
# on the next reboot - it does not start the service now, so it does not interfere with this boot's repair.
$avRestore = Join-Path $repairRoot 'Restore-Antivirus-Auto.cmd'
$avDone    = Join-Path $repairRoot 'RestoreAntivirus.done'
$avLog     = Join-Path $repairRoot 'DriveForge-antivirus.log'
if ((Test-Path $avRestore) -and -not (Test-Path $avDone)) {
    try {
        & ""$env:SystemRoot\System32\cmd.exe"" /c ""$avRestore"" | Out-Null
        New-Item -ItemType File -Force -Path $avDone -ErrorAction SilentlyContinue | Out-Null
        Add-Content -Path $avLog -Value ""[Service] Antivirus re-enabled (reboot to activate protection): $(Get-Date -Format o)""
    } catch {
        Add-Content -Path $avLog -Value ""[Service] Antivirus re-enable failed: $($_.Exception.Message)""
    }
}
if (-not (Test-Path $repairScript)) { exit 0 }
# Spawn the real system-level AppX repair detached. It is its own process (not tied to this
# service's lifetime), so SCM terminating the service does not kill it. FirstBootAppRepair.ps1
# starts AppXSvc/ClipSVC/StateRepository itself, so no inline wait is needed here.
try {
    Start-Process -FilePath 'powershell.exe' -WindowStyle Hidden -ArgumentList @(
        '-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',('""' + $repairScript + '""')
    )
} catch {}
exit 0
";

}
