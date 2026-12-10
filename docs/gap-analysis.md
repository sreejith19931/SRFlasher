# SR Flasher — Gap Analysis

Review date: 10 December 2026.
Scope: the whole repository, read-only. No code was changed, nothing was built into a release, and no phone was touched.
Line numbers refer to the current working tree, which has uncommitted changes (5 files, +386 lines). Those changes are part of this review.

---

## Current status

**Version.** Assembly version `1.3.0` (`SRFlasher/Properties/AssemblyInfo.cs:54-55`). The newest git tag is `v1.3`. `CHANGELOG.md` has a large `[Unreleased]` block on top of `[1.3.0]`, and the commit log calls those fixes "v1.3.1 blockers". So the shipped version is 1.3.0 and an unreleased 1.3.1 sits in the working tree, uncommitted and un-bumped.

**Build state.** Both configurations build on this machine with MSBuild from Visual Studio 18 Community.
- Debug: `SRFlasher.exe` and `SRFlasher.Tests.exe` built, exit code 0.
- Release: ILRepack merged 9 assemblies, the portable zip and the all-in-one exe were produced in `SRFlasher/bin/Release/Dist/` — `SRFlasher_AllInOne.exe` (20.0 MB) and `SRFlasher_v1.3_Portable.zip` (9.2 MB), exit code 0.
- Restore reports one warning: `SharpCompress 0.39.0` has a known moderate vulnerability (GHSA-6c8g-7p36-r338).
- A clean-clone or CI build is a different matter: `packages.config` lists eleven packages and the project also needs the ILRepack task, but only 6 package files are committed, and the release workflow builds with `-restore:false` (see gap 88).

**Tests.** The offline suite ran: **213 checks passed, 0 failed** (`SRFlasher.Tests/bin/Debug/SRFlasher.Tests.exe`). The live suite (`--live`, `SRFlasher.Tests/LiveTests.cs`) needs a specific phone serial and local ROM files, so it was not run and cannot run in CI.

### Status by area

| Area | Status | Detail |
|---|---|---|
| Payload ROM install (zip with `payload.bin`) | Working, proven on one device | Two-stage install, stage 1 boot chain, recovery handoff, sideload, boot watch. Proven on POCO F7 (`onyx`) only, from the author's session logs; not reproducible by a test. |
| Loose image / `.tgz` fastboot package | Partly done | Loose images work; the `.tgz` path flashes every `.img` it finds with no device or partition check (gap 4). |
| A/B slot handling | Partly done | Active slot is detected, both-slot writes exist, slot health is read. Slot switch is never verified (gap 5), an unreadable slot becomes "A-only" (gap 10), and a root image on two slots can be written to the wrong partition (gap 7). |
| Clean / dirty flash and wipe | Partly done | Both modes exist with confirmations. The clean wipe runs before the package is validated (gap 3). |
| Recovery install and repair | Working, partly done | Zip sideload, `.img` flash, both-slot repair with a confirmation and a pre-repair backup. Restore reports success even when a write fails (gap 49). |
| Guided root (patch, flash, verify) | Working on one device | Header-based partition detection, manager download, push/pull, verify. The both-slots option is broken for `init_boot` (gap 7). |
| Sideload and extras | Working, partly done | Zip validation, sideload verdict from exit code plus `Total xfer`, extras routing. A failure shows only a log line (gap 26); an unconfirmed transfer returns "OK" (gap 9). |
| Device dashboard and detection | Partly done | Mode, slot, battery, anti-rollback, backups. No adb/fastboot version check (gap 31), no driver help (gap 62), multiple fastboot devices are not distinguished (gap 8). |
| Rescue tools | Partly done | Erase, slot switch, fastbootd, TWRP restore, FRP. No help for a phone stuck before Android starts, and no guide for the wrong-mode case. |
| Backup / restore | Partly done | Recovery and critical-partition backups exist. There is no restore for critical partitions (gap 48), no integrity check (gap 50), and the folder does not match the docs (gap 52). |
| Batch queue | Missing from the UI | Manager, view-model commands and settings exist, but no control binds them; the feature is unreachable (gap 28). |
| Themes, settings, logs, report | Working | Four themes, reduce motion, expert mode, log filters, diagnostics bundle, Markdown report. Settings text still describes the old tool layout (gap 85). |
| Update checker | Working, weak | Version check and exe download work; no checksum or signature check on the download (gap 63). |
| Tests | Partly done | 213 checks over pure rules. No test touches command building, slot choice, wipe, restore, download or device detection (gap 90). |
| CI / release | Partly done | One tag-only workflow. No build on push or pull request (gap 87); a clean-runner Release build is unlikely to work (gap 88); no signing or checksum (gap 96). |
| Docs | Missing | Only `README.md`, `CHANGELOG.md`, `CONTRIBUTING.md`, notices and screenshots. No user guide, no troubleshooting, no recovery doc (gap 98). |

---

## Gaps

### A. Flash engine and data safety

**1. A timed-out write is reported as success.** — `SRFlasher/Services/FlashService.cs:788` (with `RunToolAsync`, `:201-215`).
*Gap:* `FlashPartitionAsync` passes the tool output through `RunToolAsync`, which drops the `TimedOut` flag. The result is then checked only for the words "failed", "error" or "cannot flash". A `fastboot flash` killed by the timeout can produce no such word, so the code logs `[✓] Partition 'x' flashed successfully` and adds the partition to the written list.
*Why it matters:* the app reports a write that never finished as OK, and the next step trusts it. This is the clearest path to an unbootable phone with a false success message.
*Severity:* High.
*Fix:* return the process result (or a timeout flag) from `RunToolAsync`; treat a timeout as a hard failure; only report a partition as written when fastboot printed `OKAY`.

*Fixed in:* commit `f7d5999`.

**2. One fixed 300-second limit for every partition.** — `FlashService.cs:788`, `:1583`.
*Gap:* every `fastboot flash` call uses `TimeSpan.FromSeconds(300)`. That includes `super` and `system` from a `.tgz` package and large vendor images.
*Why it matters:* a multi-GB write is killed mid-partition on a slow cable or a busy PC, which leaves the partition half-written. With gap 1, it is also called a success.
*Severity:* High.
*Fix:* set the timeout from the image size (or refresh it while bytes still move), and return a distinct "write interrupted" result.

*Fixed in:* commit `f7d5999`.

**3. Clean flash wipes the phone before the ROM is checked or unpacked.** — `FlashService.cs:1478-1502` and `:1546`.
*Gap:* `FactoryWipeAsync` runs at step 13, before the archive is opened, the payload extracted, or any image checked. A corrupt zip, a wrong device package or a missing `payload.bin` fails after userdata is already gone.
*Why it matters:* the user loses all data and still has the old, possibly broken, system.
*Severity:* High.
*Fix:* extract and validate every image first, then wipe, then write. Refuse the run before the wipe when extraction cannot produce a full image set.

*Fixed in:* commit `46edb64`.

**4. A `.tgz` fastboot package flashes every image by file name.** — `FlashService.cs:1040-1115`, `:1583-1606`.
*Gap:* `ExtractTarGzImages` accepts any top-level `*.img` whose name matches `^[a-z0-9_]+$` and maps it to a partition of the same name. There is no `android-info.txt`/codename check, no partition whitelist, no slot handling, and the user's partition selection is ignored. `bootloader.img`, `modem.img` and `super.img` all pass.
*Why it matters:* a HyperOS package for another codename can overwrite the bootloader or the modem and hard-brick the phone. This is the most dangerous path in the app.
*Severity:* High.
*Fix:* read and compare `android-info.txt` (`pre-device`/`board`), flash only a whitelist of partitions, and require a confirmation that names the bootloader/modem writes.

*Fixed in:* commit `0c5d0c8`.

**5. A slot switch is never verified.** — `FlashService.cs:422-444`.
*Gap:* `SetActiveSlotAsync` sends `--set-active`, then looks for "failed"/"error" in the text and returns `Active slot set to B`. It never re-reads `getvar current-slot`, so a silent refusal or a timeout is reported as done.
*Why it matters:* the phone then boots the old slot with the new boot chain, the exact logo-loop the method's own comment describes.
*Severity:* High.
*Fix:* re-read the active slot after the call; fail with the real value when it does not match.

