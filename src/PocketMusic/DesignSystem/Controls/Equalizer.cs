using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation;

namespace PocketMusic.DesignSystem.Controls;

internal sealed class Equalizer : StackPanel
{
    private DispatcherTimer? timer;
    private readonly IMotionPreferences? preferences = Ui.Preferences;
    private TrackState state;
    private int frame;
    internal TrackState State { set { state = value; Update(); } }
    internal bool Running => timer?.IsEnabled == true;

    public Equalizer()
    {
        Orientation = Orientation.Horizontal;
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalAlignment = HorizontalAlignment.Center;
        Spacing = 2;
        for (int i = 0; i < 3; i++)
        {
            var bar = new Border
            {
                Width = 3, Height = 17, VerticalAlignment = VerticalAlignment.Bottom,
                RenderTransformOrigin = new RelativePoint(.5, 1, RelativeUnit.Relative),
                RenderTransform = new ScaleTransform(1, (6 + i * 3) / 17d)
            };
            bar.Role(Border.BackgroundProperty, "Accent");
            Children.Add(bar);
        }
        AttachedToVisualTree += (_, _) => { if (preferences != null) preferences.Changed += Update; Update(); };
        DetachedFromVisualTree += (_, _) => { if (preferences != null) preferences.Changed -= Update; timer?.Stop(); };
    }

    private void Update()
    {
        IsVisible = state != TrackState.Idle;
        if (state != TrackState.Playing || !Ui.Animations || TopLevel.GetTopLevel(this) == null)
        {
            timer?.Stop();
            return;
        }
        if (timer == null)
        {
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
            timer.Tick += (_, _) =>
            {
                frame++;
                for (int i = 0; i < Children.Count; i++)
                    ((ScaleTransform)Children[i].RenderTransform!).ScaleY = (5 + 12 * Math.Abs(Math.Sin(frame * .5 + i))) / 17;
            };
        }
        timer.Start();
    }
}
