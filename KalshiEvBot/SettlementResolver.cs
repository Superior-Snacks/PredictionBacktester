using System.Net;
using System.Text.Json;
using PredictionBacktester.Engine.LiveExecution;

namespace KalshiEvBot;

/// <summary>
/// Asks Kalshi how a market ended and writes the answer down permanently.
///
/// <para><b>The live lookup is not an archive.</b> Measured 2026-11-04: <c>/markets/{ticker}</c> answers 404
/// for EVERY market about 65 days after it settles, and <c>/historical/markets/{ticker}</c> has it from then
/// on. So a live 404 is asked again of the archive, and only a 404 from both is a lost market. The outcome is
/// still banked the moment it arrives, which makes this a WRITER first and a reader second: every answer
/// goes straight into an append-only <see cref="SettlementStore"/>, and nothing is ever re-derived from the
/// venue afterwards.</para>
///
/// <para>That is also why <see cref="WatchAsync"/> exists: the live bot polls its own markets and banks
/// each result within minutes of settlement, rather than waiting for someone to run <c>--resolve</c>.</para>
///
/// <para>A 404 from both lookups is recorded as the terminal status <c>"gone"</c>, distinct from
/// <c>"active"</c>. That distinction is the whole point: "we never got an answer" must be visible in the
/// data, not hidden as a market that is forever pending.</para>
///
/// <para>Field shape verified live 2026-08-21: <c>status</c> is <c>"active"</c>/<c>"finalized"</c> (never
/// "open"), <c>result</c> is <c>""</c> until final then <c>"yes"</c>/<c>"no"</c>. A played match finalizes
/// within the hour; a postponed one sits active for days against a fallback <c>close_time</c> two weeks out.</para>
/// </summary>
public sealed class SettlementResolver
{
    private readonly Func<string, Task<JsonDocument>> _live, _archive;
    private readonly SettlementStore _store;
    private Dictionary<string, SettlementRecord> _known;
    // Guards _known. The settle loop writes it while the status line counts it from another thread, and a plain
    // Dictionary that gains a key mid-count throws "Collection was modified" - on 2026-10-28 that silently ended
    // the 30-second status line for the rest of the run. Nothing outside this class sees the live dictionary.
    private readonly object _gate = new();

    public int Fetched { get; private set; }
    /// <summary>Of <see cref="Fetched"/>, the answers that came from the historical archive.</summary>
    public int Archived { get; private set; }
    public int NewlyFinal { get; private set; }
    public int Gone { get; private set; }
    /// <summary>Lookups that got no answer (network, timeout, 5xx). In a <see cref="ResolveAsync"/> pass: one per
    /// market still unanswered after the pass's retry; a blip the retry got back is <see cref="Recovered"/>.</summary>
    public int Failed { get; private set; }
    /// <summary>Lookups a <see cref="ResolveAsync"/> pass got on its retry, after the first try failed.</summary>
    public int Recovered { get; private set; }

    /// <summary>How long a <see cref="ResolveAsync"/> pass waits before asking again for the lookups that failed.
    /// Long enough to ride out a dropped connection or a DNS hiccup (2026-12-09 12:07: eight lookups of Kalshi's
    /// hostname failed inside one minute), and only ever spent when something failed.</summary>
    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(15);

    public SettlementStore Store => _store;

    public SettlementResolver(KalshiOrderClient kalshi, SettlementStore? store = null)
        : this(t => kalshi.GetMarketAsync(t), t => kalshi.GetHistoricalMarketAsync(t), store) { }

    /// <summary>The venue as its two lookups, so the self-test can stand in for Kalshi.</summary>
    internal SettlementResolver(Func<string, Task<JsonDocument>> live, Func<string, Task<JsonDocument>> archive,
                                SettlementStore? store = null)
    {
        _live    = live;
        _archive = archive;
        _store   = store ?? new SettlementStore();
        _known   = _store.LoadLatest();
    }

    /// <summary>A copy, safe to enumerate on any thread while the settle loop keeps writing.</summary>
    public IReadOnlyDictionary<string, SettlementRecord> Known
    {
        get { lock (_gate) return new Dictionary<string, SettlementRecord>(_known, _known.Comparer); }
    }

    /// <summary>Final / walkover / gone / all records, counted under the lock: the status line's numbers,
    /// without a copy.</summary>
    public (int Final, int Walkover, int Gone, int Total) Counts()
    {
        lock (_gate)
        {
            int fin = 0, walk = 0, gone = 0;
            foreach (var r in _known.Values)
            {
                if (r.IsFinal) fin++;
                if (r.IsWalkover) walk++;
                if (r.IsGone) gone++;
            }
            return (fin, walk, gone, _known.Count);
        }
    }

