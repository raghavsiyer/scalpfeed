namespace ScalpFeedIndicators;

/// <summary>A bar a fixed range profile is worked out from.</summary>
public readonly record struct RangeBar(long TimeMs, double Open, double High, double Low, double Close, double Volume);

/// <summary>
/// A fixed range volume profile worked out the way TradingView publishes for its FRVP (your request, 2026-11-25: "make
/// sure its the exact same as frvp"). From its help pages "Fixed range volume profile drawing tool" and "Volume profile
/// indicators: basic concepts", and its charting library's volume profile page:
/// - lower timeframe bars: 1-second ones for a seconds chart or a range of 5 minutes or less, else the first of 1, 5, 15,
///   30, 60 and 240 minutes and a day with fewer than 5,000 bars in the range (Timeframe);
/// - a bar is up volume when it closes at or over its open, else down; on a range of a single chart bar only over it;
/// - a bar's volume goes evenly to the prices, a tick apart, from its low to its high, and so to the rows they're in;
/// - 24 rows from the range's lowest price, each a whole number of prices, rounded whichever way brings the count nearer
///   to 24, the last cut short at the highest;
/// - the point of control is the row with the most volume; the value area grows from it by the larger of the next row
///   above and the next below, the nearer when equal and the upper when that's equal too, and stops before passing 70%.
/// It doesn't say which row wins a tie for the most: here the one nearest the middle, then the upper.
/// A row stands for its prices, so it's drawn centred on them, half a tick past them each way, and its line is at their
/// middle: with a price a row, the POC, VAH and VAL are on prices that traded. It was a row from one price to the next
/// before, so every row and line sat half a tick over the prices it stood for, and the top row held the two highest
/// (your report, 2026-12-04, that FRVP's alignment was off). A price between two ticks counts at the nearer, as the
/// dynamic VPOC has it. This depends on nothing in Quantower, so the harness can test it.
/// </summary>
public sealed class FixedProfile
{
    public const int MostBars = 5_000;
    private const int MostRows = 6_000;

    private readonly long lowest;
    private readonly long prices;
    private readonly double tick;

    private FixedProfile(long lowest, long prices, double tick, int ticksPerRow, double[] up, double[] down, int bars)
    {
        this.lowest = lowest;
        this.prices = prices;
        this.tick = tick;
        this.TicksPerRow = ticksPerRow;
        this.Up = up;
        this.Down = down;
        this.Bars = bars;
    }

    /// <summary>The timeframes a range can be worked out from, finest first, in minutes.</summary>
    public static IReadOnlyList<int> Timeframes { get; } = [1, 5, 15, 30, 60, 240, 1440];

    /// <summary>The up and down volume in each row, from the lowest price up.</summary>
    public double[] Up { get; }

    public double[] Down { get; }

    public int Rows => this.Up.Length;

    /// <summary>How many prices, a tick apart, each row holds; the last may hold fewer.</summary>
    public int TicksPerRow { get; }

    /// <summary>How many bars it's from.</summary>
    public int Bars { get; }

    /// <summary>The row with the most volume.</summary>
    public int Poc { get; private set; }

    /// <summary>The value area's top row and bottom row.</summary>
    public int ValueHigh { get; private set; }

    public int ValueLow { get; private set; }

    public double Total(int row) => this.Up[row] + this.Down[row];

    /// <summary>Where a row is drawn from: half a tick under its lowest price.</summary>
    public double Bottom(int row) => (this.LowestOf(row) - 0.5) * this.tick;

    /// <summary>Where a row is drawn to: half a tick over its highest price.</summary>
    public double Top(int row) => (this.HighestOf(row) + 0.5) * this.tick;

    /// <summary>Where a row's line goes: the middle of its prices, the price itself when it has one.</summary>
    public double Middle(int row) => (this.LowestOf(row) + this.HighestOf(row)) / 2.0 * this.tick;

    /// <summary>
    /// How many prices make a row: the prices over the rows asked for, rounded whichever way brings the number of rows
    /// nearer to that, down when they're as near. 100 prices are 4 a row for 25 rows and 3 for 30 (its 34 are nearer
    /// than 25).
    /// </summary>
    public static int TicksEach(long prices, int rows)
    {
        rows = Math.Max(1, rows);
        long down = Math.Max(1, prices / rows), up = prices % rows == 0 ? down : (prices / rows) + 1;
        long Count(long each) => (prices + each - 1) / each;
        return (int)(Math.Abs(Count(down) - rows) <= Math.Abs(Count(up) - rows) ? down : up);
    }

