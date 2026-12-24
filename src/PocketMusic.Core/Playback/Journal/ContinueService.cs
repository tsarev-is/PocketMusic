using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.SmartPlaylists;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Endless;
using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.Core.Resources;

namespace PocketMusic.Core.Playback.Journal;

/// <summary>
/// Identifies an object in the «Продолжить» feed.
/// </summary>
/// <param name="ObjectType">
/// Category (<c>album</c>, <c>playlist</c>, or <c>queue</c>).
/// </param>
/// <param name="ObjectId">
/// Object primary key (<c>0</c> for <see cref="ResumeObjectType.Queue"/>).
/// </param>
public readonly record struct ContinueObjectRef(ResumeObjectType ObjectType, long ObjectId);

/// <summary>
/// An available entry in the «Продолжить» feed shown on the Home screen.
/// </summary>
/// <param name="ObjectType">
/// Object category.
/// </param>
/// <param name="ObjectId">
/// Object ID (<c>0</c> for <see cref="ResumeObjectType.Queue"/>).
/// </param>
/// <param name="Title">
/// Display title (album title, playlist name, or «Очередь»).
/// </param>
/// <param name="Subtitle">
/// Secondary display label (such as album artist), if applicable.
/// </param>
/// <param name="ArtworkId">
/// Cover artwork ID, if available.
/// </param>
/// <param name="TrackId">
/// Saved track ID in the object.
/// </param>
/// <param name="PositionMs">
/// Saved position within <paramref name="TrackId"/> in milliseconds.
/// </param>
/// <param name="Finished">
/// Whether the object played all the way to its end (resuming restarts from the first track).
/// </param>
/// <param name="UpdatedAtUtc">
/// Last update timestamp in Unix milliseconds (UTC).
/// </param>
public sealed record ContinueItem(
    ResumeObjectType ObjectType,
    long ObjectId,
    string Title,
    string? Subtitle,
    long? ArtworkId,
    long TrackId,
    long PositionMs,
    bool Finished,
    long UpdatedAtUtc)
{
    /// <summary>
    /// Identity key of the object.
    /// </summary>
    public ContinueObjectRef Target => new(ObjectType, ObjectId);

    private readonly string _title = Title;

    /// <summary>
    /// The display title in the current language, evaluated each time the item is shown.
    /// </summary>
    public string Title
    {
        get => ObjectType switch
        {
            ResumeObjectType.MyRadio => RadioSeed.OfMoodId(ObjectId).TitleFor(_title),
            ResumeObjectType.TrackRadio or ResumeObjectType.ArtistRadio or ResumeObjectType.AlbumRadio or ResumeObjectType.PlaylistRadio
                => RadioSeed.LocalRadioTitle(_title),
            ResumeObjectType.Edition when GeneratedList is { } list => list == EditionCatalog.WeeklyMood && GeneratedSubtitle is { } mood
                ? WeekMood.Localize(mood) : list.TitleOf(GeneratedNumber ?? GeneratedSlot),
            ResumeObjectType.Queue => CoreStrings.Queue_Title,
            _ => _title,
        };
        init => _title = value;
    }

    /// <summary>
    /// The generated list of an issue (<see cref="ResumeObjectType.Edition"/>), <see langword="null"/> for every other object.
    /// </summary>
    public EditionList? GeneratedList { get; init; }

    /// <summary>
    /// The slot of the issue's mix within <see cref="GeneratedList"/>.
    /// </summary>
    public int GeneratedSlot { get; init; }

    /// <summary>
    /// The number the issue's mix is called by now (<see cref="MixNumbers"/>), when it was read; otherwise it is called by its slot.
    /// </summary>
    public int? GeneratedNumber { get; init; }

    internal string? GeneratedSubtitle { get; init; }
}

/// <summary>
/// Snapshot of a user playlist resolved for «Продолжить».
/// </summary>
/// <param name="Id">
/// Playlist ID.
/// </param>
/// <param name="Title">
/// Playlist title.
/// </param>
/// <param name="TrackIds">
/// Ordered track IDs currently in the playlist.
/// </param>
/// <param name="ArtworkId">
/// Representative artwork ID, if available.
/// </param>
public sealed record ContinuePlaylistInfo(
    long Id,
    string Title,
    IReadOnlyList<long> TrackIds,
    long? ArtworkId = null);

/// <summary>
/// Port supplying playlist existence, title, and track order to «Продолжить» (backed by SQLite once
/// <c>playlist</c> and <c>playlist_item</c> exist, or a test double).
/// </summary>
public interface IContinuePlaylistSource
{
    /// <summary>
    /// Raised when playlists are created, edited, or deleted.
    /// </summary>
    event EventHandler? Changed;

    /// <summary>
    /// Reads a user playlist by ID, or returns <see langword="null"/> when the playlist does not exist.
    /// </summary>
    /// <param name="playlistId">
    /// Playlist ID.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels before the read starts.
    /// </param>
    /// <returns>
    /// The playlist metadata and ordered tracks, or <see langword="null"/>.
    /// </returns>
    Task<ContinuePlaylistInfo?> GetPlaylistAsync(long playlistId, CancellationToken cancellationToken = default);
}

