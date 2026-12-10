using System.Drawing;
using TradingPlatform.BusinessLayer;
using TradingPlatform.BusinessLayer.Utils;

namespace ScalpFeedIndicators;

/// <summary>
/// EMA 9, 20 and 200, simple MA 50 and 200, and a session VWAP on the price chart, as one indicator.
/// Each has its own on/off switch in the indicator's inputs; colour, width and style are in its line
/// settings. The averages are Quantower's built-in EMA and SMA. The VWAP is worked out here from the
/// chart's own bars and by default starts over at each session, 4:00, 9:30 and 16:00 ET, with a break
/// in its line at each restart (SessionVwap says why Quantower's own wasn't used). It can also draw the rolling
/// candle (RollingCandleView), on by default, so a Free licence's two indicators a chart can still have it, and for
/// the same reason the reverse split and offerings on daily charts (DailyMarks), also on by default, and MACD-V's
/// crossovers on the candles (MacdVMarks), on 1-minute charts by default, a dynamic VPOC on intraday ones
/// (VpocView), fixed range volume profiles (FixedRangeView), the market depth as a ladder at the right edge
/// (DepthLadderView), and the tape as a list and as dots at each print's price (TapeView).
/// </summary>
public sealed class KeyMovingAverages : Indicator
{
    private const string Ema = "EMA";
    private const string Sma = "MA";
    private const int VwapLine = 5;

    [InputParameter("Show EMA 9", 10)]
    public bool ShowEma9 = true;

    [InputParameter("EMA 9 period", 11, 1, 9999, 1, 0)]
    public int Ema9Period = 9;

    [InputParameter("Show EMA 20", 20)]
    public bool ShowEma20 = true;

    [InputParameter("EMA 20 period", 21, 1, 9999, 1, 0)]
    public int Ema20Period = 20;

    [InputParameter("Show EMA 200", 30)]
    public bool ShowEma200 = true;

    [InputParameter("EMA 200 period", 31, 1, 9999, 1, 0)]
    public int Ema200Period = 200;

    [InputParameter("Show MA 50", 40)]
    public bool ShowSma50 = true;

    [InputParameter("MA 50 period", 41, 1, 9999, 1, 0)]
    public int Sma50Period = 50;

    [InputParameter("Show MA 200", 50)]
    public bool ShowSma200 = true;

    [InputParameter("MA 200 period", 51, 1, 9999, 1, 0)]
    public int Sma200Period = 200;

    [InputParameter("Price for the averages", 60, variants: new object[]
    {
        "Close", PriceType.Close,
        "Open", PriceType.Open,
        "High", PriceType.High,
        "Low", PriceType.Low,
        "Typical (H+L+C)/3", PriceType.Typical,
        "Median (H+L)/2", PriceType.Median,
        "Weighted (H+L+2C)/4", PriceType.Weighted,
    })]
    public PriceType SourcePrice = PriceType.Close;

    [InputParameter("Show VWAP", 70)]
    public bool ShowVwap = true;

    // A new name, not "VWAP starts each day at": workspaces saved that as 4:00 ET only, and keeping the name
    // would bring that back instead of the per-session default.
    [InputParameter("VWAP starts over", 71, variants: new object[]
    {
        "Each session: 4:00, 9:30 and 16:00 ET", VwapEachSession,
        "Once a day, at 4:00 ET", VwapFrom4,
        "Once a day, at 9:30 ET", VwapFrom930,
    })]
    public int VwapStarts = VwapEachSession;

    private const int VwapEachSession = 0;
    private const int VwapFrom4 = 1;
    private const int VwapFrom930 = 2;

    // The rolling candle (RollingCandleView), here as well as on its own so a Free licence's two indicators a chart
    // can still have it (your request, 2026-11-18).
    [InputParameter("Show rolling candle", 80)]
    public bool ShowRollingCandle = true;

    [InputParameter("Rolling candle window (seconds)", 81, 1, 600, 1, 0)]
    public int RollingCandleSeconds = 10;

    [InputParameter("Rolling candle typical volume over the last (minutes)", 82, 1, 240, 1, 0)]
    public int RollingCandleTypicalMinutes = 5;

    [InputParameter("Rolling candle full colour at (times typical volume)", 83, 1.1, 50, 0.1, 1)]
    public double RollingCandleFullMultiple = 2;

    [InputParameter("Rolling candle glow beyond (times typical volume)", 84, 1.1, 50, 0.1, 1)]
    public double RollingCandleGlowMultiple = 4;

    [InputParameter("Rolling candle lowest intensity under (shares at a price, or in the window)", 85, 0, 1_000_000, 100, 0)]
    public int RollingCandleMinShares = 1000;

    [InputParameter("Rolling candle width (times the chart's candles)", 86, 0.5, 5, 0.1, 1)]
    public double RollingCandleWidth = 1.5;

    [InputParameter("Rolling candle shade by volume", 87)]
    public bool RollingCandleShade = true;

    [InputParameter("Rolling candle tape bursts", 88)]
    public bool RollingCandleBursts = true;

    [InputParameter("Rolling candle tape burst: a side's prints within (ms)", 89, 50, 10_000, 50, 0)]
    public int RollingCandleBurstGapMs = 1000;

    [InputParameter("Rolling candle tape burst: at (times the typical rate bought or sold)", 90, 1, 50, 0.5, 1)]
    public double RollingCandleBurstMultiple = 3;

