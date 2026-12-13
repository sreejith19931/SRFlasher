using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using SRFlasher.Services;
using SRFlasher.Utilities;

// Live end-to-end checks against a CONNECTED phone and real ROM packages.
// Run with:  SRFlasher.Tests.exe --live
// Everything here is non-destructive: it reads the device, validates packages
// and extracts images to the PC. No flashing, no rebooting, no wiping.
namespace SRFlasher.Tests
{
    public static class LiveTests
    {
        private static int _pass;
        private static int _fail;
        private static int _skip;
        private static readonly List<string> Failures = new List<string>();

        // adb's serial is the USB serial ("304018ed") or, on wireless
        // debugging, the mDNS name ("adb-304018ed-980ku5._adb-tls-connect._tcp").
        // Addressing the hardware serial in the wireless case fails every
        // command with "device '304018ed' not found", so Run() resolves the
        // serial adb is actually using before any device check.
        // Both come from the environment so the live run is not tied to one
        // PC. They fall back to the author's setup for convenience.
        // Nothing here is tied to one PC: the phone comes from --serial=<s>,
        // SRFLASHER_TEST_SERIAL or the first connected device, and the ROMs
        // from --roms=<folder> or SRFLASHER_TEST_ROMS.
        private static string Serial = Environment.GetEnvironmentVariable("SRFLASHER_TEST_SERIAL");
        private static string RomDir = Environment.GetEnvironmentVariable("SRFLASHER_TEST_ROMS");

        private static string RrRom => Path.Combine(RomDir ?? string.Empty, "ResurrectedRemix-20261203-OFFICIAL-onyx.zip");
        private static string NeoRom => Path.Combine(RomDir ?? string.Empty, "Neoteric-OS_onyx-5.0-20261203_015230.zip");
        private static string StubRom => Path.Combine(RomDir ?? string.Empty, "ResurrectedRemix-without-payload.zip");
        private static bool RomsAvailable =>
            !string.IsNullOrWhiteSpace(RomDir) && File.Exists(RrRom) && File.Exists(NeoRom);

