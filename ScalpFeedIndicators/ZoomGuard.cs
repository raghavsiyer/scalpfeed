using System.Runtime.InteropServices;
using TradingPlatform.BusinessLayer;
using TradingPlatform.BusinessLayer.Chart;

namespace ScalpFeedIndicators;

/// <summary>
/// Hooks a chart's wheel events to ZoomLimit: attached at the chart's first paint, as the chart isn't always there
/// at init, and again if the indicator moves to another chart; detached when the indicator's cleared.
/// </summary>
internal sealed class ZoomGuard(Indicator owner)
{
    private const int ControlKey = 0x11;
    private const int ShiftKey = 0x10;

    private readonly ZoomLimit limit = new();
    private IChart attached;
    private bool logged;

    public void Start(int minWidth) => this.limit.MinWidth = Math.Max(0, minWidth);

    /// <summary>At each paint: attaches to the chart if need be, and tells the limit how wide the candles are.</summary>
    public void Paint()
    {
        var chart = owner.CurrentChart;
        if (chart != this.attached)
        {
            this.Stop();
            if (chart != null && this.limit.MinWidth > 0)
            {
                chart.MouseWheel += this.OnWheel;
                this.attached = chart;
            }
        }

        if (this.attached != null)
            this.limit.Seen(this.attached.BarsWidth);
    }

    public void Stop()
    {
        if (this.attached != null)
            this.attached.MouseWheel -= this.OnWheel;
        this.attached = null;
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
            if (!this.logged)
            {
                this.logged = true;
                Core.Instance.Loggers.Log($"Key Moving Averages: {owner.Symbol?.Name} chart kept from zooming out past {chart.BarsWidth} px candles (limit {this.limit.MinWidth})", LoggingLevel.System);
            }
        }
        catch (Exception)
        {
            // Never get in the way of the chart's own handling.
        }
    }

    private static bool Down(int key) => (GetKeyState(key) & 0x8000) != 0;

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int virtualKey);
}
