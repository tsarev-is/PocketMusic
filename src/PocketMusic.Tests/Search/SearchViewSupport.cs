using Microsoft.Extensions.Logging.Abstractions;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Index;
using PocketMusic.Core.Search.Online;
using PocketMusic.Player;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Search;

/// <summary>
/// The host of the search screen over the test shell: pages open in the real stack, everything else is recorded.
/// </summary>
internal sealed class TestSearchHost(ShellHarness harness) : ISearchHost
{
    public List<NavRef> Opened { get; } = [];
    public List<long> AlbumMenus { get; } = [];

    public List<(NavRef Target, string Title)> Played { get; } = [];

    public List<string> Messages { get; } = [];

    public bool Confirm { get; set; }

    public int KeyboardHidden { get; private set; }

    public int FilesAdded { get; private set; }

    public event Action? LibraryChanged;

    public void RaiseLibraryChanged() => LibraryChanged?.Invoke();

    public Core.Acquisition.Discography.DiscographyEdition? Edition { get; set; }
    public TaskCompletionSource? EditionGate { get; set; }
    public Exception? EditionFailure { get; set; }
    public CancellationToken EditionToken { get; private set; }

    public Core.Metadata.Outbound.OutboundIntent? EditionIntent { get; private set; }

    public async Task<Core.Acquisition.Discography.DiscographyEdition?> ReadEditionAsync(NetworkAlbumRef album, CancellationToken token)
    {
        EditionToken = token;
        EditionIntent = Core.Metadata.Outbound.OutboundIntent.ArtistDiscography;
        if (EditionGate is { } gate)
            await gate.Task.WaitAsync(token);
        if (EditionFailure is { } failure)
            throw failure;
        return Edition;
    }

    public void Open(NavRef target)
    {
        Opened.Add(target);
        harness.Navigator.Open(target);
    }

    /// <summary>
    /// Gets or sets the screens the host says it has no page for.
    /// </summary>
    public HashSet<Type> Missing { get; } = [];

    public bool CanOpen(NavRef target) => !Missing.Contains(target.GetType());

    public Task PlayAsync(NavRef target, string title)
    {
        Played.Add((target, title));
        return Task.CompletedTask;
    }

    public void ShowTrackMenu(long trackId) => harness.Menu.Show(trackId, PocketMusic.Player.TrackMenuContext.Search);

    public void ShowAlbumMenu(long releaseId) => AlbumMenus.Add(releaseId);

    public Task AddToEndAsync(long trackId) => harness.Playback.AddToEnd([trackId]);

    public ITrackInfoSource? TrackArtwork { get; set; }

    public Func<string?, Bitmap?> Cover { get; set; } = _ => null;

    public Task<Bitmap?> LoadCoverAsync(string? cover, int size) =>
        TrackArtwork?.LoadCoverAsync(cover, size) ?? Task.FromResult(Cover(cover));

    public async Task<string?> TrackArtworkHashAsync(long trackId) =>
        TrackArtwork is null ? null : (await TrackArtwork.GetTracksAsync([trackId])).GetValueOrDefault(trackId)?.ArtworkHash;

    public Func<string, string, OutboundIntent?, CancellationToken, Task<string?>>? AlbumCover { get; set; }

    public Task<string?> FindAlbumCoverAsync(string artist, string album, OutboundIntent? artworkIntent, CancellationToken token) =>
        AlbumCover?.Invoke(artist, album, artworkIntent, token) ?? Task.FromResult<string?>(null);

    public Func<long, Bitmap?> PlaylistArt { get; set; } = _ => null;

    public List<long> PlaylistArtRequests { get; } = [];

    public IReadOnlyList<string>? PlaylistArtCovers { get; private set; }

    public Task<Bitmap?> LoadPlaylistArtAsync(long playlistId, int size, IReadOnlyList<string>? covers = null)
    {
        PlaylistArtCovers = covers;
        PlaylistArtRequests.Add(playlistId);
        return Task.FromResult(PlaylistArt(playlistId));
    }

    public void ShowMessage(string text) => Messages.Add(text);

    public Task<bool> ConfirmClearHistoryAsync() => Task.FromResult(Confirm);

    public void HideKeyboard()
    {
        KeyboardHidden++;
        harness.Shell.Surface?.HideKeyboard();
    }

    public bool AddFiles()
    {
        FilesAdded++;
        return true;
    }

    public int NetworkSearches { get; private set; }

    public bool FindInNetwork()
    {
        NetworkSearches++;
        return true;
    }
}

internal sealed class FakeSpeech : ISpeechInput
{
    public SpeechOutcome Outcome { get; set; } = new(SpeechResult.NothingHeard);

    public bool Listening { get; set; } = true;

    /// <summary>
    /// Says that the recogniser is ready; a test calls it late.
    /// </summary>
    public Action? Ready { get; private set; }

