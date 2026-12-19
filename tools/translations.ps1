# Helper for the 17 translation files in DriveForge\Strings\UiStrings.<code>.cs.
#
#   .\tools\translations.ps1 missing                 # keys English has that a language lacks, and the reverse
#   .\tools\translations.ps1 todo [-Lang ro] [-Markdown]   # values identical to English: possibly untranslated (-Markdown: a table for a CI summary)
#   .\tools\translations.ps1 add -Key MyNewKey -Text 'Your English text' [-Translation ro='Textul tau', de='Dein Text']
#
# `add` writes the key into ALL 17 files in one go. Languages you give with -Translation get that text; every other
# language gets the English text as a placeholder and is listed at the end, so nothing is silently half-added.
# A placeholder passes the tests (a key exists in every language), which is exactly why `todo` exists: run it before
# a release to see what is still English. Placeholders are not marked in the files; `todo` is the way to find them.
#
# `add` refuses a key that already exists, and uses C# escapes (\\ \" \n) for you. {0}-style placeholders must be the
# same in every language: the tests check it. Add -DryRun to see the files it would touch without writing.
#
# Nothing here commits. Run the tests afterwards (LocalizationTests checks keys, placeholders and alphabets).

param(
    [Parameter(Mandatory, Position = 0)][ValidateSet('missing', 'todo', 'add')][string]$Mode,
    [string]$Lang,
    [string]$Key,
    [string]$Text,
    [string[]]$Translation = @(),
    [switch]$DryRun,
    [switch]$Markdown,
    [string]$Root
)
$ErrorActionPreference = 'Stop'
if (-not $Root) { $Root = Split-Path -Parent $PSScriptRoot }   # computed here: $PSScriptRoot is not available inside a param default on Windows PowerShell 5.1
$dir = Join-Path $Root 'DriveForge\Strings'
$files = Get-ChildItem $dir -Filter 'UiStrings.*.cs' | Sort-Object Name
if ($files.Count -eq 0) { throw "No UiStrings.*.cs files under $dir" }
function Code($f) { ($f.BaseName -split '\.')[-1] }

# key -> raw (still escaped) value, per language; a line may hold several entries
function Read-Table($file) {
    $table = [ordered]@{}
    foreach ($line in [IO.File]::ReadAllLines($file.FullName)) {
        foreach ($m in [regex]::Matches($line, '\["([A-Za-z0-9_]+)"\]\s*=\s*"((?:[^"\\]|\\.)*)"')) { $table[$m.Groups[1].Value] = $m.Groups[2].Value }
    }
    $table
}
$tables = @{}
foreach ($f in $files) { $tables[(Code $f)] = Read-Table $f }
if (-not $tables.ContainsKey('en')) { throw 'English (UiStrings.en.cs) is missing.' }
$en = $tables['en']

