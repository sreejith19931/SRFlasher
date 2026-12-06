using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace SRFlasher.Utilities
{
    /// <summary>
    /// The all-in-one build embeds the platform tools (adb, fastboot,
    /// payload-dumper-go) and the brand logos inside the exe as resources.
    /// On first launch they are written out to a per-user folder, so the
    /// user never unzips anything: download one exe, run it, done.
    /// Extraction is cheap when everything already matches (size check).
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
        /// Write every embedded tool/logo to the per-user folder when the
        /// file is missing or its size differs (e.g. a newer app version
        /// shipped updated tools). Never throws — the app still works with
        /// tools on PATH or a local tools folder.
        /// </summary>
        public static void EnsureExtracted(Services.LoggingService logger = null)
        {
            try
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
                        var fi = new FileInfo(target);
                        if (fi.Exists && fi.Length == expected)
                            continue; // already extracted, nothing to do
                        if (fi.Exists)
                        {
                            try { fi.IsReadOnly = false; } catch { }
                            fi.Delete();
                        }
                        using (var dst = File.Create(target))
                            src.CopyTo(dst);
                    }
                    logger?.Debug("Extracted bundled file: {File}", target);
                }
            }
            catch (Exception ex)
            {
                logger?.Debug("Bundled tool extraction skipped: {Message}", ex.Message);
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
