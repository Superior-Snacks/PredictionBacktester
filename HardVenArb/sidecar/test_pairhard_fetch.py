"""Pins pairHard's Kalshi read (2026-12-22): one query per series, paced, transient failures retried, and a
scaffold that fails WHOLE rather than writing a file with a series missing.

Why: pairHard paged through every open Kalshi event (81 pages, 316 MB) back to back with no retry, so one bad page
failed the run. From 12-21 12:51 it failed on every run and cross_pairs.json froze for 28 hours (no tennis pairs
for two days). No network here - requests.get and time.sleep are replaced.

Run: python -m pytest test_pairhard_fetch.py -q     (from HardVenArb/sidecar)
"""
import json
import sys
from pathlib import Path

import pytest
import requests

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))   # pairHard.py lives one level up
import pairHard                                                    # noqa: E402


class FakeResp:
    def __init__(self, status=200, body=None, headers=None):
        self.status_code = status
        self._body = body if body is not None else {"events": [], "cursor": ""}
        self.headers = headers or {}

    def json(self):
        return self._body

    def raise_for_status(self):
        if self.status_code >= 400:
            raise requests.HTTPError(f"{self.status_code} Error", response=self)


@pytest.fixture
def net(monkeypatch):
    """Scripted Kalshi: `net.script` is a list of FakeResp / exceptions served in order; every call is recorded."""
    class Net:
        script, calls, sleeps = [], [], []
    n = Net()
    n.script, n.calls, n.sleeps = [], [], []

    def fake_get(url, params=None, timeout=None):
        n.calls.append((url, dict(params or {})))
        item = n.script.pop(0)
        if isinstance(item, Exception):
            raise item
        return item

    monkeypatch.setattr(pairHard.requests, "get", fake_get)
    monkeypatch.setattr(pairHard.time, "sleep", lambda s: n.sleeps.append(s))
    return n


def ev(series, ticker, n_markets=2):
    return {"series_ticker": series, "event_ticker": ticker, "category": "Sports", "title": f"{ticker} A vs B",
            "markets": [{"ticker": f"{ticker}-{i}"} for i in range(n_markets)]}


# ── one query per series ──────────────────────────────────────────────────────

def test_one_query_per_series_sorted_and_concatenated(net):
    net.script = [FakeResp(body={"events": [ev("KXA", "A1")], "cursor": ""}),
                  FakeResp(body={"events": [ev("KXB", "B1"), ev("KXB", "B2")], "cursor": ""})]
    out = pairHard.fetch_open_events({"KXB", "KXA"})
    assert [c[1].get("series_ticker") for c in net.calls] == ["KXA", "KXB"]
    assert all(c[1]["status"] == "open" and c[1]["with_nested_markets"] == "true" for c in net.calls)
    assert [e["event_ticker"] for e in out] == ["A1", "B1", "B2"]


def test_pauses_between_requests_never_before_the_first(net):
    net.script = [FakeResp(), FakeResp(), FakeResp()]
    pairHard.fetch_open_events({"KXA", "KXB", "KXC"})
    assert net.sleeps == [pairHard.KALSHI_PAUSE_SEC] * 2


def test_a_series_with_more_than_one_page_follows_its_cursor(net):
    net.script = [FakeResp(body={"events": [ev("KXA", "A1")], "cursor": "c2"}),
                  FakeResp(body={"events": [ev("KXA", "A2")], "cursor": ""})]
    out = pairHard.fetch_open_events({"KXA"})
    assert "cursor" not in net.calls[0][1] and net.calls[1][1]["cursor"] == "c2"
    assert net.calls[1][1]["series_ticker"] == "KXA"
    assert [e["event_ticker"] for e in out] == ["A1", "A2"]


def test_no_series_is_the_full_listing(net):
    net.script = [FakeResp(body={"events": [ev("KXA", "A1")], "cursor": "c2"}),
                  FakeResp(body={"events": [ev("KXZ", "Z1")], "cursor": ""})]
    out = pairHard.fetch_open_events(None)
    assert all("series_ticker" not in c[1] for c in net.calls)
    assert len(out) == 2


def test_an_empty_series_set_asks_nothing(net):
    assert pairHard.fetch_open_events(set()) == [] and net.calls == []


# ── retries ───────────────────────────────────────────────────────────────────

def test_429_is_retried_after_the_first_wait(net):
    net.script = [FakeResp(429), FakeResp(body={"events": [ev("KXA", "A1")], "cursor": ""})]
    assert len(pairHard.fetch_open_events({"KXA"})) == 1
    assert net.sleeps == [pairHard.KALSHI_RETRY_WAITS[0]]


