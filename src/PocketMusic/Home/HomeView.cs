using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using PocketMusic.Core.Library;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Recommendations.Recaps;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Recommendations;
using PocketMusic.Shell;
using PocketMusic.Resources;
using PocketMusic.Texts;

namespace PocketMusic.Home;

/// <summary>
/// The fixed shelves of «Главная» with «Итоги» after the editions, its scrolling header and the first-run actions.
/// </summary>
public sealed partial class HomeView : Grid
{
    private readonly HomeViewModel _model;
    private readonly ScrollViewer _scroll = new() { Name = "HomeScroll" };
    private readonly StackPanel _sections = new() { Name = "HomeSections", Spacing = 24 };
    private readonly RootHeader _header;
    private readonly TranslateTransform _headerShift = new();
    private readonly StackPanel _continue = new() { Name = "ContinueSection", Spacing = 12, Margin = new Thickness(16, 0) };
    private readonly UniformGrid _continueTiles = new() { Name = "ContinueTiles", Columns = 2 };
    private readonly Shelf _recent = new(ShellTexts.RecentlyAdded, []) { Name = "RecentShelf" };
    private readonly MediaCard _favorites = new(Strings.LibFavorites) { Name = "FavoritesCard" };
    private readonly Skeleton _favoritesSkeleton = new() { Height = 64, Margin = new Thickness(16, 0), IsHitTestVisible = false };
    private readonly Shelf _recaps = new(RecapTexts.Shelf, []) { Name = "RecapShelf" };
    private readonly SettingsRow _transfer;
    private readonly Control _empty;
    private readonly Button _settings, _more;
    private readonly MoodChips? _moods;
    private readonly PointerInteraction _recentInteraction;
    private readonly RecentAlbumOrder _recentOrder = new();
    private IReadOnlyList<RecentAlbum> _shownRecent = [];
    private bool _recentLarge;
    private readonly Dictionary<(RecentAlbum Album, bool New, bool Large), Covered<AlbumCard>> _recentCards = [];
    private IReadOnlyList<ContinueItem> _shownContinue = [];
    private List<ResumeTile> _resumeTiles = [];
    private string? _favoritesText;
    private IReadOnlyList<RecapSummary> _shownRecaps = [];
    private bool? _recentPending, _continuePending;
    private bool _recentFailed;
    private bool _refreshRecentAfterRelease;

    // A finger never moves in one direction only: the header turns after a clear movement, not at every tremble.
    private const double HideAfter = 8;
    private const double ShowAfter = 24;

    // The furthest place of the page since the header turned: the lowest offset while it is shown, the highest while it is hidden.
    private double _turn;
    private bool _headerHidden;
    private bool _refreshWhenVisible;

    /// <summary>
    /// Creates the view.
    /// </summary>
    /// <param name="model">
    /// The root of «Главная».
    /// </param>
    public HomeView(HomeViewModel model)
    {
        _model = model;
        Name = "Home";
        DataContext = model;

        _settings = Ui.IconButton(Icons.Settings, ShellTexts.Settings, model.OpenSettings);
        _settings.Name = "SettingsButton";
        var stats = Ui.IconButton(Icons.BarChart, Stats.StatsText.Title, model.OpenStatistics);
        stats.Name = "StatisticsButton";
        _more = Ui.IconButton(Icons.MoreVert, ShellTexts.More, ShowMenu);
        _more.Name = "HomeMenuButton";
        _more.IsVisible = model.Recommendations is not null;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Children = { stats, _settings, _more } };
        _header = new RootHeader(ShellTexts.Home, "RootHeader", buttons) { Name = "HomeHeader" };
        _header.Title.TextWrapping = TextWrapping.Wrap;
        _header.Title.TextTrimming = TextTrimming.None;
        _header.Title.MaxLines = 0;
        _header.RenderTransform = _headerShift;
        _header.VerticalAlignment = VerticalAlignment.Top;
        _header.ZIndex = 1;
        // The shelves scroll under the header: it hides them with its own piece of the backdrop.
        _header.Role(Panel.BackgroundProperty, "Bg.Base");
        _header.ClipToBounds = true;
        _header.Children.Insert(0, new AmbientBackground(Ui.Ambient, this));

