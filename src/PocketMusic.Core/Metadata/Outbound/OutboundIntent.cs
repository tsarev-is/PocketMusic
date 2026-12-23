namespace PocketMusic.Core.Metadata.Outbound;

/// <summary>
/// A request label contains only its purpose and network constraint. Feature code creates it at the
/// action that owns the request and carries it through retries or continuation of a selected download.
/// </summary>
public sealed class OutboundIntent
{
    private static readonly AsyncLocal<AutomaticWork?> s_automatic = new();
    private static readonly AsyncLocal<OutboundIntent?> s_searchReads = new();

    internal OutboundIntent(OutboundOperation operation, bool wifiOnly = false, bool automatic = false)
    {
        Operation = operation;
        WifiOnly = wifiOnly;
        Automatic = automatic;
    }

    /// <summary>
    /// The purpose recorded in the journal.
    /// </summary>
    public OutboundOperation Operation { get; }

    /// <summary>
    /// Whether dispatch requires a Wi-Fi connection.
    /// </summary>
    public bool WifiOnly { get; }

    internal bool Automatic { get; }

    /// <summary>
    /// Whether dispatch requires a network without a tariff, whatever its transport.
    /// </summary>
    internal bool TariffFreeOnly { get; init; }

    internal Func<bool>? MayDispatch { get; set; }

    /// <summary>
    /// Tells whether the work may still ask a service: one that limited the rate is left alone. <see langword="null"/> asks every one.
    /// </summary>
    internal Func<OutboundProvider, bool>? MayAsk { get; set; }

    /// <summary>
    /// Hears that a service limits the rate of the requests, with the wait it asked for.
    /// </summary>
    internal Action<OutboundProvider, TimeSpan?>? Limited { get; set; }

    /// <summary>
    /// Keeps the pace of work without a press: every request and every process waits here for the turn of its source.
    /// </summary>
    internal Func<OutboundProvider, CancellationToken, Task>? Pace { get; set; }

    /// <summary>
    /// Whether the requests wait for the pace of their source. Such work repeats nothing by itself within one look-up: the next night does.
    /// </summary>
    internal bool IsPaced => Pace is not null;

    // The turns taken before the time of a request began to run.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<OutboundProvider, int> _turns = new();

    /// <summary>
    /// Takes the turn of the next request to a source ahead, before the time of the request begins to run.
    /// </summary>
    internal async Task WaitForTurnAsync(OutboundProvider provider, CancellationToken token)
    {
        if (Pace is not { } pace)
            return;
        await pace(provider, token).ConfigureAwait(false);
        _turns.AddOrUpdate(SourceOf(provider), 1, (_, taken) => taken + 1);
    }

    /// <summary>
    /// The time the requests may spend in all on the pauses of a service that asks to slow down; <see langword="null"/> keeps every pause.
    /// </summary>
    internal RepeatAllowance? Repeats { get; private set; }

    /// <summary>
    /// Whether the owner waits for the answer: the address of a track they started to play. Such a request goes first in the queue of its
    /// source (<see cref="OutboundTurns"/>).
    /// </summary>
    internal bool Interactive { get; init; }

    /// <summary>
    /// Whether the request finds the address of a track for the ready stock by its schedule. Nothing plays then and the app is not on the
    /// screen, so its extraction may take the resident extractor, whose V8 solves in seconds what costs QuickJS a minute in the background; the
    /// owner who comes back ends the stock and finds the extractor free. A run the owner started goes on beside an open app and leaves it alone.
    /// </summary>
    internal bool ForStock { get; init; }

    /// <summary>
    /// Whether the request has minutes: V8 may take longer, and QuickJS still has its time after it.
    /// </summary>
    internal bool Patient { get; init; }

    /// <summary>
    /// Whether the request belongs to work without a press of the owner: automatic work, paced work or work that waits while music plays.
    /// Its requests wait while an interactive request of the same source runs.
    /// </summary>
    internal bool IsBackground => !Interactive && (Automatic || ForStock || IsPaced || MayDispatch is not null || CurrentAutomatic is not null);