def test_a_longer_retry_after_header_wins(net):
    net.script = [FakeResp(429, headers={"Retry-After": "30"}), FakeResp()]
    pairHard.fetch_open_events({"KXA"})
    assert net.sleeps == [30.0]


def test_an_unreadable_retry_after_falls_back_to_the_backoff(net):
    net.script = [FakeResp(503, headers={"Retry-After": "Wed, 23 Dec 2026 07:28:00 GMT"}), FakeResp()]
    pairHard.fetch_open_events({"KXA"})
    assert net.sleeps == [pairHard.KALSHI_RETRY_WAITS[0]]


@pytest.mark.parametrize("failure", [requests.ConnectionError("reset"), requests.Timeout("read timed out")])
def test_network_errors_are_retried(net, failure):
    net.script = [failure, FakeResp(body={"events": [ev("KXA", "A1")], "cursor": ""})]
    assert len(pairHard.fetch_open_events({"KXA"})) == 1


def test_retries_run_out_and_raise(net):
    net.script = [FakeResp(500)] * (len(pairHard.KALSHI_RETRY_WAITS) + 1)
    with pytest.raises(requests.HTTPError):
        pairHard.fetch_open_events({"KXA"})
    assert len(net.calls) == len(pairHard.KALSHI_RETRY_WAITS) + 1
    assert net.sleeps == list(pairHard.KALSHI_RETRY_WAITS)


def test_network_errors_running_out_raise_the_last_one(net):
    net.script = [requests.ConnectionError("down")] * (len(pairHard.KALSHI_RETRY_WAITS) + 1)
    with pytest.raises(requests.ConnectionError):
        pairHard.fetch_open_events({"KXA"})


@pytest.mark.parametrize("status", [400, 401, 403, 404])
def test_a_real_refusal_is_not_retried(net, status):
    net.script = [FakeResp(status)]
    with pytest.raises(requests.HTTPError):
        pairHard.fetch_open_events({"KXA"})
    assert len(net.calls) == 1 and net.sleeps == []


# ── main(): which read, and all-or-nothing ────────────────────────────────────

@pytest.fixture
def main_env(monkeypatch, tmp_path):
    seen = {}

    def fake_fetch(series=None):
        seen["series"] = series
        return [ev("KXITFMATCH", "KXITFMATCH-26DEC23AAABBB"), ev("KXOTHER", "KXOTHER-1")]

    monkeypatch.setattr(pairHard, "fetch_open_events", fake_fetch)
    monkeypatch.setattr(pairHard, "kalshi_trading_paused", lambda: False)
    monkeypatch.setattr(pairHard.sports_cfg, "moneyline_series", lambda: {"KXITFMATCH", "KXWTAMATCH"})
    # every market settles tomorrow: inside the horizon, after the grace floor
    tomorrow = (pairHard.dt.datetime.now(pairHard.dt.timezone.utc) + pairHard.dt.timedelta(days=1)).isoformat()
    real_close = pairHard._close_date
    monkeypatch.setattr(pairHard, "_close_date", lambda m: real_close({"close_time": tomorrow}))
    out = tmp_path / "pairs.json"
    return seen, out


def run_main(monkeypatch, *argv):
    monkeypatch.setattr(sys, "argv", ["pairHard.py", *argv])
    pairHard.main()


def test_default_scope_asks_only_the_allowlisted_series(monkeypatch, main_env):
    seen, out = main_env
    run_main(monkeypatch, "--out", str(out))
    assert seen["series"] == {"KXITFMATCH", "KXWTAMATCH"}
    rows = json.loads(out.read_text(encoding="utf-8"))
    assert {r["kalshi_ticker"] for r in rows} == {"KXITFMATCH-26DEC23AAABBB-0", "KXITFMATCH-26DEC23AAABBB-1"}


@pytest.mark.parametrize("flag", [["--all"], ["--series", "KXITF"]])
def test_all_and_prefixes_still_read_the_full_listing(monkeypatch, main_env, flag):
    seen, out = main_env
    run_main(monkeypatch, "--out", str(out), *flag)
    assert seen["series"] is None


def test_a_failed_read_leaves_the_pairs_file_untouched(monkeypatch, main_env):
    seen, out = main_env
    out.write_text('[{"kalshi_ticker": "KEEP-ME"}]', encoding="utf-8")

    def broken(series=None):
        raise requests.HTTPError("429 Too Many Requests")

    monkeypatch.setattr(pairHard, "fetch_open_events", broken)
    with pytest.raises(requests.HTTPError):
        run_main(monkeypatch, "--out", str(out))
    assert json.loads(out.read_text(encoding="utf-8")) == [{"kalshi_ticker": "KEEP-ME"}]
