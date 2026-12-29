using System;
using System.IO;
using System.Text;
using System.Threading;

namespace RRIT.Insight
{
    /// <summary>Runs inside the signed-in user's session; writes one sample a second to the service.</summary>
    static class SessionHelper
    {
        public static Sample Take(BrowserAddress browser)
        {
            var s = new Sample { Utc = DateTime.UtcNow, IdleSeconds = Native.IdleSeconds() };
            IntPtr h = Native.GetForegroundWindow();
            if (h == IntPtr.Zero) return s;                       // locked, or between windows
            uint pid; Native.GetWindowThreadProcessId(h, out pid);
            string app = Native.ProcessName(pid);
            if (string.Equals(app, "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
            {
                // Store apps share one host process; the real app owns the inner window.
                uint inner = 0;
                Native.EnumChildWindows(h, (c, _) =>
                {
                    uint cp;
                    if (Native.ClassName(c) != "Windows.UI.Core.CoreWindow") return true;
                    Native.GetWindowThreadProcessId(c, out cp);
                    if (cp == 0 || cp == pid) return true;
                    inner = cp; return false;
                }, IntPtr.Zero);
                if (inner != 0) app = Native.ProcessName(inner) ?? app;
            }
            s.App = app ?? "unknown";
            s.Title = Native.WindowText(h);
            if (app != null && BrowserAddress.Browsers.Contains(app))
            {
                s.Url = browser.Get(h, s.Title);
                if (s.Url != null) s.Title = Text.PageTitle(s.Title);
            }
            return s;
        }

        public static int Run()
        {
            var browser = new BrowserAddress();
            using (var o = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" })
            {
                try
                {
                    while (!browser.Stuck)
                    {
                        o.WriteLine(Text.Pack(Take(browser)));
                        Thread.Sleep(1000);
                    }
                }
                catch (IOException) { }                           // service has gone: finish
            }
            return 0;
        }

        /// <summary>Support tool: collector.exe --selftest file.txt [seconds]</summary>
        public static int SelfTest(string path, int seconds)
        {
            var browser = new BrowserAddress();
            using (var o = new StreamWriter(path, false, new UTF8Encoding(false)) { AutoFlush = true })
                for (int i = 0; i < seconds; i++)
                {
                    Sample s = Take(browser);
                    o.WriteLine(Text.Iso(s.Utc) + " idle=" + (int)s.IdleSeconds + " app=" + s.App + " url=" + (s.Url ?? "-")
                        + " title=" + s.Title + (browser.LastError.Length > 0 ? " err=" + browser.LastError : ""));
                    browser.LastError = "";
                    Thread.Sleep(1000);
                }
            return 0;
        }
    }
}
