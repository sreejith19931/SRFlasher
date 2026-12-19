# SR Flasher review — 2026-12-16 dirty flash on POCO F7 (onyx)

## Context

- Device: POCO F7 `onyx` (25053PC47G), serial `304018ed`.
- SR Flasher: `SRFlasher/bin/Release/Dist/SRFlasher_AllInOne.exe`; log `%APPDATA%\SRFlasher\Logs\app-2026-12-16.log`.
- Flash path: ADDITIONAL FILES → ADVANCED → **APPLY UPDATE.ZIP (SIDELOAD)**, matching Resurrected Remix's update notes for a phone already on RR (no fastboot boot-chain write, no format, no root).
- Package: `C:\Users\Sreejith\Downloads\ResurrectedRemix-20261215-OFFICIAL-onyx(1).zip` (4,902,408,513 bytes). Previous build was `ResurrectedRemix-20261207-OFFICIAL-onyx`, slot `_b`.
- Result after the successful second attempt: transfer 10:06:03–10:15:10 (`Total xfer: 2.00x`), phone returned as `304018ed` in ADB at 10:15:33; build now `ResurrectedRemix-20261215-OFFICIAL-onyx` (Android 17, fingerprint/build `CP2A.260605.016`, security patch 2026-12-01), active slot `_a`, `sys.boot_completed=1`, `user_setup_complete=1`, 146 third-party packages (same count as before), stock user folders/files from 9–16 Dec intact, no root manager packages, `su` absent.
- The first APPLY UPDATE.ZIP attempt failed (see R1) and the log ends the successful run without a post-boot confirmation from the app (see R2). The review itself made no code change; the fix pass below did.

Line numbers are from the working tree as reviewed on 2026-12-16.

## Fix pass status — 2026-12-16

All 14 items are fixed in code. No phone was used in this pass; the app stayed unsigned (`NotSigned`).

- Offline tests: `602 passed, 0 failed` (`SRFlasher.Tests` Debug, includes the new `FlashReviewFixTests` group and payload-tag checks).
- Release build: `scripts/build-release.ps1` passed; merged exe `--selftest` passed.
- `SRFlasher/bin/Release/Dist/SRFlasher_AllInOne.exe` rebuilt (2026-12-16 10:49, 21,340,672 bytes) and started (window opened; process then closed for the check).

| Item | Status in code | Offline test | Still needs a phone or a look |
| --- | --- | --- | --- |
| R1 already-in-sideload race | Fixed: fresh mode check before any `reboot sideload`, and `error: closed` re-checks the mode; `IsSideloadMode` rule added | Yes (rule + wiring) | Phone: one sideload where the phone is already in sideload |
| R2 standalone update stops at 90% | Fixed: delivered wording, pending flag, fastboot slot wait, boot wait, build/fingerprint and slot read-back, report saved, persistent 100% result | Yes (rules + wiring) | Phone: one standalone ROM update; confirm slot, build and saved report |
| R3 sideload failures/unauthorized log-only | Fixed: error reason in step strips and error toast, on-screen unauthorized guidance, timeout message names Unauthorized | Yes (rules + wiring) | Phone: trigger unauthorized and a failed entry once |
| R4 ADDITIONAL FILES pushes root, hides APPLY UPDATE.ZIP | Fixed: root guide hidden for non-root ZIPs; ADVANCED auto-expands for a staged ZIP | Yes (rule + wiring) | Visual check in the app |
| R5 monitor switches phones during reboot | Fixed: target serial locked while flashing/waiting/pending; other devices ignored; last good serial remembered; device switch refused during install; cached details per serial | Yes (rule + wiring) | Phone: target phone reboots while a second adb device is attached |
| I1 polling floods the log | Fixed: `IsDeviceInFastbootAsync` and `DetectModeAsync` run with `verbose: false` | Yes (wiring) | Phone: inspect log during one recovery/sideload wait |
| I2 ADDITIONAL FILES plan describes boot-chain flash | Fixed: action-specific update plan/toasts; drop on ADDITIONAL FILES routes ZIP/IMG to that slot without ROM validation | Yes (wiring) | Quick check with a dropped update ZIP |
| I3 premature applied wording / hard-coded OrangeFox | Fixed: delivery wording until verification; recovery installer name comes from the file (`OrangeFox`, `TWRP`, `custom recovery`) | Yes (rule + wiring) | Phone: recovery-installer ZIP once |
| I4 unprompted root paragraph | Fixed: all `[Root] To root this ROM` completion logs removed | Yes (wiring) | None |
| I5 slot-wait cancellation log when idle | Fixed: logged only when a slot wait was active | Yes (rule) | None |
| P1 POST-FLASH tooltip/automation name | Fixed: both say ADDITIONAL FILES | Yes (source) | Visual check |
| P2 stale ADDITIONAL FILES subtitle | Fixed: neutral subtitle | Yes (source) | Visual check |
| P3 APPLY UPDATE.ZIP tooltip/confirm promise | Fixed: tooltip reworded; confirm says the app enters recovery/sideload when needed | Yes (source) | Visual check |
| P4 mixed POST-FLASH naming | Fixed: UI comments and strings standardized on ADDITIONAL FILES | Yes (source) | None |

