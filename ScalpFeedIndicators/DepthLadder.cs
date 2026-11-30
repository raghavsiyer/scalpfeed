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

    /// <summary>How strongly a row is coloured, 0 to 1: its share of full colour, capped at full.</summary>
    public static double Strength(double shares, double fullAt) =>
        fullAt > 0 && shares > 0 ? Math.Min(1, shares / fullAt) : 0;

    /// <summary>A row's size as the Market Depth panel reads it: whole hundreds, at least 1.</summary>
    public static double Hundreds(double shares) => Math.Max(1, Math.Floor(shares / SharesPerUnit));
}
