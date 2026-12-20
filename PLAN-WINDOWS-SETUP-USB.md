# DriveForge — Windows Setup USB implementation plan

## 1. Recommended architecture

**Ship a native FAT32 installer builder with WIM splitting.** It produces conventional Windows installation media, uses engines DriveForge already has, and requires no additional bootloader.

| Approach | Advantages | Disadvantages | Decision |
|---|---|---|---|
| **A. FAT32 + split WIM** | Native UEFI boot, BIOS support, straightforward layout, existing wimlib | Splitting takes time, oversized ESD needs special handling | **Ship first** |
| B. FAT32 boot + NTFS data | Preserves large installation images intact | More complicated boot configuration and Setup source discovery, two partitions consume space | Defer |
| C. Ventoy + single ISO | Existing integration, minimal new implementation | Third-party boot environment, additional download, possible Secure Boot enrollment | Keep as existing alternative |
| D. NTFS + UEFI:NTFS loader | Handles large files, established approach | Additional trusted boot components, Secure Boot compatibility and maintenance burden | Defer indefinitely |

### Disk layout

Offer two explicitly named USB partition schemes.

| USB scheme | Layout | Firmware compatibility |
|---|---|---|
| **MBR — BIOS + UEFI (recommended)** | Single primary FAT32 partition, active, NT60 boot code | Legacy BIOS and compatible UEFI firmware |
| **GPT — UEFI** | Single FAT32 EFI System Partition | UEFI |

- Default to MBR for broad compatibility. Do not promise conventional legacy BIOS boot from GPT.
- Cap the FAT32 partition at approximately 32 GiB for compatibility with Windows formatting tools. Leave additional space unallocated in MVP and disclose this before confirmation.
- The USB partition scheme and the destination SSD/HDD partition scheme are separate decisions. Windows Setup's boot mode determines the normal installation scheme on the destination.
- Support nominal **8 GB sticks** using calculated capacity requirements. Some ISOs will genuinely be too large, so never guarantee that every ISO fits.

## 2. UI placement and naming

**Add a dedicated navigation task immediately above the existing Windows creation task.** Someone looking for an installer should find it directly, without discovering a secondary option inside an unrelated workflow.

| Navigation task | Subtitle |
|---|---|
| **Windows Setup USB** | Create a bootable USB to install Windows 10 or 11 on a PC. |
| **Portable Windows USB** *(rename Create Windows USB)* | Install Windows directly onto a USB drive and run it from there. |
| **Write ISO to USB** *(rename Bootable USB from ISO)* | Write a disk image directly to USB. Recommended for Linux and hybrid ISOs. |
| **Multi-boot USB** | Keep existing wording and behavior. |

- Add `NavWindowsSetup` and append `ModeWindowsSetupUsb=6`. Preserve all existing mode indices.
- Show ISO picker, target USB, partition scheme, estimated required space, available capacity and Start.
- Hide edition selection, apply-image options, VHDX controls and portable-Windows settings.
- When raw ISO mode detects a Windows installer, offer **Switch to Windows Setup USB**, preserving the selected ISO.
- Use **Create Setup USB** as the Start button label. Localize everything through `L("Key")` in all 17 languages.

## 3. File and class layout

| File | Responsibility |
|---|---|
| `MainWindow.WindowsSetupUsb.cs` | Mode entry, operation orchestration, confirmation, progress, cleanup and completion |
| `MainWindow.WindowsSetupUsb.Preflight.cs` | Mount inspection, target checks, capacity planning and readiness |
| `WindowsSetupUsbPlan.cs` | Immutable plan, partition scheme, source manifest, capacity and split decisions |
| `WindowsSetupUsbBuilder.cs` | File copying, wimlib execution, boot preparation and verification |
| `WindowsSetupUsbTests.cs` | Pure helper and planning tests |
| `WindowsSetupUsbInvariantTests.cs` | Source-level integration and safety checks |

### Small, independently testable static helpers

