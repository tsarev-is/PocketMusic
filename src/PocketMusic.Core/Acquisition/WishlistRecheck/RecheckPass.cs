using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Background;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Upgrades;

namespace PocketMusic.Core.Acquisition.WishlistRecheck;

/// <summary>
/// The nightly pass over «Желаемое»: first what an earlier night began, then one item after another, inside the conditions of the phone and
/// the limit of the day. The order never depends on what the owner listens to.
/// </summary>
public sealed class RecheckPass
{
    private readonly WishlistStore _wishlist;
    private readonly WishlistDownloads _wishes;
    private readonly RecheckSearch _search;
    private readonly RecheckSources _sources;
    private readonly RecheckConditions _conditions;
    private readonly RecheckBudget _budget;
    private readonly RecheckRuns _runs;
    private readonly RecheckNight _night;
    private readonly DownloadJobStore _jobs;
    private readonly DownloadRunner _runner;
    private readonly DownloadCoordinator _downloads;
    private readonly DiscographyDownloads _albums;
    private readonly ExternalServices _services;
    private readonly ITrafficMeter _meter;
    private readonly BackgroundNetwork _network;
    private readonly TimeProvider _time;
    private readonly ILogger<RecheckPass> _logger;

    /// <summary>
    /// The items a night checks at most.
    /// </summary>
    internal const int ChecksPerNight = 50;

    /// <summary>
    /// The shortest time between two searches of one item, by the owner or at night.
    /// </summary>
    internal static readonly TimeSpan Term = TimeSpan.FromDays(7);

    // The nights in a row a find whose download did not get through is tried.
    private const int Nights = 3;

    private readonly SemaphoreSlim _running = new(1, 1);

    /// <summary>
    /// Initializes a new instance of the <see cref="RecheckPass"/> class.
    /// </summary>
    public RecheckPass(WishlistStore wishlist, WishlistDownloads wishes, RecheckSearch search, RecheckSources sources, RecheckConditions conditions,
        RecheckBudget budget, RecheckRuns runs, RecheckNight night, DownloadJobStore jobs, DownloadRunner runner,
        DownloadCoordinator downloads, DiscographyDownloads albums, ExternalServices services, ITrafficMeter meter,
        BackgroundNetwork network, TimeProvider time, ILogger<RecheckPass> logger)
    {
        _wishlist = wishlist;
        _wishes = wishes;
        _search = search;
        _sources = sources;
        _conditions = conditions;
        _budget = budget;
        _runs = runs;
        _night = night;
        _jobs = jobs;
        _runner = runner;
        _downloads = downloads;
        _albums = albums;
        _services = services;
        _meter = meter;
        _network = network;
        _time = time;
        _logger = logger;
    }

    private OperationGrant Grant => _services.WishlistRecheck;

    /// <summary>
    /// Raised when the pass begins, ends or finishes an item.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Whether a pass runs now.
    /// </summary>
    public bool IsRunning => _running.CurrentCount == 0;

