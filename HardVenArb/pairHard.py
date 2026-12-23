#!/usr/bin/env python3
"""
pairHard.py — scaffold cross_pairs.json with the KALSHI side of classic sports-game markets.

Fetches Kalshi open events (public API, no auth/keys needed; same /events?with_nested_markets pattern
as pair_markets_v2.py, minus the auth since market data is public), keeps **classic sports games** —
single, full-match 2-way WINNER markets in real-sport leagues (the moneylines a sportsbook offers) —
and writes cross_pairs.json entries with the Kalshi side filled and the **bookmaker.eu side left blank**
for you to add by hand.

Kalshi's "Sports" category is mostly props/futures/esports (World Cup goalscorers, season win totals,
draft picks, spreads, set/half winners, CS2/Valorant maps). So instead of the whole category, this
allowlists the per-game match-winner series. DEFAULT scope = the ACTIVE sports' moneyline series from the
unified catalog (sidecar/sports.py, honoring HARDVEN_SPORTS) — the same sports the schedule/lifecycle run.
Use --classic for the broad built-in CLASSIC_SERIES set (every sport), or --series / --all to override.

The HardVenArb bot SKIPS any entry whose hardven_yes_token/hardven_no_token is empty (the loader
requires non-empty tokens), so it's safe to run with blanks and fill the bookmaker ids per pair as you
go (see sidecar/README "Recon" for where the bookmaker selection id comes from).

Usage:
  python pairHard.py                      # ACTIVE sports (sports.py / HARDVEN_SPORTS), settling within 10 days
  python pairHard.py --classic            # broad built-in allowlist (every sport)
  python pairHard.py --days 21            # widen the window
  python pairHard.py --series KXMLBGAME   # only these series (prefix match)
  python pairHard.py --all                # every Sports market (no allowlist) — noisy, for exploring

────────────────────────────────────────────────────────────────────────────────────────────────
OUTLINE — a FULLY-FILLED pair (this script fills everything EXCEPT the two hardven_* fields, which you
paste in by hand from bookmaker.eu):

  {
    "kalshi_ticker":     "KXMLBGAME-26JUN16TORCHC-TOR",   # Kalshi binary market; YES = this team wins
    "label":             "Toronto vs Chicago C — Toronto win",
    "event_id":          "KXMLBGAME-26JUN16TORCHC",
    "settlement_date":   "2026-06-16",
    "is_neg_risk":       false,
    "hardven_min_size":  1.0,
    # ── you fill these two (bookmaker.eu selection ids from the odds JSON; see sidecar README) ──
    "hardven_yes_token": "<bookmaker id for the SAME outcome as Kalshi YES, e.g. Toronto moneyline>",
    "hardven_no_token":  "<bookmaker id for the OPPOSITE outcome (= Kalshi NO), e.g. Chicago moneyline>"
  }

Mapping rule: Kalshi YES ↔ hardven_yes_token must be the SAME real-world outcome; hardven_no_token is
the opposite side. The bot backs whichever side makes the cross-venue net < $1.
────────────────────────────────────────────────────────────────────────────────────────────────
"""
import argparse
import datetime as dt
import json
import os
import shutil
import sys
import time
from pathlib import Path


import requests

sys.path.insert(0, str(Path(__file__).parent / "sidecar"))   # share the unified sport catalog with the sidecar
import sports as sports_cfg
from env_util import atomic_write_json

if hasattr(sys.stdout, "reconfigure"):   # Windows console: allow non-ASCII in prints
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")

KALSHI_BASE = "https://api.elections.kalshi.com/trade-api/v2"
HERE = Path(__file__).parent
OUT = HERE / "cross_pairs.json"
DEFAULT_MAX_DAYS_OUT = 10

