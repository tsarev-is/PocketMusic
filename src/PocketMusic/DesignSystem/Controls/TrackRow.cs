using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Text;
using PocketMusic.Player;
using PocketMusic.Resources;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Displays track metadata and provides independent playback, menu and swipe gestures.
/// </summary>
public sealed class TrackRow : TemplatedControl
{
    private readonly Grid layout = new() { ColumnDefinitions = new("16,Auto,*,Auto,0,Auto,Auto,Auto,16"), RowDefinitions = new("*,Auto,Auto,*") };
    private readonly ItemSurface play = new();
    private readonly TextBlock title = Ui.Text(""), subtitle = Ui.Text("", "Subhead"), time = Ui.Text("", "Caption");
    private readonly TextBlock number = Ui.Text("", "Caption");
    private readonly CollectionMark? collectionMark;
    private readonly Control timing;
    private readonly StackPanel? albumMetadata;
    private bool metadataBelow;

    // The names of the albums stand in a column of their own on the wide page of a computer.
    private const int AlbumColumn = 4;
    private const double AlbumColumnFrom = 720;
    private readonly TextBlock album = Ui.Text("", "Subhead");
    private bool albumBeside, hovered;
    private readonly StackPanel badges = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly Artwork artwork = new();
    private readonly Equalizer equalizer = new();
    private readonly Border sign;
    private PlaybackSession? player;
    private long? trackId;
    private TrackState? playing;
    private readonly Button more;
    private readonly Border stripe = new();
    private readonly PmIcon cueIcon = new() { Text = Icons.PlaylistAdd };
    private readonly TextBlock cueLabel = Ui.Text(Strings.QueueAtEnd, "Subhead");
    private (string Label, string Glyph, Action Run)? leftAction;
    private bool toLeft, brightAction;
    private readonly TranslateTransform translate = new();
    private readonly HorizontalSwipeTracker swipe = new();
    private readonly DownwardFling fling = new();
    private LongPressTracker? hold;
    private long pressedAt;
    private TimeSpan Elapsed => Stopwatch.GetElapsedTime(pressedAt);
    private DispatcherTimer? holdTimer, springTimer;
    private Spring spring;
    private Point origin;
    private double lastX, velocity;
    private TimeSpan lastMove;
    private bool tracking, suppressClick;

    /// <summary>
    /// Identifies the bindable Model property.
    /// </summary>
    public static readonly StyledProperty<TrackRowModel> ModelProperty = AvaloniaProperty.Register<TrackRow, TrackRowModel>(
        nameof(Model), new TrackRowModel("", "", "", TimeSpan.Zero));

    /// <summary>
    /// Gets or sets the feedback provider for gestures on this row.
    /// </summary>
    public IHaptics? Haptics { get; set; } = Ui.Service<IHaptics>();

    /// <summary>
    /// Gets or sets the areas of the window where a swipe does not begin.
    /// </summary>
    public IGestureExclusion? Exclusion { get; set; }

    /// <summary>
    /// Raised on a tap when the track is available.
    /// </summary>
    public event Action? PlayRequested;

    /// <summary>
    /// Raised when a finger or the mouse comes down on the row, before it is known whether it taps, holds or swipes.
    /// </summary>
    public event Action? Touched;

    /// <summary>
    /// Raised for the overflow action, a long press or a tap on an unavailable track.
    /// </summary>
    public event Action? MenuRequested;

    /// <summary>
    /// Overrides the default long-press menu when the owning list supports selection.
    /// </summary>
    public event Action? HoldRequested;

    /// <summary>
    /// Raised when a rightward swipe commits the queue action.
    /// </summary>
    public event Action? QueueAtEndRequested;

    /// <summary>
    /// Gets or sets the image displayed in the row's artwork slot.
    /// </summary>
    public IImage? ArtworkSource { get => artwork.Source; set => artwork.Source = value; }

    /// <summary>
    /// Gets or sets the placeholder picture shown in the artwork slot while the track has no cover.
    /// </summary>
    public PlaceholderArt? ArtworkFallback { get => artwork.Fallback; set => artwork.Fallback = value; }

