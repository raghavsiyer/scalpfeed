using System.Globalization;
using System.Text;

namespace ScalpFeedVendor.Feed;

/// <summary>
/// A diagnostic beside the depth ladder's recordings (your request, 2026-12-01, to see what physically happens in a
/// move): the depth ladder's book runs about 300 ms behind the tape and misses about a sixth of the prints' venues, so
/// on its own it can't say where a print hit. While the file diag-ladder is in .scalpfeed, for each charted stock,
/// every quote, and the combined tape (your choice, the same day): the prints as they went to the chart, from
/// whichever feed the merge took each from, goes to .scalpfeed\ladder-record\SYMBOL-yyyyMMdd-HHmmss.feed.csv, a new
/// file each 30 minutes. ms is UTC milliseconds when recorded, the clock the ladder's recordings use. Lines:
///   N,ms,bid,bid size,ask,ask size: IBKR's quote, the NBBO
///   Q,ms,quote ms,bid,bid size,ask,ask size: tastytrade's quote, Nasdaq's own
///   P,ms,print ms,price,size,venue,feed,NBBO bid,NBBO ask,feed bid,feed ask,place,flags: a print on the combined tape.
///     venue: tastytrade's exchange code or IBKR's venue; feed tt (tastytrade's time and sales), ibkr (IBKR's tape,
///     stamped when it arrived, as IBKR gives whole seconds) or trade (tastytrade's last trade, when its time and
///     sales isn't coming); the NBBO then, and the bid and ask the feed gave with the print; place, where it hit
///     against the quote, as the chart's tape colours it; flags r round lot, x the reopening auction
/// Off otherwise, and looks for the file at most every 10 seconds. Nothing here needs Quantower.
/// </summary>
internal static class FeedRecorder
{
    public const string TriggerFile = "diag-ladder";
    public const long FileMs = 30 * 60_000;
    private const long CheckEveryMs = 10_000;
    private const long FlushEveryMs = 2_000;

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Recording> Open = new(StringComparer.Ordinal);
    private static long checkedAt = long.MinValue / 2;
    private static volatile bool on;

    /// <summary>Where the trigger file is looked for and the recordings go under; the harness points it elsewhere.</summary>
    internal static string Dir { get; set; } = Log.AppDir;

    private sealed class Recording(StreamWriter writer, long untilMs)
    {
        public readonly StreamWriter Writer = writer;
        public readonly long UntilMs = untilMs;
        public long FlushedMs;
    }

    /// <summary>Whether to record: cheap, and true only while the trigger file's there.</summary>
    public static bool On
    {
        get
        {
            long now = Environment.TickCount64;
            if (now - Volatile.Read(ref checkedAt) >= CheckEveryMs)
                Check(now);
            return on;
        }
    }

    /// <summary>Looks for the trigger file now, closing every recording when it's gone.</summary>
    internal static void Check(long tickMs = 0)
    {
        lock (Gate)
        {
            Volatile.Write(ref checkedAt, tickMs == 0 ? Environment.TickCount64 : tickMs);
            bool now = File.Exists(Path.Combine(Dir, TriggerFile));
            on = now;
            if (!now)
                CloseAll();
        }
    }

    public static void NbboQuote(string symbol, double bid, double bidSize, double ask, double askSize) =>
        Write(symbol, w => w.Append("N,").Append(NowMs()).Append(',').Append(N(bid)).Append(',').Append(N(bidSize)).Append(',')
            .Append(N(ask)).Append(',').Append(N(askSize)));

    public static void TastytradeQuote(string symbol, long quoteMs, double bid, double bidSize, double ask, double askSize) =>
        Write(symbol, w => w.Append("Q,").Append(NowMs()).Append(',').Append(quoteMs).Append(',').Append(N(bid)).Append(',')
            .Append(N(bidSize)).Append(',').Append(N(ask)).Append(',').Append(N(askSize)));

    public static void TapePrint(string symbol, long printMs, double price, double size, string venue, string feed, double nbboBid, double nbboAsk,
        double feedBid, double feedAsk, PrintPlace place, bool roundLot, bool reopening) =>
        Write(symbol, w => w.Append("P,").Append(NowMs()).Append(',').Append(printMs).Append(',').Append(N(price)).Append(',')
            .Append(N(size)).Append(',').Append(Clean(venue)).Append(',').Append(feed).Append(',').Append(N(nbboBid)).Append(',')
            .Append(N(nbboAsk)).Append(',').Append(N(feedBid)).Append(',').Append(N(feedAsk)).Append(',').Append(place).Append(',')
            .Append(roundLot ? "r" : "").Append(reopening ? "x" : ""));

    /// <summary>Writes out whatever's waiting, for the harness and on shutdown.</summary>
    public static void Flush()
    {
        lock (Gate)
        {
            foreach (var r in Open.Values)
                TryFlush(r);
        }
    }

    private static void Write(string symbol, Action<StringBuilder> line)
    {
        if (!on || string.IsNullOrEmpty(symbol))
            return;

        var text = new StringBuilder(96);
        line(text);
        long now = NowMs();
        lock (Gate)
        {
            if (!on)
                return;

            if (!Open.TryGetValue(symbol, out var r) || now >= r.UntilMs)
            {
                if (r != null)
                    Close(r);
                Open[symbol] = r = Start(symbol, now);
            }

            // One that couldn't be opened or written waits out its 30 minutes rather than trying on every event.
            if (r.Writer == null)
                return;

            try
            {
                r.Writer.WriteLine(text.ToString());
                if (now - r.FlushedMs >= FlushEveryMs)
                {
                    r.Writer.Flush();
                    r.FlushedMs = now;
                }
            }
            catch (IOException)
            {
                // A full disk or the like: this stock's recording stops for now; the feed doesn't.
                Close(r);
                Open[symbol] = new Recording(null, r.UntilMs);
            }
        }
    }

    private static Recording Start(string symbol, long nowMs)
    {
        try
        {
            string folder = Path.Combine(Dir, "ladder-record");
            Directory.CreateDirectory(folder);
            string safe = string.Concat(symbol.Select(c => char.IsLetterOrDigit(c) ? c : '_'));
            var writer = new StreamWriter(Path.Combine(folder, $"{safe}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.feed.csv"));
            return new Recording(writer, nowMs + FileMs) { FlushedMs = nowMs };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new Recording(null, nowMs + FileMs);
        }
    }

    private static void CloseAll()
    {
        foreach (var r in Open.Values)
            Close(r);

        Open.Clear();
    }

    private static void Close(Recording r)
    {
        TryFlush(r);
        try
        {
            r.Writer?.Dispose();
        }
        catch (IOException)
        {
        }
    }

    private static void TryFlush(Recording r)
    {
        try
        {
            r?.Writer?.Flush();
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static string N(double value) => double.IsFinite(value) ? value.ToString("0.######", CultureInfo.InvariantCulture) : "";

    private static string Clean(string text) => string.IsNullOrEmpty(text) ? "" : text.Replace(',', ' ');
}