    [InputParameter("Rolling candle tape burst: at least (shares)", 91, 0, 1_000_000, 100, 0)]
    public int RollingCandleBurstMinShares = 1000;

    [InputParameter("Show the last reverse split (daily charts)", 95)]
    public bool ShowReverseSplit = true;

    [InputParameter("Show offerings filed (daily charts)", 96)]
    public bool ShowOfferings = true;

    [InputParameter("MACD-V crossovers", 97, variants: new object[]
    {
        "On 1-minute charts", MacdVOneMinute,
        "On every chart", MacdVEveryChart,
        "Off", MacdVOff,
    })]
    public int MacdVCrossovers = MacdVOneMinute;

    // Off by default (your request, 2026-12-02), its value area with it. A new name, so a workspace that saved it on
    // doesn't keep it.
    [InputParameter("Dynamic VPOC (intraday charts)", 98)]
    public bool ShowVpoc = false;

    [InputParameter("VPOC starts over", 99, variants: new object[]
    {
        "Once a day, at 4:00 ET", VwapFrom4,
        "Each session: 4:00, 9:30 and 16:00 ET", VwapEachSession,
        "Once a day, at 9:30 ET", VwapFrom930,
    })]
    public int VpocStarts = VwapFrom4;

    [InputParameter("VPOC trading days", 100, 1, 10, 1, 0)]
    public int VpocDays = 3;

    [InputParameter("VPOC price step (0 = automatic)", 101, 0, 1000, 0.01, 4)]
    public double VpocStep = 0;

    // Calm ones (your choice, 2026-11-25, in place of a bright magenta and teal). New names, not "VPOC colour", "VPOC
    // width" and "VPOC value area colour": workspaces saved those with the bright ones, and keeping the names would
    // bring them back.
    [InputParameter("VPOC line colour", 102)]
    public Color VpocColour = Color.FromArgb(176, 128, 158);

    [InputParameter("VPOC line width", 103, 1, 10, 1, 0)]
    public int VpocWidth = 1;

    [InputParameter("VPOC value area", 104)]
    public bool ShowVpocValueArea = true;

    [InputParameter("VPOC value area (% of volume)", 105, 1, 100, 1, 0)]
    public int VpocValueAreaPercent = 70;

    [InputParameter("VPOC value area line colour", 106)]
    public Color VpocValueAreaColour = Color.FromArgb(96, 104, 120);

    // FRVP's settings, as TradingView names them, with its defaults and the colours of its help pages' screenshots.
    [InputParameter("FRVP: fixed range volume profiles", 110)]
    public bool ShowFixedRanges = true;

    [InputParameter("FRVP rows layout", 111, variants: new object[]
    {
        "Number of rows", FixedRangeNumberOfRows,
        "Ticks per row", FixedRangeTicksPerRow,
    })]
    public int FixedRangeLayout = FixedRangeNumberOfRows;

    [InputParameter("FRVP row size", 112, 1, 1_000_000, 1, 0)]
    public int FixedRangeRowSize = 24;

    [InputParameter("FRVP value area volume (%)", 113, 0, 100, 1, 0)]
    public int FixedRangeValueArea = 70;

    [InputParameter("FRVP width (% of the box)", 114, 1, 100, 1, 0)]
    public int FixedRangeWidth = 30;

    [InputParameter("FRVP placement", 115, variants: new object[]
    {
        "Left", FixedRangeOnLeft,
        "Right", FixedRangeOnRight,
    })]
    public int FixedRangePlacement = FixedRangeOnLeft;

    // Up and down in the green and red everything uses (your choice, 2026-12-02; cyan and pink before), at the same strengths.
    [InputParameter("FRVP up volume", 116)]
    public Color FixedRangeUp = Color.FromArgb(107, 0, 189, 139);

    [InputParameter("FRVP down volume", 117)]
    public Color FixedRangeDown = Color.FromArgb(107, 220, 31, 78);

    [InputParameter("FRVP value area up", 118)]
    public Color FixedRangeValueUp = Color.FromArgb(161, 0, 189, 139);

    [InputParameter("FRVP value area down", 119)]
    public Color FixedRangeValueDown = Color.FromArgb(161, 220, 31, 78);

    [InputParameter("FRVP POC", 120)]
    public bool FixedRangeShowPoc = true;

    [InputParameter("FRVP POC colour", 121)]
    public Color FixedRangePoc = Color.FromArgb(242, 242, 242);

    // Dotted and on (your request, 2026-12-04), in the light grey of the theme's text. New names, not "FRVP VAH", "FRVP
    // VAL" and "FRVP VAH and VAL colour": workspaces saved those off, and keeping the names would keep them off.
    [InputParameter("FRVP VAH line (dotted)", 122)]
    public bool FixedRangeShowVah = true;

    [InputParameter("FRVP VAL line (dotted)", 123)]
    public bool FixedRangeShowVal = true;

    [InputParameter("FRVP VAH and VAL line colour", 124)]
    public Color FixedRangeValueLines = Color.FromArgb(180, 180, 180);

    [InputParameter("FRVP histogram box", 125)]
    public Color FixedRangeBox = Color.FromArgb(10, 0, 189, 139);

