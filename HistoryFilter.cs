using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ChronosHistoryVS
{
    public class HistoryFilter
    {
        private readonly HistoryStorage storage;

        public HistoryFilter(HistoryStorage storage)
        {
            this.storage = storage;
        }

        public async Task<List<Snapshot>> FilterHistoryForSelectionAsync(List<Snapshot> history, string filePath, SelectionRange selection, string currentContent = null)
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

            // The selection refers to what the editor shows, unsaved changes included; map it onto the newest snapshot.
            currentContent = currentContent ?? (File.Exists(filePath) ? File.ReadAllText(filePath) : versions[0].content);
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

        public const string UncommittedId = "uncommitted";

        // The commits that changed the selected lines, newest first, preceded by an entry for their
        // uncommitted changes, if any. currentContent is what the editor shows (null: the file on
        // disk): the selection counts lines there, git counts them in HEAD. Null when the file has
        // not been committed.
        internal async Task<List<BlockVersion>> FilterGitHistoryForSelectionAsync(string filePath, SelectionRange range, string repoRoot, string relativePath, string currentContent = null)
        {
            if (string.IsNullOrEmpty(repoRoot) || string.IsNullOrEmpty(relativePath)) return null;

            string head = await ReadCommittedAsync(repoRoot, "HEAD", relativePath);
            if (head == null)
            {
                // Windows ignores case, a commit does not: the name may differ only in that.
                string names = await RunGitCommandAsync(repoRoot, "-c core.quotepath=off ls-tree -r --name-only HEAD");
                relativePath = names.Split('\n').Select(n => n.TrimEnd('\r')).FirstOrDefault(n => string.Equals(n, relativePath, StringComparison.OrdinalIgnoreCase));
                head = relativePath == null ? null : await ReadCommittedAsync(repoRoot, "HEAD", relativePath);
                if (head == null) return null;
            }

            string current = currentContent ?? (File.Exists(filePath) ? File.ReadAllText(filePath) : head);
            var committed = MapRangeBackwards(range, ComputeHunks(head, current));
            // The empty line after the last line break is not a line to git.
            int gitLines = SplitLines(head).Length - (head.Length == 0 || head.EndsWith("\n") ? 1 : 0);
            if (committed != null && committed.endLine >= gitLines)
                committed = committed.startLine >= gitLines ? null : new SelectionRange(committed.startLine, gitLines - 1);

            var list = new List<BlockVersion>();
            var currentLines = BlockLines(current, range);
            var committedLines = BlockLines(head, committed);
            if (committed == null ? currentLines.Any(l => l.Length > 0) : !TrimLastEmpty(currentLines).SequenceEqual(TrimLastEmpty(committedLines)))
            {
                list.Add(new BlockVersion
                {
                    snapshot = new Snapshot { id = UncommittedId, timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), eventType = "local", label = "Uncommitted changes", filePath = filePath, relevantRange = range },
                    oldPath = relativePath,
                    oldRange = committed
                });
            }
            if (committed == null) return list;

            // git follows the lines, through renames too. -n keeps huge files responsive.
            string output = await RunGitCommandAsync(repoRoot, $"-c core.quotepath=off -c color.ui=false log -L {committed.startLine + 1},{committed.endLine + 1}:\"{relativePath}\" -n 100 --no-ext-diff --src-prefix=a/ --dst-prefix=b/ {GitOutput.LogFormat}");
            var commits = GitOutput.ParseLineLog(output, filePath, relativePath, committed);

            // git prints no patch for merges.
            foreach (var merge in commits.Where(c => !c.hasPatch))
            {
                string after = await ReadCommittedAsync(repoRoot, merge.snapshot.id, merge.path);
                string before = await ReadCommittedAsync(repoRoot, merge.snapshot.id + "^1", merge.path);
                merge.oldRange = after == null || before == null ? null : MapRangeBackwards(merge.snapshot.relevantRange, ComputeHunks(before, after));
            }
            list.AddRange(commits);
            return list;
        }

        internal static string[] BlockLines(string content, SelectionRange range) =>
            content == null || range == null ? new string[0] : SplitLines(content).Skip(range.startLine).Take(range.endLine - range.startLine + 1).ToArray();

        private static IEnumerable<string> TrimLastEmpty(string[] lines) =>
            lines.Length > 0 && lines[lines.Length - 1].Length == 0 ? lines.Take(lines.Length - 1) : lines;

        // Where a block of one text is in another version of it, or null if it is gone.
        internal static SelectionRange MoveRange(SelectionRange range, string from, string to) =>
            MapRangeBackwards(range, ComputeHunks(to, from));

        // A file as it was in a commit, or null if it was not there.
        internal static async Task<string> ReadCommittedAsync(string repoRoot, string commit, string path)
        {
            byte[] bytes = await RunGitAsync(repoRoot, $"show \"{commit}:{path}\"");
            return bytes == null ? null : GitOutput.DecodeText(bytes);
        }

        private static async Task<string> RunGitCommandAsync(string workingDirectory, string arguments)
        {
            byte[] bytes = await RunGitAsync(workingDirectory, arguments);
            return bytes == null ? "" : Encoding.UTF8.GetString(bytes);
        }

        // Standard output, or null when git fails or is not installed.
        private static async Task<byte[]> RunGitAsync(string workingDirectory, string arguments)
        {
            try {
                var startInfo = new System.Diagnostics.ProcessStartInfo { FileName = "git", Arguments = arguments, WorkingDirectory = workingDirectory, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
                using (var process = System.Diagnostics.Process.Start(startInfo))
                using (var output = new MemoryStream()) {
                    await process.StandardOutput.BaseStream.CopyToAsync(output);
                    process.WaitForExit();
                    return process.ExitCode == 0 ? output.ToArray() : null;
                }
            } catch { return null; }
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
