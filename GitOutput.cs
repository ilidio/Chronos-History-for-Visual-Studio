using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ChronosHistoryVS
{
    // One version of a tracked block of lines: where it is in that version
    // (snapshot.relevantRange) and where it was in the version before.
    internal class BlockVersion
    {
        public Snapshot snapshot;
        public string path;             // repository path in this version; files get renamed
        public string oldPath;
        public SelectionRange oldRange; // null when the block did not exist before
        public bool hasPatch;
    }

    // Parsing of git CLI output, kept free of Visual Studio dependencies so it can be tested.
    internal static class GitOutput
    {
        // Fields are separated by a control character: commit subjects may contain '|'.
        public const string LogFormat = "--pretty=format:%H%x1f%at%x1f%an%x1f%s";

        public static List<Snapshot> ParseLog(string output, string filePath)
        {
            var list = new List<Snapshot>();
            foreach (var line in (output ?? "").Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('\x1f');
                if (parts.Length < 4 || !long.TryParse(parts[1], out long seconds)) continue;
                list.Add(new Snapshot
                {
                    id = parts[0],
                    timestamp = seconds * 1000,
                    eventType = "git",
                    description = parts[2],
                    label = string.Join("\x1f", parts.Skip(3)),
                    filePath = filePath
                });
            }
            return list;
        }

        private static readonly Regex HunkHeader = new Regex(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@");

        // Output of "git log -L" with LogFormat and a/ b/ prefixes, newest first. The hunks give the
        // place of the block in each commit, the file headers its path at that time.
        public static List<BlockVersion> ParseLineLog(string output, string filePath, string path, SelectionRange range)
        {
            var list = new List<BlockVersion>();
            BlockVersion current = null;
            int oldLeft = 0, newLeft = 0;
            foreach (var raw in (output ?? "").Split('\n'))
            {
                // Inside a hunk only the counts tell content from headers ("--- x" may be a deleted "-- x").
                if (oldLeft > 0 || newLeft > 0)
                {
                    if (raw.StartsWith("-")) oldLeft--;
                    else if (raw.StartsWith("+")) newLeft--;
                    else if (!raw.StartsWith("\\")) { oldLeft--; newLeft--; }
                    continue;
                }

                string line = raw.TrimEnd('\r', '\t');
                var commit = ParseLog(line, filePath).FirstOrDefault();
                if (commit != null)
                {
                    if (current != null) { path = current.oldPath ?? path; range = current.oldRange ?? range; }
                    current = new BlockVersion { snapshot = commit, path = path, oldPath = path };
                    commit.relevantRange = range;
                    list.Add(current);
                    continue;
                }
                if (current == null) continue;

                if (line.StartsWith("--- ")) current.oldPath = line.StartsWith("--- a/") ? line.Substring(6) : null;
                else if (line.StartsWith("+++ b/")) current.path = line.Substring(6);
                else
                {
                    var match = HunkHeader.Match(line);
                    if (!match.Success) continue;
                    oldLeft = match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : 1;
                    newLeft = match.Groups[4].Success ? int.Parse(match.Groups[4].Value) : 1;
                    var first = current.hasPatch ? current : null;
                    current.oldRange = Extend(first?.oldRange, int.Parse(match.Groups[1].Value), oldLeft);
                    current.snapshot.relevantRange = Extend(first?.snapshot.relevantRange, int.Parse(match.Groups[3].Value), newLeft);
                    current.hasPatch = true;
                }
            }
            return list;
        }

        private static SelectionRange Extend(SelectionRange range, int start, int count)
        {
            if (count == 0) return range;
            return new SelectionRange(range == null ? start - 1 : Math.Min(range.startLine, start - 1), start + count - 2);
        }

        // Text of a committed file. Files saved by older Windows tools may be in the ANSI code page.
        public static string DecodeText(byte[] bytes)
        {
            foreach (var encoding in new[] { new UTF8Encoding(false, true), Encoding.Default })
            {
                try
                {
                    using (var reader = new StreamReader(new MemoryStream(bytes), encoding, true)) return reader.ReadToEnd();
                }
                catch (DecoderFallbackException) { }
            }
            return null;
        }

        private static readonly Regex BlameHeader = new Regex(@"^[0-9a-f]{40,64} \d+ (\d+)");

        // Output of "git blame --line-porcelain": 0-based line number -> author time in ms.
        public static Dictionary<int, long> ParseLinePorcelain(string output)
        {
            var result = new Dictionary<int, long>();
            int line = -1;
            long time = 0;
            foreach (var text in (output ?? "").Split('\n'))
            {
                if (text.StartsWith("\t"))
                {
                    if (line >= 0) result[line] = time;
                    line = -1;
                }
                else if (text.StartsWith("author-time "))
                {
                    if (long.TryParse(text.Substring(12).Trim(), out long seconds)) time = seconds * 1000;
                }
                else
                {
                    var match = BlameHeader.Match(text);
                    if (match.Success) line = int.Parse(match.Groups[1].Value) - 1;
                }
            }
            return result;
        }
    }
}