---

## Required fixes

### R1. Already-in-sideload phone is sent `adb reboot sideload`, aborting the flash

**What is wrong:** During the first attempt (10:05:11–10:05:46) the app rebooted the phone to recovery, waited for recovery, and the phone entered **sideload** on its own. `WaitForSideloadChainModeAsync` recognised this and logged `Phone already entered sideload mode — applying the package.`, but it only returned `true` to `EnsureSideloadModeAsync`, which did not know the actual mode was now Sideload. It then ran `adb -s "304018ed" reboot sideload` anyway; the already-sideloading adbd closed the connection (`error: closed`), and the app failed with `[ERROR] Entering sideload failed: Reboot to sideload failed.` The phone had to be left in sideload and the user had to click APPLY UPDATE.ZIP a second time.

**Where:** `SRFlasher/ViewModels/MainWindowViewModel.cs:7338-7358` (`EnsureSideloadModeAsync`), `:7730-7734` (`WaitForSideloadChainModeAsync`).

**Suggested fix:** Make `WaitForSideloadChainModeAsync` return the mode it saw, or re-run the fresh `DetectModeAsync` check after it returns. If the phone is already in `Sideload`, return `true` from `EnsureSideloadModeAsync` without sending `reboot sideload`. Also treat a `reboot sideload` result of `error: closed` as "re-check mode" instead of an immediate hard failure.

### R2. Standalone ROM update stops at 90% with no slot, boot, or build verification

**What is wrong:** For a non-recovery ZIP (exactly the official RR dirty-update path), the success branch sets 90% `PACKAGE APPLIED`, shows a toast `Package applied — The device is rebooting itself — wait for the first boot.`, sets `AdditionalStepText`, and returns. It does **not**:

- call `EnsurePayloadSlotActiveAsync()` (that call exists only in the payload stage-2 branch),
- run `CompleteInstallAfterBootWithAdbAsync()` to wait for `sys.boot_completed=1` and read back ROM identity/fingerprint (that path early-returns when `_payloadSessionActive` is false),
- write a session report/journal line, or
- show a durable 100% success state.

In this run the app log stopped at the device-state change back to `AdbSystem (304018ed)` at 10:15:33; there was no `[Plan] ... ROM reads back as ...` line and no app confirmation. The build was only confirmed afterward with manual `adb` checks. The `PACKAGE APPLIED` label is also premature: `adb sideload` finishing means the package is delivered; the phone's installer still has to apply it and switch the slot, and can fail after the transfer.

**Where:** `SRFlasher/ViewModels/MainWindowViewModel.cs:7219` and `:7267-7283` (standalone success branch), `:7196` (slot check only in payload branch), `:7613-7615` (`CompleteInstallAfterBootWithAdbAsync` returns when `!_payloadSessionActive`).

**Suggested fix:** Add a standalone-update completion path: mark the package as delivered with wording like `PACKAGE DELIVERED — INSTALLER RUNNING`, record a pending-update/session flag, and when the target device returns as `AdbSystem` verify the active slot (with the existing `EnsurePayloadSlotActiveAsync` fallback) and `sys.boot_completed=1`, read back `ro.rr.display.version` / build fingerprint, save the report, and show a persistent 100% "Install complete" result.

### R3. Sideload entry failures and recovery authorization waits are log-only

**What is wrong:** When `EnsureSideloadModeAsync` returns `false`, `SideloadUpdateAsync` returns `false` before the `!result.Success` UI branch, so the first failed attempt produced no toast/banner with the reason — only log lines. Separately, while the phone reported `unauthorized` during recovery (10:05:17–10:05:46), `WaitForSideloadChainModeAsync` wrote two log lines and continued polling; it did not show the instructed "Apply update from ADB" dialog/step text (the `guided` parameter is only used for recovery-installer ZIPs). The user stayed on the flashing overlay with no on-screen guidance. The 90-second timeout error at `:7741-7743` also always says the recovery has no adb, even if the last state was `Unauthorized`.

**Where:** `SRFlasher/ViewModels/MainWindowViewModel.cs:7108-7109` (early return with no UI error), `:7675-7691` (unauthorized handling is log-only), `:7741-7743` (misleading timeout diagnosis).

