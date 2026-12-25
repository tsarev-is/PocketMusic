using PocketMusic.Core.Text;
using PocketMusic.Core.Sources.Links;
using PocketMusic.Texts;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Core.Acquisition;
using PocketMusic.Downloads;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Index;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Library;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.ViewModels;

namespace PocketMusic.Search;

/// <summary>
/// What the search screen shows.
/// </summary>
public enum SearchScreenState
{
    /// <summary>
    /// The query is empty: recent queries, recently opened objects and genres.
    /// </summary>
    Recent,
    /// <summary>
    /// An address recognized locally, awaiting the download action.
    /// </summary>
    Link,
    /// <summary>
    /// Results.
    /// </summary>
    Results,

    /// <summary>
    /// Nothing found so far and the index is still being built.
    /// </summary>
    IndexingEmpty,

    /// <summary>
    /// The index is ready and the query found nothing.
    /// </summary>
    NothingFound,

    /// <summary>
    /// The collection has no tracks.
    /// </summary>
    CollectionEmpty,

    /// <summary>
    /// The search failed.
    /// </summary>
    Error,
}

/// <summary>
/// The root of «Поиск». One instance lives as long as the process, so the query, the type chip, the results and the scroll position
/// survive a switch to another tab.
/// </summary>
public sealed partial class SearchViewModel : ObservableObject, IFindAndDownloadRoot, IChannelLookupRoot, IDisposable
{
    private readonly SearchService _service;
    private readonly SearchHistory _history;
    private readonly ILinkIntake? _links;
    private readonly ISearchHost _host;
    private readonly IPlaybackService _playback;
    private readonly ISearchIndexStatus _index;
    private readonly ISpeechInput? _speech;
    private readonly DelayedLoading _loading;
    private readonly TimeProvider _clock;
    private bool _refreshScheduled;
    private bool _disposed;
    private bool _loadingMore;
    private readonly ILogger<SearchViewModel> _logger;
    private CancellationTokenSource? _searchCancellation;
    // The search that reads now. A change of the library waits for its end: reads of a long list never run beside each other.
    private CancellationTokenSource? _searchRunning;
    private bool _refreshWaits;
    // The longest list that was asked for, for one query and chip: the next page and a refresh run at the same time and end in either order.
    private (string Query, SearchChip Chip, int Count) _wanted;
    private Task? _recentLoading;
    private bool _recentAgain;
    private CancellationTokenSource? _voiceCancellation;
    private string _query = "";
    private SearchChip _collectionChip;
    private SearchChip _onlineChip;
    private SearchResults? _results;
    private SearchScreenState _state = SearchScreenState.Recent;
    private bool _skeleton;
    private bool _listening;
    private bool _partial;
    private double _indexProgress = -1;
    private double _scrollOffset;
    private bool _wasBuilding;
    private IReadOnlyList<RecentQuery> _recentQueries = [];
    private IReadOnlyList<RecentObject> _recentObjects = [];
    private IReadOnlyList<SearchGenre> _genres = [];

    /// <summary>
    /// Creates the view model.
    /// </summary>
    /// <param name="service">
    /// The search service.
    /// </param>
    /// <param name="history">
    /// Recent queries and recently opened objects.
    /// </param>
    /// <param name="host">
    /// Navigation, menus and messages.
    /// </param>
    /// <param name="playback">
    /// Playback.
    /// </param>
    /// <param name="index">
    /// The state of the search index.
    /// </param>
    /// <param name="clock">
    /// The clock of the 150 ms delay before skeletons.
    /// </param>
    /// <param name="speech">
    /// On-device speech recognition; <see langword="null"/> when the platform has none.
    /// </param>
    /// <param name="logger">
    /// The logger.
    /// </param>
    /// <param name="links">
    /// Receives the addresses that the owner downloads.
    /// </param>
    /// <param name="online">
    /// The search of the mode «Найти и скачать»; <see langword="null"/> when the mode is not available.
    /// </param>
    /// <param name="settings">
    /// Remembers the mode.
    /// </param>
    /// <param name="session">
    /// Keeps the results of the mode «Найти и скачать» for the next start.
    /// </param>
    /// <param name="network">
    /// Download, preview and wishlist actions of the found copies.
    /// </param>
    /// <param name="announcer">
    /// Says the end of a network search to TalkBack once.
    /// </param>
    public SearchViewModel(
        SearchService service, SearchHistory history, ISearchHost host, IPlaybackService playback, ISearchIndexStatus index,
        TimeProvider clock, ISpeechInput? speech = null, ILogger<SearchViewModel>? logger = null, ILinkIntake? links = null,
        OnlineSearch? online = null, IAppSettings? settings = null, SearchSessionStore? session = null, NetworkSearchActions? network = null,
        IAccessibilityAnnouncer? announcer = null, IMusicLinkResolver? resolver = null)
    {
        _resolver = resolver;
        _links = links;
        _service = service;
        _history = history;
        _host = host;
        _playback = playback;
        _index = index;
        _speech = speech;
        _loading = new DelayedLoading(clock);
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<SearchViewModel>.Instance;
        _wasBuilding = index.Current.IsBuilding;
        _clock = clock;
        _index.Changed += OnIndexChanged;
        _history.Changed += OnHistoryChanged;
        _host.LibraryChanged += OnLibraryChanged;
        InitializeOnline(online, settings, session, network, announcer);
    }

