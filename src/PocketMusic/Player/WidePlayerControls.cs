using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.NetworkTracks;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;
using CoreRepeat = PocketMusic.Core.Playback.RepeatMode;

namespace PocketMusic.Player;

/// <summary>
/// The bar along the bottom of a wide window: what plays with the answers to it at the left, the controls with the time in the middle,
/// the lyrics, the queue, the timer and the volume at the right.
/// </summary>
internal sealed class WidePlayerControls : Grid
{
    // Below this width the bar keeps what is pressed often: the menu has the rest.
    private const double FullFrom = 1100;
    private const double ButtonSize = 40;

    private readonly PlaybackSession _session;
    private readonly NowPlayingViewModel? _player;
    private readonly IPlayerVolume? _volume;
    private readonly TrackZone _track;
    private readonly StackPanel _answers = Row("WideAnswers");
    private readonly StackPanel _tools = Row("WideTools");
    private readonly SeekBar _seek = new() { Name = "WideSeek", MaxWidth = 640 };
    private readonly ShuffleButton _shuffle = new() { Name = "WideShuffle" };
    private readonly RepeatModeButton _repeat = new() { Name = "WideRepeat" };
    private readonly PlayPauseButton _playPause = new() { Name = "WidePlayPause" };
    private readonly DownloadButton _download = new() { Name = "WideDownload", IsVisible = false };
    private readonly Button _previous, _next, _favorite, _lessLike, _moreLike, _menu, _lyrics, _queue, _output, _mute, _expand;
    private readonly Slider _level = new()
    {
        Name = "VolumeSlider", Minimum = 0, Maximum = 1, SmallChange = .05, LargeChange = .1, Width = 112, VerticalAlignment = VerticalAlignment.Center,
    };

    // What the volume goes back to after «Выключить звук».
    private double _loud = 1;
    private bool _episode;

