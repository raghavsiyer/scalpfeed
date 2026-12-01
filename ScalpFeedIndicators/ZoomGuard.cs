using System.Runtime.InteropServices;
using TradingPlatform.BusinessLayer;
using TradingPlatform.BusinessLayer.Chart;

namespace ScalpFeedIndicators;

/// <summary>
/// Hooks a chart's wheel events to ZoomLimit, but only while its candles are near the limit: within twice the limit
/// and a pixel. Listening all the time made every zoom feel choppier (you, 2026-12-01), as each of a swipe's many wheel
/// events then goes through the indicator, so further out the chart zooms on its own as before. Checked at each paint,
/// which a zoom step brings, and matched to the chart by its ID; unhooked when the indicator's cleared. The first wheel
/// events at the limit are logged with their direction, to check the direction setting against what the touchpad sends.
/// </summary>
internal sealed class ZoomGuard(Indicator owner)
{
    private const int ControlKey = 0x11;
    private const int ShiftKey = 0x10;
    private const int MostLogged = 12;

    private readonly ZoomLimit limit = new();
    private IChart attached;
    private string attachedId;
    private bool offLogged;
    private int logged;

    /// <summary>Where a direction seen zooming out is kept, so later loads start confirmed: "down" or "up".</summary>
    public static string ConfirmedPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".scalpfeed", "zoom-direction.txt");

    /// <param name="outIsDown">True when the wheel turning down zooms out.</param>
    public void Start(int minWidth, bool outIsDown)
    {
        this.limit.MinWidth = Math.Max(0, minWidth);
        this.limit.OutIsDown = outIsDown;
        this.limit.ConfirmedBefore = ReadConfirmed() == Name(outIsDown);
    }

    private static string Name(bool outIsDown) => outIsDown ? "down" : "up";

    private static string ReadConfirmed()
    {
        try
        {
            return File.Exists(ConfirmedPath) ? File.ReadAllText(ConfirmedPath).Trim() : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Keeps or forgets the confirmed direction, as this chart has just seen it.</summary>
    private void KeepConfirmed()
    {
        try
        {
            if (this.limit.NewlyConfirmed)
            {
                this.limit.Kept();
                File.WriteAllText(ConfirmedPath, Name(this.limit.OutIsDown));
                this.Log($"zoom limit: wheel {Name(this.limit.OutIsDown)} seen zooming out, kept for later loads", always: true);
            }
            else if (this.limit.Off && ReadConfirmed() == Name(this.limit.OutIsDown))
            {
                File.Delete(ConfirmedPath);
            }
        }
        catch (Exception)
        {
            // Only a convenience: the next load confirms it again.
        }
    }

    /// <summary>The widest candles it listens at: near enough the limit that a swipe can't jump past it between paints.</summary>
    public static int ListenBelow(int minWidth) => minWidth > 0 ? (2 * minWidth) + 1 : 0;

    /// <summary>At each paint: hooks the chart's wheel when its candles are near the limit, unhooks it when they aren't.</summary>
    public void Paint()
    {
        var chart = owner.CurrentChart;
        int width = chart?.BarsWidth ?? 0;
        bool near = chart != null && !this.limit.Off && this.limit.MinWidth > 0 && width <= ListenBelow(this.limit.MinWidth);
        string id = chart?.ID;

        if (this.attached != null)
        {
            this.limit.Seen(width);
            this.KeepConfirmed();
        }

        if (this.limit.Off && !this.offLogged)
        {
            this.offLogged = true;
            this.Log("zoom limit off for this chart: the set zoom-out direction was widening the candles, so the direction setting looks the wrong way round", always: true);
        }

        if (this.attached != null && (!near || id != this.attachedId))
            this.Stop();

        if (near && this.attached == null)
        {
            // Another chart may have confirmed the direction since this one loaded.
            this.limit.ConfirmedBefore |= ReadConfirmed() == Name(this.limit.OutIsDown);
            chart.MouseWheel += this.OnWheel;
            this.attached = chart;
            this.attachedId = id;
        }
    }

    public void Stop()
    {
        if (this.attached == null)
            return;

        this.attached.MouseWheel -= this.OnWheel;
        this.attached = null;
        this.attachedId = null;
    }

    private void OnWheel(object sender, ChartMouseNativeEventArgs e)
    {
        try
        {
            var chart = this.attached;
            if (chart == null || e == null)
                return;

            int width = chart.BarsWidth;
            bool ctrl = Down(ControlKey), shift = Down(ShiftKey);
            bool drop = this.limit.Wheel(e.Delta, ctrl, shift, width);
            if (width <= this.limit.MinWidth)
                this.Log($"wheel {(e.Delta < 0 ? "down" : "up")} ({e.Delta}{(ctrl ? ", Ctrl" : "")}{(shift ? ", Shift" : "")}) at {width} px candles: {(drop ? "dropped" : "let through")}");
            if (drop)
                e.Handled = true;
        }
        catch (Exception)
        {
            // Never get in the way of the chart's own handling.
        }
    }

    private void Log(string what, bool always = false)
    {
        if (!always && this.logged >= MostLogged)
            return;

        this.logged++;
        try
        {
            Core.Instance.Loggers.Log($"Key Moving Averages: {owner.Symbol?.Name} {what}", LoggingLevel.System);
        }
        catch
        {
            // Logging must never stop the chart.
        }
    }

    private static bool Down(int key) => (GetKeyState(key) & 0x8000) != 0;

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int virtualKey);
}
