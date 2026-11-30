namespace ScalpFeedIndicators;

/// <summary>
/// The depth ladder's numbers (DepthLadderView; your request, 2026-11-30): the book's rows summed by price on each side,
/// and how strongly each is coloured, on one scale for both sides. Quantower's Market Depth panel colours "relative to
/// volume" against each side's own largest row, so a bid and an ask of the same size could look different, and its
/// "step to max volume" has one max for every stock whatever its price. Here full colour is either the largest row on
/// either side, or a size set for the stock's price tier. Nothing here needs Quantower.
/// </summary>
internal static class DepthLadder
{
    /// <summary>The plugin sends depth sizes in hundreds of shares (DepthSizes.ToHundreds): 28 is 2,800 shares.</summary>
    public const double SharesPerUnit = 100;

    // Rows that are marks, not orders, sized to read as marks: the reopening auction (IbkrBridge.ResVenue, its size the
    // seconds to the reopening times 1000, or 999,999) and the LULD bands (LuldBand.Labels).
    private static readonly string[] Markers = ["Res", "Limit Down", "Limit Up", "Limit Down ~", "Limit Up ~"];

    public readonly record struct Row(double Price, double Shares);

    public static bool IsMarker(string venue) => venue != null && Array.IndexOf(Markers, venue) >= 0;

    /// <summary>One side's rows summed by price in shares, best price first, with marker and empty rows left out.</summary>
    public static List<Row> ByPrice(IEnumerable<(double Price, double Size, string Venue)> rows, bool bids)
    {
        var sums = new SortedDictionary<double, double>();
        foreach (var (price, size, venue) in rows)
        {
            if (IsMarker(venue) || !(size > 0) || !(price > 0))
                continue;
            double key = Math.Round(price, 6);
            sums[key] = sums.GetValueOrDefault(key) + (size * SharesPerUnit);
        }

        var list = sums.Select(p => new Row(p.Key, p.Value)).ToList();
        if (bids)
            list.Reverse();
        return list;
    }

    /// <summary>The price a tier is chosen by: the midpoint of the best bid and ask, or whichever there is; NaN with neither.</summary>
    public static double TierPrice(IReadOnlyList<Row> bids, IReadOnlyList<Row> asks) =>
        bids.Count > 0 && asks.Count > 0 ? (bids[0].Price + asks[0].Price) / 2
        : bids.Count > 0 ? bids[0].Price
        : asks.Count > 0 ? asks[0].Price
        : double.NaN;

    /// <summary>The shares for full colour in the first tier whose upper price is over this one; tiers in rising order, the last open-ended.</summary>
    public static double TierShares(double price, IReadOnlyList<(double Below, double Shares)> tiers)
    {
        foreach (var (below, shares) in tiers)
        {
            if (price < below)
                return shares;
        }

        return tiers.Count > 0 ? tiers[^1].Shares : double.NaN;
    }

    /// <summary>
    /// The shares at which a row is full colour, the same for both sides: the largest row on either, or with tiers the
    /// tier's size for the stock's price. NaN when there's nothing to go by.
    /// </summary>
    public static double FullAt(IReadOnlyList<Row> bids, IReadOnlyList<Row> asks, bool byTier, IReadOnlyList<(double Below, double Shares)> tiers)
    {
        if (byTier)
        {
            double price = TierPrice(bids, asks);
            return double.IsNaN(price) ? double.NaN : TierShares(price, tiers);
        }

        double largest = 0;
        foreach (var row in bids)
            largest = Math.Max(largest, row.Shares);
        foreach (var row in asks)
            largest = Math.Max(largest, row.Shares);
        return largest > 0 ? largest : double.NaN;
    }

    /// <summary>
    /// Full colour at a multiple of the shares traded in the last minute (your choice, 2026-11-30): a level as big as a
    /// minute's trading reads full at 1. A minute with nothing traded would make every level full, so then it's the
    /// largest row on either side; NaN with neither.
    /// </summary>
    public static double FullAtVolume(double minuteShares, double multiple, IReadOnlyList<Row> bids, IReadOnlyList<Row> asks) =>
        minuteShares > 0 && multiple > 0 ? minuteShares * multiple : FullAt(bids, asks, byTier: false, []);

