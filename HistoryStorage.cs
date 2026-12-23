using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace ChronosHistoryVS
{
    public partial class HistoryStorage
    {
        // Shared cross-tool root: %LOCALAPPDATA%\.chronos-history (Windows) — the same
        // location used by the Chronos VS Code extension and the Chronos Diff App.
        private readonly string globalStorageRoot;
        // Legacy root used by older versions of this extension. Read-only fallback so
        // existing users don't lose access to history captured before the format change.
        private readonly string legacyStorageRoot;
        // Cached indices, tagged with the file's timestamp and size so that writes made by
        // other tools (VS Code, Diff App, another VS instance) are picked up.
        private readonly Dictionary<string, CachedIndex> indices = new Dictionary<string, CachedIndex>();
        // Serializes every operation: saves are fire-and-forget and "Save All" starts many at once.
        private readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);
        private bool initialized = false;

        private static readonly JsonSerializerOptions WriteOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public Func<string, Task<string>> GetProjectRoot { get; set; }
        public ChronosOptionsPage Settings { get; set; }

        public HistoryStorage()
            : this(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), ".chronos-history"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ChronosHistoryVS"))
        {
        }

        internal HistoryStorage(string globalStorageRoot, string legacyStorageRoot)
        {
            this.globalStorageRoot = globalStorageRoot;
            this.legacyStorageRoot = legacyStorageRoot;
        }

        // Mirrors the VS Code extension / Diff App hashing so project folder names line up.
        // Equivalent to the JS: hash = ((hash << 5) - hash) + char; truncated to int32.
        private static string GenerateProjectHash(string p)
        {
            int hash = 0;
            if (!string.IsNullOrEmpty(p))
            {
                foreach (char c in p)
                {
                    unchecked { hash = ((hash << 5) - hash) + c; }
                }
            }
            long abs = Math.Abs((long)hash);
            string hex = abs.ToString("x");
            return hex.Length > 8 ? hex.Substring(0, 8) : hex;
        }

        // Resolves the project root for a file (via the host-provided callback), then the
        // storage root + the path of that file relative to the project root.
        private async Task<(string storageRoot, string projectRoot, string relativePath)> GetContextAsync(string filePath)
        {
            string projectRoot = null;
            if (GetProjectRoot != null && !string.IsNullOrEmpty(filePath))
            {
                try { projectRoot = await GetProjectRoot(filePath); } catch { }
            }

            // Hashed and stored in the same form as VS Code's, so both tools share the folder.
            projectRoot = ProjectRootResolver.NormalizeRoot(projectRoot);

            string storageRoot;
            if (Settings != null && Settings.SaveInProjectFolder && !string.IsNullOrEmpty(projectRoot))
            {
                storageRoot = Path.Combine(projectRoot, ".history");
            }
            else if (!string.IsNullOrEmpty(projectRoot))
            {
                storageRoot = SharedStoreFor(projectRoot);
            }
            else
            {
                storageRoot = globalStorageRoot;
            }

            string relativePath = MakeRelative(projectRoot, filePath);
            return (storageRoot, projectRoot, relativePath);
        }

        // Path of file relative to root, using forward slashes (matches VS Code's stored form).
        private static string MakeRelative(string root, string filePath)
        {
            if (string.IsNullOrEmpty(filePath)) return filePath;
            if (string.IsNullOrEmpty(root)) return Path.GetFileName(filePath);
            try
            {
                string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string fullFile = Path.GetFullPath(filePath);
                if (fullFile.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                {
                    string rel = fullFile.Substring(fullRoot.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    return string.IsNullOrEmpty(rel) ? Path.GetFileName(filePath) : rel.Replace("\\", "/");
                }
            }
            catch { }
            return Path.GetFileName(filePath);
        }

        private sealed class CachedIndex
        {
            public HistoryIndex index;
            public string root;
            public (DateTime, long) stamp;
        }

        private async Task<T> LockedAsync<T>(Func<Task<T>> action)
        {
            await gate.WaitAsync();
            try { return await action(); }
            finally { gate.Release(); }
        }

        private static (DateTime, long) GetStamp(string path)
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.LastWriteTimeUtc, info.Length) : (DateTime.MinValue, -1L);
        }

        // Write-then-swap, so an interrupted write never leaves a truncated file behind.
        private static void WriteAtomic(string path, string content)
        {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, content);
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }

        public async Task ExportHistoryAsync(string destPath)
        {
            await InitAsync();
            await LockedAsync(async () =>
            {
                if (File.Exists(destPath)) File.Delete(destPath);
                await Task.Run(() => ZipFile.CreateFromDirectory(globalStorageRoot, destPath));
                return true;
            });
        }

        // Merges an exported archive back in: the root index plus every per-project folder.
        // Returns the number of snapshots that were added.
        public async Task<int> ImportHistoryAsync(string zipPath)
        {
            await InitAsync();
            string tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(tempDir);

            try {
                await Task.Run(() => ZipFile.ExtractToDirectory(zipPath, tempDir));

                return await LockedAsync(async () =>
                {
                    int added = await MergeRootAsync(tempDir, globalStorageRoot);
                    foreach (var sub in Directory.GetDirectories(tempDir))
                        added += await MergeRootAsync(sub, Path.Combine(globalStorageRoot, Path.GetFileName(sub)));
                    return added;
                });
            } finally {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }

        private async Task<int> MergeRootAsync(string sourceRoot, string targetRoot)
        {
            if (!File.Exists(GetIndexUri(sourceRoot))) return 0;

            var imported = await LoadIndexAsync(GetIndexUri(sourceRoot));
            indices.Remove(GetIndexUri(sourceRoot));
            var current = await LoadIndexAsync(GetIndexUri(targetRoot));

            var known = new HashSet<string>(current.snapshots.Select(s => s.id));
            int added = 0;
            foreach (var s in imported.snapshots)
            {
                // storagePath comes from the archive: accept plain file names only.
                if (string.IsNullOrEmpty(s.storagePath) || s.storagePath != Path.GetFileName(s.storagePath)) continue;
                string src = Path.Combine(sourceRoot, s.storagePath);
                if (!File.Exists(src) || !known.Add(s.id)) continue;

                Directory.CreateDirectory(targetRoot);
                File.Copy(src, Path.Combine(targetRoot, s.storagePath), true);
                current.snapshots.Add(s);
                added++;
            }

            if (added > 0)
            {
                if (current.workspace == null) current.workspace = imported.workspace;
                await SaveIndexAsync(current, GetIndexUri(targetRoot));
                if (current.workspace != null) await UpdateRegistryAsync(current.workspace);
            }
            return added;
        }

        public async Task InitAsync()
        {
            if (initialized) return;
            if (!Directory.Exists(globalStorageRoot))
            {
                await Task.Run(() => Directory.CreateDirectory(globalStorageRoot));
            }
            initialized = true;
        }

        private string GetNormalizedPath(string p)
        {
            if (string.IsNullOrEmpty(p)) return "";
            string s = p.Replace("\\", "/");
            if (s.StartsWith("./")) s = s.Substring(2);
            return s.TrimStart('/').ToLower();
        }

        // Stored paths are relative (current) or absolute (legacy). A relative path only means
        // something inside the project's own store; elsewhere it could be another project's file.
        private bool PathMatches(string storedPath, string relativeTarget, string absoluteTarget, bool ownRoot)
        {
            string s = GetNormalizedPath(storedPath);
            if (s.Length == 0) return false;
            return s == absoluteTarget || (ownRoot && s == relativeTarget);
        }

        private string GetIndexUri(string root) => Path.Combine(root, "index.json");

        // Throws when an existing index cannot be read, so that callers never replace it
        // with an empty one. An index that cannot be parsed is backed up first.
        private async Task<HistoryIndex> LoadIndexAsync(string indexUri)
        {
            var stamp = GetStamp(indexUri);
            if (indices.TryGetValue(indexUri, out var entry) && entry.stamp.Equals(stamp)) return entry.index;

            string root = Path.GetDirectoryName(indexUri);
            HistoryIndex index = null;
            if (File.Exists(indexUri))
            {
                string json = await Task.Run(() => File.ReadAllText(indexUri));
                try
                {
                    index = JsonSerializer.Deserialize<HistoryIndex>(json);
                }
                catch (JsonException) { }

                if (index?.snapshots == null && root == legacyStorageRoot)
                {
                    index = null; // the legacy root is never written to
                }
                else if (index?.snapshots == null)
                {
                    string backup = Path.Combine(root, $"index.corrupt-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.json");
                    File.Copy(indexUri, backup, true);
                    System.Diagnostics.Debug.WriteLine($"Chronos: unreadable index backed up to {backup}");
                    index = null;
                }
            }

            index = index ?? new HistoryIndex();
            indices[indexUri] = new CachedIndex { index = index, root = root, stamp = stamp };
            return index;
        }

        // For read-only views: one unreadable index must not hide all the others.
        private async Task<List<Snapshot>> ReadSnapshotsAsync(string root)
        {
            try { return (await LoadIndexAsync(GetIndexUri(root))).snapshots; }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Chronos: could not read index in {root}: {ex.Message}");
                return new List<Snapshot>();
            }
        }

        private async Task SaveIndexAsync(HistoryIndex index, string indexUri)
        {
            string json = JsonSerializer.Serialize(index, WriteOptions);
            string dir = Path.GetDirectoryName(indexUri);
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            try
            {
                await Task.Run(() => WriteAtomic(indexUri, json));
                indices[indexUri] = new CachedIndex { index = index, root = dir, stamp = GetStamp(indexUri) };
            }
            catch
            {
                indices.Remove(indexUri);
                throw;
            }
        }

        // Tags the local index with project metadata and mirrors it into the global
        // workspaces.json registry that the Diff App scans to discover projects.
        private async Task RegisterWorkspaceAsync(HistoryIndex index, string projectRoot)
        {
            if (string.IsNullOrEmpty(projectRoot)) return;

            if (index.workspace == null)
            {
                index.workspace = new WorkspaceMetadata
                {
                    id = GenerateProjectHash(projectRoot),
                    name = Path.GetFileName(projectRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                    rootPath = projectRoot,
                    lastActivity = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                };
            }
            else
            {
                index.workspace.lastActivity = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }

            await UpdateRegistryAsync(index.workspace);
        }

        private async Task UpdateRegistryAsync(WorkspaceMetadata workspace)
        {
            try
            {
                string registryUri = Path.Combine(globalStorageRoot, "workspaces.json");
                WorkspaceRegistry registry = new WorkspaceRegistry();
                if (File.Exists(registryUri))
                {
                    // A registry that cannot be read is left untouched (the outer catch).
                    string data = await Task.Run(() => File.ReadAllText(registryUri));
                    registry = JsonSerializer.Deserialize<WorkspaceRegistry>(data) ?? new WorkspaceRegistry();
                    if (registry.workspaces == null) registry.workspaces = new List<WorkspaceMetadata>();
                }

                int existing = registry.workspaces.FindIndex(w => w.id == workspace.id
                    || ProjectRootResolver.NormalizeRoot(w.rootPath) == ProjectRootResolver.NormalizeRoot(workspace.rootPath));
                if (existing >= 0) registry.workspaces[existing] = workspace;
                else registry.workspaces.Add(workspace);

                if (!Directory.Exists(globalStorageRoot)) Directory.CreateDirectory(globalStorageRoot);
                string outJson = JsonSerializer.Serialize(registry, WriteOptions);
                await Task.Run(() => WriteAtomic(registryUri, outJson));
            }
            catch { /* registry is best-effort */ }
        }

        public async Task<Snapshot> SaveSnapshotAsync(string filePath, string content, string eventType, string label = null, string description = null)
        {
            await InitAsync();

            var ctx = await GetContextAsync(filePath);
            if (ExclusionPolicy.IsSecretFile(filePath) || ExclusionPolicy.IsExcluded(ctx.relativePath, Settings?.ExcludePatterns)) return null;
            try
            {
                return await LockedAsync(() => AddSnapshotAsync(ctx, content, eventType, label, description));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Chronos: snapshot of {filePath} failed: {ex.Message}");
                return null;
            }
        }

        private async Task<Snapshot> AddSnapshotAsync((string storageRoot, string projectRoot, string relativePath) ctx, string content, string eventType, string label, string description)
        {
            string root = ctx.storageRoot;
            string indexUri = GetIndexUri(root);
            var index = await LoadIndexAsync(indexUri);

            string normalizedRelPath = GetNormalizedPath(ctx.relativePath);

            var lastSnapshot = index.snapshots
                .Where(s => GetNormalizedPath(s.filePath) == normalizedRelPath)
                .OrderByDescending(s => s.timestamp)
                .FirstOrDefault();

            if (eventType != "label" && lastSnapshot != null && !string.IsNullOrEmpty(lastSnapshot.storagePath))
            {
                string lastPath = Path.Combine(root, lastSnapshot.storagePath);
                if (File.Exists(lastPath))
                {
                    string lastContent = File.ReadAllText(lastPath);
                    if (lastContent == content) return null;
                }
            }

            string id = Guid.NewGuid().ToString();
            string storagePath = id;
            string fullPath = Path.Combine(root, storagePath);

            if (!Directory.Exists(root)) Directory.CreateDirectory(root);
            await Task.Run(() => File.WriteAllText(fullPath, content));

            var snapshot = new Snapshot
            {
                id = id,
                timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                filePath = ctx.relativePath,
                eventType = eventType,
                storagePath = storagePath,
                label = label,
                description = description
            };

            index.snapshots.Add(snapshot);
            // Only a project's own store is pruned.
            var pruned = ctx.projectRoot == null ? new List<Snapshot>() : Prune(index, root);
            await RegisterWorkspaceAsync(index, ctx.projectRoot);
            await SaveIndexAsync(index, indexUri);
            DeleteBlobs(root, pruned, index);

            return snapshot;
        }

        public async Task<List<Snapshot>> GetHistoryForFileAsync(string filePath)
        {
            await InitAsync();

            var ctx = await GetContextAsync(filePath);
            // Match against both the relative (current) and absolute (legacy) forms.
            string normalizedRel = GetNormalizedPath(ctx.relativePath);
            string normalizedAbs = GetNormalizedPath(filePath);

            return await LockedAsync(async () =>
            {
                var results = new List<Snapshot>();

                // Relative paths are matched against the root each store was written for.
                var stores = new List<(string store, string relativePath)> { (ctx.storageRoot, normalizedRel) };
                stores.AddRange(FindStoresForFile(filePath));
                // The shared and legacy roots only ever match absolute paths.
                stores.Add((globalStorageRoot, null));
                if (Directory.Exists(legacyStorageRoot)) stores.Add((legacyStorageRoot, null));

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (store, relativePath) in stores)
                {
                    if (string.IsNullOrEmpty(store) || !seen.Add(store)) continue;
                    var snapshots = await ReadSnapshotsAsync(store);
                    results.AddRange(snapshots.Where(s => PathMatches(s.filePath, relativePath, normalizedAbs, relativePath != null)));
                }

                return results
                    .GroupBy(s => s.id)
                    .Select(g => g.First())
                    .OrderByDescending(s => s.timestamp)
                    .ToList();
            });
        }

        public async Task<List<Snapshot>> GetAllHistoryAsync()
        {
            await InitAsync();
            return await LockedAsync(async () =>
            {
                var results = new List<Snapshot>();
                foreach (var root in EnumerateKnownRoots())
                {
                    results.AddRange(await ReadSnapshotsAsync(root));
                }

                return results
                    .GroupBy(s => s.id)
                    .Select(g => g.First())
                    .OrderByDescending(s => s.timestamp)
                    .ToList();
            });
        }

        // History of the project that contains filePath, including its legacy entries.
        public async Task<List<Snapshot>> GetProjectHistoryAsync(string filePath)
        {
            await InitAsync();
            var ctx = await GetContextAsync(filePath);
            if (string.IsNullOrEmpty(ctx.projectRoot)) return await GetAllHistoryAsync();

            return await LockedAsync(async () =>
            {
                var results = new List<Snapshot>(await ReadSnapshotsAsync(ctx.storageRoot));
                foreach (var (store, root) in await FindStoresInProjectAsync(ctx.projectRoot))
                {
                    if (string.Equals(store, ctx.storageRoot, StringComparison.OrdinalIgnoreCase)) continue;
                    results.AddRange((await ReadSnapshotsAsync(store)).Select(s => Rebase(s, root, ctx.projectRoot)));
                }
                if (Directory.Exists(legacyStorageRoot))
                {
                    string prefix = GetNormalizedPath(ctx.projectRoot).TrimEnd('/') + "/";
                    results.AddRange((await ReadSnapshotsAsync(legacyStorageRoot))
                        .Where(s => GetNormalizedPath(s.filePath).StartsWith(prefix, StringComparison.Ordinal)));
                }

                return results
                    .GroupBy(s => s.id)
                    .Select(g => g.First())
                    .OrderByDescending(s => s.timestamp)
                    .ToList();
            });
        }

        // Every root on disk plus those loaded this session (e.g. project .history folders).
        private List<string> EnumerateKnownRoots() =>
            EnumerateAllRoots()
                .Concat(indices.Values.Select(e => e.root))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

        // Absolute path of the file a snapshot was taken from, or null if it cannot be
        // determined. The file itself may no longer exist.
        public async Task<string> ResolveSnapshotFilePathAsync(string snapshotId)
        {
            await InitAsync();
            return await LockedAsync(async () =>
            {
                foreach (var root in EnumerateKnownRoots())
                {
                    var snapshot = (await ReadSnapshotsAsync(root)).FirstOrDefault(s => s.id == snapshotId);
                    if (snapshot == null || string.IsNullOrEmpty(snapshot.filePath)) continue;

                    string stored = snapshot.filePath.Replace('/', Path.DirectorySeparatorChar);
                    if (Path.IsPathRooted(stored)) return Path.GetFullPath(stored);

                    // A .history folder sits inside its project, even if the project was moved.
                    string projectRoot = string.Equals(Path.GetFileName(root), ".history", StringComparison.OrdinalIgnoreCase)
                        ? Path.GetDirectoryName(root)
                        : indices[GetIndexUri(root)].index.workspace?.rootPath;
                    return string.IsNullOrEmpty(projectRoot) ? null : ProjectRootResolver.ToLocalPath(Path.GetFullPath(Path.Combine(projectRoot, stored)));
                }
                return null;
            });
        }

        // All roots for a global view: every per-project subfolder under the shared root,
        // the shared root itself, and the legacy root.
        private IEnumerable<string> EnumerateAllRoots()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(globalStorageRoot))
            {
                if (seen.Add(globalStorageRoot)) yield return globalStorageRoot;
                string[] subs = null;
                try { subs = Directory.GetDirectories(globalStorageRoot); } catch { }
                if (subs != null)
                {
                    foreach (var sub in subs)
                        if (seen.Add(sub)) yield return sub;
                }
            }
            if (Directory.Exists(legacyStorageRoot) && seen.Add(legacyStorageRoot)) yield return legacyStorageRoot;
        }

        public async Task<string> GetSnapshotContentAsync(Snapshot snapshot)
        {
            if (snapshot == null || string.IsNullOrEmpty(snapshot.storagePath)) return null;

            // Check every root we know about (global + legacy + subfolders + loaded indices).
            foreach (var root in EnumerateKnownRoots())
            {
                string fullPath = Path.Combine(root, snapshot.storagePath);
                if (File.Exists(fullPath))
                {
                    return await Task.Run(() => File.ReadAllText(fullPath));
                }
            }

            return null;
        }
    }
}
