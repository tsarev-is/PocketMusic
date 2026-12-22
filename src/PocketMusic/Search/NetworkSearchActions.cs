using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Preview;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.DesignSystem;
using PocketMusic.Downloads;
using PocketMusic.Shell;
using PocketMusic.ViewModels;

namespace PocketMusic.Search;

/// <summary>
/// How a download that started from a card looks on its button.
/// </summary>
public enum NetworkPhase
{
    /// <summary>
    /// Nothing was started: «Скачать».
    /// </summary>
    Idle,

    /// <summary>
    /// The job waits or prepares: an indeterminate ring.
    /// </summary>
    Waiting,

    /// <summary>
    /// The job downloads: a ring with progress.
    /// </summary>
    Downloading,

    /// <summary>
    /// The job needs the choice of a copy: «?».
    /// </summary>
    Choice,

    /// <summary>
    /// The job waits for Wi-Fi while the phone is on a mobile network: a ring; a tap asks whether to download now.
    /// </summary>
    Held,

    /// <summary>
    /// The job waits for something other than a choice (space, the network, an account): a ring; a tap opens «Загрузки».
    /// </summary>
    Blocked,

    /// <summary>
    /// The job finished and the track is in the collection.
    /// </summary>
    Done,
}

/// <summary>
/// The state of the button of a card.
/// </summary>
/// <param name="Phase">
/// The phase.
/// </param>
/// <param name="Progress">
/// The share from 0 to 1 while downloading and the size is known.
/// </param>
/// <param name="JobId">
/// The job, when there is one.
/// </param>
/// <param name="TrackId">
/// The track in the collection, when the job imported it.
/// </param>
public sealed record NetworkDownloadState(NetworkPhase Phase, double? Progress = null, long? JobId = null, long? TrackId = null)
{
    /// <summary>
    /// Nothing started.
    /// </summary>
    public static NetworkDownloadState Idle { get; } = new(NetworkPhase.Idle);
}

/// <summary>
/// What the owner can do with a found copy: download, preview, put into the wishlist. The copy of the action is the one the card
/// showed at the moment of the tap; a better copy that arrives later is only offered.
/// </summary>
public sealed class NetworkSearchActions : IDisposable
{
    private readonly DownloadCoordinator _downloads;
    private readonly NetworkTrackDownloads? _trackDownloads;
    private readonly PreviewController _preview;
    private readonly WishlistStore _wishlist;
    private readonly OnlineSearch _search;
    private readonly SnackbarQueue _messages;
    private readonly IServiceProvider _services;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, long> _jobs = [];
    private readonly Dictionary<string, int> _watchers = [];
    private readonly Dictionary<string, DownloadJob> _snapshot = [];
    private readonly Dictionary<string, NetworkDownloadState> _completed = [];
    private readonly LibraryEvents? _library;
    private readonly HashSet<long> _removedWhilePending = [];
    private readonly HashSet<string> _pending = [];
    private Task? _refresh;
    private bool _disposed;

    /// <summary>
    /// Creates the actions.
    /// </summary>
    /// <param name="downloads">
    /// The download queue.
    /// </param>
    /// <param name="preview">
    /// The preview.
    /// </param>
    /// <param name="wishlist">
    /// The wishlist.
    /// </param>
    /// <param name="search">
    /// The online search (for the capabilities of its sources).
    /// </param>
    /// <param name="messages">
    /// The snackbars.
    /// </param>
    /// <param name="services">
    /// The services, for the navigation that «Открыть» does.
    /// </param>
    /// <param name="time">
    /// The clock of the wishlist.
    /// </param>
    /// <param name="trackDownloads">
    /// Downloads a track with the release audio and the matched tags; without it the copy of the card is queued as it is.
    /// </param>
    public NetworkSearchActions(DownloadCoordinator downloads, PreviewController preview, WishlistStore wishlist, OnlineSearch search,
        SnackbarQueue messages, IServiceProvider services, TimeProvider? time = null, NetworkTrackDownloads? trackDownloads = null)
    {
        _trackDownloads = trackDownloads;
        _downloads = downloads;
        _preview = preview;
        _wishlist = wishlist;
        _search = search;
        _messages = messages;
        _services = services;
        _time = time ?? TimeProvider.System;
        _library = services.GetService<LibraryEvents>();
        if (_library is not null) _library.Changed += OnLibraryChanged;
        _downloads.Store.Changed += OnStoreChanged;
        _preview.PendingChanged += OnPreviewChanged;
        _preview.Unavailable += OnUnavailable;
        _preview.BandcampRestricted += OnBandcampRestricted;
    }

