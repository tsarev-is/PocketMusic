using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.YouTube;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// Describes the result of trying to queue a copy from the wishlist.
/// </summary>
public enum WishlistOutcome
{
    /// <summary>
    /// A confident match was queued.
    /// </summary>
    Started,

    /// <summary>
    /// The listener must choose among the possible matches.
    /// </summary>
    NeedsChoice,

    /// <summary>
    /// No usable match is available.
    /// </summary>
    NoSource,

    /// <summary>
    /// The copy search could not reach its source.
    /// </summary>
    Unavailable,

    /// <summary>
    /// The download cannot fit in the available storage.
    /// </summary>
    NoSpace,
}

/// <summary>
/// Searches only for explicit wishlist actions and checks published collection files locally.
/// </summary>
/// <param name="wishlist">
/// The listener's saved wishes.
/// </param>
/// <param name="search">
/// The source for finding recording copies.
/// </param>
/// <param name="downloads">
/// The coordinator for queuing selected copies.
/// </param>
/// <param name="cache">
/// Keeps matching results from explicit searches.
/// </param>
/// <param name="albums">
/// Prepares wishes for a particular album edition.
/// </param>
/// <param name="matcher">
/// Finds recordings already present in the collection.
/// </param>
public sealed class WishlistDownloads(WishlistStore wishlist, YouTubeMusicSearch search, DownloadCoordinator downloads,
    MetadataCache cache, DiscographyDownloads albums, CollectionMatcher matcher, YouTubeAlbums? albumPages = null)
{
    private const string Provider = "wishlist";
    private const string OptionsProvider = "wishlist-options";

    private readonly ConcurrentDictionary<(long Id, string Reference), Lazy<Task>> _activeSearches = new();
    public event Action? SearchActivityChanged;

    public bool IsFinding(WishlistItem item) => _activeSearches.ContainsKey((item.Id, Key(item)));

    // The tracks of «Копия лучше» whose file in the collection does not reach the target yet.
    private volatile IReadOnlySet<long> _ownedBelow = new HashSet<long>();

    /// <summary>
    /// Whether the track of a wish «Копия лучше» is in the collection with a file below the quality target («в коллекции ниже цели»).
    /// </summary>
    /// <param name="item">
    /// The wish.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the wish waits for a better copy only.
    /// </returns>
    public bool IsOwnedBelowTarget(WishlistItem item) => item.Mode == WishlistMode.Better && _ownedBelow.Contains(item.Id);

    private sealed record RecordingCopies(DownloadRequest? Request, TargetOutcome Outcome, int Count, IReadOnlyList<WishlistOption> Options);

    private static string Key(WishlistItem item) => item.Source + ":" + item.SourceId;

    public async Task FindImportAsync(long importId)
    {
        foreach (var item in await wishlist.ListAsync(importId).ConfigureAwait(false))
            await FindAsync(item).ConfigureAwait(false);
    }

    public async Task FindTransferAsync(string batch)
    {
        foreach (var item in await wishlist.TransferItemsAsync(batch).ConfigureAwait(false))
        {
            await FindAsync(item).ConfigureAwait(false);
            if (await wishlist.GetAsync(item.Id).ConfigureAwait(false) is { ActiveDownloadId: null } found && Key(found) == Key(item))
                await DownloadFoundAsync(found).ConfigureAwait(false);
        }
    }

    public async Task<WishlistOutcome> FindPlaylistRecordingAsync(string artist, string title, string? videoId)
    {
        var item = await wishlist.PlaylistRecordingAsync(artist, title, videoId).ConfigureAwait(false);
        await FindAsync(item).ConfigureAwait(false);
        if (await wishlist.GetAsync(item.Id).ConfigureAwait(false) is { } found && Key(found) == Key(item))
            return await DownloadFoundAsync(found, allowChoice: true).ConfigureAwait(false);
        return WishlistOutcome.NoSource;
    }

    private async Task<RecordingCopies> FindTrackAsync(WishlistItem item, CancellationToken token)
    {
        // Takeout playlist entries can consist solely of a YouTube video ID.
        if (item.Origin is "import" or "playlist" && item.Source == "YouTubeMusic" && item.Url is not null)
        {
            if (!search.IsEnabled)
                throw new SourceSearchException(SourceFailure.Disabled);
            var known = new DownloadItem(item.Source, item.SourceId, item.Url, item.Title, item.Artist, item.Album,
                ExpectedDurationMs: item.DurationMs);
            return new(new DownloadRequest(DownloadKind.Track, known), TargetOutcome.Accept, 1, []);
        }

        var raws = await search.FindCopiesAsync(string.Join(' ', new[] { item.Artist, item.Title }.Where(s => !string.IsNullOrWhiteSpace(s))),
            OutboundIntent.FindSelectedCopies, token).ConfigureAwait(false);
        var query = QueryOf(item);
        var refused = await wishlist.RejectedAsync(item.Id).ConfigureAwait(false);
        var copies = raws.Where(raw => !refused.Contains((raw.Source, raw.Id))).Select(ResultNormalizer.Normalize).DistinctBy(c => c.Ref).ToList();
        var decision = KnownTargetMatcher.Decide(query, copies);
        var count = copies.Count(c => RecordingMatcher.Score(query,
            new MatchCandidate<NormalizedCopy>(c, c.Raw.Title, c.Artists, c.Raw.DurationMs)) is { Identity: >= KnownTargetMatcher.ChoiceFloor });
        return new(NetworkDownloads.Target(item.Title, item.Artist, item.Album, item.DurationMs, decision), decision.Outcome, count,
            decision.Outcome == TargetOutcome.Choose ? decision.Options.Select(option => WishlistOption.Of(item, option.Copy, option.Version)).ToList() : []);
    }

    /// <summary>
    /// What a wish asks for, for the matching.
    /// </summary>
    internal static MatchQuery QueryOf(WishlistItem item) => new(item.Title, item.Artist is { } artist ? [artist] : [], item.DurationMs);

    public Task FindAsync(WishlistItem item, CancellationToken token = default) =>
        _activeSearches.GetOrAdd((item.Id, Key(item)), _ => new Lazy<Task>(() => SearchAsync(item, token))).Value;

    private async Task SearchAsync(WishlistItem item, CancellationToken token)
    {
        SearchActivityChanged?.Invoke();
        try
        {
            if (item.Edition is { } edition)
            {
                var ready = await albums.PrepareAsync(edition, missingSingles: false, token, partial: true).ConfigureAwait(false);
                var (state, copies) = Judge(edition, ready, await wishlist.RejectedAsync(item.Id).ConfigureAwait(false));
                await cache.PutAsync(Provider, Key(item), JsonSerializer.Serialize(copies, DiscographyJson.Default.IReadOnlyListAlbumCandidate), null, token)
                    .ConfigureAwait(false);
                await wishlist.SaveSearchAsync(item.Id, state, copies.Count, item).ConfigureAwait(false);
                return;
            }

            if (item.Kind == WishlistKind.Release)
            {
                var editions = await FindEditionsAsync(item, token).ConfigureAwait(false);
                await cache.PutAsync(Provider, Key(item), JsonSerializer.Serialize(editions, DiscographyJson.Default.IReadOnlyListDiscographyEdition),
                    null, token).ConfigureAwait(false);
                await wishlist.SaveSearchAsync(item.Id, editions.Count == 0 ? WishlistSearchState.NoSource : WishlistSearchState.NeedsChoice,
                    editions.Count, item).ConfigureAwait(false);
                return;
            }

            var result = await FindTrackAsync(item, token).ConfigureAwait(false);
            if (result.Request is { } request)
                await cache.PutAsync(Provider, Key(item), JsonSerializer.Serialize(request, DiscographyJson.Default.DownloadRequest), null, token).ConfigureAwait(false);
            else
                await cache.DeleteAsync(Provider, Key(item)).ConfigureAwait(false);
            await SaveOptionsAsync(item, result.Options, token).ConfigureAwait(false);
            await wishlist.SaveSearchAsync(item.Id, result.Outcome switch
            {
                TargetOutcome.Accept => WishlistSearchState.Found,
                TargetOutcome.Choose => WishlistSearchState.NeedsChoice,
                _ => WishlistSearchState.NoSource,
            }, result.Options.Count > 0 ? result.Options.Count : result.Count, item).ConfigureAwait(false);
        }
        catch (Exception ex) when (DiscographyDownloads.IsSourceFailure(ex))
        {
            await wishlist.SaveSearchAsync(item.Id, WishlistSearchState.Unavailable, 0, item).ConfigureAwait(false);
        }
        finally
        {
            _activeSearches.TryRemove((item.Id, Key(item)), out _);
            SearchActivityChanged?.Invoke();
        }
    }

    /// <summary>
    /// What a search of an album means for its wish, by day and at night: only a copy with every track of the edition is found for sure, one
    /// that lacks some waits for the choice, and a refused one is not there.
    /// </summary>
    internal static (WishlistSearchState State, IReadOnlyList<AlbumCandidate> Copies) Judge(DiscographyEdition edition, PreparedAlbum ready,
        IReadOnlySet<(string Source, string SourceId)> refused)
    {
        var copies = ready.Candidates.Concat(ready.Partial).Where(candidate => !refused.Contains((candidate.Copy.Source, candidate.Copy.Id))).ToList();
        var whole = copies.Where(candidate => edition.Tracks.All(track => candidate.Matches.ContainsKey(track.Position))).ToList();
        if (whole.Count > 0)
            return (WishlistSearchState.Found, whole);
        return copies.Count > 0 ? (WishlistSearchState.NeedsChoice, copies.Take(KnownTargetMatcher.MaxOptions).ToList())
            : (ready.SearchFailed ? WishlistSearchState.Unavailable : WishlistSearchState.NoSource, []);
    }

    internal async Task<IReadOnlyList<DiscographyEdition>> FindEditionsAsync(WishlistItem item, CancellationToken token)
    {
        if (albumPages is null || item.Artist is not { } artist)
            return [];
        var refused = await wishlist.RejectedAsync(item.Id).ConfigureAwait(false);
        var results = await search.FindAlbumsAsync(artist + " " + item.Title, OutboundIntent.FindSelectedCopies, token).ConfigureAwait(false);
        var candidates = results.Where(result => !refused.Contains(("YouTubeMusic", result.Id)) && DiscographyMatching.AlbumKey(result.Title) == DiscographyMatching.AlbumKey(item.Title) &&
                RecordingMatcher.ArtistSimilarity([artist], result.Artists) >= 0.9)
            .OrderByDescending(result => result.Officiality).DistinctBy(result => result.Id).Take(5);
        var editions = new List<DiscographyEdition>();
        foreach (var result in candidates)
        {
            if (await albumPages.ReadAsync(result.Id, OutboundIntent.FindSelectedCopies, token).ConfigureAwait(false) is not { Tracks.Count: > 0 } page)
                continue;
            var tracks = page.Tracks.Select((track, i) => new DiscographyTrack(i + 1, 1, i + 1,
                track.Title ?? "", track.DurationMs, VideoId: track.VideoId)).ToArray();
            if (tracks.Count(track => track.VideoId is not null) < Math.Ceiling(tracks.Length * 0.9))
                continue;
            editions.Add(new(result.Id, result.Id, page.Title ?? result.Title, page.Artist ?? artist,
                page.Year?.ToString(System.Globalization.CultureInfo.InvariantCulture), null, true, tracks, CoverUrl: page.CoverUrl));
        }
        return editions;
    }

    // The nightly check keeps its copies in the transaction of its outcome: a stale outcome leaves those of the owner's search alone.
    internal static void KeepFound(SqliteConnection c, WishlistItem item, DownloadRequest? request, DateTimeOffset now) =>
        Keep(c, Provider, item, request is null ? null : JsonSerializer.Serialize(request, DiscographyJson.Default.DownloadRequest), now);

    internal static void KeepFound(SqliteConnection c, WishlistItem item, IReadOnlyList<AlbumCandidate> candidates, DateTimeOffset now) =>
        Keep(c, Provider, item, JsonSerializer.Serialize(candidates, DiscographyJson.Default.IReadOnlyListAlbumCandidate), now);

    internal static void KeepFound(SqliteConnection c, WishlistItem item, IReadOnlyList<DiscographyEdition> editions, DateTimeOffset now) =>
        Keep(c, Provider, item, JsonSerializer.Serialize(editions, DiscographyJson.Default.IReadOnlyListDiscographyEdition), now);

    internal static void KeepOptions(SqliteConnection c, WishlistItem item, IReadOnlyList<WishlistOption> options, DateTimeOffset now) =>
        Keep(c, OptionsProvider, item, options.Count == 0 ? null : JsonSerializer.Serialize(options, DiscographyJson.Default.IReadOnlyListWishlistOption), now);

    private static void Keep(SqliteConnection c, string provider, WishlistItem item, string? payload, DateTimeOffset now)
    {
        if (payload is null)
            c.Execute("DELETE FROM metadata_cache WHERE provider=@p AND key=@k", ("@p", provider), ("@k", Key(item)));
        else
            MetadataCache.Put(c, provider, Key(item), payload, null, now);
    }

    /// <summary>
    /// Reads the replacement a nightly check kept for the next night.
    /// </summary>
    internal async Task<WishlistOption?> FoundReplacementAsync(WishlistItem item) =>
        item is { Kind: WishlistKind.Recording, SearchState: WishlistSearchState.Found }
            ? (await KeptOptionsAsync(item).ConfigureAwait(false)).FirstOrDefault(option => option.Replacement is not null) : null;

    /// <summary>
    /// Reads the sure copy a check kept.
    /// </summary>
    internal async Task<DownloadRequest?> FoundAsync(WishlistItem item) =>
        item.Kind == WishlistKind.Recording && await cache.TryGetAsync(Provider, Key(item)).ConfigureAwait(false) is { } kept
            ? JsonSerializer.Deserialize(kept.Payload, DiscographyJson.Default.DownloadRequest) : null;

    /// <summary>
    /// Reads the copies of an album a check kept.
    /// </summary>
    internal async Task<IReadOnlyList<AlbumCandidate>> FoundAlbumAsync(WishlistItem item) =>
        item.Edition is not null && await cache.TryGetAsync(Provider, Key(item)).ConfigureAwait(false) is { } kept
            ? JsonSerializer.Deserialize(kept.Payload, DiscographyJson.Default.IReadOnlyListAlbumCandidate) ?? [] : [];

    private Task SaveOptionsAsync(WishlistItem item, IReadOnlyList<WishlistOption> options, CancellationToken token) => options.Count == 0
        ? cache.DeleteAsync(OptionsProvider, Key(item))
        : cache.PutAsync(OptionsProvider, Key(item), JsonSerializer.Serialize(options, DiscographyJson.Default.IReadOnlyListWishlistOption), null, token);

    private async Task<IReadOnlyList<WishlistOption>> KeptOptionsAsync(WishlistItem item) =>
        await cache.TryGetAsync(OptionsProvider, Key(item)).ConfigureAwait(false) is { } kept
            ? JsonSerializer.Deserialize(kept.Payload, DiscographyJson.Default.IReadOnlyListWishlistOption) ?? [] : [];

    /// <summary>
    /// Reads the copies the owner chooses from for a track of «Желаемое».
    /// </summary>
    /// <param name="item">
    /// The wish.
    /// </param>
    /// <returns>
    /// At most three copies; none when nothing waits for a choice.
    /// </returns>
    public async Task<IReadOnlyList<WishlistOption>> OptionsAsync(WishlistItem item) =>
        item is { Kind: WishlistKind.Recording, SearchState: WishlistSearchState.NeedsChoice } ? await KeptOptionsAsync(item).ConfigureAwait(false) : [];

    /// <summary>
    /// Downloads the copy the owner chose: an ordinary download of the owner.
    /// </summary>
    /// <param name="item">
    /// The wish.
    /// </param>
    /// <param name="option">
    /// The copy.
    /// </param>
    /// <returns>
    /// What happened.
    /// </returns>
    public async Task<WishlistOutcome> DownloadOptionAsync(WishlistItem item, WishlistOption option)
    {
        if (await wishlist.GetAsync(item.Id).ConfigureAwait(false) is not { } current || Key(current) != Key(item))
            return WishlistOutcome.NoSource;
        if (option.Replacement is { } target)
        {
            // The collection has the track: the copy replaces its file once the copy check tells «та же версия».
            var now = wishlist.Time.GetUtcNow().ToUnixTimeMilliseconds();
            if (await downloads.EnqueueReplacementAsync(target.TrackId, new FileSwapVersion(target.FileId, target.Sha256), FileSwapKind.Manual, option.Request,
                created: (c, job) =>
                {
                    BetterCopySearch.Remember(c, job, target.TrackId, target.Candidate, null, now);
                    WishlistStore.AttachDownload(c, item.Id, job, null);
                }).ConfigureAwait(false) is null)
                return WishlistOutcome.NoSource;
        }
        else
            await downloads.EnqueueWishlistAsync(option.Request, item.Id).ConfigureAwait(false);
        wishlist.NotifyChanged();
        return WishlistOutcome.Started;
    }

    /// <summary>
    /// «Ни один не подходит»: the offered copies are not offered again.
    /// </summary>
    /// <param name="item">
    /// The wish.
    /// </param>
    /// <returns>
    /// A task that completes when they are remembered.
    /// </returns>
    public async Task RejectOptionsAsync(WishlistItem item)
    {
        IReadOnlyCollection<(string, string)> refused = item.Kind == WishlistKind.Release
            ? item.Edition is null ? [.. (await AlbumChoicesAsync(item).ConfigureAwait(false)).Select(edition => (edition.Source, edition.Id))]
                : [.. (await AlbumOptionsAsync(item).ConfigureAwait(false)).Select(candidate => (candidate.Copy.Source, candidate.Copy.Id))]
            : [.. (await OptionsAsync(item).ConfigureAwait(false)).Select(option => (option.Source, option.SourceId))];
        await wishlist.RejectAsync(item.Id, refused).ConfigureAwait(false);
        await SaveOptionsAsync(item, [], CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// The copies of an album with an edition the recheck left to the owner: each lacks some of its tracks.
    /// </summary>
    /// <param name="item">
    /// The wish.
    /// </param>
    /// <returns>
    /// The copies, the best one first; none when nothing waits for a choice.
    /// </returns>
    public async Task<IReadOnlyList<AlbumCandidate>> AlbumOptionsAsync(WishlistItem item) =>
        item.SearchState == WishlistSearchState.NeedsChoice ? await FoundAlbumAsync(item).ConfigureAwait(false) : [];

    /// <summary>
    /// Downloads the copy of an album the owner chose: an ordinary download of the owner.
    /// </summary>
    /// <param name="item">
    /// The wish.
    /// </param>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <returns>
    /// What came of the press.
    /// </returns>
    public async Task<WishlistOutcome> DownloadAlbumOptionAsync(WishlistItem item, AlbumCandidate copy) => item.Edition is { } edition
        ? await StartAlbumAsync(item, edition, [copy]).ConfigureAwait(false) : WishlistOutcome.NoSource;

    public async Task<IReadOnlyList<DiscographyEdition>> AlbumChoicesAsync(WishlistItem item)
    {
        if (item.Kind != WishlistKind.Release || item.Edition is not null || item.SearchState != WishlistSearchState.NeedsChoice ||
            await cache.TryGetAsync(Provider, Key(item)).ConfigureAwait(false) is not { } cached)
            return [];
        return JsonSerializer.Deserialize(cached.Payload, DiscographyJson.Default.IReadOnlyListDiscographyEdition) ?? [];
    }

    public async Task<WishlistOutcome> DownloadAlbumChoiceAsync(WishlistItem item, string editionId)
    {
        if (await wishlist.GetAsync(item.Id).ConfigureAwait(false) is not { } current || Key(current) != Key(item))
            return WishlistOutcome.NoSource;
        var choices = await AlbumChoicesAsync(current).ConfigureAwait(false);
        if (choices.FirstOrDefault(choice => choice.Id == editionId) is not { } edition)
            return WishlistOutcome.NoSource;
        var presence = await albums.PresenceAsync(edition).ConfigureAwait(false);
        if (presence.Complete)
        {
            await wishlist.RemoveAcquiredAsync(current.Id).ConfigureAwait(false);
            return WishlistOutcome.Started;
        }
        var tracks = edition.Tracks.Where(track => track.VideoId is not null)
            .Select(track => new AlbumCopyTrack(track.Position, track.VideoId!, track.Title, track.DurationMs)).ToArray();
        var copy = new AlbumCopy(edition.Id, edition.Title, edition.Artist, tracks, 1, IsPlaylist: false);
        var candidate = new AlbumCandidate(copy, tracks.ToDictionary(track => track.Index), edition.Tracks.Count);
        if (await albums.StartAsync(new(edition.Artist), null, [new(edition, presence, [candidate])], downloads.WifiOnly, true,
            current.Id).ConfigureAwait(false) is null)
            return WishlistOutcome.NoSpace;
        wishlist.NotifyChanged();
        return WishlistOutcome.Started;
    }

    private async Task<WishlistOutcome> StartAlbumAsync(WishlistItem item, DiscographyEdition edition, IReadOnlyList<AlbumCandidate> candidates)
    {
        var presence = await albums.PresenceAsync(edition).ConfigureAwait(false);
        if (presence.Complete)
        {
            await wishlist.RemoveAcquiredAsync(item.Id).ConfigureAwait(false);
            return WishlistOutcome.Started;
        }

        return await albums.StartAsync(new(edition.Artist), edition.ArtistMbid, [new(edition, presence, candidates)], downloads.WifiOnly, true, item.Id)
            .ConfigureAwait(false) is not null ? WishlistOutcome.Started : WishlistOutcome.NoSpace;
    }

    public async Task<WishlistOutcome> DownloadFoundAsync(WishlistItem item, bool allowChoice = false)
    {
        if (item.Kind == WishlistKind.Release && item.Edition is null && item.SearchState == WishlistSearchState.NeedsChoice)
            return WishlistOutcome.NeedsChoice;
        if (item.SearchState == WishlistSearchState.Unavailable)
            return WishlistOutcome.Unavailable;
        if (item.SearchState == WishlistSearchState.NeedsChoice && !allowChoice)
            return WishlistOutcome.NeedsChoice;
        if (item.SearchState is not (WishlistSearchState.Found or WishlistSearchState.NeedsChoice or WishlistSearchState.BelowTarget) ||
            await cache.TryGetAsync(Provider, Key(item)).ConfigureAwait(false) is not { } result)
            return WishlistOutcome.NoSource;
        if (item.Edition is { } edition)
        {
            var candidates = JsonSerializer.Deserialize(result.Payload, DiscographyJson.Default.IReadOnlyListAlbumCandidate) ?? [];
            if (candidates.Count == 0)
                return WishlistOutcome.NoSource;
            return await StartAlbumAsync(item, edition, candidates).ConfigureAwait(false);
        }
        if (JsonSerializer.Deserialize(result.Payload, DiscographyJson.Default.DownloadRequest) is not { } request)
            return WishlistOutcome.NoSource;
        await downloads.EnqueueWishlistAsync(request, item.Id).ConfigureAwait(false);
        return item.SearchState == WishlistSearchState.NeedsChoice ? WishlistOutcome.NeedsChoice : WishlistOutcome.Started;
    }

    /// <summary>
    /// Removes the wishes the collection has. A track «Копия лучше» stays until its file reaches the quality target.
    /// </summary>
    /// <returns>
    /// A task that completes when the list is checked.
    /// </returns>
    public async Task RemoveAcquiredAsync()
    {
        var below = new HashSet<long>();
        foreach (var item in await wishlist.ListAsync().ConfigureAwait(false))
        {
            var owned = false;
            if (item.Edition is { } edition)
                owned = (await albums.PresenceAsync(edition).ConfigureAwait(false)).Complete;
            else if (await OwnedTrackAsync(item).ConfigureAwait(false) is { } track)
            {
                owned = item.Mode == WishlistMode.Any
                    || await wishlist.TrackAsync(track).ConfigureAwait(false) is { State: Upgrades.UpgradeTrackState.Reached };
                if (!owned)
                    below.Add(item.Id);
            }
            if (owned)
                await wishlist.RemoveAcquiredAsync(item.Id, item.Mode).ConfigureAwait(false);
        }

        if (_ownedBelow.SetEquals(below))
            return;
        _ownedBelow = below;
        wishlist.NotifyChanged();
    }

    /// <summary>
    /// The track of the collection that is the recording of a wish.
    /// </summary>
    internal async Task<long?> OwnedTrackAsync(WishlistItem item)
    {
        if (item.Kind != WishlistKind.Recording)
            return null;
        // What a download of the wish published is its track, whatever the source called it and however long it is.
        if (item.OwnedTrackId is { } published && await wishlist.TrackAvailableAsync(published).ConfigureAwait(false))
            return published;
        var copy = ResultNormalizer.Normalize(new(RawKind.Track, item.Source, item.SourceId, item.Title,
            item.Artist is { } artist ? [artist] : [], item.Album, item.DurationMs, 1));
        return await matcher.TrackAsync(copy).ConfigureAwait(false) is { State: OwnedState.Yes, TrackId: { } id }
            && await wishlist.TrackAvailableAsync(id).ConfigureAwait(false) ? id : null;
    }
}

/// <summary>
/// Keeps the wishlist in sync with completed publications and local imports.
/// </summary>
public sealed class WishlistOwnership(WishlistDownloads downloads, LibraryEvents changes, TimeProvider time,
    ILogger<WishlistOwnership> logger) : IDisposable
{
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromMilliseconds(300);
    private readonly object _gate = new();
    private ITimer? _timer;
    private bool _pending;
    private bool _running;

    public void Start()
    {
        lock (_gate)
        {
            if (_timer is not null)
                return;
            _pending = true;
            _timer = time.CreateTimer(state => _ = RefreshAsync(), null, QuietPeriod, Timeout.InfiniteTimeSpan);
            changes.Changed += OnLibrary;
        }
    }

    private void OnLibrary(object? sender, LibraryChange change)
    {
        if (change.Kind is LibraryChangeKind.Added or LibraryChangeKind.Updated or LibraryChangeKind.Restored)
            Schedule();
    }

    private void Schedule()
    {
        lock (_gate)
        {
            _pending = true;
            if (!_running)
                _timer?.Change(QuietPeriod, Timeout.InfiniteTimeSpan);
        }
    }

    private async Task RefreshAsync()
    {
        lock (_gate)
        {
            if (_timer is null || !_pending || _running)
                return;
            _pending = false;
            _running = true;
        }

        try { await downloads.RemoveAcquiredAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            logger.LogWarning(ex, "The collection could not be checked against the wishlist.");
        }
        finally
        {
            lock (_gate)
            {
                _running = false;
                if (_pending)
                    _timer?.Change(QuietPeriod, Timeout.InfiniteTimeSpan);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            changes.Changed -= OnLibrary;
            _timer?.Dispose();
            _timer = null;
        }
    }
}
