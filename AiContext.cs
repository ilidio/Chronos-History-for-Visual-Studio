using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ChronosHistoryVS
{
    // What may be sent to the AI service. Free of Visual Studio dependencies so it can be tested.
    internal sealed class AiChanges
    {
        public string Diff = "";
        public bool Staged;
        public bool Truncated;
        public List<string> Sent = new List<string>();      // diff included
        public List<string> Omitted = new List<string>();   // name only: over the size limit
        public List<string> Untracked = new List<string>(); // name only
        public List<string> Secret = new List<string>();    // nothing is sent

        public bool IsEmpty => Sent.Count == 0 && Omitted.Count == 0 && Untracked.Count == 0;
    }

    internal static class AiContext
    {
        public const int MaxDiffChars = 60000;
        private const int MaxNames = 100;
        private const int ListedInConfirmation = 25;
        private const string TruncationMark = "\n[diff truncated]\n";
        private const string DiffOptions = "--no-ext-diff --no-textconv --no-color -M";

        // "git diff --name-status -z": status, then one path (two for renames and copies).
        public static List<string[]> ParseNameStatus(string output)
        {
            var result = new List<string[]>();
            var tokens = (output ?? "").Split('\0');
            for (int i = 0; i < tokens.Length; i++)
            {
                string status = tokens[i].Trim();
                if (status.Length == 0) continue;
                int count = status[0] == 'R' || status[0] == 'C' ? 2 : 1;
                if (i + count >= tokens.Length) break;
                result.Add(tokens.Skip(i + 1).Take(count).ToArray());
                i += count;
            }
            return result;
        }

        // Staged changes if there are any, otherwise everything that differs from HEAD.
        // git runs one command in the repository root and returns "" when it fails.
        public static async Task<AiChanges> CollectAsync(Func<string, Task<string>> git, int maxChars = MaxDiffChars)
        {
            var changes = new AiChanges();
            var entries = ParseNameStatus(await git("diff --cached --name-status -z -M"));
            changes.Staged = entries.Count > 0;
            if (!changes.Staged) entries = ParseNameStatus(await git("diff HEAD --name-status -z -M"));
            string source = changes.Staged ? "--cached" : "HEAD";

            var diff = new StringBuilder();
            foreach (var paths in entries)
            {
                string name = paths[paths.Length - 1];
                // A secret renamed to an innocent name still has secret content.
                if (paths.Any(ExclusionPolicy.IsSecretFile)) { changes.Secret.Add(name); continue; }
                if (diff.Length >= maxChars) { changes.Omitted.Add(name); changes.Truncated = true; continue; }

                string pathspecs = string.Join(" ", paths.Select(p => $"\"{p}\""));
                string part = await git($"--literal-pathspecs diff {source} {DiffOptions} -- {pathspecs}");
                if (part.Length == 0) { changes.Omitted.Add(name); continue; }
                if (part.Length > maxChars - diff.Length)
                {
                    part = part.Substring(0, maxChars - diff.Length) + TruncationMark;
                    changes.Truncated = true;
                }
                diff.Append(part);
                changes.Sent.Add(name);
            }
            changes.Diff = diff.ToString();

            var untracked = (await git("ls-files --others --exclude-standard -z"))
                .Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(p => !p.StartsWith(".history/"));
            foreach (var path in untracked)
            {
                if (ExclusionPolicy.IsSecretFile(path)) changes.Secret.Add(path);
                else if (changes.Untracked.Count < MaxNames) changes.Untracked.Add(path);
                else changes.Truncated = true;
            }
            return changes;
        }

        public static string Truncate(string text, int maxChars, out bool truncated)
        {
            text = text ?? "";
            truncated = text.Length > maxChars;
            return truncated ? text.Substring(0, maxChars) + TruncationMark : text;
        }

        public static string CommitPrompt(AiChanges changes, string language)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"You are an expert developer. Write a Git commit message in {language}, in Conventional Commits format, for the changes below. Reply with the message only.");
            AppendNames(sb, "Other changed files (diff omitted):", changes.Omitted.Take(MaxNames));
            AppendNames(sb, changes.Staged ? "Untracked files (not staged):" : "New untracked files:", changes.Untracked);
            if (changes.Diff.Length > 0) sb.AppendLine("Diff:").AppendLine(changes.Diff);
            return sb.ToString();
        }

        private static void AppendNames(StringBuilder sb, string title, IEnumerable<string> names)
        {
            var list = names.ToList();
            if (list.Count == 0) return;
            sb.AppendLine(title);
            foreach (var name in list) sb.AppendLine("- " + name);
        }

        // The body of the confirmation shown before sending.
        public static string Describe(AiChanges changes)
        {
            var sb = new StringBuilder();
            Section(sb, changes.Staged ? "Diff of staged changes in:" : "Diff of uncommitted changes in:", changes.Sent);
            Section(sb, "File names only (diff too large or unavailable):", changes.Omitted);
            Section(sb, "Names of untracked files (no content):", changes.Untracked);
            if (changes.Truncated) sb.AppendLine($"The changes are too large and were truncated (limit: {MaxDiffChars} characters).");
            Section(sb, "NOT sent, because they may hold secrets:", changes.Secret);
            return sb.ToString();
        }

        private static void Section(StringBuilder sb, string title, List<string> names)
        {
            if (names.Count == 0) return;
            sb.AppendLine(title);
            foreach (var name in names.Take(ListedInConfirmation)) sb.AppendLine("  " + name);
            if (names.Count > ListedInConfirmation) sb.AppendLine($"  ... and {names.Count - ListedInConfirmation} more");
            sb.AppendLine();
        }

        // Line diff of two versions of a file, with three lines of context.
        public static string UnifiedDiff(string oldContent, string newContent)
        {
            var a = Lines(oldContent);
            var b = Lines(newContent);
            int start = 0;
            while (start < a.Length && start < b.Length && a[start] == b[start]) start++;
            int endA = a.Length, endB = b.Length;
            while (endA > start && endB > start && a[endA - 1] == b[endB - 1]) { endA--; endB--; }
            int n = endA - start, m = endB - start;
            if (n == 0 && m == 0) return "";

            var ops = new List<KeyValuePair<char, string>>();
            for (int i = 0; i < start; i++) ops.Add(Op(' ', a[i]));
            // Very large rewrites are shown as one removed and one added block.
            bool useLcs = (long)n * m <= 4_000_000;
            var lcs = useLcs ? new int[n + 1, m + 1] : null;
            if (useLcs)
                for (int i = n - 1; i >= 0; i--)
                    for (int j = m - 1; j >= 0; j--)
                        lcs[i, j] = a[start + i] == b[start + j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            int x = 0, y = 0;
            while (x < n || y < m)
            {
                if (useLcs && x < n && y < m && a[start + x] == b[start + y]) { ops.Add(Op(' ', a[start + x])); x++; y++; }
                else if (x < n && (y >= m || !useLcs || lcs[x + 1, y] >= lcs[x, y + 1])) ops.Add(Op('-', a[start + x++]));
                else ops.Add(Op('+', b[start + y++]));
            }
            for (int i = endA; i < a.Length; i++) ops.Add(Op(' ', a[i]));

            var keep = new bool[ops.Count];
            for (int i = 0; i < ops.Count; i++)
                if (ops[i].Key != ' ')
                    for (int k = Math.Max(0, i - 3); k <= Math.Min(ops.Count - 1, i + 3); k++) keep[k] = true;

            var sb = new StringBuilder();
            for (int i = 0; i < ops.Count; i++)
            {
                if (!keep[i]) continue;
                if (i == 0 || !keep[i - 1]) sb.Append("@@\n");
                sb.Append(ops[i].Key).Append(ops[i].Value).Append('\n');
            }
            return sb.ToString();
        }

        private static KeyValuePair<char, string> Op(char kind, string line) => new KeyValuePair<char, string>(kind, line);

        private static string[] Lines(string content) =>
            string.IsNullOrEmpty(content) ? new string[0] : content.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
    }
}
