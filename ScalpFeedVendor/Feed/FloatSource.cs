using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ScalpFeedVendor.Feed;

/// <summary>
/// Each stock's float, from stockanalysis.com's stock screener through Firecrawl (your choice, 2026-11-16), kept in
/// float-cache.json for the Float column; tastytrade has no float, and its share counts are stale. Firecrawl's free plan
/// has 1,000 credits a month, and a screener call costs 5, for up to 500 stocks. So (your choice, 2026-11-30):
/// - Every US-listed stock's float comes once every 30 days, the whole screener page by page (5,576 stocks in 12 pages,
///   60 credits, that day). 159 of the 166 floats fetched one by one from 2026-11-19 to 11-30 were first looks.
/// - A float kept stays good until the stock has a reverse split (split-cache.json) or files an offering (424B4 or
///   424B5, offerings-cache.json) dated after the day it was fetched, or it's 45 days old, for share issues with no 424B
///   (notes converted, resales). The site can be days behind a filing, so for 5 trading days after one a stock quoted
///   is asked about again once a day, until its float or share count moves from what was kept before.
/// - A stock quoted whose float isn't kept, or is due again, goes in one call with the others quoted within 30 seconds.
///   One the screener doesn't list (an ETF such as SPY, a unit, a warrant) is asked about again a week later (your
///   choice, 2026-12-01; daily retries of those were half the batches left); one it lists without a float, the next day.
/// - One whose float and share count look like the ordinary shares behind ADSs (FloatFacts.MaybeOrdinaryShares, SVRE)
///   is left out of the list, and when quoted has its statistics page fetched too, 5 credits, for the short interest
///   that counts the ADSs (FloatFacts.AdsScale).
/// The key is yours, in firecrawl.json, and stays out of the log. momo-algo looks floats up the same way and shares the
/// file (2026-11-18, its market_data/firecrawl_float.py), so the cache is read again when the file changes, and each
/// write merges with what's on disk, newest per symbol, rather than dropping the bot's. When the list was last fetched,
/// and the stocks being watched after a filing, are in float-list.json beside it.
/// A stock quoted while there's no key, or while fetches are paused (rate limited, out of credits), or whose call failed,
/// keeps waiting and goes in a later batch without being quoted again: a stock is only asked for when it's quoted, so on
/// 2026-11-19 SEAT, quoted before the key was in, never got its float.
/// </summary>
internal sealed class FloatSource : IDisposable
{
    public static string KeyPath => Path.Combine(Log.AppDir, "firecrawl.json");

    public const string Endpoint = "https://api.firecrawl.dev/v2/scrape";

    public const string StateFileName = "float-list.json";

    /// <summary>The most stocks in one screener call: its most rows a page.</summary>
    public const int BatchSize = 500;

    /// <summary>How many trading days after a split or offering a stock is asked about again, once a day.</summary>
    public const int RecheckTradingDays = 5;

    /// <summary>A list longer than this many rows is something wrong: the US market had 5,576 stocks in 2026.</summary>
    public const int MostListRows = 20_000;

    /// <summary>How long the first stock quoted waits for others to go in the same call.</summary>
    public static readonly TimeSpan BatchAfter = TimeSpan.FromSeconds(30);

    /// <summary>How long the stocks of a failed call, or the rest of a list cut short, wait before they're asked for again.</summary>
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(10);

    /// <summary>How often the whole list comes.</summary>
    public static readonly TimeSpan ListEvery = TimeSpan.FromDays(30);

    /// <summary>How old a float can get without a split or offering before it's fetched again.</summary>
    public static readonly TimeSpan MostAge = TimeSpan.FromDays(45);

    /// <summary>How long before a stock the site doesn't list is asked about again; the monthly list brings it sooner if it's added.</summary>
    public static readonly TimeSpan AskUnlistedAgainAfter = TimeSpan.FromDays(7);

    private static readonly TimeSpan TickEvery = TimeSpan.FromSeconds(5);

    private static readonly string[] Columns = ["float", "sharesOut", "averageVolume"];

    // A ticker as the site writes it (BRK.B). Anything else is taken as not on the site without asking, so it can't
    // spoil the call for the rest of its batch.
    private static readonly Regex PlainTicker = new(@"^[A-Za-z0-9]{1,10}([.-][A-Za-z0-9]{1,5})?$", RegexOptions.CultureInvariant);

