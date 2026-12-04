using System.Collections.Generic;
using System.Threading;
using ScalpFeedVendor.Feed;
using ScalpFeedVendor.Ibkr;
using ScalpFeedVendor.Tastytrade;
using TradingPlatform.BusinessLayer;
using TradingPlatform.BusinessLayer.Integration;

namespace ScalpFeedVendor;

/// <summary>
/// The one connection Quantower sees. tastytrade fills MultiVendor's symbol, quote and history
/// slots and supplies the tape and chart history. IBKR supplies bid, ask, depth and the tape's
/// other venues through the same quote slot, and paper trading through the account and order
/// methods below; IBKR-SEAMS.md lists where each piece plugs in and what must be true before
/// real orders go through it.
/// </summary>
public sealed class ScalpFeedVendor : MultiVendor
{
    public const string VendorName = "ScalpFeed";
    private const string TastytradeKey = "tasty";
    private const string HotkeyHeader = "ScalpFeed hotkey";

    /// <summary>
    /// The order hotkeys (OrderHotkeys): Alt+1 buys $2,000 worth, Alt+2 $1,000, Alt+3 $500 and Alt+0 1 share, at
    /// the ask plus 2.5%; Alt+4 buys $1,000 worth one tick above the bid, resting; Shift+Z sells the whole position and
    /// Shift+X half of it, at the bid minus 2.5%; Shift+C sells half one tick below the ask, resting.
    /// </summary>
    private static readonly IReadOnlyList<OrderHotkey> Hotkeys =
        [OrderHotkey.BuyTwoThousandDollars, OrderHotkey.BuyThousandDollars, OrderHotkey.SellAll, OrderHotkey.SellHalf, OrderHotkey.BuyOne, OrderHotkey.BuyFiveHundredDollars, OrderHotkey.BuyInsideBid,
         OrderHotkey.SellHalfInsideAsk];

    private TastytradeMarketVendor marketData;
    private PaperTrading trading;
    private Action<OrderHotkey> onHotkey;

    public static VendorMetaData GetVendorMetaData() => new()
    {
        VendorName = VendorName,
        VendorDescription = "tastytrade tape and charts, IBKR bid, ask and depth, and IBKR paper trading.",
        GetDefaultConnections = () => new List<ConnectionInfo>
        {
            CreateDefaultConnectionInfo(typeof(ScalpFeedVendor).Assembly, VendorName, VendorName, "scalpfeed.svg", null, true)
        },
        GetConnectionParameters = () => new List<SettingItem>()
    };

    public override ConnectionResult Connect(ConnectRequestParameters connectRequestParameters)
    {
        if (this.marketData == null)
        {
            this.marketData = new TastytradeMarketVendor();
            ((IVendor)this.marketData).Key = TastytradeKey;
            this.RegisterSymbolVendor(this.marketData);
            this.RegisterQuoteVendor(this.marketData);
            this.RegisterHistoryVendor(this.marketData);
        }

        var result = base.Connect(connectRequestParameters);
        if (this.trading == null)
        {
            this.trading = new PaperTrading(this.PushMessage, TastytradeKey, s => this.marketData?.HaltOf(s) ?? (-1, false), (s, on) => this.marketData?.HoldQuote(s, on));
            this.trading.Start();
        }

        this.onHotkey ??= this.OnOrderHotkey;
        HotkeyListener.Shared.Start(Hotkeys, this.onHotkey);
        return result;
    }

    public override void Disconnect()
    {
        if (this.onHotkey != null)
            HotkeyListener.Shared.Release(this.onHotkey);
        this.trading?.Stop();
        this.trading = null;
        base.Disconnect();
    }

