using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ScalpFeedVendor.Feed;

/// <param name="Code">The two-letter code of the country the company's based in (CN), or null when there's none to show.</param>
internal sealed record CountryFacts(string Code, long FetchedMs)
{
    public bool Known => this.Code != null;

    /// <summary>The country's name for Symbol Info ("China"), the code alone when .NET has no name for it.</summary>
    public string Name => CountryNames.Of(this.Code);

    /// <summary>
    /// The Float column's text with the country after the float (your choice, 2026-11-30): "3.9M CN", the code alone
    /// before the float's in, the float alone without a country.
    /// </summary>
    public static string WithCountry(string floatText, CountryFacts country) =>
        string.Join(" ", new[] { floatText, country?.Code }.Where(s => !string.IsNullOrEmpty(s)));
}

/// <summary>
/// Each stock's country, where the company's based, for the Float column (your request, 2026-11-30), from Financial
/// Modeling Prep's company profile (your choice, the same day, over stockanalysis.com through Firecrawl, whose credits the
/// float needs). Its codes matched stockanalysis.com's countries for the six stocks tried that day: RETO and HAO China,
/// CNET and TWG Hong Kong, APUS and CIRC the United States. One call per stock, once, as a company's country rarely
/// changes; the key's plan then was FMP's free one, 250 calls a day. A stock FMP has no profile or country for, or the
/// plan doesn't cover (HTTP 402), is asked about again after a week. The key is yours, in fmp.json beside
/// firecrawl.json, sent in a header rather than the address and kept out of the log. Kept in country-cache.json. One
/// request at a time, a quarter second apart. A refused key pauses lookups for 30 minutes and the day's limit for an
/// hour; what's asked for meanwhile, or with no key, is asked for again every 30 seconds until it goes through.
/// Nothing here needs Quantower.
/// </summary>
internal sealed class CountrySource : IDisposable
{
    public const string Endpoint = "https://financialmodelingprep.com/stable/profile";
    public static readonly TimeSpan AskAgainAfter = TimeSpan.FromDays(7);
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan RetryHeldEvery = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Gap = TimeSpan.FromMilliseconds(250);
    private static readonly Regex TwoLetters = new("^[A-Z]{2}$", RegexOptions.CultureInvariant);

    /// <summary>One GET of a stock's profile (FMP's name for it) with the key: the HTTP status and body.</summary>
    public delegate Task<(int Status, string Body)> Fetch(string key, string fmpSymbol, CancellationToken ct);

    private readonly ConcurrentDictionary<string, CountryFacts> cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> retryAtUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> queued = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> held = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<string> queue = new();
    private readonly Timer retryHeld;
    private readonly CancellationTokenSource stop = new();
    private readonly HttpClient http;
    private readonly Fetch fetch;
    private readonly Func<string> readKey;
    private readonly Func<DateTime> utcNow;
    private readonly string cachePath;
    private readonly Action<string> arrived;
    private readonly TimeSpan gap;
    private readonly object fileGate = new();
    private DateTime pausedUntilUtc;
    private bool keyMissingLogged;
    private int working;

    public static string KeyPath => Path.Combine(AppDir, "fmp.json");

    public static string CachePath => Path.Combine(AppDir, "country-cache.json");

    private static string AppDir => Path.GetDirectoryName(FloatFacts.CachePath)!;

    /// <param name="arrived">Called from the background with a stock whose country just came in.</param>
    /// <param name="retryHeldEvery">The harness passes Timeout.InfiniteTimeSpan and calls RetryHeld itself.</param>
    /// <param name="gap">Between requests; the harness passes zero.</param>
    public CountrySource(Action<string> arrived, string cachePath = null, Fetch fetch = null, Func<string> readKey = null, Func<DateTime> utcNow = null,
        TimeSpan? retryHeldEvery = null, TimeSpan? gap = null)
    {
        this.arrived = arrived;
        this.cachePath = cachePath ?? CachePath;
        this.utcNow = utcNow ?? (() => DateTime.UtcNow);
        this.readKey = readKey ?? ReadKeyFile;
        this.gap = gap ?? Gap;
        if (fetch == null)
        {
            this.http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            fetch = this.GetAsync;
        }

        this.fetch = fetch;
        this.Read();
        var every = retryHeldEvery ?? RetryHeldEvery;
        this.retryHeld = new Timer(_ => this.RetryHeld(), null, every, every);
    }

