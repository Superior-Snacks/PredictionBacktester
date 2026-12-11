using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KalshiEvBot;

/// <summary>One prediction, stripped to what grading needs. Sourced from either telemetry or snapshot rows.</summary>
public sealed record Obs(
    string Ticker, string Side, DateTime At, double PProp, double PShin, double PUsed,
    double RestAsk, double Cost, double Ev, int Contracts, bool InPlay, double OracleAgeMs,
    bool IsSignal, bool? Won, int WsVerified,   // WsVerified: 1 yes, 0 no, -1 the row predates the column
    string Regime, string Decision,             // who moved first, and what the bot did about it
    // Defaulted, because every row logged before derivatives existed has no such column and Csv.Str
    // returns "" for it. Those rows ARE moneylines, so the default states a fact rather than papering
    // over a gap — but it does mean this column cannot distinguish "moneyline" from "logged before
    // the split existed", which only matters if a derivative is ever back-dated into an old file.
    string MarketType = "moneyline",
    // WsDepthToLimit at screen time: contracts on the WS ladder at-or-better than our limit. -1 is a
    // SENTINEL (the WS ask sat above the limit, so the ladder never reached it), not a small depth; NaN
    // when the row predates the column. See section 5's fillable split for why it is here.
    double WsDepth = double.NaN,
    // |WsRestGapCents| as logged. Only read by Finalize's source-gap exclusion, but it must travel with
    // the row so the exclusion can stay at LOAD time (retunable) while the parsed row is cached.
    double SrcGapCents = double.NaN);

