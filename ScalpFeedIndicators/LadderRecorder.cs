namespace ScalpFeedIndicators;

/// <summary>
/// A diagnostic for the depth ladder (your request, 2026-11-30, to check walls against what happens at them): while the
/// file diag-ladder is in .scalpfeed, each stock's book as the ladder reads it and the chart's prints go to
/// .scalpfeed\ladder-record\SYMBOL-yyyyMMdd-HHmmss.csv, for 30 minutes from the stock's first paint, one chart per stock.
/// Lines: "B,ms,pace,5-min pace,last-minute pace,tape scale,bids,asks" with each side as price:shares;... best first,
/// at most 15, written when the book changes; and "T,ms,exchange ms,price,size,aggressor,ABOVE/BELOW". ms is UTC
/// milliseconds when seen. Off otherwise, and looks for the file at most every 10 seconds.
/// </summary>
internal static class LadderRecorder
{
    public const string TriggerFile = "diag-ladder";
    private const long RecordMs = 30 * 60_000;
    private const long CheckEveryMs = 10_000;
    private static readonly string AppDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".scalpfeed");
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Recording> Open = new();
    // Null to look at once: long.MinValue would overflow "now minus it" to a negative number and never look.
    private static long? checkedMs;
    private static bool on;

    private sealed class Recording(StreamWriter writer, object owner, long untilMs)
    {
        public StreamWriter Writer = writer;
        public readonly object Owner = owner;
        public readonly long UntilMs = untilMs;
        public string LastBook;
    }

    /// <param name="book">The line's fields after the time, made only while recording.</param>
    public static void Book(string symbol, object owner, long nowMs, Func<string> book)
    {
        lock (Gate)
        {
            var r = Take(symbol, owner, nowMs);
            if (r == null)
                return;
            string line = book();
            if (line == r.LastBook)
                return;
            r.LastBook = line;
            r.Writer.WriteLine($"B,{nowMs},{line}");
        }
    }

    /// <param name="print">The line's fields after the time, made only while recording.</param>
    public static void Print(string symbol, object owner, long nowMs, Func<string> print)
    {
        lock (Gate)
        {
            var r = Take(symbol, owner, nowMs);
            r?.Writer.WriteLine($"T,{nowMs},{print()}");
        }
    }

    public static void Flush()
    {
        lock (Gate)
        {
            foreach (var r in Open.Values)
            {
                try
                {
                    r.Writer?.Flush();
                }
                catch (IOException)
                {
                    // A full disk or the like: the recording stops, the ladder doesn't.
                    r.Writer = null;
                }
            }
        }
    }

    /// <summary>In the gate: the stock's recording if it's this chart's and still running, starting one if the file's there.</summary>
    private static Recording Take(string symbol, object owner, long nowMs)
    {
        if (checkedMs is not long at || nowMs - at >= CheckEveryMs)
        {
            checkedMs = nowMs;
            on = File.Exists(Path.Combine(AppDir, TriggerFile));
        }

        if (!Open.TryGetValue(symbol, out var r))
        {
            if (!on || string.IsNullOrEmpty(symbol))
                return null;

            try
            {
                string dir = Path.Combine(AppDir, "ladder-record");
                Directory.CreateDirectory(dir);
                string safe = string.Concat(symbol.Select(c => char.IsLetterOrDigit(c) ? c : '_'));
                var writer = new StreamWriter(Path.Combine(dir, $"{safe}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.csv"));
                Open[symbol] = r = new Recording(writer, owner, nowMs + RecordMs);
            }
            catch (Exception)
            {
                Open[symbol] = new Recording(null, owner, nowMs);
                return null;
            }
        }

        if (r.Owner != owner || r.Writer == null)
            return null;
        if (!on || nowMs > r.UntilMs)
        {
            r.Writer.Dispose();
            r.Writer = null;
            return null;
        }

        return r;
    }
}
