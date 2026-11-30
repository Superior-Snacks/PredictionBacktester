"""FEED DEAD evidence + the all-clear (pinnacle_adapter, 2026-11-30). No venue, no network.

On 2026-11-29 the odds feed was silent 22:37-00:01 UTC. Discord got three "Pinnacle feed silent" lines, no picture
(the screenshot was wired to maintenance closes only) and nothing when the feed came back. Checked here:

  1. FEED DEAD captures every open tab (png + url / title / visible text + the feed counters) into shots/feed/,
     and Discord gets the outage's FIRST picture only.
  2. At most FEED_SHOTS_MAX captures per outage; a new outage starts the count again.
  3. The first frame after a FEED DEAD posts ONE "feed back" line with the outage's length - from paho's thread
     too (send_bg off the event loop drops the message; _notify_threadsafe hops onto the loop).
  4. ...also when a window open reset the silence state in between; an outage that ran into a scheduled close
     says so instead of a length; no FEED DEAD -> a frame posts nothing.
  5. maintenance.capture_pages keeps its old defaults (folder SHOTS, the maintenance caption).

    python test_feed_dead_capture.py        # exit 0 = all pass
"""
from __future__ import annotations
import asyncio
import os
import sys
import tempfile
import threading
import time
import types
from pathlib import Path

os.environ.setdefault("PINNACLE_ODDS_MODE", "ws")
os.environ.setdefault("PINNACLE_DEDICATED_WS", "1")
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import maintenance  # noqa: E402
import pinnacle_adapter  # noqa: E402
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


class FakePage:
    url = "https://www.pinnacle.bet/en/tennis/matchups/"

    def __init__(self):
        self.shots = 0

    def is_closed(self):
        return False

    async def screenshot(self, path, full_page=False):
        self.shots += 1
        Path(path).write_bytes(b"\x89PNG fake")

    async def title(self):
        return "Tennis Betting Odds | Pinnacle"

    async def evaluate(self, js):
        return "Tennis\nNo live events right now"


class FakeBrowser:
    def __init__(self):
        self.page = FakePage()

    def open_pages(self):
        return [self.page]

    def page_ws_summary(self):
        return "page-WS: 3 frame(s) in 120s, last 31s ago, 212010 this run"


class FileNotifier:                 # maintenance._notify: the screenshot goes through it
    enabled = True

    def __init__(self):
        self.files = []

    async def send_file(self, message, path):
        self.files.append((message, path))
        return True

    def send_bg(self, message):
        pass


class LineNotifier:                 # the lifecycle's notifier: _notify_bg posts through it
    enabled = True

    def __init__(self):
        self.msgs, self.threads = [], []

    def send_bg(self, message):
        self.msgs.append(message)
        self.threads.append(threading.get_ident())


class FakeClient:
    def disconnect(self):
        pass

    def loop_stop(self):
        pass


class FakeMsg:
    topic = "matchups/reg/lg/1/live/ld"
    payload = b"{}"


async def _no_resume(delay):        # the backoff's retry: not under test here, and must not sleep 15 min
    return None


def make() -> PinnacleAdapter:
    a = PinnacleAdapter()
    a._browser = FakeBrowser()
    a._lifecycle = types.SimpleNamespace(_notify=LineNotifier())
    a._client = FakeClient()
    a._connected = True
    a._loop = asyncio.get_running_loop()
    a._silence_resume = _no_resume
    a._ws_live_msgs, a._ws_pre_msgs = 288596, 463575
    return a


def dead(a: PinnacleAdapter, quiet: float = 420.0) -> None:
    """Declare the feed dead the way the watchdog does (it is a no-op while already given up)."""
    a._ws_gave_up = False
    a._enter_silence_backoff(quiet, "SUBACKs 132 granted / 0 refused / 0 unanswered; page-WS: 3 frame(s) in 120s")


async def settle(a: PinnacleAdapter) -> None:
    if a._feed_capture_task is not None:
        await a._feed_capture_task
    await asyncio.sleep(0.02)       # anything call_soon_threadsafe queued


