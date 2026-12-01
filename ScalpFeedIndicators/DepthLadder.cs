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

    /// <param name="UpRough">The upper band is an estimate, picked up mid-session ("Limit Up ~").</param>
    public readonly record struct LuldBands(double Up, bool UpRough, double Down, bool DownRough);

    /// <summary>
    /// The LULD bands in a book, from the marker rows the plugin puts there (LuldBand.Label: "Limit Up", "Limit Down",
    /// with " ~" when estimated), for the chart (your request, 2026-12-01). NaN for a band the book hasn't got.
    /// </summary>
    public static LuldBands Luld(IEnumerable<(double Price, string Venue)> rows)
    {
        double up = double.NaN, down = double.NaN;
        bool upRough = false, downRough = false;
        foreach (var (price, venue) in rows)
        {
            if (!(price > 0) || venue == null)
                continue;
            if (venue.StartsWith("Limit Up", StringComparison.Ordinal))
                (up, upRough) = (price, venue.EndsWith('~'));
            else if (venue.StartsWith("Limit Down", StringComparison.Ordinal))
                (down, downRough) = (price, venue.EndsWith('~'));
        }

        return new LuldBands(up, upRough, down, downRough);
    }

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
    /// How strongly a row is coloured on a log scale (your choice, 2026-11-30, with time to clear): 0 at faintAt shares
    /// or less, 1 at fullAt or more, and each doubling between adds the same. Sizes in a book run over orders of
    /// magnitude, so on a straight scale one big level squashes the rest into slivers.
    /// </summary>
    public static double LogStrength(double shares, double faintAt, double fullAt) =>
        shares > 0 && faintAt > 0 && fullAt > faintAt ? Math.Clamp(Math.Log(shares / faintAt) / Math.Log(fullAt / faintAt), 0, 1) : 0;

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

    /// <summary>
    /// Which rows get their size written: only those of at least leastHundreds (your request, 2026-11-30: no numbers
    /// under 10), then spaced as Labelled, so a small row never takes the room a bigger one beside it needs.
    /// </summary>
    public static List<int> LabelledSizes(IReadOnlyList<Row> rows, IReadOnlyList<float> ys, double leastHundreds, float labelHeight, float top, float bottom)
    {
        var big = new List<int>();
        for (int i = 0; i < rows.Count; i++)
        {
            if (Hundreds(rows[i].Shares) >= leastHundreds)
                big.Add(i);
        }

        return Labelled(big.Select(i => ys[i]).ToList(), labelHeight, top, bottom).Select(j => big[j]).ToList();
    }

    /// <summary>
    /// The median size of the book's price levels right now, both sides (your choice, 2026-12-01), that the ladder's bars
    /// are measured against; NaN with none.
    /// </summary>
    public static double MedianLevel(IReadOnlyList<Row> bids, IReadOnlyList<Row> asks)
    {
        var sizes = bids.Concat(asks).Select(r => r.Shares).Where(s => s > 0).OrderBy(s => s).ToList();
        if (sizes.Count == 0)
            return double.NaN;

        int mid = sizes.Count / 2;
        return sizes.Count % 2 == 1 ? sizes[mid] : (sizes[mid - 1] + sizes[mid]) / 2;
    }

    /// <summary>One bar on the ladder: the price at its inside edge, its shares, and the book's levels it adds up.</summary>
    public sealed record Group(double Price, double Shares, IReadOnlyList<Row> Levels);

    private static readonly int[] RoundTicks = [1, 2, 5, 10, 20, 50, 100, 200, 500, 1000];

    /// <summary>
    /// How many price steps go in one bar (your request, 2026-12-01): a cent can be a pixel or two on a higher-priced
    /// stock's chart, so the bars came out thin. The fewest of 1, 2, 5, 10, 20... steps that make a bar minPixels tall.
    /// </summary>
    public static int TicksPerBar(float pixelsPerStep, float minPixels)
    {
        if (!(pixelsPerStep > 0) || !float.IsFinite(pixelsPerStep))
            return 1;
        foreach (int ticks in RoundTicks)
        {
            if (ticks * pixelsPerStep >= minPixels)
                return ticks;
        }

        return RoundTicks[^1];
    }

    /// <summary>
    /// One side's levels, best first, added up into bars of so many price steps, counted out from the best price, so the
    /// best bid's and best ask's bars never overlap at the spread. A bar's price is its inside edge.
    /// </summary>
    public static List<Group> GroupBy(IReadOnlyList<Row> rows, bool bids, double barSize)
    {
        var groups = new List<Group>();
        if (rows.Count == 0)
            return groups;

        double best = rows[0].Price;
        var byIndex = new SortedDictionary<int, List<Row>>();
        foreach (var row in rows)
        {
            double away = bids ? best - row.Price : row.Price - best;
            int index = barSize > 0 ? (int)Math.Floor((away / barSize) + 1e-9) : 0;
            if (!byIndex.TryGetValue(index, out var list))
                byIndex[index] = list = new List<Row>();
            list.Add(row);
        }

        foreach (var (index, levels) in byIndex)
        {
            double edge = Math.Round(bids ? best - (index * barSize) : best + (index * barSize), 8);
            groups.Add(new Group(edge, levels.Sum(l => l.Shares), levels));
        }

        return groups;
    }

    /// <summary>The median of the bars' sizes, both sides; NaN with none.</summary>
    public static double MedianGroup(IReadOnlyList<Group> bids, IReadOnlyList<Group> asks) =>
        MedianLevel(bids.Select(g => new Row(g.Price, g.Shares)).ToList(), asks.Select(g => new Row(g.Price, g.Shares)).ToList());

    /// <summary>
    /// A bar's length, logarithmic with no top (your choice, 2026-12-01): the median's size at perDoubling pixels, and
    /// each doubling adds as many again, so twice the median is 2 x perDoubling and a hundred times it about 7.6 x. Under
    /// half the median, nothing (the ladder draws its least).
    /// </summary>
    public static float LogLength(double shares, double median, float perDoubling) =>
        shares > 0 && median > 0 ? (float)Math.Max(0, perDoubling * (1 + Math.Log2(shares / median))) : 0;

    /// <summary>
    /// Where a block of text height tall goes (your request, 2026-12-01): at preferred if it can be, within top to bottom
    /// and clear by gap of each of avoid, the top and bottom of something else drawn there, as the LULD bands' lines and
    /// labels. Otherwise the nearest clear place under preferred, just under one of them, so it stays off what's above it
    /// (the ladder's bid bars); with none, the nearest over it. Preferred, kept within top to bottom, when nowhere is clear.
    /// </summary>
    public static float ClearOf(float preferred, float height, float top, float bottom, IReadOnlyList<(float Top, float Bottom)> avoid, float gap = 2)
    {
        float lowest = Math.Max(top, bottom - height);
        float Within(float y) => Math.Max(top, Math.Min(y, lowest));
        bool Free(float y) => y >= top - 0.01f && y <= lowest + 0.01f && avoid.All(a => !(y < a.Bottom + gap && y + height > a.Top - gap));

        float start = Within(preferred);
        if (Free(start))
            return start;

        var places = avoid.SelectMany(a => new[] { a.Bottom + gap, a.Top - height - gap }).Where(Free).ToList();
        var under = places.Where(y => y >= start).ToList();
        return under.Count > 0 ? under.Min() : places.Count > 0 ? places.Max() : start;
    }

    /// <summary>A row's size as the Market Depth panel reads it: whole hundreds, at least 1.</summary>
    public static double Hundreds(double shares) => Math.Max(1, Math.Floor(shares / SharesPerUnit));
}

