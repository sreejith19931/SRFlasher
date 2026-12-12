using System;
using System.Linq;

namespace SRFlasher.Utilities
{
    /// <summary>
    /// The package-vs-device check as a pure rule, so every path that reaches a
    /// write can run it. A package built for another phone must be refused, and
    /// "cannot tell" is its own verdict, not a pass.
    /// </summary>
    internal static class PackageDeviceRules
    {
        internal enum Verdict { Match, Mismatch, CannotTell }

        internal static Verdict Judge(string[] packageDevices, string deviceCodename)
        {
            if (packageDevices == null || packageDevices.Length == 0) return Verdict.CannotTell;
            if (string.IsNullOrWhiteSpace(deviceCodename)) return Verdict.CannotTell;

            var device = deviceCodename.Trim();
            return packageDevices.Any(id => string.Equals((id ?? string.Empty).Trim(), device,
                StringComparison.OrdinalIgnoreCase))
                ? Verdict.Match
                : Verdict.Mismatch;
        }

        internal static string MismatchMessage(string[] packageDevices, string deviceCodename)
        {
            var devices = packageDevices == null || packageDevices.Length == 0
                ? "(no device named)"
                : string.Join(", ", packageDevices);
            return "This package is built for " + devices + ", but the connected device is " +
                   (string.IsNullOrWhiteSpace(deviceCodename) ? "(unknown)" : deviceCodename.Trim()) +
                   " — nothing was written.";
        }

        internal static string MismatchDetail()
        {
            return "Writing another device's package can hard-brick the phone. Use the package built for " +
                   "this device, and check the package name before you run the flash again.";
        }

        internal static string CannotTellLine(string[] packageDevices)
        {
            return packageDevices == null || packageDevices.Length == 0
                ? "[Device check] The package names no device — the device match could not be checked."
                : "[Device check] The device codename could not be read — the device match could not be checked.";
        }
    }
}
