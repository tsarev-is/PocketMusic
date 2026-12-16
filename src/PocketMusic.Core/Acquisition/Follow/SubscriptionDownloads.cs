using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Background;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Acquisition.Follow;

/// <summary>
/// The automatic downloads of the new releases of subscriptions.
/// </summary>
public interface ISubscriptionDownloads
{
    /// <summary>
    /// Queues the new releases the subscriptions download and nothing has been decided about yet, also those an earlier run left.
    /// </summary>
    /// <param name="token">
    /// Stops the work.
    /// </param>
    /// <returns>
    /// A task that completes when they are queued, or when the work stopped for Wi-Fi, music or a switch.
    /// </returns>
    Task QueueAsync(CancellationToken token);
}

/// <summary>
/// Downloads a new release of an artist followed with «Скачивать автоматически по Wi-Fi», when it is of a chosen type and came out after
/// the last release known when the automatic downloads were switched on: the original official edition with the candidates of the
/// discography, Wi-Fi only, «Подписка» in «Загрузки». What the collection has whole is not downloaded; a release no source has goes to
/// «Желаемое» «из подписки». «Загрузки по подпискам» switched off in «Внешние сервисы» stops all of it. The releases wait in the library until
/// a run decides about them: a run cut short by Wi-Fi, music or a failure leaves the rest for the next one.
/// </summary>
/// <param name="follows">
/// The subscriptions.
/// </param>
/// <param name="catalog">
/// Gives the editions of a release.
/// </param>
/// <param name="downloads">
/// Finds the candidates and queues the album.
/// </param>
/// <param name="wishlist">
/// Keeps a release without a source.
/// </param>
/// <param name="services">
/// The switches of «Внешние сервисы».
/// </param>
/// <param name="time">
/// The clock.
/// </param>
/// <param name="network">
/// Stops the work without Wi-Fi.
/// </param>
/// <param name="playing">
/// Stops the work while music plays.
/// </param>
/// <param name="logger">
/// Log.
/// </param>
public sealed class SubscriptionDownloads(ArtistFollows follows, DiscographyCatalog catalog, DiscographyDownloads downloads, WishlistStore wishlist,
    ExternalServices services, TimeProvider time, INetworkStatus? network = null, IPlayingTracks? playing = null,
    ILogger<SubscriptionDownloads>? logger = null) : ISubscriptionDownloads
{
    private readonly ILogger _logger = logger ?? NullLogger<SubscriptionDownloads>.Instance;

    /// <inheritdoc />
    public async Task QueueAsync(CancellationToken token)
    {
        // Every request of the work, also those it makes through the discography, goes out on Wi-Fi only, while the switch is on and no
        // music plays.
        var work = new AutomaticWork(() => services.SubscriptionDownloadsEnabled, () => playing is not { IsPlaying: true });
        foreach (var release in await follows.PendingAsync().ConfigureAwait(false))
        {
            ScheduledRun.Check(token);
            if (!services.SubscriptionDownloadsEnabled || network is { IsUnmetered: false } || playing?.IsPlaying == true)
                return;

            // The subscription as it is now: an artist unfollowed or switched to the radar since the check downloads nothing.
            if (await follows.ReadAsync(release.ArtistId).ConfigureAwait(false) is not { Mode: FollowMode.AutoDownload, Mbid: { } mbid } artist)
                continue;
            if ((release.Types & artist.Types) == 0 || !FollowDates.IsAfter(release.Date, artist.SinceDate))
            {
                await follows.MarkAsync(artist.Id, release.Key, "skipped").ConfigureAwait(false);
                continue;
            }

            try
            {
                await QueueAsync(artist, mbid, release, work, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is PlaybackDeferredException or OutboundWifiRequiredException or OutboundServiceDisabledException)
            {
                // Music started, Wi-Fi went or the switch went off while a request waited: the rest waits for the next run.
                return;
            }
            catch (Exception ex) when (ex is MetadataUnavailableException || DiscographyDownloads.IsSourceFailure(ex))
            {
                // A failure is not a decision: the next run tries the release again while it is new.
                _logger.LogInformation("A new release of a subscription could not be queued ({Error}); the next run repeats it.", ex.GetType().Name);
            }
        }
    }

    private async Task QueueAsync(FollowedArtist artist, string mbid, FollowedRelease release, AutomaticWork work, CancellationToken token)
    {
        PreparedAlbum prepared;
        using (OutboundIntent.BeginAutomatic(work))
        {
            var owner = new DiscographyArtist(artist.Name, artist.Id);
            var group = new CatalogRelease(release.Key, release.Title, release.Types, release.Date);
            var editions = await catalog.EditionsAsync(owner, group, mbid, fetch: true, token).ConfigureAwait(false);
            // Only the original official edition: a release with unofficial editions only is not downloaded; one whose official
            // editions have no tracklist yet waits for the next run.
            var official = editions.Where(e => e.Official).ToList();
            if (DiscographyMatching.SelectEdition(official, null) is not { } edition)
            {
                if (official.Count == 0)
                    await follows.MarkAsync(artist.Id, release.Key, "skipped").ConfigureAwait(false);
                return;
            }

            prepared = (await downloads.PrepareBatchAsync(artist.Name, [(edition, release.Title)], token).ConfigureAwait(false))[edition.Id];
        }

        // The subscription may have changed while the candidates were searched: what is written is read again in each transaction.
        if (!await MayDownloadAsync(release).ConfigureAwait(false))
            return;
        if (prepared.Presence.Complete)
        {
            await follows.MarkAsync(artist.Id, release.Key, "owned").ConfigureAwait(false);
            return;
        }

        if (prepared.Candidate is null)
        {
            // No source could be asked: the next run asks again.
            if (prepared.SearchFailed)
                return;
            await wishlist.AddAsync(WishlistItem.ForEdition(prepared.Edition) with
            {
                Origin = "subscription",
                SearchState = WishlistSearchState.NoSource,
                LastSearchedAt = time.GetUtcNow(),
            }).ConfigureAwait(false);
            await follows.MarkAsync(artist.Id, release.Key, "wishlist").ConfigureAwait(false);
            return;
        }

        await downloads.StartSubscriptionAsync(prepared, c => ArtistFollows.MayDownload(c, release),
            (c, job) => ArtistFollows.Mark(c, artist.Id, release.Key, "queued", job)).ConfigureAwait(false);
    }

    private async Task<bool> MayDownloadAsync(FollowedRelease release) =>
        await follows.ReadAsync(release.ArtistId).ConfigureAwait(false) is { Mode: FollowMode.AutoDownload, Mbid: not null } artist &&
        (release.Types & artist.Types) != 0 && FollowDates.IsAfter(release.Date, artist.SinceDate);
}
