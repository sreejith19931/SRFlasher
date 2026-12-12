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
        internal static string Pick(string devicesOutput, string preferredSerial = null)
        {
            var preferred = new List<string>();
            var usb = new List<string>();
            var wireless = new List<string>();

            foreach (var line in (devicesOutput ?? string.Empty)
                         .Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.TrimStart().StartsWith("List of devices", StringComparison.OrdinalIgnoreCase))
                    continue;

                // 'adb devices' separates serial and state with a TAB;
                // 'adb devices -l' pads with SPACES and appends details.
                var tokens = line.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length < 2) continue;

                var state = tokens[1];
                if (state != "device" && state != "recovery" && state != "sideload") continue;

                var id = tokens[0];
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