    /// <summary>
    /// Gets the artwork slot (for tests).
    /// </summary>
    internal Artwork ArtworkSlot => artwork;

    /// <summary>
    /// Gets or sets the metadata and playback state displayed by the row.
    /// </summary>
    public TrackRowModel Model { get => GetValue(ModelProperty); set => SetValue(ModelProperty, value); }

    /// <summary>
    /// Gets or sets the track the row stands for, a negative number for one outside the collection. With it the row marks itself while the
    /// track plays or stands paused, so the list neither follows the playback nor is built again for it.
    /// </summary>
    public long? TrackId
    {
        get => trackId;
        set
        {
            trackId = value;
            FollowPlayer();
        }
    }

    /// <summary>
    /// Gets whether the track plays, for the sign, the title and the spoken name.
    /// </summary>
    internal TrackState State => playing ?? Model.State;

    /// <summary>
    /// Controls whether playback and row menu actions are available.
    /// </summary>
    public bool ShowActions
    {
        get => more.IsVisible;
        set
        {
            more.IsVisible = play.IsVisible = value;
            (ControlAutomationPeer.FromElement(this) as RowPeer)?.Refresh();
        }
    }

    internal CheckBox AsChoice(string label, bool selected)
    {
        // The check row supplies the insets and is the only tap and accessibility target.
        layout.ColumnDefinitions[0].Width = layout.ColumnDefinitions[^1].Width = new GridLength(0);
        ShowActions = false;
        IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        if (Model.Duration == TimeSpan.Zero) time.IsVisible = false;
        var check = Ui.CheckRow(label, selected);
        check.Content = this;
        AutomationProperties.SetName(check, label);
        return check;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ModelProperty) Refresh();
    }

    private Control? inline;
    private IDisposable? titleBrush;
    private bool? activeTitle;

    /// <summary>
    /// Creates a row with separate playback and overflow actions.
    /// </summary>
    public TrackRow() : this(false) { }

    internal TrackRow(bool showCollectionMark)
    {
        ClipToBounds = true;
        this.Role(MinHeightProperty, "Size.TrackRow");
        layout.Role(HeightProperty, "Size.TrackRow");
        var cue = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center
        };
        cue.Children.Add(cueIcon);
        cueLabel.Role(TextBlock.ForegroundProperty, "Accent.Label");
        cueIcon.Role(TextBlock.ForegroundProperty, "Accent.Label");
        cue.Children.Add(cueLabel);
        stripe.Child = cue;
        stripe.Role(BackgroundProperty, "Accent");
        stripe.IsVisible = false;
        AutomationProperties.SetAccessibilityView(stripe, AccessibilityView.Raw);
        // The tapping surface stays put while the contents follow the finger or spring back.
        Template = new FuncControlTemplate<TrackRow>((_, _) => layout);
        play.SetArtworkScope(layout);
        layout.Place(play, 0);
        Grid.SetColumnSpan(play, 9);
        Grid.SetRowSpan(play, 4);
        stripe.ClipToBounds = true;
        stripe.IsHitTestVisible = false;
        layout.Place(stripe, 0);
        Grid.SetColumnSpan(stripe, 9);
        Grid.SetRowSpan(stripe, 4);

        play.Click += (_, _) =>
        {
            if (suppressClick) { suppressClick = false; return; }
            if (Model.UnavailableReason != null) MenuRequested?.Invoke(); else PlayRequested?.Invoke();
        };
        // Three digits at a large font are wider than the usual place.
        number.MinWidth = 32;
        number.TextAlignment = TextAlignment.Center;
        title.FontWeight = FontWeight.Medium;
        time.Margin = new Thickness(8, 0);
        time.Name = "TrackDuration";
        more = Ui.IconButton(Icons.MoreVert, "", () => MenuRequested?.Invoke());
        if (!HostFeatures.Current.IsPhone)
        {
            hoverSign = new PmIcon
            {
                Text = Icons.PlayArrow, IsFilled = true, IsVisible = false,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            };
            PointerEntered += (_, _) => Hover(true);
            PointerExited += (_, _) => Hover(false);
        }

        sign = new Border { Child = hoverSign is null ? equalizer : new Panel { Children = { equalizer, hoverSign } }, CornerRadius = artwork.CornerRadius, VerticalAlignment = VerticalAlignment.Center };
        foreach (var leading in new Control[] { artwork, number, sign })
        {
            leading.Margin = new Thickness(0, 0, 12, 0);
            layout.Place(leading, 1);
            Grid.SetRowSpan(leading, 4);
        }
        layout.Place(title, 2, 1);
        // The badges («missing», the cloud) stand in the middle of the row, as the time does, not beside the first line of a row of two.
        layout.Place(badges, 3);
        badges.VerticalAlignment = VerticalAlignment.Center;
        layout.Place(subtitle, 2, 2);
        Grid.SetColumnSpan(subtitle, 2);
        timing = time;
        if (showCollectionMark)
        {
            collectionMark = new CollectionMark { IsMarked = false };
            time.Margin = new Thickness(4, 0, 8, 0);
            timing = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
                Children = { collectionMark, time },
            };
            AutomationProperties.SetAccessibilityView(timing, AccessibilityView.Raw);
            albumMetadata = new StackPanel { Name = "AlbumTrackMetadata", Orientation = Orientation.Horizontal, Spacing = 8, IsVisible = false };
            layout.Place(albumMetadata, 2, 3);
            Grid.SetColumnSpan(albumMetadata, 5);
            layout.Height = double.NaN;
            layout.RowDefinitions = new("*,Auto,Auto,Auto,*");
            layout.RowDefinitions[0].MinHeight = layout.RowDefinitions[4].MinHeight = 8;
            foreach (var visual in new Control[] { play, stripe, number, artwork, sign, more })
                Grid.SetRowSpan(visual, 5);
            title.Name = "AlbumTrackTitle";
            title.MaxLines = 2;
            title.TextWrapping = TextWrapping.Wrap;
        }
        layout.Place(timing, showCollectionMark ? 6 : 5);
        layout.Place(more, 7);
        layout.Place(album, AlbumColumn);
        Grid.SetRowSpan(timing, layout.RowDefinitions.Count);
        Grid.SetRowSpan(badges, layout.RowDefinitions.Count);
        Grid.SetRowSpan(more, layout.RowDefinitions.Count);
        Grid.SetRowSpan(album, layout.RowDefinitions.Count);
        album.Name = "TrackAlbum";
        album.Margin = new Thickness(24, 0, 16, 0);
        album.IsVisible = false;
        album.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        foreach (var visual in new Control[] { title, subtitle, album, badges, time, number, sign, artwork })
        {
            visual.IsHitTestVisible = false;
            if (visual != time) visual.RenderTransform = translate;
            AutomationProperties.SetAccessibilityView(visual, AccessibilityView.Raw);
        }
        more.RenderTransform = translate;
        timing.RenderTransform = translate;
        time.Role(TextBlock.ForegroundProperty, albumMetadata is null ? "Text.Tertiary" : "Text.Secondary");
        subtitle.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        // The whole row is swiped, its buttons too: a finger that goes to the left usually comes down on «Ещё».
        AddHandler(PointerPressedEvent, Press, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, Move, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, Release, RoutingStrategies.Tunnel);
        AddHandler(PointerCaptureLostEvent, (_, args) => LoseCapture(args), RoutingStrategies.Direct | RoutingStrategies.Bubble, true);
        ShowCue(left: false);
        RowActions.Attach(play, SwipeActions);
        AttachedToVisualTree += (_, _) =>
        {
            player = Ui.Service<PlaybackSession>();
            if (player is null) return;
            player.PlayingChanged += FollowPlayer;
            FollowPlayer();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            Cancel();
            ResetPosition();
            player?.PlayingChanged -= FollowPlayer;
            player = null;
        };
        Refresh();
    }

    /// <summary>
    /// Gives the row an action for a swipe to the left, shown under the finger as the one of the queue is, or takes it away.
    /// </summary>
    /// <param name="label">
    /// What the swipe does, or <see langword="null"/> when a swipe to the left does nothing.
    /// </param>
    /// <param name="glyph">
    /// The picture beside the label.
    /// </param>
    /// <param name="action">
    /// The action.
    /// </param>
    internal void SetLeftSwipe(string? label, string glyph = "", Action? action = null) =>
        leftAction = label is null || action is null ? null : (label, glyph, action);

    private bool CanSwipeRight => Model.CanQueue && Model.UnavailableReason == null;

    // What the swipes do, for a screen reader that has no swipes of its own for a row.
    private List<RowAction> SwipeActions()
    {
        var actions = new List<RowAction>();
        if (CanSwipeRight && QueueAtEndRequested is { } queue) actions.Add(new(Strings.QueueAtEnd, queue));
        if (leftAction is { } left) actions.Add(new(left.Label, left.Run));
        return actions;
    }

    // The hint lies under the side the row leaves.
    private void ShowCue(bool left)
    {
        toLeft = left;
        (cueLabel.Text, cueIcon.Text) = left && leftAction is { } action ? (action.Label, action.Glyph) : (Strings.QueueAtEnd, Icons.PlaylistAdd);
        stripe.HorizontalAlignment = stripe.Child!.HorizontalAlignment = left ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        stripe.Child.Margin = left ? new Thickness(0, 0, 16, 0) : new Thickness(12, 0, 0, 0);
    }

    internal void SetOwned(bool owned)
    {
        collectionMark?.IsMarked = owned;
        UpdatePlayName();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new RowPeer(this);

    private sealed class RowPeer(TrackRow row) : ControlAutomationPeer(row)
    {
        protected override IReadOnlyList<AutomationPeer> GetChildrenCore() => !row.ShowActions ? []
            : row.inline is { IsVisible: true }
                ? [CreatePeerForElement(row.play), CreatePeerForElement(row.inline), CreatePeerForElement(row.more)]
                : [CreatePeerForElement(row.play), CreatePeerForElement(row.more)];
        internal void Refresh() => InvalidateChildren();
    }

    /// <summary>
    /// Shows an action of its own beside the menu («Скачать» of a missing track), or hides it.
    /// </summary>
    /// <param name="label">
    /// The label, or <see langword="null"/> to hide the action.
    /// </param>
    /// <param name="action">
    /// What the action does.
    /// </param>
    /// <param name="glyph">
    /// The picture shown instead of the label.
    /// </param>
    /// <param name="bright">
    /// Whether the action stays bright on the pale row of an unavailable track: it is what makes the track available again.
    /// </param>
    public void SetInlineAction(string? label, Action? action, string? glyph = null, bool bright = false)
    {
        brightAction = bright && label is not null && action is not null;
        Dim();
        if (label is null || action is null)
        {
            if (inline is { IsVisible: true })
            {
                inline.IsVisible = false;
                UpdateAlbumSpans();
                InvalidateMeasure();
            }
            (ControlAutomationPeer.FromElement(this) as RowPeer)?.Refresh();
            return;
        }

        var button = glyph is null ? Ui.Button(label, action) : Ui.IconButton(glyph, label, action);
        button.Name = "TrackRowInlineAction";
        AutomationProperties.SetName(button, $"{label}, {Model.Title}");
        SetInlineControl(button);
    }

    /// <summary>
    /// Places a control before «⋮».
    /// </summary>
    /// <param name="control">
    /// The control, which moves with the row under a swipe.
    /// </param>
    internal void SetInlineControl(Control control)
    {
        if (inline is not null) layout.Children.Remove(inline);
        inline = control;
        inline.RenderTransform = translate;
        layout.Place(inline, collectionMark is null ? 6 : 5);
        Grid.SetRowSpan(inline, albumMetadata is null ? 4 : 5);
        UpdateAlbumSpans();
        InvalidateMeasure();
        (ControlAutomationPeer.FromElement(this) as RowPeer)?.Refresh();
    }

    internal void SetFullAlbumTrackTitle(bool full)
    {
        title.MaxLines = full ? 0 : 2;
        title.TextTrimming = full ? TextTrimming.None : TextTrimming.CharacterEllipsis;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var beside = !HostFeatures.Current.IsPhone && albumMetadata is null && availableSize.Width is >= AlbumColumnFrom and < double.PositiveInfinity;
        if (beside != albumBeside)
        {
            albumBeside = beside;
            layout.ColumnDefinitions[2].Width = new GridLength(beside ? 3 : 1, GridUnitType.Star);
            ShowSubtitle();
        }

        if (albumMetadata is not null)
        {
            var width = availableSize.Width - 32;
            foreach (var control in new[] { number, timing, badges, inline, more })
            {
                if (control is not { IsVisible: true }) continue;
                control.Measure(Size.Infinity);
                width -= control.DesiredSize.Width;
            }

            // Reserve room for roughly twelve title characters at the rendered font size.
            var below = width < title.FontSize * 7;
            if (below != metadataBelow)
            {
                metadataBelow = below;
                var from = below ? layout.Children : albumMetadata.Children;
                var to = below ? albumMetadata.Children : layout.Children;
                foreach (var control in new[] { timing, badges })
                {
                    from.Remove(control);
                    to.Add(control);
                }
                albumMetadata.IsVisible = below;
            }

            UpdateAlbumSpans();
        }
        return base.MeasureOverride(availableSize);
    }

    // The second line goes under the badges only while there are none.
    private int SubtitleSpan => badges.Children.Count > 0 ? 1 : 2;

    private void UpdateAlbumSpans()
    {
        if (albumMetadata is null)
            return;

        // The inline action owns column five even in the stacked layout.
        var span = inline is { IsVisible: true } ? 3 : 5;
        Grid.SetColumnSpan(title, metadataBelow ? span : 1);
        Grid.SetColumnSpan(subtitle, metadataBelow ? span : SubtitleSpan);
        Grid.SetColumnSpan(albumMetadata, span);
    }

    private void Refresh()
    {
        var model = Model;
        title.Text = model.Title;
        ShowSubtitle();
        badges.Children.Clear();
        foreach (var value in (model.Badges ?? []).Take(3))
        {
            var badge = Ui.Text(value, "Badge");
            badge.Role(TextBlock.ForegroundProperty, value == "•" ? "Accent" : "Text.Secondary");
            badges.Children.Add(badge);
        }

        if (model.FromNetwork) badges.Children.Add(NetworkTracks.NetworkTrackButtons.Cloud());

        // The badges stand apart from the title; with none, the title keeps the whole width. The second line stops before them.
        badges.Margin = badges.Children.Count > 0 ? new Thickness(8, 0, 0, 0) : default;
        if (albumMetadata is null)
            Grid.SetColumnSpan(subtitle, SubtitleSpan);
        else
            UpdateAlbumSpans();
        time.IsVisible = !model.FromNetwork && (model.UnavailableReason == null || model.Duration > TimeSpan.Zero);
        time.Text = time.IsVisible ? TextFormat.TrackTime(model.Duration) : "";
        number.Text = TextFormat.Number(model.Number);
        artwork.IsVisible = model.Variant != RowVariant.Album;
        AutomationProperties.SetName(more, string.Format(Strings.More, model.Title));
        ShowState();
    }

    // The second line tells what the column of albums does not.
    private void ShowSubtitle()
    {
        var named = albumBeside && Model is { Variant: not RowVariant.Album, Status: null, UnavailableReason: null };
        // The column keeps its place in every row of a list with covers, also in one that has nothing to put there.
        layout.ColumnDefinitions[AlbumColumn].Width = albumBeside && Model.Variant != RowVariant.Album ? new GridLength(2, GridUnitType.Star) : new GridLength(0);
        album.IsVisible = named && Model.Album.Length > 0 && !Model.FromNetwork;
        album.Text = album.IsVisible ? Model.Album : "";
        subtitle.Text = album.IsVisible ? (Model with { Album = "" }).Subtitle : Model.Subtitle;
        subtitle.IsVisible = subtitle.Text.Length > 0;
    }

    // Every row on the screen hears of a new track; only the one that stops and the one that starts change.
    private void FollowPlayer()
    {
        var next = player is null ? playing : trackId is { } id ? player.StateOf(id) : (TrackState?)null;
        if (next == playing) return;
        playing = next;
        ShowState();
    }

    // The sign stands in the place of the number, or lies over the cover on a shade that keeps it readable.
    private void ShowState()
    {
        var overCover = artwork.IsVisible;
        bool active = State != TrackState.Idle;
        number.IsVisible = !overCover;
        // The pointer over a row that does not play: a press will start it.
        var offers = hovered && !active && Model.UnavailableReason is null && ShowActions;
        sign.IsVisible = active || offers;
        equalizer.IsVisible = active;
        if (hoverSign is not null)
        {
            hoverSign.IsVisible = offers;
            if (offers) hoverSign.Role(TextBlock.ForegroundProperty, overCover ? "OnMedia" : "Text.Primary");
        }
        sign.Width = overCover ? artwork.Width : double.NaN;
        sign.Height = overCover ? artwork.Height : double.NaN;
        sign.Background = overCover ? CoverShade : null;
        equalizer.OverCover = overCover;
        equalizer.State = State;
        if (activeTitle != active)
        {
            titleBrush?.Dispose();
            titleBrush = title.Bind(TextBlock.ForegroundProperty, title.GetResourceObservable(active ? "Accent" : "Text.Primary"));
            activeTitle = active;
        }
        Dim();
        UpdatePlayName();
    }

    private readonly PmIcon? hoverSign;

    private void Hover(bool over)
    {
        hovered = over;
        ShowState();
    }

    private void Dim()
    {
        var pale = Model.UnavailableReason != null || Model.Disliked != null && State == TrackState.Idle;
        Opacity = pale && !brightAction ? .5 : 1;
        foreach (var visual in new Control[] { title, subtitle, album, badges, timing, number, sign, artwork })
            visual.Opacity = pale && brightAction ? .5 : 1;
        // Under the sign the number keeps its place, so the title does not move when the track starts.
        if (State != TrackState.Idle || hoverSign is { IsVisible: true }) number.Opacity = 0;
    }

    private static readonly IBrush CoverShade = new SolidColorBrush(Color.FromArgb(140, 0, 0, 0)).ToImmutable();

    private void UpdatePlayName()
    {
        var speech = (playing is null ? Model : Model with { State = State }).Speech;
        AutomationProperties.SetName(play, collectionMark?.IsMarked == true ? $"{speech}, {CollectionMark.AccessibleName}" : speech);
    }

    private void Press(object? sender, PointerPressedEventArgs args)
    {
        var buttons = args.GetCurrentPoint(this).Properties;
        if (buttons.IsRightButtonPressed && MenuRequested is { } menu)
        {
            // The right button of a mouse opens the menu at once, also where a long press selects.
            args.Handled = true;
            menu();
            return;
        }
        if (!buttons.IsLeftButtonPressed) return;
        var onButton = args.Source is Visual source && source != play && !play.IsVisualAncestorOf(source);
        if (!Touch.Is(args))
        {
            // A mouse selects with Ctrl, as in any list of files.
            if (!onButton && args.KeyModifiers.HasFlag(KeyModifiers.Control) && HoldRequested is { } select)
            {
                args.Handled = true;
                select();
                return;
            }

            if (!onButton) Touched?.Invoke();
            suppressClick = false;
            return;
        }
        if (!onButton) Touched?.Invoke();
        ResetPosition();
        origin = args.GetPosition(this);
        tracking = true; suppressClick = false;
        pressedAt = Stopwatch.GetTimestamp();
        lastX = origin.X; lastMove = TimeSpan.Zero; velocity = 0;
        if (!onButton && (HoldRequested is not null || MenuRequested is not null))
        {
            var holdTime = Ui.Service<HostAppearance>()?.LongPressTimeout() ?? TimeSpan.FromMilliseconds(400);
            hold = new(holdTime);
            hold.Start(origin.X, origin.Y, Elapsed);
            if (holdTimer == null)
            {
                holdTimer = new DispatcherTimer();
                holdTimer.Tick += OnHold;
            }
            holdTimer.Interval = holdTime;
            holdTimer.Start();
        }
        // The areas of the system are those of the window, the swipe is measured in the row.
        var inWindow = args.GetPosition(TopLevel.GetTopLevel(this));
        if ((CanSwipeRight || leftAction is not null) && Exclusion?.Contains(inWindow.X, inWindow.Y) != true)
            swipe.Start(origin.X, origin.Y, Bounds.Width, null, CanSwipeRight, leftAction is not null);
    }

    private void OnHold(object? sender, EventArgs args)
    {
        if (hold?.Poll(Elapsed) == true)
        {
            holdTimer!.Stop();
            suppressClick = true;
            Haptics?.Perform(Haptic.LongPress);
            (HoldRequested ?? MenuRequested)?.Invoke();
        }
        else if (hold?.Pending == true) holdTimer!.Interval = TimeSpan.FromMilliseconds(1);
        else holdTimer!.Stop();
    }

    private void Move(object? sender, PointerEventArgs args)
    {
        if (!tracking) return;
        var point = args.GetPosition(this);
        var now = Elapsed;
        if (point.X != lastX && now > lastMove)
        {
            velocity = Math.Clamp((point.X - lastX) / (now - lastMove).TotalSeconds, -4000, 4000);
            lastMove = now;
            lastX = point.X;
        }
        hold?.Move(point.X, point.Y);
        var engaged = swipe.Horizontal;
        if (swipe.Move(point.X, point.Y)) Haptics?.Perform(Haptic.Confirm);
        if (swipe.Horizontal)
        {
            // From here the finger belongs to the row: it may go up or down as it likes, the list does not scroll and no button is pressed.
            if (!engaged)
            {
                fling.Start(args.Timestamp, 0);
                args.Pointer.Capture(this);
            }

            fling.Add(args.Timestamp, Math.Abs(swipe.Offset));
            args.PreventGestureRecognition();
            args.Handled = true;
        }

        if (hold is { Pending: false } || swipe.Horizontal) { holdTimer?.Stop(); suppressClick = true; }
        if (swipe.Horizontal && !stripe.IsVisible) ShowCue(swipe.Offset < 0);
        SetOffset(swipe.Offset);
        stripe.IsVisible = swipe.Horizontal;
    }

    private void Release(object? sender, PointerReleasedEventArgs args)
    {
        if (!tracking) return;
        Move(sender, args);
        var left = swipe.Offset < 0;
        var confirmed = swipe.BeyondThreshold;
        var done = swipe.Release(fling.IsFling);
        Cancel();
        if (args.Pointer.Captured == this) args.Pointer.Capture(null);
        if (done && !confirmed) Haptics?.Perform(Haptic.Confirm);
        if (done && left) leftAction?.Run();
        else if (done && CanSwipeRight) QueueAtEndRequested?.Invoke();
    }

    private void LoseCapture(PointerCaptureLostEventArgs args)
    {
        if (args.Pointer.Captured == this) return;
        Cancel();
        // No click of this touch can follow any more.
        suppressClick = false;
    }

    private void Cancel()
    {
        if (!tracking) return;
        tracking = false;
        hold?.Cancel(); hold = null; holdTimer?.Stop(); swipe.Cancel();
        if (translate.X != 0 && Ui.Animations)
        {
            spring = new(translate.X, Elapsed - lastMove < TimeSpan.FromMilliseconds(80) ? velocity : 0);
            if (springTimer == null)
            {
                springTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
                springTimer.Tick += (_, _) =>
                {
                    spring = spring.Step(0, .016);
                    SetOffset(spring.Position);
                    if (Math.Abs(spring.Position) < .1 && Math.Abs(spring.Velocity) < 1) ResetPosition();
                };
            }
            springTimer.Start();
        }
        else ResetPosition();
    }

    private void SetOffset(double value)
    {
        translate.X = toLeft ? Math.Min(0, value) : Math.Max(0, value);
        stripe.Width = Math.Abs(translate.X);
    }

    /// <summary>
    /// Lets go of the finger and of the playback: the list puts the row aside until it shows another track.
    /// </summary>
    internal void Park()
    {
        Cancel();
        ResetPosition();
        trackId = null;
        hovered = false;
        if (State != TrackState.Idle) FollowPlayer();
    }

    private void ResetPosition() { springTimer?.Stop(); SetOffset(0); stripe.IsVisible = false; }
}
