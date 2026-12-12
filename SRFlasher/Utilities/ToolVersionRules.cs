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
        internal const string RequiredAdb = "1.0.41";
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
            var pattern = string.Equals(tool, "adb", StringComparison.OrdinalIgnoreCase)
                ? @"Android Debug Bridge version\s+(\d+(?:\.\d+)+)"
                : @"fastboot version\s+(\d+(?:\.\d+)+)";
            var match = Regex.Match(output, pattern, RegexOptions.IgnoreCase);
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
