# GitHub Copilot Instructions — Chronos History (VS 2022 Extension)

These instructions tell Copilot how to work in this repo. Follow them exactly.

## What this is

**Chronos History** is a Visual Studio 2022 extension (VSIX) that records local file snapshots on every save, adds Git history/blame visualizations, and generates AI commit messages. It shares an on-disk history format with a sibling VS Code extension and a standalone **Chronos Diff App** — always preserve that interoperability when touching storage.

- **Language/runtime:** C# on .NET Framework 4.7.2 (`OutputType: Library`, packaged as VSIX).
- **UI:** WPF tool window hosting a WebView2 control that renders `Resources/webview/history.html`. The history graph uses `vis-network.min.js`.
- **Git engine:** LibGit2Sharp with a Git CLI fallback (native binaries under `lib/win32/<arch>`).
- **AI:** Google Gemini for commit-message generation, configured in Tools → Options.

## Build & run

This extension **only builds on Windows** with Visual Studio 2022 / MSBuild and the VS SDK. Do not suggest or attempt `dotnet build` / `msbuild` in a Linux or macOS context — reason about the code statically instead.

On Windows:

```
nuget restore Chronos-History-VS.sln
msbuild Chronos-History-VS.sln /p:Configuration=Release /p:DeployExtension=false /t:Build
msbuild Chronos-History-VS.csproj /p:Configuration=Release /t:CreateVsixContainer
```

- Debugging launches an experimental VS instance: `devenv.exe /rootsuffix Exp` (configured in the `.csproj`).
- CI (`.github/workflows/deploy.yml`) builds on `windows-latest` and publishes the VSIX as a GitHub Release on `v*` tags.

## Key files

- `ChronosPackage.cs` — `AsyncPackage` entry point. Sets the LibGit2Sharp native path, wires `IVsRunningDocTableEvents` so `OnAfterSave` captures snapshots, provides `GetProjectRoot`, registers the tool window and options page.
- `ShowHistoryCommand.cs` — registers context-menu commands (IDs `0x0100`–`0x0112`); each opens the tool window in a specific `viewMode`.
- `HistoryToolWindowControl.xaml.cs` — WebView2-backed UI and the C#↔HTML bridge; handles per-`viewMode` behavior. The largest file.
- `HistoryStorage.cs` — all snapshot persistence/querying. **Interoperability-critical** (see below).
- `Types.cs` — shared DTOs (`Snapshot`, `SelectionRange`, `WorkspaceMetadata`, `HistoryIndex`, `WorkspaceRegistry`, `ChronosConfig`). Field names are intentionally `camelCase` to match the JSON written by sibling tools.
- `HeatmapTagger.cs` / `HistoryFilter.cs` — editor decorations (age heatmap via Git blame) and view filtering.
- `ChronosOptionsPage.cs` — Tools → Options (Gemini API key/model/language, `SaveInProjectFolder`).
- `ChronosPackage.vsct` — menu/command layout; must stay in sync with command IDs in `ShowHistoryCommand.cs`.
- `Resources/webview/` — frontend HTML/JS shipped inside the VSIX.

## Storage format — never break cross-tool compatibility

`HistoryStorage` reads/writes a format shared with the VS Code extension and the Diff App. Be careful:

- **Global root:** `%LOCALAPPDATA%\.chronos-history`. Per-project history lives in `<projectName>-<hash>` subfolders.
- **Project-hash algorithm** (`GenerateProjectHash`) mirrors the JS `((hash << 5) - hash) + char`, truncated to 8 hex chars. It **must stay byte-identical** to the other tools.
- **`workspaces.json`** in the global root is how the Diff App discovers projects — keep `RegisterWorkspaceAsync` writing it.
- **Legacy root** (`%APPDATA%\ChronosHistoryVS`) is a read-only fallback; never write there.
- Stored `filePath` is **relative, forward-slashed**. Path matching tolerates both relative (current) and absolute (legacy) forms — preserve that tolerance.
- `Snapshot` JSON field names are `camelCase` by design. Do not rename them or change casing.
- Optional per-project mode (`SaveInProjectFolder`) stores under `<projectRoot>\.history` instead of the global root.

## Conventions Copilot must follow

- Snapshot capture and saves are fire-and-forget (`_ = storage.SaveSnapshotAsync(...)`). Swallow/log failures via `Debug.WriteLine` — never surface them as crashes. Wrap best-effort operations (registry writes, native-path setup) in `try/catch`.
- VS SDK calls must run on the UI thread — use `JoinableTaskFactory.SwitchToMainThreadAsync()` / `ThreadHelper.ThrowIfNotOnUIThread()` like the existing code.
- Identical consecutive content is de-duplicated (no new snapshot if the last matches), except for `label` events.
- **Adding a command requires three coordinated edits:** the ID in `ShowHistoryCommand.cs`, the menu entry in `ChronosPackage.vsct`, and the `viewMode` handling in `HistoryToolWindowControl.xaml.cs`. Keep all three in sync.
- `bin/` is gitignored. Native LibGit2Sharp binaries and dependency DLLs are pulled into the VSIX via the `IncludeNativeBinaries` MSBuild target — keep that target intact when changing packaging.

## When suggesting code

- Target .NET Framework 4.7.2 / C# language features available there; avoid newer-runtime-only APIs.
- Prefer `async`/`await` with `JoinableTaskFactory` over blocking calls on the UI thread.
- Match existing naming and the `camelCase` JSON contract; don't introduce serializer settings that alter casing.
- Don't break the shared on-disk format or the project-hash algorithm.

License: MIT.
