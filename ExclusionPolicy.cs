using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ChronosHistoryVS
{
    // Which files must never be recorded. No Visual Studio dependencies, so it can be tested.
    internal static class ExclusionPolicy
    {
        private static readonly string[] SecretExtensions = { ".pem", ".key", ".pfx", ".p12", ".snk", ".publishsettings" };
        private static readonly string[] ExcludedFolders = { ".history", ".git", ".vs", "bin", "obj", "node_modules" };

        // Files that usually hold credentials or private keys.
        public static bool IsSecretFile(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string name = path.Split('/', '\\').Last().ToLowerInvariant();

            return name == ".env" || name.StartsWith(".env.")
                || name == "secrets.json"
                || name.StartsWith("id_rsa") || name.StartsWith("id_ed25519")
                || SecretExtensions.Any(e => name.EndsWith(e));
        }

        // relativePath is relative to the project root. userPatterns are separated by ';', ','
        // or new lines: a pattern without '/' matches any file or folder name, one with '/'
        // matches from the project root. '*' and '?' stay within a name, '**' crosses folders.
        public static bool IsExcluded(string relativePath, string userPatterns)
        {
            if (string.IsNullOrEmpty(relativePath)) return false;
            if (IsSecretFile(relativePath)) return true;

            string path = relativePath.Replace('\\', '/').TrimStart('/');
            var segments = path.Split('/');
            if (segments.Take(segments.Length - 1).Any(s => ExcludedFolders.Contains(s, StringComparer.OrdinalIgnoreCase))) return true;

            foreach (var raw in (userPatterns ?? "").Split(new[] { ';', ',', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string pattern = raw.Trim().Replace('\\', '/').Trim('/');
                if (pattern.Length == 0) continue;

                var regex = new Regex("^" + Regex.Escape(pattern)
                    .Replace(@"\*\*/", "(.*/)?")
                    .Replace(@"\*\*", ".*")
                    .Replace(@"\*", "[^/]*")
                    .Replace(@"\?", "[^/]") + "(/.*)?$", RegexOptions.IgnoreCase);

                if (pattern.Contains("/") ? regex.IsMatch(path) : segments.Any(s => regex.IsMatch(s))) return true;
            }
            return false;
        }
    }
}
