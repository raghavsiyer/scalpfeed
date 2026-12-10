// Tests the plugin's feed core without Quantower. Read-only.
//   ScalpFeedHarness parse <capture.jsonl>
//   ScalpFeedHarness rest <symbol> <search text>
//   ScalpFeedHarness history <symbol>
//   ScalpFeedHarness live <symbols,comma,separated> <seconds>

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ScalpFeedIndicators;
using ScalpFeedVendor.Feed;

Log.FilePath = Path.Combine(Log.AppDir, "harness.log");
Log.Echo = true;

var api = new Func<TastytradeApi>(() => new TastytradeApi(Path.Combine(Log.AppDir, "tastytrade.json")));
int failures = 0;

void Check(bool ok, string what)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}");
    if (!ok)
        failures++;
}

switch (args[0])
{
    case "parse":
        RunParse(args[1]);
        break;
    case "rest":
        await RunRest(args[1], args[2]);
        break;
    case "history":
        await RunHistory(args[1]);
        break;
    case "todaybar":
        await RunTodayBar(args.Length > 1 ? args[1] : "SPY");
        break;
    case "live":
        await RunLive(args[1].Split(','), int.Parse(args[2]));
        break;
    case "stoptest":
        await RunStopTest();
        break;
    case "dayvol":
        await RunDayVolume(args[1].Split(','));
        break;
    case "crosstest":
        await RunCrossTest();
        break;
    case "restquote":
        await RunRestQuote(args[1], int.Parse(args[2]));
        break;
    case "ibkr":
        await RunIbkr(int.Parse(args[1]));
        break;
    case "ibkrrows":
        await RunIbkrRows(int.Parse(args[1]), int.Parse(args[2]), args[3..]);
        break;
    case "positions":
        await RunPositions(int.Parse(args[1]));
        break;
    case "raw":
        using (var rawClient = api())
            Console.WriteLine(Log.Scrub(await rawClient.GetRawAsync(args[1], CancellationToken.None)));
        break;
    case "dayrange":
        await RunDayRange(args[1].Split(','));
        break;
    case "ibkrbook":
        await RunIbkrBook(int.Parse(args[1]), args[2], args.Length > 3 ? int.Parse(args[3]) : 8);
        break;
    case "ibkrtape":
        await RunIbkrTape(int.Parse(args[1]), int.Parse(args[2]), args[3..]);
        break;
    case "ibkrslots":
        await RunIbkrSlots(int.Parse(args[1]), args[2..]);
        break;
    case "ibkrswitch":
        await RunIbkrSwitch(int.Parse(args[1]), args[2..]);
        break;
    case "connectretry":
        await RunConnectRetry();
        break;
    case "depthpacing":
        await RunDepthPacing();
        break;
    case "venuetops":
        await RunVenueTops();
        break;
    case "feedclock":
        await RunFeedClock();
        break;
    case "stallwatch":
        await RunStallWatch();
        break;
    case "luld":
        await RunLuld();
        break;
    case "hotkey":
        await RunHotkey();
        break;
    case "trader":
        await RunTrader();
        break;
    case "health":
        RunHealth();
        break;
    case "sessionvwap":
        RunSessionVwap(args.Length > 1 ? args[1] : null);
        break;
    case "tapewatch":
        await RunTapeWatch();
        break;
    case "stayawake":
        Check(StayAwake.Renew(), "Windows accepts the stay-awake request");
        break;
    case "tapemerge":
        RunTapeMerge();
        break;
    case "pricebands":
        var usual = PriceBands.ForDisplay([new TickBand(1.0, 0.0001), new TickBand(double.PositiveInfinity, 0.01)]);
        Check(usual.Count == 3 && usual[0] == (0.0, 0.10, 0.0001, 4) && usual[1] == (0.10, 1.0, 0.001, 3) && usual[2] == (1.0, double.PositiveInfinity, 0.01, 2),
            $"4 decimals under 10 cents, 3 to a dollar with a $0.001 tick, 2 from a dollar up ({string.Join(" ", usual)})");
        Check(PriceBands.ForDisplay([]).SequenceEqual(usual), "a lookup with no tick sizes gets the same bands");
        var across = PriceBands.ForDisplay([new TickBand(double.PositiveInfinity, 0.01)]);
        Check(across.Count == 3 && across[0] == (0.0, 0.10, 0.01, 4) && across[1] == (0.10, 1.0, 0.01, 3) && across[2] == (1.0, double.PositiveInfinity, 0.01, 2), "one band across both lines splits at each, keeping its tick size");
        var several = PriceBands.ForDisplay([new TickBand(0.05, 0.0001), new TickBand(0.5, 0.0005), new TickBand(1.0, 0.001), new TickBand(10.0, 0.01), new TickBand(double.PositiveInfinity, 0.05)]);
        Check(several.Select(b => b.Decimals).SequenceEqual(new[] { 4, 4, 3, 3, 2, 2 }) && several.Select(b => b.TickSize).SequenceEqual(new[] { 0.0001, 0.0005, 0.001, 0.001, 0.01, 0.05 }),
            $"several bands keep their tick sizes where the decimals can write them, and the one across 10 cents splits ({string.Join(" ", several)})");
        Check(PriceBands.ForDisplay([new TickBand(1.0, 0.0025), new TickBand(double.PositiveInfinity, 0.005)]).Select(b => b.TickSize).SequenceEqual(new[] { 0.0025, 0.003, 0.01 }), "a tick too fine for its decimals goes up to the next they can write");
        Check(new[] { usual, across, several }.All(list => list.All(b => b.Decimals >= PriceBands.DecimalsOf(b.TickSize))),
            "no band writes fewer decimals than its tick size needs (Quantower recursed forever on 3 decimals with a $0.0001 tick)");
        // Two steps of one tick from any price, on the tick or off it, each rounded to the band's decimals either way,
        // must each move: a step that rounds back to where it was is what Quantower never got out of. From a price off
        // the tick the first can move (0.7135 to 0.714) where the second can't.
        static bool Moves(double price, double tick, int decimals) => new[] { MidpointRounding.ToEven, MidpointRounding.AwayFromZero }.All(mode => new[] { (decimal)tick, -(decimal)tick }.All(step =>
        {
            decimal from = (decimal)price, one = Math.Round(from + step, decimals, mode), two = Math.Round(one + step, decimals, mode);
            return step > 0 ? one > from && two > one : one < from && two < one;
        }));
        Check(Enumerable.Range(1, 19_999).Select(n => n / 10_000.0).All(p => { var b = usual.First(b => p < b.High); return Moves(p, b.TickSize, b.Decimals); }), "one-tick steps always move, from every $0.0001 price to $2");
        Check(!Enumerable.Range(1000, 9000).Any(n => Moves(n / 10_000.0, 0.0001, 3)), "where with 3 decimals and the $0.0001 tick, as before 11-23, they get stuck from every price between 10 cents and a dollar");
        Check(PriceBands.DecimalsOf(0.0001) == 4 && PriceBands.DecimalsOf(0.0005) == 4 && PriceBands.DecimalsOf(0.001) == 3 && PriceBands.DecimalsOf(0.01) == 2 && PriceBands.DecimalsOf(0.05) == 2 && PriceBands.DecimalsOf(1) == 0,
            "tick sizes' decimals are counted exactly");
        Check(several.Zip(several.Skip(1)).All(p => p.First.High == p.Second.Low) && several[0].Low == 0, "the bands run on from 0 with no gaps or overlaps");
        Check(PriceBands.ForDisplay([new TickBand(0.10, 0.0001), new TickBand(double.PositiveInfinity, 0.01)]).Select(b => b.Decimals).SequenceEqual(new[] { 4, 3, 2 }), "a band ending exactly at 10 cents isn't split into an empty piece");
        Check(DepthSizes.ToHundreds(2870) == 28 && DepthSizes.ToHundreds(100) == 1 && DepthSizes.ToHundreds(199) == 1, "depth sizes truncate to hundreds");
        Check(Enumerable.Range(1, 100000).All(n => DepthSizes.ToHundreds(n * 100) == n), "every whole hundred comes out exact");
        Check(!DepthSizes.Shows(100, 2.55, 2.57, 2.57) && !DepthSizes.Shows(99, 2.55, 2.57, 2.57), "behind the best price, 100 shares or fewer don't show");
        Check(DepthSizes.Shows(101, 2.55, 2.57, 2.57) && DepthSizes.ToHundreds(101) == 1, "101 shares shows anywhere, as 1");
        Check(DepthSizes.Shows(100, 2.57, 2.57, 2.57), "100 shares at the best price shows");
        Check(DepthSizes.Shows(100, 2.57, 2.57, 2.56) && DepthSizes.Shows(100, 2.56, 2.57, 2.56), "the book's best and the quote's price both count, when they differ");
        Check(DepthSizes.Shows(85, 342.00, 342.00, 342.00) && DepthSizes.ToHundreds(85) == 1, "85 shares at the best price shows, reading 1, not 0");
        Check(!DepthSizes.Shows(0, 2.57, 2.57, 2.57), "an empty row never shows");
        Check(DepthSizes.Shows(100, 2.57, 2.57, double.NaN), "with no quote, the book's best still shows");
        Check(!DepthSizes.Shows(500, 2.55, 2.57, 2.57, "NSDQ") && !DepthSizes.Shows(200, 2.55, 2.57, 2.57, "NSDQ"), "behind the best price, Nasdaq's own rows of 500 shares or fewer don't show");
        Check(DepthSizes.Shows(501, 2.55, 2.57, 2.57, "NSDQ") && DepthSizes.ToHundreds(501) == 5, "501 shares on Nasdaq shows behind the best, as 5");
        Check(DepthSizes.Shows(300, 2.57, 2.57, 2.57, "NSDQ") && DepthSizes.Shows(300, 2.56, 2.57, 2.56, "NSDQ"), "Nasdaq's rows at the best price, book's or quote's, show at any size");
        Check(DepthSizes.Shows(200, 2.55, 2.57, 2.57, "TSSM") && DepthSizes.Shows(200, 2.55, 2.57, 2.57, "BATS") && !DepthSizes.Shows(100, 2.55, 2.57, 2.57, "MLCO"),
            "market makers and other venues keep the 100-share line");
        Check(DepthSizes.Shows(200, 2.55, 2.57, 2.57, "NSDQ", 2.55) && !DepthSizes.Shows(500, 2.54, 2.57, 2.57, "NSDQ", 2.55),
            "Nasdaq's own top row shows at any size behind the best price (your choice, 11-30); its rows behind that keep the 500-share line");
        Check(DepthSizes.Shows(100, 2.50, 2.57, 2.57, "MLCO", 2.50) && DepthSizes.Shows(85, 2.56, 2.57, 2.57, "ARCA", 2.56) && !DepthSizes.Shows(100, 2.55, 2.57, 2.57, "ARCA", 2.56),
            "so does every venue's and market maker's top row; the rows behind it keep the 100-share line");
        Check(!DepthSizes.Shows(0, 2.55, 2.57, 2.57, "NSDQ", 2.55), "an empty top row still doesn't show");
        var tops = new Dictionary<string, double>();
        DepthSizes.VenueBests([new IbkrDepthRow(2.57, 300, "ARCA"), new IbkrDepthRow(2.56, 200, "NSDQ"), new IbkrDepthRow(2.55, 600, "NSDQ"), new IbkrDepthRow(2.58, 0, "NSDQ"), new IbkrDepthRow(2.54, 100, "MLCO")], true, tops);
        Check(tops.Count == 3 && tops["NSDQ"] == 2.56 && tops["ARCA"] == 2.57 && tops["MLCO"] == 2.54, $"each venue's top bid is its highest with shares; an empty row doesn't count ({string.Join(", ", tops)})");
        DepthSizes.VenueBests([new IbkrDepthRow(2.60, 100, "NSDQ"), new IbkrDepthRow(2.59, 400, "NSDQ"), new IbkrDepthRow(2.61, 100, null)], false, tops);
        Check(tops.Count == 2 && tops["NSDQ"] == 2.59 && tops[""] == 2.61, "and its top ask its lowest, starting afresh; a row with no venue counts as one venue");
        Check(DepthSizes.InRange(1.80, 2.00, 2.00, true) && !DepthSizes.InRange(1.79, 2.00, 2.00, true), "a bid exactly 10% under the best bid shows, and one past it doesn't");
        Check(DepthSizes.InRange(2.20, 2.00, 2.00, false) && !DepthSizes.InRange(2.21, 2.00, 2.00, false), "an ask exactly 10% over the best ask shows, and one past it doesn't");
        Check(DepthSizes.InRange(0.2322, 0.2580, 0.2580, true) && !DepthSizes.InRange(0.2321, 0.2580, 0.2580, true) && DepthSizes.InRange(0.2838, 0.2580, 0.2580, false) && !DepthSizes.InRange(0.2839, 0.2580, 0.2580, false), "the same in $0.0001 steps");
        Check(DepthSizes.InRange(2.00, 2.00, 2.00, true) && DepthSizes.InRange(3.00, 3.00, 3.00, false) && DepthSizes.InRange(2.90, 3.00, 3.00, false), "each side goes by its own best, so with bid 2 and ask 3 both still show");
        Check(DepthSizes.InRange(2.50, 2.00, 2.00, true) && DepthSizes.InRange(1.50, 2.00, 2.00, false), "a price better than the best is never out of range");
        Check(DepthSizes.InRange(1.70, 2.00, 1.70, true) && DepthSizes.InRange(2.40, 2.00, 2.40, false), "a row at the quote's price shows though the book's best is over 10% away");
        Check(DepthSizes.InRange(1.00, double.NaN, double.NaN, true) && DepthSizes.InRange(9.00, 0, double.NaN, false), "with no best price nothing is cut");
        Check(Enumerable.Range(1000, 90_000).All(n => DepthSizes.InRange(n / 10_000.0 * 0.9, n / 10_000.0, double.NaN, true) && DepthSizes.InRange(n / 10_000.0 * 1.1, n / 10_000.0, double.NaN, false)), "rounding never cuts a row exactly at 10%, from 10 cents to $10");
        var depthRows = new List<IbkrDepthRow> { new(2.55, 100, "A"), new(2.57, 100, "B"), new(2.56, 300, "C") };
        Check(DepthSizes.Best(depthRows, true) == 2.57 && DepthSizes.Best(depthRows, false) == 2.55 && double.IsNaN(DepthSizes.Best(new List<IbkrDepthRow>(), true)), "the best price is found on each side");
        break;
    case "printplace":
        Check(PrintPlaces.Of(2.74, 2.70, 2.73) == PrintPlace.AboveAsk, "above the ask");
        Check(PrintPlaces.Of(2.73, 2.70, 2.73) == PrintPlace.AtAsk, "at the ask");
        Check(PrintPlaces.Of(2.7188, 2.70, 2.73) == PrintPlace.Between, "between, including a sub-penny price");
        Check(PrintPlaces.Of(2.70, 2.70, 2.73) == PrintPlace.AtBid, "at the bid");
        Check(PrintPlaces.Of(2.69, 2.70, 2.73) == PrintPlace.BelowBid, "below the bid");
        Check(PrintPlaces.Of(2.70, double.NaN, double.NaN) == PrintPlace.Unknown, "no quote yet is unknown");
        Check(PrintPlaces.Of(2.70, -1, 2.73) == PrintPlace.Unknown && PrintPlaces.Of(2.70, 2.69, -1) == PrintPlace.Unknown, "a side with no market is unknown");
        Check(PrintPlaces.Of(2.70, 2.70, 2.70) == PrintPlace.AtAsk, "a locked market counts as at the ask");

        long tick = TimeSpan.TicksPerMillisecond;
        var window = new QuoteWindow();
        long now = 1_000_000 * tick;
        window.Add(2.70, 2.73, now - (5000 * tick));
        Check(window.Judge(2.74, 2.70, 2.73, double.NaN, double.NaN, now) == PrintPlace.AboveAsk, "beyond the NBBO, with nothing else to say otherwise, is above the ask");
        Check(window.Judge(2.69, 2.70, 2.73, double.NaN, double.NaN, now) == PrintPlace.BelowBid, "and below the bid likewise");
        Check(window.Judge(2.74, 2.70, 2.73, 2.60, 2.80, now) == PrintPlace.AtAsk, "not beyond its own quote means only at the ask");
        Check(window.Judge(2.69, 2.70, 2.73, 2.60, 2.80, now) == PrintPlace.AtBid, "and only at the bid");
        Check(window.Judge(2.74, 2.70, 2.73, 2.60, 2.73, now) == PrintPlace.AboveAsk, "beyond its own quote as well is above the ask");

        window = new QuoteWindow();
        window.Add(2.72, 2.75, now - (500 * tick));
        window.Add(2.70, 2.73, now - (100 * tick));
        Check(window.Judge(2.74, 2.70, 2.73, double.NaN, double.NaN, now) == PrintPlace.AtAsk, "an ask of the last moment that covers it means at the ask");
        Check(window.Judge(2.76, 2.70, 2.73, double.NaN, double.NaN, now) == PrintPlace.AboveAsk, "beyond every ask of the last moment is above the ask");
        window = new QuoteWindow();
        window.Add(2.68, 2.72, now - (500 * tick));
        window.Add(2.70, 2.73, now - (100 * tick));
        Check(window.Judge(2.69, 2.70, 2.73, double.NaN, double.NaN, now) == PrintPlace.AtBid, "a bid of the last moment that covers it means at the bid");
        Check(window.Judge(2.67, 2.70, 2.73, double.NaN, double.NaN, now) == PrintPlace.BelowBid, "beyond every bid of the last moment is below the bid");

        window = new QuoteWindow();
        window.Add(2.72, 2.75, now - (2000 * tick));
        window.Add(2.70, 2.73, now - (1500 * tick));
        Check(window.Judge(2.74, 2.70, 2.73, double.NaN, double.NaN, now) == PrintPlace.AboveAsk, "an old quote no longer counts, though the one still standing does");
        window = new QuoteWindow();
        window.Add(-1, -1, now);
        Check(window.Judge(2.74, -1, -1, double.NaN, double.NaN, now) == PrintPlace.Unknown, "a halt stays unknown");
        break;
    case "mergereplay":
        RunMergeReplay(args[1], args[2]);
        break;
    case "ibkrbars":
        await RunIbkrBars();
        break;
    case "ibkrbarslive":
        await RunIbkrBarsLive(int.Parse(args[1]), args[2]);
        break;
    case "ibkrbarsdump":
        await RunIbkrBarsDump(int.Parse(args[1]), args[2], args[3], args[4], args[5]);
        break;
    case "tnsmatrix":
        await RunTnsMatrix(args[1], int.Parse(args[2]), args.Length > 3 && args[3] == "delayed");
        break;
    case "refused":
        await RunRefusedCredentials();
        break;
    case "tokenrefused":
        await RunTokenRefused();
        break;
    case "printfilter":
        RunPrintFilter(args[1..]);
        break;
    case "ownorders":
        RunOwnOrders();
        break;
    case "scope":
        await RunScope(args[1]);
        break;
    case "alarm":
        await RunAlarmTest();
        break;
    case "float":
        await RunFloat();
        break;
    case "country":
        await RunCountry();
        break;
    case "zoomlimit":
        RunZoomLimit();
        break;
    case "logscale":
        RunLogScale();
        break;
    case "vpoc":
        await RunVpoc();
        break;
    case "vpoclive":
        await RunVpocLive(args[1].Split(','));
        break;
    case "vpocmarketlive":
        await RunVpocMarketLive(int.Parse(args[1]), args[2].Split(','));
        break;
    case "fixedprofile":
        RunFixedProfile();
        break;
    case "macdv":
        RunMacdV();
        break;
    case "held":
        RunHeld();
        break;
    case "splits":
        await RunSplits(args.Length > 1 ? args[1] : null);
        break;
    case "offerings":
        await RunOfferings(args.Length > 1 ? args[1] : null);
        break;
    case "charted":
        RunCharted();
        break;
    case "ranks":
        RunRanks();
        break;
    case "traderate":
        RunTradeRate();
        break;
    case "competing":
        await RunCompetingRetry();
        break;
    case "feedrecord":
        RunFeedRecord();
        break;
    case "depthladder":
        RunDepthLadder();
        break;
    case "tape":
        RunTape();
        break;
    case "rvol":
        await RunRvol(args[1..]);
        break;
    case "daychange":
        RunDayChange();
        break;
    case "scan":
        await RunScan(args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 0, args.Length > 2 ? args[2] : null);
        break;
    case "searchfilter":
        RunSearchFilter();
        break;
    case "restrictions":
        await RunRestrictions(args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 0);
        break;
}

Console.WriteLine(failures == 0 ? "\nALL CHECKS PASSED" : $"\n{failures} CHECK(S) FAILED");
return failures == 0 ? 0 : 1;

// IBKR's top gainers scanner against the stand-in, then, given a port, on the real Gateway (read-only).
async Task RunScan(int port, string liveCode)
{
    Check(IbkrScan.From(JsonNode.Parse("false")) == null && IbkrScan.From(null) == new IbkrScan(), "topGainers in ibkr.json: false turns it off, and it's on by default");
    var custom = IbkrScan.From(JsonNode.Parse("""{"priceAbove":1,"priceBelow":20,"volumeAbove":100000}"""));
    Check(custom == new IbkrScan(PriceAbove: 1, PriceBelow: 20, VolumeAbove: 100000), "its filters can be set");
    var dollars = IbkrScan.From(JsonNode.Parse("""{"dollarVolumeAbove":250000}"""));
    Check(dollars == new IbkrScan(DollarVolumeAbove: 250_000) && dollars.Filter("TOP_PERC_GAIN") == "changePercAbove=10;usdVolumeAbove=250000;"
          && dollars.Filter("TOP_AFTER_HOURS_PERC_GAIN") == "afterHoursChangePercAbove=10;usdVolumeAbove=250000;", "so can a least dollar volume, on both scans");
    Check(new IbkrScan().DollarVolumeAbove == 0 && IbkrScan.HaltDefaults.DollarVolumeAbove == 0 && (dollars with { ChangeAbove = 0 }).Filter("X") == "usdVolumeAbove=250000;"
          && Equals(dollars.Request(7, "TOP_PERC_GAIN")[^2], "changePercAbove=10;usdVolumeAbove=250000;"), "which is off unless set, stands alone, and goes in the request's filter options");
    var haltScan = IbkrScan.HaltDefaults;
    Check(haltScan is { Code: "HALTED", AfterHoursCode: "HALTED", Rows: 50, PriceAbove: 0.10, PriceBelow: 25, VolumeAbove: 1, ChangeAbove: 0, IntervalSeconds: 2, Location: "STK.US.MAJOR" }
          && haltScan.Filter("HALTED") == "",
        "the halts scan is HALTED: 50 rows, $0.10-$25, traded today, no change filter, every 2 s");
    Check(IbkrScan.From(JsonNode.Parse("false"), haltScan) == null && IbkrScan.From(null, haltScan) == haltScan
          && IbkrScan.From(JsonNode.Parse("""{"rows":20}"""), haltScan) == haltScan with { Rows = 20 },
        "halts in ibkr.json: false turns it off, it's on by default, and its filters can be set");

    var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
    DateTime Et(int h, int m, int s) => TimeZoneInfo.ConvertTimeToUtc(new DateTime(2026, 11, 16, h, m, s, DateTimeKind.Unspecified), eastern);
    var plain = new IbkrScan();
    Check(plain is { Rows: 25, PriceAbove: 0.10, PriceBelow: 25, VolumeAbove: 50_000, ChangeAbove: 10, IntervalSeconds: 2, Location: "STK.US.MAJOR" },
        "by default it's momo-algo's: 25 rows, $0.10-$25, over 50,000 shares, up 10%, every 2 s");
    Check(plain.CodeAt(Et(15, 59, 59)) == "TOP_PERC_GAIN" && plain.CodeAt(Et(16, 0, 0)) == "TOP_AFTER_HOURS_PERC_GAIN"
          && plain.CodeAt(Et(3, 59, 59)) == "TOP_AFTER_HOURS_PERC_GAIN" && plain.CodeAt(Et(4, 0, 0)) == "TOP_PERC_GAIN",
        "after-hours gainers from 16:00 to 4:00 ET, Top % Gainers from 4:00");
    Check(plain.Filter("TOP_PERC_GAIN") == "changePercAbove=10;" && plain.Filter("TOP_AFTER_HOURS_PERC_GAIN") == "afterHoursChangePercAbove=10;",
        "the change filter matches the scan: the after-hours one filters by after-hours change");
    Check(plain.IntervalAt(Et(4, 0, 0)) == 2 && plain.IntervalAt(Et(19, 59, 59)) == 2 && plain.IntervalAt(Et(20, 0, 0)) == 60 && plain.IntervalAt(Et(3, 59, 59)) == 60,
        "every 2 s from 4:00 to 20:00 ET, every minute outside");

    var clock = Et(15, 59, 50);
    {
        using var gateway = new FakeGateway();
        var sink = new IbkrTestSink();
        var client = new IbkrClient(new IbkrConfig(true, "127.0.0.1", gateway.Port, 1, false, TopGainers: custom)) { ScanClock = () => clock };
        client.SetSink(sink);
        client.Start();
        var timer = Stopwatch.StartNew();
        async Task<string[]> NextRequest(int count, double seconds)
        {
            var until = timer.Elapsed + TimeSpan.FromSeconds(seconds);
            while (timer.Elapsed < until && gateway.ScanRequests.Count < count)
                await Task.Delay(10);
            return gateway.ScanRequests.Skip(count - 1).FirstOrDefault() ?? [];
        }

        int Id(string[] request) => request.Length > 1 ? int.Parse(request[1], CultureInfo.InvariantCulture) : 0;

        var f = await NextRequest(1, 10);
        int first = Id(f);
        Check(f.Length == 26 && f[0] == "22" && first > IbkrClient.ScanRequestId && f[2] == "25" && f[3] == "STK" && f[4] == "STK.US.MAJOR"
              && f[5] == "TOP_PERC_GAIN" && f[6] == "1" && f[7] == "20" && f[8] == "100000" && f[19] == "0" && f[23] == "changePercAbove=10;",
            $"a scan goes once live, with its filters ({string.Join("|", f)})");

        var answered = timer.Elapsed;
        gateway.SendScan(first, ("GDHG", "STK"), ("BRK B", "STK"), ("XYZ", "WAR"), ("GMM", "STK"));
        gateway.SendScan(12345, ("NOPE", "STK"));
        await Task.Delay(300);
        Check(sink.Scans.Count == 1 && sink.Scans.First().SequenceEqual(new[] { "GDHG", "BRK B", "GMM" }), $"its rows reach the bridge in rank order, stocks only ({string.Join(" ", sink.Scans.FirstOrDefault() ?? [])})");
        Check(gateway.ScanCancels.SequenceEqual(new[] { first }), "and it's cancelled as soon as it answers");

        var second = await NextRequest(2, 5);
        var gap = timer.Elapsed - answered;
        Check(Id(second) > first && second.Length > 5 && second[5] == "TOP_PERC_GAIN" && gap > TimeSpan.FromSeconds(1.4) && gap < TimeSpan.FromSeconds(2.6),
            $"the next goes about 2 s after the last, under a new id ({gap.TotalSeconds:F1} s)");

        // The close: the next scan is the after-hours one, with the after-hours change filter.
        clock = Et(16, 0, 1);
        gateway.SendScan(Id(second), ("GDHG", "STK"));
        var third = await NextRequest(3, 5);
        Check(third.Length > 23 && third[5] == "TOP_AFTER_HOURS_PERC_GAIN" && third[23] == "afterHoursChangePercAbove=10;",
            $"from 16:00 ET it's the after-hours scan ({(third.Length > 23 ? third[5] + " " + third[23] : "nothing")})");

        // A late answer from an old scan is ignored; a refused one lets the next go when its interval is up.
        gateway.SendScan(first, ("OLD", "STK"));
        gateway.SendError(Id(third), 162, "API scanner subscription cancelled");
        await Task.Delay(300);
        Check(sink.Scans.Last().SequenceEqual(new[] { "GDHG" }) && gateway.ScanRequests.Count == 3, "an old scan's answer is ignored");
        gateway.SendError(Id(third), 200, "No security definition has been found for the request");
        var fourth = await NextRequest(4, 5);
        Check(Id(fourth) > Id(third) && gateway.ScanCancels.Contains(Id(third)), "a scan IBKR refuses is cancelled, and doesn't stop the next");
        await client.StopAsync();
    }

    // Both scans: they take turns, one in flight at a time, and each answer goes to its own list.
    {
        using var gateway = new FakeGateway();
        var sink = new IbkrTestSink();
        var client = new IbkrClient(new IbkrConfig(true, "127.0.0.1", gateway.Port, 1, false, TopGainers: new IbkrScan(), Halts: haltScan)) { ScanClock = () => Et(10, 0, 0) };
        client.SetSink(sink);
        client.Start();
        var timer = Stopwatch.StartNew();
        async Task<string[]> Nth(int count)
        {
            var until = timer.Elapsed + TimeSpan.FromSeconds(10);
            while (timer.Elapsed < until && gateway.ScanRequests.Count < count)
                await Task.Delay(10);
            return gateway.ScanRequests.Skip(count - 1).FirstOrDefault() ?? [];
        }

        int IdOf(string[] request) => request.Length > 1 ? int.Parse(request[1], CultureInfo.InvariantCulture) : 0;

        var gainers = await Nth(1);
        Check(gainers.Length > 5 && gainers[5] == "TOP_PERC_GAIN", "the gainers go first");
        await Task.Delay(600);
        Check(gateway.ScanRequests.Count == 1, "and the halts wait for their answer");
        gateway.SendScan(IdOf(gainers), ("GDHG", "STK"));
        var halted = await Nth(2);
        Check(halted.Length == 26 && halted[5] == "HALTED" && halted[2] == "50" && halted[7] == "25" && halted[8] == "1" && halted[23] == "",
            $"then the halts: traded today, no change filter ({string.Join("|", halted)})");
        gateway.SendScan(IdOf(halted), ("NXXT", "STK"), ("AFNXU", "STK"), ("XYZ", "WAR"));
        await Task.Delay(300);
        Check(sink.Scans.Count == 1 && sink.Scans.First().SequenceEqual(new[] { "GDHG" }) && sink.HaltScans.Count == 1 && sink.HaltScans.First().SequenceEqual(new[] { "NXXT", "AFNXU" }),
            "each answer reaches its own list, stocks only");
        Check(gateway.ScanCancels.Contains(IdOf(gainers)) && gateway.ScanCancels.Contains(IdOf(halted)), "and each is cancelled as it answers");
        var again = await Nth(3);
        Check(again.Length > 5 && again[5] == "TOP_PERC_GAIN" && IdOf(again) > IdOf(halted), "then the gainers again, under a new id");

        // Nothing halted: IBKR answers 165 "no items retrieved" (paper Gateway, 11-17), not an empty list.
        gateway.SendScan(IdOf(again), ("GDHG", "STK"));
        var noneHalted = await Nth(4);
        gateway.SendError(IdOf(noneHalted), 165, "Historical Market Data Service query message:no items retrieved");
        await Task.Delay(300);
        Check(noneHalted.Length > 5 && noneHalted[5] == "HALTED" && sink.HaltScans.Count == 2 && sink.HaltScans.Last().Count == 0 && gateway.ScanCancels.Contains(IdOf(noneHalted)),
            "a scan with nothing to list answers 165 no items retrieved, and its list goes empty");
        var refused = await Nth(5);
        gateway.SendError(IdOf(refused), 165, "Historical Market Data Service query message:Trading TWS session is connected from a different IP address");
        await Task.Delay(300);
        Check(refused.Length > 5 && refused[5] == "TOP_PERC_GAIN" && sink.Scans.Count == 2 && sink.Scans.Last().SequenceEqual(new[] { "GDHG" }),
            "any other 165 is a failure, and leaves its list alone");
        await client.StopAsync();
    }

    if (port == 0)
        return;

    var live = new IbkrTestSink();
    var real = new IbkrClient(new IbkrConfig(true, "127.0.0.1", port, 87, IbkrConfig.Load().AllowLiveAccount,
        TopGainers: liveCode == null ? new IbkrScan() : new IbkrScan(liveCode, liveCode), Halts: liveCode == null ? haltScan : null));
    real.SetSink(live);
    real.Start();
    var wait = Stopwatch.StartNew();
    while (wait.Elapsed < TimeSpan.FromSeconds(30) && live.Scans.Count < 5)
        await Task.Delay(100);
    foreach (var scan in live.Scans)
        Console.WriteLine($"RESULT {scan.Count} rows: {string.Join(" ", scan)}");
    foreach (var scan in live.HaltScans)
        Console.WriteLine($"RESULT halts {scan.Count} rows: {string.Join(" ", scan)}");
    Console.WriteLine($"RESULT {live.Scans.Count} lists in {wait.Elapsed.TotalSeconds:F1} s");
    Check(live.Scans.Count >= 2, "the real Gateway answers scan after scan");
    await real.StopAsync();
}

// What the day's change is measured from: the previous close, or after the close the session's own.
void RunDayChange()
{
    var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
    DateTime Et(int day, int h, int m) => TimeZoneInfo.ConvertTimeToUtc(new DateTime(2026, 11, day, h, m, 0, DateTimeKind.Unspecified), eastern);
    double Change(DateTime utc, double last, double prev, double close) => Math.Round((last / DayChange.Base(utc, prev, close) - 1) * 100);

    // FCUV on Monday 2026-11-16: Friday's close 7.08, Monday's 4.72, after hours about 5.86.
    Check(Change(Et(16, 16, 50), 5.86, 7.08, 4.72) == 24, $"after the close it's from today's close: FCUV +24%, not -17% ({Change(Et(16, 16, 50), 5.86, 7.08, 4.72)})");
    Check(Change(Et(16, 15, 59), 4.80, 7.08, 4.72) == -32, "in the session it's from the previous close");
    Check(Change(Et(16, 7, 0), 5.00, 7.08, double.NaN) == -29, "and premarket, with no close for the day yet");
    Check(Change(Et(17, 2, 0), 5.86, 7.08, 4.72) == 24 && Change(Et(17, 2, 0), 5.86, 4.72, double.NaN) == 24, "overnight it's the evening's close, before or after the Summary rolls to the next day");
    Check(Change(Et(17, 4, 0), 6.00, 4.72, double.NaN) == 27, "from 4:00 premarket it's from the previous close again");
    Check(Change(Et(21, 11, 0), 5.00, 4.50, 4.00) == 25 && Change(Et(22, 23, 0), 5.00, 4.50, 4.00) == 25, "all weekend it's from Friday's close");
    Check(DayChange.Base(Et(16, 17, 0), 7.08, double.NaN) == 7.08, "after the close with no close known yet, it's still the previous close");

    // How the Watchlist shows change, volume and RVOL (your request, 2026-11-30): cut, not rounded.
    Check(WatchlistShown.ChangePercent(45.87) == 45 && WatchlistShown.ChangePercent(-3.7) == -3 && WatchlistShown.ChangePercent(0.4) == 0,
        "change in whole per cent, cut toward zero: 45.87% reads 45%, -3.7% reads -3%");
    double fifteen = (4.60 / 4.00 - 1) * 100;
    Check(fifteen < 15 && WatchlistShown.ChangePercent(fifteen) == 15, $"a change that's 15% but a whisker under in doubles ({fifteen:R}) still reads 15%");
    Check(WatchlistShown.VolumeThousands(21_284_567) == 21_280 && WatchlistShown.VolumeThousands(21_289_999) == 21_280 && WatchlistShown.VolumeThousands(21_290_000) == 21_290
        && WatchlistShown.VolumeThousands(9_999) == 0 && WatchlistShown.VolumeThousands(700_000) == 700,
        "volume in thousands to the tens, cut: 21,284,567 and 21,289,999 shares both read 21,280");
    Check(WatchlistShown.Rvol(3.47) == 3.4 && WatchlistShown.Rvol(3.49999) == 3.4 && WatchlistShown.Rvol(2.3) == 2.3 && WatchlistShown.Rvol(0.99) == 0.9 && WatchlistShown.Rvol(12) == 12,
        "RVOL to one decimal, cut: 3.47 reads 3.4, 0.99 reads 0.9");

    // Symbol Info's Today group (your request, 2026-12-01).
    var today = TodayInfo.Rows(new TodayNumbers(4.2, 45.87, 21_284_567, 5_513_000, 3_100_000, 6.866, 2.3456, 0.4237, 312));
    string Text(string id) => today.FirstOrDefault(r => r.Id == id).Text;
    Check(Text("todayLast") == "4.20" && Text("todayChange") == "+45%" && Text("todayVolume") == "21.3M" && Text("todayDollarVolume") == "$5.5M" && Text("todayAverageVolume") == "3.1M",
        $"change cut to a whole per cent with its sign, volumes short ({string.Join(", ", today.Select(r => r.Text))})");
    Check(Text("todayRvol") == "6.8" && Text("todayTodRvol") == "2.35" && Text("todayRotation") == "0.42x" && Text("todayTrades") == "312",
        "RVOL cut to one decimal, time-of-day RVOL with two, rotation as a multiple, trades a minute");
    var early = TodayInfo.Rows(new TodayNumbers(0.274, -3.7, 50_000, double.NaN, double.NaN, double.NaN, double.NaN, 2.36, -1));
    string Early(string id) => early.FirstOrDefault(r => r.Id == id).Text;
    Check(early.Select(r => r.Id).SequenceEqual(today.Select(r => r.Id)) && Early("todayLast") == "0.2740" && Early("todayChange") == "-3%" && Early("todayRotation") == "2.4x"
        && Early("todayDollarVolume") == TodayInfo.Unknown && Early("todayRvol") == TodayInfo.Unknown && Early("todayTrades") == TodayInfo.Unknown && TodayInfo.Known(early) == 4,
        $"what isn't known yet is a dash in its own row, so the rows are the same nine from the first send; a fall reads -3%; a rotation over 1 has one decimal ({string.Join(", ", early.Select(r => r.Text))})");
    Check(TodayInfo.Signature(today) != TodayInfo.Signature(early) && TodayInfo.Signature(today) == TodayInfo.Signature(TodayInfo.Rows(new TodayNumbers(4.2, 45.87, 21_284_567, 5_513_000, 3_100_000, 6.866, 2.3456, 0.4237, 312))),
        "the same numbers sign the same, so Symbol Info is only sent again when something moved");

    // Symbol Info's Today group was missing on some stocks (2026-12-03): Quantower gets a stock's symbol when it's looked
    // up, before its numbers come, and the rows were left out until known. Now the group is there from the lookup.
    var none = TodayInfo.Rows(new TodayNumbers(double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, -1));
    Check(none.Count == 9 && none.All(r => r.Text == TodayInfo.Unknown) && TodayInfo.Known(none) == 0 && none.Select(r => r.Id).SequenceEqual(today.Select(r => r.Id)),
        "a stock looked up before any numbers still has all nine Today rows, each a dash");

    var sent = new TodaySent();
    Check(sent.Record("LOOP", none, 1_000) == null, "its lookup with no numbers isn't the first numbers");
    Check(!sent.Due("LOOP", none, round: true), "nothing moved: not sent again, even on the 10-second round");
    var volumeOnly = TodayInfo.Rows(new TodayNumbers(double.NaN, double.NaN, 37_100_000, 13_000_000, double.NaN, double.NaN, double.NaN, double.NaN, -1));
    Check(sent.Due("LOOP", volumeOnly, round: false), "the volume comes in between rounds: sent at once, not up to 10 s later");
    var firstNumbers = sent.Record("LOOP", volumeOnly, 1_700);
    Check(firstNumbers == TimeSpan.FromMilliseconds(700) && sent.Record("LOOP", volumeOnly, 1_800) == null, $"and that send is logged once as its first numbers, 0.7 s after the lookup ({firstNumbers})");
    var moved = TodayInfo.Rows(new TodayNumbers(double.NaN, double.NaN, 37_200_000, 13_100_000, double.NaN, double.NaN, double.NaN, double.NaN, -1));
    Check(!sent.Due("LOOP", moved, round: false) && sent.Due("LOOP", moved, round: true), "numbers Quantower has that only moved wait for the round");
    sent.Record("LOOP", moved, 11_000);
    var printed = TodayInfo.Rows(new TodayNumbers(0.3364, 79.2, 37_200_000, 13_100_000, 8_100_000, 4.59, 9.8, 1.4, -1));
    Check(sent.Due("LOOP", printed, round: false), "the first print brings the last price and change: sent at once");
    Check(sent.Due("NEW", none, round: false), "a stock with no send noted goes on the next look");
}

// RVOL's arithmetic, then, for any symbols given, today's figure from tastytrade's daily candles (read-only).
async Task RunRvol(string[] symbols)
{
    var today = new DateTime(2026, 11, 16);
    var sessions = Enumerable.Range(1, 60).Select(i => (today.AddDays(-i), (double)i)).ToList();
    sessions.Add((today, 1_000_000));
    Check(RelativeVolumeMath.Average(sessions, today) == 25.5, "the average is of the 50 sessions before today, today's left out");
    Check(double.IsNaN(RelativeVolumeMath.Average(sessions.Take(4), today)) && RelativeVolumeMath.Average(sessions.Take(5), today) == 3, "with under 5 sessions there's none; with 5 it's their average");
    Check(RelativeVolumeMath.Ratio(51, 25.5) == 2 && double.IsNaN(RelativeVolumeMath.Ratio(10, 0)) && double.IsNaN(RelativeVolumeMath.Ratio(double.NaN, 5)), "RVOL is today over the average, and nothing without either");
    Check(RelativeVolumeMath.TodayEt(new DateTime(2026, 11, 17, 3, 0, 0, DateTimeKind.Utc)) == today && RelativeVolumeMath.TodayEt(new DateTime(2026, 11, 17, 6, 0, 0, DateTimeKind.Utc)) == today.AddDays(1), "today is the Eastern date");

    // The connection's loader of those averages, with a stand-in for the daily bars: 60 earlier sessions of
    // volume 1 to 60 and today's, or 3 for a new listing, or nothing while "down".
    var clock = new DateTime(2026, 11, 16, 15, 0, 0, DateTimeKind.Utc);
    var asked = new ConcurrentQueue<string>();
    var told = new ConcurrentQueue<string>();
    int loading = 0, mostLoading = 0;
    bool down = false;
    async Task<IReadOnlyList<BarRow>> Bars(string candle, DateTime from, DateTime to, CancellationToken ct)
    {
        int n = Interlocked.Increment(ref loading);
        mostLoading = Math.Max(mostLoading, n);
        await Task.Delay(20, ct);
        Interlocked.Decrement(ref loading);
        asked.Enqueue(candle);
        if (down)
            return [];

        int earlier = candle.StartsWith("NEWCO", StringComparison.Ordinal) ? 3 : 60;
        return Enumerable.Range(0, earlier + 1)
            .Select(i => new BarRow(new DateTimeOffset(to.Date.AddDays(-i), TimeSpan.Zero).ToUnixTimeMilliseconds(), 1, 1, 1, 1, i == 0 ? 1_000_000 : i, 1))
            .ToList();
    }

    using var averages = new VolumeAverages(Bars, told.Enqueue, () => clock);
    Check(double.IsNaN(averages.Get("AVGA")), "no average before it's loaded");
    foreach (var s in new[] { "AVGA", "AVGB", "AVGA" })
        averages.Want(s);
    await averages.IdleAsync();
    Check(asked.Order().SequenceEqual(new[] { "AVGA{=1d}", "AVGB{=1d}" }) && mostLoading == 1, $"each symbol's daily bars are loaded once, one at a time ({string.Join(" ", asked)})");
    Check(averages.Get("AVGA") == 25.5 && told.Order().SequenceEqual(new[] { "AVGA", "AVGB" }), $"the average is kept, and the connection told ({averages.Get("AVGA")})");
    Check(averages.DayVolume("AVGA", new DateTime(2026, 11, 13)) == 3 && double.IsNaN(averages.DayVolume("AVGA", new DateTime(2026, 11, 16))) && double.IsNaN(averages.DayVolume("NONE", new DateTime(2026, 11, 13))),
        "each earlier session's volume is kept by date, for the time-of-day RVOL; today's isn't one");

    asked.Clear();
    averages.Want("AVGA");
    await averages.IdleAsync();
    using (var reconnected = new VolumeAverages(Bars, null, () => clock))
    {
        reconnected.Want("AVGA");
        await reconnected.IdleAsync();
        Check(asked.IsEmpty && reconnected.Get("AVGA") == 25.5, "not loaded again the same day, nor after a reconnect");
    }

    averages.Want("NEWCO");
    await averages.IdleAsync();
    averages.Want("NEWCO");
    await averages.IdleAsync();
    Check(asked.SequenceEqual(new[] { "NEWCO{=1d}" }) && double.IsNaN(averages.Get("NEWCO")), "a new listing has no average, and isn't asked about again that day");

    asked.Clear();
    clock = clock.AddDays(1);
    Check(averages.Get("AVGA") == 25.5, "yesterday's average stands in until today's is loaded");
    averages.Want("AVGA");
    await averages.IdleAsync();
    Check(asked.SequenceEqual(new[] { "AVGA{=1d}" }), "the next day it's loaded again");

    asked.Clear();
    down = true;
    async Task<int> WantDown(TimeSpan later)
    {
        clock += later;
        averages.Want("DOWNCO");
        await averages.IdleAsync();
        return asked.Count;
    }

    Check(await WantDown(TimeSpan.Zero) == 1 && await WantDown(TimeSpan.FromSeconds(59)) == 1 && await WantDown(TimeSpan.FromSeconds(2)) == 2,
        "a load that fails is tried again after a minute");
    Check(await WantDown(TimeSpan.FromMinutes(9)) == 2 && await WantDown(TimeSpan.FromMinutes(2)) == 3 && double.IsNaN(averages.Get("DOWNCO")),
        "and after that every 10 minutes");

    await RunTimeOfDayRvol();

    if (symbols.Length == 0)
        return;

    using var client = api();
    var history = new HistoryClient(async (force, ct) => await client.GetQuoteTokenAsync(ct));
    var now = DateTime.UtcNow;
    var todayEt = RelativeVolumeMath.TodayEt(now);
    using var loader = new VolumeAverages(history.LoadAsync, null);
    foreach (var symbol in symbols)
    {
        var bars = await history.LoadAsync(symbol + "{=1d}", now.AddDays(-100), now, CancellationToken.None);
        var days = bars.Select(b => (DateTimeOffset.FromUnixTimeMilliseconds(b.TimeMs).UtcDateTime, b.Volume)).ToList();
        double avg = RelativeVolumeMath.Average(days, todayEt);
        double todayVolume = days.LastOrDefault().Item1.Date == todayEt ? days[^1].Volume : double.NaN;
        Console.WriteLine($"RESULT {symbol,-5} today {todayVolume:#,0}  50-day average {avg:#,0} over {days.Count(d => d.Item1.Date < todayEt)} sessions  RVOL {RelativeVolumeMath.Ratio(todayVolume, avg):0.00}");

        loader.Want(symbol);
        await loader.IdleAsync();
        Check(loader.Get(symbol).Equals(avg), $"{symbol}: the connection's loader gets the same average from the real bars");
    }
}

// The time-of-day RVOL against made-up 5-minute bars: 12 earlier weekdays, each with 1,000 shares in IBKR's bars (100
// in the 4:00 bar, 400 at 9:30, 500 at 12:00) and a whole-market day of 2,000, so each had half its day by 9:35.
async Task RunTimeOfDayRvol()
{
    var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
    DateTime Et(DateTime day, int h, int m, int s = 0) => TimeZoneInfo.ConvertTimeToUtc(day.Date.AddHours(h).AddMinutes(m).AddSeconds(s), eastern);
    BarRow Bar(DateTime utc, double volume) => new(new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeMilliseconds(), 1, 1, 1, 1, volume, 1);
    bool Near(double a, double b) => Math.Abs(a - b) < 1e-9;

    var today = new DateTime(2026, 11, 18);
    var earlier = Enumerable.Range(1, 20).Select(i => today.AddDays(-i)).Where(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)).Take(12).ToList();
    var bars = earlier.SelectMany(d => new[] { Bar(Et(d, 4, 0), 100), Bar(Et(d, 8, 0), 0), Bar(Et(d, 9, 30), 400), Bar(Et(d, 12, 0), 500) })
        .Append(Bar(Et(today, 4, 0), 1_000_000))
        .ToList();

    var shapes = RelativeVolumeMath.Shapes(bars.Select(b => (b.TimeMs, b.Volume)), today);
    Check(shapes.Count == 10 && shapes[0].Day == earlier[0] && shapes[^1].Day == earlier[9], "the shape is of the 10 sessions before today, newest first; today's and older ones are left out");
    Check(shapes[0].Share[48] == 0 && Near(shapes[0].Share[49], 0.1) && Near(shapes[0].Share[114], 0.1) && Near(shapes[0].Share[115], 0.5) && Near(shapes[0].Share[288], 1),
        $"each holds the share of its day traded by each 5 minutes: none at 4:00, 0.1 by 4:05 and still at 9:30, 0.5 by 9:35, all by midnight ({shapes[0].Share[115]})");

    double Tod(double volume, DateTime utc, Func<DateTime, double> whole = null) =>
        RelativeVolumeMath.TimeOfDayRatio(volume, shapes, whole ?? (_ => 2_000), utc);
    Check(Near(Tod(3_000, Et(today, 9, 35)), 3), $"by 9:35 the sessions had traded half their whole-market day, 1,000, so 3,000 today is 3.0, not 6.0 on IBKR's 500 ({Tod(3_000, Et(today, 9, 35))})");
    Check(Near(Tod(600, Et(today, 9, 32, 30)), 1), "halfway through the 9:30 bar it counts half of it: 600 by 9:32:30 is 1.0");
    Check(Near(Tod(4_000, Et(today, 16, 0)), 2) && Near(Tod(4_000, Et(today.AddDays(3), 9, 35)), 2), "after the last bar, and all weekend, it's against the whole day");
    Check(Near(Tod(3_000, Et(today, 9, 35), d => earlier.IndexOf(d) % 2 == 0 ? 1_000 : 3_000), 3), "each session is scaled by its own day's volume");
    Check(double.IsNaN(Tod(100, Et(today, 3, 0))) && double.IsNaN(Tod(100, Et(today, 4, 0))) && double.IsNaN(Tod(100, Et(today, 4, 0, 15))) && Near(Tod(100, Et(today, 4, 1)), 2.5),
        "blank until the sessions had traded 1% of their day by now: not at 3:00, 4:00 or 4:00:15 (0.5%), but at 4:01 (2%, so 100 against 40 is 2.5)");
    Check(double.IsNaN(Tod(3_000, Et(today, 9, 35), d => d >= earlier[3] ? 2_000 : double.NaN)) && Near(Tod(3_000, Et(today, 9, 35), d => d >= earlier[4] ? 2_000 : double.NaN), 3),
        "blank with the day's volume for only 4 of the sessions; with 5 it's their average");
    Check(double.IsNaN(Tod(double.NaN, Et(today, 9, 35))) && double.IsNaN(Tod(-1, Et(today, 9, 35))) && double.IsNaN(RelativeVolumeMath.TimeOfDayRatio(3_000, null, _ => 2_000, Et(today, 9, 35))),
        "and blank with no volume today, or no shapes yet");

    // The connection's loader of those shapes, with a stand-in for IBKR.
    var clock = Et(today, 9, 0);
    var asked = new ConcurrentQueue<string>();
    var told = new ConcurrentQueue<string>();
    bool down = false;
    Task<IReadOnlyList<BarRow>> Load(string symbol, CancellationToken ct)
    {
        asked.Enqueue(symbol);
        return Task.FromResult<IReadOnlyList<BarRow>>(down ? [] : bars);
    }

    using var loader = new TimeOfDayVolume(Load, told.Enqueue, () => clock);
    Check(loader.Get("TODA") == null, "no shape before it's loaded");
    loader.Want("TODA");
    loader.Want("TODA");
    await loader.IdleAsync();
    Check(asked.SequenceEqual(new[] { "TODA" }) && loader.Get("TODA")?.Count == 10 && told.SequenceEqual(new[] { "TODA" }), "each symbol's shape is loaded once and kept, and the connection told");
    using (var reconnected = new TimeOfDayVolume(Load, null, () => clock))
    {
        reconnected.Want("TODA");
        await reconnected.IdleAsync();
        Check(asked.Count == 1 && reconnected.Get("TODA")?.Count == 10, "not loaded again the same day, nor after a reconnect");
    }

    down = true;
    loader.Want("TODB");
    await loader.IdleAsync();
    clock = clock.AddSeconds(30);
    loader.Want("TODB");
    await loader.IdleAsync();
    Check(asked.Count(s => s == "TODB") == 1 && loader.Get("TODB") == null, "with no bars from IBKR there's none, and no new try for a minute");

    down = false;
    clock = clock.AddDays(1);
    Check(loader.Get("TODA")?.Count == 10, "yesterday's shape stands in until today's is loaded");
    loader.Want("TODA");
    await loader.IdleAsync();
    Check(asked.Count(s => s == "TODA") == 2, "the next day it's loaded again");
}

// The reverse splits from Massive, against answers made up here (its terms keep its data out of a public repo), and
// nothing is sent anywhere. With "live", one real request with the key in massive.json, into a temporary folder; any
// symbols after it, comma separated, have theirs listed.
async Task RunSplits(string mode)
{
    string dir = Path.Combine(Path.GetTempPath(), "scalpfeed-splits-" + Environment.ProcessId);
    Directory.CreateDirectory(dir);
    string path = Path.Combine(dir, ReverseSplits.FileName);
    if (mode != null)
    {
        using var real = new SplitSource(path, checkEvery: Timeout.InfiniteTimeSpan);
        await real.CheckAsync();
        var got = ReverseSplits.Read(path);
        Check(got.Stocks.Count >= SplitSource.FewestStocks, $"Massive answered with {got.Stocks.Count} stocks");
        foreach (var s in mode.Split(',').Where(s => s != "live"))
            Console.WriteLine($"{s}: {string.Join(", ", got.Of(s).Select(x => $"{x.Day:yyyy-MM-dd} {x.Ratio}"))}");
        Directory.Delete(dir, true);
        return;
    }

    long ms = 1_794_860_000_000;
    static string Row(string ticker, string day, string from, string to, string type = "reverse_split") =>
        $$$"""{"ticker":"{{{ticker}}}","execution_date":"{{{day}}}","split_from":{{{from}}},"split_to":{{{to}}},"adjustment_type":"{{{type}}}","id":"x"}""";
    static string Answer(params string[] rows) => "{\"status\":\"OK\",\"results\":[" + string.Join(",", rows) + "]}";
    ReverseSplits Parse(params string[] rows) => ReverseSplits.FromAnswer(JsonNode.Parse(Answer(rows)), ms);
    static DateTime Day(string d) => DateTime.ParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    var parsed = Parse(
        Row("AAA", "2025-03-04", "20", "1"), Row("AAA", "2026-06-01", "100.0", "1.0"), Row("AAA", "2025-03-04", "20", "1"), Row("BBB", "2026-05-05", "4.5", "1"),
        Row("CCC", "2026-05-05", "3", "2"), Row("DDD", "2026-05-05", "1", "10", "forward_split"), Row("EEE", "2026-05-05", "1", "10"), Row("FFF", "soon", "10", "1"),
        Row("GG.A", "2026-02-02", "8", "1"), Row("HHH", "2026-05-05", "\"ten\"", "1"), "null", "{}");
    Check(parsed.Of("AAA").SequenceEqual(new[] { new ReverseSplit(new DateTime(2026, 6, 1), "1:100"), new ReverseSplit(new DateTime(2025, 3, 4), "1:20") }), "a stock's reverse splits, newest first whatever order they came in, each once");
    Check(parsed.Of("bbb").Single().Ratio == "1:4.5" && parsed.Of("CCC").Single().Ratio == "2:3", "ratios that aren't whole");
    Check(parsed.Of("GG/A").Single().Ratio == "1:8", "a share class, which tastytrade writes with a slash");
    Check(parsed.Stocks.Keys.Order().SequenceEqual(new[] { "AAA", "BBB", "CCC", "GG.A" }) && parsed.Of("ZZZ").Count == 0 && parsed.Of(null).Count == 0, $"forward splits and rows it can't read are left out ({string.Join(" ", parsed.Stocks.Keys.Order())})");
    Check(Parse().Stocks.Count == 0 && ReverseSplits.FromAnswer(JsonNode.Parse("{\"results\":{}}"), ms).Stocks.Count == 0, "no results is none");

    parsed.Write(path);
    var back = ReverseSplits.Read(path);
    Check(back.FetchedMs == ms && back.Stocks.Count == 4 && back.Of("AAA").SequenceEqual(parsed.Of("AAA")) && back.Of("GG/A").Count == 1, "the file reads back the same");
    var reading = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    var letGo = Task.Run(async () => { await Task.Delay(60); reading.Dispose(); });
    Parse(Row("NEW", "2026-06-01", "10", "1")).Write(path);
    await letGo;
    Check(ReverseSplits.Read(path).Of("NEW").Count == 1, "a chart reading it only holds up the swap until it's done");
    File.WriteAllText(path, "{\"splits\": {");
    bool damaged = ReverseSplits.Read(path) == ReverseSplits.None;
    File.WriteAllText(path, "{\"AAA\":{\"date\":\"2026-06-01\",\"reverse\":true,\"ratio\":\"1:100\",\"fetchedMs\":5}}");
    Check(damaged && ReverseSplits.Read(path) == ReverseSplits.None, "a damaged file, or one from before 2026-11-24, reads as none");
    File.Delete(path);

    // As a chart reads it. Until 2026-11-24 it never looked at the file, so no marker was ever drawn.
    long clock = 474_000_000;
    var chart = new WatchedFile<ReverseSplits>(path, ReverseSplits.Read, () => clock);
    bool noFile = chart.Value.Of("AAA").Count == 0;
    parsed.Write(path);
    bool tooSoon = chart.Value.Of("AAA").Count == 0;
    clock += 2000;
    Check(noFile && tooSoon && chart.Value.Of("AAA").Count == 2, "a chart finds the file once it's there, looking every 2 seconds");
    Check(new WatchedFile<ReverseSplits>(path, ReverseSplits.Read).Value.Of("AAA").Count == 2, "and at its first look when it's already there");
    await Task.Delay(20);
    Parse(Row("AAA", "2026-06-01", "100", "1")).Write(path);
    clock += 2000;
    Check(chart.Value.Of("AAA").Count == 1, "and again when it changes");
    File.Delete(path);

    // Which daily bar, with Monday the 7th a holiday.
    DateTime[] days = [.. new[] { "2026-08-28", "2026-08-31", "2026-09-01", "2026-09-02", "2026-09-03", "2026-09-04", "2026-09-08", "2026-09-09" }.Select(Day)];
    string Bar(string d)
    {
        int i = ReverseSplits.BarFor(Day(d), days.Length, n => days[n]);
        return i < 0 ? "none" : days[i].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }
    Check(days.Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).All(d => Bar(d) == d), "a split goes under its own day's bar, first and last included");
    Check(Bar("2026-09-05") == "2026-09-08" && Bar("2026-09-07") == "2026-09-08", "on a weekend or holiday, under the next bar");
    Check(Bar("2026-08-27") == "none" && Bar("2026-09-10") == "none" && ReverseSplits.BarFor(days[0], 0, n => days[n]) == -1, "under none when the bars don't reach back to it, it's still to come, or there are no bars");
    string Last(params string[] at) => ReverseSplits.Latest([.. at.Select(d => new ReverseSplit(Day(d), "1:2"))], days.Length, n => days[n]) is { } l ? $"{l.Split.Day:MM-dd} at {days[l.Bar]:MM-dd}" : "none";
    Check(Last("2026-12-24", "2026-09-02", "2026-08-31") == "09-02 at 09-02", "the last split is marked, not one announced but still to come, nor an earlier one");
    Check(Last("2026-12-24", "2026-01-05") == "none" && Last("2026-12-24") == "none" && Last() == "none", "nothing when the last is before the chart, or there's none yet");

    // The fetcher, with a stand-in for Massive.
    var now = new DateTime(2026, 11, 24, 9, 0, 0, DateTimeKind.Utc);
    string key = null;
    var asked = new List<(string Url, string Key)>();
    string Market(int stocks) => Answer([.. Enumerable.Range(0, stocks).Select(n => Row("T" + n, "2026-06-01", "10", "1"))]);
    (int, string) answer = (200, Market(300));
    async Task<(int, string)> Send(string url, string k, CancellationToken ct)
    {
        asked.Add((url, k));
        await Task.Delay(5, ct);
        return answer;
    }

    using (var source = new SplitSource(path, Send, () => key, () => now, Timeout.InfiniteTimeSpan))
    {
        await source.CheckAsync();
        Check(asked.Count == 0 && !File.Exists(path), "with no key, nothing is sent");
        key = "mv-test-key-123";
        await Task.WhenAll(source.CheckAsync(), source.CheckAsync());
        Check(asked.Count == 1 && asked[0].Key == key && !asked[0].Url.Contains(key) && asked[0].Url.StartsWith("https://api.massive.com/"), "once there is, one request, with the key apart from the address");
        Check(ReverseSplits.Read(path).Stocks.Count == 300, "and the file is written");
        now = now.AddHours(5.9);
        await source.CheckAsync();
        Check(asked.Count == 1, "kept for 6 hours");
    }

    using (var source = new SplitSource(path, Send, () => key, () => now, Timeout.InfiniteTimeSpan))
    {
        await source.CheckAsync();
        Check(asked.Count == 1, "across a reconnect or restart too");
        now = now.AddHours(0.2);
        answer = (200, Market(SplitSource.FewestStocks - 1));
        await source.CheckAsync();
        Check(asked.Count == 2 && ReverseSplits.Read(path).Stocks.Count == 300, "then fetched again, and an answer with too few stocks leaves the file alone");
        answer = (200, Market(400));
        now = now.AddMinutes(9);
        await source.CheckAsync();
        bool waited = asked.Count == 2;
        now = now.AddMinutes(2);
        await source.CheckAsync();
        Check(waited && asked.Count == 3 && ReverseSplits.Read(path).Stocks.Count == 400, "a failure waits 10 minutes before trying again");
        foreach (var bad in new[] { (401, ""), (429, ""), (500, "oops"), (200, "<html>"), (302, "") })
        {
            now = now.AddHours(7);
            answer = bad;
            await source.CheckAsync();
        }
        Check(asked.Count == 8 && ReverseSplits.Read(path).Stocks.Count == 400, "a refused key, a rate limit, an error, a redirect or a page that isn't data leaves the file alone");
    }

    // momo-algo fetches the same list with the same key into the same file (its market_data/shared_events.py).
    answer = (200, Market(300));
    now = now.AddHours(7);
    using (var source = new SplitSource(path, Send, () => key, () => now, Timeout.InfiniteTimeSpan))
    {
        int before = asked.Count;
        ReverseSplits.FromAnswer(JsonNode.Parse(Market(250)), new DateTimeOffset(now.AddHours(-1)).ToUnixTimeMilliseconds()).Write(path);
        await source.CheckAsync();
        Check(asked.Count == before && ReverseSplits.Read(path).Stocks.Count == 250, "a list the bot fetched since this one started stands: nothing is sent");
        now = now.AddHours(5.5);
        await source.CheckAsync();
        Check(asked.Count == before + 1 && ReverseSplits.Read(path).Stocks.Count == 300, "and is fetched again once it's 6 hours old");
    }

    Check(!File.ReadAllText(Log.FilePath).Contains("mv-test-key-123"), "the key is never in the log");
    Directory.Delete(dir, true);
}

// Offering prospectuses from Massive's filings index, against answers made up here (its terms keep its data out of a
// public repo), and nothing is sent anywhere. With "live", real requests with the key in massive.json, into a temporary
// folder; with "fill", into the file the charts read, as the connection does.
async Task RunOfferings(string mode)
{
    string dir = Path.Combine(Path.GetTempPath(), "scalpfeed-offerings-" + Environment.ProcessId);
    Directory.CreateDirectory(dir);
    string path = Path.Combine(dir, Offerings.FileName);
    if (mode != null)
    {
        using var real = new OfferingSource(mode == "fill" ? null : path, checkEvery: Timeout.InfiniteTimeSpan);
        await real.CheckAsync();
        var got = Offerings.Read(mode == "fill" ? Offerings.CachePath : path);
        Check(got.Complete && got.Stocks.Count >= OfferingSource.FewestStocks, $"Massive answered: {got.Stocks.Count} stocks, {got.Stocks.Values.Sum(d => d.Count)} days, {got.Stocks.Values.SelectMany(d => d).Min():yyyy-MM-dd} to {got.Stocks.Values.SelectMany(d => d).Max():yyyy-MM-dd}, {new FileInfo(mode == "fill" ? Offerings.CachePath : path).Length / 1024} KB");
        Directory.Delete(dir, true);
        return;
    }

    static string Row(string ticker, string day, string form = "424B5") =>
        $$$"""{"ticker":{{{(ticker == null ? "null" : "\"" + ticker + "\"")}}},"filing_date":"{{{day}}}","form_type":"{{{form}}}","issuer_name":"x","accession_number":"1"}""";
    static string Page(string next, params string[] rows) => "{\"status\":\"OK\",\"results\":[" + string.Join(",", rows) + "]" + (next == null ? "" : ",\"next_url\":\"" + next + "\"") + "}";
    static DateTime Day(string d) => DateTime.ParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    var far = Day("2020-01-01");

    var rows = Offerings.FromAnswer(JsonNode.Parse(Page(null, Row("AAA", "2026-06-01"), Row("AAA", "2026-05-01", "424B4"), Row("BBB", "2026-06-01", "424B3"), Row(null, "2026-06-01"), Row("CCC", "soon"), "null", "{}")));
    Check(rows.SequenceEqual(new[] { ("AAA", Day("2026-06-01")), ("AAA", Day("2026-05-01")) }), "424B4 and 424B5 filings with a ticker and a day, and no others");
    var list = Offerings.None.With(rows, far, 5, false).With([("aaa", Day("2026-05-20")), ("AAA", Day("2026-06-01")), ("GG.A", Day("2026-01-05")), ("OLD", Day("2019-01-01"))], far, 7, true);
    Check(list.Of("AAA").SequenceEqual(new[] { Day("2026-06-01"), Day("2026-05-20"), Day("2026-05-01") }) && list.FetchedMs == 7 && list.Complete, "added to what's kept: each day once, newest first");
    Check(list.Of("GG/A").Count == 1 && list.Of("OLD").Count == 0 && list.Of("ZZZ").Count == 0 && list.Of(null).Count == 0, "a share class by its slash, and days too old left out");
    Check(Offerings.FromAnswer(JsonNode.Parse("{\"results\":{}}")).Count == 0 && Offerings.FromAnswer(null).Count == 0, "no results is none");

    list.Write(path);
    var back = Offerings.Read(path);
    Check(back.FetchedMs == 7 && back.Complete && back.Of("AAA").SequenceEqual(list.Of("AAA")) && back.Stocks.Count == list.Stocks.Count, "the file reads back the same");
    File.WriteAllText(path, "{\"stocks\": {");
    bool damaged = Offerings.Read(path) == Offerings.None;
    File.Delete(path);
    Check(damaged && Offerings.Read(path) == Offerings.None, "a damaged file, or none, reads as none");

    string Groups(params float[] places) => string.Join(" ", Offerings.Group(places, 22).Select(g => $"{g.X:0}x{g.Count}"));
    Check(Groups(10, 100, 50) == "100x1 50x1 10x1" && Groups() == "", "circles with room apart are one each");
    Check(Groups(100, 78, 79, 90) == "100x3 78x1" && Groups(5, 5) == "5x2", "those that would overlap become one at the newest, with how many");
    var spread = Offerings.Group(Enumerable.Range(0, 300).Select(n => n * 1.7f), 22);
    Check(spread.Zip(spread.Skip(1)).All(p => p.First.X - p.Second.X >= 22) && spread.Sum(g => g.Count) == 300, "however many there are, none overlap and none go uncounted");

    // The fetcher, with a stand-in for Massive.
    var now = new DateTime(2026, 11, 24, 13, 0, 0, DateTimeKind.Utc);
    string key = "mv-test-key-456";
    var asked = new List<string>();
    var answers = new Queue<(int, string)>();
    string Market(string next, int stocks, string day, string prefix = "T") => Page(next, [.. Enumerable.Range(0, stocks).Select(n => Row(prefix + n, day))]);
    async Task<(int, string)> Send(string url, string k, CancellationToken ct)
    {
        asked.Add(url);
        await Task.Delay(2, ct);
        return answers.Dequeue();
    }

    OfferingSource Make() => new(path, Send, () => key, () => now, Timeout.InfiniteTimeSpan);
    using (var source = Make())
    {
        answers.Enqueue((200, Market(MassiveSource.Host + "next?cursor=a", 300, "2026-06-01")));
        answers.Enqueue((500, ""));
        await source.CheckAsync();
        var part = Offerings.Read(path);
        Check(asked.Count == 2 && asked[0].StartsWith(MassiveSource.Host) && asked[0].Contains("filing_date.gte=2023-11-") && !asked[0].Contains(key) && asked[1].EndsWith("cursor=a"), $"the first fetch asks for 3 years and follows the pages, with the key apart from the address ({asked[0]})");
        Check(part.Stocks.Count == 300 && !part.Complete, "what's come so far is kept when a page fails");
        now = now.AddMinutes(11);
        answers.Enqueue((200, Market(MassiveSource.Host + "next?cursor=a", 300, "2026-06-01")));
        answers.Enqueue((200, Market(null, 250, "2024-02-02", "U")));
        await source.CheckAsync();
        Check(Offerings.Read(path) is { Complete: true, Stocks.Count: 550 }, "and it's started over 10 minutes later, to the last page");
        await source.CheckAsync();
        now = now.AddHours(5.9);
        await source.CheckAsync();
        Check(asked.Count == 4, "kept for 6 hours");
    }

    using (var source = Make())
    {
        now = now.AddHours(0.2);
        answers.Enqueue((200, Page(null, Row("T0", "2026-11-23"), Row("NEW", "2026-11-24"))));
        await source.CheckAsync();
        var more = Offerings.Read(path);
        Check(asked.Count == 5 && asked[4].Contains("filing_date.gte=2026-11-19"), $"after a restart only the last days are asked for ({asked[4]})");
        Check(more.Of("T0").SequenceEqual(new[] { Day("2026-11-23"), Day("2026-06-01") }) && more.Of("NEW").Count == 1 && more.Stocks.Count == 551 && more.Complete, "and added to what's kept");

        foreach (var bad in new[] { (401, ""), (429, ""), (200, "<html>"), (302, ""), (200, Page(null)) })
        {
            now = now.AddHours(7);
            answers.Enqueue(bad);
            await source.CheckAsync();
        }
        Check(asked.Count == 10 && Offerings.Read(path).Stocks.Count == 551, "a refused key, a rate limit, a page that isn't data, a redirect or an empty answer leaves the file alone");

        now = now.AddHours(7);
        answers.Enqueue((200, Page("https://elsewhere.example/next", Row("T1", "2026-11-25"))));
        await source.CheckAsync();
        Check(asked.Count == 11 && asked.All(u => u.StartsWith(MassiveSource.Host)), "a next page anywhere but Massive isn't asked for, so the key goes nowhere else");
        Check(Offerings.Read(path).Stocks.Count == 551 && Offerings.Read(path).Of("T1").Count == 1, "and that fetch changes nothing");
    }

    File.Delete(path);
    using (var source = Make())
    {
        now = now.AddHours(7);
        answers.Enqueue((200, Market(null, OfferingSource.FewestStocks - 1, "2026-06-01")));
        await source.CheckAsync();
        Check(!File.Exists(path), "a first page with too few stocks isn't kept");
        now = now.AddHours(7);
        for (int i = 0; i < OfferingSource.MostPages; i++)
            answers.Enqueue((200, Market(MassiveSource.Host + "next?cursor=" + i, 300, "2026-06-01")));
        int before = asked.Count;
        await source.CheckAsync();
        Check(asked.Count - before == OfferingSource.MostPages && !Offerings.Read(path).Complete, $"pages that never end stop at {OfferingSource.MostPages}");
    }

    Check(!File.ReadAllText(Log.FilePath).Contains(key), "the key is never in the log");
    Directory.Delete(dir, true);
}

// Orders placed in a halt, with stand-ins for the connection and IBKR. No order goes anywhere.
void RunHeld()
{
    var now = new DateTime(2026, 11, 24, 16, 20, 0, DateTimeKind.Utc); // 11:20 ET on a Tuesday
    var halt = new Dictionary<string, (int, bool)> { ["AAA"] = (2, true), ["BBB"] = (0, true), ["CCC"] = (-1, false), ["DDD"] = (1, true) };
    var watched = new HashSet<string>();
    var placed = new List<IbkrOrderTicket>();
    var events = new List<string>();
    bool ready = true;
    string refuse = null;
    var held = new HeldOrders(() => now, onTimer: false);
    HeldOrders.Hooks Hooks(string tag = "") => new(
        s => halt.GetValueOrDefault(s, (-1, false)),
        (s, on) => _ = on ? watched.Add(s) : watched.Remove(s),
        () => ready,
        t => { if (refuse != null) return (0, refuse); placed.Add(t); return (500 + placed.Count, null); },
        o => events.Add($"{tag}shown {o.Id % 1000} {o.Ticket.Quantity:0}"),
        (o, problem) => events.Add($"{tag}gone {o.Id % 1000} {problem}"));
    var hooks = Hooks();
    IbkrOrderTicket Market(string s, double shares = 1000, bool buy = false) => new(s, buy, shares, "MKT", double.NaN, double.NaN, "DAY");
    IbkrOrderTicket Limit(string s, double price) => new(s, true, 100, "LMT", price, double.NaN, "DAY");

    Check(held.TryHold(Market("AAA")) == null, "before a connection starts nothing is held");
    held.Connect(hooks);
    Check(held.TryHold(Market("BBB")) == null && held.TryHold(Market("CCC")) == null && held.TryHold(Market("ZZZ")) == null, "a stock that's trading, or not known to be halted: not held, so it's sent as ever");
    var first = held.TryHold(Market("AAA", 2000));
    Check(first != null && HeldOrders.IsHeldId(first.Id) && !HeldOrders.IsHeldId(800) && watched.Contains("AAA") && events.Count == 1 && placed.Count == 0, "a market order in a halt is held and shown, and the stock's quote kept on");
    held.Check();
    now = now.AddMinutes(4);
    held.Check();
    Check(placed.Count == 0 && held.All().Count == 1, "it isn't sent while the halt lasts");

    var second = held.TryHold(Limit("AAA", 4.10));
    Check(held.Modify(second.Id, 300, 4.25, double.NaN) == null && held.All()[1].Ticket is { Quantity: 300, LimitPrice: 4.25 } && events[^1] == $"shown {second.Id % 1000} 300", "a held order can be changed");
    Check(held.Modify(first.Id, 1500, 9.99, double.NaN) == null && double.IsNaN(held.All()[0].Ticket.LimitPrice) && held.All()[0].Ticket.Quantity == 1500, "and a market order stays one");
    Check(held.Modify(second.Id, 10.5, 4.25, double.NaN) != null && held.All()[1].Ticket.Quantity == 300 && held.Modify(5, 1, 1, 1) != null, "a change IBKR wouldn't take, or to one that isn't held, is refused");
    var third = held.TryHold(Market("AAA", 50));
    Check(held.Cancel(third.Id) == null && held.All().Count == 2 && events[^1] == $"gone {third.Id % 1000} " && held.Cancel(third.Id) != null, "and cancelled, once");
    Check(watched.Contains("AAA"), "with others still held the quote stays on");

    ready = false;
    halt["AAA"] = (0, true);
    held.Check();
    Check(placed.Count == 0 && held.All().Count == 2, "trading again, but IBKR's trading connection is down: still held");
    ready = true;
    held.Check();
    Check(placed.Count == 2 && placed[0] is { Type: "MKT", Quantity: 1500 } && placed[1] is { Type: "LMT", LimitPrice: 4.25 }, "once it's up they're sent, in the order they were placed");
    Check(held.All().Count == 0 && !watched.Contains("AAA") && events[^2] == $"gone {first.Id % 1000} " && events[^1] == $"gone {second.Id % 1000} ", "Quantower is told each is gone from here, and the quote is let go");
    held.Check();
    Check(placed.Count == 2, "and they're not sent twice");

    // IBKR stops saying, as when its connection drops mid-halt.
    halt["AAA"] = (2, true);
    held.TryHold(Market("AAA", 10));
    halt["AAA"] = (-1, false);
    now = now.AddMinutes(1);
    held.Check();
    Check(placed.Count == 2, "with no quotes and no word of the halt it's held");
    halt["AAA"] = (-1, true);
    held.Check();
    now = now.AddSeconds(4);
    held.Check();
    halt["AAA"] = (2, true);
    held.Check();
    halt["AAA"] = (-1, true);
    now = now.AddSeconds(4);
    held.Check();
    Check(placed.Count == 2, "quotes back for a few seconds aren't enough, and a word of the halt starts that over");
    now = now.AddSeconds(5);
    held.Check();
    Check(placed.Count == 3, "5 seconds of quotes with no word of it and the stock is taken to be trading");

    // One stock's end isn't another's.
    halt["AAA"] = (2, true);
    held.TryHold(Market("AAA", 20));
    held.TryHold(Market("DDD", 30));
    halt["DDD"] = (0, true);
    held.Check();
    Check(placed.Count == 4 && placed[^1].Symbol == "DDD" && held.All().Single().Ticket.Symbol == "AAA", "only the stock that trades again has its orders sent");

    // A reconnect: what's held is kept, shown again and watched, and nothing goes in between.
    held.Disconnect(hooks);
    halt["AAA"] = (0, true);
    held.Check();
    Check(placed.Count == 4 && held.All().Count == 1, "nothing is sent between connections");
    halt["AAA"] = (2, true);
    watched.Clear();
    var again = Hooks("new ");
    held.Connect(again);
    Check(watched.Contains("AAA") && events[^1].StartsWith("new shown"), "the next connection shows what's held and watches its stock");
    held.Disconnect(hooks);
    halt["AAA"] = (0, true);
    held.Check();
    Check(placed.Count == 5 && events[^1].StartsWith("new gone"), "an old connection stopping late doesn't stop the new one");

    refuse = "not ready";
    halt["AAA"] = (2, true);
    var refused = held.TryHold(Market("AAA", 40));
    halt["AAA"] = (0, true);
    held.Check();
    Check(held.All().Count == 0 && events[^1] == $"new gone {refused.Id % 1000} not ready", "one IBKR won't take when it's sent says why");
    refuse = null;

    // The session's and the day's ends. 20:59 UTC is 15:59 ET.
    now = new DateTime(2026, 11, 24, 20, 58, 0, DateTimeKind.Utc);
    halt["AAA"] = (1, true);
    var late = held.TryHold(Market("AAA", 60));
    held.TryHold(new IbkrOrderTicket("AAA", false, 70, "LMT", 4.00, double.NaN, "DAY"));
    now = new DateTime(2026, 11, 24, 21, 30, 0, DateTimeKind.Utc);
    halt["AAA"] = (0, true);
    int before = placed.Count;
    held.Check();
    Check(placed.Count == before + 1 && placed[^1].Type == "LMT" && events.Any(e => e.StartsWith($"new gone {late.Id % 1000} it trades again outside")), "after hours a held limit goes, and a market order isn't sent, as IBKR would keep it for the next open");
    halt["AAA"] = (1, true);
    var overnight = held.TryHold(new IbkrOrderTicket("AAA", false, 80, "LMT", 4.00, double.NaN, "DAY"));
    now = new DateTime(2026, 11, 25, 4, 30, 0, DateTimeKind.Utc);
    held.Check();
    Check(held.All().Count == 1, "still its day at 23:30 ET");
    now = new DateTime(2026, 11, 25, 5, 30, 0, DateTimeKind.Utc);
    held.Check();
    Check(held.All().Count == 0 && events[^1] == $"new gone {overnight.Id % 1000} the day it was placed is over" && !watched.Contains("AAA"), "and dropped once the day is over, halted or not");
}

// The dynamic VPOC: its arithmetic, then the rows it's worked out from against a stand-in for tastytrade's server.
async Task RunVpoc()
{
    long Et(int month, int day, int hour, int minute) =>
        new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(new DateTime(2026, month, day, hour, minute, 0), TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time"))).ToUnixTimeMilliseconds();
    const long Minute = 60_000;
    var four = new TimeSpan(4, 0, 0);
    TimeSpan[] each = [four, new(9, 30, 0), new(16, 0, 0)];

    // Sessions and steps.
    var day = new EtSessions(four);
    Check(day.Of(Et(11, 24, 4, 0)) == (Et(11, 24, 4, 0), Et(11, 25, 4, 0)) && day.Of(Et(11, 24, 3, 59)) == (Et(11, 23, 4, 0), Et(11, 24, 4, 0)), "a day runs from 4:00 ET to the next 4:00, so overnight is the day before's");
    Check(day.Of(Et(11, 1, 12, 0)) == (Et(11, 1, 4, 0), Et(11, 2, 4, 0)) && day.Of(Et(10, 31, 23, 0)).EndMs - day.Of(Et(10, 31, 23, 0)).StartMs == 25 * 60 * Minute, "and the day the clocks go back is an hour longer");
    var parts = new EtSessions(each);
    Check(parts.Of(Et(11, 24, 9, 29)) == (Et(11, 24, 4, 0), Et(11, 24, 9, 30)) && parts.Of(Et(11, 24, 9, 30)).EndMs == Et(11, 24, 16, 0)
        && parts.Of(Et(11, 24, 2, 0)) == (Et(11, 23, 16, 0), Et(11, 24, 4, 0)), "with three starts, each session runs to the next's start");
    Check(EtSessions.DayStart(Et(11, 24, 12, 0), 0) == Et(11, 24, 4, 0) && EtSessions.DayStart(Et(11, 24, 12, 0), 2) == Et(11, 20, 4, 0)
        && EtSessions.DayStart(Et(11, 24, 3, 0), 0) == Et(11, 23, 4, 0) && EtSessions.DayStart(Et(11, 22, 12, 0), 0) == Et(11, 20, 4, 0), "three trading days from a Tuesday start on the Friday before");
    Check(new (double Price, double Step)[] { (0.05, 0.0001), (0.5, 0.001), (0.99, 0.001), (1.2, 0.01), (5, 0.01), (20, 0.01), (25, 0.02), (80, 0.05), (153, 0.1), (900, 0.5) }
        .All(t => DynamicVpoc.AutoStep(t.Price) == t.Step), "the step is the stock's tick to $20, then about a twentieth of a percent");

    // One bar of shares at each price, worked by hand: 40 at 13 is the most of 100; the two below have 30 and the two
    // above 23, and 70 is 70%.
    DynamicVpoc One(double step = 1) => new(step, 0.7, new EtSessions(four)) { CoveredFromMs = 0 };
    long t0 = Et(11, 24, 4, 0);
    var v = One();
    foreach (var (price, shares) in new[] { (10, 5), (11, 10), (12, 20), (13, 40), (14, 15), (15, 8), (16, 2) })
        v.Set(t0, Minute, price * 2, shares);
    Check(v.Points() is [var only] && only == new VpocPoint(t0 + Minute, t0, Et(11, 25, 4, 0), 13, 13, 11), "the price with the most shares, and the prices around it with 70% of them");

    v.Set(t0 + Minute, Minute, 24, 20);
    Check(v.Points().Length == 1 || v.Points()[^1].Poc == 13, "a price that only draws level doesn't take over");
    v.Set(t0 + Minute, Minute, 24, 21);
    Check(v.Points()[^1] is { Poc: 12 } moved && moved.EndMs == t0 + (2 * Minute), "one that passes it does, from that minute on");
    v.Set(t0 + Minute, Minute, 24, 5);
    Check(v.Points()[^1].Poc == 13, "and a row sent again takes its old one's place");

    var half = One(0.01);
    foreach (var (level, price, shares) in new[] { (249, "1.2497", 10), (250, "1.25 and 1.2549", 20), (251, "1.2551", 12), (248, "1.2402", 25) })
        half.Set(t0, Minute, level, shares);
    Check(half.Points()[^1].Poc == 1.25, "prints count at the nearest cent: 1.2497 and 1.2549 at 1.25");

    var two = One();
    two.Set(Et(11, 24, 19, 59), Minute, 20, 1000);
    two.Set(Et(11, 25, 4, 0), Minute, 30, 5);
    var both = two.Points();
    Check(both.Length == 2 && both[0].Poc == 10 && both[1].Poc == 15, "a new day starts over");
    Check(DynamicVpoc.At(both, Et(11, 24, 20, 0), false)?.Poc == 10 && DynamicVpoc.At(both, Et(11, 25, 4, 1), false)?.Poc == 15, "each bar shows its own day's");
    Check(DynamicVpoc.At(both, Et(11, 24, 19, 59), false) == null && DynamicVpoc.At(both, Et(11, 25, 4, 0) + 10_000, false) == null, "and nothing before its day has any, not the day before's");
    Check(DynamicVpoc.At(both, Et(11, 25, 4, 0) + 10_000, true)?.Poc == 15, "but the chart's latest bar shows the minute still running");
    Check(DynamicVpoc.At([], t0, true) == null, "no points, nothing to show");
    two.CoveredFromMs = Et(11, 25, 4, 0);
    Check(two.Points() is [{ Poc: 15 }], "a day that isn't complete isn't shown");

    var bySession = new DynamicVpoc(1, 0.7, new EtSessions(each)) { CoveredFromMs = 0 };
    bySession.Set(Et(11, 24, 9, 29), Minute, 20, 1000);
    bySession.Set(Et(11, 24, 9, 30), Minute, 30, 5);
    Check(bySession.Points()[^1].Poc == 15, "by session, regular hours start over too");

    var far = One(0.01);
    far.Set(t0, Minute, 100, 5);
    far.Set(t0 + Minute, Minute, 100_000_000, 1);
    Check(far.Points().Length == 0, "a price absurdly far off isn't worked out, rather than run out of memory");

    // Brought up to the whole market's minutes.
    RangeBar Bar(int minute, double low, double high, double volume) => new(t0 + (minute * Minute), low, high, low, high, volume);
    DynamicVpoc Rows(params (int Minute, double Price, double Volume)[] rows)
    {
        var made = One(0.01);
        foreach (var (minute, price, volume) in rows)
            made.Set(t0 + (minute * Minute), Minute, (long)Math.Round(price * 200), volume);
        return made;
    }

    double PocOf(DynamicVpoc of) => of.Points()[^1].Poc;
    bool Counts(DynamicVpoc of, double seen, double counted) => Math.Abs(of.Shares().Seen - seen) < 1e-6 && Math.Abs(of.Shares().Counted - counted) < 1e-6;

    var market = Rows((0, 1.00, 100), (1, 1.01, 150));
    Check(PocOf(market) == 1.01 && Counts(market, 250, 250), "by the rows alone, 150 shares pass 100");
    market.SetMarket([Bar(0, 1, 1, 300), Bar(1, 1.01, 1.01, 200)], t0 + (2 * Minute));
    Check(PocOf(market) == 1.00 && Counts(market, 250, 500), "but not when the market traded 300 in the first minute and 200 in the second");
    market.SetMarket([Bar(0, 1, 1, 300), Bar(1, 1.01, 1.01, 301)], t0 + (2 * Minute));
    Check(PocOf(market) == 1.01 && market.Points()[^1].EndMs == t0 + (2 * Minute), "the market's count read again takes the old one's place");
    market.SetMarket([Bar(0, 1, 1, 300), Bar(1, 1.01, 1.01, 301)], t0 + (2 * Minute) - 1);
    Check(Counts(market, 250, 300 + 450), "a minute that isn't over by when it was read counts at the rate of those before it, not by its bar");

    var split = Rows((0, 1.00, 100), (0, 1.02, 300));
    split.SetMarket([Bar(0, 1, 1.02, 800)], t0 + Minute);
    Check(PocOf(split) == 1.02 && Counts(split, 400, 800), "a minute's shares go to its prices as its rows have them");

    var thin = Rows((0, 1.00, 10), (1, 1.05, 39.9));
    thin.SetMarket([Bar(0, 1, 1.09, 1000), Bar(1, 1.05, 1.05, 39.9)], t0 + (2 * Minute));
    Check(PocOf(thin) == 1.00 && Counts(thin, 49.9, 1039.9), "with 10 of a minute's 1,000 the rows stand for 40, and the rest are 96 at each of its ten prices: 136 at 1.00, over 1.05's 135.9");
    thin.SetMarket([Bar(0, 1, 1.09, 1000), Bar(1, 1.05, 1.05, 40.1)], t0 + (2 * Minute));
    Check(PocOf(thin) == 1.05, "and under its 136.1");

    var alone = Rows((0, 1.00, 400), (2, 1.00, 10));
    alone.SetMarket([Bar(0, 1, 1, 400), Bar(1, 1.02, 1.03, 1000), Bar(2, 1, 1, 10)], t0 + (3 * Minute));
    Check(Counts(alone, 410, 1410) && alone.Points() is [{ Poc: 1.00 }, { Poc: 1.02 } second2] && second2.EndMs == t0 + (2 * Minute), "a minute with no rows goes evenly over the prices the market traded at in it");
    var after = Rows((0, 1.00, 400));
    after.SetMarket([Bar(0, 1, 1, 400), Bar(1, 1.02, 1.02, 1000)], t0 + (2 * Minute));
    Check(PocOf(after) == 1.02 && Counts(after, 400, 1400), "one after the last row as well");
    after.SetMarket([Bar(0, 1, 1, 400), Bar(1, 1.02, 1.02, 1000)], t0 + Minute);
    Check(PocOf(after) == 1.00 && Counts(after, 400, 400), "but not before it's over");

    var rate = Rows([.. Enumerable.Range(0, 12).Select(i => (i, 1.00, 100.0)), (12, 1.01, 100.0)]);
    rate.SetMarket(Enumerable.Range(0, 12).Select(i => Bar(i, 1, 1, i < 2 ? 400 : 150)), t0 + (12 * Minute));
    Check(Counts(rate, 1300, 800 + 1500 + 150), "a running minute counts at the rate of the last ten, whatever the ones before them were");
    var fresh = Rows((0, 1.00, 100));
    fresh.SetMarket([], t0);
    Check(Counts(fresh, 100, 100), "with no minute to go by, as its rows are");

    var more = Rows((0, 1.00, 500), (1, 1.01, 50));
    more.SetMarket([Bar(0, 1, 1, 100)], t0 + (2 * Minute));
    Check(Counts(more, 550, 150), "rows with more than the market's count come down to it, and a minute it has none for stays as it is");

    var five = One(0.01);
    five.Set(t0, 5 * Minute, 200, 100);
    five.Set(t0, 5 * Minute, 204, 50);
    five.SetMarket(Enumerable.Range(0, 5).Select(i => Bar(i, 1, 1.02, 60)), t0 + (5 * Minute));
    Check(Counts(five, 150, 300) && PocOf(five) == 1.00, "rows of five minutes go by the market's five");

    // Against the long way, on made-up rows and minutes.
    var dice = new Random(11);
    int differ = 0, compared = 0;
    for (int round = 0; round < 60; round++)
    {
        var made = One(0.01);
        var byMinute = new SortedDictionary<int, Dictionary<long, double>>();
        var minutes = new List<RangeBar>();
        int count = 40, known = dice.Next(20, 41);
        for (int i = 0; i < count; i++)
        {
            double centre = 2 + (dice.Next(0, 40) / 100.0);
            int low = dice.Next(0, 4), high = dice.Next(0, 4);
            if (dice.Next(8) != 0)
                minutes.Add(new RangeBar(t0 + (i * Minute), centre, centre + (high / 100.0), centre - (low / 100.0), centre, dice.Next(1, 4000)));
            if (dice.Next(6) == 0)
                continue;

            var levels = byMinute[i] = new();
            for (int n = dice.Next(1, 6); n > 0; n--)
                levels[(long)Math.Round((centre - (low / 100.0)) * 200) + dice.Next(0, ((low + high) * 2) + 1)] = dice.Next(1, 900);
            foreach (var (level, volume) in levels)
                made.Set(t0 + (i * Minute), Minute, level, volume);
        }

        long toMs = t0 + (known * Minute);
        made.SetMarket(minutes, toMs);
        var drawn = made.Points();
        var at = new SortedDictionary<long, double>();
        var past = new List<(double Whole, double Seen)>();
        long poc = long.MinValue;
        for (int i = 0; i < count; i++)
        {
            byMinute.TryGetValue(i, out var levels);
            var bar = minutes.Where(m => m.TimeMs == t0 + (i * Minute) && i < known).Select(m => (RangeBar?)m).FirstOrDefault();
            if (levels == null && bar == null)
                continue;

            double seen = levels?.Values.Sum() ?? 0, whole = bar?.Volume ?? 0;
            double times = whole > 0 ? seen > 0 ? Math.Min(4, whole / seen) : 0 : i < known || past.Count == 0 ? 1 : Math.Min(4, past.TakeLast(10).Sum(x => x.Whole) / past.TakeLast(10).Sum(x => x.Seen));
            foreach (var (level, volume) in levels ?? [])
            {
                long cent = (long)Math.Floor((level + 1) / 2.0);
                at[cent] = at.GetValueOrDefault(cent) + (volume * times);
            }

            if (bar is RangeBar b)
            {
                long bottom = (long)Math.Round(b.Low * 100), top = (long)Math.Round(b.High * 100);
                for (long cent = bottom; cent <= top; cent++)
                    at[cent] = at.GetValueOrDefault(cent) + (Math.Max(0, whole - (seen * times)) / (top - bottom + 1));
                if (seen > 0)
                    past.Add((whole, seen));
            }

            double best = at.Values.Max();
            if (poc == long.MinValue || at[poc] < best - 1e-6)
                poc = at.First(a => a.Value > best - 1e-6).Key;
            compared++;
            if (!(DynamicVpoc.At(drawn, t0 + ((i + 1) * Minute), false) is { } shown && Math.Abs(shown.Poc - (poc / 100.0)) < 1e-9))
                differ++;
        }

        if (Math.Abs(made.Shares().Counted - at.Values.Sum()) > 1e-3)
            differ++;
    }

    Check(compared > 1_500 && differ == 0, $"the long way agrees at the end of each of {compared:#,0} made-up minutes ({differ} not)");

    // A made-up stock's whole day of trades, as a stand-in server splits it by price.
    var rng = new Random(5);
    var tape = new List<(long Time, double Price, double Size)>();
    double last = 4;
    long open = Et(11, 24, 4, 0);
    for (int minute = 0; minute < 500; minute++)
    {
        last = Math.Max(1, last * (1 + ((rng.NextDouble() - 0.5) * 0.02)));
        for (int n = rng.Next(0, 9); n > 0; n--)
        {
            double price = Math.Round(last * (1 + ((rng.NextDouble() - 0.5) * 0.01)), rng.Next(3) == 0 ? 4 : 2);
            tape.Add((open + (minute * Minute) + rng.Next(0, 60_000), price, 1 + rng.Next(0, 900)));
        }
    }

    // The long way: every trade to the end of each minute, at its nearest cent.
    (double Poc, double Volume) LongWay(long endMs)
    {
        double poc = 0;
        var at = new SortedDictionary<long, double>();
        foreach (var minute in tape.Where(t => t.Time < endMs).GroupBy(t => t.Time / Minute).OrderBy(g => g.Key))
        {
            foreach (var (_, price, size) in minute)
            {
                long cent = ((long)Math.Floor((price / 0.005) + 1e-6) + 1) / 2;
                at[cent] = at.GetValueOrDefault(cent) + size;
            }

            double best = at.Values.Max();
            if (poc == 0 || at[(long)Math.Round(poc * 100)] < best)
                poc = at.First(a => a.Value == best).Key / 100.0;
        }

        return (poc, at.Values.Sum());
    }

    foreach (int limit in new[] { 100_000, 1_000, 700 })
    {
        string how = limit > 10_000 ? "all in one snapshot" : $"a server that sends only the newest {limit:#,0} rows";
        using var server = new StandInCandles(limit, tape);
        var feed = new VolumeAtPriceFeed(cap: limit - 20, linger: TimeSpan.FromSeconds(1), quietLimit: TimeSpan.FromSeconds(20));
        var owner = new object();
        feed.Start(owner, server.Token, id => id);
        var got = new VpocRows();
        using var stop = feed.Subscribe("TEST", 0.01, open, got.Take);
        await Until(() => got.CoveredFromMs == open, 10_000);
        Check(got.CoveredFromMs == open, $"{how}: the whole day is covered ({string.Join(", ", server.Asked)})");
        Check(Math.Abs(got.Rows.Values.Sum() - tape.Sum(t => t.Size)) < 0.5, $"{how}: every share once ({got.Rows.Values.Sum():#,0})");

        var vpoc = got.Vpoc();
        var points = vpoc.Points();
        int wrong = 0, tried = 0;
        foreach (long lengthMs in got.Rows.Keys.Select(k => k.LengthMs).Distinct())
        {
            foreach (long end in got.Rows.Keys.Where(k => k.LengthMs == lengthMs).Select(k => k.TimeMs + k.LengthMs).Distinct())
            {
                tried++;
                wrong += DynamicVpoc.At(points, end, false) is { } p && Math.Abs(p.Poc - LongWay(end).Poc) < 1e-9 ? 0 : 1;
            }
        }

        // Coarser rows can settle a tie differently from the minutes in them, and only then.
        Check(tried > 60 && wrong <= (limit > 10_000 ? 0 : 1), $"{how}: at the end of each of {tried} periods it's the price with the most shares ({wrong} not)");

        // Live: the last minute's row grows, and the far end of the day trades.
        long lastMinute = open + (500 * Minute);
        server.Trade("TEST", (lastMinute + 5_000, 2.5, 5_000_000));
        await Until(() => got.Vpoc().Points()[^1].Poc == 2.5, 5_000);
        Check(got.Vpoc().Points()[^1] is { Poc: 2.5 } lived && lived.EndMs == lastMinute + Minute && got.WholeCount <= 3, $"{how}: a live trade big enough moves it, sent as a change");
        server.Trade("TEST", (lastMinute + 6_000, 2.6, 9_000_000));
        await Until(() => got.Vpoc().Points()[^1].Poc == 2.6, 5_000);
        Check(got.Vpoc().Points()[^1].Poc == 2.6, $"{how}: and again in the same minute");

        // A second chart gets what's there at once, and asks the server for nothing.
        int asked = server.Asked.Count;
        var second = new VpocRows();
        var stopSecond = feed.Subscribe("TEST", 0.01, open, second.Take);
        Check(second.CoveredFromMs == open && second.Rows.Values.Sum() == got.Rows.Values.Sum() && server.Asked.Count == asked, $"{how}: a second chart has it at once, from what the first one asked for");
        stopSecond.Dispose();

        // The socket drops with trades missed meanwhile.
        int wholes = got.WholeCount;
        server.Drop();
        server.Trade("TEST", (lastMinute + 70_000, 2.7, 20_000_000));
        await Until(() => got.WholeCount > wholes && got.CoveredFromMs == open && got.Vpoc().Points()[^1].Poc == 2.7, 8_000);
        Check(got.Vpoc().Points()[^1].Poc == 2.7 && Math.Abs(got.Rows.Values.Sum() - server.Volume) < 0.5, $"{how}: after a dropped socket it has what it missed, and every share once");

        stop.Dispose();
        await Until(() => server.Dropped.Contains("TEST{=m,pl=0.005}"), 5_000);
        Check(server.Dropped.Contains("TEST{=m,pl=0.005}"), $"{how}: with no chart on it any more, the server is told to stop");
        await feed.StopAsync(new object());
        Check(server.Sockets == 1, $"{how}: another connection's stop leaves it be");
        await feed.StopAsync(owner);
        await Until(() => server.Sockets == 0, 3_000);
        Check(server.Sockets == 0, $"{how}: and its own stops it");
    }

    using (var server = new StandInCandles(200, tape))
    {
        var feed = new VolumeAtPriceFeed(cap: 180);
        var owner = new object();
        feed.Start(owner, server.Token, id => id);
        var got = new VpocRows();
        using var stop = feed.Subscribe("TEST", 0.01, open, got.Take);
        await Until(() => got.WholeCount == 3, 8_000);
        Check(got.WholeCount == 3 && got.CoveredFromMs > open && got.Rows.Keys.All(k => k.TimeMs >= got.CoveredFromMs) && got.Vpoc().Points().Length == 0,
            "a day even the coarsest rows can't cover isn't drawn from part of it");
        await feed.StopAsync(owner);
    }

    using (var server = new StandInCandles(100_000, tape) { Silent = true })
    {
        var feed = new VolumeAtPriceFeed(quietLimit: TimeSpan.FromMilliseconds(500));
        var owner = new object();
        feed.Start(owner, server.Token, id => id);
        var got = new VpocRows();
        using var stop = feed.Subscribe("TEST", 0.01, open, got.Take);
        await Task.Delay(6_500);
        int asked = server.Asked.Count;
        Check(asked is >= 2 and <= 5, $"a stock the server doesn't answer for is asked for again, less and less often ({asked} times in 6.5 s)");
        server.Silent = false;
        await Until(() => got.CoveredFromMs == open, 10_000);
        Check(got.CoveredFromMs == open, "and comes when it does answer");
        await feed.StopAsync(owner);
    }

    Check(VolumeAtPriceShare.SymbolOf("WHLR | tasty") == "WHLR" && VolumeAtPriceShare.SymbolOf("BRK/B | tasty") == "BRK/B" && VolumeAtPriceShare.SymbolOf("WHLR") == "WHLR",
        "a chart's symbol is asked for by the connection's name for it, without where it came from");
    Check(VolumeAtPriceFeed.CandleSymbol("F", 0.00005, 1) == "F{=5m,pl=0.00005}" && VolumeAtPriceFeed.CandleSymbol("F", 0.25, 0) == "F{=m,pl=0.25}", "the rows are asked for in plain decimals");
    Check(VolumeAtPriceFeed.WholeFrom(t0 + (3 * Minute), Minute, 5 * Minute) == t0 + (5 * Minute) && VolumeAtPriceFeed.WholeFrom(t0 + (4 * Minute), Minute, 5 * Minute) == t0 + (5 * Minute),
        "past the oldest minute, which may be cut short, the finer rows take over at a coarser one's start");

    // Through the process to the chart's side: nothing before the connection offers it, then the one source for every chart.
    using (var server = new StandInCandles(100_000, tape))
    {
        long today = EtSessions.DayStart(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 0);
        server.Shift(today - open);
        var settings = new VpocSettings(0.01, 0.7, [four], 1);
        VolumeAtPriceShare.Offered = null;
        var source = VpocSource.For("TEST", settings);
        await Task.Delay(700);
        Check(source.Points.Length == 0 && !VpocSource.Offered, "with no connection to ask, there's no line");

        var feed = new VolumeAtPriceFeed(linger: TimeSpan.FromSeconds(1));
        var owner = new object();
        feed.Start(owner, server.Token, id => id);
        VolumeAtPriceShare.Offered = feed.Subscribe;
        int changes = 0;
        source.Changed += () => Interlocked.Increment(ref changes);
        await Until(() => source.Points.Length > 0, 8_000);
        Check(source.Points.Length > 0 && changes > 0 && source.Points[^1].Poc == LongWay(long.MaxValue).Poc, "once it's offered, the line comes by itself");
        var again = VpocSource.For("TEST", new VpocSettings(0.01, 0.7, [four], 1));
        Check(ReferenceEquals(source, again) && !ReferenceEquals(source, VpocSource.For("TEST", settings with { ValueAreaShare = 0.6 })), "charts with the same settings share one, others don't");
        again.Close();
        source.Close();
        VpocSource.For("TEST", settings with { ValueAreaShare = 0.6 }).Close();
        VpocSource.For("TEST", settings with { ValueAreaShare = 0.6 }).Close();

        // With the whole market's minutes: waited for, then counted; done without when they don't come.
        int reads = 0;
        var answer = new TaskCompletionSource<RangeBar[]>();
        var whole = VpocSource.For("TEST", settings with { ValueAreaShare = 0.5 }, (from, to) =>
        {
            Interlocked.Increment(ref reads);
            return from == today ? answer.Task.Result : [];
        });
        await Task.Delay(2_500);
        Check(whole.Points.Length == 0 && whole.Arrived && reads == 1, "the line waits for the market's minutes, asked for once");
        answer.SetResult([.. Enumerable.Range(0, 500).Select(i => new RangeBar(today + (i * Minute), 3, 3, 3, 3, 1_000_000))]);
        await Until(() => whole.Points.Length > 0, 3_000);
        var counted = whole.Shares();
        int over = (int)Math.Clamp((whole.MarketToMs - today) / Minute, 0, 500);
        Check(whole.Points.Length > 0 && whole.MarketReads == 1 && whole.MarketToMs % Minute == 0 && (over == 0 || Math.Abs(counted.Counted - (over * 1_000_000.0)) < counted.Counted * 0.5),
            $"and counts them when they come ({counted.Seen:#,0} shares by price to {counted.Counted:#,0} by {over} minutes)");
        whole.Close();

        var clock = Stopwatch.StartNew();
        var without = VpocSource.For("TEST", settings with { ValueAreaShare = 0.4 }, (_, _) => throw new InvalidOperationException("none to be had"));
        await Until(() => without.Points.Length > 0, 12_000);
        Check(without.Points.Length > 0 && without.MarketReads == 0 && clock.ElapsedMilliseconds is > 6_000 and < 11_000, $"without them it's drawn from the rows alone, after {clock.ElapsedMilliseconds / 1000.0:0.0} s");
        without.Close();
        VolumeAtPriceShare.Offered = null;
        await feed.StopAsync(owner);
    }
}

async Task Until(Func<bool> done, int ms)
{
    for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < ms && !done(); )
        await Task.Delay(20);
}

// The rows behind the VPOC from tastytrade itself, against its plain candles' volume. Read-only.
async Task RunVpocLive(string[] symbols)
{
    using var client = api();
    var history = new HistoryClient(async (force, ct) => await client.GetQuoteTokenAsync(ct));
    var feed = new VolumeAtPriceFeed();
    var owner = new object();
    feed.Start(owner, async (force, ct) => await client.GetQuoteTokenAsync(ct), id => id);
    foreach (var symbol in symbols)
    {
        long from = EtSessions.DayStart(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 2);
        var plain = await history.LoadAsync(symbol + "{=1m}", DateTimeOffset.FromUnixTimeMilliseconds(from).UtcDateTime, DateTime.UtcNow, CancellationToken.None);
        double step = DynamicVpoc.AutoStep(plain[^1].Close);
        var got = new VpocRows { Step = step };
        var clock = Stopwatch.StartNew();
        using var stop = feed.Subscribe(symbol, step, from, got.Take);
        await Until(() => got.CoveredFromMs == from, 30_000);
        long ms = clock.ElapsedMilliseconds;
        var lengths = got.Rows.GroupBy(r => r.Key.LengthMs).OrderBy(g => g.Key).Select(g => $"{g.Key / 60_000}m: {g.Count():#,0} rows from {DateTimeOffset.FromUnixTimeMilliseconds(g.Min(r => r.Key.TimeMs)):MM-dd HH:mm}");
        long until = plain[^1].TimeMs;
        double rows = got.Rows.Where(r => r.Key.TimeMs < until).Sum(r => r.Value), bars = plain.Where(b => b.TimeMs < until).Sum(b => b.Volume);
        Console.WriteLine($"{symbol} by {step} in {ms} ms, covered from {DateTimeOffset.FromUnixTimeMilliseconds(got.CoveredFromMs):MM-dd HH:mm} UTC; {string.Join("; ", lengths)}");
        Check(got.CoveredFromMs == from && Math.Abs(rows - bars) <= bars * 0.001, $"{symbol}: {rows:#,0} shares by price, {bars:#,0} in the plain 1-minute bars");
        foreach (var p in got.Vpoc().Points().GroupBy(p => p.SessionStartMs).Select(g => g.Last()))
            Console.WriteLine($"   day from {DateTimeOffset.FromUnixTimeMilliseconds(p.SessionStartMs):MM-dd HH:mm} UTC: VPOC {p.Poc}, value area {p.Low} to {p.High}");
    }

    await feed.StopAsync(owner);
    await history.StopAsync();
}

// The VPOC as a chart gets it, brought up to the whole market's minutes as IBKR has them, through the second reading of
// them, against the same without. Read-only.
async Task RunVpocMarketLive(int port, string[] symbols)
{
    var ibkr = new IbkrClient(new IbkrConfig(true, "127.0.0.1", port, 88, IbkrConfig.Load().AllowLiveAccount));
    ibkr.SetSink(new IbkrTestSink());
    ibkr.Start();
    await Until(() => ibkr.State == IbkrState.Live, 15_000);
    Check(ibkr.State == IbkrState.Live, "live on the real Gateway");

    using var client = api();
    var history = new HistoryClient(async (force, ct) => await client.GetQuoteTokenAsync(ct));
    var feed = new VolumeAtPriceFeed();
    var owner = new object();
    feed.Start(owner, async (force, ct) => await client.GetQuoteTokenAsync(ct), id => id);
    VolumeAtPriceShare.Offered = feed.Subscribe;

    // As the plugin loads a 1-minute chart.
    RangeBar[] Minutes(string symbol, long fromMs, long toMs)
    {
        var from = DateTimeOffset.FromUnixTimeMilliseconds(fromMs).UtcDateTime;
        var to = DateTimeOffset.FromUnixTimeMilliseconds(toMs).UtcDateTime;
        var candles = history.LoadAsync(symbol + "{=1m}", from, to, CancellationToken.None).Result;
        var bars = ibkr.LoadBarsAsync(symbol, "1 min", IbkrBars.Duration((long)(to - from).TotalSeconds), "", CancellationToken.None).Result;
        return [.. IbkrBars.Overlay(candles, bars.Where(b => b.TimeMs >= fromMs)).Select(b => new RangeBar(b.TimeMs, b.Open, b.High, b.Low, b.Close, b.Volume))];
    }

    foreach (var symbol in symbols)
    {
        long today = EtSessions.DayStart(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 0);
        var plain = await history.LoadAsync(symbol + "{=1m}", DateTimeOffset.FromUnixTimeMilliseconds(today).UtcDateTime, DateTime.UtcNow, CancellationToken.None);
        var settings = new VpocSettings(DynamicVpoc.AutoStep(plain[^1].Close), 0.7, [new TimeSpan(4, 0, 0)], 3);
        var without = VpocSource.For(symbol, settings with { ValueAreaShare = 0.7000001 });
        var whole = VpocSource.For(symbol, settings, (from, to) => Minutes(symbol, from, to));
        await Until(() => whole.MarketReads == 2 && without.Points.Length > 0, 90_000);
        var bars = Minutes(symbol, today, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await Task.Delay(1_500);
        var (seen, counted) = whole.Shares();
        double market = bars.Where(b => b.TimeMs + 60_000 <= whole.MarketToMs).Sum(b => b.Volume);
        Console.WriteLine($"{symbol} by {settings.Step}: {seen:#,0} shares by price brought up to {counted:#,0}; IBKR's minutes to {DateTimeOffset.FromUnixTimeMilliseconds(whole.MarketToMs):HH:mm} UTC are {market:#,0}");
        Check(whole.MarketReads == 2 && counted >= market * 0.999 && counted <= market * 1.25, $"{symbol}: read again after a minute, and every share of the market's minutes counted, with the running one");
        foreach (var (name, source) in new[] { ("rows alone", without), ("whole market", whole) })
        {
            foreach (var p in source.Points.GroupBy(p => p.SessionStartMs).Select(g => g.Last()))
                Console.WriteLine($"   {name,12}, day from {DateTimeOffset.FromUnixTimeMilliseconds(p.SessionStartMs):MM-dd HH:mm} UTC: VPOC {p.Poc}, value area {p.Low} to {p.High}");
        }

        whole.Close();
        without.Close();
    }

    VolumeAtPriceShare.Offered = null;
    await feed.StopAsync(owner);
    await history.StopAsync();
    await ibkr.StopAsync();
}

// Fixed range volume profiles: the arithmetic against what TradingView publishes about FRVP, and the ranges kept.
void RunFixedProfile()
{
    const long Minute = 60_000;
    long t0 = new DateTimeOffset(2026, 11, 25, 9, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    // Its own examples: 100 ticks for 25 rows is 4 a row; for 30 it's 3, whose 34 rows are nearer 30 than 4's 25.
    Check(FixedProfile.TicksEach(100, 25) == 4 && FixedProfile.TicksEach(100, 30) == 3, "100 ticks are 4 a row for 25 rows and 3 for 30");
    Check(FixedProfile.TicksEach(20, 24) == 1 && FixedProfile.TicksEach(48, 24) == 2 && FixedProfile.TicksEach(1, 24) == 1, "never less than a tick a row");
    var thirty = FixedProfile.Of([new(t0, 10, 11, 10, 11, 1000)], 0.01, 30, false, 0.7, false);
    Check(thirty.Rows == 34 && thirty.TicksPerRow == 3 && Math.Abs(thirty.Top(33) - thirty.Bottom(33) - 0.02) < 1e-9 && Math.Abs(thirty.Top(32) - thirty.Bottom(32) - 0.03) < 1e-9,
        "10 to 11, 101 prices, in 30 rows is 34: 33 of 3 prices and the last of 2");
    var each = FixedProfile.Of([new(t0, 200, 300, 200, 300, 1000)], 0.01, 25, true, 0.7, false);
    Check(each.Rows == 401 && each.TicksPerRow == 25, "200 to 300 at 25 prices a row is 401 rows, the last for 300 alone");

    // A bar over several rows: its volume goes evenly to its prices, and so to their rows.
    var one = FixedProfile.Of([new(t0, 10.00, 10.09, 10.00, 10.05, 1000), new(t0, 10.02, 10.04, 10.02, 10.02, 300), new(t0, 10.03, 10.03, 10.03, 10.02, 50)], 0.01, 5, false, 0.7, false);
    Check(one.Rows == 5 && one.TicksPerRow == 2 && one.Up.Select(v => Math.Round(v)).SequenceEqual([200.0, 400, 300, 200, 200]) && Math.Abs(one.Down[1] - 50) < 1e-6,
        "a bar's volume goes evenly to its prices, and so to their rows; one at a single price goes to its row");
    var partly = FixedProfile.Of([new(t0, 10, 10.09, 10, 10.09, 1), new(t0, 10.01, 10.05, 10.01, 10.02, 500)], 0.01, 5, false, 0.7, false);
    Check(Math.Abs(partly.Up[0] - 100.2) < 1e-6 && Math.Abs(partly.Up[1] - 200.2) < 1e-6 && Math.Abs(partly.Up[2] - 200.2) < 1e-6, "a row with some of a bar's prices takes their share of it");
    var edge = FixedProfile.Of([new(t0, 10, 10.10, 10, 10.10, 1.1), new(t0, 10.04, 10.04, 10.04, 10.04, 70), new(t0, 10.10, 10.10, 10.10, 10.10, 9)], 0.01, 5, false, 0.7, false);
    Check(edge.Rows == 6 && Math.Abs(edge.Up[2] - 70.2) < 1e-6 && Math.Abs(edge.Up[4] - 0.2) < 1e-6 && Math.Abs(edge.Up[5] - 9.1) < 1e-6,
        "a price is its own row's, and the high isn't put in with the price under it");
    Check(Math.Abs(edge.Bottom(0) - 9.995) < 1e-9 && Math.Abs(edge.Top(5) - 10.105) < 1e-9 && Math.Abs(edge.Middle(5) - 10.10) < 1e-9 && Math.Abs(edge.Middle(2) - 10.045) < 1e-9,
        "rows are drawn centred on their prices, half a tick past the lowest and the highest");
    var between = FixedProfile.Of([new(t0, 5.004, 5.0049, 5.004, 5.0049, 10), new(t0, 5.0051, 5.0051, 5.0051, 5.0051, 5)], 0.01, 1, true, 0.7, false);
    Check(between.Rows == 2 && between.Up[0] == 10 && between.Up[1] == 5 && Math.Abs(between.Middle(0) - 5.00) < 1e-9, "a price between two ticks counts at the nearer");

    // Up and down.
    var ways = FixedProfile.Of([new(t0, 5, 5.01, 5, 5.01, 10), new(t0, 5.01, 5.01, 5, 5, 20), new(t0, 5, 5.01, 5, 5, 40)], 0.01, 24, false, 0.7, false);
    Check(ways.Up.Sum() == 50 && ways.Down.Sum() == 20, "a bar that closes at or over its open is up volume, else down");
    var single = FixedProfile.Of([new(t0, 5, 5.01, 5, 5, 40), new(t0, 5, 5.01, 5, 5.01, 10)], 0.01, 24, false, 0.7, true);
    Check(single.Up.Sum() == 10 && single.Down.Sum() == 40, "on a range of one chart bar, only over it");

    // The value area, worked by hand: one price a row.
    FixedProfile Rows(params double[] volumes) => FixedProfile.Of(volumes.Select((v, i) => new RangeBar(t0, 10 + (i * 0.01) + 0.002, 10 + (i * 0.01) + 0.002, 10 + (i * 0.01) + 0.002, 10 + (i * 0.01) + 0.002, v)).ToList(), 0.01, 1, true, 0.7, false);
    var hand = Rows(5, 10, 20, 40, 15, 8, 2);
    Check(hand.Poc == 3 && hand.ValueHigh == 3 && hand.ValueLow == 2, "of 100, the 40 and the 20 under it; the 15 over it would pass 70");
    var level = Rows(10, 10, 50, 10, 10, 10);
    Check((level.ValueLow, level.ValueHigh) == (1, 3), "equal rows: the upper when they're as near, then the nearer");
    var level2 = Rows(6, 6, 50, 6, 6, 6, 20);
    Check((level2.ValueLow, level2.ValueHigh) == (1, 4), "each row once it's taken makes way for the next on its side");
    Check(Rows(95, 5) is { Poc: 0, ValueHigh: 0, ValueLow: 0 }, "a row with more than 70% is the value area by itself");
    Check(Rows(5, 9, 5, 9).Poc == 1 && Rows(9, 1, 9).Poc == 2, "a tie for the most: the nearest the middle, then the upper");
    Check(Math.Abs(hand.Middle(3) - 10.03) < 1e-9 && Math.Abs(hand.Middle(hand.ValueHigh) - 10.03) < 1e-9 && Math.Abs(hand.Middle(hand.ValueLow) - 10.02) < 1e-9,
        "with a price a row, the POC, VAH and VAL lines are on the prices themselves");

    Check(FixedProfile.Of([], 0.01, 24, false, 0.7, false) == null && FixedProfile.Of([new(t0, 5, 5, 5, 5, 0), new(t0, 0, 0, 0, 0, 9)], 0.01, 24, false, 0.7, false) == null, "nothing traded is no profile");
    Check(FixedProfile.Of([new(t0, 1, 1000, 1, 5, 10)], 0.0001, 1, true, 0.7, false) == null, "more than 6,000 rows is none");

    // Against the long way, on made-up bars: every bar's volume handed out a cent at a time, each cent to the row whose
    // drawn top and bottom it's between.
    var rng = new Random(4);
    var bars = new List<RangeBar>();
    double price = 4;
    for (int i = 0; i < 300; i++)
    {
        double open = price;
        price = Math.Max(1, price * (1 + ((rng.NextDouble() - 0.5) * 0.02)));
        bars.Add(new RangeBar(t0 + (i * Minute), open, Math.Max(open, price) * 1.004, Math.Min(open, price) * 0.996, price, rng.Next(0, 9000)));
    }

    var profile = FixedProfile.Of(bars, 0.01, 24, false, 0.7, false);
    var longWay = new double[profile.Rows];
    foreach (var bar in bars)
    {
        long low = (long)Math.Round(bar.Low * 100, MidpointRounding.AwayFromZero), high = (long)Math.Round(bar.High * 100, MidpointRounding.AwayFromZero);
        for (long cent = low; cent <= high; cent++)
            longWay[Enumerable.Range(0, profile.Rows).Single(r => profile.Bottom(r) < cent / 100.0 && cent / 100.0 < profile.Top(r))] += bar.Volume / (high - low + 1);
    }

    double total = bars.Sum(b => b.Volume);
    Check(Math.Abs(Enumerable.Range(0, profile.Rows).Sum(profile.Total) - total) < 1e-6 * total, "every share once");
    Check(Enumerable.Range(0, profile.Rows).All(i => Math.Abs(profile.Total(i) - longWay[i]) < total * 2e-4) && profile.Poc == Array.IndexOf(longWay, longWay.Max()), "and each row what the long way gives it");
    Check(profile.Rows is >= 16 and <= 48 && profile.Bars == bars.Count(b => b.Volume > 0), $"in about 24 rows ({profile.Rows})");
    double held = Enumerable.Range(profile.ValueLow, profile.ValueHigh - profile.ValueLow + 1).Sum(profile.Total);
    Check(held <= 0.7 * total && held > 0.5 * total, "with the value area just under 70%");

    // Which bars.
    long Days(double n) => (long)(n * 1440 * Minute);
    Check(FixedProfile.FirstTimeframe(t0, t0 + (960 * Minute)) == 1 && FixedProfile.FirstTimeframe(t0, t0 + Days(5)) == 1 && FixedProfile.FirstTimeframe(t0, t0 + Days(30)) == 5
        && FixedProfile.FirstTimeframe(t0, t0 + Days(365)) == 30 && FixedProfile.FirstTimeframe(t0, t0 + Days(9000)) == 1440, "a day or a week is 1-minute bars, a month 5-minute, and so on to days");
    Check(FixedProfile.Tick(0.99) == 0.0001 && FixedProfile.Tick(1) == 0.01, "a cent's tick from a dollar up, a hundredth of one under");

    string path = Path.Combine(Path.GetTempPath(), $"fixed-ranges-{Guid.NewGuid():N}.json");
    try
    {
        var ranges = new FixedRanges(path, t0);
        var changed = new List<string>();
        ranges.Changed += changed.Add;
        var a = ranges.Add("AAA", t0, t0 + 9000);
        var b = ranges.Add("AAA", t0, t0 + 5000);
        ranges.Add("BBB", t0, t0 + 1000);
        Check(a.StartMs == t0 && a.EndMs == t0 + 9000 && a.Id != b.Id && ranges.Of("AAA").Length == 2 && ranges.Of("ZZZ").Length == 0, "ranges are kept by stock");
        ranges.Replace("AAA", a with { StartMs = t0 + 2000, ExtendRight = true });
        ranges.Remove("AAA", b.Id);
        ranges.Remove("AAA", 999);
        Check(ranges.Of("AAA") is [{ } moved] && moved == new FixedRange(a.Id, t0 + 2000, t0 + 9000, true) && changed.SequenceEqual(["AAA", "AAA", "BBB", "AAA", "AAA"]), "they move, extend and go, and every chart of the stock hears of it");
        var again = new FixedRanges(path, t0);
        Check(again.Of("AAA").SequenceEqual(ranges.Of("AAA")) && again.Of("BBB").Length == 1 && again.Add("AAA", 1, 2).Id > b.Id, "they're there after a restart, and a new one is its own");
        again.Add("CCC", t0, t0 + 1000, extendRight: true);
        Check(new FixedRanges(path, t0).Of("CCC") is [{ ExtendRight: true, StartMs: var s, EndMs: var e }] && s == t0 && e == t0 + 1000, "one placed to the newest candle is built on after a restart too");
        Check(new FixedRanges(path, t0 + Days(31)).Of("AAA").Length == 0, "until they're over 30 days old");
        foreach (string damaged in new[] { "{ not json", "null", "{\"AAA\":null}", "" })
        {
            File.WriteAllText(path, damaged);
            Check(new FixedRanges(path, t0).Of("AAA").Length == 0, $"a damaged file ({damaged}) is no ranges, not a failure");
        }
    }
    finally
    {
        File.Delete(path);
    }
}

// MACD-V and where it crosses its signal line, for the marks on the price chart.
void RunMacdV()
{
    DateTime Min(int n) => new DateTime(2026, 11, 24, 14, 30, 0, DateTimeKind.Utc).AddMinutes(n);
    var m = new MacdV();
    m.Update(Min(0), 5, 5, 5);
    m.Update(Min(1), 5, 5, 5);
    Check(m.Line == 0 && m.Signal == 0, "flat from the start: 0, not a division by no range");

    // Against the same thing the long way: EMAs and Wilder's range over the whole series.
    var rng = new Random(11);
    var highs = new List<double>();
    var lows = new List<double>();
    var closes = new List<double>();
    double price = 4;
    for (int i = 0; i < 400; i++)
    {
        price *= 1 + ((rng.NextDouble() - 0.49) * 0.02);
        closes.Add(price);
        highs.Add(price * (1 + (rng.NextDouble() * 0.01)));
        lows.Add(price * (1 - (rng.NextDouble() * 0.01)));
    }

    (double[] Line, double[] Signal) LongWay()
    {
        double[] Ema(IReadOnlyList<double> v, double alpha)
        {
            var e = new double[v.Count];
            for (int i = 0; i < v.Count; i++)
                e[i] = i == 0 ? v[0] : (alpha * v[i]) + ((1 - alpha) * e[i - 1]);
            return e;
        }

        var ranges = closes.Select((c, i) => i == 0 ? highs[0] - lows[0] : new[] { highs[i] - lows[i], Math.Abs(highs[i] - closes[i - 1]), Math.Abs(lows[i] - closes[i - 1]) }.Max()).ToList();
        var fastLine = Ema(closes, 2.0 / 13);
        var slowLine = Ema(closes, 2.0 / 27);
        var range = Ema(ranges, 1.0 / 26);
        var line = closes.Select((_, i) => 100 * (fastLine[i] - slowLine[i]) / range[i]).ToArray();
        return (line, Ema(line, 2.0 / 10));
    }

    var (want, wantSignal) = LongWay();
    m.Clear();
    var gaps = new Crossovers();
    double worst = 0;
    for (int i = 0; i < closes.Count; i++)
    {
        // Each bar forms first, so a bar's own earlier prices mustn't count.
        m.Update(Min(i), closes[i] * 1.02, closes[i] * 0.97, closes[i] * 1.01);
        m.Update(Min(i), highs[i], lows[i], closes[i]);
        worst = Math.Max(worst, Math.Max(Math.Abs(m.Line - want[i]), Math.Abs(m.Signal - wantSignal[i])));
        gaps.Set(Min(i), m.Line - m.Signal);
    }
    Check(worst < 1e-9, $"MACD-V and its signal are the EMAs' difference over Wilder's range, and its EMA, however often a bar changes (off by {worst:0.0e0})");

    int ups = 0, downs = 0, wrong = 0;
    for (int i = 1; i < closes.Count; i++)
    {
        int at = gaps.At(Min(i - 1), Min(i));
        double was = want[i - 1] - wantSignal[i - 1], now = want[i] - wantSignal[i];
        wrong += at != (was <= 0 && now > 0 ? 1 : was >= 0 && now < 0 ? -1 : 0) ? 1 : 0;
        ups += at > 0 ? 1 : 0;
        downs += at < 0 ? 1 : 0;
    }
    Check(wrong == 0 && ups > 3 && Math.Abs(ups - downs) <= 1, $"each crossing is found, up and down in turn ({ups} up, {downs} down)");

    var c = new Crossovers();
    c.Set(Min(0), -1);
    c.Set(Min(1), 0);
    c.Set(Min(2), 2);
    c.Set(Min(3), 3);
    c.Set(Min(4), -0.5);
    Check(c.At(Min(0), Min(1)) == 0 && c.At(Min(1), Min(2)) == 1 && c.At(Min(2), Min(3)) == 0 && c.At(Min(3), Min(4)) == -1, "up from 0 or less to more, down from 0 or more to less, and nothing between");
    Check(c.At(Min(4), Min(5)) == 0 && c.At(Min(9), Min(4)) == 0, "a bar it hasn't got is no crossing");
    c.Set(Min(4), 1);
    Check(c.At(Min(3), Min(4)) == 0, "a forming bar that crosses back loses its mark");
    c.Clear();
    Check(c.At(Min(1), Min(2)) == 0, "and starting over forgets them");

    m.Update(Min(5), 4, 4, 4);
    Check(m.Line == 0 && m.Signal == 0, "an earlier bar, as when the chart reloads, starts it over");
}

// Quantower's log price scale (LogScale, 2026-12-02): a price turned into the scale's own number from the chart's start
// price and back, for everything drawn at a price. The numbers are TWG's charts and Quantower's own tags that day.
void RunLogScale()
{
    bool Near(double a, double b) => Math.Abs(a - b) < 0.005;
    Check(Near(LogScale.ToChart(2.2753, 40.17, 2), -4.14) && Near(LogScale.ToChart(1.8976, 40.17, 2), -4.40) && Near(LogScale.ToChart(3.161, 40.17, 2), -3.67),
        "from the first bar's close (40.17, the 15m chart): -4.14, -4.40 and -3.67, as Quantower's tags read");
    Check(Near(LogScale.ToChart(4.13, 3.80, 2), 0.12) && Near(LogScale.ToChart(4.07, 3.80, 2), 0.10) && Near(LogScale.ToChart(3.62, 3.80, 2), -0.07) && LogScale.ToChart(3.80, 3.80, 2) == 0,
        "from the day's open (3.80, the 10s chart): 0.12, 0.10 and -0.07 for lines at about 4.13, 4.07 and 3.62, as its tags read, and the open itself at 0");
    Check(Near(LogScale.ToChart(8, 1, 2), 3) && Near(LogScale.ToChart(1000, 1, 10), 3), "in the scale's own log base");
    Check(new[] { 0.0123, 0.5, 3.80, 4.4321, 270, 17280.9 }.All(p => Math.Abs(LogScale.FromChart(LogScale.ToChart(p, 3.80, 2), 3.80, 2) - p) < p * 1e-12)
          && Near(LogScale.FromChart(0.6237, 3.80, 2), 3.80 * Math.Pow(2, 0.6237)),
        "back from the scale's number to the price, as a mouse position on the chart is read");
    Check(double.IsNaN(LogScale.ToChart(0, 3.8, 2)) && double.IsNaN(LogScale.ToChart(4, double.NaN, 2)) && double.IsNaN(LogScale.ToChart(4, 3.8, 1))
          && double.IsNaN(LogScale.FromChart(double.NaN, 3.8, 2)) && double.IsNaN(LogScale.FromChart(0.1, 0, 2)),
        "no number for no price, no start price or a log base of 1, either way");
    Check(LogScale.Start(LogScale.FromDayStart, 3.80, 40.17) == 3.80 && LogScale.Start(LogScale.FromDataStart, 3.80, 40.17) == 40.17,
        "begin of the day is the day's open; begin of the data, the first bar's close");
    Check(double.IsNaN(LogScale.Start(0, 3.80, 40.17)) && double.IsNaN(LogScale.Start(LogScale.FromDayStart, double.NaN, 40.17)) && double.IsNaN(LogScale.Start(LogScale.FromDayStart, 0, 40.17)),
        "no start price for another setting, or before the day has an open: nothing drawn at a wrong height");
}

// The float from stockanalysis.com through Firecrawl, against canned answers: nothing is sent anywhere.
// The chart's zoom-out limit (ZoomLimit; your request, 2026-12-01): drops only the set zoom-out direction, once it's seen working.
void RunZoomLimit()
{
    const int down = -120, up = 120;
    ZoomLimit Down(int from, int to)
    {
        var z = new ZoomLimit { MinWidth = 3 };
        for (int w = from; w > to; w--)
        {
            z.Wheel(down, false, false, w);
            z.Seen(w - 1);
        }

        return z;
    }

    var fresh = new ZoomLimit { MinWidth = 3 };
    Check(fresh.ZoomsOut(down, false, false) && !fresh.ZoomsOut(up, false, false) && !fresh.ZoomsOut(down, true, false) && !fresh.ZoomsOut(down, false, true),
        "zooming out is the plain wheel turning down, by default; with Ctrl or Shift it's something else");
    Check(!fresh.Wheel(down, false, false, 3), "nothing is dropped before the direction has been seen zooming out");

    var zoom = Down(7, 3);
    Check(zoom.Confirmed && zoom.Wheel(down, false, false, 3) && zoom.Wheel(down, false, false, 2), "zoomed out from 7 to 3, it's confirmed, and dropped at the limit or under it");
    Check(!zoom.Wheel(down, false, false, 4), "above the limit, zooming out goes through");
    Check(!zoom.Wheel(up, false, false, 3) && !zoom.Wheel(up, false, false, 1), "zooming in is never dropped");
    Check(!zoom.Wheel(down, true, false, 3) && !zoom.Wheel(down, false, true, 3), "nor a pinch (Ctrl) or Shift with the wheel");

    // Set the wrong way round: "down" really zooms in, so it only ever widens the candles.
    var wrong = new ZoomLimit { MinWidth = 3 };
    for (int w = 1; w < 6; w++)
    {
        Check(!wrong.Wheel(down, false, false, w), $"set the wrong way round, zooming in at {w} px goes through");
        wrong.Seen(w + 1);
    }

    Check(!wrong.Confirmed && wrong.Off, "it's never confirmed, and is taken as the wrong way round");

    // The JEM swipe of 2026-12-01: the width still catching up on a zoom-in when a zoom-out comes.
    var lag = Down(7, 3);
    lag.Wheel(down, false, false, 4);
    lag.Seen(5);
    Check(lag.Confirmed && !lag.Off, "one widening after a zoom-out doesn't undo four that narrowed");

    var other = new ZoomLimit { MinWidth = 3, OutIsDown = false };
    for (int w = 7; w > 3; w--)
    {
        other.Wheel(up, false, false, w);
        other.Seen(w - 1);
    }

    Check(other.Wheel(up, false, false, 3) && !other.Wheel(down, false, false, 3), "set to up, up is dropped once seen zooming out, and down goes through");

    var off = new ZoomLimit { MinWidth = 0 };
    Check(!off.Wheel(down, false, false, 1), "with no limit set, nothing is dropped");

    // JEM, 2026-12-01 15:55-15:56 ET: confirmed, then zoom-outs right after zoom-ins looked like widening.
    var kept = Down(7, 3);
    Check(kept.NewlyConfirmed, "confirming it for the first time says so, for the guard to keep it in a file");
    kept.Kept();
    for (int i = 0; i < 3; i++)
    {
        kept.Wheel(down, false, false, 5);
        kept.Seen(6);
    }

    Check(kept.Confirmed && !kept.Off && !kept.NewlyConfirmed && kept.Wheel(down, false, false, 3), "a few zoom-outs that seemed to widen, among four that narrowed, don't undo it: still dropped at the limit");

    var loaded = new ZoomLimit { MinWidth = 3, ConfirmedBefore = true };
    Check(loaded.Wheel(down, false, false, 3) && !loaded.Wheel(up, false, false, 3), "confirmed on an earlier load: dropped at the limit from the start, zooming in still goes through");

    var flipped = new ZoomLimit { MinWidth = 3, ConfirmedBefore = true };
    for (int w = 4; w < 7; w++)
    {
        flipped.Wheel(down, false, false, w);
        flipped.Seen(w + 1);
    }

    Check(flipped.Off && !flipped.Confirmed && !flipped.Wheel(down, false, false, 3), "confirmed before, but now down only widens (touchpad direction switched): off, nothing dropped");
}

// Each stock's country for the Float column (your request, 2026-11-30): FMP's company profile, one call per stock, once.
async Task RunCountry()
{
    Check(CountryFacts.WithCountry("3.9M", new("CN", 0)) == "3.9M CN" && CountryFacts.WithCountry("", new("CN", 0)) == "CN"
        && CountryFacts.WithCountry("661K", null) == "661K" && CountryFacts.WithCountry("n/a", new(null, 0)) == "n/a",
        "the Float column: float then country, either alone, nothing for no country");
    Check(new CountryFacts("CN", 0).Name == "China" && new CountryFacts("US", 0).Name == "United States" && new CountryFacts(null, 0).Name == null,
        "Symbol Info's name for a code");
    Check(CountrySource.FmpSymbol("BRK/B") == "BRK-B" && CountrySource.FmpSymbol("RETO") == "RETO", "FMP's names for share classes: BRK-B for BRK/B");

    string dir = Path.Combine(Path.GetTempPath(), "scalpfeed-country-" + Environment.ProcessId);
    Directory.CreateDirectory(dir);
    string cachePath = Path.Combine(dir, "country-cache.json");
    if (File.Exists(cachePath))
        File.Delete(cachePath);

    var now = new DateTime(2026, 11, 30, 15, 0, 0, DateTimeKind.Utc);
    string key = "fmp-test";
    var asked = new ConcurrentQueue<string>();
    var arrived = new ConcurrentQueue<string>();
    var answers = new ConcurrentDictionary<string, (int, string)>
    {
        ["RETO"] = (200, """[{"symbol":"RETO","companyName":"ReTo Eco-Solutions, Inc.","country":"CN"}]"""),
        ["TWG"] = (200, """[{"symbol":"TWG","country":"hk"}]"""),
        ["BRK-B"] = (200, """[{"symbol":"BRK-B","country":"US"}]"""),
        ["NOPE"] = (200, "[]"),
        ["NOCTRY"] = (200, """[{"symbol":"NOCTRY","country":null}]"""),
        ["ODD"] = (200, """[{"symbol":"ODD","country":"Atlantis"}]"""),
        ["PREM"] = (402, """{"Error Message":"Premium Query Parameter"}"""),
    };
    Task<(int, string)> Fetch(string k, string symbol, CancellationToken ct)
    {
        asked.Enqueue(symbol);
        return Task.FromResult(answers.GetValueOrDefault(symbol, (500, "oops")));
    }

    using (var countries = new CountrySource(arrived.Enqueue, cachePath, Fetch, () => key, () => now, Timeout.InfiniteTimeSpan, TimeSpan.Zero))
    {
        foreach (string s in new[] { "RETO", "TWG", "BRK/B" })
            countries.Want(s);
        await countries.IdleAsync();
        Check(countries.Get("RETO")?.Code == "CN" && countries.Get("TWG")?.Code == "HK" && countries.Get("BRK/B")?.Code == "US",
            "each stock's two letters from its profile, in capitals");
        Check(asked.Contains("BRK-B") && arrived.OrderBy(s => s).SequenceEqual(["BRK/B", "RETO", "TWG"]), "asked by FMP's name, and each row told");

        asked.Clear();
        countries.Want("RETO");
        await countries.IdleAsync();
        Check(asked.IsEmpty, "a country found isn't asked for again");

        foreach (string s in new[] { "NOPE", "NOCTRY", "ODD", "PREM" })
            countries.Want(s);
        await countries.IdleAsync();
        Check(new[] { "NOPE", "NOCTRY", "ODD", "PREM" }.All(s => countries.Get(s) is { Known: false }),
            "no profile, no country, not a two-letter code, or not on the plan: kept as none");
        asked.Clear();
        countries.Want("NOPE");
        await countries.IdleAsync();
        Check(asked.IsEmpty, "and not asked for again within the week");
        now += CountrySource.AskAgainAfter;
        countries.Want("NOPE");
        await countries.IdleAsync();
        Check(asked.SequenceEqual(["NOPE"]), "after a week it is");

        asked.Clear();
        countries.Want("FLAKY");
        await countries.IdleAsync();
        countries.Want("FLAKY");
        await countries.IdleAsync();
        Check(asked.SequenceEqual(["FLAKY"]) && countries.Get("FLAKY") == null, "an error isn't kept, and isn't asked again for 10 minutes");
        now += CountrySource.RetryAfterFailure;
        answers["FLAKY"] = (200, """[{"country":"SG"}]""");
        countries.Want("FLAKY");
        await countries.IdleAsync();
        Check(countries.Get("FLAKY")?.Code == "SG", "then it is, and comes");

        asked.Clear();
        answers["LIMIT"] = (429, "{}");
        countries.Want("LIMIT");
        await countries.IdleAsync();
        countries.Want("LATER");
        await countries.IdleAsync();
        Check(asked.SequenceEqual(["LIMIT"]), "the day's calls used up: nothing more is asked for meanwhile");
        answers["LIMIT"] = (200, """[{"country":"IL"}]""");
        answers["LATER"] = (200, """[{"country":"JP"}]""");
        now += TimeSpan.FromHours(1);
        countries.RetryHeld();
        await countries.IdleAsync();
        Check(countries.Get("LIMIT")?.Code == "IL" && countries.Get("LATER")?.Code == "JP", "an hour on, what waited is asked for");
    }

    asked.Clear();
    using (var reopened = new CountrySource(null, cachePath, Fetch, () => key, () => now, Timeout.InfiniteTimeSpan, TimeSpan.Zero))
    {
        reopened.Want("RETO");
        await reopened.IdleAsync();
        Check(reopened.Get("RETO")?.Code == "CN" && reopened.Get("NOPE") is { Known: false } && asked.IsEmpty, "the cache file reads back, so a restart asks for nothing");
    }

    string nokeyPath = Path.Combine(dir, "nokey.json");
    string noKey = null;
    using (var nokey = new CountrySource(null, nokeyPath, Fetch, () => noKey, () => now, Timeout.InfiniteTimeSpan, TimeSpan.Zero))
    {
        asked.Clear();
        nokey.Want("TWG");
        await nokey.IdleAsync();
        Check(asked.IsEmpty && nokey.Get("TWG") == null, "no FMP key: nothing is asked for");
        noKey = key;
        nokey.RetryHeld();
        await nokey.IdleAsync();
        Check(nokey.Get("TWG")?.Code == "HK", "once the key's there, what waited is asked for");
    }

    Directory.Delete(dir, true);
}

async Task RunFloat()
{
    // Trimmed from Firecrawl's answers on 2026-11-16.
    static string Stats(string symbol, string flt, string shares, string volume) =>
        $$$"""{"success":true,"data":{"alexandria":[{"provider":"stockanalysis-com","capability":"securities/stock_statistics","creditsCost":5,"data":{"name":"{{{symbol}}}","sections":[ {"id":"shares","items":[{"hover":"{{{shares}}}","id":"sharesout","title":"Shares Outstanding","value":"x"},{"hover":"{{{flt}}}","id":"float","title":"Float","value":"x"}]}, {"id":"stockPrice","items":[{"hover":"{{{volume}}}","id":"averageVolume","title":"Average Volume (20 Days)","value":"x"}]}],"symbol":"{{{symbol}}}"}}]}}""";
    const string NotFound = """{"success":true,"data":{"alexandria":[{"provider":"stockanalysis-com","capability":"securities/stock_statistics","error":{"code":"not_found","message":"The workflow could not find that resource.","status":404}}]}}""";

    long ms = 1_794_860_000_000;
    var gdhg = FloatFacts.FromStatistics(JsonNode.Parse(Stats("GDHG", "29,519,326", "47,127,140", "5,256,126"))["data"]["alexandria"][0]["data"], "2026-11-16", ms);
    var fgl = FloatFacts.FromStatistics(JsonNode.Parse(Stats("FGL", "8,557", "11,456", "1,565,709"))["data"]["alexandria"][0]["data"], "2026-11-16", ms);
    var fcuv = FloatFacts.FromStatistics(JsonNode.Parse(Stats("FCUV", "546,711", "648,251", "5,977,944"))["data"]["alexandria"][0]["data"], "2026-11-16", ms);
    Check(gdhg.Float == 29_519_326 && gdhg.SharesOut == 47_127_140 && gdhg.AverageVolume == 5_256_126, "the float, share count and 20-day volume come from the exact values");
    Check(gdhg.Describe() == "29.5M" && fcuv.Describe() == "547K" && FloatFacts.Shares(950) == "950" && FloatFacts.Shares(999_999) == "1.0M" && FloatFacts.Shares(999_499) == "999K" && FloatFacts.Shares(999.7) == "1K", $"shown as 29.5M, under a million as 547K, and under a thousand in full ({gdhg.Describe()}, {fcuv.Describe()})");
    Check(fgl.Doubtful && !gdhg.Doubtful && !fcuv.Doubtful, "FGL, trading 183 times its float a day, is doubtful; GDHG and FCUV (11 times) aren't");
    Check(FloatFacts.Short(gdhg) == "29.5M" && FloatFacts.Short(fgl) == "9K ?" && FloatFacts.Short(null) == ""
        && FloatFacts.Short(new FloatFacts("2026-11-19", double.NaN, 46_143, 651_637, 0)) == "n/a",
        "the Description column's float: short, a ? when out of date, n/a when the site has none, blank before it's fetched");
    Check(fgl.Describe() == "9K ? (trades 183x that a day, so likely out of date)", $"and says why ({fgl.Describe()})");
    Check(FloatFacts.DayOf(new DateTime(2026, 11, 16, 3, 0, 0, DateTimeKind.Utc)) == "2026-11-15" && FloatFacts.DayOf(new DateTime(2026, 11, 16, 9, 0, 0, DateTimeKind.Utc)) == "2026-11-16", "a day is an Eastern day");
    Check(FloatFacts.SiteSymbol("BRK/B") == "BRK.B", "share classes are asked for with a dot");

    // An ADS whose shares the site counts in ordinary ones, told by its short interest, which counts ADSs.
    static JsonNode Shares(string flt, string outstanding, string shorted, string percent) => JsonNode.Parse(
        $$$"""{"sections":[{"id":"shares","items":[{"hover":"{{{outstanding}}}","id":"sharesout"},{"hover":"{{{flt}}}","id":"float"}]},{"id":"stockPrice","items":[{"hover":"9,000,000","id":"averageVolume"}]},{"id":"shortSelling","items":[{"hover":"{{{shorted}}}","id":"shortInterest"},{"hover":"{{{percent}}}","id":"shortShares"}]}]}""");
    FloatFacts Facts(JsonNode s) => FloatFacts.FromStatistics(s, "2026-11-24", ms);
    var ads = Facts(Shares("80,000,000,000", "100,000,000,000", "40,000", "1.600%"));
    Check(ads is { SharesOut: 2_500_000, Float: 2_000_000, AverageVolume: 9_000_000 } && FloatFacts.Short(ads) == "2.0M", $"an ADS whose float the site has in ordinary shares, 40,000 to one, is counted in ADSs ({ads.Float:#,0} of {ads.SharesOut:#,0})");
    var saverOne = Facts(Shares("83,560,053,168", "101,814,335,346", "37,917", "1.520%"));
    Check(saverOne.SharesOut is > 2_400_000 and < 2_600_000 && saverOne.Float is > 1_900_000 and < 2_150_000, $"SVRE's 83.56B is about 2 million ADSs ({saverOne.Float:#,0} of {saverOne.SharesOut:#,0}; its filings make it 43,200 to one)");
    Check(FloatFacts.AdsScale(Shares("1,728,837", "1,731,736", "28,526", "1.647%")) == 1, "a share count the short interest agrees with is left alone");
    Check(FloatFacts.AdsScale(Shares("20,000,000", "200,000,000", "1,000,000", "4.000%")) == 1, "so is one with another class that doesn't trade: more shares out, but not float");
    Check(FloatFacts.AdsScale(Shares("8,557", "11,456", "28,526", "1.647%")) == 1, "and a float that's too small, out of date after a reverse split");
    Check(FloatFacts.AdsScale(Shares("80,000,000,000", "100,000,000,000", "n/a", "n/a")) == 1 && FloatFacts.AdsScale(Shares("80,000,000,000", "100,000,000,000", "0", "0.000%")) == 1
          && FloatFacts.AdsScale(Shares("80,000,000,000", "100,000,000,000", "40", "1.600%")) == 1 && FloatFacts.AdsScale(Shares("n/a", "100,000,000,000", "40,000", "1.600%")) == 1 && FloatFacts.AdsScale(null) == 1,
        "with no short interest to go by, or too little, or no float, nothing is changed");

    // Float rotation: the day's volume over the float, for the Watchlist's Average traded price column.
    Check(FloatFacts.Rotation(gdhg, 29_519_326) == 1 && Math.Abs(FloatFacts.Rotation(gdhg, 67_894_450) - 2.3) < 1e-6 && FloatFacts.Rotation(gdhg, 0) == 0,
        "a float that's traded once is 1.0, 67.9M shares on GDHG's 29.5M is 2.3, and no volume yet is 0");
    Check(FloatFacts.Rotation(ads, 4_600_000) == 2.3, $"an ADS counts against its float in ADSs: 4.6M on 2.0M is 2.3, not {4_600_000 / 80e9:0.00000} on the ordinary shares");
    var noFloat = new FloatFacts("2026-11-29", double.NaN, 46_143, 651_637, ms);
    var zeroFloat = new FloatFacts("2026-11-29", 0, 1_000_000, 651_637, ms);
    var tinyFloat = new FloatFacts("2026-11-29", double.Epsilon, 1_000_000, 0, ms);
    Check(double.IsNaN(FloatFacts.Rotation(null, 1_000_000)) && double.IsNaN(FloatFacts.Rotation(noFloat, 1_000_000)) && double.IsNaN(FloatFacts.Rotation(zeroFloat, 1_000_000))
          && double.IsNaN(FloatFacts.Rotation(tinyFloat, 1e300)),
        "blank, never infinite, before the float's fetched, when the site has none, when it's 0, or when the division overflows");
    Check(double.IsNaN(FloatFacts.Rotation(fgl, 1_000_000)), "blank when the float's out of date (FGL), as the Float columns are");
    Check(double.IsNaN(FloatFacts.Rotation(gdhg, double.NaN)) && double.IsNaN(FloatFacts.Rotation(gdhg, -1)), "and blank with no day volume yet");
    Check(FloatFacts.RotationShown(2.34) == 2.3 && FloatFacts.RotationShown(2.36) == 2.4 && FloatFacts.RotationShown(12.04) == 12.0 && FloatFacts.RotationShown(1.0) == 1.0,
        $"shown with one decimal from 1.0 up ({FloatFacts.RotationShown(2.34)}, {FloatFacts.RotationShown(2.36)}, {FloatFacts.RotationShown(12.04)})");
    Check(FloatFacts.RotationShown(0.0437) == 0.04 && FloatFacts.RotationShown(0.5) == 0.5 && FloatFacts.RotationShown(0.996) == 1.0 && FloatFacts.RotationShown(0.994) == 0.99,
        $"and two under it, so early premarket isn't all 0.0 ({FloatFacts.RotationShown(0.0437)}, {FloatFacts.RotationShown(0.996)}, {FloatFacts.RotationShown(0.994)})");

    string dir = Path.Combine(Path.GetTempPath(), "scalpfeed-float-" + Environment.ProcessId);
    Directory.CreateDirectory(dir);
    string cachePath = Path.Combine(dir, "float-cache.json");
    FloatFacts.WriteCache(cachePath, new Dictionary<string, FloatFacts> { ["GDHG"] = gdhg, ["ZZZZ"] = new("2026-11-16", double.NaN, double.NaN, double.NaN, ms) });
    var back = FloatFacts.ReadCache(cachePath);
    Check(back["gdhg"] == gdhg && !back["ZZZZ"].Known && back["ZZZZ"].Day == "2026-11-16", "the cache file reads back the same, a missing symbol included, whatever the case");
    File.Delete(cachePath);

    // A stock screener row (data.alexandria[0].data.rows[i].data), with the base columns and the three asked for.
    static string RowJson(string flt, string outstanding, string volume, string cap, string price) =>
        $$"""{"averageVolume":{{volume}},"change":1.37,"float":{{flt}},"industry":"x","marketCap":{{cap}},"peRatio":null,"price":{{price}},"sharesOut":{{outstanding}},"volume":1}""";
    var nvdaRow = JsonNode.Parse(RowJson("23177890116", "24147000000", "361705256.45", "3683624850000", "152.55"));
    var nvda = FloatFacts.FromScreener(nvdaRow, "2026-11-30", ms);
    Check(nvda is { Float: 23_177_890_116d, SharesOut: 24_147_000_000d, AverageVolume: 361_705_256d, Day: "2026-11-30" } && !FloatFacts.MaybeOrdinaryShares(nvdaRow),
        $"a screener row's float, share count and 20-day volume, NVDA's on 2026-11-30, the statistics page's figures ({nvda.Float:#,0}, {nvda.SharesOut:#,0}, {nvda.AverageVolume:#,0})");
    var noFloatRow = FloatFacts.FromScreener(JsonNode.Parse(RowJson("null", "46143", "3567827", "100000", "2")), "2026-11-30", ms);
    Check(noFloatRow.Describe() == "no float on stockanalysis.com" && noFloatRow.SharesOut == 46_143, "a stock the screener has without a float (LGHL) says so, as from its statistics page");
    string svreRow = RowJson("83560053168", "101814335346", "10726680.45", "295936016", "1.04"), staleRow = RowJson("29519326", "589088", "258069.8", "2662678", "4.52");
    Check(FloatFacts.MaybeOrdinaryShares(JsonNode.Parse(svreRow)),
        "SVRE on 2026-11-30, a float and share count over 3 times the 284.6M shares its market cap is priced on, may be an ADS counted in ordinary shares");
    Check(!FloatFacts.MaybeOrdinaryShares(JsonNode.Parse(staleRow)), "a float left from before a reverse split, with the share count right (GDHG's 29.5M of 589,088), isn't");
    Check(!FloatFacts.MaybeOrdinaryShares(JsonNode.Parse(RowJson("83560053168", "101814335346", "1", "null", "1.04"))) && !FloatFacts.MaybeOrdinaryShares(JsonNode.Parse(RowJson("83560053168", "101814335346", "1", "295936016", "0")))
          && !FloatFacts.MaybeOrdinaryShares(JsonNode.Parse(RowJson("null", "101814335346", "1", "295936016", "1.04"))) && !FloatFacts.MaybeOrdinaryShares(null),
        "nor, for want of anything to go by, one with no market cap, price or float");

    // The fetcher, with a stand-in for Firecrawl: the screener's rows for the stocks asked, and statistics pages.
    var now = new DateTime(2026, 11, 16, 15, 0, 0, DateTimeKind.Utc);
    string key = null;
    int status = 200, inFlight = 0, mostInFlight = 0;
    var calls = new ConcurrentQueue<(string Capability, string[] Symbols, JsonNode Options)>();
    var rows = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["GDHG"] = RowJson("29519326", "47127140", "5256126", "200000000", "4.24"),
        ["LGHL"] = RowJson("null", "46143", "3567827", "100000", "2"),
        ["SVRE"] = svreRow,
        ["STALE"] = staleRow,
    };
    string[] unlisted = ["ZQZQX", "GONE"];
    string[] universe = ["AAPL", "LISTA", "SVRE", "BRK.B", "LGHL", "XYZ"];
    int failListAt = -1;
    var statistics = new ConcurrentDictionary<string, (int, string)>(StringComparer.OrdinalIgnoreCase);
    var arrived = new ConcurrentQueue<string>();
    const string ScreenerNotFound = """{"success":true,"data":{"alexandria":[{"provider":"stockanalysis-com","capability":"securities/stock_screener","creditsCost":5,"error":{"code":"not_found","message":"None of the requested symbols are listed.","status":404}}]}}""";
    async Task<(int, string)> Send(string k, string json, CancellationToken ct)
    {
        int n = Interlocked.Increment(ref inFlight);
        mostInFlight = Math.Max(mostInFlight, n);
        await Task.Delay(30, ct);
        Interlocked.Decrement(ref inFlight);
        var call = JsonNode.Parse(json)["alexandria"];
        string capability = (string)call["capability"];
        var options = call["options"];
        if (capability == "securities/stock_statistics")
        {
            string symbol = (string)options["symbol"];
            calls.Enqueue((capability, new[] { symbol }, options));
            return statistics.GetValueOrDefault(symbol, (200, NotFound));
        }

        string Rows(IEnumerable<string> listed, IEnumerable<string> missing, int? next) => new JsonObject
        {
            ["success"] = true,
            ["data"] = new JsonObject
            {
                ["alexandria"] = new JsonArray(new JsonObject
                {
                    ["provider"] = "stockanalysis-com",
                    ["capability"] = capability,
                    ["creditsCost"] = 5,
                    ["data"] = new JsonObject
                    {
                        ["rows"] = new JsonArray(listed.Select(s => (JsonNode)new JsonObject
                        {
                            ["symbol"] = s.ToUpperInvariant(),
                            ["data"] = JsonNode.Parse(rows.GetValueOrDefault(s, RowJson("1000000", "2000000", "500000", "4000000", "2"))),
                        }).ToArray()),
                        ["missing_symbols"] = new JsonArray(missing.Select(s => (JsonNode)s).ToArray()),
                        ["next_offset"] = next,
                    },
                }),
            },
        }.ToJsonString();

        if (options["symbols"] is not JsonArray symbols)
        {
            // The whole list, two rows a page.
            int offset = (int)options["offset"];
            calls.Enqueue((capability, Array.Empty<string>(), options));
            if (status != 200 || offset == failListAt)
            {
                failListAt = -1;
                return (status == 200 ? 500 : status, "{}");
            }

            return (200, Rows(universe.Skip(offset).Take(2), [], offset + 2 < universe.Length ? offset + 2 : null));
        }

        string[] asked = symbols.Select(s => (string)s).ToArray();
        calls.Enqueue((capability, asked, options));
        if (status != 200)
            return (status, "{}");
        var listed = asked.Where(s => !unlisted.Contains(s)).ToList();
        if (listed.Count == 0)
            return (200, ScreenerNotFound);
        return (200, Rows(listed, asked.Except(listed), null));
    }

    // The list was fetched a moment ago, so the batches below are all there is until it's due again.
    File.WriteAllText(Path.Combine(dir, FloatSource.StateFileName), $$"""{"listFetchedMs":{{new DateTimeOffset(now).ToUnixTimeMilliseconds()}}}""");
    using var floats = new FloatSource(arrived.Enqueue, cachePath, Send, () => key, () => now, Timeout.InfiniteTimeSpan);
    async Task Tick(TimeSpan after)
    {
        now += after;
        await floats.TickAsync();
    }

    floats.Want("GDHG");
    await Tick(FloatSource.BatchAfter);
    Check(calls.IsEmpty && floats.Get("GDHG") == null, "with no key, nothing is sent");

    key = "fc-test";
    await Tick(TimeSpan.FromSeconds(5));
    Check(calls.Count == 1 && calls.Single().Symbols.SequenceEqual(["GDHG"]) && floats.Get("GDHG")?.Float == 29_519_326 && arrived.SequenceEqual(["GDHG"]),
        "a stock quoted before the key was in is fetched once it is, without being quoted again (SEAT, 2026-11-19), and the connection told");
    var firstOptions = calls.Single().Options;
    Check(calls.Single().Capability == "securities/stock_screener" && firstOptions["columns"].AsArray().Select(c => (string)c).SequenceEqual(["float", "sharesOut", "averageVolume"]) && (int)firstOptions["limit"] == 500,
        "from the stock screener, its float, share count and 20-day volume columns");

    calls.Clear();
    arrived.Clear();
    foreach (var s in new[] { "GDHG", "GMM", "ZQZQX", "BRK/B", "GMM", "LGHL" })
        floats.Want(s);
    await Tick(TimeSpan.FromSeconds(20));
    Check(calls.IsEmpty, "the first stock quoted waits 30 seconds, for others to go with it");
    floats.Want("NEWCO");
    now += TimeSpan.FromSeconds(10);
    await Task.WhenAll(floats.TickAsync(), floats.TickAsync());
    Check(calls.Count == 1 && calls.Single().Symbols.Order().SequenceEqual(["BRK.B", "GMM", "LGHL", "NEWCO", "ZQZQX"]) && mostInFlight == 1,
        $"then one call for all of them, NEWCO quoted 10 seconds before included, by the site's names, GDHG not again ({string.Join(" ", calls.SelectMany(c => c.Symbols))})");
    await Tick(FloatSource.BatchAfter);
    Check(calls.Count == 1, "and none of them is asked for again");
    Check(floats.Get("GMM") is { Known: true, Float: 1_000_000 } && floats.Get("BRK/B") is { Known: true } && floats.Get("LGHL")?.Describe() == "no float on stockanalysis.com"
          && floats.Get("ZQZQX")?.Describe() == "not on stockanalysis.com",
        "each kept under the name quoted; one the screener has no float for, and one it doesn't list, say so");
    Check(arrived.Order().SequenceEqual(["BRK/B", "GMM", "LGHL", "NEWCO", "ZQZQX"]) && FloatFacts.ReadCache(cachePath).Count == 6,
        $"the connection is told of each, and all six are in the file ({string.Join(" ", arrived)})");

    calls.Clear();
    floats.Want("GDHG");
    floats.Want("ZQZQX");
    await Tick(FloatSource.BatchAfter);
    Check(calls.IsEmpty, "not asked again the same day, found or not");
    using (var reopened = new FloatSource(null, cachePath, Send, () => key, () => now, Timeout.InfiniteTimeSpan))
    {
        reopened.Want("GDHG");
        now += FloatSource.BatchAfter;
        await reopened.TickAsync();
        Check(calls.IsEmpty && reopened.Get("GDHG")?.Float == 29_519_326, "nor after a restart: the file is read back");
    }

    // momo-algo shares the file: what it writes shows up here, and a fetch here keeps its entries.
    var shared = FloatFacts.ReadCache(cachePath);
    long botMs = new DateTimeOffset(now).ToUnixTimeMilliseconds() + 1;
    shared["BOTX"] = new FloatFacts(FloatFacts.DayOf(now), 3_300_000, 4_000_000, double.NaN, botMs);
    FloatFacts.WriteCache(cachePath, shared);
    await Task.Delay(2100);
    floats.Want("BOTX");
    await Tick(FloatSource.BatchAfter);
    Check(calls.IsEmpty && floats.Get("BOTX")?.Float == 3_300_000, "a float the bot wrote to the file is used, not fetched again");
    string freshPath = Path.Combine(dir, "fresh.json");
    using (var fresh = new FloatSource(null, freshPath, Send, () => key, () => now, Timeout.InfiniteTimeSpan))
    {
        FloatFacts.WriteCache(freshPath, new Dictionary<string, FloatFacts> { ["BOTZ"] = new(FloatFacts.DayOf(now), 5_500_000, 6_000_000, double.NaN, botMs) });
        fresh.Want("BOTZ");
        now += FloatSource.BatchAfter;
        await fresh.TickAsync();
        Check(calls.IsEmpty && fresh.Get("BOTZ")?.Float == 5_500_000, "even one written before anything is fetched here");
    }

    arrived.Clear();
    floats.Want("BOTW");
    shared = FloatFacts.ReadCache(cachePath);
    shared["BOTW"] = new FloatFacts(FloatFacts.DayOf(now), 2_200_000, 2_500_000, double.NaN, botMs);
    FloatFacts.WriteCache(cachePath, shared);
    await Task.Delay(2100);
    await Tick(FloatSource.BatchAfter);
    Check(calls.IsEmpty && floats.Get("BOTW")?.Float == 2_200_000 && arrived.SequenceEqual(["BOTW"]),
        "a stock waiting when the bot writes its float isn't asked for, and its row is told");
    shared = FloatFacts.ReadCache(cachePath);
    shared["BOTY"] = new FloatFacts(FloatFacts.DayOf(now), 7_700_000, 9_000_000, double.NaN, botMs);
    FloatFacts.WriteCache(cachePath, shared);
    floats.Want("NEWZ");
    await Tick(FloatSource.BatchAfter);
    var afterFetch = FloatFacts.ReadCache(cachePath);
    Check(calls.Count == 1 && calls.Single().Symbols.SequenceEqual(["NEWZ"]) && afterFetch.ContainsKey("BOTY") && afterFetch.ContainsKey("NEWZ"),
        "a fetch here merges with the file, keeping what the bot wrote a moment ago");

    calls.Clear();
    now = now.AddDays(1);
    floats.Want("GDHG");
    floats.Want("ZQZQX");
    floats.Want("LGHL");
    await Tick(FloatSource.BatchAfter);
    Check(calls.Count == 1 && calls.Single().Symbols.SequenceEqual(["LGHL"]),
        $"the next day a float found is still kept, one the site has without a float is asked about again, and one it doesn't list (ZQZQX) isn't ({string.Join(" ", calls.SelectMany(c => c.Symbols))})");
    calls.Clear();
    now = now.AddDays(6);
    floats.Want("ZQZQX");
    await Tick(FloatSource.BatchAfter);
    Check(calls.Count == 1 && calls.Single().Symbols.SequenceEqual(["ZQZQX"]) && floats.Get("ZQZQX") is { Known: false } zq && zq.Day == FloatFacts.DayOf(now),
        $"a week after, it is ({string.Join(" ", calls.SelectMany(c => c.Symbols))})");

    calls.Clear();
    now = now.AddDays(20);
    floats.Want("GDHG");
    await Tick(FloatSource.BatchAfter);
    Check(calls.IsEmpty, "with no split or offering, a float isn't fetched again 27 days on");

    // When a kept float is due again (Thursday 2026-12-03 to the next Monday and on; the ET day counts).
    var t = new DateTime(2026, 12, 3, 15, 0, 0, DateTimeKind.Utc);
    var keptT = new FloatFacts("2026-12-03", 1_000_000, 2_000_000, 500_000, new DateTimeOffset(t).ToUnixTimeMilliseconds());
    var friday = new DateTime(2026, 12, 4);
    Check(!FloatSource.Due(keptT, null, false, t.AddDays(44.9)) && FloatSource.Due(keptT, null, false, t.AddDays(45)),
        "a float is kept 45 days without a split or offering, for share issues with no 424B, then fetched again");
    Check(FloatSource.Due(null, null, false, t) && FloatSource.Due(keptT with { Float = double.NaN, Day = "2026-12-02" }, null, false, t)
          && !FloatSource.Due(keptT with { Float = double.NaN }, null, false, t),
        "none kept is due, and one the site has without a float is due the next day");
    var unlistedT = keptT with { Float = double.NaN, SharesOut = double.NaN, AverageVolume = double.NaN };
    Check(!FloatSource.Due(unlistedT, null, false, t.AddDays(6.9)) && FloatSource.Due(unlistedT, null, false, t.AddDays(7)),
        "one the site doesn't list at all is due a week after it was asked about");
    Check(FloatSource.Due(keptT, friday, false, t.AddDays(4)) && FloatSource.Due(keptT, friday, true, t.AddDays(4)),
        "a split or offering dated after the day the float was fetched makes it due");
    Check(!FloatSource.Due(keptT, t.Date, false, t.AddHours(2)) && FloatSource.Due(keptT, t.Date, false, t.AddDays(1)) && !FloatSource.Due(keptT, t.Date, true, t.AddDays(1)),
        "one the same day: asked about again the next day, not the same one, and not once a fetch has seen it move the float");
    var mondayFetch = keptT with { Day = "2026-12-07", FetchedMs = new DateTimeOffset(t.AddDays(4)).ToUnixTimeMilliseconds() };
    Check(FloatSource.TradingDaysAfter(friday, new DateTime(2026, 12, 7)) == 1 && FloatSource.TradingDaysAfter(friday, new DateTime(2026, 12, 11)) == 5
          && FloatSource.Due(mondayFetch, friday, false, t.AddDays(8)) && !FloatSource.Due(mondayFetch, friday, false, t.AddDays(11)),
        "after Friday's filing, re-checks run to its 5th trading day (Friday the 11th) and stop on the 6th");

    // A likely ADS has its statistics page fetched too, for the short interest that counts the ADSs.
    calls.Clear();
    arrived.Clear();
    statistics["SVRE"] = (500, "");
    floats.Want("SVRE");
    floats.Want("STALE");
    await Tick(FloatSource.BatchAfter);
    Check(calls.Select(c => $"{c.Capability} {string.Join(",", c.Symbols)}").SequenceEqual(["securities/stock_screener STALE,SVRE", "securities/stock_statistics SVRE"]),
        $"a stock that may be an ADS counted in ordinary shares (SVRE) has its statistics page fetched too; one whose float is left from before a reverse split doesn't ({string.Join("; ", calls.Select(c => $"{c.Capability} {string.Join(",", c.Symbols)}"))})");
    Check(floats.Get("STALE") is { Float: 589_088, SharesOut: 29_519_326 } && floats.Get("SVRE") == null && arrived.SequenceEqual(["STALE"]),
        "when the statistics page fails, the screener's float isn't kept in ordinary shares meanwhile; STALE's, over its share count, is swapped with it");
    statistics["SVRE"] = (200, $$$"""{"success":true,"data":{"alexandria":[{"creditsCost":5,"data":{{{Shares("83,560,053,168", "101,814,335,346", "37,917", "1.520%").ToJsonString()}}}}]}}""");
    calls.Clear();
    await Tick(TimeSpan.FromMinutes(5));
    Check(calls.IsEmpty, "it waits 10 minutes");
    await Tick(TimeSpan.FromMinutes(6));
    Check(calls.Count == 2 && floats.Get("SVRE") is { Float: > 1_900_000 and < 2_150_000, SharesOut: > 2_400_000 and < 2_600_000 } && arrived.Contains("SVRE"),
        $"then comes in ADSs, about 2 million ({floats.Get("SVRE")?.Float:#,0} of {floats.Get("SVRE")?.SharesOut:#,0})");

    calls.Clear();
    status = 500;
    floats.Want("FAIL");
    await Tick(FloatSource.BatchAfter);
    floats.Want("FAIL");
    await Tick(TimeSpan.FromMinutes(5));
    Check(calls.Count == 1, "a failed call isn't made again within 10 minutes, quoted again or not");
    status = 200;
    await Tick(TimeSpan.FromMinutes(6));
    Check(calls.Count == 2 && floats.Get("FAIL") is { Known: true }, "then it is, without the stock being quoted again");

    calls.Clear();
    status = 402;
    floats.Want("BROKE");
    await Tick(FloatSource.BatchAfter);
    status = 200;
    floats.Want("TESTB");
    await Tick(FloatSource.BatchAfter);
    await Tick(TimeSpan.FromMinutes(30));
    Check(calls.Count == 1, "out of credits stops all fetches for an hour");
    await Tick(TimeSpan.FromMinutes(31));
    Check(calls.Count == 2 && calls.Last().Symbols.Order().SequenceEqual(["BROKE", "TESTB"]) && floats.Get("BROKE") is { Known: true } && floats.Get("TESTB") is { Known: true },
        $"then what waited goes in one call, without being quoted again ({string.Join(" ", calls.Last().Symbols)})");

    calls.Clear();
    status = 429;
    floats.Want("SLOW");
    await Tick(FloatSource.BatchAfter);
    status = 200;
    floats.Want("NEXT");
    await Tick(FloatSource.BatchAfter);
    Check(calls.Count == 1, "rate limited: nothing more is sent for a minute");
    await Tick(TimeSpan.FromMinutes(1));
    Check(calls.Count == 2 && floats.Get("SLOW") is { Known: true } && floats.Get("NEXT") is { Known: true },
        "then what was rate limited, or quoted meanwhile, goes in one call");

    calls.Clear();
    status = 401;
    floats.Want("KEYX");
    await Tick(FloatSource.BatchAfter);
    status = 200;
    await Tick(TimeSpan.FromMinutes(20));
    Check(calls.Count == 1, "a refused key stops fetches for 30 minutes");
    await Tick(TimeSpan.FromMinutes(11));
    Check(calls.Count == 2 && floats.Get("KEYX") is { Known: true }, "and then they carry on");

    calls.Clear();
    for (int i = 0; i < 501; i++)
        floats.Want($"B{i:000}");
    await Tick(FloatSource.BatchAfter);
    await Tick(TimeSpan.FromSeconds(5));
    Check(calls.Count == 2 && calls.First().Symbols.Length == 500 && calls.Last().Symbols.Length == 1,
        "over 500 waiting go in two calls: the screener gives 500 rows at most");

    calls.Clear();
    floats.Want("/ESZ6");
    await Tick(FloatSource.BatchAfter);
    Check(calls.IsEmpty && floats.Get("/ESZ6") is { Known: false }, "a symbol that isn't a plain ticker isn't sent, so it can't spoil a batch");

    // The whole list, once every 30 days, page by page: two rows a page here.
    string listDir = Path.Combine(dir, "list");
    Directory.CreateDirectory(listDir);
    string listCache = Path.Combine(listDir, "float-cache.json");
    calls.Clear();
    arrived.Clear();
    var listStart = now;
    using (var lister = new FloatSource(arrived.Enqueue, listCache, Send, () => key, () => now, Timeout.InfiniteTimeSpan))
    {
        foreach (var s in new[] { "LISTA", "BRK/B", "NEWLY", "SVRE" })
            lister.Want(s);
        await lister.TickAsync();
        Check(calls.Select(c => (int)c.Options["offset"]).SequenceEqual([0, 2, 4])
              && calls.All(c => c.Options["symbols"] == null && (int)c.Options["limit"] == 500 && c.Options["columns"].AsArray().Select(x => (string)x).SequenceEqual(["float", "sharesOut", "averageVolume"])),
            $"never fetched, the whole list comes first, page by page until there's no next ({string.Join(" ", calls.Select(c => c.Options["offset"]))})");
        var aapl = lister.Get("AAPL");
        Check(aapl is { Known: true, Float: 1_000_000 } && aapl.FetchedMs == new DateTimeOffset(listStart).ToUnixTimeMilliseconds() && lister.Get("BRK/B") is { Known: true }
              && lister.Get("LGHL") is { Known: false } && lister.Get("SVRE") == null,
            "every stock on it is kept, stamped with when it started, a share class found by the site's name; a likely ADS is left out");
        Check(FloatFacts.ReadCache(listCache).Count == 5 && arrived.Order().SequenceEqual(["BRK/B", "LISTA"]),
            $"all of them in the file, and only the stocks quoted told ({string.Join(" ", arrived)})");

        calls.Clear();
        now += FloatSource.BatchAfter;
        await lister.TickAsync();
        Check(calls.Select(c => $"{c.Capability} {string.Join(",", c.Symbols)}").SequenceEqual(["securities/stock_screener NEWLY,SVRE", "securities/stock_statistics SVRE"]) && lister.Get("SVRE")?.Float < 2_150_000,
            $"then one batch for the stocks quoted that it hasn't got: one listed since, and the ADS, with its statistics page ({string.Join("; ", calls.Select(c => $"{c.Capability} {string.Join(",", c.Symbols)}"))})");
    }

    calls.Clear();
    var reopenedList = new FloatSource(null, listCache, Send, () => key, () => now, Timeout.InfiniteTimeSpan);
    reopenedList.Want("AAPL");
    now += TimeSpan.FromDays(29);
    await reopenedList.TickAsync();
    Check(calls.IsEmpty, "after a restart the list isn't asked for again within 30 days, nor a stock on it");
    now += TimeSpan.FromDays(1);
    failListAt = 2;
    await reopenedList.TickAsync();
    Check(calls.Select(c => (int)c.Options["offset"]).SequenceEqual([0, 2]), "30 days on it is, and a page that fails stops it");
    now += TimeSpan.FromMinutes(5);
    await reopenedList.TickAsync();
    Check(calls.Count == 2, "for 10 minutes");
    reopenedList.Dispose();
    reopenedList = new FloatSource(null, listCache, Send, () => key, () => now, Timeout.InfiniteTimeSpan);
    now += TimeSpan.FromMinutes(6);
    await reopenedList.TickAsync();
    reopenedList.Dispose();
    var relisted = FloatFacts.ReadCache(listCache);
    Check(calls.Select(c => (int)c.Options["offset"]).SequenceEqual([0, 2, 2, 4]) && relisted["AAPL"].FetchedMs == relisted["XYZ"].FetchedMs && relisted["AAPL"].FetchedMs > new DateTimeOffset(listStart).ToUnixTimeMilliseconds(),
        $"then, after a restart too, it carries on from the page that failed, every row stamped with when that list started ({string.Join(" ", calls.Select(c => c.Options["offset"]))})");

    // After a reverse split or offering: fetched again, then once a day for 5 trading days until the site shows it.
    // Floats kept from Thursday 2026-12-03; EVS splits and EVO and EVW file offerings the Friday; EVN splits on the 21st.
    string eventDir = Path.Combine(dir, "events");
    Directory.CreateDirectory(eventDir);
    string eventCache = Path.Combine(eventDir, "float-cache.json");
    long thursdayMs = new DateTimeOffset(t).ToUnixTimeMilliseconds();
    FloatFacts.WriteCache(eventCache, new[] { "EVS", "EVO", "EVW", "EVN" }.ToDictionary(s => s, _ => keptT));
    File.WriteAllText(Path.Combine(eventDir, FloatSource.StateFileName), $$"""{"listFetchedMs":{{thursdayMs}}}""");
    new ReverseSplits(thursdayMs, new Dictionary<string, IReadOnlyList<ReverseSplit>>
    {
        ["EVS"] = [new ReverseSplit(friday, "1:2")],
        ["EVN"] = [new ReverseSplit(new DateTime(2026, 12, 21), "1:10")],
    }).Write(Path.Combine(eventDir, ReverseSplits.FileName));
    new Offerings(thursdayMs, true, new Dictionary<string, IReadOnlyList<DateTime>>
    {
        ["EVO"] = [friday],
        ["EVW"] = [new DateTime(2026, 11, 2), friday],
    }).Write(Path.Combine(eventDir, Offerings.FileName));
    rows["EVS"] = RowJson("500000", "1000000", "500000", "4000000", "8");
    var ev = new FloatSource(arrived.Enqueue, eventCache, Send, () => key, () => now, Timeout.InfiniteTimeSpan);
    async Task<string> OnDay(DateTime at)
    {
        now = at;
        calls.Clear();
        foreach (var s in new[] { "EVS", "EVO", "EVW", "EVN" })
            ev.Want(s);
        now += FloatSource.BatchAfter;
        await ev.TickAsync();
        return string.Join(" ", calls.SelectMany(c => c.Symbols).Order());
    }

    var monday = new DateTime(2026, 12, 7, 15, 0, 0, DateTimeKind.Utc);
    string got = await OnDay(monday);
    Check(got == "EVO EVS EVW", $"on Monday, each with a split or offering after its float was fetched is fetched again, one split still to come not ({got})");
    Check(ev.Get("EVS") is { Float: 500_000, SharesOut: 1_000_000 } && ev.Get("EVO") is { Float: 1_000_000 }, "EVS's float has moved; EVO's not yet");
    got = await OnDay(monday.AddHours(1));
    Check(got == "", $"none is asked about twice in a day ({got})");
    got = await OnDay(monday.AddDays(1));
    Check(got == "EVO EVW", $"Tuesday, those whose float hasn't moved are asked about again; EVS's has, so it isn't ({got})");
    ev.Dispose();
    ev = new FloatSource(arrived.Enqueue, eventCache, Send, () => key, () => now, Timeout.InfiniteTimeSpan);
    rows["EVO"] = RowJson("3000000", "4000000", "500000", "4000000", "2");
    got = await OnDay(monday.AddDays(2));
    Check(got == "EVO EVW" && ev.Get("EVO") is { Float: 3_000_000, SharesOut: 4_000_000 }, $"Wednesday the same, after a restart too, and EVO's float moves ({got})");
    got = await OnDay(monday.AddDays(3));
    Check(got == "EVW", $"Thursday EVO isn't asked about any more ({got})");
    got = await OnDay(monday.AddDays(4));
    Check(got == "EVW", $"Friday, the 5th trading day after the filing, EVW still is ({got})");
    got = await OnDay(monday.AddDays(7));
    Check(got == "", $"and from the 6th it isn't, moved or not ({got})");
    ev.Dispose();

    var lghl = new FloatFacts("2026-11-19", double.NaN, 46_143, 651_637, ms);
    Check(lghl.Describe() == "no float on stockanalysis.com" && new FloatFacts("2026-11-19", double.NaN, double.NaN, double.NaN, ms).Describe() == "not on stockanalysis.com",
        "a stock the site has without a float (LGHL) says so, apart from one the site hasn't got");

    // The lower figure is the float, the higher the share count (your choice, 2026-12-01).
    var swapped = new FloatFacts("2026-12-01", 29_500_000, 589_088, 1_000_000, ms);
    var screened = FloatFacts.FromScreener(new JsonObject { ["float"] = 29_500_000.0, ["sharesOut"] = 589_088.0, ["averageVolume"] = 1_000_000.0 }, "2026-12-01", ms);
    Check(swapped is { Float: 589_088, SharesOut: 29_500_000 } && screened is { Float: 589_088, SharesOut: 29_500_000 },
        $"a float over the share count (GDHG's 29.5M of 589,088) swaps them: 589,088 float, 29.5M shares ({swapped.Float:#,0}, {swapped.SharesOut:#,0})");
    Check(new FloatFacts("2026-12-01", 3_000_000, 4_000_000, 0, ms) is { Float: 3_000_000, SharesOut: 4_000_000 }
          && new FloatFacts("2026-12-01", 3_000_000, double.NaN, 0, ms) is { Float: 3_000_000 } f && double.IsNaN(f.SharesOut)
          && new FloatFacts("2026-12-01", double.NaN, 46_143, 0, ms) is { SharesOut: 46_143 } g && double.IsNaN(g.Float),
        "the right way round, or with either missing, they stay as they are");

    Directory.Delete(dir, true);
}

// IBKR's ineligibility reasons in contract details (IbkrRestrictions): parsing Gateway's replies as captured at version
// 186 on 2026-11-23, then, given a port, real lookups on Gateway under client 96 (contract details only, read-only).
async Task RunRestrictions(int port)
{
    string[] Reply(string symbol, string[] secIds, params string[] reasons)
    {
        var f = new List<string> { "10", "9001", symbol, "STK", "", "", "0", "", "SMART", "USD", symbol, "SCM", "SCM", "932900175", "0.0001", "",
            "LMT,MKT", "SMART,NASDAQ", "1", "0", "LONG NAME", "NASDAQ", "", "Financial", "Insurance", "Insurance Brokers", "US/Eastern",
            "20261123:0400-20261123:2000", "20261123:0930-20261123:1600", "", "" };
        f.Add((secIds.Length / 2).ToString(CultureInfo.InvariantCulture));
        f.AddRange(secIds);
        f.AddRange(["1", "", "", "557,557", "", "COMMON", "0.0001", "0.0001", "100"]);
        f.Add((reasons.Length / 2).ToString(CultureInfo.InvariantCulture));
        f.AddRange(reasons);
        return f.ToArray();
    }

    const string compliance = "No Opening Trades: Small Cap, Subject to Compliance Restriction";
    string[] isin = ["ISIN", "KYG989MC1147"];
    var zbao = Reply("ZBAO", isin, "i189", compliance);
    Check(zbao.Length == 46 && IbkrRestrictions.ParseReasons(zbao) == compliance, "ZBAO's reply, 46 fields as Gateway sent it: its one reason");
    Check(IbkrRestrictions.ParseReasons(Reply("NVDA", isin)) == "", "NVDA's: no reasons");
    Check(IbkrRestrictions.ParseReasons(Reply("XYZ", [])) == "" && IbkrRestrictions.ParseReasons(Reply("XYZ", ["ISIN", "US1", "CUSIP", "1"], "i189", compliance)) == compliance,
        "found past no security IDs, or two");
    Check(IbkrRestrictions.ParseReasons(Reply("XYZ", isin, "i128", "Closing only", "i189", compliance)) == "Closing only; " + compliance, "two reasons are joined");

    // The sector in the same replies, for Symbol Info (your request, 2026-11-30): IBKR's industry, category and subcategory.
    Check(IbkrRestrictions.ParseSector(zbao) == new IbkrSector("Financial", "Insurance", "Insurance Brokers"),
        $"the sector, broadest first, from fields 23 to 25 ({IbkrRestrictions.ParseSector(zbao)})");
    var blankSector = zbao.Select((v, i) => i is >= 23 and <= 25 ? " " : v).ToArray();
    Check(IbkrRestrictions.ParseSector(blankSector) == null && IbkrRestrictions.ParseSector(["4", "2"]) == null && IbkrRestrictions.ParseSector(zbao[..25]) == null,
        "none when IBKR leaves them blank, for a reply that isn't contract details, or one too short");
    Check(IbkrRestrictions.KeyOf("brk/b") == "BRK B" && IbkrRestrictions.KeyOf(" reto ") == "RETO", "stocks are kept by IBKR's name for them, in capitals");
    Check(IbkrRestrictions.ParseReasons(zbao[..^1]) == null && IbkrRestrictions.ParseReasons(zbao.Append("extra").ToArray()) == null
          && IbkrRestrictions.ParseReasons(zbao.Select((v, i) => i == 3 ? "FUND" : v).ToArray()) == null && IbkrRestrictions.ParseReasons(["4", "2"]) == null,
        "a reply in any other layout isn't read: one field short or long, a fund, or not contract details");

    var config = IbkrConfig.Load();
    Check(config with { ClientId = 78, TradingClientIdSetting = 0 } is { TradingClientId: 79, RestrictionsClientId: 80 }
          && (config with { ClientId = 78, TradingClientIdSetting = 80 }).RestrictionsClientId == 81,
        "its own client ID: data plus 2, or plus 3 when trading has that");
    Check(IbkrRestrictions.AllowedRequests.SetEquals([71, 9]), "it may send only startApi and contract details");

    if (port == 0)
        return;

    var lookups = new IbkrRestrictions(() => IbkrConfig.Load() with { Port = port }, clientId: 96);
    var warnings = new ConcurrentQueue<(string, string)>();
    lookups.Prefetch(["NVDA", "AHMA", "ZZQQX", "BRK/B"]);
    lookups.Charted("ZBAO", (s, r) => warnings.Enqueue((s, r)));
    var watch = Stopwatch.StartNew();
    while (!(lookups.Known("ZBAO") && lookups.Known("BRK B")) && watch.Elapsed < TimeSpan.FromSeconds(20))
        await Task.Delay(50);
    Check(lookups.Reason("zbao") == compliance && lookups.Reason("AHMA") == compliance, $"Gateway: ZBAO and AHMA are restricted ({lookups.Reason("ZBAO")})");
    Check(lookups.Known("NVDA") && lookups.Reason("NVDA") == null && lookups.Known("BRK/B") && lookups.Reason("BRK.B".Replace('.', '/')) == null,
        "NVDA and BRK/B (asked as BRK B) aren't");
    Check(lookups.Known("ZZQQX") && lookups.Reason("ZZQQX") == null, "a symbol IBKR doesn't know counts as unrestricted");
    Check(lookups.Sector("NVDA") is { Sector.Length: > 0, Industry.Length: > 0 } && lookups.Sector("ZZQQX") == null,
        $"Gateway: NVDA's sector comes with it ({lookups.Sector("NVDA")}); a symbol IBKR doesn't know has none");
    Check(warnings.Count == 1 && warnings.TryPeek(out var first) && first == ("ZBAO", compliance), "the charted ZBAO warned once, with IBKR's reason");
    lookups.Charted("ZBAO", (s, r) => warnings.Enqueue((s, r)));
    lookups.Charted("NVDA", (s, r) => warnings.Enqueue((s, r)));
    Check(warnings.Count == 1, "charting it again the same day, or charting NVDA, doesn't");
    Console.WriteLine($"Looked up 5 stocks in {watch.ElapsedMilliseconds} ms");
}

// Which symbol search hits Quantower's search box gets: no warrants unless typed exactly.
void RunSearchFilter()
{
    const string common = "Brand Engagement Network Inc. - Common Stock", warrant = "Brand Engagement Network Inc. - Warrant";
    Check(SearchFilter.Shows("BNAI", common, "BNAI") && !SearchFilter.Shows("BNAIW", warrant, "BNAI"), "typing BNAI finds the stock, not its warrant BNAIW");
    Check(SearchFilter.Shows("BNAIW", warrant, "bnaiw ") && !SearchFilter.Shows("BNAIW", warrant, "BNAIW1"), "typing the warrant's exact symbol still finds it, in any case");
    Check(!SearchFilter.Shows("XYZWS", "XYZ Corp - Warrants, each exercisable for one share", "XYZ"), "Warrants, plural, are left out too");
    Check(SearchFilter.Shows("SNOW", "Snowflake Inc. - Class A Common Stock", "SN") && SearchFilter.Shows("BW", "Babcock & Wilcox Enterprises, Inc. Common Stock", "B"),
        "a stock whose symbol ends in W is kept: it's the description that counts");
    Check(SearchFilter.Shows("ABCR", "ABC Inc. - Rights", "ABC") && SearchFilter.Shows("ABCU", "ABC Inc. - Units", "ABC") && SearchFilter.Shows("ABC", null, "ABC"),
        "rights, units and a missing description are kept");
    Check(!SearchFilter.Shows("ACCO", "Acco Brands Corporation Common Stock", "brand") && !SearchFilter.Shows("BNAI", common, "brand"),
        "a company name doesn't match: \"brand\" finds neither ACCO (Acco Brands) nor BNAI (Brand Engagement)");
    Check(SearchFilter.Shows("BNAI", common, "bna") && SearchFilter.Shows("BNAV", "Amplify Fairlead Tactical Bitcoin ETF", "BNA") && !SearchFilter.Shows("ABNA", "x", "BNA"),
        "tickers that start with what's typed match, in any case; one with it in the middle doesn't");
    Check(SearchFilter.Shows("BRK/B", "Berkshire Hathaway Inc. Class B", "BRK.B") && !SearchFilter.Shows("BNAI", common, "  "), "BRK.B finds BRK/B; blank finds nothing");

    // The typed ticker alone when it's there (your request, 2026-12-01), so Enter opens it.
    string[] abt = ["ABT", "ABTC", "ABTS", "ABTX"];
    Check(SearchFilter.Exact(abt, s => s, "abtc").SequenceEqual(["ABTC"]) && SearchFilter.Exact(abt, s => s, " ABT ").SequenceEqual(["ABT"]),
        "typing a ticker that's there brings it alone, whatever the case or spaces");
    Check(SearchFilter.Exact(abt, s => s, "AB").SequenceEqual(abt) && SearchFilter.Exact(Array.Empty<string>(), s => s, "AB").Count == 0,
        "typing only the start of one keeps them all, to pick from");
    Check(SearchFilter.Exact(["BRK/A", "BRK/B"], s => s, "brk.b").SequenceEqual(["BRK/B"]), "BRK.B brings BRK/B alone");
}

// The stocks opened in a chart, added to the end of IBKR Top Gainers: the current one always, earlier ones over the volume.
void RunCharted()
{
    var charted = new ChartedSymbols();
    const string day = "2026-11-19";
    Check(charted.Add("POAS", day) && !charted.Add("poas", day), "a chart's first bars add its stock; the next timeframes of the same chart change nothing");
    charted.Add("BABA", day);
    charted.Add("SEAT", day);
    Check(charted.Today(day).SequenceEqual(new[] { "SEAT", "BABA", "POAS" }), "most recent first");
    Check(charted.Add("POAS", day) && charted.Today(day).SequenceEqual(new[] { "POAS", "SEAT", "BABA" }), "going back to one moves it up, not in twice");

    var merged = ChartedSymbols.Merge(new[] { "SEAT", "VIVS", "CHSN" }, charted.Today(day));
    Check(merged.SequenceEqual(new[] { "SEAT", "VIVS", "CHSN", "POAS", "BABA" }), $"with no volume rule, the scan's rows come first, then each charted stock it hasn't got ({string.Join(" ", merged)})");

    // POAS on the chart now under the volume, BABA earlier over it, WETO earlier under it.
    var volume = new Dictionary<string, double> { ["POAS"] = 12_000, ["BABA"] = 3_000_000, ["WETO"] = 40_000 };
    Func<string, bool> stays = s => volume.TryGetValue(s, out var v) && v >= 50_000;
    charted.Add("WETO", day);
    charted.Add("POAS", day);
    var byVolume = ChartedSymbols.Merge(new[] { "VIVS" }, charted.Today(day), stays);
    Check(byVolume.SequenceEqual(new[] { "VIVS", "POAS", "BABA" }),
        $"the stock on the chart shows even under the volume; earlier ones stay only over it, so WETO at 40,000 goes ({string.Join(" ", byVolume)})");
    volume["WETO"] = 60_000;
    Check(ChartedSymbols.Merge(new[] { "VIVS" }, charted.Today(day), stays).SequenceEqual(new[] { "VIVS", "POAS", "WETO", "BABA" }), "once it trades past the volume it's back");
    Check(ChartedSymbols.Merge(new[] { "VIVS" }, charted.Today(day), s => false).SequenceEqual(new[] { "VIVS", "POAS" }), "with none over the volume, only the stock on the chart");
    Check(ChartedSymbols.Merge(new[] { "POAS" }, charted.Today(day), s => false).SequenceEqual(new[] { "POAS" }), "a charted stock the scan has isn't in twice");

    for (int i = 0; i < 15; i++)
        charted.Add("S" + i, day);
    Check(charted.Today(day).Count == ChartedSymbols.Most && charted.Today(day)[0] == "S14", $"at most {ChartedSymbols.Most}, the oldest dropped");
    Check(charted.Today("2026-11-20").Count == 0, "a new day starts empty");
    Check(!charted.Add(" ", "2026-11-20") && !charted.Add(null, "2026-11-20"), "a blank symbol is ignored");
}

// Each stock's places climbed in the gainers scan over the last 5 minutes.
void RunRanks()
{
    var ranks = new ScanRanks();
    long Sec(double s) => new DateTime(2026, 11, 19, 15, 0, 0, DateTimeKind.Utc).Ticks + (long)(s * TimeSpan.TicksPerSecond);
    ranks.Record(new[] { "SEAT", "VIVS", "CHSN", "INHD" }, Sec(0));
    Check(double.IsNaN(ranks.Change("SEAT", Sec(0))), "one scan: nothing to compare yet");
    ranks.Record(new[] { "CHSN", "SEAT", "VIVS", "INHD" }, Sec(2));
    Check(ranks.Change("CHSN", Sec(2)) == 2 && ranks.Change("SEAT", Sec(2)) == -1 && ranks.Change("INHD", Sec(2)) == 0,
        "in the first 5 minutes, against the first scan: CHSN up 2, SEAT down 1, INHD where it was (0)");
    for (int t = 4; t <= 300; t += 2)
        ranks.Record(new[] { "CHSN", "SEAT", "VIVS", "INHD" }, Sec(t));
    ranks.Record(new[] { "NEWZ", "SEAT", "CHSN", "VIVS" }, Sec(302));
    Check(ranks.Change("SEAT", Sec(302)) == 0 && ranks.Change("CHSN", Sec(302)) == -2 && ranks.Change("VIVS", Sec(302)) == -1,
        $"against the scan 5 minutes before (the order at 2 s): SEAT back where it was, CHSN down 2, VIVS down 1 ({ranks.Change("SEAT", Sec(302))}, {ranks.Change("CHSN", Sec(302))}, {ranks.Change("VIVS", Sec(302))})");
    Check(ranks.Change("NEWZ", Sec(302)) == 4, $"new to the list at 1st of 4 counts from 5th: up 4 ({ranks.Change("NEWZ", Sec(302))})");
    Check(double.IsNaN(ranks.Change("INHD", Sec(302))) && double.IsNaN(ranks.Change("POAS", Sec(302))), "off the list now: blank");
    for (int t = 304; t <= 610; t += 2)
        ranks.Record(new[] { "NEWZ", "SEAT", "CHSN", "VIVS" }, Sec(t));
    Check(ranks.Change("newz", Sec(610)) == 0 && ranks.Change("CHSN", Sec(610)) == 0, "5 minutes of the same order: 0, whatever the case");
}

// The tape on the chart (Tape): sides as the plugin marks them, the latest prints, fading dots.
void RunTape()
{
    Check(Tape.SideOf(true, false, "ABOVE") == TapeSide.AboveAsk && Tape.SideOf(false, true, "BELOW") == TapeSide.BelowBid
        && Tape.SideOf(true, false, null) == TapeSide.AtAsk && Tape.SideOf(false, true, "") == TapeSide.AtBid && Tape.SideOf(false, false, null) == TapeSide.Between,
        "sides: the plugin's ABOVE and BELOW first, then buy at the ask, sell at the bid, neither between");

    var tape = new Tape();
    var at = new DateTime(2026, 11, 30, 7, 0, 0);
    for (int i = 0; i < 5; i++)
        tape.Add(new TapePrint(1_000 + (i * 1_000), at.AddSeconds(i), 2.50 + (i / 100.0), 100 * (i + 1), TapeSide.AtAsk));
    tape.Add(new TapePrint(9_000, at, 2.6, 0, TapeSide.AtAsk));
    tape.Add(new TapePrint(9_000, at, double.NaN, 100, TapeSide.AtAsk));
    var latest = tape.Latest(3);
    Check(latest.Count == 3 && latest[0].Size == 500 && latest[2].Size == 300, "the latest three, newest first; empty and priceless prints left out");
    Check(tape.Latest(50).Count == 5 && tape.Latest(0).Count == 0, "asking for more than there are gives what there is");
    var fading = tape.Within(5_500, 2_000);
    Check(fading.Count == 2 && fading[0].Ms == 5_000 && fading[1].Ms == 4_000, "within 2 s of 5.5 s: the prints at 5 and 4 s");
    for (int i = 0; i < Tape.Capacity + 10; i++)
        tape.Add(new TapePrint(10_000 + i, at, 3, 1, TapeSide.Between));
    Check(tape.Latest(Tape.Capacity + 50).Count == Tape.Capacity && tape.Latest(1)[0].Ms == 10_000 + Tape.Capacity + 9, $"it keeps the last {Tape.Capacity}, newest first");
    tape.Clear();
    Check(tape.Latest(5).Count == 0, "cleared for a new stock");

    Check(Tape.Fade(0, 5_000) == 1 && Tape.Fade(2_500, 5_000) == 0.5 && Tape.Fade(5_000, 5_000) == 0 && Tape.Fade(9_000, 5_000) == 0 && Tape.Fade(-10, 5_000) == 1,
        "a dot is full when new, half at half the fade, gone at the end");
    Check(Tape.Radius(10_000, 10_000, 2, 11) == 11 && Tape.Radius(40_000, 10_000, 2, 11) == 11 && Tape.Radius(2_500, 10_000, 2, 11) == 6.5f && Tape.Radius(100, double.NaN, 2, 11) == 2,
        "a big print is the largest dot; a quarter of big is halfway, by area; no size to go by is the smallest");
    Check(Tape.TrailX(500, 80, 0, 5_000) == 500 && Tape.TrailX(500, 80, 2_500, 5_000) == 460 && Tape.TrailX(500, 80, 5_000, 5_000) == 420,
        "a dot drifts left across its trail as it fades");
    Check(Tape.IsBig(1_000, 1_000) && !Tape.IsBig(999, 1_000) && !Tape.IsBig(5_000, double.NaN), "big at the threshold or more; nothing is big without one");
    Check(!Tape.Shows(99, 100) && !Tape.Shows(1, 100) && Tape.Shows(100, 100) && Tape.Shows(150, 100) && Tape.Shows(5_000, 100),
        "the chart's tape leaves out prints under 100 shares (your request, 2026-12-02) and keeps 100 and up, mixed lots too");
    Check(Tape.Shows(1, 0) && Tape.Shows(99, 0) && Tape.Shows(1, double.NaN), "set to 0 it shows every print");

    // The stock's baseline (PrintBaseline): its round-lot prints of the last 30 minutes, and the size at the top share.
    var baseline = new PrintBaseline();
    baseline.Add(0, 99);
    baseline.Add(0, 0);
    baseline.Add(0, double.NaN);
    Check(baseline.Count == 0, "odd lots and empty prints are left out");
    for (int i = 1; i <= PrintBaseline.Fewest - 1; i++)
        baseline.Add(i, 100 * i);
    Check(double.IsNaN(baseline.Top(1_000, 0.01)), $"under {PrintBaseline.Fewest} round-lot prints: nothing to go by");
    for (int i = PrintBaseline.Fewest; i <= 100; i++)
        baseline.Add(i, 100 * i);
    double top1 = baseline.Top(3_000, 0.01), top10 = baseline.Top(3_000, 0.10), top50 = baseline.Top(3_000, 0.5);
    Check(top1 == 9_900 && top10 == 9_000 && top50 == 5_000,
        $"100 prints of 100 to 10,000 shares: the top 1% at 9,900, the top 10% at 9,000, half at 5,000 ({top1}, {top10}, {top50})");
    baseline.Add(3_100, 1_000_000);
    Check(baseline.Top(3_500, 0.5) == 5_000, "worked out at most once a second: a print a moment later counts from the next second");
    Check(baseline.Top(4_100, 0.5) == 5_100, $"then it does: 101 prints, half now at the 51st smallest ({baseline.Top(4_100, 0.5)})");
    Check(baseline.Top(4_100, 0.01) == 10_000, $"and the top 1% at the 100th ({baseline.Top(4_100, 0.01)})");
    double expired = baseline.Top(PrintBaseline.WindowMs + 100, 0.01);
    Check(baseline.Count == 1 && double.IsNaN(expired), $"prints over 30 minutes old drop out, leaving too few to go by ({baseline.Count})");
    for (int i = 0; i < PrintBaseline.Capacity + 10; i++)
        baseline.Add(PrintBaseline.WindowMs + 200, 100);
    Check(baseline.Count == PrintBaseline.Capacity, $"it keeps at most {PrintBaseline.Capacity:#,0}, the newest");
    baseline.Clear();
    Check(baseline.Count == 0 && double.IsNaN(baseline.Top(PrintBaseline.WindowMs + 300, 0.01)), "cleared for a new stock");
}

// The depth ladder's numbers (DepthLadder): rows by price without the marker rows, one scale for both sides.
void RunDepthLadder()
{
    Check(DepthLadder.IsMarker("Res") && new[] { "Limit Down", "Limit Up", "Limit Down ~", "Limit Up ~" }.All(l => DepthLadder.IsMarker(l) && LuldBand.IsLabel(l))
        && !DepthLadder.IsMarker("NSDQ") && !DepthLadder.IsMarker(null), "the Res and LULD rows are marks, every venue isn't");
    Check(LuldBand.IsLabel(LuldBand.Label(true, true)) && DepthLadder.IsMarker(LuldBand.Label(false, false)), "the LULD labels the plugin sends are all known as marks");

    // The stock's usual book (BookBaseline; your choice, 2026-12-01): bars against it, with no top.
    var usualBook = new BookBaseline();
    DepthLadder.Row[] Side(double price, double step, params double[] sizes) => sizes.Select((s, i) => new DepthLadder.Row(price + (i * step), s)).ToArray();
    var normalBids = Side(2.50, -0.01, 1_000, 2_000, 3_000, 4_000, 5_000, 1_000, 1_000);
    var normalAsks = Side(2.51, 0.01, 1_000, 2_000, 3_000, 4_000, 5_000);
    Check(usualBook.Sample(0, normalBids, normalAsks) && !usualBook.Sample(1_000, normalBids, normalAsks) && !usualBook.Usual(1_000).Known,
        "a sample every 2 seconds at most, and nothing usual until they span 30 seconds");
    for (long ms = 2_000; ms <= 30_000; ms += 2_000)
        usualBook.Sample(ms, normalBids, normalAsks);
    var usualNow = usualBook.Usual(30_000);
    Check(usualNow.Known && Math.Abs(usualNow.Level - (32_000.0 / 12)) < 1e-9 && usualNow.Near == 15_000,
        $"30 seconds of the same book: a usual level is the average of the 12 sizes near the price, 2,667; a side's 5 nearest add up to 15,000 ({usualNow})");
    Check(BookBaseline.Length(2_000, 2_000, 40) == 40 && BookBaseline.Length(10_000, 2_000, 40) == 200 && BookBaseline.Length(100_000, 2_000, 40) == 2_000 && BookBaseline.Length(0, 2_000, 40) == 0,
        "a usual level is 40 px, five times it 200 px, fifty times it 2,000 px: no top");
    Check(BookBaseline.Shade(500, 2_000) == 0 && BookBaseline.Shade(2_000, 2_000) == 0.5 && BookBaseline.Shade(8_000, 2_000) == 1 && BookBaseline.Shade(80_000, 2_000) == 1,
        "shade: a quarter of usual faintest, usual halfway, four times it or more solid");
    Check(BookBaseline.Near(normalBids) == 15_000 && BookBaseline.Near([]) == 0, "a side's 5 nearest, for the readout against usual");
    usualBook.Clear();
    Check(!usualBook.Usual(40_000).Known, "cleared for another stock");

    // The book's median level now, that the bars go by (your choice, 2026-12-01).
    Check(DepthLadder.MedianLevel([new(2.50, 100), new(2.49, 100), new(2.48, 5_000)], [new(2.51, 100), new(2.52, 1_000)]) == 100
          && DepthLadder.MedianLevel([new(2.50, 100), new(2.49, 300)], [new(2.51, 500), new(2.52, 900)]) == 400 && double.IsNaN(DepthLadder.MedianLevel([], [])),
        "the median of every level both sides: the middle one, or the middle two's average; none with an empty book");

    // Thicker bars on a higher-priced stock's chart (your request, 2026-12-01): prices added up into bars at least 5 px thick.
    Check(DepthLadder.TicksPerBar(10, 5) == 1 && DepthLadder.TicksPerBar(1.5f, 5) == 5 && DepthLadder.TicksPerBar(2.5f, 5) == 2 && DepthLadder.TicksPerBar(0.3f, 5) == 20
          && DepthLadder.TicksPerBar(float.NaN, 5) == 1,
        "a step of 10 px is a bar alone; at 1.5 px, 5 steps make 7.5 px; at 2.5 px, 2 make 5; at 0.3 px, 20 make 6");
    var bidLevels = new DepthLadder.Row[] { new(10.03, 500), new(10.02, 300), new(9.99, 1_000), new(9.97, 200), new(9.93, 4_000) };
    var bidBars = DepthLadder.GroupBy(bidLevels, bids: true, 0.05);
    Check(bidBars.Count == 3 && bidBars[0].Price == 10.03 && bidBars[0].Shares == 1_800 && bidBars[0].Levels.Count == 3 && bidBars[1].Price == 9.98 && bidBars[1].Shares == 200
          && bidBars[2].Price == 9.93 && bidBars[2].Shares == 4_000,
        $"bids in 5-cent bars down from the best bid: 10.03 to 9.99 add up to 1,800, 9.98 to 9.94 has the 9.97, then 9.93 ({string.Join("; ", bidBars.Select(b => $"{b.Price} {b.Shares}"))})");
    var askBars = DepthLadder.GroupBy([new(10.04, 100), new(10.08, 900), new(10.09, 50)], bids: false, 0.05);
    Check(askBars.Count == 2 && askBars[0].Price == 10.04 && askBars[0].Shares == 1_000 && askBars[1].Price == 10.09,
        "asks up from the best ask, so the best bid's bar (hanging from 10.03) and the best ask's (sitting on 10.04) never overlap");
    Check(DepthLadder.GroupBy(bidLevels, bids: true, 0.01).Count == bidLevels.Length, "a bar a step tall is each level alone");
    Check(DepthLadder.MedianGroup(bidBars, askBars) == 1_000, "the median is the bars': of 1,800, 200, 4,000, 1,000 and 50, it's 1,000");

    // The median bar over a rolling window (your choice, 2026-12-01, a minute): a copy of the book each second.
    DepthLadder.Row[] thinBids = [new(10.03, 500), new(10.02, 300)], thinAsks = [new(10.04, 100), new(10.05, 900)];
    DepthLadder.Row[] thickBids = [new(10.03, 10_000), new(10.02, 10_000)], thickAsks = [new(10.04, 10_000), new(10.05, 10_000)];
    var rollingMedian = new BookMedian();
    Check(rollingMedian.Median(0, 60_000, thinBids, thinAsks, 0.01) == 400, "the first copy alone, with no wait: of 500, 300, 100 and 900, 400");
    Check(rollingMedian.Median(500, 60_000, thickBids, thickAsks, 0.01) == 400, "half a second on, no new copy yet, so a book that's suddenly thick doesn't move it");
    Check(rollingMedian.Median(1_000, 60_000, thickBids, thickAsks, 0.01) == 5_450,
        "a second on it's copied, and the median is of both copies' bars: 100, 300, 500, 900 and four 10,000s, so 5,450");
    Check(rollingMedian.Median(61_000, 60_000, thickBids, thickAsks, 0.01) == 10_000, "a minute on, the thin book has gone out of the window");
    var zoomedMedian = new BookMedian();
    Check(zoomedMedian.Median(0, 60_000, thinBids, thinAsks, 0.05) == 900, "in the ladder's bars as drawn now: 5-cent bars of 800 and 1,000, so 900");
    Check(zoomedMedian.Median(200, 60_000, thinBids, thinAsks, 0.01) == 400, "and a zoom that changes the bars takes effect at once");
    var nowMedian = new BookMedian();
    nowMedian.Median(0, 0, thinBids, thinAsks, 0.01);
    Check(nowMedian.Median(1_000, 0, thickBids, thickAsks, 0.01) == 10_000, "with no window, only the latest copy");
    nowMedian.Clear();
    Check(double.IsNaN(nowMedian.Median(2_000, 60_000, [], [], 0.01)), "cleared, and an empty book: none");

    // Net buy/sell acceleration on the tape (your request, 2026-12-01), shown under the ladder's readout.
    Check(FlowAcceleration.Aggression(10.02, 10.00, 10.02) == 1 && FlowAcceleration.Aggression(10.00, 10.00, 10.02) == -1
          && Math.Abs(FlowAcceleration.Aggression(10.01, 10.00, 10.02)) < 1e-9 && FlowAcceleration.Aggression(10.10, 10.00, 10.02) == 3
          && double.IsNaN(FlowAcceleration.Aggression(10.01, 0, 10.02)),
        "aggression: at the ask +1, at the bid -1, midway 0, a sweep through the ask at most 3; none without a quote");
    Check(FlowAcceleration.Weight(10.02, 100, 10.00, 10.02, 0, byAggression: true) == 100 && FlowAcceleration.Weight(10.10, 100, 10.00, 10.02, 0, true) == 300
          && FlowAcceleration.Weight(10.015, 100, 10.00, 10.02, 0, byAggression: false) == 100 && FlowAcceleration.Weight(10.01, 100, double.NaN, double.NaN, -1, true) == -100,
        "a print's weight: shares x aggression (a sweep 3x), or shares x side alone; without a quote, the feed's side");
    var flowAccel = new FlowAcceleration();
    for (long ms = 0; ms < 500; ms += 100)
        flowAccel.Add(ms, 100);
    Check(double.IsNaN(flowAccel.Read(400)), "five prints in: not enough to read yet");
    for (long ms = 500; ms <= 9_900; ms += 100)
        flowAccel.Add(ms, 100);
    Check(double.IsNaN(flowAccel.Read(9_900)), "nor before 10 seconds of tape, while the 10-second window fills");
    for (long ms = 10_000; ms <= 60_000; ms += 100)
        flowAccel.Add(ms, 100);
    double steady = flowAccel.Read(60_000);
    for (long ms = 60_100; ms <= 62_000; ms += 100)
        flowAccel.Add(ms, 500);
    double burst = flowAccel.Read(62_000);
    Check(Math.Abs(steady) < 0.05 && burst > 0.85, $"steady buying is no acceleration ({steady:0.00}); five times the buying for 2 seconds is past +0.85 ({burst:0.00})");
    var sellAccel = new FlowAcceleration();
    for (long ms = 0; ms <= 20_000; ms += 100)
        sellAccel.Add(ms, ms % 200 == 0 ? 100 : -100);
    double balanced = sellAccel.Read(20_000);
    for (long ms = 20_100; ms <= 22_000; ms += 100)
        sellAccel.Add(ms, -500);
    double selling = sellAccel.Read(22_000);
    Check(Math.Abs(balanced) < 0.05 && selling < -0.85, $"buys and sells netting out is none ({balanced:0.00}); then a selling burst is past -0.85 ({selling:0.00})");
    Check(sellAccel.Read(60_000) is var later && (double.IsNaN(later) || Math.Abs(later) < 0.05), "and a quiet tape lets it fade");
    sellAccel.Clear();
    Check(double.IsNaN(sellAccel.Read(60_000)), "cleared for another stock");

    // The readout's lines kept clear of the LULD bands' lines and labels (your request, 2026-12-01).
    Check(DepthLadder.ClearOf(100, 45, 0, 500, []) == 100 && DepthLadder.ClearOf(100, 45, 0, 500, [(300, 320)]) == 100,
        "nothing in the way: where it was asked for");
    Check(DepthLadder.ClearOf(100, 45, 0, 500, [(120, 140)]) == 142 && DepthLadder.ClearOf(100, 45, 0, 500, [(95, 105)]) == 107,
        "the LD band's line and label in the way: just under them (142; 107)");
    Check(DepthLadder.ClearOf(100, 45, 0, 500, [(110, 135)]) == 137,
        "under them even where over would be nearer (63), so it stays off the bid bars above");
    Check(DepthLadder.ClearOf(480, 45, 0, 500, [(470, 490)]) == 423,
        "at the chart's bottom with the LD label pinned there: up over it, as there's no room under");
    Check(DepthLadder.ClearOf(100, 45, 0, 500, [(120, 140), (142, 200)]) == 202,
        "just under the first is on the second, so under that");
    Check(DepthLadder.ClearOf(10, 45, 0, 60, [(0, 60)]) == 10, "nowhere clear on a tiny chart: where it was asked for");

    // The book's depth OFI (your request, 2026-12-01), shown under the readout too.
    DepthLadder.Row[] ofiBids = [new(10.03, 500), new(10.02, 300), new(10.01, 200), new(10.00, 1_000), new(9.99, 400)];
    DepthLadder.Row[] ofiAsks = [new(10.04, 100), new(10.05, 900), new(10.06, 300), new(10.07, 200), new(10.08, 500)];
    DepthLadder.Row[] moreBid = [new(10.03, 700), .. ofiBids[1..]];
    DepthLadder.Row[] moreAsk = [new(10.04, 400), .. ofiAsks[1..]];
    DepthLadder.Row[] upBids = ofiBids.Select(r => new DepthLadder.Row(Math.Round(r.Price + 0.01, 2), r.Shares)).ToArray();
    DepthLadder.Row[] upAsks = ofiAsks.Select(r => new DepthLadder.Row(Math.Round(r.Price + 0.01, 2), r.Shares)).ToArray();
    Check(DepthOfi.Flow(ofiBids, ofiAsks, ofiBids, ofiAsks) == 0 && DepthOfi.Flow(ofiBids, ofiAsks, moreBid, ofiAsks) == 200
          && DepthOfi.Flow(ofiBids, ofiAsks, ofiBids, moreAsk) == -300,
        "depth OFI: the same book is none, 200 more on the best bid +200, 300 more on the best ask -300");
    Check(DepthOfi.Flow(ofiBids, ofiAsks, upBids, upAsks) == 4_400 && DepthOfi.Flow(upBids, upAsks, ofiBids, ofiAsks) == -4_400,
        "the whole book a cent higher counts every level, 2,400 of bids and 2,000 of asks: +4,400, about two sides' depth; a cent lower -4,400");
    var depthOfi = new DepthOfi();
    depthOfi.Book(0, ofiBids, ofiAsks);
    depthOfi.Book(5_000, moreBid, ofiAsks);
    depthOfi.Book(6_000, ofiBids.Take(3).ToArray(), ofiAsks);
    Check(double.IsNaN(depthOfi.Read(9_000)), "under 10 seconds of the book: nothing yet");
    Check(Math.Abs(depthOfi.Read(10_000) - (200 / 2_250.0)) < 1e-9,
        "then the last 10 seconds' 200 over a side's average depth, 2,200 then 2,300 (a book of 3 bid levels passed over): 0.09");
    Check(depthOfi.Read(15_000) == 0, "and once that's over 10 seconds old, 0");
    depthOfi.Clear();
    Check(double.IsNaN(depthOfi.Read(60_000)), "cleared for another stock");

    // Strong is past the stock's own 5% most extreme (your choice, 2026-12-01).
    var spread = DepthOfi.MarksOf(Enumerable.Range(-100, 201).Select(i => (double)i).ToList());
    Check(spread is { Buy: 90, Sell: -90, Own: true }, $"readings from -100 to +100: strong past +90 and -90, their 5% most extreme ({spread})");
    Check(DepthOfi.MarksOf(Enumerable.Repeat(0.0, 400).ToList()) is { Buy: 1, Sell: -1 }, "a book that never moves: strong from +1 and -1, not on nothing");
    var ownMarks = new DepthOfi();
    for (long ms = 0; ms <= 200_000; ms += 1_000)
        ownMarks.Book(ms, ofiBids, ofiAsks);
    Check(ownMarks.Marks(200_000) is { Own: false, Buy: DepthOfi.BuyMark, Sell: DepthOfi.SellMark }, "under 5 minutes of readings: the recordings' marks");
    for (long ms = 201_000; ms <= 400_000; ms += 1_000)
        ownMarks.Book(ms, ofiBids, ofiAsks);
    Check(ownMarks.Marks(400_000) is { Own: true, Buy: 1, Sell: -1 }, "then its own, a still book's being the least, +1 and -1");

    // Logarithmic lengths with no top (your choice, 2026-12-01): the median at 20 px, each doubling another 20.
    Check(DepthLadder.LogLength(100, 100, 20) == 20 && DepthLadder.LogLength(200, 100, 20) == 40 && DepthLadder.LogLength(800, 100, 20) == 80
          && Math.Abs(DepthLadder.LogLength(10_000, 100, 20) - (20 * (1 + Math.Log2(100)))) < 1e-3 && DepthLadder.LogLength(40, 100, 20) == 0,
        "the median 20 px, twice it 40, eight times 80, a hundred times about 153; under half the median, nothing");

    // The LULD bands for the chart (your request, 2026-12-01), from those marker rows.
    var bands = DepthLadder.Luld([(2.56, "NSDQ"), (2.31, LuldBand.Label(false, true)), (2.81, LuldBand.Label(true, false)), (2.20, "Res")]);
    Check(bands.Down == 2.31 && !bands.DownRough && bands.Up == 2.81 && bands.UpRough, $"both bands found, the upper one an estimate ({bands})");
    var none = DepthLadder.Luld([(2.56, "NSDQ"), (0, LuldBand.Label(true, true)), (2.4, null)]);
    Check(double.IsNaN(none.Up) && double.IsNaN(none.Down), "no marker rows (or one with no price): no bands");

    // Sizes as the plugin sends them: hundreds. Two venues at 2.56 add up.
    var bids = DepthLadder.ByPrice([(2.56, 12, "NSDQ"), (2.57, 3, "ARCA"), (2.56, 8, "EDGX"), (2.20, 999_999, "Res"), (2.31, 1, "Limit Down"), (2.55, 0, "IEX")], bids: true);
    Check(bids.Count == 2 && bids[0] == new DepthLadder.Row(2.57, 300) && bids[1] == new DepthLadder.Row(2.56, 2000),
        $"bids by price, best first, in shares; the Res, Limit and empty rows left out ({string.Join(", ", bids)})");
    var asks = DepthLadder.ByPrice([(2.60, 50, "NSDQ"), (2.58, 4, "BATS"), (2.59, 25, "MLCO"), (2.62, 300, "Limit Up ~")], bids: false);
    Check(asks.Select(a => a.Price).SequenceEqual(new[] { 2.58, 2.59, 2.60 }), "asks lowest first");

    double largest = DepthLadder.FullAt(bids, asks, byTier: false, []);
    Check(largest == 5000, $"one scale for both sides: the largest row on either, the ask's 5,000 ({largest})");
    Check(DepthLadder.Strength(2000, largest) == 0.4 && DepthLadder.Strength(5000, largest) == 1 && DepthLadder.Strength(300, largest) == 0.06,
        "a 2,000-share bid is 40% of the way, the largest full, 300 shares 6%");

    (double, double)[] tiers = [(1, 50_000), (5, 20_000), (20, 5_000), (double.PositiveInfinity, 2_000)];
    Check(DepthLadder.TierPrice(bids, asks) == 2.575 && DepthLadder.FullAt(bids, asks, byTier: true, tiers) == 20_000,
        "by tier: the midpoint 2.575 is in $1 to $5, full colour at 20,000");
    Check(DepthLadder.TierShares(0.99, tiers) == 50_000 && DepthLadder.TierShares(1.00, tiers) == 20_000 && DepthLadder.TierShares(4.999, tiers) == 20_000
        && DepthLadder.TierShares(5, tiers) == 5_000 && DepthLadder.TierShares(19.99, tiers) == 5_000 && DepthLadder.TierShares(20, tiers) == 2_000 && DepthLadder.TierShares(350, tiers) == 2_000,
        "tiers: under $1, $1 up to $5, $5 up to $20, $20 and up");
    Check(DepthLadder.Strength(60_000, 50_000) == 1 && DepthLadder.Strength(0, 50_000) == 0 && DepthLadder.Strength(100, double.NaN) == 0, "past full is full; nothing, or no scale, is none");
    Check(DepthLadder.TierPrice([], asks) == 2.58 && double.IsNaN(DepthLadder.FullAt([], [], false, tiers)) && double.IsNaN(DepthLadder.FullAt([], [], true, tiers)),
        "one side only goes by that side; an empty book has no scale, so nothing is drawn");
    Check(DepthLadder.Hundreds(2000) == 20 && DepthLadder.Hundreds(300) == 3 && DepthLadder.Hundreds(85) == 1, "sizes read as the Market Depth panel shows them, in hundreds");
    var labelled = DepthLadder.Labelled([100f, 103f, 106f, 112f, 113f, 125f, 900f], 12, 0, 600);
    Check(labelled.SequenceEqual(new[] { 0, 3, 5 }), $"numbers from the best price out, each 12 px from the last written, none off screen ({string.Join(", ", labelled)})");
    Check(DepthLadder.Labelled([300f, 288f, 276f, 270f], 12, 0, 600).SequenceEqual(new[] { 0, 1, 2 }) && DepthLadder.Labelled([], 12, 0, 600).Count == 0,
        "upward too, as the asks go; the best one always gets its number");
    DepthLadder.Row[] sized = [new(2.50, 900), new(2.49, 1_000), new(2.48, 5_000), new(2.47, 300), new(2.46, 2_500)];
    float[] sizedYs = [100f, 103f, 115f, 127f, 140f];
    var fromTen = DepthLadder.LabelledSizes(sized, sizedYs, 10, 12, 0, 600);
    Check(fromTen.SequenceEqual(new[] { 1, 2, 4 }),
        $"no numbers under 10 hundred: 9 and 3 left out, and the 9 at the best price doesn't crowd out the 10 just under it ({string.Join(", ", fromTen)})");
    Check(DepthLadder.LabelledSizes(sized, sizedYs, 1, 12, 0, 600).SequenceEqual(new[] { 0, 2, 3, 4 }), "from 1: every size, spaced as before");
    Check(DepthLadder.Step(0.0999) == 0.0001 && DepthLadder.Step(0.10) == 0.001 && DepthLadder.Step(0.999) == 0.001 && DepthLadder.Step(1) == 0.01 && DepthLadder.Step(350) == 0.01,
        "every bar is one price step tall, the steps the charts show: $0.0001 under 10 cents, $0.001 to a dollar, a cent from there");

    // Full colour at the last minute's traded shares (your choice, 2026-11-30).
    Check(DepthLadder.FullAtVolume(12_000, 1, bids, asks) == 12_000 && DepthLadder.FullAtVolume(12_000, 0.5, bids, asks) == 6_000,
        "by volume: full colour at the minute's 12,000 shares, or half of it at 0.5");
    Check(DepthLadder.FullAtVolume(0, 1, bids, asks) == 5000 && DepthLadder.FullAtVolume(double.NaN, 1, bids, asks) == 5000,
        "a minute with nothing traded, or none yet, goes by the largest row on either side, 5,000");

    // Full colour at a share of the float (your choice, 2026-11-30).
    Check(DepthLadder.FullAtFloat(5_000_000, 0.01) == 50_000 && DepthLadder.FullAtFloat(661_000, 0.01) == 6_610 && DepthLadder.FullAtFloat(29_520_000, 0.005) == 147_600,
        "by float: 1% of 5M is 50,000 shares, of 661K is 6,610; half a per cent of 29.52M is 147,600");
    Check(double.IsNaN(DepthLadder.FullAtFloat(double.NaN, 0.01)) && double.IsNaN(DepthLadder.FullAtFloat(0, 0.01)) && double.IsNaN(DepthLadder.FullAtFloat(5_000_000, 0)),
        "no float, or no share of it: nothing to go by, so the view falls back to the price tier");

    // Time to clear (your choice, 2026-11-30): a log scale from faintest at 1 s of trading to full at 30 s.
    Check(DepthLadder.LogStrength(1_000, 1_000, 30_000) == 0 && DepthLadder.LogStrength(30_000, 1_000, 30_000) == 1 && DepthLadder.LogStrength(90_000, 1_000, 30_000) == 1
        && DepthLadder.LogStrength(500, 1_000, 30_000) == 0 && Math.Abs(DepthLadder.LogStrength(Math.Sqrt(30) * 1_000, 1_000, 30_000) - 0.5) < 1e-9,
        "log scale: faintest at 1 s of trading or less, full at 30 s or more, halfway at the geometric middle (5.5 s)");
    Check(DepthLadder.LogStrength(0, 1_000, 30_000) == 0 && DepthLadder.LogStrength(5_000, 1_000, 1_000) == 0 && DepthLadder.LogStrength(5_000, double.NaN, 30_000) == 0,
        "log scale with nothing, or no proper range: none");

    static bool Near(double a, double b) => Math.Abs(a - b) < 1e-6;
    long minuteBase = 28_000_000L * TradingPace.MinuteMs;
    long M(double minutes) => minuteBase + (long)(minutes * TradingPace.MinuteMs);
    var pace = new TradingPace();
    pace.Start(M(0.5));
    var p0 = pace.Read(M(0.5), double.NaN);
    Check(double.IsNaN(p0.PerSecond) && double.IsNaN(p0.LongPerSecond) && double.IsNaN(p0.ShortPerSecond) && p0.Scale == 1, "no bars and under 15 s of tape: no pace");
    var p1 = pace.Read(M(0.5), 6_000);
    Check(p1.PerSecond == 100 && double.IsNaN(p1.LongPerSecond), "the tape's 6,000 a minute alone, before the bars: 100 a second");

    // The first read, 6 whole minutes: the 5 before M(0) at 30,000 each, one older left out, the forming minute ignored.
    pace.SetBars([(M(-6), 99_999), (M(-5), 30_000), (M(-4), 30_000), (M(-3), 30_000), (M(-2), 30_000), (M(-1), 30_000), (M(0), 1_000_000)], M(-6), M(0));
    var p2 = pace.Read(M(0.5), 6_000);
    Check(p2.LongPerSecond == 500 && p2.PerSecond == 500 && p2.Scale == 1,
        $"the last 5 whole minutes' 150,000 shares: 500 a second, faster than the tape's minute ({p2.LongPerSecond}, {p2.PerSecond})");
    Check(pace.Read(M(0.5), 60_000).PerSecond == 1_000, "a surge on the tape, 60,000 in the last minute, wins at once: 1,000 a second");

    // The tape from M(1) on, the first whole minute after it started; a print before that isn't compared.
    pace.AddPrint(M(0.6), 1_000);
    foreach (double m in new[] { 1.2, 1.7, 2.1, 2.9, 3.0, 3.5 })
        pace.AddPrint(M(m), 3_000);
    pace.SetBars([(M(-2), 30_000), (M(-1), 30_000), (M(0), 20_000), (M(1), 10_000), (M(2), 10_000), (M(3), 10_000)], M(-2), M(4));
    var p3 = pace.Read(M(4.1), 6_000);
    Check(Near(p3.Scale, 30_000.0 / 18_000) && Near(p3.ShortPerSecond, 6_000 * (30_000.0 / 18_000) / 60) && Near(p3.LongPerSecond, 80_000.0 / 300) && p3.PerSecond == p3.LongPerSecond,
        $"3 whole minutes of both: the market traded 30,000 to the tape's 18,000, so the tape's minute counts x1.67; 5 minutes of bars 80,000 ({p3.Scale:0.000}, {p3.ShortPerSecond:0.0}, {p3.LongPerSecond:0.0})");
    var p4 = pace.Read(M(4) + TradingPace.StaleMs + 1, 6_000);
    Check(double.IsNaN(p4.LongPerSecond) && Near(p4.PerSecond, p4.ShortPerSecond), "bars over 10 minutes old aren't used: the tape alone");

    var quiet = new TradingPace();
    quiet.Start(M(10.5));
    quiet.SetBars([], M(4), M(10));
    var q = quiet.Read(M(10.5), 0);
    Check(q.LongPerSecond == 0 && double.IsNaN(q.PerSecond), "nothing traded in the bars or on the tape: no pace, so the ladder goes by the float");
    pace.Start(M(20));
    Check(double.IsNaN(pace.Read(M(20), double.NaN).PerSecond) && pace.Read(M(20), double.NaN).Scale == 1, "started over for another stock: the last one's bars and tape forgotten");

    // Today's busy pace (your choice, 2026-11-30): the 90th percentile of today's traded minutes, once there are 15.
    var woke = new TradingPace();
    woke.Start(M(0.5));
    var day = Enumerable.Range(1, 20).Select(i => (M(-i), i <= 5 ? 6_000.0 : 60_000.0)).ToList();
    woke.SetBars(day, M(-20), M(0));
    var w1 = woke.Read(M(0.5), 600);
    Check(w1.BusyPerSecond == 1_000 && Near(w1.LongPerSecond, 100) && Near(w1.ShortPerSecond, 10) && w1.PerSecond == 1_000,
        $"a stock that traded 60,000 a minute for 15 minutes and 6,000 for the last 5: measured at its busy 1,000 a second, not the quiet 100 ({w1.BusyPerSecond}, {w1.PerSecond})");
    var fewer = new TradingPace();
    fewer.Start(M(0.5));
    fewer.SetBars(day.Take(14), M(-20), M(0));
    Check(double.IsNaN(fewer.Read(M(0.5), 600).BusyPerSecond), "under 15 traded minutes: no busy pace yet");
    Check(double.IsNaN(woke.Read(M(0) + TradingPace.StaleMs + 1, 600).BusyPerSecond), "bars gone stale: no busy pace either, the tape alone");

    // Settled size (your choice, 2026-11-30): the least a level has shown over the last 2 seconds, 0 until it's been there that long.
    var settle = new LevelWatch(2_000);
    settle.Book(0, [new(1.00, 5_000)], [new(1.01, 2_000)], 1, 500);
    Check(settle.Settled(false, 1.00, 5_000, 1_000) == 0, "a level on the book 1 s of 2: nothing settled yet");
    settle.Book(2_000, [new(1.00, 5_000)], [new(1.01, 2_000)], 1, 500);
    Check(settle.Settled(false, 1.00, 5_000, 2_000) == 5_000, "2 s at 5,000: all 5,000 settled");
    settle.Book(2_500, [new(1.00, 13_100)], [new(1.01, 2_000)], 1, 500);
    Check(settle.Settled(false, 1.00, 13_100, 2_500) == 5_000, "jumps to 13,100: only the 5,000 it kept counts, the rest hollow");
    settle.Book(4_600, [new(1.00, 13_100)], [new(1.01, 2_000)], 1, 500);
    Check(settle.Settled(false, 1.00, 13_100, 4_600) == 13_100, "13,100 kept 2 s: all of it counts");
    Check(new LevelWatch(0).Settled(true, 1.01, 2_000, 0) == 2_000, "with no settling time, all of it counts at once");

    // Pulls: TWG's ask at 1.56 on 2026-11-30, 6,000 then 13,100, gone with about a quarter of it traded.
    var pulls = new LevelWatch(2_000);
    DepthLadder.Row[] bid155 = [new(1.55, 500)];
    pulls.Book(0, bid155, [new(1.56, 6_000), new(1.57, 1_000)], 2, 500);
    pulls.Book(200, bid155, [new(1.56, 13_100), new(1.57, 1_000)], 2, 500);
    pulls.Print(300, 1.56, 1_000);
    pulls.Book(400, bid155, [new(1.57, 1_000)], 2, 500);
    pulls.Book(700, bid155, [new(1.57, 1_000)], 2, 500);
    Check(pulls.Pulls(700).Count == 0, "judged half a second late, for prints that come after the book");
    pulls.Book(950, bid155, [new(1.57, 1_000)], 2, 500);
    var marked = pulls.Pulls(1_000);
    Check(marked.Count == 1 && marked[0].Ask && marked[0].Price == 1.56 && marked[0].Shares == 11_100,
        $"13,100 gone with 1,000 traded on the tape (x2, 2,000 of the market's): 11,100 pulled ({string.Join(", ", marked)})");
    pulls.Book(1_200, bid155, [new(1.57, 1_000)], 2, 500);
    Check(pulls.Pulls(1_200).Count == 1 && pulls.Pulls(3_500).Count == 0, "marked once, and gone after 3 s");

    var eaten = new LevelWatch(2_000);
    eaten.Book(0, [], [new(2.00, 5_000)], 1, 500);
    eaten.Print(100, 2.00, 2_000);
    eaten.Book(400, [], [new(2.02, 1_000)], 1, 500);
    eaten.Print(600, 2.00, 2_600);
    eaten.Book(1_000, [], [new(2.02, 1_000)], 1, 500);
    eaten.Book(1_400, [], [new(2.02, 1_000)], 1, 500);
    Check(eaten.Pulls(1_400).Count == 0, "5,000 gone with 4,600 traded there, some of it printed after the book showed it gone: eaten, not pulled");

    var far = new LevelWatch(2_000);
    DepthLadder.Row[] six = [new(3.00, 100), new(3.01, 100), new(3.02, 100), new(3.03, 100), new(3.04, 100), new(3.05, 50_000)];
    far.Book(0, [], six, 1, 500);
    far.Book(300, [], six[..5], 1, 500);
    far.Book(1_000, [], six[..5], 1, 500);
    Check(far.Pulls(1_000).Count == 0, "a level 6 prices from the front going isn't marked: it may just have dropped off the book's list");
    var small = new LevelWatch(2_000);
    small.Book(0, [], [new(3.00, 800)], 1, 1_000);
    small.Book(300, [], [new(3.01, 100)], 1, 1_000);
    small.Book(1_000, [], [new(3.01, 100)], 1, 1_000);
    Check(small.Pulls(1_000).Count == 0, "800 pulled where under a second of trading (1,000) isn't worth marking");

    // Absorption: half a level's size or more traded at its price in the last 5 s, and it's still there.
    var holds = new LevelWatch(2_000);
    holds.Print(0, 3.00, 5_000);
    holds.Book(100, [new(3.00, 4_000)], [], 1, 1_000);
    Check(!holds.Absorbing(false, 3.00, 4_000, 200, 1, 100), "prints before the level was there don't count");
    holds.Print(1_000, 3.00, 1_000);
    holds.Print(2_000, 3.00, 1_500);
    holds.Book(2_500, [new(3.00, 3_800)], [], 1, 1_000);
    Check(holds.Absorbing(false, 3.00, 3_800, 2_500, 1, 1_000), "2,500 traded into a 3,800 bid that's still there: absorbing");
    Check(!holds.Absorbing(false, 3.00, 3_800, 2_500, 1, 3_000), "unless that's under the least worth marking");
    holds.Book(8_000, [new(3.00, 3_800)], [], 1, 1_000);
    Check(!holds.Absorbing(false, 3.00, 3_800, 8_000, 1, 1_000), "nothing traded there in the last 5 s: not absorbing");
    holds.Book(8_200, [], [], 1, 1_000);
    Check(!holds.Absorbing(false, 3.00, 3_800, 8_200, 1, 0), "gone from the book: not absorbing");

    var minute = new RollingVolume();
    long Ms(double s) => 2_000_000 + (long)(s * 1000);
    Check(double.IsNaN(minute.PerMinute(Ms(0))), "not started: nothing");
    minute.Start(Ms(0));
    minute.Add(Ms(1), 500);
    minute.Add(Ms(9), 1500);
    Check(double.IsNaN(minute.PerMinute(Ms(10))), "under 15 seconds in: nothing yet");
    Check(minute.PerMinute(Ms(20)) == 6000, $"2,000 shares in 20 s scales to 6,000 a minute ({minute.PerMinute(Ms(20))})");
    minute.Add(Ms(40), 3000);
    minute.Add(Ms(40), 0);
    minute.Add(Ms(40), -5);
    Check(minute.PerMinute(Ms(60)) == 5000, $"a whole minute: 500 + 1,500 + 3,000 ({minute.PerMinute(Ms(60))})");
    Check(minute.PerMinute(Ms(61.5)) == 4500 && minute.PerMinute(Ms(69.5)) == 3000, "the oldest prints leave as the minute moves on");
    Check(minute.PerMinute(Ms(200)) == 0, "a stock that stops trading falls to 0");
    minute.Start(Ms(300));
    Check(double.IsNaN(minute.PerMinute(Ms(301))), "starting again forgets the last stock's prints");
}

// Trades a minute from tastytrade's prints (TradeRate). Times in milliseconds, as Environment.TickCount64.
void RunTradeRate()
{
    var rate = new TradeRate();
    long Ms(double s) => 1_000_000 + (long)(s * 1000);
    Check(rate.PerMinute(Ms(0)) == -1, "tape not on: blank");
    rate.OnPrint(Ms(0));
    Check(rate.PerMinute(Ms(1)) == -1, "a print before the tape is on doesn't count, and it's still blank");
    rate.Start(Ms(0));
    for (int i = 0; i < 10; i++)
        rate.OnPrint(Ms(i + 0.5));
    Check(rate.PerMinute(Ms(10)) == -1, "under 15 seconds on: blank");
    for (int i = 10; i < 20; i++)
        rate.OnPrint(Ms(i + 0.5));
    Check(rate.PerMinute(Ms(20)) == 60, $"in the first minute, the prints so far scaled to a minute: 20 in 20 s is 60 ({rate.PerMinute(Ms(20))})");
    Check(rate.PerMinute(Ms(30)) == 40, $"with nothing new, the time still runs: 20 in 30 s is 40 ({rate.PerMinute(Ms(30))})");
    rate.Start(Ms(30));
    Check(rate.PerMinute(Ms(30)) == 40, "turning the tape on again while it's on changes nothing");
    for (int i = 20; i < 60; i++)
        rate.OnPrint(Ms(i + 0.5));
    Check(rate.PerMinute(Ms(60)) == 60, $"a print a second for a minute: 60 ({rate.PerMinute(Ms(60))})");
    Check(rate.PerMinute(Ms(70.5)) == 49, $"the prints older than a minute drop out each second, with nothing new: 49 at 70.5 s ({rate.PerMinute(Ms(70.5))})");
    Check(rate.PerMinute(Ms(200)) == 0, "a stock that stops trading falls to 0");
    for (int i = 0; i < 300; i++)
        rate.OnPrint(Ms(300 + i * 0.1));
    Check(rate.PerMinute(Ms(330)) == 300, $"10 prints a second for 30 s: 300 ({rate.PerMinute(Ms(330))})");
    rate.Stop();
    Check(rate.PerMinute(Ms(331)) == -1, "turned off: blank");
    rate.Start(Ms(400));
    Check(rate.PerMinute(Ms(420)) == 0, "on again: counts afresh, 0 with no prints after 20 s");
}

// Quotes IBKR refuses while the login is open elsewhere (10197) are asked for again; other refusals aren't. Against a
// stand-in for Gateway, with the retry every second instead of every 30.
async Task RunCompetingRetry()
{
    using var gateway = new FakeGateway();
    var sink = new IbkrTestSink();
    var client = new IbkrClient(new IbkrConfig(true, "127.0.0.1", gateway.Port, 1, false)) { CompetingRetryEvery = TimeSpan.FromSeconds(1) };
    client.SetSink(sink);
    client.Start();
    await Until(() => client.State == IbkrState.Live, 10_000);
    Check(client.State == IbkrState.Live, "the client goes live against the stand-in");

    int Asked(string symbol) => gateway.MarketDataRequests.Count(r => r.Symbol == symbol && r.Exchange == "SMART");
    int LastId(string symbol) => gateway.MarketDataRequests.Last(r => r.Symbol == symbol && r.Exchange == "SMART").Id;
    client.SetQuote("COMP", true);
    client.SetQuote("PART", true);
    await Until(() => Asked("COMP") == 1 && Asked("PART") == 1, 5_000);
    int first = LastId("COMP");
    gateway.SendError(first, 10197, "No market data during competing live session");
    gateway.SendError(LastId("PART"), 10090, "Part of requested market data is not subscribed. Subscription-independent ticks are still active.PART AMEX/Auction:225");
    await Until(() => Asked("COMP") >= 2, 5_000);
    Check(Asked("COMP") >= 2 && LastId("COMP") != first, $"a quote refused for a competing session is asked for again, under a new id ({Asked("COMP")} asks)");
    Check(sink.Problems.Any(p => p.StartsWith("COMP Quote 10197")), "the bridge still hears the refusal, so its warning can say why");

    gateway.SendError(LastId("COMP"), 10197, "No market data during competing live session");
    int afterSecond = Asked("COMP");
    await Until(() => Asked("COMP") > afterSecond, 5_000);
    Check(Asked("COMP") > afterSecond, "refused again, it's asked for again on the next round");

    gateway.SendSmartQuote("COMP", 1.20, 500, 1.21, 300);
    await Task.Delay(300);
    int quoting = Asked("COMP");
    await Task.Delay(2_500);
    Check(Asked("COMP") == quoting, $"once it quotes, it isn't asked for again ({quoting} then {Asked("COMP")})");
    Check(Asked("PART") == 1, "a quote refused for anything else (10090 here) isn't asked for again");
    await client.StopAsync();
}

// Depth pacing against a stand-in for Gateway, so it takes no real slots and can't disturb Quantower.
async Task RunDepthPacing()
{
    using var gateway = new FakeGateway();
    var sink = new IbkrTestSink();
    var client = new IbkrClient(new IbkrConfig(true, "127.0.0.1", gateway.Port, 1, false));
    client.SetSink(sink);
    client.Start();
    var timer = Stopwatch.StartNew();
    while (client.State != IbkrState.Live && timer.Elapsed < TimeSpan.FromSeconds(10))
        await Task.Delay(20);
    Check(client.State == IbkrState.Live, "the client goes live against the stand-in");

    // One symbol of each kind of answer. Each request must wait for the one before it.
    gateway.Policy["ROW"] = (FakeGateway.Answer.Row, 150);
    gateway.Policy["REFUSED"] = (FakeGateway.Answer.Refused, 60);
    gateway.Policy["EMPTY"] = (FakeGateway.Answer.Silent, 0);
    gateway.Policy["LAST"] = (FakeGateway.Answer.Row, 20);
    foreach (var symbol in new[] { "ROW", "REFUSED", "EMPTY", "LAST" })
        client.SetDepth(symbol, true);
    await Task.Delay(1800);

    var sent = gateway.DepthRequests.ToList();
    Console.WriteLine($"  sent in order: {string.Join(" ", sent.Select(r => $"{r.Symbol}@{r.Ms}"))}");
    // Housekeeping may already be retrying the refused one, so only the first four are fixed.
    Check(sent.Take(4).Select(r => r.Symbol).SequenceEqual(new[] { "ROW", "REFUSED", "EMPTY", "LAST" }), "one request of each, in the order asked");
    long Ms(string symbol) => sent.First(r => r.Symbol == symbol).Ms;
    Check(Ms("REFUSED") - Ms("ROW") >= 140, $"the next waits for a first row ({Ms("REFUSED") - Ms("ROW")} ms, row took 150)");
    Check(Ms("EMPTY") - Ms("REFUSED") is >= 50 and < 500, $"a refusal lets the next go ({Ms("EMPTY") - Ms("REFUSED")} ms, refusal took 60)");
    Check(Ms("LAST") - Ms("EMPTY") is >= 950 and < 1300, $"silence lets the next go after the limit ({Ms("LAST") - Ms("EMPTY")} ms, limit 1000)");
    Check(gateway.MostUnanswered <= 1, $"never more than one unanswered, apart from a silent book past its limit ({gateway.MostUnanswered})");
    Check(client.WaitingForSlot(IbkrClient.DepthFeed).SequenceEqual(new[] { "REFUSED" }), "the refused symbol is marked as waiting");

    // A DOM switching symbol: cancel and request in one tick must not wait for anything.
    gateway.Policy["SWITCHED"] = (FakeGateway.Answer.Row, 20);
    client.SetDepth("ROW", false);
    client.SetDepth("SWITCHED", true);
    await Task.Delay(300);
    var cancel = gateway.DepthCancels.Last();
    var switched = gateway.DepthRequests.First(r => r.Symbol == "SWITCHED");
    Check(switched.Ms >= cancel.Ms && switched.Ms - cancel.Ms < 100, $"a same-tick switch sends cancel, then request ({switched.Ms - cancel.Ms} ms apart)");
    Check(cancel.IsSmart == "1", "the cancel carries the smart flag");

    // The refused symbol gets in once a retry finds room.
    gateway.Policy["REFUSED"] = (FakeGateway.Answer.Row, 20);
    client.SetDepth("LAST", false);
    var retry = Stopwatch.StartNew();
    while (retry.Elapsed < TimeSpan.FromSeconds(5) && sink.DepthCount.GetValueOrDefault("REFUSED") == 0)
        await Task.Delay(20);
    Check(sink.DepthCount.GetValueOrDefault("REFUSED") > 0, $"a refused symbol gets a book on retry after a cancel ({retry.Elapsed.TotalSeconds:F1} s)");
    Check(gateway.DepthRequests.Select(r => r.Id).Distinct().Count() == gateway.DepthRequests.Count, "a retry asks under a new id");

    // Dropped while still queued: Gateway never hears about it. Dropped while being waited on: it's
    // cancelled, and the queue moves on straight away instead of sitting out the limit.
    gateway.Policy["HOLDING"] = (FakeGateway.Answer.Silent, 0);
    gateway.Policy["QUEUED"] = (FakeGateway.Answer.Row, 20);
    gateway.Policy["AFTER"] = (FakeGateway.Answer.Row, 20);
    client.SetDepth("HOLDING", true);
    await Task.Delay(60);
    client.SetDepth("QUEUED", true);
    await Task.Delay(60);
    client.SetDepth("AFTER", true);
    await Task.Delay(60);
    client.SetDepth("QUEUED", false);
    await Task.Delay(60);
    client.SetDepth("HOLDING", false);
    await Task.Delay(200);
    Check(!gateway.DepthRequests.Any(r => r.Symbol == "QUEUED"), "a symbol dropped while queued is never requested");
    var heldId = gateway.DepthRequests.Last(r => r.Symbol == "HOLDING").Id;
    Check(gateway.DepthCancels.Count(c => c.Id == heldId) == 1, "the one being waited on is cancelled");
    var after = gateway.DepthRequests.LastOrDefault(r => r.Symbol == "AFTER");
    Check(after != default && after.Ms >= gateway.DepthCancels.Last(c => c.Id == heldId).Ms, "its cancel lets the next go at once");

    // A reconnect starts the queue over, and each wanted symbol goes out once, one at a time.
    gateway.ClearLog();
    client.SetDepth("EMPTY", false);
    await Task.Delay(100);
    gateway.ClearLog();
    client.ForceReconnect("harness");
    var back = Stopwatch.StartNew();
    while (back.Elapsed < TimeSpan.FromSeconds(10) && gateway.DepthRequests.Count < 3)
        await Task.Delay(20);
    await Task.Delay(300);
    var again = gateway.DepthRequests.ToList();
    Console.WriteLine($"  after reconnect: {string.Join(" ", again.Select(r => $"{r.Symbol}@{r.Ms}"))}");
    Check(again.Select(r => r.Symbol).Distinct().Count() == again.Count && again.Count == 3, $"each wanted symbol is requested once after a reconnect ({again.Count})");
    Check(gateway.MostUnanswered <= 1, "still one at a time after a reconnect");

    await client.StopAsync();
}

// ARCA, NYSE and BX rows in the depth, from each venue's own quote. First the merge on its own, then
// the client against the stand-in for Gateway.
async Task RunVenueTops()
{
    Check(VenueTops.Label("DRCTEDGE") == "EDGX" && new[] { "EDGEA", "NSDQ", "ARCA", "BATS", "EDGX", "", null }.All(v => VenueTops.Label(v) == v), "DRCTEDGE shows as EDGX, and every other venue as IBKR names it");
    string Venues(List<IbkrDepthRow> rows) => string.Join(" ", rows.Select(r => r.Venue));
    var merged = new List<IbkrDepthRow>();
    var bids = new List<IbkrDepthRow> { new(5.00, 300, "NASDAQ"), new(4.99, 200, "BATS") };
    VenueTops.Merge(bids, [new(5.01, 400, "ARCA"), new(5.00, 200, "NYSE"), new(4.90, 100, "BEX")], true, merged);
    Check(Venues(merged) == "ARCA NASDAQ NYSE BATS BEX", $"bids: each venue in price order, after rows already at its price ({Venues(merged)})");
    Check(bids.Count == 2, "the book itself is left alone");

    var asks = new List<IbkrDepthRow> { new(5.03, 300, "NASDAQ"), new(5.05, 200, "BATS") };
    VenueTops.Merge(asks, [new(5.02, 400, "ARCA"), new(5.05, 100, "NYSE"), new(-1, 0, "BEX")], false, merged);
    Check(Venues(merged) == "ARCA NASDAQ BATS NYSE", $"asks: lowest first, and a venue with no market adds nothing ({Venues(merged)})");

    VenueTops.Merge(bids, [new(0, 100, "ARCA"), new(double.NaN, 100, "NYSE"), new(5.02, 0, "BEX")], true, merged);
    Check(Venues(merged) == "NASDAQ BATS", "a zero price, no price, or no size adds nothing");

    var withArca = new List<IbkrDepthRow> { new(5.00, 300, "ARCA") };
    VenueTops.Merge(withArca, [new(5.01, 400, "ARCA")], true, merged);
    Check(merged.Count == 1 && merged[0].Price == 5.00, "a venue the book already carries isn't added twice");

    using var gateway = new FakeGateway();
    var sink = new IbkrTestSink();
    var client = new IbkrClient(new IbkrConfig(true, "127.0.0.1", gateway.Port, 1, false));
    client.SetSink(sink);
    client.Start();
    var timer = Stopwatch.StartNew();
    while (client.State != IbkrState.Live && timer.Elapsed < TimeSpan.FromSeconds(10))
        await Task.Delay(20);
    Check(client.State == IbkrState.Live, "the client goes live against the stand-in");

    async Task<bool> Until(Func<bool> done)
    {
        var wait = Stopwatch.StartNew();
        while (!done() && wait.Elapsed < TimeSpan.FromSeconds(3))
            await Task.Delay(10);
        return done();
    }

    // The stand-in's book: NASDAQ bid 5.00 x 100, NASDAQ ask 5.05 x 300.
    gateway.VenueQuotes["VEN@ARCA"] = (5.01, 400, 5.04, 200, 0);
    gateway.VenueQuotes["VEN@NYSE"] = (0, 0, 0, 0, 354);
    client.SetDepth("VEN", true);
    Check(await Until(() => sink.Depth.TryGetValue("VEN", out var d) && d.BidTop == 5.01),
        "ARCA's bid above the book's best becomes the top row");
    var view = sink.Depth["VEN"];
    Console.WriteLine($"  book: {view.Bids} bids from {view.BidTop}, {view.Asks} asks from {view.AskTop}, venues {string.Join(" ", view.Venues.Order())}");
    Check(view.AskTop == 5.04 && view.AskTopSize == 200, "and its ask below the book's best does too, with its size");
    Check(view.Venues.SetEquals(new[] { "NASDAQ", "ARCA" }), "NYSE, refused, and BX, with no market, add no rows");
    var asked = gateway.MarketDataRequests.Where(r => r.Symbol == "VEN").ToList();
    Check(asked.Select(r => r.Exchange).Order().SequenceEqual(new[] { "ARCA", "BEX", "NYSE" }), $"one quote per venue, no SMART quote ({string.Join(" ", asked.Select(r => r.Exchange))})");
    Check(sink.Problems.Any(p => p.StartsWith("VEN Venue:NYSE 354")), "the refusal is reported as the venue's");
    Check(!sink.Quotes.ContainsKey("VEN"), "venue quotes never reach the symbol's own quote");

    int deliveries = sink.DepthCount["VEN"];
    gateway.SendVenueQuote("VEN", "ARCA", 4.98, 100, 5.04, 200);
    Check(await Until(() => sink.Depth["VEN"].BidTop == 5.00 && sink.DepthCount["VEN"] > deliveries),
        "a venue's own change sends the book again, with no depth row changing");
    Check(sink.Depth["VEN"].Bids == 2, "ARCA's lower bid now sits under NASDAQ's");

    gateway.SendVenueQuote("VEN", "ARCA", -1, 0, -1, 0);
    Check(await Until(() => sink.Depth["VEN"].Venues.SetEquals(new[] { "NASDAQ" })), "a venue that stops quoting leaves the book");

    // A symbol that gets no depth slot shows nothing, rather than a book of only these rows.
    gateway.Policy["NOSLOT"] = (FakeGateway.Answer.Refused, 20);
    gateway.VenueQuotes["NOSLOT@ARCA"] = (5.01, 400, 5.04, 200, 0);
    client.SetDepth("NOSLOT", true);
    await Task.Delay(600);
    Check(sink.DepthCount.GetValueOrDefault("NOSLOT") == 0, "venue quotes alone never make a book");

    // Turning depth off cancels the venue quotes with it.
    var venueIds = asked.Select(r => r.Id).ToHashSet();
    client.SetDepth("VEN", false);
    await Until(() => gateway.MarketDataCancels.Count(venueIds.Contains) >= 2);
    await Task.Delay(100);
    Check(gateway.MarketDataCancels.Count(venueIds.Contains) == 2, $"the venue quotes are cancelled with the depth, all but the refused one ({gateway.MarketDataCancels.Count(venueIds.Contains)})");
    Check(client.State == IbkrState.Live, "the canary is untouched");
    Check(IbkrClient.AllowedRequests.SetEquals(new[] { 71, 59, 1, 2, 10, 11, 97, 98, 20, 25, 22, 23 }), "the whitelist is unchanged: market data, history and the scanner, no orders");

    await client.StopAsync();
}

// The indicator's session VWAP: made-up bars around each restart, then, given IBKR's 1-minute bars saved by
// analysis\ibkr_history.py, NXXT's values on 2026-11-11 to compare with the ones worked out separately in
// Python with (H+L+C)/3: from 4:00 ET only, 1.0399, 1.4008 and 1.4833 at 11:00, 13:40 and 16:00 ET; by
// session (4:00, 9:30, 16:00 ET), 0.1653, 1.5157 and 4.7286 at 9:30, 16:00 and 18:00 ET. The after-hours
// one is what the user's reference showed: about 4.65 at about 18:15 ET.
void RunSessionVwap(string barsFile)
{
    var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
    DateTime Et(int day, int h, int m) => TimeZoneInfo.ConvertTimeToUtc(new DateTime(2026, 11, day, h, m, 0), eastern);
    var premarket = new TimeSpan(4, 0, 0);
    var open = new TimeSpan(9, 30, 0);
    var afterHours = new TimeSpan(16, 0, 0);

    var vwap = new SessionVwap(premarket);
    double v1 = vwap.Update(Et(10, 19, 0), default, 0.20, 0.18, 0.19, 1_000_000);
    double v2 = vwap.Update(Et(11, 3, 59), Et(10, 19, 0), 0.25, 0.23, 0.24, 1_000_000);
    Check(Math.Abs(v2 - (0.19 + 0.24) / 2) < 1e-9, $"after-hours and overnight bars before 4:00 ET belong to the day before ({v2})");
    double v3 = vwap.Update(Et(11, 4, 0), Et(11, 3, 59), 1.10, 0.90, 1.00, 500_000);
    Check(Math.Abs(v3 - 1.00) < 1e-9, $"the 4:00 ET bar starts over ({v3})");
    double v4 = vwap.Update(Et(11, 4, 1), Et(11, 4, 0), 2.10, 1.90, 2.00, 500_000);
    Check(Math.Abs(v4 - 1.50) < 1e-9, "and later bars weigh in by volume");
    double v4Again = vwap.Update(Et(11, 4, 1), Et(11, 4, 0), 2.10, 1.90, 2.00, 1_500_000);
    Check(Math.Abs(v4Again - 1.75) < 1e-9, "a bar that's still forming replaces its own earlier contribution, not adds to it");
    Check(double.IsNaN(new SessionVwap(open).Update(Et(11, 9, 30), default, 1, 1, 1, 0)), "no volume, no VWAP yet");
    var regular = new SessionVwap(open);
    Check(regular.SessionOf(Et(11, 9, 29)) != regular.SessionOf(Et(11, 9, 30)), "with a 9:30 start, 9:29 belongs to the day before");

    // By session: premarket, regular hours and after hours each start over.
    var sessions = new SessionVwap(afterHours, premarket, open);
    Check(sessions.SessionOf(Et(11, 9, 29)) != sessions.SessionOf(Et(11, 9, 30)), "9:30 starts the regular session");
    Check(sessions.SessionOf(Et(11, 15, 59)) != sessions.SessionOf(Et(11, 16, 0)), "16:00 starts after hours");
    Check(sessions.SessionOf(Et(11, 4, 0)) != sessions.SessionOf(Et(11, 3, 59)), "4:00 starts premarket");
    Check(sessions.SessionOf(Et(10, 16, 0)) == sessions.SessionOf(Et(11, 3, 59)), "overnight stays with the after-hours session before it");
    Check(sessions.SessionOf(Et(11, 9, 30)) == new DateTime(2026, 11, 11, 9, 30, 0), "a session is named by its start, New York time, whatever order the starts came in");
    double a1 = sessions.Update(Et(11, 15, 59), default, 1.00, 1.00, 1.00, 1_000);
    double a2 = sessions.Update(Et(11, 16, 0), Et(11, 15, 59), 5.00, 5.00, 5.00, 1_000);
    Check(Math.Abs(a1 - 1.00) < 1e-9 && Math.Abs(a2 - 5.00) < 1e-9, $"the after-hours VWAP leaves the regular session out ({a2})");

    // Where the line breaks: the first bar of a session with a VWAP, not a quiet bar before it.
    var lines = new SessionVwap(premarket, open, afterHours);
    lines.Update(Et(11, 3, 59), default, 1, 1, 1, 100);
    lines.Update(Et(11, 4, 0), Et(11, 3, 59), 1, 1, 1, 0);
    lines.Update(Et(11, 4, 1), Et(11, 4, 0), 1, 1, 1, 100);
    lines.Update(Et(11, 4, 2), Et(11, 4, 1), 1, 1, 1, 100);
    Check(lines.BeginsLine(Et(11, 3, 59)), "the chart's first bar with volume begins a line");
    Check(!lines.BeginsLine(Et(11, 4, 0)), "a session's opening bar with no volume has no VWAP, so no line begins there");
    Check(lines.BeginsLine(Et(11, 4, 1)), "the session's first bar with volume begins its line");
    Check(!lines.BeginsLine(Et(11, 4, 2)), "later bars carry on the line");

    if (barsFile == null)
        return;

    foreach (var symbol in File.ReadLines(barsFile).Select(l => l.Split('\t')[0]).Distinct())
    {
        var bars = File.ReadLines(barsFile).Select(l => l.Split('\t')).Where(f => f[0] == symbol)
            .Select(f => (Time: DateTime.UnixEpoch.AddSeconds(long.Parse(f[2], CultureInfo.InvariantCulture)), H: double.Parse(f[4], CultureInfo.InvariantCulture),
                L: double.Parse(f[5], CultureInfo.InvariantCulture), C: double.Parse(f[6], CultureInfo.InvariantCulture), V: double.Parse(f[7], CultureInfo.InvariantCulture)))
            .OrderBy(b => b.Time).ToList();

        // The VWAP through the last bar before each time, and where lines began.
        string Replay(SessionVwap replay, DateTime[] at)
        {
            var shown = new List<string>();
            var begins = new List<string>();
            DateTime previous = default;
            double last = double.NaN;
            int next = 0;
            foreach (var bar in bars)
            {
                while (next < at.Length && bar.Time >= at[next])
                {
                    shown.Add($"{TimeZoneInfo.ConvertTimeFromUtc(at[next], eastern):HH:mm} ET {last:0.0000}");
                    next++;
                }

                last = replay.Update(bar.Time, previous, bar.H, bar.L, bar.C, bar.V);
                if (replay.BeginsLine(bar.Time))
                    begins.Add($"{TimeZoneInfo.ConvertTimeFromUtc(bar.Time, eastern):MM-dd HH:mm}");
                previous = bar.Time;
            }

            return $"{string.Join(", ", shown)}; lines begin {string.Join(", ", begins)}";
        }

        Console.WriteLine($"{symbol} VWAP from 4:00 ET only: {Replay(new SessionVwap(premarket), new[] { Et(11, 11, 0), Et(11, 13, 40), Et(11, 16, 0) })}");
        Console.WriteLine($"{symbol} VWAP by session: {Replay(new SessionVwap(premarket, open, afterHours), new[] { Et(11, 9, 30), Et(11, 16, 0), Et(11, 18, 0) })}");
    }
}

// The stale-feed check, offline: any data keeps a feed alive, and the limits by session.
void RunHealth()
{
    var et = (int hour, int minute, int day) => new DateTime(2026, 11, day, 0, 0, 0, DateTimeKind.Utc).AddHours(hour + 5).AddMinutes(minute);
    Check(FeedHealth.SilenceLimit(et(10, 0, 4)) == TimeSpan.FromSeconds(5), "regular hours limit 5s");
    Check(FeedHealth.SilenceLimit(et(5, 0, 4)) == TimeSpan.FromSeconds(15), "premarket limit 15s");
    Check(FeedHealth.SilenceLimit(et(17, 0, 4)) == TimeSpan.FromSeconds(60), "after-hours limit 60s, now that any data counts");
    Check(FeedHealth.SilenceLimit(et(1, 0, 4)) == TimeSpan.FromSeconds(120), "overnight limit 120s");
    Check(FeedHealth.SilenceLimit(et(12, 0, 7)) == null, "Saturday off");

    // After hours on a Wednesday: 60 s allowed.
    long freq = Stopwatch.Frequency;
    long t0 = Stopwatch.GetTimestamp();
    var health = new FeedHealth();
    var afterHours = et(17, 6, 11);
    health.OnData(t0);
    Check(health.Evaluate(afterHours, t0 + 30 * freq) == HealthChange.None, "30 s with no data at all after hours isn't stale any more (it was at 20 s)");
    Check(health.Evaluate(afterHours, t0 + 61 * freq) == HealthChange.WentStale, "61 s with nothing at all is");
    health.OnData(t0 + 62 * freq);
    Check(health.Evaluate(afterHours, t0 + 62 * freq) == HealthChange.Recovered && health.DataSeen == 2, "and any data clears it");
}

// Paper trading against a stand-in for Gateway: the order message field for field against ib_insync's,
// the account and order lifecycle, a reconnect, and refusal of anything but a paper account. No real
// Gateway or account is involved.
async Task RunTrader()
{
    static async Task<bool> WaitFor(Func<bool> condition, double seconds = 5)
    {
        var clock = Stopwatch.StartNew();
        while (!condition() && clock.Elapsed.TotalSeconds < seconds)
            await Task.Delay(20);
        return condition();
    }

    // Built by ib_insync 0.9.86's own placeOrder for server version 176, with no connection
    // (analysis\ibinsync_order_fields.py, run with momo-algo's .venv): LMT buy, MKT sell, STP sell, STP LMT buy GTC.
    string[] reference =
    [
        "3|101|0|NXXT|STK||0.0|||SMART||USD|||||BUY|100|LMT|3.45||DAY||DU000000|O|0||1|0|0|0|0|0|1|0||0.0||||||||0||-1|0|||0|||0|0||0||||||0|||||0|||||||||||0|||0|0|||0||0|0|0|0|||||||0|||||||||0|0|0|0|||0||",
        "3|102|0|NXXT|STK||0.0|||SMART||USD|||||SELL|250|MKT|||DAY||DU000000|O|0||1|0|0|0|0|0|0|0||0.0||||||||0||-1|0|||0|||0|0||0||||||0|||||0|||||||||||0|||0|0|||0||0|0|0|0|||||||0|||||||||0|0|0|0|||0||",
        "3|103|0|NXXT|STK||0.0|||SMART||USD|||||SELL|100|STP||3.1|DAY||DU000000|O|0||1|0|0|0|0|0|0|0||0.0||||||||0||-1|0|||0|||0|0||0||||||0|||||0|||||||||||0|||0|0|||0||0|0|0|0|||||||0|||||||||0|0|0|0|||0||",
        "3|104|0|NXXT|STK||0.0|||SMART||USD|||||BUY|300|STP LMT|0.1234|0.12|GTC||DU000000|O|0||1|0|0|0|0|0|1|0||0.0||||||||0||-1|0|||0|||0|0||0||||||0|||||0|||||||||||0|||0|0|||0||0|0|0|0|||||||0|||||||||0|0|0|0|||0||",
    ];
    IbkrOrder Ord(int id, bool buy, double qty, string type, double lmt, double stp, string tif) =>
        new(id, "DU000000", "NXXT", buy, qty, type, lmt, stp, tif, IbkrTrader.OutsideRthFor(type), "PendingSubmit", 0, 0, DateTime.UtcNow);
    string Joined(IEnumerable<object> fields) =>
        string.Join("|", fields.Select(f => f is bool b ? (b ? "1" : "0") : Convert.ToString(f, CultureInfo.InvariantCulture)));
    string FirstDifference(string a, string b)
    {
        var x = a.Split('|');
        var y = b.Split('|');
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            if (i >= x.Length || i >= y.Length || x[i] != y[i])
                return $"field {i}: ours '{(i < x.Length ? x[i] : "(none)")}', ib_insync '{(i < y.Length ? y[i] : "(none)")}'";
        }

        return "same";
    }

    var ours = new[]
    {
        Ord(101, true, 100, "LMT", 3.45, double.NaN, "DAY"),
        Ord(102, false, 250, "MKT", double.NaN, double.NaN, "DAY"),
        Ord(103, false, 100, "STP", double.NaN, 3.1, "DAY"),
        Ord(104, true, 300, "STP LMT", 0.1234, 0.12, "GTC"),
    };
    for (int i = 0; i < ours.Length; i++)
    {
        string mine = Joined(IbkrTrader.PlaceOrderFields(ours[i]));
        Check(mine == reference[i], $"placeOrder for {ours[i].Type} matches ib_insync field for field, 115 fields ({FirstDifference(mine, reference[i])})");
    }

    Check(!IbkrClient.AllowedRequests.Overlaps([3, 4, 5, 6, 7, 8, 61, 62]), "the market data connection still can't send an order or ask about the account");
    Check(IbkrTrader.AllowedRequests.SetEquals([71, 61, 62, 5, 7, 3, 4]), "the trading connection can send only startApi, positions, account summary, open orders, fills, place and cancel");
    Check(IbkrTrader.ParseTime("20261111  13:45:00 US/Eastern") == new DateTime(2026, 11, 11, 18, 45, 0, DateTimeKind.Utc), "IBKR's fill time with its zone reads as UTC");

    // 2026-11-11: orders went out as "WHLR | tasty" and IBKR answered 200, no security definition.
    Check(TradingSymbols.ToIbkr("WHLR | tasty") == "WHLR" && TradingSymbols.ToIbkr("BRK/B | tasty") == "BRK B" && TradingSymbols.ToIbkr("NXXT") == "NXXT",
        "Quantower's symbol ID loses its connection tag on the way to IBKR, and a share class gets IBKR's space");
    Check(TradingSymbols.FromIbkr("WHLR", "tasty") == "WHLR | tasty" && TradingSymbols.FromIbkr("BRK B", "tasty") == "BRK/B | tasty",
        "and IBKR's symbol gets it back on the way to Quantower");

    // A paper account.
    using var gateway = new FakeTradingGateway();
    var sink = new TraderTestSink();
    var trader = new IbkrTrader("127.0.0.1", gateway.Port, 79);
    trader.SetSink(sink);
    trader.Start();
    await WaitFor(() => trader.Ready && gateway.Count("7") == 1);
    Check(trader.Ready && trader.Account == "DU000000", "ready on the paper account the Gateway names");
    Check(string.Join(",", gateway.Received.Select(r => r[0])) == "71,61,62,5,7", $"asks only for positions, the account summary, open orders and today's fills ({string.Join(",", gateway.Received.Select(r => r[0]))})");
    Check(gateway.Received.First()[2] == "79", "on its own client ID");

    var (id, error) = trader.Place(new IbkrOrderTicket("NXXT", true, 100, "LMT", 3.45, double.NaN, "DAY"));
    await WaitFor(() => gateway.Count("3") == 1);
    string sent = gateway.Count("3") == 1 ? string.Join("|", gateway.LastOf("3")) : "";
    Check(error == null && id == 101 && sent == reference[0], $"a limit order goes out as ib_insync sends it, on the Gateway's next order ID ({FirstDifference(sent, reference[0])})");
    Check(sink.Orders.Any(o => o.Id == 101 && o.Status == "PendingSubmit"), "and shows at once as pending");

    gateway.Send("5", "101", "0", "NXXT", "STK", "", "0", "", "", "SMART", "USD", "NXXT", "NMS", "BUY", "100", "LMT", "3.45", "0", "DAY", "", "DU000000", "O", "0", "", "79", "123", "1", "0");
    gateway.Send("3", "101", "Submitted", "0", "100", "0", "123", "0", "0", "79", "", "0");
    await WaitFor(() => trader.Order(101)?.Status == "Submitted");
    Check(trader.Order(101)?.Status == "Submitted" && trader.OpenOrders().Count == 1 && trader.Order(101).OutsideRth, "IBKR's open order and status make it working, allowed outside regular hours");

    gateway.Send("11", "-1", "101", "0", "NXXT", "STK", "", "0", "", "", "ISLAND", "USD", "NXXT", "NMS", "0001.01", "20261111 13:45:00 US/Eastern", "DU000000", "ISLAND", "BOT", "100", "3.45", "123", "79", "0", "100", "3.45", "", "", "", "", "1");
    gateway.Send("59", "1", "0001.01", "1.0", "USD", "1.7976931348623157E308", "1.7976931348623157E308", "");
    gateway.Send("3", "101", "Filled", "100", "0", "3.45", "123", "0", "3.45", "79", "", "0");
    gateway.Send("61", "3", "DU000000", "0", "NXXT", "STK", "", "0", "", "", "NASDAQ", "USD", "NXXT", "NMS", "100", "3.46");
    gateway.Send("63", "1", "9001", "DU000000", "NetLiquidation", "1000000.00", "USD");
    await WaitFor(() => trader.Positions().Count == 1 && trader.Fills().Any(f => f.Commission == 1.0) && trader.Order(101).IsDone && sink.Accounts.Any());
    var fill = trader.Fills().FirstOrDefault();
    Check(trader.Order(101).IsDone && trader.OpenOrders().Count == 0, "filled, it's no longer working");
    Check(fill is { Buy: true, Shares: 100, Price: 3.45, Commission: 1.0, OrderId: 101 } && fill.TimeUtc == new DateTime(2026, 11, 11, 18, 45, 0, DateTimeKind.Utc), $"the fill has its commission and IBKR's time ({fill})");
    Check(trader.Positions() is [{ Symbol: "NXXT", Quantity: 100, AvgCost: 3.46 }], "the position is IBKR's");
    Check(sink.Accounts.Any(a => a.Account == "DU000000" && a.Values.GetValueOrDefault("NetLiquidation") == "1000000.00"), "the account's values reach the sink");
    Check(double.IsNaN(fill.RealizedPnl), "a buy that opened has no realized P&L (IBKR sends the largest double for it)");
    gateway.Send("11", "-1", "101", "0", "NXXT", "STK", "", "0", "", "", "ISLAND", "USD", "NXXT", "NMS", "0001.02", "20261111 13:50:00 US/Eastern", "DU000000", "ISLAND", "SLD", "100", "3.60", "123", "79", "0", "100", "3.60", "", "", "", "", "1");
    gateway.Send("59", "1", "0001.02", "1.0", "USD", "13.0", "1.7976931348623157E308", "");
    await WaitFor(() => trader.Fills().Any(f => f.ExecId == "0001.02" && f.Commission == 1.0));
    var closing = trader.Fills().First(f => f.ExecId == "0001.02");
    Check(closing is { Buy: false, Shares: 100, Price: 3.60, Commission: 1.0, RealizedPnl: 13.0 }, $"a sell that closed has IBKR's realized P&L, after commissions ({closing})");
    Check(IbkrTrader.Reported(1.7976931348623157E308) is double.NaN && IbkrTrader.Reported(-42.5) == -42.5, "IBKR's 'not set' reads as no number; a loss reads as itself");
    var day = new DateTime(2026, 11, 19, 15, 0, 0, DateTimeKind.Utc);
    IbkrFill F(string id, int min, bool buy, double shares, string symbol = "SEAT") => new(id, 1, "DU1", symbol, buy, shares, 1.9, day.AddMinutes(min), 1);
    var day1 = new[] { F("a", 0, true, 1000), F("b", 1, false, 400), F("c", 2, false, 600), F("d", 3, false, 300), F("e", 4, true, 300), F("f", 5, true, 200, "VIVS") };
    var closes = IbkrTrader.Closes(day1, new Dictionary<string, double>());
    Check(!closes["a"] && closes["b"] && closes["c"] && !closes["d"] && closes["e"] && !closes["f"],
        $"from flat: buy 1,000 opens, selling 400 and 600 close, then selling 300 opens a short that buying 300 closes; each symbol on its own ({string.Join(" ", closes.Select(c => c.Key + (c.Value ? "=close" : "=open")))})");
    var carried = IbkrTrader.Closes([F("g", 0, false, 500)], new Dictionary<string, double> { [IbkrTrader.PositionKey("DU1", "SEAT")] = 500 });
    Check(carried["g"], "held overnight: the first sell of the day closes");

    // The position's line at the fill, fees left out (your request, 2026-11-30): IBKR's avgCost has the commission in it.
    IbkrFill G(string id, int sec, bool buy, double shares, double price, string symbol = "APUS") => new(id, 1, "DU1", symbol, buy, shares, price, day.AddSeconds(sec), 1);
    double Entry(IEnumerable<IbkrFill> fills, double start, double now, string symbol = "APUS") => IbkrTrader.EntryPrice(fills, "DU1", symbol, start, now);
    Check(Entry([G("1", 0, true, 100, 4.20)], 0, 100) == 4.20, "APUS bought 100 at 4.20 with a $1 commission: the line's at 4.20, not IBKR's 4.21");
    var blocks = Enumerable.Range(0, 10).Select(i => G($"b{i}", i, true, 10, 1.50 + (i / 100.0))).ToList();
    Check(Math.Abs(Entry(blocks, 0, 100) - 1.545) < 1e-9, $"one order filled in ten blocks of 10 at 1.50 to 1.59: their average, 1.545 ({Entry(blocks, 0, 100)})");
    var scaled = new[] { G("s1", 0, true, 100, 2.00), G("s2", 1, true, 300, 2.40), G("s3", 2, false, 200, 2.50) };
    Check(Math.Abs(Entry(scaled, 0, 200) - 2.30) < 1e-9, $"100 at 2.00 and 300 at 2.40 average 2.30, and selling 200 leaves the rest at 2.30 ({Entry(scaled, 0, 200)})");
    var flipped = new[] { G("f1", 0, true, 100, 3.00), G("f2", 1, false, 300, 3.20) };
    Check(Entry(flipped, 0, -200) == 3.20, "long 100 then selling 300: short 200 from the fill that went through flat, 3.20");
    var reopened = new[] { G("a1", 0, true, 100, 1.00), G("a2", 1, false, 100, 1.10), G("a3", 2, true, 50, 1.20), G("a4", 3, true, 40, 9.99, "OTHR") };
    Check(Entry(reopened, 0, 50) == 1.20, "flat, then 50 at 1.20: 1.20, whatever another stock did");
    Check(double.IsNaN(Entry([G("c1", 0, true, 100, 2.00)], 500, 600)), "500 carried from before today and never flat since: not known, so IBKR's avgCost stays");
    Check(Entry([G("c2", 0, false, 500, 2.00), G("c3", 1, true, 100, 2.10)], 500, 100) == 2.10, "carried 500 sold out, then 100 bought at 2.10: known again from flat");
    Check(double.IsNaN(Entry([G("n1", 0, true, 100, 4.20)], 0, 200)), "IBKR holds 200 but only 100 of fills are in: not known yet, until the next fill comes");
    double pct = IbkrTrader.PnlPercent(false, 3.60, 100, 14, 13);
    Check(Math.Abs(pct - (13.0 / 346 * 100)) < 1e-9, $"selling 100 at 3.60 for 14 gross, 13 net: the shares cost 346, so +3.76% ({pct:0.00})");
    double cover = IbkrTrader.PnlPercent(true, 3.40, 100, 9, 8);
    Check(Math.Abs(cover - (8.0 / 349 * 100)) < 1e-9 && double.IsNaN(IbkrTrader.PnlPercent(false, 1, 10, 20, 19)),
        $"covering a short at 3.40 for 9 gross: shorted for 349, so +{cover:0.00}%; a cost of nothing or less gives no percentage");

    var (id2, _) = trader.Place(new IbkrOrderTicket("NXXT", false, 100, "LMT", 3.60, double.NaN, "DAY"));
    gateway.Send("3", id2.ToString(CultureInfo.InvariantCulture), "Submitted", "0", "100", "0", "124", "0", "0", "79", "", "0");
    await WaitFor(() => trader.Order(id2)?.Status == "Submitted");
    string modifyError = trader.Modify(id2, 100, 3.65, double.NaN);
    await WaitFor(() => gateway.Count("3") == 3);
    var modified = gateway.LastOf("3");
    Check(id2 == 102 && modifyError == null && modified[1] == "102" && modified[19] == "3.65" && modified[16] == "SELL", "a change goes out on the same order ID with the new price");
    string cancelError = trader.Cancel(id2);
    await WaitFor(() => gateway.Count("4") == 1);
    Check(cancelError == null && string.Join("|", gateway.LastOf("4") ?? []) == "4|1|102|", "a cancel is 4, 1, the ID and an empty time");
    gateway.Send("3", "102", "Cancelled", "0", "100", "0", "124", "0", "0", "79", "", "0");
    await WaitFor(() => sink.Orders.LastOrDefault(o => o.Id == 102)?.Status == "Cancelled");
    Check(trader.Order(102)?.IsDone == true && sink.Orders.Last(o => o.Id == 102).Status == "Cancelled", "cancelled, it's done");

    var (id3, _) = trader.Place(new IbkrOrderTicket("NXXT", true, 100, "LMT", 3.457, double.NaN, "DAY"));
    gateway.Send("4", "2", id3.ToString(CultureInfo.InvariantCulture), "110", "The price does not conform to the minimum price variation for this contract.", "");
    await WaitFor(() => sink.Orders.LastOrDefault(o => o.Id == id3)?.IsDone == true);
    Check(gateway.LastOf("3")[19] == "3.457", "a price goes out exactly as entered, not cut to the display's decimals");
    Check(sink.Messages.Any(m => m.OrderId == id3 && m.Code == 110 && m.Ended) && trader.Order(id3)?.Status == "Inactive",
        "IBKR's 110 on an order it never acknowledged reaches the sink as a refusal, and the order is done");

    // A warning on a working order leaves it working; an error ends it, as in ib_insync.
    var (idWarn, _) = trader.Place(new IbkrOrderTicket("NXXT", true, 100, "LMT", 3.30, double.NaN, "DAY"));
    gateway.Send("3", idWarn.ToString(CultureInfo.InvariantCulture), "Submitted", "0", "100", "0", "126", "0", "0", "79", "", "0");
    await WaitFor(() => trader.Order(idWarn)?.Status == "Submitted");
    gateway.Send("4", "2", idWarn.ToString(CultureInfo.InvariantCulture), "399", "Order Message: warning", "");
    await WaitFor(() => sink.Messages.Any(m => m.OrderId == idWarn));
    Check(sink.Messages.Any(m => m.OrderId == idWarn && !m.Ended) && !trader.Order(idWarn).IsDone, "a warning (399) leaves a working order working");
    gateway.Send("4", "2", idWarn.ToString(CultureInfo.InvariantCulture), "201", "Order rejected - reason: test", "");
    await WaitFor(() => sink.Orders.LastOrDefault(o => o.Id == idWarn)?.IsDone == true);
    Check(trader.Order(idWarn)?.Status == "Cancelled" && sink.Messages.Any(m => m.OrderId == idWarn && m.Code == 201 && m.Ended), "an error (201) ends it");

    Check(trader.Place(new IbkrOrderTicket("NXXT", true, 10.5, "LMT", 3, double.NaN, "DAY")).Error != null, "part shares are refused before anything is sent");
    Check(trader.Place(new IbkrOrderTicket("NXXT", true, 100, "LMT", double.NaN, double.NaN, "DAY")).Error != null, "so is a limit order with no price");
    Check(trader.Place(new IbkrOrderTicket("NXXT", true, 100, "TRAIL", double.NaN, double.NaN, "DAY")).Error != null, "and an order type that isn't built");
    Check(gateway.Count("3") == 5, "none of those went out");

    // A reconnect: what IBKR no longer reports is no longer shown, and order IDs don't repeat.
    var (id4, _) = trader.Place(new IbkrOrderTicket("NXXT", true, 100, "LMT", 3.40, double.NaN, "DAY"));
    gateway.Send("3", id4.ToString(CultureInfo.InvariantCulture), "Submitted", "0", "100", "0", "125", "0", "0", "79", "", "0");
    await WaitFor(() => trader.Order(id4)?.Status == "Submitted");
    gateway.Drop();
    await WaitFor(() => gateway.Connections == 2 && trader.Ready && gateway.Count("7") == 2, 10);
    gateway.Send("62", "1");
    gateway.Send("53", "1");
    await WaitFor(() => trader.Positions().Count == 0 && trader.Order(id4)?.Status == IbkrTrader.GoneStatus);
    Check(sink.States.Any(s => !s.Ready) && trader.Ready, "the trader says when it's down and comes back by itself");
    Check(trader.Positions().Count == 0 && sink.Positions.Last().Quantity == 0, "a position missing from IBKR's list after a reconnect shows as closed");
    Check(trader.Order(id4)?.Status == IbkrTrader.GoneStatus && trader.OpenOrders().Count == 0, "a working order IBKR no longer reports isn't shown as working");
    var (id5, _) = trader.Place(new IbkrOrderTicket("NXXT", true, 100, "LMT", 3.40, double.NaN, "DAY"));
    Check(id5 > id4, $"the Gateway's next ID after a reconnect (101 here) doesn't reuse one already used ({id5})");

    // A position key cancels the stock's working buys first. LVWR, 2026-11-19: Alt+1's IOC buy 393 was still filling
    // on paper when Shift+Z sent sell 394, and IBKR repriced the sell so as not to cross it, and the sell died unfilled.
    string Num(int n) => n.ToString(CultureInfo.InvariantCulture);
    void LvwrStatus(int oid, string status, int filled, int qty) =>
        gateway.Send("3", Num(oid), status, Num(filled), Num(qty - filled), filled > 0 ? "0.647" : "0", "200", "0", "0.647", "79", "", "0");
    void TapeFill(string symbol, int oid, string exec, int shares, string req = "-1") =>
        gateway.Send("11", req, Num(oid), "0", symbol, "STK", "", "0", "", "", "NYSE", "USD", symbol, symbol, exec, "20261119 15:44:41 US/Eastern", "DU000000", "NYSE", "BOT", Num(shares), "0.647", "200", "79", "0", Num(shares), "0.647", "", "", "", "", "1");
    void LvwrPosition(int shares) =>
        gateway.Send("61", "3", "DU000000", "0", "LVWR", "STK", "", "0", "", "", "NYSE", "USD", "LVWR", "LVWR", Num(shares), "0.647");

    var (buyId, _) = trader.Place(new IbkrOrderTicket("LVWR", true, 1000, "LMT", 0.6632, double.NaN, "IOC"));
    LvwrStatus(buyId, "Submitted", 400, 1000);
    TapeFill("LVWR", buyId, "0002.01", 400);
    LvwrPosition(400);
    var (sellId, _) = trader.Place(new IbkrOrderTicket("LVWR", false, 100, "LMT", 0.70, double.NaN, "DAY"));
    LvwrStatus(sellId, "Submitted", 0, 100);
    await WaitFor(() => trader.Positions().Any(p => p is { Symbol: "LVWR", Quantity: 400 }) && trader.Order(buyId)?.Filled == 400 && trader.Order(sellId)?.Status == "Submitted");
    Check(trader.CancelSide("SEAT", true, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)) == null && gateway.Count("4") == 1,
        "with nothing working on that side, nothing is cancelled");

    var clearing = Task.Run(() => trader.CancelSide("LVWR", true, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2)));
    await WaitFor(() => gateway.Count("4") == 2);
    await Task.Delay(100);
    Check(gateway.Count("4") == 2 && gateway.LastOf("4")[2] == Num(buyId), $"Shift+Z with the buy still filling cancels that buy, not the working sell ({string.Join("|", gateway.LastOf("4") ?? [])})");
    TapeFill("LVWR", buyId, "0002.02", 100);
    LvwrStatus(buyId, "Cancelled", 500, 1000);
    await Task.Delay(200);
    Check(!clearing.IsCompleted, "IBKR's cancel confirmed, with a fill just before it: it still waits for the position to count that fill");
    LvwrPosition(500);
    string said = await clearing;
    Check(said?.Contains($"cancelled working buy {buyId} (500 of 1,000 filled, Cancelled)") == true && said.Contains("; done in ") && said.Contains("position up to date"),
        $"and goes on once the position says 500 ({said})");
    Check(trader.Positions().Single(p => p.Symbol == "LVWR").Quantity == 500 && !trader.Order(sellId).IsDone, "so the sell is sized on 500, and the working sell was left alone");

    var (stuckId, _) = trader.Place(new IbkrOrderTicket("LVWR", true, 1000, "LMT", 0.6632, double.NaN, "IOC"));
    LvwrStatus(stuckId, "Submitted", 0, 1000);
    await WaitFor(() => trader.Order(stuckId)?.Status == "Submitted");
    var waited = Stopwatch.StartNew();
    string stuck = trader.CancelSide("LVWR", true, TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(300));
    Check(stuck?.Contains("IBKR hadn't confirmed after") == true && stuck.Contains("position up to date 0 ms later") && waited.ElapsedMilliseconds is >= 300 and < 550,
        $"IBKR not confirming: it goes on after its wait; with no fill since the last position, no wait for one ({stuck}; {waited.ElapsedMilliseconds} ms)");
    LvwrStatus(stuckId, "Cancelled", 0, 1000);

    var (lateId, _) = trader.Place(new IbkrOrderTicket("LVWR", true, 1000, "LMT", 0.6632, double.NaN, "IOC"));
    LvwrStatus(lateId, "Submitted", 0, 1000);
    await WaitFor(() => trader.Order(lateId)?.Status == "Submitted" && trader.Order(stuckId)?.IsDone == true);
    var lateClearing = Task.Run(() => trader.CancelSide("LVWR", true, TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(200)));
    await WaitFor(() => gateway.LastOf("4")?[2] == Num(lateId));
    TapeFill("LVWR", lateId, "0002.03", 100);
    LvwrStatus(lateId, "Cancelled", 100, 1000);
    string late = await lateClearing;
    Check(late?.Contains("done in ") == true && late.Contains("no position after the last fill within") && trader.Positions().Single(p => p.Symbol == "LVWR").Quantity == 500,
        $"no position after the last fill: it goes on after its wait, by the position it has, never more ({late})");

    // Shift+Z cancels the working sells too (your request, 2026-12-02). TWG: a resting Shift+C sell held 153 shares, and
    // Shift+Z sent nothing 8 times ("all 153 shares are already in working sell orders") while the bid fell 6.26 to 5.84.
    var (bothBuyId, _) = trader.Place(new IbkrOrderTicket("LVWR", true, 1000, "LMT", 0.6632, double.NaN, "DAY"));
    LvwrStatus(bothBuyId, "Submitted", 0, 1000);
    await WaitFor(() => trader.Order(bothBuyId)?.Status == "Submitted" && trader.Order(sellId)?.IsDone == false);
    int cancelsBefore = gateway.Count("4");
    var both = Task.Run(() => trader.CancelSides("LVWR", buys: true, sells: true, TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(200)));
    await WaitFor(() => gateway.Count("4") == cancelsBefore + 2);
    LvwrStatus(bothBuyId, "Cancelled", 0, 1000);
    LvwrStatus(sellId, "Cancelled", 0, 100);
    string bothSaid = await both;
    Check(bothSaid?.Contains($"cancelled working buy {bothBuyId} (0 of 1,000 filled, Cancelled); cancelled working sell {sellId} (0 of 100 filled, Cancelled); done in ") == true
        && !trader.OpenOrders().Any(o => o.Symbol == "LVWR"),
        $"both sides: the working buy and the resting sell are cancelled, and it waits for both ({bothSaid})");
    Check(trader.CancelSides("LVWR", buys: true, sells: true, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)) == null && gateway.Count("4") == cancelsBefore + 2,
        "with nothing working on either side, nothing more is cancelled");

    TapeFill("OLDY", 7, "0003.01", 100, req: "9002");
    await WaitFor(() => trader.Fills().Any(f => f.ExecId == "0003.01"));
    Check(trader.PositionCountsFills("OLDY"), "today's fills asked for at connect don't count as new: no wait for a position after them");
    TapeFill("OLDY", 7, "0003.02", 100);
    await WaitFor(() => trader.Fills().Any(f => f.ExecId == "0003.02"));
    Check(!trader.PositionCountsFills("OLDY"), "a fill as it happens does, until IBKR's position comes in");

    // Buy hotkeys in regular hours: an order works for a moment and is then cancelled, one at a time in a stock.
    void BuyStatus(int oid, string symbol, string status, int filled) =>
        gateway.Send("3", Num(oid), status, Num(filled), Num(1000 - filled), filled > 0 ? "4.1" : "0", "300", "0", "4.1", "79", "", "0");
    var buys = new HotkeyBuys(trader, TimeSpan.FromMilliseconds(600), TimeSpan.FromMilliseconds(300));
    var shortWork = TimeSpan.FromMilliseconds(250);
    (IbkrOrderTicket, double, string) Buy(string symbol) => (new IbkrOrderTicket(symbol, true, 1000, "LMT", 4.10, double.NaN, "DAY"), 4.00, null);
    int Cancels(int oid) => gateway.All("4").Count(f => f[2] == Num(oid));

    var first = buys.Press("TESTA", shortWork, () => Buy("TESTA"));
    BuyStatus(first.Id, "TESTA", "Submitted", 0);
    Check(first.Problem == null && first.Cleared == null && trader.Order(first.Id) is { Tif: "DAY", Symbol: "TESTA", Quantity: 1000 }, "a buy key's order goes, as DAY");
    await Task.Delay(100);
    Check(Cancels(first.Id) == 0, "it's left alone while its time runs");
    await WaitFor(() => Cancels(first.Id) == 1, 1);
    Check(Cancels(first.Id) == 1, "and cancelled when it's up");
    BuyStatus(first.Id, "TESTA", "Cancelled", 300);
    await Task.Delay(700);
    Check(Cancels(first.Id) == 1 && trader.Order(first.Id) is { IsDone: true, Filled: 300 }, "once confirmed, with 300 filled, it's not asked for again");

    var quick = buys.Press("TESTA", shortWork, () => Buy("TESTA"));
    BuyStatus(quick.Id, "TESTA", "Filled", 1000);
    await Task.Delay(600);
    Check(Cancels(quick.Id) == 0, "one that fills in time is never cancelled");

    var silent = buys.Press("TESTA", shortWork, () => Buy("TESTA"));
    BuyStatus(silent.Id, "TESTA", "Submitted", 0);
    await WaitFor(() => Cancels(silent.Id) >= 3, 3);
    Check(Cancels(silent.Id) >= 3, "while IBKR doesn't confirm a cancel, it's asked for again");
    var blockedClock = Stopwatch.StartNew();
    int placed = gateway.Count("3");
    var refusedPress = buys.Press("TESTA", shortWork, () => Buy("TESTA"));
    Check(refusedPress.Problem == $"the last buy, order {silent.Id}, isn't cancelled yet" && gateway.Count("3") == placed && blockedClock.ElapsedMilliseconds is >= 600 and < 1100,
        $"and a press then sends nothing, after its wait ({refusedPress.Problem}; {blockedClock.ElapsedMilliseconds} ms)");
    BuyStatus(silent.Id, "TESTA", "Cancelled", 0);
    await WaitFor(() => trader.Order(silent.Id).IsDone);

    var long1 = buys.Press("TESTA", TimeSpan.FromSeconds(30), () => Buy("TESTA"));
    BuyStatus(long1.Id, "TESTA", "Submitted", 0);
    await WaitFor(() => trader.Order(long1.Id).Status == "Submitted");
    var (resting, _) = trader.Place(new IbkrOrderTicket("TESTA", true, 500, "LMT", 3.00, double.NaN, "DAY"));
    BuyStatus(resting, "TESTA", "Submitted", 0);
    var elsewhere = buys.Press("TESTB", TimeSpan.FromSeconds(30), () => Buy("TESTB"));
    BuyStatus(elsewhere.Id, "TESTB", "Submitted", 0);
    await WaitFor(() => trader.Order(elsewhere.Id).Status == "Submitted" && trader.Order(resting).Status == "Submitted");
    Check(Cancels(long1.Id) == 0 && elsewhere.Cleared == null, "a buy in another stock leaves the first stock's open");
    bool decidedEarly = false;
    var second = Task.Run(() => buys.Press("TESTA", TimeSpan.FromSeconds(30), () => { decidedEarly = !trader.Order(long1.Id).IsDone; return Buy("TESTA"); }));
    await WaitFor(() => Cancels(long1.Id) == 1, 2);
    placed = gateway.Count("3");
    await Task.Delay(100);
    Check(!second.IsCompleted && gateway.Count("3") == placed, "a second press in the stock cancels the open buy and waits for IBKR to confirm");
    BuyStatus(long1.Id, "TESTA", "Cancelled", 0);
    var secondResult = await second;
    Check(secondResult.Problem == null && !decidedEarly && secondResult.Cleared?.Contains($"order {long1.Id}") == true && gateway.Count("3") == placed + 1,
        $"then goes, priced after that ({secondResult.Cleared})");
    Check(Cancels(resting) == 0 && Cancels(elsewhere.Id) == 0, "your own resting buy in the stock, and the other stock's, are left alone");

    BuyStatus(secondResult.Id, "TESTA", "Submitted", 0);
    await WaitFor(() => trader.Order(secondResult.Id).Status == "Submitted");
    var overtaken = Task.Run(() => buys.Press("TESTA", TimeSpan.FromSeconds(30), () => Buy("TESTA")));
    await WaitFor(() => Cancels(secondResult.Id) == 1, 2);
    placed = gateway.Count("3");
    buys.SellPressed();
    BuyStatus(secondResult.Id, "TESTA", "Cancelled", 0);
    var overtakenResult = await overtaken;
    Check(overtakenResult.Problem == "a sell key was pressed after it" && gateway.Count("3") == placed, "a sell key pressed while a buy waits: the buy isn't sent");
    var after = buys.Press("TESTA", TimeSpan.FromSeconds(30), () => Buy("TESTA"));
    Check(after.Problem == null, "a buy pressed after the sell key goes");
    BuyStatus(after.Id, "TESTA", "Submitted", 0);
    await WaitFor(() => trader.Order(after.Id).Status == "Submitted");

    // Five presses at once, with IBKR confirming each cancel 40 ms after it's asked: one order left open.
    using (var confirming = new CancellationTokenSource())
    {
        var confirmed = new HashSet<string>();
        var confirmer = Task.Run(async () =>
        {
            while (!confirming.IsCancellationRequested)
            {
                foreach (var f in gateway.All("4").Where(f => confirmed.Add(f[2])).ToList())
                {
                    await Task.Delay(40);
                    gateway.Send("3", f[2], "Cancelled", "0", "1000", "0", "300", "0", "0", "79", "", "0");
                }
                await Task.Delay(5);
            }
        });
        var five = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => buys.Press("TESTA", TimeSpan.FromSeconds(30), () => Buy("TESTA")))));
        await WaitFor(() => five.Count(r => r.Problem == null && trader.Order(r.Id) is { IsDone: false }) == 1);
        Check(five.All(r => r.Problem == null) && five.Count(r => !trader.Order(r.Id).IsDone) == 1 && trader.Order(after.Id).IsDone, "five presses at once leave one order open, not five");
        int lastOpen = five.Single(r => !trader.Order(r.Id).IsDone).Id;
        trader.Cancel(lastOpen);
        await WaitFor(() => trader.Order(lastOpen).IsDone);
        confirming.Cancel();
        await confirmer;
    }

    placed = gateway.Count("3");
    var early1 = buys.Press("TESTC", TimeSpan.Zero, () => Buy("TESTC"));
    var early2 = buys.Press("TESTC", TimeSpan.Zero, () => Buy("TESTC"));
    await Task.Delay(700);
    Check(early1.Problem == null && early2.Problem == null && gateway.Count("3") == placed + 2 && Cancels(early1.Id) == 0 && Cancels(early2.Id) == 0, "outside regular hours each is left working, and two presses are two orders, as before");
    var undecided = buys.Press("TESTC", TimeSpan.Zero, () => (null, double.NaN, "TESTC is halted"));
    Check(undecided.Problem == "TESTC is halted" && undecided.Id == 0 && gateway.Count("3") == placed + 2, "why an order isn't decided is why nothing goes");

    // Sell hotkeys: one IBKR refuses for its price is sent again once, just inside what it takes. The numbers are
    // NXAT's and ALGS's on 2026-11-25.
    var regular = new DateTime(2026, 11, 25, 15, 0, 0, DateTimeKind.Utc);
    var premarket = new DateTime(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);
    var sells = new HotkeySells(trader);
    var taken = new ConcurrentDictionary<int, bool>();
    sink.Told = (oid, code, text) =>
    {
        if (code == 202)
            taken[oid] = sells.OnRefused(oid, text);
    };
    string Refusal(string past, string market, string lineBreak = "<br>") =>
        $"Order Canceled - reason:We cannot accept an order at a limit price at or more aggressive than {past}. Please submit your order using{lineBreak} a limit price that is closer to the current market price of {market}.";
    void SellStatus(int oid, string status, int filled, int qty) =>
        gateway.Send("3", Num(oid), status, Num(filled), Num(qty - filled), filled > 0 ? "0.55" : "0", "400", "0", "0.55", "79", "", "0");
    void Refuse(int oid, int qty, string past, string market, string lineBreak = "<br>")
    {
        SellStatus(oid, "PreSubmitted", 0, qty);
        SellStatus(oid, "PendingCancel", 0, qty);
        SellStatus(oid, "Cancelled", 0, qty);
        gateway.Send("4", "2", Num(oid), "202", Refusal(past, market, lineBreak), "");
    }

    async Task Holding(string symbol, int shares)
    {
        gateway.Send("61", "3", "DU000000", "0", symbol, "STK", "", "0", "", "", "NASDAQ", "USD", symbol, symbol, Num(shares), "1");
        await WaitFor(() => trader.Positions().Where(p => p.Symbol == symbol).Sum(p => p.Quantity) == shares);
    }

    // The depth as the plugin gives it: the paper position and what's in working sells with the bid.
    (IbkrOrderTicket Ticket, double Quote, string Problem) DecideSell(OrderHotkey key, string symbol, double bid, double lowest, DateTime? at = null, double limitDown = double.NaN) =>
        OrderHotkeys.Decide(key, [new HotkeyQuote(symbol, bid, bid + 0.01, false,
            trader.Positions().Where(p => p.Symbol == symbol).Sum(p => p.Quantity), 0,
            trader.OpenOrders().Where(o => o.Symbol == symbol && !o.Buy).Sum(o => o.Quantity - o.Filled), limitDown)], at ?? regular, lowest: lowest);
    var came = new ConcurrentQueue<HotkeySells.Resent>();
    async Task<HotkeySells.Resent?> Came()
    {
        await WaitFor(() => !came.IsEmpty, 2);
        return came.TryDequeue(out var got) ? got : null;
    }

    // How many orders have gone out, once this one has.
    async Task<int> Gone(int oid)
    {
        await WaitFor(() => gateway.All("3").Any(f => f[1] == Num(oid)));
        return gateway.Count("3");
    }

    var z = OrderHotkey.SellAll;
    await Holding("NXAT", 4000);
    double nxatBid = 0.5574;
    var sold = sells.Press(lowest => DecideSell(z, "NXAT", nxatBid, lowest), came.Enqueue);
    await WaitFor(() => gateway.LastOf("3")[1] == Num(sold.Id));
    Check(sold.Problem == null && gateway.LastOf("3") is var firstSell && firstSell[16] == "SELL" && firstSell[17] == "4000" && firstSell[19] == "0.5435" && firstSell[21] == "IOC", "a sell key's order goes as ever");
    nxatBid = 0.5560;
    Refuse(sold.Id, 4000, "0.5549104", "0.6152");
    var again = await Came();
    await WaitFor(() => gateway.LastOf("3")[1] == Num(again?.Id ?? 0));
    var resentFields = gateway.LastOf("3");
    Check(again is { Outcome: HotkeySells.Outcome.Sent, Lowest: 0.5550, Past: 0.5549104, Quote: 0.5560 } && again.Value.Refused == sold.Id && taken[sold.Id]
        && resentFields[3] == "NXAT" && resentFields[16] == "SELL" && resentFields[17] == "4000" && resentFields[18] == "LMT" && resentFields[19] == "0.555" && resentFields[21] == "IOC",
        $"refused at or under 0.5549104 with the bid at 0.5560: sent again, 4,000 at 0.555, IOC ({string.Join(" ", resentFields[16..22])})");
    placed = await Gone(again.Value.Id);
    Refuse(again.Value.Id, 4000, "0.5551", "0.6153");
    await WaitFor(() => taken.ContainsKey(again.Value.Id));
    await Task.Delay(300);
    Check(!taken[again.Value.Id] && gateway.Count("3") == placed && came.IsEmpty, "refused again: that's shown as before, and nothing more is sent for the press");

    await Holding("ALGS", 1718);
    var high = sells.Press(lowest => DecideSell(z, "ALGS", 2.60, lowest), came.Enqueue);
    placed = await Gone(high.Id);
    Refuse(high.Id, 1718, "2.6653198", "2.9549", " <br>");
    var above = await Came();
    Check(above is { Outcome: HotkeySells.Outcome.AboveBid, Lowest: 2.67, Quote: 2.60 } && above.Value.Ticket.LimitPrice == 2.67 && taken[high.Id] && gateway.Count("3") == placed && trader.OpenOrders().All(o => o.Symbol != "ALGS"),
        "refused at or under 2.6653198 with the bid at 2.60: nothing is sent, as 2.67 can't fill");
    var algs = sells.Press(lowest => DecideSell(z, "ALGS", 2.60, lowest), came.Enqueue);
    Refuse(algs.Id, 1718, "2.57972", "2.86");
    Check(await Came() is { Outcome: HotkeySells.Outcome.Sent, Lowest: 2.58 } algsAgain && algsAgain.Ticket is { LimitPrice: 2.58, Quantity: 1718, Tif: "IOC" }, "refused at or under 2.57972 with the bid at 2.60: sent again at 2.58");
    SellStatus(trader.OpenOrders().Single(o => o.Symbol == "ALGS").Id, "Cancelled", 0, 1718);
    await WaitFor(() => trader.OpenOrders().All(o => o.Symbol != "ALGS"));

    var risen = sells.Press(lowest => DecideSell(z, "ALGS", lowest > 0 ? 2.80 : 2.60, lowest), came.Enqueue);
    Refuse(risen.Id, 1718, "2.57972", "2.86");
    Check(await Came() is { Outcome: HotkeySells.Outcome.Sent } risenAgain && risenAgain.Ticket.LimitPrice == 2.73, "with the bid up to 2.80 meanwhile, 2.5% under that is inside it, so that's the price");
    SellStatus(trader.OpenOrders().Single(o => o.Symbol == "ALGS").Id, "Cancelled", 0, 1718);
    await WaitFor(() => trader.OpenOrders().All(o => o.Symbol != "ALGS"));
    var banded = sells.Press(lowest => DecideSell(z, "ALGS", 2.60, lowest, limitDown: lowest > 0 ? 2.59 : double.NaN), came.Enqueue);
    Refuse(banded.Id, 1718, "2.57972", "2.86");
    Check(await Came() is { Outcome: HotkeySells.Outcome.Sent } bandedAgain && bandedAgain.Ticket.LimitPrice == 2.59, "nor does it go below Limit Down");
    SellStatus(trader.OpenOrders().Single(o => o.Symbol == "ALGS").Id, "Cancelled", 0, 1718);
    await WaitFor(() => trader.OpenOrders().All(o => o.Symbol != "ALGS"));
    var early = sells.Press(lowest => DecideSell(z, "ALGS", 2.60, lowest, premarket), came.Enqueue);
    Refuse(early.Id, 1718, "2.57972", "2.86");
    Check(await Came() is { Outcome: HotkeySells.Outcome.Sent } earlyAgain && earlyAgain.Ticket is { LimitPrice: 2.58, Tif: "DAY" }, "before 9:30 it's DAY, as the key is");
    SellStatus(trader.OpenOrders().Single(o => o.Symbol == "ALGS").Id, "Cancelled", 0, 1718);
    await WaitFor(() => trader.OpenOrders().All(o => o.Symbol != "ALGS"));

    // What isn't sent again.
    var plain = sells.Press(lowest => DecideSell(z, "ALGS", 2.60, lowest), came.Enqueue);
    SellStatus(plain.Id, "Cancelled", 0, 1718);
    gateway.Send("4", "2", Num(plain.Id), "202", "Order Canceled - reason:", "");
    gateway.Send("4", "2", Num(plain.Id), "202", Refusal("2.57972", "2.86"), "");
    await WaitFor(() => trader.Order(plain.Id) is { IsDone: true });
    var partly = sells.Press(lowest => DecideSell(z, "ALGS", 2.60, lowest), came.Enqueue);
    SellStatus(partly.Id, "Cancelled", 300, 1718);
    gateway.Send("4", "2", Num(partly.Id), "202", Refusal("2.57972", "2.86"), "");
    await WaitFor(() => trader.Order(partly.Id) is { IsDone: true });
    var other = sells.Press(lowest => DecideSell(z, "ALGS", 2.60, lowest), came.Enqueue);
    SellStatus(other.Id, "Cancelled", 0, 1718);
    gateway.Send("4", "2", Num(other.Id), "202", "Order Canceled - reason:Your account has been restricted.", "");
    await WaitFor(() => trader.Order(other.Id) is { IsDone: true });
    var (fromEntry, _) = trader.Place(new IbkrOrderTicket("ALGS", false, 100, "LMT", 2.50, double.NaN, "DAY"));
    Refuse(fromEntry, 100, "2.57972", "2.86");
    await WaitFor(() => taken.ContainsKey(fromEntry));
    placed = await Gone(fromEntry);
    await Task.Delay(200);
    Check(!taken[plain.Id] && !taken[partly.Id] && !taken[other.Id] && !taken[fromEntry] && came.IsEmpty && gateway.Count("3") == placed,
        "a plain cancel, a part filled order, another reason, and an order that wasn't a sell key's: nothing is sent for any of them");

    var small = sells.Press(lowest => DecideSell(z, "ALGS", 2.60, lowest), came.Enqueue);
    SellStatus(small.Id, "Filled", 1718, 1718);
    await Holding("ALGS", 0);
    gateway.Send("4", "2", Num(small.Id), "202", Refusal("2.57972", "2.86"), "");
    await WaitFor(() => taken.ContainsKey(small.Id));
    Check(!taken[small.Id] && came.IsEmpty, "nor for one that filled");

    await Holding("ALGS", 1718);
    var beaten = sells.Press(lowest => DecideSell(z, "ALGS", 2.60, lowest), came.Enqueue);
    SellStatus(beaten.Id, "Cancelled", 0, 1718);
    await WaitFor(() => trader.Order(beaten.Id).IsDone);
    var quicker = sells.Press(lowest => DecideSell(z, "ALGS", 2.60, lowest), came.Enqueue);
    placed = await Gone(quicker.Id);
    gateway.Send("4", "2", Num(beaten.Id), "202", Refusal("2.57972", "2.86"), "");
    Check(quicker.Problem == null && await Came() is { Outcome: HotkeySells.Outcome.NothingLeft } && gateway.Count("3") == placed, "another press has all the shares by then: nothing is sent, so they can't be sold twice");
    SellStatus(quicker.Id, "Filled", 1718, 1718);
    await Holding("ALGS", 0);
    await Holding("ALGS", 1718);

    // NXAT is held too, with nothing working in it.
    Check(trader.Order(again.Value.Id).IsDone && trader.Positions().Any(p => p is { Symbol: "NXAT", Quantity: 4000 }), "another stock is held, free to sell");
    var moved = sells.Press(lowest => DecideSell(z, "ALGS", 2.60, lowest), came.Enqueue);
    Refuse(moved.Id, 1718, "0.5", "0.6");
    await WaitFor(() => taken.ContainsKey(moved.Id));
    await WaitFor(() => trader.Order(moved.Id) is { IsDone: true });
    Check(!taken[moved.Id], "a refusal for a price under the order's own isn't about its price");
    var switched = sells.Press(lowest => lowest > 0 ? DecideSell(z, "NXAT", 2.60, lowest) : DecideSell(z, "ALGS", 2.60, lowest), came.Enqueue);
    placed = await Gone(switched.Id);
    Refuse(switched.Id, 1718, "2.57972", "2.86");
    Check(await Came() is { Outcome: HotkeySells.Outcome.NotSent, Symbol: "ALGS" } toOther && toOther.Problem == "it's not for ALGS any more" && gateway.Count("3") == placed, "the depth on another stock by then, one that's held too: nothing is sent");
    var halted = sells.Press(lowest => lowest > 0 ? (null, 2.60, "ALGS is halted") : DecideSell(z, "ALGS", 2.60, lowest), came.Enqueue);
    Refuse(halted.Id, 1718, "2.57972", "2.86");
    Check(await Came() is { Outcome: HotkeySells.Outcome.NotSent, Problem: "ALGS is halted" }, "and why it can't be decided is why it isn't sent");
    var thrown = sells.Press(lowest => lowest > 0 ? throw new InvalidOperationException("the depth closed") : DecideSell(z, "ALGS", 2.60, lowest), came.Enqueue);
    Refuse(thrown.Id, 1718, "2.57972", "2.86");
    Check(await Came() is { Outcome: HotkeySells.Outcome.NotSent } threw && threw.Problem.Contains("the depth closed"), "a failure deciding it is said, not thrown");

    // Its shares and its size.
    var order = sells.Press(lowest => DecideSell(z, "ALGS", 2.60, lowest), came.Enqueue);
    SellStatus(order.Id, "PendingCancel", 0, 1718);
    gateway.Send("4", "2", Num(order.Id), "202", Refusal("2.57972", "2.86"), "");
    await Task.Delay(150);
    Check(came.IsEmpty && trader.OpenOrders().Count(o => o.Symbol == "ALGS") == 1, "with the refused order not done yet, it waits");
    SellStatus(order.Id, "Cancelled", 0, 1718);
    Check(await Came() is { Outcome: HotkeySells.Outcome.Sent, Id: > 0 } late1 && late1.Ticket.Quantity == 1718, "and goes once it is");
    SellStatus(trader.OpenOrders().Single(o => o.Symbol == "ALGS").Id, "Cancelled", 0, 1718);
    await WaitFor(() => trader.OpenOrders().All(o => o.Symbol != "ALGS"));
    var never = sells.Press(lowest => DecideSell(z, "ALGS", 2.60, lowest), came.Enqueue);
    placed = await Gone(never.Id);
    gateway.Send("4", "2", Num(never.Id), "202", Refusal("2.57972", "2.86"), "");
    Check(await Came() is { Outcome: HotkeySells.Outcome.NotSent } notDone && notDone.Problem == $"order {never.Id} isn't done yet" && gateway.Count("3") == placed, "never done: nothing is sent");
    SellStatus(never.Id, "Cancelled", 0, 1718);
    await WaitFor(() => trader.OpenOrders().All(o => o.Symbol != "ALGS"));

    var grown = sells.Press(lowest => DecideSell(z, "ALGS", 2.60, lowest), came.Enqueue);
    SellStatus(grown.Id, "Cancelled", 0, 1718);
    await Holding("ALGS", 5000);
    gateway.Send("4", "2", Num(grown.Id), "202", Refusal("2.57972", "2.86"), "");
    Check(await Came() is { Outcome: HotkeySells.Outcome.Sent } capped && capped.Ticket.Quantity == 1718, "shares bought since the press aren't sold with it");
    SellStatus(trader.OpenOrders().Single(o => o.Symbol == "ALGS").Id, "Cancelled", 0, 1718);
    await WaitFor(() => trader.OpenOrders().All(o => o.Symbol != "ALGS"));
    await Holding("ALGS", 1718);
    var halfSell = sells.Press(lowest => DecideSell(OrderHotkey.SellHalf, "ALGS", 2.60, lowest), came.Enqueue);
    Refuse(halfSell.Id, 859, "2.57972", "2.86");
    Check(halfSell.Ticket.Quantity == 859 && await Came() is { Outcome: HotkeySells.Outcome.Sent } halfAgain && halfAgain.Ticket.Quantity == 859, "Shift+X's half is half again");
    SellStatus(trader.OpenOrders().Single(o => o.Symbol == "ALGS").Id, "Cancelled", 0, 859);
    await WaitFor(() => trader.OpenOrders().All(o => o.Symbol != "ALGS"));

    var quickSells = new HotkeySells(trader, TimeSpan.FromMilliseconds(150));
    sink.Told = (oid, code, text) => taken[oid] = quickSells.OnRefused(oid, text);
    var stale = quickSells.Press(lowest => DecideSell(z, "ALGS", 2.60, lowest), came.Enqueue);
    placed = await Gone(stale.Id);
    await Task.Delay(250);
    Refuse(stale.Id, 1718, "2.57972", "2.86");
    await WaitFor(() => taken.ContainsKey(stale.Id));
    await Task.Delay(100);
    Check(!taken[stale.Id] && came.IsEmpty && gateway.Count("3") == placed, "a refusal that comes too long after the press: nothing is sent");

    // Presses at once, every one refused: never more shares working than are held.
    sink.Told = (oid, code, text) =>
    {
        if (code == 202)
            taken[oid] = sells.OnRefused(oid, text);
    };
    double most = 0;
    using (var refusing = new CancellationTokenSource())
    {
        var seenSells = new HashSet<string>(gateway.All("3").Select(f => f[1]));
        var refuser = Task.Run(async () =>
        {
            while (!refusing.IsCancellationRequested)
            {
                most = Math.Max(most, trader.OpenOrders().Where(o => o.Symbol == "ALGS").Sum(o => o.Quantity - o.Filled));
                foreach (var f in gateway.All("3").Where(f => seenSells.Add(f[1])).ToList())
                {
                    if (f[19] != "2.58")
                        Refuse(int.Parse(f[1]), int.Parse(f[17]), "2.57972", "2.86");
                }

                await Task.Delay(2);
            }
        });
        var presses = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            await Task.Delay(i * 15);
            return sells.Press(lowest => DecideSell(z, "ALGS", 2.60, lowest), came.Enqueue);
        })));
        await Task.Delay(800);
        refusing.Cancel();
        await refuser;
        int wentAgain = came.Count(c => c.Outcome == HotkeySells.Outcome.Sent);
        Check(most == 1718 && wentAgain == 1 && trader.OpenOrders().Where(o => o.Symbol == "ALGS").Sum(o => o.Quantity) == 1718,
            $"eight quick presses with refusals coming between them: one order left working, for the 1,718 held and no more (most at once {most:#,0}, sent again {wentAgain}, {presses.Count(p => p.Problem == null)} went)");
    }

    sink.Told = null;
    await trader.StopAsync();

    // A live account: nothing but startApi, and every order refused.
    using var live = new FakeTradingGateway { Accounts = "U1234567" };
    var liveTrader = new IbkrTrader("127.0.0.1", live.Port, 79);
    liveTrader.Start();
    await WaitFor(() => live.Received.Count >= 1);
    await Task.Delay(500);
    var liveOrder = liveTrader.Place(new IbkrOrderTicket("NXXT", true, 100, "LMT", 3.45, double.NaN, "DAY"));
    Check(!liveTrader.Ready && liveOrder.Error != null, $"logged in to a live account it isn't ready and refuses orders ({liveOrder.Error})");
    Check(live.Received.All(r => r[0] == "71"), $"and sends nothing but startApi ({string.Join(",", live.Received.Select(r => r[0]))})");
    await liveTrader.StopAsync();
}

// Computed LULD bands, by the plan's rules, on a made-up session in Eastern time, then IBKR's halt flag and
// odd-lot marker through the stand-in for Gateway.
async Task RunLuld()
{
    var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
    long Et(int h, int m, double s, int day = 11) =>
        TimeZoneInfo.ConvertTimeToUtc(new DateTime(2026, 11, day, h, m, 0, DateTimeKind.Unspecified), eastern).Ticks + (long)(s * TimeSpan.TicksPerSecond);
    // A rough band shows ~, an unconfirmed one ? (in the depth both read ~).
    string Show(LuldBand b, long t, double prevClose, bool tier1 = false) =>
        b.TryGetBands(t, prevClose, tier1, out var x) ? $"{x.Lower}/{x.Upper} ref {x.Reference:0.####}{(x.Exact ? "" : x.Unconfirmed ? " ?" : " ~")}" : "none";

    // The listing market's opening cross, a round lot on the tape as well.
    void Open(LuldBand b, double price, long t)
    {
        b.OnOpeningPrint(price, t);
        b.OnTrade(price, t, true);
    }

    var luld = new LuldBand();
    luld.OnTrade(9.80, Et(9, 0, 0), true);
    luld.OnOpeningPrint(9.80, Et(9, 0, 0));
    Check(Show(luld, Et(9, 10, 0), 9.50) == "none", "no band in premarket, and premarket prints don't count");

    Open(luld, 10.00, Et(9, 30, 5));
    Check(Show(luld, Et(9, 30, 6), 9.50) == "9/11 ref 10", $"the opening cross sets the reference: Tier 2 over $3 is 10% ({Show(luld, Et(9, 30, 6), 9.50)})");
    Check(Show(luld, Et(9, 30, 6), 9.50, tier1: true) == "9.5/10.5 ref 10", "Tier 1 over $3 is 5%");

    for (int i = 0; i < 10; i++)
        luld.OnTrade(10.05, Et(9, 30, 10 + i), true);
    Check(Show(luld, Et(9, 31, 0), 9.50) == "9/11 ref 10", "a mean under 1% away leaves the reference alone");

    for (int i = 0; i < 20; i++)
        luld.OnTrade(10.40, Et(9, 30, 40 + i), false);
    Check(Show(luld, Et(9, 31, 0), 9.50) == "9/11 ref 10", "odd lots don't move it");

    // The mean of the 11 round lots so far is 10.0455. At 10.40 a print, the second takes it to exactly 10.10,
    // 1% away, and the plan moves the reference to that mean at once, not to the last price.
    for (int i = 0; i < 20; i++)
        luld.OnTrade(10.40, Et(9, 31, 0 + i), true);
    string moved = Show(luld, Et(9, 31, 20), 9.50);
    Check(moved == "9.09/11.11 ref 10.1", $"a mean at least 1% away, after 30 s, becomes the reference at once ({moved})");

    for (int i = 0; i < 20; i++)
        luld.OnTrade(11.50, Et(9, 31, 21 + i * 0.1), true);
    Check(Show(luld, Et(9, 31, 25), 9.50) == moved, "each reference stands at least 30 s");
    Check(Show(luld, Et(9, 31, 51), 9.50) != moved, "and moves once the 30 s are up");

    luld.OnTrade(11.00, Et(9, 45, 0), true);
    string later = Show(luld, Et(9, 45, 0), 9.50);
    Check(later == "9.9/12.1 ref 11", $"trades over five minutes old drop out of the mean ({later})");

    luld.OnHalt(true);
    Check(Show(luld, Et(9, 46, 0), 9.50) == "none", "no band during a pause");
    luld.OnHalt(false);
    Check(Show(luld, Et(9, 51, 0), 9.50) == "none", "nor after it until the reopening print");
    luld.OnTrade(13.20, Et(9, 51, 2), true);
    Check(Show(luld, Et(9, 51, 3), 9.50) == "11.88/14.52 ref 13.2", "the reopening print is the new reference");

    // IBKR stopped streaming mid-pause, so the reopening may come and go unseen.
    var unwatched = new LuldBand();
    unwatched.OnTrade(4.00, Et(10, 0, 0), true);
    unwatched.OnHalt(true);
    unwatched.ForgetHalt();
    Check(Show(unwatched, Et(10, 9, 0), 4.00) == "none", "a forgotten halt leaves no band");
    unwatched.OnTrade(5.00, Et(10, 9, 1), true);
    Check(Show(unwatched, Et(10, 9, 2), 4.00) == "4.5/5.5 ref 5 ~", "the next print starts it again, marked rough");
    unwatched.ForgetHalt();
    Check(Show(unwatched, Et(10, 9, 3), 4.00) == "4.5/5.5 ref 5 ~", "forgetting with no halt on changes nothing");

    // NXXT 2026-11-11: the auction's prints came about 0.2 s before the halt flag cleared, then a
    // 3.1812 print off the auction became the reference instead of the auction's 3.45.
    var early = new LuldBand();
    early.OnTrade(3.00, Et(13, 0, 0), true);
    early.OnHalt(true);
    early.OnTrade(3.40, Et(13, 10, 0), true);
    Check(Show(early, Et(13, 10, 0), 0.1865) == "none", "an ordinary print during a pause starts nothing");
    early.OnTrade(3.45, Et(13, 10, 40.18), false, reopening: true);
    early.OnTrade(3.45, Et(13, 10, 40.18), true, reopening: true);
    early.OnTrade(3.1812, Et(13, 10, 40.30), true);
    string reopened = Show(early, Et(13, 10, 40.30), 0.1865);
    Check(reopened == "3.3/3.6 ref 3.45", $"a reopening print (condition 5) restarts the band before the halt flag clears, exact ({reopened})");
    early.OnHalt(false);
    early.OnTrade(3.50, Et(13, 10, 41), true);
    Check(Show(early, Et(13, 10, 41), 0.1865) == "3.3/3.6 ref 3.45", "and the flag clearing after it doesn't restart it again");
    early.OnHalt(true);
    Check(Show(early, Et(13, 11, 0), 0.1865) == "none", "the next pause still stops it");
    early.OnHalt(false);
    early.OnTrade(3.60, Et(13, 16, 0), true);
    Check(Show(early, Et(13, 16, 0), 0.1865) == "3.45/3.75 ref 3.6", "and a reopening that follows the flag still works without condition 5");

    Check(LuldBand.Label(true, true) == "Limit Up" && LuldBand.Label(false, true) == "Limit Down"
          && LuldBand.Label(true, false) == "Limit Up ~" && LuldBand.Label(false, false) == "Limit Down ~", "the rows read Limit Up and Limit Down, with ~ when rough");
    Check(LuldBand.IsLabel("Limit Down ~") && !LuldBand.IsLabel("LULD") && !LuldBand.IsLabel("ARCA"), "and only those count as band rows");

    // No rows past the bands: bids under Limit Down, asks over Limit Up.
    var bidBook = new List<IbkrDepthRow> { new(5.02, 300, "NSDQ"), new(5.00, 500, "ARCA"), new(4.95, 200, "NSDQ"), new(4.94, 100, "EDGX"), new(4.90, 1000, "NSDQ") };
    var askBook = new List<IbkrDepthRow> { new(5.05, 300, "NSDQ"), new(5.50, 400, "ARCA"), new(5.51, 100, "NSDQ"), new(5.60, 900, "NSDQ") };
    var inBand = new List<IbkrDepthRow>();
    string Prices(List<IbkrDepthRow> rows) => string.Join(" ", rows.Select(r => r.Price));
    var exactBand = new LuldBand.Bands(4.95, 5.50, 5.225, true);
    LuldBand.Within(bidBook, exactBand, true, inBand);
    Check(Prices(inBand) == "5.02 5 4.95", $"bids under Limit Down go, the one at it stays ({Prices(inBand)})");
    LuldBand.Within(askBook, exactBand, false, inBand);
    Check(Prices(inBand) == "5.05 5.5", $"asks over Limit Up go, the one at it stays ({Prices(inBand)})");
    var roughBand = exactBand with { Exact = false };
    LuldBand.Within(bidBook, roughBand, true, inBand);
    Check(Prices(inBand) == "5.02 5 4.95 4.94", $"a rough band keeps rows within 1% past it, as the real one may allow them ({Prices(inBand)})");
    LuldBand.Within(askBook, roughBand, false, inBand);
    Check(Prices(inBand) == "5.05 5.5 5.51", $"on both sides ({Prices(inBand)})");
    LuldBand.Within(bidBook, exactBand with { Lower = double.NaN }, true, inBand);
    Check(inBand.Count == bidBook.Count, "with no lower band, the bids all stay");
    Check(PrintFilter.IsReopening("@5 X"u8) && PrintFilter.IsReopening("@5 x"u8) && !PrintFilter.IsReopening("@  o"u8) && !PrintFilter.IsReopening("F I"u8), "condition 5 marks a reopening print");

    var low = new LuldBand();
    Open(low, 2.50, Et(9, 30, 1));
    Check(Show(low, Et(10, 0, 0), 2.10) == "2/3 ref 2.5", "prev close from $0.75 to $3 is 20%");
    Check(Show(low, Et(15, 36, 0), 2.10) == "1.5/3.5 ref 2.5", "doubled in the last 25 minutes for Tier 2 under $3");
    Check(Show(low, Et(16, 0, 0), 2.10) == "none", "no band from 16:00");

    var big = new LuldBand();
    big.OnTrade(20.00, Et(15, 30, 0), true);
    Check(Show(big, Et(15, 36, 0), 19.00) == "18/22 ref 20 ~", $"Tier 2 over $3 isn't doubled at the close ({Show(big, Et(15, 36, 0), 19.00)})");
    Check(Show(big, Et(15, 36, 0), 19.00, tier1: true) == "18/22 ref 20 ~", "Tier 1 is, 5% to 10%");
    Check(!big.TryGetBands(Et(15, 36, 0), 19.00, false, out var bigBand) || !bigBand.Exact, "a symbol first seen mid-session is marked as rough");

    var penny = new LuldBand();
    Open(penny, 0.50, Et(9, 30, 1));
    Check(Show(penny, Et(10, 0, 0), 0.48) == "0.35/0.65 ref 0.5", "under $0.75, the lesser of $0.15 or 75%: $0.15 here");
    var subpenny = new LuldBand();
    Open(subpenny, 0.10, Et(9, 30, 1));
    Check(Show(subpenny, Et(10, 0, 0), 0.09) == "0.03/0.18 ref 0.1", "and 75% here, rounded to the penny");
    Check(Show(subpenny, Et(15, 40, 0), 0.09) == "none/0.25 ref 0.1".Replace("none", "NaN"), "a lower band at or under zero isn't there");

    Open(luld, 12.00, Et(9, 30, 3, day: 12));
    Check(Show(luld, Et(9, 30, 4, day: 12), 13.0) == "10.8/13.2 ref 12", "a new day starts over");

    // WFF 2026-12-07 (prev close 0.7151, so +/-$0.15): an ARCA print at 1.70 came at 9:30:00.26, and Nasdaq's opening
    // cross at 1.60 reached tastytrade's tape 3.5 s late. The SIPs' bands were 1.45/1.75 from the cross; taking the first
    // print as the opening price showed 1.55/1.85 for 30 s, with every bid under 1.55 hidden.
    var wff = new LuldBand();
    wff.OnTrade(1.70, Et(9, 30, 0.26), true);
    Check(Show(wff, Et(9, 30, 1), 0.7151) == "1.55/1.85 ref 1.7 ?", $"the first print stands in for the opening price, unconfirmed ({Show(wff, Et(9, 30, 1), 0.7151)})");
    Check(wff.TryGetBands(Et(9, 30, 1), 0.7151, false, out var standIn) && !standIn.Exact && standIn.Unconfirmed, "and so not exact: rough for the sell keys");
    var wffBids = new List<IbkrDepthRow> { new(1.58, 500, "NSDQ"), new(1.55, 300, "ARCA"), new(1.50, 1000, "NSDQ"), new(1.46, 200, "EDGX") };
    LuldBand.Within(wffBids, standIn, true, inBand);
    Check(inBand.Count == wffBids.Count, $"an unconfirmed band hides no rows: the bids under its 1.55 stay ({Prices(inBand)})");
    Check(ResSide.FromBand(wff, 1.80, Et(9, 30, 1)) == ResSide.Unknown, "nor says which way a halt went");
    for (int i = 0; i < 5; i++)
        wff.OnTrade(1.60, Et(9, 30, 1 + (i * 0.5)), true);
    Open(wff, 1.60, Et(9, 30, 3.5));
    Check(Show(wff, Et(9, 30, 4), 0.7151) == "1.45/1.75 ref 1.6", $"the opening cross replaces it, exact, when it comes ({Show(wff, Et(9, 30, 4), 0.7151)})");
    Check(Show(wff, Et(9, 30, 31), 0.7151) == "1.45/1.75 ref 1.6", $"keeping the prints since 9:30 in the mean, 0.9% away at 9:30:30, so it stands ({Show(wff, Et(9, 30, 31), 0.7151)})");
    Check(ResSide.FromBand(wff, 1.80, Et(9, 30, 31)) == ResSide.Up, "and now says which way a halt went");
    wff.OnOpeningPrint(1.65, Et(9, 30, 40));
    Check(Show(wff, Et(9, 30, 41), 0.7151) == "1.45/1.75 ref 1.6", "a second opening print changes nothing");

    // With no cross on the tape (a listing elsewhere, or a code that doesn't read @O X), the stand-in stays
    // unconfirmed until the mean moves it; the SIPs' reference is then within about 1% of the mean too.
    var noCross = new LuldBand();
    noCross.OnTrade(1.70, Et(9, 30, 0.26), true);
    for (int i = 0; i < 5; i++)
        noCross.OnTrade(1.60, Et(9, 30, 1 + (i * 0.5)), true);
    Check(Show(noCross, Et(9, 30, 30), 0.7151) == "1.55/1.85 ref 1.7 ?", "a stand-in with no cross stays unconfirmed for its 30 s");
    string fromMean = Show(noCross, Et(9, 30, 31), 0.7151);
    Check(fromMean == "1.47/1.77 ref 1.6167 ~", $"then moves to the mean and is rough ({fromMean})");
    noCross.OnOpeningPrint(1.60, Et(9, 30, 40));
    Check(Show(noCross, Et(9, 30, 41), 0.7151) == fromMean, "and a cross after that changes nothing, as the SIPs' reference has followed the mean");

    var late = new LuldBand();
    late.OnTrade(2.00, Et(9, 30, 1), true);
    late.OnOpeningPrint(1.90, Et(9, 35, 1));
    Check(Show(late, Et(9, 35, 2), 2.00) == "1.6/2.4 ref 2 ?", "an opening print five minutes in doesn't count");
    var picked = new LuldBand();
    picked.OnTrade(2.00, Et(9, 31, 1), true);
    Check(Show(picked, Et(9, 31, 2), 2.00) == "1.6/2.4 ref 2 ~", "a first print a minute in is a symbol picked up mid-session: rough, not unconfirmed");

    Check(PrintFilter.IsOpening("@O X"u8) && PrintFilter.IsOpening("@O x"u8) && !PrintFilter.IsOpening("@  o"u8) && !PrintFilter.IsOpening("@5 X"u8)
          && !PrintFilter.IsOpening("@F  "u8) && !PrintFilter.IsOpening(""u8), "condition O, second of tastytrade's four, marks the opening cross");
    Check(!PrintFilter.IsTastytradeOffMarket("@O X"u8) && !PrintFilter.IsTastytradeOddLot("@O X"u8), "and it's an ordinary round lot on the tape");

    // Which side the Res row goes on (2026-11-17): the asks for a halt up, the bids for a halt down.
    var run = new LuldBand();
    run.OnTrade(4.00, Et(10, 0, 0), true);
    run.OnTrade(4.40, Et(10, 0, 10), true);
    Check(ResSide.FromBand(run, 4.40, Et(10, 0, 11)) == ResSide.Up, "a halt with the last trade above the band's reference went up");
    Check(ResSide.FromBand(run, 3.60, Et(10, 0, 11)) == ResSide.Down, "and below it, down");
    Check(ResSide.FromBand(run, 4.00, Et(10, 0, 11)) == ResSide.Unknown && ResSide.FromBand(run, double.NaN, Et(10, 0, 11)) == ResSide.Unknown,
        "at the reference, or with no last trade, it can't say");
    Check(ResSide.FromBand(run, 4.40, Et(10, 5, 11)) == ResSide.Unknown, "nor with no round lot in the last five minutes, when the reference may be from earlier");
    Check(ResSide.FromBand(run, 4.40, Et(9, 0, 0, day: 13)) == ResSide.Unknown, "nor outside 9:30-16:00, where there's no band");
    run.OnTrade(4.40, Et(10, 6, 0), true);
    run.OnHalt(true);
    Check(ResSide.FromBand(run, 4.40, Et(10, 6, 1)) == ResSide.Unknown, "the halt stops the band, so it's asked as the halt begins");
    Check(ResSide.FromAuction(2.25, 3.55) == ResSide.Down, "a halt the band didn't see goes the way its auction points: NXXT paused limit-down at 3.55, indicative 2.25");
    Check(ResSide.FromAuction(4.80, 4.40) == ResSide.Up, "an auction above the last trade points up");
    Check(ResSide.FromAuction(2.24000001, 2.24) == ResSide.Unknown && ResSide.FromAuction(2.25, double.NaN) == ResSide.Unknown,
        "an auction at the last trade, or no last trade, points neither way");
    Check(ResSide.OnAsks(ResSide.Up) && !ResSide.OnBids(ResSide.Up), "halt up: among the asks only");
    Check(ResSide.OnBids(ResSide.Down) && !ResSide.OnAsks(ResSide.Down), "halt down: among the bids only");
    Check(ResSide.OnBids(ResSide.Unknown) && ResSide.OnAsks(ResSide.Unknown), "which way not known: both sides, as before");

    Check(PrintFilter.IsOddLot("F I"u8) && PrintFilter.IsOddLot("I"u8) && !PrintFilter.IsOddLot("F"u8) && !PrintFilter.IsOddLot(""u8), "IBKR's condition I marks an odd lot");

    using var gateway = new FakeGateway();
    var sink = new IbkrTestSink();
    var client = new IbkrClient(new IbkrConfig(true, "127.0.0.1", gateway.Port, 1, false));
    client.SetSink(sink);
    client.Start();
    var timer = Stopwatch.StartNew();
    while (client.State != IbkrState.Live && timer.Elapsed < TimeSpan.FromSeconds(10))
        await Task.Delay(20);
    client.SetQuote("HALT", true);
    client.SetTape("ODD", true);
    while (timer.Elapsed < TimeSpan.FromSeconds(10) && (gateway.TapeRequestId == 0 || !gateway.MarketDataRequests.Any(r => r.Symbol == "HALT")))
        await Task.Delay(20);
    gateway.SendHalted("HALT", 2);
    gateway.SendPrint("F I");
    gateway.SendPrint("F");
    gateway.SendPrint("5");
    gateway.SendPrint("", mask: 1);
    gateway.SendPrint("", mask: 3);
    gateway.SendPrint("", mask: 2);
    gateway.SendAuction("HALT", 35, 2.24000001);
    gateway.SendAuction("HALT", 34, 121932);
    gateway.SendAuction("HALT", 36, -657);
    await Task.Delay(300);
    var smartQuote = gateway.MarketDataRequests.First(r => r.Symbol == "HALT" && r.Exchange == "SMART");
    Check(gateway.GenericTicks.GetValueOrDefault(smartQuote.Id) == "225", "the SMART quote asks for the auction numbers (generic tick 225)");
    Check(sink.Auctions.Contains(("HALT", 35, 2.24000001)) && sink.Auctions.Contains(("HALT", 34, 121932)) && sink.Auctions.Contains(("HALT", 36, -657)),
        $"the auction's price, paired shares and imbalance reach the bridge ({string.Join(", ", sink.Auctions)})");
    Check(sink.Halts.Contains(("HALT", 2)), "IBKR's Halted tick reaches the bridge, 2 for a volatility pause");
    Check(gateway.TapeRequestType == "Last", $"the tape asks for tick-by-tick Last, not AllLast ({gateway.TapeRequestType})");
    Check(sink.OddLots.GetValueOrDefault("ODD") == 1 && sink.Prints.GetValueOrDefault("ODD")?.Count == 4,
        $"odd lots and an Unreported-only print still reach the tape: 4 of the 6 sent ({sink.Prints.GetValueOrDefault("ODD")?.Count})");
    Check(client.TapeShares("ODD").PastLimit == 200, $"the 2 past-limit prints stay off it and are counted, Unreported or not ({client.TapeShares("ODD").PastLimit})");
    Check(sink.Reopenings.GetValueOrDefault("ODD") == 1, "IBKR's condition 5 reaches the bridge marked as a reopening print");

    // A DOM moved off a paused symbol: its quote is cancelled, and a new one won't say the pause ended.
    client.SetQuote("HALT", false);
    while (timer.Elapsed < TimeSpan.FromSeconds(10) && !gateway.MarketDataCancels.Contains(smartQuote.Id))
        await Task.Delay(20);
    gateway.SendPrint("F");
    await Task.Delay(300);
    Check(sink.QuoteStops.Contains("HALT"), "a cancelled quote tells the bridge its halt isn't watched any more");
    client.SetTape("ODD", false);
    await Task.Delay(300);
    Check(!sink.QuoteStops.Contains("ODD"), "a cancelled tape doesn't");
    await client.StopAsync();

    // The Res row's countdown: seconds to the next 5-minute mark from a pause seen to start.
    long Sec(double s) => (long)(s * Stopwatch.Frequency);
    Check(PauseClock.Left(0) == 300 && PauseClock.Left(0.4) == 300 && PauseClock.Left(1) == 299, "a pause starts at 300 seconds");
    Check(PauseClock.Left(299.2) == 1 && PauseClock.Left(300) == 300 && PauseClock.Left(301) == 299, "it counts to 1, then an extension starts again at 300");
    Check(PauseClock.Left(-2) == 300, "a stamp a moment before the start reads as the start");
    Check(PauseClock.RowSize(300, 999_999) == 300_000 && PauseClock.RowSize(1, 999_999) == 1_000, "the Res row reads the seconds times 1000, 300,000 down to 1,000");
    Check(PauseClock.RowSize(null, 999_999) == 999_999, "and the fixed size when the reopening time isn't known");
    var pauses = new PauseClock();
    long t0 = Sec(1_000_000);
    pauses.OnHalted("SEEN", 0, 2, t0);
    Check(pauses.SecondsLeft("SEEN", t0 + Sec(60.5)) == 240, "a pause seen to start counts down from its start");
    pauses.OnHalted("SEEN", -1, 2, t0 + Sec(70));
    Check(pauses.SecondsLeft("SEEN", t0 + Sec(70)) == 230, "a reconnect that meets the pause as new keeps its start");
    pauses.OnHalted("SEEN", 2, 0, t0 + Sec(300.1));
    Check(pauses.SecondsLeft("SEEN", t0 + Sec(301)) == null, "trading again ends it");
    pauses.OnHalted("OPENED", -1, 2, t0);
    Check(pauses.SecondsLeft("OPENED", t0 + Sec(10)) == null, "a pause already on when the symbol was opened has no known start");
    pauses.OnHalted("NEWS", 0, 1, t0);
    Check(pauses.SecondsLeft("NEWS", t0 + Sec(10)) == null, "a halt has no set reopening time");
    pauses.OnHalted("MISSED", 0, 2, t0);
    pauses.OnHalted("MISSED", -1, 2, t0 + Sec(7200));
    Check(pauses.SecondsLeft("MISSED", t0 + Sec(7200)) == null, "a start over an hour old, met again with nothing between, is from a reopening the plugin missed");
    pauses.OnHalted("SWITCHED", 0, 2, t0);
    pauses.Forget("SWITCHED");
    pauses.OnHalted("SWITCHED", -1, 2, t0 + Sec(900));
    Check(pauses.SecondsLeft("SWITCHED", t0 + Sec(900)) == null, "a cancelled stream forgets the start: the pause met later may be another one");

    // Opened mid-pause: estimated from the last trade, the pause taken to begin a second after it.
    long lastMs = 1_794_845_271_200; // GDHG's last trade before its pause, 08:07:51.2 local on 11-16
    Check(PauseClock.EstimatedLeft(lastMs, lastMs + 1000) == 300 && PauseClock.EstimatedLeft(lastMs, lastMs + 300) == 300, "a pause opened just after its last trade reads 300");
    Check(PauseClock.EstimatedLeft(lastMs, lastMs + 178_500) == 123, "GDHG opened at 08:10:49.7 reads 123 s, and it traded again at 08:12:52");
    Check(PauseClock.EstimatedLeft(lastMs, lastMs + 421_000) == 180, "7 minutes in, an extension is 3 minutes from the 10-minute mark");
    Check(PauseClock.EstimatedLeft(lastMs, lastMs - 400) == 300, "a last trade a moment ahead of this PC's clock reads as the start");
    Check(PauseClock.EstimatedLeft(0, lastMs) == null && PauseClock.EstimatedLeft(lastMs, lastMs + 3_600_001) == null, "no estimate with no last trade, or one over an hour old");
}

// Order hotkeys: the price, the keys, which stock and size, what a key-down does, then the listener with stand-in
// presses. No order goes anywhere.
async Task RunHotkey()
{
    var alt1 = OrderHotkey.BuyTwoThousandDollars;
    var shiftZ = OrderHotkey.SellAll;
    var shiftX = OrderHotkey.SellHalf;
    Check(alt1 is { Keys: "Alt+1", Buy: true, Dollars: 2000, Offset: 0.025, OfPosition: 0, WorkSeconds: 1 }, "Alt+1 buys $2,000 worth at the ask plus 2.5%, working for 1 second");
    Check(shiftZ is { Keys: "Shift+Z", Buy: false, Offset: 0.025, Tif: "IOC", OfPosition: 1 }, "Shift+Z sells the whole position at the bid minus 2.5%, immediate or cancel");
    Check(shiftX is { Keys: "Shift+X", Buy: false, Offset: 0.025, Tif: "IOC", OfPosition: 0.5 }, "Shift+X sells half the position at the bid minus 2.5%, immediate or cancel");
    Check(shiftZ.WorkSeconds == 0 && shiftX.WorkSeconds == 0, "the sell keys don't wait");
    Check(shiftZ.CancelsOwnSide && !shiftX.CancelsOwnSide && !OrderHotkey.SellHalfInsideAsk.CancelsOwnSide && !alt1.CancelsOwnSide && !OrderHotkey.BuyInsideBid.CancelsOwnSide,
        "only Shift+Z cancels the stock's working sells as well as its buys (your request, 2026-12-02)");
    Check(alt1.Describe() == "buy $2,000 worth, DAY for 1 s (left working outside 9:30-16:00 ET) limit at the ask plus 2.5%, at most 0.15"
        && shiftZ.Describe() == "sell the whole position, IOC (DAY outside 9:30-16:00 ET) limit at the bid minus 2.5%, at most 0.15, after cancelling the stock's working sells too"
        && shiftX.Describe() == "sell half the position, IOC (DAY outside 9:30-16:00 ET) limit at the bid minus 2.5%, at most 0.15" && shiftZ.Size() == "the whole position" && shiftX.Size() == "half the position",
        $"each says what it does ({alt1.Describe()}; {shiftZ.Describe()}; {shiftX.Describe()})");

    // IOC in the regular session, DAY outside it: IBKR ignores outsideRth on a SMART IOC (warning 2109, 11-18).
    // 2026-11-18 is a Wednesday in EST, so 9:30 ET is 14:30 UTC.
    DateTime Utc(int day, int h, int min) => new(2026, 11, day, h, min, 0, DateTimeKind.Utc);
    var rth = Utc(18, 15, 0);
    Check(OrderHotkeys.TifAt(shiftZ, Utc(18, 14, 30)) == "IOC" && OrderHotkeys.TifAt(shiftZ, rth) == "IOC" && OrderHotkeys.TifAt(shiftZ, Utc(18, 20, 59)) == "IOC",
        "a sell key is IOC from 9:30 to just before 16:00 ET");
    Check(OrderHotkeys.TifAt(shiftZ, Utc(18, 14, 29)) == "DAY" && OrderHotkeys.TifAt(shiftZ, Utc(18, 21, 0)) == "DAY" && OrderHotkeys.TifAt(shiftZ, Utc(18, 9, 0)) == "DAY",
        "DAY premarket (4:00 ET as well as 9:29) and from 16:00 after hours");
    Check(OrderHotkeys.TifAt(shiftZ, Utc(21, 15, 0)) == "DAY", "DAY all weekend, so nothing sits there as an IOC that can't fill");
    Check(OrderHotkeys.TifAt(shiftZ with { Tif = "GTC" }, Utc(18, 9, 0)) == "GTC", "a key that isn't IOC keeps its own time in force");
    Check(new[] { alt1, OrderHotkey.BuyThousandDollars, OrderHotkey.BuyFiveHundredDollars, OrderHotkey.BuyOne }.All(k => OrderHotkeys.TifAt(k, rth) == "DAY" && OrderHotkeys.WorkFor(k, rth) == TimeSpan.FromSeconds(1)
        && OrderHotkeys.WorkFor(k, Utc(18, 14, 30)) == TimeSpan.FromSeconds(1) && OrderHotkeys.WorkFor(k, Utc(18, 20, 59)) == TimeSpan.FromSeconds(1)), "each buy key is a DAY order that works for 1 second from 9:30 to just before 16:00 ET");
    Check(OrderHotkeys.WorkFor(alt1, Utc(18, 14, 29)) == TimeSpan.Zero && OrderHotkeys.WorkFor(alt1, Utc(18, 21, 0)) == TimeSpan.Zero && OrderHotkeys.WorkFor(alt1, Utc(21, 15, 0)) == TimeSpan.Zero && OrderHotkeys.WorkFor(shiftZ, rth) == TimeSpan.Zero,
        "and is left working outside those hours, as before");
    Check(OrderHotkeys.LimitPrice(0.8804, 0.025) == 0.9024 && OrderHotkeys.LimitPrice(4.00, 0.025) == 4.10 && OrderHotkeys.LimitPrice(6.00, 0.025) == 6.15,
        "the limit is the ask plus 2.5%: 0.8804 makes 0.9024, 4.00 makes 4.10, 6.00 makes 6.15");
    Check(OrderHotkeys.LimitPrice(10, 0.025) == 10.15 && OrderHotkeys.LimitPrice(100, 0.025) == 100.15 && OrderHotkeys.LimitPrice(100, -0.025) == 99.85,
        "but never more than 15 cents through: 10 makes 10.15, 100 makes 100.15 to buy and 99.85 to sell");
    Check(OrderHotkeys.LimitPrice(0.99995, 0.025) == 1.02 && OrderHotkeys.LimitPrice(0.123456, 0.025) == 0.1265 && OrderHotkeys.LimitPrice(4.00, -0.025) == 3.90,
        "rounded to IBKR's tick: a cent from a dollar, a hundredth of a cent below; and minus for a sell");
    Check(OrderHotkeys.LimitPrice(0.2547, 0.025) == 0.2611 && OrderHotkeys.LimitPrice(0.2547, 0.025) < 0.2752686,
        "VIVS's ask of 0.2547 makes 0.2611, inside the 0.2752686 IBKR said was the most it would take (10 cents made 0.3547)");

    Check(OrderHotkeys.TryParseKeys("Alt+1", out uint m, out uint vk) && m == HotkeyListener.Alt && vk == '1', $"Alt+1 is Alt and the 1 key ({m:X}, {vk:X})");
    Check(OrderHotkeys.TryParseKeys("Shift+Z", out m, out vk) && m == HotkeyListener.Shift && vk == 'Z', "Shift+Z is Shift and the Z key");
    Check(OrderHotkeys.TryParseKeys("Ctrl+Shift+F2", out m, out vk) && m == (HotkeyListener.Control | HotkeyListener.Shift) && vk == 0x71, "Ctrl+Shift+F2 parses too");
    Check(!OrderHotkeys.TryParseKeys("1", out _, out _) && !OrderHotkeys.TryParseKeys("Alt+Ctrl", out _, out _) && !OrderHotkeys.TryParseKeys("Alt+1+2", out _, out _) && !OrderHotkeys.TryParseKeys("Alt+F13", out _, out _),
        "a key needs a modifier and exactly one known key");

    var svre = new HotkeyQuote("SVRE", 0.8803, 0.8804, false);
    var (ticket, quote, problem) = OrderHotkeys.Decide(alt1, [svre], rth);
    Check(problem == null && ticket == new IbkrOrderTicket("SVRE", true, 2216, "LMT", 0.9024, double.NaN, "DAY") && quote == 0.8804,
        $"Alt+1, one depth open: buy 2,216 SVRE, all $2,000 pays for at the DAY limit of 0.9024 ({ticket})");
    Check(OrderHotkeys.Decide(alt1, [svre], Utc(18, 12, 0)).Ticket == new IbkrOrderTicket("SVRE", true, 2216, "LMT", 0.9024, double.NaN, "DAY"),
        "the same press at 7:00 ET premarket sends a DAY limit");
    var bnaiBuy = new HotkeyQuote("BNAI", 6.00, 6.01, false);
    Check(OrderHotkeys.Decide(alt1, [bnaiBuy], rth).Ticket is { Quantity: 324, LimitPrice: 6.16 } && 324 * 6.16 <= 2000 && 325 * 6.16 > 2000,
        $"at 6.01 the limit is 6.16, so $2,000 buys 324 shares, never more than $2,000 ({OrderHotkeys.Decide(alt1, [bnaiBuy], rth).Ticket})");
    Check(OrderHotkeys.Decide(alt1, [new HotkeyQuote("CHEAP", 0.0999, 0.1, false)], rth).Ticket is { Quantity: 19512, LimitPrice: 0.1025 },
        "at 10 cents the limit is 0.1025, so 19,512 shares");
    var dear = OrderHotkeys.Decide(alt1, [new HotkeyQuote("DEAR", 2499, 2500, false)], rth);
    Check(dear.Ticket == null && dear.Problem?.Contains("doesn't buy one share") == true, $"a stock over $2,000: nothing, and says so ({dear.Problem})");
    var alt2 = OrderHotkey.BuyThousandDollars;
    Check(alt2 is { Keys: "Alt+2", Buy: true, Dollars: 1000, Offset: 0.025, OfPosition: 0, WorkSeconds: 1 } && alt2.Size() == "$1,000 worth", "Alt+2 buys $1,000 worth at the ask plus 2.5%, working for 1 second");
    Check(OrderHotkeys.TryParseKeys("Alt+2", out m, out vk) && m == HotkeyListener.Alt && vk == '2', "Alt+2 is Alt and the 2 key");
    Check(OrderHotkeys.Decide(alt2, [svre], rth).Ticket == new IbkrOrderTicket("SVRE", true, 1108, "LMT", 0.9024, double.NaN, "DAY"),
        "Alt+2, one depth open: buy 1,108 SVRE, all $1,000 pays for at the DAY limit of 0.9024");
    var alt3 = OrderHotkey.BuyFiveHundredDollars;
    Check(alt3 is { Keys: "Alt+3", Buy: true, Shares: 0, Dollars: 500, Offset: 0.025, OfPosition: 0, WorkSeconds: 1 } && alt3.Size() == "$500 worth", "Alt+3 buys $500 worth at the ask plus 2.5%, working for 1 second");
    Check(OrderHotkeys.TryParseKeys("Alt+3", out m, out vk) && m == HotkeyListener.Alt && vk == '3', "Alt+3 is Alt and the 3 key");
    Check(OrderHotkeys.Decide(alt3, [svre], rth).Ticket == new IbkrOrderTicket("SVRE", true, 554, "LMT", 0.9024, double.NaN, "DAY")
        && OrderHotkeys.Decide(alt3, [svre], Utc(18, 12, 0)).Ticket?.Tif == "DAY",
        "Alt+3, one depth open: buy 554 SVRE, all $500 pays for at the DAY limit of 0.9024, premarket too");
    var withAlt3 = new List<(uint, uint)> { (HotkeyListener.Alt, '1'), (HotkeyListener.Alt, '2'), (HotkeyListener.Alt, '3') };
    Check(OrderHotkeys.OnKeyDown(withAlt3, '3', HotkeyListener.Alt, false, true, true) == (2, true) && OrderHotkeys.OnKeyDown(withAlt3, '3', 0, false, true, false) == (-1, false)
        && OrderHotkeys.OnKeyDown(withAlt3, '3', HotkeyListener.Alt, false, false, false) == (-1, false),
        "Alt+3 fires as its own key, even with a text cursor; 3 alone types a 3, and Alt+3 in another program does nothing");
    var alt0 = OrderHotkey.BuyOne;
    Check(alt0 is { Keys: "Alt+0", Buy: true, Shares: 1, Offset: 0.025, OfPosition: 0, WorkSeconds: 1 }, "Alt+0 buys 1 share at the ask plus 2.5%, working for 1 second");
    Check(OrderHotkeys.TryParseKeys("Alt+0", out m, out vk) && m == HotkeyListener.Alt && vk == '0', "Alt+0 is Alt and the 0 key");
    Check(OrderHotkeys.Decide(alt0, [svre], rth).Ticket == new IbkrOrderTicket("SVRE", true, 1, "LMT", 0.9024, double.NaN, "DAY")
        && OrderHotkeys.Decide(alt0, [svre], Utc(18, 12, 0)).Ticket?.Tif == "DAY",
        "Alt+0, one depth open: buy 1 SVRE, DAY limit 0.9024, premarket too");
    var withAlt0 = new List<(uint, uint)> { (HotkeyListener.Alt, '1'), (HotkeyListener.Alt, '2'), (HotkeyListener.Alt, '0') };
    Check(OrderHotkeys.OnKeyDown(withAlt0, '0', HotkeyListener.Alt, false, true, true) == (2, true) && OrderHotkeys.OnKeyDown(withAlt0, '0', 0, false, true, false) == (-1, false),
        "Alt+0 fires as its own key, even with a text cursor; 0 alone types a 0");
    // Alt+4: $1,000 one tick above the bid, resting; with a one-tick spread that's the ask (your choices, 2026-11-30).
    var alt4 = OrderHotkey.BuyInsideBid;
    Check(alt4 is { Keys: "Alt+4", Buy: true, Dollars: 1000, InsideSpread: true, Tif: "DAY", WorkSeconds: 0, OfPosition: 0 } && OrderHotkeys.TryParseKeys("Alt+4", out m, out vk) && m == HotkeyListener.Alt && vk == '4',
        "Alt+4 buys $1,000 worth inside the spread, a DAY order with no working time, on Alt and the 4 key");
    Check(OrderHotkeys.TifAt(alt4, rth) == "DAY" && OrderHotkeys.WorkFor(alt4, rth) == TimeSpan.Zero && OrderHotkeys.WorkFor(alt4, Utc(18, 12, 0)) == TimeSpan.Zero,
        "it rests in regular hours and outside them, until it fills or is cancelled");
    Check(alt4.Describe() == "buy $1,000 worth, DAY until filled or cancelled, limit 1 tick above the bid, never above the ask", $"it says what it does ({alt4.Describe()})");
    var wide = OrderHotkeys.Decide(alt4, [new HotkeyQuote("WIDE", 1.20, 1.25, false)], rth);
    Check(wide.Ticket == new IbkrOrderTicket("WIDE", true, 826, "LMT", 1.21, double.NaN, "DAY") && wide.Quote == 1.20,
        $"bid 1.20, ask 1.25: 826 shares at 1.21, a cent over the bid ({wide.Ticket})");
    Check(OrderHotkeys.Decide(alt4, [new HotkeyQuote("TIGHT", 1.20, 1.21, false)], rth).Ticket is { LimitPrice: 1.21, Quantity: 826 }, "a one-cent spread: bid + 1 tick is the ask, which it takes");
    Check(OrderHotkeys.InsideBidPrice(0.2700, 0.2710) == 0.2701 && OrderHotkeys.InsideBidPrice(0.2700, 0.2701) == 0.2701 && OrderHotkeys.InsideBidPrice(0.0512, 0.0530) == 0.0513,
        "under a dollar the tick is $0.0001: 0.2700 bid makes 0.2701, the ask itself when that's 0.2701");
    Check(OrderHotkeys.Decide(alt4, [new HotkeyQuote("SUBP", 0.2700, 0.2710, false)], rth).Ticket is { LimitPrice: 0.2701, Quantity: 3702 }, "$1,000 at 0.2701 is 3,702 shares");
    Check(OrderHotkeys.InsideBidPrice(1.20, 1.20) == 1.20 && OrderHotkeys.InsideBidPrice(1.20, 1.19) == 1.19 && OrderHotkeys.InsideBidPrice(0.9999, 1.01) == 1.00 && OrderHotkeys.InsideBidPrice(4.13, double.NaN) == 4.14,
        "never above the ask, even locked or crossed; 0.9999 + a tick is 1.00; with no ask to go by, bid + 1 tick");
    Check(OrderHotkeys.Decide(alt4, [new HotkeyQuote("NOASK", 1.20, -1, false)], rth).Problem?.Contains("no IBKR ask") == true
        && OrderHotkeys.Decide(alt4, [new HotkeyQuote("NOBID", -1, 1.21, false)], rth).Problem?.Contains("no IBKR bid") == true,
        "no ask or no bid: nothing sent, and says which");

    // Shift+C: half the position one tick below the ask, resting; with a one-tick spread that's the bid (your request, 2026-12-02).
    var shiftC = OrderHotkey.SellHalfInsideAsk;
    Check(shiftC is { Keys: "Shift+C", Buy: false, OfPosition: 0.5, InsideSpread: true, Tif: "DAY", WorkSeconds: 0, Offset: 0 } && OrderHotkeys.TryParseKeys("Shift+C", out m, out vk) && m == HotkeyListener.Shift && vk == 'C',
        "Shift+C sells half the position inside the spread, a DAY order, on Shift and the C key");
    Check(OrderHotkeys.TifAt(shiftC, rth) == "DAY" && OrderHotkeys.WorkFor(shiftC, rth) == TimeSpan.Zero && OrderHotkeys.TifAt(shiftC, Utc(18, 12, 0)) == "DAY",
        "it rests in regular hours too, unlike Shift+X's IOC, until it fills or is cancelled");
    Check(shiftC.Describe() == "sell half the position, DAY until filled or cancelled, limit 1 tick below the ask, never below the bid", $"it says what it does ({shiftC.Describe()})");
    var held1001 = new HotkeyQuote("WIDE", 1.20, 1.25, false, Position: 1001);
    var c = OrderHotkeys.Decide(shiftC, [held1001], rth);
    Check(c.Ticket == new IbkrOrderTicket("WIDE", false, 500, "LMT", 1.24, double.NaN, "DAY") && c.Quote == 1.25,
        $"1,001 held, bid 1.20, ask 1.25: sell 500 at 1.24, a cent under the ask ({c.Ticket})");
    Check(OrderHotkeys.Decide(shiftC, [held1001 with { Ask = 1.21 }], rth).Ticket is { LimitPrice: 1.20, Quantity: 500 }, "a one-cent spread: ask - 1 tick is the bid, which it takes");
    Check(OrderHotkeys.InsideAskPrice(0.2710, 0.2700) == 0.2709 && OrderHotkeys.InsideAskPrice(1.00, 0.98) == 0.9999 && OrderHotkeys.InsideAskPrice(1.01, 0.98) == 1.00,
        "under a dollar the tick is $0.0001: 0.2710 makes 0.2709, and 1.00 makes 0.9999; 1.01 makes 1.00");
    Check(OrderHotkeys.InsideAskPrice(1.20, 1.20) == 1.20 && OrderHotkeys.InsideAskPrice(1.20, 1.21) == 1.21 && OrderHotkeys.InsideAskPrice(4.14, double.NaN) == 4.13,
        "never below the bid, even locked or crossed; with no bid to go by, ask - 1 tick");
    Check(OrderHotkeys.Decide(shiftC, [held1001 with { WorkingSells = 600 }], rth).Ticket?.Quantity == 401,
        "never more than the shares not already in working sells: 401 of 1,001 with 600 working");
    Check(OrderHotkeys.Decide(shiftC, [held1001 with { Position = 0 }], rth).Problem?.Contains("no long position") == true, "nothing held: nothing sent");
    Check(OrderHotkeys.Decide(shiftC, [held1001 with { Bid = -1 }], rth).Problem?.Contains("no IBKR bid") == true
        && OrderHotkeys.Decide(shiftC, [held1001 with { Ask = -1 }], rth).Problem?.Contains("no IBKR ask") == true,
        "no bid or no ask: nothing sent, and says which");
    var withShiftC = new List<(uint, uint)> { (HotkeyListener.Shift, 'Z'), (HotkeyListener.Shift, 'X'), (HotkeyListener.Shift, 'C') };
    Check(OrderHotkeys.OnKeyDown(withShiftC, 'C', HotkeyListener.Shift, false, true, false) == (2, true) && OrderHotkeys.OnKeyDown(withShiftC, 'C', HotkeyListener.Shift, false, true, true) == (-1, false),
        "Shift+C fires as its own key, and types a C while a text box has the cursor");

    Check(OrderHotkeys.Decide(alt1, []).Problem?.Contains("no market depth") == true, "no depth open: nothing, and says so");
    var two = OrderHotkeys.Decide(alt1, [svre, new HotkeyQuote("CRMN", 1.20, 1.21, false)]);
    Check(two.Ticket == null && two.Problem.Contains("SVRE, CRMN"), $"two depths open: nothing, naming them ({two.Problem})");
    Check(OrderHotkeys.Decide(alt1, [svre with { Halted = true }]).Problem?.Contains("halted") == true, "a halted stock: nothing");

    // A stock IBKR won't let you open (IbkrRestrictions): a buy sends nothing and says why; a closing order still goes.
    const string compliance = "No Opening Trades: Small Cap, Subject to Compliance Restriction";
    var zbao = new HotkeyQuote("ZBAO", 0.1517, 0.1518, false);
    Func<string, string> restricted = s => s == "ZBAO" ? compliance : null;
    var blocked = OrderHotkeys.Decide(alt1, [zbao], rth, restricted);
    Check(blocked.Ticket == null && blocked.Problem == $"IBKR won't let you open a position in ZBAO ({compliance})", $"Alt+1 on restricted ZBAO, flat: nothing, with IBKR's reason ({blocked.Problem})");
    Check(OrderHotkeys.Decide(alt1, [zbao with { Position = 1000 }], rth, restricted).Ticket == null, "adding to a long in it: nothing either");
    Check(OrderHotkeys.Decide(alt3, [zbao with { Position = -1000 }], rth, restricted).Ticket is { Buy: true, Quantity: > 0 }, "a buy that covers a short goes");
    Check(OrderHotkeys.Decide(shiftZ, [zbao with { Position = 1000 }], rth, restricted).Ticket is { Buy: false, Quantity: 1000 }, "Shift+Z selling a long in it goes");
    Check(OrderHotkeys.Decide(alt1, [svre], rth, restricted).Ticket != null && OrderHotkeys.Decide(alt1, [zbao], rth).Ticket != null,
        "a stock without a reason, or no lookup at all, sends as before");
    Check(OrderHotkeys.Decide(alt1, [svre with { Ask = -1 }]).Ticket == null && OrderHotkeys.Decide(alt1, [svre with { Ask = double.NaN }]).Ticket == null,
        "no IBKR ask (a side with no market, or IBKR not quoting): nothing");

    var held = svre with { Position = 1500 };
    var all = OrderHotkeys.Decide(shiftZ, [held], rth);
    Check(all.Problem == null && all.Ticket == new IbkrOrderTicket("SVRE", false, 1500, "LMT", 0.8583, double.NaN, "IOC") && all.Quote == 0.8803,
        $"Shift+Z holding 1,500: sell 1,500 SVRE, IOC limit at the bid 0.8803 minus 2.5% ({all.Ticket})");
    Check(OrderHotkeys.Decide(shiftZ, [held with { WorkingSells = 500 }]).Ticket?.Quantity == 1000, "shares already in working sells are left out");
    Check(OrderHotkeys.Decide(shiftZ, [held with { WorkingSells = 1500 }]).Problem?.Contains("already in working sell orders") == true,
        "with the whole position already in working sells: nothing, so a second press can't go short");
    Check(OrderHotkeys.Decide(shiftZ, [svre]).Problem?.Contains("no long position") == true && OrderHotkeys.Decide(shiftZ, [svre with { Position = -300 }]).Problem?.Contains("no long position") == true,
        "flat or short: nothing to sell");
    Check(OrderHotkeys.Decide(shiftZ, [held with { WorkingBuys = 1000 }]).Ticket?.Quantity == 1500, "working buys don't change what's sold");
    Check(OrderHotkeys.Decide(shiftZ, [held with { Bid = -1 }]).Problem?.Contains("no IBKR bid") == true && OrderHotkeys.Decide(shiftZ, [held with { Halted = true }]).Ticket == null,
        "no bid, or halted: nothing");
    Check(OrderHotkeys.Decide(shiftZ, [held with { Bid = 0.08 }]).Ticket?.LimitPrice == 0.078, "a bid of 8 cents sells at 0.078: a share off never takes a limit to 0, as 10 cents off did");

    // IBKR's refusals, as it words them, and the first price it takes.
    const string Real = "Order Canceled - reason:We cannot accept an order at a limit price at or more aggressive than 2.6653198. Please submit your order <br>using a limit price that is closer to the current market price of 2.9549.";
    Check(HotkeySells.Past(Real) == 2.6653198 && HotkeySells.Past("Order Canceled - reason:We cannot accept an order at a limit price at or more aggressive than 0.553828. Please submit your order using<br> a limit price that is closer to the current market price of 0.614.") == 0.553828,
        "the price IBKR won't go to is read from its refusal");
    Check(HotkeySells.Past("We cannot accept an order at a limit<br>price at or<br/> more aggressive <BR>than 12.739848. Please") == 12.739848 && HotkeySells.Past("limit price at or more aggressive than 1,234.5. Please") == 1234.5 && HotkeySells.Past("limit price at or more aggressive than 3. Please") == 3,
        "with line breaks in it, thousands, or a whole number");
    Check(new[] { null, "", "Order Canceled - reason:", "Order rejected - reason:no shares to short", "at or more aggressive than soon" }.All(t => double.IsNaN(HotkeySells.Past(t))), "and from nothing else");
    Check(new (double Past, double First)[] { (0.5549104, 0.5550), (0.553828, 0.5539), (2.6653198, 2.67), (2.57972, 2.58), (2.5605074, 2.57), (12.739848, 12.74), (2.66, 2.67), (0.55, 0.5501), (0.99995, 1.0), (1.0, 1.01), (6.1619228, 6.17) }
        .All(t => HotkeySells.JustInside(t.Past) == t.First), "the first price it takes is the next tick over it: 0.0001 under a dollar, 0.01 from one");
    Check(OrderHotkeys.Decide(shiftZ, [held], rth, lowest: 0.87).Ticket?.LimitPrice == 0.87 && OrderHotkeys.Decide(shiftZ, [held], rth, lowest: 0.85).Ticket?.LimitPrice == 0.8583 && OrderHotkeys.Decide(shiftZ, [held with { LimitDown = 0.88 }], rth, lowest: 0.87).Ticket?.LimitPrice == 0.88
        && OrderHotkeys.Decide(alt1, [svre], rth, lowest: 5).Ticket?.LimitPrice == 0.9024, "a sell is at the highest of 2.5% under the bid, Limit Down and IBKR's lowest; a buy isn't touched");

    // Never below Limit Down: BNAI's order 535 (2026-11-23), at 6.05 for a bid of 6.20 over a Limit Down of 6.13.
    var bnai = new HotkeyQuote("BNAI", 6.20, 6.21, false, Position: 1000, LimitDown: 6.13);
    Check(OrderHotkeys.Decide(shiftZ, [bnai with { LimitDown = double.NaN }], rth).Ticket?.LimitPrice == 6.05, "with no Limit Down, a sell goes the whole 15 cents under the bid");
    Check(OrderHotkeys.Decide(shiftZ, [bnai], rth).Ticket?.LimitPrice == 6.13 && OrderHotkeys.Decide(shiftX, [bnai], rth).Ticket is { LimitPrice: 6.13, Quantity: 500 }, "with one at 6.13, Shift+Z and Shift+X go to 6.13");
    Check(OrderHotkeys.Decide(shiftZ, [bnai with { LimitDown = 6.05 }], rth).Ticket?.LimitPrice == 6.05 && OrderHotkeys.Decide(shiftZ, [bnai with { LimitDown = 5.90 }], rth).Ticket?.LimitPrice == 6.05,
        "one at or under where it goes anyway changes nothing");
    Check(OrderHotkeys.Decide(shiftZ, [bnai with { Bid = 6.13 }], rth).Ticket?.LimitPrice == 6.13 && OrderHotkeys.Decide(shiftZ, [bnai with { Bid = 6.10 }], rth).Ticket?.LimitPrice == 6.13,
        "with the bid at Limit Down, or under it, it's at Limit Down");
    var roughDown = bnai with { LimitDownRough = true };
    Check(OrderHotkeys.Decide(shiftZ, [roughDown], rth).Ticket?.LimitPrice == 6.13 && OrderHotkeys.Decide(shiftZ, [roughDown with { Bid = 6.10 }], rth).Ticket?.LimitPrice == 6.10,
        "a rough one counts the same until the bid is under it, which shows it's off, and then the bid does");
    Check(OrderHotkeys.Decide(shiftZ, [new HotkeyQuote("LOW", 0.2510, 0.2512, false, Position: 100, LimitDown: 0.25)], rth).Ticket?.LimitPrice == 0.25, "under a dollar too");
    Check(OrderHotkeys.Decide(alt1, [bnai with { LimitDown = 7 }], rth).Ticket?.LimitPrice == 6.36, "a buy has nothing to do with it");
    Check(OrderHotkeys.Decide(shiftZ, [bnai with { LimitDown = 0 }], rth).Ticket?.LimitPrice == 6.05, "and a Limit Down of 0 is none");

    var half = OrderHotkeys.Decide(shiftX, [held], rth);
    Check(OrderHotkeys.Decide(shiftX, [held], Utc(18, 22, 0)).Ticket?.Tif == "DAY", "Shift+X after hours sends DAY too");
    Check(half.Problem == null && half.Ticket == new IbkrOrderTicket("SVRE", false, 750, "LMT", 0.8583, double.NaN, "IOC"),
        $"Shift+X holding 1,500: sell 750 SVRE, IOC limit at the bid minus 2.5% ({half.Ticket})");
    Check(OrderHotkeys.Decide(shiftX, [svre with { Position = 1001 }]).Ticket?.Quantity == 500, "half of an odd position rounds down: 1,001 sells 500");
    Check(OrderHotkeys.Decide(shiftX, [held with { WorkingSells = 1000 }]).Ticket?.Quantity == 500,
        "never more than the shares not already being sold: 1,500 held with 1,000 in working sells sells 500");
    Check(OrderHotkeys.Decide(shiftX, [held with { WorkingSells = 500 }]).Ticket?.Quantity == 750, "with enough left free, still half");
    Check(OrderHotkeys.Decide(shiftX, [held with { WorkingSells = 1500 }]).Problem?.Contains("already in working sell orders") == true, "with it all being sold already: nothing");
    Check(OrderHotkeys.Decide(shiftX, [svre with { Position = 1 }]).Problem?.Contains("under one share") == true, "half of 1 share is under a share: nothing");
    Check(OrderHotkeys.Decide(shiftX, [svre]).Problem?.Contains("no long position") == true, "flat: nothing to sell");

    // The price Quantower's order history and chart markers show: the limit while working, the fill once done.
    var akan = new IbkrOrder(54, "DU1", "AKAN", true, 1000, "LMT", 3.34, double.NaN, "IOC", true, "PreSubmitted", 360, 3.24, DateTime.UtcNow);
    Check(akan.ShownPrice == 3.34, "a working order shows its limit, even part filled");
    Check((akan with { Status = "Filled", Filled = 1000 }).ShownPrice == 3.24, "a filled one shows its average fill: AKAN's 3.34 limit filled at 3.24 (order 54)");
    Check((akan with { Status = "Cancelled", Filled = 433, AvgFillPrice = 3.2476 }).ShownPrice == 3.2476, "an IOC cancelled part filled shows its fills' average");
    Check((akan with { Status = "Cancelled", Filled = 0, AvgFillPrice = 0 }).ShownPrice == 3.34, "one cancelled with no fills keeps its limit");
    var market = akan with { Type = "MKT", LimitPrice = double.NaN, Filled = 0, AvgFillPrice = 0 };
    Check(double.IsNaN(market.ShownPrice) && (market with { Status = "Filled", Filled = 1000, AvgFillPrice = 3.25 }).ShownPrice == 3.25,
        "a market order: no price while working, its fill once filled");

    // What a key-down does, for Alt+1 (0), Shift+Z (1) and Shift+X (2).
    var keys = new List<(uint, uint)> { (HotkeyListener.Alt, '1'), (HotkeyListener.Shift, 'Z'), (HotkeyListener.Shift, 'X') };
    Check(OrderHotkeys.TryParseKeys("Shift+X", out m, out vk) && m == HotkeyListener.Shift && vk == 'X', "Shift+X is Shift and the X key");
    Check(OrderHotkeys.OnKeyDown(keys, 'X', HotkeyListener.Shift, false, true, false) == (2, true) && OrderHotkeys.OnKeyDown(keys, 'X', HotkeyListener.Shift, false, true, true) == (-1, false),
        "Shift+X fires with Quantower in front, and types an X while a text box has the cursor");
    var withAlt2 = new List<(uint, uint)>(keys) { (HotkeyListener.Alt, '2') };
    Check(OrderHotkeys.OnKeyDown(withAlt2, '2', HotkeyListener.Alt, false, true, true) == (3, true) && OrderHotkeys.OnKeyDown(withAlt2, '1', HotkeyListener.Alt, false, true, false) == (0, true),
        "Alt+2 fires as its own key, even with a text cursor, and Alt+1 still fires as Alt+1");
    Check(OrderHotkeys.OnKeyDown(keys, 'Z', HotkeyListener.Shift, false, true, false) == (1, true), "Shift+Z with Quantower in front fires, and Quantower doesn't get the Z");
    Check(OrderHotkeys.OnKeyDown(keys, 'Z', HotkeyListener.Shift, false, false, false) == (-1, false), "with another program in front, it's just a capital Z there");
    Check(OrderHotkeys.OnKeyDown(keys, 'Z', HotkeyListener.Shift, false, true, true) == (-1, false), "with a text cursor in Quantower, it types the Z");
    Check(OrderHotkeys.OnKeyDown(keys, '1', HotkeyListener.Alt, false, true, true) == (0, true), "Alt+1 types nothing, so it fires even with a text cursor");
    Check(OrderHotkeys.OnKeyDown(keys, 'Z', HotkeyListener.Shift, true, true, false) == (-1, true), "held down, the repeats send nothing more");
    Check(OrderHotkeys.OnKeyDown(keys, 'Z', 0, false, true, false) == (-1, false) && OrderHotkeys.OnKeyDown(keys, 'Z', HotkeyListener.Shift | HotkeyListener.Alt, false, true, false) == (-1, false),
        "Z alone (or with Caps Lock), or Shift+Alt+Z, isn't Shift+Z");

    // The listener, with the real keyboard hook in, and presses posted to its thread as stand-ins.
    var listener = new HotkeyListener();
    bool front = true, typing = false;
    listener.InFront = () => front;
    listener.Typing = () => typing;
    FeedAlarm.TestPlayer = _ => { };
    var pressed = new System.Collections.Concurrent.ConcurrentQueue<OrderHotkey>();
    Action<OrderHotkey> onPress = pressed.Enqueue;
    const uint F12 = 0x7B;
    const uint AllThree = HotkeyListener.Control | HotkeyListener.Alt | HotkeyListener.Shift;
    var rare = new OrderHotkey("Ctrl+Alt+Shift+F12", true, 1, 0.01, "IOC");
    var rareType = new OrderHotkey("Shift+Q", false, 0, 0.01, "IOC", OfPosition: 1);
    listener.Start([rare, rareType], onPress);
    Check(listener.Hooked, "the keyboard hook goes in");
    listener.Press(F12, AllThree);
    await Task.Delay(300);
    Check(pressed.Count == 1 && pressed.First() == rare, "a press with Quantower in front reaches the handler");
    front = false;
    listener.Press(F12, AllThree);
    await Task.Delay(300);
    Check(pressed.Count == 1, "with another program in front, nothing");
    front = true;
    typing = true;
    listener.Press('Q', HotkeyListener.Shift);
    await Task.Delay(300);
    Check(pressed.Count == 1, "a key that types, with a text cursor, types instead");
    typing = false;
    listener.Press('Q', HotkeyListener.Shift);
    await Task.Delay(300);
    Check(pressed.Count == 2 && pressed.Last() == rareType, "and without one, it fires");
    listener.Release(onPress);
    listener.Press(F12, AllThree);
    await Task.Delay(300);
    Check(pressed.Count == 2, "after the connection lets go, nothing (and a warning sound)");
    listener.Start([rare, rareType], onPress);
    listener.Press(F12, AllThree);
    await Task.Delay(300);
    Check(pressed.Count == 3, "a reconnect's new handler takes over without hooking again");
    listener.Stop();
}

// The slow-update diagnostics: off by default, and slow work matched against garbage collection pauses.
async Task RunStallWatch()
{
    long msTicks = Stopwatch.Frequency / 1000;
    StallWatch.Note("before start", Stopwatch.GetTimestamp() - (50 * msTicks));
    Check(!StallWatch.On && StallWatch.TakeSummary() == null, "off until started, so the hot path only checks a flag");

    StallWatch.Start();
    StallWatch.TakeSummary();
    StallWatch.Note("quick", Stopwatch.GetTimestamp() - msTicks);
    StallWatch.Note("in pause", Stopwatch.GetTimestamp() - (16 * msTicks));
    long utc = DateTime.UtcNow.Ticks;
    StallWatch.AddPause(utc - TimeSpan.FromMilliseconds(18).Ticks, utc - TimeSpan.FromMilliseconds(1).Ticks, 0, TimeSpan.FromMilliseconds(15).Ticks);
    await Task.Delay(200);
    StallWatch.Note("outside", Stopwatch.GetTimestamp() - (12 * msTicks));
    Console.WriteLine("  waiting out the 5 s settle");
    await Task.Delay(5300);
    var summary = StallWatch.TakeSummary();
    Console.WriteLine($"  {summary}");
    Check(summary.Contains("slow(>=5ms) 2 ") && !summary.Contains("quick") && !summary.Contains("before_start"), "only work over 5 ms counts, and only once started");
    Check(summary.Contains("during_gc_pause=1") && summary.Contains("outside=[outside 12."), "slow work during a pause and outside one are told apart");

    // The live listener: a forced collection shows up as a pause from the runtime's own events.
    StallWatch.TakeSummary();
    GC.Collect(2, GCCollectionMode.Forced, blocking: true);
    var heard = Stopwatch.StartNew();
    string after = null;
    long pausesHeard = 0;
    while (heard.Elapsed < TimeSpan.FromSeconds(4) && pausesHeard == 0)
    {
        await Task.Delay(250);
        after = StallWatch.TakeSummary();
        var m = System.Text.RegularExpressions.Regex.Match(after, @"pausesHeard=(\d+)");
        pausesHeard += m.Success ? long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
    }

    Console.WriteLine($"  {after}");
    Check(pausesHeard >= 1, $"a real collection's pause is heard from the runtime's events ({pausesHeard}, {heard.ElapsedMilliseconds} ms after)");
    var (median, max) = StallWatch.MeasureSleep1();
    Console.WriteLine($"  Sleep(1) in this process: median {median:F2} ms, max {max:F2} ms");
}

// The clock the plugin stamps with: Quantower's corrected one when set, the PC's otherwise or if it fails.
async Task RunFeedClock()
{
    double Ahead() => FeedClock.AheadOfPcMs;
    try
    {
        FeedClock.Use(null);
        Check(Math.Abs(Ahead()) < 20, $"unset, it's the PC clock ({Ahead():F1} ms)");

        FeedClock.Use(() => DateTime.UtcNow.AddMilliseconds(650));
        Check(Math.Abs(Ahead() - 650) < 20, $"set, it reads the other clock: Quantower's 650 ms correction of 04:14 ({Ahead():F1} ms)");
        Check(FeedClock.UtcNow.Kind == DateTimeKind.Utc, "its DateTime is marked UTC");

        FeedClock.Use(() => throw new InvalidOperationException("not ready"));
        Check(Math.Abs(Ahead()) < 20, "a clock that throws falls back to the PC's");

        FeedClock.Use(() => default);
        Check(Math.Abs(Ahead()) < 20, "a clock that isn't set yet (year 1) falls back to the PC's");
        FeedClock.Use(() => DateTime.UtcNow.AddHours(1));
        Check(Math.Abs(Ahead()) < 20, "so does one an hour out, far beyond any real correction");

        // An IBKR print's stamp comes from this clock, so Quantower sees it as just arrived.
        FeedClock.Use(() => DateTime.UtcNow.AddMilliseconds(650));
        using var gateway = new FakeGateway();
        var sink = new IbkrTestSink();
        var client = new IbkrClient(new IbkrConfig(true, "127.0.0.1", gateway.Port, 1, false));
        client.SetSink(sink);
        client.Start();
        client.SetTape("STAMP", true);
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(5) && gateway.TapeRequestId == 0)
            await Task.Delay(20);
        gateway.SendPrint("");
        while (timer.Elapsed < TimeSpan.FromSeconds(5) && sink.Prints.GetValueOrDefault("STAMP") is not { Count: > 0 })
            await Task.Delay(10);
        await client.StopAsync();
        var stamped = sink.Prints.GetValueOrDefault("STAMP")?.FirstOrDefault();
        double aheadMs = stamped is { } p ? (p.ArrivalTicks - DateTime.UtcNow.Ticks) / (double)TimeSpan.TicksPerMillisecond : double.NaN;
        Check(aheadMs is > 550 and < 700, $"an IBKR print is stamped on the set clock ({aheadMs:F0} ms ahead of the PC's)");
    }
    finally
    {
        FeedClock.Use(null);
    }
}

// The rules of the merged tape, with no feed involved.
void RunTapeMerge()
{
    long second = TimeSpan.TicksPerSecond;
    long t = 1000 * second;

    var m = new TapeMerge();
    Check(m.OnTastytradePrint(2.38, 100, 500, t) && !m.OnIbkrReportedPrint(2.38, 100, 500, t + second), "a FINRA print tastytrade already showed doesn't show again");
    Check(m.OnIbkrReportedPrint(2.40, 100, 501, t) && !m.OnTastytradePrint(2.40, 100, 501, t + second), "whichever feed brings it first shows it");
    Check(m.OnIbkrReportedPrint(2.41, 300, 501, t) && m.OnIbkrReportedPrint(2.41, 300, 501, t), "a FINRA print tastytrade doesn't have shows, twice if it traded twice");

    m = new TapeMerge();
    m.OnTastytradePrint(2.38, 100, 500, t);
    m.OnTastytradePrint(2.38, 100, 500, t);
    Check(!m.OnIbkrReportedPrint(2.38, 100, 500, t) && !m.OnIbkrReportedPrint(2.38, 100, 500, t), "two identical prints match two");
    Check(m.OnIbkrReportedPrint(2.38, 100, 500, t), "a third identical print is a different trade");

    m = new TapeMerge();
    m.OnTastytradePrint(2.38, 100, 500, t);
    m.OnIbkrCarriedPrint(2.38, 100, 500, t);
    Check(m.OnIbkrReportedPrint(2.38, 100, 500, t), "a Nasdaq print uses up its partner, so a FINRA print can't match it");

    m = new TapeMerge();
    m.OnTastytradePrint(0.0591, 10731, 500, t);
    Check(!m.OnIbkrReportedPrint(0.059, 10731, 500, t), "a sub-penny price rounded differently still matches (0.0591 and 0.059)");
    m.OnTastytradePrint(0.0595, 100, 500, t);
    Check(m.OnIbkrReportedPrint(0.0592, 100, 500, t), "a different price doesn't match");
    m.OnTastytradePrint(5.25, 100, 500, t);
    Check(m.OnIbkrReportedPrint(5.25, 101, 500, t), "a different size doesn't match");
    m.OnTastytradePrint(7.25, 735.378, 500, t);
    Check(!m.OnIbkrReportedPrint(7.25, 735, 500, t), "a fractional size matches its whole shares");
    m.OnTastytradePrint(735.4799, 200, 500, t);
    Check(!m.OnIbkrReportedPrint(735.48, 200, 500, t), "a price IBKR rounded to the cent still matches");
    m.OnTastytradePrint(735.465, 89, 500, t);
    Check(!m.OnIbkrReportedPrint(735.47, 89, 500, t), "so does one rounded from exactly half a cent");
    m.OnTastytradePrint(0.0519, 500, 500, t);
    Check(m.OnIbkrReportedPrint(0.05, 500, 500, t), "under a dollar, being within a cent isn't a match");
    m.OnIbkrCarriedPrint(3.25, 150, 500, t);
    Check(m.OnTastytradePrint(3.25, 150, 500, t) && m.OnIbkrReportedPrint(3.25, 150, 500, t), "a Nasdaq print IBKR brought first can't be taken for a FINRA one when tastytrade's copy comes");
    Check(m.OnIbkrReportedPrint(4.25, 100, 500, t) && m.OnTastytradePrint(4.25, 100, 502, t + (2 * second)), "a later trade at the same price and size on tastytrade isn't taken for an earlier FINRA print");
    m.OnTastytradePrint(735.46, 300, 500, t);
    Check(m.OnIbkrReportedPrint(735.47, 300, 500, t), "a different cent doesn't match");
    Check(m.OnTastytradePrint(190.3988, 0.0677, 500, t), "a print under one share has no partner, and shows");

    m = new TapeMerge();
    m.OnTastytradePrint(2.38, 100, 500, t);
    Check(m.OnIbkrReportedPrint(2.38, 100, 504, t), "4 seconds apart is a different trade");
    Check(!m.OnIbkrReportedPrint(2.38, 100, 503, t), "3 seconds apart is the same trade");
    m.OnTastytradePrint(2.38, 100, 500, t);
    Check(m.OnIbkrReportedPrint(2.38, 100, 500, t + (7 * second)), "nothing is held on to past its time");
}

// The real merge class over two recordings, in the order they arrived on this PC.
void RunMergeReplay(string tapePath, string capturePath)
{
    var ibkr = File.ReadLines(tapePath).Select(l => l.Split('\t')).Where(p => p.Length == 8 && p[2] == "SMART")
        .Select(p => (Arrival: double.Parse(p[0], CultureInfo.InvariantCulture), Symbol: p[1], Seconds: (long)double.Parse(p[3], CultureInfo.InvariantCulture), Price: double.Parse(p[4], CultureInfo.InvariantCulture), Size: double.Parse(p[5], CultureInfo.InvariantCulture), Venue: p[6]))
        .ToList();

    var layouts = new Dictionary<(int, string), string[]>();
    var tasty = new List<(double Arrival, string Symbol, long Seconds, double Price, double Size)>();
    foreach (var line in File.ReadLines(capturePath))
    {
        var parts = line.Split('\t', 2);
        if (parts.Length != 2 || !parts[1].Contains("\"type\":\"FEED_", StringComparison.Ordinal))
            continue;

        JsonNode message;
        try { message = JsonNode.Parse(parts[1]); } catch (JsonException) { continue; }
        if ((string)message["type"] == "FEED_CONFIG" && message["eventFields"] is JsonObject fields)
        {
            foreach (var (name, list) in fields)
                layouts[((int)message["channel"], name)] = list.AsArray().Select(x => (string)x).ToArray();
        }
        else if ((string)message["type"] == "FEED_DATA" && (int)message["channel"] == 1)
        {
            var data = message["data"].AsArray();
            for (int i = 0; i + 1 < data.Count; i += 2)
            {
                string name = (string)data[i];
                if (name != "TimeAndSale" || !layouts.TryGetValue((1, name), out var row))
                    continue;

                var values = data[i + 1].AsArray();
                for (int j = 0; j + row.Length <= values.Count; j += row.Length)
                {
                    int Field(string f) => j + Array.IndexOf(row, f);
                    if (((int?)values[Field("eventFlags")] ?? 0) % 4 >= 2)
                        continue;
                    tasty.Add((double.Parse(parts[0], CultureInfo.InvariantCulture), (string)values[Field("eventSymbol")], (long)values[Field("time")] / 1000, (double)values[Field("price")], (double)values[Field("size")]));
                }
            }
        }
    }

    foreach (var symbol in ibkr.Select(r => r.Symbol).Distinct().OrderBy(s => s, StringComparer.Ordinal))
    {
        var i = ibkr.Where(r => r.Symbol == symbol).ToList();
        var a = tasty.Where(r => r.Symbol == symbol).ToList();
        if (a.Count == 0)
            continue;

        // Well inside both recordings, so no print loses its partner to the edge.
        long begin = Math.Max(i.Min(r => r.Seconds), a.Min(r => r.Seconds)) + 10;
        long end = Math.Min(i.Max(r => r.Seconds), a.Max(r => r.Seconds)) - 10;
        var events = new List<(double Arrival, bool FromIbkr, long Seconds, double Price, double Size, string Venue)>();
        events.AddRange(i.Where(r => r.Seconds >= begin && r.Seconds <= end).Select(r => (r.Arrival, true, r.Seconds, r.Price, r.Size, r.Venue)));
        events.AddRange(a.Where(r => r.Seconds >= begin && r.Seconds <= end).Select(r => (r.Arrival, false, r.Seconds, r.Price, r.Size, "")));
        events.Sort((x, y) => x.Arrival.CompareTo(y.Arrival));

        var merge = new TapeMerge();
        double shownTasty = 0, shownOther = 0, shownFinra = 0, tape = 0, droppedTasty = 0;
        int finraMatched = 0, finraShown = 0;

        // The running difference by print second. A real loss stays in it; one print's two copies
        // landing either side of the window's edge shows only in the last few seconds.
        var gapBySecond = new SortedDictionary<long, double>();
        void Gap(long seconds, double shares) => gapBySecond[seconds] = gapBySecond.GetValueOrDefault(seconds) + shares;
        foreach (var e in events)
        {
            long ticks = (long)(e.Arrival * TimeSpan.TicksPerMillisecond);
            if (!e.FromIbkr)
            {
                if (merge.OnTastytradePrint(e.Price, e.Size, e.Seconds, ticks))
                {
                    shownTasty += e.Size;
                    Gap(e.Seconds, e.Size);
                }
                else
                {
                    droppedTasty += e.Size;
                }

                continue;
            }

            tape += e.Size;
            Gap(e.Seconds, -e.Size);
            if (PrintFilter.IsCarriedByTastytrade(Encoding.ASCII.GetBytes(e.Venue)))
            {
                merge.OnIbkrCarriedPrint(e.Price, e.Size, e.Seconds, ticks);
            }
            else if (e.Venue == PrintFilter.ReportedVenue)
            {
                if (merge.OnIbkrReportedPrint(e.Price, e.Size, e.Seconds, ticks))
                {
                    shownFinra += e.Size;
                    finraShown++;
                    Gap(e.Seconds, e.Size);
                }
                else
                {
                    finraMatched++;
                }
            }
            else
            {
                shownOther += e.Size;
                Gap(e.Seconds, e.Size);
            }
        }

        double running = 0, biggest = 0, atFiveBefore = 0, atFirstTen = 0;
        foreach (var (second, gap) in gapBySecond)
        {
            running += gap;
            if (Math.Abs(running) > Math.Abs(biggest))
                biggest = running;
            if (second <= begin + 10)
                atFirstTen = running;
            if (second <= end - 5)
                atFiveBefore = running;
        }

        Console.WriteLine($"  running merged-tape: after the first 10 s {atFirstTen:F0}, 5 s before the end {atFiveBefore:F0}, at the end {running:F0}, furthest it got {biggest:F0}");

        double total = shownTasty + shownOther + shownFinra;
        Console.WriteLine($"{symbol}: {end - begin} s; merged {total:F0} shares, IBKR's tape {tape:F0}, merged/tape {total / tape:P3}");
        Console.WriteLine($"  from tastytrade {shownTasty:F0}, other exchanges {shownOther:F0}, FINRA added {shownFinra:F0} ({finraShown} prints), FINRA already shown {finraMatched} prints, tastytrade prints IBKR had shown first {droppedTasty:F0} shares");
    }
}

// Bars against a stand-in for Gateway, so they take no real requests.
async Task RunIbkrBars()
{
    Check(IbkrClient.AllowedRequests.SetEquals(new[] { 71, 59, 1, 2, 10, 11, 97, 98, 20, 25, 22, 23 }), "the whitelist is exactly the market-data list plus history and the scanner (22, 23)");
    Check(!IbkrClient.AllowedRequests.Contains(3) && !IbkrClient.AllowedRequests.Contains(4), "order messages (place 3, cancel 4) aren't sendable");

    Check(IbkrBars.BarSize(60) == "1 min" && IbkrBars.BarSize(10) == "10 secs" && IbkrBars.BarSize(14400) == null, "bar lengths map to IBKR's names, and unsupported ones to none");
    Check(IbkrBars.Duration(3599) == "3600 S" && IbkrBars.Duration(86400) == "86400 S" && IbkrBars.Duration(86401) == "2 D", $"durations are whole minutes, then whole days ({IbkrBars.Duration(3599)}, {IbkrBars.Duration(86401)})");
    var noon = new DateTime(2026, 11, 6, 12, 0, 0, DateTimeKind.Utc);
    Check(IbkrBars.EndTime(noon, noon.AddSeconds(5)) == "" && IbkrBars.EndTime(noon, noon.AddHours(1)) == "20261106-12:00:00", "a span ending now has a blank end, an older one a UTC time");

    BarRow Bar(long seconds, double volume) => new(seconds * 1000, 1, 2, 0.5, 1.5, volume, 3);
    var merged = IbkrBars.Overlay([Bar(0, 10), Bar(60, 20), Bar(240, 7)], [Bar(60, 90), Bar(120, 50), Bar(180, 0), Bar(240, 0)]);
    Check(merged.Select(b => b.TimeMs / 1000).SequenceEqual(new long[] { 0, 60, 120 }), "IBKR's bars join tastytrade's in time order; its empty ones don't, and clear tastytrade's");
    Check(merged[0].Volume == 10 && merged[1].Volume == 90, "IBKR's bar replaces tastytrade's, and tastytrade's stays where IBKR has none");

    using var gateway = new FakeGateway();
    var client = new IbkrClient(new IbkrConfig(true, "127.0.0.1", gateway.Port, 1, false));
    Check((await client.LoadBarsAsync("EARLY", "1 min", "60 S", "", CancellationToken.None)).Count == 0 && gateway.HistoryRequests.Count == 0, "before it's live, nothing is asked");

    client.SetSink(new IbkrTestSink());
    client.Start();
    var timer = Stopwatch.StartNew();
    while (client.State != IbkrState.Live && timer.Elapsed < TimeSpan.FromSeconds(10))
        await Task.Delay(20);

    // In regular hours IBKR counts as down after 5 s with no data at all (FeedHealth), and the stand-in sends nothing
    // through the ~10 s of the unanswered request below, so later loads would come back empty from 9:30 to 16:00 ET
    // only. A quote every half second, the whole way through, keeps it live whatever the time of day.
    client.SetQuote("KEEP", true);
    await Until(() => gateway.MarketDataRequests.Any(r => r.Symbol == "KEEP" && r.Exchange == "SMART"), 5_000);
    using var keepAlive = new CancellationTokenSource();
    var quoting = Task.Run(async () =>
    {
        while (!keepAlive.IsCancellationRequested)
        {
            try
            {
                gateway.SendSmartQuote("KEEP", 1.00, 100, 1.01, 100);
                await Task.Delay(500, keepAlive.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or IOException or ObjectDisposedException)
            {
                // Stopping, or between connections.
            }
        }
    });

    gateway.HistoryPolicy["GOOD"] = (FakeGateway.Answer.Row, "1793960400\01.5\01.75\01.25\01.625\012300\01.6\041\01793960460\01.625\01.8\01.6\01.7\00\01.7\00\0", 2);
    var bars = await client.LoadBarsAsync("GOOD", "1 min", "3600 S", "", CancellationToken.None);
    Check(bars.Count == 2 && bars[0].TimeMs == 1793960400000 && bars[0].High == 1.75 && bars[0].Close == 1.625 && bars[0].Volume == 12300 && bars[0].Count == 41 && bars[1].Volume == 0, "bars are read field by field");
    var sent = gateway.HistoryRequests[0];
    Check(sent[16] == "1 min" && sent[17] == "3600 S" && sent[15] == "" && sent[18] == "0" && sent[19] == "TRADES" && sent[20] == "2" && sent[21] == "0", "asks for all hours, TRADES, epoch times, not kept up to date");

    int before = gateway.HistoryRequests.Count;
    var again = await client.LoadBarsAsync("GOOD", "1 min", "3600 S", "", CancellationToken.None);
    Check(again.Count == 2 && gateway.HistoryRequests.Count == before, "an identical request within the window isn't sent again");

    timer.Restart();
    gateway.HistoryPolicy["NEXT"] = (FakeGateway.Answer.Row, "1793960400\01.5\01.75\01.25\01.625\0100\01.6\01\0", 1);
    await client.LoadBarsAsync("GOOD", "5 mins", "3600 S", "", CancellationToken.None);
    await client.LoadBarsAsync("NEXT", "1 min", "3600 S", "", CancellationToken.None);
    Check(timer.ElapsedMilliseconds >= 350, $"different requests are spaced ({timer.ElapsedMilliseconds} ms for the second to go)");

    gateway.HistoryPolicy["BAD"] = (FakeGateway.Answer.Refused, "", 0);
    timer.Restart();
    before = gateway.HistoryRequests.Count;
    var refused = await client.LoadBarsAsync("BAD", "1 min", "3600 S", "", CancellationToken.None);
    Check(refused.Count == 0 && timer.Elapsed < TimeSpan.FromSeconds(2), $"a refusal comes back empty, straight away ({timer.ElapsedMilliseconds} ms)");
    await client.LoadBarsAsync("BAD", "1 min", "3600 S", "", CancellationToken.None);
    Check(gateway.HistoryRequests.Count == before + 2, "a refusal isn't remembered as an answer");

    gateway.HistoryPolicy["SILENT"] = (FakeGateway.Answer.Silent, "", 0);
    using (var closing = new CancellationTokenSource(600))
    {
        var closed = await client.LoadBarsAsync("SILENT", "1 min", "3600 S", "", closing.Token);
        await Task.Delay(100);
        Check(closed.Count == 0 && gateway.HistoryCancels.Count == 1, "a chart closing cancels its request, with no error");
    }

    timer.Restart();
    var waited = await client.LoadBarsAsync("SILENT", "1 min", "7200 S", "", CancellationToken.None);
    await Task.Delay(100);
    Check(waited.Count == 0 && timer.Elapsed < TimeSpan.FromSeconds(12) && gateway.HistoryCancels.Count == 2, $"no answer gives up, cancels, and comes back empty ({timer.Elapsed.TotalSeconds:F1} s)");

    // The time-of-day RVOL's background load waits for any chart's: one is asked for while a chart's request holds
    // the line, then a second chart's, and the second chart's goes first.
    gateway.HistoryPolicy["LATER"] = (FakeGateway.Answer.Row, "1793960400\01.5\01.75\01.25\01.625\0100\01.6\01\0", 1);
    gateway.HistoryPolicy["CHART"] = (FakeGateway.Answer.Row, "1793960400\01.5\01.75\01.25\01.625\0100\01.6\01\0", 1);
    before = gateway.HistoryRequests.Count;
    using (var holding = new CancellationTokenSource(800))
    {
        var held = client.LoadBarsAsync("SILENT", "1 min", "900 S", "", holding.Token);
        await Task.Delay(150);
        var background = client.LoadBarsAsync("LATER", "5 mins", "20 D", "", CancellationToken.None, background: true);
        await Task.Delay(150);
        var chart = client.LoadBarsAsync("CHART", "1 min", "600 S", "", CancellationToken.None);
        await Task.WhenAll(held, background, chart);
        var order = gateway.HistoryRequests.Skip(before).Select(r => r[17]).ToList();
        Check(order.SequenceEqual(new[] { "900 S", "600 S", "20 D" }) && background.Result.Count == 1 && chart.Result.Count == 1,
            $"a background load goes after a chart that asked later, and still gets its bars ({string.Join(", ", order)})");
    }

    var pending = client.LoadBarsAsync("SILENT", "1 min", "1800 S", "", CancellationToken.None);
    await Task.Delay(600);
    timer.Restart();
    client.ForceReconnect("harness");
    var dropped = await pending;
    Check(dropped.Count == 0 && timer.Elapsed < TimeSpan.FromSeconds(3), $"losing the connection comes back empty ({timer.ElapsedMilliseconds} ms)");

    keepAlive.Cancel();
    await quoting;
    await client.StopAsync();
}

// Real bars next to tastytrade's candles for every chart period: do their times line up, how fast, how much.
// IBKR's bars for one span as CSV on stdout, for analysis: unix ms, open, high, low, close, volume, trades. Read-only.
//   ScalpFeedHarness ibkrbarsdump 4002 BOXL "1 secs" "600 S" 20261130-13:46:00   (end in UTC; "" for now)
async Task RunIbkrBarsDump(int port, string symbol, string barSize, string duration, string endUtc)
{
    var client = new IbkrClient(new IbkrConfig(true, "127.0.0.1", port, 89, IbkrConfig.Load().AllowLiveAccount));
    client.SetSink(new IbkrTestSink());
    client.Start();
    await Until(() => client.State == IbkrState.Live, 15_000);
    Check(client.State == IbkrState.Live, "live on the real Gateway");
    var bars = await client.LoadBarsAsync(symbol, barSize, duration, endUtc, CancellationToken.None);
    Console.WriteLine("ms,open,high,low,close,volume,count");
    foreach (var b in bars)
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{b.TimeMs},{b.Open},{b.High},{b.Low},{b.Close},{b.Volume},{b.Count}"));
    Check(bars.Count > 0, $"{bars.Count} bars");
    await client.StopAsync();
}

async Task RunIbkrBarsLive(int port, string symbol)
{
    var client = new IbkrClient(new IbkrConfig(true, "127.0.0.1", port, 88, IbkrConfig.Load().AllowLiveAccount));
    client.SetSink(new IbkrTestSink());
    client.Start();
    var timer = Stopwatch.StartNew();
    while (client.State != IbkrState.Live && timer.Elapsed < TimeSpan.FromSeconds(15))
        await Task.Delay(50);
    Check(client.State == IbkrState.Live, "live on the real Gateway");

    using var rest = api();
    var history = new HistoryClient(async (force, ct) => await rest.GetQuoteTokenAsync(ct));
    var cases = new[] { (1, "=1s"), (5, "=5s"), (10, "=10s"), (15, "=15s"), (30, "=30s"), (60, "=1m"), (300, "=5m"), (900, "=15m"), (1800, "=30m"), (3600, "=1h") };
    foreach (var (seconds, code) in cases)
    {
        long span = Math.Min(IbkrBars.MaxSeconds(seconds), 3 * 86400);
        var now = DateTime.UtcNow;
        var clock = Stopwatch.StartNew();
        var bars = await client.LoadBarsAsync(symbol, IbkrBars.BarSize(seconds), IbkrBars.Duration(span), "", CancellationToken.None);
        long ibkrMs = clock.ElapsedMilliseconds;
        var candles = await history.LoadAsync(symbol + "{" + code + "}", now.AddSeconds(-span), now, CancellationToken.None);
        var traded = bars.Where(b => b.Volume > 0).ToList();
        var times = candles.ToDictionary(c => c.TimeMs);
        var both = traded.Where(b => times.ContainsKey(b.TimeMs)).ToList();
        long firstCommon = both.Count > 0 ? both.Min(b => b.TimeMs) : 0;
        var ibkrTimes = traded.Select(b => b.TimeMs).ToHashSet();

        // IBKR has nothing from 20:00 to 04:00 ET, so only hours it covers can show bars out of line.
        bool Covered(long ms)
        {
            int hour = DateTimeOffset.FromUnixTimeMilliseconds(ms).ToOffset(TimeSpan.FromHours(-5)).Hour;
            return hour >= 4 && hour < 20;
        }

        int candlesInRange = candles.Count(c => c.TimeMs >= firstCommon && Covered(c.TimeMs));
        int candlesAligned = candles.Count(c => c.TimeMs >= firstCommon && Covered(c.TimeMs) && ibkrTimes.Contains(c.TimeMs));
        bool onTheClock = traded.All(b => b.TimeMs % (seconds * 1000L) == 0);
        double ibkrVolume = both.Sum(b => b.Volume);
        double candleVolume = both.Sum(b => times[b.TimeMs].Volume);
        Console.WriteLine($"{IbkrBars.BarSize(seconds),8} {IbkrBars.Duration(span),9}: IBKR {bars.Count} bars ({traded.Count} traded) in {ibkrMs} ms; candles {candles.Count}; candles in IBKR's hours on an IBKR bar's time {candlesAligned} of {candlesInRange}; same bars' volume IBKR {ibkrVolume:F0}, tastytrade {candleVolume:F0} ({(ibkrVolume > 0 ? candleVolume / ibkrVolume : double.NaN):P1})");

        // On 1-second bars the feeds can put a print in neighbouring seconds, which isn't bars out of line.
        Check(traded.Count > 0 && onTheClock && candlesAligned >= candlesInRange * (seconds == 1 ? 0.95 : 0.99), $"{IbkrBars.BarSize(seconds)} bars line up with tastytrade's");
        await Task.Delay(800);
    }

    await history.StopAsync();
    await client.StopAsync();
}

// The watchdog's clock, then the signal it relies on: any print counts, even one that stays hidden.
async Task RunTapeWatch()
{
    long second = TimeSpan.TicksPerSecond;
    var watch = new TapeWatch();
    long t = 1000 * second;

    Check(!watch.TakeWentQuiet(t + (60 * second)), "nothing expected, so no alarm however long the silence");
    watch.OnExpectedPrint(t);
    Check(!watch.TakeWentQuiet(t + (3 * second)), "no alarm at the limit");
    watch.OnExpectedPrint(t + (2 * second));
    Check(watch.TakeWentQuiet(t + (3 * second) + 1), "a later print doesn't push the limit back");
    Check(!watch.TakeWentQuiet(t + (4 * second)), "says so once per silence");
    watch.OnExpectedPrint(t + (5 * second));
    watch.OnIbkrPrint();
    Check(!watch.TakeWentQuiet(t + (60 * second)), "an IBKR print answers it");

    using var gateway = new FakeGateway();
    var sink = new IbkrTestSink();
    var client = new IbkrClient(new IbkrConfig(true, "127.0.0.1", gateway.Port, 1, false));
    client.SetSink(sink);
    client.Start();
    client.SetTape("TAPE", true);
    var timer = Stopwatch.StartNew();
    while (timer.Elapsed < TimeSpan.FromSeconds(5) && gateway.TapeRequestId == 0)
        await Task.Delay(20);
    Check(gateway.TapeRequestId != 0, "the tape is requested");

    gateway.SendPrint("");
    gateway.SendPrint("I");
    gateway.SendPrint("4");
    await Task.Delay(300);
    Check(sink.TapeActive.GetValueOrDefault("TAPE") == 3, $"every print signals activity ({sink.TapeActive.GetValueOrDefault("TAPE")})");
    Check(sink.Prints.GetValueOrDefault("TAPE")?.Count == 2, "only the ordinary ones reach the tape");

    await client.StopAsync();
}

void RunParse(string path)
{
    var fields = new Dictionary<string, string[]>();
    var sink = new CountingSink();
    var parser = new FeedFrameParser(fields);
    var dataFrames = new List<byte[]>();
    int expectedQuotes = 0, expectedPrints = 0, expectedTrades = 0, expectedCandles = 0, expectedSummaries = 0;
    var widths = new Dictionary<string, int>();

    foreach (var line in File.ReadLines(path))
    {
        var payload = line[(line.IndexOf('\t') + 1)..];
        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        var type = root.GetProperty("type").GetString();

        // The capture holds two feed channels with the same layouts, so one parser covers both.
        if (type == "FEED_CONFIG" && root.TryGetProperty("eventFields", out var ef))
        {
            foreach (var p in ef.EnumerateObject())
            {
                var columns = p.Value.EnumerateArray().Select(x => x.GetString()).ToArray();
                parser.UpdateLayout(p.Name, columns);
                widths[p.Name] = columns.Length;
            }
        }
        else if (type == "FEED_DATA")
        {
            dataFrames.Add(Encoding.UTF8.GetBytes(payload));
            var data = root.GetProperty("data");
            for (int i = 0; i + 1 < data.GetArrayLength(); i += 2)
            {
                var name = data[i].GetString();
                if (!widths.TryGetValue(name, out int width))
                    continue;
                int rows = data[i + 1].GetArrayLength() / width;
                switch (name)
                {
                    case "Quote": expectedQuotes += rows; break;
                    case "TimeAndSale": expectedPrints += rows; break;
                    case "Trade": expectedTrades += rows; break;
                    case "Candle": expectedCandles += rows; break;
                    case "Summary": expectedSummaries += rows; break;
                }
            }
        }
    }

    foreach (var frame in dataFrames)
        Check2(parser.TryParseData(frame, sink, DateTime.UtcNow.Ticks));

    Check(sink.Quotes == expectedQuotes, $"quotes parsed {sink.Quotes} = expected {expectedQuotes}");
    Check(sink.Prints == expectedPrints, $"prints parsed {sink.Prints} = expected {expectedPrints}");
    Check(sink.Trades == expectedTrades, $"trades parsed {sink.Trades} = expected {expectedTrades}");
    if (widths.TryGetValue("Trade", out _) && sink.Trades > 0)
        Console.WriteLine($"RESULT last trade: day volume {sink.LastDayVolume:#,0}, dollar volume {sink.LastDayTurnover:#,0}");
    Check(sink.Candles == expectedCandles, $"candles parsed {sink.Candles} = expected {expectedCandles}");
    Check(sink.Summaries == expectedSummaries, $"summaries parsed {sink.Summaries} = expected {expectedSummaries}");
    Check(sink.LastQuote.Bid > 0 && sink.LastQuote.Ask >= sink.LastQuote.Bid, $"last quote sane: {sink.LastQuote}");
    Check(sink.LastPrint.Price > 0 && sink.LastPrint.Time > 1_700_000_000_000, $"last print sane: {sink.LastPrint}");
    Check(sink.LastCandle.Time > 1_700_000_000_000, $"last candle sane: {sink.LastCandle}");
    Check(!parser.TryParseData("""{"type":"KEEPALIVE","channel":0}"""u8, sink, 0), "control frames are left to the slow path");

    // Nested rows, in case the server ever sends them instead of flat ones.
    var nested = new FeedFrameParser(new Dictionary<string, string[]> { ["Quote"] = ["eventType", "eventSymbol", "bidPrice", "askPrice"] });
    var nestedSink = new CountingSink();
    nested.TryParseData("""{"type":"FEED_DATA","channel":1,"data":["Quote",[["Quote","A",1.5,1.6],["Quote","B",2.5,"NaN"]]]}"""u8, nestedSink, 0);
    Check(nestedSink.Quotes == 2 && double.IsNaN(nestedSink.LastQuote.Ask) && nestedSink.LastQuote.Bid == 2.5, "nested rows and NaN handled");

    // Speed and allocation, on frames the parser has already seen.
    var quoteFrames = dataFrames.Where(f => Encoding.UTF8.GetString(f).Contains("\"Quote\",[")).ToList();
    var benchSink = new CountingSink();
    foreach (var f in quoteFrames)
        parser.TryParseData(f, benchSink, 0);
    benchSink = new CountingSink();
    long before = GC.GetAllocatedBytesForCurrentThread();
    var sw = Stopwatch.StartNew();
    const int rounds = 2000;
    for (int r = 0; r < rounds; r++)
    {
        foreach (var f in quoteFrames)
            parser.TryParseData(f, benchSink, 0);
    }

    sw.Stop();
    long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
    Console.WriteLine($"bench: {benchSink.Quotes} quotes, {sw.Elapsed.TotalMilliseconds * 1000 / benchSink.Quotes:F2} us each, {(double)allocated / benchSink.Quotes:F1} bytes allocated each");
    Check(allocated / Math.Max(benchSink.Quotes, 1) < 8, "no per-quote allocation in the parser");

    void Check2(bool parsed)
    {
        if (!parsed)
            failures++;
    }
}

async Task RunRest(string symbol, string search)
{
    using var client = api();
    var token = await client.GetQuoteTokenAsync(CancellationToken.None);
    Console.WriteLine($"quote token: level={token.Level} realtime={token.IsRealTime} url={token.Url}");

    var equity = await client.GetEquityAsync(symbol, CancellationToken.None);
    Console.WriteLine($"equity: {equity.Symbol} streamer={equity.StreamerSymbol} etf={equity.IsEtf} '{equity.Description}'");
    foreach (var band in equity.TickBands)
        Console.WriteLine($"  tick {band.Size} below {band.Below}");
    Check(equity.TickBands.Count == 2 && equity.TickBands[0].Size == 0.0001 && double.IsInfinity(equity.TickBands[1].Below), "tick bands parsed: $0.0001 under $1, $0.01 above");

    var hits = await client.SearchAsync(search, CancellationToken.None);
    Console.WriteLine($"search '{search}': {hits.Count} hits");
    foreach (var hit in hits.Take(6))
        Console.WriteLine($"  {hit.Symbol}  {hit.Description}");
    Check(hits.Count > 0, "search returned results");
    Check(hits.All(h => !h.Symbol.StartsWith('/')), "search excludes futures");

    var raw = await client.GetRawAsync("/symbols/search/" + Uri.EscapeDataString(search), CancellationToken.None);
    using var doc = JsonDocument.Parse(raw);
    var first = doc.RootElement.GetProperty("data").GetProperty("items")[0];
    Console.WriteLine($"search item fields: {string.Join(", ", first.EnumerateObject().Select(p => p.Name))}");
    Console.WriteLine($"first item: {Log.Scrub(first.GetRawText())}");

    try
    {
        var missing = await client.GetEquityAsync("ZZZZZZ", CancellationToken.None);
        Console.WriteLine($"lookup of a fake ticker returned {(missing == null ? "null" : missing.Symbol)}");
    }
    catch (TastytradeApiException ex)
    {
        Console.WriteLine($"lookup of a fake ticker failed cleanly: {ex.Message}");
    }
}

// Today's daily bar when a chart asks for only the current day (2026-11-19: it was dropped, so today's candle had
// no history). The range checks need nothing; the load at the end asks tastytrade, read-only.
async Task RunTodayBar(string symbol)
{
    const long Hour = 3_600_000, Day = 24 * Hour;
    long dayStart = 1_795_000_000_000;
    Check(HistoryClient.InRange(dayStart, Day, dayStart + (14 * Hour), dayStart + (18 * Hour)),
        "a day's bar starting before the range but running into it is kept");
    Check(!HistoryClient.InRange(dayStart, Day, dayStart + Day, dayStart + Day + Hour) && !HistoryClient.InRange(dayStart, Day, dayStart - (3 * Hour), dayStart - Hour),
        "one that ended when the range starts, or starts after it ends, isn't");
    Check(!HistoryClient.InRange(dayStart, 0, dayStart + 1, dayStart + Hour) && HistoryClient.InRange(dayStart, 0, dayStart, dayStart + Hour),
        "with no length given, a bar must start in the range, as before");

    using var client = api();
    var history = new HistoryClient(async (force, ct) => await client.GetQuoteTokenAsync(ct));
    var now = DateTime.UtcNow;
    var before = await history.LoadAsync(symbol + "{=1d,tho=true}", now.AddHours(-1), now, CancellationToken.None);
    var after = await history.LoadAsync(symbol + "{=1d,tho=true}", now.AddHours(-1), now, CancellationToken.None, TimeSpan.FromDays(1));
    string Bar(IReadOnlyList<BarRow> bars) => bars.Count == 0 ? "none" : $"{DateTimeOffset.FromUnixTimeMilliseconds(bars[^1].TimeMs):MM-dd HH:mm} UTC O {bars[^1].Open} H {bars[^1].High} L {bars[^1].Low} C {bars[^1].Close}";
    Console.WriteLine($"{symbol} daily bars for the last hour: without a length {before.Count} ({Bar(before)}), with a day's length {after.Count} ({Bar(after)})");
    Check(after.Count == 1, $"asked for the last hour, today's daily bar comes back with its open, high and low ({Bar(after)})");
}

async Task RunHistory(string symbol)
{
    using var client = api();
    var history = new HistoryClient(async (force, ct) => await client.GetQuoteTokenAsync(ct));
    var now = DateTime.UtcNow;

    async Task<IReadOnlyList<BarRow>> Load(string code, TimeSpan back)
    {
        var sw = Stopwatch.StartNew();
        var bars = await history.LoadAsync(symbol + "{" + code + "}", now - back, now, CancellationToken.None);
        var first = bars.Count > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(bars[0].TimeMs).ToString("MM-dd HH:mm:ss") : "none";
        var last = bars.Count > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(bars[^1].TimeMs).ToString("MM-dd HH:mm:ss") : "none";
        Console.WriteLine($"{code,-16} {back.TotalDays,6:F2}d  {bars.Count,6} bars  {sw.ElapsedMilliseconds,6} ms  {first} to {last} UTC  last close {(bars.Count > 0 ? bars[^1].Close : double.NaN)}");
        return bars;
    }

    var oneMinute = await Load("=1m", TimeSpan.FromDays(3));
    Check(oneMinute.Count > 500, "3 days of 1-minute bars");
    Check(oneMinute.Zip(oneMinute.Skip(1)).All(p => p.First.TimeMs < p.Second.TimeMs), "bars ascending with no duplicates");
    Check(oneMinute.All(b => b.High >= b.Low && !double.IsNaN(b.Open)), "bars valid");

    await Load("=5m", TimeSpan.FromDays(10));
    await Load("=1h", TimeSpan.FromDays(30));
    var daily = await Load("=1d,tho=true", TimeSpan.FromDays(180));
    Check(daily.Count > 50, "daily bars with regular-hours flag");
    await Load("=1d", TimeSpan.FromDays(30));
    await Load("=1w,tho=true", TimeSpan.FromDays(365));
    await Load("=1mo,tho=true", TimeSpan.FromDays(1000));
    Console.WriteLine("--- sub-minute candles ---");
    await Load("=1s", TimeSpan.FromHours(2));
    await Load("=5s", TimeSpan.FromHours(6));
    await Load("=15s", TimeSpan.FromHours(12));
    await history.StopAsync();
}

// The plugin's IBKR client against a running Gateway: quotes, depth, the 3-symbol depth limit,
// bad symbols, churn and reconnects. Reads market data only.
async Task RunIbkr(int port)
{
    Check(!IbkrClient.AllowedRequests.Contains(3) && !IbkrClient.AllowedRequests.Contains(4), "order messages (place 3, cancel 4) aren't sendable");

    var sink = new IbkrTestSink();
    var client = new IbkrClient(new IbkrConfig(true, "127.0.0.1", port, 79, IbkrConfig.Load().AllowLiveAccount));
    client.SetSink(sink);
    client.Start();
    client.SetQuote("SPY", true);
    client.SetQuote("NVDA", true);
    client.SetQuote("AEHL", true);

    var timer = Stopwatch.StartNew();
    while (client.State != IbkrState.Live && timer.Elapsed < TimeSpan.FromSeconds(15))
        await Task.Delay(50);
    Console.WriteLine($"live after {timer.ElapsedMilliseconds} ms, state {client.State}");
    Check(client.State == IbkrState.Live, "client goes live on a real quote");

    await Task.Delay(4000);
    foreach (var (symbol, q) in sink.Quotes)
        Console.WriteLine($"  quote {symbol}: {q.Bid}/{q.Ask} sizes {q.BidSize}/{q.AskSize}, {sink.QuoteCount.GetValueOrDefault(symbol)} updates");
    Check(sink.Quotes.ContainsKey("NVDA") && sink.Quotes["NVDA"].Ask >= sink.Quotes["NVDA"].Bid, "quotes arrive and make sense");

    // Depth on three symbols, then a fourth that must be refused and later admitted.
    client.SetDepth("SPY", true);
    client.SetDepth("NVDA", true);
    client.SetDepth("AEHL", true);
    await Task.Delay(1500);
    client.SetDepth("LABT", true);
    await Task.Delay(3000);

    foreach (var (symbol, d) in sink.Depth)
    {
        Console.WriteLine($"  depth {symbol}: {sink.DepthCount.GetValueOrDefault(symbol)} deliveries, {d.Bids} bids, {d.Asks} asks, venues {string.Join(",", d.Venues)}, top {d.BidTop} x {d.BidTopSize} / {d.AskTop} x {d.AskTopSize}");
        if (sink.Quotes.TryGetValue(symbol, out var q))
            Console.WriteLine($"        same moment's quote: {q.Bid} x {q.BidSize} / {q.Ask} x {q.AskSize}");
    }

    Check(sink.Depth.ContainsKey("SPY") && sink.Depth["SPY"].Bids > 1 && sink.Depth["SPY"].Venues.Count > 1, "smart depth is multi-row and multi-venue");
    // Another client on the same Gateway, like Quantower itself, can hold slots, so which symbols
    // get refused varies. What must hold is that releasing a granted one lets a refused one in.
    string[] depthSymbols = ["SPY", "NVDA", "AEHL", "LABT"];
    var refused = client.WaitingForSlot(IbkrClient.DepthFeed);
    Check(refused.Count > 0 && sink.Problems.Any(p => p.Contains("309")), $"depth requests past the limit are refused with 309 ({string.Join(",", refused)})");

    var released = depthSymbols.First(s => !refused.Contains(s));
    client.SetDepth(released, false);
    var slotClock = Stopwatch.StartNew();
    while (slotClock.Elapsed < TimeSpan.FromSeconds(30) && !refused.Any(s => sink.DepthCount.GetValueOrDefault(s) > 0))
        await Task.Delay(200);
    Check(refused.Any(s => sink.DepthCount.GetValueOrDefault(s) > 0), $"a refused symbol gets a book once a slot frees ({slotClock.Elapsed.TotalSeconds:F1} s)");

    // While a symbol still waits, the retries are requests too, so "sends nothing" can't be judged.
    void CheckQuiet(bool ok, string what)
    {
        if (client.WaitingForSlot(IbkrClient.DepthFeed).Count == 0)
            Check(ok, what);
        else
            Console.WriteLine($"SKIP  {what}: a symbol is still waiting for a slot held by another client");
    }

    // Chart-open churn: quote off and on again within milliseconds costs no requests.
    long before = client.RequestsSent;
    client.SetQuote("NVDA", false);
    client.SetQuote("NVDA", true);
    await Task.Delay(200);
    CheckQuiet(client.RequestsSent == before, "subscription churn sends nothing");

    // The canary stays on whatever the platform asks for.
    before = client.RequestsSent;
    client.SetQuote("SPY", false);
    await Task.Delay(200);
    CheckQuiet(client.RequestsSent == before, "canary stays subscribed when the platform drops it");

    // A symbol that doesn't exist: reported for that symbol, nothing else disturbed.
    client.SetQuote("ZZZZZZ", true);
    await Task.Delay(2500);
    Check(sink.Problems.Any(p => p.Contains("ZZZZZZ")), "a bad symbol is reported");
    Check(client.State == IbkrState.Live, "a bad symbol doesn't disturb the client");

    // Handover to a new vendor instance: what's still wanted must not be re-sent.
    client.SetQuote("ZZZZZZ", false);
    await Task.Delay(100);
    before = client.RequestsSent;
    client.BeginResync(TimeSpan.FromMilliseconds(600));
    client.SetQuote("NVDA", true);
    client.SetQuote("AEHL", true);
    foreach (var symbol in depthSymbols.Where(s => s != released))
        client.SetDepth(symbol, true);
    await Task.Delay(1200);
    CheckQuiet(client.RequestsSent == before, $"a vendor handover re-sends nothing ({client.RequestsSent - before} requests)");

    // Kill the socket and time the recovery.
    int nvdaAtDrop = sink.QuoteCount.GetValueOrDefault("NVDA");
    int depthAtDrop = sink.DepthCount.GetValueOrDefault("NVDA");
    var dropTimer = Stopwatch.StartNew();
    client.ForceReconnect("harness drop test");
    while (client.State == IbkrState.Live && dropTimer.Elapsed < TimeSpan.FromSeconds(3))
        await Task.Delay(5);
    while (client.State != IbkrState.Live && dropTimer.Elapsed < TimeSpan.FromSeconds(20))
        await Task.Delay(10);
    Console.WriteLine($"  back live after {dropTimer.ElapsedMilliseconds} ms");
    Check(client.State == IbkrState.Live, "reconnects by itself");
    await Task.Delay(3000);
    Check(sink.QuoteCount.GetValueOrDefault("NVDA") > nvdaAtDrop, "quotes resume after a reconnect");
    Check(sink.DepthCount.GetValueOrDefault("NVDA") > depthAtDrop, "depth resumes after a reconnect");
    Check(sink.States.Contains(IbkrState.Down), "the sink is told about the outage");

    await client.StopAsync();
    Check(client.State == IbkrState.Stopped, "stops cleanly");
    int afterStop = sink.QuoteCount.Values.Sum();
    await Task.Delay(800);
    Check(sink.QuoteCount.Values.Sum() == afterStop, "no data after stopping");

    // Quantower's reconnects: a new vendor taking over must not touch the Gateway connection,
    // and it must hear the current state of what it asks for straight away.
    var firstVendor = new IbkrTestSink();
    var sessionConfig = new IbkrConfig(true, "127.0.0.1", port, 81, IbkrConfig.Load().AllowLiveAccount);
    var session = IbkrSession.Attach(firstVendor, sessionConfig);
    session.SetQuote("NVDA", true);
    session.SetDepth("NVDA", true);
    timer.Restart();
    while (session.State != IbkrState.Live && timer.Elapsed < TimeSpan.FromSeconds(10))
        await Task.Delay(50);
    await Task.Delay(1500);
    Check(firstVendor.DepthCount.GetValueOrDefault("NVDA") > 0, "session delivers to its first vendor");

    IbkrSession.Detach(firstVendor);
    await Task.Delay(1000);
    var secondVendor = new IbkrTestSink();
    long sentBefore = session.RequestsSent;
    var sameSession = IbkrSession.Attach(secondVendor, sessionConfig);
    Check(ReferenceEquals(session, sameSession), "a new vendor gets the same connection");
    sameSession.SetDepth("NVDA", true);
    sameSession.SetQuote("NVDA", true);
    await Task.Delay(1000);
    Check(secondVendor.DepthCount.GetValueOrDefault("NVDA") > 0, "the new vendor sees the book straight away");
    await Task.Delay(2500);
    Check(sameSession.RequestsSent == sentBefore, $"the takeover sends nothing to Gateway ({sameSession.RequestsSent - sentBefore} requests)");
    Check(sameSession.State == IbkrState.Live, "the connection stays live through a takeover");

    IbkrSession.Detach(secondVendor);
    await Task.Delay(11000);
    Check(sameSession.State == IbkrState.Stopped, "the connection closes when nobody comes back");

    // Gateway not running: must retry quietly, never throw, and stop cleanly.
    var absentSink = new IbkrTestSink();
    var absent = new IbkrClient(new IbkrConfig(true, "127.0.0.1", 4999, 80, false));
    absent.SetSink(absentSink);
    absent.Start();
    absent.SetQuote("SPY", true);
    await Task.Delay(2500);
    Check(absent.State == IbkrState.Down, $"reports down when Gateway isn't there (state {absent.State})");
    await absent.StopAsync();
    Check(absent.State == IbkrState.Stopped, "stops cleanly while retrying");
}

// IBKR's tape in each mode, the slot limit, and how the prints really arrive. Market data only.
async Task RunIbkrTape(int port, int seconds, string[] symbols)
{
    Check(!IbkrClient.AllowedRequests.Contains(3) && !IbkrClient.AllowedRequests.Contains(4), "order messages (place 3, cancel 4) aren't sendable");

    var sink = new IbkrTestSink();
    var client = new IbkrClient(new IbkrConfig(true, "127.0.0.1", port, 83, IbkrConfig.Load().AllowLiveAccount));
    Check(client.TapeMode == TapeMode.Ibkr, "the default tape is IBKR's whole tape");
    client.SetSink(sink);
    client.Start();
    foreach (var symbol in symbols)
    {
        client.SetTape(symbol, true);
        client.SetQuote(symbol, true);
    }

    await Task.Delay(seconds * 1000);

    foreach (var symbol in symbols)
    {
        var name = IbkrClient.ToIbkrSymbol(symbol);
        var prints = sink.Prints.GetValueOrDefault(name) ?? [];
        var shares = client.TapeShares(symbol);
        Console.WriteLine($"{symbol}: {prints.Count} prints, {prints.Sum(p => p.Size):N0} shares; off-market hidden {shares.OffMarket:N0} shares; past-limit hidden {shares.PastLimit:N0} shares; venues {string.Join(" ", prints.GroupBy(p => p.Venue).OrderByDescending(g => g.Count()).Select(g => $"{g.Key}:{g.Count()}"))}");
        var batches = prints.Select(p => p.ArrivalTicks).Distinct().Order().ToList();
        if (batches.Count > 1)
        {
            var gaps = batches.Zip(batches.Skip(1), (a, b) => (b - a) / (double)TimeSpan.TicksPerMillisecond).Order().ToList();
            Console.WriteLine($"  {batches.Count} deliveries; gap ms p50 {gaps[gaps.Count / 2]:F0}, p99 {gaps[(int)(gaps.Count * 0.99)]:F0}, max {gaps[^1]:F0}");
        }
    }

    var waiting = client.WaitingForSlot(IbkrClient.TapeFeed);
    Console.WriteLine($"waiting for a slot: {string.Join(",", waiting)}");
    foreach (var problem in sink.Problems)
        Console.WriteLine($"problem: {problem}");

    if (symbols.Length > 5)
    {
        Check(waiting.Count == symbols.Length - 5, "tick-by-tick has 5 slots, and the rest wait");
        client.SetTape(symbols[0], false);
        await Task.Delay(4000);
        Check(client.WaitingForSlot(IbkrClient.TapeFeed).Count == waiting.Count - 1, "a waiting symbol gets a slot once one frees");
    }

    long before = client.RequestsSent;
    client.SetTape(symbols[^1], false);
    client.SetTape(symbols[^1], true);
    await Task.Delay(200);
    Check(client.RequestsSent == before, "tape subscription churn sends nothing");
    await client.StopAsync();

    var off = new IbkrClient(new IbkrConfig(true, "127.0.0.1", port, 84, IbkrConfig.Load().AllowLiveAccount, 50, TapeMode.Tastytrade));
    off.SetSink(new IbkrTestSink());
    off.Start();
    off.SetTape("SPY", true);
    await Task.Delay(1500);
    Check(off.TapeShares("SPY") == default, "tastytrade mode takes no tick-by-tick slot");
    await off.StopAsync();
}

// How many depth slots are really free, and how long a freed one takes to come back.
async Task RunIbkrSlots(int port, string[] symbols)
{
    // "burst" as the first symbol asks for them all at once, as a connect or a reconnect does.
    bool burst = symbols[0] == "burst";
    if (burst)
        symbols = symbols[1..];

    var sink = new IbkrTestSink();
    var client = new IbkrClient(new IbkrConfig(true, "127.0.0.1", port, 85, IbkrConfig.Load().AllowLiveAccount));
    client.SetSink(sink);
    client.Start();
    await Task.Delay(1500);
    foreach (var symbol in symbols)
    {
        client.SetDepth(symbol, true);
        if (!burst)
            await Task.Delay(400);
    }

    await Task.Delay(2500);
    var waiting = client.WaitingForSlot(IbkrClient.DepthFeed);
    var granted = symbols.Where(s => !waiting.Contains(s)).ToList();
    Console.WriteLine($"granted {granted.Count}: {string.Join(",", granted)}; refused {waiting.Count}: {string.Join(",", waiting)}");
    if (waiting.Count > 0 && granted.Count > 0)
    {
        // A retry in flight looks like "not waiting" until its refusal comes back, so only a
        // delivered book proves a slot was really given.
        bool GotBook() => waiting.Any(s => sink.DepthCount.GetValueOrDefault(s) > 0);
        var clock = Stopwatch.StartNew();
        client.SetDepth(granted[0], false);
        while (clock.Elapsed < TimeSpan.FromSeconds(90) && !GotBook())
            await Task.Delay(200);
        Console.WriteLine(GotBook()
            ? $"cancelled {granted[0]}: first book for a waiting symbol after {clock.Elapsed.TotalSeconds:F1} s"
            : $"cancelled {granted[0]}: no book for any waiting symbol after {clock.Elapsed.TotalSeconds:F1} s");
    }

    await client.StopAsync();
}

// Switching a DOM's symbol with every slot in use, through the plugin's client. Takes at least 5
// symbols: the first 3 are held, and each round swaps one for the next spare.
async Task RunIbkrSwitch(int port, string[] symbols)
{
    // A number as the first symbol says how many to hold, for when another client has the other slots.
    int holdCount = 3;
    if (int.TryParse(symbols[0], out int asked))
    {
        holdCount = asked;
        symbols = symbols[1..];
    }

    var sink = new IbkrTestSink();
    var client = new IbkrClient(new IbkrConfig(true, "127.0.0.1", port, 86, IbkrConfig.Load().AllowLiveAccount));
    client.SetSink(sink);
    client.Start();
    await Task.Delay(1500);

    var held = symbols.Take(holdCount).ToList();
    foreach (var symbol in held)
    {
        client.SetDepth(symbol, true);
        await Task.Delay(1000);
    }

    Check(held.All(s => sink.DepthCount.GetValueOrDefault(s) > 0), $"{holdCount} slots held: {string.Join(",", held)}");
    var spare = new Queue<string>(symbols.Skip(holdCount));

    async Task<double> Swap(string from, string to, TimeSpan offAfterOn)
    {
        int before = sink.DepthCount.GetValueOrDefault(to);
        var clock = Stopwatch.StartNew();
        client.SetDepth(to, true);
        if (offAfterOn > TimeSpan.Zero)
            await Task.Delay(offAfterOn);
        client.SetDepth(from, false);
        while (clock.Elapsed < TimeSpan.FromSeconds(20) && sink.DepthCount.GetValueOrDefault(to) == before)
            await Task.Delay(10);
        return sink.DepthCount.GetValueOrDefault(to) > before ? clock.Elapsed.TotalMilliseconds : double.NaN;
    }

    for (int round = 0; round < 6; round++)
    {
        // Quantower sends both changes within a millisecond. The late case is the same switch with
        // the new symbol's request reaching Gateway while every slot is still taken.
        var delay = round % 2 == 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(300);
        int slot = round % held.Count;
        var (from, to) = (held[slot], spare.Dequeue());
        int refusalsBefore = sink.Problems.Count(p => p.Contains("309"));
        double ms = await Swap(from, to, delay);
        int refusals = sink.Problems.Count(p => p.Contains("309")) - refusalsBefore;
        Console.WriteLine($"  round {round}: {from} -> {to}, off {delay.TotalMilliseconds:F0} ms after on: first book {ms:F0} ms, refusals {refusals}");
        Check(!double.IsNaN(ms), $"{to} gets a book after replacing {from}");
        held[slot] = to;
        spare.Enqueue(from);
        await Task.Delay(1500);
    }

    await client.StopAsync();
}

// TimeAndSale by contract, fromTime unit and lookback, with Candle as the control because its history
// is known to work. One channel per case, one at a time, on one socket. Prints no secrets.
async Task RunTnsMatrix(string symbol, int secondsEach, bool delayedEndpoint)
{
    using var client = api();
    var token = await client.GetQuoteTokenAsync(CancellationToken.None);
    var url = delayedEndpoint ? token.Url.Replace("/realtime", "/delayed", StringComparison.Ordinal) : token.Url;
    Console.WriteLine($"level={token.Level} endpoint={url[(url.LastIndexOf('/') + 1)..]} symbol={symbol} {secondsEach}s per case, run at {DateTime.Now:HH:mm:ss} local");

    using var ws = new ClientWebSocket();
    await ws.ConnectAsync(new Uri(url), CancellationToken.None);
    var sendGate = new SemaphoreSlim(1, 1);
    async Task Send(JsonObject message)
    {
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
        await sendGate.WaitAsync();
        try
        {
            await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
        }
        finally
        {
            sendGate.Release();
        }
    }

    var authorized = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var opened = new ConcurrentDictionary<int, TaskCompletionSource>();
    var configured = new ConcurrentDictionary<int, TaskCompletionSource>();
    var layouts = new ConcurrentDictionary<(int Channel, string Event), string[]>();
    var results = new ConcurrentDictionary<int, TnsCase>();
    var serverMessages = new ConcurrentBag<string>();
    bool authSent = false;
    using var stop = new CancellationTokenSource();

    void OnData(int channel, JsonElement data, double arrivalMs)
    {
        if (!results.TryGetValue(channel, out var result) || data.ValueKind != JsonValueKind.Array)
            return;
        for (int i = 0; i + 1 < data.GetArrayLength(); i += 2)
        {
            var eventName = data[i].GetString();
            if (!layouts.TryGetValue((channel, eventName), out var fields))
                continue;
            var values = data[i + 1];
            int iTime = Array.IndexOf(fields, "time");
            int iFlags = Array.IndexOf(fields, "eventFlags");
            int iCode = Array.IndexOf(fields, "exchangeCode");
            for (int row = 0; (row + 1) * fields.Length <= values.GetArrayLength(); row++)
            {
                result.Rows++;
                if (result.FirstRowMs == 0)
                    result.FirstRowMs = arrivalMs;
                if (iFlags >= 0 && values[(row * fields.Length) + iFlags].ValueKind == JsonValueKind.Number)
                    result.Flags |= values[(row * fields.Length) + iFlags].GetInt32();
                if (iCode >= 0)
                    result.Codes.Add(values[(row * fields.Length) + iCode].ToString());
                if (iTime >= 0 && values[(row * fields.Length) + iTime].ValueKind == JsonValueKind.Number)
                {
                    double time = values[(row * fields.Length) + iTime].GetDouble();
                    if (time <= 0)
                        continue;
                    result.MinTime = Math.Min(result.MinTime, time);
                    result.MaxTime = Math.Max(result.MaxTime, time);
                    if (arrivalMs - time < 30000)
                        result.LiveRows++;
                    else
                        result.OlderRows++;
                }
            }
        }
    }

    var reader = Task.Run(async () =>
    {
        var buffer = new byte[1 << 20];
        var message = new MemoryStream();
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                message.SetLength(0);
                ValueWebSocketReceiveResult received;
                do
                {
                    received = await ws.ReceiveAsync(buffer.AsMemory(), stop.Token);
                    message.Write(buffer, 0, received.Count);
                } while (!received.EndOfMessage);

                double arrivalMs = DateTime.UtcNow.Subtract(DateTime.UnixEpoch).TotalMilliseconds;
                if (received.MessageType == WebSocketMessageType.Close)
                    break;

                using var doc = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
                var root = doc.RootElement;
                var type = root.GetProperty("type").GetString();
                int channel = root.TryGetProperty("channel", out var channelElement) ? channelElement.GetInt32() : 0;
                switch (type)
                {
                    case "AUTH_STATE":
                        var state = root.GetProperty("state").GetString();
                        if (state == "AUTHORIZED")
                        {
                            authorized.TrySetResult(true);
                        }
                        else if (authSent)
                        {
                            authorized.TrySetResult(false);
                        }
                        else
                        {
                            authSent = true;
                            await Send(new JsonObject { ["type"] = "AUTH", ["channel"] = 0, ["token"] = token.Token });
                        }

                        break;
                    case "CHANNEL_OPENED":
                        if (opened.TryGetValue(channel, out var openedSignal))
                            openedSignal.TrySetResult();
                        break;
                    case "FEED_CONFIG":
                        if (root.TryGetProperty("eventFields", out var eventFields) && eventFields.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var entry in eventFields.EnumerateObject())
                                layouts[(channel, entry.Name)] = entry.Value.EnumerateArray().Select(c => c.GetString()).ToArray();
                        }

                        if (configured.TryGetValue(channel, out var configuredSignal))
                            configuredSignal.TrySetResult();
                        break;
                    case "FEED_DATA":
                        OnData(channel, root.GetProperty("data"), arrivalMs);
                        break;
                    case "KEEPALIVE":
                    case "SETUP":
                    case "CHANNEL_CLOSED":
                        break;
                    default:
                        var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                        serverMessages.Add(Log.Scrub(text.Length > 300 ? text[..300] : text));
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException ex)
        {
            Console.WriteLine($"socket error: {ex.Message}");
        }
    });

    var keepalive = Task.Run(async () =>
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), stop.Token);
                await Send(new JsonObject { ["type"] = "KEEPALIVE", ["channel"] = 0 });
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
        {
        }
    });

    await Send(new JsonObject { ["type"] = "SETUP", ["channel"] = 0, ["version"] = "0.1-ScalpFeed/0.2.0", ["keepaliveTimeout"] = 60, ["acceptKeepaliveTimeout"] = 60 });
    if (!await authorized.Task.WaitAsync(TimeSpan.FromSeconds(10)))
    {
        Console.WriteLine("this endpoint refused the token, stopping without another try");
        stop.Cancel();
        return;
    }

    string Et(double ms) => ms is double.MaxValue or double.MinValue ? "-" : DateTimeOffset.FromUnixTimeMilliseconds((long)ms).ToOffset(TimeSpan.FromHours(-5)).ToString("MM-dd HH:mm:ss");

    int nextChannel = 1;
    async Task RunCase(string eventType, string subscribeSymbol, string contract, string label, Func<long, long?> fromTime)
    {
        int channel = nextChannel;
        nextChannel += 2;
        opened[channel] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        configured[channel] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = results[channel] = new TnsCase();

        await Send(new JsonObject { ["type"] = "CHANNEL_REQUEST", ["channel"] = channel, ["service"] = "FEED", ["parameters"] = new JsonObject { ["contract"] = contract } });
        await opened[channel].Task.WaitAsync(TimeSpan.FromSeconds(10));
        var accept = new JsonObject
        {
            ["TimeAndSale"] = new JsonArray("eventType", "eventSymbol", "eventFlags", "index", "time", "sequence", "exchangeCode", "price", "size", "validTick", "type"),
            ["Candle"] = new JsonArray("eventType", "eventSymbol", "eventFlags", "index", "time", "count", "open", "close", "volume")
        };
        await Send(new JsonObject { ["type"] = "FEED_SETUP", ["channel"] = channel, ["acceptAggregationPeriod"] = 0, ["acceptDataFormat"] = "COMPACT", ["acceptEventFields"] = accept });
        await configured[channel].Task.WaitAsync(TimeSpan.FromSeconds(10));

        var entry = new JsonObject { ["type"] = eventType, ["symbol"] = subscribeSymbol };
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (fromTime(nowMs) is { } from)
            entry["fromTime"] = from;
        double startMs = nowMs;
        await Send(new JsonObject { ["type"] = "FEED_SUBSCRIPTION", ["channel"] = channel, ["reset"] = true, ["add"] = new JsonArray(entry) });
        await Task.Delay(TimeSpan.FromSeconds(secondsEach));
        await Send(new JsonObject { ["type"] = "CHANNEL_CANCEL", ["channel"] = channel });
        await Task.Delay(150);

        string first = result.FirstRowMs == 0 ? "-" : $"{result.FirstRowMs - startMs:F0}ms";
        Console.WriteLine($"{eventType,-11} {contract,-8} {label,-12} rows {result.Rows,6} (live {result.LiveRows,5}, older {result.OlderRows,6})  first {first,8}  times {Et(result.MinTime)} .. {Et(result.MaxTime)} ET  flags 0x{result.Flags:X2}  codes {string.Join("", result.Codes)}");
    }

    foreach (var contract in new[] { "AUTO", "STREAM", "HISTORY" })
    {
        await RunCase("TimeAndSale", symbol, contract, "none", _ => null);
        foreach (var (name, seconds) in new[] { ("30 s", 30L), ("5 min", 300L), ("1 h", 3600L), ("6 h", 21600L) })
        {
            await RunCase("TimeAndSale", symbol, contract, $"{name} ms", now => now - (seconds * 1000));
            await RunCase("TimeAndSale", symbol, contract, $"{name} sec", now => (now / 1000) - seconds);
        }
    }

    Console.WriteLine("--- Candle, the control");
    foreach (var contract in new[] { "AUTO", "HISTORY" })
    {
        await RunCase("Candle", symbol + "{=1m}", contract, "1 h ms", now => now - 3600000);
        await RunCase("Candle", symbol + "{=1m}", contract, "1 h sec", now => (now / 1000) - 3600);
    }

    foreach (var line in serverMessages.Distinct())
        Console.WriteLine($"server said: {line}");

    stop.Cancel();
}

// A Connect whose first attempt fails, as after a wake from standby when DNS isn't back yet.
// The retry succeeds, so the wait must see that instead of running out its time.
async Task RunConnectRetry()
{
    using var client = api();
    int attempts = 0;
    async Task<QuoteToken> GetToken(bool force, CancellationToken ct)
    {
        if (Interlocked.Increment(ref attempts) == 1)
            throw new HttpRequestException("No such host is known (simulated)");
        return await client.GetQuoteTokenAsync(ct);
    }

    var fields = new Dictionary<string, string[]> { ["Quote"] = ["eventType", "eventSymbol", "bidPrice", "askPrice"] };
    var link = new DxLinkLink("connectretry", GetToken, fields, new CountingSink());
    link.Start();

    var clock = Stopwatch.StartNew();
    bool ready = await link.WaitReadyAsync(TimeSpan.FromSeconds(12), CancellationToken.None);
    Console.WriteLine($"wait returned {ready} after {clock.ElapsedMilliseconds} ms; link state {link.State}, attempts {attempts}");
    Check(link.State == LinkState.Ready, "the link itself came up on the retry");
    Check(ready, "the wait sees a retry that succeeds");
    Check(clock.Elapsed < TimeSpan.FromSeconds(5), "the wait ends when the link is ready, not at its timeout");
    await link.StopAsync();
}

// A quote token tastytrade no longer accepts, against a stand-in DXLink server. From 2026-11-19 20:26 tastytrade
// answered the token's AUTH with ERROR UNAUTHORIZED and closed the socket, and the link offered the same token for
// ten hours. Either way of refusing it has to bring a freshly minted one.
async Task RunTokenRefused()
{
    foreach (bool asError in new[] { true, false })
    {
        string how = asError ? "ERROR UNAUTHORIZED, then a closed socket" : "AUTH_STATE UNAUTHORIZED after the AUTH";
        int port;
        {
            var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            probe.Start();
            port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
        }

        var listener = new System.Net.HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        var offered = new ConcurrentQueue<string>();
        var server = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                System.Net.HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync();
                }
                catch (Exception ex) when (ex is System.Net.HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    break;
                }

                _ = Task.Run(() => FakeDxLink(context, asError, offered));
            }
        });

        var forced = new ConcurrentQueue<bool>();
        Task<QuoteToken> Token(bool forceNew, CancellationToken ct)
        {
            // Unless asked for a new one, the token in hand: the dead one, as the plugin kept doing.
            forced.Enqueue(forceNew);
            return Task.FromResult(new QuoteToken(forceNew ? "fresh" : "dead", $"ws://localhost:{port}/", "api", DateTime.UtcNow));
        }

        var fields = new Dictionary<string, string[]> { ["Quote"] = ["eventType", "eventSymbol", "bidPrice", "askPrice"] };
        var link = new DxLinkLink("tokenrefused", Token, fields, new CountingSink());
        var clock = Stopwatch.StartNew();
        link.Start();
        bool ready = await link.WaitReadyAsync(TimeSpan.FromSeconds(8), CancellationToken.None);
        long ms = clock.ElapsedMilliseconds;
        await link.StopAsync();
        listener.Stop();
        listener.Close();
        await server;

        Console.WriteLine($"{how}: ready={ready} after {ms} ms, tokens offered [{string.Join(", ", offered)}], forceNew asked [{string.Join(", ", forced)}]");
        Check(ready && ms < 3000, $"{how}: the link is back within a few seconds");
        Check(offered.SequenceEqual(["dead", "fresh"]), $"{how}: it offers the dead token once, then a fresh one");
        Check(forced.SequenceEqual([false, true]), $"{how}: it asks for a new token after the refusal, not the same one again");
    }
}

// The DXLink handshake, as tastytrade's server plays it, for one connection: any token but "fresh" is refused.
async Task FakeDxLink(System.Net.HttpListenerContext context, bool refuseWithError, ConcurrentQueue<string> offered)
{
    System.Net.WebSockets.WebSocket ws = null;
    try
    {
        ws = (await context.AcceptWebSocketAsync(null)).WebSocket;
        var buffer = new byte[64 * 1024];
        Task Send(string json) => ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);
        while (ws.State == WebSocketState.Open)
        {
            var received = await ws.ReceiveAsync(buffer, CancellationToken.None);
            if (received.MessageType == WebSocketMessageType.Close)
                break;

            using var message = JsonDocument.Parse(buffer.AsMemory(0, received.Count));
            var root = message.RootElement;
            switch (root.GetProperty("type").GetString())
            {
                case "SETUP":
                    await Send("""{"type":"SETUP","channel":0,"keepaliveTimeout":60,"acceptKeepaliveTimeout":60,"version":"stand-in"}""");
                    await Send("""{"type":"AUTH_STATE","channel":0,"state":"UNAUTHORIZED"}""");
                    break;
                case "AUTH":
                    string token = root.GetProperty("token").GetString();
                    offered.Enqueue(token);
                    if (token == "fresh")
                    {
                        await Send("""{"type":"AUTH_STATE","channel":0,"state":"AUTHORIZED","userId":"stand-in"}""");
                    }
                    else if (refuseWithError)
                    {
                        await Send("""{"type":"ERROR","channel":0,"error":"UNAUTHORIZED","message":"Authentication failed"}""");
                        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Bye", CancellationToken.None);
                    }
                    else
                    {
                        await Send("""{"type":"AUTH_STATE","channel":0,"state":"UNAUTHORIZED"}""");
                    }

                    break;
                case "CHANNEL_REQUEST":
                    await Send("""{"type":"CHANNEL_OPENED","channel":1,"service":"FEED","parameters":{"contract":"AUTO"}}""");
                    break;
                case "FEED_SETUP":
                    await Send("""{"type":"FEED_CONFIG","channel":1,"dataFormat":"COMPACT","aggregationPeriod":0,"eventFields":{"Quote":["eventType","eventSymbol","bidPrice","askPrice"]}}""");
                    break;
            }
        }
    }
    catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException or System.Net.HttpListenerException)
    {
        // The client hung up, or the test is over.
    }
    finally
    {
        ws?.Dispose();
    }
}

// Rejected credentials: asked once, then not again, because too many failures can block the IP.
async Task RunRefusedCredentials()
{
    var path = Path.Combine(Path.GetTempPath(), "scalpfeed-refused-test.json");
    await File.WriteAllTextAsync(path, """{"client_id":"junk","client_secret":"junk","refresh_token":"junk-test-token"}""");
    try
    {
        async Task<(string Message, long Ms)> Attempt()
        {
            var timer = Stopwatch.StartNew();
            using var client = new TastytradeApi(path);
            try
            {
                await client.GetQuoteTokenAsync(default);
                return ("no error", timer.ElapsedMilliseconds);
            }
            catch (TastytradeApiException ex)
            {
                return (ex.Message, timer.ElapsedMilliseconds);
            }
        }

        var first = await Attempt();
        Console.WriteLine($"first:  {first.Ms} ms: {first.Message[..Math.Min(90, first.Message.Length)]}");
        var second = await Attempt();
        Console.WriteLine($"second: {second.Ms} ms: {second.Message[..Math.Min(90, second.Message.Length)]}");
        Check(first.Message.Contains("OAuth token request returned 4", StringComparison.Ordinal), "the first attempt reaches tastytrade and is refused");
        Check(second.Message.Contains("not trying again", StringComparison.Ordinal) && second.Ms < 50, "the next attempt doesn't reach tastytrade");
    }
    finally
    {
        File.Delete(path);
    }
}

// The paper account's own orders, which IBKR's paper simulator puts in the depth, left out of what Quantower gets
// (OwnOrderRows), on cases like those in the recordings to 2026-12-07.
void RunOwnOrders()
{
    long start = new DateTime(2026, 12, 7, 15, 0, 0, DateTimeKind.Utc).Ticks;
    long T(double ms) => start + (long)(ms * TimeSpan.TicksPerMillisecond);
    string Book(List<IbkrDepthRow> rows) => string.Join(" ", rows.Select(r => $"{r.Price}:{r.Size}:{r.Venue}"));
    var bidsOut = new List<IbkrDepthRow>();
    var asksOut = new List<IbkrDepthRow>();
    var none = new List<OwnOrderRows.Order>();

    // A paper buy of 4,321 shares comes as a NASDAQ row of 432,100.
    var paper = new OwnOrderRows();
    var paperBids = new List<IbkrDepthRow> { new(0.1457, 432_100, "NASDAQ"), new(0.1456, 5000, "NSDQ") };
    var paperAsks = new List<IbkrDepthRow> { new(0.1458, 2000, "ARCA") };
    paper.Filter(T(0), paperBids, paperAsks, [new(1, true, 4321, 0.1457)], bidsOut, asksOut);
    Check(Book(bidsOut) == "0.1456:5000:NSDQ" && paper.PaperRowsLeftOut == 1, $"a NASDAQ row, the paper order's own, is left out ({Book(bidsOut)})");
    Check(Book(asksOut) == "0.1458:2000:ARCA", "and the other side is untouched");
    paper.Filter(T(10), paperBids, paperAsks, none, bidsOut, asksOut);
    Check(Book(bidsOut) == "0.1456:5000:NSDQ", "whether or not the order is known: Nasdaq's real book is NSDQ");
    var small = new OwnOrderRows();
    small.Filter(T(0), [new(3.21, 500, "NASDAQ"), new(3.20, 1200, "NSDQ")], [new(3.25, 900, "BATS")], none, bidsOut, asksOut);
    Check(Book(bidsOut) == "3.2:1200:NSDQ", "5 shares left of an order, a NASDAQ row of 500, are gone too");

    // After hours, a sell of 13,137 shares at 0.2115 goes into MEMX's ask there, MEMX's own 11,004 comes back on top,
    // and the row falls by the 520 the order then fills.
    var memx = new OwnOrderRows();
    var memxBids = new List<IbkrDepthRow> { new(0.2110, 3000, "NSDQ") };
    List<IbkrDepthRow> MemxAsks(double memx) => memx > 0 ? [new(0.2115, memx, "MEMX"), new(0.2120, 500, "NSDQ")] : [new(0.2120, 500, "NSDQ")];
    var sell = new OwnOrderRows.Order(2, false, 13137, 0.2115);
    memx.Filter(T(0), memxBids, MemxAsks(0), none, bidsOut, asksOut);
    memx.Filter(T(5), memxBids, MemxAsks(0), [sell], bidsOut, asksOut);
    memx.Filter(T(36), memxBids, MemxAsks(13137), [sell], bidsOut, asksOut);
    Check(Book(asksOut) == "0.212:500:NSDQ" && memx.Found.Count == 1, $"a real venue's row grown by exactly the order's shares just after it went in loses them ({Book(asksOut)})");
    memx.Filter(T(823), memxBids, MemxAsks(24141), [sell], bidsOut, asksOut);
    Check(Book(asksOut) == "0.2115:11004:MEMX 0.212:500:NSDQ", $"MEMX's own 11,004 joining it there still shows ({Book(asksOut)})");
    memx.Filter(T(1752), memxBids, MemxAsks(23621), [sell with { Open = 12617 }], bidsOut, asksOut);
    Check(Book(asksOut) == "0.2115:11004:MEMX 0.212:500:NSDQ", $"as the order fills, it and the row fall together ({Book(asksOut)})");
    memx.Filter(T(1800), memxBids, MemxAsks(23001), [sell with { Open = 12617 }], bidsOut, asksOut);
    Check(Book(asksOut) == "0.2115:10384:MEMX 0.212:500:NSDQ", "a fill the depth shows before the order's status does takes a moment from the venue's own");
    memx.Filter(T(2024), memxBids, MemxAsks(6840), none, bidsOut, asksOut);
    Check(Book(asksOut) == "0.2115:6840:MEMX 0.212:500:NSDQ", "once it's done, the row shows whole again");

    var early = new OwnOrderRows();
    early.Filter(T(0), memxBids, MemxAsks(0), none, bidsOut, asksOut);
    early.Filter(T(30), memxBids, MemxAsks(13137), none, bidsOut, asksOut);
    Check(Book(asksOut) == "0.2115:13137:MEMX 0.212:500:NSDQ", "until the order is known here, the row shows");
    early.Filter(T(60), memxBids, MemxAsks(13137), [sell], bidsOut, asksOut);
    Check(Book(asksOut) == "0.212:500:NSDQ", "and once it is, the growth just before it still finds it (they come over different connections)");

    // Premarket, a buy limited at 1.57 that IBKR caps comes as 195 more on ARCA's 1.53 bid.
    List<IbkrDepthRow> CappedBids(double arca) => arca > 0 ? [new(1.53, arca, "ARCA"), new(1.52, 800, "NSDQ")] : [new(1.52, 800, "NSDQ")];
    var cappedAsks = new List<IbkrDepthRow> { new(1.55, 300, "NSDQ") };
    var buy = new OwnOrderRows.Order(3, true, 195, 1.57);
    var capped = new OwnOrderRows();
    capped.Filter(T(0), CappedBids(400), cappedAsks, none, bidsOut, asksOut);
    capped.Filter(T(30), CappedBids(595), cappedAsks, [buy], bidsOut, asksOut);
    Check(Book(bidsOut) == "1.53:400:ARCA 1.52:800:NSDQ", $"at a price IBKR capped it to, short of its limit, too ({Book(bidsOut)})");
    capped.Filter(T(200), CappedBids(0), cappedAsks, [buy], bidsOut, asksOut);
    capped.Filter(T(2600), CappedBids(195), cappedAsks, [buy], bidsOut, asksOut);
    Check(Book(bidsOut) == "1.53:195:ARCA 1.52:800:NSDQ", "a found order whose row goes is let go, so what later stands there shows");

    foreach (var (order, why) in new[]
    {
        (new OwnOrderRows.Order(7, true, 196, 1.57), "a row grown by some other number of shares"),
        (new OwnOrderRows.Order(8, true, 195, 1.50), "one past a buy's limit, where the order can't rest"),
        (new OwnOrderRows.Order(9, false, 195, 1.50), "one on the other side from the order"),
    })
    {
        var book = new OwnOrderRows();
        book.Filter(T(0), CappedBids(400), cappedAsks, none, bidsOut, asksOut);
        book.Filter(T(30), CappedBids(595), cappedAsks, [order], bidsOut, asksOut);
        Check(Book(bidsOut) == "1.53:595:ARCA 1.52:800:NSDQ", $"not taken: {why}");
    }

    var late = new OwnOrderRows();
    late.Filter(T(0), CappedBids(400), cappedAsks, [buy], bidsOut, asksOut);
    late.Filter(T(2500), CappedBids(595), cappedAsks, [buy], bidsOut, asksOut);
    Check(Book(bidsOut) == "1.53:595:ARCA 1.52:800:NSDQ", "nor growth over 2 s after the order was first seen working");

    var before = new OwnOrderRows();
    before.Filter(T(0), CappedBids(400), cappedAsks, none, bidsOut, asksOut);
    before.Filter(T(30), CappedBids(595), cappedAsks, none, bidsOut, asksOut);
    before.Filter(T(400), CappedBids(595), cappedAsks, [buy], bidsOut, asksOut);
    Check(Book(bidsOut) == "1.53:595:ARCA 1.52:800:NSDQ", "nor growth more than 0.3 s before the order was seen working");

    var roundLot = new OwnOrderRows();
    roundLot.Filter(T(0), CappedBids(400), cappedAsks, none, bidsOut, asksOut);
    roundLot.Filter(T(30), CappedBids(600), cappedAsks, [buy with { Open = 200 }], bidsOut, asksOut);
    Check(Book(bidsOut) == "1.53:600:ARCA 1.52:800:NSDQ", "an order of a round number of hundreds isn't looked for in a venue's row: real ones come all the time");
    roundLot.Filter(T(60), [new(1.53, 20_000, "NASDAQ"), .. CappedBids(600)], cappedAsks, [buy with { Open = 200 }], bidsOut, asksOut);
    Check(Book(bidsOut) == "1.53:600:ARCA 1.52:800:NSDQ", "though its NASDAQ row still goes");

    var rest = new OwnOrderRows();
    rest.Filter(T(0), CappedBids(400), cappedAsks, [buy], bidsOut, asksOut);
    rest.Filter(T(3000), CappedBids(400), cappedAsks, [buy with { Open = 95 }], bidsOut, asksOut);
    rest.Filter(T(3040), CappedBids(495), cappedAsks, [buy with { Open = 95 }], bidsOut, asksOut);
    Check(Book(bidsOut) == "1.53:400:ARCA 1.52:800:NSDQ" && rest.Found.Count == 1,
        $"what's left after a fill, resting later, is looked for again from the fill ({Book(bidsOut)})");
}

// What the tape's filter does to each kind of print, then what it does to real recordings.
void RunPrintFilter(string[] captures)
{
    var fields = new Dictionary<string, string[]>
    {
        ["TimeAndSale"] = ["eventType", "eventSymbol", "eventFlags", "index", "time", "exchangeCode", "price", "size", "bidPrice", "askPrice", "aggressorSide", "extendedTradingHours", "validTick", "type", "exchangeSaleConditions"]
    };

    bool Shows(string conditions, bool valid, double price, double bid, double ask, double last)
    {
        static string Num(double v) => double.IsNaN(v) ? "\"NaN\"" : v.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var sink = new PrintReplaySink(last);
        var frame = $"{{\"type\":\"FEED_DATA\",\"channel\":1,\"data\":[\"TimeAndSale\",[\"TimeAndSale\",\"X\",0,1,1000,\"Q\",{Num(price)},10,{Num(bid)},{Num(ask)},\"UNDEFINED\",false,{(valid ? "true" : "false")},\"NEW\",\"{conditions}\"]]}}";
        new FeedFrameParser(fields).TryParseData(Encoding.UTF8.GetBytes(frame), sink, 0);
        return sink.Counts.Values.Sum(c => c.Valid + c.OddLots) == 1;
    }

    Check(Shows("@   ", true, 10, 9.99, 10.01, double.NaN), "a valid print shows");
    Check(Shows("@  o", false, 16.50, 16.33, 16.54, double.NaN), "a normal odd lot shows");
    Check(Shows("@F o", false, 16.50, 16.33, 16.54, double.NaN), "an intermarket sweep odd lot shows");
    Check(Shows("@ To", false, 16.50, 16.33, 16.54, double.NaN), "an extended-hours odd lot shows");
    Check(Shows("@FTo", false, 16.50, 16.33, 16.54, double.NaN), "an extended-hours sweep odd lot shows");
    foreach (var offMarket in new[] { "@4 o", "@7 o", "@  W", "@4 W", "@7 V", "C  o", "@4 P", "@   " })
        Check(!Shows(offMarket, false, 16.50, 16.33, 16.54, double.NaN), $"an invalid '{offMarket}' print stays hidden");

    // IBKR's off-market codes, at tastytrade's four positions. None of these has been seen marked valid.
    foreach (var offMarket in new[] { "C   ", "N   ", "R   ", "@4  ", "@7  ", "@ U ", "@ UX", "@  W", "@  P", "@  V", "@  Z" })
        Check(!Shows(offMarket, true, 10, 9.99, 10.01, double.NaN), $"a '{offMarket}' print stays hidden even marked valid, as IBKR's tape hides it");
    foreach (var offMarket in new[] { "@ Uo", "@  z", "@  w", "N  o" })
        Check(!Shows(offMarket, false, 10, 9.99, 10.01, double.NaN), $"and so does a '{offMarket}' odd lot");
    Check(Shows("@  L", true, 10, 9.99, 10.01, double.NaN) && Shows("@  B", true, 10, 9.99, 10.01, double.NaN),
        "Sold Last and a bunched trade still show: regular sales in this layout, and IBKR's list keeps L too");
    Check(Shows("@5 X", true, 10, 9.99, 10.01, double.NaN), "a reopening round lot still shows");
    Check(Shows("@O X", true, 10, 9.99, 10.01, double.NaN), "and so does an opening cross");
    Check(Shows("@5 x", false, 10, 9.99, 10.01, double.NaN) && Shows("@6 o", false, 10, 9.99, 10.01, double.NaN),
        "a reopening or closing odd lot now shows, as IBKR's does");
    Check(!Shows("@5 x", false, 12, 9.99, 10.01, double.NaN), "but held to the same 3% guard as any odd lot");
    Check(Shows("@5 x", false, 3.45, 3.45, 2.54, double.NaN), "NXXT's real reopening odd lot against a crossed 3.45 x 2.54 quote shows");
    Check(!Shows("@  o", false, 3.70, 3.45, 2.54, double.NaN) && !Shows("@  o", false, 2.40, 3.45, 2.54, double.NaN),
        "a crossed quote still guards past both its sides");

    Check(Shows("@  o", false, 16.76, 16.33, 16.54, double.NaN), "AEHL's real 1.3% odd lot in a fast move shows");
    Check(!Shows("@  o", false, 772.525, 736.35, 736.4, double.NaN), "SPY's real 4.9% bad odd lot stays hidden");
    Check(!Shows("@  o", false, 700, 736.35, 736.4, double.NaN), "a bad odd lot below the quote stays hidden");
    Check(Shows("@  o", false, 10.1, double.NaN, double.NaN, 10), "with no quote, an odd lot near the last price shows");
    Check(!Shows("@  o", false, 12, double.NaN, double.NaN, 10), "with no quote, an odd lot far from the last price stays hidden");
    Check(!Shows("@  o", false, 10, double.NaN, double.NaN, double.NaN), "with nothing to compare, an odd lot stays hidden");
    Check(Shows("@   ", true, 772.525, 736.35, 736.4, double.NaN), "valid prints aren't held to the guard");

    foreach (var path in captures)
    {
        var parser = new FeedFrameParser(fields);
        var sink = new PrintReplaySink(double.NaN);
        foreach (var line in File.ReadLines(path))
        {
            var payload = line[(line.IndexOf('\t') + 1)..];
            if (payload.Contains("\"FEED_CONFIG\"", StringComparison.Ordinal))
            {
                using var doc = JsonDocument.Parse(payload);
                if (doc.RootElement.TryGetProperty("eventFields", out var ef))
                {
                    foreach (var p in ef.EnumerateObject())
                        parser.UpdateLayout(p.Name, p.Value.EnumerateArray().Select(x => x.GetString()).ToArray());
                }
            }
            else if (payload.Contains("\"TimeAndSale\"", StringComparison.Ordinal))
            {
                parser.TryParseData(Encoding.UTF8.GetBytes(payload), sink, 0);
            }
        }

        Console.WriteLine($"\n{Path.GetFileName(path)}");
        foreach (var (symbol, c) in sink.Counts.OrderByDescending(kv => kv.Value.OddLots))
            Console.WriteLine($"  {symbol,-6} valid {c.Valid,6} + odd lots {c.OddLots,6} = {(c.Valid + c.OddLots) / (double)Math.Max(c.Valid, 1),5:F1}x the prints | too far {c.TooFar,3} | other invalid {c.OtherInvalid,5}");
    }
}

// What the tastytrade token is allowed to do and which feed it gets. Prints no secrets.
async Task RunScope(string credentialsPath)
{
    using var api = new TastytradeApi(credentialsPath);
    Console.WriteLine($"scope: {await api.GetTokenScopeAsync(default)}");
    var quote = await api.GetQuoteTokenAsync(default);
    Console.WriteLine($"quote token: level={quote.Level} url={quote.Url}");
}

// How many book rows Gateway really serves, and how often books reach the sink. Also shows
// whether a symbol's name works on IBKR. Depth is limited to 3 symbols; the rest get quotes only.
async Task RunIbkrRows(int port, int rows, string[] symbols)
{
    var sink = new IbkrTestSink();
    var client = new IbkrClient(new IbkrConfig(true, "127.0.0.1", port, 82, IbkrConfig.Load().AllowLiveAccount, rows));
    client.SetSink(sink);
    client.Start();
    foreach (var symbol in symbols)
        client.SetQuote(symbol, true);
    foreach (var symbol in symbols.Take(3))
        client.SetDepth(symbol, true);

    await Task.Delay(1500);
    var counts = symbols.ToDictionary(s => s, s => sink.DepthCount.GetValueOrDefault(IbkrClient.ToIbkrSymbol(s)));
    const int MeasureSeconds = 15;
    await Task.Delay(MeasureSeconds * 1000);

    foreach (var symbol in symbols)
    {
        var name = IbkrClient.ToIbkrSymbol(symbol);
        var quote = sink.Quotes.TryGetValue(name, out var q) ? $"{q.Bid} x {q.BidSize} / {q.Ask} x {q.AskSize}" : "no quote";
        Console.WriteLine($"{symbol}: quote {quote}");
        if (sink.Depth.TryGetValue(name, out var d))
            Console.WriteLine($"  book {d.Bids} bids, {d.Asks} asks, top {d.BidTop} / {d.AskTop}, {(sink.DepthCount[name] - counts[symbol]) / (double)MeasureSeconds:F1} books a second, venues {string.Join(",", d.Venues)}");
    }

    foreach (var problem in sink.Problems)
        Console.WriteLine($"problem: {problem}");

    await client.StopAsync();
}

// The paper account's positions as IBKR reports them, read-only, on a client ID of its own. IbkrTrader never places
// an order by itself, and this sends none.
async Task RunPositions(int port)
{
    var trader = new IbkrTrader("127.0.0.1", port, 84);
    var reported = new ConcurrentQueue<IbkrPosition>();
    trader.SetSink(new PositionPrinter(reported));
    trader.Start();
    for (int i = 0; i < 40 && !trader.Ready; i++)
        await Task.Delay(250);
    await Task.Delay(2500);
    Console.WriteLine($"ready={trader.Ready} {trader.NotReadyWhy}");
    foreach (var p in reported)
        Console.WriteLine($"  reported {p.Symbol,-6} qty {p.Quantity,8} avg cost {p.AvgCost}");
    foreach (var p in trader.Positions())
        Console.WriteLine($"  open     {p.Symbol,-6} qty {p.Quantity,8} avg cost {p.AvgCost}");
    await trader.StopAsync();
}

// The last few all-hours daily bars of each symbol, read-only.
async Task RunDayRange(string[] symbols)
{
    using var client = api();
    var history = new HistoryClient(async (force, ct) => await client.GetQuoteTokenAsync(ct));
    var now = DateTime.UtcNow;
    foreach (var symbol in symbols)
    {
        var bars = await history.LoadAsync(symbol + "{=1d}", now - TimeSpan.FromDays(6), now, CancellationToken.None);
        foreach (var bar in bars.TakeLast(3))
            Console.WriteLine($"{symbol} {DateTimeOffset.FromUnixTimeMilliseconds(bar.TimeMs):MM-dd} open {bar.Open} high {bar.High} low {bar.Low} close {bar.Close}");
    }

    await history.StopAsync();
}

// One symbol's whole IBKR depth book, every row as the client delivers it, read-only: to see what a book that
// crashed Quantower (VIVS 2026-11-20, YFOR 11-19) holds.
async Task RunIbkrBook(int port, string symbol, int seconds)
{
    var sink = new IbkrTestSink();
    var client = new IbkrClient(new IbkrConfig(true, "127.0.0.1", port, 83, IbkrConfig.Load().AllowLiveAccount, 50));
    client.SetSink(sink);
    client.Start();
    client.SetQuote(symbol, true);
    client.SetDepth(symbol, true);
    await Task.Delay(seconds * 1000);

    var name = IbkrClient.ToIbkrSymbol(symbol);
    Console.WriteLine(sink.Quotes.TryGetValue(name, out var q) ? $"{symbol} quote {q.Bid} x {q.BidSize} / {q.Ask} x {q.AskSize}" : $"{symbol}: no quote");
    if (sink.Books.TryGetValue(name, out var book))
    {
        foreach (var (side, rows) in new[] { ("bid", book.Bids), ("ask", book.Asks) })
        {
            Console.WriteLine($"{rows.Count} {side}s, prices {(rows.Count > 0 ? $"{rows.Min(r => r.Price)} to {rows.Max(r => r.Price)}" : "none")}");
            foreach (var row in rows)
                Console.WriteLine($"  {side} {row.Price,12} x {row.Size,10} {row.Venue}");
        }
    }
    else
    {
        Console.WriteLine("no book");
    }

    foreach (var problem in sink.Problems)
        Console.WriteLine($"problem: {problem}");
    await client.StopAsync();
}

// tastytrade's REST quotes, alongside the live DXLink quote for the same moment, to see
// whether the two sources disagree on the best bid and ask.
async Task RunRestQuote(string symbols, int samples)
{
    using var client = api();
    var fields = new Dictionary<string, string[]> { ["Quote"] = ["eventType", "eventSymbol", "bidPrice", "bidSize", "askPrice", "askSize"] };
    var sink = new LatestQuoteSink();
    var link = new DxLinkLink("restquote", (force, ct) => client.GetQuoteTokenAsync(ct), fields, sink);
    var list = symbols.Split(',');
    link.Ready += () => _ = link.SendSubscriptionAsync(list.Select(s => new FeedKey("Quote", s)).ToList(), null, true);
    link.Start();
    Check(await link.WaitReadyAsync(TimeSpan.FromSeconds(15), CancellationToken.None), "stream ready");
    await Task.Delay(1500);

    var firstKeys = true;
    var spreads = list.ToDictionary(s => s, _ => (FromRest: new List<double>(), FromStream: new List<double>(), Same: 0));
    for (int i = 0; i < samples; i++)
    {
        var raw = await client.GetRawAsync("/market-data/by-type?equity=" + symbols, CancellationToken.None);
        using var doc = JsonDocument.Parse(raw);
        foreach (var item in doc.RootElement.GetProperty("data").GetProperty("items").EnumerateArray())
        {
            if (firstKeys)
            {
                Console.WriteLine("REST fields: " + string.Join(", ", item.EnumerateObject().Select(p => p.Name)));
                firstKeys = false;
            }

            var sym = item.GetProperty("symbol").GetString();
            double rb = double.Parse(item.GetProperty("bid").GetString()), ra = double.Parse(item.GetProperty("ask").GetString());
            var live = sink.Latest.GetValueOrDefault(sym);
            var entry = spreads[sym];
            entry.FromRest.Add(ra - rb);
            entry.FromStream.Add(live.Ask - live.Bid);
            if (Math.Abs(ra - live.Ask) < 1e-6 && Math.Abs(rb - live.Bid) < 1e-6)
                entry.Same++;
            spreads[sym] = entry;
            if (i < 3)
                Console.WriteLine($"  {sym,-5} REST {rb}/{ra}  stream {live.Bid}/{live.Ask}");
        }

        await Task.Delay(1000);
    }

    foreach (var (sym, e) in spreads)
        Console.WriteLine($"RESULT {sym,-5} samples {e.FromRest.Count}: median spread REST {e.FromRest.Order().ElementAt(e.FromRest.Count / 2):F4}, stream {e.FromStream.Order().ElementAt(e.FromStream.Count / 2):F4}; identical bid and ask {e.Same} times");
    await link.StopAsync();
}

// Alarm logic on short timings with the speaker swapped out, then one real play of each sound.
async Task RunAlarmTest()
{
    int warnings = 0, allClears = 0;
    FeedAlarm.TestPlayer = warning =>
    {
        if (warning)
            Interlocked.Increment(ref warnings);
        else
            Interlocked.Increment(ref allClears);
    };

    // Muted by default (your request, 2026-11-23): an alarm still turns on and off, but nothing reaches the speaker.
    Check(FeedAlarm.Muted, "sounds are muted by default");
    FeedAlarm.Raise("muted");
    FeedAlarm.PlayWarning();
    FeedAlarm.Clear();
    FeedAlarm.PlayAllClear();
    Check(warnings == 0 && allClears == 0 && !FeedAlarm.IsActive, "muted, an alarm and its all-clear play nothing");

    // The rest is the alarm's timing with the sound on, as it would be if unmuted.
    FeedAlarm.Muted = false;
    FeedAlarm.RepeatEvery = TimeSpan.FromMilliseconds(100);
    FeedAlarm.GiveUpAfter = TimeSpan.FromMilliseconds(600);

    FeedAlarm.Clear();
    Check(allClears == 0 && !FeedAlarm.IsActive, "clearing with no alarm on is silent");

    FeedAlarm.Raise("test");
    Check(FeedAlarm.IsActive && warnings == 1, "raising sounds once right away");
    FeedAlarm.Raise("test again");
    Check(warnings == 1, "raising again doesn't restart it");

    for (int i = 0; i < 8; i++)
    {
        await Task.Delay(100);
        FeedAlarm.KeepAlive();
    }

    Check(FeedAlarm.IsActive && warnings >= 4, $"repeats while kept alive ({warnings} warnings in 800 ms)");

    FeedAlarm.Clear();
    int warningsAtClear = warnings;
    Check(!FeedAlarm.IsActive && allClears == 1, "clearing sounds the all-clear once");
    FeedAlarm.Clear();
    await Task.Delay(300);
    Check(allClears == 1 && warnings <= warningsAtClear + 1, "no more sounds after clearing");

    allClears = 0;
    FeedAlarm.Raise("left alone");
    await Task.Delay(1000);
    Check(!FeedAlarm.IsActive, "gives up when nothing keeps it alive");
    Check(allClears == 0, "giving up isn't an all-clear");

    // Late in the day this limit isn't what matters; markets shut is what silences alarms.
    Check(FeedHealth.SilenceLimit(new DateTime(2026, 11, 7, 17, 0, 0, DateTimeKind.Utc)) == null, "Saturday counts as markets shut");

    // The tones as sound (ToneWav), since Windows' Beep has no volume: a quarter of full scale, the same pitches and lengths.
    (uint, uint)[] tones = [(1000, 150), (700, 150)];
    var wav = ToneWav.Build(tones, FeedAlarm.Loudness);
    int dataBytes = BitConverter.ToInt32(wav, 40);
    var pcm = Enumerable.Range(0, dataBytes / 2).Select(i => BitConverter.ToInt16(wav, 44 + i * 2)).ToArray();
    Check(Encoding.ASCII.GetString(wav, 0, 4) == "RIFF" && Encoding.ASCII.GetString(wav, 8, 4) == "WAVE" && BitConverter.ToInt16(wav, 22) == 1
          && BitConverter.ToInt32(wav, 24) == ToneWav.SampleRate && BitConverter.ToInt16(wav, 34) == 16 && wav.Length == 44 + dataBytes,
        "the sound is a 16-bit mono 44.1 kHz WAV");
    Check(pcm.Length == ToneWav.SampleRate * 300 / 1000, $"it lasts as long as the tones, 300 ms ({pcm.Length} samples)");
    int loudest = pcm.Max(v => Math.Abs((int)v));
    Check(Math.Abs(loudest - FeedAlarm.Loudness * short.MaxValue) < 30, $"its peak is a quarter of full scale ({loudest} of {short.MaxValue})");
    Check(Math.Abs(pcm[0]) < 5 && Math.Abs(pcm[^1]) < 5, "each end fades from silence, so it doesn't click");
    int Crossings(int from, int count) => Enumerable.Range(from + 1, count - 1).Count(i => (pcm[i - 1] < 0) != (pcm[i] < 0));
    int first = Crossings(0, pcm.Length / 2), second = Crossings(pcm.Length / 2, pcm.Length / 2);
    Check(Math.Abs(first - 300) <= 3 && Math.Abs(second - 210) <= 3, $"the pitches are 1000 Hz then 700 Hz ({first} and {second} zero crossings in 150 ms)");
    // Played at zero loudness, so nothing is heard: Windows takes the format (SND_MEMORY | SND_SYNC | SND_NODEFAULT).
    Check(SilentSound.Play(ToneWav.Build(tones, 0)), "Windows plays it (silently here)");

    // No real sound is played here any more: you asked for none (2026-11-23).
    FeedAlarm.TestPlayer = null;
    FeedAlarm.Muted = true;
}

// Back-to-back loads of very differently priced symbols. A live update left over from the
// previous request must never end up as a bar on the next chart. Needs an active market.
async Task RunCrossTest()
{
    using var client = api();
    var history = new HistoryClient(async (force, ct) => await client.GetQuoteTokenAsync(ct));
    var now = DateTime.UtcNow;
    int badSpyBars = 0, badPlugBars = 0, loads = 0;

    for (int round = 0; round < 12; round++)
    {
        var plug = await history.LoadAsync("PLUG{=1m}", now.AddHours(-3), DateTime.UtcNow, CancellationToken.None);
        var spy = await history.LoadAsync("SPY{=1m}", now.AddHours(-3), DateTime.UtcNow, CancellationToken.None);
        badPlugBars += plug.Count(b => b.Close > 100);
        badSpyBars += spy.Count(b => b.Close < 100);
        loads += 2;
        Check(plug.Count > 0 && spy.Count > 0, $"round {round}: both loads returned bars ({plug.Count} PLUG, {spy.Count} SPY)");
    }

    // Different periods of one symbol, where a wrong bar shows up as a time off the grid.
    var daily = await history.LoadAsync("SPY{=1d}", now.AddDays(-30), DateTime.UtcNow, CancellationToken.None);
    var weekly = await history.LoadAsync("SPY{=1w}", now.AddDays(-400), DateTime.UtcNow, CancellationToken.None);
    var weeklyTimes = weekly.Select(b => DateTimeOffset.FromUnixTimeMilliseconds(b.TimeMs).DayOfWeek).Distinct().ToList();
    Console.WriteLine($"daily bars {daily.Count}, weekly bars {weekly.Count}, weekly bars fall on: {string.Join(",", weeklyTimes)}");
    Check(weeklyTimes.Count == 1, "weekly bars all start on the same weekday, so no daily bar leaked in");

    Console.WriteLine($"{loads} loads: PLUG bars at SPY prices {badPlugBars}, SPY bars at PLUG prices {badSpyBars}");
    Check(badPlugBars == 0 && badSpyBars == 0, "no bars leaked between symbols");
    await history.StopAsync();
}

// Daily Candle volume, to compare with a whole-market figure and see how much of the market candles cover.
async Task RunDayVolume(string[] symbols)
{
    using var client = api();
    var history = new HistoryClient(async (force, ct) => await client.GetQuoteTokenAsync(ct));
    var now = DateTime.UtcNow;
    foreach (var symbol in symbols)
    {
        foreach (var code in new[] { "=1d", "=1d,tho=true" })
        {
            var bars = await history.LoadAsync(symbol + "{" + code + "}", now.AddDays(-6), now, CancellationToken.None);
            var text = string.Join("  ", bars.TakeLast(3).Select(b => $"{DateTimeOffset.FromUnixTimeMilliseconds(b.TimeMs):MM-dd}={b.Volume:F0}"));
            Console.WriteLine($"RESULT {symbol,-5} {code,-13} {text}");
        }

        // Sum Wednesday 2026-11-04's 1-minute bars by session, from 8 PM ET Tuesday to 8 PM ET Wednesday.
        var from = new DateTime(2026, 11, 4, 1, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2026, 11, 5, 1, 0, 0, DateTimeKind.Utc);
        var minutes = await history.LoadAsync(symbol + "{=1m}", from, to, CancellationToken.None);
        double overnight = 0, pre = 0, regular = 0, post = 0;
        foreach (var bar in minutes)
        {
            var et = DateTimeOffset.FromUnixTimeMilliseconds(bar.TimeMs).ToOffset(TimeSpan.FromHours(-5));
            int m = (et.Hour * 60) + et.Minute;
            if (et.Day == 3 || m < 240)
                overnight += bar.Volume;
            else if (m < 570)
                pre += bar.Volume;
            else if (m < 960)
                regular += bar.Volume;
            else
                post += bar.Volume;
        }

        Console.WriteLine($"RESULT {symbol,-5} 1m sum 11-04: overnight={overnight:F0} pre={pre:F0} regular={regular:F0} post={post:F0} total={overnight + pre + regular + post:F0} bars={minutes.Count}");

        // The plugin merges volume onto regular-hours bars by bar time, so the times must line up.
        foreach (var (code, days) in new[] { ("=1d", 60), ("=1w", 400), ("=1mo", 1000) })
        {
            var regularBars = await history.LoadAsync(symbol + "{" + code + ",tho=true}", now.AddDays(-days), now, CancellationToken.None);
            var allBars = await history.LoadAsync(symbol + "{" + code + "}", now.AddDays(-days), now, CancellationToken.None);
            var times = allBars.Select(b => b.TimeMs).ToHashSet();
            int matched = regularBars.Count(b => times.Contains(b.TimeMs));
            Check(regularBars.Count > 0 && matched == regularBars.Count, $"{symbol} {code}: {matched} of {regularBars.Count} regular-hours bars match an all-hours bar");
        }
    }

    await history.StopAsync();
}

// Stopping while the link is between retries once threw and left the history socket running.
async Task RunStopTest()
{
    using var client = api();
    QuoteToken token = null;
    bool outage = false;
    async Task<QuoteToken> GetToken(bool force, CancellationToken ct)
    {
        if (outage)
            throw new HttpRequestException("test outage");
        return token ??= await client.GetQuoteTokenAsync(ct);
    }

    var fields = new Dictionary<string, string[]> { ["Quote"] = ["eventType", "eventSymbol", "bidPrice", "askPrice"] };
    var link = new DxLinkLink("stoptest", GetToken, fields, new CountingSink());
    link.Start();
    Check(await link.WaitReadyAsync(TimeSpan.FromSeconds(15), CancellationToken.None), "link ready");

    outage = true;
    link.ForceReconnect("harness");
    await Task.Delay(1500);
    Check(link.State == LinkState.Retrying, $"link is between retries (state {link.State})");

    Exception thrown = null;
    try
    {
        await link.StopAsync();
    }
    catch (Exception ex)
    {
        thrown = ex;
    }

    Check(thrown == null, $"stopping between retries doesn't throw ({thrown?.GetType().Name})");
    Check(link.State == LinkState.Stopped, "link reports stopped");

    // Forcing a reconnect after it has stopped must also be harmless.
    link.ForceReconnect("after stop");
    Check(link.State == LinkState.Stopped, "force reconnect after stop is a no-op");
}

async Task RunLive(string[] symbols, int seconds)
{
    using var client = api();
    QuoteToken token = null;
    var tokenFetches = 0;
    async Task<QuoteToken> GetToken(bool force, CancellationToken ct)
    {
        if (token == null || force)
        {
            token = await client.GetQuoteTokenAsync(ct);
            tokenFetches++;
        }

        return token;
    }

    var fields = new Dictionary<string, string[]>
    {
        ["Quote"] = ["eventType", "eventSymbol", "bidTime", "askTime", "bidPrice", "bidSize", "askPrice", "askSize"],
        ["TimeAndSale"] = ["eventType", "eventSymbol", "eventFlags", "index", "time", "exchangeCode", "price", "size", "bidPrice", "askPrice", "aggressorSide", "extendedTradingHours", "validTick", "type", "exchangeSaleConditions"],
        ["Trade"] = ["eventType", "eventSymbol", "time", "price", "size", "dayVolume", "extendedTradingHours"],
        ["Summary"] = ["eventType", "eventSymbol", "dayOpenPrice", "dayHighPrice", "dayLowPrice", "dayClosePrice", "prevDayClosePrice", "prevDayVolume"]
    };

    var sink = new CountingSink();
    var health = new FeedHealth();
    sink.OnCanary = () => health.OnData(Stopwatch.GetTimestamp());
    var book = new SubscriptionBook();
    book.Pin(new FeedKey("Quote", FeedHealth.CanarySymbol));
    foreach (var symbol in symbols)
    {
        foreach (var type in new[] { "Quote", "TimeAndSale", "Trade", "Summary" })
            book.Set(new FeedKey(type, symbol), true);
    }

    var link = new DxLinkLink("live", GetToken, fields, sink);
    var recovered = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
    link.Ready += () => _ = link.SendSubscriptionAsync(book.TakeAll(), null, true);
    link.Recovered += (dropped, back) => recovered.TrySetResult(back - dropped);
    link.Start();

    Check(await link.WaitReadyAsync(TimeSpan.FromSeconds(15), CancellationToken.None), "link ready");
    Check(link.ConfirmedAggregation == 0, $"server confirmed aggregation 0 (got {link.ConfirmedAggregation})");

    await Task.Delay(TimeSpan.FromSeconds(seconds / 3));
    long quotesBefore = sink.Quotes;
    Console.WriteLine($"after {seconds / 3}s: {sink}");
    Check(sink.Quotes > 0, "quotes arriving");

    // Chart-open churn: on, off, on again within milliseconds should send nothing.
    Check(!book.TakeDiff(out _, out _), "no pending changes before churn test");
    var churn = new FeedKey("Quote", symbols[0]);
    book.Set(churn, false);
    book.Set(churn, true);
    Check(!book.TakeDiff(out _, out _), "chart-open churn produces no subscription change");

    // A real change is sent as a diff.
    // Pick a symbol that can't already be in this run's list.
    var extra = new FeedKey("Quote", symbols.Contains("IWM") ? "DIA" : "IWM");
    book.Set(extra, true);
    Check(book.TakeDiff(out var add, out var remove) && add.Count == 1 && remove.Count == 0, "a real change is sent as a one-item diff");
    await link.SendSubscriptionAsync(add, null, false);
    await Task.Delay(1500);
    book.Set(extra, false);
    Check(book.TakeDiff(out add, out remove) && remove.Count == 1, "removal is sent as a diff");
    await link.SendSubscriptionAsync(null, remove, false);

    // The canary stays subscribed even if the platform unsubscribes that symbol.
    book.Set(new FeedKey("Quote", FeedHealth.CanarySymbol), false);
    Check(!book.TakeDiff(out _, out _), "canary stays subscribed when the platform drops it");

    // Present a new token on the open socket.
    var fresh = await client.GetQuoteTokenAsync(CancellationToken.None);
    var quotesAtAuth = sink.Quotes;
    await link.ReauthorizeAsync(fresh);
    await Task.Delay(4000);
    Check(link.State == LinkState.Ready, $"socket survived a re-auth (state {link.State})");
    Check(sink.Quotes > quotesAtAuth, $"quotes kept flowing after re-auth ({sink.Quotes - quotesAtAuth} more)");

    // Kill the socket and time the recovery.
    long quotesAtDrop = sink.Quotes;
    long printsAtDrop = sink.Prints;
    var dropTimer = Stopwatch.StartNew();
    link.ForceReconnect("harness drop test");
    var gap = await recovered.Task.WaitAsync(TimeSpan.FromSeconds(30));
    Console.WriteLine($"reconnect: feed usable after {gap.TotalMilliseconds:F0} ms (wall {dropTimer.ElapsedMilliseconds} ms)");
    Check(gap < TimeSpan.FromSeconds(5), "reconnect under 5 seconds");
    while (sink.Quotes == quotesAtDrop && dropTimer.Elapsed < TimeSpan.FromSeconds(20))
        await Task.Delay(10);
    Console.WriteLine($"first quote after drop: {dropTimer.ElapsedMilliseconds} ms");
    Check(sink.Quotes > quotesAtDrop, "quotes resumed after reconnect");

    await Task.Delay(TimeSpan.FromSeconds(seconds / 3));
    Console.WriteLine($"prints before drop {printsAtDrop}, after drop {sink.Prints - printsAtDrop}");
    Check(sink.Prints > printsAtDrop, "prints resumed after reconnect");
    health.Reset();
    await Task.Delay(1000);
    var age = health.Silence(Stopwatch.GetTimestamp());
    Console.WriteLine($"canary age {age.TotalSeconds:F1}s, limit now {FeedHealth.SilenceLimit(DateTime.UtcNow)}");

    Console.WriteLine($"final: {sink}");
    Console.WriteLine($"frames={link.TakeFrameCount()} maxFrameHandleUs={link.TakeMaxHandleMicros()} tokenFetches={tokenFetches} state={link.State}");
    await link.StopAsync();
    Check(link.State == LinkState.Stopped, "link stops cleanly");

    // Session limits by Eastern time. All of these are Wed 2026-11-04 (EST, UTC-5) unless noted.
    var et = (int hour, int minute, int day) => new DateTime(2026, 11, day, 0, 0, 0, DateTimeKind.Utc).AddHours(hour + 5).AddMinutes(minute);
    Check(FeedHealth.SilenceLimit(et(10, 0, 4)) == TimeSpan.FromSeconds(5), "regular hours limit 5s");
    Check(FeedHealth.SilenceLimit(et(5, 0, 4)) == TimeSpan.FromSeconds(15), "premarket limit 15s");
    Check(FeedHealth.SilenceLimit(et(17, 0, 4)) == TimeSpan.FromSeconds(60), "after-hours limit 60s, now that any data counts");
    Check(FeedHealth.SilenceLimit(et(1, 0, 4)) == TimeSpan.FromSeconds(120), "overnight limit 120s");
    Check(FeedHealth.SilenceLimit(et(12, 0, 7)) == null, "Saturday off");
    Check(FeedHealth.SilenceLimit(et(19, 0, 8)) == null, "Sunday before 8 PM ET off");
    Check(FeedHealth.SilenceLimit(et(21, 0, 6)) == null, "Friday after 8 PM ET off");
}

void RunFeedRecord()
{
    // The plugin's feed recorder beside the ladder's recordings (your request, 2026-12-01).
    string dir = Path.Combine(Path.GetTempPath(), "scalpfeed-feedrecord-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    string was = FeedRecorder.Dir;
    // Read as Python or Notepad would, alongside the recorder still writing.
    static string[] Shared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
    }

    try
    {
        FeedRecorder.Dir = dir;
        FeedRecorder.Check();
        Check(!FeedRecorder.On, "without the trigger file: off");
        FeedRecorder.NbboQuote("JEM", 9.99, 300, 10.01, 200);
        Check(!Directory.Exists(Path.Combine(dir, "ladder-record")), "and nothing's written");

        File.WriteAllText(Path.Combine(dir, FeedRecorder.TriggerFile), "");
        FeedRecorder.Check();
        Check(FeedRecorder.On, "with it: on");
        FeedRecorder.NbboQuote("JEM", 9.99, 300, 10.01, 200);
        FeedRecorder.TastytradeQuote("JEM", 1_764_600_000_123, 9.98, 100, 10.02, 400);
        FeedRecorder.TapePrint("JEM", 1_764_600_000_150, 10.01, 250, "Q", "tt", 9.99, 10.01, 9.98, 10.02, PrintPlace.AtAsk, true, false);
        FeedRecorder.TapePrint("JEM", 1_764_600_000_400, 10.03, 100, "ARCA,x", "ibkr", 9.99, 10.01, double.NaN, double.NaN, PrintPlace.AboveAsk, false, true);
        FeedRecorder.NbboQuote("BRK/B", double.NaN, 0, 412.5, 100);
        List<IbkrDepthRow> bookBids = [new(9.99, 300, "SMART"), new(9.98, 500, "ARCA")], bookAsks = [new(10.01, 200, "NSDQ")];
        FeedRecorder.Depth("JEM", bookBids, bookAsks);
        FeedRecorder.Depth("JEM", [new(9.99, 300, "SMART"), new(9.98, 900, "ARCA")], [new(10.02, 100, "NSDQ")]);
        FeedRecorder.Depth("JEM", [new(9.99, 300, "SMART"), new(9.98, 900, "ARCA")], [new(10.02, 100, "NSDQ")]);
        FeedRecorder.Flush();

        var files = Directory.GetFiles(Path.Combine(dir, "ladder-record"), "*.feed.csv").OrderBy(f => f).ToList();
        Check(files.Count == 2 && Path.GetFileName(files[0]).StartsWith("BRK_B-") && Path.GetFileName(files[1]).StartsWith("JEM-"),
            $"a file per stock, its name made safe ({string.Join(", ", files.Select(Path.GetFileName))})");
        var lines = Shared(files[1]).Select(l => System.Text.RegularExpressions.Regex.Replace(l, @"^(\w),\d+,", "$1,ms,")).ToList();
        Check(lines.SequenceEqual([
                "N,ms,9.99,300,10.01,200",
                "Q,ms,1764600000123,9.98,100,10.02,400",
                "P,ms,1764600000150,10.01,250,Q,tt,9.99,10.01,9.98,10.02,AtAsk,r",
                "P,ms,1764600000400,10.03,100,ARCA x,ibkr,9.99,10.01,,,AboveAsk,x",
                "K,ms,9.99:300:SMART;9.98:500:ARCA,10.01:200:NSDQ",
                "D,ms,b,9.98,900,ARCA",
                "D,ms,a,10.02,100,NSDQ",
                "D,ms,a,10.01,0,NSDQ"]),
            "each line as documented: the NBBO, tastytrade's quote, the combined tape's prints with venue, feed, both quotes and where each hit, "
            + "then the whole book, its changes, and nothing for a book that didn't change\n  " + string.Join("\n  ", lines));
        Check(Shared(files[0]).Single().EndsWith(",,0,412.5,100"), "a side with no market is left empty");

        File.Delete(Path.Combine(dir, FeedRecorder.TriggerFile));
        FeedRecorder.Check();
        FeedRecorder.NbboQuote("JEM", 9.99, 300, 10.01, 200);
        Check(!FeedRecorder.On && File.ReadAllLines(files[1]).Length == 8, "the trigger file gone: off, the files closed and nothing more written");
    }
    finally
    {
        // Closed in the test folder first: back in .scalpfeed, the real trigger file may well be there.
        File.Delete(Path.Combine(dir, FeedRecorder.TriggerFile));
        FeedRecorder.Check();
        FeedRecorder.Dir = was;
        Directory.Delete(dir, true);
    }
}

internal sealed class TnsCase
{
    public int Rows;
    public int LiveRows;
    public int OlderRows;
    public int Flags;
    public double FirstRowMs;
    public double MinTime = double.MaxValue;
    public double MaxTime = double.MinValue;
    public readonly HashSet<string> Codes = new();
}

/// <summary>Applies the tape's filter the way the plugin does, and counts the outcome per symbol.</summary>
internal sealed class PrintReplaySink : IFeedSink
{
    private readonly Dictionary<string, double> last = new();
    private readonly double startingLast;

    public PrintReplaySink(double startingLast) => this.startingLast = startingLast;

    public sealed class Tally
    {
        public int Valid;
        public int OddLots;
        public int TooFar;
        public int OtherInvalid;
    }

    public Dictionary<string, Tally> Counts { get; } = new();

    public void OnPrint(FeedRow row)
    {
        if ((row.Flags & EventFlags.Remove) != 0 || row.Sale != SaleKind.New || double.IsNaN(row.Price))
            return;

        var symbol = row.Symbol.Name;
        if (!this.Counts.TryGetValue(symbol, out var tally))
            this.Counts[symbol] = tally = new Tally();

        if (PrintFilter.Shows(row, this.last.GetValueOrDefault(symbol, this.startingLast)))
        {
            this.last[symbol] = row.Price;
            if (row.ValidTick)
                tally.Valid++;
            else
                tally.OddLots++;
        }
        else if (row.OddLot && !row.OffMarket)
        {
            tally.TooFar++;
        }
        else
        {
            tally.OtherInvalid++;
        }
    }

    public void OnQuote(FeedRow row)
    {
    }

    public void OnTrade(FeedRow row)
    {
    }

    public void OnSummary(FeedRow row)
    {
    }

    public void OnCandle(FeedRow row)
    {
    }
}

internal sealed class IbkrTestSink : IIbkrSink
{
    public readonly System.Collections.Concurrent.ConcurrentDictionary<string, (double Bid, double BidSize, double Ask, double AskSize)> Quotes = new();
    public readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> QuoteCount = new();
    public readonly System.Collections.Concurrent.ConcurrentDictionary<string, DepthView> Depth = new();
    public readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> DepthCount = new();
    public readonly System.Collections.Concurrent.ConcurrentBag<string> Problems = new();
    public readonly System.Collections.Concurrent.ConcurrentBag<IbkrState> States = new();

    public sealed record DepthView(int Bids, int Asks, HashSet<string> Venues, double BidTop, double BidTopSize, double AskTop, double AskTopSize);

    public void OnIbkrQuote(string symbol, double bid, double bidSize, double ask, double askSize)
    {
        this.Quotes[symbol] = (bid, bidSize, ask, askSize);
        this.QuoteCount.AddOrUpdate(symbol, 1, (_, n) => n + 1);
    }

    /// <summary>Each symbol's last whole book, as the client delivered it.</summary>
    public readonly System.Collections.Concurrent.ConcurrentDictionary<string, (List<IbkrDepthRow> Bids, List<IbkrDepthRow> Asks)> Books = new();

    public void OnIbkrDepth(string symbol, List<IbkrDepthRow> bids, List<IbkrDepthRow> asks)
    {
        this.Books[symbol] = (bids.ToList(), asks.ToList());
        var venues = bids.Concat(asks).Select(r => r.Venue).ToHashSet();
        this.Depth[symbol] = new DepthView(
            bids.Count,
            asks.Count,
            venues,
            bids.Count > 0 ? bids[0].Price : double.NaN,
            bids.Count > 0 ? bids[0].Size : double.NaN,
            asks.Count > 0 ? asks[0].Price : double.NaN,
            asks.Count > 0 ? asks[0].Size : double.NaN);
        this.DepthCount.AddOrUpdate(symbol, 1, (_, n) => n + 1);
    }

    /// <summary>Only touched on the client's receive thread until the client has stopped.</summary>
    public Dictionary<string, List<(double Price, double Size, string Venue, long Seconds, long ArrivalTicks)>> Prints { get; } = new();

    public readonly System.Collections.Concurrent.ConcurrentQueue<(string Symbol, int Halted)> Halts = new();

    public void OnIbkrHalted(string symbol, int halted) => this.Halts.Enqueue((symbol, halted));

    public readonly System.Collections.Concurrent.ConcurrentQueue<string> QuoteStops = new();

    public void OnIbkrQuoteStopped(string symbol) => this.QuoteStops.Enqueue(symbol);

    public readonly System.Collections.Concurrent.ConcurrentQueue<IReadOnlyList<string>> Scans = new();

    public void OnIbkrScan(IReadOnlyList<string> symbols) => this.Scans.Enqueue(symbols);

    public readonly System.Collections.Concurrent.ConcurrentQueue<IReadOnlyList<string>> HaltScans = new();

    public void OnIbkrHaltScan(IReadOnlyList<string> symbols) => this.HaltScans.Enqueue(symbols);

    public readonly ConcurrentQueue<(string Symbol, int Tick, double Value)> Auctions = new();

    public bool OnIbkrAuction(string symbol, int tick, double value)
    {
        this.Auctions.Enqueue((symbol, tick, value));
        return true;
    }

    public readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> OddLots = new();

    public readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Reopenings = new();

    public void OnIbkrPrint(string symbol, double price, double size, long unixSeconds, string venue, long arrivalUtcTicks, bool roundLot, bool reopening)
    {
        if (!roundLot)
            this.OddLots.AddOrUpdate(symbol, 1, (_, n) => n + 1);
        if (reopening)
            this.Reopenings.AddOrUpdate(symbol, 1, (_, n) => n + 1);
        if (!this.Prints.TryGetValue(symbol, out var list))
            this.Prints[symbol] = list = new();
        list.Add((price, size, venue, unixSeconds, arrivalUtcTicks));
    }

    public readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> TapeActive = new();

    public void OnIbkrTapeActive(string symbol, double price, double size, long unixSeconds, bool carried)
    {
        this.TapeActive.AddOrUpdate(symbol, 1, (_, n) => n + 1);
        if (carried)
            this.TapeCarried.AddOrUpdate(symbol, 1, (_, n) => n + 1);
    }

    public readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> TapeCarried = new();

    public void OnIbkrState(IbkrState state, string detail) => this.States.Add(state);

    public void OnIbkrProblem(string symbol, string feed, int code, string message) => this.Problems.Add($"{symbol} {feed} {code}: {message}");
}

/// <summary>
/// Stands in for Gateway on a local port: just enough of its protocol to log what the client sends
/// and answer depth requests the way a test asks. It never talks to IBKR.
/// </summary>
internal sealed class FakeGateway : IDisposable
{
    private readonly System.Net.Sockets.TcpListener listener = new(System.Net.IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly object gate = new();
    private readonly HashSet<int> unanswered = new();
    private System.Net.Sockets.NetworkStream current;

    public FakeGateway()
    {
        this.listener.Start();
        _ = Task.Run(this.AcceptAsync);
    }

    public enum Answer { Row, Refused, Silent }

    public int Port => ((System.Net.IPEndPoint)this.listener.LocalEndpoint).Port;

    public ConcurrentDictionary<string, (Answer Answer, int DelayMs)> Policy { get; } = new();

    public List<(string Symbol, int Id, long Ms)> DepthRequests { get; } = new();

    public List<(int Id, string IsSmart, long Ms)> DepthCancels { get; } = new();

    public int MostUnanswered { get; private set; }

    public int TapeRequestId { get; private set; }

    /// <summary>The tick-by-tick type the last tape request asked for: Last, AllLast, BidAsk or MidPoint.</summary>
    public string TapeRequestType { get; private set; } = "";

    /// <summary>By symbol: how to answer a history request, the bars' fields, and how many bars that is.</summary>
    public ConcurrentDictionary<string, (Answer Answer, string Rows, int Count)> HistoryPolicy { get; } = new();

    public List<string[]> HistoryRequests { get; } = new();

    public List<int> HistoryCancels { get; } = new();

    /// <summary>By "SYMBOL@EXCHANGE": a directed quote's answer, or an error code to refuse it with. No entry means no market.</summary>
    public ConcurrentDictionary<string, (double Bid, double BidSize, double Ask, double AskSize, int Error)> VenueQuotes { get; } = new();

    public ConcurrentQueue<(int Id, string Symbol, string Exchange)> MarketDataRequests { get; } = new();

    public ConcurrentQueue<int> MarketDataCancels { get; } = new();

    /// <summary>Each market data request's generic tick list, by request id.</summary>
    public ConcurrentDictionary<int, string> GenericTicks { get; } = new();

    /// <summary>An auction number on the symbol's SMART quote: tick 35 as a tickPrice, 34 and 36 as tickSizes.</summary>
    public void SendAuction(string symbol, int tick, double value)
    {
        int id = this.MarketDataRequests.Last(r => r.Symbol == symbol && r.Exchange == "SMART").Id;
        string text = value.ToString(CultureInfo.InvariantCulture);
        this.Send(tick == 35 ? $"1\06\0{id}\035\0{text}\00\00\0" : $"2\06\0{id}\0{tick}\0{text}\0");
    }

    /// <summary>IBKR's Halted tick (49) on the symbol's SMART quote, as a tickGeneric message.</summary>
    public void SendHalted(string symbol, int value)
    {
        int id = this.MarketDataRequests.Last(r => r.Symbol == symbol && r.Exchange == "SMART").Id;
        this.Send($"45\06\0{id}\049\0{value}\0");
    }

    /// <summary>A bid and ask on the symbol's latest SMART quote request.</summary>
    public void SendSmartQuote(string symbol, double bid, double bidSize, double ask, double askSize) =>
        this.SendQuote(this.MarketDataRequests.Last(r => r.Symbol == symbol && r.Exchange == "SMART").Id, bid, bidSize, ask, askSize);

    public void SendVenueQuote(string symbol, string exchange, double bid, double bidSize, double ask, double askSize)
    {
        int id = this.MarketDataRequests.Last(r => r.Symbol == symbol && r.Exchange == exchange).Id;
        this.SendQuote(id, bid, bidSize, ask, askSize);
    }

    public void ClearLog()
    {
        lock (this.gate)
        {
            this.DepthRequests.Clear();
            this.DepthCancels.Clear();
            this.unanswered.Clear();
            this.MostUnanswered = 0;
        }
    }

    /// <summary>A Last print (tick type 1). Mask bit 0 is past limit, bit 1 unreported.</summary>
    public void SendPrint(string conditions, int mask = 0) =>
        this.Send($"99\0{this.TapeRequestId}\0{1}\0{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}\0{5.25.ToString(CultureInfo.InvariantCulture)}\0100\0{mask}\0NASDAQ\0{conditions}\0");

    public void Dispose()
    {
        this.stop.Cancel();
        this.listener.Stop();
    }

    private void Send(string text)
    {
        var body = Encoding.ASCII.GetBytes(text);
        var frame = new byte[body.Length + 4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(frame, body.Length);
        body.CopyTo(frame, 4);
        lock (this.gate)
            this.current?.Write(frame);
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!this.stop.IsCancellationRequested)
            {
                var tcp = await this.listener.AcceptTcpClientAsync(this.stop.Token);
                _ = Task.Run(() => this.ServeAsync(tcp));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or System.Net.Sockets.SocketException)
        {
        }
    }

    private async Task ServeAsync(System.Net.Sockets.TcpClient tcp)
    {
        using (tcp)
        {
            try
            {
                var net = tcp.GetStream();
                var prefix = new byte[4];
                await net.ReadExactlyAsync(prefix, this.stop.Token);
                await ReadFrameAsync(net, this.stop.Token);
                lock (this.gate)
                {
                    this.current = net;
                    this.unanswered.Clear();
                }

                this.Send("176\020261106 01:00:00\0");
                while (true)
                {
                    var f = (await ReadFrameAsync(net, this.stop.Token)).Split('\0');
                    switch (f[0])
                    {
                        case "71":
                            this.Send("15\01\0DU000000\0");
                            break;
                        case "1":
                            this.GenericTicks[int.Parse(f[2], CultureInfo.InvariantCulture)] = f[16];
                            this.OnMarketDataRequest(int.Parse(f[2], CultureInfo.InvariantCulture), f[4], f[10]);
                            break;
                        case "2":
                            this.MarketDataCancels.Enqueue(int.Parse(f[2], CultureInfo.InvariantCulture));
                            break;
                        case "10":
                            this.OnDepthRequest(int.Parse(f[2], CultureInfo.InvariantCulture), f[4]);
                            break;
                        case "11":
                            lock (this.gate)
                            {
                                int id = int.Parse(f[2], CultureInfo.InvariantCulture);
                                this.unanswered.Remove(id);
                                this.DepthCancels.Add((id, f[3], this.clock.ElapsedMilliseconds));
                            }

                            break;
                        case "97":
                            this.TapeRequestId = int.Parse(f[1], CultureInfo.InvariantCulture);
                            this.TapeRequestType = f[14];
                            break;
                        case "20":
                            this.OnHistoryRequest(f);
                            break;
                        case "25":
                            lock (this.gate)
                                this.HistoryCancels.Add(int.Parse(f[2], CultureInfo.InvariantCulture));
                            break;
                        case "22":
                            this.ScanRequests.Enqueue(f);
                            break;
                        case "23":
                            this.ScanCancels.Enqueue(int.Parse(f[2], CultureInfo.InvariantCulture));
                            break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or EndOfStreamException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>Each reqScannerSubscription's fields, as sent.</summary>
    public ConcurrentQueue<string[]> ScanRequests { get; } = new();

    /// <summary>Each cancelScannerSubscription's request id.</summary>
    public ConcurrentQueue<int> ScanCancels { get; } = new();

    /// <summary>A scannerData answer: each row a symbol and its type, ranked in the order given.</summary>
    public void SendScan(int id, params (string Symbol, string Type)[] rows)
    {
        var text = new StringBuilder($"20\03\0{id}\0{rows.Length}\0");
        for (int i = 0; i < rows.Length; i++)
            text.Append($"{i}\0{1000 + i}\0{rows[i].Symbol}\0{rows[i].Type}\0\0\0\0SMART\0USD\0{rows[i].Symbol}\0NMS\0{rows[i].Symbol}\0\0\0\0\0");
        this.Send(text.ToString());
    }

    /// <summary>An error message on a request, as Gateway sends one.</summary>
    public void SendError(int id, int code, string text) =>
        this.Send(string.Join((char)0, "4", "2", id.ToString(CultureInfo.InvariantCulture), code.ToString(CultureInfo.InvariantCulture), text) + (char)0);

    private void OnMarketDataRequest(int id, string symbol, string exchange)
    {
        this.MarketDataRequests.Enqueue((id, symbol, exchange));
        if (exchange == "SMART")
        {
            // A real-looking quote, so the client goes live on its canary.
            this.SendQuote(id, 100, 10, 101, 10);
            return;
        }

        if (!this.VenueQuotes.TryGetValue($"{symbol}@{exchange}", out var answer))
            this.SendQuote(id, -1, 0, -1, 0);
        else if (answer.Error != 0)
            this.Send($"4\02\0{id}\0{answer.Error}\0Requested market data is not subscribed.\0");
        else
            this.SendQuote(id, answer.Bid, answer.BidSize, answer.Ask, answer.AskSize);
    }

    private void SendQuote(int id, double bid, double bidSize, double ask, double askSize)
    {
        string Text(double value) => value.ToString(CultureInfo.InvariantCulture);
        this.Send($"1\06\0{id}\01\0{Text(bid)}\0{Text(bidSize)}\00\0");
        this.Send($"1\06\0{id}\02\0{Text(ask)}\0{Text(askSize)}\00\0");
    }

    private void OnHistoryRequest(string[] f)
    {
        lock (this.gate)
            this.HistoryRequests.Add(f);

        var (answer, rows, count) = this.HistoryPolicy.GetValueOrDefault(f[3], (Answer.Row, "", 0));
        if (answer == Answer.Row)
            this.Send($"17\0{f[1]}\020261106 00:00:00\020261106 01:00:00\0{count}\0{rows}");
        else if (answer == Answer.Refused)
            this.Send($"4\02\0{f[1]}\0162\0Historical Market Data Service error message:no data\0");
    }

    private void OnDepthRequest(int id, string symbol)
    {
        var (answer, delayMs) = this.Policy.GetValueOrDefault(symbol, (Answer.Row, 20));
        lock (this.gate)
        {
            this.DepthRequests.Add((symbol, id, this.clock.ElapsedMilliseconds));

            // A silent book's request gets no answer, so it stops counting once the limit has passed.
            if (answer != Answer.Silent)
                this.unanswered.Add(id);
            this.MostUnanswered = Math.Max(this.MostUnanswered, this.unanswered.Count);
        }

        if (answer == Answer.Silent)
            return;

        _ = Task.Run(async () =>
        {
            await Task.Delay(delayMs);
            lock (this.gate)
                this.unanswered.Remove(id);

            if (answer == Answer.Refused)
                this.Send($"4\02\0{id}\0309\0Max number (3) of market depth requests has been reached\0");
            else
            {
                this.Send($"13\01\0{id}\00\0NASDAQ\00\01\05.00\0100\01\0");
                this.Send($"13\01\0{id}\00\0NASDAQ\00\00\05.05\0300\01\0");
            }
        });
    }

    private static async Task<string> ReadFrameAsync(System.Net.Sockets.NetworkStream net, CancellationToken ct)
    {
        var header = new byte[4];
        await net.ReadExactlyAsync(header, ct);
        var body = new byte[System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header)];
        await net.ReadExactlyAsync(body, ct);
        return Encoding.ASCII.GetString(body);
    }
}

internal sealed class LatestQuoteSink : IFeedSink
{
    public readonly System.Collections.Concurrent.ConcurrentDictionary<string, (double Bid, double Ask)> Latest = new();

    public void OnQuote(FeedRow row) => this.Latest[row.Symbol.Name] = (row.Bid, row.Ask);

    public void OnPrint(FeedRow row)
    {
    }

    public void OnTrade(FeedRow row)
    {
    }

    public void OnSummary(FeedRow row)
    {
    }

    public void OnCandle(FeedRow row)
    {
    }
}

internal sealed class CountingSink : IFeedSink
{
    public long Quotes;
    public long Prints;
    public long Trades;
    public long Candles;
    public long Summaries;
    public Action OnCanary;
    public (double Bid, double Ask) LastQuote;
    public (string Symbol, double Price, double Size, long Time, char Exchange) LastPrint;
    public (double Close, long Time) LastCandle;

    public void OnQuote(FeedRow row)
    {
        this.Quotes++;
        this.LastQuote = (row.Bid, row.Ask);
        if (this.OnCanary != null && row.Symbol.Name == FeedHealth.CanarySymbol)
            this.OnCanary();
    }

    public void OnPrint(FeedRow row)
    {
        this.Prints++;
        this.LastPrint = (row.Symbol.Name, row.Price, row.Size, row.Time, row.Exchange);
    }

    public double LastDayVolume = double.NaN;
    public double LastDayTurnover = double.NaN;

    public void OnTrade(FeedRow row)
    {
        this.Trades++;
        this.LastDayVolume = row.DayVolume;
        this.LastDayTurnover = row.DayTurnover;
    }

    public void OnSummary(FeedRow row) => this.Summaries++;

    public void OnCandle(FeedRow row)
    {
        this.Candles++;
        this.LastCandle = (row.Close, row.Time);
    }

    public override string ToString() =>
        $"quotes={this.Quotes} prints={this.Prints} trades={this.Trades} summaries={this.Summaries} lastQuote={this.LastQuote} lastPrint={this.LastPrint}";
}

/// <summary>
/// A stand-in for Gateway as the trading connection sees it: answers startApi with an account list
/// and a next order ID, records every message, and sends whatever a test gives it. No orders go anywhere.
/// </summary>
internal sealed class FakeTradingGateway : IDisposable
{
    private readonly System.Net.Sockets.TcpListener listener = new(System.Net.IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly object gate = new();
    private System.Net.Sockets.NetworkStream current;
    private System.Net.Sockets.TcpClient currentClient;
    private int connections;

    public FakeTradingGateway()
    {
        this.listener.Start();
        _ = Task.Run(this.AcceptAsync);
    }

    public string Accounts { get; init; } = "DU000000";

    public int Port => ((System.Net.IPEndPoint)this.listener.LocalEndpoint).Port;

    public int Connections => Volatile.Read(ref this.connections);

    public ConcurrentQueue<string[]> Received { get; } = new();

    public int Count(string messageId) => this.Received.Count(r => r[0] == messageId);

    public string[] LastOf(string messageId) => this.Received.LastOrDefault(r => r[0] == messageId);

    public List<string[]> All(string messageId) => this.Received.Where(r => r[0] == messageId).ToList();

    public void Send(params string[] fields)
    {
        var body = Encoding.ASCII.GetBytes(string.Concat(fields.Select(f => f + "\0")));
        var frame = new byte[body.Length + 4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(frame, body.Length);
        body.CopyTo(frame, 4);
        lock (this.gate)
            this.current?.Write(frame);
    }

    /// <summary>Closes the current connection, as a Gateway restart would.</summary>
    public void Drop()
    {
        lock (this.gate)
        {
            this.currentClient?.Close();
            this.current = null;
        }
    }

    public void Dispose()
    {
        this.stop.Cancel();
        this.listener.Stop();
        this.Drop();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!this.stop.IsCancellationRequested)
            {
                var tcp = await this.listener.AcceptTcpClientAsync(this.stop.Token);
                Interlocked.Increment(ref this.connections);
                _ = Task.Run(() => this.ServeAsync(tcp));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or System.Net.Sockets.SocketException)
        {
        }
    }

    private async Task ServeAsync(System.Net.Sockets.TcpClient tcp)
    {
        using (tcp)
        {
            try
            {
                var net = tcp.GetStream();
                await net.ReadExactlyAsync(new byte[4], this.stop.Token);
                await ReadFrameAsync(net, this.stop.Token);
                lock (this.gate)
                {
                    this.current = net;
                    this.currentClient = tcp;
                }

                this.Send("176", "20261111 12:00:00 EST");
                while (true)
                {
                    string text = await ReadFrameAsync(net, this.stop.Token);
                    var fields = text.EndsWith('\0') ? text[..^1].Split('\0') : text.Split('\0');
                    this.Received.Enqueue(fields);
                    if (fields[0] == "71")
                    {
                        this.Send("15", "1", this.Accounts);
                        this.Send("9", "1", "101");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or EndOfStreamException or System.Net.Sockets.SocketException)
            {
            }
        }
    }

    private static async Task<string> ReadFrameAsync(System.Net.Sockets.NetworkStream net, CancellationToken ct)
    {
        var header = new byte[4];
        await net.ReadExactlyAsync(header, ct);
        var body = new byte[System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header)];
        await net.ReadExactlyAsync(body, ct);
        return Encoding.ASCII.GetString(body);
    }
}

internal sealed class TraderTestSink : ITraderSink
{
    public readonly ConcurrentQueue<(bool Ready, string Detail)> States = new();
    public readonly ConcurrentQueue<(string Account, IReadOnlyDictionary<string, string> Values)> Accounts = new();
    public readonly ConcurrentQueue<IbkrPosition> Positions = new();
    public readonly ConcurrentQueue<IbkrOrder> Orders = new();
    public readonly ConcurrentQueue<IbkrFill> Fills = new();
    public readonly ConcurrentQueue<(int OrderId, int Code, string Text, bool Ended)> Messages = new();

    public void OnTraderState(bool ready, string detail) => this.States.Enqueue((ready, detail));

    public void OnTraderAccount(string account, IReadOnlyDictionary<string, string> values) => this.Accounts.Enqueue((account, values));

    public void OnTraderPosition(IbkrPosition position) => this.Positions.Enqueue(position);

    public void OnTraderOrder(IbkrOrder order) => this.Orders.Enqueue(order);

    public void OnTraderFill(IbkrFill fill) => this.Fills.Enqueue(fill);

    /// <summary>Told of each order message as it comes, on IBKR's thread.</summary>
    public Action<int, int, string> Told;

    public void OnTraderOrderMessage(int orderId, int code, string text, bool endedOrder)
    {
        this.Messages.Enqueue((orderId, code, text, endedOrder));
        this.Told?.Invoke(orderId, code, text);
    }
}

internal sealed class PositionPrinter(ConcurrentQueue<IbkrPosition> reported) : ITraderSink
{
    public void OnTraderState(bool ready, string detail) { }

    public void OnTraderAccount(string account, IReadOnlyDictionary<string, string> values) { }

    public void OnTraderPosition(IbkrPosition position) => reported.Enqueue(position);

    public void OnTraderOrder(IbkrOrder order) { }

    public void OnTraderFill(IbkrFill fill) { }

    public void OnTraderOrderMessage(int orderId, int code, string text, bool endedOrder) { }
}

internal static class SilentSound
{
    [System.Runtime.InteropServices.DllImport("winmm.dll")]
    private static extern bool PlaySound(byte[] sound, IntPtr module, uint flags);

    public static bool Play(byte[] wav) => PlaySound(wav, IntPtr.Zero, 0x0004 | 0x0002);
}

/// <summary>A chart's side of VolumeAtPriceFeed: the rows it was handed.</summary>
internal sealed class VpocRows
{
    private readonly object gate = new();
    private readonly Dictionary<(long TimeMs, long LengthMs, long Level), double> rows = new();

    public double Step { get; init; } = 0.01;

    public long CoveredFromMs { get; private set; } = long.MaxValue;

    public int WholeCount { get; private set; }

    public Dictionary<(long TimeMs, long LengthMs, long Level), double> Rows
    {
        get
        {
            lock (this.gate)
                return new(this.rows);
        }
    }

    public void Take(bool whole, long coveredFromMs, (long TimeMs, long LengthMs, long Level, double Volume)[] given)
    {
        lock (this.gate)
        {
            if (whole)
            {
                this.rows.Clear();
                this.WholeCount++;
            }

            foreach (var (time, length, level, volume) in given)
                this.rows[(time, length, level)] = volume;
            this.CoveredFromMs = coveredFromMs;
        }
    }

    public DynamicVpoc Vpoc()
    {
        var vpoc = new DynamicVpoc(this.Step, 0.7, new EtSessions(new TimeSpan(4, 0, 0))) { CoveredFromMs = this.CoveredFromMs };
        foreach (var ((time, length, level), volume) in this.Rows)
            vpoc.Set(time, length, level, volume);
        return vpoc;
    }
}

/// <summary>
/// A stand-in for tastytrade's DXLink server that splits a tape into candles by price, as its own does: a snapshot of
/// the newest rows up to a limit, newest first, ending with a removed row, then each row again as it changes.
/// </summary>
internal sealed class StandInCandles : IDisposable
{
    private readonly System.Net.HttpListener listener = new();
    private readonly int limit;
    private readonly int port;
    private readonly object gate = new();
    private readonly List<(long Time, double Price, double Size)> tape;
    private readonly Dictionary<System.Net.WebSockets.WebSocket, HashSet<string>> sockets = new();

    public StandInCandles(int limit, List<(long Time, double Price, double Size)> tape)
    {
        this.limit = limit;
        this.tape = [.. tape];
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        this.port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        this.listener.Prefixes.Add($"http://localhost:{this.port}/");
        this.listener.Start();
        _ = Task.Run(this.AcceptAsync);
    }

    /// <summary>Answers no subscription.</summary>
    public volatile bool Silent;

    public ConcurrentQueue<string> Asked { get; } = new();

    public ConcurrentQueue<string> Dropped { get; } = new();

    public int Sockets
    {
        get
        {
            lock (this.gate)
                return this.sockets.Count;
        }
    }

    public double Volume
    {
        get
        {
            lock (this.gate)
                return this.tape.Sum(t => t.Size);
        }
    }

    public Task<QuoteToken> Token(bool forceNew, CancellationToken ct) => Task.FromResult(new QuoteToken("fresh", $"ws://localhost:{this.port}/", "api", DateTime.UtcNow));

    public void Shift(long ms)
    {
        lock (this.gate)
        {
            for (int i = 0; i < this.tape.Count; i++)
                this.tape[i] = this.tape[i] with { Time = this.tape[i].Time + ms };
        }
    }

    /// <summary>A trade: on the tape, and its row again to whoever is watching it.</summary>
    public void Trade(string symbol, (long Time, double Price, double Size) trade)
    {
        List<(System.Net.WebSockets.WebSocket Socket, string Candle)> watching;
        lock (this.gate)
        {
            this.tape.Add(trade);
            watching = this.sockets.SelectMany(s => s.Value.Where(c => c.StartsWith(symbol + "{", StringComparison.Ordinal)).Select(c => (s.Key, c))).ToList();
        }

        foreach (var (socket, candle) in watching)
        {
            var (length, level) = Parse(candle);
            var row = this.Rows(candle, 0).First(r => r.Time == trade.Time / length * length && r.Bucket == (long)Math.Floor(trade.Price / level));
            Send(socket, Frame(candle, [(0, row)]));
        }
    }

    public void Drop()
    {
        lock (this.gate)
        {
            foreach (var socket in this.sockets.Keys)
                socket.Abort();
            this.sockets.Clear();
        }
    }

    public void Dispose()
    {
        this.listener.Stop();
        this.listener.Close();
    }

    private static (long Length, double Level) Parse(string candle)
    {
        var parts = candle[(candle.IndexOf('{') + 1)..^1].Split(',');
        long length = parts[0] switch { "=m" => 60_000, "=5m" => 300_000, "=30m" => 1_800_000, _ => throw new InvalidOperationException(candle) };
        return (length, double.Parse(parts[1][3..], CultureInfo.InvariantCulture));
    }

    private List<(long Time, long Bucket, double Low, double Volume)> Rows(string candle, long from)
    {
        var (length, level) = Parse(candle);
        lock (this.gate)
        {
            return this.tape.Where(t => t.Time >= from)
                .GroupBy(t => (Time: t.Time / length * length, Bucket: (long)Math.Floor(t.Price / level)))
                .Select(g => (g.Key.Time, g.Key.Bucket, g.Min(t => t.Price), g.Sum(t => t.Size)))
                .OrderByDescending(r => r.Time).ThenByDescending(r => r.Bucket)
                .ToList();
        }
    }

    private static string Frame(string candle, IEnumerable<(int Flags, (long Time, long Bucket, double Low, double Volume) Row)> rows)
    {
        // The server spells the symbol its own way.
        string name = candle.Replace("pl=0.00005", "pl=5.0E-5", StringComparison.Ordinal);
        var values = rows.Select(r => string.Create(CultureInfo.InvariantCulture,
            $"\"Candle\",\"{name}\",{r.Flags},{(r.Row.Time * 1000) + (r.Row.Bucket % 1000)},{r.Row.Time},{(double.IsNaN(r.Row.Low) ? "\"NaN\"" : r.Row.Low.ToString(CultureInfo.InvariantCulture))},{(double.IsNaN(r.Row.Volume) ? "\"NaN\"" : r.Row.Volume.ToString(CultureInfo.InvariantCulture))}"));
        return $"{{\"type\":\"FEED_DATA\",\"channel\":1,\"data\":[\"Candle\",[{string.Join(",", values)}]]}}";
    }

    private static void Send(System.Net.WebSockets.WebSocket socket, string json)
    {
        lock (socket)
        {
            try
            {
                socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
            {
                // Dropped.
            }
        }
    }

    private async Task AcceptAsync()
    {
        while (this.listener.IsListening)
        {
            try
            {
                var context = await this.listener.GetContextAsync();
                _ = Task.Run(() => this.ServeAsync(context));
            }
            catch (Exception ex) when (ex is System.Net.HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
        }
    }

    private async Task ServeAsync(System.Net.HttpListenerContext context)
    {
        var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
        lock (this.gate)
            this.sockets[socket] = new HashSet<string>();
        var buffer = new byte[64 * 1024];
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                var received = await socket.ReceiveAsync(buffer, CancellationToken.None);
                if (received.MessageType == WebSocketMessageType.Close)
                    break;

                using var message = JsonDocument.Parse(buffer.AsMemory(0, received.Count));
                var root = message.RootElement;
                switch (root.GetProperty("type").GetString())
                {
                    case "SETUP":
                        Send(socket, """{"type":"SETUP","channel":0,"keepaliveTimeout":60,"acceptKeepaliveTimeout":60,"version":"stand-in"}""");
                        Send(socket, """{"type":"AUTH_STATE","channel":0,"state":"UNAUTHORIZED"}""");
                        break;
                    case "AUTH":
                        Send(socket, """{"type":"AUTH_STATE","channel":0,"state":"AUTHORIZED","userId":"stand-in"}""");
                        break;
                    case "CHANNEL_REQUEST":
                        Send(socket, """{"type":"CHANNEL_OPENED","channel":1,"service":"FEED","parameters":{"contract":"AUTO"}}""");
                        break;
                    case "FEED_SETUP":
                        Send(socket, """{"type":"FEED_CONFIG","channel":1,"dataFormat":"COMPACT","aggregationPeriod":1,"eventFields":{"Candle":["eventType","eventSymbol","eventFlags","index","time","low","volume"]}}""");
                        break;
                    case "FEED_SUBSCRIPTION":
                        if (root.TryGetProperty("remove", out var remove))
                        {
                            foreach (var item in remove.EnumerateArray())
                            {
                                string candle = item.GetProperty("symbol").GetString();
                                this.Dropped.Enqueue(candle);
                                lock (this.gate)
                                    this.sockets.GetValueOrDefault(socket)?.Remove(candle);
                            }
                        }

                        if (root.TryGetProperty("add", out var add))
                        {
                            foreach (var item in add.EnumerateArray())
                            {
                                string candle = item.GetProperty("symbol").GetString();
                                this.Asked.Enqueue(candle);
                                lock (this.gate)
                                    this.sockets.GetValueOrDefault(socket)?.Add(candle);
                                if (this.Silent)
                                    continue;

                                var rows = this.Rows(candle, item.GetProperty("fromTime").GetInt64()).Take(this.limit).ToList();
                                var marker = (Time: rows.Count > 0 ? rows[^1].Time - 1 : 0, Bucket: 0L, Low: double.NaN, Volume: double.NaN);
                                var all = rows.Select((r, i) => (i == 0 ? EventFlags.SnapshotBegin : 0, r)).Append((EventFlags.SnapshotSnip | EventFlags.Remove | (rows.Count == 0 ? EventFlags.SnapshotBegin : 0), marker)).ToList();
                                foreach (var part in all.Chunk(400))
                                    Send(socket, Frame(candle, part));
                            }
                        }

                        break;
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The client hung up, or the test is over.
        }
        finally
        {
            lock (this.gate)
                this.sockets.Remove(socket);
            socket.Dispose();
        }
    }
}
