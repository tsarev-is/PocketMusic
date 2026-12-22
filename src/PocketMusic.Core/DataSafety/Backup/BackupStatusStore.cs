using Microsoft.Data.Sqlite;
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
    /// Which library is in place: a restore changes the number.
    /// </summary>
    internal long Library => _writer.Generation;

    /// <summary>
    /// Records the outcome of a snapshot, unless a restore has put another library in place since it began. No restore can come
    /// between that question and <paramref name="recorded"/>.
    /// </summary>
    /// <param name="result">
    /// The outcome of both parts.
    /// </param>
    /// <param name="library">
    /// <see cref="Library"/> when the snapshot began.
    /// </param>
    /// <param name="recorded">
    /// What belongs to the record.
    /// </param>
    /// <returns>
    /// Whether the snapshot is one of the library in place.
    /// </returns>
    internal Task<bool> RecordAsync(SnapshotResult result, long library, Action recorded)
    {
        return _writer.ExecuteAsync(connection =>
        {
            if (Library != library)
            {
                return false;
            }

            Record(connection, SnapshotPart.Open, result.Open, result.SnapshotId);
            Record(connection, SnapshotPart.Private, result.Private, result.SnapshotId);
            recorded();
            return true;
        });
    }

    private void Record(SqliteConnection connection, SnapshotPart part, PartOutcome outcome, string snapshotId)
    {
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var name = NameOf(part);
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