async def scenario() -> None:
    print("[1] FEED DEAD -> a capture of the tab, the first one to Discord")
    tmp = Path(tempfile.mkdtemp(prefix="feed_dead_"))
    pinnacle_adapter.FEED_SHOTS = tmp
    fn = FileNotifier()
    maintenance._notify = fn
    a = make()
    dead(a)
    await settle(a)
    pngs, txts = sorted(tmp.glob("*_tab0*.png")), sorted(tmp.glob("*_tab0*.txt"))
    check("one screenshot and one text file in shots/feed", len(pngs) == 1 and len(txts) == 1, [p.name for p in tmp.iterdir()])
    body = txts[0].read_text(encoding="utf-8") if txts else ""
    check("the text has url, title and visible text",
          all(s in body for s in ("url: https://www.pinnacle.bet/en/tennis", "Tennis Betting Odds", "No live events")), body[:300])
    check("...and the feed counters of that moment",
          "FEED DEAD #1 of this outage" in body and "WS msgs live=288596/pre=463575" in body and "SUBACKs 132" in body, body[:300])
    check("Discord got the picture with the feed caption",
          len(fn.files) == 1 and fn.files[0][0].startswith("📡 what the Pinnacle tab showed when the feed went silent")
          and fn.files[0][1] == str(pngs[0]) if pngs else False, fn.files)
    lc = a._lifecycle._notify
    check("the 'feed silent' line itself still goes out", any("Pinnacle feed silent" in m for m in lc.msgs), lc.msgs)
    check("the all-clear is armed", a._feed_dead_alerted is True)

    print("\n[2] the same outage again: kept on disk, not posted; capped at FEED_SHOTS_MAX")
    dead(a)
    await settle(a)
    check("a second capture is kept (its own file, same second)", len(list(tmp.glob("*_tab0*.png"))) == 2,
          [p.name for p in tmp.glob("*.png")])
    check("...and NOT posted (one picture per outage)", len(fn.files) == 1, len(fn.files))
    for _ in range(pinnacle_adapter.FEED_SHOTS_MAX + 3):
        dead(a)
        await settle(a)
    check(f"at most FEED_SHOTS_MAX ({pinnacle_adapter.FEED_SHOTS_MAX}) captures per outage",
          a._browser.page.shots == pinnacle_adapter.FEED_SHOTS_MAX, a._browser.page.shots)

    print("\n[3] the first frame -> ONE 'feed back' line with the outage length, from paho's thread")
    a._last_frame_ts = time.time() - 84 * 60          # the last real frame, 84 min ago (22:37 -> 00:01)
    n0 = len(lc.msgs)
    t = threading.Thread(target=a._on_message, args=(None, None, FakeMsg()))
    t.start()
    t.join()
    await settle(a)
    back = [m for m in lc.msgs[n0:] if "feed back" in m]
    check("one all-clear", len(back) == 1, lc.msgs[n0:])
    check("...with the outage length", bool(back) and "after 84 min without a frame" in back[0], back)
    check("...posted on the event loop's thread, not paho's", lc.threads[-1] == threading.get_ident())
    a._on_message(None, None, FakeMsg())
    await settle(a)
    check("the next frame posts nothing", len([m for m in lc.msgs[n0:] if "feed back" in m]) == 1, lc.msgs[n0:])
    check("a new outage starts the capture count again", a._feed_dead_shots == 0, a._feed_dead_shots)
    shots_before, files_before = a._browser.page.shots, len(fn.files)
    dead(a)
    await settle(a)
    check("...and its first picture goes to Discord again",
          a._browser.page.shots == shots_before + 1 and len(fn.files) == files_before + 1)

    print("\n[4] a window boundary in between; no FEED DEAD -> nothing")
    a._on_session_opening()                           # a window open resets the silence flags...
    check("the window open cleared the silence state",
          not a._silence_suspect and a._silence_cycles == 0 and a._silence_backoff_sec == 0.0)
    n1 = len(lc.msgs)
    a._on_message(None, None, FakeMsg())
    await settle(a)
    check("...the all-clear still goes out", sum("feed back" in m for m in lc.msgs[n1:]) == 1, lc.msgs[n1:])
    dead(a)
    await settle(a)
    a._on_session_closed()                            # the outage runs into a scheduled close
    a._on_session_opening()
    n2 = len(lc.msgs)
    a._on_message(None, None, FakeMsg())
    await settle(a)
    sc = [m for m in lc.msgs[n2:] if "feed back" in m]
    check("an outage that ran into a close says so instead of a length",
          len(sc) == 1 and "ran into the scheduled close" in sc[0] and "min without" not in sc[0], sc)
    b = make()
    b._on_message(None, None, FakeMsg())
    await settle(b)
    check("no FEED DEAD -> a frame posts nothing", not b._lifecycle._notify.msgs, b._lifecycle._notify.msgs)
    c = make()
    c._browser = None                                 # no browser (REST-only mode): the capture is skipped, no raise
    dead(c)
    await settle(c)
    check("no browser -> no capture, no raise, the alert still out",
          any("Pinnacle feed silent" in m for m in c._lifecycle._notify.msgs))

    print("\n[5] the maintenance capture keeps its defaults")
    mt = Path(tempfile.mkdtemp(prefix="maint_def_"))
    maintenance.SHOTS = mt
    fm = FileNotifier()
    maintenance._notify = fm
    got = await maintenance.capture_pages([FakePage()])
    check("default folder = SHOTS", len(got) == 1 and Path(got[0]).parent == mt, got)
    check("default caption = the maintenance one",
          len(fm.files) == 1 and fm.files[0][0].startswith("🛠️ what Pinnacle showed when the maintenance latch fired"), fm.files)
    txt = Path(got[0]).with_suffix(".txt").read_text(encoding="utf-8") if got else ""
    check("no extra line unless given", txt.startswith("url: ") and "\n\nvisible text" in txt, txt[:120])
    got2 = await maintenance.capture_pages([FakePage()], caption=None)
    check("caption=None keeps the files, posts nothing", len(got2) == 1 and len(fm.files) == 1, fm.files)


def main() -> int:
    asyncio.run(scenario())
    print(f"\n{'=' * 58}\n  {PASS} passed, {FAIL} failed\n{'=' * 58}")
    return 1 if FAIL else 0


if __name__ == "__main__":
    sys.exit(main())
