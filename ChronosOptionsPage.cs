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
    }
}