    /// <summary>The HTTP status and body of one POST of this JSON with this key.</summary>
    public delegate Task<(int Status, string Body)> Send(string key, string json, CancellationToken ct);

    // By the symbol quoted for a stock fetched on its own (BRK/B), by the site's for one from the list (BRK.B).
    private readonly ConcurrentDictionary<string, FloatFacts> cache;

    // Each stock waiting, with when it's due: 30 seconds after it was first quoted, or 10 minutes after its call failed.
    // A batch goes when the first is due, and takes every stock waiting then.
    private readonly ConcurrentDictionary<string, DateTime> pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> wanted = new(StringComparer.OrdinalIgnoreCase);

    // By the site's symbol: the stocks asked about since a split or offering, with their float and share count before.
    private readonly ConcurrentDictionary<string, Watch> watches = new(StringComparer.OrdinalIgnoreCase);
    private readonly WatchedFile<ReverseSplits> splits;
    private readonly WatchedFile<Offerings> offerings;
    private readonly Timer timer;
    private readonly CancellationTokenSource stop = new();
    private readonly HttpClient http;
    private readonly Send send;
    private readonly Func<string> readKey;
    private readonly Func<DateTime> utcNow;
    private readonly string cachePath;
    private readonly string statePath;
    private readonly Action<string> arrived;
    private readonly object fileGate = new();
    private DateTime pausedUntilUtc;
    private DateTime listRetryAtUtc;
    private bool keyMissingLogged;
    private int working;
    private DateTime fileTimeUtc;
    private long listFetchedMs;

    // A list under way: when it started, which every row of it is stamped with, and the row it's got to.
    private long listStartedMs;
    private int listOffset;

    // Null to look at the file next time, whenever that is. It was long.MinValue until 2026-11-24, and now minus that
    // overflows to a negative number, so what the bot wrote went unseen until the first fetch here.
    private long? fileCheckedMs;

    /// <param name="arrived">Called from the background with a symbol quoted whose facts just came in.</param>
    /// <param name="cachePath">float-cache.json; the split, offering and list files are looked for beside it.</param>
    /// <param name="tickEvery">The harness passes Timeout.InfiniteTimeSpan and calls TickAsync itself.</param>
    public FloatSource(Action<string> arrived, string cachePath = null, Send send = null, Func<string> readKey = null, Func<DateTime> utcNow = null, TimeSpan? tickEvery = null)
    {
        this.arrived = arrived;
        this.cachePath = cachePath ?? FloatFacts.CachePath;
        string dir = Path.GetDirectoryName(Path.GetFullPath(this.cachePath))!;
        this.statePath = Path.Combine(dir, StateFileName);
        this.splits = new WatchedFile<ReverseSplits>(Path.Combine(dir, ReverseSplits.FileName), ReverseSplits.Read);
        this.offerings = new WatchedFile<Offerings>(Path.Combine(dir, Offerings.FileName), Offerings.Read);
        this.cache = new(FloatFacts.ReadCache(this.cachePath), StringComparer.OrdinalIgnoreCase);
        this.fileTimeUtc = File.Exists(this.cachePath) ? File.GetLastWriteTimeUtc(this.cachePath) : default;
        this.utcNow = utcNow ?? (() => DateTime.UtcNow);
        this.readKey = readKey ?? ReadKeyFile;
        if (send == null)
        {
            this.http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            send = this.PostAsync;
        }

        this.send = send;
        this.ReadState();
        var every = tickEvery ?? TickEvery;
        this.timer = new Timer(_ => _ = this.TickAsync(), null, every, every);
    }

    /// <summary>The facts kept for the symbol, however old, or null.</summary>
    public FloatFacts Get(string symbol)
    {
        if (string.IsNullOrEmpty(symbol))
            return null;

        this.Reload(force: false);
        return this.Kept(symbol);
    }

    /// <summary>The newer of what's kept under the symbol quoted and under the site's name for it.</summary>
    private FloatFacts Kept(string symbol)
    {
        var mine = this.cache.GetValueOrDefault(symbol);
        string site = FloatFacts.SiteSymbol(symbol);
        if (site.Equals(symbol, StringComparison.OrdinalIgnoreCase))
            return mine;

        var listed = this.cache.GetValueOrDefault(site);
        return mine == null || (listed != null && listed.FetchedMs > mine.FetchedMs) ? listed : mine;
    }

