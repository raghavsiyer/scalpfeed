namespace ScalpFeedIndicators;

/// <summary>Where a print hit against the quote, as the plugin marks it on the tape (TastytradeMarketVendor.EmitPrint).</summary>
internal enum TapeSide
{
    BelowBid = -2,
    AtBid = -1,
    Between = 0,
    AtAsk = 1,
    AboveAsk = 2,
}

/// <summary>
/// A baseline for how big the stock's prints usually are (your choice, 2026-11-30): its round-lot prints of the last 30
/// minutes, from which the size at the top so many per cent is a big print for this stock, whatever its price and however
/// busy the last minute was. Odd lots are left out, or the spam of tiny prints on sub-dollar stocks would make every round
/// lot look big. Keeps at most Capacity prints, the newest. Works out the percentile at most once a second. Locks for
/// itself: prints come on the feed's thread, paints on the chart's.
/// </summary>
internal sealed class PrintBaseline
{
    public const long WindowMs = 30 * 60_000;
    public const double RoundLot = 100;
    public const int Fewest = 50;
    public const int Capacity = 50_000;
    private const long RecomputeMs = 1_000;

    private readonly object gate = new();
    private readonly Queue<(long Ms, double Shares)> prints = new();
    private double cachedShare = double.NaN;
    private double cachedTop = double.NaN;
    private long cachedAtMs = long.MinValue;

    public int Count
    {
        get
        {
            lock (this.gate)
                return this.prints.Count;
        }
    }

    /// <summary>A print, if it's a round lot.</summary>
    public void Add(long nowMs, double shares)
    {
        if (!(shares >= RoundLot))
            return;

        lock (this.gate)
        {
            this.prints.Enqueue((nowMs, shares));
            while (this.prints.Count > Capacity)
                this.prints.Dequeue();
        }
    }

    public void Clear()
    {
        lock (this.gate)
        {
            this.prints.Clear();
            this.cachedAtMs = long.MinValue;
        }
    }

    /// <summary>
    /// The size at the top share of the last 30 minutes' round-lot prints (0.01 is the top 1%): a print this big or
    /// bigger is among the stock's biggest. NaN with under Fewest prints to go by.
    /// </summary>
    public double Top(long nowMs, double share)
    {
        lock (this.gate)
        {
            long cutoff = nowMs - WindowMs;
            while (this.prints.Count > 0 && this.prints.Peek().Ms <= cutoff)
                this.prints.Dequeue();

            if (share == this.cachedShare && nowMs - this.cachedAtMs < RecomputeMs && this.cachedAtMs != long.MinValue)
                return this.cachedTop;

            double top = double.NaN;
            if (this.prints.Count >= Fewest)
            {
                var sizes = this.prints.Select(p => p.Shares).ToArray();
                Array.Sort(sizes);
                // Nearest rank: the top 1% of 100 prints is the 99th smallest. A hair off the product so 0.99 x 100,
                // which in doubles may come out a whisker over 99, doesn't round up a rank.
                int at = Math.Clamp((int)Math.Ceiling(((1 - Math.Clamp(share, 0, 1)) * sizes.Length) - 1e-9) - 1, 0, sizes.Length - 1);
                top = sizes[at];
            }

            this.cachedShare = share;
            this.cachedTop = top;
            this.cachedAtMs = nowMs;
            return top;
        }
    }
}

/// <param name="Ms">When it arrived, Environment.TickCount64, for its age.</param>
/// <param name="Local">Its exchange time in the PC's time zone, for the list.</param>
internal readonly record struct TapePrint(long Ms, DateTime Local, double Price, double Size, TapeSide Side);

/// <summary>
/// The tape on the chart (TapeView; your request, 2026-11-30): the latest prints as a time and sales list, and each print
/// as a dot at its price that drifts left and fades over a few seconds. Keeps the last prints, at most Capacity, and
/// says how each looks. Nothing here needs Quantower. Locks for itself: prints come on the feed's thread, paints on
/// the chart's.
/// </summary>
internal sealed class Tape
{
    public const int Capacity = 600;

    private readonly object gate = new();
    private readonly TapePrint[] ring = new TapePrint[Capacity];
    private int next;
    private int count;

    /// <summary>
    /// The side the plugin gave the print: its Buyer field says ABOVE or BELOW when it hit outside the quote, and its
    /// aggressor is a buy at the ask, a sell at the bid, and neither between.
    /// </summary>
    public static TapeSide SideOf(bool buy, bool sell, string outside) => outside switch
    {
        "ABOVE" => TapeSide.AboveAsk,
        "BELOW" => TapeSide.BelowBid,
        _ => buy ? TapeSide.AtAsk : sell ? TapeSide.AtBid : TapeSide.Between,
    };

    public void Add(TapePrint print)
    {
        if (!(print.Size > 0) || !(print.Price > 0))
            return;

        lock (this.gate)
        {
            this.ring[this.next] = print;
            this.next = (this.next + 1) % Capacity;
            this.count = Math.Min(this.count + 1, Capacity);
        }
    }

    public void Clear()
    {
        lock (this.gate)
        {
            this.next = 0;
            this.count = 0;
        }
    }

    /// <summary>The newest prints, newest first, at most this many.</summary>
    public List<TapePrint> Latest(int most)
    {
        lock (this.gate)
        {
            int take = Math.Min(Math.Max(0, most), this.count);
            var list = new List<TapePrint>(take);
            for (int i = 1; i <= take; i++)
                list.Add(this.ring[(this.next - i + Capacity) % Capacity]);
            return list;
        }
    }

    /// <summary>The prints younger than fadeMs at nowMs, newest first.</summary>
    public List<TapePrint> Within(long nowMs, long fadeMs)
    {
        lock (this.gate)
        {
            var list = new List<TapePrint>();
            for (int i = 1; i <= this.count; i++)
            {
                var print = this.ring[(this.next - i + Capacity) % Capacity];
                if (nowMs - print.Ms >= fadeMs)
                    break;
                list.Add(print);
            }

            return list;
        }
    }

    /// <summary>How much is left of a print's colour at this age: 1 new, falling evenly to 0 at fadeMs.</summary>
    public static double Fade(long ageMs, long fadeMs) =>
        fadeMs <= 0 ? 0 : Math.Clamp(1 - ((double)Math.Max(0, ageMs) / fadeMs), 0, 1);

    /// <summary>
    /// A dot's radius: smallest for the least, largest for a big print, a print of bigShares or more, by the square root
    /// of its share of that, so the dot's area follows its shares.
    /// </summary>
    public static float Radius(double shares, double bigShares, float smallest, float largest)
    {
        double share = bigShares > 0 && shares > 0 ? Math.Min(1, shares / bigShares) : 0;
        return smallest + ((largest - smallest) * (float)Math.Sqrt(share));
    }

    /// <summary>Where a dot is across its trail: at the right end when new, at the left end as it fades out.</summary>
    public static float TrailX(float right, float width, long ageMs, long fadeMs) =>
        right - (width * (float)(1 - Fade(ageMs, fadeMs)));

    /// <summary>Whether a print counts as big: bigShares or more, when there's a size to go by.</summary>
    public static bool IsBig(double shares, double bigShares) => bigShares > 0 && shares >= bigShares;

    /// <summary>
    /// Whether a print goes on the chart's tape list and dots: minShares or more (your request, 2026-12-02: none under 100,
    /// the odd lots); 0 shows every print. It still counts toward the minute's volume either way.
    /// </summary>
    public static bool Shows(double shares, double minShares) => !(minShares > 0) || shares >= minShares;
}
