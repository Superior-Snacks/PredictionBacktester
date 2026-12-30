#!/usr/bin/env python3
"""Run the EV bot's --resolve and post a digest to Discord, for monitoring from away from the machine.

WHY A DIGEST AND NOT THE REPORT
--------------------------------
The calibration report is ~200 lines; a Discord message caps at 2000 characters. Truncating it would cut
section 6 - the only part that says whether anything has changed - so this extracts the handful of lines
that answer "is it healthy, is it still positive, how far along is it" and drops the rest. The full report
stays on the machine for when you actually want to read it.

WHAT IT REPORTS, AND WHY EACH LINE EARNS ITS PLACE
--------------------------------------------------
  PAIR ORIENTATION  first, because every other number is void if the pairs are flipped.
  429 / errors      a resolve shares Kalshi's REST budget with the running bot; this is the one way the two
                    interact, so a spike belongs in the digest rather than being discovered later.
  pooled bias       the oracle. Settled as of 2026-08-26, so it is a regression check, not news.
  signals-only      the strategy's calibration, the number that actually moves.
  section 6 A/B/C   sigma above break-even, ROI per contract, and the always-valid bound - C being the one
                    that licenses a decision under the daily re-checking this very script encourages.
  progress          n of target, so "nothing changed" reads as progress rather than silence.

SAFE TO RUN WHILE THE BOT IS LIVE. `--resolve` is REST-only and never opens a WebSocket, so it cannot
disturb the single Kalshi WS the bot holds. Both processes append to ev_settlements.jsonl; that was verified
clean across concurrent runs (2265 lines, 0 malformed). The only real interaction is the shared REST rate
limit, which is why the 429 count is surfaced above.

RUN LOGS. Every report this script runs is kept for a week in report_logs/ (<mode>_<UTC time>.txt): the whole
--resolve output, then everything this script printed after it - the radar it built, whether Discord took the
post. The sidecar starts the radar with its output thrown away, so before this a red "settlement fetch(es)
failed" post left nothing on the machine to say which lookups failed or why (2026-12-09).
"""
from __future__ import annotations
import argparse, atexit, io, os, re, subprocess, sys, time, urllib.error, urllib.request, json, datetime as dt

DEFAULT_EXE = os.path.join("KalshiEvBot", "bin", "report", "KalshiEvBot.exe")


def load_webhook(env_path: str) -> str:
    url = (os.environ.get("DISCORD_WEBHOOK_URL") or "").strip()
    if url:
        return url
    if os.path.exists(env_path):
        for line in io.open(env_path, encoding="utf-8", errors="replace"):
            m = re.match(r'\s*(?:export\s+)?DISCORD_WEBHOOK_URL\s*=\s*["\']?([^"\'\s#]+)', line)
            if m:
                return m.group(1)
    return ""


def clean(s: str) -> str:
    """ASCII-fold a line lifted from the report.

    The capture has MIXED encodings - the exe emits UTF-8 while a Windows console hands back cp1252 - so no
    single decode is right for the whole file and the plus-minus sign comes through mangled either way.
    These lines are machine-extracted numbers, so folding to ASCII loses nothing and beats guessing.
    """
    for a, b in (("±", "+/-"), ("ñ", "+/-"), ("Â", ""), ("→", "->"),
                 ("—", "-"), ("–", "-"), ("‘", "'"), ("’", "'")):
        s = s.replace(a, b)
    return "".join(ch if ord(ch) < 128 else "?" for ch in s)


def grab(text: str, pattern: str, group: int = 0) -> str:
    m = re.search(pattern, text, re.MULTILINE)
    return (clean(m.group(group)).strip() if m else "")


_RADAR_LINE = re.compile(r"^\s*\[(OK|WATCH|STOP)\]\s+(VELOCITY|ADVERSE SEL\.|CONVERGENCE|ORACLE DRIFT|SETTLEMENT|VERDICT)\s+(.*)$")
# Section 11's gap-band breakdown of ORACLE DRIFT (2026-10-27): lower-case tags, so it is shown but never votes.
_RADAR_BAND = re.compile(r"^\s*\[(ok|watch|stop)\]\s+(gap <\d+c|gap >=\d+c)\s+(.*)$")
_ICON = {"OK": "🟢", "WATCH": "🟡", "STOP": "🔴"}


def radar_rows(out: str) -> list[tuple[bool, str, str, str]]:
    """The radar's lines in report order as (is_band, TAG, name, rest). Band lines only count right under a
    radar line, and they never set the alarm: the five upper-case lines and the verdict carry it."""
    rows = []
    for ln in out.splitlines():
        m = _RADAR_LINE.match(ln)
        if m:
            rows.append((False, m.group(1), m.group(2), m.group(3)))
            continue
        m = _RADAR_BAND.match(ln)
        if m and rows:
            rows.append((True, m.group(1).upper(), m.group(2), m.group(3)))
    return rows


# THE SETTLEMENT LINE STAYS OFF DISCORD WHILE IT IS GREEN (user, 2026-12-30: "there is no real reason for it to be
# there"). It is the lifetime test, not the rolling window these posts are about: it moves a few hundredths a week, and
# its "% there" swings with the edge estimate (5%..23% since October) without anything having changed. It still votes
# in the report's VERDICT, so a yellow or red one IS posted - otherwise the post would carry a non-green verdict with
# no line to explain it. The full report (the weekly attachment, report_logs/) keeps it either way.
def discord_radar_rows(out: str) -> list[tuple[bool, str, str, str]]:
    """radar_rows() minus a green SETTLEMENT line (and any band lines under it) - what the Discord posts show."""
    rows, hide = [], False
    for row in radar_rows(out):
        is_band, tag, name, _ = row
        if not is_band:
            hide = (name == "SETTLEMENT" and tag == "OK")
        if not hide:
            rows.append(row)
    return rows