    /// <summary>Markets with no terminal record yet — the only ones still worth a request.</summary>
    public List<string> Pending(IEnumerable<string> tickers)
    {
        var all = tickers.Distinct(StringComparer.Ordinal).ToList();
        lock (_gate) return all.Where(t => !(_known.TryGetValue(t, out var r) && r.Terminal)).ToList();
    }

    /// <summary>
    /// Fetches one market and banks the answer. Returns the record, or null if the request failed in a way
    /// that is not informative (network, 5xx) — those are retried later rather than recorded, because
    /// writing them as terminal would throw away a result we could still have got.
    /// </summary>
    public async Task<SettlementRecord?> FetchAndStoreAsync(string ticker)
    {
        try
        {
            string source = SettlementRecord.SourceLive;
            JsonDocument fetched;
            try { fetched = await _live(ticker); }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // The live lookup forgets a market about 65 days after it settles and the archive keeps it, so
                // a live 404 is a question for the archive, not a verdict. The archive's own 404 is the verdict.
                fetched = await _archive(ticker);
                source  = SettlementRecord.SourceArchive;
            }
            using var doc = fetched;
            var m = doc.RootElement.TryGetProperty("market", out var mk) ? mk : doc.RootElement;
            string S(string k) => m.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String
                                ? (v.GetString() ?? "") : "";

            var rec = new SettlementRecord(ticker, S("status"), S("result"), S("title"), S("event_ticker"),
                                           S("close_time"), S("expected_expiration_time"), DateTime.UtcNow,
                                           SettlementValue: S("settlement_value_dollars"), Source: source);
            Fetched++;
            if (source == SettlementRecord.SourceArchive) Archived++;

            // Only write when something CHANGED, or when it is terminal. An active market re-checked every
            // ten minutes for a fortnight would otherwise add two thousand identical lines per market.
            bool known;
            SettlementRecord? prev;
            lock (_gate) known = _known.TryGetValue(ticker, out prev);
            if (!known || prev!.Status != rec.Status || prev.Result != rec.Result)
            {
                _store.Append(rec);
                lock (_gate) _known[ticker] = rec;
                if (rec.IsFinal) NewlyFinal++;
            }
            return rec;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Neither lookup has it: Kalshi has no record of the market at all. Record that as terminal and
            // unrecoverable — if we never banked a result before this point, that observation is lost, and the
            // data must say so rather than leave the market looking eternally pending.
            SettlementRecord? prev;
            lock (_gate) _known.TryGetValue(ticker, out prev);
            if (prev is { Terminal: true }) return prev;
            if (prev is { IsFinal: true } or { IsWalkover: true })
            {
                // A result already banked outlives the venue forgetting it; a gone line would bury it.
                Console.WriteLine($"[SETTLE] {ticker}: Kalshi has no record of it any more - keeping the result "
                                + $"already banked ({prev.Status} {prev.Result}).");
                return prev;
            }
            var rec = new SettlementRecord(ticker, "gone", "", "", "", "", "", DateTime.UtcNow,
                                           "HTTP 404 on /markets and /historical/markets — Kalshi has no record of it",
                                           Source: SettlementRecord.SourceNeither);
            _store.Append(rec);
            lock (_gate) _known[ticker] = rec;
            Gone++;
            Console.WriteLine($"[SETTLE] {ticker}: GONE from Kalshi (live and archive) with no result banked — "
                            + "that observation is unrecoverable.");
            return rec;
        }
        catch (Exception ex)
        {
            Failed++;
            Console.WriteLine($"[SETTLE] {ticker}: {Why(ex)} (will retry)");
            return null;
        }
    }

    /// <summary>
    /// An exception and what caused it, outermost first. "HttpRequestException: An error occurred while sending the
    /// request" says nothing on its own; the socket error under it ("forcibly closed by the remote host", "No such
    /// host is known") says whether it was the venue or this machine's connection. On 2026-12-09 only the outer line
    /// was printed, and the cause had to be pieced together from the sidecar's and Windows' logs.
    /// </summary>
    internal static string Why(Exception ex)
    {
        var parts = new List<string>();
        for (Exception? e = ex; e is not null && parts.Count < 4; e = e.InnerException)
        {
            string s = $"{e.GetType().Name}: {e.Message}";
            if (!parts.Contains(s)) parts.Add(s);
        }
        return string.Join(" <- ", parts);
    }

    /// <summary>Batch resolve, for <c>--resolve</c>. Only touches markets without a terminal record.
    ///
    /// <para><b>ONE RETRY, <see cref="RetryDelay"/> AFTER THE PASS.</b> A failed lookup costs nothing - it is never
    /// written down, so the next run simply asks again - but the radar counts it and turns red. On 2026-12-09 this
    /// machine's connection dropped about one request in 300 from 00:31 to 13:10 UTC, and the radar that ran in the
    /// middle of it went red over lookups a second try would have got. So whatever fails is asked once more after
    /// the pass, and <see cref="Failed"/> counts only the markets still unanswered then: a connection down for a
    /// whole pass and the wait after it, which is worth a red line.</para>
    /// </summary>
    public async Task<Dictionary<string, SettlementRecord>> ResolveAsync(IEnumerable<string> tickers,
                                                                         CancellationToken ct = default)
    {
        var pending = Pending(tickers);
        var missed  = new List<string>();
        int i = 0;
        foreach (var t in pending)
        {
            ct.ThrowIfCancellationRequested();
            if (await FetchAndStoreAsync(t) is null) missed.Add(t);
            if (++i % 20 == 0) Console.Write($"\r[SETTLE] {i}/{pending.Count}…");
            await Task.Delay(120, ct);      // polite: a batch job, not a hot path
        }
        if (i >= 20) Console.WriteLine($"\r[SETTLE] {i}/{pending.Count} done.          ");

        if (missed.Count > 0)
        {
            Console.WriteLine($"[SETTLE] asking again in {RetryDelay.TotalSeconds:0}s for the {missed.Count} "
                            + "lookup(s) that got no answer.");
            await Task.Delay(RetryDelay, ct);
            var still = new List<string>();
            foreach (var t in missed)
            {
                ct.ThrowIfCancellationRequested();
                if (await FetchAndStoreAsync(t) is null) still.Add(t);
                await Task.Delay(120, ct);
            }
            // Each market counts once however often it was asked: the first try's failures are either recovered
            // now or counted again by the retry. A delta, not an assignment, so the watch loop that shares this
            // resolver in --once and --verify keeps its own count.
            Failed    -= missed.Count;
            Recovered += missed.Count - still.Count;
            Console.WriteLine(still.Count == 0
                ? $"[SETTLE] retry: all {missed.Count} answered."
                : $"[SETTLE] retry: {missed.Count - still.Count} of {missed.Count} answered; still no answer for "
                  + string.Join(", ", still.Take(8)) + (still.Count > 8 ? $" and {still.Count - 8} more" : "")
                  + " - the next run asks again.");
        }

        var fresh = _store.LoadLatest();
        lock (_gate) _known = fresh;
        return new Dictionary<string, SettlementRecord>(fresh, fresh.Comparer);
    }

    /// <summary>
    /// Background loop for the live bot: bank every settlement while the venue still has it.
    ///
    /// <para>This is the half that actually protects the data. A market settles within the hour of the
    /// match, so polling its own watchlist every few minutes captures the result long before any purge —
    /// whereas a <c>--resolve</c> run days later is a race we can only lose, and lose silently.</para>
    /// </summary>
    public async Task WatchAsync(Func<IEnumerable<string>> tickers, CancellationToken ct)
    {
        var every = TimeSpan.FromMinutes(Math.Max(1, EvConfig.Env("EV_SETTLE_POLL_MIN", 10)));
        Console.WriteLine($"[SETTLE] watching for settlements every {every.TotalMinutes:0} min → {_store.Path}");

        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(every, ct); } catch (OperationCanceledException) { break; }
            try
            {
                var pending = Pending(tickers());
                if (pending.Count == 0) continue;
                int before = NewlyFinal, gone = Gone;
                foreach (var t in pending)
                {
                    if (ct.IsCancellationRequested) break;
                    await FetchAndStoreAsync(t);
                    await Task.Delay(150, ct);
                }
                if (NewlyFinal > before || Gone > gone)
                    Console.WriteLine($"[SETTLE] banked {NewlyFinal - before} new result(s)"
                                    + (Gone > gone ? $", {Gone - gone} market(s) went missing" : "")
                                    + $" — {Counts().Final} final on record");
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { Console.WriteLine($"[SETTLE] watch error: {ex.GetType().Name}: {ex.Message}"); }
        }
    }
}
