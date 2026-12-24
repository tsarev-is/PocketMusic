using PocketMusic.Core.Analysis;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.State;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sync;
using System.Text.RegularExpressions;

namespace PocketMusic.Core.DataSafety.Publishing;

public sealed partial class FileSwapService
{
    private async Task<FileSwapResult> ContinueAsync(long id, CancellationToken token,
        IReadOnlyDictionary<long, StagedMeasurements>? stagedMeasurements = null)
    {
        // Read in this flow, before any transaction: the writer may run them on another thread.
        var attended = AttendedGuard;
        var root = await _writer.Database.ReadAsync(c => Root(c, id), token).ConfigureAwait(false);
        if (!HasAccess) return Result(root) with { Reason = Access };
        // A replacement nobody pressed for switches only in the work that downloaded it, under its check; anywhere else it waits as it is.
        var guard = Unattended(root.Operation) ? attended ?? Refuse : null;
        try
        {
            if (root.State == "review")
                await ProcessReviewAsync(root, token).ConfigureAwait(false);
            if (root.State == "pending")
            {
                if (await AskAboutUnprovenAsync(id, token).ConfigureAwait(false))
                    return await FinishPendingAsync(root, token).ConfigureAwait(false);
                if (guard is not null)
                {
                    var held = await _writer.ExecuteAsync(c => Hold(c, Root(c, id), guard), token).ConfigureAwait(false);
                    if (held == Deferred) return Result(root) with { Reason = Deferred };
                    if (held is not null) return await FinishPendingAsync(root, token).ConfigureAwait(false);
                }

                var problem = await _writer.ExecuteAsync(c => Prepare(c, Root(c, id)), token).ConfigureAwait(false);
                if (problem is not null)
                {
                    _crash.Reach("file-swap-cancelled");
                    return await FinishPendingAsync(root, token).ConfigureAwait(false);
                }
                _crash.Reach("file-swap-reserved");

                var members = await _writer.Database.ReadAsync(c => Members(c, Root(c, id)), token).ConfigureAwait(false);
                var measured = stagedMeasurements ?? new Dictionary<long, StagedMeasurements>();
                foreach (var member in members)
                {
                    if (_audio is null || member.UndoOf is not null) continue;
                    if (!measured.TryGetValue(member.Id, out var measurement))
                        return Result(root) with { Reason = PublishCodes.IoError };
                    if (measurement.Error == PublishCodes.Interrupted)
                        return Result(root) with { Reason = PublishCodes.Interrupted };
                    if (measurement.Error is { } error)
                        return await CancelPreparationAsync(member, error).ConfigureAwait(false);
                }
                var sources = await _writer.Database.ReadAsync(c => members.ToDictionary(row => row.Id,
                    row => row.Staging ?? ExistingCopy(c, row)), token).ConfigureAwait(false);
                var remainingBytes = members.DistinctBy(row => row.Target).Where(row => !_files.FileExists(row.Target!))
                    .Sum(row => _files.GetStamp(sources[row.Id])?.Size ?? 0);
                var retirementScratch = members.Max(row => _files.GetStamp(row.PreviousPath!)?.Size ?? 0);
                if (remainingBytes > 0 && _files.GetFreeSpace(LibraryRoot) < remainingBytes + retirementScratch)
                    return Result(root) with { Reason = PublishCodes.NoSpace };
                foreach (var member in members)
                {
                    token.ThrowIfCancellationRequested();
                    EnsureAccess();
                    var staged = sources[member.Id];
                    if (!InstallCopy(staged, member.Target!, member.NewSha!))
                        return await CancelPreparationAsync(member, member.UndoOf is null ? PublishCodes.Lost : Removed).ConfigureAwait(false);
                }
                _crash.Reach("file-swap-pending");
                // The bytes are hashed and the tags read before the transaction; inside it only their stamps are compared.
                var inspected = await InspectAsync(id, token).ConfigureAwait(false);
                // Once all final paths exist, the only commit point is one writer transaction for the entire group.
                var switched = await _scan.RunAsync(() => _writer.ExecuteAsync(c => Switch(c, Root(c, id), inspected, measured, guard, token)), token)
                    .ConfigureAwait(false);
                _crash.Reach(switched ? "file-swap-switched" : "file-swap-cancelled");
                if (!switched)
                    await AskAboutUnprovenAsync(id, token).ConfigureAwait(false);
                var finished = await FinishPendingAsync(root, token).ConfigureAwait(false);
                // The check stopped the switch at its very moment: the copies wait in place for the next run of the work.
                return guard is not null && finished.State == "pending" ? finished with { Reason = Deferred } : finished;
            }

            return await FinishPendingAsync(root, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or AnalysisEnvironmentException)
        {
            _log.LogWarning(ex, "File swap {Swap} will be retried.", id);
            var current = await _writer.Database.ReadAsync(c => Root(c, id), token).ConfigureAwait(false);
            return Result(current) with { Reason = HasAccess ? PublishCodes.IoError : Access };
        }

        async Task<FileSwapResult> CancelPreparationAsync(Swap member, string reason)
        {
            EnsureAccess();
            await _writer.ExecuteAsync(c => SetGroup(c, id, "cancelled", reason, member.Position), token).ConfigureAwait(false);
            return await FinishPendingAsync(root, token).ConfigureAwait(false);
        }
    }

    // Whether the copy check of this version, with evidence that is still trusted, confirmed a copy nobody chose. An undo needs no proof.
    private bool IsProven(Swap row) => row.UndoOf is not null || UnprovenReason(row) is null;

    private CopyReason? UnprovenReason(Swap row)
    {
        if (row.VerifierVersion != CopyVerdict.VerifierVersion || row.Decision != DecisionName(CopyDecision.SameVersion)
            || !Enum.TryParse<CopyEvidence>(row.Evidence, ignoreCase: true, out var evidence))
            return CopyReason.EvidenceMissing;
        var calibration = _verifier?.Calibration ?? CopyCalibration.Shipped;
        return calibration.Passed && calibration.Accepts(evidence) ? null : CopyReason.Calibration;
    }

    private static bool NeedsProof(Swap root) => root.Unattended || Unattended(root.Operation);

    // A pending group nobody pressed for whose proof is missing or old (an older version recorded it, or its evidence is no longer trusted) goes
    // to «Нужна проверка» with its staged copies; what was already installed for it is taken back. Repeating it after a crash is safe.
    private async Task<bool> AskAboutUnprovenAsync(long id, CancellationToken token)
    {
        var asked = await _writer.ExecuteAsync(c =>
        {
            var root = Root(c, id);
            if (root.State != "pending" || !NeedsProof(root) || !HasGrant(c, root)) return false;
            var members = Members(c, root);
            if (members.All(IsProven)) return false;
            foreach (var row in members)
            {
                if (row.Target is { } target)
                {
                    EnsureAccess();
                    if (c.Scalar<long>("SELECT count(*) FROM file WHERE path=@path", ("@path", target)) == 0)
                    {
                        if (Valid(target, row.NewSha!)) _files.Delete(target);
                        _files.Delete(PublishJob.PartPathOf(target));
                    }
                }

                c.Execute("UPDATE file_swap SET target_path=NULL,previous_path=NULL,trash_path=NULL WHERE id=@id", ("@id", row.Id));
                if (row.UndoOf is null && UnprovenReason(row) is { } reason)
                    c.Execute("UPDATE file_swap SET copy_decision=@decision,copy_reason=@why WHERE id=@id",
                        ("@decision", DecisionName(CopyDecision.NeedsReview)), ("@why", ReasonName(reason)), ("@id", row.Id));
            }

            SetGroup(c, id, "review");
            return true;
        }, token).ConfigureAwait(false);
        if (!asked) return false;
        _log.LogInformation($"Replacement {id} has no current proof of its copies and waits for the owner.");
        ReviewsChanged?.Invoke();
        return true;
    }

    private async Task<FileSwapResult> FinishPendingAsync(Swap root, CancellationToken token)
    {
        var id = root.Id;
        var current = await _writer.Database.ReadAsync(c => Root(c, id), token).ConfigureAwait(false);
        if (current.State == "cancelled")
            await CleanCancelledAsync(current, token).ConfigureAwait(false);
        else if (current.State is "switched" or "retired")
            await FinishSwitchAsync(current, token).ConfigureAwait(false);
        else if (current.State is "expired" or "done")
            await CleanStagingAsync(current, token).ConfigureAwait(false);
        await NotifyDownloadAsync(id, token).ConfigureAwait(false);
        return Result(await _writer.Database.ReadAsync(c => Root(c, id), token).ConfigureAwait(false));
    }

    private async Task ProcessReviewAsync(Swap root, CancellationToken token)
    {
        var expired = Time(root.Created) + TrashPurger.RetentionPeriod <= _clock.GetUtcNow();
        var revoked = await _writer.ExecuteAsync(c => !HasGrant(c, root), token).ConfigureAwait(false);
        if (!expired && !revoked && !root.AsNew) return;

        if (root.Kind == "import")
        {
            var members = await _writer.Database.ReadAsync(c => Members(c, root), token).ConfigureAwait(false);
            foreach (var member in members.Where(row => !row.Imported))
            {
                EnsureAccess();
                if (member.Staging is not { } path || !Valid(path, member.NewSha!))
                    throw new IOException("An import review candidate is missing or changed.");
                // The review owns staging. The publication operation may be retried by hash until its result is journalled here:
                // a retry, or a candidate whose bytes the library already has, comes back as a duplicate with the track that
                // holds them. Without a track the candidate is not in the library, and the review stays.
                var result = await _publisher.PublishAsync(new(PublishKind.Share, path), token).ConfigureAwait(false);
                if (!result.IsSuccess || result.TrackId is not { } added || !await IsActiveTrackAsync(added, token).ConfigureAwait(false))
                    throw new IOException("An import review candidate could not be published.");
                await _writer.ExecuteAsync(c => c.Execute("UPDATE file_swap SET imported=1,added_track_id=@track WHERE id=@id",
                    ("@track", added), ("@id", member.Id)), token).ConfigureAwait(false);
            }
        }

        await _writer.ExecuteAsync(c => SetGroup(c, root.Id, expired ? "expired" : root.AsNew ? "done" : "cancelled",
            expired ? "review_expired" : revoked ? Revoked : null), token).ConfigureAwait(false);
        ReviewsChanged?.Invoke();
    }

    private Task<bool> IsActiveTrackAsync(long track, CancellationToken token) => _writer.Database.ReadAsync(c => c.Scalar<long>("""
        SELECT EXISTS(SELECT 1 FROM track t JOIN track_file tf ON tf.track_id=t.id AND tf.is_primary=1 WHERE t.id=@track AND t.state='active')
        """, ("@track", track)) != 0, token);

    private FileSwapResult? Prepare(SqliteConnection c, Swap root)
    {
        EnsureAccess();
        if (root.State != "pending") return Result(root);
        var rows = Members(c, root);
        var failure = Validate(c, root, rows, inspected: null);
        if (failure is not null) return Cancel(c, root, failure);

        foreach (var row in rows.Where(row => row.Target is null))
        {
            var old = Primary(c, row.TrackId!.Value)!;
            var target = row.UndoOf is { } undo
                ? ReserveUndoPath(c, row, Read(c, "id=@id", ("@id", undo)).Single())
                : AvailablePath(c, old.Path, AudioExtension(row.Staging!));
            if (target is null) return Cancel(c, root, new(root.Id, "cancelled", Removed, row.Position));
            c.Execute("UPDATE file_swap SET previous_path=@old,trash_path=@trash,target_path=@target WHERE id=@id",
                ("@old", old.Path), ("@trash", TrashPath(old.Id, old.Path)), ("@target", target), ("@id", row.Id));
        }
        return null;
    }

    private string? ReserveUndoPath(SqliteConnection c, Swap row, Swap original)
    {
        var file = FileOf(c, row.NewFile!.Value);
        if (file is null || original.PreviousPath is not { } path || !IsLibrary(path)) return null;
        // A previous copy still in the library (shared, held by the player, or moved there by the owner and kept under its
        // file ID by the scanner) is linked back where it is now; its bytes are verified before the switch.
        if (file.Path == path || file.Path != original.TrashPath && IsLibrary(file.Path)) return file.Path;
        if (!Taken(c, path, row.Id, file.Id, row.ParentId) && (!_files.FileExists(path) || Valid(path, row.NewSha!))) return path;
        // The original of a file that only got other tags: that file stands at its path still, so it comes back beside it.
        return original.Displaced ? AvailablePath(c, path, Path.GetExtension(path)) : null;
    }

    private string AvailablePath(SqliteConnection c, string oldPath, string extension)
    {
        var folder = Path.GetDirectoryName(oldPath)!;
        var stem = Path.GetFileNameWithoutExtension(oldPath);
        // A name numbered by an earlier replacement is numbered again from its base, not suffixed twice.
        if (NumberedStem().Match(stem) is { Success: true } numbered
            && c.Scalar<long>("SELECT EXISTS(SELECT 1 FROM file_swap WHERE target_path=@path AND undo_of IS NULL)", ("@path", oldPath)) != 0)
            stem = numbered.Groups[1].Value;
        var path = Path.Combine(folder, stem + extension);
        for (var suffix = 2; Taken(c, path) || _files.FileExists(path) || _files.FileExists(PublishJob.PartPathOf(path)); suffix++)
            path = Path.Combine(folder, FormattableString.Invariant($"{stem} ({suffix}){extension}"));
        return path;
    }

    [GeneratedRegex(@"^(.+) \((\d+)\)$")]
    private static partial Regex NumberedStem();

    internal static bool ReservesPath(SqliteConnection c, string path) => c.Scalar<long>("""
        SELECT EXISTS(SELECT 1 FROM file_swap WHERE
            (target_path=@path AND state IN ('pending','cancelled'))
            OR (previous_path=@path AND previous_removed=0 AND displaced=0 AND state IN ('switched','retired','done')))
        """, ("@path", path)) != 0;

    private static bool Taken(SqliteConnection c, string path, long exceptSwap = 0, long exceptFile = 0, long? parent = null) =>
        c.Scalar<long>("""
        SELECT EXISTS(SELECT 1 FROM file WHERE path=@path AND id<>@file)
            OR EXISTS(SELECT 1 FROM publish_job WHERE target_path=@path AND state IN ('copying','copied','renamed'))
            OR EXISTS(SELECT 1 FROM file_swap WHERE target_path=@path AND id<>@swap AND state IN ('pending','cancelled')
                AND NOT (@parent IS NOT NULL AND parent_id IS @parent AND new_file_id IS @file))
        """, ("@path", path), ("@swap", exceptSwap), ("@file", exceptFile), ("@parent", parent)) != 0
        || exceptSwap == 0 && ReservesPath(c, path);

    private async Task<Dictionary<long, Inspection>> InspectAsync(long id, CancellationToken token)
    {
        var members = await _writer.Database.ReadAsync(c => Members(c, Root(c, id))
            .Select(row => (Row: row, Current: Primary(c, row.TrackId!.Value))).ToList(), token).ConfigureAwait(false);
        var result = new Dictionary<long, Inspection>();
        foreach (var (row, current) in members)
        {
            token.ThrowIfCancellationRequested();
            EnsureAccess();
            var currentStamp = current is null ? null : _files.GetStamp(current.Path);
            var intact = currentStamp is not null && Valid(current!.Path, row.Expected!.Sha256) && _files.GetStamp(current.Path) == currentStamp;
            var targetStamp = _files.GetStamp(row.Target!);
            var target = targetStamp is not null && Valid(row.Target!, row.NewSha!) && _files.GetStamp(row.Target!) == targetStamp;
            SniffResult? sniff = null;
            TagSnapshot? tags = null;
            if (target && row.NewFile is null)
            {
                sniff = _tags.Sniff(row.Target!);
                if (sniff.Status != SniffStatus.Supported) throw new IOException("The prepared audio could not be read.");
                tags = _tags.Read(row.Target!, sniff);
            }
            result[row.Id] = new(current?.Path, intact ? currentStamp : null, target ? targetStamp : null, sniff, tags);
        }
        return result;
    }

    private bool Switch(SqliteConnection c, Swap root, IReadOnlyDictionary<long, Inspection> inspected,
        IReadOnlyDictionary<long, StagedMeasurements> measured, Func<SqliteConnection, IReadOnlyList<long>, string?>? guard, CancellationToken token)
    {
        EnsureAccess();
        // A cancellation committed since the copies were installed (the download was cancelled) wins over the switch.
        if (root.State != "pending") return false;
        var members = Members(c, root);
        var failure = Validate(c, root, members, inspected);
        if (failure is not null)
        {
            Cancel(c, root, failure);
            return false;
        }

        // The work without a press is asked in the very transaction that takes the files: it may have stopped since the copies were installed.
        if (guard is not null && Hold(c, root, guard) is not null)
            return false;

        // Asked again where the files are taken: every member needs its own current proof.
        if (NeedsProof(root) && !members.All(IsProven))
            return false;

        foreach (var member in members)
        {
            if (inspected.GetValueOrDefault(member.Id) is not { TargetStamp: { } stamp } || _files.GetStamp(member.Target!) != stamp)
            {
                EnsureAccess();
                Cancel(c, root, new(root.Id, "cancelled", member.UndoOf is null ? PublishCodes.Lost : Removed, member.Position));
                return false;
            }
        }
        EnsureAccess();

        foreach (var member in members)
        {
            var facts = inspected[member.Id];
            var stamp = facts.TargetStamp!.Value;
            var newFile = member.NewFile ?? IndexCandidate(c, member, facts, stamp);
            if (member.UndoOf is not null)
                // A file whose tags the library does not know is read by the next scan.
                c.Execute("UPDATE file SET path=@path,size=@size,mtime=CASE WHEN tag_digest IS NULL THEN 0 ELSE @mtime END,publish_state='published',missing_since=NULL WHERE id=@id",
                    ("@path", member.Target), ("@size", stamp.Size), ("@mtime", stamp.MtimeMs), ("@id", newFile));

            c.Execute("""
                UPDATE track_file SET is_primary=0 WHERE track_id=@track AND is_primary=1;
                INSERT INTO track_file (track_id,file_id,is_primary) VALUES (@track,@file,1)
                    ON CONFLICT (track_id,file_id) DO UPDATE SET is_primary=1;
                UPDATE file_swap SET new_file_id=@file WHERE id=@swap;
                UPDATE file_swap SET previous_removed=1 WHERE id=@undo;
                """, ("@track", member.TrackId), ("@file", newFile), ("@swap", member.Id), ("@undo", member.UndoOf));
            SyncChanges.Carry(c, SyncChanges.Tags, member.Expected!.FileId, newFile);
            if (measured.GetValueOrDefault(member.Id) is { Audio: { } audio } measurement)
            {
                AnalysisStore.Save(c, newFile, 0, audio, AnalysisState.Done, Now());
                if (measurement.Band is { } band) AnalysisStore.SaveBand(c, newFile, band);
            }
            _crash.Reach("file-swap-switch-member");
        }

        token.ThrowIfCancellationRequested();
        EnsureAccess();
        SetGroup(c, root.Id, "switched");
        return true;
    }

    private long IndexCandidate(SqliteConnection c, Swap row, Inspection facts, FileStamp stamp)
    {
        var path = row.Target!;
        var sniff = facts.Sniff ?? throw new IOException("The prepared audio was not read.");
        var tags = facts.Tags!;
        var oldId = row.Expected!.FileId;
        var id = c.Insert("""
            INSERT INTO file(path,size,mtime,sha256,container,codec,bitrate,sample_rate,bit_depth,channels,duration_ms,
                rg_track_gain,rg_track_peak,rg_album_gain,rg_album_peak,artwork_id,folder_artwork_id,tag_digest,tags_read_at)
            SELECT @path,@size,@mtime,@sha,@container,@codec,@bitrate,@rate,@depth,@channels,@duration,
                @tg,@tp,@ag,@ap,artwork_id,folder_artwork_id,@digest,@now FROM file WHERE id=@old
            """, ("@path", path), ("@size", stamp.Size), ("@mtime", stamp.MtimeMs), ("@sha", row.NewSha),
            ("@container", sniff.ContainerName), ("@codec", sniff.Codec), ("@bitrate", tags.Bitrate), ("@rate", tags.SampleRate),
            ("@depth", tags.BitDepth), ("@channels", tags.Channels), ("@duration", tags.DurationMs),
            ("@tg", tags.RgTrackGain), ("@tp", tags.RgTrackPeak), ("@ag", tags.RgAlbumGain), ("@ap", tags.RgAlbumPeak),
            ("@digest", tags.Digest()), ("@now", Now()), ("@old", oldId));

        if (row.Kind == "repair")
        {
            c.Execute("""
                INSERT INTO provenance(file_id,source,source_id,url,fetched_at,license,verification_json,original_format,
                    original_bitrate,original_codec,officiality,engine_version)
                SELECT @id,source,source_id,url,@now,license,verification_json,original_format,original_bitrate,original_codec,
                    officiality,engine_version FROM provenance WHERE file_id=@old AND source='download';
                UPDATE file_analysis SET target_mbid=(SELECT target_mbid FROM file_analysis WHERE file_id=@old),
                    priority=1,lookup_requested=1 WHERE file_id=@id;
                """, ("@id", id), ("@old", oldId), ("@now", Now()));
        }
        else
        {
            // The origin of a downloaded copy is its download (a track of an album names its own): «О треке» shows the source and the
            // link of the new file. The previous file keeps its own origin for «Отменить».
            var origin = row.Kind == "import" ? default : c.Query("""
                SELECT d.source, d.source_id, d.url, d.id FROM file_swap s JOIN download_job d ON d.id=coalesce(s.source_job_id,s.download_job_id)
                WHERE s.id=@swap
                """, r => (Source: r.GetStringOrNull(0), Id: r.GetStringOrNull(1), Url: r.GetStringOrNull(2), Job: r.GetInt64(3)), ("@swap", row.Id)).FirstOrDefault();
            c.Execute("INSERT INTO provenance(file_id,source,source_id,url,fetched_at) VALUES (@id,@source,@sid,@url,@now)",
                ("@id", id), ("@source", row.Kind == "import" ? "share" : "download"),
                ("@sid", origin.Source is { } source && origin.Id is { Length: > 0 } sourceId ? source + ":" + sourceId : null),
                ("@url", origin.Url), ("@now", Now()));
            // The owner can accept a saved replacement review after startup reconciliation.
            if (origin.Source == Sources.SourceIds.Telegram)
                Migrations.TelegramLeftovers.CopyOrigin(c, origin.Job, id);
        }
        if (row.Kind != "repair")
            c.Execute("UPDATE file_analysis SET local_replacement=1,lookup_requested=0 WHERE file_id=@id", ("@id", id));
        var previousOffset = c.Scalar<long?>("SELECT offset_ms FROM lyrics_offset WHERE file_id=@id", ("@id", oldId)) ?? 0;
        c.Execute("INSERT INTO lyrics_offset(file_id,offset_ms) VALUES(@id,@offset)",
            ("@id", id), ("@offset", checked(previousOffset + (row.AlignmentMs ?? 0))));

        // Keep the text attached to its recording even after the superseded source file is deleted.
        c.Execute("""
            UPDATE lyrics SET file_id=NULL WHERE file_id=@old AND recording_id=(SELECT recording_id FROM track WHERE id=@track);
            INSERT OR REPLACE INTO lyrics_probe(file_id,mtime) VALUES (@new,@mtime);
            """, ("@old", oldId), ("@track", row.TrackId), ("@new", id), ("@mtime", stamp.MtimeMs));
        return id;
    }

    // Without inspection only the database versions are compared; with it, the bytes hashed before the transaction must still
    // carry the same stamp.
    private FileSwapResult? Validate(SqliteConnection c, Swap root, IReadOnlyList<Swap> rows, IReadOnlyDictionary<long, Inspection>? inspected)
    {
        if (!HasGrant(c, root)) return new(root.Id, "cancelled", Revoked);
        foreach (var row in rows)
        {
            var current = Primary(c, row.TrackId!.Value);
            if (current is null || current.Id != row.Expected!.FileId || current.Sha != row.Expected.Sha256
                || row.ExpectedMtime is { } mtime && mtime != current.Stamp.MtimeMs
                || !IsLibrary(current.Path) || row.PreviousPath is { } oldPath && current.Path != oldPath
                || inspected is not null && (inspected.GetValueOrDefault(row.Id) is not { CurrentStamp: { } intact } facts
                    || facts.CurrentPath != current.Path || _files.GetStamp(current.Path) != intact))
                return new(root.Id, "cancelled", Changed, row.Position);
        }
        return null;
    }

    // What the check of the work says of a pending replacement nobody pressed for: null when it may switch now, Deferred when it waits as it is,
    // or the reason it was cancelled (its permission is gone, or the previous copies cannot take the files).
    private string? Hold(SqliteConnection c, Swap root, Func<SqliteConnection, IReadOnlyList<long>, string?> guard)
    {
        if (root.State != "pending") return null;
        if (!HasGrant(c, root))
        {
            Cancel(c, root, new(root.Id, "cancelled", Revoked));
            return Revoked;
        }
        var refusal = guard(c, [.. Members(c, root).Select(row => row.TrackId!.Value)]);
        if (refusal is null or Deferred) return refusal;
        Cancel(c, root, new(root.Id, "cancelled", refusal));
        return refusal;
    }

    private static bool HasGrant(SqliteConnection c, Swap root) => root.Operation is null ||
        c.Scalar<long>("SELECT count(*) FROM operation_grant WHERE operation=@op AND grant_epoch=@epoch AND enabled=1",
            ("@op", root.Operation), ("@epoch", root.Epoch)) == 1;

    private FileSwapResult Cancel(SqliteConnection c, Swap root, FileSwapResult failure)
    {
        EnsureAccess();
        SetGroup(c, root.Id, "cancelled", failure.Reason, failure.TrackPosition);
        return failure;
    }

    private string ExistingCopy(SqliteConnection c, Swap row)
    {
        var path = FileOf(c, row.NewFile!.Value)?.Path;
        if (path is not null && _files.FileExists(path)) return path;
        return Read(c, "id=@id", ("@id", row.UndoOf)).Single().TrashPath!;
    }

    private string AudioExtension(string path)
    {
        var sniff = _tags.Sniff(path);
        if (sniff.Status != SniffStatus.Supported) throw new IOException("The staged audio could not be read.");
        return sniff.Container switch
        {
            ContainerKind.Mp4 => ".m4a",
            ContainerKind.Ogg when sniff.Codec == "opus" => ".opus",
            _ => "." + sniff.ContainerName,
        };
    }

    private bool Valid(string path, string sha) => _files.FileExists(path) && _files.ComputeSha256(path) == sha;

    private bool InstallCopy(string source, string target, string sha)
    {
        if (_files.FileExists(target)) return Valid(target, sha);
        var part = PublishJob.PartPathOf(target);
        if (!Valid(part, sha))
        {
            if (!Valid(source, sha)) return false;
            _files.Delete(part);
            _files.CreateDirectory(Path.GetDirectoryName(target)!);
            _crash.Reach("file-swap-before-copy");
            _files.Copy(source, part, null, CancellationToken.None);
            _crash.Reach("file-swap-copied");
            if (!Valid(part, sha)) throw new IOException("The prepared copy did not match its saved digest.");
        }
        EnsureAccess();
        _files.Move(part, target);
        _crash.Reach("file-swap-renamed");
        return Valid(target, sha);
    }

    private void EnsureAccess()
    {
        if (!HasAccess) throw new UnauthorizedAccessException("The collection is unavailable.");
    }

    private sealed record Inspection(string? CurrentPath, FileStamp? CurrentStamp, FileStamp? TargetStamp, SniffResult? Sniff, TagSnapshot? Tags);
}
