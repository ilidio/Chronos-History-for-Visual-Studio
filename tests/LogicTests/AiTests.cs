using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ChronosHistoryVS;

static class AiTests
{
    public static async Task RunAsync(string home, Func<string, string, string> git, Action<string, bool> check)
    {
        string repo = Path.Combine(home, "airepo");
        Directory.CreateDirectory(repo);
        Action<string, string> write = (name, text) => File.WriteAllText(Path.Combine(repo, name), text);
        Func<string, Task<string>> run = args => Task.FromResult(git(repo, args));

        git(repo, "init -q");
        write("code.txt", "one\n");
        write(".env", "TOKEN=old-secret\n");
        write("server.pem", "pem-secret\n" + string.Concat(Enumerable.Repeat("line\n", 20)));
        git(repo, "add -A");
        git(repo, "commit -q -m first");

        write("code.txt", "one\ntwo\n");
        write(".env", "TOKEN=new-secret\n");
        git(repo, "mv server.pem harmless.txt");
        write("new file.txt", "untracked-content\n");
        write("id_rsa", "rsa-secret\n");

        // only the rename is staged, and it comes from a secret file
        var staged = await AiContext.CollectAsync(run);
        var stagedPrompt = AiContext.CommitPrompt(staged, "English");
        check("renamed secret is not sent", staged.Staged && staged.Secret.Contains("harmless.txt") && !stagedPrompt.Contains("pem-secret"));

        git(repo, "reset -q");
        File.Move(Path.Combine(repo, "harmless.txt"), Path.Combine(repo, "server.pem"));
        var changes = await AiContext.CollectAsync(run);
        var prompt = AiContext.CommitPrompt(changes, "English");
        check("diff of uncommitted changes", !changes.Staged && changes.Sent.SequenceEqual(new[] { "code.txt" }) && prompt.Contains("+two"));
        check("secrets are not sent", !prompt.Contains("secret") && !prompt.Contains("id_rsa") && changes.Secret.Contains(".env") && changes.Secret.Contains("id_rsa"));
        check("untracked names without content", prompt.Contains("new file.txt") && !prompt.Contains("untracked-content"));

        git(repo, "add code.txt");
        write("code.txt", "one\ntwo\nunstaged\n");
        var preferred = await AiContext.CollectAsync(run);
        check("staged changes win", preferred.Staged && preferred.Diff.Contains("+two") && !preferred.Diff.Contains("unstaged"));

        var small = await AiContext.CollectAsync(run, 20);
        check("large diff is truncated and reported", small.Truncated && small.Diff.Contains("[diff truncated]") && AiContext.Describe(small).Contains("truncated"));

        check("line diff", AiContext.UnifiedDiff("a\nb\nc\n", "a\nB\nc\n") == "@@\n a\n-b\n+B\n c\n");
        check("no change, no diff", AiContext.UnifiedDiff("a\r\n", "a\n") == "");
        check("first version is all additions", AiContext.UnifiedDiff("", "x\ny") == "@@\n+x\n+y\n");
    }
}