def radar_line(is_band: bool, tag: str, name: str, rest: str) -> str:
    rest = clean(rest)
    rest = re.sub(r"\s*\((?:lifetime|red =|n=\d+; green|n=\d+[^)]*; red|green >=)[^)]*\)\s*$", "", rest)
    if is_band:
        return f"      ↳ {_ICON[tag]} `{name:<9} {rest.strip()}`"
    return f"{_ICON[tag]} `{name:<13} {rest.strip()}`"


def radar_only(out: str) -> tuple[str, bool]:
    """Just the rolling-health block: the four rolling [OK|WATCH|STOP] lines and the verdict, as one short message
    (the lifetime SETTLEMENT line only when it is not green - see discord_radar_rows). This is the DEFAULT per-block
    post (PINNACLE_ON_CLOSE_CMD ... --radar): the two-day health check, and nothing else, so the channel carries
    live/dark, errors, the radar, and one full report a week."""
    bad = False
    radar = discord_radar_rows(out)
    if not any(not band for band, *_ in radar):
        n = grab(out, r"^\s*(\d+) fill\(s\) settled.*$")
        return ("📡 **EV radar** — not enough settled fills for the rolling window yet"
                + (f" (`{clean(n).strip()}`)" if n else "") + ".", False)
    L = [f"📡 **EV radar** (last 200 fills) · {dt.datetime.now():%a %H:%M}"]
    for is_band, tag, name, rest in radar:
        if tag == "STOP" and not is_band:
            bad = True
        L.append(radar_line(is_band, tag, name, rest))
    fails = grab(out, r"^\[RESOLVE\] \d+ fetched.*?(\d+) failed", 1)
    if fails and fails != "0":
        bad = True
        L.append(f"⚠️ `{fails} settlement fetch(es) failed`")
    return ("\n".join(L), bad)


def section_text(out: str, key: str) -> str:
    """One numbered section of the report ('7', '4c', ...), header to the next header. '' if absent."""
    key = key.strip().lower().rstrip(".")
    lines = out.splitlines()
    start = None
    for i, ln in enumerate(lines):
        m = re.match(r"^(\d+[a-z]?)\. [A-Z]", ln)
        if m and start is None and m.group(1).lower() == key:
            start = i
        elif m and start is not None:
            return "\n".join(clean(x) for x in lines[start:i]).rstrip()
    return "\n".join(clean(x) for x in lines[start:]).rstrip() if start is not None else ""


def post_text(url: str, head: str, body: str, filename: str, inline_max: int = 3) -> bool:
    """Post `body` inline when it fits in `inline_max` messages, else as an attachment with the head line.
    Sections 1-4 and 6-11 fit inline; section 5 (every settled signal) and the scripts' tables do not."""
    blocks = chunk_blocks(body, max_msgs=inline_max)
    if blocks:
        ok = post(url, head)
        for b in blocks:
            ok = post(url, b) and ok
        return ok
    return post_file(url, head + f" ({len(body.splitlines())} lines - attached)", filename, body)


# Scripts the `ev <name>` Discord verbs may run. A whitelist, not a passthrough: the listener relays
# text from a chat channel, and "run this file" must never be one of the things it can be told.
SCRIPTS = {
    "clv":         ("clv_prematch.py",    [],                     "pre-match CLV vs Pinnacle's close"),
    "settlements": ("check_settlements.py", ["--fills", "--flagged", "--brief"], "settlement flags on our fills (walkovers, retirements, abrupt ends)"),
    "forward":     ("ev_forward_test.py", [],                     "pre-registered tennis give-back forward test (rules fixed 2026-10-27)"),
    "kept":        ("pair_kept_report.py", ["--hours", "48"],     "audit of paired markets kept while their match waits for court time"),
}


# THE FORWARD TEST, DAILY UNTIL ITS DECISION (user, 2026-10-28: check the cushion daily until Nov 6). One line with
# the end-of-day drop - progress, the running cushion since registration, today's - and nothing after this date.
FORWARD_DAILY_UNTIL = dt.date(2026, 11, 7)


def forward_line(root: str, today: "dt.date | None" = None) -> str:
    if (today or dt.date.today()) > FORWARD_DAILY_UNTIL:
        return ""
    path = os.path.join(root, "ev_forward_test.py")
    if not os.path.exists(path):
        return ""
    try:
        p = subprocess.run([sys.executable, path, "--line"], cwd=root, capture_output=True, timeout=900)
    except Exception as e:
        return f"🧪 forward test: could not run ({type(e).__name__})"
    s = (p.stdout or b"").decode("utf-8", "replace").strip().splitlines()
    return ("🧪 " + s[-1]) if s else ""


def kept_line(root: str, hours: int = 24) -> str:
    """KEPT PAIRS, ONE LINE WITH THE END-OF-DAY DROP (2026-11-12). The pairing run now keeps a paired market whose
    match is waiting for court time instead of emptying it; pair_kept_report.py audits those rows. Last 24h: kept,
    priced in-play while kept, re-pointed, released by the age cap, fills - and a warning when a kept market's
    served price disagreed with Kalshi's (the line then starts with ⚠). Never raises: a failed audit is one line,
    not a missing post. `hours` = 168 for the weekly drop."""
    path = os.path.join(root, "pair_kept_report.py")
    if not os.path.exists(path):
        return ""
    try:
        p = subprocess.run([sys.executable, path, "--hours", str(hours), "--line"], cwd=root, capture_output=True,
                           timeout=600)
    except Exception as e:
        return f"📌 kept pairs: could not run ({type(e).__name__})"
    s = (p.stdout or b"").decode("utf-8", "replace").strip().splitlines()
    return ("📌 " + s[-1]) if s else ""


REMINDERS_FILE = "ev_reminders.json"


