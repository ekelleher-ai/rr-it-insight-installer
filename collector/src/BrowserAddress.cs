using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Automation;

namespace RRIT.Insight
{
    /// <summary>
    /// Reads the address bar of the browser window in front through Windows'
    /// accessibility interface (UI Automation). No extension. Never looks inside
    /// the web page itself: the search skips Document elements. Private windows
    /// are not read. All calls run on one worker thread, because a hung browser
    /// can block them.
    /// </summary>
    sealed class BrowserAddress
    {
        public static readonly HashSet<string> Browsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "chrome.exe", "msedge.exe", "firefox.exe", "brave.exe", "opera.exe" };

        sealed class Request { public IntPtr Hwnd; public string Title; }
        readonly AutoResetEvent _go = new AutoResetEvent(false), _done = new AutoResetEvent(false);
        volatile Request _req;
        volatile bool _busy;
        DateTime _busySince;

        IntPtr _hwnd; string _title, _url, _next; DateTime _readAt, _searchedAt;
        AutomationElement _bar;
        public string LastError = "";

        public BrowserAddress()
        {
            var t = new Thread(Work) { IsBackground = true, Name = "uia" };
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
        }

        public bool Stuck { get { return _busy && (DateTime.UtcNow - _busySince).TotalSeconds > 60; } }

        public string Get(IntPtr hwnd, string title)
        {
            if (_busy) return null;
            _done.Reset();
            _req = new Request { Hwnd = hwnd, Title = title };
            _busySince = DateTime.UtcNow; _busy = true;
            _go.Set();
            return _done.WaitOne(700) ? _url : null;
        }

        void Work()
        {
            while (true)
            {
                _go.WaitOne();
                try { Read(_req); }
                catch (Exception e) { _bar = null; LastError = e.GetType().Name + ": " + e.Message; }
                _busy = false;
                _done.Set();
            }
        }

        void Read(Request r)
        {
            DateTime now = DateTime.UtcNow;
            bool newWindow = r.Hwnd != _hwnd, newTitle = newWindow || r.Title != _title;
            if (!newTitle && (now - _readAt).TotalSeconds < 3) return;
            if (newWindow) { _bar = null; _searchedAt = DateTime.MinValue; }
            if (newTitle) _url = _next = null;      // never carry an address over to another page
            _hwnd = r.Hwnd; _title = r.Title; _readAt = now;

            AutomationElement root = AutomationElement.FromHandle(r.Hwnd);
            if (Text.IsPrivateWindow(r.Title) || Text.IsPrivateWindow(root.Current.Name)) { _url = null; return; }

            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (_bar == null)
                {
                    if ((now - _searchedAt).TotalSeconds < 5 && attempt == 0 && !newTitle) return;
                    _searchedAt = now;
                    _bar = Find(root);
                    if (_bar == null) return;       // full-screen video etc.: keep the page's address
                }
                try
                {
                    // Typing in the bar: its text is what's being typed, not the page.
                    if (_bar.Current.HasKeyboardFocus) return;
                    object p;
                    if (_bar.TryGetCurrentPattern(ValuePattern.Pattern, out p))
                    {
                        string url = Text.ToUrl(((ValuePattern)p).Current.Value);
                        // On a click the address changes a moment before the title. Under the
                        // old title, only believe a new address if it's still there next second.
                        if (_url == null || url == _url || url == _next) { _url = url; _next = null; }
                        else { _next = url; _readAt = now.AddSeconds(-3); }
                    }
                    return;
                }
                catch (ElementNotAvailableException) { _bar = null; }
            }
        }

        static AutomationElement Find(AutomationElement root)
        {
            TreeWalker w = TreeWalker.ControlViewWalker;
            var queue = new Queue<AutomationElement>();
            queue.Enqueue(root);
            AutomationElement fallback = null;
            for (int seen = 0; queue.Count > 0 && seen < 600; )
            {
                for (AutomationElement c = w.GetFirstChild(queue.Dequeue()); c != null && seen < 600; c = w.GetNextSibling(c), seen++)
                {
                    ControlType t = c.Current.ControlType;
                    if (t == ControlType.Document) continue;      // the web page: never go in
                    if (t == ControlType.Edit || t == ControlType.ComboBox)
                    {
                        string key = c.Current.AccessKey ?? "", name = c.Current.Name ?? "";
                        if (key.IndexOf("Ctrl+L", StringComparison.OrdinalIgnoreCase) >= 0
                            || name == "Address and search bar" || c.Current.AutomationId == "urlbar-input") return c;
                        if (fallback == null && t == ControlType.Edit) fallback = c;
                    }
                    queue.Enqueue(c);
                }
            }
            return fallback;    // other display languages; ToUrl rejects anything that isn't an address
        }
    }
}
