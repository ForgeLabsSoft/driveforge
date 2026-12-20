# Codex review audit (2026-12-19)

What six independent Codex reviews (read-only, source excerpts) found, and what became of each finding.
The reports are kept outside the repository; numbers below are the ones in their headings.

**How reliable is this table.** Status comes from three sources, in decreasing strength:

* **Fixed (checked)**: I found the fix in the code during this audit, or wrote it in this stretch with a test.
* **Fixed (recorded)**: the session notes say it was fixed; I did not re-read the code during this audit.
* **Open**: the code still has the behaviour, or the notes list it as not fixed.
* **Not checked**: nobody has looked since the report. Treat as open until looked at.

"Design" means the behaviour is deliberate and stays, with the reason.

## r1 - recovery and imaging (34 findings)

| # | Finding | Status |
|---|---|---|
| 1 | Volume image written into its own source through a mounted folder | Fixed (checked): `IsOnVolumeOf` compares volumes, not letters |
| 2 | Whole-disk imaging trusts a reusable disk number | Fixed (this stretch): letter->disk and the listed disk (size, serial, name, device path) re-checked after the last dialog |
| 3 | Imaging fails open when the destination disk cannot be identified | Fixed (checked): unknown destination now asks (`RfSameDiskUnsure`) |
| 4 | Failed mount resolution treated as "safe" | Fixed (checked): falls to unknown (-1), which warns |
| 5 | Recovered folder structure redirected by a junction | Fixed (checked): `CrossesReparsePoint` |
| 6 | Recovery/previews reopen a replacement volume by the old letter | Fixed for recovery and ZIP (partition pinned at scan, compared before any write); previews still open by letter |
| 7 | Destination changes after the safety check | Fixed for both imaging flows (destination checked again after the last dialog); recovery destination folder not re-checked | |
| 8 | Failed scan leaves the previous scan recoverable behind an empty grid | Fixed (this stretch), tested |
| 9 | Same-volume recovery allowed after one warning | Design: single-disk users must still be able to recover; the warning has Cancel as default |
| 10 | Saving a session can overwrite the source's deleted data | Fixed (checked) as a warning with override; image source refused |
| 11 | ZIP recovery deletes the old archive first | Fixed (checked): built beside as `.dfnew`, moved over when complete |
| 12 | Exception during staging deletes everything recovered | Fixed (recorded) |
| 13 | ZIP recovery deletes its own source image | Fixed (checked): `IsSameFile` |
| 14 | Error cleanup deletes a file made by another process | Fixed (this stretch): files created with CreateNew; cleanup skips a file that already existed |
| 15 | Filesystem-size fallback gives a short volume image | Fixed (checked): `VolumeTotalBytes` asks the device first |
| 16 | NTFS run arithmetic overflows in preview | Fixed (checked): `checked(...)` in `ReadFileBytes` |
| 17 | exFAT preview follows clusters outside the data area | Fixed (this stretch) for the scans; preview path **not re-checked** |
| 18 | Carved offsets overflow in preview | Fixed (checked): `checked(off + chunk)` |
| 19 | Resident payloads bypass the preview limit | Fixed (checked) |
| 20 | Selected-size sum throws | Fixed (checked): `SaturatingSum` |
| 21 | ZIP space calculation overflows | Fixed (checked): `SaturatingDouble` |
| 22 | Image preview leaves decoded height unrestricted | Fixed: the larger side is fixed (`FitDecodeTo`), preview and gallery |
| 23 | Stop cannot cancel ZIP compression | By design: the compression step runs even after Stop, because the staging folder holds the only copies of what was recovered and is deleted afterwards; cancelling would need a keep-the-folder path that does not exist |
| 24 | Closing the gallery does not cancel a running disk read | Checked: one thumbnail read is capped at 600 KB, so a read that is already running ends in moments; queued reads are cancelled. Low |
| 25 | Preview generation guard fails on deselection/exceptions | Fixed (checked): deselection bumps the generation and each catch compares it |
| 26 | Recovery cancellation only checked between files | Fixed (this stretch): every copy loop in `RecoverOne` checks Stop between pieces |
| 27 | Resuming a scan discards results | Fixed (checked): `Truncated` is set and the grid says so |
| 28 | Zero-filled recovery counted as success | Fixed (checked): `allZero` becomes "bad" |
| 29 | ZIP completion offered when no ZIP was created | Fixed (checked): `ZipNothingMade` returns before the Explorer offer |
| 30 | Imaging reports success despite unreadable sectors | Fixed (recorded) |
| 31 | Loading a session hides partial/truncated warnings | Fixed (checked): both suffixes are rebuilt on load |
| 32 | CHKDSK classifies every system-disk failure as an offline lock | Not changed, deliberate: the running system volume can never be locked for an online repair, so a non-zero exit there means "needs an offline check" whichever code it carries; ChkdskVerdictTests pin it |
| 33 | CHKDSK English substring matching | Not changed, deliberate: the exit code and the system-disk fact are used first; the English phrases only add certainty, and a German and a Romanian output are pinned to NOT be classed as offline |
| 34 | Stop sets progress to 100% | Fixed (this stretch): imaging and recovery set 100% only when not stopped |

## r2 - recovery sources and untrusted structures

