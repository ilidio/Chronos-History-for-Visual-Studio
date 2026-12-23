using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using System.Windows.Media;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Classification;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Utilities;
using System.IO;
using System.Threading.Tasks;

namespace ChronosHistoryVS
{
    internal class HeatmapTag : TextMarkerTag
    {
        public HeatmapTag(string type) : base(type) { }
    }

    [Export(typeof(ITaggerProvider))]
    [ContentType("text")]
    [TagType(typeof(TextMarkerTag))]
    internal class HeatmapTaggerProvider : ITaggerProvider
    {
        public ITagger<T> CreateTagger<T>(ITextBuffer buffer) where T : ITag
        {
            if (buffer == null) return null;
            return buffer.Properties.GetOrCreateSingletonProperty(() => new HeatmapTagger(buffer)) as ITagger<T>;
        }
    }

    internal class HeatmapTagger : ITagger<TextMarkerTag>
    {
        // Every open buffer has its own tagger; the on/off switch is shared by all of them.
        private static readonly List<WeakReference<HeatmapTagger>> taggers = new List<WeakReference<HeatmapTagger>>();
        public static bool Enabled { get; private set; }

        private readonly ITextBuffer buffer;
        // Replaced as a whole, never modified, so GetTags can read it while blame runs.
        private volatile Dictionary<int, long> lineBlame = new Dictionary<int, long>();

        public HeatmapTagger(ITextBuffer buffer)
        {
            this.buffer = buffer;
            lock (taggers) taggers.Add(new WeakReference<HeatmapTagger>(this));

            if (buffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument document))
            {
                document.FileActionOccurred += (s, e) => {
                    if (e.FileActionType == FileActionTypes.ContentSavedToDisk) UpdateBlame();
                };
            }
            UpdateBlame();
        }

        public static bool Toggle()
        {
            Enabled = !Enabled;
            var live = new List<HeatmapTagger>();
            lock (taggers)
            {
                taggers.RemoveAll(w => !w.TryGetTarget(out _));
                foreach (var w in taggers) if (w.TryGetTarget(out var t)) live.Add(t);
            }
            foreach (var t in live)
            {
                t.UpdateBlame();
                t.RaiseTagsChanged();
            }
            return Enabled;
        }

        public event EventHandler<SnapshotSpanEventArgs> TagsChanged;

        private void RaiseTagsChanged() =>
            TagsChanged?.Invoke(this, new SnapshotSpanEventArgs(new SnapshotSpan(buffer.CurrentSnapshot, 0, buffer.CurrentSnapshot.Length)));

        private void UpdateBlame()
        {
            if (!Enabled) return;

            string filePath = GetFilePath(buffer);
            if (string.IsNullOrEmpty(filePath)) return;

            _ = Task.Run(async () => {
                string output = await RunGitCommandAsync(Path.GetDirectoryName(filePath), $"blame --line-porcelain -- \"{Path.GetFileName(filePath)}\"");
                lineBlame = GitOutput.ParseLinePorcelain(output);
                await Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                RaiseTagsChanged();
            });
        }

        private async Task<string> RunGitCommandAsync(string workingDirectory, string arguments)
        {
            try {
                var startInfo = new System.Diagnostics.ProcessStartInfo {
                    FileName = "git",
                    Arguments = arguments,
                    WorkingDirectory = workingDirectory,
                    RedirectStandardOutput = true,
                    StandardOutputEncoding = System.Text.Encoding.UTF8,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using (var process = System.Diagnostics.Process.Start(startInfo)) {
                    string output = await process.StandardOutput.ReadToEndAsync();
                    process.WaitForExit();
                    return process.ExitCode == 0 ? output : "";
                }
            } catch { return ""; }
        }

        private string GetFilePath(ITextBuffer buffer)
        {
            buffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument document);
            return document?.FilePath;
        }

        public IEnumerable<ITagSpan<TextMarkerTag>> GetTags(NormalizedSnapshotSpanCollection spans)
        {
            var blame = lineBlame;
            if (!Enabled || spans.Count == 0 || blame.Count == 0) yield break;

            var snapshot = spans[0].Snapshot;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long ONE_DAY = 24 * 60 * 60 * 1000;
            long ONE_WEEK = 7 * ONE_DAY;
            long ONE_MONTH = 30 * ONE_DAY;

            foreach (var span in spans)
            {
                int startLine = snapshot.GetLineNumberFromPosition(span.Start);
                int endLine = snapshot.GetLineNumberFromPosition(span.End);

                for (int i = startLine; i <= endLine; i++)
                {
                    if (blame.TryGetValue(i, out long timestamp))
                    {
                        long age = now - timestamp;
                        string type = null;

                        if (age < ONE_DAY) type = "HeatmapHot";
                        else if (age < ONE_WEEK) type = "HeatmapWarm";
                        else if (age < ONE_MONTH) type = "HeatmapLukewarm";

                        if (type != null)
                        {
                            var line = snapshot.GetLineFromLineNumber(i);
                            yield return new TagSpan<TextMarkerTag>(
                                new SnapshotSpan(line.Start, line.Length),
                                new HeatmapTag(type)
                            );
                        }
                    }
                }
            }
        }

    }

    [Export(typeof(EditorFormatDefinition))]
    [Name("HeatmapHot")]
    [UserVisible(true)]
    internal class HeatmapHotDefinition : MarkerFormatDefinition
    {
        public HeatmapHotDefinition()
        {
            this.BackgroundColor = Color.FromArgb(40, 255, 0, 0);
            this.DisplayName = "Heatmap Hot (Last 24h)";
            this.ZOrder = 5;
        }
    }

    [Export(typeof(EditorFormatDefinition))]
    [Name("HeatmapWarm")]
    [UserVisible(true)]
    internal class HeatmapWarmDefinition : MarkerFormatDefinition
    {
        public HeatmapWarmDefinition()
        {
            this.BackgroundColor = Color.FromArgb(30, 255, 165, 0);
            this.DisplayName = "Heatmap Warm (Last Week)";
            this.ZOrder = 5;
        }
    }

    [Export(typeof(EditorFormatDefinition))]
    [Name("HeatmapLukewarm")]
    [UserVisible(true)]
    internal class HeatmapLukewarmDefinition : MarkerFormatDefinition
    {
        public HeatmapLukewarmDefinition()
        {
            this.BackgroundColor = Color.FromArgb(20, 255, 255, 0);
            this.DisplayName = "Heatmap Lukewarm (Last Month)";
            this.ZOrder = 5;
        }
    }
}
