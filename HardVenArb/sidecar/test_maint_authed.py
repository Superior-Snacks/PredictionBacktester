"""A main-API answer that DECLARES maintenance latches it (2026-12-14).

Pinnacle went into maintenance at ~12:10 UTC. Every logged-in call answered {"title": "MAINTENANCE", ...} from
12:12, but the latch counted only the GUEST API and no guest call happened until the lifecycle's slate fetch at
13:18: 66 minutes of an open site, a false "LOGIN DIED", and frozen prices served as live. This pins:
  - what counts as a declaration: the stated fields only, never a stock 503 page's body text;
  - an odds/status 5xx that declares it latches at once, with the venue's words and the response kept;
  - a bare 5xx, a wallet or bet-history answer, a 500/401/429, or no response does not;
  - nothing more while already latched, and exit stays guest-only;
  - an evidence file never keeps a cookie or session header;
  - the keepalive pass trips it with its ONE request, the wallet check and a bare 503 do not;
  - an OPEN site closes, screenshot first.
Offline: no venue, no Discord, no browser - all fakes.

    python test_maint_authed.py          # exit 0 = all pass
"""
from __future__ import annotations
import asyncio
import json
import os
import sys
import tempfile
from datetime import datetime
from pathlib import Path

os.environ.pop("DISCORD_WEBHOOK_URL", None)           # nothing here may post
os.environ.setdefault("PINNACLE_ODDS_MODE", "ws")
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import maintenance  # noqa: E402
from lifecycle import PinnacleLifecycle  # noqa: E402
from pinnacle_adapter import PinnacleAdapter  # noqa: E402

PASS = FAIL = 0


def check(name, ok, got=""):
    global PASS, FAIL
    if ok:
        PASS += 1
        print(f"  PASS  {name}")
    else:
        FAIL += 1
        print(f"  FAIL  {name}" + (f"  (got {got})" if got != "" else ""))


# What Pinnacle answered on 2026-12-14, verbatim (shots/maintenance/20261214_131812_http503.txt).
PIN = ('{"type": "about:blank", "title": "MAINTENANCE", '
       '"detail": "API is currently undergoing maintenance, try again later", "status": 503}')
APACHE = ("<html><head><title>503 Service Unavailable</title></head><body><h1>Service Unavailable</h1>"
          "<p>The server is temporarily unable to service your request due to maintenance downtime or capacity "
          "problems. Please try again later.</p></body></html>")
CF_502 = "<html><head><title>pinnacle.com | 502: Bad gateway</title></head><body>Bad gateway</body></html>"
LEAGUE = "/leagues/302984/markets/straight"


class Resp:
    def __init__(self, code, text="", headers=None,
                 url="https://api.arcadia.pinnacle.com/0.1/leagues/302984/markets/straight"):
        self.status_code, self.text, self.headers, self.url = code, text, headers or {}, url

    def json(self):
        return json.loads(self.text)


class NoText:
    """Like test_keepalive_stop's fake: no .text, json() is a list."""
    status_code = 503
    headers = {}

    def json(self):
        return []


def reset(folder):
    maintenance._since = None
    maintenance._entered_by = ""
    maintenance._on_enter.clear()
    maintenance._on_exit.clear()
    maintenance._notify = None
    maintenance._ev_count = 0
    maintenance.SHOTS = Path(folder)


def files(folder):
    return sorted(Path(folder).glob("*.txt"))