# Widest yes_bid/yes_ask whose MIDPOINT is still worth believing (probability, not cents). Kalshi sports
# books are bimodal: the median is ~8c wide, but the tail is ~87c — a quote-less market, where the mid is
# an artefact of two unrelated resting orders. Such a mid does not merely fail to validate: it can land
# nearer (1 - book) than book and make the gate SWAP a correct pair, manufacturing exactly the inverted
# pairing it exists to catch. Measured on 602 live active sports markets, 0.15 keeps ~72% of two-sided
# books and cuts in the gap before the garbage cluster (0.20 buys only ~1pp more).
MAX_TRUSTED_SPREAD = float(os.environ.get("HARDVEN_PAIR_MAX_SPREAD", "0.15"))

# Match-WINNER (moneyline) series only — the "…GAME"/"…MATCH"/"…FIGHT" tickers, NOT the sub-markets
# (…SPREAD/…TOTAL/…RFI/…F5/…SETWINNER/…1H/…2H/…BTTS/…EXACTMATCH = totals/spreads/props, future work).
# Exact series_ticker match. Out-of-season ones are harmless (they just produce no games). Discovered
# from the Kalshi public API — far more per-match leagues than the obvious North-American ones. A series
# only PAIRS if bookmaker.eu also lists that league; extras simply stay unmatched.
CLASSIC_SERIES = {
    # Baseball — MLB / Korea KBO / Japan NPB
    "KXMLBGAME", "KXKBOGAME", "KXNPBGAME",
    # Basketball — WNBA/NBA + international club leagues (Spain ACB, Germany BBL, Italy Serie A/B,
    # Turkey BSL, France Elite, NZ NBL, Poland, Venezuela, Vietnam, Puerto Rico BSN, Israel, BIG3, NCAA)
    "KXNBAGAME", "KXWNBAGAME", "KXACBGAME", "KXBBLGAME", "KXBBSERIEAGAME", "KXBBSERIEBGAME",
    "KXBSLGAME", "KXLNBELITEGAME", "KXNZNBLGAME", "KXPLKGAME", "KXSPBGAME", "KXVBAGAME",
    "KXBSNGAME", "KXBIG3GAME", "KXISLGAME", "KXNCAABBGAME",
    # Soccer — World Cup (3-way moneyline; pairs NO-only via three_way vs home/draw/visitor) + club
    # leagues (USL + USL Cup, Spain La Liga 2, Chile, Bolivia). Club soccer is also 3-way (auto-detected
    # from the bookmaker draw price). Sub-markets KXWC{SPREAD,TOTAL,BTTS,1H*,2H*} are future totals/spreads.
    "KXWCGAME", "KXUSLGAME", "KXUSLCUPGAME", "KXLALIGA2GAME", "KXCHLLDPGAME", "KXBOLPDIVGAME",
    # Football — NFL / NCAA (off-season) + Canadian CFL (in-season)
    "KXNFLGAME", "KXNCAAFGAME", "KXCFLGAME",
    # Aussie Rules — AFL
    "KXAFLGAME",
    # Tennis — full match winner (NOT set/exact-match/spread sub-markets)
    "KXATPMATCH", "KXWTAMATCH", "KXITFMATCH", "KXITFWMATCH",
    "KXATPCHALLENGERMATCH", "KXWTACHALLENGERMATCH",
    # Cricket — T20 / Women's T20 / ODI / Test / County Championship
    "KXT20MATCH", "KXWT20MATCH", "KXODIMATCH", "KXTESTMATCH", "KXCOUNTYCHAMPMATCH",
    # Combat sports — boxing / UFC
    "KXBOXING", "KXUFCFIGHT",
}


