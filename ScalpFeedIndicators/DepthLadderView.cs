using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using ScalpFeedVendor.Feed;
using TradingPlatform.BusinessLayer;
using TradingPlatform.BusinessLayer.Chart;

namespace ScalpFeedIndicators;

/// <param name="Width">The widest a row's bar goes, in pixels, at full colour.</param>
/// <param name="Scale">What full colour is: DepthLadderScale.</param>
/// <param name="Tiers">Upper price and shares for full colour, in rising order, the last open-ended.</param>
/// <param name="VolumeMultiple">With MinuteVolume, full colour at this many times the last minute's traded shares.</param>
/// <param name="FloatShare">With Float, full colour at this share of the stock's float (0.01 is 1%).</param>
/// <param name="FaintSeconds">With TimeToClear, a level this many seconds of trading or less is faintest.</param>
/// <param name="FullSeconds">With TimeToClear, a level this many seconds of trading or more is full colour.</param>
/// <param name="LeastSize">With Sizes, a row's size is written only from this many hundreds.</param>
/// <param name="SettleSeconds">A level's size counts in full once it's kept it this long (LevelWatch); 0 counts it at once.</param>
/// <param name="Pulls">Mark size pulled from a level without trading there.</param>
/// <param name="Absorbing">Mark a level that's had at least half its size trade there and is still there.</param>
/// <param name="MedianSeconds">With Baseline, the median bar is over the book of this many seconds (BookMedian); 0 is the book right now.</param>
/// <param name="Flow">Show the tape's net buy/sell acceleration under the readout (FlowAcceleration).</param>
/// <param name="FlowMark">Past this either way, the acceleration is in the side's colour, with an arrow.</param>
/// <param name="FlowByAggression">Weigh each print by its aggression as well as its shares.</param>
/// <param name="Ofi">Show the book's depth OFI over the last 10 seconds under the readout (DepthOfi).</param>
internal sealed record DepthLadderLook(int Width, int Scale, (double Below, double Shares)[] Tiers, double VolumeMultiple, double FloatShare,
    double FaintSeconds, double FullSeconds, Color Bid, Color Ask, bool Sizes, double LeastSize,
    double SettleSeconds, bool Pulls, Color Pulled, bool Absorbing, Color Absorbed, bool Luld, Color LuldColour, float UsualLength, bool BookReadout,
    double MedianSeconds, bool Flow, double FlowMark, bool FlowByAggression, bool Ofi);

/// <summary>The depth ladder's colour scales, as Key Moving Averages' setting stores them.</summary>
internal static class DepthLadderScale
{
    public const int Largest = 0;
    public const int Tiers = 1;
    public const int MinuteVolume = 2;
    public const int Float = 3;
    public const int TimeToClear = 4;
    public const int Baseline = 5;
}

/// <summary>
/// The market depth as a ladder at the chart's right edge (your request, 2026-11-30): each price's bids or asks as a bar
/// at that price, longer and stronger the larger it is, on one scale for both sides (DepthLadder), with its size in
/// hundreds as the Market Depth panel shows it. By default a level is coloured by its time to clear (your choice,
/// 2026-11-30): how many seconds of the stock's current trading it would take to eat through, its shares over the pace
/// (TradingPace: the faster of the last minute's and the last 5 minutes' average, from IBKR's 1-minute bars and the
/// chart's prints), on a log scale from faintest at 1 second to full at 5 (your choice, 2026-12-01, after 30 and then 10). That says whether a level can hold up a move
/// now, which a fixed size can't: 50,000 shares is a wall at 500 a second and nothing at 20,000. With no pace yet (bars
/// not in, nothing traded), it goes by the float scale. The others, all still there to pick, were earlier choices the
/// same day: 1% of the stock's public float (from float-cache.json as the Watchlist's Float column reads it,
/// FloatCacheFile; with the float unknown or out of date, the price tier), a size set for the stock's price tier, a
/// share of the last minute's traded shares (from the chart's prints, Symbol.NewLast), and the largest size on either
/// side. Rows are the same ones the panel gets from the plugin, its venue rows added up by price, without the Res and
/// LULD marker rows.
///
/// What a size can't show, from what each level has done lately (LevelWatch; your choice, 2026-11-30, after recording
/// TPST and TWG showed most levels that gave way at the front were pulled, not traded): a bar is solid only for the size
/// its level has kept for 2 seconds, with an outline out to all it shows, so size that's just appeared reads as hollow;
/// size pulled without trading leaves a dashed amber outline with what was pulled, for 3 seconds; and a level that's had
/// at least half its size trade there and is still there gets a bright edge. The pace also counts the stock's busy pace
/// today (TradingPace), so a level isn't drawn as a wall while the stock is quiet.
///
/// The bars are read off Quantower's thread while the ladder's showing, at first and then 10 seconds after each minute,
/// and after the first read only while the chart's stock is the one charted last, as the VPOC does (VpocSource): reading
/// a stock's bars is how the connection tells which one you charted last, for Top Gainers.
///
/// It reads the depth Quantower already keeps for the chart's stock and never asks for depth itself: the hotkeys trade
/// the one stock with depth open, and IBKR has only 3 depth slots, so a chart asking for its own would stop them or take
/// one. So it shows while that stock's Market Depth panel is open, and goes once no book has come for 30 seconds, as
/// after the panel moves to another stock, so a frozen book is never left up. Redraws at most 5 times a second.
/// </summary>
internal sealed class DepthLadderView(Indicator owner)
{
    private static readonly long StaleTicks = TimeSpan.FromSeconds(30).Ticks;
    private const int RedrawMs = 200;
    private const float MaxRowHeight = 16;
    private const float MinRowHeight = 2;
    private const float MinBarPixels = 5;