*Fixed in:* commit `f7d5999`.

**6. Payload extraction failures are tolerated, and a partial image is accepted.** — `FlashService.cs:1210-1250`, `SRFlasher/Utilities/PayloadExtractor.cs`.
*Gap:* a missing `payload.bin` only logs "skipped", a non-zero or timed-out `payload-dumper-go` only logs a warning, and any `*.img` that appears is used with no size or hash check. The in-app extractor also accepts a short xz/bzip2 stream and zero-fills the rest.
*Why it matters:* a truncated boot or system image can be flashed and then reported as fine.
*Severity:* High.
*Fix:* check the extractor exit code; compare each image with the payload's declared size and hash; fail loudly and stop the run.

*Fixed in:* commit `f7d5999`.

**7. "Both slots" for a root image always writes the `boot` partition.** — `SRFlasher/ViewModels/MainWindowViewModel.cs:2571-2580`.
*Gap:* `FlashBootBothSlotsAsync` is called for `boot` or `init_boot` (`:2509-2514`) but hardcodes `"boot"` inside the loop.
*Why it matters:* a patched `init_boot` image (kernel-less) written over `boot` on both slots leaves no bootable slot and removes the fallback. The user chose the safer option and got the worst outcome.
*Severity:* High.
*Fix:* pass the real partition into the helper and flash `init_boot_a`/`init_boot_b` or `boot_a`/`boot_b` as appropriate; add a test for both cases.

*Fixed in:* commit `eeef17f`.

**8. Multiple fastboot devices: the first one wins silently.** — `MainWindowViewModel.cs:4482-4500`.
*Gap:* the adb branch collects candidates and shows a picker, but the fastboot branch returns the first `fastboot devices` row it parses. There is no picker and no "more than one device" refusal.
*Why it matters:* with a phone and a tablet both in the bootloader, the flash goes to whichever serial the tool lists first. That can flash the wrong device.
*Severity:* High.
*Fix:* collect all fastboot serials, show them with their mode in the same picker, and refuse every write when more than one matches without an explicit choice.

*Fixed in:* commit `eeef17f`.

**9. An unconfirmed sideload returns success.** — `FlashService.cs:565-575`.
*Gap:* when adb exits with no `Total xfer` line, `SideloadUpdateAsync` returns `FlashResult.Ok` with careful wording. Callers act on `Success`, not on the wording.
*Why it matters:* the stage-2 chain can advance, and a later boot can be explained as "installed" when nothing was applied.
*Severity:* Medium.
*Fix:* return a third state ("unconfirmed") that blocks the next chain step and asks the user to watch the recovery screen.

*Fixed in:* commit `f7d5999`.

**10. A slot read failure turns an A/B device into an A-only device.** — `FlashService.cs:1508-1517`; `MainWindowViewModel.cs:1229`.
*Gap:* `QueryActiveSlotAsync` returns `Unknown` on a timeout and `N/A (Non-A/B)` on any line containing `FAILED`; the view model then derives `IsAbDevice` from `_currentActiveSlot != "Unknown"`. Flashing then uses unsuffixed `boot`/`recovery`, and a forced `A`/`B` target is ignored.
*Why it matters:* on real A/B hardware those writes fail or land in the wrong place, and the recovery/root options offered are wrong for the device.
*Severity:* Medium.
*Fix:* keep an explicit A/B verdict from `getvar current-slot`/`slot-count`; default to A/B when the answer is unknown; never downgrade on a failed read.

*Fixed in:* commit `eeef17f`.

**11. The anti-rollback guard can disappear, and it warns on every flash.** — `FlashService.cs:1475-1488`.
*Gap:* when `QueryAntiRollbackAsync` returns null (timeout, unsupported getvar), the consent dialog is silently skipped. When the value is above zero, every flash asks, whether or not it is a downgrade.
*Why it matters:* the only guard against a permanent downgrade brick can switch itself off, and constant warnings train the user to accept them.
*Severity:* Medium.
*Fix:* show "anti-rollback version unknown" in the plan, compare versions when the package declares one, and keep the hard stop for a real downgrade.

*Fixed in:* commit `eeef17f`.

**12. A recovery with a closed shell is a dead end.** — `FlashService.cs:1430-1440`.
*Gap:* `AdbRecoveryNoShell` is not in the reboot set (`:1394`), so the run fails with "not in fastboot" and tells the user to run `adb reboot bootloader` — the one command that does not work in that state.
*Why it matters:* this is the state after a format, when the user most needs a way out.
*Severity:* Medium.
*Fix:* add a branch with the key-combo or recovery-menu steps, and name the mode in the message.

*Fixed in:* commit `f7d5999`.

**13. The battery guard only runs when adb answers.** — `FlashService.cs:1425-1432`.
*Gap:* the low-battery check needs `dumpsys battery`. A phone already in fastboot gets no check, which is where most flashes start.
*Why it matters:* a power loss mid-write on a low battery is a common brick cause.
*Severity:* Medium.
*Fix:* read `fastboot getvar battery-voltage` where supported, and warn in the plan when the level is unknown.

*Fixed in:* commit `f7d5999`.

**14. Cancel during a write gives no advice and leaks the extraction folder.** — `FlashService.cs:1656-1671`.
*Gap:* cancel kills the tool mid-partition and returns "Flash operation cancelled by user". The message does not say the partition may be half-written, and the temp folder is cleaned only on the success path.
*Why it matters:* the user does not know the phone may not boot, and repeated cancels fill the disk.
*Severity:* Medium.
*Fix:* word the cancel as a risk, name the partition, offer a retry or a restore step, and clean up in `finally`.

*Fixed in:* commit `f7d5999`.

**15. The disk-space check looks at the wrong drive and only warns.** — `SRFlasher/Services/RomValidator.cs:354`.
*Gap:* extraction goes to `%TEMP%` (`FlashService.cs:1546`, `:1590`), but the check measures the ROM file's drive and doubles that file size.
*Why it matters:* a 2 GB extract on a small C: drive can fail mid-write, after the wipe.
*Severity:* Medium.
*Fix:* check `Path.GetTempPath()` against the real extracted size and make a shortfall an error.

*Fixed in:* commit `0c5d0c8`.

**16. The ROM validator rejects single images.** — `RomValidator.cs:54`, `:283`.
*Gap:* `.img` is not in the supported extensions and any file under 50 MB is an error. A lone `init_boot.img` (~8 MB) cannot pass. The root flow bypasses the validator, so the two paths disagree about the same file.
*Why it matters:* users are told a valid image is not a ROM, and validation coverage becomes inconsistent.
*Severity:* Medium.
*Fix:* classify single images by header and size against the partition, not by the ROM size floor.

*Fixed in:* commit `0c5d0c8`.

**17. A factory fastboot image is accepted as a sideload package.** — `RomValidator.cs:213`.
*Gap:* `TryCheckUpdatePackage` accepts a zip that contains only `android-info.txt`.
*Why it matters:* the app then waits through the full sideload timeout for an install that cannot happen.
*Severity:* Medium.
*Fix:* reject `android-info.txt` without `updater-script` or `payload.bin`, and say which package type is needed.

*Fixed in:* commit `0c5d0c8`.

**18. The device-compatibility check fails open.** — `RomValidator.cs:571-580`; `MainWindowViewModel.cs:464`.
*Gap:* `MatchesDevice` returns `false` when the package names no codename, and the caller treats that as "no mismatch".
*Why it matters:* an unidentified package passes with no warning, while the plan implies the device was checked.
*Severity:* Medium.
*Fix:* distinguish "matches", "does not match" and "cannot tell", and show the last one as an explicit warning in THE PLAN.

*Fixed in:* commit `ee265cc`.

**19. The flash pipeline does not validate the package itself.** — `FlashService.cs:1339`.
*Gap:* `FlashRomAsync` does no kind, device or install-method check. Every caller can pass a payload ROM to the fastboot path or a package for another codename.
*Why it matters:* safety depends on one caller in the view model, and the batch and backup paths do not repeat the check.
*Severity:* Medium.
*Fix:* run `RomValidator` classification inside `FlashRomAsync` and refuse a mismatched kind or method.