        private static string ArgValue(string[] args, string name)
        {
            if (args == null) return null;
            var prefix = name + "=";
            var hit = args.FirstOrDefault(a => a != null &&
                a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            return hit == null ? null : hit.Substring(prefix.Length);
        }

        public static int Run(string[] args)
        {
            var serialArg = ArgValue(args, "--serial");
            if (!string.IsNullOrWhiteSpace(serialArg)) Serial = serialArg.Trim();
            var romsArg = ArgValue(args, "--roms");
            if (!string.IsNullOrWhiteSpace(romsArg)) RomDir = romsArg.Trim();

            Console.WriteLine("=== LIVE CHECKS ===");

            Tools();
            ResolveSerial();
            if (string.IsNullOrWhiteSpace(Serial))
            {
                Console.WriteLine();
                Console.WriteLine("No phone found. Connect one with USB debugging on, or pass " +
                                  "--serial=<serial> / set SRFLASHER_TEST_SERIAL.");
                return 1;
            }

            Device();
            Commands();
            Images();
            if (RomsAvailable)
            {
                RomValidation();
                PayloadExtraction();
            }
            else
            {
                Skip("ROM validation and payload extraction",
                    "no ROM folder: set SRFLASHER_TEST_ROMS or pass --roms=<folder>");
            }
            Managers();
            Updates();

            Console.WriteLine();
            Console.WriteLine("================ LIVE RESULT ================");
            Console.WriteLine(_pass + " passed, " + _fail + " failed, " + _skip + " skipped");
            foreach (var f in Failures) Console.WriteLine("  FAIL  " + f);
            // A skipped precondition is not a pass: a live run that proves
            // nothing must not report success.
            if (_skip > 0)
            {
                Console.WriteLine(_skip + " check group(s) were SKIPPED — this run is incomplete.");
                return 1;
            }
            return _fail == 0 ? 0 : 1;
        }

        private static void Skip(string name, string why)
        {
            _skip++;
            Console.WriteLine("SKIP  " + name + "   [" + why + "]");
        }

        private static void Check(string name, bool ok, string detail = "")
        {
            var suffix = string.IsNullOrEmpty(detail) ? "" : "   [" + detail + "]";
            if (ok) { _pass++; Console.WriteLine("PASS  " + name + suffix); }
            else { _fail++; Failures.Add(name); Console.WriteLine("FAIL  " + name + suffix); }
        }

        // Pick the serial 'adb devices' reports, preferring a USB transport
        // when the phone is attached both ways (fastboot and the app's -s
        // commands need the hardware serial).
        private static void ResolveSerial()
        {
            var devices = Run(ToolPathResolver.GetToolPath("adb"), "devices -l");
            var resolved = AdbDeviceList.Pick(devices, Serial);
            if (!string.IsNullOrWhiteSpace(resolved)) Serial = resolved;
            Console.WriteLine();
            Console.WriteLine("--- connection ---");
            Console.WriteLine("      adb serial in use: " +
                              (string.IsNullOrWhiteSpace(Serial) ? "(none)" : Serial));
        }

        // adb and fastboot report failures on the FIRST line with an
        // "adb.exe: …" / "fastboot.exe: …" prefix — "device '304018ed' not
        // found", "more than one device/emulator", "no devices/emulators
        // found". The previous filter looked for two phrases only, so those
        // errors counted as PASS on a 36-character error string.
        private static bool LooksLikeToolError(string output)
        {
            if (string.IsNullOrWhiteSpace(output)) return true;
            var first = One(output).ToLowerInvariant();
            if (first.StartsWith("adb.exe:", StringComparison.Ordinal) ||
                first.StartsWith("adb:", StringComparison.Ordinal) ||
                first.StartsWith("fastboot.exe:", StringComparison.Ordinal) ||
                first.StartsWith("fastboot:", StringComparison.Ordinal) ||
                first.StartsWith("error:", StringComparison.Ordinal) ||
                first.StartsWith("[timeout", StringComparison.Ordinal) ||
                first.StartsWith("[ex", StringComparison.Ordinal))
                return true;
            var all = output.ToLowerInvariant();
            return all.Contains("unknown command") ||
                   all.Contains("inaccessible or not found") ||
                   all.Contains("no devices/emulators found") ||
                   all.Contains("more than one device");
        }

        private static string One(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var line = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            return line.Trim();
        }

        private static string Run(string tool, string args, int timeoutMs = 60000)
        {
            try
            {
                var psi = new ProcessStartInfo(tool, args)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    var so = p.StandardOutput.ReadToEndAsync();
                    var se = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(timeoutMs))
                    {
                        try { p.Kill(); } catch { }
                        return "[TIMEOUT after " + timeoutMs / 1000 + " s]";
                    }
                    return ((so.Result ?? "") + (se.Result ?? "")).Trim();
                }
            }
            catch (Exception ex) { return "[EX " + ex.Message + "]"; }
        }

        // ---------------------------------------------------------------- tools
        private static void Tools()
        {
            Console.WriteLine();
            Console.WriteLine("--- tools ---");
            foreach (var tool in new[] { "adb", "fastboot", "payload-dumper-go" })
            {
                var path = ToolPathResolver.GetToolPath(tool);
                Check("resolve " + tool, File.Exists(path), path);
            }
            var version = Run(ToolPathResolver.GetToolPath("adb"), "version");
            Check("adb runs", version.Contains("Android Debug Bridge"), One(version));
            var fb = Run(ToolPathResolver.GetToolPath("fastboot"), "--version");
            Check("fastboot runs", fb.IndexOf("fastboot", StringComparison.OrdinalIgnoreCase) >= 0, One(fb));
            var dumper = Run(ToolPathResolver.GetToolPath("payload-dumper-go"), "-h");
            Check("payload-dumper-go runs",
                  !dumper.StartsWith("[EX") && !dumper.StartsWith("[TIMEOUT"), One(dumper));
        }

