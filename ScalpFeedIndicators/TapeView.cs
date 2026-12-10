using System.Drawing;
using System.Drawing.Drawing2D;
using TradingPlatform.BusinessLayer;
using TradingPlatform.BusinessLayer.Chart;

namespace ScalpFeedIndicators;

/// <param name="List">Show the time and sales list.</param>
/// <param name="Rows">The list's rows.</param>
/// <param name="Corner">The list's corner: TapeCorner.</param>
/// <param name="Dots">Show each print as a dot at its price.</param>
/// <param name="FadeMs">How long a dot stays, drifting left as it fades.</param>
/// <param name="TrailWidth">How far a dot drifts, in pixels.</param>
/// <param name="RightGap">Pixels the list keeps clear at the chart's right edge, for the depth ladder.</param>
/// <param name="DotsGapPercent">How far from the chart's right edge the dots' trail ends, in % of the chart's width.</param>
/// <param name="BigBy">What a big print is measured against: TapeBig.</param>
/// <param name="TopShare">With TapeBig.Stock, a big print is the stock's top this share of its prints (0.01 the top 1%).</param>
/// <param name="BigShare">With TapeBig.MinuteVolume, or until the stock has prints enough, a big print is this part of the last minute's traded shares or more.</param>
/// <param name="MinShares">The list and dots leave out prints under this many shares (Tape.Shows); 0 shows them all.</param>
internal sealed record TapeLook(bool List, int Rows, int Corner, bool Dots, long FadeMs, int TrailWidth, int RightGap, double DotsGapPercent,
    int BigBy, double TopShare, double BigShare, Color Buy, Color Sell, Color Between, double MinShares = 0);

/// <summary>What the tape's big print is measured against, as Key Moving Averages' setting stores it.</summary>
internal static class TapeBig
{
    public const int Stock = 0;
    public const int MinuteVolume = 1;
}

/// <summary>The tape list's corners, as Key Moving Averages' setting stores them.</summary>
internal static class TapeCorner
{
    public const int BottomLeft = 0;
    public const int TopLeft = 1;
    public const int BottomRight = 2;
    public const int TopRight = 3;
}

/// <summary>
/// The tape on the chart (your request, 2026-11-30), from the chart stock's prints as they arrive (Symbol.NewLast), the
/// same tape the time and sales panel shows, less prints under 100 shares by default (your request, 2026-12-02; a
/// setting, 0 for all), which still count toward the minute's volume. The list: the latest prints, newest on top, time, price
/// and size, green at the ask, red at the bid, grey between, brighter outside the quote, big prints in bold. The dots:
/// each print at its price, its trail ending at the chart's right edge, over the depth ladder (your choice, 2026-12-01,
/// back from 5% of the chart's width in; a setting still moves it in), bigger for more shares, drifting left and
/// fading out. A big print, the largest dot and a bold row, is by default one among the stock's biggest: the size at
/// the top 1% of its round-lot prints in the last 30 minutes (PrintBaseline; your choice, 2026-11-30), so a dot shows
/// how unusual a print is for this stock rather than how it compares with the last minute, which on a busy minute made
/// everything small and on a quiet one everything big. Until the chart has seen 50 round-lot prints, and with the
/// setting switched, it's a set part of the last minute's traded shares (10% by default); with no minute to go by yet,
/// the largest print on screen. Redraws on each print and, while dots are fading, every 150 ms.
/// </summary>
internal sealed class TapeView(Indicator owner)
{
    private const int RedrawMs = 150;
    private const float SmallestDot = 2.5f;
    private const float LargestDot = 11;

    private readonly Tape tape = new();
    private readonly RollingVolume minute = new();
    private readonly PrintBaseline baseline = new();
    private readonly Font font = new("Consolas", 8f);
    private readonly Font bold = new("Consolas", 8f, FontStyle.Bold);
    private Symbol symbol;
    private TapeLook look;
    private System.Threading.Timer timer;
    private volatile bool dirty;
    private long lastPrintMs;
    private string logged;