*Fixed in:* commit `f7d5999`.

**20. Common fastboot errors have no translation, and two translations are wrong.** — `SRFlasher/Utilities/ErrorTranslator.cs:82-130`, `:20`, `:38`.
*Gap:* "Flashing is not allowed in Lock State", "sparse image too large", "not enough space to flash", "Write to device failed (no link)" and "Too many links" fall back to a generic message. "Try running as Administrator" contradicts the README, and "`fastboot oem unlock`" is invalid on most devices and does not say it wipes data.
*Why it matters:* the app promises plain-language failures, and the unlock advice can mislead a user into a data wipe or a failed command.
*Severity:* Medium.
*Fix:* add the missing keys with real next steps, and rewrite the two wrong entries.

*Fixed in:* commit `f7d5999`.

**21. The native payload extractor silent-truncates.** — `SRFlasher/Utilities/PayloadExtractor.cs:200-240`.
*Gap:* a short xz/bzip2 read leaves zeros, `SetLength(written)` accepts the short image, and no `data_sha256_hash` is checked.
*Why it matters:* a corrupt image is produced and then flashed.
*Severity:* Low.
*Fix:* compare the produced size and hash with the payload metadata before returning true.

*Fixed in:* commit `f7d5999`.

**22. `.tar` passes validation and is refused later.** — `RomValidator.cs:54`, `:470`.
*Gap:* `.tar` is a supported extension, but `ApplyPackagePlan` marks it unsupported.
*Why it matters:* the same file gets two different verdicts, which looks like a bug to the user.
*Severity:* Low.
*Fix:* remove `.tar` from the supported list and state the `.tar.gz` requirement once.

*Fixed in:* commit `0c5d0c8`.

### B. Flows, state and the view model

**23. A payload ROM through the main flash path never starts the payload session.** — `MainWindowViewModel.cs:6560-6600`.
*Gap:* `FlashEnabled` accepts a payload package, but `FlashRomAsync` only calls `SetPayloadStage(1)` and `SetRomInstallWaitingRecovery(true)`. `_payloadSessionActive` stays false, so the monitor's stage-2 auto-apply can never fire.
*Why it matters:* the progress bar parks at 15% and the install that the app promised to finish by itself never starts.
*Severity:* Medium.
*Fix:* start `BeginPayloadSession()` on this path too, or refuse a payload package here and route it to `InstallPayloadRomAsync`.

*Fixed in:* commit `79526cc`.

**24. ROM sideload is offered with no recovery image and no recovery mode.** — `MainWindowViewModel.cs:575`.
*Gap:* `RomSideloadEnabled` is true whenever a serial exists, including fastboot-only mode with no recovery file staged. `EnsureSideloadModeAsync` then dead-ends with "Device must be in sideload/recovery".
*Why it matters:* an enabled button leads to a refusal, which reads as a broken app.
*Severity:* Medium.
*Fix:* gate on `IsModeAdb || (IsFastbootMode && IsRecoveryImg(...))` and state which file is missing in the tooltip.

*Fixed in:* commit `a78f743`.

**25. A failed sideload shows only a log line.** — `MainWindowViewModel.cs:6910`.
*Gap:* `SideloadUpdateAsync` writes the failure to the log but sets no toast, no `RomStepText` and no summary. The banner still says "Installing …".
*Why it matters:* the main screen says the install is running after it has failed, and the user waits for nothing.
*Severity:* Medium.
*Fix:* set a red step text and an error toast with the next action on every `!result.Success` exit.

*Fixed in:* commit `a78f743`.

**26. A device swap in the middle of a session is not handled.** — `MainWindowViewModel.cs:3687`, `:4115`.
*Gap:* the serial setter and the monitor replace `CurrentDeviceSerial`, but `_preFlashFingerprint`, `_preFlashSlot`, `_preferredDeviceSerial`, the recovery probe and an active payload session still belong to the old phone.
*Why it matters:* the monitor can complete an install, or a slot check, on a different device and report it as the same session.
*Severity:* Medium.
*Fix:* end or suspend the session on a serial change during a run, reset probe/slot/fingerprint state, and log the change.

*Fixed in:* commit `ee265cc`.

**27. The batch queue exists in code but has no UI.** — `SRFlasher/Services/BatchOperationManager.cs`; `MainWindow.xaml.cs:1131-1145`, `:1961-1980`; `MainWindow.xaml` (no binding).
*Gap:* the manager, the view-model commands and the persisted `BatchQueue` setting are all present, but no control binds them. Users cannot reach the feature, and the code is untested and unmaintained.
*Why it matters:* dead code in the riskiest area, plus a changelog and settings entry that imply a feature that does not exist on screen.
*Severity:* Medium.
*Fix:* either restore the queue UI or delete the manager, commands and setting.

*Fixed in:* commit `ff24b44`.

**28. Batch jobs use the live selection and continue after a failure.** — `BatchOperationManager.cs:130`, `:200-215`, `:505-520`; `MainWindowViewModel.cs:7849`.
*Gap:* a job queued without partitions flashes "current selection" at run time; after a failed job the queue logs and starts the next one without re-checking mode, lock state or battery; a queued wipe is replayed with no fresh confirmation.
*Why it matters:* a later job can write a different partition set than the one the user queued, on a phone that is in a bad state.
*Severity:* Medium.
*Fix:* snapshot the selection per job, pause the queue on the first failure, re-check mode and battery before each job, and confirm the wipe set once at queue start.

*Fixed in:* commit `ff24b44`.

**29. The session report is written only after success.** — `MainWindowViewModel.cs:5380` (called at `:4300`, `:5300`, `:7237`).
*Gap:* failures, cancels and exceptions leave no report file.
*Why it matters:* the report is the support artifact, and it is missing exactly when support is needed.
*Severity:* Medium.
*Fix:* write the report in every terminal branch of `FlashRomAsync` and `SideloadUpdateAsync`.

*Fixed in:* commit `d283296`.

**30. Tool status checks only that the file exists.** — `MainWindowViewModel.cs:6229-6243`; `MainWindow.xaml:2448-2530`.
*Gap:* there is no `adb version` or `fastboot --version` call anywhere, and the SETTINGS → TOOLS card shows only FOUND / NOT FOUND with no versions and no repair action.
*Why it matters:* an old or mismatched adb/fastboot is a top cause of "device not found" and flash failures, and the app cannot see it.
*Severity:* Medium.
*Fix:* run both version commands once at startup, show the output, warn below a minimum, and add a "re-extract bundled tools" action.

*Fixed in:* commit `b60668c`.

**31. The TWRP cache wipe joins two commands with `&&`.** — `MainWindowViewModel.cs:8040`.
*Gap:* `adb -s X shell twrp wipe cache && -s X shell twrp wipe dalvik` is passed as one argument. `&&` is not a shell here, so adb forwards it as remote text and the dalvik wipe never runs; the failure check does not notice.
*Why it matters:* the app reports both caches wiped when only one was.
*Severity:* Medium.
*Fix:* run two separate adb calls and check each result.

*Fixed in:* commit `a78f743`.

**32. The generic catch in the ROM flash leaves the session in "waiting for recovery".** — `MainWindowViewModel.cs:6620`.
*Gap:* unlike the failure branch, the `catch (Exception)` does not call `SetRomInstallWaitingRecovery(false)` or reset the payload stage.
*Why it matters:* the footer stays in a running state, the device card stays busy, and a later sideload can auto-apply a ROM the user already saw fail.
*Severity:* Medium.
*Fix:* run the same cleanup in `catch` as in the failure path.

*Fixed in:* commit `a78f743`.

**33. The 2-second monitor tick scans backup folders and raises ~80 change events.** — `MainWindowViewModel.cs:1032` (`RefreshButtonStates`).
*Gap:* every tick calls `ScanRecoveryBackup()` and `ScanCriticalBackup()` (directory enumeration) and raises a long list of `OnPropertyChanged`.
*Why it matters:* constant disk I/O and UI churn on a timer, for data that changes only on a mode or device change.
*Severity:* Medium.
*Fix:* cache the scan results and invalidate them on mode, device or backup change.

*Fixed in:* commit `a78f743`.