def main() -> int:
    # ── what counts as a declaration ───────────────────────────────────────────────────────────
    ans = maintenance.maintenance_answer
    check("Pinnacle's 12-14 answer is a declaration", ans(Resp(503, PIN)) == "MAINTENANCE", ans(Resp(503, PIN)))
    js = '{"title": "Service Unavailable", "detail": "Scheduled maintenance until 14:00 UTC"}'
    check("...so is a JSON detail that says it", ans(Resp(503, js)) == "Scheduled maintenance until 14:00 UTC",
          ans(Resp(503, js)))
    nested = '{"error": {"code": 503, "message": "Platform maintenance in progress"}}'
    check("...and a nested error message", ans(Resp(503, nested)) == "Platform maintenance in progress",
          ans(Resp(503, nested)))
    page = "<html><head><title>Pinnacle - Scheduled Maintenance</title></head><body>back soon</body></html>"
    check("...and an HTML page titled so", ans(Resp(503, page)) == "Pinnacle - Scheduled Maintenance")
    check("Apache's stock 503 (maintenance only in its body text) is NOT", ans(Resp(503, APACHE)) == "",
          ans(Resp(503, APACHE)))
    check("a Cloudflare 502 page is not", ans(Resp(502, CF_502)) == "")
    check("plain body text never counts", ans(Resp(503, "Under maintenance")) == "")
    check("a JSON list, or a response without text: nothing, no raise",
          ans(Resp(503, "[]")) == "" and ans(NoText()) == "")

    # ── an odds call that declares it latches at once ──────────────────────────────────────────
    tmp = tempfile.mkdtemp(prefix="maint_authed_")
    reset(tmp)
    fired = []
    maintenance.on_enter(lambda: fired.append("enter"))
    hdr = {"server": "cloudflare", "set-cookie": "sid=SECRET123; Path=/", "x-session": "SECRET456"}
    entered = maintenance.note_authed_status(503, LEAGUE, Resp(503, PIN, hdr))
    st = maintenance.status()
    check("a declared 503 on the keepalive's league call latches", entered and maintenance.active(), st)
    check("...named as the main API call", st["entered_by"] == f"API GET {LEAGUE}", st["entered_by"])
    check("...the enter hooks ran (pause activity, close the site)", fired == ["enter"], fired)
    kept = files(tmp)
    text = kept[0].read_text(encoding="utf-8") if kept else ""
    check("...its response is kept, with the venue's words as the gist",
          len(kept) == 1 and "gist: MAINTENANCE" in text and "API is currently undergoing maintenance" in text,
          [f.name for f in kept])
    check("...but never a cookie or session header",
          "SECRET123" not in text and "SECRET456" not in text and "set-cookie: <redacted>" in text
          and "server: cloudflare" in text, text[:400])

    again = maintenance.note_authed_status(503, LEAGUE, Resp(503, PIN))
    check("already latched: nothing more (no hook, no file)", not again and fired == ["enter"] and len(files(tmp)) == 1,
          (again, fired, len(files(tmp))))
    maintenance.note_authed_status(200, LEAGUE, Resp(200, "[]"))
    check("a main-API 200 does NOT release it (exit stays guest-only)", maintenance.active())
    maintenance.note_status(200, "re-check window open", Resp(200, "[]"))
    check("...the guest re-check's 200 does", not maintenance.active())

    # ── what never latches ────────────────────────────────────────────────────────────────────
    for code, path, resp, why in [
            (503, "/wallet/balance", Resp(503, PIN), "the wallet, even when it declares maintenance"),
            (503, "/bets?status=settled&startDate=2026-11-09T00:00:00Z", Resp(503, PIN), "the bet history"),
            (503, LEAGUE, Resp(503, APACHE), "a bare 503 on an odds call"),
            (502, LEAGUE, Resp(502, CF_502), "a Cloudflare 502"),
            (500, LEAGUE, Resp(500, PIN), "a 500 (not a maintenance code)"),
            (401, LEAGUE, Resp(401, PIN), "a 401"),
            (429, LEAGUE, Resp(429, PIN), "a 429"),
            (503, LEAGUE, None, "no response in hand"),
            (None, LEAGUE, Resp(503, PIN), "no status at all")]:
        tmpn = tempfile.mkdtemp(prefix="maint_authed_")
        reset(tmpn)
        got = maintenance.note_authed_status(code, path, resp)
        check(f"not: {why}", not got and not maintenance.active() and not files(tmpn), (got, maintenance.status()))

    for code, path in [(503, "/status"), (504, "/matchups/1642029302/markets/related/straight")]:
        reset(tempfile.mkdtemp(prefix="maint_authed_"))
        check(f"a declared {code} on {path} latches", maintenance.note_authed_status(code, path, Resp(code, PIN))
              and maintenance.active())

    # ── through the adapter: the keepalive pass, the wallet, the status ping ─────────────────────
    class FakeClient:
        def __init__(self, resp):
            self.resp, self.calls = resp, []

        async def get(self, url):
            self.calls.append(url)
            return self.resp

    def adapter(resp):
        a = PinnacleAdapter()
        a._session_source = "browser"
        a._session_proven = True              # authed REST allowed
        a._jitter_ms = 0
        a._http = FakeClient(resp)
        return a

    leagues = [str(302984 + i) for i in range(9)]

    reset(tempfile.mkdtemp(prefix="maint_authed_"))
    a = adapter(Resp(503, PIN))
    _, stopped = asyncio.run(a._league_pass(leagues, a._refresh_league, "session-keepalive", stop_on_giveup=True))
    check("keepalive into the 12-14 answer: ONE request, and the latch is set by it",
          len(a._http.calls) == 1 and stopped == 503 and maintenance.active()
          and maintenance.status()["entered_by"] == "API GET /leagues/302984/markets/straight",
          (len(a._http.calls), stopped, maintenance.status()["entered_by"]))

    reset(tempfile.mkdtemp(prefix="maint_authed_"))
    a = adapter(Resp(503, APACHE))
    _, stopped = asyncio.run(a._league_pass(leagues, a._refresh_league, "session-keepalive", stop_on_giveup=True))
    check("keepalive into a bare 503: still stops at one request, but no latch (as before)",
          len(a._http.calls) == 1 and stopped == 503 and not maintenance.active(), (len(a._http.calls), stopped))

    reset(tempfile.mkdtemp(prefix="maint_authed_"))
    a = adapter(Resp(503, PIN))
    a._session_ready = True
    bal = asyncio.run(a.balance())
    check("the wallet check into the 12-14 answer: unknown balance, NO latch",
          bal is None and len(a._http.calls) == 1 and not maintenance.active(), (bal, maintenance.status()))

    reset(tempfile.mkdtemp(prefix="maint_authed_"))
    a = adapter(Resp(503, PIN))
    asyncio.run(a._http_get("/status", authed=False))
    check("the /status ping into the 12-14 answer latches",
          maintenance.active() and maintenance.status()["entered_by"] == "API GET /status", maintenance.status())

    # ── an OPEN site closes, screenshot first ─────────────────────────────────────────────────
    order = []

    class FakePage:
        url = "https://www.pinnacle.bet/en/tennis/matchups/"

        def is_closed(self):
            return False

        async def screenshot(self, path, full_page=False):
            order.append("screenshot")
            Path(path).write_bytes(b"\x89PNG fake")

        async def title(self):
            return "Pinnacle"

        async def evaluate(self, js):
            return "API is currently undergoing maintenance"

    class FakeBrowser:
        async def start(self):
            order.append("start")

        async def stop(self):
            order.append("stop")

        def open_pages(self):
            return [FakePage()]

    tmp5 = tempfile.mkdtemp(prefix="maint_authed_")
    reset(tmp5)

    async def scenario():
        lc = PinnacleLifecycle(FakeBrowser(), [33])
        lc._windows = [(datetime(2026, 12, 14, 10, 39), datetime(2026, 12, 14, 12, 48), 0)]
        await lc.tick(now=datetime(2026, 12, 14, 12, 0))      # inside -> open
        maintenance.on_enter(lambda: lc.maintenance_close())
        ad = adapter(Resp(503, PIN))
        await ad._league_pass(leagues, ad._refresh_league, "session-keepalive", stop_on_giveup=True)
        await lc.tick(now=datetime(2026, 12, 14, 12, 13))     # the maintenance close
        return lc

    lc = asyncio.run(scenario())
    check("the keepalive's declared maintenance closes an OPEN site",
          not lc._open and lc._override == "maintenance", (lc._open, lc._override))
    check("...screenshot taken BEFORE the browser stops", order == ["start", "screenshot", "stop"], order)
    check("...and the response is on file beside it",
          len(list(Path(tmp5).glob("*_http503.txt"))) == 1 and len(list(Path(tmp5).glob("*_tab0.png"))) == 1,
          [p.name for p in Path(tmp5).iterdir()])
    maintenance._since = None

    print(f"\n{PASS} passed, {FAIL} failed")
    return 1 if FAIL else 0


if __name__ == "__main__":
    raise SystemExit(main())
