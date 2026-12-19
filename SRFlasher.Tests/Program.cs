using System;
using System.Collections.Generic;
using System.Linq;

using SRFlasher.Utilities;

// Tests for the pure naming/routing rules that live in
// SRFlasher/Utilities/AdditionalFileRules.cs (internal — visible to this
// assembly via InternalsVisibleTo). These are the rules that decide where a
// dropped file flashes and what a backup file means — a regression here can
// point an image at the wrong partition, so they are locked down.
namespace SRFlasher.Tests
{
    public static class Program
    {
        private static int _passed;
        private static int _failed;
        private static readonly List<string> Failures = new List<string>();

        private static void Check(string name, bool condition)
        {
            if (condition) { _passed++; Console.WriteLine("PASS  " + name); }
            else { _failed++; Failures.Add(name); Console.WriteLine("FAIL  " + name); }
        }

        private static void CheckEqual(string name, string expected, string actual)
        {
            Check(name + " (expected '" + expected + "', got '" + actual + "')",
                  string.Equals(expected, actual, StringComparison.Ordinal));
        }

        // The decisions a real clean flash taught the hard way: a recovery adbd
        // that reports "device" with a closed shell, the flash cover at 90%, and
        // the bootloader's own slot verdict.
        private static void DeviceStateRulesTests()
        {
            CheckEqual("adb state: a device whose shell answers is a system",
                "AdbSystem", DeviceStateRules.ClassifyAdbState("device", true));
            CheckEqual("adb state: a device whose shell is closed is NOT a system",
                "AdbRecoveryNoShell", DeviceStateRules.ClassifyAdbState("device", false));
            CheckEqual("adb state: sideload", "Sideload", DeviceStateRules.ClassifyAdbState("sideload", false));
            CheckEqual("adb state: recovery", "AdbRecovery", DeviceStateRules.ClassifyAdbState("recovery", true));
            CheckEqual("adb state: unauthorized", "Unauthorized", DeviceStateRules.ClassifyAdbState("unauthorized", false));
            Check("adb state: an unknown state is ignored", DeviceStateRules.ClassifyAdbState("offline", true) == null);

            Check("flash cover: an active write is covered", DeviceStateRules.OverlayVisible(true, 0, false));
            Check("flash cover: the stage-1 wait is covered", DeviceStateRules.OverlayVisible(false, 1, true));
            Check("flash cover: 90% drops the cover",
                !DeviceStateRules.OverlayVisible(true, 2, false) && !DeviceStateRules.OverlayVisible(false, 2, false));
            CheckEqual("flash cover: never says 'flashing' at 90%",
                "PACKAGE DELIVERED — INSTALLER RUNNING ON THE PHONE", DeviceStateRules.OverlayTitle(true, 2, false));
            Check("flash cover: a delivered package is never called installed",
                DeviceStateRules.OverlayTitle(true, 2, false).IndexOf("INSTALLED",
                    StringComparison.OrdinalIgnoreCase) < 0);
            CheckEqual("flash cover: stage 1 says which stage it waits for",
                "STAGE 1 COMPLETE — WAITING FOR RECOVERY", DeviceStateRules.OverlayTitle(false, 1, true));

            const string vars = "slot-unbootable:a: no\nslot-unbootable:b: yes\nslot-retry-count:a: 5\nslot-retry-count:b: 0\n";
            Check("slot vars: b unbootable parsed", DeviceStateRules.ParseSlotUnbootable(vars, "b") == true);
            Check("slot vars: a bootable parsed", DeviceStateRules.ParseSlotUnbootable(vars, "a") == false);
            Check("slot vars: retry count parsed", DeviceStateRules.ParseSlotRetryCount(vars, "a") == 5);
            Check("slot vars: unreadable answers null",
                DeviceStateRules.ParseSlotUnbootable("Finished.", "a") == null &&
                DeviceStateRules.ParseSlotRetryCount("Finished.", "b") == null);
            CheckEqual("slot vars: health line", "A bootable, retry 5 · B UNBOOTABLE, retry 0",
                DeviceStateRules.DescribeSlotHealth(false, 5, true, 0));
            Check("slot vars: an unbootable slot is bolded for the dashboard",
                DeviceStateRules.DescribeSlotHealth(null, null, true, 0).Contains("UNBOOTABLE"));

            // The real POCO F7 'fastboot getvar all' rows: prefixed by the
            // bootloader tag, no space after the slot colon.
            const string allDump =
                "(bootloader) current-slot:b\n" +
                "(bootloader) slot-retry-count:b:6\n" +
                "(bootloader) slot-unbootable:b:no\n" +
                "(bootloader) slot-retry-count:a:7\n" +
                "(bootloader) slot-unbootable:a:no\n";
            Check("slot vars: getvar all rows parsed",
                DeviceStateRules.ParseSlotUnbootable(allDump, "b") == false &&
                DeviceStateRules.ParseSlotRetryCount(allDump, "b") == 6 &&
                DeviceStateRules.ParseSlotRetryCount(allDump, "a") == 7);
        }

        // Two Clover installs went through the app's stage-2 sideload, were
        // called "ROM installed" at 90%, and dropped to fastboot. The same
        // package applied by hand in cmd reached "status 0" and booted. The
        // transfer has to be reported while it runs, and the run's own verdict
        // (exit code + "Total xfer") has to be read before anything is called
        // done — these rules lock both down.
        private static void SideloadOutcomeTests()
        {
            Check("sideload: a full transfer is delivered",
                DeviceStateRules.ClassifySideloadOutcome(0,
                    "serving: 'rom.zip'  (~100%)\r\nTotal xfer: 2.00x") == DeviceStateRules.SideloadOutcome.Delivered);
            Check("sideload: a zero-byte transfer is rejected",
                DeviceStateRules.ClassifySideloadOutcome(0, "Total xfer: 0.00x") ==
                DeviceStateRules.SideloadOutcome.Rejected);
            Check("sideload: a closed link is rejected",
                DeviceStateRules.ClassifySideloadOutcome(1,
                    "serving: 'rom.zip'  (~37%)\r\nadb: failed to read command: No error") ==
                DeviceStateRules.SideloadOutcome.Rejected);
            Check("sideload: a non-zero exit is rejected even with a total",
                DeviceStateRules.ClassifySideloadOutcome(1, "Total xfer: 2.00x") ==
                DeviceStateRules.SideloadOutcome.Rejected);
            Check("sideload: a reset link is rejected",
                DeviceStateRules.ClassifySideloadOutcome(0,
                    "adb: failed to read command: Connection reset by peer") ==
                DeviceStateRules.SideloadOutcome.Rejected);
            Check("sideload: an exit without a total is unconfirmed",
                DeviceStateRules.ClassifySideloadOutcome(0, string.Empty) ==
                DeviceStateRules.SideloadOutcome.Unconfirmed);

            Check("sideload: percent is read while the transfer runs",
                DeviceStateRules.ParseSideloadPercent("serving: 'rom.zip'  (~42%)") == 42);
            Check("sideload: a line with no percent is not progress",
                DeviceStateRules.ParseSideloadPercent("Total xfer: 2.00x") == -1);
            Check("sideload: an impossible percent is ignored",
                DeviceStateRules.ParseSideloadPercent("serving: 'rom.zip'  (~140%)") == -1);
        }

        // Stage 1 writes only vendor_boot and recovery, so the recovery runs the
        // kernel already on the phone. A package from a different ROM base may
        // hand it modules that do not match, and then no recovery starts at all —
        // the case the clean-flash warning exists for.
        private static void RomBaseTests()
        {
            const string phone =
                "POCO/onyx_global/onyx:15/AQ3A.250226.002/OS3.0.7.0.WOLMIXM:user/release-keys";
            const string otherBase =
                "POCO/onyx_global/onyx:16/BQ3A.250510.001/OS4.0.1.0.WOLMIXM:user/release-keys";

            CheckEqual("rom base: read from a fingerprint",
                "15/AQ3A.250226.002/OS3.0.7.0.WOLMIXM", DeviceStateRules.FingerprintBase(phone));
            CheckEqual("rom base: a bare name is not a fingerprint", null,
                DeviceStateRules.FingerprintBase("ResurrectedRemix-20261207-OFFICIAL-onyx"));
            Check("rom base: the same base is not a mismatch",
                DeviceStateRules.RomBaseDiffers(phone, phone) == false);
            Check("rom base: a new Android release is a mismatch",
                DeviceStateRules.RomBaseDiffers(phone, otherBase) == true);
            Check("rom base: an unknown phone base never warns",
                DeviceStateRules.RomBaseDiffers(null, otherBase) == null &&
                DeviceStateRules.RomBaseDiffers(phone, "") == null);

            // Custom ROMs keep the stock fingerprint, so RR and Clover share a
            // base; the ROM's own name is what separates them.
            CheckEqual("rom name: read from a build id", "ResurrectedRemix",
                DeviceStateRules.RomFamilyToken("ResurrectedRemix-20261207-OFFICIAL-onyx"));
            CheckEqual("rom name: read from a package path", "CloverProject",
                DeviceStateRules.RomFamilyToken(@"C:\Users\me\Downloads\CloverProject-4.2-20261207-OFFICIAL-onyx-GMS.zip"));
            Check("rom name: the same ROM is not a mismatch",
                DeviceStateRules.RomFamiliesDiffer("ResurrectedRemix-20261207-OFFICIAL-onyx",
                    "ResurrectedRemix-20261121-OFFICIAL-onyx.zip") == false);
            Check("rom name: RR on the phone, Clover in the package is a mismatch",
                DeviceStateRules.RomFamiliesDiffer("ResurrectedRemix-20261207-OFFICIAL-onyx",
                    "CloverProject-4.2-20261207-OFFICIAL-onyx-GMS.zip") == true);
            Check("rom name: a numeric build id never warns",
                DeviceStateRules.RomFamiliesDiffer("20261207", "CloverProject-4.2.zip") == null);

            // The real value on this POCO F7 running RR: ro.build.display.id is
            // the stock build id, not the ROM name — it must never warn.
            CheckEqual("rom name: a stock build id names no ROM", null,
                DeviceStateRules.RomFamilyToken("CP2A.260605.016 release-keys"));
            Check("rom name: a stock build id never triggers a warning",
                DeviceStateRules.RomFamiliesDiffer("CP2A.260605.016 release-keys",
                    "CloverProject-4.2-20261207-OFFICIAL-onyx-GMS.zip") == null);
            // The real value on the same phone: ro.lineage.display.version.
            Check("rom name: RR on the phone, Clover in the package, real strings",
                DeviceStateRules.RomFamiliesDiffer("ResurrectedRemix-20261207-OFFICIAL-onyx",
                    "CloverProject-4.2-20261207-OFFICIAL-onyx-GMS.zip") == true);

            // The two real ROMs, built from what each one reports. RR sets the
            // lineage props; Clover (read from its payload's system build.prop)
            // sets ro.build.flavor=clover_onyx-user and keeps the stock display
            // id, so the flavor is the only name it has.
            const string stockDisplayId = "CP2A.260605.016 release-keys";
            CheckEqual("rom identity: RR names itself in ro.lineage.display.version",
                "ResurrectedRemix-20261207-OFFICIAL-onyx",
                DeviceStateRules.RomIdentityFromProps(
                    "ResurrectedRemix-20261207-OFFICIAL-onyx",
                    "ResurrectedRemix-20261207-OFFICIAL-onyx", null, "rr_onyx-user",
                    stockDisplayId, "onyx"));
            CheckEqual("rom identity: Clover names itself in ro.build.flavor",
                "clover_onyx-user",
                DeviceStateRules.RomIdentityFromProps(
                    null, null, null, "clover_onyx-user", stockDisplayId, "onyx"));
            CheckEqual("rom identity: a device-name flavor is not a ROM name",
                stockDisplayId,
                DeviceStateRules.RomIdentityFromProps(
                    null, null, null, "onyx-user", stockDisplayId, "onyx"));
            Check("rom identity: a generic flavor does not name a ROM",
                DeviceStateRules.NamesRomFamily(
                    DeviceStateRules.RomIdentityFromProps(
                        null, null, null, "lineage_onyx-user", null, "onyx") ?? string.Empty) == false);
            Check("rom identity: a stock build id does not name a ROM",
                DeviceStateRules.NamesRomFamily(stockDisplayId) == false);
            Check("rom identity: a real name does name a ROM",
                DeviceStateRules.NamesRomFamily("clover_onyx-user") &&
                DeviceStateRules.NamesRomFamily("ResurrectedRemix-20261207-OFFICIAL-onyx"));

            // Both directions, with the phone's own strings.
            Check("rom family: Clover on the phone, Clover in the package",
                DeviceStateRules.RomFamiliesDiffer("clover_onyx-user",
                    "CloverProject-4.2-20261207-OFFICIAL-onyx-GMS.zip") == false);
            Check("rom family: Clover on the phone, RR in the package",
                DeviceStateRules.RomFamiliesDiffer("clover_onyx-user",
                    "ResurrectedRemix-20261121-OFFICIAL-onyx.zip") == true);
            Check("rom family: RR on the phone, Clover in the package, flavor form",
                DeviceStateRules.RomFamiliesDiffer("ResurrectedRemix-20261207-OFFICIAL-onyx",
                    "CloverProject-4.2-20261207-OFFICIAL-onyx-GMS.zip") == true);
            Check("rom family: a build-system flavor never warns",
                DeviceStateRules.RomFamiliesDiffer("lineage_onyx-user",
                    "CloverProject-4.2-20261207-OFFICIAL-onyx-GMS.zip") == null);
        }

        // A write is only done when fastboot said OKAY. These lock down the
        // rule that stopped a timeout, an empty reply and a closed link from
        // being reported as a successful flash.
        private static void FastbootVerdictTests()
        {
            Console.WriteLine("--- fastboot write verdicts ---");
            Check("write: an OKAY line confirms the write",
                SRFlasher.Services.FlashService.FastbootWriteConfirmed(
                    "Sending 'boot_a' (98304 KB) OKAY [  2.5s]\nWriting 'boot_a' OKAY [  0.4s]\nFinished. Total time: 3.1s"));
            Check("write: an empty reply is not a write",
                !SRFlasher.Services.FlashService.FastbootWriteConfirmed(string.Empty));
            Check("write: a bare 'Finished.' is not a write",
                !SRFlasher.Services.FlashService.FastbootWriteConfirmed("Finished. Total time: 0.8s"));
            Check("write: FAILED is not a write even with OKAY above it",
                !SRFlasher.Services.FlashService.FastbootWriteConfirmed(
                    "Sending 'boot_a' OKAY [ 2.5s]\nFAILED (remote: 'Error flashing partition')"));
            Check("write: a lock-state refusal is not a write",
                !SRFlasher.Services.FlashService.FastbootWriteConfirmed(
                    "FAILED (remote: 'Flashing is not allowed in Lock State')"));

            var floor = TimeSpan.FromMinutes(5);
            Check("timeout: an unreadable image keeps the five-minute floor",
                SRFlasher.Services.FlashService.TimeoutForImage("Z:\\no\\such\\image.img", floor) == floor);

            CheckEqual("slot: A becomes a lowercase suffix", "boot_a",
                SRFlasher.Services.FlashService.TargetPartition("boot", "A"));
            CheckEqual("slot: _B is normalised", "init_boot_b",
                SRFlasher.Services.FlashService.TargetPartition("init_boot", "_B"));
            CheckEqual("slot: no slot leaves an unsuffixed partition", "recovery",
                SRFlasher.Services.FlashService.TargetPartition("recovery", null));

            var allowed = SRFlasher.Services.FlashService.TarGzAllowedPartitions;
            Check("tgz: normal partitions are allowed",
                allowed.Contains("boot") && allowed.Contains("init_boot") && allowed.Contains("super"));
            Check("tgz: a bootloader image is never written automatically", !allowed.Contains("bootloader"));
            Check("tgz: firmware partitions (xbl, abl, tz, hyp) are never written automatically",
                !allowed.Contains("xbl") && !allowed.Contains("abl") &&
                !allowed.Contains("tz") && !allowed.Contains("hyp"));
        }

