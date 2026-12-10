# Getting started

This page is for a first run on a phone you own. Flashing changes partitions.
A bad write can hard-brick the phone. You accept that risk.

## 1. Before you connect

- Windows 10 or 11, 64-bit.
- An unlocked bootloader. Unlocking wipes the phone.
- USB debugging on: Settings → About phone → tap Build number 7 times →
  Developer options → USB debugging.
- A data cable. Some charge-only cables never show the phone.
- At least 60% battery.

## 2. Connect the phone

1. Start `SRFlasher.exe`. The tools are inside the exe; you do not install
   platform-tools.
2. Plug the phone in. Accept the "Allow USB debugging" prompt on its screen.
3. The sidebar shows the mode: SYSTEM, RECOVERY, SIDELOAD, FASTBOOT or EDL.
   If it shows nothing, read `troubleshooting.md`.

## 3. Flash a ROM

1. Open **FLASH ROM**.
2. Drop the ROM package on the drop zone. A payload ROM is a `.zip` with
   `payload.bin` inside. A fastboot package is `.tar.gz` or `.tgz`.
3. Read **THE PLAN**. It states what will be written, whether data is kept,
   and what happens after. If the plan is not what you expect, stop.
4. Choose **CLEAN** (wipes data) or **DIRTY** (keeps it). A ROM from a different
   family, or a move from stock to a custom ROM, needs CLEAN.
5. Press **FLASH ROM** and read the confirmation. It names the file, the
   partitions and the wipe.
6. Keep the cable connected. The app moves the phone to the bootloader, writes
   the boot chain, reboots to recovery, applies the package and watches the
   first boot.

A partition is reported as written only when fastboot prints OKAY. A timeout
or an empty reply is a failure, and the app says so.

## 4. First boot

A fresh install starts with USB debugging off, so adb cannot answer. The app
also looks for the phone as a Windows media device (MTP) to confirm the boot.
Turn USB debugging back on when the setup screen appears.

## 5. Keep a backup

On **DEVICE**, press **BACKUP CRITICAL** once the phone boots normally. It saves
persist, modem, modemst1/2 and related partitions to
`Documents\SRFlasher\Backups\<serial>\`. These files have no download source.

**RESTORE CRITICAL** writes the newest set back, after a danger prompt and a
checksum check.

## Where files go

| Item | Path |
|---|---|
| Backups | `Documents\SRFlasher\Backups\<serial>\` |
| Logs | `%APPDATA%\SRFlasher\Logs` |
| Bundled tools | `%LOCALAPPDATA%\SRFlasher\Bundled` |
| Downloaded updates | `Documents\SRFlasher\Updates` |

## What this app cannot do

- EDL (Qualcomm 9008) needs an authorised service flash. The app detects that
  state and says so.
- `fastboot fetch` is refused by some bootloaders. Backup then falls back to a
  recovery-side read where possible.
- A `.tgz` package that names another device is refused. Bootloader and
  firmware images are never written automatically.

Read `troubleshooting.md` when the phone does not appear, or when a flash
fails.
