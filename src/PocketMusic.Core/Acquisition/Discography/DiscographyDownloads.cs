using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Bandcamp;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.Core.Sources.SoundCloud;
using PocketMusic.Core.Sources.YouTube;

namespace PocketMusic.Core.Acquisition.Discography;

/// <summary>
/// Stores a batch budget, an album plan, or the position and identity of a child track.
/// </summary>
public sealed record DiscographyJob(DiscographyEdition? Edition = null, int? Position = null,
    IReadOnlyList<AlbumCandidate>? Candidates = null, int CandidateIndex = 0, long EstimatedBytes = 0, long Budget = 0,
    bool Handled = false, string? Format = null, string? Profile = null, string? ArtistMbid = null, bool AutomaticCandidate = false,
    DiscographyTrack? Track = null, int ListedCandidates = 0, string? ArtistBrowseId = null)
{
    /// <summary>
    /// The child track, including rows written before album plans and track details were separated.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public DiscographyTrack? TrackDetails => Track ?? (Position is not null ? Edition?.Tracks.FirstOrDefault() : null);

    /// <summary>
    /// The number of candidates available from the persisted album plan.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int CandidateCount => Candidates?.Count ?? ListedCandidates;

    /// <summary>
    /// Whether the automatic download of a subscription queued the album (and its tracks): «Подписка» in «Загрузки», a background job.
    /// </summary>
    public bool Subscription { get; init; }

    /// <summary>
    /// The source whose page <see cref="ArtistBrowseId"/> is (YouTube Music, Bandcamp): the subscription offered after the discography
    /// follows the artist there.
    /// </summary>
    public string? ArtistSource { get; init; }
}

