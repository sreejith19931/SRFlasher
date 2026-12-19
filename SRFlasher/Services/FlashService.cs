using SRFlasher.Utilities;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SRFlasher.Services
{
    /// <summary>
    /// Describes a single flash operation request.
    /// </summary>
    public class FlashContext
    {
        public string Serial { get; set; }
        public string RomFilePath { get; set; }
        public List<string> SelectedPartitions { get; set; } = new List<string>();
        public bool WipeCache { get; set; }
        /// <summary>"system", "recovery", "bootloader", or null (= stay in the current mode after flashing).</summary>
        public string PostFlashTarget { get; set; }
        public bool RebootAfterFlash { get; set; } = true;
        /// <summary>"A", "B", "Both", or null (= auto: flash the active slot).</summary>
        public string TargetSlot { get; set; }
        /// <summary>Flash vbmeta with --disable-verity --disable-verification (required for many cross-ROM migrations).</summary>
        public bool DisableVerity { get; set; }
        /// <summary>Run a full factory wipe (fastboot -w) BEFORE flashing (clean install).</summary>
        public bool WipeData { get; set; }

        /// <summary>
        /// Save the boot chain before a clean wipe. On by default (SETTINGS can
        /// turn it off): the wipe erases userdata and nothing else is saved
        /// first, so a failed ROM leaves no way back.
        /// </summary>
        public bool BackupBeforeWipe { get; set; }

        /// <summary>The backup the caller supplies. Read-only; the wipe is skipped when it fails.</summary>
        public Func<CancellationToken, Task<FlashResult>> BeforeWipeBackup { get; set; }

        /// <summary>
        /// What the caller wants logged on success. A boot-chain write must not
        /// be reported as a ROM install, so the caller owns the wording.
        /// </summary>
        public string SuccessMessage { get; set; }
    }

    /// <summary>
    /// Result of a flash operation.
    /// </summary>
    public class FlashResult
    {
        public bool Success { get; set; }
        public string Message { get; set; }
        public string TechnicalDetails { get; set; }
        public ErrorTranslator.ErrorInfo ErrorInfo { get; set; }
        public TimeSpan Elapsed { get; set; }

        /// <summary>
        /// Partitions whose write reported OK on this run, in order. The session
        /// report names what was actually written instead of guessing it from
        /// the selection.
        /// </summary>
        public List<string> WrittenPartitions { get; set; } = new List<string>();

        public static FlashResult Ok(string message) =>
            new FlashResult { Success = true, Message = message };

        public static FlashResult Fail(string message,
            string technicalDetails = null,
            ErrorTranslator.ErrorInfo errorInfo = null) =>
            new FlashResult
            {
                Success = false,
                Message = message,
                TechnicalDetails = technicalDetails,
                ErrorInfo = errorInfo
            };
    }

    /// <summary>
    /// Progress reported while a flash operation is running.
    /// </summary>
    public class FlashProgressEventArgs : EventArgs
    {
        public int Percent { get; set; }
        public string Step { get; set; }
        public string Partition { get; set; }
        public string Message { get; set; }
    }

    /// <summary>
    /// Orchestrates the full ROM flashing pipeline: ADB/fastboot execution,
    /// payload.bin extraction via payload-dumper-go, partition flashing,
    /// cache wipe, and reboot. All operations support cancellation and progress
    /// reporting.
    /// </summary>
    public class FlashService
    {
        private readonly ProcessManager _processManager;
        private readonly ErrorTranslator _errorTranslator;
        private readonly LoggingService _logger;
        private readonly RomValidator _romValidator = new RomValidator();
        private CancellationTokenSource _cts;
        private readonly object _ctsLock = new object();

        public event EventHandler<FlashProgressEventArgs> ProgressChanged;
        public event EventHandler<string> LogMessage;

        /// <summary>
        /// Minimum battery percentage required before a flash is allowed (0 = disabled).
        /// </summary>
        public int MinBatteryLevel { get; set; } = 30;

        /// <summary>When the user explicitly confirms a low-battery flash at
        /// the popup, the pre-flight check logs a warning and continues
        /// instead of failing the run. Reset per flash by the view model.</summary>
        public bool AllowBelowMinBattery { get; set; }

        /// <summary>
        /// Hard-brick guard: anti-rollback consent. When set, FlashService
        /// asks (via this callback) before flashing on a device with an
        /// ACTIVE anti version — downgrading past it is irreversible. The
        /// VM wires a dialog here; without a handler the flash is REFUSED
        /// (fail-closed) instead of only logging a warning.
        /// </summary>
        public Func<int, System.Threading.Tasks.Task<bool>> AntiRollbackConsentRequest { get; set; }

        private static readonly string[] PayloadExtractablePartitions =
        {
            "boot", "vendor_boot", "init_boot", "dtbo", "recovery",
            "vbmeta", "vbmeta_system"
        };

        // Whitelist of characters allowed in an ADB/fastboot device serial.
        // Anything outside this set is rejected to prevent command injection
        // when the serial is interpolated into shell arguments.
        private static readonly Regex SerialRegex = new Regex(
            @"^[A-Za-z0-9:._-]+$", RegexOptions.Compiled);

        private static bool IsValidSerial(string serial)
        {
            return string.IsNullOrWhiteSpace(serial) || SerialRegex.IsMatch(serial);
        }

        /// <summary>
        /// fastboot serial argument. A wireless-adb TLS serial
        /// ("adb-&lt;ip&gt;-&lt;port&gt;-&lt;id&gt;") never matches a fastboot device — after
        /// the phone reboots to the bootloader from a wireless adb session,
        /// fastboot must run serial-less and address the single connected
        /// device. With no serial (or a TLS one) the argument is omitted.
        /// </summary>
        private static string Fb(string serial)
            => string.IsNullOrWhiteSpace(serial) || serial.StartsWith("adb-", StringComparison.OrdinalIgnoreCase)
                ? ""
                : $"-s \"{serial}\" ";

        public FlashService()
        {
            _processManager = new ProcessManager();
            _errorTranslator = new ErrorTranslator();
            _logger = LoggingService.Instance;
        }

        /// <summary>
        /// Cancel the currently running flash operation, if any.
        /// </summary>
        public void Cancel()
        {
            lock (_ctsLock)
            {
                _cts?.Cancel();
                Log("[FlashService] Cancellation requested by user.");
            }
        }

        private string AdbPath => ToolPathResolver.GetToolPath("adb");
        private string FastbootPath => ToolPathResolver.GetToolPath("fastboot");
        private string PayloadDumperPath => ToolPathResolver.GetToolPath("payload-dumper-go");

        #region Logging / progress helpers

        private void ReportProgress(int percent, string step, string partition = null, string message = null)
        {
            percent = Math.Max(0, Math.Min(100, percent));
            ProgressChanged?.Invoke(this, new FlashProgressEventArgs
            {
                Percent = percent,
                Step = step,
                Partition = partition,
                Message = message
            });
        }

        private void Log(string message)
        {
            // The ViewModel subscribes to LogMessage and persists the line
            // itself — writing here too doubled every line in the log file.
            // Log directly only when nobody is listening.
            if (LogMessage == null)
                _logger.Information(message);
            LogMessage?.Invoke(this, message);
        }

        /// <summary>
        /// Run a tool and log its output line-by-line. Returns the combined stdout.
        /// When <paramref name="verbose"/> is false, command and output logging is
        /// suppressed (used for periodic background polling).
        /// </summary>
        private async Task<string> RunToolAsync(string tool, string arguments, CancellationToken ct,
            Action<string> outputCallback = null, TimeSpan? timeout = null, bool verbose = true)
        {
            var result = await RunToolDetailedAsync(tool, arguments, ct, outputCallback, timeout, verbose);
            if (result.Cancelled)
                return null;

            var combinedOutput = new System.Text.StringBuilder();
            AppendToolOutput(combinedOutput, result.Output, "OUT");
            AppendToolOutput(combinedOutput, result.Error, "ERR");

            if (combinedOutput.Length > 0 && verbose)
            {
                Log(combinedOutput.ToString().TrimEnd());
            }

            // Fastboot writes most of its meaningful output (getvar results,
            // OKAY/FAILED lines, flash errors) to stderr, so the combined
            // stdout + stderr text must be returned for reliable parsing.
            var rawCombined = result.Output ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(result.Error))
                rawCombined = rawCombined + Environment.NewLine + result.Error;
            return rawCombined.Trim();
        }

        /// <summary>
        /// Same run as RunToolAsync, but hands back the process result so a
        /// caller can read the EXIT CODE — the only verdict 'adb sideload'
        /// gives that the phone accepted a package. A long transfer that logs
        /// its own percentage can pass logCombinedOutput:false so the whole
        /// progress stream is not written to the log a second time at the end.
        /// </summary>
        private async Task<ProcessManager.ProcessResult> RunToolDetailedAsync(string tool, string arguments,
            CancellationToken ct, Action<string> outputCallback = null, TimeSpan? timeout = null,
            bool verbose = true, bool logCombinedOutput = true)
        {
            var toolName = Path.GetFileNameWithoutExtension(tool);
            if (verbose)
                Log($"[{toolName}] {arguments}");

            var result = await _processManager.ExecuteAsync(tool, arguments, timeout, ct, outputCallback);

            if (result.Cancelled)
            {
                Log($"[{toolName}] operation cancelled.");
                return result;
            }

            if (result.TimedOut)
            {
                Log($"[{toolName}] operation timed out after {timeout?.TotalMilliseconds ?? 0}ms.");
            }

            if (logCombinedOutput)
            {
                var combinedOutput = new System.Text.StringBuilder();
                AppendToolOutput(combinedOutput, result.Output, "OUT");
                AppendToolOutput(combinedOutput, result.Error, "ERR");

                if (combinedOutput.Length > 0 && verbose)
                {
                    Log(combinedOutput.ToString().TrimEnd());
                }
            }

            return result;
        }

        /// <summary>
        /// Size-based timeout for a partition write. A fixed five minutes is
        /// enough for a boot image and far too short for a multi-GB super or
        /// system image, where a kill leaves a half-written partition. The
        /// floor stays at five minutes; the cap is 45.
        /// </summary>
        internal static TimeSpan TimeoutForImage(string imagePath, TimeSpan minimum)
        {
            try
            {
                var sizeMb = new FileInfo(imagePath).Length / (1024.0 * 1024.0);
                var seconds = 60 + sizeMb * 0.5;   // ~120 MB/min plus start-up
                var capped = Math.Min(seconds, TimeSpan.FromMinutes(45).TotalSeconds);
                return TimeSpan.FromSeconds(Math.Max(minimum.TotalSeconds, capped));
            }
            catch
            {
                return minimum;
            }
        }

        /// <summary>
        /// Merge stdout and stderr. fastboot prints OKAY/FAILED to stderr.
        /// </summary>
        private static string CombineOutput(ProcessManager.ProcessResult run)
        {
            var text = run?.Output ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(run?.Error))
                text = text + Environment.NewLine + run.Error;
            return text.Trim();
        }

        /// <summary>
        /// A write counts as done only when fastboot itself printed OKAY and no
        /// failure word appears. An empty output, a bare "Finished.", a timeout
        /// or a closed link is NOT a confirmed write.
        /// </summary>
        /// <summary>
        /// The exact partition name a write targets. Pure, so a test can lock it
        /// down: no slot means no suffix, and a slot is always lowercase.
        /// </summary>
        internal static string TargetPartition(string partition, string slot)
        {
            if (string.IsNullOrWhiteSpace(slot)) return partition;
            return partition + "_" + slot.Trim().TrimStart('_').ToLowerInvariant();
        }

        /// <summary>
        /// Attach this run's written partitions to a result. A failure, a
        /// cancel or a disconnect must name what landed before it stopped.
        /// </summary>
        /// <summary>Set once a bootloader refuses 'fastboot fetch' this run.</summary>
        private bool _fetchRefusedThisRun;

        /// <summary>
        /// F12: hash a written partition back from the phone and compare it with
        /// the image. A device that refuses 'fastboot fetch' answers CANNOT
        /// VERIFY; the temporary copy never stays behind.
        /// </summary>
        private async Task VerifyWriteReadBackAsync(string serial, string partition, string imagePath, CancellationToken ct)
        {
            if (_fetchRefusedThisRun || ct.IsCancellationRequested) return;
            string dir = null;
            try
            {
                var wanted = HashOfFile(imagePath);
                if (wanted == null) return;

                dir = Path.Combine(Path.GetTempPath(), "SRFlasher", "verify_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                var file = Path.Combine(dir, partition + ".img");
                Log("[Verify] Reading " + partition + " back from the phone...");
                var run = await RunToolDetailedAsync(FastbootPath,
                    FastbootCommandBuilder.Fetch(serial, partition, file), ct,
                    timeout: TimeSpan.FromMinutes(8), logCombinedOutput: false);
                if (run.Cancelled) return;

                var text = CombineOutput(run);
                if (!File.Exists(file) || new FileInfo(file).Length == 0)
                {
                    if (text.IndexOf("does not support", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        text.IndexOf("max-fetch-size", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        text.IndexOf("unknown command", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        _fetchRefusedThisRun = true;
                        Log("[Verify] This bootloader refuses 'fastboot fetch' — the rest of this run reports write confirmation only (CANNOT VERIFY).");
                    }
                    else
                    {
                        Log("[Verify] " + partition + ": CANNOT VERIFY — no image came back. " + text.Trim());
                    }
                    return;
                }

                var verdict = ReadBackVerify.Judge(wanted, HashOfFile(file));
                if (verdict == ReadBackVerify.Match)
                    Log("[✓] " + partition + " VERIFIED — the phone reads back the same hash as the image.");
                else if (verdict == ReadBackVerify.Mismatch)
                    Log("[ERROR] " + partition + " read-back MISMATCH — the phone does not hold what was written. Do not reboot; flash it again or restore a backup.");
                else
                    Log("[Verify] " + partition + ": CANNOT VERIFY — the read-back could not be compared.");
            }
            catch (Exception ex)
            {
                Log("[Verify] Read-back of " + partition + " could not run: " + ex.Message);
            }
            finally
            {
                try { if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            }
        }

        private static string HashOfFile(string path)
        {
            try
            {
                using (var sha = System.Security.Cryptography.SHA256.Create())
                using (var stream = File.OpenRead(path))
                    return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
            }
            catch { return null; }
        }

        private FlashResult RememberWritten(FlashResult result, List<string> written)
        {
            if (result == null) return null;
            if (result.Success)
            {
                // A clean run keeps its own wording; it only carries the list.
                result.WrittenPartitions = written == null ? new List<string>() : new List<string>(written);
                return result;
            }
            if (written != null && written.Count > 0)
                Log("[Flash] " + FlashRunRecord.Describe(written));
            return FlashRunRecord.Decorate(result, written);
        }

        /// <summary>
        /// Refuse a flash when adb/fastboot are missing or older than the
        /// versions this app needs. One sentence names the tool and the
        /// version, so the fix is obvious.
        /// </summary>
        private async Task<FlashResult> CheckFlashToolsAsync(CancellationToken ct)
        {
            var adbText = File.Exists(AdbPath)
                ? CombineOutput(await RunToolDetailedAsync(AdbPath, "version", ct, timeout: TimeSpan.FromSeconds(10)))
                : null;
            var adbVersion = ToolVersionRules.Parse("adb", adbText);
            if (!ToolVersionRules.IsSupported(adbVersion, ToolVersionRules.RequiredAdb))
            {
                var sentence = ToolVersionRules.Problem("adb", adbVersion);
                Log("[Tools] " + sentence);
                return FlashResult.Fail(sentence);
            }

            var fastbootText = File.Exists(FastbootPath)
                ? CombineOutput(await RunToolDetailedAsync(FastbootPath, "--version", ct, timeout: TimeSpan.FromSeconds(10)))
                : null;
            var fastbootVersion = ToolVersionRules.Parse("fastboot", fastbootText);
            if (!ToolVersionRules.IsSupported(fastbootVersion, ToolVersionRules.RequiredFastboot))
            {
                var sentence = ToolVersionRules.Problem("fastboot", fastbootVersion);
                Log("[Tools] " + sentence);
                return FlashResult.Fail(sentence);
            }

            Log("[Tools] adb " + adbVersion + ", fastboot " + fastbootVersion + " — supported.");
            return null;
        }

        internal static bool FastbootWriteConfirmed(string output)
        {
            if (string.IsNullOrWhiteSpace(output)) return false;
            var lower = output.ToLowerInvariant();
            if (lower.Contains("failed") || lower.Contains("error") ||
                lower.Contains("cannot flash") || lower.Contains("not allowed"))
                return false;
            return lower.Contains("okay");
        }

        // fastboot writes its normal progress ("Sending 'boot_b' … OKAY") to
        // stderr, so tagging every stderr line [ERR] made a clean flash read as
        // a wall of failures in the log and in COPY REPORT. Only stderr lines
        // that actually report a tool failure keep the [ERR] tag.
        private static readonly string[] ToolFailureMarkers =
            { "FAILED", "error:", "cannot", "not found", "no such" };

        private static bool LooksLikeToolFailure(string line)
        {
            foreach (var marker in ToolFailureMarkers)
            {
                if (line.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        private static void AppendToolOutput(System.Text.StringBuilder sb, string output, string prefix)
        {
            if (string.IsNullOrWhiteSpace(output))
                return;

            foreach (var line in output.Split(new[] { "\r\n", "\r", "\n" },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = line.Trim();
                if (string.IsNullOrWhiteSpace(trimmed))
                    continue;

                var tag = string.Equals(prefix, "ERR", StringComparison.Ordinal) && !LooksLikeToolFailure(trimmed)
                    ? "stderr"
                    : prefix;
                sb.AppendLine($"[{tag}] {trimmed}");
            }
        }

        #endregion

        #region Device detection

        /// <summary>
        /// Returns true when the given serial (or any device when serial is empty)
        /// is detected in fastboot/bootloader mode.
        /// </summary>
        public async Task<bool> IsDeviceInFastbootAsync(string serial, CancellationToken ct)
        {
            var args = string.IsNullOrWhiteSpace(serial) ? "devices" : $"{Fb(serial)}devices";
            var output = await RunToolAsync(FastbootPath, args, ct, verbose: false);
            if (output == null)
                return false;

            // One row parser for adb and fastboot: a TAB or SPACES between the
            // serial and the state, trimmed either way.
            foreach (var row in Utilities.AdbDeviceList.Rows(output))
            {
                if (row.Value.Equals("fastboot", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Query the bootloader lock state of a device in fastboot mode.
        /// Returns "Unlocked", "Locked", or "Unknown".
        /// </summary>
        public async Task<string> QueryBootloaderLockStateAsync(string serial, CancellationToken ct, bool verbose = true)
        {
            try
            {
                var args = string.IsNullOrWhiteSpace(serial)
                    ? "getvar unlocked"
                    : $"{Fb(serial)}getvar unlocked";
                var output = await RunToolAsync(FastbootPath, args, ct, verbose: verbose);

                if (output != null)
                {
                    var lower = output.ToLowerInvariant();
                    if (lower.Contains("unlocked: yes"))
                        return "Unlocked";
                    if (lower.Contains("unlocked: no"))
                        return "Locked";
                }

                var oemArgs = string.IsNullOrWhiteSpace(serial)
                    ? "oem device-info"
                    : $"{Fb(serial)}oem device-info";
                var oemOutput = await RunToolAsync(FastbootPath, oemArgs, ct, verbose: verbose);
                if (oemOutput != null)
                {
                    var lower = oemOutput.ToLowerInvariant();
                    if (lower.Contains("device unlocked: true") || lower.Contains("unlocked: true"))
                        return "Unlocked";
                    if (lower.Contains("device unlocked: false") || lower.Contains("unlocked: false"))
                        return "Locked";
                }
            }
            catch (Exception ex)
            {
                _logger.Debug("Error querying bootloader lock state: {Message}", ex.Message);
            }

            return "Unknown";
        }

        /// <summary>
        /// Query the active slot of an A/B device in fastboot mode.
        /// Returns "A", "B", or "Unknown" (or "N/A (Non-A/B)").
        /// </summary>
        public async Task<string> QueryActiveSlotAsync(string serial, CancellationToken ct, bool verbose = true)
        {
            try
            {
                var args = string.IsNullOrWhiteSpace(serial)
                    ? "getvar current-slot"
                    : $"{Fb(serial)}getvar current-slot";
                var output = await RunToolAsync(FastbootPath, args, ct, verbose: verbose);
                if (output == null)
                    return "Unknown";

                var match = System.Text.RegularExpressions.Regex.Match(output,
                    @"current-slot:\s*_?([a-bA-B0-1])",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (match.Success)
                {
                    var slot = match.Groups[1].Value.ToUpperInvariant();
                    return (slot == "0" || slot == "A") ? "A" : "B";
                }

                // Only an explicit "this variable does not exist" proves an
                // A-only device. Any other failed read stays Unknown, so the
                // caller never downgrades real A/B hardware to unsuffixed
                // partition writes.
                var lower = output.ToLowerInvariant();
                if (lower.Contains("unknown variable") || lower.Contains("variable not found") ||
                    lower.Contains("not found"))
                    return "N/A (Non-A/B)";
            }
            catch (Exception ex)
            {
                _logger.Debug("Error querying active slot: {Message}", ex.Message);
            }

            return "Unknown";
        }

        /// <summary>
        /// Battery voltage from the bootloader ('getvar battery-voltage').
        /// null when the bootloader does not answer; flashing then continues
        /// with an explicit "charge level unknown" log line.
        /// </summary>
        /// <summary>
        /// One string getvar (product, board, ...). null when it does not answer.
        /// </summary>
        public async Task<string> QueryFastbootStringAsync(string serial, string variable, CancellationToken ct)
        {
            try
            {
                var args = string.IsNullOrWhiteSpace(serial)
                    ? "getvar " + variable
                    : $"{Fb(serial)}getvar {variable}";
                var output = await RunToolAsync(FastbootPath, args, ct,
                    timeout: TimeSpan.FromSeconds(10), verbose: false);
                if (string.IsNullOrWhiteSpace(output)) return null;
                var match = Regex.Match(output, variable + @":\s*(\S+)", RegexOptions.IgnoreCase);
                return match.Success ? match.Groups[1].Value.Trim() : null;
            }
            catch (Exception ex)
            {
                _logger.Debug("getvar " + variable + " failed: {Message}", ex.Message);
                return null;
            }
        }

        public async Task<int?> QueryFastbootBatteryVoltageAsync(string serial, CancellationToken ct)
        {
            try
            {
                var args = string.IsNullOrWhiteSpace(serial)
                    ? "getvar battery-voltage"
                    : $"{Fb(serial)}getvar battery-voltage";
                var output = await RunToolAsync(FastbootPath, args, ct, timeout: TimeSpan.FromSeconds(10), verbose: false);
                if (string.IsNullOrWhiteSpace(output)) return null;
                var match = System.Text.RegularExpressions.Regex.Match(output, @"battery-voltage:\s*(\d+)");
                if (!match.Success) return null;
                if (!int.TryParse(match.Groups[1].Value, out var mv)) return null;
                return mv;
            }
            catch (Exception ex)
            {
                _logger.Debug("Battery-voltage getvar failed: {Message}", ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Point the bootloader at a slot ('fastboot --set-active'). A payload
        /// install normally switches the slot itself, but that call goes through
        /// the recovery's boot_control HAL and some bootloaders refuse it (this
        /// POCO F7 answers '-2: Operation failed'): the phone is then left on the
        /// old slot with the new boot chain written over it and cannot boot.
        /// </summary>
        public async Task<FlashResult> SetActiveSlotAsync(string serial, string slot, CancellationToken ct)
        {
            var wanted = (slot ?? string.Empty).Trim().TrimStart('_').ToLowerInvariant();
            if (wanted != "a" && wanted != "b")
                return FlashResult.Fail("Slot must be A or B.");
            if (!IsValidSerial(serial))
                return FlashResult.Fail("Invalid device serial.",
                    "The device serial contains characters that are not allowed.");

            var args = FastbootCommandBuilder.SetActive(serial, wanted);
            var output = await RunToolAsync(FastbootPath, args, ct, timeout: TimeSpan.FromSeconds(30));
            if (output == null)
                return FlashResult.Fail("Set-active was cancelled.");

            var lower = output.ToLowerInvariant();
            if (lower.Contains("failed") || lower.Contains("error"))
                return TranslateFastbootFailure(output, "set-active " + wanted);

            // Asking the bootloader is not the same as it obeying: some refuse
            // quietly. Re-read the slot and fail when the value did not move.
            var actual = await QueryActiveSlotAsync(serial, ct);
            if (string.Equals(actual, wanted, StringComparison.OrdinalIgnoreCase))
                return FlashResult.Ok("Active slot set to " + actual.ToUpperInvariant() + " (read back).");

            return FlashResult.Fail(
                "The bootloader did not switch to slot " + wanted.ToUpperInvariant() + ".",
                "The slot read back as '" + (actual ?? "unknown") + "'. Write both slots, or reinstall the package, before you reboot.");
        }

        /// <summary>
        /// Query the battery level of an ADB-connected device via dumpsys.
        /// Returns null if the level cannot be determined (e.g. device not in ADB mode).
        /// </summary>
        public async Task<int?> GetBatteryLevelAsync(string serial, CancellationToken ct)
        {
            try
            {
                var args = string.IsNullOrWhiteSpace(serial)
                    ? "shell dumpsys battery"
                    : $"-s \"{serial}\" shell dumpsys battery";
                var output = await RunToolAsync(AdbPath, args, ct, timeout: TimeSpan.FromSeconds(10));
                if (output == null)
                    return null;

                var match = System.Text.RegularExpressions.Regex.Match(output,
                    @"level:\s*(\d+)",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (match.Success && int.TryParse(match.Groups[1].Value, out var level))
                {
                    Log($"Battery level: {level}%");
                    return level;
                }

                _logger.Debug("Could not parse battery level from dumpsys output.");
            }
            catch (Exception ex)
            {
                _logger.Debug("Error querying battery level: {Message}", ex.Message);
            }

            return null;
        }

        #endregion

        #region Reboot helpers

        /// <summary>
        /// Apply an update package via ADB sideload. The device must already be
        /// in sideload mode (Recovery -> Apply update from ADB).
        /// </summary>
        public async Task<FlashResult> SideloadAsync(string serial, string filePath, CancellationToken ct,
            Action<int> transferPercent = null)
        {
            if (!IsValidSerial(serial))
            {
                return FlashResult.Fail("Invalid device serial.",
                    "The device serial contains characters that are not allowed.",
                    _errorTranslator.TranslateFastbootError("device not found"));
            }

            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return FlashResult.Fail($"Update package not found: {filePath}");

            ReportProgress(5, "Sideload", null, "Applying update via ADB sideload...");
            Log($"Applying update package via sideload: {filePath}");

            var args = string.IsNullOrWhiteSpace(serial)
                ? $"sideload \"{filePath}\""
                : $"-s \"{serial}\" sideload \"{filePath}\"";

            // adb sideload prints 'serving: <file>  (~NN%)' as the bytes move,
            // but only when its stdout buffer flushes — an 8 minute transfer
            // used to arrive in one burst at the end, so the log showed nothing
            // while the phone was reading the package. Report every real
            // percentage the moment it arrives, and keep the raw stream out of
            // the log (it is ~95 duplicate lines).
            int lastStreamedPercent = -1;
            void StreamSideloadProgress(string line)
            {
                if (string.IsNullOrWhiteSpace(line)) return;

                var pct = Utilities.DeviceStateRules.ParseSideloadPercent(line);
                if (pct < 0)
                {
                    // Not a progress row: adb's complaint, or "Total xfer".
                    Log("[Sideload] " + line.Trim());
                    return;
                }

                if (pct <= lastStreamedPercent) return;
                lastStreamedPercent = pct;
                transferPercent?.Invoke(pct);
                ReportProgress(pct, "Sideload", null, $"Transferring the package — {pct}%...");
            }

            // The limit follows the package size. A fixed 30 minutes killed a
            // 4-5 GB package over USB 2 and blamed the phone.
            long packageBytes = 0;
            try { packageBytes = new FileInfo(filePath).Length; } catch { }
            var transferTimeout = Utilities.SideloadTimeout.For(packageBytes);
            Log("[Sideload] Time limit for this package: " + (int)transferTimeout.TotalMinutes + " minutes.");
            var run = await RunToolDetailedAsync(AdbPath, args, ct, StreamSideloadProgress,
                timeout: transferTimeout, logCombinedOutput: false);
            if (run.Cancelled)
                return FlashResult.Fail("Sideload was cancelled.");
            if (run.TimedOut)
                return FlashResult.Fail(
                    "The transfer did not finish in " + (int)transferTimeout.TotalMinutes +
                    " minutes — the phone stopped reading the package.",
                    "adb sideload timed out. Check the cable and the phone's screen, then apply the package again.");

            var output = run.Output ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(run.Error))
                output = output + Environment.NewLine + run.Error;

            var outcome = Utilities.DeviceStateRules.ClassifySideloadOutcome(run.ExitCode, output);
            if (outcome == Utilities.DeviceStateRules.SideloadOutcome.Rejected)
            {
                var errorInfo = _errorTranslator.TranslateAdbError(output);
                Log("[Sideload] adb exited with " + run.ExitCode + " and the phone stopped the package — nothing was " +
                    "applied and no slot was switched.");
                return FlashResult.Fail(
                    $"The phone refused the package: {errorInfo.UserMessage}",
                    _errorTranslator.ExtractErrorMessage(output),
                    errorInfo);
            }

            if (outcome == Utilities.DeviceStateRules.SideloadOutcome.Delivered)
            {
                // 100% means the phone took the whole package. A rejected or
                // unconfirmed transfer must not leave a full bar behind.
                ReportProgress(100, "Sideload", null, "Transfer finished.");

                // adb reports the TRANSFER, not the install. update_engine runs
                // its post-install steps on the phone afterwards and can still
                // abort — two Clover installs printed a full transfer here and
                // then bootlooped. So this is never worded as installed.
                Log("[Sideload] adb reported a full transfer ('Total xfer'). The package is on the phone; the " +
                    "installer now applies it and switches the slot, and reports that only on its own screen.");
                return FlashResult.Ok(
                    "The package reached the phone (adb reported a full transfer). The installer finishes on the " +
                    "device; the app watches what the phone does next and reports the result it sees.");
            }


            Log("[Sideload] adb ended with exit code " + run.ExitCode + " and no 'Total xfer' line — the transfer is " +
                "unconfirmed. The installer on the phone decides.");
            // Never report an unconfirmed transfer as success: the next chain
            // step would trust an install that may never have run.
            return FlashResult.Fail(
                "The transfer ended without confirmation from adb (no 'Total xfer' line).",
                "Do not unplug the phone. Watch its screen; if the installer is not running, return to recovery " +
                "and apply the package again.");
        }

        /// <summary>
        /// Reboot an ADB-connected device into the bootloader.
        /// </summary>
        public async Task<FlashResult> RebootToBootloaderAsync(string serial, CancellationToken ct)
        {
            if (!IsValidSerial(serial))
            {
                return FlashResult.Fail("Invalid device serial.",
                    "The device serial contains characters that are not allowed.",
                    _errorTranslator.TranslateFastbootError("device not found"));
            }

            ReportProgress(10, "Reboot to bootloader", null, "Rebooting device to bootloader...");
            Log("Rebooting device to bootloader via ADB.");

            var args = string.IsNullOrWhiteSpace(serial)
                ? "reboot bootloader"
                : $"-s \"{serial}\" reboot bootloader";
            var output = await RunToolAsync(AdbPath, args, ct, timeout: TimeSpan.FromSeconds(30));
            if (output == null)
                return FlashResult.Fail("Reboot to bootloader was cancelled.");

            ReportProgress(15, "Reboot to bootloader", null,
                "Waiting for device to appear in fastboot...");

            var deadline = DateTime.Now.AddSeconds(20);
            while (DateTime.Now < deadline)
            {
                if (ct.IsCancellationRequested)
                    return FlashResult.Fail("Reboot to bootloader cancelled.");
                await Task.Delay(1500, ct);
                if (await IsDeviceInFastbootAsync(serial, ct))
                {
                    ReportProgress(18, "Reboot to bootloader", null,
                        "Device detected in fastboot.");
                    return FlashResult.Ok("Device is in fastboot/bootloader mode.");
                }
            }

            return FlashResult.Fail(
                "Device did not appear in fastboot mode after rebooting.",
                "Ensure the device is connected and the bootloader supports fastboot.");
        }

        /// <summary>
        /// Reboot a fastboot-connected device to the given target (system, recovery, bootloader).
        /// </summary>
        public async Task<FlashResult> RebootAsync(string serial, string target, CancellationToken ct)
        {
            if (!IsValidSerial(serial))
            {
                return FlashResult.Fail("Invalid device serial.",
                    "The device serial contains characters that are not allowed.",
                    _errorTranslator.TranslateFastbootError("device not found"));
            }

            var step = $"Reboot to {target}";
            ReportProgress(95, step, null, $"Rebooting device to {target}...");
            Log($"Rebooting device to {target}.");

            // fastboot's valid reboot targets are bare (system), recovery,
            // bootloader and fastboot — 'reboot system' errors with
            // "unknown reboot target" and the phone never moves.
            var targetArg = string.Equals(target, "system", StringComparison.OrdinalIgnoreCase)
                ? "reboot"                     // bare reboot goes to the system
                : "reboot " + target.ToLowerInvariant();
            var args = string.IsNullOrWhiteSpace(serial)
                ? targetArg
                : $"{Fb(serial)}{targetArg}";
            var run = await RunToolDetailedAsync(FastbootPath, args, ct, timeout: TimeSpan.FromSeconds(30));
            if (run.Cancelled)
                return FlashResult.Fail($"Reboot to {target} was cancelled.");
            if (run.TimedOut)
                return FlashResult.Fail(
                    $"Reboot to {target} was not confirmed: fastboot did not answer within 30 seconds.",
                    "The command was stopped. Check the phone's screen before you unplug it.");

            var output = CombineOutput(run);

            // fastboot writes OKAY/FAILED to stderr — a silent "success" with
            // an error inside is exactly how REBOOT TO SYSTEM used to do
            // nothing while claiming victory.
            var lowerOut = (output ?? "").ToLowerInvariant();
            var failed = run.ExitCode != 0 ||
                         lowerOut.Contains("unknown reboot target") ||
                         lowerOut.Contains("usage:") ||
                         lowerOut.Contains("failed") ||
                         lowerOut.Contains("error:");
            if (failed)
            {
                var details = (output ?? "").Trim();
                Log($"[ERROR] fastboot reboot to {target} failed: {details}");
                return FlashResult.Fail($"Reboot to {target} failed.", details,
                    _errorTranslator.TranslateFastbootError("unknown reboot target"));
            }

            ReportProgress(100, step, null, $"Rebooted to {target}.");
            return FlashResult.Ok($"Device rebooted to {target}.");
        }

        /// <summary>
        /// Reboot an ADB-connected device to the given target (system, recovery, bootloader).
        /// </summary>
        public async Task<FlashResult> RebootViaAdbAsync(string serial, string target, CancellationToken ct)
        {
            if (!IsValidSerial(serial))
            {
                return FlashResult.Fail("Invalid device serial.",
                    "The device serial contains characters that are not allowed.",
                    _errorTranslator.TranslateFastbootError("device not found"));
            }

            var step = $"Reboot to {target}";
            ReportProgress(95, step, null, $"Rebooting device to {target} via ADB...");
            Log($"Rebooting device to {target} via ADB.");

            var args = string.IsNullOrWhiteSpace(serial)
                ? $"reboot {target}"
                : $"-s \"{serial}\" reboot {target}";
            var run = await RunToolDetailedAsync(AdbPath, args, ct, timeout: TimeSpan.FromSeconds(30));
            if (run.Cancelled)
                return FlashResult.Fail($"Reboot to {target} was cancelled.");
            if (run.TimedOut)
                return FlashResult.Fail(
                    $"Reboot to {target} was not confirmed: adb did not answer within 30 seconds.",
                    "The command was stopped. Check the phone's screen before you unplug it.");

            var output = CombineOutput(run);
            var lower = output.ToLowerInvariant();
            var failed = run.ExitCode != 0 ||
                         lower.Contains("error:") ||
                         lower.Contains("failed") ||
                         lower.Contains("not found") ||
                         lower.Contains("no devices") ||
                         lower.Contains("closed") ||
                         lower.Contains("unauthorized");
            if (failed)
            {
                var details = string.IsNullOrWhiteSpace(output) ? "adb printed nothing and exited with " +
                    run.ExitCode + "." : output.Trim();
                Log($"[ERROR] adb reboot to {target} failed: {details}");
                return FlashResult.Fail($"Reboot to {target} failed.", details,
                    _errorTranslator.TranslateAdbError(output));
            }

            ReportProgress(100, step, null, $"Rebooted to {target}.");
            return FlashResult.Ok($"Device rebooted to {target} via ADB.");
        }

        #endregion

        #region Cache wipe

        /// <summary>
        /// Wipe the cache partition of a device in fastboot mode.
        /// </summary>
        public async Task<FlashResult> WipeCacheAsync(string serial, CancellationToken ct)
        {
            if (!IsValidSerial(serial))
            {
                return FlashResult.Fail("Invalid device serial.",
                    "The device serial contains characters that are not allowed.",
                    _errorTranslator.TranslateFastbootError("device not found"));
            }

            ReportProgress(90, "Wipe cache", "cache", "Wiping cache partition...");
            Log("Wiping cache partition via fastboot.");

            var args = string.IsNullOrWhiteSpace(serial)
                ? "erase cache"
                : $"{Fb(serial)}erase cache";
            var run = await RunToolDetailedAsync(FastbootPath, args, ct, timeout: TimeSpan.FromSeconds(60));
            if (run.Cancelled)
                return FlashResult.Fail("Cache wipe was cancelled.");

            var output = CombineOutput(run);
            if (run.TimedOut)
            {
                Log("[ERROR] " + WipeOutcome.FailureMessage("cache wipe", output, true));
                return FlashResult.Fail(
                    WipeOutcome.FailureMessage("cache wipe", output, true),
                    "The cache may be partly erased. Reconnect the phone and run WIPE CACHE again before you reboot.");
            }

            var lower = output.ToLowerInvariant();
            if (!WipeOutcome.Completed(output, run.TimedOut))
            {
                // A/B devices (Android 10+) have no cache partition — 'erase
                // cache' always fails there. Confirm before degrading to a
                // warning so a genuine erase failure on a device that HAS a
                // cache partition still aborts the flash.
                var probeArgs = string.IsNullOrWhiteSpace(serial)
                    ? "getvar partition-size:cache"
                    : $"{Fb(serial)}getvar partition-size:cache";
                var probe = await RunToolAsync(FastbootPath, probeArgs, ct, timeout: TimeSpan.FromSeconds(15));
                var probeLower = (probe ?? string.Empty).ToLowerInvariant();
                var hasCache = !probeLower.Contains("not found") && !probeLower.Contains("failed");
                if (!hasCache)
                {
                    Log("[Wipe] No cache partition on this device (A/B layout) — wipe skipped, continuing.");
                    ReportProgress(92, "Wipe cache", "cache", "No cache partition — skipped.");
                    return FlashResult.Ok("No cache partition (A/B device) — skipped.");
                }
                return TranslateFastbootFailure(output, "cache wipe");
            }

            ReportProgress(92, "Wipe cache", "cache", "Cache wiped successfully.");
            return FlashResult.Ok("Cache partition wiped.");
        }

        #endregion

        #region Partition flashing

        /// <summary>
        /// A wireless or empty serial is dropped from every fastboot command, so
        /// the command addresses whatever phone answers first. Refuse when more
        /// than one phone is in fastboot.
        /// </summary>
        private async Task<FlashResult> CheckSingleFastbootTargetAsync(string serial, CancellationToken ct)
        {
            if (!FastbootCommandBuilder.DropsSerial(serial)) return null;
            var output = await RunToolAsync(FastbootPath, "devices", ct,
                timeout: TimeSpan.FromSeconds(10), verbose: false);
            var count = Utilities.AdbDeviceList.CountState(output, "fastboot");
            if (count <= 1) return null;

            var message = count + " phones are in fastboot and this command has no serial, so it would write " +
                          "to whichever phone answers first. Connect one phone only and try again.";
            Log("[ERROR] " + message);
            return FlashResult.Fail(message,
                "Reconnect the phone you want to flash with a USB cable, so fastboot can address it by its own serial.");
        }

        /// <summary>
        /// Read the partition size and compare it with the image before the
        /// first byte is written. fastboot only says FAILED after it has begun.
        /// A sparse image is skipped: its header size is not the written size.
        /// </summary>
        private async Task<FlashResult> CheckPartitionFitAsync(string serial, string targetPartition,
            string imagePath, CancellationToken ct)
        {
            long imageBytes;
            try { imageBytes = new FileInfo(imagePath).Length; }
            catch { return null; }
            if (imageBytes <= 0) return null;
            if (Utilities.PartitionFitRules.IsSparse(imagePath)) return null;

            var args = FastbootCommandBuilder.GetVar(serial, "partition-size:" + targetPartition);
            var output = await RunToolAsync(FastbootPath, args, ct,
                timeout: TimeSpan.FromSeconds(15), verbose: false);
            var size = Utilities.PartitionFitRules.ParsePartitionSize(output);
            var verdict = Utilities.PartitionFitRules.Evaluate(imageBytes, size, false);
            if (verdict == Utilities.PartitionFitRules.Verdict.Unknown)
            {
                Log("[Fit] Could not read the size of '" + targetPartition +
                    "' — the write runs without the size check.");
                return null;
            }
            if (verdict == Utilities.PartitionFitRules.Verdict.TooSmall)
            {
                var message = Utilities.PartitionFitRules.TooSmallMessage(targetPartition, imageBytes, size.Value);
                Log("[ERROR] " + message);
                return FlashResult.Fail(message,
                    "The check ran before the write, so the partition is unchanged.");
            }
            Log("[Fit] '" + targetPartition + "' fits: image " + imageBytes + " bytes, partition " + size.Value + " bytes.");
            return null;
        }

        /// <summary>
        /// Flash a single image to a partition. Handles A/B slot suffixing automatically.
        /// </summary>
        public async Task<FlashResult> FlashPartitionAsync(string serial, string partition,
            string imagePath, string slot, CancellationToken ct)
        {
            if (!IsValidSerial(serial))
            {
                return FlashResult.Fail("Invalid device serial.",
                    "The device serial contains characters that are not allowed.",
                    _errorTranslator.TranslateFastbootError("device not found"));
            }

            if (!File.Exists(imagePath))
                return FlashResult.Fail($"Image file not found: {imagePath}");

            var singleTarget = await CheckSingleFastbootTargetAsync(serial, ct);
            if (singleTarget != null) return singleTarget;

            // NOTE: no ReportProgress(0) here — callers own the percent step
            // (per-partition counting); a zero event would yank the bar back
            // to the start of its slice on every image.
            Log($"Flashing partition '{partition}' from {imagePath} (slot={slot ?? "default"}).");

            // Fastboot slot suffixes are lowercase on the device (boot_a);
            // uppercase (boot_A) reports "partition size: 0" and fails with
            // remote 'Error flashing partition'.
            var targetPartition = TargetPartition(partition, slot);

            var fit = await CheckPartitionFitAsync(serial, targetPartition, imagePath, ct);
            if (fit != null) return fit;

            var args = FastbootCommandBuilder.Flash(serial, partition, imagePath, slot);

            var timeout = TimeoutForImage(imagePath, TimeSpan.FromMinutes(5));
            Log($"[Flash] Timeout for '{targetPartition}': {timeout.TotalMinutes:0} minute(s) (image size based).");
            var run = await RunToolDetailedAsync(FastbootPath, args, ct, timeout: timeout);
            var output = CombineOutput(run);
            if (run.Cancelled)
            {
                return FlashResult.Fail($"The write to '{targetPartition}' was cancelled.",
                    "The partition may be partly written. Do not reboot yet — reflash this image, or restore a backup.");
            }
            if (run.TimedOut)
            {
                return FlashResult.Fail($"The write to '{targetPartition}' did not finish in {timeout.TotalMinutes:0} minutes.",
                    "The tool was stopped mid-write, so the partition may be partly written. Reconnect the cable and reflash this image.");
            }
            if (run.ExitCode != 0)
            {
                return TranslateFastbootFailure(output, $"flash {partition}", run.ExitCode);
            }
            if (!FastbootWriteConfirmed(output))
            {
                return FlashResult.Fail($"fastboot did not confirm the write to '{targetPartition}'.",
                    "No OKAY line came back from the bootloader, so the write is unverified. Reflash this image before you reboot.");
            }

            Log($"[✓] Partition '{targetPartition}' write confirmed by fastboot (OKAY).");
            return FlashResult.Ok($"Partition '{targetPartition}' flashed.");
        }

        /// <summary>
        /// Flash vbmeta with verity/verification disabled. Required by many
        /// cross-ROM migrations (AOSP <-> HyperOS/MIUI) to prevent bootloops.
        /// </summary>
        public async Task<FlashResult> FlashVbmetaDisabledAsync(string serial, string partition,
            string imagePath, string slot, CancellationToken ct)
        {
            if (!IsValidSerial(serial))
            {
                return FlashResult.Fail("Invalid device serial.",
                    "The device serial contains characters that are not allowed.",
                    _errorTranslator.TranslateFastbootError("device not found"));
            }

            if (!File.Exists(imagePath))
                return FlashResult.Fail($"Image file not found: {imagePath}");

            var targetPartition = string.IsNullOrWhiteSpace(slot) ? partition : $"{partition}_{slot.ToLowerInvariant()}";
            Log($"Flashing '{targetPartition}' with verity/verification DISABLED (anti-bootloop for cross-ROM migrations).");

            var args = FastbootCommandBuilder.FlashVbmetaDisabled(serial, partition, imagePath, slot);

            var timeout = TimeoutForImage(imagePath, TimeSpan.FromMinutes(5));
            var run = await RunToolDetailedAsync(FastbootPath, args, ct, timeout: timeout);
            var output = CombineOutput(run);
            if (run.Cancelled || run.TimedOut)
            {
                return FlashResult.Fail($"The vbmeta write to '{targetPartition}' was cancelled or timed out.",
                    "The partition may be partly written. Reflash vbmeta before you reboot.");
            }
            var lower = output.ToLowerInvariant();
            if (lower.Contains("partition not found: cache"))
                Log("[WIPE] This A/B device has no cache partition — the 'not found: cache' line below is expected, not a failure.");
            if (run.ExitCode != 0 || !FastbootWriteConfirmed(output))
            {
                return TranslateFastbootFailure(output, $"flash {partition} (verity disabled)");
            }

            Log($"'{targetPartition}' flashed with verity/verification disabled (OKAY confirmed).");
            return FlashResult.Ok($"'{targetPartition}' flashed (verity disabled).");
        }

        #endregion

        #region Custom recovery (TWRP / OrangeFox)

        /// <summary>
        /// Temp-boot a recovery image via 'fastboot boot'. Only .img files are
        /// bootable — .zip recovery packages must be sideloaded from recovery.
        /// </summary>
        public async Task<FlashResult> BootRecoveryImageAsync(string serial, string imagePath, CancellationToken ct)
        {
            if (!IsValidSerial(serial))
            {
                return FlashResult.Fail("Invalid device serial.",
                    "The device serial contains characters that are not allowed.",
                    _errorTranslator.TranslateFastbootError("device not found"));
            }

            if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
                return FlashResult.Fail($"Recovery image not found: {imagePath}");

            var ext = Path.GetExtension(imagePath).ToLowerInvariant();
            if (ext != ".img")
            {
                return FlashResult.Fail(
                    "Only .img recovery images can be booted.",
                    "ZIP recovery packages are installed via sideload: boot or flash a .img recovery first, then use APPLY UPDATE.ZIP (SIDELOAD).");
            }

            ReportProgress(5, "Boot recovery", null, "Booting recovery image (temporary, not installed)...");
            Log($"Booting recovery image (fastboot boot): {imagePath}");

            var args = string.IsNullOrWhiteSpace(serial)
                ? $"boot \"{imagePath}\""
                : $"{Fb(serial)}boot \"{imagePath}\"";

            var run = await RunToolDetailedAsync(FastbootPath, args, ct, timeout: TimeSpan.FromSeconds(60));
            if (run.Cancelled)
                return FlashResult.Fail("Boot recovery was cancelled.");
            if (run.TimedOut)
                return FlashResult.Fail(
                    "Boot recovery was not confirmed: fastboot did not answer within 60 seconds.",
                    "The command was stopped. The phone may be booting the recovery anyway — look at its screen.");

            var output = CombineOutput(run);
            var lower = output.ToLowerInvariant();
            if (run.ExitCode != 0 || lower.Contains("failed") || lower.Contains("error") ||
                lower.Contains("unknown command"))
            {
                return TranslateFastbootFailure(output, "boot recovery");
            }

            ReportProgress(100, "Boot recovery", null, "Recovery booted (temporary).");
            return FlashResult.Ok("Recovery booted temporarily — it will disappear on the next reboot.");
        }

        /// <summary>
        /// Permanently install a recovery image to the recovery partition.
        /// On A/B devices the active slot is targeted automatically.
        /// </summary>
        public async Task<FlashResult> FlashRecoveryImageAsync(string serial, string imagePath, CancellationToken ct)
        {
            if (!IsValidSerial(serial))
            {
                return FlashResult.Fail("Invalid device serial.",
                    "The device serial contains characters that are not allowed.",
                    _errorTranslator.TranslateFastbootError("device not found"));
            }

            if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
                return FlashResult.Fail($"Recovery image not found: {imagePath}");

            var ext = Path.GetExtension(imagePath).ToLowerInvariant();
            if (ext != ".img")
            {
                return FlashResult.Fail(
                    "Only .img recovery images can be flashed to the recovery partition.",
                    "ZIP recovery packages are installed via sideload: boot or flash a .img recovery first, then use APPLY UPDATE.ZIP (SIDELOAD).");
            }

            ReportProgress(5, "Flash recovery", null, "Detecting slot...");
            var slot = await QueryActiveSlotAsync(serial, ct);
            var isAB = slot == "A" || slot == "B";
            if (isAB) Log($"[Slot] Flashing recovery to active slot {slot}.");

            return await FlashPartitionAsync(serial, "recovery", imagePath, isAB ? slot : null, ct);
        }

        #endregion

        #region Migration safety (wipe / anti-rollback)

        /// <summary>
        /// Full factory wipe via 'fastboot -w' (userdata + cache). Required when
        /// crossing ROM families (AOSP <-> MIUI/HyperOS). User data is destroyed.
        /// </summary>
        public async Task<FlashResult> FactoryWipeAsync(string serial, CancellationToken ct)
        {
            if (!IsValidSerial(serial))
            {
                return FlashResult.Fail("Invalid device serial.",
                    "The device serial contains characters that are not allowed.",
                    _errorTranslator.TranslateFastbootError("device not found"));
            }

            var singleTarget = await CheckSingleFastbootTargetAsync(serial, ct);
            if (singleTarget != null) return singleTarget;

            Log("[WIPE] Performing factory wipe (fastboot -w): userdata + cache will be ERASED.");
            ReportProgress(10, "Factory wipe", null, "Erasing userdata and cache...");

            var args = FastbootCommandBuilder.FactoryWipe(serial);
            var run = await RunToolDetailedAsync(FastbootPath, args, ct, timeout: TimeSpan.FromMinutes(10));
            if (run.Cancelled)
                return FlashResult.Fail("Factory wipe was cancelled.");

            var output = CombineOutput(run);

            // A timeout kills fastboot -w mid-write and it prints no FAILED
            // line, so the process verdict — not the text — decides here. A
            // half-finished wipe must never read as "complete".
            if (run.TimedOut)
            {
                Log("[ERROR] " + WipeOutcome.FailureMessage("factory wipe", output, true));
                return FlashResult.Fail(
                    WipeOutcome.FailureMessage("factory wipe", output, true),
                    "The phone may be partly wiped. Do not flash anything yet: reconnect it in the bootloader, " +
                    "check that it still answers, and run the wipe again when the cable is stable.");
            }

            var lower = output.ToLowerInvariant();
            if (lower.Contains("partition not found: cache"))
                Log("[WIPE] This A/B device has no cache partition — the 'not found: cache' line below is expected, not a failure.");

            // The benign cache line carries the word "failed", so it is dropped
            // before the verdict — otherwise a finished wipe is refused after
            // userdata is already gone.
            var judged = WipeOutcome.WithoutBenignLines(output);
            if (!WipeOutcome.Completed(judged, run.TimedOut))
            {
                // 'fastboot -w' is two steps: erase userdata, then recreate its
                // filesystem by running make_f2fs/mke2fs from next to
                // fastboot.exe. The bundled tools ship neither, so on a normal
                // Windows install the second step dies with "CreateProcess
                // failed … Cannot generate image for userdata" AFTER userdata
                // has already been erased — the wipe half-happened and the
                // whole install was refused. Fall back to the erase-only wipe
                // A/B installs use anyway: Android rebuilds the filesystem on
                // first boot.
                if (lower.Contains("cannot generate image") || lower.Contains("createprocess failed"))
                {
                    Log("[WIPE] fastboot -w erased userdata but could not run its format step " +
                        "(make_f2fs/mke2fs). Falling back to erasing userdata + metadata; Android rebuilds " +
                        "the filesystem on first boot. The format step was SKIPPED.");

                    // userdata + metadata only: A/B devices have no cache
                    // partition, and erasing metadata drops the encryption keys.
                    foreach (var target in new[] { "userdata", "metadata" })
                    {
                        var eraseArgs = string.IsNullOrWhiteSpace(serial)
                            ? $"erase {target}"
                            : $"{Fb(serial)}erase {target}";
                        var erased = await RunToolAsync(FastbootPath, eraseArgs, ct, timeout: TimeSpan.FromMinutes(3));
                        if (erased == null)
                            return FlashResult.Fail("Factory wipe was cancelled.");
                        if (erased.IndexOf("FAILED", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            erased.IndexOf("error:", StringComparison.OrdinalIgnoreCase) >= 0)
                            return TranslateFastbootFailure(erased, "factory wipe (erase " + target + ")");
                        Log("[WIPE] erase " + target + ": OKAY");
                    }

                    ReportProgress(100, "Factory wipe", null, "Wipe complete (erase only).");
                    return FlashResult.Ok(
                        "Userdata and metadata were erased. The format step was skipped — the erase " +
                        "is complete, but this is not a full factory wipe; Android rebuilds the " +
                        "filesystem on first boot.");
                }

                return TranslateFastbootFailure(output, "factory wipe");
            }

            ReportProgress(100, "Factory wipe", null, "Factory wipe complete.");
            if (lower.Contains("partition not found: cache"))
                Log("[WIPE] No cache partition on this device (A/B layout) — userdata + metadata erased, cache skipped (normal).");
            Log("[WIPE] Factory wipe complete (userdata + cache erased).");
            return FlashResult.Ok("Factory wipe complete (userdata + cache erased).");
        }

        /// <summary>
        /// The anti-rollback version from the most recent successful query —
        /// surfaced on the DEVICE dashboard so the user can see the standing
        /// hard-brick factor before a flash, not only inside the consent
        /// dialog. Null when never queried (or the device does not expose it).
        /// </summary>
        public int? LastKnownAntiVersion { get; private set; }

        /// <summary>
        /// Query the device's anti-rollback version (Xiaomi/HyperOS: 'getvar anti').
        /// Returns null when the device does not expose it.
        /// </summary>
        public async Task<int?> QueryAntiRollbackAsync(string serial, CancellationToken ct)
        {
            try
            {
                var args = string.IsNullOrWhiteSpace(serial) ? "getvar anti" : $"{Fb(serial)}getvar anti";
                var output = await RunToolAsync(FastbootPath, args, ct, timeout: TimeSpan.FromSeconds(10));
                var match = Regex.Match(output ?? string.Empty, @"anti:\s*(\d+)", RegexOptions.IgnoreCase);
                if (match.Success && int.TryParse(match.Groups[1].Value, out var anti))
                {
                    LastKnownAntiVersion = anti;
                    return anti;
                }
            }
            catch (Exception ex)
            {
                _logger.Debug("Failed to query anti-rollback version: {Message}", ex.Message);
            }
            return null;
        }

        #endregion

        #region Payload extraction (OTA zips)

        /// <summary>
        /// Extract all flashable *.img files from a MIUI/HyperOS-style fastboot
        /// package (.tgz / .tar.gz). Partition names are derived from the file
        /// names (boot.img -> boot). Returns partition -> extracted path pairs.
        /// </summary>
        // Partitions a .tgz package may write. Bootloader and radio firmware
        // partitions (xbl, abl, tz, hyp, keymaster, ...) are NOT here: writing a
        // foreign bootloader is a hard brick, and no automatic path may do it.
        internal static readonly HashSet<string> TarGzAllowedPartitions = new HashSet<string>(
            new[]
            {
                "boot", "init_boot", "vendor_boot", "dtbo", "recovery",
                "vbmeta", "vbmeta_system", "vbmeta_vendor",
                "super", "system", "system_ext", "product", "vendor", "odm", "cust", "mi_ext",
                "modem", "dsp", "bluetooth", "persist", "persistbak", "metadata"
            }, StringComparer.OrdinalIgnoreCase);

        private string _lastTarGzError;

        private List<KeyValuePair<string, string>> ExtractTarGzImages(string tgzPath, string outputDirectory,
            string deviceProduct)
        {
            var results = new List<KeyValuePair<string, string>>();
            var validName = new Regex("^[a-z0-9_]+$");
            string androidInfo = null;
            _lastTarGzError = null;
            Directory.CreateDirectory(outputDirectory);

            using (var source = new FileStream(tgzPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var gzip = new System.IO.Compression.GZipStream(source, System.IO.Compression.CompressionMode.Decompress))
            {
                var header = new byte[512];
                var buffer = new byte[64 * 1024];
                string pendingLongName = null;

                while (true)
                {
                    if (!ReadExactly(gzip, header, 512)) break;

                    // Two consecutive zero blocks mark the archive end.
                    if (header.All(b => b == 0)) break;

                    var name = pendingLongName ?? ParseTarName(header, 0, 100);
                    pendingLongName = null;

                    var sizeStr = System.Text.Encoding.ASCII.GetString(header, 124, 12).Trim('\0', ' ');
                    if (!long.TryParse(sizeStr, System.Globalization.NumberStyles.Integer,
                            System.Globalization.CultureInfo.InvariantCulture, out var size) || size < 0)
                        break;

                    var typeflag = (char)(header[156] == 0 ? (byte)'0' : header[156]);
                    var dataBlocks = (size + 511) / 512 * 512;

                    if (typeflag == 'L')
                    {
                        // GNU long-name entry: data holds the next entry's name.
                        var nameBytes = new byte[size];
                        if (!ReadExactly(gzip, nameBytes, (int)size)) break;
                        Skip(gzip, dataBlocks - size);
                        pendingLongName = System.Text.Encoding.UTF8.GetString(nameBytes).TrimEnd('\0');
                        continue;
                    }

                    if (typeflag == 'x' || typeflag == 'g' || typeflag == '2' || typeflag == '3')
                    {
                        // PAX header / global header: skip the payload.
                        Skip(gzip, dataBlocks);
                        continue;
                    }

                    var baseName = Path.GetFileName(name.Replace('\\', '/')) ?? string.Empty;
                    var partition = Path.GetFileNameWithoutExtension(baseName).ToLowerInvariant();

                    // The package's own device list is the only safe authority
                    // for "is this package for this phone".
                    if ((typeflag == '0' || typeflag == '\0') &&
                        baseName.Equals("android-info.txt", StringComparison.OrdinalIgnoreCase) &&
                        size > 0 && size <= 256 * 1024)
                    {
                        var info = new byte[size];
                        if (!ReadExactly(gzip, info, (int)size)) break;
                        androidInfo = System.Text.Encoding.UTF8.GetString(info);
                        Skip(gzip, dataBlocks - size);
                        continue;
                    }

                    if ((typeflag == '0' || typeflag == '\0') &&
                        baseName.EndsWith(".img", StringComparison.OrdinalIgnoreCase) &&
                        validName.IsMatch(partition) && size > 0)
                    {
                        if (!TarGzAllowedPartitions.Contains(partition))
                        {
                            Log("[WARNING] " + baseName + " maps to '" + partition + "', which this tool does not " +
                                "write automatically — skipped. Flash bootloader or firmware images by hand only.");
                            Skip(gzip, dataBlocks);
                            continue;
                        }

                        var outPath = Path.Combine(outputDirectory, baseName);
                        using (var outStream = new FileStream(outPath, FileMode.Create, FileAccess.Write))
                        {
                            long remaining = size;
                            while (remaining > 0)
                            {
                                var chunk = (int)Math.Min(buffer.Length, remaining);
                                var read = gzip.Read(buffer, 0, chunk);
                                if (read <= 0) break;
                                outStream.Write(buffer, 0, read);
                                remaining -= read;
                            }
                        }
                        Skip(gzip, dataBlocks - size);
                        results.Add(new KeyValuePair<string, string>(partition, outPath));
                        _logger.Debug("Extracted from tar: {Partition} ({Path})", partition, outPath);
                    }
                    else
                    {
                        Skip(gzip, dataBlocks);
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(androidInfo))
            {
                var match = Regex.Match(androidInfo, @"(?:board|pre-device)\s*=\s*([^\s\r\n]+)", RegexOptions.IgnoreCase);
                if (match.Success)
                {
                    var declared = match.Groups[1].Value.Split(',');
                    Log("[Package] android-info.txt declares board: " + string.Join(", ", declared) + ".");
                    if (!string.IsNullOrWhiteSpace(deviceProduct) &&
                        !declared.Any(d => d.Trim().Equals(deviceProduct.Trim(), StringComparison.OrdinalIgnoreCase)))
                    {
                        _lastTarGzError = "This package is built for '" + string.Join(", ", declared) +
                            "', but the connected phone reports '" + deviceProduct + "'. Nothing was written.";
                        Log("[ERROR] " + _lastTarGzError);
                        return new List<KeyValuePair<string, string>>();
                    }
                }
                else
                {
                    Log("[WARNING] android-info.txt declares no board or pre-device, so the package's own device " +
                        "cannot be checked. Flash only a package you trust for this phone.");
                }
            }
            else
            {
                Log("[WARNING] The package has no android-info.txt, so its device target cannot be checked.");
            }

            if (results.Count == 0 && string.IsNullOrEmpty(_lastTarGzError))
                _lastTarGzError = "No image in this package is a partition this tool flashes.";

            return results;
        }

        private static string ParseTarName(byte[] header, int offset, int count)
        {
            var end = offset;
            while (end < offset + count && header[end] != 0) end++;
            return System.Text.Encoding.UTF8.GetString(header, offset, end - offset).Trim();
        }

        private static bool ReadExactly(System.IO.Stream stream, byte[] buffer, int count)
        {
            int total = 0;
            while (total < count)
            {
                var read = stream.Read(buffer, total, count - total);
                if (read <= 0) return false;
                total += read;
            }
            return true;
        }

        private static void Skip(System.IO.Stream stream, long count)
        {
            var buffer = new byte[64 * 1024];
            while (count > 0)
            {
                var chunk = (int)Math.Min(buffer.Length, count);
                var read = stream.Read(buffer, 0, chunk);
                if (read <= 0) break;
                count -= read;
            }
        }

        /// <summary>
        /// Delete leftover payload extraction folders from previous runs
        /// (%TEMP%\SRFlasher\extract_*). Fails silently on files
        /// still in use; they are removed on a later run.
        /// </summary>
        private string _lastExtractDir;

        /// <summary>
        /// Deletes the extraction folder of the last completed flash right
        /// away — a hard kill can no longer leave gigabytes behind; the
        /// startup/close sweeps stay as the fallback.
        /// </summary>
        private void CleanLastExtraction()
        {
            var dir = _lastExtractDir;
            _lastExtractDir = null;
            try
            {
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    Directory.Delete(dir, true);
                    _logger.Debug("Removed temp extraction folder after flash: {Dir}", dir);
                }
            }
            catch (Exception ex)
            {
                _logger.Debug("Temp extraction cleanup deferred to next sweep: {Message}", ex.Message);
            }
        }

        public void CleanTempExtractions()
        {
            try
            {
                var root = Path.Combine(Path.GetTempPath(), "SRFlasher");
                if (!Directory.Exists(root))
                    return;

                foreach (var dir in Directory.GetDirectories(root, "extract_*"))
                {
                    // Only this instance's own folder, or one no other window
                    // has touched for hours. A second running window may be
                    // mid-flash in its own extract_* folder.
                    if (!WipeOutcome.CanSweepExtraction(dir, _lastExtractDir,
                            Directory.GetLastWriteTimeUtc(dir), DateTime.UtcNow))
                        continue;
                    try
                    {
                        Directory.Delete(dir, true);
                        _logger.Debug("Removed temp extraction folder: {Dir}", dir);
                    }
                    catch (Exception ex)
                    {
                        _logger.Debug("Could not remove temp extraction folder {Dir}: {Message}", dir, ex.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Debug("Temp extraction cleanup failed: {Message}", ex.Message);
            }
        }

        public async Task<List<KeyValuePair<string, string>>> ExtractPayloadAsync(
            string zipPath, string outputDirectory, IEnumerable<string> partitions, CancellationToken ct)
        {
            var results = new List<KeyValuePair<string, string>>();
            string payloadPath = await ExtractPayloadBinFromZipAsync(zipPath, outputDirectory, ct);
            if (payloadPath == null)
            {
                Log("payload.bin not found in ROM zip; payload extraction skipped.");
                return results;
            }
            Directory.CreateDirectory(outputDirectory);

            // Partition filter MUST use -partitions (comma-separated): positional
            // args are ignored by payload-dumper-go, which then dumps every
            // partition in the payload (gigabytes of wasted extraction).
            // Go's flag parser stops at the first positional argument, so ALL
            // flags must come BEFORE the payload path — flags placed after it
            // are silently ignored (-o included, which breaks the output path).
            var arguments = $"-o \"{outputDirectory}\" -partitions \"{string.Join(",", partitions)}\" \"{payloadPath}\"";
            Log($"Running payload-dumper-go: {arguments}");
            var run = await RunToolDetailedAsync(PayloadDumperPath, arguments, ct,
                timeout: TimeSpan.FromMinutes(20));
            if (run.Cancelled)
            {
                Log("[ERROR] payload-dumper-go extraction was cancelled — nothing will be flashed.");
                return new List<KeyValuePair<string, string>>();
            }
            if (run.TimedOut)
            {
                Log("[ERROR] payload-dumper-go did not finish in 20 minutes — refusing a partial image set.");
                return new List<KeyValuePair<string, string>>();
            }
            if (run.ExitCode != 0)
            {
                Log("[ERROR] payload-dumper-go failed with exit code " + run.ExitCode +
                    " — refusing a partial image set.");
                return new List<KeyValuePair<string, string>>();
            }

            foreach (var partition in partitions)
            {
                // Some payload-dumper-go builds write into an
                // extracted_<timestamp> subdirectory of the output path, others
                // write directly — search recursively so both work.
                // This run's own dump folder comes first: a leftover file
                // from another run must never win the write.
                var candidate = Directory.EnumerateFiles(
                        outputDirectory, $"{partition}.img", SearchOption.AllDirectories)
                    .OrderBy(f => string.Equals(Path.GetDirectoryName(f), outputDirectory,
                        StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(f => f)
                    .FirstOrDefault();
                if (!string.IsNullOrEmpty(candidate) && new FileInfo(candidate).Length > 0)
                {
                    results.Add(new KeyValuePair<string, string>(partition, candidate));
                    Log($"Extracted {partition} -> {candidate} ({new FileInfo(candidate).Length / 1024} KB, this run's folder).");
                }
                else
                {
                    // One missing image means the package cannot be installed
                    // as a set. Returning the rest would flash a mixed system.
                    Log($"[ERROR] {partition} was not produced by the extractor — refusing the whole image set.");
                    return new List<KeyValuePair<string, string>>();
                }
            }
            return results;
        }

        /// <summary>
        /// Extract loose *.img entries from a boot-chain zip (a package that ships
        /// its images directly rather than inside a payload.bin).
        /// </summary>
        private async Task<List<KeyValuePair<string, string>>> ExtractLooseImagesAsync(
            string zipPath, string outputDirectory, ICollection<string> wanted, CancellationToken ct)
        {
            return await Task.Run(() =>
            {
                var results = new List<KeyValuePair<string, string>>();
                Directory.CreateDirectory(outputDirectory);

                using (var archive = ZipFile.OpenRead(zipPath))
                {
                    foreach (var entry in archive.Entries)
                    {
                        var name = (entry.FullName ?? string.Empty).Replace('\\', '/');
                        if (!name.EndsWith(".img", StringComparison.OrdinalIgnoreCase))
                            continue;

                        var partition = Path.GetFileNameWithoutExtension(name).ToLowerInvariant();
                        if (string.IsNullOrWhiteSpace(partition)) continue;

                        if (wanted != null && wanted.Count > 0 &&
                            !wanted.Contains(partition, StringComparer.OrdinalIgnoreCase))
                            continue;

                        var destination = Path.Combine(outputDirectory, partition + ".img");
                        entry.ExtractToFile(destination, overwrite: true);
                        results.Add(new KeyValuePair<string, string>(partition, destination));
                    }
                }

                return results;
            }, ct);
        }

        private async Task<string> ExtractPayloadBinFromZipAsync(string zipPath, string outputDirectory,
            CancellationToken ct)
        {
            try
            {
                // ZipFile.OpenRead + ExtractToFile are blocking I/O; run them on a
                // worker thread so the UI stays responsive on large OTA packages.
                var payloadPath = await Task.Run(() =>
                {
                    Directory.CreateDirectory(outputDirectory);
                    using (var archive = ZipFile.OpenRead(zipPath))
                    {
                        var payloadEntry = SRFlasher.Utilities.PayloadExtractor.FindPayloadEntry(archive);
                        if (payloadEntry == null)
                            return null;

                        var path = Path.Combine(outputDirectory, "payload.bin");
                        payloadEntry.ExtractToFile(path, overwrite: true);
                        return path;
                    }
                }, ct);

                if (payloadPath == null)
                    return null;

                Log($"Extracted payload.bin from ZIP to {payloadPath}");
                return payloadPath;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Debug("Failed to extract payload.bin from ZIP: {Message}", ex.Message);
                return null;
            }
        }

        #endregion

        #region Full ROM flash pipeline

        public async Task<FlashResult> FlashRomAsync(FlashContext context, CancellationToken ct)
        {
            CancellationTokenSource localCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lock (_ctsLock) { _cts = localCts; }
            var token = localCts.Token;
            var stopwatch = Stopwatch.StartNew();

            // What this run has written. Declared before the try so a cancel, a
            // disconnect or an error can still name the partitions that landed.
            var writtenPartitions = new List<string>();

            try
            {
                var serial = context.Serial;
                Log($"=== Starting ROM flash ===");
                Log($"ROM: {context.RomFilePath}");
                Log($"Serial: {serial ?? "(any)"}");
                Log($"Partitions: {string.Join(", ", context.SelectedPartitions)}");

                if (string.IsNullOrWhiteSpace(context.RomFilePath) || !File.Exists(context.RomFilePath))
                {
                    return FlashResult.Fail("No valid ROM file selected.");
                }

                // Tools first: a missing or old adb/fastboot cannot flash, and a
                // refusal here beats a pipeline that dies at the first command.
                var toolProblem = await CheckFlashToolsAsync(token);
                if (toolProblem != null)
                    return toolProblem;

                // Re-check the package here, not only in the UI: batch runs and
                // any other caller reach this method directly, and a mismatched
                // kind must be refused before the first write.
                RomValidator.ValidationResult packageCheck = null;
                var packageExt = Path.GetExtension(context.RomFilePath).ToLowerInvariant();
                var packageName = Path.GetFileName(context.RomFilePath).ToLowerInvariant();
                var isArchive = packageExt == ".zip" || packageExt == ".tgz" || packageExt == ".tar" ||
                    (packageExt == ".gz" && packageName.EndsWith(".tar.gz"));
                if (isArchive)
                {
                    packageCheck = await _romValidator.ValidateAsync(context.RomFilePath);
                    var precheck = packageCheck;
                    if (!precheck.IsValid)
                    {
                        var why = string.Join(" ", precheck.Errors ?? new string[0]);
                        Log("[ERROR] Package refused before any write: " + why);
                        return FlashResult.Fail(
                            "The package did not pass validation — nothing was written.",
                            string.IsNullOrWhiteSpace(why) ? "See the LOGS tab for the reason." : why);
                    }
                }

                var isTarGzEarly = Path.GetExtension(context.RomFilePath).ToLowerInvariant() == ".tgz" ||
                    (Path.GetExtension(context.RomFilePath).ToLowerInvariant() == ".gz" &&
                     Path.GetFileName(context.RomFilePath).ToLowerInvariant().EndsWith(".tar.gz"));

                if ((context.SelectedPartitions == null || context.SelectedPartitions.Count == 0) && !isTarGzEarly)
                {
                    return FlashResult.Fail("No partitions selected for flashing.");
                }

                if (!IsValidSerial(serial))
                {
                    return FlashResult.Fail("Invalid device serial.",
                        "The device serial contains characters that are not allowed.",
                        _errorTranslator.TranslateFastbootError("device not found"));
                }

                ReportProgress(5, "Detect device", null, "Detecting device mode...");
                var mode = await DetectDeviceModeAsync(serial, token);
                Log($"Detected device mode: {mode}");

                // Battery pre-flight check (only possible while in ADB mode).
                if (mode == "AdbSystem" || mode == "AdbRecovery" || mode == "Sideload")
                {
                    ReportProgress(6, "Check battery", null, "Checking battery level...");
                    var batteryLevel = await GetBatteryLevelAsync(serial, token);
                    if (batteryLevel.HasValue)
                    {
                        Log($"Battery level: {batteryLevel.Value}% (minimum required: {MinBatteryLevel}%)");
                        if (batteryLevel.Value < MinBatteryLevel && !AllowBelowMinBattery)
                        {
                            return FlashResult.Fail(
                                $"Battery too low to flash: {batteryLevel.Value}% (minimum {MinBatteryLevel}%).",
                                "Please charge the device above the threshold and try again.",
                                new ErrorTranslator.ErrorInfo(
                                    $"Battery too low to flash: {batteryLevel.Value}% (minimum {MinBatteryLevel}%).",
                                    "Please charge the device above the threshold and try again."));
                        }
                        if (batteryLevel.Value < MinBatteryLevel)
                        {
                            Log("[Battery] Below the recommended minimum — continuing at the user's request (confirmed at the low-battery popup).");
                        }
                    }
                    else
                    {
                        Log("[Battery] Could not determine battery level; proceeding with caution.");
                    }
                }

                if (mode == "AdbSystem" || mode == "AdbRecovery" || mode == "Sideload")
                {
                    var rebootRes = await RebootToBootloaderAsync(serial, token);
                    if (!rebootRes.Success)
                        return rebootRes;
                    mode = "Fastboot";
                }

                if (mode == "AdbRecoveryNoShell")
                {
                    // adb says 'recovery', but the shell is closed, so adb
                    // reboot cannot work. Tell the user the way out instead of
                    // asking for the command that will fail.
                    return FlashResult.Fail(
                        "The recovery is running, but its adb shell is closed.",
                        "Reboot with the recovery's own menu (or the phone's key combo), choose 'Reboot to bootloader', " +
                        "and run the flash again. 'adb reboot bootloader' cannot work in this state.");
                }

                if (mode != "Fastboot" && mode != "FastbootD")
                {
                    return FlashResult.Fail(
                        "Device is not in fastboot/bootloader mode.",
                        "Reboot the device to the bootloader (adb reboot bootloader) and try again.",
                        _errorTranslator.TranslateFastbootError("device not found"));
                }

                // Battery in fastboot: adb dumpsys is not available, so read
                // the bootloader's own voltage where it answers.
                ReportProgress(12, "Check battery", null, "Checking battery voltage in the bootloader...");
                var millivolts = await QueryFastbootBatteryVoltageAsync(serial, token);
                if (millivolts.HasValue)
                {
                    Log($"[Battery] Bootloader reports {millivolts.Value} mV.");
                    if (BatteryGate.FastbootVerdict(millivolts, AllowBelowMinBattery) == BatteryGate.Verdict.TooLow)
                    {
                        Log($"[Battery] Bootloader reports {millivolts.Value} mV — below the {BatteryGate.MinimumFastbootMillivolts} mV minimum. Flash refused before any write.");
                        return FlashResult.Fail(
                            BatteryGate.TooLowMessage(millivolts.Value),
                            BatteryGate.TooLowDetail(millivolts.Value));
                    }
                    if (millivolts.Value < BatteryGate.MinimumFastbootMillivolts)
                        Log($"[Battery] Bootloader reports {millivolts.Value} mV — below the minimum; continuing at the user's request.");
                }
                else
                {
                    Log("[Battery] The bootloader did not report a battery voltage — charge level unknown. Keep the cable connected.");
                }

                ReportProgress(12, "Check bootloader", null, "Checking bootloader lock state...");
                var lockState = await QueryBootloaderLockStateAsync(serial, token);
                Log($"Bootloader lock state: {lockState}");
                if (lockState == "Locked")
                {
                    return FlashResult.Fail(
                        "Bootloader is locked. Flashing is not permitted.",
                        "Unlock the bootloader first (fastboot oem unlock). Note: this wipes all user data.",
                        _errorTranslator.TranslateFastbootError("cannot flash while locked"));
                }

                ReportProgress(13, "Anti-rollback check", null, "Checking anti-rollback version...");
                var anti = await QueryAntiRollbackAsync(serial, token);
                if (anti.HasValue && anti.Value > 0)
                {
                    Log($"[Anti-rollback] Device anti version: {anti.Value}");
                    Log($"[WARNING] Anti-rollback is ACTIVE ({anti.Value}). Flashing firmware older " +
                        "than this version may PERMANENTLY BRICK the device — this cannot be undone.");

                    var consentHandler = AntiRollbackConsentRequest;
                    if (consentHandler != null)
                    {
                        var consent = await consentHandler(anti.Value).ConfigureAwait(false);
                        if (!consent)
                        {
                            Log("[Anti-rollback] Flash cancelled by the user at the anti-rollback warning.");
                            return FlashResult.Fail(
                                "Flash cancelled at the anti-rollback warning.",
                                "The device's anti-rollback version is " + anti.Value + ". Flashing older firmware than this " +
                                "would permanently brick the device. Nothing was written.");
                        }
                        Log("[Anti-rollback] User accepted the risk — continuing.");
                    }
                    else
                    {
                        // Fail-closed: no consent dialog available (background run)
                        // → refuse rather than only warn in a log nobody may read.
                        Log("[Anti-rollback] No consent handler attached — flash refused (fail-safe).");
                        return FlashResult.Fail(
                            "Anti-rollback is active on this device.",
                            "Flashing firmware older than the anti version permanently bricks the device. " +
                            "Run the flash from the main app window so the warning can be confirmed.");
                    }
                }

                if (!anti.HasValue)
                {
                    Log("[WARNING] Anti-rollback version unknown — the downgrade guard cannot compare versions. " +
                        "Flash only firmware built for this device, or newer.");
                }

                // Slot health: the bootloader's verdict on both slots. A slot it
                // has already given up on cannot boot even when every write
                // reports OKAY, and the A/B fallback then boots the other slot
                // with a mismatched system.
                ReportProgress(13, "Slot health", null, "Reading the bootloader's slot status...");
                var slotHealth = await QuerySlotHealthAsync(serial, token);
                if (!string.IsNullOrWhiteSpace(slotHealth))
                {
                    Log("[Slot] Bootloader slot status: " + slotHealth + ".");
                    if (slotHealth.IndexOf("UNBOOTABLE", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        Log("[WARNING] A slot is marked unbootable (" + slotHealth + "). A payload writes the " +
                            "INACTIVE slot: if that is the failing one, the install lands there, its first boot " +
                            "fails and the bootloader falls back to the other slot — whose system belongs to the " +
                            "previous ROM while its boot chain belongs to this package, a combination that cannot " +
                            "boot either. That is the logo loop to look for; fix it with '--set-active' or a " +
                            "reinstall, not a wipe.");
                    }
                }

                ReportProgress(14, "Detect slot", null, "Detecting active slot...");
                var activeSlot = await QueryActiveSlotAsync(serial, token);
                Log($"Active slot: {activeSlot}");

                // An unreadable slot is NOT proof of an A-only device. Writing
                // unsuffixed boot/recovery on real A/B hardware fails or lands
                // in the wrong place, so stop and ask for a fresh read.
                if (activeSlot == "Unknown")
                {
                    return FlashResult.Fail(
                        "Could not read the device's active slot — nothing was written.",
                        "Reconnect the cable, or run 'fastboot getvar current-slot' and check the answer. " +
                        "The app will not guess the slot.");
                }

                bool isAB = activeSlot == "A" || activeSlot == "B";

                // Resolve the requested target slot: null/"Auto" flashes the active slot;
                // "Both" flashes both slots; "A"/"B" force one slot regardless of active.
                var slotsToFlash = new List<string>();
                if (!isAB)
                {
                    slotsToFlash.Add(null); // non-A/B device: no slot suffix
                }
                else if (string.Equals(context.TargetSlot, "Both", StringComparison.OrdinalIgnoreCase))
                {
                    slotsToFlash.Add("A");
                    slotsToFlash.Add("B");
                    Log("[Slot] Target: BOTH slots (A and B).");
                }
                else if (string.Equals(context.TargetSlot, "A", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(context.TargetSlot, "B", StringComparison.OrdinalIgnoreCase))
                {
                    var forced = context.TargetSlot.ToUpperInvariant();
                    slotsToFlash.Add(forced);
                    if (forced != activeSlot)
                        Log($"[Slot] Target: {forced} (inactive slot — image must match this slot's bootloader).") ;
                    else
                        Log($"[Slot] Target: {forced} (active slot).");
                }
                else
                {
                    slotsToFlash.Add(activeSlot);
                    Log($"[Slot] Target: auto (active slot {activeSlot}).");
                }

                // Package-vs-device guard, inside the pipeline: a script, a retry
                // or the batch queue reaches this method directly, so the check
                // cannot live only in the UI. It runs before extraction and the
                // wipe, so a wrong-device package costs nothing.
                if (packageCheck != null && packageCheck.DeviceIdentifiers != null &&
                    packageCheck.DeviceIdentifiers.Length > 0)
                {
                    ReportProgress(16, "Check package", null, "Checking the package against this device...");
                    var deviceProduct = await QueryFastbootStringAsync(serial, "product", token);
                    var deviceVerdict = PackageDeviceRules.Judge(packageCheck.DeviceIdentifiers, deviceProduct);
                    if (deviceVerdict == PackageDeviceRules.Verdict.Mismatch)
                    {
                        var mismatch = PackageDeviceRules.MismatchMessage(packageCheck.DeviceIdentifiers, deviceProduct);
                        Log("[Device check] " + mismatch);
                        return FlashResult.Fail(mismatch, PackageDeviceRules.MismatchDetail());
                    }
                    if (deviceVerdict == PackageDeviceRules.Verdict.Match)
                        Log("[Device check] The package matches this device (" + deviceProduct.Trim() + ").");
                    else
                        Log(PackageDeviceRules.CannotTellLine(packageCheck.DeviceIdentifiers));
                }

                ReportProgress(18, "Prepare images", null, "Preparing flash images...");
                var extLower = Path.GetExtension(context.RomFilePath).ToLowerInvariant();
                var fileNameLower = Path.GetFileName(context.RomFilePath).ToLowerInvariant();
                var isZip = extLower == ".zip";
                var isTarGz = extLower == ".tgz" || (extLower == ".gz" && fileNameLower.EndsWith(".tar.gz"));
                List<KeyValuePair<string, string>> imagesToFlash;

                if (isZip)
                {
                    var extractDir = Path.Combine(Path.GetTempPath(), "SRFlasher",
                        $"extract_{Guid.NewGuid():N}");
                    Directory.CreateDirectory(extractDir);
                    _lastExtractDir = extractDir;

                    var partitionsToExtract = context.SelectedPartitions
                        .Where(p => PayloadExtractablePartitions.Contains(p, StringComparer.OrdinalIgnoreCase))
                        .ToList();

                    if (partitionsToExtract.Count > 0)
                    {
                        imagesToFlash = await ExtractPayloadAsync(
                            context.RomFilePath, extractDir, partitionsToExtract, token);
                    }
                    else
                    {
                        imagesToFlash = new List<KeyValuePair<string, string>>();
                        Log("No payload-extractable partitions selected.");
                    }

                    // A boot-chain zip carries its images as loose .img files
                    // instead of a payload — flash the ones it actually ships.
                    if (imagesToFlash.Count == 0)
                    {
                        imagesToFlash = await ExtractLooseImagesAsync(
                            context.RomFilePath, extractDir, context.SelectedPartitions, token);

                        if (imagesToFlash.Count > 0)
                        {
                            Log($"Loose images found in the archive: {string.Join(", ", imagesToFlash.Select(k => k.Key))}");
                        }
                    }
                }
                else if (isTarGz)
                {
                    // MIUI/HyperOS fastboot package: loose *.img files inside a tar.gz.
                    // All valid images are flashed; partition selection is not used.
                    var extractDir = Path.Combine(Path.GetTempPath(), "SRFlasher",
                        $"extract_{Guid.NewGuid():N}");
                    Directory.CreateDirectory(extractDir);
                    _lastExtractDir = extractDir;

                    // The phone's own product name is what the package's
                    // android-info.txt is compared with. Unknown is allowed, but
                    // then the log says the check could not run.
                    var product = await QueryFastbootStringAsync(serial, "product", token);
                    Log("HyperOS/MIUI fastboot package detected — extracting the partitions this tool may write...");
                    imagesToFlash = await Task.Run(
                        () => ExtractTarGzImages(context.RomFilePath, extractDir, product), token);

                    if (imagesToFlash.Count == 0)
                    {
                        return FlashResult.Fail(
                            "No flashable images were found in the package.",
                            _lastTarGzError ?? "Ensure the file is an unmodified HyperOS/MIUI fastboot ROM (.tgz).");
                    }
                    Log($"Extracted {imagesToFlash.Count} image(s): " +
                        string.Join(", ", imagesToFlash.Select(k => k.Key)));
                }
                else
                {
                    var firstPartition = context.SelectedPartitions.First();
                    imagesToFlash = new List<KeyValuePair<string, string>>
                    {
                        new KeyValuePair<string, string>(firstPartition, context.RomFilePath)
                    };

                    if (context.SelectedPartitions.Count > 1)
                    {
                        Log($"[WARNING] A single image file can only be flashed to one partition. " +
                            $"\"{firstPartition}\" will be flashed; the other selected partitions " +
                            $"({string.Join(", ", context.SelectedPartitions.Skip(1))}) will be skipped. " +
                            "Use a ROM zip to flash multiple partitions.");
                    }
                }

                if (imagesToFlash.Count == 0 && isZip)
                {
                    // Name what this path can write. Asking for system or super
                    // in a payload zip extracts nothing at all, and the old
                    // message blamed a missing payload.bin that was there.
                    return FlashResult.Fail(
                        "No flashable image was extracted for " + string.Join(", ", context.SelectedPartitions) + ".",
                        "This path writes only these boot-chain partitions from a payload: " +
                        string.Join(", ", PayloadExtractablePartitions) +
                        ". Select one of them, or install the whole ROM from recovery.");
                }

                // The wipe runs only after the package produced a complete image
                // set. A corrupt or foreign ROM must never cost userdata before
                // it is found out.
                if (context.WipeData)
                {
                    // Nothing has been saved before this point. A clean flash
                    // replaces the boot chain and userdata, so the caller's
                    // boot-chain backup runs first (ON by default). A failed
                    // backup stops the wipe: data is not lost for nothing.
                    if (context.BackupBeforeWipe && context.BeforeWipeBackup != null)
                    {
                        Log("[Wipe] Saving the boot chain before the wipe...");
                        ReportProgress(18, "Backup before wipe", null, "Saving the boot chain before the wipe...");
                        FlashResult backup;
                        try
                        {
                            backup = await context.BeforeWipeBackup(token);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            backup = FlashResult.Fail("The backup before the wipe failed: " + ex.Message);
                        }
                        if (backup == null || !backup.Success)
                        {
                            var why = backup == null ? "The backup did not run." : backup.Message;
                            Log("[ERROR] The wipe was stopped: " + why);
                            return backup != null && !string.IsNullOrWhiteSpace(backup.TechnicalDetails)
                                ? FlashResult.Fail(why, backup.TechnicalDetails)
                                : FlashResult.Fail(why + " Nothing was erased.");
                        }
                        Log("[Backup] " + backup.Message);
                    }

                    Log("[Wipe] CLEAN FLASH requested — the package is unpacked and complete; erasing userdata and cache now...");
                    ReportProgress(19, "Factory wipe", null, "Erasing userdata and cache (clean flash)...");
                    var wipeRes = await FactoryWipeAsync(serial, token);
                    if (!wipeRes.Success)
                    {
                        Log($"[ERROR] Pre-flash wipe failed: {wipeRes.Message}");
                        return wipeRes;
                    }
                }
                else
                {
                    Log("[Wipe] DIRTY FLASH — existing data is preserved (no pre-flash wipe). " +
                        "If the ROM is from a different family (e.g. HyperOS <-> AOSP), consider WIPE DATA.");
                }

                int total = imagesToFlash.Count * slotsToFlash.Count;
                int index = 0;
                foreach (var kvp in imagesToFlash)
                {
                    if (token.IsCancellationRequested)
                        return RememberWritten(FlashResult.Fail("Flash operation cancelled by user.",
                            "No partition was being written at that moment. Check the LOGS tab before you flash again."),
                            writtenPartitions);

                    var partition = kvp.Key;
                    var imagePath = kvp.Value;

                    foreach (var targetSlot in slotsToFlash)
                    {
                        if (token.IsCancellationRequested)
                            return RememberWritten(FlashResult.Fail($"Flash cancelled while writing '{partition}'.",
                                "This partition may be partly written. Reflash it, or restore a backup, before you reboot."),
                                writtenPartitions);

                        index++;
                        int pct = 20 + (int)((double)(index - 1) / total * 60);
                        var slotLabel = isAB ? targetSlot : null;
                        ReportProgress(pct, "Flash partition", partition,
                            $"Flashing {partition}{(isAB ? $" ({targetSlot})" : "")} ({index}/{total})...");

                        // vbmeta with verity/verification disabled (cross-ROM migrations)
                        FlashResult flashRes;
                        if (context.DisableVerity && partition.Equals("vbmeta", StringComparison.OrdinalIgnoreCase))
                        {
                            flashRes = await FlashVbmetaDisabledAsync(serial, partition, imagePath, slotLabel, token);
                        }
                        else
                        {
                            flashRes = await FlashPartitionAsync(serial, partition, imagePath, slotLabel, token);
                        }
                        if (!flashRes.Success)
                            return RememberWritten(flashRes, writtenPartitions);

                        writtenPartitions.Add(partition);

                        // F12: read the partition back and compare it with the
                        // image that was written, where the bootloader allows
                        // 'fastboot fetch'. A refusal is "cannot verify", never
                        // a mismatch, and it stops the reads for this run.
                        await VerifyWriteReadBackAsync(serial, partition, imagePath, token);
                    }
                }

                ReportProgress(85, "Flash partition", null, "All selected partitions flashed.");

                // The extracted images are written — the temp payload
                // extraction (often 1-2 GB) can go immediately.
                CleanLastExtraction();

                if (context.WipeCache)
                {
                    var wipeRes = await WipeCacheAsync(serial, token);
                    if (!wipeRes.Success)
                        return RememberWritten(wipeRes, writtenPartitions);
                }

                if (context.PostFlashTarget != null)
                {
                    Log($"[Post-flash] Rebooting to {context.PostFlashTarget}.");
                    var rebootResult = await RebootAsync(serial, context.PostFlashTarget, token);
                    if (rebootResult.Success)
                    {
                        // The run is done: the hand-off to the phone succeeded.
                        // Before this, a good run ended at 95% and never said so.
                        ReportProgress(100, "Complete", null, $"Flashed — rebooting to {context.PostFlashTarget}.");
                        stopwatch.Stop();
                        Log($"=== ROM flash completed in {stopwatch.Elapsed:hh\\:mm\\:ss} ===");
                        rebootResult.Message = string.IsNullOrWhiteSpace(context.SuccessMessage)
                            ? "All selected partitions were flashed. " + rebootResult.Message
                            : context.SuccessMessage + " " + rebootResult.Message;
                        rebootResult.WrittenPartitions = writtenPartitions;
                    }
                    return RememberWritten(rebootResult, writtenPartitions);
                }

                Log("[Post-flash] Staying in the current mode (no reboot requested).");

                ReportProgress(100, "Complete", null, "Flash operation completed successfully.");
                stopwatch.Stop();
                Log($"=== ROM flash completed in {stopwatch.Elapsed:hh\\:mm\\:ss} ===");
                var ok = FlashResult.Ok(string.IsNullOrWhiteSpace(context.SuccessMessage)
                    ? "ROM flashed successfully."
                    : context.SuccessMessage);
                ok.WrittenPartitions = writtenPartitions;
                return ok;
            }
            catch (OperationCanceledException)
            {
                return RememberWritten(FlashResult.Fail("Flash operation cancelled by user.",
                    "Check the last partition named in the log: it may be partly written. Reflash it before you reboot."),
                    writtenPartitions);
            }
            catch (Exception ex)
            {
                _logger.Error("Flash operation failed: {Message}", ex.Message);
                Log($"Unexpected error: {ex.Message}");
                return RememberWritten(
                    FlashResult.Fail("An unexpected error occurred during flashing.", ex.Message),
                    writtenPartitions);
            }
            finally
            {
                // Runs on every exit, including cancel and error, so a failed
                // run cannot leave gigabytes in %TEMP%.
                CleanLastExtraction();
                stopwatch.Stop();
                lock (_ctsLock)
                {
                    if (_cts == localCts)
                        _cts = null;
                }
                localCts?.Dispose();
            }
        }

        /// <summary>
        /// Detect the current device mode ('Fastboot', 'FastbootD', 'AdbSystem',
        /// 'AdbRecovery', 'Sideload', or null). Public so the ViewModel can poll
        /// mode transitions (e.g. rebooting into sideload for zips).
        /// </summary>
        public async Task<string> DetectModeAsync(string serial, CancellationToken ct)
            => await DetectDeviceModeAsync(serial, ct);

        /// <summary>Set when adb itself answers with a protocol fault — the PC
        /// server is wedged and every device looks Disconnected until it dies.</summary>
        public bool LastAdbServerFault { get; private set; }

        private async Task<string> DetectDeviceModeAsync(string serial, CancellationToken ct)
        {
            if (await IsDeviceInFastbootAsync(serial, ct))
                return "Fastboot";

            var adbArgs = string.IsNullOrWhiteSpace(serial) ? "devices" : $"{Fb(serial)}devices";
            var adbOutput = await RunToolAsync(AdbPath, adbArgs, ct, timeout: TimeSpan.FromSeconds(10), verbose: false);
            if (adbOutput == null)
                return "Disconnected";
            if (adbOutput.Contains("protocol fault") || adbOutput.Contains("failed to check server version"))
            {
                if (!LastAdbServerFault)
                    Log("[Monitor] The PC adb server is stuck (protocol fault) — no device can show connected " +
                        "until it restarts. Kill the adb processes, then reconnect the phone.");
                LastAdbServerFault = true;
            }
            else LastAdbServerFault = false;

            // Same robust row parser as the fastboot check above: one shared
            // method, so padding in any adb/fastboot build is fine.
            foreach (var row in Utilities.AdbDeviceList.Rows(adbOutput))
            {
                var state = row.Value;
                if (state.Equals("device", StringComparison.OrdinalIgnoreCase))
                {
                    // A recovery's adbd reports "device" exactly like a booted
                    // system, but its shell is closed. Only a system whose shell
                    // answers is reported as AdbSystem.
                    return await IsAdbShellAliveAsync(serial, ct)
                        ? Utilities.DeviceStateRules.ModeAdbSystem
                        : Utilities.DeviceStateRules.ModeAdbRecoveryNoShell;
                }
                var classified = Utilities.DeviceStateRules.ClassifyAdbState(state, true);
                if (classified != null) return classified;
            }

            return "Disconnected";
        }

        /// <summary>
        /// True when this adb device answers a shell command. A recovery's adbd
        /// lists as "device" yet refuses the shell ("error: closed") after a data
        /// format: it holds no authorized host key and this recovery offers no
        /// prompt to create one. That must never read as a booted system.
        /// </summary>
        public async Task<bool> IsAdbShellAliveAsync(string serial, CancellationToken ct)
        {
            try
            {
                var args = string.IsNullOrWhiteSpace(serial) ? "shell echo ok" : $"{Fb(serial)}shell echo ok";
                var output = await RunToolAsync(AdbPath, args, ct, timeout: TimeSpan.FromSeconds(6), verbose: false);
                if (output == null) return false;
                var lower = output.ToLowerInvariant();
                if (lower.Contains("closed") || lower.Contains("error:") || lower.Contains("unauthorized"))
                    return false;
                return lower.Contains("ok");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Debug("adb shell probe failed: {Message}", ex.Message);
                return false;
            }
        }

        /// <summary>
        /// True when Windows lists the phone as a MEDIA device (WPD/MTP) under
        /// this serial. Only a booted Android exposes MTP; sideload and fastboot
        /// do not. A fresh install has USB debugging off, so adb answers nothing
        /// and this is the only boot signal left.
        /// </summary>
        public async Task<bool> IsPhoneUpAsMediaDeviceAsync(string serial, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(serial)) return false;
            try
            {
                var args = "-NoProfile -NonInteractive -Command \"Get-PnpDevice -PresentOnly -Class WPD | " +
                    "ForEach-Object { $_.InstanceId }\"";
                var output = await RunToolAsync("powershell.exe", args, ct,
                    timeout: TimeSpan.FromSeconds(25), verbose: false);
                if (string.IsNullOrWhiteSpace(output)) return false;
                foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (line.Trim().IndexOf(serial.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }
                return false;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Debug("Media-device probe failed: {Message}", ex.Message);
                return false;
            }
        }

        /// <summary>
        /// The bootloader's own verdict on both slots ('slot-unbootable:a/b',
        /// 'slot-retry-count:a/b'). A slot it has given up on is why an install
        /// can report every write OKAY and still never boot: the A/B fallback
        /// then starts the other slot, whose system belongs to another ROM.
        /// Returns null when the bootloader does not expose the variables.
        /// </summary>
        public async Task<string> QuerySlotHealthAsync(string serial, CancellationToken ct, bool verbose = true)
        {
            try
            {
                // ONE 'getvar all': this POCO F7 bootloader answers
                // "GetVar Variable Not found" for 'getvar slot-unbootable' and
                // 'getvar slot-retry-count' asked individually, while both are
                // present in the full dump (as "(bootloader) slot-unbootable:b:no").
                var args = string.IsNullOrWhiteSpace(serial) ? "getvar all" : $"{Fb(serial)}getvar all";
                var combined = await RunToolAsync(FastbootPath, args, ct,
                    timeout: TimeSpan.FromSeconds(30), verbose: false);
                if (string.IsNullOrWhiteSpace(combined)) return null;
                return Utilities.DeviceStateRules.DescribeSlotHealth(
                    Utilities.DeviceStateRules.ParseSlotUnbootable(combined, "a"),
                    Utilities.DeviceStateRules.ParseSlotRetryCount(combined, "a"),
                    Utilities.DeviceStateRules.ParseSlotUnbootable(combined, "b"),
                    Utilities.DeviceStateRules.ParseSlotRetryCount(combined, "b"));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Debug("Error querying slot health: {Message}", ex.Message);
                return null;
            }
        }

        private FlashResult TranslateFastbootFailure(string output, string operation, int? exitCode = null)
        {
            var errorInfo = _errorTranslator.TranslateFastbootError(output);
            var details = _errorTranslator.ExtractErrorMessage(output);
            // "Unknown error" is not a reason. When the tool printed nothing,
            // the exit code and that fact are the only facts there are.
            if (string.IsNullOrWhiteSpace(output))
                details = "fastboot printed nothing" +
                          (exitCode.HasValue ? " and exited with code " + exitCode.Value : "") +
                          ". Reconnect the cable, check the phone's screen, and try again.";
            return FlashResult.Fail(
                $"Fastboot {operation} failed: {errorInfo.UserMessage}",
                details,
                errorInfo);
        }

        #endregion
    }
}
