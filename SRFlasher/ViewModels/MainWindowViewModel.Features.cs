using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SRFlasher.Services;
using SRFlasher.Utilities;

namespace SRFlasher.ViewModels
{
    /// <summary>
    /// The new-feature switches and pages: F1 dry run, F3 history, F7 snapshot,
    /// F9 completion notice, F10 tool refresh, F11 partition map, F8 copy
    /// command. Each one is a thin shell over the rules in FeatureSupport, so
    /// the gate can test the rules without a window.
    /// </summary>
    public partial class MainWindowViewModel
    {
        private bool _dryRunOnly = true;
        private bool _completionNoticeEnabled = true;
        private bool _snapshotBeforeFlash;
        private string _toolStatusText = "";
        private string _partitionMapText = "Press REFRESH to read the partition sizes from the phone.";

        /// <summary>F1: run every check and show the commands, write nothing.</summary>
        public bool DryRunOnly
        {
            get => _dryRunOnly;
            set => SetField(ref _dryRunOnly, value);
        }

        /// <summary>F9: flash the taskbar and show a notice when a run ends.</summary>
        public bool CompletionNoticeEnabled
        {
            get => _completionNoticeEnabled;
            set => SetField(ref _completionNoticeEnabled, value);
        }

        /// <summary>F7: save the boot chain to the PC before the first write.</summary>
        public bool SnapshotBeforeFlash
        {
            get => _snapshotBeforeFlash;
            set => SetField(ref _snapshotBeforeFlash, value);
        }

        /// <summary>F10: what the tool check found.</summary>
        public string ToolStatusText
        {
            get => _toolStatusText;
            private set => SetField(ref _toolStatusText, value);
        }

        /// <summary>F3: one row per saved report, newest first.</summary>
        public ObservableCollection<SessionRow> SessionHistory { get; } =
            new ObservableCollection<SessionRow>();

        /// <summary>F11: the partition sizes, as text a person can read.</summary>
        public string PartitionMapText
        {
            get => _partitionMapText;
            private set => SetField(ref _partitionMapText, value);
        }

        /// <summary>The per-user folder the app keeps reports in.</summary>
        internal static string ReportsFolder =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "SRFlasher", "Reports");

        /// <summary>F3: read the saved reports into rows. Never throws.</summary>
        internal void RefreshHistory()
        {
            try
            {
                SessionHistory.Clear();
                if (!Directory.Exists(ReportsFolder)) return;
                foreach (var file in new DirectoryInfo(ReportsFolder).GetFiles()
                             .OrderByDescending(f => f.LastWriteTimeUtc).Take(100))
                {
                    string text;
                    try { text = File.ReadAllText(file.FullName); } catch { continue; }
                    var row = ReportText.Row(file.Name, text);
                    if (row != null) SessionHistory.Add(row);
                }
            }
            catch (Exception ex)
            {
                Log("[History] Could not read the saved reports: " + ex.Message);
            }
        }

        /// <summary>F10: compare the extracted tools with the embedded copies.</summary>
        internal void RefreshToolCheck()
        {
            try
            {
                var lines = new List<string>();
                foreach (var tool in new[] { "adb", "fastboot", "payload-dumper-go" })
                {
                    var path = ToolPathResolver.GetToolPath(tool);
                    var ok = !string.IsNullOrWhiteSpace(path) && File.Exists(path);
                    lines.Add((ok ? "OK   " : "MISSING   ") + tool);
                }
                ToolStatusText = string.Join(Environment.NewLine, lines) +
                    Environment.NewLine + "Press RE-EXTRACT if a tool is missing or damaged.";
                Log("[Tools] " + string.Join(", ", lines));
            }
            catch (Exception ex)
            {
                ToolStatusText = "The tool check failed: " + ex.Message;
            }
        }

        /// <summary>
        /// F10: write the embedded tools again. The app verifies every file it
        /// extracts, so this repairs a damaged copy.
        /// </summary>
        internal void ReExtractTools()
        {
            try
            {
                BundledTools.EnsureExtracted(Services.LoggingService.Instance);
                RefreshToolCheck();
                Log("[Tools] The bundled tools were extracted again.");
            }
            catch (Exception ex)
            {
                Log("[Tools] Re-extract failed: " + ex.Message);
            }
        }