def reminders_due(root: str, today: "dt.date | None" = None) -> list:
    """Dated reminders for the end-of-day post. ev_reminders.json is a list of
    {"due": "YYYY-MM-DD", "text": "...", "days": 7}: each one is posted with the daily report from its due
    date for `days` days (default 7), then lapses on its own, so nothing needs clearing. This channel is
    where the operator looks every day, which is what makes it a reminder. A missing or malformed file
    means no reminders, never a failed post."""
    today = today or dt.date.today()
    try:
        items = json.load(io.open(os.path.join(root, REMINDERS_FILE), encoding="utf-8"))
    except (OSError, ValueError):
        return []
    out = []
    for it in items if isinstance(items, list) else []:
        try:
            due = dt.date.fromisoformat(str(it.get("due", "")))
            days = int(it.get("days", 7))
            text = str(it.get("text", "")).strip()
        except (ValueError, TypeError, AttributeError):
            continue
        if text and due <= today < due + dt.timedelta(days=days):
            out.append(f"⏰ **Reminder** (due {due:%a %b %d}): {text}"[:1900])
    return out


# A DAY'S COUNTS FOLLOW THE SIDECAR'S SERVICE DAY (2026-12-22). Since 2026-11-09 the last session runs past midnight,
# so a calendar "today" counted only the fills since midnight. A fixed 04:00 rollover fixed that until the night ran
# later: a 03:30 close drops at ~04:00, when "now minus 4 h" is already the NEXT day (the weekly count would have
# covered Tue..Mon and missed the Sunday it was about), and a night run past 04:00 splits its own session. Now the
# drop counts the day the bot dated it (its label, from the planner), and each fill is dated by the planner's rule:
# between midnight and an overnight PINNACLE_AUTOBLOCK_LATEST it is still yesterday's (block_scheduler.service_day).
def env_value(env_path: str, name: str, default: str = "") -> str:
    """A setting from the environment, else from .env (this script runs as a fresh process, so it reads the file)."""
    v = (os.environ.get(name) or "").strip()
    if not v and os.path.exists(env_path):
        for line in io.open(env_path, encoding="utf-8", errors="replace"):
            m = re.match(r'\s*(?:export\s+)?' + re.escape(name) + r'\s*=\s*["\']?([^"\'\s#]+)', line)
            if m:
                v = m.group(1)
    return v or default


def _minutes(hhmm: str) -> "int | None":
    try:
        h, m = hhmm.strip().split(":")
        return int(h) * 60 + int(m)
    except (ValueError, AttributeError):
        return None


def service_day(t: dt.datetime, earliest: str = "06:00", latest: str = "23:00") -> dt.date:
    """The planner's service day of a naive LOCAL time: on an overnight plan (LATEST at or before EARLIEST) the hours
    between midnight and LATEST still belong to yesterday. Same rule as the sidecar's BlockScheduler.service_day."""
    e, l = _minutes(earliest), _minutes(latest)
    if e is not None and l is not None and l <= e and t.hour * 60 + t.minute < l:
        return t.date() - dt.timedelta(days=1)
    return t.date()


def fills_line(root: str, now: "dt.datetime | None" = None, days: int = 1, day: "dt.date | None" = None) -> str:
    """'live fills: N total · today M filled of K attempts'. Counts, not money: the operator reads this
    channel every two days on purpose, and a daily P&L number is exactly what they asked to keep out of it.
    `days` = 7 for the weekly drop: the last seven session days, today included. `day` = the session day the drop
    is for (its label); without it, the service day of `now` (naive local, default the clock)."""
    import csv, glob
    total = 0; today_f = 0; today_a = 0
    env = os.path.join(root, ".env")
    earliest = env_value(env, "PINNACLE_AUTOBLOCK_EARLIEST", "06:00")    # the sidecar's defaults
    latest = env_value(env, "PINNACLE_AUTOBLOCK_LATEST", "23:00")
    today = day or service_day(now or dt.datetime.now(), earliest, latest)
    first = today - dt.timedelta(days=max(1, days) - 1)
    for f in glob.glob(os.path.join(root, "EvLive_*.csv")):
        try:
            for r in csv.DictReader(io.open(f, encoding="utf-8", errors="replace")):
                try:
                    fc = float(r.get("FillCount") or 0)
                except ValueError:
                    fc = 0.0
                try:                                                     # At is UTC; the plan is in local time
                    at = dt.datetime.fromisoformat((r.get("At") or "")[:19]).replace(tzinfo=dt.timezone.utc)
                    d = service_day(at.astimezone().replace(tzinfo=None), earliest, latest)
                except ValueError:
                    d = None
                if fc >= 1:
                    total += 1
                if d is not None and first <= d <= today:
                    today_a += 1
                    if fc >= 1:
                        today_f += 1
        except OSError:
            continue
    rate = f" ({100.0 * today_f / today_a:.0f}%)" if today_a else ""
    when = "today" if days <= 1 else f"last {days} days"
    return f"🧾 live fills: **{total}** total · {when} **{today_f}** filled of {today_a} attempt(s){rate}"


# THE END-OF-DAY DROP IS WEEKLY (user, 2026-11-30: "let's just fully move the report to only post on mondays to limit
# temptations"). The bot still fires `--full --label "final block <day>"` after every day's last block, <day> being the
# session's day (the planner's service day). Only SUNDAY's session posts the report: its last block closes after midnight, so the
# drop lands early Monday with the whole week in it - fills counted over 7 days, kept pairs audited over 7 days. Every
# other night runs NO report (the radar posts after each window keep ev_settlements.jsonl current) and posts only what
# carries no P&L and should not wait a week: a kept-pairs WARNING (that line starts with ⚠) and a due reminder.
# `ev resolve` (label "on request") always posts in full. EV_REPORT_WEEKDAY = the session weekday that posts (mon..sun
# or 0..6, default sun), "daily" = every night as before. Read from the environment, else .env: this script runs as a
# fresh process each time, so a change needs no restart.
WEEKDAYS = ("mon", "tue", "wed", "thu", "fri", "sat", "sun")


