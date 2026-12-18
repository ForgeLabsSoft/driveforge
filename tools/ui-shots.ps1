<#
  UI screenshot worker. Starts DriveForge, opens each page by clicking its sidebar button through UI Automation, and saves
  one PNG per page. Nothing in the app is changed or confirmed: it only clicks navigation buttons (Nav*) and the tool
  buttons listed in $ToolButtons, which select a tool and never start it.

      powershell -ExecutionPolicy Bypass -File tools\ui-shots.ps1 -Exe dist\test23\DriveForge.exe
      powershell -ExecutionPolicy Bypass -File tools\ui-shots.ps1 -Exe dist\test23\DriveForge.exe -Theme light -Lang de -Width 1280 -Height 760

  It starts the exe with __COMPAT_LAYER=RunAsInvoker, so the UAC prompt never appears; the app then runs WITHOUT
  administrator rights (disk operations are not available, the layout is the same). -Theme and -Lang temporarily edit
  %LocalAppData%\DriveForge\ui-settings.ini and put the original back afterwards, also when the script fails.
  Output: <Out>\<theme>-<lang>-<WxH>\<page>.png   (default Out: %TEMP%\df-shots)
#>
param(
    [Parameter(Mandatory = $true)][string]$Exe,
    [string]$Out = (Join-Path $env:TEMP 'df-shots'),
    [ValidateSet('dark', 'light')][string]$Theme = 'dark',
    [string]$Lang = 'en',
    [int]$Width = 1500,
    [int]$Height = 900,
    [ValidateSet('auto', 'printwindow', 'screen')][string]$Method = 'auto',   # auto: screen copy for right-to-left languages
    [string[]]$Pages = @('NavCreate', 'NavClonePortable', 'NavBackup', 'NavRestore', 'NavTools', 'NavRecover', 'NavClean', 'NavMultiBoot')
)
$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path $Exe).Path
$Pages = @($Pages | ForEach-Object { $_ -split ',' } | Where-Object { $_ })   # "-File" passes "A,B" as one string
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
Add-Type @'
using System; using System.Runtime.InteropServices;
public static class DfWin {
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hgt, uint f);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
}
'@
[void][DfWin]::SetProcessDPIAware()

$settings = Join-Path $env:LOCALAPPDATA 'DriveForge\ui-settings.ini'
$backup = $null
if (Test-Path $settings) { $backup = Get-Content $settings -Raw }
function Set-Setting([string]$text, [string]$key, [string]$value) {
    if ($text -match "(?m)^$key=.*$") { return ($text -replace "(?m)^$key=.*$", "$key=$value") }
    return ($text.TrimEnd() + "`r`n$key=$value`r`n")
}

$proc = $null
try {
    New-Item -ItemType Directory -Force (Split-Path $settings) | Out-Null
    $text = if ($backup) { $backup } else { '' }
    $text = Set-Setting $text 'theme' $Theme
    $text = Set-Setting $text 'lang' $Lang
    Set-Content -Path $settings -Value $text -Encoding ASCII

    $env:__COMPAT_LAYER = 'RunAsInvoker'
    $proc = Start-Process -FilePath $Exe -PassThru
    Remove-Item Env:\__COMPAT_LAYER -ErrorAction SilentlyContinue

    $hwnd = [IntPtr]::Zero
    for ($i = 0; $i -lt 60 -and $hwnd -eq [IntPtr]::Zero; $i++) {
        Start-Sleep -Milliseconds 500
        $proc.Refresh()
        if ($proc.HasExited) { throw "DriveForge exited during start-up (exit code $($proc.ExitCode))." }
        $hwnd = $proc.MainWindowHandle
    }
    if ($hwnd -eq [IntPtr]::Zero) { throw 'The DriveForge window did not appear within 30 s.' }
    [void][DfWin]::ShowWindow($hwnd, 9)                                   # restore if maximised
    [void][DfWin]::SetWindowPos($hwnd, [IntPtr]::Zero, 40, 20, $Width, $Height, 0x0044)  # NOZORDER | SHOWWINDOW
    Start-Sleep -Seconds 4                                                 # first disk query

    $root = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
    $dir = Join-Path $Out ("{0}-{1}-{2}x{3}" -f $Theme, $Lang, $Width, $Height)
    New-Item -ItemType Directory -Force $dir | Out-Null

    function Find-Id([string]$id) {
        $c = New-Object System.Windows.Automation.PropertyCondition ([System.Windows.Automation.AutomationElement]::AutomationIdProperty), $id
        return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $c)
    }
    function Save-Shot([string]$name) {
        $r = New-Object DfWin+RECT
        [void][DfWin]::GetWindowRect($hwnd, [ref]$r)
        $w = $r.R - $r.L; $h = $r.B - $r.T
        $bmp = New-Object System.Drawing.Bitmap $w, $h
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        # PrintWindow draws right-to-left text mirrored, so those languages are copied from the screen instead
        # (the window must then be in front and not covered).
        $useScreen = ($Method -eq 'screen') -or ($Method -eq 'auto' -and $Lang -in @('ar', 'he', 'fa', 'ur'))
        if ($useScreen) {
            [void][DfWin]::SetForegroundWindow($hwnd); Start-Sleep -Milliseconds 300
            $g.CopyFromScreen($r.L, $r.T, 0, 0, $bmp.Size)
        } else {
            $dc = $g.GetHdc()
            [void][DfWin]::PrintWindow($hwnd, $dc, 2)                      # PW_RENDERFULLCONTENT
            $g.ReleaseHdc($dc)
        }
        $g.Dispose()
        $file = Join-Path $dir "$name.png"
        $bmp.Save($file, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
        Write-Output $file
    }

    Save-Shot '00-start'
    foreach ($id in $Pages) {
        $el = Find-Id $id
        if ($null -eq $el) { Write-Warning "$id not found"; continue }
        ($el.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke()
        Start-Sleep -Milliseconds 1800
        Save-Shot $id
    }
}
finally {
    if ($proc -and -not $proc.HasExited) {
        [void]$proc.CloseMainWindow(); Start-Sleep -Milliseconds 800
        if (-not $proc.HasExited) { $proc.Kill() }
    }
    if ($null -ne $backup) { Set-Content -Path $settings -Value $backup -Encoding ASCII -NoNewline }
    elseif (Test-Path $settings) { Remove-Item $settings -ErrorAction SilentlyContinue }
}
