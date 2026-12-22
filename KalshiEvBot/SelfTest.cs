using System.Globalization;
using PredictionBacktester.Engine.LiveExecution;

namespace KalshiEvBot;

/// <summary>
/// The whole of the bot's arithmetic, checked with no venue, no network and no clock.
///
/// <para>M0 produces exactly one artefact — a CSV — and every conclusion drawn from it months later rests
/// on this arithmetic being right at the moment the row was written. There is no fill to arbitrate a bad
/// de-vig the way a filled arb arbitrates a bad price, so these assertions are the only thing standing
/// between a sign error and a fortnight of confidently wrong data.</para>
///
/// <para>Run with <c>--self-test</c>. Exit code 0 = all passed.</para>
/// </summary>
public static class SelfTest
{
    private static int _pass, _fail;

    private static void Check(bool ok, string name, string detail = "")
    {
        if (ok) { _pass++; Console.WriteLine($"  PASS  {name}"); }
        else    { _fail++; Console.ForegroundColor = ConsoleColor.Red;
                  Console.WriteLine($"  FAIL  {name}  {detail}"); Console.ResetColor(); }
    }

    private static void Near(double a, double b, double tol, string name)
        => Check(Math.Abs(a - b) <= tol, name, $"got {a:0.########}, want {b:0.########} (tol {tol})");

