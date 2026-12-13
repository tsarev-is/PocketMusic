using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Playback.Journal;

[JsonSerializable(typeof(long[]))]
internal sealed partial class JournalJsonContext : JsonSerializerContext;

/// <summary>
/// Persistence over <c>resume_point</c> through <see cref="LibraryDbWriter"/>.
/// </summary>
public sealed class ResumePointRepository
{
    private readonly LibraryDbWriter _writer;

    /// <summary>
    /// Creates a repository backed by the single library database writer.
    /// </summary>
    /// <param name="writer">
    /// The database writer.
    /// </param>
    public ResumePointRepository(LibraryDbWriter writer)
    {
        _writer = writer;
    }

    /// <summary>
    /// Inserts or updates a resume point, optionally preserving an already stored <c>source_track_ids</c> JSON list when
    /// <paramref name="writeSourceTracks"/> is <see langword="false"/>.
    /// </summary>
    /// <param name="point">
    /// Resume point values to persist.
    /// </param>
    /// <param name="writeSourceTracks">
    /// When <see langword="true"/>, writes <see cref="ResumePointRecord.SourceTrackIds"/>; when <see langword="false"/>,
    /// keeps the existing <c>source_track_ids</c> column on conflict so checkpoints do not rewrite up to 20 000 IDs.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    public async Task UpsertAsync(
        ResumePointRecord point,
        bool writeSourceTracks = true,
        CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var json = writeSourceTracks ? SerializeTrackIds(point.SourceTrackIds) : null;
        await _writer.SavePlaybackCheckpointAsync(connection =>
        {
            connection.Execute(
                """
                INSERT INTO resume_point (
                    object_type, object_id, track_id, source_index, position_ms, finished, source_track_ids, updated_at_utc, radio_title)
                VALUES (
                    @type, @id, @track, @index, @position, @finished, @tracks, @updated, @radio)
                ON CONFLICT (object_type, object_id) DO UPDATE SET
                    track_id = excluded.track_id,
                    source_index = excluded.source_index,
                    position_ms = excluded.position_ms,
                    finished = excluded.finished,
                    source_track_ids = CASE WHEN @writeTracks = 1 THEN excluded.source_track_ids ELSE resume_point.source_track_ids END,
                    updated_at_utc = excluded.updated_at_utc,
                    radio_title = excluded.radio_title
                """,
                ("@type", point.ObjectType.ToCode()),
                ("@id", point.ObjectId),
                ("@track", point.TrackId),
                ("@index", point.SourceIndex),
                ("@position", Math.Max(0, point.PositionMs)),
                ("@finished", point.Finished ? 1 : 0),
                ("@tracks", json),
                ("@updated", point.UpdatedAtUtc),
                ("@radio", point.RadioTitle),
                ("@writeTracks", writeSourceTracks ? 1 : 0));
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads one resume point by object type and ID.
    /// </summary>
    /// <param name="objectType">
    /// Object category.
    /// </param>
    /// <param name="objectId">
    /// Object ID (<c>0</c> for <see cref="ResumeObjectType.Queue"/>).
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels before the read starts.
    /// </param>
    /// <returns>
    /// The stored resume point, or <see langword="null"/>.
    /// </returns>
    public async Task<ResumePointRecord?> GetAsync(
        ResumeObjectType objectType,
        long objectId,
        CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(connection => connection.Query(
            """
            SELECT object_type, object_id, track_id, source_index, position_ms, finished, source_track_ids, updated_at_utc, radio_title
            FROM resume_point
            WHERE object_type = @type AND object_id = @id
            """,
            ReadRecord,
            ("@type", objectType.ToCode()),
            ("@id", objectId)).FirstOrDefault(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads all stored resume points ordered from most recently updated to oldest.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels before the read starts.
    /// </param>
    /// <returns>
    /// Resume points ordered by <c>updated_at_utc DESC</c>.
    /// </returns>
    public async Task<IReadOnlyList<ResumePointRecord>> ListRecentAsync(CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync<IReadOnlyList<ResumePointRecord>>(connection => connection.Query(
            """
            SELECT object_type, object_id, track_id, source_index, position_ms, finished, source_track_ids, updated_at_utc, radio_title
            FROM resume_point
            ORDER BY updated_at_utc DESC, object_type ASC, object_id DESC
            """,
            ReadRecord), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes a resume point if it exists.
    /// </summary>
    /// <param name="objectType">
    /// Object category.
    /// </param>
    /// <param name="objectId">
    /// Object ID.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    public async Task DeleteAsync(
        ResumeObjectType objectType,
        long objectId,
        CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        await _writer.ExecuteAsync(connection =>
        {
            connection.Execute(
                "DELETE FROM resume_point WHERE object_type = @type AND object_id = @id",
                ("@type", objectType.ToCode()),
                ("@id", objectId));
        }, cancellationToken).ConfigureAwait(false);
    }

    private static string? SerializeTrackIds(IReadOnlyList<long>? trackIds)
    {
        if (trackIds is null)
        {
            return null;
        }

        var bounded = trackIds is long[] array && array.Length <= JournalTuning.MaxQueueSourceTracks
            ? array
            : trackIds.Take(JournalTuning.MaxQueueSourceTracks).ToArray();
        return JsonSerializer.Serialize(bounded, JournalJsonContext.Default.Int64Array);
    }

    private static IReadOnlyList<long>? DeserializeTrackIds(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        return JsonSerializer.Deserialize(json, JournalJsonContext.Default.Int64Array);
    }

    private static ResumePointRecord ReadRecord(SqliteDataReader r) => new(
        JournalCodes.ParseResumeObjectType(r.GetString(0)),
        r.GetInt64(1),
        r.GetInt64(2),
        r.GetInt32(3),
        r.GetInt64(4),
        r.GetInt64(5) != 0,
        DeserializeTrackIds(r.GetStringOrNull(6)),
        r.GetInt64(7)) { RadioTitle = r.GetStringOrNull(8) };
}