| # | Finding | Status |
|---|---|---|
| 1.1 / 1.2 | Imaging resolves a reusable disk number / drive letter at execution | Fixed (this stretch), as r1 #2 |
| 1.3 - 1.5 | Boot fingerprints missing/identical; image sessions not verified | Fixed in part: a saved session of a live volume with no fingerprint asks the person to confirm the drive (default No); until yes, every read from that letter is refused (`NeedsConfirmation`). Identical fingerprints and image-file sessions are still not told apart |
| 1.6 | Recycle Bin source path resolved again | Accepted, low: Windows names `$R` files with random characters, so a different item under the same name between the scan and the recovery is not a realistic case; a folder row is not size-checked |
| 1.7 | Session data can redirect recovery to arbitrary paths | Fixed (this stretch): only a local drive path inside a Recycle Bin folder is kept from a session |
| 2.1 / 2.2 | Recovery or imaging onto the source | Fixed (checked), as r1 #1, #9 |
| 2.3 | Existing destinations destroyed before readability is known | Fixed (earlier): output created with CreateNew; directory copy still overwrites files inside an existing folder (open, low) |
| 2.4 / 2.5 | Imaging truncates an existing backup / leaves partial image without result | Fixed (recorded): image opened before erase, empty refused |
| 2.6 | Session save overwrites data | Fixed (checked), as r1 #10 |
| 2.7 | Recycle Bin directory copied into itself | Fixed (this stretch): the output folder is skipped while walking the source |
| 2.8 | Destination junctions | Fixed (checked), as r1 #5 |
| 2.9 | No point-in-time copy of a live volume | Design: documented limit |
| 3.1 | MFT runs allow unbounded scanning | Fixed (d98486d), tested |
| 3.2 / 3.3 | NTFS geometry, record-size shift | Fixed (74cc1be) |
| 3.4 - 3.7 | Attribute ends, short attributes, adjacent records, resident data | Fixed (d98486d), tested |
| 3.8 | Invalid fixup arrays accepted | Fixed: a record whose update-sequence check fails is skipped and counted (`TornRecords`, shown in the scan line, kept in saved sessions) |
| 3.9 / 3.10 | LCN overflow, negative LCN read as sparse | Fixed (d98486d), tested |
| 3.11 | Corrupt sparse extents fill the destination with zeros | Fixed: a sparse run larger than the destination's free space is refused before any zero is written |
| 3.12 / 3.13 | Real size not checked against runs; bytes past initialized length | Real size vs runs: the copy returns what was written and the caller reports a short copy. Bytes past the initialized length are still copied as stored (the initialized size is not parsed): open, low |
| 3.14 | exFAT ignores valid data length | Fixed (72e4962), tested |
| 3.15 | FAT contiguous recovery beyond the heap | Checked: the copy is bounded by the file size and a read past the end of the volume returns nothing; low |
| 3.16 | Chain walks trust out-of-volume cluster numbers | Fixed (72e4962) for scans |
| 3.17 | Directory walk memory | Fixed in part: 500,000 directory cap (72e4962) |
| 3.18 | LFN slot limit | Fixed (72e4962), tested |
| 3.19 | Recycle Bin metadata read without size bound | Fixed (this stretch): a $I over 70 000 bytes is skipped; length arithmetic in long |
| 3.20 | Loaded sessions bypass limits | Fixed (72e4962), tested |
| 3.21, 3.22 | Carved length and footer search past the source | Fixed (this stretch): both bounded by the source length; tested on a synthetic image |
| 3.23 | ZIP end wrong, comment ignored | Fixed (this stretch): end record is 22 bytes plus the comment; tested |
| 3.24 | MP4 extended box overflow | Fixed (this stretch): box over the remaining length rejected before advancing; 16-byte minimum for extended size |
| 3.25 | Bitmap on a fragmented MFT | Fixed (this stretch): record 6 is found through the MFT extents, and a record without the FILE signature is not believed |
| 3.26 | Resume loses a carved file's skip range | Fixed (this stretch): the end of files carved before the resume point is carried into the resumed scan |
| 6.7 | Recycle Bin copy size defaults to the expected one | Fixed (this stretch) |
| 6.8 | Empty or truncated `$R` shown as 100% | Fixed (this stretch): row shows the real size and percent, empty is not recoverable |
| 6.9 | Unreadable boot sector becomes a zero fingerprint | Fixed (this stretch): no fingerprint, and a resume refuses |
| 6.11 | FAT/exFAT truncation invisible after de-duplication | Fixed (this stretch) |
| 6.1, 6.2 | Short reads / bad-sector counts discarded | Fixed: a short read of the file table is a bad read, the unreadable size is counted (`UnreadableMftBytes`) and shown |
| 6.3 | Bitmap failure or short read gives optimistic percentages | Fixed: a short bitmap read is not trusted as free space; `BitmapUnavailable` is shown |
| 6.5, 6.10 | Recycle Bin access errors look empty; MFT fallback silent | Fixed: `RecycleBinIssue` and `MftGuessed` are flagged and shown (a missing bin is still just empty) |
| 6.4 | Live FAT/exFAT rows always 100% | Accepted: a live row is not a recovery candidate, and 0% would mislead as much |
| 6.6 | Directory copy omits junctions without saying | Fixed: links inside a Recycle Bin folder are still not followed (they could lead anywhere) but the log now says how many were skipped and the first one |
| 5.1 | Deep scans ignore their cancellation token | Not changed: the scans already stop on the `stopRequested` flag, which is what the Stop button sets; the token is not used by the app |
| 5.2 | A single recovery cannot be stopped | Fixed: a Recycle Bin file is copied in 4 MiB pieces and a folder between files, both checking Stop; the short length that comes back is how the caller sees it. (Disk-read recovery already checked Stop between pieces) |
| 5.3 | Imaging keeps retrying after Stop | Fixed: Stop is checked before each sector retry, and a block cut short in the middle of its retries is not written as if it were whole |
| 5.4, 5.5 | Post-processing after a cancelled NTFS scan; FAT chain readers use a separate flag | Open: costs time after Stop, does not damage data |
| 5.6 | Session saved from changing scan state | Open: not shown on a real path; saving and scanning run on the interface thread |

## r3 - partitions

| # | Finding | Status |
|---|---|---|
| F01, F02, F03 | Resize/delete act on a letter that can change | Fixed (b5a2d4f, 34faeae), tested read-only; not on a live resize |
| F04 | Raw move uses a layout captured before confirmation | Fixed: right before the first write the MBR and GPT flows read the table again and refuse, with nothing moved, if it is not the one the person chose from (`MbrLayoutUnchanged`, `GptLayoutUnchanged`, key `MvLayoutChanged`); not tried on a live disk with a table changed mid-dialog |
| F05, F06 | Physical-drive identity lost between steps; erase/format bound to a disk number | Fixed for the partition tools: every destructive flow ends its dialog in `ConfirmDestructive` or `VerifyTargetDiskUnchangedAsync` (size, device path, serial, name), and the multi-step ones (Initialize, Convert) call `RequireSameDiskAsync` between the clean and each later step |
| F07, F08 | Set-active without identity; system-disk protection from cached state | Fixed: Set active verifies the disk first; and the identity check now asks Windows again whether the disk is the system or boot disk (same rule as the disk list), refusing a disk reviewed as ordinary that has become the system disk (`LiveSystemDiskCheckTests`) |
| F09, F10, F11 | Interrupted overlapping moves destroy data; failed move brings a damaged disk online; no offline check | Fixed in part (recovery journal): GPT proven on hardware too (Disk 2, 2026-12-19: 5000 MiB right, cable pulled mid-copy, resumed from the record; both GPT tables and their CRCs valid and identical, 8 of 8 hashes, chkdsk clean); a cut during the table write itself is still untried; the move is resumable from its record (`MoveJournal.cs`, `MainWindow.MoveResume.cs`), proven by a power-cut simulation at every write and by a real virtual-disk crash at 48% then resume with chkdsk clean. A failed move still leaves the disk offline-until-resumed only through the startup offer; tried on physical hardware (Disk 2, 2026-12-19): cable pulled at 37%, restart offered to finish, finished, 8 files hash-identical, chkdsk clean; the first attempt found and fixed a real bug (diskpart refuses to offline an already-offline disk) |
| F12 | Flush failures ignored | Fixed: `FlushToDevice` fails when the device refuses the flush (journal marks, MBR entry, boot sector, GPT) |
| F13 | GPT copies out of step | Fixed: the primary copy is flushed before the backup is touched, then the backup header and entries are read back through the raw handle and compared; a difference stops the move (record kept, message in 17 languages); a read the bridge refuses is only logged |
| F14 | Interrupted init/convert/quick-partition leaves a wiped disk | By design: the first step is the erase the person asked for; no rollback exists |
| F15 | Ambiguous API result runs a second relative operation | Checked: the diskpart fallback only runs when the partition still has the identity (disk, start, length) the person confirmed |
| F16 | Failed boot-sector correction reported as a successful move | Fixed: it throws, the record stays, the next start offers to finish (the table step is safe to repeat) |
| F17 | 32-bit hidden-sector limit skips the correction | Checked: only a GPT partition beyond 2 TiB, which boots through UEFI and does not use that field |
| F18 - F21 | GPT bounds, metadata overwrite, sector-to-byte wrap, invalid entries | Fixed (74cc1be) |
| F22 | MBR parser accepts a boot sector as a table | Fixed (this stretch): signature, 00/80 flags, no GPT entry or header; 8 tests |
| F23 | Unknown sector size treated as 512 | Fixed (this stretch): refused, message in 17 languages |
| F24 | GPT detection error routes into the MBR writer | Fixed (this stretch): the parser itself refuses a GPT protective entry or header |
| F25 | Boot-sector repair trusts an unvalidated backup location | Fixed (this stretch): the primary needs 55 AA, a second copy must agree on signature and geometry and (FAT32) lie in the reserved area; 4 tests |
| F26, F27 | Resize arithmetic wraps; move distance wraps | Fixed (this stretch): every amount is capped at 64 TiB before any multiplication |
| F28 | VBR lengths overflow | Fixed (this stretch): NTFS and exFAT lengths checked against the wrap |
| F29 | Lost-partition extents past the disk | Fixed (this stretch) |
| F30 | Extended containers movable | Fixed (this stretch): extended types are not offered |
| F31 | Command construction from drive letters | Not applicable in practice: a drive letter is one `char` from the system list; speculative per Codex |
| F32 | Stop ignored during destructive raw moves | Deliberate: Stop is still ignored mid-move; an interruption by other means is now resumable (see F09) |
| F33 | Lost-partition cancellation flag | Not applicable: `stopRequested` is `volatile` |
| F34 | Lost-partition results combine two disks | Fixed (this stretch): the disk is verified unchanged before the table is read |
| F35, F36, F37 | Resize/delete report success after both engines fail | Fixed (34faeae) |

