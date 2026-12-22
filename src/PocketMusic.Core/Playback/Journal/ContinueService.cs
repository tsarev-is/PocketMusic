using System.Globalization;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.SmartPlaylists;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Text;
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
        IStorageAccess? storageAccess = null, EditionStore? editions = null, EndlessQueue? radio = null, ExposureLog? exposures = null)
    {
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

        _store.Changed += OnSourceChanged;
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
            var points = await _repository.ListRecentAsync(cancellationToken).ConfigureAwait(false);
            var results = new List<ContinueItem>(Math.Max(0, limit));

            foreach (var point in points)
            {
                if (results.Count >= limit)
                {
                    break;
                }

                var item = await TryMaterializeItemAsync(point, cancellationToken).ConfigureAwait(false);
                if (item is not null)
                {
                    results.Add(item);
                }
            }

            if (!_items.SequenceEqual(results))
            {
                _items = results;
                Changed?.Invoke(this, results);
            }

            return results;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<bool> ResumeAsync(ContinueObjectRef target, CancellationToken cancellationToken = default)
    {
        if (_catalogue.CanReadFiles &&
            await _repository.GetAsync(target.ObjectType, target.ObjectId, cancellationToken).ConfigureAwait(false) is { Radio: { } seed, RadioTitle: { } title })
            return _radio is not null && await _radio.PlayAsync(seed, seed.TitleFor(title), goesOn: true, cancellationToken).ConfigureAwait(false) == RecommendationOutcome.Ready;

        if (await ContextAsync(target, cancellationToken: cancellationToken).ConfigureAwait(false) is not { } context)
        {
            return false;
        }

        await _playback.PlayContext(context).ConfigureAwait(false);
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
    public async Task<QueueContext?> ContextAsync(ContinueObjectRef target,
        Func<IReadOnlyList<long>, CancellationToken, Task<IReadOnlyList<long>>>? allowed = null, CancellationToken cancellationToken = default)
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
            var kept = (await allowed(allCandidates.Where(c => c.IsPlayable).Select(c => c.TrackId).ToArray(), cancellationToken).ConfigureAwait(false)).ToHashSet();
            allCandidates = allCandidates.Select(c => c with { IsPlayable = c.IsPlayable && kept.Contains(c.TrackId) }).ToArray();
        }

        var playableIds = new List<long>(allCandidates.Count);
        var playableSourceIndices = new List<int>(allCandidates.Count);
        var rawToPlayableIndex = new int[allCandidates.Count];
        for (var i = 0; i < allCandidates.Count; i++)
        {
            if (allCandidates[i].IsPlayable)
            {
                rawToPlayableIndex[i] = playableIds.Count;
                playableIds.Add(allCandidates[i].TrackId);
                playableSourceIndices.Add(i);
            }
            else
            {
                rawToPlayableIndex[i] = -1;
            }
        }

        var places = generatedPlaylist is { } playlistId && _exposures is not null
            ? await _exposures.EditionAsync(playlistId, playableIds, cancellationToken).ConfigureAwait(false) : null;

        // A list the app made does not go on with a track the owner disliked.
        if (playableIds.Count == 0 || (places is not null || RecommendationSurfaces.IsAutomatic(source.Type)) && _catalogue.DislikedTracks() is { Count: > 0 } disliked && playableIds.All(disliked.Contains))
        {
            return null;
        }

        var (startIndex, startPositionMs) = SelectStartTarget(point, allCandidates, rawToPlayableIndex);
        var context = new QueueContext(
            Source: source,
            TrackIds: playableIds,
            StartIndex: startIndex,
            Shuffle: false,
            StartPositionMs: startPositionMs,
            OriginSurface: PlaybackSurfaces.Continue,
            SourceIndices: playableSourceIndices) { AsWhole = true };

        if (places is { } listed)
            context = context with { ListId = listed.ListId, ListRows = listed.Rows };

        return context;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _store.Changed -= OnSourceChanged;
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

    private static (int StartIndex, long StartPositionMs) SelectStartTarget(
        ResumePointRecord point,
        IReadOnlyList<CandidateTrack> allCandidates,
        int[] rawToPlayableIndex)
    {
        if (point.Finished)
        {
            return (0, 0);
        }

        var rawIndex = -1;
        if (point.SourceIndex >= 0 && point.SourceIndex < allCandidates.Count && allCandidates[point.SourceIndex].TrackId == point.TrackId)
        {
            rawIndex = point.SourceIndex;
        }
        else
        {
            for (var i = 0; i < allCandidates.Count; i++)
            {
                if (allCandidates[i].TrackId == point.TrackId)
                {
                    rawIndex = i;
                    break;
                }
            }
        }

        if (rawIndex >= 0)
        {
            if (rawToPlayableIndex[rawIndex] >= 0)
            {
                return (rawToPlayableIndex[rawIndex], Math.Max(0, point.PositionMs));
            }

            // Saved track is present in the object but unavailable: advance to the next available track after it.
            for (var next = rawIndex + 1; next < allCandidates.Count; next++)
            {
                if (rawToPlayableIndex[next] >= 0)
                {
                    return (rawToPlayableIndex[next], 0);
                }
            }

            return (0, 0);
        }

        // Saved track was removed (for example deleted from a playlist): start from the track now occupying its index or later.
        var searchFrom = Math.Clamp(point.SourceIndex, 0, allCandidates.Count);
        for (var next = searchFrom; next < allCandidates.Count; next++)
        {
            if (rawToPlayableIndex[next] >= 0)
            {
                return (rawToPlayableIndex[next], 0);
            }
        }

        return (0, 0);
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
                    SELECT g.generator, g.slot, {Sql.HomeCover}, p.path, g.subtitle
                    FROM generated_issue g JOIN generated_issue_item i ON i.issue_id = g.id
                    LEFT JOIN release_offer o ON o.id = i.offer_id
                    JOIN v_track_visible t ON t.id = coalesce(i.track_id, o.owned_track_id)
                    JOIN v_track_playable_file p ON p.track_id = t.id
                    JOIN file f ON f.id = p.file_id LEFT JOIN release r ON r.id = t.release_id
                    WHERE g.id = @id ORDER BY i.pos
                    """, r => (List: EditionCatalog.Find(r.GetString(0)), Slot: r.GetInt32(1),
                        Art: r.GetInt64OrNull(2), Path: r.GetString(3), Subtitle: r.GetStringOrNull(4)), ("@id", point.ObjectId)), cancellationToken).ConfigureAwait(false);
                var row = head.FirstOrDefault(r => IsPlayable("visible", r.Path));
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
                if (album is null || !album.Value.Tracks.Any(t => t.IsPlayable))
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

                var tracks = await LoadTrackListCandidatesAsync(playlist.TrackIds, cancellationToken).ConfigureAwait(false);
                if (!tracks.Any(t => t.IsPlayable))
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

                var tracks = await LoadTrackListCandidatesAsync(queueIds, cancellationToken).ConfigureAwait(false);
                var firstPlayable = tracks.FirstOrDefault(t => t.IsPlayable);
                if (firstPlayable == default)
                {
                    return null;
                }

                var artworkTrackId = tracks.Any(t => t.TrackId == point.TrackId && t.IsPlayable)
                    ? point.TrackId
                    : firstPlayable.TrackId;
                var artworkId = await _database.ReadAsync(c => c.Scalar<long?>(
                    """
                    SELECT coalesce(rel.artwork_id, f.folder_artwork_id, f.artwork_id)
                    FROM track t
                    LEFT JOIN release rel ON rel.id = t.release_id
                    LEFT JOIN v_track_playable_file p ON p.track_id = t.id
                    LEFT JOIN file f ON f.id = p.file_id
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

            var rawTracks = connection.Query(
                """
                SELECT t.id, t.disc_no, t.track_no, s.status,
                    (SELECT p.path FROM v_track_playable_file p WHERE p.track_id = t.id)
                FROM track t
                JOIN v_track_status s ON s.track_id = t.id
                WHERE t.release_id = @r AND t.state <> 'deleted'
                """,
                r => (
                    Id: r.GetInt64(0),
                    DiscNo: r.GetInt32OrNull(1),
                    TrackNo: r.GetInt32OrNull(2),
                    Status: r.GetString(3),
                    PlayablePath: r.GetStringOrNull(4)),
                ("@r", releaseId));

            if (rawTracks.Count == 0)
            {
                return null;
            }

            var fileNames = connection.Query(
                """
                SELECT tf.track_id, f.path
                FROM track_file tf
                JOIN file f ON f.id = tf.file_id
                JOIN track t ON t.id = tf.track_id
                WHERE t.release_id = @r
                ORDER BY tf.is_primary DESC, f.id
                """,
                r => (TrackId: r.GetInt64(0), Path: r.GetString(1)),
                ("@r", releaseId))
                .GroupBy(x => x.TrackId)
                .ToDictionary(g => g.Key, g => Path.GetFileName(g.First().Path));

            var ordered = rawTracks
                .OrderBy(t => t.DiscNo ?? 1)
                .ThenBy(t => t.TrackNo ?? int.MaxValue)
                .ThenBy(t => fileNames.GetValueOrDefault(t.Id), NaturalComparer.Instance)
                .ThenBy(t => t.Id)
                .Select(t => new CandidateTrack(t.Id, IsPlayable(t.Status, t.PlayablePath)))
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

            var playability = new Dictionary<long, bool>(distinct.Length);
            foreach (var chunk in distinct.Chunk(500))
            {
                var (list, parameters) = Sql.InList(chunk);
                var rows = connection.Query(
                    $"""
                    SELECT t.id, s.status, (SELECT p.path FROM v_track_playable_file p WHERE p.track_id = t.id)
                    FROM track t
                    JOIN v_track_status s ON s.track_id = t.id
                    WHERE t.id IN {list}
                    """,
                    r => (Id: r.GetInt64(0), Status: r.GetString(1), Path: r.GetStringOrNull(2)),
                    parameters);
                foreach (var row in rows)
                {
                    playability[row.Id] = IsPlayable(row.Status, row.Path);
                }
            }

            var result = new List<CandidateTrack>(orderedTrackIds.Count);
            foreach (var id in orderedTrackIds)
            {
                result.Add(new CandidateTrack(id, playability.GetValueOrDefault(id, false)));
            }

            return result;
        }, cancellationToken);
    }

    private bool IsPlayable(string status, string? path)
    {
        if (status != "visible" || string.IsNullOrEmpty(path))
        {
            return false;
        }

        return _catalogue.CanReadFiles && _catalogue.FileExists(path);
    }

    private void OnLibraryChanged(object? sender, LibraryChange e) => TriggerBackgroundRefresh();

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
        if (!_pausedForRestore)
        {
            _ = RefreshSafelyAsync();
        }
    }

    private async Task RefreshSafelyAsync()
    {
        try
        {
            await GetRecentAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Continue feed refresh failed (code {Code}).", "JRN-CONTINUE-REFRESH");
        }
    }

    private readonly record struct CandidateTrack(long TrackId, bool IsPlayable);
}
