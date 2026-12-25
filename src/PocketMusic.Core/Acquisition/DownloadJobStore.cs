using PocketMusic.Core.Sources;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.DataSafety.Publishing;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Sync;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// The jobs in <c>download_job</c>: every change goes through the single writer of the database and, for a state, through
/// <see cref="DownloadStateMachine"/>; a parent follows its children in the same transaction.
/// </summary>
public sealed partial class DownloadJobStore : IExtractorVersionReferences
{
    private const string BaseColumns =
        "id, parent_id, kind, target_ref, source, source_id, url, item_index, title, artist, album, state, reason, stop_kind, attempt, "
        + "bytes_done, bytes_total, speed, format_id, quality, engine_version, staging_path, staged_file, publish_job_id, track_id, "
        + "wifi_only, candidate_ref, candidates_json, expected_duration_ms, expected_size, error_detail, stage_times, created_at, "
        + "updated_at, finished_at, staged_from, verified, superseded, link_json, "
        + "EXISTS(SELECT 1 FROM file_analysis a WHERE a.file_id=coalesce("
        + "(SELECT file_id FROM publish_job WHERE id=download_job.publish_job_id),"
        + "(SELECT file_id FROM v_track_playable_file WHERE track_id=download_job.track_id)) AND a.acoustid_state='other_recording')";
    private const string CoverMissingColumn =
        """
        state='imported' AND EXISTS (
            SELECT 1 FROM track t JOIN release r ON r.id=t.release_id WHERE t.id=download_job.track_id AND r.artwork_id IS NULL
            UNION ALL
            SELECT 1 FROM download_job child JOIN track t ON t.id=child.track_id JOIN release r ON r.id=t.release_id
            WHERE child.parent_id=download_job.id AND child.state='imported' AND child.superseded=0 AND r.artwork_id IS NULL)
        """;
    private const string RepairCodecColumn = """
        , CASE WHEN target_ref GLOB 'pocketmusic-repair:*' THEN
            (SELECT f.codec FROM track_file tf JOIN file f ON f.id=tf.file_id
                WHERE tf.track_id=download_job.track_id AND tf.is_primary=1)
        END
        """;
    private const string TargetColumns = ", CASE WHEN target_kind='replacement' THEN target_track_id END, expected_file_id, expected_sha256, swap_kind, grant_epoch, origin, auto_replace";
    private const string Columns = BaseColumns + ", discography_json, artwork_json, " + CoverMissingColumn + RepairCodecColumn + TargetColumns;

    private readonly Library.Ui.PlaylistService? _playlists;
    private readonly LibraryDbWriter _writer;
    private readonly TimeProvider _time;
    private readonly ILogger<DownloadJobStore> _logger;

    /// <summary>
    /// Creates the store.
    /// </summary>
    /// <param name="writer">
    /// The single writer of the library database.
    /// </param>
    /// <param name="time">
    /// Clock.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    public DownloadJobStore(LibraryDbWriter writer, TimeProvider time, ILogger<DownloadJobStore> logger, Library.Ui.PlaylistService? playlists = null)
    {
        _playlists = playlists;
        _writer = writer;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Raised after jobs changed, on the writer's thread.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Raised after a download has turned a network track into a track of the library: the negative number it had in the queue, and the track.
    /// </summary>
    public event Action<long, long>? NetworkTrackAdopted;

    private void RaiseChanged() => Changed?.Invoke();

    // Only what a committed transaction has returned: the player writes its queue by it.
    private void RaiseAdopted(IEnumerable<DownloadTransition> transitions)
    {
        foreach (var (from, to) in transitions.Select(t => t.Adopted).OfType<(long, long)>())
            NetworkTrackAdopted?.Invoke(from, to);
    }

    /// <summary>
    /// Raised after a publication transition commits and analysis scheduling can run.
    /// </summary>
    public event Action? FileImported;

    /// <summary>
    /// Refreshes download rows after verification changes a warning.
    /// </summary>
    internal void VerificationChanged() => RaiseChanged();

    /// <summary>
    /// Gets the clock of the store.
    /// </summary>
    public TimeProvider Time => _time;

    /// <summary>
    /// Adds a download. A job for the same item that is not finished is reused; a track that is already in the collection gives
    /// a job that ends at once with «Уже в коллекции».
    /// </summary>
    /// <param name="request">
    /// The download.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the wait for the writer.
    /// </param>
    /// <returns>
    /// The root job and whether it was created now.
    /// </returns>
    public async Task<(long Id, bool Created)> EnqueueAsync(DownloadRequest request, CancellationToken cancellationToken = default)
    {
        var result = await EnqueueCoreAsync(request, false, cancellationToken).ConfigureAwait(false);
        return (result.Id!.Value, result.Created);
    }

    internal async Task<long> EnqueueWishlistAsync(DownloadRequest request, long wishlistId)
    {
        var result = await EnqueueCoreAsync(request, false, default, wishlistId).ConfigureAwait(false);
        return result.Id!.Value;
    }

    internal async Task<(long? Id, long? CollectedTrack)> ReceiveLinkAsync(DownloadRequest request)
    {
        var result = await EnqueueCoreAsync(request, true, default).ConfigureAwait(false);
        return (result.Id, result.CollectedTrack);
    }

    /// <summary>
    /// Queues a download only when a condition still holds in the transaction that queues it.
    /// </summary>
    /// <param name="request">
    /// The download.
    /// </param>
    /// <param name="guard">
    /// Reads the condition in the transaction.
    /// </param>
    /// <param name="queued">
    /// Writes what follows from the queued root job in the same transaction.
    /// </param>
    /// <returns>
    /// The root job, or <see langword="null"/> when the condition no longer held.
    /// </returns>
    internal async Task<long?> EnqueueGuardedAsync(DownloadRequest request, Func<SqliteConnection, bool> guard, Action<SqliteConnection, long> queued)
    {
        var result = await EnqueueCoreAsync(request, false, default, guard: guard, queued: queued).ConfigureAwait(false);
        return result.Id;
    }

    private async Task<(long? Id, bool Created, long? CollectedTrack)> EnqueueCoreAsync(DownloadRequest request, bool receivingLink,
        CancellationToken cancellationToken, long? wishlistId = null, Func<SqliteConnection, bool>? guard = null,
        Action<SqliteConnection, long>? queued = null)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var result = await _writer.ExecuteAsync<(long? Id, bool Created, long? CollectedTrack)>(c =>
        {
            if (guard is not null && !guard(c)) return (null, false, null);
            if (receivingLink && ImportedItem(c, request) is { } track) return (null, false, track);
            var existing = c.Scalar<long?>(
                "SELECT id FROM download_job WHERE parent_id IS NULL AND target_kind = 'new_track' AND target_ref IN (@t,@alias) AND (kind = @k OR (@k = 'link' AND link_json IS NOT NULL)) AND state NOT IN ('imported', 'failed', 'cancelled') ORDER BY id LIMIT 1",
                ("@t", request.Item.TargetRef), ("@alias", request.Item is { Link.Type: LinkType.Playlist, Source: "YouTube" or "YouTubeMusic", SourceId: { } list }
                    ? "YouTubeMusic:" + list : request.Item.TargetRef), ("@k", KindName(request.Kind)));
            var root = existing ?? Insert(c, request, null);
            if (existing is not null)
            {
                SaveCover(c, root, request.Item.Cover);
                SaveRecommendation(c, root, request.Recommendation);
            }

            if (wishlistId is long wish)
                WishlistStore.AttachDownload(c, wish, root, request.Item.Discography?.Edition);
            queued?.Invoke(c, root);
            return (root, existing is null, null);
        }, cancellationToken).ConfigureAwait(false);
        if (result.Created) RaiseChanged();
        return result;
    }

