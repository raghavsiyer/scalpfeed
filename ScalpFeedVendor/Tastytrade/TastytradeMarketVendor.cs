using System.Collections.Concurrent;
using System.Diagnostics;
using ScalpFeedVendor.Feed;
using ScalpFeedVendor.Ibkr;
using TradingPlatform.BusinessLayer;
using TradingPlatform.BusinessLayer.Integration;

namespace ScalpFeedVendor.Tastytrade;

/// <summary>
/// Turns the tastytrade feed into Quantower messages. The On* methods run on the receive
/// thread for every event, so they only decode, check and push: no I/O, no logging. The one
/// lock is per symbol, shared with IBKR's prints on that symbol's tape, and held only for the
/// push. Lifecycle work runs on Quantower's threads and a one-second timer.
/// </summary>
internal sealed class TastytradeMarketVendor : Vendor, IFeedSink
{
    private const string ExchangeId = "US";
    private const string Usd = "USD";
    private const string Header = "ScalpFeed";
    private const int FlushDelayMs = 20;

    private const int LagPrintsToWarn = 5;
    private const int UnprintedTradesForFallback = 3;

    private static readonly long DayBarEveryTicks = TimeSpan.FromMilliseconds(250).Ticks;
    private static readonly long DelayedFeedTicks = TimeSpan.FromMinutes(15).Ticks;
    private static readonly long LagWarnTicks = TimeSpan.FromSeconds(5).Ticks;
    private static readonly long FreshPrintTicks = TimeSpan.FromSeconds(5).Ticks;
    private static readonly TimeSpan TokenMaxAge = TimeSpan.FromHours(23);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);

    // A chart reload means a full reconnect, which interrupts data for about 1.7 seconds.
    // A blip shorter than this isn't worth that; charts may miss a print or two from it.
    private static readonly TimeSpan MinGapForReload = TimeSpan.FromSeconds(2);

    // The first TimeAndSale print can take seconds to arrive after subscribing, while Trade
    // starts at once. Without this wait a normal connect could look like a missing tape.
    private static readonly TimeSpan FallbackGrace = TimeSpan.FromSeconds(15);

    // A blip is over before an alarm would help. Only a socket still down after this sounds one.
    private static readonly TimeSpan LinkDownAlarmAfter = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DelayedWarningEvery = TimeSpan.FromHours(1);

    // Quantower builds a new vendor for every reconnect, so these outlive any one instance.
    private static DateTime lastDelayedWarningUtc;
    private static QuoteToken sharedToken;
    private static volatile bool staleNoticeOpen;

    private static readonly IReadOnlyDictionary<string, string[]> LiveFields = new Dictionary<string, string[]>
    {
        ["Quote"] = ["eventType", "eventSymbol", "bidTime", "askTime", "bidPrice", "bidSize", "askPrice", "askSize"],
        ["TimeAndSale"] = ["eventType", "eventSymbol", "eventFlags", "index", "time", "exchangeCode", "price", "size", "bidPrice", "askPrice", "aggressorSide", "extendedTradingHours", "validTick", "type", "exchangeSaleConditions"],
        ["Trade"] = ["eventType", "eventSymbol", "time", "price", "size", "dayVolume", "dayTurnover", "extendedTradingHours"],
        ["Summary"] = ["eventType", "eventSymbol", "dayOpenPrice", "dayHighPrice", "dayLowPrice", "dayClosePrice", "prevDayClosePrice", "prevDayVolume"]
    };

    private readonly ConcurrentDictionary<string, SymbolState> statesByStreamer = new();
    private readonly ConcurrentDictionary<string, string> streamerById = new();
    private readonly ConcurrentDictionary<string, EquityInfo> equityBySymbol = new();
    private readonly ConcurrentDictionary<string, DateTime> noEquityUntilUtc = new();
    private readonly SubscriptionBook book = new();
    private readonly FeedHealth health = new();
    private readonly SemaphoreSlim tokenGate = new(1, 1);

    private TastytradeApi api;
    private DxLinkLink live;
    private HistoryClient history;
    private IbkrBridge ibkr;
    // A quote this recent means IBKR's are coming.
    private const long HeldQuoteFreshMs = 5000;

    private FloatSource floats;
    private CountrySource countries;
    private long nextSymbolInfoMs;
    private readonly TodaySent todaySent = new();
    private SplitSource splits;
    private OfferingSource offerings;
    private VolumeAverages averages;
    private TimeOfDayVolume timeOfDay;
    private DateTime nextAveragesUtc;

    private readonly ScanList topGainers = new("IBKR Top Gainers", logEachChange: false, new ChartedSymbols());
    private readonly ScanList halts = new("IBKR Halts", logEachChange: true);
    private readonly ScanRanks gainerRanks = new();

    /// <summary>
    /// A Watchlist column takes only numbers, so the Volume column shows the day's shares in thousands (700,000 reads
    /// 700; WatchlistShown.VolumeThousands) and Quote asset volume its dollars in millions ($15.0M reads 15.01) (your
    /// choices, 2026-11-19). Volume is in thousands rather than millions because Quantower shows it as a whole number,
    /// as it does every share count.
    /// </summary>
    private const double Million = 1e6;
    private System.Threading.Timer flushTimer;
    private System.Threading.Timer housekeepingTimer;
    private CancellationTokenSource lifetime;
    private QuoteToken currentToken;
    private PingMeter pingMeter;
    private bool refreshingToken;
    private bool stayAwakeRefusalLogged;
    private DateTime nextStatsUtc;

    // Written on the receive thread, read by the timer.
    private long quotesPushed;
    private long printsPushed;
    private long oddLotsShown;
    private long oddLotsTooFar;
    private volatile string lastTooFar;
    private long validOffMarket;
    private volatile string lastValidOffMarket;
    private long lagPrints;
    private long lastDelayTicks;
    private long unprintedTrades;
    private volatile bool printsSeen;
    private volatile bool fallbackOn;
    private volatile bool lagWarned;
    private long quoteTimeShiftTicks;
    private long expectedDelayTicks;
    private long lastQuotes;
    private long lastPrints;

    // Chart reload after a gap. Quantower only reloads history when it reconnects, and it
    // only reconnects after a failed ping, so one ping reports failure on purpose.
    private volatile bool reloadPending;
    private volatile bool reloadAfterNextRecovery;

    private long dataSeenAtStale;
    private DateTime linkDownSinceUtc;
    private DateTime liveReadyUtc;

#if TESTHOOKS
    private volatile bool testMuteCanary;
    private volatile bool testMutePrints;
