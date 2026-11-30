using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ScalpFeedVendor.Feed;

/// <param name="Name">The country as the site writes it ("Hong Kong"), or null when it has none for the stock or doesn't list it.</param>
/// <param name="Code">Its two letters (HK), or null when there's no country or no code is known for its name.</param>
internal sealed record CountryFacts(string Name, string Code, long FetchedMs)
{
    public bool Known => this.Code != null;

    /// <summary>
    /// The Float column's text with the country after the float (your choice, 2026-11-30): "3.9M CN", the code alone
    /// before the float's in, the float alone without a country.
    /// </summary>
    public static string WithCountry(string floatText, CountryFacts country) =>
        string.Join(" ", new[] { floatText, country?.Code }.Where(s => !string.IsNullOrEmpty(s)));
}

/// <summary>
/// Each stock's country, where the company's based, for the Float column (your request, 2026-11-30), from
/// stockanalysis.com's stock screener through Firecrawl, the same way the float comes (FloatSource). The screener's
/// country column for every US-listed stock comes about once a month, 500 a page, 5 credits a page (about 12 pages,
/// 60 credits, in 2026), where a fetch per stock would cost 5 credits each; a stock it hasn't got, such as one listed
/// since, is asked about in a batch 30 seconds after it's first quoted, with any others then, 5 credits a batch. A stock
/// the site doesn't list, or has no country for, is asked about again after a week. Kept in country-cache.json, apart
/// from the float's, which momo-algo shares. Pauses as the float fetcher does when Firecrawl refuses the key, is out of
/// credits or rate limits. Nothing here needs Quantower.
/// </summary>
internal sealed class CountrySource : IDisposable
{
    public const int PageSize = 500;
    public const int MostPages = 40;
    public static readonly TimeSpan RefreshEvery = TimeSpan.FromDays(30);
    public static readonly TimeSpan AskAgainAfter = TimeSpan.FromDays(7);
    public static readonly TimeSpan BatchAfter = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan TickEvery = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<string, CountryFacts> cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> wanted = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> unknownNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer timer;
    private readonly CancellationTokenSource stop = new();
    private readonly HttpClient http;
    private readonly FloatSource.Send send;
    private readonly Func<string> readKey;
    private readonly Func<DateTime> utcNow;
    private readonly string cachePath;
    private readonly Action<string> arrived;
    private readonly object fileGate = new();
    private long listFetchedMs;
    private DateTime pausedUntilUtc;
    private DateTime listRetryAtUtc;
    private int working;
    private bool keyMissingLogged;

    public static string CachePath => Path.Combine(Path.GetDirectoryName(FloatFacts.CachePath)!, "country-cache.json");

    /// <param name="arrived">Called from the background with each stock asked about whose country just came in.</param>
    /// <param name="tickEvery">The harness passes Timeout.InfiniteTimeSpan and calls TickAsync itself.</param>
    public CountrySource(Action<string> arrived, string cachePath = null, FloatSource.Send send = null, Func<string> readKey = null, Func<DateTime> utcNow = null, TimeSpan? tickEvery = null)
    {
        this.arrived = arrived;
        this.cachePath = cachePath ?? CachePath;
        this.utcNow = utcNow ?? (() => DateTime.UtcNow);
        this.readKey = readKey ?? FloatSource.ReadKeyFile;
        if (send == null)
        {
            this.http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            send = (key, json, ct) => FloatSource.Post(this.http, key, json, ct);
        }

        this.send = send;
        this.Read();
        var every = tickEvery ?? TickEvery;
        this.timer = new Timer(_ => _ = this.TickAsync(), null, every, every);
    }

    /// <summary>The stock's country as kept, or null.</summary>
    public CountryFacts Get(string symbol) =>
        string.IsNullOrEmpty(symbol) ? null : this.cache.GetValueOrDefault(FloatFacts.SiteSymbol(symbol));

    /// <summary>A stock quoted: its country is to come, if it isn't kept.</summary>
    public void Want(string symbol)
    {
        if (string.IsNullOrEmpty(symbol))
            return;

        this.wanted.TryAdd(symbol, 0);
        var now = this.utcNow();
        if (this.Get(symbol) is { } facts && Fresh(facts, now))
            return;
        this.pending.TryAdd(symbol, now + BatchAfter);
    }

    /// <summary>A country found is kept until the next monthly list; none, for a week.</summary>
    public static bool Fresh(CountryFacts facts, DateTime utc) =>
        facts.Known || utc - DateTimeOffset.FromUnixTimeMilliseconds(facts.FetchedMs).UtcDateTime < AskAgainAfter;