def report_weekday(env_path: str) -> "int | None":
    """The session weekday whose end-of-day drop posts the full report (0=Mon..6=Sun); None = every night."""
    v = (os.environ.get("EV_REPORT_WEEKDAY") or "").strip()
    if not v and os.path.exists(env_path):
        for line in io.open(env_path, encoding="utf-8", errors="replace"):
            m = re.match(r'\s*(?:export\s+)?EV_REPORT_WEEKDAY\s*=\s*["\']?([^"\'\s#]+)', line)
            if m:
                v = m.group(1)
    v = v.lower()
    if v in ("daily", "all", "every"):
        return None
    if v[:3] in WEEKDAYS:
        return WEEKDAYS.index(v[:3])
    if v.isdigit() and 0 <= int(v) <= 6:
        return int(v)
    return 6                                    # default: Sunday's session, which lands early Monday


def drop_day(label: str) -> "dt.date | None":
    """The session day of an end-of-day drop ('final block 2026-11-29'); None for anything else ('on request')."""
    m = re.match(r"\s*final block (\d{4}-\d{2}-\d{2})\b", label or "")
    try:
        return dt.date.fromisoformat(m.group(1)) if m else None
    except ValueError:
        return None


def quiet_night(root: str, day: "dt.date", weekday: int, dry: bool) -> int:
    """A night the weekly drop does not post: no report, no counts - only a kept-pairs warning and due reminders."""
    kept = kept_line(root)
    lines = ([kept] if "⚠" in kept[:6] else []) + reminders_due(root)
    print(f"[EV] weekly report: {day:%a %Y-%m-%d} is not the {WEEKDAYS[weekday].title()} session - no report tonight"
          + (f"; {len(lines)} line(s) that should not wait:" if lines else "; nothing else to post."))
    for line in lines:
        print(line)
    if dry or not lines:
        return 0
    url = load_webhook(os.path.join(root, ".env"))
    if not url:
        print("[DISCORD] DISCORD_WEBHOOK_URL not set - nothing posted.")
        return 1
    ok = all([post(url, line) for line in lines])
    print("[DISCORD] posted." if ok else "[DISCORD] post FAILED.")
    return 0 if ok else 1


def digest(out: str) -> tuple[str, bool]:
    """(message, alarming). `alarming` drives the leading emoji so a bad run is visible without reading."""
    bad = False
    L = []

    # THE RADAR FIRST. Section 10 is the two-day check: four rolling-window lines, the lifetime settlement test and a verdict, each
    # tagged [OK]/[WATCH]/[STOP]. It goes at the top because it is the only thing the reader needs when
    # the answer is "all green", and the thing they need most when it is not. Tags become emoji here so
    # the colour survives Discord. A [STOP] anywhere marks the whole digest alarming. A green settlement
    # line is left out (discord_radar_rows); the section-6 verdict lines below carry that test in full.
    radar = discord_radar_rows(out)
    if any(not band for band, *_ in radar):
        L.append("**RADAR** (last 200 fills)")
        for is_band, tag, name, rest in radar:
            if tag == "STOP" and not is_band:
                bad = True
            L.append(radar_line(is_band, tag, name, rest))
        L.append("")

    orient = grab(out, r"^\s*PAIR ORIENTATION: .*$")
    if orient:
        n_flip = grab(out, r"PAIR ORIENTATION: \d+ signal ticker\(s\) name-verified, (\d+) MIS-ORIENTED", 1)
        if n_flip and n_flip != "0":
            bad = True
            L.append(f"🚨 **{orient.strip()}**")
        else:
            L.append(f"✅ {orient.strip()}")

    settled = grab(out, r"^\s*settled: .*$")
    if settled:
        L.append(f"`{settled.strip()}`")

    # A resolve shares Kalshi's REST budget with the live bot - surface failures rather than hiding them.
    fetched = grab(out, r"^\[RESOLVE\] \d+ fetched.*$")
    if fetched:
        fails = grab(fetched, r"(\d+) failed", 1)      # on THAT line - the [SETTLE] lines above it carry error text
        if fails and fails != "0":
            bad = True
            L.append(f"⚠️ `{fetched.strip()}`")

    pooled = grab(out, r"^\s*proportional\s+predicted .*$")
    if pooled:
        L.append("**oracle** `" + re.sub(r"\s+", " ", pooled.strip()) + "`")

    sig = grab(out, r"^\s*SIGNALS ONLY\s+n=.*$")
    if sig:
        L.append("**signals** `" + re.sub(r"\s+", " ", sig.strip()) + "`")

    a = grab(out, r"^\s*now\s+n=\d+\s+diff .*$")
    b = grab(out, r"^\s*now\s+[+-][\d.]+ per contract.*$")
    c = grab(out, r"^\s*now\s+95% lower bound on the edge = .*$")
    prog = grab(out, r"^\s*PROGRESS: .*$")
    if a or b or c or prog:
        L.append("**verdict**")
        for x in (a, b, c, prog):
            if x:
                L.append("`" + re.sub(r"\s+", " ", x.strip()) + "`")
    # PARSE THE SIGMA, DO NOT SUBSTRING-SEARCH FOR "-". The line ends "...sigma above break-even", and
    # "break-even" contains a hyphen - the first cut flagged every healthy run as an alarm because of it.
    sg = grab(a, r"->\s*([+-]?[\d.]+)\s*sigma", 1) if a else ""
    try:
        if sg and float(sg) < 0:
            bad = True                                 # below break-even
    except ValueError:
        pass

    head = ("🚨 **EV bot — resolve**" if bad else "📊 **EV bot — resolve**")
    stamp = dt.datetime.now().strftime("%a %d %b %H:%M")
    msg = head + f"  _{stamp}_\n" + "\n".join(L)
    return (msg[:1980], bad)


