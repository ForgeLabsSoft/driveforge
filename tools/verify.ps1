<#
.SYNOPSIS
  The one way to run DriveForge's tests, locally and in CI.

.DESCRIPTION
  A bare `dotnet test` at the repository root has no solution file to find: it runs ZERO tests and exits 0, which
  looks exactly like a pass. This script runs the test project explicitly, then reads the result file it just wrote
  and fails if no test actually ran - so a green result here means tests ran and passed.

  Usage:   .\tools\verify.ps1            (Release, the default)
           .\tools\verify.ps1 -Configuration Debug

  Exit code: 0 only when at least one test ran and none failed; otherwise non-zero.
#>
param(
    [string] $Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'

# Relative to the script, not to wherever it was started from.
$root    = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'tests/DriveForge.Tests/DriveForge.Tests.csproj'
$results = Join-Path $root 'TestResults'
$trx     = Join-Path $results 'test-results.trx'

if (-not (Test-Path -LiteralPath $project)) { throw "Test project not found: $project" }

# A result file left by an earlier run must not be mistaken for this run's.
if (Test-Path -LiteralPath $trx) { Remove-Item -LiteralPath $trx -Force }

& dotnet test $project -c $Configuration --logger 'trx;LogFileName=test-results.trx' --results-directory $results
$code = $LASTEXITCODE
if ($code -ne 0) {
    Write-Host "verify: dotnet test failed with exit code $code" -ForegroundColor Red
    exit $code
}

if (-not (Test-Path -LiteralPath $trx)) {
    Write-Host 'verify: dotnet test exited 0 but wrote no result file - no tests ran.' -ForegroundColor Red
    exit 1
}

[xml] $doc = Get-Content -LiteralPath $trx -Raw
$counters = $doc.TestRun.ResultSummary.Counters
$executed = [int] $counters.executed
$passed   = [int] $counters.passed
$failed   = [int] $counters.failed

if ($executed -le 0) {
    Write-Host 'verify: zero tests were executed. A pass with no tests is not a pass.' -ForegroundColor Red
    exit 1
}
if ($failed -gt 0 -or $passed -ne $executed) {
    Write-Host "verify: $failed failed, $passed passed of $executed executed." -ForegroundColor Red
    exit 1
}

Write-Host "verify: $passed of $executed tests passed." -ForegroundColor Green
exit 0
