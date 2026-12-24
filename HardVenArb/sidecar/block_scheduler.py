"""Re-author the day's work windows on a cadence, so the plan follows the slate instead of a fixed clock.

WHY THIS EXISTS
---------------
`PINNACLE_PIN_HOURS` is a STATIC spec: `pinned_windows()` re-emits the same clock times for every future
day. With the density planner suppressed (`PINNACLE_MIN_GAMES` high) those pins become the ONLY windows, so
without something re-authoring them the bot runs yesterday's shape against today's slate forever.

Measured 2026-08-25 against tomorrow's board: today's pins scored 115/149 (77%) in 10.0h open, while
re-optimising scored 119/149 (80%) in **7.5h**. The coverage gain is small; the 2.5h of open time saved is
not, because every open hour is session-age, login risk and exposure spent for nothing.

WHY A STARTUP RUN MATTERS AS MUCH AS THE SCHEDULED ONES
-------------------------------------------------------
Everything is planned forward from `now`, so a sidecar started at 16:00 authors only the blocks still to
come. That is what makes a restart free: there is no day-plan to lose, and no need to reason about which
blocks "already happened". Restarting for a system update mid-afternoon simply produces an afternoon plan.

WHY THE MIDDAY RUN FREEZES WHAT ALREADY OPENED
-----------------------------------------------
Re-optimising the whole day at noon could move a block that is currently OPEN, which would close the browser
mid-session and burn a login for nothing. So blocks whose open time has passed are carried through
untouched, and only the later ones are re-authored — which is also the point of the midday pass: Pinnacle
lists late (measured: min 4.3h lead, median 16.3h), so by noon the afternoon and evening are fully published
in a way they were not at 06:00.

PAST MIDNIGHT (2026-11-09)
--------------------------
A LATEST at or before EARLIEST ("06:00" .. "02:00") makes the plan a SERVICE DAY that ends the next morning,
for the evening hours that pay best (20-23 local paid ~3x the morning per match, see build_blocks). Minutes
are then counted from the service day's midnight, so 01:45 is minute 1545, and the pins are written as clock
times ("20:45-01:45"), which the lifecycle reads as crossing midnight.
Between midnight and LATEST we are still in YESTERDAY's service day. A pass then (a restart, or a configured
hour) must freeze the block that is running: judged on today's clock, 20:45 has "not opened yet", and the
re-plan would close the browser mid-session.

KALSHI'S WEEKLY HALT (2026-11-19)
---------------------------------
Thursdays 03:00-05:00 New York (08:00-10:00 UTC in US winter) Kalshi does not trade, so a window open then buys
nothing: 11-19's plan opened 07:39-12:40 and spent two hours of it in the halt. Those minutes are worth zero to the
in-play objective (build_blocks.kalshi_dead_minutes), so the same budget lands on the next-best hours. A block that
already opened is frozen as always. PINNACLE_BLOCK_SKIP_KALSHI_MAINT=0 values the halt like any other hour.
STUBS (2026-12-24): in a block the halt cuts into, each stretch of trading must last PINNACLE_BLOCK_MIN_TRADE_MIN
(default 30) minutes, or the planner does not open it - 12-24's 09:15-10:15 traded 13 minutes for a full login and
radar run (see build_blocks.is_halt_stub). When the rule changes a plan, the pass logs the block it did not open.

ALL NIGHT (2026-12-22)
----------------------
EARLIEST == LATEST ("04:00" .. "04:00") is a 24-hour service day: the planner may use any hour, and the only fixed
break is the day's turn at 04:00. Three things make that work, and none of them changes a plan that ends hours
before the next one starts (06:00 .. 03:30, the live config):
  * THE TURN KEEPS ITS GAP. Inside a day the optimiser spaces blocks `min_gap` apart, but it cannot see YESTERDAY's
    last block - by the morning pass that block is history and no longer frozen. Every pin also ran yesterday, 1440
    minutes earlier on today's scale, so today's first block now opens at least `min_gap` after yesterday's
    occurrence of any pin closed. With a 03:30 close and a 06:00 EARLIEST it can never bind.
  * A PASS AT THE START OF THE DAY. A pin repeats daily, so with no pass between EARLIEST and the first block,
    that block is yesterday's choice copied forward and never re-optimised (each later pass freezes it). An
    overnight plan therefore always re-authors at EARLIEST; 06:00 was already in the configured hours.
  * DAY LABELS FOR THE BOT. The EV bot's end-of-day report used to find the day's end by the long overnight gap,
    which an all-night plan does not have. /debug/schedule now tags every window with the service day it belongs
    to (label_days), so "the last window of a day" is read off the plan instead of guessed from the clock.
"""
from __future__ import annotations
import asyncio, datetime as dt, os

