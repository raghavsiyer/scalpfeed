using System.Globalization;
using System.Runtime.CompilerServices;
using TradingPlatform.BusinessLayer;
using TradingPlatform.BusinessLayer.Chart;

namespace ScalpFeedIndicators;

/// <summary>
/// The chart's price scale, for anything an indicator draws at a price (2026-12-02). On a linear chart, Quantower's
/// coordinates converter takes and gives dollars; on its log scale it takes and gives its log number for a price
/// (LogScale), so the depth ladder, LULD bands, tape dots, VPOC and MACD-V marks went to the wrong heights. Converter
/// hands out the chart's own converter on a linear chart, and on a log one a wrapper that turns dollars into that
/// number and back, from the chart's own settings (scale type, start price, log base), read every 2 seconds per chart.
/// Null on a log chart with no start price to go by, so nothing is drawn at a wrong height.
/// </summary>
internal static class ChartScale
{
    private const long ReadEveryMs = 2_000;

    private sealed class Reading
    {
        public bool Read;
        public long AtMs;
        public int Kind = -1;
        public int Start = -1;
        public double LogBase = double.NaN;
        public string Names = "";
    }

    private static readonly ConditionalWeakTable<IChart, Reading> Readings = new();

    /// <summary>The converter for drawing at prices on the indicator's chart, or null where it can't be worked out.</summary>
    public static IChartWindowCoordinatesConverter Converter(Indicator owner)
    {
        var window = owner?.CurrentChart?.MainWindow;
        var inner = window?.CoordinatesConverter;
        if (inner == null)
            return null;

        var (log, start, logBase, _) = Of(owner);
        if (!log)
            return inner;
        return double.IsNaN(start) ? null : new LogConverter(inner, start, logBase);
    }

    /// <summary>
    /// Whether the indicator's chart is on the log scale, and if so its start price (NaN when there's none to go by)
    /// and log base, with the settings' names for the log.
    /// </summary>
    public static (bool Log, double Start, double LogBase, string Names) Of(Indicator owner)
    {
        var chart = owner?.CurrentChart;
        if (chart == null)
            return (false, double.NaN, double.NaN, "");

        var reading = Read(chart);
        if (reading.Kind != LogScale.Logarithmic)
            return (false, double.NaN, double.NaN, reading.Names);

        var history = owner.HistoricalData;
        double firstClose = history?.Count > 0 && history[0, SeekOriginHistory.Begin] is HistoryItemBar first ? first.Close : double.NaN;
        double dayOpen = owner.Symbol?.Open ?? double.NaN;
        return (true, LogScale.Start(reading.Start, dayOpen, firstClose), reading.LogBase, reading.Names);
    }

    /// <summary>The chart's scale settings (relativeScaleType, relativeCalcType, logBase), at most every 2 seconds.</summary>
    private static Reading Read(IChart chart)
    {
        var reading = Readings.GetValue(chart, _ => new Reading());
        long now = Environment.TickCount64;
        lock (reading)
        {
            if (reading.Read && now - reading.AtMs < ReadEveryMs)
                return reading;

            reading.Read = true;
            reading.AtMs = now;
            int kind = -1, start = -1;
            double logBase = double.NaN;
            var names = new List<string>();
            void Walk(IEnumerable<SettingItem> items, int depth)
            {
                foreach (var item in items ?? [])
                {
                    switch (item?.Name)
                    {
                        case "relativeScaleType":
                            kind = Number(item.Value);
                            names.Add(Text(item.Value));
                            break;
                        case "relativeCalcType":
                            start = Number(item.Value);
                            names.Add("from " + Text(item.Value));
                            break;
                        case "logBase":
                            logBase = Convert.ToDouble(item.Value, CultureInfo.InvariantCulture);
                            names.Add(FormattableString.Invariant($"base {logBase}"));
                            break;
                    }
                    if (depth < 8 && item?.Value is IEnumerable<SettingItem> inner)
                        Walk(inner, depth + 1);
                }
            }

            try
            {
                if (chart is ICustomizable customizable)
                    Walk(customizable.Settings, 0);
            }
            catch (Exception)
            {
                // Settings that can't be read count as a linear chart, as before.
            }

            reading.Kind = kind;
            reading.Start = start;
            reading.LogBase = logBase;
            reading.Names = string.Join(", ", names);
            return reading;
        }
    }

    private static int Number(object value)
    {
        try
        {
            return Convert.ToInt32(value is SelectItem item ? item.Value : value, CultureInfo.InvariantCulture);
        }
        catch (Exception)
        {
            return -1;
        }
    }

    private static string Text(object value) => value is SelectItem item ? $"{item.Text} ({item.Value})" : value?.ToString();

    /// <summary>The chart's converter with prices in dollars on its log scale; times and bars pass straight through.</summary>
    private sealed class LogConverter(IChartWindowCoordinatesConverter inner, double start, double logBase) : IChartWindowCoordinatesConverter
    {
        public double GetChartY(double price) => inner.GetChartY(LogScale.ToChart(price, start, logBase));

        public double GetPrice(double y) => LogScale.FromChart(inner.GetPrice(y), start, logBase);

        public double GetChartX(DateTime time) => inner.GetChartX(time);

        public DateTime GetTime(double x) => inner.GetTime(x);

        public double GetBarIndex(DateTime time) => inner.GetBarIndex(time);
    }
}
