using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.SoundCloud;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Shell;

namespace PocketMusic.Search;

/// <summary>
/// The page of a SoundCloud account found in the network.
/// </summary>
/// <param name="AccountId">
/// The ID of the account.
/// </param>
/// <param name="Name">
/// The name the result showed.
/// </param>
/// <param name="Picture">
/// The picture the result showed.
/// </param>
public sealed record SoundCloudAccountRef(string AccountId, string Name, string? Picture = null) : NavRef
{
    internal PlaceholderArt? ArtistPlaceholder { get; init; }
}

/// <summary>
/// What the page of a SoundCloud account shows.
/// </summary>
public enum SoundCloudAccountState
{
    /// <summary>
    /// The catalog is being read.
    /// </summary>
    Loading,

    /// <summary>
    /// The catalog is shown.
    /// </summary>
    Ready,

    /// <summary>
    /// «Аккаунт SoundCloud не найден · Он удалён или закрыт».
    /// </summary>
    NotFound,

    /// <summary>
    /// SoundCloud did not answer, or it is switched off.
    /// </summary>
    Failed,
}

/// <summary>
/// A release or a playlist of the account, with its mark «есть».
/// </summary>
/// <param name="Raw">
/// The release as a result.
/// </param>
/// <param name="Owned">
/// The mark.
/// </param>
public sealed record SoundCloudReleaseItem(RawResult Raw, OwnedMark Owned);

/// <summary>
/// The page of a SoundCloud account: its albums and playlists as cards and its tracks as a list with the marks «есть»; the next pages of
/// the tracks are read when the list is scrolled to its end, and the rows already shown never move.
/// </summary>
public sealed partial class SoundCloudAccountViewModel : ObservableObject
{
    private readonly SoundCloudCatalog _catalog;
    private readonly CollectionMatcher? _collection;
    private readonly AlbumTotals? _totals;
    private readonly ILogger<SoundCloudAccountViewModel> _logger;
    private readonly HashSet<string> _shown = new(StringComparer.Ordinal);
    private SoundCloudPage<SoundCloudTrack>? _page;
    private Task? _loading;
    private CancellationToken _loadingToken;
    private Task? _opening;
    private CancellationToken _openingToken;
    private int _generation;

    /// <summary>
    /// Creates the page model.
    /// </summary>
    /// <param name="target">
    /// The account.
    /// </param>
    /// <param name="catalog">
    /// The catalog of SoundCloud.
    /// </param>
    /// <param name="collection">
    /// The marks «есть», or <see langword="null"/>.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="totals">
    /// The tracklists of the releases the app read, for the marks of the release cards, or <see langword="null"/>.
    /// </param>
    public SoundCloudAccountViewModel(SoundCloudAccountRef target, SoundCloudCatalog catalog, CollectionMatcher? collection,
        ILogger<SoundCloudAccountViewModel> logger, AlbumTotals? totals = null)
    {
        Target = target;
        _catalog = catalog;
        _collection = collection;
        _totals = totals;
        _logger = logger;
        Name = target.Name;
    }

    /// <summary>
    /// The account the page is for.
    /// </summary>
    public SoundCloudAccountRef Target { get; }

    /// <summary>
    /// The label of the visit of the page: its requests and its pictures are one row of «Что приложение отправляло».
    /// </summary>
    public OutboundIntent Intent { get; } = OutboundIntent.ArtistDiscography;

    /// <summary>
    /// The state of the page.
    /// </summary>
    [ObservableProperty]
    public partial SoundCloudAccountState State { get; private set; } = SoundCloudAccountState.Loading;

    /// <summary>
    /// The name of the account.
    /// </summary>
    [ObservableProperty]
    public partial string Name { get; private set; }

    /// <summary>
    /// The picture of the account.
    /// </summary>
    [ObservableProperty]
    public partial string? Picture { get; private set; }

    /// <summary>
    /// Whether more tracks may be read.
    /// </summary>
    [ObservableProperty]
    public partial bool HasMore { get; private set; }

    /// <summary>
    /// The releases (albums, EPs, singles).
    /// </summary>
    public ObservableCollection<SoundCloudReleaseItem> Albums { get; } = [];

    /// <summary>
    /// The playlists.
    /// </summary>
    public ObservableCollection<SoundCloudReleaseItem> Playlists { get; } = [];