    /// <summary>
    /// What's due: the whole list when it's a month old, else a batch of the stocks waiting since 30 seconds. One at a
    /// time; the timer calls it every 5 seconds.
    /// </summary>
    public async Task TickAsync()
    {
        if (Interlocked.Exchange(ref this.working, 1) == 1)
            return;

        try
        {
            var now = this.utcNow();
            if (this.stop.IsCancellationRequested || now < this.pausedUntilUtc)
                return;

            bool listDue = now - DateTimeOffset.FromUnixTimeMilliseconds(Interlocked.Read(ref this.listFetchedMs)).UtcDateTime >= RefreshEvery && now >= this.listRetryAtUtc;
            var batch = this.pending.Where(p => p.Value <= now).Select(p => p.Key).Take(PageSize).ToList();
            if (!listDue && batch.Count == 0)
                return;

            string key = this.readKey();
            if (string.IsNullOrWhiteSpace(key))
            {
                if (!this.keyMissingLogged)
                    Log.Info($"[country] no Firecrawl key yet: paste it as apiKey in {FloatSource.KeyPath}. Nothing is fetched until then.");
                this.keyMissingLogged = true;
                return;
            }

            this.keyMissingLogged = false;
            Log.AddSecret(key);
            if (listDue)
                await this.FetchListAsync(key, now).ConfigureAwait(false);
            else
                await this.FetchBatchAsync(key, batch, now).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!this.stop.IsCancellationRequested)
                Log.Info($"[country] not fetched this time: {Log.Scrub(ex.GetBaseException().Message)}");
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

    /// <summary>Every US-listed stock's country, page by page.</summary>
    private async Task FetchListAsync(string key, DateTime now)
    {
        var found = new Dictionary<string, CountryFacts>(StringComparer.OrdinalIgnoreCase);
        long fetchedMs = new DateTimeOffset(now).ToUnixTimeMilliseconds();
        int pages = 0, credits = 0;
        int? offset = 0;
        while (offset is int at && pages < MostPages)
        {
            var answer = await this.CallAsync(key, new JsonObject { ["columns"] = new JsonArray("country"), ["limit"] = PageSize, ["offset"] = at }).ConfigureAwait(false);
            if (answer.Data == null)
            {
                this.listRetryAtUtc = now + RetryAfterFailure;
                return;
            }

            pages++;
            credits += answer.Credits;
            foreach (var row in answer.Data["rows"]?.AsArray() ?? new JsonArray())
            {
                if ((string)row?["symbol"] is string symbol)
                    found[symbol] = this.Facts((string)row["data"]?["country"], fetchedMs);
            }

            offset = (int?)answer.Data["next_offset"];
        }

        lock (this.fileGate)
        {
            foreach (var (symbol, facts) in found)
                this.cache[symbol] = facts;
            Interlocked.Exchange(ref this.listFetchedMs, fetchedMs);
            this.Write();
        }

        Log.Info($"[country] {found.Count:#,0} stocks' countries in {pages} pages, {credits} credits; the list is asked for again in {RefreshEvery.TotalDays:0} days");
        this.Tell(found.Keys);
    }

    /// <summary>The stocks waiting, by name; those the screener doesn't list are kept as having no country.</summary>
    private async Task FetchBatchAsync(string key, List<string> symbols, DateTime now)
    {
        var asked = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string symbol in symbols)
            asked.TryAdd(FloatFacts.SiteSymbol(symbol), symbol);
        var answer = await this.CallAsync(key, new JsonObject
        {
            ["symbols"] = new JsonArray(asked.Keys.Select(s => (JsonNode)s).ToArray()),
            ["columns"] = new JsonArray("country"),
            ["limit"] = PageSize,
        }).ConfigureAwait(false);

        if (answer.Data == null && !answer.NoneListed)
        {
            foreach (string symbol in symbols)
                this.pending[symbol] = now + RetryAfterFailure;
            return;
        }

        long fetchedMs = new DateTimeOffset(now).ToUnixTimeMilliseconds();
        var found = new Dictionary<string, CountryFacts>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in answer.Data?["rows"]?.AsArray() ?? new JsonArray())
        {
            if ((string)row?["symbol"] is string symbol)
                found[symbol] = this.Facts((string)row["data"]?["country"], fetchedMs);
        }

