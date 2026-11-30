namespace ScalpFeedVendor.Feed;

/// <summary>
/// RVOL's arithmetic, apart from Quantower so the harness can test it: today's volume over the average daily
/// volume of the 50 sessions before today (your definition, 2026-11-15). The daily bars carry whole-market
/// volume, split-adjusted (FGL's days before its 1:100 reverse split read a hundredth, with fractions), and are
/// stamped with their session date at 00:00 UTC.
/// </summary>
internal static class RelativeVolumeMath
{
    public const int Days = 50;

    /// <summary>Fewer sessions than this (a new listing) and there's no average worth dividing by.</summary>
    public const int MinDays = 5;

    private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");

    public static DateTime TodayEt(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(utc, Eastern).Date;

    /// <summary>The average volume of the last 50 sessions before today, or NaN with fewer than 5.</summary>
    public static double Average(IEnumerable<(DateTime Day, double Volume)> sessions, DateTime today)
    {
        var before = sessions.Where(s => s.Day.Date < today && double.IsFinite(s.Volume))
            .OrderByDescending(s => s.Day)
            .Take(Days)
            .ToList();
        return before.Count >= MinDays ? before.Average(s => s.Volume) : double.NaN;
    }

    public static double Ratio(double todayVolume, double average) =>
        average > 0 && todayVolume >= 0 ? todayVolume / average : double.NaN;

    /// <summary>The sessions behind the time-of-day RVOL: momo-algo's 10 (RVOL_AT_TIME_PERIODS), so the two agree.</summary>
    public const int TimeOfDayDays = 10;

    /// <summary>
    /// The time-of-day RVOL stays blank until the earlier sessions had traded this share of their whole day by now. At
    /// 4:05 they've often traded next to nothing, and a ratio against that runs into the thousands.
    /// </summary>
    public const double TimeOfDayFloor = 0.01;

    /// <summary>Minutes per intraday bar behind a session's shape.</summary>
    public const int ShapeStep = 5;

    private const int ShapePoints = 24 * 60 / ShapeStep + 1;

    /// <summary>One earlier session: the share of its intraday volume traded by each 5 minutes of the Eastern day, Share[k] by minute 5k.</summary>
    internal sealed record SessionShape(DateTime Day, double[] Share);

    /// <summary>
    /// The last 10 sessions before today in these intraday bars (5-minute, as start time in Unix milliseconds and
    /// volume), each as the share of its volume traded by each 5 minutes, newest first. A bar counts in proportion as
    /// its 5 minutes go by. Plain pairs, as the indicators share this file without the history client's bar type.
    /// </summary>
    public static IReadOnlyList<SessionShape> Shapes(IEnumerable<(long TimeMs, double Volume)> bars, DateTime today)
    {
        var days = bars.Where(b => double.IsFinite(b.Volume) && b.Volume > 0)
            .Select(b => (Et: TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeMilliseconds(b.TimeMs).UtcDateTime, Eastern), b.Volume))
            .Where(b => b.Et.Date < today)
            .GroupBy(b => b.Et.Date)
            .OrderByDescending(g => g.Key)
            .Take(TimeOfDayDays);

        var shapes = new List<SessionShape>();
        foreach (var day in days)
        {
            double total = day.Sum(b => b.Volume);
            var share = new double[ShapePoints];
            foreach (var (et, volume) in day)
            {
                double start = et.TimeOfDay.TotalMinutes;
                for (int k = 0; k < ShapePoints; k++)
                    share[k] += volume / total * Math.Clamp((k * ShapeStep - start) / ShapeStep, 0, 1);
            }

            shapes.Add(new SessionShape(day.Key, share));
        }

        return shapes;
    }

    /// <summary>
    /// Time-of-day RVOL: today's volume over what the earlier sessions had traded by this time of day, on average.
    /// Each session's shape is scaled to that day's whole-market volume (dayVolume, the daily bars RVOL uses), which
    /// today's volume is counted in too, as IBKR's intraday bars aren't: they leave out odd lots. Between two 5-minute
    /// points it's in proportion. A weekend counts as after the close. NaN with fewer than 5 sessions having both,
    /// before the floor (TimeOfDayFloor), or with no volume today.
    /// </summary>
    public static double TimeOfDayRatio(double todayVolume, IReadOnlyList<SessionShape> shapes, Func<DateTime, double> dayVolume, DateTime nowUtc)
    {
        if (shapes == null || !(todayVolume >= 0))
            return double.NaN;

        var et = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, Eastern);
        double minutes = et.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? 24 * 60 : et.TimeOfDay.TotalMinutes;
        int k = Math.Min((int)(minutes / ShapeStep), ShapePoints - 2);
        double within = minutes / ShapeStep - k;

        double expected = 0, whole = 0;
        int sessions = 0;
        foreach (var shape in shapes)
        {
            double volume = dayVolume(shape.Day);
            if (!(volume > 0))
                continue;

            expected += volume * (shape.Share[k] + (shape.Share[k + 1] - shape.Share[k]) * within);
            whole += volume;
            sessions++;
        }

        if (sessions < MinDays || !(expected > 0) || expected < whole * TimeOfDayFloor)
            return double.NaN;

        return todayVolume / (expected / sessions);
    }
}
