# Changelog

All notable changes to SR Flasher are documented here.
The format follows [Keep a Changelog](https://keepachangelog.com/) and the
project adheres to [Semantic Versioning](https://semver.org/) from v1.0 onward.

## Unreleased

### Notes
- **The exe is unsigned.** There is no code-signing certificate, so Windows may
  show a SmartScreen warning on the first run (choose More info → Run anyway).
  Each release publishes `SHA256SUMS.txt`; check the download with
  `certutil -hashfile <file> SHA256` before you run it.

### Audit pass, 13 December 2026

#### Added
- A flash that stops early saves its plan and offers to continue from the
  partition that failed; the landed partitions are not written again.
- Each written partition is read back and compared with the image where the
  bootloader allows `fastboot fetch`; a refusing phone answers CANNOT VERIFY.
- High Contrast theme built from the Windows colours, picked by itself.
- Reduce motion switch on SETTINGS; Windows sets it first.
- History page lists the saved reports and opens one.
- Profiles save, load and delete a named set of choices.
- A pasted SHA-256 is checked against the picked file.
- A support report button writes one text file and opens the folder.
- A read-only page lists each partition, its size and its purpose.
- A dry-run box shows the commands and writes nothing.
- A snapshot box saves the boot chain before the first write.
- A log line can copy the command it ran.
- A completion notice is offered when a long flash ends.
- The bundled tools can be extracted again.

#### Changed
- The step trail wraps on a narrow window.
- The sideload limit follows the package size.
- The update download can be stopped.
- The log keeps one writer open instead of one open per line.

#### Fixed
- A button shows its access key as an underline under the letter,
  not as an underscore before the word (SKIP, ABORT).
- The window opens again. A motion trigger held a binding a
  `MultiTrigger` cannot take, so the window threw before it showed.
- The Reduce motion switch now takes effect at once.
- A clean flash no longer refuses after userdata is erased.
- ADDITIONAL FILES writes only the approved partitions.
- A wireless serial no longer drops the phone choice.
- The in-app update saves an exe, not a zip, under the exe name.
- Erase FRP, metadata and misc need a real `OKAY`.
- A saved report redacts the serial.
- Manager versions compare by number, not by text.
- Temp folders of a second running window are kept.

#### Security
- Dependabot and a NuGet audit are on, and the actions are pinned.

## [1.3.1] — 2026-12-10

### Added
- **Single-file exe** — ILRepack merges every managed dll into SRFlasher.exe,
  and the platform tools (adb, fastboot, payload-dumper-go) plus the brand
  logos are embedded and self-extract to `%LOCALAPPDATA%\SRFlasher\Bundled`
  on first launch. Users download one exe and run it — no unzipping. The
  release page ships both the standalone exe (version-free asset name, so
  `releases/latest/download/SRFlasher_AllInOne.exe` is a stable permalink)
  and the portable zip as a fallback.
- **Exe-first updates** — DOWNLOAD UPDATE fetches the new standalone exe and
  lands it next to the running copy (Updates folder fallback); the zip flow
  remains for releases without the exe asset.
- **Old-layout cleanup nudge** — a one-time notice when the exe detects
  leftover files from the old extracted-zip layout (tools folder, dlls,
  exe.config) beside it.

### Changed
- Website and README point their Download buttons at the stable exe
  permalink.
- Session report states the flash type (CLEAN/DIRTY) and the partitions whose
  writes reported OK; the ADDITIONAL FILES step text reaches 100% when the
  system boots; the device-mode label updates on the same tick as the mode
  change, so a report never names the previous mode. Normal fastboot progress
  written to stderr is no longer tagged as an error.

### Fixed
- APPLY UPDATE.ZIP / sideload now verifies the package before touching the
  phone: a ZIP with no `payload.bin`, no `updater-script` and no
  `android-info.txt` (or a payload-ROM shell that declares a payload it does
  not carry) is refused with a plain-language reason instead of a 90-second
  wait that could never succeed. Entries are matched by path suffix, so a ROM
  zipped inside a wrapper folder is accepted.
- Sideload recovery wait: the "this recovery has no adb" verdict now needs four
  consecutive system polls plus `sys.boot_completed=1`, so a lingering adbd
  during a slow reboot can no longer abort a good recovery.
- Session report no longer carries an update package from an earlier
  operation; warnings are counted for `[WARNING]` as well as `[WARN]`.

### Fixed — gap analysis (v1.3.1)
- A partition is reported written only when fastboot prints OKAY. A timeout,
  a cancel, a non-zero exit and an empty reply are failures with recovery
  advice; the fixed 300 s limit is replaced by a size-based timeout.
- A clean flash wipes only after the package is unpacked and its image set is
  complete; a bad zip can no longer cost userdata first.
- `.tgz` packages are checked against `android-info.txt` and written only to a
  partition whitelist — bootloader and firmware images are never auto-flashed.
- `--set-active` is read back; a silent refusal fails instead of reporting the
  switch as done.
- Payload extraction refuses a partial set and a short xz/bzip2/zstd image.
- An unconfirmed sideload is no longer reported as success.
- Both-slots root writes use the image's real partition (`init_boot`, not
  always `boot`).
- Two phones in fastboot share the device picker; writes wait for a choice.
- Backups live under `Documents\SRFlasher\Backups` and carry a SHA-256 sidecar.
  A restore refuses a mismatched file, stops on the first failure and reports
  exactly which partitions were written. RESTORE CRITICAL is new.
- CI runs the offline gate on every push and pull request; the release workflow
  restores packages, checks the tag against the assembly version and publishes
  SHA-256 checksums.

## [1.3.0] — 2026-12-04

### Added
- GUIDED ROOT — one button drives the whole rooting loop: it saves the
  stock image (rebooting to the bootloader and back automatically if
  needed), installs/updates and OPENS the manager app on the phone, PUSHES
  the stock init_boot into the phone's Download folder, waits while the
  user patches it in the manager (the only manual step), PULLS the patched
  image back, stages it, confirms the partition, flashes it and reboots to
  the system. VERIFY ROOT then gives the final answer.
- COPY REPORT on the LOGS tab: a forum-ready Markdown report — device
  state, outcome counters and the recent log in a collapsible block, with
  the serial redacted to its last four characters so it can be pasted
  publicly.
- The guided tour gained SHOW ME (jump to the tab the step describes) and
  a RESTART TOUR button on SETTINGS.
- Rooting, step by step: a plain-words card on ADDITIONAL FILES walks the
  whole loop — install the manager, save the stock init_boot, patch it in
  the manager, flash the patched result, verify. No prior knowledge
  assumed.
- SAVE STOCK INIT_BOOT button: fetches the phone's own stock init_boot
  (boot on A-only devices) to the PC — the file the manager app needs for
  'Select and Patch a File'. This was the missing piece of the rooting
  loop; until now nothing told a newcomer where that image comes from.
- GET MANAGER APP works standalone: with no patched image staged it asks
  which manager to install (KernelSU Next / BakaSU / Magisk / APatch),
  checks the phone first, and only downloads the official APK when
  nothing is installed. The manager must exist before a patched image can
  be made — the old requirement to stage an image first was backwards.
- BakaSU (formerly ReSukiSU) is a known manager: the picker installs its
  APK, staged images named ReSukiSU/BakaSU are routed to it, and its
  all-prerelease releases are found through the recent-releases fallback.
  GET MANAGER APP also UPDATES an outdated manager app (compares the
  installed version with the latest release; spoofed installs untouched).
- STEPS filter chip on the LOGS tab: one press shows only the flash
  pipeline's own steps — partition writes, stage transitions, reboots,
  sideload progress and extraction.
- Auto-verify after a root flash: when the system boots after a patched
  image, the app checks root by itself and posts the verdict — no button
  press needed.
- Manager apps update automatically: GET MANAGER APP compares the
  installed version with the latest GitHub release and reinstalls when
  they differ (spoofed/renamed installs are left untouched).
- SETTINGS: 'Back up critical partitions automatically after every flash'
  — opt-in; runs BACKUP CRITICAL once the system boots, while the phone
  is healthy, and returns the phone to the system afterwards.

### Fixed
- GET MANAGER APP found no APKs: KernelSU Next moved from the rifsxd org
  to KernelSU-Next/KernelSU-Next (the old location publishes no releases
  any more), and repos whose releases are all pre-releases answer 404 on
  'latest' — the app now falls back to the recent releases list. KernelSU
  Next's SPOOFED APK variant is preferred (the renamed package hides
  root), and the APK hint matches the file name rather than the whole
  URL, which used to let app-debug.apk win over the real Magisk APK.
