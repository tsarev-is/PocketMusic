using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.DataSafety.Backup;

/// <summary>
/// The status of each backup part (<c>backup_status</c>): the state of this phone, not part of any backup.
/// </summary>
public sealed class BackupStatusStore
{
    private readonly LibraryDbWriter _writer;
    private readonly TimeProvider _time;

    /// <summary>
    /// Creates the store.
    /// </summary>
    /// <param name="writer">
    /// The database writer.
    /// </param>
    /// <param name="time">
    /// The clock.
    /// </param>
    public BackupStatusStore(LibraryDbWriter writer, TimeProvider time)
    {
        _writer = writer;
        _time = time;
    }

    /// <summary>
    /// Records the outcome of one attempt.
    /// </summary>
    /// <param name="part">
    /// The part.
    /// </param>
    /// <param name="outcome">
    /// What happened.
    /// </param>
    /// <param name="snapshotId">
    /// ID of the snapshot the attempt belonged to.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    public Task RecordAsync(SnapshotPart part, PartOutcome outcome, string snapshotId)
    {
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var name = NameOf(part);
        return _writer.ExecuteAsync(connection =>
        {
            connection.Execute("INSERT OR IGNORE INTO backup_status (part) VALUES (@part)", ("@part", name));
            if (outcome.Written)
            {
                connection.Execute(
                    "UPDATE backup_status SET last_success_at = @now, last_attempt_at = @now, last_error_code = NULL, last_snapshot_id = @id WHERE part = @part",
                    ("@now", now), ("@id", snapshotId), ("@part", name));
            }
            else
            {
                connection.Execute(
                    "UPDATE backup_status SET last_attempt_at = @now, last_error_code = @code WHERE part = @part",
                    ("@now", now), ("@code", outcome.ErrorCode), ("@part", name));
            }
        });
    }

    /// <summary>
    /// Reads the statuses of both parts.
    /// </summary>
    /// <returns>
    /// Open part first, then the private part; a part never tried has no times and no code.
    /// </returns>
    public async Task<IReadOnlyList<BackupPartStatus>> GetAsync()
    {
        var rows = await _writer.Database.ReadAsync(connection => connection.Query(
            "SELECT part, last_success_at, last_attempt_at, last_error_code FROM backup_status",
            r => (Part: r.GetString(0), Success: r.GetInt64OrNull(1), Attempt: r.GetInt64OrNull(2), Code: r.GetStringOrNull(3)))).ConfigureAwait(false);
        return
        [
            Build(SnapshotPart.Open, rows),
            Build(SnapshotPart.Private, rows),
        ];
    }

    /// <summary>
    /// Time of the last successful write of the open part, the one a catch-up snapshot looks at.
    /// </summary>
    /// <returns>
    /// The time, or <see langword="null"/> when there has been none.
    /// </returns>
    public async Task<DateTimeOffset?> LastOpenSuccessAsync()
    {
        var statuses = await GetAsync().ConfigureAwait(false);
        return statuses[0].LastSuccessAt;
    }

    private static string NameOf(SnapshotPart part)
    {
        return part == SnapshotPart.Open ? "open" : "private";
    }

    private static BackupPartStatus Build(SnapshotPart part, List<(string Part, long? Success, long? Attempt, string? Code)> rows)
    {
        var row = rows.FirstOrDefault(r => r.Part == NameOf(part));
        return new BackupPartStatus(
            part,
            row.Success is { } success ? DateTimeOffset.FromUnixTimeMilliseconds(success) : null,
            row.Attempt is { } attempt ? DateTimeOffset.FromUnixTimeMilliseconds(attempt) : null,
            row.Code);
    }
}
