"""Ice hockey team names (pair_pinnacle, 2026-12-16): every club of SM Liiga, SHL and KHL as Kalshi spells it must pair
the club Pinnacle lists, on the right side, whoever the opponent is - and the side checks that run after the matcher
must agree with it. Found when 27 of the first 46 European games Pinnacle listed never paired: Kalshi writes the
Finnish clubs with their city, and two Swedish games were matched right and then cleared as MIS-ORIENTED because the
check cut accented letters out of "Färjestad" and "Skellefteå".

Names: Kalshi = every yes_sub_title of the series' public events; Pinnacle = guest /leagues/{1401,1517,1484}/matchups,
all read 2026-12-16. Offline.

    python test_pair_hockey_names.py          # exit 0 = all pass
"""
from __future__ import annotations
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
sys.argv = sys.argv[:1]
import pair_pinnacle as P  # noqa: E402
from pair_auto import _best_book_game, _book_name, _expected_sports, _norm, _team_sim, kalshi_key  # noqa: E402

PASS = FAIL = 0


def check(name, ok, got=""):
    global PASS, FAIL
    if ok:
        PASS += 1
        print(f"  PASS  {name}")
    else:
        FAIL += 1
        print(f"  FAIL  {name}" + (f"  (got {got})" if got != "" else ""))


LIIGA = {"HIFK Helsinki": "HIFK", "HPK Hameenlinna": "HPK", "JYP Jyvaskyla": "Jyp", "Jokerit Helsinki": "Jokerit",
         "KalPa Kuopio": "Kalpa", "Kiekko-Espoo": "Kiekko-Espoo", "KooKoo Kouvola": "Kookoo",
         "Lahti Pelicans": "Pelicans", "Lukko Rauma": "Lukko", "Mikkelin Jukurit": "Mikkelin Jukurit",
         "Oulun Karpat": "Oulun Karpat", "Porin Assat": "Assat", "SaiPa Lappeenranta": "SaiPa", "TPS Turku": "TPS",
         "Tampereen Ilves": "Ilves", "Tappara Tampere": "Tappara", "Vaasan Sport": "Vaasan Sport"}
SHL = {"Brynas IF": "Brynas IF", "Djurgardens IF": "Djurgardens IF", "Frolunda HC": "Frolunda HC",
       "Färjestad": "Farjestads BK", "HC Orebro": "HC Orebro", "HV71": "HV 71", "IF Bjorkloven": "IF Bjorkloven",
       "Linkoping HC": "Linkopings HC", "Lulea Hockey": "Lulea", "Malmo Redhawks": "Malmo IF", "Rogle BK": "Rogle BK",
       "Skellefteå": "Skelleftea AIK", "Timra IK": "Timra IK", "Växjö Lakers": "Vaxjo Lakers"}
KHL = {"Admiral Vladivostok": "Admiral Vladivostok", "Ak Bars Kazan": "AK Bars Kazan", "Amur Khabarovsk": "Amur Khabarovsk",
       "Avtomobilist Yekaterinburg": "Avtomobilist Yekaterinburg", "CSKA Moscow": "CSKA Moscow",
       "Dinamo Minsk": "HC Dinamo Minsk", "HC Barys": "HC Barys", "HC Dynamo Moscow": "HC Dynamo Moscow",
       "HC Sochi": "HC Sochi", "HK Avangard Omsk": "HK Avangard Omsk", "Lada Togliatti": "HC Lada Togliatti",
       "Lokomotiv Yaroslavl": "Lokomotiv Yaroslavl", "Metallurg Magnitogorsk": "Metallurg Magnitogorsk",
       "Neftekhimik Nizhnekamsk": "Neftekhimik Nizhnekamsk", "SKA St. Petersburg": "SKA Saint Petersburg",
       "Salavat Yulaev UFA": "Salavat Yulaev Ufa", "Severstal Cherepovets": "Severstal Cherepovets",
       "Shanghai Dragons": "Shanghai Dragons", "Sibir Novosibirsk": "Sibir Novosibirsk",
       "Spartak Moscow": "HC Spartak Moscow", "Torpedo Nizhny Novgorod": "Torpedo N. Novgorod",
       "Traktor Chelyabinsk": "HC Traktor Chelyabinsk"}
