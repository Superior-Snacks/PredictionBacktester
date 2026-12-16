"""
pair_pinnacle.py — auto-fill the Pinnacle side of cross_pairs.json against the Kalshi scaffolds.

Same job as pair_auto.py (the bookmaker matcher), but Pinnacle's /catalog differs in three ways the
matching has to handle — everything else is imported from pair_auto so the Kalshi-side parsing, the
league/sport anchor, the doubleheader time-match and the price gate stay byte-identical (a pairHard
scaffold change then can't drift between the two venues):

  1. selection_id = "{leagueId}:{matchupId}:{designation}" — the GAME id is the 2nd segment (bookmaker
     put it 1st), and the side is a semantic "home"/"away"/"draw" (bookmaker used "H"/"V"/"D").
  2. team names are FULL ("Kansas City Royals"); Kalshi uses the CITY ("Kansas City"). The match is
     therefore by CONTAINMENT (Kalshi ⊆ Pinnacle) — which _team_sim already scores 100, so it's a clean,
     deterministic match (NOT flagged "fuzzy"). Only sub-100 spelling/word-order variants need --fuzzy.
  3. start_time is ISO-8601 UTC ("2026-06-25T16:10:00Z"), not "YYYYMMDDHH:MM:SS".

  python pair_pinnacle.py                  # dry-run preview (clean containment matches)
  python pair_pinnacle.py --write          # write cross_pairs.json
  python pair_pinnacle.py --fuzzy --write  # also accept sub-100 name variants (tagged "fuzzy":true)

Needs rapidfuzz for the containment matcher (pip install rapidfuzz); without it only EXACT team-set
matches work, and a Kalshi city never exactly equals a Pinnacle full name → nothing fills.
"""
from __future__ import annotations

import argparse
import json
import os
import re
import sys
import unicodedata
from datetime import datetime, timezone
from pathlib import Path

sys.stdout.reconfigure(encoding="utf-8")  # Windows console: tolerate accented names

# Venue-independent pieces — the Kalshi-side parsing, generic name matching, league anchor, price gate.
# Reused verbatim so the two matchers can't diverge on the Kalshi shapes pairHard produces.
from pair_auto import (
    _norm, _book_name, kalshi_key, _pick_book_team, _best_book_game, _better_listing, _team_sim,
    _expected_sports, _kalshi_dt, fetch_catalog, price_validate, fuzz,
)
from env_util import atomic_write_json
import sports as sports_cfg


# ── Pinnacle selection_id = "{leagueId}:{matchupId}:{designation}" ──────────────
def _game_id(sid: str) -> str:
    """matchupId — the GAME (2nd segment). Bookmaker put the game id first; Pinnacle puts league first."""
    p = sid.split(":")
    return p[1] if len(p) >= 3 else ""


def _designation(sid: str) -> str:
    """home / away / draw (3rd segment)."""
    p = sid.split(":")
    return p[2] if len(p) >= 3 else ""


def _league_id(sid: str) -> int:
    """Numeric league id (1st segment), for canonical-listing ordering; non-numeric → huge."""
    p = sid.split(":")
    return int(p[0]) if p and p[0].isdigit() else 10 ** 9


# Kalshi abbreviates a few MLB teams to forms that AREN'T a substring of the Pinnacle full name, so plain
# containment (Kalshi ⊆ Pinnacle) misses them. The Athletics are the notorious case — no city in the name,
# so Kalshi "A's" → norm "a s", which is not in "athletics"/"oakland athletics". Canonicalize the Kalshi
# side to a token Pinnacle's name still CONTAINS ("athletics"), so containment then scores 100. Add entries
# here as new abbreviation mismatches surface (the price gate / a manual check is the backstop).
_TEAM_ALIASES = {"a s": "athletics", "as": "athletics", "oakland": "athletics", "sacramento": "athletics",
                 "chicago ws": "white sox",   # Kalshi "Chicago WS" ⊄ Pinnacle "Chicago White Sox" (scores 82)
                 # Hockey + basketball (2026-10-17): games Pinnacle LISTED that the first runs left unpaired, read
                 # off guest /leagues/{id}/matchups. Pinnacle's names are mostly SPONSOR names. The alias is the
                 # shortest DISTINCTIVE part of Pinnacle's name rather than all of it, because one alias serves
                 # every league: "valencia" is in "Valencia BC" (ACB) and "Valencia Basket" (EuroLeague) alike,
                 # where mapping to "valencia bc" would break the second. Both teams must still match one game.
                 "schwenninger wild wings": "wild wings",          # SERC Wild Wings
                 "red bull munich": "munchen",                     # EHC Munchen
                 "nuremberg ice tigers": "nurnberg",               # Nurnberg Ice Tigers
                 "torpedo nizhny novgorod": "torpedo n novgorod",  # Torpedo N. Novgorod
                 "cb coruna": "coruna",                            # Leyma Basquet Coruna
                 "caprabo lleida": "lleida",                       # Forca Lleida
                 "basket zaragoza 2002": "zaragoza",               # Zaragoza
                 "valencia basket": "valencia",                    # Valencia BC
                 "cb 1939 canarias": "tenerife",                   # La Laguna Tenerife
                 "fc barcelona": "barcelona",                      # Barcelona
                 "eagles graz": "graz",                            # UBSC Graz
                 "universo treviso basket": "treviso",             # Treviso
                 "pallacanestro trieste 2004": "trieste",          # Pallacanestro Trieste
                 "hapoel galil elyon": "galil elion",              # Hapoel Galil Elion
                 "paris basketball": "paris",                      # Paris
                 "cruzeiro basquete": "cruzeiro",                  # Cruzeiro
                 "basquete osasco": "osasco",                      # Basket Osasco
                 "zenit saint petersburg": "zenit",                # Zenit St Petersburg
                 "bc lokomotiv kuban": "lokomotiv kuban",          # Lokomotiv Kuban
                 # 2026-10-22 - names the basketball affix strip below cannot reach (guest matchups, same day):
                 "kk crvena zvezda belgrade": "crvena zvezda",     # Crvena Zvezda
                 "ao mykonoy": "mykonos",                          # AO Mykonos
                 "bc olympiakos piraeus": "olympiakos",            # Olympiakos BC
                 "alliance sport alsace": "alsace",                # AS Alsace Gries-Souffel
                 "hermine nantes basket": "nantes",                # Nantes Atlantique
                 "rouen metropole basket": "rouen",                # Rouen
                 "bc uniks kazan": "unics kazan"}                  # UNICS Kazan
# One table serves every sport, and these are the MLB Athletics and White Sox: in basketball "oakland" is a college
# (Oakland v Houston, 2026-11-27, never paired - it became "athletics") and "sacramento" an NBA city. Basketball
# skips them (_bb_alias).
_MLB_ONLY_ALIASES = frozenset({"a s", "as", "oakland", "sacramento", "chicago ws"})
# US COLLEGE BASKETBALL names are read by basketball ONLY (_bb_alias). They sat in _TEAM_ALIASES, which every sport
# reads, until 2026-12-04, when "LIU" -> "long island" turned every Kalshi TENNIS title with a Liu in it into
# "long island" (test_pair_tennis_names caught it before a run did; "penn" -> "pennsylvania" had the same latent
# leak since 11-27). A school's short name can be a surname, so none of them is global. Also here: college names
# that are a city or a state elsewhere - "Kansas City" is UMKC on the college board but the Royals in Kalshi's MLB
# titles; "Louisiana" is UL Lafayette (Louisiana-Monroe has its own key, Lafayette College is plain "Lafayette").
_BB_ONLY_ALIASES = {
    # 2026-11-10 - US college basketball, Kalshi's school name vs Pinnacle's (guest league 493):
    "detroit mercy": "detroit",                       # Detroit
    "queens university": "queens",                    # Queens
    "ole miss": "mississippi",                        # Mississippi
    "southeastern louisiana": "se louisiana",         # SE Louisiana
    "southern university": "southern",                # Southern
    "louisiana monroe": "ul monroe",                  # UL - Monroe
    "maryland eastern shore": "md eastern shore",     # MD Eastern Shore
    "ucf": "central florida",                         # Central Florida
    # 2026-11-26 - the college-only shadow's first run (both listed, scored 28 and 84). Saint Mary's maps
    # to Pinnacle's FULL form: a bare "saint marys" is also inside a "Mount Saint Marys".
    "utsa": "texas san antonio",                      # Texas San Antonio
    "saint mary s": "saint marys ca",                 # Saint Marys CA
    # 2026-11-27 - the next day's board. "penn" is also inside "Penn State", so it maps to the full name.
    "unc wilmington": "nc wilmington",                # NC Wilmington (scored 60)
    "penn": "pennsylvania",                           # Pennsylvania
    # The same day, for Kalshi schools Pinnacle had NOT listed yet (none of its 308 college names on
    # record). Each target is a part of Kalshi's own name as well, so the game still pairs if Pinnacle
    # writes the school the way Kalshi does, and no other school's name contains it. Pinnacle writes
    # "NC Wilmington" / "NC State" / "SE Louisiana" / "Cal State Northridge".
    "unc asheville": "nc asheville",
    "unc greensboro": "nc greensboro",
    "umass lowell": "lowell",                         # UMass Lowell / Massachusetts Lowell
    "grambling st": "grambling",                      # Grambling State / Grambling
    "central connecticut st": "central connecticut",  # Central Connecticut (State)
    "usc upstate": "upstate",                         # USC Upstate / South Carolina Upstate
    "texas a m corpus christi": "corpus christi",     # Texas A&M Corpus Christi / A&M-Corpus Christi
    "saint joseph s": "joseph",                       # Saint Josephs / St. Joseph's
    # 2026-11-27 15:56 - the unpaired-board log's first real catches (pair_unused.jsonl). The target is in
    # the spelling Pinnacle used AND the long one ("East Tennessee State", "Maryland Baltimore County").
    "umbc": "baltimore county",                       # MD Baltimore County
    "east tennessee st": "east tenn",                 # East Tenn State
    # 2026-11-30 - the weekend's catches: 8 games Kalshi AND Pinnacle listed went unpaired on names alone
    # (pair_unused.jsonl 11-28/29, each confirmed on Kalshi's settled list). Pinnacle's spelling first;
    # where a part of it is also inside the long form, that part. Purdue Fort Wayne was a guess on 11-27
    # ("fort wayne"); Pinnacle writes IPFW, which shares nothing with it, so it follows the board.
    "cal state fullerton": "fullerton",               # CS Fullerton (scored 85)
    "uc irvine": "irvine",                            # Cal Irvine (84)
    "purdue fort wayne": "ipfw",                      # IPFW (37)
    "iu indy": "iu indianapolis",                     # IU Indianapolis (54)
    "umass": "massachusetts",                         # Massachusetts (44); the exact name beats Mass. Lowell
    "uic": "illinois chicago",                        # Illinois Chicago
    "southeast missouri st": "se missouri",           # SE Missouri State
    # 2026-12-04 - the week's catches (pair_unused.jsonl 11-30..12-04, each Discord-alerted). Pinnacle's
    # spelling, or a part of it also inside the long form. Pinnacle writes the UC campuses "Cal <campus>",
    # so Santa Barbara and Davis (not listed yet) get the campus alone, which pairs any spelling.
    "fdu": "fairleigh dickinson",                     # Fairleigh Dickinson (scored 26)
    "university at albany": "albany",                 # Albany NY (80)
    "hawai i": "hawaii",                              # Hawaii (92; Kalshi writes Hawai'i)
    "boston university": "boston u",                  # Boston U (60), also inside the long form
    "saint peter s": "peter s",                       # St Peter's (86)
    "liu": "long island",                             # Long Island (31)
    "uconn": "connecticut",                           # Connecticut (50); the exact name beats Central Conn.
    "uc riverside": "riverside",                      # Cal Riverside (88)
    "uc santa barbara": "santa barbara",
    "uc davis": "davis",
    # "NC St." has no 3-letter word, so the orientation audit could not confirm the pair the matcher made
    # (NC State v South Carolina, 12-01, cleared 15 runs running) - the gap UCF and Penn had on 11-27.
    "nc st": "nc state",
    # 2026-11-30, as above: a city / a state in other sports
    "kansas city": "umkc",                         # UMKC
    "louisiana": "ul lafayette"}                   # UL Lafayette
# ICE HOCKEY names, read by the hockey series ONLY (_canon_team) - "pelicans" is an NBA team, "malmo" and "lulea"
# football clubs. Kalshi writes the Finnish clubs with their city ("Lukko Rauma") where Pinnacle writes the club
# ("Lukko"), and containment runs one way (Kalshi's name inside Pinnacle's): of the games Pinnacle listed 12-11..12-18,
# 19 of 22 in Finland's SM Liiga and 6 of 7 in Sweden's SHL never paired, and no SKA St. Petersburg game ever had.
# Read 2026-12-16 from both venues' FULL team lists (Kalshi's public events; Pinnacle's guest /leagues/{id}/matchups,
# whose season outright names every club), so this covers whole leagues, not one round. A club missing here already
# pairs by containment (test_pair_hockey_names holds both lists).
_HOCKEY_ONLY_ALIASES = {
    # Finland - SM Liiga
    "hifk helsinki": "hifk",
    "hpk hameenlinna": "hpk",
    "jokerit helsinki": "jokerit",
    "jyp jyvaskyla": "jyp",
    "kalpa kuopio": "kalpa",
    "kookoo kouvola": "kookoo",
    "lahti pelicans": "pelicans",
    "lukko rauma": "lukko",
    "mikkelin jukurit": "jukurit",                    # "Mikkelin Jukurit" on a game, "Jukurit" on the outright
    "porin assat": "assat",
    "saipa lappeenranta": "saipa",
    "tampereen ilves": "ilves",
    "tappara tampere": "tappara",
    "tps turku": "tps",
    # Sweden - SHL
    "hv71": "hv 71",
    "linkoping hc": "linkoping",                      # Linkopings HC
    "lulea hockey": "lulea",
    "malmo redhawks": "malmo",                        # Malmo IF
    # Russia - KHL: "SKA Saint Petersburg" on Pinnacle. Not "ska", which is also inside "cska moscow".
    "ska st petersburg": "petersburg"}