/// <summary>Size pulled from a level without trading there: which side, its price, how many shares, and when.</summary>
internal readonly record struct LevelMark(bool Ask, double Price, double Shares, long AtMs);

/// <summary>
/// What each level of the book has done lately (your choice, 2026-11-30, after recording TPST and TWG: of 109 levels
/// that price got past at the front, 62 mostly vanished rather than trading, and a level's size barely said how long it
/// would hold). Three things a size alone can't show:
///
/// Settled size: the least a level has shown over the last few seconds, 0 until it's been on the book that long, so size
/// that's just appeared counts for nothing until it stays. Of the recorded levels, 3 of 11 that had sat a second or more
/// before reaching the front were mostly pulled, against 65 of 106 that had just appeared.
///
/// Pulls: a level near the front that loses at least half its size within a second, with at most half of what it lost
/// traded there. Prints can come a little after the book shows a level gone, so each drop is judged half a second late.
///
/// Absorption: a level still there after shares of at least half its size traded at its price in the last 5 seconds:
/// someone taking the other side and holding, or refilling.
///
/// Prints are the chart's tape, part of the market's volume, so they're multiplied by the tape's scale (TradingPace).
/// Times are milliseconds on any one clock. Nothing here needs Quantower. Locks for itself.
/// </summary>
internal sealed class LevelWatch(long settleMs)
{
    public const long GraceMs = 500;
    public const long DropWindowMs = 1_000;
    public const long MarkMs = 3_000;
    public const long AbsorbMs = 5_000;
    public const int NearLevels = 5;
    public const double PulledShare = 0.5;
    public const double AbsorbedShare = 0.5;
    private const long KeepMs = 10_000;

