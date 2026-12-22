using PocketMusic.Core.Sources.Links;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.SoundCloud;
using PocketMusic.ViewModels;

namespace PocketMusic.Search;

/// <summary>
/// Where the search looks.
/// </summary>
public enum SearchMode
{
    /// <summary>
    /// The collection of the phone: nothing leaves the device.
    /// </summary>
    Collection,

    /// <summary>
    /// The network sources «Найти и скачать»: a request is sent only after an explicit trigger.
    /// </summary>
    FindAndDownload,
}

/// <summary>
/// How a text came into the field.
/// </summary>
public enum SearchInput
{
    /// <summary>
    /// The owner typed it.
    /// </summary>
    Typed,

    /// <summary>
    /// The owner pasted it.
    /// </summary>
    Pasted,
}

/// <summary>
/// What the mode «Найти и скачать» shows.
/// </summary>
public enum OnlineScreenState
{
    /// <summary>
    /// The field is empty.
    /// </summary>
    Idle,

    /// <summary>
    /// The text is short, pasted, spoken or restored: «Введите от 3 символов или нажмите «Найти»».
    /// </summary>
    Hint,

    /// <summary>
    /// The phone has no network; nothing was sent.
    /// </summary>
    NoNetwork,

    /// <summary>
    /// The sources are asked and nothing came yet.
    /// </summary>
    Searching,

    /// <summary>
    /// Cards.
    /// </summary>
    Results,

    /// <summary>
    /// Every source answered and none had a result.
    /// </summary>
    NothingFound,

    /// <summary>
    /// The source does not answer from this network.
    /// </summary>
    Unreachable,

    /// <summary>
    /// The owner switched the source off.
    /// </summary>
    Disabled,

    /// <summary>
    /// The answer could not be read.
    /// </summary>
    Broken,

    /// <summary>
    /// The search broke off in the app before anything was found.
    /// </summary>
    Interrupted,

    /// <summary>
    /// Cards came, but the chosen filters hide every one: «Под фильтры ничего не подходит».
    /// </summary>
    FilteredOut,
}

public sealed partial class SearchViewModel
{
    /// <summary>
    /// The key of the remembered mode in the settings.
    /// </summary>
    public const string ModeKey = "search.mode";

    /// <summary>
    /// How long the typed text must stay unchanged before it is sent.
    /// </summary>
    public static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(500);

    private static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(1);

    private OnlineSearch? _onlineSearch;
    private IAppSettings? _settings;
    private SearchSessionStore? _session;
    private SearchMode _mode;
    private OnlineResults? _online;
    private bool _noNetwork;
    private bool _ownerTyped;
    private bool _restoreOnFirstSwitch;
    private bool _saveScheduled;
    private CancellationTokenSource? _debounce;
    private CancellationTokenSource? _onlineCancellation;
    private SearchIntent? _searchIntent;
    private ResultFilter _filter = ResultFilter.None;
    private IAccessibilityAnnouncer? _announcer;
    private long _announced;

    /// <summary>
    /// The download, preview and wishlist actions of the found copies.
    /// </summary>
    public NetworkSearchActions? Network { get; private set; }

    /// <summary>
    /// <see langword="true"/> when the mode «Найти и скачать» exists: the switch is shown.
    /// </summary>
    public bool OnlineAvailable => _onlineSearch is not null;

    /// <summary>
    /// <see langword="true"/> while the screen is in the mode «Найти и скачать».
    /// </summary>
    public bool InOnline => _mode == SearchMode.FindAndDownload && OnlineAvailable;

    internal static bool IsOnlineChip(SearchChip chip) => chip is SearchChip.All or SearchChip.Artists or SearchChip.Albums or SearchChip.Tracks;

    internal bool ShowOnlineChips => _searchIntent is not null ||
        OnlineState is OnlineScreenState.Searching or OnlineScreenState.Results or OnlineScreenState.FilteredOut;

    /// <summary>
    /// The mode of the screen.
    /// </summary>
    public SearchMode Mode
    {
        get => _mode;
        private set => SetProperty(ref _mode, value);
    }

    /// <summary>
    /// The latest results of the network search.
    /// </summary>
    public OnlineResults? Online => _online;

    /// <summary>
    /// The filters of the results: «Источник», «Формат», «Только полный альбом».
    /// </summary>
    public ResultFilter Filter => _filter;