# ── THE KALSHI READ (2026-12-22) ─────────────────────────────────────────────────────────────────────────────
# This used to page through EVERY open Kalshi event - 81 pages, 316 MB, 16k events, ~1.5 GB in memory (measured
# 2026-12-22) - to keep the ~15 series the active sports use, back to back and with no retry, so ONE refused or
# slow page anywhere in the 81 failed the whole scaffold. From 12-20 18:49 it failed on ~9 runs in 10, and from
# 12-21 12:51 on every run: cross_pairs.json froze for 28 hours, nothing new paired, and the 24 ITF rows of the
# last good run never got their Pinnacle side (tennis: zero evaluations 12-21 and 12-22). The same script PACED at
# one request a second succeeded (83 requests, 118 s), so the script was fine and the read was the fault.
# Kalshi now meters it: a nested-markets /events call reports `x-ratelimit-cost: 100` against
# `x-ratelimit-limit: 600`, so ~6 calls back to back drain the budget - which is about where the scheduled runs died
# (seconds in, ~70 MB used, on 12-22 16:31). At one call a second nothing was refused (98 calls measured).
# Now: ask Kalshi for just the series we keep (/events?series_ticker=, one ~100 KB page each, ~17 calls), one a
# second, and retry what is plausibly transient. --all / --series PREFIXES still need the full listing and get the
# same pacing and retries.
KALSHI_PAUSE_SEC = float(os.environ.get("HARDVEN_PAIR_KALSHI_PAUSE_SEC", "1.0"))   # between Kalshi requests
KALSHI_RETRY_WAITS = (2.0, 5.0, 15.0)            # seconds before retry 1, 2, 3 (a Retry-After header wins if longer)


def _kalshi_get(path: str, params: dict) -> dict:
    """One public Kalshi GET, as parsed JSON. Retries a 429, a 5xx and a network error/timeout up to
    len(KALSHI_RETRY_WAITS) times; any other 4xx is a real refusal and raises at once. Raises when the retries
    run out - the scaffold must fail WHOLE rather than write a file missing a series (the merge would then drop
    every row of that series, live pairs included, until the next good run)."""
    url = f"{KALSHI_BASE}{path}"
    for attempt in range(len(KALSHI_RETRY_WAITS) + 1):
        wait = KALSHI_RETRY_WAITS[attempt] if attempt < len(KALSHI_RETRY_WAITS) else None
        try:
            r = requests.get(url, params=params, timeout=30)
        except requests.RequestException as ex:
            if wait is None:
                raise
            why = type(ex).__name__
        else:
            if r.status_code == 429 or r.status_code >= 500:
                if wait is None:
                    r.raise_for_status()
                why = f"HTTP {r.status_code}"
                try:
                    wait = max(wait, float(r.headers.get("Retry-After") or 0))
                except ValueError:
                    pass
            else:
                r.raise_for_status()                  # 2xx passes, any other 4xx raises
                return r.json()
        print(f"[KALSHI] {why} on {path} ({params.get('series_ticker') or 'all events'}) - "
              f"retry {attempt + 1}/{len(KALSHI_RETRY_WAITS)} in {wait:g}s")
        time.sleep(wait)
    raise RuntimeError("unreachable")


def fetch_open_events(series=None) -> list[dict]:
    """Open events with nested markets (public endpoint, no auth). `series` = exact series tickers: one query
    per series. None = every open event on Kalshi (the full listing, for --all / --series prefixes)."""
    events, first = [], True
    for st in (sorted(series) if series is not None else [None]):
        cursor = ""
        while True:
            params = {"status": "open", "with_nested_markets": "true", "limit": 200}
            if st:
                params["series_ticker"] = st
            if cursor:
                params["cursor"] = cursor
            if not first:
                time.sleep(KALSHI_PAUSE_SEC)
            first = False
            data = _kalshi_get("/events", params)
            events.extend(data.get("events", []) or [])
            cursor = data.get("cursor", "")
            if not cursor:
                break
    return events


