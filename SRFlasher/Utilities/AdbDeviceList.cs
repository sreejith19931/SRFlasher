using System;
using System.Collections.Generic;

namespace SRFlasher.Utilities
{
    /// <summary>
    /// Picks the serial to drive from 'adb devices -l'. A USB transport wins
    /// over a wireless one, and an explicit serial wins over both, so a run
    /// never addresses a phone by a name the other tool cannot use. The live
    /// checks use it to find the first connected phone instead of one
    /// hard-coded machine.
    /// </summary>
    internal static class AdbDeviceList
    {
        /// <summary>
        /// One row parser for 'adb devices' and 'fastboot devices': the serial,
        /// then the state. A TAB separates them on most builds and SPACES on
        /// others, so both are accepted. The header line and blank rows are
        /// skipped. Every device read in the app goes through this method.
        /// </summary>
        internal static List<KeyValuePair<string, string>> Rows(string devicesOutput)
        {
            var rows = new List<KeyValuePair<string, string>>();
            foreach (var line in (devicesOutput ?? string.Empty)
                         .Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.TrimStart().StartsWith("List of devices", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (line.IndexOf("no permissions", StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;

                var tokens = line.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length < 2) continue;
                rows.Add(new KeyValuePair<string, string>(tokens[0], tokens[1].Trim().TrimEnd(':')));
            }
            return rows;
        }

        /// <summary>How many rows report this state (case-insensitive).</summary>
        internal static int CountState(string devicesOutput, string state)
        {
            var count = 0;
            foreach (var row in Rows(devicesOutput))
                if (string.Equals(row.Value, state, StringComparison.OrdinalIgnoreCase)) count++;
            return count;
        }

        internal static string Pick(string devicesOutput, string preferredSerial = null)
        {
            var preferred = new List<string>();
            var usb = new List<string>();
            var wireless = new List<string>();

            foreach (var row in Rows(devicesOutput))
            {
                var state = row.Value;
                if (state != "device" && state != "recovery" && state != "sideload") continue;

                var id = row.Key;
                if (!string.IsNullOrWhiteSpace(preferredSerial) &&
                    string.Equals(id, preferredSerial.Trim(), StringComparison.OrdinalIgnoreCase))
                    preferred.Add(id);
                else if (id.IndexOf("._adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase) >= 0)
                    wireless.Add(id);
                else
                    usb.Add(id);
            }

            if (preferred.Count > 0) return preferred[0];
            if (usb.Count > 0) return usb[0];
            if (wireless.Count > 0) return wireless[0];
            return null;
        }
    }
}