    /// <summary>
    /// The locally recognized address displayed on the search card.
    /// </summary>
    public DownloadLink? Link { get; private set; }

    /// <summary>
    /// Enqueues the link displayed on the selected card.
    /// </summary>
    public Task DownloadLinkAsync(DownloadLink link) => _links?.ReceiveAsync(link.Url) ?? Task.CompletedTask;

    /// <summary>
    /// Raised when the field should take focus; the argument tells whether to select the query.
    /// </summary>
    public event Action<bool>? FocusRequested;

    /// <summary>
    /// Raised when the program (not the owner's typing) replaced the query: «очистить», a recent query, a spoken query. The field is
    /// written only then; while the owner types, the field is the source of the text and is never written back.
    /// </summary>
    public event Action<string>? QueryReplaced;

    /// <summary>
    /// Raised when the list should scroll to its start.
    /// </summary>
    public event Action? ScrollToTopRequested;

    /// <summary>
    /// The text of the field.
    /// </summary>
    public string Query
    {
        get => _query;
        private set
        {
            if (_query == value)
                return;
            // Both modes edit the same field. Invalidate before any observer can save the new text.
            InvalidateOnline();
            _wanted = default;
            SetProperty(ref _query, value);
        }
    }

    /// <summary>
    /// The selected type chip.
    /// </summary>
    public SearchChip Chip
    {
        get => InOnline ? _onlineChip : _collectionChip;
        private set
        {
            if (InOnline)
                SetProperty(ref _onlineChip, value);
            else if (SetProperty(ref _collectionChip, value))
                _wanted = default;
        }
    }

    /// <summary>
    /// The latest results that were applied.
    /// </summary>
    public SearchResults? Results
    {
        get => _results;
        private set => SetProperty(ref _results, value);
    }

    /// <summary>
    /// What the screen shows.
    /// </summary>
    public SearchScreenState State
    {
        get => _state;
        private set => SetProperty(ref _state, value);
    }

    /// <summary>
    /// <see langword="true"/> while skeletons replace the results (a request takes longer than 150 ms).
    /// </summary>
    public bool ShowSkeleton
    {
        get => _skeleton;
        private set => SetProperty(ref _skeleton, value);
    }

    /// <summary>
    /// <see langword="true"/> while the phone listens.
    /// </summary>
    public bool IsListening
    {
        get => _listening;
        private set => SetProperty(ref _listening, value);
    }

    /// <summary>
    /// <see langword="true"/> when the results may be incomplete because the index is still being built.
    /// </summary>
    public bool IsPartial
    {
        get => _partial;
        private set => SetProperty(ref _partial, value);
    }

    /// <summary>
    /// Progress of the index build from 0 to 1; negative when unknown.
    /// </summary>
    public double IndexProgress
    {
        get => _indexProgress;
        private set => SetProperty(ref _indexProgress, value);
    }

    /// <summary>
    /// The scroll position of the screen, kept while another tab is open.
    /// </summary>
    public double ScrollOffset
    {
        get => _scrollOffset;
        set
        {
            if (SetProperty(ref _scrollOffset, value))
            {
                ScheduleSessionSave();
            }
        }
    }