    /// <summary>
    /// Hears the stages of the requests for the measurement of the start of a network track: the turn and the start of the extraction.
    /// </summary>
    internal Action<NetworkTracks.NetworkStartStage>? Timeline { get; init; }

    /// <summary>
    /// Hears that the extractor has the request: its process has started, or the resident one has taken the command. A request that waits
    /// before it has done nothing worth keeping.
    /// </summary>
    internal Action? Launched { get; init; }

    /// <summary>
    /// The turn of a request or a process that leaves now: one taken ahead, or the next one of the source. An interactive request takes it at
    /// once; a background one waits for the pace of its work and then for the interactive requests of its source.
    /// </summary>
    /// <param name="turns">
    /// The queue of the sources.
    /// </param>
    /// <param name="provider">
    /// The source.
    /// </param>
    /// <param name="token">
    /// Gives up waiting.
    /// </param>
    /// <returns>
    /// The turn, held while the request or the process runs.
    /// </returns>
    internal async Task<IDisposable?> TakeTurnAsync(OutboundTurns turns, OutboundProvider provider, CancellationToken token)
    {
        if (Interactive)
        {
            var turn = turns.EnterInteractive(provider);
            Timeline?.Invoke(NetworkTracks.NetworkStartStage.Turn);
            return turn;
        }

        await TakePaceAsync(provider, token).ConfigureAwait(false);
        if (IsBackground)
            await turns.WaitForInteractiveAsync(provider, token).ConfigureAwait(false);
        Timeline?.Invoke(NetworkTracks.NetworkStartStage.Turn);
        return null;
    }

    private async Task TakePaceAsync(OutboundProvider provider, CancellationToken token)
    {
        if (Pace is not { } pace)
            return;
        var source = SourceOf(provider);
        while (_turns.TryGetValue(source, out var taken) && taken > 0)
        {
            if (_turns.TryUpdate(source, taken - 1, taken))
                return;
        }

        await pace(provider, token).ConfigureAwait(false);
    }

    // Both hosts of YouTube are one source.
    internal static OutboundProvider SourceOf(OutboundProvider provider) =>
        provider == OutboundProvider.YouTube ? OutboundProvider.YouTubeMusic : provider;

    /// <summary>
    /// Runs right before every request of the operation goes out, repeats and redirects included: it counts them, and throws to keep one back.
    /// </summary>
    internal Func<Uri, CancellationToken, Task>? BeforeRequest { get; init; }

    internal CancellationToken OwnerCancellation { get; set; }

    internal long? GrantEpoch { get; init; }

    internal Guid RunId { get; init; } = Guid.NewGuid();

    /// <summary>
    /// The initial host of a radio stream or podcast operation, shown in its journal row.
    /// </summary>
    internal string? StreamHost { get; init; }

    /// <summary>
    /// What exactly went out, for the journal: the ID of a network track, or the name of an artist outside the collection.
    /// </summary>
    internal string? Subject { get; init; }

    internal Uri? PodcastAddress { get; init; }
    internal OutboundIntent? AdditionalGrant { get; init; }
    internal bool Cover { get; init; }

    /// <summary>
    /// Whether the podcast is a channel or a playlist of YouTube: its requests go to YouTube and nowhere else, and need YouTube switched on.
    /// </summary>
    internal bool Videos { get; init; }

    internal OutboundIntent ForPodcastCover(Uri address) => ForPodcast(address, cover: true);

    /// <summary>
    /// The same operation for another feed of the same podcast.
    /// </summary>
    /// <param name="address">
    /// The address of the feed.
    /// </param>
    /// <returns>
    /// The label.
    /// </returns>
    internal OutboundIntent ForPodcastFeed(Uri address) => ForPodcast(address, cover: false);

    private OutboundIntent ForPodcast(Uri address, bool cover) =>
        new(Operation, WifiOnly, Automatic)
        {
            PodcastAddress = address, StreamHost = StreamHost, Cover = cover, Videos = Videos, Interactive = Interactive,
            GrantEpoch = GrantEpoch, AdditionalGrant = AdditionalGrant,
            OwnerCancellation = OwnerCancellation, MayDispatch = MayDispatch,
            TariffFreeOnly = TariffFreeOnly, RunId = RunId,
        };

