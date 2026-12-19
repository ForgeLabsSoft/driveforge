# DriveForge architecture

A short map for someone opening the code for the first time. The file-by-file table is in
[CONTRIBUTING.md](CONTRIBUTING.md#where-things-are); this page explains how the pieces fit and which rules the
tests enforce.

## Shape

DriveForge is one WPF executable (.NET 10, self-contained single file). It runs elevated (`app.manifest`), because
nearly everything it does (disks, diskpart, BitLocker, raw volume access) needs administrator rights.

- **The window** is one `partial class MainWindow`, split by subject into `MainWindow.*.cs`. The XAML is
  `MainWindow.xaml`; the code-behind files hold the handlers and the flows behind each screen.
- **Pure helpers** sit outside the window so they can be tested without a display: `DiskpartScript`
  (every diskpart script), `SmartAssessment` and `SmartQuery` (drive-health rules), `ChkdskVerdict` (reading a
  chkdsk result), `DiskQuery` (the disk listing), `HealthReport` (the HTML report), `NtfsRawClone` and
  `NtfsRecovery` (reading NTFS directly).
- **The command line** (`Cli.cs`) is read-only: `list-disks` and `health`. It shares `DiskQuery` and
  `SmartAssessment` with the window, so both always give the same verdict. It runs inside the same WinExe and
  attaches to the parent console; see the README's "Command line" section for options and exit codes.
- **Languages**: `UiStrings.cs` is an index; each language is one file in `Strings/UiStrings.<code>.cs`. Text shown
  to the user comes from the table (`L("Key")`), never from a literal.

## Rules that keep it safe

These are not conventions: tests fail when they are broken (`tests/DriveForge.Tests`).

1. **One place empties a disk.** Only `CleanDiskAsync` may call `DiskpartScript.CleanDisk`. Every flow that wipes a
   disk goes through it.
2. **No inline diskpart.** A script is a named builder in `DiskpartScript.cs`, with a test of its exact text.
3. **Do not parse translated output.** Diskpart, chkdsk and DISM print in the user's language. Use an API or an
   exit code. Where a phrase is used (chkdsk), it can only add certainty; the exit code decides.
4. **Translations stay in step.** Every key exists in all 17 languages, `{0}` placeholders match English, and a key
   used in code must exist. `tools/translations.ps1` adds and audits keys.
5. **Nullable warnings and all other warnings are errors.** `TreatWarningsAsErrors` is on for the app and the tests.
6. **Size limits ratchet down.** No source file over 3,000 lines; no method over 200 lines except a short listed set
   that may only shrink (`LayoutTests`).
7. **Docs match code.** The README's command-line options, the changelog heading, and the version in
   `AssemblyInfo`, winget and Scoop are checked against each other (`DocsTests`, `ReleaseTests`).

## Swallowed failures

A bare `catch { }` hides what went wrong, so every one belongs to one of three kinds and says which in a comment:

| Kind | What the code does |
|---|---|
| An expected absence, or a cancel (no scheduled task, a file already gone) | Returns quietly; logging it would write a line at every start. |
| An unexpected failure of an optional feature | Records it with `LogOptionalFailure(operation, problem)` and carries on. Give the kind of problem, never a path, a command line or a serial number. |
| The failure of something the person asked for | Shows it (`ShowError`) and logs it. |

The scheduled clone (`MainWindow.Scheduled.cs`) follows this; other files are brought over when they are next changed.

## Testing approach

Most tests need no hardware or display. They are of three kinds:

- plain unit tests of the pure helpers (SMART rules, chkdsk verdict, diskpart text, CLI output);
- **source-scanning tests** that parse the code with Roslyn (`SourceModel`) and assert structural rules, such as the
  ones above. They read every `DriveForge/*.cs` file, so moving code between files needs no test change;
- localization tests over the 17 tables.

What cannot be tested without a machine is checked by scripts, run by hand on a disposable disk:
`tools/test-diskpart-scripts.ps1` (the diskpart scripts, refuses anything but a removable disk after a typed
confirmation) and `tools/capture-chkdsk-locale.ps1` (records chkdsk output on a localized Windows).

## Releasing

`tools/release.ps1 prepare|packaging <version>` updates the version everywhere and never commits, tags or pushes. `check <version>` is a read-only rehearsal. What needs a machine is listed in HARDWARE-TESTS.md.
CI (`.github/workflows/build.yml`) builds from the tag, runs the tests, attests the build and creates the Release,
taking its notes from the changelog. See "Cutting a release" in CONTRIBUTING.

## Known limits

- The full clone to a USB drive (`RunExperimentalFullRootUsbCloneAsync`, in `MainWindow.CloneFullRoot.cs`) was last
  run by hand on real hardware after it was split out of `MainWindow.Clone.cs`: the clone completed, the data
  matched a sample of 662 files, and Windows booted from the target. It is not run automatically, and that run
  had "Verify cloned data after writing" switched off.
- Chkdsk wording on non-English Windows is not recognized; those runs report "issues found" unless the exit code
  says otherwise.
- `MainWindow.cs` is still the largest file (the cap is in `LayoutTests`) and two flows exceed 200 lines (see
  `LayoutTests.LongMethods`): the raw NTFS write and the VHDX export. They are straight sequences of
  steps with no tests of their own, so they are left as they are until a change needs them.
