# Contributing to SR Flasher

Thanks for helping. A flashing tool lives or dies by the honesty of its
failure paths — contributions that make errors clearer, flows safer, or
device support wider are the most valuable ones.

## Ground rules

- **Safety first.** Every destructive action must state exactly what it
  touches, before it touches it. Prefer a warning + explicit confirmation
  over a clever default. Fail closed: if the app cannot show a consent
  dialog, it refuses to flash.
- **No new dependencies** unless discussed first. The project is a plain
  .NET Framework 4.8 WPF app (C# 7.3) on purpose — portable, small, and
  buildable without NuGet sprawl.
- **Plain language everywhere.** Errors are translated for humans;
  technical details go to the log, not the popup.
- **Testable logic stays pure.** Partition routing, version compares and
  naming rules live in `Utilities/*` classes free of device I/O and WPF,
  so `SRFlasher.Tests` can cover them without a device.

## Building

1. Visual Studio (or the Build Tools) with .NET Framework 4.8 targeting.
2. `msbuild SRFlasher/SRFlasher.csproj /p:Configuration=Release` — the
   Release target also assembles the portable zip.
3. Run the regression gate: build `SRFlasher.Tests` and run
   `SRFlasher.Tests.exe`. **Every PR must pass the gate** (it currently
   stands at 103 checks). If you added rule or routing logic, add tests.

## Reporting devices

The verified-device list grows from reports, not guesses. If you flashed
on a device not yet listed, open a **Device report** issue — honest
failures with logs are as valuable as success stories.

## Reporting bugs

Use the **Bug report** template. Include the log lines around the
failure: the original fastboot/adb output is what lets an error be
translated properly, and proper translation is most of a good fix.

## Style

- C# 7.3 — no switch expressions, no ranges, no nullable reference types.
- XAML: keep edits targeted; the layout is hand-tuned.
- Comments explain *why* a safety rule exists, not what the code does.
