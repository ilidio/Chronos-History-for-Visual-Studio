using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.Shell;

namespace ChronosHistoryVS
{
    [Guid("D1C8C8C8-C8C8-C8C8-C8C8-D1C8C8C8C8C8")]
    public class ChronosOptionsPage : DialogPage
    {
        private string apiKey = "";
        private string language = "English";
        private string model = "gemini-3.8-flash";
        private bool saveInProjectFolder = false;

        [Category("AI Settings")]
        [DisplayName("Gemini API Key")]
        [PasswordPropertyText(true)]
        [Description("The API key for Google Gemini AI. Get one at https://aistudio.google.com/")]
        public string ApiKey
        {
            get => apiKey;
            set => apiKey = value;
        }

        [Category("AI Settings")]
        [DisplayName("Language")]
        [Description("Preferred language for AI generated content.")]
        public string Language
        {
            get => language;
            set => language = value;
        }

        [Category("AI Settings")]
        [DisplayName("Model")]
        [Description("Gemini model to use.")]
        public string Model
        {
            get => model;
            set => model = value;
        }

        [Category("Storage Settings")]
        [DisplayName("Save In Project Folder")]
        [Description("If enabled, Chronos history will be stored in a .history folder in the project root instead of internal extension storage.")]
        public bool SaveInProjectFolder
        {
            get => saveInProjectFolder;
            set => saveInProjectFolder = value;
        }

        [Category("Storage Settings")]
        [DisplayName("Exclude Patterns")]
        [Description("Extra files or folders to leave out of history, separated by ';' (for example *.log;secrets/**). Secret files (.env, keys, certificates) and build folders are always excluded.")]
        public string ExcludePatterns { get; set; } = "";

        [Category("Storage Settings")]
        [DisplayName("Max Days")]
        [Description("Delete snapshots older than this many days when saving. 0 keeps everything. Labels, pinned snapshots and the newest snapshot of each file are always kept.")]
        public int MaxDays { get; set; }

        [Category("Storage Settings")]
        [DisplayName("Max Size (MB)")]
        [Description("Delete the oldest snapshots of a project once its history grows beyond this size. 0 means no limit.")]
        public int MaxSizeMB { get; set; }
    }
}