/// <summary>
/// SQLite implementation of <see cref="IContinuePlaylistSource"/> that queries <c>playlist</c> and <c>playlist_item</c>
/// when those tables are present in the schema.
/// </summary>
public sealed class DatabaseContinuePlaylistSource : IContinuePlaylistSource
{
    private readonly LibraryDatabase _database;
    private readonly TimeProvider _clock;

    /// <summary>
    /// Creates the playlist lookup over <paramref name="database"/>.
    /// </summary>
    /// <param name="database">
    /// Library database.
    /// </param>
    /// <param name="clock">
    /// Phone time for the current smart selection.
    /// </param>
    public DatabaseContinuePlaylistSource(LibraryDatabase database, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _database = database;
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <summary>
    /// Notifies listeners that playlists changed.
    /// </summary>
    public void NotifyChanged() => Changed?.Invoke(this, EventArgs.Empty);

    /// <inheritdoc />
    public Task<ContinuePlaylistInfo?> GetPlaylistAsync(long playlistId, CancellationToken cancellationToken = default)
    {
        return _database.ReadAsync(connection =>
        {
            var tables = connection.Scalar<long>(
                "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name IN ('playlist', 'playlist_item')");
            if (tables < 2)
            {
                return null;
            }

            var name = connection.Scalar<string>(
                "SELECT name FROM playlist WHERE id = @id",
                ("@id", playlistId));
            if (name is null)
            {
                return null;
            }

            // The playlist of a mix is called by the number the mix has now.
            name = EditionStore.MixPlaylistNames(connection, [playlistId], _clock.GetLocalNow().DateTime).GetValueOrDefault(playlistId, name);

            if (SmartRuleCompiler.Load(connection, playlistId, _clock) is { } smart)
                return new ContinuePlaylistInfo(playlistId, name, smart.Tracks(connection));

            var tracks = connection.Query(
                "SELECT track_id FROM playlist_item WHERE playlist_id = @id AND track_id IS NOT NULL ORDER BY pos",
                r => r.GetInt64(0),
                ("@id", playlistId));

            var artworkId = connection.Scalar<long?>(
                """
                SELECT rel.artwork_id
                FROM playlist_item pi
                JOIN track t ON t.id = pi.track_id
                LEFT JOIN release rel ON rel.id = t.release_id
                WHERE pi.playlist_id = @id AND rel.artwork_id IS NOT NULL
                ORDER BY pi.pos
                LIMIT 1
                """,
                ("@id", playlistId));

            return new ContinuePlaylistInfo(playlistId, name, tracks, artworkId);
        }, cancellationToken);
    }
}

/// <summary>
/// Observable «Продолжить» feed (up to 6 recent playable objects) and resumption entry point for the Home screen.
/// </summary>
public interface IContinueProvider
{
    /// <summary>
    /// Latest loaded items (up to 6, most recent first).
    /// </summary>
    IReadOnlyList<ContinueItem> Items { get; }

    /// <summary>
    /// Raised whenever the visible «Продолжить» feed changes.
    /// </summary>
    event EventHandler<IReadOnlyList<ContinueItem>>? Changed;

    /// <summary>
    /// Loads up to <paramref name="limit"/> recent playable objects, filtering out deleted, hidden, trashed, or empty objects.
    /// </summary>
    /// <param name="limit">
    /// Maximum items to return (default 6).
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels before reading starts.
    /// </param>
    /// <returns>
    /// Filtered recent items, most recent first.
    /// </returns>
    Task<IReadOnlyList<ContinueItem>> GetRecentAsync(int limit = JournalTuning.MaxContinueItems, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the saved place of one object for its page; neither the feed nor the storage is asked.
    /// </summary>
    /// <param name="target">
    /// The object.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The track it stopped at, or <see langword="null"/> when it has no saved place or has played to its end.
    /// </returns>
    Task<long?> GetPlaceAsync(ContinueObjectRef target, CancellationToken cancellationToken = default);

    /// <summary>
    /// Resumes playback of <paramref name="target"/> from its saved track and position via <see cref="IPlaybackService.PlayContext"/>,
    /// preserving the manual upcoming queue and the player's current shuffle setting.
    /// </summary>
    /// <param name="target">
    /// Object to resume.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels before launching playback.
    /// </param>
    /// <returns>
    /// <see langword="true"/> if playback was started; <see langword="false"/> if the object is no longer playable.
    /// </returns>
    Task<bool> ResumeAsync(ContinueObjectRef target, CancellationToken cancellationToken = default);
}

/// <inheritdoc cref="IContinueProvider" />
public sealed class ContinueService : IContinueProvider, IDisposable
{
    /// <summary>
    /// Display title for the «Очередь» continue tile.
    /// </summary>
    public static string QueueTitle => CoreStrings.Queue_Title;