        lock (this.fileGate)
        {
            foreach (var site in asked.Keys)
                this.cache[site] = found.GetValueOrDefault(site) ?? new CountryFacts(null, null, fetchedMs);
            this.Write();
        }

        foreach (string symbol in symbols)
            this.pending.TryRemove(symbol, out _);
        Log.Info($"[country] {string.Join(", ", symbols.Select(s => $"{s} {this.Get(s)?.Code ?? "none"}"))}, {answer.Credits} credits");
        this.Tell(found.Keys);
    }

    /// <summary>The stocks asked about among those just in, whose rows can now show their country.</summary>
    private void Tell(IEnumerable<string> siteSymbols)
    {
        var inNow = new HashSet<string>(siteSymbols, StringComparer.OrdinalIgnoreCase);
        foreach (string symbol in this.wanted.Keys)
        {
            if (!inNow.Contains(FloatFacts.SiteSymbol(symbol)))
                continue;
            this.pending.TryRemove(symbol, out _);
            this.arrived?.Invoke(symbol);
        }
    }

    private CountryFacts Facts(string name, long fetchedMs)
    {
        string code = CountryCodes.Of(name);
        if (code == null && !string.IsNullOrWhiteSpace(name) && this.unknownNames.TryAdd(name, 0))
            Log.Info($"[country] no two-letter code known for \"{name}\"; those stocks show no country");
        return new CountryFacts(string.IsNullOrWhiteSpace(name) ? null : name, code, fetchedMs);
    }

    private readonly record struct Answer(JsonNode Data, int Credits, bool NoneListed);

    /// <summary>One screener call; null data when it didn't answer, with a pause where Firecrawl calls for one.</summary>
    private async Task<Answer> CallAsync(string key, JsonObject options)
    {
        string request = new JsonObject
        {
            ["alexandria"] = new JsonObject
            {
                ["provider"] = "stockanalysis-com",
                ["capability"] = "securities/stock_screener",
                ["options"] = options,
            },
        }.ToJsonString();

        var (status, body) = await this.send(key, request, this.stop.Token).ConfigureAwait(false);
        switch (status)
        {
            case 401 or 403:
                this.Pause(TimeSpan.FromMinutes(30), $"Firecrawl refused the key (HTTP {status}); check apiKey in {FloatSource.KeyPath}");
                return default;
            case 402:
                this.Pause(TimeSpan.FromHours(1), "Firecrawl says the account is out of credits (HTTP 402)");
                return default;
            case 429:
                this.Pause(TimeSpan.FromMinutes(1), "Firecrawl is rate limiting (HTTP 429)");
                return default;
            case < 200 or >= 300:
                Log.Info($"[country] not fetched (HTTP {status}), trying again in {RetryAfterFailure.TotalMinutes:0} minutes");
                return default;
        }

        var result = JsonNode.Parse(body)?["data"]?["alexandria"]?[0];
        int credits = (int?)result?["creditsCost"] ?? 0;
        var error = result?["error"];
        if ((string)error?["code"] == "not_found")
            return new Answer(null, credits, true);
        if (result?["data"] is JsonObject data)
            return new Answer(data, credits, false);

        Log.Info($"[country] not fetched, trying again in {RetryAfterFailure.TotalMinutes:0} minutes: {Log.Scrub((string)error?["message"] ?? "no rows in the answer")}");
        return default;
    }

    private void Pause(TimeSpan span, string why)
    {
        this.pausedUntilUtc = this.utcNow() + span;
        Log.Info($"[country] {why}. No country fetches for {span.TotalMinutes:0} minutes.");
    }

    private void Read()
    {
        try
        {
            if (!File.Exists(this.cachePath))
                return;

            var root = JsonNode.Parse(File.ReadAllText(this.cachePath));
            this.listFetchedMs = (long?)root?["listFetchedMs"] ?? 0;
            foreach (var (symbol, node) in root?["stocks"]?.AsObject() ?? new JsonObject())
            {
                if (node != null)
                    this.cache[symbol] = new CountryFacts((string)node["name"], (string)node["code"], (long?)node["fetchedMs"] ?? 0);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException or FormatException)
        {
            Log.Info($"[country] {this.cachePath} unreadable, so the list is asked for again: {Log.Scrub(ex.Message)}");
            this.listFetchedMs = 0;
        }
    }

    /// <summary>In the file gate.</summary>
    private void Write()
    {
        var stocks = new JsonObject();
        foreach (var (symbol, facts) in this.cache.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            stocks[symbol] = new JsonObject { ["name"] = facts.Name, ["code"] = facts.Code, ["fetchedMs"] = facts.FetchedMs };

        var root = new JsonObject { ["listFetchedMs"] = Interlocked.Read(ref this.listFetchedMs), ["stocks"] = stocks };
        Directory.CreateDirectory(Path.GetDirectoryName(this.cachePath)!);
        CacheFile.Replace(this.cachePath, root.ToJsonString());
    }
}

/// <summary>
/// Two-letter country codes (ISO 3166-1) for the country names stockanalysis.com writes: a list of those small caps
/// come from, then the names .NET knows for each region. Null for a name neither has.
/// </summary>
internal static class CountryCodes
{
    private static readonly Dictionary<string, string> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["United States"] = "US", ["China"] = "CN", ["Hong Kong"] = "HK", ["Macau"] = "MO", ["Macao"] = "MO", ["Taiwan"] = "TW",
        ["Singapore"] = "SG", ["Malaysia"] = "MY", ["Japan"] = "JP", ["South Korea"] = "KR", ["Korea"] = "KR", ["Israel"] = "IL",
        ["Canada"] = "CA", ["United Kingdom"] = "GB", ["Cayman Islands"] = "KY", ["British Virgin Islands"] = "VG",
        ["Virgin Islands, British"] = "VG", ["Bermuda"] = "BM", ["Ireland"] = "IE", ["Netherlands"] = "NL", ["Switzerland"] = "CH",
        ["Germany"] = "DE", ["France"] = "FR", ["Australia"] = "AU", ["Greece"] = "GR", ["Cyprus"] = "CY", ["Monaco"] = "MC",
        ["India"] = "IN", ["Thailand"] = "TH", ["Indonesia"] = "ID", ["Vietnam"] = "VN", ["Philippines"] = "PH", ["Brazil"] = "BR",
        ["Argentina"] = "AR", ["Mexico"] = "MX", ["Chile"] = "CL", ["Colombia"] = "CO", ["Peru"] = "PE", ["Uruguay"] = "UY",
        ["Sweden"] = "SE", ["Norway"] = "NO", ["Denmark"] = "DK", ["Finland"] = "FI", ["Belgium"] = "BE", ["Luxembourg"] = "LU",
        ["Italy"] = "IT", ["Spain"] = "ES", ["Portugal"] = "PT", ["Austria"] = "AT", ["Poland"] = "PL", ["Turkey"] = "TR",
        ["United Arab Emirates"] = "AE", ["South Africa"] = "ZA", ["Kazakhstan"] = "KZ", ["Puerto Rico"] = "PR", ["New Zealand"] = "NZ",
        ["Bahamas"] = "BS", ["Panama"] = "PA", ["Jersey"] = "JE", ["Guernsey"] = "GG", ["Isle of Man"] = "IM", ["Gibraltar"] = "GI",
        ["Marshall Islands"] = "MH", ["Mongolia"] = "MN", ["Czech Republic"] = "CZ", ["Russia"] = "RU", ["Ukraine"] = "UA",
        ["Hungary"] = "HU", ["Lithuania"] = "LT", ["Estonia"] = "EE", ["Latvia"] = "LV", ["Iceland"] = "IS", ["Malta"] = "MT",
        ["Egypt"] = "EG", ["Jordan"] = "JO", ["Saudi Arabia"] = "SA", ["Qatar"] = "QA", ["Kuwait"] = "KW", ["Nigeria"] = "NG",
        ["Kenya"] = "KE", ["Costa Rica"] = "CR", ["Dominican Republic"] = "DO", ["Uzbekistan"] = "UZ", ["Cambodia"] = "KH",
        ["Bangladesh"] = "BD", ["Pakistan"] = "PK", ["Curacao"] = "CW", ["Curaçao"] = "CW", ["Liechtenstein"] = "LI",
    };

    private static readonly Lazy<Dictionary<string, string>> Regions = new(() =>
    {
        var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var culture in CultureInfo.GetCultures(CultureTypes.SpecificCultures))
        {
            try
            {
                var region = new RegionInfo(culture.Name);
                if (region.TwoLetterISORegionName.Length == 2)
                    byName.TryAdd(region.EnglishName, region.TwoLetterISORegionName);
            }
            catch (ArgumentException)
            {
                // A culture with no region of its own.
            }
        }

        return byName;
    });

    public static string Of(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        name = name.Trim();
        return Named.TryGetValue(name, out string code) ? code : Regions.Value.GetValueOrDefault(name);
    }
}
