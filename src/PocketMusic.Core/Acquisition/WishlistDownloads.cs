using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library;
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

    private readonly ConcurrentDictionary<(long Id, string Reference), Lazy<Task>> _activeSearches = new();
    public event Action? SearchActivityChanged;

    public bool IsFinding(WishlistItem item) => _activeSearches.ContainsKey((item.Id, Key(item)));

    private sealed record RecordingCopies(DownloadRequest? Request, TargetOutcome Outcome, int Count);

    private static string Key(WishlistItem item) => item.Source + ":" + item.SourceId;

    public async Task FindImportAsync(long importId)
    {
        foreach (var item in await wishlist.ListAsync(importId).ConfigureAwait(false))
            await FindAsync(item).ConfigureAwait(false);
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
            return new(new DownloadRequest(DownloadKind.Track, known), TargetOutcome.Accept, 1);
        }

        var raws = await search.FindCopiesAsync(string.Join(' ', new[] { item.Artist, item.Title }.Where(s => !string.IsNullOrWhiteSpace(s))),
            OutboundIntent.FindSelectedCopies, token).ConfigureAwait(false);
        var query = new MatchQuery(item.Title, item.Artist is { } artist ? [artist] : [], item.DurationMs);
        var copies = raws.Select(ResultNormalizer.Normalize).DistinctBy(c => c.Ref).ToList();
        var decision = KnownTargetMatcher.Decide(query, copies);
        var count = copies.Count(c => RecordingMatcher.Score(query,
            new MatchCandidate<NormalizedCopy>(c, c.Raw.Title, c.Artists, c.Raw.DurationMs)) is { Identity: >= KnownTargetMatcher.ChoiceFloor });
        return new(NetworkDownloads.Target(item.Title, item.Artist, item.Album, item.DurationMs, decision), decision.Outcome, count);
    }

    public Task FindAsync(WishlistItem item, CancellationToken token = default) =>
        _activeSearches.GetOrAdd((item.Id, Key(item)), _ => new Lazy<Task>(() => SearchAsync(item, token))).Value;

    private async Task SearchAsync(WishlistItem item, CancellationToken token)
    {
        SearchActivityChanged?.Invoke();
        try
        {
            if (item.Edition is { } edition)
            {
                var ready = await albums.PrepareAsync(edition, missingSingles: false, token).ConfigureAwait(false);
                var state = ready.SearchFailed ? WishlistSearchState.Unavailable : ready.Candidates.Count > 0
                    ? WishlistSearchState.Found : WishlistSearchState.NoSource;
                await cache.PutAsync(Provider, Key(item), JsonSerializer.Serialize(ready.Candidates, DiscographyJson.Default.IReadOnlyListAlbumCandidate), null, token)
                    .ConfigureAwait(false);
                await wishlist.SaveSearchAsync(item.Id, state, ready.Candidates.Count, item).ConfigureAwait(false);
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
            await wishlist.SaveSearchAsync(item.Id, result.Outcome switch
            {
                TargetOutcome.Accept => WishlistSearchState.Found,
                TargetOutcome.Choose => WishlistSearchState.NeedsChoice,
                _ => WishlistSearchState.NoSource,
            }, result.Count, item).ConfigureAwait(false);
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

    private async Task<IReadOnlyList<DiscographyEdition>> FindEditionsAsync(WishlistItem item, CancellationToken token)
    {
        if (albumPages is null || item.Artist is not { } artist)
            return [];
        var results = await search.FindAlbumsAsync(artist + " " + item.Title, OutboundIntent.FindSelectedCopies, token).ConfigureAwait(false);
        var candidates = results.Where(result => DiscographyMatching.AlbumKey(result.Title) == DiscographyMatching.AlbumKey(item.Title) &&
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

    public async Task<WishlistOutcome> DownloadFoundAsync(WishlistItem item, bool allowChoice = false)
    {
        if (item.Kind == WishlistKind.Release && item.Edition is null && item.SearchState == WishlistSearchState.NeedsChoice)
            return WishlistOutcome.NeedsChoice;
        if (item.SearchState == WishlistSearchState.Unavailable)
            return WishlistOutcome.Unavailable;
        if (item.SearchState == WishlistSearchState.NeedsChoice && !allowChoice)
            return WishlistOutcome.NeedsChoice;
        if (item.SearchState is not (WishlistSearchState.Found or WishlistSearchState.NeedsChoice) ||
            await cache.TryGetAsync(Provider, Key(item)).ConfigureAwait(false) is not { } result)
            return WishlistOutcome.NoSource;
        if (item.Edition is { } edition)
        {
            var candidates = JsonSerializer.Deserialize(result.Payload, DiscographyJson.Default.IReadOnlyListAlbumCandidate) ?? [];
            if (candidates.Count == 0)
                return WishlistOutcome.NoSource;
            var presence = await albums.PresenceAsync(edition).ConfigureAwait(false);
            if (presence.Complete)
            {
                await wishlist.RemoveAcquiredAsync(item.Id).ConfigureAwait(false);
                return WishlistOutcome.Started;
            }
            return await albums.StartAsync(new(edition.Artist), edition.ArtistMbid, [new(edition, presence, candidates)], downloads.WifiOnly, true, item.Id)
                .ConfigureAwait(false) is not null ? WishlistOutcome.Started : WishlistOutcome.NoSpace;
        }
        if (JsonSerializer.Deserialize(result.Payload, DiscographyJson.Default.DownloadRequest) is not { } request)
            return WishlistOutcome.NoSource;
        await downloads.EnqueueWishlistAsync(request, item.Id).ConfigureAwait(false);
        return item.SearchState == WishlistSearchState.NeedsChoice ? WishlistOutcome.NeedsChoice : WishlistOutcome.Started;
    }

    public async Task RemoveAcquiredAsync()
    {
        foreach (var item in await wishlist.ListAsync().ConfigureAwait(false))
        {
            var owned = false;
            if (item.Edition is { } edition)
                owned = (await albums.PresenceAsync(edition).ConfigureAwait(false)).Complete;
            else if (item.Kind == WishlistKind.Recording)
            {
                var copy = ResultNormalizer.Normalize(new(RawKind.Track, item.Source, item.SourceId, item.Title,
                    item.Artist is { } artist ? [artist] : [], item.Album, item.DurationMs, 1));
                var mark = await matcher.TrackAsync(copy).ConfigureAwait(false);
                owned = mark is { State: OwnedState.Yes, TrackId: { } id } && await wishlist.TrackAvailableAsync(id).ConfigureAwait(false);
            }
            if (owned)
                await wishlist.RemoveAcquiredAsync(item.Id).ConfigureAwait(false);
        }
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
