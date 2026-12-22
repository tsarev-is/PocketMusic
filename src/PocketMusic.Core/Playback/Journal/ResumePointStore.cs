using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Text;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Endless;

namespace PocketMusic.Core.Playback.Journal;

/// <summary>
/// Tracks and persists per-object «Продолжить» positions (<c>album</c>, <c>playlist</c>, and the single <c>queue</c> slot)
/// from saved playback snapshots and completed source track transitions, ignoring manual queue insertions.
/// </summary>
public sealed class ResumePointStore
{
    private readonly ResumePointRepository _repository;
    private readonly TimeProvider _clock;
    private readonly ILogger<ResumePointStore> _logger;
    private readonly LibraryDatabase? _database;
    private readonly IContinuePlaylistSource? _playlists;

    private QueueEntry[]? _persistedEntriesArray;
    private long[]? _persistedQueueSourceTracks;
    private int _queueSourceRebuilds;
    private long _lastStampUtc;
    private volatile bool _pausedForRestore;
    private Task _pendingWrites = Task.CompletedTask;

    /// <summary>
    /// Creates a store over <see cref="ResumePointRepository"/>.
    /// </summary>
    /// <param name="repository">
    /// Database repository for <c>resume_point</c>.
    /// </param>
    /// <param name="clock">
    /// Timestamp provider.
    /// </param>
    /// <param name="logger">
    /// Diagnostic logger (receives error codes only, never track titles or IDs).
    /// </param>
    /// <param name="database">
    /// Optional library database used to inspect remaining album tracks when an edited playback queue ends early.
    /// </param>
    /// <param name="playlists">
    /// Optional playlist source used to inspect remaining playlist tracks when an edited playback queue ends early.
    /// </param>
    public ResumePointStore(
        ResumePointRepository repository,
        TimeProvider clock,
        ILogger<ResumePointStore> logger,
        LibraryDatabase? database = null,
        IContinuePlaylistSource? playlists = null)
    {
        _repository = repository;
        _clock = clock;
        _logger = logger;
        _database = database;
        _playlists = playlists;
    }

    /// <summary>
    /// Raised after a resume point update commits to the database, with that point; without one when all of them changed (a restored backup).
    /// </summary>
    public event EventHandler<ResumePointRecord?>? Changed;

    /// <summary>
    /// Number of times the <c>queue</c> source track payload was rebuilt (for diagnostic and performance verification).
    /// </summary>
    internal int QueueSourceRebuilds => Volatile.Read(ref _queueSourceRebuilds);

    /// <summary>
    /// Waits for all queued resume-point writes to commit.
    /// </summary>
    /// <returns>
    /// A task that completes when pending writes finish.
    /// </returns>
    public Task FlushAsync() => _pendingWrites;

    internal async Task BeforeRestoreSwitchAsync()
    {
        _pausedForRestore = true;
        await FlushAsync().ConfigureAwait(false);
    }

    internal void AfterRestoreSwitch(bool switched)
    {
        if (switched)
        {
            _persistedEntriesArray = null;
            _persistedQueueSourceTracks = null;
            _lastStampUtc = 0;
        }

        _pausedForRestore = false;
        if (switched)
        {
            Changed?.Invoke(this, null);
        }
    }

    /// <summary>
    /// Updates the resume point of the active queue's source object when a playback snapshot is saved for a queue
    /// from which audio has played. Manual queue entries (<see cref="QueuePart.Manual"/>) inside a source queue are ignored.
    /// </summary>
    /// <param name="snapshot">
    /// Saved playback snapshot.
    /// </param>
    /// <param name="passedOver">
    /// The entries the queue passes over (<see cref="PlaybackState.PassedOver"/>).
    /// </param>
    public void OnSnapshotSaved(PlaybackSnapshot snapshot, IReadOnlySet<long>? passedOver = null)
    {
        if (_pausedForRestore)
        {
            return;
        }

        var queue = snapshot.Queue;
        if (queue.Current is not { } current)
        {
            return;
        }

        if (snapshot.Ended)
        {
            OnEntryCompleted(queue, current, passedOver);
            return;
        }

        var resolved = ResolveObjectHeader(queue);
        if (resolved.HasSourcePart && current.Part != QueuePart.Source || current.IsNetwork)
        {
            // «Продолжить» starts without a network: it stays at the last track of the collection.
            return;
        }

        var sourceIndex = current.SourceIndex >= 0 ? current.SourceIndex : queue.CurrentIndex;
        var positionMs = Math.Max(0, snapshot.PositionMs);
        EnqueuePersist(
            resolved,
            queue.Entries,
            current.TrackId,
            sourceIndex,
            positionMs,
            finished: false,
            completionCheck: null);
    }

