using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.NetworkTracks;
using PocketMusic.Resources;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Texts;
using CoreRepeat = PocketMusic.Core.Playback.RepeatMode;
using MotionTimes = PocketMusic.DesignSystem.Motion.Motion;

namespace PocketMusic.Player;

/// <summary>
/// «Сейчас играет»: a grid without scrolling. The cover takes what the controls leave, the round buttons wrap into two rows
/// at a large font.
/// </summary>
public sealed class NowPlayingView : Grid
{
    /// <summary>
    /// How long the full title stays.
    /// </summary>
    public static readonly TimeSpan TitleTipDuration = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How long the finger rests on the title to rename the track, and on the artist to correct it.
    /// </summary>
    internal static readonly TimeSpan HoldToRename = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long the heart of a double tap stays.
    /// </summary>
    public static readonly TimeSpan HeartDuration = TimeSpan.FromMilliseconds(600);

    /// <summary>
    /// The side margin of the page's content.
    /// </summary>
    internal const double PageMargin = 24;
    private const double TouchSize = 48;
    private const double PlaySize = 72;

    /// <summary>
    /// The room between «Играет из ...» and the cover.
    /// </summary>
    internal const double SourceGap = 10;

    private readonly NowPlayingViewModel _model;
    private readonly Border _backgroundPrevious = new(), _backgroundCurrent = new() { Name = "NowPlayingBackground" };
    private readonly Image _imagePrevious = BackdropImage(), _imageCurrent = BackdropImage("NowPlayingBackdrop");
    private readonly Border _scrimPrevious = Scrim(), _scrimCurrent = Scrim();
    private readonly Grid _layout = new() { Name = "NowPlayingLayout", RowDefinitions = new("Auto,*,Auto,Auto,Auto,Auto,Auto") };
    private readonly Artwork _cover = new(ArtworkSize.NowPlaying) { Name = "NowPlayingCover", CornerRadius = new(16) };
    private readonly Artwork _coverPrevious = new(ArtworkSize.NowPlaying) { Name = "NowPlayingCoverPrevious", CornerRadius = new(16), IsVisible = false, IsHitTestVisible = false };
    private readonly PmIcon _heart = new() { Name = "CoverHeart", Text = Icons.Favorite, IsFilled = true, FontSize = 96, IsVisible = false };
    private readonly TextBlock _title = Ui.Text(string.Empty, "Title2", 2);
    private readonly Border _titleTip = new() { Name = "TitleTip", IsVisible = false, Padding = new Thickness(12, 8), CornerRadius = new CornerRadius(8) };
    private readonly TextBlock _titleTipText = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ItemSurface _titleButton = new() { Name = "TitleButton", HoldAfter = HoldToRename };
    private long? _heldTrack;
    private readonly ItemSurface _artist = new() { Name = "ArtistButton", HoldAfter = HoldToRename };

