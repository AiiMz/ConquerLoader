using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace CLCore.Patching
{
    public static class InstalledClientPatch
    {
        private const string ResourceKey = "STR_CUR_VERSION=";
        private const string LabelPrefix = "Eternal Abyss Patch ";

        public static string ReadLabel(string clientRoot)
        {
            try
            {
                string path = Path.Combine(clientRoot, "ini", "Cn_Res.ini");
                string entry = File.ReadLines(path).FirstOrDefault(line =>
                    line.StartsWith(ResourceKey + LabelPrefix + "v", StringComparison.Ordinal));
                return entry?.Substring(ResourceKey.Length).TrimEnd();
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        internal static bool IsNumberedVersion(string version)
        {
            return version != null && Regex.IsMatch(version, @"\Av[1-9][0-9]{3}\z");
        }

        public static string LoginServerName(string name, string installedLabel)
        {
            if (string.IsNullOrEmpty(name) || installedLabel == null ||
                !installedLabel.StartsWith(LabelPrefix, StringComparison.Ordinal))
                return name;

            string version = installedLabel.Substring(LabelPrefix.Length);
            // The client copies only the first 16 bytes into the login packet.
            return IsNumberedVersion(version) ? "EA-" + version + "-" + name : name;
        }
    }
}
