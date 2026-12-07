namespace ScalpFeedVendor.Feed;

/// <summary>
/// Which prints go on the tape. tastytrade marks odd lots invalid, and they're most of a stock's
/// prints by count (AEHL: 84% of IBKR's tape was under 100 shares), so they stay. The other invalid
/// prints (average price, contingent, derivatively priced) can be far from the market and don't.
/// Odd lots do reach chart bars as well, and history leaves them out, so live bars show more
/// volume and sometimes a wider high or low until a reload.
/// </summary>
internal static class PrintFilter
{
    // Beyond the bid and ask carried on the print. In the 2026-11-05 recordings the one print past
    // 2% was a 1-share SPY odd lot 4.9% out. AEHL's furthest was 1.89%, in a fast move, and its
    // valid prints reach past 1% too, so a tighter guard would hide real trades in momentum names.
    private const double MaxBeyondQuote = 0.03;

    public static bool Shows(FeedRow row, double lastPrice) =>
        !row.OffMarket && (row.ValidTick || (row.OddLot && IsBelievable(row.Price, row.Bid, row.Ask, lastPrice)));

    /// <summary>
    /// tastytrade's conditions are four characters, UTP's four levels: settlement, trade-through reason,
    /// extended hours or sequence, and detail. A lower-case detail is an odd lot: o with no other detail,
    /// x an odd-lot cross (a reopening's is @5 x).
    /// </summary>
    public static bool IsTastytradeOddLot(ReadOnlySpan<byte> conditions) =>
        conditions.Length == 4 && conditions[3] is >= (byte)'a' and <= (byte)'z';

    /// <summary>
    /// <see cref="IsOffMarket"/>'s codes at tastytrade's positions, so both feeds hide the same prints, valid
    /// or not (your choice, 2026-12-01): cash, next-day and seller's settlement; derivatively priced and
    /// qualified contingent; extended hours out of sequence; and average price, prior reference price,
    /// contingent and out of sequence, as a round or an odd lot. Not B, which in this layout is a bunched
    /// trade, a regular sale, nor L, Sold Last, a late report still in sequence that IBKR's list keeps too.
    /// </summary>
    public static bool IsTastytradeOffMarket(ReadOnlySpan<byte> conditions)
    {
        if (conditions.Length != 4)
            return false;

        byte detail = conditions[3] is >= (byte)'a' and <= (byte)'z' ? (byte)(conditions[3] - 32) : conditions[3];
        return conditions[0] is (byte)'C' or (byte)'N' or (byte)'R'
            || conditions[1] is (byte)'4' or (byte)'7'
            || conditions[2] == (byte)'U'
            || detail is (byte)'W' or (byte)'P' or (byte)'V' or (byte)'Z';
    }

    /// <summary>
    /// IBKR venues whose prints are all on tastytrade's tape, and reach it sooner: Nasdaq's own
    /// markets, which Nasdaq Last Sale always includes. FINRA isn't here because only part of it is
    /// on that tape, which TapeMerge sorts out print by print.
    /// </summary>
    public static bool IsCarriedByTastytrade(ReadOnlySpan<byte> venue) =>
        venue.SequenceEqual("NASDAQ"u8)
        || venue.SequenceEqual("BEX"u8)
        || venue.SequenceEqual("PSX"u8);

    public const string ReportedVenue = "FINRA";

    /// <summary>IBKR's condition I: an odd lot, which shows on the tape but doesn't count toward LULD.</summary>
    public static bool IsOddLot(ReadOnlySpan<byte> conditions) => conditions.IndexOf((byte)'I') >= 0;

    /// <summary>
    /// Condition 5, Re-Opening Prints, the same code on both SIPs' tapes: the listing market's auction
    /// after a halt or pause. tastytrade sends it as @5 X (round lot) or @5 x (odd lot).
    /// </summary>
    public static bool IsReopening(ReadOnlySpan<byte> conditions) => conditions.IndexOf((byte)'5') >= 0;

    /// <summary>
    /// Condition O, Opening Prints: the listing market's opening cross. On tastytrade's four-character codes it's the
    /// second, where Re-Opening Prints puts its 5 (@5 X), so Nasdaq's opening cross should read @O X. Not yet confirmed:
    /// the depth recordings keep no condition codes. If it reads otherwise, the day's band stays unconfirmed until the
    /// mean first moves its reference (LuldBand).
    /// </summary>
    public static bool IsOpening(ReadOnlySpan<byte> conditions) => conditions.Length > 1 && conditions[1] == (byte)'O';

    /// <summary>
    /// IBKR's condition codes for what tastytrade marks invalid and PrintFilter hides, plus special
    /// settlement and out-of-sequence prints. Codes are one character each, with or without spaces
    /// between them (premarket shows TI and FTI). Odd lots (I), sweeps (F) and extended hours (T)
    /// are ordinary trades and stay.
    /// </summary>
    public static bool IsOffMarket(ReadOnlySpan<byte> conditions)
    {
        foreach (byte code in conditions)
        {
            if (code is (byte)'4' or (byte)'7' or (byte)'W' or (byte)'V' or (byte)'B' or (byte)'P'
                or (byte)'C' or (byte)'N' or (byte)'R' or (byte)'U' or (byte)'Z')
                return true;
        }

        return false;
    }

    public static bool IsBelievable(double price, double bid, double ask, double lastPrice)
    {
        // With nothing to compare against, a print that may be bad stays off the chart.
        double low = bid > 0 ? bid : lastPrice;
        double high = ask > 0 ? ask : lastPrice;

        // A crossed quote spans its two sides. NXXT's reopening on 2026-11-11 printed at 3.45 against a 3.45 bid
        // and a stale 2.54 ask, which hid 140 of its 301 odd lots.
        if (low > high)
            (low, high) = (high, low);

        return low > 0 && high > 0 && price >= low * (1 - MaxBeyondQuote) && price <= high * (1 + MaxBeyondQuote);
    }
}
