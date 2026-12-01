namespace ScalpFeedIndicators;

/// <summary>
/// The book's depth order flow imbalance, for the depth ladder's readout (your request, 2026-12-01): Cont, Kukanov and
/// Stoikov's order flow imbalance taken at each of the 10 best levels a side by rank, as Kolm, Turiel and Westray's deep
/// OFI paper does, and added up with equal weights (Xu, Gould and Howison): size added at a level or its price moving in
/// the side's favour counts for that side, size pulled or taken against it. Bids' for, asks' against, over the last 10
/// seconds, in units of one side's average 10-level depth over the last 30 minutes. A price moving a step shifts every
/// level, so one step is about two sides' depth. On the ladder recordings that day (mostly JEM), its 5% most extreme
/// were past +5.75 and -8.30, and the first time it went past +5.75 the price was higher 10 seconds on 28 times in 39,
/// but by 30 seconds no more often than not; on its own, over all seconds, it said little about what came next, as
/// it mostly follows the price. Read from the book as the ladder paints it, as the recordings were. Nothing here needs
/// Quantower. Locks for itself.
/// </summary>
internal sealed class DepthOfi
{
    public const int Levels = 10;
    public const long WindowMs = 10_000;
    public const long DepthWindowMs = 30 * 60_000;
    public const long DepthEveryMs = 1_000;

    /// <summary>The 5% most extreme either way on the recordings, 2026-12-01.</summary>
    public const double BuyMark = 5.75;
    public const double SellMark = -8.30;

    /// <summary>A side has at least this many levels for a book to count, as on the recordings.</summary>
    public const int LeastLevels = 5;

    private readonly object gate = new();
    private readonly Queue<(long Ms, double Flow)> flows = new();
    private readonly Queue<(long Ms, double Depth)> depths = new();
    private DepthLadder.Row[] lastBids;
    private DepthLadder.Row[] lastAsks;
    private double flowSum;
    private double depthSum;
    private long? lastDepthMs;
    private long? firstMs;

    /// <summary>
    /// One book to the next, level by level by rank over the 10 best a side (or as many as both have): a bid level up in
    /// price counts its new size for, down its old size against, the same price the change; asks the other way round.
    /// </summary>
    public static double Flow(IReadOnlyList<DepthLadder.Row> lastBids, IReadOnlyList<DepthLadder.Row> lastAsks,
        IReadOnlyList<DepthLadder.Row> bids, IReadOnlyList<DepthLadder.Row> asks)
    {
        int levels = Math.Min(Levels, Math.Min(Math.Min(lastBids.Count, lastAsks.Count), Math.Min(bids.Count, asks.Count)));
        double flow = 0;
        for (int i = 0; i < levels; i++)
        {
            DepthLadder.Row b0 = lastBids[i], b1 = bids[i], a0 = lastAsks[i], a1 = asks[i];
            if (b1.Price >= b0.Price)
                flow += b1.Shares;
            if (b1.Price <= b0.Price)
                flow -= b0.Shares;
            if (a1.Price <= a0.Price)
                flow -= a1.Shares;
            if (a1.Price >= a0.Price)
                flow += a0.Shares;
        }

        return flow;
    }

    /// <summary>The book now, each side best first. One without 5 levels a side, or crossed, is passed over.</summary>
    public void Book(long ms, IReadOnlyList<DepthLadder.Row> bids, IReadOnlyList<DepthLadder.Row> asks)
    {
        if (bids.Count < LeastLevels || asks.Count < LeastLevels || bids[0].Price >= asks[0].Price)
            return;

        var nowBids = bids.Take(Levels).ToArray();
        var nowAsks = asks.Take(Levels).ToArray();
        lock (this.gate)
        {
            this.firstMs ??= ms;
            if (this.lastBids != null)
            {
                double flow = Flow(this.lastBids, this.lastAsks, nowBids, nowAsks);
                if (flow != 0)
                {
                    this.flows.Enqueue((ms, flow));
                    this.flowSum += flow;
                }
            }

            this.lastBids = nowBids;
            this.lastAsks = nowAsks;
            if (this.lastDepthMs is not long last || ms - last >= DepthEveryMs)
            {
                this.lastDepthMs = ms;
                double depth = (nowBids.Sum(r => r.Shares) + nowAsks.Sum(r => r.Shares)) / 2;
                this.depths.Enqueue((ms, depth));
                this.depthSum += depth;
            }

            this.Prune(ms);
        }
    }

    /// <summary>The last 10 seconds' flow over a side's average depth; NaN until the book's been read for 10 seconds.</summary>
    public double Read(long ms)
    {
        lock (this.gate)
        {
            this.Prune(ms);
            if (this.firstMs is not long first || ms - first < WindowMs || this.depths.Count == 0)
                return double.NaN;

            double depth = this.depthSum / this.depths.Count;
            return depth > 0 ? this.flowSum / depth : double.NaN;
        }
    }

    public void Clear()
    {
        lock (this.gate)
        {
            this.flows.Clear();
            this.depths.Clear();
            this.lastBids = this.lastAsks = null;
            this.flowSum = this.depthSum = 0;
            this.lastDepthMs = this.firstMs = null;
        }
    }

    private void Prune(long ms)
    {
        while (this.flows.Count > 0 && ms - this.flows.Peek().Ms >= WindowMs)
            this.flowSum -= this.flows.Dequeue().Flow;
        while (this.depths.Count > 1 && ms - this.depths.Peek().Ms >= DepthWindowMs)
            this.depthSum -= this.depths.Dequeue().Depth;
        if (this.flows.Count == 0)
            this.flowSum = 0;
    }
}
