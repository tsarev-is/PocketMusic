using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;

namespace PocketMusic.Core.Upgrades;

/// <summary>
/// The search of the album track of a clip in YouTube Music: the artist and the title go out, nothing else.
/// </summary>
public interface IUpgradeSearch
{
    /// <summary>
    /// Looks for copies.
    /// </summary>
    /// <param name="query">
    /// The artist and the title.
    /// </param>
    /// <param name="intent">
    /// The permission of the request.
    /// </param>
    /// <param name="token">
    /// Stops the request.
    /// </param>
    /// <returns>
    /// The tracks found.
    /// </returns>
    Task<IReadOnlyList<RawResult>> FindAsync(string query, OutboundIntent intent, CancellationToken token);
}

/// <summary>
/// The search over the YouTube Music source.
/// </summary>
public sealed class YouTubeUpgradeSearch(Sources.YouTube.YouTubeMusicSearch search) : IUpgradeSearch
{
    /// <inheritdoc />
    public Task<IReadOnlyList<RawResult>> FindAsync(string query, OutboundIntent intent, CancellationToken token) => search.FindCopiesAsync(query, intent, token);
}

/// <summary>
/// The work of the pilot: one track of the confirmed list after another, one step at a time, inside the limits of the day.
/// </summary>
public sealed class UpgradePilotWork(LibraryDbWriter writer, UpgradePilot pilot, UpgradeBudget budget, UpgradeSteps steps, IUpgradeConditions conditions,
    ExternalServices services, IUpgradeSearch search, IUpgradeProbe probe, BetterCopySearch copies, ReplacementRejections rejections,
    DownloadJobStore jobs, DownloadRunner runner, DownloadCoordinator downloads, IDownloadFiles files, IAppDirectories directories, TimeProvider time,
    CopyCheckEvidence evidence, ILogger<UpgradePilotWork> logger)
{
    /// <summary>
    /// The wait for conditions the system job does not know: heat, access, space.
    /// </summary>
    internal static readonly TimeSpan ConditionsRetry = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The wait for more downloads of the owner to measure the base time on.
    /// </summary>
    internal static readonly TimeSpan BaselineRetry = TimeSpan.FromHours(6);

    /// <summary>
    /// The pause of the whole pilot after the source limited the rate or blocked the requests.
    /// </summary>
    internal static readonly TimeSpan BlockedPause = TimeSpan.FromHours(24);

    /// <summary>
    /// The time after the first temporary failure of a track on a route in which it is tried again.
    /// </summary>
    internal static readonly TimeSpan FailureWindow = TimeSpan.FromDays(7);

    private const string Source = "YouTubeMusic";

    private readonly SemaphoreSlim _running = new(1, 1);

    private enum Step
    {
        Next,
        Tomorrow,
        Wait,
    }

    private sealed record Item(UpgradeItemKey Key, long ExpectedFile, long? Job, int Attempts, long? FirstFailure);

    private sealed record Choice(CopyCandidate Candidate, DownloadRequest Request, ProbedStream Stream);

    /// <summary>
    /// Works through the list until it is done or something stands in the way.
    /// </summary>
    /// <param name="token">
    /// Stops the work: the system ended the job.
    /// </param>
    /// <returns>
    /// When to come back, or <see langword="null"/> when there is nothing to come back for.
    /// </returns>
    public async Task<TimeSpan?> RunAsync(CancellationToken token)
    {
        if (!await _running.WaitAsync(TimeSpan.Zero, token).ConfigureAwait(false))
            return ConditionsRetry;
        try
        {
            return await WorkAsync(token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            // Something unforeseen (the database is busy, a file could not be read): the job comes back, the pilot does not stand still
            // until the next start of the app.
            logger.LogError(exception, "The pilot of the upgrades broke off; it goes on later.");
            return ConditionsRetry;
        }
        finally
        {
            _running.Release();
            pilot.RaiseChanged();
        }
    }

    private async Task<TimeSpan?> WorkAsync(CancellationToken token)
    {
        // Without the calibration of the copy check no copy is applied by itself: the pilot would spend traffic and measure nothing.
        if (!evidence.Calibrated)
            return null;
        var interrupted = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            // Each track goes out under a permission of its own: the number is read again, and the journal shows the track's search, look and
            // download as one entry.
            if (await services.QualityUpgrades.StartAsync(downloads.OwnWifiOnly(Source), token, tariffFree: true)
                .ConfigureAwait(false) is not { } intent)
                return null;
            var row = await writer.Database.ReadAsync(PilotRow.Read, token).ConfigureAwait(false);
            if (row is null or { FinishedAt: not null })
                return null;
            if (row.BaselineAt is null && !await MeasureAsync().ConfigureAwait(false))
                return BaselineRetry;
            var now = Now;
            if (row.PausedUntil is { } paused && paused > now)
                return TimeSpan.FromMilliseconds(paused - now);
            if (conditions.Blocker != UpgradeBlocker.None)
                return ConditionsRetry;

            var day = await budget.TodayAsync(token).ConfigureAwait(false);
            if (day.Bytes >= UpgradeLimits.Pilot.Bytes)
                return budget.UntilTomorrow;
            var (item, due) = await NextAsync(now, onlyStarted: day.Tracks >= UpgradeLimits.Pilot.Tracks, token).ConfigureAwait(false);
            if (item is null)
            {
                if (due is null)
                {
                    await FinishAsync().ConfigureAwait(false);
                    return null;
                }

                return due > now ? TimeSpan.FromMilliseconds(due.Value - now) : budget.UntilTomorrow;
            }

            await WaitForOwnerAsync(token).ConfigureAwait(false);
            Step step;
            try
            {
                step = await ProcessAsync(item, intent, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                // The consent was withdrawn, the day is spent, or the phone left the charger: the next turn of the loop tells which. A step
                // that keeps breaking off for another reason does not send the same requests again and again.
                if (++interrupted >= 3)
                    return ConditionsRetry;
                continue;
            }
            catch (OutboundServiceDisabledException)
            {
                // YouTube Music is switched off in the settings: the pilot waits until it is on again.
                return BaselineRetry;
            }
            catch (OutboundWifiRequiredException)
            {
                return ConditionsRetry;
            }

            interrupted = 0;
            pilot.RaiseChanged();
            if (step == Step.Tomorrow)
                return budget.UntilTomorrow;
            if (step == Step.Wait)
                return ConditionsRetry;
        }
    }

    private long Now => time.GetUtcNow().ToUnixTimeMilliseconds();

    // The base time of the owner's downloads is fixed before the first request and never changes after it.
    private async Task<bool> MeasureAsync()
    {
        var now = Now;
        var measured = await writer.ExecuteAsync(c =>
        {
            var samples = DownloadLatency.Read(c, 0, now);
            if (samples.Count < UpgradePilot.LeastSamples)
                return (long?)null;
            var p95 = DownloadLatency.P95(samples);
            c.Execute("UPDATE upgrade_pilot SET baseline_p95_ms = @p95, baseline_samples = @count, baseline_at = @now WHERE id = 1 AND baseline_at IS NULL",
                ("@p95", p95), ("@count", samples.Count), ("@now", now));
            return p95;
        }).ConfigureAwait(false);
        if (measured is { } value)
            logger.LogInformation("The pilot of the upgrades starts: the base time to the first playable copy is {P95} ms.", value);
        return measured is not null;
    }

    private Task<(Item? Item, long? Due)> NextAsync(long now, bool onlyStarted, CancellationToken token) => writer.Database.ReadAsync<(Item?, long?)>(c =>
    {
        var pending = c.Query(
            """
            SELECT track_id, route, expected_file_id, job_id, attempts, first_failure_at, charged, coalesce(next_at, 0)
            FROM upgrade_pilot_track WHERE state = 'pending' ORDER BY charged DESC, job_id IS NULL, position
            """,
            r => (Item: new Item(new UpgradeItemKey(r.GetInt64(0), UpgradeRoutes.Parse(r.GetString(1))), r.GetInt64(2), r.GetInt64OrNull(3),
                r.GetInt32(4), r.GetInt64OrNull(5)), Started: r.GetBoolean(6), Due: r.GetInt64(7)));
        if (pending.Count == 0)
            return (null, null);
        var open = pending.Where(row => row.Started || !onlyStarted).ToList();
        return (open.FirstOrDefault(row => row.Due <= now).Item, open.Count == 0 ? now : open.Min(row => row.Due));
    }, token);

    private async Task WaitForOwnerAsync(CancellationToken token)
    {
        while (true)
        {
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged() => changed.TrySetResult();
            jobs.Changed += OnChanged;
            try
            {
                if (!await jobs.HasOwnerWorkAsync(token).ConfigureAwait(false))
                    return;
                await changed.Task.WaitAsync(token).ConfigureAwait(false);
            }
            finally
            {
                jobs.Changed -= OnChanged;
            }
        }
    }

    private async Task<Step> ProcessAsync(Item item, OutboundIntent intent, CancellationToken token)
    {
        try
        {
            if (item.Job is { } started)
            {
                return await jobs.GetAsync(started).ConfigureAwait(false) is { IsFinished: false } job
                    ? await DownloadAsync(item, job, intent, token).ConfigureAwait(false)
                    : await SettleAsync(item, started, null).ConfigureAwait(false);
            }

            CheckWindow(item);
            var track = await writer.Database.ReadAsync(c => Check(c, item), token).ConfigureAwait(false);
            if (track.Facts.Sha256 is null)
            {
                // The scanner has not hashed the file yet: the version of the file cannot be confirmed, so nothing is asked for now.
                await DeferAsync(item).ConfigureAwait(false);
                return Step.Next;
            }

            await StateAsync(item.Key.TrackId, "searching", null).ConfigureAwait(false);
            var choice = item.Key.Route == UpgradeRoute.Album
                ? await FindAlbumTrackAsync(item, track, intent, token).ConfigureAwait(false)
                : await FindStreamAsync(item, track, intent, token).ConfigureAwait(false);
            if (choice is null)
            {
                await EndAsync(item.Key, "done", "none_better", "none_better").ConfigureAwait(false);
                return Step.Next;
            }

            return await QueueAsync(item, track, choice, intent).ConfigureAwait(false) is { } queued
                ? await DownloadAsync(item, queued, intent, token).ConfigureAwait(false)
                : Step.Next;
        }
        catch (LeftException exception)
        {
            // Nothing is asked for a track that needs nothing: it leaves the list and the counts of the route.
            if (await CurrentJobAsync(item).ConfigureAwait(false) is { IsFinished: false } job)
                await downloads.WithdrawUpgradeAsync(job.Id).ConfigureAwait(false);
            await EndAsync(item.Key, exception.State, exception.Outcome, exception.Known).ConfigureAwait(false);
            return Step.Next;
        }
        catch (UpgradeProbeException exception)
        {
            return await FailedAsync(item, null, exception.RateLimited ? Failure.RateLimit : Failure.Temporary, exception.RetryAfter).ConfigureAwait(false);
        }
        catch (SourceSearchException exception)
        {
            if (exception.Failure == SourceFailure.Disabled)
                throw new OutboundServiceDisabledException();
            return await FailedAsync(item, null, RateLimited(exception) ? Failure.RateLimit : Failure.Temporary,
                SourceRateLimitException.Find(exception)?.RetryAfter).ConfigureAwait(false);
        }
        catch (StepRefusedException)
        {
            return conditions.Blocker != UpgradeBlocker.None ? Step.Wait : Step.Tomorrow;
        }
    }

    // The track as the list confirmed it, below the target and free for the route; otherwise it leaves the list.
    private static UpgradeTrack Check(SqliteConnection c, Item item)
    {
        var track = UpgradeTrack.Read(c, item.Key.TrackId);
        if (track is null)
            throw new LeftException("gone");
        if (track.Facts.FileId != item.ExpectedFile)
            throw new LeftException("changed");
        if (track.State == UpgradeTrackState.Reached)
            throw new LeftException("reached") { Known = "reached" };
        if (track.State == UpgradeTrackState.Undetermined)
            throw new LeftException("undetermined") { Known = "undetermined" };
        return track.Routes.Contains(item.Key.Route) ? track : throw new LeftException("held");
    }

    // A route that kept failing for a week is done with the track.
    private void CheckWindow(Item item)
    {
        if (item.FirstFailure is { } first && Now - first >= (long)FailureWindow.TotalMilliseconds)
            throw new LeftException("failed") { State = "done", Known = "none_better" };
    }

    private async Task<DownloadJob?> CurrentJobAsync(Item item)
    {
        var id = await writer.Database.ReadAsync(c => c.Scalar<long?>("SELECT job_id FROM upgrade_pilot_track WHERE track_id = @t AND route = @r",
            ("@t", item.Key.TrackId), ("@r", UpgradeRoutes.Name(item.Key.Route)))).ConfigureAwait(false);
        return id is { } job ? await jobs.GetAsync(job).ConfigureAwait(false) : null;
    }

    private static bool RateLimited(Exception? exception) => exception is not null &&
        (exception is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests or System.Net.HttpStatusCode.Forbidden }
            || RateLimited(exception.InnerException));

    // The album track of the clip: official, the same version of the song, not refused before.
    private async Task<Choice?> FindAlbumTrackAsync(Item item, UpgradeTrack track, OutboundIntent intent, CancellationToken token)
    {
        var facts = track.Facts;
        if (!await writer.Database.ReadAsync(c => UpgradeCandidates.IsSearched(c, item.Key), token).ConfigureAwait(false))
        {
            var found = await StepAsync(item, token, step => search.FindAsync(facts.Query, intent, step.Token)).ConfigureAwait(false);
            var matching = found.Where(raw => raw.Officiality >= 1 && raw.Id != track.VideoId).DistinctBy(raw => raw.Id).Where(raw =>
            {
                var copy = ResultNormalizer.Normalize(raw);
                return BetterCopySearch.Matches(facts, copy)
                    && BetterCopyChoices.SameVersion(facts.Version, BetterCopySearch.Candidate(copy, facts, "YouTube Music").Version);
            }).Select(raw => new PilotCopy(raw.Id, raw, false, null)).ToList();
            // The video of the file is a candidate too when the track has the other route.
            await writer.ExecuteAsync(c => UpgradeCandidates.Save(c, item.Key, matching.Take(UpgradeCandidates.MaxCandidates - (HasFormatRoute(c, item) ? 1 : 0))))
                .ConfigureAwait(false);
        }

        var copiesFound = await writer.Database.ReadAsync(c => UpgradeCandidates.Read(c, item.Key), token).ConfigureAwait(false);
        var weighed = copiesFound.Select(copy => ResultNormalizer.Normalize(copy.Found!))
            .Select((copy, i) => (Row: copiesFound[i], Copy: copy, Candidate: BetterCopySearch.Candidate(copy, facts, "YouTube Music"))).ToList();
        var refused = weighed.Count == 0 ? new HashSet<string>() : await rejections.RejectedAsync(facts.TrackId, weighed.Select(x => x.Candidate.Ref).ToList(),
            BetterCopySearch.VerifierVersion).ConfigureAwait(false);
        // The search learnt the album track of the clip: the file is the sound of a clip whose right source is known.
        var current = facts.Quality with { FromClip = true };
        foreach (var (row, copy, candidate) in weighed.Where(x => !refused.Contains(x.Candidate.Ref.Key)))
        {
            var (allowed, stream) = await LookAsync(item, row, intent, token).ConfigureAwait(false);
            if (!allowed)
                break;
            if (stream is null)
                continue;
            var quality = stream.Quality with { LinkedAlbumTrack = true, Officiality = copy.Raw.Officiality };
            var decision = Replacement.Decide(current, quality);
            if (!decision.Automatic)
                continue;
            await copies.RecordClipAsync(facts, copy.Raw.Id).ConfigureAwait(false);
            return new Choice(candidate with { Quality = quality }, NetworkDownloads.Track(copy), stream);
        }

        return null;
    }

    // A better stream of the element the file came from; nothing is searched, only its ID goes out.
    private async Task<Choice?> FindStreamAsync(Item item, UpgradeTrack track, OutboundIntent intent, CancellationToken token)
    {
        var id = track.VideoId!;
        var row = await writer.ExecuteAsync(c =>
        {
            UpgradeCandidates.Save(c, item.Key, [new PilotCopy(id, null, false, null)]);
            return UpgradeCandidates.Read(c, item.Key).Single(copy => copy.VideoId == id);
        }).ConfigureAwait(false);
        if ((await LookAsync(item, row, intent, token).ConfigureAwait(false)).Stream is not { } stream)
            return null;
        var decision = Replacement.Decide(track.Facts.Quality, stream.Quality);
        var candidate = new CopyCandidate(CandidateRef.FromSource(Source, id, null, stream.Quality.Caption), "YouTube Music", stream.Quality);
        if (!decision.Automatic || (await rejections.RejectedAsync(track.Facts.TrackId, [candidate.Ref], BetterCopySearch.VerifierVersion)
            .ConfigureAwait(false)).Count > 0)
            return null;
        var request = new DownloadRequest(DownloadKind.Track, new DownloadItem(Source, id, UpgradeProbe.Address(id), track.Facts.Title,
            track.Facts.Artists.Count > 0 ? string.Join(", ", track.Facts.Artists) : null, track.Facts.Album)
        {
            Link = new LinkMetadata(LinkType.Track, Matched: true),
        });
        return new Choice(candidate, request, stream);
    }

    // A finished look is never made again; a new one needs a place among the two of the track, one of which is kept for the other stream of
    // the same recording while that route still waits for it.
    private async Task<(bool Allowed, ProbedStream? Stream)> LookAsync(Item item, PilotCopy row, OutboundIntent intent, CancellationToken token)
    {
        if (row.Looked)
            return (true, row.Stream);
        var taken = await writer.Database.ReadAsync(c => UpgradeCandidates.Looks(c, item.Key.TrackId)
            + (item.Key.Route == UpgradeRoute.Album && WaitsForLook(c, item) ? 1 : 0), token).ConfigureAwait(false);
        if (taken >= UpgradeCandidates.MaxLooks)
            return (false, null);
        var stream = await StepAsync(item, token, step => probe.LookAsync(row.VideoId, intent, step.Token)).ConfigureAwait(false);
        await writer.ExecuteAsync(c => UpgradeCandidates.SaveLook(c, item.Key.TrackId, row.VideoId, stream)).ConfigureAwait(false);
        return (true, stream);
    }

    private static bool HasFormatRoute(SqliteConnection c, Item item) => c.Scalar<long>(
        "SELECT count(*) FROM upgrade_pilot_track WHERE track_id = @t AND route = 'format'", ("@t", item.Key.TrackId)) != 0;

    private static bool WaitsForLook(SqliteConnection c, Item item) => c.Scalar<long>(
        """
        SELECT count(*) FROM upgrade_pilot_track p WHERE p.track_id = @t AND p.route = 'format' AND p.state = 'pending'
            AND NOT EXISTS (SELECT 1 FROM upgrade_pilot_candidate k WHERE k.track_id = p.track_id AND k.route = 'format' AND k.looked = 1)
        """, ("@t", item.Key.TrackId)) != 0;

    private async Task<T> StepAsync<T>(Item item, CancellationToken token, Func<UpgradeStep, Task<T>> work)
    {
        await WaitForOwnerAsync(token).ConfigureAwait(false);
        await using var step = await steps.StartAsync(UpgradeLimits.Pilot, item.Key, token).ConfigureAwait(false) ?? throw new StepRefusedException();
        await BeginRequestAsync(item).ConfigureAwait(false);
        return await work(step).ConfigureAwait(false);
    }

    private async Task<DownloadJob?> QueueAsync(Item item, UpgradeTrack track, Choice choice, OutboundIntent intent)
    {
        await writer.ExecuteAsync(c => c.Execute("UPDATE upgrade_pilot_track SET available = 1 WHERE track_id = @t AND route = @r",
            ("@t", item.Key.TrackId), ("@r", UpgradeRoutes.Name(item.Key.Route)))).ConfigureAwait(false);
        if (choice.Stream.Size > UpgradeLimits.Pilot.Bytes)
        {
            await EndAsync(item.Key, "done", "too_big", "none_better").ConfigureAwait(false);
            return null;
        }

        var now = Now;
        var request = choice.Request with
        {
            // An upgrade waits for a network without a tariff by itself; here is only the stricter rule of its source.
            WifiOnly = downloads.OwnWifiOnly(Source),
            Item = choice.Request.Item with { ExpectedSize = choice.Stream.Size, ExpectedDurationMs = choice.Stream.DurationMs ?? choice.Request.Item.ExpectedDurationMs },
        };
        var queued = await jobs.EnqueueReplacementAsync(track.Facts.TrackId, new FileSwapVersion(track.Facts.FileId, track.Facts.Sha256!), FileSwapKind.Upgrade, request,
            (c, job) =>
            {
                BetterCopySearch.Remember(c, job, track.Facts.TrackId, choice.Candidate, null, now);
                c.Execute("UPDATE download_job SET format_id = @format WHERE id = @job", ("@format", choice.Stream.FormatId), ("@job", job));
                c.Execute("UPDATE upgrade_pilot_track SET job_id = @job WHERE track_id = @t AND route = @r",
                    ("@job", job), ("@t", item.Key.TrackId), ("@r", UpgradeRoutes.Name(item.Key.Route)));
            }, grant: intent.GrantEpoch).ConfigureAwait(false);
        if (queued is { Created: true } created)
            return await jobs.GetAsync(created.Id).ConfigureAwait(false);

        // The track changed, the owner chose a copy meanwhile, or the consent is gone: the next turn looks at the track again.
        if (queued is not null)
            await EndAsync(item.Key, "skipped", "held", null).ConfigureAwait(false);
        else
            await DeferAsync(item).ConfigureAwait(false);
        return null;
    }

    // Puts the track off without an attempt: what it waits for settles by itself.
    private Task DeferAsync(Item item) => writer.ExecuteAsync(c => c.Execute(
        "UPDATE upgrade_pilot_track SET next_at = @next WHERE track_id = @t AND route = @r",
        ("@next", Now + (long)ConditionsRetry.TotalMilliseconds), ("@t", item.Key.TrackId), ("@r", UpgradeRoutes.Name(item.Key.Route))));

    private async Task<Step> DownloadAsync(Item item, DownloadJob job, OutboundIntent intent, CancellationToken token)
    {
        var staging = DownloadStaging.Of(directories.StagingDirectory, job.Id);
        while (true)
        {
            await WaitForOwnerAsync(token).ConfigureAwait(false);
            // The size may have become known, or the owner may have taken the track, since the last look.
            job = await jobs.GetAsync(job.Id).ConfigureAwait(false) ?? job;
            if (job.IsFinished)
                return await SettleAsync(item, job.Id, null).ConfigureAwait(false);
            var partial = files.SizeOf(staging);
            // A staged file only waits for its check: it asks the network for nothing.
            var staged = job.StagedFile is not null;
            if (!staged)
                CheckWindow(item);
            if (Rest(job, partial) > UpgradeLimits.Pilot.Bytes)
                return await TooBigAsync(item, job.Id).ConfigureAwait(false);

            UpgradeRunEnd end;
            UpgradeTransfer transfer;
            bool over, lost, whole;
            await using (var step = await steps.StartAsync(UpgradeLimits.Pilot, item.Key, token).ConfigureAwait(false))
            {
                if (step is null)
                    return conditions.Blocker != UpgradeBlocker.None ? Step.Wait : Step.Tomorrow;
                // The rest of the declared file must fit into the day, else the step does not begin.
                if (Rest(job, partial) > step.Remaining || !staged && !await budget.HasTrackAsync(item.Key, UpgradeLimits.Pilot.Tracks).ConfigureAwait(false))
                    return Step.Tomorrow;
                whole = step.Remaining >= UpgradeLimits.Pilot.Bytes;
                if (!staged)
                    await BeginRequestAsync(item).ConfigureAwait(false);
                transfer = new UpgradeTransfer(intent, step) { Began = () => budget.TakeTrackAsync(item.Key, UpgradeLimits.Pilot.Tracks) };
                end = await runner.RunUpgradeAsync(job.Id, transfer, step.Token).ConfigureAwait(false);
                over = step.OverBudget;
                lost = step.ConditionsLost;
            }

            token.ThrowIfCancellationRequested();
            switch (end)
            {
                case UpgradeRunEnd.Finished:
                    return await SettleAsync(item, job.Id, transfer.RetryAfter).ConfigureAwait(false);
                case UpgradeRunEnd.Preempted:
                    continue;
                case UpgradeRunEnd.Budget when lost:
                    return Step.Wait;
                case UpgradeRunEnd.Budget:
                    job = await jobs.GetAsync(job.Id).ConfigureAwait(false) ?? job;
                    var now = files.SizeOf(staging);
                    // The server declares more than a day, or a whole day was not enough to begin.
                    return Rest(job, now) > UpgradeLimits.Pilot.Bytes || whole && !over && now <= partial
                        ? await TooBigAsync(item, job.Id).ConfigureAwait(false) : Step.Tomorrow;
                default:
                    if (intent.OwnerCancellation.IsCancellationRequested)
                        return Step.Next;
                    return over ? Step.Tomorrow : Step.Wait;
            }
        }
    }

    // What is left to download of a file whose size is known.
    private static long Rest(DownloadJob job, long partial) =>
        job.StagedFile is null && (job.BytesTotal ?? job.ExpectedSize) is { } size ? Math.Max(0, size - partial) : 0;

    private async Task<Step> TooBigAsync(Item item, long job)
    {
        await downloads.WithdrawUpgradeAsync(job).ConfigureAwait(false);
        await EndAsync(item.Key, "done", "too_big", "none_better").ConfigureAwait(false);
        return Step.Next;
    }

    private async Task<Step> SettleAsync(Item item, long id, TimeSpan? retryAfter)
    {
        var job = await jobs.GetAsync(id).ConfigureAwait(false);
        switch (job)
        {
            case { State: DownloadState.Imported }:
                await SettleImportedAsync(item, job).ConfigureAwait(false);
                return Step.Next;
            case { State: DownloadState.Failed }:
                return await FailedAsync(item, job, YtDlpProtocol.IsRateLimit(job.ErrorDetail) ? Failure.RateLimit
                    : job.Reason is DownloadReason.Other or DownloadReason.ExtractorBroken or DownloadReason.ConnectionLost or DownloadReason.ResponseBroken
                        ? Failure.Temporary : Failure.Final, retryAfter).ConfigureAwait(false);
            case { IsFinished: false }:
                // The journal still holds the copy: the next run finishes it.
                return Step.Wait;
            case { State: DownloadState.Cancelled, Reason: DownloadReason.TargetChanged or DownloadReason.TargetRemoved }:
                await EndAsync(item.Key, "skipped", "changed", null).ConfigureAwait(false);
                return Step.Next;
            default:
                // Withdrawn with the consent, or for a copy the owner chose: the track starts again, and the next turn decides whether it may.
                await writer.ExecuteAsync(c => c.Execute("UPDATE upgrade_pilot_track SET job_id = NULL WHERE track_id = @t AND route = @r",
                    ("@t", item.Key.TrackId), ("@r", UpgradeRoutes.Name(item.Key.Route)))).ConfigureAwait(false);
                return Step.Next;
        }
    }

    private async Task SettleImportedAsync(Item item, DownloadJob job)
    {
        var swap = await writer.Database.ReadAsync(c => c.Query(
            "SELECT state, copy_decision FROM file_swap WHERE download_job_id = @job AND parent_id IS NULL ORDER BY id DESC LIMIT 1",
            r => (State: r.GetString(0), Decision: r.GetStringOrNull(1)), ("@job", job.Id)).SingleOrDefault()).ConfigureAwait(false);
        var applied = swap.State is "switched" or "retired" or "done" && job.Reason == DownloadReason.None;
        var same = swap.Decision == "same_version";
        var outcome = applied ? "applied" : job.Reason switch
        {
            DownloadReason.AwaitingReview or DownloadReason.ReviewKept or DownloadReason.ReviewReplaced => "review",
            DownloadReason.DifferentRecording => "different_recording",
            DownloadReason.QualityNotConfirmed => "not_confirmed",
            _ => "none_better",
        };
        await writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE upgrade_pilot_track SET applied = @applied, same_version = @same WHERE track_id = @t AND route = @r",
                ("@applied", applied), ("@same", same), ("@t", item.Key.TrackId), ("@r", UpgradeRoutes.Name(item.Key.Route)));
            // The file is another one now, or the owner decides about it: the other route has nothing to do.
            if (applied || outcome == "review")
                c.Execute("UPDATE upgrade_pilot_track SET state = 'skipped', outcome = 'replaced' WHERE track_id = @t AND route <> @r AND state = 'pending'",
                    ("@t", item.Key.TrackId), ("@r", UpgradeRoutes.Name(item.Key.Route)));
        }).ConfigureAwait(false);
        await EndAsync(item.Key, "done", outcome, applied ? "reached" : outcome == "review" ? "review" : "none_better").ConfigureAwait(false);
    }

    private enum Failure
    {
        // The source wants fewer requests.
        RateLimit,

        // It may pass by itself.
        Temporary,

        // This candidate will not get better.
        Final,
    }

    // A temporary failure comes back 6 and 24 hours after the first one, within a week, then the route is done with the track; a source that
    // limits the rate pauses the whole pilot and costs no attempt. A longer wait the source asks for always counts.
    private async Task<Step> FailedAsync(Item item, DownloadJob? job, Failure failure, TimeSpan? retryAfter)
    {
        var now = Now;
        var wait = (long)(retryAfter ?? TimeSpan.Zero).TotalMilliseconds;
        if (failure == Failure.RateLimit)
        {
            var until = now + Math.Max((long)BlockedPause.TotalMilliseconds, wait);
            await writer.ExecuteAsync(c => c.Execute("UPDATE upgrade_pilot SET paused_until = max(coalesce(paused_until, 0), @until) WHERE id = 1",
                ("@until", until))).ConfigureAwait(false);
            logger.LogWarning("YouTube Music limits the requests: the pilot of the upgrades pauses until {Until}.", DateTimeOffset.FromUnixTimeMilliseconds(until));
            await AgainAsync().ConfigureAwait(false);
            return Step.Next;
        }

        if (failure == Failure.Temporary && item.Attempts < 2)
        {
            var first = item.FirstFailure ?? now;
            // The second retry does not follow a late first one at once.
            var next = Math.Max(item.Attempts == 0 ? now + Hours(6) : Math.Max(first + Hours(24), now + Hours(6)), now + wait);
            if (next - first < (long)FailureWindow.TotalMilliseconds)
            {
                await writer.ExecuteAsync(c =>
                {
                    c.Execute(
                        """
                        UPDATE upgrade_pilot_track SET attempts = attempts + 1, first_failure_at = @first, next_at = @next
                        WHERE track_id = @t AND route = @r
                        """, ("@first", first), ("@next", next), ("@t", item.Key.TrackId), ("@r", UpgradeRoutes.Name(item.Key.Route)));
                    State(c, item.Key.TrackId, "below", "temporary");
                }).ConfigureAwait(false);
                await AgainAsync().ConfigureAwait(false);
                return Step.Next;
            }
        }

        if (job is not null)
            files.DeleteTree(job.StagingPath ?? DownloadStaging.Of(directories.StagingDirectory, job.Id));
        await EndAsync(item.Key, "done", "failed", "none_better").ConfigureAwait(false);
        return Step.Next;

        static long Hours(int hours) => (long)TimeSpan.FromHours(hours).TotalMilliseconds;

        // The job goes back to its queue and keeps the bytes it has.
        async Task AgainAsync()
        {
            if (job is not null)
                await jobs.ApplyAsync(job.Id, DownloadTrigger.Retry).ConfigureAwait(false);
        }
    }

    // Looks at the track once more right before a request goes out, in the transaction that counts it: the file, its quality and the owner's
    // decisions may have changed since the step was planned.
    private Task BeginRequestAsync(Item item) => writer.ExecuteAsync(c =>
    {
        var track = Check(c, item);
        c.Execute("UPDATE upgrade_pilot_track SET requests = requests + 1, requests_on_target = requests_on_target + @reached WHERE track_id = @t AND route = @r",
            ("@reached", track.State == UpgradeTrackState.Reached ? 1 : 0), ("@t", item.Key.TrackId), ("@r", UpgradeRoutes.Name(item.Key.Route)));
        c.Execute("UPDATE upgrade_pilot SET first_request_at = coalesce(first_request_at, @now) WHERE id = 1", ("@now", Now));
    });

    private Task StateAsync(long track, string state, string? reason) => writer.ExecuteAsync(c => State(c, track, state, reason));

    private static void State(SqliteConnection c, long track, string state, string? reason)
    {
        if (c.Scalar<long>("SELECT count(*) FROM track WHERE id = @t", ("@t", track)) != 0)
            c.Execute(
                """
                INSERT INTO upgrade_state (track_id, state, reason, verifier_version) VALUES (@t, @state, @reason, @version)
                ON CONFLICT (track_id) DO UPDATE SET state = excluded.state, reason = excluded.reason, verifier_version = excluded.verifier_version,
                    next_check_at = NULL
                """, ("@t", track), ("@state", state), ("@reason", reason), ("@version", BetterCopySearch.VerifierVersion));
    }

    private Task EndAsync(UpgradeItemKey key, string state, string outcome, string? known) => writer.ExecuteAsync(c =>
    {
        c.Execute("UPDATE upgrade_pilot_track SET state = @state, outcome = @outcome WHERE track_id = @t AND route = @r",
            ("@state", state), ("@outcome", outcome), ("@t", key.TrackId), ("@r", UpgradeRoutes.Name(key.Route)));
        if (known is not null)
            State(c, key.TrackId, known, outcome);
    });

    private async Task FinishAsync()
    {
        var now = Now;
        var report = await writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE upgrade_pilot SET finished_at = @now WHERE id = 1 AND finished_at IS NULL", ("@now", now));
            var report = UpgradePilot.Report(c, PilotRow.Read(c));
            // The decisions are kept with the evidence of this moment: a route that did not pass stays off.
            foreach (var decision in report.Routes.Select(route => report.Judge(route, evidence.Negatives)))
                c.Execute("INSERT OR REPLACE INTO upgrade_pilot_route (route, passed, failed, missing, decided_at) VALUES (@r, @p, @f, @m, @now)",
                    ("@r", UpgradeRoutes.Name(decision.Route)), ("@p", decision.Passed), ("@f", string.Join(',', decision.Failed)),
                    ("@m", string.Join(',', decision.Missing)), ("@now", now));
            return report;
        }).ConfigureAwait(false);
        // The report without names, for the decision about the routes.
        foreach (var route in report.Routes)
            logger.LogInformation(
                "Pilot route {Route}: below {Below}, available {Available}, same version {Same}, applied {Applied}, bytes {Bytes}, requests {Requests}, on target {OnTarget}.",
                route.Route, route.Below, route.Available, route.SameVersion, route.Applied, route.Bytes, route.Requests, route.RequestsOnTarget);
        foreach (var decision in report.Routes.Select(route => report.Judge(route, evidence.Negatives)))
            logger.LogInformation("Pilot decision {Route}: {Passed}; failed: {Failed}; no evidence: {Missing}.",
                decision.Route, decision.Passed, string.Join(',', decision.Failed), string.Join(',', decision.Missing));
        logger.LogInformation("Pilot times: base p95 {Base} ms of {BaseCount}, pilot p95 {Pilot} ms of {PilotCount}.",
            report.BaselineP95Ms, report.BaselineSamples, report.PilotP95Ms, report.PilotSamples);
    }

    private sealed class StepRefusedException : Exception;

    /// <summary>
    /// The track has nothing more to do on the route.
    /// </summary>
    private sealed class LeftException(string outcome) : Exception
    {
        public string Outcome { get; } = outcome;

        public string State { get; init; } = "skipped";

        /// <summary>
        /// The state of the track to remember, if any.
        /// </summary>
        public string? Known { get; init; }
    }
}
