using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.State;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Upgrades;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// A replacement «Заменять автоматически» starts: the permission its downloads carry, and what it keeps of the start in the transactions that
/// create the replacement and its downloads, so that nothing runs before it is recorded and paid for.
/// </summary>
/// <param name="Grant">
/// The number of the permission of «Заменять автоматически».
/// </param>
public sealed record AutomaticStart(long Grant)
{
    /// <summary>
    /// Runs in the transaction that records the replacement of an album, with its ID.
    /// </summary>
    public Action<SqliteConnection, long>? Album { get; init; }

    /// <summary>
    /// Runs in the transaction that creates each download, with its ID.
    /// </summary>
    public Action<SqliteConnection, long>? Job { get; init; }
}

/// <summary>
/// How a run of the automatic replacement ended.
/// </summary>
public enum QualityReplacementOutcome
{
    /// <summary>
    /// «Заменять автоматически» is off.
    /// </summary>
    Disabled,

    /// <summary>
    /// The phone, the owner or the day stopped it: the rest waits for the next run.
    /// </summary>
    Deferred,

    /// <summary>
    /// Every offer that could be replaced now was.
    /// </summary>
    Done,
}

/// <summary>
/// An album or a single track «Заменять автоматически» replaced: «Вернуть прежнюю» brings its files back while the previous copies are kept.
/// </summary>
/// <param name="Id">
/// The replacement.
/// </param>
/// <param name="ReleaseId">
/// The album, or <see langword="null"/> for a single track.
/// </param>
/// <param name="TrackId">
/// The single track, or <see langword="null"/> for an album.
/// </param>
/// <param name="Title">
/// The title of the album or the track.
/// </param>
/// <param name="Artist">
/// Its artist.
/// </param>
/// <param name="Cover">
/// The digest of its cover, or <see langword="null"/>.
/// </param>
/// <param name="Source">
/// The source of the copy.
/// </param>
/// <param name="Quality">
/// The quality of the copy: «MP3 320».
/// </param>
/// <param name="PreviousQuality">
/// The quality of the files it replaced.
/// </param>
/// <param name="ReplacedAt">
/// When the replacement started.
/// </param>
/// <param name="SwapId">
/// The group of the replacement in the journal of the replaced files, which «Вернуть прежнюю» takes back.
/// </param>
public sealed record AutoReplaced(long Id, long? ReleaseId, long? TrackId, string Title, string Artist, string? Cover, string Source, string Quality,
    string PreviousQuality, DateTimeOffset ReplacedAt, long SwapId);

/// <summary>
/// «Заменять автоматически»: the offers of the check of the quality whose copy is sure are downloaded without a press and put in place of the
/// files, an album whole or not at all. It runs on a network without a tariff while the phone charges and nobody uses it, under its own consent
/// and within «Обычный» limit of a day; the previous files go to the previous copies, from where «Вернуть прежнюю» brings them back. A copy that
/// does not come leaves its offer as it was.
/// </summary>
public sealed class QualityReplacements : IDayTraffic
{
    /// <summary>
    /// The limit of a day, «Обычный»: 20 tracks (each track of an album counts) and 250 MB.
    /// </summary>
    public static DailyLimitPreset Limit => DailyLimitPreset.Normal;

    /// <summary>
    /// How much the previous copies may hold together with the files a replacement would add to them: beyond it the offer stays an offer. The
    /// app has no setting of this space yet, so the default of the plan holds: 2 GB.
    /// </summary>
    public const long PreviousCopiesLimit = 2_000_000_000;

    private readonly AlbumQualityOffers _offers;
    private readonly AlbumBetterCopy _albums;
    private readonly OfferReplacement _replacement;
    private readonly ExternalServices _services;
    private readonly BackgroundCalm _calm;
    private readonly DownloadCoordinator _downloads;
    private readonly DownloadJobStore _jobs;
    private readonly FileSwapService _swaps;
    private readonly LibraryDbWriter _writer;
    private readonly TimeProvider _time;
    private readonly ILogger<QualityReplacements> _logger;
    private readonly DownloadRunner? _runner;
    private readonly IUpgradeConditions? _conditions;
    private readonly ITrafficMeter? _meter;
    private readonly BackgroundNetwork? _network;
    private readonly SemaphoreSlim _turn = new(1, 1);