    /// <summary>
    /// The results the filters leave; the results themselves without a filter.
    /// </summary>
    public OnlineResults? Shown => _online is { } results ? _filter.Apply(results) : null;

    /// <summary>
    /// Applies filters to the results that came: nothing is sent.
    /// </summary>
    /// <param name="filter">
    /// The filters.
    /// </param>
    public void SetFilter(ResultFilter filter)
    {
        if (filter == _filter)
            return;
        _filter = filter;
        ScrollOffset = 0;
        NotifyOnline();
    }

    /// <summary>
    /// «Сбросить»: the filters are cleared.
    /// </summary>
    public void ResetFilter() => SetFilter(ResultFilter.None);

    /// <summary>
    /// Gets the name a source is shown under.
    /// </summary>
    /// <param name="sourceId">
    /// The ID of the source.
    /// </param>
    /// <returns>
    /// «YouTube Music».
    /// </returns>
    public string SourceName(string sourceId) => _onlineSearch?.DisplayNameOf(sourceId) ?? sourceId;

    /// <summary>
    /// What the mode «Найти и скачать» shows.
    /// </summary>
    public OnlineScreenState OnlineState
    {
        get
        {
            if (_noNetwork)
            {
                return OnlineScreenState.NoNetwork;
            }

            if (_online is not { } results)
            {
                return Query.Trim().Length == 0 ? OnlineScreenState.Idle : OnlineScreenState.Hint;
            }

            if (results.HasCards)
            {
                return _filter.Active && !_filter.Apply(results).HasCards ? OnlineScreenState.FilteredOut : OnlineScreenState.Results;
            }

            if (results.Searching)
            {
                return OnlineScreenState.Searching;
            }

            if (results.Interrupted)
            {
                return OnlineScreenState.Interrupted;
            }

            if (results.Sources.FirstOrDefault(s => s.Status == SourceStatus.Failed) is { Failure: { } failure })
            {
                return failure switch
                {
                    Core.Sources.SourceFailure.Disabled => OnlineScreenState.Disabled,
                    Core.Sources.SourceFailure.Broken => OnlineScreenState.Broken,
                    _ => OnlineScreenState.Unreachable,
                };
            }

            return OnlineScreenState.NothingFound;
        }
    }

    /// <summary>
    /// Switches the mode; the text of the field stays and nothing is sent.
    /// </summary>
    /// <param name="mode">
    /// The mode.
    /// </param>
    /// <returns>
    /// A task that completes when the screen shows the mode.
    /// </returns>
    public async Task SelectModeAsync(SearchMode mode)
    {
        if (mode == _mode)
        {
            return;
        }

        ChangeMode(mode);
        if (mode == SearchMode.Collection)
        {
            await SearchAsync();
        }
        else
        {
            if (_restoreOnFirstSwitch && _session is { } session)
            {
                _restoreOnFirstSwitch = false;
                await RestoreAsync(session);
                if (!InOnline) return;
            }
            Link = Music is null ? DownloadLinks.Extract(Query).FirstOrDefault() : null;
            if (Link?.Music is { } music)
                BeginMusicLink(music);
            OnPropertyChanged(nameof(Link));
            OnPropertyChanged(nameof(Online));
        }
    }

    private void ChangeMode(SearchMode mode)
    {
        _debounce?.Cancel();
        _onlineCancellation?.Cancel();
        if (mode == SearchMode.Collection)
        {
            ClearMusicLink();
            if (_online is { Searching: true } partial)
                _online = partial.HasCards ? partial.Settled() : null;
        }
        Mode = mode;
        OnPropertyChanged(nameof(Chip));
        _settings?.Set(ModeKey, mode.ToString());
        ScrollOffset = 0;
    }

    /// <inheritdoc />
    public void EnterFindAndDownload()
    {
        if (OnlineAvailable && _mode != SearchMode.FindAndDownload)
        {
            _ = SelectModeAsync(SearchMode.FindAndDownload);
        }

        FocusRequested?.Invoke(true);
    }