    private readonly object gate = new();
    private readonly Dictionary<(bool Ask, double Price), Level> levels = new();
    private readonly Dictionary<double, Queue<(long Ms, double Shares)>> prints = new();
    private readonly List<LevelMark> pulls = new();

    public long SettleMs => settleMs;

    private sealed class Level
    {
        public long SinceMs;
        public bool Present;
        public long LastPullMs = long.MinValue;

        // Each book's shares here, 0 once gone, and how far from the front: the first is the state before the rest.
        public readonly List<(long Ms, double Shares, int Rank)> History = new();
    }

    public static double Key(double price) => Math.Round(price, 6);

    public void Clear()
    {
        lock (this.gate)
        {
            this.levels.Clear();
            this.prints.Clear();
            this.pulls.Clear();
        }
    }

    /// <summary>A print on the tape, at the time it's seen.</summary>
    public void Print(long nowMs, double price, double shares)
    {
        if (!(shares > 0) || !(price > 0))
            return;

        lock (this.gate)
        {
            double key = Key(price);
            if (!this.prints.TryGetValue(key, out var queue))
                this.prints[key] = queue = new Queue<(long, double)>();
            queue.Enqueue((nowMs, shares));
        }
    }

    /// <summary>
    /// A book, best price first on each side (DepthLadder.ByPrice), and the drops it settles.
    /// </summary>
    /// <param name="scale">The tape's shares times this are the market's (TradingPace).</param>
    /// <param name="leastPulled">The fewest shares a pull is marked for.</param>
    public void Book(long nowMs, IReadOnlyList<DepthLadder.Row> bids, IReadOnlyList<DepthLadder.Row> asks, double scale, double leastPulled)
    {
        lock (this.gate)
        {
            var seen = new HashSet<(bool, double)>();
            foreach (var (rows, ask) in new[] { (asks, true), (bids, false) })
            {
                for (int i = 0; i < rows.Count; i++)
                {
                    var key = (ask, Key(rows[i].Price));
                    seen.Add(key);
                    if (!this.levels.TryGetValue(key, out var level))
                        this.levels[key] = level = new Level();
                    if (!level.Present)
                    {
                        level.Present = true;
                        level.SinceMs = nowMs;
                    }

                    level.History.Add((nowMs, rows[i].Shares, i));
                }
            }

            foreach (var (key, level) in this.levels)
            {
                if (level.Present && !seen.Contains(key))
                {
                    level.Present = false;
                    level.History.Add((nowMs, 0, int.MaxValue));
                }
            }

            this.Judge(nowMs, scale, leastPulled);
            this.Prune(nowMs);
        }
    }

