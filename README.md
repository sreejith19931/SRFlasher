# SR Flasher — Flash Console

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="SRFlasher/Assets/flasher-logo-on-dark-256.png"/>
    <source media="(prefers-color-scheme: light)" srcset="SRFlasher/Assets/flasher-logo-on-light-256.png"/>
    <img src="SRFlasher/Assets/flasher-logo-on-dark-256.png" alt="SR Flasher" width="128"/>
  </picture>
</p>

A fastboot/adb flashing console for **A/B Android devices** — payload installs, custom recovery, guided sideload and rescue tools, wrapped in a focused WPF desktop app.

<p align="center"><a href="https://srflasher.vercel.app"><b>🌐 srflasher.vercel.app</b></a> — screenshots, FAQ and downloads</p>

> ⚠️ **READ FIRST — RISK**
> Flashing modifies your device's partitions. Unlocking the bootloader **wipes the device**, and a bad flash can **hard-brick** it (sometimes irrecoverably).
> SR Flasher runs every command locally through adb/fastboot and tells you exactly what it will write before it writes it — but **you** choose what to flash. **No warranties. You accept the risk.**

---

## Why SR Flasher

- **One contract, shown up front.** Before any flash, *THE PLAN* states exactly what will be written, how the install handles your data, and what happens after.
- **Full payload support.** Modern OTA `payload.bin` packages are extracted with [payload-dumper-go](https://github.com/ssut/payload-dumper-go) and flashed partition-by-partition — with image verification, wipe options and vbmeta verity controls.
- **A/B aware.** Dual-slot devices are detected and handled; custom recovery (OrangeFox / TWRP) can be written to both slots, with a pre-repair backup of the active recovery partition kept before any repair.
- **Guided sideload.** The app walks the two-stage ROM install: write the boot chain → reboot to recovery → the ROM applies itself via sideload → extras (GAPPS, Magisk…) on the ADDITIONAL FILES tab → first boot.
- **One-press chains.** Reboots between modes are chained automatically; progress stays on screen through the whole session, including the reboot stretches.
- **Rescue tools.** A plain-language toolkit for the bad days — with honest labeling of what cannot be fixed (EDL 9008 needs an authorized flasher).
- **Runs everything locally.** No accounts, no analytics, no telemetry. Flashing, logs and backups stay on your PC. The app contacts GitHub only for the optional update check or downloads you request. Logs and backups live under your user profile (`%APPDATA%\SRFlasher`, `Documents\SRFlasher`).

## How it compares

### vs flashing manually with fastboot/adb

A manual flash means memorizing partition tables and `_a`/`_b` slot suffixes, extracting `payload.bin` yourself, getting wipe and vbmeta flags right, and driving the phone through bootloader → recovery → sideload in exactly the right order at the right moments. One wrong slot, one stale image, one forgotten `--disable-verity` — and you are bootlooping with no record of what you actually ran.

SR Flasher replaces that choreography:

| | Manual fastboot | SR Flasher |
|---|---|---|
| What gets written | whatever you type, when you type it | a stated plan *before* the flash, then exactly that |
| `payload.bin` | extract with scripts by hand | built-in extraction with per-partition progress |
| A/B slots | you track `_a`/`_b` yourself | detected automatically; both-slot recovery writes with a pre-repair backup |
| Reboot chains | manual reboots, timed by you | mode changes chained for you, with retry-while-unauthorized |
| When something fails | cryptic `fastboot` output to decode | failures translated to plain language; disabled buttons *say why* |
| Record of the session | your terminal scrollback | a full command journal in the LOGS tab, plus a copyable flash report |
| Setup | install platform-tools, keep them updated | one exe — adb, fastboot and payload-dumper-go inside |

The payoff: the risky part stays manual — *deciding what to flash* — while the error-prone part (command sequencing, slot tracking, mode timing) is automated.

### vs other flashing tools

- **No hidden steps.** Many flashers are wizards that abstract the device away; SR Flasher shows the exact commands it runs, in real time, so nothing is a black box.
- **Progress that survives reboots.** Most tools' progress bars die the moment the device leaves fastboot. Here the whole two-stage install — including the recovery/sideload stretches — stays on screen under one progress contract.
- **Honest about limits.** Where a device can't be helped (EDL 9008, unsupported `fastboot fetch`), the app says so plainly and takes the safe alternative (e.g. in-recovery `dd` readback verification) instead of pretending.
- **Repair with a safety net.** When a custom recovery doesn't stick, the repair path backs up the current recovery partition first — you're never one bad write away from no recovery at all.
- **Small and auditable.** A focused codebase with a 568-check offline regression suite, no installer, no background services, no telemetry — clone it, read it, build it.

## Features

| Area | What it does |
|---|---|
| FLASH ROM | payload packages, loose image sets, clean/dirty flash choice, vbmeta disable-verity, per-partition selection (advanced mode) |
| POST-FLASH | recovery install (zip sideload or fastboot image, A/B both-slot), boot/vendor_boot patches, Magisk-ready boot extraction |
| DEVICE | live dashboard: mode, slot, bootloader state, battery, anti-rollback version, per-device PC backup inventory |
| RESCUE TOOLS | boot-repair essentials with plain-language guidance and hard-brick honesty |
| LOGS | full command output, level filters, diagnostics bundle for support |
| SETTINGS | Dark / Light / OLED / Auto themes, reduce-motion toggle, expert mode |

**Easy Flow step trail** — `CONNECT · MODE · FILE · FLASH · EXTRAS · FINISH` — tracks where you are in the session at a glance.

## Requirements

- Windows 10 or 11 (x64)
- [.NET Framework 4.8](https://dotnet.microsoft.com/download/dotnet-framework/net48) (built into Windows 10/11)
- An **unlocked bootloader** device with USB debugging enabled
- No admin rights needed; nothing installs system-wide

## Getting SR Flasher

**Option A — portable ZIP (latest release v1.3):** download [`SRFlasher_v1.3_Portable.zip`](https://github.com/sreejith19931/SRFlasher/releases/download/v1.3/SRFlasher_v1.3_Portable.zip) from the [Releases](https://github.com/sreejith19931/SRFlasher/releases/tag/v1.3) page, extract it and run `SRFlasher.exe`. `adb`, `fastboot` and `payload-dumper-go` are in the portable folder — no SDK needed. The single-file `SRFlasher_AllInOne.exe` and `SHA256SUMS.txt` belong to the next tagged release (v1.3.1) and are not in v1.3.

**Option B — build it yourself:**

```bat
git clone https://github.com/sreejith19931/SRFlasher.git
cd SRFlasher
:: restore the (small) NuGet dependencies, then build + run the 568 offline checks
msbuild SRFlasher.slnx -t:Restore -p:RestorePackagesConfig=true
msbuild SRFlasher.slnx -p:Configuration=Debug
SRFlasher.Tests\bin\Debug\SRFlasher.Tests.exe
```

The solution is `.slnx`, so the build needs **Visual Studio 2022 17.13 or newer**, or Build Tools of the same version.

### The exe is unsigned

SR Flasher has no code-signing certificate, so the exe is **unsigned**. On the
first run Windows may show a SmartScreen warning ("Windows protected your PC").
If you downloaded the file from this repository's Releases page, choose **More
info → Run anyway**.

The latest release, **v1.3**, is a portable ZIP and does not include a
`SHA256SUMS.txt` asset. The SHA-256 below is the digest GitHub reports for that
ZIP and the same value is shown on the website. Check the ZIP before you
extract it:

```bat
certutil -hashfile SRFlasher_v1.3_Portable.zip SHA256
```

```text
0f7ff223a4bb7391b888e53c819c87abebcc08344a725a74600386f41c5ef0c1
```

Compare the result with that value. If the two do not match, delete the file
and download it again. A hash proves the file, not the builder — there is no
signature to check. Releases from v1.3.1 onward publish `SHA256SUMS.txt`
alongside `SRFlasher_AllInOne.exe` and the portable ZIP.

A **Release** build also produces the all-in-one exe and portable zip automatically at `SRFlasher\bin\Release\Dist\`.

User guide: [docs/getting-started.md](docs/getting-started.md). When something goes wrong: [docs/troubleshooting.md](docs/troubleshooting.md).

## Verified devices

Community-verified hardware, as shown on the DEVICE tab (data: `SRFlasher/devices.json` — add your device there or via the `device_report.md` issue template).

| Device | Codename | Status | Verified by |
|---|---|---|---|
| POCO F7 | `onyx` | VERIFIED — full dirty flash, recovery handoff, sideload, root | sreejith |

Other A/B and A-only fastboot devices work with the same pipeline; "verified" means someone ran it end-to-end on real hardware and reported back.

## How it works

SR Flasher drives the standard Android tooling — `adb` and `fastboot` — plus `payload-dumper-go` for OTA payloads. Every operation's exact command line is written to the LOGS tab, so you can audit (or reproduce) each step. Device state is polled continuously; the UI only enables the actions the current mode can perform, and mode switches are chained for you with retry-on-unauthorized handling.

Backups taken before risky operations (e.g. recovery-partition repair) are kept per device serial under `Documents\SRFlasher\Backups\<serial>\`.

## Known limits

- `fastboot fetch` is unsupported on some devices (verified on POCO F7 / `onyx`); write verification for those devices falls back to an in-recovery `dd` readback check.
- EDL (Qualcomm 9008) devices are **not** flashable from SR Flasher — that state requires an authorized EDL flasher. The app tells you so plainly.
- Windows only (WPF / .NET Framework 4.8).

## Screenshots

Current v1.3 screenshots:

<p align="center">
  <img width="100%" alt="ROM tab — THE PLAN, payload package, clean or dirty data choice" src="docs/screenshots/fixed/rom-tab-install-default.png">
</p>
<p align="center">
  <img width="49%" alt="Device tab — device state, Wi-Fi connect and rescue tools" src="docs/screenshots/fixed/device-tab-empty.png">
  <img width="49%" alt="Additional files — recovery reboots and batch queue" src="docs/screenshots/fixed/additional-files-queue-jobs.png">
</p>
<p align="center">
  <img width="49%" alt="Settings — bundled tool versions, themes and battery gate" src="docs/screenshots/fixed/settings-tool-versions.png">
  <img width="49%" alt="First-run guided tour, step 1 of 5" src="docs/screenshots/fixed/tour-first-step.png">
</p>

## License

The SR Flasher source code is MIT-licensed. See [LICENSE](LICENSE).

Bundled third-party tools keep their own licenses and are not covered by the MIT License. See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for the full list and [LICENSES/](LICENSES/) for the Apache License 2.0 and GNU GPL v2 texts. Device vendor logos are used solely to identify devices; all trademarks belong to their respective owners.
