using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace CLCore.Patching
{
    // Caches live in the user's profile, outside the game files and distribution.
    internal static class PatchLocalState
    {
        private const int MaxCacheBytes = 32 * 1024 * 1024;

        public static string DirectoryFor(string clientRoot)
        {
            try
            {
                string profile = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrEmpty(profile)) return null;
                string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(clientRoot));
                return Path.Combine(profile, "EternalAbyss", "Patch", Key(root.ToUpperInvariant()));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return null;
            }
        }

        public static string Key(string value)
        {
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        }

        public static T Read<T>(string path) where T : class
        {
            if (path == null) return null;

            try
            {
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                using (var reader = new StreamReader(file))
                {
                    if (file.Length > MaxCacheBytes) return null;
                    return JsonConvert.DeserializeObject<T>(reader.ReadToEnd());
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException)
            {
                return null;
            }
        }

        public static void Write<T>(string path, T value)
        {
            if (path == null) return;

            string partial = path + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                string json = JsonConvert.SerializeObject(value);
                if (Encoding.UTF8.GetByteCount(json) > MaxCacheBytes) return;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(partial, json);
                File.Move(partial, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException)
            {
                // A missing cache only costs the next launch a full check.
            }
            finally
            {
                Delete(partial);
            }
        }

        public static void Delete(string path)
        {
            if (path == null) return;

            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }
    }
}
