using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace ChronosHistoryVS
{
    // History of the selected lines. As in the JetBrains IDEs, the view stays on the lines it was
    // opened for, compares only those lines, and restores only them.
    public partial class HistoryToolWindowControl
    {
        private sealed class SelectionView
        {
            public string path;
            public SelectionRange range; // in text
            public string text;          // the editor's text the range refers to
            public string repoRoot;
            public Dictionary<string, BlockVersion> versions = new Dictionary<string, BlockVersion>();
        }

        private SelectionView selectionView;

        private bool IsSelectionView => currentViewMode == "historySelection" || currentViewMode == "gitHistorySelection";

        private BlockVersion FindBlock(string snapshotId) =>
            IsSelectionView && snapshotId != null && selectionView != null && selectionView.versions.TryGetValue(snapshotId, out var version) ? version : null;

        private async Task CaptureSelectionAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            selectionView = null;
            var dte = ServiceProvider.GlobalProvider.GetService(typeof(SDTE)) as EnvDTE.DTE;
            var document = dte?.ActiveDocument;
            var selection = document?.Selection as EnvDTE.TextSelection;
            var textDoc = document?.Object("TextDocument") as EnvDTE.TextDocument;
            if (selection == null || textDoc == null) return;

            // Without a selection this is the caret's line. A selection that ends at the start of a
            // line (whole lines selected) does not include that line.
            int start = selection.TopLine - 1, end = selection.BottomLine - 1;
            if (end > start && selection.BottomPoint.AtStartOfLine) end--;
            selectionView = new SelectionView
            {
                path = document.FullName,
                range = new SelectionRange(start, end),
                text = textDoc.StartPoint.CreateEditPoint().GetText(textDoc.EndPoint)
            };
        }

        // Follows the lines through edits made since the view was opened. False when they are gone.
        private async Task<bool> FollowSelectionAsync(SelectionView view)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var rdt = ServiceProvider.GlobalProvider.GetService(typeof(SVsRunningDocumentTable)) as IVsRunningDocumentTable;
            string text = null;
            try { if (rdt != null) text = ReadCurrent(rdt, view.path, out _, out _, out _); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Chronos: could not read {view.path}: {ex.Message}"); }
            if (text == null || text == view.text) return true;

            var range = HistoryFilter.MoveRange(view.range, view.text, text);
            if (range == null) return false;
            view.range = range;
            view.text = text;
            return true;
        }

        // The view to list, or null after telling the user why there is none.
        private async Task<SelectionView> PrepareSelectionViewAsync(string title)
        {
            var view = selectionView;
            if (view == null)
            {
                await PostAsync(new { command = "notice", title, text = "Open a file in the editor, select the lines to look into and use the command again." });
                return null;
            }
            if (await FollowSelectionAsync(view)) return view;
            await PostAsync(new { command = "notice", title, text = "The lines this view was opened for are no longer in the file. Select lines and use the command again." });
            return null;
        }

        private static string DescribeLines(SelectionRange range) =>
            range.startLine == range.endLine ? $"Line {range.startLine + 1}" : $"Lines {range.startLine + 1}-{range.endLine + 1}";

        private async Task SendSelectionHistoryAsync()
        {
            var view = await PrepareSelectionViewAsync("Selection History");
            if (view == null) return;

            var history = await storage.GetHistoryForFileAsync(view.path);
            var range = view.range;
            string text = view.text;
            var filtered = await filter.FilterHistoryForSelectionAsync(history, view.path, range, text);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (view != selectionView) return; // the command was used again meanwhile
            view.versions = filtered.ToDictionary(s => s.id, s => new BlockVersion { snapshot = s });

            string title = $"Selection History: {Path.GetFileName(view.path)} ({DescribeLines(range)})";
            if (filtered.Count == 0 && history.Count > 0)
                await PostAsync(new { command = "notice", title, text = "These lines are newer than the last snapshot of this file, so they have no earlier version yet." });
            else
                await PostAsync(new { command = "historyData", data = filtered, title, queryPath = view.path });
        }

        private async Task SendGitSelectionHistoryAsync()
        {
            var view = await PrepareSelectionViewAsync("Git Selection History");
            if (view == null) return;

            var range = view.range;
            string text = view.text;
            var result = await Task.Run(async () =>
            {
                var info = await GetGitInfoAsync(view.path);
                return new { info.repoRoot, info.relativePath, versions = await filter.FilterGitHistoryForSelectionAsync(view.path, range, info.repoRoot, info.relativePath, text) };
            });
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (view != selectionView) return;
            view.repoRoot = result.repoRoot;
            view.versions = (result.versions ?? new List<BlockVersion>()).ToDictionary(v => v.snapshot.id);

            string title = $"Git Selection History: {Path.GetFileName(view.path)} ({DescribeLines(range)})";
            bool discovered = !string.IsNullOrEmpty(result.repoRoot);
            if (discovered && result.versions == null)
                await PostAsync(new { command = "notice", title, text = "This file has not been committed yet." });
            else if (discovered && result.versions.Count == 0)
                await PostAsync(new { command = "notice", title, text = "No commit was found for these lines." });
            else
                await PostAsync(new { command = "historyData", data = (result.versions ?? new List<BlockVersion>()).Select(v => v.snapshot).ToList(), title, queryPath = view.path, repoRoot = result.repoRoot ?? "Not Found", relativePath = result.relativePath ?? "N/A", gitDiscovered = discovered });
        }

        // The lines of the block in the given version, or null if its content is missing.
        private async Task<string[]> ReadBlockAsync(SelectionView view, BlockVersion version)
        {
            var range = version.snapshot.relevantRange;
            if (version.snapshot.id == HistoryFilter.UncommittedId) return HistoryFilter.BlockLines(view.text, view.range);
            string content = version.path == null
                ? await storage.GetSnapshotContentAsync(version.snapshot)
                : await HistoryFilter.ReadCommittedAsync(view.repoRoot, version.snapshot.id, version.path);
            return content == null ? null : HistoryFilter.BlockLines(content, range);
        }

        // Commits are compared with the version before them, local snapshots with the current text.
        private async Task OpenBlockDiffAsync(BlockVersion version, bool reuseTab)
        {
            var view = selectionView;
            if (!await FollowSelectionAsync(view))
            {
                Inform("The lines this view was opened for are no longer in the file.");
                return;
            }

            string id = version.snapshot.id;
            string shortId = id.Substring(0, Math.Min(8, id.Length));
            string[] left, right;
            string leftLabel, rightLabel;
            if (version.path == null && version.oldPath == null)
            {
                left = await ReadBlockAsync(view, version);
                right = HistoryFilter.BlockLines(view.text, view.range);
                leftLabel = $"Snapshot: {shortId} ({DescribeLines(version.snapshot.relevantRange)})";
                rightLabel = $"Current: {Path.GetFileName(view.path)} ({DescribeLines(view.range)})";
            }
            else
            {
                bool uncommitted = id == HistoryFilter.UncommittedId;
                right = await ReadBlockAsync(view, version);
                left = version.oldRange == null || version.oldPath == null
                    ? new string[0] // the lines were added here
                    : HistoryFilter.BlockLines(await HistoryFilter.ReadCommittedAsync(view.repoRoot, uncommitted ? "HEAD" : id + "^1", version.oldPath), version.oldRange);
                leftLabel = (uncommitted ? "HEAD" : $"Parent: {shortId}") + (version.oldRange == null ? "" : $" ({DescribeLines(version.oldRange)})");
                var rightRange = uncommitted ? view.range : version.snapshot.relevantRange;
                rightLabel = (uncommitted ? "Current" : $"Commit: {shortId}") + (rightRange == null ? "" : $" ({DescribeLines(rightRange)})");
            }

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (left == null || right == null)
            {
                Inform("The content of this version is not available.");
                return;
            }
            if (reuseTab) ClosePreview();
            var diffService = ServiceProvider.GlobalProvider.GetService(typeof(SVsDifferenceService)) as IVsDifferenceService;
            if (diffService == null) return;

            // The file name comes last, so that its extension still selects the language.
            string fileName = Path.GetFileName(view.path);
            string leftFile = Path.Combine(Path.GetTempPath(), $"Chronos_LB_{shortId}_{fileName}");
            string rightFile = Path.Combine(Path.GetTempPath(), $"Chronos_RB_{shortId}_{fileName}");
            File.WriteAllText(leftFile, string.Join(Environment.NewLine, left));
            File.WriteAllText(rightFile, string.Join(Environment.NewLine, right));
            var frame = diffService.OpenComparisonWindow2(leftFile, rightFile, $"{leftLabel} vs {rightLabel}", "Chronos History", leftLabel, rightLabel, null, null, 0);
            if (reuseTab) _lastDiffFrame = frame;
        }

        private async Task RestoreBlockAsync(BlockVersion version)
        {
            var view = selectionView;
            string[] lines = await ReadBlockAsync(view, version);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (lines == null || lines.Length == 0 || !File.Exists(view.path))
            {
                Inform("Could not find the file or the content of this version. Nothing was restored.");
                return;
            }

            var dte = ServiceProvider.GlobalProvider.GetService(typeof(SDTE)) as EnvDTE.DTE;
            var window = dte?.ItemOperations.OpenFile(view.path, EnvDTE.Constants.vsViewKindTextView);
            var textDoc = window?.Document?.Object("TextDocument") as EnvDTE.TextDocument;
            if (textDoc == null)
            {
                Inform($"Could not open the file as text. Nothing was restored.\n\n{view.path}");
                return;
            }
            if (!await FollowSelectionAsync(view))
            {
                Inform("The lines this view was opened for are no longer in the file. Nothing was restored.");
                return;
            }
            if (HistoryFilter.BlockLines(view.text, view.range).SequenceEqual(lines))
            {
                Inform("These lines already match the selected version. Nothing to restore.");
                return;
            }

            string question = $"Replace {DescribeLines(view.range).ToLowerInvariant()} of this file with the selected version of them? The rest of the file stays as it is.\n\n{view.path}";
            if (System.Windows.MessageBox.Show(question, "Chronos History", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning) != System.Windows.MessageBoxResult.Yes) return;

            var start = textDoc.StartPoint.CreateEditPoint();
            start.MoveToLineAndOffset(view.range.startLine + 1, 1);
            var end = textDoc.StartPoint.CreateEditPoint();
            end.MoveToLineAndOffset(view.range.endLine + 1, 1);
            end.EndOfLine();
            string newLine = view.text.Contains("\r\n") || !view.text.Contains("\n") ? "\r\n" : "\n";
            start.ReplaceText(end, string.Join(newLine, lines), (int)EnvDTE.vsEPReplaceTextOptions.vsEPReplaceTextKeepMarkers);

            view.text = textDoc.StartPoint.CreateEditPoint().GetText(textDoc.EndPoint);
            view.range = new SelectionRange(view.range.startLine, view.range.startLine + lines.Length - 1);
        }
    }
}