    // The texts stay the same elements for the page's life: a playback update that changes nothing must not tell the screen
    // reader that a subtree changed.
    private readonly TextBlock _artistText = Ui.Text(string.Empty, "Body");
    private readonly TextBlock _sourceText = Ui.Text(string.Empty, "Subhead", 1);
    private readonly Button _source = new() { Name = "SourceButton" };
    private readonly Grid _thumbs = new() { Name = "ReactionButtons", ColumnDefinitions = new("Auto,*,Auto"), IsVisible = false };
    private readonly Button _lessLike, _moreLike;
    private readonly Border _excluded = new() { Name = "SessionExcludedLabel", IsVisible = false, CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 2), Margin = new Thickness(24, 0, 24, 8) };
    private readonly Button _favorite = new() { Name = "FavoriteToggle" };
    private readonly PmIcon _favoriteIcon = new() { Text = Icons.Favorite };
    private readonly PmIcon _networkMark = NetworkTrackButtons.Cloud(20);
    private readonly DownloadButton _download = new() { Name = "NetworkDownload", IsVisible = false };
    private long? _followed;
    private readonly SeekBar _seek = new() { Name = "NowPlayingSeek" };
    private readonly ShuffleButton _shuffle = new() { Name = "ShuffleButton" };
    private readonly RepeatModeButton _repeat = new() { Name = "RepeatButton" };
    private readonly Ellipse _shuffleDot = Dot("ShuffleDot"), _repeatDot = Dot("RepeatDot");
    private readonly PlayPauseButton _playPause = new() { Name = "NowPlayingPlayPause", Width = PlaySize, Height = PlaySize };
    private readonly RoundButtonRow _buttons = new() { Name = "RoundButtons" };
    private readonly Button _format, _timer, _output, _queue, _lyrics, _radioWish;
    private readonly Grid _onAir = new() { Name = "RadioOnAir", ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8, Margin = new Thickness(24, 4), IsVisible = false };
    private readonly TextBlock _onAirText = Ui.Text(RadioTexts.OnAir, "Subhead", 1);
    private readonly Button _radioAction;
    private readonly StackPanel _shuffleBox, _repeatBox;
    private readonly Button _previous, _next;
    private readonly Grid _titleRow;
    private readonly StackPanel _artistRow;
    private readonly Button _collapse, _share;
    private readonly Grid _header, _transport;
    private readonly Button _speed;
    private bool _episodeTransport;
    private TrackSwipe? _entering;
    private readonly DoubleTapDetector _doubleTap = new(TimeSpan.FromMilliseconds(300));
    private ITimer? _tipTimer, _heartTimer, _coverTimer;
    private int _coverVersion, _backgroundVersion, _blurRequest;
    private Thickness _insets;
    private IGestureExclusion? _gestureExclusion;

    /// <summary>
    /// Creates «Сейчас играет».
    /// </summary>
    /// <param name="model">
    /// Its view model.
    /// </param>
    public NowPlayingView(NowPlayingViewModel model)
    {
        _model = model;
        Name = "NowPlaying";
        DataContext = model;
        ClipToBounds = true;
        Background = new SolidColorBrush(Color.FromRgb(11, 12, 15));
        _backgroundPrevious.Child = new Grid { Children = { _imagePrevious, _scrimPrevious } };
        _backgroundCurrent.Child = new Grid { Children = { _imageCurrent, _scrimCurrent } };
        _backgroundPrevious.IsHitTestVisible = _backgroundCurrent.IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(_backgroundPrevious, AccessibilityView.Raw);
        AutomationProperties.SetAccessibilityView(_backgroundCurrent, AccessibilityView.Raw);
        DetachedFromVisualTree += (_, _) =>
        {
            _blurRequest++;
            ClearPreviousBackground();
            (_imageCurrent.Source as Bitmap)?.Dispose();
            _imageCurrent.Source = null;
        };
        Children.Add(_backgroundPrevious);
        Children.Add(_backgroundCurrent);
        Children.Add(_layout);

        // Header: «⌄», «Играет из ...», «Поделиться», «⋮». A computer closes it with a cross in the corner, as it closes a window.
        var phone = HostFeatures.Current.IsPhone;
        var collapse = _collapse = Ui.IconButton(phone ? Icons.KeyboardArrowDown : Icons.Close, phone ? ShellTexts.Collapse : ShellTexts.Close, model.Close);
        collapse.Name = "CollapseButton";
        ActionMarker.Set(collapse, phone ? ShellTexts.Collapse : ShellTexts.Close);
        var more = Ui.IconButton(Icons.MoreVert, ShellTexts.More, ShowMenu);
        more.Name = "NowPlayingMenuButton";
        MenuButton = more;
        _share = Ui.IconButton(Icons.Share, ShellTexts.Share, model.Share);
        _share.Name = "NowPlayingShare";
        _source.Classes.Add("link");
        _source.HorizontalAlignment = phone ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        _source.Click += (_, _) => model.OpenSource();
        var header = _header = new Grid { ColumnDefinitions = new("Auto,*,Auto,Auto,Auto"), Margin = new Thickness(phone ? 4 : PageMargin, 0, 4, SourceGap) };
        header.Place(collapse, phone ? 0 : 4);
        header.Place(_source, 1);
        header.Place(_share, 2);
        header.Place(more, 3);
        _layout.Place(header, 0);

        // Cover with the swipe, the double tap and the heart.
        var coverHost = new Grid { Name = "CoverHost", Background = Brushes.Transparent, Children = { _coverPrevious, _cover, _heart } };
        _heart.HorizontalAlignment = HorizontalAlignment.Center;
        _heart.VerticalAlignment = VerticalAlignment.Center;
        _heart.Foreground = Brushes.White;
        _heart.IsHitTestVisible = false;
        AutomationProperties.SetName(coverHost, ShellTexts.NowPlaying);
        CoverSwipe = new SwipeGesture(coverHost, _cover, .3, 1000);
        CoverSwipe.Allows = swipe => swipe == TrackSwipe.Next ? model.Session.CanSkipNext : model.Session.CanSkipPrevious;
        CoverSwipe.Swiped += swipe =>
        {
            _entering = swipe;
            model.Swiped(swipe == TrackSwipe.Next);

            // Without a new track («предыдущий» that starts the same one again) the cover comes back anyway.
            DispatcherTimer.RunOnce(EnterCover, DesignSystem.Motion.Motion.Long);
        };
        coverHost.PointerReleased += OnCoverReleased;
        coverHost.VerticalAlignment = VerticalAlignment.Top;
        _layout.Place(coverHost, 0, 1);
        CoverHost = coverHost;
        CollapseSwipe = new SheetSwipe(this, false, e =>
            !_wide && e.Source is Visual source && source != _seek && !_seek.IsVisualAncestorOf(source) &&
            _gestureExclusion?.Contains(e.GetPosition(TopLevel.GetTopLevel(this)).X,
                e.GetPosition(TopLevel.GetTopLevel(this)).Y) != true);
        CollapseSwipe.Started += () =>
        {
            CoverSwipe.Cancel();
            _doubleTap.Reset();
        };

        // Title with ♥, artist.
        _titleButton.Classes.Remove("row");
        _titleButton.Classes.Add("link");
        _titleButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        _titleButton.Content = _title;

        // Both keep their 48 dp targets; the title sits at the bottom of its target and the artist at the top of its own, so the
        // two lines read as one block.
        _titleButton.VerticalContentAlignment = VerticalAlignment.Bottom;
        _titleButton.Click += (_, _) =>
        {
            // On a computer the name of a track leads to its album; a long one is told under the pointer.
            if (_wide && model.CanOpenAlbum) model.OpenAlbum();
            else model.ShowTitleTip();
        };
        // Before the buttons see the press: the right button opens the correction at once.
        AddHandler(PointerPressedEvent, (_, _) => _heldTrack = model.RenamedTrack, RoutingStrategies.Tunnel);
        _titleButton.MenuRequested += Rename;
        _favorite.Classes.Add("icon");
        _favorite.Content = _favoriteIcon;
        _favorite.Click += (_, _) => _ = model.Favorite.ToggleAsync();
        _networkMark.IsVisible = false;
        _networkMark.Margin = new Thickness(8, 0, 4, 0);
        AutomationProperties.SetAccessibilityView(_networkMark, AccessibilityView.Content);
        _download.Click += (_, _) =>
        {
            if (model.NetworkTrack is { } outside) model.Network?.Download(outside);
        };
        var titleRow = _titleRow = new Grid { ColumnDefinitions = new("*,Auto,Auto,Auto"), Margin = new Thickness(24, 8, 12, 0) };
        titleRow.Place(_titleButton, 0);
        titleRow.Place(_networkMark, 1);
        titleRow.Place(_download, 2);
        titleRow.Place(_favorite, 3);
        _layout.Place(titleRow, 0, 2);
        _artist.Classes.Remove("row");
        _artist.Classes.Add("link");
        _artist.HorizontalAlignment = HorizontalAlignment.Left;
        _artist.VerticalContentAlignment = VerticalAlignment.Top;
        _artist.Click += (_, _) => OpenArtist(_artist);
        _artist.MenuRequested += () =>
        {
            // The next track may have begun under the finger: the owner meant the one before.
            if (_model.RenamedTrack == _heldTrack)
            {
                CorrectArtist(_heldTrack, _artist);
            }
        };
        // A track the app chose takes an answer right here: it fits, or it does not. Why it was chosen is told in the menu.
        _lessLike = Ui.IconButton(Icons.ThumbDown, RecommendationTexts.LessLike, () => model.React(TasteReaction.LessLike, this.FindAncestorOfType<SheetHost>()));
        _lessLike.Name = "LessLikeButton";
        _moreLike = Ui.IconButton(Icons.ThumbUp, RecommendationTexts.MoreLike, () => model.React(TasteReaction.MoreLike));
        _moreLike.Name = "MoreLikeButton";
        // «Меньше такого» at the left edge and «Больше такого» under the ♥ at the right one: side by side a thumb missed its neighbor
        // and gave the opposite answer.
        _thumbs.Place(_lessLike, 0);
        _thumbs.Place(_moreLike, 2);
        var excluded = Ui.Text(RecommendationTexts.SessionExcluded, "Caption", 2);
        _excluded.Child = excluded;
        _excluded.HorizontalAlignment = HorizontalAlignment.Left;
        _excluded.Role(Border.BackgroundProperty, "Surface2");
        // The glyph of the left thumb stands under the first letter of the title, the right thumb under the ♥.
        _artist.Margin = new Thickness(24, 0, 12, 0);
        _thumbs.Margin = new Thickness(12, 0);
        _artistRow = new StackPanel { Children = { _artist, _thumbs, _excluded } };
        _layout.Place(_artistRow, 0, 3);

        _seek.Margin = new Thickness(24, 4);
        _seek.SeekRequested += seconds => model.SeekTo((long)Math.Round(seconds * 1000));
        _layout.Place(_seek, 0, 4);
        // A station: «В эфире» or its state instead of the seek bar, with «Повторить» or «Изменить» when the state offers one.
        _onAirText.Name = "RadioOnAirText";
        _onAirText.VerticalAlignment = VerticalAlignment.Center;
        _radioAction = Ui.Button(string.Empty, model.RunRadioAction, "chip");
        _radioAction.Name = "RadioActionButton";
        _radioAction.IsVisible = false;
        _onAir.Place(_onAirText, 0);
        _onAir.Place(_radioAction, 1);
        _layout.Place(_onAir, 0, 4);

        // Transport.
        _shuffle.Click += (_, _) => model.ToggleShuffle();
        _repeat.Click += (_, _) => model.CycleRepeat();
        _playPause.Click += (_, _) =>
        {
            model.PlayPause();
            _playPause.Playing = model.Session.ShowsPause;
        };
        var previous = _previous = Ui.IconButton(Icons.SkipPrevious, ShellTexts.Previous, model.Previous);
        previous.Name = "PreviousButton";
        var next = _next = Ui.IconButton(Icons.SkipNext, ShellTexts.Next, model.Next);
        next.Name = "NextButton";
        // The play circle is translucent white over the backdrop; shuffle and repeat show a dot while on.
        _playPause.Background = new SolidColorBrush(Color.FromArgb(41, 255, 255, 255));
        _playPause.CornerRadius = new CornerRadius(36);
        var transport = _transport = new Grid { ColumnDefinitions = new("*,*,Auto,*,*"), Margin = new Thickness(16, 0), RowSpacing = 4 };
        var shuffle = _shuffleBox = new StackPanel { Children = { _shuffle, _shuffleDot } };
        var repeat = _repeatBox = new StackPanel { Children = { _repeat, _repeatDot } };
        foreach (var (control, column) in new (Control, int)[] { (shuffle, 0), (previous, 1), (_playPause, 2), (next, 3), (repeat, 4) })
        {
            control.HorizontalAlignment = HorizontalAlignment.Center;
            control.VerticalAlignment = VerticalAlignment.Center;
            transport.Place(control, column);
        }

        _layout.Place(transport, 0, 5);
        var twoRows = false;
        _layout.SizeChanged += (_, _) =>
        {
            var width = _layout.Bounds.Width;
            if (width <= 0) return;

            var compact = width < 5 * TouchSize;
            var margin = compact ? 0 : Math.Clamp((width - 4 * TouchSize - PlaySize) / 2, 0, 16);
            transport.Margin = new Thickness(margin, 0);
            var playSize = Math.Clamp(width - 2 * margin - (compact ? 2 : 4) * TouchSize, TouchSize, PlaySize);
            _playPause.Width = _playPause.Height = playSize;
            _playPause.CornerRadius = new CornerRadius(playSize / 2);
            if (twoRows == compact) return;

            twoRows = compact;
            transport.ColumnDefinitions = new(compact ? "*,Auto,*" : "*,*,Auto,*,*");
            transport.RowDefinitions = new(compact ? "Auto,Auto" : "Auto");
            Grid.SetColumn(previous, compact ? 0 : 1);
            Grid.SetColumn(_playPause, compact ? 1 : 2);
            Grid.SetColumn(next, compact ? 2 : 3);
            Grid.SetColumn(repeat, compact ? 2 : 4);
            Grid.SetRow(shuffle, compact ? 1 : 0);
            Grid.SetRow(repeat, compact ? 1 : 0);
        };

        // Round buttons.
        _format = Round("FormatButton", Icons.Info, string.Empty, () => model.OpenLayer(NowPlayingLayer.About));
        _timer = Round("TimerButton", Icons.Timer, string.Empty, () => model.OpenLayer(NowPlayingLayer.Timer));
        _output = Round("OutputButton", Icons.Speaker, ShellTexts.Output, model.ShowOutputSwitcher);
        // The computer has its own place to choose where the sound goes.
        _output.IsVisible = OffersOutput;
        _queue = Round("QueueButton", Icons.QueueMusic, ShellTexts.Queue, () => model.OpenLayer(NowPlayingLayer.Queue));
        _lyrics = Round("LyricsButton", Icons.Lyrics, ShellTexts.Lyrics, () => LyricsRequested?.Invoke());
        _radioWish = Round("RadioWishlistButton", Icons.Add, RadioTexts.ToWishlist, model.AddRadioSong);
        _radioWish.IsVisible = false;
        _speed = Ui.Button("", Speed, "chip");
        _speed.Name = "EpisodeSpeed";
        _speed.IsVisible = false;
        _speed.HorizontalAlignment = HorizontalAlignment.Stretch;
        _buttons.Children.AddRange([_speed, _radioWish, _lyrics, _queue, _timer, _output, _format]);
        _buttons.Margin = new Thickness(PageMargin, 8, PageMargin, 16);
        _layout.Place(_buttons, 0, 6);

        _titleTip.Child = _titleTipText;
        _titleTip.Role(Border.BackgroundProperty, "Surface3");
        _titleTip.VerticalAlignment = VerticalAlignment.Center;
        _titleTip.Margin = new Thickness(24, 0);
        _titleTipText.Classes.Add("TextBody");
        Children.Add(_titleTip);

        ViewLifetime.Observe(this, model, OnModelChanged);
        ViewLifetime.Observe(this, model.Session, OnSessionChanged);
        ViewLifetime.Observe(this, model.Favorite, _ => UpdateFavorite());
        if (model.Network is { } network)
        {
            ViewLifetime.While(this, () =>
            {
                network.Changed += UpdateNetworkTrack;
                UpdateNetworkTrack();
            }, () =>
            {
                network.Changed -= UpdateNetworkTrack;
                Follow(null);
            });
        }
        ViewLifetime.While(this, () =>
        {
            model.TitleTipRequested += ShowTitleTip;
            model.HeartRequested += ShowHeart;
        }, () =>
        {
            model.TitleTipRequested -= ShowTitleTip;
            model.HeartRequested -= ShowHeart;
        });
    }

    /// <summary>
    /// Raised by «Текст».
    /// </summary>
    public event Action? LyricsRequested;

    /// <summary>
    /// Gets the button «⋮».
    /// </summary>
    public Button MenuButton { get; }

    /// <summary>
    /// Gets the button «Текст», where the focus returns when the lyrics close.
    /// </summary>
    public Button LyricsButton => _lyrics;

    /// <summary>
    /// Gets the area of the cover.
    /// </summary>
    public Control CoverHost { get; }

    /// <summary>
    /// Gets or sets the time source of the title tip and the heart; tests replace it.
    /// </summary>
    public TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>
    /// Gets or sets the time source of the touch gestures; tests replace it.
    /// </summary>
    public Func<TimeSpan> GestureClock
    {
        get => CoverSwipe.Clock;
        set => CoverSwipe.Clock = value;
    }

    /// <summary>
    /// Gets the duration of the last background change.
    /// </summary>
    public TimeSpan? LastBackgroundTransition { get; private set; }

    /// <summary>
    /// Gets the duration and the peak scale of the last ♥ pulse.
    /// </summary>
    internal (TimeSpan Duration, double Peak)? LastFavoritePulse { get; private set; }

    /// <summary>
    /// Gets how far the heart of the last double tap rose.
    /// </summary>
    internal double? LastHeartRise { get; private set; }

    /// <summary>
    /// Gets the swipe over the cover.
    /// </summary>
    internal SwipeGesture CoverSwipe { get; }

    internal SheetSwipe CollapseSwipe { get; }
    internal Artwork Cover => _cover;
    internal IEnumerable<(Control Row, int Order)> CascadeRows =>
        _layout.Children.Where(row => row != CoverHost && row != _words).Select(row =>
            (row, Grid.GetRow(row) switch { 0 => 0, 2 or 3 => 1, var index => index - 2 }));

    /// <summary>
    /// Leaves the system gesture areas to the system: the cover swipe and the seek bar do not start there.
    /// </summary>
    /// <param name="exclusion">
    /// The areas, in window coordinates.
    /// </param>
    public void SetGestureExclusion(IGestureExclusion? exclusion)
    {
        _gestureExclusion = exclusion;
        CoverSwipe.Exclusion = exclusion;
        _seek.Exclusion = exclusion;
    }

    /// <summary>
    /// Brings the seek bar to the current position when the page opens.
    /// </summary>
    public void SyncPosition() => _seek.Position = _model.Session.PositionMs / 1000.0;

    /// <summary>
    /// Keeps the controls inside the safe area; the background reaches the edges.
    /// </summary>
    /// <param name="insets">
    /// The safe area.
    /// </param>
    public void SetInsets(Thickness insets)
    {
        _insets = insets;
        _layout.Margin = insets;
    }

    private bool OffersOutput => HostFeatures.Current.IsPhone || _model.Remote is not null;

    /// <summary>
    /// A wide window keeps its bar with the controls below the page: the page shows the cover, the names and the lyrics, and repeats
    /// no button of the bar. A phone and a narrow window have their one column with everything in it.
    /// </summary>
    /// <param name="wide">
    /// Whether the bar is there.
    /// </param>
    internal void StandOverBar(bool wide)
    {
        if (wide == _wide)
        {
            return;
        }

        _wide = wide;
        _transport.IsVisible = !wide;
        _output.IsVisible = !wide && OffersOutput;
        _buttons.IsPlain = wide;
        foreach (var button in new[] { _radioWish, _format }) MakePlain(button, wide);
        ((Panel)_header.Parent!).Children.Remove(_header);
        _header.VerticalAlignment = wide ? VerticalAlignment.Top : VerticalAlignment.Stretch;
        if (wide) Children.Add(_header);
        else _layout.Children.Add(_header);
        ArrangeParts();
        OnModelChanged(null);
        UpdateNetworkTrack();
        SyncPosition();
        WideChanged?.Invoke();
    }

    /// <summary>
    /// Raised when the page changed between one column and two.
    /// </summary>
    internal event Action? WideChanged;

    /// <summary>
    /// Shows the lyrics above the seek bar of a wide page; the title goes under the cover then.
    /// </summary>
    /// <param name="lyrics">
    /// The lyrics, or <see langword="null"/> to take them away.
    /// </param>
    internal void ShowLyrics(LyricsView? lyrics)
    {
        if (_words is not null) _layout.Children.Remove(_words);
        _words = lyrics;
        if (lyrics is not null) _layout.Children.Add(lyrics);
        if (_lyrics.Content is StackPanel { Children: [Border { Child: PmIcon icon }, ..] })
            icon.ShowOn(lyrics is not null);
        ArrangeParts();
    }

    private LyricsView? _words;

    private void ArrangeParts()
    {
        var wide = _wide;
        var words = wide && _words is not null;
        _layout.ColumnDefinitions = new(words ? "2*,3*" : wide ? "*,*" : "*");
        _layout.RowDefinitions = new((wide ? FormattableString.Invariant($"{WideHeader},") : "Auto,") + (wide && !words ? "*,Auto,Auto,Auto,Auto,Auto,*" : "*,Auto,Auto,Auto,Auto,Auto"));
        Grid.SetRowSpan(CoverHost, wide && !words ? 7 : 1);
        CoverHost.VerticalAlignment = wide ? VerticalAlignment.Center : VerticalAlignment.Top;
        CoverHost.Margin = wide ? new Thickness(0, 0, 0, words ? 0 : WideHeader / 2) : default;
        // On a large screen the cover and the names stay together in the middle.
        _layout.MaxWidth = wide ? WideContent : double.PositiveInfinity;
        _title.Classes.Set("TextDisplay", wide && !words);
        _title.Classes.Set("TextTitle2", !wide || words);
        _artistText.Classes.Set("TextTitle2", wide && !words);
        _artistText.Classes.Set("TextBody", !wide || words);
        _buttons.Margin = wide ? new Thickness(12, 8, 12, 16) : new Thickness(PageMargin, 8, PageMargin, 16);
        // With the lyrics at the right the names of the track stand under its cover, without them beside it.
        foreach (var row in new Control[] { _titleRow, _artistRow, _onAir, _buttons })
            Grid.SetColumn(row, wide && !words ? 1 : 0);
        if (_words is null) return;
        Grid.SetColumn(_words, wide ? 1 : 0);
        Grid.SetRow(_words, 1);
        Grid.SetRowSpan(_words, 6);
    }

    private const double WideContent = 1280;
    private const double WideHeader = 56;

    private bool _wide;

    // Beside a mouse the caption stands in line with its sign, without the circle for a finger.
    private static void MakePlain(Button button, bool plain)
    {
        if (button.Content is not StackPanel { Children: [Border circle, ..] } face) return;
        face.Orientation = plain ? Orientation.Horizontal : Orientation.Vertical;
        face.Spacing = plain ? 8 : 4;
        circle.Width = circle.Height = plain ? 24 : 48;
        if (plain) circle.Background = null;
        else circle.Role(Border.BackgroundProperty, "Surface2");
        button.Padding = plain ? new Thickness(12, 6) : new Thickness(0, 4);
        // The fill under the pointer reaches as far above the text as below it.
        button.VerticalContentAlignment = plain ? VerticalAlignment.Center : VerticalAlignment.Top;
        if (face.Children is [_, TextBlock label]) label.VerticalAlignment = plain ? VerticalAlignment.Center : VerticalAlignment.Stretch;
        if (plain) button.MinHeight = 40;
        else button.ClearValue(MinHeightProperty);
    }

    private Button Round(string name, string glyph, string caption, Action click)
    {
        var icon = new PmIcon { Text = glyph, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var circle = new Border { Width = 48, Height = 48, CornerRadius = new CornerRadius(24), Child = icon, HorizontalAlignment = HorizontalAlignment.Center };
        circle.Role(Border.BackgroundProperty, "Surface2");
        // A large font wraps a caption to two lines instead of widening the button: five buttons stay in two rows.
        var label = Ui.Text(caption, "Caption", 2);
        label.Name = name + "Text";
        label.HorizontalAlignment = HorizontalAlignment.Center;
        label.TextAlignment = TextAlignment.Center;
        var button = new Button
        {
            Name = name,
            MinWidth = 48,
            Padding = new Thickness(0, 4),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            VerticalContentAlignment = VerticalAlignment.Top,
            Content = new StackPanel { Spacing = 4, Children = { circle, label } },
        };
        button.Classes.AddRange(["flat", "text"]);
        button.Click += (_, _) => click();
        AutomationProperties.SetName(button, caption);
        return button;
    }

    private static void SetRound(Button button, string caption, string? name = null, string? glyph = null)
    {
        if (button.Content is StackPanel { Children: [Border { Child: PmIcon icon }, TextBlock label] })
        {
            label.Text = caption;
            if (glyph is not null)
            {
                icon.Text = glyph;
            }
        }

        AutomationProperties.SetName(button, name ?? caption);
    }

    private static void SetText(TextBlock text, Control owner, string value)
    {
        if (text.Text != value)
        {
            text.Text = value;
        }

        if (AutomationProperties.GetName(owner) != value)
        {
            AutomationProperties.SetName(owner, value);
        }
    }

    private void OnModelChanged(string? property)
    {
        if (property is null or nameof(NowPlayingViewModel.PlayingFrom) or nameof(NowPlayingViewModel.SourceTarget))
        {
            // One line with an ellipsis, in the primary text colour: without a page to open the pill is not a button, but its
            // text stays as readable as when it is one.
            if (_source.Content != _sourceText)
            {
                _sourceText.TextTrimming = TextTrimming.CharacterEllipsis;
                _sourceText.Role(TextBlock.ForegroundProperty, "Text.Primary");
                _source.Content = _sourceText;
            }

            SetText(_sourceText, _source, _model.PlayingFrom);
            var opens = _model.SourceTarget is not null;
            _source.IsHitTestVisible = opens;
            _source.Focusable = opens;
        }

        if (property is null or nameof(NowPlayingViewModel.ShareBlock))
        {
            UpdateShare();
        }

        if (property is null or nameof(NowPlayingViewModel.FormatText))
        {
            SetRound(_format, string.IsNullOrEmpty(_model.FormatText) ? ShellTexts.AboutTrack : _model.FormatText,
                string.IsNullOrEmpty(_model.FormatText) ? ShellTexts.AboutTrack : ShellTexts.AboutTrack + ", " + _model.FormatText);
        }

        if (property is null or nameof(NowPlayingViewModel.TimerText) or nameof(NowPlayingViewModel.IsTimerActive))
        {
            SetRound(_timer, _model.TimerText, ShellTexts.TimerTitle + ": " + (_model.IsTimerActive ? _model.TimerText : ShellTexts.TimerIsOff));
        }

        if (property is null or nameof(NowPlayingViewModel.OutputGlyph) or nameof(NowPlayingViewModel.OutputName) or nameof(NowPlayingViewModel.OutputText))
        {
            SetRound(_output, _model.OutputText, _model.OutputName, _model.OutputGlyph);
        }

        if (property is null or nameof(NowPlayingViewModel.CanReact))
        {
            _thumbs.IsVisible = !_wide && _model.CanReact && !_model.IsRadio && _model.Session.State.Episode is null;
        }

        if (property is null or nameof(NowPlayingViewModel.Reaction))
        {
            ShowReaction(_moreLike, RecommendationTexts.MoreLike, _model.Reaction == TasteReaction.MoreLike);
            ShowReaction(_lessLike, RecommendationTexts.LessLike, _model.Reaction == TasteReaction.LessLike);
        }

        if (property is null or nameof(NowPlayingViewModel.IsSessionExcluded))
        {
            _excluded.IsVisible = _model.IsSessionExcluded && !_model.IsRadio && _model.Session.State.Episode is null;
        }

        if (property is null or nameof(NowPlayingViewModel.HasLyrics) or nameof(NowPlayingViewModel.IsRadio)
            or nameof(NowPlayingViewModel.RadioAction) or nameof(NowPlayingViewModel.CanAddRadioSong))
        {
            UpdateRadio();
        }

        if (property is null or nameof(NowPlayingViewModel.Shuffle))
        {
            if (_shuffle.Shuffling != _model.Shuffle)
            {
                _shuffle.Shuffling = _model.Shuffle;
            }

            _shuffleDot.IsVisible = _model.Shuffle;
        }

        if (property is null or nameof(NowPlayingViewModel.Repeat))
        {
            var mode = _model.Repeat switch
            {
                CoreRepeat.All => RepeatMode.All,
                CoreRepeat.One => RepeatMode.One,
                _ => RepeatMode.Off,
            };
            if (_repeat.Mode != mode)
            {
                _repeat.Mode = mode;
            }

            _repeatDot.IsVisible = _model.Repeat != CoreRepeat.Off;
        }

        if (property is null or nameof(NowPlayingViewModel.Artists) or nameof(NowPlayingViewModel.CanOpenArtist))
        {
            // A track of an unknown artist has no page to open, and its artist can be given.
            _artist.IsHitTestVisible = _model.CanOpenArtist || _model.RenamedTrack is not null;
        }
    }

    // A track that cannot be shared now keeps its button: pale, with the reason for TalkBack, and a press tells the reason to everyone.
    private void UpdateShare()
    {
        _share.IsVisible = _model.CanShare;
        // The second button on the right is balanced on the left: the source stays in the middle of the screen.
        if (HostFeatures.Current.IsPhone) _collapse.Margin = new Thickness(0, 0, _share.IsVisible ? TouchSize : 0, 0);
        var reason = Sharing.TrackShareActions.Reason(_model.ShareBlock);
        ((Control)_share.Content!).Opacity = reason is null ? 1 : Ui.MutedOpacity;
        var name = reason is null ? ShellTexts.Share : ShellTexts.Share + ", " + reason;
        if (AutomationProperties.GetName(_share) != name)
        {
            AutomationProperties.SetName(_share, name);
        }
    }

    private void Speed()
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host ||
            _model.Session.Playback is not Core.Playback.IPodcastPlayback player)
            return;
        var list = new StackPanel();
        foreach (var value in Enumerable.Range(8, 13))
            list.Children.Add(PlayerSheets.Row(SpeedLabel(value), () =>
            {
                host.TryCloseTop();
                _ = player.EpisodeSpeed(value);
            }, chosen: _model.Session.State.Episode?.Speed == value));
        host.Show(new BottomSheet(PlayerSheets.Header(Strings.Player_Speed), list) { Kind = SheetKind.Menu });
    }

    private static string SpeedLabel(int speed) => (speed / 10m).ToString("0.0", TextFormat.Current.Culture) + "×";

    // A station plays without a seek bar, shuffle, repeat, ♥, lyrics, queue or facts of a file; «В желаемое» takes its song on air.
    private void UpdateRadio()
    {
        var radio = _model.Session.Radio;
        var episode = _model.Session.State.Episode;
        var on = radio is not null || episode is not null;
        _seek.IsVisible = radio is null && !_wide;
        _onAir.IsVisible = radio is not null;
        _speed.IsVisible = episode is not null;
        if (episode is not null)
        {
            _speed.Content = SpeedLabel(episode.Speed);
            AutomationProperties.SetName(_speed, Loc.Format(Strings.Player_SpeedName, SpeedLabel(episode.Speed)));
        }
        if (_episodeTransport != (episode is not null))
        {
            _episodeTransport = episode is not null;
            _previous.Content = _episodeTransport ? Ui.Text("−15", "Headline") : new PmIcon { Text = Icons.SkipPrevious };
            _next.Content = _episodeTransport ? Ui.Text("+30", "Headline") : new PmIcon { Text = Icons.SkipNext };
            AutomationProperties.SetName(_previous, _episodeTransport ? Strings.Player_Back15 : ShellTexts.Previous);
            AutomationProperties.SetName(_next, _episodeTransport ? Strings.Player_Forward30 : ShellTexts.Next);
        }
        _shuffleBox.IsVisible = _repeatBox.IsVisible = !on;
        _favorite.IsVisible = !on && !_wide;
        _source.IsVisible = !on;
        _lyrics.IsVisible = !on && !_wide && _model.HasLyrics;
        _queue.IsVisible = !on && !_wide;
        _format.IsVisible = !on;
        // The timer belongs to the phone.
        _timer.IsVisible = HostFeatures.Current.IsPhone;
        _radioWish.IsVisible = _model.CanAddRadioSong;
        if (on)
            _thumbs.IsVisible = _excluded.IsVisible = false;
        _previous.IsEnabled = _model.Session.CanSkipPrevious;
        _next.IsEnabled = _model.Session.CanSkipNext;
        if (radio is null)
            return;

        var state = RadioTexts.Status(radio.Status);
        _onAirText.Text = state;
        _onAirText.IsVisible = state != _model.Session.Artist;
        var action = _model.RadioAction;
        _radioAction.IsVisible = action is not null;
        if (action is not null)
        {
            _radioAction.Content = action;
            AutomationProperties.SetName(_radioAction, action);
        }
    }

    // The cover of the new track arrives from the side opposite to where the swiped one left.
    private void EnterCover()
    {
        if (_entering is { } swipe)
        {
            _entering = null;
            CoverSwipe.EnterFrom(swipe);
        }
    }

    private void OnSessionChanged(string? property)
    {
        var session = _model.Session;
        if (property is nameof(PlaybackSession.Current))
        {
            EnterCover();
        }

        if (property is null or nameof(PlaybackSession.Current) or nameof(PlaybackSession.State))
        {
            SetText(_title, _titleButton, session.Title);
            _titleTipText.Text = session.Title;
            if (!HostFeatures.Current.IsPhone) ToolTip.SetTip(_titleButton, session.Title);
            if (_artist.Content != _artistText)
            {
                _artist.Content = _artistText;
            }

            SetText(_artistText, _artist, session.ArtistLine);
            UpdateNetworkTrack();
            // Setting the duration cancels a drag of the seek bar: only a new track may do that, not a playback tick.
            var duration = session.DurationMs / 1000.0;
            if (_seek.Duration != duration)
            {
                _seek.Duration = duration;
            }
            if (_playPause.Playing != session.ShowsPause)
            {
                _playPause.Playing = session.ShowsPause;
            }

            OnModelChanged(null);
        }

        // While the page is closed its bar does not follow the ticks; it catches up when the page opens (SyncPosition).
        if (property is null or nameof(PlaybackSession.Current) || (property is nameof(PlaybackSession.PositionMs) && IsEffectivelyVisible))
        {
            _seek.Position = session.PositionMs / 1000.0;
        }

        if (property is null or nameof(PlaybackSession.Cover))
        {
            ShowCover(session.Cover, property is not null);
        }

        if (property is null or nameof(PlaybackSession.Cover) || property == nameof(PlaybackSession.Current) && session.Cover is null)
        {
            UpdateBackground(property is not null);
        }
    }

    // A track outside the collection carries the mark of the network and «Скачать» beside its ♥.
    private void UpdateNetworkTrack()
    {
        var track = _model.NetworkTrack;
        _networkMark.IsVisible = track is not null;
        _download.IsVisible = !_wide && track is not null && _model.Network is not null;
        Follow(track);
        if (track is { } id && _model.Network is { } network)
        {
            NetworkTrackButtons.Show(_download, network.StateOf(id), _model.Session.Title);
        }
    }

    private void Follow(long? track)
    {
        if (_followed == track || _model.Network is not { } network)
        {
            return;
        }

        if (_followed is { } old)
        {
            network.Leave(old);
        }

        _followed = track;
        if (track is { } id)
        {
            network.Watch(id);
        }
    }

    private void UpdateFavorite()
    {
        var favorite = _model.Favorite;
        _favoriteIcon.IsFilled = favorite.IsFavorite;
        _favoriteIcon.ShowOn(favorite.IsFavorite);
        AutomationProperties.SetName(_favorite, favorite.ActionText);
        if (Ui.Animations && IsEffectivelyVisible)
        {
            // 1 -> 1.25 -> 1 over 220 ms around the centre of the icon.
            const double peak = 1.25;
            LastFavoritePulse = (MotionTimes.Favorite, peak);
            Pulse(_favoriteIcon, MotionTimes.Favorite, 1, peak, 1);
        }
    }

    /// <summary>
    /// The cover stays until the bitmap of the next one is ready, then the new one fades in over it.
    /// </summary>
    /// <param name="cover">
    /// The new cover.
    /// </param>
    /// <param name="animate">
    /// Whether the change is animated.
    /// </param>
    private void ShowCover(IImage? cover, bool animate)
    {
        var version = ++_coverVersion;
        var previous = _cover.Source;
        _cover.Source = cover;

        // A cover that is still arriving after a swipe has nothing to fade from: the old one has left the screen.
        if (!animate || !Ui.Animations || previous is null || cover is null || CoverSwipe.Offset != 0)
        {
            _coverPrevious.Source = null;
            _coverPrevious.IsVisible = false;
            return;
        }

        _coverPrevious.Source = previous;
        _coverPrevious.IsVisible = true;
        DesignSystem.Motion.Motion.Animate(_cover, "Opacity", MotionTimes.Medium, 0, 1);

        // The old bitmap is released a second after the change; the layer lets go of it long before that.
        _coverTimer?.Dispose();
        _coverTimer = Clock.CreateTimer(_ => Dispatcher.UIThread.Post(() =>
        {
            if (version == _coverVersion)
            {
                _coverPrevious.Source = null;
                _coverPrevious.IsVisible = false;
            }
        }), null, MotionTimes.Medium, Timeout.InfiniteTimeSpan);
    }

    private static void Pulse(Visual target, TimeSpan duration, double start, double middle, double end, double rise = 0)
    {
        if (ElementComposition.GetElementVisual(target) is not { } visual)
        {
            return;
        }

        visual.CenterPoint = new Vector3D(target.Bounds.Width / 2, target.Bounds.Height / 2, 0);
        DesignSystem.Motion.Motion.AnimateVector(target, "Scale", duration, new Vector3D(start, start, 1), new Vector3D(end, end, 1),
            middle: new Vector3D(middle, middle, 1));
        if (rise > 0)
        {
            var origin = new Vector3D(target.Bounds.X, target.Bounds.Y, 0);
            DesignSystem.Motion.Motion.AnimateVector(target, "Offset", duration, origin, origin - new Vector3D(0, rise, 0));
        }
    }

    private static Ellipse Dot(string name)
    {
        var dot = new Ellipse
        {
            Name = name, Width = 4, Height = 4, Margin = new Thickness(0, 2, 0, 0), IsVisible = false, IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        dot.Role(Shape.FillProperty, "Accent");
        return dot;
    }

    /// <summary>
    /// The background follows the cover; an album without a cover gets its own gradient. The change runs 400 ms.
    /// </summary>
    /// <param name="animate">
    /// Whether the change is animated.
    /// </param>
    private async void UpdateBackground(bool animate)
    {
        var request = ++_blurRequest;
        Bitmap? blurred = null;
        if (_model.Session.Cover is { Bitmap: { } bitmap } cover)
        {
            using var lease = cover.Retain();
            try
            {
                blurred = await Task.Run(() => BackgroundCache.BlurThumbnail(bitmap));
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or NotSupportedException)
            {
                Ui.Service<ILoggerFactory>()?.CreateLogger<NowPlayingView>().LogWarning(error, "Could not blur the playing cover.");
            }

            if (request != _blurRequest)
            {
                blurred?.Dispose();
                return;
            }
        }

        ClearPreviousBackground();
        // The layers stay in place; only their content moves from the current layer to the previous one.
        _backgroundPrevious.Background = _backgroundCurrent.Background;
        _imagePrevious.Source = _imageCurrent.Source;
        _scrimPrevious.IsVisible = _scrimCurrent.IsVisible;
        if (blurred != null)
        {
            _backgroundCurrent.Background = null;
            _imageCurrent.Source = blurred;
            _scrimCurrent.IsVisible = true;
        }
        else
        {
            var album = _model.AlbumColor;
            _backgroundCurrent.Background = Gradient(Color.FromUInt32(0xff000000 | album.Packed), Color.FromRgb(11, 12, 15));
            _imageCurrent.Source = null;
            _scrimCurrent.IsVisible = false;
        }

        // The previous layer only shows through while the new one fades in; then it lets go of the old cover.
        var version = ++_backgroundVersion;
        if (animate)
        {
            LastBackgroundTransition = MotionTimes.Long;
            DesignSystem.Motion.Motion.Animate(_backgroundCurrent, "Opacity", MotionTimes.Long, 0, 1);
            DispatcherTimer.RunOnce(() =>
            {
                if (version == _backgroundVersion)
                {
                    ClearPreviousBackground();
                }
            }, MotionTimes.Long);
        }
        else
        {
            ClearPreviousBackground();
        }
    }

    private void ClearPreviousBackground()
    {
        _backgroundPrevious.Background = null;
        (_imagePrevious.Source as Bitmap)?.Dispose();
        _imagePrevious.Source = null;
        _scrimPrevious.IsVisible = false;
    }

    private static Image BackdropImage(string? name = null) =>
        new() { Name = name, Stretch = Stretch.UniformToFill };

    private static Border Scrim() =>
        new() { IsVisible = false, Background = Gradient(Color.FromArgb(160, 0, 0, 0), Color.FromArgb(230, 0, 0, 0)) };

    private static LinearGradientBrush Gradient(Color top, Color bottom) => new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops = [new GradientStop(top, 0), new GradientStop(bottom, 1)],
    };

    private void OnCoverReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (CoverSwipe.ConsumeClick())
        {
            _doubleTap.Reset();
            return;
        }

        // ♥ stands in sight of a mouse.
        if (!Touch.Is(e)) return;

        var point = e.GetPosition(CoverHost);
        if (_doubleTap.Tap(point.X, point.Y, GestureClock()))
        {
            _ = _model.DoubleTapCoverAsync();
        }
    }

    private void ShowHeart()
    {
        _heart.IsVisible = true;
        if (Ui.Animations)
        {
            // The heart grows, holds and rises while it fades.
            _heart.UpdateLayout();
            const double rise = 32;
            LastHeartRise = rise;
            DesignSystem.Motion.Motion.Animate(_heart, "Opacity", HeartDuration, 0, 0, middle: 1);
            Pulse(_heart, HeartDuration, .6, 1.15, 1, rise);
        }

        _heartTimer?.Dispose();
        _heartTimer = Clock.CreateTimer(_ => Dispatcher.UIThread.Post(() => _heart.IsVisible = false), null, HeartDuration, Timeout.InfiniteTimeSpan);
    }

    private void ShowTitleTip()
    {
        _titleTip.IsVisible = true;
        _tipTimer?.Dispose();
        _tipTimer = Clock.CreateTimer(_ => Dispatcher.UIThread.Post(() => _titleTip.IsVisible = false), null, TitleTipDuration,
            Timeout.InfiniteTimeSpan);
    }

    // The keyboard opens at once: the owner held the title for long enough to mean it.
    private void Rename()
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } sheets || (Snackbars ?? Ui.Service<SnackbarQueue>()) is not { } messages)
        {
            return;
        }

        // The next track may have begun under the finger: the owner meant the one before.
        if (_model.RenamedTrack != _heldTrack)
        {
            return;
        }

        if (_model.RenamedTrack is not { } track || _model.NewTagEditor?.Invoke() is not { } editor)
        {
            messages.Show(new(ShellTexts.RenameOwnOnly));
            return;
        }

        _titleTip.IsVisible = false;
        _ = RenameTrackSheet.ShowAsync(sheets, messages, editor, track);
    }

    private void CorrectArtist(long? track, Control source)
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } sheets)
        {
            return;
        }

        if (track is not { } own)
        {
            (Snackbars ?? Ui.Service<SnackbarQueue>())?.Show(new(ShellTexts.CorrectOwnOnly));
            return;
        }

        Ui.Service<Library.ArtistCorrectionFlow>()?.OfTrack(sheets, own, source);
    }

    // Each of several artists has a page of its own: the owner says which one.
    internal void OpenArtist(Control source)
    {
        if (_model is { CanOpenArtist: true, Artists: { Count: > 1 } artists } && this.FindAncestorOfType<SheetHost>() is { } sheets)
        {
            PlayerSheets.Choices(sheets, ShellTexts.ToArtist, artists.Select(artist => (artist.Name, (Action)(() => _model.OpenArtist(artist)))), source);
            return;
        }

        _model.OpenArtist();
    }

    private void ShowWhy()
    {
        if (this.FindAncestorOfType<SheetHost>() is { } sheets)
        {
            _model.ShowWhy(sheets, MenuButton);
        }
    }

    private static void ShowReaction(Button button, string label, bool given)
    {
        var icon = (PmIcon)button.Content!;
        if (icon.IsFilled == given && AutomationProperties.GetName(button) is { Length: > 0 } spoken && spoken != label == given)
        {
            return;
        }

        icon.IsFilled = given;
        icon.ShowOn(given);
        AutomationProperties.SetName(button, given ? string.Format(Strings.ActionState, label, Strings.Selected) : label);
    }

    internal Action? OpenCarMode { get; set; }

    /// <summary>
    /// Opens the menu of what plays; the bar of a wide window asks for it too.
    /// </summary>
    internal void ShowMenu()
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } sheets || (Snackbars ?? Ui.Service<SnackbarQueue>()) is not { } snackbars)
        {
            return;
        }

        if (_model.NetworkTrack is { } outside && _model.Network is { } network)
        {
            network.Try(async () => ShowMenu(sheets, snackbars, await network.MenuAsync(sheets, outside, Core.Playback.PlaybackSurfaces.NowPlaying, MenuButton)));
            return;
        }

        ShowMenu(sheets, snackbars, null);
    }

    // A track of the collection has its own first group; one outside it has the actions of the network tracks there.
    private void ShowMenu(SheetHost sheets, SnackbarQueue snackbars, IReadOnlyList<IEnumerable<MenuAction>>? outside)
    {
        var model = _model;
        MenuAction Go(string label, string glyph, Action action, bool applicable) => new(label, glyph, () =>
        {
            action();
            return null;
        }, applicable);
        // A station has no track, and a preview that loads is not the track of the queue: only what does not belong to one (the car, the equalizer).
        MenuAction[] general =
        [
            .. OpenCarMode is { } car ? [Go(CarModeTexts.Title, Icons.DirectionsCar, car, true)] : Array.Empty<MenuAction>(),
            .. model.Equalizer is not null ? [Go(EqualizerTexts.Title, Icons.GraphicEq, ShowEqualizer, true)] : Array.Empty<MenuAction>(),
        ];
        MenuAction[] own =
        [
            Go(ShellTexts.ToAlbum, Icons.Album, model.OpenAlbum, model.CanOpenAlbum),
            Go(ShellTexts.ToArtist, Icons.Person, () => OpenArtist(MenuButton), model.CanOpenArtist),
            // The next track may begin while the menu is open: it stays the menu of this one.
            .. model.RenamedTrack is { } corrected && Ui.Service<Library.ArtistCorrectionFlow>() is not null
                ? [Go(ShellTexts.CorrectArtist, Icons.Edit, () => CorrectArtist(corrected, MenuButton), true)]
                : Array.Empty<MenuAction>(),
            .. model.Session is { IsPreview: false, Current: { TrackId: > 0 } track } &&
                this.FindAncestorOfType<ShellView>()?.DataContext is ShellViewModel shell
                ? [FindElsewhere.Action(SearchIntent.Track(track.Artist, track.Title), shell, online: false)]
                : Array.Empty<MenuAction>(),
            Go(ShellTexts.ToPlaylist, Icons.PlaylistAdd, model.AddToPlaylist, model.CanAddToPlaylist),
            .. model.ShareItem() is { } share ? [share] : Array.Empty<MenuAction>(),
            Go(ShellTexts.Lyrics, Icons.Lyrics, () => LyricsRequested?.Invoke(), true),
            Go(ShellTexts.AboutTrack, Icons.Info, () => model.OpenLayer(NowPlayingLayer.About), true),
        ];
        IEnumerable<IEnumerable<MenuAction>> actions = model.IsRadio || model.Session.IsPreviewPending || model.Session.State.Episode is not null ? [general] :
        [
            .. outside ?? [own, model.ArtistItems(sheets, MenuButton)],
            .. model.Why is not null ? [[Go(RecommendationTexts.WhyTitle, Icons.Info, ShowWhy, true)]] : Array.Empty<IEnumerable<MenuAction>>(),
            // The bar of a wide window has the seek line in sight.
            sheets.Floats ? [] :
            [
                Go(ShellTexts.SeekBack, Icons.Replay10, () => model.SeekBy(false), true),
                Go(ShellTexts.SeekForward, Icons.Forward10, () => model.SeekBy(true), true),
            ],
            [
                .. model.Recommendations is { } recommendations ? [recommendations.SessionItem()] : Array.Empty<MenuAction>(),
                .. OpenCarMode is { } openCar ? [Go(CarModeTexts.Title, Icons.DirectionsCar, openCar, true)] : Array.Empty<MenuAction>(),
                .. model.Equalizer is not null ? [Go(EqualizerTexts.Title, Icons.GraphicEq, ShowEqualizer, true)] : Array.Empty<MenuAction>(),
            ],
        ];
        var sheet = ActionMenu.Create(model.Session.Title, model.Session.Artist, model.Session.Cover, actions, sheets, snackbars);
        sheets.Show(sheet, MenuButton);
    }

    // The sheet opens after the menu has closed, at the segment of the current output.
    private void ShowEqualizer()
    {
        if (_model.Equalizer is { } equalizer && this.FindAncestorOfType<SheetHost>() is { } sheets)
            sheets.Show(Settings.EqualizerView.Sheet(equalizer), MenuButton);
    }

    /// <summary>
    /// Gets or sets the snackbars the menu reports to.
    /// </summary>
    public SnackbarQueue? Snackbars { get; set; }
}