#endif

    public override bool AllowNonFixedList => true;

    #region Connection

    public override ConnectionResult Connect(ConnectRequestParameters connectRequestParameters)
    {
        var ct = connectRequestParameters.CancellationToken;
        Log.Info("Connect");

        // Quantower is still retrying, so a running alarm should keep going.
        FeedAlarm.KeepAlive();
        this.StopFeed();

        try
        {
            ThrowIfTestOutage();
#if TESTHOOKS
            this.testMutePrints = File.Exists(Path.Combine(Log.AppDir, "test-no-prints"));
#endif
            this.lifetime = new CancellationTokenSource();
            this.api = new TastytradeApi(Path.Combine(Log.AppDir, "tastytrade.json"));
            this.currentToken = this.GetStartupToken(ct);
            this.ApplyLevel(this.currentToken);

            this.health.Reset();
            this.printsSeen = false;
            this.fallbackOn = false;
            this.book.Pin(new FeedKey("Quote", FeedHealth.CanarySymbol));
            this.GetState(FeedHealth.CanarySymbol).IsCanary = true;

            // Quantower measures latency with its internet-corrected clock, so the plugin stamps with it too.
            FeedClock.Use(QuantowerClock);
            Log.Info($"clock: Quantower's is {FeedClock.AheadOfPcMs:F0} ms ahead of the PC's, {MeasureClockReadNs():F0} ns a read");
            Log.Info($"luld: {LuldBand.LoadTier1(Path.Combine(Log.AppDir, "luld-tier1.txt"))} Tier 1 symbols in luld-tier1.txt, the rest Tier 2");
            if (File.Exists(Path.Combine(Log.AppDir, StallWatch.TriggerFile)) && !StallWatch.On)
            {
                StallWatch.Start();
                _ = Task.Run(() =>
                {
                    var (median, max) = StallWatch.MeasureSleep1();
                    Log.Info($"stalls: diagnostics on; Sleep(1) inside Quantower takes {median:F2} ms (max {max:F2})");
                });
            }

            this.live = new DxLinkLink("live", this.GetTokenAsync, LiveFields, this);
            this.live.Ready += this.OnLiveReady;
            this.live.Recovered += this.OnLiveRecovered;
            this.live.Start();

            this.history = new HistoryClient(this.GetTokenAsync);
            VolumeAtPriceFeed.Shared.Start(this, this.GetTokenAsync, id => this.streamerById.GetValueOrDefault(id, id));
            VolumeAtPriceShare.Offered = VolumeAtPriceFeed.Shared.Subscribe;
            this.flushTimer = new System.Threading.Timer(this.FlushBook, null, Timeout.Infinite, Timeout.Infinite);
            this.housekeepingTimer = new System.Threading.Timer(this.Housekeeping, null, 1000, 1000);
            this.pingMeter = new PingMeter(Header, this.currentToken.Url.Replace("wss://", "https://", StringComparison.Ordinal));
            this.nextStatsUtc = DateTime.UtcNow.AddMinutes(1);

            if (!this.live.WaitReadyAsync(ConnectTimeout, ct).GetAwaiter().GetResult())
            {
                var problem = this.live.LastProblem ?? "timed out waiting for the feed";
                this.StopFeed();
                RaiseAlarm($"couldn't reach the feed: {problem}");
                return ConnectionResult.CreateFail($"Couldn't reach the tastytrade feed: {problem}");
            }

            // Gateway being closed mustn't fail the connection: tape and charts still work,
            // and the quote stays on tastytrade until IBKR answers.
            this.topGainers.Make = this.MakeSymbol;
            var gainers = IbkrConfig.Load().TopGainers;
            this.topGainers.Stays = this.TradedScanVolume(gainers?.VolumeAbove ?? 0, gainers?.DollarVolumeAbove ?? 0);
            this.halts.Make = this.MakeSymbol;
            this.gainerRanks.Clear();
            this.ibkr = new IbkrBridge(this.TimedPush, this.OnIbkrPrint, this.OnTopGainers, this.OnHalts, s => this.PushDayBarNow(s.Streamer));
            this.ibkr.Start();
            this.floats = new FloatSource(this.OnFloatArrived);
            this.countries = new CountrySource(this.OnFloatArrived);
            IbkrRestrictions.Shared.SectorKnown += this.OnSectorKnown;
            this.splits = new SplitSource();
            this.offerings = new OfferingSource();
            this.averages = new VolumeAverages(this.history.LoadAsync, this.OnAverageArrived);
            this.timeOfDay = new TimeOfDayVolume(
                (s, ct) => this.ibkr?.LoadSessionBarsAsync(s, ct) ?? Task.FromResult<IReadOnlyList<BarRow>>([]), this.OnAverageArrived);

            return ConnectionResult.CreateSuccess();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            this.StopFeed();
            return ConnectionResult.CreateCancelled();
        }
        catch (Exception ex) when (ex is TastytradeConfigException or TastytradeApiException or HttpRequestException or OperationCanceledException)
        {
            // A request timing out also lands here. It's a failure rather than a cancellation,
            // so that Quantower keeps retrying through a real network outage.
            Log.Info($"Connect failed: {ex.Message}");
            this.StopFeed();
            if (ex is not TastytradeConfigException)
                RaiseAlarm($"couldn't connect: {ex.Message}");
            return ConnectionResult.CreateFail(ex.Message);
        }
    }

    public override void OnConnected(CancellationToken token)
    {
        Log.Info($"OnConnected, level={this.currentToken?.Level}");

        // Reconnects come through here too, and one warning an hour is enough to be noticed.
        if (this.currentToken is { IsRealTime: false } && DateTime.UtcNow - lastDelayedWarningUtc > DelayedWarningEvery)
        {
            lastDelayedWarningUtc = DateTime.UtcNow;
            this.PushMessage(MessageDealTicket.CreateRefuseDealTicket(
                Header,
                $"DELAYED DATA: tastytrade returned feed level '{this.currentToken.Level}', about 15 minutes behind. Don't trade from these prices. Reconnect once your account is funded."));
        }
    }

    public override void Disconnect()
    {
        Log.Info("Disconnect");
        this.StopFeed();
    }

    public override PingResult Ping()
    {
        var link = this.live;
        if (link == null || link.State != LinkState.Ready)
            return new PingResult { State = PingEnum.Disconnected };

        if (this.reloadPending)
        {
            this.reloadPending = false;
            Log.Info("Ping reports disconnected once, to reload charts after a gap");
            return new PingResult { State = PingEnum.Disconnected };
        }

        TimeSpan? ping = null;
        try
        {
            ping = this.pingMeter?.MeasurePing();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // The meter failing says nothing about the feed; the socket state is what counts.
        }

        return new PingResult { State = PingEnum.Connected, PingTime = ping };
    }

    #endregion Connection

    #region Symbols

    public override IList<MessageExchange> GetExchanges(CancellationToken token) => new List<MessageExchange>
    {
        new() { Id = ExchangeId, ExchangeName = "US stocks" }
    };

    public override IList<MessageAsset> GetAssets(CancellationToken token) => new List<MessageAsset>
    {
        new() { Id = Usd, Name = Usd, IsoCode = Usd, MinimumChange = 0.01 }
    };

    public override MessageSymbolTypes GetSymbolTypes(CancellationToken token) => new()
    {
        SymbolTypes = new List<SymbolType> { SymbolType.Equities, SymbolType.ETF }
    };

    public override IList<MessageRule> GetRules(CancellationToken token)
    {
        var rules = base.GetRules(token);
        rules.Add(new MessageRule { Name = Rule.ALLOW_TRADING, Value = false });
        return rules;
    }

    public override IList<MessageSymbolInfo> SearchSymbols(SearchSymbolsRequestParameters requestParameters)
    {
        var result = new List<MessageSymbolInfo>();
        try
        {
            var hits = this.api.SearchAsync(requestParameters.FilterName, requestParameters.CancellationToken).GetAwaiter().GetResult();
            foreach (var hit in hits)
            {
                result.Add(new MessageSymbolInfo(hit.Symbol)
                {
                    Name = hit.Symbol,
                    Description = hit.Description,
                    SymbolType = SymbolType.Equities,
                    ExchangeId = ExchangeId,
                    HistoryType = HistoryType.Last,
                    AvailableOptions = AvailableDerivatives.None,
                    AvailableFutures = AvailableDerivatives.None
                });
            }
        }
        catch (Exception ex) when (ex is TastytradeApiException or HttpRequestException or TaskCanceledException)
        {
            Log.Info($"Search '{requestParameters.FilterName}' failed: {ex.Message}");
        }

        return result;
    }

    public override MessageSymbol GetNonFixedSymbol(GetSymbolRequestParameters requestParameters)
    {
        try
        {
            var info = this.api.GetEquityAsync(requestParameters.SymbolId, requestParameters.CancellationToken).GetAwaiter().GetResult();
            return info == null ? null : this.CreateSymbol(info);
        }
        catch (Exception ex) when (ex is TastytradeApiException or HttpRequestException or TaskCanceledException)
        {
            Log.Info($"Symbol lookup '{requestParameters.SymbolId}' failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// For the scan lists, off IBKR's thread: sends Quantower the symbol from this connection first, as a search does,
    /// unless it already has been this session. On 2026-11-19 the first gainers list after a restart, looked up
    /// through Quantower alone, held CHSN, SEAT, MPU and NKLR rows that were never quoted and charted nothing, though
    /// a search for SEAT worked; this connection had never sent those. False when tastytrade hasn't got the stock,
    /// which is remembered for 10 minutes so a scan every 2 seconds doesn't ask again.
    /// </summary>
    private bool MakeSymbol(string id)
    {
        if (this.equityBySymbol.ContainsKey(id))
            return true;
        if (this.noEquityUntilUtc.TryGetValue(id, out var until) && DateTime.UtcNow < until)
            return false;

        var api = this.api;
        if (api == null)
            return false;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var info = api.GetEquityAsync(id, cts.Token).GetAwaiter().GetResult();
            if (info == null)
            {
                this.noEquityUntilUtc[id] = DateTime.UtcNow.AddMinutes(10);
                return false;
            }

            this.PushMessage(this.CreateSymbol(info));
            return true;
        }
        catch (Exception ex) when (ex is TastytradeApiException or HttpRequestException or TaskCanceledException)
        {
            this.noEquityUntilUtc[id] = DateTime.UtcNow.AddMinutes(10);
            Log.Info($"[scan] symbol lookup '{id}' failed: {ex.Message}");
            return false;
        }
    }

    private MessageSymbol CreateSymbol(EquityInfo info)
    {
        this.streamerById[info.Symbol] = info.StreamerSymbol;
        this.equityBySymbol[info.Symbol] = info;
        this.GetState(info.StreamerSymbol).Id = info.Symbol;

        return new MessageSymbol(info.Symbol)
        {
            Name = info.Symbol,
            // The float in place of the company's name (your request, 2026-11-19): Description is the one text
            // column the connection fills in a Watchlist, so it reads 3.9M or 661K rather than the open
            // interest column's 660,877. Blank until it's fetched; sent again when it arrives (OnFloatArrived).
            // Then the company's country, 3.9M CN (your choice, 2026-11-30; CountrySource).
            Description = CountryFacts.WithCountry(FloatFacts.Short(this.floats?.Get(info.Symbol)), this.countries?.Get(info.Symbol)),
            SymbolType = info.IsEtf ? SymbolType.ETF : SymbolType.Equities,
            ExchangeId = ExchangeId,
            QuotingCurrencyAssetID = Usd,
            HistoryType = HistoryType.Last,
            VolumeType = SymbolVolumeType.Volume,
            NettingType = NettingType.Undefined,
            QuotingType = SymbolQuotingType.LotSize,
            DeltaCalculationType = DeltaCalculationType.AggressorFlag,
            VariableTickList = ToVariableTicks(info.TickBands),
            AvailableOptions = AvailableDerivatives.None,
            AvailableFutures = AvailableDerivatives.None,
            LotSize = 1,
            LotStep = 1,
            MinLot = 1,
            MaxLot = int.MaxValue,
            NotionalValueStep = 1,
            AllowCalculateRealtimeChange = false,
            AllowCalculateRealtimeVolume = false,

            // The Ticks column is trades a minute from tastytrade's tape (TradeRate), so Quantower doesn't add its own count.
            AllowCalculateRealtimeTicks = false,
            AllowCalculateRealtimeTrades = true,
            QuoteDelay = this.currentToken is { IsRealTime: false } ? TimeSpan.FromTicks(DelayedFeedTicks) : TimeSpan.Zero,
            SymbolAdditionalInfo = this.FloatInfo(info.Symbol),
        };
    }

    /// <summary>Symbol Info's groups: the company, the day's numbers and the float, from what's kept and what's come in.</summary>
    private List<AdditionalInfoItem> FloatInfo(string symbol)
    {
        var items = new List<AdditionalInfoItem>();
        var facts = this.floats?.Get(symbol);
        if (facts != null)
        {
            string fetched = $"{DateTimeOffset.FromUnixTimeMilliseconds(facts.FetchedMs).LocalDateTime:MM-dd HH:mm}, stockanalysis.com";
            items.Add(FloatItem("float", "Float", facts.Describe(), 10));
            if (facts.Known)
                items.Add(FloatItem("sharesOut", "Shares outstanding", FloatFacts.Shares(facts.SharesOut), 20));
            items.Add(FloatItem("floatFetched", "Float fetched", fetched, 30));
        }

        // Where the company's based (CountrySource) and its sector and industry from IBKR's contract details
        // (IbkrRestrictions; your request, 2026-11-30), in a group of their own: the first two of IBKR's three ("Consumer,
        // Non-cyclical", then "Biotechnology"; the sector added 2026-12-01), without the third ("Medical-Biomedical/Gene").
        if (this.countries?.Get(symbol) is { Known: true } country)
            items.Add(CompanyItem("country", "Country", $"{country.Name} ({country.Code})", 40));
        if (IbkrRestrictions.Shared.Sector(symbol) is { } sector)
        {
            if (sector.Sector.Length > 0)
                items.Add(CompanyItem("sector", "Sector", sector.Sector, 45));
            if (sector.Industry.Length > 0)
                items.Add(CompanyItem("industry", "Industry", sector.Industry, 50));
        }

        // The day's numbers, as the Watchlist has them (TodayInfo; your request, 2026-12-01), kept current by
        // RefreshSymbolInfo. All their rows go every time, a dash for a number not known yet: this first goes when the
        // stock is looked up, before its numbers have come, and Symbol Info didn't show rows that were only sent later.
        var state = this.GetState(this.streamerById.GetValueOrDefault(symbol, symbol));
        var today = TodayInfo.Rows(this.Today(state, DateTime.UtcNow));
        int sort = 100;
        foreach (var (id, name, text) in today)
            items.Add(FloatItem(id, name, text, sort++, TodayGroup));
        if (this.todaySent.Record(symbol, today, Environment.TickCount64) is { } after)
            Log.Info($"[symbol-info] {symbol}: first numbers in Today {after.TotalSeconds:F1} s after its first send, {TodayInfo.Known(today)} of {today.Count}: {TodayInfo.Signature(today)}");

        return items;
    }

    /// <summary>A stock's numbers for the day, worked out as PushDayBar does for its Watchlist row.</summary>
    private TodayNumbers Today(SymbolState state, DateTime utc)
    {
        double from = DayChange.Base(utc, state.PrevClose, state.DayClose);
        double change = from > 0 && state.LastPrice > 0 ? (state.LastPrice - from) / from * 100 : double.NaN;
        double average = this.averages?.Get(state.Streamer) ?? double.NaN;
        var averages = this.averages;
        double todRvol = RelativeVolumeMath.TimeOfDayRatio(state.DayVolume, this.timeOfDay?.Get(state.Streamer),
            day => averages?.DayVolume(state.Streamer, day) ?? double.NaN, utc);
        return new TodayNumbers(
            state.LastPrice > 0 ? state.LastPrice : double.NaN,
            change,
            state.DayVolume,
            state.DayTurnover > 0 ? state.DayTurnover : double.NaN,
            average > 0 ? average : double.NaN,
            RelativeVolumeMath.Ratio(state.DayVolume, average),
            todRvol,
            FloatFacts.Rotation(this.floats?.Get(state.Id), state.DayVolume),
            state.Trades.PerMinute(Environment.TickCount64));
    }

    /// <summary>
    /// Sends each open stock again when its Today numbers have moved, so Symbol Info keeps up (your request,
    /// 2026-12-01): every 10 seconds, and at once when a number comes that Quantower hasn't got (TodaySent). Watchlist
    /// rows too, not only charted stocks: Symbol Info shares the Watchlist's link, so a row clicked shows what was sent.
    /// </summary>
    private void RefreshSymbolInfo()
    {
        long now = Environment.TickCount64;
        bool round = now >= this.nextSymbolInfoMs;
        if (round)
            this.nextSymbolInfoMs = now + 10_000;

        var utc = DateTime.UtcNow;
        foreach (var state in this.statesByStreamer.Values)
        {
            if (!(state.QuoteOn || state.LastOn) || state.Id == null || !this.equityBySymbol.TryGetValue(state.Id, out var info))
                continue;

            if (this.todaySent.Due(info.Symbol, TodayInfo.Rows(this.Today(state, utc)), round))
                this.PushMessage(this.CreateSymbol(info));
        }
    }

    private static AdditionalInfoItem CompanyItem(string id, string name, string value, int sortIndex) => FloatItem(id, name, value, sortIndex, CompanyGroup);

    /// <summary>A stock's sector came in from IBKR (IbkrRestrictions.SectorKnown): its rows go again, for Symbol Info.</summary>
    private void OnSectorKnown(string ibkrKey)
    {
        foreach (string symbol in this.equityBySymbol.Keys)
        {
            if (IbkrRestrictions.KeyOf(symbol) == ibkrKey)
                this.OnFloatArrived(symbol);
        }
    }

    // Numbered as Quantower numbers its own Symbol Info groups ("#10.General", "#20.Trading info"), to come before them
    // (your request, 2026-12-01): Company first (your request, the same day, after Today first), then Today, then Float.
    private const string CompanyGroup = "#01.Company";
    private const string TodayGroup = "#02.Today";
    private const string FloatGroup = "#03.Float";

    private static AdditionalInfoItem FloatItem(string id, string name, string value, int sortIndex, string group = FloatGroup) => new()
    {
        Id = id,
        NameKey = name,
        GroupInfo = group,
        DataType = ComparingType.String,
        SortIndex = sortIndex,
        Value = value,
    };

    /// <summary>
    /// Sends the symbol again with its float or country, from the fetcher's thread, and its Watchlist row at once.
    /// Whether Quantower takes in a symbol sent again isn't documented; if it doesn't, Symbol Info shows the float
    /// from the next start.
    /// </summary>
    private void OnFloatArrived(string symbol)
    {
        if (this.equityBySymbol.TryGetValue(symbol, out var info))
            this.PushMessage(this.CreateSymbol(info));
        this.PushDayBarNow(this.streamerById.GetValueOrDefault(symbol, symbol));
    }

    /// <summary>
    /// Whether a stock charted earlier today stays in Top Gainers: its day volume, in shares and dollars as last heard,
    /// is at least the scan's filters (your request, 2026-11-23, and for dollars 2026-11-24). Unknown volume doesn't
    /// stay; with no filter, all stay.
    /// </summary>
    private Func<string, bool> TradedScanVolume(double leastShares, double leastDollars) => id =>
        (leastShares <= 0 && leastDollars <= 0)
        || (this.statesByStreamer.TryGetValue(this.streamerById.GetValueOrDefault(id, id), out var state)
            && (leastShares <= 0 || state.DayVolume >= leastShares) && (leastDollars <= 0 || state.DayTurnover >= leastDollars));

    /// <summary>
    /// Each gainers scan's answer, from IBKR's thread: its ranks kept for the climb column, then the list. Its stocks'
    /// restrictions are looked up ahead, so opening one warns straight away.
    /// </summary>
    private void OnTopGainers(IReadOnlyList<string> names)
    {
        this.gainerRanks.Record(names, FeedClock.UtcNowTicks);
        this.topGainers.Offer(names);
        IbkrRestrictions.Shared.Prefetch(names);
    }

    /// <summary>The halted stocks list, with their restrictions looked up ahead, as for Top Gainers.</summary>
    private void OnHalts(IReadOnlyList<string> names)
    {
        this.halts.Offer(names);
        IbkrRestrictions.Shared.Prefetch(names);
    }

    /// <summary>
    /// A stock IBKR won't let you open a position in was opened in a chart: a pop-up once a day, with no sound
    /// (your request, 2026-11-23). A buy hotkey on it sends nothing and says why.
    /// </summary>
    private void WarnRestricted(string symbol, string reason) =>
        this.PushMessage(MessageDealTicket.CreateRefuseDealTicket(Header, $"{symbol}: IBKR won't let you open a position, so buy hotkeys send nothing for it. IBKR's reason: {reason}. Selling shares you hold still works."));

    /// <summary>From the average loader's thread: the row gets its RVOL without waiting for the next trade.</summary>
    private void OnAverageArrived(string streamer) => this.PushDayBarNow(streamer);

    private void PushDayBarNow(string streamer)
    {
        if (this.statesByStreamer.TryGetValue(streamer, out var state) && state.Id != null && (state.QuoteOn || state.LastOn))
            this.PushDayBar(state, FeedClock.UtcNowTicks);
    }

    /// <summary>
    /// The symbols with a market depth open, for the order hotkeys (OrderHotkeys), with IBKR's NBBO only: a symbol
    /// IBKR isn't quoting has no bid or ask here, never tastytrade's, which isn't the NBBO. With the Limit Down its
    /// depth shows.
    /// </summary>
    public IReadOnlyList<HotkeyQuote> DepthQuotes() =>
        this.statesByStreamer.Values
            .Where(s => s.DepthOn)
            .Select(s =>
            {
                bool banded = s.Luld.TryGetBands(FeedClock.UtcNowTicks, s.PrevClose, s.IsTier1, out var band);
                return new HotkeyQuote(IbkrClient.ToIbkrSymbol(s.Streamer), s.IbkrQuotes ? s.IbkrBid : double.NaN, s.IbkrQuotes ? s.IbkrAsk : double.NaN, s.IbkrHalted > 0,
                    LimitDown: banded ? band.Lower : double.NaN, LimitDownRough: banded && !band.Exact);
            })
            .ToList();

    /// <summary>
    /// For HeldOrders, about a symbol by IBKR's name: IBKR's word on a halt (more than 0 halted, 0 trading, -1 not
    /// known) and whether its quotes are coming.
    /// </summary>
    public (int Halted, bool Quoting) HaltOf(string ibkrSymbol) =>
        this.statesByStreamer.TryGetValue(this.StreamerOfIbkr(ibkrSymbol), out var state)
            ? (Volatile.Read(ref state.IbkrHalted), Environment.TickCount64 - Volatile.Read(ref state.IbkrQuoteMs) < HeldQuoteFreshMs)
            : (-1, false);

    /// <summary>Keeps the symbol's IBKR quote on for orders held in its halt, whatever Quantower has on screen, or lets it go.</summary>
    public void HoldQuote(string ibkrSymbol, bool on)
    {
        string streamer = this.StreamerOfIbkr(ibkrSymbol);
        var state = this.GetState(streamer);
        state.Id ??= IbkrClient.FromIbkrSymbol(ibkrSymbol);
        state.OrdersHeld = on;
        if (!state.QuoteOn)
            this.ibkr?.SetQuote(state, on);
    }

    private string StreamerOfIbkr(string ibkrSymbol)
    {
        string id = IbkrClient.FromIbkrSymbol(ibkrSymbol);
        return this.streamerById.GetValueOrDefault(id, id);
    }

    private static List<VariableTick> ToVariableTicks(IReadOnlyList<TickBand> bands) =>
        PriceBands.ForDisplay(bands).Select(b => new VariableTick(b.Low, b.High, true, b.TickSize, 1, b.Decimals)).ToList();

    #endregion Symbols

    #region Subscriptions

    public override void SubscribeSymbol(SubscribeQuotesParameters parameters) => this.SetInterest(parameters, true);

    public override void UnSubscribeSymbol(SubscribeQuotesParameters parameters) => this.SetInterest(parameters, false);

    private void SetInterest(SubscribeQuotesParameters parameters, bool on)
    {
        if (parameters.SubscribeType is not (SubscribeQuoteType.Quote or SubscribeQuoteType.Last or SubscribeQuoteType.Level2))
            return;

        var id = parameters.SymbolId;
        var streamer = this.streamerById.GetValueOrDefault(id, id);
        var state = this.GetState(streamer);
        state.Id = id;

        // Depth only exists on IBKR, so tastytrade never hears about it.
        if (parameters.SubscribeType == SubscribeQuoteType.Level2)
        {
            Log.Info($"Depth {(on ? "on" : "off")}: {id}");
            state.DepthOn = on;
            this.ibkr?.SetDepth(state, on);
            return;
        }

        if (parameters.SubscribeType == SubscribeQuoteType.Quote)
        {
            if (on)
            {
                this.floats?.Want(id);
                this.countries?.Want(id);
                this.WantVolumes(streamer);
            }

            state.QuoteOn = on;
            this.ibkr?.SetQuote(state, on || state.OrdersHeld);
        }
        else
        {
            state.LastOn = on;
            this.ibkr?.SetTape(state, on);
        }

        bool any = state.QuoteOn || state.LastOn;
        if (!any)
            state.TradeTimeCurrent = false;

        // Every row gets tastytrade's tape, charted or not, for its trades a minute (TradeRate); only a symbol
        // whose Last is on puts it on a tape.
        if (any)
            state.Trades.Start(Environment.TickCount64);
        else
            state.Trades.Stop();
        this.book.Set(new FeedKey("Quote", streamer), state.QuoteOn);
        this.book.Set(new FeedKey("TimeAndSale", streamer), any);
        this.book.Set(new FeedKey("Trade", streamer), any);
        this.book.Set(new FeedKey("Summary", streamer), any);

        // Wait a moment and send only the net change, so chart-open churn never reaches the server.
        this.flushTimer?.Change(FlushDelayMs, Timeout.Infinite);
    }

    private SymbolState GetState(string streamer) =>
        this.statesByStreamer.GetOrAdd(streamer, static s => new SymbolState(s));

    private void FlushBook(object state)
    {
        try
        {
            var link = this.live;
            if (link == null || link.State != LinkState.Ready)
                return;

            if (this.book.TakeDiff(out var add, out var remove))
            {
                Log.Info($"Subscriptions: +{add.Count} -{remove.Count}");
                _ = SendSafelyAsync(link, add, remove, false);
            }
        }
        catch (Exception ex)
        {
            Log.Info($"Subscription flush failed: {ex.Message}");
        }
    }

    private void OnLiveReady()
    {
        this.liveReadyUtc = DateTime.UtcNow;
        this.health.Reset();
        var link = this.live;
        if (link != null)
            _ = SendSafelyAsync(link, this.book.TakeAll(), null, true);
    }

    private void OnLiveRecovered(DateTime droppedUtc, DateTime backUtc)
    {
        var gap = backUtc - droppedUtc;
        bool reload = gap >= MinGapForReload || this.reloadAfterNextRecovery;
        this.reloadAfterNextRecovery = false;
        Log.Info($"Live feed back after {gap.TotalSeconds:F2}s, chart reload: {(reload ? "yes" : "no")}");
        if (reload)
            this.reloadPending = true;
    }

    private static async Task SendSafelyAsync(DxLinkLink link, List<FeedKey> add, List<FeedKey> remove, bool reset)
    {
        try
        {
            await link.SendSubscriptionAsync(add?.Count > 0 ? add : null, remove?.Count > 0 ? remove : null, reset).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Info($"Subscription send failed: {ex.Message}");
        }
    }

    #endregion Subscriptions

    #region Data path

    /// <summary>Any quote, print or trade, on any symbol, shows the feed is delivering.</summary>
    private void NoteData()
    {
#if TESTHOOKS
        if (this.testMuteCanary)
            return;
#endif
        this.health.OnData(Stopwatch.GetTimestamp());
    }

    public void OnQuote(FeedRow row)
    {
        var state = StateOf(row, this);
        this.NoteData();
        if (state.LastOn && FeedRecorder.On)
            FeedRecorder.TastytradeQuote(state.Streamer, Math.Max(row.BidTime, row.AskTime), row.Bid, row.BidSize, row.Ask, row.AskSize);

        if (!state.QuoteOn || state.IbkrQuotes)
            return;

        // Quote timestamps can be absent on this feed, so fall back to arrival time.
        long timeMs = Math.Max(row.BidTime, row.AskTime);
        long ticks = timeMs > 0 ? ToUtcTicks(timeMs) : row.ArrivalUtcTicks - Volatile.Read(ref this.quoteTimeShiftTicks);
        this.TimedPush(new Quote(state.Id, row.Bid, row.BidSize, row.Ask, row.AskSize, new DateTime(ticks, DateTimeKind.Utc)));
        this.quotesPushed++;
    }

    public void OnPrint(FeedRow row)
    {
        this.NoteData();
#if TESTHOOKS
        if (this.testMutePrints)
            return;
#endif

        if ((row.Flags & EventFlags.Remove) != 0 || row.Sale != SaleKind.New || double.IsNaN(row.Price))
            return;

        var state = StateOf(row, this);

        // A row that isn't charted has tastytrade's tape only for its trades a minute: counted, never shown.
        if (!state.LastOn)
        {
            this.printsSeen = true;
            if (row.Index == 0 || row.Index != state.LastPrintIndex)
            {
                state.LastPrintIndex = row.Index;
                CountTrade(state, row);
            }

            this.MaybePushDayBar(state, row.ArrivalUtcTicks);
            return;
        }

        if (!PrintFilter.Shows(row, state.LastPrice))
        {
            if (row.OffMarket && row.ValidTick)
            {
                // tastytrade calls it valid, but its condition is one IBKR's tape hides. Not seen in the recordings.
                this.validOffMarket++;
                this.lastValidOffMarket = $"{row.Symbol.Name} {row.Price}";
            }
            else if (row.OddLot && !row.OffMarket)
            {
                this.oddLotsTooFar++;
                this.lastTooFar = $"{row.Symbol.Name} {row.Price} against {row.Bid}/{row.Ask}";
            }

            return;
        }

        this.printsSeen = true;
        if (!row.ValidTick)
            this.oddLotsShown++;

        long exchangeTicks = ToUtcTicks(row.Time);
        long delay = row.ArrivalUtcTicks - exchangeTicks;
        Volatile.Write(ref this.lastDelayTicks, delay);
        this.lagPrints = delay - Volatile.Read(ref this.expectedDelayTicks) > LagWarnTicks ? this.lagPrints + 1 : 0;

        if (row.Index != 0 && row.Index == state.LastPrintIndex)
            return;
        state.LastPrintIndex = row.Index;
        CountTrade(state, row);

        // Nasdaq's opening cross is the day's first LULD reference, even when IBKR's copy of it went on the tape first.
        if (row.Opening && row.Exchange == 'Q')
            state.Luld.OnOpeningPrint(row.Price, FeedClock.UtcNowTicks);

        // Overnight prints (code O) aren't on IBKR's SMART tape, so they show whichever tape is on.
        // Late reports can't show IBKR's tape has stopped, so only a fresh print starts its clock.
        if (this.ibkr is { IsMerged: true })
        {
            if (state.Merge.OnTastytradePrint(row.Price, row.Size, row.Time / 1000, row.ArrivalUtcTicks))
                this.EmitPrint(state, row.Price, row.Size, exchangeTicks, row.Aggressor, row.Bid, row.Ask, row.ValidTick, row.Reopening, Venue(row.Exchange), "tt");
        }
        else if (!state.IbkrTape || row.Exchange == 'O')
            this.EmitPrint(state, row.Price, row.Size, exchangeTicks, row.Aggressor, row.Bid, row.Ask, row.ValidTick, row.Reopening, Venue(row.Exchange), "tt");
        else if (delay < FreshPrintTicks)
            state.IbkrTapeWatch.OnExpectedPrint(row.ArrivalUtcTicks);

        this.MaybePushDayBar(state, row.ArrivalUtcTicks);
    }

    public void OnTrade(FeedRow row)
    {
        this.NoteData();
        var state = StateOf(row, this);
        bool volumeRose = row.DayVolume > state.DayVolume;
        if (!double.IsNaN(row.DayVolume))
            state.DayVolume = row.DayVolume;
        if (!double.IsNaN(row.DayTurnover))
            state.DayTurnover = row.DayTurnover;

        // Volume rising with no TimeAndSale at all means prints exist but aren't reaching us.
        if (volumeRose && state.LastOn && !this.printsSeen)
            Interlocked.Increment(ref this.unprintedTrades);

        if (this.fallbackOn && !state.IbkrTape && row.Time > state.LastTradeTimeMs && !double.IsNaN(row.Price))
            this.EmitPrint(state, row.Price, row.Size, ToUtcTicks(row.Time), PrintSide.Undefined, double.NaN, double.NaN, true, false, "", "trade");

        if (row.Time >= state.LastTradeTimeMs && row.Price > 0)
            state.LastTradePrice = row.Price;
        state.LastTradeTimeMs = Math.Max(state.LastTradeTimeMs, row.Time);
        state.TradeTimeCurrent = true;
        this.MaybePushDayBar(state, row.ArrivalUtcTicks);
    }

    public void OnSummary(FeedRow row)
    {
        var state = StateOf(row, this);
        state.Open = row.Open;
        state.High = row.High;
        state.Low = row.Low;
        state.PrevClose = row.PrevClose;
        state.DayClose = row.Close;
        state.NextDayBarTicks = 0;
        this.MaybePushDayBar(state, row.ArrivalUtcTicks);
    }

    public void OnCandle(FeedRow row)
    {
    }

    private static SymbolState StateOf(FeedRow row, TastytradeMarketVendor vendor)
    {
        var symbol = row.Symbol;
        if (symbol.Tag is SymbolState known)
            return known;

        var state = vendor.GetState(symbol.Name);
        symbol.Tag = state;
        return state;
    }

    // Each exchange code's text made once, so a print doesn't allocate one on the way to the chart.
    private static readonly string[] VenueCodes = Enumerable.Range(0, 128).Select(c => c == 0 ? "" : ((char)c).ToString()).ToArray();

    private static string Venue(char exchange) => exchange < VenueCodes.Length ? VenueCodes[exchange] : exchange.ToString();

    private static long ToUtcTicks(long unixMs) => DateTime.UnixEpoch.Ticks + (unixMs * TimeSpan.TicksPerMillisecond);

    /// <summary>
    /// Counts a print toward the row's trades a minute: round lots only (validTick, as a chart's candles count), and
    /// only one made in the last minute, so a report that comes in late doesn't count as a trade now.
    /// </summary>
    private static void CountTrade(SymbolState state, FeedRow row)
    {
        if (row.ValidTick && row.ArrivalUtcTicks - ToUtcTicks(row.Time) < TradeRate.WindowMs * TimeSpan.TicksPerMillisecond)
            state.Trades.OnPrint(Environment.TickCount64);
    }

    /// <summary>On IBKR's receive thread: a print for this symbol's tape.</summary>
    private void OnIbkrPrint(SymbolState state, double price, double size, long utcTicks, double bid, double ask, bool roundLot, bool reopening, string venue) =>
        this.EmitPrint(state, price, size, utcTicks, PrintSide.Undefined, bid, ask, roundLot, reopening, venue, "ibkr");

    /// <param name="venue">Where it traded: tastytrade's exchange code or IBKR's venue, for the feed recorder.</param>
    /// <param name="feed">Which feed it came from, for the feed recorder: tt, ibkr or trade.</param>
    private void EmitPrint(SymbolState state, double price, double size, long exchangeTicks, PrintSide side, double bid, double ask, bool roundLot, bool reopening,
        string venue, string feed)
    {
        // Two feeds write this tape, and the push stays inside the lock so that a print's time
        // and its place in line can't disagree. It's almost always uncontended.
        lock (state)
        {
            var direction = price > state.LastPrice ? TickDirection.Up : price < state.LastPrice ? TickDirection.Down : TickDirection.None;
            state.LastPrice = price;
            state.LastSize = size;

            // Each trade reaches here once, from whichever feed put it on the tape, so the LULD mean counts it once.
            state.Luld.OnTrade(price, FeedClock.UtcNowTicks, roundLot, reopening);

            if (!state.LastOn)
                return;

            // Quantower expects strictly increasing times per symbol.
            long ticks = exchangeTicks > state.LastPrintTicks ? exchangeTicks : state.LastPrintTicks + 1;
            state.LastPrintTicks = ticks;

            // IBKR's quote is the NBBO. tastytrade's is Nasdaq's own, for when IBKR isn't quoting.
            bool hasNbbo = state.IbkrBid > 0 && state.IbkrAsk > 0;
            var place = state.RecentQuotes.Judge(price, hasNbbo ? state.IbkrBid : bid, hasNbbo ? state.IbkrAsk : ask, bid, ask, FeedClock.UtcNowTicks);
            if (FeedRecorder.On)
            {
                FeedRecorder.TapePrint(state.Streamer, (ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerMillisecond, price, size, venue, feed,
                    state.IbkrBid, state.IbkrAsk, bid, ask, place, roundLot, reopening);
            }

            var last = new Last(state.Id, price, size, new DateTime(ticks, DateTimeKind.Utc))
            {
                AggressorFlag = ToAggressor(place, side),
                TickDirection = direction
            };

            // A print has no bid or ask field for a table rule to compare against, and Quantower works
            // out Tick direction itself. Buyer and Seller are otherwise empty for stocks, so they say
            // outright when a print hit outside the quote. Both, for whichever a rule can test.
            if (ToOutsideFlag(place) is { } outside)
            {
                last.Buyer = outside;
                last.Seller = outside;
            }

            this.TimedPush(last);
        }

        Interlocked.Increment(ref this.printsPushed);
    }

    /// <summary>A hand-off into Quantower, timed while StallWatch is on.</summary>
    private void TimedPush(Message message)
    {
        if (!StallWatch.On)
        {
            this.PushMessage(message);
            return;
        }

        long start = Stopwatch.GetTimestamp();
        this.PushMessage(message);
        StallWatch.Note(message switch { Last => "push print", Quote => "push quote", DOMQuote => "push book", _ => "push other" }, start);
    }

    /// <summary>
    /// The tape's color comes from this. tastytrade labels every print BUY or SELL, even though 66-97%
    /// of them hit between its bid and ask, so the label only decides when there's no quote at all.
    /// </summary>
    private static AggressorFlag ToAggressor(PrintPlace place, PrintSide side) => place switch
    {
        PrintPlace.AboveAsk or PrintPlace.AtAsk => AggressorFlag.Buy,
        PrintPlace.BelowBid or PrintPlace.AtBid => AggressorFlag.Sell,
        PrintPlace.Between => AggressorFlag.None,
        _ => side == PrintSide.Buy ? AggressorFlag.Buy : side == PrintSide.Sell ? AggressorFlag.Sell : AggressorFlag.None
    };

    private static string ToOutsideFlag(PrintPlace place) => place switch
    {
        PrintPlace.AboveAsk => "ABOVE",
        PrintPlace.BelowBid => "BELOW",
        _ => null
    };

    private void MaybePushDayBar(SymbolState state, long nowTicks)
    {
        if (!(state.QuoteOn || state.LastOn) || nowTicks < state.NextDayBarTicks)
            return;
        state.NextDayBarTicks = nowTicks + DayBarEveryTicks;
        this.PushDayBar(state, nowTicks);
    }

    private void PushDayBar(SymbolState state, long nowTicks)
    {
        var bar = new DayBar(state.Id, new DateTime(nowTicks, DateTimeKind.Utc));
        if (!double.IsNaN(state.Open))
            bar.Open = state.Open;
        if (!double.IsNaN(state.High))
            bar.High = state.High;
        if (!double.IsNaN(state.Low))
            bar.Low = state.Low;
        if (!double.IsNaN(state.PrevClose))
            bar.PreviousClose = state.PrevClose;
        // In thousands, to the tens (your request, 2026-11-30: 21,280), cut rather than rounded (WatchlistShown).
        if (!double.IsNaN(state.DayVolume))
            bar.Volume = WatchlistShown.VolumeThousands(state.DayVolume);

        if (!double.IsNaN(state.LastPrice))
        {
            bar.Last = state.LastPrice;
            if (!double.IsNaN(state.LastSize))
                bar.LastSize = state.LastSize;

            // Measured from the previous close, so premarket moves show up as they happen, and after the close
            // from the session's own close, as the after-hours gainers list ranks them (DayChange). The per cent in
            // whole numbers, cut rather than rounded (your request, 2026-11-30; WatchlistShown).
            double from = DayChange.Base(new DateTime(nowTicks, DateTimeKind.Utc), state.PrevClose, state.DayClose);
            if (from > 0)
            {
                bar.Change = state.LastPrice - from;
                bar.ChangePercentage = WatchlistShown.ChangePercent(bar.Change / from * 100);
            }
        }

        // Quantower's Free version runs no indicators in a Watchlist, so these go in columns that stocks leave
        // empty: RVOL as the previous settlement, where it reads as a plain number, and the day's dollar volume, in
        // millions (Million), as the quote asset volume. Blank when there's no average yet (VolumeAverages). The float
        // in shares was the open interest until the time-of-day RVOL took that column (2026-11-30); the float shows
        // in Description and Symbol Info.
        var facts = this.floats?.Get(state.Id);

        // RVOL to one decimal, cut rather than rounded (your request, 2026-11-30; WatchlistShown).
        double rvol = RelativeVolumeMath.Ratio(state.DayVolume, this.averages?.Get(state.Streamer) ?? double.NaN);
        if (!double.IsNaN(rvol))
        {
            bar.PrevSettlementPrice = WatchlistShown.Rvol(rvol);
        }

        // Float rotation (your request, 2026-11-29): the day's volume over the float, 1.0 once the whole float has
        // traded, as the average traded price. That's the one symbol field in Quantower's alert variables that stocks
        // leave empty and no other column here uses (the Funding rate column showed a number times 100 with 5 decimals).
        // Blank when the float's unknown or doubtful (FloatFacts.Rotation).
        double rotation = FloatFacts.Rotation(facts, state.DayVolume);
        if (!double.IsNaN(rotation))
            bar.AverageTradedPrice = FloatFacts.RotationShown(rotation);

        if (state.DayTurnover > 0)
            bar.QuoteAssetVolume = Math.Round(state.DayTurnover / Million, 3);

        // Time-of-day RVOL (your request, 2026-11-29): today's volume over what the last 10 sessions had traded by this
        // time of day, as the open interest (your choice, 2026-11-30), which Quantower shows as a whole number, so 2.34
        // reads 2 (seen that day). It was first in the Funding rate column, which shows it times 100 with 5 decimals
        // (2.34000). Blank until IBKR's bars and the daily bars are both in, and early in premarket
        // (RelativeVolumeMath.TimeOfDayRatio).
        var averages = this.averages;
        double todRvol = RelativeVolumeMath.TimeOfDayRatio(state.DayVolume, this.timeOfDay?.Get(state.Streamer),
            day => averages?.DayVolume(state.Streamer, day) ?? double.NaN, new DateTime(nowTicks, DateTimeKind.Utc));
        if (!double.IsNaN(todRvol))
            bar.OpenInterest = Math.Round(todRvol, 2);

        // Trades a minute (your request, 2026-11-29): the round-lot prints on tastytrade's tape in the last 60 seconds, in
        // the Ticks column (your choice over Trades), a whole number. The plugin never filled it before, and Quantower's own
        // count is off. Blank for a row's first 15 seconds (TradeRate). Housekeeping sends the row again each second the
        // number moves (RefreshTradeRates), since a stock that stops trading sends nothing new.
        long trades = state.Trades.PerMinute(Environment.TickCount64);
        if (trades >= 0)
            bar.Ticks = trades;
        Volatile.Write(ref state.TradesShown, trades);

        // During a halt, what the depth's Res row shows (your request, 2026-11-17): the reopening auction's price as
        // the mark price and the seconds until the reopening as the mark size, for the IBKR Halts list. Each blank
        // until known, and the countdown always is for a regulatory halt. The halt's end sends zeros once, in case a
        // blank leaves the last value up (not yet seen either way).
        if (state.IbkrHalted > 0)
        {
            if (state.ResPrice > 0)
            {
                bar.Mark = state.ResPrice;
                state.HaltColumnsShown = true;
            }

            if (IbkrBridge.SecondsToReopening(state) is int left)
            {
                bar.MarkSize = left;
                state.HaltColumnsShown = true;
            }
        }
        else if (state.HaltColumnsShown)
        {
            state.HaltColumnsShown = false;
            bar.Mark = 0;
            bar.MarkSize = 0;
        }

        // Outside a halt, the Mark size column shows the places the stock climbed in the gainers scan over the last 5
        // minutes (ScanRanks): up positive, down negative, a whole number (your choices, 2026-11-19; the Funding rate
        // column first tried showed 5 decimals). Blank before a second scan; 0 once, after it leaves the list, in case
        // a blank leaves the last value up. A halt's countdown takes the column over until the halt ends.
        if (state.IbkrHalted <= 0)
        {
            double climbed = this.gainerRanks.Change(state.Id, nowTicks);
            if (!double.IsNaN(climbed))
            {
                bar.MarkSize = climbed;
                state.ClimbShown = true;
            }
            else if (state.ClimbShown)
            {
                bar.MarkSize = 0;
                state.ClimbShown = false;
            }
        }

        this.PushMessage(bar);
    }

    #endregion Data path

    #region History

    public override HistoryMetadata GetHistoryMetadata(CancellationToken cancellationToken) => new()
    {
        AllowedAggregations = new[] { HistoryAggregation.TIME, HistoryAggregation.TICK },
        AllowedPeriodsHistoryAggregationTime = new[]
        {
            Period.SECOND1, Period.SECOND5, Period.SECOND10, Period.SECOND15, Period.SECOND30,
            Period.MIN1, Period.MIN5, Period.MIN15, Period.MIN30, Period.HOUR1, Period.HOUR4, Period.DAY1, Period.WEEK1, Period.MONTH1
        },
        AllowedHistoryTypesHistoryAggregationTime = new[] { HistoryType.Last },
        AllowedHistoryTypesHistoryAggregationTick = new[] { HistoryType.Last },
        DownloadingStep_Tick = TimeSpan.FromDays(1),

        // Reload from the source each time, so a chart never keeps a gap from a cached copy.
        UseHistoryLocalCache = false
    };

    public override IList<IHistoryItem> LoadHistory(HistoryRequestParameters requestParameters)
    {
        var items = new List<IHistoryItem>();

        // tastytrade has no usable tick history (requests return about a dozen prints), so
        // tick charts start empty and build from live prints.
        if (requestParameters.Aggregation is not HistoryAggregationTime time)
            return items;

        var client = this.history;
        if (client == null)
            return items;

        var id = requestParameters.SymbolId;
        var streamer = this.streamerById.GetValueOrDefault(id, id);
        bool regularHoursBars = UsesRegularHoursBars(time.Period);

        // Only a chart asks for intraday bars (a Watchlist row asks for none), so this stock goes in Top Gainers, and
        // if IBKR won't let you open a position in it, a pop-up says so.
        if (!regularHoursBars)
        {
            this.topGainers.Charted(id);
            IbkrRestrictions.Shared.Charted(id, this.WarnRestricted);
        }

        var from = requestParameters.FromTime;
        var to = requestParameters.ToTime;
        var ct = requestParameters.CancellationToken;

        try
        {
            // Started first and waited for last, so a slow answer from one doesn't hold up the other.
            var bridge = this.ibkr;
            var fromIbkr = bridge == null || regularHoursBars ? null : bridge.LoadBarsAsync(streamer, time.Period, from, to, ct);
            var length = BarLength(time.Period);
            IReadOnlyList<BarRow> bars = client.LoadAsync(streamer + "{" + CandleCode(time.Period, regularHoursBars) + "}", from, to, ct, length).GetAwaiter().GetResult();

            if (fromIbkr != null)
            {
                var better = fromIbkr.GetAwaiter().GetResult();
                if (better.Count > 0)
                    bars = IbkrBars.Overlay(bars, better);
            }

            // Regular-hours candles count only part of the market's volume (SPY showed 20M of
            // 62M one day), while all-hours candles carry the whole-market figure. So daily and
            // longer bars take their prices from the first and their volume from the second.
            Dictionary<long, double> wholeMarketVolume = null;
            if (regularHoursBars)
            {
                var allHours = client.LoadAsync(streamer + "{" + CandleCode(time.Period, false) + "}", from, to, ct, length).GetAwaiter().GetResult();
                wholeMarketVolume = allHours.ToDictionary(b => b.TimeMs, b => b.Volume);
            }

            foreach (var bar in bars)
            {
                double volume = bar.Volume;
                if (wholeMarketVolume != null && wholeMarketVolume.TryGetValue(bar.TimeMs, out double whole))
                    volume = whole;

                items.Add(new HistoryItemBar
                {
                    TicksLeft = ToUtcTicks(bar.TimeMs),
                    Open = bar.Open,
                    High = bar.High,
                    Low = bar.Low,
                    Close = bar.Close,
                    Volume = volume,
                    Ticks = bar.Count
                });
            }
        }
        catch (OperationCanceledException)
        {
            // The chart closed or changed while loading.
        }

        return items;
    }

    /// <summary>Daily and longer bars use regular trading hours, the convention traders expect.</summary>
    /// <summary>How long a bar of the period lasts, at most (a month as 31 days), so the one in progress isn't dropped.</summary>
    private static TimeSpan BarLength(Period period)
    {
        int n = Math.Max(1, period.PeriodMultiplier);
        return period.BasePeriod switch
        {
            BasePeriod.Second => TimeSpan.FromSeconds(n),
            BasePeriod.Minute => TimeSpan.FromMinutes(n),
            BasePeriod.Hour => TimeSpan.FromHours(n),
            BasePeriod.Day => TimeSpan.FromDays(n),
            BasePeriod.Week => TimeSpan.FromDays(7 * n),
            BasePeriod.Month => TimeSpan.FromDays(31 * n),
            BasePeriod.Year => TimeSpan.FromDays(366 * n),
            _ => TimeSpan.Zero,
        };
    }

    private static bool UsesRegularHoursBars(Period period) =>
        period.BasePeriod is BasePeriod.Day or BasePeriod.Week or BasePeriod.Month or BasePeriod.Year;

    private static string CandleCode(Period period, bool regularHoursOnly)
    {
        int n = period.PeriodMultiplier;
        var code = period.BasePeriod switch
        {
            BasePeriod.Second => $"={n}s",
            BasePeriod.Minute => $"={n}m",
            BasePeriod.Hour => $"={n}h",
            BasePeriod.Day => $"={n}d",
            BasePeriod.Week => $"={n}w",
            BasePeriod.Month => $"={n}mo",
            BasePeriod.Year => $"={n}y",
            _ => "=1m"
        };
        return regularHoursOnly ? code + ",tho=true" : code;
    }

    #endregion History

    #region Housekeeping

    private void ApplyLevel(QuoteToken token)
    {
        bool realTime = token.IsRealTime;
        Volatile.Write(ref this.quoteTimeShiftTicks, realTime ? 0 : DelayedFeedTicks);
        Volatile.Write(ref this.expectedDelayTicks, realTime ? 0 : DelayedFeedTicks);
    }

    /// <summary>Test builds only: while this file exists, act as if the network is down.</summary>
    [Conditional("TESTHOOKS")]
    private static void ThrowIfTestOutage()
    {
#if TESTHOOKS
        if (File.Exists(Path.Combine(Log.AppDir, "test-block")))
            throw new HttpRequestException("test outage");
#endif
    }

    private QuoteToken GetStartupToken(CancellationToken ct)
    {
        // Reusing a real-time token keeps a reconnect fast and independent of the REST API.
        // A delayed one is always replaced, so a newly funded account upgrades on reconnect.
        var token = sharedToken;
        if (token is { IsRealTime: true } && DateTime.UtcNow - token.FetchedUtc < TokenMaxAge)
            return token;

        token = this.api.GetQuoteTokenAsync(ct).GetAwaiter().GetResult();
        sharedToken = token;
        return token;
    }

    private async Task<QuoteToken> GetTokenAsync(bool forceNew, CancellationToken ct)
    {
        ThrowIfTestOutage();
        await this.tokenGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var token = this.currentToken;
            if (!forceNew && token != null && DateTime.UtcNow - token.FetchedUtc < TokenMaxAge)
                return token;

            if (forceNew && token != null)
            {
                // A refused token mustn't come back through the copy kept for the next connection (GetStartupToken),
                // as it did after 2026-11-19 20:26, if minting a new one fails. How old it was, and whether tastytrade
                // hands back the same one, say whether its tokens die on their own clock rather than ours.
                if (sharedToken?.Token == token.Token)
                    sharedToken = null;
                Log.Info($"Asking for a new quote token; the last was fetched {(DateTime.UtcNow - token.FetchedUtc).TotalHours:F1} h ago");
            }

            var fresh = await this.api.GetQuoteTokenAsync(ct).ConfigureAwait(false);
            if (forceNew && token != null && fresh.Token == token.Token)
                Log.Info("tastytrade returned the same quote token");
            if (token != null && fresh.Level != token.Level)
                this.PushMessage(MessageDealTicket.CreateInfoDealTicket(Header, $"Feed level changed from {token.Level} to {fresh.Level}."));

            this.ApplyLevel(fresh);
            this.currentToken = fresh;
            sharedToken = fresh;
            return fresh;
        }
        finally
        {
            this.tokenGate.Release();
        }
    }

    private void Housekeeping(object state)
    {
        try
        {
            var link = this.live;
            if (link == null)
                return;

#if TESTHOOKS
            var trigger = Path.Combine(Log.AppDir, "test-drop");
            if (File.Exists(trigger))
            {
                File.Delete(trigger);
                link.ForceReconnect("test hook");
            }

            // While this file exists, act as if the canary went silent, with a short limit.
            bool muted = File.Exists(Path.Combine(Log.AppDir, "test-stale"));
            this.testMuteCanary = muted;
            this.health.LimitOverride = muted ? TimeSpan.FromSeconds(5) : null;

            // While this file exists, act as if TimeAndSale isn't being served.
            this.testMutePrints = File.Exists(Path.Combine(Log.AppDir, "test-no-prints"));
#endif

            if (FeedHealth.SilenceLimit(DateTime.UtcNow) != null && !StayAwake.Renew() && !this.stayAwakeRefusalLogged)
            {
                this.stayAwakeRefusalLogged = true;
                Log.Info("Windows refused the request to stay awake");
            }

            this.CheckHealth(link);
            this.ibkr?.CheckHealth();
            this.CheckFallback();
            this.CheckLag();
            this.CheckToken(link);
            this.WantAverages();
            this.RefreshTradeRates();
            this.RefreshSymbolInfo();
            this.WriteStats(link);
        }
        catch (Exception ex)
        {
            // An exception escaping a timer callback would take Quantower down with it.
            Log.Info($"Housekeeping failed: {ex}");
        }
    }

    /// <summary>The canary is expected to be silent when markets are shut, so no alarm then.</summary>
    private static void RaiseAlarm(string why)
    {
        if (FeedHealth.SilenceLimit(DateTime.UtcNow) != null)
            FeedAlarm.Raise(why);
    }

    private void CheckHealth(DxLinkLink link)
    {
        var utcNow = DateTime.UtcNow;

        // A reconnect proves nothing by itself, so only a real quote gives the all-clear.
        // The notice is static because a reconnect can hand over to a new vendor instance.
        if (this.health.DataSeen > this.dataSeenAtStale)
        {
            FeedAlarm.Clear();
            if (staleNoticeOpen)
            {
                staleNoticeOpen = false;
                Log.Info("Feed recovered");
                this.PushMessage(MessageDealTicket.CreateInfoDealTicket(Header, "Feed recovered: data is flowing again."));
            }
        }

        if (link.State != LinkState.Ready)
        {
            if (this.linkDownSinceUtc == default)
                this.linkDownSinceUtc = utcNow;

            if (utcNow - this.linkDownSinceUtc >= LinkDownAlarmAfter)
            {
                this.dataSeenAtStale = this.health.DataSeen;
                RaiseAlarm($"live link down: {link.LastProblem}");
            }

            return;
        }

        this.linkDownSinceUtc = default;

        // Still silent after the all-clear check above means it's still a problem.
        if (staleNoticeOpen && FeedHealth.SilenceLimit(utcNow) != null)
            FeedAlarm.KeepAlive();

        long now = Stopwatch.GetTimestamp();
        switch (this.health.Evaluate(utcNow, now))
        {
            case HealthChange.WentStale:
                var age = this.health.Silence(now).TotalSeconds;
                Log.Info($"Feed stale: no data at all for {age:F0}s");
                this.dataSeenAtStale = this.health.DataSeen;
                RaiseAlarm($"no data for {age:F0}s");
                if (!staleNoticeOpen)
                {
                    staleNoticeOpen = true;
                    this.PushMessage(MessageDealTicket.CreateRefuseDealTicket(Header, $"FEED STALE: no tastytrade data at all for {age:F0} seconds. Don't trust these prices."));
                }

                break;
            case HealthChange.NeedsReconnect:
                // The socket itself may come back fast, but data has been missing for a while.
                this.reloadAfterNextRecovery = true;
                link.ForceReconnect("feed stale");
                break;
        }
    }

    private void CheckFallback()
    {
        if (!this.fallbackOn && !this.printsSeen && DateTime.UtcNow - this.liveReadyUtc > FallbackGrace && Volatile.Read(ref this.unprintedTrades) >= UnprintedTradesForFallback)
        {
            this.fallbackOn = true;
            Log.Info("TimeAndSale isn't arriving; using Trade events for prints");
            this.PushMessage(MessageDealTicket.CreateRefuseDealTicket(
                Header,
                "TimeAndSale isn't being served, so prints now come from Trade events. Trade can miss extended-hours prints: the tape may be empty or stale premarket."));
        }
        else if (this.fallbackOn && this.printsSeen)
        {
            this.fallbackOn = false;
            Interlocked.Exchange(ref this.unprintedTrades, 0);
            Log.Info("TimeAndSale is arriving again");
            this.PushMessage(MessageDealTicket.CreateInfoDealTicket(Header, "TimeAndSale is back: prints are coming from the full tape again."));
        }
    }

    private void CheckLag()
    {
        bool lagging = Volatile.Read(ref this.lagPrints) >= LagPrintsToWarn;
        if (lagging && !this.lagWarned)
        {
            this.lagWarned = true;
            var seconds = TimeSpan.FromTicks(Volatile.Read(ref this.lastDelayTicks) - Volatile.Read(ref this.expectedDelayTicks)).TotalSeconds;
            Log.Info($"Prints lagging by {seconds:F1}s");
            FeedAlarm.PlayWarning();
            this.PushMessage(MessageDealTicket.CreateRefuseDealTicket(
                Header,
                $"FEED LAGGING: prints are arriving {seconds:F1} seconds behind exchange time. If your PC clock is off, this can be a false alarm."));
        }
        else if (!lagging && this.lagWarned)
        {
            this.lagWarned = false;
            Log.Info("Prints caught up");
            FeedAlarm.PlayAllClear();
            this.PushMessage(MessageDealTicket.CreateInfoDealTicket(Header, "Prints have caught up with exchange time."));
        }
    }

    private void CheckToken(DxLinkLink link)
    {
        var token = this.currentToken;
        if (this.refreshingToken || token == null || DateTime.UtcNow - token.FetchedUtc < TokenMaxAge)
            return;

        this.refreshingToken = true;
        _ = Task.Run(async () =>
        {
            try
            {
                var fresh = await this.GetTokenAsync(true, this.lifetime.Token).ConfigureAwait(false);
                await link.ReauthorizeAsync(fresh).ConfigureAwait(false);
                Log.Info("Quote token refreshed");
            }
            catch (Exception ex)
            {
                // The socket is still fine. If the old token lapses the link reconnects with a new one.
                Log.Info($"Quote token refresh failed: {ex.Message}");
            }
            finally
            {
                this.refreshingToken = false;
            }
        });
    }

    /// <summary>
    /// Once a minute, for every symbol on screen: a new Eastern day needs a new average and time-of-day shape, a load
    /// that failed gets another try, and IBKR may be back. One that's already in for today costs a lookup.
    /// </summary>
    private void WantAverages()
    {
        var now = DateTime.UtcNow;
        if (this.averages == null || now < this.nextAveragesUtc)
            return;
        this.nextAveragesUtc = now.AddMinutes(1);

        foreach (var state in this.statesByStreamer.Values)
        {
            if (state.QuoteOn)
                this.WantVolumes(state.Streamer);
        }
    }

    /// <summary>
    /// Each second: a row whose trades a minute have moved goes out again. Prints falling out of the minute change the
    /// number with nothing arriving, and a stock that stops trading sends nothing that would push its row.
    /// </summary>
    private void RefreshTradeRates()
    {
        long nowMs = Environment.TickCount64;
        foreach (var state in this.statesByStreamer.Values)
        {
            long trades = state.Trades.PerMinute(nowMs);
            if (trades >= 0 && trades != Volatile.Read(ref state.TradesShown))
                this.PushDayBarNow(state.Streamer);
        }
    }

    /// <summary>RVOL's daily average, and the time-of-day RVOL's intraday shape while IBKR is answering.</summary>
    private void WantVolumes(string streamer)
    {
        this.averages?.Want(streamer);
        if (this.ibkr is { IsLive: true })
            this.timeOfDay?.Want(streamer);
    }

    private void WriteStats(DxLinkLink link)
    {
        var now = DateTime.UtcNow;
        if (now < this.nextStatsUtc)
            return;
        this.nextStatsUtc = now.AddMinutes(1);

        long quotes = Volatile.Read(ref this.quotesPushed);
        long prints = Volatile.Read(ref this.printsPushed);
        long oddLots = Interlocked.Exchange(ref this.oddLotsShown, 0);
        long tooFar = Interlocked.Exchange(ref this.oddLotsTooFar, 0);
        var tooFarSample = this.lastTooFar;
        this.lastTooFar = null;
        if (tooFarSample != null)
            Log.Info($"Odd lots off the tape for being too far from the quote: {tooFar}, last was {tooFarSample}");

        long offMarket = Interlocked.Exchange(ref this.validOffMarket, 0);
        var offMarketSample = this.lastValidOffMarket;
        this.lastValidOffMarket = null;
        if (offMarketSample != null)
            Log.Info($"Valid prints off the tape for an off-market condition: {offMarket}, last was {offMarketSample}");

        Log.Info(
            $"stats 60s: quotes={quotes - this.lastQuotes} prints={prints - this.lastPrints} oddLots={oddLots} frames={link.TakeFrameCount()} " +
            $"maxFrameHandleUs={link.TakeMaxHandleMicros()} lastPrintDelayMs={TimeSpan.FromTicks(Volatile.Read(ref this.lastDelayTicks)).TotalMilliseconds:F0} " +
            $"silenceS={this.health.Silence(Stopwatch.GetTimestamp()).TotalSeconds:F1} level={this.currentToken?.Level} " +
            $"clockAheadMs={FeedClock.AheadOfPcMs:F0}");
        this.lastQuotes = quotes;
        this.lastPrints = prints;
        if (StallWatch.TakeSummary() is { } stalls)
            Log.Info(stalls);
    }

    private static DateTime QuantowerClock() => Core.Instance.TimeUtils.DateTimeUtcNow;

    /// <summary>The clock is read on every frame and print, so its cost goes in the log once.</summary>
    private static double MeasureClockReadNs()
    {
        const int Reads = 10_000;
        long sum = 0;
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < Reads; i++)
            sum += FeedClock.UtcNowTicks & 1;
        double ns = (Stopwatch.GetTimestamp() - start) * 1e9 / Stopwatch.Frequency / Reads;
        return sum < 0 ? 0 : ns;
    }

    private void StopFeed()
    {
        this.housekeepingTimer?.Dispose();
        this.housekeepingTimer = null;
        this.flushTimer?.Dispose();
        this.flushTimer = null;
        this.lifetime?.Cancel();

        // The Gateway connection itself stays open for whichever vendor comes next.
        this.ibkr?.Stop();
        this.ibkr = null;
        this.floats?.Dispose();
        this.floats = null;
        this.countries?.Dispose();
        this.countries = null;
        IbkrRestrictions.Shared.SectorKnown -= this.OnSectorKnown;
        this.splits?.Dispose();
        this.splits = null;
        this.offerings?.Dispose();
        this.offerings = null;
        this.averages?.Dispose();
        this.averages = null;
        this.timeOfDay?.Dispose();
        this.timeOfDay = null;

        var link = this.live;
        this.live = null;
        var client = this.history;
        this.history = null;

        if (link != null)
        {
            link.Ready -= this.OnLiveReady;
            link.Recovered -= this.OnLiveRecovered;
            StopQuietly(link.StopAsync);
        }

        if (client != null)
            StopQuietly(client.StopAsync);
        StopQuietly(() => VolumeAtPriceFeed.Shared.StopAsync(this));

        this.api?.Dispose();
        this.api = null;
    }

    private static void StopQuietly(Func<Task> stop)
    {
        // A failure stopping one socket must not leave the other one running.
        try
        {
            stop().Wait(TimeSpan.FromSeconds(3));
        }
        catch (AggregateException ex)
        {
            Log.Info($"Stopping the feed: {ex.GetBaseException().Message}");
        }
    }

    #endregion Housekeeping
}
