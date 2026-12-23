using System;
using System.IO;

namespace ChronosHistoryVS
{
    // Picks the folder a file's history belongs to. It has to agree with the VS Code extension,
    // which uses the workspace folder, so the repository root comes first.
    internal static class ProjectRootResolver
    {
        public static string Resolve(string filePath, string solutionDir, string projectDir)
        {
            if (string.IsNullOrEmpty(filePath)) return null;
            string parent = Path.GetDirectoryName(filePath);

            try
            {
                for (string current = parent; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
                {
                    foreach (var marker in new[] { ".git", ".hg", ".svn" })
                    {
                        string path = Path.Combine(current, marker);
                        // .git is a file in worktrees and submodules.
                        if (Directory.Exists(path) || File.Exists(path)) return current;
                    }
                }
            }
            catch { }

            if (IsUnder(filePath, solutionDir)) return Trim(solutionDir);
            if (IsUnder(filePath, projectDir)) return Trim(projectDir);
            return parent;
        }

        public static bool IsUnder(string path, string directory)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(directory)) return false;
            string dir = directory.Replace('\\', '/').TrimEnd('/') + "/";
            return path.Replace('\\', '/').StartsWith(dir, StringComparison.OrdinalIgnoreCase);
        }

        // The form VS Code's fsPath has, which is what gets hashed: lower-case drive letter and
        // no trailing separator.
        public static string NormalizeRoot(string root)
        {
            if (string.IsNullOrEmpty(root)) return root;
            string trimmed = Trim(root);
            return trimmed.Length >= 2 && trimmed[1] == ':'
                ? char.ToLowerInvariant(trimmed[0]) + trimmed.Substring(1)
                : trimmed;
        }

        // The lower-case drive letter is only for hashing and storage; paths handed to Visual
        // Studio use the upper-case form it reports itself.
        public static string ToLocalPath(string path) =>
            path != null && path.Length >= 2 && path[1] == ':' ? char.ToUpperInvariant(path[0]) + path.Substring(1) : path;

        private static string Trim(string directory)
        {
            string trimmed = directory.TrimEnd('\\', '/');
            // "C:\" and "/" keep their separator.
            return trimmed.Length == 0 || trimmed.EndsWith(":") ? directory : trimmed;
        }
    }
}
