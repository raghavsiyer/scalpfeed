namespace ScalpFeedVendor.Feed;

/// <summary>
/// Trades a minute for a Watchlist row (your request, 2026-11-29): the prints on tastytrade's own tape in the last 60
/// seconds, counted as they arrive, for every row whether charted or not. That tape is Nasdaq and the FINRA TRF, about
/// 60% of the market, and the vendor counts only its round lots (validTick), as a chart's candles do, so odd-lot bursts
/// don't swamp it. It was IBKR's trade count at first, but IBKR sends that only about every 30 seconds, so rows stood
/// still between steps (2026-11-30, your choice to switch). In the first minute after a row's tape is turned on, the
/// prints so far scaled to a minute, once that's 15 seconds; blank before. Times are Environment.TickCount64, which
/// doesn't jump when Quantower corrects its clock. Locks for itself: tastytrade's thread writes it, and the row's
/// pushes and the housekeeping read it.
/// </summary>
internal sealed class TradeRate
{
    public const long WindowMs = 60_000;
    public const long ShortestMs = 15_000;

    private readonly object gate = new();
    private readonly Queue<long> prints = new();
    private long sinceMs = -1;

    /// <summary>The row's tape was turned on at nowMs. Already on, nothing changes.</summary>
    public void Start(long nowMs)
    {
        lock (this.gate)
        {
            if (this.sinceMs >= 0)
                return;
            this.sinceMs = nowMs;
            this.prints.Clear();
        }
    }

    /// <summary>The row's tape was turned off: blank until it's on again.</summary>
    public void Stop()
    {
        lock (this.gate)
        {
            this.sinceMs = -1;
            this.prints.Clear();
        }
    }

    /// <summary>A print to count, arriving at nowMs. Ignored while the tape is off.</summary>
    public void OnPrint(long nowMs)
    {
        lock (this.gate)
        {
            if (this.sinceMs < 0)
                return;
            this.prints.Enqueue(nowMs);
            this.Prune(nowMs);
        }
    }

    /// <summary>Prints in the last minute, or -1 when there's nothing to say yet (DayBar.Ticks' own blank).</summary>
    public long PerMinute(long nowMs)
    {
        lock (this.gate)
        {
            if (this.sinceMs < 0)
                return -1;

            this.Prune(nowMs);
            long span = nowMs - this.sinceMs;
            if (span >= WindowMs)
                return this.prints.Count;
            if (span < ShortestMs)
                return -1;
            return (long)Math.Round(this.prints.Count * (double)WindowMs / span);
        }
    }

    private void Prune(long nowMs)
    {
        long cutoff = nowMs - WindowMs;
        while (this.prints.Count > 0 && this.prints.Peek() <= cutoff)
            this.prints.Dequeue();
    }
}