    // The depth ladder (DepthLadderView, your request, 2026-11-30): the Market Depth panel's book on the chart, bids and
    // asks coloured on one scale. Only while that stock's Market Depth is open: it never asks for depth itself.
    [InputParameter("Depth ladder (while this stock's Market Depth is open)", 130)]
    public bool ShowDepthLadder = true;

    // On 10-second and 1-minute charts only by default (your request, 2026-12-02), with its readouts and LULD bands.
    [InputParameter("Depth ladder shows on", 129, variants: new object[]
    {
        "10-second and 1-minute charts", DepthLadderOnFastCharts,
        "Every chart", DepthLadderOnEveryChart,
    })]
    public int DepthLadderCharts = DepthLadderOnFastCharts;

    private const int DepthLadderOnFastCharts = 0;
    private const int DepthLadderOnEveryChart = 1;

    // The stock's usual book by default (your choice, 2026-12-01: "there doesn't need to be a full, just a baseline"):
    // a level the size of the book's median now at a set length (your choice the same day, over the usual average of the
    // last 30 minutes), others in proportion with no top. Before
    // that the same day, time to clear, after the largest size on either side, the last minute's volume, the price tier
    // and 1% of the float on 11-30. A new name each time, so a workspace that saved an earlier default doesn't keep it.
    [InputParameter("Depth ladder bars by", 131, variants: new object[]
    {
        "The book's median bar (log, no top)", DepthLadderBaseline,
        "Seconds of trading to clear it", DepthLadderTimeToClear,
        "A share of the stock's float", DepthLadderFloat,
        "A size for the stock's price tier", DepthLadderTiers,
        "The last minute's traded volume", DepthLadderMinuteVolume,
        "The largest size on either side", DepthLadderLargest,
    })]
    public int DepthLadderColours = DepthLadderBaseline;

    // 20 pixels (your choice, 2026-12-01, from 40): the median bar is that long and each doubling adds as much again, as
    // the length is logarithmic (the same day). A new name each time, so a workspace that saved an earlier one doesn't keep it.
    [InputParameter("Depth ladder: median bar, and each doubling, adds (pixels)", 152, 5, 400, 5, 0)]
    public int DepthLadderUsualLength = 20;

    [InputParameter("Depth ladder: bids and asks against usual (top right)", 153)]
    public bool DepthLadderBookReadout = true;

    // A minute (your choice, 2026-12-01, over the median right now): steadier, and a book thickening or thinning shows.
    [InputParameter("Depth ladder: median bar over the last (seconds, 0 = right now)", 154, 0, 600, 5, 0)]
    public int DepthLadderMedianSeconds = 60;

    // The tape's net buy/sell acceleration under the readout (your request, 2026-12-01), marked past 0.85 either way, the
    // 5% most extreme on the ladder recordings that day.
    [InputParameter("Depth ladder: net buy/sell acceleration (under the readout)", 155)]
    public bool DepthLadderFlow = true;

    [InputParameter("Depth ladder: net acceleration marked past (either way)", 156, 0.1, 5, 0.05, 2)]
    public double DepthLadderFlowMark = 0.85;

    [InputParameter("Depth ladder: net acceleration weighs prints by aggression", 157)]
    public bool DepthLadderFlowByAggression = true;

    // The book's depth OFI over the last 10 seconds under the readout (your request, 2026-12-01), marked past the stock's
    // own 5% most extreme over the last 30 minutes (the same day; DepthOfi).
    [InputParameter("Depth ladder: depth OFI, last 10 s (under the readout)", 158)]
    public bool DepthLadderOfi = true;

    // 5 seconds (your choice, 2026-12-01, after 30 and then 10 on 11-30): half a 10-second bar of all trading. A new name
    // each time, so a workspace that saved an earlier default doesn't keep it.
    [InputParameter("Depth ladder full colour from (seconds to clear)", 142, 1, 600, 1, 0)]
    public double DepthLadderFullSeconds = 5;

    [InputParameter("Depth ladder faintest at (seconds of trading to clear)", 143, 0.1, 60, 0.1, 1)]
    public double DepthLadderFaintSeconds = 1;

    [InputParameter("Depth ladder full colour at (% of the float)", 141, 0.01, 100, 0.01, 2)]
    public double DepthLadderFloatPercent = 1;

    // 10% of the minute's volume, as the tape's big print (your choice, 2026-11-30, after the whole minute's, half, a
    // quarter and 5% the same day). A new name each time, so a workspace that saved an earlier default doesn't keep it.
    [InputParameter("Depth ladder full colour at (portion of the last minute's volume)", 140, 0.01, 20, 0.01, 2)]
    public double DepthLadderVolumeMultiple = 0.1;

    [InputParameter("Depth ladder tier: under $1, full colour at (shares)", 132, 100, 100_000_000, 100, 0)]
    public int DepthLadderUnder1 = 50_000;

    [InputParameter("Depth ladder tier: $1 to $5 (shares)", 133, 100, 100_000_000, 100, 0)]
    public int DepthLadderUnder5 = 20_000;

    [InputParameter("Depth ladder tier: $5 to $20 (shares)", 134, 100, 100_000_000, 100, 0)]
    public int DepthLadderUnder20 = 5_000;

    [InputParameter("Depth ladder tier: $20 and up (shares)", 135, 100, 100_000_000, 100, 0)]
    public int DepthLadderOver20 = 2_000;