        // --------------------------------------------------------------- device
        private static void Device()
        {
            Console.WriteLine();
            Console.WriteLine("--- device ---");
            var devices = Run(ToolPathResolver.GetToolPath("adb"), "devices -l");
            Check("phone visible to adb", devices.Contains(Serial), One(devices));

            var mode = "";
            try { mode = new FlashService().DetectModeAsync(Serial, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (Exception ex) { mode = "[EX " + ex.Message + "]"; }
            Check("DetectModeAsync reports a live mode",
                  !string.IsNullOrWhiteSpace(mode) && !mode.StartsWith("["), mode);
        }

        // The exact command shapes the app builds. A wrong argument (the
        // "unknown command dumpsys" class of bug) shows up here immediately.
        private static void Commands()
        {
            Console.WriteLine();
            Console.WriteLine("--- device commands used by the app ---");
            var adb = ToolPathResolver.GetToolPath("adb");
            var s = "-s \"" + Serial + "\" ";

            var pairs = new[]
            {
                new[] { "getprop ro.build.version.release", "release" },
                new[] { "getprop ro.build.fingerprint", "fingerprint" },
                new[] { "getprop ro.boot.slot_suffix", "slot suffix" },
                new[] { "getprop sys.boot_completed", "boot completed" },
                new[] { "uname -r", "kernel" },
                new[] { "dumpsys battery", "battery" },
                new[] { "df -B1 /data", "df /data" },
                new[] { "pm list packages -3", "third-party packages" },
                new[] { "dumpsys package", "dumpsys package" },
            };

            foreach (var pair in pairs)
            {
                var big = pair[0] == "dumpsys package";
                var output = Run(adb, s + "shell " + pair[0], big ? 180000 : 60000);
                var bad = LooksLikeToolError(output);
                Check("shell " + pair[1], !bad && output.Trim().Length > 0,
                      bad ? One(output) : output.Length + " chars");
            }

            // The low-battery guard reads this exact output.
            var battery = Run(adb, s + "shell dumpsys battery");
            var levelLine = battery.Split('\n').FirstOrDefault(l => l.Contains("level:")) ?? "";
            var level = 0;
            var digits = new string(levelLine.Where(char.IsDigit).ToArray());
            int.TryParse(digits, out level);
            Check("battery level readable", level > 0 && level <= 100, level + "%");

            var product = Run(adb, s + "shell getprop ro.product.device");
            Check("codename readable",
                  !LooksLikeToolError(product) && product.Trim().Length > 0 && !product.Contains("unknown"),
                  product.Trim());

            // su without a grant must answer fast, never hang the app.
            var sw = Stopwatch.StartNew();
            var su = Run(adb, s + "shell su -c id", 20000);
            sw.Stop();
            Check("su probe answers within 20 s", sw.ElapsedMilliseconds < 20000,
                  (su.Contains("uid=0") ? "root present" : "no root") + ", " + sw.ElapsedMilliseconds + " ms");
        }

        // --------------------------------------------------------------- images
        private static void Images()
        {
            Console.WriteLine();
            Console.WriteLine("--- images ---");
            var saved = FindSavedImage("init_boot.img");
            Check("saved init_boot.img exists on the PC", saved != null, saved ?? "(not under Documents\\SRFlasher\\SavedImages)");
            if (saved != null)
            {
                var magic = new byte[8];
                using (var fs = File.OpenRead(saved)) fs.Read(magic, 0, 8);
                Check("saved init_boot.img has a valid Android boot header",
                      System.Text.Encoding.ASCII.GetString(magic) == "ANDROID!",
                      new FileInfo(saved).Length / 1024 + " KB");
            }

            var routing = new[]
            {
                new[] { "init_boot.img", "init_boot" },
                new[] { "boot.img", "boot" },
                new[] { "vbmeta.img", "vbmeta" },
                new[] { "dtbo.img", "dtbo" },
            };
            foreach (var pair in routing)
            {
                var part = AdditionalFileRules.GuessPartitionImage(pair[0]);
                Check("route " + pair[0], string.Equals(part, pair[1], StringComparison.OrdinalIgnoreCase), part);
            }
            Check("patched image recognised",
                  AdditionalFileRules.LooksLikePatchedImage("magisk_patched-27000_x1y2z.img"), "magisk_patched");
        }

        // ------------------------------------------------------- ROM validation
        private static void RomValidation()
        {
            Console.WriteLine();
            Console.WriteLine("--- ROM validation ---");
            var v = new RomValidator();

            foreach (var rom in new[] { RrRom, NeoRom })
            {
                var name = Path.GetFileName(rom);
                var result = v.ValidateAsync(rom).GetAwaiter().GetResult();
                var errors = result.Errors ?? new string[0];
                Check("validate " + name, errors.Length == 0 && result.IsValid,
                      errors.Length == 0
                          ? ((result.Warnings == null ? 0 : result.Warnings.Length) + " warning(s)")
                          : string.Join(" | ", errors));
            }

            string reason;
            var gate = v.TryCheckUpdatePackage(RrRom, out reason);
            Check("RR accepted by the sideload gate", gate, gate ? "" : reason);
            gate = v.TryCheckUpdatePackage(NeoRom, out reason);
            Check("Neoteric accepted by the sideload gate", gate, gate ? "" : reason);
            gate = v.TryCheckUpdatePackage(StubRom, out reason);
            Check("5 KB payload shell rejected by the gate", !gate, reason);

            var junk = Path.Combine(Path.GetTempPath(), "srf-live-junk.zip");
            File.WriteAllText(junk, "this is not a zip at all");
            gate = v.TryCheckUpdatePackage(junk, out reason);
            Check("corrupt zip rejected without a crash", !gate, reason);
            try { File.Delete(junk); } catch { }
        }

        // --------------------------------------------------- payload extraction
        private static void PayloadExtraction()
        {
            Console.WriteLine();
            Console.WriteLine("--- payload.bin extraction (the app's own extractor) ---");
            var rrOut = ExtractInitBoot(RrRom, "RR");
            var neoOut = ExtractInitBoot(NeoRom, "Neoteric");

            var saved = FindSavedImage("init_boot.img");
            if (rrOut != null && saved != null)
                Check("RR extraction is deterministic (matches GUIDED ROOT's saved copy)",
                      string.Equals(Sha(rrOut), Sha(saved), StringComparison.OrdinalIgnoreCase),
                      Sha(rrOut).Substring(0, Math.Min(16, Sha(rrOut).Length)));

            if (rrOut != null && neoOut != null)
                Check("RR and Neoteric init_boot differ (different ROMs)",
                      !string.Equals(Sha(rrOut), Sha(neoOut), StringComparison.OrdinalIgnoreCase), "");

            foreach (var f in new[] { rrOut, neoOut })
                try { if (f != null && File.Exists(f)) File.Delete(f); } catch { }
        }

        private static string ExtractInitBoot(string rom, string label)
        {
            var payloadTmp = Path.Combine(Path.GetTempPath(), "srf-live-payload.bin");
            var outImg = Path.Combine(Path.GetTempPath(), "srf-live-" + label + "-init_boot.img");
            var sw = Stopwatch.StartNew();
            try
            {
                using (var zip = ZipFile.OpenRead(rom))
                {
                    var entry = PayloadExtractor.FindPayloadEntry(zip);
                    if (entry == null)
                    {
                        Check(label + ": payload.bin found in the zip", false, "no payload.bin");
                        return null;
                    }
                    Console.WriteLine("      " + label + " payload entry: " + entry.FullName +
                                      " (" + entry.Length / 1024 / 1024 + " MB)");
                    if (File.Exists(payloadTmp)) File.Delete(payloadTmp);
                    entry.ExtractToFile(payloadTmp, true);
                }
                var ok = PayloadExtractor.TryExtract(payloadTmp, "init_boot", outImg,
                    m => Console.WriteLine("        " + m));
                var exists = File.Exists(outImg) && new FileInfo(outImg).Length > 1024 * 1024;
                var magic = "";
                if (exists)
                {
                    var buf = new byte[8];
                    using (var fs = File.OpenRead(outImg)) fs.Read(buf, 0, 8);
                    magic = System.Text.Encoding.ASCII.GetString(buf);
                }
                sw.Stop();
                Check(label + ": init_boot extracted from payload.bin",
                      ok && exists && magic == "ANDROID!",
                      (exists ? new FileInfo(outImg).Length / 1024 + " KB, " + magic : "no image") +
                      ", " + sw.Elapsed.TotalSeconds.ToString("F0") + " s");
                return File.Exists(outImg) ? outImg : null;
            }
            catch (Exception ex)
            {
                Check(label + ": init_boot extracted from payload.bin", false, ex.Message);
                return null;
            }
            finally
            {
                try { if (File.Exists(payloadTmp)) File.Delete(payloadTmp); } catch { }
            }
        }

        // The app files saved images under the serial it was talking to, and
        // adb's serial changes with the transport (USB "304018ed" vs the
        // wireless "adb-304018ed-…._adb-tls-connect._tcp"). Look in the
        // current one first, then under any phone folder, so the check tests
        // the image rather than the connection shape.
        private static string FindSavedImage(string fileName)
        {
            var root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "SRFlasher", "SavedImages");
            var exact = Path.Combine(root, Serial, fileName);
            if (File.Exists(exact)) return exact;
            if (!Directory.Exists(root)) return null;
            foreach (var dir in Directory.GetDirectories(root))
            {
                var candidate = Path.Combine(dir, fileName);
                if (File.Exists(candidate)) return candidate;
            }
            return null;
        }

        private static string Sha(string path)
        {
            try
            {
                using (var sha = SHA256.Create())
                using (var fs = File.OpenRead(path))
                    return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "");
            }
            catch { return ""; }
        }