    /// <summary>An order hotkey was pressed with Quantower in front: its order goes, or a pop-up says why not.</summary>
    private void OnOrderHotkey(OrderHotkey hotkey)
    {
        var market = this.marketData;
        var paper = this.trading;
        if (!hotkey.Buy)
            paper?.SellPressed();

        // Each depth symbol with the paper account's position and working orders, for a position key.
        List<HotkeyQuote> Depth() => market?.DepthQuotes().Select(q =>
        {
            var (position, buys, sells) = paper?.Exposure(q.Symbol) ?? (0, 0, 0);
            return q with { Position = position, WorkingBuys = buys, WorkingSells = sells };
        }).ToList();

        var depth = Depth();
        // A position key cancels the stock's working orders on the other side first, or IBKR reprices its order away
        // from them and an IOC dies unfilled (LVWR order 394, 2026-11-19); then it looks again, for the position
        // with their fills and the quote now. Shift+Z cancels the working sells too, so it sells what they held.
        if (hotkey.OfPosition > 0 && paper != null && depth is [var only])
        {
            string cancelled = paper.CancelBeforeHotkey(only.Symbol, hotkey.Buy, hotkey.CancelsOwnSide);
            if (cancelled != null)
            {
                Log.Info($"[hotkey] {hotkey.Keys}: {cancelled}");
                depth = Depth();
            }
        }

        (IbkrOrderTicket Ticket, double Quote, string Problem) Decide(double lowest = 0) => depth == null
            ? (null, double.NaN, "market data isn't connected")
            : OrderHotkeys.Decide(hotkey, depth, restriction: IbkrRestrictions.Shared.Reason, lowest: lowest);

        int id = 0;
        IbkrOrderTicket ticket;
        double quote;
        string problem;
        var workFor = OrderHotkeys.WorkFor(hotkey, DateTime.UtcNow);

        // Every buy key goes through HotkeyBuys, one open at a time in a stock; Alt+4's has no working time, so it's left
        // to rest until it fills or is cancelled, as every buy key's is outside 9:30-16:00 ET.
        if (hotkey.Buy && hotkey.OfPosition <= 0 && paper != null && depth is [var stock])
        {
            // It may wait for the last buy's cancel, so it's decided then, on the quote then, for the same stock.
            var bought = paper.BuyFromHotkey(stock.Symbol, workFor, () =>
            {
                depth = Depth();
                return depth is [var now] && now.Symbol != stock.Symbol
                    ? (null, double.NaN, $"the depth changed from {stock.Symbol} to {now.Symbol} before it went")
                    : Decide();
            });
            (id, ticket, quote, problem) = (bought.Id, bought.Ticket, bought.Quote, bought.Problem);
            if (bought.Cleared != null)
                Log.Info($"[hotkey] {hotkey.Keys}: {bought.Cleared}");
        }
        else if (!hotkey.Buy && paper != null)
        {
            // One IBKR refuses for its price is decided again, a moment later, on the quote and position then.
            string pressedOn = depth is [var selling] ? selling.Symbol : null;
            (id, ticket, quote, problem) = paper.SellFromHotkey(
                lowest =>
                {
                    if (!(lowest > 0))
                        return Decide();
                    depth = Depth();
                    return depth is [var now] && now.Symbol == pressedOn ? Decide(lowest) : (null, double.NaN, $"the depth isn't on {pressedOn} any more");
                },
                resent => this.OnSellResent(hotkey, resent));
        }
        else
        {
            (ticket, quote, problem) = Decide();
            if (problem == null)
                (id, problem) = paper == null ? (0, "trading isn't connected") : paper.PlaceFromHotkey(ticket);
        }

        if (problem == null)
        {
            double asked = OrderHotkeys.LimitPrice(quote, hotkey.Buy ? hotkey.Offset : -hotkey.Offset);
            string raised = !ticket.Buy && ticket.LimitPrice > asked ? $", raised from {asked} to Limit Down" : "";
            string how = hotkey.InsideSpread
                ? ticket.Buy ? $"bid {quote} + 1 tick, never above the ask" : $"ask {quote} - 1 tick, never below the bid"
                : $"{(ticket.Buy ? "ask" : "bid")} {quote} {(ticket.Buy ? "+" : "-")} {hotkey.Offset:0.##%}, at most {OrderHotkey.MaxOffset:0.00}{raised}";
            string what = $"{(ticket.Buy ? "buy" : "sell")} {ticket.Quantity:#,0} {ticket.Symbol} {ticket.Tif}{(workFor > TimeSpan.Zero ? $" for {workFor.TotalSeconds:0.##} s" : "")} limit {ticket.LimitPrice} ({how})";
            // Logged only: a pop-up for every order sent was noise (your request, 2026-11-19). One that sent
            // nothing still pops up, silently since 2026-11-23 (FeedAlarm.Muted).
            Log.Info($"[hotkey] {hotkey.Keys}: order {id}, {what}");
        }
        else
        {
            Log.Info($"[hotkey] {hotkey.Keys}: nothing sent, {problem}");
            FeedAlarm.PlayWarning();
            this.PushMessage(MessageDealTicket.CreateRefuseDealTicket(HotkeyHeader, $"{hotkey.Keys}: nothing sent, {problem}."));
        }
    }

    /// <summary>
    /// What came of a sell key's order IBKR refused for its price. One sent again is in the log only, as any order is; a
    /// pop-up says when IBKR's lowest price is over the bid, or why else it wasn't, in place of IBKR's own refusal.
    /// </summary>
    private void OnSellResent(OrderHotkey hotkey, HotkeySells.Resent came)
    {
        try
        {
            string refused = $"[hotkey] {hotkey.Keys}: order {came.Refused} refused, IBKR takes none at or under {came.Past}";
            switch (came.Outcome)
            {
                case HotkeySells.Outcome.Sent:
                    Log.Info($"{refused}; sent again as order {came.Id}, sell {came.Ticket.Quantity:#,0} {came.Symbol} {came.Ticket.Tif} limit {came.Ticket.LimitPrice} (bid {came.Quote})");
                    return;
                case HotkeySells.Outcome.NothingLeft:
                    Log.Info($"{refused}; not sent again, {came.Problem}");
                    return;
                case HotkeySells.Outcome.AboveBid:
                    string over = came.Ticket.LimitPrice > came.Lowest ? "Limit Down" : "IBKR's lowest price for a sell";
                    Log.Info($"{refused}; not sent again, as {over} is {came.Ticket.LimitPrice}, over the bid of {came.Quote}");
                    this.PushMessage(MessageDealTicket.CreateRefuseDealTicket(HotkeyHeader, $"{hotkey.Keys}: {came.Symbol} wasn't sent. {over} is {came.Ticket.LimitPrice} right now, and the bid is {came.Quote}."));
                    return;
                default:
                    Log.Info($"{refused}; not sent again, {came.Problem}");
                    this.PushMessage(MessageDealTicket.CreateRefuseDealTicket(HotkeyHeader, $"{hotkey.Keys}: IBKR takes no sell of {came.Symbol} under {came.Lowest} right now. Nothing was sent again: {came.Problem}."));
                    return;
            }
        }
        catch (Exception ex)
        {
            // It's on a thread of its own, where nothing would catch it.
            Log.Info($"[hotkey] {hotkey.Keys}: order {came.Refused} refused, {came.Outcome}: {ex.GetType().Name} {ex.Message}");
        }
    }

    public override IList<MessageAccount> GetAccounts(CancellationToken token) => this.trading?.GetAccounts() ?? new List<MessageAccount>();

    public override IList<MessageRule> GetRules(CancellationToken token) => this.trading?.GetRules() ?? new List<MessageRule>();

    public override IList<OrderType> GetAllowedOrderTypes(CancellationToken token) => this.trading?.GetAllowedOrderTypes() ?? new List<OrderType>();

    public override IList<MessageOpenOrder> GetPendingOrders(CancellationToken token) => this.trading?.GetPendingOrders() ?? new List<MessageOpenOrder>();

    public override IList<MessageOpenPosition> GetPositions(CancellationToken token) => this.trading?.GetPositions() ?? new List<MessageOpenPosition>();

    // Open P&L in the Positions panel: Quantower asks the connection, as its example connections pass on to their
    // trading part. Without this the Gross P/L column stayed blank (2026-12-04).
    public override PnL CalculatePnL(PnLRequestParameters parameters) => this.trading?.CalculatePnL(parameters) ?? base.CalculatePnL(parameters);

    public override IList<MessageTrade> GetTrades(TradesHistoryRequestParameters parameters) => this.trading?.GetTrades(parameters) ?? new List<MessageTrade>();

    /// <summary>
    /// Says the connection has a trade history to ask for (IBKR's fills, kept by IbkrTrader), so panels that ask for
    /// one, like Account performance, do. Quantower keeps its own copy (your choice, 2026-11-30), since IB Gateway gives
    /// only the executions since midnight, so without one every earlier day was gone after a restart. It isn't to reload
    /// from the server, where a reload could only bring back today and might put that in place of the days kept (what
    /// the setting does isn't documented; this goes by its name).
    /// </summary>
    public override TradesHistoryMetadata GetTradesMetadata() => new() { AllowLocalStorage = true, AllowReloadFromServer = false };

    public override TradingOperationResult PlaceOrder(PlaceOrderRequestParameters parameters) =>
        this.trading?.PlaceOrder(parameters) ?? TradingOperationResult.CreateError(parameters.RequestId, "not connected");

    public override TradingOperationResult ModifyOrder(ModifyOrderRequestParameters parameters) =>
        this.trading?.ModifyOrder(parameters) ?? TradingOperationResult.CreateError(parameters.RequestId, "not connected");

    public override TradingOperationResult CancelOrder(CancelOrderRequestParameters parameters) =>
        this.trading?.CancelOrder(parameters) ?? TradingOperationResult.CreateError(parameters.RequestId, "not connected");

    public override TradingOperationResult ClosePosition(ClosePositionRequestParameters parameters) =>
        this.trading?.ClosePosition(parameters) ?? TradingOperationResult.CreateError(parameters.RequestId, "not connected");
}
