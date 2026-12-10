# Troubleshooting

Read the LOGS tab first. Every command and its output is there, in order.
COPY REPORT makes a Markdown report with the serial redacted.

## The phone is not detected

The sidebar names the mode. Work from that.

**Nothing at all**

1. Use a data cable and a rear USB port, not a hub.
2. On the phone: Developer options → USB debugging on.
3. Pull the cable out, put it back, and accept the RSA prompt.
4. Windows Device Manager: an unknown device or a yellow mark means a driver
   problem. Install the phone maker's USB driver, or the Google USB driver for
   a Pixel.
5. SETTINGS → TOOLS shows whether adb and fastboot were found.

**UNAUTHORIZED**

The phone is connected but has not accepted this PC. Unlock it and tap
"Allow". Tick "Always allow from this computer".

**EDL / 9008**

The phone is in Emergency Download mode. SR Flasher cannot flash it. This mode
needs an authorised service flash.

## The phone is stuck

**Stuck in fastboot**

Press and hold Power for 10–20 seconds. If the phone returns to fastboot, use
REBOOT TO SYSTEM on the DEVICE tab.

**Stuck in a recovery boot loop**

DEVICE → ERASE MISC clears the pending "boot to recovery" command. Then
REBOOT TO SYSTEM.

**Bootloop after a flash**

1. Do not wipe again. A wipe rarely fixes a boot chain that does not match.
2. Connect in fastboot and read the slot health on the DEVICE tab.
3. Flash the same ROM again with CLEAN, or restore your backup.
4. If one slot fails, DEVICE → SWITCH SLOT can boot the other slot.
5. Last resort: the stock firmware package from the phone maker, flashed with
   its own tool. Do not flash a package built for another device.

**Recovery has no adb**

A recovery can report `recovery` with a closed shell. adb reboot cannot work
there. Use the recovery menu, or the phone's key combo, to reach the
bootloader.

## A flash failed

- **"fastboot did not confirm the write"** — no OKAY came back. Reflash the same
  image before you reboot. The partition may be partly written.
- **"write did not finish"** — the tool was stopped at the size-based timeout.
  Reconnect and reflash. Do not reboot first.
- **Locked bootloader** — unlock with the maker's method. Unlocking wipes the
  phone.
- **Anti-rollback warning** — the phone refuses older firmware. Flashing older
  firmware can brick it permanently. Stop.
- **Not enough free space** — extraction uses `%TEMP%`. Free space on that
  drive and retry.

## Restore and backups

Backups live in `Documents\SRFlasher\Backups\<serial>\`. Each image has a
`.sha256` file next to it. A restore refuses an image whose checksum does not
match.

A restore stops at the first failed partition and names what was written.
Reboot to recovery to verify.

## Sideload

- The app validates the zip before it touches the phone. A zip with no
  `payload.bin`, no `updater-script` and no `android-info.txt` is refused.
- A factory fastboot image is not a sideload package. Use the ROM tab.
- An unconfirmed transfer is reported as unconfirmed. Watch the phone screen
  and apply the package again if the installer is not running.

## Report a problem

Open an issue with:

- the About-card version,
- the phone model and codename,
- the step that failed,
- the COPY REPORT output (the serial is redacted).