def _canon(key: str) -> str:
    return _TEAM_ALIASES.get(key, key)


def _bb_alias(key: str) -> str:
    """_canon for a basketball name: the aliases minus the MLB-only ones, plus the basketball-only ones."""
    if key in _BB_ONLY_ALIASES:
        return _BB_ONLY_ALIASES[key]
    return key if key in _MLB_ONLY_ALIASES else _canon(key)


# NFL: Kalshi titles a game "CHI Bears vs GB Packers" - a city CODE plus the nickname - and neither "chi bears"
# nor "gb packers" is contained in Pinnacle's "Chicago Bears" / "Green Bay Packers", so the containment-only
# scheduled run paired 0 of 54 NFL markets (2026-10-09). The code is expanded to its city, making the key the
# full team name. NOT nickname-only: Pinnacle's "Football" sport lists college games too, and "panthers" +
# "eagles" is just as contained in "Pittsburgh Panthers vs Boston College Eagles" (a real ACC fixture, a day
# before the NFL slate) - the full name is unique where the nickname is not. Codes are the ones Kalshi's titles
# actually use (incl. its quirks JAC and NOLA; LA/NY cover both teams, the nickname separates them) plus the
# usual alternates. An unknown code leaves the key unchanged, which fails to pair rather than pairing wrong.
_NFL_CITY = {
    "ari": "arizona", "atl": "atlanta", "bal": "baltimore", "buf": "buffalo", "car": "carolina",
    "chi": "chicago", "cin": "cincinnati", "cle": "cleveland", "dal": "dallas", "den": "denver",
    "det": "detroit", "gb": "green bay", "hou": "houston", "ind": "indianapolis", "jac": "jacksonville",
    "jax": "jacksonville", "kc": "kansas city", "la": "los angeles", "lar": "los angeles",
    "lac": "los angeles", "lv": "las vegas", "mia": "miami", "min": "minnesota", "ne": "new england",
    "no": "new orleans", "nola": "new orleans", "ny": "new york", "nyg": "new york", "nyj": "new york",
    "phi": "philadelphia", "pit": "pittsburgh", "sea": "seattle", "sf": "san francisco", "tb": "tampa bay",
    "ten": "tennessee", "was": "washington", "wsh": "washington",
}


# Kalshi series that are 2-way winner markets (OT/shootout included) and so must never pair a 3-way line: every
# hockey and basketball series in the unified catalog - derived, so a series added to sports.py is covered too.
# A backstop: the catalog flags only soccer three_way today, and the EV bot's incomplete-book check rejects a
# home/away pair cut from a 3-way book (its prices sum well under 1).
# Cricket (2026-11-19) too: its catalog series are the limited-overs, 2-way ones; a 3-way (draw) line is a Test's.
# Esports (2026-11-19): a best-of-two can end 1-1, and Pinnacle prices that draw; Kalshi's market has two sides.
_TWO_WAY_ONLY = {s for k in ("icehockey", "basketball", "cricket", "esports") for s in sports_cfg.CATALOG[k].moneyline}


# Basketball (2026-10-22): Kalshi writes the club FORM ("BC AEK Athens", "Hapoel Holon BC", "SC Corinthians
# Paulista", "Stade Rochelais Basket", "Poitiers Basket 86", "Dubai Basketball") where Pinnacle writes the club
# ("AEK Athens", "Hapoel Holon", "Corinthians Paulista", "Stade Rochelais", "Poitiers", "BC Dubai"). On one day's
# board that was half of the listed-but-unpaired basketball games. These affixes come off the KALSHI side only,
# after the aliases (which win), and the core must still be CONTAINED in Pinnacle's name - for both teams of one
# game, in the league-filtered, sport-anchored catalog, at the ticker's start, then through the price gate.
_BB_SERIES = set(sports_cfg.CATALOG["basketball"].moneyline)
_HOCKEY_SERIES = set(sports_cfg.CATALOG["icehockey"].moneyline)      # its names: _HOCKEY_ONLY_ALIASES
_BB_PREFIX = {"bc", "kk", "sc", "ao", "ja", "alm", "bk", "cb", "pbc"}
_BB_SUFFIX = {"bc", "basket", "basketball", "basquete", "club"}


def _bb_core(key: str) -> str:
    """'bc aek athens' -> 'aek athens', 'poitiers basket 86' -> 'poitiers'. Never strips to nothing."""
    w = key.split()
    while len(w) > 1 and w[0] in _BB_PREFIX:
        w = w[1:]
    while len(w) > 1 and (w[-1] in _BB_SUFFIX or w[-1].isdigit()):
        w = w[:-1]
    return " ".join(w)


# ── CRICKET: men's and women's sides share their names on Pinnacle (2026-11-19) ────────────────────────────────
# Pinnacle names a women's side exactly like the men's ("Pakistan", "Adelaide Strikers") and says "Women" only in
# the LEAGUE ("Twenty20 International - Women", "Australia - Twenty20 Big Bash Women"; guest board 11-19), while
# Kalshi writes "Adelaide Strikers Women" and files women's matches under their own series. So the Kalshi name
# loses its "Women" (else it could never match), and every candidate game must sit in a league of the match's
# gender - else a men's market could take the women's game of the same two nations or clubs. The Hundred and the
# Big Bash play double-headers: same clubs, same day, the women's game a few hours before the men's.
_CRICKET_SERIES = set(sports_cfg.CATALOG["cricket"].moneyline) | {
    "KXTESTMATCH", "KXWTESTMATCH", "KXSSHIELDMATCH", "KXCOUNTYCHAMPMATCH", "KXT20CANADAMATCH", "KXT10MATCH",
    "KXWT10MATCH"}
_CRICKET_WOMEN = {"KXWT20MATCH", "KXWODIMATCH", "KXWHUNDREDMATCH", "KXWPLGAME", "KXWTESTMATCH", "KXWT10MATCH"}
_CRICKET_GENDER_WORDS = {"women", "womens", "w", "men", "mens"}


def _cricket_core(key: str) -> str:
    """'adelaide strikers women' -> 'adelaide strikers', 'northern districts men' -> 'northern districts'.
    Never strips to nothing ('w' alone stays)."""
    w = key.split()
    while len(w) > 1 and w[-1] in _CRICKET_GENDER_WORDS:
        w = w[:-1]
    return " ".join(w)


def _cricket_women(ticker: str, event_title: str) -> bool:
    """A women's match: its series says so, or Kalshi's event title does."""
    return ((ticker or "").split("-")[0].upper() in _CRICKET_WOMEN
            or "women" in _norm(event_title or "").split())


def _cricket_gender_ok(games, ticker: str, event_title: str):
    """Only the games in a Pinnacle league of the match's gender (cricket only; anything else passes untouched)."""
    if not games or (ticker or "").split("-")[0].upper() not in _CRICKET_SERIES:
        return games
    women = _cricket_women(ticker, event_title)
    return [g for g in games if ("women" in _norm(g.get("league_name") or "").split()) == women]


# ── ESPORTS: EXACT names once the affixes are off, never containment (2026-11-19) ─────────────────────────────────
# Kalshi titles a match "Team Spirit vs. Team Nemesis" / "Xtreme Gaming vs. GamerLegion" / "BIG vs. NIP" where
# Pinnacle lists "Spirit" v "Nemesis" / "Xtreme" v "GamerLegion" / "BIG" v "Ninjas In Pyjamas" (both boards 11-19).
# Containment, which pairs every other team sport, is unsafe here: an org's ACADEMY or second roster is the org's
# name plus a word ("Spirit Academy", "paiN Academy", "Falcons Force", "G2 Ares", "MOUZ NXT") and plays in the same
# tournaments, and "spirit" IS contained in "spirit academy". So both venues' names are cut to a CORE - without "team"
# / "the" in front or "team" / "gaming" / "esports" / "esport" / "clan" / "club" / "gg" behind - and an esports market
# pairs only when BOTH cores equal the game's two exactly. A name the strip cannot reach goes in _ESPORTS_ALIASES
# (core -> core). Nothing else is guessed: a miss stays unpaired and the run says why.
_ESPORTS_SERIES = set(sports_cfg.CATALOG["esports"].moneyline)
_ES_SPORTS = {"E SPORTS", "ESPORTS"}          # Pinnacle's name for sport 12 ("E Sports"), as the catalog carries it
_ES_PREFIX = {"team", "the"}
_ES_SUFFIX = {"team", "gaming", "esports", "esport", "clan", "club", "gg"}
_ESPORTS_ALIASES = {"nip": "ninjas in pyjamas",      # Kalshi "NIP" / Pinnacle "Ninjas In Pyjamas" (Stake Ranked, 11-19)
                    "navi": "natus vincere"}         # the org's own short name; both boards wrote it in full on 11-19


def _is_esports(ticker: str) -> bool:
    return (ticker or "").split("-")[0].upper() in _ESPORTS_SERIES


def _esports_core(key: str) -> str:
    """'team spirit' -> 'spirit', 'xtreme gaming' -> 'xtreme', 'hermine esports club' -> 'hermine', 'nip' -> 'ninjas in
    pyjamas'; 'spirit academy' stays 'spirit academy'. Takes a _norm()ed name; never strips to nothing."""
    w = (" " + key + " ").replace(" e sports ", " esports ").split()
    while len(w) > 1 and w[0] in _ES_PREFIX:
        w = w[1:]
    while len(w) > 1 and w[-1] in _ES_SUFFIX:
        w = w[:-1]
    core = " ".join(w)
    return _ESPORTS_ALIASES.get(core, core)


def _esports_index(book: dict) -> dict:
    """The catalog's E Sports games keyed by their two teams' CORES (see above). A same-start duplicate listing
    collapses to the canonical one, as in index_catalog."""
    out: dict = {}
    for games in book.values():
        for g in games:
            if (g.get("sport") or "").upper() not in _ES_SPORTS:
                continue
            cores = frozenset(_esports_core(k) for k in g["teams"])
            if len(cores) != 2:
                continue
            lst = out.setdefault(cores, [])
            twin = next((x for x in lst if x["start"] == g["start"]), None)
            if twin is None:
                lst.append(g)
            elif _better_listing(g, twin):
                lst[lst.index(twin)] = g
    return out


# ── TENNIS: THE SURNAMES FIND THE GAME, THE FULL NAMES HAVE TO AGREE WITH IT (2026-11-27) ─────────────────────────
# Kalshi titles a match by surnames ("Liu vs Li", "Shin vs Ho") and the matcher takes the Pinnacle game whose two
# names CONTAIN them, as plain substrings. A short surname sits inside other names, and one surname is often two
# players in the same week. An audit of every tennis pair since 2026-08-24 (pair_ledger.jsonl against the bot's own
# priced rows) found 7 rows on the WRONG match, all made that way, none of them traded:
#   - "li" inside "Maddison Inglis" (LIULIX), "ho" inside "Thomas Fancutt" (SHIHOX), "wang" inside "Mananchaya
#     Sawangkaew" (WANSUN);
#   - and Kalshi's player sharing only a surname with Pinnacle's: Meng Yi / Xing Dao Chen (HANCHE), Sohee / Onyu Choi
#     (SATCHO), Xing Dao / Yan Cheng Chen (CHEHAN), Tatjana Maria / Isabella Maria Serban (MARMAX), Jiumeng / Claire
#     Liu (LIULIX again).
# Two of them were women's markets on a MEN's game (HANCHE, SHIHOX), and three took a game that another Kalshi event
# had already paired correctly. The name audit passed every one (a shared surname is a shared name token), and the
# price gate passed every one it priced: the wrong match sat 0.09-0.22 from Kalshi (median), a right pair 0.00-0.02.
# So a tennis market now sees only the games that
#   1. sit in a league of its gender ("ITF Men" / "ATP" / "Challenger" vs "ITF Women" / "WTA"; a league naming neither
#      passes),
#   2. hold each of Kalshi's surnames as WHOLE words, in different players' names ("li" is not in "inglis"),
#   3. and when one of those games also agrees with Kalshi's FULL names (given names too), only that one.
# A row whose given names still CLASH with Kalshi's (the same surname, other first names) is either the same player
# under another rendering or another player, and the history has both, about evenly. Only the price can tell, so the
# price gate judges it on its own, tighter terms (price_validate's `tight`, HARDVEN_PAIR_CLASH_TOL, default 0.05) and
# clears it whenever it cannot (no price, a coin flip). Renderings seen on real pairs are in _GIVEN_VARIANTS.
_TENNIS_SERIES = set(sports_cfg.CATALOG["tennis"].moneyline)
_TENNIS_WOMEN = {"KXWTAMATCH", "KXITFWMATCH", "KXWTACHALLENGERMATCH"}
# Given names that are one name: transliterations and short forms, each seen on a real pair whose prices agreed at
# 0-2c (the audit above). A name agrees with every other name in its group, and only next to a shared surname.
_GIVEN_VARIANTS = tuple(frozenset(g) for g in (
    {"aleksandr", "alexander", "alexandr", "oleksandr", "sasha"},   # Shevchenko (ATP 11-12), Rozin (ITF 10-28)
    {"aleksandra", "alexandra", "oleksandra", "sasha"},
    {"pyotr", "petr", "piotr"},                                     # Nesterov (Challenger, 3 matches in Sep)
    {"yara", "yaroslava"},                                           # Bartashevich (ITF Women, 8 matches Sep-Nov)
    {"masha", "maria", "mariia", "mariya", "marija"},                # Lazarenko (ITF Women 09-08)
    {"menelaos", "melios"},                                          # Efstathiou (Challenger 11-10, 11-25)
    {"qian", "yingqun"},                                             # Sun (ITF 11-05)
))
# Name parts too common to tell two players apart on their own (pair_auto's _NAME_PARTICLES and the short ones).
_TENNIS_PARTICLES = {"da", "de", "di", "do", "du", "dos", "das", "del", "della", "dela", "van", "von", "der", "den",
                     "la", "le", "el", "al", "bin", "ben", "jr", "junior", "senior", "santos", "sousa", "silva"}


