using System.Drawing;
using System.Drawing.Drawing2D;
using TradingPlatform.BusinessLayer;
using TradingPlatform.BusinessLayer.Chart;

namespace ScalpFeedIndicators;

/// <param name="Width">The widest a row's bar goes, in pixels, at full colour.</param>
/// <param name="ByTier">Full colour at the price tier's size; otherwise at the largest row on either side.</param>
/// <param name="Tiers">Upper price and shares for full colour, in rising order, the last open-ended.</param>
internal sealed record DepthLadderLook(int Width, bool ByTier, (double Below, double Shares)[] Tiers, Color Bid, Color Ask, bool Sizes);

/// <summary>
/// The market depth as a ladder at the chart's right edge (your request, 2026-11-30): each price's bids or asks as a bar
/// at that price, longer and stronger the larger it is, on one scale for both sides (DepthLadder), with its size in
/// hundreds as the Market Depth panel shows it. Rows are the same ones the panel gets from the plugin, its venue rows
/// added up by price, without the Res and LULD marker rows.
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

    public void Start(Symbol chartSymbol, DepthLadderLook settings)
    {
        this.Stop();
        this.look = settings;
        this.symbol = chartSymbol;
        if (chartSymbol == null)
            return;

        chartSymbol.NewLevel2 += this.OnLevel2;
        this.timer = new System.Threading.Timer(_ => this.OnTimer(), null, RedrawMs, RedrawMs);
    }

    public void Stop()
    {
        var was = this.symbol;
        this.symbol = null;
        if (was != null)
            was.NewLevel2 -= this.OnLevel2;
        this.timer?.Dispose();
        this.timer = null;
        Interlocked.Exchange(ref this.lastBookTicks, 0);
    }

    private void OnLevel2(Symbol from, Level2Quote quote, DOMQuote dom)
    {
        Interlocked.Exchange(ref this.lastBookTicks, DateTime.UtcNow.Ticks);
        this.dirty = true;
    }

    private bool Fresh()
    {
        long last = Interlocked.Read(ref this.lastBookTicks);
        return last != 0 && DateTime.UtcNow.Ticks - last <= StaleTicks;
    }

    /// <summary>A redraw when the book changed, and once when it goes stale so the ladder comes off.</summary>
    private void OnTimer()
    {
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
            double fullAt = DepthLadder.FullAt(bids, asks, settings.ByTier, settings.Tiers);
            if (double.IsNaN(fullAt))
                return;

            var converter = window.CoordinatesConverter;
            Rectangle area = window.ClientRectangle;
            var state = graphics.Save();
            try
            {
                graphics.SetClip(area);
                graphics.SmoothingMode = SmoothingMode.None;
                this.DrawSide(graphics, converter, area, bids, fullAt, settings.Bid, settings);
                this.DrawSide(graphics, converter, area, asks, fullAt, settings.Ask, settings);
                this.shown = true;
            }
            finally
            {
                graphics.Restore(state);
            }

            this.LogOnce($"{stock.Name} {bids.Count}/{asks.Count}/{settings.ByTier}",
                () => $"Depth ladder {stock.Name}: {bids.Count} bid and {asks.Count} ask prices, full colour at {fullAt:#,0} shares " +
                      (settings.ByTier ? $"(price tier for {DepthLadder.TierPrice(bids, asks)})" : "(the largest on either side)"));
        }
        catch (Exception ex)
        {
            // The book can change under a repaint, and the ladder must never stop the chart: the next paint tries again.
            this.LogOnce($"{stock?.Name} failed", () => $"Depth ladder {stock?.Name} not drawn: {ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>One side's rows: each a bar from the right edge, centred on its price, as tall as the gap to its neighbours allows.</summary>
    private void DrawSide(Graphics graphics, IChartWindowCoordinatesConverter converter, Rectangle area, List<DepthLadder.Row> rows, double fullAt, Color colour, DepthLadderLook settings)
    {
        if (rows.Count == 0)
            return;

        var ys = rows.Select(r => (float)converter.GetChartY(r.Price)).ToArray();
        float right = area.Right - 1;
        using var text = new SolidBrush(Color.FromArgb(230, 235, 235, 235));
        for (int i = 0; i < rows.Count; i++)
        {
            float y = ys[i];
            if (y < area.Top - MaxRowHeight || y > area.Bottom + MaxRowHeight)
                continue;

            float gap = float.MaxValue;
            if (i > 0)
                gap = Math.Min(gap, Math.Abs(y - ys[i - 1]));
            if (i < rows.Count - 1)
                gap = Math.Min(gap, Math.Abs(ys[i + 1] - y));
            float height = gap == float.MaxValue ? 12 : Math.Clamp(gap - 1, MinRowHeight, MaxRowHeight);

            double strength = DepthLadder.Strength(rows[i].Shares, fullAt);
            float width = (float)Math.Max(3, settings.Width * strength);
            int alpha = (int)Math.Round(60 + (195 * strength));
            using (var fill = new SolidBrush(Color.FromArgb(alpha, colour)))
                graphics.FillRectangle(fill, right - width, y - (height / 2), width, height);

            if (settings.Sizes && height >= 9)
            {
                string size = DepthLadder.Hundreds(rows[i].Shares).ToString("#,0");
                var measured = graphics.MeasureString(size, this.font);
                graphics.DrawString(size, this.font, text, right - measured.Width - 2, y - (measured.Height / 2));
            }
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
