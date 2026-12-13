using System;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace SRFlasher.Utilities
{
    /// <summary>
    /// Does the image fit the partition? fastboot only says FAILED after it has
    /// already started writing, so the size is read with
    /// 'getvar partition-size:&lt;part&gt;' and compared before the first byte.
    /// A sparse image is skipped: its header size is not the written size.
    /// </summary>
    internal static class PartitionFitRules
    {
        internal enum Verdict { Unknown, Fits, TooSmall }

        /// <summary>
        /// Reads the size out of "partition-size:boot_a: 0x4000000" or
        /// "(bootloader) partition-size:boot_a: 0x4000000". Null when the
        /// bootloader did not answer in a shape this app understands.
        /// </summary>
        internal static long? ParsePartitionSize(string output)
        {
            if (string.IsNullOrWhiteSpace(output)) return null;
            var match = Regex.Match(output,
                @"partition-size[^\r\n]*?[:=]\s*(0x[0-9a-fA-F]+|\d+)",
                RegexOptions.IgnoreCase);
            if (!match.Success) return null;

            var text = match.Groups[1].Value;
            long value;
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return long.TryParse(text.Substring(2), NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture, out value) ? value : (long?)null;
            return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
                ? value : (long?)null;
        }

        /// <summary>True for an Android sparse image (magic 0xED26FF3A, little endian).</summary>
        internal static bool IsSparse(string imagePath)
        {
            try
            {
                using (var fs = File.OpenRead(imagePath))
                {
                    var header = new byte[4];
                    if (fs.Read(header, 0, 4) < 4) return false;
                    return header[0] == 0x3A && header[1] == 0xFF &&
                           header[2] == 0x26 && header[3] == 0xED;
                }
            }
            catch
            {
                return false;
            }
        }

        internal static Verdict Evaluate(long imageBytes, long? partitionBytes, bool sparse)
        {
            if (sparse) return Verdict.Unknown;
            if (!partitionBytes.HasValue || partitionBytes.Value <= 0) return Verdict.Unknown;
            if (imageBytes <= 0) return Verdict.Unknown;
            return imageBytes <= partitionBytes.Value ? Verdict.Fits : Verdict.TooSmall;
        }

        internal static string TooSmallMessage(string partition, long imageBytes, long partitionBytes)
        {
            return "The image does not fit the '" + partition + "' partition: the image is " +
                   Megabytes(imageBytes) + " MB and the partition is " + Megabytes(partitionBytes) +
                   " MB. Nothing was written — pick the image built for this device.";
        }

        private static string Megabytes(long bytes)
        {
            return (bytes / (1024.0 * 1024.0)).ToString("0.#", CultureInfo.InvariantCulture);
        }
    }
}
