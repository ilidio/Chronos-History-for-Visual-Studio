using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.TextManager.Interop;
using Task = System.Threading.Tasks.Task;

namespace ChronosHistoryVS
{
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [ProvideBindingPath]
    [Guid(ChronosPackage.PackageGuidString)]
    // Load with the IDE, so that saves are captured before any Chronos command is used.
    [ProvideAutoLoad(VSConstants.UICONTEXT.NoSolution_string, PackageAutoLoadFlags.BackgroundLoad)]
    [ProvideAutoLoad(VSConstants.UICONTEXT.SolutionExists_string, PackageAutoLoadFlags.BackgroundLoad)]
    [ProvideMenuResource("Menus.ctmenu", 1)]
    [ProvideToolWindow(typeof(HistoryToolWindow))]
    [ProvideOptionPage(typeof(ChronosOptionsPage), "Chronos History", "AI Settings", 0, 0, true)]
    public sealed class ChronosPackage : AsyncPackage, IVsRunningDocTableEvents
    {
        public const string PackageGuidString = "43717282-5A32-4412-B063-2336D0907B64";

        private HistoryStorage storage;
        private uint rdtCookie;

        public HistoryStorage Storage => storage;

        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            await this.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            
            LoadGitNativeLibrary();

            storage = new HistoryStorage();
            await storage.InitAsync();

            // Set settings and project root helper
            storage.Settings = (ChronosOptionsPage)GetDialogPage(typeof(ChronosOptionsPage));
            storage.GetProjectRoot = async (filePath) => {
                await this.JoinableTaskFactory.SwitchToMainThreadAsync();
                var dte = (EnvDTE.DTE)await GetServiceAsync(typeof(EnvDTE.DTE));
                if (dte == null || string.IsNullOrEmpty(filePath)) return null;

                try {
                    var item = dte.Solution.FindProjectItem(filePath);
                    if (item != null && item.ContainingProject != null) {
                        string projectDir = Path.GetDirectoryName(item.ContainingProject.FullName);
                        // Linked files live outside the project folder; their relative path
                        // would be lost, so they fall through to the search below.
                        if (!string.IsNullOrEmpty(projectDir) && Directory.Exists(projectDir)
                            && filePath.StartsWith(projectDir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) {
                            return projectDir;
                        }
                    }
                } catch { }

                // Fallback: search for .git or just parent dir
                try {
                    string current = Path.GetDirectoryName(filePath);
                    while (!string.IsNullOrEmpty(current)) {
                        if (Directory.Exists(Path.Combine(current, ".git"))) return current;
                        if (Directory.Exists(Path.Combine(current, ".hg"))) return current;
                        if (Directory.Exists(Path.Combine(current, ".svn"))) return current;
                        
                        var parent = Directory.GetParent(current);
                        if (parent == null) break;
                        current = parent.FullName;
                    }
                } catch { }

                return Path.GetDirectoryName(filePath);
            };

            // Register for document events
            var rdt = (IVsRunningDocumentTable)await GetServiceAsync(typeof(SVsRunningDocumentTable));
            if (rdt != null)
            {
                rdt.AdviseRunningDocTableEvents(this, out rdtCookie);
            }

            // Register commands
            await ShowHistoryCommand.InitializeAsync(this);
        }

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string path);

        // Loads libgit2 by full path, so LibGit2Sharp finds it already in the process. Setting
        // GlobalSettings.NativeLibraryPath is not enough: on .NET Framework it appends x86/x64,
        // which does not match the win-<arch>/native layout that ends up in the VSIX.
        private static void LoadGitNativeLibrary()
        {
            try {
                string root = Path.Combine(Path.GetDirectoryName(typeof(ChronosPackage).Assembly.Location), "lib", "win32");
                string arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();

                foreach (string dir in new[] { Path.Combine(root, "win-" + arch, "native"), Path.Combine(root, arch) })
                {
                    if (!Directory.Exists(dir)) continue;
                    foreach (string dll in Directory.GetFiles(dir, "git2-*.dll"))
                    {
                        if (LoadLibrary(dll) != IntPtr.Zero) return;
                        System.Diagnostics.Debug.WriteLine($"Chronos: could not load {dll} (error {Marshal.GetLastWin32Error()}).");
                    }
                }
                System.Diagnostics.Debug.WriteLine("Chronos WARNING: libgit2 not loaded, falling back to the git CLI.");
            } catch (Exception ex) {
                System.Diagnostics.Debug.WriteLine($"Chronos ERROR loading libgit2: {ex.Message}");
            }
        }

        protected override void Dispose(bool disposing)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (disposing && rdtCookie != 0 && GetService(typeof(SVsRunningDocumentTable)) is IVsRunningDocumentTable rdt)
            {
                rdt.UnadviseRunningDocTableEvents(rdtCookie);
                rdtCookie = 0;
            }
            base.Dispose(disposing);
        }

        #region IVsRunningDocTableEvents Members

        public int OnAfterSave(uint docCookie)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var rdt = (IVsRunningDocumentTable)GetService(typeof(SVsRunningDocumentTable));
            if (rdt == null) return VSConstants.S_OK;
            
            // Correct signature for GetDocumentInfo
            rdt.GetDocumentInfo(docCookie, out _, out _, out _, out string filePath, out _, out _, out IntPtr docData);

            // Cast docData (IntPtr) to IVsTextLines
            if (docData != IntPtr.Zero)
            {
                object docDataObject = Marshal.GetObjectForIUnknown(docData);
                Marshal.Release(docData); // GetDocumentInfo returns an AddRef'ed pointer
                if (docDataObject is IVsTextLines textLines && !string.IsNullOrEmpty(filePath))
                {
                    textLines.GetLineCount(out int lineCount);
                    if (lineCount > 0)
                    {
                        // Get the last line's length to specify the end index
                        textLines.GetLengthOfLine(lineCount - 1, out int lastLineLength);
                        textLines.GetLineText(0, 0, lineCount - 1, lastLineLength, out string content);
                        
                        // Fire and forget save
                        _ = storage.SaveSnapshotAsync(filePath, content, "save");
                    }
                }
            }
            return VSConstants.S_OK;
        }

        public int OnBeforeLastDocumentUnlock(uint docCookie, uint lockType, uint readLocksRemaining, uint editLocksRemaining) => VSConstants.S_OK;
        public int OnAfterFirstDocumentLock(uint docCookie, uint lockType, uint readLocksRemaining, uint editLocksRemaining) => VSConstants.S_OK;
        public int OnBeforeSave(uint docCookie) => VSConstants.S_OK;
        public int OnAfterAttributeChange(uint docCookie, uint grfAttribs) => VSConstants.S_OK;
        public int OnBeforeDocumentWindowShow(uint docCookie, int fFirstShow, IVsWindowFrame pFrame) => VSConstants.S_OK;
        public int OnAfterDocumentWindowHide(uint docCookie, IVsWindowFrame pFrame) => VSConstants.S_OK;

        #endregion
    }

    [Guid("7A6B4319-3E9E-4E90-95A3-741E5D57A599")]
    public class HistoryToolWindow : ToolWindowPane
    {
        public HistoryToolWindow() : base(null)
        {
            this.Caption = "Chronos History";
        }

        protected override void OnCreate()
        {
            base.OnCreate();
            var package = this.Package as ChronosPackage;
            this.Content = new HistoryToolWindowControl(package?.Storage ?? new HistoryStorage());
        }
    }
}