    private readonly Font font = new("Segoe UI", 7.5f);
    private readonly Font bold = new("Segoe UI", 8f, FontStyle.Bold);
    private Symbol symbol;
    private DepthLadderLook look;
    private System.Threading.Timer timer;
    private volatile bool dirty;
    private volatile bool shown;
    private long lastBookTicks;
    private string logged;
    private readonly RollingVolume minute = new();
    private readonly TradingPace pace = new();
    private readonly BookBaseline usualBook = new();
    private readonly BookMedian medianBook = new();
    private readonly FlowAcceleration flow = new();
    private readonly DepthOfi depthOfi = new();
    private const long BarsAfterMs = 10_000;
    private const long BarsSettledMs = 3_000;
    private const long BarsRetryMs = 15_000;
    private long nextBarsMs;
    private int readingBars;
    private int barsReads;
    private int generation;
    private LevelWatch watch = new(0);
    private long countedPullMs = long.MinValue;
    private int pullsCounted;
    private double largestPull;
    private long countFromMs = Environment.TickCount64;

    public void Start(Symbol chartSymbol, DepthLadderLook settings)
    {
        this.Stop();
        this.look = settings;
        this.symbol = chartSymbol;
        this.watch = new LevelWatch(settings == null ? 0 : (long)(settings.SettleSeconds * 1000));
        Interlocked.Increment(ref this.generation);
        this.pace.Start(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        this.usualBook.Clear();
        this.medianBook.Clear();
        this.flow.Clear();
        this.depthOfi.Clear();
        Interlocked.Exchange(ref this.nextBarsMs, 0);
        this.barsReads = 0;
        if (chartSymbol == null)
            return;

        this.minute.Start(Environment.TickCount64);
        chartSymbol.NewLevel2 += this.OnLevel2;
        chartSymbol.NewLast += this.OnLast;
        this.timer = new System.Threading.Timer(_ => this.OnTimer(), null, RedrawMs, RedrawMs);
    }

    public void Stop()
    {
        var was = this.symbol;
        this.symbol = null;
        if (was != null)
        {
            was.NewLevel2 -= this.OnLevel2;
            was.NewLast -= this.OnLast;
        }

        this.timer?.Dispose();
        this.timer = null;
        Interlocked.Exchange(ref this.lastBookTicks, 0);
    }

    private void OnLevel2(Symbol from, Level2Quote quote, DOMQuote dom)
    {
        Interlocked.Exchange(ref this.lastBookTicks, DateTime.UtcNow.Ticks);
        this.dirty = true;
    }

    /// <summary>A print on the chart's tape, toward the last minute's volume; the scale moves with it, so the ladder redraws.</summary>
    private void OnLast(Symbol from, Last last)
    {
        if (last != null)
        {
            this.minute.Add(Environment.TickCount64, last.Size);
            this.pace.AddPrint(RangeBars.Ms(last.Time), last.Size);
            this.watch.Print(Environment.TickCount64, last.Price, last.Size);
            int feedSide = last.AggressorFlag == AggressorFlag.Buy ? 1 : last.AggressorFlag == AggressorFlag.Sell ? -1 : 0;
            this.flow.Add(Environment.TickCount64, FlowAcceleration.Weight(last.Price, last.Size, from.Bid, from.Ask, feedSide, this.look?.FlowByAggression ?? true));
            if (this.Fresh())
                LadderRecorder.Print(from.Name, this, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    () => FormattableString.Invariant($"{RangeBars.Ms(last.Time)},{last.Price},{last.Size},{last.AggressorFlag},{last.Buyer}"));
            this.dirty = true;
        }
    }

    /// <summary>
    /// Off Quantower's thread, when due: IBKR's 1-minute bars for the last few whole minutes, for the pace. Only while
    /// the ladder's showing with time to clear, and after the first read only for the stock charted last.
    /// </summary>
    private void ReadBars()
    {
        var stock = this.symbol;
        var settings = this.look;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (stock == null || settings?.Scale != DepthLadderScale.TimeToClear || !this.Fresh() || now < Interlocked.Read(ref this.nextBarsMs))
            return;
        if (this.barsReads > 0 && VpocSource.Latest is string latest && latest != VolumeAtPriceShare.SymbolOf(stock.Id))
            return;
        if (Interlocked.Exchange(ref this.readingBars, 1) == 1)
            return;

        int started = Volatile.Read(ref this.generation);
        _ = Task.Run(() =>
        {
            bool read = false;
            try
            {
                // Whole minutes, the last one's bar taken to be all in a few seconds after it.
                // The first read goes back to 4:00 ET, for today's busy pace; the rest only the last few minutes.
                long to = TradingPace.MinuteOf(now - BarsSettledMs);
                long recent = to - ((TradingPace.LongMinutes + 1) * TradingPace.MinuteMs);
                long from = this.barsReads == 0 ? Math.Min(recent, EtSessions.DayStart(now, 0)) : recent;
                using var history = stock.GetHistory(Period.MIN1, stock.HistoryType, DateTimeOffset.FromUnixTimeMilliseconds(from).UtcDateTime, DateTimeOffset.FromUnixTimeMilliseconds(now).UtcDateTime);
                var bars = RangeBars.Read(history, from, to).Bars;
                if (Volatile.Read(ref this.generation) == started)
                {
                    this.pace.SetBars(bars.Select(b => (b.TimeMs, b.Volume)), from, to);
                    this.barsReads++;
                    this.dirty = true;
                }

                read = true;
            }
            catch (Exception)
            {
                // Not to be had this time: it's read again after the retry time.
            }
            finally
            {
                // A chart started over meanwhile reads at once for its own stock.
                if (Volatile.Read(ref this.generation) == started)
                    Interlocked.Exchange(ref this.nextBarsMs, read ? TradingPace.MinuteOf(now) + TradingPace.MinuteMs + BarsAfterMs : now + BarsRetryMs);
                Interlocked.Exchange(ref this.readingBars, 0);
            }
        });
    }

    private bool Fresh()
    {
        long last = Interlocked.Read(ref this.lastBookTicks);
        return last != 0 && DateTime.UtcNow.Ticks - last <= StaleTicks;
    }

    /// <summary>A redraw when the book changed, and once when it goes stale so the ladder comes off.</summary>
    private void OnTimer()
    {
        try
        {
            this.ReadBars();
            LadderRecorder.Flush();
        }
        catch (Exception)
        {
            // Never from a timer: the next tick tries again.
        }

        bool fresh = this.Fresh();
        if (!this.dirty && fresh == this.shown)
            return;

        this.dirty = false;
        try
        {
            owner.CurrentChart?.RedrawBuffer();
        }
        catch (Exception)
        {
            // A chart closing as the timer fires; the next tick, or none, will do.
        }
    }

    public void Paint(PaintChartEventArgs args)
    {
        var settings = this.look;
        var stock = this.symbol;
        try
        {
            var window = owner.CurrentChart?.MainWindow;
            var graphics = args?.Graphics;
            this.shown = false;
            if (window == null || graphics == null || stock == null || settings == null || !this.Fresh())
                return;

            var book = stock.DepthOfMarket?.GetDepthOfMarketAggregatedCollections(new GetLevel2ItemsParameters { AggregateMethod = AggregateMethod.None });
            if (book == null)
                return;

            var bids = DepthLadder.ByPrice((book.Bids ?? []).Select(i => (i.Price, i.Size, i.MMID)), bids: true);
            var asks = DepthLadder.ByPrice((book.Asks ?? []).Select(i => (i.Price, i.Size, i.MMID)), bids: false);
            var luld = DepthLadder.Luld((book.Bids ?? []).Concat(book.Asks ?? []).Select(i => (i.Price, i.MMID)));
            double minuteShares = this.minute.PerMinute(Environment.TickCount64);

            // With that scale, bars go by the book's median bar over the last minute (your choice, 2026-12-01, after its usual
            // average level of the last 30 minutes and then the median right now, the same day; BookMedian). The usual book
            // (BookBaseline) is still kept, for the readout.
            long tick = Environment.TickCount64;
            this.usualBook.Sample(tick, bids, asks);
            this.depthOfi.Book(tick, bids, asks);
            var usual = this.usualBook.Usual(tick);
            // Bars at least 5 pixels thick (your request, 2026-12-01): when a price step is fewer pixels than that, as on a
            // higher-priced stock's chart, neighbouring prices are added up into one bar, in round numbers of steps
            // counted out from the best bid and ask (DepthLadder.TicksPerBar, GroupBy). The median is the bars'.
            // In dollars on a log scale too (ChartScale, 2026-12-02); none where the chart's scale can't be worked out.
            var converter = ChartScale.Converter(owner);
            if (converter == null)
                return;
            Rectangle area = window.ClientRectangle;
            double middle = DepthLadder.TierPrice(bids, asks);
            float stepPixels = (float)Math.Abs(converter.GetChartY(middle) - converter.GetChartY(middle + DepthLadder.Step(middle)));
            int ticks = DepthLadder.TicksPerBar(stepPixels, MinBarPixels);
            double barSize = ticks * DepthLadder.Step(middle);
            var bidBars = DepthLadder.GroupBy(bids, bids: true, barSize);
            var askBars = DepthLadder.GroupBy(asks, bids: false, barSize);
            float height = Math.Clamp(float.IsFinite(stepPixels) ? (ticks * stepPixels) - 1 : MinRowHeight, MinRowHeight, MaxRowHeight);
            bool rolling = settings.Scale == DepthLadderScale.Baseline && settings.MedianSeconds > 0;
            double median = rolling
                ? this.medianBook.Median(tick, (long)(settings.MedianSeconds * 1000), bids, asks, barSize)
                : DepthLadder.MedianGroup(bidBars, askBars);
            bool byBook = settings.Scale == DepthLadderScale.Baseline && median > 0;
            bool byTime = settings.Scale == DepthLadderScale.TimeToClear || (settings.Scale == DepthLadderScale.Baseline && !byBook);
            var pace = byTime ? this.pace.Read(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), minuteShares) : default;
            bool timed = byTime && pace.PerSecond > 0;

            // With no pace yet, time to clear goes by the float scale.
            bool floatScale = settings.Scale == DepthLadderScale.Float || (byTime && !timed);
            var floatFacts = floatScale ? FloatCacheFile.Get(stock.Name) : null;
            double byFloat = floatFacts is { Known: true, Doubtful: false } ? DepthLadder.FullAtFloat(floatFacts.Float, settings.FloatShare) : double.NaN;
            double faintAt = timed ? pace.PerSecond * settings.FaintSeconds : double.NaN;
            double fullAt = byBook ? median * 4
                : timed ? pace.PerSecond * settings.FullSeconds
                : floatScale && byFloat > 0 ? byFloat
                : settings.Scale switch
                {
                    DepthLadderScale.Float or DepthLadderScale.TimeToClear or DepthLadderScale.Tiers or DepthLadderScale.Baseline => DepthLadder.FullAt(bids, asks, byTier: true, settings.Tiers),
                    DepthLadderScale.MinuteVolume => DepthLadder.FullAtVolume(minuteShares, settings.VolumeMultiple, bids, asks),
                    _ => DepthLadder.FullAt(bids, asks, byTier: false, settings.Tiers),
                };
            if (double.IsNaN(fullAt))
            {
                this.DrawLuld(graphics, converter, window.ClientRectangle, luld, stock, settings);
                return;
            }

            // For the diagnostic, while it's on (LadderRecorder).
            static string Side(List<DepthLadder.Row> rows) => string.Join(";", rows.Take(15).Select(r => FormattableString.Invariant($"{r.Price}:{r.Shares}")));
            LadderRecorder.Book(stock.Name, this, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                () => FormattableString.Invariant($"{pace.PerSecond:0},{pace.LongPerSecond:0},{pace.ShortPerSecond:0},{pace.Scale:0.###},") + $"{Side(bids)},{Side(asks)}");

            // A bar's length in pixels and its shade, 0 to 1. By the book: logarithmic with no top (your choice,
            // 2026-12-01), the median bar at the set length and each doubling as much again. Otherwise the ladder's width times how strong it is.
            Func<double, double> strength = timed
                ? shares => DepthLadder.LogStrength(shares, faintAt, fullAt)
                : shares => DepthLadder.Strength(shares, fullAt);
            Func<double, float> lengthOf = byBook
                ? shares => DepthLadder.LogLength(shares, median, settings.UsualLength)
                : shares => (float)(settings.Width * strength(shares));
            Func<double, double> shadeOf = byBook ? shares => BookBaseline.Shade(shares, median) : strength;

            // What each level has done lately: settled size, pulls, absorption. A pull or absorption worth marking is at
            // least four median levels (where a bar turns solid), a second of trading, or a tenth of full colour on the other scales.
            double scale = timed && pace.Scale > 0 ? pace.Scale : 1;
            double least = byBook ? median * 4 : timed ? faintAt : fullAt / 10;
            this.watch.Book(tick, bids, asks, scale, least);
            var marks = new Marks(this.watch, tick, scale, least);

            var state = graphics.Save();
            try
            {
                graphics.SetClip(area);
                graphics.SmoothingMode = SmoothingMode.None;
                // One height for every bar: its price steps on screen at the book's middle, within 2 to 16 pixels.
                this.DrawSide(graphics, converter, area, bidBars, lengthOf, shadeOf, marks, settings.Bid, settings, height, asks: false);
                this.DrawSide(graphics, converter, area, askBars, lengthOf, shadeOf, marks, settings.Ask, settings, height, asks: true);
                if (settings.Pulls)
                    this.DrawPulls(graphics, converter, area, lengthOf, settings, height, tick);
                // Under the ladder's last bid bar (your request, 2026-12-01), where a bid bar hangs from its price: the readout,
                // then the book's depth OFI and the tape's net acceleration (the same day), kept on the chart together.
                bool readout = settings.BookReadout && usual.Near > 0;
                if (readout || settings.Ofi || settings.Flow)
                {
                    float under = bidBars.Count > 0 ? (float)converter.GetChartY(bidBars[^1].Price) + height
                        : askBars.Count > 0 ? (float)converter.GetChartY(askBars[0].Price) : area.Bottom;
                    float line = graphics.MeasureString("Bids", this.bold).Height;
                    float block = line * ((readout ? 1 : 0) + (settings.Ofi ? 1 : 0) + (settings.Flow ? 1 : 0));
                    // Never on the LULD bands' lines or labels (your request, 2026-12-01): just under or over them.
                    var luldMarks = this.LuldMarks(graphics, converter, area, luld, stock, settings)
                        .Select(m => float.IsFinite(m.LineY) ? (Math.Min(m.Top, m.LineY - 1), Math.Max(m.Top + m.Size.Height, m.LineY + 1)) : (m.Top, m.Top + m.Size.Height))
                        .ToList();
                    float y = DepthLadder.ClearOf(float.IsFinite(under) ? under + 3 : area.Bottom, block, area.Top + 2, area.Bottom - 2, luldMarks);
                    if (readout)
                    {
                        this.DrawReadout(graphics, area, y, BookBaseline.Near(bids) / usual.Near, BookBaseline.Near(asks) / usual.Near, settings);
                        y += line;
                    }

                    if (settings.Ofi)
                    {
                        // Strong past the stock's own 5% most extreme (your choice, 2026-12-01; DepthOfi.Marks).
                        var ofiMarks = this.depthOfi.Marks(tick);
                        this.DrawMeasure(graphics, area, y, "Depth OFI", this.depthOfi.Read(tick), "+0.0;-0.0;0.0", ofiMarks.Buy, ofiMarks.Sell, settings);
                        y += line;
                    }

                    if (settings.Flow)
                        this.DrawMeasure(graphics, area, y, "Net accel", this.flow.Read(tick), "+0.00;-0.00;0.00", settings.FlowMark, -settings.FlowMark, settings);
                }
                this.shown = true;
            }
            finally
            {
                graphics.Restore(state);
            }

            this.DrawLuld(graphics, converter, area, luld, stock, settings);

            string floatWhy = byFloat > 0 ? $"{settings.FloatShare * 100:0.##}% of the float, {floatFacts.Float:#,0}"
                : $"the price tier for {DepthLadder.TierPrice(bids, asks)}, as the float is "
                    + (floatFacts == null ? "not fetched yet" : floatFacts.Doubtful ? "likely out of date" : "unknown");
            string why = settings.Scale switch
            {
                DepthLadderScale.Baseline when byBook => $"bars by the book's median bar {(rolling ? $"over the last {settings.MedianSeconds:0} s" : "now")}, {median:#,0} shares at {settings.UsualLength:0} px and as much again each doubling, {ticks} price step(s) a bar"
                    + (usual.Known ? $"; a side's usual 5 nearest {usual.Near:#,0}" : ""),
                                DepthLadderScale.Baseline => $"no levels in the book, so {floatWhy}",
                DepthLadderScale.TimeToClear when timed => $"{settings.FullSeconds:0.#} s of trading at {pace.PerSecond:#,0} shares/s, faintest at "
                    + $"{faintAt:#,0} ({settings.FaintSeconds:0.#} s), on a log scale; the pace is the faster of the last 5 min's "
                    + (double.IsNaN(pace.LongPerSecond) ? "(bars not in yet)" : $"{pace.LongPerSecond * 60:#,0}/min from IBKR's bars")
                    + " and the last minute's "
                    + (double.IsNaN(pace.ShortPerSecond) ? "(under 15 s in)" : $"{pace.ShortPerSecond * 60:#,0}/min from the tape x {pace.Scale:0.00}"),
                DepthLadderScale.TimeToClear => $"no pace yet (bars not in, or nothing traded), so {floatWhy}",
                DepthLadderScale.Float => floatWhy,
                DepthLadderScale.MinuteVolume when minuteShares > 0 => $"{settings.VolumeMultiple:0.##} x the last minute's {minuteShares:#,0} shares",
                DepthLadderScale.MinuteVolume => "the largest on either side, as nothing traded in the last minute or it's under 15 s in",
                DepthLadderScale.Tiers => $"the price tier for {DepthLadder.TierPrice(bids, asks)}",
                _ => "the largest on either side",
            };
            this.LogOnce($"{stock.Name} {settings.Scale} {minuteShares > 0} {byFloat > 0} {timed} {byBook} {double.IsNaN(pace.LongPerSecond)} {pace.Scale != 1} {double.IsNaN(pace.BusyPerSecond)}",
                () => $"Depth ladder {stock.Name}: {bids.Count} bid and {asks.Count} ask prices, " + (byBook ? "" : $"full colour at {fullAt:#,0} shares ") + $"({why})"
                    + (!timed || double.IsNaN(pace.BusyPerSecond) ? "" : $"; today's busy pace {pace.BusyPerSecond * 60:#,0}/min"));
            this.CountPulls(stock.Name, tick, marks.Pulls);
        }
        catch (Exception ex)
        {
            // The book can change under a repaint, and the ladder must never stop the chart: the next paint tries again.
            this.LogOnce($"{stock?.Name} failed", () => $"Depth ladder {stock?.Name} not drawn: {ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>What the level watch says, as of one paint.</summary>
    private sealed class Marks(LevelWatch watch, long tick, double scale, double least)
    {
        public readonly List<LevelMark> Pulls = watch.Pulls(tick);

        public double Settled(bool ask, DepthLadder.Row row) => watch.Settled(ask, row.Price, row.Shares, tick);

        public bool Absorbing(bool ask, DepthLadder.Row row) => watch.Absorbing(ask, row.Price, row.Shares, tick, scale, least);
    }

    /// <summary>
    /// One side's rows: each a bar from the right edge, all the same height, an ask's sitting on its price (its bottom edge
    /// at the price) and a bid's hanging from it (its top edge at the price), your choice, 2026-11-30, so the two sides
    /// meet at the spread rather than overlapping it. Solid for the size it's kept a few seconds (LevelWatch.Settled),
    /// with an outline out to all it shows, so size that's just appeared reads as hollow until it stays; and a bright edge
    /// when it's absorbing.
    /// </summary>
    /// <param name="lengthOf">A bar's length in pixels for so many shares.</param>
    /// <param name="shadeOf">How strongly a row of so many shares is coloured, 0 to 1.</param>
    private void DrawSide(Graphics graphics, IChartWindowCoordinatesConverter converter, Rectangle area, List<DepthLadder.Group> bars, Func<double, float> lengthOf,
        Func<double, double> shadeOf, Marks marks, Color colour, DepthLadderLook settings, float height, bool asks)
    {
        if (bars.Count == 0)
            return;

        // Each bar's middle: half a bar above an ask's price, half below a bid's.
        float shift = asks ? -height / 2 : height / 2;
        var rows = bars.Select(b => new DepthLadder.Row(b.Price, b.Shares)).ToList();
        var ys = rows.Select(r => (float)converter.GetChartY(r.Price) + shift).ToArray();
        float right = area.Right - 1;
        using var text = new SolidBrush(Color.FromArgb(230, 235, 235, 235));
        using var outline = new Pen(Color.FromArgb(170, colour), 1);
        using var absorbed = new Pen(settings.Absorbed, 2);
        for (int i = 0; i < rows.Count; i++)
        {
            float y = ys[i];
            if (y < area.Top - MaxRowHeight || y > area.Bottom + MaxRowHeight)
                continue;

            // With no top on the usual-book scale, a bar can run across the whole chart, but no further.
            double settled = bars[i].Levels.Sum(level => marks.Settled(asks, level));
            double strength = shadeOf(settled);
            // At least 3 pixels even when the chart's area has no width, as for a moment while it's resized (SPWR, 2026-12-04:
            // a width of -116 made the clamp throw, and the ladder and LULD bands went missing for that paint).
            float width = Math.Clamp(lengthOf(settled), 3, Math.Max(3, area.Width));
            float shownWidth = Math.Clamp(lengthOf(rows[i].Shares), 3, Math.Max(3, area.Width));
            float top = y - (height / 2);
            if (shownWidth > width + 1)
                graphics.DrawRectangle(outline, right - shownWidth, top, shownWidth - 1, Math.Max(1, height - 1));

            int alpha = (int)Math.Round(60 + (195 * strength));
            using (var fill = new SolidBrush(Color.FromArgb(alpha, colour)))
                graphics.FillRectangle(fill, right - width, top, width, height);
            if (settings.Absorbing && bars[i].Levels.Any(level => marks.Absorbing(asks, level)))
                graphics.DrawRectangle(absorbed, right - shownWidth, top, shownWidth - 1, Math.Max(1, height - 1));
        }

        // The sizes, whatever the bars' height: from the best price out, each with room from the last so none overlap
        // (DepthLadder.Labelled), and none under 10 hundred by default (your request, 2026-11-30). No backing behind them
        // (your choice, the same day).
        if (!settings.Sizes)
            return;

        float labelHeight = this.font.GetHeight(graphics);
        foreach (int i in DepthLadder.LabelledSizes(rows, ys, settings.LeastSize, labelHeight, area.Top, area.Bottom))
        {
            string size = DepthLadder.Hundreds(rows[i].Shares).ToString("#,0");
            var measured = graphics.MeasureString(size, this.font);
            float x = right - measured.Width - 2, top = ys[i] - (measured.Height / 2);
            graphics.DrawString(size, this.font, text, x, top);
        }
    }

    /// <summary>
    /// Size pulled without trading: a dashed outline as long as the size was, where it was, with what was pulled in
    /// hundreds, fading out over 3 seconds.
    /// </summary>
    private void DrawPulls(Graphics graphics, IChartWindowCoordinatesConverter converter, Rectangle area, Func<double, float> lengthOf, DepthLadderLook settings, float height, long tick)
    {
        float right = area.Right - 1;
        foreach (var pull in this.watch.Pulls(tick))
        {
            double fade = 1 - Math.Clamp((double)(tick - pull.AtMs) / LevelWatch.MarkMs, 0, 1);
            int alpha = (int)Math.Round(255 * fade);
            if (alpha <= 0)
                continue;

            float y = (float)converter.GetChartY(pull.Price) + (pull.Ask ? -height / 2 : height / 2);
            if (y < area.Top - MaxRowHeight || y > area.Bottom + MaxRowHeight)
                continue;

            float width = Math.Clamp(lengthOf(pull.Shares), 3, Math.Max(3, area.Width));
            using var pen = new Pen(Color.FromArgb(alpha, settings.Pulled), 1.5f) { DashStyle = DashStyle.Dash };
            graphics.DrawRectangle(pen, right - width, y - (height / 2), width - 1, Math.Max(1, height - 1));
            if (!settings.Sizes)
                continue;

            string pulled = "-" + DepthLadder.Hundreds(pull.Shares).ToString("#,0");
            using var brush = new SolidBrush(Color.FromArgb(alpha, settings.Pulled));
            var measured = graphics.MeasureString(pulled, this.font);
            graphics.DrawString(pulled, this.font, brush, right - width - measured.Width - 2, y - (measured.Height / 2));
        }
    }

    /// <summary>
    /// The LULD bands from the book (your request, 2026-12-01): a dashed line across the chart at each, with its price at
    /// the right edge, "LU 4.62" above the upper line and "LD 3.78" under the lower, "~" when the plugin estimated the
    /// band. A band off the chart keeps its price at that edge, with an arrow, so it's always in view.
    /// </summary>
    private void DrawLuld(Graphics graphics, IChartWindowCoordinatesConverter converter, Rectangle area, DepthLadder.LuldBands luld, Symbol stock, DepthLadderLook settings)
    {
        if (!settings.Luld || (double.IsNaN(luld.Up) && double.IsNaN(luld.Down)))
            return;

        var state = graphics.Save();
        try
        {
            graphics.SetClip(area);
            graphics.SmoothingMode = SmoothingMode.None;
            using var pen = new Pen(settings.LuldColour, 1) { DashStyle = DashStyle.Dash };
            using var brush = new SolidBrush(settings.LuldColour);
            foreach (var mark in this.LuldMarks(graphics, converter, area, luld, stock, settings))
            {
                if (float.IsFinite(mark.LineY))
                    graphics.DrawLine(pen, area.Left, mark.LineY, area.Right, mark.LineY);
                graphics.DrawString(mark.Text, this.bold, brush, area.Right - mark.Size.Width - 4, mark.Top);
            }
        }
        finally
        {
            graphics.Restore(state);
        }
    }

    /// <summary>
    /// Each LULD band as it's drawn: its label's text, top and size, and its line's height on the chart, NaN when the band
    /// is off the chart and its label pinned to the edge. None with the bands off or unknown.
    /// </summary>
    private List<(string Text, float Top, SizeF Size, float LineY)> LuldMarks(Graphics graphics, IChartWindowCoordinatesConverter converter, Rectangle area, DepthLadder.LuldBands luld, Symbol stock, DepthLadderLook settings)
    {
        var marks = new List<(string Text, float Top, SizeF Size, float LineY)>();
        if (!settings.Luld)
            return marks;

        foreach (var (price, rough, upper) in new[] { (luld.Up, luld.UpRough, true), (luld.Down, luld.DownRough, false) })
        {
            if (double.IsNaN(price))
                continue;

            float y = (float)converter.GetChartY(price);
            if (!float.IsFinite(y))
                continue;

            bool above = y < area.Top, below = y > area.Bottom;
            string text = $"{(upper ? "LU" : "LD")} {(rough ? "~" : "")}{stock.FormatPrice(price)}{(above ? " ▲" : below ? " ▼" : "")}";
            var size = graphics.MeasureString(text, this.bold);
            // Pinned above, under the FRVP button, not on it (2026-12-01).
            float top = above ? StackTop(area)
                : below ? area.Bottom - size.Height - 2
                : upper ? y - size.Height - 1 : y + 1;
            marks.Add((text, Math.Clamp(top, area.Top, Math.Max(area.Top, area.Bottom - size.Height)), size, above || below ? float.NaN : y));
        }

        return marks;
    }

    /// <summary>
    /// Under the FRVP button (FixedRangeView) in the chart's top right, for the LULD band's label when it's pinned above
    /// the chart, as it sat on the button (2026-12-01).
    /// </summary>
    private static float StackTop(Rectangle area) => area.Top + FixedRangeView.ButtonBottom + 4;

    /// <summary>
    /// Each side's 5 nearest levels against the stock's usual (your choice, 2026-12-01): "Bids 0.6x · Asks 2.1x", each side
    /// in its own colour, to see the book thin out or stack up as it happens. Right under the ladder's last bid bar (your
    /// request, the same day, after the top right, where it sat on the FRVP button), at y.
    /// </summary>
    private void DrawReadout(Graphics graphics, Rectangle area, float y, double bids, double asks, DepthLadderLook settings)
    {
        string bidText = $"Bids {bids:0.0}x", gap = "  ·  ", askText = $"Asks {asks:0.0}x";
        float bidWidth = graphics.MeasureString(bidText, this.bold).Width, gapWidth = graphics.MeasureString(gap, this.bold).Width;
        float askWidth = graphics.MeasureString(askText, this.bold).Width;
        float x = area.Right - bidWidth - gapWidth - askWidth - 6;
        using var bidBrush = new SolidBrush(settings.Bid);
        using var askBrush = new SolidBrush(settings.Ask);
        using var gray = new SolidBrush(Color.FromArgb(200, 200, 200, 200));
        graphics.DrawString(bidText, this.bold, bidBrush, x, y);
        graphics.DrawString(gap, this.bold, gray, x + bidWidth, y);
        graphics.DrawString(askText, this.bold, askBrush, x + bidWidth + gapWidth, y);
    }

    /// <summary>
    /// One of the readings under the readout, right-aligned at y: the book's depth OFI (DepthOfi) or the tape's net
    /// buy/sell acceleration (FlowAcceleration), as "Net accel -1.10 ▼" in the ask's colour past the selling mark,
    /// "+0.93 ▲" in the bid's past the buying one, grey between, and a dash until there's enough to go by.
    /// </summary>
    private void DrawMeasure(Graphics graphics, Rectangle area, float y, string name, double value, string format, double buyMark, double sellMark, DepthLadderLook settings)
    {
        bool buying = value >= buyMark, selling = value <= sellMark;
        string text = double.IsNaN(value) ? name + " –"
            : name + " " + value.ToString(format, CultureInfo.InvariantCulture) + (buying ? " ▲" : selling ? " ▼" : "");
        using var brush = new SolidBrush(buying ? settings.Bid : selling ? settings.Ask : Color.FromArgb(200, 200, 200, 200));
        float width = graphics.MeasureString(text, this.bold).Width;
        graphics.DrawString(text, this.bold, brush, area.Right - width - 6, y);
    }

    /// <summary>For the log: the pulls marked, a line a minute while there are any.</summary>
    private void CountPulls(string stock, long tick, List<LevelMark> pulls)
    {
        foreach (var pull in pulls)
        {
            if (pull.AtMs <= this.countedPullMs)
                continue;
            this.pullsCounted++;
            this.largestPull = Math.Max(this.largestPull, pull.Shares);
        }

        if (pulls.Count > 0)
            this.countedPullMs = Math.Max(this.countedPullMs, pulls.Max(p => p.AtMs));
        if (tick - this.countFromMs < 60_000)
            return;

        if (this.pullsCounted > 0)
            Core.Instance.Loggers.Log($"Depth ladder {stock}: {this.pullsCounted} pulls marked in the last {(tick - this.countFromMs) / 1000} s, the largest {this.largestPull:#,0} shares", LoggingLevel.System);
        this.countFromMs = tick;
        this.pullsCounted = 0;
        this.largestPull = 0;
    }

    private void LogOnce(string key, Func<string> message)
    {
        if (key == this.logged)
            return;
        this.logged = key;
        Core.Instance.Loggers.Log(message(), LoggingLevel.System);
    }
}
