using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.AcoustId;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// What the pass did with the names of one file.
/// </summary>
public enum TidyStep
{
    /// <summary>
    /// Nothing: the names are clean, the file is the owner's, or the collection cannot be read now.
    /// </summary>
    Nothing,

    /// <summary>
    /// The names were fixed.
    /// </summary>
    Fixed,

    /// <summary>
    /// Nothing sure was found: the owner decides in «Неаккуратные названия».
    /// </summary>
    Offered,

    /// <summary>
    /// AcoustID is asked first; the file is looked at again once it answers.
    /// </summary>
    Waiting,
}

/// <summary>
/// What became of «Вернуть как было».
/// </summary>
public enum TidyUndoResult
{
    /// <summary>
    /// The names or the cover of before are back.
    /// </summary>
    Restored,

    /// <summary>
    /// The names or the cover changed since the fix: nothing was put back, and the fix leaves the list.
    /// </summary>
    Changed,

    /// <summary>
    /// The collection cannot be read now, or the fix is gone.
    /// </summary>
    Failed,

    /// <summary>
    /// A track plays or a peer receives its file: nothing was changed, it can be tried again.
    /// </summary>
    Busy,
}

/// <summary>
/// What «Исправить» did.
/// </summary>
/// <param name="Fixed">
/// Tracks whose names are tidy now.
/// </param>
/// <param name="Failed">
/// Tracks left as they were.
/// </param>
/// <param name="Undo">
/// «Отменить».
/// </param>
public sealed record TidyFixResult(int Fixed, int Failed, LibraryUndo Undo);

/// <summary>
/// Tidies untidy names: by the fingerprint first (AcoustID recognized the recording for sure, MusicBrainz gives its names), then by the safe
/// rules over the tags, and offers the owner what is not sure. Every fix keeps the tags of before and is undone with «Вернуть как было». A file the
/// owner edited or kept as it is is never changed.
/// </summary>
public sealed class TidyFixes
{
    /// <summary>
    /// The largest difference between the length of the file and the length MusicBrainz has for the recording.
    /// </summary>
    public const long DurationLimitMs = 7000;

    private readonly LibraryDbWriter _writer;
    private readonly FileRewriter _rewriter;
    private readonly TagReader _reader;
    private readonly ExternalServices _services;
    private readonly TimeProvider _time;
    private readonly ILogger<TidyFixes> _logger;
    private readonly MusicBrainzClient? _client;
    private readonly AnalysisStore? _analysis;
    private readonly HealthSignals? _signals;
    private readonly Func<bool> _analysisOn;
    private readonly bool _gathersAlbums;

    /// <summary>
    /// Creates the fixes.
    /// </summary>
    /// <param name="writer">
    /// The library database writer.
    /// </param>
    /// <param name="rewriter">
    /// The safe rewrite of the tags of a file.
    /// </param>
    /// <param name="reader">
    /// Reads the tags of a file (its comment, which the library does not keep).
    /// </param>
    /// <param name="services">
    /// The switches of the external services.
    /// </param>
    /// <param name="time">
    /// The clock.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    /// <param name="client">
    /// MusicBrainz, which gives the names of a recognized recording; without it only the rules over the tags run.
    /// </param>
    /// <param name="analysis">
    /// The analysis of the files, through which AcoustID is asked about a file.
    /// </param>
    /// <param name="signals">
    /// Tells the report that its lists changed.
    /// </param>
    /// <param name="analysisOn">
    /// Whether the collection is analyzed: a file without a fingerprint waits for it only then.
    /// </param>
    /// <param name="gathersAlbums">
    /// Whether tracks that came together get their album from <see cref="AlbumRegroups"/>, not one by one from here.
    /// </param>
    public TidyFixes(LibraryDbWriter writer, FileRewriter rewriter, TagReader reader, ExternalServices services, TimeProvider time, ILogger<TidyFixes> logger,
        MusicBrainzClient? client = null, AnalysisStore? analysis = null, HealthSignals? signals = null, Func<bool>? analysisOn = null,
        bool gathersAlbums = false)
    {
        _gathersAlbums = gathersAlbums;
        _writer = writer;
        _rewriter = rewriter;
        _reader = reader;
        _services = services;
        _time = time;
        _logger = logger;
        _client = client;
        _analysis = analysis;
        _signals = signals;
        _analysisOn = analysisOn ?? (static () => true);
    }

