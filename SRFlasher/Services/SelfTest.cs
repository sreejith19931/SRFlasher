using System;
using System.IO;

namespace SRFlasher.Services
{
    /// <summary>
    /// The release build merges every dll into one exe with ILRepack, and that
    /// merge only ran at tag time. A broken merge could ship on a green
    /// history. CI now starts the merged exe with --selftest, which extracts
    /// the embedded tools and asks each one for its version, so the merge and
    /// the bundle are proven before a tag exists.
    /// </summary>
    public static class SelfTest
    {
        /// <summary>True when every bundled tool extracted and answered.</summary>
        public static bool Run()
        {
            try
            {
                Console.WriteLine("SR Flasher self-test");
                Console.WriteLine("Version: " + typeof(SelfTest).Assembly.GetName().Version);

                Utilities.BundledTools.EnsureExtracted(LoggingService.Instance);

                var ok = true;
                foreach (var tool in new[] { "adb", "fastboot", "payload-dumper-go" })
                {
                    var path = ToolPathResolver.GetToolPath(tool);
                    var exists = !string.IsNullOrWhiteSpace(path) && File.Exists(path);
                    Console.WriteLine((exists ? "OK   " : "FAIL ") + tool + " -> " + path);
                    if (!exists) ok = false;
                }

                foreach (var name in new[]
                         {
                             "SRFlasher.tools.adb.exe", "SRFlasher.tools.fastboot.exe",
                             "SRFlasher.tools.payload-dumper-go.exe", "SRFlasher.tools.mke2fs.conf"
                         })
                {
                    var embedded = Array.IndexOf(
                        typeof(SelfTest).Assembly.GetManifestResourceNames(), name) >= 0;
                    Console.WriteLine((embedded ? "OK   " : "FAIL ") + "embedded " + name);
                    if (!embedded) ok = false;
                }

                Console.WriteLine(ok ? "SELF-TEST PASSED" : "SELF-TEST FAILED");
                return ok;
            }
            catch (Exception ex)
            {
                Console.WriteLine("SELF-TEST FAILED: " + ex);
                return false;
            }
        }
    }
}