    // 180 pixels (your request, 2026-12-01, from 120): only how long a full-colour bar is drawn. A new name, so a
    // workspace that saved 120 doesn't keep it.
    [InputParameter("Depth ladder width (pixels at full colour)", 136, 20, 600, 5, 0)]
    public int DepthLadderWidth = 180;

    // Webull's green and red, as the Quantower theme uses (your choice, 2026-12-02).
    [InputParameter("Depth ladder bid colour", 137)]
    public Color DepthLadderBid = Color.FromArgb(0, 189, 139);

    [InputParameter("Depth ladder ask colour", 138)]
    public Color DepthLadderAsk = Color.FromArgb(220, 31, 78);

    [InputParameter("Depth ladder sizes (in hundreds, as Market Depth shows them)", 139)]
    public bool DepthLadderSizes = true;

    // No numbers under 10 (your request, 2026-11-30); the bars still show.
    [InputParameter("Depth ladder sizes shown from (hundreds)", 144, 1, 1_000_000, 1, 0)]
    public int DepthLadderLeastSize = 10;

    // Persistence and pulls (your choice, 2026-11-30, after recording TPST and TWG: most levels that gave way at the front
    // were pulled, not traded). A level's bar is solid only for the size it's kept this long, hollow beyond; size pulled
    // without trading is marked; a level trading and holding gets a bright edge.
    [InputParameter("Depth ladder: size counts once it has stayed (seconds)", 145, 0, 30, 0.5, 1)]
    public double DepthLadderSettleSeconds = 2;

    [InputParameter("Depth ladder: mark size pulled without trading", 146)]
    public bool DepthLadderPulls = true;

    [InputParameter("Depth ladder pulled colour", 147)]
    public Color DepthLadderPulled = Color.FromArgb(255, 193, 7);

    [InputParameter("Depth ladder: mark levels trading and holding", 148)]
    public bool DepthLadderAbsorbing = true;

    [InputParameter("Depth ladder trading and holding colour", 149)]
    public Color DepthLadderAbsorbed = Color.FromArgb(235, 235, 235);

    // The LULD bands from the depth book, as dashed lines with their prices at the right edge (your request, 2026-12-01).
    // On by default (your choice, 2026-12-04: "Yes, default on"; off from 2026-12-02). A new name again, so a workspace
    // that saved them off under "Depth ladder: LULD band lines and prices" doesn't keep them off.
    [InputParameter("Depth ladder: LULD bands on the chart", 150)]
    public bool DepthLadderLuld = true;

    [InputParameter("Depth ladder LULD colour", 151)]
    public Color DepthLadderLuldColour = Color.FromArgb(206, 147, 216);

    // The tape on the chart (TapeView, your request, 2026-11-30): a time and sales list and each print as a dot at its
    // price, each with its own switch.
    // On 10-second charts only by default (your choice, 2026-11-30).
    [InputParameter("Tape shows on", 159, variants: new object[]
    {
        "10-second charts", TapeOnTenSeconds,
        "Every chart", TapeOnEveryChart,
    })]
    public int TapeCharts = TapeOnTenSeconds;

    [InputParameter("Tape: time and sales list", 160)]
    public bool ShowTapeList = true;

    [InputParameter("Tape list rows", 161, 1, 60, 1, 0)]
    public int TapeRows = 15;

    [InputParameter("Tape list corner", 162, variants: new object[]
    {
        "Bottom left", ScalpFeedIndicators.TapeCorner.BottomLeft,
        "Top left", ScalpFeedIndicators.TapeCorner.TopLeft,
        "Bottom right", ScalpFeedIndicators.TapeCorner.BottomRight,
        "Top right", ScalpFeedIndicators.TapeCorner.TopRight,
    })]
    public int TapeListCorner = ScalpFeedIndicators.TapeCorner.BottomLeft;

    [InputParameter("Tape: prints as dots at their price", 163)]
    public bool ShowTapeDots = true;

    // 2 seconds (your request, 2026-12-02: "make the dots go away faster", from 5). A new name, so a workspace that saved
    // the 5 doesn't keep it.
    [InputParameter("Tape dots fade out over (seconds)", 164, 1, 60, 0.5, 1)]
    public double TapeFadeSeconds = 2;

    // 30 pixels (your request, 2026-12-02: "dont want the dots to go so far out", from 80). A new name, so a workspace
    // that saved the 80 doesn't keep it.
    [InputParameter("Tape dots drift left up to (pixels)", 165, 0, 600, 5, 0)]
    public int TapeTrailWidth = 30;

    // The very right edge, over the depth ladder (your choice, 2026-12-01, back from 5% in). A new name, so a workspace
    // that saved the 5% doesn't keep it.
    [InputParameter("Tape dots end in from the right edge (% of the chart's width, 0 = the edge)", 170, 0, 90, 1, 0)]
    public double TapeDotsGapPercent = 0;

    // 10% of the minute's volume (your choice, 2026-11-30, back from 5% the same day). A new name each time, so a
    // workspace that saved an earlier default doesn't keep it.
    [InputParameter("Tape big print at (share of the last minute's volume)", 166, 0.01, 5, 0.01, 2)]
    public double TapeBigShare = 0.1;

