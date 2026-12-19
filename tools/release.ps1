# One place that knows every file a DriveForge release touches, so a version is never bumped in four places by hand.
#
#   .\tools\release.ps1 prepare 4.6.0                 # before tagging: AssemblyInfo + CHANGELOG
#   .\tools\release.ps1 packaging 4.6.0 -ExePath .\DriveForge.exe   # after the release exists: winget + Scoop
#   .\tools\release.ps1 packaging 4.6.0 -Sha256 <64 hex chars>
#   .\tools\release.ps1 check 4.6.0                   # read-only: where is this release, and is anything inconsistent
#
# Add -DryRun to prepare or packaging to print what would change and write nothing.
#
# check     - changes nothing, ever. For the given version it reports each step as done, still to do, or WRONG: the three
#             AssemblyInfo strings, the CHANGELOG heading, the four packaging manifests, the git tree and the tag. It exits
#             non-zero only for WRONG (an inconsistency), never for a step that simply has not happened yet, so it is safe
#             to run at any point and before every step as a rehearsal.
# prepare   - refuses unless the git tree is clean and the version is newer than the current one; sets the three
#             version strings in Properties\AssemblyInfo.cs (CI checks them against the tag) and turns the
#             "## Unreleased" heading of CHANGELOG.md into "## v<version> - <date>" (CI takes the release notes
#             from that section).
# packaging - the SHA-256 only exists once CI has built the release exe, so this is a second step. It updates the
#             Scoop manifest and the three winget manifests (version, url, hash, date, release-notes url). The winget
#             ReleaseNotes text itself is prose and is left for you to write.
#
# Neither mode commits, tags or pushes. Read git diff, then do those yourself.