    /// <inheritdoc />
    public Task SearchFromIntentAsync(SearchIntent intent)
    {
        if (!OnlineAvailable)
        {
            EnterFindAndDownload();
            return Task.CompletedTask;
        }

        _ownerTyped = true;
        _restoreOnFirstSwitch = false;
        _searchCancellation?.Cancel();
        ShowSkeleton = false;
        ClearMusicLink();
        _filter = ResultFilter.None;
        if (!InOnline)
            ChangeMode(SearchMode.FindAndDownload);

        Link = null;
        ReplaceQuery(intent.Query);
        Chip = intent.Chip;
        if (intent.Query.Length == 0)
        {
            ResetOnline();
            FocusQueryAndSelectAll();
            return Task.CompletedTask;
        }

        _searchIntent = intent;
        ScrollToTopRequested?.Invoke();
        _host.HideKeyboard();
        return FindOnlineAsync(SearchTrigger.Find, remember: true);
    }

    /// <summary>
    /// Opens the network search with a name of an artist and sends it (an explicit action of the owner).
    /// </summary>
    /// <param name="artist">
    /// The name, or empty to open an empty field.
    /// </param>
    /// <returns>
    /// A task that completes when the results were applied or dropped.
    /// </returns>
    public async Task FindArtistAsync(string? artist)
    {
        if (OnlineAvailable && _mode != SearchMode.FindAndDownload)
        {
            await SelectModeAsync(SearchMode.FindAndDownload);
        }

        ClearMusicLink();
        Link = null;
        ReplaceQuery(artist ?? "");
        if (string.IsNullOrWhiteSpace(artist))
        {
            ResetOnline();
            FocusQueryAndSelectAll();
            return;
        }

        await FindOnlineAsync(SearchTrigger.FindArtist);
    }

    /// <summary>
    /// «Найти "..." в сети» of an empty collection search: switches to the network search and sends one request.
    /// </summary>
    /// <returns>
    /// A task that completes when the results were applied or dropped.
    /// </returns>
    public async Task FindInNetworkAsync()
    {
        if (!OnlineAvailable)
        {
            return;
        }

        var query = ShownQuery;
        await SelectModeAsync(SearchMode.FindAndDownload);
        if (Query != query)
        {
            ReplaceQuery(query);
        }

        await FindOnlineAsync(SearchTrigger.FindInNetwork);
    }

    /// <summary>
    /// Sends the text of the field as an explicit search of the network sources.
    /// </summary>
    /// <param name="trigger">
    /// The explicit trigger.
    /// </param>
    /// <returns>
    /// A task that completes when the search ended.
    /// </returns>
    public Task FindOnlineAsync(SearchTrigger trigger) => FindOnlineAsync(trigger, remember: false);

    private Task FindOnlineAsync(SearchTrigger trigger, bool remember)
    {
        var intent = OutboundIntent.Search(InOnline, trigger, Query);
        if (intent is null || Link is not null && Music is null)
            return Task.CompletedTask;
        if (Music is not null)
            return ActivateMusicLinkAsync();

        var query = Query.Trim();
        var search = RunOnlineAsync(query, intent);
        return remember ? Task.WhenAll(search, RememberAsync(query: query)) : search;
    }

    internal async Task OpenCopyArtistAsync(RawResult copy, string? artist)
    {
        if (copy.ArtistId is not { } id)
            return;

        bool IsSourceArtist(RawResult raw) => raw.Source == copy.Source && raw.Id == id;

        var matches = _online?.Artists.Where(card => card.AllSources.Any(IsSourceArtist)).ToList() ?? [];
        var owned = matches.Where(card => card.Owned.State == OwnedState.Yes).ToList();
        var match = matches.Count == 1 ? matches[0] : owned.Count == 1 ? owned[0] : null;
        var soundCloud = copy.Source == SoundCloudParser.SourceName;
        var name = copy.SourceArtistName ?? matches.FirstOrDefault()?.AllSources.First(IsSourceArtist).Title
            ?? (!soundCloud || copy.ArtistIsChannel ? copy.Artists.FirstOrDefault() ?? artist ?? "" : "");
        var fallback = match?.Placeholder
            ?? (_onlineSearch is { } search ? await search.ArtistPlaceholderAsync(name, copy.Source, id)
                : ArtworkPlaceholders.ForArtist(name, source: copy.Source, sourceId: id));
        _host.Open(soundCloud
            ? new SoundCloudAccountRef(id, name) { ArtistPlaceholder = fallback }
            : new NetworkArtistRef(id, name, Source: copy.Source) { ArtistPlaceholder = fallback });
    }