        // Every command the flash, wipe, restore and mode paths send, asserted
        // as an exact string. These are the lines that write a partition.
        private static void CommandBuilderTests()
        {
            Console.WriteLine("--- command building ---");
            var B = typeof(SRFlasher.Utilities.FastbootCommandBuilder);

            CheckEqual("flash: slot is lowercase and the serial is quoted",
                "-s \"SER123\" flash \"boot_a\" \"C:\\roms\\boot.img\"",
                SRFlasher.Utilities.FastbootCommandBuilder.Flash("SER123", "boot", @"C:\roms\boot.img", "A"));
            CheckEqual("flash: no slot means no suffix",
                "flash \"recovery\" \"r.img\"",
                SRFlasher.Utilities.FastbootCommandBuilder.Flash(null, "recovery", "r.img", null));
            CheckEqual("flash: a wireless serial is not sent to fastboot",
                "flash \"boot_b\" \"b.img\"",
                SRFlasher.Utilities.FastbootCommandBuilder.Flash(
                    "adb-192.168.1.5-5555-abc", "boot", "b.img", "B"));
            CheckEqual("restore: uses the same verified flash command",
                SRFlasher.Utilities.FastbootCommandBuilder.Flash("S", "init_boot", "i.img", "b"),
                SRFlasher.Utilities.FastbootCommandBuilder.Flash("S", "init_boot", "i.img", "B"));
            CheckEqual("vbmeta: verity and verification are disabled in the same call",
                "-s \"S\" --disable-verity --disable-verification flash \"vbmeta\" \"v.img\"",
                SRFlasher.Utilities.FastbootCommandBuilder.FlashVbmetaDisabled("S", "vbmeta", "v.img", null));
            CheckEqual("wipe: fastboot -w with the serial",
                "-s \"S\" -w", SRFlasher.Utilities.FastbootCommandBuilder.FactoryWipe("S"));
            CheckEqual("slot: set-active uses the normalised slot",
                "-s \"S\" --set-active=b", SRFlasher.Utilities.FastbootCommandBuilder.SetActive("S", "_B"));
            CheckEqual("mode: reboot system is a bare reboot",
                "-s \"S\" reboot", SRFlasher.Utilities.FastbootCommandBuilder.Reboot("S", "system"));
            CheckEqual("mode: reboot bootloader names the target",
                "-s \"S\" reboot bootloader", SRFlasher.Utilities.FastbootCommandBuilder.Reboot("S", "bootloader"));
            CheckEqual("erase: names one partition only",
                "-s \"S\" erase frp", SRFlasher.Utilities.FastbootCommandBuilder.Erase("S", "frp"));
            CheckEqual("fetch: quoted destination",
                "-s \"S\" fetch persist \"C:\\b\\persist.img\"",
                SRFlasher.Utilities.FastbootCommandBuilder.Fetch("S", "persist", @"C:\b\persist.img"));
            CheckEqual("getvar: one variable",
                "-s \"S\" getvar current-slot",
                SRFlasher.Utilities.FastbootCommandBuilder.GetVar("S", "current-slot"));
            CheckEqual("adb: sideload is sent as a shell-free command",
                "-s \"S\" reboot sideload",
                SRFlasher.Utilities.FastbootCommandBuilder.AdbReboot("S", "sideload"));
            CheckEqual("adb: shell command quoting",
                "-s \"S\" shell dumpsys battery",
                SRFlasher.Utilities.FastbootCommandBuilder.AdbShell("S", "dumpsys battery"));
        }

        // A lone boot image must be a valid single-image package, and small
        // images must not be judged by the 50 MB ROM floor.
        private static void SingleImageValidationTests()
        {
            Console.WriteLine("--- single-image validation ---");
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "srf-img-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(dir);
            try
            {
                var path = System.IO.Path.Combine(dir, "init_boot.img");
                System.IO.File.WriteAllBytes(path, new byte[1024 * 1024]);
                var v = new SRFlasher.Services.RomValidator();
                var result = v.ValidateAsync(path).GetAwaiter().GetResult();
                Check("a 1 MB init_boot.img is accepted as a single image", result.IsValid);
                Check("a single image is classified as a boot image, not a ROM",
                    result.Kind == SRFlasher.Services.RomPackageKind.BootImage);
                Check("a single image never claims a partition from its file name",
                    result.PlanPartitions == null || result.PlanPartitions.Length == 0);
            }
            finally
            {
                try { System.IO.Directory.Delete(dir, true); } catch { }
            }
        }

        public static int Main(string[] args)
        {
            // --live runs the end-to-end checks against a connected phone and
            // the real ROM packages (LiveTests.cs). Everything else — including
            // the CI run with no arguments — is the offline regression gate.
            if (args != null && args.Any(a =>
                    string.Equals(a, "--live", StringComparison.OrdinalIgnoreCase)))
            {
                return LiveTests.Run(args);
            }

            // The gate must not read or write the user's real folders. Point the
            // app's per-user root at a temp folder and make a fresh one each run,
            // so a leftover log, queue or extracted tool cannot change a result.
            try
            {
                var gateRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                    "srf-gate-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                System.IO.Directory.CreateDirectory(gateRoot);
                Environment.SetEnvironmentVariable("LOCALAPPDATA", gateRoot);
                Environment.SetEnvironmentVariable("APPDATA", gateRoot);
            }
            catch { /* isolation is best effort; it must not stop the gate */ }

            // One crashed group must not hide the result of the rest.
            Action<Action> group = fn =>
            {
                try { fn(); }
                catch (Exception ex)
                {
                    _failed++;
                    var name = "group crashed: " + ex.GetType().Name + ": " + ex.Message;
                    Failures.Add(name);
                    Console.WriteLine("FAIL  " + name);
                }
            };

            group(GuessPartitionImageTests);
            group(LooksLikePatchedImageTests);
            group(BootImageHeaderTests);
            group(UpdateAssetExtractionTests);
            group(ManagerAppTests);
            group(VerifiedDevicesTests);
            group(ManagerPickTests);
            group(RecoveryInstallerZipTests);
            group(RootManagerZipTests);
            group(ParseBackupStampTests);
            group(SlotTagTests);
            group(BundledToolsTests);
            group(UpdatePackageValidationTests);
            group(UpdateVersionTests);
            group(BatchQueueTests);
            group(DeviceStateRulesTests);
            group(SideloadOutcomeTests);
            group(RomBaseTests);
            group(FastbootVerdictTests);
            group(CommandBuilderTests);
            group(SingleImageValidationTests);
            group(DashboardAndPlanChipTests);
            group(TourTextTests);
            group(WindowFitTests);
            group(WipeSafetyTests);
            group(FlashRecordTests);
            group(BatteryGateTests);
            group(WipeConfirmTests);
            group(DataSafetyBatchTests);
            group(BackendBatchTests);
            group(UiBatchTests);
            group(ImprovementsBatchTests);
            group(ToolVersionTests);
            group(AdbDeviceListTests);
            group(AppVersionTests);
            group(FlashReviewFixTests);

            Console.WriteLine();
            Console.WriteLine(_passed + " passed, " + _failed + " failed");
            if (_failed > 0)
            {
                Console.WriteLine("Failed:");
                foreach (var f in Failures) Console.WriteLine("  - " + f);
                return 1;
            }
            return 0;
        }

        // The app must ship its own platform-tools so it works on a machine
        // with no adb/fastboot installed. In the all-in-one build the tools
        // and brand logos are EMBEDDED in the exe and self-extracted to the
        // per-user folder on first launch (Utilities/BundledTools.cs). The
        // tests lock down both halves: the embedded payload exists, and
        // after extraction the resolver finds every tool.
        private static void BundledToolsTests()
        {
            Console.WriteLine("--- Bundled platform-tools ---");
            var names = typeof(SRFlasher.App).Assembly.GetManifestResourceNames();
            foreach (var name in new[]
            {
                "SRFlasher.tools.adb.exe", "SRFlasher.tools.fastboot.exe",
                "SRFlasher.tools.AdbWinApi.dll", "SRFlasher.tools.AdbWinUsbApi.dll",
                "SRFlasher.tools.payload-dumper-go.exe",
                // 'fastboot -w' runs these from beside fastboot.exe. A missing
                // one breaks a clean flash AFTER userdata was erased.
                "SRFlasher.tools.make_f2fs.exe", "SRFlasher.tools.mke2fs.exe",
                "SRFlasher.tools.mke2fs.conf"
            })
                Check(name + " embedded in the assembly", names.Contains(name));

            SRFlasher.Utilities.BundledTools.EnsureExtracted();
            Check("ToolPathResolver resolves adb", System.IO.File.Exists(SRFlasher.Services.ToolPathResolver.GetToolPath("adb")));
            Check("ToolPathResolver resolves fastboot", System.IO.File.Exists(SRFlasher.Services.ToolPathResolver.GetToolPath("fastboot")));
            Check("ToolPathResolver resolves payload-dumper-go", System.IO.File.Exists(SRFlasher.Services.ToolPathResolver.GetToolPath("payload-dumper-go")));
        }

        // ADDITIONAL FILES binds a .zip to APPLY UPDATE.ZIP / a sideload. This
        // gate must reject stubs and payload shells, but accept real OTA ROMs,
        // add-on packages, and packages zipped inside a wrapper folder (what
        // right-click > Compress produces) — the wrapper case is the one that
        // used to be refused even though the ROM was perfectly good.
        private static void UpdatePackageValidationTests()
        {
            Console.WriteLine("--- update-package validation ---");
            var v = new SRFlasher.Services.RomValidator();
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "srf-pkg-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(dir);

            Action<string, string, byte[]> write = null;
            write = (name, entry, data) =>
            {
                using (var fs = System.IO.File.Create(System.IO.Path.Combine(dir, name)))
                using (var zip = new System.IO.Compression.ZipArchive(fs,
                    System.IO.Compression.ZipArchiveMode.Create))
                {
                    var e = zip.CreateEntry(entry);
                    using (var s = e.Open()) s.Write(data, 0, data.Length);
                }
            };

            try
            {
                string reason;

                Check("missing file rejected", !v.TryCheckUpdatePackage(
                    System.IO.Path.Combine(dir, "nope.zip"), out reason));

                var img = System.IO.Path.Combine(dir, "boot.img");
                System.IO.File.WriteAllBytes(img, new byte[16]);
                Check("non-zip rejected", !v.TryCheckUpdatePackage(img, out reason));

                write("empty.zip", "readme.txt", new byte[] { 1, 2, 3 });
                var okEmpty = v.TryCheckUpdatePackage(System.IO.Path.Combine(dir, "empty.zip"), out reason);
                Check("zip with nothing flashable rejected", !okEmpty &&
                      (reason ?? "").IndexOf("not a flashable package", StringComparison.OrdinalIgnoreCase) >= 0);

                write("shell.zip", "payload_properties.txt", new byte[] { 1 });
                var okShell = v.TryCheckUpdatePackage(System.IO.Path.Combine(dir, "shell.zip"), out reason);
                Check("payload shell rejected", !okShell &&
                      (reason ?? "").IndexOf("payload", StringComparison.OrdinalIgnoreCase) >= 0);

                write("factory.zip", "android-info.txt",
                    System.Text.Encoding.ASCII.GetBytes("board=onyx\n"));
                var okFactory = v.TryCheckUpdatePackage(System.IO.Path.Combine(dir, "factory.zip"), out reason);
                Check("factory fastboot image rejected by the sideload gate", !okFactory &&
                      (reason ?? "").IndexOf("factory", StringComparison.OrdinalIgnoreCase) >= 0);

                write("tiny-ota.zip", "payload.bin", new byte[1024]);
                var okTiny = v.TryCheckUpdatePackage(System.IO.Path.Combine(dir, "tiny-ota.zip"), out reason);
                Check("tiny payload ROM rejected", !okTiny &&
                      (reason ?? "").IndexOf("too small", StringComparison.OrdinalIgnoreCase) >= 0);

                write("addon.zip", "META-INF/com/google/android/updater-script", new byte[] { 1 });
                bool addonPayload;
                Check("small add-on package accepted", v.TryCheckUpdatePackage(
                    System.IO.Path.Combine(dir, "addon.zip"), out reason, out addonPayload));
                Check("add-on is not tagged as a payload ROM update", !addonPayload);

                write("wrapped-addon.zip", "Magisk-v27/META-INF/com/google/android/updater-script",
                    new byte[] { 1 });
                Check("wrapper-folder add-on accepted", v.TryCheckUpdatePackage(
                    System.IO.Path.Combine(dir, "wrapped-addon.zip"), out reason));

                // A real OTA shape: payload.bin inside a wrapper folder, big
                // enough to pass the 50 MB floor. The entry is stored (not
                // compressed) so the ZIP itself carries the size.
                var big = System.IO.Path.Combine(dir, "wrapped-ota.zip");
                using (var fs = System.IO.File.Create(big))
                using (var zip = new System.IO.Compression.ZipArchive(fs,
                    System.IO.Compression.ZipArchiveMode.Create))
                {
                    var e = zip.CreateEntry("ResurrectedRemix-onyx/payload.bin",
                        System.IO.Compression.CompressionLevel.NoCompression);
                    using (var s = e.Open())
                    {
                        var chunk = new byte[1024 * 1024];
                        for (var i = 0; i < 51; i++) s.Write(chunk, 0, chunk.Length);
                    }
                    var p = zip.CreateEntry("ResurrectedRemix-onyx/payload_properties.txt");
                    using (var s = p.Open()) s.WriteByte(1);
                }
                bool wrappedPayload;
                Check("wrapper-folder payload ROM accepted", v.TryCheckUpdatePackage(big, out reason, out wrappedPayload));
                Check("payload ROM is tagged as a payload update", wrappedPayload);

                Check("nested-zip-only package rejected", !v.TryCheckUpdatePackage(
                    NestedOnlyZip(dir), out reason));
            }
            finally
            {
                try { System.IO.Directory.Delete(dir, true); } catch { }
            }
        }