def _is_tennis(ticker: str) -> bool:
    return (ticker or "").split("-")[0].upper() in _TENNIS_SERIES


def _tennis_gender(league_name: str) -> str:
    """'W' / 'M' from a Pinnacle tennis league's name ('ITF Women Tianjin - R1', 'ATP Challenger Seoul -
    Qualifiers'), '' when it names neither (a team cup, an exhibition)."""
    w = _norm(league_name or "").split()
    if not w:
        return ""
    if "women" in w or "womens" in w or w[0] == "wta" or "billie" in w:
        return "W"
    if "men" in w or "mens" in w or w[0] in ("atp", "challenger") or "davis" in w:
        return "M"
    return ""


def _given_agree(a: str, b: str) -> bool:
    """Two given-name parts that can be one name: equal, an initial, a short form ('alex'/'alexander'), a spelling
    ('jazmin'/'jasmin', 'yury'/'yuri') or a known rendering (_GIVEN_VARIANTS)."""
    if a == b:
        return True
    s, l = sorted((a, b), key=len)
    if l.startswith(s) and (len(s) == 1 or len(s) >= 4):
        return True
    if any(a in g and b in g for g in _GIVEN_VARIANTS):
        return True
    return fuzz is not None and fuzz.ratio(a, b) >= 75


def _player_verdict(kalshi_name: str, pin_name: str) -> str:
    """Is Pinnacle's player Kalshi's? 'same', 'clash' (they share a surname but the given names differ: the same player
    rendered otherwise, or another one), 'none' (no common name part), '' (a name is missing)."""
    kt, pt = _norm(kalshi_name or "").split(), _norm(pin_name or "").split()
    if not kt or not pt:
        return ""
    shared = set(kt) & set(pt)
    if not shared:
        return "none"
    if len({t for t in shared if len(t) >= 3 and t not in _TENNIS_PARTICLES}) >= 2:
        return "same"             # a given name and a surname in common ('Maria Camila Osorio' / 'Maria Osorio Serrano')
    kr, pr = [t for t in kt if t not in shared], [t for t in pt if t not in shared]
    if not kr or not pr:
        return "same"             # one name inside the other ('Felipe Meligeni Alves' / '... Rodrigues Alves')
    if "".join(kr) == "".join(pr) or any(_given_agree(a, b) for a in kr for b in pr):
        return "same"             # 'Meng Yi' / 'Mengyi', 'Yara' / 'Yaroslava'
    return "clash"


def _words_in(part: str, name: str) -> bool:
    """A Kalshi title name ('li', 'andrade da silva') and Pinnacle's name are the same WHOLE words, one inside the
    other: the title's inside Pinnacle's, or Pinnacle's (two words or more) inside the title's - a title can carry the
    full name ('Joao Lucas Reis Da Silva', Pinnacle 'Joao Reis da Silva', 11-06). The matcher's own test took both
    directions and, as a plain substring, also 'li' inside 'inglis'; this one takes both, as words."""
    k, p = set(_norm(part or "").split()), set(_norm(name or "").split())
    return bool(k and p) and (k <= p or (len(p) >= 2 and p <= k))


def _tennis_view(book: dict, ticker: str, teams, outcome: str, opponent: str):
    """The board as a tennis market may see it (see TENNIS above) -> (view, refused), `view` shaped like `book`,
    `refused` = {team-set: why it is not in the view} for the games the surnames alone would have matched. `teams` is
    the title's two surnames as the matcher holds them, `outcome` / `opponent` Kalshi's two full names ('' unknown)."""
    parts = list(teams)
    if len(parts) != 2:
        return book, {}
    want = "W" if (ticker or "").split("-")[0].upper() in _TENNIS_WOMEN else "M"
    kept, refused = {}, {}
    for key, games in book.items():
        names = list(key)
        if len(names) != 2:
            continue
        gs = [g for g in games if (g.get("sport") or "").upper() == "TENNIS"]
        if not gs:
            continue
        straight = _words_in(parts[0], names[0]) and _words_in(parts[1], names[1])
        crossed = _words_in(parts[0], names[1]) and _words_in(parts[1], names[0])
        if not (straight or crossed):
            # what plain containment (the matcher's own test) would have taken: say why it is not taken now, on the
            # way of lining the surnames up that has the most whole-word fits ('liu' -> 'claire liu', 'li' -> 'inglis')
            ways = [w for w in (((parts[0], names[0]), (parts[1], names[1])), ((parts[0], names[1]), (parts[1], names[0])))
                    if all(p in n for p, n in w)]
            if ways:
                w = max(ways, key=lambda w: sum(_words_in(p, n) for p, n in w))
                inside = next(((p, n) for p, n in w if not _words_in(p, n)), None)
                refused[key] = (f"'{inside[0]}' is only inside '{inside[1]}', not a name of its own" if inside
                                else "Kalshi's surnames are not whole names there")
            continue
        g_ok = [g for g in gs if _tennis_gender(g.get("league_name") or "") in ("", want)]
        if not g_ok:
            refused[key] = (f"a {'men' if want == 'W' else 'women'}'s league ({gs[0].get('league_name') or '?'}) for "
                            f"a {'women' if want == 'W' else 'men'}'s market")
            continue
        # Kalshi's two full names against the two players, lined up by the surname each carries
        ways = ([(names[0], names[1])] if straight else []) + ([(names[1], names[0])] if crossed else [])
        best = None                            # (rank, (verdict, kalshi, pinnacle) per side)
        for po, pp in ways:
            for k_a, k_b in ((outcome, opponent), (opponent, outcome)):
                if not k_a or not any(_words_in(p, k_a) and _words_in(p, po) for p in parts):
                    continue                   # k_a's surname is not the one Pinnacle's `po` carries
                sides = ((_player_verdict(k_a, po), k_a, po), (_player_verdict(k_b, pp), k_b, pp))
                vs = (sides[0][0], sides[1][0])
                rank = 0 if "none" in vs else 1 if "clash" in vs else 2
                if best is None or rank > best[0]:
                    best = (rank, sides)
        if best and best[0] == 0:
            _, k, p = next(s for s in best[1] if s[0] == "none")
            refused[key] = f"Kalshi's '{k}' shares no name with Pinnacle's '{p}'"
            continue
        # Kalshi's full names unknown or not placeable on this game: the surnames alone, as before (rank 1)
        kept[key] = (best[0] if best else 1, best, g_ok)
    if any(r == 2 for r, _, _ in kept.values()):              # a game that names Kalshi's players: only those
        for key in [k for k, (r, _, _) in kept.items() if r != 2]:
            _, b, _ = kept.pop(key)
            clash = next((s for s in b[1] if s[0] == "clash"), None) if b else None
            refused[key] = ("another game names Kalshi's players" + (f"; here '{clash[1]}' meets '{clash[2]}', only "
                            f"the surname in common" if clash else ""))
    return {k: gs for k, (_, _, gs) in kept.items()}, refused


def _name_tok3(x: str) -> set:
    """The name tokens of 3+ letters that the side checks compare (digits and short words dropped). Accents are FOLDED
    (_norm) as everywhere else in the matcher: cutting the letter out instead made Kalshi's "Skellefte\u00e5" the word
    "skellefte", which Pinnacle's "Skelleftea AIK" does not contain (2026-12-16)."""
    return {w for w in re.sub(r"[^a-z ]", " ", _norm(x)).split() if len(w) >= 3}


def _names_agree(ticker: str, kalshi_name: str, pin_name: str) -> bool:
    """Do Kalshi's outcome and a Pinnacle selection name the same competitor? A shared 3+ letter name token, as
    always - and for esports the exact core the pairing matched on, because a token test both fails real pairs ("OG",
    "G2", "T1", "M80" have no such token; "NIP" shares none with "Ninjas In Pyjamas") and passes an academy for its
    first team."""
    if _is_esports(ticker):
        return bool(kalshi_name and pin_name) and _esports_core(_norm(kalshi_name)) == _esports_core(_norm(pin_name))
    if _is_tennis(ticker):
        # TENNIS (2026-11-27): the player test the matcher uses. A surname-only match ('clash') names the same SIDE -
        # whether it is the same player the price gate decides (see TENNIS above) - and a two-letter name counts:
        # 'Yi Li' has no 3-letter part, so the token test read a right row as pointing at the opponent.
        return _player_verdict(kalshi_name, pin_name) in ("same", "clash")
    if (ticker or "").split("-")[0].upper() in _HOCKEY_SERIES:
        # HOCKEY (2026-12-16): the matcher's own containment, read against the token's raw name. A shared word is the
        # wrong test both ways. Too strict: "Farjestad" is not the word "Farjestads", so the orientation audit cleared
        # a game the matcher had paired right, every run. Too loose: "New York R" shares "new" and "york" with the
        # Islanders too, so nothing settled the sides of an even Rangers v Islanders game and the price gate could
        # have swapped them. The whole Kalshi name inside the token's name answers both.
        k = _canon_team(_norm(kalshi_name), ticker)
        return bool(k) and k in _book_name(pin_name)
    if _name_tok3(kalshi_name) & _name_tok3(pin_name):
        return True
    # BASKETBALL: AN ALIAS IS EVIDENCE TOO (2026-11-27). Kalshi's "UCF" / "Penn" share no name token with Pinnacle's
    # "Central Florida" / "Pennsylvania", so the orientation audit cleared rows the matcher had paired RIGHT through
    # an alias, and both games went unpaired. An alias is a curated statement that two names are one school: agree
    # when the outcome HAS one and its whole target is inside the token's raw name - the matcher's own containment,
    # read against the raw catalog. The whole target, not a shared token: "texas san antonio" (UTSA) shares "texas"
    # with Texas, and must not agree with it.
    if (ticker or "").split("-")[0].upper() in _BB_SERIES:
        k = _norm(kalshi_name)
        a = _bb_alias(k)
        return bool(k) and a != k and a in _book_name(pin_name)
    return False


def _canon_team(key: str, ticker: str) -> str:
    """_canon, plus the KXNFLGAME-only "<code> <nickname>" -> "<city> <nickname>" expansion, the basketball
    club-affix strip above, the hockey clubs, the cricket gender word and the esports core. Used for the YES outcome
    too, so it always lands on the same form as its team."""
    series = (ticker or "").split("-")[0].upper()
    if series in _ESPORTS_SERIES:
        return _esports_core(key)
    if series in _CRICKET_SERIES:
        return _canon(_cricket_core(key))
    if series in _BB_SERIES:
        aliased = _bb_alias(key)
        return aliased if aliased != key else _bb_core(key)
    if series in _HOCKEY_SERIES:
        return _HOCKEY_ONLY_ALIASES.get(key) or _canon(key)
    if series == "KXNFLGAME":
        code, _, nick = key.partition(" ")
        city = _NFL_CITY.get(code)
        if city and nick:
            return f"{city} {nick}"
    return _canon(key)


def _pick_yes_team(outcome: str, team_keys, ticker: str):
    """_pick_book_team, plus one tie-break for basketball.

    FLORIDA vs FLORIDA STATE (2026-11-10). In college basketball one school's name is often inside the other's
    (Arizona / Northern Arizona, Iowa / Iowa State), so containment scores the two sides within the refusal
    margin and both markets of the game went unpaired. An EXACT name is the strongest evidence there is: when the
    outcome equals one Pinnacle team and only that one, it is that team. The mirror assertion in main() still
    checks that the game's other market lands on the other side."""
    keys = list(team_keys)
    if _is_esports(ticker):                  # the exact core the game was matched on, or nothing
        hits = [k for k in keys if _esports_core(k) == outcome]
        return hits[0] if len(hits) == 1 else None
    got = _pick_book_team(outcome, keys)
    if not got and (ticker or "").split("-")[0].upper() in _BB_SERIES and sum(k == outcome for k in keys) == 1:
        got = outcome
    return got


# ── league URL (for the browser-WS tab manager: open one tab per gap league) ────
def _slugify(s: str) -> str:
    """Pinnacle URL slug from a display name: strip accents (their name field is already ASCII-folded, e.g.
    'Bastad' for Båstad), collapse every non-alphanumeric run to a single hyphen, lowercase. VERIFIED against
    the live site: 'ATP Bastad - R16' → 'atp-bastad-r16', 'ITF Men Uriage - R16' → 'itf-men-uriage-r16'."""
    s = unicodedata.normalize("NFKD", s or "").encode("ascii", "ignore").decode("ascii")
    return re.sub(r"[^a-zA-Z0-9]+", "-", s).strip("-").lower()


def _league_url(sport: str, league_name: str) -> str:
    """Pinnacle matchups-board URL for a league — '/en/{sport}/{league}/matchups/'. Navigating a tab here makes
    the page subscribe that league's WS (LEAGUE-scoped topics matchups/reg/lg/{lid}/…), which is how the tab
    manager gives the reader full-slate coverage. Empty string if either name is missing (no URL written)."""
    sp, lg = _slugify(sport), _slugify(league_name)
    return f"https://www.pinnacle.bet/en/{sp}/{lg}/matchups/" if (sp and lg) else ""


# ── ISO-8601 UTC start_time (vs bookmaker's "YYYYMMDDHH:MM:SS") ─────────────────
def _pin_dt(start: str):
    """Pinnacle start_time '2026-06-25T16:10:00Z' → naive UTC datetime; None if unparseable."""
    if not start:
        return None
    try:
        dt = datetime.fromisoformat(start.strip().replace("Z", "+00:00"))
    except ValueError:
        return None
    return dt.astimezone(timezone.utc).replace(tzinfo=None) if dt.tzinfo else dt


def _date_close(kalshi_settlement: str, pin_start: str, days: int = 1) -> bool:
    """Guard same-teams-different-day mispairs (Kalshi '2026-06-25' vs Pinnacle ISO start); allow ±days for
    venue TZ slop; unparseable → don't block. ISO-aware mirror of pair_auto._date_close."""
    try:
        kd = datetime.strptime((kalshi_settlement or "")[:10], "%Y-%m-%d").date()
    except ValueError:
        return True
    pd = _pin_dt(pin_start)
    return True if pd is None else abs((kd - pd.date()).days) <= days