    /// <summary>
    /// The size a level has kept: the least it's shown over the last settleMs, 0 until it's been on the book that long.
    /// All of what it shows when settleMs is 0.
    /// </summary>
    public double Settled(bool ask, double price, double shown, long nowMs)
    {
        if (settleMs <= 0)
            return shown;

        lock (this.gate)
        {
            if (!this.levels.TryGetValue((ask, Key(price)), out var level) || !level.Present || nowMs - level.SinceMs < settleMs)
                return 0;

            double least = shown;
            long from = nowMs - settleMs;
            var history = level.History;
            for (int i = history.Count - 1; i >= 0; i--)
            {
                least = Math.Min(least, history[i].Shares);
                if (history[i].Ms <= from)
                    break;
            }

            return least;
        }
    }

    /// <summary>Whether a level still showing has had at least half its size, and leastShares, trade at its price in the last 5 seconds.</summary>
    public bool Absorbing(bool ask, double price, double shown, long nowMs, double scale, double leastShares)
    {
        if (!(shown > 0))
            return false;

        lock (this.gate)
        {
            if (!this.levels.TryGetValue((ask, Key(price)), out var level) || !level.Present
                || !this.prints.TryGetValue(Key(price), out var queue))
                return false;

            // Only what traded while it was on the book.
            long from = Math.Max(nowMs - AbsorbMs, level.SinceMs);
            double traded = 0;
            foreach (var (ms, shares) in queue)
            {
                if (ms >= from && ms <= nowMs)
                    traded += shares;
            }

            traded *= scale > 0 ? scale : 1;
            return traded >= AbsorbedShare * shown && traded >= leastShares;
        }
    }

    /// <summary>The pulls marked in the last 3 seconds.</summary>
    public List<LevelMark> Pulls(long nowMs)
    {
        lock (this.gate)
            return this.pulls.Where(p => nowMs - p.AtMs < MarkMs).ToList();
    }

    /// <summary>In the gate: each drop as of half a second ago, against what's traded at its price since its peak.</summary>
    private void Judge(long nowMs, double scale, double leastPulled)
    {
        long at = nowMs - GraceMs;
        foreach (var ((ask, price), level) in this.levels)
        {
            var history = level.History;
            int last = -1;
            for (int i = history.Count - 1; i >= 0; i--)
            {
                if (history[i].Ms <= at)
                {
                    last = i;
                    break;
                }
            }

            if (last < 0)
                continue;

            double after = history[last].Shares;
            double peak = after;
            long peakMs = history[last].Ms;
            int peakRank = history[last].Rank;
            for (int i = last; i >= 0; i--)
            {
                if (history[i].Shares > peak)
                    (peak, peakMs, peakRank) = (history[i].Shares, history[i].Ms, history[i].Rank);
                if (history[i].Ms <= at - DropWindowMs)
                    break;
            }

            double drop = peak - after;
            if (drop <= 0 || peakRank >= NearLevels || peakMs <= level.LastPullMs)
                continue;

            double traded = 0;
            if (this.prints.TryGetValue(price, out var queue))
            {
                foreach (var (ms, shares) in queue)
                {
                    if (ms >= peakMs && ms <= nowMs)
                        traded += shares;
                }
            }

            double pulled = drop - (traded * (scale > 0 ? scale : 1));
            if (pulled >= PulledShare * peak && pulled >= leastPulled)
            {
                this.pulls.Add(new LevelMark(ask, price, pulled, at));
                level.LastPullMs = at;
            }
        }
    }

