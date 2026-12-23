using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ChronosHistoryVS;

namespace System.Windows { class Stub { } }
namespace ChronosHistoryVS { public class ChronosOptionsPage { public bool SaveInProjectFolder { get; set; } public string ExcludePatterns { get; set; } public int MaxDays { get; set; } public int MaxSizeMB { get; set; } } }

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

    static async Task StorageRules(string home)
    {
        string global = Path.Combine(home, "rules-store");
        string repo = Path.Combine(home, "rules"), app = Path.Combine(repo, "App");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        Directory.CreateDirectory(app);
        Func<string, Task<string>> resolve = f => Task.FromResult(ProjectRootResolver.Resolve(f, null, app));
        var storage = Make(global, resolve);

        // exclusions
        string[] secrets = { ".env", ".env.local", "a.pem", "A.KEY", "c.pfx", "c.p12", "k.snk", "id_rsa", "id_ed25519.pub", "secrets.json", "site.publishsettings" };
        Check("secret names", secrets.All(n => ExclusionPolicy.IsSecretFile("x/" + n)) && ExclusionPolicy.IsSecretFile("c:\\x\\.env")
            && !ExclusionPolicy.IsSecretFile("environment.cs") && !ExclusionPolicy.IsSecretFile("keys.cs"));
        Check("excluded folders", new[] { "bin/a.cs", "App/obj/a.cs", "node_modules/x/i.js", ".history/x", ".vs/s.json" }.All(f => ExclusionPolicy.IsExcluded(f, null))
            && !ExclusionPolicy.IsExcluded("src/bin.cs", null));
        Check("user patterns", ExclusionPolicy.IsExcluded("src/a.log", "*.log") && ExclusionPolicy.IsExcluded("App/private/k.txt", "App/private")
            && ExclusionPolicy.IsExcluded("a/b/gen/x.cs", "**/gen/**") && !ExclusionPolicy.IsExcluded("src/a.cs", "*.log; private/**"));
        storage.Settings = new ChronosOptionsPage { ExcludePatterns = "*.log" };
        Check("excluded files are not saved", await storage.SaveSnapshotAsync(Path.Combine(repo, ".env"), "s", "save") == null
            && await storage.SaveSnapshotAsync(Path.Combine(repo, "a.log"), "s", "label", "l") == null
            && await storage.SaveSnapshotAsync(Path.Combine(app, "bin", "a.cs"), "s", "save") == null);

        // root resolution and VS Code's form of the path
        Check("repository root wins over project dir", ProjectRootResolver.Resolve(Path.Combine(app, "a.cs"), null, app) == repo);
        string loose = Path.Combine(home, "loose"), inner = Path.Combine(loose, "p", "q");
        Check("solution, project, then parent", ProjectRootResolver.Resolve(Path.Combine(inner, "a.cs"), loose, Path.Combine(loose, "p")) == loose
            && ProjectRootResolver.Resolve(Path.Combine(inner, "a.cs"), null, Path.Combine(loose, "p")) == Path.Combine(loose, "p")
            && ProjectRootResolver.Resolve(Path.Combine(inner, "a.cs"), null, null) == inner);
        Check("drive letter lower-cased", ProjectRootResolver.NormalizeRoot("C:\\Src\\App\\") == "c:\\Src\\App" && ProjectRootResolver.NormalizeRoot("C:\\") == "c:\\");

        // history written when the .csproj folder was the root
        string file = Path.Combine(app, "a.cs");
        var old = Make(global, _ => Task.FromResult(app));
        var oldSnapshot = await old.SaveSnapshotAsync(file, "v1", "save");
        await Task.Delay(5);
        await storage.SaveSnapshotAsync(file, "v2", "save");
        var fresh = Make(global, resolve);
        var history = await fresh.GetHistoryForFileAsync(file);
        Check("file history includes the old root", history.Count == 2 && history[1].id == oldSnapshot.id);
        Check("old entry content and target", await fresh.GetSnapshotContentAsync(history[1]) == "v1" && await fresh.ResolveSnapshotFilePathAsync(oldSnapshot.id) == file);
        var project = await Make(global, resolve).GetProjectHistoryAsync(Path.Combine(repo, "other.cs"));
        Check("project history includes the old root, one path per file", project.Count == 2 && project.All(s => s.filePath == "App/a.cs"));
        Check("cached old entry unchanged", (await old.GetHistoryForFileAsync(file)).Any(s => s.id == oldSnapshot.id && s.filePath == "a.cs"));

        // the same with .history folders
        string repo2 = Path.Combine(home, "rules2"), app2 = Path.Combine(repo2, "App"), file2 = Path.Combine(app2, "b.cs");
        Directory.CreateDirectory(Path.Combine(repo2, ".git"));
        Directory.CreateDirectory(app2);
        var oldLocal = Make(global, _ => Task.FromResult(app2));
        oldLocal.Settings = new ChronosOptionsPage { SaveInProjectFolder = true };
        await oldLocal.SaveSnapshotAsync(file2, "old", "save");
        Func<string, Task<string>> resolve2 = f => Task.FromResult(ProjectRootResolver.Resolve(f, null, app2));
        Check("old .history folder found", (await Make(global, resolve2).GetHistoryForFileAsync(file2)).Count == 1
            && (await Make(global, resolve2).GetProjectHistoryAsync(Path.Combine(repo2, "x.cs"))).Count == 1);

        // retention
        string repo3 = Path.Combine(home, "rules3"), r = Path.Combine(repo3, "r.txt");
        Directory.CreateDirectory(repo3);
        var keep = Make(global, _ => Task.FromResult(repo3));
        var label = await keep.SaveSnapshotAsync(r, "label", "label", "l");
        var pinned = await keep.SaveSnapshotAsync(r, "pinned", "save");
        var aged = await keep.SaveSnapshotAsync(r, "aged", "save");
        var only = await keep.SaveSnapshotAsync(Path.Combine(repo3, "only.txt"), "only", "save");
        string store = Path.GetDirectoryName(Directory.GetFiles(global, aged.storagePath, SearchOption.AllDirectories)[0]);
        string indexPath = Path.Combine(store, "index.json");
        var index = System.Text.Json.JsonSerializer.Deserialize<HistoryIndex>(File.ReadAllText(indexPath));
        foreach (var s in index.snapshots) { s.timestamp -= 100L * 24 * 60 * 60 * 1000; s.pinned = s.id == pinned.id; }
        File.WriteAllText(indexPath, System.Text.Json.JsonSerializer.Serialize(index));
        keep.Settings = new ChronosOptionsPage();
        await keep.SaveSnapshotAsync(r, "no limits", "save");
        Check("no limit, nothing deleted", File.Exists(Path.Combine(store, aged.storagePath)) && (await keep.GetProjectHistoryAsync(r)).Count == 5);
        keep.Settings = new ChronosOptionsPage { MaxDays = 30 };
        await keep.SaveSnapshotAsync(r, "with limit", "save");
        var left = (await keep.GetProjectHistoryAsync(r)).Select(s => s.id).ToList();
        Check("old entries pruned with their content", !left.Contains(aged.id) && !File.Exists(Path.Combine(store, aged.storagePath)));
        Check("labels, pinned and newest per file kept", left.Contains(label.id) && left.Contains(pinned.id) && left.Contains(only.id)
            && File.Exists(Path.Combine(store, pinned.storagePath)));

        string big = new string('x', 700 * 1024);
        keep.Settings = new ChronosOptionsPage { MaxSizeMB = 1 };
        var first = await keep.SaveSnapshotAsync(r, big + "1", "save");
        await Task.Delay(5);
        var newest = await keep.SaveSnapshotAsync(r, big + "2", "save");
        var sized = (await keep.GetProjectHistoryAsync(r)).Select(s => s.id).ToList();
        Check("size limit drops the oldest first", !sized.Contains(first.id) && sized.Contains(newest.id) && sized.Contains(pinned.id));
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

        await StorageRules(home);
        await AiTests.RunAsync(home, Git, Check);
        // pinning, deleted files and project restore
        string app = Path.Combine(home, "app");
        Directory.CreateDirectory(Path.Combine(app, "dir"));
        var features = Make(global, _ => Task.FromResult(app));
        string one = Path.Combine(app, "one.txt"), two = Path.Combine(app, "dir", "two.txt"), late = Path.Combine(app, "late.txt");
        Func<string, string, Task<Snapshot>> save = async (path, content) =>
        {
            File.WriteAllText(path, content);
            var snapshot = await features.SaveSnapshotAsync(path, content, "save");
            await Task.Delay(5);
            return snapshot;
        };
        await save(one, "one v1");
        var point = await save(two, "two v1");
        await save(one, "one v2");
        await save(late, "late");
        File.Delete(two);

        Check("pin is stored", await features.SetPinnedAsync(point.id, true)
            && (await Make(global, _ => Task.FromResult(app)).GetProjectHistoryAsync(one)).Single(s => s.id == point.id).pinned);
        Check("unpin is stored", await features.SetPinnedAsync(point.id, false)
            && !(await features.GetProjectHistoryAsync(one)).Single(s => s.id == point.id).pinned);
        Check("pinning an unknown id fails", !await features.SetPinnedAsync("nope", true));

        var deleted = await features.GetDeletedFilesAsync(one);
        Check("deleted files lists only the missing one", deleted.Count == 1 && deleted[0].id == point.id);
        Check("no active file, no deleted files", (await features.GetDeletedFilesAsync(null)).Count == 0);

        var plan = await features.BuildRestorePlanAsync(point.id, one);
        Check("plan has each file as it was", plan.Items.Count == 2 && plan.NotYetTracked == 1
            && plan.Items.Single(i => i.Path == one).Content == "one v1" && plan.Items.Single(i => i.Path == two).Content == "two v1");
        features.Settings = new ChronosOptionsPage { ExcludePatterns = "one.txt" };
        Check("files excluded later are left out of a restore", (await features.BuildRestorePlanAsync(point.id, two)).Items.All(i => i.Path != one));
        features.Settings = null;
        Check("plan refuses another project's snapshot", await features.BuildRestorePlanAsync(history[0].id, one) == null);

        foreach (var item in plan.Items) HistoryStorage.WriteProjectFile(item.Path, item.Content, null);
        Check("writing the plan restores and recreates", File.ReadAllText(one) == "one v1" && File.ReadAllText(two) == "two v1" && File.ReadAllText(late) == "late");

        Check("paths outside the project are rejected",
            HistoryStorage.PathInsideProject(app, "../proj/x") == null
            && HistoryStorage.PathInsideProject(app, Path.Combine(home, "app2", "x")) == null
            && HistoryStorage.PathInsideProject(app, "a/../../x") == null
            && HistoryStorage.PathInsideProject(app, ".git/config") == null
            && HistoryStorage.PathInsideProject(app, ".history/index.json") == null
            && HistoryStorage.PathInsideProject(app, "") == null
            && HistoryStorage.PathInsideProject(app, "dir/two.txt") == two);
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(app, "link"), proj);
            Check("paths behind a link are rejected", HistoryStorage.PathInsideProject(app, "link/a.txt") == null);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException)
        {
            Console.WriteLine("SKIP paths behind a link are rejected (cannot create links here)");
        }

        string bom = Path.Combine(app, "bom.txt");
        File.WriteAllText(bom, "\u00e7", new System.Text.UTF8Encoding(true));
        string text = HistoryStorage.ReadTextStrict(bom, out var encoding);
        HistoryStorage.WriteProjectFile(bom, text + "!", encoding);
        Check("rewrite keeps the BOM", File.ReadAllBytes(bom)[0] == 0xEF && File.ReadAllText(bom) == "\u00e7!");
        File.WriteAllBytes(bom, new byte[] { 0x61, 0xE7, 0x61 });
        bool refused = false;
        try { HistoryStorage.ReadTextStrict(bom, out encoding); } catch (System.Text.DecoderFallbackException) { refused = true; }
        Check("non UTF-8 file is refused", refused);

        Console.WriteLine(failed == 0 ? "All checks passed." : failed + " check(s) failed.");
        return failed;
    }
}
