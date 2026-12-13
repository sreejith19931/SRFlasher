using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SRFlasher.Services;
using SRFlasher.Utilities;

namespace SRFlasher.ViewModels
{
    // Session 3, stage 1: the recovery-backup + rescue coordinator, split out
    // of MainWindowViewModel.cs. Same class, second file — zero behaviour
    // change; the full service extraction (state decoupling) comes next,
    // once this file is proven on device.
    public partial class MainWindowViewModel
    {

        // Shared fastboot runner for the small tools.
        private async System.Threading.Tasks.Task<string> RunFastbootAsync(string args, TimeSpan timeout)
        {
            // A wireless TLS serial never matches a fastboot device — serial-less
            // fastboot addresses the single connected phone instead.
            var serialArg = string.IsNullOrWhiteSpace(CurrentDeviceSerial) ||
                            CurrentDeviceSerial.StartsWith("adb-", StringComparison.OrdinalIgnoreCase)
                ? ""
                : "-s \"" + CurrentDeviceSerial + "\" ";
            return await GetCombinedToolOutputAsync(
                ToolPathResolver.GetToolPath("fastboot"),
                serialArg + args, timeout, AbortToken);
        }

        /// <summary>
        /// An erase is confirmed only by the bootloader's own OKAY. Empty
        /// output or a killed command used to count as done, because it held
        /// no "failed" word.
        /// </summary>
        internal static bool FastbootEraseConfirmed(string output)
        {
            if (string.IsNullOrWhiteSpace(output)) return false;
            var o = output.ToLowerInvariant();
            if (o.Contains("failed") || o.Contains("error") || o.Contains("unknown partition") ||
                o.Contains("not allowed") || o.Contains("cancel")) return false;
            return o.Contains("okay");
        }

        private static bool FastbootFailed(string output)
        {
            var o = (output ?? "").ToLowerInvariant();
            return o.Contains("failed") || o.Contains("error") || o.Contains("unknown partition")
                || o.Contains("cancel");
        }

        // A fetch that the bootloader does not implement must not be reported
        // as "partition not present": those are different problems.
        private static bool FetchUnsupported(string output)
        {
            var o = (output ?? "").ToLowerInvariant();
            return o.Contains("does not support fetch") || o.Contains("not support") ||
                   o.Contains("unknown command") || o.Contains("command not allowed");
        }

        private static string BackupHashPath(string imagePath) => imagePath + ".sha256";

        private static string ComputeSha256(string filePath)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            using (var fs = File.OpenRead(filePath))
            {
                var hash = sha.ComputeHash(fs);
                var sb = new System.Text.StringBuilder(hash.Length * 2);
                foreach (var b in hash) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        /// <summary>Record the image hash next to the backup, so a truncated or
        /// swapped file is caught before a restore writes it.</summary>
        private void RecordBackupHash(string imagePath)
        {
            try
            {
                File.WriteAllText(BackupHashPath(imagePath),
                    ComputeSha256(imagePath) + "  " + Path.GetFileName(imagePath));
            }
            catch (Exception ex)
            {
                _logger.Debug("Backup hash write failed: {Message}", ex.Message);
            }
        }

        /// <summary>
        /// True when the backup matches its recorded hash. A backup made by an
        /// older build has no hash file: it is allowed, with a warning, so the
        /// user is never locked out of their only copy.
        /// </summary>
        private bool VerifyBackupHash(string partition, string imagePath, out string problem)
        {
            problem = null;
            try
            {
                if (!File.Exists(imagePath))
                {
                    problem = "the backup file is missing";
                    return false;
                }
                var hashFile = BackupHashPath(imagePath);
                if (!File.Exists(hashFile))
                {
                    Log("[WARNING] " + partition + " backup has no recorded checksum (made by an older build) — its integrity cannot be checked.");
                    return true;
                }
                var expected = (File.ReadAllText(hashFile) ?? string.Empty).Trim()
                    .Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                var actual = ComputeSha256(imagePath);
                if (!string.IsNullOrEmpty(expected) &&
                    !string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
                {
                    problem = "the backup's checksum does not match its file — the file is damaged or was replaced";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                problem = "the backup could not be read: " + ex.Message;
                return false;
            }
        }

        // Dedicated-recovery devices: the 'recovery' partition. A/B devices:
        // the recovery ramdisk lives in boot/vendor_boot (+ init_boot).
        // Documents\SRFlasher\Backups — the path README and the UI promise, and
        // a local folder that is not synced by a roaming profile.
        private static string BackupsRoot => System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "SRFlasher", "Backups");
        private string BackupDirForSerial(string serial) =>
            System.IO.Path.Combine(BackupsRoot, string.IsNullOrWhiteSpace(serial) ? "unknown" : serial);

        private string[] RecoveryBackupPartitions => IsAbDevice
            ? new[] { "boot", "vendor_boot", "init_boot" }
            : new[] { "recovery" };

        // partition -> latest backup file for the current serial.
        private readonly Dictionary<string, string> _recoveryBackupFiles = new Dictionary<string, string>();
        // partition -> the A/B slot the backup was taken from ('a'/'b'), when known.
        private readonly Dictionary<string, string> _recoveryBackupSlots = new Dictionary<string, string>();
        private string _recoveryBackupStamp = string.Empty;

        public bool RecoveryBackupExists => _recoveryBackupFiles.Count > 0;
        public string RecoveryBackupText => _recoveryBackupFiles.Count == 0
            ? string.Empty
            : "Stock recovery backed up (" + _recoveryBackupStamp + "): " +
              string.Join(", ", _recoveryBackupFiles.Keys) +
              " — restore it if the custom recovery fails to load.";
        public Visibility RecoveryBackupVisibility =>
            _recoveryBackupFiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;


        public class BackupInventoryItem
        {
            public string FileName { get; set; }
            public string SizeDisplay { get; set; }
            public string Recorded { get; set; }
            public string FullPath { get; set; }
        }

        public System.Collections.ObjectModel.ObservableCollection<BackupInventoryItem> BackupInventory { get; private set; }

        public Visibility BackupInventoryVisibility =>
            BackupInventory != null && BackupInventory.Count > 0
                ? Visibility.Visible : Visibility.Collapsed;

        private void RefreshBackupInventory()
        {
            try
            {
                if (BackupInventory == null) return;
                BackupInventory.Clear();
                var dir = BackupDirForSerial(CurrentDeviceSerial);
                if (!Directory.Exists(dir))
                {
                    OnPropertyChanged(nameof(BackupInventoryVisibility));
                    return;
                }
                var files = Directory.GetFiles(dir, "*.img")
                    .Select(f => new FileInfo(f))
                    .OrderByDescending(fi => fi.LastWriteTime)
                    .ToList();
                foreach (var fi in files)
                {
                    BackupInventory.Add(new BackupInventoryItem
                    {
                        FileName = fi.Name,
                        SizeDisplay = (fi.Length / 1024 / 1024) + " MB",
                        Recorded = fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm"),
                        FullPath = fi.FullName
                    });
                }
                OnPropertyChanged(nameof(BackupInventoryVisibility));
            }
            catch (Exception ex)
            {
                _logger.Debug("Backup inventory failed: {Message}", ex.Message);
            }
        }

        public void OpenBackupsFolder()
        {
            try
            {
                var dir = BackupDirForSerial(CurrentDeviceSerial);
                Directory.CreateDirectory(dir);
                System.Diagnostics.Process.Start("explorer.exe", "\"" + dir + "\"");
            }
            catch (Exception ex)
            {
                Log("[Backup] Could not open the backups folder: " + ex.Message);
                ShowToast("Error", "Could not open the backups folder", ex.Message);
            }
        }

        /// <summary>
        /// Deletes every backup file EXCEPT the newest set (the one the
        /// restore card points at). Returns the number of files removed.
        /// </summary>
        public int DeleteOldBackups()
        {
            var removed = 0;
            try
            {
                var dir = BackupDirForSerial(CurrentDeviceSerial);
                if (!Directory.Exists(dir)) return 0;
                var latestStamp = _recoveryBackupFiles.Values
                    .Select(f => Utilities.AdditionalFileRules.ParseBackupStamp(System.IO.Path.GetFileNameWithoutExtension(f), out _))
                    .OrderByDescending(s => s)
                    .FirstOrDefault();
                // Recovery sets and critical sets are taken at different times,
                // so each kind keeps its own newest stamp. Sidecar hashes go
                // with their image.
                foreach (var pattern in new[] { "*-backup-*.img", "*-critical-*.img" })
                {
                    var patternLatest = Directory.GetFiles(dir, pattern)
                        .Select(f => Utilities.AdditionalFileRules.ParseBackupStamp(
                            System.IO.Path.GetFileNameWithoutExtension(f), out _))
                        .OrderByDescending(s => s)
                        .FirstOrDefault();
                    foreach (var f in Directory.GetFiles(dir, pattern))
                    {
                        var stamp = Utilities.AdditionalFileRules.ParseBackupStamp(System.IO.Path.GetFileNameWithoutExtension(f), out _);
                        if (stamp != patternLatest)
                        {
                            try { File.Delete(f); removed++; } catch { }
                            try { if (File.Exists(BackupHashPath(f))) File.Delete(BackupHashPath(f)); } catch { }
                        }
                    }
                }
                if (removed > 0)
                {
                    Log("[Backup] Removed " + removed + " old backup file(s) — the newest set was kept.");
                    ScanRecoveryBackup();
                }
            }
            catch (Exception ex)
            {
                Log("[Backup] Deleting old backups failed: " + ex.Message);
            }
            return removed;
        }

        private void ScanRecoveryBackup()
        {
            var dir = BackupDirForSerial(CurrentDeviceSerial);
            _recoveryBackupFiles.Clear();
            _recoveryBackupStamp = string.Empty;
            try
            {
                if (Directory.Exists(dir))
                {
                    _recoveryBackupSlots.Clear();
                    var files = Directory.GetFiles(dir, "*-backup-*.img");
                    string latest = null;
                    foreach (var f in files)
                    {
                        var stamp = Utilities.AdditionalFileRules.ParseBackupStamp(System.IO.Path.GetFileNameWithoutExtension(f), out _);
                        if (latest == null || string.CompareOrdinal(stamp, latest) > 0)
                            latest = stamp;
                    }
                    if (latest != null)
                    {
                        foreach (var f in files)
                        {
                            var stamp = Utilities.AdditionalFileRules.ParseBackupStamp(System.IO.Path.GetFileNameWithoutExtension(f), out var slot);
                            if (stamp != latest) continue;
                            var name = System.IO.Path.GetFileNameWithoutExtension(f) ?? "";
                            var idx = name.LastIndexOf("-backup-", StringComparison.Ordinal);
                            if (idx <= 0) continue;
                            var part = name.Substring(0, idx);
                            if (File.Exists(f) && new FileInfo(f).Length > 1024 * 1024)
                            {
                                _recoveryBackupFiles[part] = f;
                                if (!string.IsNullOrEmpty(slot))
                                    _recoveryBackupSlots[part] = slot;
                            }
                        }
                        _recoveryBackupStamp = latest.Insert(4, "/").Insert(7, "/");
                    }
                }
            }
            catch (Exception ex)
            {
                Log("[Backup] Scan failed: " + ex.Message);
            }
            OnPropertyChanged(nameof(RecoveryBackupExists));
            OnPropertyChanged(nameof(RecoveryBackupText));
            OnPropertyChanged(nameof(RecoveryBackupVisibility));
            OnPropertyChanged(nameof(RecoveryStockRestoreEnabled));
            OnPropertyChanged(nameof(RecoveryStockRestoreReason));
            OnPropertyChanged(nameof(BackupDirDisplay));
            RefreshBackupInventory();
        }

        // Pulls the recovery-carrying partitions to the PC while the device
        // is in fastboot (fastboot fetch reads the ACTIVE slot by default).
        private async System.Threading.Tasks.Task<bool> BackupStockRecoveryViaFastbootAsync(string serial)
        {
            var dir = BackupDirForSerial(serial);
            Directory.CreateDirectory(dir);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var fastboot = ToolPathResolver.GetToolPath("fastboot");
            var okAny = false;
            foreach (var part in RecoveryBackupPartitions)
            {
                var slotTag = Utilities.AdditionalFileRules.SlotTagForBackup(IsAbDevice, _currentActiveSlot);
                var file = System.IO.Path.Combine(dir, part + "-backup-" + stamp + slotTag + ".img");
                Log("[Backup] Fetching " + part + " -> " + System.IO.Path.GetFileName(file) + " ...");
                var output = await RunFastbootAsync(
                    "fetch " + part + " \"" + file + "\"",
                    TimeSpan.FromMinutes(6));
                var exists = File.Exists(file) && new FileInfo(file).Length > 1024 * 1024;
                if (exists)
                {
                    okAny = true;
                    RecordBackupHash(file);
                    Log("[✓] " + part + " backed up (" + (new FileInfo(file).Length / 1024 / 1024) + " MB).");
                }
                else
                {
                    try { if (File.Exists(file)) File.Delete(file); } catch (Exception ex) { _logger.Debug("Backup temp file cleanup failed: " + ex.Message); }
                    var primary = part == (IsAbDevice ? "boot" : "recovery");
                    if (FetchUnsupported(output))
                    {
                        RememberFetchRefusal(serial);
                        Log("[Backup] This bootloader does not support 'fastboot fetch' — " + part +
                            " cannot be read over fastboot. The recovery-side backup can still be used.");
                    }
                    else if (primary)
                        Log("[ERROR] " + part + " backup failed: " + (output ?? "no output").Trim());
                    else
                        Log("[Backup] " + part + " was not readable and may not exist on this device — skipped (" +
                            (output ?? "no output").Trim() + ").");
                }
            }
            return okAny;
        }

        // Recovery-side backup (dd + adb pull) for the installer-zip route:
        // the device is booted in a recovery, where adbd runs as root.
        private async System.Threading.Tasks.Task<bool> BackupStockRecoveryViaRecoveryAsync(string serial)
        {
            var dir = BackupDirForSerial(serial);
            Directory.CreateDirectory(dir);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var adb = ToolPathResolver.GetToolPath("adb");
            var slot = _currentActiveSlot != null ? _currentActiveSlot.Trim().TrimStart('_').ToLowerInvariant() : "";
            var suffix = IsAbDevice && !string.IsNullOrEmpty(slot) ? "_" + slot : "";
            var okAny = false;
            foreach (var part in RecoveryBackupPartitions)
            {
                var dev = "/dev/block/by-name/" + part + suffix;
                var remote = "/tmp/" + part + "-backup.img";
                var slotTag = IsAbDevice && !string.IsNullOrEmpty(slot) ? "-" + slot : "";
                var local = System.IO.Path.Combine(dir, part + "-backup-" + stamp + slotTag + ".img");
                Log("[Backup] Reading " + part + suffix + " on the device ...");
                var dd = await GetCombinedToolOutputAsync(adb,
                    "-s \"" + serial + "\" shell dd if=\"" + dev + "\" of=\"" + remote + "\" bs=4194304",
                    TimeSpan.FromMinutes(4), AbortToken);
                var ddOk = !string.IsNullOrWhiteSpace(dd) &&
                    (dd.Contains("records in") || dd.Contains("bytes copied") || dd.Contains("bytes transferred"));
                if (!ddOk)
                {
                    var primary = part == (IsAbDevice ? "boot" : "recovery");
                    if (primary)
                        Log("[ERROR] " + part + " backup (dd) failed: " + (dd ?? "no output").Trim());
                    else
                        Log("[Backup] " + part + " not readable on this device — skipped.");
                    continue;
                }
                var pull = await _processManager.ExecuteAsync(adb,
                    "-s \"" + serial + "\" pull \"" + remote + "\" \"" + local + "\"",
                    TimeSpan.FromMinutes(4), _cts?.Token ?? CancellationToken.None);
                await GetCombinedToolOutputAsync(adb,
                    "-s \"" + serial + "\" shell rm -f \"" + remote + "\"",
                    TimeSpan.FromSeconds(15));
                if (File.Exists(local) && new FileInfo(local).Length > 1024 * 1024)
                {
                    okAny = true;
                    RecordBackupHash(local);
                    Log("[✓] " + part + " backed up (" + (new FileInfo(local).Length / 1024 / 1024) + " MB).");
                }
                else
                {
                    try { if (File.Exists(local)) File.Delete(local); } catch (Exception ex) { _logger.Debug("Backup temp file cleanup failed: " + ex.Message); }
                    Log("[ERROR] " + part + " backup pull failed.");
                }
            }
            return okAny;
        }

        // The one entry point: picks the route by the CURRENT mode. Returns
        // true when a usable backup exists afterwards.
        private async System.Threading.Tasks.Task<bool> BackupStockRecoveryAutoAsync(string serial)
        {
            if (string.IsNullOrWhiteSpace(serial)) return false;
            Log("[Backup] Backing up the stock recovery before touching the custom recovery...");
            bool ok;
            if (_currentPhoneMode == DeviceMode.AdbRecovery)
                ok = await BackupStockRecoveryViaRecoveryAsync(serial);
            else if (IsFastbootMode)
                ok = await BackupStockRecoveryViaFastbootAsync(serial);
            else
            {
                Log("[Backup] Skipped — the device is in " + _currentPhoneMode +
                    "; recovery backups need recovery (dd) or fastboot (fetch) mode.");
                return false;
            }
            if (ok)
            {
                Log("[Backup] Stock recovery saved under " + BackupDirForSerial(serial) +
                    " — restore it if the custom recovery fails to load.");
                NoteSessionBackup("PC backup: " + BackupDirForSerial(serial));
                ScanRecoveryBackup();
            }
            return ok;
        }

        // Restore helper: writes the latest backup set back to the device.
        public bool RecoveryStockRestoreEnabled => !IsFlashing && DeviceConnected &&
            _currentLockStatus == "Unlocked" && RecoveryBackupExists;
        public string RecoveryStockRestoreReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (!RecoveryBackupExists) return "No stock recovery backup found for this device";
                if (!DeviceConnected) return "No device connected";
                if (_currentLockStatus != "Unlocked") return "Bootloader must be unlocked";
                return "Reboots to the bootloader first, then writes the backed-up stock recovery images back (fastboot, active slot)";
            }
        }

