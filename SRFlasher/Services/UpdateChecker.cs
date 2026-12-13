using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SRFlasher.Services
{
    /// <summary>
    /// GitHub update checker. Queries the public releases API once a day
    /// (configurable off in Settings) and reports a newer release tag.
    /// Privacy: the only request is a plain GET to api.github.com — no
    /// device data, no serials, no logs ever leave the machine.
    /// </summary>
    internal static class UpdateChecker
    {
        public const string RepoOwner = "sreejith19931";
        public const string RepoName = "SRFlasher";
        /// <summary>Landing page for "open releases" buttons (user-facing).</summary>
        public const string ReleasesUrl = "https://github.com/" + RepoOwner + "/" + RepoName + "/releases";
        private const string LatestApiUrl = "https://api.github.com/repos/" + RepoOwner + "/" + RepoName + "/releases/latest";

        public sealed class UpdateInfo
        {
            public string LatestTag { get; set; }
            public string ReleaseUrl { get; set; }
            /// <summary>Browser URL of the portable zip attached to the release (null when none).</summary>
            public string PortableZipUrl { get; set; }
            /// <summary>Browser URL of the standalone all-in-one exe (null when none).
            /// Preferred for updates — one file, no unzipping.</summary>
            public string AllInOneExeUrl { get; set; }
        }

        /// <summary>
        /// Decide whether a release tag is newer than the running version.
        /// Pure and internal so the test project can lock it down.
        /// Accepts "v1.1", "v1.1.0", "1.2", "V3" — anything Version.TryParse
        /// can read after the leading v is dropped. Garbage (null/empty/other
        /// text) is never reported as an update.
        /// </summary>
        internal static bool IsNewerVersion(string latestTag, string currentVersion)
        {
            if (string.IsNullOrWhiteSpace(latestTag) || string.IsNullOrWhiteSpace(currentVersion))
                return false;

            var latestTrimmed = latestTag.TrimStart();
            if (latestTrimmed.Length > 0 && (latestTrimmed[0] == 'v' || latestTrimmed[0] == 'V'))
                latestTrimmed = latestTrimmed.Substring(1);

            Version latest;
            Version current;
            if (!Version.TryParse(latestTrimmed.Trim(), out latest)) return false;
            if (!Version.TryParse(currentVersion, out current)) return false;

            return latest > current;
        }

        /// <summary>
        /// Ask GitHub for the latest published release. Returns null when the
        /// check was cancelled, no release exists yet, or anything failed —
        /// the caller treats "unknown" exactly like "up to date".
        /// </summary>
        public static async Task<UpdateInfo> FetchLatestAsync(CancellationToken ct)
        {
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(LatestApiUrl);
                request.UserAgent = RepoName + "/1.0 (update check; +https://github.com/" + RepoOwner + "/" + RepoName + ")";
                request.Timeout = 10000;
                request.ReadWriteTimeout = 10000;
                request.Accept = "application/vnd.github+json";

                using (ct.Register(() => request.Abort()))
                using (var response = await request.GetResponseAsync().ConfigureAwait(false))
                using (var stream = response.GetResponseStream())
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    var json = await reader.ReadToEndAsync().ConfigureAwait(false);
                    return ParseLatestRelease(json);
                }
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception)
            {
                // Offline, rate-limited, proxy trouble: silent for the
                // automatic check, surfaced as a status line for manual ones.
                return null;
            }
        }

        /// <summary>
        /// Minimal JSON extraction — the releases/latest payload is well
        /// known: "tag_name":"v1.1" and an html_url pointing at the tag.
        /// No dependency on a JSON library, C# 7.3 friendly.
        /// </summary>
        internal static UpdateInfo ParseLatestRelease(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            var tag = ExtractJsonString(json, "tag_name");
            if (string.IsNullOrEmpty(tag)) return null;

            // Prefer the release html_url; fall back to the plain releases page.
            var urlMarker = "html_url\":\"";
            var url = string.Empty;
            var searchStart = 0;
            while (true)
            {
                var at = json.IndexOf(urlMarker, searchStart, StringComparison.Ordinal);
                if (at < 0) break;
                var start = at + urlMarker.Length;
                var end = json.IndexOf('"', start);
                if (end < 0) break;
                var candidate = json.Substring(start, end - start);
                if (candidate.Contains("/releases/tag/") || candidate.EndsWith("/releases", StringComparison.Ordinal))
                {
                    url = candidate;
                    break;
                }
                searchStart = end;
            }

            return new UpdateInfo
            {
                LatestTag = tag,
                ReleaseUrl = string.IsNullOrEmpty(url) ? ReleasesUrl : url,
                PortableZipUrl = ExtractPortableZipUrl(json),
                AllInOneExeUrl = ExtractAllInOneExeUrl(json)
            };
        }

        /// <summary>
        /// Find the portable zip asset of a release. Looks at
        /// "browser_download_url":"..." entries, prefers names containing
        /// "portable", falls back to the first .zip. Null when the release
        /// ships no zip (then the user is sent to the releases page).
        /// </summary>
        internal static string ExtractPortableZipUrl(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            const string marker = "browser_download_url\":\"";
            var firstZip = (string)null;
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
                if (!candidate.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                if (firstZip == null) firstZip = candidate;
                if (candidate.IndexOf("portable", StringComparison.OrdinalIgnoreCase) >= 0)
                    return candidate;
            }
            return firstZip;
        }

        /// <summary>
        /// Find the standalone all-in-one exe asset of a release
        /// (name contains "allinone" and ends with .exe). Null when the
        /// release ships none — the caller falls back to the zip.
        /// </summary>
        internal static string ExtractAllInOneExeUrl(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            const string marker = "browser_download_url\":\"";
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
                if (!candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                if (candidate.IndexOf("allinone", StringComparison.OrdinalIgnoreCase) >= 0)
                    return candidate;
            }
            return null;
        }

        /// <summary>
        /// Download a release asset to a file. Streams to disk (the zip is
        /// ~8 MB); progress is reported as a 0-100 percentage via the
        /// callback when the server provides the length. Returns true on a
        /// fully written file of plausible size (>= 1 MB).
        /// </summary>
        public static async Task<bool> DownloadFileAsync(string url, string destPath,
            CancellationToken ct, Action<int> progressPercent = null)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(destPath)) return false;
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.UserAgent = RepoName + "/1.0 (update download; +https://github.com/" + RepoOwner + "/" + RepoName + ")";
                request.Timeout = 30000;
                request.ReadWriteTimeout = 30000;

                using (ct.Register(() => request.Abort()))
                using (var response = await request.GetResponseAsync().ConfigureAwait(false))
                using (var stream = response.GetResponseStream())
                {
                    long total = 0;
                    long.TryParse(response.Headers["Content-Length"], out total);
                    var buffer = new byte[81920];
                    long written = 0;
                    using (var target = new FileStream(destPath, FileMode.Create, FileAccess.Write))
                    {
                        while (true)
                        {
                            var read = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                            if (read <= 0) break;
                            target.Write(buffer, 0, read);
                            written += read;
                            if (total > 0 && progressPercent != null)
                                progressPercent((int)Math.Min(100, written * 100 / total));
                        }
                    }
                    // A cut connection leaves a short file that still passes a
                    // 1 MB check. The server told us the length; use it.
                    if (total > 0 && written != total)
                    {
                        try { File.Delete(destPath); } catch { }
                        return false;
                    }
                    return new FileInfo(destPath).Length >= 1024 * 1024;
                }
            }
            catch (OperationCanceledException)
            {
                try { if (File.Exists(destPath)) File.Delete(destPath); } catch { }
                return false;
            }
            catch (Exception)
            {
                try { if (File.Exists(destPath)) File.Delete(destPath); } catch { }
                return false;
            }
        }

        /// <summary>
        /// Read the release's SHA256SUMS asset and return the hash for one file,
        /// or null when the asset or the entry is missing. Used to refuse a
        /// tampered or truncated download.
        /// </summary>
        public static async Task<string> FetchExpectedSha256Async(string releaseUrl, string fileName, CancellationToken ct)
        {
            try
            {
                var baseUrl = (releaseUrl ?? string.Empty).TrimEnd('/');
                if (baseUrl.Length == 0 || string.IsNullOrWhiteSpace(fileName)) return null;
                var downloadBase = baseUrl.Replace("/tag/", "/download/");
                foreach (var assetName in new[] { "SHA256SUMS", "SHA256SUMS.txt" })
                {
                    var request = (HttpWebRequest)WebRequest.Create(downloadBase + "/" + assetName);
                    request.UserAgent = RepoName + "/1.0 (update check)";
                    request.Timeout = 10000;
                    request.ReadWriteTimeout = 10000;
                    try
                    {
                        using (ct.Register(() => request.Abort()))
                        using (var response = await request.GetResponseAsync().ConfigureAwait(false))
                        using (var stream = response.GetResponseStream())
                        using (var reader = new StreamReader(stream, Encoding.UTF8))
                        {
                            var text = await reader.ReadToEndAsync().ConfigureAwait(false);
                            var hash = ParseSha256Sums(text, fileName);
                            if (hash != null) return hash;
                        }
                    }
                    catch { /* try the next asset name */ }
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// The hash for one file in a SHA256SUMS file. Handles CRLF, extra
        /// spaces, the binary-mode '*' prefix and a missing entry. The checksum
        /// that guards a self-update is worth its own test.
        /// </summary>
        internal static string ParseSha256Sums(string text, string fileName)
        {
            if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(fileName)) return null;
            foreach (var raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                var parts = line.Split(new[] { ' ', '\t' }, 2, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 2) continue;
                var name = parts[1].TrimStart('*').Trim();
                if (string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase))
                    return parts[0].Trim().ToLowerInvariant();
            }
            return null;
        }

        /// <summary>Read a top-level-or-nested "name":"value" pair as plain text.</summary>
        private static string ExtractJsonString(string json, string name)
        {
            var marker = "\"" + name + "\":\"";
            var at = json.IndexOf(marker, StringComparison.Ordinal);
            if (at < 0) return null;
            var start = at + marker.Length;
            var end = json.IndexOf('"', start);
            return end < 0 ? null : json.Substring(start, end - start);
        }
    }
}