def live_digest(root: str) -> str:
    """Build the LIVE-PATH block from EvLive_*.csv directly, not from the report's text.

    WHY THE CSV AND NOT SECTION 7. Section 7 prints a summary; the CSV carries the columns that make a
    miss INTERPRETABLE - DepthToLimit above all. "Fill rate 60%" is not actionable on its own, because
    depth-bound and latency-bound misses point at opposite fixes: the first says the size was never there
    and firing sooner changes nothing, the second says the book moved while we were in a round trip. That
    split is the single most useful thing M1 can report, and it exists nowhere in the printed report.

    Returns "" when there are no live rows, so an M0 run posts nothing rather than an empty heading.
    """
    import csv, glob
    rows = []
    for f in sorted(glob.glob(os.path.join(root, "EvLive_*.csv"))):
        try:
            with io.open(f, encoding="utf-8", errors="replace", newline="") as fh:
                rows.extend(list(csv.DictReader(fh)))
        except Exception:
            continue
    if not rows:
        return ""

    def num(r, k, d=0.0):
        try:
            return float((r.get(k) or "").strip())
        except (ValueError, AttributeError):
            return d

    # An attempt is a row we actually sent. budget-exhausted and the fee-rounding refusal are decisions
    # NOT to try, and counting them as misses would understate the fill rate by exactly the caps' effect.
    # An error counts as an attempt even where Requested reads 0: rows written before the size was
    # hoisted out of the try block logged it that way, and dropping them would hide venue failures.
    attempts = [r for r in rows
                if ((r.get("Status") or "").startswith("error") or num(r, "Requested") > 0)
                and (r.get("Status") or "") not in ("budget-exhausted", "fee-rounding-negative")]
    fills = [r for r in attempts if num(r, "FillCount") > 0]
    errs = [r for r in attempts if (r.get("Status") or "").startswith("error")]
    misses = [r for r in attempts if num(r, "FillCount") <= 0 and r not in errs]
    if not attempts:
        return ""

    L = ["🔵 **LIVE PATH** — can we buy what we find?"]
    fr = 100.0 * len(fills) / len(attempts)
    L.append(f"`attempts {len(attempts)}   FILLED {len(fills)} ({fr:.1f}%)   "
             f"no-fill {len(misses)}   err {len(errs)}`")
    if fills:
        ctr = sum(num(r, "FillCount") for r in fills)
        spend = sum(num(r, "FillCount") * (num(r, "AvgFillPrice") or num(r, "LimitPrice")) for r in fills)
        L.append(f"`bought {ctr:.0f} contract(s) for ${spend:.2f}`")

    # THE SPLIT THAT DECIDES WHAT TO FIX. DepthToLimit is size showing at or better than our limit when we
    # fired; -1 means the WS book did not reach the limit but REST said it was there, which is unknowable
    # rather than either category, so it is reported separately instead of being forced into one.
    if misses:
        depth_bound = sum(1 for r in misses
                          if 0 <= num(r, "DepthToLimit", -1) < num(r, "Requested"))
        unknown = sum(1 for r in misses if num(r, "DepthToLimit", -1) < 0)
        other = len(misses) - depth_bound - unknown
        L.append(f"**misses**: depth-bound {depth_bound}/{len(misses)}"
                 + (f", book-moved {other}" if other else "")
                 + (f", unknown {unknown}" if unknown else ""))
        # ONLY THE CLASSIFIED MISSES MAY DECIDE THIS. An earlier cut compared depth_bound against
        # (misses - depth_bound), which folds `unknown` into `book-moved` and announced "latency is
        # costing fills" off a single unclassifiable miss with zero book-moved rows behind it.
        # `unknown` means the WS book never reached our limit while REST claimed it was there - which is
        # itself a signal that the price was phantom, not evidence about speed.
        known = depth_bound + other
        if known < 5:
            L.append(f"_{known} classified miss(es) — too few to say whether depth or latency dominates._")
        elif depth_bound > other:
            L.append("_depth-bound dominates: the size was never there; firing sooner would not help._")
        elif other > depth_bound:
            L.append("_book-moved dominates: latency is costing fills._")
        else:
            L.append("_depth and latency are running even._")

    # THE DAY'S TWO MONEY FIGURES, which are different things and are labelled as such: the telemetry
    # basis is frozen fake money that only sizes the CSV's Kelly column; equity is real spendable cash on
    # the trading shard. Read from the newest row that carries them.
    money = next((r for r in reversed(rows) if (r.get("EquityUsd") or "").strip()), None)
    if money:
        L.append(f"`bankroll: telemetry basis ${num(money,'BankrollUsd'):,.2f} (frozen)   "
                 f"real cash on shard ${num(money,'EquityUsd'):,.2f}`")

    # REAL P/L, on contracts we actually own — not section 5's hypothetical. Joins fills to settlement.
    settled = {}
    try:
        for line in io.open(os.path.join(root, "ev_settlements.jsonl"), encoding="utf-8", errors="replace"):
            try:
                d = json.loads(line)
            except Exception:
                continue
            t, res = d.get("ticker", ""), (d.get("result") or "").strip().lower()
            if t and res in ("yes", "no"):
                settled[t] = res
    except Exception:
        pass
    done = open_n = 0
    realised = at_risk = 0.0
    for r in fills:
        n = num(r, "FillCount")
        px = num(r, "AvgFillPrice") or num(r, "LimitPrice")
        fee = num(r, "FeeVenueUsd") or num(r, "FeeChargedUsd")
        res = settled.get((r.get("Ticker") or "").strip())
        if res is None:
            open_n += 1
            at_risk += n * px + fee
            continue
        won = (res == "yes") if (r.get("Side") or "").upper() == "YES" else (res == "no")
        done += 1
        realised += n * ((1.0 if won else 0.0) - px) - fee
    if done or open_n:
        bits = []
        if done:
            bits.append(f"**settled {done}: {realised:+.2f}**")
        if open_n:
            bits.append(f"open {open_n} (${at_risk:.2f} at risk)")
        L.append("`P/L on real fills — " + "   ".join(bits) + "`")
        if done and done < 10:
            L.append(f"_{done} settled fill(s) is not a P/L, it is a sample. Watch slippage and fill rate._")

    slips = sorted(num(r, "SlippageCents") for r in fills if (r.get("SlippageCents") or "").strip())
    if slips:
        better = sum(1 for x in slips if x <= 0)
        L.append(f"`slippage vs screened: median {slips[len(slips)//2]:+.1f}c  "
                 f"worst {slips[-1]:+.1f}c  ({better}/{len(slips)} at or better)`")
    lat = sorted(num(r, "LatencyMs") for r in attempts if num(r, "LatencyMs") > 0)
    if lat:
        L.append(f"`round-trip: median {lat[len(lat)//2]:.0f}ms  p90 {lat[int(0.9*(len(lat)-1))]:.0f}ms`")
    partial = sum(1 for r in fills if 0 < num(r, "FillCount") < num(r, "Requested"))
    if partial:
        L.append(f"`PARTIAL on {partial} of {len(fills)} fills — depth ran out mid-order`")

    # Fee rounding: the real, unmodelled drag. Section 8 projects it; this is what we actually paid.
    ctr_f = sum(num(r, "FillCount") for r in fills)
    drag = sum(num(r, "FeeChargedUsd") - num(r, "FeeAssumedUsd") for r in fills)
    if ctr_f > 0 and any((r.get("FeeChargedUsd") or "").strip() for r in fills):
        L.append(f"`fee rounding actually paid: {drag / ctr_f * 100:.3f}c per contract`")

    for label, want in (("in-play", "1"), ("pre-match", "0")):
        sub = [r for r in attempts if (r.get("InPlay") or "") == want]
        if len(sub) >= 3:
            g = sum(1 for r in sub if num(r, "FillCount") > 0)
            L.append(f"`{label:9} {g}/{len(sub)} filled ({100.0*g/len(sub):.0f}%)`")
    skipped = sum(1 for r in rows if (r.get("Status") or "") == "budget-exhausted")
    feeskip = sum(1 for r in rows if (r.get("Status") or "") == "fee-rounding-negative")
    if skipped or feeskip:
        L.append(f"_not attempted: {skipped} budget-capped, {feeskip} fee-rounding_")
    if errs:
        kinds = sorted({(r.get("Status") or "") for r in errs})
        L.append(f"⚠️ `{len(errs)} venue error(s): {', '.join(kinds)[:90]}`")
    # NOT clean()'d. That helper ASCII-folds, which is right for lines lifted out of the report's
    # mixed-encoding capture but wrong here: this block is assembled from CSV fields we control, and
    # folding turned its own status emoji into literal "?" - losing exactly the at-a-glance signal they
    # exist to give. Every interpolated value here is a ticker, a count or an exception name, all ASCII.
    return "\n".join(L)[:1980]


