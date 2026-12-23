using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ChronosHistoryVS
{
    internal sealed class RestoreItem
    {
        public string Path { get; set; }
        public string Content { get; set; } // read up front: saving backups may prune old entries
    }

    internal sealed class RestorePlan
    {
        public long Time { get; set; }
        public List<RestoreItem> Items { get; } = new List<RestoreItem>();
        public int NotYetTracked { get; set; } // files with no snapshot that old: left alone
        public int Unavailable { get; set; }   // files whose stored content is missing: left alone
    }

    // Pinning, deleted files and restoring a whole project.
    public partial class HistoryStorage
    {
        // False when the snapshot is unknown or only exists in the read-only legacy store.
        public async Task<bool> SetPinnedAsync(string snapshotId, bool pinned)
        {
            await InitAsync();
            return await LockedAsync(async () =>
            {
                bool found = false;
                foreach (var root in EnumerateKnownRoots())
                {
                    if (string.Equals(root, legacyStorageRoot, StringComparison.OrdinalIgnoreCase)) continue;
                    var snapshot = (await ReadSnapshotsAsync(root)).FirstOrDefault(s => s.id == snapshotId);
                    if (snapshot == null) continue;

                    var index = await LoadIndexAsync(GetIndexUri(root));
                    index.snapshots.First(s => s.id == snapshotId).pinned = pinned;
                    await SaveIndexAsync(index, GetIndexUri(root));
                    found = true;
                }
                return found;
            });
        }

        // The absolute form of a stored path, or null unless it is a file inside the project
        // that may be written: not in .git or .history, and not behind a link or junction.
        internal static string PathInsideProject(string projectRoot, string storedPath)
        {
            if (string.IsNullOrEmpty(projectRoot) || string.IsNullOrEmpty(storedPath)) return null;
            try
            {
                char separator = Path.DirectorySeparatorChar;
                string root = Path.GetFullPath(projectRoot).TrimEnd(separator, Path.AltDirectorySeparatorChar);
                string stored = storedPath.Replace('/', separator);
                string full = Path.GetFullPath(Path.IsPathRooted(stored) ? stored : Path.Combine(root, stored));
                if (!full.StartsWith(root + separator, StringComparison.OrdinalIgnoreCase)) return null;

                string current = root;
                foreach (var part in full.Substring(root.Length + 1).Split(separator))
                {
                    if (part.Equals(".git", StringComparison.OrdinalIgnoreCase) || part.Equals(".history", StringComparison.OrdinalIgnoreCase)) return null;
                    current = Path.Combine(current, part);
                    if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return null;
                }
                return ProjectRootResolver.ToLocalPath(full);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is IOException || ex is UnauthorizedAccessException)
            {
                return null;
            }
        }

        // Snapshots with content of the project that contains activePath, grouped by file,
        // newest first.
        private async Task<(string projectRoot, Dictionary<string, List<Snapshot>> files)> GetProjectFilesAsync(string activePath)
        {
            var files = new Dictionary<string, List<Snapshot>>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(activePath)) return (null, files);

            string projectRoot = (await GetContextAsync(activePath)).projectRoot;
            if (string.IsNullOrEmpty(projectRoot)) return (null, files);

            foreach (var snapshot in await GetProjectHistoryAsync(activePath))
            {
                if (string.IsNullOrEmpty(snapshot.storagePath)) continue;
                string path = PathInsideProject(projectRoot, snapshot.filePath);
                if (path == null) continue;
                // Excluded since it was recorded: it could not be backed up before a restore.
                if (ExclusionPolicy.IsExcluded(MakeRelative(projectRoot, path), Settings?.ExcludePatterns)) continue;
                if (!files.TryGetValue(path, out var list)) files[path] = list = new List<Snapshot>();
                list.Add(snapshot);
            }
            return (projectRoot, files);
        }

        // For each file of the project that no longer exists, its newest snapshot.
        public async Task<List<Snapshot>> GetDeletedFilesAsync(string activePath)
        {
            var project = await GetProjectFilesAsync(activePath);
            return project.files
                .Where(f => !File.Exists(f.Key) && !Directory.Exists(f.Key))
                .Select(f => f.Value[0])
                .OrderByDescending(s => s.timestamp)
                .ToList();
        }

        // What every tracked file of the current project looked like when snapshotId was taken.
        // Null if that snapshot is not part of the current project.
        internal async Task<RestorePlan> BuildRestorePlanAsync(string snapshotId, string activePath)
        {
            var project = await GetProjectFilesAsync(activePath);
            var target = project.files.Values.SelectMany(v => v).FirstOrDefault(s => s.id == snapshotId);
            if (target == null) return null;

            var plan = new RestorePlan { Time = target.timestamp };
            foreach (var file in project.files.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase))
            {
                var version = file.Value.FirstOrDefault(s => s.timestamp <= plan.Time);
                if (version == null) { plan.NotYetTracked++; continue; }

                string content = await GetSnapshotContentAsync(version);
                if (content == null) { plan.Unavailable++; continue; }
                plan.Items.Add(new RestoreItem { Path = file.Key, Content = content });
            }
            return plan;
        }

        // Reads a file that is about to be overwritten. Throws on anything that is not UTF-8
        // or BOM-marked text, since neither a backup nor the rewrite could preserve it.
        internal static string ReadTextStrict(string path, out Encoding encoding)
        {
            using (var reader = new StreamReader(path, new UTF8Encoding(false, true), true))
            {
                string text = reader.ReadToEnd();
                encoding = reader.CurrentEncoding;
                if (text.IndexOf('\0') >= 0) throw new InvalidDataException("Not a text file: " + path);
                return text;
            }
        }

        // Creates or replaces a project file; an interrupted write leaves the old one intact.
        internal static void WriteProjectFile(string path, string content, Encoding encoding)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, content, encoding ?? new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }
    }
}