def kalshi_trading_paused():
    """Is Kalshi's trading PAUSED right now? GET /exchange/status (public, one request): True = paused, False = on,
    None = the status could not be read (the prices are then taken as live, as before).

    WHY (2026-11-19). Kalshi's weekly maintenance (Thu 03:00-05:00 ET) halts trading while every market read keeps
    answering, with the book as it stood when trading stopped. The market makers pull their quotes, the books go
    hollow (11-19: 8-34c, 16-75c), and `_yes_price` falls back to the LAST TRADE, from before the halt. The
    moneyline gate held that against Pinnacle's live price: the 08:31 run cleared 3 in-play tennis rows as "wrong
    game" after 30 min of play (Kalshi 0.32 vs Pinnacle 0.60, 0.22 vs 0.59). Rows scaffolded in a halt carry
    `kalshi_paused`, and the gate does not judge their in-play prices (pair_auto.price_validate). Pre-match prices
    barely move in two hours and are judged as before. Same field names as the EV bot's VenueHold."""
    try:
        r = requests.get(f"{KALSHI_BASE}/exchange/status", timeout=15)
        r.raise_for_status()
        s = r.json()
    except Exception as ex:                      # a status read must never cost the scaffold
        print(f"[KALSHI] exchange status unavailable ({type(ex).__name__}) - prices taken as live.")
        return None
    return not (s.get("exchange_active") is True and s.get("trading_active") is True)


def _close_date(market: dict):
    for fld in ("expected_expiration_time", "close_time"):
        val = market.get(fld)
        if val:
            try:
                return dt.datetime.fromisoformat(val.replace("Z", "+00:00"))
            except ValueError:
                pass
    return None


def _price_field(m: dict, dollars: str, cents: str):
    """One Kalshi price as a 0-1 probability, from EITHER payload shape.

    /events?with_nested_markets now reports DOLLAR STRINGS ('0.8400') under *_dollars; the integer-cents
    fields this used to read (yes_bid/yes_ask/last_price) are simply absent, so every lookup returned None
    and the price gate silently validated nothing. Read dollars first, keep cents as the fallback so an
    older/other endpoint still parses. 0 means "no bid/ask", i.e. unpriced -> None."""
    v = m.get(dollars)
    if isinstance(v, str) and v.strip():
        try:
            v = float(v)
        except ValueError:
            v = None
    if isinstance(v, (int, float)) and not isinstance(v, bool) and v > 0:
        return float(v)
    c = m.get(cents)
    if isinstance(c, (int, float)) and not isinstance(c, bool) and c > 0:
        return c / 100.0
    return None


