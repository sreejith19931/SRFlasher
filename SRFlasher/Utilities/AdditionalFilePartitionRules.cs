using System;
using System.Collections.Generic;
using System.Linq;

namespace SRFlasher.Utilities
{
    /// <summary>
    /// ADDITIONAL FILES writes a dropped image to the partition its file name
    /// names. Everywhere else in the app the partition set is gated; this is
    /// the one free-form path, so it gets a short allowlist. Any other name
    /// (persist, super, bootloader, ...) needs a typed confirmation that names
    /// the partition.
    /// </summary>
    internal static class AdditionalFilePartitionRules
    {
        // Boot-chain partitions this app may write. persist and the
        // bootloader are deliberately left out: a wrong write there can
        // destroy device identity or brick the phone.
        private static readonly string[] Allowed =
        {
            "boot", "init_boot", "vendor_boot", "dtbo", "recovery", "vbmeta"
        };

        internal static bool IsAllowlisted(string partition)
        {
            if (string.IsNullOrWhiteSpace(partition)) return false;
            var name = partition.Trim();
            return Allowed.Any(p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase));
        }

        internal static bool NeedsTypedConfirm(string partition)
        {
            return !IsAllowlisted(partition);
        }

        /// <summary>The word the user types: the partition name(s), in order.</summary>
        internal static string ConfirmWord(IEnumerable<string> partitions)
        {
            var list = (partitions ?? Enumerable.Empty<string>())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p.Trim().ToLowerInvariant())
                .Distinct()
                .ToList();
            return string.Join(",", list);
        }

        internal static string ConfirmMessage(IEnumerable<string> partitions)
        {
            var list = (partitions ?? Enumerable.Empty<string>())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p.Trim().ToLowerInvariant())
                .Distinct()
                .ToList();
            return "This writes to " + string.Join(", ", list) + ", which is not on the boot-chain list " +
                   "(" + string.Join(", ", Allowed) + "). A wrong image on these partitions can leave the " +
                   "phone unbootable and CANNOT be undone here.\n\nOnly continue if you know what this " +
                   "partition holds and you have a backup.";
        }
    }
}
