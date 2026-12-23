using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace ChronosHistoryVS
{
    // Stores written under other roots, and retention.
    public partial class HistoryStorage
    {
        private string SharedStoreFor(string projectRoot)
        {
            string name = Path.GetFileName(projectRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return Path.Combine(globalStorageRoot, $"{name}-{GenerateProjectHash(projectRoot)}");
        }

        // Older versions used the .csproj folder as root and hashed the drive letter as Visual
        // Studio reports it (upper case), so any folder above the file may hold its history.
        private List<(string store, string relativePath)> FindStoresForFile(string filePath)
        {
            var stores = new List<(string, string)>();
            if (string.IsNullOrEmpty(filePath)) return stores;

            for (string dir = Path.GetDirectoryName(filePath); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
            {
                string relative = GetNormalizedPath(MakeRelative(dir, filePath));
                var roots = new List<string> { dir };
                if (dir.Length >= 2 && dir[1] == ':')
                {
                    roots.Add(char.ToLowerInvariant(dir[0]) + dir.Substring(1));
                    roots.Add(char.ToUpperInvariant(dir[0]) + dir.Substring(1));
                }

                var candidates = roots.Select(SharedStoreFor).Concat(new[] { Path.Combine(dir, ".history") });
                foreach (var store in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (File.Exists(GetIndexUri(store))) stores.Add((store, relative));
                }
            }
            return stores;
        }

        // Stores of roots at or inside projectRoot, with the root their paths are relative to.
        private async Task<List<(string store, string root)>> FindStoresInProjectAsync(string projectRoot)
        {
            var stores = new List<(string, string)>();
            var roots = new List<string>();

            if (Directory.Exists(globalStorageRoot))
            {
                foreach (var store in Directory.GetDirectories(globalStorageRoot))
                {
                    if (!File.Exists(GetIndexUri(store))) continue;
                    await ReadSnapshotsAsync(store);
                    string root = indices.TryGetValue(GetIndexUri(store), out var entry) ? entry.index.workspace?.rootPath : null;
                    if (!IsSameOrUnder(root, projectRoot)) continue;
                    stores.Add((store, root));
                    roots.Add(root);
                }
            }

            // .history folders are not under the shared root: the registry knows their projects.
            try
            {
                string registryUri = Path.Combine(globalStorageRoot, "workspaces.json");
                if (File.Exists(registryUri))
                {
                    var registry = JsonSerializer.Deserialize<WorkspaceRegistry>(File.ReadAllText(registryUri));
                    if (registry?.workspaces != null)
                        roots.AddRange(registry.workspaces.Select(w => w.rootPath).Where(r => IsSameOrUnder(r, projectRoot)));
                }
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Chronos: registry not read: {ex.Message}"); }

            roots.Add(projectRoot);
            foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string store = Path.Combine(root, ".history");
                if (File.Exists(GetIndexUri(store))) stores.Add((store, root));
            }
            return stores;
        }

        private static bool IsSameOrUnder(string path, string directory) =>
            !string.IsNullOrEmpty(path)
            && (string.Equals(ProjectRootResolver.NormalizeRoot(path), ProjectRootResolver.NormalizeRoot(directory), StringComparison.OrdinalIgnoreCase)
                || ProjectRootResolver.IsUnder(path, directory));

        // A copy whose path is relative to the current project root, so that one file does not
        // show up under two names. The cached index is not modified.
        private static Snapshot Rebase(Snapshot s, string fromRoot, string toRoot)
        {
            if (string.IsNullOrEmpty(s.filePath) || Path.IsPathRooted(s.filePath)) return s;
            string relative = MakeRelative(toRoot, Path.Combine(fromRoot, s.filePath));
            if (relative == s.filePath) return s;

            var copy = JsonSerializer.Deserialize<Snapshot>(JsonSerializer.Serialize(s));
            copy.filePath = relative;
            return copy;
        }

        // Removes from the index what the user's retention settings no longer allow, and returns
        // the removed entries. Nothing is removed unless a limit is set. Labels, pinned entries
        // and the newest entry of each file are always kept.
        private List<Snapshot> Prune(HistoryIndex index, string store)
        {
            var removed = new List<Snapshot>();
            int maxDays = Settings?.MaxDays ?? 0;
            long maxBytes = (long)(Settings?.MaxSizeMB ?? 0) * 1024 * 1024;
            if (maxDays <= 0 && maxBytes <= 0) return removed;

            var newest = new HashSet<Snapshot>(index.snapshots
                .GroupBy(s => GetNormalizedPath(s.filePath))
                .Select(g => g.OrderByDescending(s => s.timestamp).First()));
            var prunable = index.snapshots
                .Where(s => s.eventType != "label" && !s.pinned && !newest.Contains(s))
                .OrderBy(s => s.timestamp)
                .ToList();

            Func<Snapshot, long> size = s =>
            {
                if (!IsBlobName(s.storagePath)) return 0;
                var info = new FileInfo(Path.Combine(store, s.storagePath));
                return info.Exists ? info.Length : 0;
            };
            long total = maxBytes > 0 ? index.snapshots.Sum(size) : 0;
            long oldest = maxDays > 0 ? DateTimeOffset.UtcNow.AddDays(-maxDays).ToUnixTimeMilliseconds() : long.MinValue;

            foreach (var s in prunable)
            {
                bool tooOld = s.timestamp < oldest;
                bool tooBig = maxBytes > 0 && total > maxBytes;
                if (!tooOld && !tooBig) continue;
                if (maxBytes > 0) total -= size(s);
                removed.Add(s);
            }

            if (removed.Count > 0)
            {
                var gone = new HashSet<Snapshot>(removed);
                index.snapshots.RemoveAll(gone.Contains);
            }
            return removed;
        }

        // Only after the index without them has been saved.
        private static void DeleteBlobs(string store, List<Snapshot> removed, HistoryIndex index)
        {
            var inUse = new HashSet<string>(index.snapshots.Select(s => s.storagePath), StringComparer.OrdinalIgnoreCase);
            foreach (var s in removed)
            {
                if (!IsBlobName(s.storagePath) || inUse.Contains(s.storagePath)) continue;
                try { File.Delete(Path.Combine(store, s.storagePath)); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Chronos: could not delete {s.storagePath}: {ex.Message}"); }
            }
        }

        // Blobs are plain files next to the index; anything else is never touched.
        private static bool IsBlobName(string name) =>
            !string.IsNullOrEmpty(name) && name == Path.GetFileName(name) && name != ".." && name != "index.json";
    }
}
