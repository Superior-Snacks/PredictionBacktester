"""Score the PRE-REGISTERED Kalshi esports forward test (rules: es_forward_test.json, registered 2026-12-17).

The question: do esports signals with real size behind them still have an edge 5 minutes later? Esports is shadow-only,
so nothing was bought: each side is scored at its first deep signal - where a bot trading esports would have bought -
on section 11's cushion, the quoted edge plus Pinnacle's own move by T+300.

One difference from the basketball test: a side whose market Pinnacle had SUSPENDED at the 5-minute mark is not left
out, it is read at Pinnacle's next open price. Esports markets suspend at every big play, and leaving those sides out
made the older data look a cent better than it was.

Only sides that first signal AFTER registration count, and every threshold comes from the JSON, whose SHA-256 is
printed so a later edit to the rules shows. The verdict uses exactly the first N readings in entry order, so running
this every day cannot move it. Read-only: nothing here trades.

    python es_forward_test.py
    python es_forward_test.py --line                  # one summary line
    python es_forward_test.py --rules <copy.json>     # replay with a scratch copy (logic checks only)
"""
from __future__ import annotations

import bisect
import csv
import datetime as dt
import glob
import hashlib
import json
import math
import os
import statistics
import sys
from collections import Counter, defaultdict

HERE = os.path.dirname(os.path.abspath(__file__))
RULES = os.path.join(HERE, "es_forward_test.json")
TITLES = {"KXCS2GAME": "CS2", "KXDOTA2GAME": "Dota 2", "KXLOLGAME": "LoL", "KXVALORANTGAME": "Valorant"}
csv.field_size_limit(10 ** 9)


def num(r, k):
    try:
        return float(r.get(k) or "nan")
    except ValueError:
        return float("nan")


def when(s):
    return dt.datetime.fromisoformat(s[:26].rstrip("Z"))


def mean_se(v):
    if len(v) < 2:
        return (v[0] if v else float("nan")), float("nan")
    return sum(v) / len(v), statistics.stdev(v) / math.sqrt(len(v))


def fmt(v):
    m, se = mean_se(v)
    return "n/a" if m != m else (f"{m:+.2f}c (n=1)" if se != se else f"{m:+.2f}c +/-{se:.2f} (n={len(v)})")


def settlements():
    """ticker -> 'yes' / 'no' for markets Kalshi has decided (last record wins, as in the report)."""
    out = {}
    path = os.path.join(HERE, "ev_settlements.jsonl")
    if not os.path.exists(path):
        return out
    for line in open(path, encoding="utf-8"):
        try:
            r = json.loads(line)
        except ValueError:
            continue
        ok = r.get("status") in ("finalized", "determined") and r.get("result") in ("yes", "no")
        out[r["ticker"]] = r["result"] if ok else None
    return out