    private readonly LibraryDatabase _database;
    private readonly EditionStore? _editions;
    private readonly EndlessQueue? _radio;
    private readonly ExposureLog? _exposures;
    private readonly ResumePointRepository _repository;
    private readonly ResumePointStore _store;
    private readonly LibraryEvents _libraryEvents;
    private readonly IContinuePlaylistSource _playlists;
    private readonly IPlaybackCatalogue _catalogue;
    private readonly IPlaybackService _playback;
    private readonly ILogger<ContinueService> _logger;
    private readonly IStorageAccess? _storageAccess;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    private IReadOnlyList<ContinueItem> _items = [];
    private volatile bool _pausedForRestore;
    private int _refreshWaits;
    private readonly PlaybackChoices? _choices;

    // The saved place that put the first item on the shelf. For a list of the app the item may be another edition than the one that plays.
    private ResumePointRecord? _firstPlace;

    /// <summary>
    /// Creates the «Продолжить» feed and resumption service.
    /// </summary>
    public ContinueService(
        LibraryDatabase database,
        ResumePointRepository repository,
        ResumePointStore store,
        LibraryEvents libraryEvents,
        IContinuePlaylistSource playlists,
        IPlaybackCatalogue catalogue,
        IPlaybackService playback,
        ILogger<ContinueService> logger,
        IStorageAccess? storageAccess = null, EditionStore? editions = null, EndlessQueue? radio = null, ExposureLog? exposures = null,
        PlaybackChoices? choices = null)
    {
        _choices = choices;
        _database = database;
        _editions = editions;
        _radio = radio;
        _exposures = exposures;
        _repository = repository;
        _store = store;
        _libraryEvents = libraryEvents;
        _playlists = playlists;
        _catalogue = catalogue;
        _playback = playback;
        _logger = logger;
        _storageAccess = storageAccess;

        _store.Changed += OnPointSaved;
        _libraryEvents.Changed += OnLibraryChanged;
        _playlists.Changed += OnSourceChanged;
        if (_storageAccess is not null)
        {
            _storageAccess.Changed += OnSourceChanged;
        }

        if (_editions is not null)
        {
            _editions.NumbersChanged += TriggerBackgroundRefresh;
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<ContinueItem> Items => _items;

    /// <inheritdoc />
    public event EventHandler<IReadOnlyList<ContinueItem>>? Changed;

    /// <inheritdoc />
    public async Task<IReadOnlyList<ContinueItem>> GetRecentAsync(
        int limit = JournalTuning.MaxContinueItems,
        CancellationToken cancellationToken = default)
    {
        if (_pausedForRestore)
        {
            return _items;
        }

        await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReadAsync(limit, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<long?> GetPlaceAsync(ContinueObjectRef target, CancellationToken cancellationToken = default) =>
        _catalogue.CanReadFiles && await _repository.GetAsync(target.ObjectType, target.ObjectId, cancellationToken).ConfigureAwait(false)
            is { Finished: false } point ? point.TrackId : null;

    /// <summary>
    /// Loads the recent objects with the queues that resume them, for a place that shows only a part of the library.
    /// </summary>
    /// <param name="allowed">
    /// Narrows the tracks as in <see cref="ContextAsync" />.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The objects that can be resumed there, most recent first.
    /// </returns>
    public async Task<IReadOnlyList<(ContinueItem Item, QueueContext Queue)>> GetQueuesAsync(
        Func<IReadOnlyList<long>, CancellationToken, Task<IReadOnlyList<long>>> allowed, CancellationToken cancellationToken = default)
    {
        await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return (await CollectAsync(JournalTuning.MaxContinueItems, allowed, cancellationToken).ConfigureAwait(false))
                .Select(found => (found.Item, found.Queue!)).ToArray();
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task<IReadOnlyList<ContinueItem>> ReadAsync(int limit, CancellationToken cancellationToken)
    {
        var found = await CollectAsync(limit, null, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<ContinueItem> results = [.. found.Select(f => f.Item)];

        // Whoever asks for fewer does not change the shelf.
        if (limit < JournalTuning.MaxContinueItems)
        {
            return results;
        }

        // The position inside a track is not shown.
        var visible = !_items.Select(Shown).SequenceEqual(results.Select(Shown));
        _items = results;
        _firstPlace = found.FirstOrDefault().Place;
        if (visible)
        {
            Changed?.Invoke(this, results);
        }

        return results;

        static ContinueItem Shown(ContinueItem item) => item with { PositionMs = 0, UpdatedAtUtc = 0 };
    }

    private async Task<List<(ContinueItem Item, ResumePointRecord Place, QueueContext? Queue)>> CollectAsync(int limit,
        Func<IReadOnlyList<long>, CancellationToken, Task<IReadOnlyList<long>>>? allowed, CancellationToken cancellationToken)
    {
        var points = await _repository.ListRecentAsync(cancellationToken).ConfigureAwait(false);
        var editions = await EditionsAsync(cancellationToken).ConfigureAwait(false);
        var results = new List<(ContinueItem Item, ResumePointRecord Place, QueueContext? Queue)>(Math.Max(0, limit));
        var lists = new HashSet<(string, int)>();

        foreach (var point in points)
        {
            if (results.Count >= limit)
            {
                break;
            }

            // The editions of one list look the same: only the newest one that can play is shown, where the list was last heard. The
            // places in the others stay saved.
            IEnumerable<ResumePointRecord> candidates = [point];
            var isEdition = editions.TryGetValue(TargetOf(point), out var edition);
            if (isEdition)
            {
                if (!lists.Add(edition.List))
                {
                    continue;
                }

                candidates = points.Where(p => editions.TryGetValue(TargetOf(p), out var other) && other.List == edition.List)
                    .OrderByDescending(p => editions[TargetOf(p)].Day, StringComparer.Ordinal);
            }

            foreach (var candidate in candidates)
            {
                if (await TryMaterializeItemAsync(candidate, cancellationToken).ConfigureAwait(false) is not { } item)
                {
                    continue;
                }

                // An edition may have files and still nothing the player begins with: it does not stand in the way of an older one.
                QueueContext? queue = null;
                if ((isEdition || allowed is not null) &&
                    (queue = await QueueAsync(item.Target, allowed, toPlay: false, cancellationToken).ConfigureAwait(false)) is null)
                {
                    continue;
                }

                results.Add((item, point, queue));
                break;
            }
        }

        return results;
    }

    private static ContinueObjectRef TargetOf(ResumePointRecord point) => new(point.ObjectType, point.ObjectId);

    // The saved places that belong to an edition, by the list with its slot and the day; the playlist of an edition is the edition too.
    private Task<Dictionary<ContinueObjectRef, ((string, int) List, string Day)>> EditionsAsync(CancellationToken cancellationToken) =>
        _database.ReadAsync(connection => connection.Query(
            """
            SELECT r.object_type, r.object_id, g.generator, g.slot, g.issue_date
            FROM resume_point r JOIN generated_issue g ON g.id = r.object_id WHERE r.object_type = @edition
            UNION ALL
            SELECT r.object_type, r.object_id, g.generator, g.slot, g.issue_date
            FROM resume_point r JOIN playlist p ON p.id = r.object_id AND p.kind = 'generated'
            JOIN generated_issue g ON g.playlist_id = p.id AND g.created_at = p.created_at WHERE r.object_type = @playlist
            """,
            r => (Target: new ContinueObjectRef(JournalCodes.ParseResumeObjectType(r.GetString(0)), r.GetInt64(1)),
                List: (r.GetString(2), r.GetInt32(3)), Day: r.GetString(4)),
            ("@edition", ResumeObjectType.Edition.ToCode()), ("@playlist", ResumeObjectType.Playlist.ToCode()))
            .GroupBy(row => row.Target).ToDictionary(rows => rows.Key, rows => (rows.First().List, rows.First().Day)), cancellationToken);

    /// <inheritdoc />
    public async Task<bool> ResumeAsync(ContinueObjectRef target, CancellationToken cancellationToken = default)
    {
        // The list is read first: what the owner starts meanwhile is newer than this press.
        var choice = _choices?.Take();
        if (_catalogue.CanReadFiles &&
            await _repository.GetAsync(target.ObjectType, target.ObjectId, cancellationToken).ConfigureAwait(false) is { Radio: { } seed, RadioTitle: { } title })
            return _radio is not null && await _radio.PlayAsync(seed, seed.TitleFor(title), goesOn: true, cancellationToken, choice).ConfigureAwait(false) == RecommendationOutcome.Ready;

        if (await ContextAsync(target, cancellationToken: cancellationToken).ConfigureAwait(false) is not { } context)
        {
            return false;
        }

        await _playback.PlayContext(context with { Choice = choice }).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Builds the queue that resumes <paramref name="target"/> from its saved track and position, without starting it.
    /// </summary>
    /// <param name="target">
    /// Object to resume.
    /// </param>
    /// <param name="allowed">
    /// Narrows the tracks further, or <see langword="null"/>. A track it leaves out counts as unavailable: a saved place in it moves to the
    /// start of the next allowed track.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The queue, or <see langword="null"/> if the object is no longer playable or is a radio: a radio is composed anew only by
    /// <see cref="ResumeAsync"/>.
    /// </returns>
    public Task<QueueContext?> ContextAsync(ContinueObjectRef target,
        Func<IReadOnlyList<long>, CancellationToken, Task<IReadOnlyList<long>>>? allowed = null, CancellationToken cancellationToken = default) =>
        QueueAsync(target, allowed, toPlay: true, cancellationToken);

    private async Task<QueueContext?> QueueAsync(ContinueObjectRef target,
        Func<IReadOnlyList<long>, CancellationToken, Task<IReadOnlyList<long>>>? allowed, bool toPlay, CancellationToken cancellationToken)
    {
        if (!_catalogue.CanReadFiles)
        {
            return null;
        }

        var point = await _repository.GetAsync(target.ObjectType, target.ObjectId, cancellationToken).ConfigureAwait(false);
        if (point is null)
        {
            return null;
        }

        // Composing a radio records what it offers, so reading a queue must not do it.
        if (point.Radio is not null && point.RadioTitle is not null)
            return null;

        long? generatedPlaylist = null;
        QueueSource source;
        IReadOnlyList<CandidateTrack> allCandidates;

        switch (target.ObjectType)
        {
            case ResumeObjectType.Edition:
            {
                if (_editions is null || await _editions.OpenAsync(target.ObjectId, cancellationToken).ConfigureAwait(false) is not { } edition)
                    return null;

                source = EditionCatalog.Source(edition);
                generatedPlaylist = edition.PlaylistId;
                allCandidates = await LoadTrackListCandidatesAsync(edition.Rows.Where(r => r.TrackId.HasValue)
                    .Select(r => r.TrackId!.Value).ToArray(), cancellationToken).ConfigureAwait(false);
                break;
            }

            case ResumeObjectType.Album:
            {
                var album = await LoadAlbumCandidatesAsync(target.ObjectId, cancellationToken).ConfigureAwait(false);
                if (album is null)
                {
                    return null;
                }

                source = new QueueSource(PlaybackSurfaces.Album, target.ObjectId.ToString(CultureInfo.InvariantCulture), album.Value.Title);
                allCandidates = album.Value.Tracks;
                break;
            }

            case ResumeObjectType.Playlist:
            {
                var playlist = await _playlists.GetPlaylistAsync(target.ObjectId, cancellationToken).ConfigureAwait(false);
                if (playlist is null || playlist.TrackIds.Count == 0)
                {
                    return null;
                }

                source = new QueueSource(PlaybackSurfaces.Playlist, target.ObjectId.ToString(CultureInfo.InvariantCulture), playlist.Title);
                generatedPlaylist = target.ObjectId;
                allCandidates = await LoadTrackListCandidatesAsync(playlist.TrackIds, cancellationToken).ConfigureAwait(false);
                break;
            }

            case ResumeObjectType.Queue:
            {
                if (point.SourceTrackIds is not { Count: > 0 } queueIds)
                {
                    return null;
                }

                source = new QueueSource(PlaybackSurfaces.Tracks, null, QueueTitle);
                allCandidates = await LoadTrackListCandidatesAsync(queueIds, cancellationToken).ConfigureAwait(false);
                break;
            }

            default:
                return null;
        }

        if (allowed is not null)
        {
            var kept = (await allowed(allCandidates.Where(c => c.Path is not null).Select(c => c.TrackId).ToArray(), cancellationToken).ConfigureAwait(false)).ToHashSet();
            allCandidates = allCandidates.Select(c => kept.Contains(c.TrackId) ? c : c with { Path = null }).ToArray();
        }

        // The database tells what can play. The storage is asked only about the tracks the player gets at once: it finds out about the others
        // when it comes near them, and asking about every track of a long list takes seconds.
        var listed = Listed();
        var places = generatedPlaylist is { } playlistId && _exposures is not null
            ? await _exposures.EditionAsync(playlistId, listed.TrackIds, cancellationToken).ConfigureAwait(false) : null;

        // A list the app made does not begin with a track the owner disliked.
        var disliked = places is not null || RecommendationSurfaces.IsAutomatic(source.Type) ? _catalogue.DislikedTracks() : null;
        var gone = new HashSet<int>();
        if (FindStart(point, allCandidates, disliked, gone) is not { } start)
        {
            return null;
        }

        if (toPlay)
        {
            LookAround(allCandidates, start.Index, disliked, gone);
            if (gone.Count > 0)
            {
                allCandidates = allCandidates.Select((c, i) => gone.Contains(i) ? c with { Path = null } : c).ToArray();
                listed = Listed();
                places = places is null ? null : await _exposures!.EditionAsync(generatedPlaylist!.Value, listed.TrackIds, cancellationToken).ConfigureAwait(false);
            }
        }

        var context = new QueueContext(
            Source: source,
            TrackIds: listed.TrackIds,
            StartIndex: Array.IndexOf(listed.Indices, start.Index),
            Shuffle: false,
            StartPositionMs: start.PositionMs,
            OriginSurface: PlaybackSurfaces.Continue,
            SourceIndices: listed.Indices) { AsWhole = true };

        if (places is { } origin)
            context = context with { ListId = origin.ListId, ListRows = origin.Rows };

        return context;

        (int[] Indices, long[] TrackIds) Listed()
        {
            var indices = Enumerable.Range(0, allCandidates.Count).Where(i => allCandidates[i].Path is not null).ToArray();
            return (indices, indices.Select(i => allCandidates[i].TrackId).ToArray());
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _store.Changed -= OnPointSaved;
        _libraryEvents.Changed -= OnLibraryChanged;
        _playlists.Changed -= OnSourceChanged;
        if (_storageAccess is not null)
        {
            _storageAccess.Changed -= OnSourceChanged;
        }

        if (_editions is not null)
        {
            _editions.NumbersChanged -= TriggerBackgroundRefresh;
        }
    }

    // The saved track at its place; when it cannot play, the next one that can from its beginning, then the first of the list. A saved track
    // that is no longer in the list gives its place to the one that stands there now.
    private (int Index, long PositionMs)? FindStart(ResumePointRecord point, IReadOnlyList<CandidateTrack> tracks, IReadOnlySet<long>? disliked,
        HashSet<int>? gone = null)
    {
        var saved = point.Finished ? -1
            : point.SourceIndex >= 0 && point.SourceIndex < tracks.Count && tracks[point.SourceIndex].TrackId == point.TrackId ? point.SourceIndex
            : Enumerable.Range(0, tracks.Count).FirstOrDefault(i => tracks[i].TrackId == point.TrackId, -1);
        var files = FilesOf(tracks);
        var from = saved >= 0 ? saved : point.Finished ? 0 : Math.Clamp(point.SourceIndex, 0, tracks.Count);
        foreach (var index in Enumerable.Range(from, tracks.Count - from).Concat(Enumerable.Range(0, from)))
        {
            if (tracks[index].Path is null || disliked?.Contains(tracks[index].TrackId) == true)
            {
                continue;
            }

            if (HasFile(files, tracks[index]))
            {
                return (index, index == saved ? Math.Max(0, point.PositionMs) : 0);
            }

            gone?.Add(index);
        }

        return null;
    }

    // Asks about the tracks the window of the player will hold, here on a worker: the ones that have gone are not in the queue then.
    private void LookAround(IReadOnlyList<CandidateTrack> tracks, int start, IReadOnlySet<long>? disliked, HashSet<int> gone)
    {
        var files = FilesOf(tracks);
        Look(Enumerable.Range(0, start).Reverse(), PlaybackTuning.WindowBehind);
        Look(Enumerable.Range(start + 1, tracks.Count - start - 1), PlaybackTuning.WindowAhead);

        void Look(IEnumerable<int> indices, int wanted)
        {
            var missing = 0;
            foreach (var index in indices.Where(i => tracks[i].Path is not null && !gone.Contains(i) && disliked?.Contains(tracks[i].TrackId) != true))
            {
                if (HasFile(files, tracks[index]))
                {
                    wanted--;
                }
                else
                {
                    gone.Add(index);
                    missing++;
                }

                if (wanted == 0 || missing == PlaybackTuning.WindowGap)
                {
                    return;
                }
            }
        }
    }

    private async Task<ContinueItem?> TryMaterializeItemAsync(ResumePointRecord point, CancellationToken cancellationToken)
    {
        if (point.Radio is not null && point.RadioTitle is { } title)
            return new(point.ObjectType, point.ObjectId, title, null, null, point.TrackId, 0, false, point.UpdatedAtUtc);

        switch (point.ObjectType)
        {
            case ResumeObjectType.Edition:
            {
                // A shelf read needs neither the reasons nor the external offers of the edition.
                var head = await _database.ReadAsync(c => c.Query(
                    $"""
                    SELECT g.generator, g.slot, {Sql.HomeCover}, p.path, g.subtitle, t.id
                    FROM generated_issue g JOIN generated_issue_item i ON i.issue_id = g.id
                    LEFT JOIN release_offer o ON o.id = i.offer_id
                    JOIN v_track_visible t ON t.id = coalesce(i.track_id, o.owned_track_id)
                    JOIN v_track_playable_file p ON p.track_id = t.id
                    JOIN file f ON f.id = p.file_id LEFT JOIN release r ON r.id = t.release_id
                    WHERE g.id = @id ORDER BY i.pos
                    """, r => (List: EditionCatalog.Find(r.GetString(0)), Slot: r.GetInt32(1),
                        Art: r.GetInt64OrNull(2), Path: r.GetString(3), Subtitle: r.GetStringOrNull(4), TrackId: r.GetInt64(5)), ("@id", point.ObjectId)), cancellationToken).ConfigureAwait(false);
                var files = new PlayableFiles(_catalogue, head.Select(r => r.TrackId));
                var row = head.FirstOrDefault(r => HasFile(files, new(r.TrackId, r.Path)));
                if (row.List is null)
                    return null;

                // The tile calls a mix by the number its card on Home has.
                var number = row.List == EditionCatalog.Mix && row.Slot > 0 && _editions is not null
                    ? (await _editions.NumbersAsync(cancellationToken).ConfigureAwait(false)).Of(row.Slot) : (int?)null;
                return new(point.ObjectType, point.ObjectId, "", null, row.Art, point.TrackId, point.PositionMs, point.Finished, point.UpdatedAtUtc)
                    { GeneratedList = row.List, GeneratedSlot = row.Slot, GeneratedNumber = number, GeneratedSubtitle = row.Subtitle };
            }

            case ResumeObjectType.Album:
            {
                var album = await LoadAlbumCandidatesAsync(point.ObjectId, cancellationToken).ConfigureAwait(false);
                if (album is null || FindStart(point, album.Value.Tracks, disliked: null) is null)
                {
                    return null;
                }

                return new ContinueItem(
                    ResumeObjectType.Album,
                    point.ObjectId,
                    album.Value.Title,
                    album.Value.Artist,
                    album.Value.ArtworkId,
                    point.TrackId,
                    point.PositionMs,
                    point.Finished,
                    point.UpdatedAtUtc);
            }

            case ResumeObjectType.Playlist:
            {
                var playlist = await _playlists.GetPlaylistAsync(point.ObjectId, cancellationToken).ConfigureAwait(false);
                if (playlist is null || playlist.TrackIds.Count == 0)
                {
                    return null;
                }

                if (await FirstPlayableAsync(point.TrackId, playlist.TrackIds, cancellationToken).ConfigureAwait(false) is null)
                {
                    return null;
                }

                return new ContinueItem(
                    ResumeObjectType.Playlist,
                    point.ObjectId,
                    playlist.Title,
                    Subtitle: null,
                    playlist.ArtworkId,
                    point.TrackId,
                    point.PositionMs,
                    point.Finished,
                    point.UpdatedAtUtc);
            }

            case ResumeObjectType.Queue:
            {
                if (point.SourceTrackIds is not { Count: > 0 } queueIds)
                {
                    return null;
                }

                // The cover is the one of the saved track while it can play.
                if (await FirstPlayableAsync(point.TrackId, queueIds, cancellationToken).ConfigureAwait(false) is not { } artworkTrackId)
                {
                    return null;
                }

                var artworkId = await _database.ReadAsync(c => c.Scalar<long?>(
                    """
                    SELECT coalesce(rel.artwork_id, f.folder_artwork_id, f.artwork_id)
                    FROM track t
                    LEFT JOIN release rel ON rel.id = t.release_id
                    LEFT JOIN file f ON f.id = (SELECT file_id FROM v_track_playable_file WHERE track_id = t.id)
                    WHERE t.id = @t
                    """,
                    ("@t", artworkTrackId)), cancellationToken).ConfigureAwait(false);

                return new ContinueItem(
                    ResumeObjectType.Queue,
                    0,
                    QueueTitle,
                    Subtitle: null,
                    artworkId,
                    point.TrackId,
                    point.PositionMs,
                    point.Finished,
                    point.UpdatedAtUtc);
            }

            default:
                return null;
        }
    }

    private Task<(string Title, string Artist, long? ArtworkId, IReadOnlyList<CandidateTrack> Tracks)?> LoadAlbumCandidatesAsync(
        long releaseId,
        CancellationToken cancellationToken)
    {
        return _database.ReadAsync<(string, string, long?, IReadOnlyList<CandidateTrack>)?>(connection =>
        {
            var header = connection.Query(
                """
                SELECT r.title, a.name, r.artwork_id
                FROM release r
                JOIN artist a ON a.id = r.album_artist_id
                WHERE r.id = @r AND r.hidden_at IS NULL
                """,
                r => (Title: r.GetString(0), Artist: r.GetString(1), ArtworkId: r.GetInt64OrNull(2)),
                ("@r", releaseId)).FirstOrDefault();

            if (header == default && string.IsNullOrEmpty(header.Title))
            {
                return null;
            }

            var tracks = connection.Query(
                """
                SELECT t.id, s.status, (SELECT p.path FROM v_track_playable_file p WHERE p.track_id = t.id)
                FROM track t
                JOIN v_track_status s ON s.track_id = t.id
                WHERE t.release_id = @r AND t.state <> 'deleted'
                """,
                r => (Id: r.GetInt64(0), Status: r.GetString(1), Path: r.GetStringOrNull(2)),
                ("@r", releaseId)).ToDictionary(t => t.Id);

            if (tracks.Count == 0)
            {
                return null;
            }

            var ordered = ResumePointStore.ReadOrderedAlbumTrackIds(connection, releaseId)
                .Where(tracks.ContainsKey)
                .Select(id => Candidate(id, tracks[id].Status, tracks[id].Path))
                .ToList();

            return (header.Title, header.Artist, header.ArtworkId, ordered);
        }, cancellationToken);
    }

    private Task<IReadOnlyList<CandidateTrack>> LoadTrackListCandidatesAsync(
        IReadOnlyList<long> orderedTrackIds,
        CancellationToken cancellationToken)
    {
        return _database.ReadAsync<IReadOnlyList<CandidateTrack>>(connection =>
        {
            var distinct = orderedTrackIds.Distinct().ToArray();
            if (distinct.Length == 0)
            {
                return [];
            }

            var known = new Dictionary<long, CandidateTrack>(distinct.Length);
            foreach (var chunk in distinct.Chunk(500))
            {
                foreach (var row in ReadStatus(connection, chunk))
                {
                    known[row.Id] = Candidate(row.Id, row.Status, row.Path);
                }
            }

            var result = new List<CandidateTrack>(orderedTrackIds.Count);
            foreach (var id in orderedTrackIds)
            {
                result.Add(known.GetValueOrDefault(id, new CandidateTrack(id, null)));
            }

            return result;
        }, cancellationToken);
    }

    // The saved track, or the first one of the list that can play: a tile does not look for the file of every track of a long list.
    private Task<long?> FirstPlayableAsync(long saved, IReadOnlyList<long> trackIds, CancellationToken cancellationToken)
    {
        return _database.ReadAsync<long?>(connection =>
        {
            foreach (var chunk in (trackIds.Contains(saved) ? trackIds.Prepend(saved) : trackIds).Distinct().Chunk(500))
            {
                var tracks = ReadStatus(connection, chunk).ToDictionary(t => t.Id);
                var files = new PlayableFiles(_catalogue, chunk);
                foreach (var id in chunk)
                {
                    if (tracks.TryGetValue(id, out var track) && HasFile(files, Candidate(id, track.Status, track.Path)))
                    {
                        return id;
                    }
                }
            }

            return null;
        }, cancellationToken);
    }

    private static IReadOnlyList<(long Id, string Status, string? Path)> ReadStatus(SqliteConnection connection, long[] trackIds)
    {
        var (list, parameters) = Sql.InList(trackIds);
        return connection.Query(
            $"""
            SELECT t.id, s.status, (SELECT p.path FROM v_track_playable_file p WHERE p.track_id = t.id)
            FROM track t
            JOIN v_track_status s ON s.track_id = t.id
            WHERE t.id IN {list}
            """,
            r => (Id: r.GetInt64(0), Status: r.GetString(1), Path: r.GetStringOrNull(2)),
            parameters);
    }

    private static CandidateTrack Candidate(long id, string status, string? path) =>
        new(id, status == "visible" && !string.IsNullOrEmpty(path) ? path : null);

    // On the phone each question is a request to the storage, some milliseconds long.
    private bool HasFile(PlayableFiles files, CandidateTrack track) => track.Path is { } path && _catalogue.CanReadFiles && files.Has(track.TrackId, path);

    private PlayableFiles FilesOf(IReadOnlyList<CandidateTrack> tracks) => new(_catalogue, tracks.Select(track => track.TrackId));

    private void OnLibraryChanged(object? sender, LibraryChange e) => TriggerBackgroundRefresh();

    // A place is saved every few seconds of playback. While the same track of the first item plays on, only its position is new: the lists
    // and the files behind the tiles are not read again for it.
    private void OnPointSaved(object? sender, ResumePointRecord? saved)
    {
        if (saved is null || !TryMoveFirst(saved))
        {
            TriggerBackgroundRefresh();
        }
    }

    private bool TryMoveFirst(ResumePointRecord saved)
    {
        if (!_refreshLock.Wait(0))
        {
            return false;
        }

        try
        {
            if (_items is not [var first, ..] || _firstPlace is not { } place || TargetOf(place) != TargetOf(saved) || place.TrackId != saved.TrackId ||
                place.Finished != saved.Finished)
            {
                return false;
            }

            // An older edition plays on: it keeps its list first, and the item stays at its own place.
            if (first.Target != TargetOf(saved))
            {
                return true;
            }

            // A radio is composed anew and has no place to go on from.
            _items = [first with { PositionMs = saved.RadioTitle is null ? saved.PositionMs : 0, UpdatedAtUtc = saved.UpdatedAtUtc }, .. _items.Skip(1)];
            return true;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private void OnSourceChanged(object? sender, EventArgs e) => TriggerBackgroundRefresh();

    internal async Task BeforeRestoreSwitchAsync()
    {
        _pausedForRestore = true;
        await _refreshLock.WaitAsync().ConfigureAwait(false);
    }

    internal async Task AfterRestoreSwitchAsync(bool switched)
    {
        _pausedForRestore = false;
        _refreshLock.Release();
        if (switched)
        {
            await GetRecentAsync().ConfigureAwait(false);
        }
    }

    private void TriggerBackgroundRefresh()
    {
        // One refresh that waits reads everything that changed before it begins: a scan does not line up a refresh for every file.
        if (!_pausedForRestore && Interlocked.Exchange(ref _refreshWaits, 1) == 0)
        {
            _ = RefreshSafelyAsync();
        }
    }

    private async Task RefreshSafelyAsync()
    {
        await _refreshLock.WaitAsync().ConfigureAwait(false);
        try
        {
            Interlocked.Exchange(ref _refreshWaits, 0);
            await ReadAsync(JournalTuning.MaxContinueItems, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Continue feed refresh failed (code {Code}).", "JRN-CONTINUE-REFRESH");
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    // The path is there when the database counts the track as playable.
    private readonly record struct CandidateTrack(long TrackId, string? Path);
}