**34. The target-slot choice does not describe the payload stage.** — `FlashService.cs:1519-1545`; THE PLAN in `MainWindow.xaml` (simple mode).
*Gap:* `TargetSlot` selects where *stage 1* writes the boot chain. The payload installer then writes the inactive slot and switches. Simple mode shows no slot at all, and the plan does not say which slot will receive the ROM.
*Why it matters:* the user believes they chose the install slot, when the choice only affects the recovery/boot chain used to start the installer.
*Severity:* Medium.
*Fix:* label the field "stage-1 boot chain slot", show the slot the installer will target, and put a slot chip in THE PLAN.

*Fixed in:* commit `a78f743`.

**35. Device detection has no deadline and no "checking" state.** — `MainWindowViewModel.cs:4424-4555`.
*Gap:* detection passes `CancellationToken.None` and runs up to four sequential 5-second tool calls plus an untimed shell check. The 2-second timer skips ticks meanwhile.
*Why it matters:* a wedged adb freezes detection for ~15 seconds and the UI shows no reason.
*Severity:* Low.
*Fix:* pass the abort token, use one overall deadline, and show a "checking device…" footer state.

*Fixed in:* commit `b60668c`.

**36. Recovery capability probing runs inside the monitor tick.** — `MainWindowViewModel.cs:1950`.
*Gap:* six sequential 10-second adb shell calls run in the monitor path.
*Why it matters:* a flaky cable freezes device-state updates for up to a minute.
*Severity:* Low.
*Fix:* shorten the timeouts and move the probe off the monitor path.

*Fixed in:* commit `bfd6954`.

**37. The partition override is not checked against the whitelist.** — `MainWindowViewModel.cs:2455`, `:2507`.
*Gap:* `FlashDroppedImageAsync(partitionOverride)` uses the string without the `SafePartitionRegex` check that `FlashAdditionalFilesAsync` applies.
*Why it matters:* the dialog is meant to be the only source, but the entry point is public and any string can reach `fastboot flash`.
*Severity:* Low.
*Fix:* validate the override against the known partition list before building the command.

*Fixed in:* commit `b60668c`.

**38. ABORT does nothing visible when nothing is running.** — `MainWindowViewModel.cs:6664`.
*Gap:* no feedback, and it ends a payload session even when only a stray stage-1 wait is active.
*Why it matters:* the button looks broken, and an idle session is torn down for no reason.
*Severity:* Low.
*Fix:* return early with a log or toast when no operation is active.

*Fixed in:* commit `d283296`.

**39. The diagnostics bundle prints the full device serial.** — `MainWindowViewModel.cs:5270`.
*Gap:* `BuildMarkdownReport` redacts the serial to its last four characters, but `BuildDiagnostics` prints it in full.
*Why it matters:* users paste the bundle into public forums.
*Severity:* Low.
*Fix:* redact in both.

*Fixed in:* commit `d283296`.

**40. Device refresh is a silent no-op during a flash.** — `MainWindowViewModel.cs:4078`.
*Gap:* `RefreshDeviceStateAsync` returns without a message while `IsFlashing`.
*Why it matters:* the refresh control looks broken.
*Severity:* Low.
*Fix:* keep the button disabled with `DeviceDashboardRefreshReason` instead.

*Fixed in:* commit `ee265cc`.

**41. Entering sideload mode is announced before it happens.** — `MainWindowViewModel.cs:8149`.
*Gap:* the success message comes from the adb command alone; the code does not wait for the device to report sideload.
*Why it matters:* the next step can start before the phone is ready, and the app claims a mode the phone is not in.
*Severity:* Low.
*Fix:* reuse `WaitForSideloadChainModeAsync(DeviceMode.Sideload)`.

*Fixed in:* commit `d283296`.

**42. A successful image flash with a failed reboot shows a success toast.** — `MainWindowViewModel.cs:2540`.
*Gap:* only the log mentions the reboot failure.
*Why it matters:* the user sees success and does not know the phone is still in the bootloader.
*Severity:* Low.
*Fix:* use a warning toast and name the manual action.

*Fixed in:* commit `ee265cc`.

**43. The both-slots option is gated on the file name, not the header.** — `MainWindowViewModel.cs:2312`.
*Gap:* `AdditionalImageBothSlotsVisible` uses the name guess, not `EffectiveAdditionalImagePartition`.
*Why it matters:* a header-detected `init_boot` image with an unusual name hides the option, and the same file name can show it for the wrong partition.
*Severity:* Low.
*Fix:* gate on the header verdict.

*Fixed in:* commit `eeef17f`.

**44. The step trail is driven by a substring match on a sentence.** — `MainWindowViewModel.cs:953`.
*Gap:* `flashDone` is true when `_lastFlashSummary` contains "successfully".
*Why it matters:* rewording a message silently changes the trail state.
*Severity:* Low.
*Fix:* use the session flags (`_lastFlashFailed` and friends).

*Fixed in:* commit `eeef17f`.

**45. The "package delivered" dialog is shown directly on the UI thread while `IsFlashing` is true.** — `MainWindowViewModel.cs:6840`.
*Gap:* every other dialog goes through `Dispatcher.InvokeAsync`; this one does not, and it blocks while the flash flag is still set.
*Why it matters:* no ABORT is possible at that moment, and a cross-thread exception can occur.
*Severity:* Low.
*Fix:* marshal it like the other dialogs and show it after the slot check starts.

*Fixed in:* commit `ee265cc`.

**46. The post-session backup task is fire-and-forget.** — `MainWindowViewModel.cs:2940`.
*Gap:* `var backupTask = BackupCriticalPartitionsAsync();` is never awaited and never observed.
*Why it matters:* a fault is lost, and the backup can run at the same time as the monitor.
*Severity:* Low.
*Fix:* await it, or catch and log inside the task.

*Fixed in:* commit `d283296`.

**47. Cancellation can throw out of the wait loops.** — `MainWindowViewModel.cs:7282`, `:7045`.
*Gap:* `Task.Delay` without a token plus `DetectModeAsync(token)` with no `try/catch` means ABORT can raise `OperationCanceledException` from an async command.
*Why it matters:* an unhandled exception on the UI thread can end the app in the middle of an install.
*Severity:* Low.
*Fix:* wrap the loops and return `false` with a clear log line on cancel.

*Fixed in:* commit `bfd6954`.

### C. Backup and restore

**48. Critical partitions can be backed up but never restored.** — `SRFlasher/ViewModels/MainWindowViewModel.Backup.cs:340-400`.
*Gap:* only the recovery backup card has a restore button. `persist`, `modem`, `modemst1/2`, `fsc`, `fsg`, `dsp` and `bluetooth` have no write-back path.
*Why it matters:* the app itself calls these files "the only source if the data is lost", and the user cannot use them.
*Severity:* High.
*Fix:* add RESTORE CRITICAL with a partition picker, a serial/slot check and a second confirmation.

*Fixed in:* commit `46edb64`.

**49. A stock recovery restore always reports success.** — `MainWindowViewModel.Backup.cs:389-399`.
*Gap:* each failed write only logs `[ERROR]`, the loop continues, and the final toast is always "Stock recovery restored".
*Why it matters:* the user is told a half-restored boot chain is fine, and may reboot into a phone that cannot start.
*Severity:* High.
*Fix:* count successes, stop on the first failure, and report exactly which partitions were written.

*Fixed in:* commit `46edb64`.

**50. A backup file is accepted on size alone.** — `MainWindowViewModel.Backup.cs:242-268`, `:318-337`, `:400-425`.
*Gap:* any file above 1 MB is treated as a valid partition image. No expected size, no hash, nothing recorded.
*Why it matters:* a `fetch`/`dd` cut short by a timeout still passes, and a later restore writes a truncated boot image.
*Severity:* High.
*Fix:* record the partition size and SHA-256 when the backup is made, verify on scan, and refuse a mismatch at restore.

*Fixed in:* commit `46edb64`.

**51. A restore ignores the slot the backup came from.** — `MainWindowViewModel.Backup.cs:370-386`.
*Gap:* every restore writes the active slot (`slot: null`). A backup taken from the other slot only produces a log line.
*Why it matters:* the wrong ramdisk can land where the next boot reads it — the exact failure the warning describes.
*Severity:* High.
*Fix:* ask before writing on a slot mismatch (active only, or both), and show the slot in the confirmation.

