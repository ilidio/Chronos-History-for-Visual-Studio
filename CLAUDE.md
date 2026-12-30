# CLAUDE.md

Guidance for working in this repository.

## What this is

**Chronos History** is a Visual Studio 2022 extension (VSIX) that records local file snapshots on every save, adds Git history/blame visualizations, and generates AI commit messages. It is part of a cross-tool family that shares an on-disk history format with a VS Code extension and a standalone **Chronos Diff App** — keep that interoperability in mind when touching storage.

- **Language/runtime:** C# on .NET Framework 4.7.2 (`OutputType: Library`, packaged as VSIX).
- **UI:** WPF tool window hosting a WebView2 control that renders `Resources/webview/history.html`. The history graph uses `vis-network.min.js`.
- **Git engine:** LibGit2Sharp with a Git CLI fallback (native binaries shipped under `lib/win32/<arch>`).
- **AI:** Google Gemini (commit message generation), configured in Tools → Options.

## Build & run

This extension **only builds on Windows** with Visual Studio 2022 / MSBuild and the VS SDK — it cannot be built or run in this Linux sandbox. Do not attempt `dotnet build`/`msbuild` here; reason about the code statically instead.

On Windows:

```
nuget restore Chronos-History-VS.sln
msbuild Chronos-History-VS.sln /p:Configuration=Release /p:DeployExtension=false /t:Build
msbuild Chronos-History-VS.csproj /p:Configuration=Release /t:CreateVsixContainer
```

- Logic with no Visual Studio dependency (storage, selection filter, git output parsing) is tested on any OS with `dotnet run --project tests/LogicTests`.
- Debugging launches an experimental VS instance: `devenv.exe /rootsuffix Exp` (already configured in the `.csproj`).
- CI (`.github/workflows/deploy.yml`) builds on `windows-latest` and publishes the VSIX as a GitHub Release when a `v*` tag is pushed.

## Architecture & key files

- `ChronosPackage.cs` — `AsyncPackage` entry point. Sets the LibGit2Sharp native path, wires `IVsRunningDocTableEvents` so `OnAfterSave` captures snapshots, provides the `GetProjectRoot` resolver, and registers the tool window + options page.
- `ShowHistoryCommand.cs` — registers all context-menu commands (IDs `0x0100`–`0x0112`). Each command just opens the tool window in a specific `viewMode` string.
- `HistoryToolWindowControl.xaml.cs` — the WebView2-backed UI; the largest file and the bridge between C# and the HTML frontend. Handles the per-`viewMode` behavior.
- `HistoryStorage.cs` — all snapshot persistence and querying. **The interoperability-critical file** (see below).
- `Types.cs` — shared DTOs (`Snapshot`, `SelectionRange`, `WorkspaceMetadata`, `HistoryIndex`, `WorkspaceRegistry`, `ChronosConfig`). Field names are intentionally `camelCase` to match the JSON written by the sibling tools.
- `HistoryToolWindowControl.Selection.cs` — the two "for selection" views (JetBrains rules: bound to the lines they were opened for, diff and restore only those lines). Editor line numbers must be mapped to HEAD or to the newest snapshot before use.
- `HeatmapTagger.cs` / `HistoryFilter.cs` — editor decorations (age heatmap via Git blame) and view filtering.
- `ChronosOptionsPage.cs` — Tools → Options page (Gemini API key/model/language, `SaveInProjectFolder`).
- `ChronosPackage.vsct` — menu/command layout (must stay in sync with command IDs in `ShowHistoryCommand.cs`).
- `Resources/webview/` — frontend HTML/JS shipped inside the VSIX.

## Storage format — do not break cross-tool compatibility

`HistoryStorage` reads/writes a format shared with the VS Code extension and the Diff App. Be careful here:

- **Global root:** `%LOCALAPPDATA%\.chronos-history`. Per-project history lives in subfolders named `<projectName>-<hash>`.
- **Project-hash algorithm** (`GenerateProjectHash`) mirrors the JS `((hash << 5) - hash) + char`, truncated to 8 hex chars. **Must stay byte-identical** to the other tools or projects won't line up.
- **`workspaces.json`** registry in the global root is how the Diff App discovers projects — keep `RegisterWorkspaceAsync` writing it.
- **Legacy root** (`%APPDATA%\ChronosHistoryVS`) is a read-only fallback so older users keep their history; don't write there.
- Stored `filePath` is **relative, forward-slashed**. Path matching tolerates both relative (current) and absolute (legacy) forms — preserve that tolerance.
- `Snapshot` JSON field names are `camelCase` by design. Renaming them or changing casing breaks the shared format.
- Optional per-project mode (`SaveInProjectFolder`) stores under `<projectRoot>\.history` instead of the global root.

## Conventions

- Snapshot capture and saves are fire-and-forget (`_ = storage.SaveSnapshotAsync(...)`); failures should be swallowed/logged via `Debug.WriteLine`, not surfaced as crashes. Best-effort operations (registry writes, native-path setup) are wrapped in `try/catch`.
- VS SDK calls must run on the UI thread — use `JoinableTaskFactory.SwitchToMainThreadAsync()` / `ThreadHelper.ThrowIfNotOnUIThread()` as the existing code does.
- Identical consecutive content is de-duplicated (no new snapshot if the last one matches), except for `label` events.
- When adding a command: add the ID in `ShowHistoryCommand.cs`, the menu entry in `ChronosPackage.vsct`, and the `viewMode` handling in `HistoryToolWindowControl.xaml.cs`.

## Notes

- `bin/` is gitignored. Native LibGit2Sharp binaries and dependency DLLs are pulled into the VSIX via the `IncludeNativeBinaries` MSBuild target — keep that target intact when changing packaging.
- License: MIT.