- `InspectSetupSource` — classify WIM, ESD and boot-file availability from a manifest.
- `ChooseInstallImageStrategy` — copy, split, convert or reject.
- `CalculateFat32PartitionBytes` — account for disk geometry, alignment and partition cap.
- `EstimateSetupSpace` — calculate allocation-rounded file sizes, filesystem overhead and safety margin.
- `BuildSetupCopyManifest` — exclude the original installation image when replacing it with split files.
- `ValidateSetupBootFiles` — determine required files for the selected firmware support.
- `BuildSplitWimArguments` and `BuildBootsectArguments` — construct validated process arguments.

### Minimal existing changes

- **MainWindow.xaml / navigation:** add task, mode item, scheme selector and localized labels.
- **Mode-selection handler, `UpdateDriveVerdict()`, `UpdateStartReadiness()`:** dispatch to Setup-specific helpers.
- **Start handler:** route mode 6 to the new orchestration method using the existing operation guard.
- **`MainWindow.Preflight.cs`:** isolate the existing 40 GiB requirement to apply mode. Preserve its current behavior.
- **`DiskpartScript.cs`:** add `BuildSetupMbrLayoutDiskpartScript` and `BuildSetupGptLayoutDiskpartScript`, with exact-output tests.
- Reuse `MountIsoAsync`, `FindInstallImage`, `CleanDiskAsync`, verified wimlib acquisition, existing confirmation infrastructure and process-control facilities.
- Leave `MainWindow.IsoMultiBoot.cs` and the existing portable-Windows layout unchanged.

Keep every source file below 3,000 lines and every method below 200 lines. Split orchestration into named stages from the outset.

## 4. Operation flow

**T** = testable without physical USB hardware, including mocked integration tests. **H** = requires actual media or firmware validation.

| Step | Implementation | Test |
|---|---|---|
| 1. Acquire operation | Enter existing reentrancy guard, capture cancellation state and target identity. | T |
| 2. Inspect ISO | Mount read-only, locate installation image, enumerate files and validate Setup structure and boot files. | T |
| 3. Plan output | Select layout, image strategy, partition size and estimated output space. Reject unsupported sources before erasing anything. | T |
| 4. Prepare dependencies | Resolve verified wimlib when needed. Check bootsect availability, target accessibility and any temporary workspace requirements. | T |
| 5. Confirm | Show the destructive confirmation with explicit Cancel default. | T |
| 6. Revalidate | Re-enumerate disk number, serial, model, capacity and safety exclusions immediately before the first disk write. Abort on mismatch. | T/H |
| 7. Prepare USB | Use checked `CleanDiskAsync`, create selected partition table, format FAT32, assign an available letter and verify its disk ownership. | H |
| 8. Copy files | Copy ISO tree with relative paths preserved, excluding any installation image scheduled for replacement. Report byte progress. | T/H |
| 9. Write installation image | Copy directly or generate split WIM parts into `sources`. Check engine exit status and output sizes. | T/H |
| 10. Prepare boot | For MBR, install NT60 partition and MBR boot code with bootsect. For GPT, retain the ISO's native EFI boot files. | H |
| 11. Verify | Validate manifest, file sizes, boot files, split-image sequence and installation-image readability. Flush pending writes. | T/H |
| 12. Finish | Report success or incomplete media, release owned mounts and temporary resources, restore UI and release guard in `finally`. | T/H |

### Image handling

- FAT32 maximum individual file size is **4,294,967,295 bytes**. Compare exact bytes.
- Copy fitting `install.wim` or `install.esd` unchanged.
- Split oversized `install.wim` using wimlib with **3,800 MiB** parts named `install.swm`, `install2.swm`, etc., together in `sources`.
- Validate actual part sizes. WIM splitting can produce oversized parts when an individual resource exceeds the requested size.
- Reject oversized ESD in MVP with a clear explanation. Add ESD-to-WIM export and splitting later.
- Reject oversized unrelated files, missing `boot.wim`, ambiguous installation images and unsupported boot architectures before destructive work.
- For borderline 8 GB cases, offer temporary local staging of split files to establish actual output size before cleaning. Check scratch capacity first.