    /// <summary>
    /// The same consent and the same row of the journal for the stream of one station.
    /// </summary>
    /// <param name="host">
    /// The name of the station server.
    /// </param>
    /// <returns>
    /// The label of the requests of the stream.
    /// </returns>
    internal OutboundIntent ForStream(string host) => new(OutboundOperation.RadioStream, WifiOnly)
    {
        GrantEpoch = GrantEpoch,
        TariffFreeOnly = TariffFreeOnly,
        OwnerCancellation = OwnerCancellation,
        MayDispatch = MayDispatch,
        RunId = RunId,
        StreamHost = host,
    };

    internal OutboundIntent ForCoverAlbum() => new(Operation, WifiOnly)
    {
        GrantEpoch = GrantEpoch,
        TariffFreeOnly = TariffFreeOnly,
        OwnerCancellation = OwnerCancellation,
        MayDispatch = MayDispatch,
    };

    // Album artwork uses the catalog's permissions and shares the search run in the journal.
    internal OutboundIntent? ForSearchAlbumArtwork() =>
        Operation is OutboundOperation.SourceSearch or OutboundOperation.RestoredSearchArtwork
            ? new(OutboundOperation.ArtistCatalog, WifiOnly, Automatic)
            {
                GrantEpoch = GrantEpoch, AdditionalGrant = AdditionalGrant, RunId = RunId,
                OwnerCancellation = OwnerCancellation, MayDispatch = MayDispatch, MayAsk = MayAsk,
                TariffFreeOnly = TariffFreeOnly, BeforeRequest = BeforeRequest,
            }
            : null;

    /// <summary>
    /// Returns an intent for an explicit network search trigger, or null when the event should stay local.
    /// </summary>
    public static OutboundIntent? Search(bool findAndDownload, SearchTrigger trigger, string text, TimeSpan idle = default)
    {
        if (!findAndDownload || string.IsNullOrWhiteSpace(text))
            return null;
        return trigger switch
        {
            SearchTrigger.Typed when text.Trim().Length >= 3 && idle >= TimeSpan.FromMilliseconds(500) => new(OutboundOperation.SourceSearch),
            SearchTrigger.Find or SearchTrigger.FindInNetwork or SearchTrigger.FindArtist or SearchTrigger.MusicLink => new(OutboundOperation.SourceSearch),
            _ => null,
        };
    }

    /// <summary>
    /// Load pictures for one restored search session from its saved image addresses.
    /// </summary>
    public static OutboundIntent RestoreSearchArtwork => new(OutboundOperation.RestoredSearchArtwork);

    /// <summary>
    /// One public description request for an owner-supplied link.
    /// </summary>
    internal static OutboundIntent ResolveMusicLink => new(OutboundOperation.MusicLinkResolve);

    /// <summary>
    /// Opening or retrying the selected artist's discography.
    /// </summary>
    public static OutboundIntent ArtistDiscography => CurrentAutomatic?.Intent ?? s_searchReads.Value?.ForSearchRead() ?? new(OutboundOperation.ArtistCatalog);

    /// <summary>
    /// Gets whether the current flow reads a catalog for a search of the owner (<see cref="BeginSearchReads"/>).
    /// </summary>
    public static bool InSearchReads => s_searchReads.Value is not null;

    /// <summary>
    /// Makes the catalog reads of the current flow part of a search of the owner until the scope is disposed: the tracklist and the
    /// cover of the album a shared link opens by itself go out and are journaled as that search, not as an artist catalog the owner
    /// opened.
    /// </summary>
    /// <param name="search">
    /// The intent of the search (<see cref="OutboundOperation.SourceSearch"/>); another operation leaves the reads as they are.
    /// </param>
    /// <returns>
    /// The scope; disposing it restores the previous state.
    /// </returns>
    public static IDisposable BeginSearchReads(OutboundIntent search)
    {
        var previous = s_searchReads.Value;
        s_searchReads.Value = search.Operation == OutboundOperation.SourceSearch ? search : previous;
        return new SearchReadsScope(previous);
    }

