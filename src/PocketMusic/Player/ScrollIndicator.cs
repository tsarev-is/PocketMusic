using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;

namespace PocketMusic.Player;

/// <summary>
/// The scroll bar of a sheet shows while the content moves and goes a second after it stops, as Android's scroll indicators do.
/// </summary>
public static class ScrollIndicator
{
    /// <summary>
    /// How long the bar stays after the content stops.
    /// </summary>
    public static readonly TimeSpan Linger = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Hides the bar at rest and shows it while the content scrolls.
    /// </summary>
    /// <param name="scroller">
    /// The scroller.
    /// </param>
    public static void ShowWhileScrolling(ScrollViewer scroller)
    {
        scroller.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        var timer = new DispatcherTimer { Interval = Linger };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            scroller.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        };
        scroller.ScrollChanged += (_, e) =>
        {
            if (e.OffsetDelta.Y == 0)
            {
                return;
            }

            scroller.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            timer.Stop();
            timer.Start();
        };
        scroller.DetachedFromVisualTree += (_, _) => timer.Stop();
    }
}