/// <summary>
/// Grades logged predictions against Kalshi settlement.
///
/// <para><b>This measures the MODEL, not the money.</b> A signal at p≈0.28 carries a payoff standard
/// deviation near 0.45 against a ~0.02 edge, and contracts inside one signal share an outcome, so detecting
/// that edge in realised P&amp;L at 2σ needs on the order of a thousand settled signals. Asking instead
/// whether <c>P_true</c> is CALIBRATED pools every logged row — signal or not — and a few hundred
/// settlements then resolve the 2–4 point bias that would eat the whole edge. The P&amp;L section is
/// reported last and should be read as colour, not as evidence.</para>
///
/// <para><b>One observation per (ticker, side) by default.</b> The re-check cooldown logs the same live
/// opportunity every 15s — one market produced six rows in five minutes — and those rows share a single
/// outcome. Counting them as six independent trials would shrink every confidence interval by more than
/// a factor of two and manufacture significance out of a repeat.</para>
/// </summary>
public static class Calibration
{
    /// <summary>Tickers whose Pinnacle token pointed at the OPPONENT — their P_true is the COMPLEMENT of
    /// the truth, so every EV from them is a phantom of roughly |1-2p| while the venues actually agree.
    ///
    /// <para>Read from <c>ev_misoriented.json</c> rather than compiled in, so a refined diagnosis is an edit
    /// instead of a rebuild — one listed entry is ambiguous by construction (a flip near p=0.5 is nearly
    /// undetectable) and must stay reversible.</para>
    ///
    /// <para><b>The rows are EXCLUDED here, never deleted from the telemetry.</b> Those CSVs are the
    /// append-only record this milestone is made of; destroying evidence to clean a report is how a wrong
    /// call becomes permanent.</para></summary>
    public static HashSet<string> MisorientedTickers()
    {
        var outp = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string path = Path.Combine(Directory.GetCurrentDirectory(), "ev_misoriented.json");
            if (!File.Exists(path)) return outp;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty("tickers", out var t)
                && t.ValueKind == System.Text.Json.JsonValueKind.Object)
                foreach (var m in t.EnumerateObject()) outp.Add(m.Name);
        }
        catch (Exception ex) { Console.WriteLine($"[CAL] ev_misoriented.json unreadable: {ex.Message}"); }
        return outp;
    }

    /// <summary>How many rows the last FromTelemetry call dropped as mis-oriented, for the coverage line.</summary>
    public static int LastMisorientedDropped { get; private set; }

    /// <summary>Rows dropped because the WS book and the REST valuation disagreed by more than this many
    /// CENTS. Mirrors the live bot's EV_MAX_WS_REST_GAP so the report grades the rule the bot now runs.</summary>
    public static double MaxSourceGapCents => Env("EV_MAX_WS_REST_GAP", 0.03) * 100.0;
    public static int LastSourceGapDropped { get; private set; }

    /// <summary>How far back the per-row LISTINGS go (sections 5 and 7). 0 = everything.
    ///
    /// <para>The listings grew to 885 signals and 328 fills by 2026-09-22 - a thousand lines that push the
    /// sections which actually answer something off the top of the terminal, and make the report unpastable.
    /// Only the LISTS are trimmed: every number above them is still computed over the whole dataset, and the
    /// full report is on disk and in the Discord attachment. `EV_REPORT_LIST_HOURS=0` restores the lot.</para></summary>
    public static double ListHours => Env("EV_REPORT_LIST_HOURS", 48);

    /// <summary>The cutoff for the listings: the newest row in the data, less <see cref="ListHours"/>.
    /// Anchored to the DATA, not the wall clock, so a report run days later still shows the last session
    /// rather than an empty list.</summary>
    private static DateTime ListCutoff(DateTime newest)
        => ListHours <= 0 || newest == DateTime.MinValue ? DateTime.MinValue : newest.AddHours(-ListHours);

    /// <summary>In-play rows dropped for a quote older than the live gate — a feed that was already dying.</summary>
    public static double MaxInPlayAgeMs => Env("EV_ORACLE_MAX_AGE_INPLAY_MS", 1000);
    public static int LastStaleAgeDropped { get; private set; }
    /// <summary>SIGNAL rows inside Kalshi's weekly maintenance window (Thu 03:00-05:00 ET): the order gateway
    /// refuses everything, so a signal there says nothing about the strategy. 2026-09-17: 66 signals
    /// in two hours, every one "fillable" on the WS book, none buyable. Non-signal rows are kept - they
    /// grade the oracle, which the gateway does not touch.</summary>
    public static int LastMaintenanceDropped { get; private set; }
    /// <summary>SIGNAL rows inside a closure the live bot RECORDED (ev_venue_closures.jsonl) outside the scheduled
    /// window - an unplanned halt. Same reasoning: a frozen book against a moving Pinnacle, never buyable.</summary>
    public static int LastClosureDropped { get; private set; }
    /// <summary>Signals whose order attempt came back as a VENUE error (order log Status "error:...",
    /// within 10s): a miss that was ours or the venue's, not the book's. Drops the strays the window
    /// does not cover, and whatever the next outage produces.</summary>
    public static int LastVenueErrorDropped { get; private set; }

    private static double Env(string k, double d)
        => double.TryParse(Environment.GetEnvironmentVariable(k), System.Globalization.NumberStyles.Any,
                           CultureInfo.InvariantCulture, out var v) ? v : d;

    /// <summary>Turns raw telemetry rows into gradeable observations.</summary>
    public static List<Obs> FromTelemetry(IEnumerable<Dictionary<string, string>> rows,
                                          IReadOnlyDictionary<string, SettlementRecord> settled)
        => Finalize(rows.Select(ObsFromRow).Where(o => o is not null)!, settled);

    /// <summary>The row-only half: one CSV row to an <see cref="Obs"/> with <c>Won</c> unset and no
    /// exclusions applied. Everything here depends on the row alone, which is what makes the result
    /// cacheable per file (<see cref="ReportCache"/>). Null when the row names no ticker/side.</summary>
    public static Obs? ObsFromRow(Dictionary<string, string> r)
    {
        string ticker = Csv.Str(r, "Ticker"), side = Csv.Str(r, "Side");
        if (ticker.Length == 0 || side.Length == 0) return null;
        DateTime.TryParse(Csv.Str(r, "Timestamp"), CultureInfo.InvariantCulture,
                          DateTimeStyles.RoundtripKind, out var at);
        return new Obs(
            ticker, side, at,
            Csv.Num(r, "PTrueProp"), Csv.Num(r, "PTrueShin"), Csv.Num(r, "PTrueUsed"),
            Csv.Num(r, "KalshiRestAsk"), Csv.Num(r, "CostPerContract"), Csv.Num(r, "Ev"),
            Csv.Int(r, "Contracts"), Csv.Str(r, "InPlay") == "1", Csv.Num(r, "OracleAgeMs"),
            Csv.Str(r, "Decision") == "SIGNAL", null,
            Csv.Str(r, "OracleWsVerified") is "1" ? 1 : Csv.Str(r, "OracleWsVerified") is "0" ? 0 : -1,
            Csv.Str(r, "MoveRegime"), Csv.Str(r, "Decision"),
            Csv.Str(r, "MarketType") is { Length: > 0 } mt ? mt : "moneyline",
            Csv.Num(r, "WsDepthToLimit"),
            Math.Abs(Csv.Num(r, "WsRestGapCents")));
    }

    /// <summary>The load-time half: the exclusions that may be retuned or whose inputs change between runs
    /// (mis-oriented list, source-gap and in-play-age gates), and the settlement outcome. Runs over cached
    /// and freshly parsed rows alike, so a cache can never freeze a rule.</summary>
    public static List<Obs> Finalize(IEnumerable<Obs> rows, IReadOnlyDictionary<string, SettlementRecord> settled,
                                     IReadOnlyList<(string Ticker, string Side, DateTime At)>? venueErrors = null)
    {
        var outp = new List<Obs>();
        var misoriented = MisorientedTickers();
        int droppedMis = 0, droppedGap = 0, droppedAge = 0, droppedMaint = 0, droppedClosure = 0, droppedVenue = 0;
        // ticker|side -> sorted attempt times that errored at the venue
        var errIdx = new Dictionary<string, List<DateTime>>(StringComparer.Ordinal);
        foreach (var (tk, sd, at) in venueErrors ?? Array.Empty<(string, string, DateTime)>())
        {
            string k = tk + "|" + sd;
            if (!errIdx.TryGetValue(k, out var l)) errIdx[k] = l = new List<DateTime>();
            l.Add(at);
        }
        foreach (var l in errIdx.Values) l.Sort();
        bool ErroredAtVenue(string tk, string sd, DateTime at)
        {
            if (!errIdx.TryGetValue(tk + "|" + sd, out var l)) return false;
            int lo = 0, hi = l.Count;                              // first error at or after `at` - 10s
            var from = at.AddSeconds(-10);
            while (lo < hi) { int mid = (lo + hi) / 2; if (l[mid] < from) lo = mid + 1; else hi = mid; }
            return lo < l.Count && l[lo] <= at.AddSeconds(10);
        }
        foreach (var o in rows)
        {
            string ticker = o.Ticker, side = o.Side;
            if (misoriented.Contains(ticker)) { droppedMis++; continue; }
            // THE VENUE WAS CLOSED. Kalshi's weekly maintenance refuses orders while reads keep working, so a
            // signal in that window is a perfectly good oracle reading and a perfectly useless strategy one:
            // it enters section 5 as "fillable", section 9 as a convergence sample and the radar as a miss,
            // and none of that was decidable by anything we control. Out, like the mis-oriented rows.
            // Signals only: the other rows in those two hours are oracle readings (P_true vs settlement),
            // which Kalshi's gateway has no bearing on, and sections 2-4 want them. Measured 2026-09-20:
            // 88 signal rows on 17 markets inside the window against ~69,000 rows in total.
            if (o.IsSignal && InKalshiMaintenance(o.At)) { droppedMaint++; continue; }
            // ...and any other closure the live bot recorded. Its HELD signals never reach the order log, so the
            // venue-error rule below cannot see them: 28 of the 39 on 2026-11-05.
            if (o.IsSignal && InRecordedClosure(o.At)) { droppedClosure++; continue; }
            // AND THE ORDER THAT ERRORED. Same logic for any signal whose attempt the venue refused outside
            // the window (one on 2026-08-27; whatever the next outage brings).
            if (o.IsSignal && ErroredAtVenue(ticker, side, o.At)) { droppedVenue++; continue; }
            // THE TWO KALSHI SOURCES DISAGREED, so one of them was stale and nothing can say which. Rows
            // written BEFORE EV_MAX_WS_REST_GAP existed carry Decision=SIGNAL even though the live bot
            // would now suppress them, and grading them would score a rule the bot has abandoned — the
            // same reasoning that already excludes pre-WS-verified rows in section 5.
            //
            // It matters more here than a stale quote usually would, because the gap MANUFACTURES the
            // edge: with a 2c prescreen slack, a row whose WS ask reads 8c high only survives when the
            // REST-based EV is ~+7c. Measured 2026-08-24: 7 of 11 signals in one burst sat past 3c while
            // the all-day base rate was 0.62%.
            double srcGap = o.SrcGapCents;
            if (srcGap > MaxSourceGapCents) { droppedGap++; continue; }
            // A QUOTE THAT WAS AGEING is a feed dying, not a slow tick. The sidecar stamps ts=now only WHILE
            // CONNECTED and serves the stored ts once the session drops, so age climbs with wall-clock the
            // moment the feed goes — and a row can clear the gate on the last poll before it closes.
            // Observed 2026-08-24: the final signal before a session drop sat at 4,855ms against a 5,000ms
            // gate, while p99 across all 312 signals was 546ms. Mirrors the live
            // EV_ORACLE_MAX_AGE_INPLAY_MS so the report grades the rule the bot now runs.
            if (o.InPlay && o.OracleAgeMs > MaxInPlayAgeMs) { droppedAge++; continue; }
            bool? won = settled.TryGetValue(ticker, out var s) ? s.WonFor(side) : null;
            outp.Add(won is null ? o : o with { Won = won });
        }
        LastMisorientedDropped = droppedMis;
        LastSourceGapDropped = droppedGap;
        LastStaleAgeDropped = droppedAge;
        LastMaintenanceDropped = droppedMaint;
        LastClosureDropped = droppedClosure;
        LastVenueErrorDropped = droppedVenue;
        return outp;
    }

    /// <summary>One observation per (ticker, side): the FIRST row we would actually have ACTED on — the
    /// earliest <c>SIGNAL</c> — falling back to the earliest row of any kind when the market never signalled.
    ///
    /// <para><b>First, not last</b>, either way: a later row is closer to the outcome and grading on it
    /// flatters the model for a reason that has nothing to do with the oracle. Preferring the first SIGNAL
    /// keeps that property — it is the first ACTIONABLE moment, not the one nearest the answer.</para>
    ///
    /// <para><b>Why not simply the first row seen.</b> That was the original rule, and it quietly made two
    /// sections unable to answer their own questions. The first row of a market has NO history by
    /// definition, so its regime is always <c>FIRST_LOOK</c> — §4b reported `first_look n=62` and could
    /// never see the 41 settled <c>PINNACLE_LED</c> rows sitting in the same data. And because the first row
    /// is usually a <c>REJECTED_REST</c> screening pass, §2/§3 were calibrating every market we GLANCED at
    /// rather than the ones we would have traded. Both still worth measuring — hence the signals-only line
    /// in §3 — but they are different questions and were being reported as one.</para></summary>
    /// <summary>One observation per ticker+side. The representative row is, in order of preference: the
    /// first SIGNAL at which the WS book showed depth at our limit; else the first SIGNAL; else the first
    /// row of any kind.
    ///
    /// <para><b>Why the first BUYABLE signal and not the first signal.</b> The live path buys a market at
    /// whichever signal the book will fill, which is frequently not the first: measured 2026-09-15, 94 of
    /// 621 settled signal markets started with the book above our limit and became buyable on a later
    /// signal, and the live path filled 56 of them. Picking the first signal filed all 94 under "repriced,
    /// no edge" (graded at a price nobody sold at) while the live path was holding positions in them -
    /// so the telemetry's FILLABLE set was missing a quarter of the strategy's actual fills, and the
    /// live-vs-telemetry edge gap was mostly a classification artefact. Graded at their first buyable
    /// signal those 94 run +3.0c/contract; the 292 that NEVER had depth run -3.1c, which is the honest
    /// no-edge bucket. Sections 2-3 (oracle calibration) move by a rounding error; sections 4-6 now grade
    /// the signal the strategy would actually have traded.</para></summary>
    public static List<Obs> Dedupe(IEnumerable<Obs> obs)
        => obs.GroupBy(o => (o.Ticker, o.Side))
              .Select(g => g.Where(o => o.IsSignal && !double.IsNaN(o.WsDepth) && o.WsDepth > 0)
                            .OrderBy(o => o.At).FirstOrDefault()
                        ?? g.Where(o => o.IsSignal).OrderBy(o => o.At).FirstOrDefault()
                        ?? g.OrderBy(o => o.At).First())
              .ToList();

    /// <summary>Coarse sport from the Kalshi series — <see cref="EvSports.Of"/>, the same function the live-sport
    /// gate routes on, so the report and the router can never disagree about a market. Since 2026-10-08 it
    /// reads the SERIES, not the whole ticker: the old whole-ticker match filed 5 soccer markets as tennis
    /// because their team codes contained "ATP" (WATPET, KATPLO), and it would have filed every NFL market
    /// under soccer, the retired sport.</summary>
    public static string Sport(string ticker) => EvSports.Of(ticker);


    /// <summary>The words of a name for the orientation check: accents stripped ("Jiménez" = "jimenez"),
    /// lower case, letters and digits only, so "Heerae Im" is [heerae, im], "V Team" is [v, team] and
    /// "G2" stays [g2] rather than collapsing into every other one-letter name.</summary>
    internal static string[] NameWords(string s)
    {
        var sb = new System.Text.StringBuilder();
        foreach (char c in (s ?? "").Normalize(System.Text.NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            char l = char.ToLowerInvariant(c);
            sb.Append(l is >= 'a' and <= 'z' or >= '0' and <= '9' ? l : ' ');
        }
        return sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>Do a Kalshi outcome and a Pinnacle selection name the same competitor? Any one of:
    /// <list type="bullet">
    /// <item>the same letters once spaces go: "OG" = "og", "Heerae Im" = "hee rae im";</item>
    /// <item>a shared word of 3+ letters, the original rule. Words, not substrings: "Felipe Meligeni Alves" vs
    /// "Felipe Meligeni Rodrigues Alves" is one player, and a substring test once split them;</item>
    /// <item>every word of the shorter name is a whole word of the longer: "V" in "V Team".</item>
    /// </list>
    /// An alias ("UCF" for "Central Florida") passes none of these. The pairer resolves those from tables this
    /// side cannot see, so the price decides them.</summary>
    internal static bool NamesAgree(string kalshi, string pinnacle)
    {
        string[] a = NameWords(kalshi), b = NameWords(pinnacle);
        if (a.Length == 0 || b.Length == 0) return false;
        if (string.Concat(a) == string.Concat(b)) return true;
        if (a.Where(w => w.Length >= 3).Intersect(b.Where(w => w.Length >= 3), StringComparer.Ordinal).Any()) return true;
        var (s, l) = a.Length <= b.Length ? (a, b) : (b, a);
        return s.All(w => l.Contains(w, StringComparer.Ordinal));
    }

    internal enum PriceSide { CannotJudge, Agrees, Flipped }      // default(PriceSide) must never read as a verdict

    /// <summary>Readings closer to 50/50 than this tell a sound pair from a flipped one by less than a spread.</summary>
    internal const double OrientInformative = 0.08;
    /// <summary>The side the price picks must sit within this of Kalshi's ask (a spread plus a small edge)...</summary>
    internal const double OrientTrack = 0.04;
    /// <summary>...and beat the other side by this much.</summary>
    internal const double OrientMargin = 0.05;
    internal const int OrientMinRows = 5;

    /// <summary>WHOSE PRICE IS THIS? A sound pair has Pinnacle's probability for our side near Kalshi's ask for it.
    /// A flipped pair has its MIRROR there, (1 - P), because the token prices the other competitor. That is
    /// how the ten tickers in ev_misoriented.json were caught (one: |P - ask| 0.225 vs |(1 - P) - ask| 0.017).
    /// Medians over the ticker's REST readings that are at least <see cref="OrientInformative"/> from even.
    /// <para>Neither side tracking is NOT a flip. One NBA ticker had Kalshi's book frozen at 47c for ten
    /// minutes while Pinnacle went 49 -> 63, so |P - ask| 14c and |(1 - P) - ask| 8c. So a verdict needs the
    /// chosen side WITHIN <see cref="OrientTrack"/> and <see cref="OrientMargin"/> clear of the other. Anything
    /// else is CannotJudge.</para></summary>
    internal static (PriceSide Verdict, int N, double Same, double Flip) PriceSignature(IEnumerable<(double P, double Ask)> rows)
    {
        var same = new List<double>(); var flip = new List<double>();
        foreach (var (p, a) in rows)
        {
            if (!(p > 0 && p < 1 && a > 0 && a < 1) || Math.Abs(p - 0.5) < OrientInformative) continue;
            same.Add(Math.Abs(p - a)); flip.Add(Math.Abs(1 - p - a));
        }
        if (same.Count < OrientMinRows) return (PriceSide.CannotJudge, same.Count, double.NaN, double.NaN);
        double ds = MedianOf(same), df = MedianOf(flip);
        var v = df <= OrientTrack + 1e-9 && df + OrientMargin <= ds + 1e-9 ? PriceSide.Flipped
              : ds <= OrientTrack + 1e-9 && ds + OrientMargin <= df + 1e-9 ? PriceSide.Agrees
              : PriceSide.CannotJudge;
        return (v, same.Count, ds, df);
    }

    private static double MedianOf(List<double> v)
    {
        v.Sort();
        int n = v.Count;
        return n == 0 ? double.NaN : n % 2 == 1 ? v[n / 2] : (v[n / 2 - 1] + v[n / 2]) / 2;
    }

    /// <summary>Is each SIGNAL ticker's pair pointing at the right competitor? Two independent tests.
    /// <list type="bullet">
    /// <item>NAMES: the Kalshi outcome against the Pinnacle selection recorded in pair_ledger.jsonl
    /// (<see cref="NamesAgree"/>). Ledger entries since 2026-12-11 also carry the OTHER selection's name
    /// (<c>no_name</c>), so Kalshi's name matching it is a flip by name.</item>
    /// <item>PRICE: <see cref="PriceSignature"/>.</item>
    /// </list>
    /// <para>MIS-ORIENTED (red) means real evidence that the token prices the other side: the price says so, or
    /// Kalshi's name is the other selection's and the price does not disagree. Until 2026-12-11 every name the
    /// 3-letter-word rule could not read was red: 2-letter teams (OG, V), the pairer's aliases (UCF = Central
    /// Florida, UMass, IU Indy) and spacing (Heerae Im / Hee Rae Im). Seven false alarms; the price showed all
    /// seven sound. Names that differ are now settled by the price (price-verified), or listed as unverified
    /// when it cannot tell. Unverified is a look-by-hand list, not an alarm.</para>
    /// <para>A signal ticker with NO ledger entry (pairs from before the ledger, some derivatives) is still
    /// price-checked, since the price needs no names. Soccer is name-only: a 3-way token on the wrong leg is
    /// not the mirror of ours. Silent when the ledger is absent.</para>
    /// <para>Checked 2026-12-11 over every signal ticker since August (3,234 tennis, 598 shadow, 92
    /// derivative): the price called no sound pair flipped. It did find KXITFMATCH-26AUG23LOGFAU-FAU
    /// (ev_misoriented.json's first entry, |P - ask| 26c vs |(1 - P) - ask| 2c).</para></summary>
    internal static void OrientationCheck(List<Obs> all)
    {
        string? path = new[]
        {
            Environment.GetEnvironmentVariable("EV_PAIR_LEDGER"),
            Path.Combine(Directory.GetCurrentDirectory(), "pair_ledger.jsonl"),
            Path.Combine(Directory.GetCurrentDirectory(), "HardVenArb", "pair_ledger.jsonl"),
        }.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p));
        if (path is null) return;                       // no ledger -> nothing to say, so say nothing

        // FIRST entry per ticker: the pairing that was in force when it signalled, not a later rewrite.
        var led = new Dictionary<string, (string Outcome, string Stored, string NoName)>(StringComparer.Ordinal);
        foreach (string line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var d = JsonDocument.Parse(line);
                var r = d.RootElement;
                string S(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : "";
                string tk = S("ticker");
                if (tk.Length > 0 && !led.ContainsKey(tk)) led[tk] = (S("kalshi_outcome"), S("stored_name"), S("no_name"));
            }
            catch (JsonException) { }                   // a torn line is not a reason to skip the check
        }
        if (led.Count == 0) return;

        // The price readings, informative ones only, for the signal tickers: one pass over the rows.
        var sig = new HashSet<string>(all.Where(o => o.IsSignal).Select(o => o.Ticker), StringComparer.Ordinal);
        var px = new Dictionary<string, List<(double P, double Ask)>>(StringComparer.Ordinal);
        foreach (var o in all)
        {
            if (!double.IsFinite(o.PUsed) || !double.IsFinite(o.RestAsk) || Math.Abs(o.PUsed - 0.5) < OrientInformative
                || !sig.Contains(o.Ticker)) continue;
            if (!px.TryGetValue(o.Ticker, out var l)) px[o.Ticker] = l = new();
            l.Add((o.PUsed, o.RestAsk));
        }

        int ok = 0, bad = 0, byPrice = 0, unsure = 0, unknown = 0, unknownPriced = 0;
        var flips = new List<string>(); var priced = new List<string>(); var unsureL = new List<string>();
        foreach (string tk in sig.OrderBy(t => t, StringComparer.Ordinal))
        {
            var ps = EvSports.Of(tk) == "soccer"
                ? (Verdict: PriceSide.CannotJudge, N: 0, Same: double.NaN, Flip: double.NaN)
                : PriceSignature(px.TryGetValue(tk, out var l) ? l : new List<(double P, double Ask)>());
            string pTxt = ps.N >= OrientMinRows && double.IsFinite(ps.Same)
                ? $"|P - ask| {100 * ps.Same:0}c vs |(1 - P) - ask| {100 * ps.Flip:0}c over {ps.N} readings"
                : $"{ps.N} reading(s) far enough from 50/50";
            // No ledger entry (pairs from before the ledger, some derivatives): no names to compare, but the price needs none.
            if (!led.TryGetValue(tk, out var e) || e.Outcome.Length == 0 || e.Stored.Length == 0)
            {
                if (ps.Verdict == PriceSide.Flipped)
                {
                    bad++;
                    flips.Add($"{tk}: no ledger entry to name it, but the price is the other side's: {pTxt}");
                }
                else { unknown++; if (ps.Verdict == PriceSide.Agrees) unknownPriced++; }
                continue;
            }
            bool names = NamesAgree(e.Outcome, e.Stored);
            bool namesOther = !names && e.NoName.Length > 0 && NamesAgree(e.Outcome, e.NoName);
            if (ps.Verdict == PriceSide.Flipped || (namesOther && ps.Verdict != PriceSide.Agrees))
            {
                bad++;
                flips.Add($"{tk}: Kalshi '{e.Outcome}', token '{e.Stored}'"
                        + (namesOther ? $" - Kalshi's name is the OTHER selection ('{e.NoName}')" : "")
                        + (ps.Verdict == PriceSide.Flipped ? $" - the price is the other side's: {pTxt}" : ""));
            }
            else if (names) ok++;
            else if (ps.Verdict == PriceSide.Agrees && !namesOther) { byPrice++; priced.Add($"'{e.Outcome}' = '{e.Stored}'"); }
            else
            {
                unsure++;
                unsureL.Add($"{tk}: Kalshi '{e.Outcome}' vs token '{e.Stored}'"
                          + (namesOther ? $" (Kalshi's name is the OTHER selection '{e.NoName}', but the price agrees with ours)"
                                        : $" - names differ and the price cannot tell ({pTxt})"));
            }
        }
        if (ok + bad + byPrice + unsure == 0) return;

        if (bad > 0) Console.ForegroundColor = ConsoleColor.Red;
        // "<ok> signal ticker(s) name-verified, <bad> MIS-ORIENTED" must lead this line: ev_report_discord.py's digest reads it.
        Console.WriteLine($"   PAIR ORIENTATION: {ok} signal ticker(s) name-verified, {bad} MIS-ORIENTED"
                        + (byPrice > 0 ? $", {byPrice} price-verified (names differ)" : "")
                        + (unsure > 0 ? $", {unsure} unverified" : "")
                        + (unknown > 0 ? $", {unknown} with no ledger entry" : "")
                        + (unknownPriced > 0 ? $" ({unknownPriced} of them price-verified)" : ""));
        foreach (string f in flips) Console.WriteLine($"      *** {f}");
        if (bad > 0)
        {
            Console.WriteLine("      ^ add these to ev_misoriented.json - their EV is a phantom and every");
            Console.WriteLine("        number below is contaminated until they are excluded.");
        }
        Console.ResetColor();
        if (byPrice > 0)
            Console.WriteLine($"      price-verified: {string.Join(", ", priced.Take(8))}"
                            + (priced.Count > 8 ? $" and {priced.Count - 8} more" : "")
                            + " - an alias or a short name; Pinnacle's price is our side's");
        if (unsure > 0)
        {
            Console.ForegroundColor = ConsoleColor.DarkYellow;
            foreach (string u in unsureL) Console.WriteLine($"      ?   {u}");
            Console.WriteLine("          ^ look at these by hand: an alias the check cannot read, or a wrong match.");
            Console.ResetColor();
        }
    }


    /// <summary>
    /// Section 9 — CLOSING LINE VALUE. Did Kalshi move toward the price we screened against?
    ///
    /// <para><b>This is the fastest honest verdict the bot has, by two orders of magnitude.</b> Settlement
    /// is ground truth but section 6 puts the 2-sigma horizon in the thousands of markets — years at the
    /// current rate. Line movement resolves in seconds, carries a fraction of the variance, and is what
    /// actually distinguishes "we were early" from "we were lucky". If Kalshi does NOT come to us, the
    /// thesis is wrong no matter what the settlement sample eventually says.</para>
    ///
    /// <para><b>The null is 50%, and only of the rows that MOVED.</b> A flat book carries no directional
    /// information; counting it as a failure would bury the signal under pre-match rows that never tick
    /// (measured: 97% of SIGNAL_PREMATCH follow-ups are flat, which reads as a catastrophic 2.6% if ties
    /// are scored as losses). So ties are reported and then excluded from the test.</para>
    ///
    /// <para><b>ONE ROW PER TICKER+SIDE.</b> A market that signals repeatedly contributes many follow-ups
    /// of the same disagreement — they are not independent, and pooling them shrinks the error bar on a
    /// sample that has not actually grown.</para>
    ///
    /// <para><b>The alternative explanation to rule out is mean reversion.</b> A signal fires when the ask
    /// sits below our fair value, so an ask depressed by a thin book or a transient will drift back up on
    /// its own, with no reference to Pinnacle at all. The column that separates the two is REACHED: drifting
    /// up is consistent with either story, arriving AT our price is not.</para>
    /// </summary>
    /// <summary>
    /// Section 10 — the ROLLING RADAR. Four numbers on the last N fills (default 200; first entries, one per
    /// ticker+side) plus the lifetime SETTLEMENT test, each coloured, and one verdict. Built for a check every
    /// two days by someone deliberately not watching the P&amp;L.
    ///
    /// <para><b>Why a rolling window and not the whole history.</b> Every other section pools since
    /// 2026-08-22. A strategy that stops working shows up in a pooled number only after the new regime has
    /// outweighed the old one — weeks. The last 200 fills is ~two weeks at the current pace, so a break
    /// shows here first, and the pooled sections then confirm it.</para>
    ///
    /// <para><b>The three lines, and the failure each one catches:</b></para>
    /// <para>VELOCITY — fills per day across the window against the lifetime rate. Falls when Kalshi volume
    /// dries up, the sidecar stops feeding live matches (the 2026-09-12 frozen-parent bug would have shown
    /// here as a halving), or a venue change makes us miss quotes.</para>
    /// <para>ADVERSE SELECTION — per-contract edge on the window's fills against the misses in the same
    /// span. Built exactly like section 7's comparison set (one market per ticker+side, markets we also
    /// filled excluded). Breaks first if faster takers arrive: the misses turn positive while the fills
    /// turn negative, because they are getting the good ones and leaving us the rest.</para>
    /// <para>CONVERGENCE — section 9's T+20 MOVE, restricted to the window's fills. Kalshi's ask rising
    /// after we buy is the thesis; if Kalshi upgrades its own feed and stops lagging Pinnacle, this goes to
    /// zero and came-to-us goes to 50%.</para>
    /// <para>ORACLE DRIFT — the winner's curse (added 2026-09-28): how far Pinnacle's OWN price falls back
    /// after we select it, set against the edge we buy. The ~1pt it measures is what separates bought EV from
    /// realised; the CUSHION (bought + drift) is the edge left after it. Breaks if Pinnacle gets noisier, or
    /// if a guard change starts selecting more of its noise. Since 2026-10-05 only readings the signal path
    /// would have accepted count (all legs open and fresh); older readings included the frozen pre-match line
    /// the sidecar's re-seed wrote over in-play prices, and are named but never averaged.</para>
    /// <para>SETTLEMENT — section 6's fillable test, lifetime, after the measured walk (added 2026-10-08): the
    /// only line that waits for results. Red only when the always-valid bound proves the edge below
    /// break-even; until then it reports how far the verdict is.</para>
    ///
    /// <para><b>Colours are the verdict.</b> Green on all three: ignore the P&amp;L, let it run. Any yellow:
    /// look at that line's pooled section. Any red: stop and find out why before the next block. The tags
    /// [OK]/[WATCH]/[STOP] carry the colour into the Discord attachment, which has no colour.</para>
    ///
    /// <para>Renders only once there are <c>EV_RADAR_FILLS</c> fills (default 200); a smaller window is a
    /// wider error bar wearing the same colours.</para>
    /// </summary>
    private static void RollingRadar(string dir, string followPrefix, string livePrefix,
                                     IReadOnlyDictionary<string, SettlementRecord> settled)
    {
        int window = (int)EvConfig.Env("EV_RADAR_FILLS", 200);
        var files = Directory.GetFiles(dir, livePrefix + "_*.csv").OrderBy(f => f).ToList();
        if (files.Count == 0) return;

        // every attempt, with what it needs
        var att = new List<(string Key, string Ticker, string Side, DateTime At, double Fill, double Avg,
                            double Limit, double Fee, string Status, double PTrue, double EvCents)>();
        foreach (string f in files)
            foreach (var row in Csv.Read(f))
            {
                if (!InScope(Csv.Str(row, "Ticker"))) continue;
                double req = Csv.Num(row, "Requested");
                if (double.IsNaN(req) || req <= 0) continue;
                if (!DateTime.TryParse(Csv.Str(row, "At"), CultureInfo.InvariantCulture,
                                       DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)) continue;
                string tk = Csv.Str(row, "Ticker"), sd = Csv.Str(row, "Side");
                att.Add((tk + "|" + sd, tk, sd, at, Csv.Num(row, "FillCount"), Csv.Num(row, "AvgFillPrice"),
                         Csv.Num(row, "LimitPrice"), Csv.Num(row, "FeeChargedUsd"), Csv.Str(row, "Status"),
                         Csv.Num(row, "PTrue"), Csv.Num(row, "EvCents")));
            }
        // FIRST ENTRIES, NOT ORDERS. With EV_LIVE_REENTRY a side fills several times. Counted as orders,
        // re-entries would lift VELOCITY exactly when first entries fall - a sidecar that lost half the live
        // matches could hide behind twice the re-entries - and shrink the window's span. One row per
        // ticker+side, its first fill. Identical to the old count on everything before 2026-09-28.
        var fillsAll = att.Where(r => r.Fill >= 1)
                          .GroupBy(r => r.Key).Select(g => g.OrderBy(r => r.At).First())
                          .OrderByDescending(r => r.At).ToList();

        Console.WriteLine();
        Console.WriteLine($"11. ROLLING RADAR  (the last {window} fills - the two-day check; green = let it run, red = stop)");
        if (fillsAll.Count < window)
        {
            Console.WriteLine($"   {fillsAll.Count} fill(s) so far - the radar renders at {window}. Until then read sections 7 and 9.");
            return;
        }
        var win = fillsAll.Take(window).ToList();
        DateTime newest = win[0].At, oldest = win[^1].At;
        double days = Math.Max(1.0 / 24, (newest - oldest).TotalDays);
        double lifeDays = Math.Max(1.0 / 24, (fillsAll[0].At - fillsAll[^1].At).TotalDays);

        static (int N, double M, double Se) Stat(IEnumerable<double> v)
        {
            var l = v.ToList();
            if (l.Count < 2) return (l.Count, l.Count == 1 ? l[0] : 0, double.NaN);
            double m = l.Average();
            double sd = Math.Sqrt(l.Sum(x => (x - m) * (x - m)) / (l.Count - 1));
            return (l.Count, m, sd / Math.Sqrt(l.Count));
        }
        static void Line(int grade, string text)
        {
            // 0 green, 1 yellow, 2 red. Tag first so the attachment reads the same as the console.
            string tag = grade == 0 ? "[OK]   " : grade == 1 ? "[WATCH]" : "[STOP] ";
            Console.ForegroundColor = grade == 0 ? ConsoleColor.Green : grade == 1 ? ConsoleColor.Yellow : ConsoleColor.Red;
            Console.WriteLine($"   {tag} {text}");
            Console.ResetColor();
        }
        // A BREAKDOWN of the line above it, never a vote: lower-case tags, which neither the VERDICT (built from
        // `grades`) nor the Discord STOP flag (keyed on the upper-case tags) can see. Indented two more.
        static void Sub(int grade, string text)
        {
            string tag = grade == 0 ? "[ok]   " : grade == 1 ? "[watch]" : "[stop] ";
            Console.ForegroundColor = grade == 0 ? ConsoleColor.Green : grade == 1 ? ConsoleColor.Yellow : ConsoleColor.Red;
            Console.WriteLine($"     {tag} {text}");
            Console.ResetColor();
        }
        var grades = new List<int>();

        // ── 1. VELOCITY ─────────────────────────────────────────────────────────────────────────
        double rate = window / days, lifeRate = fillsAll.Count / lifeDays;
        double ratio = lifeRate > 0 ? rate / lifeRate : 1.0;
        int gV = ratio >= 0.75 ? 0 : ratio >= 0.40 ? 1 : 2;
        grades.Add(gV);
        Line(gV, $"VELOCITY      last {window} fills over {days:0.0} days = {rate:0.0} fills/day   "
               + $"(lifetime {lifeRate:0.0}/day, ratio {ratio:0.00}; green >= 0.75, red < 0.40)");

        // ── 2. ADVERSE SELECTION inside the window ──────────────────────────────────────────────
        bool Graded(string tk, string sd) => settled.TryGetValue(tk, out var rec) && rec.WonFor(sd) is not null;
        bool WonIt(string tk, string sd) => settled[tk].WonFor(sd) == true;
        var inWin = att.Where(r => r.At >= oldest && r.At <= newest).ToList();
        var fWin  = inWin.Where(r => r.Fill >= 1 && Graded(r.Ticker, r.Side))
                         .GroupBy(r => r.Key).Select(g => g.First()).ToList();
        var filledKeys = new HashSet<string>(inWin.Where(r => r.Fill >= 1).Select(r => r.Key));
        var mWin  = inWin.Where(r => r.Fill <= 0 && Graded(r.Ticker, r.Side) && !filledKeys.Contains(r.Key)
                                     && !(r.Status ?? "").Contains("error", StringComparison.OrdinalIgnoreCase))
                         .GroupBy(r => r.Key).Select(g => g.First()).ToList();
        var fE = Stat(fWin.Select(r => {
                        double px = r.Avg > 0 ? r.Avg : r.Limit;
                        double fe = double.IsNaN(r.Fee) ? 0 : r.Fee;
                        return (WonIt(r.Ticker, r.Side) ? 1.0 : 0.0) - (px + fe / Math.Max(r.Fill, 1)); }));
        var mE = Stat(mWin.Select(r => (WonIt(r.Ticker, r.Side) ? 1.0 : 0.0) - r.Limit));
        if (fE.N >= 10 && mE.N >= 10 && !double.IsNaN(fE.Se) && !double.IsNaN(mE.Se))
        {
            double d = mE.M - fE.M, se = Math.Sqrt(fE.Se * fE.Se + mE.Se * mE.Se), t = se > 0 ? d / se : 0;
            // Misses SIGNIFICANTLY better than fills is the toxic-flow signature. Misses worse, or a
            // difference inside noise, is healthy. Misses are valued at a limit nobody sold at, which
            // flatters them, so the bar for red is 2 sigma, not 1.
            int gA = t >= 2 ? 2 : t >= 1 ? 1 : 0;
            grades.Add(gA);
            Line(gA, $"ADVERSE SEL.  filled {100 * fE.M:+0.00;-0.00}c (n={fE.N})   missed {100 * mE.M:+0.00;-0.00}c (n={mE.N})   "
                   + $"misses {(d >= 0 ? "better" : "worse")} by {100 * Math.Abs(d):0.00}c  t={t:+0.00;-0.00}   "
                   + "(red = misses better at 2 sigma: someone faster is taking the good ones)");
        }
        else
        {
            grades.Add(1);
            Line(1, $"ADVERSE SEL.  filled n={fE.N}, missed n={mE.N} settled in the window - too few to compare yet");
        }

        // ── 3. CONVERGENCE T+20 on the window's fills ───────────────────────────────────────────
        var winKeys = new HashSet<string>(win.Select(r => r.Key));
        var seen = new Dictionary<string, double>();          // key -> signed ask move (cents) at T+20
        int our = 0, against = 0;
        foreach (var r in ReportCache.LoadFollowUps(dir, followPrefix))
            {
                if (r.Decision != "SIGNAL") continue;
                double age = r.AgeSec;
                if (double.IsNaN(age) || Math.Abs(age - 20) > 4) continue;
                string key = r.Ticker + "|" + r.Side;
                if (!winKeys.Contains(key) || seen.ContainsKey(key)) continue;
                var eu = r.EntryAt;
                if (eu == DateTime.MinValue || eu < oldest.AddMinutes(-5) || eu > newest.AddMinutes(5)) continue;
                double ea = r.EntryAsk, ep = r.EntryPTrue, na = r.NowAsk;
                if (double.IsNaN(ea) || double.IsNaN(ep) || double.IsNaN(na)) continue;
                int dir_ = ep > ea ? 1 : -1;
                double mv = (na - ea) * dir_ * 100;
                seen[key] = mv;
                if (mv > 1e-6) our++; else if (mv < -1e-6) against++;
            }
        var cE = Stat(seen.Values);
        if (cE.N >= 20 && !double.IsNaN(cE.Se))
        {
            double t = cE.Se > 0 ? cE.M / cE.Se : 0;
            double pct = our + against > 0 ? 100.0 * our / (our + against) : 50;
            // MOVE is the thesis. Positive at 2 sigma with the ask rising more often than not is green;
            // positive but not yet significant, or came-to-us drifting toward a coin flip, is yellow; a
            // non-positive move is red - Kalshi is no longer bending to Pinnacle after we buy.
            int gC = cE.M <= 0 ? 2 : (t < 2 || pct < 55) ? 1 : 0;
            grades.Add(gC);
            Line(gC, $"CONVERGENCE   T+20 MOVE {cE.M:+0.00;-0.00}c +/-{cE.Se:0.00} (t={t:+0.0;-0.0})   came-to-us {pct:0.0}%   "
                   + $"(n={cE.N}; green = positive at 2 sigma and > 55% rising; red = not positive)");
        }
        else
        {
            grades.Add(1);
            Line(1, $"CONVERGENCE   only {cE.N} of the window's fills have a T+20 follow-up row - too few to read");
        }

        // ── 4. ORACLE DRIFT: the ~1pt winner's curse, in minutes instead of at settlement ─────────
        // We buy when Pinnacle sits above Kalshi, and that filter catches Pinnacle at noisy highs as well as
        // Kalshi being slow. A sharp de-vigged price is close to a martingale, so the noise shows up as
        // Pinnacle's OWN price falling back toward Kalshi after we select it. Measured 2026-09-28 on 1161
        // signals: -1.00c ± 0.34 by T+300 - the same 1pt settlement shows (-1.01pt on fills), at an eighth of
        // the error bar. It comes out of what we BUY, so bought edge + drift = the CUSHION: the edge that
        // survives the curse. Red when the cushion is negative at 2 sigma (the curse eats the whole bought
        // edge); yellow when it is negative at all, or the window's drift is 2 sigma worse than lifetime.
        // Every signal counts (the curse is in the selection, not the fill; fill-specific bias measured ~0),
        // first signal per ticker+side, so a re-signalling market is one observation.
        //
        // ONLY READINGS THE SIGNAL PATH WOULD HAVE ACCEPTED (2026-10-05). Before the fix the T+300 reading took
        // whatever the sidecar cached - suspended legs, and the frozen PRE-MATCH line its keepalive re-seed
        // wrote over in-play prices (83% of the in-play "snaps" landed exactly on it). Those rows carry no
        // PinState and are LEGACY: counted, named, never averaged. A side whose first signal's T+300 reading
        // was refused (suspended / stale / gone) is left out rather than swapped for a later signal's reading,
        // which would select on readability.
        var firstAt = new Dictionary<string, (DateTime At, double Cents, bool Clean, bool Legacy, double Gap)>(StringComparer.Ordinal);
        foreach (var r in ReportCache.LoadFollowUps(dir, followPrefix))
        {
            if (r.Decision != "SIGNAL" || double.IsNaN(r.AgeSec) || Math.Abs(r.AgeSec - 300) > 30) continue;
            if (!double.IsFinite(r.EntryPTrue) || r.EntryAt == DateTime.MinValue) continue;
            string key = r.Ticker + "|" + r.Side;
            if (firstAt.TryGetValue(key, out var have) && have.At <= r.EntryAt) continue;
            bool legacy = string.IsNullOrEmpty(r.PinState);
            bool clean  = r.PinState == "open" && double.IsFinite(r.NowPTrue);
            firstAt[key] = (r.EntryAt, clean ? (r.NowPTrue - r.EntryPTrue) * 100 : double.NaN, clean, legacy,   // + = toward our side
                            r.EntryEvCents);
        }
        var inWinD   = firstAt.Values.Where(v => v.At >= oldest && v.At <= newest).ToList();
        int legacyW  = inWinD.Count(v => v.Legacy);
        int refusedW = inWinD.Count(v => !v.Legacy && !v.Clean);
        var dLife = Stat(firstAt.Values.Where(v => v.Clean).Select(v => v.Cents));
        var dWin  = Stat(inWinD.Where(v => v.Clean).Select(v => v.Cents));
        double bCtr = 0, bSum = 0;
        foreach (var r in att.Where(r => r.Fill >= 1 && r.At >= oldest && r.At <= newest && double.IsFinite(r.PTrue)))
        {
            double px = r.Avg > 0 ? r.Avg : r.Limit;
            double fe = double.IsNaN(r.Fee) ? 0 : r.Fee;
            bSum += r.Fill * (r.PTrue - px) - fe;
            bCtr += r.Fill;
        }
        if (dWin.N >= 30 && !double.IsNaN(dWin.Se) && bCtr > 0)
        {
            double bought = 100 * bSum / bCtr, cushion = bought + dWin.M;
            double tC = dWin.Se > 0 ? cushion / dWin.Se : 0;
            // "worse than lifetime" needs a lifetime worth the name - clean readings only began 2026-10-05
            bool worse = dLife.N >= 100 && !double.IsNaN(dLife.Se) && dWin.M - dLife.M < -2 * dWin.Se;
            int gO = cushion + 2 * dWin.Se < 0 ? 2 : (cushion < 0 || worse) ? 1 : 0;
            grades.Add(gO);
            Line(gO, $"ORACLE DRIFT  Pinnacle {dWin.M:+0.00;-0.00}c +/-{dWin.Se:0.00} by T+300 (the winner's curse; "
                   + (dLife.N >= 100 ? $"lifetime {dLife.M:+0.00;-0.00}" : $"clean history n={dLife.N}") + ")   "
                   + $"bought {bought:+0.00;-0.00}c/ctr -> CUSHION {cushion:+0.00;-0.00}c (t={tC:+0.0;-0.0})   "
                   + $"(n={dWin.N}{(refusedW > 0 ? $", {refusedW} refused" : "")}; red = cushion negative at 2 sigma)");

            // ── THE SAME LINE PER GAP BAND (see GapBandCents) ─────────────────────────────────────────
            // Each side is filed by the gap it was bought at: a signal's drift by its entry gap, a fill's bought
            // edge by the gap on its order. Same colours as the line above (red = cushion negative at 2 sigma),
            // but a breakdown, not a vote - the verdict stays with the pooled line.
            double band = GapBandCents;
            foreach (var (core, label) in new[] { (true, $"gap <{band:0}c "), (false, $"gap >={band:0}c") })
            {
                var dB = Stat(inWinD.Where(v => v.Clean && CoreGap(v.Gap) == core).Select(v => v.Cents));
                double sB = 0, cB = 0;
                foreach (var r in att.Where(r => r.Fill >= 1 && r.At >= oldest && r.At <= newest
                                                 && double.IsFinite(r.PTrue) && CoreGap(r.EvCents) == core))
                {
                    double px = r.Avg > 0 ? r.Avg : r.Limit;
                    double fe = double.IsNaN(r.Fee) ? 0 : r.Fee;
                    sB += r.Fill * (r.PTrue - px) - fe;
                    cB += r.Fill;
                }
                if (dB.N < 10 || double.IsNaN(dB.Se) || cB <= 0)
                {
                    Sub(1, $"{label}  drift n={dB.N}, {cB:0} contract(s) bought - too few to read");
                    continue;
                }
                double bB = 100 * sB / cB, cuB = bB + dB.M, tB = dB.Se > 0 ? cuB / dB.Se : 0;
                Sub(cuB + 2 * dB.Se < 0 ? 2 : cuB < 0 ? 1 : 0,
                    $"{label}  drift {dB.M:+0.00;-0.00}c +/-{dB.Se:0.00} (n={dB.N})   bought {bB:+0.00;-0.00}c/ctr "
                  + $"({cB:0} ctr) -> cushion {cuB:+0.00;-0.00}c (t={tB:+0.0;-0.0})");
            }
        }
        else if (legacyW > 0)
        {
            // Not a verdict either way: the only readings this window has are the ones the fix proved wrong.
            grades.Add(1);
            Line(1, $"ORACLE DRIFT  re-baselining: {dWin.N} clean T+300 reading(s) in the window, needs 30. Its {legacyW} "
                   + "older reading(s) predate the 2026-10-05 fix and included frozen pre-match prices, so they no longer count");
        }
        else
        {
            grades.Add(1);
            Line(1, $"ORACLE DRIFT  only {dWin.N} of the window's signals have a clean T+300 oracle reading"
                   + (refusedW > 0 ? $" ({refusedW} refused: Pinnacle suspended, stale or gone)" : "") + " - too few to read");
        }

        // ── 5. SETTLEMENT: section 6's fillable test, LIFETIME - the slow, definitive one ─────────
        // Not a rolling number: settlement needs every result there is. It is on the radar because it was the
        // one tripwire that lived only in section 6 (added 2026-10-08). The edge is per contract on fillable
        // signals AFTER the measured walk - the price the bot actually pays. Green while that is >= 0; yellow
        // when it is below break-even; red only when the always-valid UPPER bound is below zero, i.e. proven
        // to lose by a test that stays valid however often this report is read.
        var fv = _fillableVerdict;
        if (fv is null)
        {
            grades.Add(1);
            Line(1, "SETTLEMENT    no fillable settlement test yet (section 6 had too few single-sided markets)");
        }
        else
        {
            double e = fv.Edge, lo = e - fv.Radius, hi = e + fv.Radius;
            int gS = hi < 0 ? 2 : e < 0 ? 1 : 0;
            grades.Add(gS);
            string state = lo > 0 ? "PROVEN POSITIVE - the always-valid lower bound is above zero"
                         : hi < 0 ? "PROVEN BELOW BREAK-EVEN"
                         : fv.Target > 0 ? $"verdict at n ~= {fv.Target} if this edge holds ({100.0 * fv.N / fv.Target:0}% there)"
                         : "no verdict in sight at this edge";
            // "lifetime" lives in the body, not the legend: Discord strips the legend and heads the block
            // "last 200 fills", and this is the one line that is not.
            Line(gS, $"SETTLEMENT    lifetime fillable signals {100 * e:+0.00;-0.00}c/ctr {(fv.Walked ? "after the walk" : "at the ask (no walk measured)")} "
                   + $"+/-{100 * fv.Se:0.00} (t={(fv.Se > 0 ? e / fv.Se : 0):+0.0;-0.0}, n={fv.N})   "
                   + $"always-valid {100 * lo:+0.0;-0.0}c to {100 * hi:+0.0;-0.0}c, {state}   (red = proven below break-even)");
        }

        // ── verdict ─────────────────────────────────────────────────────────────────────────────
        int worst = grades.Max();
        Line(worst, worst == 0 ? "VERDICT       all green - ignore the P&L and let it run."
                  : worst == 1 ? "VERDICT       yellow - read the matching pooled section (7 for adverse selection and the oracle's bias, 9 for convergence) before deciding anything."
                               : "VERDICT       RED - stop before the next block and find out why. A red line here is not variance.");
    }

    /// <summary>
    /// Section 11 — the COOLDOWN SHADOW. Every measurement the report makes on real signals, made on the
    /// candidates the recheck cooldown hid — and kept strictly apart, because nothing here was traded and
    /// the strategy is not to change while its own verdict is still open.
    ///
    /// <para><b>What a skip is.</b> A candidate that cleared the full EV threshold on the WS book while its
    /// ticker was inside <c>EV_RECHECK_COOLDOWN_MS</c>. Logged once per (ticker, side, window) by the
    /// evaluator's gate (see CooldownLog.cs), priced at the WS ask because there was no REST read, and
    /// scheduled into the follow-up tracker under Decision=COOLDOWN_SKIP so its T+5/10/20/60 is sampled
    /// exactly as a signal's would be.</para>
    ///
    /// <para><b>Three tests, same arithmetic as sections 9, 5/6 and 7:</b> did the ask move toward us after
    /// the moment we could have fired (convergence); did the side we would have bought win, against the
    /// P_true we would have bought it on (settlement); and on markets that had BOTH a skip and a later real
    /// signal, how much more did the signal cost than the skip (the price of waiting). If the skipped edge
    /// converges and settles like the signal edge, the cooldown is the largest lever in the pipeline; if it
    /// does not, the 73% inference of 2026-09-15 was wrong and the cooldown is fine where it is.</para>
    ///
    /// <para>Silent until there is a skip file.</para>
    /// </summary>
    private static void CooldownShadow(string dir, string followPrefix,
                                       IReadOnlyDictionary<string, SettlementRecord> settled, IReadOnlyList<Obs> obs)
    {
        var files = Directory.GetFiles(dir, "EvCooldownSkip_*.csv").OrderBy(f => f).ToList();
        if (files.Count == 0) return;

        var skips = new List<(string Key, string Ticker, string Side, DateTime At, bool InPlay, double WsAsk,
                              double PTrue, double EvWs, double Depth, double SecsLeft)>();
        // Rows without EvAtArmCents are the 2026-09-16/17 definition: "WS book still clears the threshold
        // inside a window" - which every REST check satisfies 250ms later, and every guard-suppressed
        // phantom satisfies all afternoon. They are re-sightings, not hidden signals (16,654 of them joined
        // 100% to a REST valuation 90ms earlier). Counted so the header can say so; never averaged in.
        int oldDef = 0; var oldDays = new HashSet<DateTime>();
        // The follow-up tracker was fed by BOTH definitions (the old one scheduled ~16k COOLDOWN_SKIP
        // follow-ups a day), so the convergence join below is keyed to the skips kept here - the skip's
        // Timestamp and the follow-up's EntryUtc are the same DateTime written with the same format.
        var keepEntry = new HashSet<string>(StringComparer.Ordinal);
        foreach (string f in files)
            foreach (var r in Csv.Read(f))
            {
                if (!InScope(Csv.Str(r, "Ticker"))) continue;
                if (!DateTime.TryParse(Csv.Str(r, "Timestamp"), CultureInfo.InvariantCulture,
                                       DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)) continue;
                if (!r.ContainsKey("EvAtArmCents")) { oldDef++; oldDays.Add(at.Date); continue; }
                string tk = Csv.Str(r, "Ticker"), sd = Csv.Str(r, "Side");
                keepEntry.Add(tk + "|" + sd + "|" + Csv.Str(r, "Timestamp"));
                skips.Add((tk + "|" + sd, tk, sd, at, Csv.Str(r, "InPlay") == "1", Csv.Num(r, "WsAsk"),
                           Csv.Num(r, "PTrueUsed"), Csv.Num(r, "EvWsCents") / 100.0, Csv.Num(r, "WsDepthToLimit"),
                           Csv.Num(r, "SecondsLeft")));
            }
        Console.WriteLine();
        Console.WriteLine("10. COOLDOWN SHADOW  (signals the recheck cooldown hid - measured like real ones, traded by nobody)");
        Console.WriteLine("   a skip = a candidate inside the price band that cleared the threshold on the WS book mid-cooldown with NEW information");
        Console.WriteLine("   since the check that armed the window: the side was not a candidate then, or its WS EV improved by >= 1c. Once per side per window.");
        if (oldDef > 0)
            Console.WriteLine($"   ({oldDef} row(s) over {oldDays.Count} day(s) from the earlier definition set aside - every one was a re-sighting of a price "
                            + "REST had valued 90ms before, not a hidden signal)");
        if (skips.Count == 0) { Console.WriteLine("   no skips logged under this definition yet."); return; }

        static (int N, double M, double Se) Stat(IEnumerable<double> v)
        {
            var l = v.ToList();
            if (l.Count < 2) return (l.Count, l.Count == 1 ? l[0] : 0, double.NaN);
            double m = l.Average();
            double sd = Math.Sqrt(l.Sum(x => (x - m) * (x - m)) / (l.Count - 1));
            return (l.Count, m, sd / Math.Sqrt(l.Count));
        }

        // ── 1. how many, how often, what they looked like ───────────────────────────────────────
        int days = skips.Select(k => k.At.Date).Distinct().Count();
        int withDepth = skips.Count(k => !double.IsNaN(k.Depth) && k.Depth > 0);
        var secs = skips.Where(k => !double.IsNaN(k.SecsLeft)).Select(k => k.SecsLeft).OrderBy(x => x).ToList();
        var evs  = skips.Select(k => k.EvWs).OrderBy(x => x).ToList();
        Console.WriteLine($"   skips: {skips.Count} over {days} day(s) = {skips.Count / (double)Math.Max(1, days):0.0}/day   "
                        + $"distinct ticker+side {skips.Select(k => k.Key).Distinct().Count()}   "
                        + $"in-play {100.0 * skips.Count(k => k.InPlay) / skips.Count:0}%");
        Console.WriteLine($"   at the moment of the skip:  depth at our limit {100.0 * withDepth / skips.Count:0}%   "
                        + $"WS EV p50 {100 * evs[evs.Count / 2]:+0.0}c   "
                        + (secs.Count > 0 ? $"seconds left on the cooldown p50 {secs[secs.Count / 2]:0.0}s p90 {secs[(int)(0.9 * (secs.Count - 1))]:0.0}s" : ""));

        // ── 2. convergence, same test as section 9, on the skip's own follow-up rows ────────────
        var seen = new Dictionary<(int Cp, string Key), (double Ea, double Ep, double Na, double Depth)>();
        var cps = new SortedSet<int>();
        foreach (var r in ReportCache.LoadFollowUps(dir, followPrefix))
            {
                if (r.Decision != "COOLDOWN_SKIP") continue;
                if (!keepEntry.Contains(r.Ticker + "|" + r.Side + "|" + r.EntryUtc)) continue;
                double age = r.AgeSec, ea = r.EntryAsk, ep = r.EntryPTrue, na = r.NowAsk;
                if (!double.IsFinite(age) || !double.IsFinite(ea) || !double.IsFinite(ep) || !double.IsFinite(na)) continue;
                int cp = (int)Math.Round(age);
                foreach (int c in new[] { 5, 10, 20, 40, 60, 300 })
                    if (Math.Abs(age - c) <= 4) { cp = c; break; }
                var k = (cp, r.Ticker + "|" + r.Side);
                if (seen.ContainsKey(k)) continue;
                cps.Add(cp);
                seen[k] = (ea, ep, na, r.EntryDepth);
            }
        if (seen.Count > 0)
        {
            Console.WriteLine("   -- CONVERGENCE after the moment we COULD have fired (section 9's test; entry = the WS ask at the skip) --");
            foreach (var (label, keep) in new (string, Func<double, bool>)[]
                     { ("fillable at the skip", d => !double.IsNaN(d) && d > 0), ("no depth at the skip", d => !double.IsNaN(d) && d <= 0) })
            {
                var rows = new List<string>();
                foreach (int cp in cps)
                {
                    var v = seen.Where(kv => kv.Key.Cp == cp && keep(kv.Value.Depth)).Select(kv => kv.Value).ToList();
                    if (v.Count < 10) continue;
                    int our = 0, ag = 0; var mv = new List<double>();
                    foreach (var (ea, ep, na, _) in v)
                    {
                        int dr = ep > ea ? 1 : -1; double d = (na - ea) * dr * 100;
                        if (d > 1e-6) our++; else if (d < -1e-6) ag++;
                        mv.Add(d);
                    }
                    var st = Stat(mv);
                    rows.Add($"   T+{cp,-4} n={st.N,4}  MOVE {st.M,+6:+0.00;-0.00}c +/-{st.Se,4:0.00} (t={(st.Se > 0 ? st.M / st.Se : 0),+5:+0.0;-0.0})"
                           + $"   came-to-us {(our + ag > 0 ? 100.0 * our / (our + ag) : 0),5:0.0}%");
                }
                if (rows.Count > 0) { Console.WriteLine($"      [{label}]"); rows.ForEach(Console.WriteLine); }
            }
            Console.WriteLine("      compare with section 9's FILLABLE line: the same MOVE means the cooldown hid real edge.");
        }
        else Console.WriteLine("   (no follow-up rows for skips yet - they arrive 5-300s after each skip)");

        // ── 3. settlement, same test as sections 5/6: one per ticker+side, first skip WITH depth ─
        bool Graded(string tk, string sd) => settled.TryGetValue(tk, out var rec) && rec.WonFor(sd) is not null;
        var rep = skips.Where(k => !double.IsNaN(k.Depth) && k.Depth > 0 && k.WsAsk > 0 && k.WsAsk < 1 && Graded(k.Ticker, k.Side))
                       .GroupBy(k => k.Key).Select(g => g.OrderBy(x => x.At).First()).ToList();
        if (rep.Count >= 5)
        {
            var edge = rep.Select(k => (settled[k.Ticker].WonFor(k.Side) == true ? 1.0 : 0.0)
                                      - (k.WsAsk + EvMath.FeePerContract(k.WsAsk))).ToList();
            var st = Stat(edge);
            int won = rep.Count(k => settled[k.Ticker].WonFor(k.Side) == true);
            double pt = rep.Average(k => k.PTrue), q = rep.Average(k => k.EvWs);
            Console.WriteLine($"   -- SETTLEMENT (sections 5/6's test; one per ticker+side, the first skip that had depth, at the WS ask + fee) --");
            Console.WriteLine($"      n={rep.Count}   won {won}/{rep.Count} ({100.0 * won / rep.Count:0.0}%) vs P_true {100 * pt:0.0}%   "
                            + $"quoted {100 * q:+0.00}c   realised {100 * st.M:+0.00;-0.00}c +/- {100 * st.Se:0.00}");
        }
        else Console.WriteLine($"   -- SETTLEMENT: {rep.Count} skip market(s) with depth have settled - needs 5 to print.");

        // ── 4. the price of waiting: skip -> the later REAL signal on the same market ───────────
        var sigByKey = obs.Where(o => o.IsSignal).GroupBy(o => o.Ticker + "|" + o.Side, StringComparer.Ordinal)
                          .ToDictionary(g => g.Key, g => g.OrderBy(o => o.At).ToList(), StringComparer.Ordinal);
        var paid = new List<double>(); var pmove = new List<double>(); var wait = new List<double>();
        foreach (var g in skips.Where(k => !double.IsNaN(k.Depth) && k.Depth > 0).GroupBy(k => k.Key))
        {
            var first = g.OrderBy(k => k.At).First();
            if (!sigByKey.TryGetValue(g.Key, out var sl)) continue;
            var later = sl.FirstOrDefault(o => o.At > first.At && (o.At - first.At).TotalSeconds <= 60);
            if (later is null || later.RestAsk <= 0) continue;
            paid.Add((later.RestAsk - first.WsAsk) * 100);
            pmove.Add((later.PUsed - first.PTrue) * 100);
            wait.Add((later.At - first.At).TotalSeconds);
        }
        if (paid.Count >= 5)
        {
            var ps = Stat(paid); var pm = Stat(pmove); var ws = paid.OrderBy(x => x).ToList();
            Console.WriteLine($"   -- THE PRICE OF WAITING (markets with a fillable skip AND a real signal within 60s) --");
            Console.WriteLine($"      n={ps.N}   signal ask - skip ask = {ps.M:+0.00;-0.00}c +/- {ps.Se:0.00} (median {ws[ws.Count / 2]:+0.0;-0.0}c)   "
                            + $"Pinnacle moved {pm.M:+0.00;-0.00}c meanwhile   waited {wait.Average():0.0}s on average");
            Console.WriteLine($"      -> net edge given up per contract by waiting: {(ps.M - pm.M):+0.00;-0.00}c");
        }
        Console.WriteLine("   Nothing in this section was traded. It exists so the cooldown decision can be made on");
        Console.WriteLine("   measurement rather than inference, without the strategy changing while its verdict is open.");
    }

    /// <summary>THE GAP BANDS (2026-10-27, operator's request). The gap is the edge we bought - P_true minus the
    /// REST ask minus the fee, in cents: the telemetry's <c>Ev</c>, the follow-up's <c>EntryEvCents</c>, the live
    /// log's <c>EvCents</c>, all the same number. Under <c>EV_GAP_BAND_CENTS</c> (3) is the CORE band, the bulk of
    /// the signals; at or above it are the WIDE gaps, a minority whose bigger bought edge and bigger give-back move
    /// a pooled number on their own - most of all in a rolling window whose oldest days, where the wide gaps did
    /// best, are about to roll off. So sections 9, 11 and 4f print each band beside the pooled line. Never a gate
    /// and never a vote: the pooled lines still carry every verdict.</summary>
    internal static double GapBandCents => EvConfig.Env("EV_GAP_BAND_CENTS", 3.0);

    /// <summary>true = core (gap under the band), false = wide, null = no gap on record (older rows).</summary>
    internal static bool? CoreGap(double gapCents) => double.IsFinite(gapCents) ? gapCents < GapBandCents : null;

    /// <summary>
    /// <c>--sport X</c> (2026-10-27, operator's request): a DISTINCT resolve per sport. Null = every sport, exactly as
    /// before. Applied where the report READS - the telemetry and snapshot rows (Program.ResolveAsync), the
    /// follow-ups (ReportCache.LoadFollowUps) and every order / ladder / cooldown log loop - so no section can mix
    /// in another sport through a side door. The sport names are <see cref="EvSports.Of"/>'s.
    /// </summary>
    internal static string? SportFilter;
    internal static bool InScope(string? ticker) => SportFilter is null || Sport(ticker ?? "") == SportFilter;

    private static void ConvergenceReport(string dir, string followPrefix, string livePrefix,
                                          IReadOnlyList<Obs> obs)
    {
        var files = Directory.GetFiles(dir, followPrefix + "_*.csv").OrderBy(f => f).ToList();
        if (files.Count == 0) return;

        double tol = EvConfig.Env("EV_CLV_TOL_CENTS", 1.0) / 100.0;

        // Which markets actually got filled — "live" as opposed to merely screened.
        var filled = new HashSet<string>(StringComparer.Ordinal);
        foreach (string lf in Directory.GetFiles(dir, livePrefix + "_*.csv"))
            foreach (var r in Csv.Read(lf))
                if (Csv.Num(r, "FillCount") >= 1 && InScope(Csv.Str(r, "Ticker")))
                    filled.Add(Csv.Str(r, "Ticker") + "|" + Csv.Str(r, "Side"));

        // DEPTH AT ENTRY, for rows written before the follow-up carried it. The telemetry row for the same
        // ticker+side within 10s of EntryUtc is the same evaluation, so its WsDepthToLimit is the one the
        // signal was screened on. Rows the follow-up now stamps itself skip this.
        var depthIdx = new Dictionary<string, List<(DateTime At, double Depth)>>(StringComparer.Ordinal);
        foreach (var ob in obs)
        {
            if (double.IsNaN(ob.WsDepth)) continue;
            string k = ob.Ticker + "|" + ob.Side;
            if (!depthIdx.TryGetValue(k, out var l)) depthIdx[k] = l = new List<(DateTime, double)>();
            l.Add((ob.At, ob.WsDepth));
        }
        foreach (var l in depthIdx.Values) l.Sort((a, b) => a.At.CompareTo(b.At));
        double DepthFor(string key, DateTime entry)
        {
            if (!depthIdx.TryGetValue(key, out var l) || l.Count == 0) return double.NaN;
            int lo = 0, hi = l.Count;                              // first index with At >= entry
            while (lo < hi) { int mid = (lo + hi) / 2; if (l[mid].At < entry) lo = mid + 1; else hi = mid; }
            double best = double.NaN, bestD = 10.0;
            foreach (int j in new[] { lo - 1, lo })
                if (j >= 0 && j < l.Count)
                {
                    double d = Math.Abs((l[j].At - entry).TotalSeconds);
                    if (d < bestD) { bestD = d; best = l[j].Depth; }
                }
            return best;
        }

        // key -> (checkpoint, ticker|side) -> first observation
        var seen = new Dictionary<(int Cp, string Key), (double Ea, double Ep, double Na, double Nb, double Depth, double Gap)>();
        var cps = new SortedSet<int>();
        foreach (var r in ReportCache.LoadFollowUps(dir, followPrefix))
            {
                if (r.Decision != "SIGNAL") continue;
                double age = r.AgeSec, ea = r.EntryAsk,
                       ep = r.EntryPTrue, na = r.NowAsk;
                if (!double.IsFinite(age) || !double.IsFinite(ea) || !double.IsFinite(ep)
                    || !double.IsFinite(na)) continue;          // book-gone / oracle-gone rows carry no NowAsk
                int cp = (int)Math.Round(age);
                foreach (int c in new[] { 5, 10, 20, 40, 60, 300 })
                    if (Math.Abs(age - c) <= 4) { cp = c; break; }
                cps.Add(cp);
                string key = r.Ticker + "|" + r.Side;
                var k = (cp, key);
                if (seen.ContainsKey(k)) continue;
                double nb = r.NowBid;                                                // NaN before the column
                double depth = r.EntryDepth;                                         // NaN before the column
                if (double.IsNaN(depth) && r.EntryAt != DateTime.MinValue)
                    depth = DepthFor(key, r.EntryAt);
                seen[k] = (ea, ep, na, nb, depth, r.EntryEvCents);
            }
        if (seen.Count == 0) return;

        Console.WriteLine();
        Console.WriteLine("9. CONVERGENCE  (did Kalshi come to OUR price? the thesis guard)");
        if (ReportCache.FollowMaintenanceDropped > 0)
            Console.WriteLine($"   ({ReportCache.FollowMaintenanceDropped} follow-up row(s) inside Kalshi's maintenance window or a recorded closure set aside, as in section 1)");
        Console.WriteLine("   one row per ticker+side per checkpoint.  MOVE = NowAsk - EntryAsk: the closing-line value,");
        Console.WriteLine("   in cents, with its error bar. came-to-us = share that rose at all (ties excluded);");
        Console.WriteLine($"   reached = arrived within {tol * 100:0.#}c of entry P_true; BID = NowBid - EntryAsk, could we have sold above cost.");

        void Block(string label, Func<string, (double Ea, double Ep, double Na, double Nb, double Depth, double Gap), bool> keep,
                   int[]? only = null)
        {
            var rowsOut = new List<string>();
            foreach (int cp in cps)
            {
                if (only is not null && !only.Contains(cp)) continue;
                var v = seen.Where(kv => kv.Key.Cp == cp && keep(kv.Key.Key, kv.Value)).Select(kv => kv.Value).ToList();
                if (v.Count < 5) continue;
                int our = 0, against = 0, reached = 0, nBid = 0;
                var moves = new List<double>(); double bidSum = 0, gapSum = 0;
                foreach (var (ea, ep, na, nb, _, _) in v)
                {
                    int dir = ep > ea ? 1 : -1;                 // a signal is ask BELOW fair, so dir is +1
                    double d = (na - ea) * dir;
                    if (d > 1e-9) our++; else if (d < -1e-9) against++;
                    if (dir > 0 ? na >= ep - tol : na <= ep + tol) reached++;
                    moves.Add(d * 100);
                    gapSum += (ep - ea) * dir * 100;
                    if (!double.IsNaN(nb)) { bidSum += (nb - ea) * dir * 100; nBid++; }
                }
                int moved = our + against;
                if (moved == 0) continue;
                // THE HEADLINE IS THE MEAN MOVE WITH ITS ERROR BAR, not the share that rose. A direction
                // test is passed by any thin book whose ask dipped and bounced — measured 2026-09-12, the
                // UNBUYABLE half scored 95% on it while being untradeable — so it cannot distinguish "the
                // market repriced toward Pinnacle" from "the ask mean-reverted". The size of the move
                // against its own noise can: +1.5c ± 0.2 on a 4.2c gap is a claim that could be wrong.
                double mean = moves.Average();
                double sd   = moves.Count > 1 ? Math.Sqrt(moves.Sum(x => (x - mean) * (x - mean)) / (moves.Count - 1)) : 0;
                double se   = moves.Count > 1 ? sd / Math.Sqrt(moves.Count) : double.NaN;
                moves.Sort();
                double p = (double)our / moved;
                string bid = nBid >= 5 ? $"   BID {bidSum / nBid:+0.00;-0.00}c (n={nBid})" : "";
                rowsOut.Add($"   T+{cp,-4} n={v.Count,4}  MOVE {mean,+6:+0.00;-0.00}c +/-{se,4:0.00} "
                          + $"(t={(se > 0 ? mean / se : 0),+5:+0.0;-0.0})  median {moves[moves.Count / 2],+5:+0.0;-0.0}c  "
                          + $"of a {gapSum / v.Count,5:0.00}c gap   came-to-us {100 * p,5:0.0}%   "
                          + $"reached {100.0 * reached / v.Count,5:0.0}%{bid}");
            }
            if (rowsOut.Count == 0) return;
            Console.WriteLine($"   -- {label} --");
            foreach (string l in rowsOut) Console.WriteLine(l);
        }

        // THE FILLABLE SPLIT. WsDepthToLimit = -1 is the WS ask sitting ABOVE our limit: nobody offering
        // at the price we valued, and on the live path 0 of 94 such attempts ever filled. The two halves
        // converge differently — the unbuyable half more, on the ask — and only one of them is the strategy.
        Block("ALL SIGNALS (telemetry)", (_, __) => true);
        Block("FILLABLE (book showed depth at our limit) - this is the strategy", (_, v) => !double.IsNaN(v.Depth) && v.Depth > 0);
        // THE FILLABLE LINES PER GAP BAND (see GapBandCents), at the three checkpoints the radar and the forward
        // test read: does Kalshi still come to us on the core band, and is the wide band any different?
        double band = GapBandCents;
        int[] keyCps = { 20, 60, 300 };
        Block($"FILLABLE, gap <{band:0}c (the core band)",
              (_, v) => !double.IsNaN(v.Depth) && v.Depth > 0 && CoreGap(v.Gap) == true, keyCps);
        Block($"FILLABLE, gap >={band:0}c (the wide gaps)",
              (_, v) => !double.IsNaN(v.Depth) && v.Depth > 0 && CoreGap(v.Gap) == false, keyCps);
        Block("UNBUYABLE (nobody offering at our price)", (_, v) => !double.IsNaN(v.Depth) && v.Depth <= 0);
        if (filled.Count > 0) Block("FILLED ONLY (real orders)", (k, _) => filled.Contains(k));

        Console.WriteLine("   Read the FILLABLE MOVE line. Below zero, Kalshi moves AWAY from us after we act and");
        Console.WriteLine("   no settlement sample will rescue the thesis. BID is the conservative version: the ask");
        Console.WriteLine("   can rise on a widening spread alone, the bid cannot. Watch REACHED against came-to-us:");
        Console.WriteLine("   drifting up is what a thin book does on its own; arriving at our price is not.");
    }

    /// <summary>Section 7 — did the orders we tried actually fill, and did the ones that filled MAKE
    /// MONEY? Silent until --live has written a row.
    ///
    /// <para><b>THERE ARE TWO FILL RATES AND THEY ARE BOTH TRUE.</b> One row of the live CSV is one ORDER,
    /// and the same market signals repeatedly — measured 1.50 attempts per ticker+side — so counting orders
    /// and counting positions give different answers to questions that sound identical:</para>
    ///
    /// <para>PER ATTEMPT asks "is our limit priced where the liquidity actually is?" Every order that
    /// rested and died is a miss, including the ones on a market we went on to buy a minute later. This is
    /// the number that degrades when our pricing or latency gets worse, so it stays the headline.</para>
    ///
    /// <para>PER MARKET asks "when we find an edge, do we end up holding it?" A ticker+side counts once and
    /// counts as won if ANY attempt on it filled. Measured 2026-09-08: 39.0% per attempt against 58.3% per
    /// market, and the entire gap is re-tries — 46 of 197 misses were on markets we did get. Half the
    /// repeat-attempt markets (31 of 62) started with nothing offered at our limit and filled only once the
    /// book showed size, which is the phantom-depth loop working as intended rather than 46 failures.</para>
    ///
    /// <para>Neither is the "right" one; reporting only the first understates the strategy and reporting
    /// only the second hides the cost of waiting. A no-fill caused by OUR HTTP layer is split out too — that
    /// is not the book refusing us, and it was silently inflating the miss count.</para>
    /// </summary>
    private static void LivePathReport(string dir, IReadOnlyDictionary<string, SettlementRecord> settled,
                                       string livePrefix, double? shardCash, int shardIdx)
    {
        var files = Directory.GetFiles(dir, livePrefix + "_*.csv").OrderBy(f => f).ToList();
        if (files.Count == 0) return;                    // M0: nothing to say

        var rows = new List<(string Ticker, string Side, double Limit, double RestPx, double Ev,
                             int Req, string Status, double Fill, double Avg, double Ms, double Slip,
                             double Fee, double Equity, double Bank, string At, double Depth, double Uncapped,
                             double PTrue, double FeeVenue, string OrderId,
                             double ShadowA, double ShadowAB, double KWalk, double KShrink)>();
        // Csv.Read, NOT StreamReader. A bare StreamReader requests FileShare.Read, which CONFLICTS with the
        // write handle the running bot holds on today's file — and the whole report dies on an IOException
        // AFTER printing sections 1-6, so it looks like the report simply ends. Csv.Read opens with
        // FileShare.ReadWrite for exactly this reason; its own docstring records the same bug being fixed in
        // --verify on 2026-08-21. Hit again here 2026-09-01: --resolve crashed for any day the live bot had
        // placed an order, which is every day it is doing its job.
        foreach (string f in files)
        {
            foreach (var row in Csv.Read(f))
            {
                if (!InScope(Csv.Str(row, "Ticker"))) continue;
                double D(string k) => Csv.Num(row, k);
                string S(string k) => Csv.Str(row, k);
                rows.Add((S("Ticker"), S("Side"), D("LimitPrice"), D("RestAsk"), D("EvCents"),
                          (int)(double.IsNaN(D("Requested")) ? 0 : D("Requested")), S("Status"),
                          D("FillCount"), D("AvgFillPrice"), D("LatencyMs"), D("SlippageCents"),
                          D("FeeChargedUsd"), D("EquityUsd"), D("BankrollUsd"), S("At"),
                          D("DepthToLimit"), D("UncappedContracts"),
                          D("PTrue"), D("FeeVenueUsd"), S("OrderId"),
                          D("ShadowStakeA"), D("ShadowStakeAB"), D("KellyWalkK"), D("KellyShrink")));
            }
        }
        if (rows.Count == 0) return;

        // ATTEMPTS ONLY. A "budget-exhausted" row is a decision not to try, not a failure to fill, and
        // counting it as a miss would understate the fill rate by exactly the amount the caps impose.
        var att = rows.Where(r => r.Req > 0).ToList();
        var got = att.Where(r => r.Fill > 0).ToList();
        Console.WriteLine();
        Console.WriteLine("7. LIVE PATH  (can we actually buy what we find?)");
        if (att.Count == 0)
        {
            Console.WriteLine($"   {rows.Count} row(s), none an actual attempt (all budget-capped).");
            return;
        }
        int noFill = att.Count - got.Count;
        double fillRate = 100.0 * got.Count / att.Count;
        Console.WriteLine($"   PER ATTEMPT  orders {att.Count}   FILLED {got.Count} ({fillRate:0.0}%)   "
                        + $"no-fill {noFill}   skipped-by-budget {rows.Count - att.Count}");

        // PER MARKET. The line above counts ORDERS, this one counts POSITIONS, and the difference is not a
        // correction — it is a second measurement. A signal fires several times on one game, so an order
        // that rested and died on a market we bought two minutes later is a real miss for pricing purposes
        // and not a miss at all for "did we get the position". Both are printed because reporting either
        // alone misleads in a predictable direction.
        var byMarket = att.GroupBy(r => r.Ticker + "|" + r.Side).ToList();
        int mktGot = byMarket.Count(g => g.Any(r => r.Fill > 0));
        int retried = byMarket.Where(g => g.Any(r => r.Fill > 0)).Sum(g => g.Count(r => r.Fill <= 0));
        int repeated = byMarket.Count(g => g.Count() > 1);
        Console.WriteLine($"   PER MARKET   ticker+side {byMarket.Count}   EVENTUALLY FILLED {mktGot} "
                        + $"({100.0 * mktGot / byMarket.Count:0.0}%)   never got {byMarket.Count - mktGot}");
        if (retried > 0)
            Console.WriteLine($"                the gap is RE-TRIES: {retried} of the {noFill} no-fill(s) sit on "
                            + $"a market we DID get later ({(double)att.Count / byMarket.Count:0.00} orders per "
                            + $"market, {repeated} market(s) tried more than once).");

        // A DEAD HTTP CALL IS NOT THE BOOK REFUSING US. Folded into the miss count it reads as "the venue
        // would not sell to us", which points at pricing when the fault is entirely on our side.
        var errs = att.Where(r => r.Fill <= 0 && !string.IsNullOrEmpty(r.Status)
                                  && r.Status.Contains("error", StringComparison.OrdinalIgnoreCase)).ToList();
        if (errs.Count > 0)
        {
            Console.WriteLine($"                {errs.Count} of those were OUR errors, not the book: "
                            + string.Join(", ", errs.GroupBy(r => r.Status)
                                                    .OrderByDescending(g => g.Count())
                                                    .Select(g => $"{g.Key} x{g.Count()}"))
                            + $"  (book-only rate {100.0 * got.Count / (att.Count - errs.Count):0.0}%)");
            // Kalshi's weekly maintenance (Thursdays 03:00-05:00 ET) refuses orders while reads work. 74 of
            // the first 76 errors ever logged fell inside it (2026-09-03, 2026-09-17). Rows from before the
            // executor learned to hold say only "HttpRequestException"; the window attributes them.
            int inMaint = errs.Count(r => InKalshiMaintenance(r.At));
            int inClosure = errs.Count(r => !InKalshiMaintenance(r.At) && InRecordedClosure(r.At));
            if (inMaint + inClosure > 0)
                Console.WriteLine($"                {inMaint} of the {errs.Count} fell inside Kalshi's weekly maintenance window "
                                + "(Thu 03:00-05:00 ET)"
                                + (inClosure > 0 ? $" and {inClosure} inside an unplanned closure the bot recorded" : "")
                                + " - the exchange was closed, not the order path. "
                                + (errs.Count - inMaint - inClosure > 0 ? $"{errs.Count - inMaint - inClosure} outside are the ones to read." : "None outside."));
        }

        if (got.Count > 0)
        {
            double contracts = got.Sum(r => r.Fill);
            double spend = got.Sum(r => r.Fill * (r.Avg > 0 ? r.Avg : r.Limit));
            var slips = got.Where(r => !double.IsNaN(r.Slip)).Select(r => r.Slip).OrderBy(x => x).ToList();
            Console.WriteLine($"   bought {contracts:0} contract(s) for ${spend:0.00}");
            if (slips.Count > 0)
                Console.WriteLine($"   slippage vs the screened ask: median {slips[slips.Count / 2]:+0.00;-0.00}c  "
                                + $"worst {slips[^1]:+0.00;-0.00}c   "
                                + $"({slips.Count(x => x <= 0)}/{slips.Count} at or better than screened)");
            // PARTIAL FILLS ARE THE QUIET FAILURE. Getting 3 of 12 contracts is not "a fill" for a strategy
            // whose whole question is whether the size is there; it is reported separately rather than
            // folded into the headline rate.
            int partial = got.Count(r => r.Fill < r.Req);
            if (partial > 0)
                Console.WriteLine($"   PARTIAL on {partial} of {got.Count} fills — the depth was not there for "
                                + "the full size.");

            // ── WHAT THE WALK ACTUALLY WAS, per Kalshi's own fill records ────────────────────────
            // The order log carries ONE price per order - the average - so a fill 3c above the screened ask
            // could be the book repricing before the IOC landed (every contract at one worse price) or the
            // order eating through levels (several prices). Those have opposite implications for sizing, and
            // the average cannot tell them apart. EvFillLadder records the individual fills.
            //
            // Measured 2026-09-22 across all 321 filled orders: 96% of the walk cost is REPRICING, 9% is
            // ladder consumption, and ladder-eating is FLAT across order sizes (6% of orders under 15, 4%
            // of 15-24, 5% of 25-lots). Size is not what makes us pay up - latency is. That settles whether
            // a bigger EV_LIVE_MAX_CONTRACTS would widen the walk: it would not.
            var lad = new List<(string Verdict, double Ctr, double Walk, double Fill)>();
            foreach (string lf in Directory.GetFiles(dir, "EvFillLadder_*.csv").OrderBy(f => f))
                foreach (var r in Csv.Read(lf))
                {
                    if (!InScope(Csv.Str(r, "Ticker"))) continue;
                    double fill = Csv.Num(r, "Filled"), walk = Csv.Num(r, "WalkCents");
                    string v = Csv.Str(r, "Verdict");
                    if (v.Length == 0 || double.IsNaN(fill) || fill <= 0 || double.IsNaN(walk)) continue;
                    lad.Add((v, fill, walk, fill));
                }
            if (lad.Count > 0)
            {
                double totCost = lad.Sum(x => x.Ctr * x.Walk) / 100.0;
                Console.WriteLine();
                Console.WriteLine($"   THE WALK, PER FILL RECORD  ({lad.Count} order(s) read back from Kalshi's own fills)");
                foreach (string v in new[] { "REPRICED", "LADDER", "AT-OR-BETTER", "single-price" })
                {
                    var g = lad.Where(x => x.Verdict == v).ToList();
                    if (g.Count == 0) continue;
                    double ctr = g.Sum(x => x.Ctr), cost = g.Sum(x => x.Ctr * x.Walk) / 100.0;
                    string what = v switch
                    {
                        "REPRICED"     => "one price, worse than screened - the book moved before the IOC landed",
                        "LADDER"       => "several prices - the order was bigger than the level it crossed",
                        "AT-OR-BETTER" => "got the screened price or better",
                        _              => "one price, nothing to compare against",
                    };
                    Console.WriteLine($"     {v,-13} {g.Count,4} order(s) {ctr,6:0} ctr   {g.Sum(x => x.Ctr * x.Walk) / ctr,+6:+0.00;-0.00}c   "
                                    + $"${-cost,7:0.00} " + (Math.Abs(totCost) > 1e-9 ? $"({100 * cost / totCost,3:0}% of the walk)" : "") + "   " + what);
                }
                // Does SIZE predict eating the ladder? If it does, a bigger cap costs more than the
                // counterfactual above assumes. If it does not, the cap is not what is protecting us.
                var bySize = new[] { (1.0, 14.9, "under 15"), (15.0, 24.9, "15-24"), (25.0, 1e9, "25+") };
                var parts = new List<string>();
                foreach (var (lo, hi, lab) in bySize)
                {
                    var g = lad.Where(x => x.Fill >= lo && x.Fill <= hi).ToList();
                    if (g.Count == 0) continue;
                    parts.Add($"{lab} {100.0 * g.Count(x => x.Verdict == "LADDER") / g.Count:0}%");
                }
                if (parts.Count > 0)
                    Console.WriteLine($"     share of orders that ate the ladder, by size: {string.Join(" · ", parts)}"
                                    + "   (flat = size is not what makes us pay up; latency is)");
            }

            // ── THE CAPS' RUNNING COST: what Kelly wanted vs what was sent, settled ──────────────
            // UncappedContracts is logged on every order row from 2026-09-15: the count quarter-Kelly asked
            // for with the edge haircut, the $25 ceiling and the 25-contract cap all off. Where it exceeds
            // what filled, the extra contracts are valued at the same outcome and the same fill price, so
            // this is "the P&L had the caps been off", bounded by the depth that was showing. Two numbers
            // matter: how often a cap binds (a cap that binds on most fills is a flat-stake rule wearing
            // Kelly's name) and whether the extra would have paid (nine-eight over three days when first
            // measured - noise). Rows before the column read NaN and are simply not counted.
            var capRows2 = got.Where(r => !double.IsNaN(r.Uncapped) && r.Uncapped > 0 && r.Fill >= 1).ToList();
            if (capRows2.Count > 0)
            {
                var bound2 = capRows2.Where(r => r.Uncapped > r.Fill + 0.5).ToList();
                double delta = 0; int nSet = 0, nWon = 0, nOpen = 0; double extraCtr = 0;
                foreach (var r in bound2)
                {
                    double extra = Math.Min(r.Uncapped, r.Depth > 0 ? r.Depth : r.Uncapped) - r.Fill;
                    if (extra <= 0) continue;
                    bool? w = settled.TryGetValue(r.Ticker, out var rec) ? rec.WonFor(r.Side) : null;
                    if (w is null) { nOpen++; continue; }
                    double px = r.Avg > 0 ? r.Avg : r.Limit;
                    delta += extra * ((w.Value ? 1.0 : 0.0) - px)
                           - (EvMath.OrderFee(px, (int)Math.Round(r.Fill + extra)) - EvMath.OrderFee(px, (int)Math.Round(r.Fill)));
                    extraCtr += extra; nSet++; if (w.Value) nWon++;
                }
                Console.WriteLine();
                Console.WriteLine($"   CAPS      {bound2.Count} of {capRows2.Count} logged fill(s) were cut by a cap "
                                + $"({100.0 * bound2.Count / capRows2.Count:0}%)   "
                                + $"uncapped would have changed settled P&L by ${delta:+0.00;-0.00} "
                                + $"({extraCtr:0} extra contract(s), {nWon}-{nSet - nWon} on {nSet} settled"
                                + (nOpen > 0 ? $", {nOpen} open" : "") + ")");
                if (bound2.Count > capRows2.Count / 2)
                    Console.WriteLine("             ^ a cap is deciding the size on most fills - that is flat staking with a Kelly label. "
                                    + "Raise EV_LIVE_MAX_CONTRACTS or accept it knowingly.");
            }

            // ── CAPACITY: how much COULD have been deployed on the markets we bought ──────────────
            // DepthToLimit is the WS ladder walked at-or-better than our limit, in contracts, at the
            // instant we screened. Times the price we paid, that is the dollars that were showing on
            // every market we actually got into — the ceiling on what the strategy could absorb, as
            // distinct from the Kelly stake, which is what we chose to put in.
            //
            // TWO NUMBERS, BECAUSE ONE IS A LIE. Measured 2026-09-11 over 162 fills: the raw total was
            // $1.05M, but 8 fills held 51% of it and the top one alone (a WTA main-draw match showing
            // 348,040 contracts) was $160k. That is a different liquidity regime — market-maker-backed
            // main-tour books — from the ITF/Challenger tail where most signals live, and a "per day"
            // built on it says the strategy can absorb capital it cannot. So the raw figure is printed
            // beside one with the outliers removed on the standard IQR fence (Q3 + 1.5×IQR), which on
            // that sample cut 10% of fills holding 68% of the dollars and left ~$22k/day against $70k.
            //
            // HOW HONEST IS THE SHOWING DEPTH? The partial fills are the direct test: on every one, the
            // venue filled exactly what the WS showed (10 showing -> 10 got, 16 -> 16). Accurate at the
            // sizes we trade; unverified at the sizes in the outliers, because we never took them.
            //
            // Fills under one contract are excluded. Kalshi's V2 API reports fractional fills, and four
            // orders on a book showing ZERO depth came back with 0.01-0.02 of a contract — someone's dust
            // resting order. They carry no depth and are not positions.
            var capRows = got.Where(r => r.Fill >= 1 && !double.IsNaN(r.Depth) && r.Depth >= 0)
                             .Select(r => (r.At, Usd: r.Depth * (r.Avg > 0 ? r.Avg : r.Limit),
                                           Spent: r.Fill * (r.Avg > 0 ? r.Avg : r.Limit)))
                             .ToList();
            if (capRows.Count >= 5)
            {
                var days = att.Select(r => r.At.Length >= 10 ? r.At[..10] : r.At).Distinct().Count();
                var usd  = capRows.Select(r => r.Usd).OrderBy(x => x).ToList();
                double Pct(double p) => usd[Math.Max(0, Math.Min(usd.Count - 1, (int)Math.Ceiling(p * usd.Count) - 1))];
                double q1 = Pct(0.25), q3 = Pct(0.75), fence = q3 + 1.5 * (q3 - q1);
                double total   = usd.Sum();
                double trimmed = capRows.Where(r => r.Usd <= fence).Sum(r => r.Usd);
                int    cut     = capRows.Count(r => r.Usd > fence);
                double spent   = capRows.Sum(r => r.Spent);
                var perDayAll  = capRows.GroupBy(r => r.At.Length >= 10 ? r.At[..10] : r.At)
                                        .Select(g => g.Sum(r => r.Usd)).OrderBy(x => x).ToList();
                var perDayTrim = capRows.Where(r => r.Usd <= fence)
                                        .GroupBy(r => r.At.Length >= 10 ? r.At[..10] : r.At)
                                        .Select(g => g.Sum(r => r.Usd)).OrderBy(x => x).ToList();
                double MedianOf(List<double> v) => v.Count == 0 ? 0 : v[v.Count / 2];

                Console.WriteLine();
                Console.WriteLine($"   CAPACITY  depth showing at our price on the {capRows.Count} market(s) we bought, "
                                + $"over {days} day(s)");
                Console.WriteLine($"     as showing        ${total,12:N0} total   ${total / Math.Max(1, days),10:N0}/day   "
                                + $"median day ${MedianOf(perDayAll),9:N0}");
                Console.WriteLine($"     outliers removed  ${trimmed,12:N0} total   ${trimmed / Math.Max(1, days),10:N0}/day   "
                                + $"median day ${MedianOf(perDayTrim),9:N0}   "
                                + $"[{cut} fill(s) above the ${fence:N0} IQR fence held "
                                + $"{(total > 0 ? 100.0 * (total - trimmed) / total : 0):0}% of the total]");
                Console.WriteLine($"     per fill          median ${Pct(0.5),9:N0}   p25 ${q1,9:N0}   p75 ${q3,9:N0}   "
                                + $"p90 ${Pct(0.9),9:N0}   max ${usd[^1],9:N0}");
                Console.WriteLine($"     we actually spent ${spent:N2} = {(total > 0 ? 100.0 * spent / total : 0):0.0}% of what was showing. "
                                + "The trimmed figure is the one to plan on; the raw one is a few");
                Console.WriteLine("     main-draw books whose depth we have never leaned on.");
            }
        }
        // ── REALISED P&L, on the contracts we actually own ────────────────────────────────────────
        // Section 5 asks "was the edge real?" over MODELLED contracts at a MODELLED cost. This asks a
        // different question — "did we make money?" — over the contracts that actually filled, at the price
        // actually paid, net of the fee the venue actually charged. The two can disagree and the gap is the
        // point: a fill one cent worse than the screened ask is half of a 2c edge, and no amount of correct
        // P_true recovers it. Quoted EV is shown beside realised for exactly that comparison.
        if (got.Count > 0)
        {
            int settledN = 0, wonN = 0, pending = 0;
            double pnl = 0, staked = 0, quotedUsd = 0, feesPaid = 0, walkUsd = 0, ctrN = 0, wonCtr = 0;
            // BOUGHT EV, EXACT. The bot's own P_true at the moment it ordered, times the contracts that
            // actually filled, less what was actually paid for them. "Actually" in the strongest sense
            // available, in this order:
            //   1. Kalshi's per-fill records (EvFillLadder) - every level's count x price, and the fee Kalshi
            //      itself charged. The ground truth; covers every order since the 2026-09-22 backfill.
            //   2. the order's reported average price x filled count, plus the fee Kalshi reported (FeeVenueUsd).
            //   3. the same with our modelled fee - only for rows written before FeeVenueUsd existed.
            // Partial fills and every sizing bound (Kelly clamp, edge haircut, $ ceiling, contract cap) are in
            // it by construction: it is priced on what FILLED, not on what the signal or Kelly asked for.
            //
            // The realised P&L below uses the IDENTICAL contracts and cost, so realised - bought is exactly
            // sum(contracts x (won - P_true)): the outcome noise, plus whatever bias P_true had on the bets
            // we took. Nothing about price, fees, slippage or sizing is left in that difference.
            double boughtExact = 0, residual = 0, residVar = 0, generalBias = 0;
            // per settled fill, on the EXACT cost basis, for the Kelly shadow below
            var perFill = new List<(double N, double Cost, bool Won, double P, double Limit,
                                    double ShadowA, double ShadowAB, double KWalk, double KShrink,
                                    string Key, bool Re)>();
            // ONE OUTCOME PER SIDE, NOT PER ORDER. With EV_LIVE_REENTRY a side can fill several times, and
            // every one of those orders wins or loses together - so error bars are built per ticker+side
            // (sum of its contracts, squared) rather than per order. Until 2026-09-28 each side filled once
            // and the two were identical; nothing printed before then changes.
            var bySide = new Dictionary<string, (double N, double NP, double Net)>(StringComparer.Ordinal);
            var firstFillAt = got.GroupBy(r => r.Ticker + "|" + r.Side, StringComparer.Ordinal)
                                 .ToDictionary(g => g.Key, g => g.OrderBy(r => r.At, StringComparer.Ordinal).First().At,
                                               StringComparer.Ordinal);
            int fromLadder = 0, fromVenueFee = 0, fromModelFee = 0;
            var ladderCost = new Dictionary<string, (double Ctr, double Notional, double Fee)>(StringComparer.Ordinal);
            foreach (string lf in Directory.GetFiles(dir, "EvFillLadder_*.csv"))
                foreach (var lr in Csv.Read(lf))
                {
                    if (!InScope(Csv.Str(lr, "Ticker"))) continue;
                    string oid = Csv.Str(lr, "OrderId");
                    string paid = Csv.Str(lr, "PaidLadder");
                    if (oid.Length == 0 || paid.Length == 0) continue;
                    double c = 0, notional = 0;
                    foreach (string lvl in paid.Split('|', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var at = lvl.Split('@');
                        if (at.Length == 2
                            && double.TryParse(at[0], NumberStyles.Any, CultureInfo.InvariantCulture, out double q)
                            && double.TryParse(at[1], NumberStyles.Any, CultureInfo.InvariantCulture, out double pr))
                        { c += q; notional += q * pr; }
                    }
                    double lfee = Csv.Num(lr, "FeeTotalUsd");
                    if (c > 0) ladderCost[oid] = (c, notional, double.IsNaN(lfee) ? 0 : lfee);
                }
            var nets = new List<double>();
            var losers = new List<(string Ticker, string Side, double Loss)>();
            foreach (var r in got)
            {
                bool? w = settled.TryGetValue(r.Ticker, out var rec) ? rec.WonFor(r.Side) : null;
                if (w is null) { pending++; continue; }

                // Price ACTUALLY paid, not the limit: the limit is the worst we allowed, and the gap
                // between them is the slippage reported above. Fall back to the limit only when the venue
                // did not report an average (older rows), which overstates cost rather than flattering it.
                double px   = r.Avg > 0 ? r.Avg : r.Limit;
                double fee  = double.IsNaN(r.Fee) ? 0.0 : r.Fee;
                double nCtr = r.Fill;
                double cost;
                if (r.OrderId.Length > 0 && ladderCost.TryGetValue(r.OrderId, out var lc))
                {
                    nCtr = lc.Ctr; cost = lc.Notional + lc.Fee; fee = lc.Fee; fromLadder++;
                }
                else if (!double.IsNaN(r.FeeVenue) && r.FeeVenue > 0)
                {
                    cost = r.Fill * px + r.FeeVenue; fee = r.FeeVenue; fromVenueFee++;
                }
                else
                {
                    cost = r.Fill * px + fee; fromModelFee++;
                }
                double pT = double.IsNaN(r.PTrue) ? 0.0 : r.PTrue;
                string sideKey = r.Ticker + "|" + r.Side;
                perFill.Add((nCtr, cost, w.Value, pT, r.Limit, r.ShadowA, r.ShadowAB, r.KWalk, r.KShrink,
                             sideKey, r.At != firstFillAt[sideKey]));
                boughtExact += nCtr * pT - cost;
                residual    += nCtr * ((w.Value ? 1.0 : 0.0) - pT);
                var sideAcc = bySide.TryGetValue(sideKey, out var prevSideAcc) ? prevSideAcc : (N: 0.0, NP: 0.0, Net: 0.0);
                bySide[sideKey] = (sideAcc.N + nCtr, sideAcc.NP + nCtr * pT, sideAcc.Net + (w.Value ? nCtr : 0.0) - cost);
                generalBias += nCtr * (_decileDiff.TryGetValue(Math.Min(9, (int)(pT * 10)), out double dd) ? dd : 0.0);
                wonCtr += w.Value ? nCtr : 0;
                double rest = double.IsNaN(r.RestPx) || r.RestPx <= 0 ? px : r.RestPx;
                ctrN    += nCtr;

                settledN++;
                if (w.Value) wonN++;
                staked    += cost;
                feesPaid  += fee;
                quotedUsd += (double.IsNaN(r.Ev) ? 0.0 : r.Ev / 100.0) * nCtr;     // EvCents is per contract
                double net = (w.Value ? nCtr : 0.0) - cost;                         // Kalshi pays $1 a contract
                pnl += net;
                if (net < 0) losers.Add((r.Ticker, r.Side, net));
            }
            // Per SIDE (see bySide): the residual's variance IF P_true were exactly right, and the P&L's spread.
            foreach (var sideTot in bySide.Values)
            {
                double pBar = sideTot.N > 0 ? sideTot.NP / sideTot.N : 0.0;
                residVar += sideTot.N * sideTot.N * pBar * (1 - pBar);
                nets.Add(sideTot.Net);
            }

            Console.WriteLine();
            if (settledN == 0)
                Console.WriteLine($"   P&L: none of the {got.Count} fill(s) has settled yet.");
            else
            {
                var col = pnl >= 0 ? ConsoleColor.Green : ConsoleColor.Red;
                // TWO EV NUMBERS, NOT ONE. `quoted` prices every contract at the screened top-of-book ask;
                // `bought` prices it at what we actually paid. The difference is the walk down the ladder,
                // and it is the honest basis for any projection - see MeasuredWalk.
                double boughtUsd = boughtExact;
                walkUsd = boughtUsd - quotedUsd;
                Console.WriteLine($"   REALISED  won {wonN}/{settledN}   staked ${staked:0.00} on {ctrN:0.##} contract(s)   "
                                + $"cost basis: {fromLadder} from Kalshi's own fill records, {fromVenueFee} from the order average + Kalshi's fee"
                                + (fromModelFee > 0 ? $", {fromModelFee} with our modelled fee (pre-dates the venue fee column)" : ""));
                Console.WriteLine($"             quoted EV ${quotedUsd,8:+0.00;-0.00}  ({100 * quotedUsd / Math.Max(ctrN, 1),+5:+0.00;-0.00}c/ctr)   "
                                + "OPTIMISTIC: every contract priced at the screened ask");
                Console.WriteLine($"             bought EV ${boughtUsd,8:+0.00;-0.00}  ({100 * boughtUsd / Math.Max(ctrN, 1),+5:+0.00;-0.00}c/ctr)   "
                                + "EXACT: the bot's P_true x contracts that actually filled - what was actually paid (price + Kalshi's fee).");
                Console.WriteLine("                                                 Partial fills, the Kelly clamp and every cap are already in it. PROJECT FROM THIS ONE.");
                Console.WriteLine($"             the walk  ${walkUsd,8:+0.00;-0.00}  ({100 * walkUsd / Math.Max(ctrN, 1),+5:+0.00;-0.00}c/ctr)   "
                                + "quoted -> bought: slippage and fee rounding. By order size: " + MeasuredWalk(dir, livePrefix).BySize);
                Console.ForegroundColor = col;
                Console.WriteLine($"   REALISED  P&L ${pnl:+0.00;-0.00}   "
                                + $"({(staked > 0 ? 100.0 * pnl / staked : 0):+0.0;-0.0}% on stake)   "
                                + $"fees ${feesPaid:0.00}");
                Console.ResetColor();
                // HOW MANY HAVE TO WIN. The edge sounds comfortable as "+2c a contract" and is not: at a
                // ~0.48 all-in cost it is a margin of about ONE PERCENTAGE POINT on the win rate. Saying it
                // this way makes the size of the thing being measured obvious, and makes it obvious why a
                // 3pt calibration miss in any large slice of the book would take the whole strategy with it.
                if (ctrN > 0)
                {
                    double be = staked / ctrN, wr = wonCtr / ctrN;
                    // CLUSTERED, not binomial. The first cut used sqrt(0.25 / contracts), which treats 6,707
                    // contracts as 6,707 independent coin flips - but every contract in one order shares that
                    // order's outcome. That understated the error bar ~4.6x and printed +1.5 sigma for what is
                    // really +0.3. The honest variance is sum over ORDERS of n^2 p(1-p), the same quantity the
                    // residual's error bar uses.
                    double seW = Math.Sqrt(residVar) / ctrN;
                    Console.WriteLine($"   BREAK-EVEN  we pay {be:0.0000}/contract all-in, so {100 * be:0.00}% of contracts must win; "
                                    + $"we are at {100 * wr:0.00}%");
                    Console.WriteLine($"               margin {100 * (wr - be):+0.00;-0.00}pt +/- {100 * seW:0.00}"
                                    + $" ({(seW > 0 ? (wr - be) / seW : 0):+0.0;-0.0} sigma) on {ctrN:0} contract(s)"
                                    + " - the whole strategy is this one number.");
                }

                // AN ERROR BAR, NOT A ROW-COUNT RULE OF THUMB. A dollar P&L is a sum of per-bet payoffs
                // whose spread scales with CONTRACTS, so "n >= 30, therefore meaningful" is simply wrong
                // here: 44 settled fills of ~12 contracts each carry a standard error near $40, and a
                // +$19 result sits comfortably inside it. Printing the SE beside the number is the only
                // honest way to show a green P&L that is not yet evidence of anything.
                double se = 0;
                if (nets.Count > 1)
                {
                    double m = nets.Average();
                    se = Math.Sqrt(nets.Sum(x => (x - m) * (x - m)) / (nets.Count - 1)) * Math.Sqrt(nets.Count);
                }
                // SPLIT THE GAP. realised - quoted mixes two unrelated things: the walk (systematic, ours)
                // and outcome-vs-P_true (luck, until the sample says otherwise). Reported apart so a run of
                // bad results cannot be mistaken for an execution problem, or the reverse.
                // THE RESIDUAL, PROVED. Computed independently as sum(contracts x (won - P_true)) and checked
                // against realised - bought: if a future edit ever prices the two on different contracts or a
                // different cost, this says so instead of silently leaking execution into "variance".
                double residSe = Math.Sqrt(residVar);
                bool reconciles = Math.Abs((pnl - boughtUsd) - residual) < 0.005;
                Console.WriteLine($"   RESIDUAL  realised - bought = ${pnl - boughtUsd:+0.00;-0.00}"
                                + (reconciles ? $"  = sum(contracts x (won - P_true)) to the cent"
                                              : $"  !! does NOT reconcile with sum(contracts x (won - P_true)) = ${residual:+0.00;-0.00} - the two are priced on different bases"));
                Console.WriteLine($"             nothing about price, fees, slippage or sizing is left in it: it is outcome noise plus any bias P_true had");
                Console.WriteLine($"             on the bets we took (adverse selection is one such bias).  +/- ${residSe:0.00} if P_true were exact"
                                + $" -> {(residSe > 0 ? (pnl - boughtUsd) / residSe : 0):+0.00;-0.00} sigma"
                                + (residSe > 0 && Math.Abs((pnl - boughtUsd) / residSe) < 2 ? "  = indistinguishable from variance." : "  = beyond variance: P_true is biased on our fills."));
                // SPLIT IT. "Bias P_true had on the bets we took" has two sources, and only one of them is
                // adverse selection. The oracle over- or under-predicts at a given P_true on EVERY row
                // (section 2) - that part would cost the same whether or not anyone traded against us. What
                // is left after removing it is the part that depends on having been FILLED: adverse selection,
                // plus variance. Measured 2026-09-23: -$67.53 of a -$71.45 residual was general bias; -$3.92
                // (-0.06pt a contract) was fill-specific. The lever is the oracle's calibration, not the fills.
                if (_decileDiff.Count > 0 && ctrN > 0)
                {
                    double fillSpecific = residual - generalBias;
                    Console.WriteLine($"             of which: the oracle's GENERAL bias ${generalBias,8:+0.00;-0.00}  ({100 * generalBias / ctrN:+0.00;-0.00}pt/ctr)"
                                    + "   - section 2's miss at these P_trues; costs the same traded or not");
                    Console.WriteLine($"                       FILL-SPECIFIC        ${fillSpecific,8:+0.00;-0.00}  ({100 * fillSpecific / ctrN:+0.00;-0.00}pt/ctr)"
                                    + "   - adverse selection + variance: the only part that is about being filled");
                }

                // ── KELLY SHADOW: the suggested corrections, priced on the SAME fills ───────────────────
                // Every order since 2026-09-28 logs what two corrected Kelly bases would have staked
                // (EvMath.KellyBasis): A = size on the expected FILL price (walk-aware), A+B = that plus the
                // winner's-curse shrink toward the market. Priced here exactly like the live line above - same
                // outcome, same cost per contract, never more contracts than actually filled (the depth was
                // what it was) - so the three rows differ ONLY in size. What to read: whether the P&L's t
                // holds up at the smaller size (the edge is in the per-contract numbers, which barely move)
                // and how many bets each floor would refuse. Nothing here was traded.
                var shadowRows = perFill.Where(x => !double.IsNaN(x.ShadowA) && !double.IsNaN(x.ShadowAB)
                                                    && x.ShadowA >= 0 && x.Limit > 0 && x.N > 0).ToList();
                if (shadowRows.Count > 0)
                {
                    int cap = (int)EvConfig.Env("EV_LIVE_MAX_CONTRACTS", 25);
                    double liveFloor = EvConfig.Env("EV_LIVE_KELLY_MIN_USD", 2.0);
                    var regimes = shadowRows.Select(x => $"walk {x.KWalk:0.00} shrink {x.KShrink:0.00}").Distinct().ToList();
                    Console.WriteLine();
                    Console.WriteLine($"   KELLY SHADOW  ({shadowRows.Count} settled fill(s) logged with shadow stakes; live basis: {string.Join(" / ", regimes)})");
                    Console.WriteLine("     what the corrected Kelly would have staked on the SAME fills - same outcomes, same prices; only the size differs. Not traded.");
                    Console.WriteLine("                          contracts   spend     bought EV        settled P&L ± SE (t)        skipped at $5 / $2 / $1");
                    void Variant(string name, Func<(double N, double Cost, bool Won, double P, double Limit,
                                                   double ShadowA, double ShadowAB, double KWalk, double KShrink,
                                                   string Key, bool Re), double> eff,
                                 Func<(double N, double Cost, bool Won, double P, double Limit,
                                      double ShadowA, double ShadowAB, double KWalk, double KShrink,
                                      string Key, bool Re), double>? stake)
                    {
                        double ctr = 0, spend = 0, bought = 0, pnlV = 0;
                        var eBySide = new Dictionary<string, (double E, double P)>(StringComparer.Ordinal);
                        foreach (var x in shadowRows)
                        {
                            double e = eff(x), cpc = x.Cost / x.N;
                            ctr += e; spend += e * cpc;
                            bought += e * (x.P - cpc);
                            pnlV   += e * ((x.Won ? 1.0 : 0.0) - cpc);
                            var ev0 = eBySide.TryGetValue(x.Key, out var evPrev) ? evPrev : (E: 0.0, P: x.P);
                            eBySide[x.Key] = (ev0.E + e, ev0.P);            // one outcome per side
                        }
                        double seV = Math.Sqrt(eBySide.Values.Sum(v => v.E * v.E * v.P * (1 - v.P)));
                        string skip = stake is null ? "      -"
                            : string.Join(" / ", new[] { 5.0, 2.0, 1.0 }.Select(f =>
                                  $"{100.0 * shadowRows.Count(x => stake(x) < f) / shadowRows.Count,3:0}%"));
                        Console.WriteLine($"     {name,-20} {ctr / shadowRows.Count,6:0.0}/order  ${spend,8:0.00}   ${bought,+7:+0.00;-0.00} ({100 * bought / Math.Max(ctr, 1e-9),+5:+0.00;-0.00}c)"
                                        + $"   ${pnlV,+8:+0.00;-0.00} ± {seV,6:0.00} ({(seV > 0 ? pnlV / seV : 0),+5:+0.00;-0.00})     {skip}");
                    }
                    double Eff(double stakeUsd, double limit, double n)
                        => Math.Min(EvMath.ContractsFor(stakeUsd, limit, 1.0, cap), n);
                    Variant("as traded", x => x.N, null);
                    Variant("A   walk-aware", x => Eff(x.ShadowA, x.Limit, x.N), x => x.ShadowA);
                    Variant("A+B + shrink", x => Eff(x.ShadowAB, x.Limit, x.N), x => x.ShadowAB);
                    Console.WriteLine($"     P&L is at NO floor (the pure sizing effect). The live floor is ${liveFloor:0.00}; a bet under it is refused, not shrunk.");
                    Console.WriteLine("     Turn on with EV_LIVE_KELLY_WALK_K=0.63 and EV_LIVE_KELLY_SHRINK=0.15 (lower EV_LIVE_KELLY_MIN_USD with the shrink).");
                }

                // ── RE-ENTRIES (EV_LIVE_REENTRY=1): a side bought again on a later signal ──────────────────
                // The question they answer is whether a signal that PERSISTS after we bought is still an edge,
                // or Kalshi holding a price it has reason to hold. Measured before turning it on (2026-09-28,
                // topup_scan): the hypothetical second bet ran +0.85pt ± 3.0 win-minus-P_true - fine, but that
                // was priced off telemetry. This is the real one. Read the win-minus-P_true column: a re-entry
                // group running clearly below the first entries is adverse selection, and re-entry comes off.
                // Error bars are per SIDE: a first entry and its re-entries win or lose together.
                if (perFill.Any(x => x.Re))
                {
                    Console.WriteLine();
                    Console.WriteLine($"   RE-ENTRIES  ({perFill.Count(x => x.Re)} settled re-entry order(s) on "
                                    + $"{perFill.Where(x => x.Re).Select(x => x.Key).Distinct().Count()} side(s))");
                    Console.WriteLine("                          orders  contracts   bought EV    win - P_true (per side)     realised");
                    foreach (var (label, pick) in new[] { ("first entries", false), ("re-entries", true) })
                    {
                        var grp = perFill.Where(x => x.Re == pick).ToList();
                        double gCtr = grp.Sum(x => x.N);
                        if (gCtr <= 0) continue;
                        double gBought = grp.Sum(x => x.N * x.P - x.Cost);
                        double gResid  = grp.Sum(x => x.N * ((x.Won ? 1.0 : 0.0) - x.P));
                        double gReal   = grp.Sum(x => (x.Won ? x.N : 0.0) - x.Cost);
                        double gVar    = grp.GroupBy(x => x.Key, StringComparer.Ordinal)
                                            .Sum(g => { double n = g.Sum(x => x.N), p = g.Sum(x => x.N * x.P) / n;
                                                        return n * n * p * (1 - p); });
                        double gSe = Math.Sqrt(gVar) / gCtr;
                        Console.WriteLine($"     {label,-20} {grp.Count,6}  {gCtr,9:0}   {100 * gBought / gCtr,+6:+0.00;-0.00}c"
                                        + $"    {100 * gResid / gCtr,+6:+0.00;-0.00}pt ± {100 * gSe:0.00}"
                                        + $"          {100 * gReal / gCtr,+6:+0.00;-0.00}c/ctr");
                    }
                    Console.WriteLine("     a re-entry is not a new outcome - it adds to a bet already made; the game cap (EV_LIVE_STAKE_GAME) bounds it.");
                }
                Console.WriteLine($"   quoted-vs-realised {pnl - quotedUsd:+0.00;-0.00}"
                                + (se > 0
                                   ? $"   |   P&L standard error +/- ${se:0.00} => "
                                     + (Math.Abs(pnl) > 2 * se ? "distinguishable from zero."
                                      : Math.Abs(pnl) > se     ? "INSIDE 2 sigma — suggestive, not evidence."
                                      : "INSIDE 1 sigma — this is noise, not a result.")
                                   : "."));
                if (pending > 0)
                    Console.WriteLine($"   {pending} fill(s) still open — not counted above.");
                if (losers.Count > 0 && losers.Count <= 6)
                    foreach (var l in losers.OrderBy(x => x.Loss))
                        Console.WriteLine($"      lost ${-l.Loss:0.00}  {l.Ticker} {l.Side}");
            }
        }

        // ── BALANCE ───────────────────────────────────────────────────────────────────────────────
        // THREE DIFFERENT NUMBERS, and the report is useless if it blurs them (see the note in
        // RefreshBankrollAsync, where mixing two of them was a real bug):
        //   shard cash    - spendable money on the trading shard, RIGHT NOW, from the venue. Collateral is
        //                   per shard, so the account total is the wrong number: it says we can trade when
        //                   the tennis shard is empty.
        //   equity in log - what the bot BELIEVED it had when each order went out (daily snapshot). Its
        //                   first->last movement across the run is the account actually turning over.
        //   bankroll      - the TELEMETRY BASIS. Pinned and deliberately fake; it sizes the Contracts
        //                   column and is not spendable. Labelled as such so it is never read as money.
        // ── HOW MUCH OF THE EQUITY MOVE COULD TRADING POSSIBLY EXPLAIN? ───────────────────────────
        // A binary contract cannot pay more than $1 or less than $0, so over any set of fills the BEST
        // conceivable outcome is every one winning and the worst is every one losing. Those two bound the
        // trading contribution exactly — no model, no settlement lookup, no assumption. Anything outside
        // them is money that came from somewhere other than the strategy: a deposit or a withdrawal.
        //
        // This exists because the equity line read a transfer as profit. Adding $500 to the shard made
        // "equity when ordering $198 -> $1090" look like a $891 gain, and the shard cross-check below
        // simultaneously fired "the shard was INFERRED WRONG" because live cash no longer matched the last
        // logged figure. Both were reporting a funding event as a fault.
        // SETTLED fills contribute a KNOWN amount; only the still-open ones need bounding. Bounding all of
        // them as "what if every fill won" was rigorous but useless: measured 2026-09-07, a $726 deposit
        // hid under a $759 theoretical-max-win bound and the report still blamed the shard lookup. Using
        // settlement where it exists tightens the bound to roughly the open stake, which is small.
        double settledPnl = 0, maxOpenGain = 0, maxOpenLoss = 0;
        foreach (var r in got)
        {
            double px  = r.Avg > 0 ? r.Avg : r.Limit;
            double fee = double.IsNaN(r.Fee) ? 0.0 : r.Fee;
            bool? w = settled.TryGetValue(r.Ticker, out var rec) ? rec.WonFor(r.Side) : null;
            if (w is null)
            {
                maxOpenGain += r.Fill * (1.0 - px) - fee;   // still open: best case
                maxOpenLoss += r.Fill * px + fee;           // still open: worst case
            }
            else settledPnl += (w.Value ? r.Fill : 0.0) - (r.Fill * px + fee);
        }
        double maxTradeGain = settledPnl + maxOpenGain;
        double maxTradeLoss = -(settledPnl - maxOpenLoss);
        var eqRows = rows.Where(r => !double.IsNaN(r.Equity) && r.Equity > 0)
                         .OrderBy(r => r.At, StringComparer.Ordinal).ToList();
        double eqMove = eqRows.Count > 1 ? eqRows[^1].Equity - eqRows[0].Equity : 0.0;
        double externalRaw = eqMove > maxTradeGain ? eqMove - maxTradeGain
                           : eqMove < -maxTradeLoss ? eqMove + maxTradeLoss : 0.0;
        // TOLERANCE, because the residual is a difference of two independently-sourced numbers. Fees,
        // partial fills, settlement landing either side of a daily equity snapshot and cent rounding all
        // leave a few dollars that are not a transfer. Reporting a $1 residual as a "deposit/withdrawal"
        // would train the reader to ignore the line on the day it says something real.
        double extTol = Math.Max(25.0, 0.03 * (eqRows.Count > 0 ? eqRows[0].Equity : 0));
        double external = Math.Abs(externalRaw) > extTol ? externalRaw : 0.0;

        Console.WriteLine();
        if (shardCash is double cash)
        {
            Console.WriteLine($"   BALANCE   shard {shardIdx} holds ${cash:0.00} spendable now");
            // CROSS-CHECK, because the shard index is INFERRED and a wrong one reads as a plausible number.
            // The equity in the log is what the bot itself read, on the shard it resolved from a live pair
            // at startup — so a large disagreement means this line is quoting the wrong pot of money, not
            // that the account moved.
            var lastEq = rows.Where(r => !double.IsNaN(r.Equity) && r.Equity > 0)
                             .OrderBy(r => r.At, StringComparer.Ordinal).LastOrDefault();
            // A gap between live cash and the last logged equity has TWO causes and they need opposite
            // responses: a mis-inferred shard (distrust this line) or a deposit since the last order
            // (distrust nothing). Funding is the benign one and it is now common, so say which it is
            // rather than always crying misconfiguration.
            double gap = cash - lastEq.Equity;
            if (lastEq.Equity > 0 && Math.Abs(gap) > Math.Max(50.0, 0.5 * lastEq.Equity))
            {
                Console.ForegroundColor = ConsoleColor.DarkYellow;
                if (gap > 0 && gap > maxTradeGain)
                    Console.WriteLine($"             ^ up ${gap:0.00} on the ${lastEq.Equity:0.00} last logged "
                                    + "— more than trading could return: FUNDS WERE ADDED since the last order.");
                else
                    Console.WriteLine($"             ^ but the bot last recorded ${lastEq.Equity:0.00} of "
                                    + "equity. A gap this large with no matching deposit usually means the "
                                    + "shard above was INFERRED WRONG (the lookup falls back to 0 on a market "
                                    + "the venue has forgotten) — trust the logged figure, not this one.");
                Console.ResetColor();
            }
        }
        else
            Console.WriteLine("   BALANCE   live balance not read (venue unavailable) — from the log only:");

        var eq = rows.Where(r => !double.IsNaN(r.Equity) && r.Equity > 0)
                     .OrderBy(r => r.At, StringComparer.Ordinal).ToList();
        if (eq.Count > 0)
        {
            double first = eq[0].Equity, last = eq[^1].Equity;
            Console.WriteLine($"             equity when ordering: ${first:0.00} -> ${last:0.00} "
                            + $"({last - first:+0.00;-0.00} across {eq.Count} order(s))"
                            + (Math.Abs(last - first) < 0.005
                               ? "  — one snapshot, so the run has not crossed a local midnight yet"
                               : ""));
            // THE MOVE IS NOT THE P&L. Say so whenever an external transfer is provably in there, and give
            // the trading bound beside it so the two are never read as one number.
            if (Math.Abs(external) > 0.005)
                Console.WriteLine($"             of which AT LEAST {external:+0.00;-0.00} is EXTERNAL "
                                + $"(deposit/withdrawal). Settled trading is {settledPnl:+0.00;-0.00}; open "
                                + $"positions can still swing +{maxOpenGain:0.00}/-{maxOpenLoss:0.00}. "
                                + "This line is NOT P&L — read that from REALISED above.");
        }
        var bk = rows.Select(r => r.Bank).Where(b => !double.IsNaN(b) && b > 0).Distinct().ToList();
        if (bk.Count == 1)
            Console.WriteLine($"             telemetry basis ${bk[0]:0.00} (PINNED and deliberately fake — "
                            + "sizes the Contracts column, is NOT money)");
        else if (bk.Count > 1)
            Console.WriteLine($"             telemetry basis MOVED across the run ({string.Join(" -> ", bk.Select(b => $"${b:0.00}"))}) "
                            + "— Kelly sizes are not comparable across that boundary.");

        // ── EVERY FILL, ONE LINE EACH ─────────────────────────────────────────────────────────────
        // Section 5 itemises signals; this itemises MONEY. The aggregate above cannot show which trades
        // carried the result, and at these sample sizes the answer is usually "two of them" — worth seeing
        // rather than inferring from a standard error.
        if (got.Count > 0)
        {
            Console.WriteLine();
            var fillsOrdered = got.OrderBy(r => r.At, StringComparer.Ordinal).ToList();
            DateTime newestFill = DateTime.MinValue;
            if (fillsOrdered.Count > 0)
                DateTime.TryParse(fillsOrdered[^1].At, CultureInfo.InvariantCulture,
                                  DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out newestFill);
            var fillCut = ListCutoff(newestFill);
            var fillsShown = fillsOrdered.Where(r =>
                fillCut == DateTime.MinValue
                || (DateTime.TryParse(r.At, CultureInfo.InvariantCulture,
                                      DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var fa)
                    && fa >= fillCut)).ToList();
            Console.WriteLine(fillsShown.Count < fillsOrdered.Count
                ? $"   FILLS (last {ListHours:0}h: {fillsShown.Count} of {fillsOrdered.Count}; the numbers above count all {fillsOrdered.Count})"
                : $"   FILLS ({got.Count})");
            foreach (var r in fillsShown)
            {
                bool? w = settled.TryGetValue(r.Ticker, out var rec) ? rec.WonFor(r.Side) : null;
                double px  = r.Avg > 0 ? r.Avg : r.Limit;
                double fee = double.IsNaN(r.Fee) ? 0.0 : r.Fee;
                double net = w is null ? double.NaN : (w.Value ? r.Fill : 0.0) - (r.Fill * px + fee);
                string when = r.At.Length >= 16 ? r.At.Substring(5, 11).Replace('T', ' ') : r.At;
                string slip = double.IsNaN(r.Slip) ? "     " : $"{r.Slip,+4:+0.0;-0.0}c";
                string tk = r.Ticker.Length <= 42 ? r.Ticker : r.Ticker[..42];
                Console.WriteLine($"     {when}  {tk,-42} {r.Side,-3} "
                                + $"x{r.Fill,-4:0} @{px:0.00}  ev{(double.IsNaN(r.Ev) ? 0 : r.Ev),+5:+0.0;-0.0}c "
                                + $"slip{slip} fee ${fee,4:0.00} "
                                + (w is null ? "-> OPEN" : w.Value ? $"-> WON  {net,+7:+0.00;-0.00}"
                                                                   : $"-> lost {net,+7:+0.00;-0.00}")
                                + (r.Fill < r.Req ? $"   [partial {r.Fill:0}/{r.Req}]" : ""));
            }
        }

        // -- THE COUNTERFACTUAL: would the MISSES have paid? --------------------------------------
        // This is the adverse-selection test, and it is the question section 7 exists to ask. If the orders
        // that did NOT fill would have won MORE often than the ones that did, then the book is choosing
        // which of our bets to accept - the fills are the ones the other side was happy to give us, and the
        // screened edge is systematically better than the tradeable one.
        //
        // -- TWO CORRECTIONS THE FIRST VERSION LACKED, both of which flattered the misses ----------
        //
        // (1) ONE OBSERVATION PER TICKER+SIDE. The same market signals repeatedly, so 195 missed ORDERS
        //     came from 120 distinct markets - 37 of them repeated, one six times. Re-counting a market's
        //     single settlement as several observations shrinks the error bar on a sample that never grew.
        //     This is the same argument PerCtr already makes about contracts inside one order; it applies
        //     just as forcefully one level up, and was not being applied there.
        //
        // (2) A MARKET WE ALSO FILLED CANNOT INFORM EITHER SIDE. 44 of those 195 sat on a ticker+side that
        //     did fill on another attempt, so one settlement was being counted into BOTH groups of a
        //     comparison between them. The question is "are the markets we CANNOT get better than the ones
        //     we CAN?", and a market in both categories answers neither.
        //
        // Measured 2026-09-08: correcting these FLIPS THE SIGN. Every-order gave misses better by +2.55c
        // (t=+0.46); one-per-market gives misses WORSE by 2.77c (t=-0.45); dropping the overlap, worse by
        // 2.59c (t=-0.39). All three are inside 1 sigma, so the verdict never changes - but the point
        // estimate and its direction were an artefact of counting repeats, and would have been read as a
        // finding the moment the sample grew enough to look significant.
        //
        // -- PRICING THE COUNTERFACTUAL ------------------------------------------------------------
        // Misses are valued at OUR LIMIT. The original comment called that "the worst we would have paid,
        // so this is a conservative estimate" - that is backwards. We did not fill BECAUSE nobody sold at
        // that limit; to have actually held the position we would have had to pay MORE. Section 9 makes it
        // worse: "came to us" means the ask RISES toward fair value, so after a miss the position gets more
        // expensive, not less. Valuing misses at a price that demonstrably became unavailable is therefore
        // OPTIMISTIC for the missed group, and it is the one remaining bias in this test. It is kept
        // because there is no defensible alternative price - but it is labelled honestly, and it means a
        // "misses look better" result should be discounted, never taken at face value.
        var missedAll = att.Where(r => r.Fill <= 0 && r.Req > 0).ToList();
        if (missedAll.Count > 0 && got.Count > 0)
        {
            bool Graded(string tk, string side)
                => settled.TryGetValue(tk, out var rec) && rec.WonFor(side) is not null;
            bool WonIt(string tk, string side) => settled[tk].WonFor(side) == true;
            static string Key(string tk, string side) => tk + "|" + side;

            // Markets that filled at least once - excluded from the missed side by (2) above.
            var filledKeys = new HashSet<string>(got.Select(r => Key(r.Ticker, r.Side)), StringComparer.Ordinal);

            // DESCRIPTIVE: every settled missed ORDER. This is the record of what we tried and did not get,
            // so it stays on the raw order basis - it is a tally, not a test.
            var missedGraded = missedAll.Where(r => Graded(r.Ticker, r.Side)).ToList();
            int mw = missedGraded.Count(r => WonIt(r.Ticker, r.Side));
            int mn = missedGraded.Count;

            // COMPARISON SET: one row per ticker+side (first attempt), never a market that also filled.
            var missedCmp = missedGraded.Where(r => !filledKeys.Contains(Key(r.Ticker, r.Side)))
                                        .GroupBy(r => Key(r.Ticker, r.Side), StringComparer.Ordinal)
                                        .Select(g => g.First()).ToList();
            int overlap = missedGraded.Count(r => filledKeys.Contains(Key(r.Ticker, r.Side)));
            int repeats = mn - overlap - missedCmp.Count;

            double mpnl = 0, mctr = 0;
            foreach (var r in missedGraded)
            {
                // CHARGE THE FEE. None was actually paid (no fill, no fee), but the counterfactual asks
                // what the trade WOULD have earned, and it would have carried one. Omitting it flattered
                // the figure by roughly the whole fee bill and made it incomparable with the realised P&L
                // printed above, which is net.
                mpnl += (WonIt(r.Ticker, r.Side) ? r.Req : 0.0) - r.Req * r.Limit
                      - EvMath.OrderFee(r.Limit, r.Req);
                mctr += r.Req;
            }

            // The fills' side is recomputed here rather than reusing the P&L above, so both halves come out
            // of the SAME expression and any change to one is forced on the other.
            var gotGraded = got.Where(r => Graded(r.Ticker, r.Side)).ToList();
            int fw = gotGraded.Count(r => WonIt(r.Ticker, r.Side));
            int fn = gotGraded.Count;
            double fpnl = 0, fctr = 0;
            foreach (var r in gotGraded)
            {
                double fpx = r.Avg > 0 ? r.Avg : r.Limit;
                fpnl += (WonIt(r.Ticker, r.Side) ? r.Fill : 0.0)
                      - (r.Fill * fpx + (double.IsNaN(r.Fee) ? 0.0 : r.Fee));
                fctr += r.Fill;
            }
            // Fills are deduped by the same rule so the two sides of the test are built alike. Until
            // 2026-09-28 no market ever filled twice and this was a no-op; with EV_LIVE_REENTRY=1 they do, and
            // this is what keeps the comparison one row per market instead of double-counting the fills.
            var gotCmp = gotGraded.GroupBy(r => Key(r.Ticker, r.Side), StringComparer.Ordinal)
                                  .Select(g => g.First()).ToList();

            if (mn > 0 && fn > 0)
            {
                // THE DOLLAR TALLY IS NOT A P&L, AND IT WAS BEING READ AS ONE. Measured 2026-09-12: the
                // tally said +$262 on 272 missed orders while the comparison set said the misses were flat
                // (+0.29c). Decomposed, the 133 independent markets had LOST $55; the entire positive
                // figure sat in the 139 orders the comparison excludes — 78 re-tries on a market already
                // counted (+$214) and 61 orders on markets we later filled (+$102).
                //
                // Re-tries win far more than their share (52 of 78, +18.8c/contract) and it is not edge:
                // the bot re-tries a market only while the signal PERSISTS, i.e. while the quoted edge is
                // still large, and Kelly sizes largest on exactly those — so the repeated orders are the
                // biggest orders on the most persistent signals, and when that market wins, EVERY repeat
                // books the win at full size. NIKROT YES req 22 @ 0.22 appears twice at +$16.89 each. You
                // cannot win a market twice.
                //
                // So the tally is printed WITH its split, and the reader is told which line to read.
                double pnlCmp = 0, pnlRep = 0, pnlOvl = 0;
                int nCmp = 0, nRep = 0, nOvl = 0;
                {
                    var cmpKeys = new HashSet<string>(missedCmp.Select(r => Key(r.Ticker, r.Side) + "|" + r.At),
                                                      StringComparer.Ordinal);
                    foreach (var r in missedGraded)
                    {
                        double pnl = (WonIt(r.Ticker, r.Side) ? r.Req : 0.0) - r.Req * r.Limit
                                   - EvMath.OrderFee(r.Limit, r.Req);
                        if (filledKeys.Contains(Key(r.Ticker, r.Side)))            { pnlOvl += pnl; nOvl++; }
                        else if (cmpKeys.Contains(Key(r.Ticker, r.Side) + "|" + r.At)) { pnlCmp += pnl; nCmp++; }
                        else                                                          { pnlRep += pnl; nRep++; }
                    }
                }

                Console.WriteLine();
                Console.WriteLine($"   MISSED ({mn} settled no-fill order(s), priced at our limit - see note)");
                Console.WriteLine($"     would have won {mw}/{mn} ({100.0 * mw / mn:0.0}%)   "
                                + $"would have made ${mpnl:+0.00;-0.00} net of a modelled fee"
                                + (mctr > 0 ? $"  ({mpnl / mctr * 100:+0.00;-0.00}c/contract)" : ""));
                Console.WriteLine($"       of which:  {nCmp} independent market(s) ${pnlCmp:+0.00;-0.00}   |   "
                                + $"{nRep} re-tr{(nRep == 1 ? "y" : "ies")} on a market already counted ${pnlRep:+0.00;-0.00}   |   "
                                + $"{nOvl} on market(s) we DID fill ${pnlOvl:+0.00;-0.00}");
                Console.WriteLine("       ^ orders, not bets: a market that signals five times and wins is booked five times "
                                + "here. Read the INDEPENDENT figure; the rest is the same winners repeated.");

                // WHY THEY MISSED. A no-fill is one of two very different things, and only one of them is
                // about us. DepthToLimit on the order row is the WS ladder at-or-better than our limit at the
                // moment the order went out. -1 (or 0) means the live book was ALREADY above our limit: the
                // edge was gone before the order existed, and no order speed catches a price that is not
                // there - Kalshi repriced between Pinnacle's move and our VALUATION, which is detection
                // latency (the recheck cooldown), not order latency. > 0 means depth was showing at our
                // price and the order still came back empty: the only kind of miss faster ORDER placement
                // (send before the REST read, move to a server) could ever recover. Measured 2026-09-15:
                // 422 repriced, 12 truly missed - and 8 of the 12 were our own HTTP errors on one burst.
                // A latency-miss rate under a few percent says the order path is not the constraint.
                var missedAll_ = att.Where(r => r.Fill <= 0 && r.Req > 0).ToList();
                var repriced   = missedAll_.Where(r => !double.IsNaN(r.Depth) && r.Depth <= 0).ToList();
                var trueMiss   = missedAll_.Where(r => !double.IsNaN(r.Depth) && r.Depth > 0).ToList();
                var depthUnk   = missedAll_.Count - repriced.Count - trueMiss.Count;
                int tmErr      = trueMiss.Count(r => !string.IsNullOrEmpty(r.Status)
                                                     && r.Status.Contains("error", StringComparison.OrdinalIgnoreCase));
                int tmRested   = trueMiss.Count - tmErr;
                int realOpps   = tmRested + got.Count;
                Console.WriteLine($"     WHY THEY MISSED (all {missedAll_.Count} no-fill orders, settled or not):");
                Console.WriteLine($"       REPRICED      {repriced.Count,4}  live book already above our limit when the order went out - the "
                                + "edge was gone; no order speed would have caught it");
                Console.WriteLine($"       TRULY MISSED  {trueMiss.Count,4}  depth was showing at our limit and the order still did not fill"
                                + (tmErr > 0 ? $"  ({tmErr} of those were OUR HTTP errors, {tmRested} rested unfilled)" : ""));
                if (depthUnk > 0)
                    Console.WriteLine($"       unknown       {depthUnk,4}  rows that predate the DepthToLimit column");
                if (realOpps > 0)
                {
                    double lmr = 100.0 * tmRested / realOpps;
                    Console.WriteLine($"     LATENCY MISS RATE on real opportunities: {tmRested} / ({tmRested} + {got.Count} filled) = {lmr:0.0}%"
                                    + (tmErr > 0 ? $"   ({100.0 * trueMiss.Count / (trueMiss.Count + got.Count):0.0}% counting the HTTP errors)" : ""));
                    Console.WriteLine(lmr < 5
                        ? "       -> the ORDER path is not the constraint. The repriced pile argues for DETECTION latency "
                          + "(EV_RECHECK_COOLDOWN_MS), not for order speed or a server move."
                        : lmr < 15
                        ? "       -> a real but modest cost. Worth timing the REST+verify hop before spending on a server move."
                        : "       -> order-placement latency is costing fills. Send before the REST read; consider co-location.");
                }
                Console.WriteLine($"     actually  won {fw}/{fn} ({100.0 * fw / fn:0.0}%) on the fills"
                                + (fctr > 0 ? $"                    ({fpnl / fctr * 100:+0.00;-0.00}c/contract)" : ""));
                Console.WriteLine("     (those two c/contract figures are CONTRACT-weighted totals; the "
                                + "per-contract edge below is ORDER-weighted, one vote per market.)");

                // PER-CONTRACT EDGE WITH ERROR BARS, not a win-rate gap against a hand-picked threshold.
                // Win rate misses the thing that matters: being filled on the SMALL edges and missing the
                // big ones is adverse selection even when both groups win equally often.
                //
                // Each fill or miss is ONE observation. Contracts inside a single order share an outcome,
                // and so do repeated orders on one market - both would shrink the error bar on a sample
                // that never grew, so neither is counted more than once.
                static (int N, double M, double Se) PerCtr(IEnumerable<double> v)
                {
                    var l = v.ToList();
                    if (l.Count < 2) return (l.Count, l.Count == 1 ? l[0] : 0, double.NaN);
                    double m = l.Average();
                    double sd = Math.Sqrt(l.Sum(x => (x - m) * (x - m)) / (l.Count - 1));
                    return (l.Count, m, sd / Math.Sqrt(l.Count));
                }
                var fE = PerCtr(gotCmp.Select(r => {
                                    double px = r.Avg > 0 ? r.Avg : r.Limit;
                                    double fe = double.IsNaN(r.Fee) ? 0 : r.Fee;
                                    return (WonIt(r.Ticker, r.Side) ? 1.0 : 0.0)
                                         - (px + fe / Math.Max(r.Fill, 1)); }));
                var mE = PerCtr(missedCmp.Select(r =>
                                    (WonIt(r.Ticker, r.Side) ? 1.0 : 0.0) - r.Limit));

                Console.WriteLine();
                Console.WriteLine($"     COMPARISON SET  filled {fE.N} market(s)   missed {mE.N} market(s)"
                                + $"   [dropped {repeats} repeat order(s) on a market already counted, and "
                                + $"{overlap} order(s) on a market we DID fill]");

                if (mE.N < 2 || fE.N < 2)
                {
                    Console.WriteLine("     not enough independent markets on one side to compare - no test run.");
                }
                else
                {
                    Console.WriteLine($"     PER-CONTRACT EDGE   filled {100 * fE.M:+0.00;-0.00}c "
                                    + $"+/- {100 * fE.Se:0.00}c   missed {100 * mE.M:+0.00;-0.00}c "
                                    + $"+/- {100 * mE.Se:0.00}c");
                    double d = mE.M - fE.M;
                    double sed = Math.Sqrt(fE.Se * fE.Se + mE.Se * mE.Se);
                    double tt = sed > 0 ? d / sed : 0;
                    Console.WriteLine($"     ADVERSE SELECTION: misses {(d >= 0 ? "better" : "worse")} by "
                                    + $"{100 * Math.Abs(d):0.00}c/contract +/- {100 * sed:0.00}c (t={tt:+0.00;-0.00}) - "
                                    + (Math.Abs(tt) > 2
                                       ? (d > 0 ? "REAL: the book is filling us on the weaker edges."
                                                : "REAL, and in our favour: we get the better half.")
                                       : Math.Abs(tt) > 1 ? "suggestive, not yet evidence."
                                       : "indistinguishable from variance."));
                    if (d > 0)
                        Console.WriteLine("     ^ misses are valued at a limit nobody sold at, which flatters "
                                        + "them - discount a positive result here.");

                    // THE SAME TEST ON THE TRULY MISSED ONLY. "Did the ones we were too slow for pay?" is the
                    // adverse-selection question that actually bears on latency; the repriced pile cannot
                    // answer it because there was never a price to be slow to. Usually too small to read -
                    // which is itself the finding.
                    var tmCmp = missedCmp.Where(r => !double.IsNaN(r.Depth) && r.Depth > 0
                                                   && !(r.Status ?? "").Contains("error", StringComparison.OrdinalIgnoreCase)).ToList();
                    if (tmCmp.Count >= 2)
                    {
                        var tE = PerCtr(tmCmp.Select(r => (WonIt(r.Ticker, r.Side) ? 1.0 : 0.0) - r.Limit));
                        double dt = tE.M - fE.M, sdt = Math.Sqrt(fE.Se * fE.Se + (double.IsNaN(tE.Se) ? 0 : tE.Se * tE.Se));
                        Console.WriteLine($"     TRULY MISSED only   n={tE.N}  edge {100 * tE.M:+0.00;-0.00}c"
                                        + (double.IsNaN(tE.Se) ? "" : $" +/- {100 * tE.Se:0.00}c")
                                        + $"   vs filled {100 * fE.M:+0.00;-0.00}c   diff {100 * dt:+0.00;-0.00}c"
                                        + (sdt > 0 ? $" (t={dt / sdt:+0.00;-0.00})" : "")
                                        + (tE.N < 10 ? "   - too few to read; that is the point" : ""));
                    }
                    else
                        Console.WriteLine("     TRULY MISSED only   fewer than 2 settled - nothing to compare, which is the finding.");
                }
            }
        }

        var lat = att.Where(r => !double.IsNaN(r.Ms)).Select(r => r.Ms).OrderBy(x => x).ToList();
        if (lat.Count > 0)
            Console.WriteLine($"   order round-trip: median {lat[lat.Count / 2]:0}ms  p90 {lat[(int)(0.9 * (lat.Count - 1))]:0}ms");
        var bad = att.Where(r => r.Status.StartsWith("error", StringComparison.OrdinalIgnoreCase)).ToList();
        if (bad.Count > 0)
            Console.WriteLine($"   {bad.Count} attempt(s) ERRORED at the venue: "
                            + string.Join(", ", bad.Select(b => b.Status).Distinct().Take(4)));
        Console.WriteLine("   A low fill rate is the finding, not a fault: it means the book we screen is not");
        Console.WriteLine("   the book we can trade, and the edge is smaller than the telemetry suggests.");
    }

    /// <summary>True when a UTC timestamp string falls in Kalshi's documented weekly maintenance window,
    /// Thursdays 03:00-05:00 US Eastern (DST-aware). Unparseable -> false.</summary>
    public static bool InKalshiMaintenance(string atIso)
        => DateTime.TryParse(atIso, CultureInfo.InvariantCulture,
                             DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var utc)
           && InKalshiMaintenance(utc);

    private static TimeZoneInfo? _eastern;
    private static bool _easternLooked;

    public static bool InKalshiMaintenance(DateTime at)
    {
        if (at == DateTime.MinValue) return false;
        if (!_easternLooked)
        {
            _easternLooked = true;
            foreach (string id in new[] { "America/New_York", "Eastern Standard Time" })
                try { _eastern = TimeZoneInfo.FindSystemTimeZoneById(id); break; } catch { }
        }
        if (_eastern is null) return false;
        var utc = at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : DateTime.SpecifyKind(at, DateTimeKind.Utc);
        var et = TimeZoneInfo.ConvertTimeFromUtc(utc, _eastern);
        return et.DayOfWeek == DayOfWeek.Thursday && et.Hour >= 3 && et.Hour < 5;
    }

    /// <summary>When the maintenance window containing <paramref name="at"/> ends (05:00 ET that Thursday, as UTC),
    /// or null outside it. 10:00Z in US standard time, 09:00Z in daylight time - the hold's alert says which.</summary>
    public static DateTime? KalshiMaintenanceEndUtc(DateTime at)
    {
        if (!InKalshiMaintenance(at) || _eastern is null) return null;
        var utc = at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : DateTime.SpecifyKind(at, DateTimeKind.Utc);
        var et = TimeZoneInfo.ConvertTimeFromUtc(utc, _eastern);
        return TimeZoneInfo.ConvertTimeToUtc(new DateTime(et.Year, et.Month, et.Day, 5, 0, 0, DateTimeKind.Unspecified), _eastern);
    }

    /// <summary>Closed periods the live bot recorded in ev_venue_closures.jsonl (see <see cref="VenueHold"/>), read
    /// once per process. The scheduled window is known by the clock; an unplanned closure only by this file.
    /// The self-test sets its own list so the real file can never leak into a test.</summary>
    internal static IReadOnlyList<(DateTime Start, DateTime End)>? Closures;

    public static bool InRecordedClosure(DateTime at) => VenueHold.Contains(Closures ??= VenueHold.Load(), at);

    public static bool InRecordedClosure(string atIso)
        => DateTime.TryParse(atIso, CultureInfo.InvariantCulture,
                             DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var utc)
           && InRecordedClosure(utc);

    /// <summary>What a real order pays ABOVE the price it was quoted at, measured on filled orders.
    ///
    /// <para><b>Why this exists.</b> Every EV in this report is priced at the Kalshi REST ask - the top of
    /// the book, i.e. the price of the FIRST contract - and then multiplied by the whole order. A 25-lot
    /// eats through that level into the next ones. Measured 2026-09-22 over 321 settled fills / 6,101
    /// contracts: -0.93c per contract, of which orders of 20+ carried $49.87 of the $56.69. That is not a
    /// loss of edge (the IOC limit IS the break-even limit, so 0 of 321 fills bought under the 1c floor)
    /// but it is a permanent haircut on the QUOTE, and a projection that ignores it is optimistic by
    /// roughly a third of the edge.</para>
    ///
    /// <para>Returned per contract in dollars, negative = we paid more than quoted. Includes the fee
    /// difference (modelled vs charged), which is ~0.01c and rounds away. NaN when nothing has filled.</para>
    /// </summary>
    public readonly record struct Walk(double PerContract, double Contracts, double Dollars,
                                       double ShareFromLargeOrders, string BySize);

    private static Walk? _walk;

    /// <summary>Section 2's calibration miss per P_true decile (realised - predicted), over EVERY settled
    /// observation. Section 7 uses it to say how much of the fills' residual is the oracle's general bias
    /// - present whether or not we trade - and how much is specific to the bets that got filled.</summary>
    private static readonly Dictionary<int, double> _decileDiff = new();

    /// <summary>Section 6's FILLABLE settlement test, kept for the radar's SETTLEMENT line: single-sided markets,
    /// edge per contract after the measured walk (at the screened ask when no walk is measured yet - Walked says
    /// which), its SE, the always-valid radius at the current n, and the n where that bound clears zero at this
    /// edge (0 = not within 200k). Null when section 6 had too little to say.</summary>
    private sealed record FillableVerdict(int N, double Edge, bool Walked, double Se, double Radius, long Target);
    private static FillableVerdict? _fillableVerdict;

    public static Walk MeasuredWalk(string dir, string livePrefix)
    {
        if (_walk is { } cached) return cached;
        double ctr = 0, dollars = 0, bigDollars = 0;
        var bucket = new (int Lo, int Hi, string Label, double Ctr, double Dol)[]
            { (1, 9, "1-9", 0, 0), (10, 19, "10-19", 0, 0), (20, 24, "20-24", 0, 0), (25, int.MaxValue, "25+", 0, 0) };
        foreach (string f in Directory.GetFiles(dir, livePrefix + "_*.csv"))
            foreach (var r in Csv.Read(f))
            {
                if (!InScope(Csv.Str(r, "Ticker"))) continue;
                double n = Csv.Num(r, "FillCount");
                if (double.IsNaN(n) || n < 1) continue;
                double px = Csv.Num(r, "AvgFillPrice");
                if (double.IsNaN(px) || px <= 0) px = Csv.Num(r, "LimitPrice");
                double rest = Csv.Num(r, "RestAsk");
                if (double.IsNaN(rest) || rest <= 0) rest = px;
                double feeCharged = Csv.Num(r, "FeeChargedUsd");
                if (double.IsNaN(feeCharged)) feeCharged = 0;
                // quoted cost = n * (rest + modelled fee);  paid = n * px + fee charged
                double d = n * rest + n * EvMath.FeePerContract(rest) - (n * px + feeCharged);
                ctr += n; dollars += d;
                for (int i = 0; i < bucket.Length; i++)
                    if (n >= bucket[i].Lo && n <= bucket[i].Hi)
                    { bucket[i].Ctr += n; bucket[i].Dol += d; if (bucket[i].Lo >= 20) bigDollars += d; }
            }
        if (ctr <= 0) return (_walk = new Walk(double.NaN, 0, 0, double.NaN, "")).Value;
        string bySize = string.Join(" · ", bucket.Where(b => b.Ctr > 0)
            .Select(b => $"{b.Label} {-100 * b.Dol / b.Ctr:+0.00;-0.00}c"));
        return (_walk = new Walk(dollars / ctr, ctr, dollars,
                                 dollars < 0 ? bigDollars / dollars : double.NaN, bySize)).Value;
    }

    /// <summary>Depth bands, FIXED rather than quantiles. Quartile cuts move every time data arrives, so a
    /// band means something different each week and nothing can be tracked across runs. Measured 2026-09-23
    /// the quartile boundaries sat at 266 / 2152 / 10292; these are the round numbers beside them.</summary>
    private static readonly (double Lo, double Hi, string Label)[] DepthBands =
    {
        (0, 250, "THIN <250"), (250, 2000, "MEDIUM 250-2k"),
        (2000, 10000, "DEEP 2k-10k"), (10000, double.MaxValue, "DEEPEST >10k"),
    };

    /// <summary>
    /// Is the edge worse where the book is deeper? A thick offer can mean a market maker who knows something
    /// we do not; a thin one can mean a quote nobody has bothered to update. Both stories are plausible and
    /// only the data settles it.
    ///
    /// <para><b>Depth at SCREEN time is a legitimate stratifier</b> — it is known before the outcome. This is
    /// the distinction that invalidated the "ordinary matches win 43%" claim on 2026-09-14: those flags
    /// (QUIET_END, ABRUPT_END, UPSET_PATH) were computed FROM the result, so splitting on them sorted the
    /// wins from the losses by construction. Nothing here can do that.</para>
    ///
    /// <para><b>The headline is the monotone test, not the buckets.</b> With four buckets, the best of them
    /// clears 2 sigma about one run in ten under the null — so a single glowing band is what noise looks
    /// like, and reading one as a finding is how a strategy acquires a rule that costs money. Measured
    /// 2026-09-23 on 491 settled fillable markets: no monotone relationship (r=-0.02, t=-0.53), while the
    /// MEDIUM band showed +10.8c against +1.1/+1.6/+0.1 elsewhere. That bucket survived a permutation test
    /// at quartile cuts (p=0.042) and failed at these fixed cuts (p=0.093) — fragile to where the boundary
    /// is drawn, which is the signature of noise rather than structure. It is printed so it can be WATCHED,
    /// with the n it would need to be believed.</para>
    /// </summary>
    private static void DepthToxicity(string dir, IReadOnlyDictionary<string, SettlementRecord> settled,
                                      string livePrefix, IReadOnlyList<Obs> obs, string followPrefix)
    {
        // ── basis 1: every fillable signal, one per ticker+side (the widest independent sample) ──
        var sig = obs.Where(o => o.IsSignal && !double.IsNaN(o.WsDepth) && o.WsDepth > 0 && o.Won is not null)
                     .Select(o => (Depth: o.WsDepth, Edge: (o.Won!.Value ? 1.0 : 0.0) - o.Cost,
                                   Won: o.Won!.Value ? 1.0 : 0.0, P: o.PUsed, Quoted: o.Ev))
                     .ToList();
        // ── basis 2: what we actually bought ──
        var fills = new List<(double Depth, double Edge, double Won, double P, double Quoted)>();
        foreach (string f in Directory.GetFiles(dir, livePrefix + "_*.csv").OrderBy(x => x))
            foreach (var r in Csv.Read(f))
            {
                if (!InScope(Csv.Str(r, "Ticker"))) continue;
                double n = Csv.Num(r, "FillCount"), d = Csv.Num(r, "DepthToLimit");
                if (double.IsNaN(n) || n < 1 || double.IsNaN(d) || d <= 0) continue;
                string tk = Csv.Str(r, "Ticker"), sd = Csv.Str(r, "Side");
                bool? w = settled.TryGetValue(tk, out var rec) ? rec.WonFor(sd) : null;
                if (w is null) continue;
                double px = Csv.Num(r, "AvgFillPrice");
                if (double.IsNaN(px) || px <= 0) px = Csv.Num(r, "LimitPrice");
                double fee = Csv.Num(r, "FeeChargedUsd");
                if (double.IsNaN(fee)) fee = 0;
                fills.Add((d, (w.Value ? 1.0 : 0.0) - (px + fee / n), w.Value ? 1.0 : 0.0, Csv.Num(r, "PTrue"),
                           Csv.Num(r, "EvCents") / 100.0));
            }
        if (sig.Count < 20 && fills.Count < 20) return;

        Console.WriteLine();
        Console.WriteLine("   ADVERSE SELECTION BY DEPTH  (is a thicker offer a better-informed one?)");
        Console.WriteLine("     depth = contracts at or better than our limit WHEN WE SCREENED - known before the outcome, so this split is honest.");

        static (int N, double M, double Se) Stat(IEnumerable<double> v)
        {
            var l = v.ToList();
            if (l.Count < 2) return (l.Count, l.Count == 1 ? l[0] : 0, double.NaN);
            double m = l.Average();
            double sd = Math.Sqrt(l.Sum(x => (x - m) * (x - m)) / (l.Count - 1));
            return (l.Count, m, sd / Math.Sqrt(l.Count));
        }

        static (double R, double T) Monotone(List<(double Depth, double Edge, double Won, double P, double Quoted)> v)
        {
            if (v.Count < 10) return (double.NaN, double.NaN);
            var x = v.Select(a => Math.Log(Math.Max(a.Depth, 1))).ToList();
            var y = v.Select(a => a.Edge).ToList();
            double mx = x.Average(), my = y.Average();
            double cov = 0, vx = 0, vy = 0;
            for (int i = 0; i < x.Count; i++) { cov += (x[i] - mx) * (y[i] - my); vx += (x[i] - mx) * (x[i] - mx); vy += (y[i] - my) * (y[i] - my); }
            if (vx <= 0 || vy <= 0) return (double.NaN, double.NaN);
            double r = cov / Math.Sqrt(vx * vy);
            return (r, Math.Abs(r) >= 1 ? double.NaN : r * Math.Sqrt((x.Count - 2) / (1 - r * r)));
        }

        void Basis(string name, List<(double Depth, double Edge, double Won, double P, double Quoted)> v)
        {
            if (v.Count < 20) { Console.WriteLine($"     {name}: {v.Count} settled - too few to split yet."); return; }
            Console.WriteLine($"     -- {name} (n={v.Count}) --");
            string peak = ""; double peakT = 0;
            foreach (var (lo, hi, label) in DepthBands)
            {
                var g = v.Where(a => a.Depth >= lo && a.Depth < hi).ToList();
                if (g.Count < 5) { Console.WriteLine($"       {label,-15} {g.Count,4}  (too few)"); continue; }
                var st = Stat(g.Select(a => a.Edge));
                double w = g.Average(a => a.Won), pt = g.Average(a => a.P);
                double t = st.Se > 0 ? st.M / st.Se : 0;
                if (Math.Abs(t) > Math.Abs(peakT)) { peakT = t; peak = label; }
                // CUSHION FRAMING. Quoted EV in cents IS the cushion in percentage points: a band quoting
                // +3.2c survives a 3.2pt calibration miss and no more. Printing the miss beside the cushion
                // shows how much of it a band has already spent - and printing the error bar shows that at
                // this n the bar is WIDER than the cushion, which is the real reason nothing is decidable yet.
                double cush = 100 * g.Average(a => a.Quoted);
                var calSt = Stat(g.Select(a => a.Won - a.P));
                Console.WriteLine($"       {label,-15} {g.Count,4}   edge {100 * st.M,+6:+0.00;-0.00}c +/- {100 * st.Se,4:0.00}"
                                + $"   won {100 * w,5:0.0}% vs P_true {100 * pt,5:0.0}%   {100 * (w - pt),+5:+0.0;-0.0}pt"
                                + $"   cushion {cush,+5:+0.0}pt, spent {100 * calSt.M,+5:+0.0;-0.0} +/- {100 * calSt.Se,3:0.0}"
                                + (100 * calSt.Se > cush ? " (bar > cushion)" : ""));
            }
            var (r, tt) = Monotone(v);
            if (double.IsFinite(tt))
                Console.WriteLine($"       MONOTONE TEST  log(depth) vs edge: r={r:+0.000;-0.000} t={tt:+0.00;-0.00}   -> "
                                + (Math.Abs(tt) < 2 ? "no depth effect. THIS is the honest headline."
                                                    : tt < 0 ? "deeper books ARE worse - act on this."
                                                             : "deeper books are BETTER - act on this."));
            if (Math.Abs(peakT) >= 2 && Math.Abs(tt) < 2)
                Console.WriteLine($"       ({peak} sits at {peakT:+0.0;-0.0} sigma, but the best of four bands clears 2 sigma about "
                                + "one run in ten by chance. Watch whether it PERSISTS; do not size on it.)");
        }

        Basis("fillable signals, one per ticker+side", sig);
        Basis("live fills", fills);

        // ── CONVERGENCE BY DEPTH: the only test that can answer this in a useful timeframe ──────────
        // Settlement is a binary draw with a ~0.5 standard deviation against a ~0.03 edge, so separating
        // one depth band from the rest on P&L needs thousands of settled markets per band: at the measured
        // spread, detecting a 2c gap in the DEEPEST band would take about SIX YEARS. Convergence does not
        // wait for an outcome - it measures whether Kalshi moved to our price - and its t-statistics run
        // an order of magnitude higher on the same number of signals.
        //
        // WHY IT ANSWERS THE QUESTION. "Toxic depth" means the size resting against us belongs to someone
        // better informed. If that were true, their price would NOT come to ours after we took it. A band
        // that converges is a band that was not picking us off, whatever its P&L has done so far.
        //
        // This matters more than it looks: 86% of all deployable dollars sit in the DEEPEST band
        // (2026-09-23: $70.7k of $82.3k a day), so a filter that excluded it would cap the strategy at a
        // fraction of its capacity forever. That trade is only worth making on evidence, and this is the
        // only line that will produce evidence before the bankroll needs the answer.
        var conv = new Dictionary<(int Band, string Key), (double Move, double Gap)>();
        foreach (var r in ReportCache.LoadFollowUps(dir, followPrefix))
        {
            if (r.Decision != "SIGNAL" || double.IsNaN(r.EntryDepth) || r.EntryDepth <= 0) continue;
            if (!double.IsFinite(r.AgeSec) || !double.IsFinite(r.EntryAsk)
                || !double.IsFinite(r.EntryPTrue) || !double.IsFinite(r.NowAsk)) continue;
            if (Math.Abs(r.AgeSec - 20) > 4) continue;                    // the T+20 checkpoint
            int b = 0;
            for (int i = 0; i < DepthBands.Length; i++)
                if (r.EntryDepth >= DepthBands[i].Lo && r.EntryDepth < DepthBands[i].Hi) { b = i; break; }
            var key = (b, r.Ticker + "|" + r.Side);
            if (conv.ContainsKey(key)) continue;
            conv[key] = ((r.NowAsk - r.EntryAsk) * (r.EntryPTrue > r.EntryAsk ? 1 : -1) * 100,
                         Math.Abs(r.EntryPTrue - r.EntryAsk) * 100);
        }
        if (conv.Count >= 20)
        {
            Console.WriteLine("     -- convergence at T+20 by depth (resolves years sooner than settlement) --");
            for (int b = 0; b < DepthBands.Length; b++)
            {
                var v = conv.Where(kv => kv.Key.Band == b).Select(kv => kv.Value).ToList();
                if (v.Count < 10) { Console.WriteLine($"       {DepthBands[b].Label,-15} {v.Count,4}  (too few)"); continue; }
                var st = Stat(v.Select(x => x.Move));
                int up = v.Count(x => x.Move > 1e-9), dn = v.Count(x => x.Move < -1e-9);
                // % OF GAP CLOSED is the confound-controlled version: a liquid book moves fewer cents just
                // because it is liquid, so the raw MOVE penalises depth for being deep. The share of the
                // gap it actually closes does not. Measured 2026-09-23 the deepest band had the BIGGEST gap
                // (4.73c) and closed the SMALLEST share of it (21% vs 37-47%), so liquidity does not explain it.
                double gap = v.Average(x => x.Gap);
                Console.WriteLine($"       {DepthBands[b].Label,-15} {v.Count,4}   MOVE {st.M,+6:+0.00;-0.00}c +/- {st.Se,4:0.00}"
                                + $" (t={(st.Se > 0 ? st.M / st.Se : 0),+5:+0.0;-0.0})   came-to-us {(up + dn > 0 ? 100.0 * up / (up + dn) : 0),5:0.0}%"
                                + $"   gap {gap,4:0.00}c, closed {(gap > 0 ? 100 * st.M / gap : 0),5:0.0}%");
            }
            Console.WriteLine("       a band that still converges was NOT picking us off, whatever its P&L says. Negative MOVE in a band");
            Console.WriteLine("       is the signature that would justify a depth filter - and would cost most of the strategy's capacity.");
        }
    }

    // ── Statistics ────────────────────────────────────────────────────────────────────────────────────
    /// <summary>Mean squared error of a probability forecast. Lower is better, and it is the one number
    /// that compares two de-vig methods without arguing about thresholds.</summary>
    public static double Brier(IEnumerable<(double P, bool Won)> v)
    {
        var l = v.ToList();
        return l.Count == 0 ? double.NaN : l.Average(x => Math.Pow(x.P - (x.Won ? 1.0 : 0.0), 2));
    }

    /// <summary>Standard error of a realised proportion, Agresti-Coull adjusted (add two successes and two
    /// failures). The naive sqrt(p(1-p)/n) returns EXACTLY ZERO whenever a bucket is all wins or all losses,
    /// so a 2-for-2 split printed "+/- 0.000" — perfect confidence from two observations. This never
    /// collapses and is better behaved at the small n every early bucket has.</summary>
    private static double Se(int wins, int n)
    {
        double pa = (wins + 1.0) / (n + 2.0);
        return Math.Sqrt(pa * (1 - pa) / (n + 2.0));
    }

    private static string Bar(double predicted, double realised, int width = 22)
    {
        int a = (int)Math.Round(Math.Clamp(predicted, 0, 1) * width);
        int b = (int)Math.Round(Math.Clamp(realised, 0, 1) * width);
        var c = new char[width];
        for (int i = 0; i < width; i++) c[i] = '·';
        if (a < width) c[Math.Max(0, a)] = 'p';
        if (b < width) c[Math.Max(0, b)] = c[Math.Max(0, b)] == 'p' ? '#' : 'r';
        return new string(c);
    }

    /// <summary>Section 4f's classification: one entry per SETTLED, SIGNALLED ticker+side (they share an
    /// outcome), by the best depth any of its signals showed at our limit - "deep" (>= takeCtr), "thin" (> 0) or
    /// "none" (-1: the ask sat above the limit) - graded at the first signal deep enough, else the first with
    /// any depth, else the first: the live path buys at whichever signal the book will fill, not only the first
    /// (see Dedupe). Rows with no depth reading (they predate the column) or no cost are skipped.</summary>
    internal static List<(string Cls, Obs O)> TakeableSides(IEnumerable<Obs> all, int takeCtr)
        => all.Where(o => o.IsSignal && o.Won.HasValue && !double.IsNaN(o.WsDepth)
                       && !double.IsNaN(o.Cost) && !double.IsNaN(o.PUsed))
              .GroupBy(o => (o.Ticker, o.Side))
              .Select(g =>
              {
                  var l = g.OrderBy(o => o.At).ToList();
                  var deep = l.FirstOrDefault(o => o.WsDepth >= takeCtr);
                  var thin = l.FirstOrDefault(o => o.WsDepth > 0);
                  return (Cls: deep is not null ? "deep" : thin is not null ? "thin" : "none", O: deep ?? thin ?? l[0]);
              })
              .ToList();

    // ── The report ────────────────────────────────────────────────────────────────────────────────────
    /// <param name="livePrefix">Which pipeline's order log section 7 reads — "EvLive" or "EvDerivLive".
    /// NOT optional-with-a-default on purpose: a default would silently make the derivative report show
    /// MONEYLINE fills, which is the one failure this whole split exists to prevent and which no
    /// number in the output would reveal.</param>
    public static void Report(List<Obs> all, IReadOnlyDictionary<string, SettlementRecord> settled,
                              bool dedupe, string livePrefix,
                              double? shardCash = null, int shardIdx = 0,
                              string followPrefix = "EvFollowUp")
    {
        Console.WriteLine();
        Console.WriteLine("══ CALIBRATION REPORT ══════════════════════════════════════════════════════");

        var obs = dedupe ? Dedupe(all) : all;
        var graded = obs.Where(o => o.Won.HasValue).ToList();

        // RETIRED SPORTS ARE EVIDENCE ABOUT THE ORACLE, NOT ABOUT THE STRATEGY - so the split has to be
        // real. Section 4d already argued exactly this, but only section 5 acted on it: 4, 4b and 4c POOLED
        // every sport, and soccer is roughly two thirds of the settled volume while losing essentially all
        // of it. That is not a small bias. Measured 2026-08-24: the pooled bias read -0.018, concealing
        // tennis at +0.062 against soccer at -0.232; and an in-play oracle-age gradient that looked like a
        // decisive staleness effect (0 wins in 7 above 1s) was seven in-play SOCCER rows - Pinnacle
        // suspending on goals - while tennis has never once produced a signal on a quote older than 1s.
        // An oracle-age guard was nearly shipped on the strength of that pooled number.
        // So: 2 and 3 keep every sport, because the de-vig is sport-agnostic and needs the volume;
        // 4/4b/4c/5 see only LIVE sports, because they answer strategy questions; 4d stays pooled,
        // because it is the section whose whole job is to show the split.
        var retired = (Environment.GetEnvironmentVariable("EV_REPORT_RETIRED_SPORTS") ?? "soccer")
                      .Split(',', StringSplitOptions.RemoveEmptyEntries)
                      .Select(x => x.Trim().ToLowerInvariant())
                      .Where(x => x.Length > 0).ToHashSet();
        var live = graded.Where(o => !retired.Contains(Sport(o.Ticker))).ToList();

        // ── 1. Coverage ───────────────────────────────────────────────────────────────────────────────
        // Count only the markets THIS dataset actually contains. Counting the whole store reported "32
        // market(s) still active" under 25 observations across 17 markets — three numbers that cannot all
        // be about the same thing, because the store also holds markets from earlier sessions whose rows
        // are not in these files.
        var mine = all.Select(o => o.Ticker).Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        int distinctTickers = mine.Count;
        var mineRecs = settled.Where(kv => mine.Contains(kv.Key)).Select(kv => kv.Value).ToList();
        // "Still active" = no answer of any kind yet. A walkover IS an answer - no ball played, Kalshi settled
        // it at a fair price - it just has no winner to grade; counted as pending, 233 finished markets looked
        // open (2026-11-04). Its observations are counted apart, never graded.
        int active  = mineRecs.Count(r => !(r.IsFinal || r.IsWalkover || r.IsGone));
        int walkMkt = mineRecs.Count(r => r.IsWalkover);
        int walkObs = obs.Count(o => !o.Won.HasValue && settled.TryGetValue(o.Ticker, out var r) && r.IsWalkover);
        int lost    = mineRecs.Count(r => r.IsGone && r.Terminal);       // neither the live lookup nor the archive
        int unasked = mineRecs.Count(r => r.IsGone && !r.Terminal);      // an old gone the archive missed this run
        Console.WriteLine($"\n1. COVERAGE");
        Console.WriteLine($"   {all.Count} logged row(s) → {obs.Count} independent observation(s) "
                        + $"({(dedupe ? "one per ticker+side" : "NOT deduped")}) across {distinctTickers} market(s)");
        if (LastMisorientedDropped > 0)
        {
            // Stated, not silent. A quietly shorter dataset is indistinguishable from a quieter day, and the
            // whole reason these rows are excluded is that they looked plausible row by row.
            Console.ForegroundColor = ConsoleColor.DarkYellow;
            Console.WriteLine($"   EXCLUDED {LastMisorientedDropped} row(s) from {MisorientedTickers().Count} "
                            + "MIS-ORIENTED ticker(s) (ev_misoriented.json) — their Pinnacle token named the "
                            + "OPPONENT, so their EV is a phantom. Still present in the telemetry.");
            Console.ResetColor();
        }
        if (LastSourceGapDropped > 0)
        {
            Console.ForegroundColor = ConsoleColor.DarkYellow;
            Console.WriteLine($"   EXCLUDED {LastSourceGapDropped} row(s) where the Kalshi WS book and REST "
                            + $"disagreed by >{MaxSourceGapCents:0.#}c — one source was stale, and the gap "
                            + "manufactures apparent edge through the prescreen slack.");
            Console.ResetColor();
        }
        if (LastStaleAgeDropped > 0)
        {
            Console.ForegroundColor = ConsoleColor.DarkYellow;
            Console.WriteLine($"   EXCLUDED {LastStaleAgeDropped} in-play row(s) whose oracle quote was older "
                            + $"than {MaxInPlayAgeMs:0}ms — an ageing quote is a feed dying, not a slow tick.");
            Console.ResetColor();
        }
        if (LastMaintenanceDropped > 0 || LastClosureDropped > 0 || LastVenueErrorDropped > 0)
        {
            Console.ForegroundColor = ConsoleColor.DarkYellow;
            if (LastMaintenanceDropped > 0)
                Console.WriteLine($"   EXCLUDED {LastMaintenanceDropped} signal row(s) inside Kalshi's weekly maintenance window (Thu 03:00-05:00 ET) — "
                                + "the venue refused every order; a signal there says nothing about the strategy. Non-signal rows stay (oracle calibration).");
            if (LastClosureDropped > 0)
                Console.WriteLine($"   EXCLUDED {LastClosureDropped} signal row(s) inside an unplanned Kalshi closure the bot recorded "
                                + $"({VenueHold.FileName}) — same reasoning: a frozen book, nothing buyable.");
            if (LastVenueErrorDropped > 0)
                Console.WriteLine($"   EXCLUDED {LastVenueErrorDropped} signal(s) whose order attempt errored at the venue — "
                                + "a miss that was ours or Kalshi's, not the book's (section 7 still counts the attempts).");
            Console.ResetColor();
        }
        Console.WriteLine($"   settled: {graded.Count}   walkover: {walkObs}   "
                        + $"awaiting settlement: {obs.Count - graded.Count - walkObs} "
                        + $"({active} market(s) still active)");
        if (walkMkt > 0)
            Console.WriteLine($"   walkover = {walkMkt} market(s) where no ball was played: Kalshi settled them at a "
                            + "fair price, so there is no winner to grade.");

        // ── ORIENTATION SANITY: are the pairs behind these numbers pointing at the right player? ──────
        // EVERY FIGURE BELOW ASSUMES THE PAIRING IS SOUND. A flipped pair - Pinnacle token naming the
        // OPPONENT - still produces a de-vig, still clears EV, and still books; it simply prices one player
        // against the other's probability, so its "edge" is a phantom of roughly |1-2p|. Ten such tickers
        // are already excluded by ev_misoriented.json, and they were found only because their settled
        // results were impossible. This runs the check up front instead, on every resolve, because a
        // calibration report built on flipped pairs is confidently wrong rather than obviously broken.
        //
        // FREE AND LOCAL: pair_ledger.jsonl already records `kalshi_outcome` and `stored_name` (the Pinnacle
        // selection our token pointed at) side by side, and the rows already hold both prices, so this needs
        // no API and no fixture mapping. Names first, then the PRICE (whose probability is Pinnacle's P: ours,
        // or its mirror?) settles what names cannot - see OrientationCheck for the rules and the 12-11 fix.
        OrientationCheck(all);
        if (lost > 0)
        {
            // Not a rounding error in the sample — it is data that can never be recovered, so it is stated
            // outright rather than absorbed into "awaiting settlement" where it would look like patience.
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"   LOST: {lost} market(s) Kalshi has no record of - its live lookup and its historical "
                            + "archive both answer 404 - with no result ever banked. Those observations are unrecoverable.");
            Console.ResetColor();
        }
        if (unasked > 0)
        {
            Console.ForegroundColor = ConsoleColor.DarkYellow;
            Console.WriteLine($"   {unasked} market(s) marked gone before 2026-11-04 asked only the live lookup, and the "
                            + "archive could not be asked about them this run - the next --resolve asks again.");
            Console.ResetColor();
        }
        if (graded.Count == 0)
        {
            Console.WriteLine("\n   Nothing has settled yet — no calibration is possible. This is normal early:");
            Console.WriteLine("   a match that is postponed sits 'active' against a fallback close_time two");
            Console.WriteLine("   weeks out, while one that is played finalizes within the hour.");
            return;
        }

        // ── 2. Calibration by decile ──────────────────────────────────────────────────────────────────
        Console.WriteLine($"\n2. CALIBRATION BY P_true DECILE  (proportional de-vig, {graded.Count} settled)");
        Console.WriteLine("   bucket        n   predicted   realised    diff   p=predicted r=realised");
        _decileDiff.Clear();
        foreach (var g in graded.GroupBy(o => Math.Min(9, (int)(o.PProp * 10))).OrderBy(g => g.Key))
        {
            var l = g.ToList();
            double pred = l.Average(o => o.PProp), real = l.Count(o => o.Won!.Value) / (double)l.Count;
            _decileDiff[g.Key] = real - pred;
            Console.WriteLine($"   {g.Key / 10.0:0.0}-{(g.Key + 1) / 10.0:0.0}  {l.Count,5}   "
                            + $"{pred,9:0.000}   {real,8:0.000}  {real - pred,+7:+0.000;-0.000}   {Bar(pred, real)}");
        }

        // ── 3. Pooled bias — the number that decides it ───────────────────────────────────────────────
        Console.WriteLine($"\n3. POOLED BIAS");
        foreach (var (name, sel) in new (string, Func<Obs, double>)[]
                 { ("proportional", o => o.PProp), ("Shin", o => o.PShin) })
        {
            double pred = graded.Average(sel);
            double real = graded.Count(o => o.Won!.Value) / (double)graded.Count;
            double se   = Se(graded.Count(o => o.Won!.Value), graded.Count);
            double z    = se > 0 ? (real - pred) / se : 0;
            double brier = Brier(graded.Select(o => (sel(o), o.Won!.Value)));
            Console.WriteLine($"   {name,-13} predicted {pred:0.0000}   realised {real:0.0000}   "
                            + $"diff {real - pred:+0.0000;-0.0000} ± {se:0.0000} (z={z:+0.0;-0.0})   "
                            + $"Brier {brier:0.0000}");
        }
        Console.WriteLine("   Lower Brier = better-calibrated forecast. A |z| under about 2 means the sample");
        Console.WriteLine("   cannot yet distinguish this bias from chance — collect more before acting on it.");

        // ORACLE ACCURACY AND STRATEGY ACCURACY ARE DIFFERENT QUESTIONS. The pooled line above grades every
        // market we looked at, which is the right test of whether the de-vig produces an honest probability
        // — and it is answerable from ANY sport, including ones we have stopped trading. This line grades
        // only the subset we would have BOUGHT. A de-vig can be well calibrated in general while the rows
        // that clear an EV threshold are exactly the ones where it is wrong, and only the second line sees
        // that. Reported separately rather than blended, because blending them answers neither.
        // LIVE SPORTS ONLY, unlike the two lines above it. Those grade the DE-VIG, which is
        // sport-agnostic and needs soccer's volume to be worth reading. This one grades the STRATEGY,
        // and a retired sport has no vote in that. Left pooled it was actively misleading: on
        // 2026-08-25 seven soccer signals that went 0-for-7 against a predicted 0.220 dragged the
        // headline signal diff from +0.016 (tennis, section 4c) to -0.005, flipping its sign on 7 of
        // 78 rows — so the report's most prominent signal number disagreed with 4c and 4d for no
        // reason a reader could see.
        var sigOnly = live.Where(o => o.IsSignal).ToList();
        if (sigOnly.Count > 0)
        {
            int smk = sigOnly.Select(o => o.Ticker).Distinct(StringComparer.Ordinal).Count();
            double sp = sigOnly.Average(o => o.PProp), sr = sigOnly.Count(o => o.Won!.Value) / (double)sigOnly.Count;
            Console.WriteLine($"   SIGNALS ONLY  n={sigOnly.Count} across {smk} market(s)  predicted {sp:0.0000}  "
                            + $"realised {sr:0.0000}  diff {sr - sp:+0.0000;-0.0000} +/- "
                            + $"{Se(sigOnly.Count(o => o.Won!.Value), sigOnly.Count):0.0000}");
            if (smk < 5)
                Console.WriteLine($"   ^ {smk} market(s) is not a sample. This line is a placeholder until the count grows.");
        }
        else Console.WriteLine("   SIGNALS ONLY  (none settled yet — the strategy itself is still ungraded)");

        // ── 4. Splits: the in-play / oracle-lag question ──────────────────────────────────────────────
        Console.WriteLine($"\n4. SPLITS  (does the edge survive where it was found?)"
                        + (live.Count != graded.Count
                           ? $"  [LIVE ONLY: {graded.Count - live.Count} row(s) from {string.Join(",", retired)} excluded]"
                           : ""));
        // EVERY LINE CARRIES ITS DISTINCT-MARKET COUNT. A mean over observations that mostly come from ONE
        // market is a mean over one outcome, and it reads exactly like a result: measured 2026-08-22, a
        // guard-grading line showed "+3.50c, 11 up / 1 down" that was a single WTA match sampled twelve
        // times, and a 125-signal drift figure that was three football matches. Both were briefly believed.
        // Printing `mk=` next to `n=` makes that visible at the point of reading rather than three analyses
        // later, and `n >> mk` earns an explicit warning rather than a footnote.
        void Split(string label, IEnumerable<Obs> sub)
        {
            var l = sub.ToList();
            if (l.Count == 0) { Console.WriteLine($"   {label,-22} (none)"); return; }
            int mk = l.Select(o => o.Ticker).Distinct(StringComparer.Ordinal).Count();
            double pred = l.Average(o => o.PProp), real = l.Count(o => o.Won!.Value) / (double)l.Count;
            string warn = mk == 1 && l.Count > 2 ? "  <- ONE MARKET"
                        : l.Count >= 4 * Math.Max(mk, 1) ? "  <- few markets"
                        : "";
            Console.WriteLine($"   {label,-22} n={l.Count,4} mk={mk,3}  predicted {pred:0.000}  realised {real:0.000}  "
                            + $"diff {real - pred:+0.000;-0.000} +/- {Se(l.Count(o => o.Won!.Value), l.Count):0.000}{warn}");
        }
        var inPlay = live.Where(o => o.InPlay).ToList();
        var pre    = live.Where(o => !o.InPlay).ToList();
        Split("in-play", inPlay);
        Split("pre-match", pre);

        // ── MARKET TYPE ───────────────────────────────────────────────────────────────────────────
        // Printed ONLY once a derivative has actually settled. On a moneyline-only sample these lines
        // are three rows saying the same thing as the header, and a report that pads itself with
        // known-empty splits trains the reader to skim past the ones that do matter.
        //
        // This is the number that decides EV_LIVE_DERIVATIVES. Derivatives are watched and logged but
        // never bought, precisely so this split can be read BEFORE any money is committed to them —
        // none of the moneyline calibration transfers, because a total is a different market with its
        // own depth profile priced off a different Pinnacle line.
        if (live.Any(x => x.MarketType != "moneyline"))
        {
            foreach (var g in live.GroupBy(x => x.MarketType).OrderBy(g => g.Key, StringComparer.Ordinal))
                Split($"type: {g.Key}", g);
            Console.WriteLine("   Derivatives are NOT traded live (EV_LIVE_DERIVATIVES=0). Read their "
                            + "line above as the");
            Console.WriteLine("   evidence for turning that on — and mind mk=, a handful of markets "
                            + "sampled often is not a sample.");
        }

        // ORACLE AGE, WITHIN IN-PLAY ONLY. Split across the whole sample it is not a second test at all:
        // in-play quotes are pushed constantly and pre-match ones sit quiet, so "age" and "in-play" are the
        // same variable wearing two names — the first run reported byte-identical numbers for both pairs.
        // A lag effect can only show up as a gradient among rows that are otherwise alike.
        Split("  in-play, oracle <1s", inPlay.Where(o => o.OracleAgeMs >= 0 && o.OracleAgeMs < 1000));
        Split("  in-play, oracle >=1s", inPlay.Where(o => o.OracleAgeMs >= 1000));

        double Corr(Func<Obs, double> a, Func<Obs, double> b)
        {
            if (live.Count < 3) return double.NaN;
            double ma = live.Average(a), mb = live.Average(b);
            double sab = live.Sum(o => (a(o) - ma) * (b(o) - mb));
            double sa = Math.Sqrt(live.Sum(o => Math.Pow(a(o) - ma, 2)));
            double sb = Math.Sqrt(live.Sum(o => Math.Pow(b(o) - mb, 2)));
            return sa * sb > 0 ? sab / (sa * sb) : double.NaN;
        }
        double conf = Corr(o => o.InPlay ? 1 : 0, o => Math.Min(o.OracleAgeMs, 10_000));
        if (double.IsFinite(conf))
            Console.WriteLine($"   in-play vs oracle-age correlation: {conf:+0.00;-0.00}"
                            + (Math.Abs(conf) > 0.7
                                ? "  — CONFOUNDED. These two splits are measuring one variable; the lag "
                                + "question cannot be answered until the sample contains quiet in-play rows "
                                + "or busy pre-match ones."
                                : "  — separable enough to read the two splits independently."));
        Console.WriteLine("   If in-play calibrates WORSE than pre-match, the in-play signals are oracle lag:");
        Console.WriteLine("   we are seeing Pinnacle a second late while Kalshi has already repriced.");
        // ── 4b. HOW BIG THE MOVE WAS, and WHAT THE GUARDS COST ────────────────────────────────────────
        // NOT a test of who led. RequirePinnacleRising is on, so every SIGNAL already has our fair value
        // rising - all of them are Pinnacle-initiated. PINNACLE_LED is only the subset whose move cleared
        // LedMoveMin (3pt) with Kalshi following by under a third of it; STANDING is the RESIDUAL, which
        // is dominated by moves SMALLER than 3pt. So this compares a big jump against an ordinary one.
        // If STANDING does as well, size buys nothing and EV_REQUIRE_PINNACLE_LED only shrinks the sample.
        Console.WriteLine("\n4b. HOW BIG WAS THE PINNACLE MOVE  (not who led - every signal is Pinnacle-led)");
        foreach (var g in live.Where(o => o.Regime.Length > 0)
                                .GroupBy(o => o.Regime).OrderByDescending(g => g.Count()))
            Split(g.Key.ToLowerInvariant(), g);
        if (!live.Any(o => o.Regime.Length > 0))
            Console.WriteLine("   (no rows carry MoveRegime yet — it was added 2026-08-22)");
        Console.WriteLine("   THIS GRADES MOVE SIZE, NOT WHO LED. Every signal is already Pinnacle-initiated");
        Console.WriteLine("   (RequirePinnacleRising is on), so PINNACLE_LED is only the subset whose move");
        Console.WriteLine("   was >=3pt with Kalshi barely following, and STANDING is the RESIDUAL - mostly");
        Console.WriteLine("   moves under 3pt. If STANDING does as well, a big jump buys nothing and");
        Console.WriteLine("   EV_REQUIRE_PINNACLE_LED would only shrink the sample.");

        // Every guard writes its own Decision, so each one can be graded on what it REMOVED. Five filters
        // were added in a single evening against single observed failures; this is the only thing that can
        // say whether they cut noise or cut edge.
        Console.WriteLine("\n4c. WHAT EACH GUARD SUPPRESSED  (did it remove noise, or remove edge?)");
        foreach (var g in live.Where(o => o.Decision.Length > 0 && o.Decision != "REJECTED_REST")
                                .GroupBy(o => o.Decision).OrderByDescending(g => g.Count()))
            Split(g.Key.ToLowerInvariant(), g);
        Console.WriteLine("   A suppressed class that calibrates WELL is edge we threw away — loosen that guard.");

        // ── 4d. BY SPORT ──────────────────────────────────────────────────────────────────────────────
        // SPLIT, NOT FILTER. It is tempting to delete a sport once it has been ruled out for trading —
        // soccer was, on 44,246 rows showing zero oracle-led moves. But that verdict was about CAPTURABILITY
        // (Pinnacle suspends on goals, so we are structurally last), not about whether the de-vigged number
        // was CORRECT. Those are independent, and §2/§3 test the second one. On 2026-08-22 soccer held 96 of
        // the 104 settled outcomes: dropping it would have left the de-vig validated by eight observations.
        // So a retired sport still pays rent as evidence about the ORACLE, and the split is what keeps it
        // from contaminating conclusions about the STRATEGY.
        Console.WriteLine();
        Console.WriteLine("4d. BY SPORT  (a retired sport still grades the DE-VIG, just not the strategy)");
        foreach (var g in graded.GroupBy(o => Sport(o.Ticker)).OrderByDescending(g => g.Count()))
            Split(g.Key, g);
        var sigBySport = graded.Where(o => o.IsSignal).GroupBy(o => Sport(o.Ticker)).ToList();
        if (sigBySport.Count > 0)
        {
            Console.WriteLine("   signals only:");
            foreach (var g in sigBySport.OrderByDescending(g => g.Count())) Split("  " + g.Key, g);
        }
        Console.WriteLine("   Capturability is per-sport; de-vig accuracy should NOT be. If one sport");
        Console.WriteLine("   calibrates far worse than another, that is the MODEL failing, not the venue.");


        // ── 4e. GUARD AUDIT: would the blocked candidates have PAID? ──────────────────────────────────
        // SECTION 4c CANNOT ANSWER THIS, and the reason is structural rather than a tuning problem.
        // Everything above runs on DEDUPED observations — one row per (ticker, side), preferring the first
        // SIGNAL and otherwise the first row chronologically. But ~90% of ticker+sides open with a
        // REJECTED_REST row, so that label wins the tiebreak and every guard decision that fired later on
        // the same ticker is discarded. Measured 2026-08-25: NOT_RISING held 13,529 telemetry rows and
        // reached 4c with ZERO; OUT_OF_BAND 10,105 rows reached it with 10. A guard blocking a thousand
        // candidates a day was being graded on a sample of one.
        //
        // So this section deliberately does NOT dedupe the same way. For each guard it takes the
        // (ticker, side) pairs where that guard fired and NO signal ever fired — if a signal fired we took
        // the trade, so it was never suppressed — and grades the first such row against settlement.
        //
        // THE TEST IS `realised - cost`, NOT `realised - predicted`. A suppressed candidate asks one
        // question: had we bought it at the recorded cost, would the payout have exceeded it? Break-even is
        // the COST, never 0.500 — the whole point of buying below fair value is that a 50% win rate at 46c
        // still pays. Two honest caveats: these are COUNTERFACTUAL fills at the logged REST cost (fair for a
        // taker, but never observed), and one ticker can trip several guards, so the rows overlap and the
        // n column does not sum.
        Console.WriteLine();
        Console.WriteLine("4e. GUARD AUDIT  (would what each guard BLOCKED have paid? break-even = cost)");
        var tradedKeys = all.Where(o => o.IsSignal)
                            .Select(o => (o.Ticker, o.Side)).ToHashSet();
        var blocked = all.Where(o => o.Won.HasValue
                                  && o.Decision.Length > 0
                                  && o.Decision != "REJECTED_REST" && o.Decision != "SIGNAL"
                                  && !retired.Contains(Sport(o.Ticker))
                                  && !tradedKeys.Contains((o.Ticker, o.Side)))
                         .GroupBy(o => (o.Ticker, o.Side, o.Decision))
                         .Select(g => g.OrderBy(o => o.At).First())      // first firing per ticker+side+guard
                         .GroupBy(o => o.Decision)
                         .OrderByDescending(g => g.Count())
                         .ToList();
        if (blocked.Count == 0)
            Console.WriteLine("   (nothing blocked has settled yet)");
        foreach (var g in blocked)
        {
            var l = g.ToList();
            int n = l.Count;
            double cost = l.Average(o => o.Cost);
            double real = l.Count(o => o.Won!.Value) / (double)n;
            var pl = l.Select(o => (o.Won!.Value ? 1.0 : 0.0) - o.Cost).ToList();
            double mean = pl.Average();
            double sd = n > 1 ? Math.Sqrt(pl.Sum(x => Math.Pow(x - mean, 2)) / (n - 1)) : 0;
            double se = n > 0 && sd > 0 ? sd / Math.Sqrt(n) : 0;
            double t = se > 0 ? mean / se : 0;
            // A guard only EARNS its keep at 2 sigma; anything less is a coin-flip dressed as a policy.
            string verdict = t >= 2 ? "<- EDGE THROWN AWAY, loosen it"
                           : t <= -2 ? "<- guard was RIGHT"
                           : "inconclusive";
            Console.WriteLine($"   {g.Key.ToLowerInvariant(),-20} n={n,4}  cost {cost:0.000}  realised {real:0.000}"
                            + $"  edge/ctr {mean:+0.0000;-0.0000}  t={t:+0.00;-0.00}  {verdict}");
        }
        Console.WriteLine("   A guard that blocks PROFITABLE candidates is costing money AND slowing the");
        Console.WriteLine("   verdict, because every suppressed trade is a settled sample we never collect.");

        // ── 4f. TAKEABLE OR NOT ───────────────────────────────────────────────────────────────────────
        // A signal is worth only what can be BOUGHT of it. If the depth that sits at our limit is there because the
        // game is turning against us (and the ask jumps past us when it turns our way), the edge lives in what
        // nobody could buy - adverse selection - and every line that pools the two hides it. The radar's ADVERSE
        // SEL asks this of tennis FILLS; a shadow sport has no fills, so this asks it of SIGNALS, per sport.
        // Added 2026-10-22, when a per-EPISODE first-row cut made shadow basketball look exactly like that (13 vs
        // 16.2 expected buyable, 26 vs 19.7 not). Graded the way the live path buys - once per side, at the first
        // signal the book would fill - the same data read 15 vs 14.2 deep and 5 vs 3.5 never-buyable: no such
        // split. The per-episode cut misfiled sides that became buyable on a later signal. Keep using this one.
        Console.WriteLine();
        int takeCtr = (int)Env("EV_TAKEABLE_CTR", 15);
        Console.WriteLine($"4f. TAKEABLE OR NOT  (settled signals by depth at our limit; deep = >= {takeCtr} contracts, "
                        + "about one order)");
        var sides = TakeableSides(all.Where(o => !retired.Contains(Sport(o.Ticker))), takeCtr);
        if (sides.Count == 0)
            Console.WriteLine("   (no settled signal carries a depth reading yet)");
        void Row4f(string sport, string label, List<Obs> l, bool quoted = false)
        {
            int n = l.Count, wins = l.Count(o => o.Won!.Value);
            double exp = l.Sum(o => o.PUsed), sdW = Math.Sqrt(l.Sum(o => o.PUsed * (1 - o.PUsed)));
            var pl = l.Select(o => (o.Won!.Value ? 1.0 : 0.0) - o.Cost).ToList();
            double mean = pl.Average();
            double sd = n > 1 ? Math.Sqrt(pl.Sum(x => Math.Pow(x - mean, 2)) / (n - 1)) : 0;
            Console.WriteLine($"   {sport,-11} {label,-27} n={n,4}  won {wins,4} vs {exp,6:0.0} expected "
                            + $"({(sdW > 0 ? (wins - exp) / sdW : 0):+0.0;-0.0} SD)  edge/ctr {mean:+0.0000;-0.0000}  "
                            + $"t={(sd > 0 ? mean / (sd / Math.Sqrt(n)) : 0):+0.00;-0.00}"
                            + (quoted ? $"   (bought at {100 * l.Average(o => o.Ev):+0.00;-0.00}c)" : ""));
        }
        double band4f = GapBandCents;
        foreach (var sport in sides.GroupBy(x => Sport(x.O.Ticker)).OrderByDescending(g => g.Count()))
            foreach (var (cls, label) in new[] { ("deep", $"deep (>= {takeCtr} at our limit)"),
                                                 ("thin", $"thin (1-{takeCtr - 1})"),
                                                 ("none", "none (ask above our limit)") })
            {
                var l = sport.Where(x => x.Cls == cls).Select(x => x.O).ToList();
                if (l.Count == 0) continue;
                Row4f(sport.Key, label, l);
                if (cls != "deep") continue;
                // DEEP BY GAP BAND (see GapBandCents), at the signal each side is graded on. "won vs expected" is
                // the curse on its own - a band that settles under its P_true was bought on a price too high -
                // and "bought at" shows how much edge that band had to lose.
                foreach (var (core, bl) in new[] { (true, $"  deep, gap <{band4f:0}c"), (false, $"  deep, gap >={band4f:0}c") })
                {
                    var lb = l.Where(o => CoreGap(100 * o.Ev) == core).ToList();
                    if (lb.Count > 0) Row4f(sport.Key, bl, lb, quoted: true);
                }
            }
        Console.WriteLine("   DEEP is the strategy: it is what an order would have filled. DEEP under expectation while NONE");
        Console.WriteLine("   is over it is adverse selection - the edge sits in what nobody could buy. Read it per sport.");


        // ── 6. WHEN WILL WE KNOW? ─────────────────────────────────────────────────────────────────────
        // THE TWO QUESTIONS ARE ONE QUESTION. Per-contract P/L is (realised - predicted) + quoted EV, so
        // the calibration diff and the money question are the same number shifted by a constant. They
        // therefore resolve at the SAME sample size — there is no separate, later P/L milestone to wait
        // for. What makes P/L *look* slower is that it is usually quoted in dollars, where Kelly sizing
        // adds variance that carries no information about whether the edge is real.
        //
        // BREAK-EVEN IS THE COST, NEVER 0.500. A signal may under-realise its predicted probability by its
        // entire EV and still pay, because the price was below fair value to begin with. So the threshold
        // the diff must clear is -EV, not zero.
        void WhenWillWeKnow(List<Obs> sgAll)
        {
            Console.WriteLine();
            Console.WriteLine("6. WHEN WILL WE KNOW?  (what has to be true, and how much more data it needs)");
            Project(sgAll);
            // THE SAME PROJECTION ON THE FILLABLE HALF. Section 5 established that signals split into two
            // populations: Kalshi lagged (depth at our limit, +4.7c/contract realised) and Kalshi already
            // repriced (no depth, graded at a price that was gone, ~minus the fee). The pooled projection
            // above blends them, so its edge estimate and its "how long" both describe a strategy nobody
            // is running. This block is the verdict clock for the one that is. Smaller n, so a later date
            // by count - but a cleaner edge, so possibly an earlier one by time.
            var fillable = sgAll.Where(o => !double.IsNaN(o.WsDepth) && o.WsDepth > 0).ToList();
            Console.WriteLine();
            Console.WriteLine($"   -- FILLABLE ONLY ({fillable.Count} of {sgAll.Count} markets had depth at our limit on some signal; "
                            + "graded at the first such) - the same test on what the strategy can actually trade --");
            Project(fillable, fillableOnly: true);
        }

        void Project(List<Obs> sg, bool fillableOnly = false)
        {
            if (sg.Count < 2) { Console.WriteLine("   (not enough settled signals yet)"); return; }
            // ESTIMATE FROM SINGLE-SIDED MARKETS ONLY, and quote the target in the same unit.
            // The first cut computed the required n from ALL signal rows using binomial variance, which
            // assumes independent draws — but a market that signalled on BOTH sides is forced to exactly
            // one win, so those rows are perfectly anti-correlated, not independent. Including them
            // understates the variance, understates the n required, and leaves the headline target counted
            // in ROWS while the progress line underneath counts MARKETS. Two different units, one of them
            // wrong. Everything below is therefore computed on single-sided markets alone.
            var byMkt = sg.GroupBy(o => o.Ticker, StringComparer.Ordinal).ToList();
            var one   = byMkt.Where(g => g.Count() == 1).Select(g => g.First()).ToList();
            int twoSidedMkts = byMkt.Count - one.Count;
            if (one.Count < 2)
            {
                Console.WriteLine($"   only {one.Count} single-sided market(s) so far — nothing to project from yet.");
                return;
            }
            var sgU = one;
            int n = sgU.Count;
            double pred = sgU.Average(o => o.PProp);
            double cost = sgU.Average(o => o.Cost);
            double real = sgU.Count(o => o.Won!.Value) / (double)n;
            double ev   = pred - cost;                       // quoted edge per contract
            double diff = real - pred;                       // calibration miss
            double se   = Math.Sqrt(Math.Max(real * (1 - real), 1e-6) / n);
            double edge = diff + ev;                         // = realised - cost = P/L per contract
            double sig  = se > 0 ? edge / se : 0;
            // n for the 2-sigma verdict: n > 4*var / edge^2. Quoted twice, because this figure scales as
            // 1/edge^2 and the edge estimate is itself noisy — the optimistic and conservative cases differ
            // by several times, and reporting only the first would badly understate the wait.
            double var0 = Math.Max(real * (1 - real), 1e-6);
            double nOpt = edge > 0 ? 4 * var0 / (edge * edge) : double.NaN;
            double nCon = ev   > 0 ? 4 * var0 / (ev * ev)     : double.NaN;
            Console.WriteLine($"   A. CALIBRATION DIFF  (realised - predicted, single-sided live-sport markets)");
            Console.WriteLine($"      break-even   diff > {-ev:+0.0000;-0.0000}   (may under-realise by the whole EV and still pay)");
            Console.WriteLine($"      now          n={n}  diff {diff:+0.0000;-0.0000} +/- {se:0.0000}"
                            + $"   -> {sig:+0.00;-0.00} sigma above break-even");
            Console.WriteLine($"   B. PER-CONTRACT P/L  (realised - cost; identical test, shifted by EV)");
            Console.WriteLine($"      break-even   > 0");
            Console.WriteLine($"      now          {edge:+0.0000;-0.0000} per contract"
                            + $"   = {(cost > 0 ? 100 * edge / cost : 0):+0.0;-0.0}% ROI on a {cost:0.000} mean cost");
            // THE PROJECTION, AFTER THE WALK. B above prices every contract at the screened ask; a real
            // order pays more (MeasuredWalk). Applied only to the FILLABLE block, because that is the set
            // the live path actually buys - on the all-signals block the number would be a haircut on
            // trades that were never placeable anyway.
            double edgeWalk = double.NaN;
            if (fillableOnly && MeasuredWalk(Directory.GetCurrentDirectory(), livePrefix) is { } wk
                && !double.IsNaN(wk.PerContract) && wk.Contracts > 0)
            {
                double edgeW = edge + wk.PerContract;
                edgeWalk = edgeW;
                double nW = edgeW > 0 ? 4 * var0 / (edgeW * edgeW) : double.NaN;
                Console.WriteLine($"   B2. AFTER THE MEASURED WALK  (live orders paid {100 * wk.PerContract:+0.00;-0.00}c/contract over the screened ask, n={wk.Contracts:0})");
                Console.WriteLine($"      now          {edgeW:+0.0000;-0.0000} per contract"
                                + $"   = {(cost > 0 ? 100 * edgeW / cost : 0):+0.0;-0.0}% ROI"
                                + (double.IsFinite(nW) ? $"   verdict at n ~= {nW:0}" : "   (no edge left after the walk)"));
            }
            Console.WriteLine($"   VERDICT ARRIVES AT (2 sigma):");
            if (double.IsFinite(nOpt))
                Console.WriteLine($"      n ~= {nOpt,6:0}   if the CURRENT edge estimate ({edge:+0.0000;-0.0000}) is the true one");
            if (double.IsFinite(nCon))
                Console.WriteLine($"      n ~= {nCon,6:0}   if the true edge is only the quoted EV ({ev:+0.0000;-0.0000}), i.e. diff = 0");
            // ── C. ALWAYS-VALID BOUND ────────────────────────────────────────────────────────────────
            // A FIXED-n TEST IS ONLY VALID IF YOU LOOK ONCE, AT AN n YOU COMMITTED TO IN ADVANCE.
            // Re-running --resolve every day and stopping the moment it looks good is exactly the optional-
            // stopping error: given enough peeks, a coin will eventually clear 2 sigma. So the fixed-n
            // targets above are the honest answer to "how long", but they are NOT licence to watch the
            // number weekly and call it the day it crosses.
            //
            // Robbins' normal-mixture confidence sequence removes that problem: the bound below holds
            // SIMULTANEOUSLY for every n, so it may be checked after every single settlement and acted on
            // the moment it clears zero. X = won - cost lies in an interval of width 1, so Hoeffding's
            // lemma gives sub-Gaussian sigma = 1/2. `rho` tunes where the boundary is tightest; it is set
            // to the conservative target so the bound is sharpest in the region where a verdict is
            // plausible.
            //
            // IT IS WIDER THAN THE FIXED-n INTERVAL AT THE SAME n, ALWAYS — that width is the price of
            // looking whenever you like, and it is why this crosses later than the fixed-n date when the
            // edge is exactly as estimated. It pays off in the other branch: if the true edge is BIGGER
            // than estimated, this clears zero early and the run can stop honestly, years before a
            // pre-committed n would have allowed.
            double Radius(double m, double rho, double alpha = 0.05, double sigma = 0.5)
            {
                if (m < 1) return double.PositiveInfinity;
                double a = m * rho + 1.0;
                return Math.Sqrt(2.0 * sigma * sigma * a / (m * m * rho) * Math.Log(Math.Sqrt(a) / alpha));
            }
            double rhoTune = double.IsFinite(nCon) && nCon > 1 ? 1.0 / nCon : 1.0 / 1000.0;
            double rad = Radius(n, rhoTune);
            double lower = edge - rad;
            Console.WriteLine("   C. ALWAYS-VALID BOUND  (safe to re-check after EVERY settlement)");
            Console.WriteLine($"      now          95% lower bound on the edge = {lower:+0.0000;-0.0000}"
                            + (lower > 0 ? "   *** CLEARS ZERO - verdict reached ***" : "   (needs > 0)"));
            long cross = 0;
            for (long m = n; m <= 200000; m = m < 2000 ? m + 10 : m + 250)
                if (edge - Radius(m, rhoTune) > 0) { cross = m; break; }
            Console.WriteLine(cross > 0
                ? $"      crosses zero at n ~= {cross}  IF the current edge ({edge:+0.0000;-0.0000}) is the true one"
                : "      does not cross within 200k at the current edge estimate");
            // THE SAME CROSSING AFTER THE WALK (fillable block only): the edge the bot actually pays. This is
            // the target the radar's SETTLEMENT line counts toward (2026-10-08), printed here so the two agree.
            long crossW = 0;
            if (fillableOnly && double.IsFinite(edgeWalk))
            {
                if (edgeWalk > 0)
                    for (long m = n; m <= 200000; m = m < 2000 ? m + 10 : m + 250)
                        if (edgeWalk - Radius(m, rhoTune) > 0) { crossW = m; break; }
                Console.WriteLine(crossW > 0
                    ? $"      after the walk ({edgeWalk:+0.0000;-0.0000}) it crosses at n ~= {crossW}  <- the radar's SETTLEMENT line counts toward this"
                    : $"      after the walk ({edgeWalk:+0.0000;-0.0000}) it does not cross within 200k");
            }
            Console.WriteLine("      Wider than the fixed-n interval by design: that width is what buys the right");
            Console.WriteLine("      to look every day. Watch THIS one week to week, not A or B.");

            // PROGRESS TRACKS THE ALWAYS-VALID TARGET, not the optimistic fixed-n one. Section C is the
            // number that actually licenses a decision under the daily re-checking this report gets, so
            // measuring progress against A's target would advertise a milestone that cannot be acted on.
            double target = cross > 0 ? cross : nOpt;
            double pct = double.IsFinite(target) && target > 0 ? 100.0 * n / target : 0;
            Console.WriteLine($"   PROGRESS: {n} of ~{(double.IsFinite(target) ? target : 0),0:0} single-sided market(s)"
                            + (pct > 0 ? $"  ({pct:0.#}%)" : "")
                            + "  [against the always-valid target]");
            Console.WriteLine($"      {sg.Count} signal row(s) span {byMkt.Count} market(s); {twoSidedMkts} signalled on BOTH");
            Console.WriteLine( "      sides and are EXCLUDED above — a both-sides market is forced to exactly one win,");
            Console.WriteLine( "      so it is deterministic and says nothing about edge.");

            // FOR THE RADAR (2026-10-08): the fillable test is the one tripwire that otherwise lives only down
            // here. Progress is measured against the AFTER-WALK verdict - the price the bot actually pays -
            // falling back to the at-ask edge only when no live walk has been measured yet.
            if (fillableOnly)
            {
                bool walked = double.IsFinite(edgeWalk);
                _fillableVerdict = new FillableVerdict(n, walked ? edgeWalk : edge, walked, se, rad, walked ? crossW : cross);
            }
        }

        // ── 5. Signals — colour only ──────────────────────────────────────────────────────────────────
        var sigs = graded.Where(o => o.IsSignal).ToList();
        // RETIRED SPORTS ARE EXCLUDED FROM THE P&L LIST, and ONLY from here.
        //
        // Soccer is closed for this strategy on evidence (44,246 rows, zero oracle-led moves; goal
        // suspensions mean we are structurally last), so its nine signals - all taken BEFORE the price band,
        // de-vig agreement and kinetic filter existed - describe a configuration that no longer runs.
        // Listing them beside live tennis rows makes the section harder to read and its total misleading.
        //
        // They are NOT dropped from the DATA and NOT from any other section. Sections 2/3 calibrate the
        // ORACLE, which is sport-agnostic, and soccer supplies most of the settled volume there (520 of 661
        // on 2026-08-24) - deleting it would leave the de-vig validated by a handful of observations. The
        // excluded rows are summarised in one line below, so the record is filtered rather than quietly
        // shortened. Set EV_REPORT_RETIRED_SPORTS= (empty) to restore them.
        var droppedSigs = sigs.Where(o => retired.Contains(Sport(o.Ticker))).ToList();
        if (droppedSigs.Count > 0) sigs = sigs.Where(o => !retired.Contains(Sport(o.Ticker))).ToList();
        Console.WriteLine($"\n5. SIGNALS ONLY — {sigs.Count} settled  (colour, NOT evidence: see the header)");
        if (droppedSigs.Count > 0)
        {
            double dq = droppedSigs.Sum(o => o.Ev * Math.Max(1, o.Contracts));
            double dr = droppedSigs.Sum(o => ((o.Won!.Value ? 1.0 : 0.0) - o.Cost) * Math.Max(1, o.Contracts));
            Console.WriteLine($"   (excluding {droppedSigs.Count} settled signal(s) from retired sport(s) "
                            + $"[{string.Join(",", retired)}]: {droppedSigs.Count(o => o.Won!.Value)} won, "
                            + $"quoted ${dq:0.00}, realised ${dr:+0.00;-0.00} - still graded in sections 2-4d)");
        }
        if (sigs.Count == 0) { Console.WriteLine("   none settled yet."); WhenWillWeKnow(sigOnly); return; }
        double quoted = sigs.Sum(o => o.Ev * Math.Max(1, o.Contracts));
        double realis = sigs.Sum(o => ((o.Won!.Value ? 1.0 : 0.0) - o.Cost) * Math.Max(1, o.Contracts));
        int won = sigs.Count(o => o.Won!.Value);
        Console.WriteLine($"   won {won}/{sigs.Count}   quoted EV ${quoted:0.00}   realised ${realis:+0.00;-0.00}");

        // THE SAME LINE, FILLABLE SIGNALS ONLY. The headline above grades every signal, but roughly half
        // of them were never buyable: WsDepthToLimit = -1 means the WS ask sat ABOVE our limit, i.e. nobody
        // was offering at the price we valued. Measured 2026-09-08 on the live path: 0 of 94 such attempts
        // ever filled, against 51 of 51 where the ladder showed size. This line is what the strategy could
        // actually have traded.
        //
        // WHICH WAY IT CUTS WAS NOT WHAT SECTION 9 PREDICTED. Convergence finds the unbuyable half moves
        // toward fair value MORE reliably (95% vs 80.5% came-to-us at T+20), so the expectation was that
        // the headline is flattered by signals we can never hold. Measured 2026-09-12 at settlement, the
        // opposite: fillable 107/208, quoted $81, realised +$164; unbuyable 145/286, quoted $61, realised
        // -$7. Same win rate, all the money on the buyable side. Moving toward fair and settling in the
        // money are different questions, and on this sample the half we can trade is the better half.
        // Still colour (see the section header) — but colour in the direction one would want.
        //
        // > 0, not >= 0: a ladder that reached the limit and showed zero contracts there is not a book to
        // buy from either (15 of 1830 rows; immaterial, but the definition should say what it means).
        var withDepth = sigs.Where(o => !double.IsNaN(o.WsDepth) && o.WsDepth > 0).ToList();
        var noDepth   = sigs.Where(o => !double.IsNaN(o.WsDepth) && o.WsDepth <= 0).ToList();
        if (withDepth.Count > 0 || noDepth.Count > 0)
        {
            double qd = withDepth.Sum(o => o.Ev * Math.Max(1, o.Contracts));
            double rd = withDepth.Sum(o => ((o.Won!.Value ? 1.0 : 0.0) - o.Cost) * Math.Max(1, o.Contracts));
            double qn = noDepth.Sum(o => o.Ev * Math.Max(1, o.Contracts));
            double rn = noDepth.Sum(o => ((o.Won!.Value ? 1.0 : 0.0) - o.Cost) * Math.Max(1, o.Contracts));
            // WHAT THE SECOND LINE IS. Measured 2026-09-15 (n=385): on these rows the live WS ask was
            // already 2.2c ABOVE the REST snapshot the signal was valued on, and within 20s Kalshi had
            // closed all but 0.5c of the gap to Pinnacle - against 2.3c still open on fillable rows.
            // Pinnacle's own drift after the signal is identical in both groups, so it is not a worse
            // signal; it is the same signal with Kalshi repricing as fast as Pinnacle. No edge remains,
            // the REST price is history, and a no-edge trade graded at a stale price settles at minus the
            // fee: -1.72c/contract realised against a 1.75c fee. "Flat" is the expected result, not a loss.
            Console.WriteLine($"   FILLABLE (book showed depth on SOME signal; graded at the first such)   won {withDepth.Count(o => o.Won!.Value)}/{withDepth.Count}"
                            + $"   quoted EV ${qd:0.00}   realised ${rd:+0.00;-0.00}   <- this is the strategy");
            Console.WriteLine($"   NEVER FILLABLE (Kalshi already moved on every look; no edge)         won {noDepth.Count(o => o.Won!.Value)}/{noDepth.Count}"
                            + $"   quoted EV ${qn:0.00}   realised ${rn:+0.00;-0.00}"
                            + $"   <- graded at a price that was gone; expect ~minus the fee");
            int undated = sigs.Count - withDepth.Count - noDepth.Count;
            if (undated > 0)
                Console.WriteLine($"   ({undated} signal(s) predate the depth column and sit in neither line)");
        }
        int preGate = sigs.Count(o => o.WsVerified < 0);
        if (preGate > 0)
        {
            // Rows written before OracleWsVerified existed cannot be told apart from verified ones by the
            // Decision column alone, yet they were logged under a rule that no longer applies — a
            // screening-only quote could be labelled SIGNAL then and would be SIGNAL_UNVERIFIED now.
            // Counting them silently would grade a rule the bot has since abandoned.
            Console.ForegroundColor = ConsoleColor.DarkYellow;
            Console.WriteLine($"   NOTE: {preGate} of these predate the WS-verified gate (blank column) and "
                            + "were logged under the older, looser rule. Marked '?' below.");
            Console.ResetColor();
        }
        var sigsOrdered = sigs.OrderBy(o => o.At).ToList();
        var sigCut = ListCutoff(sigsOrdered.Count > 0 ? sigsOrdered[^1].At : DateTime.MinValue);
        var sigShown = sigsOrdered.Where(o => o.At >= sigCut).ToList();
        if (sigShown.Count < sigsOrdered.Count)
            Console.WriteLine($"   (listing the last {ListHours:0}h: {sigShown.Count} of {sigsOrdered.Count} settled signal(s); "
                            + "every number above counts all of them. EV_REPORT_LIST_HOURS=0 to list them all.)");
        foreach (var o in sigShown)
            Console.WriteLine($"     {o.At:MM-dd HH:mm}  {o.Ticker,-42} {o.Side,-3} "
                            + $"ask {o.RestAsk:0.00}  ev {o.Ev * 100:+0.0;-0.0}c  x{o.Contracts,-3} "
                            + $"{(o.WsVerified < 0 ? "?" : o.WsVerified == 1 ? "wv" : "  ")} "
                            + $"→ {(o.Won!.Value ? "WON " : "lost")} "
                            + $"{((o.Won!.Value ? 1.0 : 0.0) - o.Cost) * Math.Max(1, o.Contracts),+7:+0.00;-0.00}");
        Console.WriteLine($"\n   With {sigs.Count} settled signal(s), this line is noise. It becomes evidence in");
        Console.WriteLine( "   the hundreds; section 3 gets there far sooner.");
        WhenWillWeKnow(sigOnly);
        LivePathReport(Directory.GetCurrentDirectory(), settled, livePrefix, shardCash, shardIdx);
        // DEDUPED, not `all`: the cooldown logs the same live opportunity every 15s, and counting one
        // market six times would shrink every error bar here by more than a factor of two.
        DepthToxicity(Directory.GetCurrentDirectory(), settled, livePrefix, obs, followPrefix);
        StakeScaling(sigOnly, Directory.GetCurrentDirectory());
        ConvergenceReport(Directory.GetCurrentDirectory(), followPrefix, livePrefix, all);
        // Only the live (tennis) pipeline writes the recheck-cooldown skip log. A shadow or derivative report read
        // that same EvCooldownSkip_*.csv and printed tennis's skips as its own, graded against ITS follow-ups.
        if (followPrefix == "EvFollowUp")
            CooldownShadow(Directory.GetCurrentDirectory(), followPrefix, settled, all);
        else
        {
            Console.WriteLine();
            Console.WriteLine("10. COOLDOWN SHADOW  - not recorded for this pipeline (only the live tennis pipeline logs cooldown skips)");
        }
        // The machine is shared by every pipeline, so its resources print once, in the live (tennis) report.
        // A SIDE SECTION MUST NEVER COST THE RADAR. On 2026-10-26 an overflow in 10b threw out of this method, the
        // radar below never printed, and the block-end post went to Discord as "not enough settled fills".
        if (followPrefix == "EvFollowUp")
        {
            try { ResourceMonitor.Report(Directory.GetCurrentDirectory(), all); }
            catch (Exception ex)
            {
                Console.WriteLine();
                Console.WriteLine($"10b. RESOURCES  - could not be computed ({ex.GetType().Name}: {ex.Message}); "
                                + "the radar below is unaffected");
            }
        }
        // A shadow pipeline has no fills, so the radar below prints nothing for it - this is its ORACLE DRIFT line.
        if (followPrefix.Contains("Shadow", StringComparison.Ordinal))
        {
            try { SignalDrift(Directory.GetCurrentDirectory(), followPrefix, settled); }
            catch (Exception ex)
            {
                Console.WriteLine();
                Console.WriteLine($"11. ORACLE DRIFT ON SIGNALS  - could not be computed ({ex.GetType().Name}: {ex.Message})");
            }
        }
        // THE RADAR IS LAST, ALWAYS. It is the health check; anything printed after it would be the
        // thing the eye lands on instead. New sections go ABOVE this line.
        RollingRadar(Directory.GetCurrentDirectory(), followPrefix, livePrefix, settled);
    }

    /// <summary>
    /// Section 11 for the SHADOW pipeline: the radar's ORACLE DRIFT / CUSHION line, which needs fills, computed on
    /// SIGNALS instead - per sport, pooled and per gap band (see <see cref="GapBandCents"/>). The population is the
    /// radar's own drift population: first SIGNAL per ticker+side, its T+300 reading taken by the signal path's
    /// rules (open and fresh); a refused reading leaves the side out rather than swapping in a later signal. What
    /// differs is "bought": the tennis radar takes it from real fills, here nothing was bought, so it is each
    /// signal's quoted edge at the REST ask - no walk - and the cushion is paired per signal (bought + drift).
    ///
    /// <para><b>The settled check under it.</b> The cushion stands in for settlement only if Pinnacle's T+300 price
    /// is itself fair. Once a side settles, realised = bought + drift + (won - P_true at T+300) holds exactly, so
    /// the last term tests that directly: ~0 means the cushion is the edge, clearly above 0 means the give-back
    /// was not real and settlement is the number to trust. It is noisy (~4c per contract at n=150) - read its t.
    /// Asked for 2026-11-09, when basketball's report showed a dollar profit beside a cushion of ~0.</para>
    /// </summary>
    private static void SignalDrift(string dir, string followPrefix, IReadOnlyDictionary<string, SettlementRecord> settled)
    {
        var first = new Dictionary<string, FollowRow>(StringComparer.Ordinal);
        foreach (var r in ReportCache.LoadFollowUps(dir, followPrefix))
        {
            if (r.Decision != "SIGNAL" || double.IsNaN(r.AgeSec) || Math.Abs(r.AgeSec - 300) > 30) continue;
            if (!double.IsFinite(r.EntryPTrue) || r.EntryAt == DateTime.MinValue) continue;
            string key = r.Ticker + "|" + r.Side;
            if (first.TryGetValue(key, out var have) && have.EntryAt <= r.EntryAt) continue;
            first[key] = r;
        }
        var clean = first.Values.Where(r => r.PinState == "open" && double.IsFinite(r.NowPTrue)
                                            && double.IsFinite(r.EntryEvCents)).ToList();
        Console.WriteLine();
        Console.WriteLine("11. ORACLE DRIFT ON SIGNALS  (the radar's winner's-curse line, for a pipeline with no fills)");
        if (clean.Count == 0)
        {
            Console.WriteLine("   no first signal has a clean T+300 Pinnacle reading yet");
            return;
        }
        Console.WriteLine($"   first SIGNAL per side; drift = Pinnacle's own move by T+300 ({first.Count - clean.Count} side(s) left out: "
                        + "reading refused or older than the clean rule).");
        Console.WriteLine("   bought = the quoted edge at the REST ask (nothing was bought, so no walk); cushion = bought + drift, per signal.");

        static (int N, double M, double Se) MeanSe(List<double> v)
        {
            if (v.Count < 2) return (v.Count, v.Count == 1 ? v[0] : double.NaN, double.NaN);
            double m = v.Average();
            return (v.Count, m, Math.Sqrt(v.Sum(x => (x - m) * (x - m)) / (v.Count - 1)) / Math.Sqrt(v.Count));
        }
        static string Pm(double se) => double.IsNaN(se) ? " n/a" : se.ToString("0.00", CultureInfo.InvariantCulture);
        double band = GapBandCents;
        foreach (var sp in clean.GroupBy(r => Sport(r.Ticker)).OrderByDescending(g => g.Count()))
            foreach (var (lab, keep) in new (string, Func<FollowRow, bool>)[]
                     {
                         ("all", _ => true),
                         ($"gap <{band:0}c", r => CoreGap(r.EntryEvCents) == true),
                         ($"gap >={band:0}c", r => CoreGap(r.EntryEvCents) == false),
                     })
            {
                var l = sp.Where(keep).ToList();
                if (l.Count == 0) continue;
                var (n, dm, ds) = MeanSe(l.Select(r => (r.NowPTrue - r.EntryPTrue) * 100).ToList());
                var (_, cm, cs) = MeanSe(l.Select(r => r.EntryEvCents + (r.NowPTrue - r.EntryPTrue) * 100).ToList());
                double t = cs > 0 ? cm / cs : 0;
                // the radar's colours: red = cushion negative at 2 sigma, yellow = negative at all
                Console.ForegroundColor = cs > 0 && cm + 2 * cs < 0 ? ConsoleColor.Red
                                        : cm < 0 ? ConsoleColor.Yellow : ConsoleColor.Green;
                Console.WriteLine($"   {(lab == "all" ? sp.Key : ""),-11} {lab,-9} n={n,4}  drift {dm:+0.00;-0.00}c +/-{Pm(ds)}   "
                                + $"bought {l.Average(r => r.EntryEvCents):+0.00;-0.00}c   cushion {cm:+0.00;-0.00}c +/-{Pm(cs)} (t={t:+0.0;-0.0})"
                                + (lab == "all" ? $"   since {l.Min(r => r.EntryAt):MM-dd}" : ""));
                Console.ResetColor();
            }
        Console.WriteLine("   Read it like the radar's line: a cushion below zero means the winner's curse eats the whole edge");
        Console.WriteLine("   we would have bought. The gap bands keep a few wide gaps from masking the core band.");

        // the same sides once settled: does the outcome side with Pinnacle's price at entry, or 5 minutes later?
        Console.WriteLine("   DOES THE OUTCOME SIDE WITH THE 5-MINUTE PRICE?  (the same sides once settled, cents per contract)");
        foreach (var sp in clean.GroupBy(r => Sport(r.Ticker)).OrderByDescending(g => g.Count()))
        {
            var s = sp.Select(r => (R: r, Won: settled.TryGetValue(r.Ticker, out var rec) ? rec.WonFor(r.Side) : null))
                      .Where(x => x.Won.HasValue)
                      .Select(x => (x.R, W: x.Won!.Value ? 1.0 : 0.0)).ToList();
            if (s.Count < 2) continue;
            var (n, am, asd) = MeanSe(s.Select(x => (x.W - x.R.NowPTrue) * 100).ToList());
            var (_, rm, rsd) = MeanSe(s.Select(x => (x.W - x.R.EntryPTrue) * 100 + x.R.EntryEvCents).ToList());
            double t = asd > 0 ? am / asd : 0;
            // yellow only when the 5-minute price is off at 2 sigma, either way - that is when the cushion misleads
            if (Math.Abs(t) >= 2) Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"   {sp.Key,-11} n={n,4}  realised {rm:+0.00;-0.00}c +/-{Pm(rsd)} = bought {s.Average(x => x.R.EntryEvCents):+0.00;-0.00} "
                            + $"+ drift {s.Average(x => (x.R.NowPTrue - x.R.EntryPTrue) * 100):+0.00;-0.00} "
                            + $"+ outcome vs Pinnacle at T+300 {am:+0.00;-0.00}c +/-{Pm(asd)} (t={t:+0.0;-0.0})");
            Console.ResetColor();
        }
        Console.WriteLine("   The last term is ~0 when the 5-minute price was fair, so the cushion is the edge. Clearly above 0: the");
        Console.WriteLine("   give-back was not real and settlement is the number to trust. Clearly below: even the 5-minute price was high.");
    }

    /// <summary>
    /// 8. What the micro stake costs in rounded-up fees, and what a larger one would have returned.
    ///
    /// <para><b>The gap this measures.</b> <see cref="EvMath.Ev"/> prices the MARGINAL fee
    /// (<c>rate*p*(1-p)</c>, no count), but Kalshi charges <see cref="EvMath.OrderFee"/> — the whole order
    /// rounded UP to the cent. Three contracts at 50c pay $0.06 where the EV assumed $0.0525. That 0.25c per
    /// contract is a quarter of a 1c edge, it is pure loss, and no telemetry column has ever carried it.
    /// It shrinks as the order grows, which is precisely why the micro stake is the worst case.</para>
    ///
    /// <para><b>Why this projection is exact and not a guess.</b> The fee is a deterministic function of
    /// price and count, so "what would we have paid at $50 a side" is computed, not estimated. The ONE thing
    /// it cannot know is whether the book would have filled the larger size — that is the question M1 is
    /// running to answer, and until it does, every row below the current stake is an upper bound.</para>
    /// </summary>
    private static void StakeScaling(List<Obs> sigs, string dir)
    {
        // Single-sided markets only, for the same reason section 6 uses them: a both-sides market is forced
        // to exactly one win and carries no information about edge, so including it would quietly average
        // a deterministic row into a P/L estimate.
        var one = sigs.GroupBy(o => o.Ticker, StringComparer.Ordinal)
                      .Where(g => g.Count() == 1).Select(g => g.First())
                      .Where(o => o.Won.HasValue && o.RestAsk > 0 && o.RestAsk < 1).ToList();
        Console.WriteLine();
        Console.WriteLine("8. STAKE SCALING  (what the rounded-up fee costs, and what a bigger stake returns)");
        if (one.Count < 2) { Console.WriteLine("   (not enough settled single-sided signals yet)"); return; }

        Console.WriteLine($"   Kalshi rounds the fee UP to the cent on the WHOLE order; EV prices the marginal");
        Console.WriteLine($"   fee. The difference is pure loss and it shrinks as the order grows. {one.Count} signal(s).");
        Console.WriteLine();
        Console.WriteLine("   stake/side   mean x   fee paid   fee priced   drag/ctr   net edge/ctr   if unrounded   per $100");
        double[] ladder = { 5, 10, 25, 50, 100, 250 };
        foreach (double stake in ladder)
        {
            double charged = 0, priced = 0, netPl = 0, rawPl = 0, staked = 0; long ctrs = 0; int tradable = 0;
            foreach (var o in one)
            {
                int count = (int)Math.Floor(stake / o.RestAsk);
                if (count < 1) continue;                      // the stake cannot buy one contract here
                tradable++; ctrs += count; staked += count * o.RestAsk;
                double fc = EvMath.OrderFee(o.RestAsk, count);
                double fa = EvMath.FeePerContract(o.RestAsk) * count;
                charged += fc; priced += fa;
                // o.Cost already nets the MARGINAL fee, so only the rounding EXCESS is added back here.
                double pl = count * ((o.Won!.Value ? 1.0 : 0.0) - o.Cost);
                rawPl += pl;                                  // what EV assumed it would return
                netPl += pl - (fc - fa);                       // what the venue's rounding actually leaves
            }
            if (tradable == 0 || ctrs == 0) continue;
            double dragC = (charged - priced) / ctrs * 100.0;
            Console.WriteLine($"   ${stake,-10:0}  {(double)ctrs / tradable,6:0.0}   ${charged,7:0.00}   ${priced,8:0.00}"
                            + $"   {dragC,7:0.000}c   {netPl / ctrs,+10:+0.0000;-0.0000}"
                            + $"   {rawPl / ctrs,+10:+0.0000;-0.0000}"
                            + $"   {(staked > 0 ? 100 * netPl / staked : 0),+8:+0.00;-0.00}");
        }
        Console.WriteLine();
        Console.WriteLine("   'if unrounded' is the SAME row without the ceiling — so the pair is apples to");
        Console.WriteLine("   apples and the gap between them is exactly what rounding costs. It is the only");
        Console.WriteLine("   honest read of the fee: everything else in the row moves with the stake too.");
        Console.WriteLine();
        // WHY THIS DOES NOT MATCH SECTION 6, stated rather than left as a puzzle. Section 6 weights every
        // market EQUALLY (one settled market, one vote) because it is answering "is the edge real?" — a
        // question about calibration, where a cheap market and a dear one are one observation each. This
        // table weights by CONTRACTS, because it is answering "what would we have earned?" — and a $5 stake
        // buys 25 contracts at 20c against 6 at 80c. The two differ whenever results correlate with price,
        // which at n=101 is as likely to be noise as signal.
        Console.WriteLine("   NOT COMPARABLE WITH SECTION 6, and the difference is not an error: section 6");
        Console.WriteLine("   weights each market equally (is the edge real?), this weights by contracts");
        Console.WriteLine("   (what would it have earned?). A $5 stake buys 25 contracts at 20c but 6 at 80c,");
        Console.WriteLine("   so the two agree only if results are independent of price. At n=101 the gap");
        Console.WriteLine("   between them is as likely to be noise as a real skew toward cheap signals.");
        Console.WriteLine();
        Console.WriteLine("   Every row above the current stake assumes the book would have filled the larger");
        Console.WriteLine("   size — exactly what M1 is measuring. Upper bounds until section 7 says otherwise.");

        // ── What we ACTUALLY paid, once live rows exist ────────────────────────────────────────────────
        var files = Directory.GetFiles(dir, "EvLive_*.csv");
        if (files.Length == 0) return;
        double obsCharged = 0, obsPriced = 0, obsVenue = 0, obsChargedMatched = 0;
        long obsCtrs = 0, obsCtrsMatched = 0;
        int fills = 0, feeSkips = 0, venueRows = 0;
        foreach (var f in files)
            foreach (var r in Csv.Read(f))
            {
                if (!InScope(Csv.Str(r, "Ticker"))) continue;
                if (Csv.Str(r, "Status") == "fee-rounding-negative") { feeSkips++; continue; }
                double fill = Csv.Num(r, "FillCount");
                if (fill <= 0) continue;
                fills++; obsCtrs += (long)fill;
                obsCharged += Csv.Num(r, "FeeChargedUsd");
                obsPriced  += Csv.Num(r, "FeeAssumedUsd");
                // COMPARE LIKE WITH LIKE. The venue total was summed over rows that CARRY FeeVenueUsd while
                // the model total covered every fill, so rows predating that column made the model look
                // permanently too expensive: 40 fills of model against 38 of venue read as +0.086c/contract
                // of "error" that was really two missing rows. Keep a parallel model total over exactly the
                // rows the venue figure covers.
                double v = Csv.Num(r, "FeeVenueUsd");
                if (v > 0)
                {
                    obsVenue += v;
                    obsChargedMatched += Csv.Num(r, "FeeChargedUsd");
                    obsCtrsMatched += (long)fill;
                    venueRows++;
                }
            }
        if (obsCtrs > 0)
        {
            Console.WriteLine();
            // MODEL vs MODEL is not a check. FeeCharged and FeeAssumed are both OUR arithmetic, so their
            // agreement proves only that we are self-consistent — an earlier cut of this line announced
            // "0.000c of real, unmodelled drag" while its own total was $0.06 too high. The only honest
            // comparison is against what the venue actually took, which FeeVenueUsd now records.
            Console.WriteLine($"   OBSERVED on {fills} fill(s), {obsCtrs} contract(s): our ceiling model "
                            + $"${obsCharged:0.0000} vs our marginal model ${obsPriced:0.0000} "
                            + $"({(obsCharged - obsPriced) / obsCtrs * 100.0:0.000}c/contract of rounding)");
            if (venueRows > 0 && obsCtrsMatched > 0)
                Console.WriteLine($"   VENUE CHARGED ${obsVenue:0.0000} on {venueRows} fill(s) / {obsCtrsMatched} "
                                + $"contract(s); our model on the SAME rows ${obsChargedMatched:0.0000} — "
                                + $"{(obsChargedMatched - obsVenue) / obsCtrsMatched * 100.0:+0.000;-0.000}c/contract "
                                + "off reality. THIS is the number that would catch a fee change.");
            else
                Console.WriteLine("   (no FeeVenueUsd recorded yet — rows predating that column cannot be "
                                + "checked against the venue, only against ourselves.)");
        }
        if (feeSkips > 0)
            Console.WriteLine($"   {feeSkips} order(s) were REFUSED because rounding erased the edge outright — "
                            + "the stake is too small to trade at those prices.");
    }
}
