using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Recommendations.Signals;

namespace PocketMusic.Core.Library.Favorites;

/// <summary>
/// Outcome of a ♥ mutation on a track or album.
/// </summary>
/// <param name="IsFavorite">
/// Resulting favorite state (<see langword="true"/> when marked ♥).
/// </param>
/// <param name="Changed">
/// Whether the state actually changed.
/// </param>
/// <param name="UndoToken">
/// Token that restores a removed ♥ with its original timestamp, or <see langword="null"/> when ♥ was added or unchanged.
/// </param>
public readonly record struct FavoriteChangeResult(bool IsFavorite, bool Changed, Guid? UndoToken = null);

/// <summary>
/// One track row in «Любимое» (at most one row per liked recording).
/// </summary>
/// <param name="Track">
/// Chosen available visible track representing the recording.
/// </param>
/// <param name="LikedAtUtc">
/// Timestamp (Unix ms UTC) when ♥ was originally placed on the recording.
/// </param>
/// <param name="Surface">
/// Surface where ♥ was placed.
/// </param>
public sealed record FavoriteTrackRow(TrackRow Track, long LikedAtUtc, string Surface);

/// <summary>
/// One album row in «Любимое» (at most one row per liked release group).
/// </summary>
/// <param name="ReleaseGroupId">
/// Release group ID on which ♥ was placed.
/// </param>
/// <param name="ReleaseId">
/// Representative visible edition (<c>release.id</c>).
/// </param>
/// <param name="Title">
/// Album title.
/// </param>
/// <param name="AlbumArtist">
/// Album artist display name.
/// </param>
/// <param name="Date">
/// Release date, if available.
/// </param>
/// <param name="ArtworkId">
/// Cover artwork ID, if available.
/// </param>
/// <param name="LikedAtUtc">
/// Timestamp (Unix ms UTC) when ♥ was originally placed on the release group.
/// </param>
public sealed record FavoriteAlbumRow(
    long ReleaseGroupId,
    long ReleaseId,
    string Title,
    string AlbumArtist,
    string? Date,
    long? ArtworkId,
    long LikedAtUtc);

/// <summary>
/// Manages ♥ («Любимое») for recordings (tracks) and release groups (albums), maintaining an in-memory O(1) lookup set
/// for list rendering, supporting undo with original timestamp preservation, and recording raw taste signals.
/// </summary>
public interface IFavoritesService
{
    /// <summary>
    /// Adds likes for the supplied tracks in one transaction on the originating surface.
    /// </summary>
    /// <param name="tracks">
    /// Track IDs whose recordings should be marked as favorites.
    /// </param>
    /// <param name="surface">
    /// Playback surface where the user requested the change.
    /// </param>
    Task AddManyAsync(IReadOnlyList<long> tracks, string surface);

    /// <summary>
    /// Raised whenever the set of favorite recordings or albums (or their library visibility) changes.
    /// </summary>
    event EventHandler? Changed;

    /// <summary>
    /// Loads the in-memory favorite sets from the database if not yet loaded.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels before loading starts.
    /// </param>
    /// <returns>
    /// A task that completes once the in-memory sets are populated.
    /// </returns>
    Task EnsureLoadedAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks in O(1) memory whether <paramref name="recordingId"/> is marked ♥.
    /// </summary>
    /// <param name="recordingId">
    /// Recording ID.
    /// </param>
    /// <returns>
    /// <see langword="true"/> if liked; otherwise <see langword="false"/>.
    /// </returns>
    bool IsRecordingFavorite(long recordingId);

    /// <summary>
    /// Checks in O(1) memory whether <paramref name="trackId"/>'s recording is marked ♥.
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    /// <returns>
    /// <see langword="true"/> if the track's recording is liked; otherwise <see langword="false"/>.
    /// </returns>
    bool IsTrackFavorite(long trackId);

    /// <summary>
    /// Checks in O(1) memory whether <paramref name="releaseGroupId"/> is marked ♥.
    /// </summary>
    /// <param name="releaseGroupId">
    /// Release group ID.
    /// </param>
    /// <returns>
    /// <see langword="true"/> if liked; otherwise <see langword="false"/>.
    /// </returns>
    bool IsAlbumFavorite(long releaseGroupId);

    /// <summary>
    /// Checks in O(1) memory whether <paramref name="releaseId"/>'s release group is marked ♥.
    /// </summary>
    /// <param name="releaseId">
    /// Release (edition) ID.
    /// </param>
    /// <returns>
    /// <see langword="true"/> if the release belongs to a liked release group; otherwise <see langword="false"/>.
    /// </returns>
    bool IsReleaseFavorite(long releaseId);

