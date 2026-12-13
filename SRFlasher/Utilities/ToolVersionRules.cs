using System;
using System.Text.RegularExpressions;

namespace SRFlasher.Utilities
{
    /// <summary>
    /// Minimum adb/fastboot versions and the one sentence that names the tool.
    /// Old platform-tools are a top cause of "device not found" and flash
    /// failures, so a run is refused instead of attempted with a tool that
    /// cannot do the job.
    /// </summary>
    internal static class ToolVersionRules
    {
        // adb has printed "Android Debug Bridge version 1.0.41" since 2017, so
        // that line cannot tell a 2017 build from a current one. The second
        // line ("Version 35.0.2-12726947") carries the platform-tools version,
        // which is what this gate reads.
        internal const string RequiredAdb = "34.0.5";
        internal const string RequiredFastboot = "34.0.5";

        internal static string Required(string tool)
        {
            return string.Equals(tool, "adb", StringComparison.OrdinalIgnoreCase) ? RequiredAdb : RequiredFastboot;
        }

        /// <summary>
        /// "Android Debug Bridge version 1.0.41" -> "1.0.41";
        /// "fastboot version 35.0.1-11528378" -> "35.0.1". Null when the tool
        /// did not answer in a shape this app understands.
        /// </summary>
        internal static string Parse(string tool, string output)
        {
            if (string.IsNullOrWhiteSpace(output)) return null;
            if (string.Equals(tool, "adb", StringComparison.OrdinalIgnoreCase))
            {
                // Every 'Version x.y.z' line, last one wins: that is the
                // platform-tools line. A 2017 build prints only the bridge
                // line, so the gate still refuses it.
                var versions = Regex.Matches(output, @"\bVersion\s+(\d+(?:\.\d+)+)",
                    RegexOptions.IgnoreCase);
                if (versions.Count > 0)
                    return versions[versions.Count - 1].Groups[1].Value;
                var bridge = Regex.Match(output, @"Android Debug Bridge version\s+(\d+(?:\.\d+)+)",
                    RegexOptions.IgnoreCase);
                return bridge.Success ? bridge.Groups[1].Value : null;
            }

            var match = Regex.Match(output, @"fastboot version\s+(\d+(?:\.\d+)+)",
                RegexOptions.IgnoreCase);
            return match.Success ? match.Groups[1].Value : null;
        }

        internal static bool IsSupported(string installed, string required)
        {
            var have = ParseNumber(installed);
            var need = ParseNumber(required);
            if (have == null || need == null) return false;
            return have >= need;
        }

        private static Version ParseNumber(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var match = Regex.Match(text, @"\d+(?:\.\d+)+");
            if (!match.Success) return null;
            Version parsed;
            return Version.TryParse(match.Value, out parsed) ? parsed : null;
        }

        /// <summary>One sentence: which tool, and which version is needed.</summary>
        internal static string Problem(string tool, string installed)
        {
            var need = Required(tool);
            if (string.IsNullOrWhiteSpace(installed))
                return tool + " was not found or did not answer — platform-tools " + need +
                       " or newer is needed to flash.";
            return tool + " reports version " + installed + ", which is older than the " + need +
                   " this app needs — update platform-tools and try again.";
        }
    }
}