    /// <summary>
    /// Takes in what another process (momo-algo) wrote to the file since it was last read: entries newer than ours.
    /// Looks at the file's time no more than every 2 seconds unless forced.
    /// </summary>
    private void Reload(bool force)
    {
        lock (this.fileGate)
        {
            long nowMs = Environment.TickCount64;
            if (!force && this.fileCheckedMs is long at && nowMs - at < 2000)
                return;

            this.fileCheckedMs = nowMs;
            var time = File.Exists(this.cachePath) ? File.GetLastWriteTimeUtc(this.cachePath) : default;
            if (time == this.fileTimeUtc)
                return;

            this.fileTimeUtc = time;
            foreach (var (symbol, facts) in FloatFacts.ReadCache(this.cachePath))
            {
                if (!this.cache.TryGetValue(symbol, out var ours) || facts.FetchedMs > ours.FetchedMs)
                    this.cache[symbol] = facts;
            }
        }
    }

    /// <summary>Puts the stock in the next batch if its facts aren't kept or are due again (Due).</summary>
    public void Want(string symbol)
    {
        if (string.IsNullOrEmpty(symbol))
            return;

        this.wanted.TryAdd(symbol, 0);
        var now = this.utcNow();
        this.Reload(force: false);
        if (this.Due(symbol, now))
            this.pending.TryAdd(symbol, now + BatchAfter);
    }

    /// <summary>
    /// Whether kept facts are due to be fetched again: none kept; not on the site, a week ago; on it without a float, and
    /// not asked about today; 45 days old; a split or offering (the last, by Eastern day, not one still to come) after the
    /// day they were fetched; or one in the last 5 trading days whose effect hasn't been seen on the site, when they
    /// weren't fetched today.
    /// </summary>
    /// <param name="seen">Whether a fetch since that split or offering moved the float or share count.</param>
    public static bool Due(FloatFacts kept, DateTime? lastEvent, bool seen, DateTime utc)
    {
        if (kept == null)
            return true;

        string today = FloatFacts.DayOf(utc);
        if (!kept.Known && double.IsNaN(kept.SharesOut))
            return utc - DateTimeOffset.FromUnixTimeMilliseconds(kept.FetchedMs).UtcDateTime >= AskUnlistedAgainAfter;
        if (!kept.Known)
            return kept.Day != today;

        var fetchedUtc = DateTimeOffset.FromUnixTimeMilliseconds(kept.FetchedMs).UtcDateTime;
        if (utc - fetchedUtc >= MostAge)
            return true;
        if (lastEvent is not DateTime e)
            return false;

        var fetchedDay = Day(FloatFacts.DayOf(fetchedUtc));
        var todayDay = Day(today);
        if (e.Date > fetchedDay)
            return true;

        return !seen && fetchedDay < todayDay && TradingDaysAfter(e, todayDay) <= RecheckTradingDays;
    }

    /// <summary>Weekdays after the first day up to the second, counted no further than one past RecheckTradingDays.</summary>
    public static int TradingDaysAfter(DateTime from, DateTime to)
    {
        int n = 0;
        for (var d = from.Date.AddDays(1); d <= to.Date && n <= RecheckTradingDays; d = d.AddDays(1))
        {
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                n++;
        }

        return n;
    }

    private bool Due(string symbol, DateTime now)
    {
        var kept = this.Kept(symbol);
        var last = kept is { Known: true } ? this.LastEvent(symbol, Day(FloatFacts.DayOf(now))) : null;
        bool seen = last is DateTime e && this.watches.TryGetValue(FloatFacts.SiteSymbol(symbol), out var watch) && watch.Event == e && watch.Done;
        return Due(kept, last, seen, now);
    }

    /// <summary>The day of the stock's last reverse split or offering filing up to this day, or null.</summary>
    private DateTime? LastEvent(string symbol, DateTime today)
    {
        DateTime? last = null;
        foreach (var day in this.splits.Value.Of(symbol).Select(s => s.Day.Date).Concat(this.offerings.Value.Of(symbol).Select(d => d.Date)))
        {
            if (day <= today && (last == null || day > last))
                last = day;
        }

        return last;
    }

