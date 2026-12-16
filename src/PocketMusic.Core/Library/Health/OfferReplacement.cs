using Microsoft.Extensions.Logging;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Soulseek;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// «Заменить» of an offer of «Есть копии лучше»: downloads and replaces the very copy the check found, through the path «Скачать и заменить»
/// of the sheet takes. A copy of a Soulseek peer is looked at first: when its peer is offline or no longer shares it, the offer stays and says
/// so. An offer of an older version keeps no copy: the sheet searches again.
/// </summary>
/// <param name="offers">
/// The offers and their copies.
/// </param>
/// <param name="albums">
/// The replacement of an album.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
/// <param name="soulseek">
/// The search of Soulseek, which lists the folder of a peer.
/// </param>
public sealed class OfferReplacement(AlbumQualityOffers offers, AlbumBetterCopy albums, ILogger<OfferReplacement> logger, SoulseekSearch? soulseek = null)
{
    private BetterCopySearch Tracks => albums.Tracks;

    /// <summary>
    /// Whether the peer shares the files of a copy now (tests answer for the peer).
    /// </summary>
    internal Func<IReadOnlyList<SoulseekHit>, CancellationToken, Task<bool>>? Reachable { get; init; }

    /// <summary>
    /// Whether the copies of Soulseek can be fetched at all: the client is on and signed in.
    /// </summary>
    internal Func<bool> SoulseekUsable { get; init; } = () => soulseek?.IsEnabled == true;

    private Task<bool> Probe(IReadOnlyList<SoulseekHit> hits, bool whole, CancellationToken token) =>
        Reachable is { } reachable ? reachable(hits, token) : ProbeAsync(hits, whole, token);