    /// <summary>
    /// Shifts the source object's resume point when a source entry finishes playing (<see cref="PlayEndReason.Completed"/>):
    /// moves to <c>0:00</c> of the next source entry in queue order (even when a manual entry sits in between),
    /// or checks the underlying album/playlist for remaining tracks before marking <c>finished = 1</c>.
    /// </summary>
    /// <param name="queue">
    /// Queue state at the moment <paramref name="completedEntry"/> finished.
    /// </param>
    /// <param name="completedEntry">
    /// The entry that finished playing.
    /// </param>
    /// <param name="passedOver">
    /// The entries the queue passes over (<see cref="PlaybackState.PassedOver"/>): nothing goes on from them, and a mix whose last rows they are is finished.
    /// </param>
    public void OnEntryCompleted(PlaybackQueue queue, QueueEntry completedEntry, IReadOnlySet<long>? passedOver = null)
    {
        if (_pausedForRestore)
        {
            return;
        }

        var resolved = ResolveObjectHeader(queue);
        if (resolved.HasSourcePart && completedEntry.Part != QueuePart.Source)
        {
            return;
        }

        var completedIndex = queue.IndexOf(completedEntry.EntryId);
        if (completedIndex < 0)
        {
            return;
        }

        QueueEntry? nextSource = null;
        for (var index = completedIndex + 1; index < queue.Entries.Length; index++)
        {
            var candidate = queue.Entries[index];
            if ((!resolved.HasSourcePart || candidate.Part == QueuePart.Source) && !candidate.IsNetwork && passedOver?.Contains(candidate.EntryId) != true)
            {
                nextSource = candidate;
                break;
            }
        }

        if (nextSource is not null)
        {
            var nextIndex = nextSource.SourceIndex >= 0 ? nextSource.SourceIndex : queue.IndexOf(nextSource.EntryId);
            EnqueuePersist(
                resolved,
                queue.Entries,
                nextSource.TrackId,
                nextIndex,
                positionMs: 0,
                finished: false,
                completionCheck: null);
            return;
        }

        if (completedEntry.IsNetwork)
        {
            // The list ended with a network track: the last track of the collection stands for it.
            if (queue.Entries.Take(completedIndex).LastOrDefault(e => !e.IsNetwork && (!resolved.HasSourcePart || e.Part == QueuePart.Source)) is not { } own)
            {
                return;
            }

            (completedEntry, completedIndex) = (own, queue.IndexOf(own.EntryId));
        }

        var lastIndex = completedEntry.SourceIndex >= 0 ? completedEntry.SourceIndex : completedIndex;
        CompletionCheck? check = null;
        if (resolved.ObjectType is ResumeObjectType.Album or ResumeObjectType.Playlist)
        {
            var playedSourceIndices = new HashSet<int>();
            var playedTrackIds = new HashSet<long>();
            var skippedTrackIds = passedOver is null ? [] : queue.Entries.Where(e => passedOver.Contains(e.EntryId)).Select(e => e.TrackId).ToHashSet();
            for (var i = 0; i <= completedIndex && i < queue.Entries.Length; i++)
            {
                var entry = queue.Entries[i];
                if (entry.Part == QueuePart.Source)
                {
                    if (entry.SourceIndex >= 0)
                    {
                        playedSourceIndices.Add(entry.SourceIndex);
                    }

                    playedTrackIds.Add(entry.TrackId);
                }
            }

            check = new CompletionCheck(
                completedEntry.TrackId,
                completedEntry.SourceIndex,
                queue.Shuffle,
                playedSourceIndices,
                playedTrackIds,
                skippedTrackIds);
        }

        EnqueuePersist(
            resolved,
            queue.Entries,
            completedEntry.TrackId,
            lastIndex,
            positionMs: 0,
            finished: true,
            completionCheck: check);
    }