- Disconnect hardening in the guided root flow: a phone that vanishes
  (cable pull, driver crash) now fails fast with a reason instead of
  looping to the timeout.
- Low-battery guard now also applies to flashing additional images.
- Backup critical partitions returns the phone to the system afterwards
  instead of leaving it in the bootloader.
- CONNECT OVER WI-FI on the DEVICE tab: pair and connect over wireless
  debugging (adb pair + adb connect) from one dialog, with instructions
  copied from the phone's own screens and plain-word failure reasons.
- First-run guided tour: five steps in the website's Easy Flow style,
  shown once (START TOUR state saved), skippable, never nagging.
- Verified-device chips on the DEVICE tab, loaded from the embedded
  devices.json — new verified devices are a data edit, and the chip for
  the connected phone says THIS DEVICE.

## [1.2.1] — 2026-12-03

### Added
- GET MANAGER APP button (root flow): when a patched image is staged, the
  app checks the phone for the manager's package (including renamed/
  spoofed names), and when it is missing downloads the official APK from
  the manager's GitHub releases (Magisk / KernelSU Next / APatch) and
  installs it via adb install — no manual APK hunting.
- VERIFY ROOT understands KernelSU-style root: when su is not available
  to the adb shell but a root manager app is installed (including
  renamed/spoofed packages), the check reports root as very likely
  ACTIVE instead of failing — KernelSU grants root per-app, not to the
  PC's shell.