### Safety and execution details

Suggested confirmation text:

> **Erase USB drive and create Windows Setup media?**  
> Disk 3 · SanDisk Ultra · 7.45 GiB  
> Current contents: E: BACKUP, F: DATA  
> All partitions and files on this disk will be permanently deleted.  
> New layout: MBR · FAT32 · BIOS + UEFI  
> Source: Windows11.iso  
> **[Cancel] [Erase and create]**

- Reject system disks, disks containing the selected ISO or scratch files, and targets whose identity cannot be established reliably.
- Validate the Microsoft signature of ISO-sourced `bootsect.exe` before elevated execution. Never execute the ISO's `setup.exe`.
- Use the verified target volume explicitly for bootsect. Never use broad targets such as `ALL` or `SYS`.
- Implement cooperative pause and cancellation during streaming copies. Reuse engine pause/stop support where available. Mark non-interruptible disk operations clearly and honor pending requests at safe boundaries.
- Cancellation after cleaning leaves incomplete media. Say so explicitly. Never claim rollback.
- Verify `bootmgr`, `boot\BCD`, `sources\boot.wim`, Setup files and architecture-appropriate EFI fallback loader, including `EFI\BOOT\BOOTX64.EFI` for x64.
- Do not use `bcdboot`. The Microsoft ISO already supplies the Windows Setup boot environment.

Suggested success message:

> **Windows Setup USB is ready.**  
> Restart the destination PC and select this USB in its boot menu. Choose the installation drive in Windows Setup.

## 5. Test plan

### Automated tests

- **Capacity:** decimal 8 GB devices, exact-fit boundaries, allocation overhead, 32 GiB cap, insufficient capacity and large disks.
- **Installation images:** below, exactly at and above the FAT32 limit, oversized ESD, missing images, split numbering, oversized split resource.
- **Layouts:** exact diskpart scripts, active flag only on MBR, correct GPT partition type, explicit disk and volume selection.
- **Manifest:** nested paths, case-insensitive Windows paths, exclusions, missing EFI/BIOS files and unsupported large files.
- **Failure injection:** mount failure, disk replacement, wimlib error, bootsect error, unplugging, cancellation, pause/resume and cleanup.
- **Regression:** existing six modes retain their indices, thresholds and behavior. Windows Setup never invokes the portable apply pipeline.
- **Source invariants:** 17 complete translations, safe dialog default, serial recheck before first write, operation guard, verified dependencies, file/method limits.

### Manual acceptance — sacrificial USB required

| Media and firmware | Expected result |
|---|---|
| 8 GB, Windows 10, MBR, legacy BIOS | Boots to standard Windows Setup and reaches disk selection |
| 8 GB, fitting Windows 11 ISO with oversized WIM, MBR, UEFI | Boots and recognizes split installation image |
| GPT, Windows 11, UEFI Secure Boot enabled | Boots without third-party enrollment |
| MBR, UEFI Secure Boot enabled | Native EFI boot on compatible firmware |
| 64 GB or larger stick | Correct FAT32 cap, disclosed unused space, successful boot |
| Undersized or swapped stick | Rejected before destructive write |

Also test Stop during copying and splitting, deliberate USB removal, and a complete installation onto a disposable SSD or VM disk. **Reaching the partition screen alone does not prove that all SWM parts are usable.**

## 6. Ranked risks and owner decisions

| Priority | Risk | Recommendation |
|---|---|---|
| P0 | Wrong disk erased | Require stable identity, immediate revalidation and verified volume ownership |
| P0 | 8 GB capacity varies by ISO | Calculate actual requirements, stage borderline split images, reject impossible fits |
| P1 | Elevated execution from untrusted ISO | Verify bootsect signature and restrict accepted sources |
| P1 | BIOS/UEFI firmware variation | Default MBR, provide GPT explicitly, test real machines |
| P1 | Oversized ESD and unusual WIM resources | Reject safely in MVP, add conversion later |
| P2 | Windows 11 bypass behavior changes across releases | Separate optional enhancement with build-specific acceptance tests |
| P2 | Unused capacity on large sticks | Disclose in MVP, consider an additional data partition later |