        var continueTitle = Ui.Text(ShellTexts.Continue, "Title2");
        AutomationProperties.SetHeadingLevel(continueTitle, 2);
        _continue.Children.Add(continueTitle);
        _continue.Children.Add(_continueTiles);
        _continueTiles.Margin = new Thickness(0, 0, -8, 0);
        this.GetResourceObservable("Font.Scale").Subscribe(new ScaleObserver(this));
        _recent.AllRequested += model.OpenRecentlyAdded;
        _recaps.AllRequested += model.OpenRecaps;
        _recentInteraction = new(_recent);
        _recentInteraction.Ended += () =>
        {
            if (!_refreshRecentAfterRelease) return;
            _refreshRecentAfterRelease = false;
            UpdateRecent(model.Snapshot);
        };

        _favorites.HorizontalAlignment = HorizontalAlignment.Stretch;
        _favorites.HorizontalContentAlignment = HorizontalAlignment.Left;
        _favorites.Margin = new Thickness(16, 0);
        _favorites.MinHeight = 64;
        _favorites.Click += (_, _) => model.OpenFavorites();

        // A phone looks for music in its shared storage; elsewhere the folder is chosen by the owner, and files can be added to it.
        var searches = HostFeatures.Current.IsPhone;
        var emptyState = new EmptyState(Icons.LibraryMusic, ShellTexts.HomeEmptyTitle, ShellTexts.HomeEmptyText,
            searches ? ImportTexts.FindMusic : ImportTexts.AddFiles, searches ? model.ImportEntry?.FindMusicCommand : model.ImportEntry?.AddFilesCommand);
        emptyState.Name = "HomeEmpty";
        if (searches && model.ImportEntry is { } entry)
            emptyState.AddAction(ImportTexts.AddFiles, entry.AddFilesCommand).Name = "HomeAddFiles";
        if (model.CanOpenHistoryImport)
            emptyState.AddAction(HistoryImportTexts.HomeButton, new CommunityToolkit.Mvvm.Input.RelayCommand(model.OpenHistoryImport))
                .Name = "HomeImportHistory";

        emptyState.Margin = new Thickness(24, 48);
        _empty = emptyState;
        var interrupted = Ui.Row(HistoryImportTexts.Interrupted, model.OpenHistoryImport);
        interrupted.Name = "HomeImportInterrupted";
        interrupted.IsVisible = false;

        _transfer = new SettingsRow(AccountTransferTexts.Interrupted, null, model.OpenAccountTransfer)
        { IsVisible = model.TransferInterrupted, Name = "HomeTransferInterrupted", Margin = new Thickness(16, 0) };
        _sections.Children.AddRange([interrupted, _transfer]);
        if (model.Updates is { } updates) _sections.Children.Add(new UpdateCard(updates));
        if (model.Setup is { } setup) _sections.Children.Add(new Settings.QuickSetupCard(setup));
        if (model.Moods is { } moods) _moods = new MoodChips(moods);
        AddSlots();
        _sections.Children.Add(_empty);
        _scroll.Content = _sections;
        _scroll.ScrollChanged += (_, e) => OnScrolled(e);
        Children.Add(_scroll);
        Children.Add(_header);
        _header.SizeChanged += (_, _) =>
        {
            _sections.Margin = new Thickness(0, _header.Bounds.Height + 16, 0, 24);
            if (_headerHidden) _headerShift.Y = -_header.Bounds.Height;
        };

