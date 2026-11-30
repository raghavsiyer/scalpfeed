using System.Collections.Concurrent;

namespace ScalpFeedVendor.Feed;

/// <summary>
/// Each quoted symbol's average daily volume over the 50 sessions before today, which RVOL divides by, and each of
/// those sessions' volume, which the time-of-day RVOL scales by. It comes from the daily bars, which carry
/// whole-market volume and are split-adjusted: loaded once an Eastern day per symbol, in the background, one request
/// at a time (DailyLoads). The averages outlive the connection object, because Quantower makes a new one at every reconnect.
/// </summary>
internal sealed class VolumeAverages : IDisposable
{
    /// <summary>The bars of this candle symbol between two times, as HistoryClient loads them.</summary>
    public delegate Task<IReadOnlyList<BarRow>> Load(string candleSymbol, DateTime fromUtc, DateTime toUtc, CancellationToken ct);

    private sealed record Entry(DateTime Day, double Volume, IReadOnlyDictionary<DateTime, double> Sessions);

    // 50 sessions are about 72 calendar days; the rest covers holidays.
    private const int DaysBack = 100;

    private static readonly ConcurrentDictionary<string, Entry> Kept = new(StringComparer.Ordinal);

    private readonly Load load;
    private readonly Action<string> arrived;
    private readonly Func<DateTime> utcNow;
    private readonly DailyLoads loads;

    /// <param name="arrived">Called from the background with a symbol whose average just came in.</param>
    public VolumeAverages(Load load, Action<string> arrived, Func<DateTime> utcNow = null)
    {
        this.load = load;
        this.arrived = arrived;
        this.utcNow = utcNow ?? (() => DateTime.UtcNow);
        this.loads = new DailyLoads("[rvol]", "average volume", this.LoadAsync,
            s => Kept.TryGetValue(s, out var entry) && entry.Day == RelativeVolumeMath.TodayEt(this.utcNow()), this.utcNow);
    }

    /// <summary>
    /// The symbol's latest average, or NaN with none yet or under 5 earlier sessions. Yesterday's stands in
    /// until today's is loaded: the two share 49 of their 50 sessions.
    /// </summary>
    public double Get(string symbol) => Kept.TryGetValue(symbol, out var entry) ? entry.Volume : double.NaN;

    /// <summary>One earlier session's whole-market volume, by its date, or NaN if it isn't among the loaded ones.</summary>
    public double DayVolume(string symbol, DateTime day) =>
        Kept.TryGetValue(symbol, out var entry) && entry.Sessions.TryGetValue(day.Date, out double volume) ? volume : double.NaN;

    /// <summary>Asks for today's average unless it's here, already asked for, or a try just failed.</summary>
    public void Want(string symbol) => this.loads.Want(symbol);

    /// <summary>For the harness: waits until nothing is queued or being loaded.</summary>
    public Task IdleAsync() => this.loads.IdleAsync();

    public void Dispose() => this.loads.Dispose();

    private async Task<string> LoadAsync(string symbol, CancellationToken ct)
    {
        var now = this.utcNow();
        var today = RelativeVolumeMath.TodayEt(now);
        var bars = await this.load(symbol + "{=1d}", now.AddDays(-DaysBack), now, ct).ConfigureAwait(false);

        // Even a stock listed today has today's bar, so nothing at all means the request failed.
        if (bars.Count == 0)
            return "no daily bars came back";

        var sessions = bars.Select(b => (DateTimeOffset.FromUnixTimeMilliseconds(b.TimeMs).UtcDateTime, b.Volume)).ToList();
        double average = RelativeVolumeMath.Average(sessions, today);
        int earlier = Math.Min(sessions.Count(s => s.Item1.Date < today), RelativeVolumeMath.Days);
        var byDay = new Dictionary<DateTime, double>();
        foreach (var (day, volume) in sessions)
        {
            if (day.Date < today && double.IsFinite(volume))
                byDay[day.Date] = volume;
        }

        Kept[symbol] = new Entry(today, average, byDay);
        Log.Info(double.IsNaN(average)
            ? $"[rvol] {symbol} has {earlier} earlier sessions, under {RelativeVolumeMath.MinDays}, so no RVOL today"
            : $"[rvol] {symbol} averaged {FloatFacts.Shares(average)} a day over its last {earlier} sessions");
        this.arrived?.Invoke(symbol);
        return null;
    }
}
