using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation;
using PocketMusic.Shell;

namespace PocketMusic.DesignSystem.Controls;

internal sealed class Equalizer : StackPanel
{
    private DispatcherTimer? timer;
    private readonly IMotionPreferences? preferences = Ui.Preferences;
    private TrackState state;
    private ShellView? shell;
    private bool overCover;
    private int frame;
    internal TrackState State { set { if (state != value) { state = value; Update(); } } }

    /// <summary>
    /// Whether the bars stand on a darkened cover: white there, in the accent on the surface of a row.
    /// </summary>
    internal bool OverCover
    {
        set
        {
            if (overCover == value) return;
            overCover = value;
            Paint();
        }
    }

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
            Children.Add(bar);
        }
        Paint();
        IsVisible = false;
        AttachedToVisualTree += (_, _) => { shell = this.FindAncestorOfType<ShellView>(); if (preferences != null) preferences.Changed += Update; Update(); };
        DetachedFromVisualTree += (_, _) => { if (preferences != null) preferences.Changed -= Update; timer?.Stop(); };
    }

    private readonly List<IDisposable> paints = [];

    private void Paint()
    {
        // The accent follows the artwork of the track: a binding that is left would paint over the white at the next track.
        foreach (var paint in paints) paint.Dispose();
        paints.Clear();
        foreach (var bar in Children.OfType<Border>())
        {
            if (overCover) bar.Background = Brushes.White;
            else paints.Add(bar.Bind(Border.BackgroundProperty, bar.GetResourceObservable("Accent")));
        }
    }

    // Under another layer or with the app in the background nobody sees the bars: they stand still and nothing is drawn.
    private bool Seen => IsEffectivelyVisible && shell?.DataContext is not ShellViewModel { IsInBackground: true };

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
                if (!Seen) return;
                frame++;
                for (int i = 0; i < Children.Count; i++)
                    ((ScaleTransform)Children[i].RenderTransform!).ScaleY = (5 + 12 * Math.Abs(Math.Sin(frame * .5 + i))) / 17;
            };
        }
        timer.Start();
    }
}
