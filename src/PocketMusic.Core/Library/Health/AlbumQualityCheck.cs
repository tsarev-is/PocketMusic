using Microsoft.Extensions.Logging;
using PocketMusic.Core.Background;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Search.Matching;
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
/// «Искать альбомы в лучшем качестве»: looks for a better copy of each downloaded album about once a month, a few albums a day, and keeps
/// what it finds as an offer. It downloads and replaces nothing. An album whose copy cannot be improved costs no request, and a search the
/// sources did not answer is no check.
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

    // The best copy that may be offered for a lossy album. What it would not improve is not searched.
    private static readonly CopyCandidate Best = new(new CandidateRef("best"), "", new QualityFacts("mp3", 320) { Evidence = QualityEvidence.Declared });

    private readonly SemaphoreSlim _turn = new(1, 1);

    /// <summary>
    /// The search of the copies of an album (tests answer for the sources).
    /// </summary>
    internal Func<AlbumCopyFacts, CancellationToken, Task<AlbumCopyChoices>> Search { get; init; } = albums.SearchAsync;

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
        var limited = false;
        intent.MayDispatch = () => calm.IsCalm;
        intent.MayAsk = _ => !limited;
        intent.Limited = (_, _) => limited = true;
        var started = time.GetTimestamp();
        var now = time.GetUtcNow();
        // A run the owner has started does not count what the day has asked already.
        var asked = OwnerRun.IsAsked ? 0 : await offers.AskedSinceAsync(now - Day, token).ConfigureAwait(false);
        var looks = 0;
        foreach (var due in await offers.DueAsync(now - Term, token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            // Until the files are measured nothing is weighed: the album waits for its turn.
            if (await albums.ReadAlbumAsync(due.ReleaseId, token).ConfigureAwait(false) is not { } album
                || QualityTarget.Of(album.Quality) == TargetState.Undetermined)
                continue;
            if (Better(album, [Best]) is null)
            {
                await offers.SaveAsync(due, asked: false, album.Quality, null).ConfigureAwait(false);
                continue;
            }

            if (asked >= PerDay || looks >= Looks)
                return AlbumQualityOutcome.Done;
            if (isWarm?.Invoke() == true || time.GetElapsedTime(started) > Portion)
                return AlbumQualityOutcome.Deferred;
            if (looks++ > 0)
                await Task.Delay(Pause, time, token).ConfigureAwait(false);
            var found = await SearchAsync(album, intent, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!calm.IsCalm)
                return AlbumQualityOutcome.Deferred;
            if (limited || found is null || found.Prepared is { SearchFailed: true } && found.Choices.Offered.Count == 0)
            {
                asked++;
                await offers.SaveFailureAsync(due.ReleaseId).ConfigureAwait(false);
                if (limited)
                {
                    logger.LogInformation("A source limits the requests: the check of the albums goes on another day.");
                    return AlbumQualityOutcome.Done;
                }

                continue;
            }

            asked++;
            var better = Pick(found.Choices, due.Refused);
            logger.LogInformation("Album {Release} was checked for a better copy: {Found}.", due.ReleaseId, better?.Quality.Caption ?? "none");
            await offers.SaveAsync(due, asked: true, album.Quality, better).ConfigureAwait(false);
        }

        return AlbumQualityOutcome.Done;
    }

    // Every request of the search goes out under the consent, also those the search makes for a press of the owner.
    private async Task<AlbumCopyChoices?> SearchAsync(AlbumCopyFacts album, OutboundIntent intent, CancellationToken token)
    {
        using var scope = OutboundIntent.BeginAutomatic(new AutomaticWork(() => Grant.Enabled, () => calm.IsCalm) { Intent = intent });
        try
        {
            return await Search(album, token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            logger.LogInformation("The copies of album {Release} could not be searched ({ErrorType}).", album.ReleaseId, exception.GetType().Name);
            return null;
        }
    }

    private static CopyCandidate? Better(AlbumCopyFacts album, IReadOnlyList<CopyCandidate> candidates) =>
        Pick(BetterCopyChoices.Choose(album.Quality, null, candidates, new HashSet<string>()), null);

    // The best row of the sheet that has the whole album; after «Не предлагать» only one that improves on the refused quality.
    private static CopyCandidate? Pick(BetterCopyChoices choices, QualityFacts? refused) => choices.State != BetterCopyState.Offered ? null
        : choices.Offered.Where(choice => !choice.Candidate.IsPartial && (refused is null || Replacement.Decide(refused, choice.Candidate.Quality).Outcome > ReplacementOutcome.Tie))
            .OrderByDescending(choice => choice.Decision.Outcome).FirstOrDefault()?.Candidate;
}
