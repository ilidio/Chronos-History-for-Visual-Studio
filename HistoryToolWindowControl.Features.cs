using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.TextManager.Interop;

namespace ChronosHistoryVS
{
    // Pinning, the deleted files view and "restore project".
    public partial class HistoryToolWindowControl
    {
        private const int ListedFiles = 30;

        private async Task PostAsync(object message) =>
            await webView.CoreWebView2.ExecuteScriptAsync($"onMessage({JsonSerializer.Serialize(message)})");

        private static void Inform(string text) => System.Windows.MessageBox.Show(text, "Chronos History");

        private async Task SetPinAsync(string snapshotId, bool pinned)
        {
            if (string.IsNullOrEmpty(snapshotId)) return;
            if (!await storage.SetPinnedAsync(snapshotId, pinned))
            {
                Inform("Only local snapshots can be pinned (not Git commits or history from older versions).");
                return;
            }
            await RefreshCurrentViewAsync();
        }

        private async Task SendDeletedFilesAsync(string activePath)
        {
            var deleted = await storage.GetDeletedFilesAsync(activePath);
            if (deleted.Count == 0)
            {
                string text = string.IsNullOrEmpty(activePath)
                    ? "Open a file of the project to look in."
                    : "Every file of this project with local history still exists.";
                await PostAsync(new { command = "notice", title = "Deleted Files", text });
                return;
            }
            await PostAsync(new { command = "historyData", data = deleted, title = "Deleted Files (select one and press Restore)", queryPath = "Global" });
        }

        // The editor buffer of an open document, or null when the file is not open.
        private static IVsTextLines FindOpenBuffer(IVsRunningDocumentTable rdt, string path, out uint cookie)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            IntPtr docData = IntPtr.Zero;
            int result = rdt.FindAndLockDocument((uint)_VSRDTFLAGS.RDT_NoLock, path, out _, out _, out docData, out cookie);
            if (result != VSConstants.S_OK || docData == IntPtr.Zero) return null;
            try
            {
                object data = Marshal.GetObjectForIUnknown(docData);
                if (data is IVsTextLines lines) return lines;
                if (data is IVsTextBufferProvider provider && ErrorHandler.Succeeded(provider.GetTextBuffer(out lines))) return lines;
                throw new InvalidDataException("Open in an editor that cannot be updated, close it first: " + path);
            }
            finally
            {
                Marshal.Release(docData);
            }
        }