**Suggested fix:** On `!ready`, set `RomStepText`/`AdditionalStepText` and show an error toast/dialog that includes the real failure reason (`res.Message` plus technical detail). When `DetectedMode == "Unauthorized"` during a sideload chain, show the guided sideload dialog / step text with the accept-prompt and leave-and-reenter instructions, and include `Unauthorized` in the timeout message instead of blaming a non-adb recovery.

### R4. ADDITIONAL FILES recommends rooting and hides APPLY UPDATE.ZIP during a ROM update

**What is wrong:** With the ROM update ZIP staged, the ADDITIONAL FILES page showed a "WHAT DO YOU WANT TO DO?" section with **ROOT MY PHONE — RECOMMENDED / GUIDED ROOT — START** as the primary action, while the actual update action **APPLY UPDATE.ZIP (SIDELOAD)** was inside the collapsed expander `ADVANCED — FLASH OR INSTALL THE STAGED FILE MYSELF`. This is the wrong hierarchy for an unrooted dirty update and risks the user tapping a root flow instead.

**Where:** `SRFlasher/MainWindow.xaml:1806-1838` (rooting guide section), `:1894-1913` (collapsed ADVANCED expander containing `BtnApplyAdditionalZip`); `SRFlasher/ViewModels/MainWindowViewModel.cs:2143-2144` (`RootingGuideVisibility` hides only when a patched root image is staged, not when any ZIP is staged).

**Suggested fix:** When a non-root-manager ZIP (ROM update/OTA or add-on) is staged, hide the rooting guide and promote `APPLY UPDATE.ZIP` above the expander (auto-expand the relevant action block, as is already done for patched images). Keep the rooting guide visible only when no ZIP is staged or a root-manager ZIP is selected.

### R5. Device monitor switches to another attached phone while the target phone reboots

**What is wrong:** Immediately after the transfer finished, the POCO disconnected for its reboot. The monitor silently switched the active device to another ADB device on the same PC (`adb-10BD1T1G0E00037-O0LEIO._adb-tls-connect._tcp`), logged `Device changed to adb-...; probe, fingerprint and slot state reset.`, and reported `Monitor: AdbSystem` for that other device from 10:15:13 to 10:15:33. During those 20 seconds any reboot/flash action would target the wrong phone, and the target's fingerprint/slot/recovery-probe state was discarded.

**Where:** `SRFlasher/ViewModels/MainWindowViewModel.cs:4552-4558` and `:4607-4610` (`PickDeviceCandidate` prefers `_preferredDeviceSerial` but falls back to any other candidate when it is absent; `_preferredDeviceSerial` is only set by manual picker selection at `:4226-4237`), `:3808-3809` (device change resets session state). Observed in the app log at 10:15:13–10:15:33.

**Suggested fix:** Lock the active serial to the device used by the current operation/session (and remember the last successful serial). If that serial is absent during a reboot wait, report the device as disconnected/waiting for it instead of silently switching to another serial. Never switch away from the target while `IsFlashing`, a payload session, or a pending standalone update is active; keep probe/fingerprint/slot state per serial until the session ends.

---

## Improvements

### I1. Device polling floods the log with every adb/fastboot probe

**What is wrong:** While waiting for the phone to enter recovery/sideload, `DetectDeviceModeAsync` and `IsDeviceInFastbootAsync` call `RunToolAsync` with the default `verbose: true`. Every ~1.5 s poll logged the fastboot command, the adb command, and the command output twice (for example 10:05:17–10:05:46, about 4–8 information lines per poll), burying the actual `error: closed` failure and making the LOGS tab noisy.

**Where:** `SRFlasher/Services/FlashService.cs:504-507` (`IsDeviceInFastbootAsync` calls `RunToolAsync` without `verbose: false`), `:2401-2407` (`DetectDeviceModeAsync` calls the same), `:244-250` (`RunToolDetailedAsync` logs command/output when `verbose` is true).

**Suggested fix:** Pass `verbose: false` for all polling/detection calls (`IsDeviceInFastbootAsync`, `DetectDeviceModeAsync`, the 1.5 s loops), and log only meaningful mode changes (or one "still waiting" line every 30 s). Keep verbose logging for write operations.

### I2. Update guidance logged for ADDITIONAL FILES still describes the fastboot boot-chain install

**What is wrong:** At 10:03:43 the log shows ROM validation running again and printing `[Plan] ... Press INSTALL ROM — the boot chain is flashed first, then the package installs itself from recovery.` while the user was staging the package for **APPLY UPDATE.ZIP**. That instruction contradicts the chosen update-safe path, which deliberately did not flash vendor_boot/recovery.

**Where:** `SRFlasher/ViewModels/MainWindowViewModel.cs:5633-5650` (ROM validation logs and plan, called again while staging the additional ZIP); the plan lines are emitted at `:5684-5696`. The additional-file staging path is `SetAdditionalFile` (`:2392-2470`).