    /// <summary>The stock's country as kept, or null.</summary>
    public CountryFacts Get(string symbol) => string.IsNullOrEmpty(symbol) ? null : this.cache.GetValueOrDefault(symbol);

    /// <summary>A country found is kept; none, for a week.</summary>
    public static bool Fresh(CountryFacts facts, DateTime utc) =>
        facts.Known || utc - DateTimeOffset.FromUnixTimeMilliseconds(facts.FetchedMs).UtcDateTime < AskAgainAfter;

    /// <summary>FMP writes share classes with a dash (BRK-B); tastytrade with a slash.</summary>
    public static string FmpSymbol(string symbol) => symbol.Replace('/', '-');

    /// <summary>Asks for the stock's country unless it's kept, already asked for, or a recent attempt failed.</summary>
    public void Want(string symbol)
    {
        if (string.IsNullOrEmpty(symbol))
            return;

        var now = this.utcNow();
        if (this.Get(symbol) is { } facts && Fresh(facts, now))
            return;
        if (now < this.pausedUntilUtc)
        {
            this.held.TryAdd(symbol, 0);
            return;
        }
        if (this.retryAtUtc.TryGetValue(symbol, out var at) && now < at)
            return;
        if (!this.queued.TryAdd(symbol, 0))
            return;

        this.queue.Enqueue(symbol);
        if (Interlocked.CompareExchange(ref this.working, 1, 0) == 0)
            _ = Task.Run(this.WorkAsync);
    }

    /// <summary>Asks again for the stocks held back, once there's a key and lookups aren't paused.</summary>
    public void RetryHeld()
    {
        try
        {
            if (this.held.IsEmpty || this.stop.IsCancellationRequested || this.utcNow() < this.pausedUntilUtc || string.IsNullOrWhiteSpace(this.readKey()))
                return;

            foreach (string symbol in this.held.Keys)
            {
                this.held.TryRemove(symbol, out _);
                this.Want(symbol);
            }
        }
        catch (Exception ex)
        {
            Log.Info($"[country] retrying held stocks: {Log.Scrub(ex.GetBaseException().Message)}");
        }
    }

    /// <summary>For the harness: waits until nothing is queued or being asked for.</summary>
    public async Task IdleAsync()
    {
        while (Volatile.Read(ref this.working) != 0 || !this.queue.IsEmpty)
            await Task.Delay(10).ConfigureAwait(false);
    }

    public void Dispose()
    {
        this.stop.Cancel();
        this.retryHeld.Dispose();
        this.http?.Dispose();
    }