    /// <summary>
    /// The tracks: a page that comes is added at the end.
    /// </summary>
    public ObservableCollection<TrackCard> Tracks { get; } = [];

    /// <summary>
    /// Reads the account and the first page. A reading that was cancelled (the page went away before it ended) is started again; a
    /// reading that runs is shared.
    /// </summary>
    /// <param name="token">
    /// Cancels the reading: the page went away.
    /// </param>
    /// <returns>
    /// A task that completes when the page shows the catalog, «не найден» or the failure, or when the reading was cancelled.
    /// </returns>
    public Task LoadAsync(CancellationToken token = default)
    {
        if (_opening is { IsCompleted: false } running && !_openingToken.IsCancellationRequested)
            return running;
        _openingToken = token;
        return _opening = OpenAsync(++_generation, token);
    }

    private async Task OpenAsync(int generation, CancellationToken token)
    {
        State = SoundCloudAccountState.Loading;
        try
        {
            var catalog = await _catalog.OpenAsync(Target.AccountId, token, Intent).ConfigureAwait(true);
            var releases = await WholeAsync([.. catalog.Albums, .. catalog.Playlists], token).ConfigureAwait(true);
            var albums = new List<SoundCloudReleaseItem>();
            foreach (var album in releases.Take(catalog.Albums.Count))
                albums.Add(await ReleaseAsync(album, token).ConfigureAwait(true));
            var playlists = new List<SoundCloudReleaseItem>();
            foreach (var playlist in releases.Skip(catalog.Albums.Count))
                playlists.Add(await ReleaseAsync(playlist, token).ConfigureAwait(true));
            var cards = await CardsAsync(catalog.Tracks, [], token).ConfigureAwait(true);
            // Everything is ready: only now the page changes, and only for the reading that is still the page's.
            token.ThrowIfCancellationRequested();
            if (generation != _generation)
                return;
            Name = catalog.Account.Username;
            Picture = SoundCloudResults.Picture(catalog.Account.AvatarUrl) ?? Target.Picture;
            Albums.Clear();
            Playlists.Clear();
            Tracks.Clear();
            _shown.Clear();
            foreach (var album in albums)
                Albums.Add(album);
            foreach (var playlist in playlists)
                Playlists.Add(playlist);
            Commit(catalog.Tracks, cards);
            State = SoundCloudAccountState.Ready;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The page went away: it reads the account again when it is shown again.
        }
        catch (SoundCloudException ex) when (ex.Error == SoundCloudError.NotFound)
        {
            if (generation == _generation)
                State = SoundCloudAccountState.NotFound;
        }
        catch (Exception ex) when (ex is SoundCloudException or SoundCloudFormatException)
        {
            _logger.LogInformation("SRC-SC-ACCOUNT The SoundCloud account could not be opened ({Error}).", ex.GetType().Name);
            if (generation == _generation)
                State = SoundCloudAccountState.Failed;
        }
    }

    /// <summary>
    /// Reads the next page of the tracks, once at a time.
    /// </summary>
    /// <param name="token">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// A task that completes when the page is added, or when the reading was cancelled (the same page is read at the next scroll).
    /// </returns>
    public Task LoadMoreAsync(CancellationToken token = default)
    {
        if (_loading is { IsCompleted: false } running && !_loadingToken.IsCancellationRequested)
            return running;
        if (_page is not { HasMore: true } page || State != SoundCloudAccountState.Ready)
            return Task.CompletedTask;
        _loadingToken = token;
        return _loading = MoreAsync(page, _generation, token);
    }