        // ------------------------------------------------------------- managers
        private static void Managers()
        {
            Console.WriteLine();
            Console.WriteLine("--- manager detection (live dumpsys) ---");
            var dump = Run(ToolPathResolver.GetToolPath("adb"),
                "-s \"" + Serial + "\" shell dumpsys package", 180000);
            Check("dumpsys package is readable", dump.Length > 100000, dump.Length + " chars");

            var any = false;
            foreach (var app in ManagerApps.All)
            {
                ManagerApps.PhoneHit hit;
                try { hit = ManagerApps.FindManagerInDumpsys(app, dump); }
                catch (Exception ex) { Check(app.Name + " scan", false, ex.Message); continue; }
                if (hit == null) { Console.WriteLine("      " + app.Name + ": not installed"); continue; }
                any = true;
                Console.WriteLine("      " + app.Name + ": " + hit.Package + " v" + hit.VersionName +
                                  (hit.Spoofed ? "  (spoofed)" : ""));
            }
            Check("at least one manager detected on the phone", any, "");

            var ks = ManagerApps.KernelSU;
            Check("manager catalog exposes KernelSU", ks != null, ks == null ? "" : ks.Name);
            var ksHit = ks == null ? null : ManagerApps.FindManagerInDumpsys(ks, dump);
            Check("KernelSU resolved to the installed (spoofed) package",
                  ksHit != null && ksHit.Spoofed,
                  ksHit == null ? "not found" : ksHit.Package + " / " + ksHit.VersionName);
            if (ksHit != null)
            {
                Check("spoofed install still reports a versionName",
                      !string.IsNullOrWhiteSpace(ksHit.VersionName), ksHit.VersionName);
                var normalized = ManagerApps.NormalizeVersion(ksHit.VersionName);
                Check("versionName normalizes to a bare version",
                      normalized == "3.4.2", normalized);
                Check("a remembered package name is honoured first",
                      ManagerApps.FindManagerInDumpsys(ks, dump, ksHit.Package) != null, ksHit.Package);
            }
        }