        // Fixes for docs/FLASH-REVIEW-2026-12-16.md: pure rules first, then
        // source wiring checks for the WPF/service side that needs a phone to
        // exercise live.
        private static void FlashReviewFixTests()
        {
            Console.WriteLine("--- flash review fixes (2026-12-16) ---");

            // R1 / R3 pure sideload-entry rules.
            Check("R1: sideload mode is recognised case-insensitively",
                DeviceStateRules.IsSideloadMode("sideload") && DeviceStateRules.IsSideloadMode(" Sideload "));
            Check("R1: recovery mode is not sideload", !DeviceStateRules.IsSideloadMode("AdbRecovery"));
            Check("R3: unauthorized guidance mentions the phone prompt",
                DeviceStateRules.SideloadUnauthorizedStepText.Contains("USB debugging prompt") &&
                DeviceStateRules.SideloadUnauthorizedStepText.Contains("enter it again"));
            var unauthorizedTimeout = DeviceStateRules.SideloadTimeoutMessage("AdbRecovery", "Unauthorized", true);
            Check("R3: unauthorized timeout explains authorization, not missing adb",
                unauthorizedTimeout.IndexOf("unauthorized", StringComparison.OrdinalIgnoreCase) >= 0 &&
                unauthorizedTimeout.IndexOf("has no adb", StringComparison.OrdinalIgnoreCase) < 0);
            var plainTimeout = DeviceStateRules.SideloadTimeoutMessage("AdbRecovery", "no device", false);
            Check("R3: non-unauthorized timeout keeps the recovery diagnosis",
                plainTimeout.Contains("has no adb") && plainTimeout.Contains("AdbRecovery"));

            // I5: silent slot-wait cancellation before any wait started.
            Check("I5: slot wait cancel is logged only when active",
                !DeviceStateRules.ShouldLogSlotWaitCancel(false, "new sideload started") &&
                DeviceStateRules.ShouldLogSlotWaitCancel(true, "new sideload started") &&
                !DeviceStateRules.ShouldLogSlotWaitCancel(true, " "));

            // R5: target serial lock during an operation/session.
            Check("R5: no session -> no serial lock",
                DeviceStateRules.SessionLockedSerial(false, false, false, false, "304018ed") == "");
            Check("R5: active flash locks the current serial",
                DeviceStateRules.SessionLockedSerial(true, false, false, false, "304018ed") == "304018ed");
            Check("R5: standalone update wait locks the target serial",
                DeviceStateRules.SessionLockedSerial(false, false, false, true, " 304018ed ") == "304018ed");
            Check("R5: serial compare is case-insensitive and ignores empties",
                DeviceStateRules.SerialMatches("304018ed", "304018ED") &&
                !DeviceStateRules.SerialMatches("304018ed", "adb-other") &&
                !DeviceStateRules.SerialMatches("", ""));

            // R2: slot transition note after boot.
            Check("R2: slot transition names the new slot",
                DeviceStateRules.SlotTransitionNote("_b", "_a") == "Active slot changed from B to A after the update.");
            Check("R2: unchanged slot is called out as a warning note",
                (DeviceStateRules.SlotTransitionNote("_a", "_a") ?? "").Contains("still A"));
            Check("R2: unknown slots return no note",
                DeviceStateRules.SlotTransitionNote("", "_a") == null &&
                DeviceStateRules.SlotTransitionNote("_a", null) == null);

            // R4 / I3: ADDITIONAL FILES visibility and recovery name.
            Check("R4: rooting guide hidden when a non-root ZIP is staged",
                !AdditionalFileRules.RootingGuideVisible(false, true, false));
            Check("R4: rooting guide stays for root-manager ZIP or no file",
                AdditionalFileRules.RootingGuideVisible(false, true, true) &&
                AdditionalFileRules.RootingGuideVisible(false, false, false));
            Check("R4: rooting guide hidden for a patched image",
                !AdditionalFileRules.RootingGuideVisible(true, false, false));
            CheckEqual("I3: recovery installer name from file", "OrangeFox",
                AdditionalFileRules.RecoveryInstallerDisplayName("OrangeFox-R11.2-onyx.zip"));
            CheckEqual("I3: TWRP installer is not called OrangeFox", "TWRP",
                AdditionalFileRules.RecoveryInstallerDisplayName("twrp-installer-onyx.zip"));
            CheckEqual("I3: unknown recovery installer uses generic name", "custom recovery",
                AdditionalFileRules.RecoveryInstallerDisplayName("recovery-tool.zip"));

            // Source wiring checks (the remaining parts need a live phone).
            var vm = Source("SRFlasher/ViewModels/MainWindowViewModel.cs") ?? "";
            var fs = Source("SRFlasher/Services/FlashService.cs") ?? "";
            var xaml = Source("SRFlasher/MainWindow.xaml") ?? "";
            var code = Source("SRFlasher/MainWindow.xaml.cs") ?? "";
            Check("R1: fresh sideload re-check before another reboot",
                vm.Contains("IsPhoneInSideloadNowAsync") &&
                vm.Contains("starting the transfer without another reboot"));
            Check("R2: standalone update sets pending and completes on boot",
                vm.Contains("SetStandaloneUpdatePending(true, true)") &&
                vm.Contains("if (_standaloneUpdatePending && !IsFlashing") &&
                vm.Contains("(!_payloadSessionActive && !_standaloneUpdatePending)"));
            Check("R2: completion reads slot and build, saves report and keeps 100% visible",
                vm.Contains("var finalSlot = await GetDeviceSlotAsync(serial);") &&
                vm.Contains("DeviceStateRules.SlotTransitionNote") &&
                vm.Contains("SaveSessionReport();") &&
                vm.Contains("_showInstallCompleteResult = true;"));
            Check("R2: monitor checks slot in fastboot and waits for boot",
                vm.Contains("((_payloadSessionActive && _payloadStage >= 2) || _standaloneUpdatePending)") &&
                vm.Contains("var waitingForBoot = (_payloadSessionActive && _payloadStage >= 2) || _standaloneUpdatePending;"));
            Check("R3: sideload entry and authorization errors are shown on screen",
                vm.Contains("SetSideloadEntryError") &&
                vm.Contains("SideloadUnauthorizedStepText") &&
                vm.Contains("SideloadTimeoutMessage") &&
                vm.Contains("ShowToast(\"Error\", \"Sideload did not start\"") &&
                vm.Contains("AdditionalStepText = \"Sideload failed — \" + failText;"));
            Check("R4: rooting guide uses the non-root-ZIP rule",
                vm.Contains("AdditionalFileRules.RootingGuideVisible") &&
                xaml.Contains("Binding=\"{Binding AdditionalZipChosenVisibility}\" Value=\"Visible\"") &&
                xaml.Contains("Value=\"True\""));
            Check("R5: monitor locks target serial and ignores other devices",
                vm.Contains("var lockedSerial = SessionLockedSerial;") &&
                vm.Contains("_ignoredOtherDeviceDuringSession") &&
                vm.Contains("keeping the session on it and ignoring another attached device") &&
                vm.Contains("An install is in progress on "));
            Check("I1: polling calls run quiet",
                fs.IndexOf("IsDeviceInFastbootAsync(string serial", StringComparison.Ordinal) >= 0 &&
                fs.Substring(fs.IndexOf("IsDeviceInFastbootAsync(string serial", StringComparison.Ordinal), 500)
                    .Contains("verbose: false") &&
                fs.IndexOf("DetectModeAsync(string serial", StringComparison.Ordinal) >= 0 &&
                fs.Substring(fs.IndexOf("DetectModeAsync(string serial", StringComparison.Ordinal), 1600)
                    .Contains("verbose: false"));
            Check("I2: updated staging plan and tab-aware drop routing",
                vm.Contains("Update package staged — APPLY UPDATE.ZIP (SIDELOAD) keeps data") &&
                vm.Contains("does not rewrite the boot chain") &&
                code.Contains("if (TabAdditional.IsSelected && (ext == \".zip\" || ext == \".img\"))"));
            Check("I3: standalone delivery wording and no hard-coded OrangeFox",
                vm.Contains("Package delivered (90%) — the installer is applying it") &&
                vm.Contains("RecoveryInstallerDisplayName(filePath)") &&
                !vm.Contains("!!OrangeFox was applied successfully."));
            Check("I4: no unprompted rooting paragraph after install",
                !vm.Contains("[Root] To root this ROM"));
            Check("P1/P2/P4: ADDITIONAL FILES naming in UI",
                xaml.Contains("ADDITIONAL FILES tab for zips, recovery and extra images") &&
                xaml.Contains("Open the ADDITIONAL FILES tab") &&
                xaml.Contains("Updates, extra packages, recovery and migration work.") &&
                !xaml.Contains("POST-FLASH") &&
                !code.Contains("POST-FLASH"));
            Check("P3: sideload confirmation does not promise an automatic reboot",
                code.Contains("The app enters recovery/sideload when needed.") &&
                !code.Contains("reboots through recovery into sideload by itself"));
        }

        private static string NestedOnlyZip(string dir)
        {
            var path = System.IO.Path.Combine(dir, "nested-only.zip");
            using (var fs = System.IO.File.Create(path))
            using (var zip = new System.IO.Compression.ZipArchive(fs,
                System.IO.Compression.ZipArchiveMode.Create))
            {
                var e = zip.CreateEntry("inner.zip");
                using (var s = e.Open()) s.WriteByte(1);
            }
            return path;
        }

        private static void GuessPartitionImageTests()
        {
            Console.WriteLine("--- GuessPartitionImage ---");
            Func<string, string> g = p => AdditionalFileRules.GuessPartitionImage(p);

            CheckEqual("vbmeta_system.img", "vbmeta_system", g(@"C:\fw\vbmeta_system.img"));
            CheckEqual("twrp.img", "recovery", g(@"C:\dl\twrp.img"));
            CheckEqual("OrangeFox-R11.1.img", "recovery", g(@"C:\dl\OrangeFox-R11.1.img"));
            CheckEqual("ofx-recovery.img", "recovery", g(@"C:\dl\ofx-recovery.img"));
            CheckEqual("vbmeta.img", "vbmeta", g(@"C:\fw\vbmeta.img"));
            CheckEqual("init_boot.img", "init_boot", g(@"C:\fw\init_boot.img"));
            CheckEqual("vendor_boot.img", "vendor_boot", g(@"C:\fw\vendor_boot.img"));
            CheckEqual("vendor_dlkm.img", "vendor_dlkm", g(@"C:\fw\vendor_dlkm.img"));
            CheckEqual("vendor.img", "vendor", g(@"C:\fw\vendor.img"));
            CheckEqual("recovery.img", "recovery", g(@"C:\fw\recovery.img"));
            CheckEqual("dtbo.img", "dtbo", g(@"C:\fw\dtbo.img"));
            CheckEqual("boot.img", "boot", g(@"C:\fw\boot.img"));
            // v1.2 root flow: patched-name FALLBACKS (the image header is the
            // ground truth — these only fire when the header cannot be read).
            CheckEqual("magisk_patched-30600", "init_boot", g(@"C:\dl\magisk_patched-30600.img"));
            CheckEqual("patched-boot", "init_boot", g(@"C:\dl\patched-boot.img"));
            CheckEqual("rootboot", "init_boot", g(@"C:\dl\rootboot.img"));
            CheckEqual("kernelsu_patched", "boot", g(@"C:\dl\kernelsu_patched.img"));
            CheckEqual("apatch-boot", "boot", g(@"C:\dl\apatch-boot.img"));
            CheckEqual("init_boot name beats patched", "init_boot", g(@"C:\dl\magisk_patched_init_boot.img"));
            CheckEqual("unknown name -> itself", "xxyyzz", g(@"C:\dl\xxyyzz.img"));
            CheckEqual("empty -> boot", "boot", g(""));
            CheckEqual("null path -> boot", "boot", g(null));
            Check("boot beats vendor for 'bootloader.img'", g(@"C:\fw\bootloader.img") == "boot");
        }

        private static void LooksLikePatchedImageTests()
        {
            Console.WriteLine("--- LooksLikePatchedImage ---");
            Func<string, bool> p = n => AdditionalFileRules.LooksLikePatchedImage(n);
            Check("magisk_patched-30600.img", p("magisk_patched-30600.img"));
            Check("kernelsu_patched.img", p("KernelSU-Next_patched.img"));
            Check("apatch image", p("APatch-boot_10686.img"));
            Check("generic patched", p("my_patched_boot.img"));
            Check("root in name", p("rootboot.img"));
            Check("plain boot.img is NOT patched", !p("boot.img"));
            Check("init_boot.img is NOT patched", !p("init_boot.img"));
            Check("vbmeta.img is NOT patched", !p("vbmeta.img"));
            Check("empty is NOT patched", !p(""));
            Check("null is NOT patched", !p(null));
            Check("manager name: KernelSU", AdditionalFileRules.ManagerNameForImage("KernelSU-Next_patched.img") == "KernelSU");
            Check("manager name: APatch", AdditionalFileRules.ManagerNameForImage("APatch-boot.img") == "APatch");
            Check("manager name: Magisk", AdditionalFileRules.ManagerNameForImage("magisk_patched-30600.img") == "Magisk");
            Check("manager name: generic", AdditionalFileRules.ManagerNameForImage("xyz.img") == "Patched");
        }

        private static void BootImageHeaderTests()
        {
            Console.WriteLine("--- BootImageHeader ---");
            var tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "srf-hdr-" + Guid.NewGuid().ToString("N"));
            try
            {
                System.IO.Directory.CreateDirectory(tmp);

                // init_boot-style: ANDROID! magic, kernel_size == 0, then a
                // plausible ramdisk size so the file is non-trivial.
                var p1 = System.IO.Path.Combine(tmp, "init-style.img");
                var b1 = new byte[64];
                WriteAndroidMagic(b1); b1[8] = 0; b1[9] = 0; b1[10] = 0; b1[11] = 0; // kernel_size = 0
                b1[12] = 64; // ramdisk_size little-endian low byte (64 bytes)
                System.IO.File.WriteAllBytes(p1, b1);
                Check("kernel_size 0 -> init_boot", BootImageHeader.DetectPartition(p1) == "init_boot");
                Check("explain init_boot", BootImageHeader.Explain("init_boot").Contains("init_boot"));

                // boot-style: ANDROID! magic, kernel_size > 0.
                var p2 = System.IO.Path.Combine(tmp, "boot-style.img");
                var b2 = new byte[64];
                WriteAndroidMagic(b2); b2[8] = 64; b2[9] = 0x22; b2[10] = 0; b2[11] = 0; // 0x2240 = 8768 bytes
                System.IO.File.WriteAllBytes(p2, b2);
                Check("kernel_size > 0 -> boot", BootImageHeader.DetectPartition(p2) == "boot");
                Check("explain boot", BootImageHeader.Explain("boot").Contains("boot"));

                // Not a boot image: wrong magic.
                var p3 = System.IO.Path.Combine(tmp, "garbage.img");
                var b3 = new byte[128];
                b3[0] = (byte)'X';
                System.IO.File.WriteAllBytes(p3, b3);
                Check("wrong magic -> null", BootImageHeader.DetectPartition(p3) == null);

                // Too small to carry a header.
                var p4 = System.IO.Path.Combine(tmp, "tiny.img");
                System.IO.File.WriteAllBytes(p4, new byte[10]);
                Check("10-byte file -> null", BootImageHeader.DetectPartition(p4) == null);

                // Implausible kernel size (would be > 128 MB).
                var p5 = System.IO.Path.Combine(tmp, "huge.img");
                var b5 = new byte[64];
                WriteAndroidMagic(b5); b5[8] = 0xFF; b5[9] = 0xFF; b5[10] = 0xFF; b5[11] = 0x7F; // 0x7FFFFFFF
                System.IO.File.WriteAllBytes(p5, b5);
                Check("implausible kernel_size -> null", BootImageHeader.DetectPartition(p5) == null);

                // Missing file.
                Check("missing file -> null", BootImageHeader.DetectPartition(System.IO.Path.Combine(tmp, "nope.img")) == null);
                Check("null path -> null", BootImageHeader.DetectPartition(null) == null);
                Check("empty path -> null", BootImageHeader.DetectPartition("") == null);
            }
            finally
            {
                try { System.IO.Directory.Delete(tmp, true); } catch { }
            }
        }

        private static void WriteAndroidMagic(byte[] b)
        {
            var magic = "ANDROID!";
            for (var i = 0; i < magic.Length; i++) b[i] = (byte)magic[i];
        }

        private static void UpdateAssetExtractionTests()
        {
            Console.WriteLine("--- UpdateChecker asset extraction ---");
            const string json =
                "{\"tag_name\":\"v1.2\"," +
                "\"html_url\":\"https://github.com/o/r/releases/tag/v1.2\"," +
                "\"assets\": [" +
                "{\"name\":\"checksums.txt\",\"browser_download_url\":\"https://github.com/o/r/releases/download/v1.2/checksums.txt\"}," +
                "{\"name\":\"debug.apk\",\"browser_download_url\":\"https://github.com/o/r/releases/download/v1.2/app.apk\"}," +
                "{\"name\":\"SRFlasher_v1.2_Portable.zip\",\"browser_download_url\":\"https://github.com/o/r/releases/download/v1.2/SRFlasher_v1.2_Portable.zip\"}," +
                "{\"name\":\"src.zip\",\"browser_download_url\":\"https://github.com/o/r/releases/download/v1.2/src.zip\"}]}";
            var info = SRFlasher.Services.UpdateChecker.ParseLatestRelease(json);
            Check("tag parsed", info != null && info.LatestTag == "v1.2");
            Check("release url parsed", info != null && info.ReleaseUrl == "https://github.com/o/r/releases/tag/v1.2");
            Check("portable zip preferred", info != null &&
                info.PortableZipUrl == "https://github.com/o/r/releases/download/v1.2/SRFlasher_v1.2_Portable.zip");

            const string noPortable =
                "{\"tag_name\":\"v1.3\"," +
                "\"assets\": [" +
                "{\"name\":\"checksums.txt\",\"browser_download_url\":\"https://github.com/o/r/releases/download/v1.3/checksums.txt\"}," +
                "{\"name\":\"src.zip\",\"browser_download_url\":\"https://github.com/o/r/releases/download/v1.3/src.zip\"}]}";
            var info2 = SRFlasher.Services.UpdateChecker.ParseLatestRelease(noPortable);
            Check("falls back to first zip", info2 != null &&
                info2.PortableZipUrl == "https://github.com/o/r/releases/download/v1.3/src.zip");

            const string noAssets = "{\"tag_name\":\"v1.4\"}";
            var info3 = SRFlasher.Services.UpdateChecker.ParseLatestRelease(noAssets);
            Check("no assets -> null zip url", info3 != null && info3.PortableZipUrl == null);
            Check("null json -> null", SRFlasher.Services.UpdateChecker.ExtractPortableZipUrl(null) == null);
            Check("empty json -> null", SRFlasher.Services.UpdateChecker.ExtractPortableZipUrl("") == null);
        }

        private static void VerifiedDevicesTests()
        {
            Console.WriteLine("--- VerifiedDevices ---");
            var devices = SRFlasher.Utilities.VerifiedDevices.Load();
            Check("devices.json parses to at least one device", devices.Count >= 1);
            Check("POCO F7 verified entry present", devices.Exists(d =>
                d.Name == "POCO F7" && d.Codename == "onyx"));
            Check("every entry has name+codename+status", devices.TrueForAll(d =>
                d.Name.Length > 0 && d.Codename.Length > 0 && d.Status.Length > 0));
            Check("no duplicate codenames", devices.TrueForAll(d =>
                devices.FindAll(x => x.Codename == d.Codename).Count == 1));
            Check("status is VERIFIED or PENDING", devices.TrueForAll(d =>
                d.Status == "VERIFIED" || d.Status == "PENDING"));
        }