    /// <summary>
    /// The whole list when it's 30 days old (or carrying on with one cut short), else the batch once its first stock is
    /// due, with every stock then waiting, the earliest due first, up to 500. Nothing while there's no key or fetches are
    /// paused. One at a time; the timer calls it every 5 seconds.
    /// </summary>
    public async Task TickAsync()
    {
        if (Interlocked.Exchange(ref this.working, 1) == 1)
            return;

        var now = this.utcNow();
        List<string> batch = null;
        try
        {
            if (this.stop.IsCancellationRequested || now < this.pausedUntilUtc)
                return;

            bool listDue = now >= this.listRetryAtUtc && now - DateTimeOffset.FromUnixTimeMilliseconds(Interlocked.Read(ref this.listFetchedMs)).UtcDateTime >= ListEvery;
            if (!listDue && !this.pending.Values.Any(due => due <= now))
                return;

            string key = this.readKey();
            if (string.IsNullOrWhiteSpace(key))
            {
                if (!this.keyMissingLogged)
                    Log.Info($"[float] no Firecrawl key yet: paste it as apiKey in {KeyPath}. Nothing is fetched until then.");
                this.keyMissingLogged = true;
                return;
            }

            this.keyMissingLogged = false;
            Log.AddSecret(key);
            if (listDue)
            {
                await this.FetchListAsync(key, now).ConfigureAwait(false);
                return;
            }

            this.Reload(force: false);
            batch = [];
            foreach (var (symbol, _) in this.pending.OrderBy(p => p.Value).ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (!this.Due(symbol, now))
                {
                    // The bot fetched it meanwhile, or the list brought it.
                    this.pending.TryRemove(symbol, out _);
                    this.Tell(symbol);
                }
                else if (batch.Count < BatchSize)
                {
                    batch.Add(symbol);
                }
            }

            if (batch.Count > 0)
                await this.FetchAsync(key, batch, now).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (this.stop.IsCancellationRequested)
                return;

            // Whatever went wrong, nothing is asked for again at once: each call costs credits.
            if (batch?.Where(this.pending.ContainsKey).ToList() is { Count: > 0 } left)
            {
                this.Failed(left, ex.GetBaseException().Message);
            }
            else
            {
                this.listRetryAtUtc = this.utcNow() + RetryAfterFailure;
                Log.Info($"[float] {Log.Scrub(ex.GetBaseException().Message)}");
            }
        }
        finally
        {
            Volatile.Write(ref this.working, 0);
        }
    }

    public void Dispose()
    {
        this.stop.Cancel();
        this.timer.Dispose();
        this.http?.Dispose();
    }

