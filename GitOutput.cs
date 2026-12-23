using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ChronosHistoryVS
{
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