*Fixed in:* commit `46edb64`.

**52. The backup folder does not match the docs.** — `MainWindowViewModel.Backup.cs:45-49`; `README.md:110`; `CHANGELOG.md` (1.0.0).
*Gap:* backups go to `%APPDATA%\SRFlasher\Backups` (Roaming), while the README and changelog say `Documents\SRFlasher\Backups\<serial>`. Saved images really are under Documents.
*Why it matters:* users look in the wrong place, and a roaming profile syncs hundreds of MB of images.
*Severity:* Medium.
*Fix:* pick one root (preferably `LocalApplicationData`), fix the docs, and show the full path in the app.

*Fixed in:* commit `46edb64`.

**53. Backup and restore skip the battery guard and per-partition progress.** — `MainWindowViewModel.Backup.cs:347`.
*Gap:* neither flow calls `ConfirmLowBatteryBeforeFlash`, and restore shows only log lines.
*Why it matters:* a restore on a low battery can die mid-write, and a 6-minute fetch looks frozen.
*Severity:* Medium.
*Fix:* reuse the battery guard and drive the existing progress contract.

*Fixed in:* commit `46edb64`.

**54. Old backup cleanup ignores critical sets and shows no folder size.** — `MainWindowViewModel.Backup.cs:143-173`.
*Gap:* `DeleteOldBackups` only matches `*-backup-*.img`; `*-critical-*.img` is never pruned, and no size is shown.
*Why it matters:* each BACKUP CRITICAL press adds up to nine images that never go away.
*Severity:* Medium.
*Fix:* include critical sets in the cleanup and display the total folder size.

*Fixed in:* commit `46edb64`.

**55. One fetched partition counts as a complete critical backup.** — `MainWindowViewModel.Backup.cs:640-651`.
*Gap:* the toast says "Critical partitions backed up" when any single partition succeeded.
*Why it matters:* a set with `persist` missing is treated as full insurance.
*Severity:* Medium.
*Fix:* require the identity-critical set (persist, modemst1/2) and list missing partitions in the toast.

*Fixed in:* commit `46edb64`.

**56. Backup commands pass the serial directly and break over Wi-Fi.** — `MainWindowViewModel.Backup.cs:225`, `:596`.
*Gap:* both backup routes call fastboot with `-s "<serial>"`, while `RunFastbootAsync` deliberately drops it for `adb-…` TLS serials.
*Why it matters:* every backup fails with "no devices" in a wireless session, though flashing works.
*Severity:* Medium.
*Fix:* route these commands through `RunFastbootAsync`.

*Fixed in:* commit `46edb64`.

**57. An unsupported `fastboot fetch` looks like a missing partition.** — `MainWindowViewModel.Backup.cs:225-260`.
*Gap:* there is no fetch-support pre-check, and every non-primary failure is labelled "not present on this device — skipped".
*Why it matters:* users believe a partition does not exist, and each miss costs a multi-minute timeout.
*Severity:* Medium.
*Fix:* use the remembered refusal and classify the fastboot output before labelling a partition absent.

*Fixed in:* commit `46edb64`.

**58. TWRP boot restore always takes the newest backup.** — `MainWindowViewModel.Backup.cs:2020-2050`.
*Gap:* no picker, and any output without "failed"/"E:" is treated as success.
*Why it matters:* the wrong boot image can be written, and a silent no-op is reported as done.
*Severity:* Low.
*Fix:* offer a list of backups and verify the restore output.

*Fixed in:* commit `ee265cc`.

### D. Device, drivers and tools

**59. The device cache drops the anti-rollback version.** — `SRFlasher/Services/DeviceDetailsService.cs:117-138`.
*Gap:* `Clone` copies every field except `AntiVersion` (the working tree added `RomIdentity` but not this one).
*Why it matters:* the dashboard's "from last flash" value and the downgrade warning can silently disappear once the cache or the disconnected snapshot is used.
*Severity:* Medium.
*Fix:* copy `AntiVersion` and add a clone round-trip test that compares every field.

*Fixed in:* commit `d283296`.

**60. A local `tools` folder wins over the verified bundled copy.** — `SRFlasher/Services/ToolPathResolver.cs:33-35`.
*Gap:* `tools\adb.exe` next to the exe is preferred over the bundles extracted to `%LOCALAPPDATA%`.
*Why it matters:* a stale or replaced binary is used to flash phones, and the all-in-one build's own verified tools are ignored.
*Severity:* Medium.
*Fix:* prefer the bundled folder, then PATH, then a local folder chosen by the user.

*Fixed in:* commit `d283296`.

**61. Tool extraction hides every failure.** — `SRFlasher/Utilities/BundledTools.cs:31-73`.
*Gap:* exceptions go to the debug log only; there is no retry and no content check beyond file size. A Defender lock or a killed first run leaves a half-written `adb.exe` that is never replaced (same size), and the app falls back to PATH.
*Why it matters:* the app then runs a different tool version with no warning, or fails with a confusing error.
*Severity:* Medium.
*Fix:* verify size and hash, retry once, and show a TOOLS error with an antivirus hint.

*Fixed in:* commit `52ce408`.

**62. There is no driver check and no "phone not seen" help.** — `MainWindow.xaml:2455`, `:2641`; `Utilities/ErrorTranslator.cs`.
*Gap:* the only guidance for a missing device is one translated error line. There is no driver status, no link to a driver, and no per-mode checklist (fastboot, recovery, sideload) for a phone the PC cannot see.
*Why it matters:* "device not detected" is the most common first-run failure, and the app leaves the user at it.
*Severity:* Medium.
*Fix:* add a small "phone not detected" panel per mode with the exact steps and a driver link.

*Fixed in:* commit `c74cdba`.

**63. The updater trusts any downloaded file above 1 MB.** — `SRFlasher/Services/UpdateChecker.cs:225-270`.
*Gap:* `DownloadFileAsync` accepts the file on size alone and the caller replaces the running exe. There is no checksum, no signature and no `Content-Length` check.
*Why it matters:* a truncated download or a tampered file can overwrite the tool that writes partitions.
*Severity:* Medium.
*Fix:* publish and verify a SHA-256, check the length, and refuse the swap on a mismatch.

*Fixed in:* commit `52ce408`.

**64. The exe update has no rollback.** — `UpdateChecker.cs`; `MainWindowViewModel.cs:5044`.
*Gap:* the old exe is not kept as a fallback, and a failed swap leaves no clear state.
*Why it matters:* a bad update can leave the user with no working flasher.
*Severity:* Low.
*Fix:* keep the previous exe as `.old` and report the swap result.

*Fixed in:* commit `52ce408`.

**65. App exit kills the user's adb server.** — `SRFlasher/App.xaml.cs:99-115`.
*Gap:* `OnExit` always runs `adb kill-server`.
*Why it matters:* it stops a server started by Android Studio or scrcpy and breaks those sessions.
*Severity:* Low.
*Fix:* track whether this app started the server, or do not kill it.

*Fixed in:* commit `b60668c`.

**66. Settings migration misses several keys.** — `SRFlasher/Services/SettingsMigration.cs:78-90`.
*Gap:* `RecentAdditional`, `ManagerPackages`, `AutoBackupAfterFlash`, `FetchRefusingSerials` and `LogRetentionDays` are not carried over.
*Why it matters:* after the app rename these reset without a message.
*Severity:* Low.
*Fix:* migrate the remaining keys, or copy them by reflection.

*Fixed in:* commit `d283296`.

### E. UX, warnings and accessibility

**67. Write buttons that do nothing with no message.** — `MainWindow.xaml.cs:1393-1404`, `:1633`, `:1643`, `:1656`, `:1665`.
*Gap:* when the file is missing or has the wrong extension, the handler returns silently. The button looks enabled and the click has no effect.
*Why it matters:* users conclude the app is broken and retry blindly, sometimes with a different file that is worse.
*Severity:* Medium.
*Fix:* use the existing `CheckUpdatePackageOrExplain` pattern and show the reason.

*Fixed in:* commit `79526cc`.

