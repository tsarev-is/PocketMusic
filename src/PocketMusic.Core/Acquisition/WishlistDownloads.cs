using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources.YouTube;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// How the download of a wishlist item ended.
/// </summary>
public enum WishlistOutcome
{
    /// <summary>
    /// A sure copy was found and its download was queued.
    /// </summary>
    Started,

    /// <summary>
    /// Several copies fit: the job waits for the owner's choice in «Загрузки».
    /// </summary>
    NeedsChoice,

    /// <summary>
    /// No copy fits: only a wrong version, or nothing. The item stays in the list.
    /// </summary>
    NoSource,
}

/// <summary>
/// Downloads an item of the wishlist: finds copies in the network (an explicit action of the owner), runs stage 1 for the item as the
/// known target, and queues the download or a choice.
/// </summary>
/// <param name="wishlist">
/// The wishlist.
/// </param>
/// <param name="search">
/// The YouTube Music search.
/// </param>
/// <param name="downloads">
/// The downloads.
/// </param>
public sealed class WishlistDownloads(WishlistStore wishlist, YouTubeMusicSearch search, DownloadCoordinator downloads)
{
    /// <summary>
    /// Downloads an item.
    /// </summary>
    /// <param name="item">
    /// The item.
    /// </param>
    /// <param name="token">
    /// Cancels the search for copies.
    /// </param>
    /// <returns>
    /// How it ended.
    /// </returns>
    /// <exception cref="Sources.SourceSearchException">
    /// The source is off or did not answer; the item stays.
    /// </exception>
    public async Task<WishlistOutcome> DownloadAsync(WishlistItem item, CancellationToken token = default)
    {
        var raws = await search.FindCopiesAsync(string.Join(' ', new[] { item.Artist, item.Title }.Where(s => !string.IsNullOrWhiteSpace(s))),
            OutboundIntent.FindSelectedCopies, token).ConfigureAwait(false);
        var decision = KnownTargetMatcher.Decide(
            new MatchQuery(item.Title, item.Artist is { } artist ? [artist] : [], item.DurationMs),
            raws.Select(ResultNormalizer.Normalize));
        if (NetworkDownloads.Target(item.Title, item.Artist, item.Album, item.DurationMs, decision) is not { } request)
            return WishlistOutcome.NoSource;
        await downloads.EnqueueAsync(request).ConfigureAwait(false);
        await wishlist.RemoveAsync(item.Id).ConfigureAwait(false);
        return decision.Outcome == TargetOutcome.Accept ? WishlistOutcome.Started : WishlistOutcome.NeedsChoice;
    }
}
