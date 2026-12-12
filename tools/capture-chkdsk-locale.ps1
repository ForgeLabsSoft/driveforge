# Captures what chkdsk prints on THIS Windows, so a localized install can be added to ChkdskVerdictTests.
# Read-only: it runs `chkdsk X: /scan` (online, no repair) on the drive letter you give, once on the volume as it is.
# Run from an elevated PowerShell:   powershell -ExecutionPolicy Bypass -File .\capture-chkdsk-locale.ps1 -Drive E
# Then send chkdsk-capture.txt to the maintainers (or open an issue and paste it). It contains the Windows display
# language, the exit code and chkdsk's own text - no file names, unless chkdsk itself prints some for your volume.
param([Parameter(Mandatory)][ValidatePattern('^[A-Za-z]$')][string]$Drive)
$ErrorActionPreference = 'Stop'
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run from an elevated PowerShell.' }
$out = Join-Path $PSScriptRoot 'chkdsk-capture.txt'
$text = & chkdsk.exe ("{0}:" -f $Drive) /scan | Out-String
$code = $LASTEXITCODE
@(
  "Captured " + (Get-Date -Format 'yyyy-MM-dd HH:mm'),
  "Windows UI language: " + (Get-UICulture).Name + "   OS: " + [Environment]::OSVersion.VersionString,
  "Command: chkdsk $($Drive): /scan",
  "Exit code: $code",
  "----- output -----",
  $text
) | Set-Content -Path $out -Encoding UTF8
Write-Host "Wrote $out (exit code $code)."