    /// <summary>
    /// Creates the replacement.
    /// </summary>
    /// <param name="offers">
    /// The offers of the check and the copies they keep.
    /// </param>
    /// <param name="albums">
    /// The replacement of albums.
    /// </param>
    /// <param name="replacement">
    /// «Заменить» of an offer, which looks at the peer of a copy first.
    /// </param>
    /// <param name="services">
    /// The consents.
    /// </param>
    /// <param name="calm">
    /// Whether nobody uses the phone and no music plays.
    /// </param>
    /// <param name="downloads">
    /// The queue, which keeps the copies.
    /// </param>
    /// <param name="jobs">
    /// The downloads.
    /// </param>
    /// <param name="swaps">
    /// The journal of the replaced files and the previous copies.
    /// </param>
    /// <param name="writer">
    /// The library.
    /// </param>
    /// <param name="time">
    /// The clock.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="runner">
    /// Runs the downloads, or <see langword="null"/> where nothing is downloaded.
    /// </param>
    /// <param name="conditions">
    /// The charger, the network without a tariff, the heat and the access to the collection.
    /// </param>
    /// <param name="meter">
    /// The traffic the system counts for the app.
    /// </param>
    /// <param name="network">
    /// The turn of the work without a press on the network.
    /// </param>
    public QualityReplacements(AlbumQualityOffers offers, AlbumBetterCopy albums, OfferReplacement replacement, ExternalServices services, BackgroundCalm calm,
        DownloadCoordinator downloads, DownloadJobStore jobs, FileSwapService swaps, LibraryDbWriter writer, TimeProvider time,
        ILogger<QualityReplacements> logger, DownloadRunner? runner = null, IUpgradeConditions? conditions = null, ITrafficMeter? meter = null,
        BackgroundNetwork? network = null)
    {
        _offers = offers;
        _albums = albums;
        _replacement = replacement;
        _services = services;
        _calm = calm;
        _downloads = downloads;
        _jobs = jobs;
        _swaps = swaps;
        _writer = writer;
        _time = time;
        _logger = logger;
        _runner = runner;
        _conditions = conditions;
        _meter = meter;
        _network = network;
        // The owner who chose «Предлагать» or switched the check off stops what is on its way.
        services.QualityReplacement.Changed += (_, _) => _ = Task.Run(WithdrawAsync);
    }

    /// <summary>
    /// Raised when a replacement started or its files came back; on any thread.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Runs a download of a copy under its permission and the budget of the day (tests answer for it).
    /// </summary>
    internal Func<long, UpgradeTransfer, CancellationToken, Task<UpgradeRunEnd>>? Run { get; init; }

    /// <summary>
    /// Starts a step of the day (tests give their own).
    /// </summary>
    internal Func<CancellationToken, Task<ITransferStep?>>? Step { get; init; }

    /// <summary>
    /// Brings back the files of a group of the journal (tests answer for it).
    /// </summary>
    internal Func<long, CancellationToken, Task<FileSwapResult>>? Undo { get; init; }

    /// <summary>
    /// The check the journal makes before it takes the files of an automatic replacement, while a run of the work is current in this flow;
    /// <see langword="null"/> anywhere else, where such files are never taken.
    /// </summary>
    internal static Func<SqliteConnection, IReadOnlyList<long>, string?>? CommitGuard => FileSwapService.AttendedGuard;

    /// <summary>
    /// Lets the current flow take the files of automatic replacements under a check, until the scope is disposed.
    /// </summary>
    /// <param name="guard">
    /// The check (<see cref="Guard"/>).
    /// </param>
    /// <returns>
    /// The scope.
    /// </returns>
    internal static IDisposable Commit(Func<SqliteConnection, IReadOnlyList<long>, string?> guard) => FileSwapService.Attend(guard);

    // The charger, the network without a tariff, the heat and the access to the collection, where the phone tells them.
    private bool ConditionsHold => _conditions is null || _conditions.Blocker == UpgradeBlocker.None;

    private OperationGrant Grant => _services.QualityReplacement;

    /// <summary>
    /// Whether «Заменять автоматически» is chosen.
    /// </summary>
    public bool Enabled => Grant.Enabled && _services.AlbumQuality.Enabled;