## r4 - disk analyzer and cleaning

| # | Finding | Status |
|---|---|---|
| 1 | Drive letter reused, deletes from a different disk | Fixed (this stretch): a file is deleted only if its size and modified time still match the scan; tested |
| 2 | File replaced by a directory is deleted recursively | Fixed (74cc1be): plain files only |
| 3 | Junctions bypass protected folders | Fixed (this stretch): protected check repeated with junctions followed, before the shell is called; tested with a real junction |
| 4 | Protecting a whole drive protects only the current directory | Fixed (this stretch): "C:\" stays "C:\"; tested |
| 7 | Malformed protected-folder value disables protection silently | Fixed (this stretch): delete is refused with a message; tested |
| 5 | Smart Clean reuses duplicate results of another folder | Fixed (this stretch): results remember their folder; another folder means a new scan |
| 6 | Similar-photo scan leaves the previous largest-files ticks active | Fixed (this stretch): a scan of another folder empties the other grid |
| 8 | Cached thumbnail shows a different file | Fixed (this stretch): cache key has size and modified time |
| 9 | Double-click opens the row of another grid | Fixed (this stretch): the row of the grid that was clicked |
| 10 | Last-copy guard accepts a keeper that changed | Fixed (this stretch): a changed copy no longer counts as a surviving one; if none is left the whole set stays; tested |
| 11 | Green keeper deletable through Largest Files | Fixed (this stretch) |
| 12 | Case-insensitive hash dictionaries | Fixed (this stretch): exact-path keys |
| 14 | Last-copy protection lost after a group shrinks | Accepted, low: deleting the last remaining copy still needs a second, explicit tick of that same file |
| 13 | Undo restores an unrelated version | Fixed (this stretch): only the Recycle Bin item deleted by this run, of the deleted size; a path that holds something new is skipped |
| 15 | Duplicate candidate limits do not bound folder-index memory | Checked: candidates are capped (1,000,000 in total, 20,000 per size); the per-folder totals grow with the number of folders only (a few hundred bytes each). Accepted, low |
| 16 | Decoded image dimensions | Fixed (this stretch): header read first, over 120 million pixels skipped |
| 17 | Unchecked size accumulation | Checked: a sum of real file sizes cannot approach long.MaxValue. Accepted |
| 18 | Double-click runs scanned files | Fixed (this stretch): programs and scripts are shown in Explorer, never run |
| 19 | Undo not busy-guarded | Fixed (this stretch) |
| 20 | Stop cannot interrupt a full-file hash | Fixed (this stretch): 1 MiB pieces, Stop checked between them |
| 21 | A permanent deletion is reported as undoable | Mitigated: Windows asks before a permanent delete, and Undo reports honestly how many files it found in the Recycle Bin ("restored n of m" or "nothing to restore"); the toast itself is not changed |

## r5 - disk tools (speed test, CHKDSK, SMART, health report)

| # | Finding | Status |
|---|---|---|
| F01 | CHKDSK on a replacement volume | Fixed (34faeae) |
| F02, F07, F08 | Benchmark file overwrites/deletes an existing file, cleanup of a file never opened | Fixed in part (74cc1be: unique name); the cleanup reopens the file by name, which only matters if another program swaps it within the same few seconds. Left as is |
| F03 | Speed test writes to another physical disk | Fixed (c83da40), few-ms window remains |
| F04 | Missing system/boot flags treated as non-system | Fixed (this stretch): only two explicit `false` flags mean "not the system disk"; 4 tests |
| F05, F06, F13 | SMART/health joined by recycled disk numbers | Fixed in part (ad508ff, 0739057); not re-checked |
| F09 | SMART error count overflow | Fixed (this stretch): saturating sum |
| F10, F11 | Generated scripts accept switches / embed raw input | Fixed (this stretch): the three scripts accept only a drive letter; the check is run for real in tests |
| F12, F13 | Automatic speed test releases another operation's busy state; result under another disk | Fixed (this stretch): a nested test borrows the busy state and the panel shows only the selected disk |
| F14 | SMART detail overwrites prediction | Fixed in part (cf8553a); not re-checked |
| F15 | Empty inventory gives success | Fixed (this stretch): "No drives were found ... not a clean result" |

## r6 - capacity test, export, boot test

Capacity test and surface test, audited and fixed this stretch (38 findings in the report; the VHD export and test-boot ones are listed as open because they need Hyper-V and cannot be tried here):

| # | Finding | Status |
|---|---|---|
| F01 | Capacity test runs on a reused letter | Fixed: the partition is pinned before the confirmation and compared after it, plus the disk is verified unchanged |
| F02 | Cleanup deletes a folder on a replacement disk | Fixed: cleanup runs before any dialog and only if the letter still means the tested partition |
| F12, F13 | Pre-existing test folder truncated or deleted; junction redirects writes | Fixed: an existing folder or file of that name (junction included) refuses the test, message in 17 languages; only a folder the test created is removed |
| F14 | A counterfeit drive can overwrite live data | Design: inherent to the test; the confirmation advises an empty drive |
| F16 | Interruption leaves the volume full | Fixed: when the test folder holds only files named like the test own (cap00000.bin ...), the next test asks whether to delete them (default No); anything else in that folder is still refused and never touched |
| F20 | File names and lengths trusted | Not applicable: the folder is always new, so only our own files exist |
| F24 | Stop while paused still writes or reads one more block | Fixed in the capacity test and the surface scan |
| F26 | Busy state released before cleanup; released twice | Fixed: cleanup first, busy released once |
| F27, F28 | Surface test clean after reading nothing or missing its tail | Fixed: coverage is exact; an unread region of a disk of known size is a bad region; 8 MiB tolerance removed |
| F30, F31 | A file that cannot be opened or read back, or a first write that fails, still gives a no-fault verdict | Fixed: both count as faulty |
| F32 | Flush failures discarded | Fixed when no write failed first |
| F33 | Another process using free space looks counterfeit | Fixed: when a write fails and the file system itself is out of room (under 64 MiB free), the drive is not called counterfeit; the run is judged on what was verified |
| F34 | Stopped test announced as a success, bar set to 100% | Fixed |
| F15 | Incomplete export replaces an intact earlier backup | Fixed: an export that dropped files or zero-filled regions is saved beside the existing file as "(incomplete)" and never replaces it |
| F25 | Stop ignored after the raw copy | Fixed: Stop is checked before and after the permission pass, so the finishing steps honour it |
| F35 | Startup recovery reports success and destroys its marker after failure | Fixed: the disk is looked up again after the attempt (exit 0 online, 2 not connected, 3 still offline); the marker is kept only while the disk is connected and still offline. The test-boot recovery now matches by serial and uses the number only when no serial was recorded |
| F36 | VMDK conversion accepts any non-empty file | Fixed: a non-zero exit already threw; the output must now also start with the VMDK signature (KDMV) |
| F37 | Failed permission pass still reads as a clean success | Fixed: the completion dialogs carry a warning (17 languages) and the Warning icon |
| F03 | Test-boot recovery also onlines the old disk number after a serial match | Fixed: the serial is the identity; the number is used only when no serial was recorded |
| F04 | Image-write recovery can online an unrelated disk by number | Fixed: with no device path recorded nothing is touched and the person is told. The disk's original read-only state is still not recorded (a protected disk found by path is made writable, as before) |
| F07 | VHD export partitions by a number resolved earlier | Partly: the number is re-checked against the VHD before the registry step, bcdboot and the permission pass; the window between resolving it and laying out the disk is a few lines and is not re-checked |
| F08 | Export does not own its drive letters | Fixed in part: before each step that writes through a letter the VHD must still be attached as the same disk (message in 17 languages); a letter that changes owner without the VHD detaching is not detected |
| F10 | Extension added after the overwrite prompt can replace a file nobody approved | Fixed: the added name goes to the next free "name (2).vhdx". A file created at the chosen name DURING the export is still replaced at delivery (low) |
| F11 | Work files land on the wrong volume | Fixed: the VMDK temp file is made on the destination's own volume; a non-ASCII mount point that is not the drive letter's own volume is refused with a message (17 languages) instead of falling back to the system disk |
| F19 | Absurd disk size defeats the surface-scan failure limit | Fixed: 4096 consecutive failed 8 MiB reads (32 GiB) end a known-size scan; the failures stay counted |
| F21 | Unbounded directory listing in the capacity test | Fixed: the read-back names the files this run wrote (no listing, no sort), so a leftover file from an earlier run is not mistaken for one |
| F22 | External executable trust by directory name | Fixed: a tool is trusted only when its folder and file are in an admin-only root AND neither grants write/delete/permission rights to Everyone, Authenticated Users or Users; links are resolved first; an unreadable permission set is not trusted. Ancestor folders above the tool folder are not inspected |
| F23 | Capacity test only checks the busy flag | Fixed: the handler arms and clears the tool guard around the awaits before the busy state; export raises busy at once and test boot already arms it |
| F29 | Capacity test compares 8 of every 4096 bytes | Fixed: every byte of a page comes from a sequence seeded by the page index and is compared on the way back (about 500 times more evidence). A drive that wraps was already caught by the first word; this closes partial-corruption cases |
| F05, F06, F09, F17, F18, F38 | Test boot: cleanup by number, check-then-attach race, forced removal of a VM by name, forced power-off, original offline state, console failure | Open: these need a hypervisor; this PC has Windows 11 Home with no Hyper-V role and no VMware, VirtualBox or qemu installed. VMware Workstation could host an equivalent test, but that is a new feature, not a fix |

