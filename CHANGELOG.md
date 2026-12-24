# Changelog

All notable changes to DriveForge are documented here. Dates are ISO (YYYY-MM-DD).

## v4.7.2 — 2026-12-24

### Fixed

- **Export VHDX failed after copying everything** (4.6.0 to 4.7.1), with "The virtual disk being built is no longer attached where it was". The disk had not moved: Windows refused the way DriveForge asked about it once the disk held a volume.

## v4.7.1 — 2026-12-23

**Important fix. Update if you used version 4.3.0 to 4.7.0 to clone Windows (to USB or to an internal disk) with Fast Clone on (the default), to export a VHDX, or to restore a VHDX to a drive, and make that copy again.** Some folders on such a copy can have short names, which breaks Windows Update, DISM and `sfc` there. Clone to disk with the Microsoft engine (DISM) and Fast Clone off, and `.wim` backups, did not have this problem. To check a copy, run this on the copied Windows; anything well above 0 means it is affected:

```
dir /ad /b C:\Windows\WinSxS | find /c "~"
```

Clone from a healthy Windows: cloning an affected clone copies the short names as they are.

### Added

- **See the disk before it is erased.** The confirmation for Windows Setup USB, clone, portable Windows USB and restore now draws the target as it is and what goes on it, lists the files and largest folders of each readable partition, and names the disks that are not touched.

### Fixed

- **Fast Clone could give folders their short 8.3 name** (for example `AM0012~1.-RS` in `WinSxS`). On the cloned Windows this broke DISM, `sfc` and Windows Update (error 0x80004002). The long name is now read from the NTFS extension record. A clone made with an earlier version should be made again.

### Changed

- A target that is too small is refused before you are asked to confirm the erase.

## v4.7.0 — 2026-12-22

A new task that makes a classic Windows installer stick, clearer task names and a taller task list. Updating is safe from any 4.x; no saved setting or file format changes.

### Added
- **Windows Setup USB**. A new task above "Portable Windows USB" that turns a Windows ISO into a classic installer stick (boot the stick, install Windows on any disk): Windows 7 (64-bit only), 8.1, 10 and 11; Windows XP and 32-bit Windows 7 are refused. "Check ISO and USB" first tells you, without writing anything, whether the ISO is supported, whether the stick would start BIOS and UEFI PCs or BIOS only (UEFI needs the loader and the UEFI boot store), whether the install image is over FAT32's 4 GB file limit and would be split (Windows 10 and 11 only), how much room it needs and the smallest stick that holds it. Starting the task erases the stick and makes it MBR with one FAT32 partition of up to 32 GB, copies the ISO (files are hashed while copying and re-read from the stick afterwards; an image split directly onto the stick is verified with wimlib), writes the boot code with the ISO's own Microsoft-signed bootsect, copies the boot files last and marks the partition active only at the very end, then checks the MBR and the boot sector. The Windows 7 bootsect carries no embedded signature and refuses to run on a PC that itself started in UEFI mode: it is run only when it is a known Microsoft build, and otherwise (or when it refuses) the boot code that Windows wrote when it formatted the stick is kept, which the final sector check must prove. Only a USB or external drive with 512-byte sectors is accepted, checked before anything is erased, and files are written through the new volume's own identity; the few steps that need a drive letter re-check the disk just before. Tested on a real USB drive with Windows 8.1 x64, Windows 10 22H2 (split install image) and Windows 7 SP1 x64: every file compared by SHA-256 with the ISO and the boot sectors checked. On real PCs, the Windows 10 stick was started as far as the Windows Setup screen, the Windows 11 and Windows 8.1 sticks each installed Windows through to the desktop, and the Windows 7 stick started in Legacy (CSM) mode into Windows Setup; on that PC Windows 7 Setup then stopped at a missing driver, which Windows 7 does not include for newer USB 3 ports.
- **Windows Setup USB: install options.** The Windows Setup USB task now offers two options for Windows 10 and 11 ISOs: "Bypass Windows 11 system requirements" (Windows 11 ISOs only; Setup starts on a PC without TPM 2.0, Secure Boot, enough RAM or a supported CPU) and "Bypass Microsoft account requirements" (you choose a local account name; the Microsoft-account screens are hidden; at the first sign-in Windows asks for a new password (the old password box stays empty), and the final message explains this). The first-start privacy questions are left as Windows shows them. The options are carried out by an `autounattend.xml` that DriveForge writes to the root of the stick after the ISO files have been copied and verified, then reads back; delete that one file from the stick to get the normal Windows Setup questions back. No password is ever written to the stick. Tested on a real PC with its TPM switched off: with the answer file Windows 11 Setup reached the disk selection, and with the same stick without it Setup stopped at "The PC must support TPM 2.0". The other requirement checks (Secure Boot, RAM, CPU, storage) have not been tested on a PC that fails them. An ISO that already has its own `autounattend.xml` is refused with the options ticked, and Windows 7 and 8.1 are refused too, so an answer file is never replaced or rejected by an older Setup.

### Changed
- Two tasks have clearer names, in all 17 languages: *Create Windows USB* is now **Portable Windows USB** (Windows that runs from the stick, as before), and *Bootable USB from ISO* is now **Write ISO to USB** (a raw disk-image write). Nothing about what they do has changed, and the new *Windows Setup USB* is the one that makes an installer.
- A drive image written to a USB no longer shows the "slow for Windows To Go" warning, and an internal-disk clone onto a USB drive is no longer called good for an internal install.
- The app now opens on *Windows Setup USB*, the first task in the list.
- The task list reaches the bottom of the window, so more tasks show without scrolling; the status line and progress bar sit under the page.

### Fixed
- Export VHDX now checks that the destination drive has room before it starts (the default destination is the Desktop).
- An export that had to skip encrypted files, or could not copy file permissions, no longer replaces an earlier one with the same name.
- *Write ISO to USB* kept the wrong button caption after changing the language.
- Long translations no longer cut off the start button, the page title or the hint above the progress bar.

## v4.6.0 — 2026-12-20