def post(url: str, message: str) -> bool:
    """POST via httpx, NOT urllib.

    Discord sits behind Cloudflare, which blocks `Python-urllib` on client fingerprint and answers
    `HTTP 403 error code: 1010` - the identical trap that made a perfectly good oddspapi key look dead
    earlier in this project. httpx's default fingerprint passes; `notify.py` already uses it for the same
    webhook, so this matches the client that is known to work here.
    """
    try:
        import httpx
    except ImportError:
        print("[DISCORD] httpx not installed (pip install httpx) - cannot post.")
        return False
    try:
        with httpx.Client(timeout=20.0) as c:
            r = c.post(url, json={"content": message})
        if 200 <= r.status_code < 300:
            return True
        print(f"[DISCORD] HTTP {r.status_code}: {r.text[:200]}")
    except Exception as e:
        print(f"[DISCORD] {type(e).__name__}: {e}")
    return False


def post_file(url: str, message: str, filename: str, body: str) -> bool:
    """POST the FULL report as a .txt attachment.

    WHY AN ATTACHMENT AND NOT MESSAGES. Measured 2026-09-08: the report is 760 lines / 76,602 characters.
    Discord caps a message at 2000, so posting it inline is ~40 messages - unreadable as a notification and
    worse than useless on a phone. An attachment carries the whole thing in ONE item, byte-exact, with the
    column alignment the report depends on intact, and it can be opened and copied whole later. That is
    precisely the "read it away from the machine, paste it when home" case this exists for.

    Uses the same httpx client as post() - Cloudflare answers `Python-urllib` with 403/1010.
    """
    try:
        import httpx
    except ImportError:
        print("[DISCORD] httpx not installed (pip install httpx) - cannot post.")
        return False
    try:
        with httpx.Client(timeout=60.0) as c:
            r = c.post(url,
                       data={"payload_json": json.dumps({"content": message[:1980]})},
                       files={"files[0]": (filename, body.encode("utf-8"), "text/plain")})
        if 200 <= r.status_code < 300:
            return True
        print(f"[DISCORD] file HTTP {r.status_code}: {r.text[:200]}")
    except Exception as e:
        print(f"[DISCORD] file {type(e).__name__}: {e}")
    return False


def chunk_blocks(text: str, limit: int = 1900, max_msgs: int = 0):
    """Split `text` into ```-fenced messages on LINE boundaries. Empty list when max_msgs would be exceeded.

    Only used when EV_REPORT_INLINE_CHUNKS asks for it. Off by default: see post_file's note on why 40
    messages is the wrong shape for this report.
    """
    out, cur = [], []
    n = 0
    for line in text.splitlines():
        line = line[:limit - 20]
        if n + len(line) + 1 > limit - 12 and cur:
            out.append("```\n" + "\n".join(cur) + "\n```")
            cur, n = [], 0
        cur.append(line)
        n += len(line) + 1
    if cur:
        out.append("```\n" + "\n".join(cur) + "\n```")
    if max_msgs and len(out) > max_msgs:
        return []
    return out


# ── THE RUN'S OWN RECORD (2026-12-09) ─────────────────────────────────────────────────────────────────────
# See RUN LOGS in the docstring. A week at ~5 runs a day of ~100-150 KB each is a few MB.
REPORT_LOGS = "report_logs"
REPORT_LOG_DAYS = 7


