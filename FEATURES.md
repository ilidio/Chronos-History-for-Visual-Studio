# Chronos History for Visual Studio — Feature Summary

A Visual Studio 2022 (VSIX) extension that records local file snapshots on every save, layers Git history/blame visualizations into the editor, and generates AI commit messages. Shares an on-disk history format with a sibling VS Code extension and the standalone Chronos Diff App.

## Local History (snapshots)

- **Automatic capture** — a snapshot is taken on every file save (`OnAfterSave` via `IVsRunningDocTableEvents`), fire-and-forget.
- **De-duplication** — identical consecutive content is skipped (no new snapshot unless it's a `label` event).
- **Show History** — file-specific timeline of all snapshots for the active file.
- **History for Selection** — tracks the evolution of a highlighted block of code over time, even as line numbers shift. Works on the editor's text (unsaved changes included); diff and restore apply to those lines only.
- **Project History** — global activity feed of all changes across every file in the project.
- **Recent Changes** — quick view of the last 50 modifications.
- **Preview / Open Diff / Restore** — from a snapshot in the tool window you can preview the diff, open a side-by-side diff, or restore the file to that snapshot.

## Git integration

- **Show Git History** — full file-level commit history in the Chronos view.
- **Git History for Selection** — only the commits that touched the selected lines, through renames, plus an entry for uncommitted changes to them.
- **Compare with Branch** — side-by-side comparison of the current file against any local or remote/origin branch (and against arbitrary refs).
- **Dual engine** — LibGit2Sharp with an automatic Git CLI fallback; native binaries shipped per architecture under `lib/win32/<arch>`.

## Visualizations

- **Interactive History Graph** — node-edge visualization (`vis-network.js`) of files and labels over time (renders up to 100 history entries).
- **Code Heatmap** — editor line decorations colored by age via Git blame: Red < 24h, Orange < 1 week, Yellow < 1 month.

## AI & utilities

- **AI Commit Messages** — Conventional Commit drafts generated from the git diff (confirmation first) using Google Gemini (default model `gemini-3.8-flash`).
- **Put Label** — manual named checkpoints for milestones.
- **Pin, Deleted Files, Restore Project** — keep snapshots, recover deleted files, return the project to a point in time.
- **Exclusions and retention** — secret and build files are never recorded; age and size limits are opt-in.
- **Explain** — AI explanation of a snapshot or commit, sent only after confirmation.
- **Export / Import History** — backup or restore the full local history as a portable ZIP.

## Storage format (cross-tool compatible)

- **Global root:** `%LOCALAPPDATA%\.chronos-history`, with per-project subfolders named `<projectName>-<hash>`.
- **Project hash** mirrors the JS `((hash << 5) - hash) + char` (8 hex chars) so projects line up across tools.
- **`workspaces.json`** registry lets the Diff App discover projects.
- **Legacy root** (`%APPDATA%\ChronosHistoryVS`) is read-only fallback.
- **Per-project mode** — optional `SaveInProjectFolder` stores history in `<projectRoot>\.history` instead of the global root.
- Stored `filePath` is relative and forward-slashed; `Snapshot` JSON fields are camelCase by design.

## Configuration (Tools → Options → Chronos History)

- **AI Settings:** Gemini API Key, Language, Model.
- **Storage Settings:** Save In Project Folder (on/off).

## Platform

- Visual Studio 2022 (Community/Pro/Enterprise), Windows x64 and ARM64.
- C# / .NET Framework 4.7.2; WPF tool window hosting a WebView2 frontend (`Resources/webview/history.html`).
- Current VSIX version: 1.2.9.