A read-only command line, DriveForge's own message windows, a choice of which drive to back up, a tidier source tree
and a long round of fixes found by reviewing the whole program. Updating is safe from any 4.x; no saved setting
or file format changes.
### Fixed
- The capacity test no longer passes a counterfeit drive that stops accepting data early: when the drive refuses data far short of the free space it reported, and Windows itself is not out of room, the result is FAKE, not "disk full". "Genuine" now needs at least 90% of the claimed size written and verified; a smaller test says that no fault was found in the part tested and that the rest was never checked.
- A clone made with the Microsoft engine (DISM) reads the captured image back in full before the target is formatted: a damaged capture is no longer accepted, only its header was checked before.
- A partition move re-reads the disk's partition table right before its first write and stops with "Nothing was moved" if it changed while the confirmation was open.
- Pause and Resume freeze and thaw exactly the processes the operation started, even when Windows reuses a process number; a second click while the first is still working is ignored.
- "Clean traces": browser caches, recent files, thumbnails and temp now act on the profile of the person at the keyboard when the program was started with another administrator's password.
- A drive picked for a backup, and a clone's extra data partitions, are tracked by the volume itself, not by its drive letter: a drive swapped meanwhile is refused instead of being imaged under the first one's name.
- One recovery scan at a time; a scan that cannot read part of the disk says so instead of reporting that nothing was found; one endless line of output from a tool can no longer exhaust memory.
- Delete and resize partition no longer report success they did not measure: a deletion counts only when the exact partition is gone (the disk's partition count is a fallback), and a result that could not be read back is shown as unconfirmed instead of as done. CHKDSK scan/repair checks that the drive letter still belongs to the disk that was selected, before and after the confirmation.
- Delete and resize partition: the partition is now pinned by disk, start and length before the question is asked, checked again right before the operation, and the Windows command is piped from an exact match on those three - never from a drive letter. Two letters exchanged on the same disk can no longer make it delete or resize the neighbour. The diskpart fallback, which can only use a letter, runs only if the letter still points at the confirmed partition.
- Partition move: a GPT whose checksums are right but whose addresses are not (its backup table over a partition, a usable range reaching the headers, a number that wraps when multiplied) is refused before anything is written. NTFS recovery refuses impossible boot-sector geometry. The generated write test uses a fresh file name instead of overwriting an existing driveforge-test.bin. Deleting from the analyzer only hands the shell ordinary files, not a folder that replaced one.
- A clone made with the wimlib engine now checks that every file arrived: one the copy dropped is reported as missing (the check uses the exact list wimlib was told to skip, so skipped caches are not flagged). Registry hives, drivers and boot files are compared byte for byte whatever their size, not just at three points.
- Recovery: a ZIP is built beside the old one and moved over it only when complete, so a failure no longer leaves neither; an error while recovering no longer deletes the files already recovered; choosing the opened disk image as the ZIP or session file is refused; a ZIP is no longer offered when none was made; a folder mounted from the source drive is now seen as the same volume when imaging; a failed disk lookup is no longer taken for another volume's disk; a link inside the output folder cannot carry files elsewhere; sizes that claim too much no longer crash the selection total; the preview of damaged exFAT/NTFS data is bounds-checked; a resumed scan that hits the cap and a loaded partial session now say so.
- Second Codex review (batches of the riskiest files): an image is opened and held BEFORE the target drive is emptied, an empty image is refused, and Stop during a pause or a write retry no longer lets one more block through; a drive that failed its read-back is not auto-ejected. The free-space wipe and the start-up sweep remove only their own fill files and never a folder holding anything else; the shredder and the clean-up refuse a chosen folder that is a link and a file with a second (hard-link) name, and report a stream that could not be overwritten; a file renamed during shredding is the only one deleted. A headless clone re-checks which disk it is about to wipe even when SMART warns; the clone fetches its copy tool before erasing the target; BitLocker recovery keys never overwrite each other and the PowerShell helper cannot stall on a full pipe; the system drive comes from the Windows folder, not an environment variable.
- Scheduled backup is safer about what it deletes (found by an independent Codex review): old backups are removed only when this run made and verified a new complete image; files are matched by this computer's name, so two PCs on one share cannot thin each other; the new image is never a candidate, even if the clock was set back; half-written files younger than a day are left alone; nothing is removed after an incomplete (DISM) capture or inside a linked folder. A failed run now ends with a non-zero result in Task Scheduler, turning the schedule off reports an error if the task will not go, and unplugging a laptop no longer stops a running backup. Backups made by the first test builds (no computer name in the file name) are no longer touched by the clean-up.
- A snapshot left by a cut-off run is removed only when its owner is confirmed gone (a process Windows will not describe is left alone), and a time-zone change no longer makes a live run look dead. Extracted files always go into a new folder, and the backup list no longer leaks a library reference per use.

- **A scheduled run no longer shows a window that can be closed under it.** The window stays hidden, and a
  click on it cannot end the backup or clone half way.
- **A failure caused by a damaged drive or file now says so in plain words**, and advises copying the
  important files first.
- **Windows is told not to shut down while a drive is being written**, and shows why. It is a warning: you
  can still force the shutdown.
- **A snapshot left behind by a power cut or a crash is removed at the next start.** Only snapshots
  DriveForge made itself are touched.
- **A snapshot refused because another one was being made is now tried again**, and every other snapshot
  failure says what is wrong instead of giving only a number.
- **A warning when the computer is running on battery**, before a drive is erased.
- **Every log line is now also written to a file as it happens**, in %LocalAppData%\DriveForge\logs (the
  last 20 sessions are kept), so a power cut or a forced close no longer takes the log with it.
- **A failed block is retried when writing an image to a drive**, instead of one dropped USB write ending the
  whole run.
- **Pressing Stop while a drive was being erased no longer carries on.** The stopped erase was taken for a
  refused one, so it was retried and the operation continued.
- **Pressing Stop before a drive was erased now really stops.** Between two steps the press was noted but
  the erase went ahead, and a Stop during the image check was reported as a damaged image.
- **Restoring a WIM or VHDX backup now confirms the target drive again just before erasing it.** Checking a
  large image takes minutes, long enough for the drive to be swapped for another.
- **SMART data could be shown for the wrong drive** when two drives of the same model were connected and
  Windows could not match one by number.
- **BitLocker could encrypt a drive whose recovery key had not been saved.** If the key cannot be read back,
  encryption is now not started.
- **The surface scan failed on FAT32 and exFAT drives**, in the app and in the diagnostic kit's script.
- **A disk image of a FAT32 or exFAT volume stopped short of the end.** It was sized by the space for files, so
  the last megabytes - and whatever was stored there - were left out; deep scan skipped them too. Images made
  that way should be made again.
- **Check file system reported errors on FAT32 and exFAT drives that had none**, because it asked for an
  NTFS-only scan.
- **Move a partition on an MBR disk with 4K sectors** would have moved the wrong data. It is now refused.
- **Recovering a deleted folder from the Recycle Bin followed junctions** inside it into unrelated folders.
- **Fast Clone could write OneDrive files as empty.** A synced file kept on the PC is now copied with its
  content. Online-only files stay online-only.
- **A clone with a data partition that failed to copy was reported as successful.** It now needs review, and
  Stop during such a copy stops the clone instead of moving on to the next partition.
- **A BitLocker recovery key could be saved on the drive being erased.** The chosen folder is now checked against
  the target on every run.
- **One bad sector could end a recovery scan and lose everything it had found.** Both scans now read around it.
- **Find lost partitions did not work on 4K-native drives.**
- **A failed scheduled clone or a file that survived shredding could be reported as success.** Long scheduled
  clone commands are now created correctly.
- **Re-creating a multi-boot drive with Ventoy could mix old and new Ventoy files.**
- **The disk analyzer refused your own profile, Documents, Desktop and drive roots.** System files are never
  offered for deletion.
- **Create USB used the bypass and privacy options as ticked when the image finished**, not as ticked at Start.
- **The command line could hang** if PowerShell never answered.
- **qemu-img now runs only from protected folders** (Windows and Program Files).
- **The clone helper scripts used `wmic`**, which current Windows no longer includes.
- **A file Fast Clone could not copy is now named in the log**, not only counted.
- **Backup, VHDX export and disk images refuse a FAT32 destination up front** when the file would pass 4 GB.
- **Moving an NTFS or FAT partition now updates the start position in its boot sector**, so a moved boot partition is not left pointing at its old place.
- **Scripts and settings files read by elevated tools are now written to a folder only administrators can change**, not to the user's temp folder.
- **Backup progress and "Remaining" now follow the amounts the compression tool reports**, instead of the size of the file being written compared with a guess. The check after writing moves the bar too.
- **Cloning, restoring and VHDX export got the same treatment**: where the files are written by wimlib, progress follows the bytes it reports; where they are not, the paging and hibernation files are no longer counted in the total, and the bar no longer jumps ahead at the start of the copy.
- **Making a portable Windows from an image no longer switches off third-party antivirus in it.** It was done for a first-boot repair that no longer exists, and the antivirus stayed off.
- **The progress line says what its numbers are** ("data" or "checked"), in all languages.
- **Pause now holds the ISO checksum calculation**, which used to keep running.
- **The list of what is on a drive**, in the confirmation before writing to it, is translated, and volume names with accents show correctly.
- **Dropping an image file on the window** in the internal-clone or backup view now switches to installing from that image.
- **Names with accents are no longer garbled.** Volume names and paths read through PowerShell came back with "?" in place of some letters, and a data partition could be cloned with the wrong name.
- **A file name with a typographic apostrophe** no longer breaks mounting an ISO.
- **The partition map** is translated.
- **A full wipe waits for the drive to store the data** before reporting that it is done.
- **Deleting duplicates** no longer counts a copy that has disappeared since the scan as the one being kept.
- **Cleaning temporary files** leaves the working folder of a DriveForge that is running.
- **Esc closes the chooser and input windows**, and Enter confirms the input window.

### Added
- Messages and confirmations use DriveForge's own dark window with an accent for the kind of message (blue for information, amber for warnings, red for errors). The safe button stays the default, and Esc or the close box answer No or Cancel. Yes and No are translated in all 17 languages.
- Back up to image: choose which NTFS drive to save, not only this Windows (the drive is checked again right before the snapshot).
- Recover deleted files: the image and session actions are visible buttons instead of a hidden menu.
- The time estimate in a clone's confirmation window is based on the speed of a real clone (about an hour for 130 GB), not on a short speed test, and learns from your last clone on this PC.
- Repair, Format and Partition look like the other tool buttons; the warning is in their confirmation windows.
- **Automatic backup of this PC**, daily or weekly, keeping only the newest few. An old backup is deleted
  only after a new one has been made and checked, and only files the schedule itself created.
- **Backups leave out DriveForge's own earlier images**, so one kept on C: does not swallow the others.
- **Files from a backup:** get single files or folders back out of a .wim backup, without restoring it.

- **A read-only command line.** `DriveForge list-disks [--json]` and `DriveForge health [--disk N] [--json]`
  list the disks and report their health without opening the window, plus `version` and `help`. `health`
  exits 2 when a disk is not `Healthy`, so a script or a scheduled task can act on it. Exit codes and usage are
  in the README.
- **`health --smart`.** Adds each drive's reliability counters (temperature, wear, power-on hours, read/write errors)
  and the same failure prediction the window shows, from rules now shared by both. A drive that exposes no counters
  is reported as such, never as healthy; exit 2 also on `REPLACE SOON`. Needs an elevated prompt.
- **`list-disks --csv`.** One row per disk for a spreadsheet: sizes in bytes, `true`/`false` flags, drive letters
  joined with `;`. Text that would run as a formula in Excel (starting with `=`, `+`, `-` or `@`) is defused.
- **A single counter no longer paints a drive green.** A drive that answers only one reliability number (for example just wear, or just a temperature) is now reported as "not enough data" instead of "no signs of failure". A real concern from that one counter is still reported.
- **`--out FILE` for every report.** `list-disks --csv|--json` and `health --json|--html` can save to a UTF-8 file instead of printing.
- **`health --html [--out FILE]`.** A standalone report page (no script, no external files) with every drive's status,
  SMART counters and prediction, a one-line summary on top, and the verdict in words as well as colour. Device text is
  HTML-encoded. Includes SMART, so it needs an elevated prompt; exit codes are the same as `health --smart`.
  A report file that cannot be written exits with `5`, not the usage code.

### Internal

- `MainWindow.cs` went from about 17,900 lines to about 7,700. The code moved, unchanged, into files by
  subject (`MainWindow.Recovery.cs`, `.Clone.cs`, `.Partitions.cs`, `.ImageBackup.cs` and others).
- The diskpart scripts that were repeated as text in the window code (the "online and clear read-only" script
  was in seven places) are now named builders in `DiskpartScript.cs`, with tests that pin their exact text.
  Checked on a real USB disk with `tools/test-diskpart-scripts.ps1`.
- The disk listing script and its parse moved to `DiskQuery.cs`, shared by the window and the command line.
## v4.5.3 — 2026-12-04

Fixes, and one change in how a portable clone behaves. Updating is safe from any 4.x; no file format or saved
setting changes.

### Changed

- **A portable clone now keeps this PC's internal disks offline.** Booting this PC from its own clone brought
  the internal disks online, because the copied Windows already knew them. The clone now has them saved as
  offline; the running Windows is not changed. This covers every internal disk, second data disks included: if
  the clone needs one (programs or files kept on it), bring it online in Disk Management. It applies to
  "Clone to USB / external drive" only, and to clones made from now on.
- The antivirus note after cloning no longer names other products.

### Fixed

- **Undo could restore an older copy, or the wrong file.** With several deleted copies under the same path it
  could bring back an older one, and with extensions hidden `photo.jpg` could be taken for `photo.png`. It
  also depended on recognising the word "Restore" in the Windows display language.
- **Hidden and system folders showed up in a clone.** The fast clone engine did not copy the attributes of
  folders and links, so entries such as "All Users" or "Application Data" appeared as visible shortcuts.
- **Junctions and symlinks lost their permissions in a clone.** The fast clone engine now sets them on the link
  itself, never on the folder it points to.
- **The BitLocker percentage could be off by a factor of ten** where Windows uses a comma as the decimal
  separator.

## v4.5.2 — 2026-12-03

One fix. Updating is safe from any 4.x; no file format or saved setting changes.

### Fixed

- **VHDX export stopped on a Windows that is not in English.** After creating the virtual disk, DriveForge
  looked for the English line "Associated disk#" in diskpart's output. diskpart translates it, so the disk
  number was never found and the export stopped before partitioning anything. The number now comes from the
  Windows Virtual Disk API, which does not depend on the display language. Reported by M2HF
  ([#3](https://github.com/ForgeLabsSoft/driveforge/issues/3)); thank you.

## v4.5.1 — 2026-10-17

The same audit, carried on into the screens 4.5.0 did not reach — and this time every fix was measured on
real hardware before and after, not read. Nineteen changes, no new features: **updating is safe from any
4.x, and nothing here changes a file format or a saved setting.**

Two faults in here could have cost someone data. Both were found the same way: by asking the app to do the
dangerous thing and then checking the disk itself, rather than believing the dialog.

### Fixed — a drive erased that you never chose

- **The scheduled clone offered to erase a drive it was never scheduled for.** With a 1 GB drive scheduled
  and a second drive of the same model name connected, the next start announced *"The drive your scheduled
  clone writes to is connected: … 32.0 MB … It ERASES this drive"* — a different disk entirely, already
  selected, one Yes away from being formatted. The offer matched on the model name alone and took the first
  hit, ignoring the size and serial number recorded in the very command line it had just read. The
  unattended run refuses to guess in exactly that situation; the offer guessed. Both now ask the same
  question in the same place, and the offer stays quiet when it cannot be certain.
- **"Is this my drive?" was answered with a tolerance wider than most drives.** The size had to be within
  1 GiB — flat — so a 32 MB disk passed for a 1 GB one and the unattended run took it as its target. It
  survived only because Windows does not fit on 32 MB. The margin is now one percent of the recorded size,
  never more than 64 MiB.
- **Two names for one file were offered as two copies.** The duplicate finder counted directory entries
  where it had to measure distinct storage: a hard-linked pair came back as a "duplicate set" and pushed the
  reclaimable total up by a whole file, when deleting either name frees nothing at all. Both finders — exact
  and "similar photos" — now compare the volume serial and file index.
- **The protected folder only counted if you picked it before the scan.** Choose it afterwards and the rule
  ticked your master copy red and kept a different one. The deletion itself re-read the box and spared the
  file, so the screen and the deed disagreed, and "keep 1 per set" quietly became keep 2.

### Fixed — what the app did behind your back

- **Cleaning traces swept away the code the app was running on.** A single-file .exe unpacks part of itself
  into the temporary folder and runs from there; "Temporary files" cleared it out, and the next shutdown
  threw `DllNotFoundException`. Reported by a user, reproduced here byte-for-byte, and it would have
  happened on every clean. The sweep now leaves that folder alone — for any single-file program on the PC,
  not only this one.
- **A fault while the app was closing was dressed up as a lost operation.** The dialog said DriveForge "had
  to stop the current operation" and invited a bug report, after the work had finished and the window was
  already gone. It is written to the log now, where it belongs.
- **Building one drive rewrote the host machine's disk policy.** The setting was changed to get the work
  done and never put back.
- **Windows-To-Go read four of its options after the image was already written.** Whatever you ticked, four
  of them could not affect the drive you got.

### Fixed — tools that refused work they could do

- **Resize and Delete asked diskpart, which answered 0 and then refused everything.** On a virtual disk
  diskpart reports no shrinkable space and `delete volume override` fails with "The system cannot find the
  file specified", leaving the partition where it was — while Windows' own partition API does both. Each now
  asks Windows first and keeps diskpart as the fallback, and a refusal is no longer reported as a crash.
- **Every 64 GB stick was refused, under a number the image never needed.**
- **The signature gate on the multi-boot engine could never succeed.**
- **The size chooser offered a button that did nothing it said.**

### Fixed — what the screen said

- **Stop told every operation the same story about a USB.** Stopping a backup into a *file* asked *"Stop the
  current operation? The USB may be unfinished and need to be formatted again."* There is no USB in a
  backup, and the tools page asks through the same handler — so a read-only surface test asked it too. The
  question now names the operation it is about to stop, in its own words.
- **The one surface that stayed on screen said your own Stop was a failure.**
- **A reopened scan session forgot that it had been cut short**, so a partial result read as a complete one.
- **Secure-deleting a single file skipped all three guards the folder shredder has** — alternate data
  streams were left unwritten, and the file name stayed in the directory index for a recovery scan to list.
  A link is refused as well, though the file picker resolves links before the app ever sees one, so that
  guard is defence in depth rather than a path anyone can reach.
- **Nothing held the overflow menu's positions to its labels.**

### Verified on hardware

Every fix above was driven through the app on real disks, and judged by reading the disk afterwards rather
than the dialog: the recovery session and the duplicator, the clean-traces reproduction, the disk-image loop
(image created, disk detached, files recovered *from the image*, byte-identical), the shredder, **all ten
partition tools** including Move in both directions and on both partition tables, the disk-space analyser,
the backup screen, and the scheduled clone — including letting an unattended run actually erase its target
and confirming that three other disks, among them a second Windows installation, were untouched.

A full backup was captured end to end: 445 GB of Windows into a 331 GiB `.wim` in 1 h 44 m, verified
independently afterwards, with two files extracted from the image and compared byte for byte against the
originals.

Not exercised: the shredder's overwrite pass, which needs a spinning disk and this machine has none, and
the destructive clean, which is deliberately only ever run in Analyze mode here.

### Internal

194 tests, 0 warnings. Each new rule was mutated and watched go red before it was kept — twenty mutations in
all; one rule was caught matching the command line's own arguments rather than the disk it was supposed to
guard, and was narrowed. One earlier claim was corrected in the open rather than rewritten: a guard that had
been described as live was measured to be unreachable through the file picker, and now says so.

## v4.5.0 — 2026-10-13

A screen-by-screen audit of the whole app, driven on real hardware rather than read. Thirty-eight changes,
and almost all of them are the same fault wearing different clothes: **the app knew something and did not
say it.** A value was stored where it should have been worked out, a copy drifted from the thing it copied,
a promise was made with nobody responsible for keeping it, or a run wrote something down and then reported
a number that contradicted it.

Nothing here changes a file format or a saved setting. Updating is safe from any 4.x.

### Fixed — a run now reports what it actually did

- **A clone could take back three of the four options it offered you, into the log alone.** The confirmation
  lists what the clone will do. If the data partition did not fit under an 8 GB floor it was silently
  dropped; if the layout had only two spare primaries the extra data partitions were capped and the final
  dialog counted only the ones it had *attempted*; and "Verify cloned data after writing" was skipped
  whenever the Microsoft engine ran — which the app can choose *for* you when you answer Yes to a prompt
  about speed. Each of the three is now named in the completion dialog, in all seventeen languages.
- **Writing an image to several USB drives reported "6 of 6 drives written" when it had refused two of
  them.** The refusal had a name and a reason in the code, both report layouts drew them, and nothing ever
  produced one. The same report also dropped drives that disappeared while the confirmation was on screen,
  and ticks with no drive connected. All three now appear, with the reason under each drive.
- **"Windows is keeping this disk offline" reached one report out of two.** The list shown after several
  drives said it; the single-drive dialog — the ordinary case — said "Done, plug it into the target PC"
  with an information icon, over a drive you will not find in Explorer.
- **A read-only file-system scan could call a drive healthy.** So could Create partition and Delete volume,
  which decided their verdict from a variable set to true and never lowered. Four flows announced a disk
  state without reading the disk back afterwards.
- **The speed test spent 80 MB and spoke for the whole drive**, and the disk-space analyser counted the
  Recycle Bin as free space. The capacity test now claims only what it actually wrote, which matters: it is
  the test that tells you whether a cheap flash drive is genuine.
- **"Verify cloned data after writing" did not re-read every file**, and now says what it does check.
- **Clean traces: a stopped run was reported as a finished one, and a plain delete as a secure wipe.** The
  wipe also named disk-sanitising standards it does not implement; it now asks which method you want before
  it promises anything about the result.
- **Recovery now says when it was stopped**, instead of only how many files came back — including inside
  recovered archives.

### Fixed — screens that hid the thing they exist for

- **Recover: the one volume the screen exists for was the one it would not list.** Its retry hint was also
  gated on a counter that was treating failures as successes.
- **Cleanup gave four different answers to "what is on screen"**, depending on which part you asked.
- **Three finished tools had no button anywhere**, and the Scan page's resting advice described behaviour
  that had already changed.
- **The file-system menu stopped repeating the 32 GB FAT32 limit.** Measured: FAT32 over 32 GB works, and no
  diskpart refusal exits with code 0 — the app was reading an exit code that cannot carry that meaning. It
  now asks rather than refusing.

### Fixed — Stop

- **Stop is answered as a Stop on every path behind the Start button.** Several paths treated it as a
  failure, reported it as one, and one of them saved a log file to your Desktop on the way out.

### Fixed — Download an ISO

- **"Get latest" for Ubuntu was two LTS releases behind, and could not have caught up.** The entry had 24.04
  written into it three times over — the label, the folder it looked in, and the filename it matched — under
  a comment promising the catalogue had no versions written into it. It now reads Ubuntu's release server,
  keeps the LTS releases and takes the newest. Reported by Keith Weisshar; thank you.
- **Even inside 24.04 it served an older build than the one in the folder it was reading.** The filename
  pattern could only express three number groups, so 24.04.5.1 was invisible to it and it handed out 24.04.4.
  A test now fails the build if any catalogue entry picks up a ceiling like that again.

### Added

- **The SHA-256 check is offered where an ISO arrives.** The app always had the check, reachable only from
  two other screens — and the download screen's own warning used to tell you outright that there was none.
  When a download finishes you are now offered the check and the folder.

### Changed

- **The step numbers are gone from the interface.** Half the app had already stopped following them.
- **Sentences that point at a button now name the button**, in every language.
- **46 of the 84 English error sentences a person could actually see are translated**, four dialogs that were
  English end to end — including the one shown before erasing a drive — and the surface test's verdict now
  speaks the window's language.

### Internal

- 16 string keys nothing displayed and 272 translations with them, and 18 members nothing called, are gone —
  with rules that stop them coming back, plus a guard on the join between a string key and the code that
  fills it.
- The test suite is now 170 invariants, each one written against a defect that was present and mutation-
  tested to confirm it fails when that defect returns.

## v4.4.5 — 2026-10-10

Everything here was found by driving the app on a plain 4 GB USB flash drive — the kind of drive the person
who reported the 4.4.3 bug actually had. Five faults in one chain: each fix let the operation get one step
further, and the next fault was waiting there.

### Fixed
- **A drive could be emptied and then told the operation had failed.** Every destructive tool starts with the
  same command — diskpart's `clean` — and on a plain USB flash drive Windows often refuses it: "Access is
  denied". Measured on that stick, four times in five. What matters is the state it leaves behind: a file
  written to the stick before the refused clean was already unreachable after it, with no partition table left.
  So the tool stopped, showed a hexadecimal error code and created nothing. The person is left holding a blank
  drive and an explanation that explains nothing — the same thing that happens to someone as the bug 4.4.3
  exists to fix, arrived at by a different route.

  Eleven places began with that command: the SSD erase, Initialize, Convert MBR/GPT, Quick partition, Format,
  the full-overwrite Wipe — the very tool the SSD-erase warning sends flash drives to — writing an ISO to a
  stick, and the four USB-layout scripts. In two of them the `clean` sat inside a longer diskpart script, where
  a refusal also abandons every line after it, so the stick was left blank with nothing written on it.

  All eleven now go through one step that looks at the disk instead of reading diskpart's exit code, and that
  finishes the job rather than walking away from a drive it has emptied. When the partition table is already
  gone it carries on; otherwise it tries Clear-Disk, and then a second `clean`, because a refused clean is
  followed by a successful one — measured. Only if all three fail does it stop, and then it says so in plain
  language: nothing new was created, check the drive in Disk Management, and unplugging it and trying again
  usually clears it. In all seventeen languages.

  Two things that look like fixes are deliberately not in it, both measured dead ends on removable media:
  dropping the drive letter first (`mountvol /p`) leaves the device answering "The device is not ready" until
  it is physically unplugged, and taking the disk offline is refused outright.

- **"Disk 4 was emptied, but Windows would not give it a GPT partition table" — on a drive that was blank.**
  With the clean working, the next step stopped. An emptied disk does not have to report itself as RAW:
  measured on that stick, after a clean that removed every partition, Windows still answered MBR with zero
  partitions, and it was not a stale reading. `Initialize-Disk` refuses such a disk ("the disk has already
  been initialized"), so the app gave up and said Windows would not give the drive a table — on a drive that
  was by then blank. That sentence is what the person who reported the original bug saw.

  An emptied disk that reports the wrong style is now converted with the call that works on an already
  initialised disk, and only ever when the disk has NO partitions, so it can never rewrite the table of a
  drive that still holds something. Forcing the disk to RAW by zeroing its first sectors was tried and
  rejected: the table came back as MBR with a partition in it and every step after failed.

- **A drive that cannot TRIM no longer fails the erase.** With both of those fixed, the erase ran all the way
  to its last step and then reported "SSD erase failed" — three runs out of three — because the drive
  answered "the volume optimization operation requested is not supported by the hardware backing the volume".
  The disk had been cleaned, given a partition table, formatted, mounted, and was writable. A drive that
  cannot TRIM is not an error: it is the exact case the "the old data may still be physically present"
  warning exists for. The refusal is now caught next to the call, so that warning is what the person reads,
  not a stack trace.

- **A partition created but not formatted is now finished, not abandoned.** About one run in three, and only
  ever in a run where the partition table had to be rewritten first, `create partition primary` succeeded and
  the `format` on the next line answered "There is no volume selected" — the volume for that partition exists
  about two tenths of a second later. The drive was left carrying a volume with no file system, a drive letter
  on it, and a hex code. The SSD erase, Initialize and Format now wait for the volume to actually exist and
  then format the partition by the number Windows reports — never a hardcoded partition 1, which on a disk
  initialised as GPT is the 15 MB Microsoft Reserved partition.

- **The progress line no longer calls a flash drive an SSD.** The app warns "this drive isn't detected as an
  SSD", you accept, and the status line then read "SSD-erasing Disk 4" — asserting the very thing it had just
  denied, in all seventeen languages. It now says what the operation actually is, which is true on any medium:
  a quick format plus a TRIM.

- **The erase asks the device about TRIM instead of guessing from the bus.** The final message tells you one of
  two things: that the old data was discarded, or that it may still be physically present. That was decided
  from the model name and the bus type, and the guess is wrong in both directions. Measured on an SSD in a USB
  enclosure: the ReTrim really did discard 236 of its 238 GB, and the message still said the data might all
  still be there.

  It now asks the device — a flag from the storage stack, so unlike reading Optimize-Volume's output it does
  not change with the system language. It discriminates three ways on this bench: an internal NVMe SSD and an
  SSD in an enclosure answer yes, a hard disk in an enclosure answers no, and a cheap flash drive does not
  answer at all. That third state is why the fallback matters: an unanswered query keeps the old conservative
  guess rather than becoming a claim that the data is gone.

- **Why the rules hold this time.** The rule added in 4.4.3 searched for a line of text, and three live flows
  wrote that line a slightly different way; it passed while the defect shipped. The rules added here are
  structural: only one method in the whole app may issue a `clean` at all, whatever shape it is written in;
  the table is only ever rewritten on a disk with no partitions; the TRIM refusal must be caught next to the
  call and not by the flow's own catch; the partition is never addressed by a hardcoded number. Each of the
  six new rules was then mutated and watched go red — twelve mutations in all. One of them survived the first
  time, because the rule matched a word that also appears in a log message, which is the same mistake 4.4.3
  shipped behind; the rule now matches the command. 129 tests, 0 warnings.

### Verified on hardware
- SSD erase, driven through the app on the flash drive from a normal MBR + FAT32 starting state: four
  consecutive runs, each ending with the honest warning, a GPT table, a drive letter and a volume that can be
  written to.
- SSD erase on an SSD in a USB enclosure: unchanged, still claims the discard, which is correct there.
- Not exercised through the interface: Initialize, Convert, Quick partition, Format, the Wipe and the
  USB-layout scripts. They go through the same two shared steps, and the rules hold them, but they were not
  driven end to end on this release.
## v4.4.4 — 2026-10-10

### Fixed
- **The same fault was in three more places, and one of them was the tool for recovering from it.** 4.4.3
  said the problem was fixed everywhere. It was not. Quick partition, Convert MBR/GPT and "Initialize a
  blank / RAW disk" all emptied the disk and then asked diskpart to convert it — the same sequence that
  fails on Windows 11 26H2 and leaves a drive wiped and uninitialised.

  The third one is the worst of the three. It is where the error message, the release notes and the reply to
  the user who reported this all send people to put their drive back. On the build where the original bug
  bites, that tool would have failed in exactly the same way.

  All three now obtain the partition table with the call meant for an uninitialised disk and check that they
  got it, as the SSD erase already did. The message names the style that was refused, so it reads correctly
  for MBR as well as GPT, in all seventeen languages.

- **Quick format could quietly cap a large drive at 2 TB.** The same family, arrived at by omission rather
  than by a refused command: it emptied the disk and then created a partition without asking for a
  partition table at all. On a disk with no table, Windows makes one — MBR — so a 4 TB drive came back as a
  2 TB volume with the rest unreachable, and the operation reported success. Nothing failed, which is what
  made it worse than the crash: there was nothing to notice.

  It now decides the style, obtains it and checks it, by the same rule Quick partition uses, so the two
  tools cannot disagree: keep GPT if the disk already had it, require GPT above the 2 TB MBR ceiling, and
  otherwise MBR, which stays the friendlier choice for removable drives.
- **Why the test did not catch them.** The rule added in 4.4.3 searched for the literal text `convert gpt`.
  These three wrote `convert {style}` — a variable filled in at run time, which is `convert gpt` every time
  the user picks GPT. They passed the rule while carrying the exact defect it exists to stop. It now matches
  the interpolated form as well and rejects it outright: nothing in the source can prove the variable is
  never "gpt".

  A second rule covers the shape underneath. The helper that obtains a partition style returns whether it
  succeeded, and every caller must look at that — a discarded result is the same silent-wrong-answer shape
  as diskpart's `noerr`. Both rules were confirmed by breaking the code five different ways; none survived.
## v4.4.3 — 2026-10-10

### Fixed
- **SSD erase could wipe a drive and then stop, leaving it unusable.** Reported by a user on Windows 11 26H2
  (build 26300): the drive was emptied, then *"The disk you specified is not MBR formatted"* and nothing else — no
  partition, no volume, no explanation beyond a raw error code.

  DriveForge asked diskpart to `convert gpt` straight after `clean`. But `convert` turns an **empty MBR** disk into
  GPT, and a disk that has just been cleaned has no partition table at all, so there is nothing to convert. Most
  Windows builds wave that through; 26H2 does not, and diskpart abandons the rest of the script at the first error
  — which is why the drive was left wiped and uninitialised.

  It no longer converts. The partition table is now created with the call meant for an uninitialised disk, and
  then checked; if Windows will not give it one, DriveForge says so in your own language and tells you the drive is
  blank rather than broken, instead of failing with a hex code. Because nothing is converted any more, this does
  not depend on how forgiving a particular Windows build happens to be.

- **The same fault, found in two more places while fixing the first.** Creating a bootable VHDX hit it identically
  — measured, same error code — because a freshly made virtual disk is also uninitialised. And the Windows-To-Go
  layout would have aborted for the same reason, though there the fallback happens to be the layout it wanted.

  Worth recording why the obvious one-word fix was rejected: diskpart's `noerr` would have let the failure pass,
  and the next command then initialises the disk as **MBR**. A 4 TB SSD would have come back formatted to 2 TB and
  reported as a success. That is worse than the bug, so the partition style is now obtained and verified wherever
  GPT is actually required.

  A dead code path carrying the same pattern was removed rather than fixed — nothing called it, and leaving a
  broken example in the tree invites someone to copy it.

  Two tests now hold the rule: no cleaned disk may be handed to `convert`, and the SSD erase must verify it got
  the table it asked for. Both were confirmed by breaking the code on purpose.

## v4.4.2 — 2026-10-06

### Fixed
- **Sentences that point you at another task now use that task's name in your own language.** A few descriptions
  and confirmations say things like *"...you can restore it later with 'Restore image'"*. The name was written into
  the sentence, so the sentence was translated and the name was not: in Romanian the text sent you to *Restore
  image* while the button beside it read *Restaurează imagine*, and in Japanese to a label that simply was not on
  screen. Five strings, all sixteen languages.

  They now carry a reference to the task rather than its name, filled in from the same string the sidebar draws its
  label from. That is the point of doing it this way instead of translating the names by hand: the two cannot
  disagree again, including after a rename, in any language.

  Three tests hold it — every reference resolves to a real key, the resolved text carries that language's own label
  with no reference left showing, and no translation may name a task in English when that language renames it. The
  last one is the rule that found this, and it now passes over the whole table, so there are no others.

## v4.4.1 — 2026-10-04

### Added
- **Image a whole drive, not just one partition of it — which makes DriveForge a duplicator.** *Recover → ⋯
  → Create image of the whole drive…* reads a physical drive end to end, first sector to last, into a `.img`.
  The image that comes out goes straight back in through *Create bootable USB from a disk image* with *Write
  this image to several drives* ticked, so one stick becomes a batch of identical copies without any duplicator
  hardware.

  The existing *Create disk image* was never going to do this, and the difference is not obvious from the
  outside: it images a **volume**, which is right for recovery — you freeze one partition and carve from the
  copy instead of the drive — but a volume image holds that partition's bytes and nothing else. Write it to a
  stick and you get the files back and a drive that will not boot, because the partition table and the boot
  sector were never in the image. Reading the physical drive takes those too.

  It reuses the machinery that was already there rather than adding a second copy of it: the same reader, which
  already aligns every access to 4096 bytes as a raw device demands; the same response to a bad block, which
  retries it sector by sector, zero-fills only the sectors that genuinely fail, and reports how many — so an
  image that is partly fiction says so, on a stopped run as well as a finished one.

  Two checks are stricter than the volume version's, because the mistakes are worse. The size comes from the
  **device**, not from the volume: a stick with one 8 GB partition on a 16 GB device would otherwise be imaged
  half-way and every copy truncated mid-filesystem. And the refusal to write the image onto the drive being
  imaged compares **physical disks**, not drive letters — the letter check cannot see that `D:` and `E:` are
  two partitions of the same stick, and that mistake grows the file into its own source.

### Changed
- **The app opens on *Create Windows USB* instead of a clone task.** It is the first task in the sidebar, the one
  most people arrive for, and the only one that touches nothing until a file is chosen. The window used to open on
  *Clone to USB / external drive*, which put "the selected disk will be formatted" under the cursor before anyone
  had asked for it.

  The sidebar order did not change - *Create Windows USB* was already first in the list, only the selection landed
  elsewhere. Reordering the tasks would have moved the clone entry to the top, which is the opposite of the point,
  and would have disturbed the task indices a good deal of logic keys off.

  Startup sets the loaded task and the sidebar highlight as two separate statements, so they can disagree there and
  nowhere else - every later switch derives the highlight from the task through one mapping. A test now reads that
  mapping and requires the two startup statements to agree, so changing which task the app opens on stays a one-line
  change that cannot silently leave the wrong entry lit.

  *Remember the last task*, in Settings, still overrides this for anyone who turns it on.

- **Two options now say what they do, instead of what one would like them to do.** Both were measured on real
  media before being rewritten: a Windows 11 26H2 install USB was built from Microsoft's own ISO (build 26300,
  SHA-256 checked against Microsoft's published table) and the resulting image's registry hives were read back.
  Every value both options claim to write was there. The problem was never that they do nothing; it is that what
  they do is narrower than what they said.

  *Remove bloatware (Copilot, Teams, ads, telemetry)* is now **Apply Microsoft's privacy policies (ads,
  suggestions, telemetry)**. It writes eight group-policy values and removes no packages, so it was never going
  to remove Copilot or Teams; and Microsoft documents several of those values as honoured only on Enterprise and
  Education. The image written in that test came out as `EditionID=Core` - Home - which is the edition most of
  these USBs become, and on it the advertising-ID and Start-web-search values apply while diagnostic data falls
  back to *Required* rather than off. The Copilot value is a policy Microsoft has deprecated and does not govern
  the packaged Copilot app. The new tooltip says all of that plainly rather than burying it.

  *Bypass Windows 11 system requirements* keeps its name, because the name is accurate, but its tooltip no longer
  claims it is what lets the drive run on an old PC. It said "Only matters for a fresh ISO install", which is
  wrong twice over: this flow runs no Windows Setup at all (it applies `install.wim` directly with DISM), and an
  already-installed Windows does not re-check TPM, Secure Boot or the CPU at boot - so the drive starts on
  unsupported hardware whether the box is ticked or not. What the written `LabConfig` values are genuinely good
  for is a later in-place upgrade of that Windows, which Setup *does* appraise. The tooltip now says that.

  The progress line and the completion message moved with them: "Removing bloatware (Copilot, Teams, ads,
  telemetry)" and "Bloatware & telemetry removal applied" became "Applying privacy policies" and "Privacy policy
  settings written (several apply only to Enterprise and Education editions)". Five strings, seventeen languages.
  Nothing about the behaviour changed - the same values are written as before.

- **The language list is in an order again.** It had grown by appending, so after seventeen languages it was in
  no order at all: English, Romana, Deutsch, Francais, Espanol, Italiano, Portugues, Nederlands, Russkij,
  Polski, Turkce, Ukrayinska, then the non-Latin names, with Indonesia and العربية last because they were
  added last.
  English stays pinned at the top, where someone who cannot read the current language can find it; everything
  else is now alphabetical by the name shown in the list, so people look for their language under the name they
  know it by rather than under its English name or its code.

  The order is computed rather than typed out, which is the point: the old list was hand-ordered, and every
  language added over the years went to the end because that is the path of least resistance. An eighteenth
  language will now land in its place on its own.

  Sorting is ordinal and deliberately not culture-aware. A culture-aware sort reads the machine's own locale, so
  the same build would show the list in a different order on a Turkish or a Swedish PC; the list is the same for
  everyone instead. The cost is that the names not written in the Latin alphabet - العربية, हिन्दी, 中文, 日本語 -
  collate after the ones that are, which is at least a predictable place to keep them.

  Nobody's language changes on update, and this was checked rather than assumed: the saved setting stores the
  language *code* and the selection is recomputed from it, so the order is free to move. Three tests now hold
  this - the rendered order, that every language is offered exactly once, and that none is offered without
  translations behind it - and each was confirmed to fail when the implementation is broken on purpose.

### Fixed
- **Two result lines stayed in the language they were written in.** After an analysis, *Clean* says how much can
  be freed and *Recover* says how many deleted files it found. Both are written once, when the work finishes, and
  then simply sit there - so changing language left "About 2.0 GB can be freed." and "20 deleted files" in English
  under an otherwise translated window, next to a *Clean* button that did follow along, because that one had been
  repaired years earlier.

  Neither is remembered as a sentence now; both are recomputed from what is on screen, so there is nothing left to
  go stale. They are only refreshed while idle: during a run those same labels carry progress, and replacing that
  with a finished-looking total would be a worse lie than the wrong language.

- **Choosing a base colour while in Light mode made the window unreadable.** The base-theme presets repaint the
  window and its panels; the colour of the *text* belongs to Light or Dark. So picking one in Light mode put near-
  black panels under Light mode's near-black text, and *Reset to default* set the panels to exactly the colour the
  text was already using. The program was still running and could not be read, with no way back but restarting.

  Clicking a dark colour is a request for the dark look, so it now switches to it rather than refusing or doing
  something halfway; *Reset to default* restores the whole default appearance, mode included. Start-up had always
  refused to restore a dark base in Light mode for this reason — the buttons simply never got the same treatment. A
  test now holds both of them to it.

- **The About box had been showing the wrong version since 4.4.0 shipped.** It read "DriveForge 4.3.3" because the
  number was typed into the window by hand. It now comes from the build itself, so it cannot disagree again — and
  a bug report quoting it will no longer point at the wrong source. A test rejects a version number written into
  the window.

- **The drive-health trend line stayed in the previous language.** After a language change the whole Drive tools
  card is redrawn — but the redraw deliberately does not record a new health check, and the sentence under the
  drive's name ("checked 4× since …, status stable") was only ever written while recording one. It now carries the
  identity of the drive it describes and is redrawn with it, so it follows the language without inventing a check.

- **Changing language blanked the Drive tools card.** Open *Drive tools* and the selected drive's health reads
  "Good". Switch language, come back, and it reads "Unknown" — for the same drive, with nothing else changed. It
  stayed that way, too: the card only redraws when a *different* disk is picked, so the drive's health, name,
  serial, firmware, interface, size and recommendation all stayed blank until you selected another drive or ran a
  report.

  The cause is a trap this codebase has now fallen into three times. Translation works by walking every string key,
  looking for a control with that name, and writing the text into it. That is right for a fixed label and wrong for
  anything showing a live reading — and seven controls on that card are both a control name and a string key, so
  each was overwritten with its "Unknown" placeholder. The Pause buttons and the *Clean now* button had already
  been fixed for exactly this; the card had not.

  Changing language now redraws the card, which also brings back the cached SMART report and speed result in the
  new language.

  A test requires that redraw to happen after the translation pass, and to clear the "same disk as last time" guard
  first — without which the redraw is skipped and the fix silently does nothing. All three ways of breaking it were
  tried, including that one.

- **Light mode, your accent colour and your base colour survived exactly one restart.** Pick them, and the window
  looks right for the rest of the session — but the settings file on disk had already been overwritten with the
  stock dark blue. The next launch came up with the defaults and no sign of why.

  Start-up raises a flag meaning "the user is in control now", which exists to stop the language box's
  selection-changed handler from running while saved settings are still being restored — because that handler saves
  settings. The flag was being raised one line too early, immediately before the language was selected. So the
  handler ran, saved, and read the theme and accent while they were still at their built-in values; the saved ones
  were applied a few lines further down. The window therefore looked correct and the file did not, which is why
  this never looked like a bug in the session where it happened.

  The flag now goes up last, and the language is applied explicitly rather than as a side effect of a handler that
  start-up ought to be suppressing.

  Measured rather than reasoned: a non-default appearance (light theme, red accent, custom base) plus a Japanese
  interface were written to the settings file, the app was started once and nothing was touched. Before the fix all
  three appearance values came back as the defaults; after it, the file was unchanged and the window came up in
  Japanese — the latter being the regression the fix could have caused, since the language used to be applied by
  that same handler.

  A test now requires the flag to be raised by the last statement of start-up, so anything added later cannot slip
  in behind it.

- **Sixteen languages were still describing an older, smaller version of the recovery tool.** *Recover deleted
  files* grew from NTFS-only to NTFS, exFAT and FAT, learned to read disk images, to list existing files as well as
  deleted ones, and to preview pictures — and stopped being merely "fast", since a deep scan is not. The English
  text was updated. The other sixteen were not, so they still read "recover files from a drive (NTFS)" and promised
  a "fast, read-only scan".

  The effect was to understate the program to almost everyone who uses it: someone running the Romanian, German or
  Japanese interface with an exFAT stick was told by the app itself that it was not supported. Both strings — the
  sidebar subtitle and the panel description — are now rewritten in all sixteen.

  Nothing caught this, and that is the more interesting half. Every existing check passes on a stale translation:
  the key is present, non-empty, placeholder-compatible and in the right alphabet. So a new test looks for the one
  thing a translation cannot change — the identifiers that are never translated in any language (NTFS, exFAT,
  BitLocker, DISM, VHDX, TPM and so on). If the English names one and the translation does not, the translation
  almost certainly predates an edit to the English. It checks 864 values across 54 keys today.

  The list deliberately leaves out *Secure Boot*, *Windows To Go* and *Trusted Platform Module*: those really are
  translated (sicherer Start, démarrage sécurisé, セキュア ブート), and a rule that cries wolf gets ignored. The
  comparison is case-sensitive, which is what tells S.M.A.R.T. apart from the ordinary word in "Smart clean".

- **A healthy drive was reported as failing — but only in Chinese, Japanese and Hindi.** The same SSD, reporting
  the same status, showed a green "good for a portable Windows drive" in English and a red "this drive reports
  health problems — back up its data and consider replacing it" in those three. The drive was fine.

  The cause: health was decided by searching the drive's *translated* health label for the English word "OK".
  Fourteen languages leave "OK" inside the translation ("Stare: OK", "Zustand: OK"), so the search happened to
  work. Exactly three translate it outright — 健康：正常, 状態: 正常, स्थिति: ठीक — and in those the search found
  nothing and concluded the drive was bad. It was never a translation mistake; those three are the correct ones.

  Health is now read from the status Windows itself reports, which is English in every locale, and the translated
  label is used only for display. That also fixes everything else fed from the same source: the health card in
  *Drive tools*, the SMART table's Health row, the replacement advice, and the failure prediction.

  One of these reached disk. The health history that powers the "stable since / changed on" trend was storing the
  translated label, so checking a drive in English and again in Japanese compared "Health: OK" against "状態: 正常"
  and announced the drive had *degraded*, with a date. It now records the raw status. Existing history files stay
  readable and produce no false alarm.

  Worth stating plainly: nothing was ever blocked or put at risk. The gate that runs before a destructive
  operation reads the raw status and always did, so no clone was prevented and no data was in danger — the damage
  was bad advice, including advice to replace a healthy drive. Direction matters too: a genuinely failing drive
  was still caught in all seventeen languages, because the raw status is interpolated into that label.

  Found from a screenshot, held by tests: a sweep asserting the verdict is identical in all seventeen languages,
  and a rule that fails the build if any decision is fed the translated label again. Six deliberate breakages were
  tried against them, including restoring the original bug; all six were caught.

- **Closed a way for an ordinary program to get its code run as Administrator.** DriveForge caches its clone
  engine, wimlib, under `%LocalAppData%\DriveForge\Tools\wimlib`, and anything running as the signed-in user
  can write there without any elevation at all. DriveForge itself is `requireAdministrator`, so when a clone or
  a backup starts, it launches `wimlib-imagex.exe` out of that folder **elevated**. The integrity check that was
  supposed to cover this ran once: it hashed the downloaded archive the first time the engine was unpacked, and
  on every run after that the code simply took whatever executable it found in the folder and started it. A
  program with no privileges could drop its own binary there, wait for the owner to clone a disk, and be running
  as Administrator - and nothing would look wrong, because the check that passed had been about a file from
  weeks earlier.

  Hashing the executable on each run would not have been enough either. `wimlib-imagex.exe` imports
  `libwim-15.dll`, and Windows resolves that import from the executable's own directory before it looks anywhere
  else, so replacing the library alone buys exactly the same elevated execution while the executable still
  matches its hash perfectly. Both files are now pinned by SHA-256 and both are verified **every** time the
  engine is used.

  Two further changes make that verification mean something. The engine is located at a fixed path instead of by
  searching the folder tree for anything called `wimlib-imagex.exe` - that search returned the first match in
  enumeration order, which is an order an attacker picks by choosing where to drop the file, so the check could
  have been reading one executable while Windows started another. And each file is read through a handle opened
  with `FileShare.Read`, which denies writes and deletes to everyone else and is held for the rest of the
  session, closing the gap between "we hashed it" and "Windows executed it". That combination was measured, not
  assumed: holding both handles that way does not stop the executable running or the library loading.

  Anything that fails is not repaired in place. The folder is deleted whole and written again from the copy of
  wimlib embedded in DriveForge itself, because a directory someone has tampered with may hold more than the two
  files worth checking. Nothing about this is visible in normal use - an untouched installation verifies and
  proceeds exactly as before.

  Four tests cover it, each one confirmed to fail when the thing it guards is undone: the pinned hashes are
  checked against the archive actually embedded in the app, so updating wimlib without re-pinning fails the
  build rather than a user's clone; the library stays pinned beside the executable; the folder search cannot be
  reinstated; and the share mode cannot be widened back to one that lets a writer in.

- **BitLocker now says it cannot work on Windows Home *before* the clone starts, instead of at 96%.** Home
  carries no BitLocker management: `manage-bde` refuses with `0x8031005A`, *FVE_E_NO_FEATURE_LICENSE* — "this
  version of Windows does not support this feature of BitLocker Drive Encryption". Nothing in DriveForge had
  ever looked at the Windows edition, so the tick was offered to everyone; a Home owner chose a folder for the
  recovery key, waited out an entire clone, and was told at the end only that `manage-bde` had exited with a
  code. The warning now appears in the confirmation dialog, beside the one that already checks whether a
  security suite will block the offline registry — same lesson, same place, while the disk is still theirs.

  It **warns and never blocks**. The whole test is one registry string, `EditionID`, and a string lookup cannot
  know about an edition released after it was written, so unreadable, empty or unrecognised all mean *let it
  try*. Only the Home family is recognised as unable — `Core`, `CoreN`, `CoreSingleLanguage` and
  `CoreCountrySpecific`, which is all of it, and nothing outside that family begins with `Core`. Refusing to
  run because a lookup failed would be a worse failure than the late one this replaces.

  Translated into all seventeen languages, like every other message.

### Under the hood
- **Corrected a comment that was true for only one of the two ways the BitLocker step can fail.** It said a
  recovery-key file had already been written. That holds when `-on` fails, but the Home failure happens one call
  earlier, at `-protectors -add`, which throws before the file is created — the difference between an orphaned
  key file for an unencrypted disk and no file at all. Nothing a user sees, but the next person to read that
  catch block would have believed it.

- **The release build now refuses to run when the tag and `AssemblyInfo.cs` disagree about the version.** The
  version is written by hand in `Properties/AssemblyInfo.cs` - `GenerateAssemblyInfo` is `False`, so the SDK
  generates none of it - and nothing ever checked it against the tag being built. Tagging `v4.5.0` without
  editing that file would have published an executable whose properties still read `4.4.0.0`, which is the
  number Explorer shows, the one winget and Scoop report, and the one every scanner prints in its file-version
  block: wrong everywhere at once, and not correctable without cutting the release again.

  The check compares the tag against `AssemblyFileVersion`, `AssemblyVersion` and
  `AssemblyInformationalVersion`, and runs immediately after checkout - before the SDK is installed, before the
  tests - on the same reasoning that already put the test step ahead of the build: the job stops at the first
  red step, so a mistyped tag costs seconds instead of a published release. Three-part tags are padded to four
  before the numeric comparison, and a pre-release suffix is stripped for it but required of the informational
  version, so `v4.5.0-rc1` cannot ship as plain `4.5.0`. It only runs on a version tag; ordinary pushes and
  pull requests have no tag to contradict.


## v4.4.0 — 2026-09-30

### Added
- **Write one image to several drives, one after another.** Tick *Write this image to several drives* under
  the target list and pick the rest from the drives on screen. Each one is erased, written, checked and put
  back before the next begins, so at no point is more than one disk offline. The confirmation lists every
  drive by name, size and what is currently on it — not "8 drives selected" — with the erase warning pinned
  above the list where it cannot be scrolled out of sight, and it will not start until you tick a box that
  names the number of drives. Stop ends the whole run; Pause holds it between drives as well as inside one.
- **A result for each drive at the end, not one verdict for the batch.** The report gives every drive its own
  line — written, checked, read back different, skipped, never reached — because with eight sticks a single
  "done" is a statement about seven drives nobody looked at. The heading is a count, and a drive Windows
  could not bring back online is named, which the old code silently swallowed behind a green dialog.
- **Drives that report no serial number are told apart by the port they are plugged into.** Sticks out of one
  bulk pack share their model, their size and, very often, an empty serial — so DriveForge now reads the
  device path as well, and refuses a target it genuinely cannot identify rather than guessing. This also
  strengthens the identity check that stands in front of every destructive operation in the app, not just
  this one.

### Changed
- **The read-back check is now a box you tick before the write, not a question asked after it.** The old
  dialog appeared once the write was already over — by which time an unattended run had nobody at the
  keyboard, so the question sat there and the verification never ran. It is on by default; untick it to skip.
  This also removes the last English-only dialog on that task.
- **"Eject the drive when finished" is now visible when writing an image.** It was being read on that task
  while living in a section the task hides, so the drive ejected, or did not, according to whatever was left
  ticked during some other job.

### Fixed
- **A disk left offline by a crash during an image write is brought back at the next launch.** If the app was
  killed, or the power went, between taking the disk offline and putting it back, Windows simply kept hiding
  the drive with nothing on screen to explain it. The drive is now recorded by device path — not by number,
  which points somewhere else entirely after an interrupted run — and re-onlined on the next start.

### Fixed — second pass, from running every task against real hardware

- **A security suite that blocks offline registry access no longer wastes the drive first and explains nothing.**
  Everything that personalises an image after it is written — the portable-Windows flags, the Windows 11
  requirement bypass, the local-account bypass, bloatware removal — needs Windows to mount a registry hive out
  of the target, and `bcdboot` needs it to create the boot record. Some security products refuse that
  machine-wide, and `reg` reports the refusal as *"The filename or extension is too long"*, which is true of
  nothing involved. DriveForge now asks the question **before** the confirmation that erases the disk, in the
  same dialog, and says what will be missing if you carry on. During the run the optional settings are skipped
  rather than fatal, and the completion message names what did not get applied instead of only saying
  "finished". Measured: the task used to die at 86%, after a four-minute image apply and before a single boot
  file was written, leaving a drive carrying a complete Windows that could not start.
- **When Windows will not write the boot record, the message says so in words.** `bcdboot` reported its refusal
  as *"exited with code 183"* followed by sixty lines of trace with the one useful line buried in the middle.
  The known cause is now named, along with the fact that the drive will not boot; the trace stays in the log.
- **The disk pickers no longer put this PC's own internal drive first.** The list is sorted to leave a drive
  that is safe to erase at the top, but the test for "external" counted anything on SATA, and any model name
  containing "SSD" — which is how internal drives describe themselves. On the machine this was found on, the
  pre-selected target for *Create Windows USB*, *Clone*, *Restore*, *Format* and *Wipe* was the internal 954 GB
  NVMe. Only the bus a drive is attached by counts now.
- **A recovery that comes back empty says so.** Nine deleted files were recovered with the right names, the
  right sizes and not one byte of content: the drive had already erased the blocks, as an SSD does within
  seconds of a delete. DriveForge reported "Recovered 9 of 9 files" and left the user to find out by opening
  them. Files that come back entirely empty are now counted and named in the result — separately from partial
  ones, because a full-length file of nothing is not a partial recovery.
- **The time remaining is no longer quoted from a speed that no longer exists.** A 74-minute clone ended by
  announcing *"Remaining: 06:47:35"* two minutes before it finished: the copy was over and the run was applying
  permissions, which moves no data, so the trailing average had decayed and the arithmetic did the rest. When
  nothing has moved for a whole window there is no current speed, and the estimate now falls back to elapsed
  time against progress — six minutes for that same sample — or says nothing at all.
- **A finished download no longer claims to still be downloading.** The status line kept reading
  "Downloading … (100%)" for as long as the window stayed open; measured fourteen minutes after the file was
  complete and its size verified.
- **Stop and Pause are back on the three screens that hid them.** *Download an ISO*, *Multi-boot USB* and
  *Export to VHDX* all run work that checks for Stop the whole way through — a multi-gigabyte download, the
  Ventoy fetch, a whole-PC export — and all three collapsed the buttons, leaving killing the app as the only
  way out. (*Clean traces* had already hit this and un-hidden the button for itself; the other three were
  missed.)
- **Twenty-one pieces of the interface that never translated.** The **OK** and **Cancel** buttons of the three
  hand-built dialogs — used about thirty times between them, in front of choosing which disk to erase, which
  partition operation to run and which firmware to boot with — were English string literals in all seventeen
  languages. So were fourteen dialog titles, nine of which already had a translated key sitting unused in the
  string table. So were five live status lines, including the whole visible state of the ISO downloader and the
  line a clone shows for its first several minutes.
- **Three more things a screen reader could not read.** *Export to VHDX* was the one sidebar button with no
  name at all, and the rows of every action menu in the app — including the one that picks which disk to erase
  — had none either, because their content is a layout of text blocks rather than text.
- **Two claims in the README that were not true.** The system disk is not hidden from the target list; it is
  listed last, marked *RUNNING WINDOWS (no format/erase)*, and refused by every task that erases. And the task
  is chosen from the sidebar, not from a dropdown that has been collapsed for some time.

### Fixed — third pass, from the partition tools and a read of the flows hardware could not reach

- **A Stop during the multi-boot engine download was accepted on screen and then thrown away — and the drive
  was erased anyway.** The download is not a child process, so Stop took the no-process path, said
  *"Stopping…"* and set the flag; the setup code then cleared that flag on its way past and handed the whole
  disk to Ventoy. The user's abort was acknowledged and their data erased in the same breath. Honoured now,
  before anything is touched.
- **A recovery read that fails part-way keeps what it rescued.** A short read kept its partial file — the code
  says why, and it is right — but an *exception* deleted every byte already written and reported the file as
  unrecoverable. Those are the same situation, a dying drive, and it is the one this tool exists for.
- **Verification no longer excuses a target it could not read.** The content check reads the source and the
  freshly written file; when either throws it was filed as "unverifiable protected source file", which the
  caller explicitly treats as *not* an error. So a bad block on the drive just written — the precise failure
  the option exists to catch — came back as a clean clone. Which side failed is now established before the
  verdict.
- **The saved clone report no longer grades itself more kindly than the app did.** It computed its own verdict
  from eight checks while the app weighed thirteen, omitting a failed BitLocker request, a raw copy that
  dropped files, regions zero-filled from unreadable source sectors, and both kinds of stop. A clone the app
  had just called *needs review* was written to the Desktop as **"Result: pass"** — and the report is the part
  that outlives the dialog.
- **The same report no longer claims every file was byte-compared.** It said so, and then concluded "no silent
  corruption detected". What actually happens is a presence-and-size check on every file plus a byte-compare
  of the boot-critical ones and one in eight of the rest. It now says that, and the verdict claims only what
  those checks can support.
- **A stopped search for lost partitions says it was stopped.** The scan exits early on a Stop and on its
  128-find cap, and returned the partial list either way — so pressing Stop on a four-terabyte disk produced
  *"No partition signatures were found"*, the most load-bearing negative answer this tool gives, about a disk
  that had been read to three percent.
- **A large but nearly-empty .vhdx is no longer refused as too big.** The space gate measured the image
  *file*, and a fixed-size VHDX's file is its full provisioned size. The restore code says exactly this in its
  own comment and defers the check to after the attach, where the real used size is known; the gate that ran
  first made that unreachable.
- **A restore no longer reports driver injection and debloat done by an earlier run.** Those counters were
  reset only inside the USB-creation flow, but the completion dialog that reads them is shared with all three
  restore paths — so restoring an image after building a USB in the same session announced *"Drivers from this
  PC: 12 package(s) added"* about a run that injected nothing.
- **Closing the window mid-run no longer leaves the machine holding the pieces.** A backup, a clone and a VHDX
  export each take a VSS snapshot and map it to a drive letter, and the backup stages into a `.wim.dfnew`.
  Closing the window is allowed and kills the work — but it also skips the cleanup, so the snapshot stayed
  registered, the letter stayed mapped (Explorer showing a phantom second copy of Windows), and a partial file
  of up to half the used space sat on the backup drive that nothing would ever resume or remove. All three are
  now undone on the way out.
- **Two partition tools spoke for a different tool.** *Delete a partition* on a disk with no volumes answered
  "This disk has no formatted volumes **to check**" — the file-system checker's sentence, shared with *Resize*
  and *Set active*. And *Grow* with no free space after the partition ran DiskPart and surfaced *"The system
  cannot find the file specified"*, then offered to file a bug report; it now says there is no unallocated
  space immediately after that partition, and why that is the only space it could use.
- **The confirmation lists the two options it was leaving out.** *Remove bloatware* and *Add this PC's drivers*
  both ran and both change the image — one removes apps, the other injects driver packages — and neither
  appeared in the summary shown immediately before the disk is erased.
- **Three more pieces of English in the interface**: the drive summary and the drive-tools title said
  "Disk N" in every language, and the health report left the previous operation's progress row on screen —
  measured reading "Progress: 100.0% (5.7 / 5.7 GiB)" underneath a health check that had copied nothing.

### Fixed — fourth pass, from restoring a real 88.6 GB backup of this PC

- **A restore that cannot write the boot record now says so in words.** Five flows make a drive bootable and
  all five end at `bcdboot`, whose failure is an exit code followed by sixty lines of BFSVC trace. Exactly one
  of them — Windows To Go — translated that into a sentence; the other four, **including both restore paths**,
  showed `bcdboot.exe exited with code 1` and the trace. Restore is the flow someone runs standing in front of
  a PC that no longer starts, and the failure is not hypothetical: where security software refuses to mount a
  new boot store, `bcdboot` fails this way every time, against a freshly formatted partition. All five now give
  the same sentence — the drive will not boot, everything else was copied — and name the antivirus when that is
  what happened. A rule in the test suite fails the build if a new flow ever calls `bcdboot` directly again.

- **A finished operation no longer follows you around the app.** The progress row describes the operation that
  wrote it, not the page you are looking at — but leaving a page carried the last run's finished bar along.
  Measured: after securely shredding seven files, *Create Windows USB* opened with a full bar reading
  **"Progress: 100.0% (1.0 / 1.0 GiB)"**, about work that page had never done, beside an elapsed time of
  `00:00:00`. Eighteen flows cleared the row themselves and the shredder did not, so it is now cleared at the one
  point every navigation passes through — which retires the whole class rather than one flow's share of it. An
  operation that is still running keeps its row: navigating away mid-run is allowed, and its progress follows.
- **The shredder stops claiming it overwrote a gigabyte.** Its progress total was floored at 1 GiB — a sensible
  default for whole-disk work, wrong for a handful of files — and completion pins the counter to the total, so
  erasing 2.9 MB ended on *"100.0% (1.0 / 1.0 GiB)"*. From a tool whose entire job is overwriting, that is the
  one number it must not invent. It now uses the real size, and because the size is only shown above 0.5 GB, a
  small shred simply omits it; the bar is pinned directly at the end so it still reads 100% when it finishes.
- **The progress row follows the language.** Seen on screen in Arabic: the whole window had mirrored and every
  label had changed script, while the row underneath still read *"Progress: … | Elapsed: … | Remaining: …"* in
  English. The translation existed in all seventeen languages — the row is written from code, and the routine
  that repaints code-written text after a language change did not know about it.

- **A restore no longer ends by announcing "USB creation finished."** An 88.6 GB backup of this PC was
  restored onto a drive, and the completion dialog said a USB stick had been made. The dialog is shared by
  every job the Start button dispatches and already varies by mode elsewhere; the headline simply never did.
  Someone who has just restored a dead machine's backup should not be told they made a USB stick.
- **The progress bar stops walking backwards at the end of a long copy.** The copy phase advances through the
  40–82% band while each stage change sets the bar to a fixed value — and the stage that follows the copy was
  pinned at 80%, below the band it was leaving. Measured on a 49-minute restore: 82% → 80%. Every other flow's
  post-copy stages already sat at 84, 86, 88, 90 and 95; the clone and the restore were the two exceptions.
- **A restore's remaining time is computed from the image, not from a multiplier.** The total was the
  *compressed* file's size × 1.8 — 159.5 GiB for an image that wrote 141.2 GB — so the bar could never reach
  the top of its band and the countdown swung between "8:05:00" and "1:37" during one copy. The image's own
  uncompressed content size is read six lines earlier for the capacity check; it is now used here too.

### Fixed — fifth pass, from an adversarial review of everything the testing changed

Every change made during the testing above was then reviewed by eight independent readers, one per area, and
each finding was put to three more readers whose job was to refute it. Thirty-two claims were raised; ten
survived, and they reduce to these. Three of them were defects introduced by the fixes themselves.

- **Polish told users a partition could `rosнąć`.** The word is *rosnąć* — the third letter was a Cyrillic **н**
  (U+043D), which renders as a Latin *n* and is not one. One character, in one string, invisible to the compiler
  and to every key-parity check.
- **Six Romanian strings were written in the wrong alphabet.** They used the Turkish cedilla *ş/ţ* where the
  other 629 Romanian strings use the comma-below *ș/ț* the language actually takes — several mixing both inside
  one sentence — and one misspelled the pluperfect *ștersese*. Both of these now have a rule: every language
  block is checked against its own alphabet, and the build fails on a letter that does not belong to it.
- **Changing the language no longer erases a failed run's verdict.** Three flows deliberately leave their result
  in the progress row after the run ends — *"Failed after 12:04"*, or a stopped surface test's partial bar that
  the dialog beside it refers to — and each takes care that nothing later can wipe it. The repaint added for
  Arabic blanked all of it to *"0.0% | 00:00:00"*, turning a failed run into an idle one. A running operation
  still follows the language; an idle row is left alone.
- **A clone no longer leaves the window's close handler working against dead state.** The clone records its
  shadow copy so that closing mid-run can still undo it, and its cleanup deletes the snapshot but never said so
  — the other two flows that do this were paired correctly, the clone was not. Closing the window any time after
  a clone then spent up to twenty seconds blocking on a snapshot that had been gone for hours.
- **The last dialog before a disk is erased no longer promises work that will not happen.** *Remove bloatware*
  and the two driver-injection options are hidden and disabled when the mode changes, but never unticked — so
  ticking them to build a Windows USB and then starting a **restore** listed them in the final confirmation,
  about a flow that never applies them. The summary now lists an option only when the mode can actually run it.
- **A finished export reports the size it wrote.** The progress total is an estimate — the used space of `C:` —
  and the engine skips the pagefile, the hibernation file and the temp tree, so on a real run it read 418.7 GiB
  for an image holding 219.7 GiB. Measuring beats estimating once the copy has stopped, and the measurement was
  there all along.

### Fixed — sixth pass, from installing the multi-boot engine for real

- **The multi-boot drive picker now says which of the disks it lists is not a removable drive.** It asks
  *"Choose the USB drive to use as a multi-boot drive"* and then offers every disk that is not the running
  Windows — on the machine this was found on, that meant the internal 954 GB NVMe appeared in the list, and on
  an ordinary PC it means the second internal drive with the user's data on it. Two things were already right:
  removable drives sort first, so the default selection is safe, and the confirmation that follows names the
  disk, its size and its contents before anything is erased. What was missing was any way to tell, *in the list
  itself*, that one of those lines is an internal disk. Each one that is not removable now says so.

### Added

- **The app can point at its own source.** DriveForge is GPLv3 and had exactly two outbound links, Ko-fi
  and the bug form; neither led to the code. *Settings → About & support* now offers **View the source on
  GitHub**, so anyone running it can reach the repository, the licence and every release without being
  told where to look. Translated into all seventeen languages, like every other button.
- **The winget manifest for this release, kept in `packaging/winget/`** beside the code it describes.
  DriveForge has been installable with `winget install ForgeLabsSoft.DriveForge` since July 2026; each
  release is a pull request adding one version folder, and the copy that was submitted now lives in this
  repository instead of only in Microsoft's. It validates cleanly, and its hash was checked against the
  binary the release build actually published rather than a local one.

### Under the hood
- The write, verify, re-online and eject sequence now exists in exactly one place, and the parts that must
  happen once per run rather than once per drive — the busy state, the stopwatch, the progress total, the
  completion chime — are owned by the code that runs the queue. A second copy of that sequence is what the
  previous release spent a day removing from seventeen other flows.
- The two checks that erase a disk on this task are now covered by the invariant suite, which had never
  looked at this flow at all. 21 new strings in all 17 languages; one dead string removed.
- Four new checks, each one written after the defect it catches: every sidebar button must carry a
  screen-reader name, no button built in code may have a caption typed into the source, no status line may
  be written in English from the code, and the machine's own internal drive must never rank as "external".
  27 further strings in all 17 languages.

## v4.3.3 — 2026-09-28

### Fixed
- **A failed operation no longer leaves the progress bar claiming it is still working.** When one ended with an
  error, the bar kept its last percentage and the line beneath it went on advertising a "Remaining" time that
  would never move again — directly above the dialog explaining the failure, with the Windows taskbar still
  showing a green progress bar underneath. The row is now cleared the moment the failure is known, before the
  dialog appears, and the elapsed time it reports is how long the work actually ran rather than how long the
  dialog was left on screen. This covers recovering files, recovering into a zip, imaging a drive, the surface
  test, exporting a bootable VHDX, moving a partition on both MBR and GPT disks, scanning for lost partitions,
  and setting up multi-boot.
- **A failed multi-boot setup no longer leaves "Setting up multi-boot engine on Disk N..." on screen** — including
  when it stops for a reason that is not an error at all: the target disk changing identity while the engine is
  still downloading.
- **An operation that keeps its progress bar after a failure no longer quotes a "Remaining" time beside it.**
  Wiping, shredding, backing up, writing an image and the capacity test deliberately leave the bar where the
  failure found it — on a destructive operation that number is the only thing on screen saying how far the write
  got — but the estimate next to it was still being calculated, and froze into a countdown that would never move.
  The bar stays; the estimate goes.
- **Two exits that are not errors no longer leave the app saying it is working.** Writing an image and formatting
  both stop before they start if the target drive turns out to have changed identity in the meantime; the status
  line survived that, and for formatting it survived a completed run too.

### Under the hood
- **Every build warning is gone — 299 of them, down to zero, with nothing about the app changed.** Most (288)
  were nullable annotations sitting in files that had no nullable context; the project now switches that context on
  without switching on the nullable warnings, which makes the existing annotations legal without moving a single line
  of code. The rest were genuine leftovers: the WindowsDesktop SDK reference that has not been needed for years, two
  failure flags that were set and then never read, a progress-throttle field that had lost its reader, an always-zero
  addend in the file-carving size table, and a deliberately fire-and-forget screen update that now says so out loud.
  Each site was first examined for a missing check hiding behind the warning, rather than simply silenced — and the two
  real defects that search turned up are left for their own fix, since they change behaviour.

## v4.3.2 — 2026-09-17

### Fixed — a regression in v4.3.1
- **Secure shred stopped erasing OneDrive, deduplicated and CompactOS-compressed files.** The v4.3.1 fix that
  stopped shred following symbolic links tested the wrong thing: the "reparse point" attribute marks a whole
  family of files, not just links, and OneDrive Files On-Demand placeholders, NTFS-deduplicated files and
  CompactOS-compressed files all carry it while being perfectly ordinary files. Shredding a folder of them
  reported "Nothing selected"; in a mixed folder they were left out of every count and then deleted without
  being overwritten, while the summary said the folder had been securely erased. Only genuine symbolic links
  and junctions are skipped now, and one picked directly is reported as skipped rather than silently dropped.
- **Stop no longer hangs the streaming clone.** Stopping it broke the pipe between the two copy processes and
  left one of them waiting forever, so the operation never ended.
- **Stop works when the step it was going to interrupt has just finished.** It previously did nothing at all in
  that case — the operation carried on with no sign the button had been pressed.
- Pausing the clone no longer makes the app warn that the drive has stalled.
- A disk image you stop part-way now tells you if it also had to skip unreadable sectors.
- The progress bar during a FAT32 / exFAT recovery scan no longer jumps to 100% on the first folder.
- Switching language no longer wipes the result line left by a stopped surface test.

### New
- **The "bootable USB from an image" task now accepts raw disk images**, not just ISOs: `.img`, `.bin`,
  `.raw` and `.dd` can be selected in the file picker or dropped onto the window, and dropping one switches
  to that task automatically. The write engine always could do this — it copies bytes straight to the drive
  without looking at the file — the file picker simply never offered them. Suggested by a user.
- The same picker no longer offers `.wim` / `.esd` for that task. They are file-level archives: written to a
  drive raw they produce nothing bootable, so offering them there could only waste someone's time.

## v4.3.1 — 2026-08-31

Re-cut on 2026-08-31. The build first tagged v4.3.1 on 2026-08-30 was replaced before anyone had
downloaded it, so this tag is the only v4.3.1 that ever reached anyone. It carries everything below plus
the original v4.3.1 changes further down this section.

### Fixed — found by a code audit of everything since v4.3.0
- **The progress bar along the bottom of the window is no longer cut off by the window edge.** The bottom bar
  had a fixed height that its own contents outgrew whenever the "pick a drive first" hint was showing, so the
  bar's lower rounded edge was drawn past the bottom of the window and the percentage sat on what looked like a
  truncated control. The bar now keeps a small margin below it, and the bottom strip grows instead of clipping
  when that hint appears or wraps onto a second line in a narrow window. Cosmetic only — nothing about how an
  operation runs has changed.
- **A surface test you stop part-way no longer leaves a countdown that never counts down.** The stopped scan
  keeps its honest partial percentage on screen, as before, but the "Remaining" estimate beside it is now blank
  instead of frozen at whatever it happened to say when you pressed Stop.
- **Resuming a deep scan starts the progress bar where the scan actually resumes.** It used to inherit the bar
  from whatever ran before it, so a resume after any completed operation showed a full bar and "100%" from its
  first second to its last, with no time estimate at all for the whole scan.
- **Six pieces of the window stayed in English after switching language.** The task heading at the top of the
  panel, the administrator badge, and the progress line under the status text kept whatever language was active
  when the app started; the two clone-engine checkboxes ("Use the Microsoft engine (DISM)" and "Fast Clone") had
  no translations at all and were English in all 17 languages. The descriptive paragraph in the Export VHDX
  panel had never been translated either. All are now translated and follow a language switch immediately.
- **Buttons no longer clip their own captions in longer languages.** Nineteen buttons had a fixed width chosen
  for the English text, so German "Laufwerk prüfen" rendered as "Laufwerk prü" and "Sicher entfernen" as
  "Sicher entferne". They now grow to fit their caption and keep the old width as a minimum, so the layout is
  unchanged in English.

### Also in v4.3.1 (from the 2026-08-30 build)

Safety fixes to confirmation dialogs, a translation fix on the recovery warning, and the project's first
automated test suite.

### Safety
- **Pressing Enter on a confirmation dialog no longer triggers the destructive action.** Nine dialogs had no
  explicit default button, so Windows focused the first one — meaning Enter or Space confirmed instead of
  cancelling. Affected: erase free space, capacity test, grow/create partition, set active partition, test boot
  (which takes the disk offline and boots a guest OS that writes to it), overwrite a downloaded ISO, CHKDSK
  repair, and closing the app during a running operation (which killed the running tool mid-write). All of them
  now default to Cancel/No.
- **Fixed a reentrancy hole in Shred and Surface test.** Both checked a "something is already starting" guard but
  never set it, so the guard did nothing. During the file picker and confirmation dialogs — 49 lines of the shred
  flow — a second destructive operation could be started on the same disk. Both now hold the guard for the whole
  flow.
- **The "you are recovering onto the same disk" warning was misleading in 15 languages.** This is an OK/Cancel
  dialog where OK writes onto the very disk being recovered. English and Romanian spelled out what each button
  does; the other 15 languages had been translated as a flat refusal, with no indication that OK proceeds anyway.
  All 15 rewritten to state the risk, the recommended alternative, that you may continue if it is your only disk,
  and what each button does.

### Fixed
- German text on that warning used informal address, out of step with every other German dialog, and called an
  SSD/USB drive a "hard disk".
- Arabic: the button legend on that warning displayed mirrored relative to the actual button positions.
- Turkish text said "the files you rescued" rather than "the files you are trying to rescue".
- Pause buttons lost their state when the language was switched: while an operation was paused, the button that
  resumes it reverted to reading "Pause". The Clean panel's button likewise lost its computed size.
- The engine checkboxes (Microsoft DISM / Fast Clone) no longer appear when installing Windows from an ISO —
  they only ever applied to cloning, and did nothing there.
- Installing from an ISO no longer shows the "you may need to reinstall your antivirus" note. That note is about
  restoring a clone of an existing PC; a fresh install from a Windows ISO has no antivirus on it.
- Removed two unused, half-translated internal strings.

### New — reporting a problem
- **Added a way to report problems**, since until now nothing in the app pointed anywhere: *Settings → Report a
  problem*, plus an offer after a failed operation and a pointer in the crash dialog. It opens either the bug form
  on GitHub or an email to `support@forgelabssoft.com`, with your app and Windows versions already filled in.
- **Nothing is submitted until you send it yourself** — there is still no telemetry and no automatic crash
  reporting. The GitHub link deliberately carries only the version and Windows build: error messages in this app
  quote full file paths, which on Windows contain your account name, and GitHub issues are public. The email
  option does include the error text for you to review first, with your profile path replaced by `%UserProfile%`.
- The offer after a failure is deliberately quiet: it never appears when *you* pressed Stop, never during a
  background disk rescan, never in unattended scheduled runs, and at most once per operation.

### Under the hood
- **Added an automated test suite** (79 tests, runs in about a second) covering the pure logic, all 17
  localizations (key parity, placeholder counts, duplicate keys, structural drift) and the project's own code
  invariants. It runs on every push and blocks a release if it fails. Four of the fixes above were found by it on
  its first run.
- Added a manual hardware-test checklist for the parts that cannot be automated.

## v4.3.0 — 2026-07-26

A large safety and reliability pass across every feature in the app, plus a new keep-awake
behaviour and the removal of the wipe "certificate" feature.

### Removed
- **The Wipe "Certificate of Data Erasure" has been removed.** DriveForge is not an accredited
  certification body, and generating a certificate implied a level of formal assurance the
  project isn't in a position to offer. Wipe itself is unchanged — it still securely overwrites
  the drive — it just no longer offers to produce a certificate afterwards.

### New
- **The PC no longer goes to sleep or hibernates while an operation is running** (wipe, clone,
  backup, scan, download, etc.) — the display can still turn off. This cannot override a sleep
  you initiate yourself (lid close, power button, Start > Sleep), and on a laptop running on
  battery with Modern Standby, Windows still forces sleep about 5 minutes after its own timeout;
  plug in for long jobs.
- Progress reporting is more accurate: several operations (Wipe, raw ISO write + verify,
  capacity test, Shred) could finish with the bar and percentage stuck around 89% and a
  stats line quoting a bogus total instead of showing 100% / the real size.

### Safety fixes (data-loss / false-success prevention)
- **File Analyzer**: duplicate/large-file deletion now goes through Windows' own delete
  confirmation (with the "this can't be undone" warning) instead of silently bypassing the
  Recycle Bin for files too large for it or on drives without one; a protected/master folder
  set *after* a scan is now honored; Undo now actually restores files (it previously failed to
  match filenames with extensions hidden); a file that was both a "largest file" and a
  duplicate-set's last copy can no longer be deleted from both grids at once.
- **Multi-Boot USB (Ventoy)**: re-verifies the target disk right before the wipe (a disk can
  renumber if a drive is unplugged/replugged during the multi-minute download), verifies the
  downloaded Ventoy tool is digitally signed before running it elevated, and no longer reports
  success or failure incorrectly around timing edge cases.
- **Disk erase tools**: Shredding a folder that contains a junction/symlink no longer follows it
  onto another drive; "SSD Secure Erase" no longer claims blocks were discarded on media that
  doesn't actually support TRIM (HDDs, most USB flash drives, some USB-bridged SSDs); FAT32
  formatting over 32 GB (which silently fails) is now blocked up front instead of reporting
  success on an unusable drive; Shred now also overwrites alternate data streams, not just the
  main file content.
- **Partition tools**: an interrupted overlapping partition move could previously corrupt data
  with no way back — there's now an explicit warning plus an automatic backup of the partition
  table before the move; Resize no longer reports success when the resize was actually declined.
- **Diagnostics (Health / SMART / Surface scan / Speed test)**: a failing drive could be reported
  as healthy in several cases (a stale cached report, a matching-substring bug that read
  "Unhealthy" as containing "healthy", a surface scan that stopped on the first bad read and
  called the rest of the drive fine); the Speed test — which writes to free space — now discloses
  that and asks first, since those are exactly the clusters a Recovery scan might need.
- **Clone, Restore, Export VHDX, Backup-to-image**: all four now correctly flag a run as
  incomplete instead of reporting full success when files are skipped or a step fails partway
  (previously only some of these were checked); restoring a backup now validates the saved image
  and checks capacity honestly before wiping the destination; backing up now writes to a
  temporary file and swaps it in only after the new backup is verified, so a failed backup can
  no longer destroy a good existing one.
- **Create Windows USB**: fixed BitLocker failures being silently swallowed and reported as
  success, 32-bit/ARM64 images not booting on UEFI, and a double-click launching two destructive
  operations on the same disk at once.
- **Download ISO / Verify ISO checksum**: fixed picking the wrong (older) release when several
  point releases exist, a truncated download being saved as if complete with no warning, and
  common checksum-paste formats (a filename attached, a `sha256:` prefix, a whole checksum-list
  file) being flagged as "does not match" on a perfectly good image.

### Other fixes and improvements
- Fixed the nav-sidebar "Clone to USB / external drive" label getting cut off mid-word in every
  language.
- Fast Clone is now the default cloning engine (was DISM); its warning text no longer mentions
  antivirus, and cloning now shows a single format-confirmation prompt instead of two.
- The Desktop clone report is now only created when something needs a second look — a clean
  successful clone no longer leaves a folder + text file behind.
- The progress bar now resets properly after pressing Stop on any operation (previously stuck at
  its last position on most of them).
- Selecting Wipe no longer makes the Drive-tools overview card spuriously repaint as if you'd
  clicked Health.
- TestBoot (boot a physical disk in a VM) now protects against targeting the wrong disk, no
  longer strands a disk offline silently on a script error, and recovers automatically if the
  app is closed or crashes mid-session.
- Numerous smaller correctness fixes in the raw NTFS clone/recovery engine shared by Clone,
  Export, Restore and Recover (bounds-checking on malformed filesystem records, alternate data
  streams on hidden/system files and directories, 4Kn sector alignment).

## v4.2.0 — 2026-07-13

Adds faithful backup-image restore and completes the multi-language coverage.

### Backup & restore
- **Restore from a VHDX backup** (made by *Export VHDX*) now writes the image back to a drive *faithfully* — using the same raw engine that makes *Clone This PC* an exact copy (preserving apps, permissions, hardlinks, reparse points and alternate data streams). Verified end to end: the restored drive boots on real hardware.
- The backup image is now attached through the **native Windows Virtual Disk API** instead of scripting an external mount — it is read-only, cleans up any leftover mount automatically, and can never leave the image file locked.
- Restore reliability fixes: correct handling when Windows auto-assigns a drive letter to the mounted image, the right Windows volume is chosen inside multi-partition images, and the target is only formatted **after** the image is confirmed readable.

### Language
- **Full 17-language coverage**: every remaining stage/status message and completion dialog on the backup / clone / restore screens is now translated, so a chosen language shows no leftover English.

### Under the hood
- Renamed the project internals throughout (no functional change).
- Numerous smaller reliability fixes across the imaging paths.

*This release also carries the safety + reliability work listed under v4.1.2 below, which had not yet been published as a download.*

## v4.1.2 — 2026-07-04

A large safety + reliability release. DriveForge writes whole disks, so this focuses on
never doing the wrong thing, and on being clear about what is happening.

### Safety (data-loss prevention)
- Destructive confirmation dialogs now default to the **safe** button (Cancel/No), so pressing Enter never erases a drive by accident.
- Every destructive write now **re-verifies the target disk's identity** (size + serial) immediately before writing — Windows can renumber disks when a drive is unplugged/replugged between the scan and the click. Covers wipe, format, secure-erase, raw ISO write, and the partition tools (Initialize, Convert, Move, Delete, Quick-partition).
- **Refuses to write when the source file is stored on the target disk** (raw ISO write and image restore) — this used to be able to destroy the very file being written.
- **Restore now verifies the backup image's integrity *before* formatting the target** — finding a corrupt backup after erasing the destination (a dead-PC recovery) was the worst possible ordering.
- Pressing **Stop during secure file-shred** no longer deletes the partially-overwritten file (that would lose it *and* leave its data recoverable).
- Scheduled/unattended clone now matches the target drive by **serial number** (not just name+size) and never targets the system disk.

### Cloning a PC
- **Detects your active real-time antivirus** (any vendor, via Windows Security Center) and warns before cloning that it can drastically slow the process — with a clear choice to pause/exclude it. DriveForge never touches your antivirus itself.
- Skips antivirus data/quarantine folders and developer caches (NuGet/npm/pip/cargo) during capture — these are self-protected or huge and slow the imaging engine.
- Clearer live status: distinguishes **"engine busy (high CPU)"** from **"drive stalled"**, and no longer looks frozen during the normal scan phase.
- Disables legacy 8.3 short-name generation on the target for a faster many-file apply.
- Antivirus temporarily disabled on the clone for first-boot app repair is now **re-enabled automatically and reliably**, and is left untouched on the Windows-To-Go path (which has no auto-restore).

### Reliability & correctness
- Added a global crash handler that saves a crash log to `%LocalAppData%\DriveForge\crash.log` and shows a clear message instead of vanishing.
- Progress/speed/ETA parsing is now culture-invariant (was breaking on comma-decimal locales).
- Drive health no longer shows a **Warning** drive as healthy just because its status text also contains "OK".
- Recovery deep-scan bounds its memory like the other scanners; disk read-back verification no longer reports a genuine drive as **FAKE** on a short read.
- Partition-tool success is now reported correctly on non-English Windows (no longer keyed off the English word "successfully").
- Numerous smaller fixes: settings-file robustness, first-run language matching your OS, safe stop/pause flags, resource disposal.

### Build & trust
- Self-contained single-file build is now compressed (smaller download).
- Releases now carry **GitHub build-provenance attestation** — verify with `gh attestation verify DriveForge.exe --repo ForgeLabsSoft/driveforge`.

## v4.1.1 — 2026-06-28

- First open-source (GPL-3.0) release built from public source via GitHub Actions, with SHA-256 checksums.