def index_catalog(selections: list[dict]) -> dict:
    """{ frozenset({teamA_key, teamB_key}) : [game, ...] } grouped by Pinnacle matchupId (2nd id segment).

    A team-set keeps EVERY game (an MLB doubleheader = same teams, two start times) so _pick_game can pick
    the one closest to the Kalshi ticker time. A same-start duplicate listing collapses to the canonical one
    via _better_listing. The soccer draw leg is detected by the 'draw' designation."""
    games: dict[str, dict] = {}
    for s in selections:
        sid = s.get("selection_id", "")
        gid = _game_id(sid)
        if not gid:
            continue
        g = games.setdefault(gid, {"start": (s.get("start_time") or ""), "three_way": False,
                                   "teams": {}, "draw": None, "league": _league_id(sid),
                                   "sport": (s.get("sport") or ""),
                                   "league_name": (s.get("league") or "")})   # display name → URL slug
        if s.get("three_way"):
            g["three_way"] = True
        name = s.get("selection_name", "")
        if _designation(sid) == "draw" or _norm(name) == "draw":
            g["draw"] = sid
        else:
            g["teams"][_book_name(name)] = sid
    out: dict = {}
    for g in games.values():
        if len(g["teams"]) != 2:
            continue
        lst = out.setdefault(frozenset(g["teams"].keys()), [])
        twin = next((x for x in lst if x["start"] == g["start"]), None)   # same game listed twice?
        if twin is None:
            lst.append(g)                            # different start = different game → keep both
        elif _better_listing(g, twin):
            lst[lst.index(twin)] = g
    return out


def _pick_game(games: list, entry: dict, time_tol_sec: float):
    """From the Pinnacle games sharing a team-set, pick the one matching the Kalshi market's date/time.

    When the Kalshi ticker carries a game TIME (all baseball / most team sports), that time is AUTHORITATIVE:
    take the closest start, but ONLY if within time_tol — else None. This rejects the NEXT-DAY game in a daily
    series (same teams ~24h apart): Pinnacle lists only the near game, and the ±1-day date guard alone would
    wrongly let tomorrow's Kalshi ticker grab today's Pinnacle game (the KBO/NPB June-27→June-26 mispair).
    Doubleheaders still work — two same-day starts, the ticker time picks the right one. Tickers with NO time
    (combat/tennis, listed by date only) fall back to the closest date within ±1 day."""
    if not games:
        return None
    kdt = _kalshi_dt(entry)
    if kdt is not None:
        scored = [(abs((pd - kdt).total_seconds()), g) for g in games if (pd := _pin_dt(g.get("start", "")))]
        if not scored:
            return None
        diff, best = min(scored, key=lambda x: x[0])
        return best if diff <= time_tol_sec else None
    sd = entry.get("settlement_date", "")
    cands = [g for g in games if _date_close(sd, g.get("start", ""), days=1)]
    if not cands:
        return None

    def _ddiff(g: dict) -> int:
        pd = _pin_dt(g.get("start", ""))
        try:
            kd = datetime.strptime(sd[:10], "%Y-%m-%d").date()
        except ValueError:
            return 99
        return abs((kd - pd.date()).days) if pd else 99
    return min(cands, key=_ddiff)


_MONTHS = {m: i for i, m in enumerate(("JAN", "FEB", "MAR", "APR", "MAY", "JUN", "JUL", "AUG", "SEP", "OCT", "NOV",
                                        "DEC"), 1)}


def _ticker_day(ticker: str):
    """The match date a Kalshi ticker carries (KXITFMATCH-26NOV18ABCDEF -> 2026-11-18 12:00, naive UTC), else None."""
    m = re.search(r"-(\d{2})([A-Z]{3})(\d{2})", ticker or "")
    if not m or m.group(2) not in _MONTHS:
        return None
    try:
        return datetime(2000 + int(m.group(1)), _MONTHS[m.group(2)], int(m.group(3)), 12, 0)
    except ValueError:
        return None


def _name_tokens(name: str) -> set:
    return {w for w in re.sub(r"[^a-z ]", " ", _norm(name or "")).split() if len(w) >= 3}


def board_misses(pairs: list, book: dict, filled_now: set, unmatched: list, released: set,
                 refused: dict | None = None) -> list:
    """TENNIS EVENTS PINNACLE'S BOARD LISTS THAT THIS RUN LEFT UNPAIRED (2026-11-18).

    The EV bot can only see a match in play that the pair file holds, so a match Pinnacle lists and the pairer
    misses is invisible downstream - the in-play watch (KalshiEvBot/InPlayWatch.cs) checks every PAIRED match, and
    this is its other half. Independent of the matcher on purpose: a SURNAME check against the whole tennis board
    (each Kalshi player's last name - the event title carries surnames - in a different one of the board game's
    two names, start within 36h of the ticker's date), so a matcher bug cannot hide its own misses. Every event
    with NO paired market at the end of the run (a 2-way fills one market by design) is checked; each hit is
    returned with why the run left it: the matcher's own UNMATCHED reason, "paired then cleared later in this run"
    (price gate / name audit / mirror check), or the 12h age cap. The bot alerts on these during a session.

    `refused` (2026-11-27) = {event_id: {matchup_id: why}}, the games this run turned down for an event ON PURPOSE - a
    league of the other gender, or a player who only shares a surname and whose prices disagree (see TENNIS). Those are
    another match, not a miss, and are skipped; this check's own surname search finds them just as the matcher did."""
    by_event: dict = {}
    for e in pairs:
        tk = e.get("kalshi_ticker") or ""
        if "TENNIS" in {s.upper() for s in _expected_sports(tk)}:
            by_event.setdefault(e.get("event_id") or tk, []).append(e)
    idx: dict = {}
    for games in book.values():
        for g in games:
            if (g.get("sport") or "").upper() != "TENNIS" or len(g.get("teams") or {}) != 2:
                continue
            for name in g["teams"]:
                for t in _name_tokens(name):
                    idx.setdefault(t, []).append(g)
    why_by: dict = {}
    for u in unmatched:
        parts = u.split()
        if parts:
            why_by.setdefault(parts[0], u)
    out = []
    for ev, rows in by_event.items():
        if any(r.get("hardven_yes_token") and r.get("hardven_no_token") for r in rows):
            continue                                          # paired (or kept): the bot watches it
        key = next((k for k in (kalshi_key(r) for r in rows) if k), None)
        if not key or key[2] or len(key[1]) != 2:
            continue
        players = sorted(key[1])
        sur = [(_norm(p).split() or [""])[-1] for p in players]
        if not all(len(s) >= 3 for s in sur):
            continue
        day = next((d for d in (_ticker_day(r.get("kalshi_ticker") or "") for r in rows) if d), None)
        cands, seen = [], set()
        for g in idx.get(sur[0], []):
            if id(g) in seen:
                continue
            seen.add(id(g))
            toks = [_name_tokens(n) for n in g["teams"]]
            if not ((sur[0] in toks[0] and sur[1] in toks[1]) or (sur[0] in toks[1] and sur[1] in toks[0])):
                continue
            st = _pin_dt(g.get("start") or "")
            if day and st and abs((st - day).total_seconds()) > 36 * 3600:
                continue
            if _game_id(next(iter(g["teams"].values()), "")) in (refused or {}).get(ev, {}):
                continue                                      # turned down on purpose: another match
            cands.append((abs((st - day).total_seconds()) if (day and st) else 0, g))
        if not cands:
            continue
        g = min(cands, key=lambda c: c[0])[1]
        tks = sorted(r.get("kalshi_ticker") or "" for r in rows)
        why = ("paired by this run's matcher, then cleared later in it (price gate / name audit / mirror check)"
               if any(t in filled_now for t in tks)
               else "released by the 12h age cap" if any(t in released for t in tks)
               else next((why_by[t] for t in tks if t in why_by), "not attempted by the matcher this run"))
        out.append({"event_id": ev, "tickers": tks, "kalshi": rows[0].get("event_title") or "", "players": players,
                    "board": {"token": next(iter(g["teams"].values())), "league": g.get("league_name") or "",
                              "start": g.get("start") or "", "names": sorted(g["teams"])},
                    "why": why})
    return out


# ── TEAM-SPORT GAMES ON PINNACLE'S BOARD THAT NO ROW PAIRED (2026-11-27) ──────────────────────────────────────────
# board_misses works from KALSHI's side: a surname search per unpaired tennis event. For leagues Kalshi lists IN
# FULL - college and pro basketball, the NFL, MLB - the other direction is sharper: every game Pinnacle prices there
# is on Kalshi too, so a board game that no row points at is a miss whatever the cause. On 11-27 this direction found
# all four college misses at once (a name Pinnacle writes differently, two rows the orientation audit cleared, an MLB
# alias renaming a college) where the run's own log had them among ~50 "not on Pinnacle's board" lines - games
# Pinnacle had simply not listed yet, which this check never reports (it starts from the board).
# Hockey since 2026-12-16: 27 of the first 46 European games Pinnacle listed went unpaired and nothing said so.
_UNUSED_SPORTS = {"BASKETBALL", "FOOTBALL", "BASEBALL", "HOCKEY"}
# A daily special listed as a two-team game (NHL "Home Goals" v "Away Goals", units "Daily Total"), not a game.
_NOT_A_GAME = {"home goals", "away goals"}


def _ledger_games(path) -> tuple:
    """(game ids, two-name sets) of every game pair_ledger.jsonl ever recorded a mapping into. The ID does the work:
    the tokens usually sit on ONE row per game, so only a game whose two markets were both recorded (each names its
    own side, `stored_name`) yields a name pair - 53 of 28,348 games on 2026-11-30. All 16 finished games the weekend
    flagged matched by id. Missing or unreadable file -> empty sets (the caller then behaves as before). Never
    raises."""
    ids, names = set(), {}
    try:
        with open(path, encoding="utf-8") as fh:
            for line in fh:
                try:
                    r = json.loads(line)
                except Exception:
                    continue
                for k in ("yes_token", "no_token"):
                    if (gid := _game_id(r.get(k) or "")):
                        ids.add(gid)
                gid = _game_id(r.get("yes_token") or "")
                if gid and r.get("stored_name"):
                    names.setdefault(gid, set()).add(r["stored_name"])
    except Exception:
        pass
    return ids, {frozenset(v) for v in names.values() if len(v) == 2}


def board_unused(pairs: list, book: dict, filled_now: set, unmatched: list, now=None, ever_paired=None) -> list:
    """Every 2-team game in _UNUSED_SPORTS on the board that no row of the pair file names (by matchup id, or by the
    two names a row resolved to - an in-play listing has its own id), with the nearest Kalshi event (both teams'
    names scored with the matcher's _team_sim, the ticker's date within a day of the start) and why it is unpaired.
    With `now` (naive UTC), only games starting from 12h before it to 36h after it.

    `ever_paired` = _ledger_games(): a game that has STARTED and was paired by an earlier run is left out. Kalshi
    closes a game's market at the final whistle and the scaffold drops it, while Pinnacle keeps the game on its board
    for a while, so every finished game used to read as a miss: the 2026-11-29 21:05 run sent 8 such games to Discord
    (Quinnipiac v Yale, both NFL games...), each paired hours before its start. A game that lost its pair BEFORE the
    start is still reported."""
    led_ids, led_sets = ever_paired if ever_paired else (set(), set())
    used_ids, used_sets = set(), set()
    for e in pairs:
        for k in ("hardven_yes_token", "hardven_no_token"):
            if (gid := _game_id(e.get(k) or "")):
                used_ids.add(gid)
        if e.get("hardven_yes_name") and e.get("hardven_no_name"):
            used_sets.add(frozenset((e["hardven_yes_name"], e["hardven_no_name"])))
    events: dict = {}
    for e in pairs:
        tk = e.get("kalshi_ticker") or ""
        if {s.upper() for s in _expected_sports(tk)} & _UNUSED_SPORTS:
            events.setdefault(e.get("event_id") or tk, []).append(e)
    # ONLY LEAGUES WE PAIR (2026-11-27, the first live run): football is walked IN FULL (no PINNACLE_LEAGUES entry),
    # so Pinnacle's college football came in with the NFL, and with no Kalshi college-football series allowed every
    # one of its 52 games read as a miss - and went to Discord. A league counts when a row of the file is paired in
    # it, or when its name matches the PINNACLE_LEAGUES pattern of a series the file holds (in that series' sport),
    # so a league whose every game failed to pair - the case worth an alert most - is still watched.
    ours_ids = {_league_id(t) for e in pairs for t in (e.get("hardven_yes_token") or "",) if t.count(":") == 2}
    pats = []
    for s in {(e.get("kalshi_ticker") or "").split("-")[0].upper() for e in pairs}:
        if s in sports_cfg.PINNACLE_LEAGUES:
            pats.append((sports_cfg.PINNACLE_LEAGUES[s], {x.upper() for x in _expected_sports(s)}))

    def ours(g: dict) -> bool:
        if g.get("league") in ours_ids:
            return True
        sp = (g.get("sport") or "").upper()
        return any(sp in sps and sports_cfg.league_wanted(g.get("league_name") or "", p) for p, sps in pats)
    why_by: dict = {}
    for u in unmatched:
        if u.split():
            why_by.setdefault(u.split()[0], u)
    out = []
    for games in book.values():
        for g in games:
            if (g.get("sport") or "").upper() not in _UNUSED_SPORTS or len(g.get("teams") or {}) != 2 or not ours(g):
                continue
            if _NOT_A_GAME & set(g["teams"]):
                continue
            if frozenset(g["teams"]) in used_sets or any(_game_id(t) in used_ids for t in g["teams"].values()):
                continue
            st = _pin_dt(g.get("start") or "")
            if now and not (st and -12 * 3600 <= (st - now).total_seconds() <= 36 * 3600):
                continue                              # a later week's NFL line Kalshi has not listed yet is no miss
            if (now and st and st <= now and (frozenset(g["teams"]) in led_sets
                                              or any(_game_id(t) in led_ids for t in g["teams"].values()))):
                continue                              # paired before it started: Kalshi closing it is no miss
            b1, b2 = sorted(g["teams"])
            best, best_rank, best_s = None, None, -1
            for ev, rows in events.items():
                key = next((k for k in (kalshi_key(r) for r in rows) if k), None)
                if not key or key[2] or len(key[1]) != 2:
                    continue
                tk0 = rows[0].get("kalshi_ticker") or ""
                day = _ticker_day(tk0)
                if day and st and abs((st - day).total_seconds()) > 36 * 3600:
                    continue
                # Both teams' scores summed, on the folded names AND the raw ones: a fold can be the fault (the MLB
                # "oakland" alias turned a college into "athletics"), and the diagnosis must still find the game.
                s = 0
                for k1, k2 in (sorted(key[1]), sorted(_canon_team(t, tk0) for t in key[1])):
                    s = max(s, _team_sim(k1, b1) + _team_sim(k2, b2), _team_sim(k1, b2) + _team_sim(k2, b1))
                rank = (s, -(abs((st - day).total_seconds()) if (day and st) else 0))
                if best_rank is None or rank > best_rank:
                    best, best_rank, best_s = (ev, rows), rank, s
            kalshi, why = "", "Kalshi lists no game of these teams near this one"
            if best and best_s >= 100:                # one team clean, or both close
                ev, rows = best
                tks = sorted(r.get("kalshi_ticker") or "" for r in rows)
                kalshi = rows[0].get("event_title") or ev
                why = ("paired by this run's matcher, then cleared later in it (orientation audit / price gate / "
                       "mirror check)" if any(t in filled_now for t in tks)
                       else next((why_by[t] for t in tks if t in why_by), "not attempted by the matcher this run"))
            out.append({"game": _game_id(next(iter(g["teams"].values()))), "sport": g.get("sport") or "",
                        "board": {"names": [b1, b2], "league": g.get("league_name") or "", "start": g.get("start") or ""},
                        "kalshi": kalshi, "kalshi_event": best[0] if (best and kalshi) else "",
                        "score": best_s if kalshi else None, "why": why})
    return out