    private async Task WorkAsync()
    {
        while (true)
        {
            while (!this.stop.IsCancellationRequested && this.queue.TryDequeue(out string symbol))
            {
                try
                {
                    await this.LookUpAsync(symbol).ConfigureAwait(false);
                    if (this.gap > TimeSpan.Zero)
                        await Task.Delay(this.gap, this.stop.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (this.stop.IsCancellationRequested)
                        return;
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

    private async Task LookUpAsync(string symbol)
    {
        var now = this.utcNow();
        if (now < this.pausedUntilUtc)
        {
            this.held.TryAdd(symbol, 0);
            return;
        }

        string key = this.readKey();
        if (string.IsNullOrWhiteSpace(key))
        {
            if (!this.keyMissingLogged)
                Log.Info($"[country] no FMP key yet: paste it as apiKey in {KeyPath}. No countries are looked up until then.");
            this.keyMissingLogged = true;
            this.held.TryAdd(symbol, 0);
            return;
        }

        this.keyMissingLogged = false;
        Log.AddSecret(key);
        var (status, body) = await this.fetch(key, FmpSymbol(symbol), this.stop.Token).ConfigureAwait(false);
        switch (status)
        {
            case 401 or 403:
                this.Pause(symbol, TimeSpan.FromMinutes(30), $"FMP refused the key (HTTP {status}); check apiKey in {KeyPath}");
                return;
            case 429:
                this.Pause(symbol, TimeSpan.FromHours(1), "FMP says the day's calls are used up (HTTP 429)");
                return;
            case 402:
                this.Keep(symbol, null, now, "not covered by the FMP plan");
                return;
            case < 200 or >= 300:
                this.Failed(symbol, $"HTTP {status}");
                return;
        }

        if (JsonNode.Parse(body) is not JsonArray rows)
        {
            this.Failed(symbol, "no profile list in the answer");
            return;
        }

        string country = rows.Count > 0 ? ((string)rows[0]?["country"])?.Trim().ToUpperInvariant() : null;
        string code = country != null && TwoLetters.IsMatch(country) ? country : null;
        this.Keep(symbol, code, now, rows.Count == 0 ? "FMP has no profile for it" : code == null ? $"FMP gives no country code for it ({country ?? "none"})" : null);
    }

    private void Keep(string symbol, string code, DateTime now, string why)
    {
        this.retryAtUtc.TryRemove(symbol, out _);
        lock (this.fileGate)
        {
            this.cache[symbol] = new CountryFacts(code, new DateTimeOffset(now).ToUnixTimeMilliseconds());
            this.Write();
        }

        Log.Info(code != null ? $"[country] {symbol} {code}" : $"[country] {symbol} no country, asked again in {AskAgainAfter.TotalDays:0} days: {why}");
        if (code != null)
            this.arrived?.Invoke(symbol);
    }

    private void Failed(string symbol, string why)
    {
        this.retryAtUtc[symbol] = this.utcNow() + RetryAfterFailure;
        Log.Info($"[country] {symbol} not looked up, trying again in {RetryAfterFailure.TotalMinutes:0} minutes: {Log.Scrub(why)}");
    }

    private void Pause(string symbol, TimeSpan span, string why)
    {
        this.held.TryAdd(symbol, 0);
        this.pausedUntilUtc = this.utcNow() + span;
        Log.Info($"[country] {why}. No country lookups for {span.TotalMinutes:0} minutes.");
    }

    private async Task<(int, string)> GetAsync(string key, string fmpSymbol, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, $"{Endpoint}?symbol={Uri.EscapeDataString(fmpSymbol)}");
        message.Headers.Add("apikey", key);
        using var response = await this.http.SendAsync(message, ct).ConfigureAwait(false);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    private static string ReadKeyFile()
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

    private void Read()
    {
        try
        {
            if (!File.Exists(this.cachePath))
                return;

            foreach (var (symbol, node) in JsonNode.Parse(File.ReadAllText(this.cachePath))?["stocks"]?.AsObject() ?? new JsonObject())
            {
                if (node != null)
                    this.cache[symbol] = new CountryFacts((string)node["code"], (long?)node["fetchedMs"] ?? 0);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException or FormatException)
        {
            Log.Info($"[country] {this.cachePath} unreadable, so countries are looked up again: {Log.Scrub(ex.Message)}");
        }
    }

    /// <summary>In the file gate.</summary>
    private void Write()
    {
        var stocks = new JsonObject();
        foreach (var (symbol, facts) in this.cache.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            stocks[symbol] = new JsonObject { ["code"] = facts.Code, ["fetchedMs"] = facts.FetchedMs };

        Directory.CreateDirectory(Path.GetDirectoryName(this.cachePath)!);
        CacheFile.Replace(this.cachePath, new JsonObject { ["stocks"] = stocks }.ToJsonString());
    }
}

/// <summary>A country's English name from its two-letter code, as .NET knows it ("China", "Hong Kong SAR"); the code when it doesn't.</summary>
internal static class CountryNames
{
    public static string Of(string code)
    {
        if (string.IsNullOrEmpty(code))
            return null;

        try
        {
            return new RegionInfo(code).EnglishName;
        }
        catch (ArgumentException)
        {
            return code;
        }
    }
}
