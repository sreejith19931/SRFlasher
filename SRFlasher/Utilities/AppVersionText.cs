using System;
using System.Reflection;

namespace SRFlasher.Utilities
{
    /// <summary>
    /// The header's version line. It is built from the assembly version so the
    /// sidebar can never show a version the build does not have.
    /// </summary>
    internal static class AppVersionText
    {
        internal const string Prefix = "FLASH CONSOLE · v";

        internal static string For(Version version)
        {
            if (version == null) return Prefix + "?";
            return Prefix + version.Major + "." + version.Minor + "." + version.Build;
        }

        internal static string Current()
        {
            return For(Assembly.GetExecutingAssembly().GetName().Version);
        }
    }
}