    // A big print by how unusual it is for the stock (your choice, 2026-11-30): its top 1% of round-lot prints in the
    // last 30 minutes. The minute's-volume rule above is still there to pick, and stands in until there are 50 prints.
    [InputParameter("Tape big print by", 171, variants: new object[]
    {
        "The stock's biggest prints (last 30 min)", ScalpFeedIndicators.TapeBig.Stock,
        "Share of the last minute's volume", ScalpFeedIndicators.TapeBig.MinuteVolume,
    })]
    public int TapeBigBy = ScalpFeedIndicators.TapeBig.Stock;

    // Zoomed out past this, 10-second candles go under a pixel wide and look broken up (your request, 2026-12-01: "the
    // last 2 ticks of scrolling"; 3 px stops two steps short of Quantower's own end, 2 and 1). ZoomGuard drops the wheel
    // events that would zoom out further; 0 turns it off.
    [InputParameter("Chart zooms out no further than (pixels per candle, 0 = no limit)", 180, 0, 20, 1, 0)]
    public int MinCandleWidth = 3;

    // Which way zooms out is set rather than learned (your choice, 2026-12-01), as learning it mistook a zoom-in for one.
    [InputParameter("Zooming out is the wheel or swipe turning", 181, variants: new object[]
    {
        "Down", ZoomOutDown,
        "Up", ZoomOutUp,
    })]
    public int ZoomOutDirection = ZoomOutDown;

    private const int ZoomOutDown = 0;
    private const int ZoomOutUp = 1;

    [InputParameter("Tape big print: the stock's top (% of its prints)", 172, 0.1, 50, 0.1, 1)]
    public double TapeBigTopPercent = 1;

    // No odd lots on the chart's tape list or dots (your request, 2026-12-02); 0 shows every print again.
    [InputParameter("Tape hides prints under (shares, 0 = show all)", 173, 0, 100000, 1, 0)]
    public int TapeMinShares = 100;

    // Webull's green and red, as the Quantower theme uses (your choice, 2026-12-02).
    [InputParameter("Tape buy colour (at or above the ask)", 167)]
    public Color TapeBuy = Color.FromArgb(0, 189, 139);

    [InputParameter("Tape sell colour (at or below the bid)", 168)]
    public Color TapeSell = Color.FromArgb(220, 31, 78);

    [InputParameter("Tape colour between the bid and ask", 169)]
    public Color TapeBetween = Color.FromArgb(150, 150, 150);

    private const int TapeOnTenSeconds = 0;
    private const int TapeOnEveryChart = 1;

    private const int DepthLadderLargest = ScalpFeedIndicators.DepthLadderScale.Largest;
    private const int DepthLadderTiers = ScalpFeedIndicators.DepthLadderScale.Tiers;
    private const int DepthLadderMinuteVolume = ScalpFeedIndicators.DepthLadderScale.MinuteVolume;
    private const int DepthLadderFloat = ScalpFeedIndicators.DepthLadderScale.Float;
    private const int DepthLadderTimeToClear = ScalpFeedIndicators.DepthLadderScale.TimeToClear;
    private const int DepthLadderBaseline = ScalpFeedIndicators.DepthLadderScale.Baseline;

    private const int FixedRangeNumberOfRows = 0;
    private const int FixedRangeTicksPerRow = 1;
    private const int FixedRangeOnLeft = 0;
    private const int FixedRangeOnRight = 1;

    private const int MacdVOff = 0;
    private const int MacdVOneMinute = 1;
    private const int MacdVEveryChart = 2;

    private RollingCandleView rollingCandle;
    private readonly DailyMarks dailyMarks = new();
    private readonly MacdVMarks macdV = new();
    private VpocView vpoc;
    private FixedRangeView fixedRanges;
    private DepthLadderView depthLadder;
    private TapeView tapeView;
    private ZoomGuard zoomGuard;
    private bool showTape;
    private bool showDepthLadder;
    private Indicator macdVBuiltIn;
    private bool showMacdV;

    // One per moving average line, in the order the lines were added.
    private readonly Indicator[] averages = new Indicator[5];
    private readonly int[] periods = new int[5];
    private SessionVwap vwap;
    private readonly HashSet<DateTime> vwapStartsLogged = new();
    private string shortName = "MAs";

    // Colour trace: which instance, and what the lines held when last logged.
    private static int instances;
    private readonly int instance = Interlocked.Increment(ref instances);
    private Color[] seenColours;
    private string lastSaved;

    public KeyMovingAverages()
    {
        this.Name = "Key Moving Averages";
        this.Description = "EMA 9, 20 and 200, simple MA 50 and 200, and a session VWAP, each on or off, with its own colour, width and style; a live rolling candle of the last N seconds; the last reverse split and offerings filed, marked on daily charts; MACD-V's crossovers, marked on the candles; a dynamic VPOC with its value area on intraday charts; fixed range volume profiles you place; the market depth as a ladder at the right edge, bids and asks coloured on one scale, while the stock's Market Depth is open; and the tape, as a time and sales list and as dots at each print's price";

        this.AddLineSeries("EMA 9", Color.Gold, 1, LineStyle.Solid);
        this.AddLineSeries("EMA 20", Color.DeepSkyBlue, 1, LineStyle.Solid);
        this.AddLineSeries("EMA 200", Color.MediumPurple, 2, LineStyle.Solid);
        this.AddLineSeries("MA 50", Color.Orange, 1, LineStyle.Solid);
        this.AddLineSeries("MA 200", Color.FromArgb(220, 31, 78), 2, LineStyle.Solid);
        this.AddLineSeries("VWAP", Color.Magenta, 2, LineStyle.Solid);

        this.SeparateWindow = false;
    }