    /// <summary>
    /// Recent queries, the newest first.
    /// </summary>
    public IReadOnlyList<RecentQuery> RecentQueries
    {
        get => _recentQueries;
        private set => SetProperty(ref _recentQueries, value);
    }

    /// <summary>
    /// Recently opened objects, the newest first.
    /// </summary>
    public IReadOnlyList<RecentObject> RecentObjects
    {
        get => _recentObjects;
        private set => SetProperty(ref _recentObjects, value);
    }

    /// <summary>
    /// Genres of the collection by the number of tracks.
    /// </summary>
    public IReadOnlyList<SearchGenre> Genres
    {
        get => _genres;
        private set => SetProperty(ref _genres, value);
    }

    /// <summary>
    /// <see langword="true"/> when the microphone button can be shown.
    /// </summary>
    public bool CanListen => _speech is not null;

    internal ISearchHost Host => _host;

    // What the results on the screen answer: the field may already hold a newer text whose results are not here yet.
    private string ShownQuery => Results?.Query ?? Query;

    /// <inheritdoc />
    public void FocusQueryAndSelectAll() => FocusRequested?.Invoke(true);

    /// <inheritdoc />
    public void ScrollToTop() => ScrollToTopRequested?.Invoke();

    /// <summary>
    /// Takes the text of the field and searches (called on every change of the text).
    /// </summary>
    /// <param name="text">
    /// The text of the field.
    /// </param>
    /// <returns>
    /// A task that completes when the results were applied or dropped.
    /// </returns>
    public Task SetQueryAsync(string? text) => SetQueryAsync(text, SearchInput.Typed);

    /// <summary>
    /// Takes the text of the field and says how it came: typed text may be sent after a pause, pasted text is sent by «Найти» only.
    /// </summary>
    /// <param name="text">
    /// The text of the field.
    /// </param>
    /// <param name="input">
    /// How the text came.
    /// </param>
    /// <returns>
    /// A task that completes when the results were applied or dropped.
    /// </returns>
    public Task SetQueryAsync(string? text, SearchInput input)
    {
        text ??= "";
        if (text == Query)
        {
            return Task.CompletedTask;
        }

        _ownerTyped = true;
        ClearMusicLink();
        _searchIntent = null;
        if (OnlineAvailable && input == SearchInput.Pasted && DownloadLinks.Extract(text).FirstOrDefault()?.Music is not null)
            _ = SelectModeAsync(SearchMode.FindAndDownload);
        if (InOnline)
        {
            Query = text;
            ScrollOffset = 0;
            return EditOnlineQuery(text, input);
        }

        Query = text;
        ScrollOffset = 0;
        return SearchAsync();
    }

    /// <summary>
    /// Selects a type chip.
    /// </summary>
    /// <param name="chip">
    /// The chip.
    /// </param>
    /// <returns>
    /// A task that completes when the results were applied or dropped.
    /// </returns>
    public Task SelectChipAsync(SearchChip chip)
    {
        if (chip == Chip)
        {
            return Task.CompletedTask;
        }

        Chip = chip;
        ScrollOffset = 0;
        ScrollToTopRequested?.Invoke();
        if (InOnline)
        {
            // The chips filter what is already found; they send nothing.
            OnPropertyChanged(nameof(Online));
            SaveSession();
            return Task.CompletedTask;
        }

        return SearchAsync();
    }

    /// <summary>
    /// Runs the search of the current query again (the «Повторить» button).
    /// </summary>
    /// <returns>
    /// A task that completes when the results were applied or dropped.
    /// </returns>
    public Task RetryAsync() => InOnline ? FindOnlineAsync(SearchTrigger.Find) : SearchAsync();

    /// <summary>
    /// Clears the query and shows the recent lists.
    /// </summary>
    /// <returns>
    /// A task that completes when the lists are shown.
    /// </returns>
    public async Task ClearQueryAsync()
    {
        ClearMusicLink();
        ReplaceQuery("");
        if (InOnline)
        {
            ResetOnline();
        }
        else
        {
            await SearchAsync();
        }

        FocusRequested?.Invoke(false);
    }

