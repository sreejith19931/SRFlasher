using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;

namespace SRFlasher.Utilities
{
    /// <summary>
    /// One community-verified device: what it is, what was actually tested,
    /// and by whom. Data lives in devices.json (embedded) so new verified
    /// devices are a data edit, not a code change.
    /// </summary>
    public class VerifiedDevice
    {
        public string Name { get; set; }
        public string Codename { get; set; }
        public string Status { get; set; } = "VERIFIED";
        public string Note { get; set; }
        public string By { get; set; }
    }

    /// <summary>
    /// Loads the verified-device list from the embedded devices.json. A tiny
    /// hand-rolled parser keeps the dependency surface flat — the file shape
    /// is owned by this project and validated by tests.
    /// </summary>
    public static class VerifiedDevices
    {
        private static readonly Regex ObjectRegex =
            new Regex(@"\{[^{}]*\}", RegexOptions.Compiled);

        private static string Field(string json, string key)
        {
            var match = Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"([^\"]*)\"");
            return match.Success ? match.Groups[1].Value : "";
        }

        /// <summary>All verified devices, in file order. Never null.</summary>
        public static List<VerifiedDevice> Load()
        {
            var result = new List<VerifiedDevice>();
            try
            {
                var assembly = Assembly.GetExecutingAssembly();
                string resourceName = null;
                foreach (var name in assembly.GetManifestResourceNames())
                {
                    if (name.EndsWith("devices.json", System.StringComparison.OrdinalIgnoreCase))
                    {
                        resourceName = name;
                        break;
                    }
                }
                if (resourceName == null)
                    return result;

                using (var stream = assembly.GetManifestResourceStream(resourceName))
                using (var reader = new StreamReader(stream))
                {
                    var json = reader.ReadToEnd();
                    foreach (Match obj in ObjectRegex.Matches(json))
                    {
                        var name = Field(obj.Value, "name");
                        var codename = Field(obj.Value, "codename");
                        if (name.Length == 0 || codename.Length == 0)
                            continue;
                        result.Add(new VerifiedDevice
                        {
                            Name = name,
                            Codename = codename,
                            Status = Field(obj.Value, "status"),
                            Note = Field(obj.Value, "note"),
                            By = Field(obj.Value, "by"),
                        });
                    }
                }
            }
            catch
            {
                // A broken data file must never break the DEVICE tab — the
                // chips are informational, not gating.
            }
            return result;
        }
    }
}