    internal void InitializeOnline(OnlineSearch? online, IAppSettings? settings, SearchSessionStore? session, NetworkSearchActions? network,
        IAccessibilityAnnouncer? announcer = null)
    {
        _announcer = announcer;
        _onlineSearch = online;
        _settings = settings;
        _session = session;
        Network = network;
        if (online is null)
        {
            return;
        }

        online.NetworkChanged += OnOnlineNetworkChanged;
        _artworkConnected = online.HasNetwork;
        _mode = settings?.Get(ModeKey) == nameof(SearchMode.FindAndDownload) ? SearchMode.FindAndDownload : SearchMode.Collection;
        _restoreOnFirstSwitch = _mode == SearchMode.Collection && session is not null;
        if (_mode == SearchMode.FindAndDownload && session is not null)
        {
            _ = RestoreAsync(session);
        }
    }

    internal void DisposeOnline()
    {
        CancelMusicLink();
        if (_onlineSearch is { } online)
        {
            online.NetworkChanged -= OnOnlineNetworkChanged;
        }

        _debounce?.Cancel();
        _onlineCancellation?.Cancel();
    }

    private void InvalidateOnline()
    {
        _debounce?.Cancel();
        _onlineCancellation?.Cancel();
        _noNetwork = false;
        _online = null;
        _artworkIntent = null;
        RestoredAnchor = null;
    }

    internal void ResetOnline()
    {
        InvalidateOnline();
        Link = null;
        NotifyOnline();
        SaveSession();
    }

    // A pasted, spoken or restored text: it waits for «Найти».
    internal void UnsentOnline()
    {
        _searchIntent = null;
        InvalidateOnline();
        Link = DownloadLinks.Extract(Query).FirstOrDefault();
        if (Link?.Music is { } music)
            BeginMusicLink(music);
        NotifyOnline();
        SaveSession();
    }

    private Task EditOnlineQuery(string text, SearchInput input)
    {
        Link = DownloadLinks.Extract(text).FirstOrDefault();
        if (Link?.Music is { } music)
        {
            BeginMusicLink(music);
            return input == SearchInput.Pasted ? ReadMusicLinkAsync(open: false) : Task.CompletedTask;
        }
        if (Link is not null || input != SearchInput.Typed || text.Trim().Length < 3)
        {
            // Short, pasted or an address: nothing is sent (an address gets its own card).
            NotifyOnline();
            SaveSession();
            return Task.CompletedTask;
        }

        NotifyOnline();
        ScheduleSessionSave();
        return SendAfterPauseAsync(text);
    }