**Defer requirement and local-account bypasses.** Existing apply-target registry edits cannot simply be reused because the destination Windows installation does not exist yet. Investigate installer-specific `autounattend.xml` generation later, keeping standard Microsoft Setup as the default.

## 7. Delivery estimate

| Phase | Scope | Engineer days |
|---|---|---:|
| 1 | UI, translations, planning helpers, preflight and unit tests | 1.5–2 |
| 2 | Disk preparation, copying, splitting, bootsect and verification | 2–3 |
| 3 | Pause/Stop, failure recovery, safety invariants and regression tests | 1–2 |
| 4 | Firmware, 8 GB and end-to-end installation validation | 1–2 |
| **MVP total** | **Native x64 Windows 10/11 installer creation** | **5.5–9** |
| Follow-up | Oversized ESD conversion | 1–2 |
| Follow-up | Optional Windows 11 customizations and release-specific validation | 2–4 |

**Release recommendation:** Ship the dedicated Windows Setup USB task with native FAT32, MBR/GPT selection and WIM splitting first. Retain Ventoy as the independent multi-boot option. Make successful installation from split media on an 8 GB stick a release criterion.

---
# Addendum: second Codex review, checked against the code and a real ISO (2026-12-20)

Measured on `Windows11_Client_x64_en-us_26300_9457.iso` with the bundled wimlib 1.14.4:
- ISO 9,047,330,816 bytes; all files 8.42 GiB; `install.wim` 8,155,984,950 bytes (11 editions, LZX), the only file over 4 GiB. No `install.esd`.
- `boot\bootsect.exe` (112,048 bytes) is present and its Authenticode signature is Valid (Microsoft Windows). `bootmgr`, `boot\BCD`, `efi\boot\bootx64.efi`, `sources\boot.wim` (612 MB), `setup.exe` are all there. Files carry the ReadOnly attribute.
- Exporting ONE edition (Pro) gives a 7.08 GiB WIM (the editions share data, so one edition is almost as big as all of them): 78 s. `wimlib split ... 3800` then gives two parts, 3,979,061,040 and 3,617,927,407 bytes, both under 4,294,967,295: 39 s.
- Consequence: this ISO does NOT fit an 8 GB stick (about 8.5 GB after splitting); it needs 16 GB. "Works with 8 GB" holds only for ISOs whose content is under about 7.4 GiB. The preflight must compute the fit from the real sizes and say "needs a 16 GB stick" before anything is erased. Untested idea: a solid (LZMS) export could cut the image to about half.

Decisions after the review:
1. MVP = MBR + active FAT32 only (boots BIOS and UEFI machines). GPT is deferred: assigning a letter to an ESP-typed partition with diskpart is restricted.
2. Boot step is `bootsect /nt60 X: /mbr`, with X: the verified USB volume. Copy `bootsect.exe` to a protected temp folder, re-verify its signature after the copy, run it from there (never from the ISO).
3. Write boot-critical files LAST (bootmgr, boot\, efi\) so an interrupted stick does not look bootable; read back sizes and the whole SWM set after flushing.
4. Stage the split in a scratch folder BEFORE erasing when the fit cannot be proven; reject if a part would exceed the FAT32 limit.
5. x64 only in the MVP; detect and refuse other architectures clearly. Show the editions found. No Windows 11 requirement bypass in the MVP.
6. Existing gaps found by the review, not specific to this feature: no cross-process guard (a second DriveForge instance); no check that the ISO or scratch space lives on the target disk (verify per flow when implementing).
7. Hardware acceptance is a release criterion: install from a 2-part split set, in BIOS and in UEFI, onto a disposable disk or VM.