switch ($Mode) {
    'missing' {
        $bad = 0
        foreach ($code in $tables.Keys | Sort-Object) {
            if ($code -eq 'en') { continue }
            $missing = @($en.Keys | Where-Object { -not $tables[$code].Contains($_) })
            $extra = @($tables[$code].Keys | Where-Object { -not $en.Contains($_) })
            if ($missing.Count -or $extra.Count) { $bad++; Write-Host ("{0}: {1} missing, {2} not in English" -f $code, $missing.Count, $extra.Count) }
            $missing | ForEach-Object { Write-Host "    missing  $_" }
            $extra | ForEach-Object { Write-Host "    extra    $_" }
        }
        if ($bad -eq 0) { Write-Host ("All {0} languages have exactly English's {1} keys." -f $tables.Count, $en.Count) }
        exit [int]($bad -gt 0)
    }
    'todo' {
        # Keys that are MEANT to be identical (technical terms, loanwords) are listed with a reason in
        # tools\translations-same-as-english.txt and are not counted.
        $exemptFile = Join-Path $PSScriptRoot 'translations-same-as-english.txt'
        $exempt = @()
        if (Test-Path -LiteralPath $exemptFile) {
            # One line per key: "Key  lang,lang  # reason". The entry is "lang|Key", so it only exempts those languages.
            foreach ($line in Get-Content -LiteralPath $exemptFile) {
                $body = ($line -replace '#.*', '').Trim()
                if (-not $body) { continue }
                $parts = $body -split '\s+'
                if ($parts.Count -ne 2) { throw "translations-same-as-english.txt: expected 'Key lang,lang' but got '$body'." }
                foreach ($l in $parts[1] -split ',') { $exempt += ('{0}|{1}' -f $l, $parts[0]) }
            }
        }
        $pending = [ordered]@{}
        foreach ($code in $tables.Keys | Sort-Object) {
            if ($code -eq 'en' -or ($Lang -and $code -ne $Lang)) { continue }
            # Short values ("OK", product names, extensions) are legitimately identical; show only prose.
            $pending[$code] = @($en.Keys | Where-Object { $tables[$code].Contains($_) -and $tables[$code][$_] -ceq $en[$_] -and $en[$_].Length -ge 12 -and $en[$_] -match '[a-z]{3}' -and $exempt -notcontains ('{0}|{1}' -f $code, $_) })
        }
        if ($Markdown) {
            # For a CI job summary: GitHub renders this table on the run page, so the backlog is visible at every release.
            $total = ($pending.Values | ForEach-Object { $_.Count } | Measure-Object -Sum).Sum
            Write-Output "### Translations still identical to English: $total"
            Write-Output ''
            Write-Output '| language | pending | keys |'
            Write-Output '|---|---:|---|'
            foreach ($code in $pending.Keys) {
                Write-Output ('| {0} | {1} | {2} |' -f $code, $pending[$code].Count, (($pending[$code] | Select-Object -First 8) -join ', '))
            }
        }
        else {
            foreach ($code in $pending.Keys) {
                Write-Host ("{0}: {1} values identical to English" -f $code, $pending[$code].Count)
                if ($Lang) { $pending[$code] | ForEach-Object { Write-Host "    $_" } }
            }
            if (-not $Lang) { Write-Host "(use -Lang <code> to list the keys)" }
        }
    }
    'add' {
        if (-not $Key -or -not $Text) { throw 'add needs -Key and -Text.' }
        if ($Key -notmatch '^[A-Za-z][A-Za-z0-9_]*$') { throw "Key '$Key' must be letters, digits and underscores." }
        if ($en.Contains($Key)) { throw "Key '$Key' already exists in English." }
        $given = @{ en = $Text }
        foreach ($t in $Translation) {
            $i = $t.IndexOf('='); if ($i -lt 2) { throw "-Translation entries look like ro='text', got '$t'." }
            $code = $t.Substring(0, $i).Trim(); if (-not $tables.ContainsKey($code)) { throw "Unknown language '$code'." }
            $given[$code] = $t.Substring($i + 1)
        }
        function Escape([string]$s) { $s.Replace('\', '\\').Replace('"', '\"').Replace("`r`n", '\n').Replace("`n", '\n').Replace("`r", '') }
        $placeholders = { param($s) ([regex]::Matches($s, '(?<!\{)\{(\d+)\}(?!\})') | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique) -join ',' }
        $want = & $placeholders $Text
        foreach ($code in $given.Keys) { if ((& $placeholders $given[$code]) -ne $want) { throw "Placeholders in the '$code' text differ from English ($want)." } }
        $untranslated = @()
        $edits = @()
        foreach ($f in $files) {
            $code = Code $f
            $value = if ($given.ContainsKey($code)) { $given[$code] } else { $untranslated += $code; $Text }
            $bytes = [IO.File]::ReadAllBytes($f.FullName)
            $bom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF
            $enc = New-Object Text.UTF8Encoding($bom)
            $lines = [System.Collections.Generic.List[string]]([IO.File]::ReadAllLines($f.FullName, $enc))
            # the language block ends with the "\t\t}," that closes it, just before "\t};"
            $close = -1
            for ($i = $lines.Count - 1; $i -ge 0; $i--) { if ($lines[$i] -eq "`t`t},") { $close = $i; break } }
            if ($close -lt 0) { throw "Could not find the end of the language block in $($f.Name)." }
            $lines.Insert($close, "`t`t`t[`"$Key`"] = `"$(Escape $value)`",")
            $edits += [pscustomobject]@{ File = $f; Lines = $lines; Enc = $enc }
        }
        foreach ($e in $edits) {
            Write-Host ("  {0} {1}" -f $(if ($DryRun) { 'would add to' } else { 'added to    ' }), $e.File.Name)
            if (-not $DryRun) { [IO.File]::WriteAllLines($e.File.FullName, $e.Lines, $e.Enc) }
        }
        Write-Host ''
        if ($untranslated.Count) { Write-Host ("English placeholder in: " + ($untranslated -join ', ') + "  (find them later with: translations.ps1 todo)") }
        Write-Host 'Now use the key in code or XAML (L("Key") or a control named Key), and run the tests.'
    }
}