        // What the user currently has: the editor buffer (unsaved changes included) or the
        // file on disk. Null when the file does not exist.
        private static string ReadCurrent(IVsRunningDocumentTable rdt, string path, out IVsTextLines buffer, out uint cookie, out Encoding encoding)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            encoding = null;
            buffer = FindOpenBuffer(rdt, path, out cookie);
            if (buffer != null)
            {
                ErrorHandler.ThrowOnFailure(buffer.GetLastLineIndex(out int line, out int index));
                ErrorHandler.ThrowOnFailure(buffer.GetLineText(0, 0, line, index, out string text));
                return text ?? "";
            }
            return File.Exists(path) ? HistoryStorage.ReadTextStrict(path, out encoding) : null;
        }

        private static void ReplaceAndSave(IVsRunningDocumentTable rdt, IVsTextLines buffer, uint cookie, string content)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ErrorHandler.ThrowOnFailure(buffer.GetLastLineIndex(out int line, out int index));
            IntPtr text = Marshal.StringToHGlobalUni(content);
            try
            {
                ErrorHandler.ThrowOnFailure(buffer.ReplaceLines(0, 0, line, index, text, content.Length, null));
            }
            finally
            {
                Marshal.FreeHGlobal(text);
            }
            ErrorHandler.ThrowOnFailure(rdt.SaveDocuments((uint)__VSRDTSAVEOPTIONS.RDTSAVEOPT_SaveIfDirty, null, VSConstants.VSITEMID_NIL, cookie));
        }

        private async Task RestoreProjectAsync(string snapshotId)
        {
            if (string.IsNullOrEmpty(snapshotId)) return;
            string activePath = await GetActiveFilePathAsync();
            var plan = await storage.BuildRestorePlanAsync(snapshotId, activePath);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (plan == null)
            {
                Inform("Select a local snapshot of the current project (the project of the active file). Nothing was changed.");
                return;
            }

            var rdt = ServiceProvider.GlobalProvider.GetService(typeof(SVsRunningDocumentTable)) as IVsRunningDocumentTable;
            if (rdt == null) return;

            // Only files that differ from that point in time, with their current text.
            var changes = new List<(RestoreItem item, string current)>();
            try
            {
                foreach (var item in plan.Items)
                {
                    string current = ReadCurrent(rdt, item.Path, out _, out _, out _);
                    if (current != item.Content) changes.Add((item, current));
                }
            }
            catch (Exception ex)
            {
                Inform($"Nothing was changed.\n\n{ex.Message}");
                return;
            }

            string when = DateTimeOffset.FromUnixTimeMilliseconds(plan.Time).LocalDateTime.ToString("g");
            if (changes.Count == 0)
            {
                Inform($"The tracked files already match {when}. Nothing to restore.");
                return;
            }

            var message = new StringBuilder();
            message.AppendLine($"Restore the project to {when}?").AppendLine();
            message.AppendLine($"{changes.Count(c => c.current != null)} file(s) will be overwritten and saved, {changes.Count(c => c.current == null)} deleted file(s) recreated.");
            if (plan.NotYetTracked > 0) message.AppendLine($"{plan.NotYetTracked} file(s) with no snapshot that old stay as they are.");
            if (plan.Unavailable > 0) message.AppendLine($"{plan.Unavailable} file(s) whose stored content is missing stay as they are.");
            message.AppendLine("No file is deleted. A backup snapshot of each overwritten file is taken first.").AppendLine();
            foreach (var c in changes.Take(ListedFiles)) message.AppendLine((c.current == null ? "+ " : "~ ") + c.item.Path);
            if (changes.Count > ListedFiles) message.AppendLine($"... and {changes.Count - ListedFiles} more");

            if (System.Windows.MessageBox.Show(message.ToString(), "Chronos History", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning, System.Windows.MessageBoxResult.No) != System.Windows.MessageBoxResult.Yes) return;

            // All backups first: if one cannot be saved, no file is touched.
            string label = $"Before restoring project to {when}";
            foreach (var c in changes.Where(c => c.current != null))
            {
                if (await storage.SaveSnapshotAsync(c.item.Path, c.current, "label", label) == null)
                {
                    Inform($"Could not back up this file, so nothing was changed:\n\n{c.item.Path}");
                    return;
                }
            }

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            int restored = 0;
            var failures = new List<string>();
            foreach (var c in changes)
            {
                try
                {
                    string current = ReadCurrent(rdt, c.item.Path, out var buffer, out uint cookie, out var encoding);
                    if (current != c.current)
                    {
                        failures.Add($"{c.item.Path}: changed during the restore, left as it is");
                        continue;
                    }

                    if (buffer != null) ReplaceAndSave(rdt, buffer, cookie, c.item.Content);
                    else HistoryStorage.WriteProjectFile(c.item.Path, c.item.Content, encoding);
                    restored++;

                    // Keeps the newest entry equal to what is on disk (a no-op if the save was captured).
                    await storage.SaveSnapshotAsync(c.item.Path, c.item.Content, "save");
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                }
                catch (Exception ex)
                {
                    failures.Add($"{c.item.Path}: {ex.Message}");
                }
            }

            Inform($"Restored {restored} file(s)." + (failures.Count == 0 ? "" : "\n\nNot restored:\n" + string.Join("\n", failures.Take(ListedFiles))));
            await RefreshCurrentViewAsync();
        }
    }
}