    /// <summary>
    /// Raised when a button of a card may look different: a job moved on, a preview is being prepared.
    /// </summary>
    public event Action? StatesChanged;

    /// <summary>
    /// The reference of the copy whose preview is being prepared.
    /// </summary>
    public string? PendingPreview => _preview.PendingRef;

    /// <summary>
    /// Whether a copy can be previewed.
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when its source gives a stream.
    /// </returns>
    public bool CanPreview(NormalizedCopy copy) => CanDownload(copy) && _search.CanPreview(copy.Raw.Source);

    /// <summary>
    /// Whether a copy can be downloaded: its source gives it without an account.
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <returns>
    /// <see langword="false"/> for a snippet of a subscription, a copy closed for the region, or a copy whose source said it has no stream.
    /// </returns>
    public static bool CanDownload(NormalizedCopy copy) =>
        HasDownloader(copy.Raw.Source) && (copy.Raw.Source != SourceIds.Soulseek || copy.Raw.Soulseek is not null) &&
        copy.Raw.Restriction == Core.Sources.SourceRestriction.None && copy.Raw.StreamAvailable != false;

    /// <summary>
    /// Whether the app has a downloader for the source; a copy of a source without one is never sent to another source.
    /// </summary>
    /// <param name="source">
    /// The source of the copy.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for YouTube Music, SoundCloud, Bandcamp and Soulseek.
    /// </returns>
    public static bool HasDownloader(string source) =>
        source is Core.Sources.YouTube.InnerTubeSearchParser.SourceName or Core.Sources.SoundCloud.SoundCloudParser.SourceName or SourceIds.Bandcamp
            or SourceIds.Soulseek;

    /// <summary>
    /// Opens the page of a copy on the site of its source in the browser.
    /// </summary>
    /// <param name="address">
    /// The page.
    /// </param>
    public void OpenPage(string? address)
    {
        if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
            _services.GetService<Core.Platform.ISourceLinkLauncher>()?.Open(uri);
    }

    // A copy may occur on more than one visible card, including among the alternatives.
    internal void Watch(TrackCard card)
    {
        foreach (var copy in card.Alternatives.Prepend(card.Primary))
        {
            var count = _watchers[copy.Ref] = _watchers.GetValueOrDefault(copy.Ref) + 1;
            if (count == 1 && _jobs.ContainsKey(copy.Ref)) _pending.Add(copy.Ref);
        }
        _ = RefreshPendingAsync();
    }

    internal void Leave(TrackCard card)
    {
        foreach (var copy in card.Alternatives.Prepend(card.Primary))
        {
            if (--_watchers[copy.Ref] > 0) continue;
            _watchers.Remove(copy.Ref);
            _pending.Remove(copy.Ref);
            // Keep the ID for a return to this copy, without the candidates and artwork of its job.
            _snapshot.Remove(copy.Ref);
        }
    }

    /// <summary>
    /// Gets the state of the button of a card from the jobs started by this screen.
    /// </summary>
    /// <param name="card">
    /// The card.
    /// </param>
    /// <returns>
    /// The state.
    /// </returns>
    public NetworkDownloadState StateOf(TrackCard card)
    {
        if (card.Owned.State == OwnedState.Yes)
            return new NetworkDownloadState(NetworkPhase.Done, null, null, card.Owned.TrackId);
        foreach (var copy in card.Alternatives.Prepend(card.Primary))
        {
            if (_snapshot.TryGetValue(copy.Ref, out var job))
                return StateOf(job);
            if (_completed.TryGetValue(copy.Ref, out var completed)) return completed;
            if (_jobs.TryGetValue(copy.Ref, out var id)) return new(NetworkPhase.Waiting, JobId: id);
        }

        return NetworkDownloadState.Idle;
    }

