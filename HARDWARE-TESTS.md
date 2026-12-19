# What needs a real machine, and when to repeat it

Most of DriveForge is tested without hardware (`.\tools\verify.ps1`). This page lists what is **not** fully covered that
way, so that after changing a feature you know what to try on a disposable disk before shipping. It records only what has
actually been done; an empty "last tried" means "no record", not "fine".

**Rules for every row:** use a disposable USB stick or a virtual disk, never a disk with data you care about. Check what a
disk number refers to before anything runs (numbers change). Do not run these in CI.

## Covered by the elevated tests (virtual disks, run through `tools/admin-worker.ps1`, job `engine-tests`)

These create, format and delete their own virtual disks in the temp folder and are skipped unless the worker sets
`DF_ADMIN_TESTS=1`. They need an administrator. Run them after changing the feature named in the first column.

| Feature | What the elevated test does |
|---|---|
| Fast Clone | reproduces every kind of file (`FastCloneReproducesEveryKindOfFile`) |
| File recovery | an NTFS scan finds a deleted file; a lost-partition scan on a 4K-sector disk |
| Image of a volume | the image covers the whole FAT32, exFAT and NTFS partition |
| Partition move | a moved MBR partition, and a moved GPT partition on 512-byte and 4K-sector disks, still mount |
| Image write | an image written to a disk reads back identical |
| Stop | Stop during the erase ends it; Stop before the erase leaves a restore target untouched |
| Task Scheduler | accepts the scheduled backup and scheduled clone definitions |
| Snapshots | a snapshot left by a dead run is removed at the next start |
| Elevated scripts | go to a folder only administrators can touch |

Last full run: 16 of 16 passed on the build made on 2026-12-19 (`dist/test33`).

## Not covered by any automatic test: try by hand

| Operation | What to try | Repeat after changing | Last tried (what is on record) |
|---|---|---|---|
| Full clone to a USB drive | clone completes, a sample of files matches, Windows boots from the target; once with "Verify cloned data after writing" on, once off | `MainWindow.CloneFullRoot.cs`, `CloneVerify`, the NTFS raw clone, the wimlib engine | Boot from a clone confirmed; the documented run had verification switched off |
| Backup to an image and restore from it | back up, restore to a spare disk, boot it | `ImageBackup`, `BackupOutcome`, DISM/wimlib handling | Backup and restore from WIM confirmed on earlier builds |
| Scheduled backup | run the task from Task Scheduler: no window, exit code 0, a verified `.wim`, the shadow copy removed | `AutoBackup`, `BackupOutcome`, `ScheduledCloneDefinition`, the XML builder | One full run, 2026-12-19. Deleting old backups (keep 2) has **not** been seen: it needs a third run |
| Scheduled clone | create the schedule from the app; at startup the offer names the right drive | `Scheduled`, `ScheduledCloneDefinition`, target resolution | Not on record since the format moved to its own class |
| Delete / resize / move a partition | on the spare disk only: delete one of two volumes, shrink, grow; swap two drive letters in Disk Management while the dialog is open and expect a refusal | `Partitions`, `PartitionIdentity`, `GptGeometry` | Not on record since the identity checks were added |
| Windows to USB (Create USB) | boots; the bypass and debloat options when changed | `StartFlows`, `TargetPrep`, `IsoMultiBoot` | Boot from USB confirmed on earlier builds |
| Write an image or ISO to a stick | succeeds; an empty image is refused; Stop does not write one more block | `ImageWrite` | Not on record since the source is opened before the erase |
| Erase and shred | Zero 1 pass finishes without error; free-space wipe refuses a folder that holds files that are not its own | `Clean`, `SecureErase`, `FileSafety` | Not on record |
| Capacity and speed tests | a stick that is mostly full is called only partly checked | `CapacityAssessment`, `DiskResultCache`, `Diagnostics` | Not on record |
| File recovery | recover to a ZIP over an existing ZIP; a normal GPT disk is not refused by the geometry check | `Recovery`, `RecoverSafety`, `NtfsRecovery` | Not on record |
| BitLocker | the key file contains the key (needs Windows Pro); a key folder on the target disk is refused | `TargetPrep`, the BitLocker code | Not on record |
| Progress bar | during a clone and during a backup the bar moves forward and ends full | `ProgressMath`, `Process` | Not on record since the arithmetic moved |

## Needs other equipment, later

Fast Clone with OneDrive files; lost-partition search on a real 4K disk; Ventoy; bad-sector scan; the clone kit;
chkdsk wording on a non-English Windows (`tools/capture-chkdsk-locale.ps1` records it).