- Overlay transfer diagram cleanup: no more stray red pill or overlapping
  shapes; the cable connects cleanly.
- Honest sideload messaging: the duplicate-detector no-op says "transfer
  already running" instead of a scary refusal, and a genuinely stuck
  state says exactly how to recover. INSTALL ROM refuses to re-flash the
  boot chain while Stage 2 is already waiting (which used to kick the
  phone out of sideload).

### Fixed
- REBOOT TO SYSTEM from the bootloader did nothing: fastboot has no
  'reboot system' target — the app now sends a bare 'reboot' (fastboot's
  own way back to the system) and, for every fastboot reboot, checks the
  output for OKAY/FAILED instead of reporting success on a failed command.
- Wireless adb → fastboot handoff: a wireless TLS serial
  (adb-<ip>-<port>-<id>) never matches a fastboot device, so every wait
  loop and fastboot command after 'adb reboot bootloader' failed until
  USB was plugged in. Fastboot now runs serial-less for TLS/no serial —
  flashing, wipe, reboot and lock-state checks all work from a wireless
  session.
- EDL (hard-brick) detection no longer fails silently every 8 seconds on
  machines where pnputil is not reachable — it resolves from System32,
  and if it still cannot run the monitor logs it once and stops probing
  (everything else unaffected).
- Clean tool output in the LOGS tab and file log: tool processes are now
  decoded as UTF-8 (no more 'â€¦' mojibake from fastboot/payload-dumper-go
  messages) and ANSI progress-bar escapes (cursor moves, erase-line) are
  stripped before anything is logged.

## [1.2.0] — 2026-11-28

### Added
- First-class root flow for root-manager patched images: the boot-image
  header is parsed directly (a kernel-less image is an init_boot image,
  a kernel-carrying one is a boot image) and the patched image is
  confirmed in a dedicated dialog that states the detected partition,
  the active slot, and allows an explicit override — never a silent
  default. The stock boot chain is fetched to the PC before a patched
  image is written.
