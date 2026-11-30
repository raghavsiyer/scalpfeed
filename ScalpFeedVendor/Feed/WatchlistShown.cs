namespace ScalpFeedVendor.Feed;

/// <summary>
/// How the Watchlist shows three of its numbers (your request, 2026-11-30): each cut, not rounded, so none reads more
/// than it is. The day's change in whole per cent (45.87% reads 45%, -3.7% reads -3%), the volume in thousands to the
/// tens (21,284,567 shares reads 21,280), and RVOL to one decimal (3.47 reads 3.4).
/// </summary>
internal static class WatchlistShown
{
    public const double Thousand = 1_000;

    // A hair toward the next step, so a number that's on one in decimals but a whisker under it in doubles isn't cut a
    // step low: (4.60 / 4.00 - 1) * 100 comes out 14.999999999999991.
    private const double Hair = 1e-9;

    public static double ChangePercent(double percent) => Math.Truncate(percent + (Math.Sign(percent) * Hair));

    public static double VolumeThousands(double shares) => Math.Truncate((shares / Thousand / 10) + Hair) * 10;

    public static double Rvol(double rvol) => Math.Truncate((rvol * 10) + Hair) / 10;
}