    public void Start(Symbol chartSymbol, TapeLook settings)
    {
        this.Stop();
        this.look = settings;
        this.symbol = chartSymbol;
        this.tape.Clear();
        this.baseline.Clear();
        if (chartSymbol == null)
            return;

        this.minute.Start(Environment.TickCount64);
        chartSymbol.NewLast += this.OnLast;
        this.timer = new System.Threading.Timer(_ => this.OnTimer(), null, RedrawMs, RedrawMs);
    }

    public void Stop()
    {
        var was = this.symbol;
        this.symbol = null;
        if (was != null)
            was.NewLast -= this.OnLast;
        this.timer?.Dispose();
        this.timer = null;
    }

    private void OnLast(Symbol from, Last last)
    {
        if (last == null)
            return;

        long now = Environment.TickCount64;
        this.minute.Add(now, last.Size);
        this.baseline.Add(now, last.Size);
        if (!Tape.Shows(last.Size, this.look?.MinShares ?? 0))
            return;

        var side = Tape.SideOf(last.AggressorFlag == AggressorFlag.Buy, last.AggressorFlag == AggressorFlag.Sell, last.Buyer);
        this.tape.Add(new TapePrint(now, last.Time.ToLocalTime(), last.Price, last.Size, side));
        Interlocked.Exchange(ref this.lastPrintMs, now);
        this.dirty = true;
    }

