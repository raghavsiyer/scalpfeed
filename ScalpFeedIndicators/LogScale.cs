namespace ScalpFeedIndicators;

/// <summary>
/// Quantower's log price scale, in numbers (2026-12-02). On it the chart doesn't work in dollars: its coordinates, and
/// its own tags for an indicator's lines, are the log of the price over a start price, in the scale's log base (2 on
/// your charts). So everything drawn at a price (depth ladder, LULD bands, tape dots, VPOC, MACD-V marks) has its price
/// turned into that number first (ChartScale). Measured that day: the 15m chart's tags -4.14, -4.40 and
/// -3.67 are log2(line / 40.17) for lines at 2.2753, 1.8976 and 3.161, 40.17 being its first bar's close ("Begin of the
/// data"), and the 1m and 10s charts' come out over 3.80, the stock's open that day ("Begin of the day"). Nothing here
/// needs Quantower.
/// </summary>
internal static class LogScale
{
    /// <summary>The scale type that's logarithmic, as the chart's setting (relativeScaleType) holds it.</summary>
    public const int Logarithmic = 2;

    /// <summary>The start prices, as the chart's setting (relativeCalcType) holds them.</summary>
    public const int FromDataStart = 1;
    public const int FromDayStart = 2;

    /// <summary>Where the log scale puts a price: its log, in the scale's base, of the price over the start price.</summary>
    public static double ToChart(double price, double start, double logBase) =>
        price > 0 && start > 0 && logBase > 0 && logBase != 1 && double.IsFinite(price) && double.IsFinite(start)
            ? Math.Log(price / start) / Math.Log(logBase)
            : double.NaN;

    /// <summary>The price at a number on the log scale: the start price times the base to that power.</summary>
    public static double FromChart(double value, double start, double logBase) =>
        start > 0 && logBase > 0 && logBase != 1 && double.IsFinite(value) && double.IsFinite(start)
            ? start * Math.Pow(logBase, value)
            : double.NaN;

    /// <summary>
    /// The start price for the chart's setting: the stock's open for the day, or the close of the first bar loaded. NaN
    /// for a setting not worked out here, or with no price to go by, so nothing is drawn at a wrong height.
    /// </summary>
    public static double Start(int startSetting, double dayOpen, double firstClose)
    {
        double start = startSetting switch
        {
            FromDayStart => dayOpen,
            FromDataStart => firstClose,
            _ => double.NaN,
        };
        return start > 0 && double.IsFinite(start) ? start : double.NaN;
    }
}