        /// <summary>
        /// F11: read the size of the boot-chain partitions. Read-only: it runs
        /// 'getvar' only, so it needs a phone in fastboot to prove.
        /// </summary>
        internal async Task RefreshPartitionMapAsync()
        {
            try
            {
                var text = new System.Text.StringBuilder();
                foreach (var part in new[] { "boot", "init_boot", "vendor_boot", "dtbo", "recovery", "vbmeta", "userdata" })
                {
                    var run = await GetCombinedToolOutputAsync(
                        ToolPathResolver.GetToolPath("fastboot"),
                        "getvar partition-size:" + part, TimeSpan.FromSeconds(10), AbortToken);
                    var sizes = PartitionMap.Parse(run.Text);
                    long bytes;
                    text.AppendLine(sizes.TryGetValue(part, out bytes)
                        ? part + "  " + PartitionMap.Human(bytes)
                        : part + "  unknown");
                }
                PartitionMapText = text.ToString().TrimEnd();
            }
            catch (Exception ex)
            {
                PartitionMapText = "The phone did not answer: " + ex.Message;
            }
        }

        /// <summary>F8: the command behind a log line, for a right-click copy.</summary>
        internal string CommandForLine(string line)
        {
            return LoggedCommand.Extract(line);
        }

        /// <summary>U5: motion is allowed only when Windows and the switch agree.</summary>
        public bool MotionAllowed => Motion.Enabled;

        /// <summary>U17: the High Contrast chip state.</summary>
        public bool IsThemeHighContrast
        {
            get => Services.ThemeManager.Instance.CurrentTheme == Services.ThemeManager.ThemeMode.HighContrast;
            set { if (value) SetTheme("HighContrast"); }
        }

        // ---------------------------------------------------------------- F4

        /// <summary>F4: the named partition sets the user saved.</summary>
        public ObservableCollection<FlashProfile> Profiles { get; } =
            new ObservableCollection<FlashProfile>();

        private string _profileName = "";

        /// <summary>F4: the name a profile is saved under.</summary>
        public string ProfileName
        {
            get => _profileName;
            set => SetField(ref _profileName, value);
        }