    private long Now => _time.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>
    /// Looks at the names of one file by itself: the fingerprint first, then the safe rules; what is not sure stays an offer.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="intent">
    /// The purpose of the requests to MusicBrainz.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <param name="mayGoOn">
    /// Asked again before the file itself is changed: whether the automatic work may go on. A fix that may not waits for the next pass.
    /// </param>
    /// <returns>
    /// What was done.
    /// </returns>
    public async Task<TidyStep> TidyAsync(long fileId, OutboundIntent intent, CancellationToken token, Func<bool>? mayGoOn = null)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        if (await CandidateAsync(fileId, token).ConfigureAwait(false) is not { Due: true } candidate)
        {
            return TidyStep.Nothing;
        }

        // The fingerprint first: AcoustID is asked when it was not yet, and the file waits for its answer.
        var heard = await HeardAsync(fileId, token).ConfigureAwait(false);
        if (heard.Wait)
        {
            await WaitAsync(fileId, heard.Authorize, token).ConfigureAwait(false);
            return TidyStep.Waiting;
        }

        if (heard.Recording is { } recordingMbid && _client is not null && _services.IsEnabled(OutboundProvider.MusicBrainz))
        {
            Named? named;
            try
            {
                named = await NamesOfAsync(candidate, recordingMbid, heard.DurationMs, intent, token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is TidyDeferredException or PlaybackDeferredException)
            {
                // MusicBrainz did not answer, or music began: the file waits for the next pass, the fingerprint still goes first.
                return TidyStep.Nothing;
            }

            if (named is { } found)
            {
                if (!found.Sure)
                {
                    await OfferAsync(candidate, found.Edit, TidySource.Fingerprint, token).ConfigureAwait(false);
                    return TidyStep.Offered;
                }

                if (NamesAgree(candidate, found.Edit))
                {
                    await _writer.ExecuteAsync(c => TidyNames.Confirm(c, fileId, candidate.Title, Now), token).ConfigureAwait(false);
                    return TidyStep.Nothing;
                }

                var result = await ApplyAsync(candidate, found.Edit, TidySource.Fingerprint, found.Summary, automatic: true, mayGoOn, token)
                    .ConfigureAwait(false);
                return result ? TidyStep.Fixed : TidyStep.Nothing;
            }
        }

        // Then the rules over the tags: only what repeats another tag exactly or is on a list of junk.
        if (candidate.Proposal.Sure.IsEmpty)
        {
            await OfferAsync(candidate, null, TidySource.Rules, token).ConfigureAwait(false);
            return TidyStep.Offered;
        }

        var applied = await ApplyAsync(candidate, EditOf(candidate.Proposal.Sure), TidySource.Rules, null, automatic: true, mayGoOn, token)
            .ConfigureAwait(false);
        return applied ? TidyStep.Fixed : TidyStep.Nothing;
    }