## Not part of the code review

The "whole application" review failed to start (its sandbox refused to list the folder), so it produced no findings.

## What to do first

1. r3 F09-F11 and F32 (interrupted overlapping move): recovery journal. Until then, do not move partitions on disks that hold the only copy of anything.
2. r3 F04-F08 (move and erase bound to a number or a stale layout): pin the identity as was done for delete, resize, speed test and imaging.
3. The parser leftovers (r2 3.8, 3.12, 3.13, 3.15) and the previews opening by letter (r1 #6).
4. Run item by item the "Not checked" rows of r2 (carving, cancellation, verdicts), r4 and r6.

## Round 7 (whole application, 13 batches, about 190 reports)

Run on the code as of `9fb1c79`, batches b01 to b13 (reports kept in the session scratchpad as `codex-r7-bNN-final.txt`). Codex saw only the pasted files, so every report
is checked against the real code before anything is changed; most "certain" labels depend on helpers it could not see.

**Fixed (commits `aab7f5f`, `c4e0114`)**

| Report | Finding | State |
|---|---|---|
| b01 #11 | Saving a session truncates the previous good one | Fixed: written beside, then swapped in |
| b01 #12 | NTFS recovery returns stale bytes past the initialized size | Fixed: `InitializedSize` read, saved in sessions, bytes past it recovered as zeros |
| b02 #2, #9 | A hand-edited or damaged move journal could copy to sector 0, or skip the copy | Fixed: source and destination must be at least sector 34; a table-phase record must say every sector is in place |
| b02 #11 | A journal that cannot be deleted is offered again after the layout changed | Fixed: it is emptied instead, which `Load` refuses |
| b05 #1, #10 | Capacity-test cleanup deletes files another program dropped in the folder | Fixed: only `capNNNNN.bin` files are removed, the folder only if empty (non-recursive delete) |

**Reported, not yet verified (grouped; each needs its own check in the code)**

- **Disk number or letter reused between a confirmation and the write** (about 35 reports: b02 #1/#5/#6/#8, b03 #2-#6, b05 #2-#4/#6/#7, b06 #1/#2/#4/#7/#16, b07 #1-#4, b08 #1-#4/#7/#8, b09 #1-#4/#6, b10 #3/#7, b11 #1/#3/#4/#7, b12 #1-#3, b13 #3). Many flows already pin an identity and re-check it; the open question is the short gap between the last check and `CreateFile`.
- **Links followed or files overwritten that are not ours** (b01 #1/#2/#7/#10, b02 #3/#4/#7, b04 #2/#3/#4/#9, b05 #9, b06 #3/#5, b07 #6, b08 #5/#6/#10, b09 #5, b10 #1/#2/#4, b12 #5).
- **Verdicts that cannot fail or report success after a failure** (b03 #8/#10/#11, b05 #12-#14, b06 #8/#10-#13, b07 #11, b09 #7-#10/#12, b10 #8/#12/#14, b12 #9/#10).
- **Untrusted input: memory and bounds** (b01 #16-#20, b02 #13, b05 #16, b06 #14, b10 #13, b11 #9/#10, b12 #12, b13 #7/#8).
- **Stop, pause and process handling** (b06 #9, b11 #7/#11/#12, b12 #7/#8/#14).
- **Carving and recovery accuracy** (b01 #13 exFAT valid length, #15 JPEG with a thumbnail, #14 retry overwrite).
- **Everything else**: the remainder of each batch, in the reports.

### Round 7, group "links followed and files that are not ours"

Fixed (this commit):

| Report | Finding | State |
|---|---|---|
| b01 #1 | Folder recovery writes through a destination folder that is a link | Fixed: a link in the destination stops the copy with a message (17 languages) |
| b01 #7 | A Recycle Bin source path that is itself a link is followed | Fixed: refused, with a message |
| b02 #7 | Folders created through a junction before the link check ran | Fixed: the check now runs before the folder is made, and again after |
| b02 #3 | ZIP staging deletes any file named `x.zip.dfnew`, even the image being recovered from | Fixed: staging uses a name nothing else has |
| b04 #2 | Clean accepts `TMP=C:\Users` or a folder inside System32 / Program Files / Documents | Fixed: a root that contains a protected folder, or sits inside the system, Program Files or document folders, is refused |
| b04 #9 | Empty-folder cleanup follows a root that is a link | Fixed |
| b08 #6 | A file that appears during an ISO download is silently replaced | Fixed: only a file that was there when the person was asked can be replaced |
| b08 #10 | BitLocker recovery key name chosen by "look, then write" | Fixed: reserved with CreateNew |
| b09 #5 | Desktop clone report and diskpart script copy overwrite existing files | Fixed: CreateNew with a numbered fallback; the script copy never overwrites |
| b10 #2 | Clone deletes an existing file when its own CreateFile failed | Fixed: removes only a file this call opened |
| b10 #4 | EFS import cleanup deletes the destination when the open itself failed | Fixed: the import counts as begun only after the open succeeded |
| b12 #5 | Answer file written through a Panther or Sysprep folder that is a link | Fixed: skipped |

Left, with reasons:

| Report | Finding | State |
|---|---|---|
| b01 #2 | Imaging into a hard link truncates the other name | Not changed: the destination is chosen in a save dialog that asks before replacing; hard-link destinations are very rare |
| b01 #10 | Stopping imaging leaves a partial image under the old name | Not changed: the person chose to replace it; a partial image is what a stop means |
| b02 #4, b04 #3/#4, b06 #5 | Another program swaps a file during the short window of a confirmed delete/shred | Not changed: needs another process acting on exactly that file in that window; no safe fix without holding one handle through the whole operation |
| b07 #6, b08 #5 | A leftover `.dfnew` or `.part` file is deleted at the next run | Not changed: both are the program's own staging names for an unfinished run |
| b10 #1 | A malformed source MFT recreates a junction, then writes through it | Fixed: files were already refused below a link; now the link replay itself goes through the same parent refusal (`PrepareParentDir`), and the per-folder "not a link" memory is cleared whenever a folder becomes a link, so a file listed after its junction can no longer ride a stale answer |
| b05 #9, b06 #3 | Export overwrites a file that appeared after the confirmation; folder shred follows a swapped junction | Folder shred: fixed (below). Export overwrite: Open |

### Round 7, group "verdicts that cannot fail"

Fixed (this commit):

| Report | Finding | State |
|---|---|---|
| b03 #8 | Quick partition passes with "NTFS,RAW"; a failed count passes | Fixed: every partition asked for must carry the file system; an unreadable count says "could not confirm" |
| b03 #10 | Format, Initialize, Create, Set active announce success when the read-back returned nothing | Fixed: each shows the existing "could not confirm" message instead |
| b05 #12 | A capacity-test file that vanished is skipped and the verdict stays genuine | Fixed: a missing file is unverifiable (only the last index may be absent, when the run ended on a file boundary) |
| b05 #14 | Startup recovery treats any exit code but 3 as success and clears the marker | Fixed: only 0 and 2 are success, anything else keeps the marker (Test-boot and image-write) |
| b06 #8 | A genuine write error on the last chunk of a wipe is ignored | Fixed: retried in 4 KiB pieces; more than 1 MiB unwritable stops with a message (17 languages) |
| b06 #10 | A failed alternate-stream listing reads as "no streams", so the shred reports success | Fixed: only "end of list" and "not NTFS" mean none; any other failure throws and the file is kept |
| b06 #12 | A shredded folder silently skips what it cannot list | Fixed: each unreadable folder counts as a failure in the summary |
| b09 #7 | A failed permission pass still gives a clean clone verdict | Fixed: `SecurityPassFailed` makes the clone review-needed |
| b09 #8 | Data partitions left off for lack of primaries still give "pass" | Fixed: `PartitionsCapped` makes the clone review-needed |
| b10 #14 | A negative non-resident size gives an empty "successful" file | Fixed: refused like an unreadable data stream |
| b12 #9 | Eject confirms even when no volume was ejected | Fixed: reports "nothing was ejected" (17 languages) |
| b12 #10 | A failed partition query draws the whole disk as unallocated | Fixed: no unallocated bar when the query returned nothing |

Left, with reasons:

| Report | Finding | State |
|---|---|---|
| b03 #11 | Resize after both engines fail and the letter is reassigned, or growth by 1 MiB | Not changed: needs a letter reassigned inside the operation; a 1 MiB growth is real growth |
| b03 #12 | An unreadable lost-partition scan returns "none found" | Fixed: each 1 MiB step that could not be read is counted and the result carries a warning in all 17 languages (`PtLostUnreadable`); the dialog is a warning, not "none found" |
| b05 #13 | A failed write and a failed flush near the end of a nearly full drive | Not changed: a write that fails at the very end of a full volume is how the test normally ends, and a flush error there is the same event |
| b06 #11 | Zero-fill wipe on a compressed folder uses fewer clusters than it counts | Open: needs the compression change to be verified |
| b07 #11 fixed (see below); b09 #9/#10/#12, b10 #8/#12 | DISM clone checks metadata only; completion shown before the flush; inaccessible directories skipped in verification; extra data partitions not content-verified; unreadable attribute lists; short compressed copies | Open |

### Round 7, group "memory and malformed input"

Fixed (this commit):

| Report | Finding | State |
|---|---|---|
| b01 #16 | A session file is read whole into a string before any cap applies | Fixed: a file over 256 MiB is refused without being read |
| b02 #13, b05 #16, b13 #7/#8 | Journal, recovery markers, settings, health history and snapshot notes are read whole whatever their size | Fixed: `BoundedText.Read` with a cap per kind (journal 1 MiB, markers 64 KiB, settings 1 MiB, history 8 MiB, notes 4 KiB) |
| b01 #18 | A directory pointed at by many entries is queued many times, each with its own path string | Fixed: queued once (exFAT and FAT) |
| b01 #19 | A short attribute stub is read for a value offset beyond its own length | Fixed: no value is read from a stub that cannot hold the field |
| b01 #20 | The update-sequence array may reach into the next record | Fixed: it must lie inside its own record, after the header (0x2A or 0x30) |

Elevated engine tests, 17 of 17, pass with these changes (real MFT records on virtual disks).

Left, with reasons:

| Report | Finding | State |
|---|---|---|
| b01 #17 | A damaged volume size disables the MFT run clamp, so a huge run count takes very long | Not changed: the clamp is off on purpose when the boot sector cannot be trusted, which is the case recovery exists for; Stop works throughout |
| b10 #13 | Boot-sector geometry can force a very large allocation | Fixed in the raw NTFS clone: `TryReadNtfsGeometry` refuses a sector that is not 512-4096 bytes and a power of two, a cluster that is not a power of two or is over 2 MiB, and falls back to 1 KiB for an odd record size (no int wrap) |
| b11 #9/#10, b12 #12 | Unbounded process output, progress overflow, a forged DISM index | Fixed: captured output stops at 8M characters with one note (`AppendCapturedLine`), at most 5,000 lines wait for the window (`QueueProcessLine`, which also no longer lets a parse error reach the dispatcher), the ETA is clamped to 99 days (`EstimateSpan`), and a DISM `Index` that does not fit an int is skipped (`int.TryParse`) |

### Round 7, group "recovery accuracy"

Fixed (this commit):

| Report | Finding | State |
|---|---|---|
| b01 #13 | exFAT recovery shortens a file to its valid-data length, losing its real length | Fixed: the row keeps the full length; bytes past the valid length are recovered as zeros (what Windows would read) |
| b01 #14 | Imaging retries re-read, and can zero, data a block read had already delivered | Fixed: the sector retries start after what the block delivered |
| b01 #15 | A JPEG with an embedded thumbnail is carved at the thumbnail's end marker | Fixed: the search for the end starts after the first scan header, found by stepping over the header segments by length (tested on a JPEG with a thumbnail) |
| b01 #21 | A 200 GB sparse zero-fill ignores Stop | Fixed |
| b01 #22 | A live row that cannot be recovered is shown green at 100% | Fixed: shown as informational at 0% |
| b02 #12 | A recovery that produced only zeros is announced as a success | Fixed: the notification needs a file that is not all zeros |

Elevated engine tests, 17 of 17, pass with these changes.

Left, with reasons:

| Report | Finding | State |
|---|---|---|
| b01 #5, #6 | A saved image session, or a live deep scan whose first sector is unreadable, accepts a replaced image or device | Open: already confirmed for saved sessions of a live volume; image sessions and unreadable first sectors have no fingerprint to compare |
| b01 #8 | A backup replaced between listing and extraction | Open |
| b01 #9 | Wipe cleanup deletes a user file that happens to be named `fsNNNNN.tmp` in the wipe folder | Not changed: deliberate. `RemoveFillFolder` deletes only files named `fsNNNNN.tmp`, only in the folder named `__driveforge_freespace__`, never recursively and never through a link; a folder holding anything else stays and the wipe refuses |
| b01 #21 (token) | Deep scans read `stopRequested`, not the cancellation token | Not changed: the Stop button sets the flag the scans read |

### Round 7, group "Stop and pause"

Fixed (this commit):

| Report | Finding | State |
|---|---|---|
| b06 #9 | Stop pressed while paused still lets the secure-erase pass write one more block | Fixed: the pass ends when the pause loop exits because of Stop |
| b11 #7 | A stopped boot-file run is followed by a second writer (the image's own bcdboot) | Fixed: no retry after Stop |
| b12 #7 | The disk-clean fallback runs one more clean after Stop during its wait | Fixed: Stop during the wait ends it (a Stop already pending on entry is still ignored, as before) |
| b12 #8 | A stopped partition creation enters the formatting repair | Fixed: the repair runs only when the operation was not stopped |
| b04 #16 | Clean keeps deleting empty folders after Stop, and counts the interrupted category as done | Fixed: no tidy-up after Stop; the category cut short is not counted as done |
| b11 #11 | Completion flags of the process runner are set on three threads with no lock, so completion can be missed | Fixed: set and test under one lock, completing exactly once (both runners) |

Left, with reasons:

| Report | Finding | State |
|---|---|---|
| b11 #12 | A second process overwrites `activeProcess`, so Stop kills only the newer one | Not changed: operations run one process at a time; no path starts two at once |
| b12 #14 | Pause enumerates a process tree asynchronously and may suspend a reused process ID | Fixed: the tree is built with each process's start time (`BuildProcessTree`); a "child" older than its parent, or one whose start time cannot be read, is left out; Pause records what it froze and Resume thaws exactly that, and both re-check the start time (`IsSameProcess`) before touching a process. A number reused in the microseconds between that check and the suspend call is still possible |

### Round 7, group "disk or letter reused between confirmation and write"

Fixed (this commit): the app confirms a drive once, but several flows then address it by NUMBER through a clean, a style change, a partition script and a raw write, and Windows gives a number to whatever disk arrives next. A new `RequireSameDiskAsync` repeats the identity check (size, device path, serial or name) and ends the flow if it fails.

| Report | Flow | State |
|---|---|---|
| b03 #3, b07 #2, b09 #2, b12 #2 | Format, Initialize, Quick partition, Convert, SSD erase, Windows To Go, image write and backup restore: the stages after the clean | Fixed: re-checked after every clean and between the style stage and the partition/format stage |
| b09 #1 | The check was made before a long download, then the clean ran | Fixed: re-checked immediately before the clean (Windows To Go, full clone, image restore, image write) |
| b06 #1, #2 | Raw wipe and SSD erase on a replacement disk | Fixed: re-checked after the clean, before the raw handle is opened |
| b07 #1 | FFU restore never re-checks | Fixed: re-checked immediately before DISM |
| b05 #6, b08 #7, b10 #7 | Re-onlining a disk by number after test boot or an image write | Fixed: only while the number is shown to still be that disk; otherwise it is logged and the recovery marker stays |
| b09 #6, b13 #3 | Automatic eject after a dialog | Fixed: ejected only when the disk is still the same |

Elevated tests were not run for this commit (no engine change); the re-checks need a real disk swap to be exercised and that was not done.

Left, with reasons:

| Report | Finding | State |
|---|---|---|
| b03 #2 | Raw move uses a layout read before a dialog | Fixed together with F04: the table is re-read and compared after the identity check and before the backup and the first write |
| b05 #2, #4, b10 #3, b06 #7 | Drive LETTER reassigned during a capacity test, export, clone or speed test | Partly fixed: the capacity test and the speed test pin the partition behind the letter and compare it again (they did already); the backup source and the clone's extra data partitions are now pinned to the VOLUME, not the letter (`VolumeIdOf`, compared before the snapshot); the running Windows's own letter cannot be reassigned while it runs, so a system-volume source is not pinned |
| b05 #3 | Test boot offlines by number once the check passes | Not changed: the gap is the PowerShell start-up |
| b08 #4 | Ventoy is run right after the check | Not changed: nothing runs between them |
| b08 #2 | Duplicator re-matches by key and substitutes a record | Open |
| b11 #1 | Two identical drives with no serial and no device path pass every check | Not fixable by comparison; the device path is used first when Windows exposes one |
| b12 #3 | The generated WinPE script asks for the disk number | Not changed: the person types the number in WinPE, where the listing is on screen |

### Round 7, group "partitions and moves"

Fixed (this commit):

| Report | Finding | State |
|---|---|---|
| b03 #1 | An MBR move ignores the extended container, so its destination can reach logical volumes | Fixed: the containers (05, 0F, 85) are read separately and counted in the overlap check; they are still not offered to move |
| b03 #7 | After a failed overlapping move the disk is brought online while its table may still point at half-overwritten data | Fixed (MBR and GPT): with a move record kept the disk stays offline until the move is finished |
| b03 #9 | The NTFS/FAT32 backup-sector count times the sector size can wrap into the partition | Fixed: the count is bounded by the partition's length before it is multiplied |
| b03 #8, #10 | Unknown results counted as success | Already fixed in the "verdicts" group |

Not run on hardware: the move itself was proven on Disk 2 earlier; these changes add checks before it and a different ending after a failure, and were exercised by tests of the parser and of the code's shape only.

Left, with reasons:

| Report | Finding | State |
|---|---|---|
| b12 #1 | Format recovery after a failed create can format the largest existing partition | Not changed: all three callers run after a clean, when the disk has no partition to pick; the choice of "largest" would matter only if a caller skipped the clean |

### Round 7, group "backup and ISO"

Fixed (this commit):

| Report | Finding | State |
|---|---|---|
| b08 #11 | An empty or HTTP 206 download is installed as the finished ISO | Fixed: a 206 and a zero-byte body are refused, the existing file is left alone |
| b07 #9 | A failed WIM metadata query leaves restore point 1 and size 0, which skips the capacity and 2 TB gates before an erase | Fixed: the restore stops before anything is touched; the message is in 17 languages |
| b07 #10 | A DISM capture that skipped files replaces a complete manual backup | Fixed: it is saved beside it as `name (incomplete).wim`; the old backup is kept, the existing warning is shown |
| b07 #12 | A scheduled disk size that overflows, is negative or is text reads as "no size recorded" and matches any capacity | Fixed (command line and task XML): an unreadable size matches no disk; only a missing size means an old schedule |
| b07 #13 | A quote in a disk serial ends the argument early and shortens the serial | Fixed: quotes are stripped from the serial as they already were from the name |
| b08 #12 | A stale Ventoy completion file that cannot be deleted turns a failed run into a success | Fixed: with a stale file left, only the exit code counts |
| b08 #13 | A source that fails in the middle passes a first-byte probe, so every queued drive is cleaned | Fixed: the probe reads 64 places across the file, including the last block |

Not run on hardware: the download, the restore stop and the DISM fallback were exercised by the shape of the code and the schedule, size and probe by real tests; a real DISM capture with skipped files and a real Ventoy run were not.

Left, with reasons:

| Report | Finding | State |
|---|---|---|
| b07 #6 | A full backup deletes an existing `.dfnew` staging file | Not changed: the name is the app's own staging file |
| b07 #7, #8 | Verification of one file and promotion or restore of another that replaced it in between | Open: needs the file held open, or hashed, across the whole step |
| b07 #11 | The DISM clone capture is declared verified after reading only metadata | Fixed: after the capture the image is read back in full with `wimlib verify` (`VerifyDismCaptureAsync`), before the target is cleaned; a failure deletes the scratch image and stops the clone with `ErrDismWimVerify`. The old log line that called a metadata read "complete" is reworded. Not run against a live DISM capture (needs elevation and ~half an hour) |
| b08 #5 | An existing `.part` is deleted or truncated | Not changed: it is the download's own staging name |
| b08 #14, #15 | Unbounded Ventoy archive; any validly signed executable accepted as the cached engine | Open |

### Round 7, group "NTFS clone"

Fixed (this commit):

| Report | Finding | State |
|---|---|---|
| b10 #8 | An unreadable `$ATTRIBUTE_LIST` leaves the file's data record unknown and the file is written empty | Fixed: the file is marked incomplete (no more zero-byte "success") |
| b10 #9 | A named stream whose name does not fit its attribute is read as the unnamed stream and overwrites the file's contents | Fixed: the attribute is skipped and the file marked incomplete |
| b10 #10 | An extension record named by the list is merged without checking it belongs to this file | Fixed: it must be in use and point back to this record, else the file is marked incomplete |
| b10 #1 | A file whose parent folder is a junction or symlink is written through it | Fixed: no file is written below a link; it is counted as a copy error. Checked per folder and cached for the run |
| b09 #11 | A junction on the target stands in for a folder the source holds, so a whole missing subtree reports zero differences | Fixed: counted as a difference |
| b09 #10 | A folder the account may not list is skipped without a word in the verification | Fixed: counted as unverifiable, on either side |
| b10 #2, #4, #14 | Deleting a file the call never created; negative size as an empty success | Already fixed in earlier groups |

Elevated engine tests 17 of 17 pass with these changes (real NTFS volumes on virtual disks). A hand-made MFT with a damaged attribute list or a foreign extension record was not built; those fixes are covered by the shape of the code. The junction-hides-subtree check has a real test.

Left, with reasons:

| Report | Finding | State |
|---|---|---|
| b10 #12 | A compressed file the source ends early is kept as a short file | Left as flagged: it is counted with the zero-filled gaps, so the clone is reported for review, not as clean; the file is not padded |
| b10 #3, #5, #6 | Drive letter reassigned during a clone; raw and file-system reads from different volumes; drive-letter cleanup | Partly fixed: data-partition sources are pinned when planned and compared before each snapshot (the long window); raw and file-system reads from different volumes (#5) and letter cleanup (#6) stay open |
| b10 #11 | A hard-link fallback copy loses its streams and security | Open |

### Round 7, group "recovery and analysis"

Fixed (this commit):

| Report | Finding | State |
|---|---|---|
| b01 #10 | Stopping an image written over an existing file leaves a short image under the complete one's name | Fixed: staged as `name.dfnew` and swapped in only when whole; Stop or a failure leaves the previous file untouched. With no file there, it is written straight to the name as before. A real test covers both |
| b01 #2 | Imaging over a hard-linked name truncates the other name too | Fixed by the same step: the swap replaces the name, not the data the other name holds |
| b01 #3 | The same-volume check answers "no" when the volume queries fail | Fixed: when the volumes cannot be told apart it answers "same" (as its own summary says), except for a network share |
| b04 #5 | The copy kept as survivor can vanish after the confirmation, so the ticked ones are the last | Fixed: after the confirmation, a set whose every remaining copy would go keeps its newest one |
| b04 #15 | The picture's pixel limit is read from one open of the file and the decode opens the path again | Fixed: one open for both |
| b02 #3, b01 #7, b01 #11 | ZIP staging name, Recycle Bin link, session save | Already fixed in earlier groups |

Elevated engine tests 17 of 17 pass with these changes.

Left, with reasons:

| Report | Finding | State |
|---|---|---|
| b02 #15 | Two scans can enter while the first is still looking up the volume's identity (a quick scan, then the Recycle Bin button) | Fixed: all five recovery scan entry points (quick, Recycle Bin, deep, open image, resume deep) claim one slot with `TryEnterRecoverScan` in the same turn as the busy test, before their first await, and release it in their finally (`_recoverScanEntered`); a second press answers "busy" instead of replacing the first scan's cancellation source (`RecoverScanEntryTests`) |
| b02 #4, #6, b04 #6, #12 | Cleanup deleting a file another process created at the same path; source re-opened after the destination dialog; shell delete resolving names again; Undo restoring a different file with the same size | Open: each needs a held handle or file identity across the step |
| b04 #7, #8 | Clean categories (history, browser, recent) act on the elevated user's profile when that is not the person at the keyboard | Fixed: the file categories (browser caches, recent files, thumbnails, app caches, temp) resolve the person at the keyboard's profile with the rule the registry ones already used - the owner of the console session's explorer.exe, profile folder from `ProfileList` (`ResolveAppDataRoots`, `UserAppDataRoots`); the process's own folders stay in use when the person is the same or cannot be told (`CleanInteractiveProfileTests`). Not tried with a second Windows account |

### Round 7, group "secure deletion"

Fixed (this commit):

| Report | Finding | State |
|---|---|---|
| b04 #3 | The single-file secure delete overwrites whatever file holds the name when it runs, not the one the person confirmed | Fixed: the file's identity is read before the confirmation; the worker refuses a file that is not that one (message in 17 languages). A real test replaces the file and checks it is left alone |
| b04 #4 | After the overwrite the name can belong to another file, which is then renamed and deleted | Fixed: the identity is checked again before the rename |
| b04 #10 | A hidden stream that could not be overwritten is swallowed and the run reports success | Fixed: after the file is gone the person is told its hidden streams may still be recoverable (17 languages) |
| b04 #11 | A delete that fails after the rename leaves the overwritten file under a random name nobody was told | Fixed: its own name is put back and the error reported |
| b06 #5 | The folder shredder renames and deletes a file that replaced the one it overwrote | Fixed: same identity check before the rename; the replacement is left alone and not counted |
| b06 #3 | A folder above a listed file swapped for a junction after the walk | Fixed for the immediate folder: refused; the file itself and every level above are not re-walked |
| b06 #4 | The free-space wipe trusts the drive letter through the confirmation | Fixed: the disk's identity and the letter's volume are checked again before the first fill file |
| b06 #12 | Folders the account may not list are skipped without a word by the folder shredder | Already fixed (reported as unreadable) |

Not run on a hard disk: the single-file path was exercised by a real test on an ordinary file in the temp folder (the overwrite runs for any file when asked to); an HDD-only free-space wipe and a stream that refuses a write were not.

Left, with reasons:

| Report | Finding | State |
|---|---|---|
| b06 #11 | The zero-fill wipe on a folder with inherited compression can allocate far less than it claims | Open |
| b06 #16 | Two instances share one wipe-active marker | Open |
| b06 #3 (deeper levels) | A junction swapped in higher than the immediate folder | Fixed for the shredder: before each file the whole chain of folders between the chosen folder and the file is re-checked (`IsBehindLinkUnder`), not only the immediate folder. A swap in the instant between that check and the first write is still possible and needs a held handle |

### Round 7, group "state and settings"

Fixed (this commit):

| Report | Finding | State |
|---|---|---|
| b13 #6 | A failed or interrupted settings save destroys the previous valid settings (both the JSON and the INI file are truncated first) | Fixed: written to `name.new` and swapped in with `File.Replace`; the old file survives any failure. A real test covers it |
| b13 #4 | An elevated settings write follows a link and overwrites an unrelated file | Fixed: a settings file that is a symbolic link or has a second hard link is refused. A real test links the INI to a document and checks the document is untouched (skipped quietly on an account that may not create symbolic links) |
| b13 #8 | The INI loader reads without a limit | Fixed: the same 1 MiB bound as the JSON loader |
| b13 #1 | A user-writable snapshot record can name any snapshot for the elevated start to delete | Partly fixed: a record is honoured only when its file name is the snapshot's own id, as the writer names it, so a record cannot be dropped under an arbitrary name. A person who can write that folder can still name a real snapshot id; proving DriveForge created a snapshot is not possible from a text file |
| b13 #2 | The BitLocker recovery-key folder check accepts a folder mounted from the target disk | Fixed: besides the drive letter, the folder's volume is compared with each target letter's volume |
| b13 #5 | A failed BitLocker encryption still sends a success notice | Fixed: the completion notice is a failure when the encryption failed (the dialog already said so) |
| b13 #9 | A drive that will not eject turns a finished image write into a reported failure | Fixed: the eject failure goes to the log |
| b13 #3 | Auto-eject uses the disk number after a modal dialog | Already fixed in the disk-reuse group |

Left, with reasons: b13 #7 and b13 #10-#12 not re-read in this pass (see the lists above for the same problem in other files).

### Round 8

| Report | Finding | State |
|---|---|---|
| b06 #11 | The free-space wipe on a folder with inherited compression can allocate far less than it claims | Fixed: after the attempt to turn compression off, a folder that is still compressed stops the wipe with a message (17 languages) instead of reporting a wipe that overwrote nothing |
| b06 #16 | Two instances share one wipe-active marker, so the first to finish unprotects the other's fill files | Fixed: one marker per process; the start-up sweep stays away while any fresh marker exists |
| b02 #15 | Two scans entering before the busy flag | Left: the scan buttons are disabled before the first await, so the same button cannot enter twice; only the Recycle Bin button is not disabled by the other scans, a narrow window |
| b06 #3 (deeper levels), b02 #4/#6, b04 #6/#12, b04 #7/#8 | Need a held handle or file identity across a step, or the interactive user's profile | Still open |

### Round 8, found on hardware

| Finding | State |
|---|---|
| Stopping an image written over an existing file kept the old image, as intended, but the dialog still said "A partial image was saved to ...", which reads as if the complete image had been replaced | Fixed: the dialog now says the new image was discarded and the previous one kept unchanged (17 languages). A real test checks the flag. Found by the person testing: the old image's hash was identical after the stop |

## UI: image and session actions are visible buttons (2026-12-20)
The Recover screen's "..." overflow menu (Create disk image, Create image of the whole drive, Open image,
Save session, Open session) is replaced by a row of five buttons under the toolbar, named after their language
keys so the generic translation pass covers them. The index-based menu translation and its two pinning tests are
gone; `RecoverImageButtonsAreVisibleTests` checks the five buttons, their handlers and their keys in 17 languages.

## Back up to image: choice of source drive (2026-12-20)
The screen offers a "Drive to back up" list (fixed, ready NTFS volumes; this Windows first and by default). The
snapshot, the used-bytes estimate, the image name and the blocked-file hint follow the chosen volume. A scheduled
(unattended) run ignores the list and always saves this Windows. Run on a real second volume (a 5 GB NTFS test volume on Disk 2): 7 files, wimlib verify passed, extracted files identical by SHA-256.

## Clone confirmation: the time estimate is capped at a real clone rate

Measured 2026-12-20 on a real Fast Clone (123.2 GB, 283,343 files) to a USB SSD: the confirmation dialog said "about 12 minutes" (the speed test's 80 MB burst rate multiplied over the whole clone); the copy took 55 minutes and the content verification 7 more (1h02 in all). A clone is not one sequential write, so `EstimateOperationTime` now caps a clone at the rate of the last clone this PC finished (`_lastCloneMbps`, saved in `settings.json` as `LastCloneMbps`, recorded by `RawNtfsWriteCloneAsync` only from an uninterrupted, error-free copy of at least 1 GB and 30 s, and read back only between 1 and 5000 MB/s), else at a flat 60 MB/s. The sentence says which ("at the speed of your last clone on this PC (N MB/s)" or "at the typical speed of a full clone ..."). Restores and other non-clone flows are unchanged. Test: `CloneTimeEstimateTests`.

## Round 9: review of everything changed since round 8 (14 findings)

Codex was given the diff from round 8 to the pop-up window (35 files, about 86 KB) and asked for defects it could demonstrate.

| # | Finding | Verdict |
|---|---|---|
| 1 | The live system-disk query cast `IsBoot`/`IsSystem` with `[bool]`, so a missing value became "false" = "not a system disk" | Fixed: the values are sent as they are; a missing one stays null and `IsSystemDisk` reads it as "system" |
| 2 | A destructive pop-up whose caller gives no default button gets the first (affirmative) one | Not changed: Windows did the same, and every destructive caller passes an explicit safe default (pinned by the "RULE 3" invariant) |
| 3 | Tab to the non-default button, press Enter: it is activated | Not a defect: in WPF Enter fires the button marked default, Space fires the focused one - the same as Windows. Enter on a focused "OK" in an OK/Cancel window with Cancel as default fires Cancel |
| 4 | A junction swapped in after the shredder's ancestor checks | Known and left: the instant window of b06 #3 (needs the file held open through the steps) |
| 5 | Clean falls back to the elevated account's folders when the interactive profile cannot be read | Left on purpose: the files are caches and recent lists, and refusing to clean at all would be worse; the fallback is the old behaviour |
| 6 | "Temp" also lists the elevating account's temp folder | Left on purpose: it was in the list before; temp files only |
| 7 | The backup source is remembered as a drive letter | Fixed: the list remembers the volume behind each letter; it is compared at the start and again after the destination dialog, before the snapshot |
| 8 | PID reuse between the start-time check and `OpenProcess` | Fixed: the start time is read from the OPEN handle (`GetProcessTimes`, `HandleStartedAt`) and a different one is refused; test with a real process |
| 9 | Two quick Pause clicks act on different process-tree lists | Fixed: `_pauseBusy` ignores a click while one is in progress |
| 10 | The pop-up window read `Application.MainWindow` before asking whether it was on the UI thread (it throws off-thread) | Fixed: the dispatcher is asked first |
| 11 | The output bound counted characters before a line, so one endless line was kept whole | Fixed: a line is cut at 64 K characters before it is kept or queued |
| 12 | A drive unplugged while the backup list is built made the list throw | Fixed: that drive is skipped |
| 13 | A chosen junction root made every file below it "behind a link" | Fixed: only the folders below the chosen one are judged |
| 14 | A saved clone speed of exactly 1 MB/s was accepted but ignored | Fixed |

Tests: `RoundNineFixTests` (a real junction for 13, the 5-million-character line for 11, source pins for 1, 9, 10, 12, 14); 870 pass.

## Round 10: review of the round-9 fixes (5 findings)

Codex was given the diff of the fixes themselves, to catch regressions. It found no wrong-disk or file-deletion regression.

| # | Finding | Verdict |
|---|---|---|
| 1 | `Dispatcher.Invoke` from a worker deadlocks if the UI thread waits synchronously for that worker | Not changed: the app waits with `await`, never by blocking the UI thread; nothing in the diff shows such a caller |
| 2 | Resume opens with an extra access right; if only that right is denied the process stays frozen | Fixed: Resume falls back to the bare suspend/resume right and thaws on the number check alone (a spare resume is harmless, a frozen process is not) |
| 3 | The 50 ms tolerance on the start time could accept a replacement process | Fixed: both times are the same FILETIME to the tick, so the tolerance is 2 ms |
| 4 | Cutting a line at 64 K characters can split a surrogate pair | Fixed: the cut backs up one character when it would split a pair |
| 5 | A drive-root choice ("D:\\") made the root itself look like a folder below it | Fixed: trailing separators are ignored in the comparison |

Tests: `RoundTenFixTests`, and the real-process test now also refuses a start time 10 ms off; 874 pass.

## Round 11: review of the volume-identity pin (5 findings)

| # | Finding | Verdict |
|---|---|---|
| 1, 4 | A volume id that cannot be read meant no pin at all, so a replacement volume was accepted (interactive), or the whole check was skipped | Fixed: a drive picked on screen needs BOTH the remembered and the current volume to be known and equal (`SourceVolumeMatchesPin`); an unreadable id is refused. Nothing picked (this Windows) and a scheduled run are unchanged |
| 2 | A data partition whose id was unreadable when planned skipped the check | Fixed: such a job is not cloned (the Windows clone is unaffected) |
| 3 | A rebuilt source list pinned whatever now held the picked letter | Fixed: the pick is kept only if it is still the same volume; the other drive is listed but not chosen |
| 5 | Two jobs with the same source letter overwrite each other's pin | Not reachable: a letter belongs to one partition in the list the jobs are built from |

Tests: `VolumeIdentityGapTests`; 877 pass.

## Round 12: review of the round-11 fixes (3 findings)

| # | Finding | Verdict |
|---|---|---|
| 1 | A pick whose volume id could never be read was kept for whatever then held its letter after a list rebuild | Fixed: with a pick on screen, it is kept only when its remembered id is known and equal |
| 2 | After a refused pick the fallback selected the first drive in the list | Fixed: a refused pick stays refused; with no pick the backup saves this Windows, as before |
| 3 | When no data-partition id can be read, every extra partition is skipped | Intended: it fails closed; each skip is counted and reported at the end of the clone (`MbCloneDataFail`), and the Windows clone is unaffected |

Tests: the pin test now pins both rules; 877 pass.