    /// <summary>In the gate: history and prints over 10 seconds old, keeping each level's state from then.</summary>
    private void Prune(long nowMs)
    {
        long cutoff = nowMs - KeepMs;
        foreach (var key in this.levels.Keys.ToList())
        {
            var history = this.levels[key].History;
            int drop = 0;
            while (drop + 1 < history.Count && history[drop + 1].Ms <= cutoff)
                drop++;
            if (drop > 0)
                history.RemoveRange(0, drop);
            if (!this.levels[key].Present && history.Count > 0 && history[^1].Ms <= cutoff)
                this.levels.Remove(key);
        }

        foreach (var key in this.prints.Keys.ToList())
        {
            var queue = this.prints[key];
            while (queue.Count > 0 && queue.Peek().Ms <= cutoff)
                queue.Dequeue();
            if (queue.Count == 0)
                this.prints.Remove(key);
        }

        this.pulls.RemoveAll(p => nowMs - p.AtMs >= MarkMs);
    }
}

/// <param name="Level">The usual size of one of the 10 levels nearest the price, either side: their average.</param>
/// <param name="Near">The usual total of the 5 levels nearest the price on one side.</param>
internal readonly record struct BookUsual(double Level, double Near)
{
    public bool Known => this.Level > 0;
}

/// <summary>
/// What this stock's book usually looks like, for the depth ladder's bars (your choice, 2026-12-01): the time to clear
/// scale shrank every bar when trading sped up, as the same shares clear faster, and you wanted to see the book itself
/// thicken and thin. Sampled every 2 seconds from the book the ladder reads: the sizes of the 10 levels nearest the price
/// on each side, and each side's total over its 5 nearest. The usual level is the average of the last 30 minutes'
/// samples, the usual side total their median, known once they span 30 seconds. Nothing here needs Quantower. Locks for
/// itself.
/// </summary>
internal sealed class BookBaseline
{
    public const long WindowMs = 30 * 60_000;
    public const long SampleEveryMs = 2_000;
    public const long ReadyAfterMs = 30_000;
    public const int Levels = 10;
    public const int NearLevels = 5;
    private const long ComputeEveryMs = 2_000;

    private readonly object gate = new();
    private readonly Queue<(long Ms, double[] Sizes, double BidNear, double AskNear)> samples = new();
    private long? lastSampleMs;
    private long? computedMs;
    private BookUsual usual = new(double.NaN, double.NaN);

    /// <summary>Takes a sample of the book, at most every 2 seconds. True when it did.</summary>
    public bool Sample(long nowMs, IReadOnlyList<DepthLadder.Row> bids, IReadOnlyList<DepthLadder.Row> asks)
    {
        lock (this.gate)
        {
            if (this.lastSampleMs is long last && nowMs - last < SampleEveryMs)
                return false;
            if (bids.Count + asks.Count == 0)
                return false;

            this.lastSampleMs = nowMs;
            var sizes = bids.Take(Levels).Concat(asks.Take(Levels)).Select(r => r.Shares).Where(s => s > 0).ToArray();
            this.samples.Enqueue((nowMs, sizes, Near(bids), Near(asks)));
            this.Prune(nowMs);
            return true;
        }
    }

    /// <summary>The usual sizes now; not Known until the samples span 30 seconds.</summary>
    public BookUsual Usual(long nowMs)
    {
        lock (this.gate)
        {
            this.Prune(nowMs);
            if (this.computedMs is long at && nowMs - at < ComputeEveryMs)
                return this.usual;

            this.computedMs = nowMs;
            if (this.samples.Count == 0 || nowMs - this.samples.Peek().Ms < ReadyAfterMs)
                return this.usual = new BookUsual(double.NaN, double.NaN);

            // The average, not the median: two thirds of JEM's levels were a single round lot on 2026-12-01, so its median
            // was 100 shares and anything bigger ran across the chart; and not the share-weighted median, which TPST's
            // 80,000-share walls pulled to 15,300, leaving its ordinary 800s near invisible. Averages that day: JEM 689,
            // TPST 3,421, MEDS 2,210, BIAF 1,094.
            var levels = this.samples.SelectMany(s => s.Sizes).ToList();
            var near = this.samples.SelectMany(s => new[] { s.BidNear, s.AskNear }).Where(n => n > 0).ToList();
            return this.usual = new BookUsual(levels.Count > 0 ? levels.Average() : double.NaN, Median(near));
        }
    }