    /// <summary>
    /// Every stock on the screener, a page of 500 at a time from where the last one stopped, each page written as it
    /// comes, all stamped with when the list started. Likely ADSs are left out. A page that fails or is paused stops it,
    /// to carry on from there after the pause or 10 minutes; only the stocks quoted are told.
    /// </summary>
    private async Task FetchListAsync(string key, DateTime now)
    {
        if (this.listStartedMs == 0)
        {
            this.listStartedMs = new DateTimeOffset(now).ToUnixTimeMilliseconds();
            this.listOffset = 0;
        }

        long startedMs = this.listStartedMs;
        string day = FloatFacts.DayOf(DateTimeOffset.FromUnixTimeMilliseconds(startedMs).UtcDateTime);
        int pages = 0, credits = 0, stocks = 0;
        var ads = new List<string>();
        string stopped = null;
        while (stopped == null)
        {
            var answer = await this.CallAsync(key, "securities/stock_screener", new JsonObject
            {
                ["columns"] = new JsonArray(Columns.Select(c => (JsonNode)c).ToArray()),
                ["limit"] = BatchSize,
                ["offset"] = this.listOffset,
            }).ConfigureAwait(false);
            credits += answer.Credits;
            if (answer.Outcome == Outcome.Paused)
            {
                stopped = "paused";
                break;
            }

            if (answer.Outcome != Outcome.Ok)
            {
                this.listRetryAtUtc = this.utcNow() + RetryAfterFailure;
                stopped = answer.Why ?? "no rows";
                break;
            }

            pages++;
            var page = new Dictionary<string, FloatFacts>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in answer.Data["rows"]?.AsArray() ?? [])
            {
                if ((string)row?["symbol"] is not { Length: > 0 } symbol)
                    continue;

                if (FloatFacts.MaybeOrdinaryShares(row["data"]))
                    ads.Add(symbol);
                else
                    page[symbol] = FloatFacts.FromScreener(row["data"], day, startedMs);
            }

            stocks += page.Count;
            lock (this.fileGate)
            {
                // Anything the bot wrote since we last looked goes into the file too, not over it, and a fetch here newer
                // than the list (one asked for while it came) stays.
                this.fileCheckedMs = null;
                this.Reload(force: true);
                foreach (var (symbol, facts) in page)
                {
                    if (!this.cache.TryGetValue(symbol, out var old) || old.FetchedMs < startedMs)
                        this.cache[symbol] = facts;
                }

                FloatFacts.WriteCache(this.cachePath, this.cache);
                this.fileTimeUtc = File.GetLastWriteTimeUtc(this.cachePath);
                int? next = (int?)answer.Data["next_offset"];
                if (next is int more && more > this.listOffset && more < MostListRows)
                {
                    this.listOffset = more;
                }
                else
                {
                    if (next != null)
                        Log.Info($"[float] the list went on past row {this.listOffset:#,0} (next {next}), so it's taken as done");
                    Interlocked.Exchange(ref this.listFetchedMs, startedMs);
                    this.listStartedMs = 0;
                    this.listOffset = 0;
                    stopped = "";
                }

                this.SaveState(now);
            }

            this.TellListed(page.Keys, now);
        }

