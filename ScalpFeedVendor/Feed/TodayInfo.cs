using System.Collections.Concurrent;
using System.Globalization;

namespace ScalpFeedVendor.Feed;

/// <param name="Last">The last trade's price.</param>
/// <param name="ChangePercent">The day's change in per cent, as the Watchlist measures it (DayChange).</param>
/// <param name="AverageVolume">The 50-session average daily volume RVOL is measured against.</param>
/// <param name="TradesPerMinute">Round-lot prints on tastytrade's tape in the last minute; negative before there's a minute.</param>
internal readonly record struct TodayNumbers(double Last, double ChangePercent, double Volume, double DollarVolume, double AverageVolume, double Rvol, double TodRvol,
    double Rotation, long TradesPerMinute);

/// <summary>
/// The day's numbers for Symbol Info, in a Today group (your request, 2026-12-01): the last price (added the same day)
/// and the Watchlist's change, volume, dollar volume, RVOL, time-of-day RVOL, float rotation and trades a minute, plus
/// the average volume RVOL goes by.
/// Symbol Info shows text, so they read as you'd write them: 21.3M, $5.5M, 2.34. The change and RVOL are cut as the
/// Watchlist cuts them (WatchlistShown); the time-of-day RVOL keeps two decimals, which its Watchlist column can't show.
/// Every row is there from a stock's first send, with a dash until its number is known (2026-12-03): Quantower gets a
/// stock's symbol when it's looked up, before any numbers have come, and rows left out then didn't show in Symbol Info
/// when they were sent later.
/// </summary>
internal static class TodayInfo
{
    /// <summary>What a row reads until its number is known.</summary>
    public const string Unknown = "–";

    public static List<(string Id, string Name, string Text)> Rows(TodayNumbers n)
    {
        var rows = new List<(string, string, string)>(9);
        void Add(string id, string name, double value, Func<double, string> text) =>
            rows.Add((id, name, double.IsFinite(value) ? text(value) : Unknown));

        Add("todayLast", "Last", n.Last, v => v.ToString(v < 1 ? "0.0000" : "0.00", CultureInfo.InvariantCulture));
        Add("todayChange", "Change", n.ChangePercent, v => (v > 0 ? "+" : "") + WatchlistShown.ChangePercent(v).ToString("0", CultureInfo.InvariantCulture) + "%");
        Add("todayVolume", "Volume", n.Volume, FloatFacts.Shares);
        Add("todayDollarVolume", "$ Volume", n.DollarVolume, v => "$" + FloatFacts.Shares(v));
        Add("todayAverageVolume", "Average volume (50 days)", n.AverageVolume, FloatFacts.Shares);
        Add("todayRvol", "RVOL", n.Rvol, v => WatchlistShown.Rvol(v).ToString("0.0", CultureInfo.InvariantCulture));
        Add("todayTodRvol", "RVOL (time of day)", n.TodRvol, v => v.ToString("0.00", CultureInfo.InvariantCulture));
        Add("todayRotation", "Float rotation", n.Rotation, v => FloatFacts.RotationShown(v).ToString(v >= 1 ? "0.0" : "0.00", CultureInfo.InvariantCulture) + "x");
        rows.Add(("todayTrades", "Trades a minute", n.TradesPerMinute >= 0 ? n.TradesPerMinute.ToString("#,0", CultureInfo.InvariantCulture) : Unknown));
        return rows;
    }

    /// <summary>All the rows' text together, to tell whether Symbol Info has anything new to show.</summary>
    public static string Signature(List<(string Id, string Name, string Text)> rows) => string.Join("|", rows.Select(r => r.Text));

    /// <summary>How many of the rows have their number.</summary>
    public static int Known(List<(string Id, string Name, string Text)> rows) => rows.Count(r => r.Text != Unknown);
}

/// <summary>
/// What Quantower last got in each stock's Today group, from any send of the symbol (its lookup, a float or sector
/// arriving, the refresh), to decide when the refresh sends it again: on the 10-second round when anything moved, and
/// at once when a number has come that Quantower doesn't have yet, so a stock just opened gets its numbers in a second
/// rather than up to 10.
/// </summary>
internal sealed class TodaySent
{
    private readonly ConcurrentDictionary<string, Sent> sent = new();

    private sealed record Sent(string Signature, int Known, long FirstMs, bool HadNumbers);

    /// <summary>
    /// Notes that the symbol went to Quantower with these rows. The first time it goes with any number known, returns
    /// how long after its first send that was (for the log); otherwise null.
    /// </summary>
    public TimeSpan? Record(string id, List<(string Id, string Name, string Text)> rows, long nowMs)
    {
        int known = TodayInfo.Known(rows);
        var before = this.sent.TryGetValue(id, out var was) ? was : null;
        long firstMs = before?.FirstMs ?? nowMs;
        bool hadNumbers = before?.HadNumbers ?? false;
        this.sent[id] = new Sent(TodayInfo.Signature(rows), known, firstMs, hadNumbers || known > 0);
        return !hadNumbers && known > 0 ? TimeSpan.FromMilliseconds(nowMs - firstMs) : null;
    }

    /// <summary>
    /// Whether the refresh sends the symbol now with these rows: never when Quantower already has them; on the round
    /// when anything moved; between rounds only when more of them are known than Quantower has.
    /// </summary>
    public bool Due(string id, List<(string Id, string Name, string Text)> rows, bool round)
    {
        if (!this.sent.TryGetValue(id, out var before))
            return true;
        if (before.Signature == TodayInfo.Signature(rows))
            return false;
        return round || TodayInfo.Known(rows) > before.Known;
    }
}
