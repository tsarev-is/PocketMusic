using PocketMusic.Core.Analysis;
using PocketMusic.Core.Search.Matching;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Library.State;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;

namespace PocketMusic.Core.DataSafety.Publishing;

/// <summary>
/// Replaces primary library files with a recoverable, group-wide commit followed by retirement of the old bytes.
/// </summary>
public sealed partial class FileSwapService
{
    private readonly LibraryDbWriter _writer;
    private readonly IPublishFileSystem _files;
    private readonly IStorageAccess _storage;
    private readonly IAppDirectories _directories;
    private readonly TagReader _tags;
    private readonly LibraryEvents _events;
    private readonly IMediaIndexNotifier _media;
    private readonly M3u8Exporter _playlists;
    private readonly Publisher _publisher;
    private readonly PlaybackFileLeases _leases;
    private readonly CollectionScanGate _scan;
    private readonly ICrashPoint _crash;
    private readonly TimeProvider _clock;
    private readonly ILogger<FileSwapService> _log;
    private readonly CopyVerifier? _verifier;
    private readonly IAudioAnalyzer? _audio;
    private readonly SemaphoreSlim _work = new(1, 1);

    /// <summary>
    /// The expected primary version changed.
    /// </summary>
    public const string Changed = "track_changed";
    /// <summary>
    /// The previous copy cannot be restored.
    /// </summary>
    public const string Removed = "previous_removed";
    internal const string Revoked = "grant_revoked";

    /// <summary>
    /// Work without a press may not take the files now: the phone, the network or the owner stopped it. Its copies wait for its next run.
    /// </summary>
    internal const string Deferred = "deferred";

    /// <summary>
    /// The previous copies cannot take the files the replacement would retire.
    /// </summary>
    internal const string PreviousFull = "previous_full";

    /// <summary>
    /// The operation of the replacements nobody pressed for («Заменять автоматически»): their files are taken only in the work that downloaded
    /// them (<see cref="Attend"/>), never by a replay of the journal.
    /// </summary>
    internal const string UnattendedOperation = nameof(Metadata.Outbound.OutboundOperation.QualityReplacement);

    private static readonly AsyncLocal<Func<SqliteConnection, IReadOnlyList<long>, string?>?> s_attended = new();

    /// <summary>
    /// The check of the work that may take the files of a replacement nobody pressed for, while it runs in this flow; <see langword="null"/>
    /// anywhere else, where such files wait.
    /// </summary>
    internal static Func<SqliteConnection, IReadOnlyList<long>, string?>? AttendedGuard => s_attended.Value;

    /// <summary>
    /// Lets the current flow take the files of replacements nobody pressed for under a check, until the scope is disposed. A task the flow
    /// started that outlives the scope is refused (<see cref="Deferred"/>).
    /// </summary>
    /// <param name="guard">
    /// The check: the tracks whose files would go to the previous copies, and why they stay, or <see langword="null"/> when they may go.
    /// </param>
    /// <returns>
    /// The scope.
    /// </returns>
    internal static IDisposable Attend(Func<SqliteConnection, IReadOnlyList<long>, string?> guard)
    {
        var scope = new AttendScope(s_attended.Value);
        s_attended.Value = (c, tracks) => scope.Closed ? Deferred : guard(c, tracks);
        return scope;
    }

    private sealed class AttendScope(Func<SqliteConnection, IReadOnlyList<long>, string?>? previous) : IDisposable
    {
        public bool Closed { get; private set; }

        public void Dispose()
        {
            Closed = true;
            s_attended.Value = previous;
        }
    }

    private static readonly Func<SqliteConnection, IReadOnlyList<long>, string?> Refuse = (_, _) => Deferred;

    private static bool Unattended(string? operation) => operation == UnattendedOperation;

    // Nobody pressed for these copies: an automatic replacement, an upgrade, a copy of the recheck. Only a sure answer of the copy check of this
    // version takes the file, whoever goes on with the group.
    private static bool NeedsProof(FileSwapRequest request) =>
        Unattended(request.Operation) || request.Kind == FileSwapKind.Upgrade || request.ReviewsOtherRecording;

    /// <summary>
    /// Decodes a staged copy for its quality and keeps the decoded sound for the copy check that follows, so that the file is decoded once.
    /// </summary>
    /// <param name="path">
    /// The staged copy.
    /// </param>
    /// <param name="chosen">
    /// Whether the owner chose the copy.
    /// </param>
    /// <param name="token">
    /// Stops the work.
    /// </param>
    /// <returns>
    /// The measurements, or <see langword="null"/> when nothing is kept here and the file is to be measured by itself.
    /// </returns>
    internal AudioMeasurements? MeasureForCheck(string path, bool chosen, CancellationToken token) =>
        _verifier?.Measure(path, _files.ComputeSha256(path), chosen, token);

    /// <summary>
    /// Frees what <see cref="MeasureForCheck"/> keeps and no check took.
    /// </summary>
    /// <param name="sha">
    /// The digest of the copy, or <see langword="null"/> for all of them.
    /// </param>
    internal void ForgetMeasured(string? sha = null) => _verifier?.Forget(sha);

    internal const string JobCancelled = "download_cancelled";
    internal const string Access = "file_access_required";

    /// <summary>
    /// Creates the shared journal service used by acquisition, library storage and startup.
    /// </summary>
    public FileSwapService(LibraryDbWriter writer, IPublishFileSystem files, IStorageAccess storage,
        IAppDirectories directories, TagReader tags, LibraryEvents events, IMediaIndexNotifier media, M3u8Exporter playlists,
        Publisher publisher, PlaybackFileLeases leases, CollectionScanGate scan, ICrashPoint crash, TimeProvider clock,
        ILogger<FileSwapService> log, Metadata.Outbound.ExternalServices? grants = null,
        CopyVerifier? verifier = null, IAudioAnalyzer? audio = null)
    {
        _writer = writer;
        _files = CollectionFileSystem.Of(files, storage);
        _storage = storage;
        _directories = directories;
        _tags = tags;
        _events = events;
        _media = media;
        _playlists = playlists;
        _publisher = publisher;
        _leases = leases;
        _scan = scan;
        _crash = crash;
        _clock = clock;
        _log = log;
        _verifier = verifier;
        _audio = audio;
        _leases.Released += OnLeaseReleased;
        // The event follows the committed revocation; its reviews are settled without waiting for another reconciliation.
        if (grants is not null)
        {
            grants.CoverFromSourcesChanged += (_, _) => Withdrawn(grants.CoverFromSourcesEnabled);
            grants.QualityUpgrades.Changed += (_, _) => Withdrawn(grants.QualityUpgrades.Enabled);
        }

        void Withdrawn(bool enabled)
        {
            if (!enabled)
                Settle(token => RunAsync(async () =>
                {
                    await SettlePrivateReviewsAsync(token).ConfigureAwait(false);
                    return true;
                }, token));
        }
    }

    /// <summary>
    /// Raised when the saved replacement reviews change.
    /// </summary>
    public event Action? ReviewsChanged;

    /// <summary>
    /// Raised once a replacement that came from a download job reached a final state (switched, kept, expired, cancelled),
    /// also when the journal finished it in the background; the argument is the job.
    /// </summary>
    public event Action<long>? DownloadSettled;