class _Tee:
    """A stream that writes to the console AND this run's log, so the script's own lines land in the record."""

    def __init__(self, console, log):
        self._console, self._log = console, log
        self.encoding = "utf-8"

    def write(self, s):
        for st in (self._console, self._log):
            try:
                st.write(s)
            except Exception:
                pass
        return len(s)

    def flush(self):
        for st in (self._console, self._log):
            try:
                st.flush()
            except Exception:
                pass

    def isatty(self):
        return False


def report_log_mode(a) -> str:
    """The run's kind, for its log's name: radar, section<N>, full or digest."""
    if a.radar:
        return "radar"
    if a.section:
        return "section" + re.sub(r"[^0-9a-z]", "", a.section.lower())
    return "full" if a.full else "digest"


def prune_report_logs(folder: str, now: dt.datetime, days: int = REPORT_LOG_DAYS) -> int:
    """Delete the folder's .txt logs older than `days` (by file time). Returns how many went. Never raises."""
    cutoff = (now - dt.timedelta(days=days)).timestamp()
    gone = 0
    try:
        names = os.listdir(folder)
    except OSError:
        return 0
    for name in names:
        p = os.path.join(folder, name)
        try:
            if name.endswith(".txt") and os.path.isfile(p) and os.path.getmtime(p) < cutoff:
                os.remove(p)
                gone += 1
        except OSError:
            pass
    return gone


def start_run_log(root: str, mode: str, argv: list, now: "dt.datetime | None" = None):
    """Open this run's log in report_logs/ and send stdout and stderr through it as well as to the console.

    Returns the open file, for the caller to write the report's output into, or None if it cannot be written: a
    missing log is never worth a missing post. Closed at exit, after any traceback has landed in it."""
    now = now or dt.datetime.now(dt.timezone.utc)
    folder = os.path.join(root, REPORT_LOGS)
    try:
        os.makedirs(folder, exist_ok=True)
        prune_report_logs(folder, now)
        path = os.path.join(folder, f"{mode}_{now:%Y%m%dT%H%M%SZ}.txt")
        fh = io.open(path, "w", encoding="utf-8", errors="replace", newline="\n")
        fh.write(f"# ev_report_discord.py {' '.join(argv)}\n# started {now:%Y-%m-%d %H:%M:%S}Z\n")
    except Exception as e:
        print(f"[EV] no run log ({type(e).__name__}: {e}) - carrying on without one.")
        return None

    def _close():
        try:
            fh.write(f"# finished {dt.datetime.now(dt.timezone.utc):%Y-%m-%d %H:%M:%S}Z\n")
            fh.close()
        except Exception:
            pass
    atexit.register(_close)
    sys.stdout, sys.stderr = _Tee(sys.stdout, fh), _Tee(sys.stderr, fh)
    print(f"[EV] run log -> {path}")
    return fh