        ViewLifetime.Observe(this, model, property =>
        {
            // The first state is shown at once; a later one waits until the page stands still, and is then read whole.
            if (property is null) OnModelChanged(null);
            else if (_updates.Add(property)) Ui.AtRest(_updates, ApplyUpdates);
        });
        ViewLifetime.While(this, () => model.ScrollToTopRequested += ScrollToTop, () => model.ScrollToTopRequested -= ScrollToTop);
        IDisposable? watch = null;
        ViewLifetime.While(this, () => watch = model.Source.WatchClock(), () => watch?.Dispose());
        ViewLifetime.While(this, model.StartSurfaces, model.StopSurfaces);
        AttachedToVisualTree += async (_, _) =>
        {
            var refresh = model.RefreshAsync();
            if (!model.IsLoaded)
            {
                await Task.WhenAny(refresh, Task.Delay(TimeSpan.FromMilliseconds(150), model.Clock));
                _startupDelayElapsed = true;
                OnModelChanged(null);
            }
        };
    }

    /// <summary>
    /// Gets the scroller of the root.
    /// </summary>
    public ScrollViewer Scroller => _scroll;

    /// <summary>
    /// Scrolls to the start and brings the header back.
    /// </summary>
    public void ScrollToTop()
    {
        _scroll.Offset = default;
        _turn = 0;
        _headerHidden = false;
        _headerShift.Y = 0;
        _header.IsHitTestVisible = true;
    }

    // The slider applies while it moves; the switch closes the sheet like every item of a menu.
    private void ShowMenu()
    {
        if (_model.Recommendations is not { } recommendations || this.FindAncestorOfType<SheetHost>() is not { } sheets)
        {
            return;
        }

        var heading = Ui.Text(RecommendationTexts.NoveltyTitle, "Title2", 2);
        AutomationProperties.SetHeadingLevel(heading, 1);
        var slider = new NoveltySlider(recommendations.Settings, recommendations.Run);
        var sheet = new BottomSheet(heading, new StackPanel
        {
            Spacing = 12,
            Children = { slider, ActionMenu.Rows([[recommendations.SessionItem()]], sheets, recommendations.Messages) },
        });
        slider.StandIn(sheet);
        sheets.Show(sheet, _more);
    }

    private void OnScrolled(ScrollChangedEventArgs e)
    {
        var offset = _scroll.Offset.Y;
        var hidden = _headerHidden;
        // Sections that grew or left moved the page, not the finger.
        if (e.ExtentDelta.Y != 0 || e.ViewportDelta.Y != 0) _turn += e.OffsetDelta.Y;
        _turn = hidden ? Math.Max(_turn, offset) : Math.Min(_turn, offset);
        if (offset <= 0 || hidden && offset <= _turn - ShowAfter) hidden = false;
        else if (!hidden && offset >= _turn + HideAfter) hidden = true;
        if (hidden == _headerHidden) return;

        _headerHidden = hidden;
        _turn = offset;
        var before = _headerShift.Y;
        _headerShift.Y = hidden ? -_header.Bounds.Height : 0;
        if (Ui.Animations) DesignSystem.Motion.Motion.SlideY(_header, DesignSystem.Motion.Motion.Short, before - _headerShift.Y, 0);

        // A header that has left must not be reachable by TalkBack or touch.
        _header.IsHitTestVisible = !hidden;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_refreshWhenVisible && IsEffectivelyVisible) OnModelChanged(null);
        _tileColumns = !WideLayout.IsPage(availableSize.Width) ? 2 : availableSize.Width >= 1100 ? 4 : 3;
        _continueTiles.Columns = _large ? 1 : _tileColumns;
        return base.MeasureOverride(availableSize);
    }

    // How many tiles of «Продолжить» stand in a row; a large font has one.
    private int _tileColumns = 2;

    private readonly HashSet<string> _updates = [];

    private void ApplyUpdates()
    {
        if (_updates.Count == 0) return;
        var property = _updates.Count == 1 ? _updates.First() : null;
        _updates.Clear();
        OnModelChanged(property);
    }

    private void OnModelChanged(string? property)
    {
        // Tabs stay attached. Coalesce playback history updates while another tab is showing.
        if (!IsEffectivelyVisible)
        {
            _refreshWhenVisible = true;
            InvalidateMeasure();
            return;
        }
        _refreshWhenVisible = false;
        _settings.IsVisible = _model.CanOpenSettings;
        if (_sections.Children[0] is Button homeInterrupted)
        {
            homeInterrupted.IsVisible = _model.ImportInterrupted;
        }
        _transfer.IsVisible = _model.TransferInterrupted;
        var snapshot = _model.Snapshot;
        _empty.IsVisible = _model.IsEmpty;
        if (_moods is not null) _moods.IsAllowed = !_model.IsEmpty;
        if (property is null or nameof(HomeViewModel.Slots) or nameof(HomeViewModel.Snapshot) or nameof(HomeViewModel.IsEmpty))
            foreach (var section in _places.Keys) RefreshPlace(section);
        var resume = _model.Slot(HomeSection.Continue).State;
        var favorites = _model.Slot(HomeSection.Favorites).State;
        _continueTiles.Opacity = resume == SlotState.Loading && !_startupDelayElapsed ? 0 : 1;
        _recent.Opacity = _model.Slot(HomeSection.Recent).State == SlotState.Loading && !_startupDelayElapsed ? 0 : 1;
        _favoritesSkeleton.IsVisible = favorites == SlotState.Loading && _model.FavoritesSkeleton;
        _favoritesSkeleton.Opacity = _startupDelayElapsed ? 1 : 0;
        _continue.IsVisible = resume == SlotState.Data || (resume == SlotState.Loading && _model.ContinueSkeletons > 0);
        _favorites.IsVisible = favorites == SlotState.Data;
        if (property is null or nameof(HomeViewModel.Snapshot))
        {
            if (_continuePending != snapshot.ContinuePending || !_shownContinue.SequenceEqual(snapshot.Continue))
            {
                _continuePending = snapshot.ContinuePending;
                _shownContinue = snapshot.Continue;
                if (snapshot.ContinuePending)
                {
                    UpdateContinue([]);
                    _continueTiles.Children.Clear();
                    for (int i = 0; i < _model.ContinueSkeletons; i++)
                        _continueTiles.Children.Add(new Skeleton { Height = 56, Margin = new Thickness(0, 0, 8, 8), IsHitTestVisible = false });
                }
                else
                {
                    UpdateContinue(snapshot.Continue);
                }
            }

            UpdateRecent(snapshot);
            UpdateRecaps(snapshot);
            var text = _model.FavoritesText;
            if (_favoritesText != text)
            {
                _favoritesText = text;
                var label = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 12, Margin = new Thickness(12, 0) };
                label.Place(new PmIcon { Text = Icons.Favorite, IsFilled = true }, 0);
                label.Place(Ui.Paragraph(text, "Headline"), 1);
                _favorites.Content = label;
                AutomationProperties.SetName(_favorites, text);
            }
        }
        if (_recentFailed != (_model.Slot(HomeSection.Recent).State == SlotState.Error)) UpdateRecent(snapshot);
        if (!_recentInteraction.IsActive)
            _recent.IsVisible = ShowRecent();
        PrepareShelves();
    }

    private void UpdateRecent(HomeSnapshot snapshot)
    {
        if (!_recentNear)
        {
            _recent.MinHeight = 60 + (snapshot.Recent.Count == 1 ? 144 : 196);
            return;
        }
        if (_recentInteraction.IsActive)
        {
            _refreshRecentAfterRelease = true;
            return;
        }
        var failed = _model.Slot(HomeSection.Recent).State == SlotState.Error;
        if (_recentLarge != _large || _recentFailed != failed || _recentPending != snapshot.RecentPending || !snapshot.Recent.SequenceEqual(_shownRecent))
        {
            _recentLarge = _large;
            _recentFailed = failed;
            _recentPending = snapshot.RecentPending;
            _shownRecent = snapshot.Recent;
            if (failed)
                _recent.SetItems([new ShelfHint(Strings.Stats_ReadFailed, Strings.Retry, () => _ = _model.RefreshAsync())]);
            else if (snapshot.RecentPending)
                _recent.SetItems(Enumerable.Range(0, _model.RecentSkeletons).Select(_ => new Skeleton
                {
                    Width = _model.RecentSkeletons == 1 ? double.NaN : 144,
                    Height = _model.RecentSkeletons == 1 ? 144 : 196,
                    CornerRadius = new(10), IsHitTestVisible = false,
                }));
            else
                UpdateRecentCards(snapshot.Recent);
        }
        _recent.SetActionEnabled(!snapshot.RecentPending);
        _recent.IsVisible = ShowRecent();
    }

    private void UpdateRecaps(HomeSnapshot snapshot)
    {
        if (!snapshot.Recaps.SequenceEqual(_shownRecaps))
        {
            _shownRecaps = snapshot.Recaps;
            _recaps.SetItems(_shownRecaps.Select(recap =>
            {
                var tile = new RecapTile(recap, recap.Title, _shownRecaps.Count == 1);
                tile.Click += (_, _) => _model.OpenRecap(recap);
                return tile;
            }).ToList());
        }

        _recaps.IsVisible = _model.HasRecaps;
    }

    private bool ShowRecent() => _model.Slot(HomeSection.Recent).State switch
    {
        SlotState.Loading => _model.RecentSkeletons > 0,
        SlotState.Data or SlotState.Error => true,
        _ => false,
    };

    // An album gets a later date with every track downloaded into it: its card stays, only the order may change.
    private void UpdateRecentCards(IReadOnlyList<RecentAlbum> albums)
    {
        var now = (Ui.Service<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        SetCards(_recent, _recentCards, _recentOrder.Arrange(albums, album => album.Id), RecentCard,
            album => (album with { AddedAt = 0 }, TrackBadges.IsNew(DateTimeOffset.FromUnixTimeMilliseconds(album.AddedAt), now), _large));
    }

    /// <summary>
    /// Shows cards with covers on a shelf: a card stays while its key is there, the cover of a card that left is released.
    /// </summary>
    private static void SetCards<TItem, TKey, TCard>(Shelf shelf, Dictionary<TKey, Covered<TCard>> shown, IEnumerable<TItem> items,
        Func<TItem, Covered<TCard>> make, Func<TItem, TKey> keyOf) where TKey : notnull where TCard : Control
    {
        var next = items.Select(item => keyOf(item) is var key && shown.Remove(key, out var card) ? (Key: key, Card: card) : (Key: key, Card: make(item))).ToList();
        shelf.SetItems(next.Select(item => item.Card.Card));
        foreach (var left in shown.Values) left.Cover.Dispose();
        shown.Clear();
        foreach (var (key, card) in next) shown[key] = card;
    }

    private Covered<AlbumCard> RecentCard(RecentAlbum album)
    {
        var clock = Ui.Service<TimeProvider>() ?? TimeProvider.System;
        var card = new AlbumCard(album.Title, album.AlbumArtist, DateTimeOffset.FromUnixTimeMilliseconds(album.AddedAt), clock);
        if (_large) card.WrapLabels();
        card.KeepPicture();
        AutomationProperties.SetName(card, Loc.Format(Strings.Home_AlbumCard, album.Title, album.AlbumArtist) +
            (TrackBadges.IsNew(DateTimeOffset.FromUnixTimeMilliseconds(album.AddedAt), clock.GetUtcNow()) ? ", " + Strings.Home_New : ""));
        card.Cover.Fallback = ArtworkPlaceholders.ForRelease(album.Id);
        card.Click += (_, _) => _model.OpenAlbum(album);
        if (_model.HasAlbumMenu) card.MenuRequested += () => _model.ShowAlbumMenu(album);
        return Cover(card, card.Cover, album.ArtworkId);
    }

    private Covered<TCard> Cover<TCard>(TCard card, Artwork target, long? artwork) where TCard : Control
    {
        var cover = new OwnedCover(target, ReadCoverAsync);
        cover.Show(artwork);
        return new(card, cover);
    }

    // A tile stays while its object is on the shelf: a new one would show the placeholder until its cover is decoded again.
    private void UpdateContinue(IReadOnlyList<ContinueItem> items)
    {
        var tiles = items.Select(item =>
        {
            var tile = _resumeTiles.Find(shown => shown.Target == item.Target && shown.Title == item.Title && shown.Large == _large)
                ?? NewTile(item);
            UpdateCover(tile, item);
            return tile;
        }).ToList();
        var left = _resumeTiles.Except(tiles).ToList();
        _resumeTiles = tiles;
        _continueTiles.SetChildren(tiles.Select(tile => tile.View).ToList());
        foreach (var tile in left) tile.Cover.Dispose();
    }

    private ResumeTile NewTile(ContinueItem item)
    {
        var view = Tile(item);
        return new(item.Target, item.Title, _large, view, new(view.Cover, ReadCoverAsync));
    }

    private static void UpdateCover(ResumeTile tile, ContinueItem item)
    {
        tile.View.Cover.Fallback = item.ObjectType switch
        {
            ResumeObjectType.Album => ArtworkPlaceholders.ForRelease(item.ObjectId),
            ResumeObjectType.Playlist => PlaceholderArt.Playlist,
            _ => ArtworkPlaceholders.ForTrack(item.TrackId, null),
        };

        tile.Cover.Show(item.ArtworkId);
    }

    private ContinueTile Tile(ContinueItem item)
    {
        var tile = new ContinueTile(item.Title, _large) { Name = "ContinueTile" + item.ObjectId };
        tile.Margin = new Thickness(0, 0, 8, 8);
        var type = item.ObjectType switch
        {
            ResumeObjectType.Edition => Strings.Home_TypeEdition,
            ResumeObjectType.Album => Strings.Home_TypeAlbum,
            ResumeObjectType.Playlist => Strings.Home_TypePlaylist,
            ResumeObjectType.Queue => Strings.Home_TypeQueue,
            _ => Strings.Home_TypeRadio,
        };
        AutomationProperties.SetName(tile, type == item.Title ? Loc.Format(Strings.Home_ContinueType, type)
            : Loc.Format(_model.PageOf(item) is null ? Strings.Home_ContinueItem : Strings.Home_OpenItem, type, item.Title));

        // Every tile fills its cell: the two of a row are equally wide.
        tile.HorizontalAlignment = HorizontalAlignment.Stretch;
        // Both need the object alone: the saved position is read when it resumes.
        tile.Click += (_, _) => _ = _model.OpenContinueAsync(item);
        return tile;
    }

    private Task<Bitmap?> ReadCoverAsync(long artworkId) => OwnedCover.ReadAsync(() => _model.Source.GetThumbnailAsync(artworkId));

    private sealed record Covered<TCard>(TCard Card, OwnedCover Cover);

    private sealed record ResumeTile(ContinueObjectRef Target, string Title, bool Large, ContinueTile View, OwnedCover Cover);

    private sealed class ScaleObserver(HomeView view) : IObserver<object?>
    {
        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void OnNext(object? value)
        {
            var scale = value is double d ? d : 1;
            var large = scale >= 1.5;
            if (view._large == large) return;
            view._large = large;
            view._continueTiles.Columns = large ? 1 : view._tileColumns;
            if (view._resumeTiles.Count > 0) view.UpdateContinue(view._shownContinue);
            if (view._recentNear) view.UpdateRecent(view._model.Snapshot);
            foreach (var (section, place) in view._places)
            {
                if (section == HomeSection.Radio || place.Shown?.State != SlotState.Data) continue;
                place.Shown = null;
                view.RefreshPlace(section);
            }
        }
    }
}