    /// <summary>
    /// Creates the bar.
    /// </summary>
    /// <param name="mini">
    /// What plays: the cover, the title and the artist.
    /// </param>
    /// <param name="session">
    /// The player.
    /// </param>
    /// <param name="player">
    /// The full player, whose actions the bar repeats.
    /// </param>
    /// <param name="volume">
    /// The volume of the app, or <see langword="null" /> where the system keeps it.
    /// </param>
    internal WidePlayerControls(MiniPlayerView mini, PlaybackSession session, NowPlayingViewModel? player, IPlayerVolume? volume)
    {
        _session = session;
        _player = player;
        _volume = volume;
        Name = "WidePlayerControls";
        // As tall as with the bar: the player does not jump while a track is loaded.
        MinHeight = 88;

        _favorite = Tool("WideFavorite", Icons.Favorite, Strings.FavoriteAddAction, () => _ = player?.Favorite.ToggleAsync());
        _lessLike = Tool("WideLessLike", Icons.ThumbDown, RecommendationTexts.LessLike, () => player?.React(TasteReaction.LessLike, Ui.Service<SheetPresenter>()?.Host));
        _moreLike = Tool("WideMoreLike", Icons.ThumbUp, RecommendationTexts.MoreLike, () => player?.React(TasteReaction.MoreLike));
        _menu = Tool("WideMenu", Icons.MoreVert, ShellTexts.More, () => MenuRequested?.Invoke());
        _download.Click += (_, _) =>
        {
            if (player?.NetworkTrack is { } outside) player.Network?.Download(outside);
        };
        // What not every track has stands first: the row ends at one place, so the heart and the menu never move.
        _answers.Children.AddRange([_download, _lessLike, _moreLike, _favorite, _menu]);
        _track = new TrackZone(mini, _answers);

        _previous = Tool("WidePrevious", Icons.SkipPrevious, ShellTexts.Previous, () => _ = session.SkipAsync(next: false));
        _next = Tool("WideNext", Icons.SkipNext, ShellTexts.Next, () => _ = session.SkipAsync(next: true));
        _shuffle.Click += (_, _) => player?.ToggleShuffle();
        _repeat.Click += (_, _) => player?.CycleRepeat();
        _playPause.Click += (_, _) =>
        {
            _ = session.TogglePlaybackAsync();
            _playPause.Playing = session.ShowsPause;
        };
        foreach (var button in new Button[] { _shuffle, _repeat, _playPause })
            Shrink(button);
        // The one filled button of the bar: it is found without looking for it.
        _playPause.CornerRadius = new CornerRadius(ButtonSize / 2);
        _playPause.Classes.Remove("icon");
        _playPause.Classes.Add("primary");
        _playPause.Padding = default;
        var transport = Row("WideTransport");
        transport.Spacing = 8;
        transport.HorizontalAlignment = HorizontalAlignment.Center;
        transport.Children.AddRange([_shuffle, _previous, _playPause, _next, _repeat]);
        _seek.PlaceInLine();
        _seek.SeekRequested += seconds => _ = session.Playback.SeekTo((long)Math.Round(seconds * 1000));
        var middle = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0), Children = { transport, _seek } };

        _lyrics = Tool("WideLyrics", Icons.Lyrics, ShellTexts.Lyrics, () => LyricsRequested?.Invoke());
        _queue = Tool("WideQueue", Icons.QueueMusic, ShellTexts.Queue, () => QueueRequested?.Invoke());
        _output = Tool("WideOutput", Icons.Devices, ShellTexts.Output, () => player?.ShowOutputSwitcher());
        _mute = Tool("WideMute", Icons.VolumeUp, Strings.Controls_Mute, Mute);
        _expand = Tool("WideExpand", Icons.OpenInFull, ShellTexts.Expand, () => mini.OpenButton.RaiseEvent(new(Button.ClickEvent)));
        _tools.HorizontalAlignment = HorizontalAlignment.Right;
        _tools.Margin = new Thickness(0, 0, 16, 0);
        _tools.Children.AddRange([_lyrics, _queue, _output, _mute, _level, _expand]);
        _mute.IsVisible = _level.IsVisible = volume is not null;

        // A tip below would leave the window, and one at the pointer covers the buttons.
        foreach (var button in _answers.Children.Concat(transport.Children).Concat(_tools.Children))
            ToolTip.SetPlacement(button, PlacementMode.Top);

        this.Place(_track, 0);
        this.Place(middle, 1);
        this.Place(_tools, 2);
        if (volume is not null)
            FollowVolume(volume);

        ViewLifetime.Observe(this, session, property =>
        {
            // The time comes four times a second: only the line follows it.
            if (property is nameof(PlaybackSession.PositionMs)) ShowTime();
            else if (property is not nameof(PlaybackSession.Progress)) Render();
        });
        if (player is null)
            return;
        ViewLifetime.Observe(this, player, _ => Render());
        ViewLifetime.Observe(this, player.Favorite, _ => ShowFavorite());
        if (player.Network is { } network)
            ViewLifetime.While(this, () => network.Changed += Render, () => network.Changed -= Render);
    }

    /// <summary>
    /// Raised by «Ещё».
    /// </summary>
    internal event Action? MenuRequested;

    /// <summary>
    /// Raised by «Текст».
    /// </summary>
    internal event Action? LyricsRequested;

    /// <summary>
    /// Raised by «Очередь».
    /// </summary>
    internal event Action? QueueRequested;

    /// <summary>
    /// Marks the button of the queue while its column is open.
    /// </summary>
    /// <param name="open">
    /// Whether it is.
    /// </param>
    internal void ShowQueueOpen(bool open) => Mark(_queue, open, ShellTexts.Queue);

    /// <summary>
    /// Turns the button at the right end round while the full player is open.
    /// </summary>
    /// <param name="open">
    /// Whether it is.
    /// </param>
    internal void ShowExpanded(bool open)
    {
        ((PmIcon)_expand.Content!).Text = open ? Icons.CloseFullscreen : Icons.OpenInFull;
        var label = open ? ShellTexts.Collapse : ShellTexts.Expand;
        AutomationProperties.SetName(_expand, label);
        ToolTip.SetTip(_expand, label);
    }

    /// <summary>
    /// Takes the track out of the bar, or puts it back: a narrow window shows it as the mini player of the phone.
    /// </summary>
    /// <param name="wide">
    /// Whether the bar holds it.
    /// </param>
    internal void HoldTrack(bool wide) => _track.Hold(wide);

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        var full = availableSize.Width >= FullFrom;
        var columns = full ? "3*,4*,3*" : "4*,4*,3*";
        if (ColumnDefinitions.Count == 0 || _full != full)
        {
            _full = full;
            ColumnDefinitions = new(columns);
            _menu.IsVisible = _expand.IsVisible = full;
            _level.Width = full ? 112 : 72;
            Render();
        }

        return base.MeasureOverride(availableSize);
    }

    private bool _full = true;

    private static StackPanel Row(string name) => new() { Name = name, Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

    private static Button Tool(string name, string glyph, string label, Action click)
    {
        var button = Ui.IconButton(glyph, label, click);
        button.Name = name;
        ToolTip.SetTip(button, label);
        Shrink(button);
        return button;
    }

    private static void Shrink(Button button)
    {
        button.Width = button.Height = ButtonSize;
        button.MinWidth = button.MinHeight = ButtonSize;
        button.VerticalAlignment = VerticalAlignment.Center;
    }

    private static void Mark(Button button, bool on, string label)
    {
        var icon = (PmIcon)button.Content!;
        if (button.Tag is bool was && was == on && icon.IsFilled == on)
            return;
        button.Tag = on;
        icon.IsFilled = on;
        icon.ShowOn(on);
        AutomationProperties.SetName(button, on ? string.Format(Strings.ActionState, label, Strings.Selected) : label);
    }

    private void Render()
    {
        var length = _session.DurationMs / 1000.0;
        // Hidden without its place given up: the buttons above it do not move.
        _seek.Opacity = length > 0 ? 1 : 0;
        _seek.IsHitTestVisible = length > 0;
        // A new length ends a drag of the thumb: it is set only when it really changed.
        if (_seek.Duration != length)
            _seek.Duration = length;
        ShowTime();
        if (_playPause.Playing != _session.ShowsPause)
            _playPause.Playing = _session.ShowsPause;
        ToolTip.SetTip(_playPause, _session.ShowsPause ? Strings.Pause : Strings.Play);
        _previous.IsEnabled = !_session.IsPreview && _session.CanSkipPrevious;
        _next.IsEnabled = !_session.IsPreview && _session.CanSkipNext;
        ShowEpisode(_session.State.Episode is not null);
        if (_player is not { } player)
        {
            _answers.IsVisible = _shuffle.IsVisible = _repeat.IsVisible = _lyrics.IsVisible = _queue.IsVisible = _output.IsVisible = false;
            return;
        }

        // A station and an episode are no track of a list: nothing to like, to shuffle or to read along.
        var track = !_session.IsPreview && !player.IsRadio && _session.State.Episode is null;
        _shuffle.IsVisible = _repeat.IsVisible = _queue.IsVisible = track;
        _favorite.IsVisible = track;
        // Open lyrics can be closed again, also when nothing was found.
        _lyrics.IsVisible = track && (player.HasLyrics || player.IsLyricsOpen);
        Mark(_lyrics, player.IsLyricsOpen, ShellTexts.Lyrics);
        _menu.IsVisible = _full && !_session.IsPreview;
        // Until it is known whether the app chose the next track the thumbs stay as they are, instead of going and coming back.
        if (!track || player.IsReactKnown)
            _lessLike.IsVisible = _moreLike.IsVisible = track && player.CanReact;
        if (_shuffle.Shuffling != player.Shuffle)
            _shuffle.Shuffling = player.Shuffle;
        var mode = player.Repeat switch { CoreRepeat.All => RepeatMode.All, CoreRepeat.One => RepeatMode.One, _ => RepeatMode.Off };
        if (_repeat.Mode != mode)
            _repeat.Mode = mode;
        ToolTip.SetTip(_shuffle, AutomationProperties.GetName(_shuffle));
        ToolTip.SetTip(_repeat, AutomationProperties.GetName(_repeat));
        Mark(_moreLike, player.Reaction == TasteReaction.MoreLike, RecommendationTexts.MoreLike);
        Mark(_lessLike, player.Reaction == TasteReaction.LessLike, RecommendationTexts.LessLike);
        ShowOutput(player);
        _download.IsVisible = track && player.NetworkTrack is not null && player.Network is not null;
        if (_download.IsVisible)
            NetworkTrackButtons.Show(_download, player.Network!.StateOf(player.NetworkTrack!.Value), _session.Title);
        ShowFavorite();
    }

    // The device that plays instead of this one is seen without opening the list.
    private void ShowOutput(NowPlayingViewModel player)
    {
        _output.IsVisible = player.Remote is not null;
        var isElsewhere = _session.State.Remote is not null;
        ((PmIcon)_output.Content!).Text = isElsewhere ? player.OutputGlyph : Icons.Devices;
        var label = player.OutputText == ShellTexts.Output ? ShellTexts.Output : ShellTexts.Output + ": " + player.OutputText;
        Mark(_output, isElsewhere, label);
        // A filled phone is hardly a phone any more.
        ((PmIcon)_output.Content!).IsFilled = false;
        AutomationProperties.SetName(_output, label);
        ToolTip.SetTip(_output, label);
    }

    private void ShowTime() => _seek.Position = _session.PositionMs / 1000.0;

    // A podcast goes back and forward by seconds where music has the tracks of the queue.
    private void ShowEpisode(bool episode)
    {
        if (_episode == episode)
            return;
        _episode = episode;
        _previous.Content = episode ? Ui.Text("−15", "Subhead") : new PmIcon { Text = Icons.SkipPrevious };
        _next.Content = episode ? Ui.Text("+30", "Subhead") : new PmIcon { Text = Icons.SkipNext };
        foreach (var (button, label) in new[] { (_previous, episode ? Strings.Player_Back15 : ShellTexts.Previous), (_next, episode ? Strings.Player_Forward30 : ShellTexts.Next) })
        {
            AutomationProperties.SetName(button, label);
            ToolTip.SetTip(button, label);
        }
    }

    private void ShowFavorite()
    {
        if (_player is not { } player)
            return;
        var icon = (PmIcon)_favorite.Content!;
        icon.IsFilled = player.Favorite.IsFavorite;
        icon.ShowOn(player.Favorite.IsFavorite);
        AutomationProperties.SetName(_favorite, player.Favorite.ActionText);
        ToolTip.SetTip(_favorite, player.Favorite.ActionText);
    }

    private void FollowVolume(IPlayerVolume volume)
    {
        AccentSliders.Follow(this, _level);
        _level.ValueChanged += (_, _) => volume.Volume = _level.Value;
        void Turn(object? sender, PointerWheelEventArgs e)
        {
            _level.Value = Math.Clamp(_level.Value + Math.Sign(e.Delta.Y) * _level.SmallChange, 0, 1);
            e.Handled = true;
        }

        _level.PointerWheelChanged += Turn;
        _mute.PointerWheelChanged += Turn;
        ViewLifetime.While(this, () =>
        {
            volume.VolumeChanged += ShowVolume;
            ShowVolume();
        }, () => volume.VolumeChanged -= ShowVolume);
    }

    private void Mute()
    {
        if (_volume is not { } volume)
            return;
        volume.Volume = volume.Volume > 0 ? 0 : _loud;
    }

    private void ShowVolume()
    {
        var value = _volume!.Volume;
        if (value > 0)
            _loud = value;
        _level.Value = value;
        var spoken = Loc.Format(Strings.Controls_Volume, TextFormat.Number((int)Math.Round(value * 100)));
        AutomationProperties.SetName(_level, spoken);
        ToolTip.SetTip(_level, spoken);
        ((PmIcon)_mute.Content!).Text = value <= 0 ? Icons.VolumeOff : Icons.VolumeUp;
        var label = value <= 0 ? Strings.Controls_Unmute : Strings.Controls_Mute;
        AutomationProperties.SetName(_mute, label);
        ToolTip.SetTip(_mute, label);
    }

    /// <summary>
    /// What plays, and the answers at the right end: they stay in their place whatever the length of the name.
    /// </summary>
    private sealed class TrackZone : Panel
    {
        private readonly Control _name, _after;

        internal TrackZone(Control name, Control after)
        {
            _name = name;
            _after = after;
            Children.Add(after);
        }

        internal void Hold(bool hold)
        {
            if (hold == Children.Contains(_name))
                return;
            if (hold)
                Children.Insert(0, _name);
            else
                Children.Remove(_name);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            _after.Measure(availableSize);
            _name.Measure(availableSize.WithWidth(Math.Max(0, availableSize.Width - _after.DesiredSize.Width)));
            return new Size(double.IsInfinity(availableSize.Width) ? _name.DesiredSize.Width + _after.DesiredSize.Width : availableSize.Width,
                Math.Max(_name.DesiredSize.Height, _after.DesiredSize.Height));
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var width = Math.Max(0, finalSize.Width - _after.DesiredSize.Width);
            _name.Arrange(new Rect(0, 0, Math.Min(_name.DesiredSize.Width, width), finalSize.Height));
            _after.Arrange(new Rect(width, 0, _after.DesiredSize.Width, finalSize.Height));
            return finalSize;
        }
    }
}