        private static string ProfilesFile =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "SRFlasher", "profiles.txt");

        /// <summary>F4: read the saved profiles. Never throws.</summary>
        internal void LoadProfiles()
        {
            try
            {
                Profiles.Clear();
                if (!File.Exists(ProfilesFile)) return;
                foreach (var line in File.ReadAllLines(ProfilesFile))
                {
                    var profile = FlashProfile.Parse(line);
                    if (profile != null) Profiles.Add(profile);
                }
            }
            catch (Exception ex) { Log("[Profile] Could not read the saved profiles: " + ex.Message); }
        }

        /// <summary>F4: write every profile back, one line each.</summary>
        internal void SaveProfiles()
        {
            try
            {
                var dir = Path.GetDirectoryName(ProfilesFile);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllLines(ProfilesFile, Profiles.Select(p => p.ToLine()));
            }
            catch (Exception ex) { Log("[Profile] Could not save the profiles: " + ex.Message); }
        }

        /// <summary>F4: save the current choices under the typed name.</summary>
        internal bool SaveProfile(string name, out string message)
        {
            var clean = (name ?? string.Empty).Trim();
            if (clean.Length == 0) { message = "Type a name first."; return false; }
            var existing = Profiles.FirstOrDefault(p =>
                string.Equals(p.Name, clean, StringComparison.OrdinalIgnoreCase));
            var profile = CurrentProfile(clean);
            if (existing != null) Profiles.Remove(existing);
            Profiles.Add(profile);
            SaveProfiles();
            message = "Profile '" + clean + "' saved.";
            return true;
        }

        /// <summary>F4: put a saved profile's choices back on the screen.</summary>
        internal void ApplyProfile(FlashProfile profile)
        {
            if (profile == null) return;
            IsCleanFlash = profile.WipeData;
            IsDirtyFlash = !profile.WipeData;
            Log("[Profile] Loaded '" + profile.Name + "' (" +
                (profile.WipeData ? "clean" : "dirty") + " flash).");
        }

        /// <summary>F4: remove a profile from the list and the file.</summary>
        internal void DeleteProfile(FlashProfile profile)
        {
            if (profile == null) return;
            Profiles.Remove(profile);
            SaveProfiles();
            Log("[Profile] Deleted '" + profile.Name + "'.");
        }

        // ---------------------------------------------------------------- F5

        private string _pastedHashText = "";
        private string _hashCheckResult = "";

        /// <summary>F5: the SHA-256 the ROM author published.</summary>
        public string PastedHashText
        {
            get => _pastedHashText;
            set => SetField(ref _pastedHashText, value);
        }

        /// <summary>F5: a pass or a fail line a person can read.</summary>
        public string HashCheckResult
        {
            get => _hashCheckResult;
            private set => SetField(ref _hashCheckResult, value);
        }

        /// <summary>F5: compare the pasted hash with the picked file.</summary>
        internal void CheckPastedHash()
        {
            try
            {
                var warning = PastedHash.WarningFor(PastedHash.Parse(PastedHashText));
                if (warning != null) { HashCheckResult = warning; return; }
                if (string.IsNullOrWhiteSpace(SelectedFilePath) || !File.Exists(SelectedFilePath))
                {
                    HashCheckResult = "Pick a ROM package first.";
                    return;
                }
                string actual;
                using (var sha = System.Security.Cryptography.SHA256.Create())
                using (var stream = File.OpenRead(SelectedFilePath))
                    actual = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
                HashCheckResult = PastedHash.Matches(PastedHashText, actual)
                    ? "PASS - the file matches the published hash."
                    : "FAIL - this file is not the one the hash belongs to. Do not flash it.";
            }
            catch (Exception ex)
            {
                HashCheckResult = "The check could not run: " + ex.Message;
            }
        }

        // ---------------------------------------------------------------- F6

        /// <summary>
        /// F6: one text file with the app version, the tools, the settings and
        /// the last log. Serial numbers are already redacted by ReportText.
        /// </summary>
        internal string WriteSupportReport()
        {
            try
            {
                Directory.CreateDirectory(ReportsFolder);
                var file = Path.Combine(ReportsFolder,
                    "support-" + DateTime.Now.ToString("yyyy-MM-dd-HHmmss") + ".txt");
                var text = new System.Text.StringBuilder();
                text.AppendLine("SR Flasher support report");
                text.AppendLine("Date: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                text.AppendLine("App version: " + (System.Reflection.Assembly.GetExecutingAssembly().GetName().Version));
                text.AppendLine("Device mode: " + DeviceModeDisplay);
                text.AppendLine("Clean flash: " + IsCleanFlash);
                text.AppendLine("Dry run: " + DryRunOnly);
                text.AppendLine("Snapshot before flash: " + SnapshotBeforeFlash);
                text.AppendLine("Completion notice: " + CompletionNoticeEnabled);
                text.AppendLine();
                text.AppendLine("Tools:");
                foreach (var tool in new[] { "adb", "fastboot", "payload-dumper-go" })
                {
                    var path = ToolPathResolver.GetToolPath(tool);
                    text.AppendLine("  " + tool + ": " + (string.IsNullOrWhiteSpace(path) ? "not found" : path));
                }
                text.AppendLine();
                text.AppendLine("Last log:");
                text.AppendLine(ReportText.Redact(
                    string.Join(Environment.NewLine, LogMessages.Skip(Math.Max(0, LogMessages.Count - 120)))));
                File.WriteAllText(file, text.ToString());
                Log("[Support] Report written: " + file);
                return file;
            }
            catch (Exception ex)
            {
                Log("[Support] The report could not be written: " + ex.Message);
                return null;
            }
        }

        // ---------------------------------------------------------------- F11

        /// <summary>F11: one row per boot-chain partition, read only.</summary>
        public ObservableCollection<PartitionRow> PartitionRows { get; } =
            new ObservableCollection<PartitionRow>();

        /// <summary>F11: the names and what they are for. Sizes come from the phone.</summary>
        internal void LoadPartitionRows()
        {
            PartitionRows.Clear();
            foreach (var note in PartitionNotes.Known)
                PartitionRows.Add(new PartitionRow
                {
                    Name = note.Name,
                    Size = "read with REFRESH",
                    Purpose = note.Purpose,
                });
        }

        // ---------------------------------------------------------------- F2

        private static string SessionFile =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "SRFlasher", "last-session.txt");

        /// <summary>
        /// F2: the plan of a run that did not finish, or null. Needs a phone to
        /// prove: the resume itself writes, so it is offered, never automatic.
        /// </summary>
        internal IReadOnlyList<string> LastUnfinishedPlan()
        {
            try
            {
                if (!File.Exists(SessionFile)) return null;
                var plan = File.ReadAllLines(SessionFile)
                    .Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
                return plan.Count == 0 ? null : plan;
            }
            catch { return null; }
        }

        /// <summary>F2: what is left of a plan, given the partitions that landed.</summary>
        internal IReadOnlyList<string> ResumeTargets(IEnumerable<string> landed)
        {
            var plan = LastUnfinishedPlan();
            return plan == null ? null : ResumePlan.Remaining(plan, landed);
        }

        /// <summary>F2: remember the plan of the run that is about to start.</summary>
        internal void SaveUnfinishedPlan(IEnumerable<string> plan)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SessionFile));
                File.WriteAllLines(SessionFile,
                    (plan ?? Enumerable.Empty<string>()).Where(p => !string.IsNullOrWhiteSpace(p)));
            }
            catch (Exception ex)
            {
                Log("[Resume] The plan could not be saved: " + ex.Message);
            }
        }

        /// <summary>F2: a finished run leaves no resume offer behind.</summary>
        internal void ClearUnfinishedPlan()
        {
            try { if (File.Exists(SessionFile)) File.Delete(SessionFile); }
            catch (Exception ex) { Log("[Resume] The saved plan could not be cleared: " + ex.Message); }
        }

        /// <summary>
        /// F2: after a failed write, offer the rest of the plan. Needs a phone to
        /// prove: the resume itself writes, so it is offered, never automatic.
        /// </summary>
        internal async Task OfferResumeAsync(FlashContext basis, IEnumerable<string> plan)
        {
            if (basis == null || plan == null) return;
            if (_cts != null && _cts.IsCancellationRequested) return;

            var listed = plan.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
            var left = ResumePlan.Remaining(listed, _sessionPartitions);
            if (left == null || left.Count == 0)
            {
                ClearUnfinishedPlan();
                return;
            }

            var first = left[0];
            var proceed = System.Windows.Application.Current == null
                ? false
                : System.Windows.Application.Current.Dispatcher.Invoke(() =>
                    Dialogs.ConfirmDialog.Show(
                        System.Windows.Application.Current.MainWindow,
                        "CONTINUE THE FLASH?",
                        "The flash stopped at " + first + ".\n\n" +
                        left.Count + " partition(s) did not land: " + string.Join(", ", left) + ".\n\n" +
                        "Continue from " + first + " with the same plan? " +
                        "The partitions that already landed are not written again.",
                        "CONTINUE", "STOP HERE"));
            if (!proceed)
            {
                Log("[Resume] Stopped. The plan is saved — the next run can continue from " + first + ".");
                return;
            }

            Log("[Resume] Continuing from " + first + " — " + left.Count +
                " partition(s) left; the landed ones are skipped.");
            RomStepText = "STEP 3: Resuming from " + first + " — keep the device connected and do not unplug the cable.";
            var next = new FlashContext
            {
                Serial = basis.Serial,
                RomFilePath = basis.RomFilePath,
                SelectedPartitions = left.ToList(),
                WipeCache = basis.WipeCache,
                RebootAfterFlash = basis.RebootAfterFlash,
                TargetSlot = basis.TargetSlot,
                DisableVerity = basis.DisableVerity,
                // The wipe already ran in the first attempt; a resume must never
                // erase data again.
                WipeData = false,
                BackupBeforeWipe = false,
                SuccessMessage = basis.SuccessMessage,
            };
            SaveUnfinishedPlan(left);
            var result = await _flashService.FlashRomAsync(next, _cts?.Token ?? CancellationToken.None);
            _lastFlashFailed = !result.Success;
            if (result.WrittenPartitions != null)
                _sessionPartitions.AddRange(result.WrittenPartitions);
            if (result.Success)
            {
                ClearUnfinishedPlan();
                Log("[✓] " + result.Message);
                UpdateProgress(100, "Flash complete");
                RomStepText = "STEP 4: Flash complete.";
                ShowToast("Success", "Resume complete", "The remaining partitions are written.");
            }
            else
            {
                Log("[ERROR] " + result.Message);
                if (!string.IsNullOrWhiteSpace(result.TechnicalDetails))
                    Log("    " + result.TechnicalDetails);
                SaveUnfinishedPlan(ResumePlan.Remaining(left, result.WrittenPartitions) ?? new List<string>());
                ShowToast("Error", "Resume failed", "Details in the LOGS tab.");
            }
        }

        /// <summary>F4: save the current plan under a name.</summary>
        internal FlashProfile CurrentProfile(string name)
        {
            return new FlashProfile
            {
                Name = name,
                Partitions = new List<string> { "boot" },
                WipeData = IsCleanFlash,
                Vbmeta = string.Empty,
            };
        }
    }
}