    /// <summary>The chart legend's name: which lines are on, with their periods.</summary>
    public override string ShortName => this.shortName;

    /// <summary>
    /// Unchanged behaviour; logs the line colours going in and out, to find where a colour change is lost.
    /// Quantower reads this for the settings window and for each workspace save, and sets it on OK and on load.
    /// </summary>
    public override IList<SettingItem> Settings
    {
        get
        {
            var value = base.Settings;
            string colours = ColoursIn(value);
            if (colours != this.lastSaved)
            {
                this.lastSaved = colours;
                this.Trace("read", colours);
            }
            return value;
        }
        set
        {
            this.Trace("applying", ColoursIn(value));
            base.Settings = value;
            this.Trace("applied", this.LineColours());
        }
    }

    protected override void OnInit()
    {
        this.Trace("init", this.LineColours());

        var lines = new (bool On, int Period, string Kind)[]
        {
            (this.ShowEma9, this.Ema9Period, Ema),
            (this.ShowEma20, this.Ema20Period, Ema),
            (this.ShowEma200, this.Ema200Period, Ema),
            (this.ShowSma50, this.Sma50Period, Sma),
            (this.ShowSma200, this.Sma200Period, Sma),
        };

        var shown = new List<string>();
        for (int i = 0; i < lines.Length; i++)
        {
            var (on, period, kind) = lines[i];
            this.periods[i] = Math.Max(1, period);

            // Off means not drawn, not in the legend, and not worked out at all.
            this.LinesSeries[i].Visible = on;
            if (!on)
                continue;

            this.averages[i] = kind == Ema
                ? Core.Instance.Indicators.BuiltIn.EMA(this.periods[i], this.SourcePrice)
                : Core.Instance.Indicators.BuiltIn.SMA(this.periods[i], this.SourcePrice);
            this.AddIndicator(this.averages[i]);
            shown.Add($"{kind} {this.periods[i]}");
        }

        this.LinesSeries[VwapLine].Visible = this.ShowVwap;
        if (this.ShowVwap)
        {
            var premarket = new TimeSpan(4, 0, 0);
            var open = new TimeSpan(9, 30, 0);
            var afterHours = new TimeSpan(16, 0, 0);
            (this.vwap, string label) = this.VwapStarts switch
            {
                VwapFrom4 => (new SessionVwap(premarket), "VWAP from 4:00 ET"),
                VwapFrom930 => (new SessionVwap(open), "VWAP from 9:30 ET"),
                _ => (new SessionVwap(premarket, open, afterHours), "VWAP"),
            };
            shown.Add(label);
        }

        if (this.ShowRollingCandle)
        {
            this.rollingCandle ??= new RollingCandleView(this, () => this.Count > 0 ? this.Time() : null, () => ChartScale.Converter(this));
            this.rollingCandle.Start(this.Symbol, this.RollingCandleSeconds, this.RollingCandleTypicalMinutes,
                this.RollingCandleFullMultiple, this.RollingCandleGlowMultiple, this.RollingCandleMinShares, this.RollingCandleWidth,
                this.RollingCandleShade, this.RollingCandleBursts, this.RollingCandleBurstGapMs, this.RollingCandleBurstMultiple, this.RollingCandleBurstMinShares);
            shown.Add($"{Math.Max(1, this.RollingCandleSeconds)}s candle");
        }

        this.showMacdV = this.MacdVCrossovers == MacdVEveryChart
            || (this.MacdVCrossovers == MacdVOneMinute && this.HistoricalData?.Aggregation is HistoryAggregationTime time && time.Period == Period.MIN1);
        if (this.showMacdV)
        {
            this.macdVBuiltIn = this.macdV.Start();
            if (this.macdVBuiltIn != null)
                this.AddIndicator(this.macdVBuiltIn);
            shown.Add("MACD-V crossovers");
        }

        if (this.ShowVpoc)
        {
            TimeSpan premarket = new(4, 0, 0), open = new(9, 30, 0), afterHours = new(16, 0, 0);
            TimeSpan[] starts = this.VpocStarts switch
            {
                VwapEachSession => [premarket, open, afterHours],
                VwapFrom930 => [open],
                _ => [premarket],
            };
            this.vpoc ??= new VpocView(this);
            this.vpoc.Start(
                new VpocSettings(this.VpocStep > 0 ? Math.Max(0.0001, this.VpocStep) : 0, this.VpocValueAreaPercent / 100.0, starts, Math.Max(1, this.VpocDays)),
                new VpocLook(this.VpocColour, Math.Max(1, this.VpocWidth), this.ShowVpocValueArea, this.VpocValueAreaColour));
            shown.Add("VPOC");
        }

        if (this.ShowFixedRanges)
        {
            this.fixedRanges ??= new FixedRangeView(this);
            this.fixedRanges.Start(new FixedRangeLook(
                this.FixedRangeRowSize,
                this.FixedRangeLayout == FixedRangeTicksPerRow,
                this.FixedRangeValueArea / 100.0,
                this.FixedRangeWidth,
                this.FixedRangePlacement == FixedRangeOnRight,
                this.FixedRangeUp,
                this.FixedRangeDown,
                this.FixedRangeValueUp,
                this.FixedRangeValueDown,
                this.FixedRangeShowPoc,
                this.FixedRangePoc,
                this.FixedRangeShowVah,
                this.FixedRangeShowVal,
                this.FixedRangeValueLines,
                this.FixedRangeBox));
        }

        var chartPeriod = (this.HistoricalData?.Aggregation as HistoryAggregationTime)?.Period;
        bool fastChart = chartPeriod is { } p && ((p.BasePeriod == BasePeriod.Second && p.PeriodMultiplier == 10) || p == Period.MIN1);
        this.showDepthLadder = this.ShowDepthLadder && (this.DepthLadderCharts == DepthLadderOnEveryChart || fastChart);
        if (this.showDepthLadder)
        {
            this.depthLadder ??= new DepthLadderView(this);
            this.depthLadder.Start(this.Symbol, new DepthLadderLook(
                Math.Max(20, this.DepthLadderWidth),
                this.DepthLadderColours,
                [(1, this.DepthLadderUnder1), (5, this.DepthLadderUnder5), (20, this.DepthLadderUnder20), (double.PositiveInfinity, this.DepthLadderOver20)],
                Math.Max(0.01, this.DepthLadderVolumeMultiple),
                Math.Clamp(this.DepthLadderFloatPercent, 0.01, 100) / 100,
                Math.Clamp(this.DepthLadderFaintSeconds, 0.1, 60),
                Math.Max(Math.Clamp(this.DepthLadderFullSeconds, 1, 600), Math.Clamp(this.DepthLadderFaintSeconds, 0.1, 60) * 2),
                this.DepthLadderBid,
                this.DepthLadderAsk,
                this.DepthLadderSizes,
                Math.Max(1, this.DepthLadderLeastSize),
                Math.Clamp(this.DepthLadderSettleSeconds, 0, 30),
                this.DepthLadderPulls,
                this.DepthLadderPulled,
                this.DepthLadderAbsorbing,
                this.DepthLadderAbsorbed,
                this.DepthLadderLuld,
                this.DepthLadderLuldColour,
                Math.Max(5, this.DepthLadderUsualLength),
                this.DepthLadderBookReadout,
                Math.Clamp(this.DepthLadderMedianSeconds, 0, 600),
                this.DepthLadderFlow,
                Math.Clamp(this.DepthLadderFlowMark, 0.1, 5),
                this.DepthLadderFlowByAggression,
                this.DepthLadderOfi));
            shown.Add("depth ladder");
        }

        this.showTape = (this.ShowTapeList || this.ShowTapeDots)
            && (this.TapeCharts == TapeOnEveryChart
                || (this.HistoricalData?.Aggregation is HistoryAggregationTime tenSeconds
                    && tenSeconds.Period.BasePeriod == BasePeriod.Second && tenSeconds.Period.PeriodMultiplier == 10));
        if (this.showTape)
        {
            this.tapeView ??= new TapeView(this);
            this.tapeView.Start(this.Symbol, new TapeLook(
                this.ShowTapeList,
                Math.Clamp(this.TapeRows, 1, 60),
                this.TapeListCorner,
                this.ShowTapeDots,
                (long)(Math.Max(1, this.TapeFadeSeconds) * 1000),
                Math.Max(0, this.TapeTrailWidth),
                this.showDepthLadder ? Math.Max(20, this.DepthLadderWidth) : 0,
                Math.Clamp(this.TapeDotsGapPercent, 0, 90),
                this.TapeBigBy,
                Math.Clamp(this.TapeBigTopPercent, 0.1, 50) / 100,
                Math.Max(0.01, this.TapeBigShare),
                this.TapeBuy,
                this.TapeSell,
                this.TapeBetween,
                Math.Max(0, this.TapeMinShares)));
            shown.Add("tape");
        }

        this.zoomGuard ??= new ZoomGuard(this);
        this.zoomGuard.Start(this.MinCandleWidth, this.ZoomOutDirection == ZoomOutDown);

        this.shortName = shown.Count > 0 ? $"MAs ({string.Join(", ", shown)})" : "MAs (none)";
        this.Trace("init done", this.LineColours());
        this.seenColours = this.LinesSeries.Select(l => l.Color).ToArray();
    }

