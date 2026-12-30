using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ChronosHistoryVS;

// History of the selected lines, with the rules of the JetBrains IDEs.
static class SelectionTests
{
    public static async Task RunAsync(string home, Func<string, string, string> git, Action<string, bool> check)
    {
        string repo = Path.Combine(home, "selection repo");
        Directory.CreateDirectory(Path.Combine(repo, "src"));
        string file = Path.Combine(repo, "src", "a \u00e7.cs"), renamed = Path.Combine(repo, "src", "b \u00e7.cs");
        const string name = "src/a \u00e7.cs", newName = "src/b \u00e7.cs";
        var filter = new HistoryFilter(new HistoryStorage(Path.Combine(home, "sel"), Path.Combine(home, "sel-legacy")));
        Action<string, string, string> commit = (path, text, message) =>
        {
            File.WriteAllText(path, text);
            git(repo, "add -A");
            git(repo, "commit -q -m \"" + message + "\"");
        };
        Func<List<BlockVersion>, string> labels = l => l == null ? "null" : string.Join("|", l.Select(v => v.snapshot.label));
        Action<string, string, string> same = (title, got, expected) => check(title + ": " + got, got == expected);
        const string dirty = "Uncommitted changes";

        git(repo, "init -q -b main");
        // Settings of the user that change the output of git.
        git(repo, "config diff.noprefix true");
        git(repo, "config color.ui always");
        git(repo, "config core.autocrlf false");
        commit(file, "top\nfoo v1\n-- x\nend\n", "create");
        commit(file, "top\nfoo v2\nend\n", "edit foo");
        commit(file, "new\ntop v2\nfoo v2\nend\n", "edit top");

        // the selection counts lines in the editor, git counts them in HEAD
        string head = "new\ntop v2\nfoo v2\nend\n";
        var line = new SelectionRange(2, 2);
        same("committed lines", labels(await filter.FilterGitHistoryForSelectionAsync(file, line, repo, name, head)), "edit foo|create");
        same("unsaved lines above do not shift the block", labels(await filter.FilterGitHistoryForSelectionAsync(file, new SelectionRange(4, 4), repo, name, "x1\nx2\n" + head)), "edit foo|create");
        same("CRLF in the editor, LF in the commit", labels(await filter.FilterGitHistoryForSelectionAsync(file, new SelectionRange(4, 4), repo, name, ("x1\nx2\n" + head).Replace("\n", "\r\n"))), "edit foo|create");
        same("changed lines are listed first", labels(await filter.FilterGitHistoryForSelectionAsync(file, line, repo, name, head.Replace("foo v2", "foo v3"))), dirty + "|edit foo|create");
        same("new lines have no commits", labels(await filter.FilterGitHistoryForSelectionAsync(file, new SelectionRange(0, 1), repo, name, "x1\nx2\n" + head)), dirty);
        same("empty last line", labels(await filter.FilterGitHistoryForSelectionAsync(file, new SelectionRange(4, 4), repo, name, head)), "");
        same("up to the empty last line", labels(await filter.FilterGitHistoryForSelectionAsync(file, new SelectionRange(2, 4), repo, name, head)), "edit foo|create");
        same("name in another case", labels(await filter.FilterGitHistoryForSelectionAsync(file, line, repo, name.ToUpperInvariant(), head)), "edit foo|create");
        same("file not committed", labels(await filter.FilterGitHistoryForSelectionAsync(file, line, repo, "src/none.cs", head)), "null");

        // each version knows its own lines and name
        // (enough other lines for git to see a rename)
        string rest = string.Concat(Enumerable.Range(0, 20).Select(i => "rest " + i + "\n"));
        commit(file, head + rest, "add rest");
        git(repo, "mv \"" + name + "\" \"" + newName + "\"");
        commit(renamed, "new\ntop v2\nfoo v3\nfoo more\nend\n" + rest, "rename");
        var versions = await filter.FilterGitHistoryForSelectionAsync(renamed, new SelectionRange(2, 3), repo, newName);
        same("followed through a rename", labels(versions), "rename|edit foo|create");
        check("names at each commit", versions.Select(v => v.path).SequenceEqual(new[] { newName, name, name }) && versions[0].oldPath == name && versions[2].oldPath == null);
        var blocks = new List<string>();
        foreach (var v in versions)
            blocks.Add(string.Join("/", HistoryFilter.BlockLines(await HistoryFilter.ReadCommittedAsync(repo, v.snapshot.id, v.path), v.snapshot.relevantRange)));
        same("lines at each commit", string.Join("|", blocks), "foo v3/foo more|foo v2|foo v1/-- x");
        check("lines before each commit", string.Join("/", HistoryFilter.BlockLines(await HistoryFilter.ReadCommittedAsync(repo, versions[0].snapshot.id + "^1", versions[0].oldPath), versions[0].oldRange)) == "foo v2"
            && versions[2].oldRange == null);

        // a merge that resolves a conflict in the block
        git(repo, "checkout -q -b side");
        commit(renamed, "new\ntop v2\nfoo side\nend\n", "side");
        git(repo, "checkout -q main");
        commit(renamed, "zero\nnew\ntop v2\nfoo main\nend\n", "main");
        try { git(repo, "merge -q side"); } catch (Exception) { /* the conflict */ }
        commit(renamed, "zero\nnew\ntop v2\nfoo merged\nend\n", "merge");
        versions = await filter.FilterGitHistoryForSelectionAsync(renamed, new SelectionRange(3, 3), repo, newName);
        check("merge: " + labels(versions), versions[0].snapshot.label == "merge" && versions[0].oldRange?.startLine == 3
            && versions.Any(v => v.snapshot.label == "main") && versions.Any(v => v.snapshot.label == "side"));

        // local history: unsaved text, and following the block for a restore
        string local = Path.Combine(home, "sel-project", "l.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(local));
        var storage = new HistoryStorage(Path.Combine(home, "sel-store"), Path.Combine(home, "sel-store-legacy")) { GetProjectRoot = _ => Task.FromResult(Path.GetDirectoryName(local)) };
        foreach (var text in new[] { "a\nfoo v1\nb", "a\nfoo v2\nb", "a2\nfoo v2\nb" })
        {
            File.WriteAllText(local, text);
            await storage.SaveSnapshotAsync(local, text, "save");
            await Task.Delay(5);
        }
        var history = await storage.GetHistoryForFileAsync(local);
        var found = await new HistoryFilter(storage).FilterHistoryForSelectionAsync(history, local, new SelectionRange(3, 3), "x\r\ny\r\na2\r\nfoo v2\r\nb");
        check("local history of an unsaved editor", found.Select(s => s.id).SequenceEqual(new[] { history[1].id, history[2].id }) && found.All(s => s.relevantRange.startLine == 1));

        var moved = HistoryFilter.MoveRange(new SelectionRange(1, 1), "a\nfoo\nb", "x\ny\na\nfoo!\nb");
        check("block followed through edits", moved != null && moved.startLine == 3 && moved.endLine == 3);
        check("deleted block is reported as gone", HistoryFilter.MoveRange(new SelectionRange(1, 1), "a\nfoo\nb", "a\nb") == null);
        check("text of a commit", GitOutput.DecodeText(new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes("\u00e7")).ToArray()) == "\u00e7"
            && GitOutput.DecodeText(new byte[] { 0x61, 0xE7 }) != null);
    }
}