    private OutboundIntent ForSearchRead() => new(OutboundOperation.SourceSearch, WifiOnly, Automatic)
    {
        GrantEpoch = GrantEpoch, AdditionalGrant = AdditionalGrant, RunId = RunId,
        OwnerCancellation = OwnerCancellation, MayDispatch = MayDispatch, MayAsk = MayAsk, TariffFreeOnly = TariffFreeOnly,
    };

    private sealed class SearchReadsScope(OutboundIntent? previous) : IDisposable
    {
        public void Dispose() => s_searchReads.Value = previous;
    }

    /// <summary>
    /// An explicit request to find copies for the selection.
    /// </summary>
    public static OutboundIntent FindSelectedCopies => CurrentAutomatic?.Intent ?? new(OutboundOperation.CopyLookup);

    /// <summary>
    /// A user-selected download with its original network constraint.
    /// </summary>
    public static OutboundIntent SelectedDownload(bool wifiOnly) => new(OutboundOperation.Download, wifiOnly);

    /// <summary>
    /// The requests of <see cref="ArtistDiscography"/> an open screen waits for: in all they spend about four seconds on the pauses of a
    /// service that asks to slow down. The same requests of automatic work keep the long pauses.
    /// </summary>
    public static OutboundIntent OpenScreen
    {
        get
        {
            var intent = ArtistDiscography;
            if (CurrentAutomatic is null)
                intent.Repeats = new(ScreenRepeats);
            return intent;
        }
    }

    private static readonly TimeSpan ScreenRepeats = TimeSpan.FromSeconds(4);

    /// <summary>
    /// A preview the owner explicitly started, or the fragment of a candidate the night search hears under its own operation.
    /// </summary>
    public static OutboundIntent SelectedPreview => CurrentAutomatic?.Intent ?? new(OutboundOperation.Preview);

    /// <summary>
    /// Metadata enrichment for an imported file.
    /// </summary>
    public static OutboundIntent AfterImport => new(OutboundOperation.FileEnrichment);

    internal static OutboundIntent AutomaticEnrichment(Func<bool> mayDispatch, bool wifiOnly = false) =>
        new(OutboundOperation.FileEnrichment, wifiOnly) { MayDispatch = mayDispatch };

    /// <summary>
    /// Lyrics or credits of one track the owner asked for («Найти текст», «Загрузить кредиты»): the same operation as the enrichment
    /// after import, started by a tap; the owner waits, so it is not repeated for long.
    /// </summary>
    public static OutboundIntent TrackDetails => new(OutboundOperation.FileEnrichment) { Repeats = new(ScreenRepeats) };

    /// <summary>
    /// The daily batch of «Похожесть и новые релизы»: over Wi-Fi only, and not while music plays, so that the time of a request does not
    /// tell what is being listened to.
    /// </summary>
    internal static OutboundIntent Similarity(Func<bool> mayDispatch) =>
        new(OutboundOperation.ArtistSimilarity, wifiOnly: true) { MayDispatch = mayDispatch };

    /// <summary>
    /// The daily check of the new releases of the followed artists: on Wi-Fi only, and never while music plays.
    /// </summary>
    /// <param name="mayDispatch">
    /// Tells whether a request may go out now.
    /// </param>
    /// <returns>
    /// The intent of one check.
    /// </returns>
    internal static OutboundIntent NewReleases(Func<bool>? mayDispatch) =>
        new(OutboundOperation.NewReleases, wifiOnly: true) { MayDispatch = mayDispatch };

    /// <summary>
    /// The night search for the shelf «Можно скачать» and the fragments of what it found: on Wi-Fi only, and never while music plays.
    /// </summary>
    /// <param name="mayDispatch">
    /// Tells whether a request may go out now.
    /// </param>
    /// <param name="beforeRequest">
    /// Counts every request before it goes out.
    /// </param>
    /// <returns>
    /// The intent of one run.
    /// </returns>
    internal static OutboundIntent DiscoveryCandidates(Func<bool>? mayDispatch, Func<Uri, CancellationToken, Task>? beforeRequest = null, string? subject = null) =>
        new(OutboundOperation.DiscoveryCandidates, wifiOnly: true) { MayDispatch = mayDispatch, BeforeRequest = beforeRequest, Subject = subject };

