using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ChronosHistoryVS
{
    // Retention.
    public partial class HistoryStorage
    {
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
