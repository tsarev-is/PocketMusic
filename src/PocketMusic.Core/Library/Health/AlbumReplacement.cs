using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// The state of the replacement of an album.
/// </summary>
public enum AlbumReplacementState
{
    /// <summary>
    /// Its tracks download into staging.
    /// </summary>
    Downloading,

    /// <summary>
    /// The journal compares the copies.
    /// </summary>
    Submitted,

    /// <summary>
    /// «Альбом заменён»: every track the check was sure of has its new file.
    /// </summary>
    Replaced,

    /// <summary>
    /// The album waits in «Нужна проверка», with the track that needs a look.
    /// </summary>
    Waiting,

    /// <summary>
    /// No track of the copy was good: each is another recording, is worse than it was said or did not download.
    /// </summary>
    Rejected,

    /// <summary>
    /// The tracks changed before the replacement: nothing is replaced, the files are deleted.
    /// </summary>
    Cancelled,
}

/// <summary>
/// One track of an album candidate.
/// </summary>
/// <param name="TrackId">
/// The track of the library.
/// </param>
/// <param name="Request">
/// The download of its copy.
/// </param>
/// <param name="Candidate">
/// The copy as the source shows it.
/// </param>
public sealed record AlbumTrackCopy(long TrackId, DownloadRequest Request, CopyCandidate Candidate);

/// <summary>
/// What the replacement of an album came to.
/// </summary>
/// <param name="Id">
/// The album replacement.
/// </param>
/// <param name="State">
/// Its state.
/// </param>
/// <param name="Position">
/// The track that decided a refusal, a cancellation or the review, counting from 1.
/// </param>
/// <param name="SwapId">
/// The group in the journal, once submitted.
/// </param>
public sealed record AlbumReplacementStatus(long Id, AlbumReplacementState State, int? Position, long? SwapId);