    // «Поток трека из сети»: one intent for a track, so that finding its address, checking it, its stream and a second address are one line of the
    // journal; the line keeps the ID of the track and nothing else.
    // A request the player waits for goes first in the queue of the source; the stages of a start are heard by its measurement.
    internal static OutboundIntent NetworkTrack(string id, bool wifiOnly, Guid run, bool interactive = false, Action<NetworkTracks.NetworkStartStage>? timeline = null,
        Action? launched = null, bool forStock = false, bool patient = false) =>
        new(OutboundOperation.NetworkTrackStream, wifiOnly)
        {
            Subject = id[(id.IndexOf(':', StringComparison.Ordinal) + 1)..], RunId = run, Interactive = interactive, Timeline = timeline, Launched = launched,
            ForStock = forStock,
            Patient = patient,
        };

    /// <summary>
    /// A preview the owner started and waits for: it goes first in the queue of its source.
    /// </summary>
    /// <param name="timeline">
    /// Hears the stages of the start, or <see langword="null"/>.
    /// </param>
    /// <returns>
    /// The intent; the one of the automatic work when the current flow is automatic.
    /// </returns>
    internal static OutboundIntent StartedPreview(Action<NetworkTracks.NetworkStartStage>? timeline = null) =>
        CurrentAutomatic?.Intent ?? new(OutboundOperation.Preview) { Interactive = true, Timeline = timeline };

    /// <summary>
    /// Whether the current flow may connect to Soulseek by itself: a press of the owner may, and so may the check of the albums and the
    /// automatic replacement of its finds, whose consents say it. The other automatic work only uses a connection that is already open.
    /// </summary>
    internal static bool MayConnectSoulseek => CurrentAutomatic?.Intent is null
        or { Operation: OutboundOperation.AlbumQualityCheck or OutboundOperation.QualityReplacement };

    /// <summary>
    /// The automatic work the current flow runs for, or <see langword="null"/> for the work of the owner.
    /// </summary>
    internal static AutomaticWork? CurrentAutomatic
    {
        get => s_automatic.Value;
        set => s_automatic.Value = value;
    }

    /// <summary>
    /// Makes every request of the current flow, whatever intent it names, a request of automatic work until the scope is disposed.
    /// </summary>
    /// <param name="work">
    /// The conditions the requests go out on.
    /// </param>
    /// <returns>
    /// The scope; disposing it restores the previous state.
    /// </returns>
    internal static IDisposable BeginAutomatic(AutomaticWork work)
    {
        var previous = s_automatic.Value;
        s_automatic.Value = work;
        return new AutomaticScope(previous);
    }

    /// <summary>
    /// «Скачать модель», on any network: the owner saw the size and pressed the button.
    /// </summary>
    internal static OutboundIntent SoundModel() => new(OutboundOperation.SoundModelDownload);

    /// <summary>
    /// The update of the app: on any network by a press, over Wi-Fi only by itself.
    /// </summary>
    internal static OutboundIntent AppUpdate(bool automatic) => new(OutboundOperation.AppUpdate, wifiOnly: automatic, automatic) { TariffFreeOnly = automatic };

    internal static OutboundIntent Update(bool automatic) => new(OutboundOperation.ExtractorUpdate, wifiOnly: automatic, automatic);
}

/// <summary>
/// Automatic work without the owner (the downloads of subscriptions): its requests go out on Wi-Fi only, while its switch is on and
/// while nothing holds them.
/// </summary>
/// <param name="Allowed">
/// Tells whether the switch of the work is on.
/// </param>
/// <param name="MayDispatch">
/// Tells whether a request may go out now (no music plays).
/// </param>
internal sealed record AutomaticWork(Func<bool> Allowed, Func<bool>? MayDispatch = null)
{
    /// <summary>
    /// The label of the look-ups the work makes through the code of the owner's actions: they go out as this work, under its consent, and
    /// not as a press of the owner. <see langword="null"/> keeps their own labels.
    /// </summary>
    internal OutboundIntent? Intent { get; init; }
}

internal sealed class AutomaticScope(AutomaticWork? previous) : IDisposable
{
    public void Dispose() => OutboundIntent.CurrentAutomatic = previous;
}
