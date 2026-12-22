using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Lyrics;

/// <summary>
/// Reads the lyrics the catalogue knows for a track.
/// </summary>
public interface ILyricsSource
{
    /// <summary>
    /// Raised after lyrics were added or removed for some recordings.
    /// </summary>
    event EventHandler? Changed;

    /// <summary>
    /// Reads the lyrics of a track.
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the read.
    /// </param>
    /// <returns>
    /// The lyrics, or <see langword="null"/> when the track has none.
    /// </returns>
    Task<LyricsText?> GetAsync(long trackId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads what is known about the lyrics of a track: the text, or why there is none.
    /// </summary>
    /// <param name="trackId">
    /// Track ID.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the read.
    /// </param>
    /// <returns>
    /// The state; <see cref="LyricsState.Unchecked"/> for a recording nobody looked at.
    /// </returns>
    Task<LyricsState> GetStateAsync(long trackId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Lyrics from the <c>lyrics</c> table. They belong to the recording: every track of the recording and every file of those tracks
/// show the same text, and replacing a file keeps it.
/// </summary>
public sealed class LyricsRepository(LibraryDatabase database) : ILyricsSource
{
    /// <summary>
    /// The source of lyrics read from the tags of a file.
    /// </summary>
    public const string TagSource = "tag";

    /// <summary>
    /// The source of lyrics and outcomes that came from LRCLIB.
    /// </summary>
    public const string LrclibSource = "lrclib";

    /// <summary>
    /// The source of lyrics that came from YouTube Music.
    /// </summary>
    public const string YouTubeSource = "youtube";

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public async Task<LyricsText?> GetAsync(long trackId, CancellationToken cancellationToken = default)
    {
        return (await GetStateAsync(trackId, cancellationToken).ConfigureAwait(false)).Text;
    }

    /// <inheritdoc />
    public Task<LyricsState> GetStateAsync(long trackId, CancellationToken cancellationToken = default)
    {
        return database.ReadAsync(connection =>
        {
            var rows = connection.Query(
                "SELECT l.outcome, l.plain, l.synced_lrc, l.source FROM lyrics l JOIN track t ON t.recording_id = l.recording_id WHERE t.id = @t",
                r => (Outcome: LyricsOutcomes.Parse(r.GetString(0)), Text: new LyricsText(r.GetStringOrNull(1), r.GetStringOrNull(2)), Source: r.GetString(3)),
                ("@t", trackId));
            if (rows.Count == 0)
            {
                return LyricsState.Unchecked;
            }

            var row = rows[0];
            return new LyricsState(row.Outcome, row.Text.Exists ? row.Text : null, row.Source);
        }, cancellationToken);
    }

    /// <summary>
    /// Tells the screens that lyrics changed.
    /// </summary>
    public void NotifyChanged()
    {
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Stores the lyrics read from the tags of a file. They win over whatever LRCLIB gave.
    /// </summary>
    /// <param name="connection">
    /// The connection of the writing transaction.
    /// </param>
    /// <param name="recordingId">
    /// The recording.
    /// </param>
    /// <param name="text">
    /// The lyrics of the tags.
    /// </param>
    /// <param name="fileId">
    /// The file whose tags hold the lyrics.
    /// </param>
    /// <param name="now">
    /// The current time.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the stored lyrics changed.
    /// </returns>
    internal static bool SaveFromTags(SqliteConnection connection, long recordingId, LyricsText text, long fileId, long now)
    {
        // The same text from the same file writes nothing: the search index and the screens are not disturbed by a rescan.
        return connection.Execute(
            """
            INSERT INTO lyrics (recording_id, plain, synced_lrc, source, fetched_at, outcome, file_id) VALUES (@r, @p, @s, @source, @now, @o, @f)
            ON CONFLICT (recording_id) DO UPDATE SET plain = excluded.plain, synced_lrc = excluded.synced_lrc, source = excluded.source,
                fetched_at = excluded.fetched_at, outcome = excluded.outcome, attempts = 0, retry_at = NULL, file_id = excluded.file_id
            WHERE lyrics.source <> excluded.source OR lyrics.plain IS NOT excluded.plain OR lyrics.synced_lrc IS NOT excluded.synced_lrc
                OR lyrics.file_id IS NOT excluded.file_id
            """,
            ("@r", recordingId), ("@p", Blank(text.Plain)), ("@s", Blank(text.SyncedLrc)), ("@source", TagSource), ("@now", now),
            ("@o", LyricsOutcomes.Name(text.IsSynced ? LyricsOutcome.Synced : LyricsOutcome.Plain)), ("@f", fileId)) > 0;
    }

    /// <summary>
    /// Stores what the tags of a file that has just been indexed say about its lyrics, inside the transaction that indexes it:
    /// lyrics in the tags are stored for every recording of the file; a file that lost its tag takes the text it gave with it; a
    /// file whose content was replaced by another copy leaves the text with the recording.
    /// </summary>
    /// <param name="connection">
    /// The connection of the writing transaction.
    /// </param>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="lyrics">
    /// The lyrics of its tags, or <see langword="null"/> when the tags hold none.
    /// </param>
    /// <param name="replaced">
    /// Whether the content of the file is another copy than the one indexed before (a better copy took its place).
    /// </param>
    /// <param name="mtime">
    /// The modification time of the file, remembered so that the background pass does not read it again.
    /// </param>
    /// <param name="now">
    /// The current time.
    /// </param>
    internal static void ApplyTags(SqliteConnection connection, long fileId, LyricsText? lyrics, bool replaced, long mtime, long now)
    {
        var recordings = connection.Query(
            "SELECT DISTINCT t.recording_id FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE tf.file_id = @f",
            r => r.GetInt64(0), ("@f", fileId));
        if (lyrics is { Exists: true })
        {
            foreach (var recording in recordings)
            {
                SaveFromTags(connection, recording, lyrics, fileId, now);
            }
        }
        else if (replaced)
        {
            // Another copy stands where the file with the lyrics stood: the text stays, and no later probe of this file removes it.
            connection.Execute("UPDATE lyrics SET file_id = NULL WHERE file_id = @f", ("@f", fileId));
        }
        else
        {
            foreach (var recording in recordings)
            {
                RemoveFromTags(connection, recording, fileId);
            }
        }

        connection.Execute(
            "INSERT INTO lyrics_probe (file_id, mtime) VALUES (@f, @m) ON CONFLICT (file_id) DO UPDATE SET mtime = excluded.mtime",
            ("@f", fileId), ("@m", mtime));
    }

    /// <summary>
    /// Takes the lyrics of a recording along when identification gives its track another recording: the text is the track's, and
    /// the old recording may be removed with its row. A text of the tags wins over a text of LRCLIB, and any text over none.
    /// </summary>
    /// <param name="connection">
    /// The connection of the writing transaction.
    /// </param>
    /// <param name="fromRecording">
    /// The recording the track had.
    /// </param>
    /// <param name="toRecording">
    /// The recording the track has now.
    /// </param>
    internal static void Carry(SqliteConnection connection, long fromRecording, long toRecording)
    {
        const string Rank = "CASE WHEN outcome NOT IN ('synced', 'plain') THEN 0 WHEN source = 'tag' THEN 2 ELSE 1 END";
        connection.Execute(
            $"""
            INSERT OR REPLACE INTO lyrics (recording_id, plain, synced_lrc, source, fetched_at, outcome, checked_at, attempts, retry_at, query, file_id)
            SELECT @to, plain, synced_lrc, source, fetched_at, outcome, checked_at, 0, NULL, query, file_id FROM lyrics
            WHERE recording_id = @from AND outcome IN ('synced', 'plain')
                AND {Rank} > coalesce((SELECT {Rank} FROM lyrics WHERE recording_id = @to), 0)
            """,
            ("@from", fromRecording), ("@to", toRecording));
    }

    /// <summary>
    /// Removes the lyrics a tag gave when that same file has lost its tag. Lyrics another file gave, or a file that is gone, stay.
    /// </summary>
    /// <param name="connection">
    /// The connection of the writing transaction.
    /// </param>
    /// <param name="recordingId">
    /// The recording.
    /// </param>
    /// <param name="fileId">
    /// The file whose tag has no lyrics any more.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the lyrics were removed.
    /// </returns>
    internal static bool RemoveFromTags(SqliteConnection connection, long recordingId, long fileId)
    {
        return connection.Execute(
            "DELETE FROM lyrics WHERE recording_id = @r AND source = @source AND file_id = @f",
            ("@r", recordingId), ("@source", TagSource), ("@f", fileId)) > 0;
    }

    /// <summary>
    /// Stores the answer of the services about a recording. A text never replaces the text of the tags, and an answer without a text never
    /// removes a text that is stored.
    /// </summary>
    /// <param name="connection">
    /// The connection of the writing transaction.
    /// </param>
    /// <param name="recordingId">
    /// The recording.
    /// </param>
    /// <param name="outcome">
    /// What was answered.
    /// </param>
    /// <param name="text">
    /// The lyrics, with <see cref="LyricsOutcome.Synced"/> and <see cref="LyricsOutcome.Plain"/>.
    /// </param>
    /// <param name="query">
    /// What was asked.
    /// </param>
    /// <param name="now">
    /// The current time.
    /// </param>
    /// <param name="retryAt">
    /// The time before which the recording is not asked about again on its own; <see langword="null"/> for an outcome that stands.
    /// </param>
    /// <param name="source">
    /// Where the answer came from.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the row changed.
    /// </returns>
    internal static bool SaveLookup(SqliteConnection connection, long recordingId, LyricsOutcome outcome, LyricsText? text, string query, long now, long? retryAt,
        string source = LrclibSource)
    {
        var hasText = outcome is LyricsOutcome.Synced or LyricsOutcome.Plain;
        var failed = outcome == LyricsOutcome.Unavailable;
        return connection.Execute(
            $"""
            INSERT INTO lyrics (recording_id, plain, synced_lrc, source, fetched_at, outcome, checked_at, attempts, retry_at, query)
            VALUES (@r, @p, @s, @source, @now, @o, @now, @failed, @retry, @q)
            ON CONFLICT (recording_id) DO UPDATE SET plain = excluded.plain, synced_lrc = excluded.synced_lrc, source = excluded.source,
                fetched_at = excluded.fetched_at, outcome = excluded.outcome, checked_at = excluded.checked_at,
                attempts = CASE WHEN @failed = 1 THEN lyrics.attempts + 1 ELSE 0 END, retry_at = excluded.retry_at, query = excluded.query,
                file_id = NULL
            WHERE {(hasText ? "lyrics.source <> @tag OR lyrics.outcome NOT IN ('synced', 'plain')" : "lyrics.outcome NOT IN ('synced', 'plain')")}
            """,
            ("@r", recordingId), ("@p", hasText ? Blank(text?.Plain) : null), ("@s", outcome == LyricsOutcome.Synced ? Blank(text?.SyncedLrc) : null),
            ("@source", source), ("@now", now), ("@o", LyricsOutcomes.Name(outcome)), ("@failed", failed ? 1 : 0), ("@retry", retryAt), ("@q", query),
            ("@tag", TagSource)) > 0;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
