using Microsoft.Extensions.Logging;
using PocketMusic.Core.Background;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources.Soulseek;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// How a run of the check of the albums ended.
/// </summary>
public enum AlbumQualityOutcome
{
    /// <summary>
    /// The albums of the day were looked at, or none is due.
    /// </summary>
    Done,

    /// <summary>
    /// Without the consent, or with every source switched off: nothing was asked.
    /// </summary>
    Disabled,

    /// <summary>
    /// The app is on the screen, music plays, the network or the phone is not right, or the time of the run is over: the rest waits for the next
    /// run, which comes soon.
    /// </summary>
    Deferred,
}

/// <summary>
/// «Искать альбомы в лучшем качестве»: looks for a better copy of each album of the library (downloaded, imported or found in a folder) and of
/// each single track about once a month, a few of each a day, and keeps what it finds as an offer with the copy itself. It downloads and
/// replaces nothing. What reaches «Достаточное качество» costs no request, and a search the sources did not answer is no check.
/// </summary>
/// <param name="offers">
/// The offers and the times of the checks.
/// </param>
/// <param name="albums">
/// The search of the copies of an album.
/// </param>
/// <param name="services">
/// The consent and the switches of the sources.
/// </param>
/// <param name="calm">
/// The moments when the app is not on the screen, no music plays and the network costs nothing.
/// </param>
/// <param name="time">
/// The clock.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
/// <param name="soulseek">
/// The client of Soulseek, asked when it is on and signed in.
/// </param>
/// <param name="isWarm">
/// Whether the phone is too warm for work nobody waits for.
/// </param>
public sealed class AlbumQualityCheck(AlbumQualityOffers offers, AlbumBetterCopy albums, ExternalServices services, BackgroundCalm calm, TimeProvider time,
    ILogger<AlbumQualityCheck> logger, SoulseekSession? soulseek = null, Func<bool>? isWarm = null)
{
    /// <summary>
    /// How long an album is left alone after a check that came to an answer.
    /// </summary>
    public static readonly TimeSpan Term = TimeSpan.FromDays(30);

    /// <summary>
    /// The albums the sources are asked about in a day: 150 in a month.
    /// </summary>
    public const int PerDay = 5;

    // A day of a job that Android runs a little earlier or later each time.
    private static readonly TimeSpan Day = TimeSpan.FromHours(20);

    // Between two albums.
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(20);

    // The system stops a job after about ten minutes, and the check of the new releases runs in the same one.
    private static readonly TimeSpan Portion = TimeSpan.FromMinutes(6);

    // An album that is not whole costs at most one request to MusicBrainz and is not counted as asked: a run looks at so many in all.
    private const int Looks = 20;

    // The single tracks read at once to put aside those that need no request.
    private const int Batch = 200;

    private readonly SemaphoreSlim _turn = new(1, 1);

    /// <summary>
    /// The search of the copies of an album (tests answer for the sources).
    /// </summary>
    internal Func<AlbumCopyFacts, CancellationToken, Task<AlbumCopyChoices>> Search { get; init; } = albums.SearchAsync;

    /// <summary>
    /// The search of the copies of a single track, the last answer of the sources (tests answer for them).
    /// </summary>
    internal Func<TrackCopyFacts, CancellationToken, Task<BetterCopySnapshot>>? TrackSearch { get; init; }

    private Task<BetterCopySnapshot> SearchTrack(TrackCopyFacts track, CancellationToken token) =>
        TrackSearch is { } search ? search(track, token) : SearchTrackOnce(track, token);

    private OperationGrant Grant => services.AlbumQuality;

    private bool HasSource => services.IsEnabled(OutboundProvider.YouTubeMusic) || services.IsEnabled(OutboundProvider.Bandcamp) || soulseek is { CanUse: true };

    /// <summary>
    /// Looks at the albums whose turn came.
    /// </summary>
    /// <param name="token">
    /// Stops the run at once; the album it was looking at keeps its turn.
    /// </param>
    /// <returns>
    /// How the run ended.
    /// </returns>
    public async Task<AlbumQualityOutcome> RunAsync(CancellationToken token)
    {
        await Grant.Ready.WaitAsync(token).ConfigureAwait(false);
        // The job may start the process: without the account read, an album would count as checked without Soulseek.
        if (Grant.Enabled && soulseek is not null)
            await soulseek.Ready.WaitAsync(token).ConfigureAwait(false);
        if (!Grant.Enabled || !HasSource)
            return AlbumQualityOutcome.Disabled;
        if (!calm.IsCalm)
            return AlbumQualityOutcome.Deferred;
        await _turn.WaitAsync(token).ConfigureAwait(false);
        using var watch = calm.Begin(token);
        try
        {
            if (await Grant.StartAsync(wifiOnly: true, watch.Token, tariffFree: true).ConfigureAwait(false) is not { } intent)
                return AlbumQualityOutcome.Disabled;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(watch.Token, intent.OwnerCancellation);
            return await WorkAsync(intent, stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // The app came to the screen, music began, the network changed, or the owner switched the check off.
            return Grant.Enabled ? AlbumQualityOutcome.Deferred : AlbumQualityOutcome.Disabled;
        }
        finally
        {
            _turn.Release();
        }
    }

    private async Task<AlbumQualityOutcome> WorkAsync(OutboundIntent intent, CancellationToken token)
    {
        var run = new Run(intent, time.GetTimestamp(), albums.Goal);
        intent.MayDispatch = () => calm.IsCalm;
        intent.MayAsk = _ => !run.Limited;
        intent.Limited = (_, _) => run.Limited = true;
        var now = time.GetUtcNow();
        // A run the owner has started does not count what the day has asked already. Albums and single tracks have a day each.
        var asked = OwnerRun.IsAsked ? 0 : await offers.AskedSinceAsync(now - Day, token).ConfigureAwait(false);
        if (await AlbumsAsync(run, asked, now, token).ConfigureAwait(false) is { } ended)
            return ended;
        asked = OwnerRun.IsAsked ? 0 : await offers.TracksAskedSinceAsync(now - Day, token).ConfigureAwait(false);
        return await TracksAsync(run, asked, now, token).ConfigureAwait(false) ?? AlbumQualityOutcome.Done;
    }

    // The albums of the day; null when the day of the albums is over and the single tracks may go on.
    private async Task<AlbumQualityOutcome?> AlbumsAsync(Run run, long asked, DateTimeOffset now, CancellationToken token)
    {
        var goal = run.Goal;
        foreach (var due in await offers.DueAsync(now - Term, goal, token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            // Until the files are measured nothing is weighed: the album waits for its turn, also while the container of a file tells a bitrate
            // the analysis has not measured yet, or could not measure. An album whose every track reaches «Достаточное качество» costs no request.
            if (await albums.ReadAlbumAsync(due.ReleaseId, token).ConfigureAwait(false) is not { } album
                || album.Tracks.Any(track => track.Unmeasured) || QualityTarget.Of(album.QualityFor(goal), goal) == TargetState.Undetermined)
                continue;
            if (!CanSoundBetter(album, goal))
            {
                await offers.SaveAsync(due, asked: false, album.QualityFor(goal), null, goal).ConfigureAwait(false);
                continue;
            }

            if (asked >= PerDay || run.Looks >= Looks)
                return null;
            if (await StepAsync(run, token).ConfigureAwait(false) is { } stop)
                return stop;
            var found = await SearchAsync(() => Search(album, token), run.Intent, album.ReleaseId, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!calm.IsCalm)
                return AlbumQualityOutcome.Deferred;
            asked++;
            if (run.Limited || found is null || found.Prepared is { SearchFailed: true } && found.Choices.Offered.Count == 0)
            {
                await offers.SaveFailureAsync(due.ReleaseId).ConfigureAwait(false);
                if (run.Limited)
                    return Limited();
                continue;
            }

            var better = found.Choices.Best(due.Refused, goal)?.Candidate;
            logger.LogInformation("Album {Release} was checked for a better copy: {Found}.", due.ReleaseId, better?.Quality.Caption ?? "none");
            await offers.SaveAsync(due, asked: true, album.QualityFor(goal), better, goal, better is null ? null : AlbumBetterCopy.Keep(found, better))
                .ConfigureAwait(false);
        }

        return null;
    }

    // The single tracks: a track without an album, or the only track of its album. Those that reach the goal are put aside in portions, with no
    // request.
    private async Task<AlbumQualityOutcome?> TracksAsync(Run run, long asked, DateTimeOffset now, CancellationToken token)
    {
        var goal = run.Goal;
        foreach (var batch in (await offers.DueTracksAsync(now - Term, goal, token).ConfigureAwait(false)).Chunk(Batch))
        {
            token.ThrowIfCancellationRequested();
            var facts = await albums.Tracks.ReadTracksAsync(batch.Select(due => due.TrackId).ToList(), token).ConfigureAwait(false);
            // A track not measured waits for its turn, also while its container tells a bitrate the analysis has not measured, or could not
            // measure; one whose file changed meanwhile is due again with its new file.
            var weighed = batch.Select(due => (Due: due, Track: facts.GetValueOrDefault(due.TrackId)))
                .Where(x => x.Track is { Unmeasured: false } track && track.FileId == x.Due.FileId
                    && QualityTarget.Of(track.Quality, goal) != TargetState.Undetermined)
                .ToList();
            await offers.SaveSkippedAsync([.. weighed.Where(x => !CanSoundBetter(x.Track!.Quality, goal)).Select(x => x.Due)], goal).ConfigureAwait(false);
            foreach (var (due, track) in weighed.Where(x => CanSoundBetter(x.Track!.Quality, goal)))
            {
                if (asked >= PerDay || run.Looks >= Looks)
                    return AlbumQualityOutcome.Done;
                if (await StepAsync(run, token).ConfigureAwait(false) is { } stop)
                    return stop;
                var found = await SearchAsync(() => SearchTrack(track!, token), run.Intent, track!.TrackId, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!calm.IsCalm)
                    return AlbumQualityOutcome.Deferred;
                asked++;
                if (run.Limited || found is null || found.Offline || !found.Sources.Any(source => source.Status == SourceStatus.Done))
                {
                    await offers.SaveTrackFailureAsync(due.TrackId).ConfigureAwait(false);
                    if (run.Limited)
                        return Limited();
                    continue;
                }

                var better = found.Choices.Best(due.Refused, goal)?.Candidate;
                logger.LogInformation("Track {Track} was checked for a better copy: {Found}.", due.TrackId, better?.Quality.Caption ?? "none");
                var copy = better is not null && found.Copies.TryGetValue(better.Ref.Key, out var kept) ? new StoredTrackCopy(kept.Raw, better.Source) : null;
                await offers.SaveTrackAsync(due, asked: true, track.Quality, better, goal, copy).ConfigureAwait(false);
            }
        }

        return null;
    }

    // Before each request: the heat and the time of the run, and a pause between two of them.
    private async Task<AlbumQualityOutcome?> StepAsync(Run run, CancellationToken token)
    {
        if (isWarm?.Invoke() == true || time.GetElapsedTime(run.Started) > Portion)
            return AlbumQualityOutcome.Deferred;
        if (run.Looks++ > 0)
            await Task.Delay(Pause, time, token).ConfigureAwait(false);
        return null;
    }

    private AlbumQualityOutcome Limited()
    {
        logger.LogInformation("A source limits the requests: the check of the albums goes on another day.");
        return AlbumQualityOutcome.Done;
    }

    // Every request of the search goes out under the consent, also those the search makes for a press of the owner.
    private async Task<T?> SearchAsync<T>(Func<Task<T>> search, OutboundIntent intent, long id, CancellationToken token) where T : class
    {
        using var scope = OutboundIntent.BeginAutomatic(new AutomaticWork(() => Grant.Enabled, () => calm.IsCalm) { Intent = intent });
        try
        {
            return await search().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            logger.LogInformation("The copies of {Id} could not be searched ({ErrorType}).", id, exception.GetType().Name);
            return null;
        }
    }

    // The search of a single track: the sheet «Найти копию лучше» of a track, until the sources answered.
    private async Task<BetterCopySnapshot> SearchTrackOnce(TrackCopyFacts track, CancellationToken token)
    {
        BetterCopySnapshot? last = null;
        await foreach (var snapshot in albums.Tracks.SearchAsync(track, token).ConfigureAwait(false))
            last = snapshot;
        return last ?? throw new InvalidOperationException("The search gave no answer.");
    }

    // What one run shares between the albums and the tracks.
    private sealed class Run(OutboundIntent intent, long started, QualityGoal goal)
    {
        public OutboundIntent Intent { get; } = intent;

        public long Started { get; } = started;

        public QualityGoal Goal { get; } = goal;

        public int Looks { get; set; }

        public bool Limited { get; set; }
    }

    /// <summary>
    /// Whether a better copy can be worth a request: the file is below «Достаточное качество», its codec has no target, or it is the sound of a
    /// clip.
    /// </summary>
    /// <param name="quality">
    /// The quality of the album or the track.
    /// </param>
    /// <param name="goal">
    /// The goal of the owner.
    /// </param>
    /// <returns>
    /// <see langword="false"/> for a file that reaches the goal or is not measured yet.
    /// </returns>
    internal static bool CanSoundBetter(QualityFacts quality, QualityGoal goal) =>
        QualityTarget.Of(quality, goal) is TargetState.Below or TargetState.NoTarget || quality.FromClip && QualityTarget.Of(quality, goal) == TargetState.Reached;

    /// <summary>
    /// Whether an album could sound better under a goal: one of its tracks could, whatever the others are.
    /// </summary>
    /// <param name="album">
    /// The album.
    /// </param>
    /// <param name="goal">
    /// The goal of the owner.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when a track is below the goal.
    /// </returns>
    internal static bool CanSoundBetter(AlbumCopyFacts album, QualityGoal goal) => album.Tracks.Any(track => CanSoundBetter(track.Quality, goal));
}