    public void Clear()
    {
        lock (this.gate)
        {
            this.samples.Clear();
            this.lastSampleMs = null;
            this.computedMs = null;
            this.usual = new BookUsual(double.NaN, double.NaN);
        }
    }

    /// <summary>One side's total over its 5 nearest levels.</summary>
    public static double Near(IReadOnlyList<DepthLadder.Row> rows) => rows.Take(NearLevels).Sum(r => r.Shares);

    /// <summary>
    /// A bar's length for so many shares: the usual level's length times how many usual levels it is, with no top, so a
    /// wall five times the usual is five times as long (your choice: "there doesn't need to be a full, just a baseline").
    /// </summary>
    public static float Length(double shares, double usual, float usualLength) =>
        shares > 0 && usual > 0 ? (float)(usualLength * shares / usual) : 0;

    /// <summary>A bar's shade, 0 to 1: a quarter of the usual or less faintest, the usual about half, four times it or more solid.</summary>
    public static double Shade(double shares, double usual) =>
        shares > 0 && usual > 0 ? Math.Clamp((Math.Log2(shares / usual) + 2) / 4, 0, 1) : 0;

    private static double Median(List<double> values)
    {
        if (values.Count == 0)
            return double.NaN;

        values.Sort();
        int mid = values.Count / 2;
        return values.Count % 2 == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2;
    }

    private void Prune(long nowMs)
    {
        while (this.samples.Count > 0 && nowMs - this.samples.Peek().Ms > WindowMs)
            this.samples.Dequeue();
    }
}

/// <summary>
/// The book's median bar over a rolling window, that the ladder's bars are measured against (your choice, 2026-12-01, a
/// minute by default, over the median right now). The median right now moved with every order, and every bar's length
/// with it: on JEM's recordings that day, by more than 5 pixels within a second 42% of the time, against 8% over 10
/// seconds and under 2% over a minute; and as the bars were always measured against the book of that moment, a book
/// thickening or thinning as a whole never showed. Over a minute it does, about 15 to 20 pixels either way. A copy of the
/// book is kept each second, and the median is of every bar in the window's copies, each added up into bars the way the
/// ladder is drawing them now (DepthLadder.GroupBy, from that copy's best bid and ask), so a zoom that changes the bar
/// size takes effect at once. From the first copy, with no wait. Nothing here needs Quantower. Locks for itself.
/// </summary>
internal sealed class BookMedian
{
    public const long SampleEveryMs = 1_000;
    public const int MostLevels = 50;

    private readonly object gate = new();
    private readonly Queue<(long Ms, DepthLadder.Row[] Bids, DepthLadder.Row[] Asks)> samples = new();
    private long? lastSampleMs;
    private (double BarSize, int Count, long FirstMs, long LastMs) cachedFor;
    private double cached = double.NaN;

    /// <summary>The window's median bar now, after a copy of this book if a second has passed; NaN with none.</summary>
    public double Median(long nowMs, long windowMs, IReadOnlyList<DepthLadder.Row> bids, IReadOnlyList<DepthLadder.Row> asks, double barSize)
    {
        lock (this.gate)
        {
            if ((this.lastSampleMs is not long last || nowMs - last >= SampleEveryMs) && bids.Count + asks.Count > 0)
            {
                this.lastSampleMs = nowMs;
                this.samples.Enqueue((nowMs, bids.Take(MostLevels).ToArray(), asks.Take(MostLevels).ToArray()));
            }

            while (this.samples.Count > 1 && nowMs - this.samples.Peek().Ms >= Math.Max(SampleEveryMs, windowMs))
                this.samples.Dequeue();
            if (this.samples.Count == 0)
                return double.NaN;

            var key = (barSize, this.samples.Count, this.samples.Peek().Ms, this.lastSampleMs ?? 0);
            if (key == this.cachedFor)
                return this.cached;

            var bars = new List<DepthLadder.Row>();
            foreach (var (_, sampleBids, sampleAsks) in this.samples)
            {
                bars.AddRange(DepthLadder.GroupBy(sampleBids, bids: true, barSize).Select(g => new DepthLadder.Row(g.Price, g.Shares)));
                bars.AddRange(DepthLadder.GroupBy(sampleAsks, bids: false, barSize).Select(g => new DepthLadder.Row(g.Price, g.Shares)));
            }

            this.cachedFor = key;
            return this.cached = DepthLadder.MedianLevel(bars, []);
        }
    }

