using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using LibGit2Sharp;

namespace ChronosHistoryVS
{
    public class HistoryFilter
    {
        private readonly HistoryStorage storage;

        public HistoryFilter(HistoryStorage storage)
        {
            this.storage = storage;
        }

        public async Task<List<Snapshot>> FilterHistoryForSelectionAsync(List<Snapshot> history, string filePath, SelectionRange selection)
        {
            if (history == null || history.Count == 0) return new List<Snapshot>();
            var sortedHistory = history.OrderByDescending(s => s.timestamp).ToList();
            var relevantSnapshots = new List<Snapshot>();

            // Snapshots whose content is missing are skipped.
            var versions = new List<(Snapshot snapshot, string content)>();
            foreach (var s in sortedHistory)
            {
                try
                {
                    string content = await storage.GetSnapshotContentAsync(s);
                    if (content != null) versions.Add((s, content));
                }
                catch (IOException) { }
            }
            if (versions.Count == 0) return relevantSnapshots;

            // The selection refers to the file as it is now; map it onto the newest snapshot.
            string currentContent = File.Exists(filePath) ? File.ReadAllText(filePath) : versions[0].content;
            var currentRange = MapRangeBackwards(selection, ComputeHunks(versions[0].content, currentContent));

            for (int i = 0; currentRange != null && i < versions.Count; i++)
            {
                if (i == versions.Count - 1)
                {
                    relevantSnapshots.Add(WithRange(versions[i].snapshot, currentRange));
                    break;
                }

                var hunks = ComputeHunks(versions[i + 1].content, versions[i].content);
                if (IsRelevant(currentRange, hunks))
                {
                    relevantSnapshots.Add(WithRange(versions[i].snapshot, currentRange));
                }
                // Null once the block no longer exists in older versions.
                currentRange = MapRangeBackwards(currentRange, hunks);
            }
            return relevantSnapshots;
        }

        // A copy, so that the range is not written back into the cached (and persisted) index.
        private static Snapshot WithRange(Snapshot s, SelectionRange range) => new Snapshot
        {
            id = s.id,
            timestamp = s.timestamp,
            filePath = s.filePath,
            eventType = s.eventType,
            storagePath = s.storagePath,
            label = s.label,
            description = s.description,
            linesAdded = s.linesAdded,
            linesDeleted = s.linesDeleted,
            pinned = s.pinned,
            relevantRange = new SelectionRange(range.startLine, range.endLine)
        };

        public async Task<List<Snapshot>> FilterGitHistoryForSelectionAsync(string filePath, SelectionRange range, string repoRoot, string relativePath)
        {
            return await Task.Run(async () => {
                var list = new List<Snapshot>();
                if (string.IsNullOrEmpty(repoRoot) || string.IsNullOrEmpty(relativePath)) return list;

                bool nativeFailed = false;
                try {
                    using (var repo = new Repository(repoRoot)) {
                        var logEntries = repo.Commits.QueryBy(relativePath, new CommitFilter { SortBy = CommitSortStrategies.Time });
                        var currentRange = range;
                        foreach (var entry in logEntries) {
                            var commit = entry.Commit;
                            var parent = commit.Parents.FirstOrDefault();
                            var newBlob = commit.Tree[relativePath]?.Target as Blob;
                            string newContent = newBlob?.GetContentText() ?? "";
                            if (parent != null) {
                                var oldBlob = parent.Tree[relativePath]?.Target as Blob;
                                string oldContent = oldBlob?.GetContentText() ?? "";
                                var hunks = ComputeHunks(oldContent, newContent);
                                if (IsRelevant(currentRange, hunks)) {
                                    list.Add(new Snapshot { id = commit.Sha, timestamp = commit.Author.When.ToUnixTimeMilliseconds(), eventType = "git", label = commit.MessageShort, description = commit.Author.Name, filePath = filePath, relevantRange = new SelectionRange(currentRange.startLine, currentRange.endLine) });
                                }
                                currentRange = MapRangeBackwards(currentRange, hunks);
                                if (currentRange == null) break;
                            } else {
                                list.Add(new Snapshot { id = commit.Sha, timestamp = commit.Author.When.ToUnixTimeMilliseconds(), eventType = "git", label = commit.MessageShort, description = commit.Author.Name, filePath = filePath, relevantRange = new SelectionRange(currentRange.startLine, currentRange.endLine) });
                            }
                        }
                        return list;
                    }
                } catch { nativeFailed = true; }

                if (nativeFailed || list.Count == 0) {
                    try {
                        int start = Math.Max(1, range.startLine + 1);
                        int end = Math.Max(start, range.endLine + 1);
                        // Use a more robust log -L call. We use -n 100 to avoid excessive wait times on huge files.
                        string output = await RunGitCommandAsync(repoRoot, $"log -L {start},{end}:\"{relativePath}\" -n 100 -s --pretty=format:\"%H|%at|%an|%s\"");
                        
                        if (string.IsNullOrEmpty(output)) {
                            // If log -L failed, it might be due to line count mismatch. Try without -L as a last resort.
                            output = await RunGitCommandAsync(repoRoot, $"log -- \":(icase){relativePath}\" -n 50 --pretty=format:\"%H|%at|%an|%s\"");
                        }

                        if (!string.IsNullOrEmpty(output)) {
                            var lines = output.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
                            foreach (var line in lines) {
                                var parts = line.Trim('"').Split('|');
                                if (parts.Length >= 4) {
                                    list.Add(new Snapshot { 
                                        id = parts[0], 
                                        timestamp = long.Parse(parts[1]) * 1000, 
                                        eventType = "git", 
                                        label = parts[3], 
                                        description = parts[2], 
                                        filePath = filePath, 
                                        relevantRange = range 
                                    });
                                }
                            }
                        }
                    } catch { }
                }
                return list;
            });
        }