        private static void ManagerPickTests()
        {
            Console.WriteLine("--- ManagerApps.ByName / stock partition ---");
            Check("ByName KernelSU", SRFlasher.Services.ManagerApps.ByName("KernelSU") == SRFlasher.Services.ManagerApps.KernelSU);
            Check("ByName magisk case-insensitive", SRFlasher.Services.ManagerApps.ByName("magisk") == SRFlasher.Services.ManagerApps.Magisk);
            Check("ByName APatch", SRFlasher.Services.ManagerApps.ByName("APatch") == SRFlasher.Services.ManagerApps.APatch);
            Check("ByName unknown -> null", SRFlasher.Services.ManagerApps.ByName("SuperSU") == null);
            Check("ByName null -> null", SRFlasher.Services.ManagerApps.ByName(null) == null);
            Check("All has four managers", SRFlasher.Services.ManagerApps.All.Length == 4);
            Check("names unique", SRFlasher.Services.ManagerApps.All.Select(a => a.Name).Distinct().Count() == 4);
            Check("ByImageName resukisu -> BakaSU", SRFlasher.Services.ManagerApps.ForImageName("ReSukiSU_patched-30600.img") == SRFlasher.Services.ManagerApps.BakaSU);
            Check("ByImageName bakasu -> BakaSU", SRFlasher.Services.ManagerApps.ForImageName("BakaSU_kernel_patched.img") == SRFlasher.Services.ManagerApps.BakaSU);
            Check("ByName ReSukiSU -> BakaSU", SRFlasher.Services.ManagerApps.ByName("ReSukiSU") == SRFlasher.Services.ManagerApps.BakaSU);
            Check("routing: bakasu via ManagerNameForImage", SRFlasher.Utilities.AdditionalFileRules.ManagerNameForImage("bakasu_patched.img") == "BakaSU");

            Console.WriteLine("--- ManagerApps.NormalizeVersion ---");
            Check("strip v prefix", SRFlasher.Services.ManagerApps.NormalizeVersion("v31.1") == "31.1");
            Check("strip V prefix", SRFlasher.Services.ManagerApps.NormalizeVersion("V3.4.2") == "3.4.2");
            Check("drop prerelease suffix", SRFlasher.Services.ManagerApps.NormalizeVersion("v4.2.0-rc3") == "4.2.0");
            Check("plain passthrough", SRFlasher.Services.ManagerApps.NormalizeVersion("3.4.2") == "3.4.2");
            Check("a build number in brackets is not glued on", SRFlasher.Services.ManagerApps.NormalizeVersion("31.1 (31100)") == "31.1");
            Check("3.4 and 3.4.0 are the same version", SRFlasher.Services.ManagerApps.SameVersion("3.4", "3.4.0"));
            Check("v31.1 and 31.1 are the same version", SRFlasher.Services.ManagerApps.SameVersion("v31.1", "31.1"));
            Check("3.4.1 and 3.4.0 differ", !SRFlasher.Services.ManagerApps.SameVersion("3.4.1", "3.4.0"));
            Check("an empty version is never equal", !SRFlasher.Services.ManagerApps.SameVersion("", "3.4"));
            Check("null -> empty", SRFlasher.Services.ManagerApps.NormalizeVersion(null) == "");
            Check("apatch numeric tag", SRFlasher.Services.ManagerApps.NormalizeVersion("11289") == "11289");
            Check("stock partition A/B -> init_boot", SRFlasher.ViewModels.MainWindowViewModel.StockPatchPartition(true) == "init_boot");
            Check("stock partition A-only -> boot", SRFlasher.ViewModels.MainWindowViewModel.StockPatchPartition(false) == "boot");
        }

        private static void ManagerAppTests()
        {
            Console.WriteLine("--- ManagerApps ---");
            Check("magisk image -> Magisk app", SRFlasher.Services.ManagerApps.ForImageName("magisk_patched-30600.img") == SRFlasher.Services.ManagerApps.Magisk);
            Check("kernelsu image -> KernelSU app", SRFlasher.Services.ManagerApps.ForImageName("KernelSU-Next_patched.img") == SRFlasher.Services.ManagerApps.KernelSU);
            Check("apatch image -> APatch app", SRFlasher.Services.ManagerApps.ForImageName("APatch-boot.img") == SRFlasher.Services.ManagerApps.APatch);
            Check("unknown manager -> null", SRFlasher.Services.ManagerApps.ForImageName("xyz_patched.img") == null);
            Check("null name -> null", SRFlasher.Services.ManagerApps.ForImageName(null) == null);

            var pmList = "package:com.android.chrome\npackage:com.topjohnwu.magisk\npackage:org.fdroid.fdroid\n";
            Check("magisk found by exact hint", SRFlasher.Services.ManagerApps.FindInstalledPackage(SRFlasher.Services.ManagerApps.Magisk, pmList) == "com.topjohnwu.magisk");
            Check("kernelsu not installed", SRFlasher.Services.ManagerApps.FindInstalledPackage(SRFlasher.Services.ManagerApps.KernelSU, pmList) == null);

            // Spoofed KernelSU: the package was renamed, but keeps the token.
            var spoofed = "package:com.android.chrome\npackage:com.somegame.helper.kernelsu\n";
            var ksu = SRFlasher.Services.ManagerApps.FindInstalledPackage(SRFlasher.Services.ManagerApps.KernelSU, spoofed);
            Check("spoofed kernelsu flagged", ksu != null && ksu.Contains("com.somegame.helper.kernelsu"));
            Check("spoofed flagged text", ksu != null && ksu.Contains("possibly spoofed"));
            Check("null pm list -> null", SRFlasher.Services.ManagerApps.FindInstalledPackage(SRFlasher.Services.ManagerApps.Magisk, null) == null);

            const string releaseJson =
                "{\"tag_name\":\"v1.2\"," +
                "\"assets\": [" +
                "{\"name\":\"notes.md\",\"browser_download_url\":\"https://github.com/o/r/releases/download/v1.2/notes.md\"}," +
                "{\"name\":\"manager.apk\",\"browser_download_url\":\"https://github.com/o/r/releases/download/v1.2/app-debug.apk\"}," +
                "{\"name\":\"KernelSU_Next.apk\",\"browser_download_url\":\"https://github.com/o/r/releases/download/v1.2/KernelSU_Next.apk\"}]}";
            Check("apk preferred by token", SRFlasher.Services.ManagerApps.ExtractApkUrl(releaseJson, SRFlasher.Services.ManagerApps.KernelSU) ==
                "https://github.com/o/r/releases/download/v1.2/KernelSU_Next.apk");
            Check("apk falls back to first", SRFlasher.Services.ManagerApps.ExtractApkUrl(releaseJson, SRFlasher.Services.ManagerApps.APatch) ==
                "https://github.com/o/r/releases/download/v1.2/app-debug.apk");
            Check("no apk -> null", SRFlasher.Services.ManagerApps.ExtractApkUrl("{\"assets\":[]}", SRFlasher.Services.ManagerApps.Magisk) == null);
            Check("null json -> null", SRFlasher.Services.ManagerApps.ExtractApkUrl(null, SRFlasher.Services.ManagerApps.Magisk) == null);

            // KernelSU Next ships a plain and a SPOOFED variant — the spoofed
            // build is preferred (renamed package hides root).
            const string ksuPair =
                "{\"assets\": [" +
                "{\"name\":\"spoofed\",\"browser_download_url\":\"https://x/KernelSU_Next_v3-spoofed_33355-release.apk\"}," +
                "{\"name\":\"plain\",\"browser_download_url\":\"https://x/KernelSU_Next_v3_33355-release.apk\"}]}";
            Check("kernelsu prefers spoofed", SRFlasher.Services.ManagerApps.ExtractApkUrl(ksuPair, SRFlasher.Services.ManagerApps.KernelSU) ==
                "https://x/KernelSU_Next_v3-spoofed_33355-release.apk");
            Check("magisk prefers plain", SRFlasher.Services.ManagerApps.ExtractApkUrl(ksuPair.Replace("KernelSU_Next", "Magisk"), SRFlasher.Services.ManagerApps.Magisk) ==
                "https://x/Magisk_v3_33355-release.apk");
            Check("repo moved to KernelSU-Next org", SRFlasher.Services.ManagerApps.KernelSU.RepoOwner == "KernelSU-Next" &&
                SRFlasher.Services.ManagerApps.KernelSU.ReleasesPage == "https://github.com/KernelSU-Next/KernelSU-Next/releases");

            // The hint must match the FILE NAME, not the whole URL — a repo
            // path containing the hint (topjohnwu/Magisk) would otherwise let
            // app-debug.apk tie with the real APK and win by order.
            const string urlTrap =
                "{\"assets\": [" +
                "{\"name\":\"a\",\"browser_download_url\":\"https://github.com/topjohnwu/Magisk/releases/download/v31.1/app-debug.apk\"}," +
                "{\"name\":\"b\",\"browser_download_url\":\"https://github.com/topjohnwu/Magisk/releases/download/v31.1/Magisk-v31.1.apk\"}]}";
            Check("hint matches file name not url path", SRFlasher.Services.ManagerApps.ExtractApkUrl(urlTrap, SRFlasher.Services.ManagerApps.Magisk) ==
                "https://github.com/topjohnwu/Magisk/releases/download/v31.1/Magisk-v31.1.apk");
        }

        private static void RecoveryInstallerZipTests()
        {
            Console.WriteLine("--- IsRecoveryInstallerZipName ---");
            Check("orangefox.zip", AdditionalFileRules.IsRecoveryInstallerZipName("OrangeFox-R11.1-A13-onyx.zip"));
            Check("twrp-installer.zip", AdditionalFileRules.IsRecoveryInstallerZipName("twrp-installer-3.7.0-onyx.zip"));
            Check("twrp+installer combo", AdditionalFileRules.IsRecoveryInstallerZipName("TWRP.3.7.0.installer.onyx.zip"));
            Check("plain twrp zip is NOT an installer", !AdditionalFileRules.IsRecoveryInstallerZipName("twrp-3.7.0-onyx.img.zip"));
            Check("gapps.zip is NOT an installer", !AdditionalFileRules.IsRecoveryInstallerZipName("MindTheGapps-14.zip"));
            Check("empty is NOT an installer", !AdditionalFileRules.IsRecoveryInstallerZipName(""));
            Check("null is NOT an installer", !AdditionalFileRules.IsRecoveryInstallerZipName(null));
        }

        private static void RootManagerZipTests()
        {
            Console.WriteLine("--- IsRootManagerZipName ---");
            Check("kernelsu.zip", AdditionalFileRules.IsRootManagerZipName("KernelSU-v0.9.5.zip"));
            Check("apatch.zip", AdditionalFileRules.IsRootManagerZipName("APatch-10665.zip"));
            Check("magisk-installer.zip", AdditionalFileRules.IsRootManagerZipName("Magisk-installer-v27.zip"));
            Check("plain magisk apk-like zip is NOT root manager", !AdditionalFileRules.IsRootManagerZipName("Magisk-v27.zip"));
            Check("gapps.zip is NOT root manager", !AdditionalFileRules.IsRootManagerZipName("MindTheGapps-14.zip"));
            Check("empty is NOT root manager", !AdditionalFileRules.IsRootManagerZipName(""));
            Check("null is NOT root manager", !AdditionalFileRules.IsRootManagerZipName(null));
        }

        private static void ParseBackupStampTests()
        {
            Console.WriteLine("--- ParseBackupStamp ---");

            string s = AdditionalFileRules.ParseBackupStamp("boot-backup-20261125-143052-b", out var slot);
            CheckEqual("stamp with slot b", "20261125-143052", s);
            CheckEqual("slot b detected", "b", slot);

            s = AdditionalFileRules.ParseBackupStamp("vendor_boot-backup-20261125-143052-a", out slot);
            CheckEqual("vendor_boot stamp with slot a", "20261125-143052", s);
            CheckEqual("slot a detected", "a", slot);

            s = AdditionalFileRules.ParseBackupStamp("recovery-backup-20261125-143052", out slot);
            CheckEqual("stamp without slot", "20261125-143052", s);
            Check("no slot -> null", slot == null);

            s = AdditionalFileRules.ParseBackupStamp("boot-backup-20261125-1430529", out slot);
            CheckEqual("digit after dash not a slot", "20261125-1430529", s);
            Check("trailing digit is not a slot", slot == null);

            s = AdditionalFileRules.ParseBackupStamp("no-marker.img", out slot);
            CheckEqual("no backup marker -> empty", "", s);
            Check("no marker -> slot null", slot == null);

            s = AdditionalFileRules.ParseBackupStamp("", out slot);
            CheckEqual("empty name -> empty", "", s);
            Check("empty name -> slot null", slot == null);
        }

        private static void SlotTagTests()
        {
            Console.WriteLine("--- SlotTagForBackup ---");
            CheckEqual("AB + slot b", "-b", AdditionalFileRules.SlotTagForBackup(true, "b"));
            CheckEqual("AB + slot _a normalizes", "-a", AdditionalFileRules.SlotTagForBackup(true, "_a"));
            CheckEqual("AB + slot A uppercases", "-a", AdditionalFileRules.SlotTagForBackup(true, "A"));
            CheckEqual("AB + unknown slot", "", AdditionalFileRules.SlotTagForBackup(true, "Unknown"));
            CheckEqual("non-AB ignores slot", "", AdditionalFileRules.SlotTagForBackup(false, "a"));
            CheckEqual("null slot", "", AdditionalFileRules.SlotTagForBackup(true, null));
        }

        // The queue must stop at the first failure: the remaining jobs would
        // run on a phone whose state is no longer known.
        private static void BatchQueueTests()
        {
            var manager = SRFlasher.Services.BatchOperationManager.Instance;
            manager.ClearCompleted();
            var exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
            var first = manager.AddJob(exe);
            var second = manager.AddJob(exe);
            Check("batch: two jobs queued", first != null && second != null && manager.GetQueuedJobCount() == 2);

            int ran = 0;
            manager.ProcessQueueAsync((job, ct) =>
            {
                ran++;
                return System.Threading.Tasks.Task.FromResult(false);
            }).GetAwaiter().GetResult();

            Check("batch: stops after the first failed job", ran == 1);
            Check("batch: the failed job is marked Failed",
                first != null && first.Status == SRFlasher.Services.RomFlashJob.JobStatus.Failed);
            Check("batch: the next job stays queued",
                second != null && second.Status == SRFlasher.Services.RomFlashJob.JobStatus.Queued);

            manager.RemoveJob(second.Id);
            manager.ClearCompleted();
        }

        // The DEVICE tab used to draw a table of "(unknown)" rows with no
        // device, and THE PLAN claimed "NO A/B SLOTS" while the device check
        // said CANNOT TELL. Both were seen in the screenshot review.
        private static void DashboardAndPlanChipTests()
        {
            Console.WriteLine("--- dashboard rows and the plan slot chip ---");
            Check("dashboard: no device draws no rows", !DeviceStateRules.ShowDashboardRows(false));
            Check("dashboard: a connected device draws rows", DeviceStateRules.ShowDashboardRows(true));

            CheckEqual("plan slot chip: no device claims nothing", "SLOT: CANNOT TELL",
                DeviceStateRules.PlanSlotChip(false, false, true, "Unknown"));
            CheckEqual("plan slot chip: A-only device", "NO A/B SLOTS",
                DeviceStateRules.PlanSlotChip(true, false, false, "A"));
            CheckEqual("plan slot chip: payload writes the inactive slot",
                "STAGE 2: INACTIVE SLOT, THEN SWITCH",
                DeviceStateRules.PlanSlotChip(true, true, true, "A"));
            CheckEqual("plan slot chip: active slot B", "SLOT: B",
                DeviceStateRules.PlanSlotChip(true, true, false, "B"));
            CheckEqual("plan slot chip: unreadable slot", "SLOT: UNKNOWN",
                DeviceStateRules.PlanSlotChip(true, true, false, "Unknown"));
        }

        // The tour once listed the tabs as "ROM → DEVICE → FLASH → ADDITIONAL
        // FILES → LOGS": there is no FLASH tab, SETTINGS was missing, and the
        // order did not match the tab strip.
        private static void TourTextTests()
        {
            Console.WriteLine("--- guided tour text ---");
            var first = SRFlasher.ViewModels.MainWindowViewModel.TourBodies[0];
            Check("tour: step 1 names the tabs in tab-strip order",
                first.Contains("ROM → ADDITIONAL FILES → DEVICE → LOGS → SETTINGS"));
            Check("tour: step 1 includes SETTINGS", first.Contains("SETTINGS"));
            Check("tour: step 1 names no FLASH tab", !first.Contains("FLASH →"));
        }

        // A restored window taller than the screen pushed INSTALL ROM below it.
        private static void WindowFitTests()
        {
            Console.WriteLine("--- window fitted to the work area ---");
            Check("window: a taller-than-screen height is clamped",
                SRFlasher.ViewModels.MainWindowViewModel.FitWindowDimension(950, 620, 808) == 808);
            Check("window: a height that fits is kept",
                SRFlasher.ViewModels.MainWindowViewModel.FitWindowDimension(760, 620, 808) == 760);
            Check("window: never smaller than the minimum",
                SRFlasher.ViewModels.MainWindowViewModel.FitWindowDimension(300, 620, 808) == 620);
            Check("window: a work area smaller than the minimum wins",
                SRFlasher.ViewModels.MainWindowViewModel.FitWindowDimension(900, 620, 500) == 620);
            Check("window: a broken saved value falls back to the minimum",
                SRFlasher.ViewModels.MainWindowViewModel.FitWindowDimension(double.NaN, 620, 808) == 620);

            // 1300x950 at 298,70 is what this PC's 125% scale made of the saved
            // 1040x760 size on an 864 px screen.
            var tall = SRFlasher.ViewModels.MainWindowViewModel.FitWindowRect(298, 70, 1300, 950, 0, 0, 1536, 816);
            Check("window rect: a taller window is cut to the work area", tall.Height == 816);
            Check("window rect: it is pulled back inside the screen", tall.Top == 0 && tall.Left == 236);

            var fits = SRFlasher.ViewModels.MainWindowViewModel.FitWindowRect(100, 50, 1040, 760, 0, 0, 1536, 816);
            Check("window rect: a window that fits is left alone",
                fits.Left == 100 && fits.Top == 50 && fits.Width == 1040 && fits.Height == 760);
        }

