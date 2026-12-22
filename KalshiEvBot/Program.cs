using System.Globalization;
using PredictionBacktester.Engine.LiveExecution;
using PredictionBacktester.Engine.Notifications;

namespace KalshiEvBot;

/// <summary>
/// M0 of the +EV taker bot: observation only.
///
/// <para>Pinnacle, de-vigged, is the fair value. Kalshi is the venue. There is no second leg, no hedge and
/// no camping — the two-leg execution problem is not solved here, it is deleted. What is given up is that
/// an arb was risk-free and a value bet is not, which is why this milestone exists: it places NOTHING, and
/// logs what it would have done so M1 can grade those signals against settlement.</para>
///
/// <para><b>The order API is not wired in this build.</b> Not gated behind a flag — absent. The only way to
/// place a trade from this project is to write the code to do it.</para>
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Contains("--self-test")) return SelfTest.Run();
        if (args.Contains("--help") || args.Contains("-h")) { Usage(); return 0; }
        // Section 10b alone, from resource_logs/ - no venue, no telemetry (so no bot-vs-load line). `--resolve`
        // prints the same section with it.
        if (args.Contains("--resources"))
        {
            try { ResourceMonitor.Report(Directory.GetCurrentDirectory(), Array.Empty<Obs>(), ArgInt(args, "--resources") ?? 7); }
            catch (Exception ex) { Console.WriteLine($"10b. RESOURCES  - could not be computed: {ex}"); return 1; }
            return 0;
        }
        // --sport ONLY NARROWS A REPORT. Without a --resolve this exe goes on to start the bot - a second Kalshi
        // WebSocket on the one account - so a stray `--sport basketball` must stop here, never run.
        if (args.Contains("--sport")
            && !(args.Contains("--resolve") || args.Contains("--resolve-deriv") || args.Contains("--resolve-shadow")))
        {
            Console.WriteLine("[SPORT] --sport narrows a report: use it with --resolve (e.g. --resolve --sport basketball). "
                            + "Nothing was started.");
            return 2;
        }

        bool once      = args.Contains("--once");
        bool verbose   = args.Contains("--verbose");
        bool bookAudit = args.Contains("--book-audit");
        string? pairsArg = ArgValue(args, "--pairs");
        // M1. Opt-in and impossible to enter by accident: without this flag no LiveExecutor is constructed,
        // so the order API is unreachable rather than merely unused.
        bool live      = args.Contains("--live");
        // --micro-bet is a LABEL, not a second configuration path. It states the intent of the run in the
        // banner and changes nothing else: the stake comes from --min-stake / EV_LIVE_STAKE_SIDE either
        // way. An earlier cut gave it its own EV_MICRO_STAKE_* pair, which meant two env vars silently
        // fighting over one knob — passing the flag would have overridden a deliberate EV_LIVE_STAKE_SIDE
        // without saying so. One knob, one source.
        bool micro = args.Contains("--micro-bet");
        // .ENV FIRST, BEFORE ANY Env() READ. FromEnvironment() loads it, but that is called ~50 lines
        // below — so every value read up here silently took its code default while .env sat unread. That
        // is not a display problem: `cfg.LiveStakePerGameUsd = stakeGame` further down OVERWRITES the
        // correctly-loaded config value with the stale one. Measured 2026-09-07: EV_LIVE_STAKE_GAME=50 ran
        // as 10, and the banner printed 10 as though it had been chosen.
        KalshiApiConfig.EnsureDotEnvLoaded();

        double stakeSide = ArgDouble(args, "--min-stake") ?? EvConfig.Env("EV_LIVE_STAKE_SIDE", 5.0);
        double stakeGame = ArgDouble(args, "--max-stake-game") ?? EvConfig.Env("EV_LIVE_STAKE_GAME", 2 * stakeSide);
        if (micro && !live)
            Console.WriteLine("[MICRO] --micro-bet is a label only; it places nothing on its own. "
                            + "Add --live to trade.");

        if (live)
        {
            Console.WriteLine($"┌─ Kalshi +EV taker bot — M1 (LIVE: REAL ORDERS){(micro ? " [MICRO-BET]" : "")} ─────────────────────");
            Console.WriteLine("│  Pinnacle de-vigged = fair value.  Kalshi WS detects, Kalshi REST values.");
            string sizingMode = (Environment.GetEnvironmentVariable("EV_LIVE_SIZING") ?? "flat")
                                .Trim().ToLowerInvariant();
            // EV_LIVE_STAKE_GAME=0 is a DERIVED cap since 2026-11-23 (two full bets at the day's equity), not "$0".
            string gameCapText = stakeGame > 0 ? $"${stakeGame:0.00}/game cap"
                                               : "per-game cap = two full bets at the day's equity";
            if (sizingMode == "kelly")
                Console.WriteLine($"│  IOC buys on every confirmed signal. KELLY sizing off live equity, {gameCapText},");
            else
                Console.WriteLine($"│  IOC buys on every confirmed signal. ${stakeSide:0.00}/side, {gameCapText},");
            Console.WriteLine(EvConfig.Env("EV_LIVE_REENTRY", 0) != 0
                ? $"│  RE-ENTRY ON: a filled side is bought again on later signals until the game holds "
                  + (stakeGame > 0 ? $"${stakeGame:0.00}." : "two full bets.")
                : "│  one FILLED entry per side. A no-fill costs nothing and may be retried.");
            if (micro)
                Console.WriteLine("│  MICRO-BET: sized to measure the FILL RATE, not to earn — at this size");
            if (micro)
                Console.WriteLine("│  the rounded-up fee is a real drag. See --resolve §8 for what it costs.");
            Console.WriteLine("│  THIS SPENDS REAL MONEY. Ctrl+C now if that was not the intention.");
            Console.WriteLine("└────────────────────────────────────────────────────────────────────────────");
            // A cap that defaults to OFF is useless on an unattended run, and silently changing the default
            // would be worse. So make its absence loud instead: the per-side and per-game caps bound one
            // market, nothing bounds the day, and settlements returning cash let the float turn over.
            // State the derivative policy IN THE BANNER, not only in the pair report thirty lines up.
            // This run may be unattended for days; "which markets is it allowed to buy" is the kind of
            // thing that must be visible at the top of the log rather than reconstructed from a
            // config file whose value at the time is no longer knowable.
            if (EvConfig.Env("EV_LIVE_DERIVATIVES", 0) > 0.5)
                Con.Line(ConsoleColor.Yellow,
                    "[DERIV] EV_LIVE_DERIVATIVES=1 - spreads and totals WILL be bought with real "
                  + "money. None of the calibration was measured on them; check --resolve section 4 "
                  + "for a settled derivative sample before leaving this running.");
            else
                Console.WriteLine("[DERIV] spreads/totals are watched and logged but NOT bought "
                                + "(EV_LIVE_DERIVATIVES=0). Their edge is unmeasured; --resolve "
                                + "section 4 splits by MarketType once some have settled.");

            double dailyCap  = EvConfig.Env("EV_LIVE_DAILY_USD", 0);
            double dailyFrac = EvConfig.Env("EV_LIVE_DAILY_FRAC", 0);
            if (dailyCap > 0 || dailyFrac > 0)
            {
                string what = dailyCap > 0 && dailyFrac > 0
                            ? $"{dailyFrac * 100:0.#}% of the day's equity or ${dailyCap:0.00}, whichever is smaller"
                            : dailyFrac > 0 ? $"{dailyFrac * 100:0.#}% of the day's equity (moves with the account)"
                            : $"${dailyCap:0.00}";
                Console.WriteLine($"[CAP] daily limit {what} — resets at local midnight, survives a restart.");
            }
            else
                Con.Line(ConsoleColor.Yellow,
                    "[CAP] NO daily spend limit set. Per-side and per-game caps bound one market; nothing "
                  + "bounds the day. Set EV_LIVE_DAILY_FRAC (or EV_LIVE_DAILY_USD) before leaving this unattended.");
        }
        else
        {
            Console.WriteLine("┌─ Kalshi +EV taker bot — M0 (OBSERVATION ONLY) ─────────────────────────────");
            Console.WriteLine("│  Pinnacle de-vigged = fair value.  Kalshi WS detects, Kalshi REST values.");
            Console.WriteLine("│  No order API is wired in this build. Nothing here can place a trade.");
            Console.WriteLine("└────────────────────────────────────────────────────────────────────────────");
        }

        // ── Credentials + pairs ───────────────────────────────────────────────────────────────────────
        var config = KalshiApiConfig.FromEnvironment();      // also loads the solution-root .env
        if (string.IsNullOrWhiteSpace(config.ApiKeyId) || string.IsNullOrWhiteSpace(config.PrivateKeyPath))
        {
            Console.WriteLine("[FATAL] KALSHI_API_KEY_ID / KALSHI_PRIVATE_KEY_PATH not set.");
            return 2;
        }

        // M1 FIRST, BEFORE ANYTHING TOUCHES THE PAIR FILE. Grading reads logged CSVs and settlement; it has
        // no interest in today's fixtures. Sitting behind the pair checks meant an empty or freshly-rescanned
        // pair file killed it outright — observed 2026-08-21, `--resolve` refused with "nothing to watch"
        // while three telemetry files sat next to it waiting to be graded. Historical data must stay
        // readable whatever the board looks like right now.
        // --resolve-deriv grades the DERIVATIVE pipeline, over its own files. The two never mix: the
        // default glob is "EvTelemetry_*.csv", and "EvDerivTelemetry_..." does not match it, so the
        // separation holds by NAMING rather than by a filter somebody could forget to apply.
        if (args.Contains("--resolve") || args.Contains("--resolve-deriv") || args.Contains("--resolve-shadow"))
        {
            // The pipeline names the FILES: "" -> EvTelemetry_*, "Deriv" -> EvDerivTelemetry_*, "Shadow" ->
            // EvShadowTelemetry_*. Each pattern pair MIRRORS the moneyline default rather than widening to
            // "EvDeriv*": a wildcard there also matches EvDerivLive_ and EvDerivFollowUp_, whose columns are
            // different — those rows would parse as telemetry and be counted as observations, quietly
            // inflating the very dataset this report exists to grade.
            string pipe = args.Contains("--resolve-deriv") ? "Deriv" : args.Contains("--resolve-shadow") ? "Shadow" : "";
            string? g = ArgValue(args, "--resolve-glob");

            // ── --sport X: ONE sport's resolve (2026-10-27) ──────────────────────────────────────────────
            // Plain --resolve picks the pipeline the sport is LOGGED in - a live sport (EV_LIVE_SPORTS) in the main
            // files, every other one in the shadow files - so `--resolve --sport basketball` just works. An explicit
            // --resolve-shadow / --resolve-deriv still wins. Calibration.SportFilter then narrows every read.
            string? sport = ArgValue(args, "--sport")?.Trim().ToLowerInvariant();
            bool autoPipe = false;
            if (sport is not null)
            {
                // Every sport the classifier can return (cricket and esports were missing from a hand-kept list).
                var known = EvSports.Known;
                if (!known.Contains(sport))
                {
                    Console.WriteLine($"[SPORT] unknown sport '{sport}' - one of: {string.Join(", ", known)}.");
                    return 2;
                }
                Calibration.SportFilter = sport;
                if (!args.Contains("--resolve-shadow") && !args.Contains("--resolve-deriv"))
                {
                    autoPipe = true;
                    pipe = EvSports.ParseLive(Environment.GetEnvironmentVariable("EV_LIVE_SPORTS")).Contains(sport) ? "" : "Shadow";
                }
                Console.WriteLine($"[RESOLVE] SPORT: {sport.ToUpperInvariant()} ONLY - every section reads {sport} rows and "
                                + $"nothing else (the {(pipe == "" ? "main" : pipe.ToLowerInvariant())} pipeline's files).");
            }
            if (pipe == "Deriv")
                Console.WriteLine("[RESOLVE] DERIVATIVES ONLY (spread/total). These are a separate "
                                + "pipeline with its own thresholds; none of the moneyline calibration "
                                + "transfers, so read this on its own terms.");
            if (pipe == "Shadow")
                Console.WriteLine("[RESOLVE] SHADOW SPORTS ONLY (not in EV_LIVE_SPORTS - observed, never traded). "
                                + "Same thresholds as tennis, so the numbers compare like for like - but every "
                                + "sport is its own test: read 4d BY SPORT, and nothing here says anything about "
                                + "tennis. There are no fills, so the fill-based sections are empty by design.");
            using var rk = new KalshiOrderClient(config);
            int rc = await ResolveAsync(rk, g, !args.Contains("--all-obs"), pipe);
            // A RETIRED sport's history sits in the files of the pipeline it ran on back then (soccer: the main
            // files), so an auto-routed sport with nothing in its pipeline tries the other one, once.
            if (rc == 3 && autoPipe)
            {
                pipe = pipe == "" ? "Shadow" : "";
                Console.WriteLine($"[RESOLVE] no {sport} rows there - trying the {(pipe == "" ? "main" : "shadow")} pipeline's files.");
                rc = await ResolveAsync(rk, g, !args.Contains("--all-obs"), pipe);
            }
            return rc == 3 ? 1 : rc;
        }

        string? pairsPath = EvPairLoader.Locate(pairsArg);
        if (pairsPath is null)
        {
            Console.WriteLine("[FATAL] cross_pairs.json not found. Pass --pairs <path> or set EV_PAIRS_FILE.");
            return 2;
        }

        List<EvPair> pairs;
        List<string> report;
        try { pairs = EvPairLoader.Load(pairsPath, out report); }
        catch (Exception ex) { Console.WriteLine($"[FATAL] reading {pairsPath}: {ex.Message}"); return 2; }

        Console.WriteLine($"[PAIRS] {pairs.Count} usable pair(s) from {pairsPath}");
        foreach (var line in report) Console.WriteLine($"[PAIRS] {line}");

        // ── Derivatives (spread/total), from the SECOND pair file ────────────────────────────────
        // Merged into one watchlist rather than kept in a parallel structure: every consumer below —
        // the feed subscription, the oracle token set, the evaluator, the snapshot loop — wants "the
        // markets we are watching", and a second list would have to be threaded through all of them
        // with an easy-to-miss branch at each. The rows carry `MarketType`, so anything that needs to
        // tell them apart can, and only the live gate currently does.
        //
        // A MISSING derivative file is not an error and must never be fatal — the derivative pairer is
        // a separate scheduler step, and a moneyline-only run is the exact behaviour this bot had for
        // its whole life to date.
        string? derivPath = EvPairLoader.LocateDerivatives(pairsPath);
        if (derivPath is null)
        {
            Console.WriteLine("[PAIRS] no derivative_pairs.json beside the moneyline file — "
                            + "moneylines only. Run pair_derivatives.py --write to add spreads/totals.");
        }
        else
        {
            try
            {
                var derivs = EvPairLoader.Load(derivPath, out var dreport);
                // Tickers are globally unique on Kalshi, so a collision means the two files disagree
                // about one market. Say so rather than letting last-write-wins pick silently.
                var seen = new HashSet<string>(pairs.Select(x => x.KalshiTicker), StringComparer.Ordinal);
                var dupes = derivs.Where(x => seen.Contains(x.KalshiTicker)).Select(x => x.KalshiTicker).ToList();
                if (dupes.Count > 0)
                    Console.WriteLine($"[PAIRS] {dupes.Count} ticker(s) appear in BOTH pair files "
                                    + $"({string.Join(", ", dupes.Take(3))}{(dupes.Count > 3 ? ", ..." : "")}) "
                                    + "— the moneyline row wins. Two rows for one ticker means the "
                                    + "pairers disagree; check which is right.");
                var added = derivs.Where(x => !seen.Contains(x.KalshiTicker)).ToList();

                // WHICH PINNACLE LEAGUES DO THESE ADD? The oracle asks the sidecar for every token it
                // holds, and the sidecar connects a league socket on first request — so a derivative on
                // a sport the moneylines do not already cover costs a NEW Pinnacle subscription, which
                // is the scarce resource. Tennis derivatives are free (same matchups already watched);
                // baseball ones are not. Reported rather than blocked: it is a budget decision, and
                // silently dropping markets would be worse than naming the cost.
                static string Lid(EvPair x) => x.YesToken.Split(':') is { Length: >= 1 } t ? t[0] : "";
                var haveLids = new HashSet<string>(pairs.Select(Lid).Where(x => x.Length > 0), StringComparer.Ordinal);
                var newLids  = added.Select(Lid).Where(x => x.Length > 0 && !haveLids.Contains(x))
                                    .Distinct(StringComparer.Ordinal).ToList();

                pairs.AddRange(added);
                Console.WriteLine($"[PAIRS] +{added.Count} derivative pair(s) from {derivPath}");
                if (newLids.Count > 0)
                    Con.Line(ConsoleColor.Yellow,
                        $"[PAIRS] these add {newLids.Count} Pinnacle league(s) not covered by the "
                      + $"moneylines (lid {string.Join(", ", newLids.Take(6))}"
                      + (newLids.Count > 6 ? ", ..." : "")
                      + ") - each is a new league socket on the sidecar. Drop them from "
                      + "sidecar/sports.py if that budget is tight.");
                foreach (var line in dreport) Console.WriteLine($"[PAIRS] {line}");
            }
            catch (Exception ex)
            {
                // Degrade to moneylines rather than refusing to start. The derivative file is the new,
                // optional half; a malformed one must not take down a bot that was working yesterday.
                Console.WriteLine($"[PAIRS] derivative file unreadable ({ex.GetType().Name}: "
                                + $"{ex.Message}) — continuing with moneylines only.");
            }
        }
        if (pairs.Count == 0)
        {
            Console.WriteLine("[FATAL] nothing to watch. Run the pairing job first — this bot never pairs, "
                            + "it reads the file the arb bot's pairing job maintains.");
            return 2;
        }

        // Stop before ANY connection. Kalshi allows one WebSocket per account, and a second one connects
        // happily and receives nothing — so "just checking the pair file" must never be able to silently
        // blind a bot that is already running.
        if (args.Contains("--check"))
        {
            int nDeriv = pairs.Count(p => p.IsDerivative);
            Console.WriteLine($"[CHECK] {pairs.Count} pair(s) "
                            + $"({pairs.Count - nDeriv} moneyline + {nDeriv} derivative), "
                            + $"{pairs.Select(p => p.KalshiTicker).Distinct().Count()} ticker(s), "
                            + $"{pairs.SelectMany(p => p.Legs).Distinct().Count()} "
                            + "Pinnacle selection(s). No connection was opened.");
            foreach (var g in pairs.GroupBy(p => p.MarketType).OrderBy(g => g.Key, StringComparer.Ordinal))
                Console.WriteLine($"        {g.Key,-10} {g.Count(),4} pair(s)   "
                                + $"{g.Select(x => x.KalshiTicker.Split('-')[0]).Distinct().Count()} series");
            foreach (var p in pairs.Take(5))
                Console.WriteLine($"        {p.KalshiTicker,-38} {Trunc(p.EventTitle, 26),-26} "
                                + $"yes={p.YesToken} no={p.NoToken}");
            if (pairs.Count > 5) Console.WriteLine($"        … and {pairs.Count - 5} more");
            return 0;
        }

        var cfg = new EvConfig();

        // ── THE LIVE-SPORT GATE (2026-10-08) ──────────────────────────────────────────────────────────
        // Moneylines of sports outside EV_LIVE_SPORTS go to the SHADOW pipeline below — or, with
        // EV_SHADOW=0, are dropped here, BEFORE the subscription lists are built, so a sport nobody is
        // watching costs no Kalshi subscription and, more to the point, no Pinnacle league socket.
        bool shadowOn = EvConfig.Env("EV_SHADOW", 1) > 0.5;
        if (!shadowOn)
        {
            int nGone = pairs.RemoveAll(p => !p.IsDerivative && !cfg.IsLiveSport(p.KalshiTicker));
            if (nGone > 0)
                Console.WriteLine($"[SHADOW ] {nGone} pair(s) of sports outside EV_LIVE_SPORTS dropped (EV_SHADOW=0).");
        }

        string sidecar = ArgValue(args, "--sidecar")
                      ?? Environment.GetEnvironmentVariable("HARDVEN_SIDECAR_URL")
                      ?? "http://127.0.0.1:8787";

        Console.WriteLine($"[CONFIG] EV_MIN={cfg.EvMin:0.####} (prescreen slack {cfg.PrescreenSlack:0.####})  "
                        + $"price window {cfg.MinPrice:0.00}-{cfg.MaxPrice:0.00}  de-vig={cfg.DeVigMethod}  "
                        + $"fee rate={EvMath.FeeRate:0.####}  sidecar={sidecar}");
        Console.WriteLine("[CONFIG] Kalshi allows ONE WebSocket per account: do not run this alongside the "
                        + "arb bot. The second connection succeeds and silently receives no books.");

        var tickers = pairs.Select(p => p.KalshiTicker).Distinct(StringComparer.Ordinal).ToList();
        // POLL THE LEG SET, NOT THE TOKEN PAIR. `Legs` is the complete outcome set (identical to
        // {Yes,No} on a two-way, all three on a 1X2), and it is what the evaluator prices from. Building
        // the poll list from Yes/No only WORKS BY ACCIDENT on soccer: across an event's three rows the
        // YesTokens happen to cover home, away and draw — but only while all three markets pair. Let the
        // Tie row fail to match and the draw token still sits in its siblings' Legs while nothing ever
        // fetches it, so every row of that event returns NoQuote forever with nothing in the log to say why.
        // ...and since 2026-10-16 only the shadow pairs inside their scope (EvSports.OracleTokens): a shadow
        // game days from its start is neither polled nor REST-checked; ShadowScopeLoopAsync brings it in.
        var tokens  = EvSports.OracleTokens(pairs, cfg, DateTime.UtcNow);

        using var kalshi    = new KalshiOrderClient(config);
        using var telemetry = new EvTelemetry();
        using var snapshots = new OracleSnapshotLog();
        var oracle = new PinnacleOracle(sidecar, tokens);
        var feed   = new KalshiBookFeed(kalshi, config, tickers);
        cfg.Live = live;
        cfg.LiveStakePerSideUsd = stakeSide;
        cfg.LiveStakePerGameUsd = stakeGame;

        // ── TWO PIPELINES, ONE PROCESS ──────────────────────────────────────────────────────────
        // Derivatives get their own evaluator, config, telemetry, snapshot log, follow-up log and
        // (when enabled) their own live executor and position store. NOTHING they produce lands in a
        // file the moneyline `--resolve` reads, so the calibration basis every M0/M1 conclusion rests
        // on cannot drift because a spread market misbehaved.
        //
        // What they SHARE is exactly what cannot be duplicated: the Kalshi WebSocket (one per account —
        // a second connects happily and receives nothing), the REST client, and the oracle's quote
        // CACHE. Sharing the cache is not a compromise: it is one /odds call for the union of tokens
        // rather than two overlapping ones, and both pipelines read the same quote for the same token
        // by definition. What is NOT shared is what each does with it — de-vig method, thresholds and
        // every guard come from `cfgD`.
        // THREE since 2026-10-08: the shadow pipeline takes moneylines of sports outside EV_LIVE_SPORTS. The
        // reload loop routes with the same function, and refreshes these three lists IN PLACE — the snapshot
        // loops hold them, and a frozen startup copy is how the moneyline snapshots silently stopped covering
        // every fixture added after a restart (fixed in the same change).
        var (mlPairs, shPairs, dvPairs) = EvSports.SplitPipelines(pairs, cfg);

        var eval   = new EvEvaluator(mlPairs, oracle, feed, kalshi, telemetry, cfg) { Verbose = verbose };
        EvLiveLog? liveLog = null;
        if (live)
        {
            liveLog = new EvLiveLog();
            var posStore = new LivePositionStore();
            eval.EnableLive(new LiveExecutor(kalshi, liveLog, cfg, posStore));
            Console.WriteLine($"[LIVE   ] {liveLog.Path}  (every order attempt, filled or not)");
            Console.WriteLine($"[STATE  ] {posStore.Path}  — {posStore.LoadNote}");
        }
        using var followUp = new FollowUpTracker(oracle, feed);
        using var cooldownLog = new CooldownLog();             // what the recheck cooldown hides - see CooldownLog.cs
        eval.SetFollowUp(followUp);
        eval.SetCooldownLog(cooldownLog);
        using var errorLog = new ErrorLog();                   // what the venue SAID when something failed
        eval.SetErrorLog(errorLog);
        using var ladderLog = new FillLadderLog();             // what each fill ACTUALLY paid, level by level
        if (eval.LiveExec is { } lx0) { lx0.Errors = errorLog; lx0.Ladders = ladderLog; }
        Console.WriteLine($"[ERRORS   ] {errorLog.Path}  (every swallowed venue error with HTTP status + Kalshi's message)");
        Console.WriteLine($"[LADDER   ] {ladderLog.Path}  (per-level fill detail: was a walk the book repricing, or us eating it?)");

        // Built only when there is something to watch, so a moneyline-only run creates no stray files
        // and behaves byte-identically to before this existed. `using` on a null is a no-op.
        var cfgD = cfg.CloneForDerivatives();
        EvTelemetry?       telemetryD = dvPairs.Count > 0 ? new EvTelemetry(prefix: "EvDerivTelemetry") : null;
        OracleSnapshotLog? snapshotsD = dvPairs.Count > 0 ? new OracleSnapshotLog(prefix: "EvDerivOracleSnap") : null;
        FollowUpTracker?   followUpD  = dvPairs.Count > 0 ? new FollowUpTracker(oracle, feed, prefix: "EvDerivFollowUp") : null;
        using var _dt = telemetryD; using var _ds = snapshotsD; using var _df = followUpD;

        EvEvaluator? evalD = null;
        if (telemetryD is not null)
        {
            evalD = new EvEvaluator(dvPairs, oracle, feed, kalshi, telemetryD, cfgD)
                    { Verbose = verbose, Label = "DERIV" };
            evalD.SetFollowUp(followUpD!);
            Console.WriteLine($"[DERIV  ] {dvPairs.Count} pair(s) on a SEPARATE pipeline — own config, "
                            + $"own telemetry, own resolve. ev>={cfgD.EvMin * 100:0.##}c, "
                            + $"de-vig {cfgD.DeVigMethod}, band {cfgD.MinPrice:0.00}-{cfgD.MaxPrice:0.00}.");
            Console.WriteLine($"[DERIV  ] {telemetryD.Path}");

            // A SEPARATE position store, not just a separate log. `_spentByEvent` and the daily cap live
            // in that file; sharing it would let a derivative order consume the moneyline's daily budget
            // and vice versa, which is precisely the entanglement this split exists to prevent.
            if (cfgD.Live)
            {
                var liveLogD  = new EvLiveLog(prefix: "EvDerivLive");
                var posStoreD = new LivePositionStore(
                    System.IO.Path.Combine(Directory.GetCurrentDirectory(), "ev_deriv_live_positions.json"));
                evalD.EnableLive(new LiveExecutor(kalshi, liveLogD, cfgD, posStoreD));
                if (evalD.LiveExec is { } lxD) { lxD.Errors = errorLog; lxD.Ladders = ladderLog; }
                Con.Line(ConsoleColor.Yellow,
                    $"[DERIV  ] LIVE — derivatives WILL be bought with real money. {liveLogD.Path}");
            }
            else
                Console.WriteLine("[DERIV  ] observation only — set EV_LIVE_DERIVATIVES=1 (with --live) "
                                + "to trade them. Read --resolve-deriv first.");
        }

        // ── THE SHADOW PIPELINE (2026-10-08) ──────────────────────────────────────────────────────────
        // Moneylines of sports outside EV_LIVE_SPORTS, watched to collect a sport's evidence before a cent
        // goes on it. Its own evaluator, config (CloneForShadow: tennis's thresholds, never live), telemetry,
        // snapshot and follow-up files — nothing it logs can reach the tennis --resolve; read it with
        // --resolve-shadow — and NO executor, ever. A sport trades only by being named in EV_LIVE_SPORTS.
        //
        // Built whenever EV_SHADOW is on, even with nothing to watch yet: shadow pairs normally ARRIVE by
        // hot-reload once the pairing job is widened. Its files are created on the first row (lazy), so a
        // tennis-only day leaves nothing behind. No cooldown or error log: both are read as TENNIS evidence.
        var cfgS = cfg.CloneForShadow();
        EvTelemetry?       telemetryS = shadowOn ? new EvTelemetry(prefix: "EvShadowTelemetry", lazy: true) : null;
        OracleSnapshotLog? snapshotsS = shadowOn ? new OracleSnapshotLog(prefix: "EvShadowOracleSnap", lazy: true) : null;
        FollowUpTracker?   followUpS  = shadowOn ? new FollowUpTracker(oracle, feed, prefix: "EvShadowFollowUp", lazy: true) : null;
        using var _st = telemetryS; using var _ss = snapshotsS; using var _sf = followUpS;

        EvEvaluator? evalS = null;
        if (telemetryS is not null)
        {
            evalS = new EvEvaluator(shPairs, oracle, feed, kalshi, telemetryS, cfgS)
                    { Verbose = verbose, Label = "SHADOW" };
            evalS.SetFollowUp(followUpS!);
            string mix = string.Join(", ", shPairs.GroupBy(p => EvSports.Of(p.KalshiTicker))
                                                  .Select(g => $"{g.Key} {g.Count()}"));
            Console.WriteLine($"[SHADOW ] {shPairs.Count} pair(s){(mix.Length > 0 ? $" ({mix})" : "")} — OBSERVE-ONLY. "
                            + $"Live sports: {string.Join(",", cfg.LiveSports)} (EV_LIVE_SPORTS). Files EvShadow*_<date>.csv "
                            + "from the first row; graded by --resolve-shadow.");
            Console.WriteLine(cfg.ShadowNearOnly
                ? $"[SHADOW ] scope: a shadow game is polled only from {cfg.ShadowLeadMin:0} min before its listed start "
                + $"to {cfg.ShadowMaxLiveMin:0} min after (EV_SHADOW_NEAR_ONLY / _LEAD_MIN / _MAX_LIVE_MIN"
                + string.Concat(Environment.GetEnvironmentVariables().Keys.Cast<string>()
                        .Where(k => k.StartsWith("EV_SHADOW_MAX_LIVE_MIN_", StringComparison.OrdinalIgnoreCase))
                        .OrderBy(k => k, StringComparer.Ordinal)
                        .Select(k => $"; {k["EV_SHADOW_MAX_LIVE_MIN_".Length..].ToLowerInvariant()} "
                                   + $"{cfg.ShadowMaxLiveMinForSport(k["EV_SHADOW_MAX_LIVE_MIN_".Length..]):0} min"))
                + ") - "
                + $"{shPairs.Count(p => EvSports.ShadowActive(p, DateTime.UtcNow, cfg.ShadowLeadMin, cfg.ShadowMaxLiveMinFor(p.KalshiTicker)))} in scope now."
                : "[SHADOW ] scope: OFF (EV_SHADOW_NEAR_ONLY=0) - every shadow pair is polled from the moment it is paired.");
        }

        kalshi.RateLimitRetryLogger = i =>
        {
            Interlocked.Increment(ref eval.Stats.RateLimited);
            if (verbose) Console.WriteLine($"[429] {i.Method} {i.Path} backing off {i.DelaySeconds:0.##}s "
                                         + $"(attempt {i.Attempt}/{i.MaxAttempts})");
        };

        Console.WriteLine($"[TELEMETRY] {telemetry.Path}");
        Console.WriteLine($"[FOLLOWUP ] {followUp.Path}  (both venues re-read at "
                        + $"{followUp.CheckpointsDescription} after every candidate — closing-line value)");
        Console.WriteLine($"[SNAPSHOT ] {snapshots.Path}  (every {EvConfig.Env("EV_SNAPSHOT_MIN", 5):0} min, "
                        + "oracle only — this is what M1 grades soonest)");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        // BEFORE the evaluator starts. M changes EV, the IOC limit and the Kelly size, and it is a live
        // per-series field that can move under a running bot — so it is read once here rather than assumed,
        // and a non-standard value is shouted in the banner instead of being discovered from a losing month.
        // Resolve the trading shard BEFORE the first bankroll read, so equity is scoped correctly from
        // the very first snapshot rather than defaulting to shard 0's balance.
        // FROM A LIVE-SPORT PAIR ONLY (TradingShard.cs, 2026-12-11): this used `pairs`, every sport, and the first of
        // those was a shadow CS2 market on shard 0 - $0.00 read, $0 sizing all day, money untouched on shard 3.
        {
            int? fromLive = null;
            EvPair? firstLive;
            lock (mlPairs) firstLive = mlPairs.FirstOrDefault();
            if (firstLive is not null) fromLive = await kalshi.TryExchangeIndexAsync(firstLive.KalshiTicker);
            var pick = TradingShard.AtStartup(fromLive, firstLive?.KalshiTicker, TradingShard.Load(TradingShard.DefaultPath));
            _tradingShard  = Math.Max(0, pick.Shard);
            _shardKnown    = pick.Shard >= 0;
            _shardConfirmed = pick.Confirmed;
            if (pick.Confirmed) SaveTradingShard(pick.Shard, firstLive!.KalshiTicker);
            if (live || pick.Shard < 0)
                Console.WriteLine(pick.Shard >= 0 ? $"[SHARD  ] trading shard {pick.Shard}, {pick.Source}."
                                                  : $"[SHARD  ] trading shard {pick.Source}: no tennis pair in the file yet and "
                                                  + "none remembered, so today's balance is read when the first one loads "
                                                  + "(nothing can be ordered before that).");
        }
        await eval.PrimeFeeMultipliersAsync(cts.Token);
        if (evalD is not null) await evalD.PrimeFeeMultipliersAsync(cts.Token);
        if (evalS is not null) await evalS.PrimeFeeMultipliersAsync(cts.Token);

        var feedTask   = feed.RunAsync(cts.Token);
        var oracleTask = oracle.RunAsync(cts.Token);
        var evalTask   = eval.RunAsync(cts.Token);
        evalD?.SetErrorLog(errorLog);
        var evalDTask  = evalD?.RunAsync(cts.Token) ?? Task.CompletedTask;
        var evalSTask  = evalS?.RunAsync(cts.Token) ?? Task.CompletedTask;

        // Both triggers feed the same queue. Kalshi ticking is one source of signals; Pinnacle moving is
        // the other, and a bot woken only by Kalshi would never see the second kind at all.
        feed.OnBookChanged += eval.Nudge;
        oracle.OnPolled    += eval.SweepAll;
        // Nudge returns immediately for a ticker the evaluator does not hold, so fanning every book
        // update to both costs a dictionary miss and keeps the feed ignorant of the split.
        if (evalD is not null)
        {
            feed.OnBookChanged += evalD.Nudge;
            oracle.OnPolled    += evalD.SweepAll;
        }
        if (evalS is not null)
        {
            feed.OnBookChanged += evalS.Nudge;
            oracle.OnPolled    += evalS.SweepAll;
        }

        // ── Discord: report and remote control ───────────────────────────────────────────────────
        // WHY THE LISTENER CANNOT HURT TRADING. It is a poll loop on its own task; every failure inside it
        // is swallowed and logged, it holds no lock the evaluator wants, and `resolve` runs OUT OF PROCESS.
        // No-ops entirely unless BOTH a bot token and a channel id are set, so an unconfigured run is
        // byte-identical to before.
        var discord = new DiscordNotifier(Environment.GetEnvironmentVariable("DISCORD_WEBHOOK_URL"),
                                          botName: "KalshiEvBot");
        _alert = m => _ = discord.AlertAsync(m);               // the balance check's one line when it holds equity back
        var started = DateTime.UtcNow;

        async Task<string> BuildStatusAsync()
        {
            await Task.CompletedTask;
            var up = DateTime.UtcNow - started;
            var sb = new System.Text.StringBuilder();
            sb.Append(live ? "**EV bot — LIVE**" : "**EV bot — observing (M0)**");
            sb.AppendLine($"  _up {up.TotalHours:0.0}h_");
            sb.Append($"`bankroll ${eval.BankrollUsd:0.00}   pairs {pairs.Count}   ");
            sb.AppendLine($"signals {eval.Stats.Signals}   rest {eval.Stats.RestCalls}   429s {eval.Stats.RateLimited}`");
            var ex = eval.LiveExec;
            if (ex is not null)
            {
                sb.AppendLine($"`{ex.Summary()}`");
                // The number M1 exists to produce. Called out separately from the counters so it is the
                // thing the eye lands on.
                if (ex.Attempted > 0)
                    sb.Append($"**fill rate {100.0 * ex.Filled / ex.Attempted:0.0}%** "
                            + $"({ex.Filled}/{ex.Attempted}), staked ${ex.StakedUsd:0.00}");
            }
            else sb.Append("_no orders in this build_");
            return sb.ToString();
        }

        async Task ShutdownHookAsync()
        {
            await Task.CompletedTask;
            Console.WriteLine("[DISCORD CMD] shutdown requested — cancelling.");
            cts.Cancel();
        }

        // OUT OF PROCESS ON PURPOSE. A resolve takes minutes and competes for the same Kalshi REST budget;
        // running it inline would stall screening for the whole of it. The digest script already knows how
        // to run the report and post it, so this reuses it rather than re-implementing the formatting.
        async Task RunReportAsync(string extraArgs)
        {
            string root = Directory.GetCurrentDirectory();
            string script = Path.Combine(root, "ev_report_discord.py");
            if (!File.Exists(script)) { await discord.AlertAsync($"cannot find {script}"); return; }
            string argLine = $"\"{script}\"" + (extraArgs.Length > 0 ? " " + extraArgs : "");
            var psi = new System.Diagnostics.ProcessStartInfo("python", argLine)
            { WorkingDirectory = root, UseShellExecute = false,
              RedirectStandardOutput = true, RedirectStandardError = true };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null) { await discord.AlertAsync("could not start the report process."); return; }
            await proc.WaitForExitAsync();
            if (proc.ExitCode != 0)
                await discord.AlertAsync($"report exited {proc.ExitCode} — check the console.");
        }

        // ON REQUEST = THE WHOLE THING. `ev resolve` used to post only the digest; if someone asks for
        // the report from their phone they want the file, the same drop the end of day produces.
        Task ResolveHookAsync() => RunReportAsync("--full --label \"on request\"");

        // ── EV-specific verbs. Everything the report side can produce, callable from the channel. ──
        // Each one is a separate out-of-process run of the report script (see RunReportAsync), so none
        // of them can touch the screening loop. `health` is the exception: it reads the sidecar's own
        // status endpoints (local HTTP, no venue traffic) and formats the feed-health numbers directly.
        async Task<bool> EvVerbAsync(string verb, string args)
        {
            switch (verb)
            {
                case "radar":
                    await discord.AlertAsync("running the rolling-health radar (~30s).");
                    await RunReportAsync("--radar");
                    return true;
                case "digest":
                case "summary":
                    await discord.AlertAsync("running the report digest (~30s).");
                    await RunReportAsync("");
                    return true;
                case "section":
                case "sec":
                    if (args.Length == 0)
                    {
                        await discord.AlertAsync("which one? `ev section <n>` - 1 coverage · 2 calibration · 3 pooled bias · "
                            + "4/4b/4c/4d/4e splits+guards · 5 signals · 6 when will we know · 7 live path · "
                            + "8 stake scaling · 9 convergence · 10 cooldown shadow · 11 radar");
                        return true;
                    }
                    await discord.AlertAsync($"fetching section {args} (~30s).");
                    await RunReportAsync($"--section {args.Split(' ')[0]}");
                    return true;
                case "cooldown":  await RunReportAsync("--section 10"); return true;
                case "caps":
                case "live":      await RunReportAsync("--section 7");  return true;
                case "clv":
                    await discord.AlertAsync("running the pre-match CLV script.");
                    await RunReportAsync("--script clv");
                    return true;
                case "settlements":
                case "flags":
                    await discord.AlertAsync("checking settlements for walkover/retirement flags.");
                    await RunReportAsync("--script settlements");
                    return true;
                case "forward":
                    await discord.AlertAsync("scoring the pre-registered give-back forward test.");
                    await RunReportAsync("--script forward");
                    return true;
                case "health":
                case "feed":
                    await discord.AlertAsync(await SidecarHealthAsync(sidecar));
                    return true;
                default:
                    return false;
            }
        }

        const string EvHelp =
            "**EV bot** (address as `ev <verb>` or `all <verb>`)\n"
          + "`ev status` — bankroll, pairs, signals, fill rate\n"
          + "`ev health` — feed: sockets, SUBACKs, page-WS, silence, session\n"
          + "`ev radar` — the rolling 200-fill health check (what each block posts by default)\n"
          + "`ev resolve` — the FULL `--resolve` report as an attachment (the end-of-day drop)\n"
          + "`ev digest` — the short digest of every section\n"
          + "`ev section <n>` — one section (1..11, 4b/4c/4d/4e) · `ev cooldown` = §10 · `ev live` = §7\n"
          + "`ev clv` — pre-match CLV vs Pinnacle's close · `ev settlements` — walkover/retirement flags\n"
          + "`ev forward` — the pre-registered give-back forward test (rules fixed 2026-10-27)\n"
          + "`ev close` — stop the EV bot (the sidecar stays up)";

        var cmdListener = new DiscordCommandListener(
            Environment.GetEnvironmentVariable("DISCORD_BOT_TOKEN"),
            Environment.GetEnvironmentVariable("DISCORD_CHANNEL_ID"),
            reply:      m => discord.AlertAsync(m),
            onStatus:   BuildStatusAsync,
            onShutdown: ShutdownHookAsync,
            sidecarBaseUrl: sidecar,          // pause/resume/force/schedule/pin still reach the sidecar
            botTag: "ev",
            onResolve: ResolveHookAsync,
            // The EV bot CONSUMES the sidecar as an odds oracle; it does not own the browser lifecycle.
            // Tearing it down on `ev close` would stop a service the operator never asked to stop.
            shutdownSidecarOnClose: false,
            onExtra: EvVerbAsync, extraHelp: EvHelp);
        if (cmdListener.Enabled)
        {
            Console.WriteLine("[DISCORD CMD] remote commands ON — address them to this bot: "
                            + "`ev status` / `ev health` / `ev radar` / `ev resolve` / `ev digest` / `ev section <n>` / "
                            + "`ev clv` / `ev settlements` / `ev forward` / `ev close` (sidecar verbs also forwarded; `commands` lists all).");
            _ = Task.Run(() => cmdListener.RunAsync(cts.Token));
        }
        if (discord.Enabled)
            _ = Task.Run(() => PerformanceLoopAsync(discord, BuildStatusAsync, cts.Token));
        if (discord.Enabled && eval.LiveExec is { } lxN)
            lxN.Notify = m => _ = discord.AlertAsync(m);       // one line on hold, one on release
        // LOCATION ATTESTATION: read now (so the startup banner says how long is left), then hourly. The
        // hourly read is what produces the 48h / 12h warnings before anything is refused.
        if (eval.LiveExec is { } lxA)
        {
            await lxA.RefreshAttestationAsync(announce: true);
            _ = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    try { await Task.Delay(TimeSpan.FromHours(1), cts.Token); } catch (OperationCanceledException) { break; }
                    try { await lxA.RefreshAttestationAsync(); } catch { }
                }
            });
        }
        // KALSHI CLOSED: while its status says trading is off, read it every EV_VENUE_POLL_SEC and resume the
        // moment it is back - without waiting for a signal to arrive (see VenueHold). An idle tick otherwise.
        foreach (var lxP in new[] { eval.LiveExec, evalD?.LiveExec }.OfType<LiveExecutor>())
            _ = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(5), cts.Token); } catch (OperationCanceledException) { break; }
                    try { await lxP.PollVenueAsync(); } catch { }
                }
            });
        // THE END-OF-DAY DROP. Fires once, a set delay after the LAST work window closes, and posts the
        // complete report as an attachment so the day can be read (and pasted) away from the machine.
        if (discord.Enabled && EvConfig.Env("EV_REPORT_AFTER_BLOCKS", 1) > 0)
            _ = Task.Run(() => FinalBlockReportLoopAsync(sidecar, discord, RunReportAsync, cts.Token));

        // ONE balance read, mirrored to the derivative and shadow pipelines. Independent reads would drift
        // apart and the telemetry files would stop being comparable — the one thing the split must not cost.
        var mirrors = new[] { evalD, evalS };
        await RefreshBankrollAsync(kalshi, eval, cfg, announce: true, mirrors: mirrors);

        // ── KELLY PREFLIGHT ───────────────────────────────────────────────────────────────────────────
        // A floor set above what Kelly can ever ask for does not throw, log, or fail a health check — the
        // bot runs, screens, finds signals, and places NOTHING. That is indistinguishable from a quiet
        // slate. Kelly's ceiling here is equity * MaxTradeFrac (the hard per-trade cap), so the test is
        // arithmetic and can be done before the first order rather than inferred from a silent afternoon.
        if (live && cfg.LiveSizing == "kelly" && !_shardKnown)
            Console.WriteLine("[KELLY ] sizing starts with the balance read, once the first tennis pair has named the "
                            + "trading shard - the floor/ceiling check runs against that read.");
        else if (live && cfg.LiveSizing == "kelly")
        {
            double ceiling = KellyCeilingUsd(eval.LiveEquityUsd, cfg.MaxTradeFrac, cfg.LiveKellyMaxUsd);
            // 0.0068 is the MEASURED median of f*alpha*beta over 1547 logged signals; it is a description
            // of this bot's own history, not a guess, and it is what makes "most signals" quantifiable.
            double typical = eval.LiveEquityUsd * 0.0068;
            string frac = cfg.LiveKellyFraction > 0
                        ? $"flat {cfg.LiveKellyFraction:0.###} Kelly" : "Alpha (vig-based, ~0.157)";
            Console.WriteLine($"[KELLY ] sizing on REAL equity ${eval.LiveEquityUsd:0.00} — {frac}, "
                            + $"floor ${cfg.LiveKellyMinUsd:0.00}, ceiling "
                            + (cfg.LiveKellyMaxUsd > 0 ? $"${cfg.LiveKellyMaxUsd:0.00}"
                                                       : $"OFF ({cfg.MaxTradeFrac * 100:0.#}% of equity per bet only)")
                            + $", beta knee {cfg.KellyBetaKnee:0.##}/zero {cfg.KellyBetaZero:0.##}");
            Console.WriteLine($"[KELLY ] haircut: edge fed to Kelly capped at "
                            + (cfg.LiveKellyMaxEdge > 0 ? $"{cfg.LiveKellyMaxEdge * 100:0.0}c" : "OFF")
                            + $", contracts per order capped at "
                            + (cfg.LiveMaxContracts > 0 ? $"{cfg.LiveMaxContracts}" : "OFF")
                            + " (EV_LIVE_KELLY_MAX_EDGE / EV_LIVE_MAX_CONTRACTS).");
            Console.WriteLine($"[KELLY ] at this equity Kelly can ask at most ${ceiling:0.00} and typically "
                            + $"asks about ${typical:0.00}.");
            if (eval.LiveExec is { } lxCaps)
                Console.WriteLine($"[KELLY ] game cap ${lxCaps.GameCapUsd:0.00}"
                                + (cfg.LiveStakePerGameUsd > 0 ? " (EV_LIVE_STAKE_GAME)" : " (two full bets at today's equity)")
                                + (lxCaps.DailyCapUsd > 0
                                   ? $", the day stops at ${lxCaps.DailyCapUsd:0.00}"
                                     + (cfg.LiveDailyFrac > 0 ? $" ({cfg.LiveDailyFrac * 100:0.#}% of equity)" : "")
                                   : ", NO daily stop")
                                + ". Shares of equity move with the daily snapshot; nothing here needs raising by hand.");
            Console.WriteLine("[KELLY ] basis: "
                            + (cfg.LiveKellyWalkK > 0 ? $"walk-aware K={cfg.LiveKellyWalkK:0.00}" : "at the ask (walk OFF)")
                            + ", "
                            + (cfg.LiveKellyShrink > 0 ? $"shrink {cfg.LiveKellyShrink:0.00} toward the market" : "no shrink")
                            + $"   | shadow logs K={cfg.ShadowKellyWalkK:0.00} / shrink {cfg.ShadowKellyShrink:0.00} on every order"
                            + "  (EV_LIVE_KELLY_WALK_K / EV_LIVE_KELLY_SHRINK; section 7 KELLY SHADOW).");
            if (cfg.LiveKellyMinUsd >= ceiling)
                Con.Line(ConsoleColor.Red,
                    $"[KELLY ] *** THE FLOOR (${cfg.LiveKellyMinUsd:0.00}) IS ABOVE KELLY'S CEILING "
                  + $"(${ceiling:0.00}). NO ORDER CAN EVER CLEAR IT. *** The bot will screen and log exactly "
                  + "as normal and place nothing. Lower EV_LIVE_KELLY_MIN_USD or fund the shard.");
            else if (cfg.LiveKellyMinUsd > typical)
                Con.Line(ConsoleColor.Yellow,
                    $"[KELLY ] the floor is above the TYPICAL Kelly ask (${typical:0.00}), so most signals "
                  + "will be refused, not resized. Expect far fewer bets than signals — that is the floor "
                  + "gating flow, not the strategy finding nothing.");
        }
        var bankrollTask = BankrollLoopAsync(kalshi, eval, cfg, cts.Token, mirrors, mlPairs);
        var snapTask     = SnapshotLoopAsync(snapshots, oracle, feed, mlPairs, cfg, cts.Token);
        var snapDTask    = snapshotsD is not null
                         ? SnapshotLoopAsync(snapshotsD, oracle, feed, dvPairs, cfgD, cts.Token)
                         : Task.CompletedTask;
        var snapSTask    = snapshotsS is not null
                         ? SnapshotLoopAsync(snapshotsS, oracle, feed, shPairs, cfgS, cts.Token)
                         : Task.CompletedTask;
        var followTask   = followUp.RunAsync(cts.Token);
        // The side pipelines' trackers must be RUN, not just built. Schedule() only enqueues; RunAsync is
        // what writes. The derivative tracker was never started — every EvDerivFollowUp file to 2026-10-08
        // is header-only while its queue grew for the life of the process.
        var followDTask  = followUpD?.RunAsync(cts.Token) ?? Task.CompletedTask;
        var followSTask  = followUpS?.RunAsync(cts.Token) ?? Task.CompletedTask;
        // Time moves games into and out of scope without the pair file changing, so the polled set is re-derived
        // on a clock too - from the SAME lists the reload loop refreshes in place, by the SAME function.
        var scopeTask    = evalS is not null && cfg.ShadowNearOnly
                         ? ShadowScopeLoopAsync(oracle, mlPairs, dvPairs, shPairs, cfg, cts.Token)
                         : Task.CompletedTask;

        // Bank settlements WHILE THE BOT RUNS. Kalshi does not keep obscure markets available forever, so
        // resolving days later is a race we can only lose — and lose silently, since a purged market is
        // indistinguishable from one that never settled unless we recorded the difference at the time.
        //
        // It watches EVERY ticker ever seen this session, not just the current watchlist: yesterday's
        // fixtures leave the pair file the moment they finish, which is exactly when their result appears.
        var everSeen  = new HashSet<string>(tickers, StringComparer.Ordinal);
        var pairsLock = new object();
        var resolver  = new SettlementResolver(kalshi);
        var settleTask = resolver.WatchAsync(
            () => { lock (pairsLock) return everSeen.ToList(); }, cts.Token);

        // Pick up new fixtures without a restart — see PairReloadLoopAsync for why this is not optional.
        var reloadTask = PairReloadLoopAsync(pairsPath, derivPath, cfg, eval, evalD, evalS, feed, oracle, pairs,
                                             mlPairs, dvPairs, shPairs, everSeen, pairsLock, cts.Token);

        if (args.Contains("--verify"))
        {
            int rc = await VerifyModeAsync(pairs, pairsPath, feed, oracle, eval, telemetry, snapshots,
                                           resolver, cfg, kalshi, cts.Token);
            cts.Cancel();
            await SafeAll(feedTask, oracleTask, evalTask, bankrollTask, snapTask, settleTask, reloadTask, followTask);
            return rc;
        }

        if (bookAudit)
        {
            await WaitWarmAsync(feed, oracle, cts.Token, TimeSpan.FromSeconds(45));
            await BookAuditAsync(feed, kalshi, oracle, pairs, ArgInt(args, "--book-audit") ?? 10);
            cts.Cancel();
            await SafeAll(feedTask, oracleTask, evalTask, bankrollTask, snapTask, settleTask, reloadTask, followTask);
            return 0;
        }

        if (once)
        {
            if (!await WaitWarmAsync(feed, oracle, cts.Token, TimeSpan.FromSeconds(45)))
                Console.WriteLine("[ONCE] feeds did not fully warm up — evaluating with what arrived.");
            await Task.Delay(3_000, cts.Token).ContinueWith(_ => { });
            SnapshotOnce(snapshots, oracle, feed, pairs, cfg);   // one oracle row per pair before we exit
            eval.SweepAll();
            // Bounded: the oracle keeps re-sweeping every few seconds, so Pending is not guaranteed to
            // reach zero on its own and an unbounded wait would simply never return.
            var drainBy = DateTime.UtcNow.AddSeconds(60);
            while (eval.Pending > 0 && DateTime.UtcNow < drainBy && !cts.IsCancellationRequested)
                await Task.Delay(200);
            await Task.Delay(3_000, cts.Token).ContinueWith(_ => { });   // let in-flight REST calls land
            PrintStatus(eval, feed, oracle, telemetry, snapshots, resolver, pairsPath);
            await resolver.ResolveAsync(tickers, CancellationToken.None);   // bank before we exit
            cts.Cancel();
            await SafeAll(feedTask, oracleTask, evalTask, bankrollTask, snapTask, settleTask, reloadTask, followTask);
            return 0;
        }

        var statusTask = StatusLoopAsync(eval, feed, oracle, telemetry, snapshots, resolver, pairsPath, cts.Token);
        // The machine-sizing recorder, a separate low-priority process (see ResourceMonitor). Report = section 10b.
        var resourceTask = ResourceMonitor.RunAsync(cts.Token);
        // IN-PLAY WATCH: silent unless Pinnacle is pricing a tennis match live that the bot is not seeing (InPlayWatch).
        // Reads the SAME moneyline list the reload loop refreshes in place; asks only the local sidecar.
        var inplayTask = InPlayWatch.Enabled
            ? new InPlayWatch(sidecar, oracle, mlPairs, pairsPath, m => discord.AlertAsync(m)).RunAsync(cts.Token)
            : Task.CompletedTask;
        await SafeAll(feedTask, oracleTask, evalTask, bankrollTask, snapTask, settleTask, reloadTask, followTask, statusTask,
                      resourceTask, inplayTask);
        // Stopped while Kalshi was closed: record the closure up to now, so --resolve still sets its signals aside.
        eval.LiveExec?.CloseOpenClosure();
        evalD?.LiveExec?.CloseOpenClosure();
        PrintStatus(eval, feed, oracle, telemetry, snapshots, resolver, pairsPath);
        Console.WriteLine($"[DONE] {telemetry.RowsWritten} row(s) → {telemetry.Path}");
        return 0;
    }

    // ── M1: grade what has been logged ────────────────────────────────────────────────────────────────
    /// <summary>
    /// Reads every telemetry and snapshot CSV in the working directory, fetches each market's settlement,
    /// and prints the calibration report. REST only — no WebSocket, so it is safe to run at any time,
    /// including while another bot holds the account's single socket.
    /// </summary>
    private static async Task<int> ResolveAsync(KalshiOrderClient kalshi, string? glob, bool dedupe,
                                                string pipe = "")
    {
        string dir = Directory.GetCurrentDirectory();
        var files = new List<string>();
        var patterns = glob is not null ? new[] { glob }
                     : new[] { $"Ev{pipe}Telemetry_*.csv", $"Ev{pipe}OracleSnap_*.csv" };
        foreach (var pattern in patterns)
            files.AddRange(Directory.GetFiles(dir, pattern));
        files = files.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f).ToList();

        if (files.Count == 0)
        {
            Console.WriteLine($"[RESOLVE] no {string.Join(" or ", patterns)} in {dir}. "
                            + "Run the bot first, or pass --resolve-glob <pattern>.");
            return Calibration.SportFilter is null ? 1 : 3;          // 3 = the caller may try the other pipeline
        }

        // Typed rows, from the per-file cache wherever the file has not changed since it was last parsed
        // (every past day). Only today's file is parsed on a normal run - see ReportCache for why this
        // stopped the report getting slower by a day's parsing every day.
        var raw = new List<Obs>();
        int rawRows = 0;
        foreach (var f in files)
        {
            var t = ReportCache.LoadTelemetry(f);
            Console.WriteLine($"[RESOLVE] {System.IO.Path.GetFileName(f),-34} {t.RawRows,6} row(s){(t.FromCache ? "  (cache)" : "")}");
            rawRows += t.RawRows;
            raw.AddRange(t.Rows);
        }
        if (rawRows == 0) { Console.WriteLine("[RESOLVE] nothing logged yet."); return 1; }
        Console.WriteLine($"[RESOLVE] {ReportCache.Summary()}");
        if (Calibration.SportFilter is { } only)
        {
            int before = raw.Count;
            raw.RemoveAll(o => !Calibration.InScope(o.Ticker));
            Console.WriteLine($"[RESOLVE] --sport {only}: {raw.Count} of {before} row(s) are {only}.");
            if (raw.Count == 0) return 3;                             // 3 = the caller may try the other pipeline
        }

        var tickers = raw.Select(o => o.Ticker).Distinct(StringComparer.Ordinal).ToList();
        Console.WriteLine($"[RESOLVE] fetching settlement for {tickers.Count} market(s)…");

        var resolver = new SettlementResolver(kalshi);
        int alreadyKnown = resolver.Known.Values.Count(r => r.Terminal);
        var settled  = await resolver.ResolveAsync(tickers);
        // "<Failed> failed" must stay the first "<n> failed" on this line: ev_report_discord.py's radar reads it there.
        Console.WriteLine($"[RESOLVE] {resolver.Fetched} fetched ({resolver.Archived} from Kalshi's historical archive), "
                        + $"{alreadyKnown} already on record, "
                        + $"{resolver.Failed} failed"
                        + (resolver.Recovered > 0 ? $" ({resolver.Recovered} more answered on the retry)" : "")
                        + $"; {settled.Values.Count(s => s.IsFinal)} final, "
                        + $"{settled.Values.Count(s => s.IsWalkover)} walkover, "
                        + $"{settled.Values.Count(s => s.IsGone)} gone from the venue.");
        Console.WriteLine($"[RESOLVE] permanent record: {resolver.Store.Path}");

        // BEST-EFFORT balance for section 7. Scoped to the SHARD these markets settle on, never the
        // account total: collateral is per shard, so the total reports headroom that cannot be spent on a
        // tennis market — the same blind spot that made the 2026-08-27 outage invisible. A failure here
        // must not cost the whole report, which is why it degrades to the logged figures instead.
        double? shardCash = null;
        int shardIdx = 0;
        try
        {
            // NEWEST tickers first, and try several. `ExchangeIndexForAsync` SWALLOWS a failed lookup and
            // returns the fallback shard (0), so a ticker the venue has forgotten resolves to 0 with no
            // error — and the oldest ticker in a weeks-long log is exactly the one most likely gone.
            // Observed 2026-08-31: the first ticker resolved to shard 0 and reported $376.30 while the bot
            // had been trading against ~$200 on shard 3. A wrong shard here is not a cosmetic error; it is
            // the same "account total vs shard float" blind spot that hid the 2026-08-27 outage.
            foreach (string t in Enumerable.Reverse(tickers).Take(6))
            {
                int idx = await kalshi.ExchangeIndexForAsync(t);
                if (idx != 0) { shardIdx = idx; break; }      // a real non-zero answer beats a fallback
            }
            shardCash = await kalshi.ShardBalanceAsync(shardIdx);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[RESOLVE] live balance unavailable ({ex.GetType().Name}) — "
                            + "section 7 will report the equity recorded in the log instead.");
        }

        // Attempts the venue refused, so Finalize can set aside the signals behind them (the window catches
        // Kalshi's maintenance; this catches the rest). Read straight from the order log - a few thousand rows.
        var venueErrors = new List<(string Ticker, string Side, DateTime At)>();
        foreach (string lf in Directory.GetFiles(dir, $"Ev{pipe}Live_*.csv"))
            foreach (var r in Csv.Read(lf))
                if (Csv.Str(r, "Status").StartsWith("error", StringComparison.OrdinalIgnoreCase)
                    && DateTime.TryParse(Csv.Str(r, "At"), CultureInfo.InvariantCulture,
                                         DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var eat))
                    venueErrors.Add((Csv.Str(r, "Ticker"), Csv.Str(r, "Side"), eat));

        Calibration.Report(Calibration.Finalize(raw, settled, venueErrors), settled, dedupe,
                           $"Ev{pipe}Live", shardCash, shardIdx, $"Ev{pipe}FollowUp");
        return 0;
    }

    // ── --verify: exercise every subsystem and print a checklist ──────────────────────────────────────
    private sealed record Chk(string Status, string Name, string Detail);

    /// <summary>
    /// Runs each subsystem once and reports PASS / WARN / FAIL per item.
    ///
    /// <para><b>Why this exists.</b> Most of what this bot does is silent between events — snapshots every
    /// five minutes, settlements every ten, a pair reload only when the pairing job writes. A few minutes of
    /// console output therefore cannot distinguish "working" from "never ran", which is the same
    /// quiet-versus-broken confusion that has bitten this project repeatedly. This forces each one to act
    /// now and says plainly what happened.</para>
    ///
    /// <para>WARN, not FAIL, is used wherever the cause is legitimately external — no matches in play, the
    /// Pinnacle session down, nothing settled yet. Those are conditions to read, not defects.</para>
    /// </summary>
    private static async Task<int> VerifyModeAsync(
        List<EvPair> pairs, string pairsPath, KalshiBookFeed feed, PinnacleOracle oracle, EvEvaluator eval,
        EvTelemetry telemetry, OracleSnapshotLog snapshots, SettlementResolver resolver, EvConfig cfg,
        KalshiOrderClient rk, CancellationToken ct)
    {
        var checks = new List<Chk>();
        void Pass(string n, string d) => checks.Add(new Chk("PASS", n, d));
        void Warn(string n, string d) => checks.Add(new Chk("WARN", n, d));
        void Fail(string n, string d) => checks.Add(new Chk("FAIL", n, d));

        // A check that throws must become a FAIL LINE, not a stack trace that abandons the remaining
        // checks. The first live run died at check 8 and reported nothing at all about 9, 10 or 11 —
        // which is the opposite of what a diagnostic is for.
        async Task Step(string name, Func<Task> body)
        {
            try { await body(); }
            catch (Exception ex) { Fail(name, $"{ex.GetType().Name}: {ex.Message}"); }
        }

        Console.WriteLine("\n══ VERIFY — exercising every subsystem once ════════════════════════════════");

        // 1. Pair file
        Pass("pair file loaded", $"{pairs.Count} pair(s) from {System.IO.Path.GetFileName(pairsPath)}");

        // 2-3. Kalshi WS
        Console.WriteLine("[verify] waiting for the Kalshi snapshot burst…");
        await WaitWarmAsync(feed, oracle, ct, TimeSpan.FromSeconds(45));
        await Task.Delay(4000, ct).ContinueWith(_ => { });
        // CONNECTED IS NOT HEALTHY. A socket that subscribed and then went silent — a failed resubscribe,
        // a venue that quietly stopped publishing — reports connected forever. Silence is the real test.
        double quiet = EvConfig.Env("EV_WS_SILENT_SEC", 120);
        if (!feed.IsConnected || feed.MessageCount == 0)
            Fail("Kalshi WebSocket", $"connected={feed.IsConnected}, messages={feed.MessageCount}. "
                                   + "If another bot holds the account's single socket, this one gets nothing.");
        else if (feed.SilenceSec > quiet)
            Warn("Kalshi WebSocket", $"connected and subscribed to {feed.TickerCount}, but SILENT for "
                                   + $"{feed.SilenceSec:0}s. Connected is not the same as receiving.");
        else
            Pass("Kalshi WebSocket", $"connected, {feed.MessageCount} message(s), {feed.TickerCount} subscribed, "
                                   + $"last frame {feed.SilenceSec:0}s ago");

        int withBooks = pairs.Select(p => p.KalshiTicker).Distinct(StringComparer.Ordinal)
                             .Count(t => feed.Top(t).HasSnapshot);
        if (withBooks > 0) Pass("Kalshi books", $"{withBooks}/{pairs.Count} market(s) have a book");
        else Fail("Kalshi books", "no market received a snapshot — the subscribe was accepted but silent");

        // 4-6. Oracle
        if (!oracle.IsConnected)
            Fail("Pinnacle oracle", $"sidecar not answering. Is it running?");
        else if (!oracle.SessionReady)
            Warn("Pinnacle oracle", "sidecar up but the Pinnacle session is DOWN — no fair value until it re-logs in");
        else
            Pass("Pinnacle oracle", $"sidecar up, session ready, polling {oracle.TokenCount} selection(s)");

        // The ODDS SOCKET, as distinct from the sidecar's HTTP being up. The sidecar answers /odds perfectly
        // well from a cache whose feed died ten minutes ago, so "oracle up" says nothing about whether new
        // prices are still arriving.
        var fh = oracle.Feed;
        if (!fh.Known)
            Warn("Pinnacle odds feed", "the venue publishes no feed health — cannot tell a quiet market from "
                                     + "a dead socket. Expected only on an adapter that predates feed_health().");
        else if (!fh.Alive || !fh.Connected)
            Fail("Pinnacle odds feed", $"{fh}");
        else if (double.IsFinite(fh.LastFrameAge) && fh.LastFrameAge > EvConfig.Env("EV_FEED_SILENT_SEC", 300))
            Warn("Pinnacle odds feed", $"{fh} — connected but nothing has arrived in a while.");
        else if (fh.Subscribed == 0 && fh.ActiveLeagues > 0)
            Warn("Pinnacle odds feed", $"{fh} — {fh.ActiveLeagues} league(s) active but NONE subscribed yet; "
                                     + "the reconciler subscribes one per tick, so this clears on its own.");
        else
            Pass("Pinnacle odds feed", $"{fh}");

        int quoted = oracle.QuoteCount, stale = oracle.StaleCount, fresh = quoted - stale;
        double freshFrac = quoted > 0 ? (double)fresh / quoted : 0;
        if (quoted == 0)
            Fail("oracle quotes", "zero selections quoted — the pair file's matches may all have finished");
        else if (fresh == 0)
            Warn("oracle quotes", $"{quoted} quoted but ALL stale (see EV_ORACLE_MAX_AGE_MS). "
                                + "Nothing can be valued while this holds.");
        else if (freshFrac < 0.25)
            // A PASS here is a lie by omission. 858 quoted / 57 fresh reported PASS while the bot was
            // working from 7% of its watchlist — the Pinnacle reader can only tab a handful of leagues, so
            // pairing far more markets than it covers does not widen coverage, it just adds selections whose
            // prices are frozen or screening-only. That is a supply problem the checklist must not hide.
            Warn("oracle quotes", $"{quoted} quoted but only {fresh} FRESH ({freshFrac:0%}) — the reader "
                                + $"covers a fraction of {oracle.TokenCount} selection(s). The bot is working "
                                + "from that fraction; the rest are frozen or screening-only. Narrow the "
                                + "pairing to leagues the reader actually tabs, or expect this yield.");
        else
            Pass("oracle quotes", $"{quoted} quoted, {fresh} fresh ({freshFrac:0%}), {stale} stale");

        // 7. A full evaluation pass
        await Step("evaluation sweep", async () =>
        {
            long rowsBefore = telemetry.RowsWritten;
            var s0 = (eval.Stats.Screened, eval.Stats.RestCalls, eval.Stats.Signals);
            eval.ClearCooldowns();   // else the live loop's recent pass throttles this one to zero REST calls
            eval.SweepAll();
            var by = DateTime.UtcNow.AddSeconds(45);
            while (eval.Pending > 0 && DateTime.UtcNow < by && !ct.IsCancellationRequested) await Task.Delay(200);
            await Task.Delay(4000, ct).ContinueWith(_ => { });

            long screened = eval.Stats.Screened - s0.Screened;
            long rest     = eval.Stats.RestCalls - s0.RestCalls;
            long sigs     = eval.Stats.Signals - s0.Signals;
            if (screened == 0)
                Fail("evaluation sweep", "nothing was screened — the evaluator has no pairs or no books");
            else if (rest == 0)
                Warn("evaluation sweep", $"{screened} screened, 0 REST calls. Normal when nothing is near the "
                                       + "threshold; it means the free pre-screen rejected everything.");
            else
                Pass("evaluation sweep", $"{screened} screened → {rest} REST valuation(s) → {sigs} signal(s), "
                                       + $"{telemetry.RowsWritten - rowsBefore} row(s) written");
        });

        // 8. Telemetry file, arity checked against the file itself
        await Step("signal telemetry", () =>
        {
            checks.Add(FileArityCheck("signal telemetry", telemetry.Path, EvTelemetry.Columns.Length));
            return Task.CompletedTask;
        });

        // 9. Snapshot — force one now rather than waiting for the timer
        await Step("oracle snapshot", () =>
        {
            long snapBefore = snapshots.RowsWritten;
            int wrote = SnapshotOnce(snapshots, oracle, feed, pairs, cfg);
            if (wrote == 0)
                Warn("oracle snapshot", "0 rows — no pair currently has two fresh, open Pinnacle quotes");
            else
                Pass("oracle snapshot", $"{wrote} pair(s) recorded ({snapshots.RowsWritten - snapBefore} row(s))");
            checks.Add(FileArityCheck("snapshot file", snapshots.Path, OracleSnapshotLog.Columns.Length));
            return Task.CompletedTask;
        });

        // 10. Settlement banking — force a poll now
        await Step("settlement store", async () =>
        {
            Console.WriteLine("[verify] polling settlements…");
            var tick = pairs.Select(p => p.KalshiTicker).Distinct(StringComparer.Ordinal).ToList();
            await resolver.ResolveAsync(tick, ct);
            var (fin, walk, gone, all) = resolver.Counts();
            if (!File.Exists(resolver.Store.Path))
                Fail("settlement store", "no ev_settlements.jsonl was written");
            else
                Pass("settlement store", $"{fin} final, {walk} walkover, {gone} gone, "
                                       + $"{all - fin - walk - gone} still active → "
                                       + System.IO.Path.GetFileName(resolver.Store.Path));
        });

        // 11. Pair hot-reload, exercised end to end against a COPY — the live file is never touched
        // ── The order path's two live-resolved inputs, checked WITHOUT placing anything ───────────────
        // Kalshi shards markets and requires collateral on the shard the market lives on. Both were
        // discovered the hard way on 2026-08-28 (404 market_not_found, then 404 user_not_found), and both
        // fail at ORDER time — i.e. on a real signal, with money on the line and the opportunity gone by
        // the time it is read. Everything below is a GET, so this can run before every session.
        try
        {
            var probe = pairs.FirstOrDefault();
            if (probe is not null)
            {
                int shard = await rk.ExchangeIndexForAsync(probe.KalshiTicker);
                double mult = await rk.FeeMultiplierForAsync(probe.KalshiTicker);
                Pass("exchange shard resolves", $"{probe.KalshiTicker} -> shard {shard} (read from the market, "
                                              + "not assumed; a hardcoded 0 is what broke orders on 08-27)");
                long cents = await rk.GetBalanceCentsAsync();
                Pass("fee multiplier resolves", $"{probe.KalshiTicker.Split('-')[0]} M={mult:0.##}"
                                              + (Math.Abs(mult - 1.0) < 1e-9 ? " (standard)" : "  NON-STANDARD"));
                var bad = rk.UnknownFeeTypes;
                if (bad.Count > 0) Fail("fee shape known", "unimplemented fee_type on " + string.Join(", ", bad));
                else Pass("fee shape known", "quadratic — the form our arithmetic implements");
                // Collateral is PER SHARD: a funded account on shard 0 still cannot trade shard 3.
                double onShard = await rk.ShardBalanceAsync(shard);
                if (onShard <= 0)
                    Fail("collateral on the trading shard",
                         $"$0.00 on shard {shard} — every order will 404 user_not_found. "
                       + "Transfer via /portfolio/intra_exchange_instance_transfer.");
                else if (onShard < cfg.LiveStakePerGameUsd)
                    Warn("collateral on the trading shard",
                         $"${onShard:0.00} on shard {shard} — below one game's cap (${cfg.LiveStakePerGameUsd:0.00}).");
                else
                    Pass("collateral on the trading shard",
                         $"${onShard:0.00} on shard {shard} (total account ${cents / 100.0:0.00})");
            }
        }
        catch (Exception ex) { Fail("order-path preflight", $"{ex.GetType().Name}: {ex.Message}"); }

        // LOCATION ATTESTATION - lapsed on 2026-09-24 and refused two days of orders while every other
        // check on this list read PASS. It is the one precondition that expires on a calendar.
        await Step("location attestation", async () =>
        {
            var exp = await rk.GetLocationAttestationExpiryAsync();
            var left = exp is { } e ? e - DateTime.UtcNow : TimeSpan.Zero;
            if (exp is null) Fail("location attestation", "never attested - open the Kalshi app or website to verify location");
            else if (left <= TimeSpan.Zero) Fail("location attestation", $"LAPSED at {exp:ddd dd MMM HH:mm}Z - every order will 403. Open the Kalshi app or website.");
            else if (left < TimeSpan.FromHours(48)) Warn("location attestation", $"expires {exp:ddd dd MMM HH:mm}Z (in {left.TotalHours:0}h) - renew soon");
            else Pass("location attestation", $"valid until {exp:ddd dd MMM HH:mm}Z ({left.TotalDays:0.0} days)");
        });

        checks.Add(await VerifyReloadAsync(pairsPath, ct));

        // ── Report ────────────────────────────────────────────────────────────────────────────────────
        Console.WriteLine("\n── RESULTS ─────────────────────────────────────────────────────────────────");
        foreach (var c in checks)
        {
            Console.ForegroundColor = c.Status == "PASS" ? ConsoleColor.Green
                                    : c.Status == "WARN" ? ConsoleColor.DarkYellow : ConsoleColor.Red;
            Console.Write($"  {c.Status}  ");
            Console.ResetColor();
            Console.WriteLine($"{c.Name,-20} {c.Detail}");
        }
        int fails = checks.Count(c => c.Status == "FAIL"), warns = checks.Count(c => c.Status == "WARN");
        Console.WriteLine($"\n  {checks.Count - fails - warns} passed, {warns} warning(s), {fails} failure(s)");
        Console.WriteLine("\n  Not exercised here (covered by --self-test): midnight file rolling, row-arity");
        Console.WriteLine("  rejection, de-vig and Kelly arithmetic. Run --self-test for those — it needs no venue.");
        return fails == 0 ? 0 : 1;
    }

    /// <summary>Reads the file back and compares its last row's field count to the schema. Checks the
    /// artefact rather than the code path that wrote it, which is the only way to catch a drift that the
    /// in-process guard would have to be broken to miss.</summary>
    private static Chk FileArityCheck(string name, string path, int expected)
    {
        if (!File.Exists(path)) return new Chk("FAIL", name, $"file not created: {path}");
        var rows = Csv.Read(path);
        string f = System.IO.Path.GetFileName(path);
        if (rows.Count == 0) return new Chk("WARN", name, $"{f} exists but has no rows yet");
        int cols = rows[^1].Count;
        return cols == expected
            ? new Chk("PASS", name, $"{f}, {rows.Count} row(s), {cols} columns — arity matches")
            : new Chk("FAIL", name, $"{f} last row has {cols} fields, schema says {expected}");
    }

    /// <summary>
    /// Proves the hot-reload path actually fires, using a temporary COPY of the pair file.
    ///
    /// <para>The live file is never written to — the pairing job owns it. A copy is trimmed by one market,
    /// a reload loop is pointed at it, the full set is restored, and the evaluator is checked for the
    /// market coming back. Without this the reload can only be verified by waiting hours for the pairing
    /// job and hoping, which is exactly the kind of "assume it works" this bot keeps getting caught by.</para>
    /// </summary>
    private static async Task<Chk> VerifyReloadAsync(string pairsPath, CancellationToken ct)
    {
        string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                                            "evbot_reload_" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            string json = File.ReadAllText(pairsPath);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var all = doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();

            // Hold back a row the LOADER WILL KEEP. Most rows in this file are unpaired and get skipped, so
            // trimming an arbitrary one changes nothing and the check reports a meaningless "no change".
            static bool Paired(System.Text.Json.JsonElement e)
                => e.TryGetProperty("hardven_yes_token", out var y) && !string.IsNullOrWhiteSpace(y.GetString())
                && e.TryGetProperty("hardven_no_token",  out var n) && !string.IsNullOrWhiteSpace(n.GetString());

            int drop = all.FindLastIndex(Paired);
            if (drop < 0 || all.Count(Paired) < 2)
                return new Chk("WARN", "pair hot-reload", "fewer than two paired rows — nothing to exercise with");

            File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(
                all.Where((_, i) => i != drop)));
            var start = EvPairLoader.Load(tmp, out _);

            var probeEval = new EvEvaluator(start, new PinnacleOracle("", Array.Empty<string>()),
                                            new KalshiBookFeed(null!, new KalshiApiConfig(), Array.Empty<string>()),
                                            null!, null!, new EvConfig());
            int before = probeEval.PairCount;

            // Restore the full set — this is the write the loop is meant to notice.
            await Task.Delay(1100, ct);          // ensure a distinct mtime on coarse filesystem clocks
            File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(all));

            var full = EvPairLoader.Load(tmp, out _);
            int added = probeEval.UpsertPairs(full);
            int after = probeEval.PairCount;

            return after > before || added > 0
                ? new Chk("PASS", "pair hot-reload", $"reload picked up {added} market(s) ({before} → {after}); "
                                                   + "the live file was not touched")
                : new Chk("WARN", "pair hot-reload", $"no change detected ({before} → {after}) — the trimmed "
                                                   + "market may have been unpaired and skipped both times");
        }
        catch (Exception ex)
        {
            return new Chk("FAIL", "pair hot-reload", $"{ex.GetType().Name}: {ex.Message}");
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    // ── Keeping the watchlist alive ───────────────────────────────────────────────────────────────────
    /// <summary>
    /// Re-reads <c>cross_pairs.json</c> whenever the pairing job rewrites it, and wires the new markets
    /// into the feed, the oracle and the evaluator.
    ///
    /// <para><b>Without this the bot is useful for one day.</b> The watchlist was fixed at startup, so by
    /// day two every match on it has finished and none of the day's new fixtures are being watched — a
    /// fortnight's run would return a day's data and look, from the console, exactly like a healthy one.</para>
    ///
    /// <para>Markets are only ever ADDED here, never removed. A finished market costs one dead subscription
    /// and nothing else, whereas dropping it would take it out of the settlement watcher's list before its
    /// result was banked — and Kalshi does not keep obscure markets around to be asked again later.</para>
    /// </summary>
    private static async Task PairReloadLoopAsync(string path, string? derivPath, EvConfig cfg, EvEvaluator eval,
                                                  EvEvaluator? evalD, EvEvaluator? evalS, KalshiBookFeed feed,
                                                  PinnacleOracle oracle, List<EvPair> livePairs,
                                                  List<EvPair> mlList, List<EvPair> dvList, List<EvPair> shList,
                                                  HashSet<string> everSeen, object pairsLock,
                                                  CancellationToken ct)
    {
        var every = TimeSpan.FromSeconds(Math.Max(30, EvConfig.Env("EV_PAIR_RELOAD_SEC", 120)));
        // BOTH files, and a change to EITHER triggers a reload of BOTH. The scheduler rewrites them in
        // separate steps minutes apart, so watching only one would rebuild the watchlist from a
        // half-updated view — and because the reload REPLACES rather than accumulates, the untouched
        // file's markets would be dropped every time the other one moved.
        //
        // derivPath is resolved ONCE at startup, so a derivative file created later is not picked up
        // until a restart. That is deliberate: re-probing the path every tick would mean the bot's
        // watchlist could change because an unrelated job dropped a file next to it.
        var watched = new List<string> { path };
        if (derivPath is not null) watched.Add(derivPath);
        var lastWrite = watched.Select(SafeWriteTime).ToArray();
        Console.WriteLine($"[PAIRS] watching {string.Join(" + ", watched.Select(System.IO.Path.GetFileName))} "
                        + $"for updates every {every.TotalSeconds:0}s — new fixtures are picked up "
                        + "without a restart.");

        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(every, ct); } catch (OperationCanceledException) { break; }
            try
            {
                var w = watched.Select(SafeWriteTime).ToArray();
                if (!w.Where((t, i) => t > lastWrite[i]).Any()) continue;
                lastWrite = w;

                // The pairing job writes this file; a read landing mid-write yields a truncated document.
                // Treat that as "try again next tick" rather than as a reason to stop watching.
                List<EvPair> fresh;
                try { fresh = EvPairLoader.Load(path, out _); }
                catch (Exception ex)
                {
                    Console.WriteLine($"[PAIRS] reload skipped (file mid-write?): {ex.GetType().Name}");
                    lastWrite = new DateTime[watched.Count];   // force a retry next tick
                    continue;
                }
                if (fresh.Count == 0) continue;

                // A derivative file that fails to read leaves `fresh` as moneylines only — and because
                // this REPLACES the watchlist, that would silently un-watch every spread and total.
                // Skip the whole cycle instead: the current watchlist is still valid, and the next tick
                // retries. Only an EMPTY-but-readable derivative file is allowed to clear them, because
                // that is the pairer genuinely saying there are none today.
                if (derivPath is not null)
                {
                    try
                    {
                        var dfresh = EvPairLoader.Load(derivPath, out _);
                        var seen = new HashSet<string>(fresh.Select(x => x.KalshiTicker), StringComparer.Ordinal);
                        fresh.AddRange(dfresh.Where(x => !seen.Contains(x.KalshiTicker)));
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[PAIRS] reload skipped — derivative file unreadable "
                                        + $"({ex.GetType().Name}); keeping the current watchlist.");
                        lastWrite = new DateTime[watched.Count];
                        continue;
                    }
                }

                // REPLACE, don't accumulate. See ReplacePairs / SetTokens: the live watchlist is whatever the
                // pairing job currently says, and yesterday's finished fixtures must leave it or a fortnight's
                // daily re-pairs compound into thousands of dead markets swept every three seconds.
                // Each evaluator is handed ONLY its own share. Passing the union would have the moneyline
                // pipeline silently adopt every derivative — or, since 2026-10-08, every football market —
                // on the next reload, undoing the split an hour into the run rather than at startup where it
                // would be noticed. EvSports.SplitPipelines is the same function startup used.
                //
                // ROUTE FIRST, THEN SUBSCRIBE ONLY WHAT WAS ROUTED. A shadow-sport pair with the shadow
                // pipeline off is dropped right here: never handed to the moneyline evaluator, and never
                // subscribed, so it costs no Kalshi subscription and no Pinnacle league socket.
                var (ml, sh, dv) = EvSports.SplitPipelines(fresh, cfg);
                if (evalS is null) sh.Clear();
                if (evalD is null) dv.Clear();
                var (newPairs, dropped) = eval.ReplacePairs(ml);
                evalD?.ReplacePairs(dv);
                var (newShadow, droppedShadow) = evalS?.ReplacePairs(sh) ?? (0, 0);
                var routed = ml.Concat(dv).Concat(sh).ToList();
                var newTickers = routed.Select(p => p.KalshiTicker)
                                       .Where(t => !everSeen.Contains(t)).Distinct(StringComparer.Ordinal).ToList();
                feed.EnqueueSubscribe(newTickers);

                // One lock per resource, each taken consistently everywhere it is touched: `pairsLock`
                // guards everSeen (shared with the settlement watcher), the list instance guards itself
                // (shared with the snapshot loop, which locks the same instance).
                int seenCount;
                lock (pairsLock)
                {
                    foreach (var t in newTickers) everSeen.Add(t);
                    seenCount = everSeen.Count;
                }
                lock (livePairs)
                {
                    var byTicker = livePairs.ToDictionary(p => p.KalshiTicker, StringComparer.Ordinal);
                    foreach (var p in routed) byTicker[p.KalshiTicker] = p;
                    livePairs.Clear();
                    livePairs.AddRange(byTicker.Values);
                }
                // THE SNAPSHOT LOOPS HOLD THESE THREE INSTANCES, so their CONTENTS are replaced, never the
                // lists. Until 2026-10-08 the moneyline loop held a copy taken at startup that nothing ever
                // refreshed, so every fixture added by a reload went unsnapshotted until the next restart
                // (whole days of EvOracleSnap with zero rows while telemetry logged 50-130k).
                ReplaceContents(mlList, ml);
                ReplaceContents(dvList, dv);
                ReplaceContents(shList, sh);
                // AFTER the lists hold the new contents, and under the lock ShadowScopeLoopAsync derives its set
                // in: otherwise a scope pass that read the OLD lists could land its SetTokens after this one and
                // un-poll a just-paired tennis match for a minute.
                int newTokens, goneTokens;
                lock (OracleScopeLock)
                    (newTokens, goneTokens) = oracle.SetTokens(EvSports.OracleTokens(routed, cfg, DateTime.UtcNow));

                if (newPairs > 0 || newTokens > 0 || dropped > 0 || goneTokens > 0 || newShadow > 0 || droppedShadow > 0)
                    Console.WriteLine($"[PAIRS] reloaded: +{newPairs}/-{dropped} market(s), "
                                    + $"+{newTokens}/-{goneTokens} Pinnacle selection(s) — now "
                                    + $"{eval.PairCount} moneyline"
                                    + (evalD is not null ? $" + {evalD.PairCount} derivative" : "")
                                    + (evalS is not null ? $" + {evalS.PairCount} shadow (+{newShadow}/-{droppedShadow})" : "")
                                    + $" watched, {seenCount} ever seen (dropped markets "
                                    + "still have their settlements banked).");
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { Console.WriteLine($"[PAIRS] reload error: {ex.GetType().Name}: {ex.Message}"); }
        }
    }

    private static readonly object OracleScopeLock = new();

    /// <summary>Re-derives the oracle's polled set once a minute so shadow games enter their scope ~LEAD_MIN before
    /// their start and leave it after MAX_LIVE_MIN, whether or not the pair file changed. Tennis and derivative
    /// selections are always in the set, so a pass can only add or drop shadow selections.</summary>
    private static async Task ShadowScopeLoopAsync(PinnacleOracle oracle, List<EvPair> ml, List<EvPair> dv,
                                                   List<EvPair> sh, EvConfig cfg, CancellationToken ct)
    {
        int lastInScope = -1;
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(60), ct); } catch (OperationCanceledException) { break; }
            try
            {
                List<EvPair> shadow;
                int added, removed;
                var now = DateTime.UtcNow;
                lock (OracleScopeLock)   // read + derive + set as one step against the reload loop's (see there)
                {
                    var all = new List<EvPair>();
                    lock (ml) all.AddRange(ml);
                    lock (dv) all.AddRange(dv);
                    lock (sh) shadow = sh.ToList();
                    all.AddRange(shadow);
                    (added, removed) = oracle.SetTokens(EvSports.OracleTokens(all, cfg, now));
                }
                int inScope = shadow.Count(p => EvSports.ShadowActive(p, now, cfg.ShadowLeadMin, cfg.ShadowMaxLiveMinFor(p.KalshiTicker)));
                if (inScope != lastInScope || added > 0 || removed > 0)
                    Console.WriteLine($"[SHADOW ] scope: {inScope} of {shadow.Count} shadow pair(s) near or in play "
                                    + $"(+{added}/-{removed} Pinnacle selection(s); {oracle.TokenCount} polled in total).");
                lastInScope = inScope;
            }
            catch (Exception ex) { Console.WriteLine($"[SHADOW ] scope pass error: {ex.GetType().Name}: {ex.Message}"); }
        }
    }

    /// <summary>Swaps a shared list's contents under its own lock — the lock SnapshotOnce takes on the same
    /// instance — so a snapshot pass sees the old set or the new one, never half of each.</summary>
    internal static void ReplaceContents(List<EvPair> list, IEnumerable<EvPair> fresh)
    {
        var copy = fresh.ToList();
        lock (list) { list.Clear(); list.AddRange(copy); }
    }

    private static DateTime SafeWriteTime(string path)
    {
        try { return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue; }
        catch { return DateTime.MinValue; }
    }

    // ── Oracle snapshots ──────────────────────────────────────────────────────────────────────────────
    /// <summary>
    /// Writes one oracle row per pair on a timer. This is the cheap half of M1: it needs no Kalshi REST
    /// call and no +EV window, so the sharp-book question accumulates evidence at the rate matches are
    /// PLAYED rather than at the rate signals happen.
    /// </summary>
    private static async Task SnapshotLoopAsync(OracleSnapshotLog log, PinnacleOracle oracle,
                                                KalshiBookFeed feed, List<EvPair> pairs, EvConfig cfg,
                                                CancellationToken ct)
    {
        var every = TimeSpan.FromMinutes(Math.Max(0.5, EvConfig.Env("EV_SNAPSHOT_MIN", 5)));
        // A short first delay so the opening snapshot lands on warm books rather than an empty cache.
        try { await Task.Delay(TimeSpan.FromSeconds(20), ct); } catch (OperationCanceledException) { return; }

        while (!ct.IsCancellationRequested)
        {
            int written = SnapshotOnce(log, oracle, feed, pairs, cfg);
            if (written > 0) Console.WriteLine($"[SNAPSHOT] {written} pair(s) recorded ({log.RowsWritten} total)");
            try { await Task.Delay(every, ct); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>One pass over every pair. Skips anything the oracle cannot currently price — a snapshot of
    /// a stale or suspended quote is not an observation, it is a guess that would be graded as one.</summary>
    private static int SnapshotOnce(OracleSnapshotLog log, PinnacleOracle oracle, KalshiBookFeed feed,
                                    List<EvPair> pairs, EvConfig cfg)
    {
        int n = 0;
        List<EvPair> snapshot;
        lock (pairs) snapshot = pairs.ToList();   // the reload loop mutates this list in place
        foreach (var p in snapshot)
        {
            if (!p.LegsUsable) continue;
            // Every leg, not just the two named on the row: a 1X2 with a missing draw price has no valid S,
            // so its home and away legs are unusable too.
            var quotes = new List<OracleQuote>(p.Legs.Count);
            foreach (var tok in p.Legs)
            {
                var q = oracle.Get(tok);
                if (q is null || !q.Open || !oracle.Fresh(q)) { quotes.Clear(); break; }
                quotes.Add(q);
            }
            if (quotes.Count != p.Legs.Count) continue;
            try
            {
                log.Write(p, quotes, oracle.AgeMs(quotes[p.YesLegIndex]),
                          feed.Top(p.KalshiTicker).YesAsk, cfg.DeVigMethod);
                n++;
            }
            catch (Exception ex) { Console.WriteLine($"[SNAPSHOT] {p.KalshiTicker}: {ex.Message}"); }
        }
        return n;
    }

    /// <summary>
    /// Posts the COMPLETE <c>--resolve</c> report to Discord once a day, a delay after the final work
    /// window closes. For reading the day away from the machine.
    ///
    /// <para><b>WHY IT WAITS.</b> A report run the instant trading stops grades a slate that has not
    /// finished: tennis settles when the match ends, not when the block does, and every unsettled market is
    /// silently DROPPED from sections 5, 7 and 9 rather than counted — so an early report understates the
    /// sample and reports a P&amp;L over whichever subset happened to finish first. <c>EV_REPORT_DELAY_MIN</c>
    /// (default 30) is the grace period; it is a guess at how long the tail takes, not a measurement.</para>
    ///
    /// <para><b>WHY THE SIDECAR DECIDES WHEN.</b> The work windows are authored by the lifecycle planner and
    /// re-authored during the day (the midday pass re-optimises the afternoon against a board Pinnacle only
    /// publishes late), so "the last block" is not a clock time this process could hardcode. It is read from
    /// <c>/debug/schedule</c> each pass, which means the drop follows the plan the bot actually ran.</para>
    ///
    /// <para><b>ONCE PER DAY, ACROSS RESTARTS.</b> The date of the last send is kept in a file, not in
    /// memory: a restart in the evening would otherwise re-send, and this posts a 76KB attachment. A window
    /// that closed longer than <c>EV_REPORT_MAX_LATE_MIN</c> ago is skipped entirely, so a bot started the
    /// next morning does not drop yesterday's report as its first act.</para>
    ///
    /// <para>Every failure is swallowed. This is a convenience on its own task; it holds nothing the
    /// evaluator wants, and the report runs OUT OF PROCESS exactly as the <c>ev resolve</c> command does.</para>
    /// </summary>
    private static async Task FinalBlockReportLoopAsync(string sidecarBase, DiscordNotifier discord,
                                                        Func<string, Task> runReport, CancellationToken ct)
    {
        double delayMin   = EvConfig.Env("EV_REPORT_DELAY_MIN", 30);
        double maxLateMin = EvConfig.Env("EV_REPORT_MAX_LATE_MIN", 240);
        string marker     = Path.Combine(Directory.GetCurrentDirectory(), "ev_report_sent.txt");
        using var http    = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        bool warned = false;
        // THE PLAN IS NOT A RECORD, IT IS A FORECAST. Re-authoring PRUNES windows that have finished —
        // observed 2026-09-08: the 12:00 pass dropped that morning's 06:14-11:21 block from the plan
        // entirely. Re-authoring runs at 06:00 and 12:00 by default, so the evening block does survive the
        // half hour we wait on it. But that is a coincidence of the cadence, not a guarantee: add an
        // evening re-author hour and the block would vanish between closing and firing, and the report
        // would simply stop arriving with nothing anywhere saying why.
        //
        // So the close time is latched the moment the block ends, and the wait runs against the latch
        // rather than against the plan. (A restart inside that half hour loses the latch and falls back to
        // the plan — fine today, and the marker file still prevents a double post either way.)
        (DateTime Close, string Day)? seenFinal = null;

        string LastSent()
        {
            try { return File.Exists(marker) ? File.ReadAllText(marker).Trim() : ""; }
            catch { return ""; }
        }

        Console.WriteLine($"[REPORT] end-of-day drop ON — {delayMin:0} min after the final block closes.");
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(2), ct);

                using var resp = await http.GetAsync($"{sidecarBase.TrimEnd('/')}/debug/schedule", ct);
                if (!resp.IsSuccessStatusCode)
                {
                    // 400 = lifecycle not running. Say it ONCE: without a schedule there is no "final
                    // block", and silently doing nothing forever is the failure mode worth naming.
                    if (!warned)
                    {
                        warned = true;
                        Console.WriteLine($"[REPORT] /debug/schedule returned {(int)resp.StatusCode} — no work "
                                        + "windows to follow, so the end-of-day drop is idle "
                                        + "(needs PINNACLE_LIFECYCLE=1 on the sidecar).");
                    }
                    continue;
                }
                warned = false;

                using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (!doc.RootElement.TryGetProperty("windows_detail", out var wins)
                    || wins.ValueKind != System.Text.Json.JsonValueKind.Array || wins.GetArrayLength() == 0)
                    continue;

                // THE SCHEDULE SPANS MORE THAN ONE DAY. Measured 2026-09-08: /debug/schedule returned
                // five upcoming windows across Tue AND Wed, so "the latest close" is tomorrow evening — a
                // rule that would have sat idle every day, always chasing a block one day out. Which window
                // ends a day is decided by ReportDayFinal below.
                var plan = new List<(DateTime Open, DateTime Close, string? Day)>();
                foreach (var w in wins.EnumerateArray())
                {
                    if (!w.TryGetProperty("close", out var cEl) || !w.TryGetProperty("open", out var oEl)
                        || cEl.ValueKind != System.Text.Json.JsonValueKind.String
                        || oEl.ValueKind != System.Text.Json.JsonValueKind.String) continue;
                    const DateTimeStyles St = DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal;
                    string? d = w.TryGetProperty("day", out var dEl) && dEl.ValueKind == System.Text.Json.JsonValueKind.String
                        ? dEl.GetString() : null;
                    if (DateTime.TryParse(oEl.GetString(), CultureInfo.InvariantCulture, St, out var oo)
                        && DateTime.TryParse(cEl.GetString(), CultureInfo.InvariantCulture, St, out var cc))
                        plan.Add((oo, cc, d));
                }
                if (plan.Count == 0) continue;

                // LATCH ON CLOSE, NOT ON DUE. Waiting for the delay to elapse before noticing the block
                // would leave the whole grace period dependent on the plan still listing it.
                var fin = ReportDayFinal(plan, DateTime.UtcNow, EvConfig.Env("EV_REPORT_DAY_GAP_H", 2));
                if (fin is { } f && (seenFinal is null || f.Close > seenFinal.Value.Close))
                    seenFinal = f;
                if (seenFinal is null) continue;                             // no block has finished yet
                DateTime lastClose = seenFinal.Value.Close;

                var fireAt = lastClose.AddMinutes(delayMin);
                var now    = DateTime.UtcNow;
                if (now < fireAt) continue;                                  // still inside the grace period
                if ((now - fireAt).TotalMinutes > maxLateMin) continue;      // far too late to be this day's
                // The day a session BELONGS to, not the date it closed on: the last block closes after
                // midnight, and its close date would carry tomorrow into the label and the marker.
                string day = seenFinal.Value.Day;
                // The marker gained a "day:" prefix with that change. A marker from the older code holds the
                // CLOSE date bare, and that day would equal the next night's working day: compared as-is, the
                // first night after the switch would be skipped as "already dropped".
                string mark = "day:" + day, sent = LastSent();
                if (sent == mark || sent == lastClose.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                    continue;                                                // already dropped

                // WRITE THE MARKER FIRST. The report takes minutes; if it crashed halfway through we would
                // rather skip a day than post the attachment twice on the next pass.
                try { File.WriteAllText(marker, mark); } catch { }
                Console.WriteLine($"[REPORT] final block closed {lastClose:HH:mm}Z — posting the full report.");
                await runReport($"--full --label \"final block {day}\"");
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                Console.WriteLine($"[REPORT] end-of-day drop: {ex.GetType().Name}: {ex.Message}");
                try { await Task.Delay(TimeSpan.FromMinutes(5), ct); } catch { return; }
            }
        }
    }

    /// <summary>The LATEST window of the sidecar's plan that ends its day and has closed by <paramref name="nowUtc"/>,
    /// with the day it belongs to; null when none has.
    ///
    /// <para><b>BY THE SIDECAR'S DAY LABELS</b> (2026-12-22). Each window in /debug/schedule now carries the service
    /// day the planner authored it for ("day"), so a window is day-final when the next one belongs to another day.
    /// "The last window whose close falls on today's date" is not it: the night block closes after midnight and
    /// would fire the report mid-session. Nor is the overnight gap any more - a plan that runs all night has none.</para>
    ///
    /// <para><b>THE GAP RULE, ONLY WITHOUT LABELS</b> (a sidecar older than the labels): day-final when the next window
    /// opens more than <paramref name="gapH"/> hours later, dated by close minus 4 h. Within-day gaps measured
    /// 0.8-1.6 h in December, the overnight one 2.5-3.5 h once the night runs to 03:30, so EV_REPORT_DAY_GAP_H
    /// defaults to 2.</para>
    ///
    /// <para>A window with nothing after it is day-final either way.</para></summary>
    internal static (DateTime Close, string Day)? ReportDayFinal(
        IReadOnlyList<(DateTime Open, DateTime Close, string? Day)> plan, DateTime nowUtc, double gapH)
    {
        var ws = plan.OrderBy(w => w.Open).ToList();
        bool labelled = ws.Count > 0 && ws.All(w => DateTime.TryParseExact(w.Day, "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _));
        (DateTime Close, string Day)? best = null;
        for (int i = 0; i < ws.Count; i++)
        {
            bool dayFinal = i == ws.Count - 1 || (labelled
                ? ws[i + 1].Day != ws[i].Day
                : (ws[i + 1].Open - ws[i].Close).TotalHours > gapH);
            if (!dayFinal || ws[i].Close > nowUtc || (best is not null && ws[i].Close <= best.Value.Close)) continue;
            best = (ws[i].Close, labelled ? ws[i].Day!
                                          : ws[i].Close.AddHours(-4).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }
        return best;
    }

    /// <summary>Posts the live performance to Discord on a timer, so a session can be watched from away
    /// from the machine without asking.
    ///
    /// <para><b>Quiet by default when nothing is happening.</b> An unattended bot that posts an identical
    /// line every half hour trains the operator to ignore the channel, which is exactly when the one line
    /// that mattered gets missed. This posts only when the status TEXT has changed since the last post, and
    /// forces one through every EV_DISCORD_HEARTBEAT_MIN regardless so silence still means "alive".</para></summary>
    /// <summary>`ev health`: the feed numbers that tell a dead feed from a dead venue, straight from the
    /// sidecar's local endpoints. Never touches Pinnacle. Any failure comes back as text, not a throw.</summary>
    private static async Task<string> SidecarHealthAsync(string sidecarBase)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        try
        {
            using var h = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync(sidecarBase.TrimEnd('/') + "/health"));
            using var f = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync(sidecarBase.TrimEnd('/') + "/debug/inplay"));
            var hr = h.RootElement; var fr = f.RootElement;
            static string S(System.Text.Json.JsonElement e, string path)
            {
                foreach (string k in path.Split('.'))
                {
                    if (e.ValueKind != System.Text.Json.JsonValueKind.Object || !e.TryGetProperty(k, out e)) return "?";
                }
                return e.ValueKind == System.Text.Json.JsonValueKind.Object ? e.GetRawText() : e.ToString();
            }
            bool ready = S(hr, "session_ready") == "True";
            bool conn  = S(fr, "connected") == "True";
            string maint = S(hr, "maintenance.active") == "True" ? $"  🛠️ MAINTENANCE {S(hr, "maintenance.minutes")}m" : "";
            string sil = S(fr, "silence.backing_off") == "True" ? $"🔴 backing off {S(fr, "silence.backoff_min")}m"
                       : S(fr, "silence.suspect") == "True" ? "🟡 silent, quotes ageing"
                       : "🟢 delivering";
            return $"**EV feed** · {DateTime.Now:HH:mm}{maint}\n"
                 + $"session {(ready ? "🟢 ready" : "⚫ dark/not ready")}   socket {(conn ? "🟢 connected" : "⚫ down")}   {sil}\n"
                 + $"`quiet {S(fr, "quiet_sec")}s   frames live {S(fr, "ws_msgs.live")} / pre {S(fr, "ws_msgs.pre")}   "
                 + $"leagues {S(fr, "subscribed_leagues")} subscribed / {S(fr, "active_leagues")} active`\n"
                 + $"`SUBACKs {S(fr, "suback.granted")} granted / {S(fr, "suback.refused")} refused / {S(fr, "suback.unanswered")} unanswered   "
                 + $"page-WS {S(hr, "session.browser.page_ws_recent_2m")} frames/2min, last {S(hr, "session.browser.page_ws_last_frame_age")}s ago`\n"
                 + $"`cache {S(fr, "cache_tokens")} tokens, {S(fr, "live_now")} live now`";
        }
        catch (Exception ex)
        {
            return $"sidecar health unavailable: {ex.GetType().Name}: {ex.Message}";
        }
    }

    private static async Task PerformanceLoopAsync(DiscordNotifier discord, Func<Task<string>> status,
                                                   CancellationToken ct)
    {
        // OFF BY DEFAULT. The resolve digest posts the same figures with settlement attached, so a
        // half-hourly heartbeat is duplicate noise that trains the operator to ignore the channel - which
        // is exactly when the one message that mattered gets missed. Set EV_DISCORD_REPORT_MIN to re-enable.
        int everyMin  = (int)EvConfig.Env("EV_DISCORD_REPORT_MIN", 0);
        int beatMin   = (int)EvConfig.Env("EV_DISCORD_HEARTBEAT_MIN", 240);
        if (everyMin <= 0) return;
        string last = "";
        var lastPost = DateTime.UtcNow;
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromMinutes(everyMin), ct); }
            catch (OperationCanceledException) { break; }
            try
            {
                string now = await status();
                bool stale = (DateTime.UtcNow - lastPost).TotalMinutes >= beatMin;
                if (now == last && !stale) continue;
                await discord.AlertAsync(now);
                last = now; lastPost = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                // Never let the reporter take the bot down: it is a convenience, not a dependency.
                Console.WriteLine($"[DISCORD] performance post failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    // ── Bankroll ──────────────────────────────────────────────────────────────────────────────────────
    /// <summary>Sizing needs a bankroll even though M0 buys nothing: the Contracts column is what M1 will
    /// use to weight realised results, so a run with no bankroll logs correct EV and meaningless sizes.</summary>
    /// <summary>The local date the standing snapshot was taken for. One decision per day, then held.</summary>
    private static DateTime _bankrollDay = DateTime.MinValue;

    /// <summary>Discord, for the balance check's one line when it holds the sizing equity back. Set once Discord is
    /// built; a run without it prints the same line to the console only.</summary>
    private static Action<string>? _alert;

    /// <summary>The most one Kelly bet can be: EV_MAX_TRADE_FRACTION of equity, under EV_LIVE_KELLY_MAX_USD when that
    /// is set. 0 there is OFF (EvMath.LiveStakeUsd's own rule) - read as a $0 ceiling, the startup preflight shouted
    /// that "no order can ever clear" a floor every order clears.</summary>
    internal static double KellyCeilingUsd(double equityUsd, double maxTradeFrac, double maxUsd)
        => maxUsd > 0 ? Math.Min(equityUsd * maxTradeFrac, maxUsd) : equityUsd * maxTradeFrac;

    /// <summary>The exchange shard our markets live on, resolved from a LIVE-sport pair (see TradingShard.cs).
    /// Collateral and balances are per shard, so every money figure has to be scoped to this one.</summary>
    private static int _tradingShard;
    /// <summary>False = no live pair and nothing remembered at startup: no balance is read until one loads.</summary>
    private static bool _shardKnown;
    /// <summary>True once a live pair of THIS run has named the shard (a remembered one still gets checked).</summary>
    private static bool _shardConfirmed;

    private static void SaveTradingShard(int shard, string ticker)
    {
        try { TradingShard.Save(TradingShard.DefaultPath, shard, ticker, DateTime.UtcNow); }
        catch (Exception ex)
        {
            Con.Line(ConsoleColor.Yellow, $"[SHARD  ] could not save {Path.GetFileName(TradingShard.DefaultPath)} "
                                        + $"({ex.GetType().Name}: {ex.Message}) - this run is unaffected; the next start "
                                        + "without a tennis pair would have to wait for one.");
        }
    }

    /// <summary>Called until a live pair of this run has named the shard: asks the venue for the first live pair's
    /// shard and, when that differs from the shard today's balance was read on (or none was read yet), re-reads it
    /// there. A failed lookup changes nothing and is retried on the next pass.</summary>
    private static async Task ConfirmTradingShardAsync(KalshiOrderClient k, EvEvaluator eval, EvConfig cfg,
                                                       IReadOnlyList<EvEvaluator?>? mirrors, List<EvPair> livePairs)
    {
        EvPair? first;
        lock (livePairs) first = livePairs.FirstOrDefault();
        if (first is null) return;
        if (await k.TryExchangeIndexAsync(first.KalshiTicker) is not int shard || shard < 0) return;
        bool hadShard = _shardKnown;
        int was = _tradingShard;
        _tradingShard = shard;
        _shardKnown = _shardConfirmed = true;
        SaveTradingShard(shard, first.KalshiTicker);
        if (hadShard && was == shard)
        {
            Console.WriteLine($"[SHARD  ] confirmed: {first.KalshiTicker} trades on shard {shard}, as remembered.");
            return;
        }
        Con.Line(hadShard ? ConsoleColor.Yellow : ConsoleColor.Gray,
            hadShard ? $"[SHARD  ] the first tennis pair ({first.KalshiTicker}) trades on shard {shard}, not the remembered "
                     + $"{was} - re-reading today's balance on shard {shard}."
                     : $"[SHARD  ] trading shard {shard}, from the first tennis pair to load ({first.KalshiTicker}) - "
                     + "reading today's balance now.");
        await RefreshBankrollAsync(k, eval, cfg, announce: true, force: true, mirrors: mirrors);
    }

    /// <summary>Cash plus the liquidation value of open positions — the base Kelly should actually size
    /// against. A held contract is capital COMMITTED, not capital lost, and sizing on cash alone would
    /// shrink the stake merely because a position is open rather than because the account got smaller.
    ///
    /// <para>Positions are valued at the BID, which is what we could really get out at, and the bid is
    /// derived from the OPPOSITE ask (<c>yes_bid = 1 − no_ask</c>) — the identity the book feed already
    /// relies on. That reuses the proven <see cref="EvEvaluator.AskDollars"/> reader rather than assuming a
    /// bid field exists in a payload we have never inspected. A side quoting no ask at all is valued at
    /// zero rather than guessed at.</para></summary>
    /// <summary>Spendable collateral on the trading shard: CASH, and nothing else.
    ///
    /// <para><b>Open positions are deliberately not counted.</b> An earlier cut marked them to market at
    /// the bid, which is the right way to value a portfolio and the wrong way to answer the only question
    /// this number is asked: can we place an order? Kalshi's collateralisation check runs inside the
    /// matching engine against the available balance, so a position worth $150 buys nothing — including it
    /// would report headroom that does not exist, precisely when the account is running dry.</para>
    ///
    /// <para>It also removes an N+1 fetch (one market lookup per open position) from startup.</para></summary>
    private static async Task<double> ReadShardCashAsync(KalshiOrderClient k, int shard)
        => await k.ShardBalanceAsync(shard);

    /// <summary>
    /// Decide the bankroll for TODAY, once, and hold it.
    ///
    /// <para><b>Why daily and not live.</b> Kelly sizes off the bankroll, so a balance re-read every minute
    /// makes the Contracts column — and every size-weighted figure built on it — drift under the dataset as
    /// fills and settlements land. The same signal logged twice in one day would carry different sizes for
    /// a reason that has nothing to do with the edge. One snapshot per local calendar day keeps every size
    /// within a day directly comparable, while still letting the account compound from day to day. EV never
    /// depends on this; only the size columns do.</para>
    ///
    /// <para><b>An explicit pin outranks the snapshot.</b> <c>EV_BANKROLL_USD</c> is authoritative and the
    /// balance is not read at all — that is what keeps M0 and M1 telemetry on one basis across the
    /// boundary.</para>
    /// </summary>
    /// <param name="mirrors">The derivative and shadow evaluators (either may be null), kept on the SAME
    /// numbers. Mirrored in here rather than at the call site because this runs again on every local date
    /// rollover: a startup-only copy would leave a side pipeline holding day one's equity for the rest of an
    /// unattended run, and its telemetry would record that stale figure without anything looking wrong.</param>
    private static async Task RefreshBankrollAsync(KalshiOrderClient k, EvEvaluator eval, EvConfig cfg,
                                                   bool announce, bool force = false,
                                                   IReadOnlyList<EvEvaluator?>? mirrors = null)
    {
        void Mirror(bool equity)
        {
            foreach (var m in mirrors ?? Array.Empty<EvEvaluator?>())
            {
                if (m is null) continue;
                if (equity) m.LiveEquityUsd = eval.LiveEquityUsd;
                m.BankrollUsd = eval.BankrollUsd;
            }
        }
        // TWO DIFFERENT NUMBERS, AND MIXING THEM WAS THE BUG.
        //   BankrollUsd   - the telemetry basis for Kelly's Contracts column. Frozen at EV_BANKROLL_USD so
        //                   the dataset stays comparable with every row collected since 2026-08-22.
        //   LiveEquityUsd - the real spendable money ON THE TRADING SHARD, snapshotted daily. Gates the
        //                   low-collateral floor only.
        // Flat-stake mode sizes off neither: it uses the per-side cap. So the telemetry can stay fake
        // while the floor check stays honest.
        if (cfg.BankrollFallback > 0)
        {
            eval.BankrollUsd = cfg.BankrollFallback;
            Mirror(equity: false);
            if (announce)
                Console.WriteLine($"[BANKROLL] telemetry basis ${eval.BankrollUsd:0.00} PINNED "
                                + "(EV_BANKROLL_USD) - Kelly sizing in the CSV stays comparable across the "
                                + "whole dataset. Live stakes do not use it.");
        }
        if (!force && _bankrollDay == DateTime.Now.Date) return;    // equity already snapshotted for today
        // NO SHARD YET (TradingShard.cs): reading one anyway is how 2026-12-11 sized $0 all day. _bankrollDay is left
        // alone, so the read happens as soon as ConfirmTradingShardAsync names the shard.
        if (!_shardKnown)
        {
            if (announce)
                Console.WriteLine("[EQUITY  ] not read yet: waiting for the first tennis pair to name the trading shard.");
            return;
        }
        bool firstOfDay = _bankrollDay != DateTime.Now.Date;
        try
        {
            double cash = await ReadShardCashAsync(k, _tradingShard);
            // THE BALANCE SANITY CHECK (EquityGuard, 2026-11-23). With the fixed dollar caps off, this one read sizes
            // every bet and every share-of-equity bound, so it may rise at most EV_EQUITY_MAX_DAILY_RISE a local day
            // over what an earlier day accepted; a fall is taken at once. The state file is what stops a restart from
            // re-opening the allowance. Failing to save it is said and survived - sizing goes on.
            var today = DateTime.Now.Date;
            var guard = EquityGuard.Decide(cash, today, cfg.EquityMaxDailyRise, EquityGuard.Load(EquityGuard.DefaultPath));
            try { EquityGuard.Save(EquityGuard.DefaultPath, EquityGuard.Next(guard, today)); }
            catch (Exception gx)
            {
                Con.Line(ConsoleColor.Yellow,
                    $"[EQUITY  ] balance-check state not saved ({gx.GetType().Name}: {gx.Message}) - today's figure "
                  + "stands, but a restart would compare against the previous file.");
            }
            eval.LiveEquityUsd = guard.UseUsd;
            // Only when nothing pinned it: unpinned, the telemetry basis follows the real account.
            if (cfg.BankrollFallback <= 0) eval.BankrollUsd = eval.LiveEquityUsd;
            Mirror(equity: true);
            _bankrollDay = today;
            string risePct = $"+{cfg.EquityMaxDailyRise * 100:0.#}%";
            if (announce || firstOfDay)
            {
                Console.WriteLine($"[EQUITY  ] ${cash:0.00} spendable cash on shard "
                                + $"{_tradingShard}. ONE snapshot for {_bankrollDay:ddd dd MMM} - held fixed "
                                + "all day, so nothing downstream moves as fills and settlements land.");
                if (cfg.EquityMaxDailyRise <= 0)
                    Con.Line(ConsoleColor.Yellow,
                        "[EQUITY  ] balance check OFF (EV_EQUITY_MAX_DAILY_RISE=0) - a wrong balance read would size "
                      + "every bet off it.");
                else if (guard.BaseUsd <= 0)
                    Console.WriteLine($"[EQUITY  ] balance check armed: no earlier figure, so today's read is the base. "
                                    + $"Sizing may rise at most {risePct} a day from here ({EquityGuard.DefaultPath}).");
                else if (!guard.Held)
                    Console.WriteLine($"[EQUITY  ] balance check: base ${guard.BaseUsd:0.00}, today may size up to "
                                    + $"${guard.CeilingUsd:0.00} ({risePct}) - the read is inside it.");
            }
            if (guard.Held)
            {
                Con.Line(ConsoleColor.Yellow,
                    $"[EQUITY  ] HELD: shard {_tradingShard} reads ${cash:0.00}, but sizing may rise at most {risePct} a "
                  + $"day from ${guard.BaseUsd:0.00} - sizing on ${guard.UseUsd:0.00} today. A large deposit ramps in over "
                  + $"a few days; a wrong read stops here. To take the read now: delete "
                  + $"{Path.GetFileName(EquityGuard.DefaultPath)} and restart.");
                try
                {
                    _alert?.Invoke($"⚠️ **Balance check held the sizing equity** — shard reads ${cash:0.00}, sizing on "
                                 + $"${guard.UseUsd:0.00} today (at most {risePct}/day from ${guard.BaseUsd:0.00}). A real "
                                 + "deposit ramps in by itself; to take it now, delete ev_equity_guard.json and restart.");
                }
                catch { }
            }
            // OPEN POSITIONS ARE CAPITAL, NOT LOSSES: counting cash alone would shrink the bankroll every
            // time a bet is live and grow it back on settlement, which is sizing noise with no information
            // in it. The floor below is the only thing the bankroll gates in flat-stake mode - sizing there
            // is the per-side cap, not Kelly.
            // With a derived game cap (EV_LIVE_STAKE_GAME=0) "one game's cap" is a share of this very number, so the
            // honest minimum is the Kelly floor: below it not even the smallest bet can be placed.
            double lowBar = cfg.LiveStakePerGameUsd > 0 ? cfg.LiveStakePerGameUsd : cfg.LiveKellyMinUsd;
            if (cfg.Live && eval.LiveEquityUsd < lowBar)
                Con.Line(ConsoleColor.Yellow,
                    $"[EQUITY  ] LOW: ${eval.LiveEquityUsd:0.00} on shard {_tradingShard} is under "
                  + (cfg.LiveStakePerGameUsd > 0 ? "one game's cap" : "the Kelly floor") + $" (${lowBar:0.00}). "
                  + "Orders will start failing for want of collateral; move funds with "
                  + "/portfolio/intra_exchange_instance_transfer.");
        }
        catch (Exception ex)
        {
            // DO NOT half-update. Leaving the previous day's figure standing is strictly better than sizing
            // off a zero, and the next attempt will retry because _bankrollDay was never advanced.
            if (eval.BankrollUsd <= 0) eval.BankrollUsd = cfg.BankrollFallback;
            if (announce || firstOfDay)
                Console.WriteLine($"[BANKROLL] balance read failed ({ex.GetType().Name}) — holding "
                                + $"${eval.BankrollUsd:0.00}. EV is unaffected; only the size columns are.");
        }
    }

    /// <summary>Wakes every few minutes but only ACTS on a local date rollover — the day check inside
    /// <see cref="RefreshBankrollAsync"/> makes every other tick a no-op, so this costs one balance read
    /// per day rather than one per minute.
    /// <para>Until a live pair of this run has named the trading shard it wakes every 30 s and asks
    /// (<see cref="ConfirmTradingShardAsync"/>), so a start before the first pairing run reads the balance within
    /// half a minute of the first tennis pair loading.</para></summary>
    private static async Task BankrollLoopAsync(KalshiOrderClient k, EvEvaluator eval, EvConfig cfg,
                                                CancellationToken ct, IReadOnlyList<EvEvaluator?>? mirrors = null,
                                                List<EvPair>? livePairs = null)
    {
        while (!ct.IsCancellationRequested)
        {
            bool checking = !_shardConfirmed && livePairs is not null;
            try { await Task.Delay(checking ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(5), ct); }
            catch (OperationCanceledException) { break; }
            if (checking)
            {
                try { await ConfirmTradingShardAsync(k, eval, cfg, mirrors, livePairs!); }
                catch (Exception ex) { Console.WriteLine($"[SHARD  ] check failed ({ex.GetType().Name}) - retrying in 30s."); }
            }
            await RefreshBankrollAsync(k, eval, cfg, announce: false, mirrors: mirrors);
        }
    }

    // ── The §4 decisive test ──────────────────────────────────────────────────────────────────────────
    /// <summary>
    /// Dumps the local WS ask ladder beside <c>GET /markets/{ticker}</c> for the same market at the same
    /// instant. This is the one measurement that can tell a stale book from a wrong one, and it needs the
    /// bot running — which is why it lives here rather than in a script.
    ///
    /// <para>The suspicion it exists to test: the WS ask reads a median 4c below REST, and 389 of 400
    /// measured windows opened on a book aged 0ms, so the error arrives on the tick rather than decaying
    /// into it. If the ladders here disagree on a freshly-updated market, the bug is in our book building.
    /// If they agree, the +4c came from somewhere else and §4 needs rewriting.</para>
    /// </summary>
    private static async Task BookAuditAsync(KalshiBookFeed feed, KalshiOrderClient kalshi,
                                             PinnacleOracle oracle, List<EvPair> pairs, int count)
    {
        Console.WriteLine("\n══ BOOK AUDIT — local WS ladder vs REST, same instant ══");
        Console.WriteLine("PRICE is checked against /markets, DEPTH against /markets/{ticker}/orderbook.");
        Console.WriteLine($"{"Ticker",-34} {"side",-4} {"wsAsk",8} {"restAsk",8} {"gap(c)",7} {"age(ms)",8}");

        // WHICH MARKETS TO SAMPLE. Taking them in file order sampled whatever the pairing job happened to
        // write first — which is yesterday's finished matches, i.e. dead books, exactly the ones that cannot
        // exhibit a snapshot/delta race. Order by how recently the book moved instead, so the busiest markets
        // are measured first. That is where the suspected bug would live, and it needs no timing by hand.
        var sample = pairs.Select(p => p.KalshiTicker).Distinct(StringComparer.Ordinal)
                          .Where(t => feed.Top(t).HasSnapshot)
                          .OrderBy(t => feed.Top(t).AgeMs)
                          .Take(Math.Max(1, count)).ToList();
        if (sample.Count == 0) { Console.WriteLine("(no market has a snapshot yet)"); return; }

        // Pinnacle's in-play flag, so each row says which regime it came from. A gap that only appears on a
        // fast in-play book is a completely different finding from one that appears everywhere.
        var inPlayOf = pairs.GroupBy(p => p.KalshiTicker)
                            .ToDictionary(g => g.Key,
                                          g => oracle.Get(g.First().YesToken)?.Live ?? false,
                                          StringComparer.Ordinal);
        int liveCount = sample.Count(t => inPlayOf.TryGetValue(t, out bool b) && b);
        Console.WriteLine($"Sampling {sample.Count} market(s), busiest book first — {liveCount} in-play, "
                        + $"{sample.Count - liveCount} pre-match.");
        if (liveCount == 0)
            Console.WriteLine("NOTE: nothing in-play right now. A quiet-book result does not close out the "
                            + "fast-book question — re-run while matches are actually being played.");

        var gaps = new List<double>();
        var gapsInPlay = new List<double>();
        var sizeRatios = new List<double>();
        foreach (var t in sample)
        {
            bool inPlay = inPlayOf.TryGetValue(t, out bool ip) && ip;
            var top = feed.Top(t);
            decimal ry, rn;
            List<(decimal Price, decimal Size)> restYesLadder, restNoLadder;
            try
            {
                using var doc = await kalshi.GetMarketAsync(t);
                var mkt = doc.RootElement.TryGetProperty("market", out var m) ? m : doc.RootElement;
                ry = EvEvaluator.AskDollars(mkt, yes: true);
                rn = EvEvaluator.AskDollars(mkt, yes: false);

                using var obDoc = await kalshi.GetMarketOrderBookAsync(t);
                var obRoot = obDoc.RootElement;
                var ob = obRoot.TryGetProperty("orderbook_fp", out var ofp) ? ofp
                       : obRoot.TryGetProperty("orderbook",    out var o)   ? o
                       : obRoot;
                restYesLadder = RestAskLadder(ob, yesSide: true);
                restNoLadder  = RestAskLadder(ob, yesSide: false);
            }
            catch (Exception ex) { Console.WriteLine($"{t,-34} REST failed: {ex.GetType().Name}"); continue; }

            foreach (var (side, ws, rest, restLadder) in new[]
                     { ("YES", top.YesAsk, ry, restYesLadder), ("NO", top.NoAsk, rn, restNoLadder) })
            {
                if (ws >= 1m || rest <= 0m) continue;
                double gap = (double)(rest - ws) * 100.0;
                gaps.Add(gap);
                if (inPlay) gapsInPlay.Add(gap);
                var wsLadder = feed.AskLadder(t, side == "YES");
                Console.WriteLine($"{Trunc(t, 34),-34} {side,-4} {ws,8:0.0000} {rest,8:0.0000} "
                                + $"{gap,7:+0.0;-0.0} {top.AgeMs,8:0} {(inPlay ? "LIVE" : "pre")}");
                Console.WriteLine($"       ws   {Ladder(wsLadder)}");
                Console.WriteLine($"       rest {Ladder(restLadder)}");

                // DEPTH, which the price comparison says nothing about. If these disagree by orders of
                // magnitude the two sources are on different size scales, and the Contracts column in the
                // telemetry is denominated in a unit nobody has checked.
                if (wsLadder.Count > 0 && restLadder.Count > 0 && restLadder[0].Size > 0m
                    && wsLadder[0].Price == restLadder[0].Price)
                    sizeRatios.Add((double)(wsLadder[0].Size / restLadder[0].Size));
            }
            await Task.Delay(150);   // polite spacing; this is a diagnostic, not a hot path
        }

        if (gaps.Count == 0) { Console.WriteLine("\n(nothing comparable)"); return; }
        gaps.Sort();
        static double Pct(List<double> v, double q) => v[Math.Min(v.Count - 1, (int)(v.Count * q))];
        int worse = gaps.Count(g => g > 0);
        Console.WriteLine($"\nPRICE — {gaps.Count} comparison(s):  p10 {Pct(gaps, .10):+0.0;-0.0}c   "
                        + $"median {Pct(gaps, .50):+0.0;-0.0}c   p90 {Pct(gaps, .90):+0.0;-0.0}c    "
                        + $"REST worse for us in {worse}/{gaps.Count} ({100.0 * worse / gaps.Count:0}%)");
        Console.WriteLine("A positive gap means the WS ask is optimistic — the price we would have screened "
                        + "on is cheaper than the one actually offered.");

        // The regime split is the point of the whole exercise: the original +4c came from an in-play-heavy
        // sample, so a clean pre-match result answers a question nobody asked.
        if (gapsInPlay.Count > 0)
        {
            gapsInPlay.Sort();
            Console.WriteLine($"PRICE, IN-PLAY ONLY — {gapsInPlay.Count} comparison(s):  "
                            + $"median {Pct(gapsInPlay, .50):+0.0;-0.0}c   "
                            + $"worse for us in {gapsInPlay.Count(g => g > 0)}/{gapsInPlay.Count}");
        }
        else
        {
            Console.WriteLine("PRICE, IN-PLAY ONLY — no in-play markets in this sample, so the fast-book "
                            + "case is still UNTESTED. This result covers quiet books only.");
        }

        if (sizeRatios.Count > 0)
        {
            sizeRatios.Sort();
            double med = Pct(sizeRatios, .50);
            Console.WriteLine($"\nDEPTH — {sizeRatios.Count} top-of-book size(s), ws/rest ratio:  "
                            + $"min {sizeRatios[0]:0.####}   median {med:0.####}   max {sizeRatios[^1]:0.####}");
            Console.WriteLine(Math.Abs(med - 1.0) < 0.01
                ? "Ratio ~1: both sources agree on size, so depth is whatever /orderbook reports."
                : "Ratio NOT ~1: the two sources are on DIFFERENT SIZE SCALES. Every Contracts figure in the "
                + "telemetry is then in an unverified unit — resolve before M2 sizes against it.");
        }
    }

    private static string Ladder(List<(decimal Price, decimal Size)> l)
        => l.Count == 0 ? "(empty)" : string.Join("  ", l.Select(x => $"{x.Price:0.00}x{x.Size:0.##}"));

    /// <summary>
    /// Ask ladder from a REST <c>/orderbook</c> payload. The endpoint reports BIDS on both sides, so an ask
    /// is the complement of the opposite side's bid — the same transform the WS feed applies, which is
    /// precisely what makes the two comparable.
    ///
    /// <para>Shape verified against the live API 2026-08-21, because it is not what the rest of this repo
    /// assumes: the wrapper is <c>orderbook_fp</c> (not <c>orderbook</c>), the side keys are
    /// <c>yes_dollars</c> / <c>yes</c> (not <c>yes</c> alone), and prices are DOLLAR strings
    /// (<c>"0.4300"</c>), not cent integers. Parsing it as cents yielded an empty ladder on every market and
    /// the depth check silently did nothing. Both namings are accepted so an API revision degrades to a
    /// visible mismatch rather than to silence.</para>
    /// </summary>
    private static List<(decimal Price, decimal Size)> RestAskLadder(System.Text.Json.JsonElement ob,
                                                                     bool yesSide, int depth = 3)
    {
        var levels = new List<(decimal Price, decimal Size)>();
        System.Text.Json.JsonElement arr = default;
        foreach (var key in yesSide ? new[] { "no_dollars", "no" } : new[] { "yes_dollars", "yes" })
            if (ob.TryGetProperty(key, out arr) && arr.ValueKind == System.Text.Json.JsonValueKind.Array) break;
        if (arr.ValueKind != System.Text.Json.JsonValueKind.Array) return levels;

        foreach (var lvl in arr.EnumerateArray())
        {
            var it = lvl.EnumerateArray().ToArray();
            if (it.Length < 2) continue;
            if (!TryNum(it[0], out decimal price) || !TryNum(it[1], out decimal size) || size <= 0m) continue;
            // Dollars if it carries a fraction or is <= 1; cents otherwise. A bid is a probability, so
            // "0.43" can only be dollars and "43" can only be cents — there is no ambiguous case.
            if (price > 1m) price /= 100m;
            levels.Add((Math.Round(1m - price, 4), size));
        }
        return levels.OrderBy(x => x.Price).Take(depth).ToList();   // cheapest ask first
    }

    private static bool TryNum(System.Text.Json.JsonElement el, out decimal v)
    {
        if (el.ValueKind == System.Text.Json.JsonValueKind.Number) { v = el.GetDecimal(); return true; }
        return decimal.TryParse(el.GetString(), System.Globalization.NumberStyles.Any,
                                System.Globalization.CultureInfo.InvariantCulture, out v);
    }

    // ── Plumbing ──────────────────────────────────────────────────────────────────────────────────────
    private static async Task<bool> WaitWarmAsync(KalshiBookFeed feed, PinnacleOracle oracle,
                                                  CancellationToken ct, TimeSpan limit)
    {
        Console.WriteLine("[WARMUP] waiting for the Kalshi snapshot burst and the first oracle poll…");
        var until = DateTime.UtcNow + limit;
        while (DateTime.UtcNow < until && !ct.IsCancellationRequested)
        {
            if (feed.IsConnected && feed.MessageCount > 0 && oracle.IsConnected && oracle.QuoteCount > 0)
                return true;
            await Task.Delay(500);
        }
        return false;
    }

    private static async Task StatusLoopAsync(EvEvaluator e, KalshiBookFeed f, PinnacleOracle o,
                                              EvTelemetry t, OracleSnapshotLog sn, SettlementResolver r,
                                              string pairsPath, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(30), ct); } catch (OperationCanceledException) { break; }
            // One bad print must not end the loop: an exception here faulted the task with nothing said, and the
            // status line was gone for the rest of the run (2026-10-28, a settlement-dictionary race).
            try { PrintStatus(e, f, o, t, sn, r, pairsPath); }
            catch (Exception ex) { Console.WriteLine($"[STATUS] skipped one: {ex.GetType().Name}: {ex.Message}"); }
        }
    }

    /// <summary>
    /// Two lines: the evaluation pipeline, then the long-run subsystems.
    ///
    /// <para>The second line exists so a pasted log can be read for health. Snapshots, settlement banking
    /// and the pair reload are all silent between events, so counters are the only way to tell a working
    /// quiet run from a broken one — including <c>pairfile</c>, which reports how long since the pairing
    /// job last wrote. A reload that never fires is expected if that age keeps growing, and a defect if it
    /// does not.</para>
    /// </summary>
    private static void PrintStatus(EvEvaluator e, KalshiBookFeed f, PinnacleOracle o, EvTelemetry t,
                                    OracleSnapshotLog sn, SettlementResolver r, string pairsPath)
    {
        var s = e.Stats;
        Console.WriteLine(
            $"[{DateTime.UtcNow:HH:mm:ss}] pairs {e.PairCount} | ws {(f.IsConnected ? "up" : "DOWN")} msgs {f.MessageCount} (silent {f.SilenceSec:0}s) seqgap {f.SeqGaps} resync {f.Resyncs} "
          + $"| oracle {(o.IsConnected ? "up" : "DOWN")} quotes {o.QuoteCount} stale {o.StaleCount} "
          + $"{(o.SessionReady ? "" : "SESSION-DOWN ")}"
          + $"| screened {s.Screened} (noquote {s.NoQuote} stale {s.StaleOracle} susp {s.Suspended} "
          + $"below {s.BelowPrescreen} cooldown {s.Cooldown} (hid {s.CooldownSignals} signal(s)) incomplete-book {s.IncompleteBook} unverified {s.ScreeningOnly} implausible {s.Implausible} prematch {s.PreMatch} out-of-band {s.OutOfBand} devig-split {s.DeVigSplit} source-gap {s.SourceGap} not-rising {s.NotRising} no-kinetic-hist {s.NoKineticHistory} kalshi-led {s.KalshiLed} pinnacle-led {s.PinnacleLed} venue-vanished {s.VenueVanished} venue-refused {s.VenueRefused} mkt-not-active {s.MarketNotActive}) "
          + $"| rest {s.RestCalls} fail {s.RestFailed} 429 {s.RateLimited} "
          + $"| SIGNALS {s.Signals} rejected-at-rest {s.RejectedByRest} floored {s.FlooredToZero} "
          + $"| rows {t.RowsWritten} | bankroll ${e.BankrollUsd:0.00}");

        var age = DateTime.UtcNow - SafeWriteTime(pairsPath);
        var (fin, walk, gone, all) = r.Counts();
        Console.WriteLine(
            $"           snapshots {sn.RowsWritten} → {System.IO.Path.GetFileName(sn.Path)} "
          + $"| settled {fin} final, {walk} walkover, {gone} gone, {all - fin - walk - gone} pending "
          + $"| pairfile written {(age.TotalDays > 365 ? "never" : $"{age.TotalMinutes:0}m ago")} "
          + $"| telemetry → {System.IO.Path.GetFileName(t.Path)}");
        // The venue's own socket report. Quote age cannot distinguish a quiet market from a dead feed;
        // this can, and on an unattended run it is the difference between "slow night" and "broken".
        if (o.Feed.Known) Console.WriteLine($"           pinnacle feed: {o.Feed}");
    }

    private static async Task SafeAll(params Task[] tasks)
    {
        try { await Task.WhenAll(tasks); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Console.WriteLine($"[SHUTDOWN] {ex.GetType().Name}: {ex.Message}"); }
    }

    private static string Trunc(string s, int n) => s.Length <= n ? s : s[..n];

    private static string? ArgValue(string[] a, string flag)
    {
        int i = Array.IndexOf(a, flag);
        return i >= 0 && i + 1 < a.Length && !a[i + 1].StartsWith("--") ? a[i + 1] : null;
    }

    private static int? ArgInt(string[] a, string flag)
        => int.TryParse(ArgValue(a, flag), out int v) ? v : null;

    // InvariantCulture on purpose: "--min-stake 2.5" must mean two and a half dollars on a machine whose
    // locale uses a comma decimal separator, not twenty-five.
    private static double? ArgDouble(string[] a, string flag)
        => double.TryParse(ArgValue(a, flag), NumberStyles.Any, CultureInfo.InvariantCulture, out double v)
           ? v : null;

    private static void Usage()
    {
        Console.WriteLine("""
            KalshiEvBot — +EV taker bot, M0 (observation only; places nothing).

              --self-test          run the offline arithmetic checks and exit (no venue, no network)
              --resources [days]   print report section 10b (machine resources) from resource_logs/ and exit
              --check              load + validate the pair file and exit; opens NO connection
              --resolve            grade every logged row against Kalshi settlement (REST only, no WS)
              --resolve-deriv      grade the DERIVATIVE pipeline (its own files, never mixed)
              --resolve-shadow     grade the SHADOW sports pipeline (observed, never traded)
              --sport <name>       with --resolve: ONE sport's resolve (tennis, basketball, football,
                                   baseball, hockey, soccer); finds the pipeline the sport is logged in
              --resolve-glob <p>   restrict --resolve to CSVs matching this pattern
              --all-obs            --resolve without deduping to one observation per ticker+side
              --once               warm up, evaluate every pair once, print the tally, exit
              --verify             exercise every subsystem once and print a PASS/WARN/FAIL checklist
              --book-audit [N]     dump the local WS ask ladder against REST for N markets and exit
              --pairs <path>       cross_pairs.json to read (default: HardVenArb's, or EV_PAIRS_FILE)
              --sidecar <url>      odds sidecar base URL (default: HARDVEN_SIDECAR_URL, or localhost:8787)
              --verbose            log candidates that REST rejected, and 429 back-offs

            M1 — PLACES REAL ORDERS. Nothing below trades without --live.
              --live               IOC-buy every confirmed signal. Real money.
              --micro-bet          label only: marks the run as a fill-rate test. Changes no sizing.

            Derivatives (spread/total) are loaded from derivative_pairs.json beside the moneyline
            pair file, watched and logged like any other market, and EXCLUDED from live orders.
              EV_LIVE_DERIVATIVES=1   also place real orders on spreads and totals
              EV_DERIV_PAIRS_FILE     override the derivative pair file path
              --min-stake <$>      per side (default 5); a no-fill is free and may be retried
              --max-stake-game <$> per game (default 2x the side stake)

            Environment: EV_MIN, EV_PRESCREEN_SLACK, EV_MIN_PRICE, EV_MAX_PRICE, EV_DEVIG (proportional|shin),
            EV_FEE_RATE, EV_RECHECK_COOLDOWN_MS, EV_REST_CONCURRENCY, EV_MAX_TRADE_FRACTION, EV_BANKROLL_USD,
            EV_ORACLE_POLL_MS, EV_ORACLE_MAX_AGE_MS, EV_SNAPSHOT_MIN, EV_PAIRS_FILE, HARDVEN_SIDECAR_URL,
            EV_LIVE_STAKE_SIDE, EV_LIVE_STAKE_GAME, EV_LIVE_RETRY_COOLDOWN_SEC.

            END-OF-DAY REPORT: EV_REPORT_AFTER_BLOCKS (1 = on), EV_REPORT_DELAY_MIN (30, grace for the
            slate to settle). The day's last block is read off the sidecar's day labels; only a sidecar
            without them falls back to EV_REPORT_DAY_GAP_H (2, the gap that separates one day's blocks
            from the next). EV_REPORT_MAX_LATE_MIN (240, past which a missed drop is skipped rather than posted
            late), EV_REPORT_INLINE_CHUNKS (0 = attachment only; N posts the report inline as up to N
            code blocks, and declines if it would need more). Needs DISCORD_WEBHOOK_URL and the sidecar
            running with PINNACLE_LIFECYCLE=1.

            BANKROLL: EV_BANKROLL_USD pins it outright and the balance is never read. Unset, the bot takes
            ONE snapshot per local calendar day — cash plus the bid-value of open positions — and holds it,
            so Kelly sizes stay comparable within a day while the account still compounds across days.
            """);
    }
}