**68. A factory wipe has no typed confirmation.** — `MainWindow.xaml.cs:1944`; `MainWindow.xaml:2116`.
*Gap:* two Yes/No dialogs, both defaulting to No, but no typed word and no hold-to-confirm.
*Why it matters:* an irreversible erase is two clicks away, and the dialog looks like the harmless ones.
*Severity:* Medium.
*Fix:* require typing `WIPE` in the second dialog, and name what is lost.

*Fixed in:* commit `abcc3c5`.

**69. Every confirmation uses the danger style.** — `MainWindow.xaml.cs:1990`; `Dialogs/ConfirmDialog.xaml.cs`.
*Gap:* `Confirm()` defaults `danger` to true, so a harmless reboot or a folder delete gets the red button and the word "Yes".
*Why it matters:* alarm fatigue makes users click through the truly destructive dialogs.
*Severity:* Medium.
*Fix:* pass `danger:false` for benign actions and label the buttons with the verb (`REBOOT`, `DELETE`).

*Fixed in:* commit `abcc3c5`.

**70. Overlays are not modal, and the tour ignores Esc.** — `MainWindow.xaml:2701-2740`, `:2739`; `MainWindow.xaml.cs` (key handling).
*Gap:* the tour, the flash cover and the shortcuts overlay do not trap focus; Tab reaches controls underneath; only the shortcuts overlay handles Esc.
*Why it matters:* keyboard users can trigger a hidden action, and screen readers read content the user cannot see.
*Severity:* Medium.
*Fix:* focus the overlay, trap Tab, close on Esc, and restore focus on close.

*Fixed in:* commit `42051e7`.

**71. Accessibility coverage is very thin.** — `MainWindow.xaml` (about 20 `AutomationProperties.Name` in 3491 lines), progress area `:2847-2900`, step trail `:1103`.
*Gap:* the progress bar, status text, step trail and log list have no accessible name and no live setting; no button has an access key.
*Why it matters:* a screen reader never announces progress or a failure, which this app depends on.
*Severity:* Medium.
*Fix:* name the progress/status region, add `AutomationProperties.LiveSetting=Assertive` for errors, and add access keys to the main actions.

*Fixed in:* commit `bfd6954`.

**72. The welcome page has no "unauthorized" or "no driver" state.** — `MainWindow.xaml:3308-3400`.
*Gap:* it handles only "no device" and "device".
*Why it matters:* the most common first-run failure ends at "connect the phone and allow USB debugging" with no further step.
*Severity:* Medium.
*Fix:* add the unauthorized and no-driver panels, with the on-phone steps and a driver link.

*Fixed in:* commit `c74cdba`.

**73. Drop routing uses a second hard-coded name list.** — `MainWindow.xaml.cs:1151-1160`, `:1206-1212`.
*Gap:* a `.zip` goes to POST-FLASH only if its name contains twrp/ofx/recovery/kernelsu/apatch/magisk/gapps/nik. BakaSU/ReSukiSU (a supported manager), kernel zips and TWRP forks fall through to the ROM validator and are refused.
*Why it matters:* a supported package is rejected or sent to the wrong tab, which contradicts the drop-zone promise.
*Severity:* Medium.
*Fix:* route with the same rules as `AdditionalFileRules` and `ManagerApps`.

*Fixed in:* commit `c74cdba`.

**74. The confirmation dialog can overflow the screen.** — `Dialogs/ConfirmDialog.xaml`.
*Gap:* fixed `Width="460"`, `SizeToContent="WidthAndHeight"`, no `MaxHeight` and no `ScrollViewer`.
*Why it matters:* the guided-root and two-stage texts are long, and at 150% scaling on a 768 px screen the buttons leave the display.
*Severity:* Medium.
*Fix:* put the text in a `ScrollViewer` with a `MaxHeight`, and keep the button row outside it.

*Fixed in:* commit `abcc3c5`.

**75. Rescue dialogs do not name the required device mode.** — `MainWindow.xaml.cs:1809-1845`.
*Gap:* the dialogs describe the effect but not "the phone must be in fastboot with an unlocked bootloader". ERASE FRP has only one Yes/No.
*Why it matters:* users try the action over adb, get a generic failure, and do not know what to change.
*Severity:* Medium.
*Fix:* name the mode in each dialog, and disable the button with a reason when the mode is wrong.

*Fixed in:* commit `abcc3c5`.

**76. The DEVICE tab has no empty state.** — `MainWindow.xaml:2222`.
*Gap:* the dashboard `ItemsControl` renders nothing when no phone is connected, so the page shows only rescue tools.
*Why it matters:* the page looks unfinished and gives no next step.
*Severity:* Low.
*Fix:* show "No device — connect and allow USB debugging" plus a short mode table.

*Fixed in:* commit `c74cdba`.

**77. Dead click handlers remain in the window class.** — `MainWindow.xaml.cs:389-390`, `:791`, `:911`, `:1273`, `:1299`, `:1913-1934`.
*Gap:* these handlers have no control in the XAML, or were replaced by renamed handlers.
*Why it matters:* dead code hides which path is live and slows future changes.
*Severity:* Low.
*Fix:* delete them.

*Fixed in:* commit `42051e7`.

**78. One page has three names.** — `MainWindow.xaml:1523`, `:1581`, `:1600`; `README.md`; `CHANGELOG.md`.
*Gap:* the tab and page title say ADDITIONAL FILES, the button says OPEN POST-FLASH, and the docs say POST-FLASH.
*Why it matters:* users and support cannot tell whether these are the same screen.
*Severity:* Low.
*Fix:* choose one name and use it everywhere.

*Fixed in:* commit `79526cc`.

**79. Destructive buttons do not look destructive.** — `MainWindow.xaml:2100`, `:2250-2300`.
*Gap:* WIPE CACHE and the rescue tools use the same ghost style as safe actions; only WIPE DATA is red.
*Why it matters:* the visual weight does not match the risk.
*Severity:* Low.
*Fix:* use the danger style for every write or erase.

*Fixed in:* commit `abcc3c5`.

**80. CLEAR LOGS and CLEAR RECENT have no confirmation.** — `MainWindow.xaml.cs:418`, `:1982`.
*Gap:* both clear at once.
*Why it matters:* the log is often the only record of a failed flash.
*Severity:* Low.
*Fix:* confirm CLEAR while the session log is non-empty.

*Fixed in:* commit `b184cfe`.

**81. OPEN FILE and OPEN BACKUPS fail silently.** — `MainWindow.xaml.cs:484`, `:1734`.
*Gap:* exceptions go to the log file only.
*Why it matters:* the user sees nothing and assumes the folder does not exist.
*Severity:* Low.
*Fix:* show a toast on failure.

*Fixed in:* commit `c74cdba`.

**82. A multi-file drop uses only the first file.** — `MainWindow.xaml.cs:1233-1240`.
*Gap:* `files[0]` is used and the rest are ignored with no message.
*Why it matters:* the user believes all files were added.
*Severity:* Low.
*Fix:* accept the list, or say "one file at a time".

*Fixed in:* commit `c74cdba`.

**83. Simple mode hides the target slot.** — `MainWindow.xaml:1290-1340`, `:1430`.
*Gap:* THE PLAN shows partitions, data mode and after-state, but the slot appears only in Advanced mode and the confirmation.
*Why it matters:* the most important detail of an A/B flash is missing from the summary the user is told to read.
*Severity:* Low.
*Fix:* add a slot chip to THE PLAN.


*Fixed in:* commit `a78f743`.
**84. The diagnostics bundle is built on the UI thread.** — `MainWindow.xaml.cs:1703`, `:1719`.
*Gap:* `BuildDiagnostics` and `BuildMarkdownReport` walk the full log and set the clipboard on the dispatcher.
*Why it matters:* a long session stalls the window with no busy state.
*Severity:* Low.
*Fix:* build on a background task and show "copying…".

*Fixed in:* commit `c74cdba`.

**85. Settings text contradicts the bundled-tools model.** — `MainWindow.xaml:2455`, `:2641`.
*Gap:* the help says adb/fastboot must be on PATH or in the platform-tools folder, while the README sells one exe with the tools inside.
*Why it matters:* users go looking for a folder that the app does not need, and doubt the install.
*Severity:* Low.
*Fix:* describe the bundled copy and name PATH only as the fallback.

