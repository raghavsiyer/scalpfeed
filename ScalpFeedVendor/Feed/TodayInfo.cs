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
/// Symbol Info shows text, so they read as you'd write them: 21.3M, $5.5M, 2.34. Each is left out until it's known.
/// The change and RVOL are cut as the Watchlist cuts them (WatchlistShown); the time-of-day RVOL keeps two decimals,
/// which its Watchlist column can't show.
/// </summary>
internal static class TodayInfo
{
    public static List<(string Id, string Name, string Text)> Rows(TodayNumbers n)
    {
        var rows = new List<(string, string, string)>();
        void Add(string id, string name, double value, Func<double, string> text)
        {
            if (double.IsFinite(value))
                rows.Add((id, name, text(value)));
        }

        Add("todayLast", "Last", n.Last, v => v.ToString(v < 1 ? "0.0000" : "0.00", CultureInfo.InvariantCulture));
        Add("todayChange", "Change", n.ChangePercent, v => (v > 0 ? "+" : "") + WatchlistShown.ChangePercent(v).ToString("0", CultureInfo.InvariantCulture) + "%");
        Add("todayVolume", "Volume", n.Volume, FloatFacts.Shares);
        Add("todayDollarVolume", "$ Volume", n.DollarVolume, v => "$" + FloatFacts.Shares(v));
        Add("todayAverageVolume", "Average volume (50 days)", n.AverageVolume, FloatFacts.Shares);
        Add("todayRvol", "RVOL", n.Rvol, v => WatchlistShown.Rvol(v).ToString("0.0", CultureInfo.InvariantCulture));
        Add("todayTodRvol", "RVOL (time of day)", n.TodRvol, v => v.ToString("0.00", CultureInfo.InvariantCulture));
        Add("todayRotation", "Float rotation", n.Rotation, v => FloatFacts.RotationShown(v).ToString(v >= 1 ? "0.0" : "0.00", CultureInfo.InvariantCulture) + "x");
        if (n.TradesPerMinute >= 0)
            rows.Add(("todayTrades", "Trades a minute", n.TradesPerMinute.ToString("#,0", CultureInfo.InvariantCulture)));
        return rows;
    }

    /// <summary>All the rows' text together, to tell whether Symbol Info has anything new to show.</summary>
    public static string Signature(List<(string Id, string Name, string Text)> rows) => string.Join("|", rows.Select(r => r.Text));
}