    /// <summary>
    /// Gets the job that this screen started for the card.
    /// </summary>
    /// <param name="card">
    /// The card.
    /// </param>
    /// <returns>
    /// The job, or <see langword="null"/>.
    /// </returns>
    public DownloadJob? JobOf(TrackCard card)
    {
        foreach (var copy in card.Alternatives.Prepend(card.Primary))
        {
            if (_snapshot.TryGetValue(copy.Ref, out var job))
                return job;
        }

        return null;
    }

    /// <summary>
    /// Takes the copy that the owner chose for a job that waits for the choice.
    /// </summary>
    /// <param name="jobId">
    /// The job.
    /// </param>
    /// <param name="candidate">
    /// The copy.
    /// </param>
    /// <returns>
    /// A task that completes when the job goes on.
    /// </returns>
    public Task ChooseAsync(long jobId, DownloadCandidate candidate) => _downloads.ChooseAsync(jobId, candidate);

    /// <summary>
    /// Takes «Ни один не подходит» for a job that waits for the choice.
    /// </summary>
    /// <param name="jobId">
    /// The job.
    /// </param>
    /// <returns>
    /// A task that completes when the job ended.
    /// </returns>
    public Task RejectAsync(long jobId) => _downloads.RejectCandidatesAsync(jobId);

    /// <summary>
    /// Enqueues the copy for download.
    /// </summary>
    /// <param name="copy">
    /// The copy of the card at the moment of the tap.
    /// </param>
    /// <returns>
    /// A task that completes when the job is in the queue.
    /// </returns>
    public async Task DownloadAsync(NormalizedCopy copy, IEnumerable<NormalizedCopy>? alternatives = null)
    {
        var source = copy.Raw.Source;
        if (!HasDownloader(source))
        {
            _messages.Show(new SnackbarMessage(OnlineSearchTexts.NoDownloader(OnlineSearchTexts.SourceNameOf(source))));
            return;
        }

        if (!CanDownload(copy))
            return;

        var soundCloud = source == Core.Sources.SoundCloud.SoundCloudParser.SourceName;
        if (!_downloads.SourceEnabled(source))
        {
            _messages.Show(new SnackbarMessage(OnlineSearchTexts.SourceOff));
            return;
        }

        // The release audio of YouTube Music is looked for only for its own copies; a copy of SoundCloud or Bandcamp is downloaded
        // as it was shown.
        var id = copy.Raw.Source == SourceIds.Soulseek
            ? await _downloads.EnqueueAsync(NetworkDownloads.SoulseekTrack(copy, alternatives ?? [])).ConfigureAwait(true)
            : _trackDownloads is null || soundCloud || copy.Raw.Source is SourceIds.Bandcamp
            ? await _downloads.EnqueueAsync(NetworkDownloads.Track(copy)).ConfigureAwait(true)
            : await _trackDownloads.DownloadAsync(copy).ConfigureAwait(true);
        _completed.Remove(copy.Ref);
        _snapshot.Remove(copy.Ref);
        _jobs[copy.Ref] = id;
        _pending.Add(copy.Ref);
        await RefreshPendingAsync();
        SayStarted(id);
    }

    private void SayStarted(long? jobId = null) =>
        _messages.Show(new SnackbarMessage(OnlineSearchTexts.DownloadStarted, ActionLabel: OnlineSearchTexts.Open, Action: () => OpenDownloads(jobId)));

    /// <summary>
    /// Starts the preview of the copy.
    /// </summary>
    /// <param name="copy">
    /// The copy of the card at the moment of the tap.
    /// </param>
    /// <param name="token">
    /// Cancels stream resolution before preview playback starts.
    /// </param>
    /// <param name="choice">
    /// The number <see cref="ChoosePreview" /> gave at the press, or <see langword="null"/> when this is the press.
    /// </param>
    /// <returns>
    /// A task that completes when the preview started or gave up.
    /// </returns>
    public Task PreviewAsync(NormalizedCopy copy, CancellationToken token = default, long? choice = null) =>
        CanPreview(copy) ? _preview.StartAsync(copy, null, token, choice) : Task.CompletedTask;

    /// <inheritdoc cref="PreviewController.Choose" />
    internal long ChoosePreview() => _preview.Choose();

