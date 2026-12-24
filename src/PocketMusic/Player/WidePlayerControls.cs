using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Player;

/// <summary>
/// What a wide window shows at the right end of the mini player: the time with a bar to seek in, and the volume.
/// </summary>
internal sealed class WidePlayerControls : Grid
{
    private readonly PlaybackSession _session;
    private readonly IPlayerVolume? _volume;
    private readonly SeekBar _seek = new() { Name = "WideSeek", VerticalAlignment = VerticalAlignment.Center };
    private readonly Slider _level = new()
    {
        Name = "VolumeSlider", Minimum = 0, Maximum = 1, SmallChange = .05, LargeChange = .1, Width = 120, VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly PmIcon _icon = new() { Text = Icons.VolumeUp, VerticalAlignment = VerticalAlignment.Center };

    /// <summary>
    /// Creates the controls.
    /// </summary>
    /// <param name="session">
    /// What plays.
    /// </param>
    /// <param name="volume">
    /// The volume of the app, or <c>null</c> where the system keeps it.
    /// </param>
    internal WidePlayerControls(PlaybackSession session, IPlayerVolume? volume)
    {
        _session = session;
        _volume = volume;
        Name = "WidePlayerControls";
        ColumnDefinitions = new("*,Auto,Auto");
        ColumnSpacing = 12;
        Margin = new Thickness(16, 0, 24, 0);
        // As tall as with the bar: the player does not jump while a track is loaded.
        MinHeight = 78;
        this.Place(_seek, 0);
        _seek.SeekRequested += seconds => _ = session.Playback.SeekTo((long)Math.Round(seconds * 1000));
        if (volume is not null)
        {
            _icon.Role(TextBlock.ForegroundProperty, "Text.Secondary");
            AutomationProperties.SetAccessibilityView(_icon, AccessibilityView.Raw);
            this.Place(_icon, 1);
            this.Place(_level, 2);
            AccentSliders.Follow(this, _level);
            _level.ValueChanged += (_, _) => volume.Volume = _level.Value;
            _level.PointerWheelChanged += (_, e) =>
            {
                _level.Value = Math.Clamp(_level.Value + Math.Sign(e.Delta.Y) * _level.SmallChange, 0, 1);
                e.Handled = true;
            };
            ViewLifetime.While(this, () =>
            {
                volume.VolumeChanged += ShowVolume;
                ShowVolume();
            }, () => volume.VolumeChanged -= ShowVolume);
        }

        ViewLifetime.Observe(this, session, _ => Render());
    }

    private void Render()
    {
        var length = _session.DurationMs / 1000.0;
        _seek.IsVisible = length > 0;
        // A new length ends a drag of the thumb: it is set only when it really changed.
        if (_seek.Duration != length)
            _seek.Duration = length;
        _seek.Position = _session.PositionMs / 1000.0;
    }

    private void ShowVolume()
    {
        _level.Value = _volume!.Volume;
        AutomationProperties.SetName(_level, Loc.Format(Strings.Controls_Volume, TextFormat.Number((int)Math.Round(_volume.Volume * 100))));
        _icon.Opacity = _volume.Volume <= 0 ? .4 : 1;
    }
}
