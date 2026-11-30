using System.Collections.Concurrent;

namespace ScalpFeedVendor.Feed;

/// <summary>
/// Each quoted symbol's intraday shape over its last 10 sessions (RelativeVolumeMath.Shapes), which the time-of-day
/// RVOL scales by each session's whole-market volume (VolumeAverages.DayVolume). From IBKR's 5-minute bars, which
/// count every venue: tastytrade's intraday candles count only Nasdaq Last Sale's prints, about half the market
/// (IbkrBars). Loaded once an Eastern day per symbol, after any chart's own request (IbkrClient), and kept across
/// reconnects, as the averages are.
/// </summary>
internal sealed class TimeOfDayVolume : IDisposable
{
    /// <summary>The symbol's 5-minute bars over the last few weeks, all hours, or none if IBKR can't supply them now.</summary>
    public delegate Task<IReadOnlyList<BarRow>> Load(string symbol, CancellationToken ct);

    private sealed record Entry(DateTime Day, IReadOnlyList<RelativeVolumeMath.SessionShape> Shapes);

    private static readonly ConcurrentDictionary<string, Entry> Kept = new(StringComparer.Ordinal);

    private readonly Load load;
    private readonly Action<string> arrived;
    private readonly Func<DateTime> utcNow;
    private readonly DailyLoads loads;

    /// <param name="arrived">Called from the background with a symbol whose shape just came in.</param>
    public TimeOfDayVolume(Load load, Action<string> arrived, Func<DateTime> utcNow = null)
    {
        this.load = load;
        this.arrived = arrived;
        this.utcNow = utcNow ?? (() => DateTime.UtcNow);
        this.loads = new DailyLoads("[todrvol]", "intraday volume", this.LoadAsync,
            s => Kept.TryGetValue(s, out var entry) && entry.Day == RelativeVolumeMath.TodayEt(this.utcNow()), this.utcNow);
    }

    /// <summary>The symbol's latest shapes, newest session first, or null with none yet. Yesterday's stand in until today's are loaded.</summary>
    public IReadOnlyList<RelativeVolumeMath.SessionShape> Get(string symbol) => Kept.TryGetValue(symbol, out var entry) ? entry.Shapes : null;

    /// <summary>Asks for today's shapes unless they're here, already asked for, or a try just failed.</summary>
    public void Want(string symbol) => this.loads.Want(symbol);

    /// <summary>For the harness: waits until nothing is queued or being loaded.</summary>
    public Task IdleAsync() => this.loads.IdleAsync();

    public void Dispose() => this.loads.Dispose();

    private async Task<string> LoadAsync(string symbol, CancellationToken ct)
    {
        var today = RelativeVolumeMath.TodayEt(this.utcNow());
        var bars = await this.load(symbol, ct).ConfigureAwait(false);
        if (bars.Count == 0)
            return "no 5-minute bars came back from IBKR";

        var shapes = RelativeVolumeMath.Shapes(bars.Select(b => (b.TimeMs, b.Volume)), today);
        Kept[symbol] = new Entry(today, shapes);
        Log.Info(shapes.Count < RelativeVolumeMath.MinDays
            ? $"[todrvol] {symbol} has {shapes.Count} earlier sessions in IBKR's bars, under {RelativeVolumeMath.MinDays}, so no time-of-day RVOL today"
            : $"[todrvol] {symbol} shape from its last {shapes.Count} sessions, {shapes[^1].Day:MM-dd} to {shapes[0].Day:MM-dd}");
        this.arrived?.Invoke(symbol);
        return null;
    }
}
