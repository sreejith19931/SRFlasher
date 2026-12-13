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
            /// <summary>When a release ships both a normal and a SPOOFED APK
            /// (KernelSU Next does), prefer the spoofed build — the renamed
            /// package is the point of that variant: it hides root from
            /// detection. Managers without a spoofed variant ignore this.</summary>
            public bool PreferSpoofed { get; }

            public ManagerApp(string name, string repoOwner, string repoName,
                string[] packageHints, string apkNameHint, string spoofToken,
                bool preferSpoofed = false)
            {
                Name = name;
                RepoOwner = repoOwner;
                RepoName = repoName;
                PackageHints = packageHints;
                ApkNameHint = apkNameHint;
                SpoofToken = spoofToken;
                PreferSpoofed = preferSpoofed;
            }

            public string ReleasesPage =>
                "https://github.com/" + RepoOwner + "/" + RepoName + "/releases";
        }

        /// <summary>A root-manager app found on the phone.</summary>
        public sealed class PhoneHit
        {
            public string Package;
            public string VersionName;
            public bool Spoofed;
        }

        /// <summary>
        /// Looks for a root-manager app in one full 'dumpsys package' dump —
        /// every installed package with its versionName in a single call.
        /// Matches, in order of trust: a remembered (learned) package name,
        /// the known hints, the manager token anywhere in the package name,
        /// and for spoofed-preferring managers a versionName carrying the
        /// "spoofed" marker (KernelSU Next's spoofed builds keep it even
        /// though the package name is randomised).</summary>
        public static PhoneHit FindManagerInDumpsys(ManagerApp app, string dumpsys, string remembered = null)
        {
            if (app == null || string.IsNullOrWhiteSpace(dumpsys)) return null;
            var sections = dumpsys.Split(new[] { "Package [" }, StringSplitOptions.None);
            PhoneHit spoofed = null;
            for (var i = 1; i < sections.Length; i++)
            {
                var sec = sections[i];
                var close = sec.IndexOf(']');
                if (close <= 0) continue;
                var pkg = sec.Substring(0, close).Trim();
                if (pkg.Length == 0 || pkg.IndexOf(' ') >= 0) continue;

                string version = null;
                foreach (var raw in sec.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var line = raw.Trim();
                    if (line.StartsWith("versionName=", StringComparison.Ordinal))
                    {
                        version = line.Substring(12).Trim();
                        break;
                    }
                }

                if (!string.IsNullOrWhiteSpace(remembered) &&
                    pkg.Equals(remembered, StringComparison.OrdinalIgnoreCase))
                    return new PhoneHit { Package = pkg, VersionName = version, Spoofed = false };
                foreach (var hint in app.PackageHints)
                    if (pkg.Equals(hint, StringComparison.OrdinalIgnoreCase))
                        return new PhoneHit { Package = pkg, VersionName = version, Spoofed = false };
                if (pkg.ToLowerInvariant().Contains(app.SpoofToken))
                    spoofed = new PhoneHit { Package = pkg, VersionName = version, Spoofed = true };
                else if (app.PreferSpoofed && version != null &&
                         version.ToLowerInvariant().Contains("spoofed"))
                    spoofed = new PhoneHit { Package = pkg, VersionName = version, Spoofed = true };
            }
            return spoofed;
        }

        public static readonly ManagerApp Magisk = new ManagerApp(
            "Magisk", "topjohnwu", "Magisk",
            new[] { "com.topjohnwu.magisk" },
            "magisk", "magisk");

        public static readonly ManagerApp KernelSU = new ManagerApp(
            "KernelSU", "KernelSU-Next", "KernelSU-Next",
            new[] { "com.rifsxd.ksunext", "com.rifsxd.kernelsu", "me.weishu.kernelsu" },
            "kernelsu", "kernelsu", preferSpoofed: true);

        public static readonly ManagerApp APatch = new ManagerApp(
            "APatch", "bmax121", "APatch",
            new[] { "com.bpatch.android.ui" },
            "apatch", "apatch");

        // BakaSU — formerly ReSukiSU (the project renamed; both names kept so
        // staged images and old references keep working). Its manager package
        // is com.resukisu.resukisu. Releases are frequently all pre-release,
        // so the releases-list fallback in FetchLatestApkUrlAsync matters.
        public static readonly ManagerApp BakaSU = new ManagerApp(
            "BakaSU", "Baka-SU", "BakaSU",
            new[] { "com.resukisu.resukisu", "com.sukisu.ultra" },
            "universal", "resukisu");

        public static readonly ManagerApp ReSukiSU = BakaSU;

        /// <summary>All known managers, in the order the picker shows them.</summary>
        public static readonly ManagerApp[] All = { KernelSU, BakaSU, Magisk, APatch };

        /// <summary>The manager by display name, or null.</summary>
        public static ManagerApp ByName(string name)
        {
            foreach (var app in All)
            {
                if (string.Equals(app.Name, name, StringComparison.OrdinalIgnoreCase))
                    return app;
            }
            // The renamed project answers to its old name too.
            if (string.Equals(name, "ReSukiSU", StringComparison.OrdinalIgnoreCase))
                return BakaSU;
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
            if (manager == "BakaSU") return BakaSU;
            return null;
        }

        /// <summary>
        /// Look for an installed manager in `pm list packages` output.
        /// A previously-LEARNED package name (spoofed builds randomize their
        /// name — e.g. "kqvdie.zeykvw.hpbcyd") is checked first, then the
        /// known hints, then the spoof token. Returns the matched package
        /// name (with " (possibly spoofed)" when only the token matched),
        /// or null when nothing looks like this manager.
        /// </summary>
        public static string FindInstalledPackage(ManagerApp app, string pmListOutput, string remembered = null)
        {
            if (app == null || string.IsNullOrWhiteSpace(pmListOutput)) return null;
            var lines = pmListOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (!string.IsNullOrWhiteSpace(remembered))
            {
                foreach (var line in lines)
                {
                    var t = line.Trim();
                    if (t.EndsWith("package:" + remembered, StringComparison.OrdinalIgnoreCase))
                        return remembered;
                }
            }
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
        internal static string ExtractApkUrl(string json, ManagerApp app)
        {
            if (string.IsNullOrEmpty(json)) return null;
            var apkNameHint = app?.ApkNameHint;
            const string marker = "browser_download_url\":\"";
            string best = null;
            var bestScore = int.MinValue;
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
                // Score the FILE NAME only — the full URL contains the repo
                // path (topjohnwu/Magisk), which would make every asset of
                // that repo match the "magisk" hint and let app-debug.apk
                // tie with the real APK.
                var fileName = candidate.Substring(candidate.LastIndexOf('/') + 1);
                // Score rather than first-match: the hint still decides, and
                // when a release ships BOTH a normal and a SPOOFED APK
                // (KernelSU Next does), the manager's preference picks the
                // variant — spoofed hides root, plain is the standard build.
                var score = 0;
                if (!string.IsNullOrEmpty(apkNameHint) &&
                    fileName.IndexOf(apkNameHint, StringComparison.OrdinalIgnoreCase) >= 0)
                    score += 2;
                if (fileName.IndexOf("spoofed", StringComparison.OrdinalIgnoreCase) >= 0)
                    score += (app != null && app.PreferSpoofed) ? 1 : -1;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = candidate;
                }
            }
            return best;
        }

        /// <summary>
        /// Ask GitHub for the manager's latest release and return the APK's
        /// download URL (null when offline or no apk asset). Falls back to
        /// the releases LIST when 'latest' yields nothing — a repo whose
        /// releases are all pre-releases (or that moved orgs, like KernelSU
        /// Next did from rifsxd) answers 404 or an empty array there.
        /// </summary>
        public static async Task<string> FetchLatestApkUrlAsync(ManagerApp app, CancellationToken ct)
        {
            try
            {
                var base_ = "https://api.github.com/repos/" + app.RepoOwner + "/" + app.RepoName + "/";
                var json = await FetchJsonAsync(base_ + "releases/latest", ct);
                var url = ExtractApkUrl(json, app);
                if (url != null) return url;

                var list = await FetchJsonAsync(base_ + "releases?per_page=10", ct);
                if (string.IsNullOrEmpty(list)) return null;
                foreach (var chunk in list.Split(new[] { "{\"url\":" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (chunk.IndexOf("\"draft\":true", StringComparison.Ordinal) >= 0)
                        continue;
                    var candidate = ExtractApkUrl(chunk, app);
                    if (candidate != null) return candidate;
                }
                return null;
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

        /// <summary>The latest release's tag (e.g. "v3.4.2"), or null.</summary>
        public static async Task<string> FetchLatestTagAsync(ManagerApp app, CancellationToken ct)
        {
            var json = await FetchJsonAsync(
                "https://api.github.com/repos/" + app.RepoOwner + "/" + app.RepoName + "/releases/latest", ct);
            if (string.IsNullOrEmpty(json)) return null;
            var at = json.IndexOf("\"tag_name\":\"", StringComparison.Ordinal);
            if (at < 0) return null;
            var start = at + 12;
            var end = json.IndexOf('"', start);
            return end < 0 ? null : json.Substring(start, end - start);
        }

        /// <summary>Loose version comparison form: trims 'v', drops the
        /// pre-release suffix ("v4.2.0-rc3" → "4.2.0"). Empty when nothing
        /// numeric remains — callers treat that as "cannot compare".</summary>
        public static string NormalizeVersion(string version)
        {
            if (string.IsNullOrWhiteSpace(version)) return "";
            var v = version.Trim().TrimStart('v', 'V');

            // Keep the first dotted number and stop. "31.1 (31100)" is 31.1,
            // not 31.131100; "4.2.0-rc3" is 4.2.0.
            var sb = new StringBuilder();
            var started = false;
            foreach (var c in v)
            {
                if (char.IsDigit(c)) { sb.Append(c); started = true; continue; }
                if (c == '.' && started) { sb.Append(c); continue; }
                break;
            }
            return sb.ToString().TrimEnd('.');
        }

        /// <summary>
        /// True when two versions name the same release, compared per numeric
        /// component: 3.4 == 3.4.0, 31.1 == v31.1. A version with no number is
        /// never equal to anything.
        /// </summary>
        public static bool SameVersion(string a, string b)
        {
            var left = NormalizeVersion(a).Split(new[] { '.' }, StringSplitOptions.RemoveEmptyEntries);
            var right = NormalizeVersion(b).Split(new[] { '.' }, StringSplitOptions.RemoveEmptyEntries);
            if (left.Length == 0 || right.Length == 0) return false;

            var count = Math.Max(left.Length, right.Length);
            for (var i = 0; i < count; i++)
            {
                int lv, rv;
                if (!(i < left.Length && int.TryParse(left[i], out lv))) lv = 0;
                if (!(i < right.Length && int.TryParse(right[i], out rv))) rv = 0;
                if (lv != rv) return false;
            }
            return true;
        }

        /// <summary>One authenticated-shaped GitHub API GET; null on any failure.</summary>
        private static async Task<string> FetchJsonAsync(string url, CancellationToken ct)
        {
            try
            {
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
                    return await reader.ReadToEndAsync().ConfigureAwait(false);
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