    public void Clear()
    {
        lock (this.gate)
        {
            this.samples.Clear();
            this.lastSampleMs = null;
            this.cachedFor = default;
            this.cached = double.NaN;
        }
    }
}

/// <param name="PerSecond">The pace: the faster of the two, NaN with neither or nothing traded.</param>
/// <param name="LongPerSecond">The last 5 whole minutes' average from the bars, NaN without them.</param>
/// <param name="ShortPerSecond">The last minute's from the tape, brought up to the market's, NaN without it.</param>
/// <param name="Scale">What the tape's shares were multiplied by: the market's volume over the tape's, or 1.</param>
/// <param name="BusyPerSecond">The stock's busy pace today, NaN with under BusyFewest traded minutes.</param>
internal readonly record struct PaceRead(double PerSecond, double LongPerSecond, double ShortPerSecond, double Scale, double BusyPerSecond = double.NaN);

/// <summary>
/// How fast the stock is trading in shares a second, for the depth ladder's time to clear (your choice, 2026-11-30): the
/// faster of the last minute's pace and the last 5 whole minutes' average, so a surge shows at once and a quiet minute
/// doesn't make every level look like a wall. The 5 minutes come from IBKR's 1-minute bars, the whole market's volume,
/// read when the chart first paints, so there's no wait for the tape. The last minute comes from the chart's prints
/// (RollingVolume), which are only part of the market's volume (tastytrade's Nasdaq and off-exchange prints, about 60%,
/// odd lots and all), so they're brought up to the market's by how the two compare over the same whole minutes, once
/// there are 3 of those; 1 until then.
///
/// And no slower than the stock's busy pace today (your choice, 2026-11-30, after recording TPST and TWG): the 90th
/// percentile of today's traded minutes, from the same bars read back to 4:00 ET. A stock waking up is when its levels
/// get tested, and the pace before that lagged it: TPST went from 615 shares a second to 13,300 in six minutes, so
/// levels drawn as walls at 615 were nothing once it moved. Times are UTC milliseconds. Nothing here needs Quantower.
/// Locks for itself.
/// </summary>
internal sealed class TradingPace
{
    public const long MinuteMs = 60_000;
    public const int LongMinutes = 5;
    public const int CompareMinutes = 3;
    public const long StaleMs = 10 * MinuteMs;
    public const double LeastScale = 0.5;
    public const double MostScale = 5;
    public const int BusyFewest = 15;
    public const double BusyShare = 0.9;
    private const long KeepMs = 16 * 60 * MinuteMs;
    private const long TapeKeepMs = 20 * MinuteMs;

    private readonly object gate = new();
    private readonly SortedDictionary<long, double> bars = new();
    private readonly SortedDictionary<long, double> tape = new();
    private long barsToMs = long.MinValue;
    private long tapeFromMs = long.MaxValue;
    private double busyPerSecond = double.NaN;

    public static long MinuteOf(long ms) => (long)Math.Floor((double)ms / MinuteMs) * MinuteMs;

    /// <summary>Forgets the last stock's. The tape has every print from the next whole minute on.</summary>
    public void Start(long nowMs)
    {
        lock (this.gate)
        {
            this.bars.Clear();
            this.tape.Clear();
            this.barsToMs = long.MinValue;
            this.busyPerSecond = double.NaN;
            this.tapeFromMs = MinuteOf(nowMs) + (nowMs % MinuteMs == 0 ? 0 : MinuteMs);
        }
    }