## Addendum 2: test matrix by Windows version (owner's request: test older and other editions before building)
Stick size is NOT a requirement; the preflight computes the fit and names the size needed ("needs 16 GB"). Only one ISO is on this PC today (Windows 11 Insider 26300, 8.43 GiB, needs 16 GB). Official ISOs to collect, each tests a different path:

| ISO | Approx. size | What it proves |
|---|---|---|
| Windows 10 22H2 x64 | ~5.5-6.2 GB, install.wim ~4.5-5 GB | the real split path (over 4 GiB) on a stick that can be 8 GB |
| Windows 11 current retail x64 | ~5.5-7 GB | the main use case; split; UEFI |
| Windows 8.1 x64 | ~3.5-4.2 GB, install.wim often under 4 GiB | no-split path; BIOS and UEFI |
| Windows 7 SP1 x64 | ~3 GB, install.wim ~2.9 GB | no-split path; BIOS only (UEFI needs bootmgfw.efi copied to efi\boot\bootx64.efi; no USB 3 drivers in the stock image) |
| Windows 11 Insider 26300 (have it) | 8.43 GiB | rejection of a too-small stick; 16 GB stick end to end |

Version detection: read Major.Minor.Build from the WIM metadata (`wimlib-imagex info`) so the app can pick the path (split or not, BIOS-only warning for Windows 7) and refuse unsupported images before erasing.
Not yet possible here: install tests inside a VM (no hypervisor until the Windows upgrade); each stick must be booted on real hardware or in a VM afterwards.