    // Tells the download job of a finished replacement, if it has one.
    private async Task NotifyDownloadAsync(long id, CancellationToken token)
    {
        if (DownloadSettled is null) return;
        var job = await _writer.Database.ReadAsync(c => c.Scalar<long?>("""
            SELECT download_job_id FROM file_swap WHERE id=@id AND state NOT IN ('review','pending')
            """, ("@id", id)), token).ConfigureAwait(false);
        if (job is { } settled) DownloadSettled?.Invoke(settled);
    }

    public const string RecordingConflict = "copy_recording_conflict";

    /// <summary>
    /// Trusted ISRCs disagree.
    /// </summary>
    public const string IsrcConflict = "copy_isrc_conflict";

    /// <summary>
    /// Copy verification rejected the audio or its version.
    /// </summary>
    public const string DifferentRecording = "copy_different_recording";

    /// <summary>
    /// The owner kept the track's file in «Нужна проверка» («Оставить как есть»).
    /// </summary>
    public const string Kept = "review_kept";

    private int _comparing;

    /// <summary>
    /// Raised while a manual replacement is comparing its staged files.
    /// </summary>
    public event Action<bool>? Comparing;

    /// <summary>
    /// Raised inside the transaction of «Оставить как есть» with the review group: what a caller records about the refusal commits with
    /// it and is never lost to a kill after the commit.
    /// </summary>
    internal event Action<SqliteConnection, long>? Keeping;

    private bool HasAccess => _storage.HasCollectionAccess && _storage.IsMounted;

    /// <summary>
    /// Reads the current primary version for a candidate. If the scanner has not yet hashed it, records its digest
    /// only while the same indexed file and stamp still apply.
    /// </summary>
    public async Task<FileSwapVersion?> GetVersionAsync(long trackId, CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        if (!HasAccess) return null;
        var file = await _writer.Database.ReadAsync(c => Primary(c, trackId), token).ConfigureAwait(false);
        if (file is null) return null;
        if (file.Sha is { } known) return new(file.Id, known);
        if (_files.GetStamp(file.Path) != file.Stamp) return null;
        var hash = _files.ComputeSha256(file.Path);
        return await _writer.ExecuteAsync(c => AdoptVersion(c, trackId, file, hash), token).ConfigureAwait(false);
    }

    internal async Task<(FileSwapVersion Version, long Mtime)?> PrepareRepairVersionAsync(long track, FileSwapVersion expected,
        CancellationToken token)
    {
        if (!HasAccess) return null;
        var file = await _writer.Database.ReadAsync(c => Primary(c, track), token).ConfigureAwait(false);
        if (file is null || file.Id != expected.FileId || !IsLibrary(file.Path)
            || _files.GetStamp(file.Path) is not { } stamp || !Valid(file.Path, expected.Sha256))
            return null;
        return await _writer.ExecuteAsync<(FileSwapVersion, long)?>(c =>
        {
            if (!HasAccess || Primary(c, track) != file || _files.GetStamp(file.Path) != stamp) return null;
            if (file.Sha != expected.Sha256 || file.Stamp != stamp)
                c.Execute("UPDATE file SET sha256=@sha,size=@size,mtime=@mtime WHERE id=@id",
                    ("@sha", expected.Sha256), ("@size", stamp.Size), ("@mtime", stamp.MtimeMs), ("@id", file.Id));
            return (expected, stamp.MtimeMs);
        }, token).ConfigureAwait(false);
    }

    private FileSwapVersion? AdoptVersion(SqliteConnection c, long trackId, FileRow file, string sha)
    {
        if (!HasAccess || Primary(c, trackId) != file || _files.GetStamp(file.Path) != file.Stamp) return null;
        c.Execute("UPDATE file SET sha256=@sha WHERE id=@id", ("@sha", sha), ("@id", file.Id));
        return new(file.Id, sha);
    }

