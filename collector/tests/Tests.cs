using System;
using System.Collections.Generic;
using System.Linq;
using RRIT.Insight;

static class Tests
{
    static int fails, count;
    static void Ok(bool c, string n) { count++; if (!c) fails++; Console.WriteLine((c ? "ok   " : "FAIL ") + n); }
    static readonly DateTime T0 = new DateTime(2026, 12, 29, 9, 0, 0, DateTimeKind.Utc);

    // idle(t): seconds since last input; win(t): window name; on(t): sample taken?
    static List<Segment> Sim(int secs, Func<int, double> idle, Func<int, string> win, Func<int, bool> on = null, bool stop = true)
    {
        var o = new List<Segment>(); var g = new Segmenter(o.Add);
        for (int t = 0; t <= secs; t++)
            if (on == null || on(t)) g.Add(new Sample { Utc = T0.AddSeconds(t), IdleSeconds = idle(t), App = win(t) });
        if (stop) g.Stop();
        return o;
    }
    static double Sum(List<Segment> s, bool idle, string app = null) => s.Where(x => x.Idle == idle && (app == null || x.App == app)).Sum(x => x.Seconds);
    static bool Near(double a, double b) => Math.Abs(a - b) <= 1.01;
    static bool Tidy(List<Segment> s) => s.Zip(s.Skip(1), (a, b) => b.Start >= a.End).All(x => x);

    static int Main()
    {
        var r = Sim(600, t => 0, t => t < 200 ? "a" : "b");
        Ok(Near(Sum(r, false, "a"), 200) && Near(Sum(r, false, "b"), 400) && Sum(r, true) == 0, "two windows, all active, exact totals");
        Ok(r.All(x => x.Seconds <= 31), "long windows reported in slices of about 30 s");

        r = Sim(900, t => t < 300 ? 0 : t - 300, t => "a");
        Ok(Near(Sum(r, false), 300) && Near(Sum(r, true), 600), "idle counted from last input, not from the 180 s mark");

        r = Sim(900, t => t < 300 ? 0 : t < 700 ? t - 300 : 0, t => "a");
        Ok(Near(Sum(r, false), 500) && Near(Sum(r, true), 400), "comes back from idle");

        r = Sim(900, t => t % 170, t => "a");
        Ok(Sum(r, true) == 0 && Near(Sum(r, false), 900), "reading with input every 170 s is all active");

        r = Sim(1000, t => t < 100 ? 0 : t < 600 ? t - 100 : 0, t => t < 150 ? "a" : t < 650 ? "b" : "c");
        Ok(Near(Sum(r, false, "a"), 100) && Near(Sum(r, true, "a"), 50) && Near(Sum(r, true, "b"), 450) && Near(Sum(r, false, "b"), 50) && Near(Sum(r, false, "c"), 350), "window changes across an idle spell land in the right place");
        Ok(Tidy(r) && Near(r.Sum(x => x.Seconds), 1000), "no overlaps, nothing lost");

        r = Sim(5000, t => 0, t => "a", t => t < 100 || t > 4900);
        Ok(Near(r.Sum(x => x.Seconds), 199), "sleep gap is not counted as anything");

        r = Sim(5000, t => t < 100 ? 0 : t < 4901 ? t - 100 : 0, t => "a", t => t < 1000 || t > 4900);
        Ok(Near(Sum(r, false), 199) && Near(Sum(r, true), 900) && Tidy(r), "sleep while idle");

        var rnd = new Random(7); bool all = true;
        for (int k = 0; k < 300; k++)
        {
            var input = new bool[1501]; var w = new string[1501]; string cw = "w0"; bool busy = true; double id = 0; var ids = new double[1501];
            for (int t = 0; t <= 1500; t++)
            {
                if (rnd.Next(200) == 0) busy = !busy;
                if (rnd.Next(25) == 0) cw = "w" + rnd.Next(4);
                w[t] = cw; id = busy ? 0 : id + 1; ids[t] = id;
            }
            r = Sim(1500, t => ids[t], t => w[t]);
            // truth: a second is idle if it sits in an input-free run of 180 s or more
            double idleTruth = 0; int run = 0;
            for (int t = 0; t <= 1500; t++) { if (ids[t] > 0) run++; else { if (run >= 180) idleTruth += run; run = 0; } }
            if (run >= 180) idleTruth += run;
            if (!Tidy(r) || !Near(r.Sum(x => x.Seconds), 1500) || Math.Abs(Sum(r, true) - idleTruth) > 9) all = false;
        }
        Ok(all, "300 random days: no overlaps, nothing lost, idle total right");

        var held = Sim(100, t => t, t => "a", null, false);
        Ok(held.Count == 0, "time after last input is held until known");

        string U(string s) => Text.ToUrl(s);
        Ok(U("github.com/a/b?x=1") == "https://github.com/a/b?x=1", "address without https://");
        Ok(U("https://www.bbc.co.uk/news") == "https://www.bbc.co.uk/news", "full address");
        Ok(U("http://intranet.local:8080/x") == "http://intranet.local:8080/x" && U("192.168.1.10/admin") == "https://192.168.1.10/admin", "local addresses");
        Ok(U("cheap flights to spain") == null && U("weather") == null && U("") == null && U(null) == null, "search text ignored");
        Ok(U("jane@client.co.uk") == null, "typed e-mail address ignored");
        Ok(U("https://user:pass@host.example/x") == "https://host.example/x", "password in an address is dropped");
        Ok(U("edge://settings/profiles") == "edge://settings/profiles" && U("file:///C:/Users/x/pay.pdf") == null, "browser pages kept, local file paths ignored");
        Ok(Text.IsPrivateWindow("x - [InPrivate] - Microsoft Edge") && Text.IsPrivateWindow("x - Google Chrome (Incognito)") && !Text.IsPrivateWindow("GitHub - Google Chrome"), "private windows recognised");
        Ok(Text.PageTitle("Inbox (3) and 4 more pages - Work - Microsoft\u200b Edge") == "Inbox (3)", "Edge title tidied");
        Ok(Text.PageTitle("a - b - Google Chrome") == "a - b", "Chrome title keeps its own dashes");
        var smp = new Sample { IdleSeconds = 1.5, App = "x.exe", Title = "tab\there \u00a3 \ud83d\ude00 \"q\"\n", Url = null };
        var back = Text.Unpack(Text.Pack(smp), T0);
        Ok(back.Title == smp.Title && back.Url == null && back.App == "x.exe" && back.IdleSeconds == 1.5, "helper line round trip");
        Ok(Text.Unpack("junk", T0) == null && Text.Unpack("1\t!!\t\t", T0) == null && Text.Unpack("NaN\t\t\t", T0) == null, "bad lines ignored");
        var line = Text.EventLine(new Segment { Start = T0, End = T0.AddSeconds(2.5), App = "x", Title = smp.Title + "\ud83d", Url = null });
        using (var d = System.Text.Json.JsonDocument.Parse(line)) Ok(d.RootElement.GetProperty("duration").GetDouble() == 2.5, "event line is valid JSON even with broken characters");
        Console.WriteLine($"{count - fails}/{count} passed");
        return fails == 0 ? 0 : 1;
    }
}