    /// <summary>
    /// Gets the copy whose fragment «Послушать фрагмент» of a card plays: the copy the card shows, or the best other copy of the card with a
    /// fragment when it has none (Soulseek).
    /// </summary>
    /// <param name="card">
    /// The card.
    /// </param>
    /// <param name="shown">
    /// The copy the owner acts on, or <see langword="null"/> for the copy the card shows.
    /// </param>
    /// <returns>
    /// The copy, or <see langword="null"/> when no copy of the card has a fragment: the item is hidden.
    /// </returns>
    public NormalizedCopy? PreviewCopyOf(TrackCard card, NormalizedCopy? shown = null)
    {
        var copy = shown ?? card.Primary;
        if (CanPreview(copy))
            return copy;
        return ReferenceEquals(copy, card.Primary) ? PreviewChoice.CopyFor(card, CanPreview) : null;
    }

    /// <summary>
    /// Plays the fragment of a card: of the copy it shows, or of another copy of it; «Скачать» of the mini player still downloads the copy
    /// the card shows.
    /// </summary>
    /// <param name="card">
    /// The card.
    /// </param>
    /// <param name="shown">
    /// The copy the owner acts on, or <see langword="null"/> for the copy the card shows.
    /// </param>
    /// <param name="token">
    /// Cancels stream resolution before preview playback starts.
    /// </param>
    /// <returns>
    /// A task that completes when the preview started or gave up.
    /// </returns>
    public Task PreviewCardAsync(TrackCard card, NormalizedCopy? shown = null, CancellationToken token = default)
    {
        var target = shown ?? card.Primary;
        return PreviewCopyOf(card, shown) is { } copy ? _preview.StartAsync(copy, ReferenceEquals(copy, target) ? null : target, token) : Task.CompletedTask;
    }

