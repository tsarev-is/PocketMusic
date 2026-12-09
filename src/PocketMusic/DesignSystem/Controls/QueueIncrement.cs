using Avalonia.Controls;
using Avalonia.Threading;
using PocketMusic.Resources;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Briefly displays confirmation that one item was added to the queue.
/// </summary>
public sealed class QueueIncrement : TextBlock
{
    private readonly DispatcherTimer timer = new() { Interval = Motion.Motion.Queue };

    /// <summary>
    /// Creates a hidden queue confirmation that can be shown after an addition.
    /// </summary>
    public QueueIncrement()
    {
        Text = Strings.QueueIncrement;
        IsVisible = false;
        timer.Tick += (_, _) => { timer.Stop(); IsVisible = false; };
        DetachedFromVisualTree += (_, _) => timer.Stop();
    }

    /// <summary>
    /// Restarts the one-second queue confirmation.
    /// </summary>
    public void Show()
    {
        IsVisible = true;
        timer.Stop(); timer.Start();
        if (Ui.Animations) Motion.Motion.Animate(this, "Opacity", Motion.Motion.Queue, 0, 0, middle: 1);
    }
}