def main() -> int:
    # The digest carries emoji so a bad run is visible at a glance in Discord, but a Windows console is
    # cp1252 and dies on them - the PREVIEW would crash while the POST (UTF-8 over HTTP) was perfectly fine.
    # Same trap that produced the analyzer's ÔÇö mojibake.
    for stream in (sys.stdout, sys.stderr):
        try:
            stream.reconfigure(encoding="utf-8", errors="replace")
        except Exception:
            pass
    ap = argparse.ArgumentParser(description=__doc__,
                                 formatter_class=argparse.RawDescriptionHelpFormatter)
    root = os.path.dirname(os.path.abspath(__file__))
    ap.add_argument("--root", default=root)
    ap.add_argument("--exe", default="", help="path to the report build (default KalshiEvBot/bin/report)")
    ap.add_argument("--from-log", default="", help="parse an existing --resolve capture instead of running it")
    ap.add_argument("--dry", action="store_true", help="print the digest, post nothing")
    ap.add_argument("--save", default="", help="also write the FULL report here")
    ap.add_argument("--full", action="store_true",
                    help="also post the COMPLETE report as a .txt attachment (the end-of-day drop)")
    ap.add_argument("--label", default="", help="prefix for the attachment message (e.g. 'final block')")
    ap.add_argument("--radar", action="store_true",
                    help="post ONLY the rolling-health radar (the default per-block post)")
    ap.add_argument("--section", default="", metavar="N",
                    help="post ONLY section N of the report (e.g. 7, 4c, 10); attached if it is long")
    ap.add_argument("--script", default="", choices=sorted(SCRIPTS),
                    help="run one of the companion scripts and post its output instead of the report")
    a = ap.parse_args()

    # ── a companion script, not the report ────────────────────────────────────────────────────────
    if a.script:
        name, sargs, what = SCRIPTS[a.script]
        path = os.path.join(a.root, name)
        if not os.path.exists(path):
            print(f"[FATAL] {path} not found"); return 1
        print(f"[EV] running {name} {' '.join(sargs)} ...")
        p = subprocess.run([sys.executable, path] + sargs, cwd=a.root, capture_output=True)
        body = (p.stdout or b"").decode("utf-8", "replace") + (p.stderr or b"").decode("utf-8", "replace")
        body = body.strip() or "(no output)"
        print(body[:3000])
        if a.dry:
            return 0
        url = load_webhook(os.path.join(a.root, ".env"))
        if not url:
            print("[DISCORD] DISCORD_WEBHOOK_URL not set - nothing posted."); return 1
        stamp = dt.datetime.now().strftime("%Y%m%d_%H%M")
        ok = post_text(url, f"📎 **{what}** (`{name}`)", body, f"ev_{a.script}_{stamp}.txt")
        print("[DISCORD] posted." if ok else "[DISCORD] post FAILED.")
        return 0 if ok else 1

    # THE WEEKLY GATE (see EV_REPORT_WEEKDAY), decided BEFORE the report runs, so a quiet night costs nothing.
    weekly_day = None
    if a.full and not a.radar and not a.section:
        day = drop_day(a.label)
        wd = report_weekday(os.path.join(a.root, ".env"))
        if day is not None and wd is not None:
            if day.weekday() != wd:
                return quiet_night(a.root, day, wd, a.dry)
            weekly_day = day

    def decode(b: bytes) -> str:
        # The report prints '±' and box-drawing; a Windows console may hand them back as cp1252.
        # Try utf-8 first, fall back rather than replacing them with question marks.
        for enc in ("utf-8", "cp1252", "latin-1"):
            try: return b.decode(enc)
            except UnicodeDecodeError: continue
        return b.decode("utf-8", errors="replace")

    if a.from_log:
        out = decode(io.open(a.from_log, "rb").read())
    else:
        exe = a.exe or os.path.join(a.root, DEFAULT_EXE)
        if not os.path.exists(exe):
            print(f"[FATAL] report build not found at {exe}\n"
                  f"        build it with: dotnet build KalshiEvBot/KalshiEvBot.csproj -o KalshiEvBot/bin/report")
            return 1
        run_log = start_run_log(a.root, report_log_mode(a), sys.argv[1:])
        print(f"[EV] running {os.path.basename(exe)} --resolve (a few minutes)...")
        t0 = time.monotonic()
        p = subprocess.run([exe, "--resolve"], cwd=a.root, capture_output=True)
        out = decode(p.stdout or b"") + decode(p.stderr or b"")
        if run_log:
            try:
                run_log.write(f"# --resolve exit {p.returncode} after {time.monotonic() - t0:.0f}s, "
                              f"{len(out.splitlines())} line(s):\n{out.rstrip()}\n# ---- end of --resolve ----\n")
                run_log.flush()
            except Exception:
                pass
        if p.returncode != 0:
            print(f"[EV] --resolve exited {p.returncode}")
    if a.save:
        io.open(a.save, "w", encoding="utf-8").write(out)
        print(f"[EV] full report -> {a.save}")

    if a.radar:
        msg, bad = radar_only(out)
        print("\n" + msg + "\n")
        if a.dry:
            return 2 if bad else 0
        url = load_webhook(os.path.join(a.root, ".env"))
        if not url:
            print("[DISCORD] DISCORD_WEBHOOK_URL not set - nothing posted."); return 1
        ok = post(url, ("🔴 " if bad else "") + msg)
        print("[DISCORD] posted." if ok else "[DISCORD] post FAILED.")
        return 0 if ok and not bad else (2 if bad else 1)

    if a.section:
        body = section_text(out, a.section)
        if not body:
            heads = [m.group(1) for m in re.finditer(r"^(\d+[a-z]?)\. [A-Z]", out, re.M)]
            msg = f"no section `{a.section}` in the report - sections: {', '.join(heads)}"
            print(msg)
            if not a.dry:
                url = load_webhook(os.path.join(a.root, ".env"))
                if url: post(url, msg)
            return 1
        print(body[:3000])
        if a.dry:
            return 0
        url = load_webhook(os.path.join(a.root, ".env"))
        if not url:
            print("[DISCORD] DISCORD_WEBHOOK_URL not set - nothing posted."); return 1
        stamp = dt.datetime.now().strftime("%Y%m%d_%H%M")
        ok = post_text(url, f"📄 **section {a.section}** of `--resolve` · {dt.datetime.now():%a %H:%M}",
                       body, f"ev_section{a.section}_{stamp}.txt")
        print("[DISCORD] posted." if ok else "[DISCORD] post FAILED.")
        return 0 if ok else 1

    # THE END-OF-DAY DROP IS THE FILE, AND ONLY THE FILE. The digest used to precede it - the same P&L
    # lines the radar and the two-day cadence exist to keep out of the channel. Now `--full` posts the
    # attachment, then one counts line (fills total / today), and nothing else. `ev digest` still gives
    # the digest on request.
    if a.full:
        weekly = weekly_day is not None
        fl = fills_line(a.root, days=7 if weekly else 1, day=drop_day(a.label))
        fwd = forward_line(a.root)
        kept = kept_line(a.root, hours=168 if weekly else 24)
        due = reminders_due(a.root)
        print(fl)
        if fwd:
            print(fwd)
        if kept:
            print(kept)
        for r in due:
            print(r)
        if a.dry:
            return 0
        url = load_webhook(os.path.join(a.root, ".env"))
        if not url:
            print("[DISCORD] DISCORD_WEBHOOK_URL not set - nothing posted.")
            return 1
        stamp = dt.datetime.now().strftime("%Y%m%d_%H%M")
        label = f"📅 weekly report, week to {weekly_day:%a %b %d}" if weekly else a.label
        head = (label + " — " if label else "") + f"full `--resolve` report ({len(out.splitlines())} lines)"
        ok = post_file(url, head, f"ev_resolve_{stamp}.txt", out)
        if not ok:
            print("[DISCORD] attachment FAILED.")
        ok = post(url, fl) and ok
        if fwd:
            ok = post(url, fwd) and ok
        if kept:
            ok = post(url, kept) and ok
        for r in due:
            ok = post(url, r) and ok
        print("[DISCORD] posted." if ok else "[DISCORD] post FAILED.")
        return 0 if ok else 1

    msg, bad = digest(out)
    # A SECOND MESSAGE, NOT A LONGER ONE. Discord caps at 2000 characters, and appending the live block
    # would push section 6 - the only part that says whether anything changed - off the bottom. They also
    # answer different questions ("is the edge real?" vs "can we buy it?"), so they read better apart.
    live = live_digest(a.root)
    print("\n" + msg + "\n")
    if live:
        print(live + "\n")
    if a.dry:
        return 2 if bad else 0
    url = load_webhook(os.path.join(a.root, ".env"))
    if not url:
        print("[DISCORD] DISCORD_WEBHOOK_URL not set - nothing posted.")
        return 1
    ok = post(url, msg)
    if live and ok:
        ok = post(url, live)

    print("[DISCORD] posted." if ok else "[DISCORD] post FAILED.")
    return 0 if ok and not bad else (2 if bad else 1)


if __name__ == "__main__":
    raise SystemExit(main())