    /// <summary>
    /// «Исправить» of «Неаккуратные названия»: the names the row offers, with «Отменить».
    /// </summary>
    /// <param name="fileIds">
    /// The files.
    /// </param>
    /// <param name="token">
    /// Gives up between files.
    /// </param>
    /// <param name="progress">
    /// Told how many files are behind after each file.
    /// </param>
    /// <returns>
    /// What became of the files.
    /// </returns>
    public async Task<TidyFixResult> FixAsync(IReadOnlyList<long> fileIds, CancellationToken token = default, IProgress<int>? progress = null)
    {
        var done = new List<long>();
        var failed = 0;
        var behind = 0;
        foreach (var fileId in fileIds.Distinct())
        {
            token.ThrowIfCancellationRequested();
            var fixedOne = false;
            try
            {
                var candidate = await CandidateAsync(fileId, token).ConfigureAwait(false);
                if (candidate is { Offered: true, StoredFix: not null } && candidate.StoredSource != candidate.Source)
                {
                    // The names were found for the file that was here before: the pass looks at this one anew.
                    await _writer.ExecuteAsync(c => c.Execute("DELETE FROM tidy_name WHERE file_id = @f AND state = 'offer'", ("@f", fileId)), token).ConfigureAwait(false);
                }
                else if (candidate is { Offered: true })
                {
                    var (edit, source) = candidate.StoredFix is { } stored
                        ? (stored, TidySource.Fingerprint)
                        : (EditOf(candidate.Proposal.Full), TidySource.Rules);
                    fixedOne = await ApplyAsync(candidate, edit, source, null, automatic: false, null, token).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException)
            {
                _logger.LogInformation($"The names of a file were not tidied ({exception.GetType().Name}).");
            }

            if (fixedOne)
            {
                done.Add(fileId);
            }
            else
            {
                failed++;
            }

            progress?.Report(++behind);
        }

        _signals?.Raise();
        return new TidyFixResult(done.Count, failed, new LibraryUndo(async () =>
        {
            foreach (var fileId in done)
            {
                await UndoAsync(fileId).ConfigureAwait(false);
            }
        }));
    }

    /// <summary>
    /// «Оставить как есть» of an offer: the names stay and the file is not offered again. A fix the automatic work made meanwhile is taken back.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <returns>
    /// «Отменить», which offers the file again.
    /// </returns>
    public async Task<LibraryUndo> KeepAsync(long fileId)
    {
        var now = Now;
        var (earlier, fix) = await _writer.ExecuteAsync(c =>
        {
            var (state, undo, pending) = c.Query("SELECT state, undo_tags, undo_pending FROM tidy_name WHERE file_id = @f",
                r => (r.GetString(0), r.GetStringOrNull(1), r.GetBoolean(2)), ("@f", fileId)).FirstOrDefault();
            if (pending)
            {
                // The former names are on their way back into the file already, and the file is the owner's until then.
                return (state, (string?)null);
            }

            c.Execute(
                """
                INSERT INTO tidy_name (file_id, state, created_at, updated_at) VALUES (@f, 'kept', @now, @now)
                ON CONFLICT (file_id) DO UPDATE SET state = 'kept', updated_at = @now
                """,
                ("@f", fileId), ("@now", now));
            return (state, state == "fixed" ? undo : null);
        }).ConfigureAwait(false);
        if (fix is not null && JsonSerializer.Deserialize(fix, TagEditJson.Default.TagEdit) is { } before)
        {
            // «Отменить» looks at the names anew: the fix they had is gone.
            earlier = null;
            await TakeBackAsync(fileId, before).ConfigureAwait(false);
        }

        _signals?.Raise();
        return new LibraryUndo(async () =>
        {
            await _writer.ExecuteAsync(c => earlier is null
                ? c.Execute("DELETE FROM tidy_name WHERE file_id = @f AND state = 'kept'", ("@f", fileId))
                : c.Execute("UPDATE tidy_name SET state = @s WHERE file_id = @f AND state = 'kept'", ("@s", earlier), ("@f", fileId))).ConfigureAwait(false);
            _signals?.Raise();
        });
    }

    // The record says «kept» already, so a write that has not reached the file does not go on. One that has is undone like any other fix.
    private async Task TakeBackAsync(long fileId, TagEdit before)
    {
        try
        {
            if (await _rewriter.WithdrawTidyAsync(fileId, before).ConfigureAwait(false))
            {
                return;
            }

            await _writer.ExecuteAsync(c => c.Execute("UPDATE tidy_name SET state = 'fixed' WHERE file_id = @f AND state = 'kept'", ("@f", fileId))).ConfigureAwait(false);
            if (await UndoAsync(fileId).ConfigureAwait(false) is TidyUndoResult.Restored or TidyUndoResult.Changed)
            {
                await _writer.ExecuteAsync(c => c.Execute("UPDATE tidy_name SET state = 'kept' WHERE file_id = @f AND state IN ('undone', 'accepted')", ("@f", fileId)))
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogInformation($"The fix of a kept file was not taken back ({exception.GetType().Name}).");
        }
    }

    /// <summary>
    /// «Вернуть как было» of a fix of names: the tags of before go back into the library and, when the fix was written into it, into the file.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <returns>
    /// What became of it.
    /// </returns>
    public async Task<TidyUndoResult> UndoAsync(long fileId)
    {
        var row = await _writer.Database.ReadAsync(c => c.Query(
            """
            SELECT undo_tags, wrote_file, after_title, after_artist, after_album, fix_tags, owner_revision, undo_pending
            FROM tidy_name WHERE file_id = @f AND state = 'fixed'
            """,
            r => (Undo: r.GetStringOrNull(0), Wrote: r.GetBoolean(1), Title: r.GetStringOrNull(2), Artist: r.GetStringOrNull(3), Album: r.GetStringOrNull(4),
                Fix: r.GetStringOrNull(5), Revision: r.GetInt64(6), Pending: r.GetBoolean(7)),
            ("@f", fileId)).FirstOrDefault()).ConfigureAwait(false);
        if (row.Undo is null || JsonSerializer.Deserialize(row.Undo, TagEditJson.Default.TagEdit) is not { } undo)
        {
            return TidyUndoResult.Failed;
        }

        bool StillApplied(SqliteConnection c) => OwnerEdits.RevisionOf(c, fileId) == row.Revision && Names(c, fileId) is { } names
            && Same(names.Title, row.Title) && Same(names.Artist, row.Artist) && Same(names.Album, row.Album);
        void Record(SqliteConnection c) => c.Execute("UPDATE tidy_name SET state = 'undone', updated_at = @now WHERE file_id = @f",
            ("@now", Now), ("@f", fileId));

        TidyUndoResult result;
        try
        {
            if (!row.Pending && !await _writer.Database.ReadAsync(StillApplied).ConfigureAwait(false))
            {
                result = TidyUndoResult.Changed;
            }
            else if (row.Wrote)
            {
                // After the album of the file was gathered only the names are taken back, so only they have to be there.
                var fix = JsonSerializer.Deserialize(row.Fix ?? "{}", TagEditJson.Default.TagEdit) ?? new TagEdit();
                result = await _rewriter.UndoTidyAsync(fileId, undo, undo.TargetPath is null ? AlbumChangeRules.WithoutAlbum(fix) : fix, StillApplied, default)
                    .ConfigureAwait(false);
            }
            else
            {
                result = await _rewriter.RestoreTidyCatalogueAsync(fileId, undo, StillApplied, Record, default).ConfigureAwait(false)
                    ? TidyUndoResult.Restored : TidyUndoResult.Failed;
            }

            if (result == TidyUndoResult.Changed)
            {
                // The owner or another fix changed the names since: putting back the old ones would undo that too.
                await _writer.ExecuteAsync(c => c.Execute("UPDATE tidy_name SET state = 'accepted', undo_tags = NULL WHERE file_id = @f AND undo_pending = 0",
                    ("@f", fileId))).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException)
        {
            _logger.LogInformation($"A fix of names was not undone ({exception.GetType().Name}).");
            result = TidyUndoResult.Failed;
        }

        _signals?.Raise();
        return result;
    }

    /// <summary>
    /// «Принять все» of «Исправлено автоматически»: the fixes stay, their undo is forgotten and they leave the list.
    /// </summary>
    /// <returns>
    /// A task that completes when the fixes are accepted.
    /// </returns>
    public async Task AcceptAllAsync()
    {
        var now = Now;
        await _writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE tidy_name SET state = 'accepted', undo_tags = NULL, updated_at = @now WHERE state = 'fixed' AND automatic = 1 AND undo_pending = 0", ("@now", now));
            c.Execute("UPDATE tidy_cover SET state = 'accepted', updated_at = @now WHERE state = 'fixed'", ("@now", now));
            c.Execute("UPDATE duplicate_merge SET accepted = 1 WHERE automatic = 1");
            c.Execute("""
                UPDATE album_change_member SET undo = NULL, tidy_undo = NULL WHERE change_id IN
                    (SELECT id FROM album_change WHERE state = 'done' AND undo_of IS NULL AND decision IS NULL)
                """);
            c.Execute("UPDATE album_change SET decision = 'accepted', updated_at = @now WHERE state = 'done' AND undo_of IS NULL AND decision IS NULL", ("@now", now));
        }).ConfigureAwait(false);
        _signals?.Raise();
    }

    /// <summary>
    /// Builds the tags of a fix from the names the rules give.
    /// </summary>
    /// <param name="fields">
    /// The names.
    /// </param>
    /// <returns>
    /// The tags to write.
    /// </returns>
    internal static TagEdit EditOf(TidyFields fields)
    {
        var clear = new List<string>();
        if (fields.ClearAlbum)
        {
            clear.Add("album");
        }

        if (fields.ClearComment)
        {
            clear.Add("comment");
        }

        return new TagEdit
        {
            Title = fields.Title,
            Artist = fields.Artist,
            Album = fields.ClearAlbum ? null : fields.Album,
            TrackNumber = fields.TrackNumber,
            Comment = fields.ClearComment ? null : fields.Comment,
            Clear = clear.Count == 0 ? null : clear,
        };
    }

    /// <summary>
    /// The names of a file as the library has them now, with its comment read from the file when the library knows it carries a site. Nothing while the
    /// file on the disk is not the one the library read: a fix is decided from known bytes, and no other file gets it.
    /// </summary>
    private async Task<TidyCandidate?> CandidateAsync(long fileId, CancellationToken token)
    {
        var known = await _writer.Database.ReadAsync(c => c.Query(
            "SELECT path, fact_watermark, size, mtime, sha256 FROM file WHERE id = @f",
            r => (Path: r.GetString(0), Watermark: r.GetBoolean(1), Stamp: new FileStamp(r.GetInt64(2), r.GetInt64(3)), Sha: r.GetStringOrNull(4)), ("@f", fileId))
            .FirstOrDefault(), token).ConfigureAwait(false);
        if (known.Path is null)
        {
            return null;
        }

        string? source;
        try
        {
            source = await _rewriter.SourceAsync(fileId, known.Path, known.Stamp, known.Sha, token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogInformation($"A file with untidy names could not be read ({exception.GetType().Name}).");
            source = null;
        }

        if (source is null)
        {
            return null;
        }

        var comment = default(string);
        var read = false;
        if (known.Watermark)
        {
            try
            {
                comment = _reader.Read(known.Path, _reader.Sniff(known.Path), withArtwork: false).Comment;
                read = true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(exception, "The comment of a file could not be read.");
            }
        }

        var candidate = await _writer.Database.ReadAsync(c => TidyNames.Read(c, fileId, read ? new CommentRead(comment) : null).FirstOrDefault(), token)
            .ConfigureAwait(false);
        return candidate is null ? null : candidate with { Source = source };
    }

    private sealed record Heard(bool Wait, bool Authorize, string? Recording, long? DurationMs);

    // Where AcoustID stands with the file: a sure recording, an answer to wait for, or nothing to hope for.
    private async Task<Heard> HeardAsync(long fileId, CancellationToken token)
    {
        var row = await _writer.Database.ReadAsync(c => c.Query(
            """
            SELECT a.state, a.fingerprint IS NOT NULL, a.acoustid_state, a.acoustid_recording_mbid, a.lookup_requested, a.local_replacement, f.duration_ms
            FROM file f LEFT JOIN file_analysis a ON a.file_id = f.id WHERE f.id = @f
            """,
            r => (State: r.GetStringOrNull(0), Fingerprint: !r.IsDBNull(1) && r.GetBoolean(1), AcoustId: r.GetStringOrNull(2), Recording: r.GetStringOrNull(3),
                Requested: !r.IsDBNull(4) && r.GetBoolean(4), Local: !r.IsDBNull(5) && r.GetBoolean(5), Duration: r.GetInt64OrNull(6)),
            ("@f", fileId)).FirstOrDefault(), token).ConfigureAwait(false);
        if (row.AcoustId == VerificationState.Confirmed && row.Recording is { } recording)
        {
            return new Heard(false, false, recording, row.Duration);
        }

        // Without MusicBrainz the recording would give no names, and without AcoustID there is nothing to wait for.
        if (_client is null || _analysis is null || row.Local || !_services.IsEnabled(OutboundProvider.AcoustID) || !_services.IsEnabled(OutboundProvider.MusicBrainz))
        {
            return new Heard(false, false, null, row.Duration);
        }

        if (row.Fingerprint && row.AcoustId is VerificationState.None or VerificationState.Deferred)
        {
            return new Heard(true, !row.Requested, null, row.Duration);
        }

        // The fingerprint is not built yet: the analysis gives it soon, unless the owner switched the analysis of the collection off.
        return new Heard(row.State == "pending" && _analysisOn(), false, null, row.Duration);
    }

    // The file waits for AcoustID: asked out of turn when it was not, and the enrichment leaves its answer to this pass.
    private async Task WaitAsync(long fileId, bool authorize, CancellationToken token)
    {
        var now = Now;
        var tracks = await _writer.ExecuteAsync(c =>
        {
            c.Execute(
                """
                INSERT INTO tidy_name (file_id, state, created_at, updated_at) VALUES (@f, 'waiting', @now, @now)
                ON CONFLICT (file_id) DO UPDATE SET state = 'waiting', updated_at = @now WHERE tidy_name.state IN ('waiting', 'offer')
                """,
                ("@f", fileId), ("@now", now));
            return authorize ? AnalysisStore.Authorize(c, fileId, tidy: true) : null;
        }, token).ConfigureAwait(false);
        if (tracks is not null)
        {
            _analysis?.Announce(tracks);
        }
    }

    private sealed record Named(TagEdit Edit, bool Sure, string? Summary);

    /// <summary>
    /// The names MusicBrainz has for the recording AcoustID recognized. They are taken without the owner only when the length agrees and the
    /// tags, once their junk is out, do not name another song or another artist; the album and the number come along only when the album tag is empty
    /// or junk, or the track is alone in its album.
    /// </summary>
    private async Task<Named?> NamesOfAsync(TidyCandidate candidate, string recordingMbid, long? durationMs, OutboundIntent intent, CancellationToken token)
    {
        MbRecording? recording;
        try
        {
            recording = (await _client!.GetRecordingAsync(recordingMbid, intent, token).ConfigureAwait(false)).Value;
            if (recording is null)
            {
                return null;
            }

            if (durationMs is { } length && recording.LengthMs is { } mbLength && Math.Abs(length - mbLength) > DurationLimitMs)
            {
                // The recording is another cut of the song: its names may not fit this file.
                return null;
            }

            var facts = await _writer.Database.ReadAsync(c => c.Query(
                """
                SELECT f.fact_album, (SELECT count(*) FROM track t2 WHERE t2.release_id = t.release_id AND +t2.state = 'active')
                FROM track_file tf JOIN track t ON t.id = tf.track_id JOIN file f ON f.id = tf.file_id WHERE tf.file_id = @f ORDER BY tf.is_primary DESC LIMIT 1
                """,
                r => (Album: r.GetStringOrNull(0), Tracks: r.GetInt64(1)), ("@f", candidate.FileId)).FirstOrDefault(), token)
                .ConfigureAwait(false);
            var junkAlbum = string.IsNullOrWhiteSpace(facts.Album) || candidate.Proposal.Full.ClearAlbum;
            var albumTag = junkAlbum ? null : candidate.Proposal.Full.Album ?? facts.Album;
            var chosen = Identifier.ChooseRelease(recording.Releases, albumTag);
            var release = chosen is null ? null : (await _client.GetReleaseAsync(chosen.Id, intent, token).ConfigureAwait(false)).Value ?? chosen;
            var track = release?.Media.SelectMany(m => m.Tracks).FirstOrDefault(t => t.RecordingId == recording.Id);
            var full = new Identification(recording, release, track).ToTagEdit();

            // A real album of the library keeps its name, its order and its edition: one track moved to another edition would leave it.
            // The tracks that came together get their album together (AlbumRegroups).
            var takeAlbum = release is not null && (junkAlbum || facts.Tracks <= 1) && !(_gathersAlbums && await CameWithOthersAsync(candidate.FileId, token).ConfigureAwait(false));
            var edit = takeAlbum
                ? full
                : new TagEdit
                {
                    Title = full.Title, Artist = full.Artist, ArtistMbid = full.ArtistMbid, CreditedArtists = full.CreditedArtists,
                    RecordingMbid = full.RecordingMbid,
                };

            // What the rules found beyond the names: the junk of an album that stays, a site in the comment.
            var local = candidate.Proposal.Sure;
            edit = edit with
            {
                Album = takeAlbum ? edit.Album : local.ClearAlbum ? null : local.Album,
                TrackNumber = takeAlbum ? edit.TrackNumber : local.TrackNumber,
                Comment = local.ClearComment ? null : local.Comment,
                Clear = Clears(takeAlbum ? null : local.ClearAlbum, local.ClearComment),
            };

            // MusicBrainz names the song; which version of it this is, the tags say: «(Remastered 2011)» does not go.
            var localTitle = candidate.NewTitle ?? candidate.Title;
            var (title, keepsVersion) = TitleQualifiers.Merge(LocalTitle(candidate), edit.Title ?? recording.Title);
            edit = edit with { Title = title };
            var localArtist = candidate.NewArtist ?? candidate.Artist;
            var mbArtists = recording.Credits.Select(credit => credit.Name).Where(name => name.Length > 0).Append(recording.ArtistText).ToList();
            var titleAgrees = TagNoise.IsGenericTitle(localTitle) || RecordingMatcher.TitleSimilarity(localTitle, edit.Title ?? recording.Title) >= Identifier.ContradictionLimit
                || RecordingMatcher.TitleSimilarity(TagNoise.WithoutNoise(candidate.Title), edit.Title ?? recording.Title) >= Identifier.ContradictionLimit;
            var artistAgrees = string.IsNullOrWhiteSpace(localArtist) || RecordingMatcher.ArtistSimilarity([localArtist], mbArtists) >= Identifier.ContradictionLimit;
            var summary = EnrichmentStore.Summary(takeAlbum ? release?.Title : null, takeAlbum ? release?.Date : null);
            return new Named(edit, titleAgrees && artistAgrees && keepsVersion, summary);
        }
        catch (Exception exception) when (exception is MetadataUnavailableException or OutboundServiceDisabledException)
        {
            // The names of MusicBrainz wait for the next pass; the rules over the tags do not wait for them.
            _logger.LogInformation($"MusicBrainz gave no names for a recognized file ({exception.GetType().Name}).");
            throw new TidyDeferredException();
        }
    }

    // The tidy title; «(Explicit)», which only the owner may take out, is still in it.
    private static string LocalTitle(TidyCandidate candidate)
    {
        var tidy = candidate.NewTitle ?? candidate.Title;
        return TagNoise.ExplicitMark(candidate.Title) is { } mark && TagNoise.ExplicitMark(tidy) is null ? $"{tidy} {mark}" : tidy;
    }

    private Task<bool> CameWithOthersAsync(long fileId, CancellationToken token) => _writer.Database.ReadAsync(c =>
    {
        var batch = c.Scalar<long?>("""
            SELECT max(i.batch_id) FROM import_item i JOIN track_file tf ON tf.track_id = i.track_id WHERE tf.file_id = @f AND i.state = 'done'
            """, ("@f", fileId));
        if (batch is not null)
        {
            return c.Scalar<long>("SELECT count(DISTINCT track_id) FROM import_item WHERE batch_id = @b AND state = 'done'", ("@b", batch)) > 1;
        }

        var folder = Path.GetDirectoryName(c.Scalar<string>("SELECT path FROM file WHERE id = @f", ("@f", fileId))) + Path.DirectorySeparatorChar;
        return c.Scalar<long>("""
            SELECT count(*) FROM file WHERE publish_state = 'published' AND substr(path, 1, length(@p)) = @p AND instr(substr(path, length(@p) + 1), @s) = 0
            """, ("@p", folder), ("@s", Path.DirectorySeparatorChar.ToString())) > 1;
    }, token);

    // The track is named as MusicBrainz names it, and nothing else of it is to be tidied: the number in its title is a part of the title.
    private static bool NamesAgree(TidyCandidate candidate, TagEdit edit) => edit.Title == candidate.Title && Same(edit.Artist, candidate.Artist)
        && edit is { Album: null, TrackNumber: null, Comment: null, Clear: null };

    private static IReadOnlyList<string>? Clears(bool? album, bool comment)
    {
        var clear = new List<string>();
        if (album == true)
        {
            clear.Add("album");
        }

        if (comment)
        {
            clear.Add("comment");
        }

        return clear.Count == 0 ? null : clear;
    }

    /// <summary>
    /// Applies a fix: the library at once and the file by the safe rewrite, with what puts back the tags of before.
    /// </summary>
    private async Task<bool> ApplyAsync(TidyCandidate candidate, TagEdit edit, TidySource source, string? summary, bool automatic, Func<bool>? mayGoOn,
        CancellationToken token)
    {
        var (fileId, reasons) = (candidate.FileId, candidate.Proposal.Reasons);
        var identified = source == TidySource.Fingerprint;
        var json = JsonSerializer.Serialize(edit, TagEditJson.Default.TagEdit);
        var now = Now;
        bool StillWanted(SqliteConnection c) => c.Scalar<long>(
            $"""
            SELECT NOT EXISTS (SELECT 1 FROM owner_edit o WHERE o.file_id = @f)
                AND NOT EXISTS (SELECT 1 FROM enrichment_item e WHERE e.file_id = @f AND (e.outcome IN ('pending', 'found', 'needs_review')
                    OR e.outcome = 'kept' AND NOT EXISTS (SELECT 1 FROM tidy_name x WHERE x.file_id = @f AND x.owns_item = 1)))
                AND NOT EXISTS (SELECT 1 FROM tidy_name x WHERE x.file_id = @f AND x.state IN ({(automatic ? "'offer', 'fixed', 'undone', 'kept', 'accepted'" : "'undone', 'kept'")}))
            """, ("@f", fileId)) == 1;

        void Record(SqliteConnection c, TidyWrite write)
        {
            var undo = write.CatalogueOnly
                ? (write.OnlyHere ?? new TagEdit()) with { RecordingMbid = write.Catalogue?.RecordingMbid }
                : FileRewriter.TidyUndo(edit, write.Disk, write.Path);
            var before = write.Catalogue;
            var after = Names(c, fileId);
            var owned = write.OwnsItem || c.Scalar<long>("SELECT coalesce(max(owns_item), 0) FROM tidy_name WHERE file_id = @f", ("@f", fileId)) == 1;
            c.Execute(
                """
                INSERT INTO tidy_name (file_id, state, automatic, source, reasons, fix_tags, fix_source, undo_tags, wrote_file, owns_item, before_title, before_artist,
                    after_title, after_artist, after_album, owner_revision, created_at, updated_at)
                VALUES (@f, 'fixed', @auto, @source, @reasons, @fix, @sha, @undo, @wrote, @owns, @bt, @ba, @at, @aa, @al, @revision, @now, @now)
                ON CONFLICT (file_id) DO UPDATE SET state = 'fixed', automatic = excluded.automatic, source = excluded.source, reasons = excluded.reasons,
                    fix_tags = excluded.fix_tags, fix_source = excluded.fix_source, undo_tags = excluded.undo_tags, wrote_file = excluded.wrote_file, owns_item = excluded.owns_item,
                    before_title = excluded.before_title, before_artist = excluded.before_artist, after_title = excluded.after_title,
                    after_artist = excluded.after_artist, after_album = excluded.after_album, owner_revision = excluded.owner_revision,
                    undo_pending = 0, updated_at = excluded.updated_at
                """,
                ("@f", fileId), ("@revision", OwnerEdits.RevisionOf(c, fileId)), ("@auto", automatic ? 1 : 0), ("@source", source == TidySource.Fingerprint ? "fingerprint" : "rules"), ("@reasons", (long)reasons),
                ("@fix", json), ("@sha", candidate.Source), ("@undo", JsonSerializer.Serialize(undo, TagEditJson.Default.TagEdit)), ("@wrote", write.CatalogueOnly ? 0 : 1),
                ("@owns", owned ? 1 : 0), ("@bt", before?.Title), ("@ba", before?.Artists.FirstOrDefault()), ("@at", after?.Title), ("@aa", after?.Artist),
                ("@al", after?.Album), ("@now", now));
        }

        var result = await _rewriter.PlanTidyAsync(fileId, edit, candidate.Source!, identified, summary, StillWanted, Record, automatic, token).ConfigureAwait(false);
        switch (result)
        {
            case FileRewriter.ApplyResult.Write:
                await _rewriter.RunAsync(fileId, token, mayGoOn ?? (static () => true)).ConfigureAwait(false);
                break;
            case FileRewriter.ApplyResult.CatalogueOnly:
                break;
            default:
                return false;
        }

        _logger.LogInformation($"The names of file {fileId} were tidied ({source}, {reasons}).");
        _signals?.Raise();
        return true;
    }

    private async Task OfferAsync(TidyCandidate candidate, TagEdit? fix, TidySource source, CancellationToken token)
    {
        var now = Now;
        await _writer.ExecuteAsync(c => c.Execute(
            """
            INSERT INTO tidy_name (file_id, state, source, reasons, fix_tags, fix_source, created_at, updated_at)
            VALUES (@f, 'offer', @source, @reasons, @fix, @sha, @now, @now)
            ON CONFLICT (file_id) DO UPDATE SET state = 'offer', source = excluded.source, reasons = excluded.reasons, fix_tags = excluded.fix_tags,
                fix_source = excluded.fix_source, updated_at = excluded.updated_at
            WHERE tidy_name.state IN ('waiting', 'offer')
            """,
            ("@f", candidate.FileId), ("@source", source == TidySource.Fingerprint ? "fingerprint" : "rules"), ("@reasons", (long)candidate.Proposal.Reasons),
            ("@sha", candidate.Source), ("@fix", fix is null ? null : JsonSerializer.Serialize(fix, TagEditJson.Default.TagEdit)), ("@now", now)), token).ConfigureAwait(false);
        _signals?.Raise();
    }

    private sealed record CatalogueNames(string? Title, string? Artist, string? Album);

    // What the library shows of a file: the title, the first artist and the album tag.
    private static CatalogueNames? Names(SqliteConnection c, long fileId) => c.Query(
        """
        SELECT coalesce(t.title_override, rec.title),
            (SELECT a.name FROM recording_credit ra JOIN artist a ON a.id = ra.artist_id WHERE ra.recording_id = rec.id AND ra.role = 'primary' AND a.kind <> 'unknown'
                ORDER BY ra.position LIMIT 1),
            f.fact_album
        FROM track_file tf JOIN track t ON t.id = tf.track_id JOIN recording rec ON rec.id = t.recording_id JOIN file f ON f.id = tf.file_id
        WHERE tf.file_id = @f ORDER BY tf.is_primary DESC, t.id LIMIT 1
        """,
        r => new CatalogueNames(r.GetStringOrNull(0), r.GetStringOrNull(1), r.GetStringOrNull(2)), ("@f", fileId)).FirstOrDefault();

    private static bool Same(string? a, string? b) => NameNormalizer.Normalize(a) == NameNormalizer.Normalize(b);
}

/// <summary>
/// Where the names of a fix came from.
/// </summary>
internal enum TidySource
{
    /// <summary>
    /// The rules over the tags.
    /// </summary>
    Rules,

    /// <summary>
    /// MusicBrainz, for the recording AcoustID recognized.
    /// </summary>
    Fingerprint,
}

/// <summary>
/// The comment of a file, read from the file itself.
/// </summary>
/// <param name="Comment">
/// The comment, or <see langword="null"/> when the file has none.
/// </param>
internal sealed record CommentRead(string? Comment);

/// <summary>
/// MusicBrainz did not answer for a recognized file: the file waits for the next pass.
/// </summary>
internal sealed class TidyDeferredException : Exception
{
    /// <summary>
    /// Creates the exception.
    /// </summary>
    public TidyDeferredException()
        : base("MusicBrainz did not answer.")
    {
    }
}
