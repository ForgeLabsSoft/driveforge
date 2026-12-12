# Manual check of the diskpart scripts in DriveForge\DiskpartScript.cs against ONE disposable disk.
# Run from an elevated PowerShell:
#   powershell -ExecutionPolicy Bypass -File .\test-diskpart-scripts.ps1
#
# It ERASES the disk named below. It refuses to start unless that disk is the expected USB drive, is not the
# system/boot disk, holds no user files, and you type the confirmation phrase.
# Each step runs the exact script text the app sends (the same strings DiskpartScriptTests pins), then checks the
# result with Get-Disk / Get-Partition / Get-Volume, which are not translated, instead of reading diskpart's output.
# A log is written next to this file: diskpart-test-log.txt

$ErrorActionPreference = 'Stop'
$DiskNumber   = 2
$ExpectedName = 'SSK*'
$ExpectedGB   = 238.47
$log = Join-Path $PSScriptRoot 'diskpart-test-log.txt'
Set-Content -Path $log -Value ("DriveForge diskpart script check  " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding ASCII
function Log([string]$m) { Write-Host $m; Add-Content -Path $log -Value $m -Encoding ASCII }

if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this from an elevated (Administrator) PowerShell.'
}

# ---- guards: refuse anything that is not the expected disposable disk ----
$d = Get-Disk -Number $DiskNumber
Log ("Target: disk {0}  {1}  {2}  {3:N2} GB  {4}" -f $d.Number, $d.FriendlyName, $d.BusType, ($d.Size/1GB), $d.PartitionStyle)
if ($d.IsSystem -or $d.IsBoot)               { throw 'Refusing: this is the system/boot disk.' }
if ($d.BusType -ne 'USB')                    { throw "Refusing: bus type is $($d.BusType), expected USB." }
if ($d.FriendlyName -notlike $ExpectedName)  { throw "Refusing: name '$($d.FriendlyName)' does not match '$ExpectedName'." }
if ([math]::Abs($d.Size/1GB - $ExpectedGB) -gt 1) { throw 'Refusing: size is not the expected 238 GB.' }
foreach ($p in @(Get-Partition -DiskNumber $DiskNumber -ErrorAction SilentlyContinue)) {
    if ($p.DriveLetter) {
        $items = @(Get-ChildItem -LiteralPath ("{0}:\" -f $p.DriveLetter) -Force -ErrorAction SilentlyContinue | Where-Object { $_.Name -ne 'System Volume Information' })
        if ($items.Count -gt 0) { throw "Refusing: $($p.DriveLetter): holds files ($($items[0].Name) ...)." }
    }
}
Write-Host ''
Write-Host "This will ERASE disk $DiskNumber ($($d.FriendlyName)) several times and leave it with one empty NTFS partition." -ForegroundColor Yellow
if ((Read-Host "Type ERASE-DISK-$DiskNumber to continue") -ne "ERASE-DISK-$DiskNumber") { Log 'Cancelled.'; exit 2 }

# ---- helpers ----
$results = New-Object System.Collections.Generic.List[object]
function Invoke-Diskpart([string]$script) {
    $f = Join-Path $env:TEMP ("df-dptest-{0}.txt" -f [guid]::NewGuid().ToString('N'))
    try {
        [IO.File]::WriteAllText($f, $script, [Text.Encoding]::ASCII)
        $out = & diskpart.exe /s $f 2>&1 | Out-String
        $code = $LASTEXITCODE
    } finally { Remove-Item $f -Force -ErrorAction SilentlyContinue }
    Add-Content -Path $log -Value ("--- diskpart exit {0}`r`n{1}" -f $code, $out.Trim()) -Encoding ASCII
    return $code
}
function Wait-For([scriptblock]$cond, [int]$seconds = 20) {
    $end = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $end) { try { if (& $cond) { return $true } } catch { } ; Start-Sleep -Milliseconds 500 }
    return $false
}
function Step([string]$name, [string]$script, [scriptblock]$check) {
    Update-HostStorageCache
    $code = Invoke-Diskpart $script
    $ok = ($code -eq 0) -and (Wait-For $check)
    $results.Add([pscustomobject]@{ Step = $name; DiskpartExit = $code; Verified = $ok })
    Log ("{0,-34} diskpart exit {1}   verified: {2}" -f $name, $code, $(if ($ok) { 'PASS' } else { 'FAIL' }))
    if (-not $ok) { Log "Stopping at the first failure so the disk is left as it is."; Write-Host ''; $results | Format-Table -AutoSize | Out-String | Write-Host; exit 1 }
}
function Part1 { Get-Partition -DiskNumber $DiskNumber -PartitionNumber 1 }
function Vol1  { Part1 | Get-Volume }
$nl = "`r`n"

# ---- the scripts: identical text to DiskpartScript.cs ----
Step 'OfflineDisk' ("select disk $DiskNumber${nl}offline disk${nl}exit${nl}") { (Get-Disk -Number $DiskNumber).IsOffline }
Step 'OnlineDisk' ("select disk $DiskNumber${nl}online disk${nl}attributes disk clear readonly${nl}exit${nl}") { $x = Get-Disk -Number $DiskNumber; (-not $x.IsOffline) -and (-not $x.IsReadOnly) }
Step 'CleanDisk' ("select disk $DiskNumber${nl}clean${nl}exit${nl}") { @(Get-Partition -DiskNumber $DiskNumber -ErrorAction SilentlyContinue).Count -eq 0 }
Step 'CreateAndFormatPrimary (ntfs, size)' ("select disk $DiskNumber${nl}create partition primary size=2048${nl}format fs=ntfs quick label=DFTEST${nl}assign${nl}exit${nl}") { $v = Vol1; $v.FileSystem -eq 'NTFS' -and $v.FileSystemLabel -eq 'DFTEST' -and $v.DriveLetter }
Step 'SetFirstPartitionActive' ("select disk $DiskNumber${nl}select partition 1${nl}active${nl}exit${nl}") { (Part1).IsActive }
$letter = (Vol1).DriveLetter
# Delete volume. The app tries Remove-Partition first and keeps `delete volume override` only as a fallback, because
# diskpart is known to refuse it with 0x80070002 on some disks (see MainWindow.Partitions.cs). So: run the diskpart
# script and record the result as INFO, then delete the way the app does if diskpart did not.
Update-HostStorageCache
$dpCode = Invoke-Diskpart ("select volume $letter${nl}delete volume override${nl}exit${nl}")
$gone = Wait-For { @(Get-Partition -DiskNumber $DiskNumber -ErrorAction SilentlyContinue).Count -eq 0 } 8
Log ("{0,-34} diskpart exit {1}   {2}" -f "DeleteVolumeOverride ($letter)", $dpCode, $(if ($gone) { 'INFO: diskpart deleted the volume' } else { 'INFO: diskpart refused (known; the app falls back to Remove-Partition)' }))
if (-not $gone) {
    Remove-Partition -DriveLetter $letter -Confirm:$false
    $gone = Wait-For { @(Get-Partition -DiskNumber $DiskNumber -ErrorAction SilentlyContinue).Count -eq 0 }
    $results.Add([pscustomobject]@{ Step = "Remove-Partition fallback ($letter)"; DiskpartExit = 'n/a'; Verified = $gone })
    Log ("{0,-34} verified: {1}" -f "Remove-Partition fallback ($letter)", $(if ($gone) { 'PASS' } else { 'FAIL' }))
    if (-not $gone) { exit 1 }
}
Step 'CreateAndFormatPrimary (fat32)' ("select disk $DiskNumber${nl}create partition primary size=2048${nl}format fs=fat32 quick label=DFTEST2${nl}assign${nl}exit${nl}") { $v = Vol1; $v.FileSystem -eq 'FAT32' -and $v.FileSystemLabel -eq 'DFTEST2' }
Step 'FormatPartition (ntfs)' ("select disk $DiskNumber${nl}select partition 1${nl}format fs=ntfs quick label=DFTEST3${nl}assign${nl}exit${nl}") { $v = Vol1; $v.FileSystem -eq 'NTFS' -and $v.FileSystemLabel -eq 'DFTEST3' }
Step 'Rescan' ("rescan${nl}exit${nl}") { $true }
# put the disk back to one empty NTFS partition, as it was
Step 'CleanDisk (restore)' ("select disk $DiskNumber${nl}clean${nl}exit${nl}") { @(Get-Partition -DiskNumber $DiskNumber -ErrorAction SilentlyContinue).Count -eq 0 }
Step 'CreateAndFormatPrimary (restore)' ("select disk $DiskNumber${nl}create partition primary${nl}format fs=ntfs quick label=" + [char]34 + "New Volume" + [char]34 + "${nl}assign${nl}exit${nl}") { $v = Vol1; $v.FileSystem -eq 'NTFS' -and $v.DriveLetter }

Write-Host ''
$results | Format-Table -AutoSize | Out-String | Write-Host
$failed = @($results | Where-Object { -not $_.Verified }).Count
Log ("Done. {0} of {1} steps passed. Log: {2}" -f ($results.Count - $failed), $results.Count, $log)
exit $(if ($failed -eq 0) { 0 } else { 1 })