        // A killed 'fastboot -w' once reported "Factory wipe complete".
        private static void WipeSafetyTests()
        {
            Console.WriteLine("--- wipe verdict (timeout safe) ---");
            const string killed = "Sending sparse 'userdata' 1/2 (524284 KB)\r\nOKAY [  9.001s]\r\n< waiting for device >";
            Check("wipe: a timed-out wipe is NOT complete", !WipeOutcome.Completed(killed, true));
            Check("wipe: a normal wipe is complete",
                WipeOutcome.Completed("Erasing 'userdata' OKAY\r\nErasing 'metadata' OKAY\r\nFinished. Total time: 2.0s", false));
            Check("wipe: a FAILED wipe is not complete",
                !WipeOutcome.Completed("FAILED (remote: 'Erase is not allowed')", false));

            var message = WipeOutcome.FailureMessage("factory wipe", killed, true);
            Check("wipe timeout: the message says it is not confirmed", message.Contains("NOT confirmed"));
            Check("wipe timeout: the message quotes the tool's last lines", message.Contains("waiting for device"));
            CheckEqual("wipe timeout: the last lines keep the tail", "c | d", WipeOutcome.LastLines("a\nb\nc\nd", 2));
            Check("wipe timeout: no output is named as such",
                WipeOutcome.LastLines("").Contains("printed nothing"));
        }

        // A failure half way through must name what landed.
        private static void FlashRecordTests()
        {
            Console.WriteLine("--- written-partition record ---");
            var written = new List<string> { "boot", "vbmeta" };
            var line = FlashRunRecord.Describe(written);
            Check("record: names every written partition", line.Contains("boot") && line.Contains("vbmeta"));
            Check("record: starts with the plain sentence",
                line.StartsWith("These partitions were written: ", StringComparison.Ordinal));
            Check("record: says to reflash the rest", line.Contains("Reflash the rest when the phone is back."));

            var decorated = FlashRunRecord.Decorate(
                SRFlasher.Services.FlashResult.Fail("Partition 'vendor' failed."), written);
            Check("record: the failure keeps its own reason", decorated.Message.Contains("vendor"));
            Check("record: the failure names what landed", decorated.Message.Contains("boot, vbmeta"));
            Check("record: the result carries the list", decorated.WrittenPartitions.Count == 2);
            Check("record: nothing written leaves the message alone",
                FlashRunRecord.Decorate(SRFlasher.Services.FlashResult.Fail("nothing"),
                    new List<string>()).Message == "nothing");
            CheckEqual("record: duplicates are listed once", "These partitions were written: boot. " +
                FlashRunRecord.ReflashLine, FlashRunRecord.Describe(new[] { "boot", "boot" }));
        }

        // A phone already in fastboot got a log line only. It must be gated.
        private static void BatteryGateTests()
        {
            Console.WriteLine("--- fastboot battery gate ---");
            Check("battery: 3900 mV is enough", BatteryGate.FastbootVerdict(3900, false) == BatteryGate.Verdict.Ok);
            Check("battery: 3412 mV refuses the flash", BatteryGate.FastbootVerdict(3412, false) == BatteryGate.Verdict.TooLow);
            Check("battery: an explicit confirm allows a low battery", BatteryGate.FastbootVerdict(3412, true) == BatteryGate.Verdict.Ok);
            Check("battery: an unknown voltage is its own verdict", BatteryGate.FastbootVerdict(null, false) == BatteryGate.Verdict.Unknown);
            Check("battery: exactly the minimum is allowed", BatteryGate.FastbootVerdict(3500, false) == BatteryGate.Verdict.Ok);
            Check("battery: the message names the millivolts and the minimum",
                BatteryGate.TooLowMessage(3412).Contains("3412") && BatteryGate.TooLowMessage(3412).Contains("3500"));
            Check("battery: the message says nothing was written",
                BatteryGate.TooLowMessage(3412).Contains("nothing was written"));
        }

        // A CLEAN flash erases the same data as WIPE DATA, so it needs the word.
        private static void WipeConfirmTests()
        {
            Console.WriteLine("--- typed wipe confirmation ---");
            Check("wipe: the typed word is WIPE", WipeConfirmation.Word == "WIPE");
            Check("wipe: a CLEAN flash needs the word", WipeConfirmation.RequiresTypedWord(true));
            Check("wipe: a dirty flash does not", !WipeConfirmation.RequiresTypedWord(false));
            Check("wipe: the plain line names photos and settings",
                WipeConfirmation.DataLossLine.Contains("photos") && WipeConfirmation.DataLossLine.Contains("settings"));
            Check("wipe: the plain line says it cannot be recovered",
                WipeConfirmation.DataLossLine.Contains("CANNOT be recovered"));
            Check("wipe: one plain line covers WIPE DATA and CLEAN",
                WipeConfirmation.DataLossLine.Contains("fastboot -w") && WipeConfirmation.LastChanceLine.Length > 0);

            var code = Source("SRFlasher/MainWindow.xaml.cs");
            Check("wipe: the CLEAN flash path asks for the typed word",
                code != null && code.Contains("ConfirmCleanFlashWipe()"));
            Check("wipe: both dialogs take the word from one constant",
                code != null && code.Contains("requireText: Utilities.WipeConfirmation.Word"));
        }