    internal void OpenSource(string? url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var address) && address.Scheme == "https")
            _services.GetService<ISourceLinkLauncher>()?.Open(address);
    }

    /// <summary>
    /// Puts the copy into the wishlist.
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <returns>
    /// A task that completes when the item was stored.
    /// </returns>
    public async Task AddToWishlistAsync(NormalizedCopy copy)
    {
        var item = new WishlistItem(0, copy.Raw.Source, copy.Raw.Id, NetworkDownloads.UrlOf(copy.Raw), copy.Title, copy.Artists.FirstOrDefault(),
            copy.Raw.Album, copy.Raw.DurationMs, _time.GetUtcNow());
        var added = await _wishlist.AddAsync(item).ConfigureAwait(true);
        _messages.Show(new SnackbarMessage(added ? OnlineSearchTexts.AddedToWishlist : OnlineSearchTexts.AlreadyInWishlist,
            ActionLabel: OnlineSearchTexts.Open, Action: OpenWishlist));
    }

    /// <summary>
    /// Asks about a download that waits for Wi-Fi on a mobile network.
    /// </summary>
    /// <param name="jobId">
    /// The root job.
    /// </param>
    public void AskMobile(long jobId)
    {
        if (_services.GetService<MobileDownloadPrompt>() is { } prompt)
            _ = prompt.AskAsync(jobId);
        else
            OpenDownloads(jobId);
    }

    /// <summary>
    /// Opens «Загрузки», where the progress and the reason of a wait are told.
    /// </summary>
    /// <param name="jobId">
    /// The job to show, when known.
    /// </param>
    public void OpenDownloads(long? jobId = null) =>
        _services.GetService<INavigator>()?.Open(new DownloadsRef(DownloadSegment.Downloads, jobId));

    /// <summary>
    /// Opens «Загрузки» on the segment «Желаемое».
    /// </summary>
    public void OpenWishlist() => _services.GetService<INavigator>()?.Open(new DownloadsRef(DownloadSegment.Wishlist));

    /// <inheritdoc />
    public void Dispose()
    {
        _disposed = true;
        if (_library is not null) _library.Changed -= OnLibraryChanged;
        _downloads.Store.Changed -= OnStoreChanged;
        _preview.PendingChanged -= OnPreviewChanged;
        _preview.Unavailable -= OnUnavailable;
        _preview.BandcampRestricted -= OnBandcampRestricted;
    }

    internal static NetworkDownloadState StateOf(DownloadJob job) => job.State switch
    {
        // The track of the job is the one the import stored, not a lookup by the address of a copy.
        DownloadState.Imported => new NetworkDownloadState(NetworkPhase.Done, 1, job.Id, job.TrackId),
        DownloadState.WaitingForUser when DownloadCandidates.Read(job.CandidatesJson).Count > 0 => new NetworkDownloadState(NetworkPhase.Choice, null, job.Id),
        DownloadState.WaitingForUser => new NetworkDownloadState(NetworkPhase.Blocked, null, job.Id),
        DownloadState.Downloading => new NetworkDownloadState(NetworkPhase.Downloading,
            job.BytesTotal is > 0 ? Math.Clamp((double)job.BytesDone / job.BytesTotal.Value, 0, 1) : null, job.Id),
        DownloadState.Failed or DownloadState.Cancelled => NetworkDownloadState.Idle,
        DownloadState.WaitingForNetwork when job.Reason == DownloadReason.WifiRequired => new NetworkDownloadState(NetworkPhase.Held, null, job.Id),
        _ => new NetworkDownloadState(NetworkPhase.Waiting, null, job.Id),
    };

    private void OnLibraryChanged(object? sender, LibraryChange change) => UiThread.Run(() =>
    {
        if (_disposed) return;
        if (change.Kind is LibraryChangeKind.Restored or LibraryChangeKind.Added)
        {
            _removedWhilePending.ExceptWith(change.TrackIds);
            return;
        }
        if (change.Kind is not (LibraryChangeKind.Trashed or LibraryChangeKind.Deleted or LibraryChangeKind.Missing)) return;

        // A job can finish off screen. Its first read on return can be later than the removal.
        var removed = change.TrackIds.ToHashSet();
        if (_jobs.Count > 0) _removedWhilePending.UnionWith(removed);
        var count = _completed.Count;
        foreach (var (copy, state) in _completed)
            if (state.TrackId is long id && removed.Contains(id)) _completed.Remove(copy);
        if (count != _completed.Count) StatesChanged?.Invoke();
    });

    // The store reports from any thread; the jobs and the snapshot belong to the UI thread.
    private void OnStoreChanged() => UiThread.Run(() =>
    {
        if (_jobs.Count == 0 || _disposed) return;
        foreach (var copy in _watchers.Keys)
            if (_jobs.ContainsKey(copy)) _pending.Add(copy);
        _ = RefreshPendingAsync();
    });

    private Task RefreshPendingAsync()
    {
        if (_pending.Count == 0 || _disposed) return Task.CompletedTask;
        if (_refresh is not { IsCompleted: false }) _refresh = RefreshAsync();
        return _refresh;
    }

    private async Task RefreshAsync()
    {
        // Several downloads can report progress in the same turn of the dispatcher.
        await Task.Yield();
        while (_pending.Count > 0 && !_disposed)
        {
            var requested = _pending.ToDictionary(copy => copy, copy => _jobs[copy]);
            _pending.Clear();
            IReadOnlyDictionary<long, DownloadJob> fresh;
            try
            {
                fresh = await _downloads.Store.GetByIdsAsync(requested.Values);
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or ObjectDisposedException)
            {
                // A failed read says nothing about whether a job is still there.
                continue;
            }

            if (_disposed) return;
            foreach (var (copy, id) in requested)
            {
                if (!_jobs.TryGetValue(copy, out var current) || current != id) continue;
                if (fresh.TryGetValue(id, out var job) && !job.IsFinished)
                {
                    if (_watchers.ContainsKey(copy)) _snapshot[copy] = job;
                    continue;
                }
                _pending.Remove(copy);
                _jobs.Remove(copy);
                _snapshot.Remove(copy);
                if (job?.State == DownloadState.Imported && (job.TrackId is not long track || !_removedWhilePending.Contains(track)))
                    _completed[copy] = StateOf(job);
            }
            if (_jobs.Count == 0) _removedWhilePending.Clear();
            StatesChanged?.Invoke();
        }
    }

    private void OnPreviewChanged() => UiThread.Run(() => StatesChanged?.Invoke());

    private void OnBandcampRestricted(string? url) => UiThread.Run(() => _messages.Show(new SnackbarMessage(OnlineSearchTexts.BandcampLimited,
        ActionLabel: url is null ? null : OnlineSearchTexts.OpenBandcamp, Action: url is null ? null : () => OpenSource(url))));

    private void OnUnavailable() => UiThread.Run(() => _messages.Show(new SnackbarMessage(OnlineSearchTexts.PreviewUnavailable)));
}