    public CancellationToken LastToken { get; private set; }

    public TaskCompletionSource<bool>? Hold { get; set; }

    public int Calls { get; private set; }

    public async Task<SpeechOutcome> ListenAsync(string language, Action listening, CancellationToken cancellationToken = default)
    {
        Calls++;
        LastToken = cancellationToken;
        Ready = listening;
        if (Listening)
        {
            listening();
        }

        if (Hold is { } hold)
        {
            await hold.Task.WaitAsync(cancellationToken);
        }

        return Outcome;
    }
}

internal sealed class FakeIndexStatus : ISearchIndexStatus
{
    public SearchIndexState Current { get; set; } = SearchIndexState.Ready;

    public int Recoveries { get; private set; }

    public int Resumes { get; private set; }

    public void RequestResume() => Resumes++;

    public event EventHandler? Changed;

    public void Raise() => Changed?.Invoke(this, EventArgs.Empty);

    public void RequestRecovery() => Recoveries++;
}

/// <summary>
/// A search service whose answers the test controls.
/// </summary>
internal sealed class ControlledSearch(LibraryDatabase database, ISearchIndexStatus index) : SearchService(database, index, NullLogger<SearchService>.Instance)
{
    public TaskCompletionSource<bool>? Gate { get; set; }

    public bool Fail { get; set; }

    /// <summary>
    /// Every request: where its list starts and how many rows it wants again.
    /// </summary>
    public List<(int Offset, int Count)> Calls { get; } = [];

    /// <summary>
    /// Holds the answer of one request (by its offset), after the rows were read.
    /// </summary>
    public Func<int, Task?>? Hold { get; set; }

    public override async Task<SearchResults> QueryAsync(string text, SearchChip chip, CancellationToken cancellationToken = default, int offset = 0, int count = 0)
    {
        Calls.Add((offset, count));
        if (Hold?.Invoke(offset) is { } held)
        {
            var read = await base.QueryAsync(text, chip, cancellationToken, offset, count);
            await held;
            return read;
        }

        var results = base.QueryAsync(text, chip, cancellationToken, offset, count);
        if (Gate is { } gate)
        {
            await gate.Task;
        }

        if (Fail)
        {
            throw new SearchFailedException(new InvalidOperationException("test"));
        }

        return await results;
    }
}

internal sealed record SearchRig(ShellHarness Harness, SearchViewModel Model, TestSearchHost Host, SearchHistory History, ControlledSearch Search, FakeIndexStatus Index, FakeSpeech Speech)
{
    public SearchView View => (SearchView)Harness.Shell.SelectedTab.Stack.Top.GetOrCreateView();

    public static SearchRig Start(bool golden = true, double scale = 1, bool speech = true, Action<TempLibrary>? arrange = null, Downloads.ILinkIntake? links = null,
        Action<ShellHarness, TabRootRegistry>? configureRoots = null, Func<TempLibrary, OnlineSearch>? online = null,
        PocketMusic.Core.Platform.IAppSettings? settings = null, Func<TempLibrary, SearchSessionStore>? session = null,
        Func<ShellHarness, NetworkSearchActions>? network = null, PocketMusic.Core.Platform.IAccessibilityAnnouncer? announcer = null,
        PocketMusic.Core.Sources.Links.IMusicLinkResolver? resolver = null, ThemeVariant? theme = null, Func<string?, Bitmap?>? cover = null)
    {
        SearchViewModel? model = null;
        TestSearchHost? host = null;
        SearchHistory? history = null;
        ControlledSearch? search = null;
        var index = new FakeIndexStatus();
        var voice = new FakeSpeech();
        var harness = ShellHarness.Create(tracks: 400, fontScale: scale, theme: theme, configureRoots: (h, roots) =>
        {
            if (golden)
            {
                Task.Run(() => GoldenCollection.LoadAsync(h.Library)).GetAwaiter().GetResult();
            }

            arrange?.Invoke(h.Library);
            host = new TestSearchHost(h);
            if (cover is not null) host.Cover = cover;
            history = new SearchHistory(h.Library.Writer, h.Library.Database, h.Library.Time);
            search = new ControlledSearch(h.Library.Database, index);
            model = new SearchViewModel(search, history, host, h.Playback, index, h.Playback.Clock, speech ? voice : null, links: links,
                online: online?.Invoke(h.Library), settings: settings, session: session?.Invoke(h.Library), network: network?.Invoke(h), announcer: announcer, resolver: resolver);
            SearchPages.Root(roots, model);
            configureRoots?.Invoke(h, roots);
        });
        harness.Shell.SelectTab(TabId.Search);
        harness.View.FinishTransitions();
        harness.Pump();
        return new SearchRig(harness, model!, host!, history!, search!, index, voice);
    }
}
