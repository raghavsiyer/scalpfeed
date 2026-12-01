namespace ScalpFeedIndicators;

/// <summary>
/// Keeps a chart from zooming out past a set candle width (your request, 2026-12-01): zoomed out further, 10-second
/// candles go under a pixel wide and look broken up, as price jumps between bars show as gaps. Quantower has no zoom
/// limit and an indicator can't set the zoom, but a chart's wheel events reach the indicator first and can be marked
/// handled (NativeMouseEventArgs.Handled). Which wheel gesture zooms, and which way, isn't known: Quantower's settings
/// store the actions as numbers without names, and a touchpad can send either direction for a swipe. So it learns. A
/// wheel event that left the candles narrower marks its modifier keys and direction as zooming out; once candles are at
/// the limit, an event like that is dropped. Nothing else is: scrolling, zooming in and price zoom carry on. Nothing
/// here needs Quantower.
/// </summary>
internal sealed class ZoomLimit
{
    private readonly Dictionary<int, int> zoomsOut = new();
    private int pendingKey = -1;
    private int widthBefore;

    /// <summary>The candle width in pixels it won't zoom out past; 0 is no limit.</summary>
    public int MinWidth { get; set; }

    /// <summary>A wheel gesture: its modifier keys and which way it turned.</summary>
    public static int KeyOf(bool ctrl, bool shift, int delta) => (ctrl ? 4 : 0) | (shift ? 2 : 0) | (delta < 0 ? 1 : 0);

    /// <summary>Whether this gesture has been seen to zoom out.</summary>
    public bool ZoomsOut(int key) => this.zoomsOut.GetValueOrDefault(key) < 0;

    /// <summary>
    /// A wheel event with the candles this wide now: true to drop it. Whatever the last event let through did to the
    /// width is learned first.
    /// </summary>
    public bool Wheel(int key, int width)
    {
        this.Seen(width);
        if (this.MinWidth > 0 && width <= this.MinWidth && this.ZoomsOut(key))
            return true;

        this.pendingKey = key;
        this.widthBefore = width;
        return false;
    }

    /// <summary>The candles' width now, at a paint: what the last event let through did to it.</summary>
    public void Seen(int width)
    {
        if (this.pendingKey < 0 || width == this.widthBefore)
            return;

        this.zoomsOut[this.pendingKey] = Math.Sign(width - this.widthBefore);
        this.pendingKey = -1;
    }
}
