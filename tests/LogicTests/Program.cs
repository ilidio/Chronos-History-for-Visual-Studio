using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ChronosHistoryVS;

namespace System.Windows { class Stub { } }
namespace ChronosHistoryVS { public class ChronosOptionsPage { public bool SaveInProjectFolder { get; set; } } }

static class Program
{
    static int failed;
    static void Check(string name, bool ok) { Console.WriteLine((ok ? "PASS " : "FAIL ") + name); if (!ok) failed++; }

    static HistoryStorage Make(string global, Func<string, Task<string>> root) =>
        new HistoryStorage(global, global + "-legacy") { GetProjectRoot = root };

    static string Git(string dir, string args)
    {
        var info = new System.Diagnostics.ProcessStartInfo("git", "-c user.name=Test -c user.email=test@example.com -c commit.gpgsign=false " + args)
        { WorkingDirectory = dir, RedirectStandardOutput = true, UseShellExecute = false, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        using (var process = System.Diagnostics.Process.Start(info))
        {
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0) throw new Exception("git " + args + " failed");
            return output;
        }
    }

    static async Task<int> Main()
    {
        // Everything happens in a fresh temporary folder, never in the real history store.
        string home = Path.Combine(Path.GetTempPath(), "chronos-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        string global = Path.Combine(home, ".chronos-history");

        string proj = Path.Combine(home, "proj");
        Directory.CreateDirectory(Path.Combine(proj, "sub"));
        string file = Path.Combine(proj, "sub", "a.txt");
        Func<string, Task<string>> root = _ => Task.FromResult(proj);
        var storage = Make(global, root);

        // concurrent first saves (Save All)
        var saves = Enumerable.Range(0, 20).Select(i => storage.SaveSnapshotAsync(Path.Combine(proj, $"f{i}.txt"), "x" + i, "save")).ToArray();
        await Task.WhenAll(saves);
        Check("20 concurrent saves all kept", (await Make(global, root).GetAllHistoryAsync()).Count == 20);

        // another process writes the same index
        var other = Make(global, root);
        await other.SaveSnapshotAsync(Path.Combine(proj, "other.txt"), "o", "save");
        await storage.SaveSnapshotAsync(Path.Combine(proj, "mine.txt"), "m", "save");
        Check("external write not overwritten", (await Make(global, root).GetAllHistoryAsync()).Count == 22);

        // selection history: block "target" is pushed down and edited
        string[] versions = { "a\ntarget\nb", "a\ntarget\nb\nc", "new1\nnew2\na\ntarget\nb\nc", "new1\nnew2\na\nTARGET\nb\nc" };
        foreach (var v in versions) { File.WriteAllText(file, v); await storage.SaveSnapshotAsync(file, v, "save"); await Task.Delay(5); }
        var history = await storage.GetHistoryForFileAsync(file);
        var filtered = await new HistoryFilter(storage).FilterHistoryForSelectionAsync(history, file, new SelectionRange(3, 3));
        var got = filtered.Select(s => Array.IndexOf(versions, File.ReadAllText(Path.Combine(Path.GetDirectoryName(Directory.GetFiles(global, s.storagePath, SearchOption.AllDirectories)[0]), s.storagePath)))).ToArray();
        Check("selection history = edit + origin: " + string.Join(",", got), got.SequenceEqual(new[] { 3, 0 }));
        Check("ranges follow the block", filtered.Select(s => s.relevantRange.startLine).SequenceEqual(new[] { 3, 1 }));
        Check("cached snapshots not mutated", history.All(s => s.relevantRange == null));

        // a block added later stops at the snapshot that added it
        var added = await new HistoryFilter(storage).FilterHistoryForSelectionAsync(history, file, new SelectionRange(0, 1));
        Check("added block stops at creation (" + added.Count + ")", added.Count == 1 && added[0].id == history[1].id);

        // restore target resolution
        Check("snapshot resolves to absolute path", await Make(global, root).ResolveSnapshotFilePathAsync(history[0].id) == file);
        Check("unknown id resolves to null", await storage.ResolveSnapshotFilePathAsync("nope") == null);

        // export + import into an empty store
        string zip = Path.Combine(home, "e.zip");
        await storage.ExportHistoryAsync(zip);
        Directory.Delete(global, true);
        var fresh = Make(global, root);
        int n = await fresh.ImportHistoryAsync(zip);
        Check("import restores per-project folders: " + n, n == 26 && (await fresh.GetHistoryForFileAsync(file)).Count == 4);
        Check("import registers workspace", File.ReadAllText(Path.Combine(global, "workspaces.json")).Contains("proj"));
        Check("second import adds nothing", await fresh.ImportHistoryAsync(zip) == 0);

        // corrupt index is backed up, never silently lost
        string dir = Directory.GetDirectories(global)[0];
        File.WriteAllText(Path.Combine(dir, "index.json"), "{ broken");
        await fresh.SaveSnapshotAsync(file, "after", "save");
        var backups = Directory.GetFiles(dir, "index.corrupt-*.json");
        Check("corrupt index backed up", backups.Length == 1 && File.ReadAllText(backups[0]) == "{ broken");
        Check("saving continues", (await fresh.GetHistoryForFileAsync(file)).Count == 1);
        Check("no temp files left", Directory.GetFiles(global, "*.tmp", SearchOption.AllDirectories).Length == 0);

        // files with the same name must not share history
        string other1 = Path.Combine(proj, "User.cs"), other2 = Path.Combine(proj, "Models", "User.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(other2));
        await fresh.SaveSnapshotAsync(other1, "root", "save");
        await fresh.SaveSnapshotAsync(other2, "models", "save");
        Check("same file name stays separate", (await fresh.GetHistoryForFileAsync(other1)).Count == 1 && (await fresh.GetHistoryForFileAsync(other2)).Count == 1);

        // project history is limited to the project
        string proj2 = Path.Combine(home, "proj2");
        var second = Make(global, _ => Task.FromResult(proj2));
        await second.SaveSnapshotAsync(Path.Combine(proj2, "secret.txt"), "s", "save");
        Check("project history excludes other projects", (await fresh.GetProjectHistoryAsync(file)).All(s => s.filePath != "secret.txt")
            && (await second.GetProjectHistoryAsync(Path.Combine(proj2, "secret.txt"))).Count == 1);

        // git output parsing against a real repository with accents and '|'
        string repo = Path.Combine(home, "repo");
        Directory.CreateDirectory(repo);
        Git(repo, "init -q");
        File.WriteAllText(Path.Combine(repo, "a\u00e7\u00e3o.txt"), "um\ndois\n");
        Git(repo, "add -A");
        Git(repo, "commit -q -m \"feat: a|b \u00e7\"");
        File.AppendAllText(Path.Combine(repo, "a\u00e7\u00e3o.txt"), "tres\n");
        var log = GitOutput.ParseLog(Git(repo, "log " + GitOutput.LogFormat), "x");
        Check("log keeps '|' and accents", log.Count == 1 && log[0].label == "feat: a|b \u00e7" && log[0].description == "Test");
        var blame = GitOutput.ParseLinePorcelain(Git(repo, "blame --line-porcelain -- \"a\u00e7\u00e3o.txt\""));
        Check("blame dates every line, repeated commits included", blame.Count == 3 && blame[0] == log[0].timestamp && blame[1] == log[0].timestamp);
        var selection = await new HistoryFilter(fresh).FilterGitHistoryForSelectionAsync("x", new SelectionRange(0, 0), repo, "a\u00e7\u00e3o.txt");
        Check("git selection history", selection.Count == 1 && selection[0].id == log[0].id);

        await AiTests.RunAsync(home, Git, Check);

        Console.WriteLine(failed == 0 ? "All checks passed." : failed + " check(s) failed.");
        return failed;
    }
}