    /// <summary>
    /// Puts a recent query into the field and shows its results.
    /// </summary>
    /// <param name="recent">
    /// The recent query.
    /// </param>
    /// <returns>
    /// A task that completes when the results were applied or dropped.
    /// </returns>
    public Task UseRecentAsync(RecentQuery recent)
    {
        ClearMusicLink();
        ReplaceQuery(recent.Query);
        _host.HideKeyboard();
        return SearchAsync();
    }

    /// <summary>
    /// Removes a recent query at once.
    /// </summary>
    /// <param name="recent">
    /// The recent query.
    /// </param>
    /// <returns>
    /// A task that completes after the removal.
    /// </returns>
    public async Task RemoveRecentAsync(RecentQuery recent)
    {
        RecentQueries = RecentQueries.Where(q => q.Id != recent.Id).ToList();
        await _history.RemoveQueryAsync(recent.Id);
    }

    /// <summary>
    /// Clears both lists of the history after the owner confirms.
    /// </summary>
    /// <returns>
    /// A task that completes after the owner decided.
    /// </returns>
    public async Task ClearHistoryAsync()
    {
        if (await _host.ConfirmClearHistoryAsync())
        {
            await _history.ClearAsync();
            await LoadRecentAsync();
        }
    }

    /// <summary>
    /// «Найти» on the keyboard: remembers the query and hides the keyboard.
    /// </summary>
    /// <returns>
    /// A task that completes after the query was remembered.
    /// </returns>
    public async Task SubmitAsync()
    {
        _host.HideKeyboard();
        if (InOnline)
        {
            await FindOnlineAsync(SearchTrigger.Find, remember: true);
        }
        else if (Link is null)
        {
            await RememberAsync(null, 0, null);
        }
    }

    /// <summary>
    /// Opens the page of a found object and remembers the query and the object.
    /// </summary>
    /// <param name="kind">
    /// Type of the object.
    /// </param>
    /// <param name="item">
    /// The object: a <see cref="SearchArtist"/>, <see cref="SearchAlbum"/>, <see cref="SearchPlaylist"/> or <see cref="SearchFolder"/>.
    /// </param>
    /// <returns>
    /// A task that completes after the history was written.
    /// </returns>
    public async Task OpenAsync(SearchKind kind, object item)
    {
        var (target, id, path, _) = Describe(kind, item);
        _host.HideKeyboard();
        _host.Open(target);
        await RememberAsync(kind, id, path);
    }

    /// <summary>
    /// Opens a recently opened object again.
    /// </summary>
    /// <param name="recent">
    /// The object.
    /// </param>
    /// <returns>
    /// A task that completes after the history was written.
    /// </returns>
    public async Task OpenRecentAsync(RecentObject recent)
    {
        _host.HideKeyboard();
        _host.Open(Target(recent.Kind, recent.Id, recent.Path));
        await _history.RecordObjectAsync(recent.Kind, recent.Id, recent.Path);
    }

    /// <summary>
    /// Opens the page of a genre.
    /// </summary>
    /// <param name="genre">
    /// The genre.
    /// </param>
    public void OpenGenre(SearchGenre genre)
    {
        _host.HideKeyboard();
        _host.Open(new GenreRef(genre.Name));
    }

    /// <summary>
    /// «Играть» of the best result.
    /// </summary>
    /// <returns>
    /// A task that completes after playback was asked to start and the history was written.
    /// </returns>
    public async Task PlayBestAsync()
    {
        if (Results?.Best is not { } best)
        {
            return;
        }

        if (best.Item is SearchTrack track)
        {
            await PlayTrackAsync(track, [track]);
            return;
        }

        var (target, id, path, title) = Describe(best.Kind, best.Item);
        await _host.PlayAsync(target, title);
        await RememberAsync(best.Kind, id, path);
    }

    /// <summary>
    /// Starts the found tracks in the order of the results from the one that was touched.
    /// </summary>
    /// <param name="track">
    /// The touched track.
    /// </param>
    /// <param name="shown">
    /// The tracks of the list the owner sees.
    /// </param>
    /// <returns>
    /// A task that completes after playback was asked to start and the history was written.
    /// </returns>
    public async Task PlayTrackAsync(SearchTrack track, IReadOnlyList<SearchTrack> shown)
    {
        if (track.IsMissing)
        {
            _host.ShowMessage(Strings.FileMissing);
            return;
        }

        var playable = shown.Where(t => !t.IsMissing).ToList();
        var index = playable.FindIndex(t => t.Id == track.Id);
        if (index < 0)
        {
            return;
        }

        _host.HideKeyboard();
        await _playback.PlayContext(new QueueContext(
            new QueueSource(PlaybackSurfaces.Search, ShownQuery.Trim(), SearchTexts.PlayingFrom(ShownQuery)),
            playable.Select(t => t.Id).ToList(), index, OriginSurface: PlaybackSurfaces.Search));
        await RememberAsync(null, 0, null);
    }