        // -------------------------------------------------------------- updates
        private static void Updates()
        {
            Console.WriteLine();
            Console.WriteLine("--- update check ---");
            UpdateChecker.UpdateInfo info;
            try { info = UpdateChecker.FetchLatestAsync(CancellationToken.None).GetAwaiter().GetResult(); }
            catch (Exception ex) { Check("releases API reachable", false, ex.Message); return; }

            Check("releases API reachable",
                  info != null && !string.IsNullOrWhiteSpace(info.LatestTag),
                  info == null ? "no answer" : info.LatestTag);
            if (info == null) return;

            Console.WriteLine("      latest tag      : " + info.LatestTag);
            Console.WriteLine("      portable zip   : " + (info.PortableZipUrl ?? "(none)"));
            Console.WriteLine("      all-in-one exe : " + (info.AllInOneExeUrl ?? "(none)"));
            var running = typeof(SRFlasher.App).Assembly.GetName().Version;
            var current = running.Major + "." + running.Minor + "." + running.Build;
            Console.WriteLine("      running version : " + current);
            Console.WriteLine("      is behind       : " + UpdateChecker.IsNewerVersion(info.LatestTag, current));
            Check("version comparison agrees with SemVer",
                  UpdateChecker.IsNewerVersion("v999.0", current) &&
                  !UpdateChecker.IsNewerVersion("v0.1", current), "");

            var tag = "";
            try { tag = ManagerApps.FetchLatestTagAsync(ManagerApps.KernelSU, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (Exception ex) { Check("manager release lookup", false, ex.Message); }
            Check("manager release lookup works", !string.IsNullOrWhiteSpace(tag), tag);
        }
    }
}
