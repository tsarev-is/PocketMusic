using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.DataSafety.Migrations;

/// <summary>
/// Removes device state left by 0.4.0. Keep each reference until the corresponding deletion succeeds
/// so a failed operation or a process restart can safely repeat the cleanup.
/// </summary>
public sealed class TelegramLeftovers(LibraryDbWriter writer, ISecretStore secrets, IAppDirectories directories,
    IDownloadFiles files, ILogger<TelegramLeftovers> logger, TimeProvider time) : IRestoreParticipant
{
    private bool _hasPublications;

    internal void Run(SqliteConnection connection)
    {
        try
        {
            if (connection.Scalar<string>("SELECT secret_ref FROM source_account WHERE source = 'Telegram'") is { } reference)
                secrets.Remove(reference);
            connection.Execute("DELETE FROM source_account WHERE source = 'Telegram'");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning("Could not remove the retired account ({ErrorType}).", exception.GetType().Name);
        }

        _hasPublications = false;
        CleanDownloads(connection, reconciled: false);
    }

    internal Task AfterReconciliationAsync() => _hasPublications
        ? writer.ExecuteAsync(c => CleanDownloads(c, reconciled: true))
        : Task.CompletedTask;

    private void CleanDownloads(SqliteConnection connection, bool reconciled)
    {
        try
        {
            // Hide interrupted downloads before releasing the queue. The journals still need their
            // staging and origin, even across a restart or a wait for collection access.
            var jobs = connection.Query("""
                UPDATE download_job SET superseded = 1
                WHERE source = 'Telegram' AND state NOT IN ('imported', 'failed', 'cancelled')
                RETURNING id
                """, row => row.GetInt64(0));
            foreach (var id in jobs)
            {
                try { CleanDownload(connection, id, reconciled); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning("Could not remove a retired staging folder ({ErrorType}).", exception.GetType().Name);
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning("Could not remove retired downloads ({ErrorType}).", exception.GetType().Name);
        }
    }

    private void CleanDownload(SqliteConnection c, long id, bool reconciled)
    {
        var folder = DownloadStaging.Of(directories.StagingDirectory, id);
        // publish_job_id is normally written only after publication. An archive can also have
        // several publications from extracted files in the download's staging folder.
        var entries = c.Query("""
            SELECT p.state, p.id, p.file_id, coalesce(p.edition_track_id,
                (SELECT track_id FROM track_file WHERE file_id=p.file_id ORDER BY is_primary DESC, track_id LIMIT 1)), NULL
            FROM download_job d JOIN publish_job p ON p.id=d.publish_job_id OR p.source_path=d.staged_file
                OR (p.provenance_source_id='Telegram:' || d.source_id AND instr(p.source_path,@folder)=1)
            WHERE d.id=@id
            UNION ALL
            SELECT state, NULL, new_file_id, track_id, error_code FROM file_swap
            WHERE download_job_id=@id OR source_job_id=@id
            """, r => (State: r.GetString(0), Publication: r.GetInt64OrNull(1), File: r.GetInt64OrNull(2),
                Track: r.GetInt64OrNull(3), Detail: r.GetStringOrNull(4)),
            ("@id", id), ("@folder", folder + Path.DirectorySeparatorChar));
        if (entries.Count > 0 && !reconciled)
        {
            _hasPublications = true;
            return;
        }

        // Reconciliation can leave a journal entry pending after a transient I/O failure.
        if (entries.Any(e => e.State is "copying" or "copied" or "renamed" or "pending")) return;
        var review = entries.Any(e => e.State == "review");
        if (!review) files.DeleteTree(folder);

        var published = entries.Where(e => e.State is "published" or "switched" or "retired" or "done").ToList();
        if (published.Count == 0 && !review)
        {
            c.Execute("DELETE FROM better_copy_job WHERE job_id = @id", ("@id", id));
            c.Execute("DELETE FROM download_job WHERE id = @id", ("@id", id));
            return;
        }

        foreach (var entry in published)
            if (entry.File is { } file) CopyOrigin(c, id, file);
        var first = review ? entries.First(e => e.State == "review") : published[0];
        c.Execute("""
            UPDATE download_job SET state='imported', superseded=0, track_id=@track, publish_job_id=@publication,
                reason=@reason, error_detail=@detail, staged_file=NULL, speed=NULL, updated_at=@now, finished_at=@now
            WHERE id=@id
            """, ("@id", id), ("@track", first.Track), ("@publication", first.Publication),
            ("@reason", review ? "awaiting_review" : null), ("@detail", review ? first.Detail : null),
            ("@now", time.GetUtcNow().ToUnixTimeMilliseconds()));
    }

    // The current link model no longer has the message date. Read the original 0.4.0 JSON
    // without reserializing it or overwriting other verification data.
    internal static void CopyOrigin(SqliteConnection c, long job, long file) =>
        c.Execute("""
            UPDATE provenance SET verification_json=json_set(coalesce(verification_json,'{}'),
                '$.account',d.link_json ->> 'account', '$.messageDate',d.link_json ->> 'messageDate',
                '$.sourcePage',d.link_json ->> 'sourcePage')
            FROM download_job d WHERE d.id=@job AND json_valid(d.link_json)
                AND provenance.file_id=@file AND provenance.source='download'
                AND provenance.source_id='Telegram:' || d.source_id
            """, ("@job", job), ("@file", file));

    /// <inheritdoc />
    public Task BeforeSwitchAsync() => Task.CompletedTask;

    /// <inheritdoc />
    public Task AfterSwitchAsync(bool switched) => switched ? writer.ExecuteAsync(Run) : Task.CompletedTask;
}
