using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ScalpFeedVendor.Feed;

/// <summary>
/// Fetches each symbol's float from stockanalysis.com through Firecrawl (your choice, 2026-11-16) when it's quoted
/// (a Watchlist row, chart or DOM), in the background, and keeps it in float-cache.json. tastytrade has no float, and
/// its share counts are stale. Since 2026-11-30 the stocks quoted within 30 seconds of the first go in one call to the
/// site's stock screener, 5 Firecrawl credits for up to 500 stocks; the statistics page, asked one stock at a time
/// before, cost 5 credits a stock (830 credits from 2026-11-19 to 11-30), and the free plan has 1,000 a month. A float
/// is kept for a week (your choice, 2026-11-16): floats change slowly, apart from offerings. A stock the screener
/// doesn't list is kept as not on the site and asked about again the next day. One whose float and share count look like
/// the ordinary shares behind ADSs (FloatFacts.MaybeOrdinaryShares, SVRE) has its statistics page fetched as well, 5
/// credits more, for the short interest that counts the ADSs (FloatFacts.AdsScale).
/// The key is yours, in firecrawl.json, and stays out of the log. momo-algo looks floats up the same way and shares the
/// file (2026-11-18, its market_data/firecrawl_float.py), so the cache is read again when the file changes, and each
/// write merges with what's on disk, newest per symbol, rather than dropping the bot's.
/// A stock quoted while there's no key, or while fetches are paused (rate limited, out of credits), or whose batch
/// failed, keeps waiting and goes in a later batch without being quoted again: a stock is only asked for when first
/// quoted, so on 2026-11-19 SEAT, quoted before the key was in, never got its float, and the rows queued behind a rate
/// limit were dropped.
/// </summary>
internal sealed class FloatSource : IDisposable
{
    public static string KeyPath => Path.Combine(Log.AppDir, "firecrawl.json");

    public const string Endpoint = "https://api.firecrawl.dev/v2/scrape";

    /// <summary>The most stocks in one screener call: its most rows a page.</summary>
    public const int BatchSize = 500;

    /// <summary>How long the first stock quoted waits for others to go in the same call.</summary>
    public static readonly TimeSpan BatchAfter = TimeSpan.FromSeconds(30);

    /// <summary>How long the stocks of a failed call wait before they're asked for again.</summary>
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(10);

    /// <summary>How long a float found is kept before it's fetched again.</summary>
    public static readonly TimeSpan KeepFound = TimeSpan.FromDays(7);

    private static readonly TimeSpan TickEvery = TimeSpan.FromSeconds(5);

    // A ticker as the site writes it (BRK.B). Anything else is taken as not on the site without asking, so it can't
    // spoil the call for the rest of its batch.
    private static readonly Regex PlainTicker = new(@"^[A-Za-z0-9]{1,10}([.-][A-Za-z0-9]{1,5})?$", RegexOptions.CultureInvariant);

    /// <summary>The HTTP status and body of one POST of this JSON with this key.</summary>
    public delegate Task<(int Status, string Body)> Send(string key, string json, CancellationToken ct);

    private readonly ConcurrentDictionary<string, FloatFacts> cache;

    // Each stock waiting, with when it's due: 30 seconds after it was first quoted, or 10 minutes after its call failed.
    // A batch goes when the first is due, and takes every stock waiting then.
    private readonly ConcurrentDictionary<string, DateTime> pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer timer;
    private readonly CancellationTokenSource stop = new();
    private readonly HttpClient http;
    private readonly Send send;
    private readonly Func<string> readKey;
    private readonly Func<DateTime> utcNow;
    private readonly string cachePath;
    private readonly Action<string> arrived;
    private readonly object fileGate = new();
    private DateTime pausedUntilUtc;
    private bool keyMissingLogged;
    private int working;
    private DateTime fileTimeUtc;

    // Null to look at the file next time, whenever that is. It was long.MinValue until 2026-11-24, and now minus that
    // overflows to a negative number, so what the bot wrote went unseen until the first fetch here.
    private long? fileCheckedMs;

