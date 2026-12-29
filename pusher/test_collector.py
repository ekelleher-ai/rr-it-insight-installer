"""Change-over and reading tests for the collector source. Run: python pusher/test_collector.py"""
import json, logging, os, sys, tempfile, time
from datetime import datetime, timezone
from pathlib import Path
import requests
tmp = Path(tempfile.mkdtemp()); os.environ["PROGRAMDATA"] = str(tmp)
sys.path.insert(0, str(Path(__file__).parent))
import aw_pusher as p
p.COLLECTOR_PROVEN_FILE = tmp / "proven.json"
logging.disable(logging.CRITICAL); log = logging.getLogger("t")
fails = 0
def ok(c, n):
    global fails; fails += not c; print("ok  " if c else "FAIL", n)
iso = lambda t: datetime.fromtimestamp(t, tz=timezone.utc).isoformat(timespec="milliseconds")
now = time.time(); T = now - 3600
D = p.COLLECTOR_DIR
def line(t, d, app="excel.exe", title="Book1", url=None, idle=False):
    return json.dumps(dict(timestamp=iso(t), duration=d, idle=idle, app=app, title=title, url=url)) + "\n"
def status(age=0, cur="excel.exe", idle=False):
    D.mkdir(parents=True, exist_ok=True)
    (D / "status.json").write_text(json.dumps(dict(at=iso(time.time() - age), current=cur, idle=idle, since=iso(T))))
def write(name, text, mode="a"):
    with open(D / name, mode, encoding="utf-8", newline="") as f: f.write(text)

class AW:
    up = True; win = []; calls = 0
    def list_buckets(self):
        AW.calls += 1
        if not self.up: raise requests.ConnectionError("down")
        return {"w": {"type": "currentwindow"}}
    def get_events(self, b, s, l): return [e for e in self.win if s is None or e["timestamp"] >= s]
aw = AW(); cfg = p.Config("x", "z", "k", "c", 30, "PC", "jane", 30, "r")
def rows(st): return st.conn.execute("SELECT app_or_domain, title, url, timestamp_iso, duration_seconds, idle_flag FROM outbox ORDER BY id").fetchall()
total = lambda st: sum(r[4] for r in rows(st))
def fresh(n):
    for f in D.glob("*") if D.exists() else []: f.unlink()
    return p.State(tmp / f"{n}.sqlite3")

# 1. existing PC, collector missing: ActivityWatch carries on
st = fresh("a"); aw.win = [dict(id=1, timestamp=iso(T), duration=100, data=dict(app="word.exe", title="x"))]
p.poll_source(aw, st, cfg, log); ok(total(st) == 100 and st.get_setting("source") is None, "collector absent: stays on ActivityWatch")
# 2. collector alive, nothing written yet
status(); p.poll_source(aw, st, cfg, log); ok(st.get_setting("source") is None, "collector alive but no events: stays on ActivityWatch")
# 3. stale collector
write("events-20261229.jsonl", line(T + 50, 100)); status(age=600); p.poll_source(aw, st, cfg, log)
ok(st.get_setting("source") is None, "collector stopped: stays on ActivityWatch")
# 4. change-over with overlap: AW has read to T+120, collector has T+50..T+150
aw.win[0]["duration"] = 120; status(); p.poll_source(aw, st, cfg, log)
ok(st.get_setting("source") == "collector" and abs(total(st) - 150) < 0.01, "change-over: overlap counted once, nothing missed")
# 5. AW never read again
n = AW.calls; p.poll_source(aw, st, cfg, log); ok(AW.calls == n and abs(total(st) - 150) < 0.01, "ActivityWatch not read again, no repeats")
# 6. half-written line
l = line(T + 200, 30, "chrome.exe", "Pay \u00a3", "https://www.bbc.co.uk/news?x=1"); write("events-20261229.jsonl", l[:40]); p.poll_source(aw, st, cfg, log)
a = total(st); write("events-20261229.jsonl", l[40:]); p.poll_source(aw, st, cfg, log)
r = rows(st)[-1]; ok(abs(a - 150) < 0.01 and r[0] == "bbc.co.uk" and r[1] == "Pay \u00a3" and r[4] == 30, "half-written line waits, then reads whole; site name extracted")
# 7. damaged lines, new day, restart
write("events-20261229.jsonl", "{bad}\n[1]\n\n" + line(T + 300, 10)); write("events-20261230.jsonl", line(T + 400, 20, idle=True))
st.conn.close(); st = p.State(tmp / "a.sqlite3"); p.poll_source(aw, st, cfg, log)
ok(abs(total(st) - 210) < 0.01 and rows(st)[-1][5] == 1, "damaged lines skipped, next day's file read, survives restart")
write("events-20261230.jsonl", line(T + 450, 5)); (D / "events-20261229.jsonl").unlink(); p.poll_source(aw, st, cfg, log)
ok(abs(total(st) - 215) < 0.01, "old file tidied away: carries on in the current one")
# 8. crash between queueing and saving position
write("events-20261230.jsonl", line(T + 500, 7)); real = st.conn
class Boom:
    def __getattr__(s, n): return getattr(real, n)
    def __enter__(s): return real.__enter__()
    def __exit__(s, *a):
        real.__exit__(RuntimeError, RuntimeError("crash"), None); raise RuntimeError("crash")
st.conn = Boom()
try: p.poll_source(aw, st, cfg, log)
except Exception: pass
st.conn = real; b = total(st); p.poll_source(aw, st, cfg, log)
ok(abs(b - 215) < 0.01 and abs(total(st) - 222) < 0.01, "crash while queueing: not lost, not repeated")
# 9. live view
status(cur="https://www.github.com/a/secret?token=1"); p.poll_source(aw, st, cfg, log); ok(p._current["app"] == "github.com", "Live view gets the site name only, never the address")
status(age=999); p.poll_source(aw, st, cfg, log); ok(p._current["app"] is None, "collector stopped: Live view shows nothing rather than stale")
# 10. proof file counts active time only
j = json.loads(p.COLLECTOR_PROVEN_FILE.read_text()); print("     activeSeconds:", j["activeSeconds"], "expected about 82"); ok(abs(j["activeSeconds"] - 82) <= 1, "proof counts active time only")
# 11. new PC with no ActivityWatch
st = fresh("b"); aw.up = False; status(); p.poll_source(aw, st, cfg, log); write("events-20261229.jsonl", line(T, 60)); p.poll_source(aw, st, cfg, log)
ok(total(st) == 60 and st.get_setting("source") == "collector", "new PC without ActivityWatch")
# 12. upload shape unchanged
sent = []
p.deliver = lambda s, u, path, z, payload, lg: (sent.append(payload), p._Reply(200, data={}, via="receiver"))[1]
cfg = p.Config("x", "z", "k", "c", 30, "PC", "jane", 30, "r"); ok(p.flush_outbox(st, cfg, None, log), "upload drains the queue")
ok(set(sent[0]["inputs"]["events"][0]) == {"appOrDomain", "title", "url", "timestamp", "durationSeconds", "idleFlag"}, "upload fields identical to the current agent")
print("FAILED" if fails else "all passed"); sys.exit(bool(fails))
