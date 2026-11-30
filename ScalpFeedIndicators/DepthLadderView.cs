using System.Drawing;
using System.Drawing.Drawing2D;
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
internal sealed record DepthLadderLook(int Width, int Scale, (double Below, double Shares)[] Tiers, double VolumeMultiple, double FloatShare,
    double FaintSeconds, double FullSeconds, Color Bid, Color Ask, bool Sizes, double LeastSize);

/// <summary>The depth ladder's colour scales, as Key Moving Averages' setting stores them.</summary>
internal static class DepthLadderScale
{
    public const int Largest = 0;
    public const int Tiers = 1;
    public const int MinuteVolume = 2;
    public const int Float = 3;
    public const int TimeToClear = 4;
}

/// <summary>
/// The market depth as a ladder at the chart's right edge (your request, 2026-11-30): each price's bids or asks as a bar
/// at that price, longer and stronger the larger it is, on one scale for both sides (DepthLadder), with its size in
/// hundreds as the Market Depth panel shows it. By default a level is coloured by its time to clear (your choice,
/// 2026-11-30): how many seconds of the stock's current trading it would take to eat through, its shares over the pace
/// (TradingPace: the faster of the last minute's and the last 5 minutes' average, from IBKR's 1-minute bars and the
/// chart's prints), on a log scale from faintest at 1 second to full at 10 (your choice, after 30 the same day). That says whether a level can hold up a move
/// now, which a fixed size can't: 50,000 shares is a wall at 500 a second and nothing at 20,000. With no pace yet (bars
/// not in, nothing traded), it goes by the float scale. The others, all still there to pick, were earlier choices the
/// same day: 1% of the stock's public float (from float-cache.json as the Watchlist's Float column reads it,
/// FloatCacheFile; with the float unknown or out of date, the price tier), a size set for the stock's price tier, a
/// share of the last minute's traded shares (from the chart's prints, Symbol.NewLast), and the largest size on either
/// side. Rows are the same ones the panel gets from the plugin, its venue rows added up by price, without the Res and
/// LULD marker rows.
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

    private readonly Font font = new("Segoe UI", 7.5f);
    private Symbol symbol;
    private DepthLadderLook look;
    private System.Threading.Timer timer;
    private volatile bool dirty;
    private volatile bool shown;
    private long lastBookTicks;
    private string logged;
    private readonly RollingVolume minute = new();
    private readonly TradingPace pace = new();
    private const long BarsAfterMs = 10_000;
    private const long BarsSettledMs = 3_000;
    private const long BarsRetryMs = 15_000;
    private long nextBarsMs;
    private int readingBars;
    private int barsReads;
    private int generation;

    public void Start(Symbol chartSymbol, DepthLadderLook settings)
    {
        this.Stop();
        this.look = settings;
        this.symbol = chartSymbol;
        Interlocked.Increment(ref this.generation);
        this.pace.Start(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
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
                long to = TradingPace.MinuteOf(now - BarsSettledMs);
                long from = to - ((TradingPace.LongMinutes + 1) * TradingPace.MinuteMs);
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
            double minuteShares = this.minute.PerMinute(Environment.TickCount64);
            bool byTime = settings.Scale == DepthLadderScale.TimeToClear;
            var pace = byTime ? this.pace.Read(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), minuteShares) : default;
            bool timed = byTime && pace.PerSecond > 0;

            // With no pace yet, time to clear goes by the float scale.
            bool floatScale = settings.Scale == DepthLadderScale.Float || (byTime && !timed);
            var floatFacts = floatScale ? FloatCacheFile.Get(stock.Name) : null;
            double byFloat = floatFacts is { Known: true, Doubtful: false } ? DepthLadder.FullAtFloat(floatFacts.Float, settings.FloatShare) : double.NaN;
            double faintAt = timed ? pace.PerSecond * settings.FaintSeconds : double.NaN;
            double fullAt = timed ? pace.PerSecond * settings.FullSeconds
                : floatScale && byFloat > 0 ? byFloat
                : settings.Scale switch
                {
                    DepthLadderScale.Float or DepthLadderScale.TimeToClear or DepthLadderScale.Tiers => DepthLadder.FullAt(bids, asks, byTier: true, settings.Tiers),
                    DepthLadderScale.MinuteVolume => DepthLadder.FullAtVolume(minuteShares, settings.VolumeMultiple, bids, asks),
                    _ => DepthLadder.FullAt(bids, asks, byTier: false, settings.Tiers),
                };
            if (double.IsNaN(fullAt))
                return;

            Func<double, double> strength = timed
                ? shares => DepthLadder.LogStrength(shares, faintAt, fullAt)
                : shares => DepthLadder.Strength(shares, fullAt);

            var converter = window.CoordinatesConverter;
            Rectangle area = window.ClientRectangle;
            var state = graphics.Save();
            try
            {
                graphics.SetClip(area);
                graphics.SmoothingMode = SmoothingMode.None;
                // One height for every bar: a price step on screen at the book's middle, within 2 to 16 pixels.
                double middle = DepthLadder.TierPrice(bids, asks);
                float step = (float)Math.Abs(converter.GetChartY(middle) - converter.GetChartY(middle + DepthLadder.Step(middle)));
                float height = Math.Clamp(float.IsFinite(step) ? step - 1 : MinRowHeight, MinRowHeight, MaxRowHeight);
                this.DrawSide(graphics, converter, area, bids, strength, settings.Bid, settings, height, asks: false);
                this.DrawSide(graphics, converter, area, asks, strength, settings.Ask, settings, height, asks: true);
                this.shown = true;
            }
            finally
            {
                graphics.Restore(state);
            }

            string floatWhy = byFloat > 0 ? $"{settings.FloatShare * 100:0.##}% of the float, {floatFacts.Float:#,0}"
                : $"the price tier for {DepthLadder.TierPrice(bids, asks)}, as the float is "
                    + (floatFacts == null ? "not fetched yet" : floatFacts.Doubtful ? "likely out of date" : "unknown");
            string why = settings.Scale switch
            {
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
            this.LogOnce($"{stock.Name} {settings.Scale} {minuteShares > 0} {byFloat > 0} {timed} {double.IsNaN(pace.LongPerSecond)} {pace.Scale != 1}",
                () => $"Depth ladder {stock.Name}: {bids.Count} bid and {asks.Count} ask prices, full colour at {fullAt:#,0} shares ({why})");
        }
        catch (Exception ex)
        {
            // The book can change under a repaint, and the ladder must never stop the chart: the next paint tries again.
            this.LogOnce($"{stock?.Name} failed", () => $"Depth ladder {stock?.Name} not drawn: {ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>
    /// One side's rows: each a bar from the right edge, all the same height, an ask's sitting on its price (its bottom edge
    /// at the price) and a bid's hanging from it (its top edge at the price), your choice, 2026-11-30, so the two sides
    /// meet at the spread rather than overlapping it.
    /// </summary>
    /// <param name="strengthOf">How strongly a row of so many shares is coloured, 0 to 1.</param>
    private void DrawSide(Graphics graphics, IChartWindowCoordinatesConverter converter, Rectangle area, List<DepthLadder.Row> rows, Func<double, double> strengthOf, Color colour, DepthLadderLook settings, float height, bool asks)
    {
        if (rows.Count == 0)
            return;

        // Each bar's middle: half a bar above an ask's price, half below a bid's.
        float shift = asks ? -height / 2 : height / 2;
        var ys = rows.Select(r => (float)converter.GetChartY(r.Price) + shift).ToArray();
        float right = area.Right - 1;
        using var text = new SolidBrush(Color.FromArgb(230, 235, 235, 235));
        for (int i = 0; i < rows.Count; i++)
        {
            float y = ys[i];
            if (y < area.Top - MaxRowHeight || y > area.Bottom + MaxRowHeight)
                continue;

            double strength = strengthOf(rows[i].Shares);
            float width = (float)Math.Max(3, settings.Width * strength);
            int alpha = (int)Math.Round(60 + (195 * strength));
            using (var fill = new SolidBrush(Color.FromArgb(alpha, colour)))
                graphics.FillRectangle(fill, right - width, y - (height / 2), width, height);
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

    private void LogOnce(string key, Func<string> message)
    {
        if (key == this.logged)
            return;
        this.logged = key;
        Core.Instance.Loggers.Log(message(), LoggingLevel.System);
    }
}