    public static int Run()
    {
        Console.WriteLine("KalshiEvBot self-test — pure arithmetic, no venue.\n");
        // The report's recorded-closure rule reads ev_venue_closures.jsonl from the working directory; no test may
        // depend on what the live bot happens to have written there.
        Calibration.Closures = Array.Empty<(DateTime Start, DateTime End)>();

        // ── De-vig ────────────────────────────────────────────────────────────────────────────────────
        Console.WriteLine("De-vig");
        {
            // 1.90 / 2.10 -> S = 0.52632 + 0.47619 = 1.00251... use a realistic Pinnacle two-way instead.
            double oA = 1.869, oB = 2.030;
            var p = DeVig.Proportional(oA, oB);
            var s = DeVig.Shin(oA, oB);
            double pOther = DeVig.Proportional(oB, oA).PTrue;
            double sOther = DeVig.Shin(oB, oA).PTrue;
            Near(p.PTrue + pOther, 1.0, 1e-9, "proportional: the two legs sum to 1");
            Near(s.PTrue + sOther, 1.0, 1e-6, "shin: the two legs sum to 1");
            Near(p.Overround, 1.0 / oA + 1.0 / oB - 1.0, 1e-12, "overround V = S - 1");
            Check(s.ShinZ > 0, "shin: z is positive when the book carries margin", $"z={s.ShinZ}");
            Check(Math.Abs(s.PTrue - p.PTrue) > 1e-6,
                  "shin and proportional actually differ (else logging both is pointless)",
                  $"prop={p.PTrue:0.######} shin={s.PTrue:0.######}");

            // A vig-free book has nothing to attribute: Shin must collapse onto the raw probabilities.
            var fair = DeVig.Shin(2.0, 2.0);
            Near(fair.PTrue, 0.5, 1e-9, "shin degenerates to proportional at zero vig");
            Near(fair.ShinZ, 0.0, 1e-9, "shin: z = 0 at zero vig");

            Check(!DeVig.Quotable(1.0, 2.0), "a one-sided/nonsense book is not quotable");
        }

        // ── Three-way de-vig (soccer 1X2) ─────────────────────────────────────────────────────────────
        Console.WriteLine("\nThree-way de-vig");
        {
            // A realistic La Liga 1X2. Kalshi listed this fixture at 0.42 / 0.24 / 0.35.
            double oH = 2.30, oD = 3.40, oA = 3.10;
            var p = DeVig.ProportionalN(new[] { oH, oD, oA });
            var s = DeVig.ShinN(new[] { oH, oD, oA });
            Near(p.PTrue.Sum(), 1.0, 1e-9, "proportional: three legs sum to 1");
            Near(s.PTrue.Sum(), 1.0, 1e-6, "shin: three legs sum to 1");
            Check(p.Overround > 0, "overround is positive on a real 1X2", $"{p.Overround:0.####}");
            Check(s.ShinZ > 0, "shin z is positive with margin to attribute", $"{s.ShinZ:0.#####}");

            // THE MAPPING THAT MATTERS: Kalshi NO on the home team pays on draw OR away, and taking the
            // complement of the home leg must equal exactly that sum. Getting this wrong is the single
            // most dangerous 3-way bug — every number stays plausible.
            Near(1.0 - p.PTrue[0], p.PTrue[1] + p.PTrue[2], 1e-12,
                 "P(home NO) == P(draw) + P(away) — the complement rule holds for 3 legs");
            Near(1.0 - p.PTrue[1], p.PTrue[0] + p.PTrue[2], 1e-12, "…and for the draw leg");

            // A missing leg must invalidate the WHOLE book, not just that leg.
            Check(!DeVig.Quotable(new[] { oH, 0.0, oA }), "a 1X2 with a missing draw price is NOT quotable");
            Check(!DeVig.ProportionalN(new[] { oH, 0.0, oA }).Ok, "…and yields no probabilities at all");

            // THE DANGEROUS CASE: a 1X2 silently presented as a two-way. It is arithmetically detectable,
            // because a book that sums BELOW 1 is not generous — it is incomplete.
            var truncated = DeVig.ProportionalN(new[] { oH, oA });   // draw quietly dropped
            Check(truncated.Overround < 0,
                  "dropping the draw makes the book sum BELOW 1 — the signature of a missing leg",
                  $"S={truncated.Overround + 1:0.###}");
            Check(truncated.PTrue[0] > p.PTrue[0] + 0.10,
                  "…and it inflates P(home) far above the truth, in the direction that makes us bet",
                  $"truncated={truncated.PTrue[0]:0.###} true={p.PTrue[0]:0.###}");
            Check(DeVig.ProportionalN(new[] { oH, oD, oA }).Overround > 0,
                  "a COMPLETE book always sums above 1 — no bookmaker offers a negative margin");

            // The two-way path must still agree with the n-way one — they are the same code now, and a
            // divergence here would mean tennis and soccer had drifted apart.
            var two = DeVig.Proportional(1.869, 2.030);
            var twoN = DeVig.ProportionalN(new[] { 1.869, 2.030 });
            Near(two.PTrue, twoN.PTrue[0], 1e-15, "the 2-way helper and the n-way form agree exactly");
            var twoS = DeVig.Shin(1.869, 2.030);
            var twoSN = DeVig.ShinN(new[] { 1.869, 2.030 });
            Near(twoS.PTrue, twoSN.PTrue[0], 1e-15, "…and likewise for Shin");

            // Heavy favourite: exactly where proportional de-vig is least trustworthy, so the two methods
            // must visibly disagree rather than silently coincide.
            var hp = DeVig.ProportionalN(new[] { 1.02, 26.0, 41.0 });
            var hs = DeVig.ShinN(new[] { 1.02, 26.0, 41.0 });
            Check(Math.Abs(hp.PTrue[0] - hs.PTrue[0]) > 1e-6,
                  "on a 0.98 favourite the two de-vigs differ — the reason both are logged",
                  $"prop={hp.PTrue[0]:0.#####} shin={hs.PTrue[0]:0.#####}");
        }

        // ── Fees ──────────────────────────────────────────────────────────────────────────────────────
        Console.WriteLine("\nFees");
        {
            Near(EvMath.FeePerContract(0.50), 0.0175, 1e-12, "fee peaks at the money: 1.75c at p=0.50");
            Near(EvMath.FeePerContract(0.05), 0.00332500, 1e-9, "fee at the wing: 0.33c at p=0.05");
            Check(EvMath.FeePerContract(0.50) > EvMath.FeePerContract(0.20),
                  "the 0.20-0.80 window pays MORE fee than the wings, not less");
            Near(EvMath.FeePerContract(0.30), EvMath.FeePerContract(0.70), 1e-12, "fee arc is symmetric");
            // MEASURED against a real fill (2026-08-28, order 01a0480d): 5 contracts at 0.54 were charged
            // average_fee_paid 0.0174 and the balance moved exactly $0.0870. So the venue ceils the
            // PER-CONTRACT fee to $0.0001 and multiplies; it does NOT ceil the order total to the cent.
            Near(EvMath.OrderFee(0.54, 5), 0.0870, 1e-9,
                 "the observed fill: 5 @ 0.54 costs $0.0870, not the $0.09 a cent-ceiling would give");
            Near(EvMath.OrderFee(0.50, 1), 0.0175, 1e-12, "one contract at 0.50 pays the marginal 1.75c");
            // DUST FILLS, as the venue actually charged them (FeeVenueUsd, 2026-08-30 .. 2026-09-20).
            Near(EvMath.OrderFeeExact(0.61, 0.01), 0.0002, 1e-12, "0.01 contract at 0.61: ceil($0.0001665) = $0.0002 (venue: $0.0002)");
            Near(EvMath.OrderFeeExact(0.77, 0.02), 0.0003, 1e-12, "0.02 at 0.77 = $0.0003 (venue: $0.0003)");
            Near(EvMath.OrderFeeExact(0.68, 0.02), 0.0004, 1e-12, "0.02 at 0.68 = $0.0004 (venue: $0.0004)");
            Near(EvMath.OrderFeeExact(0.24, 0.01), 0.0002, 1e-12, "0.01 at 0.24 = $0.0002 (venue: $0.0002)");
            Near(EvMath.OrderFeeExact(0.54, 5.0), EvMath.OrderFee(0.54, 5), 1e-12, "whole counts agree with the int overload");
            Check(EvMath.OrderFee(0.61, (int)0.01m) == 0.0, "the int overload truncates dust to $0 - which is why the check must not use it");
            Near(EvMath.OrderFee(0.50, 100), 1.75, 1e-12, "100 contracts at 0.50 is charged $1.75");
            Check(EvMath.OrderFee(0.54, 5) >= EvMath.FeePerContract(0.54) * 5,
                  "the ceiling can only ever round the fee UP, never down");
            // THE PUBLISHED RULE IS A CEILING ON THE ORDER TOTAL, not per contract: "rounds up such that
            // the fee + positionCost is rounded to a centicent" (fee schedule, 7 Jul 2026). The two agree
            // on the observed fill above and DIVERGE here, so this is the case that pins the right one:
            //   total   = 0.07*7*0.33*0.67 = 0.1083390 -> ceil to $0.0001 = 0.1084
            //   per-ctr = ceil(0.0154770)  = 0.0155 x 7                   = 0.1085
            Near(EvMath.OrderFee(0.33, 7), 0.1084, 1e-9,
                 "ceiling applies to the ORDER TOTAL (0.1084), not per contract (0.1085)");
            // M is per series and read live from the venue; it scales the fee linearly.
            Near(EvMath.OrderFee(0.50, 10, 2.0), 2 * EvMath.OrderFee(0.50, 10, 1.0), 1e-12,
                 "a series multiplier of 2 doubles the fee");
            Near(EvMath.OrderFee(0.50, 10, 0.0), 0.0, 1e-12, "a multiplier of 0 means the series is free");
            // ...and it must reach EV and the limit too, or a doubled fee would be invisible where it counts.
            Check(EvMath.Ev(0.60, 0.55, 2.0) < EvMath.Ev(0.60, 0.55, 1.0),
                  "M reaches EV: a costlier series is worth less");
            Check(EvMath.BreakEvenLimit(0.60, 0.01, 2.0) < EvMath.BreakEvenLimit(0.60, 0.01, 1.0),
                  "M reaches the IOC limit: a costlier series must be bought cheaper");
        }

        // ── EV and the break-even limit ───────────────────────────────────────────────────────────────
        Console.WriteLine("\nEV and the IOC limit");
        {
            Near(EvMath.Ev(0.60, 0.55), 0.60 - 0.55 - EvMath.FeePerContract(0.55), 1e-12,
                 "EV is pTrue minus price minus fee");

            // The limit is the whole safety argument: fill at it and the trade is +EV by construction.
            foreach (var (pTrue, evMin) in new[] { (0.60, 0.01), (0.35, 0.02), (0.80, 0.0), (0.50, 0.035) })
            {
                double lim = EvMath.BreakEvenLimit(pTrue, evMin);
                Near(EvMath.Ev(pTrue, lim), evMin, 1e-9,
                     $"EV at the limit price equals EV_MIN exactly (pTrue={pTrue}, min={evMin})");
            }
            Check(EvMath.BreakEvenLimit(0.60, 0.01) < 0.60,
                  "the limit sits below pTrue — the fee has to come out of the edge");
            Near(EvMath.BreakEvenLimit(0.20, 0.50), 0.0, 1e-12, "an unreachable threshold yields no price");
        }

        // ── The pivot thesis, as an executable assertion ──────────────────────────────────────────────
        Console.WriteLine("\nArb is a strict subset of +EV");
        {
            // An arb needs the Kalshi ask to beat Pinnacle's VIGGED price; a value bet only needs it to
            // beat the FAIR price. Since S > 1, pAsk/S < pAsk, so every arb is also +EV and +EV is looser.
            double oMine = 1.869, oOther = 2.030;
            double pAsk  = 1.0 / oOther;
            double s     = 1.0 / oMine + 1.0 / oOther;
            double pTrue = (1.0 / oMine) / s;

            // A price that is an arb by a whisker...
            double kArb = 1.0 - pAsk - EvMath.FeePerContract(0.5) - 0.001;
            Check(kArb + pAsk + EvMath.FeePerContract(kArb) < 1.0, "test setup: this price really is an arb");
            Check(EvMath.Ev(pTrue, kArb) > 0, "every arb is also +EV", $"ev={EvMath.Ev(pTrue, kArb):0.#####}");

            // ...and a price that is +EV but NOT an arb. It must exist, or the pivot buys nothing.
            double kEv = kArb + 0.01;
            Check(kEv + pAsk + EvMath.FeePerContract(kEv) >= 1.0, "test setup: this price is NOT an arb");
            Check(EvMath.Ev(pTrue, kEv) > 0, "+EV admits prices an arb screen rejects",
                  $"ev={EvMath.Ev(pTrue, kEv):0.#####}");
        }

        // ── Sizing ────────────────────────────────────────────────────────────────────────────────────
        Console.WriteLine("\nSizing");
        {
            Near(EvMath.Alpha(0.0345), 0.35 * (1 - 0.0345 / 0.08), 1e-12,
                 "alpha at the measured Pinnacle vig is about fifth-Kelly");
            Check(EvMath.Alpha(0.0345) is > 0.19 and < 0.21, "…which is ~0.20", $"{EvMath.Alpha(0.0345):0.####}");
            Near(EvMath.Alpha(0.20), 0.10, 1e-12, "alpha floors at 0.10 on a wide vig");
            Near(EvMath.Alpha(-0.05), 0.35, 1e-12, "alpha CAPS at 0.35 — a crossed book cannot up-size us");
            Near(EvMath.Beta(0.05), 1.0, 1e-12, "beta is 1 below 10% exposure");
            Near(EvMath.Beta(0.20), 0.5, 1e-12, "beta halves at 20% exposure");
            Near(EvMath.Beta(0.35), 0.0, 1e-12, "beta is 0 past 30% exposure");

            // Kelly must use the FEE-INCLUSIVE cost in the denominator too; using the bare quote there
            // over-sizes every bet slightly, and Kelly compounds.
            double f = EvMath.FullKelly(0.60, 0.55);
            double cost = 0.55 + EvMath.FeePerContract(0.55);
            Near(f, (0.60 - cost) / (1 - cost), 1e-12, "Kelly denominator is 1 - fee-inclusive cost");
            Near(EvMath.FullKelly(0.40, 0.55), 0.0, 1e-12, "a -EV price sizes to zero, never to a reverse bet");

            var big = EvMath.Size(0.90, 0.50, 0.0345, 10_000, 0);
            Near(big.Fraction, 0.03, 1e-12, "the 3% single-trade cap binds on a huge edge");

            // The floor() that silently eats a valid signal at a small bankroll must announce itself.
            var tiny = EvMath.Size(0.62, 0.55, 0.0345, 20, 0);
            Check(tiny.Contracts == 0 && tiny.FlooredToZero,
                  "a signal rounded to zero contracts is FLAGGED, not silently skipped");
            var ok = EvMath.Size(0.62, 0.55, 0.0345, 5_000, 0);
            Check(ok.Contracts > 0 && !ok.FlooredToZero, "a normal bankroll sizes to whole contracts",
                  $"{ok.Contracts}");
        }

        // ── Telemetry arity ───────────────────────────────────────────────────────────────────────────
        Console.WriteLine("\nTelemetry");
        {
            string dir = Path.Combine(Path.GetTempPath(), "kalshievbot_selftest_" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var t = new EvTelemetry(dir))
                {
                    var sz = EvMath.Size(0.62, 0.55, 0.0345, 5_000, 0);
                    // Writes through the real path: an arity drift throws here rather than corrupting a
                    // month of rows that still parse and still look plausible.
                    t.Write(new EvSignal(DateTime.UtcNow, "T", "E", "YES", "O", "A vs B", "2026-08-21", true,
                                         1.869, 2.030, 1.0072, 0.0072, 0.001, 0.52, 0.521, 0.52, "proportional",
                                         120, 500, 0.51m, 0.55m, 0, 40,
                                         EvMath.FeePerContract(0.55), EvMath.CostPerContract(0.55),
                                         -0.04, -0.04, -0.04, 0.0, 0.6, sz, 5000, 1.0, 27.5, true, "SIGNAL",
                                         2, "1.869;2.030", true, 250, 137.5, "PINNACLE_LED", "ok",
                                         1.25, true));
                }
                var lines = File.ReadAllLines(Directory.GetFiles(dir, "*.csv")[0]);
                Check(lines.Length == 2, "header + one row written", $"{lines.Length} line(s)");
                int head = lines[0].Split(',').Length, row = lines[1].Split(',').Length;
                Check(head == EvTelemetry.Columns.Length, "header column count matches the schema", $"{head}");
                Check(row == head, "row arity matches the header", $"row={row} header={head}");
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        // ── Settlement counts ─────────────────────────────────────────────────────────────────────────
        Console.WriteLine("\nSettlement counts");
        {
            string dir = Path.Combine(Path.GetTempPath(), "kalshievbot_settle_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(dir);
                var store = new SettlementStore(Path.Combine(dir, "ev_settlements.jsonl"));
                store.Append(new SettlementRecord("A", "finalized", "yes", "", "", "", "", DateTime.UtcNow));
                store.Append(new SettlementRecord("B", "gone", "", "", "", "", "", DateTime.UtcNow));
                store.Append(new SettlementRecord("C", "active", "", "", "", "", "", DateTime.UtcNow));
                store.Append(new SettlementRecord("D", "finalized", "scalar", "", "", "", "", DateTime.UtcNow));
                var res = new SettlementResolver(null!, store);   // counts never touch the venue
                var (fin, walk, gone, all) = res.Counts();
                Check(fin == 1 && walk == 1 && gone == 1 && all == 4,
                      "the status line's settled counts: 1 final, 1 walkover, 1 gone, 1 pending",
                      $"{fin}/{walk}/{gone}/{all}");
                Check(res.Known.Count == 4, "Known is a full copy");
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        // ── Walkovers and Kalshi's historical archive (2026-11-04) ────────────────────────────────────
        // The report's red "LOST: 23" was 23 walkovers: banked as finalized/scalar months earlier, never
        // terminal, re-asked until Kalshi's live lookup forgot them (~65 days after settlement), and that 404
        // written down as a lost market. The archive still had every one of them.
        Console.WriteLine("\nWalkovers and the historical archive");
        {
            DateTime now = DateTime.UtcNow;
            var walk = new SettlementRecord("W", "finalized", "scalar", "", "", "", "", now, SettlementValue: "0.7300");
            Check(walk.IsWalkover && !walk.IsFinal && walk.Terminal && walk.WonFor("YES") is null,
                  "a finalized walkover is over (terminal) but has no winner to grade");
            var walkDet = walk with { Status = "determined" };
            Check(walkDet.IsWalkover && !walkDet.Terminal, "a DETERMINED walkover is still re-checked, like any determined market");
            var legacyGone = new SettlementRecord("G", "gone", "", "", "", "", "", now, "HTTP 404 — Kalshi no longer serves this market");
            Check(legacyGone.IsGone && !legacyGone.Terminal, "an old gone record (live lookup only) is asked again");
            var checkedGone = legacyGone with { Source = SettlementRecord.SourceNeither };
            Check(checkedGone.Terminal, "a gone record confirmed by both lookups is terminal");

            static Task<System.Text.Json.JsonDocument> Market(string status, string result, string value)
                => Task.FromResult(System.Text.Json.JsonDocument.Parse(
                    $"{{\"market\":{{\"status\":\"{status}\",\"result\":\"{result}\",\"settlement_value_dollars\":\"{value}\"}}}}"));
            static Task<System.Text.Json.JsonDocument> NotFound()
                => Task.FromException<System.Text.Json.JsonDocument>(
                    new HttpRequestException("Kalshi GET 404", null, System.Net.HttpStatusCode.NotFound));
            static Task<System.Text.Json.JsonDocument> ServerError()
                => Task.FromException<System.Text.Json.JsonDocument>(
                    new HttpRequestException("Kalshi GET 503", null, System.Net.HttpStatusCode.ServiceUnavailable));

            string dir = Path.Combine(Path.GetTempPath(), "kalshievbot_archive_" + Guid.NewGuid().ToString("N"));
            var save = Console.Out;
            try
            {
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, "ev_settlements.jsonl");
                var store = new SettlementStore(path);
                store.Append(legacyGone);                                                      // G: an old false loss
                store.Append(new SettlementRecord("K", "determined", "yes", "", "", "", "", now));  // K: answer banked
                store.Append(walk);                                                            // W: finished walkover
                int liveCalls = 0, archiveCalls = 0;
                var answers = new Dictionary<string, Func<Task<System.Text.Json.JsonDocument>>>
                {
                    ["G"] = () => Market("finalized", "scalar", "0.7300"),    // the archive has it
                    ["L"] = () => Market("finalized", "no", "0.0000"),
                    ["K"] = NotFound,
                    ["X"] = NotFound,
                };
                var res = new SettlementResolver(
                    t => { liveCalls++; return t == "L" ? Market("finalized", "yes", "1.0000")
                                             : t == "E" ? ServerError() : NotFound(); },
                    t => { archiveCalls++; return answers.TryGetValue(t, out var a) ? a() : NotFound(); },
                    store);
                Check(!res.Pending(new[] { "W" }).Any(), "a finalized walkover is never asked again");
                Check(res.Pending(new[] { "G" }).Count == 1, "...an old gone record is");

                Console.SetOut(TextWriter.Null);                 // the resolver's own log lines are not the test
                var g = res.FetchAndStoreAsync("G").GetAwaiter().GetResult();
                var l = res.FetchAndStoreAsync("L").GetAwaiter().GetResult();
                var x = res.FetchAndStoreAsync("X").GetAwaiter().GetResult();
                var k = res.FetchAndStoreAsync("K").GetAwaiter().GetResult();
                var e = res.FetchAndStoreAsync("E").GetAwaiter().GetResult();
                Console.SetOut(save);

                Check(g is { IsWalkover: true, Terminal: true, Source: SettlementRecord.SourceArchive, SettlementValue: "0.7300" },
                      "live 404 -> the archive answers: the old false loss becomes a walkover at its fair price",
                      $"{g?.Status}/{g?.Result}/{g?.Source}/{g?.SettlementValue}");
                Check(l is { IsFinal: true, Source: SettlementRecord.SourceLive, SettlementValue: "1.0000" }
                      && liveCalls == 5 && archiveCalls == 3,
                      "every market is asked live first; only a live 404 goes on to the archive",
                      $"live {liveCalls}, archive {archiveCalls}");
                Check(x is { IsGone: true, Terminal: true, Source: SettlementRecord.SourceNeither } && res.Gone == 1,
                      "a 404 from BOTH lookups is the one real loss", $"{x?.Status}/{x?.Source} gone={res.Gone}");
                Check(k is { Status: "determined", Result: "yes" }, "a banked result outlives the venue forgetting it",
                      $"{k?.Status}/{k?.Result}");
                Check(e is null && res.Failed == 1, "a 5xx is retried later, never recorded");
                Check(res.Archived == 1, "the archive answers are counted", $"{res.Archived}");

                var back = new SettlementStore(path).LoadLatest();
                Check(back["G"] is { IsWalkover: true, SettlementValue: "0.7300", Source: SettlementRecord.SourceArchive },
                      "the store keeps the settlement value and the source");
                Check(back["K"] is { Status: "determined" } && !back.ContainsKey("E"),
                      "nothing was written over the banked result, nothing for the 5xx");
                Check(back["X"].IsGone && File.ReadAllLines(path).Length == 6,
                      "append-only: 3 seeded + G + L + X", $"{File.ReadAllLines(path).Length} line(s)");
            }
            finally { Console.SetOut(save); try { Directory.Delete(dir, true); } catch { } }
        }

        // ── Settlement retry (2026-12-09) ─────────────────────────────────────────────────────────────────
        // This machine's connection dropped ~1 request in 300 for most of a day, and the radar that ran in it went red
        // over lookups a second try would have got. A pass now asks its failures once more and counts what still fails.
        Console.WriteLine("\nSettlement retry (2026-12-09: a dropped connection turned the radar red)");
        {
            static Task<System.Text.Json.JsonDocument> Final(string result)
                => Task.FromResult(System.Text.Json.JsonDocument.Parse(
                    $"{{\"market\":{{\"status\":\"finalized\",\"result\":\"{result}\"}}}}"));
            static Task<System.Text.Json.JsonDocument> Dropped()
                => Task.FromException<System.Text.Json.JsonDocument>(new HttpRequestException(
                    "An error occurred while sending the request.",
                    new IOException("Unable to read data from the transport connection.",
                                    new System.Net.Sockets.SocketException(10054))));
            static Task<System.Text.Json.JsonDocument> NotFound()
                => Task.FromException<System.Text.Json.JsonDocument>(
                    new HttpRequestException("Kalshi GET 404", null, System.Net.HttpStatusCode.NotFound));

            string dir = Path.Combine(Path.GetTempPath(), "kalshievbot_retry_" + Guid.NewGuid().ToString("N"));
            var save = Console.Out;
            try
            {
                Directory.CreateDirectory(dir);
                var store = new SettlementStore(Path.Combine(dir, "ev_settlements.jsonl"));
                var calls = new Dictionary<string, int>();
                // B = a blip (no answer once, then final), D = down (never answers), F = fine, X = a 404 from both.
                var res = new SettlementResolver(
                    t =>
                    {
                        calls[t] = calls.GetValueOrDefault(t) + 1;
                        return t switch
                        {
                            "B" => calls[t] == 1 ? Dropped() : Final("yes"),
                            "D" => Dropped(),
                            "F" => Final("no"),
                            _   => NotFound(),
                        };
                    },
                    _ => NotFound(),
                    store) { RetryDelay = TimeSpan.Zero };
                var log = new StringWriter();
                Console.SetOut(log);
                var got = res.ResolveAsync(new[] { "B", "D", "F", "X" }).GetAwaiter().GetResult();
                Console.SetOut(save);

                Check(got.TryGetValue("B", out var b) && b.IsFinal, "a lookup that failed once is banked by the retry");
                Check(res.Failed == 1 && res.Recovered == 1,
                      "Failed = markets still unanswered after the retry, counted once (not once per attempt)",
                      $"failed {res.Failed}, recovered {res.Recovered}");
                Check(calls.GetValueOrDefault("B") == 2 && calls.GetValueOrDefault("D") == 2
                      && calls.GetValueOrDefault("F") == 1 && calls.GetValueOrDefault("X") == 1,
                      "only the failures are asked again, once each (a 404 is an answer, not a failure)",
                      string.Join(" ", calls.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}")));
                Check(!got.ContainsKey("D") && got.TryGetValue("X", out var x) && x.IsGone,
                      "the unanswered market is not written down; the 404 from both lookups is");
                string text = log.ToString();
                Check(text.Contains("<- SocketException") && text.Contains("still no answer for D"),
                      "the log names the socket error underneath and the market still unanswered");
            }
            finally { Console.SetOut(save); try { Directory.Delete(dir, true); } catch { } }

            string why = SettlementResolver.Why(new HttpRequestException("An error occurred while sending the request.",
                             new IOException("Unable to read data", new System.Net.Sockets.SocketException(10054))));
            Check(why.StartsWith("HttpRequestException: An error occurred") && why.Contains(" <- IOException: ")
                  && why.Contains(" <- SocketException: "), "Why() names what is under 'An error occurred'", why);
            Check(SettlementResolver.Why(new InvalidOperationException("x")) == "InvalidOperationException: x",
                  "...and is the plain message when nothing is underneath");
        }

        // ── Pair orientation (2026-12-11) ─────────────────────────────────────────────────────────────────
        // The report's check called seven sound pairs MIS-ORIENTED: names its 3-letter-word rule cannot read (OG,
        // V, Hee Rae Im) and the pairer's aliases (UCF, UMass, IU Indy). Red now needs evidence of a flip.
        Console.WriteLine("\nPair orientation (2026-12-11: seven sound pairs were flagged MIS-ORIENTED)");
        {
            Check(Calibration.NamesAgree("OG", "og") && Calibration.NamesAgree("V", "v team")
                  && Calibration.NamesAgree("Heerae Im", "hee rae im"),
                  "2-letter team, 1-letter team and spacing now agree (OG / V / Hee Rae Im)");
            Check(Calibration.NamesAgree("Jiménez", "jimenez") && Calibration.NamesAgree("G2", "g2 esports")
                  && !Calibration.NamesAgree("G2", "t1"),
                  "accents are stripped; digits are kept, so G2 is not T1");
            Check(Calibration.NamesAgree("Felipe Meligeni Alves", "felipe meligeni rodrigues alves"),
                  "the original rule still holds: a shared 3+ letter word is one player");
            Check(!Calibration.NamesAgree("UCF", "central florida") && !Calibration.NamesAgree("IU Indy", "iu indianapolis")
                  && !Calibration.NamesAgree("Erika Andreeva", "mariam bolkvadze"),
                  "an alias is not a name match (the price decides it), and nor is a different player");

            static IEnumerable<(double, double)> Sound()   => new[] { 0.30, 0.35, 0.62, 0.70, 0.75, 0.80 }.Select(p => (p, p - 0.01));
            static IEnumerable<(double, double)> Mirror()  => new[] { 0.30, 0.35, 0.62, 0.70, 0.75, 0.80 }.Select(p => (p, 1 - p + 0.01));
            static IEnumerable<(double, double)> NearEven() => new[] { 0.45, 0.48, 0.50, 0.52, 0.53, 0.55 }.Select(p => (p, p - 0.01));
            Check(Calibration.PriceSignature(Sound()).Verdict == Calibration.PriceSide.Agrees,
                  "price: P tracking Kalshi's ask is our side");
            Check(Calibration.PriceSignature(Mirror()).Verdict == Calibration.PriceSide.Flipped,
                  "price: 1 - P tracking Kalshi's ask is the other side (a flip)");
            var frozen = Calibration.PriceSignature(new[] { (0.623, 0.46), (0.624, 0.47), (0.609, 0.47), (0.620, 0.47),
                                                            (0.628, 0.47), (0.600, 0.47) });
            Check(frozen.Verdict == Calibration.PriceSide.CannotJudge,
                  "price: neither side tracking (Kalshi frozen at 47c while Pinnacle ran to 63%) is not a flip",
                  $"same {frozen.Same:0.000} flip {frozen.Flip:0.000}");
            var even = Calibration.PriceSignature(NearEven());
            Check(even.Verdict == Calibration.PriceSide.CannotJudge && even.N == 0,
                  "price: readings near 50/50 are left out, and none left = cannot judge");
            Check(Calibration.PriceSignature(Mirror().Take(4)).Verdict == Calibration.PriceSide.CannotJudge,
                  $"price: fewer than {Calibration.OrientMinRows} readings = cannot judge");

            // End to end: a ledger and rows, through the real check, reading what it prints.
            string dir = Path.Combine(Path.GetTempPath(), "kalshievbot_orient_" + Guid.NewGuid().ToString("N"));
            string? envSave = Environment.GetEnvironmentVariable("EV_PAIR_LEDGER");
            var save = Console.Out;
            try
            {
                Directory.CreateDirectory(dir);
                string ledger = Path.Combine(dir, "pair_ledger.jsonl");
                string L(string tk, string oc, string sn, string? no = null)
                    => System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
                       { ["at"] = 1, ["ticker"] = tk, ["yes_token"] = "1:2:home", ["kalshi_outcome"] = oc,
                         ["stored_name"] = sn, ["no_name"] = no });
                File.WriteAllLines(ledger, new[]
                {
                    L("KXDOTA2GAME-26DEC020930TTOG-OG", "OG", "og"),                                   // names, new rule
                    L("KXNCAAMBGAME-26NOV27UGAUCF-UCF", "UCF", "central florida"),                     // alias: price-verified
                    L("KXITFMATCH-26AUG23LOGFAU-FAU", "Luca Logan", "marco faust"),                     // flip: price
                    L("KXCS2GAME-26DEC051200SPRSPA-SPR", "Team Spirit", "spirit academy"),             // names agree, price flipped
                    L("KXNCAAMBGAME-26DEC09WMUMASS-MASS", "UMass", "massachusetts"),                   // alias, price can't tell
                    L("KXWTAMATCH-26DEC11ANDBOL-AND", "Erika Andreeva", "mariam bolkvadze", "erika andreeva"),  // flip by name
                    L("KXWTAMATCH-26DEC11AAABBB-AAA", "Anna Aaa", "bea bbb", "anna aaa"),              // names say flip, price says sound
                    L("KXEPLGAME-26DEC11ARSCHE-ARS", "Arsenal", "chelsea"),                            // soccer: names only
                    "{torn line",
                });
                Environment.SetEnvironmentVariable("EV_PAIR_LEDGER", ledger);

                var rows = new List<Obs>();
                void Add(string tk, IEnumerable<(double, double)> px)
                {
                    foreach (var (p, a) in px)
                        rows.Add(new Obs(tk, "YES", DateTime.UtcNow, p, p, p, a, a, p - a, 1, true, 10, false, null, 1,
                                         "STANDING", "REJECTED_REST"));
                    rows.Add(new Obs(tk, "YES", DateTime.UtcNow, 0.55, 0.55, 0.55, 0.52, 0.53, 0.02, 5, true, 10, true,
                                     null, 1, "PINNACLE_LED", "SIGNAL"));
                }
                Add("KXDOTA2GAME-26DEC020930TTOG-OG", Sound());
                Add("KXNCAAMBGAME-26NOV27UGAUCF-UCF", Sound());
                Add("KXITFMATCH-26AUG23LOGFAU-FAU", Mirror());
                Add("KXCS2GAME-26DEC051200SPRSPA-SPR", Mirror());
                Add("KXNCAAMBGAME-26DEC09WMUMASS-MASS", NearEven());
                Add("KXWTAMATCH-26DEC11ANDBOL-AND", NearEven());
                Add("KXWTAMATCH-26DEC11AAABBB-AAA", Sound());
                Add("KXEPLGAME-26DEC11ARSCHE-ARS", Mirror());
                Add("KXATPMATCH-26DEC11NOLEDG-NOL", Sound());                                          // no ledger entry
                Add("KXATPMATCH-26DEC11NOLEDF-NOF", Mirror());                                         // no ledger, flipped
                rows.Add(new Obs("KXATPMATCH-26DEC11QUIET-Q", "YES", DateTime.UtcNow, 0.7, 0.7, 0.7, 0.1, 0.1, 0.6, 1,
                                 true, 10, false, null, 1, "STANDING", "IMPLAUSIBLE"));                 // never signalled: not judged

                var log = new StringWriter();
                Console.SetOut(log);
                Calibration.OrientationCheck(rows);
                Console.SetOut(save);
                string text = log.ToString();

                const string want = "PAIR ORIENTATION: 1 signal ticker(s) name-verified, 4 MIS-ORIENTED, 1 price-verified "
                                  + "(names differ), 3 unverified, 1 with no ledger entry (1 of them price-verified)";
                Check(text.Contains(want), "the counts: 1 by name, 4 flips, 1 by price, 3 by hand, 1 unknown (price-verified)", text);
                var digest = System.Text.RegularExpressions.Regex.Match(text,
                    @"PAIR ORIENTATION: \d+ signal ticker\(s\) name-verified, (\d+) MIS-ORIENTED");
                Check(digest.Success && digest.Groups[1].Value == "4",
                      "the Discord digest's pattern still reads the flip count off that line");
                string Line(string tk) => text.Split('\n').FirstOrDefault(l => l.Contains(tk)) ?? "";
                Check(Line("LOGFAU").Contains("***") && Line("LOGFAU").Contains("the price is the other side's")
                      && Line("SPRSPA").Contains("***") && Line("ANDBOL").Contains("***")
                      && Line("ANDBOL").Contains("Kalshi's name is the OTHER selection")
                      && Line("NOLEDF").Contains("***") && Line("NOLEDF").Contains("no ledger entry to name it"),
                      "flips are red: by price (even when the names agree, or with no ledger entry) and by the other selection's name");
                Check(text.Contains("price-verified: 'UCF' = 'central florida'") && !Line("TTOG").Contains("***"),
                      "the alias is price-verified and listed; OG is simply name-verified");
                Check(Line("WMUMASS").Contains("?") && Line("AAABBB").Contains("but the price agrees with ours")
                      && Line("ARSCHE").Contains("?") && !Line("ARSCHE").Contains("***"),
                      "by hand: the alias the price cannot judge, names-vs-price disagreeing, and soccer (names only)");
                Check(!text.Contains("QUIET"), "a ticker that never signalled is not judged");
            }
            finally
            {
                Console.SetOut(save);
                Environment.SetEnvironmentVariable("EV_PAIR_LEDGER", envSave);
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        // ── Trading shard (2026-12-11) ────────────────────────────────────────────────────────────────────
        // The bot named its balance shard from the first pair of ANY sport; after an overnight stop that was a shadow CS2
        // market on shard 0, so it read $0.00 and sized nothing while the money sat on shard 3.
        Console.WriteLine("\nTrading shard (2026-12-11: a shadow market named shard 0 and the bot sized $0 all day)");
        {
            var remembered = new TradingShard.State(3, "KXITFMATCH-26DEC10AAABBB-AAA", "2026-12-10 16:33Z");
            var a = TradingShard.AtStartup(3, "KXATPCHALLENGERMATCH-X-A", remembered);
            Check(a.Shard == 3 && a.Confirmed, "a tennis pair's answer names the shard, and counts as confirmed");
            var b = TradingShard.AtStartup(5, "KXATPMATCH-Y-B", remembered);
            Check(b.Shard == 5 && b.Confirmed, "a live answer beats a different remembered shard");
            var c = TradingShard.AtStartup(null, null, remembered);
            Check(c.Shard == 3 && !c.Confirmed && c.Source.Contains("remembered"),
                  "no tennis pair at startup: the remembered shard is used, to be checked by the first one to load", c.Source);
            var d = TradingShard.AtStartup(null, null, null);
            Check(d.Shard == -1 && !d.Confirmed, "neither: unknown (-1), so no balance is read until a tennis pair loads");

            string dir = Path.Combine(Path.GetTempPath(), "kalshievbot_shard_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(dir);
                string f = Path.Combine(dir, "ev_trading_shard.json");
                Check(TradingShard.Load(f) is null, "missing file = nothing remembered");
                TradingShard.Save(f, 3, "KXITFWMATCH-26DEC11SUBIMX-IMX", new DateTime(2026, 12, 11, 17, 17, 0, DateTimeKind.Utc));
                var back = TradingShard.Load(f);
                Check(back is { Shard: 3, Ticker: "KXITFWMATCH-26DEC11SUBIMX-IMX", At: "2026-12-11 17:17Z" },
                      "the shard and the market that named it survive a restart", $"{back}");
                File.WriteAllText(f, "{\"Shard\": -1, \"Ticker\": \"X\", \"At\": \"\"}");
                Check(TradingShard.Load(f) is null, "a negative shard is not a shard");
                File.WriteAllText(f, "{not json");
                Check(TradingShard.Load(f) is null, "a damaged file loads as nothing remembered, without throwing");
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        // ── Venue hold: Kalshi closed, its status, the closure log ───────────────────────────────────────
        Console.WriteLine("\nVenue hold (2026-11-05: Kalshi reopened at 10:00:00, the bot noticed at 10:17)");
        {
            Check(Calibration.KalshiMaintenanceEndUtc(new DateTime(2026, 11, 5, 8, 30, 0, DateTimeKind.Utc))
                  == new DateTime(2026, 11, 5, 10, 0, 0, DateTimeKind.Utc),
                  "11-05 08:30Z is inside the window, which ends 10:00Z (US standard time)");
            Check(Calibration.KalshiMaintenanceEndUtc(new DateTime(2026, 10, 29, 7, 30, 0, DateTimeKind.Utc))
                  == new DateTime(2026, 10, 29, 9, 0, 0, DateTimeKind.Utc),
                  "10-29 07:30Z is inside, ends 09:00Z (US daylight time)");
            Check(Calibration.KalshiMaintenanceEndUtc(new DateTime(2026, 11, 5, 10, 0, 0, DateTimeKind.Utc)) is null
                  && Calibration.KalshiMaintenanceEndUtc(new DateTime(2026, 11, 4, 8, 30, 0, DateTimeKind.Utc)) is null,
                  "10:00Z on 11-05, or a Wednesday: outside");

            var t0 = new DateTime(2026, 11, 5, 8, 50, 16, DateTimeKind.Utc);       // a Thursday, inside 03:00-05:00 ET
            var t = t0;
            bool open = false, down = false;
            int asks = 0;
            var notes = new List<string>();
            string dir = Path.Combine(Path.GetTempPath(), "kalshievbot_hold_" + Guid.NewGuid().ToString("N"));
            var save = Console.Out;
            try
            {
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, VenueHold.FileName);
                var vh = new VenueHold(() =>
                {
                    asks++;
                    return down ? Task.FromException<(bool, bool, DateTime?)>(new HttpRequestException("status unreachable"))
                                : Task.FromResult((open, open, (DateTime?)null));
                }, () => t, pollSec: 30) { Notify = notes.Add, ClosuresPath = path };
                static HttpRequestException Refused(string code, System.Net.HttpStatusCode sc)
                    => new($"Kalshi POST /portfolio/events/orders {(int)sc}: {{\"error\":{{\"code\":\"{code}\"}}}}", null, sc);
                var paused = Refused("exchange_is_paused", System.Net.HttpStatusCode.Conflict);
                bool Gate() => vh.GateAsync().GetAwaiter().GetResult();
                void Fail(HttpRequestException e) => vh.OnFailureAsync(e, ErrorLog.Tag(e), t).GetAwaiter().GetResult();

                Console.SetOut(TextWriter.Null);                 // the hold's own console lines are not the test
                bool before = Gate();
                Fail(paused);
                bool closedNow = vh.Closed;
                int asksAtHold = asks;
                bool held1 = Gate();                             // the next poll is not due yet
                int asksHeld1 = asks;
                t = t0.AddSeconds(31);
                bool held2 = Gate();                             // due: asks again, still closed
                int asksHeld2 = asks;
                t = t0.AddMinutes(20);                           // twenty quiet minutes, no tick
                bool held3 = Gate();
                Console.SetOut(save);

                Check(!before, "nothing failed yet -> no hold");
                Check(closedNow && asksAtHold == 1,
                      "ONE 'exchange_is_paused' refusal asks Kalshi's status and holds (it took three)",
                      $"closed={closedNow} asks={asksAtHold}");
                Check(notes.Count == 1 && notes[0].Contains("weekly maintenance") && notes[0].Contains("~10:00 UTC"),
                      "inside the window the alert names the maintenance and when it ends (10:00 UTC since US clocks went back)",
                      notes.Count > 0 ? notes[0] : "(none)");
                Check(held1 && asksHeld1 == 1, "a signal before the next poll is due is held without asking again", $"asks {asksHeld1}");
                Check(held2 && asksHeld2 == 2, "a due poll asks again; still closed -> held", $"asks {asksHeld2}");
                Check(held3, "while the status answers, a closed hold never lapses into a test order");

                Console.SetOut(TextWriter.Null);
                open = true;
                t = t0.AddMinutes(20).AddSeconds(31);
                vh.PollAsync().GetAwaiter().GetResult();         // the background tick finds it open, before any signal
                bool afterOpen = Gate();
                Console.SetOut(save);
                Check(!vh.Closed && !afterOpen, "the poll that sees trading ON ends the hold at once");
                Check(notes.Count == 2 && notes[1].StartsWith("✅") && notes[1].Contains("3 signal(s) skipped")
                      && notes[1].Contains("not queued"),
                      "the release says Kalshi is back and that the skipped signals were dropped", notes.Count > 1 ? notes[1] : "(none)");
                var rec = VenueHold.Load(path);
                Check(rec.Count == 1 && rec[0].Start == t0 && rec[0].End == t,
                      "the closure is recorded from the first refusal to the reopen",
                      rec.Count > 0 ? $"{rec[0].Start:o} .. {rec[0].End:o}" : "(none)");
                Check(VenueHold.Contains(rec, t0.AddMinutes(10)) && !VenueHold.Contains(rec, t0.AddSeconds(-1))
                      && !VenueHold.Contains(rec, t.AddSeconds(1)),
                      "inside the closure yes; before the first refusal or after the reopen no");

                // an OPEN exchange that keeps refusing: the old backoff, and no closure
                Console.SetOut(TextWriter.Null);
                var bad = Refused("internal_error", System.Net.HttpStatusCode.BadRequest);
                int asks0 = asks;
                Fail(bad); Fail(bad);
                bool twoPlain = Gate();
                int asksTwo = asks;
                Fail(bad);                                       // the third in a row
                bool heldFailing = Gate(), closedFailing = vh.Closed;
                t = t.AddSeconds(61);
                bool testOrder = !Gate();                        // the backoff is over: one order goes as the test
                vh.OnAccepted();
                Console.SetOut(save);
                Check(!twoPlain && asksTwo == asks0, "two plain 4xx are data: no status read, no hold");
                Check(heldFailing && !closedFailing && asks == asks0 + 1, "three in a row on an OPEN exchange: held, NOT a closure");
                Check(testOrder, "...and after the 60s backoff one order goes as the test");
                Check(notes.Count == 4 && notes[2].Contains("then one test order") && notes[3].Contains("accepting orders again"),
                      "a failing hold keeps its own alert and release", string.Join(" | ", notes.Skip(2)));
                Check(VenueHold.Load(path).Count == 1, "a hold on an open exchange is not recorded as a closure");

                // 'paused' from an exchange whose status says trading is ON = one market, not the venue
                Console.SetOut(TextWriter.Null);
                Fail(paused);
                bool oneMarket = Gate(), oneClosed = vh.Closed;
                vh.OnAccepted();
                Console.SetOut(save);
                Check(!oneMarket && !oneClosed && notes.Count == 4,
                      "'paused' while Kalshi's status says trading is ON is one market: nothing held");

                // an unplanned closure, and stopping in the middle of it
                Console.SetOut(TextWriter.Null);
                t = new DateTime(2026, 11, 3, 15, 0, 0, DateTimeKind.Utc);           // a Tuesday afternoon
                open = false;
                Fail(paused);
                bool unplanned = vh.Closed;
                vh.CloseOpen();
                Console.SetOut(save);
                Check(unplanned && notes.Count == 5 && notes[4].Contains("NOT the scheduled maintenance"),
                      "outside the window the alert says it is not the scheduled maintenance", notes.Count > 4 ? notes[4] : "(none)");
                Check(!vh.Closed && VenueHold.Load(path).Count == 2, "stopping mid-closure still records it");

                // the status endpoint itself down: the hold lapses into the old one-order test, and the test ends it
                Console.SetOut(TextWriter.Null);
                Fail(paused);                                    // closed again
                down = true;
                t = t.AddMinutes(5);
                bool probe = !Gate();
                bool stillClosed = vh.Closed;
                vh.OnAccepted();
                Console.SetOut(save);
                Check(probe && stillClosed, "status unreadable: the hold lapses into one test order, still marked closed");
                Check(!vh.Closed && File.ReadAllLines(path).Length == 3 && File.ReadAllLines(path)[2].Contains("an order went through"),
                      "...and that order going through ends the closure and records it");
            }
            finally { Console.SetOut(save); try { Directory.Delete(dir, true); } catch { } }

            // --resolve sets aside signals inside a recorded closure, as it does the scheduled window
            var tue = new DateTime(2026, 11, 3, 15, 0, 0, DateTimeKind.Utc);
            Calibration.Closures = new List<(DateTime Start, DateTime End)> { (tue, tue.AddMinutes(30)) };
            Obs Row(DateTime at, bool sig) => new("KXTEST-CLOSURE", "YES", at, 0.5, 0.5, 0.5, 0.45, 0.47, 0.03, 1,
                                                  true, 100, sig, null, 1, "STANDING", sig ? "SIGNAL" : "REJECTED_REST",
                                                  "moneyline", 10, 0);
            var kept = Calibration.Finalize(new[] { Row(tue.AddMinutes(10), true), Row(tue.AddMinutes(10), false),
                                                    Row(tue.AddMinutes(40), true) },
                                            new Dictionary<string, SettlementRecord>());
            Check(kept.Count == 2 && Calibration.LastClosureDropped == 1 && kept.Count(o => o.IsSignal) == 1,
                  "--resolve sets aside a SIGNAL inside a recorded closure; the oracle row and later signals stay",
                  $"kept {kept.Count}, dropped {Calibration.LastClosureDropped}");
            Calibration.Closures = Array.Empty<(DateTime Start, DateTime End)>();

            // the market's own status, from the price read the evaluator already makes
            Check(EvEvaluator.MarketTradeable("active") && EvEvaluator.MarketTradeable(""),
                  "market status 'active', or no status field at all: tradeable");
            Check(!EvEvaluator.MarketTradeable("inactive") && !EvEvaluator.MarketTradeable("closed")
                  && !EvEvaluator.MarketTradeable("determined") && !EvEvaluator.MarketTradeable("finalized"),
                  "paused / closed / determined / finalized: logged MARKET_NOT_ACTIVE, never sent");
            Check(EvEvaluator.MarketTradeable("open"),
                  "an UNKNOWN status is let through - a renamed field cannot stop every trade; the order is the final word");
        }

        // ── Rolling CSV ───────────────────────────────────────────────────────────────────────────────
        Console.WriteLine("\nRolling CSV writer");
        {
            string dir = Path.Combine(Path.GetTempPath(), "kalshievbot_csv_" + Guid.NewGuid().ToString("N"));
            try
            {
                string[] cols = { "A", "B", "C" };
                string first;
                using (var c = new RollingCsv(dir, "T", cols))
                {
                    first = c.Path;
                    c.WriteRow(new[] { "1", "2", "3" });
                    bool threw = false;
                    try { c.WriteRow(new[] { "1", "2" }); } catch (InvalidOperationException) { threw = true; }
                    Check(threw, "a short row THROWS rather than writing a silently-shifted line");
                    Check(c.RowsWritten == 1, "the rejected row was not counted", $"{c.RowsWritten}");
                }
                // Re-opening the same day must APPEND, not restate the header.
                using (var c = new RollingCsv(dir, "T", cols)) { c.WriteRow(new[] { "4", "5", "6" }); }
                var lines = File.ReadAllLines(first);
                Check(lines.Length == 3, "re-opening the same day appends", string.Join(" | ", lines));
                Check(lines.Count(l => l == "A,B,C") == 1, "the header is written exactly once");

                // A different column set must never interleave into the same file.
                using (var c = new RollingCsv(dir, "T", new[] { "A", "B", "C", "D" })) { c.WriteRow(new[] { "1", "2", "3", "4" }); }
                Check(Directory.GetFiles(dir, "T_*.csv").Length == 2,
                      "a changed schema rolls to a NEW file instead of mixing shapes",
                      string.Join(", ", Directory.GetFiles(dir, "T_*.csv").Select(Path.GetFileName)));
                Check(File.ReadAllLines(first).Length == 3, "…and the original file is untouched");
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        // ── Follow-up tracker ─────────────────────────────────────────────────────────────────────────
        Console.WriteLine("\nFollow-up (closing line value)");
        {
            string dir = Path.Combine(Path.GetTempPath(), "kalshievbot_fu_" + Guid.NewGuid().ToString("N"));
            string? prevEnv = Environment.GetEnvironmentVariable("EV_FOLLOWUP_SEC");
            try
            {
                Environment.SetEnvironmentVariable("EV_FOLLOWUP_SEC", "1");
                // No venue objects behind these, so every checkpoint takes the UNREADABLE path — which is
                // the one that only fires in production when a match ends, and therefore the one least
                // likely to be noticed if its column count drifted.
                // Disposed before reading: the writer holds the file, and a plain File.ReadAllLines is not
                // share-tolerant — the same trap that crashed --verify until Csv.Read was taught to open
                // with FileShare.ReadWrite.
                using (var tr = new FollowUpTracker(
                           new PinnacleOracle("", Array.Empty<string>()),
                           new KalshiBookFeed(null!, new KalshiApiConfig(), Array.Empty<string>()), dir))
                using (var cts = new CancellationTokenSource())
                {
                    var run = tr.RunAsync(cts.Token);
                    tr.Schedule(new FollowUp(DateTime.UtcNow, "NOSUCH-TICKER", "YES",
                                             new[] { "1:2:home", "1:2:away" }, 0, "SIGNAL", "STANDING",
                                             0.50, 0.55, 0.02, "proportional"));
                    Thread.Sleep(2600);
                    cts.Cancel();
                    try { run.Wait(2000); } catch { }
                }

                var files = Directory.GetFiles(dir, "EvFollowUp_*.csv");
                Check(files.Length == 1, "a follow-up file is written", $"{files.Length} file(s)");
                var lines = File.ReadAllLines(files[0]);
                Check(lines.Length >= 2, "the unreadable checkpoint still writes a row rather than vanishing",
                      $"{lines.Length} line(s)");
                int head = lines[0].Split(',').Length;
                Check(head == FollowUpTracker.Columns.Length, "header matches the schema", $"{head}");
                Check(lines[1].Split(',').Length == head, "the unreadable row has full arity",
                      $"row={lines[1].Split(',').Length} header={head}");
                Check(lines[1].Contains("gone"), "…and says WHY it could not be read", lines[1]);
            }
            finally
            {
                Environment.SetEnvironmentVariable("EV_FOLLOWUP_SEC", prevEnv);
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        // ── Pair guards ───────────────────────────────────────────────────────────────────────────────
        Console.WriteLine("\nPair guards");
        {
            Check(EvPairLoader.SidesAgree("Pierluigi Basile", "Comino vs Basile", "215171:1634341888:away", out _),
                  "a correctly-paired row passes");
            Check(!EvPairLoader.SidesAgree("Lorenzo Comino", "Comino vs Basile", "215171:1634341888:away", out var w),
                  "an INVERTED row is caught", w);
            Check(EvPairLoader.SidesAgree("Anyone", "no separator here", "1:2:home", out _),
                  "an unparsable title is not judged (a guard that fires on noise is noise)");
            Check(EvPairLoader.SidesAgree("Anyone", "A vs B", "1:2:over", out _),
                  "a derivative token is out of scope for this guard");
        }

        // ── Three-way pair loading ────────────────────────────────────────────────────────────────────
        Console.WriteLine("\nThree-way pair loading");
        {
            string dir = Path.Combine(Path.GetTempPath(), "kalshievbot_pairs_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string Row(string tk, string yes, string no, bool tw, string? legs) =>
                    "{\"kalshi_ticker\":\"" + tk + "\",\"event_id\":\"EV1\",\"event_title\":\"Arsenal vs Coventry\","
                  + "\"kalshi_outcome\":\"Arsenal\",\"settlement_date\":\"2026-08-21\","
                  + "\"hardven_yes_token\":\"" + yes + "\",\"hardven_no_token\":\"" + no + "\""
                  + (tw ? ",\"three_way\":true" : "")
                  + (legs is null ? "" : ",\"hardven_legs\":" + legs) + "}";

                // Complete 3-way: three rows, one matchup, distinct legs, identical leg sets.
                string legs = "[\"9:77:home\",\"9:77:away\",\"9:77:draw\"]";
                string good = Path.Combine(dir, "good.json");
                File.WriteAllText(good, "[" + string.Join(",", new[]
                {
                    Row("K-ARS", "9:77:home", "9:77:away", true, legs),
                    Row("K-COV", "9:77:away", "9:77:home", true, legs),
                    Row("K-TIE", "9:77:draw", "9:77:home", true, legs),
                }) + "]");
                var okPairs = EvPairLoader.Load(good, out var rep1);
                Check(okPairs.Count == 3, "a complete 3-way event loads all three markets", $"{okPairs.Count}");
                Check(okPairs.All(p => p.ThreeWay && p.Legs.Count == 3 && p.LegsUsable),
                      "each row carries the full leg set and finds its own YES leg");
                Check(okPairs.Single(p => p.KalshiTicker == "K-TIE").YesLegIndex == 2,
                      "the Tie row points at the draw leg");

                // Missing legs must be DROPPED, never silently treated as a two-way.
                string bad = Path.Combine(dir, "bad.json");
                File.WriteAllText(bad, "[" + Row("K-ARS", "9:77:home", "9:77:away", true, null) + "]");
                var badPairs = EvPairLoader.Load(bad, out var rep2);
                Check(badPairs.Count == 0, "a 3-way row without hardven_legs is dropped, not downgraded",
                      $"{badPairs.Count}");
                Check(rep2.Any(r => r.Contains("three-way")), "…and the drop is reported, not silent");

                // Two markets resolving to the SAME Pinnacle leg is a contradiction: drop the whole event.
                string dup = Path.Combine(dir, "dup.json");
                File.WriteAllText(dup, "[" + string.Join(",", new[]
                {
                    Row("K-ARS", "9:77:home", "9:77:away", true, legs),
                    Row("K-COV", "9:77:home", "9:77:away", true, legs),   // same leg as its sibling
                    Row("K-TIE", "9:77:draw", "9:77:home", true, legs),
                }) + "]");
                var dupPairs = EvPairLoader.Load(dup, out var rep3);
                Check(dupPairs.Count == 0, "a 3-way event with two markets on one leg drops entirely",
                      $"{dupPairs.Count}");
                Check(rep3.Any(r => r.Contains("SAME Pinnacle leg")), "…for the stated reason");

                // A 2-way file must be unaffected by any of this.
                string two = Path.Combine(dir, "two.json");
                File.WriteAllText(two, "[" + Row("K-2W", "9:88:home", "9:88:away", false, null) + "]");
                var twoPairs = EvPairLoader.Load(two, out _);
                Check(twoPairs.Count == 1 && !twoPairs[0].ThreeWay && twoPairs[0].Legs.Count == 2,
                      "a two-way row still loads and synthesises its own leg pair");

                // A settlement-rule mismatch pairs perfectly on names, so only a blocklist can stop it.
                string blk = Path.Combine(dir, "blocked.json");
                File.WriteAllText(blk, "[" + Row("KXUCLADVANCE-26AUG25X", "9:99:home", "9:99:away", false, null) + "]");
                var blkPairs = EvPairLoader.Load(blk, out var rep4);
                Check(blkPairs.Count == 0, "KXUCLADVANCE is blocked (extra time / penalties vs Pinnacle's 90min)",
                      $"{blkPairs.Count}");
                Check(rep4.Any(r => r.Contains("SETTLEMENT-RULE")), "…and the reason is stated");

                // ── DERIVATIVES (spread/total) ────────────────────────────────────────────────
                // Five-segment tokens, a `market_type`, and — the part most likely to regress —
                // exemption from the sibling guard, whose premise does not hold for a line ladder.
                string DRow(string tk, string ev, string type, double line, string yes, string no,
                            bool unvalidated = false) =>
                    "{\"kalshi_ticker\":\"" + tk + "\",\"event_id\":\"" + ev + "\","
                  + "\"event_title\":\"Arnaldi vs Duckworth\",\"kalshi_outcome\":\"\","
                  + "\"settlement_date\":\"2026-08-31\",\"market_type\":\"" + type + "\","
                  + "\"line\":" + line.ToString(System.Globalization.CultureInfo.InvariantCulture) + ","
                  + "\"hardven_yes_token\":\"" + yes + "\",\"hardven_no_token\":\"" + no + "\""
                  + (unvalidated ? ",\"price_unvalidated\":true" : "") + "}";

                string der = Path.Combine(dir, "deriv.json");
                File.WriteAllText(der, "[" + string.Join(",", new[]
                {
                    // TWO TOTAL LINES OF ONE EVENT. Both buy ':over', and both are CORRECT — this is
                    // the case that the moneyline sibling guard would read as "two markets on one
                    // side" and drop. It groups by EventId and has exactly two rows, so nothing but
                    // the explicit derivative exemption keeps it alive.
                    DRow("KXATPGTOTAL-X-39", "EVT", "total", 38.5, "3451:99:total:38.5:over",
                                                                    "3451:99:total:38.5:under"),
                    DRow("KXATPGTOTAL-X-40", "EVT", "total", 39.5, "3451:99:total:39.5:over",
                                                                    "3451:99:total:39.5:under"),
                }) + "]");
                var derPairs = EvPairLoader.Load(der, out var rep5);
                Check(derPairs.Count == 2,
                      "two total LINES of one event both survive - the sibling guard is a moneyline "
                    + "check and must not fire on a line ladder", $"{derPairs.Count}");
                Check(derPairs.All(x => x.IsDerivative && x.MarketType == "total"),
                      "…and they are tagged as derivatives");
                Check(derPairs.Any(x => Math.Abs(x.Line - 39.5) < 1e-9), "…carrying their line");
                Check(rep5.Any(r => r.Contains("EV_LIVE_DERIVATIVES")),
                      "…and the report says they are held back from live orders");

                // A moneyline row has NO market_type, and absence must mean moneyline — not a guess
                // from the ticker, which is Kalshi's naming and changes without notice.
                Check(twoPairs[0].MarketType == "moneyline" && !twoPairs[0].IsDerivative,
                      "a row with no market_type is a moneyline", twoPairs[0].MarketType);

                // Unpriceable derivative: orientation was never in doubt, but WHICH GAME was.
                string dun = Path.Combine(dir, "deriv_unval.json");
                File.WriteAllText(dun, "[" + DRow("KXATPGTOTAL-Y-30", "EVU", "total", 29.5,
                                                  "3451:98:total:29.5:over", "3451:98:total:29.5:under",
                                                  unvalidated: true) + "]");
                var dunPairs = EvPairLoader.Load(dun, out var rep6);
                Check(dunPairs.Count == 0,
                      "a price_unvalidated derivative is dropped (wrong-FIXTURE risk)", $"{dunPairs.Count}");
                Check(rep6.Any(r => r.Contains("WHICH GAME")), "…for the right reason, not orientation");

                // The two files must resolve to the SAME directory, or the bot values today's spreads
                // against yesterday's matchup ids with nothing to say so.
                string ml = Path.Combine(dir, "cross_pairs.json");
                File.WriteAllText(ml, "[]");
                File.WriteAllText(Path.Combine(dir, "derivative_pairs.json"), "[]");
                Check(EvPairLoader.LocateDerivatives(ml) is string dp
                      && Path.GetDirectoryName(dp) == Path.GetDirectoryName(Path.GetFullPath(ml)),
                      "the derivative file is found BESIDE its moneyline file");
                Check(EvPairLoader.LocateDerivatives(Path.Combine(dir, "nope", "cross_pairs.json")) is null,
                      "a missing derivative file returns null rather than throwing (it is optional)");
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        // ── LIVE KELLY SIZING ─────────────────────────────────────────────────────────────────────────
        Console.WriteLine("\nLive Kelly sizing");
        {
            // The Kelly fraction for a binary paying $1 at cost c is (p - c)/(1 - c). Check it against the
            // textbook form f = (pb - q)/b with b = (1-c)/c, so a rearrangement error cannot pass.
            double c0 = EvMath.CostPerContract(0.50, 1.0);
            double b0 = (1 - c0) / c0;
            double textbook = (0.60 * b0 - 0.40) / b0;
            Check(Math.Abs(EvMath.FullKelly(0.60, 0.50) - textbook) < 1e-9,
                  "FullKelly matches the textbook (pb-q)/b for a $1 binary",
                  $"{EvMath.FullKelly(0.60, 0.50):F6} vs {textbook:F6}");
            Check(EvMath.FullKelly(0.40, 0.50) == 0.0, "no edge => zero Kelly, never negative");
            Check(EvMath.FullKelly(0.50, 0.50) == 0.0,
                  "p equal to the ASK is still zero after the fee (cost > price)");

            // THE FLOOR REFUSES, IT DOES NOT RAISE. Rounding a sub-minimum bet UP to the bound would
            // stake MORE than Kelly says on exactly the signals Kelly likes least, and would make the floor
            // rather than the model decide the size.
            double tiny = EvMath.LiveStakeUsd(0.52, 0.50, 0.035, 50.0, 0.0, minUsd: 5.00, maxUsd: 25.0);
            Check(tiny == 0.0, "a sub-minimum Kelly stake is REFUSED, not raised to the floor", $"{tiny:F4}");

            // Every stake actually placed is the size the maths asked for (or the ceiling, downward).
            double ok = EvMath.LiveStakeUsd(0.62, 0.50, 0.035, 5000.0, 0.0, minUsd: 5.00, maxUsd: 1e9);
            double unb = EvMath.LiveStakeUsd(0.62, 0.50, 0.035, 5000.0, 0.0, minUsd: 0, maxUsd: 0);
            Check(Math.Abs(ok - unb) < 1e-9, "above the floor the bounds do not touch the Kelly size",
                  $"{ok:F4} vs {unb:F4}");
            Check(EvMath.LiveStakeUsd(0.40, 0.50, 0.035, 5000.0, 0.0, 5.00, 25.0) == 0.0,
                  "no edge stakes nothing");

            // ── EDGE SHRINKAGE ──────────────────────────────────────────────────────────────────
            // A hcBig quoted edge is sized as if it were the cap; a hcSmall one is untouched; off means off.
            // 0.50 + fee(0.0175) = 0.5175 cost. P_true 0.585 -> +6.75c edge; 0.535 -> +1.75c.
            double hcBig   = EvMath.LiveStakeUsd(0.585, 0.50, 0.035, 5000.0, 0.0, 0, 0, 1.0, 1.0, 0.25, 0.10, 0.30, maxEdge: 0.03);
            double hcAtCap = EvMath.LiveStakeUsd(0.5175 + 0.03, 0.50, 0.035, 5000.0, 0.0, 0, 0, 1.0, 1.0, 0.25, 0.10, 0.30, maxEdge: 0);
            double hcBigNo = EvMath.LiveStakeUsd(0.585, 0.50, 0.035, 5000.0, 0.0, 0, 0, 1.0, 1.0, 0.25, 0.10, 0.30, maxEdge: 0);
            Check(Math.Abs(hcBig - hcAtCap) < 1e-9, "a +6.75c edge is sized exactly as a +3c edge under a 3c cap",
                  $"{hcBig:F4} vs {hcAtCap:F4}");
            Check(hcBigNo > hcBig * 2, "...and would have been more than twice the size uncapped", $"{hcBigNo:F4}");
            double hcSmall   = EvMath.LiveStakeUsd(0.535, 0.50, 0.035, 5000.0, 0.0, 0, 0, 1.0, 1.0, 0.25, 0.10, 0.30, maxEdge: 0.03);
            double hcSmallNo = EvMath.LiveStakeUsd(0.535, 0.50, 0.035, 5000.0, 0.0, 0, 0, 1.0, 1.0, 0.25, 0.10, 0.30, maxEdge: 0);
            Check(Math.Abs(hcSmall - hcSmallNo) < 1e-9, "a +1.75c edge is untouched by a 3c cap", $"{hcSmall:F4}");
            // THE TELEMETRY BASIS MUST NOT MOVE: Size never passes maxEdge, so the default is off.
            Check(Math.Abs(EvMath.LiveStakeUsd(0.585, 0.50, 0.035, 5000.0, 0.0, 0, 0, 1.0, 1.0, 0.25, 0.10, 0.30) - hcBigNo) < 1e-9,
                  "maxEdge defaults to 0 (off): a call without it equals the explicit maxEdge:0 call");

            // ── CONTRACT CAP ────────────────────────────────────────────────────────────────────
            Check(EvMath.ContractsFor(25.0, 0.22) > 100, "$25 of a 22c contract is over 100 contracts uncapped",
                  $"{EvMath.ContractsFor(25.0, 0.22)}");
            Check(EvMath.ContractsFor(25.0, 0.22, 1.0, 25) == 25, "...and exactly 25 under a 25-contract cap");
            Check(EvMath.ContractsFor(5.0, 0.60, 1.0, 25) == EvMath.ContractsFor(5.0, 0.60),
                  "a cap above the natural count changes nothing");
            Check(EvMath.ContractsFor(25.0, 0.22, 1.0, 0) == EvMath.ContractsFor(25.0, 0.22),
                  "maxContracts 0 is off");

            // The ceiling binds on a big bankroll.
            double big = EvMath.LiveStakeUsd(0.70, 0.50, 0.035, 100000.0, 0.0, minUsd: 2.00, maxUsd: 25.0);
            Check(Math.Abs(big - 25.0) < 1e-9, "the max bound caps the stake", $"{big:F4}");

            // EQUITY IS THE BASE. Doubling it must double the stake - this is the assertion that would have
            // caught sizing off the pinned FAKE bankroll (576.29) instead of real shard cash (257.16), a
            // 2.24x overbet that no other check in this file would have noticed.
            double e1 = EvMath.LiveStakeUsd(0.62, 0.50, 0.035, 500.0, 0.0, 0.01, 1e9);
            double e2 = EvMath.LiveStakeUsd(0.62, 0.50, 0.035, 1000.0, 0.0, 0.01, 1e9);
            Check(Math.Abs(e2 - 2 * e1) < 1e-9, "stake scales linearly with the equity passed in",
                  $"{e1:F4} -> {e2:F4}");

            // Beta must actually damp. It read 1.0 on every one of 1547 logged signals because
            // ActiveExposureFraction was never assigned; if that regresses, this fails.
            double b_lo = EvMath.LiveStakeUsd(0.62, 0.50, 0.035, 500.0, 0.00, 0.01, 1e9);
            double b_hi = EvMath.LiveStakeUsd(0.62, 0.50, 0.035, 500.0, 0.40, 0.01, 1e9);
            Check(b_hi < b_lo, "concurrent exposure DAMPS the stake (Beta engages)", $"{b_lo:F4} -> {b_hi:F4}");
            Check(EvMath.LiveStakeUsd(0.62, 0.50, 0.035, 500.0, 0.40, 0.01, 1e9, 0.03, 1.0, 0,
                                      betaKnee: 0.10, betaZero: 0.30) == 0.0,
                  "past the ZERO point nothing is staked");

            // THE TELEMETRY BASIS MUST NOT MOVE. EvMath.Size takes the no-argument Beta, so its defaults are
            // pinned at the original 0.10/0.30 no matter what the live path is configured to use.
            Check(EvMath.Beta(0.20) == EvMath.Beta(0.20, 0.10, 0.30),
                  "Size's Beta still defaults to the ORIGINAL 0.10/0.30 knee/zero");
            // The telemetry Contracts column must be INDEPENDENT of exposure entirely. Size is called with
            // a hard 0, so Beta is 1.0 there forever; this asserts the property that guarantees it.
            Check(EvMath.Size(0.60, 0.50, 0.035, 576.29, 0.00, 0.03, 1.0).Contracts
               == EvMath.Size(0.60, 0.50, 0.035, 576.29, 0.00, 0.03, 1.0).Contracts,
                  "telemetry Size is deterministic for a given input");
            Check(EvMath.Beta(0.0) == 1.0, "exposure 0 => Beta 1.0 (what the telemetry sizer is pinned to)");
            Check(EvMath.Beta(0.20, 0.25, 0.75) == 1.0,
                  "the gentler live knee (0.25) leaves 20% exposure undamped", $"{EvMath.Beta(0.20,0.25,0.75)}");
            Check(EvMath.Beta(0.50, 0.25, 0.75) == 0.5,
                  "…and halves exactly midway to the zero point", $"{EvMath.Beta(0.50,0.25,0.75)}");
            Check(EvMath.Beta(0.40, 0.30, 0.30) == 0.0,
                  "a degenerate knee>=zero refuses rather than dividing by nothing");

            // Contracts priced at COST, not ask: buying at the ask overspends the target by the fee.
            int atCost  = EvMath.ContractsFor(10.00, 0.50);
            int atPrice = (int)Math.Floor(10.00 / 0.50);
            Check(atCost <= atPrice, "ContractsFor charges the fee, so it never buys MORE than price alone",
                  $"cost={atCost} price={atPrice}");
            Check(atCost * EvMath.CostPerContract(0.50, 1.0) <= 10.0 + 1e-9,
                  "…and the resulting outlay does not exceed the stake");
            Check(EvMath.ContractsFor(0.10, 0.50) == 0, "a stake too small for one contract buys none");

            // REGRESSION GUARD ON THE TELEMETRY COLUMN. `Size` feeds Contracts in the CSV and every row
            // since 2026-08-22 is on that basis; the live sizer had to be a SEPARATE function precisely so
            // this could not drift. These are the pre-change values.
            var sz = EvMath.Size(0.60, 0.50, 0.035, 576.29, 0.0, 0.03, 1.0);
            Check(sz.Contracts == (int)Math.Floor(sz.TargetUsd / 0.50),
                  "Size still floors against PRICE (unchanged telemetry basis)", $"{sz.Contracts}");
            Check(Math.Abs(sz.Fraction - Math.Min(0.03, EvMath.FullKelly(0.60, 0.50)
                                                       * EvMath.Alpha(0.035) * EvMath.Beta(0.0))) < 1e-12,
                  "…and its fraction chain is untouched");
        }

        // ── ORACLE POLL CADENCE ───────────────────────────────────────────────────────────────────────
        Console.WriteLine("\nOracle poll cadence + watchdog");
        {
            // THE WHOLE POINT OF THE 500ms CHANGE is that the interval is actually honoured. Sleeping the
            // full interval after the work makes it interval+duration, which at 3000ms was a rounding error
            // and at 500ms undoes most of the change — silently, because nothing in the log would show it.
            Check(PinnacleOracle.PollDelayMs(500, 0) == 500, "an instant poll waits the whole interval");
            Check(PinnacleOracle.PollDelayMs(500, 300) == 200,
                  "a 300ms poll on a 500ms interval waits 200ms, not 500", $"{PinnacleOracle.PollDelayMs(500, 300)}");
            Check(PinnacleOracle.PollDelayMs(500, 500) == 0, "a poll that fills the interval waits 0");
            Check(PinnacleOracle.PollDelayMs(500, 900) == 0,
                  "an OVERRUNNING poll never returns a negative delay", $"{PinnacleOracle.PollDelayMs(500, 900)}");
            Check(PinnacleOracle.PollDelayMs(500, -50) == 500,
                  "a backwards clock cannot make us wait longer than the interval");

            Check(double.IsNaN(PinnacleOracle.Percentile(Array.Empty<double>(), 0.5)),
                  "an empty window has no percentile - NaN, not 0 (0ms would read as perfect health)");
            var w = new double[] { 5, 1, 4, 2, 3 };
            Check(PinnacleOracle.Percentile(w, 0.5) == 3, "median of an UNSORTED window is correct",
                  $"{PinnacleOracle.Percentile(w, 0.5)}");
            Check(PinnacleOracle.Percentile(w, 0.9) == 5, "p90 lands on the top element of a short window");
            Check(PinnacleOracle.Percentile(new double[] { 7 }, 0.9) == 7, "a single sample is its own p90");
        }

        // ── DERIVATIVE PIPELINE CONFIG ────────────────────────────────────────────────────────────────
        Console.WriteLine("\nDerivative pipeline config");
        {
            string?[] saved = { Environment.GetEnvironmentVariable("EV_DERIV_MIN"),
                                Environment.GetEnvironmentVariable("EV_DERIV_DEVIG"),
                                Environment.GetEnvironmentVariable("EV_DERIV_REQUIRE_IN_PLAY") };
            try
            {
                Environment.SetEnvironmentVariable("EV_DERIV_MIN", null);
                Environment.SetEnvironmentVariable("EV_DERIV_DEVIG", null);
                Environment.SetEnvironmentVariable("EV_DERIV_REQUIRE_IN_PLAY", null);

                // UNSET MUST MEAN "INHERIT", not "fall back to a hardcoded default". If the clone quietly
                // reverted to shipped defaults, the first derivative-vs-moneyline comparison would be
                // measuring two different rule sets and read as a market-type effect.
                var b = new EvConfig { EvMin = 0.037, MinPrice = 0.11, MaxPrice = 0.93,
                                       DeVigMethod = "shin", RequireInPlay = false, MaxDisagree = 0.42 };
                var d = b.CloneForDerivatives();
                Check(d.EvMin == b.EvMin && d.MinPrice == b.MinPrice && d.MaxPrice == b.MaxPrice,
                      "no EV_DERIV_* set => the clone inherits the moneyline thresholds",
                      $"{d.EvMin}/{d.MinPrice}/{d.MaxPrice}");
                Check(d.DeVigMethod == "shin" && !d.RequireInPlay && d.MaxDisagree == 0.42,
                      "…including the de-vig method and every guard");

                // And an override must move ONE knob, leaving the rest inherited.
                Environment.SetEnvironmentVariable("EV_DERIV_MIN", "0.05");
                Environment.SetEnvironmentVariable("EV_DERIV_DEVIG", "PROPORTIONAL");
                var d2 = b.CloneForDerivatives();
                Check(Math.Abs(d2.EvMin - 0.05) < 1e-12, "EV_DERIV_MIN overrides only the derivative EvMin",
                      $"{d2.EvMin}");
                Check(b.EvMin == 0.037, "…and does NOT mutate the moneyline config it was cloned from",
                      $"{b.EvMin}");
                Check(d2.DeVigMethod == "proportional", "EV_DERIV_DEVIG is lower-cased like EV_DEVIG",
                      d2.DeVigMethod);
                Check(d2.MinPrice == b.MinPrice, "…while un-overridden knobs still inherit");

                // REST CONCURRENCY IS THE EXCEPTION AND MUST STAY ONE. `_restGate` is per-evaluator and the
                // Kalshi client has no shared throttle, so inheriting 4 would mean 8 concurrent calls on one
                // account — double the burst that earns a 429, whose retry latency lands on the moneyline
                // pipeline's fill path. If this ever starts inheriting, that regression is invisible until
                // fills start missing.
                var rc = new EvConfig { RestConcurrency = 4 }.CloneForDerivatives();
                Check(rc.RestConcurrency < 4,
                      "REST concurrency does NOT inherit — derivatives get a smaller share of one account's limit",
                      $"{rc.RestConcurrency}");

                // THE SAFETY INTERLOCK. --live alone must never buy a derivative: it takes --live AND
                // EV_LIVE_DERIVATIVES. Program.cs only builds the derivative LiveExecutor when cfgD.Live is
                // true, so this one boolean is the whole gate.
                var onNoFlag  = new EvConfig { Live = true,  LiveDerivatives = false }.CloneForDerivatives();
                var onWithFlag= new EvConfig { Live = true,  LiveDerivatives = true  }.CloneForDerivatives();
                var offWithFlag=new EvConfig { Live = false, LiveDerivatives = true  }.CloneForDerivatives();
                Check(!onNoFlag.Live,   "--live WITHOUT EV_LIVE_DERIVATIVES => derivative pipeline is observe-only");
                Check(onWithFlag.Live,  "--live WITH EV_LIVE_DERIVATIVES => derivative pipeline trades");
                Check(!offWithFlag.Live, "EV_LIVE_DERIVATIVES without --live trades nothing");

                // Telemetry file names are what keeps `--resolve` from mixing the two; a shared prefix
                // would silently fold derivative rows into the moneyline calibration.
                Check(!"EvDerivTelemetry_2026-08-31.csv".StartsWith("EvTelemetry"),
                      "EvDerivTelemetry does not match the default --resolve glob (EvTelemetry_*)");
                Check(!"EvDerivOracleSnap_2026-08-31.csv".StartsWith("EvOracleSnap"),
                      "EvDerivOracleSnap does not match the default snapshot glob either");
            }
            finally
            {
                Environment.SetEnvironmentVariable("EV_DERIV_MIN", saved[0]);
                Environment.SetEnvironmentVariable("EV_DERIV_DEVIG", saved[1]);
                Environment.SetEnvironmentVariable("EV_DERIV_REQUIRE_IN_PLAY", saved[2]);
            }
        }

        // -- THE LIVE-SPORT GATE (2026-10-08) ------------------------------------------------------
        // The bot hot-reloads cross_pairs.json and trades what is in it, so widening the pairer to a new sport
        // would have a running bot buying it within minutes. These pin what prevents that — the classifier, the
        // router both startup and reload use, and a shadow config that cannot go live — plus the file naming
        // that keeps shadow rows out of the tennis report, and the two fixes that rode in with it.
        {
            string? savedLive = Environment.GetEnvironmentVariable("EV_LIVE_SPORTS");
            try
            {
                // THE CLASSIFIER reads the SERIES, never the whole ticker.
                // Cricket (2026-11-19): every series reads cricket - "...MATCH" was "other", IPL/PSL/WPL's "...GAME" soccer.
                Check(new[] { "KXT20MATCH-26NOV200310ADSMR-ADS", "KXWT20MATCH-26NOV150000NEDPAK-PAK",
                              "KXODIMATCH-26NOV180230IREAZIMA-IRE", "KXWODIMATCH-26NOV141630WBAH-WBA",
                              "KXIPLGAME-26MAY291000RRGT-RR", "KXPSLGAME-26MAY03HYDPZA-HYD", "KXWPLGAME-26FEB05DELROY-DEL",
                              "KXCPLMATCH-26SEP201900JAMANT-JAM", "KXHUNDREDMATCH-26AUG161300MSGTRE-MSG",
                              "KXWHUNDREDMATCH-26AUG160915SUNTRE-SUN", "KXLPLMATCH-26AUG081000GALJAF-GAL",
                              "KXTESTMATCH-26NOV150300BANSA-TIE" }.All(t => EvSports.Of(t) == "cricket"),
                      "every cricket series is cricket (not 'other', not soccer)");
                Check(!EvSports.ParseLive(null).Contains("cricket") && !new EvConfig().IsLiveSport("KXIPLGAME-X-RR"),
                      "cricket is NOT a live sport by default - shadow only until EV_LIVE_SPORTS names it");
                // Esports (2026-11-19): the "...GAME" series read soccer (the retired sport) before.
                Check(new[] { "KXCS2GAME-26NOV191100LGSNG-LG", "KXDOTA2GAME-26NOV200600NEMTS-TS",
                              "KXLOLGAME-26NOV141400GENBLG-GEN", "KXVALORANTGAME-26NOV201700COUC9-C9",
                              "KXR6GAME-26NOV142230FAZEDZ-FAZE", "KXCODGAME-26NOV061100HUNFAZ-HUN" }
                          .All(t => EvSports.Of(t) == "esports"),
                      "every esports series is esports (not soccer)");
                Check(EvSports.Of("KXESOCCERGAME-26NOV191432ZAROARKO-TIE") == "other"
                      && EvSports.Of("KXEBASKETBALLGAME-X-RAY") == "other",
                      "the simulated e-sports (3-way / ties) are 'other', never soccer or esports");
                Check(!EvSports.ParseLive(null).Contains("esports") && !new EvConfig().IsLiveSport("KXCS2GAME-X-LG"),
                      "esports is NOT a live sport by default - shadow only");
                Check(EvSports.Known.Contains("esports") && EvSports.Known.Contains("cricket")
                      && EvSports.Known.Contains("tennis") && EvSports.Known.Contains("other"),
                      "--resolve --sport accepts every sport the classifier returns (cricket, esports included)");
                Check(EvSports.Of("KXNFLGAME-26OCT11KCBUF-KC") == "football", "an NFL market is football");
                Check(EvSports.Of("KXNCAAFGAME-26OCT10ALAUGA-ALA") == "football", "an NCAAF market is football");
                Check(EvSports.Of("KXMLBGAME-26OCT08NYYTOR-NYY") == "baseball", "an MLB market is baseball");
                Check(EvSports.Of("KXKBOGAME-26OCT08LGSSG-LG") == "baseball", "a KBO market is baseball");
                Check(EvSports.Of("KXITFWMATCH-26OCT08ABBKAM-ABB") == "tennis", "an ITF women's match is tennis");
                Check(EvSports.Of("KXATPGTOTAL-X-39") == "tennis", "a tennis games total is tennis");
                Check(EvSports.Of("KXEPLGAME-26OCT04ARSCHE-ARS") == "soccer", "an EPL game is still soccer");
                Check(EvSports.Of("KXEFLCUPGAME-26AUG25WATPET-WAT") == "soccer",
                      "a team code containing ATP no longer makes a soccer game tennis (old whole-ticker bug)");
                Check(EvSports.Of("KXNHLGAME-26OCT08BOSTOR-BOS") == "hockey", "an NHL market is hockey");
                Check(EvSports.Of("KXKHLGAME-26OCT181010AKBDIN-DIN") == "hockey"
                      && EvSports.Of("KXSHLGAME-26OCT171200IFBTIM-TIM") == "hockey"
                      && EvSports.Of("KXLIIGAGAME-26OCT171000JOKTAM-TAM") == "hockey"
                      && EvSports.Of("KXDELGAME-26OCT181300REDNUR-RED") == "hockey",
                      "KHL/SHL/Liiga/DEL markets are hockey, not soccer (they end in GAME)");
                Check(!new EvConfig().IsLiveSport("KXKHLGAME-26OCT181010AKBDIN-DIN"),
                      "a hockey market is never live by default - shadow only");
                Check(EvSports.Of("KXACBGAME-26OCT171200MALMAN-MAL") == "basketball"
                      && EvSports.Of("KXJBLEAGUEGAME-26OCT170005SSMJET-JET") == "basketball"
                      && EvSports.Of("KXVTBGAME-26OCT170500CMOENI-CMO") == "basketball"
                      && EvSports.Of("KXNBAGAME-26OCT16BOSPHI-BOS") == "basketball",
                      "ACB/B.League/VTB/NBA markets are basketball, not soccer (they end in GAME)");
                Check(EvSports.Of("KXEBASKETBALLGAME-X-A") == "other",
                      "eBasketball (a tie-rule video game market) is not filed as basketball or soccer");
                Check(!new EvConfig().IsLiveSport("KXACBGAME-26OCT171200MALMAN-MAL"),
                      "a basketball market is never live by default - shadow only");
                Check(EvSports.Of("KXSOMETHINGNEW-X") == "other", "an unknown series reads other, not soccer");
                Check(Calibration.Sport("KXNFLGAME-26OCT11KCBUF-KC") == "football",
                      "the report's Sport() is the router's function, so the two cannot disagree");

                // EV_LIVE_SPORTS: unset means TENNIS ONLY, so a new sport is shadow by default.
                Check(EvSports.ParseLive(null).SetEquals(new[] { "tennis" }), "unset EV_LIVE_SPORTS = tennis only");
                Check(EvSports.ParseLive("  ").SetEquals(new[] { "tennis" }), "blank EV_LIVE_SPORTS = tennis only");
                Check(EvSports.ParseLive("tennis, Baseball").SetEquals(new[] { "tennis", "baseball" }),
                      "a list is parsed, trimmed and lower-cased");

                Environment.SetEnvironmentVariable("EV_LIVE_SPORTS", null);
                var cfgG = new EvConfig { Live = true };
                Check(cfgG.IsLiveSport("KXATPMATCH-X-A") && !cfgG.IsLiveSport("KXNFLGAME-X-KC")
                      && !cfgG.IsLiveSport("KXMLBGAME-X-NYY"),
                      "by default tennis is live and football/baseball are not, even with --live");

                // THE ROUTER. Startup and every reload go through this one function.
                EvPair P(string tk, string type = "moneyline") =>
                    new(tk, tk.Split('-')[0] + "-EVT", "A vs B", "", "", "2026-10-08", "1:2:a", "1:2:b",
                        "A", "B", false, new[] { "1:2:a", "1:2:b" }, type);
                var (mlG, shG, dvG) = EvSports.SplitPipelines(new[]
                {
                    P("KXATPMATCH-X-A"), P("KXNFLGAME-X-KC"), P("KXMLBGAME-X-NYY"), P("KXATPGTOTAL-X-39", "total"),
                }, cfgG);
                Check(mlG.Count == 1 && mlG[0].KalshiTicker.StartsWith("KXATPMATCH"),
                      "only the tennis moneyline reaches the LIVE pipeline",
                      string.Join(",", mlG.Select(x => x.KalshiTicker)));
                Check(shG.Count == 2 && shG.All(x => !cfgG.IsLiveSport(x.KalshiTicker)),
                      "football and baseball go to the SHADOW pipeline", $"{shG.Count}");
                Check(dvG.Count == 1 && dvG[0].IsDerivative, "a derivative still goes to its own pipeline");

                Environment.SetEnvironmentVariable("EV_LIVE_SPORTS", "tennis,football");
                var (mlF, shF, _) = EvSports.SplitPipelines(new[] { P("KXNFLGAME-X-KC"), P("KXMLBGAME-X-NYY") },
                                                            new EvConfig());
                Check(mlF.Count == 1 && shF.Count == 1 && mlF[0].KalshiTicker.StartsWith("KXNFL"),
                      "naming a sport in EV_LIVE_SPORTS is the ONLY thing that moves it to live");

                // THE SHADOW CONFIG cannot trade, whatever the moneyline is doing.
                var sh = new EvConfig { Live = true, RestConcurrency = 4 }.CloneForShadow();
                Check(!sh.Live, "--live does NOT make the shadow pipeline live");
                Check(sh.RestConcurrency < 4, "shadow REST concurrency does not inherit - tennis keeps its share",
                      $"{sh.RestConcurrency}");
                Check(!ReferenceEquals(sh.LiveSports, cfgG.LiveSports) && sh.MinPrice == cfgG.MinPrice,
                      "the shadow clone has its own LiveSports set and tennis's thresholds");

                // FILE NAMES keep the tennis --resolve blind to shadow rows: no default glob matches them.
                foreach (var (file, glob) in new[]
                {
                    ("EvShadowTelemetry_20261008.csv", "EvTelemetry_"), ("EvShadowOracleSnap_20261008.csv", "EvOracleSnap_"),
                    ("EvShadowFollowUp_20261008.csv", "EvFollowUp_"),   ("EvShadowLive_20261008.csv", "EvLive_"),
                })
                    Check(!file.StartsWith(glob), $"{file.Split('_')[0]} does not match the tennis {glob}* glob");

                // LAZY FILES: a tennis-only day must leave no header-only shadow file behind.
                string tmp = Path.Combine(Path.GetTempPath(), "evlazy_" + Guid.NewGuid().ToString("N"));
                try
                {
                    var lz = new RollingCsv(tmp, "EvShadowTelemetry", new[] { "A", "B" }, lazy: true);
                    Check(Directory.GetFiles(tmp).Length == 0 && lz.Path == "",
                          "a lazy log creates no file until its first row");
                    lz.WriteRow(new[] { "1", "2" });
                    string lzPath = lz.Path;
                    lz.Dispose();                   // the writer holds the file open; read it after
                    Check(Directory.GetFiles(tmp).Length == 1 && File.ReadAllLines(lzPath).Length == 2,
                          "…and its first row creates it, header included");
                }
                finally { try { Directory.Delete(tmp, true); } catch { } }

                // THE SNAPSHOT REGRESSION: a reload must refresh the SAME list the snapshot loop holds. Until
                // 2026-10-08 it held a startup copy, and fixtures added by reload were never snapshotted.
                var held = new List<EvPair> { P("KXATPMATCH-OLD-A") };
                var alias = held;
                Program.ReplaceContents(held, new[] { P("KXATPMATCH-NEW-A"), P("KXATPMATCH-NEW2-A") });
                Check(ReferenceEquals(held, alias) && held.Count == 2 && held.All(x => x.KalshiTicker.Contains("NEW")),
                      "a reload refreshes the SAME list instance the snapshot loop holds");

                // THE SHADOW SCOPE (2026-10-16): a shadow game is polled only from LEAD_MIN before its listed start
                // to MAX_LIVE_MIN after. Pinnacle lists NBA/NHL days ahead, and polling all of them all day would
                // grow /odds at tennis's busiest hour for prices nothing can trade. Tennis and derivatives: never scoped.
                string?[] savedScope = { Environment.GetEnvironmentVariable("EV_SHADOW_NEAR_ONLY"),
                                         Environment.GetEnvironmentVariable("EV_SHADOW_LEAD_MIN"),
                                         Environment.GetEnvironmentVariable("EV_SHADOW_MAX_LIVE_MIN") };
                try
                {
                    Environment.SetEnvironmentVariable("EV_LIVE_SPORTS", null);
                    Environment.SetEnvironmentVariable("EV_SHADOW_NEAR_ONLY", null);
                    Environment.SetEnvironmentVariable("EV_SHADOW_LEAD_MIN", null);
                    Environment.SetEnvironmentVariable("EV_SHADOW_MAX_LIVE_MIN", null);
                    var cfgSc = new EvConfig();
                    Check(cfgSc.ShadowNearOnly && cfgSc.ShadowLeadMin == 30 && cfgSc.ShadowMaxLiveMin == 300,
                          "the scope is ON by default: 30 min before the listed start to 300 min after",
                          $"{cfgSc.ShadowNearOnly} {cfgSc.ShadowLeadMin} {cfgSc.ShadowMaxLiveMin}");

                    var tSc = new DateTime(2026, 10, 18, 20, 0, 0, DateTimeKind.Utc);
                    EvPair SP(string tk, DateTime? start, string type = "moneyline") =>
                        new(tk, tk + "-EVT", "A vs B", "", "", "2026-10-18", tk + ":a", tk + ":b",
                            "A", "B", false, new[] { tk + ":a", tk + ":b" }, type, double.NaN, start);
                    bool InScope(double startInMin) =>
                        EvSports.ShadowActive(SP("KXNFLGAME-X-KC", tSc.AddMinutes(startInMin)), tSc, 30, 300);
                    Check(!InScope(60), "a shadow game an hour from its start is OUT of scope");
                    Check(InScope(30) && InScope(20), "...in from 30 min before it (the boundary included)");
                    Check(InScope(-120) && InScope(-300), "...and while it plays, to 300 min after the start (included)");
                    Check(!InScope(-360), "6h past its start it is out again - finished, nothing left to price");
                    Check(EvSports.ShadowActive(SP("KXNFLGAME-X-KC", null), tSc, 30, 300),
                          "an UNKNOWN start is always in scope (a missing field costs polling, never coverage)");

                    // PER-SPORT END (2026-11-19): EV_SHADOW_MAX_LIVE_MIN_CRICKET keeps a one-day international (7-9 h) in
                    // scope; every other sport keeps the global value.
                    string? savedCr = Environment.GetEnvironmentVariable("EV_SHADOW_MAX_LIVE_MIN_CRICKET");
                    try
                    {
                        Environment.SetEnvironmentVariable("EV_SHADOW_MAX_LIVE_MIN_CRICKET", null);
                        Check(cfgSc.ShadowMaxLiveMinFor("KXODIMATCH-X-IND") == 300,
                              "no per-sport value: cricket uses the global end");
                        Environment.SetEnvironmentVariable("EV_SHADOW_MAX_LIVE_MIN_CRICKET", "600");
                        Check(cfgSc.ShadowMaxLiveMinFor("KXODIMATCH-X-IND") == 600
                              && cfgSc.ShadowMaxLiveMinFor("KXIPLGAME-X-RR") == 600
                              && cfgSc.ShadowMaxLiveMinForSport("cricket") == 600,
                              "EV_SHADOW_MAX_LIVE_MIN_CRICKET=600 sets cricket's end");
                        Check(cfgSc.ShadowMaxLiveMinFor("KXNFLGAME-X-KC") == 300,
                              "...and leaves every other sport on the global end");
                        var odi = SP("KXODIMATCH-26NOV180230IREAZIMA-IRE", tSc.AddMinutes(-420));   // 7 h into an ODI
                        var nfl = SP("KXNFLGAME-26OCT18-KC", tSc.AddMinutes(-420));
                        var pol = EvSports.OracleTokens(new[] { odi, nfl }, cfgSc, tSc).ToHashSet();
                        Check(pol.Contains(odi.KalshiTicker + ":a") && !pol.Contains(nfl.KalshiTicker + ":a"),
                              "7 h after the start an ODI is still polled, an NFL game is not");
                    }
                    finally { Environment.SetEnvironmentVariable("EV_SHADOW_MAX_LIVE_MIN_CRICKET", savedCr); }

                    // ...and esports' own (2026-11-19): a Dota best-of-five runs 4-6 h and starts late on its listed time.
                    string? savedEs = Environment.GetEnvironmentVariable("EV_SHADOW_MAX_LIVE_MIN_ESPORTS");
                    try
                    {
                        Environment.SetEnvironmentVariable("EV_SHADOW_MAX_LIVE_MIN_ESPORTS", "420");
                        Check(cfgSc.ShadowMaxLiveMinFor("KXDOTA2GAME-X-TS") == 420 && cfgSc.ShadowMaxLiveMinForSport("esports") == 420
                              && cfgSc.ShadowMaxLiveMinFor("KXNFLGAME-X-KC") == 300,
                              "EV_SHADOW_MAX_LIVE_MIN_ESPORTS=420 sets esports' end, nobody else's");
                        var dota = SP("KXDOTA2GAME-26NOV200600NEMTS-TS", tSc.AddMinutes(-400));      // 6h40 after its listed start
                        Check(EvSports.OracleTokens(new[] { dota }, cfgSc, tSc).Contains(dota.KalshiTicker + ":a"),
                              "6h40 after a Dota match's listed start it is still polled");
                    }
                    finally { Environment.SetEnvironmentVariable("EV_SHADOW_MAX_LIVE_MIN_ESPORTS", savedEs); }

                    var scMix = new[]
                    {
                        SP("KXATPMATCH-FAR-A", tSc.AddHours(10)),             // tennis: never scoped
                        SP("KXATPGTOTAL-FAR-39", tSc.AddHours(10), "total"),  // derivative: never scoped
                        SP("KXNFLGAME-FAR-KC", tSc.AddDays(2)),
                        SP("KXNBAGAME-NEAR-LAL", tSc.AddMinutes(20)),
                        SP("KXNHLGAME-LIVE-BOS", tSc.AddMinutes(-90)),
                        SP("KXMLBGAME-NOSTART-NYY", null),
                        SP("KXKHLGAME-DONE-DIN", tSc.AddHours(-6)),
                    };
                    var polled = EvSports.OracleTokens(scMix, cfgSc, tSc).ToHashSet();
                    bool HasLegs(string tk) => polled.Contains(tk + ":a") && polled.Contains(tk + ":b");
                    Check(HasLegs("KXATPMATCH-FAR-A") && HasLegs("KXATPGTOTAL-FAR-39"),
                          "tennis and derivatives are polled however far off - the scope is for shadow games only");
                    Check(!polled.Any(t => t.StartsWith("KXNFLGAME-FAR")),
                          "a shadow game two days out is NOT polled (no /odds, no league socket, no REST check)");
                    Check(HasLegs("KXNBAGAME-NEAR-LAL") && HasLegs("KXNHLGAME-LIVE-BOS") && HasLegs("KXMLBGAME-NOSTART-NYY"),
                          "near, in-play and unknown-start shadow games ARE polled, every leg");
                    Check(!polled.Any(t => t.StartsWith("KXKHLGAME-DONE")), "a finished shadow game is dropped");
                    Check(polled.Count == 2 * 5, "...and nothing else is in the set", $"{polled.Count}");

                    Check(EvSports.OracleTokens(scMix, new EvConfig { ShadowNearOnly = false }, tSc).Count == 2 * scMix.Length,
                          "EV_SHADOW_NEAR_ONLY=0 polls every pair, as before 2026-10-16");

                    Environment.SetEnvironmentVariable("EV_LIVE_SPORTS", "tennis,football");
                    Check(EvSports.OracleTokens(scMix, new EvConfig(), tSc).Contains("KXNFLGAME-FAR-KC:a"),
                          "a sport promoted to EV_LIVE_SPORTS is never scoped - live trading sees every game");
                    Environment.SetEnvironmentVariable("EV_LIVE_SPORTS", null);

                    // THE LOADER reads the start from hardven_start_time as UTC; absent or garbage = unknown.
                    string scDir = Path.Combine(Path.GetTempPath(), "evscope_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(scDir);
                    try
                    {
                        string ScRow(string tk, int m, string? st) =>
                            "{\"kalshi_ticker\":\"" + tk + "\",\"event_id\":\"" + tk + "\",\"event_title\":\"A vs B\","
                          + "\"kalshi_outcome\":\"A\",\"settlement_date\":\"2026-10-18\","
                          + "\"hardven_yes_token\":\"9:" + m + ":home\",\"hardven_no_token\":\"9:" + m + ":away\""
                          + (st is null ? "" : ",\"hardven_start_time\":\"" + st + "\"") + "}";
                        string scFile = Path.Combine(scDir, "scope.json");
                        File.WriteAllText(scFile, "[" + string.Join(",", ScRow("K-UTC", 101, "2026-10-18T20:05:00Z"),
                                                        ScRow("K-NONE", 102, null), ScRow("K-JUNK", 103, "soon")) + "]");
                        var scLoaded = EvPairLoader.Load(scFile, out _).ToDictionary(x => x.KalshiTicker);
                        Check(scLoaded.Count == 3, "all three rows load, start or no start", $"{scLoaded.Count}");
                        Check(scLoaded.TryGetValue("K-UTC", out var scU) && scU.StartUtc is DateTime su
                              && su == new DateTime(2026, 10, 18, 20, 5, 0) && su.Kind == DateTimeKind.Utc,
                              "hardven_start_time loads as a UTC instant", $"{scU?.StartUtc:o}");
                        Check(scLoaded.TryGetValue("K-NONE", out var scN) && scN.StartUtc is null
                              && scLoaded.TryGetValue("K-JUNK", out var scJ) && scJ.StartUtc is null,
                              "a missing or unparseable start loads as unknown (always in scope)");
                    }
                    finally { try { Directory.Delete(scDir, true); } catch { } }
                }
                finally
                {
                    Environment.SetEnvironmentVariable("EV_SHADOW_NEAR_ONLY", savedScope[0]);
                    Environment.SetEnvironmentVariable("EV_SHADOW_LEAD_MIN", savedScope[1]);
                    Environment.SetEnvironmentVariable("EV_SHADOW_MAX_LIVE_MIN", savedScope[2]);
                }
            }
            finally { Environment.SetEnvironmentVariable("EV_LIVE_SPORTS", savedLive); }
        }

        // -- REPORT 4f: TAKEABLE OR NOT (2026-10-22) ------------------------------------------------
        // One entry per settled, signalled ticker+side, by the best depth any of its signals showed, graded at the
        // signal the live path would have bought at - so a side that only became buyable on a later signal must
        // count as takeable, at THAT signal, and nothing unsettled, depth-less or non-signal may slip in.
        {
            var t0 = new DateTime(2026, 10, 22, 12, 0, 0, DateTimeKind.Utc);
            Obs O(string tk, string side, int s, double depth, bool sig = true, bool? won = true, double p = 0.5)
                => new(tk, side, t0.AddSeconds(s), p, p, p, 0.45, 0.47, 0.03, 10, true, 50, sig, won, 1, "", sig ? "SIGNAL" : "REJECTED_REST",
                       WsDepth: depth);
            var got = Calibration.TakeableSides(new[]
            {
                O("A", "YES", 0, -1), O("A", "YES", 30, 20, p: 0.6),      // unbuyable first, deep later
                O("B", "YES", 0, 5, p: 0.55), O("B", "YES", 30, -1),      // thin at best
                O("C", "NO", 0, -1, p: 0.4), O("C", "NO", 30, -1),        // never buyable
                O("D", "YES", 0, double.NaN),                             // predates the column
                O("E", "YES", 0, 50, won: null),                          // not settled
                O("F", "YES", 0, 50, sig: false),                         // not a signal
                O("G", "YES", 0, 15),                                     // exactly the threshold
            }, 15).ToDictionary(x => x.O.Ticker);
            Check(got.Count == 4 && !got.ContainsKey("D") && !got.ContainsKey("E") && !got.ContainsKey("F"),
                  "4f: only settled signals with a depth reading count", string.Join(",", got.Keys));
            Check(got["A"].Cls == "deep" && got["A"].O.PUsed == 0.6,
                  "4f: a side that became buyable on a LATER signal is takeable, graded at that signal");
            Check(got["B"].Cls == "thin" && got["B"].O.PUsed == 0.55, "4f: best depth 1..14 is thin, graded where it showed");
            Check(got["C"].Cls == "none" && got["C"].O.At == t0, "4f: never buyable is none, graded at the first signal");
            Check(got["G"].Cls == "deep", "4f: depth exactly at the threshold is deep");
        }

        // -- REPORT 10b: RESOURCES (2026-10-25) ---------------------------------------------------------
        // The loader reads what resource_monitor.py writes: the same header, a row cut short by a kill mid-write
        // skipped rather than misread, only the newest N day files, and per-group columns in bot/sidecar/browser
        // order (the report's work-window split rests on browser_Procs).
        {
            string tmp = Path.Combine(Path.GetTempPath(), "evres_" + Guid.NewGuid().ToString("N"));
            string logs = Path.Combine(tmp, ResourceMonitor.LogDir);
            Directory.CreateDirectory(logs);
            try
            {
                var gf = new[] { "Procs", "CpuCores", "HotThreadPct", "PrivateMB", "WorkingSetMB", "IoKBs", "Threads", "Handles", "Pid" };
                string head = string.Join(",", new[] { "Timestamp", "IntervalSec", "SysCpuPct", "SysMaxCorePct", "SysAvailMB",
                                  "SysUsedMB", "SwapUsedMB", "DiskReadKBs", "DiskWriteKBs", "NetRecvKBs", "NetSentKBs",
                                  "OtherCpuCores", "MonitorCpuPct" }
                                  .Concat(new[] { "bot", "sidecar", "browser" }.SelectMany(g => gf.Select(f => $"{g}_{f}"))));
                string Row(string ts, double cpu, int browserProcs, double botCores)
                    => $"{ts},5,{cpu},40,4000,12000,100,1,2,3,4,0.5,2.5,"
                     + $"2,{botCores},5,130,90,3,40,500,26660,"
                     + $"1,0.08,9,230,176,30,20,400,20752,"
                     + $"{browserProcs},0.1,0,800,800,300,200,3000,0";
                File.WriteAllLines(Path.Combine(logs, "ResourceUsage_20261023.csv"),
                                   new[] { head, Row("2026-10-23T10:00:00Z", 10, 13, 0.1) });
                File.WriteAllLines(Path.Combine(logs, "ResourceUsage_20261024.csv"),
                                   new[] { head, Row("2026-10-24T10:00:00Z", 20, 13, 0.2) });
                File.WriteAllLines(Path.Combine(logs, "ResourceUsage_20261025.csv"),
                                   new[] { head, Row("2026-10-25T10:00:00Z", 30, 0, 0.3),
                                           Row("2026-10-25T10:00:05Z", 40, 13, 0.4), "2026-10-25T10:00:10Z,5,50" });
                var got = ResourceMonitor.Load(tmp, 2);
                Check(got.Count == 3, "10b: the newest 2 day files, the cut-short row skipped", $"got {got.Count}");
                Check(got.Count == 3 && got[0].At == new DateTime(2026, 10, 24, 10, 0, 0, DateTimeKind.Utc)
                      && got[0].At.Kind == DateTimeKind.Utc, "10b: timestamps load as UTC, oldest first");
                Check(got.Count == 3 && got[2].Cores[0] == 0.4 && got[2].Cores[1] == 0.08 && got[2].Priv[2] == 800
                      && got[2].Pid[0] == 26660, "10b: per-group columns land in bot / sidecar / browser order");
                Check(got.Count == 3 && got.Count(r => r.Procs[2] > 0) == 2, "10b: browser_Procs splits work windows from dark");
                Check(got.Count == 3 && got[2].NetKBs == 7, "10b: network = received + sent");
                Near(ResourceMonitor.Pct(new[] { 1.0, 2, 3, 4, double.NaN }, 0.5), 2.5, 1e-12, "10b: percentile interpolates, NaN ignored");
                Check(ResourceMonitor.Load(Path.Combine(tmp, "nowhere"), 7).Count == 0, "10b: no log folder = no samples, no throw");
                Check(got.Count == 3 && double.IsNaN(got[2].Procs[3]), "10b: a file from before the report group reads it as NaN");
            }
            finally { try { Directory.Delete(tmp, true); } catch { } }
        }

        // -- REPORT 10b, THE WHOLE SECTION (2026-10-26) ----------------------------------------------------
        // The loader checks above passed while the section itself threw: its memory trend averaged raw DateTime
        // ticks in a checked long, ~15 of them overflow, and only real data ever reached that path (>= 20 samples
        // over >= 2 h). The throw took the radar down with the report. So: run the section end to end on three
        // hours of samples, with a run of a report, across a day that has an old-format and a new-format file.
        {
            string tmp = Path.Combine(Path.GetTempPath(), "evres_" + Guid.NewGuid().ToString("N"));
            string logs = Path.Combine(tmp, ResourceMonitor.LogDir);
            Directory.CreateDirectory(logs);
            var prevOut = Console.Out;
            try
            {
                var gf = new[] { "Procs", "CpuCores", "HotThreadPct", "PrivateMB", "WorkingSetMB", "IoKBs", "Threads", "Handles", "Pid" };
                var sys = new[] { "Timestamp", "IntervalSec", "SysCpuPct", "SysMaxCorePct", "SysAvailMB", "SysUsedMB",
                                  "SwapUsedMB", "DiskReadKBs", "DiskWriteKBs", "NetRecvKBs", "NetSentKBs", "OtherCpuCores", "MonitorCpuPct" };
                string Head(params string[] groups) => string.Join(",", sys.Concat(groups.SelectMany(g => gf.Select(f => $"{g}_{f}"))));
                var t0 = new DateTime(2026, 10, 26, 6, 0, 0, DateTimeKind.Utc);
                // bot climbs 10 MB per hour; the browser is up; three samples carry a 3 GB report run
                string Row(int i, bool report) => $"{t0.AddMinutes(5 * i):yyyy-MM-ddTHH:mm:ssZ},300,20,30,6000,10000,0,1,2,3,4,0.5,2.5,"
                    + $"2,0.1,5,{100 + 10 * (5 * i / 60.0):0.###},90,3,40,500,4242,"
                    + "1,0.08,9,230,176,30,20,400,5151,"
                    + "13,0.1,0,800,800,300,200,3000,0"
                    + (report ? (i is >= 10 and <= 12 ? ",2,2.4,0,3000,3000,50,60,800,0" : ",0,0,0,0,0,0,0,0,0") : "");
                File.WriteAllLines(Path.Combine(logs, "ResourceUsage_20261026.csv"),
                                   new[] { Head("bot", "sidecar", "browser") }.Concat(Enumerable.Range(0, 8).Select(i => Row(i, false))));
                File.WriteAllLines(Path.Combine(logs, "ResourceUsage_20261026_v2.csv"),
                                   new[] { Head("bot", "sidecar", "browser", "report") }.Concat(Enumerable.Range(8, 30).Select(i => Row(i, true))));
                var rows = ResourceMonitor.Load(tmp, 1);
                Check(rows.Count == 38, "10b: both files of the one latest DATE are read (old format + _v2)", $"got {rows.Count}");
                var sw = new StringWriter();
                Exception? threw = null;
                Console.SetOut(sw);
                try { ResourceMonitor.Report(tmp, Array.Empty<Obs>(), 1); }
                catch (Exception ex) { threw = ex; }
                finally { Console.SetOut(prevOut); }
                string text = sw.ToString();
                Check(threw is null, "10b: the whole section runs on 3 h of samples without throwing", threw?.GetType().Name ?? "");
                Check(text.Contains("MEMORY TREND") && text.Contains("bot ") && text.Contains("+10.0 MB/h"),
                      "10b: the memory trend reads the bot's 10 MB/h climb", text.Split('\n').FirstOrDefault(l => l.Contains("TREND")) ?? "no trend line");
                Check(text.Contains("REPORT RUNS    1 run(s)") && text.Contains("3000 MB max"),
                      "10b: three consecutive report samples are one run, peaking at 3000 MB",
                      text.Split('\n').FirstOrDefault(l => l.Contains("REPORT")) ?? "no report line");
                Check(text.Contains("PEAK") && text.Contains("4.0 GB private at once"),
                      "10b: the peak adds the report to the stack (110 + 230 + 800 + 3000 MB = 4.0 GB)",
                      text.Split('\n').FirstOrDefault(l => l.Contains("PEAK")) ?? "no peak line");
            }
            finally { Console.SetOut(prevOut); try { Directory.Delete(tmp, true); } catch { } }
        }

        // -- THE KINETIC FILTER --------------------------------------------------------------------
        // The guard's value rests entirely on TryRise refusing to answer when it cannot: a window it has no
        // samples for must NOT read as "flat", or a market we just started watching passes a filter that has
        // no evidence about it. That failure would be silent and look exactly like normal operation.
        Console.WriteLine();
        Console.WriteLine("-- kinetic filter (P_true motion) --");
        {
            var keep = TimeSpan.FromSeconds(60);
            var win  = TimeSpan.FromSeconds(5);
            var now  = new DateTime(2026, 8, 22, 12, 0, 0, DateTimeKind.Utc);

            var empty = new EvEvaluator.PTrueTrack();
            Check(!empty.TryRise(now, win, out _), "no history at all -> cannot answer (not 'flat')");

            var young = new EvEvaluator.PTrueTrack();
            young.Add(now.AddSeconds(-2), 0.40, keep);
            young.Add(now, 0.46, keep);
            Check(!young.TryRise(now, win, out _),
                  "history shorter than the window -> cannot answer, even though it rose 6c");

            var rising = new EvEvaluator.PTrueTrack();
            // Dense sampling, as production produces (~4/sec). A sparse fixture would trip the hole
            // check and test nothing about the rise itself.
            for (int i = 80; i >= 10; i--) rising.Add(now.AddMilliseconds(-i * 100), 0.40, keep);
            for (int i = 9;  i >= 0;  i--) rising.Add(now.AddMilliseconds(-i * 100), 0.46, keep);
            bool okR = rising.TryRise(now, win, out double riseR);
            Check(okR && Math.Abs(riseR - 0.06) < 1e-9, "spans the window -> +6c measured", $"{riseR:0.0000}");

            // The case the whole guard exists for: a gap opening because OUR price is falling.
            var falling = new EvEvaluator.PTrueTrack();
            for (int i = 80; i >= 10; i--) falling.Add(now.AddMilliseconds(-i * 100), 0.60, keep);
            for (int i = 9;  i >= 0;  i--) falling.Add(now.AddMilliseconds(-i * 100), 0.52, keep);
            bool okF = falling.TryRise(now, win, out double riseF);
            Check(okF && riseF < 0, "a DECLINING fair value reports negative rise -> suppressed", $"{riseF:0.0000}");

            // A static market must still carry a reference point, or the filter suppresses everything for
            // want of HISTORY rather than for want of MOTION -- a different thing, and logged differently.
            var flat = new EvEvaluator.PTrueTrack();
            for (int i = 12; i >= 0; i--) flat.Add(now.AddSeconds(-i), 0.33, keep);
            bool okS = flat.TryRise(now, win, out double riseS);
            Check(okS && Math.Abs(riseS) < 1e-9, "static market: answerable, and the answer is 'not rising'");

            // THE ORACLE-OUTAGE CASE. The sidecar cycles its browser on the lifecycle schedule while this
            // bot stays up, leaving a HOLE in the series. Measuring across it reports the oracle catching
            // up as though Pinnacle had moved — a false PINNACLE_LED, which is the exact shape the filter
            // exists to detect.
            var gapped = new EvEvaluator.PTrueTrack();
            gapped.Add(now.AddSeconds(-40), 0.40, keep);   // before the outage
            gapped.Add(now.AddSeconds(-8),  0.40, keep);   // ...32s hole...
            gapped.Add(now.AddSeconds(-1),  0.55, keep);   // oracle back, 15c higher
            // DEFAULT IS OFF, so the hole is tolerated: assert the shipped behaviour, not the opt-in one.
            // Holes longer than `keep` (~30s) are still refused, by pruning rather than by this check.
            bool holeChecked = Environment.GetEnvironmentVariable("EV_KINETIC_MAX_HOLE_SEC") is { } hv
                               && double.TryParse(hv, out var hvd) && hvd > 0;
            bool gotGapped = gapped.TryRise(now, win, out _);
            Check(holeChecked ? !gotGapped : gotGapped,
                  holeChecked ? "hole check ON -> refuses across an oracle outage"
                              : "hole check OFF by default -> a hole is tolerated (pruning covers real outages)");

            // A BUSY book must stay answerable. 5000 screening passes with a value changing every one of
            // them, across 20s: the 250ms floor keeps the buffer small, and small must not mean "shorter
            // than the window". This is the case a pure count cap silently broke.
            var busy = new EvEvaluator.PTrueTrack();
            for (int i = 0; i < 5000; i++) busy.Add(now.AddMilliseconds(i * 4), 0.5 + (i % 7) * 1e-4, keep);
            Check(busy.TryRise(now.AddMilliseconds(4 * 4999), win, out _),
                  "5000 rapid samples over 20s: still spans the 5s window");
        }

        // ── Live position persistence ─────────────────────────────────────────────────────────────────
        // THE POINT OF THIS CLASS IS A CASE THAT ONLY HAPPENS AFTER A CRASH, so it would otherwise ship
        // untested and its failure mode is silent: the caps quietly become per-process and the bot
        // re-enters markets it already bought. Exercised here against a real temp file.
        Console.WriteLine();
        Console.WriteLine("-- live position store (restart safety) --");
        {
            string dir = Path.Combine(Path.GetTempPath(), "evbot-selftest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string f = Path.Combine(dir, "pos.json");
                var now = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);

                var a = new LivePositionStore(f);
                Check(a.Load().Filled.Count == 0, "missing file loads empty rather than throwing");

                a.Save(new Dictionary<string, string> { ["KXATP-ABC|YES"] = now, ["KXATP-ABC|NO"] = now },
                       new Dictionary<string, decimal> { ["KXATP-ABC"] = 9.75m });

                var (fl, sp, _) = new LivePositionStore(f).Load();
                Check(fl.Count == 2 && fl.ContainsKey("KXATP-ABC|YES"), "filled sides survive a reload");
                Check(sp.TryGetValue("KXATP-ABC", out var v) && v == 9.75m,
                      "per-event spend survives a reload exactly", $"got {(sp.TryGetValue("KXATP-ABC", out var g) ? g : -1)}");

                // An entry past its TTL must not resurrect and block a market that settled long ago.
                string old = DateTime.UtcNow.AddDays(-99).ToString("o", CultureInfo.InvariantCulture);
                a.Save(new Dictionary<string, string> { ["OLD|YES"] = old, ["NEW|YES"] = now },
                       new Dictionary<string, decimal>());
                var pruned = new LivePositionStore(f).Load().Filled;
                Check(pruned.ContainsKey("NEW|YES") && !pruned.ContainsKey("OLD|YES"),
                      "expired entries are dropped, fresh ones kept");

                // A half-written file must degrade to empty, not take the bot down on startup.
                // THE CAP IS ONLY REAL IF IT SURVIVES A RESTART - an unattended crash-loop that reset it
                // every time would spend without limit while appearing to be capped.
                string today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                a.Save(new Dictionary<string, string>(), new Dictionary<string, decimal>(),
                       new Dictionary<string, decimal> { [today] = 42.50m });
                var back = new LivePositionStore(f).Load().Daily;
                Check(back.TryGetValue(today, out var d1) && d1 == 42.50m,
                      "today's spend survives a restart - the daily cap cannot be reset by relaunching",
                      $"got {(back.TryGetValue(today, out var g2) ? g2 : -1)}");
                a.Save(new Dictionary<string, string>(), new Dictionary<string, decimal>(),
                       new Dictionary<string, decimal> { ["1999-01-01"] = 99m });
                Check(new LivePositionStore(f).Load().Daily.Count == 0,
                      "a previous day's spend is not carried forward");

                File.WriteAllText(f, "{ this is not json");
                var corrupt = new LivePositionStore(f);
                Check(corrupt.Load().Filled.Count == 0, "corrupt file loads empty without throwing");
                Check(corrupt.LoadNote.Contains("CORRUPT"), "and says so, rather than looking like a clean start");
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        // ── Balance check + caps that scale with the account (2026-11-23) ────────────────────────────────────
        // The fixed dollar caps came off so Kelly grows with the account by itself. What replaced them as the FUSE is
        // the balance check: every bound left is a share of one balance read a day, so a wrong read would scale them
        // all. A case that only shows up on a bad day, so it is pinned here.
        Console.WriteLine();
        Console.WriteLine("-- balance check + caps that scale (restart-proof) --");
        {
            var day0 = new DateTime(2026, 11, 23);
            var day1 = day0.AddDays(1);
            var first = EquityGuard.Decide(1790, day0, 0.5, null);
            Check(!first.Held && first.UseUsd == 1790, "no history: the first read is accepted as it stands");
            var s0 = EquityGuard.Next(first, day0);
            Check(s0 is { Day: "2026-11-23", BaseUsd: 1790, AcceptedUsd: 1790 }, "...and becomes the base", $"{s0}");
            var deposit = EquityGuard.Decide(2290, day1, 0.5, s0);
            Check(!deposit.Held && deposit.UseUsd == 2290, "a $500 monthly deposit (+28%) is taken the next day",
                  $"use {deposit.UseUsd}");
            var tenX = EquityGuard.Decide(17900, day1, 0.5, s0);
            Check(tenX.Held && Math.Abs(tenX.UseUsd - 2685) < 1e-9, "a 10x balance read is HELD at +50% ($2,685), not sized on",
                  $"use {tenX.UseUsd}");
            var s1 = EquityGuard.Next(tenX, day1);
            var restart = EquityGuard.Decide(17900, day1, 0.5, s1);
            Check(restart.Held && Math.Abs(restart.UseUsd - 2685) < 1e-9,
                  "a restart the same day compares against the SAME base: still +50%, not 1.5 x 1.5", $"use {restart.UseUsd}");
            var nextDay = EquityGuard.Decide(17900, day1.AddDays(1), 0.5, EquityGuard.Next(restart, day1));
            Check(nextDay.Held && Math.Abs(nextDay.UseUsd - 2685 * 1.5) < 1e-6,
                  "a read still too high climbs one +50% step a day from what was accepted", $"use {nextDay.UseUsd}");
            var fall = EquityGuard.Decide(1500, day1, 0.5, s0);
            Check(!fall.Held && fall.UseUsd == 1500, "a fall is taken at once - shrinking with losses is never slowed");
            Check(!EquityGuard.Decide(17900, day1, 0, s0).Held, "EV_EQUITY_MAX_DAILY_RISE=0 turns the check off");

            string gdir = Path.Combine(Path.GetTempPath(), "evbot-guard-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(gdir);
            try
            {
                string gf = Path.Combine(gdir, "ev_equity_guard.json");
                Check(EquityGuard.Load(gf) is null, "missing state file = no history (the next read is accepted)");
                EquityGuard.Save(gf, s1);
                Check(EquityGuard.Load(gf) == s1, "the base survives a restart exactly", $"{EquityGuard.Load(gf)}");
                File.WriteAllText(gf, "{ not json");
                Check(EquityGuard.Load(gf) is null, "a damaged state file loads as no history, without throwing");
            }
            finally { try { Directory.Delete(gdir, true); } catch { } }

            // THE CAPS THAT SCALE. A literal $0 game cap meant NO ORDERS (min(kelly, 0 - spent) = 0); 0 now derives one.
            decimal derived = LiveExecutor.EffectiveGameCapUsd(0, 0.03, 1790);
            Check(LiveExecutor.EffectiveGameCapUsd(21, 0.03, 1790) == 21m, "a set EV_LIVE_STAKE_GAME is still honoured");
            Check(Math.Abs(derived - 107.40m) < 0.001m, "EV_LIVE_STAKE_GAME=0 = room for two full bets (2 x 3% x $1,790 = $107.40)",
                  $"{derived}");
            Check(Math.Abs(LiveExecutor.EffectiveGameCapUsd(0, 0.03, 3580) - 2 * derived) < 0.001m,
                  "...and it doubles when the account doubles");
            Check(LiveExecutor.GameBoundStake(30m, derived, 0m, 5m) == 30m,
                  "a normal Kelly stake passes the derived game cap untouched");
            Check(LiveExecutor.GameBoundStake(30m, 0m, 0m, 5m) == 0m,
                  "(a literal $0 cap still leaves no room - which is exactly why 0 now derives a cap)");
            Check(Math.Abs(LiveExecutor.EffectiveDailyCapUsd(0, 0.25, 1790) - 447.50m) < 0.001m,
                  "EV_LIVE_DAILY_FRAC=0.25 at $1,790 stops the day at $447.50", $"{LiveExecutor.EffectiveDailyCapUsd(0, 0.25, 1790)}");
            Check(LiveExecutor.EffectiveDailyCapUsd(400, 0.25, 1790) == 400m, "both daily caps set: the smaller binds");
            Check(LiveExecutor.EffectiveDailyCapUsd(400, 0, 1790) == 400m, "a fixed EV_LIVE_DAILY_USD alone still works");
            Check(LiveExecutor.EffectiveDailyCapUsd(0, 0, 1790) == 0m, "neither set = no daily stop");
            Check(LiveExecutor.EffectiveDailyCapUsd(0, 0.25, 0) == 0m,
                  "no equity read yet = no share-based stop (Kelly stakes nothing on zero equity anyway)");
            Check(Math.Abs(Program.KellyCeilingUsd(1790, 0.03, 0) - 53.70) < 1e-9,
                  "EV_LIVE_KELLY_MAX_USD=0 is OFF: the ceiling is 3% of equity, not $0", $"{Program.KellyCeilingUsd(1790, 0.03, 0)}");
            Check(Program.KellyCeilingUsd(1790, 0.03, 21) == 21, "a set dollar ceiling still binds below 3%");
            Check(EvMath.LiveStakeUsd(0.62, 0.50, 0.035, 1790, 0, 5.0, 0) > 21,
                  "with the dollar ceiling off a strong signal can stake above the old $21", $"{EvMath.LiveStakeUsd(0.62, 0.50, 0.035, 1790, 0, 5.0, 0):F2}");
        }

        // ── ReportCache: a cached file reads back identical, and a changed file is a miss ────────────
        {
            Console.WriteLine("\n-- report cache --");
            string dir = Path.Combine(Path.GetTempPath(), "evcache_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string f = Path.Combine(dir, "EvTelemetry_20260101.csv");
                var cols = EvTelemetry.Columns;
                var sb = new System.Text.StringBuilder(string.Join(",", cols) + "\n");
                string Row(string ts, string tk, string side, string dec, string inplay, string ev, string gap, string depth)
                {
                    var d = cols.ToDictionary(c => c, _ => "");
                    d["Timestamp"] = ts; d["Ticker"] = tk; d["Side"] = side; d["Decision"] = dec; d["InPlay"] = inplay;
                    d["Ev"] = ev; d["WsRestGapCents"] = gap; d["WsDepthToLimit"] = depth; d["PTrueUsed"] = "0.5";
                    d["KalshiRestAsk"] = "0.48"; d["CostPerContract"] = "0.4975"; d["Contracts"] = "7"; d["OracleAgeMs"] = "12";
                    d["OracleWsVerified"] = "1"; d["MoveRegime"] = "STANDING"; d["EventTitle"] = "A, \"quoted\" title";
                    return string.Join(",", cols.Select(c => d[c].Contains(',') || d[c].Contains('"')
                                                             ? "\"" + d[c].Replace("\"", "\"\"") + "\"" : d[c]));
                }
                sb.Append(Row("2026-01-01T10:00:00.1234567Z", "KXT-A", "YES", "SIGNAL", "1", "0.0123", "0.5", "150") + "\n");
                sb.Append(Row("2026-01-01T10:00:15.0000000Z", "KXT-A", "NO", "REJECTED_REST", "0", "-0.01", "4.2", "-1") + "\n");
                sb.Append(Row("2026-01-01T10:01:00.0000000Z", "", "YES", "SIGNAL", "1", "0.02", "0", "3") + "\n");   // no ticker -> dropped
                File.WriteAllText(f, sb.ToString());

                var cold = ReportCache.LoadTelemetry(f);
                Check(!cold.FromCache && cold.RawRows == 3 && cold.Rows.Count == 2, "first read parses the CSV",
                      $"cache={cold.FromCache} raw={cold.RawRows} rows={cold.Rows.Count}");
                var warm = ReportCache.LoadTelemetry(f);
                Check(warm.FromCache && warm.RawRows == 3 && warm.Rows.Count == 2, "second read comes from the cache",
                      $"cache={warm.FromCache} raw={warm.RawRows} rows={warm.Rows.Count}");
                bool same = cold.Rows.Count == warm.Rows.Count
                         && cold.Rows.Zip(warm.Rows).All(pr => pr.First == pr.Second);   // record equality: every field
                Check(same, "cached rows are field-for-field identical to parsed rows",
                      same ? "" : $"{cold.Rows[0]} vs {warm.Rows[0]}");
                Check(warm.Rows[0].At.Kind == DateTimeKind.Utc && warm.Rows[0].At.Ticks == cold.Rows[0].At.Ticks,
                      "timestamp survives with its Kind and full precision");
                Check(warm.Rows[1].WsDepth == -1 && warm.Rows[1].Won is null && warm.Rows[1].SrcGapCents == 4.2,
                      "sentinels and the source gap survive; Won is never cached");

                // the exclusions live in Finalize, so a cache can never freeze them
                var fin = Calibration.Finalize(warm.Rows, new Dictionary<string, SettlementRecord>());
                Check(fin.Count == 1 && fin[0].Side == "YES" && Calibration.LastSourceGapDropped == 1,
                      "Finalize applies the source-gap exclusion on cached rows",
                      $"kept={fin.Count} gapDropped={Calibration.LastSourceGapDropped}");

                File.AppendAllText(f, Row("2026-01-01T10:02:00.0000000Z", "KXT-B", "YES", "SIGNAL", "1", "0.03", "0", "9") + "\n");
                File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddSeconds(2));
                var grown = ReportCache.LoadTelemetry(f);
                Check(!grown.FromCache && grown.RawRows == 4, "an appended file is a cache miss and re-parses",
                      $"cache={grown.FromCache} raw={grown.RawRows}");
                Check(ReportCache.LoadTelemetry(f).FromCache, "...and is cached again after that");

                string cp = Path.Combine(dir, ".evcache", "EvTelemetry_20260101.obs.bin");
                File.WriteAllBytes(cp, new byte[] { 1, 2, 3 });
                var broken = ReportCache.LoadTelemetry(f);
                Check(!broken.FromCache && broken.RawRows == 4, "a corrupt cache is a miss, not an error");

                // follow-ups: typed, memoised
                string ff = Path.Combine(dir, "EvFollowUp_20260101.csv");
                File.WriteAllText(ff, string.Join(",", FollowUpTracker.Columns) + "\n"
                    + "2026-01-01T10:00:20Z,2026-01-01T10:00:00.1234567Z,20,KXT-A,YES,SIGNAL,STANDING,0.48,0.5,1.2,0.47,0.5,-1,0,2,1,1,kalshi,2.1,0.46,150\n");
                var fu = ReportCache.LoadFollowUps(dir, "EvFollowUp");
                Check(fu.Count == 1 && fu[0].EntryUtc == "2026-01-01T10:00:00.1234567Z" && fu[0].AgeSec == 20
                      && fu[0].NowBid == 0.46 && fu[0].EntryDepth == 150 && fu[0].EntryAt.Kind == DateTimeKind.Utc,
                      "follow-up rows load typed with the raw EntryUtc kept for the string join",
                      fu.Count == 1 ? fu[0].ToString() : $"count={fu.Count}");
                Check(ReferenceEquals(fu, ReportCache.LoadFollowUps(dir, "EvFollowUp")), "follow-ups are loaded once per process");
                Check(fu.Count == 1 && fu[0].EntryEvCents == 1.2,
                      "the follow-up row carries the gap bought (EntryEvCents) the band splits file it by",
                      fu.Count == 1 ? $"EntryEvCents={fu[0].EntryEvCents}" : "");
                Check(Calibration.CoreGap(2.99) == true && Calibration.CoreGap(3.0) == false
                      && Calibration.CoreGap(double.NaN) is null,
                      "gap bands: under 3c is core, 3c and above is wide, no gap on record is neither");
                // --sport: the filter narrows every read, and an unset filter is every sport, exactly as before
                bool allIn = Calibration.InScope("KXATPMATCH-X") && Calibration.InScope("KXEUROLEAGUEGAME-X");
                Calibration.SportFilter = "basketball";
                try
                {
                    Check(allIn && Calibration.InScope("KXEUROLEAGUEGAME-26OCT27X-Y") && !Calibration.InScope("KXATPMATCH-26OCT27X-Y")
                          && !Calibration.InScope("KXNFLGAME-26OCT27X-Y"),
                          "--sport basketball keeps basketball tickers only; no filter keeps everything");
                    var fuB = ReportCache.LoadFollowUps(dir, "EvFollowUp");
                    Check(fuB.Count == 0 && !ReferenceEquals(fuB, fu),
                          "a sport-filtered load is its own view (the non-basketball row is gone), never the unfiltered memo",
                          $"count={fuB.Count}");
                }
                finally { Calibration.SportFilter = null; }
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        // ── ErrorLog.Tag + Kalshi maintenance window ─────────────────────────────────────────────────
        {
            Console.WriteLine("\n-- venue errors --");
            var maint = new HttpRequestException(
                "Kalshi POST /portfolio/orders 503: {\"error\":{\"code\":\"exchange_maintenance\",\"message\":\"The exchange is closed\"}}",
                null, System.Net.HttpStatusCode.ServiceUnavailable);
            Check(ErrorLog.Tag(maint) == "error:503 exchange_maintenance", "a venue answer is tagged by status + Kalshi code",
                  ErrorLog.Tag(maint));
            var bare = new HttpRequestException("Kalshi POST /portfolio/orders 400: bad request", null, System.Net.HttpStatusCode.BadRequest);
            Check(ErrorLog.Tag(bare) == "error:400", "no code in the body -> status alone", ErrorLog.Tag(bare));
            Check(ErrorLog.Tag(new InvalidOperationException("x")) == "error:InvalidOperationException",
                  "a non-HTTP failure keeps the type name (the old tag)");
            // Commas ARE captured - Kalshi's location-attestation code contains them - and made CSV-safe by
            // RollingCsv.Q quoting the field on write. Spaces and quotes still end the token, so a code can
            // never smuggle an extra column or a broken quote into the log.
            Check(ErrorLog.VenueCode("{\"code\":\"insufficient_balance\"}") == "insufficient_balance"
                  && ErrorLog.VenueCode("{\"code\":\"a,b\"}") == "a,b" && RollingCsv.Q("a,b") == "\"a,b\""
                  && ErrorLog.VenueCode("{\"code\":\"a b\"}") == "",
                  "venue code is captured whole, and the CSV writer quotes any comma in it");

            // Thursdays 03:00-05:00 US Eastern. EDT in September (UTC-4), EST in January (UTC-5).
            Check(Calibration.InKalshiMaintenance("2026-09-17T07:30:00Z"), "Thu 07:30Z in Sept = 03:30 EDT -> maintenance");
            Check(Calibration.InKalshiMaintenance("2026-09-17T08:54:00Z"), "Thu 08:54Z in Sept = 04:54 EDT -> maintenance");
            Check(!Calibration.InKalshiMaintenance("2026-09-17T09:04:00Z"), "Thu 09:04Z in Sept = 05:04 EDT -> open");
            Check(!Calibration.InKalshiMaintenance("2026-09-18T07:30:00Z"), "Friday same hour -> open");
            Check(Calibration.InKalshiMaintenance("2026-01-15T08:30:00Z"), "Thu 08:30Z in Jan = 03:30 EST -> maintenance");
            Check(!Calibration.InKalshiMaintenance("2026-01-15T07:30:00Z"), "Thu 07:30Z in Jan = 02:30 EST -> open");
            Check(!Calibration.InKalshiMaintenance("not a date"), "garbage -> false, never a throw");

            string dir = Path.Combine(Path.GetTempPath(), "everr_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                using (var log = new ErrorLog(dir))
                    log.Write("order", "KXT-A", "YES", maint);
                var rows = Csv.Read(Directory.GetFiles(dir, "EvErrors_*.csv")[0]);
                Check(rows.Count == 1 && Csv.Str(rows[0], "HttpStatus") == "503"
                      && Csv.Str(rows[0], "VenueCode") == "exchange_maintenance"
                      && Csv.Str(rows[0], "Message").Contains("The exchange is closed"),
                      "the error log carries status, code and the venue's message",
                      rows.Count == 1 ? $"{Csv.Str(rows[0], "HttpStatus")} {Csv.Str(rows[0], "VenueCode")}" : $"rows={rows.Count}");
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        // ── MeasuredWalk: the sign convention, which is the thing that silently inverts ──────────────
        {
            Console.WriteLine("\n-- the walk --");
            string dir = Path.Combine(Path.GetTempPath(), "evwalk_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var cols = EvLiveLog.Columns;
                var sb = new System.Text.StringBuilder(string.Join(",", cols) + "\n");
                void Row(double fill, double rest, double avg, double fee)
                {
                    var d = cols.ToDictionary(c => c, _ => "");
                    d["At"] = "2026-09-22T10:00:00Z"; d["Ticker"] = "KXT-A"; d["Side"] = "YES";
                    d["LimitPrice"] = avg.ToString(CultureInfo.InvariantCulture);
                    d["RestAsk"] = rest.ToString(CultureInfo.InvariantCulture);
                    d["FillCount"] = fill.ToString(CultureInfo.InvariantCulture);
                    d["AvgFillPrice"] = avg.ToString(CultureInfo.InvariantCulture);
                    d["FeeChargedUsd"] = fee.ToString(CultureInfo.InvariantCulture);
                    d["Status"] = "filled";
                    sb.Append(string.Join(",", cols.Select(c => d[c]))).Append('\n');
                }
                // 25 contracts screened at 0.40, filled at 0.42 -> paid 2c over, on 25 = -$0.50 before fees
                Row(25, 0.40, 0.42, EvMath.OrderFee(0.42, 25));
                // 5 contracts filled exactly at the screened ask -> no walk, fee as modelled
                Row(5, 0.30, 0.30, EvMath.OrderFee(0.30, 5));
                File.WriteAllText(Path.Combine(dir, "EvLive_20260922.csv"), sb.ToString());

                var w = Calibration.MeasuredWalk(dir, "EvLive");
                Check(w.Contracts == 30, "counts every filled contract", $"{w.Contracts}");
                // the 25-lot: 25*0.40 + 25*fee(0.40) - (25*0.42 + orderfee(0.42,25))
                double expect = 25 * 0.40 + 25 * EvMath.FeePerContract(0.40) - (25 * 0.42 + EvMath.OrderFee(0.42, 25))
                              + 5 * 0.30 + 5 * EvMath.FeePerContract(0.30) - (5 * 0.30 + EvMath.OrderFee(0.30, 5));
                Near(w.Dollars, expect, 1e-9, "dollars match the definition (quoted cost - paid cost)");
                Check(w.Dollars < 0, "paying ABOVE the screened ask is a NEGATIVE walk", $"{w.Dollars:+0.0000}");
                Near(w.PerContract, expect / 30, 1e-9, "per contract is dollars / contracts");
                Check(w.BySize.Contains("25+") && w.BySize.Contains("1-9"),
                      "the by-size string names the buckets that have fills", w.BySize);
                // a 2c walk on the 25-lot must show as +2.0xc in its bucket (cost TO us, printed positive)
                Check(w.BySize.Contains("25+ +2.0"), "the 25+ bucket reports the 2c walk as a positive cost", w.BySize);
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        // ── FillLadderLog: the classification that decides whether size or latency causes the walk ──
        {
            Console.WriteLine("\n-- fill ladder --");
            // Shapes taken from real orders, 2026-09-22.
            var repriced = new List<(decimal, decimal)> { (0.43m, 25m) };                       // MINKUM: one worse price
            var ladder   = new List<(decimal, decimal)> { (0.46m, 3m), (0.48m, 2.5m), (0.49m, 19.5m) };  // VRTCHA
            var atPrice  = new List<(decimal, decimal)> { (0.40m, 25m) };
            var better   = new List<(decimal, decimal)> { (0.38m, 25m) };
            Check(FillLadderLog.Classify(0.40m, repriced) == "REPRICED",
                  "one price above the screened ask = the book moved", FillLadderLog.Classify(0.40m, repriced));
            Check(FillLadderLog.Classify(0.46m, ladder) == "LADDER",
                  "several prices = we ate through levels", FillLadderLog.Classify(0.46m, ladder));
            Check(FillLadderLog.Classify(0.40m, atPrice) == "AT-OR-BETTER", "filled at the screened ask");
            Check(FillLadderLog.Classify(0.40m, better) == "AT-OR-BETTER", "filled BETTER than screened");
            Check(FillLadderLog.Classify(0m, repriced) == "single-price", "no screened ask -> not judged");
            Check(FillLadderLog.Classify(0.40m, new List<(decimal, decimal)>()) == "no-fills-returned",
                  "an empty fill list says so rather than guessing");
            // a LADDER must not be re-labelled just because every level was at or under the screened ask
            var cheapLadder = new List<(decimal, decimal)> { (0.38m, 5m), (0.39m, 20m) };
            Check(FillLadderLog.Classify(0.40m, cheapLadder) == "LADDER",
                  "multiple prices is a LADDER even when all of them beat the screened ask");

            Check(FillLadderLog.Ladder(ladder) == "3@0.4600|2.5@0.4800|19.5@0.4900",
                  "ladder renders cheapest-first with fractional counts", FillLadderLog.Ladder(ladder));
            var dupes = new List<(decimal, decimal)> { (0.49m, 10m), (0.46m, 3m), (0.49m, 9.5m) };
            Check(FillLadderLog.Ladder(dupes) == "3@0.4600|19.5@0.4900",
                  "repeat prints at one price are summed into a single level", FillLadderLog.Ladder(dupes));
        }

        // ── price-age telemetry: when did each price last REALLY change (2026-10-05) ─────────────────────
        {
            Console.WriteLine("\n-- price-age stamps --");
            var t0 = new DateTime(2026, 10, 5, 12, 0, 0, DateTimeKind.Utc);
            var keep = TimeSpan.FromSeconds(30);
            var tr = new EvEvaluator.PTrueTrack();
            tr.Add(t0, 0.50, keep);
            tr.Add(t0.AddMilliseconds(400), 0.50, keep);
            Check(tr.LastChange().At == DateTime.MinValue, "no change seen yet -> unknown, not 'changed at the first sample'");
            tr.Add(t0.AddMilliseconds(500), 0.52, keep);
            Check(tr.LastChange().At == t0.AddMilliseconds(500) && Math.Abs(tr.LastChange().Step - 0.02) < 1e-12,
                  "a change is stamped with its time and signed size");
            tr.Add(t0.AddMilliseconds(600), 0.49, keep);            // inside the 250ms sampling floor
            Check(tr.LastChange().At == t0.AddMilliseconds(600) && Math.Abs(tr.LastChange().Step + 0.03) < 1e-12,
                  "a change INSIDE the 250ms sampling floor still moves the clock");
            tr.Add(t0.AddMilliseconds(2000), 0.49, keep);
            Check(tr.LastChange().At == t0.AddMilliseconds(600), "re-sampling an unchanged price does not move it");
            // 0.52 and 0.49 arrived inside the floor and were never KEPT, so the 1s window runs from the 0.50
            // kept at +400ms to 0.49 now: the change stamps see every tick, the series stays bounded
            Check(tr.TryRise(t0.AddMilliseconds(2000), TimeSpan.FromSeconds(1), out double mv) && Math.Abs(mv + 0.01) < 1e-9,
                  "the move over a window still reads from the KEPT samples", $"{mv:+0.000;-0.000}");

            // the oracle side: an open price, a suspension, a reopening
            var orc = new PinnacleOracle("", new[] { "a" });
            string Odds(string status, double odds)
                => "{\"selections\":{\"a\":{\"decimal_odds\":" + odds.ToString(CultureInfo.InvariantCulture)
                 + ",\"status\":\"" + status + "\",\"live\":true,\"ts\":1}}}";
            orc.Apply(Odds("open", 1.90));
            var q1 = orc.Get("a")!;
            Check(q1.OddsChangedUtc == DateTime.MinValue && q1.StatusChangedUtc == DateTime.MinValue,
                  "first sighting: both ages unknown");
            orc.Apply(Odds("open", 1.90));
            Check(orc.Get("a")!.OddsChangedUtc == DateTime.MinValue, "same price again -> still no change");
            orc.Apply(Odds("open", 2.00));
            var moved = orc.Get("a")!.OddsChangedUtc;
            Check(moved != DateTime.MinValue, "a new open price is stamped");
            orc.Apply(Odds("suspended", 0));
            var q4 = orc.Get("a")!;
            Check(q4.OddsChangedUtc == moved && q4.StatusChangedUtc != DateTime.MinValue,
                  "a suspension is a STATUS change, not a price move");
            orc.Apply(Odds("open", 2.00));
            Check(orc.Get("a")!.OddsChangedUtc == moved,
                  "reopening at the last open price is not a move (compared against the last OPEN price)");
            orc.Apply(Odds("open", 2.20));
            Check(orc.Get("a")!.OddsChangedUtc >= moved && orc.Get("a")!.DecimalOdds == 2.20, "the next real move is stamped");

            // the telemetry row: six new columns at the END, unknown written blank
            Check(EvTelemetry.Columns[^6..].SequenceEqual(new[] { "PinChangeAgeMs", "PinLastStepCents", "PinStatusAgeMs",
                                                                  "KalshiMove2sCents", "KalshiMove10sCents", "KalshiChangeAgeMs" }),
                  "the new columns are APPENDED, never inserted");
        }

        // ── follow-up oracle reading: by the signal path's rules (2026-10-05) ───────────────────────────
        {
            Console.WriteLine("\n-- follow-up oracle reading --");
            long nowS = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var orc = new PinnacleOracle("", new[] { "h", "a" });
            string Book(string hs, double ho, string aws, double ao)
                => "{\"selections\":{"
                 + "\"h\":{\"decimal_odds\":" + ho.ToString(CultureInfo.InvariantCulture) + ",\"status\":\"" + hs + "\",\"live\":true,\"ts\":" + nowS + "},"
                 + "\"a\":{\"decimal_odds\":" + ao.ToString(CultureInfo.InvariantCulture) + ",\"status\":\"" + aws + "\",\"live\":true,\"ts\":" + nowS + "}}}";
            var fu = new FollowUp(DateTime.UtcNow.AddSeconds(-300), "KXT-1-A", "YES", new[] { "h", "a" }, 0,
                                  "SIGNAL", "STANDING", 0.40, 0.45, 0.02, "proportional", 100);

            orc.Apply(Book("open", 2.0, "open", 2.0));
            var r1 = FollowUpTracker.ReadOracle(orc, fu, DateTime.UtcNow);
            Check(r1.State == "open" && Math.Abs(r1.P - 0.5) < 1e-9, "every leg open and fresh -> a reading", $"{r1.State} {r1.P}");
            orc.Apply(Book("open", 2.0, "suspended", 1.5));
            var r2 = FollowUpTracker.ReadOracle(orc, fu, DateTime.UtcNow);
            Check(r2.State == "suspended" && double.IsNaN(r2.P) && double.IsFinite(r2.Raw),
                  "a suspended leg -> NO reading, but the raw value is kept for the log", $"{r2.State} raw {r2.Raw:0.000}");
            Check(r2.Legs.Contains("/suspended/live/"), "the legs say what was cached", r2.Legs);
            var r3 = FollowUpTracker.ReadOracle(orc, fu with { Legs = new[] { "h", "zzz" } }, DateTime.UtcNow);
            Check(r3.State == "gone" && double.IsNaN(r3.P) && r3.Legs.EndsWith("|-"), "a leg with no quote -> gone", r3.Legs);

            int C(string name) => Array.IndexOf(FollowUpTracker.Columns, name);
            var rowSusp = FollowUpTracker.Row(fu, DateTime.UtcNow, 0.43, 0.41, r2);
            Check(rowSusp.Length == FollowUpTracker.Columns.Length, "row arity matches the header");
            Check(rowSusp[C("NowAsk")] != "" && rowSusp[C("KalshiDriftCents")] != "" && rowSusp[C("NowPTrue")] == ""
                  && rowSusp[C("PinnacleDriftCents")] == "" && rowSusp[C("GapNowCents")] == ""
                  && rowSusp[C("WhoClosed")].Contains("oracle-suspended"),
                  "oracle refused, book readable -> Kalshi kept (it is the CLV), Pinnacle blank, labelled why");
            Check(rowSusp[C("PinState")].Contains("suspended") && rowSusp[C("NowPTrueRaw")] != "",
                  "PinState and the raw cached value are logged");
            var rowOk = FollowUpTracker.Row(fu, DateTime.UtcNow, 0.43, 0.41, r1);
            Check(rowOk[C("NowPTrue")] != "" && rowOk[C("GapNowCents")] != "" && !rowOk[C("WhoClosed")].Contains("oracle"),
                  "both readable -> the full row, as before");
            var rowGone = FollowUpTracker.Row(fu, DateTime.UtcNow, 1.0, double.NaN, r1);
            Check(rowGone[C("NowAsk")] == "" && rowGone[C("NowPTrue")] != "" && rowGone[C("WhoClosed")].Contains("book-gone"),
                  "book gone, oracle fine -> Pinnacle kept, labelled book-gone");
        }

        // ── re-entry: the game cap, with the floor re-applied after it ───────────────────────────────────
        {
            Console.WriteLine("\n-- re-entry game cap --");
            // a typical $11 Kelly order, a $25 game, the $5 floor
            Check(LiveExecutor.GameBoundStake(11m, 25m, 0m, 5m) == 11m, "first order: the game has room, Kelly decides");
            Check(LiveExecutor.GameBoundStake(11m, 25m, 11m, 5m) == 11m, "re-entry with $14 left: Kelly still decides");
            Check(LiveExecutor.GameBoundStake(11m, 25m, 18m, 5m) == 7m, "re-entry with $7 left: cut to the room");
            Check(LiveExecutor.GameBoundStake(11m, 25m, 22m, 5m) == 0m,
                  "re-entry with $3 left: UNDER the floor -> no order (was a $3 order before)");
            Check(LiveExecutor.GameBoundStake(11m, 25m, 25m, 5m) == 0m, "game spent -> no order");
            Check(LiveExecutor.GameBoundStake(11m, 25m, 30m, 5m) == 0m, "game over-spent (a cap lowered mid-game) -> no order");
            Check(LiveExecutor.GameBoundStake(11m, 25m, 22m, 0m) == 3m, "floor 0: the old behaviour, the remainder is sent");
        }

        // ── location attestation: the exact 403 body Kalshi returned on 2026-09-24 ────────────────────
        {
            Console.WriteLine("\n-- location attestation --");
            const string body = "Kalshi POST /portfolio/events/orders 403: {\"error\":{\"code\":\"Your_location_attestation_for_API_trading_is_missing_or_expired._Please_verify_your_location_in_the_Kalshi_app_or_website,_and_then_retry.\",\"message\":\"Your location attestation for API trading is missing or expired. Please verify your location in the Kalshi app or website, and then retry.\"}}";
            var ex = new HttpRequestException(body, null, System.Net.HttpStatusCode.Forbidden);
            Check(ErrorLog.IsLocationAttestation(ex), "the real 403 body is recognised as a lapsed attestation");
            Check(ErrorLog.Tag(ex) == "error:403 location_attestation_expired",
                  "it is tagged by what it IS, not by a 130-char sentence", ErrorLog.Tag(ex));
            Check(ErrorLog.VenueCode(body).StartsWith("Your_location_attestation"),
                  "the long venue code is now captured (the 48-char cap dropped it)", ErrorLog.VenueCode(body));
            var other = new HttpRequestException("Kalshi POST /portfolio/orders 409: {\"error\":{\"code\":\"trading_is_paused\"}}",
                                                 null, System.Net.HttpStatusCode.Conflict);
            Check(!ErrorLog.IsLocationAttestation(other) && ErrorLog.Tag(other) == "error:409 trading_is_paused",
                  "maintenance is NOT mistaken for an attestation lapse", ErrorLog.Tag(other));
        }

        // ── Kelly basis: walk-aware + winner's-curse shrink ───────────────────────────────────────────
        {
            Console.WriteLine("\n-- kelly basis --");
            // A typical +4.4c signal: P_true 0.50, ask 0.45, limit 0.48 (3c of headroom)
            double pT = 0.50, ask = 0.45, lim = 0.48, eq = 1180, kf = 0.25, maxE = 0.03;
            double S(double walk, double shr, double maxEdge = 0.03)
                => EvMath.LiveStakeUsd(pT, ask, 0.04, eq, 0, 0, 25, 0.03, 1.0, kf, 0.25, 0.75, maxEdge, lim, walk, shr);
            double legacy = EvMath.LiveStakeUsd(pT, ask, 0.04, eq, 0, 0, 25, 0.03, 1.0, kf, 0.25, 0.75, maxE);
            Near(S(0, 0), legacy, 1e-12, "walk 0 + shrink 0 is EXACTLY today's stake (every existing caller unchanged)");
            var (pb, ex) = EvMath.KellyBasis(pT, ask);
            Check(pb == pT && ex == ask, "KellyBasis with no settings returns (P_true, ask) untouched");

            var (_, exW) = EvMath.KellyBasis(pT, ask, lim, 0.63, 0);
            Near(exW, 0.45 + 0.63 * 0.03, 1e-12, "walk: expected fill = ask + K x (limit - ask)");
            Check(S(0.63, 0) < S(0, 0), "walk-aware Kelly stakes LESS on a signal with headroom",
                  $"{S(0.63, 0):0.00} vs {S(0, 0):0.00}");
            Near(EvMath.LiveStakeUsd(pT, ask, 0.04, eq, 0, 0, 25, 0.03, 1.0, kf, 0.25, 0.75, maxE, ask, 0.63, 0),
                 legacy, 1e-12, "no headroom (limit == ask) -> the walk changes nothing");

            var (pS, _) = EvMath.KellyBasis(pT, ask, 0, 0, 0.15);
            Near(pS, 0.50 - 0.15 * 0.05, 1e-12, "shrink: p = P_true - S x (P_true - ask)");
            Check(S(0, 0.15) < S(0, 0), "the shrink stakes LESS");
            Check(EvMath.LiveStakeUsd(pT, ask, 0.04, eq, 0, 0, 25, 0.03, 1.0, kf, 0.25, 0.75, 0, lim, 0, 1.0) == 0,
                  "shrink 1.0 = trust Kalshi entirely -> edge is minus the fee -> no stake");
            Check(S(0.63, 0.15) < S(0.63, 0) && S(0.63, 0.15) < S(0, 0.15), "A+B stakes less than either alone");

            // the tail cap still binds AFTER the walk: a +10c phantom must not be sized up by it
            double pBig = 0.60, askBig = 0.45, limBig = 0.58;
            double eK = EvMath.KellyEdge(pBig, askBig, 1.0, 0.03, limBig, 0.63, 0);
            Check(eK <= 0.03 + 1e-12, "the 3c tail cap still caps the edge Kelly sees after the walk", $"{eK * 100:0.00}c");
            // and KellyEdge agrees with the stake's direction
            Check(EvMath.KellyEdge(pT, ask, 1.0, maxE, lim, 0.63, 0.15) < EvMath.KellyEdge(pT, ask, 1.0, maxE, lim, 0, 0),
                  "KellyEdge falls with the corrections, like the stake");
        }

        // ── In-play watch (2026-11-18): alert only when Pinnacle prices a match live the bot is not seeing ──────
        Console.WriteLine("\nIn-play watch");
        {
            static System.Text.Json.JsonElement J(string s) => System.Text.Json.JsonDocument.Parse(s).RootElement.Clone();
            const string cachedLive = "{\"id\":\"9:200:home\",\"live\":true,\"status\":\"open\",\"age_s\":4.0}";
            Check(InPlayWatch.PinnacleLivePriced(J("{\"redirect_target\":" + cachedLive + "}"), 300) is string w1
                  && w1.Contains("redirect target"), "the redirect target live + open + fresh = Pinnacle prices it live");
            Check(InPlayWatch.PinnacleLivePriced(J("{\"parent\":" + cachedLive + "}"), 300) is string w2
                  && w2.Contains("own token"), "the token itself live + open = priced live (then the bot should have it)");
            Check(InPlayWatch.PinnacleLivePriced(J("{\"same_players_in_league\":[{\"mid\":\"9:201\",\"units\":\"Sets\","
                  + "\"home_cached\":" + cachedLive + "}]}"), 300) is string w3 && w3.Contains("9:201"),
                  "a live listing with the same two players, not followed by the redirect = priced live");
            Check(InPlayWatch.PinnacleLivePriced(J("{\"same_players_in_league\":[{\"mid\":\"9:202\",\"units\":\"Games\","
                  + "\"home_cached\":" + cachedLive + "}]}"), 300) is null,
                  "a '(Games)' twin is not the match price - not counted");
            Check(InPlayWatch.PinnacleLivePriced(J("{\"redirect_target\":{\"id\":\"x\",\"live\":true,\"status\":\"suspended\",\"age_s\":2}}"), 300) is null,
                  "live but SUSPENDED = not priced (nothing to see right now)");
            Check(InPlayWatch.PinnacleLivePriced(J("{\"redirect_target\":{\"id\":\"x\",\"live\":true,\"status\":\"open\",\"age_s\":900}}"), 300) is null,
                  "live + open but last pushed 15 min ago = stale, not priced");
            Check(InPlayWatch.PinnacleLivePriced(J("{\"parent\":{\"id\":\"x\",\"live\":false,\"status\":\"open\",\"age_s\":1}}"), 300) is null,
                  "an open PRE-MATCH price is not in play");
            Check(InPlayWatch.PinnacleLivePriced(J("{\"parent\":null,\"redirect\":null,\"redirect_target\":null}"), 300) is null,
                  "nothing cached = Pinnacle not pricing it live (the ITF live listing with no markets stays silent)");

            var t0 = new DateTime(2026, 11, 18, 12, 0, 0, DateTimeKind.Utc);
            var tr = new InPlayWatch.Track();
            var after = TimeSpan.FromMinutes(3);
            Check(InPlayWatch.Step(tr, InPlayWatch.State.Miss, t0, after) == InPlayWatch.Act.None, "a fresh miss is not alerted");
            Check(InPlayWatch.Step(tr, InPlayWatch.State.Miss, t0.AddMinutes(2), after) == InPlayWatch.Act.None, "2 min in: still quiet");
            Check(InPlayWatch.Step(tr, InPlayWatch.State.Miss, t0.AddMinutes(3), after) == InPlayWatch.Act.Alert, "3 min in: ONE alert");
            Check(InPlayWatch.Step(tr, InPlayWatch.State.Miss, t0.AddMinutes(4), after) == InPlayWatch.Act.None, "and only one");
            Check(InPlayWatch.Step(tr, InPlayWatch.State.Seen, t0.AddMinutes(6), after) == InPlayWatch.Act.Recovered, "seen again: resolved once");
            Check(InPlayWatch.Step(tr, InPlayWatch.State.Miss, t0.AddMinutes(7), after) == InPlayWatch.Act.None
                  && InPlayWatch.Step(tr, InPlayWatch.State.Miss, t0.AddMinutes(11), after) == InPlayWatch.Act.None,
                  "a second episode of the same match is logged, not re-alerted");
            var tr2 = new InPlayWatch.Track();
            InPlayWatch.Step(tr2, InPlayWatch.State.Miss, t0, after);
            InPlayWatch.Step(tr2, InPlayWatch.State.NoLivePrice, t0.AddMinutes(2), after);
            Check(InPlayWatch.Step(tr2, InPlayWatch.State.Miss, t0.AddMinutes(3), after) == InPlayWatch.Act.None
                  && InPlayWatch.Step(tr2, InPlayWatch.State.Miss, t0.AddMinutes(6), after) == InPlayWatch.Act.Alert,
                  "a break in the miss restarts its clock");
            var tr3 = new InPlayWatch.Track();
            InPlayWatch.Step(tr3, InPlayWatch.State.Miss, t0, after);
            Check(InPlayWatch.Step(tr3, InPlayWatch.State.NoLivePrice, t0.AddMinutes(1), after) == InPlayWatch.Act.None
                  && !tr3.Alerted, "a match Pinnacle stops pricing (it ended) is no alert and no 'resolved'");

            var lines = new[]
            {
                "{\"at\":\"2026-11-18T10:24:00Z\",\"run\":{\"misses\":1}}",
                "{\"at\":\"2026-11-18T10:24:00Z\",\"event_id\":\"OLD\",\"board\":{\"token\":\"1:2:home\"}}",
                "{\"at\":\"2026-11-18T11:55:00Z\",\"run\":{\"misses\":1}}",
                "{\"at\":\"2026-11-18T11:55:00Z\",\"event_id\":\"NEW\",\"board\":{\"token\":\"1:3:home\"}}",
                "not json",
            };
            var latest = InPlayWatch.LatestMisses(lines, out var runAt);
            Check(latest.Count == 1 && latest[0].GetProperty("event_id").GetString() == "NEW"
                  && runAt == new DateTime(2026, 11, 18, 11, 55, 0, DateTimeKind.Utc),
                  "pair_misses.jsonl: only the LATEST run's misses count");
            var none = InPlayWatch.LatestMisses(lines.Append("{\"at\":\"2026-11-18T13:26:00Z\",\"run\":{\"misses\":0}}"), out _);
            Check(none.Count == 0, "a later run that left nothing unpaired clears them");

            // Unpaired matches (2026-11-19): the 2 alerts of Kalshi's halt fired when the sidecar DROPPED the matches -
            // it drops one only on Pinnacle's delete (the match over) - ~1 h after the run that unpaired them.
            var now = new DateTime(2026, 11, 19, 9, 30, 0, DateTimeKind.Utc);
            DateTime? began = new DateTime(2026, 11, 19, 7, 42, 0, DateTimeKind.Utc);
            var nothing = J("{\"parent\":null,\"redirect\":null,\"redirect_target\":null}");
            var heldPre = J("{\"parent\":{\"id\":\"x\",\"live\":false,\"status\":\"open\",\"age_s\":30}}");
            Check(InPlayWatch.UnpairedWhy(J("{\"redirect_target\":" + cachedLive + "}"), began, now, true, 300) is string u1
                  && u1.Contains("LIVE"), "unpaired: Pinnacle seen pricing it live = alert, whatever came before");
            Check(InPlayWatch.UnpairedWhy(nothing, began, now, false, 300) is string u2 && u2.Contains("unknown"),
                  "unpaired: never held, started 1h48m ago = 'live state unknown' (a league the sidecar does not follow)");
            Check(InPlayWatch.UnpairedWhy(nothing, began, now, true, 300) is null,
                  "unpaired: held earlier, gone now = Pinnacle deleted it, the match is over - NO alert (the 11-19 two)");
            Check(InPlayWatch.UnpairedWhy(heldPre, began, now, false, 300) is null,
                  "unpaired: held but not live-priced = nothing to see");
            Check(InPlayWatch.Held(heldPre) && !InPlayWatch.Held(nothing), "Held = the sidecar has the token's own entry");
            Check(InPlayWatch.UnpairedWhy(nothing, now.AddHours(-4), now, false, 300) is null,
                  "unpaired: listed start more than 3 h ago = no 'unknown' alert");
            Check(InPlayWatch.UnpairedWhy(nothing, now.AddMinutes(30), now, false, 300) is null,
                  "unpaired: not started yet = no alert");
        }

        // ── End-of-day report: the day's last block, by the sidecar's day labels (2026-12-22) ────────────────────
        {
            static DateTime U(int d, int h, int m) => new(2026, 12, d, h, m, 0, DateTimeKind.Utc);
            static List<(DateTime Open, DateTime Close, string? Day)> Plan(params (DateTime O, DateTime C, string? D)[] w)
                => w.Select(x => (x.O, x.C, x.D)).ToList();
            const string D21 = "2026-12-21", D22 = "2026-12-22";

            // The live plan from 12-22: 06:00 .. 03:30, the night block closing after midnight.
            var night0330 = Plan((U(21, 7, 15), U(21, 12, 15), D21), (U(21, 13, 15), U(21, 18, 15), D21),
                                 (U(21, 19, 15), U(21, 22, 15), D21), (U(21, 23, 15), U(22, 3, 30), D21),
                                 (U(22, 7, 15), U(22, 12, 15), D22));
            var f1 = Program.ReportDayFinal(night0330, U(22, 3, 31), 2);
            Check(f1 is { } a1 && a1.Close == U(22, 3, 30) && a1.Day == D21,
                  "03:30 plan: the 23:15-03:30 block ends Monday's day and is dated Monday", $"{f1}");
            Check(Program.ReportDayFinal(night0330, U(21, 18, 20), 2) is null,
                  "03:30 plan: at 18:20 the 18:15 close is NOT the day's end");

            // All night: every gap is about an hour, so no gap rule can find the turn - the labels do.
            var allNight = Plan((U(21, 5, 15), U(21, 10, 15), D21), (U(21, 11, 15), U(21, 16, 15), D21),
                                (U(21, 17, 15), U(21, 22, 15), D21), (U(21, 23, 15), U(22, 4, 0), D21),
                                (U(22, 5, 15), U(22, 10, 15), D22));
            var f2 = Program.ReportDayFinal(allNight, U(22, 4, 1), 2);
            Check(f2 is { } a3 && a3.Close == U(22, 4, 0) && a3.Day == D21,
                  "all-night plan: the block closing at the 04:00 turn ends Monday", $"{f2}");
            var unlabelled = allNight.Select(w => (w.Open, w.Close, (string?)null)).ToList();
            Check(Program.ReportDayFinal(unlabelled, U(22, 4, 1), 2) is null,
                  "all-night plan WITHOUT labels: the gap rule finds no day's end (why the labels exist)");

            // A sidecar older than the labels: the gap rule, dated by close minus 4 h.
            var old = night0330.Select(w => (w.Open, w.Close, (string?)null)).ToList();
            var f3 = Program.ReportDayFinal(old, U(22, 3, 31), 2);
            Check(f3 is { } a4 && a4.Close == U(22, 3, 30) && a4.Day == D21,
                  "no labels: the 03:30 -> 07:15 gap (3.75h > 2h) still ends Monday", $"{f3}");
            var mixed = allNight.Select((w, i) => (w.Open, w.Close, i == 2 ? null : w.Day)).ToList();
            Check(Program.ReportDayFinal(mixed, U(22, 4, 1), 2) is null,
                  "one window without a label = the gap rule for all (no half-labelled guess)");

            // A mid-day break the size of the 12-14 maintenance (5.3 h) is not the day's end when the labels say so.
            var maint = Plan((U(14, 7, 15), U(14, 10, 0), "2026-12-14"), (U(14, 15, 20), U(14, 20, 15), "2026-12-14"),
                             (U(15, 7, 15), U(15, 12, 15), "2026-12-15"));
            Check(Program.ReportDayFinal(maint, U(14, 11, 0), 2) is null,
                  "labels: a 5.3 h mid-day break does not fire the day's report (the gap rule would)");
            Check(Program.ReportDayFinal(maint.Select(w => (w.Open, w.Close, (string?)null)).ToList(), U(14, 11, 0), 2) is not null,
                  "  ...and the gap rule does fire there");

            // The latest finished day-final wins; a window with nothing after it ends its day.
            var two = Plan((U(20, 23, 15), U(21, 3, 30), "2026-12-20"), (U(21, 7, 15), U(21, 12, 15), D21),
                           (U(21, 23, 15), U(22, 3, 30), D21));
            Check(Program.ReportDayFinal(two, U(22, 3, 35), 2) is { } a5 && a5.Close == U(22, 3, 30) && a5.Day == D21,
                  "two days ended: the later one is reported");
            Check(Program.ReportDayFinal(two, U(21, 13, 0), 2) is { } a6 && a6.Day == "2026-12-20",
                  "before tonight's close: yesterday's end is the latest");
        }

        Console.WriteLine();
        Console.WriteLine($"{_pass} passed, {_fail} failed.");
        return _fail == 0 ? 0 : 1;
    }
}
