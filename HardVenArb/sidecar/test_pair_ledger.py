"""pair_ledger.record (2026-12-11): every new mapping now carries the OTHER Pinnacle selection's name (no_name) and
the event title, so the report's orientation check can tell a flipped pair (Kalshi's name = the other selection)
from an alias it cannot read. The ledger stays append-only: a mapping already on record is never written again,
and old lines without the new fields stay as they are.

    python test_pair_ledger.py          # exit 0 = all pass
"""
from __future__ import annotations
import json
import os
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import pair_ledger as L  # noqa: E402

PASS = FAIL = 0


def check(name, ok, got=""):
    global PASS, FAIL
    if ok:
        PASS += 1
        print(f"  PASS  {name}")
    else:
        FAIL += 1
        print(f"  FAIL  {name}" + (f"  (got {got})" if got != "" else ""))


tmp = Path(tempfile.mkdtemp(prefix="pair_ledger_"))
pairs, deriv, ledger = tmp / "cross_pairs.json", tmp / "derivative_pairs.json", tmp / "pair_ledger.jsonl"
L.PAIRS, L.PAIR_FILES, L.LEDGER = pairs, (pairs, deriv), ledger

old = {"at": 1, "ticker": "KXOLD-1-A", "yes_token": "1:2:home", "no_token": "1:2:away", "kalshi_outcome": "A",
       "stored_name": "a", "verified": None}
ledger.write_text(json.dumps(old) + "\n", encoding="utf-8")
pairs.write_text(json.dumps([
    {"kalshi_ticker": "KXDOTA2GAME-26DEC081000VZ10-V", "kalshi_outcome": "V", "event_title": "V vs. Zero Tenacity",
     "hardven_yes_token": "289053:1641846120:away", "hardven_no_token": "289053:1641846120:home",
     "hardven_yes_name": "v team", "hardven_no_name": "zero tenacity"},
    {"kalshi_ticker": "KXOLD-1-A", "kalshi_outcome": "A", "hardven_yes_token": "1:2:home",
     "hardven_no_token": "1:2:away", "hardven_yes_name": "a", "hardven_no_name": "b"},
    {"kalshi_ticker": "KXNOTOKEN-1-X", "kalshi_outcome": "X"},
]), encoding="utf-8")
deriv.write_text(json.dumps([
    {"kalshi_ticker": "KXATPGTOTAL-26DEC11AAABBB-22", "kalshi_outcome": "Over 21.5 games",
     "hardven_yes_token": "9:8:over", "hardven_no_token": "9:8:under"},
]), encoding="utf-8")

n = L.record(quiet=True)
lines = [json.loads(x) for x in ledger.read_text(encoding="utf-8").splitlines()]
by = {e["ticker"]: e for e in lines}
v = by.get("KXDOTA2GAME-26DEC081000VZ10-V", {})
check("two new mappings written (the moneyline and the derivative); the one on record and the tokenless row are not",
      n == 2 and len(lines) == 3, f"{n} new, {len(lines)} lines")
check("a new line carries the other selection's name and the title",
      v.get("no_name") == "zero tenacity" and v.get("title") == "V vs. Zero Tenacity", v)
check("...beside the fields it always had",
      v.get("stored_name") == "v team" and v.get("kalshi_outcome") == "V" and v.get("yes_token") == "289053:1641846120:away"
      and v.get("no_token") == "289053:1641846120:home" and "verified" in v, v)
check("the old line is untouched (append-only: no backfill)", lines[0] == old, lines[0])
d = by.get("KXATPGTOTAL-26DEC11AAABBB-22", {})
check("a row without the new fields records them as empty, not missing", d.get("no_name") == "" and d.get("title") == "", d)
check("a second run writes nothing", L.record(quiet=True) == 0 and len(ledger.read_text(encoding="utf-8").splitlines()) == 3)

print(f"\n{PASS} passed, {FAIL} failed")
sys.exit(1 if FAIL else 0)
