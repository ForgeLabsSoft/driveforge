<#
  Elevated check worker. Read-only, except engine-tests, which creates, formats and deletes its own virtual disks
  in %TEMP% and runs the test assembly already built in this repository. Start it from an Administrator PowerShell:
      powershell -ExecutionPolicy Bypass -File tools\admin-worker.ps1
  It watches %USERPROFILE%\Desktop\df-worker\jobs for files named <anything>.job whose first line is a job
  name from the fixed list below (plus at most one argument), runs it and writes results\<same name>.txt.
  It NEVER runs a command taken from a job file: unknown jobs and arguments that fail validation are refused.
  Stop it with Ctrl+C, or by creating the file df-worker\stop.
#>
$ErrorActionPreference = 'Continue'
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host 'Run this from an Administrator PowerShell.'; exit 1
}
$root = Join-Path $env:USERPROFILE 'Desktop\df-worker'
$jobs = Join-Path $root 'jobs'; $res = Join-Path $root 'results'
New-Item -ItemType Directory -Force $jobs, $res | Out-Null
Remove-Item (Join-Path $root 'stop') -ErrorAction SilentlyContinue
$exe = Join-Path (Split-Path $PSScriptRoot -Parent) 'bin\Release\net10.0-windows\DriveForge.exe'

function Invoke-Cli([string[]]$a) {
    $o = (& $exe @a 2>&1 | Out-String)
    "=== DriveForge $($a -join ' ')  -> exit $LASTEXITCODE`r`n$o"
}

function Job-CliSuite {
    $tmp = Join-Path $root 'cli-tmp'; New-Item -ItemType Directory -Force $tmp | Out-Null
    $sets = @(
        @('version'), @('help'), @('list-disks'), @('list-disks','--json'), @('list-disks','--csv'),
        @('health'), @('health','--json'), @('health','--smart'), @('health','--smart','--json'),
        @('health','--disk','2'), @('health','--disk','99'), @('health','--nope'), @('list-disks','--out'),
        @('health','--smart','--html','--out',(Join-Path $tmp 'rep.html')),
        @('list-disks','--csv','--out',(Join-Path $tmp 'disks.csv')),
        @('list-disks','--csv','--out',(Join-Path $tmp 'no-such-folder\x.csv'))
    )
    foreach ($s in $sets) { Invoke-Cli $s }
    Get-ChildItem $tmp -File | ForEach-Object { "file written: $($_.Name) $($_.Length) bytes" }
}

function Job-DiskInfo {
    Get-Disk | Select-Object Number, FriendlyName, Size, OperationalStatus, PartitionStyle | Format-Table -Auto | Out-String
    Get-Partition | Select-Object DiskNumber, PartitionNumber, DriveLetter, Size, Type | Format-Table -Auto | Out-String
    Get-Volume | Where-Object DriveLetter | Select-Object DriveLetter, FileSystem, FileSystemLabel, @{n='GB';e={[math]::Round($_.Size/1GB,1)}} | Format-Table -Auto | Out-String
}

function Job-CheckBoot([string]$letter) {
    $paths = "bootmgr","Boot\BCD","EFI\Boot\bootx64.efi","EFI\Microsoft\Boot\BCD","Windows\System32\winload.exe","Windows\System32\winload.efi","Windows\System32\config\SYSTEM","Windows\System32\config\SOFTWARE","Windows\explorer.exe","Windows\System32\ntoskrnl.exe"
    foreach ($p in $paths) { '{0,-6} {1}:\{2}' -f (Test-Path -LiteralPath "${letter}:\$p"), $letter, $p }
    $k = "${letter}:\Windows\System32\ntoskrnl.exe"
    if (Test-Path -LiteralPath $k) { "ntoskrnl version: " + (Get-Item -LiteralPath $k).VersionInfo.FileVersion }
}

function Job-ChkdskScan([string]$letter) {
    # Online scan only (/scan): reads, never repairs. Refused for the system drive.
    if ($letter -eq $env:SystemDrive.Substring(0,1)) { return 'refused: not scanning the system drive here' }
    $t = (& chkdsk.exe "${letter}:" /scan 2>&1 | Out-String)
    "Windows UI language: $((Get-UICulture).Name)`r`nchkdsk ${letter}: /scan -> exit $LASTEXITCODE`r`n$t"
}

function Job-EngineTests {
    # The test assembly must already be built. Only virtual disks created by the tests are written to.
    $proj = Join-Path (Split-Path $PSScriptRoot -Parent) 'tests\DriveForge.Tests\DriveForge.Tests.csproj'
    $env:DF_ADMIN_TESTS = '1'
    try {
        $t = (& dotnet test $proj -c Release --no-build --filter FullyQualifiedName~ElevatedDiskTests --logger 'console;verbosity=detailed' 2>&1 | Out-String)
        "exit $LASTEXITCODE`r`n$t"
    } finally { Remove-Item Env:DF_ADMIN_TESTS }
}

function Job-SanPolicy {
    (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Services\partmgr\Parameters' -Name SanPolicy -ErrorAction SilentlyContinue | Out-String)
    (& bcdedit /enum '{current}' 2>&1 | Out-String)
}

Write-Host "DriveForge admin worker ready. Jobs folder: $jobs"
Write-Host 'Jobs: cli-suite | disk-info | check-boot <letter> | san-policy | engine-tests.   Ctrl+C or a file named "stop" ends it.'
while (-not (Test-Path (Join-Path $root 'stop'))) {
    foreach ($f in Get-ChildItem $jobs -Filter *.job -File -ErrorAction SilentlyContinue) {
        $lines = @(Get-Content -LiteralPath $f.FullName -ErrorAction SilentlyContinue | Where-Object { $_.Trim() })
        $name = if ($lines.Count -gt 0) { $lines[0].Trim() } else { '' }
        $arg  = if ($lines.Count -gt 1) { $lines[1].Trim() } else { '' }
        $out  = Join-Path $res ([IO.Path]::GetFileNameWithoutExtension($f.Name) + '.txt')
        Remove-Item -LiteralPath $f.FullName -Force
        Write-Host "[$(Get-Date -Format HH:mm:ss)] job: $name $arg"
        try {
            $text = switch ($name) {
                'cli-suite'  { Job-CliSuite }
                'disk-info'  { Job-DiskInfo }
                'san-policy' { Job-SanPolicy }
                'engine-tests' { Job-EngineTests }
                'chkdsk-scan' { if ($arg -match '^[A-Za-z]$') { Job-ChkdskScan $arg.ToUpper() } else { 'refused: argument must be one drive letter' } }
                'check-boot' { if ($arg -match '^[A-Za-z]$') { Job-CheckBoot $arg.ToUpper() } else { 'refused: argument must be one drive letter' } }
                default      { "refused: unknown job '$name'" }
            }
        } catch { $text = "job failed: $($_.Exception.Message)" }
        ($text | Out-String) | Set-Content -LiteralPath $out -Encoding UTF8
        Write-Host "  -> $out"
    }
    Start-Sleep -Milliseconds 700
}
Write-Host 'stopped.'
