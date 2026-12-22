using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Preview;
using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Bandcamp;
using PocketMusic.Core.Sources.YouTube;

namespace PocketMusic.Core.Recommendations.Editions;

/// <summary>
/// What came of «Скачать» of a release outside the collection.
/// </summary>
public enum OfferOutcome
{
    /// <summary>
    /// The release is in the downloads.
    /// </summary>
    Started,

    /// <summary>
    /// Every track of it is in the collection already.
    /// </summary>
    Owned,

    /// <summary>
    /// No source has it, or it has no official edition.
    /// </summary>
    NoSource,

    /// <summary>
    /// There is not enough free space.
    /// </summary>
    NoSpace,

    /// <summary>
    /// The sources did not answer.
    /// </summary>
    Unavailable,
}

/// <summary>
/// What the owner does with the releases and artists outside the collection that stand in «Радар релизов» and on «Можно скачать».
/// </summary>
public interface IReleaseOffers
{
    /// <summary>
    /// Raised when a download changed, on any thread.
    /// </summary>
    event Action? DownloadsChanged;

    /// <summary>
    /// Writes the offers that stood on the screen for a second into the journal of exposures, each once.
    /// </summary>
    /// <param name="listId">
    /// The list they stand in.
    /// </param>
    /// <param name="surface">
    /// The surface of the list.
    /// </param>
    /// <param name="offers">
    /// The offers.
    /// </param>
    /// <returns>
    /// A task that completes when they are written.
    /// </returns>
    Task ShownAsync(string listId, string surface, IReadOnlyCollection<ReleaseOffer> offers);

    /// <summary>
    /// Puts a release into the downloads: the original official edition of a release of MusicBrainz, the release itself of Bandcamp.
    /// </summary>
    /// <param name="offer">
    /// The release.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the search for the edition and its copies.
    /// </param>
    /// <returns>
    /// The outcome.
    /// </returns>
    Task<OfferOutcome> DownloadAsync(ReleaseOffer offer, CancellationToken cancellationToken = default);

    /// <summary>
    /// Plays a fragment: of the copy the night search found, or of one looked for now.
    /// </summary>
    /// <param name="offer">
    /// The release or the artist.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the search.
    /// </param>
    /// <returns>
    /// Whether there is a copy.
    /// </returns>
    Task<bool> PreviewAsync(ReleaseOffer offer, CancellationToken cancellationToken = default);

    /// <summary>
    /// Puts an offer into «Желаемое».
    /// </summary>
    /// <param name="offer">
    /// The release or the artist, who is kept as the found copy.
    /// </param>
    /// <returns>
    /// A task that completes when it is written.
    /// </returns>
    Task WishAsync(ReleaseOffer offer);

    /// <summary>
    /// Hides an offer for good, or takes that back.
    /// </summary>
    /// <param name="offer">
    /// The offer as it was before.
    /// </param>
    /// <param name="dismissed">
    /// Whether to hide it.
    /// </param>
    /// <returns>
    /// A task that completes when it is written.
    /// </returns>
    Task DismissAsync(ReleaseOffer offer, bool dismissed = true);

    /// <summary>
    /// Reads the download of an offer.
    /// </summary>
    /// <param name="offer">
    /// The offer.
    /// </param>
    /// <returns>
    /// The download, or <see langword="null"/> when there is none.
    /// </returns>
    Task<DownloadJob?> DownloadOfAsync(ReleaseOffer offer);

    /// <summary>
    /// Reads progress for all offers on the page in one snapshot, keyed by job ID.
    /// </summary>
    Task<IReadOnlyDictionary<long, DownloadJob>> DownloadsAsync(IReadOnlyCollection<long> jobIds);
}

