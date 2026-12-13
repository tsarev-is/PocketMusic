using Avalonia;
using Avalonia.Automation;
using Avalonia.Animation;
using Avalonia.Controls.Shapes;
using Avalonia.Controls;
using PocketMusic.Resources;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Toggles playback with a morph between the play and pause symbols.
/// </summary>
public sealed class PlayPauseButton : Button
{
    private readonly PlaybackSymbol icon;
    protected override Type StyleKeyOverride => typeof(Button);

    /// <summary>
    /// Selects the pause action during playback and the play action when stopped.
    /// </summary>
    public bool Playing
    {
        get;
        set
        {
            field = value;
            icon.SetPlaying(value);
            AutomationProperties.SetName(this, value ? Strings.Pause : Strings.Play);
        }
    }

    private sealed class PlaybackSymbol : Grid
    {
        private static readonly StyledProperty<double> ProgressProperty =
            AvaloniaProperty.Register<PlaybackSymbol, double>("Progress");
        private readonly PmIcon endpoint = new() { Text = Icons.PlayArrow, IsFilled = true };
        private readonly Polygon left = new(), right = new();
        private static readonly Point[] PlayLeft = [new(6, 3), new(13, 7), new(13, 17), new(6, 21)];
        private static readonly Point[] PlayRight = [new(13, 7), new(21, 12), new(21, 12), new(13, 17)];
        private static readonly Point[] PauseLeft = [new(5, 3), new(10, 3), new(10, 21), new(5, 21)];
        private static readonly Point[] PauseRight = [new(14, 3), new(19, 3), new(19, 21), new(14, 21)];

        public PlaybackSymbol(PlayPauseButton button)
        {
            Width = Height = 24;
            left.Bind(Shape.FillProperty, button.GetObservable(ForegroundProperty));
            right.Bind(Shape.FillProperty, button.GetObservable(ForegroundProperty));
            endpoint.Bind(TextBlock.ForegroundProperty, button.GetObservable(ForegroundProperty));
            left.IsVisible = right.IsVisible = false;
            Children.AddRange([left, right, endpoint]);
        }

        public void SetPlaying(bool playing)
        {
            Transitions = Ui.Animations ? [new DoubleTransition { Property = ProgressProperty, Duration = Motion.Motion.Play }] : null;
            SetValue(ProgressProperty, playing ? 1d : 0d);
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if (change.Property != ProgressProperty) return;
            var progress = GetValue(ProgressProperty);
            endpoint.IsVisible = progress <= 0 || progress >= 1;
            endpoint.Text = progress >= 1 ? Icons.Pause : Icons.PlayArrow;
            left.IsVisible = right.IsVisible = !endpoint.IsVisible;
            if (endpoint.IsVisible) return;
            Points Blend(Point[] play, Point[] pause) => new(play.Zip(pause, (a, b) => a + (b - a) * progress));
            left.Points = Blend(PlayLeft, PauseLeft);
            right.Points = Blend(PlayRight, PauseRight);
        }
    }

    /// <summary>
    /// Creates a playback toggle initially showing the play action.
    /// </summary>
    public PlayPauseButton()
    {
        icon = new PlaybackSymbol(this);
        Classes.Add("icon"); Content = icon; Playing = false;
        Click += (_, _) => Playing = !Playing;
    }
}
