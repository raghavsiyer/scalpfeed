namespace ScalpFeedIndicators;

/// <summary>
/// Keeps a chart from zooming out past a set candle width (your request, 2026-12-01): zoomed out further, 10-second
/// candles go under a pixel wide and look broken up, as price jumps between bars show as gaps. Quantower has no zoom
/// limit and an indicator can't set the zoom, but a chart's wheel events reach the indicator first and can be marked
/// handled (NativeMouseEventArgs.Handled).
///
/// The direction that zooms out is a setting (your choice, the same day). The first version learned it from how the
/// candle width moved after each event, and a fast swipe fooled it: the width catches up a little after the events
/// that change it, so a zoom-out was put down to the zoom-in after it, and then every direction was dropped at the
/// limit and the chart couldn't be zoomed at all (JEM). Now:
/// - Only the set direction is ever dropped, only on the plain wheel (no Ctrl or Shift), only at or under the limit.
/// - Nothing is dropped until that direction has been seen narrowing the candles, at least twice and twice as often
///   as widening them, as it does on the way down to the limit. So if the setting is the wrong way round, nothing is
///   ever dropped: no limit is better than a chart that's stuck.
/// - Seen widening them three times, more than narrowing, it's taken as the wrong way round and stops for good.
/// Nothing here needs Quantower.
/// </summary>
internal sealed class ZoomLimit
{
    public const int ConfirmAfter = 2;
    public const int ReversedAfter = 3;

    private bool pending;
    private int widthBefore;
    private int narrowed;
    private int widened;

    /// <summary>The candle width in pixels it won't zoom out past; 0 is no limit.</summary>
    public int MinWidth { get; set; }

    /// <summary>True when the wheel turning down (a negative delta) zooms out, false when up does.</summary>
    public bool OutIsDown { get; set; } = true;

    /// <summary>The set direction has been seen zooming out, so it can be dropped at the limit.</summary>
    public bool Confirmed => this.narrowed >= ConfirmAfter && this.narrowed >= 2 * this.widened;

    /// <summary>The set direction has been seen zooming in: the setting's the wrong way round, so nothing is dropped.</summary>
    public bool Off => this.widened >= ReversedAfter && this.widened > this.narrowed;

    /// <summary>Whether this wheel event zooms out, by the setting: plain wheel only.</summary>
    public bool ZoomsOut(int delta, bool ctrl, bool shift) => !ctrl && !shift && delta != 0 && (this.OutIsDown ? delta < 0 : delta > 0);

    /// <summary>
    /// A wheel event with the candles this wide now: true to drop it. What the last zoom-out let through did to the
    /// width is looked at first.
    /// </summary>
    public bool Wheel(int delta, bool ctrl, bool shift, int width)
    {
        this.Seen(width);
        if (this.MinWidth <= 0 || !this.ZoomsOut(delta, ctrl, shift))
            return false;

        if (width <= this.MinWidth && this.Confirmed && !this.Off)
            return true;

        this.pending = true;
        this.widthBefore = width;
        return false;
    }

    /// <summary>The candles' width now, at a paint: what the last zoom-out let through did to it.</summary>
    public void Seen(int width)
    {
        if (!this.pending || width == this.widthBefore)
            return;

        this.pending = false;
        if (width < this.widthBefore)
            this.narrowed++;
        else
            this.widened++;
    }
}