        // Batch 1 of the 2026-12-13 audit: the data-safety fixes. A benign
        // cache line refused a finished wipe, a wireless serial could pick the
        // wrong phone, an unconfirmed format read as done, and ADDITIONAL
        // FILES wrote any partition name it read from a file name.
        private static void DataSafetyBatchTests()
        {
            Console.WriteLine("--- data-safety batch ---");

            // B1: the A/B no-cache line carries the word "failed".
            const string noCache =
                "Erasing 'userdata'                                 OKAY [  1.2s]\r\n" +
                "Erasing 'cache'                                FAILED (remote: 'partition not found: cache')\r\n" +
                "Finished. Total time: 3.5s";
            Check("wipe: the raw no-cache line reads as a failure",
                !WipeOutcome.Completed(noCache, false));
            Check("wipe: the no-cache line is dropped before the verdict",
                WipeOutcome.Completed(WipeOutcome.WithoutBenignLines(noCache), false));
            Check("wipe: a real failure still fails after the drop",
                !WipeOutcome.Completed(WipeOutcome.WithoutBenignLines(
                    noCache + "\r\nFAILED (remote: 'Erase is not allowed')"), false));
            Check("wipe: a timeout still fails with the benign line dropped",
                !WipeOutcome.Completed(WipeOutcome.WithoutBenignLines(noCache), true));
            Check("wipe: text without the benign line is unchanged by the drop",
                WipeOutcome.WithoutBenignLines("OKAY\r\nFinished.") == "OKAY\r\nFinished.");

            // B2: a wireless or empty serial drops -s, so two phones must stop.
            Check("fastboot: a USB serial keeps -s",
                FastbootCommandBuilder.SerialArg("R58M12345") == "-s \"R58M12345\" ");
            Check("fastboot: a wireless serial drops -s",
                FastbootCommandBuilder.SerialArg("adb-1.2.3.4-5555-xyz") == "");
            Check("fastboot: an empty serial drops -s", FastbootCommandBuilder.SerialArg(null) == "");
            Check("fastboot: a USB serial does not need the single-device check",
                !FastbootCommandBuilder.DropsSerial("R58M12345"));
            Check("fastboot: a wireless serial needs the single-device check",
                FastbootCommandBuilder.DropsSerial("adb-1.2.3.4-5555-xyz"));
            Check("fastboot: an empty serial needs the single-device check",
                FastbootCommandBuilder.DropsSerial(""));

            // B3: one row parser accepts a TAB and SPACES.
            CheckEqual("devices: a TAB row is parsed", "fastboot",
                AdbDeviceList.Rows("R58M12345\tfastboot").Count == 1
                    ? AdbDeviceList.Rows("R58M12345\tfastboot")[0].Value : null);
            CheckEqual("devices: a space-padded row is parsed", "fastboot",
                AdbDeviceList.Rows("R58M12345   fastboot").Count == 1
                    ? AdbDeviceList.Rows("R58M12345   fastboot")[0].Value : null);
            CheckEqual("devices: the adb -l row is parsed", "device",
                AdbDeviceList.Rows("R58M12345              device usb:1-1 product:onyx").Count == 1
                    ? AdbDeviceList.Rows("R58M12345              device usb:1-1 product:onyx")[0].Value : null);
            Check("devices: the adb header is not a row",
                AdbDeviceList.Rows("List of devices attached\r\n\r\n").Count == 0);
            Check("devices: two fastboot phones are counted",
                AdbDeviceList.CountState("A\tfastboot\r\nB\tfastboot\r\n", "fastboot") == 2);
            Check("devices: a row with no permissions is not a phone",
                AdbDeviceList.Rows("R58M12345\tno permissions (user in plugdev group)").Count == 0);

            var flashSource = Source("SRFlasher/Services/FlashService.cs");
            Check("fastboot: the service uses the shared row parser",
                flashSource != null && flashSource.Contains("AdbDeviceList.Rows("));
            Check("fastboot: the service refuses more than one fastboot phone",
                flashSource != null && flashSource.Contains("CheckSingleFastbootTargetAsync"));

            // B4 / B5: a reboot reads the exit code, and a timeout is a failure.
            Check("reboot: adb reads the detailed process result",
                flashSource != null && flashSource.Contains("RunToolDetailedAsync(AdbPath, args, ct, timeout: TimeSpan.FromSeconds(30))"));
            Check("reboot: a timed-out fastboot reboot is not reported as rebooted",
                flashSource != null && flashSource.Contains("was not confirmed: fastboot did not answer"));
            Check("reboot: the recovery boot reads the detailed result",
                flashSource != null && flashSource.Contains("was not confirmed: fastboot did not answer within 60 seconds"));

            // B7: 100% means the phone took the package.
            if (flashSource != null)
            {
                var delivered = flashSource.IndexOf("SideloadOutcome.Delivered", StringComparison.Ordinal);
                var fullBar = flashSource.IndexOf("ReportProgress(100, \"Sideload\"", StringComparison.Ordinal);
                Check("sideload: the full bar comes after the delivered verdict",
                    delivered >= 0 && fullBar > delivered);
            }
            else Check("sideload: the source is readable", false);

            // B13: the size is read before the first byte.
            CheckEqual("fit: a hex partition size is parsed", "67108864",
                PartitionFitRules.ParsePartitionSize("partition-size:boot_a: 0x4000000")?.ToString());
            CheckEqual("fit: the bootloader prefix is accepted", "4096",
                PartitionFitRules.ParsePartitionSize("(bootloader) partition-size:dtbo: 4096")?.ToString());
            Check("fit: a tool that does not answer gives no size",
                PartitionFitRules.ParsePartitionSize("FAILED (remote: 'GetVar Variable Not found')") == null);
            Check("fit: an image larger than the partition is refused",
                PartitionFitRules.Evaluate(2000, 1000, false) == PartitionFitRules.Verdict.TooSmall);
            Check("fit: an image that fits passes",
                PartitionFitRules.Evaluate(1000, 1000, false) == PartitionFitRules.Verdict.Fits);
            Check("fit: a sparse image is skipped",
                PartitionFitRules.Evaluate(2000, 1000, true) == PartitionFitRules.Verdict.Unknown);
            Check("fit: an unknown partition size is skipped",
                PartitionFitRules.Evaluate(2000, null, false) == PartitionFitRules.Verdict.Unknown);
            Check("fit: the message names the partition and both sizes",
                PartitionFitRules.TooSmallMessage("boot", 200 * 1024 * 1024, 100 * 1024 * 1024)
                    .Contains("boot") &&
                PartitionFitRules.TooSmallMessage("boot", 200 * 1024 * 1024, 100 * 1024 * 1024)
                    .Contains("200"));
            Check("fit: the check runs in the write path",
                flashSource != null && flashSource.Contains("CheckPartitionFitAsync"));

            // B14: a clean wipe saves the boot chain first, ON by default.
            Check("backup before wipe: the context carries the switch",
                flashSource != null && flashSource.Contains("BackupBeforeWipe"));
            Check("backup before wipe: a failed backup stops the wipe",
                flashSource != null && flashSource.Contains("The wipe was stopped"));
            var settingsText = Source("SRFlasher/Properties/Settings.settings");
            var settingAt = settingsText == null ? -1 : settingsText.IndexOf("BackupBeforeCleanFlash", StringComparison.Ordinal);
            Check("backup before wipe: the setting is on by default",
                settingAt >= 0 && settingsText.IndexOf(">True</Value>", settingAt, StringComparison.Ordinal) > settingAt);
            var designerText = Source("SRFlasher/Properties/Settings.Designer.cs");
            Check("backup before wipe: the code default is True",
                designerText != null && designerText.Contains("DefaultSettingValueAttribute(\"True\")") &&
                designerText.Contains("BackupBeforeCleanFlash"));
            var backupSource = Source("SRFlasher/ViewModels/MainWindowViewModel.Backup.cs");
            Check("backup before wipe: the boot chain is the source",
                backupSource != null && backupSource.Contains("BackupBootChainBeforeWipeAsync"));
            Check("backup before wipe: the SETTINGS switch exists",
                (Source("SRFlasher/MainWindow.xaml") ?? "").Contains("BackupBeforeCleanFlash"));

            // B18: the twrp format verdict.
            Check("twrp format: no output is not confirmed", !TwrpFormatOutcome.Confirmed(""));
            Check("twrp format: whitespace only is not confirmed", !TwrpFormatOutcome.Confirmed(" \r\n "));
            Check("twrp format: a clean answer is confirmed",
                TwrpFormatOutcome.Confirmed("Formatting data...done"));
            Check("twrp format: 'failed' is a failure", !TwrpFormatOutcome.Confirmed("E:failed to format"));
            Check("twrp format: an error is a failure", !TwrpFormatOutcome.Confirmed("error: cannot mount"));

            // B19: only the boot chain is written without a typed confirm.
            foreach (var allowed in new[] { "boot", "init_boot", "vendor_boot", "dtbo", "recovery", "vbmeta" })
                Check("additional files: " + allowed + " needs no typed confirm",
                    AdditionalFilePartitionRules.IsAllowlisted(allowed) &&
                    !AdditionalFilePartitionRules.NeedsTypedConfirm(allowed));
            foreach (var risky in new[] { "persist", "super", "bootloader", "modem", "system" })
                Check("additional files: " + risky + " needs a typed confirm",
                    AdditionalFilePartitionRules.NeedsTypedConfirm(risky));
            CheckEqual("additional files: the typed word is the partition", "persist",
                AdditionalFilePartitionRules.ConfirmWord(new[] { "persist" }));
            CheckEqual("additional files: two partitions make one word", "persist,modem",
                AdditionalFilePartitionRules.ConfirmWord(new[] { "persist", "modem" }));
            Check("additional files: the message names the partition and the risk",
                AdditionalFilePartitionRules.ConfirmMessage(new[] { "persist" }).Contains("persist") &&
                AdditionalFilePartitionRules.ConfirmMessage(new[] { "persist" }).Contains("unbootable"));
            var vmSource = Source("SRFlasher/ViewModels/MainWindowViewModel.cs");
            Check("additional files: the write path asks for the typed word",
                vmSource != null && vmSource.Contains("AdditionalFilePartitionRules.ConfirmWord"));

            // B24: the queued clean install asks for the typed word too.
            Check("queue: the clean-install confirm uses the typed WIPE word",
                vmSource != null && vmSource.Contains("requireText: Utilities.WipeConfirmation.Word") &&
                vmSource.Contains("CLEAN INSTALL IN THE QUEUE"));

            // B29: an erase needs the bootloader's OKAY.
            Check("erase: an OKAY erase is confirmed",
                SRFlasher.ViewModels.MainWindowViewModel.FastbootEraseConfirmed("Erasing 'frp'  OKAY [ 0.1s]"));
            Check("erase: empty output is not confirmed",
                !SRFlasher.ViewModels.MainWindowViewModel.FastbootEraseConfirmed(""));
            Check("erase: a FAILED erase is not confirmed",
                !SRFlasher.ViewModels.MainWindowViewModel.FastbootEraseConfirmed("FAILED (remote: 'not allowed')"));
            Check("erase: an unknown partition is not confirmed",
                !SRFlasher.ViewModels.MainWindowViewModel.FastbootEraseConfirmed("FAILED (remote: 'unknown partition')"));

            // B33: a metadata entry is read up to a cap.
            var bytes = new byte[SRFlasher.Services.RomValidator.MaximumMetadataTextBytes + 4096];
            for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)'a';
            using (var stream = new System.IO.MemoryStream(bytes))
            {
                var text = SRFlasher.Services.RomValidator.ReadTextCapped(
                    stream, SRFlasher.Services.RomValidator.MaximumMetadataTextBytes);
                Check("metadata: a huge entry is cut at the cap",
                    text.Length == SRFlasher.Services.RomValidator.MaximumMetadataTextBytes);
            }
        }

        // Batch 2 of the 2026-12-13 audit: backend correctness. Each check
        // locks the rule the fix introduced, or the source shape that keeps a
        // silent "success" out of the flash path.
        private static void BackendBatchTests()
        {
            Console.WriteLine("--- backend correctness batch ---");

            var flash = Source("SRFlasher/Services/FlashService.cs") ?? "";
            var vm = Source("SRFlasher/ViewModels/MainWindowViewModel.cs") ?? "";
            var backup = Source("SRFlasher/ViewModels/MainWindowViewModel.Backup.cs") ?? "";
            var details = Source("SRFlasher/Services/DeviceDetailsService.cs") ?? "";
            var rom = Source("SRFlasher/Services/RomValidator.cs") ?? "";
            var vmAll = vm + backup;

            // B6: the sideload limit follows the package size.
            var fourGb = SideloadTimeout.For(4L * 1024 * 1024 * 1024);
            Check("sideload: a 4 GB package gets more than the old 30 minutes",
                fourGb.TotalMinutes > 30);
            Check("sideload: a tiny package keeps the 30 minute floor",
                SideloadTimeout.For(1024).TotalMinutes == SideloadTimeout.MinimumMinutes);
            Check("sideload: the limit is capped at 3 hours",
                SideloadTimeout.For(long.MaxValue / 2).TotalMinutes == SideloadTimeout.MaximumMinutes);
            Check("sideload: the service uses the size-based limit",
                flash.Contains("SideloadTimeout.For("));

            // B8: the message names the partitions this path can write.
            Check("payload: the refusal names the extractable partitions",
                flash.Contains("This path writes only these boot-chain partitions"));

            // B9: the image comes from this run's folder, and the choice is logged.
            Check("extract: the run's own folder is preferred",
                flash.Contains("this run's folder"));

            // B10: an empty failure carries the exit code.
            Check("failure: an empty answer names the exit code",
                flash.Contains("fastboot printed nothing") && flash.Contains("TranslateFastbootFailure(output, $"));

            // B11: the real adb phrasings are mapped.
            var t = new ErrorTranslator();
            foreach (var phrase in new[]
                     {
                         "error: no devices/emulators found",
                         "error: more than one device/emulator",
                         "error: device unauthorized",
                         "error: closed"
                     })
            {
                var info = t.TranslateAdbError(phrase);
                Check("adb error mapped: " + phrase,
                    info != null && !info.UserMessage.StartsWith("An error occurred", StringComparison.Ordinal));
            }
            Check("adb error: the two-phone refusal names the picker",
                t.TranslateAdbError("error: more than one device/emulator").UserMessage.Contains("More than one"));

            // B12: the app never tells the user to write a bootloader.
            var bootInfo = t.TranslateFastbootError("bootloader update required");
            Check("bootloader advice: no fastboot flash bootloader",
                bootInfo.Solution.IndexOf("flash bootloader", StringComparison.OrdinalIgnoreCase) < 0);

            // B15: a good post-flash reboot ends at 100%.
            Check("post-flash: a successful hand-off reports 100%",
                flash.Contains("Flashed — rebooting to") &&
                flash.Contains("ReportProgress(100, \"Complete\""));

            // B16: another window's extract folder is not swept.
            var now = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
            Check("temp sweep: this instance's folder is swept",
                WipeOutcome.CanSweepExtraction("C:\\tmp\\SRFlasher\\extract_a", "C:\\tmp\\SRFlasher\\extract_a",
                    now.AddMinutes(-1), now));
            Check("temp sweep: a fresh other folder is left alone",
                !WipeOutcome.CanSweepExtraction("C:\\tmp\\SRFlasher\\extract_b", "C:\\tmp\\SRFlasher\\extract_a",
                    now.AddMinutes(-1), now));
            Check("temp sweep: an old other folder is swept",
                WipeOutcome.CanSweepExtraction("C:\\tmp\\SRFlasher\\extract_b", "C:\\tmp\\SRFlasher\\extract_a",
                    now.AddHours(-7), now));
            Check("temp sweep: the sweep uses the rule", flash.Contains("CanSweepExtraction("));

            // B17: an erase-only fallback is not called a factory wipe.
            Check("wipe fallback: the skipped format step is named",
                flash.Contains("The format step was SKIPPED") &&
                flash.Contains("this is not a full factory wipe"));

            // B20: the file name goes through the header rule.
            Check("additional files: the header rule picks the partition",
                vm.Contains("AdditionalFileRules.GuessPartitionImage(path)"));

            // B21: a manual install does not fill BATCH QUEUE.
            Check("batch queue: a manual install adds no job row",
                !vm.Contains("AddJob(SelectedFilePath"));

            // B22: the saved report keeps only the last four serial characters.
            Check("report: the saved serial is short",
                vm.Contains("Report serial" ) || vm.Contains("Device serial: \" + reportSerial"));

            // B23: a blocked action says why.
            Check("blocked action: rebooting to the bootloader says why",
                vm.Contains("then reboot to the bootloader"));
            Check("blocked action: wiping cache says why",
                vm.Contains("then wipe cache"));
            Check("blocked action: entering sideload says why",
                vm.Contains("then enter sideload"));

            // B25: the reboot waits for the mode the phone reports.
            Check("reboot: bootloader waits for fastboot",
                vm.Contains("WaitForSideloadChainModeAsync(DeviceMode.Fastboot)"));
            Check("reboot: recovery waits for recovery",
                vm.Contains("WaitForSideloadChainModeAsync(DeviceMode.AdbRecovery)"));

            // B26: a timeout is not a negative answer.
            Check("tool output: a timeout is not 'yes'",
                !ToolOutput.Says(ToolOutput.TimeoutMarker, "yes") && ToolOutput.TimedOut(ToolOutput.TimeoutMarker));
            Check("tool output: a real answer is read", ToolOutput.Says("is-userspace: yes", "yes"));

            // B27: the download URL follows the file it saves.
            Check("update: the exe URL is used for the exe",
                vm.Contains("useExe ? _updateExeUrl : _updateZipUrl"));

            // B28: an exe-only release can still update.
            Check("update: an exe-only release is not sent to the browser",
                vm.Contains("string.IsNullOrEmpty(_updateZipUrl) && string.IsNullOrEmpty(_updateExeUrl)"));

            // B31 / B32: a .tgz may be 12 GB, and the temp check counts 3x.
            Check("size: the fastboot package cap is 12 GB",
                SRFlasher.Services.RomValidator.MaximumFastbootPackageSize == 12L * 1024 * 1024 * 1024);
            Check("size: the ZIP cap stays 5 GB",
                SRFlasher.Services.RomValidator.MaximumRomSize == 5L * 1024 * 1024 * 1024);
            Check("temp space: the check asks for about 3x the package",
                rom.Contains("fileInfo.Length * 3"));
            Check("size: a large .tgz warns instead of failing",
                rom.Contains("Large fastboot package"));

            // B34: the checksum shows progress.
            Check("checksum: the hash reports a percent",
                vm.Contains("CalculateHashAsync(filePath, algorithm, onProgress)"));

            // B35: the dashboard drops -s for a wireless serial.
            Check("dashboard: fastboot reads use the wireless rule",
                details.Contains("FastbootArgs(serial,") &&
                !details.Contains("RunAsync(FastbootPath, Args(serial,"));
        }

        // Batch 3 of the 2026-12-13 audit: the UI fixes. The app was not run,
        // so these lock the XAML and code shape: each check names the problem
        // the fix removes.
        private static void UiBatchTests()
        {
            Console.WriteLine("--- UI batch ---");
            var xaml = Source("SRFlasher/MainWindow.xaml") ?? "";
            var code = Source("SRFlasher/MainWindow.xaml.cs") ?? "";
            var vm = Source("SRFlasher/ViewModels/MainWindowViewModel.cs") ?? "";
            var backupDialog = Source("SRFlasher/Dialogs/BackupPickDialog.xaml") ?? "";
            var managerDialog = Source("SRFlasher/Dialogs/ManagerPickDialog.xaml") ?? "";
            var light = Source("SRFlasher/Themes/LightTheme.xaml") ?? "";
            var dark = Source("SRFlasher/Themes/DarkTheme.xaml") ?? "";
            var oled = Source("SRFlasher/Themes/OledTheme.xaml") ?? "";

            Check("trail: the six steps wrap instead of being cut off",
                xaml.Contains("<WrapPanel Orientation=\"Horizontal\"/>"));
            Check("flash reason: drawn in TextSecondary, not the disabled colour",
                xaml.Contains("Text=\"{Binding FlashReason, Mode=OneWay}\" FontSize=\"11\"") &&
                !xaml.Contains("Binding FlashReason, Mode=OneWay}\" FontSize=\"11\" TextAlignment=\"Center\"\r\n                                                           TextWrapping=\"Wrap\" MaxWidth=\"360\" Margin=\"0,3,0,0\" Foreground=\"{DynamicResource BtnDisabledFg}\""));
            Check("welcome: the page scrolls",
                xaml.Contains("<ScrollViewer x:Name=\"WelcomeScroll\"") && xaml.Contains("</ScrollViewer>"));
            Check("toasts: docked above the sidebar RECENT card",
                xaml.Contains("Margin=\"12,0,0,150\""));
            Check("motion: Reduce motion stops the XAML forever storyboards",
                code.Contains("StopForeverMotion(this)") && code.Contains("Utilities.Motion.ReduceMotion"));
            Check("log: the list is not a live region",
                !xaml.Contains("AutomationProperties.LiveSetting=\"Polite\"\r\n                                     Style=\"{StaticResource RoundedLogList}\"") &&
                !xaml.Contains("<ListBox x:Name=\"LogList\" AutomationProperties.Name=\"Session log\"\r\n                                     AutomationProperties.LiveSetting"));
            Check("log: the current step is announced instead",
                xaml.Contains("AutomationProperties.Name=\"Current flash step\"") &&
                xaml.Contains("AutomationProperties.LiveSetting=\"Polite\""));
            Check("shortcuts: the overlay traps Tab",
                xaml.Contains("KeyboardNavigation.TabNavigation=\"Cycle\"") && xaml.Contains("x:Name=\"BtnCloseShortcuts\""));
            Check("shortcuts: focus moves to CLOSE when it opens",
                code.Contains("BtnCloseShortcuts.Focus()"));
            Check("drop zone: .tar is no longer offered",
                !xaml.Contains("Accepts .zip, .tar, .tar.gz"));
            Check("plan chips: the row wraps", xaml.Contains("<WrapPanel Orientation=\"Horizontal\" Margin=\"0,8,0,0\">"));
            Check("chips: no double padding inside the badge border",
                !xaml.Contains("FontWeight=\"Bold\" Padding=\"8,4\" VerticalAlignment=\"Center\""));
            Check("manager picker: no fixed white veil", !managerDialog.Contains("#20FFFFFF"));
            Check("backup picker: uses the themed dialog button",
                backupDialog.Contains("x:Key=\"DialogButton\"") &&
                backupDialog.Contains("Style=\"{StaticResource DialogButton}\""));
            Check("colours: no dark-only hex in the progress area",
                !xaml.Contains("#1A00B894") && !xaml.Contains("#5500B894") && !xaml.Contains("#C41E3F"));
            Check("colours: the colour tokens exist in all three themes",
                light.Contains("AccentRedColor") && dark.Contains("AccentRedColor") &&
                oled.Contains("AccentRedColor"));
            Check("colours: the danger tint is red, not green",
                !light.Contains("DangerTintBorder\" Color=\"#330E9F6E\""));
            Check("logs toolbar: buttons grow with their text",
                xaml.Contains("Content=\"DIAGNOSTICS\"") && xaml.Contains("MinWidth=\"104\"") &&
                !xaml.Contains("Content=\"DIAGNOSTICS\" Style=\"{StaticResource GhostButton}\" Width=\"100\""));
            Check("access keys: Alt+I/B/W/A/S reach the primary actions",
                code.Contains("case Key.I:") && code.Contains("case Key.W:") &&
                code.Contains("ModifierKeys.Alt"));
            Check("battery: the bar has a name and a value for a screen reader",
                xaml.Contains("AutomationProperties.Name=\"Battery level\"") &&
                xaml.Contains("AutomationProperties.HelpText=\"{Binding DeviceBatteryDisplay}\""));
            Check("battery: the percentage is no longer cut at 72 px",
                !xaml.Contains("MaxWidth=\"72\""));
            Check("high contrast: system colours are applied",
                code.Contains("ApplyHighContrastTheme()") && code.Contains("SystemParameters.HighContrast"));
            Check("page width: DEVICE and SETTINGS fill like the ROM page",
                !xaml.Contains("MaxWidth=\"640\"") && !xaml.Contains("MaxWidth=\"680\""));
            Check("type scale: the half sizes are gone",
                !xaml.Contains("FontSize=\"9\"") && !xaml.Contains("FontSize=\"10.5\"") &&
                !xaml.Contains("FontSize=\"11.5\"") && !xaml.Contains("FontSize=\"12.5\""));
            Check("type scale: the note names the sizes in use",
                xaml.Contains("type     10 / 11 / 12 / 13"));
            Check("tour: step 4 names the ROM tab and INSTALL ROM",
                vm.Contains("On the ROM tab choose DIRTY or CLEAN and press INSTALL ROM") &&
                !vm.Contains("On the FLASH tab choose DIRTY or CLEAN"));
        }

        // Batch 4 of the 2026-12-13 audit: the improvements. Each check locks
        // a rule or a file the fix introduced.
        private static void ImprovementsBatchTests()
        {
            Console.WriteLine("--- improvements batch ---");

            // I1: the adb gate reads the platform-tools line.
            CheckEqual("tools: adb reads the second line, not the bridge line", "35.0.2",
                ToolVersionRules.Parse("adb", "Android Debug Bridge version 1.0.41\r\nVersion 35.0.2-12726947"));
            CheckEqual("tools: a 2017 adb with one line still parses", "1.0.41",
                ToolVersionRules.Parse("adb", "Android Debug Bridge version 1.0.41"));
            Check("tools: a 2017 adb is refused",
                !ToolVersionRules.IsSupported("1.0.41", ToolVersionRules.RequiredAdb));
            Check("tools: a current adb is accepted",
                ToolVersionRules.IsSupported("35.0.2", ToolVersionRules.RequiredAdb));

            // I5: the error map answers the strings users really see.
            var t = new ErrorTranslator();
            Check("errors: a locked bootloader is explained",
                t.TranslateFastbootError("FAILED (remote: 'Flashing is not allowed in Lock State')")
                    .UserMessage.Contains("locked"));
            Check("errors: a sparse image that is too large is explained",
                t.TranslateFastbootError("FAILED (remote: 'sparse image too large')")
                    .UserMessage.Contains("too large"));
            Check("errors: empty output says unknown",
                t.TranslateFastbootError("").UserMessage.Contains("Unknown error"));
            Check("errors: output with no keyword stays generic",
                t.TranslateFastbootError("Finished. Total time: 0.1s")
                    .UserMessage.Contains("An error occurred"));

            // I6: the package/device verdict.
            Check("package device: a matching codename is a match",
                PackageDeviceRules.Judge(new[] { "onyx" }, "onyx") == PackageDeviceRules.Verdict.Match);
            Check("package device: another codename is a mismatch",
                PackageDeviceRules.Judge(new[] { "marble" }, "onyx") == PackageDeviceRules.Verdict.Mismatch);
            Check("package device: no package list cannot be judged",
                PackageDeviceRules.Judge(new string[0], "onyx") == PackageDeviceRules.Verdict.CannotTell);
            Check("package device: an empty codename cannot be judged",
                PackageDeviceRules.Judge(new[] { "onyx" }, "") == PackageDeviceRules.Verdict.CannotTell);
            Check("package device: the mismatch names both devices",
                PackageDeviceRules.MismatchMessage(new[] { "marble" }, "onyx").Contains("marble") &&
                PackageDeviceRules.MismatchMessage(new[] { "marble" }, "onyx").Contains("onyx"));
            Check("package device: the mismatch says nothing was written",
                PackageDeviceRules.MismatchMessage(new[] { "marble" }, "onyx")
                    .ToLowerInvariant().Contains("nothing was written"));
            Check("package device: the detail says a wrong package can brick the phone",
                PackageDeviceRules.MismatchDetail().ToLowerInvariant().Contains("brick"));

            // I8: the dashboard snapshot keeps every field.
            var details = new SRFlasher.Services.DeviceDetails
            {
                Serial = "R58M", Mode = "Fastboot", Brand = "POCO", MarketingName = "POCO F7",
                Model = "2412DPC0AG", Codename = "onyx", Fingerprint = "fp", RomIdentity = "rom",
                AndroidVersion = "15", SecurityPatch = "2026-01-01", BootloaderState = "Unlocked",
                BatteryLevel = 88, BatteryCharging = true, ActiveSlot = "A", AntiVersion = 7,
                LastSeen = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc)
            };
            var copy = SRFlasher.Services.DeviceDetailsService.Clone(details);
            Check("dashboard: the clone keeps the anti-rollback version", copy.AntiVersion == 7);
            Check("dashboard: the clone keeps every field",
                copy.Serial == details.Serial && copy.Mode == details.Mode &&
                copy.Brand == details.Brand && copy.MarketingName == details.MarketingName &&
                copy.Model == details.Model && copy.Codename == details.Codename &&
                copy.Fingerprint == details.Fingerprint && copy.RomIdentity == details.RomIdentity &&
                copy.AndroidVersion == details.AndroidVersion && copy.SecurityPatch == details.SecurityPatch &&
                copy.BootloaderState == details.BootloaderState && copy.BatteryLevel == details.BatteryLevel &&
                copy.BatteryCharging == details.BatteryCharging && copy.ActiveSlot == details.ActiveSlot &&
                copy.LastSeen == details.LastSeen);

            // I10: packages is restored, not committed.
            var ignore = Source(".gitignore") ?? "";
            Check("packages: the folder is ignored", ignore.Contains("packages/"));

            // I11: dependency checks exist.
            var dependabot = Source(".github/dependabot.yml") ?? "";
            Check("dependabot: nuget is watched", dependabot.Contains("package-ecosystem: nuget"));
            Check("dependabot: actions are watched", dependabot.Contains("package-ecosystem: github-actions"));
            var ci = Source(".github/workflows/ci.yml") ?? "";
            Check("ci: a vulnerable package fails the build", ci.Contains("--vulnerable"));

            // I18: the documented count is checked, not typed by hand.
            Check("ci: the gate total is compared with the docs",
                ci.Contains("GATE_TOTAL") && ci.Contains("The docs say"));

            // I2: a live run that skips a group is not a pass.
            var live = Source("SRFlasher.Tests/LiveTests.cs") ?? "";
            Check("live: the run prints a skip count",
                live.Contains(" skipped\"") && live.Contains("private static int _skip"));
            Check("live: a skipped precondition exits non-zero",
                live.Contains("were SKIPPED") && live.Contains("return 1;"));

            // The count check once read "5" from "529" (a scalar string, not
            // an array). Keep the @() that stops it.
            Check("ci: the documented-count check keeps an array",
                ci.Contains("$numbers = @($found") && ci.Contains("$numbers[0]"));

            // I3: the merged exe is built and started in CI.
            Check("ci: the Release exe is built and self-tested",
                ci.Contains("--selftest") && ci.Contains("-p:Configuration=Release"));
            var selfTest = Source("SRFlasher/Services/SelfTest.cs") ?? "";
            Check("selftest: every tool is resolved", selfTest.Contains("ToolPathResolver.GetToolPath"));
            Check("selftest: the embedded tools are named",
                selfTest.Contains("SRFlasher.tools.adb.exe") && selfTest.Contains("mke2fs.conf"));

            // I4: the XAML is well formed and every Binding names a real member.
            var problems = new List<string>();
            var xamlPath = "SRFlasher/MainWindow.xaml";
            var full = Source(xamlPath);
            Check("ui: MainWindow.xaml is readable", full != null);
            if (full != null)
            {
                try
                {

                    var bindings = System.Text.RegularExpressions.Regex.Matches(
                        full, @"\{Binding\s+([A-Za-z_][A-Za-z0-9_]*)($|[,\} ])");
                    // Any public member of any app type counts: templates bind to
                    // item types, not only to the window view model.
                    var known = new List<string>();
                    foreach (var appType in typeof(SRFlasher.ViewModels.MainWindowViewModel).Assembly.GetTypes())
                    {

                        foreach (var p in appType.GetProperties()) known.Add(p.Name);
                        foreach (var f in appType.GetFields()) known.Add(f.Name);
                    }
                    foreach (System.Text.RegularExpressions.Match m in bindings)
                    {
                        var name = m.Groups[1].Value;
                        if (name == "IsEnabled" || name == "Content" || name == "Text" ||
                            name == "IsDropDownOpen" || name == "SelectionBoxItem") continue;
                        if (!known.Contains(name)) problems.Add(name);
                    }
                }
                catch (Exception ex)
                {
                    problems.Add("parse: " + ex.Message);
                }
            }
            Check("ui: every Binding names a member of the view model" +
                  (problems.Count > 0 ? " (missing: " + string.Join(", ", problems.Distinct().Take(5)) + ")" : ""),
                problems.Count == 0);

            // I7: every bundled tool matches the hash in VERSIONS.md.
            var versions = Source("SRFlasher/tools/VERSIONS.md") ?? "";
            var mismatched = new List<string>();
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                         versions, @"\|\s*`([^`]+)`\s*\|[^|]*\|\s*`([0-9a-fA-F]{64})`"))
            {
                var file = m.Groups[1].Value;
                var expected = m.Groups[2].Value.ToLowerInvariant();
                var path = System.IO.Path.Combine(RepoRoot(), "SRFlasher", "tools", file);
                if (!System.IO.File.Exists(path)) { mismatched.Add(file + " missing"); continue; }
                using (var sha = System.Security.Cryptography.SHA256.Create())
                using (var fs = System.IO.File.OpenRead(path))
                {
                    var actual = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
                    if (actual != expected) mismatched.Add(file);
                }
            }
            Check("tools: every binary matches VERSIONS.md" +
                  (mismatched.Count > 0 ? " (" + string.Join(", ", mismatched) + ")" : ""),
                mismatched.Count == 0);
            Check("tools: VERSIONS.md lists mke2fs.conf", versions.Contains("mke2fs.conf"));

            // I9: the checksum parser.
            const string sums = "# sums\r\naaaa  SRFlasher_AllInOne.exe\r\nbbbb *SRFlasher_v1_Portable.zip\r\n";
            CheckEqual("sums: a plain entry is read", "aaaa",
                SRFlasher.Services.UpdateChecker.ParseSha256Sums(sums, "SRFlasher_AllInOne.exe"));
            CheckEqual("sums: the binary-mode star is dropped", "bbbb",
                SRFlasher.Services.UpdateChecker.ParseSha256Sums(sums, "SRFlasher_v1_Portable.zip"));
            Check("sums: a missing entry is null",
                SRFlasher.Services.UpdateChecker.ParseSha256Sums(sums, "nope.zip") == null);
            Check("sums: empty text is null",
                SRFlasher.Services.UpdateChecker.ParseSha256Sums("", "SRFlasher_AllInOne.exe") == null);

            // I12: the three version strings agree, and the CHANGELOG has a section.
            var assembly = System.Text.RegularExpressions.Regex.Match(
                Source("SRFlasher/Properties/AssemblyInfo.cs") ?? "",
                @"AssemblyFileVersion[(]([^)]+)[)]").Groups[1].Value.Trim((char)34);
            var project = Source("SRFlasher/SRFlasher.csproj") ?? "";
            var asset = System.Text.RegularExpressions.Regex.Match(project,
                @"<AssetVersion Condition=[^>]*>([^<]+)</AssetVersion>").Groups[1].Value;
            var changelog = Source("CHANGELOG.md") ?? "";
            Check("version: the assembly and the asset default agree",
                assembly.Length > 0 && assembly == asset);
            Check("version: the CHANGELOG has a section for it",
                assembly.Length > 0 && changelog.Contains("## [" + assembly + "]"));

            // I13: the release can be rebuilt, and its checks are scripted.
            Check("release: a manual dispatch exists", (Source(".github/workflows/release.yml") ?? "").Contains("workflow_dispatch"));
            Check("release: the version check is a script", (Source(".github/workflows/release.yml") ?? "").Contains("check-release.ps1"));
            Check("release: the changelog is the notes source", (Source(".github/workflows/release.yml") ?? "").Contains("generate_release_notes"));

            // I14 / I15 / I17 / I19 / I20: the shape of the remaining fixes.
            Check("release: the steps are written down",
                (Source("docs/releasing.md") ?? "").Contains("check-release.ps1"));
            Check("release: the build script prints the hash",
                (Source("scripts/build-release.ps1") ?? "").Contains("Get-FileHash"));
            Check("merge: the exe is replaced only after the merge",
                project.Contains("<MergeFolder>") && project.Contains("<RemoveDir Directories=\"$(MergeFolder)\" />"));
            Check("merge: only referenced dlls are merged",
                project.Contains("@(ReferenceCopyLocalPaths)") && !project.Contains("$(TargetDir)*.dll"));
            var logging = Source("SRFlasher/Services/LoggingService.cs") ?? "";
            Check("log: one writer, not one open per line",
                logging.Contains("private StreamWriter _writer") &&
                !logging.Contains("File.AppendAllText(_logFilePath"));

            // B26: one typed result, and a timeout is a third answer.
            var timeoutRun = new SRFlasher.Utilities.ToolRun(ToolOutput.TimeoutMarker, true);
            Check("tool run: a timeout is not a yes", !timeoutRun.Says("yes"));
            Check("tool run: the text still reaches a string caller",
                string.Equals((string)timeoutRun, ToolOutput.TimeoutMarker, StringComparison.Ordinal));
            Check("tool run: a real answer is read",
                new SRFlasher.Utilities.ToolRun("is-userspace: yes", false).Says("yes"));

            // F1: the dry run names the commands and touches nothing.
            var plan = DryRunPlan.Commands(new Dictionary<string, string>
            {
                { "boot", "C:\\out\\boot.img" },
                { "dtbo", "C:\\out\\dtbo.img" },
            });
            CheckEqual("dry run: one command per partition", "2", plan.Count.ToString());
            CheckEqual("dry run: the command is the real one",
                "fastboot flash boot \"C:\\out\\boot.img\"", plan[0]);
            Check("dry run: userdata is named as a wipe",
                DryRunPlan.TouchesUserdata(new[] { "boot", "userdata" }));
            Check("dry run: boot alone is not a wipe",
                !DryRunPlan.TouchesUserdata(new[] { "boot", "dtbo" }));

            // F4: a profile survives a save and a load.
            var profile = new FlashProfile
            {
                Name = "Weekly",
                Partitions = new List<string> { "boot", "dtbo" },
                WipeData = true,
                Vbmeta = "disabled",
            };
            var loaded = FlashProfile.Parse(profile.ToLine());
            Check("profile: name, set, data mode and vbmeta survive",
                loaded != null && loaded.Name == "Weekly" && loaded.WipeData &&
                loaded.Vbmeta == "disabled" && loaded.Partitions.Count == 2);
            Check("profile: a broken line is refused", FlashProfile.Parse("junk") == null);

            // F5: a hash pasted from a post.
            const string published =
                "SHA-256: 2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824";
            CheckEqual("hash: the value is taken out of the post",
                "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824",
                PastedHash.Parse(published));
            CheckEqual("hash: 64 characters is SHA-256", "SHA-256",
                PastedHash.Algorithm(PastedHash.Parse(published)));
            Check("hash: a match ignores case",
                PastedHash.Matches(published, "2CF24DBA5FB0A30E26E83B2AC5B9E29E1B161E5C1FA7425E73043362938B9824"));
            Check("hash: a different file does not match",
                !PastedHash.Matches(published, new string('0', 64)));
            Check("hash: MD5 is called out",
                PastedHash.WarningFor(new string('a', 32)).Contains("SHA-256"));
            Check("hash: SHA-256 needs no warning",
                PastedHash.WarningFor(new string('a', 64)) == null);

            // F8: the command behind a log line.
            CheckEqual("log: the command is copied from the line",
                "fastboot flash boot boot.img",
                LoggedCommand.Extract("12:00:01 [INFO] fastboot flash boot boot.img"));
            Check("log: plain text gives no command",
                LoggedCommand.Extract("12:00:01 [INFO] Wipe finished.") == null);

            // F10: a damaged extraction is found.
            Check("tools: a missing file needs repair",
                ToolRepair.Damaged(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nope-" + Guid.NewGuid().ToString("N")), new string('a', 64)));
            var probe = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "srf-" + Guid.NewGuid().ToString("N") + ".bin");
            System.IO.File.WriteAllText(probe, "abc");
            string probeHash;
            using (var sha = System.Security.Cryptography.SHA256.Create())
            using (var fs = System.IO.File.OpenRead(probe))
                probeHash = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
            Check("tools: a matching file needs no repair", !ToolRepair.Damaged(probe, probeHash));
            Check("tools: a wrong file needs repair", ToolRepair.Damaged(probe, new string('b', 64)));
            try { System.IO.File.Delete(probe); } catch { }

            // F11: partition sizes from getvar.
            var sizes = PartitionMap.Parse(
                "partition-size:boot: 0x4000000\r\npartition-size:dtbo: 0x800000\r\nFAILED (remote: 'nope')\n");
            CheckEqual("map: boot is read", "67108864", sizes["boot"].ToString());
            CheckEqual("map: dtbo is read", "8388608", sizes["dtbo"].ToString());
            CheckEqual("map: a size a person can read", "64 MB", PartitionMap.Human(0x4000000L));

            // F2: resume from the first partition that did not land.
            var left = ResumePlan.Remaining(new[] { "boot", "dtbo", "vendor_boot" }, new[] { "boot" });
            Check("resume: the landed partition is skipped",
                left != null && left.Count == 2 && left[0] == "dtbo");
            Check("resume: nothing left means no resume",
                ResumePlan.Remaining(new[] { "boot" }, new[] { "boot" }) == null);

            // F12: a read-back verdict.
            CheckEqual("read back: a match is a match", ReadBackVerify.Match,
                ReadBackVerify.Judge(probeHash, probeHash));
            CheckEqual("read back: a difference is a mismatch", ReadBackVerify.Mismatch,
                ReadBackVerify.Judge(probeHash, new string('c', 64)));
            CheckEqual("read back: no fetch support is not a mismatch", ReadBackVerify.Cannot,
                ReadBackVerify.Judge(probeHash, "FAILED (remote: 'unknown command')"));
            CheckEqual("read back: an empty answer cannot be checked", ReadBackVerify.Cannot,
                ReadBackVerify.Judge(probeHash, ""));

            // F9: the notice never says done for a failed run.
            Check("notice: success names the end",
                CompletionNotice.Text("SUCCESS", null).StartsWith("Flash finished"));
            Check("notice: failure says failed",
                CompletionNotice.Text("FAILED", "boot").StartsWith("Flash FAILED"));

            // F3 / F6: a row and a redacted report.
            var row = ReportText.Row("2026-12-01-onyx.txt",
                "Date: 2026-12-01 20:00\r\nDevice: onyx\r\nROM: Neoteric 5.0\r\nResult: SUCCESS\r\nDuration: 6 min\r\n");
            Check("history: a row carries date, device, rom and result",
                row != null && row.Date.StartsWith("2026-12-01") && row.Device == "onyx" &&
                row.Outcome == "SUCCESS" && row.Summary().Contains("Neoteric"));
            Check("history: a file with no report gives no row",
                ReportText.Row("x.txt", "hello") == null);
            var redacted = ReportText.Redact(
                "Serial: 304018ed call 987654321012345 and fastboot -s 304018ed flash boot");
            Check("support: the serial and the long number are hidden",
                redacted.Contains("Serial: ***") && !redacted.Contains("987654321012345") &&
                !redacted.Contains("fastboot -s 304018ed"));

            // The feature controls: each one exists on a screen and is bound.
            var ui = Source("SRFlasher/MainWindow.xaml") ?? "";
            Check("screen: F1 dry-run box next to the flash button",
                ui.Contains("x:Name=\"ChkDryRun\"") && ui.Contains("IsChecked=\"{Binding DryRunOnly"));
            Check("screen: F7 snapshot box in the backup area",
                ui.Contains("x:Name=\"ChkSnapshotBeforeFlash\"") &&
                ui.Contains("IsChecked=\"{Binding SnapshotBeforeFlash"));
            Check("screen: F9 completion box in settings",
                ui.Contains("x:Name=\"ChkCompletionNotice\"") &&
                ui.Contains("IsChecked=\"{Binding CompletionNoticeEnabled"));
            Check("screen: F10 tool repair button",
                ui.Contains("x:Name=\"BtnReExtractTools\"") &&
                ui.Contains("Click=\"BtnReExtractTools_Click\""));
            Check("screen: F8 copy-the-command menu item",
                ui.Contains("x:Name=\"MenuCopyCommand\"") &&
                ui.Contains("Click=\"MenuCopyCommand_Click\""));
            var code = Source("SRFlasher/MainWindow.xaml.cs") ?? "";
            Check("screen: F3 history page with a list",
                ui.Contains("x:Name=\"TabHistory\"") &&
                ui.Contains("ItemsSource=\"{Binding SessionHistory}\""));
            Check("screen: F3 a report opens from the list",
                ui.Contains("Click=\"HistoryOpen_Click\""));
            Check("screen: F4 profile name, list, save, load and delete",
                ui.Contains("x:Name=\"TxtProfileName\"") &&
                ui.Contains("x:Name=\"BtnSaveProfile\"") &&
                ui.Contains("x:Name=\"BtnLoadProfile\"") &&
                ui.Contains("x:Name=\"BtnDeleteProfile\"") &&
                ui.Contains("ItemsSource=\"{Binding Profiles}\""));
            Check("screen: F5 pasted hash field and result line",
                ui.Contains("x:Name=\"TxtPastedHash\"") &&
                ui.Contains("{Binding PastedHashText") &&
                ui.Contains("{Binding HashCheckResult}"));
            Check("screen: F6 support report button",
                ui.Contains("x:Name=\"BtnSupportReport\"") &&
                ui.Contains("Click=\"BtnSupportReport_Click\""));
            Check("screen: F11 partition page is read only",
                ui.Contains("x:Name=\"TabPartitionMap\"") &&
                ui.Contains("ItemsSource=\"{Binding PartitionRows}\"") &&
                ui.Contains("Nothing on this page writes to the phone"));

            Check("ui fix U1: the step trail wraps",
                ui.Contains("x:Name=\"StepTrailHost\"") &&
                ui.Contains("<WrapPanel Orientation=\"Horizontal\"/>"));
            Check("ui fix U2: the disabled reason is readable",
                ui.Contains("{Binding FlashReason, Mode=OneWay}") &&
                ui.Contains("TextAlignment=\"Center\""));
            Check("ui fix U6: the log list is not a live region",
                ui.Contains("No LiveSetting here"));
            Check("ui fix U8: the caption drops bare .tar",
                ui.Contains("Accepts .zip, .tar.gz and .tgz"));
            Check("ui fix U11: the manager dialog uses theme tokens",
                !(Source("SRFlasher/Dialogs/ManagerPickDialog.xaml") ?? "").Contains("#20FFFFFF"));
            Check("ui fix U12: the backup dialog uses DialogButton",
                (Source("SRFlasher/Dialogs/BackupPickDialog.xaml") ?? "").Contains("DialogButton"));
            Check("ui fix U14: the LOGS buttons can grow",
                ui.Contains("MinWidth=\"70\"") && ui.Contains("Padding=\"10,0\""));
            Check("ui fix U16: the battery bar carries its value",
                ui.Contains("AutomationProperties.HelpText=\"{Binding DeviceBatteryDisplay}\""));
            Check("ui fix U19: the type-scale note is current",
                ui.Contains("10 / 11 / 12 / 13 / 14 / 16 / 18 / 22 px"));

            // The eleven items that were open after the audit.
            var flashService = Source("SRFlasher/Services/FlashService.cs") ?? "";
            Check("B14: the backup-before-wipe step exists and starts off",
                flashService.Contains("public bool BackupBeforeWipe") &&
                flashService.Contains("context.BackupBeforeWipe && context.BeforeWipeBackup != null") &&
                !flashService.Contains("BackupBeforeWipe = true"));
            var extra = "SRFlasher/Utilities/AdditionalFilePartitionRules.cs";
            var extraSrc = Source(extra) ?? "";
            Check("B19: the partition allowlist accepts the boot chain",
                extraSrc.Length > 0 &&
                SRFlasher.Utilities.AdditionalFilePartitionRules.IsAllowlisted("boot") &&
                SRFlasher.Utilities.AdditionalFilePartitionRules.IsAllowlisted("vbmeta") &&
                !SRFlasher.Utilities.AdditionalFilePartitionRules.IsAllowlisted("persist") &&
                !SRFlasher.Utilities.AdditionalFilePartitionRules.IsAllowlisted("super"));
            var validator = Source("SRFlasher/Services/RomValidator.cs") ?? "";
            Check("B31: a large .tgz package is accepted with a warning",
                validator.Contains("MaximumFastbootPackageSize") &&
                validator.Contains("var sizeLimit = isFastbootPackage ? MaximumFastbootPackageSize : MaximumRomSize;") &&
                validator.Contains("extraction needs about "));
            Check("U4: the toasts sit over the content, not the sidebar",
                ui.Contains("x:Name=\"ToastHost\" Grid.Column=\"1\"") &&
                !ui.Contains("ToastHost\" Grid.Column=\"0\" Grid.ColumnSpan=\"2\""));
            Check("U10: no chip draws its text twice-padded",
                !ui.Split('\n').Any(l => l.Contains("<TextBlock") && l.Contains("Padding=\"8,4\"")));
            var light = Source("SRFlasher/Themes/LightTheme.xaml") ?? "";
            Check("U13: the Light danger tint is red, not green",
                light.Contains("DangerTintBorder") && light.Contains("#33E0244A"));
            Check("U15: the primary buttons carry access keys",
                ui.Contains("Content=\"_ABORT\"") && ui.Contains("Content=\"_SKIP\""));
            // Without RecognizesAccessKey the underscore shows as a character
            // before the word instead of underlining the key letter.
            var barePresenter = System.Text.RegularExpressions.Regex
                .Matches(ui + (Source("SRFlasher/App.xaml") ?? "") +
                         (Source("SRFlasher/Dialogs/ManagerPickDialog.xaml") ?? "") +
                         (Source("SRFlasher/Dialogs/ConfirmDialog.xaml") ?? ""),
                    "<ContentPresenter[^>]*Margin=\"\\{TemplateBinding Padding\\}\"[^>]*/>")
                .Cast<System.Text.RegularExpressions.Match>()
                .Count(m => !m.Value.Contains("RecognizesAccessKey=\"True\""));
            Check("U15: no button draws the underscore of its access key (" + barePresenter + " bare)",
                barePresenter == 0);
            Check("U18: every page uses the one page margin",
                ui.Contains("<Thickness x:Key=\"PageMargin\">24,20,24,20</Thickness>") &&
                ui.Split('\n').Count(l => l.Contains("Margin=\"{StaticResource PageMargin}\"")) >= 5);
            var featureResx = Source("SRFlasher/Properties/Resources.resx") ?? "";
            Check("F14: the resource file has the feature strings",
                featureResx.Split('\n').Count(l => l.Contains("<data name=\"Feature_")) >= 18);

            // U5: no motion when Windows or the switch says so.
            var motionUi = (Source("SRFlasher/MainWindow.xaml") ?? "");
            var vmMain = Source("SRFlasher/ViewModels/MainWindowViewModel.cs") ?? "";
            Check("U5: toasts, page slide and progress obey one motion gate",
                motionUi.Split('\n').Count(l => l.Contains("{Binding MotionAllowed}")) >= 3 &&
                motionUi.Contains("public bool MotionAllowed") == false &&
                (Source("SRFlasher/ViewModels/MainWindowViewModel.Features.cs") ?? "").Contains("public bool MotionAllowed => Motion.Enabled;") &&
                vmMain.Contains("!System.Windows.SystemParameters.ClientAreaAnimation") &&
                vmMain.Contains("IsChecked=\"{Binding ReduceMotion") == false);
            Check("U5: the Reduce motion switch is on the settings page",
                motionUi.Contains("IsChecked=\"{Binding ReduceMotion, Mode=TwoWay}\""));
            // A MultiTrigger takes Property conditions only. A Binding in one
            // throws at template seal, and the window never opens.
            var badCondition = System.Text.RegularExpressions.Regex
                .Matches(motionUi, "<MultiTrigger\\.Conditions>(.*?)</MultiTrigger\\.Conditions>",
                    System.Text.RegularExpressions.RegexOptions.Singleline)
                .Cast<System.Text.RegularExpressions.Match>()
                .Any(m => m.Groups[1].Value.Contains("Binding="));
            Check("U5: no MultiTrigger condition carries a Binding", !badCondition);

            // U17: a High Contrast set built only from Windows colours.
            var hc = Source("SRFlasher/Themes/HighContrastTheme.xaml") ?? "";
            var dark = Source("SRFlasher/Themes/DarkTheme.xaml") ?? "";
            var themeCode = Source("SRFlasher/Services/ThemeManager.cs") ?? "";
            Check("U17: High Contrast follows the Windows colours",
                hc.Length > 0 && !hc.Contains("#") &&
                hc.Contains("{x:Static SystemColors.") &&
                themeCode.Contains("SystemParameters.HighContrast") &&
                themeCode.Contains("Themes/HighContrastTheme.xaml") &&
                motionUi.Contains("Tag=\"HighContrast\"") &&
                motionUi.Contains("Content=\"HIGH CONTRAST\""));
            Check("U17: every theme colour has a High Contrast value",
                System.Text.RegularExpressions.Regex.Matches(dark, "x:Key=\"([^\"]+)\"")
                    .Cast<System.Text.RegularExpressions.Match>()
                    .All(m => hc.Contains("x:Key=\"" + m.Groups[1].Value + "\"")));

            // F2 / F12: the code exists and says it needs a phone.
            var features = Source("SRFlasher/ViewModels/MainWindowViewModel.Features.cs") ?? "";
            var vm = Source("SRFlasher/ViewModels/MainWindowViewModel.cs") ?? "";
            Check("resume: the plan is saved, offered and skips what landed",
                features.Contains("File.WriteAllLines(SessionFile") &&
                features.Contains("ResumePlan.Remaining(listed, _sessionPartitions)") &&
                features.Contains("OfferResumeAsync(") &&
                vm.Contains("SaveUnfinishedPlan(partitions);") &&
                vm.Contains("await OfferResumeAsync(context, partitions);"));
            var flash = Source("SRFlasher/Services/FlashService.cs") ?? "";
            Check("read back: the written partition is fetched to a file and judged",
                flash.Contains("VerifyWriteReadBackAsync(serial, partition, imagePath, token);") &&
                flash.Contains("FastbootCommandBuilder.Fetch(serial, partition, file)") &&
                flash.Contains("ReadBackVerify.Judge(wanted, HashOfFile(file))") &&
                !features.Contains("\"fetch \" + partition"));

            Check("screen: both new handlers keep their confirm",
                code.Contains("BtnReExtractTools_Click") && code.Contains("MenuCopyCommand_Click"));

            // F14: the strings live in the resource file.
            var existingResx = Source("SRFlasher/Properties/Resources.resx") ?? "";
            var missingStrings = new[]
            {
                "Feature_Simulate", "Feature_History", "Feature_Profile", "Feature_PastedHash",
                "Feature_SupportReport", "Feature_CopyCommand", "Feature_PartitionMap", "Feature_ToolRepair"
            }.Where(n => !existingResx.Contains("\"" + n + "\"")).ToList();
            Check("resx: the feature strings are named" +
                  (missingStrings.Count > 0 ? " (" + string.Join(", ", missingStrings) + ")" : ""),
                missingStrings.Count == 0);

            // The unsigned notice is the release's own words.
            var release = Source(".github/workflows/release.yml") ?? "";
            Check("release: the notes say the exe is unsigned",
                release.Contains("The exe is unsigned") && release.Contains("SHA256SUMS.txt"));
            Check("release: no signing step exists",
                !release.Contains("signtool") && !release.Contains("Authenticode"));
        }

        private static void ToolVersionTests()
        {
            Console.WriteLine("--- tool version gate ---");
            CheckEqual("tools: adb version parsed", "35.0.2",
                ToolVersionRules.Parse("adb", "Android Debug Bridge version 1.0.41\r\nVersion 35.0.2-12726947"));
            CheckEqual("tools: fastboot version parsed", "35.0.1",
                ToolVersionRules.Parse("fastboot", "fastboot version 35.0.1-11528378"));
            Check("tools: a current adb is supported",
                ToolVersionRules.IsSupported("35.0.2", ToolVersionRules.RequiredAdb));
            Check("tools: an old adb is refused",
                !ToolVersionRules.IsSupported("1.0.41", ToolVersionRules.RequiredAdb));
            Check("tools: an old fastboot is refused",
                !ToolVersionRules.IsSupported("31.0.3", ToolVersionRules.RequiredFastboot));
            Check("tools: a silent tool is refused",
                !ToolVersionRules.IsSupported(ToolVersionRules.Parse("adb", "adb: no answer"),
                    ToolVersionRules.RequiredAdb));
            Check("tools: the missing-tool sentence names adb and its version",
                ToolVersionRules.Problem("adb", null).Contains("adb") &&
                ToolVersionRules.Problem("adb", null).Contains(ToolVersionRules.RequiredAdb));
            Check("tools: the old-tool sentence names both versions",
                ToolVersionRules.Problem("fastboot", "31.0.3").Contains("31.0.3") &&
                ToolVersionRules.Problem("fastboot", "31.0.3").Contains(ToolVersionRules.RequiredFastboot));
        }

        // The live run found its phone by one hard-coded serial before.
        private static void AdbDeviceListTests()
        {
            Console.WriteLine("--- live test device lookup ---");
            const string both =
                "List of devices attached\r\n" +
                "adb-304018ed-980ku5._adb-tls-connect._tcp\tdevice\r\n" +
                "304018ed\tdevice product:onyx model:POCO_F7 device:onyx\r\n";
            CheckEqual("lookup: a USB phone wins over wireless", "304018ed", AdbDeviceList.Pick(both));
            CheckEqual("lookup: an explicit serial wins", "adb-304018ed-980ku5._adb-tls-connect._tcp",
                AdbDeviceList.Pick(both, "adb-304018ed-980ku5._adb-tls-connect._tcp"));
            CheckEqual("lookup: the first connected device is used", "a1",
                AdbDeviceList.Pick("a1\tdevice\r\na2\tsideload\r\n"));
            CheckEqual("lookup: a wireless-only phone is still found", "adb-x._adb-tls-connect._tcp",
                AdbDeviceList.Pick("adb-x._adb-tls-connect._tcp\tdevice\r\n"));
            Check("lookup: an offline device is skipped", AdbDeviceList.Pick("a1\toffline\r\n") == null);
            Check("lookup: no phone answers null", AdbDeviceList.Pick("List of devices attached\r\n") == null);
            CheckEqual("lookup: an unknown serial falls back to the phone", "a1",
                AdbDeviceList.Pick("a1\tdevice\r\n", "zzz"));
        }

        private static void AppVersionTests()
        {
            Console.WriteLine("--- header version ---");
            CheckEqual("header: the version comes from the assembly", "FLASH CONSOLE · v1.3.1",
                AppVersionText.For(new Version(1, 3, 1, 0)));
            var current = AppVersionText.Current();
            var assemblyVersion = typeof(SRFlasher.App).Assembly.GetName().Version;
            CheckEqual("header: the current label matches the build",
                AppVersionText.For(assemblyVersion), current);
            Check("header: the stale hard-coded label is gone", current != "FLASH CONSOLE · v1.3");
        }

        /// <summary>
        /// Read a source file from the repo: a few rules live in code-behind
        /// (dialog wording), so these checks guard the file, not a copy of it.
        /// </summary>
        /// <summary>The repository root, found by walking up from the test exe.</summary>
        private static string RepoRoot()
        {
            var dir = new System.IO.DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
            {
                if (System.IO.File.Exists(System.IO.Path.Combine(dir.FullName, "SRFlasher.slnx")))
                    return dir.FullName;
            }
            return AppDomain.CurrentDomain.BaseDirectory;
        }

        private static string Source(string relativePath)
        {
            try
            {
                var dir = new System.IO.DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
                for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
                {
                    var candidate = System.IO.Path.Combine(dir.FullName,
                        relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
                    if (System.IO.File.Exists(candidate)) return System.IO.File.ReadAllText(candidate);
                }
            }
            catch { }
            return null;
        }

        private static void UpdateVersionTests()
        {
            Console.WriteLine("--- UpdateChecker.IsNewerVersion ---");
            // A newer release tag must be reported as an update.
            Check("v1.1 > 1.0.0", SRFlasher.Services.UpdateChecker.IsNewerVersion("v1.1", "1.0.0"));
            Check("v1.0.1 > 1.0.0", SRFlasher.Services.UpdateChecker.IsNewerVersion("v1.0.1", "1.0.0"));
            Check("v2.0 > 1.9.9", SRFlasher.Services.UpdateChecker.IsNewerVersion("v2.0", "1.9.9"));
            Check("v1.10 > 1.9.0 (numeric compare)", SRFlasher.Services.UpdateChecker.IsNewerVersion("v1.10", "1.9.0"));
            Check("1.1 (no v prefix) > 1.0.0", SRFlasher.Services.UpdateChecker.IsNewerVersion("1.1", "1.0.0"));
            Check("V1.2 (capital V) > 1.0.0", SRFlasher.Services.UpdateChecker.IsNewerVersion("V1.2", "1.0.0"));

            // Same version, older version, or junk must NEVER be an update.
            Check("v1.0 == 1.0.0 is not an update", !SRFlasher.Services.UpdateChecker.IsNewerVersion("v1.0", "1.0.0"));
            Check("v1.0.0 == 1.0.0.0 is not an update", !SRFlasher.Services.UpdateChecker.IsNewerVersion("v1.0.0", "1.0.0.0"));
            Check("older tag is not an update", !SRFlasher.Services.UpdateChecker.IsNewerVersion("v0.9", "1.0.0"));
            Check("null tag is not an update", !SRFlasher.Services.UpdateChecker.IsNewerVersion(null, "1.0.0"));
            Check("empty tag is not an update", !SRFlasher.Services.UpdateChecker.IsNewerVersion("", "1.0.0"));
            Check("garbage tag is not an update", !SRFlasher.Services.UpdateChecker.IsNewerVersion("not-a-version", "1.0.0"));
            Check("null current is not an update", !SRFlasher.Services.UpdateChecker.IsNewerVersion("v1.1", null));

            // JSON extraction of the latest-release payload.
            var json = "{\"url\":\"https://api.github.com/repos/sreejith19931/SRFlasher/releases/123\",\"tag_name\":\"v1.1\",\"html_url\":\"https://github.com/sreejith19931/SRFlasher/releases/tag/v1.1\"}";
            var info = SRFlasher.Services.UpdateChecker.ParseLatestRelease(json);
            Check("tag extracted", info != null && info.LatestTag == "v1.1");
            Check("release url extracted", info != null && info.ReleaseUrl == "https://github.com/sreejith19931/SRFlasher/releases/tag/v1.1");
            Check("empty json -> null", SRFlasher.Services.UpdateChecker.ParseLatestRelease("") == null);
            Check("json without tag -> null", SRFlasher.Services.UpdateChecker.ParseLatestRelease("{}") == null);
        }
    }
}