        public async System.Threading.Tasks.Task RestoreStockRecoveryAsync()
        {
            if (IsFlashing || !RecoveryStockRestoreEnabled) return;
            if (!ConfirmLowBatteryBeforeFlash()) return;
            IsFlashing = true;
            StartFlashStopwatch();
            try
            {
                if (!IsFastbootMode && !await EnsureFastbootAsync())
                {
                    ShowToast("Error", "No fastboot device", "Could not reach the bootloader — check the LOGS tab.");
                    return;
                }

                // A restore to the other slot can put the wrong ramdisk where
                // the next boot reads it, so it needs an explicit answer — not
                // a log line the user never opens.
                var curSlot = (_currentActiveSlot ?? "").Trim().TrimStart('_').ToLowerInvariant();
                var mismatched = new List<string>();
                if (IsAbDevice && (curSlot == "a" || curSlot == "b"))
                {
                    foreach (var pair in _recoveryBackupFiles)
                    {
                        if (_recoveryBackupSlots.TryGetValue(pair.Key, out var backedSlot) &&
                            backedSlot != curSlot)
                            mismatched.Add(pair.Key + " (backup " + backedSlot.ToUpperInvariant() +
                                ", active " + curSlot.ToUpperInvariant() + ")");
                    }
                }
                if (mismatched.Count > 0)
                {
                    var proceed = await System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                        Dialogs.ConfirmDialog.Show(
                            System.Windows.Application.Current?.MainWindow,
                            "RESTORE FROM THE OTHER SLOT",
                            "These backups came from a different slot than the active one:\n\n  " +
                            string.Join("\n  ", mismatched) +
                            "\n\nWriting them here can put the wrong ramdisk where the next boot reads it.\n\nContinue?",
                            "RESTORE ANYWAY", "CANCEL", danger: true));
                    if (!proceed)
                    {
                        Log("[Backup] Restore cancelled at the slot-mismatch warning. Nothing was written.");
                        return;
                    }
                }

                var restored = new List<string>();
                string failure = null;
                var index = 0;
                foreach (var pair in _recoveryBackupFiles)
                {
                    index++;
                    UpdateProgress(10 + index * 60 / Math.Max(1, _recoveryBackupFiles.Count),
                        "Restore " + pair.Key);
                    if (!VerifyBackupHash(pair.Key, pair.Value, out var problem))
                    {
                        failure = pair.Key + ": " + problem + ". Nothing else was written.";
                        Log("[ERROR] " + failure);
                        break;
                    }
                    Log("[Backup] Restoring " + pair.Key + " from " + System.IO.Path.GetFileName(pair.Value) + " ...");
                    var result = await _flashService.FlashPartitionAsync(
                        CurrentDeviceSerial, pair.Key, pair.Value, null, AbortToken);
                    if (!result.Success)
                    {
                        failure = pair.Key + ": " + result.Message;
                        Log("[ERROR] " + failure);
                        break;
                    }
                    restored.Add(pair.Key);
                    Log("[✓] " + pair.Key + " restored (fastboot OKAY).");
                }

                if (failure == null && restored.Count > 0)
                {
                    Log("[Backup] Stock recovery restore finished: " + string.Join(", ", restored) +
                        " — write confirmed for each partition. REBOOT TO RECOVERY to verify.");
                    ShowToast("Success", "Stock recovery restored",
                        "Written and confirmed: " + string.Join(", ", restored) + ". REBOOT TO RECOVERY to verify.");
                }
                else
                {
                    ShowToast("Error", "Restore did not finish",
                        (restored.Count == 0 ? "No partition was written. " :
                         "Written before the failure: " + string.Join(", ", restored) + ". ") +
                        (failure ?? "No backup file was available."));
                }
            }
            finally
            {
                IsFlashing = false;
                StopFlashStopwatch();
                RefreshButtonStates();
            }
        }

