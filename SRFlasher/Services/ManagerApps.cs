using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SRFlasher.Services
{
    /// <summary>
    /// The root-manager manager: knows where each root manager's official APK
    /// lives (GitHub releases) and which Android package names to look for on
    /// the phone. Pure logic (name matching, asset extraction) is testable;
    /// the network and adb parts are thin wrappers.
    /// </summary>
    internal static class ManagerApps
    {
        public sealed class ManagerApp
        {
            public string Name { get; }
            public string RepoOwner { get; }
            public string RepoName { get; }
            /// <summary>Exact package names to check for first.</summary>
            public string[] PackageHints { get; }
            /// <summary>Lowercase token to prefer in release asset names.</summary>
            public string ApkNameHint { get; }
            /// <summary>Token that also matches SPOOFED manager package names
            /// (KernelSU Next renames its package when the user asks it to).</summary>
            public string SpoofToken { get; }

            public ManagerApp(string name, string repoOwner, string repoName,
                string[] packageHints, string apkNameHint, string spoofToken)
            {
                Name = name;
                RepoOwner = repoOwner;
                RepoName = repoName;
                PackageHints = packageHints;
                ApkNameHint = apkNameHint;
                SpoofToken = spoofToken;
            }

            public string ReleasesPage =>
                "https://github.com/" + RepoOwner + "/" + RepoName + "/releases";
        }

        public static readonly ManagerApp Magisk = new ManagerApp(
            "Magisk", "topjohnwu", "Magisk",
            new[] { "com.topjohnwu.magisk" },
            "magisk", "magisk");

        public static readonly ManagerApp KernelSU = new ManagerApp(
            "KernelSU", "rifsxd", "KernelSU-Next",
            new[] { "com.rifsxd.ksunext", "com.rifsxd.kernelsu", "me.weishu.kernelsu" },
            "kernelsu", "kernelsu");

        public static readonly ManagerApp APatch = new ManagerApp(
            "APatch", "bmax121", "APatch",
            new[] { "com.bpatch.android.ui" },
            "apatch", "apatch");

        /// <summary>All known managers, in the order the picker shows them.</summary>
        public static readonly ManagerApp[] All = { KernelSU, Magisk, APatch };

        /// <summary>The manager by display name, or null.</summary>
        public static ManagerApp ByName(string name)
        {
            foreach (var app in All)
            {
                if (string.Equals(app.Name, name, StringComparison.OrdinalIgnoreCase))
                    return app;
            }
            return null;
        }

        /// <summary>
        /// The manager whose patched image is staged — routed from the same
        /// name language the root confirm dialog uses. Null for unknown
        /// managers (the user installs those manually).
        /// </summary>
        public static ManagerApp ForImageName(string fileName)
        {
            var manager = Utilities.AdditionalFileRules.ManagerNameForImage(fileName);
            if (manager == "Magisk") return Magisk;
            if (manager == "KernelSU") return KernelSU;
            if (manager == "APatch") return APatch;
            return null;
        }

        /// <summary>
        /// Look for an installed manager in `pm list packages` output.
        /// Returns the matched package name, or a "(possibly spoofed)"
        /// candidate when only the token matches, or null when nothing looks
        /// like this manager.
        /// </summary>
        public static string FindInstalledPackage(ManagerApp app, string pmListOutput)
        {
            if (app == null || string.IsNullOrWhiteSpace(pmListOutput)) return null;
            var lines = pmListOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var hint in app.PackageHints)
            {
                foreach (var line in lines)
                {
                    var t = line.Trim();
                    if (t.EndsWith("package:" + hint, StringComparison.OrdinalIgnoreCase))
                        return hint;
                }
            }
            // Spoofed managers keep their token somewhere in the package name.
            foreach (var line in lines)
            {
                var t = line.Trim();
                var pkg = t.StartsWith("package:", StringComparison.OrdinalIgnoreCase)
                    ? t.Substring(8).Trim()
                    : t;
                if (pkg.Length > 0 && pkg.ToLowerInvariant().Contains(app.SpoofToken))
                    return pkg + " (possibly spoofed)";
            }
            return null;
        }

        /// <summary>
        /// The .apk asset of the manager's latest GitHub release — preferring
        /// names containing the manager token. Null when the release ships
        /// no apk (some projects only attach zips).
        /// </summary>
        internal static string ExtractApkUrl(string json, string apkNameHint)
        {
            if (string.IsNullOrEmpty(json)) return null;
            const string marker = "browser_download_url\":\"";
            var first = (string)null;
            var searchStart = 0;
            while (true)
            {
                var at = json.IndexOf(marker, searchStart, StringComparison.Ordinal);
                if (at < 0) break;
                var start = at + marker.Length;
                var end = json.IndexOf('"', start);
                if (end < 0) break;
                var candidate = json.Substring(start, end - start);
                searchStart = end;
                if (!candidate.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)) continue;
                if (first == null) first = candidate;
                if (candidate.IndexOf(apkNameHint ?? "", StringComparison.OrdinalIgnoreCase) >= 0)
                    return candidate;
            }
            return first;
        }

        /// <summary>
        /// Ask GitHub for the manager's latest release and return the APK's
        /// download URL (null when offline or no apk asset).
        /// </summary>
        public static async Task<string> FetchLatestApkUrlAsync(ManagerApp app, CancellationToken ct)
        {
            try
            {
                var url = "https://api.github.com/repos/" + app.RepoOwner + "/" + app.RepoName + "/releases/latest";
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.UserAgent = "SRFlasher/1.0 (manager app lookup; +https://github.com/sreejith19931/SRFlasher)";
                request.Timeout = 10000;
                request.ReadWriteTimeout = 10000;
                request.Accept = "application/vnd.github+json";
                using (ct.Register(() => request.Abort()))
                using (var response = await request.GetResponseAsync().ConfigureAwait(false))
                using (var stream = response.GetResponseStream())
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    var json = await reader.ReadToEndAsync().ConfigureAwait(false);
                    return ExtractApkUrl(json, app.ApkNameHint);
                }
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
