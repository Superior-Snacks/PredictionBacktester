using System.Globalization;
using System.Text.Json;

namespace KalshiEvBot;

/// <summary>
/// WHICH SHARD'S BALANCE THE BOT SIZES ON (2026-12-11). Collateral is per shard, and every live bet is sized off ONE
/// daily read of the trading shard's cash - so reading the wrong shard is not cosmetic: it is the whole day's sizing.
///
/// <para><b>What went wrong.</b> Startup resolved the shard from the first pair in the file, of ANY sport. On 2026-12-11
/// the bot started after an overnight stop, before the sidecar's first pairing run: the leftover file held no usable
/// tennis pair, only shadow markets, and the first of those (a CS2 match) trades on shard 0. The bot read $0.00 there
/// while the money sat on shard 3 (tennis), and sized $0 - no order possible - until it was restarted.</para>
///
/// <para><b>Now.</b> Only a LIVE-sport moneyline pair (what the bot actually buys) may name the shard. With none at
/// startup, the shard the last run confirmed is used (this file), and the first live pair to load checks it - a
/// different answer re-reads the balance there. With neither, the balance read waits for that first live pair:
/// nothing can be ordered before it anyway.</para>
/// </summary>
public static class TradingShard
{
    /// <summary>The shard a live pair confirmed, the market that confirmed it, and when (UTC, ISO).</summary>
    public sealed record State(int Shard, string Ticker, string At);

    public static string DefaultPath => Path.Combine(Directory.GetCurrentDirectory(), "ev_trading_shard.json");

    /// <summary>Where the startup shard comes from. <c>Shard</c> -1 = unknown: read no balance until a live pair loads.</summary>
    public readonly record struct Pick(int Shard, string Source, bool Confirmed);

    /// <summary>The rule, pure: a live pair's answer, else the remembered shard (to be checked), else unknown.</summary>
    public static Pick AtStartup(int? fromLivePair, string? liveTicker, State? remembered)
        => fromLivePair is int s && s >= 0
             ? new Pick(s, $"from the tennis pair {liveTicker}", true)
         : remembered is { Shard: >= 0 } r
             ? new Pick(r.Shard, $"remembered from the last run ({r.Ticker}, {r.At}) - the first tennis pair to load checks it", false)
             : new Pick(-1, "unknown until the first tennis pair loads", false);

    /// <summary>Null when there is nothing usable - missing, unreadable or nonsensical. Never throws.</summary>
    public static State? Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var s = JsonSerializer.Deserialize<State>(File.ReadAllText(path));
            return s is not null && s.Shard >= 0 && !string.IsNullOrEmpty(s.Ticker) ? s : null;
        }
        catch { return null; }
    }

    /// <summary>Write-then-rename, so a crash mid-write leaves the previous state rather than half a file.</summary>
    public static void Save(string path, int shard, string ticker, DateTime utcNow)
    {
        string tmp = path + ".tmp";
        var s = new State(shard, ticker, utcNow.ToString("yyyy-MM-dd HH:mm'Z'", CultureInfo.InvariantCulture));
        File.WriteAllText(tmp, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, path, overwrite: true);
    }
}