    private async Task MoreAsync(SoundCloudPage<SoundCloudTrack> page, int generation, CancellationToken token)
    {
        try
        {
            var next = await _catalog.MoreTracksAsync(page, token, Intent).ConfigureAwait(true);
            var seen = new HashSet<string>(_shown, StringComparer.Ordinal);
            var cards = await CardsAsync(next, seen, token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            // Another page may have been added meanwhile, or the account read again: the cursor moves only from the page it came from.
            if (generation != _generation || !ReferenceEquals(_page, page))
                return;
            Commit(next, cards);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Nothing of the page was added: the cursor stays, and the next scroll reads the same page.
        }
        catch (Exception ex) when (ex is SoundCloudException or SoundCloudFormatException)
        {
            // The rows that are there stay; scrolling to the end again tries again.
            _logger.LogInformation("SRC-SC-ACCOUNT The next page of the tracks could not be read ({Error}).", ex.GetType().Name);
        }
    }

    // The cards of a page with their marks; nothing of the page is kept yet.
    private async Task<List<TrackCard>> CardsAsync(SoundCloudPage<SoundCloudTrack> page, HashSet<string> seen, CancellationToken token)
    {
        var cards = new List<TrackCard>();
        foreach (var track in page.Items)
        {
            var copy = ResultNormalizer.Normalize(SoundCloudResults.Track(track));
            if (!seen.Add(copy.Ref))
                continue;
            var owned = _collection is null ? OwnedMark.None : await SafeAsync(() => _collection.TrackAsync(copy, token)).ConfigureAwait(true);
            cards.Add(new TrackCard("sc" + copy.Raw.Id, copy, [], false, owned));
        }

        return cards;
    }

    // The rows, the IDs shown and the cursor change together, once the rows are ready.
    private void Commit(SoundCloudPage<SoundCloudTrack> page, List<TrackCard> cards)
    {
        foreach (var card in cards.Where(c => _shown.Add(c.Primary.Ref)))
            Tracks.Add(card);
        _page = page;
        HasMore = page.HasMore;
    }

    // The tracklists of the releases, for their marks «есть»: the tracks the answers gave only by their IDs are read together, in a few
    // requests whatever the number of releases.
    private async Task<IReadOnlyList<SoundCloudPlaylist>> WholeAsync(IReadOnlyList<SoundCloudPlaylist> releases, CancellationToken token)
    {
        if (_collection is null || !releases.Any(r => r.Tracks.Any(t => t.IsStub)))
            return releases;
        try
        {
            return await _catalog.WholeAsync(releases, token, Intent).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is SoundCloudException or SoundCloudFormatException)
        {
            _logger.LogInformation("SRC-SC-ACCOUNT The tracklists of the releases could not be read ({Error}).", ex.GetType().Name);
            return releases;
        }
    }

    private async Task<SoundCloudReleaseItem> ReleaseAsync(SoundCloudPlaylist release, CancellationToken token)
    {
        var raw = SoundCloudResults.Playlist(release);
        if (_collection is null)
            return new SoundCloudReleaseItem(raw, OwnedMark.None);
        // The mark «есть» compares the collection with the tracklist of the release, kept for the marks of this release wherever it is
        // shown; a release whose tracklist is not whole has no mark.
        if (release.Tracks.Count > 0 && release.Tracks.All(t => !t.IsStub))
            _totals?.Set(raw.Ref, [.. release.Tracks.Select(t => new EditionTrackKey(t.Title, t.DurationMs))]);
        var owned = await SafeAsync(() => _collection.AlbumAsync(raw, token)).ConfigureAwait(true);
        return new SoundCloudReleaseItem(raw, owned);
    }

    private async Task<OwnedMark> SafeAsync(Func<Task<OwnedMark>> mark)
    {
        try
        {
            return await mark().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "SRCH-OWNED The mark of a SoundCloud item could not be computed.");
            return OwnedMark.None;
        }
    }
}

/// <summary>
/// The view of the page of a SoundCloud account: one virtualized list (the account, its shelves of releases, the heading and the rows of
/// the tracks), so that a long account realizes only the rows on the screen, and a cover is decoded only for a row that is shown.
/// </summary>
public sealed class SoundCloudAccountView : Grid
{
    /// <summary>
    /// The texts of the page.
    /// </summary>
    public static string NotFoundTitle => Strings.Search_SoundCloudNotFoundTitle;
    public static string NotFoundText => Strings.Search_SoundCloudNotFoundText;
    public static string BackToSearch => Strings.Search_SoundCloudBackToSearch;
    public static string FailedTitle => Strings.Search_SoundCloudFailedTitle;
    public static string FailedText => Strings.Search_SoundCloudFailedText;
    public static string Albums => Strings.Search_SoundCloudAlbums;
    public static string Playlists => Strings.Search_SoundCloudPlaylists;
    public static string Tracks => Strings.Search_SoundCloudTracks;
    public static string Loading => Strings.Search_SoundCloudLoading;

    private sealed record HeaderRow;

    private sealed record ShelfRow(string Title, string Name, IReadOnlyList<SoundCloudReleaseItem> Items);