def main() -> int:
    for stream in (sys.stdout, sys.stderr):
        try:
            stream.reconfigure(encoding="utf-8", errors="replace")
        except Exception:
            pass
    path = RULES
    if "--rules" in sys.argv:                          # a scratch copy, to replay old data; never the registered file
        path = sys.argv[sys.argv.index("--rules") + 1]
    raw = open(path, "rb").read()
    rules = json.loads(raw)
    sha = hashlib.sha256(raw).hexdigest()[:12]
    start = rules["registered_at"].replace("Z", "")
    pop, rd, dec = rules["population"], rules["reading"], rules["decision"]
    series = set(pop["series"])
    t0 = dt.datetime.fromisoformat(start)
    now = dt.datetime.now(dt.timezone.utc).replace(tzinfo=None)

    # from the day BEFORE registration: a side that had already signalled by then is recognised and left out
    first_day = t0.date() - dt.timedelta(days=1)
    days = [(first_day + dt.timedelta(days=i)).strftime("%Y%m%d") for i in range((now.date() - first_day).days + 1)]

    def rows(kind):
        for d in days:
            for f in sorted(glob.glob(os.path.join(HERE, f"{kind}_{d}*.csv"))):
                for r in csv.DictReader(open(f, encoding="utf-8", newline="")):
                    if r["Ticker"].split("-")[0] in series:
                        yield r

    signals = defaultdict(list)                        # (ticker, side) -> in-play SIGNAL rows inside the price window
    prices = defaultdict(list)                         # ticker -> (time, Pinnacle's P(yes)), every open reading we logged
    fu = defaultdict(dict)                             # (ticker, side, entry second) -> {age: follow-up row}
    for kind in ("EvShadowTelemetry", "EvShadowOracleSnap"):
        for r in rows(kind):
            if r.get("InPlay") not in ("1", "True", "true"):
                continue
            p = num(r, "PTrueUsed")
            if p == p:
                prices[r["Ticker"]].append((r["Timestamp"], p if r["Side"] == "YES" else 1 - p))
            if r.get("Decision") == pop["decision"] and pop["ask_min"] <= num(r, "KalshiRestAsk") <= pop["ask_max"]:
                signals[(r["Ticker"], r["Side"])].append(r)
    for r in rows("EvShadowFollowUp"):
        if r.get("Decision") == "SIGNAL":
            # the follow-up stamps its entry a few microseconds off the telemetry row: match to the second
            fu[(r["Ticker"], r["Side"], r["EntryUtc"][:19])][round(num(r, "AgeSec"))] = r
    for v in prices.values():
        v.sort()

    def price_after(s, at_sec):
        """Pinnacle's price for our side at_sec after the signal -> (price, how). how: 'on time', 're-opened',
        'waiting' (the window for a next price is still running) or 'never'."""
        rs = fu.get((s["Ticker"], s["Side"], s["Timestamp"][:19]), {})
        near = [a for a in rs if abs(a - at_sec) <= rd["tolerance_sec"]]
        if near:
            b = rs[min(near, key=lambda a: abs(a - at_sec))]
            if b.get("PinState") == "open" and num(b, "NowPTrue") == num(b, "NowPTrue"):
                return num(b, "NowPTrue"), "on time"
        t = when(s["Timestamp"])
        lo, hi = t + dt.timedelta(seconds=at_sec), t + dt.timedelta(seconds=at_sec + rd["next_open_max_sec"])
        if now < lo + dt.timedelta(seconds=rd["tolerance_sec"]):
            return None, "waiting"
        v = prices[s["Ticker"]]
        i = bisect.bisect_left(v, (lo.isoformat(),))
        if i < len(v) and when(v[i][0]) <= hi:
            return (v[i][1] if s["Side"] == "YES" else 1 - v[i][1]), "re-opened"
        return None, ("waiting" if now < hi else "never")

    def score(min_contracts, at_sec):
        """One entry per side, its first signal with at least min_contracts at our limit, in entry order."""
        out = []
        for v in signals.values():
            s = next((r for r in sorted(v, key=lambda r: r["Timestamp"])
                      if num(r, "WsDepthToLimit") >= min_contracts), None)
            if s is None or s["Timestamp"][:19] < start:
                continue
            p, how = price_after(s, at_sec)
            p0, ev = num(s, "PTrueUsed"), 100 * num(s, "Ev")
            x = dict(at=s["Timestamp"], ticker=s["Ticker"], side=s["Side"], p0=p0, ev=ev, how=how)
            if p is not None:
                x.update(drift=100 * (p - p0), cushion=ev + 100 * (p - p0))
            out.append(x)
        return sorted(out, key=lambda x: x["at"])

    cents = lambda xs: [x["cushion"] for x in xs if "cushion" in x]
    sides = score(pop["deep_min_contracts"], rd["at_sec"])
    obs = [x for x in sides if "cushion" in x]
    n = len(obs)
    # Entry order is final only up to the first side still waiting for its price: no look is taken past that point.
    wait = next((x["at"] for x in sides if x["how"] == "waiting"), None)
    ready = obs if wait is None else [x for x in obs if x["at"] < wait]
    first_n, ext_n = dec["first_n"], dec["extend_to_n"]

    verdict, m2 = "", None
    if len(ready) >= first_n:
        m1 = mean_se(cents(ready[:first_n]))[0]
        if m1 >= dec["go_if_mean_at_or_above"]:
            verdict = "GO"
        elif m1 <= dec["no_go_if_mean_at_or_below"]:
            verdict = "NO-GO"
        elif len(ready) < ext_n:
            verdict = f"INCONCLUSIVE at {first_n} - extended to {ext_n} readings ({n} so far)"
        else:
            m2 = mean_se(cents(ready[:ext_n]))[0]
            verdict = "GO" if m2 >= dec["go_at_extension_if_mean_at_or_above"] else "NO-GO"

    if "--line" in sys.argv:
        head = f"VERDICT: {verdict}" if verdict else f"{n}/{first_n} readings"
        print(f"esports test: {head} | cushion so far {fmt(cents(obs))}" if n >= 2 else f"esports test: {head} | too few readings yet")
        return 0

    how = Counter(x["how"] for x in sides)
    print(f"KALSHI ESPORTS FORWARD TEST - first signal per side with {pop['deep_min_contracts']}+ contracts at our price   "
          f"registered {rules['registered_at']}   rules sha256 {sha}")
    print(f"   sides since registration: {len(sides)}; 5-minute readings: {n} ({how['on time']} on time, {how['re-opened']} at Pinnacle's "
          f"next price after a suspension); never priced again: {how['never']}; waiting: {how['waiting']}")

    def block(sample, label):
        print(f"   {label}")
        print(f"      cushion   {fmt(cents(sample))}   (bought {mean_se([x['ev'] for x in sample])[0]:+.2f}c, "
              f"Pinnacle drift by 5 min {mean_se([x['drift'] for x in sample])[0]:+.2f}c)")

    if len(ready) < first_n:
        rate = n / max(1e-9, (now - t0).total_seconds() / 86400)
        eta = (t0 + dt.timedelta(days=first_n / rate)).strftime("%a %b %d") if rate > 0 else "unknown"
        print(f"   progress: {n} / {first_n} readings for the first look, ~{max(rate, 0):.1f}/day -> around {eta}")
        if n >= 3:
            block(obs, "INTERIM (not a verdict - the rules decide only at the decision point):")
    else:
        block(ready[:first_n], f"DECISION POINT - the first {first_n} readings "
                               f"(GO >= {dec['go_if_mean_at_or_above']:+.1f}c, NO-GO <= {dec['no_go_if_mean_at_or_below']:+.1f}c):")
        if m2 is not None:
            block(ready[:ext_n], f"SECOND DECISION POINT - the first {ext_n} readings "
                                 f"(GO >= {dec['go_at_extension_if_mean_at_or_above']:+.1f}c):")
    if verdict:
        print(f"   VERDICT: {verdict}")
    if not sides:
        return 0

    # BY WEEK - display only; one week is noise, read the running total
    by_week = defaultdict(list)
    for x in obs:
        d = when(x["at"]).date()
        by_week[d - dt.timedelta(days=d.weekday())].append(x)
    if by_week:
        print("   BY WEEK (display only):")
        run = []
        for w in sorted(by_week):
            run += by_week[w]
            print(f"      from {w:%m-%d}   cushion {fmt(cents(by_week[w])):<24} running {fmt(cents(run))}")

    # supporting only - none of these decides anything
    print("   supporting, by game: " + "; ".join(f"{TITLES.get(s, s)} {fmt(cents([x for x in obs if x['ticker'].startswith(s + '-')]))}"
                                                 for s in pop["series"]))
    print(f"   supporting: on-time readings only {fmt(cents([x for x in obs if x['how'] == 'on time']))}; "
          f"at 2 minutes {fmt(cents(score(pop['deep_min_contracts'], 120)))}; "
          f"first signal of any size {fmt(cents(score(float('-inf'), rd['at_sec'])))}")
    res = settlements()
    st = [(x, 1.0 if (res[x["ticker"]] == "yes") == (x["side"] == "YES") else 0.0) for x in sides if res.get(x["ticker"])]
    if st:
        print(f"   supporting: settled {len(st)} of the {len(sides)} sides - won {sum(w for _, w in st):.0f} vs "
              f"{sum(x['p0'] for x, _ in st):.1f} at entry P_true; realised {fmt([100 * (w - x['p0']) + x['ev'] for x, w in st])} per contract")
    print(f"   Rules: {os.path.basename(path)}. Read-only; nothing here trades.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