param(
    [Parameter(Mandatory, Position = 0)][ValidateSet('prepare', 'packaging', 'check')][string]$Mode,
    [Parameter(Mandatory, Position = 1)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [string]$Date = (Get-Date -Format 'yyyy-MM-dd'),
    [string]$ExePath,
    [ValidatePattern('^[0-9a-fA-F]{64}$')][string]$Sha256,
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if ($Date -notmatch '^\d{4}-\d{2}-\d{2}$') { throw "Date must be YYYY-MM-DD, got '$Date'." }

# Read and write a file keeping its encoding (BOM or not) and its line endings exactly.
function Read-Text([string]$path) {
    $bytes = [IO.File]::ReadAllBytes($path)
    $bom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF
    [pscustomobject]@{ Path = $path; Bom = $bom; Text = (New-Object Text.UTF8Encoding($bom)).GetString($bytes, $(if ($bom) { 3 } else { 0 }), $bytes.Length - $(if ($bom) { 3 } else { 0 })) }
}
# Nothing is written until every replacement in the run has succeeded, so a failure halfway leaves no half-bumped tree.
$pending = New-Object System.Collections.Generic.List[object]
function Save-Text($file, [string]$newText) {
    if ($newText -ceq $file.Text) { Write-Host ("  unchanged  " + (Resolve-Path -Relative $file.Path)); return }
    $pending.Add([pscustomobject]@{ File = $file; Text = $newText })
}
function Write-Pending {
    foreach ($p in $pending) {
        Write-Host ("  " + $(if ($DryRun) { 'would change' } else { 'changed     ' }) + " " + (Resolve-Path -Relative $p.File.Path))
        if (-not $DryRun) { [IO.File]::WriteAllText($p.File.Path, $p.Text, (New-Object Text.UTF8Encoding($p.File.Bom))) }
    }
}
# Replace exactly one match, or fail loudly: a pattern that matches nothing means the file changed shape.
function Replace-One([string]$text, [string]$pattern, [string]$replacement, [string]$what) {
    $m = [regex]::Matches($text, $pattern)
    if ($m.Count -ne 1) { throw "Expected exactly one $what, found $($m.Count). The file's shape changed; update tools\release.ps1." }
    [regex]::Replace($text, $pattern, $replacement)
}

Push-Location $root
try {
    $assemblyInfo = Join-Path $root 'Properties\AssemblyInfo.cs'
    $changelog = Join-Path $root 'CHANGELOG.md'
    $current = [regex]::Match((Get-Content $assemblyInfo -Raw), 'AssemblyInformationalVersion\("([^"]+)"\)').Groups[1].Value

    if ($Mode -eq 'check') {
        $wrong = 0
        function Report([string]$state, [string]$what, [string]$detail = '') {
            if ($state -eq 'WRONG') { $script:wrong++ }
            Write-Host ('  {0,-6} {1}{2}' -f $state, $what, $(if ($detail) { "  ($detail)" } else { '' }))
        }
        Write-Host "Checking release $Version (the code is at $current). Nothing is changed."

        # AssemblyInfo: three strings that must agree with each other, and with the version once it is prepared.
        $aiText = Get-Content $assemblyInfo -Raw
        $asm  = [regex]::Match($aiText, 'AssemblyVersion\("([^"]+)"\)').Groups[1].Value
        $file = [regex]::Match($aiText, 'AssemblyFileVersion\("([^"]+)"\)').Groups[1].Value
        $infoV = $current
        if ($asm -ne "$infoV.0" -or $file -ne "$infoV.0") { Report 'WRONG' 'AssemblyInfo' "AssemblyVersion $asm, AssemblyFileVersion $file and AssemblyInformationalVersion $infoV do not agree" }
        elseif ($infoV -eq $Version) { Report 'done' 'AssemblyInfo is at the version' $Version }
        elseif ([version]$Version -gt [version]$infoV) { Report 'todo' 'AssemblyInfo still at the old version' "$infoV; run prepare" }
        else { Report 'WRONG' 'AssemblyInfo is NEWER than the requested version' "$infoV > $Version" }

        # CHANGELOG: "Unreleased" until prepare, "v<version> - date" after; after a release a new "Unreleased" collects later work.
        $clText = Get-Content $changelog -Raw
        $hasUnreleased = $clText -match '(?m)^## Unreleased[ \t]*\r?$'
        $hasSection = $clText -match "(?m)^## v$([regex]::Escape($Version)) "
        # A section for the version AND an "Unreleased" heading is normal: the version is out and later work is collecting.
        if ($hasSection) { Report 'done' 'CHANGELOG has the section for the version' $(if ($hasUnreleased) { 'later work is under "## Unreleased"' }) }
        elseif ($hasUnreleased) { Report 'todo' 'CHANGELOG still says "## Unreleased"' 'prepare turns it into the version heading' }
        else { Report 'WRONG' 'CHANGELOG has neither "## Unreleased" nor a section for this version' }

        # Packaging: all four manifests move together; a mix of versions is a half-finished packaging step.
        $scoopV = [regex]::Match((Get-Content (Join-Path $root 'packaging\scoop\driveforge.json') -Raw), '"version":\s*"([^"]+)"').Groups[1].Value
        $wingetV = foreach ($name in 'ForgeLabsSoft.DriveForge.yaml', 'ForgeLabsSoft.DriveForge.installer.yaml', 'ForgeLabsSoft.DriveForge.locale.en-US.yaml') {
            [regex]::Match((Get-Content (Join-Path $root "packaging\winget\manifests\$name") -Raw), '(?m)^PackageVersion:\s*(\S+)').Groups[1].Value
        }
        $all = @($scoopV) + @($wingetV)
        if (($all | Select-Object -Unique).Count -ne 1) { Report 'WRONG' 'packaging manifests carry different versions' ($all -join ', ') }
        elseif ($all[0] -eq $Version) { Report 'done' 'packaging manifests are at the version' }
        else { Report 'todo' 'packaging manifests still at the old version' "$($all[0]); run packaging once the release exe exists" }

        # Git: a tag that exists must point somewhere sensible; an uncommitted tree means the release diff is not clean.
        $dirtyNow = git status --porcelain
        if ($dirtyNow) { Report 'todo' 'the git tree has uncommitted changes' "$(@($dirtyNow).Count) file(s); prepare refuses until it is clean" }
        else { Report 'done' 'the git tree is clean' }
        $tag = git tag --list "v$Version"
        if ($tag) { Report 'done' "tag v$Version exists" } else { Report 'todo' "tag v$Version does not exist yet" 'create it only after the merge' }

        Write-Host ''
        if ($wrong) { Write-Host "$wrong inconsistency(ies) found. Fix them before the next step." -ForegroundColor Red; exit 1 }
        Write-Host 'No inconsistency. "todo" lines are steps that have not happened yet.' -ForegroundColor Green
    }
    elseif ($Mode -eq 'prepare') {
        if ([version]$Version -le [version]$current) { throw "Version $Version is not newer than the current $current." }
        $dirty = git status --porcelain
        if ($dirty) { throw "The git tree is not clean:`n$($dirty -join "`n")`nCommit or stash first, so the release diff holds only the release." }

        Write-Host "Preparing $Version (current $current), dated $Date"
        $ai = Read-Text $assemblyInfo
        $t = $ai.Text
        $t = Replace-One $t 'AssemblyVersion\("[^"]+"\)'              "AssemblyVersion(`"$Version.0`")"              'AssemblyVersion'
        $t = Replace-One $t 'AssemblyFileVersion\("[^"]+"\)'          "AssemblyFileVersion(`"$Version.0`")"          'AssemblyFileVersion'
        $t = Replace-One $t 'AssemblyInformationalVersion\("[^"]+"\)' "AssemblyInformationalVersion(`"$Version`")"    'AssemblyInformationalVersion'
        Save-Text $ai $t

        $cl = Read-Text $changelog
        if ($cl.Text -match "(?m)^## v$([regex]::Escape($Version)) ") { throw "CHANGELOG.md already has a section for v$Version." }
        $heading = [char]0x2014   # the em dash the existing headings use
        $t = Replace-One $cl.Text '(?m)^## Unreleased[ \t]*(?=\r?$)' "## v$Version $heading $Date" 'the "## Unreleased" heading'
        Save-Text $cl $t

        Write-Pending
        Write-Host ''
        Write-Host 'Next: run the tests, read git diff, commit, open the pull request, merge, then tag:'
        Write-Host "  git tag v$Version ; git push origin v$Version     (CI builds the release and checks the tag against AssemblyInfo)"
        Write-Host "Then, with the released exe:  .\tools\release.ps1 packaging $Version -ExePath <DriveForge.exe>"
    }
    else {
        if ($ExePath -and $Sha256) { throw 'Give -ExePath or -Sha256, not both.' }
        if ($ExePath) { $Sha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $ExePath).Hash }
        if (-not $Sha256) { throw 'Packaging needs the released exe: pass -ExePath <file> or -Sha256 <hash>.' }
        $lower = $Sha256.ToLowerInvariant(); $upper = $Sha256.ToUpperInvariant()
        $url = "https://github.com/ForgeLabsSoft/driveforge/releases/download/v$Version/DriveForge.exe"
        Write-Host "Packaging $Version  sha256 $lower"

        $scoop = Read-Text (Join-Path $root 'packaging\scoop\driveforge.json')
        $t = Replace-One $scoop.Text '(?m)^(\s*)"version":\s*"[^"]+"' "`$1`"version`": `"$Version`"" 'Scoop version'
        $t = Replace-One $t '(?m)^(\s*)"url":\s*"https://github\.com/ForgeLabsSoft/driveforge/releases/download/v\d+\.\d+\.\d+/DriveForge\.exe"' "`$1`"url`": `"$url`"" 'Scoop url'
        $t = Replace-One $t '(?m)^(\s*)"hash":\s*"[0-9a-f]{64}"' "`$1`"hash`": `"$lower`"" 'Scoop hash'
        Save-Text $scoop $t

        $wd = Join-Path $root 'packaging\winget\manifests'
        foreach ($name in 'ForgeLabsSoft.DriveForge.yaml', 'ForgeLabsSoft.DriveForge.installer.yaml', 'ForgeLabsSoft.DriveForge.locale.en-US.yaml') {
            $f = Read-Text (Join-Path $wd $name)
            $t = Replace-One $f.Text '(?m)^PackageVersion:\s*\S+' "PackageVersion: $Version" "PackageVersion in $name"
            if ($name -like '*installer*') {
                $t = Replace-One $t '(?m)^(\s*)InstallerUrl:\s*\S+'    "`$1InstallerUrl: $url"        'InstallerUrl'
                $t = Replace-One $t '(?m)^(\s*)InstallerSha256:\s*\S+' "`$1InstallerSha256: $upper"    'InstallerSha256'
                $t = Replace-One $t '(?m)^ReleaseDate:\s*\S+'          "ReleaseDate: $Date"           'ReleaseDate'
            }
            if ($name -like '*locale*') {
                $t = Replace-One $t '(?m)^ReleaseNotesUrl:\s*\S+' "ReleaseNotesUrl: https://github.com/ForgeLabsSoft/driveforge/releases/tag/v$Version" 'ReleaseNotesUrl'
            }
            Save-Text $f $t
        }
        Write-Pending
        Write-Host ''
        Write-Host 'Left for you: ReleaseNotes in ForgeLabsSoft.DriveForge.locale.en-US.yaml (prose), then the winget-pkgs pull request.'
        Write-Host 'Run "winget validate packaging\winget\manifests" before submitting.'
    }
}
finally { Pop-Location }