    private sealed record HeadingRow(string Text);

    private sealed record NoticeRow(SoundCloudAccountState State);

    private static readonly HeadingRow TracksHeading = new(Tracks);

    private readonly SoundCloudAccountViewModel _model;
    private readonly NetworkSearchActions? _actions;
    private readonly IArtworkSource? _artwork;
    private readonly ShellViewModel? _shell;
    private readonly IServiceProvider _services;
    private readonly AvaloniaList<object> _rows = [];
    private readonly ItemsControl _list;
    private readonly ScrollViewer _scroll;
    private CancellationTokenSource _life = new();

    /// <summary>
    /// Creates the view.
    /// </summary>
    /// <param name="model">
    /// The page model.
    /// </param>
    /// <param name="services">
    /// The services: the actions of the network copies, the pictures, the shell, the playback.
    /// </param>
    public SoundCloudAccountView(SoundCloudAccountViewModel model, IServiceProvider services)
    {
        _model = model;
        _services = services;
        _actions = services.GetService<NetworkSearchActions>();
        _artwork = services.GetService<IArtworkSource>();
        _shell = services.GetService<ShellViewModel>();
        Name = "SoundCloudAccount";
        RowDefinitions = new RowDefinitions("Auto,*");
        this.Place(NetworkPageParts.Header(model.Name, _shell), 0);
        _list = new ItemsControl
        {
            Name = "SoundCloudTracks",
            ItemsSource = _rows,
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            ItemTemplate = new FuncDataTemplate<object>((row, _) => MakeRow(row), supportsRecycling: false),
            Margin = new Thickness(0, 8, 0, 24),
        };
        _scroll = new ScrollViewer { Content = _list, ClipToBounds = true };
        this.Place(_scroll, 0, 1);
        // The next page is read when the end of the list comes into view.
        _scroll.ScrollChanged += (_, _) =>
        {
            if (_model.HasMore && _scroll.Offset.Y + _scroll.Viewport.Height >= _scroll.Extent.Height - 400)
                _ = _model.LoadMoreAsync(_life.Token);
        };
        _model.Tracks.CollectionChanged += (_, e) =>
        {
            if (_model.State != SoundCloudAccountState.Ready)
                return;
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add && e.NewItems is { } added)
            {
                if (!_rows.Contains(TracksHeading))
                    _rows.Add(TracksHeading);
                _rows.AddRange(added.OfType<TrackCard>());
            }
            else
                Build();
        };
        ViewLifetime.Observe(this, model, property =>
        {
            if (property is null or nameof(SoundCloudAccountViewModel.State))
                Build();
        });
        AttachedToVisualTree += (_, _) =>
        {
            if (_life.IsCancellationRequested)
                _life = new CancellationTokenSource();
            // A reading that the page cancelled when it went away starts again; a reading that runs is shared.
            if (_model.State is SoundCloudAccountState.Loading or SoundCloudAccountState.Failed)
                _ = _model.LoadAsync(_life.Token);
        };
        DetachedFromVisualTree += (_, _) => _life.Cancel();
    }

    /// <summary>
    /// The list of the page.
    /// </summary>
    public ItemsControl List => _list;

    private void Build()
    {
        var rows = new List<object>();
        if (_model.State != SoundCloudAccountState.Ready)
            rows.Add(new NoticeRow(_model.State));
        else
        {
            rows.Add(new HeaderRow());
            if (_model.Albums.Count > 0)
                rows.Add(new ShelfRow(Albums, "SoundCloudAlbums", [.. _model.Albums]));
            if (_model.Playlists.Count > 0)
                rows.Add(new ShelfRow(Playlists, "SoundCloudPlaylists", [.. _model.Playlists]));
            if (_model.Tracks.Count > 0)
            {
                rows.Add(TracksHeading);
                rows.AddRange(_model.Tracks);
            }
        }

        _rows.Clear();
        _rows.AddRange(rows);
    }

    private Control MakeRow(object? row) => row switch
    {
        TrackCard card => Row(card),
        HeaderRow => Header(),
        ShelfRow shelf => Shelf(shelf),
        HeadingRow heading => Heading(heading.Text),
        NoticeRow { State: SoundCloudAccountState.NotFound } => Padded(NetworkPageParts.Notice("SoundCloudAccountMissing", Icons.Person, NotFoundTitle,
            NotFoundText, BackToSearch, () => _shell?.HandleBack())),
        NoticeRow { State: SoundCloudAccountState.Failed } => Padded(NetworkPageParts.Notice("SoundCloudAccountFailed", Icons.CloudOff, FailedTitle,
            FailedText, BackToSearch, () => _shell?.HandleBack())),
        _ => Padded(Ui.Text(Loading, "Subhead")),
    };

    private static Control Padded(Control content)
    {
        content.Margin = new Thickness(16, 8);
        return content;
    }

    private Control Header()
    {
        var target = _model.Target;
        var art = new Artwork(120, 60)
        {
            Fallback = target.ArtistPlaceholder
                ?? ArtworkPlaceholders.ForArtist(target.Name, source: SoundCloudParser.SourceName, sourceId: target.AccountId),
        };
        Load(art, _model.Picture, 120);
        var name = Ui.Text(_model.Name, "Title1", 2);
        AutomationProperties.SetHeadingLevel(name, 1);
        return Padded(new StackPanel { Spacing = 8, Children = { art, name, Ui.Text("SoundCloud", "Subhead") } });
    }

    private static Control Heading(string text)
    {
        var heading = Ui.Text(text, "Headline");
        AutomationProperties.SetHeadingLevel(heading, 2);
        heading.Margin = new Thickness(16, 16, 16, 8);
        return heading;
    }

    // A shelf of releases scrolls sideways and realizes only the cards in view: an account of a hundred singles loads the covers of the
    // few cards that are shown.
    private Control Shelf(ShelfRow shelf)
    {
        var cards = new ItemsControl
        {
            Name = shelf.Name + "Cards",
            ItemsSource = shelf.Items,
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel { Orientation = Orientation.Horizontal }),
            ItemTemplate = new FuncDataTemplate<SoundCloudReleaseItem>((item, _) => item is null ? new Panel() : Release(item), supportsRecycling: false),
        };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(Heading(shelf.Title));
        panel.Children.Add(new ScrollViewer
        {
            Name = shelf.Name,
            Content = cards,
            Padding = new Thickness(16, 0),
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        });
        return panel;
    }

    private Control Release(SoundCloudReleaseItem item)
    {
        var line = string.Join(" · ", new[]
        {
            OnlineSearchTexts.ReleaseKind(item.Raw.ReleaseType), item.Raw.Year?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "",
            item.Owned.State == OwnedState.No ? "" : OnlineSearchTexts.OwnedLine(item.Owned),
        }.Where(p => p.Length > 0));
        var tile = new PocketMusic.DesignSystem.Controls.AlbumCard(item.Raw.Title, line, DateTimeOffset.MinValue, TimeProvider.System)
        {
            Margin = new Thickness(0, 0, 12, 0),
        };
        AutomationProperties.SetName(tile, item.Raw.Title + ", " + line);
        tile.Cover.Fallback = ArtworkPlaceholders.ForNetworkRelease(item.Raw.Artists.FirstOrDefault() ?? _model.Name, item.Raw.Title,
            item.Raw.ReleaseType);
        Load(tile.Cover, item.Raw.ThumbnailUrl, 144);
        var raw = item.Raw;
        void Open() => _services.GetService<INavigator>()?.Open(
            new NetworkAlbumRef(raw.Id, raw.Title, raw.Artists.FirstOrDefault(), raw.Source, raw.ArtistId, raw.ThumbnailUrl));
        tile.Click += (_, _) => Open();
        return tile.WithMenu(() =>
        {
            if (this.FindAncestorOfType<SheetHost>() is not { } host ||
                _services.GetService<SnackbarQueue>() is not { } messages)
                return;
            var actions = new List<MenuAction>
            {
                new(OnlineSearchTexts.Open, Icons.Album, () => { Open(); return null; }),
            };
            if (_actions is { } network)
                actions.Add(new(OnlineSearchTexts.OpenInSoundCloud, Icons.Share, () =>
                {
                    network.OpenSource(NetworkDownloads.UrlOf(raw));
                    return null;
                }));
            actions.Add(FindElsewhere.Action(FindElsewhere.ForResult(raw, raw.Artists.FirstOrDefault() ?? _model.Name), _shell));
            host.Show(ActionMenu.Create(raw.Title, line, null, [actions], host, messages, tile.Cover.Fallback));
        });
    }

    private Control Row(TrackCard card)
    {
        var row = new NetworkTrackRow(card, _actions, ShowActions, Act);
        Load(row.Cover, card.Primary.Raw.ThumbnailUrl, 48);
        return row;
    }

    // The button of a row acts by the state of its track, as in the search: a track the collection has plays, a download that waits for
    // the owner opens «Загрузки», a track that is not there is downloaded.
    private void Act(TrackCard card, NetworkDownloadState state)
    {
        switch (state.Phase)
        {
            case NetworkPhase.Idle when _actions is not null && NetworkSearchActions.CanDownload(card.Primary):
                _ = _actions.DownloadAsync(card.Primary);
                break;
            case NetworkPhase.Done when state.TrackId is { } track:
                _ = PlayAsync(track);
                break;
            case NetworkPhase.Held when state.JobId is { } held:
                _actions?.AskMobile(held);
                break;
            case NetworkPhase.Choice or NetworkPhase.Blocked:
                _actions?.OpenDownloads();
                break;
        }
    }

    private async Task PlayAsync(long track)
    {
        if (_services.GetService<IPlaybackService>() is not { } playback)
            return;
        try
        {
            await playback.PlayContext(new QueueContext(new QueueSource(PlaybackSurfaces.Search, "soundcloud:" + _model.Target.AccountId, _model.Name),
                [track], 0, OriginSurface: PlaybackSurfaces.Search)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            // The playback says itself why the track does not play.
        }
    }

    private void ShowActions(TrackCard card)
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host ||
            (_shell?.Snackbars ?? _services.GetService<SnackbarQueue>()) is not { } messages)
            return;
        var actions = _actions;
        var copy = card.Primary;
        var available = NetworkSearchActions.CanDownload(copy);
        var list = new List<MenuAction>
        {
            new(OnlineSearchTexts.Download, Icons.Download, () =>
            {
                _ = actions!.DownloadAsync(copy);
                return null;
            }, actions is not null && available && card.Owned.State != OwnedState.Yes),
            new(OnlineSearchTexts.Preview, Icons.PlayArrow, () =>
            {
                _ = actions!.PreviewAsync(copy);
                return null;
            }, actions?.CanPreview(copy) == true),
            new(OnlineSearchTexts.OpenInSoundCloud, Icons.Share, () =>
            {
                actions!.OpenPage(copy.Raw.PageUrl);
                return null;
            }, actions is not null && copy.Raw.PageUrl is not null && copy.Raw.OriginalOnSite),
            FindElsewhere.Action(FindElsewhere.ForResult(copy.Raw, copy.Artists.FirstOrDefault() ?? _model.Name, copy.Title), _shell),
        };
        var note = OnlineSearchTexts.RestrictionText(copy.Raw.Restriction) ?? (copy.Raw.OriginalOnSite ? OnlineSearchTexts.OriginalOnSite : null);
        host.Show(ActionMenu.Create(copy.Title, "SoundCloud · " + _model.Name + (note is null ? "" : "\n" + note), null, [list], host, messages,
            NetworkTrackRow.Placeholder(copy.Raw)));
    }

    // The picture of a realized row: read when the row is shown, released when the list lets the row go.
    private void Load(Artwork target, string? url, double sizeDp)
    {
        if (url is null || _artwork is null)
            return;
        CancellationTokenSource? loading = null;
        target.AttachedToVisualTree += async (_, _) =>
        {
            loading?.Cancel();
            var current = loading = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
            try
            {
                var scale = TopLevel.GetTopLevel(target)?.RenderScaling ?? 1;
                if (await _artwork.LoadAsync(_model.Intent, url, (int)Math.Ceiling(sizeDp * scale), current.Token) is not { } bytes
                    || current.IsCancellationRequested)
                    return;
                using var stream = new MemoryStream(bytes);
                Release(target);
                target.Source = new Bitmap(stream);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ArgumentException or InvalidOperationException or NotSupportedException or IOException)
            {
                // The placeholder stays.
            }
        };
        target.DetachedFromVisualTree += (_, _) =>
        {
            loading?.Cancel();
            Release(target);
        };
    }

    private static void Release(Artwork target)
    {
        if (target.Source is Bitmap bitmap)
        {
            target.Source = null;
            bitmap.Dispose();
        }
    }
}