/// <summary>
/// «Найти копию лучше» for an album: the tracks of a full copy of the same edition download
/// into staging one by one; only when every track is there the album goes to the replacement journal as one group, so that the copy check
/// of each track decides for all of them: every track «та же версия» replaces the album with one undo, one «нужна проверка» keeps the
/// album with its files in «Нужна проверка», one «другая запись» refuses the candidate and deletes its files, and a track whose primary file
/// changed meanwhile cancels the whole replacement.
/// </summary>
public sealed class AlbumReplacement(LibraryDbWriter writer, FileSwapService swaps, DownloadJobStore jobs, IAppDirectories directories,
    ReplacementRejections rejections, TimeProvider time, ILogger<AlbumReplacement> logger)
{
    private static readonly TimeSpan LookDelay = TimeSpan.FromMilliseconds(500);

    private readonly SemaphoreSlim _gate = new(1, 1);

    // An album still downloading with fewer queued tracks than it has, made before this start, was cut off while it was queued.
    private readonly long _startedAt = time.GetUtcNow().ToUnixTimeMilliseconds();
    private int _listening;
    private int _looking;

    /// <summary>
    /// Raised when an album was replaced: the group in the journal («Отменить» takes it) and how many tracks have a new file.
    /// </summary>
    public event Action<long, int>? Replaced;

    /// <summary>
    /// Raised when no track of a copy could be downloaded: the album keeps its files.
    /// </summary>
    public event Action? Lost;

    /// <summary>
    /// Whether an album candidate is offered for replacing an album: it holds the same edition with every track of the album.
    /// </summary>
    /// <param name="albumTracks">
    /// The tracks of the album in the library.
    /// </param>
    /// <param name="candidateTracks">
    /// The tracks of the candidate matched to the album's tracks.
    /// </param>
    /// <returns>
    /// <see langword="true"/> only for a full tracklist («12/12»).
    /// </returns>
    public static bool IsComplete(IReadOnlyCollection<long> albumTracks, IReadOnlyCollection<long> candidateTracks) =>
        albumTracks.Count > 0 && candidateTracks.Distinct().Count() == albumTracks.Count && albumTracks.All(candidateTracks.Contains);

    /// <summary>
    /// Queues the copies of every track of an album against the versions of their primary files now.
    /// </summary>
    /// <param name="releaseId">
    /// The album.
    /// </param>
    /// <param name="candidateKey">
    /// What tells the album candidate (its folder or playlist).
    /// </param>
    /// <param name="tracks">
    /// The copy of each track of the album, in the album's order.
    /// </param>
    /// <param name="enqueue">
    /// Queues a download; the action it is given runs in the transaction that creates the job, and is not run for a job that was
    /// already queued.
    /// </param>
    /// <param name="remember">
    /// Records the copy of a queued job as a track of the album, in the transaction that creates the job: no job of the album can run
    /// on its own before it is a member.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The album replacement, or <see langword="null"/> when a track changed, a copy of a track is already queued on its own, or the
    /// folder of the collection is not available.
    /// </returns>
    public async Task<long?> StartAsync(long releaseId, string candidateKey, IReadOnlyList<AlbumTrackCopy> tracks,
        Func<long, FileSwapVersion, DownloadRequest, Action<SqliteConnection, long>, Task<long?>> enqueue,
        Action<SqliteConnection, long, AlbumTrackCopy, long> remember, CancellationToken token = default)
    {
        // A track whose file cannot be read now keeps it; the others are replaced.
        var versions = new List<(AlbumTrackCopy Copy, FileSwapVersion Version)>();
        foreach (var track in tracks)
        {
            if (await swaps.GetVersionAsync(track.TrackId, token).ConfigureAwait(false) is { } version)
            {
                versions.Add((track, version));
            }
        }

        if (versions.Count == 0)
        {
            return null;
        }

        var id = await writer.ExecuteAsync(c => c.Insert(
            """
            INSERT INTO album_replacement (release_id, candidate_key, state, track_count, created_at)
            VALUES (@r, @k, 'downloading', @n, @now)
            """,
            ("@r", releaseId), ("@k", candidateKey), ("@n", versions.Count), ("@now", time.GetUtcNow().ToUnixTimeMilliseconds())), token)
            .ConfigureAwait(false);
        var queued = 0;
        foreach (var (copy, version) in versions)
        {
            var created = false;
            var job = await enqueue(copy.TrackId, version, copy.Request, (c, job) =>
            {
                remember(c, job, copy, id);
                created = true;
            }).ConfigureAwait(false);
            // A changed track, or a copy of it queued on its own before: that one goes its own way, the album goes on without the track.
            if (job is not null && created)
            {
                queued++;
            }
        }

        if (queued == 0)
        {
            await FinishAsync(id, AlbumReplacementState.Cancelled, AlreadyQueued, null, null, []).ConfigureAwait(false);
            return null;
        }

        if (queued < versions.Count)
        {
            await writer.ExecuteAsync(c => c.Execute("UPDATE album_replacement SET track_count = track_count - @n WHERE id = @id",
                ("@n", versions.Count - queued), ("@id", id)), token).ConfigureAwait(false);
            Settle(() => SubmitAsync(id, CancellationToken.None));
        }

        logger.LogInformation("Album {Release}: {Queued} of {Tracks} tracks are replaced by {Candidate}.", releaseId, queued, tracks.Count, candidateKey);
        return id;
    }

    /// <summary>
    /// The downloads of another copy of the album that a copy chosen now takes the place of: those of its tracks that are not here yet.
    /// </summary>
    /// <param name="releaseId">
    /// The album.
    /// </param>
    /// <param name="candidateKey">
    /// The copy chosen now.
    /// </param>
    /// <param name="tracks">
    /// The tracks it replaces.
    /// </param>
    /// <returns>
    /// The jobs to stop; the rest of the other copy goes on.
    /// </returns>
    internal Task<IReadOnlyList<long>> OvertakenAsync(long releaseId, string candidateKey, IReadOnlyCollection<long> tracks) =>
        writer.Database.ReadAsync<IReadOnlyList<long>>(c => [.. c.Query(
            """
            SELECT b.job_id, b.track_id FROM better_copy_job b JOIN album_replacement a ON a.id = b.album_id
            WHERE a.release_id = @r AND a.state = 'downloading' AND a.candidate_key <> @k AND b.staged_path IS NULL ORDER BY b.job_id
            """,
            r => (Job: r.GetInt64(0), Track: r.GetInt64(1)), ("@r", releaseId), ("@k", candidateKey))
            .Where(row => tracks.Contains(row.Track)).Select(row => row.Job)]);

    /// <summary>
    /// Whether a copy of an album is on its way.
    /// </summary>
    /// <param name="releaseId">
    /// The album.
    /// </param>
    /// <returns>
    /// <see langword="true"/> while it downloads or is compared.
    /// </returns>
    internal Task<bool> IsOnItsWayAsync(long releaseId) => writer.Database.ReadAsync(c => c.Scalar<long>(
        "SELECT EXISTS(SELECT 1 FROM album_replacement WHERE release_id = @r AND state IN ('downloading', 'submitted'))", ("@r", releaseId)) != 0);

    /// <summary>
    /// The reason of an album that did not start because a copy of one of its tracks was already queued on its own.
    /// </summary>
    public const string AlreadyQueued = "already_queued";

    /// <summary>
    /// The reason of an album whose queueing was cut off by the end of the process.
    /// </summary>
    public const string Interrupted = "interrupted";

    /// <summary>
    /// Takes over the staged file of a track of an album: it waits in the album's staging folder for the other tracks.
    /// </summary>
    /// <param name="albumId">
    /// The album replacement.
    /// </param>
    /// <param name="job">
    /// The download of the track.
    /// </param>
    /// <param name="staged">
    /// Its file.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the file is held; <see langword="false"/> when the album is no longer downloading (the copy then goes
    /// its own way).
    /// </returns>
    public async Task<bool> HoldAsync(long albumId, DownloadJob job, string staged, CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (await StateAsync(albumId).ConfigureAwait(false) != AlbumReplacementState.Downloading)
            {
                return false;
            }

            var folder = FolderOf(albumId);
            Directory.CreateDirectory(folder);
            var target = Path.Combine(folder, job.Replacement!.TrackId.ToString(System.Globalization.CultureInfo.InvariantCulture) + Path.GetExtension(staged));
            if (!string.Equals(staged, target, StringComparison.Ordinal))
            {
                File.Move(staged, target, overwrite: true);
            }

            await writer.ExecuteAsync(c => c.Execute("UPDATE better_copy_job SET staged_path = @p WHERE job_id = @j", ("@p", target), ("@j", job.Id)), token)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        Settle(() => SubmitAsync(albumId, CancellationToken.None));
        return true;
    }

    /// <summary>
    /// «Качество не подтвердилось» for a track of the album: it keeps its file, and the album goes on without it.
    /// </summary>
    /// <param name="albumId">
    /// The album replacement.
    /// </param>
    /// <param name="job">
    /// The download whose quality was not confirmed; its own outcome is the download's.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// A task that completes when the album is refused.
    /// </returns>
    public async Task RefuseAsync(long albumId, long job, CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (await StateAsync(albumId).ConfigureAwait(false) != AlbumReplacementState.Downloading)
            {
                return;
            }

            // The track keeps its file, the rest of the album goes on.
            if (await DetachAsync(albumId, [job]).ConfigureAwait(false) == 0)
            {
                await FinishAsync(albumId, AlbumReplacementState.Rejected, DownloadFileReplacement.QualityNotConfirmed, null, null, []).ConfigureAwait(false);
                return;
            }
        }
        finally
        {
            _gate.Release();
        }

        Settle(() => SubmitAsync(albumId, CancellationToken.None));
    }

    /// <summary>
    /// Goes on with the albums of an earlier start: submits those whose tracks are all staged, and follows the ones in «Нужна проверка».
    /// </summary>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// A task that completes when they are looked at.
    /// </returns>
    public async Task ReconcileAsync(CancellationToken token = default)
    {
        Listen();
        var open = await writer.Database.ReadAsync(c => c.Query(
            "SELECT id FROM album_replacement WHERE state IN ('downloading', 'submitted', 'waiting') ORDER BY id", r => r.GetInt64(0)), token)
            .ConfigureAwait(false);
        foreach (var id in open)
        {
            await SubmitAsync(id, token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads the state of an album replacement.
    /// </summary>
    /// <param name="albumId">
    /// The album replacement.
    /// </param>
    /// <returns>
    /// Its status.
    /// </returns>
    public Task<AlbumReplacementStatus?> StatusAsync(long albumId) => writer.Database.ReadAsync(c => c.Query(
        "SELECT state, position, swap_id FROM album_replacement WHERE id = @id",
        r => new AlbumReplacementStatus(albumId, Parse(r.GetString(0)), r.GetInt32OrNull(1), r.GetInt64OrNull(2)),
        ("@id", albumId)).FirstOrDefault());

    /// <summary>
    /// Submits the album to the journal once all its tracks are staged, or follows its group once submitted.
    /// </summary>
    /// <param name="albumId">
    /// The album replacement.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// A task that completes when the album is looked at.
    /// </returns>
    public async Task SubmitAsync(long albumId, CancellationToken token = default)
    {
        Listen();
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var state = await StateAsync(albumId).ConfigureAwait(false);
            var members = await MembersAsync(albumId).ConfigureAwait(false);
            if (state is AlbumReplacementState.Submitted or AlbumReplacementState.Waiting)
            {
                await FollowAsync(albumId, members).ConfigureAwait(false);
                return;
            }

            if (state != AlbumReplacementState.Downloading)
            {
                return;
            }

            var (count, createdAt) = await writer.Database.ReadAsync(c => c.Query(
                "SELECT track_count, created_at FROM album_replacement WHERE id = @id", r => (r.GetInt32(0), r.GetInt64(1)), ("@id", albumId)).Single(),
                token).ConfigureAwait(false);
            if (members.Count < count)
            {
                // Not every track is queued yet; an album left so by an earlier process never gets the rest.
                if (createdAt < _startedAt)
                {
                    await FinishAsync(albumId, AlbumReplacementState.Cancelled, Interrupted, members.Count + 1, null, members.Select(m => m.Job).ToList())
                        .ConfigureAwait(false);
                }

                return;
            }

            var downloads = new List<DownloadJob>();
            foreach (var member in members)
            {
                if (await jobs.GetAsync(member.Job).ConfigureAwait(false) is { } job)
                {
                    downloads.Add(job);
                }
            }

            // A track that could not be downloaded (or was stopped) keeps its file: the album goes on with the others.
            // Nobody chooses another copy for one track of it.
            foreach (var asking in downloads.Where(IsAsking))
            {
                await jobs.CancelReplacementAsync(asking.Id, DownloadReason.PeerUnavailable, check: false).ConfigureAwait(false);
            }

            var alive = downloads.Where(job => job.State is not (DownloadState.Failed or DownloadState.Cancelled) && !IsAsking(job))
                .Select(job => job.Id).ToHashSet();
            if (alive.Count < members.Count)
            {
                await DetachAsync(albumId, members.Where(member => !alive.Contains(member.Job)).Select(member => member.Job).ToList()).ConfigureAwait(false);
                members = members.Where(member => alive.Contains(member.Job)).ToList();
                if (members.Count == 0)
                {
                    var changed = downloads.Any(job => job.Reason is DownloadReason.TargetChanged or DownloadReason.TargetRemoved);
                    await FinishAsync(albumId, changed ? AlbumReplacementState.Cancelled : AlbumReplacementState.Rejected,
                        changed ? FileSwapService.Changed : PublishCodes.Lost, null, null, []).ConfigureAwait(false);
                    // An album stopped by the owner needs no message.
                    if (!changed && downloads.Any(job => job.State != DownloadState.Cancelled || job.Reason == DownloadReason.PeerUnavailable))
                    {
                        Lost?.Invoke();
                    }

                    return;
                }
            }

            if (members.Any(member => member.Staged is null || !File.Exists(member.Staged)))
            {
                return;
            }

            await writer.ExecuteAsync(c => c.Execute("UPDATE album_replacement SET state = 'submitted' WHERE id = @id", ("@id", albumId)), token)
                .ConfigureAwait(false);
            // Each file goes to the check with what its source showed.
            var described = await writer.Database.ReadAsync(c => members.Select(member => BetterCopySearch.WithSource(c, member.Job,
                new FileSwapCandidate(member.TrackId, member.Expected, member.Staged!))).ToList(), token).ConfigureAwait(false);
            var request = new FileSwapRequest(FileSwapKind.Manual, described) { Chosen = true, LeavesOut = true };
            var result = await swaps.ReplaceAsync(request, token).ConfigureAwait(false);
            if (result.Id > 0)
            {
                await writer.ExecuteAsync(c => c.Execute("UPDATE album_replacement SET swap_id = @s WHERE id = @id", ("@s", result.Id), ("@id", albumId)),
                    token).ConfigureAwait(false);
            }

            await ApplyAsync(albumId, members, result).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Album replacement {Album} will be looked at again.", albumId);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Listen()
    {
        if (Interlocked.Exchange(ref _listening, 1) == 0)
        {
            swaps.ReviewsChanged += () => Settle(() => ReconcileWaitingAsync());
            jobs.Changed += () =>
            {
                // The changes come in a row: one look a moment later serves them all.
                if (Interlocked.Exchange(ref _looking, 1) == 0)
                {
                    Settle(GoOnWithoutLostAsync);
                }
            };
        }
    }

    // A track that will not come must not hold the others: the last one to end is not always one that was downloaded.
    private async Task GoOnWithoutLostAsync()
    {
        await Task.Delay(LookDelay).ConfigureAwait(false);
        Interlocked.Exchange(ref _looking, 0);
        foreach (var id in await jobs.AlbumsWithLostTracksAsync().ConfigureAwait(false))
        {
            await SubmitAsync(id).ConfigureAwait(false);
        }
    }

    private static bool IsAsking(DownloadJob job) => job is { State: DownloadState.WaitingForUser, Reason: DownloadReason.ChoiceRequired };

    private async Task ReconcileWaitingAsync()
    {
        var waiting = await writer.Database.ReadAsync(c => c.Query(
            "SELECT id FROM album_replacement WHERE state = 'waiting' ORDER BY id", r => r.GetInt64(0))).ConfigureAwait(false);
        foreach (var id in waiting)
        {
            await SubmitAsync(id).ConfigureAwait(false);
        }
    }

    // A submitted album whose group the journal decided later (the owner in «Нужна проверка», or a restart).
    private async Task FollowAsync(long albumId, IReadOnlyList<Member> members)
    {
        var swap = await writer.Database.ReadAsync(c => c.Scalar<long?>("SELECT swap_id FROM album_replacement WHERE id = @id", ("@id", albumId)))
            .ConfigureAwait(false);
        if (swap is not { } id)
        {
            // The group was not recorded before the process ended: the journal knows it by the staged files.
            id = await writer.Database.ReadAsync(c => c.Scalar<long?>(
                "SELECT coalesce(parent_id, id) FROM file_swap WHERE staging_path = @p ORDER BY id DESC LIMIT 1",
                ("@p", members.FirstOrDefault()?.Staged))).ConfigureAwait(false) ?? 0;
            if (id == 0)
            {
                await writer.ExecuteAsync(c => c.Execute("UPDATE album_replacement SET state = 'downloading' WHERE id = @id", ("@id", albumId)))
                    .ConfigureAwait(false);
                return;
            }

            await writer.ExecuteAsync(c => c.Execute("UPDATE album_replacement SET swap_id = @s WHERE id = @id", ("@s", id), ("@id", albumId)))
                .ConfigureAwait(false);
        }

        if (await swaps.GetStatusAsync(id).ConfigureAwait(false) is { } status)
        {
            if (status.State is "review" or "pending" && await StateAsync(albumId).ConfigureAwait(false) == AlbumReplacementState.Submitted)
            {
                status = await swaps.ResumeRepairAsync(id, CancellationToken.None).ConfigureAwait(false);
            }

            await ApplyAsync(albumId, members, status).ConfigureAwait(false);
        }
    }

    private async Task ApplyAsync(long albumId, IReadOnlyList<Member> members, FileSwapResult result)
    {
        if (result.Left.Count > 0)
        {
            await LeaveAsync(albumId, members, result.Left).ConfigureAwait(false);
            var gone = result.Left.Select(track => track.TrackId).ToHashSet();
            members = members.Where(member => !gone.Contains(member.TrackId)).ToList();
            if (members.Count == 0)
            {
                await FinishAsync(albumId, result.Reason == FileSwapService.Changed ? AlbumReplacementState.Cancelled : AlbumReplacementState.Rejected,
                    result.Reason, null, null, []).ConfigureAwait(false);
                return;
            }
        }

        var ids = members.Select(member => member.Job).ToList();
        if (result.Switched)
        {
            // After a restart nobody tells which tracks the group went on without: those it does not hold kept their files.
            var taken = await writer.Database.ReadAsync(c => c.Query(
                "SELECT track_id FROM file_swap WHERE (id = @id OR parent_id = @id) AND track_id IS NOT NULL",
                r => r.GetInt64(0), ("@id", result.Id)).ToHashSet()).ConfigureAwait(false);
            var rest = members.Where(member => !taken.Contains(member.TrackId)).Select(member => member.Job).ToList();
            if (rest.Count > 0)
            {
                await jobs.SettleAlbumTracksAsync(rest, DownloadReason.TargetRevoked).ConfigureAwait(false);
                ids = ids.Except(rest).ToList();
            }

            // The owner who replaced the album in «Нужна проверка» saw its snackbar there.
            var decided = await StateAsync(albumId).ConfigureAwait(false) == AlbumReplacementState.Waiting;
            await FinishAsync(albumId, AlbumReplacementState.Replaced, null, null, result.Id, ids, DownloadReason.ReviewReplaced, deleteFiles: false)
                .ConfigureAwait(false);
            if (!decided)
            {
                Replaced?.Invoke(result.Id, ids.Count);
            }

            return;
        }

        switch (result)
        {
            case { State: "review" }:
                var checks = await swaps.GetDecisionsAsync(result.Id).ConfigureAwait(false);
                var doubtful = checks.FirstOrDefault(check => check.Decision == CopyDecision.NeedsReview)?.Position;
                await writer.ExecuteAsync(c => c.Execute("UPDATE album_replacement SET state = 'waiting', position = @p WHERE id = @id",
                    ("@p", doubtful), ("@id", albumId))).ConfigureAwait(false);
                await jobs.SettleAlbumTracksAsync(ids, DownloadReason.AwaitingReview).ConfigureAwait(false);
                return;
            case { State: "cancelled", Reason: FileSwapService.DifferentRecording }:
                // The album candidate is refused for every track: the journal keeps no file of a rejection.
                foreach (var member in members)
                {
                    await rejections.RecordAsync(member.Candidate, member.TrackId, member.Expected, RejectionReason.DifferentRecording,
                        CopyVerdict.VerifierVersion).ConfigureAwait(false);
                }

                await FinishAsync(albumId, AlbumReplacementState.Rejected, result.Reason, result.TrackPosition, result.Id, ids,
                    DownloadReason.DifferentRecording).ConfigureAwait(false);
                return;
            case { State: "cancelled", Reason: FileSwapService.Kept }:
                foreach (var member in members)
                {
                    await rejections.RecordAsync(member.Candidate, member.TrackId, member.Expected, RejectionReason.Owner).ConfigureAwait(false);
                }

                await FinishAsync(albumId, AlbumReplacementState.Rejected, result.Reason, null, result.Id, ids, DownloadReason.ReviewKept, deleteFiles: false)
                    .ConfigureAwait(false);
                return;
            case { State: "cancelled" or "expired" }:
                await FinishAsync(albumId, AlbumReplacementState.Cancelled, result.Reason, result.TrackPosition, result.Id, ids,
                    result.Reason == FileSwapService.Changed ? DownloadReason.TargetChanged : DownloadReason.ReviewKept).ConfigureAwait(false);
                return;
            default:
                // Access, space or an I/O error: the journal (or the next start) goes on.
                logger.LogInformation("Album replacement {Album} waits: {Reason}.", albumId, result.Reason);
                return;
        }
    }

    // The tracks the group went on without. A refused copy is remembered; the copies that need a look of the owner become a replacement of
    // their own, which waits in «Нужна проверка» and does not hold the others.
    private async Task LeaveAsync(long albumId, IReadOnlyList<Member> members, IReadOnlyList<FileSwapLeft> left)
    {
        foreach (var (track, reason) in left.Where(item => item.Reason is not null))
        {
            if (members.FirstOrDefault(member => member.TrackId == track) is not { } member)
            {
                continue;
            }

            if (reason == FileSwapService.DifferentRecording)
            {
                await rejections.RecordAsync(member.Candidate, member.TrackId, member.Expected, RejectionReason.DifferentRecording,
                    CopyVerdict.VerifierVersion).ConfigureAwait(false);
            }

            await DetachAsync(albumId, [member.Job]).ConfigureAwait(false);
            await jobs.SettleAlbumTracksAsync([member.Job], reason switch
            {
                FileSwapService.DifferentRecording => DownloadReason.DifferentRecording,
                FileSwapService.Changed => DownloadReason.TargetChanged,
                _ => DownloadReason.TargetRevoked,
            }).ConfigureAwait(false);
            if (member.Staged is { } staged)
            {
                File.Delete(staged);
            }
        }

        var doubtful = members.Where(member => left.Any(item => item.Reason is null && item.TrackId == member.TrackId)).ToList();
        if (doubtful.Count == 0)
        {
            return;
        }

        var next = await writer.ExecuteAsync(c =>
        {
            var id = c.Insert(
                """
                INSERT INTO album_replacement (release_id, candidate_key, state, track_count, created_at)
                SELECT release_id, candidate_key, 'downloading', @n, @now FROM album_replacement WHERE id = @id
                """,
                ("@id", albumId), ("@n", doubtful.Count), ("@now", time.GetUtcNow().ToUnixTimeMilliseconds()));
            c.Execute("UPDATE album_replacement SET track_count = track_count - @n WHERE id = @id", ("@n", doubtful.Count), ("@id", albumId));
            foreach (var member in doubtful)
            {
                c.Execute("UPDATE better_copy_job SET album_id = @a WHERE job_id = @j", ("@a", id), ("@j", member.Job));
            }

            return id;
        }).ConfigureAwait(false);
        // The folder of the first replacement goes with it.
        Directory.CreateDirectory(FolderOf(next));
        foreach (var member in doubtful)
        {
            var target = Path.Combine(FolderOf(next), Path.GetFileName(member.Staged!));
            File.Move(member.Staged!, target, overwrite: true);
            await writer.ExecuteAsync(c => c.Execute("UPDATE better_copy_job SET staged_path = @p WHERE job_id = @j", ("@p", target), ("@j", member.Job)))
                .ConfigureAwait(false);
        }

        Settle(() => SubmitAsync(next, CancellationToken.None));
    }

    // Takes tracks out of an album and tells how many it still waits for.
    private Task<long> DetachAsync(long albumId, IReadOnlyList<long> ids) => writer.ExecuteAsync(c =>
    {
        foreach (var job in ids)
        {
            c.Execute("UPDATE better_copy_job SET album_id = NULL WHERE job_id = @j AND album_id = @a", ("@j", job), ("@a", albumId));
        }

        c.Execute("UPDATE album_replacement SET track_count = track_count - @n WHERE id = @id", ("@n", ids.Count), ("@id", albumId));
        return c.Scalar<long>("SELECT track_count FROM album_replacement WHERE id = @id", ("@id", albumId));
    });

    private async Task FinishAsync(long albumId, AlbumReplacementState state, string? reason, int? position, long? swapId, IReadOnlyList<long> ids,
        DownloadReason? tracks = null, bool deleteFiles = true)
    {
        await writer.ExecuteAsync(c => c.Execute(
            "UPDATE album_replacement SET state = @s, reason = @r, position = @p, swap_id = coalesce(@swap, swap_id) WHERE id = @id",
            ("@s", Name(state)), ("@r", reason), ("@p", position), ("@swap", swapId), ("@id", albumId))).ConfigureAwait(false);
        await jobs.SettleAlbumTracksAsync(ids, tracks ?? (state == AlbumReplacementState.Cancelled ? DownloadReason.TargetChanged : DownloadReason.TargetRevoked))
            .ConfigureAwait(false);
        if (deleteFiles)
        {
            try
            {
                if (Directory.Exists(FolderOf(albumId)))
                {
                    Directory.Delete(FolderOf(albumId), recursive: true);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "Could not delete the staging of album replacement {Album}.", albumId);
            }
        }

        logger.LogInformation("Album replacement {Album}: {State} ({Reason}).", albumId, state, reason);
    }

    private Task<AlbumReplacementState?> StateAsync(long albumId) => writer.Database.ReadAsync(c => c.Query(
        "SELECT state FROM album_replacement WHERE id = @id", r => (AlbumReplacementState?)Parse(r.GetString(0)), ("@id", albumId)).FirstOrDefault());

    private async Task<IReadOnlyList<Member>> MembersAsync(long albumId)
    {
        var rows = await writer.Database.ReadAsync(c => c.Query(
            """
            SELECT b.job_id, b.track_id, b.staged_path, b.candidate_key, b.source_size, b.source_format, d.expected_file_id, d.expected_sha256
            FROM better_copy_job b JOIN download_job d ON d.id = b.job_id WHERE b.album_id = @a ORDER BY b.job_id
            """,
            r => new Member(r.GetInt64(0), r.GetInt64(1), r.GetStringOrNull(2), new CandidateRef(r.GetString(3), r.GetInt64OrNull(4), r.GetStringOrNull(5)),
                new FileSwapVersion(r.GetInt64(6), r.GetString(7))),
            ("@a", albumId))).ConfigureAwait(false);
        return rows;
    }

    private string FolderOf(long albumId) =>
        Path.Combine(directories.StagingDirectory, "better-copy", "album-" + albumId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private void Settle(Func<Task> work) => _ = Task.Run(async () =>
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "Album replacement work will be retried.");
        }
    });

    private static string Name(AlbumReplacementState state) => state.ToString().ToLowerInvariant();

    private static AlbumReplacementState Parse(string state) => Enum.Parse<AlbumReplacementState>(state, ignoreCase: true);

    private sealed record Member(long Job, long TrackId, string? Staged, CandidateRef Candidate, FileSwapVersion Expected);
}