/// <summary>
/// Prepares explicit album selections, and records the confirmed edition, budget and candidate list in the download tree.
/// </summary>
public sealed class DiscographyDownloads(DiscographyStore store, DiscographyCatalog catalog, YouTubeDiscography youtube, YouTubeMusicSearch search,
    DownloadCoordinator downloads, IDownloadFiles files, IStorageAccess storage, IAppDirectories directories, ILogger<DiscographyDownloads> logger, YouTubeCoverSource? coverSource = null,
    IAppSettings? settings = null, BandcampDiscography? bandcamp = null, SoulseekSearch? soulseek = null)
{
    // «Приоритет источников для альбомов» is read when the source of an album is chosen; a download that runs keeps its candidate.
    private AlbumSourcePriority Priority => AlbumSourcePolicy.Read(settings);

    public long FreeSpace => Math.Min(files.FreeSpace(directories.StagingDirectory), files.FreeSpace(storage.CollectionRoot));

    public static long BudgetFor(long estimate) => estimate + (estimate + 9) / 10;

    public static long Shortfall(long estimate, long free) => Math.Max(0, estimate - free);

    public static long ReserveShortfall(long estimate, long free) => estimate > 0 ? Math.Max(0, SpacePolicy.Required(estimate) - free) : 0;

    public async Task<EditionPresence> PresenceAsync(DiscographyEdition edition)
    {
        var owned = await store.CollectionAsync(edition.Artist, edition.ArtistMbid, edition.GroupId).ConfigureAwait(false);
        return DiscographyMatching.Presence(edition, owned);
    }

    public async Task<IReadOnlyDictionary<string, PreparedAlbum>> PrepareBatchAsync(string artist,
        IReadOnlyList<(DiscographyEdition Edition, string ReleaseTitle)> selections, CancellationToken token, bool owned = false, bool partial = false)
    {
        var albums = new Dictionary<string, PreparedAlbum>(StringComparer.Ordinal);
        foreach (var (edition, _) in selections.DistinctBy(s => s.Edition.Id))
        {
            token.ThrowIfCancellationRequested();
            albums[edition.Id] = new(edition, await PresenceAsync(edition).ConfigureAwait(false),
                edition.Source == SourceIds.Bandcamp ? WithOwnCopies(edition, BandcampDiscography.Candidates(edition)) : []);
        }

        // A release of SoundCloud is its own copy: its tracks name their IDs; no other source is searched for it, as for Bandcamp. The copies
        // of the other catalogs of the release are its candidates too, in the order of «Приоритет источников для альбомов».
        foreach (var (edition, _) in selections.Where(s => IsSoundCloud(s.Edition) && !albums[s.Edition.Id].Presence.Complete).DistinctBy(s => s.Edition.Id))
        {
            var own = WithOwnCopies(edition, RankWithOpenedAlbum(edition, []));
            albums[edition.Id] = albums[edition.Id] with { Candidates = own };
        }

        // «Найти копию лучше» of an album looks for copies of an album the library has whole.
        var missing = selections.Where(s => s.Edition.Source != SourceIds.Bandcamp && !IsSoundCloud(s.Edition)
            && (owned || !albums[s.Edition.Id].Presence.Complete)).ToList();
        if (missing.Count == 0)
            return albums;

        async Task<IReadOnlyList<CatalogRelease>> ChannelAsync(CancellationToken ct)
        {
            // The artist alone is asked for only by a press of the owner; the recheck names an album with its artist.
            if (OutboundIntent.CurrentAutomatic?.Intent is not null)
                return [];
            try
            {
                return await catalog.ChannelAsync(artist, OutboundIntent.ArtistDiscography, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsSourceFailure(ex))
            {
                logger.LogInformation("The artist's channel could not be inspected ({Error}).", ex.GetType().Name);
                return [];
            }
        }

        var others = await OtherSourceCopiesAsync(missing.Select(s => s.Edition), token).ConfigureAwait(false);
        try
        {
            var copies = await youtube.CopiesAsync(missing, ChannelAsync, token).ConfigureAwait(false);
            foreach (var (edition, _) in missing)
            {
                var result = copies.GetValueOrDefault(edition.Id);
                var candidates = WithOtherSources(edition, RankWithOpenedAlbum(edition, result?.Copies ?? []), others);
                var incomplete = candidates.Count > 0 || !partial ? []
                    : DiscographyMatching.RankPartial(edition, [.. result?.Copies ?? [], .. others.GetValueOrDefault(edition.Id) ?? []], Priority);
                albums[edition.Id] = albums[edition.Id] with { Candidates = candidates, Partial = incomplete,
                    SearchFailed = candidates.Count == 0 && result?.SearchFailed == true };
            }
        }
        catch (Exception ex) when (IsSourceFailure(ex))
        {
            logger.LogInformation("Album copies could not be inspected ({Error}).", ex.GetType().Name);
            foreach (var (edition, _) in missing)
            {
                var direct = WithOtherSources(edition, RankWithOpenedAlbum(edition, []), others);
                albums[edition.Id] = albums[edition.Id] with { Candidates = direct, SearchFailed = direct.Count == 0 };
            }
        }
        // Automatic work never opens a connection to Soulseek, except the check of the albums, whose consent says so.
        if (soulseek?.IsEnabled == true && OutboundIntent.MayConnectSoulseek)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(42), downloads.Store.Time);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, token);
            var results = new ConcurrentDictionary<string, IReadOnlyList<AlbumCandidate>>();
            try
            {
                await Parallel.ForEachAsync(missing.DistinctBy(item => item.Edition.Id), LookupOptions(budget.Token), async (item, stop) =>
                {
                    try
                    {
                        results[item.Edition.Id] = await soulseek.AlbumsAsync(item.Edition, stop, owned).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (IsSourceFailure(ex))
                    {
                        logger.LogInformation("Soulseek album copies could not be inspected ({ErrorType}).", ex.GetType().Name);
                    }
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !token.IsCancellationRequested)
            {
            }
            // The folders of peers (≥ 90 % of the tracklist in one format, less for an album of the library) join the other candidates and «Приоритет источников для
            // альбомов» orders them all: after the official albums for «официальные», by format for «качество»; among folders the most
            // available peer comes first.
            foreach (var (id, found) in results.Where(pair => pair.Value.Count > 0))
            {
                var prepared = albums[id];
                var candidates = AlbumSourcePolicy.Apply(prepared.Candidates.Concat(found.OrderByDescending(c => c.Copy.Availability)), Priority);
                albums[id] = prepared with { Candidates = candidates, SearchFailed = false };
            }
        }
        return albums;
    }

    // The albums of the other sources that can download a whole album (Bandcamp) join the candidates of YouTube Music, and «Приоритет
    // источников для альбомов» orders them all; a source that fails or is off adds nothing.
    private async Task<IReadOnlyDictionary<string, IReadOnlyList<AlbumCopy>>> OtherSourceCopiesAsync(IEnumerable<DiscographyEdition> editions,
        CancellationToken token)
    {
        var found = new Dictionary<string, IReadOnlyList<AlbumCopy>>(StringComparer.Ordinal);
        if (bandcamp is null || !SourceEnabled(SourceIds.Bandcamp))
            return found;
        foreach (var edition in editions.DistinctBy(e => e.Id))
        {
            try
            {
                found[edition.Id] = await bandcamp.AlbumCopiesAsync(edition, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsSourceFailure(ex))
            {
                logger.LogInformation("Album copies of Bandcamp could not be inspected ({Error}).", ex.GetType().Name);
            }
        }
        return found;
    }

    private IReadOnlyList<AlbumCandidate> WithOtherSources(DiscographyEdition edition, IReadOnlyList<AlbumCandidate> candidates,
        IReadOnlyDictionary<string, IReadOnlyList<AlbumCopy>> others) =>
        WithOwnCopies(edition, others.GetValueOrDefault(edition.Id) is { Count: > 0 } more
            ? DiscographyMatching.Rank(edition, candidates.Select(c => c.Copy).Concat(more), Priority)
            : candidates);

    // The copies the other catalogs of the release gave join the candidates; all are ordered by the priority the owner chose.
    private IReadOnlyList<AlbumCandidate> WithOwnCopies(DiscographyEdition edition, IReadOnlyList<AlbumCandidate> candidates)
    {
        var known = candidates.Select(c => (c.Copy.Source, c.Copy.Id)).ToHashSet();
        var others = edition.OtherCopies.Where(c => !known.Contains((c.Source, c.Id))).ToList();
        return others.Count == 0 ? candidates
            : AlbumSourcePolicy.Apply(candidates.Concat(DiscographyMatching.Rank(edition, others, Priority)), Priority);
    }

    public async Task<PreparedAlbum> PrepareAsync(DiscographyEdition edition, bool missingSingles, CancellationToken token, bool partial = false)
    {
        if (!missingSingles || edition.Source == SourceIds.Bandcamp || IsSoundCloud(edition))
            return (await PrepareBatchAsync(edition.Artist, [(edition, edition.Title)], token, partial: partial).ConfigureAwait(false))[edition.Id];

        var presence = await PresenceAsync(edition).ConfigureAwait(false);
        var missing = edition.Tracks.Where(track => presence.IsMissing(track.Position)).ToArray();
        var picks = new ConcurrentDictionary<int, DownloadRequest>();
        var searchFailed = 0;
        var unresolved = missing.Where(track =>
        {
            if (EditionTrackCopies.Direct(edition, track) is not { } direct)
                return true;
            Save(track, NetworkDownloads.Track(direct));
            return false;
        }).ToArray();

        await Parallel.ForEachAsync(unresolved, LookupOptions(token), async (track, stop) =>
        {
            try
            {
                if (await EditionTrackCopies.FindAsync(search, edition, track, stop).ConfigureAwait(false) is { } request)
                    Save(track, request);
            }
            catch (Exception ex) when (IsSourceFailure(ex))
            {
                Interlocked.Exchange(ref searchFailed, 1);
                logger.LogInformation("Track copies could not be found ({Error}).", ex.GetType().Name);
            }
        }).ConfigureAwait(false);

        if (soulseek?.IsEnabled == true && edition.IsMusicBrainz)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(32), downloads.Store.Time);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, token);
            try
            {
                await Parallel.ForEachAsync(unresolved.Where(track => !picks.ContainsKey(track.Position)), LookupOptions(budget.Token),
                    async (track, stop) =>
                    {
                        try
                        {
                            var candidates = await soulseek.CopiesAsync(edition, track, stop).ConfigureAwait(false);
                            if (candidates.FirstOrDefault() is { } first)
                                Save(track, new(DownloadKind.Track, new DownloadItem(first.Source, DownloadCandidates.SourceIdOf(first), first.Url,
                                    track.Title, track.Artist ?? edition.Artist, edition.Title, ExpectedDurationMs: track.DurationMs, Quality: first.Quality),
                                    Candidates: candidates));
                        }
                        catch (Exception ex) when (IsSourceFailure(ex))
                        {
                            Interlocked.Exchange(ref searchFailed, 1);
                            logger.LogInformation("Soulseek track copies could not be inspected ({ErrorType}).", ex.GetType().Name);
                        }
                    }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !token.IsCancellationRequested)
            {
                Interlocked.Exchange(ref searchFailed, 1);
            }
        }
        return new(edition, presence, [], picks, SearchFailed: searchFailed != 0);

        void Save(DiscographyTrack track, DownloadRequest request)
        {
            var size = SoulseekReference.Read(request.Item.Url)?.File.Size ?? DiscographyMatching.TrackEstimate(track.DurationMs);
            picks[track.Position] = request with { Item = request.Item with { ExpectedSize = size } };
        }
    }

    private static ParallelOptions LookupOptions(CancellationToken token) =>
        new() { CancellationToken = token, MaxDegreeOfParallelism = SoulseekDownload.MaxPeers };

    /// <summary>
    /// Reads the download preference for the source.
    /// </summary>
    /// <param name="source">
    /// The source identifier.
    /// </param>
    /// <returns>
    /// Whether the owner enabled the source.
    /// </returns>
    public bool SourceEnabled(string source) => downloads.SourceEnabled(source);

    /// <summary>
    /// Looks up the copies of a position that the album does not list, the same way a single-track download looks them up.
    /// </summary>
    /// <param name="edition">
    /// The selected edition.
    /// </param>
    /// <param name="position">
    /// The one-based position across all discs.
    /// </param>
    /// <param name="token">
    /// Cancels the lookup.
    /// </param>
    /// <returns>
    /// The decision with the ranked copies; <see cref="TargetOutcome.None"/> when nothing fits or the source cannot be reached.
    /// </returns>
    public async Task<TargetDecision> FindTrackCopyAsync(DiscographyEdition edition, int position, CancellationToken token)
    {
        var track = edition.Tracks.Single(t => t.Position == position);
        if (!EditionTrackCopies.CanFind(edition) || !SourceEnabled(edition.Source))
            return new(TargetOutcome.None, []);
        try
        {
            return await EditionTrackCopies.DecideAsync(search, edition, track, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsSourceFailure(ex))
        {
            logger.LogInformation("Track copies could not be found ({Error}).", ex.GetType().Name);
            return new(TargetOutcome.None, []);
        }
    }

    /// <summary>
    /// Enqueues a single recording with its edition and position.
    /// </summary>
    /// <param name="edition">
    /// The selected edition.
    /// </param>
    /// <param name="position">
    /// The one-based position across all discs.
    /// </param>
    /// <param name="found">
    /// The copies already looked up for this position, so the download does not look them up again.
    /// </param>
    /// <param name="cover">
    /// The cover the album page shows, published with the track.
    /// </param>
    /// <param name="from">
    /// The copy of the album the track is taken from («Дополнить альбом»: the folder or the release the album came from).
    /// </param>
    /// <returns>
    /// The queue job ID, or null when the source or recording is unavailable.
    /// </returns>
    public async Task<long?> StartTrackAsync(DiscographyEdition edition, int position, TargetDecision? found = null, string? cover = null,
        AlbumCandidate? from = null)
    {
        var track = edition.Tracks.Single(t => t.Position == position);
        if (track.StreamAvailable == false || track.SoundCloudCopy is { Restriction: not SourceRestriction.None } || !SourceEnabled(edition.Source))
            return null;

        var (pageCover, reference) = await Task.Run(() =>
        {
            var cache = cover is not null && File.Exists(cover) ? cover : catalog.CachedEditionCover(edition);
            var reference = track.VideoId is { Length: > 0 } id
                ? CaptureCover(edition, [new(track.Position, id, track.Title, track.DurationMs)], coverSource) : null;
            return (cache, reference);
        }).ConfigureAwait(false);
        var compact = edition with { Tracks = [], CachedCover = pageCover };
        if (from is not null && from.Matches.ContainsKey(position))
        {
            // The track of the album's own copy, as the album download would take it.
            var album = Request(new PreparedAlbum(edition, new EditionPresence(new Dictionary<int, OwnedTrack>(), edition.Tracks.Count), [from]), false);
            if (album.Children?.FirstOrDefault(child => child.Item.Discography?.Position == position) is { Item.SourceId: not null } child)
            {
                var taken = child.Item with
                {
                    Discography = new(Edition: compact, Position: position, Track: track),
                    Artwork = DownloadArtwork.Combine(EditionArtwork(edition), child.Item.Artwork),
                    Cover = reference,
                    Link = (child.Item.Link ?? new(LinkType.Track)) with { AlbumArtist = edition.Artist, Year = edition.Year, TrackNumber = track.Number },
                };
                await downloads.WifiRuleAsync().ConfigureAwait(false);
                return await downloads.EnqueueAsync(new(DownloadKind.Track, taken, WifiOnly: downloads.WifiOnly)).ConfigureAwait(false);
            }
        }

        var copy = EditionTrackCopies.Direct(edition, track);
        if (copy is null)
        {
            var jobs = await downloads.Store.GetEditionOverviewAsync(edition, default).ConfigureAwait(false);
            copy = jobs.Reverse().Where(j => j.Discography?.Position == position)
                .Select(j => EditionTrackCopies.FromPosition(edition, track, j)).FirstOrDefault(c => c is not null);
        }
        if (copy is null && found is { Outcome: TargetOutcome.Accept })
            copy = found.Options[0].Copy;
        if (copy is null && !EditionTrackCopies.CanFind(edition))
            return null;
        // Copies to choose from that the page already found go with the job, which then waits for the owner's choice.
        var chosen = copy is null && found is { Outcome: TargetOutcome.Choose }
            ? NetworkDownloads.Target(track.Title, track.Artist ?? edition.Artist, edition.Title, track.DurationMs, found) : null;
        var item = chosen?.Item ?? (copy is null
            ? new DownloadItem(edition.Source, null, null, track.Title, track.Artist ?? edition.Artist, edition.Title)
            : NetworkDownloads.Track(copy).Item);
        item = item with
        {
            Title = track.Title, Artist = track.Artist ?? edition.Artist,
            ExpectedDurationMs = track.DurationMs, ExpectedSize = DiscographyMatching.TrackEstimate(track.DurationMs),
            Discography = new(Edition: compact, Position: position, Track: track),
            Artwork = DownloadArtwork.Combine(EditionArtwork(edition), item.Artwork),
            Cover = reference,
            Link = (item.Link ?? new(LinkType.Track)) with { AlbumArtist = edition.Artist, Year = edition.Year, TrackNumber = track.Number },
        };
        await downloads.WifiRuleAsync().ConfigureAwait(false);
        return await downloads.EnqueueAsync(new(DownloadKind.Track, item, WifiOnly: downloads.WifiOnly,
            Candidates: chosen?.Candidates)).ConfigureAwait(false);
    }

    private IReadOnlyList<AlbumCandidate> RankWithOpenedAlbum(DiscographyEdition edition, IEnumerable<AlbumCopy> copies)
    {
        var ranked = DiscographyMatching.Rank(edition, copies, Priority);
        if (ranked.Count > 0 || edition.IsMusicBrainz)
            return ranked;
        // An explicitly opened YouTube Music album also names the original recordings itself.
        // Some album browse pages expose those recordings without a public playlist ID.
        // A track of SoundCloud tells the format of its stream, so the priority «качество» can weigh the release.
        var tracks = edition.Tracks.Where(t => !string.IsNullOrWhiteSpace(t.VideoId))
            .Select(t => new AlbumCopyTrack(t.Position, t.VideoId!, t.Title, t.DurationMs) { Format = t.SoundCloudCopy?.Format }).ToList();
        var own = new AlbumCopy(edition.Id, edition.Title, edition.Artist, tracks, 1, Source: edition.Source, IsPlaylist: false);
        // A release of SoundCloud is the copy of itself, whatever part of it can be had: each track that can is its own match, and
        // the others keep the reason of SoundCloud.
        if (IsSoundCloud(edition))
            return tracks.Count == 0 ? [] : [new AlbumCandidate(own, tracks.ToDictionary(t => t.Index), edition.Tracks.Count, tracks.Count)];
        return DiscographyMatching.Rank(edition, [own], Priority);
    }

    private static bool IsSoundCloud(DiscographyEdition edition) => edition.Source == Sources.SoundCloud.SoundCloudParser.SourceName;

    public async Task<long?> StartAsync(DiscographyArtist artist, string? mbid, IReadOnlyList<PreparedAlbum> selected, bool wifiOnly, bool albumOnly, long? wishlistId = null)
    {
        if (selected.Count == 0 || ReserveShortfall(selected.Sum(a => a.Estimate), FreeSpace) > 0)
            return null;

        var requests = new List<DownloadRequest>();
        foreach (var album in selected.OrderBy(a => DiscographyMatching.DateSortKey(a.Edition.Date), StringComparer.Ordinal))
        {
            var current = await PresenceAsync(album.Edition).ConfigureAwait(false);
            requests.Add(Request(album with { Presence = current, Edition = album.Edition with { CachedCover = catalog.CachedEditionCover(album.Edition) } }, wifiOnly, coverSource));
        }

        if (albumOnly && requests.Count == 1)
        {
            var request = requests[0];
            request = request with
            {
                Item = request.Item with { Discography = request.Item.Discography! with { Budget = BudgetFor(request.Item.Discography!.EstimatedBytes) } },
            };
            return wishlistId is long wish
                ? await downloads.EnqueueWishlistAsync(request, wish).ConfigureAwait(false)
                : await downloads.EnqueueAsync(request).ConfigureAwait(false);
        }

        var editions = selected.Select(a => a.Edition.Id).Distinct().Order(StringComparer.Ordinal);
        var key = (mbid ?? artist.Key) + ":" + string.Join(',', editions);
        var root = new DownloadItem("Discography", key, null, artist.Name, artist.Name)
        {
            Discography = new(Budget: BudgetFor(selected.Sum(a => a.Estimate)), Profile: AudioProfile.Selector, ArtistMbid: mbid, ArtistBrowseId: artist.NetworkId)
            {
                ArtistSource = artist.NetworkId is null ? null : artist.Source,
            },
        };
        return await downloads.EnqueueAsync(new DownloadRequest(DownloadKind.Discography, root, requests, wifiOnly)).ConfigureAwait(false);
    }

    /// <summary>
    /// Queues the album a subscription downloads automatically: Wi-Fi only whatever «Только по Wi-Fi» says, marked as a download of a
    /// subscription. Without the space it needs with its reserve, its tracks wait in «Ожидают» with «Мало места»; nothing is removed.
    /// </summary>
    /// <param name="album">
    /// The edition with its candidates.
    /// </param>
    /// <param name="guard">
    /// Reads in the transaction that queues it whether the subscription still downloads the release.
    /// </param>
    /// <param name="queued">
    /// Writes in the same transaction what the subscription did.
    /// </param>
    /// <returns>
    /// The album job, or <see langword="null"/> when the subscription no longer downloads the release.
    /// </returns>
    internal Task<long?> StartSubscriptionAsync(PreparedAlbum album, Func<SqliteConnection, bool> guard, Action<SqliteConnection, long> queued) =>
        downloads.EnqueueGuardedAsync(AutomaticRequest(album, subscription: true), guard, queued);

    /// <summary>
    /// Queues an album the nightly recheck of the wishlist found whole: one item of its daily limit, run by its pass only. Without the space
    /// for the whole album its tracks wait with «Мало места».
    /// </summary>
    internal Task<(long Id, bool Created)?> StartRecheckAsync(PreparedAlbum album, WishlistItem wish, long grant, Func<SqliteConnection, bool> hasRoom,
        Action<SqliteConnection> take) => downloads.EnqueueRecheckAsync(AutomaticRequest(album, subscription: false), wish, grant, hasRoom, take);

    private DownloadRequest AutomaticRequest(PreparedAlbum album, bool subscription)
    {
        var request = Request(album with { Edition = album.Edition with { CachedCover = catalog.CachedEditionCover(album.Edition) } }, wifiOnly: subscription, coverSource);
        var lowSpace = ReserveShortfall(album.Estimate, FreeSpace) > 0;
        request = request with
        {
            Item = request.Item with
            {
                Discography = (request.Item.Discography ?? new()) with { Budget = BudgetFor(request.Item.Discography?.EstimatedBytes ?? album.Estimate), Subscription = subscription },
            },
            Children = request.Children?.Select(child => child with
            {
                Item = child.Item with
                {
                    Discography = subscription ? (child.Item.Discography ?? new()) with { Subscription = true } : child.Item.Discography,
                    // The tracks wait from the start: none of them takes the space the album needs before the owner frees it.
                    InitialReason = lowSpace && child.Item.InitialReason == DownloadReason.None ? DownloadReason.LowSpace : child.Item.InitialReason,
                },
                WifiOnly = subscription,
            }).ToList(),
        };
        return request;
    }

    public async Task<long> RetryAsync(DownloadJob album, bool missingTracks = false, CancellationToken token = default)
    {
        if (await downloads.Store.GetAsync(album.Id).ConfigureAwait(false) is not { Discography.Edition: { } edition } current)
            return 0;
        album = current;
        var selected = await PrepareAsync(edition, missingTracks, token).ConfigureAwait(false);
        if (ReserveShortfall(selected.Estimate, FreeSpace) is > 0 and var missing)
            return missing;
        await downloads.WifiRuleAsync().ConfigureAwait(false);
        await downloads.Store.ReplaceDiscographyAlbumAsync(album.Id, Request(selected, album.WifiOnly, coverSource), BudgetFor(selected.Estimate), ownerChoseCandidate: missingTracks, downloads.WifiOnly)
            .ConfigureAwait(false);
        await downloads.ScheduleAsync().ConfigureAwait(false);
        return 0;
    }

    public async Task<long> ChooseAsync(DownloadJob album, int index)
    {
        if (await downloads.Store.GetAsync(album.Id).ConfigureAwait(false) is not { Discography: { Edition: { } edition, Candidates: { } candidates } } current ||
            index < 0 || index >= candidates.Count)
            return 0;
        album = current;
        var prepared = new PreparedAlbum(edition, await PresenceAsync(edition).ConfigureAwait(false), candidates, Selected: index);
        if (ReserveShortfall(prepared.Estimate, FreeSpace) is > 0 and var missing)
            return missing;
        await downloads.WifiRuleAsync().ConfigureAwait(false);
        await downloads.Store.ReplaceDiscographyAlbumAsync(album.Id, Request(prepared, album.WifiOnly, coverSource), BudgetFor(prepared.Estimate), ownerChoseCandidate: true, downloads.WifiOnly)
            .ConfigureAwait(false);
        await downloads.ScheduleAsync().ConfigureAwait(false);
        return 0;
    }

    internal static DownloadRequest Request(PreparedAlbum album, bool wifiOnly, YouTubeCoverSource? coverSource = null)
    {
        // A release of Bandcamp goes its own way while its own page is the chosen copy; a copy of another catalog of it goes the common way.
        if (album.Edition.Source == SourceIds.Bandcamp && album.Candidate?.Copy.Source is null or SourceIds.Bandcamp)
            return BandcampDiscography.Download(album, wifiOnly);

        var edition = album.Edition;
        var copy = album.Candidate;
        var job = new DiscographyJob(edition, Candidates: album.Candidates, CandidateIndex: album.Selected, EstimatedBytes: album.Estimate,
            Profile: AudioProfile.Selector);
        var item = new DownloadItem(copy?.Copy.Source ?? edition.Source, edition.Id, copy?.Copy.Url, edition.Title, edition.Artist, edition.Title)
        {
            Discography = job,
            Artwork = edition.IsMusicBrainz
                ? copy?.Copy is { Source: "YouTubeMusic", Id: { } sourceId } && YouTubeCoverSource.IsAlbumId(sourceId)
                    ? new("YouTubeMusic", sourceId, TrackCount: edition.Tracks.Count)
                    : new(TrackCount: edition.Tracks.Count)
                : EditionArtwork(edition),
        };
        var noSource = copy is null && album.Singles is null && !album.Presence.Complete;
        // What the owner hid is not downloaded again after its file is gone.
        var wanted = edition.Tracks.Where(track => !album.Presence.HiddenMissing.ContainsKey(track.Position)).ToList();
        var tracks = wanted.Select(track =>
        {
            var match = copy?.Matches.GetValueOrDefault(track.Position);
            var single = album.Singles?.GetValueOrDefault(track.Position);
            var present = album.Presence.Tracks.GetValueOrDefault(track.Position);
            var source = match is null ? single?.Item.Source ?? edition.Source : copy!.Copy.Source;
            var id = match?.Id ?? single?.Item.SourceId;
            var url = match is null ? single?.Item.Url : TrackUrl(copy!.Copy, match);
            var bandcamp = match is not null && source == SourceIds.Bandcamp;
            var child = new DownloadItem(source, id, url, track.Title, track.Artist ?? edition.Artist, edition.Title,
                copy?.Copy.IsPlaylist == true ? match?.Index : null, match?.DurationMs ?? track.DurationMs,
                match?.Size ?? (match is not null ? DiscographyMatching.TrackEstimate(match.DurationMs, copy?.Copy.Format?.BitrateKbps ?? 160) : single?.Item.ExpectedSize),
                Quality: bandcamp ? "MP3 128"
                    : copy?.Copy.Format is { } format && source == SourceIds.Soulseek ? format.Codec.ToUpperInvariant() + (format.BitrateKbps is { } rate ? $" {rate}" : "")
                    : single?.Item.Quality)
            {
                InitialReason = present is not null ? DownloadReason.AlreadyInCollection :
                    id is not null || single?.Candidates is { Count: > 0 } ? DownloadReason.None :
                    // A track of a SoundCloud release without an ID is one SoundCloud gives only with a subscription (or not here).
                    track.SoundCloudCopy?.Restriction == SourceRestriction.Region ? DownloadReason.RegionRestricted :
                    IsSoundCloud(edition) ? DownloadReason.SubscriptionOnly :
                    album.SearchFailed ? DownloadReason.Other : DownloadReason.NoMatchingCopy,
                ExistingTrackId = present?.Id,
                Discography = new(Position: track.Position, Track: track),
                Link = bandcamp
                    ? new(LinkType.Track, edition.Artist, edition.Year, track.Number, "music_track", Container: "mp3", Bitrate: 128,
                        BandId: copy!.Copy.Page?.PageId, ReleaseId: copy.Copy.Page?.ReleaseId, SourcePage: BandcampAddresses.HomePage(copy.Copy.Page?.Url))
                    : new(LinkType.Track, edition.Artist, edition.Year, track.Number),
            };
            return new DownloadRequest(DownloadKind.Track, child, WifiOnly: wifiOnly, Candidates: single?.Candidates);
        }).ToList();
        DownloadCoverReference? reference = null;
        if (!edition.IsMusicBrainz && YouTubeCoverSource.IsAlbumId(edition.Id))
        {
            var map = wanted.Zip(tracks).Where(t => t.Second.Item is { Source: "YouTubeMusic", SourceId: not null } &&
                t.First.VideoId is { Length: > 0 })
                .Select(t => new AlbumCopyTrack(t.First.Position, t.Second.Item.SourceId!, t.First.Title, t.First.DurationMs)).ToList();
            reference = CaptureCover(edition, map, coverSource);
        }
        return new(DownloadKind.Album, item with
        {
            InitialReason = noSource && !album.SearchFailed ? DownloadReason.NoMatchingCopy : DownloadReason.None,
            Cover = reference,
        }, tracks, wifiOnly);
    }

    private static DownloadArtwork EditionArtwork(DiscographyEdition edition) => edition.IsMusicBrainz
        ? new(TrackCount: edition.Tracks.Count)
        : new(edition.Source, edition.BrowseId ?? edition.SourceId ?? edition.Id, edition.CoverUrl ?? edition.SearchCoverUrl, edition.Tracks.Count);

    // The address a track of a candidate is downloaded from: its own page, or the address its source builds from the ID; a source without
    // either gets no address rather than another source's.
    private static string? TrackUrl(AlbumCopy copy, AlbumCopyTrack match) => match.Url ?? copy.Source switch
    {
        Sources.SoundCloud.SoundCloudParser.SourceName => Sources.SoundCloud.SoundCloudSource.TrackAddress + Uri.EscapeDataString(match.Id),
        InnerTubeSearchParser.SourceName => "https://music.youtube.com/watch?v=" + Uri.EscapeDataString(match.Id),
        _ => null,
    };

    private static DownloadCoverReference? CaptureCover(DiscographyEdition edition, IReadOnlyList<AlbumCopyTrack> map, YouTubeCoverSource? source)
    {
        if (edition.IsMusicBrainz || !YouTubeCoverSource.IsAlbumId(edition.Id))
            return null;
        var reference = new DownloadCoverReference(edition.Id, edition.CoverUrl ?? edition.SearchCoverUrl, map);
        return source?.Capture(reference, edition.SearchCoverUrl) ?? reference;
    }

    public static bool IsSourceFailure(Exception ex) => ex is IOException or HttpRequestException or System.Text.Json.JsonException or SoundCloudException or SoundCloudFormatException
        or SourceSearchException or OutboundServiceDisabledException or OutboundBlockedException;

    internal static TagEdit? Tags(DownloadJob job, DiscographyEdition? edition)
    {
        if (edition is null || job.Discography?.TrackDetails is not { } track)
            return null;
        // What is not known about the artist of a track is not taken from another artist, the one of the album.
        var ofAlbum = track.Artist is null || Text.NameNormalizer.Normalize(track.Artist) == Text.NameNormalizer.Normalize(edition.Artist);
        return new()
        {
            Title = track.Title,
            Artist = track.Artist ?? edition.Artist,
            Album = edition.Title,
            AlbumArtist = edition.Artist,
            Date = edition.Date,
            TrackNumber = track.Number,
            DiscNumber = track.Disc,
            SourceEdition = edition.SourceEdition,
            PreviousSourceEdition = edition.PreviousSourceEdition,
            DiscTotal = edition.DiscCount,
            RecordingMbid = track.RecordingMbid,
            ReleaseMbid = edition.IsMusicBrainz ? edition.Id : null,
            ReleaseGroupMbid = edition.IsMusicBrainz ? edition.GroupId : null,
            ArtistMbid = track.ArtistMbid ?? (ofAlbum ? edition.ArtistMbid : null),
            CreditedArtists = track.CreditedArtists ?? (ofAlbum ? edition.CreditedArtists : null),
            CreditedAlbumArtists = edition.CreditedArtists,
            AlbumArtistMbid = edition.ArtistMbid,
            ReleaseType = edition.PrimaryType?.ToLowerInvariant(),
        };
    }
}
