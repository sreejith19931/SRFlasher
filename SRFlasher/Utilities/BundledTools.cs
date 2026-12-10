using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;

namespace SRFlasher.Utilities
{
    /// <summary>
    /// The all-in-one build embeds the platform tools (adb, fastboot,
    /// payload-dumper-go) and the brand logos inside the exe as resources.
    /// On first launch they are written out to a per-user folder, so the
    /// user never unzips anything: download one exe, run it, done.
    /// Every file is checked against the embedded size and SHA-256, so a
    /// half-written adb.exe from a killed first run is replaced, not reused.
    /// </summary>
    public static class BundledTools
    {
        /// <summary>Per-user home for the embedded files.</summary>
        public static string BundledRoot => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SRFlasher", "Bundled");

        public static string BundledToolsDir => Path.Combine(BundledRoot, "tools");
        public static string BundledLogosDir => Path.Combine(BundledRoot, "Logos");

        /// <summary>
        /// Last extraction problem, or null when everything came out. The
        /// settings page shows this instead of hiding it in the debug log.
        /// </summary>
        public static string LastError { get; private set; }

        /// <summary>
        /// Write every embedded tool/logo to the per-user folder when the
        /// file is missing or differs (size or hash). One retry, then a
        /// recorded error. Never throws — the app still works with tools on
        /// PATH, but the user is told why the bundled copy is not in use.
        /// </summary>
        public static void EnsureExtracted(Services.LoggingService logger = null)
        {
            LastError = null;
            try
            {
                ExtractOnce(logger);
            }
            catch (Exception first)
            {
                // A Defender scan or a killed first run can hold a file for a
                // moment. Give it one short retry before reporting.
                logger?.Warning("Bundled tool extraction failed once ({Message}); retrying", first.Message);
                System.Threading.Thread.Sleep(400);
                try
                {
                    ExtractOnce(logger);
                }
                catch (Exception second)
                {
                    LastError = "The bundled adb/fastboot could not be written to " + BundledToolsDir +
                                " (" + second.Message + "). Allow this app in your antivirus, or delete that " +
                                "folder and restart. Tools on PATH are used meanwhile.";
                    logger?.Warning("Bundled tool extraction failed: {Message}", second.Message);
                }
            }
        }

        private static void ExtractOnce(Services.LoggingService logger)
        {
            var asm = Assembly.GetExecutingAssembly();
            foreach (var name in asm.GetManifestResourceNames())
            {
                // Embedded as "SRFlasher.tools.adb.exe" / "SRFlasher.Logos.poco.png".
                string targetDir;
                if (name.StartsWith("SRFlasher.tools.", StringComparison.OrdinalIgnoreCase))
                    targetDir = BundledToolsDir;
                else if (name.StartsWith("SRFlasher.Logos.", StringComparison.OrdinalIgnoreCase))
                    targetDir = BundledLogosDir;
                else
                    continue;

                Directory.CreateDirectory(targetDir);
                var sub = name.Substring("SRFlasher.".Length);           // "tools.adb.exe"
                var rel = sub.Substring(sub.IndexOf('.') + 1);           // "adb.exe"
                var target = Path.Combine(targetDir, rel);

                using (var src = asm.GetManifestResourceStream(name))
                {
                    if (src == null) continue;
                    var expected = src.Length;
                    var expectedHash = HashStream(src);
                    src.Position = 0;

                    var fi = new FileInfo(target);
                    if (fi.Exists && fi.Length == expected && HashFile(target) == expectedHash)
                        continue; // already extracted, byte for byte

                    if (fi.Exists)
                    {
                        try { fi.IsReadOnly = false; } catch { }
                        fi.Delete();
                    }
                    using (var dst = File.Create(target))
                        src.CopyTo(dst);

                    // Verify what landed on disk, not what we meant to write.
                    if (new FileInfo(target).Length != expected || HashFile(target) != expectedHash)
                        throw new IOException("Extracted file does not match the embedded copy: " + target);
                }
                logger?.Debug("Extracted bundled file: {File}", target);
            }
        }

        private static string HashStream(Stream stream)
        {
            using (var sha = SHA256.Create())
                return Convert.ToBase64String(sha.ComputeHash(stream));
        }

        private static string HashFile(string path)
        {
            try
            {
                using (var stream = File.OpenRead(path))
                    return HashStream(stream);
            }
            catch
            {
                return string.Empty;
            }
        }

        /// <summary>True when the embedded platform tools are present.</summary>
        public static bool HasEmbeddedTools()
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                foreach (var name in asm.GetManifestResourceNames())
                    if (name.StartsWith("SRFlasher.tools.", StringComparison.OrdinalIgnoreCase))
                        return true;
            }
            catch { }
            return false;
        }
    }
}