    private async Task SendAfterPauseAsync(string text)
    {
        using var pause = _debounce = new CancellationTokenSource();
        var token = pause.Token;
        try
        {
            await Task.Delay(TypingPause, _clock, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            if (_debounce == pause)
                _debounce = null;
        }

        // The pause ended, but the owner may have switched the mode or changed the text while the continuation waited: the text that
        // is sent is the text that is in the field now, in the mode that is on now.
        if (token.IsCancellationRequested || !InOnline || Query.Trim() != text.Trim())
        {
            return;
        }

        await RunOnlineAsync(text.Trim(), OutboundIntent.Search(true, SearchTrigger.Typed, text, TypingPause));
    }

    // The current results share one intent for their pictures.
    private OutboundIntent? _artworkIntent;
    private bool _artworkConnected;

    internal bool HasRestoredResults => _artworkIntent?.Operation == OutboundOperation.RestoredSearchArtwork;

    internal event Action? ArtworkNetworkRestored;

    private void OnOnlineNetworkChanged(object? sender, EventArgs e)
    {
        var connected = _onlineSearch?.HasNetwork == true;
        UiThread.Run(() =>
        {
            var reconnected = connected && !_artworkConnected;
            _artworkConnected = connected;
            if (reconnected)
            {
                ArtworkNetworkRestored?.Invoke();
            }
        });
    }

    /// <summary>
    /// Loads the picture of a network result for a row.
    /// </summary>
    /// <param name="url">
    /// The address from the result.
    /// </param>
    /// <param name="sizePx">
    /// The size that the row shows, in pixels.
    /// </param>
    /// <param name="token">
    /// Cancels the load: the row leaves the screen.
    /// </param>
    /// <param name="cacheOnly">
    /// Whether only a picture in the memory is taken (a row built for a filter): nothing goes to the network.
    /// </param>
    /// <returns>
    /// The encoded picture, or <see langword="null"/> when there is none.
    /// </returns>
    public Task<byte[]?> LoadArtworkAsync(string url, int sizePx, CancellationToken token, bool cacheOnly = false) =>
        _onlineSearch is { } search ? search.ArtworkAsync(cacheOnly || Filter.Active ? null : _artworkIntent, url, sizePx, token)
            : Task.FromResult<byte[]?>(null);

    // The cover of a result without a picture comes from the catalog of its artist. The results of a shared album link take only
    // covers already on the phone: the link asked for the album, not for the catalogs of the artists in the results.
    internal Task<string?> FindAlbumCoverAsync(string artist, string album, bool cacheOnly, CancellationToken token) =>
        _host.FindAlbumCoverAsync(artist, album, cacheOnly || Filter.Active || _onlineSearch?.HasNetwork != true ||
            Music is { Link.Kind: MusicLinkKind.Album } ? null : _artworkIntent, token);

    private async Task RunOnlineAsync(string query, OutboundIntent? intent, LinkQuery? target = null)
    {
        if (_onlineSearch is not { } search || intent is null)
        {
            return;
        }

        var openedFrom = _searchIntent is { } current && current.Query == query ? current.OpenedFrom : null;
        InvalidateOnline();
        if (!search.HasNetwork)
        {
            // Nothing is sent without a network; the collection stays usable.
            search.ReportOffline();
            _noNetwork = true;
            NotifyOnline();
            SaveSession();
            return;
        }

        Link = null;
        _artworkIntent = intent;
        // The source identifies this request even when the owner edits the text and then changes it back.
        var field = Query;
        using var cancellation = _onlineCancellation = new CancellationTokenSource();
        // The filters belong to the results of one search.
        _filter = ResultFilter.None;
        using var opening = _albumOpening = target?.Kind == MusicLinkKind.Album
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token) : null;
        NotifyOnline();
        var matching = false;
        try
        {
            var checkedAlbums = new HashSet<string>(StringComparer.Ordinal);
            var saved = Task.CompletedTask;
            await foreach (var snapshot in search.SearchAsync(query, intent, cancellation.Token, openedFrom))
            {
                if (cancellation != _onlineCancellation || cancellation.IsCancellationRequested || Query != field || snapshot.Query != query)
                {
                    return;
                }

                _online = target?.Kind == MusicLinkKind.Track ? target.MarkTrack(snapshot) : snapshot;
                NotifyOnline();
                // A source that answers in many parts would write the whole list each time.
                if (snapshot.Searching)
                    ScheduleSessionSave();
                else
                    saved = SaveSessionAsync();
                if (target?.Kind == MusicLinkKind.Album && opening is not null && _albumOpening == opening && Music is { } music)
                {
                    NetworkAlbumRef? page;
                    matching = true;
                    try
                    {
                        page = await MatchingAlbumAsync(target, snapshot, checkedAlbums, intent, opening.Token);
                    }
                    catch (OperationCanceledException) when (opening.IsCancellationRequested)
                    {
                        page = null;
                    }
                    matching = false;
                    if (cancellation.IsCancellationRequested)
                        return;
                    if (!opening.IsCancellationRequested && (page is not null || !snapshot.Searching))
                    {
                        _albumOpening = null;
                        if (page is not null)
                            _host.Open(page);
                        else
                        {
                            Music = music with { Status = MusicLinkStatus.NoAlbum };
                            saved = SaveSessionAsync();
                        }
                    }
                }
                // TalkBack hears the end of the search once, not every card that came.
                if (snapshot.Sources.Count > 0 && !snapshot.Searching && _announced != snapshot.Sequence)
                {
                    _announced = snapshot.Sequence;
                    _announcer?.Announce(OnlineSearchTexts.SearchDone(snapshot.CardCount));
                }
            }
            // A caller reopening a completed search must be able to read its final snapshot.
            await saved;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // A newer search or the end of the screen.
        }
        catch (Exception exception) when (!cancellation.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "The network search failed.");
            // The album of a link may be looked up when every source has answered: that is a part of the search too.
            if (_online is { } unfinished && (unfinished.Searching || matching && opening is { IsCancellationRequested: false }) && cancellation == _onlineCancellation)
            {
                // Nothing more comes: the sources stop here, and the screen says so beside «Повторить» instead of searching for ever.
                cancellation.Cancel();
                _online = unfinished.BrokenOff();
                NotifyOnline();
                SaveSession();
            }
        }
        finally
        {
            if (_albumOpening == opening)
                _albumOpening = null;
            if (_onlineCancellation == cancellation)
                _onlineCancellation = null;
        }
    }

    private void NotifyOnline()
    {
        OnPropertyChanged(nameof(Online));
        OnPropertyChanged(nameof(Filter));
        OnPropertyChanged(nameof(OnlineState));
        OnPropertyChanged(nameof(Link));
    }

    private async Task RestoreAsync(SearchSessionStore session)
    {
        try
        {
            if (await session.LoadAsync() is not { } saved || !InOnline || _ownerTyped || Query.Length > 0)
            {
                return;
            }

            if (_onlineChip == SearchChip.All && Enum.TryParse<SearchChip>(saved.Chip, out var chip) && IsOnlineChip(chip))
                Chip = chip;
            var results = ResultsFor(saved.Query, saved.Results);
            if (results is not null && _onlineSearch is { } search)
            {
                results = await search.RefreshOwnedTracksAsync(await search.RestoreArtistArtworkAsync(results));
                if (_ownerTyped || !InOnline || Query.Length > 0)
                    return;
            }

            // Restoring the field does not run a search. Visible results can load their saved artwork.
            ReplaceQuery(saved.Query);
            _online = results is null ? null : results with { Anchor = null };
            RestoredAnchor = results?.Anchor;
            Music = saved.Music;
            Link = Music is null ? DownloadLinks.Extract(saved.Query).FirstOrDefault() : null;
            if (Link?.Music is { } music)
            {
                Music = new(music, MusicLinkStatus.Waiting);
                Link = null;
            }
            _artworkIntent = results is null ? null : OutboundIntent.RestoreSearchArtwork;
            if (results?.OpenedFrom is { } origin)
                _searchIntent = new(saved.Query, Chip, origin);
            ScrollOffset = results is null ? 0 : saved.Scroll;
            NotifyOnline();
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException or System.Text.Json.JsonException)
        {
            _logger.LogWarning(exception, "The saved network search could not be read.");
        }
    }

    /// <summary>
    /// Tells the first row on the screen; the screen sets it while it is shown.
    /// </summary>
    internal Func<ResultAnchor?>? ReadAnchor { get; set; }

    /// <summary>
    /// The row the restored results are to be shown at, until the screen has done it.
    /// </summary>
    internal ResultAnchor? RestoredAnchor { get; set; }

    private static OnlineResults? ResultsFor(string field, OnlineResults? results) =>
        results is not null && (results.Query == field || results.Query == field.Trim()) ? results : null;

    internal void SaveSession() => _ = SaveSessionAsync();

    private Task SaveSessionAsync()
    {
        if (_session is not { } store || !InOnline)
        {
            return Task.CompletedTask;
        }

        var results = ResultsFor(Query, _online);
        if (results is not null && ReadAnchor?.Invoke() is { } anchor)
            results = results with { Anchor = anchor };
        var snapshot = new SearchSession(Query, _onlineChip.ToString(), ScrollOffset, results, Music);
        return SaveAsync(store, snapshot);
    }

    private async Task SaveAsync(SearchSessionStore store, SearchSession snapshot)
    {
        try
        {
            await store.SaveAsync(snapshot);
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            _logger.LogWarning(exception, "The network search could not be saved.");
        }
    }

    // The scroll position is saved once the owner stopped scrolling.
    internal void ScheduleSessionSave()
    {
        if (!InOnline || _session is null || _saveScheduled)
        {
            return;
        }

        _saveScheduled = true;
        _ = Task.Delay(SaveDelay, _clock).ContinueWith(
            _ => UiThread.Run(() =>
            {
                _saveScheduled = false;
                SaveSession();
            }),
            TaskScheduler.Default);
    }
}