    /// <summary>
    /// Full colour at a share of the stock's public float (your choice, 2026-11-30): 1% of a 5M float is 50,000 shares,
    /// a level that size being a wall for that stock whatever its price. NaN with no float to go by.
    /// </summary>
    public static double FullAtFloat(double floatShares, double share) =>
        floatShares > 0 && share > 0 && double.IsFinite(floatShares * share) ? floatShares * share : double.NaN;

    /// <summary>How strongly a row is coloured, 0 to 1: its share of full colour, capped at full.</summary>
    public static double Strength(double shares, double fullAt) =>
        fullAt > 0 && shares > 0 ? Math.Min(1, shares / fullAt) : 0;

    /// <summary>
    /// The price step a row stands for, as the plugin's price bands show prices (PriceBands.DisplayLines): $0.0001 under
    /// 10 cents, $0.001 to a dollar, a cent from a dollar up. Every bar is one step tall (your choice, 2026-11-30), where
    /// it was as tall as the gap to its neighbours, so close sub-penny levels made some thin.
    /// </summary>
    public static double Step(double price) => price < 0.10 ? 0.0001 : price < 1 ? 0.001 : 0.01;

    /// <summary>
    /// Which rows get their size written (your request, 2026-11-30: bars a price step tall were often too thin for it),
    /// best price first: a row on screen gets one when it's at least labelHeight from the last one written, so numbers
    /// never overlap however thin the bars, and those nearest the spread always show. ys are the rows' screen heights,
    /// best price first.
    /// </summary>
    public static List<int> Labelled(IReadOnlyList<float> ys, float labelHeight, float top, float bottom)
    {
        var picked = new List<int>();
        float last = float.NaN;
        for (int i = 0; i < ys.Count; i++)
        {
            float y = ys[i];
            if (y < top || y > bottom || (!float.IsNaN(last) && Math.Abs(y - last) < labelHeight))
                continue;
            picked.Add(i);
            last = y;
        }

        return picked;
    }

    /// <summary>A row's size as the Market Depth panel reads it: whole hundreds, at least 1.</summary>
    public static double Hundreds(double shares) => Math.Max(1, Math.Floor(shares / SharesPerUnit));
}

/// <summary>
/// Shares traded in the last minute, from the chart's prints as they arrive. In the first minute after it starts, the
/// shares so far scaled to a minute, once that's 15 seconds; NaN before. Times are Environment.TickCount64, which doesn't
/// jump when Quantower corrects its clock. Locks for itself: prints come on the feed's thread, paints on the chart's.
/// </summary>
internal sealed class RollingVolume
{
    public const long WindowMs = 60_000;
    public const long ShortestMs = 15_000;

    private readonly object gate = new();
    private readonly Queue<(long Ms, double Shares)> prints = new();
    private double total;
    private long sinceMs = -1;

    public void Start(long nowMs)
    {
        lock (this.gate)
        {
            this.prints.Clear();
            this.total = 0;
            this.sinceMs = nowMs;
        }
    }

    public void Add(long nowMs, double shares)
    {
        if (!(shares > 0))
            return;

        lock (this.gate)
        {
            if (this.sinceMs < 0)
                return;
            this.prints.Enqueue((nowMs, shares));
            this.total += shares;
            this.Prune(nowMs);
        }
    }

    public double PerMinute(long nowMs)
    {
        lock (this.gate)
        {
            if (this.sinceMs < 0)
                return double.NaN;

            this.Prune(nowMs);
            long span = nowMs - this.sinceMs;
            if (span >= WindowMs)
                return this.total;
            return span < ShortestMs ? double.NaN : this.total * WindowMs / span;
        }
    }

    private void Prune(long nowMs)
    {
        long cutoff = nowMs - WindowMs;
        while (this.prints.Count > 0 && this.prints.Peek().Ms <= cutoff)
            this.total -= this.prints.Dequeue().Shares;
        if (this.prints.Count == 0)
            this.total = 0;
    }
}