    /// <summary>
    /// Replaces what it may now: first the copies already on their way, then the sure offers, while the day, the phone and the owner let it.
    /// </summary>
    /// <param name="token">
    /// Stops the run; a copy on its way keeps its bytes for the next one.
    /// </param>
    /// <returns>
    /// How the run ended.
    /// </returns>
    public async Task<QualityReplacementOutcome> RunAsync(CancellationToken token)
    {
        await Grant.Ready.WaitAsync(token).ConfigureAwait(false);
        await _services.AlbumQuality.Ready.WaitAsync(token).ConfigureAwait(false);
        await WithdrawAsync().ConfigureAwait(false);
        if (!Enabled)
            return QualityReplacementOutcome.Disabled;
        if (!_calm.IsCalm)
            return QualityReplacementOutcome.Deferred;
        await _turn.WaitAsync(token).ConfigureAwait(false);
        using var watch = _calm.Begin(token);
        try
        {
            if (await Grant.StartAsync(wifiOnly: true, watch.Token, tariffFree: true).ConfigureAwait(false) is not { } intent)
                return QualityReplacementOutcome.Disabled;
            intent.MayDispatch = () => _calm.IsCalm;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(watch.Token, intent.OwnerCancellation);
            // The sign-in, the look at the folder of a peer and the downloads go out as this work, under its consent.
            using var scope = OutboundIntent.BeginAutomatic(new AutomaticWork(() => Enabled && ConditionsHold, () => _calm.IsCalm) { Intent = intent });
            var epoch = intent.GrantEpoch!.Value;
            var running = stop.Token;
            using var commit = Commit((c, tracks) => Guard(c, tracks, epoch, running));
            return await WorkAsync(intent, stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // The app came to the screen, music began, the network changed, or the owner chose «Предлагать».
            return Enabled ? QualityReplacementOutcome.Deferred : QualityReplacementOutcome.Disabled;
        }
        finally
        {
            // The sound decoded for the checks of this run is not kept for the next one.
            _swaps.ForgetMeasured();
            _turn.Release();
        }
    }

    private async Task<QualityReplacementOutcome> WorkAsync(OutboundIntent intent, CancellationToken token)
    {
        var epoch = intent.GrantEpoch!.Value;
        // What an earlier run left: an album the process cut off is settled, the downloads on their way go on, staged albums go in.
        foreach (var album in await OpenAlbumsAsync(token).ConfigureAwait(false))
            await _albums.WholeAlbums.SubmitAsync(album, null, token).ConfigureAwait(false);
        foreach (var open in (await _jobs.GetOpenAutoReplacementsAsync(token).ConfigureAwait(false)).Select(job => job.Id).ToList())
        {
            if (!await RunJobAsync(open, intent, token).ConfigureAwait(false))
                return QualityReplacementOutcome.Deferred;
        }

        foreach (var album in await OpenAlbumsAsync(token).ConfigureAwait(false))
        {
            if (!await SubmitAsync(album, token).ConfigureAwait(false))
                return QualityReplacementOutcome.Deferred;
        }

        var goal = _offers.Goal;
        foreach (var offer in await _offers.ListAllAsync(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (!offer.HasCopy || offer.Unavailable || await TriedAsync(offer, token).ConfigureAwait(false))
                continue;
            if (await _replacement.LoadAsync(offer, token).ConfigureAwait(false) is not { Copy: { } copy } || Sure(copy, goal) is not { } sure)
                continue;
            // A copy larger than what the day has left stays an offer; a smaller one may still fit.
            var (items, bytes) = await TodayAsync(token).ConfigureAwait(false);
            if (items >= Limit.Items || bytes >= Limit.Bytes)
                return QualityReplacementOutcome.Deferred;
            if (items + sure.Tracks > Limit.Items || bytes + sure.Size > Limit.Bytes)
                continue;
            if (!await PreviousFitAsync(sure.CurrentBytes, token).ConfigureAwait(false))
            {
                _logger.LogInformation("A sure copy stays an offer: the previous copies are full.");
                continue;
            }

            long? album = null;
            var jobs = new List<long>();
            var start = new AutomaticStart(epoch)
            {
                Album = (_, id) => album = id,
                Job = (c, job) =>
                {
                    jobs.Add(job);
                    // The day pays for each track as it is queued.
                    c.Execute("INSERT INTO quality_replacement_budget (day_local, items) VALUES (@day, 1) ON CONFLICT (day_local) DO UPDATE SET items = items + 1",
                        ("@day", Today));
                    // The offer is tried once its whole queue is there: with the download of a single track, with the last track of an album. A
                    // start cut off before stays untried, and the next run tries it again.
                    if (jobs.Count == sure.Tracks)
                        Remember(c, offer, sure, album, offer is TrackQualityOffer ? job : null);
                },
            };
            BetterCopyStart? started;
            await using (var step = await StartStepAsync(token).ConfigureAwait(false))
            {
                if (step is null)
                    return QualityReplacementOutcome.Deferred;
                started = await _replacement.StartAsync(copy, step.Token, start).ConfigureAwait(false);
            }

            if (started != BetterCopyStart.Queued || jobs.Count == 0)
                continue;
            Changed?.Invoke();
            foreach (var job in jobs)
            {
                if (!await RunJobAsync(job, intent, token).ConfigureAwait(false))
                    return QualityReplacementOutcome.Deferred;
            }

            if (album is { } whole && !await SubmitAsync(whole, token).ConfigureAwait(false))
                return QualityReplacementOutcome.Deferred;
        }

        return QualityReplacementOutcome.Done;
    }

    // The automatic albums that are not settled yet.
    private Task<IReadOnlyList<long>> OpenAlbumsAsync(CancellationToken token) => _writer.Database.ReadAsync<IReadOnlyList<long>>(c => c.Query(
        "SELECT id FROM album_replacement WHERE grant_epoch IS NOT NULL AND state IN ('downloading', 'submitted') ORDER BY id", r => r.GetInt64(0)), token);

    // Puts a staged album in place of its files in a step of its own, where the journal asks the guard once more; false when the run must stop.
    private async Task<bool> SubmitAsync(long album, CancellationToken token)
    {
        await using var step = await StartStepAsync(token).ConfigureAwait(false);
        if (step is null)
            return false;
        await _albums.WholeAlbums.SubmitAsync(album, CommitGuard, step.Token).ConfigureAwait(false);
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// The check the journal makes in the transaction that takes the files of an automatic replacement: the work still runs, the phone still
    /// lets it, its permission is the one it started with, and the previous copies can take the files.
    /// </summary>
    /// <param name="c">
    /// The connection of the transaction.
    /// </param>
    /// <param name="tracks">
    /// The tracks whose files would go to the previous copies.
    /// </param>
    /// <param name="epoch">
    /// The permission of the run.
    /// </param>
    /// <param name="token">
    /// The run.
    /// </param>
    /// <returns>
    /// Why the files stay, or <see langword="null"/> when they may be taken.
    /// </returns>
    internal string? Guard(SqliteConnection c, IReadOnlyList<long> tracks, long epoch, CancellationToken token)
    {
        if (token.IsCancellationRequested || !_calm.IsCalm || !ConditionsHold || !_services.AlbumQuality.Enabled || !Grant.IsCurrent(c, epoch))
            return FileSwapService.Deferred;
        var retired = tracks.Sum(track => c.Scalar<long?>("""
            SELECT f.size FROM track_file tf JOIN file f ON f.id = tf.file_id WHERE tf.track_id = @t AND tf.is_primary = 1
            """, ("@t", track)) ?? 0);
        return FileSwapService.PreviousBytes(c, tracks) + retired > PreviousCopiesLimit ? FileSwapService.PreviousFull : null;
    }

    // One download in a step of its own; false when the run must stop: the day, the phone or a download of the owner.
    private async Task<bool> RunJobAsync(long id, OutboundIntent intent, CancellationToken token)
    {
        if (await _jobs.GetAsync(id).ConfigureAwait(false) is not { IsFinished: false, RunsAtNight: true })
            return true;
        if (await _jobs.HasOwnerWorkAsync(token).ConfigureAwait(false))
            return false;
        UpgradeRunEnd end;
        await using (var step = await StartStepAsync(token).ConfigureAwait(false))
        {
            if (step is null)
                return false;
            var transfer = new UpgradeTransfer(intent, step.Budget);
            end = Run is { } run ? await run(id, transfer, step.Token).ConfigureAwait(false)
                : _runner is null ? UpgradeRunEnd.Finished
                : await _runner.RunRecheckAsync(id, transfer, step.Token).ConfigureAwait(false);
        }

        // A copy that waits for the owner (another file, a sign-in) waits for nobody: nobody sees it. It is withdrawn, and its offer says the
        // copy is out of reach. A source switched off is no fault of the copy: the download goes, the offer stays for the owner as it was. What
        // the work resumes by itself (the space, the access) stays.
        if (await _jobs.GetAsync(id).ConfigureAwait(false) is { State: DownloadState.WaitingForUser } waiting
            && waiting.Reason is not (DownloadReason.LowSpace or DownloadReason.FileAccessRequired))
        {
            // The download keeps its cause, out of reach or its source off: an album it belongs to tells its offer so.
            var sourceOff = waiting.Reason == DownloadReason.SourceDisabled;
            if (!sourceOff)
                await MarkLostAsync(id, token).ConfigureAwait(false);
            await _downloads.WithdrawAsync([id], sourceOff ? DownloadReason.SourceDisabled : DownloadReason.PeerUnavailable).ConfigureAwait(false);
        }
        else if (await _jobs.GetAsync(id).ConfigureAwait(false) is { State: DownloadState.Failed or DownloadState.Cancelled, Reason: var reason }
            && reason is not (DownloadReason.TargetRevoked or DownloadReason.TargetChanged or DownloadReason.TargetRemoved or DownloadReason.SourceDisabled))
        {
            await MarkLostAsync(id, token).ConfigureAwait(false);
        }

        token.ThrowIfCancellationRequested();
        return end is UpgradeRunEnd.Finished or UpgradeRunEnd.Ended;
    }

    // The offer of a single track whose automatic copy did not come says so; an album says it through its replacement.
    private async Task MarkLostAsync(long job, CancellationToken token)
    {
        var marked = await _writer.ExecuteAsync(c => c.Execute("""
            UPDATE track_quality_offer SET unavailable_at = @now WHERE unavailable_at IS NULL AND EXISTS (SELECT 1 FROM quality_replacement q
                WHERE q.job_id = @job AND q.track_id = track_quality_offer.track_id AND q.found_at = track_quality_offer.found_at)
            """, ("@now", Now), ("@job", job)), token).ConfigureAwait(false);
        if (marked > 0)
            _offers.Refresh();
    }

    private async Task<ITransferStep?> StartStepAsync(CancellationToken token)
    {
        if (Step is { } step)
            return await step(token).ConfigureAwait(false);
        if (_conditions is null || _meter is null || _network is null)
            return null;
        return await UpgradeStep.StartAsync(this, Limit.Bytes, _meter, _conditions, _network, _time, _logger, token).ConfigureAwait(false) is { } started
            ? new UpgradeTransferStep(started) : null;
    }

    /// <summary>
    /// Whether a copy of an album is sure enough to replace the files without a press: it has every track of the album, each within three
    /// seconds of the length of the track's file, and it is a gain for every one of them under «Достаточное качество». An album of which some
    /// tracks already reach the goal stays an offer: it would be replaced only in part.
    /// </summary>
    /// <param name="album">
    /// The album as it is now.
    /// </param>
    /// <param name="stored">
    /// The copy the offer keeps.
    /// </param>
    /// <param name="goal">
    /// «Достаточное качество».
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a sure copy.
    /// </returns>
    internal static bool IsSure(AlbumCopyFacts album, StoredAlbumCopy stored, QualityGoal goal)
    {
        var matches = stored.Candidate.Matches;
        var paired = stored.Pairs.Where(pair => matches.ContainsKey(pair.Key)).ToList();
        if (!AlbumReplacement.IsComplete(album.Tracks.Select(track => track.TrackId).ToList(), paired.Select(pair => pair.Value).ToList()))
            return false;
        if (AlbumBetterCopy.Candidates(stored.Edition, [stored.Candidate]).FirstOrDefault() is not { IsPartial: false } candidate)
            return false;
        foreach (var (position, trackId) in paired)
        {
            var track = album.Tracks.First(track => track.TrackId == trackId);
            if (track.DurationMs is not { } wanted || matches[position].DurationMs is not { } found
                || Math.Abs(wanted - found) > DiscographyMatching.DurationToleranceMs
                || Replacement.Decide(track.Quality, candidate.Quality, goal).Outcome < ReplacementOutcome.Gain)
                return false;
        }

        return true;
    }

    /// <summary>
    /// Whether a copy of a single track is sure enough to replace the file without a press: it is the same recording of the same version, its
    /// length is known and within three seconds of the file's, and it sounds better than «Достаточное качество» asks of the track now.
    /// </summary>
    /// <param name="track">
    /// The track as it is now.
    /// </param>
    /// <param name="candidate">
    /// The copy as the replacement weighs it.
    /// </param>
    /// <param name="copy">
    /// What its source shows of it.
    /// </param>
    /// <param name="goal">
    /// «Достаточное качество».
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a sure copy.
    /// </returns>
    internal static bool IsSure(TrackCopyFacts track, CopyCandidate candidate, Search.Online.NormalizedCopy copy, QualityGoal goal) =>
        track.DurationMs is not null && copy.Raw.DurationMs is not null && BetterCopySearch.Matches(track, copy)
        && (candidate.Version is null || candidate.Version == track.Version)
        && Replacement.Decide(track.Quality, candidate.Quality, goal).Outcome >= ReplacementOutcome.Gain;

    // A sure copy: what it costs the day (its tracks and its bytes), what its files would add to the previous copies, and the qualities the
    // list «Заменено автоматически» names.
    private sealed record SureCopy(int Tracks, long Size, long CurrentBytes, QualityFacts Quality, string PreviousQuality);

    private SureCopy? Sure(OfferCopy copy, QualityGoal goal)
    {
        if (copy is { Album: { } album, AlbumCopy: { } stored })
        {
            if (!IsSure(album, stored, goal))
                return null;
            var quality = AlbumBetterCopy.Candidates(stored.Edition, [stored.Candidate])[0].Quality;
            return new SureCopy(album.Tracks.Count, stored.Candidate.Size, album.Tracks.Sum(track => track.Quality.SizeBytes ?? 0), quality,
                album.QualityFor(goal).Caption);
        }

        if (copy is { Track: { } track, TrackCopy: { } single })
        {
            var (candidate, normalized) = _albums.Tracks.StoredCandidate(track, single);
            if (!IsSure(track, candidate, normalized, goal))
                return null;
            var size = candidate.SizeBytes ?? DiscographyMatching.TrackEstimate(normalized.Raw.DurationMs, (int)(candidate.Quality.Kbps ?? 320));
            return new SureCopy(1, size, track.Quality.SizeBytes ?? 0, candidate.Quality, track.Quality.Caption);
        }

        return null;
    }

    // The previous copies keep what is replaced for a month: a store that cannot take the files leaves the offer an offer. The journal asks
    // again when it takes them (Guard).
    private async Task<bool> PreviousFitAsync(long bytes, CancellationToken token) =>
        await _writer.Database.ReadAsync(c => FileSwapService.PreviousBytes(c, []), token).ConfigureAwait(false) + bytes <= PreviousCopiesLimit;

    // An offer is tried by itself once: a copy that did not come stays an offer for the owner.
    private Task<bool> TriedAsync(QualityOffer offer, CancellationToken token) => _writer.Database.ReadAsync(c => c.Scalar<long>(
        """
        SELECT EXISTS (SELECT 1 FROM quality_replacement WHERE (release_id = @r OR track_id = @t) AND found_at = @found)
        """, ("@r", (offer as AlbumQualityOffer)?.ReleaseId), ("@t", (offer as TrackQualityOffer)?.TrackId),
        ("@found", offer.FoundAt.ToUnixTimeMilliseconds())) != 0, token);

    // Keeps the replacement the offer started, in the transaction that records it: the album replacement, or the download of a single track.
    private void Remember(SqliteConnection c, QualityOffer offer, SureCopy sure, long? album, long? job) => c.Execute("""
        INSERT INTO quality_replacement (release_id, track_id, found_at, album_replacement_id, job_id, source, codec, kbps, quality,
            previous_quality, started_at)
        VALUES (@r, @t, @found, @album, @job, @source, @codec, @kbps, @quality, @previous, @now)
        """, ("@r", (offer as AlbumQualityOffer)?.ReleaseId), ("@t", (offer as TrackQualityOffer)?.TrackId),
        ("@found", offer.FoundAt.ToUnixTimeMilliseconds()), ("@album", album), ("@job", job), ("@source", offer.Source), ("@codec", sure.Quality.Codec),
        ("@kbps", sure.Quality.Kbps), ("@quality", sure.Quality.Caption), ("@previous", sure.PreviousQuality), ("@now", Now));

    /// <summary>
    /// What today has spent: the tracks queued (each track of an album is one, as the limits of a day count them) and the traffic.
    /// </summary>
    /// <param name="token">
    /// Stops the read.
    /// </param>
    /// <returns>
    /// The copies and the bytes.
    /// </returns>
    internal async Task<(int Items, long Bytes)> TodayAsync(CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Query("SELECT items, bytes FROM quality_replacement_budget WHERE day_local = @day",
            r => (r.GetInt32(0), r.GetInt64(1)), ("@day", Today)).SingleOrDefault(), token).ConfigureAwait(false);
    }

    /// <inheritdoc />
    Task IDayTraffic.AddAsync(long bytes, bool metered) => bytes <= 0 ? Task.CompletedTask : _writer.ExecuteAsync(c => c.Execute(
        """
        INSERT INTO quality_replacement_budget (day_local, bytes) VALUES (@day, @bytes)
        ON CONFLICT (day_local) DO UPDATE SET bytes = bytes + excluded.bytes
        """, ("@day", Today), ("@bytes", bytes)));

    /// <inheritdoc />
    async Task<long> IDayTraffic.SpentTodayAsync(CancellationToken token) => (await TodayAsync(token).ConfigureAwait(false)).Bytes;

    // The owner who chose «Предлагать» takes back what has not replaced the files yet, album by album: the copies waiting for their switch or
    // in «Нужна проверка» (the journal cancels them and deletes their files), the downloads, and the albums with the tracks already staged.
    private async Task WithdrawAsync()
    {
        try
        {
            var groups = await _swaps.WithdrawRevokedAsync(FileSwapService.UnattendedOperation).ConfigureAwait(false);
            var jobs = await _downloads.WithdrawAutoReplacementsAsync().ConfigureAwait(false);
            var albums = await _albums.WholeAlbums.WithdrawRevokedAsync().ConfigureAwait(false);
            if (groups + jobs + albums > 0)
            {
                _logger.LogInformation("The copies of the automatic replacement were withdrawn with its consent.");
                _offers.Refresh();
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The copies of the automatic replacement could not be withdrawn.");
        }
    }

    /// <summary>
    /// «Заменено автоматически»: what was replaced and can still be brought back, the newest first. The journal of the replaced files tells it:
    /// while every previous copy of it is kept (a month from its retirement), every track still has the file the replacement gave it, and no
    /// return went through. A return that failed or waits keeps the row, so that it can be tried again.
    /// </summary>
    /// <param name="token">
    /// Cancels the read.
    /// </param>
    /// <returns>
    /// The replacements.
    /// </returns>
    public async Task<IReadOnlyList<AutoReplaced>> ListAsync(CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        var kept = (_time.GetUtcNow() - TrashPurger.RetentionPeriod).ToUnixTimeMilliseconds();
        return await _writer.Database.ReadAsync(c => c.Query(
            """
            SELECT * FROM (
                SELECT q.id, q.release_id, q.track_id, coalesce(r.title, coalesce(t.title_override, rec.title), ''),
                    coalesce(ra.name, (SELECT a.name FROM recording_credit rc JOIN artist a ON a.id = rc.artist_id
                        WHERE rc.recording_id = rec.id ORDER BY rc.position LIMIT 1), ''),
                    coalesce(art.sha256, tart.sha256), q.source, q.quality, q.previous_quality, q.started_at,
                    CASE WHEN q.album_replacement_id IS NOT NULL
                        THEN (SELECT ar.swap_id FROM album_replacement ar WHERE ar.id = q.album_replacement_id AND ar.state = 'replaced')
                        ELSE (SELECT s.id FROM file_swap s WHERE s.download_job_id = q.job_id AND s.parent_id IS NULL
                            AND s.state IN ('switched', 'retired', 'done') ORDER BY s.id DESC LIMIT 1) END AS swap
                FROM quality_replacement q
                LEFT JOIN release r ON r.id = q.release_id LEFT JOIN artist ra ON ra.id = r.album_artist_id LEFT JOIN artwork art ON art.id = r.artwork_id
                LEFT JOIN track t ON t.id = q.track_id LEFT JOIN recording rec ON rec.id = t.recording_id
                LEFT JOIN release tr ON tr.id = t.release_id LEFT JOIN artwork tart ON tart.id = tr.artwork_id
                WHERE q.restored_at IS NULL)
            WHERE swap IS NOT NULL
                AND NOT EXISTS (SELECT 1 FROM file_swap s WHERE (s.id = swap OR s.parent_id = swap) AND s.track_id IS NOT NULL
                    AND NOT (s.previous_removed = 0 AND s.trash_path IS NOT NULL AND (s.retired_at IS NULL OR s.retired_at > @kept)))
                AND NOT EXISTS (SELECT 1 FROM file_swap u WHERE u.undo_of = swap AND u.state IN ('switched', 'retired', 'done'))
            ORDER BY 10 DESC, 1 DESC
            """,
            r => new AutoReplaced(r.GetInt64(0), r.GetInt64OrNull(1), r.GetInt64OrNull(2), r.GetString(3), r.GetString(4), r.GetStringOrNull(5),
                r.GetString(6), r.GetString(7), r.GetString(8), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(9)), r.GetInt64(10)),
            ("@kept", kept))
            // An album comes back whole or not at all: one whose track has another file now, or lost its previous copy, is not listed.
            .Where(replaced => _swaps.Restorable(c, replaced.SwapId)).ToList(), token).ConfigureAwait(false);
    }

    /// <summary>
    /// «Вернуть прежнюю»: the files of the album or the track come back from the previous copies, and the check offers it no copy of this quality
    /// again.
    /// </summary>
    /// <param name="replaced">
    /// The replacement.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// What the journal answered: <see cref="FileSwapResult.Switched"/> when the files are back.
    /// </returns>
    public async Task<FileSwapResult> RestoreAsync(AutoReplaced replaced, CancellationToken token = default)
    {
        var result = await (Undo ?? _swaps.UndoAsync)(replaced.SwapId, token).ConfigureAwait(false);
        if (result.Switched || result.Reason == FileSwapService.Removed)
        {
            await _writer.ExecuteAsync(c =>
            {
                c.Execute("UPDATE quality_replacement SET restored_at = @now WHERE id = @id", ("@now", Now), ("@id", replaced.Id));
                if (!result.Switched)
                    return;
                var (codec, kbps) = c.Query("SELECT codec, kbps FROM quality_replacement WHERE id = @id",
                    r => (r.GetString(0), r.GetDoubleOrNull(1)), ("@id", replaced.Id)).Single();
                // The owner said no to this quality: the check offers only a copy better than it.
                if (replaced.ReleaseId is { } release)
                {
                    c.Execute("""
                        INSERT INTO album_quality_check (release_id, refused_codec, refused_kbps) VALUES (@r, @codec, @kbps)
                        ON CONFLICT (release_id) DO UPDATE SET refused_codec = excluded.refused_codec, refused_kbps = excluded.refused_kbps
                        """, ("@r", release), ("@codec", codec), ("@kbps", kbps));
                    c.Execute("DELETE FROM album_quality_offer WHERE release_id = @r", ("@r", release));
                }
                else if (replaced.TrackId is { } track)
                {
                    c.Execute("""
                        INSERT INTO track_quality_check (track_id, refused_codec, refused_kbps) VALUES (@t, @codec, @kbps)
                        ON CONFLICT (track_id) DO UPDATE SET refused_codec = excluded.refused_codec, refused_kbps = excluded.refused_kbps
                        """, ("@t", track), ("@codec", codec), ("@kbps", kbps));
                    c.Execute("DELETE FROM track_quality_offer WHERE track_id = @t", ("@t", track));
                }
            }, token).ConfigureAwait(false);
            Changed?.Invoke();
            _offers.Refresh();
        }

        return result;
    }

    private long Now => _time.GetUtcNow().ToUnixTimeMilliseconds();

    private string Today => _time.GetLocalNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}

/// <summary>
/// A step of the work without a press: its budget and the token that ends it.
/// </summary>
internal interface ITransferStep : IAsyncDisposable
{
    /// <summary>
    /// What the step may still spend.
    /// </summary>
    ITransferBudget Budget { get; }

    /// <summary>
    /// Cancelled when the step must end.
    /// </summary>
    CancellationToken Token { get; }
}

// The step of the upgrades: the day, the charger and the network the system counts.
internal sealed class UpgradeTransferStep(UpgradeStep step) : ITransferStep
{
    public ITransferBudget Budget => step;

    public CancellationToken Token => step.Token;

    public ValueTask DisposeAsync() => step.DisposeAsync();
}
