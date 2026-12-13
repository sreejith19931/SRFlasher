using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SRFlasher.Utilities
{
    /// <summary>
    /// F1 — the exact commands a flash would run. A dry run shows these and
    /// writes nothing, so a first-time user can read the whole session first.
    /// </summary>
    internal static class DryRunPlan
    {
        internal static IReadOnlyList<string> Commands(IEnumerable<KeyValuePair<string, string>> partitionToImage)
        {
            var lines = new List<string>();
            if (partitionToImage == null) return lines;
            foreach (var pair in partitionToImage)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value)) continue;
                lines.Add("fastboot flash " + pair.Key.Trim() + " \"" + pair.Value.Trim() + "\"");
            }
            return lines;
        }

        /// <summary>Nothing in a plan may wipe on its own.</summary>
        internal static bool TouchesUserdata(IEnumerable<string> partitions)
        {
            return (partitions ?? Enumerable.Empty<string>()).Any(p =>
                string.Equals(p, "userdata", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "metadata", StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>F4 — a named partition set the user can load again.</summary>
    public sealed class FlashProfile
    {
        public string Name { get; set; }
        public List<string> Partitions { get; set; }
        public bool WipeData { get; set; }
        public string Vbmeta { get; set; }

        public string ToLine()
        {
            var parts = string.Join(",", Partitions ?? new List<string>());
            return string.Join("|", new[] { Name ?? "", parts, WipeData ? "wipe" : "keep", Vbmeta ?? "" });
        }

        public static FlashProfile Parse(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return null;
            var f = line.Split('|');
            if (f.Length < 4) return null;
            var name = f[0].Trim();
            if (name.Length == 0) return null;
            return new FlashProfile
            {
                Name = name,
                Partitions = f[1].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(p => p.Trim()).Where(p => p.Length > 0).ToList(),
                WipeData = string.Equals(f[2].Trim(), "wipe", StringComparison.OrdinalIgnoreCase),
                Vbmeta = f[3].Trim(),
            };
        }
    }

    /// <summary>F5 — a hash a user copies from a forum post.</summary>
    internal static class PastedHash
    {
        /// <summary>The hash, or null. Accepts a bare hex string or "SHA-256: hex".</summary>
        internal static string Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var match = Regex.Match(text, @"(?<![0-9a-fA-F])([0-9a-fA-F]{32,128})(?![0-9a-fA-F])");
            return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
        }

        internal static string Algorithm(string hash)
        {
            switch ((hash ?? string.Empty).Length)
            {
                case 32: return "MD5";
                case 40: return "SHA-1";
                case 64: return "SHA-256";
                case 128: return "SHA-512";
                default: return null;
            }
        }

        /// <summary>True only when the two hashes are the same and of a usable length.</summary>
        internal static bool Matches(string pasted, string actual)
        {
            var a = Parse(pasted);
            var b = Parse(actual);
            return a != null && b != null && a.Length == b.Length &&
                   string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>An MD5 file is a hint, never proof: say so before a flash.</summary>
        internal static string WarningFor(string hash)
        {
            var algo = Algorithm(hash);
            if (algo == null) return "That is not a hash. Paste the SHA-256 the ROM author published.";
            if (algo == "MD5" || algo == "SHA-1")
                return "This is only " + algo + ". It cannot prove the file was not tampered with; ask the author for SHA-256.";
            return null;
        }
    }

    /// <summary>F8 — the command behind one log line, so it can be repeated.</summary>
    internal static class LoggedCommand
    {
        private static readonly string[] Tools = { "fastboot", "adb", "payload-dumper-go", "mke2fs", "make_f2fs" };

        /// <summary>The command in a log line, or null.</summary>
        internal static string Extract(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return null;
            var at = line.IndexOf(']');
            var body = at >= 0 ? line.Substring(at + 1).Trim() : line.Trim();
            if (body.Length == 0) return null;
            foreach (var tool in Tools)
            {
                if (body.StartsWith(tool + " ", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(body, tool, StringComparison.OrdinalIgnoreCase))
                    return body;
            }
            return null;
        }
    }

    /// <summary>F10 — repair a damaged tool extraction.</summary>
    internal static class ToolRepair
    {
        /// <summary>True when a file on disk does not match the embedded copy.</summary>
        internal static bool Damaged(string filePath, string expectedSha256)
        {
            try
            {
                if (!System.IO.File.Exists(filePath)) return true;
                if (string.IsNullOrWhiteSpace(expectedSha256)) return false;
                using (var sha = SHA256.Create())
                using (var stream = System.IO.File.OpenRead(filePath))
                {
                    var actual = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty);
                    return !string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch { return true; }
        }
    }

    /// <summary>F11 — partition sizes from 'getvar partition-size:NAME'.</summary>
    internal static class PartitionMap
    {
        /// <summary>Name to size in bytes. Input is raw getvar text.</summary>
        internal static IDictionary<string, long> Parse(string text)
        {
            var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(text)) return map;
            foreach (var raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim();
                if (!line.StartsWith("partition-size:", StringComparison.OrdinalIgnoreCase)) continue;
                var body = line.Substring("partition-size:".Length);
                var colon = body.LastIndexOf(':');
                if (colon <= 0) continue;
                var name = body.Substring(0, colon).Trim();
                var hex = body.Substring(colon + 1).Trim().Replace("0x", "");
                if (name.Length == 0) continue;
                long value;
                if (long.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value) && value > 0)
                    map[name] = value;
            }
            return map;
        }

        /// <summary>A plain size a person can read.</summary>
        internal static string Human(long bytes)
        {
            if (bytes <= 0) return "unknown";
            if (bytes >= 1024L * 1024 * 1024) return (bytes / (1024.0 * 1024 * 1024)).ToString("0.#", CultureInfo.InvariantCulture) + " GB";
            if (bytes >= 1024L * 1024) return (bytes / (1024.0 * 1024)).ToString("0.#", CultureInfo.InvariantCulture) + " MB";
            return (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB";
        }
    }

    /// <summary>F2 — continue a failed run from the partition that failed.</summary>
    internal static class ResumePlan
    {
        /// <summary>
        /// The remaining partitions, in plan order, starting at the first one
        /// that is not in the landed list. Null when nothing is left.
        /// </summary>
        internal static IReadOnlyList<string> Remaining(IEnumerable<string> plan, IEnumerable<string> landed)
        {
            var done = new HashSet<string>(landed ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            var left = (plan ?? Enumerable.Empty<string>())
                .Where(p => !string.IsNullOrWhiteSpace(p) && !done.Contains(p)).ToList();
            return left.Count == 0 ? null : left;
        }
    }

    /// <summary>F12 — compare a partition read back from the phone.</summary>
    internal static class ReadBackVerify
    {
        internal const string Match = "MATCH";
        internal const string Mismatch = "MISMATCH";
        internal const string Cannot = "CANNOT VERIFY";

        /// <summary>
        /// The verdict for one partition. A device that refuses 'fastboot fetch'
        /// prints FAILED or "not supported", and that is not a mismatch.
        /// </summary>
        internal static string Judge(string expectedSha256, string fetchedText)
        {
            if (string.IsNullOrWhiteSpace(expectedSha256)) return Cannot;
            var text = fetchedText ?? string.Empty;
            if (text.Length == 0) return Cannot;
            if (text.IndexOf("not supported", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("FAILED", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("unknown command", StringComparison.OrdinalIgnoreCase) >= 0 ||
                ToolOutput.TimedOut(text))
                return Cannot;
            var actual = PastedHash.Parse(text);
            if (actual == null) return Cannot;
            return PastedHash.Matches(expectedSha256, actual) ? Match : Mismatch;
        }
    }

    /// <summary>F9 — the notice when a long run ends while the window is small.</summary>
    internal static class CompletionNotice
    {
        /// <summary>
        /// The one-line text for the notice. A failed run never says "done".
        /// </summary>
        internal static string Text(string outcome, string detail)
        {
            var body = string.IsNullOrWhiteSpace(detail) ? outcome : outcome + ": " + detail.Trim();
            switch ((outcome ?? string.Empty).Trim().ToUpperInvariant())
            {
                case "SUCCESS": return "Flash finished. " + (string.IsNullOrWhiteSpace(detail) ? "The phone can be unplugged." : detail.Trim());
                case "FAILED": return "Flash FAILED. " + (string.IsNullOrWhiteSpace(detail) ? "Open SR Flasher for the reason." : detail.Trim());
                case "CANCELLED": return "Flash stopped. " + (string.IsNullOrWhiteSpace(detail) ? "Nothing else was written." : detail.Trim());
                default: return body;
            }
        }
    }

    /// <summary>F11 — one line of the read-only partition map.</summary>
    public sealed class PartitionRow
    {
        public string Name { get; set; }
        public string Size { get; set; }
        public string Purpose { get; set; }
    }

    /// <summary>
    /// F11 — what each boot-chain partition is for. The sizes come from the
    /// phone; this list is the part a person needs to read the table.
    /// </summary>
    internal static class PartitionNotes
    {
        internal static readonly (string Name, string Purpose)[] Known =
        {
            ("boot", "Kernel and ramdisk of the current slot."),
            ("init_boot", "The generic ramdisk (Android 13 and newer)."),
            ("vendor_boot", "Vendor ramdisk and device tree pieces."),
            ("dtbo", "Device tree overlay for the panel and hardware."),
            ("recovery", "Recovery mode image, on phones without a boot ramdisk."),
            ("vbmeta", "Verified boot metadata. A wrong one stops the boot."),
            ("vbmeta_system", "Verified boot metadata for the system partitions."),
            ("userdata", "Your apps, photos and settings. Wiping erases it."),
            ("metadata", "Encryption and rollback metadata."),
        };

        internal static string PurposeOf(string name)
        {
            foreach (var note in Known)
                if (string.Equals(note.Name, name, StringComparison.OrdinalIgnoreCase))
                    return note.Purpose;
            return "Not part of the boot chain this app writes.";
        }
    }

    /// <summary>F3 and F6 — the text a saved report and a support report share.</summary>
    internal static class ReportText
    {
        /// <summary>Hide a serial and any long digit run: IMEI, phone number, account id.</summary>
        internal static string Redact(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            var redacted = Regex.Replace(text, @"\b\d{14,17}\b", "***");
            redacted = Regex.Replace(redacted,
                @"\b(serial(?:no|number)?\s*[:=]\s*)([A-Za-z0-9]{6,})",
                "$1***", RegexOptions.IgnoreCase);
            redacted = Regex.Replace(redacted,
                @"\b(adb|fastboot)\s+-s\s+[""']?[A-Za-z0-9._-]{6,}[""']?",
                m => m.Groups[1].Value + " -s ***");
            return redacted;
        }

        /// <summary>One row for the HISTORY page, or null when the report has no date.</summary>
        internal static SessionRow Row(string fileName, string text)
        {
            var row = new SessionRow { File = fileName };
            foreach (var raw in (text ?? string.Empty).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim();
                var split = line.IndexOf(':');
                if (split <= 0) continue;
                var key = line.Substring(0, split).Trim().ToLowerInvariant();
                var value = line.Substring(split + 1).Trim();
                if (key == "date") row.Date = value;
                else if (key == "device") row.Device = value;
                else if (key == "rom") row.Rom = value;
                else if (key == "result" || key == "outcome") row.Outcome = value;
                else if (key == "duration") row.Duration = value;
            }
            return string.IsNullOrWhiteSpace(row.Date) && string.IsNullOrWhiteSpace(row.Rom) ? null : row;
        }
    }

    public sealed class SessionRow
    {
        public string Date { get; set; }
        public string Device { get; set; }
        public string Rom { get; set; }
        public string Outcome { get; set; }
        public string Duration { get; set; }
        public string File { get; set; }

        public string SummaryText => Summary();

        internal string Summary()
        {
            var bits = new List<string>();
            if (!string.IsNullOrWhiteSpace(Date)) bits.Add(Date);
            if (!string.IsNullOrWhiteSpace(Device)) bits.Add(Device);
            if (!string.IsNullOrWhiteSpace(Rom)) bits.Add(Rom);
            if (!string.IsNullOrWhiteSpace(Outcome)) bits.Add(Outcome);
            if (!string.IsNullOrWhiteSpace(Duration)) bits.Add(Duration);
            return bits.Count == 0 ? File : string.Join("  ·  ", bits);
        }
    }
}
