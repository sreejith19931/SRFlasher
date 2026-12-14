# Phone tests

Seven audit items are left. The code is in place for each one. Only a real
phone can prove it. Do these with the phone in your hand. Keep the LOGS tab
open, because most checks quote the log.

Do one test at a time. If a test fails, send back the lines named under
**Send back**.

## B1 — clean flash on an A/B phone

1. Connect an A/B phone in fastboot (bootloader).
2. Pick a ROM. Tick **wipe data before flash**.
3. Press **INSTALL ROM** and let it run.

**Pass:** the log shows the wipe completed, even when fastboot prints
`FAILED (remote: 'partition not found: cache')`, and the ROM is written.

**Send back:** the ten log lines around `Erasing 'cache'` and the wipe
verdict line.

## B2 — two phones in fastboot

1. Connect two phones, both in fastboot, to this PC.
2. Open SR Flasher and press **INSTALL ROM** with any ROM.

**Pass:** the app stops before the first write and asks you to keep one
phone only.

**Send back:** the exact sentence the app shows, and the `fastboot devices`
output with both phones attached.

## B18 — `twrp format data`

1. Boot the phone into TWRP.
2. In SR Flasher, open the format-data action and run it.

**Pass:** the app says **Data formatted** only when TWRP prints real success
text. An empty or unknown reply says it is unconfirmed.

**Send back:** what TWRP printed on the phone screen, and the log lines
after the command.

## B35 — the dashboard over wireless adb

1. Pair one phone over wireless adb.
2. Open the **DEVICE** tab and press refresh.

**Pass:** the ACTIVE SLOT, lock state and anti-rollback values are filled in,
not blank.

**Send back:** a screenshot of the DEVICE tab and the log lines for the
fastboot reads.

## I2 — the live suite

1. Connect one phone with USB debugging on.
2. In a terminal, run `SRFlasher.Tests\bin\Debug\SRFlasher.Tests.exe --live`.

**Pass:** the last line reads `passed, 0 failed, 0 skipped` and the run
exits with code 0.

**Send back:** the whole last block, from `LIVE RESULT` to the end.

## F2 — resume after a failed write

1. Start a flash of a ROM with several partitions.
2. Pull the cable during the write so one partition fails.
3. Plug it back in, keep it in fastboot, and answer **CONTINUE** to the
   resume question.

**Pass:** the log says it continues from the failed partition, writes only
the rest, and never erases data again.

**Send back:** the log from `[Resume]` to the end, and the resume question
text if it does not appear.

## F12 — read-back verify

1. Flash a ROM on a phone whose bootloader answers `fastboot fetch`.
2. Watch the log after each partition is written.

**Pass:** each written partition shows **VERIFIED** with a matching hash.
On a phone that refuses `fetch`, the log says **CANNOT VERIFY** and names the
refusal once.

**Send back:** the `[Verify]` lines, and `fastboot fetch boot test.img` run by
hand, so we can see what the bootloader prints.