    public override void OnPaintChart(PaintChartEventArgs args)
    {
        base.OnPaintChart(args);
        if (this.ShowReverseSplit || this.ShowOfferings)
            this.dailyMarks.Paint(args, this.CurrentChart, this.HistoricalData, this.Symbol?.Name, this.ShowReverseSplit, this.ShowOfferings);
        if (this.ShowFixedRanges)
            this.fixedRanges?.Paint(args);
        if (this.ShowVpoc)
            this.vpoc?.Paint(args);
        if (this.showMacdV)
            this.macdV.Paint(args, this.CurrentChart, this.HistoricalData, this.Symbol?.Name, ChartScale.Converter(this));
        if (this.ShowRollingCandle)
            this.rollingCandle?.Paint(args);
        if (this.showDepthLadder)
            this.depthLadder?.Paint(args);
        if (this.showTape)
            this.tapeView?.Paint(args);
        this.zoomGuard?.Paint();
    }

    protected override void OnUpdate(UpdateArgs args)
    {
        this.MatchSymbolDecimals();

        // A colour that changes without going through Settings.
        if (this.seenColours != null)
        {
            for (int i = 0; i < this.seenColours.Length; i++)
            {
                if (this.LinesSeries[i].Color != this.seenColours[i])
                {
                    this.seenColours = this.LinesSeries.Select(l => l.Color).ToArray();
                    this.Trace("changed while drawing", this.LineColours());
                    break;
                }
            }
        }

        for (int i = 0; i < this.averages.Length; i++)
        {
            // Until a full period of bars exists the average isn't meaningful, so nothing is drawn.
            if (this.averages[i] != null && this.Count >= this.periods[i])
                this.SetValue(this.averages[i].GetValue(), i);
        }

        if (this.showMacdV)
            this.macdV.Update(this.Time(), this.GetPrice(PriceType.High), this.GetPrice(PriceType.Low), this.GetPrice(PriceType.Close));

        if (this.vwap != null)
        {
            DateTime bar = this.Time();
            DateTime previous = this.Count > 1 ? this.Time(1) : default;
            double value = this.vwap.Update(
                bar,
                previous,
                this.GetPrice(PriceType.High),
                this.GetPrice(PriceType.Low),
                this.GetPrice(PriceType.Close),
                this.GetPrice(PriceType.Volume));
            if (!double.IsNaN(value))
            {
                this.SetValue(value, VwapLine);

                // Each day's VWAP is a line of its own: nothing joins it to the day before, so the restart
                // shows even when the two days' VWAPs are close.
                if (this.vwap.BeginsLine(bar))
                {
                    this.SetLineBreak(0, VwapLine);
                    if (previous != default)
                        this.LogVwapStart(bar, value);
                }
            }
        }
    }