    /// <summary>
    /// «Играть с этой строки» of a result of «В текстах»: the track starts at the time mark of the found line when its lyrics are
    /// synchronized, and from the beginning when they are plain. A track whose file is missing does not start.
    /// </summary>
    /// <param name="hit">
    /// The result.
    /// </param>
    /// <returns>
    /// A task that completes after playback was asked to start and the history was written.
    /// </returns>
    public async Task PlayFromLineAsync(SearchLyricsHit hit)
    {
        if (hit.Track.IsMissing)
        {
            _host.ShowMessage(Strings.FileMissing);
            return;
        }

        _host.HideKeyboard();

        // The position goes with the queue: a seek sent after it is lost when the previous queue had played to its end.
        await _playback.PlayContext(new QueueContext(
            new QueueSource(PlaybackSurfaces.Search, ShownQuery.Trim(), SearchTexts.PlayingFrom(ShownQuery)),
            [hit.Track.Id], 0, StartPositionMs: Math.Max(0, hit.TimeMs ?? 0), OriginSurface: PlaybackSurfaces.Search));

        await RememberAsync(null, 0, null);
    }

    /// <summary>
    /// A touch on a result of «В текстах»: the lyrics screen of the track, scrolled to the found line. A track whose file is
    /// missing shows its menu («Найти файл», «Убрать») instead.
    /// </summary>
    /// <param name="hit">
    /// The result.
    /// </param>
    /// <returns>
    /// A task that completes after the history was written.
    /// </returns>
    public async Task OpenLyricsAsync(SearchLyricsHit hit)
    {
        if (hit.Track.IsMissing)
        {
            _host.ShowTrackMenu(hit.Track.Id);
            return;
        }

        _host.HideKeyboard();
        _host.Open(new TrackLyricsRef(hit.Track.Id, hit.LineIndex));
        await RememberAsync(null, 0, null);
    }

    /// <summary>
    /// «Найти "..." в сети» of the empty chip «Тексты».
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the search of the sources was opened.
    /// </returns>
    public bool FindInNetwork() => _host.FindInNetwork();

    /// <summary>
    /// Plays a track of the collection that a found card is already in.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <returns>
    /// A task that completes after playback was asked to start.
    /// </returns>
    public Task PlayOwnedAsync(long trackId)
    {
        _host.HideKeyboard();
        return _playback.PlayContext(new QueueContext(
            new QueueSource(PlaybackSurfaces.Search, ShownQuery.Trim(), SearchTexts.PlayingFrom(ShownQuery)), [trackId], 0, OriginSurface: PlaybackSurfaces.Search));
    }

    /// <summary>
    /// Opens the menu of a track.
    /// </summary>
    /// <param name="track">
    /// The track.
    /// </param>
    public void ShowTrackMenu(SearchTrack track) => _host.ShowTrackMenu(track.Id);

    /// <summary>
    /// Adds a track to the end of the queue (swipe of its row).
    /// </summary>
    /// <param name="track">
    /// The track.
    /// </param>
    /// <returns>
    /// A task that completes after the track was added.
    /// </returns>
    public Task AddToEndAsync(SearchTrack track) => _host.AddToEndAsync(track.Id);

    /// <summary>
    /// Starts «Добавить файлы» from the state of an empty collection.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the import was started.
    /// </returns>
    public bool AddFiles() => _host.AddFiles();

