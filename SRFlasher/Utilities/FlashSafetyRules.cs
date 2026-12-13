using System;
using System.Collections.Generic;
using System.Linq;
using SRFlasher.Services;

namespace SRFlasher.Utilities
{
    /// <summary>
    /// Verdict for a wipe command. 'fastboot -w' prints no FAILED line when the
    /// timeout kills it, so the process result — not the text — decides. A
    /// half-finished wipe reported as complete costs userdata and leaves a
    /// phone that cannot boot.
    /// </summary>
    internal static class WipeOutcome
    {
        /// <summary>
        /// 'fastboot -w' prints this on an A/B phone, which has no cache
        /// partition. The code logs it as expected, so the verdict must not
        /// read the word "failed" from it and refuse a wipe that finished.
        /// </summary>
        internal const string BenignNoCacheLine = "partition not found: cache";

        /// <summary>Drop the known-benign no-cache lines before the verdict.</summary>
        internal static string WithoutBenignLines(string output)
        {
            if (string.IsNullOrEmpty(output)) return string.Empty;
            var kept = new List<string>();
            foreach (var line in output.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None))
            {
                if (line.IndexOf(BenignNoCacheLine, StringComparison.OrdinalIgnoreCase) >= 0) continue;
                kept.Add(line);
            }
            return string.Join(Environment.NewLine, kept);
        }

        /// <summary>
        /// True only when the tool ran to the end and printed no failure word.
        /// A timeout is never a completed wipe.
        /// </summary>
        internal static bool Completed(string output, bool timedOut)
        {
            if (timedOut) return false;
            var lower = (output ?? string.Empty).ToLowerInvariant();
            return !lower.Contains("failed") && !lower.Contains("error");
        }

        /// <summary>The last lines the tool printed, for the failure message.</summary>
        internal static string LastLines(string output, int count = 3)
        {
            var lines = (output ?? string.Empty)
                .Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0)
                .ToList();
            if (lines.Count == 0) return "(the tool printed nothing)";
            return string.Join(" | ", lines.Skip(Math.Max(0, lines.Count - count)));
        }

        /// <summary>Plain failure text that names what happened and quotes the tool.</summary>
        internal static string FailureMessage(string what, string output, bool timedOut)
        {
            var head = timedOut
                ? "The " + what + " did not finish in time, so it is NOT confirmed."
                : "The " + what + " failed.";
            return head + " Last output: " + LastLines(output);
        }
    }

    /// <summary>
    /// Verdict for the twrp CLI's 'format data'. The most destructive action
    /// in the app must not report success when the CLI printed nothing: that
    /// means the command may not have run at all.
    /// </summary>
    internal static class TwrpFormatOutcome
    {
        internal static bool Failed(string output)
        {
            var text = output ?? string.Empty;
            var lower = text.ToLowerInvariant();
            return lower.Contains("failed") || text.Contains("E:") ||
                   lower.Contains("error") || lower.Contains("unable");
        }

        /// <summary>True only for a clean, non-empty answer.</summary>
        internal static bool Confirmed(string output)
        {
            var text = (output ?? string.Empty).Trim();
            return text.Length > 0 && !Failed(text);
        }
    }

    /// <summary>
    /// The record of what a run actually wrote. A failure half way through a
    /// flash must name the partitions that did land, or the user reflashes the
    /// whole set on top of a partly written one.
    /// </summary>
    internal static class FlashRunRecord
    {
        internal const string ReflashLine = "Reflash the rest when the phone is back.";

        internal static string Describe(IEnumerable<string> written)
        {
            var list = Distinct(written);
            if (list.Count == 0) return string.Empty;
            return "These partitions were written: " + string.Join(", ", list) + ". " + ReflashLine;
        }

        /// <summary>
        /// Attach the record to a result and add the plain sentence to its
        /// message. A run that wrote nothing is left exactly as it was.
        /// </summary>
        internal static FlashResult Decorate(FlashResult result, IEnumerable<string> written)
        {
            if (result == null) return null;
            var list = Distinct(written);
            result.WrittenPartitions = list;
            var line = Describe(list);
            if (line.Length == 0) return result;
            var head = string.IsNullOrEmpty(result.Message) ? string.Empty : result.Message.TrimEnd() + " ";
            result.Message = head + line;
            return result;
        }

        private static List<string> Distinct(IEnumerable<string> written)
        {
            var list = new List<string>();
            if (written == null) return list;
            foreach (var p in written)
            {
                if (string.IsNullOrWhiteSpace(p)) continue;
                if (!list.Contains(p)) list.Add(p);
            }
            return list;
        }
    }

    /// <summary>
    /// Battery gate. adb reports a percentage; the bootloader reports
    /// millivolts, and a phone that is already in fastboot used to get a log
    /// line only. A phone that loses power mid-write can be left unbootable.
    /// </summary>
    internal static class BatteryGate
    {
        internal const int MinimumFastbootMillivolts = 3500;

        internal enum Verdict { Ok, Unknown, TooLow }

        internal static Verdict FastbootVerdict(int? millivolts, bool allowBelowMinimum)
        {
            if (!millivolts.HasValue) return Verdict.Unknown;
            if (millivolts.Value >= MinimumFastbootMillivolts) return Verdict.Ok;
            return allowBelowMinimum ? Verdict.Ok : Verdict.TooLow;
        }

        internal static string TooLowMessage(int millivolts)
        {
            return "Battery too low to flash: the bootloader reports " + millivolts +
                   " mV and the minimum is " + MinimumFastbootMillivolts +
                   " mV. Charge the phone and try again — nothing was written.";
        }

        internal static string TooLowDetail(int millivolts)
        {
            return "A phone that loses power mid-write can be left unbootable, so the flash was refused " +
                   "before any write. Charge it above the minimum, reconnect it in the bootloader and run " +
                   "the flash again.";
        }
    }

    /// <summary>
    /// The typed word that guards a data wipe. A CLEAN flash erases the same
    /// data as WIPE DATA, so it asks for the same word and says the same thing
    /// about what is lost.
    /// </summary>
    internal static class WipeConfirmation
    {
        internal const string Word = "WIPE";

        internal const string DataLossLine =
            "This erases userdata AND cache (fastboot -w). Apps, photos and settings are gone and CANNOT be recovered.";

        internal const string LastChanceLine = "Last chance — really erase everything on the device?";

        internal const string NoUndoLine = "There is no undo and no recovery.";

        internal static bool RequiresTypedWord(bool cleanFlash)
        {
            return cleanFlash;
        }
    }
}