    /// <param name="arrived">Called from the background with a symbol whose facts just came in.</param>
    /// <param name="tickEvery">The harness passes Timeout.InfiniteTimeSpan and calls TickAsync itself.</param>
    public FloatSource(Action<string> arrived, string cachePath = null, Send send = null, Func<string> readKey = null, Func<DateTime> utcNow = null, TimeSpan? tickEvery = null)
    {
        this.arrived = arrived;
        this.cachePath = cachePath ?? FloatFacts.CachePath;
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
        var every = tickEvery ?? TickEvery;
        this.timer = new Timer(_ => _ = this.TickAsync(), null, every, every);
    }

    /// <summary>The facts kept for the symbol, however old, or null.</summary>
    public FloatFacts Get(string symbol)
    {
        this.Reload(force: false);
        return this.cache.GetValueOrDefault(symbol);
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

    /// <summary>Puts the stock in the next batch unless its facts are fresh or it's already waiting.</summary>
    public void Want(string symbol)
    {
        if (string.IsNullOrEmpty(symbol))
            return;

        var now = this.utcNow();
        this.Reload(force: false);
        if (this.cache.TryGetValue(symbol, out var facts) && Fresh(facts, now))
            return;
        this.pending.TryAdd(symbol, now + BatchAfter);
    }

    /// <summary>A float found is good for a week; that the site hasn't got a symbol, until the next day.</summary>
    public static bool Fresh(FloatFacts facts, DateTime utc) =>
        facts.Known
            ? utc - DateTimeOffset.FromUnixTimeMilliseconds(facts.FetchedMs).UtcDateTime < KeepFound
            : facts.Day == FloatFacts.DayOf(utc);

    /// <summary>
    /// Sends the batch once its first stock is due, with every stock then waiting, the earliest due first, up to 500.
    /// Nothing while there's no key or fetches are paused. One at a time; the timer calls it every 5 seconds.
    /// </summary>
    public async Task TickAsync()
    {
        if (Interlocked.Exchange(ref this.working, 1) == 1)
            return;

        var now = this.utcNow();
        List<string> batch = null;
        try
        {
            if (this.stop.IsCancellationRequested || now < this.pausedUntilUtc || !this.pending.Values.Any(due => due <= now))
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
            this.Reload(force: false);
            batch = [];
            foreach (var (symbol, _) in this.pending.OrderBy(p => p.Value).ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (this.cache.TryGetValue(symbol, out var facts) && Fresh(facts, now))
                {
                    // The bot fetched it meanwhile.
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

            // Whatever went wrong, the batch isn't asked for again at once: each call costs credits.
            if (batch?.Where(this.pending.ContainsKey).ToList() is { Count: > 0 } left)
                this.Failed(left, ex.GetBaseException().Message);
            else
                Log.Info($"[float] {Log.Scrub(ex.GetBaseException().Message)}");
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
                ["columns"] = new JsonArray("float", "sharesOut", "averageVolume"),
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

        if (found.Count > 0)
        {
            lock (this.fileGate)
            {
                // Anything the bot wrote since we last looked goes into the file too, not over it.
                this.fileCheckedMs = null;
                this.Reload(force: true);
                foreach (var (symbol, facts) in found)
                    this.cache[symbol] = facts;
                FloatFacts.WriteCache(this.cachePath, this.cache);
                this.fileTimeUtc = File.GetLastWriteTimeUtc(this.cachePath);
            }
        }

        foreach (var (symbol, facts) in found)
        {
            this.pending.TryRemove(symbol, out _);
            Log.Info($"[float] {symbol} {facts.Describe()}" + (facts.Known
                ? $", shares outstanding {FloatFacts.Shares(facts.SharesOut)}, 20-day volume {FloatFacts.Shares(facts.AverageVolume)}"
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

    private enum Outcome { Ok, NotFound, Paused, Failed }

    private readonly record struct Answer(Outcome Outcome, JsonNode Data, int Credits, string Why);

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