# Each re-author sleeps this much past its clock time. The sleep runs on the monotonic clock and the pass reads the
# wall clock, so a wake a fraction of a second EARLY at 06:00 read as 05:59 - still yesterday's service day on an
# overnight plan - and that pass re-authored nothing.
_WAKE_MARGIN_SEC = 5.0

import build_blocks as bb
import schedule as sched


def _hours_from_env(spec: str) -> list[int]:
    out = []
    for part in (spec or "").split(","):
        part = part.strip()
        if not part:
            continue
        try:
            h = int(part.split(":")[0])
        except ValueError:
            continue
        if 0 <= h <= 23:
            out.append(h)
    return sorted(set(out))


class BlockScheduler:
    """Authors `lifecycle` pins from the live slate at startup and at each configured local hour."""

    def __init__(self, lifecycle, sport_ids, pairs_path: str,
                 hours: str = "06,12", budget_h: float = 10.0, min_gap: int = 50,
                 jitter: int = 7, earliest: str = "06:00", latest: str = "23:00",
                 horizon_h: int = 30, initial_delay: float = 20.0, paired_only: bool = True,
                 objective: str = "starts", curve_path: str | None = None, weights_path: str | None = None,
                 skip_kalshi_maint: bool = True, min_trade_min: int = 30):
        self._lc = lifecycle
        self._skip_kalshi = bool(skip_kalshi_maint)          # Kalshi's Thursday halt is worth zero (in-play objective)
        self._min_trade = max(int(min_trade_min or 0), 0)    # ...and a block it cuts into keeps this many minutes
        # "starts" (the original) or "inplay" (expected live minutes - see build_blocks). The curve is re-read
        # on every pass, so rebuilding live_curve.json takes effect at the next re-author without a restart.
        self._objective = "inplay" if (objective or "").strip().lower() == "inplay" else "starts"
        self._curve_path = curve_path
        # PINNACLE_BLOCK_WEIGHTS: hour_value.json (in-play objective only), re-read every pass like the curve.
        # A relative name lives beside the scheduler. Unset = unweighted, exactly as before.
        w = (weights_path or "").strip()
        self._weights_path = (w if os.path.isabs(w) else os.path.join(os.path.dirname(os.path.abspath(bb.__file__)), w)) if w else None
        self._sport_ids = list(sport_ids)
        self._pairs = pairs_path
        self._hours = _hours_from_env(hours) or [6, 12]
        self._budget_h = budget_h
        self._min_gap = min_gap
        self._jitter = jitter
        self._earliest = earliest
        self._latest = latest
        # Re-author times as minutes of the day: the configured hours, plus EARLIEST itself on an overnight plan
        # (see ALL NIGHT above). 06:00 on the 06:00 .. 03:30 plan is already one of the hours.
        self._passes = sorted({h * 60 for h in self._hours} | ({bb.hm(earliest)} if self.overnight else set()))
        self._horizon = horizon_h
        self._initial_delay = initial_delay
        self._paired_only = paired_only
        self.last_spec = ""
        self.last_run = None
        self.last_error = ""

    # -- the service day ------------------------------------------------------------------------------
    @property
    def overnight(self) -> bool:
        """LATEST at or before EARLIEST: the service day runs past midnight (a 24-hour one when they are equal)."""
        return bb.hm(self._latest) <= bb.hm(self._earliest)

    def day_of(self, local: dt.datetime) -> dt.date:
        """The service day a naive LOCAL time belongs to. Between midnight and an overnight LATEST that is
        yesterday's - the same rule service_day() plans by."""
        return self.service_day(local)[0].date()

    def label_days(self, status: dict) -> dict:
        """Tag every window of a lifecycle status (GET /debug/schedule) with the service day it belongs to, as
        "day": "YYYY-MM-DD", and the clock time the day turns over as "day_turns_at". The EV bot posts its
        end-of-day report after the last window of a day, and these labels are how it tells which one that is.

        A window is dated by its MIDPOINT: the jitter moves each edge up to PINNACLE_JITTER_MIN, so an edge can sit
        a few minutes across the turn (a first block authored at EARLIEST opens up to 7 minutes before it), while a
        block is at least an hour long and its middle never comes near the turn."""
        for w in status.get("windows_detail") or []:
            try:
                o = dt.datetime.fromisoformat(str(w["open"]).rstrip("Z"))
                c = dt.datetime.fromisoformat(str(w["close"]).rstrip("Z"))
            except (KeyError, TypeError, ValueError):
                continue
            w["day"] = self.day_of(bb.local_naive(o + (c - o) / 2)).isoformat()
        status["day_turns_at"] = self._latest if self.overnight else "00:00"
        return status

    def service_day(self, now: dt.datetime) -> tuple[dt.datetime, int, int, int]:
        """(midnight, now, earliest, latest): the plan's local midnight and three times as minutes from it.
        Without an overnight LATEST this is just today. With one, an hour between midnight and LATEST still
        belongs to YESTERDAY's plan, so its midnight is yesterday's and `now` reads past 1440."""
        e, l = bb.hm(self._earliest), bb.hm(self._latest)
        latest = l + 1440 if l <= e else l
        clock = now.hour * 60 + now.minute
        midnight = now.replace(hour=0, minute=0, second=0, microsecond=0)
        if latest > 1440 and clock < e and clock + 1440 < latest:
            return midnight - dt.timedelta(days=1), clock + 1440, e, latest
        return midnight, clock, e, latest

    def pin_minutes(self, spec: str) -> tuple[int, int]:
        """A live pin ('20:45-01:45') as (open, close) minutes on the service-day scale."""
        e, l = bb.hm(self._earliest), bb.hm(self._latest)
        o, c = (bb.hm(x) for x in str(spec).split("-"))
        if l <= e:                                # overnight plan: a clock time before EARLIEST is after midnight
            o, c = (x + 1440 if x < e else x for x in (o, c))
        if c <= o:                                # a pin that crosses midnight on its own
            c += 1440
        return o, c

    # -- one pass ------------------------------------------------------------------------------------
    def _author(self, why: str, now: dt.datetime | None = None) -> str | None:
        """Compute the block spec for the REST of the service day. Returns None when there is nothing worth
        opening."""
        curve = bb.load_curve(self._curve_path) if self._objective == "inplay" else None
        if self._objective == "inplay" and curve is None:
            print(f"[BLOCKS] {why}: PINNACLE_BLOCK_OBJECTIVE=inplay but no usable live_curve.json - "
                  "scoring by STARTS this pass. Run sidecar/live_curve.py.")
        weights = bb.load_weights(self._weights_path) if (curve and self._weights_path) else None
        if curve and self._weights_path and weights is None:
            print(f"[BLOCKS] {why}: PINNACLE_BLOCK_WEIGHTS set but {self._weights_path} is missing or unusable - "
                  "scoring UNWEIGHTED this pass. Run sidecar/hour_value.py.")
        now = now or dt.datetime.now()
        midnight, now_min, e_min, latest_min = self.service_day(now)
        starts = bb.load_starts(self._sport_ids, self._horizon, self._pairs, self._paired_only,
                                back_hours=6 if curve else 0,
                                window=(midnight, midnight + dt.timedelta(minutes=max(latest_min, 1440))))
        if not starts:
            print(f"[BLOCKS] {why}: no {'paired ' if self._paired_only else ''}games on today's board - "
                  "leaving the current pins alone.")
            return None
        times = sorted(int((bb.local_naive(g[0]) - midnight).total_seconds() // 60) for g in starts)

        # FREEZE ANYTHING ALREADY OPEN. Read the live pins rather than a remembered copy: this scheduler is
        # not the only thing that can set them (Discord /pin, a manual POST), and moving a running block
        # would close the browser mid-session.
        frozen, earliest = [], max(e_min, now_min)
        carried = None                            # latest close of YESTERDAY's run of a pin, on today's scale
        for spec in (self._lc.status().get("pins") or []):
            try:
                o, c = self.pin_minutes(str(spec))
            except Exception:
                continue
            if o <= now_min:                      # already opened (or already finished) this service day
                frozen.append(bb.Block(o, c))
            elif c - 1440 + self._min_gap > earliest:
                # THE TURN KEEPS ITS GAP (see ALL NIGHT): the pin also ran yesterday, 1440 minutes earlier on this
                # scale, and today's first block must not open on the heels of that run's close.
                carried = c - 1440 if carried is None else max(carried, c - 1440)
        if frozen:
            earliest = max(earliest, max(b.close_min for b in frozen) + self._min_gap)
        if carried is not None:
            earliest = max(earliest, carried + self._min_gap)

        spent = sum(b.close_min - b.open_min for b in frozen)
        budget = max(int(self._budget_h * 60) - spent, 0)
        dead = bb.kalshi_dead_minutes(midnight, latest_min) if (curve and self._skip_kalshi) else []
        if dead:
            print(f"[BLOCKS] {why}: Kalshi's weekly maintenance {', '.join(str(bb.Block(a, b)) for a, b in dead)} "
                  "counts as zero (no trading) - its hours go elsewhere")
        plan = lambda min_trade: bb.optimise(starts, budget, self._min_gap, self._jitter,
                                             earliest, latest_min, now_min,
                                             objective="inplay" if curve else "starts", curve=curve,
                                             weights=weights, times=times, dead=dead, min_trade_min=min_trade)
        blocks = plan(self._min_trade)
        if dead and self._min_trade:
            # SAY WHAT THE STUB RULE CHANGED. Only a Thursday plan can differ, and the extra DP run is milliseconds.
            stubs = bb.halt_stubs(plan(0), self._jitter, dead, self._min_trade)
            if stubs:
                print(f"[BLOCKS] {why}: not opening "
                      + ", ".join(f"{b} (a {t}-min stretch of trading)" for b, t in stubs)
                      + f" - the halt leaves under {self._min_trade} min; re-planned without it")
        allb = sorted(frozen + blocks)
        if not allb:
            print(f"[BLOCKS] {why}: nothing worth opening for the rest of today - pins unchanged.")
            return None
        cov = sum(1 for t in times
                  if any(b.open_min + self._jitter <= t < b.close_min - self._jitter for b in allb))
        total = sum(b.close_min - b.open_min for b in allb)
        spec = ",".join(str(b) for b in allb)
        print(f"[BLOCKS] {why}: {spec}")
        print(f"[BLOCKS] {why}: {len(allb)} block(s) ({len(frozen)} frozen), {total/60:.2f}h, "
              f"covering {cov}/{len(times)} start(s) ({100*cov/max(len(times),1):.0f}%)")
        if curve:
            got = bb.expected_live(times, allb, curve, self._jitter)
            full = bb.expected_live(times, [bb.Block(0, 2880)], curve)
            print(f"[BLOCKS] {why}: in-play objective - {got/60:.1f} of {full/60:.1f} expected live "
                  f"match-hours covered ({100*got/max(full, 1e-9):.0f}%)")
        if weights:
            got = bb.expected_live(times, allb, curve, self._jitter, weights=weights, dead=dead)
            full = bb.expected_live(times, [bb.Block(0, 2880)], curve, weights=weights, dead=dead)
            print(f"[BLOCKS] {why}: value-weighted - {got/60:.1f} of {full/60:.1f} weighted match-hours "
                  f"covered ({100*got/max(full, 1e-9):.0f}%)")
        return spec

    async def _run_once(self, why: str) -> None:
        try:
            spec = await asyncio.to_thread(self._author, why)      # fetch_starts is blocking httpx
        except Exception as ex:
            self.last_error = f"{type(ex).__name__}: {ex}"
            print(f"[BLOCKS] {why} FAILED ({self.last_error}) - pins left exactly as they were.")
            return
        self.last_error = ""
        self.last_run = dt.datetime.now()
        if not spec or spec == self.last_spec:
            if spec:
                print(f"[BLOCKS] {why}: identical to the running plan - not replanning.")
            return
        self.last_spec = spec
        await self._lc.set_pins(spec)                              # replans immediately

    # -- loop ----------------------------------------------------------------------------------------
    def _secs_until_next(self, now: dt.datetime | None = None) -> tuple[float, int]:
        """(seconds to wait, minute of the day) for the next re-author time."""
        now = now or dt.datetime.now()
        for m in self._passes:
            t = now.replace(hour=m // 60, minute=m % 60, second=0, microsecond=0)
            if t > now:
                return (t - now).total_seconds(), m
        m = self._passes[0]
        t = (now + dt.timedelta(days=1)).replace(hour=m // 60, minute=m % 60, second=0, microsecond=0)
        return (t - now).total_seconds(), m

    async def run(self) -> None:
        try:
            await asyncio.sleep(self._initial_delay)   # let the HTTP server and the first plan come up
            await self._run_once("startup")
            while True:
                secs, m = self._secs_until_next()
                at = f"{m // 60:02d}:{m % 60:02d}"
                print(f"[BLOCKS] next re-author at {at} local (in {secs/3600:.1f}h).")
                await asyncio.sleep(secs + _WAKE_MARGIN_SEC)
                await self._run_once(at)
        except asyncio.CancelledError:
            pass

    def status(self) -> dict:
        return {"hours": self._hours, "budget_h": self._budget_h, "jitter": self._jitter,
                "passes": [f"{m // 60:02d}:{m % 60:02d}" for m in self._passes],
                "objective": self._objective, "window": f"{self._earliest}-{self._latest}",
                "skip_kalshi_maint": self._skip_kalshi, "min_trade_min": self._min_trade,
                "weights": os.path.basename(self._weights_path) if self._weights_path else None,
                "last_spec": self.last_spec, "last_error": self.last_error,
                "last_run": self.last_run.isoformat() if self.last_run else None}