    /// <summary>A print on the chart's tape, at its exchange time.</summary>
    public void AddPrint(long printMs, double shares)
    {
        if (!(shares > 0))
            return;

        lock (this.gate)
        {
            long minute = MinuteOf(printMs);
            this.tape[minute] = this.tape.GetValueOrDefault(minute) + shares;
            Prune(this.tape, minute - TapeKeepMs);
        }
    }

    /// <summary>
    /// The market's minute bars read from fromMs to toMs, a whole minute, all in before toMs: a minute in that span
    /// with no bar traded nothing. Bars from toMs on, still forming, are left out.
    /// </summary>
    public void SetBars(IEnumerable<(long StartMs, double Volume)> read, long fromMs, long toMs)
    {
        lock (this.gate)
        {
            foreach (long minute in this.bars.Keys.Where(m => m >= fromMs && m < toMs).ToList())
                this.bars.Remove(minute);
            foreach (var (start, volume) in read)
            {
                if (start >= fromMs && start < toMs && volume > 0)
                    this.bars[MinuteOf(start)] = this.bars.GetValueOrDefault(MinuteOf(start)) + volume;
            }

            this.barsToMs = Math.Max(this.barsToMs, toMs);
            Prune(this.bars, this.barsToMs - KeepMs);

            // The busy pace: the 90th percentile of the traded minutes kept (today's, from the first read), by nearest rank.
            var traded = this.bars.Values.Where(v => v > 0).OrderBy(v => v).ToArray();
            this.busyPerSecond = traded.Length >= BusyFewest
                ? traded[Math.Clamp((int)Math.Ceiling((BusyShare * traded.Length) - 1e-9) - 1, 0, traded.Length - 1)] / (MinuteMs / 1000.0)
                : double.NaN;
        }
    }

    /// <summary>The pace now, from the tape's last minute (RollingVolume.PerMinute; NaN without one) and the bars.</summary>
    public PaceRead Read(long nowMs, double tapeLastMinute)
    {
        lock (this.gate)
        {
            double longRate = double.NaN;
            if (this.barsToMs != long.MinValue && nowMs - this.barsToMs <= StaleMs)
            {
                long from = this.barsToMs - (LongMinutes * MinuteMs);
                double sum = 0;
                foreach (var (minute, volume) in this.bars)
                {
                    if (minute >= from && minute < this.barsToMs)
                        sum += volume;
                }

                longRate = sum / (LongMinutes * MinuteMs / 1000.0);
            }

            double scale = this.ScaleLocked();
            double shortRate = tapeLastMinute >= 0 ? tapeLastMinute * scale / 60 : double.NaN;
            double busy = double.IsNaN(longRate) ? double.NaN : this.busyPerSecond;
            double rate = double.NaN;
            foreach (double r in new[] { longRate, shortRate, busy })
            {
                if (!double.IsNaN(r))
                    rate = double.IsNaN(rate) ? r : Math.Max(rate, r);
            }

            return new PaceRead(rate > 0 ? rate : double.NaN, longRate, shortRate, scale, busy);
        }
    }

    /// <summary>The market's volume over the tape's, over the whole minutes both have, once there are enough; 1 until then.</summary>
    private double ScaleLocked()
    {
        double market = 0, seen = 0;
        int minutes = 0;
        foreach (var (minute, shares) in this.tape)
        {
            if (minute < this.tapeFromMs || minute + MinuteMs > this.barsToMs || !this.bars.TryGetValue(minute, out double volume))
                continue;
            market += volume;
            seen += shares;
            minutes++;
        }

        return minutes >= CompareMinutes && seen > 0 ? Math.Clamp(market / seen, LeastScale, MostScale) : 1;
    }

    private static void Prune(SortedDictionary<long, double> byMinute, long beforeMs)
    {
        while (byMinute.Count > 0 && byMinute.First().Key < beforeMs)
            byMinute.Remove(byMinute.First().Key);
    }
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