    /// <summary>
    /// Turns a parsed link into an album with its tracks or into a set of tracks.
    /// </summary>
    /// <param name="linkId">
    /// The link job.
    /// </param>
    /// <param name="kind">
    /// <see cref="DownloadKind.Album"/> for an album or a playlist, <see cref="DownloadKind.Link"/> for a set of tracks.
    /// </param>
    /// <param name="item">
    /// The parsed item (the playlist address, title, artist).
    /// </param>
    /// <param name="tracks">
    /// The tracks.
    /// </param>
    /// <returns>
    /// A task that completes when the children are stored.
    /// </returns>
    public async Task<bool> ExpandAsync(long linkId, DownloadKind kind, DownloadItem item, IReadOnlyList<DownloadItem> tracks)
    {
        var expanded = await _writer.ExecuteAsync(c =>
        {
            var link = Load(c, linkId) ?? throw new InvalidOperationException("The link job is gone.");
            // A link is parsed once: a repeated result changes nothing, and a cancelled or finished link gets no new tracks.
            if (link.Kind != DownloadKind.Link || link.IsFinished || (link.Link is not null && link.State != DownloadState.Resolving)
                || c.Scalar<long>("SELECT COUNT(*) FROM download_job WHERE parent_id = @id", ("@id", linkId)) > 0)
            {
                return false;
            }

            c.Execute(
                "UPDATE download_job SET kind = @k, url = COALESCE(@url, url), title = @title, artist = @artist, album = @album, link_json = @link, artwork_json=@artwork, quality = COALESCE(@quality, quality), updated_at = @now WHERE id = @id",
                ("@k", KindName(kind)), ("@url", item.Url), ("@title", item.Title), ("@artist", item.Artist), ("@album", item.Album),
                ("@now", Now), ("@id", linkId), ("@link", LinkJson(item.Link)), ("@artwork", ArtworkJson(item.Artwork)), ("@quality", item.Quality));
            if (item.Link?.Type == LinkType.Playlist && item.Url is not null && tracks.Count > 0)
            {
                var key = DownloadLinks.PlaylistKey(item.Url);
                if (PlaylistId(c, key) is { } existing)
                    c.Execute("UPDATE playlist SET source=@key WHERE id=@id", ("@key", key), ("@id", existing));
                else c.Execute("""
                    INSERT OR IGNORE INTO playlist(name,name_norm,kind,source,created_at,modified_at)
                    VALUES(@title,@norm,'imported',@source,@now,@now)
                    """, ("@title", item.Title), ("@norm", Text.NameNormalizer.Normalize(item.Title)), ("@source", key), ("@now", Now));
            }
            foreach (var track in tracks)
            {
                var child = Insert(c, new DownloadRequest(DownloadKind.Track, track, WifiOnly: link.WifiOnly), linkId);
                if (link.EngineVersion is not null)
                    c.Execute("UPDATE download_job SET engine_version=@version WHERE id=@id", ("@version", link.EngineVersion), ("@id", child));
            }

            RefreshAncestors(c, linkId);
            return true;
        }).ConfigureAwait(false);
        if (expanded)
        {
            if (item.Link?.Type == LinkType.Playlist) _playlists?.Notify();
            RaiseChanged();
        }

        return expanded;
    }