        // --- CRITICAL PARTITION RESTORE ---
        // The backup route had no way back: persist/modem/modemst/files were
        // saved "because nothing else can restore them", then could not be
        // written. This is that way back.
        private Dictionary<string, string> LatestCriticalSet()
        {
            var set = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var dir = BackupDirForSerial(CurrentDeviceSerial);
                if (!Directory.Exists(dir)) return set;
                var files = Directory.GetFiles(dir, "*-critical-*.img");
                var latest = files
                    .Select(f => Utilities.AdditionalFileRules.ParseBackupStamp(
                        System.IO.Path.GetFileNameWithoutExtension(f), out _))
                    .OrderByDescending(s => s)
                    .FirstOrDefault();
                if (latest == null) return set;
                foreach (var f in files)
                {
                    var stamp = Utilities.AdditionalFileRules.ParseBackupStamp(
                        System.IO.Path.GetFileNameWithoutExtension(f), out _);
                    if (stamp != latest) continue;
                    var name = System.IO.Path.GetFileNameWithoutExtension(f) ?? string.Empty;
                    var idx = name.IndexOf("-critical-", StringComparison.Ordinal);
                    if (idx > 0) set[name.Substring(0, idx)] = f;
                }
            }
            catch (Exception ex)
            {
                _logger.Debug("Critical set scan failed: {Message}", ex.Message);
            }
            return set;
        }

        public bool CriticalRestoreEnabled => !IsFlashing && DeviceConnected &&
            _currentLockStatus == "Unlocked" && LatestCriticalSet().Count > 0;
        public string CriticalRestoreReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (!DeviceConnected) return "No device connected";
                if (_currentLockStatus != "Unlocked") return "Bootloader must be unlocked";
                var set = LatestCriticalSet();
                if (set.Count == 0) return "No critical-partition backup found for this device";
                return "Writes the newest critical backup back to the phone (" + string.Join(", ", set.Keys) + ")";
            }
        }

        public async System.Threading.Tasks.Task RestoreCriticalPartitionsAsync()
        {
            if (IsFlashing || !CriticalRestoreEnabled) return;
            if (!ConfirmLowBatteryBeforeFlash()) return;
            var set = LatestCriticalSet();
            var proceed = await System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                Dialogs.ConfirmDialog.Show(
                    System.Windows.Application.Current?.MainWindow,
                    "RESTORE CRITICAL PARTITIONS",
                    "This writes these backed-up partitions back to the phone:\n\n  " +
                    string.Join("\n  ", set.Keys) +
                    "\n\nA wrong image here can break the radio or the device identity.\n" +
                    "Only continue when you know this backup is correct.\n\nContinue?",
                    "RESTORE", "CANCEL", danger: true));
            if (!proceed)
            {
                Log("[Backup] Critical restore cancelled. Nothing was written.");
                return;
            }

            IsFlashing = true;
            StartFlashStopwatch();
            try
            {
                if (!IsFastbootMode && !await EnsureFastbootAsync())
                {
                    ShowToast("Error", "No fastboot device", "Could not reach the bootloader — check the LOGS tab.");
                    return;
                }
                var restored = new List<string>();
                string failure = null;
                var index = 0;
                foreach (var pair in set)
                {
                    index++;
                    UpdateProgress(10 + index * 60 / Math.Max(1, set.Count), "Restore " + pair.Key);
                    if (!VerifyBackupHash(pair.Key, pair.Value, out var problem))
                    {
                        failure = pair.Key + ": " + problem + ". Nothing else was written.";
                        Log("[ERROR] " + failure);
                        break;
                    }
                    Log("[Backup] Restoring critical partition " + pair.Key + " ...");
                    var result = await _flashService.FlashPartitionAsync(
                        CurrentDeviceSerial, pair.Key, pair.Value, null, AbortToken);
                    if (!result.Success)
                    {
                        failure = pair.Key + ": " + result.Message;
                        Log("[ERROR] " + failure);
                        break;
                    }
                    restored.Add(pair.Key);
                    Log("[✓] " + pair.Key + " restored (fastboot OKAY).");
                }

                if (failure == null && restored.Count > 0)
                    ShowToast("Success", "Critical partitions restored",
                        "Written and confirmed: " + string.Join(", ", restored) + ". Reboot and test the radio.");
                else
                    ShowToast("Error", "Critical restore did not finish",
                        (restored.Count == 0 ? "No partition was written. " :
                         "Written before the failure: " + string.Join(", ", restored) + ". ") +
                        (failure ?? "No backup file was available."));
            }
            finally
            {
                IsFlashing = false;
                StopFlashStopwatch();
                RefreshButtonStates();
            }
        }

        // --- ERASE FRP ---
        public bool EraseFrpEnabled => !IsFlashing && DeviceConnected && _currentLockStatus == "Unlocked";
        public string EraseFrpReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (!DeviceConnected) return "No device connected";
                if (_currentLockStatus != "Unlocked") return "Bootloader must be unlocked";
                return "Reboots to the bootloader first, then erases the frp partition (Google account lock counter) — for repurposing a device you own";
            }
        }

        public async System.Threading.Tasks.Task EraseFrpAsync()
        {
            if (IsFlashing || !EraseFrpEnabled) return;
            IsFlashing = true;
            try
            {
                if (!IsFastbootMode && !await EnsureFastbootAsync())
                {
                    ShowToast("Error", "No fastboot device", "Could not reach the bootloader — check the LOGS tab.");
                    return;
                }
                Log("[Rescue] Erasing the frp partition (removes the Google account lock marker)...");
                var output = await RunFastbootAsync("erase frp", TimeSpan.FromSeconds(60));
                if (FastbootEraseConfirmed(output))
                {
                    Log("[✓] FRP partition erased. FRP is cleared — do not add a Google account to hand the device over.");
                    ShowToast("Success", "FRP erased", "The frp partition was wiped via fastboot.");
                }
                else
                {
                    Log("[ERROR] FRP erase failed: " + (output ?? "no output").Trim());
                    Log("    Many bootloaders do not expose 'frp' to fastboot — on those devices FRP removal " +
                        "needs an authorized EDL/service flash. Nothing was changed.");
                    ShowToast("Error", "FRP erase failed", "This bootloader refuses the erase — nothing was changed.");
                }
            }
            finally
            {
                IsFlashing = false;
                RefreshButtonStates();
            }
        }

        // --- WIPE METADATA ---
        public bool EraseMetadataEnabled => !IsFlashing && DeviceConnected && _currentLockStatus == "Unlocked";
        public string EraseMetadataReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (!DeviceConnected) return "No device connected";
                if (_currentLockStatus != "Unlocked") return "Bootloader must be unlocked";
                return "Reboots to the bootloader first, then erases the metadata partition (encryption keys + fbe state) — helps when the phone is stuck encrypting or refuses to decrypt";
            }
        }

        public async System.Threading.Tasks.Task EraseMetadataAsync()
        {
            if (IsFlashing || !EraseMetadataEnabled) return;
            IsFlashing = true;
            try
            {
                if (!IsFastbootMode && !await EnsureFastbootAsync())
                {
                    ShowToast("Error", "No fastboot device", "Could not reach the bootloader — check the LOGS tab.");
                    return;
                }
                Log("[Rescue] Erasing the metadata partition (encryption keys / fbe state)...");
                var output = await RunFastbootAsync("erase metadata", TimeSpan.FromSeconds(60));
                if (FastbootEraseConfirmed(output))
                {
                    Log("[✓] Metadata erased — the phone boots unencrypted and the ROM re-encrypts fresh.");
                    ShowToast("Success", "Metadata erased", "Encryption state reset — the ROM re-encrypts on next setup.");
                }
                else
                {
                    Log("[ERROR] Metadata erase failed: " + (output ?? "no output").Trim());
                    ShowToast("Error", "Erase failed", "The bootloader refused the erase — nothing was changed.");
                }
            }
            finally
            {
                IsFlashing = false;
                RefreshButtonStates();
            }
        }

        // --- ERASE MISC (unstuck recovery boot) ---
        public bool EraseMiscEnabled => !IsFlashing && DeviceConnected && _currentLockStatus == "Unlocked";
        public string EraseMiscReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (!DeviceConnected) return "No device connected";
                if (_currentLockStatus != "Unlocked") return "Bootloader must be unlocked";
                return "Reboots to the bootloader first, then erases the misc partition — clears the boot-into-recovery command when the phone is stuck in a recovery boot loop";
            }
        }

        public async System.Threading.Tasks.Task EraseMiscAsync()
        {
            if (IsFlashing || !EraseMiscEnabled) return;
            IsFlashing = true;
            try
            {
                if (!IsFastbootMode && !await EnsureFastbootAsync())
                {
                    ShowToast("Error", "No fastboot device", "Could not reach the bootloader — check the LOGS tab.");
                    return;
                }
                Log("[Rescue] Erasing the misc partition (clears the stuck boot-into-recovery command)...");
                var output = await RunFastbootAsync("erase misc", TimeSpan.FromSeconds(60));
                if (FastbootEraseConfirmed(output))
                {
                    Log("[✓] Misc erased — the pending recovery-boot instruction is gone. Reboot to system.");
                    ShowToast("Success", "Misc erased", "The recovery boot loop command is cleared.");
                }
                else
                {
                    Log("[ERROR] Misc erase failed: " + (output ?? "no output").Trim());
                    ShowToast("Error", "Erase failed", "The bootloader refused the erase — nothing was changed.");
                }
            }
            finally
            {
                IsFlashing = false;
                RefreshButtonStates();
            }
        }

        // --- BOOT-CHAIN BACKUP BEFORE A CLEAN WIPE ---
        // A CLEAN flash erases userdata and then rewrites the boot chain. The
        // wipe is the point of no return, so these partitions are read off the
        // phone first (fastboot fetch — read-only, nothing is written).
        internal static readonly string[] BootChainBackupPartitions =
            { "boot", "init_boot", "vendor_boot", "dtbo", "vbmeta" };

        public async System.Threading.Tasks.Task<FlashResult> BackupBootChainBeforeWipeAsync(CancellationToken ct)
        {
            if (!IsFastbootMode)
                return FlashResult.Fail("The boot chain was not saved: the phone is not in fastboot.",
                    "Nothing was erased. Put the phone in the bootloader and flash again.");

            var dir = BackupDirForSerial(CurrentDeviceSerial);
            Directory.CreateDirectory(dir);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var slot = (_currentActiveSlot ?? string.Empty).Trim().TrimStart('_').ToLowerInvariant();
            var hasSlot = slot == "a" || slot == "b";
            var saved = new List<string>();
            var skipped = new List<string>();

            foreach (var partition in BootChainBackupPartitions)
            {
                if (ct.IsCancellationRequested)
                    return FlashResult.Fail("The backup before the wipe was cancelled — nothing was erased.");

                var target = hasSlot ? partition + "_" + slot : partition;
                var file = Path.Combine(dir, stamp + "-" + target + ".img");
                try { if (File.Exists(file)) File.Delete(file); } catch { }

                var output = await RunFastbootAsync("fetch " + target + " \"" + file + "\"",
                    TimeSpan.FromMinutes(5));
                if (File.Exists(file) && new FileInfo(file).Length > 0 && !FastbootFailed(output))
                {
                    File.WriteAllText(BackupHashPath(file), ComputeSha256(file));
                    saved.Add(target);
                    Log("[Backup] " + target + " saved before the wipe (" +
                        (new FileInfo(file).Length / 1024) + " KB).");
                }
                else
                {
                    try { if (File.Exists(file)) File.Delete(file); } catch { }
                    skipped.Add(target);
                    Log("[Backup] " + target + " could not be saved" +
                        (FetchUnsupported(output) ? " — this bootloader has no 'fetch'." : "."));
                }
            }

            if (saved.Count == 0)
                return FlashResult.Fail(
                    "No boot-chain partition could be saved, so the wipe did not run.",
                    "This bootloader refused 'fastboot fetch'. Save a backup another way, or turn the " +
                    "backup before a clean flash off in SETTINGS to continue.");

            var message = "Boot chain saved before the wipe: " + string.Join(", ", saved) +
                          " (" + dir + ").";
            if (skipped.Count > 0) message += " Not saved: " + string.Join(", ", skipped) + ".";
            NoteSessionBackup("Before-wipe boot chain: " + string.Join(", ", saved));
            return FlashResult.Ok(message);
        }

        // --- CRITICAL PARTITION BACKUP (v1.2) ---
        // persist/modem/modemst*/fsc/fsg/dsp/bluetooth hold sensor
        // calibration, radio settings and device identity data. NOTHING
        // in normal ROM flashing rewrites them — but a bad repair, a wrong
        // 'modem' image or an over-curious wipe can. These are the files
        // with no download source: lose them and the device keeps booting
        // but may lose its fingerprint sensor, Wi-Fi/BT MACs or modem.
        // Read-only operation (fastboot fetch) — the phone is not modified.
        private static string[] CriticalBackupPartitions => new[]
            { "persist", "persistbak", "modem", "modemst1", "modemst2", "fsc", "fsg", "dsp", "bluetooth" };

        private string _criticalBackupStamp = string.Empty;
        public string CriticalBackupStampDisplay =>
            string.IsNullOrEmpty(_criticalBackupStamp) ? null : _criticalBackupStamp;

        private void ScanCriticalBackup()
        {
            _criticalBackupStamp = string.Empty;
            try
            {
                var dir = BackupDirForSerial(CurrentDeviceSerial);
                if (!Directory.Exists(dir)) return;
                string latest = null;
                foreach (var f in Directory.GetFiles(dir, "*-critical-*.img"))
                {
                    var name = System.IO.Path.GetFileNameWithoutExtension(f) ?? "";
                    var idx = name.IndexOf("-critical-", StringComparison.Ordinal);
                    if (idx < 0) continue;
                    var stamp = name.Substring(idx + 10);
                    if (latest == null || string.CompareOrdinal(stamp, latest) > 0)
                        latest = stamp;
                }
                if (latest != null)
                    _criticalBackupStamp = latest.Insert(4, "/").Insert(7, "/");
            }
            catch (Exception ex)
            {
                _logger.Debug("Critical backup scan failed: {Message}", ex.Message);
            }
        }

        public bool CriticalBackupEnabled => !IsFlashing && DeviceConnected &&
            _currentLockStatus == "Unlocked";
        public string CriticalBackupReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (!DeviceConnected) return "No device connected";
                if (_currentLockStatus != "Unlocked") return "Bootloader must be unlocked";
                return "Read-only: reboots to the bootloader, then copies persist/modem/modemst1+2/fsc/fsg/dsp/bluetooth to the PC — the files with no download source if sensor or radio data is ever lost";
            }
        }

        // Session knowledge: this bootloader answered a fetch with "Device does
        // not support fetch command". Remembered so the next BACKUP CRITICAL
        // press refuses BEFORE rebooting the phone and re-asking nine times.
        // Persisted per-device in Settings — a per-run field forgot the answer
        // whenever the flash session refreshed the VM state, so the phone was
        // rebooted and asked nine futile times again the same evening.
        private bool _fastbootFetchUnsupported;

        /// <summary>Bootloaders that already refused 'fastboot fetch',
        /// keyed by serial — loaded once, saved on every new refusal.</summary>
        private System.Collections.Generic.HashSet<string> _fetchRefusingDevices;

        private void LoadFetchRefusals()
        {
            try
            {
                var saved = Properties.Settings.Default.FetchRefusingSerials;
                _fetchRefusingDevices = new System.Collections.Generic.HashSet<string>(
                    (saved ?? "").Split(new[] { ';' }, System.StringSplitOptions.RemoveEmptyEntries));
            }
            catch { _fetchRefusingDevices = new System.Collections.Generic.HashSet<string>(); }
        }

        private void RememberFetchRefusal(string serial)
        {
            if (string.IsNullOrWhiteSpace(serial)) return;
            if (_fetchRefusingDevices == null) LoadFetchRefusals();
            if (_fetchRefusingDevices.Add(serial))
            {
                try
                {
                    Properties.Settings.Default.FetchRefusingSerials = string.Join(";", _fetchRefusingDevices);
                    Properties.Settings.Default.Save();
                }
                catch (Exception ex) { _logger.Debug("Fetch-refusal save failed: {Message}", ex.Message); }
            }
            _fastbootFetchUnsupported = true;
        }

        private bool DeviceRefusedFetch =>
            _fastbootFetchUnsupported ||
            (!string.IsNullOrWhiteSpace(CurrentDeviceSerial) && _fetchRefusingDevices != null &&
             _fetchRefusingDevices.Contains(CurrentDeviceSerial));

        public async System.Threading.Tasks.Task BackupCriticalPartitionsAsync()
        {
            if (IsFlashing || !CriticalBackupEnabled) return;
            if (DeviceRefusedFetch)
            {
                Log("[Backup] This bootloader has already refused 'fastboot fetch' — the critical partitions " +
                    "cannot be pulled over fastboot. Refusing before any reboot; nothing was changed.");
                ShowToast("Error", "Backup not possible on this device",
                    "This bootloader does not support 'fastboot fetch'. The modem/dsp/bluetooth images ship inside " +
                    "the ROM package you can flash; with root they can also be read from the running phone.");
                return;
            }
            var wasAdb = !IsFastbootMode;   // we move the phone ourselves — put it back afterwards
            SetBusyOverlayTitle("BACKING UP CRITICAL PARTITIONS");
            IsFlashing = true;
            StartFlashStopwatch();
            try
            {
                if (!IsFastbootMode && !await EnsureFastbootAsync())
                {
                    ShowToast("Error", "No fastboot device", "Could not reach the bootloader — check the LOGS tab.");
                    return;
                }
                var dir = BackupDirForSerial(CurrentDeviceSerial);
                Directory.CreateDirectory(dir);
                var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                var ok = new List<string>();
                foreach (var part in CriticalBackupPartitions)
                {
                    var file = System.IO.Path.Combine(dir, part + "-critical-" + stamp + ".img");
                    Log("[Backup] Fetching " + part + " -> " + System.IO.Path.GetFileName(file) + " ...");
                    var output = await RunFastbootAsync(
                        "fetch " + part + " \"" + file + "\"",
                        TimeSpan.FromMinutes(8));
                    if (output != null && output.IndexOf("does not support fetch", StringComparison.OrdinalIgnoreCase) >= 0)
                        RememberFetchRefusal(CurrentDeviceSerial);
                    var exists = File.Exists(file) && new FileInfo(file).Length > 512;
                    if (exists)
                    {
                        ok.Add(part);
                        RecordBackupHash(file);
                        Log("[✓] " + part + " backed up (" + (new FileInfo(file).Length / 1024) + " KB).");
                    }
                    else
                    {
                        try { if (File.Exists(file)) File.Delete(file); } catch (Exception ex) { _logger.Debug("Backup temp file cleanup failed: {Message}", ex.Message); }
                        Log("[Backup] " + part + " not fetchable on this device — skipped (" +
                            (output ?? "no output").Trim() + ").");
                    }
                }
                // The backup moved the phone to the bootloader itself — bring
                // it back to the system instead of leaving it there.
                if (wasAdb && IsFastbootMode)
                {
                    Log("[Backup] Done — rebooting the phone back to the system...");
                    var rebootBack = await _flashService.RebootAsync(CurrentDeviceSerial, "system", AbortToken);
                    if (!rebootBack.Success)
                        Log("[WARNING] Reboot to system failed (" + rebootBack.Message + ") — use REBOOT TO SYSTEM when ready.");
                }

                ScanCriticalBackup();
                OnPropertyChanged(nameof(CriticalBackupStampDisplay));
                RefreshBackupInventory();
                if (ok.Count > 0)
                {
                    // A set without persist/modemst is not the insurance the
                    // card claims. Say what is missing instead of "complete".
                    var required = new[] { "persist", "modemst1", "modemst2" };
                    var missing = required
                        .Where(r => !ok.Contains(r, StringComparer.OrdinalIgnoreCase))
                        .ToList();
                    Log("[✓] Critical backup finished: " + string.Join(", ", ok) +
                        " — under " + dir + ". Keep this folder safe: these files have no download source." +
                        (missing.Count > 0 ? " MISSING: " + string.Join(", ", missing) + "." : ""));
                    NoteSessionBackup("PC critical backup: " + string.Join(", ", ok));
                    ShowToast(missing.Count == 0 ? "Success" : "Warning",
                        missing.Count == 0 ? "Critical partitions backed up" : "Critical backup is incomplete",
                        ok.Count + " partition(s) saved. " +
                        (missing.Count == 0 ? "All identity-critical partitions are saved."
                            : "Missing: " + string.Join(", ", missing) + " — the phone did not provide them."));
                }
                else
                {
                    Log("[ERROR] None of the critical partitions could be fetched — this bootloader does not " +
                        "support the fastboot 'fetch' command, so it cannot hand these partitions to the PC. " +
                        "The modem, dsp and bluetooth images ship inside the ROM package itself (extract them from " +
                        "the payload); with root, a running system can read any block device directly. " +
                        "Nothing was changed on the phone.");
                    ShowToast("Error", "Backup not possible on this device",
                        "This bootloader does not support 'fastboot fetch'. The modem/dsp/bluetooth images ship " +
                        "inside the ROM package; with root they can also be read from the running phone.");
                }
            }
            finally
            {
                IsFlashing = false;
                StopFlashStopwatch();
                RefreshButtonStates();
            }
        }

        // --- GET MANAGER APP (v1.2 root flow) ---
        // A patched image roots the phone, but root is useless without the
        // manager APK — and the user usually does not know whether it is
        // already installed (KernelSU Next lets the package be renamed, so
        // "open the app" is not always an answer). This checks the phone for
        // a known manager, and when none is found downloads the official
        // APK from the manager's GitHub releases and installs it via adb.
        // Works standalone too: with no patched image staged the app checks
        // the phone for any known manager and, on the user's explicit pick,
        // installs the official APK — the manager must exist BEFORE a patched
        // image can be made.
        public bool ManagerAppActionVisible =>
            !string.IsNullOrEmpty(AdditionalRootImageText);

        public bool ManagerAppActionEnabled => !IsFlashing && DeviceConnected && IsModeAdb &&
            _currentPhoneMode != DeviceMode.Unauthorized;

        public string ManagerAppActionReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (!DeviceConnected) return "Needs the phone connected over adb";
                if (_currentPhoneMode == DeviceMode.Unauthorized)
                    return "Accept the USB debugging prompt on the phone first";
                if (!IsModeAdb) return "Needs the phone in adb (system) mode";
                var app = ManagerApps.ForImageName(System.IO.Path.GetFileName(_recoveryFilePath ?? ""));
                if (app != null)
                    return "Checks whether " + app.Name + "'s app is already on the phone; if not, downloads the " +
                        "official APK from its GitHub releases and installs it (adb install)";
                return "Checks whether a root manager app is on the phone; if not, asks which one to install " +
                    "and fetches its official APK (adb install)";
            }
        }

        /// <summary>The manager whose patched image is staged, or null.</summary>
        public string StagedManagerName =>
            ManagerApps.ForImageName(System.IO.Path.GetFileName(_recoveryFilePath ?? ""))?.Name;

        /// <summary>Resolves the manager to act on from the staged image, or null
        /// when the user should choose (no staged hint).</summary>
        public string ResolveManagerAppName() => StagedManagerName;

        public async System.Threading.Tasks.Task GetManagerAppAsync(string managerOverride = null)
        {
            if (IsFlashing) return;
            var app = managerOverride != null
                ? ManagerApps.ByName(managerOverride)
                : ManagerApps.ForImageName(System.IO.Path.GetFileName(_recoveryFilePath ?? ""));
            if (app == null)
            {
                ShowToast("Info", "Unknown manager",
                    "This patched image's manager is not one the app can fetch — install its APK manually.");
                return;
            }
            if (!DeviceConnected || _currentPhoneMode == DeviceMode.Unauthorized || !IsModeAdb)
            {
                ShowToast("Info", "Phone not ready",
                    "Connect the phone over adb and accept the debugging prompt, then try again.");
                return;
            }

            var adb = ToolPathResolver.GetToolPath("adb");
            Log("[Root] Looking for a " + app.Name + " app on the phone (one full package scan)...");
            var dump = await GetCombinedToolOutputAsync(adb,
                "-s \"" + CurrentDeviceSerial + "\" shell dumpsys package",
                TimeSpan.FromSeconds(60), AbortToken);
            var hit = ManagerApps.FindManagerInDumpsys(app, dump, RememberedManagerPackage(app.Name));
            var isUpdate = false;
            if (hit != null)
            {
                RememberManagerPackage(app.Name, hit.Package);
                var latestTag = await ManagerApps.FetchLatestTagAsync(app, AbortToken);
                var installedN = ManagerApps.NormalizeVersion(hit.VersionName);
                var latestN = ManagerApps.NormalizeVersion(latestTag);
                // Per numeric component: 3.4 and 3.4.0 are the same release.
                if (hit.Spoofed && installedN.Length > 0 && latestN.Length > 0 &&
                    !ManagerApps.SameVersion(hit.VersionName, latestTag))
                {
                    // A newer spoofed build uses a DIFFERENT random package
                    // name — install -r would pile up a second app. Swap it.
                    Log("[Root] The spoofed " + app.Name + " on the phone is v" + installedN +
                        " — the latest release is v" + latestN + ". Replacing it (the manager's own settings reset)...");
                    await GetCombinedToolOutputAsync(adb,
                        "-s \"" + CurrentDeviceSerial + "\" uninstall " + hit.Package,
                        TimeSpan.FromSeconds(30), AbortToken);
                }
                else if (installedN.Length == 0 || latestN.Length == 0 || installedN == latestN)
                {
                    Log("[✓] " + app.Name + " app found on the phone: " + hit.Package +
                        (installedN.Length > 0 ? " (v" + installedN + ")" : "") + " — up to date.");
                    ShowToast("Success", "Manager already installed",
                        hit.Package + " is on the phone — open it and confirm root shows as installed. " +
                        "If root is NOT active, use VERIFY ROOT and re-flash the patched image.");
                    return;
                }
                else
                {
                    Log("[Root] " + app.Name + " on the phone is v" + installedN + " — the latest release is v" +
                        latestN + ". Updating it (adb install -r)...");
                    isUpdate = true;
                }
            }
            else
            {
                Log("[Root] No " + app.Name + " app on the phone — fetching the official APK...");
            }

            var apkUrl = await ManagerApps.FetchLatestApkUrlAsync(app, AbortToken);
            if (string.IsNullOrEmpty(apkUrl))
            {
                Log("[Root] Could not find an APK in " + app.Name + "'s latest GitHub release — the page is " + app.ReleasesPage);
                ShowToast("Info", "No APK found",
                    "The latest release lists no APK — grab it from " + app.ReleasesPage);
                return;
            }

            var downloadsDir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "SRFlasher", "Downloads");
            Directory.CreateDirectory(downloadsDir);
            var apkPath = System.IO.Path.Combine(downloadsDir,
                app.Name + "-manager-latest.apk");
            Log("[Root] Downloading " + System.IO.Path.GetFileName(apkUrl) + " ...");
            var ok = await Services.UpdateChecker.DownloadFileAsync(apkUrl, apkPath,
                AbortToken);
            if (!ok)
            {
                Log("[ERROR] Manager APK download failed — the releases page has it: " + app.ReleasesPage);
                ShowToast("Error", "Download failed", "The APK download did not complete — grab it from " + app.ReleasesPage);
                return;
            }
            Log("[✓] APK downloaded to " + apkPath);

            Log("[Root] Installing on the phone (adb install)...");
            var install = await GetCombinedToolOutputAsync(adb,
                "-s \"" + CurrentDeviceSerial + "\" install -r \"" + apkPath + "\"",
                TimeSpan.FromMinutes(4), AbortToken);
            var installOut = (install ?? "").Trim();
            if (installOut.IndexOf("Success", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                // Re-scan: a spoofed build landed under a NEW random package
                // name — the versionName's "spoofed" marker identifies it.
                var afterDump = await GetCombinedToolOutputAsync(adb,
                    "-s \"" + CurrentDeviceSerial + "\" shell dumpsys package",
                    TimeSpan.FromSeconds(60), AbortToken);
                var afterHit = ManagerApps.FindManagerInDumpsys(app, afterDump, RememberedManagerPackage(app.Name));
                if (afterHit != null) RememberManagerPackage(app.Name, afterHit.Package);
                Log(isUpdate
                    ? "[✓] " + app.Name + " app updated on the phone." + (afterHit != null ? " Package: " + afterHit.Package : "")
                    : "[✓] " + app.Name + " app installed on the phone." + (afterHit != null ? " Package: " + afterHit.Package : ""));
                ShowToast("Success", isUpdate ? "Manager updated" : "Manager installed",
                    "Open " + app.Name + " on the phone — it detects the patched image's root and offers " +
                    "to finish setup. If it complains about a version mismatch, the patched image was " +
                    "made by a different manager version.");
            }
            else
            {
                Log("[ERROR] adb install failed: " + installOut);
                Log("    Common cause: a SPOOFED or renamed manager is already installed under a different " +
                    "package name — uninstall that one on the phone first, or just open the app you already have.");
                ShowToast("Error", "Install failed",
                    "adb install reported a problem — details in the LOGS tab.");
            }
        }

        // --- WIRELESS DEBUGGING (pair + connect) ---
        // adb 11+ needs two steps: 'adb pair' with the address + 6-digit code
        // from the phone's pairing screen, then 'adb connect' to the stable
        // debug port. Addresses and the code are validated in the dialog;
        // this method just runs the two commands and reports honestly.
        public bool WirelessPairingEnabled => !IsFlashing;

        public async System.Threading.Tasks.Task PairWirelessAsync(string pairAddress, string pairCode, string connectAddress)
        {
            if (IsFlashing) return;
            var adb = ToolPathResolver.GetToolPath("adb");
            Log("[Wi-Fi] Pairing with " + pairAddress + " ...");
            var pairOut = (await GetCombinedToolOutputAsync(adb,
                "pair \"" + pairAddress + "\" \"" + pairCode + "\"",
                TimeSpan.FromSeconds(20), AbortToken) ?? "").Trim();
            if (pairOut.IndexOf("Successfully paired", StringComparison.OrdinalIgnoreCase) < 0 &&
                pairOut.IndexOf("paired with", StringComparison.OrdinalIgnoreCase) < 0)
            {
                Log("[ERROR] Pairing failed: " + pairOut);
                Log("    The pairing screen on the phone CLOSES the code every time — reopen 'Pair device with pairing code' and enter the fresh values.");
                ShowToast("Error", "Pairing failed",
                    "adb pair did not succeed — the pairing code expires fast. Reopen the pairing screen on the phone and try again.");
                return;
            }
            Log("[✓] Paired with the phone.");

            Log("[Wi-Fi] Connecting to " + connectAddress + " ...");
            var connectOut = (await GetCombinedToolOutputAsync(adb,
                "connect \"" + connectAddress + "\"",
                TimeSpan.FromSeconds(20), AbortToken) ?? "").Trim();
            var connected = connectOut.IndexOf("connected to", StringComparison.OrdinalIgnoreCase) >= 0 &&
                            connectOut.IndexOf("cannot connect", StringComparison.OrdinalIgnoreCase) < 0;
            if (connected)
            {
                Log("[✓] " + connectOut);
                Log("[Wi-Fi] The phone is now connected over Wi-Fi — it appears on the DEVICE tab within a few seconds. The PC and the phone must stay on the same network.");
                ShowToast("Success", "Connected over Wi-Fi",
                    "The phone is connected over Wi-Fi. Wireless debugging must stay on in Developer options.");
            }
            else
            {
                Log("[ERROR] adb connect failed: " + connectOut);
                Log("    Pairing succeeded, so this is usually the wrong connect PORT — the phone's Wireless debugging screen shows the current one.");
                ShowToast("Error", "Connect failed",
                    "Paired, but the connect step failed — check the connect IP:PORT on the phone's Wireless debugging screen and press the button again.");
            }
        }

        // --- SAVE STOCK BOOT IMAGE (v1.3 noob flow) ---
        // The one file a root manager needs that the user cannot download:
        // the phone's OWN stock init_boot (or boot on A-only devices). The
        // manager patches that file; the patched result is what the app
        // flashes. Without this button a noob has no idea where the stock
        // image comes from.
        // The stock image comes from the ROM zip's payload first — that works
        // in ANY mode (adb or fastboot, even idle) and touches no reboots. Only
        // the fallbacks care about mode: fastboot fetch needs the bootloader,
        // the dd readback needs adb. So the button is enabled whenever the
        // phone is connected and idle — the old fastboot-only gate was stale
        // logic from before the reorder.
        public bool SaveStockBootImageEnabled => !IsFlashing && DeviceConnected && (IsModeAdb || IsFastbootMode);

        public string SaveStockBootImageReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (!DeviceConnected) return "Needs the phone connected";
                if (!IsModeAdb && !IsFastbootMode) return "Needs the phone in adb or fastboot mode";
                return IsAbDevice
                    ? "Saves the phone's stock init_boot image to the PC — from the ROM zip's payload when one is staged, otherwise over fastboot. Copy it to the phone, patch it in the manager app"
                    : "Saves the phone's stock boot image to the PC — from the ROM zip's payload when one is staged, otherwise over fastboot. Copy it to the phone, patch it in the manager app";
            }
        }

        /// <summary>The boot-chain partition the manager must patch: init_boot on
        /// A/B devices (kernel-less ramdisk), boot on A-only. Testable.</summary>
        public static string StockPatchPartition(bool isAbDevice) => isAbDevice ? "init_boot" : "boot";

        public async System.Threading.Tasks.Task SaveStockBootImageAsync()
        {
            if (IsFlashing || !SaveStockBootImageEnabled) return;
            SetBusyOverlayTitle("SAVING STOCK INIT_BOOT");
            IsFlashing = true;
            try
            {
                var savedPath = await FetchStockImageCoreAsync();
                if (savedPath != null)
                {
                    Log("[Root] NEXT STEP: copy " + System.IO.Path.GetFileName(savedPath) +
                        " to the phone's DOWNLOADS folder, open the manager app → Install → " +
                        "'Select and Patch a File', pick init_boot.img from Downloads, choose the patching " +
                        "option that matches the phone's kernel (e.g. 'Android 15 · 6.6'), then copy the " +
                        "PATCHED image it produces back to the PC and drop it on this tab — or use " +
                        "GUIDED ROOT, which does the copying for you.");
                    NoteSessionBackup("Stock " + System.IO.Path.GetFileName(savedPath) + " saved for patching");
                    ShowToast("Success", "Stock image saved",
                        System.IO.Path.GetFileName(savedPath) + " is in the PC folder — the next step is in the LOGS tab.");
                    try { System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + savedPath + "\""); } catch { }
                }
                else
                {
                    Log("[ERROR] The stock " + StockPatchPartition(IsAbDevice) + " image could not be saved — this bootloader may not " +
                        "hand partitions out over fastboot, and the phone has no usable root for a readback. The ROM zip's payload also " +
                        "contains it: extract with a payload dumper, or use the official fastboot ROM.");
                    ShowToast("Error", "Could not save the image",
                        "Both fastboot fetch and the root readback refused — the LOGS tab lists alternatives.");
                }
            }
            finally
            {
                IsFlashing = false;
                RefreshButtonStates();
            }
        }

        /// <summary>The fetch itself: ROM-zip extraction first (no phone
        /// reboots needed), then slot-aware fastboot fetch, then the root
        /// readback. Returns the saved path or null.</summary>
        private async System.Threading.Tasks.Task<string> FetchStockImageCoreAsync(bool skipRomZip = false)
        {
            var partition = StockPatchPartition(IsAbDevice);
            var dir = SavedImagesDir();
            Directory.CreateDirectory(dir);

            // Source 1: the ROM zip's payload.bin — works with no root and no
            // bootloader round-trip (some bootloaders, like this POCO's,
            // refuse 'fastboot fetch' entirely).
            var fromZip = skipRomZip ? null : ExtractStockImageFromRomZip(partition, dir);
            if (fromZip != null) return fromZip;

            // Slot-suffixed first (A/B): CurrentActiveSlot may hold "b" or
            // "_b" depending on where the value came from — normalise. Both
            // slots are tried (the active one can be stale after a flash),
            // then the bare name last for bootloaders that accept it.
            // Only worth trying when the phone is actually IN fastboot mode —
            // from adb the fetch would just report "no devices".
            var candidates = new List<string>();
            if (IsFastbootMode)
            {
                var slot = (_currentActiveSlot ?? "").Trim().TrimStart('_').ToLowerInvariant();
                if (slot == "a" || slot == "b")
                    candidates.Add(partition + "_" + slot);
                candidates.Add(partition + (slot == "a" ? "_b" : "_a"));
            }
            candidates.Add(partition);

            if (!IsFastbootMode)
                Log("[Root] The phone is in adb mode — fastboot fetch is skipped (it needs the bootloader). " +
                    "Without a usable ROM zip or root there is no source for the image.");

            string savedPath = null;
            foreach (var part in candidates)
            {
                var file = System.IO.Path.Combine(dir, part + ".img");
                Log("[Root] Saving the stock " + part + " image to the PC...");
                var output = await RunFastbootAsync("fetch " + part + " \"" + file + "\"",
                    TimeSpan.FromMinutes(8));
                if (!(File.Exists(file) && new FileInfo(file).Length > 512))
                    Log("[Root] fastboot said: " + output.Trim());
                if (File.Exists(file) && new FileInfo(file).Length > 512)
                {
                    savedPath = file;
                    Log("[✓] Stock " + part + " saved: " + file + " (" +
                        (new FileInfo(file).Length / 1024) + " KB).");
                    break;
                }
                try { if (File.Exists(file)) File.Delete(file); } catch { }
                Log("[Root] " + part + " not fetchable on this device" +
                    (part != candidates[candidates.Count - 1] ? " — trying the next name" : "") + ".");
            }

            // This bootloader refuses to hand partitions out over fastboot
            // ("Device does not support fetch command"). If the phone is
            // rooted, read the image back over adb with su instead — that is
            // also the RIGHT source when re-rooting: it is the image the
            // phone boots today.
            if (savedPath == null)
                savedPath = await DdStockReadbackAsync(partition);

            return savedPath;
        }

        /// <summary>Root fallback when the bootloader won't fetch: dd the
        /// partition to /data/local/tmp and pull it over adb. Returns the
        /// saved path or null.</summary>
        private async System.Threading.Tasks.Task<string> DdStockReadbackAsync(string partition)
        {
            var adb = ToolPathResolver.GetToolPath("adb");
            var serial = CurrentDeviceSerial;

            // Root check: no uid=0, no readback.
            var id = await GetCombinedToolOutputAsync(adb,
                "-s \"" + serial + "\" shell su -c id", TimeSpan.FromSeconds(15), AbortToken);
            if (!id.Contains("uid=0"))
            {
                Log("[Root] The bootloader won't hand out partitions (no fetch support) and the phone has no usable root, " +
                    "so the image cannot be copied off the phone. Extract " + partition +
                    ".img from the ROM zip's payload.bin with a payload dumper, or use the official fastboot ROM.");
                return null;
            }

            // Find the by-name node, preferring the booting slot.
            var slot = (_currentActiveSlot ?? "").Trim().TrimStart('_').ToLowerInvariant();
            var wanted = new List<string>();
            if (slot == "a" || slot == "b") wanted.Add(partition + "_" + slot);
            wanted.Add(partition);

            var ls = await GetCombinedToolOutputAsync(adb,
                "-s \"" + serial + "\" shell su -c 'ls /dev/block/bootdevice/by-name'",
                TimeSpan.FromSeconds(20), AbortToken);
            var listed = (ls ?? "").Split(new[] { '\r', '\n', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string node = null;
            foreach (var w in wanted)
            {
                if (listed.Any(x => x.Trim() == w)) { node = w; break; }
            }
            if (node == null)
            {
                Log("[Root] No " + partition + " partition node found under /dev/block/bootdevice/by-name — cannot read it back.");
                return null;
            }

            var tmp = "/data/local/tmp/srf_" + node + ".img";
            var file = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "SRFlasher", "SavedImages",
                string.IsNullOrWhiteSpace(serial) ? "unknown" : serial,
                node + ".img");
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file));

            Log("[Root] The bootloader refuses 'fetch' — reading " + node +
                " back with root instead (this is the image the phone boots today)...");
            var dd = await GetCombinedToolOutputAsync(adb,
                "-s \"" + serial + "\" shell su -c 'dd if=/dev/block/bootdevice/by-name/" + node +
                " of=" + tmp + "'", TimeSpan.FromMinutes(8), AbortToken);
            await GetCombinedToolOutputAsync(adb,
                "-s \"" + serial + "\" shell su -c 'chmod 644 " + tmp + "'",
                TimeSpan.FromSeconds(15), AbortToken);

            var pull = await GetCombinedToolOutputAsync(adb,
                "-s \"" + serial + "\" pull " + tmp + " \"" + file + "\"",
                TimeSpan.FromMinutes(8), AbortToken);
            await GetCombinedToolOutputAsync(adb,
                "-s \"" + serial + "\" shell rm -f " + tmp, TimeSpan.FromSeconds(15), AbortToken);

            if (File.Exists(file) && new FileInfo(file).Length > 512)
            {
                Log("[✓] Stock " + node + " saved: " + file + " (" +
                    (new FileInfo(file).Length / 1024) + " KB). This is the CURRENT (booting) image — " +
                    "the right source for re-patching. For a true first-boot stock image, use a payload dumper on the ROM zip.");
                return file;
            }
            Log("[Root] Root readback failed. fastboot said nothing useful; pull said: " + pull.Trim() + "");
            try { if (File.Exists(file)) File.Delete(file); } catch { }
            return null;
        }

        /// <summary>Pulls the partition out of the ROM zip's payload.bin —
        /// the staged ROM first, then the recent list. Returns the saved
        /// path, or null when no zip could provide it.</summary>
        private string ExtractStockImageFromRomZip(string partition, string dir)
        {
            var zips = new List<string>();
            if (!string.IsNullOrWhiteSpace(_guidedRomZip) && File.Exists(_guidedRomZip))
                zips.Add(_guidedRomZip);
            if (!string.IsNullOrWhiteSpace(SelectedFilePath) &&
                SelectedFilePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && File.Exists(SelectedFilePath))
                zips.Add(SelectedFilePath);
            try
            {
                foreach (var r in Services.RecentFilesManager.Instance.GetRecentFiles())
                    if (r.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && File.Exists(r) && !zips.Contains(r))
                        zips.Add(r);
            }
            catch { }

            foreach (var zip in zips)
            {
                try
                {
                    using (var archive = System.IO.Compression.ZipFile.OpenRead(zip))
                    {
                        var payload = PayloadExtractor.FindPayloadEntry(archive);
                        if (payload == null) continue;
                        Log("[Root] Found payload.bin inside " + System.IO.Path.GetFileName(zip) + " — extracting " + partition + " (no reboots needed)...");
                        var tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SRFlasher_payload.bin");
                        try
                        {
                            payload.ExtractToFile(tmp, true);
                            var target = System.IO.Path.Combine(dir, partition + ".img");
                            if (PayloadExtractor.TryExtract(tmp, partition, target, msg => Log("[Root] " + msg))
                                && File.Exists(target) && new FileInfo(target).Length > 512)
                            {
                                Log("[✓] " + partition + ".img came straight out of the ROM zip — the true stock image, and the right source for first-time rooting.");
                                return target;
                            }
                        }
                        finally
                        {
                            try { File.Delete(tmp); } catch { }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log("[Root] Could not read " + System.IO.Path.GetFileName(zip) + ": " + ex.Message);
                }
            }
            return null;
        }

        /// <summary>The ROM zip GUIDED ROOT / SAVE STOCK INIT_BOOT will pull
        /// the stock image from: the user-picked one first, then the staged
        /// ROM, then RECENT — only zips that actually contain a payload.bin
        /// count. Null when none qualifies.</summary>
        public string ResolveStockImageRomZip()
        {
            if (!string.IsNullOrWhiteSpace(_guidedRomZip) && File.Exists(_guidedRomZip)) return _guidedRomZip;
            if (!string.IsNullOrWhiteSpace(SelectedFilePath) && SelectedFilePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                && File.Exists(SelectedFilePath) && HasPayloadBin(SelectedFilePath)) return SelectedFilePath;
            try
            {
                foreach (var r in Services.RecentFilesManager.Instance.GetRecentFiles())
                    if (r.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && File.Exists(r) && HasPayloadBin(r))
                        return r;
            }
            catch { }
            return null;
        }

        private static bool HasPayloadBin(string zip)
        {
            try
            {
                using (var a = System.IO.Compression.ZipFile.OpenRead(zip))
                    return PayloadExtractor.FindPayloadEntry(a) != null;
            }
            catch { return false; }
        }

        /// <summary>Remembers the ROM zip the user chose for this run and
        /// adds it to RECENT so the next run finds it by itself.</summary>
        public void SetGuidedRomZip(string path)
        {
            _guidedRomZip = path;
            try { Services.RecentFilesManager.Instance.AddRecentFile(path); } catch { }
        }

        /// <summary>The learned phone package for a manager (spoofed builds
        /// randomize their package name — remembered across runs).</summary>
        private string RememberedManagerPackage(string managerName)
        {
            try
            {
                var raw = Properties.Settings.Default.ManagerPackages ?? "";
                foreach (var pair in raw.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = pair.Split(':');
                    if (kv.Length == 2 && kv[0] == managerName) return kv[1];
                }
            }
            catch { }
            return null;
        }

        private void RememberManagerPackage(string managerName, string pkg)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(managerName) || string.IsNullOrWhiteSpace(pkg)) return;
                var raw = Properties.Settings.Default.ManagerPackages ?? "";
                var pairs = new System.Collections.Generic.List<string>(
                    raw.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries));
                var changed = RememberedManagerPackage(managerName) != pkg;
                pairs.RemoveAll(p => p.StartsWith(managerName + ":", StringComparison.Ordinal));
                pairs.Add(managerName + ":" + pkg);
                Properties.Settings.Default.ManagerPackages = string.Join(";", pairs);
                Properties.Settings.Default.Save();
                if (changed)
                    Log("[Root] Remembering " + managerName + "'s package on this phone: " + pkg);
            }
            catch { }
        }

        /// <summary>One-line summary for patching instructions —
        /// "Android 15 · kernel 6.6.35" (empty when the phone won't say).</summary>
        public async System.Threading.Tasks.Task<string> GetKernelSummaryAsync()
        {
            try
            {
                var adb = ToolPathResolver.GetToolPath("adb");
                var outp = await GetCombinedToolOutputAsync(adb,
                    "-s \"" + CurrentDeviceSerial + "\" shell uname -r",
                    TimeSpan.FromSeconds(15), AbortToken);
                var raw = (outp ?? "").Trim()
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault() ?? "";
                if (raw.Length == 0) return "";
                var dash = raw.IndexOf('-');
                var kern = dash > 0 ? raw.Substring(0, dash) : raw;
                var android = "";
                try { android = DeviceAndroidDisplay == "—" ? "" : DeviceAndroidDisplay; } catch { }
                return (android.Length > 0 ? android + " · " : "") + "kernel " + kern;
            }
            catch { return ""; }
        }

        /// <summary>Parses "versionName=…" from a dumpsys package output.</summary>
        private static string ParseVersionName(string dumpsysOutput)
        {
            foreach (var rawLine in (dumpsysOutput ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                var at = line.IndexOf("versionName=", StringComparison.Ordinal);
                if (at < 0) continue;
                var value = line.Substring(at + "versionName=".Length).Trim();
                var space = value.IndexOf(' ');
                return space > 0 ? value.Substring(0, space) : value;
            }
            return "";
        }

        /// <summary>The saved stock patching image for THIS device, or null.</summary>
        public string SavedStockImagePath()
        {
            var serial = string.IsNullOrWhiteSpace(CurrentDeviceSerial) ? "unknown" : CurrentDeviceSerial;
            var partition = StockPatchPartition(IsAbDevice);
            var dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "SRFlasher", "SavedImages", serial);
            foreach (var part in StockImageCandidates(partition))
            {
                var file = System.IO.Path.Combine(dir, part + ".img");
                if (File.Exists(file) && new FileInfo(file).Length > 512)
                    return file;
            }
            return null;
        }

        /// <summary>The per-device folder for saved stock images.</summary>
        private string SavedImagesDir()
        {
            return System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "SRFlasher", "SavedImages",
                string.IsNullOrWhiteSpace(CurrentDeviceSerial) ? "unknown" : CurrentDeviceSerial);
        }

        /// <summary>Slot-aware image file names, most likely first:
        /// init_boot_b, init_boot_a, init_boot on A/B — plain name on A-only.
        /// (The slot may arrive as "b" or "_b" depending on the source.)</summary>
        private string[] StockImageCandidates(string partition)
        {
            if (!IsAbDevice) return new[] { partition };
            var slot = (_currentActiveSlot ?? "").Trim().TrimStart('_').ToLowerInvariant();
            if (slot == "a" || slot == "b")
                return new[] { partition + "_" + slot, partition + (slot == "a" ? "_b" : "_a"), partition };
            return new[] { partition + "_a", partition + "_b", partition };
        }

        // --- GUIDED ROOT (v1.3) ---
        // The whole rooting loop with the app driving: stock image saved
        // (auto-fetched through the bootloader if needed), manager APK
        // installed and OPENED on the phone, stock image PUSHED to the
        // phone's Download folder, the user patches it in the manager (the
        // only manual step), the patched image is PULLED back, staged and
        // flashed, and the phone reboots to system. The code-behind owns the
        // dialogs; these are the phone-side primitives.
        // ==================== REMOVE ROOT (back to stock) ====================
        // The mirrored loop of GUIDED ROOT: the user picks the ROM zip that is
        // CURRENTLY installed, and the app pulls the stock boot + init_boot
        // images straight out of its payload and writes them back over the
        // patched ones — root gone, no data touched, no re-flash.

        public bool UnrootEnabled => !IsFlashing && DeviceConnected && IsModeAdb &&
            _currentPhoneMode != DeviceMode.Unauthorized && _currentLockStatus == "Unlocked";

        public string UnrootReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (!DeviceConnected) return "Needs the phone connected over adb";
                if (_currentPhoneMode == DeviceMode.Unauthorized)
                    return "Accept the USB debugging prompt on the phone first";
                if (!IsModeAdb) return "Needs the phone booted into the system (adb mode)";
                if (_currentLockStatus != "Unlocked")
                    return "Needs an unlocked bootloader to rewrite the boot images";
                return "Rewrites the stock boot + init_boot images from your installed ROM's zip, " +
                    "removing the manager's patch — data is NOT touched; the phone reboots twice";
            }
        }

        public async System.Threading.Tasks.Task UnrootAsync()
        {
            if (IsFlashing || !UnrootEnabled) return;

            var zip = ResolveStockImageRomZip();
            if (zip == null)
            {
                Log("[Unroot] No ROM zip with a payload.bin is available — pick the zip of the ROM " +
                    "CURRENTLY installed on the phone first.");
                ShowToast("Error", "Rom zip needed", "The stock images are taken from the installed ROM's zip — choose it first.");
                return;
            }

            SetBusyOverlayTitle("REMOVING ROOT");
            IsFlashing = true;
            StartFlashStopwatch();
            var wroteAny = false;
            try
            {
                var dir = SavedImagesDir();
                Directory.CreateDirectory(dir);

                // Extract the STOCK boot chain from the chosen zip — the same
                // images GUIDED ROOT saved before patching. No phone reboots
                // needed for this part.
                var images = new List<string>();
                foreach (var part in new[] { "boot", "init_boot" })
                {
                    var img = ExtractStockImageFromRomZip(part, dir);
                    if (img != null && File.Exists(img) && new FileInfo(img).Length > 512) images.Add(img);
                }
                if (images.Count == 0)
                {
                    Log("[ERROR] The ROM zip's payload yielded no boot images — unroot stopped before touching the phone.");
                    ShowToast("Error", "Could not extract stock images", "The payload had no usable boot/init_boot — nothing was written.");
                    return;
                }

                Log("[Unroot] " + System.IO.Path.GetFileName(zip) + " → stock " +
                    string.Join(" + ", images.Select(System.IO.Path.GetFileName)) + " extracted.");

                // Reach the bootloader (one-press chain, like every flash).
                if (!IsFastbootMode && !await EnsureFastbootAsync())
                {
                    Log("[ERROR] The bootloader was not reachable — unroot stopped, nothing was written.");
                    ShowToast("Error", "No fastboot device", "Could not reach the bootloader — nothing was written.");
                    return;
                }

                // Write the stock images over the patched ones. BOTH slots:
                // the manager's patch may sit on either, and a future OTA slot
                // flip must not resurrect root silently. Data is not touched.
                var slotNote = new List<string>();
                foreach (var img in images)
                {
                    var part = System.IO.Path.GetFileNameWithoutExtension(img);
                    if (!(part.Equals("boot", StringComparison.OrdinalIgnoreCase) ||
                          part.Equals("init_boot", StringComparison.OrdinalIgnoreCase)))
                        continue;
                    Log("[Unroot] Writing stock " + part + " to both slots...");
                    foreach (var slot in new[] { "a", "b" })
                    {
                        var res = await _flashService.FlashPartitionAsync(
                            CurrentDeviceSerial, part, img, slot, _cts?.Token ?? CancellationToken.None);
                        if (res.Success) slotNote.Add(part + "_" + slot);
                        else
                        {
                            Log("[ERROR] Writing " + part + " to slot " + slot.ToUpperInvariant() + " failed: " + res.Message);
                            ShowToast("Error", "Unroot failed",
                                "The stock " + part + " could not be written — the LOGS tab has the details. " +
                                "Partitions already written remain stock.");
                            return;
                        }
                    }
                }
                wroteAny = slotNote.Count > 0;
                if (!wroteAny) return;

                Log("[Unroot] ✓ Stock boot chain restored: " + string.Join(", ", slotNote) +
                    " — the manager's patch is gone.");

                // Bring the phone back to the system.
                if (IsFastbootMode)
                {
                    Log("[Unroot] Rebooting to the system...");
                    var rb = await _flashService.RebootAsync(CurrentDeviceSerial, "system", _cts?.Token ?? CancellationToken.None);
                    if (!rb.Success)
                        Log("[WARNING] Reboot to system failed (" + rb.Message + ") — use REBOOT TO SYSTEM when ready.");
                }

                NoteSessionBackup("Root removed — stock boot chain restored from " + System.IO.Path.GetFileName(zip));
                ShowToast("Success", "Root removed",
                    "The stock boot images replaced the manager's patch. After the phone boots, " +
                    "press VERIFY ROOT to confirm you are back to stock.");
                Log("[Unroot] After the phone boots, press VERIFY ROOT to confirm root is gone. " +
                    "The manager app REMAINS installed on the phone (uninstall it like any app) — " +
                    "without the patched boot image it no longer has superuser rights.");
            }
            finally
            {
                IsFlashing = false;
                RefreshButtonStates();
            }
        }

        public bool GuidedRootEnabled => !IsFlashing && DeviceConnected && IsModeAdb &&
            _currentPhoneMode != DeviceMode.Unauthorized;

        public string GuidedRootReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (!DeviceConnected) return "Needs the phone connected over adb";
                if (_currentPhoneMode == DeviceMode.Unauthorized)
                    return "Accept the USB debugging prompt on the phone first";
                if (!IsModeAdb) return "Needs the phone booted into the system (adb mode)";
                return "Drives the whole rooting loop: saves the stock image, installs and opens " +
                    "the manager, pushes the image to the phone, pulls the patched result back " +
                    "and flashes it — you only do the patching on the phone";
            }
        }

        /// <summary>Preflight: adb + system mode, unlocked bootloader, and a
        /// saved stock image — auto-fetched through the bootloader when
        /// missing. Returns false with the reason logged/toasted.</summary>
        public async System.Threading.Tasks.Task<bool> GuidedRootPreflightAsync()
        {
            if (IsFlashing) return false;
            if (!DeviceConnected || !IsModeAdb || _currentPhoneMode == DeviceMode.Unauthorized)
            {
                ShowToast("Info", "Phone not ready",
                    "Connect the phone over adb, boot it into the system and accept the debugging prompt.");
                return false;
            }
            if (_currentLockStatus == "Locked")
            {
                ShowToast("Error", "Bootloader is locked",
                    "Rooting needs an unlocked bootloader — the DEVICE tab shows the lock state.");
                return false;
            }
            return true;
        }

        /// <summary>Makes sure a stock patching image is on the PC: saved copy
        /// → ROM zip extraction → bootloader fetch → root readback. Runs AFTER
        /// the manager step so the phone is ready to patch as soon as the
        /// image lands. Returns false (with toast + log) when nothing worked.</summary>
        public async System.Threading.Tasks.Task<bool> GuidedRootAcquireImageAsync()
        {
            var existing = SavedStockImagePath();
            if (existing != null)
            {
                Log("[Root] Stock image already saved: " + existing);
                return true;
            }

            // Source 1: the ROM zip's payload — no root needed, no reboots.
            // Tried BEFORE any bootloader round-trip.
            var partition = StockPatchPartition(IsAbDevice);
            var dir = SavedImagesDir();
            var fromZip = ExtractStockImageFromRomZip(partition, dir);
            if (fromZip != null) return true;

            // Sources 2+3: reboot to the bootloader for fastboot fetch, then
            // a root readback — only when the zip could not provide it.
            Log("[Root] No saved stock image yet and no ROM zip provided one — rebooting to the bootloader to try fastboot fetch...");
            var rb = await _flashService.RebootToBootloaderAsync(CurrentDeviceSerial, AbortToken);
            if (!rb.Success)
            {
                Log("[ERROR] Reboot to bootloader failed: " + rb.Message);
                ShowToast("Error", "Reboot failed", rb.Message);
                return false;
            }
            var inFastboot = false;
            var misses = 0;
            for (var i = 0; i < 20 && !inFastboot; i++)
            {
                await System.Threading.Tasks.Task.Delay(1500, AbortToken);
                inFastboot = await _flashService.IsDeviceInFastbootAsync(CurrentDeviceSerial, AbortToken);
                // C2: a phone that vanished (cable pull, driver crash) must
                // fail fast with a reason instead of looping to the cap.
                if (!inFastboot)
                {
                    var m = await _flashService.DetectModeAsync(CurrentDeviceSerial, AbortToken);
                    misses = m == "Disconnected" ? misses + 1 : 0;
                    if (misses >= 3)
                    {
                        ShowToast("Error", "The phone disconnected",
                            "It left adb and fastboot during the wait — reconnect it and press GUIDED ROOT again. The stock image may already be saved.");
                        return false;
                    }
                }
            }
            if (!inFastboot)
            {
                ShowToast("Error", "Bootloader not reached",
                    "The phone did not reach fastboot within 30 seconds — save the stock image manually (SAVE STOCK INIT_BOOT) and try again.");
                return false;
            }
            string saved;
            IsFlashing = true;
            try { saved = await FetchStockImageCoreAsync(skipRomZip: true); }
            finally { IsFlashing = false; RefreshButtonStates(); }
            if (saved == null)
            {
                // We moved the phone into the bootloader for the fetch —
                // don't strand it there when the fetch fails.
                Log("[Root] Bringing the phone back to the system — nothing was changed.");
                var back = await _flashService.RebootAsync(CurrentDeviceSerial, "system", AbortToken);
                if (!back.Success)
                    Log("[WARNING] The reboot back failed (" + back.Message + ") — use REBOOT TO SYSTEM when ready.");
                ShowToast("Error", "Could not save the stock image",
                    "fastboot refused to fetch " + StockPatchPartition(IsAbDevice) +
                    " — the LOGS tab shows exactly what it said, plus alternatives.");
                return false;
            }
            Log("[Root] Stock image saved — rebooting back to the system...");
            await _flashService.RebootAsync(CurrentDeviceSerial, "system", _cts?.Token ?? CancellationToken.None);
            var backInAdb = false;
            var bootMisses = 0;
            for (var i = 0; i < 40 && !backInAdb; i++)
            {
                await System.Threading.Tasks.Task.Delay(3000, AbortToken);
                var mode = await _flashService.DetectModeAsync(CurrentDeviceSerial, AbortToken);
                backInAdb = mode == "AdbSystem";
                if (!backInAdb)
                {
                    bootMisses = mode == "Disconnected" ? bootMisses + 1 : 0;
                    if (bootMisses >= 5)
                    {
                        ShowToast("Error", "The phone disconnected",
                            "It did not come back to adb — the stock image IS saved on the PC; reconnect and press GUIDED ROOT again.");
                        return false;
                    }
                }
            }
            if (!backInAdb)
            {
                ShowToast("Info", "Waiting for the phone",
                    "The stock image is saved on the PC. The phone is still booting — try GUIDED ROOT again once it's up.");
                return false;
            }
            Log("[✓] Phone is back in the system — continuing.");
            return true;
        }

        /// <summary>Opens the manager app on the phone (monkey launch intent
        /// — no activity name needed). Returns the package launched, or null.</summary>
        public async System.Threading.Tasks.Task<string> OpenManagerOnPhoneAsync(string managerName)
        {
            var app = ManagerApps.ByName(managerName);
            if (app == null) return null;
            var adb = ToolPathResolver.GetToolPath("adb");
            var dump = await GetCombinedToolOutputAsync(adb,
                "-s \"" + CurrentDeviceSerial + "\" shell dumpsys package",
                TimeSpan.FromSeconds(60), AbortToken);
            var pkg = ManagerApps.FindManagerInDumpsys(app, dump, RememberedManagerPackage(app.Name))?.Package;
            if (pkg == null)
            {
                Log("[ERROR] " + app.Name + "'s app is not on the phone — GET MANAGER APP should install it first.");
                ShowToast("Error", "Manager not installed",
                    "Install the manager app first (GET MANAGER APP), then run GUIDED ROOT again.");
                return null;
            }
            Log("[Root] Opening " + app.Name + " on the phone (" + pkg + ")...");
            var launch = await GetCombinedToolOutputAsync(adb,
                "-s \"" + CurrentDeviceSerial + "\" shell monkey -p " + pkg +
                " -c android.intent.category.LAUNCHER 1",
                TimeSpan.FromSeconds(30), AbortToken);
            if ((launch ?? "").IndexOf("Events injected: 1", StringComparison.OrdinalIgnoreCase) < 0)
            {
                Log("[Root] Launch may have failed: " + (launch ?? "").Trim());
                Log("[Root] Open the manager app manually and continue.");
            }
            return pkg;
        }

        /// <summary>Pushes the saved stock image to the phone's Download
        /// folder. Returns the remote path, or null.</summary>
        public async System.Threading.Tasks.Task<string> PushStockImageToPhoneAsync()
        {
            var stock = SavedStockImagePath();
            if (stock == null)
            {
                ShowToast("Error", "No stock image on the PC",
                    "Save the stock image first (SAVE STOCK INIT_BOOT). GUIDED ROOT normally does this for you.");
                return null;
            }
            var adb = ToolPathResolver.GetToolPath("adb");
            var remote = "/storage/emulated/0/Download/" + System.IO.Path.GetFileName(stock);
            Log("[Root] Pushing " + System.IO.Path.GetFileName(stock) + " to the phone's Download folder...");
            var push = await GetCombinedToolOutputAsync(adb,
                "-s \"" + CurrentDeviceSerial + "\" push \"" + stock + "\" \"" + remote + "\"",
                TimeSpan.FromMinutes(4), AbortToken);
            if ((push ?? "").IndexOf("file pushed", StringComparison.OrdinalIgnoreCase) < 0 &&
                (push ?? "").IndexOf("bytes", StringComparison.OrdinalIgnoreCase) < 0)
            {
                Log("[ERROR] Push failed: " + (push ?? "").Trim());
                ShowToast("Error", "Push failed", "The stock image did not reach the phone — details in the LOGS tab.");
                return null;
            }
            Log("[✓] Stock image is on the phone: " + remote);
            return remote;
        }

        /// <summary>Scans the phone's Download folder for the patched image
        /// (the newest .img that is NOT the stock file just pushed), pulls it
        /// to the PC and stages it for the root flash. Returns the local
        /// path, or null. Retries briefly — the manager writes the file
        /// asynchronously after its progress bar completes.</summary>
        public async System.Threading.Tasks.Task<string> PullPatchedImageFromPhoneAsync(string pushedStockRemote)
        {
            var adb = ToolPathResolver.GetToolPath("adb");
            var pushedName = pushedStockRemote == null ? "" :
                pushedStockRemote.Substring(pushedStockRemote.LastIndexOf('/') + 1);
            string remoteName = null;
            for (var attempt = 1; attempt <= 4 && remoteName == null; attempt++)
            {
                if (attempt > 1) await System.Threading.Tasks.Task.Delay(3000, AbortToken);
                var listing = await GetCombinedToolOutputAsync(adb,
                    "-s \"" + CurrentDeviceSerial + "\" shell ls -t /storage/emulated/0/Download",
                    TimeSpan.FromSeconds(30), AbortToken);
                foreach (var rawLine in (listing ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var line = rawLine.Trim();
                    if (!line.EndsWith(".img", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(line, pushedName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (line.IndexOf(" stock", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    remoteName = line;
                    break;
                }
                if (remoteName == null && attempt < 4)
                    Log("[Root] No patched image in Download yet (check " + attempt + " of 3)... finish the patch on the phone.");
            }
            if (remoteName == null)
            {
                Log("[ERROR] No patched image appeared in the phone's Download folder.");
                Log("    Did the manager finish? It names the file 'patched' or after the manager. Press GUIDED ROOT again once it does.");
                ShowToast("Error", "Nothing to pull",
                    "No patched .img was found in the phone's Download folder — make sure the manager finished patching.");
                return null;
            }

            var localDir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "SRFlasher", "SavedImages",
                string.IsNullOrWhiteSpace(CurrentDeviceSerial) ? "unknown" : CurrentDeviceSerial, "patched");
            Directory.CreateDirectory(localDir);
            var localPath = System.IO.Path.Combine(localDir, remoteName);
            Log("[Root] Found patched image: " + remoteName + " — pulling it to the PC...");
            var pull = await GetCombinedToolOutputAsync(adb,
                "-s \"" + CurrentDeviceSerial + "\" pull \"/storage/emulated/0/Download/" + remoteName + "\" \"" + localPath + "\"",
                TimeSpan.FromMinutes(4), AbortToken);
            if (!File.Exists(localPath) || new FileInfo(localPath).Length < 512)
            {
                Log("[ERROR] Pull failed: " + (pull ?? "").Trim());
                ShowToast("Error", "Pull failed", "The patched image did not come back to the PC — details in the LOGS tab.");
                return null;
            }
            Log("[✓] Patched image on the PC: " + localPath);
            RecoveryFilePath = localPath;
            return localPath;
        }

        // --- VERIFY ROOT (v1.2 root flow) ---
        // After a patched init_boot/boot image has been flashed and the
        // device is back in adb, this asks the phone itself whether root
        // actually works — instead of the user hoping and checking apps.
        public bool VerifyRootEnabled => !IsFlashing && DeviceConnected && IsModeAdb;

        // On-page outcome of the last VERIFY ROOT (not only a toast).
        private string _verifyRootResultText = "";
        public string VerifyRootResultText
        {
            get => _verifyRootResultText;
            private set
            {
                if (SetField(ref _verifyRootResultText, value))
                    OnPropertyChanged(nameof(VerifyRootResultVisibility));
            }
        }
        public Visibility VerifyRootResultVisibility =>
            string.IsNullOrEmpty(_verifyRootResultText) ? Visibility.Collapsed : Visibility.Visible;
        public string VerifyRootReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (!DeviceConnected) return "No device connected";
                if (!IsModeAdb) return "Needs the device connected over adb (system or recovery)";
                return "Asks the phone over adb whether root works (su -> uid 0) and which manager answers";
            }
        }

        public async System.Threading.Tasks.Task VerifyRootAsync()
        {
            if (IsFlashing || !DeviceConnected || !IsModeAdb) return;
            Log("[Root] Checking root on the phone (su -> uid 0)...");
            var adb = ToolPathResolver.GetToolPath("adb");
            var id = await GetCombinedToolOutputAsync(adb,
                "-s \"" + CurrentDeviceSerial + "\" shell su -c id",
                TimeSpan.FromSeconds(20), AbortToken);
            var idOut = (id ?? "").Trim();
            if (!idOut.Contains("uid=0"))
            {
                // KernelSU does NOT give the adb shell a root su by default —
                // it grants root per-app through its manager. Root can be
                // fully ACTIVE while `su` is missing from the shell. Before
                // declaring failure, look for a root manager's package on the
                // phone (exact, renamed or spoofed names all count).
                var dump = await GetCombinedToolOutputAsync(adb,
                    "-s \"" + CurrentDeviceSerial + "\" shell dumpsys package",
                    TimeSpan.FromSeconds(60), AbortToken);
                var managerHit = "";
                foreach (var candidate in Services.ManagerApps.All)
                {
                    var hit = Services.ManagerApps.FindManagerInDumpsys(candidate, dump, RememberedManagerPackage(candidate.Name));
                    if (hit != null) { managerHit = candidate.Name + " app installed (" + hit.Package + ")"; break; }
                }
                if (managerHit.Length > 0)
                {
                    Log("[Root] su is not available to the adb shell, but " + managerHit + " — root is " +
                        "very likely ACTIVE. KernelSU-style root is granted per-app, not to the shell.");
                    VerifyRootResultText = "Root is very likely ACTIVE — " + managerHit + ".\n" +
                        "The adb shell has no su: KernelSU-style managers grant root PER-APP, not to the " +
                        "PC's shell. Check the manager on the phone: it should report the patched image as " +
                        "Working. Apps that need root get it through the manager's allowlist. If you want " +
                        "shell root for the PC, check the manager's settings for a shell/ADB grant option.";
                    ShowToast("Success", "Root looks active",
                        managerHit + " — the adb shell has no su by design; the manager grants root per-app.");
                    return;
                }

                var denied = idOut.Length > 0 &&
                    (idOut.ToLowerInvariant().Contains("not found") ||
                     idOut.ToLowerInvariant().Contains("denied") ||
                     idOut.ToLowerInvariant().Contains("permission"));
                Log("[Root] No root yet: " + (idOut.Length > 0 ? idOut : "su gave no answer"));
                VerifyRootResultText = "No root yet — " +
                    (idOut.Length > 0 ? idOut : "su gave no answer") +
                    ". No root manager package was found on the phone either: the phone probably booted " +
                    "the unpatched image — patch the CURRENT ROM's init_boot (or boot) in the manager app " +
                    "and flash it again.";
                ShowToast("Info", "No root yet",
                    denied
                        ? "su answered but refused and no manager app is installed — the phone probably " +
                          "booted the unpatched image."
                        : "su is not active and no manager app is on the phone — the phone probably booted " +
                          "the unpatched image. Patch the CURRENT ROM's init_boot in the manager app and " +
                          "flash it again.");
                return;
            }

            // uid 0 confirmed — identify the manager for a friendlier answer.
            var mgr = await GetCombinedToolOutputAsync(adb,
                "-s \"" + CurrentDeviceSerial + "\" shell su -c magisk -v",
                TimeSpan.FromSeconds(15), AbortToken);
            if (!(mgr ?? "").Trim().ToLowerInvariant().Contains("magisk"))
            {
                mgr = await GetCombinedToolOutputAsync(adb,
                    "-s \"" + CurrentDeviceSerial + "\" shell su -c ksud -V",
                    TimeSpan.FromSeconds(15), AbortToken);
            }
            var manager = (mgr ?? "").Trim().Split('\r', '\n').FirstOrDefault()?.Trim();
            var detail = string.IsNullOrWhiteSpace(manager) ? "" : " — " + manager;
            Log("[✓] Root confirmed (uid 0)" + detail);
            VerifyRootResultText = "Root confirmed (uid 0)" + detail +
                " — the patched image works on this ROM.";
            ShowToast("Success", "Root confirmed", "su runs as uid 0" + detail + ".");
        }

        // --- SWITCH ACTIVE SLOT (A/B rescue) ---
        public bool SwitchSlotEnabled => !IsFlashing && DeviceConnected && IsAbDevice;
        public string SwitchSlotReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (!DeviceConnected) return "No device connected";
                return "Reboots to the bootloader first, then makes the OTHER slot the next boot — the standard rescue when one slot does not boot";
            }
        }

        public async System.Threading.Tasks.Task SwitchActiveSlotAsync()
        {
            if (IsFlashing || !SwitchSlotEnabled) return;
            IsFlashing = true;
            try
            {
                if (!IsFastbootMode && !await EnsureFastbootAsync())
                {
                    ShowToast("Error", "No fastboot device", "Could not reach the bootloader — check the LOGS tab.");
                    return;
                }
                var cur = await RunFastbootAsync("getvar current-slot", TimeSpan.FromSeconds(15));
                var m = System.Text.RegularExpressions.Regex.Match(cur ?? "", @"current-slot:\s*([ab])", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (!m.Success)
                {
                    Log("[Rescue] Could not read the current slot: " + (cur ?? "no output").Trim());
                    return;
                }
                var other = m.Groups[1].Value.ToLowerInvariant() == "a" ? "b" : "a";
                Log("[Rescue] Current slot " + m.Groups[1].Value.ToLowerInvariant() + " -> switching to " + other + "...");
                var output = await RunFastbootAsync("--set-active=" + other, TimeSpan.FromSeconds(30));
                if (!FastbootFailed(output))
                {
                    Log("[✓] Slot " + other.ToUpperInvariant() + " is now the active slot — the next boot starts from it.");
                    ShowToast("Success", "Slot switched", "Slot " + other.ToUpperInvariant() + " is active — reboot and see if that slot boots.");
                }
                else
                {
                    Log("[ERROR] Slot switch failed: " + (output ?? "no output").Trim());
                    ShowToast("Error", "Switch failed", "The bootloader refused the slot switch.");
                }
            }
            finally
            {
                IsFlashing = false;
                RefreshButtonStates();
            }
        }

        // --- BOOT FASTBOOTD (userspace fastboot for dynamic partitions) ---
        public bool BootFastbootdEnabled => !IsFlashing &&
            (_currentPhoneMode == DeviceMode.AdbSystem || _currentPhoneMode == DeviceMode.AdbRecovery);
        public string BootFastbootdReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                return "Boots fastbootd (userspace fastboot) — needed to flash dynamic partitions like system/vendor";
            }
        }

        public async System.Threading.Tasks.Task BootFastbootdAsync()
        {
            if (IsFlashing || !BootFastbootdEnabled) return;
            IsFlashing = true;
            try
            {
                Log("[Rescue] Rebooting to fastbootd (userspace fastboot for dynamic partitions)...");
                var output = await GetCombinedToolOutputAsync(
                    ToolPathResolver.GetToolPath("adb"),
                    "-s \"" + CurrentDeviceSerial + "\" reboot fastbootd",
                    TimeSpan.FromSeconds(30), AbortToken);
                Log(string.IsNullOrWhiteSpace(output) ? "[✓] Reboot requested — fastbootd comes up as 'fastbootd' mode in a few seconds." : output.Trim());
            }
            finally
            {
                IsFlashing = false;
                RefreshButtonStates();
            }
        }

        // ==================== P5: TWRP boot backup / restore ====================
        // A small, fast safety net inside the recovery: `twrp backup B`
        // stores the boot image (kernel + recovery ramdisk on A/B) on
        // /sdcard. Needs readable data; the stock-recovery PC backup above
        // covers the "way back" when data is locked.

        public Visibility RecoveryTwrpBackupVisibility =>
            _currentPhoneMode == DeviceMode.AdbRecovery ? Visibility.Visible : Visibility.Collapsed;
        public bool RecoveryTwrpBackupEnabled => !IsFlashing && RecoveryInRecoveryMode && RecoverySdcardMounted;
        public string RecoveryTwrpBackupReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (_currentPhoneMode != DeviceMode.AdbRecovery) return "Requires the device in recovery";
                if (!RecoveryCliAvailable) return "No twrp CLI in this recovery";
                if (!RecoverySdcardMounted) return "Data is locked — no storage for a TWRP backup (the PC stock-recovery backup still protects the way back)";
                return "Saves the boot image (kernel + recovery ramdisk) to /sdcard via the twrp CLI";
            }
        }

        public async System.Threading.Tasks.Task BackupBootViaTwrpAsync()
        {
            if (IsFlashing || !RecoveryTwrpBackupEnabled) return;
            var name = "SRF-boot-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            IsFlashing = true;
            StartFlashStopwatch();
            try
            {
                // 2.4: a half-completed backup on a full /sdcard is worse
                // than none — check space before offering the partition the
                // chance to fail silently mid-write.
                var bootDev = "/dev/block/by-name/boot" +
                    (_currentActiveSlot != null ? "_" + _currentActiveSlot.Trim().TrimStart('_').ToLowerInvariant() : "");
                var sizeOut = await GetCombinedToolOutputAsync(
                    ToolPathResolver.GetToolPath("adb"),
                    "-s \"" + CurrentDeviceSerial + "\" shell stat -c %s " + bootDev,
                    TimeSpan.FromSeconds(15), AbortToken);
                long bootBytes = 0;
                long.TryParse((sizeOut ?? "").Trim(), out bootBytes);
                var dfOut = await GetCombinedToolOutputAsync(
                    ToolPathResolver.GetToolPath("adb"),
                    "-s \"" + CurrentDeviceSerial + "\" shell df -B1 /sdcard",
                    TimeSpan.FromSeconds(15), AbortToken);
                long freeBytes = 0;
                if (!string.IsNullOrWhiteSpace(dfOut))
                {
                    var dfLines = dfOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    if (dfLines.Length >= 2)
                    {
                        var cols = dfLines[dfLines.Length - 1].Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        if (cols.Length >= 4) long.TryParse(cols[3], out freeBytes);
                    }
                }
                if (bootBytes > 0 && freeBytes > 0 && freeBytes < bootBytes * 2)
                {
                    Log("[Backup] Not enough free space on /sdcard: " + (freeBytes / 1024 / 1024) +
                        " MB free, boot image is " + (bootBytes / 1024 / 1024) +
                        " MB (2x headroom required). Free space first — nothing was written.");
                    ShowToast("Error", "Not enough space",
                        "/sdcard has " + (freeBytes / 1024 / 1024) + " MB free — the boot backup needs about " +
                        (bootBytes / 1024 / 1024) + " MB.");
                    return;
                }

                Log("[Backup] twrp backup B " + name + " (boot image -> /sdcard)...");
                var output = await GetCombinedToolOutputAsync(
                    ToolPathResolver.GetToolPath("adb"),
                    "-s \"" + CurrentDeviceSerial + "\" shell twrp backup B " + name,
                    TimeSpan.FromMinutes(15), AbortToken);
                var oLower = (output ?? "").ToLowerInvariant();
                var failed = oLower.Contains("failed") || (output ?? "").Contains("E:");
                Log(!string.IsNullOrWhiteSpace(output) ? output.Trim() : "[Backup] (no CLI output)");
                if (!failed)
                {
                    // 2.4: verify the backup actually landed with real content
                    // (TWRP stores the boot image as boot.img.emmc.win).
                    var verify = await GetCombinedToolOutputAsync(
                        ToolPathResolver.GetToolPath("adb"),
                        "-s \"" + CurrentDeviceSerial + "\" shell ls -l /sdcard/TWRP/BACKUPS/*/SRF-boot-" +
                        name.Substring(9) + "/",
                        TimeSpan.FromSeconds(20), AbortToken);
                    var verified = !string.IsNullOrWhiteSpace(verify) &&
                        verify.Contains("boot.img.emmc.win");
                    if (verified)
                    {
                        Log("[✓] Boot backup '" + name + "' saved on the device and verified (TWRP/BACKUPS).");
                        NoteSessionBackup("TWRP boot backup on /sdcard: " + name);
                        ShowToast("Success", "Boot backup saved",
                            "Stored and verified on /sdcard under TWRP/BACKUPS — restore it via RESTORE BOOT (TWRP).");
                    }
                    else
                    {
                        Log("[WARNING] Backup command finished but boot.img.emmc.win was not found in TWRP/BACKUPS — " +
                            "the backup may not have completed. Check /sdcard free space and try again.");
                        ShowToast("Warning", "Backup unverified",
                            "The backup folder could not be verified — check the log before relying on it.");
                    }
                }
                else
                    ShowToast("Error", "Backup failed", "The twrp CLI reported a problem — check the log.");
            }
            finally
            {
                IsFlashing = false;
                StopFlashStopwatch();
                RefreshButtonStates();
            }
        }

        public bool RecoveryTwrpRestoreEnabled => !IsFlashing && RecoveryInRecoveryMode && RecoverySdcardMounted;
        public string RecoveryTwrpRestoreReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (_currentPhoneMode != DeviceMode.AdbRecovery) return "Requires the device in recovery";
                if (!RecoveryCliAvailable) return "No twrp CLI in this recovery";
                if (!RecoverySdcardMounted) return "Data is locked — TWRP backups on /sdcard are unreadable";
                return "Restores the newest SRF-boot backup via the twrp CLI";
            }
        }

        public async System.Threading.Tasks.Task RestoreBootViaTwrpAsync()
        {
            if (IsFlashing || !RecoveryTwrpRestoreEnabled) return;
            IsFlashing = true;
            StartFlashStopwatch();
            try
            {
                var adb = ToolPathResolver.GetToolPath("adb");
                Log("[Backup] Looking for the newest SRF-boot backup on the device...");
                var listing = await GetCombinedToolOutputAsync(adb,
                    "-s \"" + CurrentDeviceSerial + "\" shell ls /sdcard/TWRP/BACKUPS/*/",
                    TimeSpan.FromSeconds(20), AbortToken);
                var candidates = (listing ?? "")
                    .Split(new[] { '\r', '\n', '/' }, StringSplitOptions.RemoveEmptyEntries)
                    .Where(l => l.StartsWith("SRF-boot-", StringComparison.OrdinalIgnoreCase))
                    .Select(l => l.Trim())
                    .Distinct()
                    .OrderByDescending(l => l)
                    .ToList();
                if (candidates.Count == 0)
                {
                    Log("[Backup] No SRF-boot backup found on the device.");
                    ShowToast("Info", "No backup found", "No SRF-boot TWRP backup exists on /sdcard yet.");
                    return;
                }
                // Never silently restore the newest set: the user picks.
                var name = Dialogs.BackupPickDialog.Show(
                    System.Windows.Application.Current?.MainWindow, candidates);
                if (string.IsNullOrWhiteSpace(name))
                {
                    Log("[Backup] Restore cancelled — nothing was written.");
                    return;
                }
                Log("[Backup] Restoring '" + name + "' via the twrp CLI...");
                var output = await GetCombinedToolOutputAsync(adb,
                    "-s \"" + CurrentDeviceSerial + "\" shell twrp restore " + name,
                    TimeSpan.FromMinutes(15), AbortToken);
                var oLower = (output ?? "").ToLowerInvariant();
                var failed = string.IsNullOrWhiteSpace(output) ||
                             oLower.Contains("failed") || oLower.Contains("error") ||
                             (output ?? "").Contains("E:");
                Log(!string.IsNullOrWhiteSpace(output) ? output.Trim() : "[Backup] (no CLI output)");
                if (!failed)
                {
                    Log("[✓] Boot restored from '" + name + "'. Reboot to system to use it.");
                    ShowToast("Success", "Boot restored", "Restored from '" + name + "' — FINISH & REBOOT when ready.");
                }
                else
                    ShowToast("Error", "Restore failed", "The twrp CLI reported a problem — check the log.");
            }
            finally
            {
                IsFlashing = false;
                StopFlashStopwatch();
                RefreshButtonStates();
            }
        }
    }
}