    /// <summary>
    /// Touch of the microphone: listens on the phone and puts what was said into the field.
    /// </summary>
    /// <returns>
    /// A task that completes when the attempt ended.
    /// </returns>
    public async Task ListenAsync()
    {
        if (_speech is null)
        {
            return;
        }

        // The attempt is owned from the first touch: a second touch before the recogniser is ready stops it instead of starting another.
        if (_voiceCancellation is { } running)
        {
            await running.CancelAsync();
            return;
        }

        var cancellation = _voiceCancellation = new CancellationTokenSource();
        SpeechOutcome outcome;
        try
        {
            outcome = await _speech.ListenAsync(TextFormat.Current.Culture.Name, () => UiThread.Run(() => IsListening = _voiceCancellation == cancellation && !cancellation.IsCancellationRequested), cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            outcome = new SpeechOutcome(SpeechResult.NothingHeard);
        }
        finally
        {
            IsListening = false;
            _voiceCancellation = null;
        }

        var stopped = cancellation.IsCancellationRequested;
        cancellation.Dispose();
        if (stopped)
        {
            return;
        }

        switch (outcome.Result)
        {
            case SpeechResult.Recognized when !string.IsNullOrWhiteSpace(outcome.Text):
                ClearMusicLink();
                ReplaceQuery(outcome.Text.Trim());
                if (InOnline)
                {
                    // A spoken query is sent by «Найти» only.
                    UnsentOnline();
                }
                else
                {
                    await SearchAsync();
                }

                break;
            case SpeechResult.NoPermission:
                _host.ShowMessage(SearchTexts.NoMicrophone);
                FocusRequested?.Invoke(false);
                break;
            case SpeechResult.Unavailable:
                _host.ShowMessage(SearchTexts.VoiceUnavailable);
                FocusRequested?.Invoke(false);
                break;
            default:
                _host.ShowMessage(SearchTexts.NothingHeard);
                break;
        }
    }

    /// <summary>
    /// Stops listening (the screen or the app left the foreground).
    /// </summary>
    public void CancelVoice() => _voiceCancellation?.Cancel();

    /// <summary>
    /// Loads the next page of the list under a type chip.
    /// </summary>
    /// <returns>
    /// A task that completes when the page was added.
    /// </returns>
    public async Task LoadMoreAsync()
    {
        var shown = Results;
        if (_loadingMore || shown is null || State != SearchScreenState.Results || shown.Chip == SearchChip.All || !HasMore(shown))
        {
            return;
        }

        _loadingMore = true;
        if (_wanted.Query == shown.Query && _wanted.Chip == shown.Chip)
        {
            _wanted.Count = Math.Max(_wanted.Count, Loaded(shown) + SearchTuning.ChipPage);
        }

        try
        {
            while (true)
            {
                var page = await _service.QueryAsync(shown.Query, shown.Chip, default, Loaded(shown));
                if (ReferenceEquals(Results, shown))
                {
                    Results = shown.Append(page);
                    return;
                }

                // A refresh ended meanwhile. It has read this page too, unless it was already done when the page was asked for.
                if (Results is not { } fresh || fresh.Query != shown.Query || fresh.Chip != shown.Chip || Loaded(fresh) > Loaded(shown) || !HasMore(fresh))
                {
                    return;
                }

                shown = fresh;
            }
        }
        catch (SearchFailedException exception)
        {
            _logger.LogWarning(exception, "The next page of the results could not be loaded.");
        }
        finally
        {
            _loadingMore = false;
        }
    }

    /// <summary>
    /// <see langword="true"/> when the list under the selected chip goes on beyond what is loaded.
    /// </summary>
    /// <param name="results">
    /// The results.
    /// </param>
    /// <returns>
    /// Whether more can be loaded.
    /// </returns>
    public static bool HasMore(SearchResults results) => results.Chip switch
    {
        SearchChip.Artists => results.MoreArtists,
        SearchChip.Albums => results.MoreAlbums,
        SearchChip.Tracks => results.MoreTracks,
        SearchChip.Playlists => results.MorePlaylists,
        SearchChip.Folders => results.MoreFolders,
        SearchChip.Lyrics => results.MoreLyrics,
        _ => false,
    };

    private static int Loaded(SearchResults results) => results.Chip switch
    {
        SearchChip.Artists => results.Artists.Count,
        SearchChip.Albums => results.Albums.Count,
        SearchChip.Tracks => results.Tracks.Count,
        SearchChip.Playlists => results.Playlists.Count,
        SearchChip.Lyrics => results.Lyrics.Count,
        _ => results.Folders.Count,
    };

    /// <summary>
    /// Reads the recent lists and the genres (when the tab is shown).
    /// </summary>
    /// <returns>
    /// A task that completes when the lists are read.
    /// </returns>
    public async Task RefreshAsync()
    {
        await LoadRecentAsync();
        if (!InOnline && Query.Length > 0 && (State == SearchScreenState.IndexingEmpty || IsPartial))
        {
            await SearchAsync();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _disposed = true;
        _index.Changed -= OnIndexChanged;
        _history.Changed -= OnHistoryChanged;
        _host.LibraryChanged -= OnLibraryChanged;
        _searchCancellation?.Cancel();
        _voiceCancellation?.Cancel();
        DisposeOnline();
    }

    private void ReplaceQuery(string text)
    {
        _searchIntent = null;
        Query = text;
        ScrollOffset = 0;
        QueryReplaced?.Invoke(text);
    }

    // One reading at a time: a change that comes while the lists are read has them read once more.
    private Task LoadRecentAsync()
    {
        if (_recentLoading is { IsCompleted: false } running)
        {
            _recentAgain = true;
            return running;
        }

        return _recentLoading = LoadAsync();

        async Task LoadAsync()
        {
            do
            {
                _recentAgain = false;
                await ReadRecentAsync();
            }
            while (_recentAgain);
        }
    }

    private async Task ReadRecentAsync()
    {
        try
        {
            // A scan changes the library several times a second, and a new list builds the page anew: a row under the finger would lose
            // its press. A list that reads the same keeps its rows.
            var queries = await _history.QueriesAsync();
            if (!queries.SequenceEqual(RecentQueries))
            {
                RecentQueries = queries;
            }

            var objects = await _history.ObjectsAsync();
            if (!objects.SequenceEqual(RecentObjects))
            {
                RecentObjects = objects;
            }

            var genres = await _history.GenresAsync();
            if (!SameGenres(genres, Genres))
            {
                Genres = genres;
            }
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            _logger.LogWarning(exception, "The recent lists of the search could not be read.");
        }
    }

    private static bool SameGenres(IReadOnlyList<SearchGenre> first, IReadOnlyList<SearchGenre> second) =>
        first.Count == second.Count
        && first.Zip(second).All(pair => pair.First.Name == pair.Second.Name && pair.First.Tracks == pair.Second.Tracks
            && pair.First.Covers.SequenceEqual(pair.Second.Covers));

    private async Task SearchAsync()
    {
        _searchCancellation?.Cancel();
        var cancellation = _searchCancellation = new CancellationTokenSource();
        var query = Query;
        Link = DownloadLinks.Extract(query).FirstOrDefault();
        if (Link?.Music is { } music)
            Music = new(music, MusicLinkStatus.Waiting);
        if (Link is not null)
        {
            Results = null;
            IsPartial = false;
            ShowSkeleton = false;
            State = SearchScreenState.Link;
            OnPropertyChanged(nameof(Link));
            return;
        }
        if (string.IsNullOrWhiteSpace(query) || QueryPlanner.Plan(query).IsEmpty)
        {
            Results = null;
            IsPartial = false;
            ShowSkeleton = false;
            State = SearchScreenState.Recent;
            await LoadRecentAsync();
            return;
        }

        // The same list read again after a change of the library: the pages the owner scrolled through come back with it.
        var chip = _collectionChip;
        var loaded = Results is { } shown && shown.Query == query && shown.Chip == chip && chip != SearchChip.All ? Loaded(shown) : 0;
        // An index that is built again answers with nothing for a while: the list is as long as before when it is ready.
        var kept = _wanted.Query == query && _wanted.Chip == chip && (loaded > 0 || Results is { IndexBuilding: true });
        _wanted = (query, chip, kept ? Math.Max(_wanted.Count, loaded) : loaded);
        _searchRunning = cancellation;
        _refreshWaits = false;
        try
        {
            var results = await _loading.RunAsync(ReadAsync(), show => ShowSkeleton = show, cancellation.Token);
            if (cancellation.IsCancellationRequested || !_service.IsLatest(results.Sequence))
            {
                return;
            }

            Apply(results);
        }
        catch (OperationCanceledException)
        {
            // A newer request replaced this one.
        }
        catch (Exception exception) when (!cancellation.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "The search failed.");
            ShowSkeleton = false;
            State = SearchScreenState.Error;
        }
        finally
        {
            if (_searchRunning == cancellation)
            {
                _searchRunning = null;
                if (_refreshWaits)
                {
                    _refreshWaits = false;
                    ScheduleRefresh();
                }
            }
        }

        // The owner may ask for the next page while the list is read again: the list then grows by it, not back to what it was.
        async Task<SearchResults> ReadAsync()
        {
            while (true)
            {
                var asked = _wanted.Count;
                var results = await _service.QueryAsync(query, chip, cancellation.Token, count: asked);
                if (cancellation.IsCancellationRequested || _wanted.Count <= Math.Max(asked, Loaded(results)) || !HasMore(results))
                {
                    return results;
                }
            }
        }
    }

    private void Apply(SearchResults results)
    {
        IndexProgress = results.IndexProgress;
        IsPartial = results.IndexBuilding && !results.IsEmpty;
        if (results.IndexBuilding)
        {
            // The index was building when this answer was made, so its end must refresh the screen.
            _wasBuilding = true;
        }

        Results = results;
        State = results.CollectionEmpty && !results.IndexBuilding ? SearchScreenState.CollectionEmpty
            : results.IsEmpty ? results.IndexBuilding ? SearchScreenState.IndexingEmpty : SearchScreenState.NothingFound
            : SearchScreenState.Results;
    }

    private async Task RememberAsync(SearchKind? kind = null, long id = 0, string? path = null, string? query = null)
    {
        try
        {
            await _history.RecordQueryAsync(query ?? ShownQuery);
            if (kind is { } opened)
            {
                await _history.RecordObjectAsync(opened, id, path);
            }
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            _logger.LogWarning(exception, "The search history could not be written.");
        }
    }

    private static NavRef Target(SearchKind kind, long id, string? path) => kind switch
    {
        SearchKind.Artist => new ArtistRef(id),
        SearchKind.Album => new AlbumRef(id),
        SearchKind.Playlist => new PlaylistRef(id),
        _ => new FolderRef(path ?? ""),
    };

    private static (NavRef Target, long Id, string? Path, string Title) Describe(SearchKind kind, object item) => item switch
    {
        SearchArtist a => (new ArtistRef(a.Id), a.Id, null, a.Name),
        SearchAlbum a => (new AlbumRef(a.Id), a.Id, null, a.Title),
        SearchPlaylist p => (new PlaylistRef(p.Id), p.Id, null, p.Name),
        SearchFolder f => (new FolderRef(f.Path), f.Id, f.Path, f.Name),
        _ => throw new ArgumentException("Not an object that has a page: " + kind, nameof(item)),
    };

    private void OnIndexChanged(object? sender, EventArgs e) => UiThread.Run(() =>
    {
        var state = _index.Current;
        if (state.IsBuilding)
        {
            IndexProgress = state.Progress;
        }

        var finished = _wasBuilding && !state.IsBuilding;
        _wasBuilding = state.IsBuilding;
        if (finished)
        {
            Refresh();
        }
        else if (state.IsBuilding)
        {
            // Tracks indexed by the next batches show up while the build runs.
            ScheduleRefresh();
        }
    });

    private void OnLibraryChanged() => UiThread.Run(ScheduleRefresh);

    // Several changes arrive together (a scan, a rebuild batch): the screen is refreshed once per 300 ms at most.
    private void ScheduleRefresh()
    {
        if (_refreshScheduled)
        {
            return;
        }

        _refreshScheduled = true;
        _ = Task.Delay(TimeSpan.FromMilliseconds(300), _clock).ContinueWith(
            _ => UiThread.Run(() =>
            {
                _refreshScheduled = false;
                Refresh();
            }),
            TaskScheduler.Default);
    }

    // Shows the current state of the library: the results of the shown query, or the recent lists and genres.
    private void Refresh()
    {
        if (_disposed)
        {
            return;
        }

        if (InOnline)
        {
            _ = LoadRecentAsync();
        }
        else if (_searchRunning is not null)
        {
            _refreshWaits = true;
        }
        else if (Query.Length > 0 && State is not SearchScreenState.Recent)
        {
            _ = SearchAsync();
        }
        else
        {
            _ = LoadRecentAsync();
        }
    }

    private void OnHistoryChanged() => UiThread.Run(() =>
    {
        if (State == SearchScreenState.Recent)
        {
            _ = LoadRecentAsync();
        }
    });
}