    /// <summary>
    /// Reads every job.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops the read.
    /// </param>
    /// <returns>
    /// The jobs by ID.
    /// </returns>
    public async Task<IReadOnlyList<DownloadJob>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Query(
            $"SELECT {Columns} FROM download_job WHERE superseded = 0 AND {NotUpgrade} ORDER BY id", Map), cancellationToken)
            .ConfigureAwait(false);
    }

    private static readonly string Unfinished = string.Join(", ", Enum.GetValues<DownloadState>().Where(DownloadStateMachine.IsUnfinished)
        .Select(state => "'" + StateName(state) + "'"));

    /// <summary>
    /// Reads what the executor plans with: the unfinished jobs, the failed albums (another copy may go on with them), the given jobs, and
    /// the parents of all of these. The finished downloads stay in the table for good, so this is read instead of every job.
    /// </summary>
    /// <param name="also">
    /// Jobs to read in any state.
    /// </param>
    /// <param name="token">
    /// Cancels the read.
    /// </param>
    /// <returns>
    /// The jobs, oldest first.
    /// </returns>
    internal async Task<IReadOnlyList<DownloadJob>> GetQueueAsync(IReadOnlyCollection<long>? also = null, CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Query(
            $"""
            WITH picked AS MATERIALIZED (SELECT id, parent_id FROM download_job
                WHERE state IN ({Unfinished}) OR state = 'failed' AND kind = 'album' OR id IN (SELECT value FROM json_each(@also)))
            SELECT {Columns} FROM download_job
            WHERE id IN (SELECT id FROM picked UNION SELECT parent_id FROM picked) AND superseded = 0 AND {NotUpgrade} ORDER BY id
            """, Map, ("@also", Sql.IdArray(also ?? []))), token).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the jobs a run works on: the unfinished ones and those that finished since the run began, each with everything below it.
    /// </summary>
    /// <param name="since">
    /// The start of the run.
    /// </param>
    /// <returns>
    /// The jobs, oldest first.
    /// </returns>
    internal Task<IReadOnlyList<DownloadJob>> GetRunAsync(DateTimeOffset? since) =>
        ReadTreesAsync($"state IN ({Unfinished}) OR state = 'imported' AND finished_at >= @since", since);

    /// <summary>
    /// Reads what «Загрузки» lists: every job but the downloads that ended before the section «Готово» begins, and the cancelled ones without a
    /// row; both stay in the table for good. One that waits for the owner is listed however old it is.
    /// </summary>
    /// <param name="since">
    /// The begin of «Готово».
    /// </param>
    /// <returns>
    /// The jobs with everything below them, oldest first.
    /// </returns>
    public Task<IReadOnlyList<DownloadJob>> GetListedAsync(DateTimeOffset since) =>
        ReadTreesAsync($"""
            state NOT IN ('imported', 'cancelled')
                OR state = 'imported' AND reason IN ('{Snake(nameof(DownloadReason.AwaitingReview))}', '{Snake(nameof(DownloadReason.AlbumWaiting))}')
                OR coalesce(finished_at, updated_at) >= @since AND (state = 'imported' OR target_kind = 'replacement' AND reason IN ({CancelsTold}))
                -- A track or an album that still asks for the owner below an ended parent.
                OR id IN (SELECT coalesce(p.parent_id, p.id) FROM download_job o JOIN download_job p ON p.id = o.parent_id
                    WHERE o.superseded = 0 AND o.state IN ({Unfinished}))
            """, since);

    // The reasons a cancelled replacement candidate keeps its row for (DownloadActions.SectionOf).
    private static readonly string CancelsTold = string.Join(", ", new[]
    {
        nameof(DownloadReason.TargetChanged), nameof(DownloadReason.TargetRemoved), nameof(DownloadReason.PeerUnavailable), nameof(DownloadReason.VerificationFailed),
    }.Select(reason => "'" + Snake(reason) + "'"));

    private async Task<IReadOnlyList<DownloadJob>> ReadTreesAsync(string roots, DateTimeOffset? since)
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Query(
            $"""
            WITH RECURSIVE picked(id) AS (
                SELECT id FROM download_job WHERE parent_id IS NULL AND ({roots})
                UNION SELECT d.id FROM download_job d JOIN picked ON d.parent_id = picked.id)
            SELECT {OverviewColumns} FROM download_job WHERE id IN (SELECT id FROM picked) AND superseded = 0 AND {NotUpgrade} ORDER BY id
            """, Map, ("@since", since?.ToUnixTimeMilliseconds()))).ConfigureAwait(false);
    }

    // Progress readers need identities and counts; full track lists and candidate maps are loaded for actions.
    private const string OverviewColumns = BaseColumns + """
        , CASE WHEN discography_json IS NULL THEN NULL ELSE
            json_set(json_remove(discography_json, '$.edition.tracks', '$.edition.relatedMbids', '$.candidates', '$.track'),
                '$.edition.tracks', json('[]'),
                '$.listedCandidates', coalesce(json_array_length(discography_json, '$.candidates'), 0))
            END, NULL,
        """ + " " + CoverMissingColumn + RepairCodecColumn + TargetColumns;

    /// <summary>
    /// Reads job progress without materializing album track lists and candidate maps.
    /// </summary>
    public Task<IReadOnlyList<DownloadJob>> GetOverviewAsync(CancellationToken token = default) => ReadOverviewAsync(null, token);

    /// <summary>
    /// Reads the album jobs for the specified release groups.
    /// </summary>
    public Task<IReadOnlyList<DownloadJob>> GetAlbumOverviewAsync(IReadOnlyCollection<string> groups, CancellationToken token) =>
        ReadOverviewAsync(JsonSerializer.Serialize<IReadOnlyList<string>>([.. groups], Discography.DiscographyJson.Default.IReadOnlyListString), token);

    private async Task<IReadOnlyList<DownloadJob>> ReadOverviewAsync(string? groups, CancellationToken token)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        var filter = groups is null ? "" : """
            AND kind='album' AND json_extract(discography_json, '$.edition.groupId') IN (SELECT value FROM json_each(@groups))
            """;
        return await _writer.Database.ReadAsync(c => c.Query(
            $"SELECT {OverviewColumns} FROM download_job WHERE superseded=0 AND {NotUpgrade} {filter} ORDER BY id", Map, ("@groups", groups)), token)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the requested jobs in one snapshot, including the candidates used by the choice sheet.
    /// </summary>
    public async Task<IReadOnlyDictionary<long, DownloadJob>> GetByIdsAsync(IReadOnlyCollection<long> ids, CancellationToken token = default)
    {
        if (ids.Count == 0) return new Dictionary<long, DownloadJob>();
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Query(
            $"SELECT {Columns} FROM download_job WHERE id IN (SELECT value FROM json_each(@ids))",
            Map, ("@ids", Sql.IdArray(ids))).ToDictionary(job => job.Id), token).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads one job.
    /// </summary>
    /// <param name="id">
    /// The job.
    /// </param>
    /// <returns>
    /// The job, or <see langword="null"/> when it is gone.
    /// </returns>
    public async Task<DownloadJob?> GetAsync(long id)
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => Load(c, id)).ConfigureAwait(false);
    }

    /// <summary>
    /// Applies a trigger to a job through the state machine. A rejected trigger leaves the job as it is and writes
    /// <see cref="DownloadStateMachine.RejectedCode"/> to the log.
    /// </summary>
    /// <param name="id">
    /// The job.
    /// </param>
    /// <param name="trigger">
    /// The event.
    /// </param>
    /// <param name="reason">
    /// The reason of a wait or an error.
    /// </param>
    /// <param name="update">
    /// Other fields changed together with the state.
    /// </param>
    /// <returns>
    /// The transition, or <see langword="null"/> when the job is gone.
    /// </returns>
    public async Task<DownloadTransition?> ApplyAsync(long id, DownloadTrigger trigger, DownloadReason reason = DownloadReason.None,
        Func<DownloadJob, DownloadJob>? update = null)
    {
        var result = await _writer.ExecuteAsync(c =>
        {
            var transition = ApplyCore(c, id, trigger, reason, update);
            return transition;
        }).ConfigureAwait(false);
        if (result is { Accepted: true })
        {
            if (result.Job.State == DownloadState.Imported) FileImported?.Invoke();
            if (result.Job is { ParentId: not null, State: DownloadState.Imported, Link: not null }) _playlists?.Notify();
            RaiseAdopted([result]);
            RaiseChanged();
        }

        return result;
    }

    internal async Task DiscardInvalidIndexAsync(long id, string staged)
    {
        var changed = await _writer.ExecuteAsync(c =>
        {
            if (Load(c, id) is not { State: DownloadState.Verifying } job || job.StagedFile != staged)
                return false;

            var stages = ReadStages(job.StageTimes);
            var retry = stages.TryAdd(IndexRetryStage, Now);
            return ApplyCore(c, id, retry ? DownloadTrigger.Recover : DownloadTrigger.Fail, DownloadReason.VerificationFailed,
                j => j with
                {
                    StagedFile = null,
                    BytesDone = 0,
                    BytesTotal = null,
                    Speed = null,
                    // An upgrade takes the stream that was weighed for it, also the second time.
                    FormatId = j.IsUpgrade ? j.FormatId : null,
                    ErrorDetail = retry ? null : "container_index",
                    StageTimes = JsonSerializer.Serialize(stages, DownloadJson.Default.DictionaryStringInt64),
                }) is { Accepted: true };
        }).ConfigureAwait(false);
        if (changed) RaiseChanged();
    }

    /// <summary>
    /// Applies a trigger to several jobs in one transaction; the jobs the trigger does not fit stay as they are.
    /// </summary>
    /// <param name="ids">
    /// The jobs.
    /// </param>
    /// <param name="trigger">
    /// The event.
    /// </param>
    /// <param name="reason">
    /// The reason.
    /// </param>
    /// <param name="update">
    /// Other fields changed with the state.
    /// </param>
    /// <returns>
    /// The jobs that changed.
    /// </returns>
    public async Task<IReadOnlyList<DownloadJob>> ApplyManyAsync(IEnumerable<long> ids, DownloadTrigger trigger,
        DownloadReason reason = DownloadReason.None, Func<DownloadJob, DownloadJob>? update = null)
    {
        var list = ids.Distinct().ToList();
        if (list.Count == 0)
        {
            return [];
        }

        var changed = await _writer.ExecuteAsync(c =>
        {
            var done = new List<DownloadTransition>();
            var parents = new HashSet<long>();
            foreach (var id in list)
            {
                if (ApplyCore(c, id, trigger, reason, update, quiet: true, parents) is { Accepted: true } transition)
                {
                    done.Add(transition);
                }
            }

            foreach (var parent in parents)
            {
                RefreshAncestors(c, parent);
            }

            return done;
        }).ConfigureAwait(false);
        if (changed.Count > 0)
        {
            if (changed.Any(t => t.Job.State == DownloadState.Imported)) FileImported?.Invoke();
            RaiseAdopted(changed);
            RaiseChanged();
        }

        return [.. changed.Select(t => t.Job)];
    }

    /// <summary>
    /// Changes fields other than the state (progress, format, staging, version).
    /// </summary>
    /// <param name="id">
    /// The job.
    /// </param>
    /// <param name="update">
    /// The change; the state, the reason and the stop kind it returns are ignored.
    /// </param>
    /// <param name="notify">
    /// Whether to raise <see cref="Changed"/>.
    /// </param>
    /// <returns>
    /// The job after the change, or <see langword="null"/> when it is gone.
    /// </returns>
    public async Task<DownloadJob?> UpdateAsync(long id, Func<DownloadJob, DownloadJob> update, bool notify = true)
    {
        var result = await _writer.ExecuteAsync(c =>
        {
            if (Load(c, id) is not { } job)
            {
                return null;
            }

            var next = Normalize(update(job) with
            {
                State = job.State,
                Reason = job.Reason,
                StopKind = job.StopKind,
                UpdatedAt = _time.GetUtcNow(),
            });
            Save(c, next);
            if (next.ParentId is not null)
            {
                RefreshAncestors(c, next.ParentId.Value);
            }
            return next;
        }).ConfigureAwait(false);
        if (notify && result is not null)
        {
            RaiseChanged();
        }

        return result;
    }

    /// <summary>
    /// Sets the Wi-Fi rule of several jobs in one step.
    /// </summary>
    /// <param name="ids">
    /// The jobs.
    /// </param>
    /// <param name="on">
    /// Whether they wait for Wi-Fi.
    /// </param>
    internal Task SetWifiOnlyAsync(IEnumerable<long> ids, bool on) => _writer.ExecuteAsync(c => SetWifiOnly(c, ids, on));

    private void SetWifiOnly(SqliteConnection c, IEnumerable<long> ids, bool on) => c.Execute(
        "UPDATE download_job SET wifi_only = @on, updated_at = @now WHERE wifi_only <> @on AND id IN (SELECT value FROM json_each(@ids))",
        ("@on", on), ("@now", Now), ("@ids", Sql.IdArray(ids)));

    /// <summary>
    /// Makes the unfinished downloads follow «Только по Wi-Fi» in one step: the rule of each, the wait of those it stops now and the end of the
    /// wait it lifts. A download of a subscription keeps to Wi-Fi whatever the switch says.
    /// </summary>
    /// <param name="on">
    /// The new value.
    /// </param>
    /// <param name="blocker">
    /// What keeps a download that needs Wi-Fi waiting now, or <see cref="DownloadReason.None"/>.
    /// </param>
    /// <returns>
    /// The jobs that wait from now on.
    /// </returns>
    internal async Task<IReadOnlyCollection<long>> FollowWifiRuleAsync(bool on, DownloadReason blocker)
    {
        await _writer.Ready.ConfigureAwait(false);
        var waiting = await _writer.ExecuteAsync(c =>
        {
            var stopped = new List<long>();
            var parents = new HashSet<long>();
            var jobs = c.Query($"SELECT {Columns} FROM download_job WHERE state IN ({Unfinished}) AND superseded = 0 AND {NotUpgrade} ORDER BY id", Map);
            foreach (var rule in jobs.GroupBy(job => on || job.Discography?.Subscription == true))
            {
                SetWifiOnly(c, rule.Select(job => job.Id), rule.Key);
                foreach (var job in rule)
                {
                    if (!rule.Key && job.Reason == DownloadReason.WifiRequired)
                        ApplyCore(c, job.Id, DownloadTrigger.NetworkBack, DownloadReason.None, null, quiet: true, parents);
                    else if (rule.Key && blocker != DownloadReason.None && job is { IsWorkItem: true, StagedFile: null,
                        State: DownloadState.Queued or DownloadState.Resolving or DownloadState.Downloading }
                        && ApplyCore(c, job.Id, DownloadTrigger.WaitForNetwork, blocker, null, quiet: true, parents) is { Accepted: true })
                        stopped.Add(job.Id);
                }
            }

            foreach (var parent in parents)
                RefreshAncestors(c, parent);
            return stopped;
        }).ConfigureAwait(false);
        RaiseChanged();
        return waiting;
    }

    /// <summary>
    /// Removes a job with its children from the list (the tracks stay in the library).
    /// </summary>
    /// <param name="ids">
    /// The root jobs to remove.
    /// </param>
    /// <returns>
    /// A task that completes when they are removed.
    /// </returns>
    public async Task RemoveAsync(IEnumerable<long> ids)
    {
        var list = ids.ToList();
        await _writer.ExecuteAsync(c =>
        {
            foreach (var id in list)
            {
                var parent = c.Scalar<long?>("SELECT parent_id FROM download_job WHERE id = @id", ("@id", id));
                c.Execute(
                    """
                    WITH RECURSIVE tree(id) AS (SELECT @id UNION ALL SELECT d.id FROM download_job d JOIN tree t ON d.parent_id = t.id)
                    DELETE FROM download_job WHERE id IN (SELECT id FROM tree)
                    """,
                    ("@id", id));
                if (parent is { } p)
                {
                    RefreshAncestors(c, p);
                }
            }
        }).ConfigureAwait(false);
        RaiseChanged();
    }

    /// <summary>
    /// Finds the track of an item that is already in the collection: same source and ID.
    /// </summary>
    /// <param name="provenanceId">
    /// «source:id» of the item.
    /// </param>
    /// <returns>
    /// The track, or <see langword="null"/>.
    /// </returns>
    public async Task<long?> FindImportedTrackAsync(string provenanceId)
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => FindImportedTrack(c, provenanceId)).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the album of a track, for «Открыть».
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <returns>
    /// The album (release), or <see langword="null"/>.
    /// </returns>
    public async Task<long?> ReleaseOfAsync(long trackId)
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Scalar<long?>("SELECT release_id FROM track WHERE id = @id", ("@id", trackId)))
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Finds the publication of a staged file in the journal of data safety.
    /// </summary>
    /// <param name="stagedFile">
    /// The file the job gave to the publication.
    /// </param>
    /// <returns>
    /// The last publication of the file, or <see langword="null"/>.
    /// </returns>
    public async Task<DownloadPublication?> FindPublicationAsync(string stagedFile)
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Query(
            """
            SELECT p.id, p.state, p.error_code,
                coalesce(p.edition_track_id, (SELECT tf.track_id FROM track_file tf WHERE tf.file_id = p.file_id ORDER BY tf.is_primary DESC, tf.track_id LIMIT 1))
            FROM publish_job p WHERE p.source_path = @path ORDER BY p.id DESC LIMIT 1
            """,
            r => new DownloadPublication(r.GetInt64(0), Enum.Parse<DataSafety.Publishing.PublishState>(r.GetString(1), ignoreCase: true),
                r.GetStringOrNull(2), r.GetInt64OrNull(3)),
            ("@path", stagedFile)).FirstOrDefault()).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <summary>
    /// Finds the published files with the given content.
    /// </summary>
    /// <param name="sha256">
    /// SHA-256 of the content.
    /// </param>
    /// <returns>
    /// Their paths; whether the files are there now is not checked.
    /// </returns>
    public async Task<IReadOnlyList<string>> FindPublishedFilesAsync(string sha256)
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Query(
            $"SELECT f.path FROM file f WHERE {PublishJournal.Holds} ORDER BY f.id", r => r.GetString(0), ("@s", sha256))).ConfigureAwait(false);
    }

    /// <summary>
    /// Retries what is missing under a parent («Повторить альбом»): failed tracks are queued again, a cancelled track gets a new
    /// attempt while its row stays cancelled as history, imported tracks are left alone, and cancelled parents follow their
    /// tracks again.
    /// </summary>
    /// <param name="rootId">
    /// The album, link or discography.
    /// </param>
    /// <returns>
    /// The number of tracks queued again.
    /// </returns>
    public async Task<int> RetryMissingAsync(long rootId)
    {
        var count = await _writer.ExecuteAsync(c =>
        {
            // «Повторить» is a press of the owner: the rest of a nightly find goes on in the ordinary queue.
            TakeOver(c, rootId);
            var tree = Tree(c, rootId);
            var now = _time.GetUtcNow();
            foreach (var parent in tree.Where(j => j.Kind != DownloadKind.Track && j.State == DownloadState.Cancelled))
            {
                // A parent's state is the sum of its tracks; the owner's cancel kept it cancelled, the retry lets it follow them again.
                Save(c, parent with { State = DownloadState.Queued, Reason = DownloadReason.None, StopKind = StopKind.None, FinishedAt = null, UpdatedAt = now });
            }

            var retried = 0;
            var parents = new HashSet<long>();
            foreach (var track in DownloadAggregation.MissingOf(tree.Where(j => j.Kind == DownloadKind.Track)))
            {
                if (track.State == DownloadState.Failed)
                {
                    retried += ApplyCore(c, track.Id, DownloadTrigger.RetryChild, DownloadReason.None, null, quiet: true, parents) is { Accepted: true } ? 1 : 0;
                }
                else
                {
                    InsertAttempt(c, track);
                    retried++;
                }
            }

            foreach (var parent in tree.Where(j => j.Kind != DownloadKind.Track).Reverse())
            {
                RefreshAncestors(c, parent.Id);
            }

            return retried;
        }).ConfigureAwait(false);
        RaiseChanged();
        return count;
    }

    public async Task<IReadOnlyCollection<string>> GetUnfinishedVersionsAsync(CancellationToken cancellationToken)
    {
        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(
            c => c.Query(
                // A failed download may be repeated by the owner with its version; a failed upgrade only while the pilot still has it.
                """
                SELECT DISTINCT engine_version FROM download_job WHERE engine_version IS NOT NULL AND state NOT IN ('imported', 'cancelled')
                    AND NOT (state = 'failed' AND swap_kind IS 'upgrade'
                        AND NOT EXISTS (SELECT 1 FROM upgrade_pilot_track p WHERE p.job_id = download_job.id AND p.state = 'pending'))
                """,
                r => r.GetString(0)),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The name of a state in the database.
    /// </summary>
    /// <param name="state">
    /// The state.
    /// </param>
    /// <returns>
    /// For example <c>waiting_for_network</c>.
    /// </returns>
    public static string StateName(DownloadState state) => Snake(state.ToString());

    internal static long? FindImportedTrack(SqliteConnection c, string provenanceId) =>
        FindImportedTracks(c, [provenanceId]).TryGetValue(provenanceId, out var track) ? track : null;

    internal static Dictionary<string, long> FindImportedTracks(SqliteConnection c, IEnumerable<string> references)
    {
        static string Alias(string reference) => reference.Split(':', 2) switch
        {
            ["YouTubeMusic", var id] => "YouTube:" + id,
            ["YouTube", var id] => "YouTubeMusic:" + id,
            _ => reference,
        };

        var ids = references.SelectMany(id => new[] { id, Alias(id) }).Distinct().ToList();
        var rows = c.Query("""
            SELECT p.source_id,tf.track_id FROM provenance p
            JOIN file f ON f.id = p.file_id
            JOIN track_file tf ON tf.file_id = f.id
            JOIN track t ON t.id = tf.track_id
            WHERE p.source = 'download' AND p.source_id IN (SELECT value FROM json_each(@ids))
                AND f.publish_state = 'published' AND t.state = 'active'
            ORDER BY tf.is_primary DESC, tf.track_id
            """, r => (Source: r.GetString(0), Track: r.GetInt64(1)),
            ("@ids", JsonSerializer.Serialize(ids, Discography.DiscographyJson.Default.IReadOnlyListString)));
        var matches = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            matches.TryAdd(row.Source, row.Track);
            matches.TryAdd(Alias(row.Source), row.Track);
        }
        return matches;
    }

    /// <summary>
    /// Looks up the library playlist imported from this address, including alternate YouTube hosts.
    /// </summary>
    public Task<long?> ImportedPlaylistAsync(string url) => _writer.Database.ReadAsync(c =>
        PlaylistId(c, DownloadLinks.PlaylistKey(url)));

    private static long? PlaylistId(SqliteConnection c, string key)
    {
        if (c.Scalar<long?>("SELECT id FROM playlist WHERE source=@key", ("@key", key)) is { } id) return id;
        // An earlier import may still carry the originating host and share parameters.
        return c.Query("SELECT id,source FROM playlist WHERE kind='imported' AND source IS NOT NULL ORDER BY id",
                r => (Id: r.GetInt64(0), Url: r.GetString(1)))
            .Where(p => DownloadLinks.PlaylistKey(p.Url) == key).Select(p => (long?)p.Id).FirstOrDefault();
    }

    private long Now => _time.GetUtcNow().ToUnixTimeMilliseconds();

    private static long? ImportedItem(SqliteConnection c, DownloadRequest request, Discography.DiscographyEdition? parentEdition = null)
    {
        var item = request.Item;
        if (item.Discography is { Position: not null } job)
            return FindEditionTrack(c, job.TrackDetails, job.Edition ?? parentEdition, item.SourceId is { } sourceId ? item.Source + ":" + sourceId : null).TrackId ??
                (item.ExistingTrackId is { } known && c.Scalar<long>("""
                    SELECT EXISTS(SELECT 1 FROM track t JOIN track_file tf ON tf.track_id=t.id JOIN file f ON f.id=tf.file_id
                        WHERE t.id=@id AND t.state='active' AND f.publish_state='published')
                    """, ("@id", known)) != 0 ? known : null);
        long? importedTrack = null;
        if ((request.Kind == DownloadKind.Track || item.Link?.Type == LinkType.Track) && item.SourceId is { Length: > 0 })
        {
            importedTrack = FindImportedTrack(c, item.Source + ":" + item.SourceId);
        }

        if (item.Link?.Type == LinkType.Unknown && item.Url is { } url)
            importedTrack = c.Scalar<long?>("""
                SELECT tf.track_id FROM provenance p JOIN file f ON f.id=p.file_id JOIN track_file tf ON tf.file_id=f.id
                JOIN track t ON t.id=tf.track_id WHERE p.source='download' AND p.url=@url AND f.publish_state='published'
                AND t.state='active' ORDER BY tf.is_primary DESC LIMIT 1
                """, ("@url", url));
        return importedTrack;
    }

    private static string? ImportedTitle(SqliteConnection c, long track) =>
        c.Scalar<string>("SELECT coalesce(t.title_override,r.title) FROM track t JOIN recording r ON r.id=t.recording_id WHERE t.id=@id", ("@id", track));

    private long Insert(SqliteConnection c, DownloadRequest request, long? parentId, Discography.DiscographyEdition? parentEdition = null,
        DownloadRepairTarget? repair = null, DownloadReplacement? replacement = null)
    {
        var item = request.Item;
        var now = Now;
        var importedTrack = repair is null && replacement is null ? ImportedItem(c, request, parentEdition) : null;
        var title = importedTrack is { } existing ? ImportedTitle(c, existing) ?? item.Title : item.Title;
        var reason = importedTrack is null ? item.InitialReason : DownloadReason.AlreadyInCollection;
        if (reason == DownloadReason.AlreadyInCollection && importedTrack is null)
            reason = item.SourceId is not null || request.Candidates is { Count: > 0 } ? DownloadReason.None : DownloadReason.NoMatchingCopy;
        var state = reason switch
        {
            DownloadReason.None => DownloadState.Queued,
            DownloadReason.AlreadyInCollection => DownloadState.Imported,
            DownloadReason.SourceDisabled or DownloadReason.ChoiceRequired or DownloadReason.LowSpace => DownloadState.WaitingForUser,
            _ => DownloadState.Failed,
        };
        var id = c.Insert(
            """
            INSERT INTO download_job (parent_id, kind, target_ref, source, source_id, url, item_index, title, artist, album, state, reason,
                wifi_only, expected_duration_ms, expected_size, quality, track_id, stage_times, created_at, updated_at, finished_at, link_json,
                candidates_json, discography_json, target_recording_mbid, artwork_json, target_kind, target_track_id, expected_file_id, expected_sha256,
                swap_kind)
            VALUES (@parent, @kind, @target, @source, @sid, @url, @index, @title, @artist, @album, @state, @reason, @wifi, @duration,
                @size, @quality, @track, @stages, @now, @now, @finished, @link, @candidates, @discography, @mbid, @artwork, @target_kind,
                @target_track, @expected_file, @expected_sha, @swap_kind)
            """,
            ("@parent", parentId), ("@kind", KindName(importedTrack.HasValue ? DownloadKind.Track : request.Kind)), ("@target", repair?.ToString() ?? item.TargetRef), ("@source", item.Source),
            ("@sid", item.SourceId), ("@url", item.Url), ("@index", item.Index), ("@title", title), ("@artist", item.Artist),
            ("@album", item.Album), ("@state", StateName(state)),
            ("@reason", reason == DownloadReason.None ? null : Snake(reason.ToString())),
            ("@wifi", request.WifiOnly), ("@duration", item.ExpectedDurationMs), ("@size", item.ExpectedSize), ("@quality", item.Quality),
            ("@track", importedTrack ?? replacement?.TrackId), ("@stages", JsonSerializer.Serialize(new Dictionary<string, long> { [StateName(state)] = now }, DownloadJson.Default.DictionaryStringInt64)),
            ("@now", now), ("@finished", state is DownloadState.Imported or DownloadState.Failed ? now : null), ("@link", LinkJson(item.Link)),
            ("@candidates", request.Candidates is { Count: > 0 } offered ? DownloadCandidates.Write(offered) : null),
            ("@mbid", item.TargetRecordingMbid ?? item.Discography?.TrackDetails?.RecordingMbid), ("@discography", DiscographyJsonOf(item.Discography)),
            ("@artwork", ArtworkJson(item.Artwork)),
            ("@target_kind", replacement is null ? "new_track" : "replacement"), ("@target_track", replacement?.TrackId),
            ("@expected_file", replacement?.Expected.FileId), ("@expected_sha", replacement?.Expected.Sha256),
            ("@swap_kind", replacement is null ? null : DownloadReplacement.KindName(replacement.SwapKind)));
        SaveCover(c, id, item.Cover);
        SaveRecommendation(c, id, request.Recommendation);
        if (parentId is { } parent && importedTrack is { } track && item.Index is { } index)
            IncludeInPlaylist(c, parent, index, track);
        foreach (var child in request.Children ?? [])
        {
            Insert(c, child with { WifiOnly = request.WifiOnly || child.WifiOnly }, id, item.Discography?.Edition);
        }

        if (request.Children is { Count: > 0 })
        {
            RefreshAncestors(c, id);
        }

        return id;
    }

    internal Task<bool> HasDownloadCoverAsync(string? releaseKey, string? mbid, CancellationToken token) =>
        releaseKey is null && mbid is null ? Task.FromResult(false) : _writer.Database.ReadAsync(c => c.Scalar<long>(
            """
            SELECT EXISTS(
                SELECT 1 FROM release r JOIN cover_origin o ON o.release_id=r.id AND o.artwork_id=r.artwork_id
                WHERE o.available=1 AND r.download_cover_repair IS NOT r.artwork_id AND (
                    (@mbid IS NOT NULL AND r.mbid=@mbid AND o.provider='caa')
                    OR (@mbid IS NULL AND r.download_source_key=@key AND o.provider IN ('download-release','caa'))))
            """, ("@key", releaseKey), ("@mbid", mbid)) != 0, token);

    internal Task<byte[]?> PinnedCoverAsync(long jobId, string albumId, CancellationToken token) =>
        _writer.Database.ReadAsync(c => c.Scalar<byte[]>(
            "SELECT bytes FROM download_cover WHERE job_id=@job AND album_id=@album",
            ("@job", jobId), ("@album", albumId)), token);

    internal Task ReleasePinnedCoverAsync(long jobId) => _writer.ExecuteAsync(c => c.Execute(
        """
        UPDATE download_cover SET bytes=NULL WHERE job_id=@job AND EXISTS (
            SELECT 1 FROM download_job WHERE id=@job AND state='imported')
        """, ("@job", jobId)));

    // The same download may be asked for from several lists: the first recommendation that led to it is remembered.
    private static void SaveRecommendation(SqliteConnection connection, long id, RecommendedDownload? recommendation)
    {
        if (recommendation is not null)
            connection.Execute("UPDATE download_job SET exposure_id=@exposure, source_count=@count WHERE id=@id AND exposure_id IS NULL",
                ("@exposure", recommendation.ExposureId), ("@count", recommendation.SourceCount), ("@id", id));
    }

    private static void SaveCover(SqliteConnection connection, long id, Metadata.CoverArt.DownloadCoverReference? cover)
    {
        if (cover is null)
            return;
        connection.Execute(
            """
            INSERT INTO download_cover (job_id, album_id, url, tracks, bytes, requested_size) VALUES (@id,@album,@url,@tracks,@bytes,@size)
            ON CONFLICT (job_id) DO UPDATE SET url=coalesce(excluded.url,download_cover.url), tracks=excluded.tracks,
                bytes=coalesce(download_cover.bytes,excluded.bytes),
                requested_size=coalesce(download_cover.requested_size,excluded.requested_size)
            WHERE excluded.album_id=download_cover.album_id
            """, ("@id", id), ("@album", cover.AlbumId), ("@url", cover.Url),
            ("@tracks", JsonSerializer.Serialize(cover.Tracks, Discography.DiscographyJson.Default.IReadOnlyListAlbumCopyTrack)),
            ("@bytes", cover.Bytes), ("@size", cover.RequestedSize));
    }

    private static List<DownloadJob> Tree(SqliteConnection c, long rootId)
    {
        return c.Query(
            $"""
            WITH RECURSIVE tree(id, depth) AS (SELECT @id, 0 UNION ALL SELECT d.id, t.depth + 1 FROM download_job d JOIN tree t ON d.parent_id = t.id
                WHERE d.superseded = 0)
            SELECT {Columns} FROM download_job WHERE id IN (SELECT id FROM tree) ORDER BY (SELECT MIN(depth) FROM tree WHERE tree.id = download_job.id), id
            """,
            Map, ("@id", rootId));
    }

    private void InsertAttempt(SqliteConnection c, DownloadJob cancelled)
    {
        var now = Now;
        c.Execute("UPDATE download_job SET superseded = 1 WHERE id = @id", ("@id", cancelled.Id));
        c.Execute(
            """
            INSERT INTO download_job (parent_id, kind, target_ref, source, source_id, url, item_index, title, artist, album, state, wifi_only,
                candidate_ref, candidates_json, expected_duration_ms, expected_size, quality, stage_times, created_at, updated_at,
                link_json, discography_json, track_id, target_recording_mbid, target_kind, target_track_id, expected_file_id,
                expected_sha256, swap_kind, exposure_id, source_count, origin, artwork_json)
            SELECT parent_id, kind, target_ref, source, source_id, url, item_index, title, artist, album, 'queued', wifi_only,
                candidate_ref, candidates_json, expected_duration_ms, expected_size, quality, @stages, @now, @now,
                link_json, discography_json, @track, target_recording_mbid, target_kind, target_track_id, expected_file_id,
                expected_sha256, swap_kind, exposure_id, source_count, origin, artwork_json
            FROM download_job WHERE id = @id
            """,
            ("@stages", JsonSerializer.Serialize(new Dictionary<string, long> { [StateName(DownloadState.Queued)] = now }, DownloadJson.Default.DictionaryStringInt64)),
            ("@now", now), ("@track", cancelled.Replacement?.TrackId), ("@id", cancelled.Id));
    }

    private DownloadTransition? ApplyCore(SqliteConnection c, long id, DownloadTrigger trigger, DownloadReason reason,
        Func<DownloadJob, DownloadJob>? update, bool quiet = false, HashSet<long>? parents = null)
    {
        if (Load(c, id) is not { } job)
        {
            return null;
        }

        var transition = DownloadStateMachine.Apply(job, trigger, reason, _time.GetUtcNow());
        if (!transition.Accepted)
        {
            if (!quiet)
            {
                _logger.LogWarning("{Code} Job {Job}: {Trigger} is not allowed in {State}.", DownloadStateMachine.RejectedCode, id, trigger, job.State);
            }

            return transition;
        }

        var next = transition.Job;
        if (update is not null)
        {
            var changed = update(next);
            next = changed with { State = next.State, Reason = next.Reason, StopKind = next.StopKind, FinishedAt = next.FinishedAt };
        }

        if (trigger == DownloadTrigger.AlreadyImported && next.TrackId is { } existing)
            next = next with { Title = ImportedTitle(c, existing) ?? next.Title };

        if (trigger == DownloadTrigger.Verified)
        {
            next = next with { Verified = true };
        }

        next = Normalize(next with
        {
            StageTimes = Stamp(next.StageTimes, next.State,
                resetIndexRetry: trigger is DownloadTrigger.Retry or DownloadTrigger.RetryChild or DownloadTrigger.Chosen),
        });
        Save(c, next);
        // A candidate that ends without its file never leaves a journal row the startup reconciliation could still switch.
        if (next.State is DownloadState.Cancelled or DownloadState.Failed && next.IsReplacement)
            FileSwapService.CancelRepair(c, next.Id);
        (long, long)? adopted = null;
        if (next.State == DownloadState.Imported && next.TrackId is { } track)
        {
            if (trigger == DownloadTrigger.Published)
                c.Execute("""
                    UPDATE file_analysis SET target_mbid=(SELECT target_recording_mbid FROM download_job WHERE id=@job),
                      lookup_requested=1,acoustid_state='none',retry_at=0
                    WHERE file_id=coalesce((SELECT new_file_id FROM file_swap WHERE download_job_id=@job),
                        (SELECT file_id FROM publish_job WHERE id=@publication),
                        (SELECT file_id FROM v_track_playable_file WHERE track_id=@track))
                      AND (SELECT target_recording_mbid FROM download_job WHERE id=@job) IS NOT NULL
                    """, ("@job", next.Id), ("@track", track), ("@publication", next.PublishJobId));
            if (next.ParentId is { } list && next.ItemIndex is { } index)
                IncludeInPlaylist(c, list, index, track);
            if (NetworkTracks.NetworkTrackAdoption.Adopt(c, next.ProvenanceId, track, Now) is { } number)
                adopted = (number, track);
            if (trigger == DownloadTrigger.Published)
            {
                WriteProvenance(c, next, next.PublishJobId);
                Upgrades.DownloadLatency.Record(c, next, Now);
                Recommendations.Evaluation.ExposureLog.Downloaded(c, next.Id, track, _time.GetUtcNow().ToUnixTimeMilliseconds());
            }
        }
        // A change of many tracks reads their album once, after the last of them.
        if (next.ParentId is { } parent && parents?.Add(parent) is null)
        {
            RefreshAncestors(c, parent);
        }

        return transition with { Job = next, Adopted = adopted };
    }

    // The origin of a published file: the format, the page, the account of an upload.
    private static void WriteProvenance(SqliteConnection c, DownloadJob next, long? publication)
    {
        if (next.Link is { } metadata)
            c.Execute("""
                UPDATE provenance SET original_format=@format, original_codec=@codec, original_bitrate=@abr,
                    officiality=@official, engine_version=@engine,
                    verification_json=CASE WHEN @page IS NULL AND @release IS NULL
                        THEN json_set(coalesce(verification_json,'{}'),'$.quality',@quality)
                        ELSE json_set(coalesce(verification_json,'{}'),'$.quality',@quality,'$.releaseId',@release,'$.sourcePage',@page) END
                WHERE source='download' AND source_id=@sid AND file_id=(SELECT file_id FROM publish_job WHERE id=@publication)
                """, ("@format", metadata.Container), ("@codec", next.Quality?.Split(' ')[0]), ("@abr", metadata.Bitrate), ("@quality", next.Quality),
                ("@official", metadata.Officiality), ("@release", metadata.ReleaseId ?? (next.Source == SourceIds.Bandcamp ? next.SourceId : null)),
                ("@page", metadata.SourcePage), ("@engine", next.EngineVersion), ("@sid", next.ProvenanceId), ("@publication", publication));
        // The page of a Bandcamp track does not give this ID, and a link to the track needs it.
        if (next.Source == SourceIds.Bandcamp && next.Link?.BandId is { } band)
            c.Execute("""
                UPDATE provenance SET verification_json=json_set(coalesce(verification_json,'{}'),'$.bandId',@band)
                WHERE source='download' AND source_id=@sid AND file_id=(SELECT file_id FROM publish_job WHERE id=@publication)
                """, ("@band", band), ("@sid", next.ProvenanceId), ("@publication", publication));
        if (next.Link?.Isrc is { } isrc)
            c.Execute("""
                UPDATE provenance SET verification_json=json_set(coalesce(verification_json,'{}'),'$.isrc',@isrc)
                WHERE source='download' AND source_id=@sid AND file_id=(SELECT file_id FROM publish_job WHERE id=@publication)
                """, ("@isrc", isrc), ("@sid", next.ProvenanceId), ("@publication", publication));
        // The account that uploaded the file and the way it came («поток»), for «О треке» (SoundCloud).
        if (next.Link is { } upload && (upload.Account is not null || upload.Delivery is not null))
            c.Execute("""
                UPDATE provenance SET verification_json=json_set(coalesce(verification_json,'{}'),'$.account',@account,'$.delivery',@delivery)
                WHERE source='download' AND source_id=@sid AND file_id=(SELECT file_id FROM publish_job WHERE id=@publication)
                """, ("@account", upload.Account), ("@delivery", upload.Delivery), ("@sid", next.ProvenanceId), ("@publication", publication));
    }

    private void IncludeInPlaylist(SqliteConnection c, long parent, int index, long track)
    {
        if (Load(c, parent) is not { Link.Type: LinkType.Playlist, Url: { } url }
            || PlaylistId(c, DownloadLinks.PlaylistKey(url)) is not { } list || c.Scalar<long>(
                "SELECT COUNT(*) FROM playlist_item WHERE playlist_id=@list AND track_id=@track", ("@list", list), ("@track", track)) > 0)
            return;
        // A later track may have finished first. Open a position before it, preserving the unique position constraint.
        var position = c.Scalar<int?>("""
            SELECT min(p.pos) FROM download_job j JOIN playlist_item p ON p.track_id=j.track_id
            WHERE j.parent_id=@parent AND j.item_index>@index AND p.playlist_id=@list
            """, ("@parent", parent), ("@index", index), ("@list", list))
            ?? c.Scalar<int>("SELECT coalesce(max(pos)+1,0) FROM playlist_item WHERE playlist_id=@list", ("@list", list));
        c.Execute("UPDATE playlist_item SET pos=-pos-1 WHERE playlist_id=@list AND pos>=@pos", ("@list", list), ("@pos", position));
        c.Execute("UPDATE playlist_item SET pos=-pos WHERE playlist_id=@list AND pos<0", ("@list", list));
        c.Execute("INSERT INTO playlist_item(playlist_id,pos,track_id,added_at) VALUES(@list,@pos,@track,@now)",
            ("@list", list), ("@pos", position), ("@track", track), ("@now", Now));
        // It arrives long after the owner asked for it, so it is no later word than what they made of the list on another device meanwhile.
        SyncChanges.KeepPlaylistTime(c, list, () => c.Execute("UPDATE playlist SET modified_at=@now WHERE id=@list", ("@list", list), ("@now", Now)));
    }

    private static DownloadJob Normalize(DownloadJob job)
    {
        // The check and the half-done move belong to a staged file: without one there is nothing verified and nothing to move.
        return job.StagedFile is null ? job with { Verified = false, StagedFrom = null } : job;
    }

    private const string IndexRetryStage = "container_index_retry";

    private string Stamp(string? stages, DownloadState state, bool resetIndexRetry = false)
    {
        var map = ReadStages(stages);
        if (resetIndexRetry) map.Remove(IndexRetryStage);
        map[StateName(state)] = Now;
        return JsonSerializer.Serialize(map, DownloadJson.Default.DictionaryStringInt64);
    }

    private static Dictionary<string, long> ReadStages(string? stages) => string.IsNullOrEmpty(stages)
        ? []
        : JsonSerializer.Deserialize(stages, DownloadJson.Default.DictionaryStringInt64) ?? [];

    /// <summary>
    /// A parent shows what its children do: the state is written in the same transaction as the change of a child.
    /// </summary>
    private void RefreshAncestors(SqliteConnection c, long id)
    {
        long? current = id;
        while (current is { } parentId && Load(c, parentId) is { } parent)
        {
            // Only what a parent is told by: a playlist of a thousand tracks is read here after each step of each of them.
            var children = c.Query("""
                SELECT kind, state, reason, stop_kind, bytes_done, coalesce(json_extract(discography_json, '$.handled'), 0)
                FROM download_job WHERE parent_id = @p AND superseded = 0 ORDER BY id
                """, r => new DownloadJob
            {
                Kind = Parse<DownloadKind>(r.GetString(0)),
                State = Parse<DownloadState>(r.GetString(1)),
                Reason = r.GetStringOrNull(2) is { } childReason ? Parse<DownloadReason>(childReason) : DownloadReason.None,
                StopKind = r.GetStringOrNull(3) is { } childStop ? Parse<StopKind>(childStop) : StopKind.None,
                BytesDone = r.GetInt64(4),
                Discography = r.GetBoolean(5) ? new Discography.DiscographyJob(Handled: true) : null,
            }, ("@p", parentId));
            var (state, reason, stop) = DownloadAggregation.StateOf(parent, children);
            // A parent the owner cancelled stays cancelled, also while its tracks are being cancelled one by one and when some of
            // them are in the library; only «Повторить» (RetryChild on the parent itself) brings it back.
            if (parent.State == DownloadState.Cancelled || parent is { State: DownloadState.WaitingForUser, Discography.Candidates.Count: > 0, Reason: DownloadReason.ChoiceRequired }
                && children.All(c => c.IsFinished))
            {
                state = parent.State;
                reason = parent.Reason;
                stop = parent.StopKind;
            }

            var metadata = parent.Link;
            if (metadata is { Total: not null })
                metadata = metadata with { Total = children.Count, Available = children.Count(c =>
                    c.Reason != DownloadReason.Unavailable && !DownloadActions.IsFinalReason(c.Reason)) };
            var bytesDone = children.Sum(ch => ch.BytesDone);
            if (state != parent.State || reason != parent.Reason || stop != parent.StopKind || bytesDone != parent.BytesDone || metadata != parent.Link)
            {
                var finished = state is DownloadState.Imported or DownloadState.Cancelled or DownloadState.Failed;
                Save(c, parent with
                {
                    State = state,
                    Reason = reason,
                    StopKind = stop,
                    Link = metadata,
                    BytesDone = bytesDone,
                    UpdatedAt = _time.GetUtcNow(),
                    FinishedAt = finished ? parent.FinishedAt ?? _time.GetUtcNow() : null,
                    StageTimes = state != parent.State ? Stamp(parent.StageTimes, state) : parent.StageTimes,
                });
                if (state == DownloadState.Imported && state != parent.State)
                    Recommendations.Editions.EditionStore.Imported(c, parentId);
            }

            current = parent.ParentId;
        }
    }

    private static DownloadJob? Load(SqliteConnection c, long id)
    {
        return c.Query($"SELECT {Columns} FROM download_job WHERE id = @id", Map, ("@id", id)).FirstOrDefault();
    }

    private static void Save(SqliteConnection c, DownloadJob job)
    {
        c.Execute(
            """
            UPDATE download_job SET kind = @kind, source = @source, source_id = @sid, url = @url, title = @title, artist = @artist, album = @album, state = @state,
                reason = @reason, stop_kind = @stop, attempt = @attempt, bytes_done = @done, bytes_total = @total, speed = @speed,
                format_id = @format, quality = @quality, engine_version = @engine, staging_path = @staging, staged_file = @staged,
                publish_job_id = @publish, track_id = @track, wifi_only = @wifi, candidate_ref = @candidate,
                candidates_json = @candidates, expected_duration_ms = @duration, expected_size = @size, error_detail = @detail,
                stage_times = @stages, updated_at = @updated, finished_at = @finished, staged_from = @from, verified = @verified, link_json = @link,
                discography_json = @discography, artwork_json=@artwork
            WHERE id = @id
            """,
            ("@kind", KindName(job.Kind)), ("@source", job.Source), ("@sid", job.SourceId), ("@url", job.Url), ("@title", job.Title), ("@artist", job.Artist), ("@album", job.Album),
            ("@state", StateName(job.State)), ("@reason", job.Reason == DownloadReason.None ? null : Snake(job.Reason.ToString())),
            ("@stop", job.StopKind == StopKind.None ? null : Snake(job.StopKind.ToString())), ("@attempt", job.Attempt),
            ("@done", job.BytesDone), ("@total", job.BytesTotal), ("@speed", job.Speed), ("@format", job.FormatId),
            ("@quality", job.Quality), ("@engine", job.EngineVersion), ("@staging", job.StagingPath), ("@staged", job.StagedFile),
            ("@publish", job.PublishJobId), ("@track", job.TrackId), ("@wifi", job.WifiOnly), ("@candidate", job.CandidateRef),
            ("@candidates", job.CandidatesJson), ("@duration", job.ExpectedDurationMs), ("@size", job.ExpectedSize),
            ("@detail", job.ErrorDetail), ("@stages", job.StageTimes), ("@updated", job.UpdatedAt.ToUnixTimeMilliseconds()),
            ("@finished", job.FinishedAt?.ToUnixTimeMilliseconds()), ("@from", job.StagedFrom), ("@verified", job.Verified), ("@link", LinkJson(job.Link)),
            ("@discography", DiscographyJsonOf(job.Discography)), ("@artwork", ArtworkJson(job.Artwork)), ("@id", job.Id));
    }

    private static string? LinkJson(LinkMetadata? info) => info is null ? null : JsonSerializer.Serialize(info, DownloadJson.Default.LinkMetadata);

    private static string? ArtworkJson(DownloadArtwork? artwork) =>
        artwork is null ? null : JsonSerializer.Serialize(artwork, DownloadJson.Default.DownloadArtwork);

    internal static LinkMetadata? ReadLink(string? json) =>
        json is null ? null : JsonSerializer.Deserialize(json, DownloadJson.Default.LinkMetadata);

    internal static DownloadArtwork? ReadArtwork(string? json) =>
        json is null ? null : JsonSerializer.Deserialize(json, DownloadJson.Default.DownloadArtwork);

    private static DownloadJob Map(SqliteDataReader r)
    {
        return new DownloadJob
        {
            OtherRecording = r.GetBoolean(39),
            Artwork = ReadArtwork(r.GetStringOrNull(41)),
            CoverMissing = r.GetBoolean(42),
            Id = r.GetInt64(0),
            ParentId = r.GetInt64OrNull(1),
            Kind = Parse<DownloadKind>(r.GetString(2)),
            TargetRef = r.GetString(3),
            Source = r.GetStringOrNull(4),
            SourceId = r.GetStringOrNull(5),
            Url = r.GetStringOrNull(6),
            ItemIndex = r.GetInt32OrNull(7),
            Title = r.GetString(8),
            Artist = r.GetStringOrNull(9),
            Album = r.GetStringOrNull(10),
            State = Parse<DownloadState>(r.GetString(11)),
            Reason = r.GetStringOrNull(12) is { } reason ? Parse<DownloadReason>(reason) : DownloadReason.None,
            StopKind = r.GetStringOrNull(13) is { } stop ? Parse<StopKind>(stop) : StopKind.None,
            Attempt = r.GetInt32(14),
            BytesDone = r.GetInt64(15),
            BytesTotal = r.GetInt64OrNull(16),
            Speed = r.GetInt64OrNull(17),
            FormatId = r.GetStringOrNull(18),
            Quality = r.GetStringOrNull(19),
            EngineVersion = r.GetStringOrNull(20),
            StagingPath = r.GetStringOrNull(21),
            StagedFile = r.GetStringOrNull(22),
            PublishJobId = r.GetInt64OrNull(23),
            TrackId = r.GetInt64OrNull(24),
            WifiOnly = r.GetBoolean(25),
            CandidateRef = r.GetStringOrNull(26),
            CandidatesJson = r.GetStringOrNull(27),
            ExpectedDurationMs = r.GetInt64OrNull(28),
            ExpectedSize = r.GetInt64OrNull(29),
            ErrorDetail = r.GetStringOrNull(30),
            StageTimes = r.GetStringOrNull(31),
            CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(32)),
            UpdatedAt = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(33)),
            FinishedAt = r.GetInt64OrNull(34) is { } finished ? DateTimeOffset.FromUnixTimeMilliseconds(finished) : null,
            StagedFrom = r.GetStringOrNull(35),
            Verified = r.GetBoolean(36),
            Superseded = r.GetBoolean(37),
            Discography = ReadDiscography(r.GetStringOrNull(40)),
            Link = ReadLink(r.GetStringOrNull(38)),
            RepairCodec = r.GetStringOrNull(43),
            Replacement = r.GetInt64OrNull(44) is { } target && r.GetInt64OrNull(45) is { } expected && r.GetStringOrNull(46) is { } sha
                && r.GetStringOrNull(47) is { } swap
                ? new DownloadReplacement(target, new FileSwapVersion(expected, sha), DownloadReplacement.ParseKind(swap))
                : null,
            GrantEpoch = r.GetInt64OrNull(48),
            FromRecheck = r.GetStringOrNull(49) == RecheckOrigin,
            AutoReplace = r.GetBoolean(50),
        };
    }

    private static string KindName(DownloadKind kind) => Snake(kind.ToString());

    private static string Snake(string name)
    {
        var builder = new System.Text.StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            if (char.IsUpper(name[i]) && i > 0)
            {
                builder.Append('_');
            }

            builder.Append(char.ToLowerInvariant(name[i]));
        }

        return builder.ToString();
    }

    private static T Parse<T>(string snake) where T : struct, Enum
    {
        var pascal = string.Concat(snake.Split('_').Select(p => p.Length == 0 ? p : char.ToUpperInvariant(p[0]) + p[1..]));
        return Enum.Parse<T>(pascal);
    }
}

/// <summary>
/// A publication of a staged download in the journal of data safety.
/// </summary>
/// <param name="Id">
/// The journal row.
/// </param>
/// <param name="State">
/// Its state.
/// </param>
/// <param name="ErrorCode">
/// The error of a failed publication.
/// </param>
/// <param name="TrackId">
/// The track of a published file.
/// </param>
public sealed record DownloadPublication(long Id, DataSafety.Publishing.PublishState State, string? ErrorCode, long? TrackId);