def _yes_price(m: dict):
    """Kalshi YES probability (0-1) for the price-consistency gate: mid of yes_bid/yes_ask when the book is
    tight enough to believe, else the last trade, but only where the CURRENT book still brackets it (a print
    outside the live book is stale and says nothing about who is favoured now). None when nothing is usable —
    pair_auto then counts the pair 'unvalidated' and leaves it alone, which is the safe outcome. Lets
    pair_auto verify each pair's two sides AGREE on the favorite (catches inverted sides + wrong-game)."""
    yb = _price_field(m, "yes_bid_dollars", "yes_bid")
    ya = _price_field(m, "yes_ask_dollars", "yes_ask")
    lp = _price_field(m, "last_price_dollars", "last_price")
    if yb is not None and ya is not None and yb <= ya <= yb + MAX_TRUSTED_SPREAD:
        return round((yb + ya) / 2.0, 4)
    if lp is not None and (yb is None or lp >= yb) and (ya is None or lp <= ya):
        return round(lp, 4)
    return None


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--days", type=int, default=DEFAULT_MAX_DAYS_OUT,
                    help="keep markets settling within N days (default 10)")
    ap.add_argument("--series", default="",
                    help="comma-separated series-ticker prefixes to keep (overrides the allowlist)")
    ap.add_argument("--all", action="store_true",
                    help="keep ALL Sports markets (no series allowlist) — noisy")
    ap.add_argument("--classic", action="store_true",
                    help="use the broad built-in CLASSIC_SERIES allowlist (every sport) instead of the ACTIVE "
                         "sports from sports.py / HARDVEN_SPORTS")
    ap.add_argument("--out", default="",
                    help="pairs file to write (default cross_pairs.json). A SECOND venue must scaffold into "
                         "its OWN file — token formats are venue-specific and one file is read by one book, "
                         "so sharing would have each pairer destroy the other's work.")
    ap.add_argument("--fresh", action="store_true",
                    help="force a full rebuild with BLANK Pinnacle tokens (default: MERGE — carry over already-"
                         "filled hardven_*_token for tickers that are still open, so an intraday re-pair can't drop "
                         "a working pairing whose live moneyline is momentarily suspended at catalog time)")
    args = ap.parse_args()
    out_path = Path(args.out) if args.out else OUT

    custom = [s.strip().upper() for s in args.series.split(",") if s.strip()]
    # default scope = the ACTIVE sports' moneyline series (unified config); --classic = the broad built-in set
    allowlist = CLASSIC_SERIES if args.classic else sports_cfg.moneyline_series()
    horizon = dt.datetime.now(dt.timezone.utc) + dt.timedelta(days=args.days)
    # WHY A GRACE PERIOD AND NOT `close < now`. Kalshi leaves a FINISHED match `status=active` until it
    # settles, with close_time set to a far-future backstop (observed 2026-09-01: a match that ended
    # 08-31 18:00 was still active with close_time 09-14). _close_date reads expected_expiration_time and
    # so correctly reports yesterday -- but the horizon only tested the UPPER bound, so past fixtures were
    # re-paired every run and sat in the watchlist burning a WS subscription and evaluation cycles.
    #
    # The cutoff cannot be `now`. expected_expiration_time is an ESTIMATE and tennis overruns it constantly:
    # a match delayed by a backed-up court and then going five sets is hours past its estimate while still
    # being exactly the in-play market we most want to hold. Dropping at `now` would un-watch the live ones.
    # So allow a grace window: long enough for a badly delayed match, short enough that yesterday goes.
    pair_grace_h = float(os.environ.get("HARDVEN_PAIR_GRACE_HOURS", "12"))
    pair_floor = dt.datetime.now(dt.timezone.utc) - dt.timedelta(hours=pair_grace_h)
    expired_n = 0

    # Exact series tickers can be asked for one by one (see THE KALSHI READ); --all and --series PREFIXES cannot.
    by_series = None if (args.all or custom) else set(allowlist)
    print(f"[KALSHI] fetching open events for {len(by_series)} series…" if by_series is not None
          else "[KALSHI] fetching ALL open events…")
    paused_before = kalshi_trading_paused()
    events = fetch_open_events(by_series) if by_series is not None else fetch_open_events()
    # Either side of the read: a halt that began or ended during it froze part of what was read.
    kalshi_paused = bool(paused_before or kalshi_trading_paused())
    if kalshi_paused:
        print("[KALSHI] trading is PAUSED (exchange status): its books are frozen at the halt, so the moneyline gate "
              "will not judge in-play rows on these prices.")
    sports = [e for e in events if (e.get("category", "") or "").lower() == "sports"]
    print(f"[KALSHI] {len(events)} open events, {len(sports)} in Sports.")

    def keep_series(st: str) -> bool:
        st = (st or "").upper()
        if args.all:
            return True
        if custom:
            return any(st.startswith(p) for p in custom)
        return st in allowlist

    entries, kept_series = [], {}
    for ev in sports:
        st = ev.get("series_ticker", "")
        if not keep_series(st):
            continue
        for m in ev.get("markets", []) or []:
            ticker = m.get("ticker", "")
            if not ticker:
                continue
            close = _close_date(m)
            if close is None or close > horizon:
                continue
            if close < pair_floor:
                expired_n += 1
                continue
            kept_series[st] = kept_series.get(st, 0) + 1
            entries.append({
                "kalshi_ticker":     ticker,
                "label":             m.get("title", "") or ev.get("title", ""),
                # event_title = the matchup ("A vs B"); kalshi_outcome = THIS market's YES side
                # ("Jordan"/"Tie"/"Hijikata"). pair_auto matches on these (C# ignores unknown keys).
                "event_title":       ev.get("title", ""),
                "kalshi_outcome":    m.get("yes_sub_title") or m.get("subtitle") or "",
                "event_id":          ev.get("event_ticker", ""),
                "settlement_date":   close.date().isoformat(),
                # P(this market's YES) — pair_auto's price gate checks the book side agrees on the favorite.
                "kalshi_yes_price":  _yes_price(m),
                "is_neg_risk":       False,   # sportsbook bets have no neg-risk concept
                "hardven_min_size":  1.0,
                # ── FILL FROM bookmaker.eu (see sidecar/README "Recon"); empty = bot skips this pair ──
                "hardven_yes_token": "",
                "hardven_no_token":  "",
            })

    # MERGE (default): carry over already-filled Pinnacle tokens for tickers that are STILL open, so an intraday
    # re-pair (which rebuilds this scaffold from scratch) can't drop a working live pairing whose moneyline is
    # momentarily suspended on Pinnacle's board at catalog time. --fresh forces the old blank rebuild. The two
    # hardven_* tokens and what describes THEM are carried (tags, league URL, start, the resolved Pinnacle names,
    # when the pairing run began KEEPING the row); all Kalshi fields stay FRESH from this fetch.
    #
    # THE NAMES WERE NOT CARRIED UNTIL 2026-11-12, and it mattered twice. The sidecar's in-play redirect resolves
    # the side by the name the pair file records, and refuses a row without one. (1) Between this write and the
    # moneyline fill's (~1 min) every row was nameless, so a sidecar name-cache reload in that gap blinded every
    # redirect for up to 5 min. (2) A row the fill KEEPS on its old matchup is not re-filled, so it stayed
    # nameless for good - kept, polled, and never followed in-play (seen on the first run that kept rows).
    carried = 0
    # MERGE MUST READ THE FILE IT IS ABOUT TO WRITE. Reading the hardcoded OUT while writing --out
    # would carry the OTHER venue's tokens into this file — Pinnacle tennis ids landing in the
    # BetInAsia soccer pairs, which every downstream consumer would then treat as valid.
    if not args.fresh and out_path.exists():
        try:
            prev = {e.get("kalshi_ticker"): e for e in json.loads(out_path.read_text(encoding="utf-8"))}
        except (ValueError, OSError):
            prev = {}
        for e in entries:
            p = prev.get(e["kalshi_ticker"])
            if p and p.get("hardven_yes_token") and p.get("hardven_no_token"):
                e["hardven_yes_token"] = p["hardven_yes_token"]
                e["hardven_no_token"] = p["hardven_no_token"]
                # NOT hardven_legs / price_unvalidated: the fill re-derives both for every row it re-fills, and a
                # carried leg set would outlive a 3-way row re-pointed at a matchup without a draw leg.
                for flag in ("three_way", "fuzzy", "oddspapi", "hardven_league_url", "hardven_start_time",
                             "hardven_yes_name", "hardven_no_name", "hardven_kept_since"):
                    if p.get(flag):
                        e[flag] = p[flag]
                carried += 1

    if kalshi_paused:                       # fresh every scaffold, never carried: it describes THIS read's prices
        for e in entries:
            e["kalshi_paused"] = True
    entries.sort(key=lambda e: (e["settlement_date"], e["kalshi_ticker"]))

    if out_path.exists():
        shutil.copy2(out_path, out_path.with_suffix(".json.bak"))   # COPY (not move) → OUT stays present during the backup
    atomic_write_json(out_path, entries)                        # atomic overwrite → the C# hot-reload never reads a partial file

    mode = "fresh rebuild" if args.fresh else f"merged ({carried} filled pair(s) carried over)"
    print(f"[OK] wrote {len(entries)} classic sports-game markets to {out_path.name} — {mode} "
          f"(Kalshi side filled; Pinnacle tokens filled by pair_pinnacle).")
    if expired_n:
        print(f"     dropped {expired_n} market(s) whose match ended >{pair_grace_h:g}h ago "
              f"(Kalshi still reports them `active` until settlement)")
    if kept_series:
        print("     kept series: " + ", ".join(f"{k}={v}" for k, v in sorted(kept_series.items(), key=lambda x: -x[1])))
    else:
        print("     (0 kept — try --days larger, --series, or --all; or update CLASSIC_SERIES.)")


if __name__ == "__main__":
    main()
