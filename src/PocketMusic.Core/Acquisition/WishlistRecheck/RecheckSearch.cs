using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.Core.Upgrades;

namespace PocketMusic.Core.Acquisition.WishlistRecheck;

/// <summary>
/// What a nightly check of a track found.
/// </summary>
/// <param name="State">
/// The state the item gets.
/// </param>
/// <param name="Copy">
/// The sure copy to download, or the best one below the target.
/// </param>
/// <param name="Options">
/// The copies the owner chooses from.
/// </param>
internal sealed record RecheckFind(WishlistSearchState State, NormalizedCopy? Copy, IReadOnlyList<WishlistOption> Options)
{
    internal static RecheckFind Nothing(bool unanswered) => new(unanswered ? WishlistSearchState.Unavailable : WishlistSearchState.NoSource, null, []);
}

/// <summary>
/// The search of copies of a nightly check: the artist and the title go to YouTube Music, SoundCloud and Bandcamp, and to Soulseek only
/// while the client is connected for another reason; what comes back is decided together.
/// </summary>
public sealed class RecheckSearch(OnlineSearch online, WishlistStore wishlist, ReplacementRejections rejections, RecheckSources sources, IAppSettings settings,
    TimeProvider time, ILogger<RecheckSearch> logger, SoulseekSession? soulseek = null, IUpgradeProbe? probe = null)
{
    // The versions the matcher lets through and the owner has to choose; the others it refuses itself. A remaster or a radio edit is an
    // edition of the same song.
    private const RecordingVersion Derived = RecordingVersion.Remix | RecordingVersion.Acoustic | RecordingVersion.Extended;

    /// <summary>
    /// «Достаточное качество» of the owner.
    /// </summary>
    internal QualityGoal Goal => QualitySettings.GoalOf(settings);

    /// <summary>
    /// The sources that are on and may be asked now.
    /// </summary>
    internal IReadOnlyList<ISearchSource> Open => online.Sources.Where(source => IsAsked(source.Provider) && source.IsEnabled && sources.MayAsk(source.Provider)).ToList();

    /// <summary>
    /// Looks for copies of a wish that is not in the collection.
    /// </summary>
    /// <param name="item">
    /// The wish.
    /// </param>
    /// <param name="intent">
    /// The permission of the pass.
    /// </param>
    /// <param name="token">
    /// Stops the requests.
    /// </param>
    /// <returns>
    /// What was found.
    /// </returns>
    internal async Task<RecheckFind> FindAsync(WishlistItem item, OutboundIntent intent, CancellationToken token)
    {
        var target = WishlistDownloads.QueryOf(item);
        var refused = await wishlist.RejectedAsync(item.Id).ConfigureAwait(false);
        var (copies, unanswered) = await AskAsync(item, target, refused, intent, token).ConfigureAwait(false);
        // A remix of the right length passes the matcher: it is offered, never taken for the song.
        var plain = copies.Where(copy => !IsDerived(target, copy)).ToList();
        var decision = KnownTargetMatcher.Decide(target, plain);
        NormalizedCopy? below = null;
        IReadOnlyList<TargetOption> unknown = [];
        if (decision.Outcome == TargetOutcome.Accept)
        {
            var best = decision.Options[0].Copy;
            if (item.Mode == WishlistMode.Any)
                return new(WishlistSearchState.Found, best, []);
            // Another copy of the same recording may reach the target where the best ranked one does not.
            var same = await WithFormatsAsync(plain.Where(copy => RecordingClusterer.SameRecording(best, copy)), intent, token).ConfigureAwait(false);
            if (same.FirstOrDefault(copy => ReachesTarget(copy, Goal)) is { } better)
                return new(WishlistSearchState.Found, better, []);
            below = same.FirstOrDefault(copy => WishlistOption.QualityOf(copy.Raw) is not null);
            unknown = same.Where(copy => WishlistOption.QualityOf(copy.Raw) is null).Select(copy => decision.Options[0] with { Copy = copy }).ToList();
        }

        // Nothing is sure enough to download: what a connected Soulseek has is only offered.
        var options = decision.Outcome switch
        {
            // A copy of the recording whose format nobody tells is the choice of the owner, when no other is known.
            TargetOutcome.Accept => below is null ? unknown : [],
            TargetOutcome.Choose => decision.Options,
            _ => KnownTargetMatcher.Decide(target, copies).Options,
        };
        var peers = KnownTargetMatcher.Decide(target, (await PeersAsync(item, refused, intent, token).ConfigureAwait(false))
            .Where(copy => item.Mode == WishlistMode.Any || ReachesTarget(copy, Goal))).Options;
        var offered = options.Concat(peers).OrderByDescending(option => option.Identity).Take(KnownTargetMatcher.MaxOptions)
            .Select(option => WishlistOption.Of(item, option.Copy, option.Version)).ToList();
        if (offered.Count > 0)
            return new(WishlistSearchState.NeedsChoice, null, offered);
        return below is not null ? new(WishlistSearchState.BelowTarget, below, []) : RecheckFind.Nothing(unanswered);
    }

    /// <summary>
    /// Looks for a better copy of a wish «Копия лучше» whose file in the collection is below the target: the rules of «Найти копию лучше»,
    /// and only a sure copy that reaches the target.
    /// </summary>
    /// <param name="item">
    /// The wish.
    /// </param>
    /// <param name="track">
    /// The track with its measured file.
    /// </param>
    /// <param name="intent">
    /// The permission of the pass.
    /// </param>
    /// <param name="token">
    /// Stops the requests.
    /// </param>
    /// <returns>
    /// What was found, and the candidate for the replacement.
    /// </returns>
    internal async Task<(RecheckFind Find, CopyCandidate? Candidate)> FindBetterAsync(WishlistItem item, UpgradeTrack track, OutboundIntent intent,
        CancellationToken token)
    {
        var facts = track.Facts;
        var target = new MatchQuery(facts.Title, facts.Artists, facts.DurationMs);
        var refused = await wishlist.RejectedAsync(item.Id).ConfigureAwait(false);
        var (copies, unanswered) = await AskAsync(item, target, refused, intent, token).ConfigureAwait(false);
        var plain = copies.Where(copy => !IsDerived(target, copy)).ToList();
        var decision = KnownTargetMatcher.Decide(target, plain);
        var options = decision.Options;
        if (decision.Outcome == TargetOutcome.Accept)
        {
            var same = await WithFormatsAsync(plain.Where(copy => RecordingClusterer.SameRecording(decision.Options[0].Copy, copy) && BetterCopySearch.Matches(facts, copy)),
                intent, token).ConfigureAwait(false);
            var goal = Goal;
            var weighed = same.Where(copy => ReachesTarget(copy, goal)).Select(copy => (Copy: copy, Candidate: CandidateOf(copy)))
                .Where(x => BetterCopyChoices.SameVersion(facts.Version, x.Candidate.Version))
                .Select(x => (x.Copy, x.Candidate, Decision: Replacement.Decide(facts.Quality, x.Candidate.Quality, goal)))
                .Where(x => x.Decision.Automatic)
                .OrderByDescending(x => x.Decision.Outcome).ThenBy(x => CopyRanking.Of(x.Copy.Raw), CopyRanking.Instance).ToList();
            var known = await KnownAsync(weighed.Select(x => x.Candidate)).ConfigureAwait(false);
            if (weighed.FirstOrDefault(x => !known.Contains(x.Candidate.Ref.Key)) is { Copy: { } found } sure)
                return (new(WishlistSearchState.Found, found, []), sure.Candidate);
            options = same.Where(copy => WishlistOption.QualityOf(copy.Raw) is null).Select(copy => decision.Options[0] with { Copy = copy }).ToList();
        }
        else if (decision.Outcome == TargetOutcome.None)
            options = KnownTargetMatcher.Decide(target, copies).Options;

        // Nothing replaces the file by itself: what may be better is offered, also what a connected Soulseek has.
        var peers = KnownTargetMatcher.Decide(target, await PeersAsync(item, refused, intent, token).ConfigureAwait(false)).Options;
        var offers = options.Concat(peers).Where(option => WishlistOption.QualityOf(option.Copy.Raw) is not { } quality
                || QualityTarget.Of(quality, Goal) == TargetState.Reached && Replacement.Decide(facts.Quality, quality, Goal).Outcome != ReplacementOutcome.NoGain)
            .Select(option => (Option: option, Candidate: CandidateOf(option.Copy))).ToList();
        var declined = await KnownAsync(offers.Select(offer => offer.Candidate)).ConfigureAwait(false);
        var offered = offers.Where(offer => !declined.Contains(offer.Candidate.Ref.Key)).OrderByDescending(offer => offer.Option.Identity)
            .Take(KnownTargetMatcher.MaxOptions).Select(offer => WishlistOption.Of(item, offer.Option.Copy, offer.Option.Version) with
            {
                Replacement = new WishlistReplacement(facts.TrackId, facts.FileId, facts.Sha256!, offer.Candidate),
            }).ToList();
        return (offered.Count > 0 ? new(WishlistSearchState.NeedsChoice, null, offered) : RecheckFind.Nothing(unanswered), null);

        CopyCandidate CandidateOf(NormalizedCopy copy) => BetterCopySearch.Candidate(copy, facts, online.DisplayNameOf(copy.Raw.Source));

        async Task<IReadOnlySet<string>> KnownAsync(IEnumerable<CopyCandidate> candidates) => candidates.Select(candidate => candidate.Ref).ToList() is { Count: > 0 } refs
            ? await rejections.RejectedAsync(facts.TrackId, refs, BetterCopySearch.VerifierVersion).ConfigureAwait(false) : new HashSet<string>();
    }

    // The search of YouTube Music names no format: a look at the streams tells the one a download would take. Without an answer the quality
    // stays unknown, and such a copy never reaches the target.
    private async Task<IReadOnlyList<NormalizedCopy>> WithFormatsAsync(IEnumerable<NormalizedCopy> copies, OutboundIntent intent, CancellationToken token)
    {
        var ranked = copies.OrderBy(copy => CopyRanking.Of(copy.Raw), CopyRanking.Instance).ToList();
        if (probe is null || ranked.Any(copy => ReachesTarget(copy, Goal)))
            return ranked;
        for (var i = 0; i < Math.Min(ranked.Count, Looks); i++)
        {
            var raw = ranked[i].Raw;
            if (raw.Source != "YouTubeMusic" || raw.Format is not null || !sources.MayAsk(OutboundProvider.YouTubeMusic))
                continue;
            try
            {
                if (await probe.LookAsync(raw.Id, intent, token).ConfigureAwait(false) is { } stream)
                    ranked[i] = ranked[i] with
                    {
                        Raw = raw with
                        {
                            Format = new AudioFormat(stream.Quality.Codec, stream.Quality.Kbps is { } kbps ? (int)Math.Round(kbps) : null),
                            SizeBytes = stream.Size, DurationMs = raw.DurationMs ?? stream.DurationMs,
                        },
                    };
            }
            catch (UpgradeProbeException exception)
            {
                logger.LogInformation("The streams of a copy for the wishlist could not be read ({Error}).", exception.Error);
                if (exception.RateLimited || exception.Error == EngineError.Blocked)
                    sources.Pause(OutboundProvider.YouTubeMusic, exception.RetryAfter);
            }

            if (ReachesTarget(ranked[i], Goal))
                break;
        }

        return ranked;
    }

    // The copies of one recording whose streams are looked at.
    private const int Looks = 2;

    /// <summary>
    /// Whether the phone is online.
    /// </summary>
    internal bool HasNetwork => online.HasNetwork;

    private static bool IsAsked(OutboundProvider provider) => provider is OutboundProvider.YouTubeMusic or OutboundProvider.SoundCloud or OutboundProvider.Bandcamp;

    private static bool IsDerived(MatchQuery target, NormalizedCopy copy) =>
        ((RecordingMatcher.VersionOf(copy.Raw.Title) | copy.Version) & Derived & ~RecordingMatcher.VersionOf(target.Title)) != 0;

    private static bool ReachesTarget(NormalizedCopy copy, QualityGoal goal) =>
        WishlistOption.QualityOf(copy.Raw) is { } quality && QualityTarget.Of(quality, goal) == TargetState.Reached;

    private static bool Suits(MatchQuery target, RawResult raw)
    {
        var copy = ResultNormalizer.Normalize(raw);
        return RecordingMatcher.Score(target, new MatchCandidate<NormalizedCopy>(copy, raw.Title, copy.Artists, raw.DurationMs)).Identity >= KnownTargetMatcher.ChoiceFloor;
    }

    // Every source that is on gets the artist and the title once; its Latin spelling only when the text itself found nothing.
    private async Task<(List<NormalizedCopy> Copies, bool Unanswered)> AskAsync(WishlistItem item, MatchQuery target,
        IReadOnlySet<(string, string)> refused, OutboundIntent intent, CancellationToken token)
    {
        var query = string.Join(' ', new[] { item.Artist, item.Title }.Where(part => !string.IsNullOrWhiteSpace(part)));
        var copies = new List<NormalizedCopy>();
        var unanswered = false;
        foreach (var source in Open)
        {
            token.ThrowIfCancellationRequested();
            intent.OwnerCancellation.ThrowIfCancellationRequested();
            try
            {
                await source.PrepareAsync(intent, token).ConfigureAwait(false);
                foreach (var variant in SourceQueryPlanner.Variants(query, source.QueryStyle, source.PlansOwnVariants, names: null))
                {
                    var found = (await source.FindTracksAsync(variant, raw => Suits(target, raw), intent, token).ConfigureAwait(false))
                        .Where(raw => raw.Restriction == SourceRestriction.None && raw.StreamAvailable != false && !refused.Contains((raw.Source, raw.Id))).ToList();
                    copies.AddRange(found.Select(ResultNormalizer.Normalize));
                    if (found.Any(raw => Suits(target, raw)))
                        break;
                }
            }
            catch (SourceSearchException exception)
            {
                // The withdrawn consent and a stopped step come as a failure of the source too: they are not the source's.
                token.ThrowIfCancellationRequested();
                intent.OwnerCancellation.ThrowIfCancellationRequested();
                unanswered |= Failed(source.Provider, exception);
            }
            catch (OutboundServiceDisabledException)
            {
                // Switched off, or asked to wait, between the look at the list and the request.
                intent.OwnerCancellation.ThrowIfCancellationRequested();
            }
            catch (OutboundWifiRequiredException)
            {
                unanswered = true;
            }
        }

        return (copies.DistinctBy(copy => copy.Ref).ToList(), unanswered);
    }

    /// <summary>
    /// Takes the failure of a source: a limit or a block pauses it, and any other one only means that it did not answer.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the source did not answer.
    /// </returns>
    internal bool Failed(OutboundProvider source, SourceSearchException exception)
    {
        logger.LogInformation("{Source} did not answer the wishlist recheck ({Failure}).", source, exception.Failure);
        if (exception.Failure == SourceFailure.Disabled)
            return false;
        // Without a network every source looks blocked.
        var limited = SourceRateLimitException.Find(exception);
        if (limited is not null || online.HasNetwork && (exception.Failure == SourceFailure.Blocked || IsForbidden(exception)))
            sources.Pause(source, limited?.RetryAfter);
        return true;
    }

    private static bool IsForbidden(Exception? exception) => exception is not null &&
        (exception is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.UnavailableForLegalReasons }
            || IsForbidden(exception.InnerException));

    // One search a wish, only over a connection that is open for another reason and only when the interval of the server has passed.
    private async Task<IReadOnlyList<NormalizedCopy>> PeersAsync(WishlistItem item, IReadOnlySet<(string, string)> refused, OutboundIntent intent,
        CancellationToken token)
    {
        if (soulseek?.OpenWire is not { WishlistInterval: { } interval } wire || SoulseekMarks.Wait(settings, interval, time) is not null)
            return [];
        var query = new SoulseekQuery(item.Artist, item.Title);
        if (query.Steps().First().Spellings.FirstOrDefault(text => !SoulseekShares.Excludes(soulseek.LatestPhrases, text)) is not { } phrase)
            return [];
        try
        {
            var matches = query.Steps().First().Matches;
            return (await SoulseekMarks.SearchAsync(soulseek, wire, phrase, settings, intent, time, token).ConfigureAwait(false))
                .Where(hit => SoulseekPaths.IsAudio(hit.File.Path) && hit.File.Size > 0 && matches(SoulseekPaths.Parse(hit.File), hit.File))
                .Select(hit => SoulseekSearch.ToRaw(hit, phrasesReceived: true)).Where(raw => !refused.Contains((raw.Source, raw.Id)))
                .Select(ResultNormalizer.Normalize).ToList();
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or PlaybackDeferredException or OutOfMemoryException))
        {
            logger.LogInformation("The connected Soulseek did not answer the wishlist recheck ({Error}).", exception.GetType().Name);
            return [];
        }
    }
}