def _unused_alert(unused: list, state_path: Path, now_iso: str) -> None:
    """ONE Discord line per run for board games not alerted before (state: pair_unused_alerted.json, game id ->
    first alert, kept 4 days). HARDVEN_PAIR_UNUSED_ALERT=0 = off; no DISCORD_WEBHOOK_URL = off. Never raises."""
    if (os.environ.get("HARDVEN_PAIR_UNUSED_ALERT", "1") or "1").strip() in ("0", "false", "no"):
        return
    if not (os.environ.get("DISCORD_WEBHOOK_URL") or "").strip():
        return
    try:
        seen = json.loads(state_path.read_text(encoding="utf-8")) if state_path.exists() else {}
    except Exception:
        seen = {}
    now = _pin_dt(now_iso)
    seen = {k: v for k, v in seen.items() if (d := _pin_dt(v)) and now and (now - d).total_seconds() < 4 * 86400}
    new = [u for u in unused if u["game"] and u["game"] not in seen]
    if new:
        lines = []
        for u in new[:10]:
            w = u["why"]
            if "best leg" in w:
                m = re.search(r"best leg (\d+)", w)
                w = f"a name differs (best leg {m.group(1) if m else '?'})"
            elif "cleared later" in w:
                w = "matched, then cleared by the side/price checks"
            pretty = [" ".join(w.upper() if (len(w) == 2 and w != "st") else w.capitalize() for w in n.split())
                      for n in u["board"]["names"]]
            lines.append(f"• {' v '.join(pretty)} ({u['board']['start'][5:16].replace('T', ' ')}"
                         f" UTC) - " + (f"Kalshi '{u['kalshi']}': {w}" if u["kalshi"] else w))
        more = f"\n…and {len(new) - 10} more" if len(new) > 10 else ""
        msg = (f"🏀 **Pairing: {len(new)} game(s) on Pinnacle's board have no Kalshi pair** (a missed pair, not a "
               f"wrong one - usually a team name to alias in pair_pinnacle.py; pair_unused.jsonl)\n"
               + "\n".join(lines) + more)
        try:
            import asyncio
            from notify import Notifier
            ok = asyncio.run(Notifier("pairing").send(msg))
        except Exception as ex:
            ok = False
            print(f"[PAIR] unpaired-board alert not sent ({type(ex).__name__}: {ex})")
        if not ok:
            return                              # not recorded as sent: the next run tries again
        for u in new:
            seen[u["game"]] = now_iso
    try:
        state_path.write_text(json.dumps(seen), encoding="utf-8")
    except Exception:
        pass


def _sidecar_evidence(sidecar: str, sid: str, probe: dict, timeout: float = 3.0) -> dict:
    """What the running sidecar holds for a KEPT token right now (GET /debug/redirect, read-only): the old matchup
    as cached, its live replacement if linked, and where the in-play redirect would send the bot. {} when not
    asked, {"error": ...} when the call failed - after one failure the rest of the run does not try again."""
    if not sid or not probe.get("ok"):
        return {}
    try:
        import urllib.parse
        import urllib.request
        url = f"{sidecar.rstrip('/')}/debug/redirect?sid={urllib.parse.quote(sid, safe=':')}"
        with urllib.request.urlopen(url, timeout=timeout) as r:
            j = json.loads(r.read().decode("utf-8"))
    except Exception as ex:
        probe["ok"] = False
        return {"error": type(ex).__name__}
    par, link, tgt = j.get("parent") or {}, j.get("parentid_link") or {}, j.get("redirect_target") or {}
    return {"parent_cached": bool(par), "parent_status": par.get("status"),
            "parent_cutoff_in_s": par.get("cutoff_in_s"),
            "parent_last_push_s": (j.get("parent_meta") or {}).get("last_push_s"),
            "parent_names": (j.get("parent_meta") or {}).get("names"),
            "live_child": link.get("child"), "child_is_replacement": link.get("is_replacement"),
            "child_last_push_s": (link.get("child_meta") or {}).get("last_push_s"),
            "redirect": j.get("redirect"), "target_live": tgt.get("live") if tgt else None,
            "target_status": tgt.get("status") if tgt else None}


