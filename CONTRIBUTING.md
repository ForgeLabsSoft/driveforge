# Contributing to DriveForge

Thanks for your interest! DriveForge is free and open source (GPL-3.0). Contributions of
all sizes are welcome.

## The easiest first contribution: translations

DriveForge ships in 17 languages. The strings live in one file:
`DriveForge/Strings/UiStrings.<code>.cs` (one file per language, about 900 lines each). If a phrase reads awkwardly in your
language, fixing it is a great first PR — find the key in your language's block and improve
the text. English (`en`) is the fallback for any missing key.

Maintainers adding a string: `tools\translations.ps1 add -Key MyKey -Text 'English text' -Translation ro='...'` writes the key into all 17 files at once (languages you do not give get the English text as a placeholder), `missing` lists keys a language lacks and `todo` lists values still identical to English. It never commits; run the tests after.

## Building from source

Requirements: the **.NET 10 SDK** and Windows.

```
dotnet restore DriveForge.csproj
dotnet build   DriveForge.csproj -c Release
```

To produce the shipped single-file exe exactly as CI does:

```
dotnet publish DriveForge.csproj -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true ^
  -p:EnableCompressionInSingleFile=true
```

The output is `bin/Release/net10.0-windows/win-x64/publish/DriveForge.exe`
(shipped as `DriveForge.exe`).

## Ground rules

- **Safety first.** DriveForge writes whole disks. Any change to a destructive path
  (wipe/format/clone/restore/partition) must keep the confirmation + target-disk
  re-verification (`VerifyTargetDiskUnchangedAsync`) intact, and default dialogs to the
  safe button. Test destructive changes only on a spare/test drive.
- **No telemetry, no ads, no accounts.** Please don't add anything that phones home.
- **Localization:** if you add user-facing text, add the key with `.\tools\translations.ps1 add`, which writes it into
  all 17 `Strings/UiStrings.<code>.cs` files at once; a language you give no text gets the English text as a placeholder,
  and the tests fail if any language lacks the key. `.\tools\translations.ps1 todo` lists what is still English.
- Coding style: `.cs` files use **tabs**; `MainWindow.xaml` uses spaces. Match the
  surrounding code.

## Where things are

`MainWindow` is one partial class split by subject, so look for the feature by file name:

| File | What it holds |
|---|---|
| `MainWindow.cs` | The shared core of the window: startup, settings, navigation, disk list, and the USB-creation flow |
| `MainWindow.Settings.cs`, `MainWindow.DeviceChange.cs`, `MainWindow.Power.cs` | Saved settings, plug/unplug detection, keeping the PC awake during an operation |
| `MainWindow.Scheduled.cs`, `MainWindow.Preflight.cs` | Scheduled and headless clone runs; space and target checks before a run |
| `MainWindow.StartFlows.cs` | The two flows the Start button hands over to: the full-root clone, and the image / ISO write modes |
| `MainWindow.Process.cs` | Running external programs, progress and ETA, stop/pause, the process tree |
| `MainWindow.Dialogs.cs` | The chooser, action-menu and input dialogs |
| `UiStrings.cs` + `Strings/UiStrings.<code>.cs` | The language index, and one translation table per language |
| `MainWindow.Diagnostics.cs` | Drive health, SMART, speed test, chkdsk, the health trend and the diagnostic kit |
| `MainWindow.DriveTools.cs` | Capacity test, surface scan, test boot in a VM, VHDX export |
| `MainWindow.TargetPrep.cs` | Options applied to a target: local account, BitLocker, install bypasses, debloat |
| `MainWindow.Support.cs` | "Report a problem", the support and donate prompts |
| `MainWindow.Clone.cs` | Cloning this PC and Windows To Go |
| `MainWindow.CloneFullRoot.cs` | The steps of the full-root clone (Clone this PC), split out of `RunExperimentalFullRootUsbCloneAsync` |
| `MainWindow.CloneVerify.cs`, `MainWindow.ClonePortableSettings.cs` | Clone verification, portable Windows settings |
| `MainWindow.ImageBackup.cs` | Backup to and restore from WIM, VHDX and FFU; wimlib; shadow copies |
| `MainWindow.ImageWrite.cs` | Writing ISO and raw images, the multi-drive duplicator |
| `MainWindow.IsoMultiBoot.cs` | ISO download and multi-boot (Ventoy) |
| `MainWindow.Partitions.cs` | Format, create, resize, move, delete, MBR/GPT tools |
| `MainWindow.SecureErase.cs` | Drive wipe, free-space wipe, file shredder, SSD erase |
| `MainWindow.Recovery.cs`, `MainWindow.Clean.cs`, `MainWindow.Analyze.cs` | The Recover, Clean and Analyze screens |
| `MainWindow.Models.cs`, `MainWindow.Native.cs` | Small data types, and the Win32 structures |
| `DiskpartScript.cs` | Every diskpart script, as a named builder |
| `DiskQuery.cs`, `Cli.cs` | The disk listing, and the read-only command line |

Tests live in `tests/DriveForge.Tests` and run with `.\tools\verify.ps1`, the same command CI uses. Do not run a bare `dotnet test` at the repository root: it has no solution to find, runs zero tests and still exits 0, which looks like a pass. The script names the test project and fails if no test ran. The source-scanning tests read every
`MainWindow*.cs`, so moving code between those files needs no test change. A diskpart script is never typed
inline: add a builder to `DiskpartScript.cs` and a test with its exact text. Do not parse text that a Windows tool
translates (diskpart, chkdsk, DISM); use an API or an exit code.

To check the diskpart scripts on real hardware, run `tools/test-diskpart-scripts.ps1` from an elevated PowerShell
against a disposable USB disk (it refuses anything else and asks you to type a confirmation first).
## Cutting a release (maintainers)

One script knows every file a release touches, so nothing is bumped by hand:

```powershell
.\tools\release.ps1 check 4.6.0                  # read-only rehearsal: reports each step as done, todo or WRONG, changes nothing
.\tools\release.ps1 prepare 4.6.0 -DryRun        # shows what would change, writes nothing
.\tools\release.ps1 prepare 4.6.0                # AssemblyInfo (3 versions) + CHANGELOG "Unreleased" -> "v4.6.0 - date"
# run the tests, read git diff, commit, open the PR, merge, then tag v4.6.0; CI builds the release
.\tools\release.ps1 packaging 4.6.0 -ExePath .\DriveForge.exe   # Scoop + winget: version, url, SHA-256, date
```

It never commits, tags or pushes. `ReleaseTests` fails if the assembly version, the newest CHANGELOG section or the
packaging manifests disagree. The winget release notes are prose and are written by hand
(see `packaging/winget/README.md`).
## Pull requests

Keep PRs focused. Describe what changed and why, and how you tested it (especially for
disk-writing changes). CI builds every PR from source on a clean Windows runner.

## Reporting bugs

Open an issue with your Windows version, the drive model, what task you ran, and the exact
error text (the in-app log helps). For security issues, see `SECURITY.md` instead.
