<div align="center">

<img src="logo-256.png" width="160" alt="DriveForge — Windows USB, PC clone, backup &amp; drive-health tool">

# DriveForge

**Create Windows USB drives, clone this PC, back it up, and check drive health — free, portable, offline.**

Free • Portable (no install) • No ads • No telemetry • Works offline

[**forgelabssoft.com**](https://forgelabssoft.com) · [Download](https://github.com/ForgeLabsSoft/driveforge/releases/latest) · [Report a problem](https://github.com/ForgeLabsSoft/driveforge/issues)

</div>

---

<div align="center">

<img src="docs/screenshots/01-create-usb.png" width="90%" alt="DriveForge: making a Windows Setup USB stick from an ISO">

</div>

<table>
<tr>
<td width="50%"><img src="docs/screenshots/02-clone.png" alt="Cloning this PC to a portable drive"><br><sub><b>Clone this PC</b> to a drive that boots anywhere.</sub></td>
<td width="50%"><img src="docs/screenshots/03-drive-tools.png" alt="Drive Diagnostic Center"><br><sub><b>Drive Diagnostic Center</b> — health, SMART, speed, surface scan.</sub></td>
</tr>
<tr>
<td width="50%"><img src="docs/screenshots/04-recover.png" alt="Recovering deleted files"><br><sub><b>Recover deleted files</b> — undelete or deep-scan.</sub></td>
<td width="50%"><img src="docs/screenshots/05-backup.png" alt="Backing up this PC to an image file"><br><sub><b>Back up this PC</b> to a single image file.</sub></td>
</tr>
</table>

---

## What it does

DriveForge is a single-file Windows tool that turns common, normally-complicated
disk jobs into a few clicks. Think of it as **a bootable-USB maker + a PC-clone tool + an undeleter +
a drive doctor, in one portable exe** — free, offline, in 17 languages.

- **Windows Setup USB** — turn a Windows 7 (64-bit), 8.1, 10 or 11 ISO into an installer stick, with every file verified after writing. Optionally skip the Windows 11 hardware checks and set up a local account.
- **Portable Windows USB** — Windows that runs from the stick, built from an ISO / WIM / ESD.
- **Clone this PC → portable USB / external drive** (Windows To Go style) — boots like your own PC, with your apps and settings.
- **Clone this PC → internal disk** (a normal Windows install on another drive).
- **Back up this PC to an image file (.wim)** — full or incremental restore points, by hand or on a schedule.
- **Restore a saved image** back onto a drive.
- **Get single files back** out of a .wim backup, without restoring the whole image.
- **Recover deleted files** — undelete on NTFS / exFAT / FAT, plus a deep-scan "carving" mode that finds files even after the filesystem entry is gone.
- **Write ISO to USB** — write Linux or any disk-image ISO straight to a stick, to one drive or to several in a row.
- **Multi-boot USB** — put many ISOs on one stick and pick at boot (Ventoy).
- **Securely erase a drive**, wipe free space, shred individual files, or clean usage traces.
- **Partition tools** — create, delete, resize, move, convert (MBR ↔ GPT), set active, find lost partitions.
- **Drive Diagnostic Center** — health, SMART, speed test, file-system scan, repair, and a portable tool kit.

Extra options: BitLocker encryption with a saved recovery key, bypass Windows 11
requirements / Microsoft-account requirement for fresh installs, verify data
after writing, compact images, and **scheduled automatic clones** (an
unattended backup that runs when the drive is connected).

## Download

Grab the latest **`DriveForge.exe`** from the [**Releases**](https://github.com/ForgeLabsSoft/driveforge/releases/latest) page — a single self-contained file, no install.

Or with the Windows Package Manager:

```
winget install ForgeLabsSoft.DriveForge
```

Or with [Scoop](https://scoop.sh):

```
scoop bucket add forgelabs https://github.com/ForgeLabsSoft/scoop-bucket
scoop install forgelabs/driveforge
```

The manifest lives in [its own bucket](https://github.com/ForgeLabsSoft/scoop-bucket) — hence the first
line — and is [listed on scoop.sh](https://scoop.sh/#/apps?q=driveforge&o=false). That link turns off the
site's *official buckets only* filter, which is on by default and hides every community bucket.

> **Not code-signed.** Windows SmartScreen warns on first run — click **More info → Run anyway**. Why, and
> what is offered instead, is in [Code signing policy](#code-signing-policy) below.

## Code signing policy

DriveForge is **not code-signed today**, and this section says plainly where that stands.

**Today.** Releases are unsigned. In place of a signature, every release is built from public source by
GitHub Actions rather than on a developer's machine, and carries a build-provenance attestation tying the
binary to the exact commit that produced it. Both are checkable by anyone:

```
Get-FileHash DriveForge.exe -Algorithm SHA256        # compare with SHA256SUMS.txt
gh attestation verify DriveForge.exe --repo ForgeLabsSoft/driveforge
```

**When DriveForge is signed.** The intended arrangement is: *Free code signing provided by SignPath.io,
certificate by SignPath Foundation.* That is policy, not fact — the application was submitted in June 2026
and declined in July 2026, because the project had not reached the level of public recognition the
programme asks for. It will be submitted again, and this text will change on the day it is true, not before.

**Roles.** One person writes DriveForge, so one party holds every role: **Author**, **Reviewer** and
**Approver** — ForgeLabsSoft, <support@forgelabssoft.com>. Every release would be approved by hand; nothing
would be signed automatically.

**Privacy statement.** This program will not transfer any information to other networked systems unless
specifically requested by the user or the person installing or operating it.

Some antivirus tools also flag the binary. A program that writes raw disk sectors and makes bootable drives
looks, to a scanner, a lot like something that should not.
[Report a false positive](https://github.com/ForgeLabsSoft/driveforge/issues) if you hit one.

## Uninstalling

There is no installer, so there is nothing to uninstall — but everything DriveForge can leave behind is
listed here, so none of it has to stay.

1. **The program.** Delete `DriveForge.exe`. It is never copied to Program Files and never registered with
   Windows. Installed through a package manager instead? `winget uninstall ForgeLabsSoft.DriveForge`,
   or `scoop uninstall driveforge`
2. **Settings and logs.** Delete `%LocalAppData%\DriveForge` — it holds `settings.json`,
   `health-history.json`, `crash.log`, `dism.log`, the session logs in `logs` and the unpacked engines in
   `Tools`.
3. **A scheduled clone, only if you made one.** An ordinary Windows scheduled task named
   `DriveForge Auto Clone`: remove it in Task Scheduler, or
   `schtasks /Delete /TN "DriveForge Auto Clone" /F`
4. **A scheduled backup, only if you made one.** Turn it off on the backup screen, or
   `schtasks /Delete /TN "DriveForge Auto Backup" /F`

Nothing else exists: no registry entries of its own, no service, no driver, nothing added to startup.
## Privacy

- **No ads, no telemetry, no accounts.** Nothing about you is collected or sent anywhere. There is no crash
  reporter, no usage counter, and no "phone home" — the app never contacts us on its own.
- **Works offline.** Core features (create from a local ISO, clone, back up, recover, wipe, diagnose) need no internet — the clone engine (wimlib) is built in. Only optional actions like downloading an ISO or the Ventoy engine use the network.
- **Reporting a problem is entirely manual.** *Settings → Report a problem* (and the offer shown after a failed
  operation) only **opens** something — the bug form on GitHub, or a pre-addressed email — and nothing is submitted
  until you send it yourself. Specifically:
  - The **GitHub** link carries only your DriveForge version and your Windows build, so the form's two required
    fields are filled in. Error text is deliberately **not** put in the link: GitHub issues are public, and this
    app's error messages quote full file paths, which on Windows contain your account name.
  - The **email** option puts the error text in the message body for you to read before sending, with your
    user-profile path replaced by `%UserProfile%`. It goes to one address, not a public tracker.
  - Log files are never attached automatically. You choose what to include.
- **Logs stay on your PC.** Each session is written to `%LocalAppData%\DriveForge\logs` (the last 20 are
  kept). They contain file paths and drive names; BitLocker recovery keys are masked.

## Requirements

- Windows 10 / 11 (x64).
- Run as **Administrator** (creating/cloning drives needs it).
- The app is self-contained — no .NET install required.

## How to use

1. **Choose a task** from the list down the left-hand side.
2. **Pick the source** (an ISO for installs; "this PC" for clones/backups).
3. **Pick the target drive** — the colored verdict tells you if it's suitable. The drive you are running Windows from is listed last and marked *RUNNING WINDOWS (no format/erase)*; every task that would erase a disk refuses it.
4. (Optional) tick options in step 4 — hover any option for an explanation.
5. Press the green button. When it finishes, boot the target PC and pick the drive from the boot menu (usually F12 / F9 / Esc / F2).

## Command line

DriveForge answers a few read-only commands without opening its window. They are meant for scripts and
scheduled checks; nothing here erases or writes anything.

```
DriveForge list-disks [--json | --csv] [--out FILE]  List the disks Windows reports.
DriveForge health [--disk N] [--smart] [--json | --html] [--out FILE]
                                        Report each disk's health status. --smart adds temperature,
                                        wear, errors and a failure prediction (exit 2 on REPLACE SOON).
                                        --html writes a standalone report page (--out FILE saves any report as UTF-8 instead of printing it).
DriveForge version                      Print the version.
DriveForge help                         Print the usage text.
```

Exit codes: `0` ok, `1` usage error, `2` a disk reports a health problem, `3` the disks could not be read,
`4` no such disk, `5` a report file could not be written. `health` exits `2` for any status other than `Healthy` or `Unknown`, so a scheduled task can
alert on it.

Like the app, the commands need an **Administrator** prompt. DriveForge is a Windows application, so a shell does
not wait for it: use `start /wait` in cmd, or pipe the output in PowerShell.

```
cmd:         start /wait "" DriveForge.exe health & echo %errorlevel%
PowerShell:  .\DriveForge.exe list-disks --json | Out-String
```

The erasing jobs stay in the window, where they ask first, and in the existing `--auto-clone` entry that the
scheduled clone creates.
## Note: antivirus during PC cloning

When you clone a running Windows install to another drive, the clone needs a one-time
first-boot repair of the built-in Store apps. Third-party antivirus installed inside the
clone would start during that offline first boot and block the repair. To let it finish,
DriveForge can **temporarily disable third-party antivirus services in the clone's offline
registry** (never on your running PC) and writes a `Re-Enable-Antivirus.cmd` into the clone
so you can turn protection back on — or reinstall it — afterward.

This only happens on the clone path when a first-boot repair is needed (a *faithful* clone
skips it), it is reversible, and **Windows Defender is left untouched**.

There is a second, unrelated case: some security suites block Windows from mounting a registry
hive out of an image at all. Everything that personalises a drive after it is written needs
that — the portable-Windows flags, the Windows 11 requirement bypass, the local-account
bypass, bloatware removal — and `bcdboot` needs it to create the boot record. DriveForge
checks before it erases anything and tells you what will be missing if you carry on. If a
drive comes out without those settings, or without a boot record, pausing that protection for
a few minutes and running the task again is usually all it takes.

A third case affects **scheduled clones** only. A scheduled run starts with no window and erases its
target drive within seconds of launching — which is, to behaviour-based protection, the shape of a
wiper. Measured here: Bitdefender's Advanced Threat Defense blocked every application involved and
quarantined DriveForge's own `settings.json`. What matters is that a scheduled run is unattended
**by design**, so nothing is on screen to tell you it was stopped — you find out when the backup is
not there. If your security suite watches behaviour rather than files, add an exclusion for
`DriveForge.exe` before you rely on a schedule, and check that the first scheduled run really
happened.

## License

- DriveForge is **free and open source software**, licensed under the **GNU General
  Public License v3.0 (GPLv3)** — see [LICENSE.txt](LICENSE.txt). You may use, study,
  modify, and redistribute it under the terms of the GPLv3. Copyright (C) 2026 ForgeLabsSoft.
- Bundled clone engine **wimlib 1.14.4**: LGPL-3.0 (library) / GPL-3.0 (imagex tool),
  used unmodified and invoked as a separate process. See
  [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
- **Trademark.** The DriveForge name and logo are brand assets of ForgeLabsSoft and are
  **not** covered by the GPLv3 — the license applies to the source code only. Forks and
  redistributions must use a different name and logo and must not imply endorsement by
  ForgeLabsSoft.

## Support

DriveForge is free. If it helped you, you can support its development:

**☕ [Support on Ko-fi](https://ko-fi.com/driveforge)** — pay by card, Apple/Google Pay or PayPal, no account needed. Thank you!
