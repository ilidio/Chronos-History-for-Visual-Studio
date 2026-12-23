
// ---- Appended by the smoke test to its own build. Never part of a release. ----
// Runs DevTools protocol requests left in %TEMP%\chronos-smoke and writes the answers back.
namespace ChronosHistoryVS
{
    internal static class SmokeBridge
    {
        public static void Start(Microsoft.Web.WebView2.Core.CoreWebView2 web)
        {
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "chronos-smoke");
            System.IO.Directory.CreateDirectory(dir);
            _ = web.CallDevToolsProtocolMethodAsync("Page.enable", "{}");
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = System.TimeSpan.FromMilliseconds(200) };
            timer.Tick += async (s, e) =>
            {
                foreach (string request in System.IO.Directory.GetFiles(dir, "*.req"))
                {
                    string answer;
                    try
                    {
                        // First line: method. Rest: parameters as JSON.
                        string[] parts = System.IO.File.ReadAllText(request).Split(new[] { '\n' }, 2);
                        System.IO.File.Delete(request);
                        answer = await web.CallDevToolsProtocolMethodAsync(parts[0], parts[1]);
                    }
                    // Still held by someone else (antivirus): try again on the next tick.
                    catch (System.IO.IOException) { continue; }
                    catch (System.Exception ex) { answer = "ERROR " + ex.Message; }
                    string target = System.IO.Path.ChangeExtension(request, ".res");
                    System.IO.File.WriteAllText(target + ".tmp", answer);
                    System.IO.File.Move(target + ".tmp", target);
                }
            };
            timer.Start();
        }
    }
}