        string left = ads.Count == 0 ? ""
            : $"; {ads.Count} left out as likely ADSs counted in ordinary shares ({string.Join(", ", ads.Take(8))}{(ads.Count > 8 ? ", ..." : "")}), fetched one by one when quoted";
        if (stopped == "")
        {
            Log.Info($"[float] {stocks:#,0} stocks' floats from the screener's whole list in {pages} page{(pages == 1 ? "" : "s")}, {credits} credits{left}; the list is asked for again in {ListEvery.TotalDays:0} days");
        }
        else
        {
            string when = stopped == "paused" ? "once the pause is over" : $"in {RetryAfterFailure.TotalMinutes:0} minutes";
            Log.Info($"[float] the screener's whole list stopped at row {this.listOffset:#,0}, {stocks:#,0} stocks in {pages} page{(pages == 1 ? "" : "s")} this time, {credits} credits{left}; it carries on from there {when}: {Log.Scrub(stopped)}");
        }
    }

    /// <summary>The stocks quoted among those just in from the list: their rows can show the float.</summary>
    private void TellListed(IEnumerable<string> siteSymbols, DateTime now)
    {
        var inNow = new HashSet<string>(siteSymbols, StringComparer.OrdinalIgnoreCase);
        foreach (string symbol in this.wanted.Keys)
        {
            if (!inNow.Contains(FloatFacts.SiteSymbol(symbol)))
                continue;
            if (this.pending.ContainsKey(symbol) && !this.Due(symbol, now))
                this.pending.TryRemove(symbol, out _);
            this.Tell(symbol);
        }
    }

    /// <summary>
    /// One screener call for the batch, then the statistics page of each stock that looks like ADSs counted in ordinary
    /// shares. What came in is written to the file, and the connection told. The rest keep waiting: for a pause to
    /// pass, or 10 minutes after a failed call.
    /// </summary>
    private async Task FetchAsync(string key, List<string> batch, DateTime now)
    {
        string day = FloatFacts.DayOf(now);
        long fetchedMs = new DateTimeOffset(now).ToUnixTimeMilliseconds();
        var notOnSite = new FloatFacts(day, double.NaN, double.NaN, double.NaN, fetchedMs);
        var found = new Dictionary<string, FloatFacts>(StringComparer.OrdinalIgnoreCase);

        // By the site's name, BRK.B for BRK/B, each with the symbols asked for under it.
        var asked = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string symbol in batch)
        {
            string site = FloatFacts.SiteSymbol(symbol);
            if (!PlainTicker.IsMatch(site))
                found[symbol] = notOnSite;
            else if (asked.TryGetValue(site, out var same))
                same.Add(symbol);
            else
                asked[site] = [symbol];
        }

        void Found(string site, FloatFacts facts)
        {
            foreach (string symbol in asked[site])
                found[symbol] = facts;
        }

        int credits = 0, screenerCalls = 0, statisticsCalls = 0;
        var maybeAds = new Dictionary<string, JsonNode>(StringComparer.OrdinalIgnoreCase);
        if (asked.Count > 0)
        {
            var answer = await this.CallAsync(key, "securities/stock_screener", new JsonObject
            {
                ["symbols"] = new JsonArray(asked.Keys.Select(s => (JsonNode)s).ToArray()),
                ["columns"] = new JsonArray(Columns.Select(c => (JsonNode)c).ToArray()),
                ["limit"] = BatchSize,
            }).ConfigureAwait(false);
            screenerCalls++;
            credits += answer.Credits;
            switch (answer.Outcome)
            {
                case Outcome.Failed:
                    this.Failed(asked.Values.SelectMany(s => s), answer.Why);
                    break;
                case Outcome.NotFound:
                    // None of them listed.
                    foreach (string site in asked.Keys)
                        Found(site, notOnSite);
                    break;
                case Outcome.Ok:
                    var rows = new Dictionary<string, JsonNode>(StringComparer.OrdinalIgnoreCase);
                    foreach (var row in answer.Data["rows"]?.AsArray() ?? [])
                    {
                        if ((string)row?["symbol"] is string symbol)
                            rows[symbol] = row["data"];
                    }

                    foreach (string site in asked.Keys)
                    {
                        if (!rows.TryGetValue(site, out var data))
                            Found(site, notOnSite);
                        else if (FloatFacts.MaybeOrdinaryShares(data))
                            maybeAds[site] = data;
                        else
                            Found(site, FloatFacts.FromScreener(data, day, fetchedMs));
                    }

                    break;
            }
        }

        foreach (var (site, row) in maybeAds)
        {
            // A pause the call before called for holds the rest.
            if (this.utcNow() < this.pausedUntilUtc)
                break;

            var answer = await this.CallAsync(key, "securities/stock_statistics", new JsonObject { ["symbol"] = site }).ConfigureAwait(false);
            statisticsCalls++;
            credits += answer.Credits;
            if (answer.Outcome == Outcome.Failed)
            {
                this.Failed(asked[site], answer.Why);
            }
            else if (answer.Outcome == Outcome.NotFound)
            {
                Found(site, FloatFacts.FromScreener(row, day, fetchedMs));
            }
            else if (answer.Outcome == Outcome.Ok)
            {
                Found(site, FloatFacts.FromStatistics(answer.Data, day, fetchedMs));
                double scale = FloatFacts.AdsScale(answer.Data);
                if (scale != 1)
                    Log.Info($"[float] {site}'s shares on the site are the ordinary ones, about {1 / scale:#,0} to each ADS that trades, so they're counted in ADSs");
            }
        }

        var notes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (found.Count > 0)
        {
            lock (this.fileGate)
            {
                // Anything the bot wrote since we last looked goes into the file too, not over it.
                this.fileCheckedMs = null;
                this.Reload(force: true);
                foreach (var (symbol, facts) in found)
                {
                    var before = this.Kept(symbol);
                    this.cache[symbol] = facts;
                    if (facts.Known)
                        notes[symbol] = this.Note(symbol, before, facts, now);
                }

                FloatFacts.WriteCache(this.cachePath, this.cache);
                this.fileTimeUtc = File.GetLastWriteTimeUtc(this.cachePath);
                this.SaveState(now);
            }
        }

        foreach (var (symbol, facts) in found)
        {
            this.pending.TryRemove(symbol, out _);
            Log.Info($"[float] {symbol} {facts.Describe()}" + (facts.Known
                ? $", shares outstanding {FloatFacts.Shares(facts.SharesOut)}, 20-day volume {FloatFacts.Shares(facts.AverageVolume)}{notes.GetValueOrDefault(symbol)}"
                : ""));
        }

        // A pause or failure has said so already, unless it cost something.
        if (screenerCalls + statisticsCalls > 0 && (found.Count > 0 || credits > 0))
        {
            string calls = statisticsCalls == 0 ? "one screener call" : $"one screener call and {statisticsCalls} statistics page{(statisticsCalls == 1 ? "" : "s")}";
            Log.Info($"[float] {found.Count} of {batch.Count} stocks in from {calls}, {credits} credits");
        }

        foreach (string symbol in found.Keys)
            this.Tell(symbol);
    }

    /// <summary>
    /// Keeps track, in the file gate, of a stock fetched in the 5 trading days after a split or offering: what it had
    /// before, from the first fetch since, and whether a fetch has moved the float or share count from that. What the
    /// log says about it, or nothing.
    /// </summary>
    private string Note(string symbol, FloatFacts before, FloatFacts after, DateTime now)
    {
        string site = FloatFacts.SiteSymbol(symbol);
        var today = Day(FloatFacts.DayOf(now));
        if (this.LastEvent(symbol, today) is not DateTime e || TradingDaysAfter(e, today) > RecheckTradingDays)
        {
            this.watches.TryRemove(site, out _);
            return "";
        }

        if (!this.watches.TryGetValue(site, out var watch) || watch.Event != e)
        {
            var from = before ?? after;
            watch = new Watch(e, from.Float, from.SharesOut, false);
        }

        bool moved = !(Same(after.Float, watch.Float) && Same(after.SharesOut, watch.SharesOut));
        this.watches[site] = watch = watch with { Done = watch.Done || moved };
        return watch.Done
            ? $" (split or offering {e:yyyy-MM-dd}: moved from {FloatFacts.Shares(watch.Float)} float, {FloatFacts.Shares(watch.SharesOut)} shares)"
            : TradingDaysAfter(e, today) < RecheckTradingDays ? $" (split or offering {e:yyyy-MM-dd}: not on the site yet, asked about again next trading day)"
            : $" (split or offering {e:yyyy-MM-dd}: not on the site after {RecheckTradingDays} trading days, so not asked about again)";
    }

    private static bool Same(double a, double b) => (double.IsNaN(a) && double.IsNaN(b)) || a == b;

    private enum Outcome { Ok, NotFound, Paused, Failed }

    private readonly record struct Answer(Outcome Outcome, JsonNode Data, int Credits, string Why);

    /// <summary>A stock asked about since a split or offering on this day, with its float and share count from before.</summary>
    private sealed record Watch(DateTime Event, double Float, double SharesOut, bool Done);

    /// <summary>One call to a stockanalysis.com capability; a pause where Firecrawl calls for one.</summary>
    private async Task<Answer> CallAsync(string key, string capability, JsonObject options)
    {
        string request = new JsonObject
        {
            ["alexandria"] = new JsonObject
            {
                ["provider"] = "stockanalysis-com",
                ["capability"] = capability,
                ["options"] = options,
            },
        }.ToJsonString();

        int status;
        string body;
        try
        {
            (status, body) = await this.send(key, request, this.stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!this.stop.IsCancellationRequested)
        {
            return new Answer(Outcome.Failed, null, 0, ex.GetBaseException().Message);
        }

        switch (status)
        {
            case 401 or 403:
                this.Pause(TimeSpan.FromMinutes(30), $"Firecrawl refused the key (HTTP {status}); check apiKey in {KeyPath}");
                return new Answer(Outcome.Paused, null, 0, null);
            case 402:
                this.Pause(TimeSpan.FromHours(1), "Firecrawl says the account is out of credits (HTTP 402)");
                return new Answer(Outcome.Paused, null, 0, null);
            case 429:
                this.Pause(TimeSpan.FromMinutes(1), "Firecrawl is rate limiting (HTTP 429)");
                return new Answer(Outcome.Paused, null, 0, null);
            case < 200 or >= 300:
                return new Answer(Outcome.Failed, null, 0, $"HTTP {status}");
        }

        JsonNode result;
        try
        {
            result = JsonNode.Parse(body)?["data"]?["alexandria"]?[0];
        }
        catch (JsonException)
        {
            return new Answer(Outcome.Failed, null, 0, "an answer that isn't JSON");
        }

        int credits = (int?)result?["creditsCost"] ?? 0;
        var error = result?["error"];
        if ((string)error?["code"] == "not_found")
            return new Answer(Outcome.NotFound, null, credits, null);
        if (result?["data"] is JsonObject data)
            return new Answer(Outcome.Ok, data, credits, null);
        return new Answer(Outcome.Failed, null, credits, (string)error?["message"] ?? "no data in the answer");
    }

    private void Failed(IEnumerable<string> symbols, string why)
    {
        var list = symbols.ToList();
        var at = this.utcNow() + RetryAfterFailure;
        foreach (string symbol in list)
            this.pending[symbol] = at;
        Log.Info($"[float] {string.Join(", ", list)} not fetched, trying again in {RetryAfterFailure.TotalMinutes:0} minutes: {Log.Scrub(why)}");
    }

    private void Pause(TimeSpan span, string why)
    {
        this.pausedUntilUtc = this.utcNow() + span;
        Log.Info($"[float] {why}. No float fetches for {span.TotalMinutes:0} minutes.");
    }

    private void Tell(string symbol)
    {
        try
        {
            this.arrived?.Invoke(symbol);
        }
        catch (Exception ex)
        {
            Log.Info($"[float] telling the connection about {symbol}: {Log.Scrub(ex.GetBaseException().Message)}");
        }
    }

    /// <summary>float-list.json: when the list last came, a list under way, and the stocks being watched after a filing.</summary>
    private void ReadState()
    {
        try
        {
            if (!File.Exists(this.statePath))
                return;

            var root = JsonNode.Parse(File.ReadAllText(this.statePath));
            this.listFetchedMs = (long?)root?["listFetchedMs"] ?? 0;
            this.listStartedMs = (long?)root?["listStartedMs"] ?? 0;
            this.listOffset = this.listStartedMs == 0 ? 0 : (int?)root?["listOffset"] ?? 0;
            foreach (var (site, node) in root?["watch"] as JsonObject ?? new JsonObject())
            {
                if (node != null && DateTime.TryParseExact((string)node["event"], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var e))
                    this.watches[site] = new Watch(e, Number(node["float"]), Number(node["sharesOut"]), (bool?)node["done"] ?? false);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException or FormatException)
        {
            Log.Info($"[float] {this.statePath} unreadable, so the list is asked for again: {Log.Scrub(ex.Message)}");
            this.listFetchedMs = this.listStartedMs = 0;
            this.listOffset = 0;
            this.watches.Clear();
        }
    }

    /// <summary>In the file gate. Watches whose 5 trading days are over are dropped.</summary>
    private void SaveState(DateTime now)
    {
        var today = Day(FloatFacts.DayOf(now));
        var watch = new JsonObject();
        foreach (var (site, w) in this.watches.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (TradingDaysAfter(w.Event, today) > RecheckTradingDays)
            {
                this.watches.TryRemove(site, out _);
                continue;
            }

            watch[site] = new JsonObject
            {
                ["event"] = w.Event.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["float"] = Finite(w.Float),
                ["sharesOut"] = Finite(w.SharesOut),
                ["done"] = w.Done,
            };
        }

        var root = new JsonObject
        {
            ["listFetchedMs"] = Interlocked.Read(ref this.listFetchedMs),
            ["listStartedMs"] = this.listStartedMs,
            ["listOffset"] = this.listOffset,
            ["watch"] = watch,
        };
        CacheFile.Replace(this.statePath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private static DateTime Day(string day) => DateTime.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static double Number(JsonNode node) => node is JsonValue v && v.TryGetValue(out double d) ? d : double.NaN;

    private static JsonNode Finite(double d) => double.IsFinite(d) ? JsonValue.Create(d) : null;

    private Task<(int, string)> PostAsync(string key, string json, CancellationToken ct) => Post(this.http, key, json, ct);

    /// <summary>One POST to Firecrawl's endpoint with the key.</summary>
    internal static async Task<(int, string)> Post(HttpClient http, string key, string json, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await http.SendAsync(message, ct).ConfigureAwait(false);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    /// <summary>The key in firecrawl.json, or null.</summary>
    internal static string ReadKeyFile()
    {
        try
        {
            return File.Exists(KeyPath) ? (string)JsonNode.Parse(File.ReadAllText(KeyPath))?["apiKey"] : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException)
        {
            return null;
        }
    }
}