    /// <summary>
    /// Queues the copy an offer keeps.
    /// </summary>
    /// <param name="offer">
    /// The offer as it was shown.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// What happened, or <see langword="null"/> when the offer keeps no copy that can be fetched: the sheet searches again.
    /// </returns>
    public async Task<BetterCopyStart?> ReplaceAsync(QualityOffer offer, CancellationToken token = default)
    {
        var (copy, failure) = await LoadAsync(offer, token).ConfigureAwait(false);
        return copy is null ? failure : await StartAsync(copy, token).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the copy of an offer as it was shown, with the album or the track as they are now: an offer a later look replaced, or files that
    /// changed since, give nothing.
    /// </summary>
    /// <param name="offer">
    /// The offer as it was shown.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The copy; otherwise why not: <see cref="BetterCopyStart.Changed"/>, or <see langword="null"/> for an offer that keeps no copy.
    /// </returns>
    internal async Task<(OfferCopy? Copy, BetterCopyStart? Failure)> LoadAsync(QualityOffer offer, CancellationToken token)
    {
        switch (offer)
        {
            case AlbumQualityOffer album:
            {
                var (holds, stored) = await offers.CopyOfAsync(album).ConfigureAwait(false);
                if (!holds)
                    return (null, BetterCopyStart.Changed);
                if (stored is null)
                    return (null, null);
                // The copy was weighed against these files: a track whose file is another one now makes the offer stale.
                var files = album.FileOf;
                if (await albums.ReadAlbumAsync(album.ReleaseId, token).ConfigureAwait(false) is not { } facts
                    || files.Count > 0 && facts.Tracks.Any(track => files.GetValueOrDefault(track.TrackId) != track.FileId))
                    return (null, BetterCopyStart.Changed);
                return (new OfferCopy(offer) { Album = facts, AlbumCopy = stored }, null);
            }
            case TrackQualityOffer single:
            {
                var (holds, stored) = await offers.TrackCopyOfAsync(single).ConfigureAwait(false);
                if (!holds)
                    return (null, BetterCopyStart.Changed);
                if (stored is null)
                    return (null, null);
                if (await Tracks.ReadTrackAsync(single.TrackId, token).ConfigureAwait(false) is not { } facts || single.FileId != 0 && facts.FileId != single.FileId)
                    return (null, BetterCopyStart.Changed);
                return (new OfferCopy(offer) { Track = facts, TrackCopy = stored }, null);
            }
            default:
                return (null, null);
        }
    }

    /// <summary>
    /// Queues a copy <see cref="LoadAsync"/> read: the very copy that was weighed, against the files it was weighed for.
    /// </summary>
    /// <param name="copy">
    /// The copy of the offer.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <param name="automatic">
    /// «Заменять автоматически» for a copy nobody pressed for: a copy of a peer is then fetched only while the peer shares every file of it.
    /// </param>
    /// <returns>
    /// What happened, or <see langword="null"/> when the copy cannot be fetched at all: the sheet searches again.
    /// </returns>
    internal Task<BetterCopyStart?> StartAsync(OfferCopy copy, CancellationToken token, AutomaticStart? automatic = null)
    {
        if (copy is { Album: { } album, AlbumCopy: { } stored } && copy.Offer is AlbumQualityOffer offer)
        {
            var hits = stored.Candidate.Copy.Source == SourceIds.Soulseek
                ? stored.Candidate.Matches.Values.Select(track => SoulseekReference.Read(track.Url)).OfType<SoulseekHit>().ToList() : [];
            // The look at the peer takes a while: the offer may be refused or replaced by a later look meanwhile, so the transactions that queue
            // the copy ask it again.
            return CheckedAsync(copy.Offer, stored.Candidate.Copy.Source, hits,
                () => albums.ReplaceStoredAsync(album, stored, automatic, offer.FileOf, c => AlbumQualityOffers.Holds(c, offer)), automatic is not null, token);
        }

        if (copy is { Track: { } track, TrackCopy: { } single, Offer: TrackQualityOffer shown })
        {
            IReadOnlyList<SoulseekHit> hits = single.Raw.Soulseek?.Hit is { } hit ? [hit] : [];
            return CheckedAsync(copy.Offer, single.Raw.Source, hits, () => Tracks.ReplaceStoredAsync(track, single, token, automatic, shown),
                automatic is not null, token);
        }

        return Task.FromResult<BetterCopyStart?>(null);
    }

    // A copy of a peer is fetched only while the peer shares it: otherwise nothing is queued and the offer says why.
    private async Task<BetterCopyStart?> CheckedAsync(QualityOffer offer, string source, IReadOnlyList<SoulseekHit> hits, Func<Task<BetterCopyStart>> start,
        bool whole, CancellationToken token)
    {
        if (source == SourceIds.Soulseek)
        {
            // Without the client of Soulseek the copy cannot come: the sheet finds what the other sources have.
            if (!SoulseekUsable() || hits.Count == 0)
                return null;
            if (!Tracks.HasNetwork)
                return BetterCopyStart.NoNetwork;
            if (!await Probe(hits, whole, token).ConfigureAwait(false))
            {
                logger.LogInformation("The copy of an offer is out of reach: its peer is offline or no longer shares it.");
                await offers.MarkAsync(offer, unavailable: true).ConfigureAwait(false);
                return BetterCopyStart.Unavailable;
            }
        }

        var started = await start().ConfigureAwait(false);
        if (started is BetterCopyStart.Queued or BetterCopyStart.AlreadyQueued)
            await offers.MarkAsync(offer, unavailable: false).ConfigureAwait(false);
        return started;
    }

    // The folder of the copy is listed: a peer who does not answer, or whose folder has none of the files any more, cannot give the copy. A file
    // or two missing are left to the download: the album goes on without them. An automatic replacement needs every file.
    private async Task<bool> ProbeAsync(IReadOnlyList<SoulseekHit> hits, bool whole, CancellationToken token)
    {
        try
        {
            if (soulseek is null)
                return false;
            var files = await soulseek.FolderAsync(hits[0], token).ConfigureAwait(false);
            var shared = files.Select(file => (SoulseekPaths.Name(file.Path), file.Size)).ToHashSet();
            bool Shared(SoulseekHit hit) => shared.Contains((SoulseekPaths.Name(hit.File.Path), hit.File.Size));
            return whole ? hits.All(Shared) : hits.Any(Shared);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            logger.LogInformation("The folder of a Soulseek copy could not be listed ({ErrorType}).", exception.GetType().Name);
            return false;
        }
    }
}

/// <summary>
/// The copy an offer keeps, read for the offer as it was shown, with the album or the track as they are now.
/// </summary>
/// <param name="Offer">
/// The offer.
/// </param>
internal sealed record OfferCopy(QualityOffer Offer)
{
    /// <summary>
    /// The album, for an offer of an album.
    /// </summary>
    internal AlbumCopyFacts? Album { get; init; }

    /// <summary>
    /// The copy of the album.
    /// </summary>
    internal StoredAlbumCopy? AlbumCopy { get; init; }

    /// <summary>
    /// The track, for an offer of a single track.
    /// </summary>
    internal TrackCopyFacts? Track { get; init; }

    /// <summary>
    /// The copy of the track.
    /// </summary>
    internal StoredTrackCopy? TrackCopy { get; init; }
}