    /// <summary>
    /// Registers verified staging files, then attempts the whole replacement or leaves it in review.
    /// </summary>
    public async Task<FileSwapResult> ReplaceAsync(FileSwapRequest request, CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        if (request.DownloadJobId is { } job && await FindRepairAsync(job, token).ConfigureAwait(false) is { } existing)
            return await ResumeRepairAsync(existing.Id, token).ConfigureAwait(false);
        if (request.Candidates.Count == 0 || request.Candidates.Select(c => c.TrackId).Distinct().Count() != request.Candidates.Count
            || request.Candidates.Select(c => c.StagingPath).Distinct(StringComparer.Ordinal).Count() != request.Candidates.Count
            || (request.Operation is null) != (request.GrantEpoch is null)
            || request.Kind == FileSwapKind.Upgrade && request.Operation is null)
            throw new ArgumentException("Invalid logical replacement request.", nameof(request));

        // A replacement nobody pressed for is recorded only in the work that downloaded it, while its conditions and limits hold.
        var guard = Unattended(request.Operation) ? AttendedGuard ?? Refuse : null;
        var candidates = new List<PreparedCandidate>();
        var left = new List<FileSwapLeft>();
        var announce = _verifier is not null && request.Kind == FileSwapKind.Manual && HasAccess;
        if (announce && Interlocked.Increment(ref _comparing) == 1) Comparing?.Invoke(true);
        try
        {
            foreach (var candidate in request.Candidates)
            {
                if (!IsStaging(candidate.StagingPath))
                    throw new ArgumentException("Replacement candidates must be in private staging.", nameof(request));
                var stamp = _files.GetStamp(candidate.StagingPath);
                var sniff = _tags.Sniff(candidate.StagingPath);
                if (sniff.Status != SniffStatus.Supported)
                {
                    if (!request.LeavesOut) return new(0, "cancelled", PublishCodes.Unsupported, candidates.Count + 1);
                    left.Add(new(candidate.TrackId, PublishCodes.Unsupported));
                    continue;
                }
                var hash = _files.ComputeSha256(candidate.StagingPath);
                var current = request.Kind != FileSwapKind.Repair && _verifier is not null && HasAccess
                    ? await _writer.Database.ReadAsync(c => Primary(c, candidate.TrackId), token).ConfigureAwait(false) : null;
                var verification = request.Kind == FileSwapKind.Repair || _verifier is null ? null
                    : await VerifyCandidateAsync(candidate, hash, current, sniff, request.Chosen, token).ConfigureAwait(false);
                candidates.Add(new(candidate, hash, stamp, current, verification));
                if (verification?.Verification.Decision == CopyDecision.DifferentRecording && !request.KeepsOtherRecording
                    && !request.LeavesOut) break;
            }
        }
        finally
        {
            if (announce && Interlocked.Decrement(ref _comparing) == 0) Comparing?.Invoke(false);
        }

        var result = await RunAsync(async () =>
        {
            if (request.DownloadJobId is { } download && await FindRepairAsync(download, token).ConfigureAwait(false) is { } running)
                return running;
            if (request.LeavesOut)
            {
                await LeaveOutAsync(request, candidates, left, token).ConfigureAwait(false);
                if (candidates.Count == 0) return new(0, "cancelled", left[0].Reason) { Left = left };
            }
            for (int index = 0; index < candidates.Count; index++)
            {
                var prepared = candidates[index];
                var candidate = prepared.Candidate;
                if (prepared.StagingStamp is null || _files.GetStamp(candidate.StagingPath) != prepared.StagingStamp
                    || !Valid(candidate.StagingPath, prepared.Hash))
                    return new(0, "cancelled", PublishCodes.SourceChanged, index + 1);
                if (prepared.Verification is not null && prepared.Current is not null && !await _writer.Database.ReadAsync(c =>
                    CurrentMatches(c, prepared), token).ConfigureAwait(false))
                    return new(0, "cancelled", Changed, index + 1);
                if (prepared.Verification?.Verification.Decision == CopyDecision.DifferentRecording && !request.KeepsOtherRecording)
                {
                    var rejected = await RecordRejectionAsync(request, prepared, index + 1, token).ConfigureAwait(false);
                    if (rejected.Reason == DifferentRecording) _crash.Reach("file-swap-rejected");
                    return rejected;
                }
            }
            // A copy nobody pressed for that was not compared (no verifier, no access to the file) is never taken: it waits for the owner.
            var state = candidates.Any(row => row.Candidate.NeedsReview || NeedsProof(request) && row.Verification is null
                || row.Verification?.Verification.Decision is CopyDecision.NeedsReview or CopyDecision.DifferentRecording) ? "review" : "pending";
            var reason = candidates.Any(row => row.Verification?.Verification.Reason == CopyReason.IsrcConflict) ? IsrcConflict
                : candidates.Any(row => row.Verification?.Verification.Reason == CopyReason.RecordingConflict) ? RecordingConflict : null;
            _crash.Reach("file-swap-recording");
            string? held = null;
            var recorded = await _writer.ExecuteAsync<(long Id, Dictionary<long, StagedMeasurements> Measured)?>(c =>
            {
                // A download candidate is taken only while its job is still alive: a cancellation or a withdrawal committed
                // after the publisher read the job wins here, in the same writer as the job's own transaction.
                if (!JobAlive(c, request)) return null;
                if (guard?.Invoke(c, [.. candidates.Select(row => row.Candidate.TrackId)]) is { } refusal)
                {
                    held = refusal;
                    return null;
                }
                var kind = request.Kind.ToString().ToLowerInvariant();
                var created = Now();
                long? parent = candidates.Count == 1 ? null : Insert(c, null, null, null, kind, state, created,
                    operation: request.Operation, epoch: request.GrantEpoch);
                long first = 0;
                var measured = new Dictionary<long, StagedMeasurements>();
                for (var index = 0; index < candidates.Count; index++)
                {
                    var prepared = candidates[index];
                    var (candidate, hash, _, _, verification) = prepared;
                    if (c.Scalar<long>("SELECT count(*) FROM file_swap WHERE staging_path=@p", ("@p", candidate.StagingPath)) != 0)
                        throw new InvalidOperationException("The staged file already belongs to a replacement.");
                    var child = Insert(c, parent, candidate.TrackId, index + 1, kind, state, created, candidate.Expected,
                        candidate.StagingPath, hash, operation: request.Operation, epoch: request.GrantEpoch,
                        job: request.DownloadJobId, expectedMtime: request.ExpectedMtime);
                    if (candidate.SourceJobId is { } source)
                        c.Execute("UPDATE file_swap SET source_job_id=@job WHERE id=@id", ("@job", source), ("@id", child));
                    if (NeedsProof(request))
                        c.Execute("UPDATE file_swap SET unattended=1 WHERE id IN (@id,@parent)", ("@id", child), ("@parent", parent));
                    if (index == 0) first = child;
                    var pair = verification?.Measurements;
                    if (verification is not null)
                    {
                        var audio = pair?.Alignment;
                        var band = pair is null ? null : pair.Alignment.CandidateBand.ForProfile(pair.Candidate.Profile, pair.Candidate.SampleRate);
                        c.Execute("""
                            UPDATE file_swap SET verifier_version=@version,alignment_ms=@offset,
                                candidate_cutoff_hz=@cutoff,candidate_transcode_confidence=@confidence,
                                copy_decision=@decision,copy_reason=@why,copy_evidence=@evidence WHERE id=@id
                            """, ("@evidence", verification.Verification.Evidence?.ToString().ToLowerInvariant()), ("@version", verification.Verification.VerifierVersion),
                            ("@decision", DecisionName(verification.Verification.Decision)), ("@why", ReasonName(verification.Verification.Reason)),
                            // The timing of the lyrics moves with the copy, also with one cut a little earlier or later.
                            ("@offset", audio is { Coverage: >= 0.90, LongestGapSeconds: <= 3 }
                                || verification.Verification.Decision == CopyDecision.SameVersion ? audio?.OffsetMs : null),
                            ("@cutoff", band?.CutoffHz), ("@confidence", band?.ConfidenceName), ("@id", child));
                        if (pair is not null && CurrentStampMatches(c, prepared) && prepared.Current is { } current)
                        {
                            if (pair.Current.Profile is { } profile) AnalysisStore.SaveProfile(c, current.Id, profile);
                            var observation = pair.Alignment.CurrentBand.ForProfile(pair.Current.Profile, pair.Current.SampleRate);
                            var reference = band is not null && observation.BelowTarget(band, verification.Verification)
                                ? band.CutoffHz : null;
                            AnalysisStore.SaveBand(c, current.Id, observation, reference);
                        }
                    }
                    if (pair is not null)
                        measured.Add(child, new(pair.Candidate, pair.Alignment.CandidateBand.ForProfile(pair.Candidate.Profile, pair.Candidate.SampleRate)));
                    else if (request.RepairMeasurements is { } repair && _audio is not null)
                        measured.Add(child, new(repair, null));
                }
                if (parent is { } group && candidates.Any(row => row.Verification is not null))
                    c.Execute("UPDATE file_swap SET verifier_version=@version WHERE id=@id",
                        ("@version", CopyVerdict.VerifierVersion), ("@id", group));
                if (state == "review") SetGroup(c, parent ?? first, state, reason);
                return (parent ?? first, measured);
            }, token).ConfigureAwait(false);
            if (recorded is not { } entry) return new(0, "cancelled", held ?? JobCancelled);
            _crash.Reach("file-swap-recorded");
            if (state == "review") ReviewsChanged?.Invoke();
            return await ContinueAsync(entry.Id, token, entry.Measured).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
        if (request.DownloadJobId is not null && result is { Id: > 0, State: "pending", Reason: null })
            return await ResumeRepairAsync(result.Id, token).ConfigureAwait(false);
        return left.Count == 0 ? result : result with { Left = left };
    }

    // Takes out of the group what would stop it: the rest is replaced without them. Copies that need a look leave only when there are sure
    // ones; a group of nothing but doubtful copies waits for the owner as it is.
    private async Task LeaveOutAsync(FileSwapRequest request, List<PreparedCandidate> candidates, List<FileSwapLeft> left, CancellationToken token)
    {
        for (var index = candidates.Count - 1; index >= 0; index--)
        {
            var prepared = candidates[index];
            string? reason = null;
            if (prepared.StagingStamp is null || _files.GetStamp(prepared.Candidate.StagingPath) != prepared.StagingStamp
                || !Valid(prepared.Candidate.StagingPath, prepared.Hash))
                reason = PublishCodes.SourceChanged;
            else if (!await _writer.Database.ReadAsync(c => ExpectedIsPrimary(c, prepared), token).ConfigureAwait(false))
                reason = Changed;
            else if (prepared.Verification?.Verification.Decision == CopyDecision.DifferentRecording)
                reason = (await RecordRejectionAsync(request, prepared, index + 1, token).ConfigureAwait(false)).Reason;
            if (reason is null) continue;
            left.Insert(0, new(prepared.Candidate.TrackId, reason));
            candidates.RemoveAt(index);
        }

        bool Doubtful(PreparedCandidate row) => row.Candidate.NeedsReview || row.Verification?.Verification.Decision == CopyDecision.NeedsReview;
        if (candidates.All(Doubtful)) return;
        left.AddRange(candidates.Where(Doubtful).Select(row => new FileSwapLeft(row.Candidate.TrackId, null)));
        candidates.RemoveAll(Doubtful);
    }

    private bool ExpectedIsPrimary(SqliteConnection c, PreparedCandidate prepared) => prepared is { Verification: not null, Current: not null }
        ? CurrentMatches(c, prepared)
        : Primary(c, prepared.Candidate.TrackId) is { } file && file.Id == prepared.Candidate.Expected.FileId && file.Sha == prepared.Candidate.Expected.Sha256;

    /// <summary>
    /// Reads the decision of the copy check saved for a group or one of its members.
    /// </summary>
    /// <param name="id">
    /// The row of the journal.
    /// </param>
    /// <param name="token">
    /// Stops the read.
    /// </param>
    /// <returns>
    /// The decision and its reason per position, in the order of the group.
    /// </returns>
    public async Task<IReadOnlyList<CopyCheck>> GetDecisionsAsync(long id, CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await _writer.Database.ReadAsync<IReadOnlyList<CopyCheck>>(c => c.Query("""
            SELECT id FROM file_swap WHERE id=@id AND track_id IS NOT NULL UNION ALL SELECT id FROM file_swap WHERE parent_id=@id
            ORDER BY 1
            """, r => r.GetInt64(0), ("@id", id)).Select(member => Decision(c, member)).OfType<CopyCheck>().ToArray(), token)
            .ConfigureAwait(false);
    }

    private static CopyCheck? Decision(SqliteConnection c, long member) => c.Query(
        "SELECT track_id, position, copy_decision, copy_reason FROM file_swap WHERE id=@id AND copy_decision IS NOT NULL",
        r => new CopyCheck(r.GetInt64(0), r.IsDBNull(1) ? 1 : r.GetInt32(1), ParseDecision(r.GetString(2)),
            Enum.TryParse<CopyReason>(r.GetStringOrNull(3), ignoreCase: true, out var why) ? why : CopyReason.None),
        ("@id", member)).SingleOrDefault();

    private static string DecisionName(CopyDecision decision) => decision switch
    {
        CopyDecision.SameVersion => "same_version",
        CopyDecision.NeedsReview => "needs_review",
        _ => "different_recording",
    };

    private static CopyDecision ParseDecision(string name) => name switch
    {
        "same_version" => CopyDecision.SameVersion,
        "needs_review" => CopyDecision.NeedsReview,
        _ => CopyDecision.DifferentRecording,
    };

    private static string ReasonName(CopyReason reason) => reason.ToString().ToLowerInvariant();

    private bool CurrentMatches(SqliteConnection c, PreparedCandidate prepared) =>
        CurrentStampMatches(c, prepared) && prepared.Current is { } file && Valid(file.Path, file.Sha!);

    private bool CurrentStampMatches(SqliteConnection c, PreparedCandidate prepared) =>
        HasAccess && prepared.Current is { } file && file.Id == prepared.Candidate.Expected.FileId
        && file.Sha == prepared.Candidate.Expected.Sha256 && Primary(c, prepared.Candidate.TrackId) == file
        && _files.GetStamp(file.Path) == file.Stamp;

    private Task<FileSwapResult> RecordRejectionAsync(FileSwapRequest request, PreparedCandidate prepared, int position,
        CancellationToken token) => _writer.ExecuteAsync(c =>
    {
        if (!JobAlive(c, request)) return new FileSwapResult(0, "cancelled", JobCancelled, position);
        if (!CurrentStampMatches(c, prepared)) return new FileSwapResult(0, "cancelled", Changed, position);
        var candidate = prepared.Candidate;
        var version = prepared.Verification!.Verification.VerifierVersion;
        // A terminal rejection records the expected and candidate hashes. The caller still owns the staging path. A download
        // job's rejection names the job, so a restart before the job heard of it reads the verdict instead of comparing again.
        var id = Insert(c, null, candidate.TrackId, position, request.Kind.ToString().ToLowerInvariant(), "cancelled",
            Now(), candidate.Expected, hash: prepared.Hash, operation: request.Operation, epoch: request.GrantEpoch,
            job: request.DownloadJobId);
        c.Execute("""
            UPDATE file_swap SET verifier_version=@version,error_code=@reason,error_position=@pos,copy_decision=@decision,copy_reason=@why
            WHERE id=@id
            """, ("@version", version), ("@reason", DifferentRecording), ("@pos", position), ("@id", id),
            ("@decision", DecisionName(CopyDecision.DifferentRecording)), ("@why", ReasonName(prepared.Verification.Verification.Reason)));
        return Result(Root(c, id));
    }, token);

    private static bool JobAlive(SqliteConnection c, FileSwapRequest request) =>
        request.DownloadJobId is not { } job || c.Scalar<long>("""
            SELECT EXISTS(SELECT 1 FROM download_job WHERE id=@job AND superseded=0
                AND state NOT IN ('cancelled','failed','imported'))
            """, ("@job", job)) != 0;

    /// <summary>
    /// Lists saved staging groups that still await the owner's decision.
    /// </summary>
    public async Task<IReadOnlyList<FileSwapReview>> GetReviewsAsync(CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await _writer.Database.ReadAsync<IReadOnlyList<FileSwapReview>>(c =>
            Read(c, """
                parent_id IS NULL AND (state='review' AND review_as_new=0 OR state='expired' AND error_code='review_expired' AND dismissed=0)
                """).Select(row =>
            {
                var members = Members(c, row);
                var title = c.Scalar<string>("""
                    SELECT CASE WHEN @album THEN coalesce(rel.title,coalesce(t.title_override,r.title))
                        ELSE coalesce(t.title_override,r.title) END
                    FROM track t JOIN recording r ON r.id=t.recording_id
                    LEFT JOIN release rel ON rel.id=t.release_id WHERE t.id=@track
                    """, ("@album", row.TrackId is null), ("@track", members[0].TrackId)) ?? "";
                return new FileSwapReview(row.Id, Enum.Parse<FileSwapKind>(row.Kind, ignoreCase: true), title,
                    Time(row.Created) + TrashPurger.RetentionPeriod, members.Select(member =>
                        new FileSwapCandidate(member.TrackId!.Value, member.Expected!, member.Staging ?? "", true)
                        {
                            Decision = Decision(c, member.Id),
                        }).ToArray(), Result(row))
                {
                    DownloadJobId = c.Scalar<long?>("SELECT download_job_id FROM file_swap WHERE id=@id", ("@id", row.Id)),
                };
            }).ToArray(), token).ConfigureAwait(false);
    }

    /// <summary>
    /// Accepts the staged group. A returned import can be retried against versions the owner has reviewed again.
    /// </summary>
    public async Task<FileSwapResult> ApproveReviewAsync(long id, IReadOnlyDictionary<long, FileSwapVersion>? revised = null,
        CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        if (!HasAccess) return new(id, "review", Access);
        var measured = await MeasureStagedAsync(id, includeReview: true, token).ConfigureAwait(false);
        return await RunAsync(async () =>
        {
            if (!HasAccess) return new(id, "review", Access);
            var original = await _writer.Database.ReadAsync(c => Root(c, id), token).ConfigureAwait(false);
            if (original.State == "review" && Time(original.Created) + TrashPurger.RetentionPeriod <= _clock.GetUtcNow())
                return await ContinueAsync(id, token, measured).ConfigureAwait(false);
            await _writer.ExecuteAsync(c =>
            {
                var root = Root(c, id);
                if (root.State != "review" || root.AsNew) return;
                if (revised is not null)
                {
                    var members = Members(c, root);
                    if (root.Kind != "import" || root.Error != Changed || revised.Count != members.Count
                        || members.Any(m => !revised.ContainsKey(m.TrackId!.Value)))
                        throw new ArgumentException("Only a returned import accepts revised versions for all its tracks.", nameof(revised));
                    foreach (var member in members)
                    {
                        var version = revised[member.TrackId!.Value];
                        c.Execute("UPDATE file_swap SET expected_file_id=@file,expected_sha256=@sha,alignment_ms=NULL WHERE id=@id",
                            ("@file", version.FileId), ("@sha", version.Sha256), ("@id", member.Id));
                    }
                }
                // The owner looked at the copies: their word takes the place of the proof.
                c.Execute("UPDATE file_swap SET unattended=0 WHERE id=@id OR parent_id=@id", ("@id", id));
                // The owner's press takes over a replacement nobody pressed for: it goes on as one the owner started, also after a restart, and
                // the album it belongs to with it, so that «Предлагать» no longer takes it back.
                if (Unattended(root.Operation))
                {
                    c.Execute("UPDATE file_swap SET operation=NULL,grant_epoch=NULL WHERE id=@id OR parent_id=@id", ("@id", id));
                    c.Execute("""
                        UPDATE album_replacement SET grant_epoch=NULL WHERE grant_epoch IS NOT NULL AND (swap_id=@id OR id IN (
                            SELECT b.album_id FROM better_copy_job b JOIN file_swap s ON s.staging_path=b.staged_path
                            WHERE (s.id=@id OR s.parent_id=@id) AND b.album_id IS NOT NULL))
                        """, ("@id", id));
                }
                SetGroup(c, id, "pending");
            }, token).ConfigureAwait(false);
            ReviewsChanged?.Invoke();
            return await ContinueAsync(id, token, measured).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
    }

    /// <summary>
    /// «Оставить как есть» of a replacement that waits for review: the track keeps its file, and the staged copy goes.
    /// An import review is decided by «Добавить как новые» instead.
    /// </summary>
    /// <param name="id">
    /// The review group.
    /// </param>
    /// <param name="token">
    /// Stops the wait for the journal.
    /// </param>
    /// <returns>
    /// The review's state now: <c>cancelled</c> with <see cref="Kept"/> once kept.
    /// </returns>
    public async Task<FileSwapResult> KeepReviewAsync(long id, CancellationToken token = default)
    {
        var (result, kept) = await RunAsync(async () =>
        {
            var root = await _writer.ExecuteAsync(c =>
            {
                var row = Root(c, id);
                if (row is not { State: "review", AsNew: false } || row.Kind == "import") return null;
                SetGroup(c, id, "cancelled", Kept);
                Keeping?.Invoke(c, row.Id);
                return row;
            }, token).ConfigureAwait(false);
            if (root is not null)
            {
                _crash.Reach("file-swap-kept");
                await CleanStagingAsync(root, token).ConfigureAwait(false);
            }
            return (await _writer.Database.ReadAsync(c => Result(Root(c, id)), token).ConfigureAwait(false), root is not null);
        }, token).ConfigureAwait(false);
        if (kept)
        {
            ReviewsChanged?.Invoke();
            await NotifyDownloadAsync(id, token).ConfigureAwait(false);
        }
        return result;
    }

    /// <summary>
    /// Publishes an import review as new library entries.
    /// </summary>
    public Task<FileSwapResult> AddReviewAsNewAsync(long id, CancellationToken token = default) => RunAsync(async () =>
    {
        await _writer.ExecuteAsync(c =>
        {
            var row = Root(c, id);
            if (row is { State: "review", Kind: "import" })
                c.Execute("UPDATE file_swap SET review_as_new=1 WHERE id=@id", ("@id", id));
        }, token).ConfigureAwait(false);
        ReviewsChanged?.Invoke();
        return await ContinueAsync(id, token).ConfigureAwait(false);
    }, token);

    /// <summary>
    /// Removes an expired review the owner has seen from «Нужна проверка».
    /// </summary>
    public async Task DismissReviewAsync(long id, CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        await _writer.ExecuteAsync(c => c.Execute("UPDATE file_swap SET dismissed=1 WHERE id=@id AND parent_id IS NULL AND state='expired'",
            ("@id", id)), token).ConfigureAwait(false);
        ReviewsChanged?.Invoke();
    }

    /// <summary>
    /// Replays interrupted changes and expires unanswered reviews.
    /// </summary>
    public async Task ReconcileAsync(CancellationToken token = default)
    {
        var work = await RunAsync<List<long>>(async () =>
        {
            // Private reviews can expire even without the collection folder.
            await SettlePrivateReviewsAsync(token).ConfigureAwait(false);
            if (!HasAccess) return [];
            await RetireOrphansAsync(token).ConfigureAwait(false);
            // Already switched files are finalized before interrupted staging work is decoded.
            return await IdsAsync("""
                parent_id IS NULL AND (state IN ('review','pending','switched','retired')
                    OR EXISTS (SELECT 1 FROM file_swap member WHERE (member.id=file_swap.id OR member.parent_id=file_swap.id)
                        AND (member.staging_path IS NOT NULL OR (member.state='cancelled' AND member.target_path IS NOT NULL)))
                    OR (state='cancelled' AND kind='import' AND error_code IS NOT @rejected))
                """, token, ("@rejected", DifferentRecording)).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
        await EachAsync(work, id => ResumeRepairAsync(id, token)).ConfigureAwait(false);
    }

    private Task<List<long>> IdsAsync(string predicate, CancellationToken token, params (string, object?)[] parameters) =>
        _writer.Database.ReadAsync(c => c.Query($"SELECT id FROM file_swap WHERE {predicate} ORDER BY state='pending',position,id",
            row => row.GetInt64(0), parameters), token);

    // Every replacement is read on its own: a damaged one keeps its row and does not hold the others.
    private async Task EachAsync(IEnumerable<long> ids, Func<long, Task> settle)
    {
        foreach (var id in ids)
        {
            try
            {
                await settle(id).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsBadRow(ex) || ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                _log.LogError(ex, $"File swap {id} could not be settled.");
            }
        }
    }

    /// <summary>
    /// Whether the exception says that a row of the journal holds something no version writes: only its own replacement stops.
    /// </summary>
    internal static bool IsBadRow(Exception exception) =>
        exception is InvalidOperationException or ArgumentException or InvalidCastException or FormatException or OverflowException;

    /// <summary>
    /// Reads the durable outcome of a replacement, including expired and cancelled reviews.
    /// </summary>
    public async Task<FileSwapResult?> GetStatusAsync(long id, CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => Read(c, "id=@id", ("@id", id)).Select(Result).SingleOrDefault(), token).ConfigureAwait(false);
    }

    internal Task<List<string>> GetReservedPartsAsync(CancellationToken token) =>
        _writer.Database.ReadAsync(c => c.Query("""
            SELECT target_path FROM file_swap WHERE target_path IS NOT NULL AND state IN ('pending','cancelled')
            """, r => PublishJob.PartPathOf(r.GetString(0))), token);

    // Only the outcome is read: what is known about the files may be damaged, and the download still has its journal row.
    internal Task<FileSwapResult?> FindRepairAsync(long job, CancellationToken token = default) =>
        _writer.Database.ReadAsync(c => c.Query("""
            SELECT id,state,error_code,error_position,review_as_new,verifier_version FROM file_swap WHERE download_job_id=@job
            """, r => new FileSwapResult(r.GetInt64(0), r.GetString(1), r.GetStringOrNull(2), r.GetInt32OrNull(3),
                AddedAsNew: r.GetBoolean(4) && r.GetString(1) == "done") { VerifierVersion = r.GetInt32OrNull(5) }, ("@job", job)).SingleOrDefault(), token);

    internal async Task<FileSwapResult> ResumeRepairAsync(long id, CancellationToken token)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        // A replacement nobody pressed for, outside the work that downloaded it, is only held or withdrawn: its copies are not decoded for a
        // switch that waits.
        var held = AttendedGuard is null && await _writer.Database.ReadAsync(c => Unattended(Root(c, id).Operation), token).ConfigureAwait(false);
        var measured = held ? new Dictionary<long, StagedMeasurements>() : await MeasureStagedAsync(id, includeReview: false, token).ConfigureAwait(false);
        return await RunAsync(() => ContinueAsync(id, token, measured), token).ConfigureAwait(false);
    }

    /// <summary>
    /// Withdraws the replacements of an operation whose permission is no longer the stored one and that have not taken the files yet: those in
    /// «Нужна проверка» and those waiting for their switch are cancelled, and their staged copies go; the files stay.
    /// </summary>
    /// <param name="operation">
    /// The operation.
    /// </param>
    /// <param name="token">
    /// Stops the wait for the journal.
    /// </param>
    /// <returns>
    /// How many groups were looked at.
    /// </returns>
    internal async Task<int> WithdrawRevokedAsync(string operation, CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        var groups = await _writer.Database.ReadAsync(c => c.Query("""
            SELECT id FROM file_swap s WHERE parent_id IS NULL AND operation=@op AND state IN ('review','pending') AND NOT EXISTS (
                SELECT 1 FROM operation_grant g WHERE g.operation=s.operation AND g.grant_epoch=s.grant_epoch AND g.enabled=1)
            ORDER BY id
            """, r => r.GetInt64(0), ("@op", operation)), token).ConfigureAwait(false);
        foreach (var id in groups)
            await ResumeRepairAsync(id, token).ConfigureAwait(false);
        return groups.Count;
    }

    private async Task<IReadOnlyDictionary<long, StagedMeasurements>> MeasureStagedAsync(long id, bool includeReview,
        CancellationToken token)
    {
        var measured = new Dictionary<long, StagedMeasurements>();
        if (_audio is null || !HasAccess) return measured;
        var rows = await _writer.Database.ReadAsync(c =>
        {
            var root = Root(c, id);
            return root.State == "pending" || includeReview && root is { State: "review", AsNew: false }
                && _clock.GetUtcNow() < Time(root.Created) + TrashPurger.RetentionPeriod
                ? Members(c, root).Where(row => row.UndoOf is null).ToArray() : [];
        }, token).ConfigureAwait(false);
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (row.Staging is not { } path || !Valid(path, row.NewSha!))
                {
                    measured.Add(row.Id, new(null, null, PublishCodes.Lost));
                    continue;
                }
                var audio = await Task.Run(() => _audio.Analyze(path, token), token).ConfigureAwait(false);
                measured.Add(row.Id, Valid(path, row.NewSha!)
                    ? new(audio, row.CandidateBand) : new(null, null, PublishCodes.Lost));
            }
            catch (InvalidDataException ex) when (DecodeInterruptedException.Is(ex))
            {
                // The app closed while this copy was decoded: the replacement waits, the copy stays, nothing is cancelled.
                _log.LogWarning("Staged copy {Swap} is held back: the app closed while it was decoded.", row.Id);
                measured.Add(row.Id, new(null, null, PublishCodes.Interrupted));
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
            {
                _log.LogWarning("Staged copy {Swap} could not be decoded ({ErrorType}).", row.Id, ex.GetType().Name);
                measured.Add(row.Id, new(null, null, PublishCodes.Unsupported));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AnalysisEnvironmentException or InvalidOperationException)
            {
                _log.LogWarning("Staged copy {Swap} could not be measured ({ErrorType}).", row.Id, ex.GetType().Name);
            }
        }
        return measured;
    }

    private async Task<T> RunAsync<T>(Func<Task<T>> work, CancellationToken token)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        await _work.WaitAsync(token).ConfigureAwait(false);
        try { return await work().ConfigureAwait(false); }
        finally { _work.Release(); }
    }

    private void OnLeaseReleased() => Settle(ReconcileAsync);

    private void Settle(Func<CancellationToken, Task> work) => _ = Task.Run(async () =>
    {
        try { await work(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.LogWarning(ex, "File swap work will be retried.");
        }
    });

    private async Task SettlePrivateReviewsAsync(CancellationToken token)
    {
        var reviews = await IdsAsync("parent_id IS NULL AND state='review' AND kind<>'import'", token).ConfigureAwait(false);
        var changed = false;
        await EachAsync(reviews, async id =>
        {
            var review = await _writer.Database.ReadAsync(c => Root(c, id), token).ConfigureAwait(false);
            var expired = Time(review.Created) + TrashPurger.RetentionPeriod <= _clock.GetUtcNow();
            // The grant is read in the transaction that settles the review, as for a switch.
            var settled = await _writer.ExecuteAsync(c =>
            {
                var root = Root(c, review.Id);
                var revoked = !HasGrant(c, root);
                if (root.State != "review" || !expired && !revoked) return false;
                SetGroup(c, root.Id, expired ? "expired" : "cancelled", expired ? "review_expired" : Revoked);
                return true;
            }, token).ConfigureAwait(false);
            if (!settled) return;
            changed = true;
            await CleanStagingAsync(review, token).ConfigureAwait(false);
            await NotifyDownloadAsync(review.Id, token).ConfigureAwait(false);
        }).ConfigureAwait(false);
        if (changed) ReviewsChanged?.Invoke();
    }

    private async Task<CopyVerificationResult> VerifyCandidateAsync(FileSwapCandidate candidate, string hash, FileRow? current,
        SniffResult sniff, bool chosen, CancellationToken token)
    {
        if (current is null || current.Id != candidate.Expected.FileId || current.Sha != candidate.Expected.Sha256
            || _files.GetStamp(current.Path) != current.Stamp || !Valid(current.Path, candidate.Expected.Sha256))
            return new(new(CopyDecision.NeedsReview, CopyReason.Unavailable), null);

        var currentTags = _tags.Read(current.Path, _tags.Sniff(current.Path));
        var candidateTags = _tags.Read(candidate.StagingPath, sniff);
        var known = await _writer.Database.ReadAsync(c => c.Query("""
            SELECT r.isrc, a.acoustid_recording_mbid, rg.mbid,
                (SELECT json_extract(verification_json,'$.isrc') FROM provenance
                 WHERE file_id=@file AND source='download' AND json_valid(verification_json)
                   AND json_extract(verification_json,'$.isrc') IS NOT NULL LIMIT 1)
            FROM track t JOIN recording r ON r.id=t.recording_id
            LEFT JOIN file_analysis a ON a.file_id=@file AND a.acoustid_state='confirmed'
            LEFT JOIN release rel ON rel.id=t.release_id LEFT JOIN release_group rg ON rg.id=rel.release_group_id
            WHERE t.id=@track
            """, r => (Isrc: r.GetStringOrNull(0), RecordingId: r.GetStringOrNull(1), ReleaseGroup: r.GetStringOrNull(2), LinkIsrc: r.GetStringOrNull(3)),
            ("@file", current.Id), ("@track", candidate.TrackId)).SingleOrDefault(), token).ConfigureAwait(false);
        var first = WithTags(candidate.CurrentIdentity, currentTags);
        first = first with
        {
            Isrc = first.Isrc ?? known.Isrc ?? known.LinkIsrc,
            IsrcFactsConflict = first.IsrcFactsConflict || CopyVerdict.IsrcsConflict(first.Isrc, known.Isrc)
                || CopyVerdict.IsrcsConflict(first.Isrc ?? known.Isrc, known.LinkIsrc),
            RecordingId = first.ReliableRecordingId ? first.RecordingId : known.RecordingId ?? first.RecordingId,
            ReliableRecordingId = first.ReliableRecordingId || known.RecordingId is not null,
            RecordingFactsConflict = first.RecordingFactsConflict || first.ReliableRecordingId
                && CopyVerdict.Conflicts(first.RecordingId, known.RecordingId),
            ReleaseGroupId = first.ReleaseGroupId ?? known.ReleaseGroup,
        };
        var second = WithTags(candidate.CandidateIdentity, candidateTags);
        var compared = await _verifier!.VerifyAsync(current.Path, candidate.StagingPath, first, second,
            candidate.YouTubeCounterpart, token, chosen, hash).ConfigureAwait(false);
        return _files.GetStamp(current.Path) == current.Stamp ? compared
            : new(new(CopyDecision.NeedsReview, CopyReason.Unavailable), null);
    }

    private static CopyIdentity WithTags(CopyIdentity? identity, TagSnapshot tags)
    {
        identity ??= new();
        var labels = LabelsOf(tags.Title, tags.Album);
        var mixes = RecordingMatcher.MixesOf(tags.Title, tags.Album);
        // The copy's own tags tell its place; the verified tracklist has to confirm it by the title and the duration there.
        var tagged = identity is { Position: null, Tracklist: { } entry } && tags.TrackNumber is { } number && !string.IsNullOrWhiteSpace(tags.Title)
            ? entry with { Disc = tags.DiscNumber ?? 1, Track = number } : null;
        return identity with
        {
            Title = tagged is null ? identity.Title ?? tags.Title : tags.Title,
            Position = identity.Position ?? tagged,
            RecordingId = tags.RecordingMbid ?? identity.RecordingId,
            ReliableRecordingId = identity.ReliableRecordingId || tags.RecordingMbid is not null,
            RecordingFactsConflict = identity.RecordingFactsConflict || identity.ReliableRecordingId
                && CopyVerdict.Conflicts(identity.RecordingId, tags.RecordingMbid),
            Isrc = tags.Isrc ?? identity.Isrc,
            IsrcFactsConflict = identity.IsrcFactsConflict || CopyVerdict.IsrcsConflict(identity.Isrc, tags.Isrc),
            ReleaseId = identity.ReleaseId ?? tags.ReleaseMbid,
            ReleaseGroupId = identity.ReleaseGroupId ?? tags.ReleaseGroupMbid,
            ContentRating = identity.ContentRating == LyricsContentRating.Unknown
                ? RatingFromTagTitle(tags.Title) : identity.ContentRating,
            Labels = identity.Labels | labels,
            Mixes = identity.Mixes is not { } named ? mixes : mixes is null ? named
                : string.Join('|', named.Split('|').Union(mixes.Split('|'), StringComparer.Ordinal).Order(StringComparer.Ordinal)),
        };
    }

    /// <summary>
    /// The version labels a title and an album name carry, for the copy check: of the tags of a file, or of what the source showed.
    /// </summary>
    /// <param name="title">
    /// The title.
    /// </param>
    /// <param name="album">
    /// The album.
    /// </param>
    /// <returns>
    /// The labels.
    /// </returns>
    internal static CopyVersionLabels LabelsOf(string? title, string? album)
    {
        var versions = RecordingMatcher.VersionOf(title) | RecordingMatcher.VersionOf(album);
        // Keep the search vocabulary in one place. Edition decorations are evidence only for the master rule.
        var labels = (CopyVersionLabels)(versions & (RecordingVersion.Live | RecordingVersion.Remix |
            RecordingVersion.Cover | RecordingVersion.Instrumental | RecordingVersion.Remaster));
        if (versions.HasFlag(RecordingVersion.Extended)) labels |= CopyVersionLabels.Extended;
        if (versions.HasFlag(RecordingVersion.RadioEdit)) labels |= CopyVersionLabels.RadioEdit;
        if (versions.HasFlag(RecordingVersion.Altered)) labels |= CopyVersionLabels.SpedUp;
        // Notes the search lets through but a copy must share: another recording of the song, a clean edit, another mix or take.
        var qualifiers = RecordingMatcher.QualifiersOf(title) | RecordingMatcher.QualifiersOf(album);
        if (qualifiers.HasFlag(VersionQualifiers.Rerecording)) labels |= CopyVersionLabels.Rerecording;
        if (qualifiers.HasFlag(VersionQualifiers.Edited)) labels |= CopyVersionLabels.Edited;
        if (qualifiers.HasFlag(VersionQualifiers.AlternateMix)) labels |= CopyVersionLabels.AlternateMix;
        return labels;
    }

    private static LyricsContentRating RatingFromTagTitle(string? title)
    {
        if (title is null) return LyricsContentRating.Unknown;
        if (title.EndsWith("(Explicit)", StringComparison.OrdinalIgnoreCase) || title.EndsWith("[Explicit]", StringComparison.OrdinalIgnoreCase))
            return LyricsContentRating.Explicit;
        if (title.EndsWith("(Clean)", StringComparison.OrdinalIgnoreCase) || title.EndsWith("[Clean]", StringComparison.OrdinalIgnoreCase))
            return LyricsContentRating.Clean;
        return LyricsContentRating.Unknown;
    }

    private sealed record PreparedCandidate(FileSwapCandidate Candidate, string Hash, FileStamp? StagingStamp,
        FileRow? Current, CopyVerificationResult? Verification);
    private sealed record StagedMeasurements(AudioMeasurements? Audio, BandObservation? Band, string? Error = null);

    private long Now() => _clock.GetUtcNow().ToUnixTimeMilliseconds();

    private static DateTimeOffset Time(long timestamp) => DateTimeOffset.FromUnixTimeMilliseconds(timestamp);

    private bool IsStaging(string path) => Path.IsPathFullyQualified(path) && Path.GetFullPath(path) == path
        && path != _directories.StagingDirectory && CollectionPaths.IsInside(path, _directories.StagingDirectory);

    private string LibraryRoot => CollectionPaths.Library(_storage.CollectionRoot);

    private bool IsLibrary(string path) => path != LibraryRoot && CollectionPaths.IsInLibrary(path, LibraryRoot, checkLinks: false);

    private string TrashPath(long fileId, string path) => TrashPath(_storage.CollectionRoot, fileId, path);

    internal static string TrashPath(string root, long fileId, string path) =>
        Path.Combine(TrashFolder(root), fileId.ToString(System.Globalization.CultureInfo.InvariantCulture), Path.GetFileName(path));

    // Where the previous copies are kept.
    internal static string TrashFolder(string root) => Path.Combine(root, ".trash", "file-swap");

    private static FileSwapResult Result(Swap row) =>
        new(row.Id, row.State, row.Error, row.ErrorPosition, AddedAsNew: row.AsNew && row.State == "done") { VerifierVersion = row.VerifierVersion };

    private static FileRow? Primary(SqliteConnection c, long track) => c.Query("""
        SELECT f.id,f.path,f.sha256,f.size,f.mtime FROM track t
        JOIN track_file tf ON tf.track_id=t.id AND tf.is_primary=1 JOIN file f ON f.id=tf.file_id
        WHERE t.id=@track AND t.state='active' AND f.publish_state='published'
        """, MapFile, ("@track", track)).SingleOrDefault();

    private static FileRow? FileOf(SqliteConnection c, long file) =>
        c.Query("SELECT id,path,sha256,size,mtime FROM file WHERE id=@id", MapFile, ("@id", file)).SingleOrDefault();

    private static FileRow MapFile(SqliteDataReader row) =>
        new(row.GetInt64(0), row.GetString(1), row.GetStringOrNull(2), new(row.GetInt64(3), row.GetInt64(4)));

    private static Swap Root(SqliteConnection c, long id) =>
        Read(c, "id=@id AND parent_id IS NULL", ("@id", id)).Single();

    private static List<Swap> Members(SqliteConnection c, Swap root) =>
        root.TrackId is null ? Read(c, "parent_id=@id", ("@id", root.Id)) : [root];

    private static List<Swap> Read(SqliteConnection c, string predicate, params (string, object?)[] parameters) => c.Query($"""
        SELECT id,parent_id,track_id,position,kind,state,expected_file_id,expected_sha256,expected_mtime,previous_path,
            trash_path,new_file_id,new_sha256,staging_path,target_path,undo_of,operation,grant_epoch,created_at,
            retired_at,previous_removed,discard_previous,notified,review_as_new,imported,error_code,error_position,media_scanned,added_track_id,dismissed,alignment_ms,candidate_cutoff_hz,candidate_transcode_confidence,verifier_version,
            unattended,copy_decision,copy_evidence,displaced
        FROM file_swap WHERE {predicate} ORDER BY position,id
        """, r => new Swap(r.GetInt64(0), r.GetInt64OrNull(1), r.GetInt64OrNull(2), r.IsDBNull(3) ? null : r.GetInt32(3),
            r.GetString(4), r.GetString(5), r.GetInt64OrNull(6) is { } file ? new(file, r.GetString(7)) : null,
            r.GetInt64OrNull(8), r.GetStringOrNull(9), r.GetStringOrNull(10), r.GetInt64OrNull(11), r.GetStringOrNull(12),
            r.GetStringOrNull(13), r.GetStringOrNull(14), r.GetInt64OrNull(15), r.GetStringOrNull(16), r.GetInt64OrNull(17),
            r.GetInt64(18), r.GetInt64OrNull(19), r.GetBoolean(20), r.GetBoolean(21), r.GetBoolean(22), r.GetBoolean(23),
            r.GetBoolean(24), r.GetStringOrNull(25), r.IsDBNull(26) ? null : r.GetInt32(26), r.GetInt32(27), r.GetInt64OrNull(28), r.GetBoolean(29), r.GetInt64OrNull(30),
            r.GetInt32OrNull(31) is { } hz ? new(hz, Enum.Parse<TranscodeConfidence>(r.GetString(32), ignoreCase: true)) : null, r.GetInt32OrNull(33),
            r.GetBoolean(34), r.GetStringOrNull(35), r.GetStringOrNull(36), r.GetBoolean(37)), parameters);

    private static long Insert(SqliteConnection c, long? parent, long? track, int? position, string kind, string state, long created,
        FileSwapVersion? expected = null, string? staging = null, string? hash = null, long? undo = null,
        string? operation = null, long? epoch = null, long? job = null, long? expectedMtime = null,
        long? newFile = null, bool discard = false) => c.Insert("""
        INSERT INTO file_swap (parent_id,track_id,position,kind,state,created_at,expected_file_id,expected_sha256,
            staging_path,new_sha256,undo_of,operation,grant_epoch,download_job_id,expected_mtime,new_file_id,discard_previous)
        VALUES (@parent,@track,@pos,@kind,@state,@created,@old,@old_sha,@staging,@sha,@undo,@operation,@epoch,@job,@mtime,@new,@discard)
        """, ("@parent", parent), ("@track", track), ("@pos", position), ("@kind", kind), ("@state", state), ("@created", created),
        ("@old", expected?.FileId), ("@old_sha", expected?.Sha256), ("@staging", staging), ("@sha", hash), ("@undo", undo),
        ("@operation", operation), ("@epoch", epoch), ("@job", job), ("@mtime", expectedMtime), ("@new", newFile), ("@discard", discard));

    // Runs inside the download store's transaction that cancels the job, so a later switch transaction sees the cancellation.
    internal static void CancelRepair(SqliteConnection c, long job) => c.Execute("""
        UPDATE file_swap SET state='cancelled',error_code=@error,error_position=NULL
        WHERE download_job_id=@job AND parent_id IS NULL AND state IN ('review','pending')
        """, ("@error", JobCancelled), ("@job", job));

    private static void SetGroup(SqliteConnection c, long id, string state, string? error = null, int? position = null) =>
        c.Execute("UPDATE file_swap SET state=@state,error_code=@error,error_position=@pos WHERE id=@id OR parent_id=@id",
            ("@state", state), ("@error", error), ("@pos", position), ("@id", id));

    private sealed record FileRow(long Id, string Path, string? Sha, FileStamp Stamp);

    private sealed record Swap(long Id, long? ParentId, long? TrackId, int? Position, string Kind, string State,
        FileSwapVersion? Expected, long? ExpectedMtime, string? PreviousPath, string? TrashPath, long? NewFile, string? NewSha,
        string? Staging, string? Target, long? UndoOf, string? Operation, long? Epoch, long Created, long? Retired,
        bool Removed, bool Discard, bool Notified, bool AsNew, bool Imported, string? Error, int? ErrorPosition, int MediaScanned, long? AddedTrack, bool Dismissed, long? AlignmentMs, BandObservation? CandidateBand, int? VerifierVersion,
        bool Unattended, string? Decision, string? Evidence, bool Displaced);
}
