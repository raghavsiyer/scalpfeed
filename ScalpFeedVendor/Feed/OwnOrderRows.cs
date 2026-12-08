namespace ScalpFeedVendor.Feed;

/// <summary>
/// Keeps the paper account's own working orders out of the depth (your request, 2026-12-07: "make sure my own orders
/// stay off the quantower order book"). IBKR's paper simulator puts each order into the depth it sends this login,
/// about 30 ms after accepting it, at the price the order works at: its limit, or IBKR's cap where it set one (message
/// 2161), so a buy limited above the ask rests at the ask. The depth recordings to 2026-12-07 show it coming two ways:
/// - In regular hours, mostly as a row of its own with the venue NASDAQ (Nasdaq's real book is NSDQ), sized at 100
///   times the order's open shares, so the depth, in hundreds, shows an order of 5 shares as 5 lots. Every NASDAQ row
///   checked was one of these, and one stayed at its price for as long as the order worked while the market fell away.
/// - Otherwise, mostly before 9:30 and after 16:00 ET, added at its true size into a real venue's row at that price,
///   ARCA's own quote included: the venue's row grows by exactly the order's shares and falls with each fill.
/// NASDAQ rows are left out whole. A real venue's row loses an order's open shares once that row is seen to grow by
/// exactly those shares, on the order's side, at its limit or a less aggressive price, from 0.3 s before to 2 s after
/// the order is first seen working or last seen to fill; that stops when the order is done or the row is gone. Replayed
/// over the recordings, most orders found were found 0 to 80 ms after being seen, and the rest just after a fill, as
/// what was left began to rest. Orders of a multiple of 100 shares aren't looked for in a venue's row (see
/// <see cref="IsRoundLot"/>), nor is an order whose growth isn't seen (one already working when its depth opened, say);
/// those stay in the depth. A real odd-sized order of the same size, side and moment is the one thing that could be
/// taken out by mistake. The depth recordings keep IBKR's rows as they came. One per symbol, used from IBKR's receive
/// thread only.
/// </summary>
internal sealed class OwnOrderRows
{
    /// <summary>The venue IBKR's paper simulator gives an order's own row.</summary>
    public const string PaperVenue = "NASDAQ";

    private static readonly long MatchWindowTicks = TimeSpan.FromSeconds(2).Ticks;
    private static readonly long EarlyTicks = TimeSpan.FromMilliseconds(300).Ticks;
    private const double Same = 1e-9;
    private const double SameShares = 0.5;

    private readonly record struct Level(bool Bid, string Venue, double Price);

    private readonly record struct Growth(long Ticks, Level Level, double Shares);

    private Dictionary<Level, double> before = new();
    private Dictionary<Level, double> current = new();
    private readonly List<Growth> growths = new();
    private readonly Dictionary<int, (long Ticks, double Open)> armed = new();
    private readonly Dictionary<int, Level> taken = new();
    private readonly Dictionary<Level, double> owned = new();
    private readonly List<int> gone = new();

    /// <summary>A working order of the account's, as far as this needs it.</summary>
    /// <param name="Open">Shares still to fill.</param>
    /// <param name="Limit">Its limit; NaN for none (a market order), which matches at any price.</param>
    public readonly record struct Order(int Id, bool Buy, double Open, double Limit);

    /// <summary>Orders found in a venue's row since the last call, for the log: the order, its open shares and where.</summary>
    public List<(int Id, bool Buy, double Shares, string Venue, double Price)> Found { get; } = new();

    /// <summary>NASDAQ rows left out in the last call.</summary>
    public int PaperRowsLeftOut { get; private set; }

    /// <summary>
    /// The book without the account's own orders. <paramref name="working"/> is every working order in this symbol,
    /// done ones left out. Fills <paramref name="bidsOut"/> and <paramref name="asksOut"/>, cleared first, in the
    /// book's order.
    /// </summary>
    public void Filter(long utcTicks, List<IbkrDepthRow> bids, List<IbkrDepthRow> asks, IReadOnlyList<Order> working,
        List<IbkrDepthRow> bidsOut, List<IbkrDepthRow> asksOut)
    {
        this.Found.Clear();
        this.PaperRowsLeftOut = 0;
        this.NoteGrowth(utcTicks, bids, asks);
        this.Match(utcTicks, working);

        this.owned.Clear();
        foreach (var order in working)
        {
            if (this.taken.TryGetValue(order.Id, out var level) && order.Open > 0)
                this.owned[level] = this.owned.GetValueOrDefault(level) + order.Open;
        }

        this.Copy(bids, true, bidsOut);
        this.Copy(asks, false, asksOut);
    }

