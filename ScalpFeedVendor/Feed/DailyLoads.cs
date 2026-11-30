using System.Collections.Concurrent;

namespace ScalpFeedVendor.Feed;

/// <summary>
/// The background work behind a figure loaded once an Eastern day per symbol (VolumeAverages, TimeOfDayVolume): one
/// load at a time, so a chart's history never waits behind more than one, and a symbol asked for only while today's
/// isn't in, isn't already queued, and no retry is pending. A failed load is tried again after a minute, then every 10.
/// </summary>
internal sealed class DailyLoads : IDisposable
{
    /// <summary>Loads one symbol's figure: null when it's in, or why it isn't.</summary>
    public delegate Task<string> LoadOne(string symbol, CancellationToken ct);

    // A failed load can hold the history socket for seconds, so only the first retry comes quickly.
    private static readonly TimeSpan FirstRetry = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LaterRetries = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, (DateTime AtUtc, int Failures)> retry = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> queued = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> queue = new();
    private readonly CancellationTokenSource stop = new();
    private readonly string tag;
    private readonly string what;
    private readonly LoadOne load;
    private readonly Func<string, bool> haveToday;
    private readonly Func<DateTime> utcNow;
    private int working;

    /// <param name="tag">The log's tag and the figure's name, as in "[rvol] AAPL average volume not loaded".</param>
    /// <param name="haveToday">Whether today's figure for a symbol is already in.</param>
    public DailyLoads(string tag, string what, LoadOne load, Func<string, bool> haveToday, Func<DateTime> utcNow)
    {
        this.tag = tag;
        this.what = what;
        this.load = load;
        this.haveToday = haveToday;
        this.utcNow = utcNow;
    }

    /// <summary>Asks for today's figure unless it's here, already asked for, or a try just failed.</summary>
    public void Want(string symbol)
    {
        if (string.IsNullOrEmpty(symbol) || this.haveToday(symbol))
            return;
        if (this.retry.TryGetValue(symbol, out var failed) && this.utcNow() < failed.AtUtc)
            return;
        if (!this.queued.TryAdd(symbol, 0))
            return;

        this.queue.Enqueue(symbol);
        if (Interlocked.CompareExchange(ref this.working, 1, 0) == 0)
            _ = Task.Run(this.WorkAsync);
    }

    /// <summary>For the harness: waits until nothing is queued or being loaded.</summary>
    public async Task IdleAsync()
    {
        while (Volatile.Read(ref this.working) != 0 || !this.queue.IsEmpty)
            await Task.Delay(10).ConfigureAwait(false);
    }

    public void Dispose() => this.stop.Cancel();

    private async Task WorkAsync()
    {
        while (true)
        {
            while (!this.stop.IsCancellationRequested && this.queue.TryDequeue(out var symbol))
            {
                try
                {
                    string why = await this.load(symbol, this.stop.Token).ConfigureAwait(false);
                    if (why == null)
                        this.retry.TryRemove(symbol, out _);
                    else
                        this.Failed(symbol, why);
                }
                catch (Exception ex)
                {
                    if (this.stop.IsCancellationRequested)
                        break;
                    this.Failed(symbol, ex.GetBaseException().Message);
                }
                finally
                {
                    this.queued.TryRemove(symbol, out _);
                }
            }

            Volatile.Write(ref this.working, 0);

            // Something queued after the loop looked, but before it let go, would otherwise wait for the next Want.
            if (this.stop.IsCancellationRequested || this.queue.IsEmpty || Interlocked.CompareExchange(ref this.working, 1, 0) != 0)
                return;
        }
    }

    private void Failed(string symbol, string why)
    {
        int failures = this.retry.TryGetValue(symbol, out var before) ? before.Failures + 1 : 1;
        var wait = failures == 1 ? FirstRetry : LaterRetries;
        this.retry[symbol] = (this.utcNow() + wait, failures);
        Log.Info($"{this.tag} {symbol} {this.what} not loaded, trying again in {wait.TotalMinutes:0} min: {why}");
    }
}