    /// <summary>The tick TradingView gives a US stock at this price.</summary>
    public static double Tick(double price) => price < 1 ? 0.0001 : 0.01;

    /// <summary>
    /// The finest timeframe whose bars in a range may be fewer than 5,000, from its length: a stock trades 960 minutes a
    /// weekday. A thinner one has fewer, so one that comes to twice that is still to be counted.
    /// </summary>
    public static int FirstTimeframe(long startMs, long endMs)
    {
        double minutes = (endMs - startMs) / 60_000.0;
        double traded = minutes <= 960 ? minutes : Math.Max(960, minutes / 1440 * 5 / 7 * 960);
        foreach (int timeframe in Timeframes)
        {
            if (traded / timeframe < MostBars * 2)
                return timeframe;
        }

        return Timeframes[^1];
    }

    /// <param name="tick">The price tick.</param>
    /// <param name="size">How many rows, or with ticksEach how many prices in each.</param>
    /// <param name="valueAreaShare">How much of the volume the value area holds, 0.7 for 70%.</param>
    /// <param name="singleBar">The range is one bar of the chart.</param>
    /// <returns>Null when nothing traded.</returns>
    public static FixedProfile Of(IReadOnlyList<RangeBar> bars, double tick, int size, bool ticksEach, double valueAreaShare, bool singleBar)
    {
        long lowest = long.MaxValue, highest = long.MinValue;
        int used = 0;
        foreach (var bar in bars)
        {
            if (!Counts(bar))
                continue;

            used++;
            lowest = Math.Min(lowest, Price(bar.Low));
            highest = Math.Max(highest, Price(bar.High));
        }

        if (used == 0)
            return null;

        long prices = highest - lowest + 1;
        size = Math.Max(1, size);
        long perRow = ticksEach ? size : TicksEach(prices, size);
        long rows = (prices + perRow - 1) / perRow;
        if (rows > MostRows)
            return null;

        var up = new double[rows];
        var down = new double[rows];
        foreach (var bar in bars)
        {
            if (!Counts(bar))
                continue;

            var into = (singleBar ? bar.Close > bar.Open : bar.Close >= bar.Open) ? up : down;
            long from = Price(bar.Low) - lowest, to = Price(bar.High) - lowest;
            double each = bar.Volume / (to - from + 1);
            for (long row = from / perRow; row <= to / perRow; row++)
                into[row] += each * (Math.Min(to, ((row + 1) * perRow) - 1) - Math.Max(from, row * perRow) + 1);
        }

        var profile = new FixedProfile(lowest, prices, tick, (int)perRow, up, down, used);
        profile.Mark(Math.Clamp(valueAreaShare, 0, 1));
        return profile;

        // In ticks: a price between two counts at the nearer.
        long Price(double price) => (long)Math.Round(price / tick, MidpointRounding.AwayFromZero);
    }

    private static bool Counts(RangeBar bar) => bar.Volume > 0 && bar.Low > 0 && bar.High >= bar.Low;

    /// <summary>A row's lowest and highest prices, in ticks.</summary>
    private long LowestOf(int row) => this.lowest + ((long)row * this.TicksPerRow);

    private long HighestOf(int row) => Math.Min(this.lowest + this.prices, this.lowest + ((row + 1L) * this.TicksPerRow)) - 1;

    private void Mark(double share)
    {
        double total = 0, middle = (this.Rows - 1) / 2.0;
        int poc = 0;
        for (int i = 0; i < this.Rows; i++)
        {
            total += this.Total(i);
            bool nearer = Math.Abs(i - middle) <= Math.Abs(poc - middle);
            if (this.Total(i) > this.Total(poc) || (this.Total(i) == this.Total(poc) && nearer))
                poc = i;
        }

        int high = poc, low = poc;
        double left = (total * share) - this.Total(poc);
        while (high < this.Rows - 1 || low > 0)
        {
            bool up;
            if (high == this.Rows - 1)
                up = false;
            else if (low == 0)
                up = true;
            else if (this.Total(high + 1) != this.Total(low - 1))
                up = this.Total(high + 1) > this.Total(low - 1);
            else
                up = high + 1 - poc <= poc - (low - 1);

            double next = this.Total(up ? high + 1 : low - 1);
            if (next > left)
                break;

            left -= next;
            if (up)
                high++;
            else
                low--;
        }

        this.Poc = poc;
        this.ValueHigh = high;
        this.ValueLow = low;
    }
}
