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
///   K,ms,bids,asks: IBKR's whole book as the plugin passes it on (your request, the same day), each side
///     price:shares:venue;... best first, as the depth ladder gets it: its smart rows and each venue's own quote. At
///     the start of each file and every 5 seconds after.
///   D,ms,side,price,shares,venue: a change to the book since, b or a, as it's passed on: the shares now at that price
///     for that venue (added up where it shows twice), 0 when gone. IBKR's client holds a book 30 ms to let a burst of
///     updates settle before passing it on, so these are its arrival to within that, with no chart repaint in between
/// Off otherwise, and looks for the file at most every 10 seconds. Nothing here needs Quantower.
/// </summary>
internal static class FeedRecorder
{
    public const string TriggerFile = "diag-ladder";
    public const long FileMs = 30 * 60_000;
    private const long CheckEveryMs = 10_000;
    private const long FlushEveryMs = 2_000;
    private const long WholeBookEveryMs = 5_000;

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

        /// <summary>The book as last written, by side, price and venue; null until the first whole book.</summary>
        public Dictionary<(char Side, double Price, string Venue), double> Book;
        public long BookMs;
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

    /// <summary>IBKR's book as the plugin passes it on: the whole book every 5 seconds, and each change in between.</summary>
    public static void Depth(string symbol, IReadOnlyList<IbkrDepthRow> bids, IReadOnlyList<IbkrDepthRow> asks)
    {
        if (!on || string.IsNullOrEmpty(symbol))
            return;

        var now = new Dictionary<(char Side, double Price, string Venue), double>();
        foreach (var (side, rows) in new[] { ('b', bids), ('a', asks) })
        {
            foreach (var row in rows)
            {
                var key = (side, row.Price, Clean(row.Venue));
                now[key] = now.GetValueOrDefault(key) + row.Size;
            }
        }

        long ms = NowMs();
        lock (Gate)
        {
            var r = Take(symbol, ms);
            if (r?.Writer == null)
                return;

            var text = new StringBuilder(256);
            if (r.Book == null || ms - r.BookMs >= WholeBookEveryMs)
            {
                text.Append("K,").Append(ms).Append(',');
                Side(text, bids);
                text.Append(',');
                Side(text, asks);
                text.AppendLine();
                r.BookMs = ms;
            }
            else
            {
                foreach (var (key, shares) in now)
                {
                    if (!r.Book.TryGetValue(key, out double was) || was != shares)
                        Change(text, ms, key, shares);
                }

                foreach (var key in r.Book.Keys)
                {
                    if (!now.ContainsKey(key))
                        Change(text, ms, key, 0);
                }
            }

            r.Book = now;
            if (text.Length > 0)
                Put(symbol, r, text.ToString().TrimEnd('\r', '\n'), ms);
        }

        static void Side(StringBuilder text, IReadOnlyList<IbkrDepthRow> rows)
        {
            for (int i = 0; i < rows.Count; i++)
            {
                if (i > 0)
                    text.Append(';');
                text.Append(N(rows[i].Price)).Append(':').Append(N(rows[i].Size)).Append(':').Append(Clean(rows[i].Venue));
            }
        }

        static void Change(StringBuilder text, long ms, (char Side, double Price, string Venue) key, double shares) =>
            text.Append("D,").Append(ms).Append(',').Append(key.Side).Append(',').Append(N(key.Price)).Append(',').Append(N(shares)).Append(',')
                .Append(key.Venue).AppendLine();
    }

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
            var r = Take(symbol, now);
            if (r?.Writer != null)
                Put(symbol, r, text.ToString(), now);
        }
    }

    /// <summary>In the gate: the stock's recording, a new file each 30 minutes; null while off.</summary>
    private static Recording Take(string symbol, long now)
    {
        if (!on)
            return null;

        if (!Open.TryGetValue(symbol, out var r) || now >= r.UntilMs)
        {
            if (r != null)
                Close(r);
            Open[symbol] = r = Start(symbol, now);
        }

        // One that couldn't be opened or written waits out its 30 minutes rather than trying on every event.
        return r;
    }

    /// <summary>In the gate: writes a line or lines to the recording.</summary>
    private static void Put(string symbol, Recording r, string lines, long now)
    {
        try
        {
            r.Writer.WriteLine(lines);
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

    private static string Clean(string text) =>
        string.IsNullOrEmpty(text) ? "" : text.Replace(',', ' ').Replace(';', ' ').Replace(':', ' ');
}
