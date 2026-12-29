using System;
using System.Collections.Generic;

namespace RRIT.Insight
{
    public sealed class Sample
    {
        public DateTime Utc;
        public double IdleSeconds;
        public string App = "unknown";
        public string Title = "";
        public string Url;          // null = not a browser, private window, or not readable
    }

    public sealed class Segment
    {
        public DateTime Start, End;
        public string App, Title, Url;
        public bool Idle;
        public double Seconds { get { return (End - Start).TotalSeconds; } }
        public bool SameWindow(Sample s) { return App == s.App && Title == s.Title && Url == s.Url; }
        public Segment Slice(DateTime a, DateTime b, bool idle)
        {
            return new Segment { Start = a, End = b, App = App, Title = Title, Url = Url, Idle = idle };
        }
    }

    /// <summary>
    /// Turns once-a-second samples into finished, non-overlapping segments.
    /// Idle matches ActivityWatch: 180 s without mouse/keyboard input, and the
    /// idle period is counted from the LAST INPUT, not from the 180 s mark. So
    /// time after the last input is held back until we know which it was.
    /// No Windows calls in here, so it can be unit-tested anywhere.
    /// </summary>
    public sealed class Segmenter
    {
        public const double IdleThreshold = 180;
        public const double MaxSegment = 30;    // report long windows in slices
        public const double MaxGap = 10;        // longer between samples = PC slept or helper stopped

        readonly Action<Segment> _emit;
        readonly List<Segment> _held = new List<Segment>();
        Segment _cur;
        DateTime _last;
        DateTime? _idleFrom;

        public Segmenter(Action<Segment> emit) { _emit = emit; }
        public bool IsIdle { get { return _idleFrom != null; } }

        public void Add(Sample s)
        {
            if (_cur != null)
            {
                double gap = (s.Utc - _last).TotalSeconds;
                if (gap < 0 || gap > MaxGap) Stop();
                else _cur.End = s.Utc;
            }
            _last = s.Utc;
            DateTime lastInput = s.Utc.AddSeconds(-Math.Max(0, s.IdleSeconds));

            bool idleEnds = _idleFrom != null && lastInput > _idleFrom.Value.AddSeconds(1.5);
            bool idleStarts = _idleFrom == null && s.IdleSeconds >= IdleThreshold;
            if (_cur == null) _cur = Begin(s);
            else if (!_cur.SameWindow(s) || _cur.Seconds >= MaxSegment || idleEnds || idleStarts)
            {
                _held.Add(_cur);
                _cur = Begin(s);
            }

            if (idleEnds)
            {
                Release(lastInput, true, false);
                _idleFrom = null;
                if (s.IdleSeconds < IdleThreshold) Release(lastInput, false, false);
            }
            else if (idleStarts)
            {
                Release(lastInput, false, false);
                _idleFrom = lastInput;
                Release(DateTime.MaxValue, true, false);
            }
            else if (_idleFrom != null) Release(DateTime.MaxValue, true, false);
            else Release(lastInput, false, false);
        }

        /// <summary>Helper stopped, user signed out, or PC slept: finish what we have.</summary>
        public void Stop()
        {
            if (_cur != null) { _held.Add(_cur); _cur = null; }
            Release(DateTime.MaxValue, _idleFrom != null, true);
            _idleFrom = null;
        }

        static Segment Begin(Sample s)
        {
            return new Segment { Start = s.Utc, End = s.Utc, App = s.App, Title = s.Title, Url = s.Url };
        }

        // Emit held time up to 'until' with the given idle flag, splitting a segment that straddles it.
        void Release(DateTime until, bool idle, bool all)
        {
            while (_held.Count > 0)
            {
                Segment h = _held[0];
                if (all || h.End <= until) { _held.RemoveAt(0); Out(h.Slice(h.Start, h.End, idle)); continue; }
                if (h.Start < until) { Out(h.Slice(h.Start, until, idle)); h.Start = until; }
                return;
            }
        }

        void Out(Segment s) { if (s.Seconds >= 0.05) _emit(s); }
    }
}
