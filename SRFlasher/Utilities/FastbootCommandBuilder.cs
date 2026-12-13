using System;

namespace SRFlasher.Utilities
{
    /// <summary>
    /// Builds the exact adb/fastboot command lines the flash paths send.
    /// Pure and side-effect free, so the offline checks can assert every
    /// string without a phone. A change here changes what is written to a
    /// partition, which is why it is locked down by tests.
    /// </summary>
    public static class FastbootCommandBuilder
    {
        /// <summary>
        /// '-s "serial" ' for a USB device. A wireless TLS serial
        /// ('adb-<ip>-<port>-<id>') never matches a fastboot device, so it is
        /// dropped and the single connected phone is addressed instead.
        /// </summary>
        public static string SerialArg(string serial)
        {
            if (DropsSerial(serial)) return string.Empty;
            return "-s \"" + serial.Trim() + "\" ";
        }

        /// <summary>
        /// True when the command carries no -s. A wireless TLS serial and an
        /// empty serial both address "the single connected phone", so the
        /// caller must first check that only one phone is in fastboot.
        /// </summary>
        public static bool DropsSerial(string serial)
        {
            if (string.IsNullOrWhiteSpace(serial)) return true;
            return serial.Trim().StartsWith("adb-", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The partition a write targets: lowercase slot suffix, no suffix for
        /// an A-only device. fastboot rejects 'boot_A'.
        /// </summary>
        public static string TargetPartition(string partition, string slot)
        {
            if (string.IsNullOrWhiteSpace(slot)) return partition;
            return partition + "_" + slot.Trim().TrimStart('_').ToLowerInvariant();
        }

        public static string Flash(string serial, string partition, string imagePath, string slot) =>
            SerialArg(serial) + "flash \"" + TargetPartition(partition, slot) + "\" \"" + imagePath + "\"";

        public static string FlashVbmetaDisabled(string serial, string partition, string imagePath, string slot) =>
            SerialArg(serial) + "--disable-verity --disable-verification flash \"" +
            TargetPartition(partition, slot) + "\" \"" + imagePath + "\"";

        /// <summary>'fastboot -w' erases userdata and then rebuilds its filesystem.</summary>
        public static string FactoryWipe(string serial) => SerialArg(serial) + "-w";

        public static string SetActive(string serial, string slot) =>
            SerialArg(serial) + "--set-active=" + (slot ?? string.Empty).Trim().TrimStart('_').ToLowerInvariant();

        /// <summary>fastboot has no 'reboot system' target: a bare reboot boots the system.</summary>
        public static string Reboot(string serial, string target)
        {
            var verb = string.Equals(target, "system", StringComparison.OrdinalIgnoreCase) ||
                       string.IsNullOrWhiteSpace(target)
                ? "reboot"
                : "reboot " + target.Trim();
            return SerialArg(serial) + verb;
        }

        public static string Erase(string serial, string partition) =>
            SerialArg(serial) + "erase " + partition;

        public static string Fetch(string serial, string partition, string destination) =>
            SerialArg(serial) + "fetch " + partition + " \"" + destination + "\"";

        public static string GetVar(string serial, string variable) =>
            SerialArg(serial) + "getvar " + variable;

        public static string AdbShell(string serial, string command) =>
            string.IsNullOrWhiteSpace(serial) ? "shell " + command : "-s \"" + serial.Trim() + "\" shell " + command;

        public static string AdbReboot(string serial, string target) =>
            string.IsNullOrWhiteSpace(serial) ? "reboot " + target : "-s \"" + serial.Trim() + "\" reboot " + target;
    }
}