*Fixed in:* commit `79526cc`.

**86. The FASTBOOTD reboot has no confirmation and no explanation of the result.** — `MainWindow.xaml.cs:1845`; gloss `MainWindow.xaml:2290`.
*Gap:* it reboots immediately, and the text does not say the phone leaves fastboot and needs a manual reboot back.
*Why it matters:* the user lands in an unfamiliar mode and thinks the phone is stuck.
*Severity:* Low.
*Fix:* confirm, and state the resulting mode and the way back.

*Fixed in:* commit `b184cfe`.

### F. Tests, docs and release

**87. There is no CI on push or pull request.** — `.github/workflows/release.yml`.
*Gap:* the only workflow runs on `v*` tags. No build or test runs on a normal push or PR.
*Why it matters:* a broken `main` is invisible until release day, when the tag build fails or ships a broken gate.
*Severity:* High.
*Fix:* add a `ci.yml` that builds and runs the regression gate on push and PR.

*Fixed in:* commit `ea2c5a1`.

**88. The release workflow builds with restore disabled, on packages that are not committed.** — `.github/workflows/release.yml:15`; `SRFlasher/SRFlasher.csproj` (HintPaths); `.gitignore:17-18`.
*Gap:* the workflow runs `msbuild ... -restore:false`. `packages.config` lists eleven packages plus the ILRepack task, but `git ls-files packages` shows only 6 files. `System.Runtime.CompilerServices.Unsafe`, `Microsoft.Bcl.AsyncInterfaces`, `System.Threading.Channels` and `System.Threading.Tasks.Extensions` are referenced by HintPath and are not in the repo. `ILRepack` is also absent from `packages.config`.
*Why it matters:* the Release build on a clean runner should fail on missing assemblies, so the release pipeline likely cannot produce the artifacts it promises. Locally it passes only because the folders exist.
*Severity:* High.
*Fix:* restore with `-t:Restore -p:RestorePackagesConfig=true`, add `ILRepack.Lib.MSBuild.Task` to `packages.config`, and stop committing binaries.

*Fixed in:* commit `ea2c5a1`.

**89. Nothing stamps the version from the tag.** — `SRFlasher/SRFlasher.csproj` (`ZipDirectory` asset name), `Properties/AssemblyInfo.cs:54-55`, `.github/workflows/release.yml`.
*Gap:* the zip name is hardcoded `SRFlasher_v1.3_Portable.zip`, the assembly is fixed at `1.3.0`, and the tag is never compared with either.
*Why it matters:* every later release overwrites the same asset name, and the About card can report a version that does not match the tag.
*Severity:* High.
*Fix:* pass `/p:Version=` from the tag, fail the build on a mismatch, and name the assets from `$(Version)`.

*Fixed in:* commit `ea2c5a1`.

**90. No test covers command building, slot choice, wipe or restore.** — `SRFlasher.Tests/Program.cs`.
*Gap:* the 213 checks cover naming, routing, state classification, ROM identity, bundled tools, update-package validation, version parsing, backup stamps and batch-less slot tags. `FlashService` command construction, both-slot writes, `-w`, vbmeta flags, restore and mode transitions have none.
*Why it matters:* the highest-risk code is the only code with no automated gate, and gaps 1-8 would all pass the suite.
*Severity:* High.
*Fix:* extract a pure `FastbootCommandBuilder` and assert the exact argv per flow and slot, offline.

*Fixed in:* commit `f55a600`.

**91. The live tests cannot run anywhere but one PC.** — `SRFlasher.Tests/LiveTests.cs:26-34`.
*Gap:* the serial is hardcoded (`304018ed`) and the ROM folder is `C:\Users\Sreejith\Downloads\SRFTEST`; the run returns 1 at once when the files are missing. It only reads, so no end-to-end flash is proven by any test.
*Why it matters:* the release process proves nothing about the main flow, and the fixtures that would make offline tests real are locked to one machine.
*Severity:* High.
*Fix:* take the serial and folder from args or environment, and commit the captured `getvar`, sideload and payload output as fixtures for offline tests.

**92. The changelog holds a large unreleased block while the version stays 1.3.0.** — `CHANGELOG.md` (`[Unreleased]`).
*Gap:* the block contains safety fixes (sideload verdict, update-package gate) that the commit log calls v1.3.1, but the assembly, tag and asset names are still 1.3.
*Why it matters:* users on v1.3 get the older, less safe behaviour, and support cannot tell builds apart.
*Severity:* Medium.
*Fix:* cut `[1.3.1]` with a date and bump the assembly and asset versions.

*Fixed in:* commit `ea2c5a1`.

**93. The documented test counts are wrong.** — `README.md:57`, `:88`; `CONTRIBUTING.md:29`.
*Gap:* the README says 59 tests twice and CONTRIBUTING says 103; the suite actually ran 213 checks.
*Why it matters:* the one quality number users see is wrong, which weakens trust in the rest of the README.
*Severity:* Medium.
*Fix:* state the real count or drop the number and link the CI run.

*Fixed in:* commit `ea2c5a1`.

**94. The README download name does not exist.** — `README.md:81`.
*Gap:* it tells users to get `SRFlasher_v1.0_Portable.zip`, while the build produces `SRFlasher_v1.3_Portable.zip`.
*Why it matters:* the primary download instruction fails.
*Severity:* Medium.
*Fix:* use the stable `releases/latest/download/SRFlasher_AllInOne.exe` link the site already uses.

*Fixed in:* commit `ea2c5a1`.

**95. The bundled-tools test does not cover every embedded tool.** — `SRFlasher.Tests/Program.cs:261-279`; `SRFlasher.csproj` (embedded resources).
*Gap:* the test asserts five tools, but the project also embeds `make_f2fs.exe`, `mke2fs.exe`, `mke2fs.conf` and the logos.
*Why it matters:* a missing format helper breaks `fastboot -w` after the erase — the half-wiped case the csproj comment describes — and no test notices.
*Severity:* Medium.
*Fix:* assert every embedded tool and add a check that the `-w` helpers are present.

*Fixed in:* commit `ea2c5a1`.

**96. Releases are unsigned and have no checksum.** — `.github/workflows/release.yml`; website download.
*Gap:* no `SHA256SUMS.txt` is published and the exe has no code signature.
*Why it matters:* users cannot verify the binary that will write their phone's partitions, and SmartScreen will warn on every first run.
*Severity:* Medium.
*Fix:* publish a SHA-256 file per release, show the expected hash on the download page, and sign the exe.

**97. Bundled tools have no version record, and one licence is missing.** — `SRFlasher/tools/`; `THIRD-PARTY-NOTICES.md`.
*Gap:* no recorded platform-tools version or per-binary hash, and `make_f2fs.exe`/`mke2fs.exe` (e2fsprogs, GPL-2.0) are redistributed with no attribution or source link.
*Why it matters:* version drift cannot be diagnosed, and the GPL redistribution obligation is not met.
*Severity:* Medium.
*Fix:* add `tools/VERSIONS.md` with `adb version` output and SHA-256 per binary, and credit e2fsprogs with its licence and source.

*Fixed in:* commit `52ce408`.

**98. There is no user guide, troubleshooting page or recovery doc.** — `docs/` (screenshots only).
*Gap:* no getting-started, no "device stuck in fastboot/recovery" page, no FAQ file. The README sends users to the Vercel site for all of it.
*Why it matters:* the app can leave a phone in a bad state, and the repository offers no written way out. Offline users have nothing.
*Severity:* Medium.
*Fix:* add `docs/getting-started.md` and `docs/troubleshooting.md`, and link them from the README and the app.

*Fixed in:* commit `79526cc`.

**99. The verified-device data covers one phone and no A-only device.** — `SRFlasher/devices.json`; `README.md:96-104`.
*Gap:* one entry (POCO F7 `onyx`). The site's "other A/B devices — should work" chip is hand-written HTML, not data, and nothing records A-only support although the README claims it.
*Why it matters:* the support matrix is a promise with one data point, and the site and app can drift apart.
*Severity:* Medium.
*Fix:* add a `support` field per device (verified/tested/untested) plus A-only status, and render the site chips from the same file.

*Fixed in:* commit `79526cc`.

