using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using CLCore.Models;

namespace CLCore.Patching
{
    public static class InstalledClientPatch
    {
        private const string ResourceKey = "STR_CUR_VERSION=";
        private const string LabelPrefix = "Eternal Abyss Patch ";
        internal const string LoginPatchEnvironment = "ETERNALABYSS_LOGIN_PATCH";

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

        public static void ConfigureLogin(ProcessStartInfo client, string clientRoot, ServerConfiguration selectedServer,
            IEnumerable<ServerConfiguration> servers)
        {
            // Each client keeps the version and channel that were selected for its own launch.
            client.Environment.Remove(LoginPatchEnvironment);
            if (selectedServer.ServerVersion != 6300 || string.IsNullOrWhiteSpace(selectedServer.PatchManifestUrl))
                return;

            string version = ReadLabel(clientRoot)?.Substring(LabelPrefix.Length);
            if (!IsNumberedVersion(version))
                return;

            var names = servers.Where(server => server.ServerVersion == 6300 &&
                    string.Equals(server.PatchManifestUrl, selectedServer.PatchManifestUrl, StringComparison.Ordinal))
                .Select(server => server.ServerName)
                .Where(name => !string.IsNullOrEmpty(name) && name.IndexOf('\n') < 0 && name.IndexOf('\0') < 0)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (names.Length != 0)
                client.Environment[LoginPatchEnvironment] = version + "\n" + string.Join("\n", names);
        }
    }
}
