using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace SRFlasher.Utilities
{
    /// <summary>
    /// Decisions shared by the device monitor, the flash service and the offline
    /// tests. Everything here is a pure function of its arguments — no process
    /// launches, no UI — so behaviours that would otherwise need a real phone to
    /// observe can be asserted in milliseconds.
    /// </summary>
    public static class DeviceStateRules
    {
        // Mode names exchanged with FlashService.DetectModeAsync.
        public const string ModeAdbSystem = "AdbSystem";
        public const string ModeAdbRecovery = "AdbRecovery";
        /// <summary>adb lists the device as "device", but its shell is closed.</summary>
        public const string ModeAdbRecoveryNoShell = "AdbRecoveryNoShell";
        public const string ModeSideload = "Sideload";
        public const string ModeUnauthorized = "Unauthorized";

        /// <summary>
        /// One state column of 'adb devices' -> the mode the app reports.
        /// Returns null for states this app does not act on.
        /// </summary>
        public static string ClassifyAdbState(string adbState, bool shellAnswers)
        {
            var state = (adbState ?? string.Empty).Trim().ToLowerInvariant();
            switch (state)
            {
                case "sideload":
                case "sideload-auth":
                    return ModeSideload;
                case "recovery":
                    return ModeAdbRecovery;
                case "unauthorized":
                    return ModeUnauthorized;
                case "device":
                    // A recovery adbd reports "device" while every shell command
                    // fails with "error: closed": after a data format it holds no
                    // trusted host key, and this recovery offers no prompt to
                    // grant one. Reporting that as a booted system announced a
                    // finished install while the phone was still restarting.
                    return shellAnswers ? ModeAdbSystem : ModeAdbRecoveryNoShell;
                default:
                    return null;
            }
        }

        /// <summary>
        /// The flash cover belongs to work happening on the phone: an active
        /// write, or the stage-1 reboot wait. At stage 2 (90%) the package is
        /// applied and the phone owns the next step, so the cover drops — it
        /// used to stay up with the transfer animation still running.
        /// </summary>
        public static bool OverlayVisible(bool isFlashing, int payloadStage, bool waitingRecovery)
            => (isFlashing && payloadStage < 2) || waitingRecovery;

        /// <summary>Headline for the flash cover; never calls a delivered package "flashing".
        /// A short operation (reboot, wipe, backup) can pass its own headline so the
        /// cover matches what the user clicked instead of the generic flash title.</summary>
        public static string OverlayTitle(bool isFlashing, int payloadStage, bool waitingRecovery,
            string customTitle = null)
        {
            if (!string.IsNullOrEmpty(customTitle)) return customTitle;
            if (isFlashing && payloadStage < 2) return "FLASHING IN PROGRESS";
            // A delivered package is not an installed one: the recovery applies
            // it and switches the slot afterwards, and says so only on its own
            // screen. Calling it "ROM INSTALLED" here announced a finished
            // install that then bootlooped twice.
            if (payloadStage >= 2) return "PACKAGE DELIVERED — INSTALLER RUNNING ON THE PHONE";
            if (payloadStage == 1 || waitingRecovery) return "STAGE 1 COMPLETE — WAITING FOR RECOVERY";
            return "FLASHING IN PROGRESS";
        }

        /// <summary>
        /// "serving: 'rom.zip'  (~42%)" -> 42. adb prints that line as it feeds
        /// the phone; -1 means the line carries no transfer percentage.
        /// </summary>
        public static int ParseSideloadPercent(string line)
        {
            if (string.IsNullOrEmpty(line)) return -1;
            var match = Regex.Match(line, @"\(\s*~?\s*(?<pct>\d{1,3})\s*%\s*\)");
            if (!match.Success) return -1;
            int percent;
            if (!int.TryParse(match.Groups["pct"].Value, out percent)) return -1;
            return percent < 0 || percent > 100 ? -1 : percent;
        }

        /// <summary>The detected mode is sideload (case-insensitive, trimmed).</summary>
        public static bool IsSideloadMode(string detectedMode) =>
            string.Equals((detectedMode ?? string.Empty).Trim(), ModeSideload, StringComparison.OrdinalIgnoreCase);

        /// <summary>On-screen guidance when recovery's adb is still unauthorized.</summary>
        public const string SideloadUnauthorizedStepText =
            "Waiting for sideload — accept the USB debugging prompt on the phone. " +
            "If no prompt appears, leave 'Apply from ADB' and enter it again.";

        public const string SideloadUnauthorizedGuidance =
            "Phone is connected but not authorized — accept the USB debugging prompt on the phone. " +
            "If no prompt appears, go back and choose 'Apply update from ADB' again.";

        /// <summary>
        /// The honest end-of-wait error: an unauthorized phone gets its own
        /// message instead of being misdiagnosed as a recovery without adb.
        /// </summary>
        public static string SideloadTimeoutMessage(string expected, string lastDetected, bool sawUnauthorized)
        {
            var last = string.IsNullOrWhiteSpace(lastDetected) ? "no device" : lastDetected.Trim();
            if (sawUnauthorized || string.Equals(last, ModeUnauthorized, StringComparison.OrdinalIgnoreCase))
            {
                return "Device stayed unauthorized for 90 seconds — accept the USB debugging prompt on the phone " +
                    "(if no prompt appears, leave 'Apply from ADB' and enter it again), then retry. Nothing was written.";
            }
            return "Device did not reach " + expected + " mode within 90 seconds — it reported '" + last +
                "' the whole time. If the phone is back on its home screen, this recovery has no adb: boot " +
                "TWRP/OrangeFox, open 'Apply update from ADB', then retry. Nothing was written.";
        }

        /// <summary>Only log a slot-wait cancellation when a wait was really active.</summary>
        public static bool ShouldLogSlotWaitCancel(bool waitWasActive, string reason) =>
            waitWasActive && !string.IsNullOrWhiteSpace(reason);

        /// <summary>
        /// The serial the monitor must keep while an operation/session owns a
        /// phone. Empty when no session is active (the monitor may follow the
        /// connected device normally).
        /// </summary>
        public static string SessionLockedSerial(bool isFlashing, bool payloadSessionActive,
            bool waitingRecovery, bool standaloneUpdatePending, string currentSerial)
        {
            if (!isFlashing && !payloadSessionActive && !waitingRecovery && !standaloneUpdatePending)
                return string.Empty;
            return (currentSerial ?? string.Empty).Trim();
        }

        public static bool SerialMatches(string a, string b)
        {
            var left = (a ?? string.Empty).Trim();
            var right = (b ?? string.Empty).Trim();
            return left.Length > 0 && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Human-readable slot check after an update; null when either slot is
        /// unknown. Used by the post-boot report/log.
        /// </summary>
        public static string SlotTransitionNote(string preSlot, string postSlot)
        {
            var pre = NormalizeSlotName(preSlot);
            var post = NormalizeSlotName(postSlot);
            if (pre == null || post == null) return null;
            if (string.Equals(pre, post, StringComparison.OrdinalIgnoreCase))
                return "Active slot is still " + post.ToUpperInvariant() +
                    " after the update — it did not change from before the install.";
            return "Active slot changed from " + pre.ToUpperInvariant() + " to " + post.ToUpperInvariant() +
                " after the update.";
        }

        private static string NormalizeSlotName(string slot)
        {
            var s = (slot ?? string.Empty).Trim().TrimStart('_').ToLowerInvariant();
            return s == "a" || s == "b" ? s : null;
        }

        /// <summary>What one 'adb sideload' run proved, from its exit code and output.</summary>
        public enum SideloadOutcome
        {
            /// <summary>adb fed the phone the whole package ("Total xfer" above 0x).</summary>
            Delivered,
            /// <summary>The phone closed the link, or adb failed: nothing was applied.</summary>
            Rejected,
            /// <summary>The run ended with no yes and no no.</summary>
            Unconfirmed
        }

        /// <summary>
        /// The only install verdict the app can read by itself. 'adb sideload'
        /// ends with "Total xfer: N.NNx" when the phone took every byte, and
        /// with "failed to read command" (exit 1) when the recovery aborts the
        /// package. Anything else is not a result.
        /// </summary>
        public static SideloadOutcome ClassifySideloadOutcome(int exitCode, string output)
        {
            var text = output ?? string.Empty;
            var lower = text.ToLowerInvariant();

            // The recovery drops the USB link when it refuses the package or
            // stops part-way through it.
            foreach (var marker in new[]
            {
                "failed to read command", "connection reset", "protocol fault",
                "error: closed", "cannot read", "failed to read"
            })
            {
                if (lower.IndexOf(marker, StringComparison.Ordinal) >= 0)
                    return SideloadOutcome.Rejected;
            }

            if (exitCode != 0)
                return SideloadOutcome.Rejected;

            var match = Regex.Match(text, @"Total xfer:\s*(?<factor>[\d.]+)x", RegexOptions.IgnoreCase);
            if (!match.Success)
                return SideloadOutcome.Unconfirmed;

            double factor;
            if (!double.TryParse(match.Groups["factor"].Value, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out factor))
                return SideloadOutcome.Unconfirmed;

            return factor > 0 ? SideloadOutcome.Delivered : SideloadOutcome.Rejected;
        }

        /// <summary>
        /// The base a build fingerprint belongs to:
        /// "POCO/onyx_global/onyx:15/AQ3A.250226.002/OS3.0.7.0.WOLMIXM:user/release-keys"
        /// -> "15/AQ3A.250226.002/OS3.0.7.0.WOLMIXM" (release + build id + base OS).
        /// null when the string is not a fingerprint.
        /// </summary>
        public static string FingerprintBase(string fingerprint)
        {
            var value = (fingerprint ?? string.Empty).Trim();
            if (value.Length == 0) return null;
            var parts = value.Split(':');
            if (parts.Length < 3) return null;
            var basePart = parts[1].Trim();
            return basePart.Length == 0 ? null : basePart;
        }

        /// <summary>
        /// Do the phone and the package come from different ROM bases? null when
        /// either side cannot be read, so an unknown never turns into a warning.
        /// </summary>
        public static bool? RomBaseDiffers(string phoneFingerprint, string packageFingerprint)
        {
            var phoneBase = FingerprintBase(phoneFingerprint);
            var packageBase = FingerprintBase(packageFingerprint);
            if (phoneBase == null || packageBase == null) return null;
            return !string.Equals(phoneBase, packageBase, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The ROM's own name, taken from the leading letters of a ROM version
        /// string or a package file name: "ResurrectedRemix-20261207-OFFICIAL-onyx"
        /// -> "ResurrectedRemix", "CloverProject-4.2-...zip" -> "CloverProject".
        /// null when the name has fewer than five leading letters (a stock build
        /// id like 'CP2A.260605.016 release-keys' names no ROM).
        /// </summary>
        public static string RomFamilyToken(string name)
        {
            var value = (name ?? string.Empty).Trim();
            if (value.Length == 0) return null;
            // A path is not a name: keep the last component.
            var slash = value.LastIndexOfAny(new[] { '/', '\\' });
            if (slash >= 0 && slash < value.Length - 1) value = value.Substring(slash + 1);

            var letters = new System.Text.StringBuilder();
            foreach (var ch in value)
            {
                if (char.IsLetter(ch)) letters.Append(ch);
                else break;
            }
            // A stock build id ('CP2A.260605.016 release-keys' on this POCO F7)
            // leaves two letters that name no ROM. Short runs are not a name, and
            // an unknown must never raise a warning.
            return letters.Length < 5 ? null : letters.ToString();
        }

        /// <summary>
        /// A word that names a build system, not a ROM: 'lineage_onyx-user' says
        /// the phone runs a Lineage-based build but not WHICH ROM. Such a word
        /// can never prove a different ROM, so it stays 'unknown'.
        /// </summary>
        private static bool IsGenericRomName(string token) =>
            string.Equals(token, "lineage", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(token, "aosp", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(token, "android", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(token, "generic", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Two names are the same ROM when one is a prefix of the other: the
        /// phone reports 'clover_onyx-user' from ro.build.flavor while the
        /// package is 'CloverProject-4.2-...zip', and both name Clover.
        /// </summary>
        private static bool SameRomFamily(string a, string b)
        {
            if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
            var longer = a.Length >= b.Length ? a : b;
            var shorter = a.Length >= b.Length ? b : a;
            return shorter.Length >= 5 &&
                longer.StartsWith(shorter, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Does this identity string actually name a ROM family? A stock build
        /// id and a bare build-system flavor ('lineage_onyx-user') do not, so a
        /// caller with a cached name must keep using the cache.
        /// </summary>
        public static bool NamesRomFamily(string identity)
        {
            var token = RomFamilyToken(identity);
            return token != null && !IsGenericRomName(token);
        }

        /// <summary>
        /// The ROM's own name as the phone reports it, best candidate first. A
        /// Lineage-family ROM sets ro.lineage.display.version
        /// ('ResurrectedRemix-20261207-OFFICIAL-onyx'), RR also sets
        /// ro.rr.display.version, and a ROM with neither still names itself in
        /// ro.build.flavor ('clover_onyx-user'). The stock display id
        /// ('CP2A.260605.016 release-keys') is the last resort — it names no ROM,
        /// so callers read that as unknown.
        /// A flavor that starts with the DEVICE codename ('onyx-user') names the
        /// phone, not the ROM, and is skipped.
        /// </summary>
        public static string RomIdentityFromProps(string lineageDisplay, string rrDisplay,
            string modversion, string flavor, string displayId, string deviceCodename = null)
        {
            var candidates = new[] { lineageDisplay, rrDisplay, modversion, flavor, displayId };
            foreach (var candidate in candidates)
            {
                var value = (candidate ?? string.Empty).Trim();
                if (value.Length == 0) continue;
                var token = RomFamilyToken(value);
                if (token == null) continue;            // 'rr', a stock build id: no ROM name
                if (IsGenericRomName(token)) continue;  // 'lineage' names a base, not a ROM
                if (!string.IsNullOrWhiteSpace(deviceCodename) &&
                    token.Equals(deviceCodename.Trim(), StringComparison.OrdinalIgnoreCase))
                    continue;
                return value;
            }
            // Nothing names a ROM. The stock display id is still the best known
            // value; callers treat it as unknown instead of a mismatch. It comes
            // before the skipped candidates, because a device-name flavor
            // ('onyx-user') says less than the build id.
            var display = (displayId ?? string.Empty).Trim();
            if (display.Length > 0) return display;
            foreach (var candidate in candidates)
            {
                var value = (candidate ?? string.Empty).Trim();
                if (value.Length > 0) return value;
            }
            return null;
        }

        /// <summary>
        /// Is the ROM running on the phone a different one from this package?
        /// Custom ROMs often keep the stock build fingerprint, so the base
        /// comparison alone cannot see RR -> Clover; the names can. null when
        /// either side is unreadable, or when the phone's name is only a build
        /// system ('lineage') that proves nothing.
        /// </summary>
        public static bool? RomFamiliesDiffer(string phoneBuildId, string packageFileName)
        {
            var phone = RomFamilyToken(phoneBuildId);
            var package = RomFamilyToken(packageFileName);
            if (phone == null || package == null) return null;
            if (IsGenericRomName(phone) || IsGenericRomName(package)) return null;
            return !SameRomFamily(phone, package);
        }

        /// <summary>
        /// The DEVICE tab draws its table of values only while a device is
        /// connected. Disconnected it must show its NO DEVICE card instead of a
        /// table of "(unknown)" placeholders, which reads as broken data.
        /// </summary>
        public static bool ShowDashboardRows(bool deviceConnected) => deviceConnected;

        /// <summary>
        /// The slot chip in THE PLAN. With no device the app knows nothing about
        /// A/B, so the chip says so instead of claiming a single-slot phone.
        /// </summary>
        public static string PlanSlotChip(bool deviceConnected, bool isAbDevice, bool payloadOta, string activeSlot)
        {
            if (!deviceConnected) return "SLOT: CANNOT TELL";
            if (!isAbDevice) return "NO A/B SLOTS";
            if (payloadOta) return "STAGE 2: INACTIVE SLOT, THEN SWITCH";
            return "SLOT: " + (activeSlot == "A" ? "A" : activeSlot == "B" ? "B" : "UNKNOWN");
        }

        /// <summary>"slot-unbootable:b: yes" -> true; unreadable -> null.</summary>
        public static bool? ParseSlotUnbootable(string fastbootOutput, string slot)
        {
            var match = Regex.Match(fastbootOutput ?? string.Empty,
                @"slot-unbootable:\s*_?" + Regex.Escape((slot ?? string.Empty).Trim()) + @":\s*(yes|no)",
                RegexOptions.IgnoreCase);
            if (!match.Success) return null;
            return match.Groups[1].Value.Equals("yes", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>"slot-retry-count:a: 5" -> 5; unreadable -> null.</summary>
        public static int? ParseSlotRetryCount(string fastbootOutput, string slot)
        {
            var match = Regex.Match(fastbootOutput ?? string.Empty,
                @"slot-retry-count:\s*_?" + Regex.Escape((slot ?? string.Empty).Trim()) + @":\s*(\d+)",
                RegexOptions.IgnoreCase);
            if (!match.Success) return null;
            int value;
            return int.TryParse(match.Groups[1].Value, out value) ? value : (int?)null;
        }

        /// <summary>
        /// "A bootable, retry 5 · B UNBOOTABLE, retry 0" — null when the
        /// bootloader answered neither question (non-A/B devices do not).
        /// </summary>
        public static string DescribeSlotHealth(
            bool? aUnbootable, int? aRetries, bool? bUnbootable, int? bRetries)
        {
            var parts = new List<string>();
            var a = DescribeOne("A", aUnbootable, aRetries);
            var b = DescribeOne("B", bUnbootable, bRetries);
            if (a != null) parts.Add(a);
            if (b != null) parts.Add(b);
            return parts.Count == 0 ? null : string.Join(" · ", parts);
        }

        private static string DescribeOne(string slot, bool? unbootable, int? retries)
        {
            if (unbootable == null && retries == null) return null;
            var fields = new List<string>();
            if (unbootable == true) fields.Add("UNBOOTABLE");
            else if (unbootable == false) fields.Add("bootable");
            if (retries.HasValue) fields.Add("retry " + retries.Value);
            return slot + " " + string.Join(", ", fields);
        }
    }
}