        private async Task<string> RunGitCommandAsync(string workingDirectory, string arguments)
        {
            try {
                var startInfo = new System.Diagnostics.ProcessStartInfo { FileName = "git", Arguments = arguments, WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, UseShellExecute = false, CreateNoWindow = true };
                using (var process = System.Diagnostics.Process.Start(startInfo)) {
                    string output = await process.StandardOutput.ReadToEndAsync();
                    process.WaitForExit();
                    return process.ExitCode == 0 ? output : "";
                }
            } catch { return ""; }
        }

        public string GetRelativePath(string repoRoot, string filePath)
        {
            try {
                string fullRoot = Path.GetFullPath(repoRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string fullFile = Path.GetFullPath(filePath);
                if (fullFile.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)) {
                    string relative = fullFile.Substring(fullRoot.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    return string.IsNullOrEmpty(relative) ? "." : relative.Replace("\\", "/");
                }
                Uri rootUri = new Uri(fullRoot.EndsWith(Path.DirectorySeparatorChar.ToString()) ? fullRoot : fullRoot + Path.DirectorySeparatorChar);
                Uri fileUri = new Uri(fullFile);
                if (rootUri.IsBaseOf(fileUri)) return Uri.UnescapeDataString(rootUri.MakeRelativeUri(fileUri).ToString());
            } catch { }
            return filePath;
        }

        // Above this size the changed middle section is treated as a single block.
        private const long MaxDiffCells = 4_000_000;

        private static string[] SplitLines(string content) =>
            (content ?? "").Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);

        // Changed regions between two versions (0-based, no context lines).
        private static List<DiffHunk> ComputeHunks(string oldContent, string newContent)
        {
            var oldLines = SplitLines(oldContent);
            var newLines = SplitLines(newContent);

            int start = 0;
            while (start < oldLines.Length && start < newLines.Length && oldLines[start] == newLines[start]) start++;

            int oldEnd = oldLines.Length, newEnd = newLines.Length;
            while (oldEnd > start && newEnd > start && oldLines[oldEnd - 1] == newLines[newEnd - 1]) { oldEnd--; newEnd--; }

            var hunks = new List<DiffHunk>();
            int n = oldEnd - start, m = newEnd - start;
            if (n == 0 && m == 0) return hunks;
            if (n == 0 || m == 0 || (long)n * m > MaxDiffCells)
            {
                hunks.Add(new DiffHunk { OldStart = start, OldLines = n, NewStart = start, NewLines = m });
                return hunks;
            }

            // Longest common subsequence of the lines that differ.
            var lcs = new int[n + 1, m + 1];
            for (int i = n - 1; i >= 0; i--)
                for (int j = m - 1; j >= 0; j--)
                    lcs[i, j] = oldLines[start + i] == newLines[start + j]
                        ? lcs[i + 1, j + 1] + 1
                        : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);

            DiffHunk hunk = null;
            int x = 0, y = 0;
            while (x < n || y < m)
            {
                if (x < n && y < m && oldLines[start + x] == newLines[start + y])
                {
                    if (hunk != null) { hunks.Add(hunk); hunk = null; }
                    x++; y++;
                    continue;
                }

                if (hunk == null) hunk = new DiffHunk { OldStart = start + x, NewStart = start + y };
                if (y >= m || (x < n && lcs[x + 1, y] >= lcs[x, y + 1])) { hunk.OldLines++; x++; }
                else { hunk.NewLines++; y++; }
            }
            if (hunk != null) hunks.Add(hunk);
            return hunks;
        }

        // Ranges and hunks are in the coordinates of the newer version. A pure deletion
        // has no lines there, and counts when it falls inside the range.
        private static bool IsRelevant(SelectionRange range, List<DiffHunk> hunks)
        {
            return hunks.Any(h => h.NewLines == 0
                ? h.NewStart > range.startLine && h.NewStart <= range.endLine
                : h.NewStart <= range.endLine && h.NewStart + h.NewLines > range.startLine);
        }

        // The same block in the older version, or null if it did not exist there.
        private static SelectionRange MapRangeBackwards(SelectionRange range, List<DiffHunk> hunks)
        {
            int start = MapLineBackwards(range.startLine, hunks, false);
            int end = MapLineBackwards(range.endLine, hunks, true);
            return end < start ? null : new SelectionRange(start, end);
        }

        private static int MapLineBackwards(int line, List<DiffHunk> hunks, bool isEnd)
        {
            int shift = 0;
            foreach (var h in hunks)
            {
                if (h.NewStart + h.NewLines <= line) shift += h.OldLines - h.NewLines;
                else if (h.NewStart <= line) return isEnd ? h.OldStart + h.OldLines - 1 : h.OldStart;
                else break;
            }
            return line + shift;
        }

        private class DiffHunk { public int OldStart { get; set; } public int OldLines { get; set; } public int NewStart { get; set; } public int NewLines { get; set; } }
    }
}