    /// <summary>A redraw after a print, and while any dot is still fading.</summary>
    private void OnTimer()
    {
        var settings = this.look;
        bool fading = settings is { Dots: true } && Environment.TickCount64 - Interlocked.Read(ref this.lastPrintMs) < settings.FadeMs + RedrawMs;
        if (!this.dirty && !fading)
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
            if (window == null || graphics == null || stock == null || settings == null)
                return;

            long now = Environment.TickCount64;
            var recent = settings.Dots ? this.tape.Within(now, settings.FadeMs) : [];
            var rows = settings.List ? this.tape.Latest(settings.Rows) : [];
            if (recent.Count == 0 && rows.Count == 0)
                return;

            double minuteShares = this.minute.PerMinute(now);
            double stockTop = settings.BigBy == TapeBig.Stock ? this.baseline.Top(now, settings.TopShare) : double.NaN;
            string by = stockTop > 0 ? "stock" : minuteShares > 0 ? "minute" : "screen";
            double big = by switch
            {
                "stock" => stockTop,
                "minute" => minuteShares * settings.BigShare,
                _ => recent.Concat(rows).Select(p => p.Size).DefaultIfEmpty(0).Max(),
            };

            Rectangle area = window.ClientRectangle;
            var state = graphics.Save();
            try
            {
                graphics.SetClip(area);
                // In dollars on a log scale too (ChartScale); none where the chart's scale can't be worked out.
                var converter = ChartScale.Converter(owner);
                if (recent.Count > 0 && converter != null)
                    this.DrawDots(graphics, converter, area, recent, now, big, settings);
                if (rows.Count > 0)
                    this.DrawList(graphics, area, rows, big, stock, settings);
            }
            finally
            {
                graphics.Restore(state);
            }

            this.LogOnce($"{stock.Name} {settings.List} {settings.Dots} {by}",
                () => $"Tape on chart {stock.Name}: list {(settings.List ? $"{settings.Rows} rows" : "off")}, dots {(settings.Dots ? $"{settings.FadeMs / 1000.0:0.#} s" : "off")}, " +
                      $"{(settings.MinShares > 0 ? $"prints under {settings.MinShares:#,0} shares left out" : "every print")}, big at {big:#,0} shares (" + (by switch
                {
                    "stock" => $"the stock's top {settings.TopShare * 100:0.##}% of its {this.baseline.Count:#,0} round-lot prints in the last 30 min",
                    "minute" => $"{settings.BigShare:0.##} x the last minute's {minuteShares:#,0}"
                        + (settings.BigBy == TapeBig.Stock ? $", until the stock has {PrintBaseline.Fewest} round-lot prints, {this.baseline.Count} so far" : ""),
                    _ => "the largest print on screen",
                }) + ")");
        }
        catch (Exception ex)
        {
            // A print can land under a repaint, and the tape must never stop the chart: the next paint tries again.
            this.LogOnce($"{stock?.Name} failed", () => $"Tape on chart {stock?.Name} not drawn: {ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>Oldest first, so the newest dots sit on top.</summary>
    private void DrawDots(Graphics graphics, IChartWindowCoordinatesConverter converter, Rectangle area, List<TapePrint> recent, long now, double big, TapeLook settings)
    {
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        float right = area.Right - (float)(area.Width * settings.DotsGapPercent / 100) - LargestDot - 2;
        for (int i = recent.Count - 1; i >= 0; i--)
        {
            var print = recent[i];
            long age = now - print.Ms;
            float x = Tape.TrailX(right, settings.TrailWidth, age, settings.FadeMs);
            float y = (float)converter.GetChartY(print.Price);
            float radius = Tape.Radius(print.Size, big, SmallestDot, LargestDot);
            int alpha = (int)Math.Round(255 * Tape.Fade(age, settings.FadeMs));
            if (alpha <= 0)
                continue;

            using var brush = new SolidBrush(Color.FromArgb(alpha, this.Colour(print.Side, settings)));
            graphics.FillEllipse(brush, x - radius, y - radius, radius * 2, radius * 2);
        }
    }

    private void DrawList(Graphics graphics, Rectangle area, List<TapePrint> rows, double big, Symbol stock, TapeLook settings)
    {
        graphics.SmoothingMode = SmoothingMode.None;
        var lines = rows.Select(p => (Print: p, Text: $"{p.Local:HH:mm:ss}  {stock.FormatPrice(p.Price),9}  {p.Size,8:#,0}")).ToList();
        float lineHeight = this.font.GetHeight(graphics) + 1;
        float width = lines.Max(l => graphics.MeasureString(l.Text, this.bold).Width) + 8;
        float height = (lineHeight * lines.Count) + 6;

        bool left = settings.Corner is TapeCorner.BottomLeft or TapeCorner.TopLeft;
        bool top = settings.Corner is TapeCorner.TopLeft or TapeCorner.TopRight;
        float x = left ? area.Left + 6 : area.Right - settings.RightGap - width - 6;
        float y = top ? area.Top + 24 : area.Bottom - height - 6;

        using (var back = new SolidBrush(Color.FromArgb(200, 23, 23, 23))) // #171717, as the chart's plates (2026-12-02)
            graphics.FillRectangle(back, x, y, width, height);

        float rowY = y + 3;
        foreach (var (print, text) in lines)
        {
            using var brush = new SolidBrush(this.Colour(print.Side, settings));
            graphics.DrawString(text, Tape.IsBig(print.Size, big) ? this.bold : this.font, brush, x + 4, rowY);
            rowY += lineHeight;
        }
    }

    /// <summary>The side's colour, a lighter shade outside the quote.</summary>
    private Color Colour(TapeSide side, TapeLook settings) => side switch
    {
        TapeSide.AboveAsk => Lighter(settings.Buy),
        TapeSide.AtAsk => settings.Buy,
        TapeSide.AtBid => settings.Sell,
        TapeSide.BelowBid => Lighter(settings.Sell),
        _ => settings.Between,
    };

    private static Color Lighter(Color c) => Color.FromArgb(c.A, c.R + ((255 - c.R) / 2), c.G + ((255 - c.G) / 2), c.B + ((255 - c.B) / 2));

    private void LogOnce(string key, Func<string> message)
    {
        if (key == this.logged)
            return;
        this.logged = key;
        Core.Instance.Loggers.Log(message(), LoggingLevel.System);
    }
}