def _names_from_evidence(e: dict, evd: dict):
    """(yes_name, no_name) for a kept row that has lost its names, from the SIDECAR's own record of the matchup
    (its participants, keyed home/away like the tokens). None unless both sides resolve, differ, and the YES side
    shares a name token with the Kalshi outcome - a row is never named on a guess (the redirect would then follow
    the wrong player)."""
    names = (evd or {}).get("parent_names") or {}
    yn = names.get(_designation(e.get("hardven_yes_token") or ""))
    nn = names.get(_designation(e.get("hardven_no_token") or ""))
    if not (yn and nn) or yn == nn:
        return None
    if not _names_agree(e.get("kalshi_ticker") or "", e.get("kalshi_outcome") or e.get("outcome") or "", yn):
        return None
    return _book_name(yn), _book_name(nn)


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--sidecar", default=os.environ.get("HARDVEN_SIDECAR_URL", "http://127.0.0.1:8787"))
    ap.add_argument("--pairs", default=str(Path(__file__).resolve().parent.parent / "cross_pairs.json"))
    ap.add_argument("--write", action="store_true", help="write the file (default = dry-run preview)")
    ap.add_argument("--both", action="store_true", help="also fill the 2-way mirror market (default: one)")
    ap.add_argument("--fuzzy", action="store_true",
                    help="also accept sub-100 spelling/word-order variants (clean containment matches don't "
                         "need it); fuzzy-matched pairs are tagged 'fuzzy':true for re-verify before M1")
    ap.add_argument("--fuzzy-threshold", type=int, default=85,
                    help="min per-team score (0-100) for a --fuzzy match — BOTH teams must clear it (default 85)")
    ap.add_argument("--no-price-gate", action="store_true",
                    help="skip the price-consistency gate (rejects wrong-game pairs + fixes inverted sides)")
    ap.add_argument("--price-tol", type=float, default=0.25,
                    help="price-gate tolerance 0-1: Pinnacle vs Kalshi win-prob must agree within this (default 0.25)")
    ap.add_argument("--time-tol-hours", type=float, default=3.0,
                    help="doubleheader: the Pinnacle game's start must be within this many hours of the Kalshi "
                         "ticker time (default 3)")
    ap.add_argument("--no-league-anchor", action="store_true",
                    help="skip the league/sport anchor (match across all sports)")
    ap.add_argument("--catalog-timeout", type=float,
                    default=float(os.environ.get("HARDVEN_CATALOG_TIMEOUT", "600")),
                    help="seconds to wait for /catalog (default 60)")
    args = ap.parse_args()

    if fuzz is None:
        print("[PAIR] WARNING: rapidfuzz not installed — only EXACT team-set matches will work, and a Kalshi "
              "city ('Kansas City') never equals a Pinnacle full name ('Kansas City Royals'). "
              "Install it:  pip install rapidfuzz")

    cat = fetch_catalog(args.sidecar, args.catalog_timeout)
    # AN EMPTY CATALOG IS "CANNOT KNOW", NEVER "NOTHING EXISTS". The retire step below strips the tokens
    # from every row whose matchup the catalog no longer lists — correct when a match has been pulled,
    # catastrophic when the catalog is empty because the venue is down: then EVERY row is "no longer
    # listed", every token goes, `retired > 0` satisfies the write condition, and the pair file the bot
    # hot-reloads is 260 rows with nothing to price. Observed 2026-09-14 12:01: Pinnacle in maintenance,
    # GUEST GET /sports/33/leagues -> HTTP 503, "[PAIR] wrote 0 filled pair(s)", and the lifecycle then
    # logged "no paired matchups found" for the rest of the day. Refuse before touching anything; the
    # scheduler treats a non-zero exit as a failed step and the previous file stands.
    if not cat:
        print("[PAIR] *** /catalog returned NO selections — venue down or sidecar not loaded. REFUSING to "
              "touch the pair file (an empty catalog would retire every existing pair). Nothing written. ***")
        sys.exit(2)
    book = index_catalog(cat)
    es_book = _esports_index(book)          # esports matches by exact team-name cores (see _ESPORTS_SERIES)

    # From the SAME catalog fetch: leagueId -> (sport, league name) for the tab-manager URL, and
    # matchupId -> ISO start_time so the tab manager can rank gaps by SOONEST game start (near-term games get
    # the dedicated live-WS tabs; the rest ride the roving tail tab).
    lid_meta: dict[str, tuple[str, str]] = {}
    mid_start: dict[str, str] = {}
    for s in cat:
        p = (s.get("selection_id", "") or "").split(":")
        lid = p[0] if p else ""
        if lid and lid not in lid_meta and (s.get("league") or s.get("sport")):
            lid_meta[lid] = (s.get("sport") or "", s.get("league") or "")
        if len(p) >= 2 and p[1] and s.get("start_time"):
            mid_start.setdefault(p[1], s.get("start_time"))
    print(f"[PAIR] {sum(len(v) for v in book.values())} Pinnacle games ({len(book)} matchups) in /catalog")

    pairs = json.loads(Path(args.pairs).read_text(encoding="utf-8"))
    # ── OBSERVE THE SLATE, EVERY RUN ─────────────────────────────────────────────────────────────────
    # Pairing already holds the whole board, so recording it costs nothing extra and answers a question a
    # single look cannot: WHEN are games actually live, and how late do they appear? A schedule built from
    # one morning's board is built from a fraction of that day. See slate_log.py.
    # Best-effort by construction — a logging failure must never cost a pairing run.
    try:
        import slate_log
        _paired_mids = {(e.get("hardven_yes_token") or "").split(":")[1]
                        for e in pairs if (e.get("hardven_yes_token") or "").count(":") >= 2}
        _obs = []
        for _teams, _games in book.items():
            for _g in _games:
                _mid = next((str(_sid).split(":")[1] for _sid in _g["teams"].values()
                             if str(_sid).count(":") >= 2), "")
                if _mid:
                    _obs.append({"matchup_id": _mid, "start_time": _g.get("start"),
                                 "league": _g.get("league_name", ""), "sport": _g.get("sport", ""),
                                 "paired": _mid in _paired_mids})
        _r = slate_log.record(_obs)
        if _r.get("ok"):
            print("[PAIR] slate logged: %d game(s) on the board, %d seen for the first time -> %s"
                  % (_r["games"], _r["new_games"], slate_log.LOG.name))
    except Exception as _ex:
        print("[PAIR] slate log skipped (%s: %s)" % (type(_ex).__name__, _ex))
    filled = already = skipped_dupe = fuzzy_n = anchor_rejected = 0
    filled_now: set[str] = set()     # tickers this run's matcher filled (board_misses tells "cleared later" apart)
    mirror_conflicts: set[str] = set()
    unmatched: list[str] = []
    done_events: set[str] = set()   # 2-way mirror dedupe (per Kalshi event_id)
    # What each event already resolved to: event_id -> (matchup_id, yes_key, ticker). The two markets of a
    # binary event are OPPOSITE outcomes of ONE fixture, so the second must land on the same matchup and the
    # OTHER side. Resolving them independently and never comparing is how both ended up on ':home'.
    event_resolution: dict[str, tuple] = {}

    # ── BACKFILL: resolved names for rows that were paired BEFORE those fields existed ───────────────
    # `hardven_yes_name`/`hardven_no_name` are what the slip check verifies against. A paired row without
    # them cannot be verified, so the camp refuses to arm on it — "no catalog entry ... cannot verify the
    # market before betting". Measured 2026-08-20: 66 of 134 paired rows had no names, i.e. HALF the board
    # was uncampable, and the day's most productive pair was among them.
    #
    # The names come from the CATALOG, keyed by the token itself, so this asserts nothing about naming
    # order — it reads which side Pinnacle actually calls home for this exact selection id. Rows whose
    # matchup is no longer on the board are left alone; they will fill on a later run when it returns.
    sid_names: dict[str, str] = {}
    for _teamset, _games in book.items():
        for _g in _games:
            for _nm, _sid in _g["teams"].items():
                sid_names[_sid] = _nm
    # ── RE-POINT ROWS WHOSE MATCHUP HAS BEEN RETIRED ────────────────────────────────────────────────
    # A filled row is SKIPPED by the loop below ("already"), which is right for a pair that still stands and
    # wrong for one whose matchup no longer exists. Pinnacle retires the pre-match matchup when a game goes
    # in-play and issues a new one, so a row paired this morning can be pointing at an id that has left the
    # board — and nothing here ever revisited it. Observed 2026-08-21: 42 paired matchups, 1 of them still
    # receiving pushes.
    #
    # Clearing the tokens hands the row back to the normal matcher, which re-fills it against the CURRENT
    # catalog. Only for matchups the catalog no longer knows: a row whose matchup is still listed is left
    # exactly as it is, so this cannot churn good pairs.
    #
    # This is the file-level twin of the runtime redirect (adapter `_redirect_sid`). Both exist on purpose —
    # the redirect keeps a stale row TRADEABLE within a session, this stops it being stale tomorrow.
    #
    # WHAT THIS ACTUALLY DOES, AND THE 2026-11-12 FIX. The board test it was written with never matched:
    # /catalog selections are DICTS and it read them as attributes (`getattr(c, "selection_id", "")` is "" for
    # a dict), so EVERY paired row has been cleared and re-filled on EVERY run. Rows still on the board came
    # back unchanged, which hid it - and that churn is load-bearing now: the 2-way mirror dedupe and the mirror
    # assertion in the loop below only see rows filled in THIS run, so leaving listed rows alone (tried and
    # tested 2026-11-12) pairs the other market of every event as well. So every paired row is still handed
    # back to the matcher each run. What changed is the other half:
    #
    # A ROW THE MATCHER CANNOT RE-FILL USED TO STAY EMPTY. An ITF match past its LISTED start has no pre-match
    # price, so it is off the board, while its live replacement is only issued when play actually begins -
    # often 1-3 hours later ("followed by"). The emptied row left the pair file, the EV bot stopped asking for
    # it, and the sidecar's in-play redirect, which serves the live price from the replacement's first push,
    # never got asked. Measured 2026-11-11: 13 of 47 testable matches waited 22-93 min for the next run;
    # replaying that night's feed through the adapter, the redirect alone priced those 13 on 97% of checks.
    # A whole league missing from one catalog walk emptied its rows the same way, hours before their start.
    #
    # Now such a row gets its old tokens and names back after the loop - unless its event re-paired through a
    # sibling row this run, or hit a mirror conflict (then it stays clear, as before). The old matchup serves
    # suspended until play starts, then the redirect hands the bot the live price; the first run that finds
    # the replacement on the board re-points the row exactly as before.
    _pairing_keys = ("hardven_yes_token", "hardven_no_token", "hardven_yes_name", "hardven_no_name",
                     "hardven_kept_since")   # the last: when keeping began; gone once a run re-fills or releases
    retired = 0
    held: list[tuple[dict, dict]] = []     # (row, the pairing taken from it) - restored if nothing re-fills it
    for e in pairs:
        if (e.get("hardven_yes_token") or "").count(":") != 2:
            continue
        held.append((e, {_k: e[_k] for _k in _pairing_keys if _k in e}))
        for _k in _pairing_keys:
            e.pop(_k, None)
        retired += 1

    backfilled = 0
    for e in pairs:
        yt, nt = e.get("hardven_yes_token") or "", e.get("hardven_no_token") or ""
        if not (yt and nt) or (e.get("hardven_yes_name") and e.get("hardven_no_name")):
            continue
        yn, nn = sid_names.get(yt), sid_names.get(nt)
        if yn and nn and yn != nn:
            e["hardven_yes_name"], e["hardven_no_name"] = yn, nn
            backfilled += 1
    if backfilled:
        print(f"[PAIR] backfilled resolved names on {backfilled} previously-paired row(s) — those markets "
              f"can be verified (and therefore camped) again.")

    # TENNIS: both of Kalshi's full names, for the player checks (see TENNIS above). A row's opponent is the event's
    # other market's outcome.
    kalshi_players: dict[str, dict] = {}
    for e in pairs:
        if _is_tennis(e.get("kalshi_ticker") or ""):
            kalshi_players.setdefault(e.get("event_id") or "", {})[e.get("kalshi_ticker") or ""] = (
                e.get("kalshi_outcome") or e.get("outcome") or "")

    def _opponent(e: dict) -> str:
        others = [v for t, v in kalshi_players.get(e.get("event_id") or "", {}).items()
                  if t != (e.get("kalshi_ticker") or "") and v]
        return others[0] if len(others) == 1 else ""
    name_clash: dict[int, dict] = {}       # id(row) -> the clash, for the price gate's tight check
    tennis_refused: list[dict] = []        # games the surnames alone would have paired, refused (gender / names)

    for e in pairs:
        tk = e.get("kalshi_ticker", "?")
        if e.get("hardven_yes_token") and e.get("hardven_no_token"):
            already += 1
            continue
        key = kalshi_key(e)
        if not key:
            unmatched.append(f"{tk} (couldn't parse Kalshi outcome)")
            continue
        yes_outcome, teams, is_tie = key
        teams = frozenset(_canon_team(t, tk) for t in teams)   # fold Kalshi team abbreviations (A's → athletics; NFL codes → city)
        yes_outcome = _canon_team(yes_outcome, tk)   # same form as its team (was _canon: aliases only)
        expected = set() if args.no_league_anchor else _expected_sports(tk)   # league anchor by series

        # MATCH: exact team-set first (rare — Kalshi city ≠ Pinnacle full name), then the bipartite matcher.
        # A clean containment (Kalshi ⊆ Pinnacle) scores 100 → treated as exact (no fuzzy tag); only sub-100
        # spelling/word-order variants need --fuzzy and get tagged 'fuzzy':true.
        es = _is_esports(tk)
        # Tennis sees only the games its players can be (gender, whole-word surnames, full names - see TENNIS).
        tn = _is_tennis(tk)
        bk, refused_here = (_tennis_view(book, tk, teams, e.get("kalshi_outcome") or "", _opponent(e)) if tn
                            else (book, {}))
        raw = (es_book if es else bk).get(teams)
        games = [g for g in raw if g.get("sport", "").upper() in expected] if (raw and expected) else raw
        # Cricket: only the games in a league of the match's gender (see _CRICKET_SERIES).
        title = e.get("event_title") or ""
        gender_cut = bool(games) and not _cricket_gender_ok(games, tk, title)
        games = _cricket_gender_ok(games, tk, title)
        is_fuzzy, fscore = False, 100
        if not games:
            thr = args.fuzzy_threshold if args.fuzzy else 100   # without --fuzzy, accept only clean containment
            if es:
                # Esports pairs EXACT cores only - no containment, no --fuzzy (an academy contains its org's name).
                # The best leg is scored for the message alone.
                cand, fscore = None, _best_book_game(teams, es_book, 101, expected)[1]
            else:
                cand, fscore = _best_book_game(teams, bk, thr, expected)
            if cand:
                kept_g = _cricket_gender_ok(cand, tk, title)
                gender_cut, cand = gender_cut or not kept_g, kept_g
            if cand:
                games, is_fuzzy = cand, fscore < 100
        if not games and refused_here:
            # what the surnames alone would have paired, and why it is not: said on the UNMATCHED line (board_misses
            # carries that line as the miss's reason) and logged to pair_name_checks.jsonl
            old = _best_book_game(teams, book, thr, expected)[0]
            okey = frozenset(old[0]["teams"]) if old else None
            if okey in refused_here:
                g0 = old[0]
                g0_tok = next(iter(g0["teams"].values()), "")
                if not any(r["event_id"] == (e.get("event_id") or "") and r["board"]["token"] == g0_tok
                           for r in tennis_refused):              # once per match, not per market
                    tennis_refused.append({"ticker": tk, "event_id": e.get("event_id") or "",
                                           "kalshi": [e.get("kalshi_outcome") or "", _opponent(e)],
                                           "board": {"names": sorted(okey), "league": g0.get("league_name") or "",
                                                     "start": g0.get("start") or "", "token": g0_tok},
                                           "why": refused_here[okey]})
                unmatched.append(f"{tk}  {sorted(teams)} (refused Pinnacle's '{' v '.join(sorted(okey))}' "
                                 f"({g0.get('league_name') or '?'}, {g0.get('start') or '?'}): {refused_here[okey]})")
                continue
        if not games:
            if gender_cut:
                unmatched.append(f"{tk}  {sorted(teams)} (Pinnacle lists these teams only in a "
                                 f"{'men' if _cricket_women(tk, title) else 'women'}'s league - refused)")
            elif raw and expected:                   # teams matched but no game in the expected sport
                anchor_rejected += 1
                unmatched.append(f"{tk}  {sorted(teams)} (teams matched but no "
                                 f"{'/'.join(sorted(expected))} game — league-anchored out)")
            elif es and fscore >= args.fuzzy_threshold:
                unmatched.append(f"{tk}  {sorted(teams)} (best leg {fscore:.0f}: a name differs from Pinnacle's - "
                                 f"esports pairs exact names only, since an academy is its org's name plus a word; "
                                 f"if it is the same team, add it to _ESPORTS_ALIASES)")
            elif fscore >= args.fuzzy_threshold:
                unmatched.append(f"{tk}  {sorted(teams)} (best leg {fscore:.0f}; pass --fuzzy to accept)")
            else:
                # below the fuzzy threshold = no real counterpart → almost always a game not on Pinnacle's
                # board yet (Pinnacle lists ~today's slate; future-dated Kalshi games fill on a later re-run).
                unmatched.append(f"{tk}  {sorted(teams)} (best leg {fscore:.0f} — not on Pinnacle's board)")
            continue
        # pick the game whose start matches the Kalshi ticker time (doubleheader) — date fallback inside
        entry = _pick_game(games, e, args.time_tol_hours * 3600)
        if entry is None:
            unmatched.append(f"{tk}  {sorted(teams)} (no Pinnacle game near {e.get('settlement_date')}"
                             f"/ticker-time among {len(games)} candidate(s))")
            continue
        # A KALSHI 2-WAY MARKET MUST NOT PAIR A PINNACLE 3-WAY LINE. Kalshi's hockey markets settle on the WINNER,
        # overtime and shootout included; a 3-way (home/draw/away) moneyline is regulation time, a different bet
        # whose draw leg would be de-vigged into a confidently wrong P_true. Refuse rather than guess.
        # The same for a line that prices a DRAW at all (an esports best-of-two, a cricket Test): the catalog flags
        # any matchup whose full-game moneyline carries one (pinnacle_adapter, 2026-11-19).
        if (entry["three_way"] or entry.get("draw")) and tk.split("-")[0].upper() in _TWO_WAY_ONLY:
            unmatched.append(f"{tk}  {sorted(teams)} (Pinnacle's line is 3-way - it prices a draw or regulation "
                             f"time; Kalshi's market has two sides - refused)")
            continue
        # 2-way markets are mirrors → fill one per event; 3-way outcomes are DISTINCT → fill all.
        if not entry["three_way"] and not args.both and e.get("event_id") in done_events:
            skipped_dupe += 1
            continue

        if is_tie:
            yes_tok = entry["draw"]
            no_tok = next(iter(entry["teams"].values()))   # any team (plumbing; YES-direction disabled)
            if not yes_tok:
                unmatched.append(f"{tk} (Tie, but no Pinnacle draw selection)")
                continue
        else:
            yes_key = _pick_yes_team(yes_outcome, entry["teams"].keys(), tk)
            if not yes_key:
                unmatched.append(f"{tk} (outcome '{yes_outcome}' not resolvable to a Pinnacle team)")
                continue
            yes_tok = entry["teams"][yes_key]
            no_tok = entry["teams"][next(k for k in entry["teams"] if k != yes_key)]

        # ── THE MIRROR ASSERTION ─────────────────────────────────────────────────────────────────────
        # Fail here, loudly, rather than write a row whose two legs sit on the same outcome. On 2026-08-19
        # four events wrote contradictory rows — two markets both on ':home', or naming different Pinnacle
        # matchups — and two of them reached real money as "locked arbs" that were doubled directional bets.
        # Nothing downstream could tell, because each row is individually plausible; only the PAIR is wrong.
        ev_id = e.get("event_id") or ""
        if not is_tie and ev_id:
            prev = event_resolution.get(ev_id)
            if prev:
                prev_mid, prev_key, prev_tk = prev
                bad = ("names a different Pinnacle matchup than its sibling "
                       f"({_game_id(yes_tok)} vs {prev_mid})" if _game_id(yes_tok) != prev_mid
                       else f"resolved to the SAME side ('{yes_key}') as {prev_tk}" if yes_key == prev_key
                       else "")
                if bad:
                    unmatched.append(f"{tk} MIRROR CONFLICT: {bad} — both markets of {ev_id} left unpaired")
                    mirror_conflicts.add(ev_id)
                    continue
            event_resolution[ev_id] = (_game_id(yes_tok), yes_key, tk)

        e["hardven_yes_token"], e["hardven_no_token"] = yes_tok, no_tok
        filled_now.add(tk)
        # The Pinnacle names this row actually resolved to. Downstream verification has had to infer the
        # side from Kalshi's event_title ordering, which is Kalshi's convention and says nothing about which
        # side Pinnacle calls home — so it could confirm a slip while the sides were inverted. Recording the
        # resolved names makes that check sound.
        if not is_tie:
            e["hardven_yes_name"] = yes_key
            e["hardven_no_name"]  = next(k for k in entry["teams"] if k != yes_key)
        if tn and not is_tie:
            # a player who shares only a surname with Kalshi's: the price gate decides (its `tight` terms)
            _opp = _opponent(e)
            _v = (_player_verdict(e.get("kalshi_outcome") or "", yes_key), _player_verdict(_opp, e["hardven_no_name"]))
            if "clash" in _v or "none" in _v:
                name_clash[id(e)] = {"ticker": tk, "event_id": e.get("event_id") or "", "token": yes_tok,
                                     "kalshi": e.get("kalshi_outcome") or "", "pinnacle": yes_key,
                                     "kalshi_opponent": _opp, "pinnacle_opponent": e["hardven_no_name"],
                                     "verdicts": list(_v)}
        if entry["three_way"]:
            e["three_way"] = True   # NO-only hedge (Kalshi NO + Pinnacle back-this-outcome)
            # THE COMPLETE OUTCOME SET, written on every row of the event.
            #
            # yes/no_token alone cannot describe a 1X2. On a two-way they are complements and "not this" is
            # "the other one"; on a three-way `no_token` is merely ANOTHER leg (for a Tie row it is an
            # arbitrary team, chosen as plumbing) and "not Arsenal" is Coventry PLUS the draw. Anything that
            # de-vigs needs every price to form S, and a consumer given two of three legs cannot tell it is
            # missing one — it just divides by the wrong number and produces a plausible, wrong probability.
            #
            # Written per row rather than per event so a single row is self-describing, and omitted entirely
            # when the draw leg is absent: the EV bot drops such rows rather than silently treating them as
            # two-way, which is the safe direction.
            legs = list(entry["teams"].values()) + ([entry["draw"]] if entry["draw"] else [])
            if len(legs) >= 3:
                e["hardven_legs"] = legs
        if is_fuzzy:
            e["fuzzy"] = True        # sub-100 name variant — verify before M1 (the back-test gates real money)
            fuzzy_n += 1
        done_events.add(e.get("event_id"))
        filled += 1
        tag = ("  [3-way NO-only]" if entry["three_way"] else "") + (f"  [FUZZY {fscore:.0f}]" if is_fuzzy else "")
        print(f"[PAIR] {tk:<34} YES={yes_outcome:<16} → {yes_tok} | NO → {no_tok}{tag}")

    print(f"\n[PAIR] filled={filled} (fuzzy={fuzzy_n})  already={already}  "
          f"skipped_mirror={skipped_dupe}  league-anchored-out={anchor_rejected}  unmatched={len(unmatched)}")
    for u in unmatched:
        print(f"   UNMATCHED: {u}")

    # ── ROWS THE MATCHER COULD NOT RE-FILL KEEP THEIR PAIRING (see RE-POINT above) - RE-CHECKED EVERY RUN ──
    # A kept row is a promise that the match is still coming, so every run has to justify it again:
    #   AGE CAP     past HARDVEN_PAIR_KEEP_MAX_H hours (default 12) after its listed start no ITF/Challenger match
    #               is still waiting for court time: the row is RELEASED (cleared - the pre-11-12 behaviour) as
    #               postponed or cancelled. No listed start: counted from when the keeping began.
    #   EVIDENCE    what the running sidecar holds for the token (/debug/redirect, read-only): the old matchup as
    #               cached, its live replacement if linked, where the redirect sends the bot and whether that is
    #               live. Recorded, so pair_kept_report.py can show a kept row was served the right match.
    #   NOT THE PRICE GATE (2026-11-13). Kept rows are left out of it. Pairing runs every 90 min round the clock,
    #               the session only inside its windows, so a run in a break reads a price FROZEN at the window's
    #               close and compares it with Kalshi's live one. In the first 24h all 6 kept rows it cleared were
    #               in-play games read that way (prices 35 min to 2h old), and two of them were still being played
    #               when the session came back - 35-40 min of in-play pricing lost each. The side a kept row holds
    #               was settled by the board's names when it was last paired, and the redirect resolves it by name;
    #               pair_kept_report.py compares every in-play price it was served with Kalshi's ask. A kept row
    #               the name audit below still clears (its matchup listed again under other names) is logged as
    #               such ("final").
    # Every kept or released row goes to pair_kept.jsonl beside the pair file (written with --write only), and so
    # does how a row kept until now ENDED this run (re-filled from the board / its other market / a conflict) -
    # a row that was kept and has no record at the next run left the pair file: Kalshi closed the market.
    # `hardven_kept_since` on the row says when the keeping began.
    try:
        keep_max_h = float(os.environ.get("HARDVEN_PAIR_KEEP_MAX_H", "12") or 12)
    except ValueError:
        keep_max_h = 12.0
    now_utc = datetime.now(timezone.utc).replace(tzinfo=None)
    now_iso = now_utc.strftime("%Y-%m-%dT%H:%M:%SZ")
    kept = released = stamped = named = 0
    kept_log: list[tuple[dict, dict]] = []            # (log record, row)
    probe = {"ok": True}                              # one failed sidecar call stops the rest (no N x timeout)

    def _ended(e: dict, saved: dict, how: str) -> dict:
        """The record of a row that was kept until this run and is not any more - and how that ended."""
        return {"at": now_iso, "ticker": e.get("kalshi_ticker"), "event_id": e.get("event_id") or "",
                "token": saved.get("hardven_yes_token"), "kept_since": saved.get("hardven_kept_since"),
                "decision": "ended", "how": how, "new_token": e.get("hardven_yes_token") or None}

    for e, saved in held:
        ev = e.get("event_id") or ""
        was_kept = bool(saved.get("hardven_kept_since"))
        if e.get("hardven_yes_token") and e.get("hardven_no_token"):
            if was_kept:                              # the board has it again: same matchup, a new one, or (never
                new, old = e["hardven_yes_token"], saved.get("hardven_yes_token") or ""   # expected) the other side
                how = ("listed again" if new == old else "re-filled on the OTHER side"
                       if new.rsplit(":", 1)[0] == old.rsplit(":", 1)[0] else "re-pointed")
                kept_log.append((_ended(e, saved, how), e))
            continue                                  # re-filled against the current board
        if ev and (ev in done_events or ev in mirror_conflicts):
            if was_kept:
                kept_log.append((_ended(e, saved, "other market" if ev in done_events else "mirror conflict"), e))
            continue                                  # its event re-paired through a sibling row, or conflicted
        since = saved.get("hardven_kept_since") or now_iso
        anchor = _pin_dt(e.get("hardven_start_time") or "") or _pin_dt(since)
        past_h = (now_utc - anchor).total_seconds() / 3600 if anchor else 0.0
        rec = {"at": now_iso, "ticker": e.get("kalshi_ticker"), "event_id": ev,
               "token": saved.get("hardven_yes_token"), "start": e.get("hardven_start_time"),
               "kept_since": since, "hours_past_start": round(past_h, 2)}
        if past_h > keep_max_h:
            released += 1
            rec.update(decision="released", reason=f"{past_h:.1f}h past its listed start (cap {keep_max_h:g}h)")
        else:
            e.update(saved)
            if not saved.get("hardven_kept_since"):
                e["hardven_kept_since"] = since
                stamped += 1
            kept += 1
            evd = _sidecar_evidence(args.sidecar, rec["token"] or "", probe)
            # NAMES ARE WHAT LETS THE REDIRECT FOLLOW IT. The redirect resolves the side by the name this file
            # records and refuses a row without one, so a nameless kept row is polled but never priced in-play.
            # The scaffold carries names since 11-12; a row that lost them before that (or ever does) is named
            # from the sidecar's record of its matchup, never on a guess - and logged either way.
            if e.get("hardven_yes_name") and e.get("hardven_no_name"):
                rec["names_from"] = "file"
            elif (nm := _names_from_evidence(e, evd)):
                e["hardven_yes_name"], e["hardven_no_name"] = nm
                rec["names_from"] = "sidecar"
                named += 1
            else:
                rec["names_from"] = "none"            # flagged by pair_kept_report.py: the redirect cannot follow it
            rec.update(decision="kept", evidence=evd)
        kept_log.append((rec, e))
    repointed = retired - kept                        # rows whose pairing changed this run (re-filled or cleared)
    if retired:
        print(f"[PAIR] re-checked {retired} paired row(s) against the board: {retired - kept - released} re-filled "
              f"from it, {kept} not listed right now and KEPT on their matchup until a replacement is listed (the "
              f"in-play redirect serves the live price meanwhile), {released} released by the {keep_max_h:g}h "
              f"age cap.")

    # ── price-consistency gate: reject wrong-game pairs + fix inverted sides by live prices ──
    # Not on the rows kept above: between session windows their price is frozen (see KEPT ROWS above).
    #
    # NOR ON AN IN-PLAY PRICE FROZEN BY A SESSION BREAK (2026-11-18). The same frozen price reached the gate through
    # every row the board re-filled: an ordinary in-play row, and a kept row re-pointed to its live replacement (no
    # longer "kept", so judged). Pinnacle's price from the window's close against Kalshi's after 8-50 min of play:
    # 5 of 14 such in-play tennis rows rejected as "wrong game" in 11-13..11-18, all wrongly, 4 while their match
    # still had ~30-50 min to go. The sidecar stamps every price fresh while its feed is up and serves the stored
    # stamp once it is not, so an in-play price older than HARDVEN_PRICE_GATE_LIVE_MAX_AGE_SEC (default 60; 0 = off,
    # the old behaviour) is not judged: the row stands and the next run inside a window judges it on live prices.
    # Pre-match rows are judged as before. Between the two, a wrong in-play pairing made in a break still faces the
    # name audit below and the EV bot's own disagreement guard.
    #
    # NOR ON KALSHI'S PRICE FROZEN BY ITS OWN HALT (2026-11-19) - the mirror image. Kalshi's weekly maintenance stops
    # trading but not market reads, so a run inside it scaffolds Kalshi's last trade from before the halt. The 08:31
    # run of 11-19 held that against Pinnacle's live price after 30 min of play and cleared 3 in-play tennis rows as
    # "wrong game" (0.32 vs 0.60, 0.22 vs 0.59); the in-play watch then flagged two of them as unpaired. Rows the
    # scaffold read in a halt carry `kalshi_paused` (pairHard.kalshi_trading_paused): no in-play row is judged then.
    #
    # NOR MAY IT SWAP A SIDE THE BOARD'S OWN NAMES SETTLE (2026-11-13). The gate swaps whenever the two venues sit
    # either side of 50c, and Pinnacle's price carries its margin, so near even it is above 50c on BOTH sides:
    # Kalshi 0.49 vs Pinnacle 0.52 read as "inverted". The name audit below then found the YES token naming the
    # opponent and blanked the row - and with one market paired per event, the whole MATCH went unpaired. On 11-13
    # that was 5 matches at once, all at 46-50c, about half of every coin flip on the board (paired markets at
    # 45-50c: 5, against 17 at 40-45c and 10 at 50-55c). A row whose YES token's player shares a name with
    # Kalshi's outcome and whose NO token's player does not is settled by name: the gate judges it on that side
    # only - stands within tolerance, rejected as a wrong game beyond it, never swapped. The only rows that end
    # differently are the ones the audit would have blanked after the swap. Names that cannot settle it (missing,
    # or both players sharing one) leave the row to the gate exactly as before.
    raw_names = {s_.get("selection_id"): (s_.get("selection_name") or "")
                 for s_ in cat if s_.get("selection_id")}

    named_side = set()
    for e in pairs:
        _tk = e.get("kalshi_ticker") or ""
        _out = e.get("kalshi_outcome") or e.get("outcome") or ""
        _py = raw_names.get(e.get("hardven_yes_token") or "")
        _pn = raw_names.get(e.get("hardven_no_token") or "")
        if _out and _py and _pn and _names_agree(_tk, _out, _py) and not _names_agree(_tk, _out, _pn):
            named_side.add(id(e))
    kept_ids = {id(e) for rec, e in kept_log if rec["decision"] == "kept"}
    gate = (0, 0, 0, 0)
    names_kept: list[str] = []
    stale_live: list[str] = []
    try:
        live_max_age = float(os.environ.get("HARDVEN_PRICE_GATE_LIVE_MAX_AGE_SEC", "60") or 60)
    except ValueError:
        live_max_age = 60.0
    kalshi_paused = any(e.get("kalshi_paused") for e in pairs)      # the scaffold read Kalshi in a trading halt
    # TENNIS NAME CLASHES (see TENNIS above): judged by the gate on tighter terms, cleared whenever it cannot judge.
    try:
        clash_tol = float(os.environ.get("HARDVEN_PAIR_CLASH_TOL", "0.05") or 0.05)
    except ValueError:
        clash_tol = 0.05
    tight = {id(e): clash_tol for e in pairs if id(e) in name_clash and e.get("hardven_yes_token")}
    clash_results: list[tuple] = []         # (ticker, verdict, kalshi_yes, book_yes)
    if not args.no_price_gate:
        gate = price_validate([e for e in pairs if id(e) not in kept_ids], args.sidecar, args.price_tol,
                              keep_side=named_side, kept_out=names_kept,
                              live_max_age=live_max_age if live_max_age > 0 else None, stale_out=stale_live,
                              kalshi_paused=kalshi_paused, tight=tight, tight_out=clash_results)
        if any(gate):
            print(f"[PAIR] price-gate (tol={args.price_tol}): {gate[0]} consistent | {gate[1]} inverted-fixed | "
                  f"{gate[2]} wrong-game rejected | {gate[3]} unvalidated (no price)"
                  + (f" | {len(names_kept)} near-even row(s) kept on the side their names settle" if names_kept else "")
                  + (f" | {len(stale_live)} in-play row(s) left standing, "
                     + ("Kalshi's trading paused (its prices frozen at the halt)" if kalshi_paused
                        else "Pinnacle's price frozen (no session)")
                     if stale_live else ""))
    else:
        for e in pairs:                       # no gate, no price: a clash cannot stand
            if id(e) in tight:
                e["hardven_yes_token"] = e["hardven_no_token"] = ""
                clash_results.append((e.get("kalshi_ticker") or "?", "unpriced", None, None))
    clash_by_tk = {c["ticker"]: c for c in name_clash.values()}
    _clash_why = {"unpriced": "no price to confirm it by", "even": "a coin flip, where any two matches agree",
                  "apart": "the prices disagree"}
    for _tk, _v, _ky, _by in clash_results:
        c = clash_by_tk.get(_tk, {})
        _side = (f"'{c.get('kalshi')}' / Pinnacle '{c.get('pinnacle')}'" if c.get("verdicts", ["", ""])[0] != "same"
                 else f"opponent '{c.get('kalshi_opponent')}' / Pinnacle '{c.get('pinnacle_opponent')}'")
        _px = f"kalshi_yes={_ky} pinnacle={_by}" if (_ky is not None or _by is not None) else "no price"
        print(f"[PAIR] NAME-CLASH {_tk}: Kalshi {_side} share only a surname; {_px} (tol {clash_tol}) -> "
              + ("STANDS, the price confirms it" if _v == "ok" else f"CLEARED: {_clash_why.get(_v, _v)}"))
        c.update(result=_v, kalshi_yes=_ky, book_yes=_by)
        if _v != "ok":                        # board_misses' reason for it: this line, not "cleared later"
            filled_now.discard(_tk)
            unmatched.append(f"{_tk}  (NAME CLASH: Kalshi {_side} share only a surname - cleared, "
                             f"{_clash_why.get(_v, _v)})")
    # Games this run refused ON PURPOSE for an event: board_misses does not report them as its misses. A clash the
    # prices REJECT is another player; one cleared for want of a price may be the same one and stays reportable.
    refused_games: dict[str, dict] = {}
    for r in tennis_refused:
        refused_games.setdefault(r["event_id"], {})[_game_id(r["board"]["token"])] = r["why"]
    for c in name_clash.values():             # apart, and not both venues near a coin flip: another player
        if c.get("result") == "apart" and max(abs(c["kalshi_yes"] - 0.5), abs(c["book_yes"] - 0.5)) >= 0.10:
            refused_games.setdefault(c["event_id"], {})[_game_id(c["token"])] = (
                "its player shares only a surname with Kalshi's and the prices disagree")

    # ── ORIENTATION AUDIT: does the assigned token actually NAME the outcome? ─────────────────────────
    # THE INVARIANT, checked against the RAW catalog rather than any structure derived from it.
    #
    # Two earlier guards cannot see this class of fault. `price_validate` above detects inversion from
    # PRICES, so on a near-even match it is blind — the same blind spot that lets a flip slip under
    # EV_MAX_DISAGREE=0.15 downstream. And a check against `sid_names` would be circular: that map is built
    # FROM `book`'s `teams`, so if `teams` assigned the wrong side the check inherits the identical error
    # and passes. (Both mistakes were made on the way to this one — the first cut of this audit did exactly
    # that and reported zero while three rows were mis-oriented.)
    #
    # Measured 2026-08-24: 4 of 110 rows, then 3 of 143 on a fresh run, pointed at the OPPONENT. Each
    # produced a phantom edge of roughly |1-2p| while the two venues actually AGREED, e.g. Kalshi's
    # Andreeva contract priced against Pinnacle's Bolkvadze probability: pTrue 0.577 vs ask 0.430, and
    # 1-0.577 = 0.423. The tell is arithmetic: (1-pTrue) tracks the ask instead of pTrue doing so.
    #
    # Name TOKENS, not substrings: "Felipe Meligeni Alves" vs "Felipe Meligeni Rodrigues Alves" and
    # "Jazmin Ortenzi" vs "Jasmin Ortenzi" are the same player, and a substring test strips both (it did).
    # (`raw_names` is built above the price gate, which uses it too; `_names_agree` is the shared test - for esports
    # the exact name core the pairing matched on, since "OG" / "G2" / "T1" carry no 3-letter token at all.)
    misoriented = 0
    for e in pairs:
        yt = e.get("hardven_yes_token") or ""
        out = e.get("kalshi_outcome") or e.get("outcome") or ""
        pin = raw_names.get(yt)
        if not (yt and out and pin):
            continue                      # unpaired, or the token is not on the board now -> cannot judge
        if _names_agree(e.get("kalshi_ticker") or "", out, pin):
            continue                      # shares a name token => same player
        misoriented += 1
        print(f"[PAIR] MIS-ORIENTED {e.get('kalshi_ticker','?')}: Kalshi outcome '{out}' but the YES token "
              f"names '{pin}' — cleared (its EV would be a phantom).")
        for _k in ("hardven_yes_token", "hardven_no_token", "hardven_yes_name", "hardven_no_name"):
            e.pop(_k, None)
    if misoriented:
        print(f"[PAIR] *** {misoriented} row(s) pointed at the WRONG PLAYER and were cleared. ***")

    # tab-manager metadata: league URL (one tab per gap league) + ISO start_time (rank gaps by soonest start).
    # Backfills EVERY filled pair — new AND previously-filled (pre-dating these fields) — that lacks them.
    url_n = start_n = 0
    for e in pairs:
        tok = e.get("hardven_yes_token") or ""
        if tok.count(":") < 2:
            continue
        parts = tok.split(":")
        if not e.get("hardven_league_url"):
            meta = lid_meta.get(parts[0])
            if meta and (u := _league_url(*meta)):
                e["hardven_league_url"] = u
                url_n += 1
        if not e.get("hardven_start_time") and parts[1] in mid_start:
            e["hardven_start_time"] = mid_start[parts[1]]
            start_n += 1
    if url_n or start_n:
        print(f"[PAIR] tagged {url_n} pair(s) with a league URL, {start_n} with a start_time (tab manager)")

    # A conflict discovered on the SECOND market has to retract the first — it was written before the
    # contradiction was visible, and which of the two is right is not knowable here.
    retracted = 0
    for e in pairs:
        if (e.get("event_id") or "") in mirror_conflicts and e.get("hardven_yes_token"):
            e.pop("hardven_yes_token", None); e.pop("hardven_no_token", None)
            e.pop("hardven_yes_name", None);  e.pop("hardven_no_name", None)
            retracted += 1
    if mirror_conflicts:
        print(chr(10) + f"[PAIR] {len(mirror_conflicts)} event(s) had CONTRADICTORY markets — {retracted} row(s) "
              f"left unpaired rather than risk inverted sides:")
        for ev in sorted(mirror_conflicts):
            print(f"         {ev}")

    valid = sum(1 for e in pairs if e.get("hardven_yes_token") and e.get("hardven_no_token"))
    # The final state of every kept row, and of every re-filled one that was kept until now, after every check of
    # this run (a name-audit or price-gate clear shows up here).
    for rec, e in kept_log:
        want = rec["token"] if rec["decision"] == "kept" else rec.get("new_token")
        if rec["decision"] == "released" or not want:
            continue
        have = e.get("hardven_yes_token")
        rec["final"] = (("kept" if rec["decision"] == "kept" else "paired") if have == want
                        else "swapped later in this run (price gate)" if have
                        else "cleared later in this run (price gate / orientation / mirror check)")
        if not have:
            e.pop("hardven_kept_since", None)         # a cleared row is not kept any more
    kept_recs = [r for r, _ in kept_log if r["decision"] == "kept"]
    kept_note = (f" | kept {sum(1 for r in kept_recs if r.get('final') == 'kept')} unlisted row(s), released "
                 f"{released} (pair_kept.jsonl)" if kept_log else "")
    # ── TENNIS PLAYER CHECKS (see TENNIS above): what they turned down this run ──
    clash_ok = sum(1 for c in name_clash.values() if c.get("result") == "ok")
    clash_cleared = sum(1 for c in name_clash.values() if c.get("result") not in (None, "ok"))
    if tennis_refused:
        print(f"\n[PAIR] {len(tennis_refused)} tennis market(s) REFUSED the game their surnames alone would have "
              f"paired (pair_name_checks.jsonl):")
        for r in tennis_refused:
            print(f"         {r['ticker']}  {' v '.join(x for x in r['kalshi'] if x)}  <-> "
                  f"{' v '.join(r['board']['names'])} ({r['board']['league']}) - {r['why']}")
    if tennis_refused or name_clash:
        kept_note += (f" | tennis names: {len(tennis_refused)} game(s) refused, {clash_ok} surname-only match(es) "
                      f"confirmed by price, {clash_cleared} cleared (pair_name_checks.jsonl)")
    # ── ON PINNACLE'S BOARD, LEFT UNPAIRED (2026-11-18) - the in-play watch's other half, see board_misses ──
    try:                                       # best-effort: a monitor must never cost a pairing run
        misses = board_misses(pairs, book, filled_now, unmatched,
                              {rec["ticker"] for rec, _ in kept_log if rec["decision"] == "released"},
                              refused=refused_games)
    except Exception as ex:
        misses = []
        print(f"[PAIR] board-miss check skipped ({type(ex).__name__}: {ex})")
    if misses:
        print(f"\n[PAIR] *** {len(misses)} tennis event(s) ON PINNACLE'S BOARD were left UNPAIRED this run "
              f"(pair_misses.jsonl; the EV bot alerts on them during a session): ***")
        for m in misses:
            print(f"         {m['event_id']}  {m['kalshi']}  <-> {' vs '.join(m['board']['names'])} "
                  f"({m['board']['league']}, {m['board']['start']}) - {m['why']}")
        kept_note += f" | {len(misses)} on Pinnacle's board left unpaired (pair_misses.jsonl)"
    try:                                       # best-effort, like board_misses
        unused = board_unused(pairs, book, filled_now, unmatched, now=_pin_dt(now_iso),
                              ever_paired=_ledger_games(Path(args.pairs).resolve().parent.parent / "pair_ledger.jsonl"))
    except Exception as ex:
        unused = []
        print(f"[PAIR] unpaired-board check skipped ({type(ex).__name__}: {ex})")
    if unused:
        print(f"\n[PAIR] *** {len(unused)} game(s) ON PINNACLE'S BOARD that no Kalshi row paired "
              f"(basketball / football / baseball / hockey; pair_unused.jsonl): ***")
        for u in unused:
            print(f"         {' v '.join(u['board']['names'])} ({u['board']['league']}, {u['board']['start']}) <-> "
                  f"{u['kalshi'] or '-'} - {u['why']}")
        kept_note += f" | {len(unused)} team game(s) on Pinnacle's board unpaired (pair_unused.jsonl)"
    if args.write and (filled or gate[1] or gate[2] or url_n or start_n or backfilled or repointed or stamped
                       or named or misoriented or retracted):
        atomic_write_json(args.pairs, pairs)   # atomic → the C# hot-reload never reads a partial cross_pairs.json
        print(f"\n[PAIR] wrote {valid} filled pair(s) → {args.pairs}{kept_note}")
    elif not args.write:
        print("\n[PAIR] dry-run (no file written). Re-run with --write to save.")
    elif kept_note:
        print(f"\n[PAIR] nothing changed, file not rewritten{kept_note}")
    if args.write:
        # ONE RUN RECORD EVERY RUN, kept rows or not (2026-11-12). The report tells a row that is still kept from
        # one a later run found on the board again by whether that later run logged it - and a run that kept
        # nothing used to leave no trace, so a row listed again (same matchup: no ledger entry either) read
        # "still kept" forever. `refilled` = held rows the board re-filled (or a sibling market re-paired).
        # `ended` (2026-11-13) = rows kept until this run that are not any more, each logged with how; its presence
        # tells the report this run logs endings, so a kept row with no record here left the pair file.
        run_rec = {"at": now_iso, "run": {
            "held": retired, "refilled": retired - kept - released,
            "kept": sum(1 for r in kept_recs if r.get("final") == "kept"),
            "cleared_later": sum(1 for r in kept_recs if str(r.get("final") or "").startswith("cleared")),
            "released": released, "named": named,
            "ended": sum(1 for r, _ in kept_log if r["decision"] == "ended"),
            "names_kept": len(names_kept),            # near-even rows the gate would have swapped (and lost)
            "stale_live": len(stale_live),            # in-play rows not judged on a frozen price (either venue's)
            "kalshi_paused": kalshi_paused}}          # Kalshi was read in a trading halt (the frozen side is its)
        try:                                   # best-effort: an audit log must never cost a pairing run
            with open(Path(args.pairs).with_name("pair_kept.jsonl"), "a", encoding="utf-8") as fh:
                fh.write(json.dumps(run_rec) + "\n")
                for rec, _e in kept_log:
                    fh.write(json.dumps(rec) + "\n")
            # A run record EVERY run, then this run's misses with the same "at": the bot reads the LATEST run only,
            # so a miss the next run pairs stops alerting, and a run with none says so.
            with open(Path(args.pairs).with_name("pair_misses.jsonl"), "a", encoding="utf-8") as fh:
                fh.write(json.dumps({"at": now_iso, "run": {"misses": len(misses)}}) + "\n")
                for m in misses:
                    fh.write(json.dumps(dict(m, at=now_iso)) + "\n")
            with open(Path(args.pairs).with_name("pair_unused.jsonl"), "a", encoding="utf-8") as fh:
                fh.write(json.dumps({"at": now_iso, "run": {"unused": len(unused)}}) + "\n")
                for u in unused:
                    fh.write(json.dumps(dict(u, at=now_iso)) + "\n")
            # The tennis player checks (2026-11-27): a run record every run, then what they turned down or price-checked
            # - the record of whether they ever refuse a RIGHT pair (a name rendering to add to _GIVEN_VARIANTS).
            with open(Path(args.pairs).with_name("pair_name_checks.jsonl"), "a", encoding="utf-8") as fh:
                fh.write(json.dumps({"at": now_iso, "run": {"refused": len(tennis_refused), "clash_ok": clash_ok,
                                                            "clash_cleared": clash_cleared}}) + "\n")
                for r in tennis_refused:
                    fh.write(json.dumps(dict(r, at=now_iso, kind="refused")) + "\n")
                for c in name_clash.values():
                    fh.write(json.dumps(dict(c, at=now_iso, kind="clash")) + "\n")
        except Exception as ex:
            print(f"[PAIR] kept-row log skipped ({type(ex).__name__}: {ex})")
        _unused_alert(unused, Path(args.pairs).with_name("pair_unused_alerted.json"), now_iso)


if __name__ == "__main__":
    main()