## Addendum 3: the ISOs in C:\Users\Pc\Desktop\windows, inspected read-only (2026-12-20)
| ISO | Size | Findings | Path it exercises |
|---|---|---|---|
| Win10_22H2_English_x64 | 6,140,975,104 (5.71 GiB of files) | 11 editions, build 19041, x86_64; `install.wim` 5,181,270,654 (over 4 GiB, the only one); `boot.wim` 677 MB; `bootmgr`, `bootmgr.efi`, `efi\boot\bootx64.efi`, `boot\bootsect.exe` present | the split path; fits an 8 GB stick (about 6.1 GB after splitting) |
| Win7_HomePrem_SP1_English_x64 | 3,320,903,680 (3.11 GiB) | 4 editions, 6.1.7601, x86_64; `install.wim` 2,954,401,643; no file over 4 GiB; `efi\` folder exists but has NO `bootx64.efi` and no `bootmgfw.efi` | the no-split path; BIOS only; UEFI would need `bootmgfw.efi` taken out of the image (`windows\boot\efi\`) and renamed `bootx64.efi` |
| en_windows_xp_professional_sp3_x86 | 617,754,624 (0.57 GiB) | no WIM, no bootmgr: `I386\ntldr`, `txtsetup.sif`, `winnt32.exe`; text-mode setup | OUT OF SCOPE for this feature: a different (NT5) boot chain, would need `bootsect /nt52` and AHCI drivers; classify and refuse with a clear message |
Still wanted: Windows 8.1 x64 (no-split, BIOS+UEFI) and a current retail Windows 11 ISO.

## Addendum 4: CORRECTION about the Windows 11 ISO (2026-12-20)
Earlier text calls `Windows11_Client_x64_en-us_26300_9457.iso` an "Insider/preview" build and expects a retail Windows 11 ISO of about 6-7 GB. That was wrong. Microsoft's own download page (microsoft.com/software-download/windows11, "Current release: Windows 11 2026 Update, Version 26H2") serves exactly this file name, and its published SHA-256 for "English 64-bit" (BD4307DF32BC8AF33B39CCECB1174AEB345386630F89A2B86C7A4E36B55EA650) matches the file in Downloads and the copy in Desktop\windows. So this IS the current retail ISO: 8.43 GiB, `install.wim` 8,155,984,950 bytes (11 editions), and it needs a 16 GB stick. Exporting one edition does not help (7.08 GiB). Nothing more needs downloading for the Windows 11 test.
Test set now complete for the MVP: Windows 11 26H2 (needs 16 GB; split), Windows 10 22H2 (fits 8 GB; split), Windows 7 SP1 (no split; BIOS only), Windows XP (refused). Windows 8.1 still wanted.

## Addendum 5: Windows 8.1 ISOs added (inspected read-only, 2026-12-20)
| ISO | Size | Findings | Path |
|---|---|---|---|
| Win8.1_English_x64 | 4,320,526,336 (4.10 GiB of files) | 2 editions (8.1, 8.1 Pro), build 9600, x86_64; `install.wim` 3,688,781,133 (under 4 GiB, no split); `efi\boot\bootx64.efi` present; `bootsect.exe` valid | no-split path with BIOS + UEFI |
| Win8.1_English_x32 | 3,209,969,664 (3.03 GiB) | same editions, x86; `install.wim` 2,734,876,158; NO `bootx64.efi` and no `bootia32.efi` (only `efisys.bin`); `bootsect.exe` valid | no-split, BIOS only. Decision: accept x86 media as BIOS-only with a clear note (the plan said x64 only) |
Full matrix for the MVP: Win11 26H2 x64 (16 GB, split), Win10 22H2 x64 (8 GB, split), Win8.1 x64 (no split, BIOS+UEFI), Win8.1 x86 (no split, BIOS only), Win7 SP1 x64 (no split, BIOS only), XP SP3 (refused).

## Addendum 6 - Phase 2 design review (Codex, 2026-12-21): decisions

Codex answered NO-GO for the first draft of the write flow and GO once three things change. Adopted:

1. **No destructive step is addressed by a bare drive letter.** After diskpart the new volume is found independently (partition -> disk number, filesystem, offset, size, volume GUID) and all copying and verification go through the volume GUID path. Immediately before bootsect the letter is proven again to belong to the target disk. The remaining hot-swap race (diskpart and bootsect reopen devices by name) is documented, not claimed closed. Target must be a positively identified USB/external physical disk (not system, not internal).
2. **bootsect comes from the ISO but is not trusted blindly:** copied into a protected temp folder, Authenticode must be Valid and the signer a Microsoft one AFTER the copy, absolute path, protected working directory, no `/force`. Command: `bootsect.exe /nt60 X: /mbr`. Fails closed if trust cannot be established.
3. **Bootability is published last.** Partition stays INACTIVE until the end. Order: payload -> flush -> verify -> bootsect -> boot files (bootmgr, bootmgr.efi, boot\, efi\, bootx64.efi last) -> flush -> activate -> verify again.
4. **Staging for the split:** the install image is split into a scratch folder first when there is room (image size + 1 GiB); the real part sizes are measured and the capacity check is repeated with them BEFORE anything is erased. If there is no room, split straight onto the stick (said in the dialog). Part count/size from the plan is only an estimate (an indivisible resource can exceed 3800 MiB).
5. **Windows 7 / 8.1 never get a split set** (only whole images) until a real install from a wimlib split set has been tested; Windows 10/11 use install.swm, install2.swm ... (found automatically, no /SWMFile).
6. **Verification is honest:** SHA-256 taken while copying, every file re-read from the stick and compared, `wimlib-imagex verify` over the split set, MBR and boot-sector structure checked on bytes. The dialog says "files and image integrity checked", never "bootable".
7. FAT32: always pass an explicit partition size to diskpart; label WINSETUP; reject names FAT32 cannot hold (reserved names, invalid characters, trailing dot/space, case collisions, over-long components); require boot\boot.sdi too; copy through extended-length paths.
8. Lifecycle: Pause disabled for this task; Stop kills the child and says the stick is NOT a usable installer; sleep prevented during the run; owned mounts, temp and scratch cleaned in finally.
9. Hardware matrix (owner's Disk 2 only for now): 32 GiB cap on a big disk, GPT->MBR conversion with several old partitions, Win10 split set install on BIOS and UEFI, Win8.1 x64 whole image, plus stop/removal at each stage. Win7 / x86 / Win11 16 GB sticks cannot be tested with the hardware at hand.