**100. No `SECURITY.md`.** — repository root.
*Gap:* no private contact for vulnerabilities, in an app that can brick hardware.
*Why it matters:* a security report has nowhere to go but a public issue.
*Severity:* Low.
*Fix:* add `SECURITY.md` with a contact and a scope note.

*Fixed in:* commit `79526cc`.

**101. The build instructions do not state a minimum toolchain.** — `README.md:85-90`.
*Gap:* the steps depend on `SRFlasher.slnx`, which needs a recent MSBuild/VS, but no minimum version is named and no `.sln` fallback exists.
*Why it matters:* users on an older Visual Studio cannot follow the only build path.
*Severity:* Low.
*Fix:* state the minimum version, or keep a `.sln` fallback.

*Fixed in:* commit `79526cc`.

**102. The bug template cannot identify the build.** — `.github/ISSUE_TEMPLATE/bug_report.md`.
*Gap:* it asks for the version "or the zip name", but the zip name is frozen at `v1.3`, and it does not ask for the diagnostics bundle.
*Why it matters:* reports arrive without the data needed to reproduce them.
*Severity:* Low.
*Fix:* ask for the About-card version and the diagnostics bundle, and warn against pasting serials.

*Fixed in:* commit `79526cc`.

**103. The website duplicates the changelog and version by hand.** — `website/index.html`.
*Gap:* the changelog section and the version chip are hand-maintained and already disagree with `1.3.0`/`[Unreleased]`.
*Why it matters:* the public download page can advertise a different state than the release.
*Severity:* Low.
*Fix:* generate the changelog and version from `CHANGELOG.md` at build time.

*Fixed in:* commit `bfd6954`.

**104. The test harness cannot survive one crash.** — `SRFlasher.Tests/Program.cs`.
*Gap:* a hand-rolled console runner with global counters and no per-group `try/catch`; one unhandled exception aborts every remaining check.
*Why it matters:* a single failure hides the state of all later tests, which lengthens every fix cycle.
*Severity:* Low.
*Fix:* wrap each test group in `try/catch` and report the exception as a failure.

*Fixed in:* commit `79526cc`.

**105. The live update check hardcodes `1.3.0`.** — `SRFlasher.Tests/LiveTests.cs:439`.
*Gap:* it compares against a literal string and prints "1.3.0 is behind".
*Why it matters:* after the next version bump the test lies, and no one notices.
*Severity:* Low.
*Fix:* read the version from the assembly.

*Fixed in:* commit `79526cc`.

**106. `packages.config` and the notices list Serilog, but the app does not use it.** — `SRFlasher/packages.config`; `THIRD-PARTY-NOTICES.md`.
*Gap:* Serilog and its sinks are declared as dependencies and credited, but no project reference or code uses them.
*Why it matters:* the dependency list overstates what ships, and the restore pulls unused packages.
*Severity:* Low.
*Fix:* remove them from `packages.config` and the notices, or use them in `LoggingService`.

*Fixed in:* commit `79526cc`.

---

## Screenshot review — v1.3.1 UI states

Taken on 10 December 2026 from the Debug build on this PC. No phone was
written to and no ROM was flashed.

How each picture was made:

- **Live window.** The app ran normally. Tabs, the queue and the ROM picker
  were driven with Windows UI Automation. The three 60 MB test packages in
  the ROM and queue shots are dummy `.zip` files with a bare `payload.bin`.
- **No device.** The empty states were taken with a private adb server on
  port 5099 (`ADB_MDNS_AUTO_CONNECT=0`), so the app saw zero devices while
  any real phone stayed on the normal server.
- **Dialogs.** The three dialog shots come from the app's own
  `ConfirmDialog` class, loaded from `SRFlasher.exe` and shown with the Oled theme. The WIPE dialogs only open for an unlocked fastboot device, so they were not opened from the live window.
- Every picture is 1300x950, the saved window size on this PC.

| File | What it shows |
|---|---|
| `additional-files-queue-empty.png` | ADDITIONAL FILES, scrolled to the end. The FINISH & REBOOT / WIPE CACHE / WIPE DATA row, then the BATCH QUEUE card with no jobs: the "queue is empty" line and ADD CURRENT ROM, START QUEUE (disabled), CLEAR FINISHED, ABORT QUEUE. Sidebar reads No device / Disconnected. |
| `additional-files-queue-jobs.png` | The same card with three queued jobs (build 1, build 2, nightly), each with its partition list, "Queued" state, move and remove buttons, and the "Added to queue" toast at the top right. |
| `dialog-typed-wipe.png` | The second wipe dialog: FINAL CONFIRMATION, the "Type WIPE to enable the button" gate, an empty box and the disabled ERASE EVERYTHING button. |
| `dialog-danger-wipe.png` | The first wipe dialog: CONFIRM FACTORY WIPE, the red WIPE DATA button next to CANCEL. |
| `dialog-safe-default.png` | A harmless confirmation (Confirm Reboot) with REBOOT and CANCEL; the focus starts on CANCEL. |
| `rom-tab-cannot-tell.png` | ROM tab with a payload zip loaded: THE PLAN, the chips, the file card with the orange "Device check: CANNOT TELL" chip, and the DATA chips. |
| `rom-plan-chips.png` | Crop of THE PLAN and its slot/plan chips. |
| `device-tab-empty.png` | DEVICE tab with no phone: the dashboard rows (mode, serial, slot, backups), the VERIFIED DEVICES chip and the top of RESCUE TOOLS. |
| `device-mode-help.png` | The same tab with "PHONE NOT DETECTED? STEPS PER MODE" open and the OPEN DRIVER GUIDE button. |
| `settings-tool-versions.png` | SETTINGS, top: the TOOLS card with the adb/fastboot version line and the FOUND status, then the theme and motion cards. |
| `tour-first-step.png` | Step 1 of 5 of the guided tour over the settings page, with the dots, SKIP and NEXT. |

Not captured: the welcome page's "PHONE FOUND — PERMISSION NEEDED" panel.
It shows only while adb reports a phone as `unauthorized`, and only before
the welcome page is left. No phone was in that state. To see it: connect a
phone with USB debugging on, do not tap ALLOW, and start the app.

### The nine fixes, re-shot

The review found nine problems; all nine are fixed and re-shot into
`docs/screenshots/fixed/` with the same method and the same states:

| # | Problem | What changed |
|---|---|---|
| 1 | DEVICE page drew "(unknown)" rows with no device | The dashboard is emptied when nothing is connected, so the NO DEVICE card is the only content (`DeviceStateRules.ShowDashboardRows`). |
| 2 | The tour named a FLASH tab that does not exist and left out SETTINGS | Step 1 now reads `ROM → ADDITIONAL FILES → DEVICE → LOGS → SETTINGS`, with an offline check. |
| 3 | THE PLAN said "NO A/B SLOTS" while the device check said CANNOT TELL | One rule (`DeviceStateRules.PlanSlotChip`) drives the chip: no device means `SLOT: CANNOT TELL`. |
| 4 | INSTALL ROM hung off the bottom of the screen | The window is fitted to the real work area after it is shown: on this 125% display the saved 760 DIP height became 950 px on an 864 px screen. Checked at the default size and at the 940x620 minimum (`rom-tab-install-default.png`, `rom-tab-min-size.png`). |
| 5 | CLEAR FINISHED and ABORT QUEUE did not read as disabled, and ABORT looked armed | Each binds its own rule (`CanClearCompletedJobs`, `CanAbortBatch`); all four queue buttons share one disabled look. |
| 6 | The focused dialog button had a red ring | The focus ring is `TextPrimary`; red stays on the danger button only. |
| 7 | A disabled ERASE EVERYTHING kept its red fill | Disabled danger buttons drop to the grey input fill and secondary text. |
| 8 | The "Added to queue" toast covered the first card header | The toast host sits at the bottom-left, over the sidebar (`additional-toast.png`). |
| 9 | "VERIFIED POCO F7 · onyx" showed with no device; the job line was 10 px | The known-model chips need a connected device; the job status line uses the 11 px caption size. |

Extra pictures in that folder: `additional-toast.png` (toast up, header clear)
and `rom-tab-install-default.png` / `rom-tab-min-size.png` (INSTALL ROM whole at
the default and the smallest allowed size).

