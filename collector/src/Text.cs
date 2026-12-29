using System;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace RRIT.Insight
{
    public static class Text
    {
        static readonly Regex Host = new Regex(
            @"^(localhost|\d{1,3}(\.\d{1,3}){3}|\[[0-9a-f:]+\]|([\p{L}\p{N}_-]+\.)+[\p{L}\p{N}-]{2,})(:\d{1,5})?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Address-bar text to a URL, or null if it isn't one (search text, blank tab...).</summary>
        public static string ToUrl(string bar)
        {
            if (string.IsNullOrWhiteSpace(bar)) return null;
            bar = bar.Trim();
            if (bar.Length > 2000) bar = bar.Substring(0, 2000);
            int p = bar.IndexOf("://", StringComparison.Ordinal);
            string scheme = p > 0 ? bar.Substring(0, p).ToLowerInvariant() : "https";
            string rest = p > 0 ? bar.Substring(p + 3) : bar;
            int end = rest.IndexOfAny(new[] { '/', '?', '#' });
            string host = end >= 0 ? rest.Substring(0, end) : rest;
            int at = host.LastIndexOf('@');
            if (at >= 0)
            {
                if (p <= 0) return null;                    // an e-mail address, not a site
                host = host.Substring(at + 1);              // never record user:password@
                rest = host + (end >= 0 ? rest.Substring(end) : "");
            }
            if (scheme == "http" || scheme == "https")
                return Host.IsMatch(host) ? scheme + "://" + rest : null;
            if (scheme == "edge" || scheme == "chrome" || scheme == "about" || scheme == "brave")
                return host.Length > 0 && host.IndexOf(' ') < 0 ? scheme + "://" + rest : null;
            return null;                                    // file://, extensions, anything unusual
        }

        public static bool IsPrivateWindow(string name)
        {
            if (name == null) return false;
            return name.IndexOf("InPrivate", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("(Incognito)", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Private Browsing", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static readonly Regex Suffix = new Regex(
            @"( and \d+ more pages?)?( [-\u2013\u2014] [^-\u2013\u2014]{1,40})? [-\u2013\u2014] (Google Chrome|Microsoft\u200B? Edge|Mozilla Firefox|Brave|Opera)$",
            RegexOptions.CultureInvariant);

        static readonly Regex SuffixNoProfile = new Regex(
            @" [-\u2013\u2014] (Google Chrome|Mozilla Firefox|Brave|Opera)$", RegexOptions.CultureInvariant);

        /// <summary>
        /// Page title without the browser's own ending. Only Edge puts a profile
        /// name in its title, so only Edge has one removed.
        /// </summary>
        public static string PageTitle(string title)
        {
            if (title == null) return "";
            string r = title.IndexOf("Edge", StringComparison.Ordinal) >= 0
                ? Suffix.Replace(title, "") : SuffixNoProfile.Replace(title, "");
            return r.Length > 0 ? r : title;
        }

        public static string Json(string s)
        {
            if (s == null) return "null";
            var b = new StringBuilder("\"");
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '"' || c == '\\') b.Append('\\').Append(c);
                else if (c < 32 || c == 127 || (char.IsSurrogate(c) && !Paired(s, i)))
                    b.Append(char.IsSurrogate(c) ? "\\ufffd" : "\\u" + ((int)c).ToString("x4"));
                else b.Append(c);
            }
            return b.Append('"').ToString();
        }

        static bool Paired(string s, int i)
        {
            return char.IsHighSurrogate(s[i]) ? i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])
                                              : i > 0 && char.IsHighSurrogate(s[i - 1]);
        }

        public static string Iso(DateTime utc)
        {
            return utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'+00:00'", CultureInfo.InvariantCulture);
        }

        public static string EventLine(Segment s)
        {
            return "{\"timestamp\":\"" + Iso(s.Start) + "\",\"duration\":"
                + s.Seconds.ToString("0.###", CultureInfo.InvariantCulture)
                + ",\"idle\":" + (s.Idle ? "true" : "false")
                + ",\"app\":" + Json(s.App) + ",\"title\":" + Json(s.Title) + ",\"url\":" + Json(s.Url) + "}";
        }

        // Helper -> service line: idleSeconds TAB app TAB title TAB url, text as base64.
        public static string Pack(Sample s)
        {
            return s.IdleSeconds.ToString("0.###", CultureInfo.InvariantCulture) + "\t" + B(s.App) + "\t" + B(s.Title) + "\t" + B(s.Url);
        }

        public static Sample Unpack(string line, DateTime utc)
        {
            if (line == null || line.Length > 20000) return null;
            string[] f = line.Split('\t');
            double idle;
            if (f.Length != 4 || !double.TryParse(f[0], NumberStyles.Float, CultureInfo.InvariantCulture, out idle)) return null;
            if (double.IsNaN(idle) || idle < 0 || idle > 1e8) return null;
            try
            {
                string app = U(f[1]), url = U(f[3]);
                return new Sample { Utc = utc, IdleSeconds = idle, App = app.Length > 0 ? app : "unknown", Title = U(f[2]), Url = url.Length > 0 ? url : null };
            }
            catch (FormatException) { return null; }
        }

        static string B(string s)
        {
            if (s == null) return "";
            if (s.Length > 2000) s = s.Substring(0, 2000);
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(s));
        }
        static string U(string s) { return Encoding.UTF8.GetString(Convert.FromBase64String(s)); }
    }
}