/// <inheritdoc />
/// <param name="writer">
/// The writer of the library.
/// </param>
/// <param name="store">
/// The editions with their offers.
/// </param>
/// <param name="exposures">
/// The journal of exposures.
/// </param>
/// <param name="catalog">
/// The editions of a release of MusicBrainz.
/// </param>
/// <param name="albums">
/// The downloads of releases.
/// </param>
/// <param name="downloads">
/// The download queue.
/// </param>
/// <param name="search">
/// The search for a copy to listen to.
/// </param>
/// <param name="preview">
/// The preview player.
/// </param>
/// <param name="wishlist">
/// «Желаемое».
/// </param>
/// <param name="clock">
/// The clock.
/// </param>
public sealed class ReleaseOffers(LibraryDbWriter writer, EditionStore store, ExposureLog exposures, DiscographyCatalog catalog, DiscographyDownloads albums,
    DownloadCoordinator downloads, YouTubeMusicSearch search, PreviewController preview, WishlistStore wishlist, TimeProvider clock) : IReleaseOffers
{
    private const double SameArtist = 0.9;

    /// <inheritdoc />
    public event Action? DownloadsChanged
    {
        add => downloads.Store.Changed += value;
        remove => downloads.Store.Changed -= value;
    }

    /// <inheritdoc />
    public async Task ShownAsync(string listId, string surface, IReadOnlyCollection<ReleaseOffer> offers)
    {
        foreach (var offer in offers)
        {
            if (await ExposureOfAsync(offer).ConfigureAwait(false) is not null)
            {
                continue;
            }

            var entry = new ExposureEntry(offer.Url is null ? "listenbrainz" : "bandcamp", offer.Score, null, offer.Reason, ExternalItemId: offer.Id,
                Popularity: offer.Copy is { } copy ? new SourcePopularity(copy.Source, copy.Popularity) : null);

            // The place in the journal is the offer itself: the list gets shorter when one is refused.
            var ids = await exposures.QueuedAsync(listId, surface, (int)offer.Id, [entry]).ConfigureAwait(false);
            await writer.ExecuteAsync(c => c.Execute("UPDATE release_offer SET exposure_id = @exposure WHERE id = @id", ("@exposure", ids[0]), ("@id", offer.Id))).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<OfferOutcome> DownloadAsync(ReleaseOffer offer, CancellationToken cancellationToken = default)
    {
        if (offer.Title is not { } title)
        {
            return OfferOutcome.NoSource;
        }

        var artist = new DiscographyArtist(offer.Artist, offer.ArtistId);
        CatalogRelease release;
        if (offer.ReleaseGroup is { } group)
        {
            release = new CatalogRelease(group, title, ReleaseTypes.Album, offer.Date);
        }
        else if (offer is { Copy: { Source: SourceIds.Bandcamp, AlbumId: { } album, ArtistId: { } page } })
        {
            release = new CatalogRelease(BandcampDiscography.Key("a", album), title, ReleaseTypes.None)
            {
                Source = SourceIds.Bandcamp, SourceId = album, SourcePageId = page, SourceType = "a", Artist = offer.Artist,
            };
        }
        else
        {
            return OfferOutcome.NoSource;
        }

        // The official edition the discography would choose: the original one, as for a subscription.
        var editions = await catalog.EditionsAsync(artist, release, offer.ArtistMbid, fetch: true, cancellationToken).ConfigureAwait(false);
        if (DiscographyMatching.SelectEdition(editions.Where(e => e.Official), null) is not { } edition)
        {
            return OfferOutcome.NoSource;
        }

        var prepared = (await albums.PrepareBatchAsync(offer.Artist, [(edition, title)], cancellationToken).ConfigureAwait(false))[edition.Id];
        if (prepared.Presence.Complete)
        {
            // The edition the owner asked for is here whole: the row plays it from now on.
            await store.MarkOwnedAsync(offer.Id, prepared.Presence.Tracks.Concat(prepared.Presence.HiddenMissing).MinBy(t => t.Key).Value.Id).ConfigureAwait(false);
            return OfferOutcome.Owned;
        }

        if (prepared.Candidate is null)
        {
            return prepared.SearchFailed ? OfferOutcome.Unavailable : OfferOutcome.NoSource;
        }

        if (await albums.StartAsync(artist, offer.ArtistMbid, [prepared], downloads.WifiOnly, albumOnly: true).ConfigureAwait(false) is not { } job)
        {
            return OfferOutcome.NoSpace;
        }

        // The finished download counts as what became of the recommendation.
        if (await ExposureOfAsync(offer).ConfigureAwait(false) is { } exposure)
        {
            await writer.ExecuteAsync(c => c.Execute("UPDATE download_job SET exposure_id = @exposure WHERE id = @id AND exposure_id IS NULL",
                ("@exposure", exposure), ("@id", job))).ConfigureAwait(false);
        }

        await store.MarkOfferAsync(offer.Id, OfferStatus.Queued, job).ConfigureAwait(false);
        return OfferOutcome.Started;
    }

    /// <inheritdoc />
    public async Task<bool> PreviewAsync(ReleaseOffer offer, CancellationToken cancellationToken = default)
    {
        // The search for a copy takes seconds: what the owner starts meanwhile is newer than this press.
        var choice = preview.Choose();
        var copy = offer.Copy ?? await FindAsync(offer, cancellationToken).ConfigureAwait(false);
        if (copy is null)
        {
            return false;
        }

        await preview.StartAsync(ResultNormalizer.Normalize(copy), null, cancellationToken, choice).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async Task WishAsync(ReleaseOffer offer)
    {
        var now = clock.GetUtcNow();
        var item = offer is { Title: null, Copy: { } copy }
            ? new WishlistItem(0, copy.Source, copy.Id, NetworkDownloads.UrlOf(copy), copy.Title, copy.Artists.FirstOrDefault(), copy.Album, copy.DurationMs, now)
            : new WishlistItem(0, offer.ReleaseGroup is null ? SourceIds.Bandcamp : "MusicBrainz", "release:" + offer.Key, offer.Url, offer.Title ?? offer.Artist, offer.Artist, null, null, now)
            {
                Kind = WishlistKind.Release, Origin = "discography",
            };
        await wishlist.AddAsync(item).ConfigureAwait(false);
        await store.MarkOfferAsync(offer.Id, OfferStatus.Saved).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task DismissAsync(ReleaseOffer offer, bool dismissed = true) => store.MarkOfferAsync(offer.Id, dismissed ? OfferStatus.Dismissed : offer.Status);

    /// <inheritdoc />
    public async Task<DownloadJob?> DownloadOfAsync(ReleaseOffer offer) => offer.JobId is { } id ? await downloads.Store.GetAsync(id).ConfigureAwait(false) : null;

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<long, DownloadJob>> DownloadsAsync(IReadOnlyCollection<long> jobIds) =>
        downloads.Store.GetByIdsAsync(jobIds);

    // One look at YouTube Music: a track of the release by the artist; the one with its title first.
    private async Task<RawResult?> FindAsync(ReleaseOffer offer, CancellationToken cancellationToken)
    {
        if (offer.Title is not { } title)
        {
            return null;
        }

        var found = await search.FindCopiesAsync(offer.Artist + " " + title, OutboundIntent.FindSelectedCopies, cancellationToken).ConfigureAwait(false);
        var own = found.Where(r => !r.ArtistIsChannel && r.Restriction == SourceRestriction.None && r.StreamAvailable != false &&
            RecordingMatcher.ArtistSimilarity([offer.Artist], r.Artists) >= SameArtist).ToArray();
        return own.FirstOrDefault(r => RecordingMatcher.TitleSimilarity(title, r.Title) >= RecordingClusterer.TitleThreshold) ??
            own.FirstOrDefault(r => r.Album is { } album && DiscographyMatching.AlbumKey(album) == DiscographyMatching.AlbumKey(title));
    }

    private Task<long?> ExposureOfAsync(ReleaseOffer offer) =>
        writer.Database.ReadAsync(c => c.Scalar<long?>("SELECT exposure_id FROM release_offer WHERE id = @id", ("@id", offer.Id)));
}
