using System.Runtime.InteropServices;
using TradingPlatform.BusinessLayer;
using TradingPlatform.BusinessLayer.Chart;

namespace ScalpFeedIndicators;

/// <summary>
/// Hooks a chart's wheel events to ZoomLimit, but only while its candles are near the limit: within twice the limit
/// and a pixel. Listening all the time made every zoom feel choppier (you, 2026-12-01), as each of a swipe's many wheel
/// events then goes through the indicator, so further out the chart zooms on its own as before. Checked at each paint,
/// which a zoom step brings, and matched to the chart by its ID; unhooked when the indicator's cleared.
/// </summary>
internal sealed class ZoomGuard(Indicator owner)
{
    private const int ControlKey = 0x11;
    private const int ShiftKey = 0x10;
    private const int MostLogged = 6;

    private readonly ZoomLimit limit = new();
    private IChart attached;
    private string attachedId;
    private int logged;

    public void Start(int minWidth) => this.limit.MinWidth = Math.Max(0, minWidth);

    /// <summary>The widest candles it listens at: near enough the limit that a swipe can't jump past it between paints.</summary>
    public static int ListenBelow(int minWidth) => minWidth > 0 ? (2 * minWidth) + 1 : 0;

    /// <summary>At each paint: hooks the chart's wheel when its candles are near the limit, unhooks it when they aren't.</summary>
    public void Paint()
    {
        var chart = owner.CurrentChart;
        int width = chart?.BarsWidth ?? 0;
        bool near = chart != null && this.limit.MinWidth > 0 && width <= ListenBelow(this.limit.MinWidth);
        string id = chart?.ID;

        if (this.attached != null && (!near || id != this.attachedId))
            this.Stop();

        if (near && this.attached == null)
        {
            chart.MouseWheel += this.OnWheel;
            this.attached = chart;
            this.attachedId = id;
            this.Log($"zoom limit listening at {width} px candles (limit {this.limit.MinWidth})");
        }

        if (this.attached != null)
            this.limit.Seen(width);
    }

    public void Stop()
    {
        if (this.attached == null)
            return;

        this.attached.MouseWheel -= this.OnWheel;
        this.attached = null;
        this.attachedId = null;
        this.Log("zoom limit stopped listening");
    }

    private void OnWheel(object sender, ChartMouseNativeEventArgs e)
    {
        try
        {
            var chart = this.attached;
            if (chart == null || e == null)
                return;

            int key = ZoomLimit.KeyOf(Down(ControlKey), Down(ShiftKey), e.Delta);
            if (!this.limit.Wheel(key, chart.BarsWidth))
                return;

            e.Handled = true;
            this.Log($"chart kept from zooming out past {chart.BarsWidth} px candles (limit {this.limit.MinWidth})");
        }
        catch (Exception)
        {
            // Never get in the way of the chart's own handling.
        }
    }

    /// <summary>The first few changes of state, to check how often it hooks and unhooks.</summary>
    private void Log(string what)
    {
        if (this.logged >= MostLogged)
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
