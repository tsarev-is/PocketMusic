using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Recommendations.Signals;

/// <summary>
/// Persistence over <c>feedback</c> through <see cref="LibraryDbWriter"/>.
/// </summary>
public sealed class FeedbackRepository
{
    private readonly LibraryDbWriter _writer;

    /// <summary>
    /// Creates a repository backed by the single library database writer.
    /// </summary>
    /// <param name="writer">
    /// The database writer.
    /// </param>
    public FeedbackRepository(LibraryDbWriter writer)
    {
        _writer = writer;
    }

    /// <summary>
    /// Inserts a reaction, failing on a duplicate <c>(target_type, target_id, kind)</c>.
    /// </summary>
    /// <param name="targetType">
    /// Entity kind.
    /// </param>
    /// <param name="targetId">
    /// Entity ID.
    /// </param>
    /// <param name="kind">
    /// Reaction kind.
    /// </param>
    /// <param name="createdAtUtc">
    /// Creation timestamp in Unix milliseconds (UTC).
    /// </param>
    /// <param name="surface">
    /// Surface where the reaction was placed.
    /// </param>
    /// <param name="contextTrackId">
    /// Track ID where ♥ was placed, if applicable.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// The stored reaction.
    /// </returns>
    public async Task<FeedbackRecord> InsertAsync(
        FeedbackTargetType targetType,
        long targetId,
        FeedbackKind kind,
        long createdAtUtc,
        string surface,
        long? contextTrackId = null,
        CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.ExecuteAsync(connection =>
        {
            var id = connection.Insert(
                """
                INSERT INTO feedback (target_type, target_id, kind, created_at_utc, surface, context_track_id)
                VALUES (@type, @target, @kind, @created, @surface, @track)
                """,
                ("@type", targetType.ToCode()),
                ("@target", targetId),
                ("@kind", kind.ToCode()),
                ("@created", createdAtUtc),
                ("@surface", surface),
                ("@track", contextTrackId));
            return new FeedbackRecord(id, targetType, targetId, kind, createdAtUtc, surface, contextTrackId);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Inserts a reaction if it does not already exist; keeps the existing reaction and its timestamp unchanged otherwise.
    /// </summary>
    /// <param name="targetType">
    /// Entity kind.
    /// </param>
    /// <param name="targetId">
    /// Entity ID.
    /// </param>
    /// <param name="kind">
    /// Reaction kind.
    /// </param>
    /// <param name="createdAtUtc">
    /// Timestamp used only when creating a new row.
    /// </param>
    /// <param name="surface">
    /// Surface where the reaction was placed.
    /// </param>
    /// <param name="contextTrackId">
    /// Track ID where ♥ was placed, if applicable.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// The reaction and whether it was newly created.
    /// </returns>
    public async Task<(FeedbackRecord Record, bool Added)> AddIfMissingAsync(
        FeedbackTargetType targetType,
        long targetId,
        FeedbackKind kind,
        long createdAtUtc,
        string surface,
        long? contextTrackId = null,
        CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.ExecuteAsync(
            connection => AddIfMissingCore(connection, targetType, targetId, kind, createdAtUtc, surface, contextTrackId),
            cancellationToken).ConfigureAwait(false);
    }

    internal static (FeedbackRecord Record, bool Added) AddIfMissingCore(
        SqliteConnection connection,
        FeedbackTargetType targetType,
        long targetId,
        FeedbackKind kind,
        long createdAtUtc,
        string surface,
        long? contextTrackId)
    {
        var existing = FindCore(connection, targetType, targetId, kind);
        if (existing is not null)
        {
            return (existing, false);
        }

        var id = connection.Insert(
            """
            INSERT INTO feedback (target_type, target_id, kind, created_at_utc, surface, context_track_id)
            VALUES (@type, @target, @kind, @created, @surface, @track)
            """,
            ("@type", targetType.ToCode()),
            ("@target", targetId),
            ("@kind", kind.ToCode()),
            ("@created", createdAtUtc),
            ("@surface", surface),
            ("@track", contextTrackId));
        return (new FeedbackRecord(id, targetType, targetId, kind, createdAtUtc, surface, contextTrackId), true);
    }

    /// <summary>
    /// Removes a reaction and returns the deleted row so that an undo operation can restore its original ID and timestamp.
    /// </summary>
    /// <param name="targetType">
    /// Entity kind.
    /// </param>
    /// <param name="targetId">
    /// Entity ID.
    /// </param>
    /// <param name="kind">
    /// Reaction kind.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// The removed reaction, or <see langword="null"/> when none existed.
    /// </returns>
    public async Task<FeedbackRecord?> RemoveAsync(
        FeedbackTargetType targetType,
        long targetId,
        FeedbackKind kind,
        CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.ExecuteAsync(
            connection => RemoveCore(connection, targetType, targetId, kind),
            cancellationToken).ConfigureAwait(false);
    }

    internal static FeedbackRecord? RemoveCore(
        SqliteConnection connection,
        FeedbackTargetType targetType,
        long targetId,
        FeedbackKind kind)
    {
        var existing = FindCore(connection, targetType, targetId, kind);
        if (existing is not null)
        {
            connection.Execute("DELETE FROM feedback WHERE id = @id", ("@id", existing.Id));
        }

        return existing;
    }

    /// <summary>
    /// Restores a previously removed reaction with its original primary key and creation time.
    /// </summary>
    /// <param name="record">
    /// The snapshot returned by <see cref="RemoveAsync"/>.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// <see langword="true"/> if restored; <see langword="false"/> if another row already occupied the unique key.
    /// </returns>
    public async Task<bool> RestoreAsync(FeedbackRecord record, CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.ExecuteAsync(connection => RestoreCore(connection, record), cancellationToken).ConfigureAwait(false);
    }

    internal static bool RestoreCore(SqliteConnection connection, FeedbackRecord record)
    {
        if (FindCore(connection, record.TargetType, record.TargetId, record.Kind) is not null)
        {
            return false;
        }

        var idOccupied = connection.Scalar<long>(
            "SELECT EXISTS(SELECT 1 FROM feedback WHERE id = @id)",
            ("@id", record.Id)) != 0;

        if (!idOccupied)
        {
            return connection.Execute(
                """
                INSERT INTO feedback (id, target_type, target_id, kind, created_at_utc, surface, context_track_id)
                VALUES (@id, @type, @target, @kind, @created, @surface, @track)
                """,
                ("@id", record.Id),
                ("@type", record.TargetType.ToCode()),
                ("@target", record.TargetId),
                ("@kind", record.Kind.ToCode()),
                ("@created", record.CreatedAtUtc),
                ("@surface", record.Surface),
                ("@track", record.ContextTrackId)) > 0;
        }

        return connection.Execute(
            """
            INSERT INTO feedback (target_type, target_id, kind, created_at_utc, surface, context_track_id)
            VALUES (@type, @target, @kind, @created, @surface, @track)
            """,
            ("@type", record.TargetType.ToCode()),
            ("@target", record.TargetId),
            ("@kind", record.Kind.ToCode()),
            ("@created", record.CreatedAtUtc),
            ("@surface", record.Surface),
            ("@track", record.ContextTrackId)) > 0;
    }

    /// <summary>
    /// Reads a single reaction if present.
    /// </summary>
    /// <param name="targetType">
    /// Entity kind.
    /// </param>
    /// <param name="targetId">
    /// Entity ID.
    /// </param>
    /// <param name="kind">
    /// Reaction kind.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels before the read starts.
    /// </param>
    /// <returns>
    /// The reaction, or <see langword="null"/>.
    /// </returns>
    public async Task<FeedbackRecord?> GetAsync(
        FeedbackTargetType targetType,
        long targetId,
        FeedbackKind kind,
        CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(
            connection => FindCore(connection, targetType, targetId, kind),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Lists reactions of the given kind (and optional target type), newest first.
    /// </summary>
    /// <param name="kind">
    /// Reaction kind.
    /// </param>
    /// <param name="targetType">
    /// Optional target type filter.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels before the read starts.
    /// </param>
    /// <returns>
    /// Matching reactions ordered by <c>created_at_utc DESC, id DESC</c>.
    /// </returns>
    public async Task<IReadOnlyList<FeedbackRecord>> ListAsync(
        FeedbackKind kind,
        FeedbackTargetType? targetType = null,
        CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync<IReadOnlyList<FeedbackRecord>>(connection =>
        {
            if (targetType is { } target)
            {
                return connection.Query(
                    """
                    SELECT id, target_type, target_id, kind, created_at_utc, surface, context_track_id
                    FROM feedback
                    WHERE kind = @kind AND target_type = @type
                    ORDER BY created_at_utc DESC, id DESC
                    """,
                    ReadRecord,
                    ("@kind", kind.ToCode()),
                    ("@type", target.ToCode()));
            }

            return connection.Query(
                """
                SELECT id, target_type, target_id, kind, created_at_utc, surface, context_track_id
                FROM feedback
                WHERE kind = @kind
                ORDER BY created_at_utc DESC, id DESC
                """,
                ReadRecord,
                ("@kind", kind.ToCode()));
        }, cancellationToken).ConfigureAwait(false);
    }

    internal static FeedbackRecord? FindCore(SqliteConnection connection, FeedbackTargetType targetType, long targetId, FeedbackKind kind)
    {
        return connection.Query(
            """
            SELECT id, target_type, target_id, kind, created_at_utc, surface, context_track_id
            FROM feedback
            WHERE target_type = @type AND target_id = @target AND kind = @kind
            """,
            ReadRecord,
            ("@type", targetType.ToCode()),
            ("@target", targetId),
            ("@kind", kind.ToCode())).FirstOrDefault();
    }

    private static FeedbackRecord ReadRecord(SqliteDataReader reader) => new(
        reader.GetInt64(0),
        FeedbackCodes.ParseTargetType(reader.GetString(1)),
        reader.GetInt64(2),
        FeedbackCodes.ParseKind(reader.GetString(3)),
        reader.GetInt64(4),
        reader.GetString(5),
        reader.GetInt64OrNull(6));
}
