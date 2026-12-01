namespace ScalpFeedIndicators;

/// <summary>
/// Net buy/sell acceleration on the tape, for the depth ladder's readout (your request, 2026-12-01): buys and sells net
/// against each other, each print weighted by its shares and by how hard it hit, its aggression: +1 at the ask, -1 at the
/// bid, 0 midway, out to 3 when it sweeps through. The net over about the last 2 seconds against the net over about the
/// last 10, as a share of the last 10 seconds' gross: above 0 net buying is speeding up, below 0 net selling is. The
/// two windows are momo-algo's tape acceleration kernels (exponential, 2 s and 10 s), which count prints on either side
/// alike. On the ladder recordings that day (mostly JEM, some MEDS, TPST, TRUG and BIAF), past -0.83, the 5% most
/// extreme, the price was lower 30 seconds on in 70 of 101 times, against 57% of all seconds, having barely moved
/// before; past +0.85 it was higher in 48% against 43%. It fired before the move, where strong order flow imbalance
/// came after it. Weighting by shares alone did as well. Nothing here needs Quantower. Locks for itself.
/// </summary>
internal sealed class FlowAcceleration
{
    public const double FastSeconds = 2;
    public const double SlowSeconds = 10;
    public const double MostAggression = 3;

    /// <summary>About this many prints in the 10-second window before it reads, so two prints don't make a spike.</summary>
    public const double LeastPrints = 10;

    /// <summary>
    /// Nor before the 10-second window has had 10 seconds of tape: until then it holds less than it will, so steady buying
    /// would read as speeding up (+0.18 at 20 seconds, the window then 86% of the way there).
    /// </summary>
    public const long WarmMs = 10_000;

    private readonly object gate = new();
    private double netFast;
    private double netSlow;
    private double grossSlow;
    private double printsSlow;
    private long? lastMs;
    private long? firstMs;

    /// <summary>Where a print hit against the quote: +1 at the ask, -1 at the bid, 0 midway, out to 3 either way; NaN without a quote.</summary>
    public static double Aggression(double price, double bid, double ask)
    {
        if (!(price > 0) || !(bid > 0) || !(ask > bid) || !double.IsFinite(ask))
            return double.NaN;

        double half = (ask - bid) / 2;
        return Math.Clamp((price - (bid + half)) / half, -MostAggression, MostAggression);
    }

    /// <summary>
    /// A print's signed weight: its shares times its aggression, or times its side alone with byAggression off. Without a
    /// quote, the feed's aggressor side (1 buy, -1 sell, 0 unknown).
    /// </summary>
    public static double Weight(double price, double shares, double bid, double ask, int feedSide, bool byAggression)
    {
        double aggression = Aggression(price, bid, ask);
        if (double.IsNaN(aggression))
            aggression = Math.Sign(feedSide);
        return !(shares > 0) ? 0 : shares * (byAggression ? aggression : Math.Sign(aggression));
    }

    public void Add(long ms, double weight)
    {
        if (!double.IsFinite(weight))
            return;

        lock (this.gate)
        {
            this.DecayTo(ms);
            this.netFast += weight;
            this.netSlow += weight;
            this.grossSlow += Math.Abs(weight);
            this.printsSlow += 1;
        }
    }

    /// <summary>
    /// The net rate over about 2 seconds less the net rate over about 10, over the 10 seconds' gross rate: +1 is net buying
    /// running a whole gross rate faster than it was. NaN until there are about LeastPrints prints in the 10 seconds.
    /// </summary>
    public double Read(long ms)
    {
        lock (this.gate)
        {
            if (this.lastMs is not long last || this.firstMs is not long first || ms - first < WarmMs)
                return double.NaN;

            double seconds = Math.Max(0, ms - last) / 1000.0;
            double fast = Math.Exp(-seconds / FastSeconds), slow = Math.Exp(-seconds / SlowSeconds);
            double gross = this.grossSlow * slow / SlowSeconds;
            if (this.printsSlow * slow < LeastPrints || !(gross > 0))
                return double.NaN;

            return ((this.netFast * fast / FastSeconds) - (this.netSlow * slow / SlowSeconds)) / gross;
        }
    }

    public void Clear()
    {
        lock (this.gate)
        {
            this.netFast = this.netSlow = this.grossSlow = this.printsSlow = 0;
            this.lastMs = null;
            this.firstMs = null;
        }
    }

    private void DecayTo(long ms)
    {
        if (this.lastMs is long last && ms > last)
        {
            double seconds = (ms - last) / 1000.0;
            double fast = Math.Exp(-seconds / FastSeconds), slow = Math.Exp(-seconds / SlowSeconds);
            this.netFast *= fast;
            this.netSlow *= slow;
            this.grossSlow *= slow;
            this.printsSlow *= slow;
        }

        this.firstMs ??= ms;

        // A print stamped before the last one is added as at the last, without undoing any decay.
        this.lastMs = this.lastMs is long was ? Math.Max(was, ms) : ms;
    }
}