    /// <summary>
    /// Shows the lines' values with as many decimals as the ticker's price has now: the symbol's own band
    /// for its latest close (from the connection, 4 under 10 cents, 3 under a dollar, 2 from a dollar up).
    /// Quantower's default for an indicator is one precision for the symbol whatever its price, which put
    /// extra decimals on a $4 stock. Only the display changes; the lines keep their full values.
    /// </summary>
    private void MatchSymbolDecimals()
    {
        try
        {
            double price = this.GetPrice(PriceType.Close);
            var band = price > 0 ? this.Symbol?.FindVariableTick(price) : null;
            if (band != null && band.Precision >= 0 && band.Precision != this.Digits)
                this.Digits = band.Precision;
        }
        catch
        {
            // Quantower's own formatting stays in place if the symbol can't say.
        }
    }

    /// <summary>Says in Quantower's log where each day's VWAP started over, once per day and chart.</summary>
    private void LogVwapStart(DateTime barUtc, double value)
    {
        if (!this.vwapStartsLogged.Add(barUtc))
            return;

        try
        {
            var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
            var utc = DateTime.SpecifyKind(barUtc, DateTimeKind.Utc);
            double before = this.Count > 1 ? this.GetValue(1, VwapLine) : double.NaN;
            Core.Instance.Loggers.Log(
                $"Key Moving Averages: {this.Symbol?.Name} VWAP starts over at {TimeZoneInfo.ConvertTimeFromUtc(utc, eastern):MM-dd HH:mm} ET " +
                $"({utc.ToLocalTime():HH:mm} local): {before:0.####} on the bar before, {value:0.####} now",
                LoggingLevel.System);
        }
        catch
        {
            // Logging must never stop the indicator.
        }
    }

    protected override void OnClear()
    {
        for (int i = 0; i < this.averages.Length; i++)
        {
            if (this.averages[i] == null)
                continue;

            this.RemoveIndicator(this.averages[i]);
            this.averages[i].Dispose();
            this.averages[i] = null;
        }

        if (this.macdVBuiltIn != null)
        {
            this.RemoveIndicator(this.macdVBuiltIn);
            this.macdVBuiltIn.Dispose();
            this.macdVBuiltIn = null;
        }

        this.macdV.Stop();
        this.vpoc?.Stop();
        this.fixedRanges?.Stop();
        this.depthLadder?.Stop();
        this.tapeView?.Stop();
        this.zoomGuard?.Stop();
        this.vwap?.Clear();
        this.vwap = null;
        this.vwapStartsLogged.Clear();
        this.rollingCandle?.Stop();
        this.seenColours = null;
        this.Trace("clear", this.LineColours());
    }

    private string LineColours() => string.Join(" ", this.LinesSeries.Select(l => ColourName(l.Color)));

    /// <summary>The colour each Line_N group carries, or - where the group or its line is missing.</summary>
    private static string ColoursIn(IList<SettingItem> settings)
    {
        if (settings == null)
            return "(none)";

        var names = new List<string>();
        for (int i = 0; i < 6; i++)
        {
            var group = settings.OfType<SettingItemGroup>().FirstOrDefault(g => g.Name == $"Line_{i}");
            var line = (group?.Value as IEnumerable<SettingItem>)?.FirstOrDefault(s => s.Name == "Line");
            names.Add(line?.Value is LineOptions options ? ColourName(options.Color) : "-");
        }
        return string.Join(" ", names);
    }

    private static string ColourName(Color c) => c.IsNamedColor ? c.Name : $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    private void Trace(string step, string colours)
    {
        try
        {
            Core.Instance.Loggers.Log($"Key Moving Averages #{this.instance} colours, {step}: {colours}", LoggingLevel.System);
        }
        catch
        {
            // The trace must never stop the indicator.
        }
    }
}