**Suggested fix:** Log/display an action-specific plan when the same package is staged in ADDITIONAL FILES: "Update package staged — APPLY UPDATE.ZIP (SIDELOAD) keeps data, does not wipe, and does not rewrite the boot chain. Use INSTALL ROM on the ROM tab only for a clean/full install." Avoid running the ROM-tab validation side effects when the file is only previewed for ADDITIONAL FILES.

### I3. Standalone success wording overstates what is known; recovery dialog hardcodes OrangeFox

**What is wrong:** The standalone ZIP branch shows `PACKAGE APPLIED` / `Package applied` immediately after `adb sideload` returns, before the on-device installer confirms or the phone boots (the generic recovery-installer branch also uses `!!OrangeFox was applied successfully.` in its confirm dialog and logs "OrangeFox" even when a TWRP installer is used). In this run the update did succeed and boot, but the UI's claim came before the app had evidence.

**Where:** `SRFlasher/ViewModels/MainWindowViewModel.cs:7219` and `:7278-7282` (standalone wording), `:7237-7244`, `:7253-7255` (hard-coded OrangeFox text); `SRFlasher/Services/FlashService.cs:820-821` (service wording says "installer now applies it and switches the slot").

**Suggested fix:** Use delivered-vs-applied wording until verification: `PACKAGE DELIVERED — INSTALLER APPLYING`, then `INSTALL COMPLETE` only after the build/slot check in R2. Replace hard-coded OrangeFox strings with the detected recovery name or the generic "custom recovery".

### I4. Post-install root instructions are logged unprompted

**What is wrong:** After a successful boot the completion path writes a `[Root] To root this ROM: ...` paragraph to the log even when the user only wanted a clean/unrooted install. Combined with R4, the app repeatedly pushes rooting on an update flow where the user explicitly wants to stay unrooted.

**Where:** `SRFlasher/ViewModels/MainWindowViewModel.cs:7640-7643` (`CompleteInstallAfterBootWithAdbAsync`).

**Suggested fix:** Make this an opt-in hint (or a short line in the completion view) with a "Root" action the user must choose, and keep unrooted completion focused on build/slot/data confirmation.

### I5. Slot-wait cancellation debug line appears when no wait was active

**What is wrong:** At the start of the first sideload the log printed `[DEBUG] Slot wait cancelled: new sideload started` before any slot wait was shown, because `CancelSlotWait` always logs when a reason is passed, even when `_slotWaitCts` is null/unused.

**Where:** `SRFlasher/ViewModels/MainWindowViewModel.cs:3273-3278` (`CancelSlotWait`), called from `:7069`.

**Suggested fix:** Log the cancellation only when a wait was actually in progress (track an active flag), or lower it to trace/no log when nothing was pending.

---

## Polish

### P1. "POST-FLASH" naming still appears in the ADDITIONAL FILES tab controls

**What is wrong:** The tab is titled `ADDITIONAL FILES`, and the button text says `OPEN ADDITIONAL FILES`, but its tooltip and automation name still say `POST-FLASH tab`.

**Where:** `SRFlasher/MainWindow.xaml:1590-1594` (`BtnAfterCarePostFlash`).

**Suggested fix:** Change the tooltip to "Switch to the ADDITIONAL FILES tab for zips, recovery and extra images" and the automation name to "Open the ADDITIONAL FILES tab".

### P2. ADDITIONAL FILES subtitle is stale during an update

**What is wrong:** The header says `Extras, recovery and migration work once the ROM is installed.` even when a ROM is already installed/updating and the page is the active ROM-update surface.

**Where:** `SRFlasher/MainWindow.xaml:1670`.

**Suggested fix:** Make the subtitle neutral ("Updates, extra packages, recovery and migration work") or bind it to whether a ROM is already installed.

### P3. APPLY UPDATE.ZIP tooltip claims the app always reboots into sideload

**What is wrong:** The reason text says "the app reboots through recovery into sideload by itself", which is false when the phone is already in sideload or when recovery asks for authorization; it also contradicts R1 until fixed.

**Where:** `SRFlasher/ViewModels/MainWindowViewModel.cs:2340` (`AdditionalZipActionReason`).

**Suggested fix:** Reword to "Sideload this ZIP through recovery (the app handles rebooting into recovery/sideload when needed)".

### P4. Tab strip and comments use mixed names for the same page

**What is wrong:** Automated/UX copy mixes `ADDITIONAL FILES` and `POST-FLASH` across buttons and comments, which makes future UI text edits error-prone.

**Where:** `SRFlasher/MainWindow.xaml:1593`, `:1669`; `SRFlasher/MainWindow.xaml.cs:453`, `:1367` (comments).

**Suggested fix:** Standardize on `ADDITIONAL FILES` in UI strings and comments, keeping "post-flash" only where it describes a workflow phase.