NHL = {"New York R": "New York Rangers", "New York I": "New York Islanders", "New Jersey": "New Jersey Devils",
       "Los Angeles": "Los Angeles Kings", "Utah": "Utah Mammoth", "Vegas": "Vegas Golden Knights",
       "St. Louis": "St. Louis Blues", "Montreal": "Montreal Canadiens", "Carolina": "Carolina Hurricanes",
       "Washington": "Washington Capitals"}


def board_game(gid, home, away, lid, league, start="2026-12-17T18:00:00Z"):
    return {"start": start, "three_way": False, "teams": {_book_name(home): f"{lid}:{gid}:home", _book_name(away): f"{lid}:{gid}:away"},
            "draw": None, "league": lid, "sport": "Hockey", "league_name": league}


def book_of(games):
    out: dict = {}
    for g in games:
        out.setdefault(frozenset(g["teams"]), []).append(g)
    return out


for n, (label, series, lid, names, full) in enumerate([
        ("Finland - SM Liiga", "KXLIIGAGAME", 1401, LIIGA, 17), ("Sweden - SHL", "KXSHLGAME", 1517, SHL, 14),
        ("Russia - Kontinental Hockey League", "KXKHLGAME", 1484, KHL, 22), ("NHL", "KXNHLGAME", 1456, NHL, 10)], 1):
    print(f"\n[{n}] {label}: every club v every other, through the real matcher")
    check(f"{full} clubs on the list", len(names) == full, len(names))
    bad_match, bad_side, bad_audit, games_n, resolved = [], [], [], 0, set()
    clubs = sorted(names)
    # a full board: every possible game of the league at once, so a name that could also take another game would show
    board, gid = [], 0
    for i, a in enumerate(clubs):
        for b in clubs[i + 1:]:
            gid += 1
            board.append(board_game(gid, names[a], names[b], lid, label))
    book = book_of(board)
    for a in clubs:
        for b in clubs:
            if a == b:
                continue
            games_n += 1
            tk = f"{series}-26DEC171300XXXYYY-AAA"
            e = {"kalshi_ticker": tk, "event_title": f"{a} vs {b}", "kalshi_outcome": a, "label": f"{a} wins",
                 "event_id": tk.rsplit("-", 1)[0], "settlement_date": "2026-12-17"}
            key = kalshi_key(e)
            teams = frozenset(P._canon_team(t, tk) for t in key[1])
            exp = _expected_sports(tk)
            got = [g for g in book.get(teams, []) if g["sport"].upper() in exp] or _best_book_game(teams, book, 100, exp)[0]
            want = {_book_name(names[a]), _book_name(names[b])}
            if not got or set(got[0]["teams"]) != want:
                bad_match.append((a, b, sorted(got[0]["teams"]) if got else None))
                continue
            yes = P._pick_yes_team(P._canon_team(key[0], tk), got[0]["teams"].keys(), tk)
            if yes == _book_name(names[a]):
                resolved.add(frozenset((a, b)))
            elif yes:
                bad_side.append((a, b, yes))
            if not P._names_agree(tk, a, names[a]) or P._names_agree(tk, a, names[b]):
                bad_audit.append((a, b, P._names_agree(tk, a, names[a]), P._names_agree(tk, a, names[b])))
    check(f"all {games_n} titles find their own game", not bad_match, bad_match[:5])
    check("...never with YES on the other club", not bad_side, bad_side[:5])
    # One market of a game may be refused as too close to call ("Spartak Moscow" against CSKA Moscow / HC Dynamo
    # Moscow): the game pairs through its other market, as Spartak v Dynamo did on 12-15.
    lost = [sorted(p) for p in ({frozenset((a, b)) for a in clubs for b in clubs if a != b} - resolved)]
    check("...and every game resolves through at least one of its two markets", not lost, lost[:5])
    check("...and the side check agrees with that club and with no opponent", not bad_audit, bad_audit[:5])