    internal static IReadOnlyList<long> ReadOrderedAlbumTrackIds(SqliteConnection connection, long releaseId)
    {
        var rawTracks = connection.Query(
            """
            SELECT t.id, t.disc_no, t.track_no
            FROM track t
            WHERE t.release_id = @r AND t.state <> 'deleted'
            """,
            r => (Id: r.GetInt64(0), DiscNo: r.GetInt32OrNull(1), TrackNo: r.GetInt32OrNull(2)),
            ("@r", releaseId));

        if (rawTracks.Count == 0)
        {
            return [];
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

        return rawTracks
            .OrderBy(t => t.DiscNo ?? 1)
            .ThenBy(t => t.TrackNo ?? int.MaxValue)
            .ThenBy(t => fileNames.GetValueOrDefault(t.Id), NaturalComparer.Instance)
            .ThenBy(t => t.Id)
            .Select(t => t.Id)
            .ToList();
    }

    private void EnqueuePersist(
        ResolvedObjectHeader resolved,
        ImmutableArray<QueueEntry> entries,
        long trackId,
        int sourceIndex,
        long positionMs,
        bool finished,
        CompletionCheck? completionCheck)
    {
        var updatedAt = NextTimestampUtc();
        _pendingWrites = ChainWriteAsync(
            _pendingWrites,
            resolved,
            entries,
            trackId,
            sourceIndex,
            positionMs,
            finished,
            updatedAt,
            completionCheck);
    }

    private long NextTimestampUtc()
    {
        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var stamp = now > _lastStampUtc ? now : _lastStampUtc + 1;
        _lastStampUtc = stamp;
        return stamp;
    }

    private async Task ChainWriteAsync(
        Task previous,
        ResolvedObjectHeader resolved,
        ImmutableArray<QueueEntry> entries,
        long trackId,
        int sourceIndex,
        long positionMs,
        bool finished,
        long updatedAt,
        CompletionCheck? completionCheck)
    {
        try
        {
            await previous.ConfigureAwait(false);
        }
        catch
        {
            // Already logged by the failed step.
        }

        try
        {
            if (completionCheck is not null)
            {
                var remaining = await FindNextUnderlyingTrackAsync(resolved.ObjectType, resolved.ObjectId, completionCheck)
                    .ConfigureAwait(false);
                if (remaining is { } next)
                {
                    trackId = next.TrackId;
                    sourceIndex = next.SourceIndex;
                    positionMs = 0;
                    finished = false;
                }
            }

            var writeSourceTracks = true;
            IReadOnlyList<long>? tracksPayload = null;
            QueueEntry[]? backingArray = null;
            long[]? computedTracks = null;

            if (resolved.ObjectType == ResumeObjectType.Queue)
            {
                backingArray = ImmutableCollectionsMarshal.AsArray(entries);
                if (_persistedQueueSourceTracks is not null && ReferenceEquals(backingArray, _persistedEntriesArray))
                {
                    writeSourceTracks = false;
                }
                else
                {
                    computedTracks = BuildQueueSourceTracks(entries, resolved.HasSourcePart);
                    Interlocked.Increment(ref _queueSourceRebuilds);

                    if (_persistedQueueSourceTracks is not null && _persistedQueueSourceTracks.AsSpan().SequenceEqual(computedTracks))
                    {
                        _persistedEntriesArray = backingArray;
                        writeSourceTracks = false;
                    }
                    else
                    {
                        tracksPayload = computedTracks;
                    }
                }
            }

            var record = new ResumePointRecord(
                resolved.ObjectType,
                resolved.ObjectId,
                trackId,
                sourceIndex,
                positionMs,
                finished,
                tracksPayload,
                updatedAt) { RadioTitle = resolved.RadioTitle };

            await _repository.UpsertAsync(record, writeSourceTracks).ConfigureAwait(false);

            if (resolved.ObjectType == ResumeObjectType.Queue && computedTracks is not null)
            {
                _persistedQueueSourceTracks = computedTracks;
                _persistedEntriesArray = backingArray;
            }

            Changed?.Invoke(this, record);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Could not update resume point (code {Code}).", "JRN-RESUME-FAIL");
        }
    }

    private async Task<(long TrackId, int SourceIndex)?> FindNextUnderlyingTrackAsync(
        ResumeObjectType objectType,
        long objectId,
        CompletionCheck check)
    {
        IReadOnlyList<long>? objectTracks = null;
        if (objectType == ResumeObjectType.Album && _database is not null)
        {
            objectTracks = await _database.ReadAsync(c => ReadOrderedAlbumTrackIds(c, objectId)).ConfigureAwait(false);
        }
        else if (objectType == ResumeObjectType.Playlist && _playlists is not null)
        {
            var playlist = await _playlists.GetPlaylistAsync(objectId).ConfigureAwait(false);
            objectTracks = playlist?.TrackIds;
        }

        if (objectTracks is null || objectTracks.Count == 0)
        {
            return null;
        }

        if (!check.Shuffle)
        {
            var completedObjIndex = -1;
            if (check.CompletedSourceIndex >= 0
                && check.CompletedSourceIndex < objectTracks.Count
                && objectTracks[check.CompletedSourceIndex] == check.CompletedTrackId)
            {
                completedObjIndex = check.CompletedSourceIndex;
            }
            else
            {
                for (var i = 0; i < objectTracks.Count; i++)
                {
                    if (objectTracks[i] == check.CompletedTrackId)
                    {
                        completedObjIndex = i;
                        break;
                    }
                }
            }

            for (var i = completedObjIndex + 1; completedObjIndex >= 0 && i < objectTracks.Count; i++)
            {
                if (!check.SkippedTrackIds.Contains(objectTracks[i]))
                {
                    return (objectTracks[i], i);
                }
            }

            return null;
        }

        for (var i = 0; i < objectTracks.Count; i++)
        {
            var alreadyPlayed = check.PlayedSourceIndices.Count > 0
                ? check.PlayedSourceIndices.Contains(i)
                : check.PlayedTrackIds.Contains(objectTracks[i]);
            if (!alreadyPlayed && !check.SkippedTrackIds.Contains(objectTracks[i]))
            {
                return (objectTracks[i], i);
            }
        }

        return null;
    }

    private static long[] BuildQueueSourceTracks(ImmutableArray<QueueEntry> entries, bool hasSourcePart)
    {
        if (hasSourcePart)
        {
            return entries
                .Where(e => e.Part == QueuePart.Source && !e.IsNetwork)
                .OrderBy(e => e.SourceIndex)
                .Select(e => e.TrackId)
                .Take(JournalTuning.MaxQueueSourceTracks)
                .ToArray();
        }

        return entries
            .Where(e => !e.IsNetwork)
            .Select(e => e.TrackId)
            .Take(JournalTuning.MaxQueueSourceTracks)
            .ToArray();
    }

    private static ResolvedObjectHeader ResolveObjectHeader(PlaybackQueue queue)
    {
        if (queue.Source is { Type: PlaybackSurfaces.Album, Id: { } albumIdText }
            && long.TryParse(albumIdText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var releaseId)
            && releaseId > 0)
        {
            return new ResolvedObjectHeader(ResumeObjectType.Album, releaseId, HasSourcePart: true);
        }

        if (queue.Source is { Type: PlaybackSurfaces.Playlist, Id: { } playlistIdText }
            && long.TryParse(playlistIdText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var playlistId)
            && playlistId > 0)
        {
            return new ResolvedObjectHeader(ResumeObjectType.Playlist, playlistId, HasSourcePart: true);
        }

        if (EditionCatalog.IssueOf(queue.Source) is { } issue)
            return new(ResumeObjectType.Edition, issue, true);

        if (RadioSeed.Of(queue.Source) is { } seed)
        {
            var type = seed.Kind switch
            {
                RadioSeedKind.Taste => ResumeObjectType.MyRadio,
                RadioSeedKind.Track => ResumeObjectType.TrackRadio,
                RadioSeedKind.Artist => ResumeObjectType.ArtistRadio,
                RadioSeedKind.Album => ResumeObjectType.AlbumRadio,
                RadioSeedKind.Playlist => ResumeObjectType.PlaylistRadio,
                _ => throw new ArgumentOutOfRangeException(nameof(queue)),
            };
            return new(type, seed.Id, true, seed.Kind == RadioSeedKind.Taste ? "" : queue.Source?.Title);
        }

        var hasSourceEntries = queue.Source is not null;
        if (!hasSourceEntries)
        {
            foreach (var entry in queue.Entries)
            {
                if (entry.Part == QueuePart.Source)
                {
                    hasSourceEntries = true;
                    break;
                }
            }
        }

        return new ResolvedObjectHeader(ResumeObjectType.Queue, 0, hasSourceEntries);
    }

    private readonly record struct ResolvedObjectHeader(
        ResumeObjectType ObjectType,
        long ObjectId,
        bool HasSourcePart,
        string? RadioTitle = null);

    private sealed record CompletionCheck(
        long CompletedTrackId,
        int CompletedSourceIndex,
        bool Shuffle,
        HashSet<int> PlayedSourceIndices,
        HashSet<long> PlayedTrackIds,
        HashSet<long> SkippedTrackIds);
}