    /// <summary>
    /// Toggles ♥ on <paramref name="trackId"/>'s recording with <c>context_track_id = trackId</c>.
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    /// <param name="surface">
    /// Surface where the toggle occurred.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// Resulting state and optional undo token when ♥ was removed.
    /// </returns>
    Task<FavoriteChangeResult> ToggleAsync(long trackId, string surface, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds ♥ on <paramref name="trackId"/>'s recording without removing an existing ♥ (used by double-tapping artwork).
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    /// <param name="surface">
    /// Surface where the double-tap occurred.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// Resulting state (<c>IsFavorite = true</c>, <c>Changed = false</c> if already liked).
    /// </returns>
    Task<FavoriteChangeResult> AddAsync(long trackId, string surface, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes ♥ from <paramref name="trackId"/>'s recording and returns an undo token («Убрать из любимого»).
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// Resulting state and undo token if ♥ was removed.
    /// </returns>
    Task<FavoriteChangeResult> RemoveAsync(long trackId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Toggles ♥ on an album release group (<paramref name="releaseGroupId"/>) without marking its tracks.
    /// </summary>
    /// <param name="releaseGroupId">
    /// Release group ID.
    /// </param>
    /// <param name="surface">
    /// Surface where the action occurred.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// Resulting state and optional undo token when removed.
    /// </returns>
    Task<FavoriteChangeResult> ToggleAlbumAsync(long releaseGroupId, string surface, CancellationToken cancellationToken = default);

    /// <summary>
    /// Toggles ♥ on an album given a <c>release.id</c> (creating an on-demand local release group when tags carried no release-group MBID).
    /// </summary>
    /// <param name="releaseId">
    /// Release ID.
    /// </param>
    /// <param name="surface">
    /// Surface where the action occurred.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// Resulting state and optional undo token when removed.
    /// </returns>
    Task<FavoriteChangeResult> ToggleReleaseAsync(long releaseId, string surface, CancellationToken cancellationToken = default);

    /// <summary>
    /// Restores a removed ♥ reaction identified by <paramref name="undoToken"/> with its original timestamp.
    /// </summary>
    /// <param name="undoToken">
    /// Undo token from <see cref="ToggleAsync"/>, <see cref="RemoveAsync"/>, <see cref="ToggleAlbumAsync"/>, or <see cref="ToggleReleaseAsync"/>.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// <see langword="true"/> if the reaction was restored; otherwise <see langword="false"/>.
    /// </returns>
    Task<bool> UndoAsync(Guid undoToken, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists «Любимое» tracks: one row per liked recording (choosing <c>context_track_id</c> when visible and available,
    /// otherwise the earliest added visible available track of the recording), excluding hidden and trashed tracks,
    /// ordered by ♥ timestamp descending.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels before reading starts.
    /// </param>
    /// <returns>
    /// Favorite tracks, most recently liked first.
    /// </returns>
    Task<IReadOnlyList<FavoriteTrackRow>> GetFavoriteTracksAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists «Любимое» albums: one row per liked release group, excluding hidden or empty albums, ordered by ♥ timestamp descending.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels before reading starts.
    /// </param>
    /// <returns>
    /// Favorite albums, most recently liked first.
    /// </returns>
    Task<IReadOnlyList<FavoriteAlbumRow>> GetFavoriteAlbumsAsync(CancellationToken cancellationToken = default);
}

/// <inheritdoc cref="IFavoritesService" />
public sealed class FavoritesService : IFavoritesService, IDisposable
{
    internal const string PreferredTrack = """
        coalesce(
                        (SELECT t.id FROM track t JOIN v_track_status s ON s.track_id = t.id
                         WHERE t.id = fb.context_track_id AND t.recording_id = fb.target_id AND s.status = 'visible'),
                        (SELECT t.id FROM track t JOIN v_track_status s ON s.track_id = t.id
                         WHERE t.recording_id = fb.target_id AND s.status = 'visible'
                         ORDER BY t.added_at ASC, t.id ASC
                         LIMIT 1)
                    )
        """;

    internal const string PreferredAlbum = """
        (
                SELECT r2.id
                FROM release r2
                WHERE r2.release_group_id = fb.target_id
                  AND r2.hidden_at IS NULL
                  AND EXISTS (
                      SELECT 1 FROM track t JOIN v_track_status s ON s.track_id = t.id
                      WHERE t.release_id = r2.id AND s.status IN ('visible', 'missing'))
                ORDER BY
                    EXISTS (
                        SELECT 1 FROM track t2 JOIN v_track_status s2 ON s2.track_id = t2.id
                        WHERE t2.release_id = r2.id AND s2.status = 'visible') DESC,
                    r2.created_at ASC,
                    r2.id ASC
                LIMIT 1
            )
        """;

    private const int MaxUndoEntries = 64;

    private readonly LibraryDbWriter _writer;
    private readonly ReactionSignalService _signals;
    private readonly LibraryEvents _libraryEvents;
    private readonly Lock _snapshotLock = new();
    private readonly Lock _loadLock = new();
    private readonly SemaphoreSlim _readerGate = new(1, 1);
    private readonly Dictionary<(FeedbackTargetType Type, long Id), (long Seq, bool IsLiked)> _entityCommits = [];
    private readonly ConcurrentDictionary<Guid, UndoEntry> _undoRecords = new();
    private readonly ConcurrentQueue<Guid> _undoOrder = new();

    private volatile InMemoryState _state = InMemoryState.Empty;
    private volatile bool _loaded;
    private volatile bool _disposed;
    private volatile bool _pausedForRestore;
    private Task? _initialLoadTask;
    private long _writerSequence;
    private int _refreshWaits;
    private long _fullSnapshotSequence = -1;

    /// <summary>
    /// Creates the favorites service.
    /// </summary>
    public FavoritesService(
        LibraryDbWriter writer,
        ReactionSignalService signals,
        LibraryEvents libraryEvents)
    {
        _writer = writer;
        _signals = signals;
        _libraryEvents = libraryEvents;
        _libraryEvents.Changed += OnLibraryChanged;
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <summary>
    /// Raised when the owner puts a ♥ on a track outside the collection: it is kept, so it has to be downloaded. The number is negative.
    /// </summary>
    public event Action<long>? NetworkTrackLiked;

    /// <inheritdoc />
    public Task EnsureLoadedAsync(CancellationToken cancellationToken = default)
    {
        if (_loaded)
        {
            return Task.CompletedTask;
        }

        Task task;
        lock (_loadLock)
        {
            if (_loaded)
            {
                return Task.CompletedTask;
            }

            // A load that ended without the hearts (it failed, or a restore changed the database after it) is begun anew.
            if (_initialLoadTask is null or { IsCompleted: true })
            {
                _initialLoadTask = InitialLoadCoreAsync();
            }

            task = _initialLoadTask;
        }

        return cancellationToken.CanBeCanceled ? task.WaitAsync(cancellationToken) : task;
    }

    /// <inheritdoc />
    public bool IsRecordingFavorite(long recordingId)
    {
        TriggerInitialLoadIfNeeded();
        return _state.Recordings.Contains(recordingId);
    }

    /// <inheritdoc />
    public bool IsTrackFavorite(long trackId)
    {
        TriggerInitialLoadIfNeeded();
        var current = _state;
        if (NetworkTracks.NetworkTrackIds.IsNetwork(trackId))
        {
            return current.Recordings.Contains(trackId);
        }

        return current.TrackToRecording.TryGetValue(trackId, out var recordingId)
            && current.Recordings.Contains(recordingId);
    }

    /// <inheritdoc />
    public bool IsAlbumFavorite(long releaseGroupId)
    {
        TriggerInitialLoadIfNeeded();
        return _state.ReleaseGroups.Contains(releaseGroupId);
    }

    /// <inheritdoc />
    public bool IsReleaseFavorite(long releaseId)
    {
        TriggerInitialLoadIfNeeded();
        var current = _state;
        return current.ReleaseToGroup.TryGetValue(releaseId, out var groupId)
            && current.ReleaseGroups.Contains(groupId);
    }

    /// <inheritdoc />
    public async Task<FavoriteChangeResult> ToggleAsync(long trackId, string surface, CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var normalizedSurface = ReactionSignalService.NormalizeSurface(surface);
        var outcome = await _writer.ExecuteAsync(connection =>
        {
            var recordingId = RecordingOf(connection, trackId);
            if (recordingId is not { } recId)
            {
                return default(MutationCommit);
            }

            var siblingTracks = QueryTracksForRecording(connection, recId);
            var existing = FeedbackRepository.FindCore(connection, FeedbackTargetType.Recording, recId, FeedbackKind.Like);
            if (existing is not null)
            {
                connection.Execute("DELETE FROM feedback WHERE id = @id", ("@id", existing.Id));
                Sources.Imports.TransferContributions.OwnerHeart(connection, recId, removed: true);
                var seq = Interlocked.Increment(ref _writerSequence);
                return new MutationCommit(
                    HasTarget: true,
                    Seq: seq,
                    TargetType: FeedbackTargetType.Recording,
                    TargetId: recId,
                    IsFavorite: false,
                    Changed: true,
                    Removed: existing,
                    SiblingIds: siblingTracks,
                    UndoReleaseId: null);
            }

            var now = _signals.NowUtcMs();
            var (_, added) = FeedbackRepository.AddIfMissingCore(
                connection,
                FeedbackTargetType.Recording,
                recId,
                FeedbackKind.Like,
                now,
                normalizedSurface,
                trackId);
            Sources.Imports.TransferContributions.OwnerHeart(connection, recId, removed: false);
            var addSeq = Interlocked.Increment(ref _writerSequence);
            return new MutationCommit(
                HasTarget: true,
                Seq: addSeq,
                TargetType: FeedbackTargetType.Recording,
                TargetId: recId,
                IsFavorite: true,
                Changed: added,
                Removed: null,
                SiblingIds: siblingTracks,
                UndoReleaseId: null);
        }, cancellationToken).ConfigureAwait(false);

        return PublishCommitOutcome(outcome);
    }

    /// <inheritdoc />
    public async Task<FavoriteChangeResult> AddAsync(long trackId, string surface, CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var normalizedSurface = ReactionSignalService.NormalizeSurface(surface);
        var outcome = await _writer.ExecuteAsync(connection => AddTrack(connection, trackId, normalizedSurface), cancellationToken)
            .ConfigureAwait(false);
        return PublishCommitOutcome(outcome);
    }

    /// <inheritdoc />
    public async Task AddManyAsync(IReadOnlyList<long> tracks, string surface)
    {
        await _writer.Ready.ConfigureAwait(false);
        var normalized = ReactionSignalService.NormalizeSurface(surface);
        var commits = await _writer.ExecuteAsync(c => tracks.Distinct().Select(id => AddTrack(c, id, normalized)).ToList())
            .ConfigureAwait(false);
        foreach (var commit in commits.Where(commit => commit.HasTarget))
            PublishMutation(commit.Seq, commit.TargetType, commit.TargetId, commit.IsFavorite, commit.SiblingIds);
        if (commits.Any(commit => commit.Changed)) Changed?.Invoke(this, EventArgs.Empty);
    }

    private MutationCommit AddTrack(SqliteConnection connection, long trackId, string normalizedSurface)
    {
        var recordingId = RecordingOf(connection, trackId);
        if (recordingId is not { } recId)
        {
            return default(MutationCommit);
        }

        var siblingTracks = QueryTracksForRecording(connection, recId);
        var now = _signals.NowUtcMs();
        var (_, added) = FeedbackRepository.AddIfMissingCore(
            connection,
            FeedbackTargetType.Recording,
            recId,
            FeedbackKind.Like,
            now,
            normalizedSurface,
            trackId);
        Sources.Imports.TransferContributions.OwnerHeart(connection, recId, removed: false);
        var seq = Interlocked.Increment(ref _writerSequence);
        return new MutationCommit(
            HasTarget: true,
            Seq: seq,
            TargetType: FeedbackTargetType.Recording,
            TargetId: recId,
            IsFavorite: true,
            Changed: added,
            Removed: null,
            SiblingIds: siblingTracks,
            UndoReleaseId: null);
    }

    /// <inheritdoc />
    public async Task<FavoriteChangeResult> RemoveAsync(long trackId, CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var outcome = await _writer.ExecuteAsync(connection =>
        {
            var recordingId = RecordingOf(connection, trackId);
            if (recordingId is not { } recId)
            {
                return default(MutationCommit);
            }

            var siblingTracks = QueryTracksForRecording(connection, recId);
            var removed = FeedbackRepository.RemoveCore(connection, FeedbackTargetType.Recording, recId, FeedbackKind.Like);
            if (removed is not null)
                Sources.Imports.TransferContributions.OwnerHeart(connection, recId, removed: true);
            var seq = Interlocked.Increment(ref _writerSequence);
            return new MutationCommit(
                HasTarget: true,
                Seq: seq,
                TargetType: FeedbackTargetType.Recording,
                TargetId: recId,
                IsFavorite: false,
                Changed: removed is not null,
                Removed: removed,
                SiblingIds: siblingTracks,
                UndoReleaseId: null);
        }, cancellationToken).ConfigureAwait(false);

        return PublishCommitOutcome(outcome);
    }

    /// <inheritdoc />
    public async Task<FavoriteChangeResult> ToggleAlbumAsync(
        long releaseGroupId,
        string surface,
        CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var normalizedSurface = ReactionSignalService.NormalizeSurface(surface);
        var outcome = await _writer.ExecuteAsync(connection =>
        {
            var siblingReleases = QueryReleasesForGroup(connection, releaseGroupId);
            var anchorReleaseId = siblingReleases.Count > 0 ? (long?)siblingReleases[0] : null;
            return ToggleReleaseGroupCore(connection, releaseGroupId, normalizedSurface, siblingReleases, anchorReleaseId);
        }, cancellationToken).ConfigureAwait(false);

        return PublishCommitOutcome(outcome);
    }

    /// <inheritdoc />
    public async Task<FavoriteChangeResult> ToggleReleaseAsync(
        long releaseId,
        string surface,
        CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var normalizedSurface = ReactionSignalService.NormalizeSurface(surface);
        var outcome = await _writer.ExecuteAsync(connection =>
        {
            var groupId = EnsureReleaseGroupCore(connection, releaseId);
            if (groupId is not { } rgId)
            {
                return default(MutationCommit);
            }

            var siblingReleases = QueryReleasesForGroup(connection, rgId);
            return ToggleReleaseGroupCore(connection, rgId, normalizedSurface, siblingReleases, releaseId);
        }, cancellationToken).ConfigureAwait(false);

        return PublishCommitOutcome(outcome);
    }

    /// <inheritdoc />
    public async Task<bool> UndoAsync(Guid undoToken, CancellationToken cancellationToken = default)
    {
        if (!_undoRecords.TryGetValue(undoToken, out var entry))
        {
            return false;
        }

        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var outcome = await _writer.ExecuteAsync(connection =>
        {
            var record = entry.Record;
            if (record.TargetType == FeedbackTargetType.ReleaseGroup)
            {
                var groupExists = connection.Scalar<long>(
                    "SELECT EXISTS(SELECT 1 FROM release_group WHERE id = @id)",
                    ("@id", record.TargetId)) != 0;
                if (!groupExists && entry.AnchorReleaseId is { } relId)
                {
                    var reconciledGroupId = connection.Scalar<long?>(
                        "SELECT release_group_id FROM release WHERE id = @r",
                        ("@r", relId));
                    if (reconciledGroupId is { } rgId)
                    {
                        record = record with { TargetId = rgId };
                    }
                }
            }

            var restored = FeedbackRepository.RestoreCore(connection, record);
            var alreadyLiked = !restored
                && FeedbackRepository.FindCore(connection, record.TargetType, record.TargetId, record.Kind) is not null;
            var siblings = record.TargetType == FeedbackTargetType.Recording
                ? QueryTracksForRecording(connection, record.TargetId)
                : QueryReleasesForGroup(connection, record.TargetId);
            var seq = Interlocked.Increment(ref _writerSequence);
            return (Seq: seq, Record: record, Restored: restored, AlreadyLiked: alreadyLiked, Siblings: siblings);
        }, cancellationToken).ConfigureAwait(false);

        if (outcome.Restored || outcome.AlreadyLiked)
        {
            _undoRecords.TryRemove(undoToken, out _);
        }

        if (outcome.Restored)
        {
            PublishMutation(outcome.Seq, outcome.Record.TargetType, outcome.Record.TargetId, isLiked: true, outcome.Siblings);
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return outcome.Restored;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<FavoriteTrackRow>> GetFavoriteTracksAsync(CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync<IReadOnlyList<FavoriteTrackRow>>(connection =>
        {
            var chosen = connection.Query(
                $"""
                SELECT
                    {PreferredTrack} AS chosen_track_id,
                    fb.created_at_utc,
                    fb.surface
                FROM feedback fb
                WHERE fb.target_type = 'recording' AND fb.kind = 'like'
                ORDER BY fb.created_at_utc DESC, fb.id DESC
                """,
                r => (TrackId: r.GetInt64OrNull(0), LikedAt: r.GetInt64(1), Surface: r.GetString(2)))
                .Where(x => x.TrackId.HasValue)
                .Select(x => (TrackId: x.TrackId!.Value, x.LikedAt, x.Surface))
                .ToList();

            if (chosen.Count == 0)
            {
                return [];
            }

            var tracksById = new Dictionary<long, TrackRow>(chosen.Count);
            foreach (var chunk in chosen.Select(c => c.TrackId).Distinct().Chunk(500))
            {
                var (list, parameters) = Sql.InList(chunk);
                var rows = connection.Query(
                    $"""
                    SELECT t.id, t.recording_id, coalesce(t.title_override, rec.title), t.release_id, rel.title, t.disc_no, t.track_no,
                        t.added_at, t.state, t.trashed_at, s.status,
                        (SELECT path FROM v_track_playable_file p WHERE p.track_id = t.id),
                        (SELECT count(*) FROM track_file tf WHERE tf.track_id = t.id),
                        (SELECT group_concat(name, char(31)) FROM (
                            SELECT a.name FROM recording_credit ra JOIN artist a ON a.id = ra.artist_id
                            WHERE ra.recording_id = t.recording_id ORDER BY ra.position))
                    FROM track t
                    JOIN recording rec ON rec.id = t.recording_id
                    LEFT JOIN release rel ON rel.id = t.release_id
                    JOIN v_track_status s ON s.track_id = t.id
                    WHERE t.id IN {list}
                    """,
                    ReadTrackRow,
                    parameters);
                foreach (var row in rows)
                {
                    tracksById[row.Id] = row;
                }
            }

            var result = new List<FavoriteTrackRow>(chosen.Count);
            foreach (var item in chosen)
            {
                if (tracksById.TryGetValue(item.TrackId, out var track))
                {
                    result.Add(new FavoriteTrackRow(track, item.LikedAt, item.Surface));
                }
            }

            return result;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<FavoriteAlbumRow>> GetFavoriteAlbumsAsync(CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync<IReadOnlyList<FavoriteAlbumRow>>(connection => connection.Query(
            $"""
            SELECT fb.target_id, r.id, r.title, a.name, r.date, r.artwork_id, fb.created_at_utc
            FROM feedback fb
            JOIN release r ON r.id = {PreferredAlbum}
            JOIN artist a ON a.id = r.album_artist_id
            WHERE fb.target_type = 'release_group' AND fb.kind = 'like'
            ORDER BY fb.created_at_utc DESC, fb.id DESC
            """,
            r => new FavoriteAlbumRow(
                r.GetInt64(0),
                r.GetInt64(1),
                r.GetString(2),
                r.GetString(3),
                r.GetStringOrNull(4),
                r.GetInt64OrNull(5),
                r.GetInt64(6))), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _disposed = true;
        _libraryEvents.Changed -= OnLibraryChanged;
    }

    /// <summary>
    /// Called when the reader has its turn and before it reads (tests that hold or fail a read).
    /// </summary>
    internal Func<Task>? BeforeRead { get; set; }

    /// <summary>
    /// Reloads the in-memory hearts after another writer changed <c>feedback</c>.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the read.
    /// </param>
    /// <returns>
    /// A task that completes when the snapshot matches the database.
    /// </returns>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        await ReloadMapAsync(cancellationToken).ConfigureAwait(false);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal async Task ReloadMapAsync(CancellationToken cancellationToken = default, Func<Task>? afterReadHook = null)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        await _readerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        InMemoryState loaded;
        long seqBeforeRead;
        try
        {
            if (BeforeRead is { } hook)
            {
                await hook().ConfigureAwait(false);
            }

            // What changes from here on needs a read of its own.
            Interlocked.Exchange(ref _refreshWaits, 0);
            seqBeforeRead = Volatile.Read(ref _writerSequence);
            loaded = await _writer.Database.ReadAsync(ReadInMemoryState, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _readerGate.Release();
        }

        if (afterReadHook is not null)
        {
            await afterReadHook().ConfigureAwait(false);
        }

        PublishFullSnapshot(seqBeforeRead, loaded);
    }

    internal async Task BeforeRestoreSwitchAsync()
    {
        _pausedForRestore = true;
        await _readerGate.WaitAsync().ConfigureAwait(false);
    }

    internal async Task AfterRestoreSwitchAsync(bool switched)
    {
        if (switched)
        {
            _undoRecords.Clear();
            while (_undoOrder.TryDequeue(out _))
            {
            }

            lock (_snapshotLock)
            {
                _entityCommits.Clear();
                _fullSnapshotSequence = -1;
                _state = InMemoryState.Empty;
                _loaded = false;
            }
        }

        _pausedForRestore = false;
        _readerGate.Release();

        if (switched && !_disposed)
        {
            await ReloadMapAsync().ConfigureAwait(false);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private MutationCommit ToggleReleaseGroupCore(
        SqliteConnection connection,
        long releaseGroupId,
        string normalizedSurface,
        IReadOnlyList<long> siblingReleases,
        long? anchorReleaseId)
    {
        var existing = FeedbackRepository.FindCore(connection, FeedbackTargetType.ReleaseGroup, releaseGroupId, FeedbackKind.Like);
        if (existing is not null)
        {
            connection.Execute("DELETE FROM feedback WHERE id = @id", ("@id", existing.Id));
            var seq = Interlocked.Increment(ref _writerSequence);
            return new MutationCommit(
                HasTarget: true,
                Seq: seq,
                TargetType: FeedbackTargetType.ReleaseGroup,
                TargetId: releaseGroupId,
                IsFavorite: false,
                Changed: true,
                Removed: existing,
                SiblingIds: siblingReleases,
                UndoReleaseId: anchorReleaseId);
        }

        var now = _signals.NowUtcMs();
        var (_, added) = FeedbackRepository.AddIfMissingCore(
            connection,
            FeedbackTargetType.ReleaseGroup,
            releaseGroupId,
            FeedbackKind.Like,
            now,
            normalizedSurface,
            contextTrackId: null);
        var addSeq = Interlocked.Increment(ref _writerSequence);
        return new MutationCommit(
            HasTarget: true,
            Seq: addSeq,
            TargetType: FeedbackTargetType.ReleaseGroup,
            TargetId: releaseGroupId,
            IsFavorite: true,
            Changed: added,
            Removed: null,
            SiblingIds: siblingReleases,
            UndoReleaseId: anchorReleaseId);
    }

    internal static long? EnsureReleaseGroupCore(SqliteConnection connection, long releaseId)
    {
        var release = connection.Query(
            "SELECT release_group_id, title, title_norm, album_artist_id, date FROM release WHERE id = @r",
            r => (GroupId: r.GetInt64OrNull(0), Title: r.GetString(1), TitleNorm: r.GetString(2), ArtistId: r.GetInt64(3), Date: r.GetStringOrNull(4)),
            ("@r", releaseId)).FirstOrDefault();

        if (release == default && string.IsNullOrEmpty(release.Title))
        {
            return null;
        }

        if (release.GroupId is { } existingGroup)
        {
            return existingGroup;
        }

        var siblingGroup = connection.Scalar<long?>(
            """
            SELECT release_group_id FROM release
            WHERE album_artist_id = @a AND title_norm = @tn AND release_group_id IS NOT NULL
            ORDER BY id LIMIT 1
            """,
            ("@a", release.ArtistId),
            ("@tn", release.TitleNorm));
        if (siblingGroup is { } sharedGroup)
        {
            connection.Execute(
                "UPDATE release SET release_group_id = @g WHERE album_artist_id = @a AND title_norm = @tn AND release_group_id IS NULL",
                ("@g", sharedGroup),
                ("@a", release.ArtistId),
                ("@tn", release.TitleNorm));
            return sharedGroup;
        }

        var localKey = LibraryIndexer.LocalReleaseGroupKey(release.ArtistId, release.TitleNorm);
        connection.Execute(
            """
            INSERT INTO release_group (mbid, local_key, title, first_release_date, artist_id)
            VALUES (NULL, @lk, @t, @d, @a)
            ON CONFLICT (local_key) DO NOTHING
            """,
            ("@lk", localKey),
            ("@t", release.Title),
            ("@d", release.Date),
            ("@a", release.ArtistId));
        var groupId = connection.Scalar<long>("SELECT id FROM release_group WHERE local_key = @lk", ("@lk", localKey));
        connection.Execute(
            "UPDATE release SET release_group_id = @g WHERE album_artist_id = @a AND title_norm = @tn AND release_group_id IS NULL",
            ("@g", groupId),
            ("@a", release.ArtistId),
            ("@tn", release.TitleNorm));
        return groupId;
    }

    // A network track stands for its recording itself; one that was downloaded meanwhile is the track of the library.
    private static long? RecordingOf(SqliteConnection connection, long trackId) => connection.Scalar<long?>(NetworkTracks.NetworkTrackIds.IsNetwork(trackId)
        ? "SELECT coalesce(t.recording_id, -n.num) FROM network_track n LEFT JOIN track t ON t.id = n.owned_track_id WHERE n.num = -@t"
        : "SELECT recording_id FROM track WHERE id = @t", ("@t", trackId));

    private static IReadOnlyList<long> QueryTracksForRecording(SqliteConnection connection, long recordingId)
    {
        return connection.Query(
            "SELECT id FROM track WHERE recording_id = @rec",
            r => r.GetInt64(0),
            ("@rec", recordingId));
    }

    private static IReadOnlyList<long> QueryReleasesForGroup(SqliteConnection connection, long releaseGroupId)
    {
        return connection.Query(
            "SELECT id FROM release WHERE release_group_id = @g",
            r => r.GetInt64(0),
            ("@g", releaseGroupId));
    }

    private FavoriteChangeResult PublishCommitOutcome(MutationCommit outcome)
    {
        if (!outcome.HasTarget)
        {
            return new FavoriteChangeResult(false, false);
        }

        Guid? undoToken = null;
        if (outcome.Removed is not null)
        {
            undoToken = StoreUndo(outcome.Removed, outcome.UndoReleaseId);
        }

        PublishMutation(outcome.Seq, outcome.TargetType, outcome.TargetId, outcome.IsFavorite, outcome.SiblingIds);
        if (outcome.Changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
            if (outcome is { IsFavorite: true, TargetType: FeedbackTargetType.Recording } && NetworkTracks.NetworkTrackIds.IsNetwork(outcome.TargetId))
            {
                NetworkTrackLiked?.Invoke(outcome.TargetId);
            }
        }

        return new FavoriteChangeResult(outcome.IsFavorite, outcome.Changed, undoToken);
    }

    private Guid StoreUndo(FeedbackRecord removed, long? anchorReleaseId)
    {
        var token = Guid.NewGuid();
        _undoRecords[token] = new UndoEntry(removed, anchorReleaseId);
        _undoOrder.Enqueue(token);
        while (_undoOrder.Count > MaxUndoEntries && _undoOrder.TryDequeue(out var oldest))
        {
            _undoRecords.TryRemove(oldest, out _);
        }

        return token;
    }

    private void TriggerInitialLoadIfNeeded()
    {
        if (!_loaded && !_disposed && !_pausedForRestore)
        {
            _ = ObserveBackgroundLoadAsync();
        }
    }

    private async Task ObserveBackgroundLoadAsync()
    {
        try
        {
            await EnsureLoadedAsync().ConfigureAwait(false);
        }
        catch
        {
            // Disposed or database shutting down during background warm-up.
        }
    }

    private async Task InitialLoadCoreAsync()
    {
        try
        {
            await ReloadMapAsync(CancellationToken.None).ConfigureAwait(false);
            if (!_disposed)
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
        catch
        {
            lock (_loadLock)
            {
                _initialLoadTask = null;
            }

            throw;
        }
    }

    private void PublishMutation(
        long seq,
        FeedbackTargetType targetType,
        long targetId,
        bool isLiked,
        IReadOnlyList<long> siblingIds)
    {
        lock (_snapshotLock)
        {
            var nextState = _state;
            if (targetType == FeedbackTargetType.Recording)
            {
                if (siblingIds.Count > 0)
                {
                    var builder = nextState.TrackToRecording.ToBuilder();
                    foreach (var trackId in siblingIds)
                    {
                        builder[trackId] = targetId;
                    }

                    nextState = nextState with { TrackToRecording = builder.ToImmutable() };
                }

                if (!_entityCommits.TryGetValue((targetType, targetId), out var prev) || seq >= prev.Seq)
                {
                    _entityCommits[(targetType, targetId)] = (seq, isLiked);
                    nextState = nextState with
                    {
                        Recordings = isLiked ? nextState.Recordings.Add(targetId) : nextState.Recordings.Remove(targetId),
                    };
                }
            }
            else if (targetType == FeedbackTargetType.ReleaseGroup)
            {
                if (siblingIds.Count > 0)
                {
                    var builder = nextState.ReleaseToGroup.ToBuilder();
                    foreach (var releaseId in siblingIds)
                    {
                        builder[releaseId] = targetId;
                    }

                    nextState = nextState with { ReleaseToGroup = builder.ToImmutable() };
                }

                if (!_entityCommits.TryGetValue((targetType, targetId), out var prev) || seq >= prev.Seq)
                {
                    _entityCommits[(targetType, targetId)] = (seq, isLiked);
                    nextState = nextState with
                    {
                        ReleaseGroups = isLiked ? nextState.ReleaseGroups.Add(targetId) : nextState.ReleaseGroups.Remove(targetId),
                    };
                }
            }

            _state = nextState;
        }
    }

    private void PublishFullSnapshot(long seqBeforeRead, InMemoryState loaded)
    {
        lock (_snapshotLock)
        {
            if (seqBeforeRead < _fullSnapshotSequence)
            {
                return;
            }

            _fullSnapshotSequence = seqBeforeRead;

            var recordings = loaded.Recordings.ToBuilder();
            var groups = loaded.ReleaseGroups.ToBuilder();
            foreach (var ((type, id), commit) in _entityCommits)
            {
                if (commit.Seq >= seqBeforeRead)
                {
                    if (type == FeedbackTargetType.Recording)
                    {
                        if (commit.IsLiked)
                        {
                            recordings.Add(id);
                        }
                        else
                        {
                            recordings.Remove(id);
                        }
                    }
                    else if (type == FeedbackTargetType.ReleaseGroup)
                    {
                        if (commit.IsLiked)
                        {
                            groups.Add(id);
                        }
                        else
                        {
                            groups.Remove(id);
                        }
                    }
                }
            }

            var trackBuilder = loaded.TrackToRecording.ToBuilder();
            foreach (var (trackId, recId) in _state.TrackToRecording)
            {
                if (!trackBuilder.ContainsKey(trackId))
                {
                    trackBuilder[trackId] = recId;
                }
            }

            var releaseBuilder = loaded.ReleaseToGroup.ToBuilder();
            foreach (var (releaseId, rgId) in _state.ReleaseToGroup)
            {
                if (!releaseBuilder.ContainsKey(releaseId))
                {
                    releaseBuilder[releaseId] = rgId;
                }
            }

            _state = new InMemoryState(
                recordings.ToImmutable(),
                groups.ToImmutable(),
                trackBuilder.ToImmutable(),
                releaseBuilder.ToImmutable());
            _loaded = true;
        }
    }

    private static InMemoryState ReadInMemoryState(SqliteConnection connection)
    {
        var recordings = connection.Query(
            "SELECT target_id FROM feedback WHERE target_type = 'recording' AND kind = 'like'",
            r => r.GetInt64(0)).ToImmutableHashSet();
        var groups = connection.Query(
            "SELECT target_id FROM feedback WHERE target_type = 'release_group' AND kind = 'like'",
            r => r.GetInt64(0)).ToImmutableHashSet();
        var trackMap = connection.Query(
            "SELECT id, recording_id FROM track",
            r => (TrackId: r.GetInt64(0), RecordingId: r.GetInt64(1)))
            .ToImmutableDictionary(x => x.TrackId, x => x.RecordingId);
        var releaseMap = connection.Query(
            "SELECT id, release_group_id FROM release WHERE release_group_id IS NOT NULL",
            r => (ReleaseId: r.GetInt64(0), GroupId: r.GetInt64(1)))
            .ToImmutableDictionary(x => x.ReleaseId, x => x.GroupId);

        return new InMemoryState(recordings, groups, trackMap, releaseMap);
    }

    private void OnLibraryChanged(object? sender, LibraryChange change)
    {
        // An import tells about every file: a read that has not begun yet covers all the changes before it.
        if (!_pausedForRestore && Interlocked.Exchange(ref _refreshWaits, 1) == 0)
        {
            _ = RefreshAfterLibraryChangeAsync();
        }
    }

    private async Task RefreshAfterLibraryChangeAsync()
    {
        try
        {
            await ReloadMapAsync().ConfigureAwait(false);
            if (!_disposed)
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
        catch
        {
            // Disposed or database shutting down.
            Interlocked.Exchange(ref _refreshWaits, 0);
        }
    }

    private static TrackRow ReadTrackRow(SqliteDataReader r)
    {
        var artists = r.GetStringOrNull(13)?.Split('\u001f') ?? [];
        return new TrackRow(
            r.GetInt64(0),
            r.GetInt64(1),
            r.GetString(2),
            artists,
            r.GetInt64OrNull(3),
            r.GetStringOrNull(4),
            r.GetInt32OrNull(5),
            r.GetInt32OrNull(6),
            r.GetInt64(7),
            r.GetString(8),
            r.GetInt64OrNull(9),
            r.GetString(10),
            r.GetStringOrNull(11),
            r.GetInt32(12));
    }

    private readonly record struct MutationCommit(
        bool HasTarget,
        long Seq,
        FeedbackTargetType TargetType,
        long TargetId,
        bool IsFavorite,
        bool Changed,
        FeedbackRecord? Removed,
        IReadOnlyList<long> SiblingIds,
        long? UndoReleaseId);

    private sealed record UndoEntry(FeedbackRecord Record, long? AnchorReleaseId);

    private sealed record InMemoryState(
        ImmutableHashSet<long> Recordings,
        ImmutableHashSet<long> ReleaseGroups,
        ImmutableDictionary<long, long> TrackToRecording,
        ImmutableDictionary<long, long> ReleaseToGroup)
    {
        public static InMemoryState Empty { get; } = new(
            ImmutableHashSet<long>.Empty,
            ImmutableHashSet<long>.Empty,
            ImmutableDictionary<long, long>.Empty,
            ImmutableDictionary<long, long>.Empty);
    }
}