    /// <summary>
    /// Runs the pass of this night, or goes on with it.
    /// </summary>
    /// <param name="token">
    /// Stops the pass: the system ended the job.
    /// </param>
    /// <returns>
    /// When to come back, or <see langword="null"/> without the consent.
    /// </returns>
    public async Task<TimeSpan?> RunAsync(CancellationToken token)
    {
        if (!await _running.WaitAsync(TimeSpan.Zero, token).ConfigureAwait(false))
            return _night.UntilRetry;
        try
        {
            return await BeginAsync(token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            _logger.LogError(exception, "The recheck of the wishlist broke off; it goes on later.");
            return _night.UntilRetry;
        }
        finally
        {
            _running.Release();
            Changed?.Invoke();
        }
    }

    private async Task<TimeSpan?> BeginAsync(CancellationToken token)
    {
        await Grant.Ready.WaitAsync(token).ConfigureAwait(false);
        if (!Grant.Enabled)
            return null;
        if (!_night.IsOpen)
            return _night.UntilNext;
        if (_conditions.Blocker != UpgradeBlocker.None)
            return _night.UntilRetry;

        var run = await _runs.OpenAsync().ConfigureAwait(false);
        Changed?.Invoke();
        var stop = RecheckStop.System;
        // What waits (the downloads of the owner, the pace of a source) does not wait past the end of the night.
        using var end = new CancellationTokenSource(_night.UntilEnd, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, end.Token);
        try
        {
            if (await Grant.StartAsync(wifiOnly: true, linked.Token, tariffFree: true, run: run.RunId).ConfigureAwait(false) is not { } intent)
                stop = RecheckStop.Consent;
            else
            {
                // Every request carries the consent, the network without a tariff, the silence of the player and the pace of its source.
                intent.MayDispatch = () => !_conditions.IsPlaying;
                intent.MayAsk = _sources.MayAsk;
                intent.Limited = _sources.Pause;
                intent.Pace = _sources.PaceAsync;
                stop = await new Night(this, run, intent).WorkAsync(linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || end.IsCancellationRequested || !Grant.Enabled)
        {
            stop = Reason() ?? RecheckStop.System;
            if (token.IsCancellationRequested)
                throw;
        }
        finally
        {
            await _runs.CloseAsync(run.Id, stop).ConfigureAwait(false);
            _logger.LogInformation("The recheck of the wishlist stopped: {Reason}.", stop);
        }

        return stop switch
        {
            RecheckStop.Consent => null,
            RecheckStop.Done or RecheckStop.Limit or RecheckStop.Sources or RecheckStop.Window => _night.UntilNext,
            _ => _night.UntilRetry,
        };
    }

    // What stands in the way now.
    private RecheckStop? Reason() => !Grant.Enabled ? RecheckStop.Consent : _conditions.Blocker switch
    {
        UpgradeBlocker.None => null,
        UpgradeBlocker.Window => RecheckStop.Window,
        UpgradeBlocker.Music => RecheckStop.Music,
        UpgradeBlocker.Network => RecheckStop.Network,
        UpgradeBlocker.Charging => RecheckStop.Charging,
        _ => RecheckStop.System,
    };

    /// <summary>
    /// The state of one run of the pass.
    /// </summary>
    private sealed class Night(RecheckPass pass, RecheckRun run, OutboundIntent intent)
    {
        private readonly HashSet<long> _passed = [];
        private readonly WishlistStore _wishlist = pass._wishlist;
        private int _interrupted;

        internal async Task<RecheckStop> WorkAsync(CancellationToken token)
        {
            await pass._wishes.RemoveAcquiredAsync().ConfigureAwait(false);
            foreach (var job in await pass._jobs.GetOpenRechecksAsync(token).ConfigureAwait(false))
            {
                if (await StopAsync(items: false, token).ConfigureAwait(false) is { } reason)
                    return reason;
                await GuardAsync(() => ContinueAsync(job, token), token).ConfigureAwait(false);
            }

            foreach (var found in new[] { true, false })
            {
                while (true)
                {
                    if (await StopAsync(items: true, token).ConfigureAwait(false) is { } reason)
                        return reason;
                    if (!found && await pass._runs.CheckedAsync(run.Id).ConfigureAwait(false) >= ChecksPerNight)
                        return RecheckStop.Done;
                    var now = pass._time.GetUtcNow();
                    if (await _wishlist.NextForRecheckAsync(OwnerRun.IsAsked ? now : now - Term, pass._night.Start, _passed, found).ConfigureAwait(false) is not { } item)
                        break;
                    _passed.Add(item.Id);
                    if (!found && pass._search.Open.Count == 0)
                        return RecheckStop.Sources;
                    if (pass._wishes.IsFinding(item))
                        continue;
                    if (!await GuardAsync(() => found ? DownloadKeptAsync(item, token) : CheckAsync(item, token), token).ConfigureAwait(false)
                        && (found || !await SaveLostAsync(item).ConfigureAwait(false)))
                        // Nothing was decided about the item: after the interruption it has its turn again.
                        _passed.Remove(item.Id);
                    pass.Changed?.Invoke();
                }
            }

            return RecheckStop.Done;
        }

        // The reason to stop before the next request, if there is one.
        private async Task<RecheckStop?> StopAsync(bool items, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (pass.Reason() is { } reason)
                return reason;
            // An interruption that nothing explains does not repeat the same requests again and again.
            if (_interrupted >= 3)
                return RecheckStop.System;
            var limit = pass._budget.Limit;
            var spent = await pass._budget.TodayAsync(token).ConfigureAwait(false);
            return spent.Bytes >= limit.Bytes || items && spent.Items >= limit.Items ? RecheckStop.Limit : null;
        }

        // Music, the charger, the limit or the switch may break a step off at any moment: the next look tells which it was.
        private async Task<bool> GuardAsync(Func<Task> work, CancellationToken token)
        {
            try
            {
                await work().ConfigureAwait(false);
                _interrupted = 0;
                return true;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
            }
            catch (PlaybackDeferredException)
            {
            }
            catch (StaleWishException)
            {
                // The owner did something with the wish meanwhile: nothing of the check is kept.
                _interrupted = 0;
                return true;
            }
            catch (OutboundServiceDisabledException)
            {
            }
            catch (OutboundWifiRequiredException)
            {
            }

            _interrupted++;
            return false;
        }

        // The internet went away during the check: that is an answer of the night, not an interruption the same night repeats.
        private async Task<bool> SaveLostAsync(WishlistItem item)
        {
            if (pass._search.HasNetwork || !pass.Grant.Enabled)
                return false;
            await _wishlist.SaveRecheckAsync(item, WishlistSearchState.Unavailable, 0, null, pass._night.Day, c => RecheckRuns.Count(c, run.Id, @checked: 1))
                .ConfigureAwait(false);
            return true;
        }

        private async Task<T> StepAsync<T>(WishlistItem item, Func<CancellationToken, Task<T>> work, CancellationToken token)
        {
            await pass._jobs.WaitForOwnerAsync(token).ConfigureAwait(false);
            await using var step = await StartStepAsync(token).ConfigureAwait(false) ?? throw new OperationCanceledException();
            // The wait may have been long.
            if (!await _wishlist.IsUnchangedAsync(item).ConfigureAwait(false))
                throw new StaleWishException();
            return await work(step.Token).ConfigureAwait(false);
        }

        // The look-ups of «Скачать альбом» go out as this operation and not as a press of the owner; Soulseek is not asked for albums.
        private async Task<T> LookUpAsync<T>(WishlistItem item, Func<CancellationToken, Task<T>> work, CancellationToken token)
        {
            using var scope = OutboundIntent.BeginAutomatic(new AutomaticWork(() => pass.Grant.Enabled, () => !pass._conditions.IsPlaying) { Intent = intent });
            return await StepAsync(item, work, token).ConfigureAwait(false);
        }

        private Task<UpgradeStep?> StartStepAsync(CancellationToken token) => UpgradeStep.StartAsync(pass._budget, pass._budget.Limit.Bytes, pass._meter,
            pass._conditions, pass._network, pass._time, pass._logger, token);

        private DateTimeOffset Now => pass._time.GetUtcNow();

        private async Task CheckAsync(WishlistItem item, CancellationToken token)
        {
            if (item.Kind == WishlistKind.Release)
            {
                await CheckAlbumAsync(item, token).ConfigureAwait(false);
                return;
            }

            if (await pass._wishes.OwnedTrackAsync(item).ConfigureAwait(false) is { } owned)
            {
                if (item.Mode == WishlistMode.Any)
                    await _wishlist.RemoveAcquiredAsync(item.Id, item.Mode).ConfigureAwait(false);
                else
                    await CheckOwnedAsync(item, owned, token).ConfigureAwait(false);
                return;
            }

            // A track of a list of YouTube names its recording itself; once its download failed the copies are searched.
            var known = item is { Origin: "import" or "playlist", Source: "YouTubeMusic", Url: not null, Mode: WishlistMode.Any, RecheckedAt: null }
                && pass._services.IsEnabled(OutboundProvider.YouTubeMusic) && pass._sources.MayAsk(OutboundProvider.YouTubeMusic);
            if (known)
            {
                var request = new DownloadRequest(DownloadKind.Track, new DownloadItem(item.Source, item.SourceId, item.Url, item.Title, item.Artist, item.Album,
                    ExpectedDurationMs: item.DurationMs));
                var named = await SaveAsync(item, WishlistSearchState.Found, 1, null, c => Keep(c, item, request, [])).ConfigureAwait(false);
                await DownloadAsync(named, request, token).ConfigureAwait(false);
                return;
            }

            var find = await StepAsync(item, stop => pass._search.FindAsync(item, intent, stop), token).ConfigureAwait(false);
            var copy = find.Copy is null ? null : WishlistOption.RequestOf(item, find.Copy);
            var saved = await SaveAsync(item, find.State, find.Options.Count > 0 ? find.Options.Count : copy is null ? 0 : 1,
                find.State == WishlistSearchState.BelowTarget ? WishlistOption.QualityOf(find.Copy!.Raw)?.Caption : null, c => Keep(c, item, copy, find.Options))
                .ConfigureAwait(false);
            if (find.State == WishlistSearchState.Found)
                await DownloadAsync(saved, copy!, token).ConfigureAwait(false);
        }

        private void Keep(Microsoft.Data.Sqlite.SqliteConnection c, WishlistItem item, DownloadRequest? found, IReadOnlyList<WishlistOption> options)
        {
            WishlistDownloads.KeepFound(c, item, found, Now);
            WishlistDownloads.KeepOptions(c, item, options, Now);
        }

        // «Копия лучше» of a track the collection has: a replacement with «Вернуть прежний».
        private async Task CheckOwnedAsync(WishlistItem item, long owned, CancellationToken token)
        {
            // Until the file is measured nothing is asked, and a track other work holds is left to it.
            if (await ReplaceableAsync(owned).ConfigureAwait(false) is not { } track)
                return;
            var (find, candidate) = await StepAsync(item, stop => pass._search.FindBetterAsync(item, track, intent, stop), token).ConfigureAwait(false);
            var found = find.Copy is { } copy && candidate is not null ? WishlistOption.Of(item, copy, copy.Version) with
            {
                Replacement = new WishlistReplacement(owned, track.Facts.FileId, track.Facts.Sha256!, candidate),
            } : null;
            var saved = await SaveAsync(item, find.State, found is null ? find.Options.Count : 1, null,
                c => Keep(c, item, null, found is null ? find.Options : [found])).ConfigureAwait(false);
            if (found is not null)
                await ReplaceAsync(saved, found, token).ConfigureAwait(false);
        }

        private async Task<UpgradeTrack?> ReplaceableAsync(long owned) =>
            await _wishlist.TrackAsync(owned, pass._search.Goal).ConfigureAwait(false) is { State: UpgradeTrackState.Below, Held: false, Facts.Sha256: not null } track
                && !await _wishlist.IsUpgradedElsewhereAsync(owned).ConfigureAwait(false) ? track : null;

        private async Task ReplaceAsync(WishlistItem item, WishlistOption found, CancellationToken token)
        {
            var size = found.Request.Item.ExpectedSize;
            if (size > pass._budget.Limit.Bytes)
            {
                await OfferAsync(item, found).ConfigureAwait(false);
                return;
            }

            var target = found.Replacement!;
            var now = Now.ToUnixTimeMilliseconds();
            var queued = await pass._jobs.EnqueueReplacementAsync(target.TrackId, new FileSwapVersion(target.FileId, target.Sha256), FileSwapKind.Manual, found.Request,
                (c, job) =>
                {
                    BetterCopySearch.Remember(c, job, target.TrackId, target.Candidate, null, now);
                    DownloadJobStore.MarkRecheck(c, job, intent.GrantEpoch!.Value);
                    WishlistStore.AttachDownload(c, item.Id, job, null);
                    Take(c);
                }, token, intent.GrantEpoch, DownloadJobStore.RecheckOperation, c => WishlistStore.IsUnchanged(c, item) && pass._budget.HasRoom(c, size)).ConfigureAwait(false);
            await StartAsync(queued, token).ConfigureAwait(false);
        }

        private async Task CheckAlbumAsync(WishlistItem item, CancellationToken token)
        {
            if (item.Edition is not { } edition)
            {
                IReadOnlyList<DiscographyEdition> editions = [];
                var unanswered = false;
                try
                {
                    editions = (await LookUpAsync(item, stop => pass._wishes.FindEditionsAsync(item, stop), token).ConfigureAwait(false))
                        .Take(KnownTargetMatcher.MaxOptions).ToList();
                }
                catch (SourceSearchException exception)
                {
                    unanswered = pass._search.Failed(OutboundProvider.YouTubeMusic, exception);
                }
                catch (Exception exception) when (exception is HttpRequestException or IOException or System.Text.Json.JsonException)
                {
                    unanswered = true;
                }

                await SaveAsync(item, unanswered ? WishlistSearchState.Unavailable : editions.Count > 0 ? WishlistSearchState.NeedsChoice : WishlistSearchState.NoSource,
                    editions.Count, null, c => WishlistDownloads.KeepFound(c, item, editions, Now)).ConfigureAwait(false);
                return;
            }

            var ready = await LookUpAsync(item, stop => pass._albums.PrepareAsync(edition, missingSingles: false, stop, partial: true), token).ConfigureAwait(false);
            var (state, copies) = WishlistDownloads.Judge(edition, ready, await _wishlist.RejectedAsync(item.Id).ConfigureAwait(false));
            var saved = await SaveAsync(item, state, copies.Count, null, c => WishlistDownloads.KeepFound(c, item, copies, Now)).ConfigureAwait(false);
            if (state == WishlistSearchState.Found)
                await DownloadAlbumAsync(saved, copies, token).ConfigureAwait(false);
        }

        // The outcome of a check is the point a pass goes on from: an item is counted once, whatever comes after. The copies and the counters
        // are written together with it, or, when the owner did something with the wish meanwhile, not at all.
        private async Task<WishlistItem> SaveAsync(WishlistItem item, WishlistSearchState state, int count, string? below, Action<Microsoft.Data.Sqlite.SqliteConnection> keep) =>
            await _wishlist.SaveRecheckAsync(item, state, count, below, pass._night.Day, c =>
            {
                keep(c);
                RecheckRuns.Count(c, run.Id, @checked: 1, choice: state == WishlistSearchState.NeedsChoice ? 1 : 0, below: state == WishlistSearchState.BelowTarget ? 1 : 0);
            }).ConfigureAwait(false) ?? throw new StaleWishException();

        // A find an earlier night had no room for. Since then the owner may have got the track, replaced its file or chosen another mode.
        private async Task DownloadKeptAsync(WishlistItem item, CancellationToken token)
        {
            if (item.Edition is not null)
            {
                if (await pass._wishes.FoundAlbumAsync(item).ConfigureAwait(false) is { Count: > 0 } candidates)
                    await DownloadAlbumAsync(item, candidates, token).ConfigureAwait(false);
                else
                    await ForgetAsync(item).ConfigureAwait(false);
                return;
            }

            if (await pass._wishes.OwnedTrackAsync(item).ConfigureAwait(false) is not { } owned)
            {
                if (await pass._wishes.FoundAsync(item).ConfigureAwait(false) is { } request)
                    await DownloadAsync(item, request, token).ConfigureAwait(false);
                else
                    await ForgetAsync(item).ConfigureAwait(false);
                return;
            }

            if (item.Mode == WishlistMode.Any)
            {
                await _wishlist.RemoveAcquiredAsync(item.Id, item.Mode).ConfigureAwait(false);
                return;
            }

            if (await ReplaceableAsync(owned).ConfigureAwait(false) is not { } track)
                return;
            if (await pass._wishes.FoundReplacementAsync(item).ConfigureAwait(false) is { Replacement: { } target } found
                && (target.TrackId, target.FileId, target.Sha256) == (owned, track.Facts.FileId, track.Facts.Sha256!))
                await ReplaceAsync(item, found, token).ConfigureAwait(false);
            else
                await ForgetAsync(item).ConfigureAwait(false);
        }

        // The find is of no use any more: the wish has its check this night.
        private async Task ForgetAsync(WishlistItem item)
        {
            await _wishlist.ForgetFindAsync(item).ConfigureAwait(false);
            _passed.Remove(item.Id);
        }

        private async Task DownloadAsync(WishlistItem item, DownloadRequest request, CancellationToken token)
        {
            var size = request.Item.ExpectedSize;
            if (size > pass._budget.Limit.Bytes)
            {
                await OfferAsync(item, OptionOf(request)).ConfigureAwait(false);
                return;
            }

            await StartAsync(await pass._downloads.EnqueueRecheckAsync(request, item, intent.GrantEpoch!.Value, c => pass._budget.HasRoom(c, size), Take)
                .ConfigureAwait(false), token).ConfigureAwait(false);
        }

        private async Task DownloadAlbumAsync(WishlistItem item, IReadOnlyList<AlbumCandidate> candidates, CancellationToken token)
        {
            var edition = item.Edition!;
            var presence = await pass._albums.PresenceAsync(edition).ConfigureAwait(false);
            if (presence.Complete)
                return;
            // An album declares its size when each of its missing tracks does.
            var missing = candidates[0].Matches.Where(match => !presence.Tracks.ContainsKey(match.Key)).Select(match => match.Value.Size).ToList();
            var size = missing.Any(track => track is null) ? null : missing.Sum();
            if (size > pass._budget.Limit.Bytes)
            {
                await _wishlist.SaveRecheckAsync(item, WishlistSearchState.NeedsChoice, candidates.Count, null, pass._night.Day, c => RecheckRuns.Count(c, run.Id, choice: 1))
                    .ConfigureAwait(false);
                return;
            }

            await StartAsync(await pass._albums.StartRecheckAsync(new PreparedAlbum(edition, presence, candidates), item, intent.GrantEpoch!.Value,
                c => pass._budget.HasRoom(c, size), Take).ConfigureAwait(false), token).ConfigureAwait(false);
        }

        private void Take(Microsoft.Data.Sqlite.SqliteConnection c)
        {
            pass._budget.TakeItem(c);
            RecheckRuns.Count(c, run.Id, queued: 1);
        }

        private async Task StartAsync((long Id, bool Created)? queued, CancellationToken token)
        {
            if (queued is { Created: true } created && await pass._jobs.GetAsync(created.Id).ConfigureAwait(false) is { IsFinished: false } job)
                await ContinueAsync(job, token).ConfigureAwait(false);
        }

        private async Task ContinueAsync(DownloadJob job, CancellationToken token)
        {
            if (SourceOf(job) is { } source && !pass._sources.MayAsk(source))
                return;
            var transfer = default(UpgradeTransfer);
            WishlistItem? item;
            while (true)
            {
                await pass._jobs.WaitForOwnerAsync(token).ConfigureAwait(false);
                item = await _wishlist.OfDownloadAsync(job.Id).ConfigureAwait(false);
                if (item is null || !await IsWantedAsync(item, job).ConfigureAwait(false))
                {
                    await pass._downloads.StopRecheckAsync(job).ConfigureAwait(false);
                    return;
                }

                UpgradeRunEnd end;
                await using (var step = await StartStepAsync(token).ConfigureAwait(false) ?? throw new OperationCanceledException())
                {
                    transfer = new UpgradeTransfer(intent, step);
                    end = await pass._runner.RunRecheckAsync(job.Id, transfer, step.Token).ConfigureAwait(false);
                }

                token.ThrowIfCancellationRequested();
                if (end == UpgradeRunEnd.Preempted)
                    continue;
                break;
            }

            await SettleAsync(item, job.Id, transfer.RetryAfter).ConfigureAwait(false);
            if (job is { Kind: DownloadKind.Track } && await pass._jobs.GetAsync(job.Id).ConfigureAwait(false) is { IsFinished: false, StagedFile: null } left
                && (left.BytesTotal ?? left.ExpectedSize) - left.BytesDone > pass._budget.Limit.Bytes
                && await _wishlist.OfDownloadAsync(job.Id).ConfigureAwait(false) is { } current)
            {
                // No night has room for it: the owner decides.
                var kept = job.IsReplacement ? await pass._wishes.FoundReplacementAsync(current).ConfigureAwait(false)
                    : await pass._wishes.FoundAsync(current).ConfigureAwait(false) is { } request ? OptionOf(request) : null;
                await pass._downloads.StopRecheckAsync(left).ConfigureAwait(false);
                if (kept is not null)
                    await OfferAsync(current, kept).ConfigureAwait(false);
            }
        }

        // A find that waited for this moment is downloaded only while it is still what the wish asks for.
        private async Task<bool> IsWantedAsync(WishlistItem item, DownloadJob job)
        {
            if (job is not { Kind: DownloadKind.Track })
                return true;
            // «Копия лучше» chosen since the find took its state away: the copy was accepted whatever its quality.
            if (item is { Mode: WishlistMode.Better, SearchState: not WishlistSearchState.Found })
                return false;
            return job.IsReplacement || await pass._wishes.OwnedTrackAsync(item).ConfigureAwait(false) is null;
        }

        private static WishlistOption OptionOf(DownloadRequest request) => new(request.Item.Source, request.Item.SourceId ?? "",
            new DownloadCandidate(request.Item.TargetRef, request.Item.Title, null, request.Item.Quality, request.Item.Source, request.Item.ExpectedDurationMs,
                request.Item.Url), request);

        // A copy larger than a whole day of the limit is offered, not downloaded.
        private async Task OfferAsync(WishlistItem item, WishlistOption option) =>
            await _wishlist.SaveRecheckAsync(item, WishlistSearchState.NeedsChoice, 1, null, pass._night.Day, c =>
            {
                WishlistDownloads.KeepOptions(c, item, [option], Now);
                RecheckRuns.Count(c, run.Id, choice: 1);
            }).ConfigureAwait(false);

        private async Task SettleAsync(WishlistItem item, long root, TimeSpan? retryAfter)
        {
            var tree = await pass._jobs.GetTreeAsync(root).ConfigureAwait(false);
            if (tree.FirstOrDefault(j => j.Id == root) is { State: DownloadState.Imported, TrackId: not null, IsReplacement: false })
            {
                // The mode may have changed during the transfer: «Копия лучше» stays until the file reaches the target.
                await _wishlist.RemovePublishedAsync(item.Id, root).ConfigureAwait(false);
                return;
            }

            var failed = tree.Where(j => j is { IsWorkItem: true, State: DownloadState.Failed, RunsAtNight: true }).ToList();
            var limited = failed.Where(j => j.Reason == DownloadReason.Blocked || YtDlpProtocol.IsRateLimit(j.ErrorDetail)).ToList();
            foreach (var source in limited.Select(SourceOf).OfType<OutboundProvider>().Distinct())
                pass._sources.Pause(source, retryAfter);
            var passing = failed.Except(limited).Where(j => j.Reason is DownloadReason.Other or DownloadReason.ConnectionLost or DownloadReason.ResponseBroken).ToList();
            // A source that limits the rate costs the find nothing; another failure that may pass is tried on three nights in a row.
            if (passing.Count > 0 && await _wishlist.CountFailureAsync(item.Id, pass._night.Day).ConfigureAwait(false) >= Nights)
                passing.Clear();
            foreach (var job in limited.Concat(passing))
                await pass._jobs.ApplyAsync(job.Id, job.ParentId is null ? DownloadTrigger.Retry : DownloadTrigger.RetryChild).ConfigureAwait(false);
        }

        private static OutboundProvider? SourceOf(DownloadJob job) => job.Source switch
        {
            "YouTubeMusic" or "YouTube" => OutboundProvider.YouTubeMusic,
            "SoundCloud" => OutboundProvider.SoundCloud,
            SourceIds.Bandcamp => OutboundProvider.Bandcamp,
            _ => null,
        };
    }
}

/// <summary>
/// The owner searched, downloaded, changed or removed the wish while the pass was busy with it.
/// </summary>
internal sealed class StaleWishException : Exception;
