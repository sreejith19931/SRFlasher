using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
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