print("\n[5] what went wrong, name by name")
T = "KXSHLGAME-26DEC171300HCOFAR-FAR"
check("'Färjestad' agrees with Farjestads BK (was cleared as MIS-ORIENTED)", P._names_agree(T, "Färjestad", "Farjestads BK"))
check("...and not with HC Orebro", not P._names_agree(T, "Färjestad", "HC Orebro"))
check("'Skellefteå' agrees with Skelleftea AIK", P._names_agree(T, "Skellefteå", "Skelleftea AIK"))
check("'New York R' does NOT agree with the Islanders (shares 'new' and 'york')",
      not P._names_agree("KXNHLGAME-26DEC20NYRNYI-NYR", "New York R", "New York Islanders"))
check("SKA is not CSKA", _team_sim(P._canon_team("ska st petersburg", "KXKHLGAME-X-Y"), "cska moscow") < 100)
check("an empty name agrees with nothing", not P._names_agree(T, "", "Farjestads BK") and not P._names_agree(T, "HV71", ""))
check("the token test folds accents", P._name_tok3("Skellefteå") == {"skelleftea"}, P._name_tok3("Skellefteå"))
check("...and reads an unaccented name exactly as before", P._name_tok3("St. John's (NY) 76ers") == {"john", "ers"},
      P._name_tok3("St. John's (NY) 76ers"))

print("\n[6] no hockey name reaches another sport")
leaks = [k for k in P._HOCKEY_ONLY_ALIASES if P._canon(k) != k or P._bb_alias(k) != k]
check("every key is untouched by the shared and the basketball tables", not leaks, leaks)
for series in ("KXATPMATCH", "KXITFWMATCH", "KXNFLGAME", "KXMLBGAME", "KXNBAGAME", "KXCS2GAME", "KXEPLGAME"):
    moved = [k for k, v in P._HOCKEY_ONLY_ALIASES.items() if P._canon_team(k, f"{series}-X-Y") == v]
    check(f"{series}: none of them applies", not moved, moved)
check("the German aliases still work", P._canon_team("red bull munich", "KXDELGAME-X-Y") == "munchen")

print("\n[7] a listed hockey game that no row paired is reported - and the daily goals special is not a game")
NOW = P._pin_dt("2026-12-17T11:00:00Z")
G = book_of([board_game("1", "Lulea", "Frolunda HC", 1517, "Sweden - SHL"),
             board_game("2", "HV 71", "Brynas IF", 1517, "Sweden - SHL"),
             board_game("3", "Home Goals", "Away Goals", 1456, "NHL", "2026-12-18T00:06:00Z"),
             board_game("4", "Boston Bruins", "St. Louis Blues", 1456, "NHL", "2026-12-18T00:07:00Z"),
             board_game("5", "Hershey Bears", "Utica Comets", 1264, "USA - American Hockey League", "2026-12-18T00:00:00Z")])


def row(ev, title, code, out, yes="", no="", yn="", nn=""):
    return {"kalshi_ticker": f"{ev}-{code}", "event_id": ev, "event_title": title, "kalshi_outcome": out,
            **({"hardven_yes_token": yes, "hardven_no_token": no, "hardven_yes_name": yn, "hardven_no_name": nn} if yes else {})}


rows = [row("KXSHLGAME-26DEC171300FROLUL", "Frolunda HC vs Lulea Hockey", "FRO", "Frolunda HC"),
        row("KXSHLGAME-26DEC171300BRYHV7", "Brynas IF vs HV71", "BRY", "Brynas IF", "1517:2:away", "1517:2:home", "brynas if", "hv 71"),
        row("KXNHLGAME-26DEC17STLBOS", "St. Louis vs Boston", "STL", "St. Louis", "1456:4:away", "1456:4:home", "st louis blues", "boston bruins")]
U = {u["game"]: u for u in P.board_unused(rows, G, set(), [], now=NOW)}
check("exactly the one unpaired game is reported", sorted(U) == ["1"], sorted(U))
check("...with its Kalshi event", U.get("1", {}).get("kalshi") == "Frolunda HC vs Lulea Hockey", U.get("1"))

print(f"\n{'=' * 58}\n  {PASS} passed, {FAIL} failed\n{'=' * 58}")
sys.exit(1 if FAIL else 0)