    private void NoteGrowth(long utcTicks, List<IbkrDepthRow> bids, List<IbkrDepthRow> asks)
    {
        this.current.Clear();
        Sum(bids, true, this.current);
        Sum(asks, false, this.current);
        foreach (var (level, shares) in this.current)
        {
            double grew = shares - this.before.GetValueOrDefault(level);
            if (grew > SameShares && level.Venue != PaperVenue)
                this.growths.Add(new Growth(utcTicks, level, grew));
        }

        (this.before, this.current) = (this.current, this.before);
        for (int i = this.growths.Count - 1; i >= 0; i--)
        {
            if (utcTicks - this.growths[i].Ticks > MatchWindowTicks)
                this.growths.RemoveAt(i);
        }
    }

    private static void Sum(List<IbkrDepthRow> rows, bool bid, Dictionary<Level, double> into)
    {
        foreach (var row in rows)
        {
            if (row.Size > 0)
            {
                var level = new Level(bid, row.Venue ?? "", row.Price);
                into[level] = into.GetValueOrDefault(level) + row.Size;
            }
        }
    }

    private void Match(long utcTicks, IReadOnlyList<Order> working)
    {
        // Orders no longer working, and found ones whose row has gone (filled, or moved by IBKR), are let go.
        this.gone.Clear();
        foreach (var id in this.armed.Keys)
        {
            if (!Contains(working, id))
                this.gone.Add(id);
        }

        foreach (var (id, level) in this.taken)
        {
            if (!this.before.ContainsKey(level))
                this.gone.Add(id);
        }

        foreach (var id in this.gone)
        {
            this.taken.Remove(id);
            if (!Contains(working, id))
                this.armed.Remove(id);
        }

        foreach (var order in working)
        {
            // Looked for from when the order is first seen working, and again from each fill while it isn't found,
            // since what's left of a partly filled order can start resting later.
            bool found = this.taken.ContainsKey(order.Id);
            if (!this.armed.TryGetValue(order.Id, out var arm) || (!found && Math.Abs(arm.Open - order.Open) > SameShares))
                this.armed[order.Id] = arm = (utcTicks, order.Open);
            if (found || !(order.Open > 0) || IsRoundLot(order.Open) || utcTicks - arm.Ticks > MatchWindowTicks)
                continue;

            // The growth can come a little before the order shows as working, or its fill as done, here, since the
            // depth and the orders arrive on different connections.
            for (int i = 0; i < this.growths.Count; i++)
            {
                var g = this.growths[i];
                if (g.Level.Bid == order.Buy && Math.Abs(g.Shares - order.Open) < SameShares && g.Ticks >= arm.Ticks - EarlyTicks
                    && (double.IsNaN(order.Limit) || (order.Buy ? g.Level.Price <= order.Limit + Same : g.Level.Price >= order.Limit - Same)))
                {
                    this.taken[order.Id] = g.Level;
                    this.growths.RemoveAt(i);
                    this.Found.Add((order.Id, order.Buy, order.Open, g.Level.Venue, g.Level.Price));
                    break;
                }
            }
        }
    }

    /// <summary>
    /// A multiple of 100 shares. Real orders of those sizes come all the time: replaying the recordings to 2026-12-07
    /// with the orders' times moved 20 to 90 s, round lots matched by chance about as often as at their true times, odd
    /// sizes under 2% as often.
    /// </summary>
    private static bool IsRoundLot(double shares) => Math.Abs(shares - 100 * Math.Round(shares / 100)) < SameShares;

    private static bool Contains(IReadOnlyList<Order> working, int id)
    {
        foreach (var order in working)
        {
            if (order.Id == id)
                return true;
        }

        return false;
    }

    private void Copy(List<IbkrDepthRow> rows, bool bid, List<IbkrDepthRow> into)
    {
        into.Clear();
        foreach (var row in rows)
        {
            if (row.Venue == PaperVenue)
            {
                this.PaperRowsLeftOut++;
                continue;
            }

            var level = new Level(bid, row.Venue ?? "", row.Price);
            if (this.owned.TryGetValue(level, out double ours) && ours > 0)
            {
                // Taken from the first row at that venue and price; a fill can reach the depth before the order's
                // status does, so ours can be more than the row for a moment, and then the row goes.
                double left = row.Size - ours;
                this.owned[level] = Math.Max(0, ours - row.Size);
                if (left > SameShares)
                    into.Add(row with { Size = left });
                continue;
            }

            into.Add(row);
        }
    }
}
