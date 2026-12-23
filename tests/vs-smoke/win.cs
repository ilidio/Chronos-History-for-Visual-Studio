using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

public static class Win
{
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32")] static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32")] static extern bool EnumChildWindows(IntPtr h, EnumProc p, IntPtr l);
    [DllImport("user32")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("ole32")] static extern int GetRunningObjectTable(int r, out IRunningObjectTable rot);
    [DllImport("ole32")] static extern int CreateBindCtx(int r, out IBindCtx ctx);

    static string Text(IntPtr h) { var s = new StringBuilder(4096); GetWindowText(h, s, 4096); return s.ToString(); }
    static string Class(IntPtr h) { var s = new StringBuilder(256); GetClassName(h, s, 256); return s.ToString(); }

    // Visible dialog boxes of a process: "handle|title|text of its labels".
    public static string[] Dialogs(int pid)
    {
        var found = new List<string>();
        EnumWindows((h, l) =>
        {
            uint p; GetWindowThreadProcessId(h, out p);
            if (p != pid || !IsWindowVisible(h) || Class(h) != "#32770") return true;
            var text = new StringBuilder();
            EnumChildWindows(h, (c, x) => { if (Class(c) == "Static") text.Append(Text(c)).Append(' '); return true; }, IntPtr.Zero);
            found.Add(h.ToInt64() + "|" + Text(h) + "|" + text);
            return true;
        }, IntPtr.Zero);
        return found.ToArray();
    }

    public static object Dte(int pid)
    {
        IRunningObjectTable rot; IEnumMoniker monikers; IBindCtx ctx;
        GetRunningObjectTable(0, out rot);
        rot.EnumRunning(out monikers);
        CreateBindCtx(0, out ctx);
        var one = new IMoniker[1];
        while (monikers.Next(1, one, IntPtr.Zero) == 0)
        {
            string name;
            one[0].GetDisplayName(ctx, null, out name);
            if (name.StartsWith("!VisualStudio.DTE") && name.EndsWith(":" + pid))
            {
                object dte; rot.GetObject(one[0], out dte); return dte;
            }
        }
        return null;
    }
}