- VERIFY ROOT button: after flashing, asks the phone over adb whether
  `su` runs as uid 0, identifies the root manager, and shows the result
  on the ADDITIONAL FILES page — not only in a toast.
- FLASH IMAGE captions and confirmations now always show the partition
  that will actually be written.
- Critical-partition backup: BACKUP CRITICAL (DEVICE tab) read-only copies
  persist/persistbak/modem/modemst1+2/fsc/fsg/dsp/bluetooth to the PC —
  the files with no download source if sensor or radio data is ever
  lost. Listed in the DEVICE dashboard and the backup inventory.
- Device picker: with multiple adb devices attached (emulator vs phone),
  the DEVICE tab shows an explicit picker. The user's choice wins over
  every automatic rule; without a choice, real devices rank ahead of
  emulator-* serials (an emulator no longer silently steals detection).
- Anti-rollback on the DEVICE dashboard: the version is shown while in
  fastboot mode and reported from the last flash otherwise. The
  flash-time consent dialog now also warns specifically about downgrades.

### Changed
- Root-patched file-name fallbacks corrected: Magisk-style patched names
  now default to init_boot (the root ramdisk lives there on Android 13+
  A/B devices; boot was the old — wrong on modern devices — default),
  KernelSU/APatch names default to boot. The image header overrides the
  file name whenever it is readable.
- Root patching guidance in logs and toasts now names init_boot as the
  partition to patch in the manager app.
- BOTH-slots option extended to init_boot (root survives the next OTA
  slot flip for init_boot images too).

### Project
- Issue templates (bug report + device support report) and
  CONTRIBUTING.md added to the repository.

## [1.1.0] — 2026-11-25

### Added
- In-app update checker: queries the GitHub releases API at most once a
  day (toggleable in Settings) and flags newer versions in the About card
  with a direct link to the releases page. Manual CHECK NOW always goes
  online; automatic checks stay silent when offline. No device data is sent.

### Hardening
- Anti-rollback consent: when the device reports an ACTIVE anti version,
  flashing now asks with a danger dialog before writing anything (was:
  log-only). Background runs without a UI are refused (fail-closed).
- Both-slot boot-chain guard: flashing boot/init_boot/vendor_boot/dtbo to
  BOTH slots warns that the fallback slot is being removed and offers the
  safer active-slot switch.
- Sidebar: the idle status bar now docks below the RECENT panel instead of
  overlaying its last row.
- DEVICE dashboard: populates when the tab is opened (was: once at startup,
  which left it empty until a manual refresh), and the refresh button's
  enabled state/reason no longer go stale after connect/disconnect.

## [1.0.0] — 2026-11

First public release.

### Added
- Payload-package flashing: `payload.bin` extraction via bundled
  payload-dumper-go, per-partition flash with wipe options and vbmeta
  disable-verity/verification.
- A/B device awareness: dual-slot detection, both-slot custom-recovery
  install and evidence-driven recovery repair with a pre-repair partition
  backup (kept per device serial under `Documents\SRFlasher`).
- Guided two-stage ROM install: boot-chain write → reboot to recovery →
  sideload apply → extras (GAPPS/Magisk) → first boot, with automatic mode
  chaining and unauthorized-prompt retry.
- One-press install chains and a whole-session progress contract
  (60 / 90 / 95 / 100) with the flashing footer visible through reboot
  stretches.
- Easy Flow step trail: CONNECT · MODE · FILE · FLASH · EXTRAS · FINISH.
- DEVICE dashboard: mode, active slot, bootloader state, battery,
  anti-rollback version, PC backup inventory; brand logo in a mini phone
  frame.
- Rescue tools with plain-language guidance and hard-brick honesty
  (EDL 9008 requires an authorized flasher).
- LOGS tab: full command output, level filters, copy/diagnostics bundle;
  adb server cleanup on app exit.
- SETTINGS: Dark/Light/OLED/Auto themes, reduce-motion toggle, expert mode.
- 59 regression tests covering naming, routing, staging rules and tool
  bundling.
- Release build auto-packages `SRFlasher_v1.0_Portable.zip`.
