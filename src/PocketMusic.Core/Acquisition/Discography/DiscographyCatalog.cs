using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using PocketMusic.Core.Sources;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Sources.SoundCloud;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Core.Sources.Bandcamp;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Acquisition.Discography;

/// <summary>
/// Loads a catalog only for an opened artist, and editions for opened or selected releases.
/// </summary>
public sealed class DiscographyCatalog(DiscographyStore store, MusicBrainzClient musicBrainz, CoverArtClient covers,
    YouTubeDiscography youtube, YouTubeAlbums albums, MetadataCache cache, ILogger<DiscographyCatalog> logger, YouTubeArtistPage? artistPage = null,
    BandcampDiscography? bandcamp = null, SoundCloudCatalog? soundCloud = null, ExternalServices? services = null)
{
    private const string ChannelProvider = "youtube-discography";
    private const int SearchArtworkCatalogPageSize = 100;
    private readonly SemaphoreSlim _searchCoverLookup = new(1, 1);

    /// <summary>
    /// The prefix of the IDs of the releases of SoundCloud in a catalog.
    /// </summary>
    public const string SoundCloudPrefix = "soundcloud:";

    /// <summary>
    /// Opens the catalog of an artist and waits for the whole of it: the last step of <see cref="OpenStepsAsync"/>.
    /// </summary>
    /// <param name="artist">
    /// The artist.
    /// </param>
    /// <param name="options">
    /// The choices of the owner for this artist.
    /// </param>
    /// <param name="chooseAgain">
    /// Whether the owner asked to choose the artist of MusicBrainz again.
    /// </param>
    /// <param name="token">
    /// Cancels the opening.
    /// </param>
    /// <param name="network">
    /// The page of the artist on YouTube Music, when the owner opened the artist from it.
    /// </param>
    /// <returns>
    /// The catalog, or the artists of MusicBrainz to choose from.
    /// </returns>
    public async Task<ArtistCatalog> OpenAsync(DiscographyArtist artist, DiscographyOptions options, bool chooseAgain, CancellationToken token, ArtistPage? network = null)
    {
        ArtistCatalog? last = null;
        await foreach (var step in OpenStepsAsync(artist, options, chooseAgain, network, token).ConfigureAwait(false))
            last = step;
        return last!;
    }

    /// <summary>
    /// Opens the catalog of an artist: the release groups of MusicBrainz with the releases of the sources it does not know, or the
    /// catalogs of the sources when MusicBrainz does not know the artist, knows no release of it or does not answer. While MusicBrainz is
    /// asked, the releases of the sources that already answered are given first.
    /// </summary>
    /// <param name="artist">
    /// The artist.
    /// </param>
    /// <param name="options">
    /// The choices of the owner for this artist.
    /// </param>
    /// <param name="chooseAgain">
    /// Whether the owner asked to choose the artist of MusicBrainz again.
    /// </param>
    /// <param name="network">
    /// The page of the artist on YouTube Music, when the owner opened the artist from it.
    /// </param>
    /// <param name="token">
    /// Cancels the opening.
    /// </param>
    /// <returns>
    /// The catalogs, each more complete than the one before: the last one is the catalog or the artists of MusicBrainz to choose from, and
    /// those before it are <see cref="ArtistCatalog.Completing"/>.
    /// </returns>
    public async IAsyncEnumerable<ArtistCatalog> OpenStepsAsync(DiscographyArtist artist, DiscographyOptions options, bool chooseAgain, ArtistPage? network,
        [EnumeratorCancellation] CancellationToken token)
    {
        // A page of Bandcamp is one catalog of the artist: without an MBID the page joins the other catalogs below; with the MBID the owner
        // chose in the search, MusicBrainz is the catalog as for any other artist.
        var bandcampPage = bandcamp is not null && artist.Source == SourceIds.Bandcamp ? artist.NetworkId : null;
        if (bandcampPage is not null && options.ArtistMbid is null && !chooseAgain)
        {
            yield return await NetworkCatalogAsync(artist, bandcampPage, network, token).ConfigureAwait(false);
            yield break;
        }

        // MusicBrainz switched off in «Внешние сервисы» is not read at all, not even from its remembered answers: the catalogs of the
        // sources are the discography, with a line that says so.
        if (services?.IsEnabled(OutboundProvider.MusicBrainz) == false)
        {
            yield return await NetworkCatalogAsync(artist, bandcampPage, network, token).ConfigureAwait(false) with { MusicBrainzDisabled = true };
            yield break;
        }

        using var leave = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<ArtistCatalog>? sources = null;
        var opening = MusicBrainzCatalogAsync(artist, options, chooseAgain, network, token);
        try
        {
            // The releases of the page of YouTube Music are here already. The owner who asked for the choice of the artist waits for it.
            IReadOnlyList<CatalogRelease> shown = chooseAgain ? [] : CatalogMerge.Merge([new SourceCatalog("YouTubeMusic", PageReleases(network))]);
            // Remembered answers of MusicBrainz come in a moment: the page shows them without this step.
            if (shown.Count > 0 && await Task.WhenAny(opening, Task.Delay(RememberedWait, token)).ConfigureAwait(false) != opening && !token.IsCancellationRequested)
                yield return Shown(shown) with { Completing = true };

            // MusicBrainz takes its time: the other sources are asked too, and what they know is shown before its answer.
            if (!chooseAgain && await Task.WhenAny(opening, Task.Delay(SourcesWait, token)).ConfigureAwait(false) != opening && !token.IsCancellationRequested)
            {
                sources = NetworkCatalogAsync(artist, bandcampPage, network, leave.Token);
                if (await Task.WhenAny((Task)opening, sources).ConfigureAwait(false) == sources && sources is { IsCompletedSuccessfully: true, Result: { Releases.Count: > 0 } found })
                {
                    shown = found.Releases;
                    yield return found with { Completing = true };
                }
            }

            ArtistCatalog? catalog = null;
            Exception? failure = null;
            try
            {
                catalog = await opening.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is MetadataUnavailableException or OutboundServiceDisabledException && !token.IsCancellationRequested)
            {
                failure = ex;
            }

            if (catalog is not null)
            {
                // Until the owner chooses the artist, the releases of the sources stay.
                yield return catalog.Choices.Count > 0 ? Shown(shown) with { Choices = catalog.Choices } : CatalogMerge.Complete(catalog, shown);
                yield break;
            }

            catalog = await (sources ?? NetworkCatalogAsync(artist, bandcampPage, network, token)).ConfigureAwait(false);
            if (failure is not null)
            {
                // MusicBrainz that does not answer (an error, a timeout) is not an artist without releases: the catalogs of the sources are
                // shown, with a line that says so. The owner leaving the page is not a failure and falls back to nothing.
                logger.LogInformation("MusicBrainz could not open the discography ({Error}); the catalogs of the sources are shown.", failure.GetType().Name);
                // MusicBrainz that could not be reached and no catalog that answered: the phone has no network, the page says so.
                if (catalog.Releases.Count == 0 && catalog.FailedSources.Count > 0 && failure is MetadataUnavailableException { InnerException: HttpRequestException })
                    ExceptionDispatchInfo.Throw(failure);
                catalog = catalog with
                {
                    MusicBrainzUnavailable = failure is MetadataUnavailableException,
                    MusicBrainzDisabled = failure is OutboundServiceDisabledException,
                };
            }

            yield return catalog;
        }
        finally
        {
            // What was asked for nothing ends here, and its failure is nobody's.
            await leave.CancelAsync().ConfigureAwait(false);
            foreach (var asked in new Task?[] { opening, sources })
                _ = asked?.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    // How long the remembered answers of MusicBrainz take at most.
    private static readonly TimeSpan RememberedWait = TimeSpan.FromMilliseconds(200);

    // How long MusicBrainz may take before the other sources are asked beside it.
    private static readonly TimeSpan SourcesWait = TimeSpan.FromSeconds(2);

    private static ArtistCatalog Shown(IReadOnlyList<CatalogRelease> releases) => new(null, releases, releases.Count, [], YouTube: true);

    // The releases the page of YouTube Music gave; each is one card (a deluxe edition and a single of an album's title stay apart).
    private static List<CatalogRelease> PageReleases(ArtistPage? network) => (network?.Releases ?? []).DistinctBy(r => r.BrowseId)
        .Select(r => new CatalogRelease(r.BrowseId, r.Title, ReleaseTypes.None, r.Year?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            PrimaryType: r.Type, CoverUrl: r.CoverUrl)).ToList();

    // The release groups of the artist in MusicBrainz, the artists to choose from, or null when MusicBrainz knows no such artist or no
    // release of it: the catalogs of the sources are the discography then.
    private async Task<ArtistCatalog?> MusicBrainzCatalogAsync(DiscographyArtist artist, DiscographyOptions options, bool chooseAgain,
        ArtistPage? network, CancellationToken token)
    {
        // All the requests of one opening share the time for the pauses MusicBrainz asks for.
        var intent = OutboundIntent.OpenScreen;
        var mbid = chooseAgain ? null : options.ArtistMbid;
        if (mbid is null && (chooseAgain || !options.UseYouTube))
        {
            var artists = (await musicBrainz.SearchArtistsAsync(artist.Name, intent, token).ConfigureAwait(false)).Value;
            var exact = artists.Where(a => NameNormalizer.Normalize(a.Name) == NameNormalizer.Normalize(artist.Name)).ToList();
            var matches = (exact.Count > 0 ? exact : artists.Where(a => a.Score is >= 85).ToList()).Take(5).ToList();
            if (!chooseAgain && matches.Count > 1 && network is { Releases.Count: > 0 })
                mbid = await MatchCatalogAsync(matches, network, intent, token).ConfigureAwait(false);
            if (mbid is null && (matches.Count > 1 || matches.Count > 0 && (chooseAgain || exact.Count == 0)))
            {
                var choices = new List<ArtistChoice>();
                foreach (var candidate in matches)
                    choices.Add(new(candidate, await ArtistCoversAsync(candidate.Id, intent, token).ConfigureAwait(false)));
                return new(null, [], 0, choices);
            }
            if (mbid is null && matches.FirstOrDefault() is { } single)
                mbid = single.Id;
        }

        if (mbid is null)
            return null;
        var result = await musicBrainz.BrowseDiscographyAsync(mbid, options.IncludeUnofficial, token, intent: intent).ConfigureAwait(false);
        if (result.Groups.Count == 0)
        {
            logger.LogInformation("MusicBrainz knows no release of the artist; the catalogs of the sources are shown.");
            return null;
        }
        var official = options.IncludeUnofficial
            ? (await musicBrainz.BrowseDiscographyAsync(mbid, false, token, intent: intent).ConfigureAwait(false)).Groups.Select(g => g.Id).ToHashSet()
            : null;
        return new(mbid, result.Groups.Select(g => new CatalogRelease(g.Id, g.Title, DiscographyMatching.TypeOf(g), g.FirstReleaseDate,
            official?.Contains(g.Id) ?? true, g.PrimaryType)).ToList(), result.Total, [], Capped: result.Capped);
    }

    // An artist without an MBID: the releases of its page on YouTube Music (when the owner opened the artist from it) and of its YouTube
    // channel, of Bandcamp (its page when the owner opened one, else the page found by the name) and of its SoundCloud account, whichever
    // source the owner opened the artist from. A failed channel is passed over when another source found releases.
    private async Task<ArtistCatalog> NetworkCatalogAsync(DiscographyArtist artist, string? bandcampPage, ArtistPage? network, CancellationToken token)
    {
        // The releases the page of YouTube Music already gave are the catalog of YouTube Music, whatever the search of the channel finds.
        var pageReleases = PageReleases(network);
        var channelTask = ChannelAsync(artist.Name, OutboundIntent.ArtistDiscography, token);
        var bandcampTask = bandcampPage is not null ? BandcampPageAsync(bandcampPage, token) : FindBandcampAsync(artist.Name, token);
        var soundCloudTask = SoundCloudReleasesAsync(artist.Name, token);

        try { await Task.WhenAll(channelTask, bandcampTask, soundCloudTask).ConfigureAwait(false); }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            // Each catalog is looked at below.
        }

        // The page the owner opened decides the page when it is gone or nothing else answered; a failed channel is passed over when another
        // catalog found releases. Awaiting a failed task again throws its own exception.
        var found = pageReleases.Count + (channelTask.IsCompletedSuccessfully ? channelTask.Result.Count : 0)
            + (bandcampTask.IsCompletedSuccessfully ? bandcampTask.Result.Releases.Count : 0)
            + (soundCloudTask.IsCompletedSuccessfully ? soundCloudTask.Result.Releases.Count : 0);
        if (!bandcampTask.IsCompletedSuccessfully && (found == 0 || bandcampTask.Exception?.InnerException is BandcampPageNotFoundException or null ||
                !DiscographyDownloads.IsSourceFailure(bandcampTask.Exception.InnerException)))
            await bandcampTask.ConfigureAwait(false);
        if (!soundCloudTask.IsCompletedSuccessfully)
            await soundCloudTask.ConfigureAwait(false);
        if (!channelTask.IsCompletedSuccessfully)
        {
            // A channel that did not answer is named on the page (an empty page names it as the reason); a switched off source with
            // nothing else found, or an error that is not the source's, keeps its own state.
            if (channelTask.Exception?.InnerException is not { } failure || !DiscographyDownloads.IsSourceFailure(failure) ||
                found == 0 && failure is OutboundServiceDisabledException or SourceSearchException { Failure: SourceFailure.Disabled })
                await channelTask.ConfigureAwait(false);
        }

        // One release is one card with every catalog that knows it (YouTube Music, Bandcamp, SoundCloud, in this order); a title that
        // matches only without «Deluxe» or «Remastered» stays apart, marked «Проверьте издание». A catalog that did not answer is named.
        // A channel playlist of a release the page gave is the same release: its ID stays with the card, for the downloads made from it.
        IReadOnlyList<CatalogRelease> channelReleases = channelTask.IsCompletedSuccessfully ? channelTask.Result : [];
        var youtubeReleases = pageReleases.ToList();
        foreach (var release in channelReleases.DistinctBy(r => DiscographyMatching.AlbumKey(r.Title)))
        {
            var same = youtubeReleases.FindIndex(r => r.Id.StartsWith("MPREb_", StringComparison.Ordinal) &&
                DiscographyMatching.ExactKey(r.Title) == DiscographyMatching.ExactKey(release.Title));
            if (same < 0)
                youtubeReleases.Add(release);
            else
                youtubeReleases[same] = youtubeReleases[same] with
                {
                    Aliases = [.. youtubeReleases[same].Aliases, release.Id],
                    CoverUrl = youtubeReleases[same].CoverUrl ?? release.CoverUrl,
                };
        }
        var youtubeFailed = youtubeReleases.Count == 0 && (channelTask.IsFaulted &&
            channelTask.Exception?.InnerException is not (OutboundServiceDisabledException or SourceSearchException { Failure: SourceFailure.Disabled }) ||
            network is { Failed: true });
        var catalogs = new[]
        {
            new SourceCatalog("YouTubeMusic", youtubeReleases, youtubeFailed),
            bandcampTask.IsCompletedSuccessfully
                ? bandcampTask.Result with { Releases = bandcampTask.Result.Releases.DistinctBy(r => (DiscographyMatching.AlbumKey(r.Title), r.SourceType)).ToList() }
                : new SourceCatalog(SourceIds.Bandcamp, [], Failed: bandcampTask.Exception?.InnerException is not OutboundServiceDisabledException),
            soundCloudTask.Result with { Releases = soundCloudTask.Result.Releases.DistinctBy(r => DiscographyMatching.AlbumKey(r.Title)).ToList() },
        };
        var channel = CatalogMerge.Merge(catalogs);
        return new(null, channel, channel.Count, [], YouTube: true) { FailedSources = catalogs.Where(c => c.Failed).Select(c => c.Source).ToList() };
    }

    // The page the owner opened is the catalog of Bandcamp; its failure is judged with the other catalogs.
    private async Task<SourceCatalog> BandcampPageAsync(string page, CancellationToken token) =>
        new(SourceIds.Bandcamp, await bandcamp!.CatalogAsync(page, token).ConfigureAwait(false));

    private async Task<SourceCatalog> FindBandcampAsync(string artist, CancellationToken token)
    {
        if (bandcamp is null)
            return new(SourceIds.Bandcamp, []);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        try { return new(SourceIds.Bandcamp, await bandcamp.FindArtistAsync(artist, limit.Token).ConfigureAwait(false)); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new(SourceIds.Bandcamp, [], Failed: true);
        }
        catch (Exception ex) when (DiscographyDownloads.IsSourceFailure(ex))
        {
            logger.LogInformation("The Bandcamp discography could not be opened ({Error}).", ex.GetType().Name);
            return new(SourceIds.Bandcamp, [], Failed: ex is not OutboundServiceDisabledException);
        }
    }

    public string? CachedBatchPicture(string? artistId, IEnumerable<string> groups) =>
        (artistId is null ? null : covers.CachedArtistPicture(artistId)) ??
        groups.Select(covers.CachedGroupCover).FirstOrDefault(path => path is not null);

    public async Task<ArtistPage?> ArtistPageAsync(DiscographyArtist artist, CancellationToken token)
    {
        if (artist.Source == SourceIds.Bandcamp || artistPage is null || artist.NetworkId is not { } id)
            return null;
        // A page that could not be read is told apart from an artist without a page: the catalog names YouTube Music when nothing else
        // gives its releases.
        try { return await artistPage.OpenAsync(id, token).ConfigureAwait(false) ?? ArtistPage.Unavailable; }
        catch (Exception ex) when (DiscographyDownloads.IsSourceFailure(ex))
        {
            return ArtistPage.Unavailable;
        }
    }

    public async Task<string?> ArtistPictureAsync(DiscographyArtist artist, ArtistPage? page, CancellationToken token)
    {
        if (artist.NetworkId is not { } id || !Uri.TryCreate(page?.ImageUrl ?? artist.NetworkImage, UriKind.Absolute, out var address))
            return null;
        try
        {
            return await covers.GetArtistPictureAsync(artist.Source == SourceIds.Bandcamp ? artist.Key : id, address, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MetadataUnavailableException or OutboundServiceDisabledException or OutboundBlockedException)
        {
            logger.LogDebug("The artist picture was unavailable ({Error}).", ex.GetType().Name);
            return null;
        }
    }

    private async Task<string?> MatchCatalogAsync(IReadOnlyList<MbArtist> candidates, ArtistPage network, OutboundIntent intent, CancellationToken token)
    {
        var titles = network.Releases.Select(r => DiscographyMatching.AlbumKey(r.Title)).ToHashSet(StringComparer.Ordinal);
        string? match = null;
        // MusicBrainz that does not answer here does not answer for the catalog either: its failure reaches the caller, which shows the
        // catalogs of the sources, rather than asking the owner to choose among the artists.
        foreach (var candidate in candidates)
        {
            var (groups, _, _) = await musicBrainz.BrowseDiscographyAsync(candidate.Id, false, token, limit: 100, intent: intent).ConfigureAwait(false);
            if (!groups.Any(g => titles.Contains(DiscographyMatching.AlbumKey(g.Title))))
                continue;
            if (match is not null)
                return null;
            match = candidate.Id;
        }
        return match;
    }

    /// <summary>
    /// Switches MusicBrainz on again, for «Включить» on a discography shown without it.
    /// </summary>
    public void EnableMusicBrainz() => services?.SetEnabled(OutboundProvider.MusicBrainz, true);

    /// <summary>
    /// Finds the artist of MusicBrainz of an artist the owner subscribes to, as the discography does: the one the owner chose, the one
    /// artist of exactly the name, or the artists to choose from.
    /// </summary>
    /// <param name="artist">
    /// The artist.
    /// </param>
    /// <param name="options">
    /// The saved choices of its discography.
    /// </param>
    /// <param name="token">
    /// Cancels the search.
    /// </param>
    /// <returns>
    /// The MBID, or the choices; neither when MusicBrainz is off, did not answer or knows no such artist.
    /// </returns>
    public async Task<(string? Mbid, IReadOnlyList<ArtistChoice> Choices)> ResolveArtistAsync(DiscographyArtist artist, DiscographyOptions options,
        CancellationToken token)
    {
        if (options.ArtistMbid is { } chosen)
            return (chosen, []);
        if (options.UseYouTube || services?.IsEnabled(OutboundProvider.MusicBrainz) == false)
            return (null, []);
        var intent = OutboundIntent.OpenScreen;
        try
        {
            var artists = (await musicBrainz.SearchArtistsAsync(artist.Name, intent, token).ConfigureAwait(false)).Value;
            var exact = artists.Where(a => NameNormalizer.Normalize(a.Name) == NameNormalizer.Normalize(artist.Name)).ToList();
            if (exact.Count == 1)
                return (exact[0].Id, []);
            var matches = (exact.Count > 0 ? exact : artists.Where(a => a.Score is >= 85).ToList()).Take(5).ToList();
            var choices = new List<ArtistChoice>();
            foreach (var candidate in matches)
                choices.Add(new(candidate, await ArtistCoversAsync(candidate.Id, intent, token).ConfigureAwait(false)));
            return (null, choices);
        }
        catch (Exception ex) when (ex is MetadataUnavailableException or OutboundServiceDisabledException && !token.IsCancellationRequested)
        {
            logger.LogInformation("MusicBrainz could not find the artist of a subscription ({Error}).", ex.GetType().Name);
            return (null, []);
        }
    }

    public Task ChooseArtistAsync(DiscographyArtist artist, DiscographyOptions options, string? mbid) =>
        store.SaveOptionsAsync(artist, options with { ArtistMbid = mbid, UseYouTube = mbid is null });

    /// <summary>
    /// Reads the editions of a release with their tracks.
    /// </summary>
    /// <param name="artist">
    /// The artist.
    /// </param>
    /// <param name="release">
    /// The release of the catalog.
    /// </param>
    /// <param name="mbid">
    /// The artist of MusicBrainz, when it is known.
    /// </param>
    /// <param name="fetch">
    /// Whether the network may be asked; otherwise only the remembered editions are read.
    /// </param>
    /// <param name="token">
    /// Cancels the reading.
    /// </param>
    /// <param name="intent">
    /// The purpose of the requests to MusicBrainz, when one screen reads several releases and shares <see cref="OutboundIntent.OpenScreen"/>
    /// among them.
    /// </param>
    /// <returns>
    /// The editions.
    /// </returns>
    public async Task<IReadOnlyList<DiscographyEdition>> EditionsAsync(DiscographyArtist artist, CatalogRelease release,
        string? mbid, bool fetch, CancellationToken token, OutboundIntent? intent = null)
    {
        intent ??= OutboundIntent.OpenScreen;
        if (release.Alternates.Count == 0)
            return await SourceEditionsAsync(artist, release, mbid, fetch, intent, token).ConfigureAwait(false);
        // A release several catalogs know opens from the first one that gives its tracks; the others give their copies as candidates.
        var all = release.Alternates.Prepend(release with { Alternates = [] }).ToList();
        foreach (var known in all)
        {
            try
            {
                if (await SourceEditionsAsync(artist, known, mbid, fetch, intent, token).ConfigureAwait(false) is { Count: > 0 } editions)
                    return fetch ? await WithOtherCopiesAsync(artist, editions, all.Where(r => !ReferenceEquals(r, known)), mbid, intent, token).ConfigureAwait(false)
                        : editions;
            }
            catch (Exception ex) when (DiscographyDownloads.IsSourceFailure(ex) && !ReferenceEquals(known, release.Alternates[^1]))
            {
                logger.LogInformation("The edition of {Source} could not be opened ({Error}).", known.Source, ex.GetType().Name);
            }
        }

        return [];
    }

    // The tracks of the other catalogs of a release, as album copies: a catalog that does not answer adds nothing.
    private async Task<IReadOnlyList<DiscographyEdition>> WithOtherCopiesAsync(DiscographyArtist artist, IReadOnlyList<DiscographyEdition> editions,
        IEnumerable<CatalogRelease> others, string? mbid, OutboundIntent intent, CancellationToken token)
    {
        var copies = new List<AlbumCopy>();
        foreach (var other in others)
        {
            try
            {
                if ((await SourceEditionsAsync(artist, other, mbid, true, intent, token).ConfigureAwait(false)).FirstOrDefault() is { } edition &&
                    CopyOf(edition) is { } copy)
                    copies.Add(copy);
            }
            catch (Exception ex) when (DiscographyDownloads.IsSourceFailure(ex))
            {
                logger.LogInformation("The copy of {Source} could not be opened ({Error}).", other.Source, ex.GetType().Name);
            }
        }

        return copies.Count == 0 ? editions : editions.Select(e => e with { OtherCopies = copies }).ToList();
    }

    /// <summary>
    /// Gives the tracks of an edition of a catalog that can be had as a copy of the album: the tracks with their IDs on the source.
    /// </summary>
    /// <param name="edition">
    /// The edition of Bandcamp, SoundCloud or YouTube Music.
    /// </param>
    /// <returns>
    /// The copy, or <see langword="null"/> when no track of it can be had.
    /// </returns>
    internal static AlbumCopy? CopyOf(DiscographyEdition edition)
    {
        var bandcamp = edition.Source == SourceIds.Bandcamp;
        var tracks = edition.Tracks.Where(t => t.VideoId is { Length: > 0 } && t.StreamAvailable != false &&
                t.SoundCloudCopy is null or { Restriction: SourceRestriction.None })
            .Select(t => new AlbumCopyTrack(t.Position, t.VideoId!, t.Title, t.DurationMs)
            {
                Url = bandcamp ? t.SourceUrl : null, Format = bandcamp ? BandcampClient.Mp3 : t.SoundCloudCopy?.Format,
            }).ToList();
        if (tracks.Count == 0)
            return null;
        if (bandcamp)
        {
            return new(edition.Id, edition.Title, edition.Artist, tracks, 1, BandcampClient.Mp3, SourceIds.Bandcamp, IsPlaylist: false)
            {
                Page = new(edition.SourceUrl, edition.SourcePageId, edition.SourceType == "a" ? edition.SourceId : null),
            };
        }

        return edition.Source == SoundCloudParser.SourceName
            ? new(edition.Id, edition.Title, edition.Artist, tracks, 1, Source: edition.Source, IsPlaylist: false)
            : new(edition.PlaylistId ?? edition.Id, edition.Title, edition.Artist, tracks, 1, Source: edition.Source, IsPlaylist: edition.PlaylistId is not null);
    }

    private async Task<IReadOnlyList<DiscographyEdition>> SourceEditionsAsync(DiscographyArtist artist, CatalogRelease release,
        string? mbid, bool fetch, OutboundIntent intent, CancellationToken token)
    {
        if (release.IsMusicBrainz)
        {
            var releases = fetch
                ? await musicBrainz.BrowseEditionsAsync(release.Id, intent, token).ConfigureAwait(false)
                : await musicBrainz.RememberedEditionsAsync(release.Id, token).ConfigureAwait(false);
            var ids = releases.Select(r => r.Id).ToList();
            var durations = releases.SelectMany(r => r.Media).SelectMany(m => m.Tracks)
                .Where(t => t.RecordingId.Length > 0 && t.LengthMs is > 0)
                .GroupBy(t => t.RecordingId, StringComparer.Ordinal).ToDictionary(g => g.Key,
                    g => (IReadOnlyList<long>)g.Select(t => t.LengthMs!.Value).Distinct().Order().ToList(), StringComparer.Ordinal);
            return releases.Where(r => r.Media.Count > 0 && r.Media.All(m => m.TrackCount == m.Tracks.Count))
                .Select(r => FromMusicBrainz(r, release, artist, mbid, durations) with { RelatedMbids = ids })
                .Where(e => e.Tracks.Count > 0).ToList();
        }
        if (!fetch)
            return [];
        if (release.Source == SourceIds.Bandcamp)
            return bandcamp is not null && await bandcamp.EditionAsync(release, token).ConfigureAwait(false) is { } selected ? [selected] : [];
        if (release.Source == SoundCloudParser.SourceName || release.Id.StartsWith(SoundCloudPrefix, StringComparison.Ordinal))
            return await SoundCloudEditionsAsync(artist, release, token).ConfigureAwait(false);
        var fromChannel = release.Id.StartsWith("OLAK5uy", StringComparison.Ordinal);
        var album = await albums.OpenAsync(release.Id, token).ConfigureAwait(false);
        if (album is { Tracks.Count: > 0 })
            return [await IdentifyAsync(new(release.Id, release.Id, album.Title ?? release.Title,
                album.Artist ?? artist.Name, fromChannel ? null : album.Year?.ToString(System.Globalization.CultureInfo.InvariantCulture), null, true,
                album.Tracks.Select((t, i) => new DiscographyTrack(i + 1, 1, i + 1, t.Title ?? "", t.DurationMs, VideoId: t.VideoId)).ToList(),
                CoverUrl: album.CoverUrl) { SearchCoverUrl = release.CoverUrl, PlaylistId = album.PlaylistId, BrowseId = album.BrowseId })];
        // The channel of the artist is an artist page: a search never reads it by itself.
        if (!fromChannel || OutboundIntent.InSearchReads)
            return [];
        var source = (await youtube.SourceEditionAsync(release, artist.Name, token).ConfigureAwait(false)).FirstOrDefault();
        return source is null ? [] : [await IdentifyAsync(new(release.Id, release.Id, release.Title, artist.Name, null, null, true,
            source.Tracks.Select((t, i) => new DiscographyTrack(i + 1, 1, i + 1, t.Title, t.DurationMs, VideoId: t.Id)).ToList())
            { SearchCoverUrl = release.CoverUrl })];

        async Task<DiscographyEdition> IdentifyAsync(DiscographyEdition edition)
        {
            if (!fromChannel || edition.BrowseId is not null)
                return edition;
            return edition with { BrowseId = await store.LegacyBrowseIdAsync(edition, token).ConfigureAwait(false) };
        }
    }

    // The releases of the account of the artist on SoundCloud; nothing when SoundCloud is off, has no such account or does not answer.
    private async Task<SourceCatalog> SoundCloudReleasesAsync(string artist, CancellationToken token)
    {
        if (soundCloud is not { IsEnabled: true } source)
            return new(SoundCloudParser.SourceName, []);
        try
        {
            // Finding the account and reading its releases is one action of the owner: one row of the journal.
            var intent = OutboundIntent.ArtistDiscography;
            if (await source.FindAccountAsync(artist, token, intent).ConfigureAwait(false) is not { } account)
                return new(SoundCloudParser.SourceName, []);
            var catalog = await source.OpenAsync(account.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), token, intent)
                .ConfigureAwait(false);
            return new(SoundCloudParser.SourceName, catalog.Albums.Select(a => new CatalogRelease(SoundCloudPrefix + a.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), a.Title,
                ReleaseTypes.None, a.Year?.ToString(System.Globalization.CultureInfo.InvariantCulture), PrimaryType: SoundCloudResults.Playlist(a).ReleaseType,
                CoverUrl: SoundCloudResults.Picture(a.ArtworkUrl))
            {
                Source = SoundCloudParser.SourceName,
                SourceId = a.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            }).ToList());
        }
        catch (Exception ex) when (ex is SoundCloudException or SoundCloudFormatException)
        {
            logger.LogInformation("The artist's SoundCloud releases could not be read ({Error}).", ex.GetType().Name);
            return new(SoundCloudParser.SourceName, [], Failed: ex is not SoundCloudException { Error: SoundCloudError.Disabled });
        }
    }

    // A release of SoundCloud is one edition: its tracks read whole (the tail the answer gave as IDs is read by its IDs). A track that
    // can be had without an account carries its ID; a Go+ track, a track closed for the region or one SoundCloud no longer gives does not.
    private async Task<IReadOnlyList<DiscographyEdition>> SoundCloudEditionsAsync(DiscographyArtist artist, CatalogRelease release, CancellationToken token)
    {
        if (soundCloud is null)
            return [];
        var playlist = await soundCloud.ReleaseAsync(release.Id[SoundCloudPrefix.Length..], token).ConfigureAwait(false);
        var tracks = playlist.Tracks.Select((track, i) =>
        {
            var copy = track.IsStub ? null : SoundCloudResults.Track(track);
            var available = SoundCloudCatalog.Available(track);
            return new DiscographyTrack(i + 1, 1, i + 1, track.IsStub ? LinkOutput.Untitled(i + 1) : track.Title, track.DurationMs,
                VideoId: available ? copy?.Id : null, Artist: copy?.Artists.FirstOrDefault())
            {
                SourceUrl = copy?.PageUrl, StreamAvailable = available, SoundCloudCopy = copy,
            };
        }).ToList();
        if (tracks.Count == 0)
            return [];
        return [new(release.Id, release.Id, playlist.Title, playlist.User?.Username ?? artist.Name, playlist.Year?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            null, true, tracks, CoverUrl: SoundCloudResults.Picture(playlist.ArtworkUrl))
        {
            Source = SoundCloudParser.SourceName,
            SourceUrl = playlist.PermalinkUrl,
            IsPlaylist = SoundCloudResults.Playlist(playlist).ReleaseType == "Playlist",
        }];
    }

    internal static DiscographyEdition FromMusicBrainz(MbRelease release, CatalogRelease group, DiscographyArtist artist, string? mbid,
        IReadOnlyDictionary<string, IReadOnlyList<long>>? durations = null)
    {
        var tracks = release.Media.OrderBy(m => m.Position).SelectMany(m => m.Tracks.OrderBy(t => t.Position).Select(t => (m, t)))
            .Select((entry, i) =>
            {
                var credit = MbCreditText.Tags(entry.t.Credits);
                return new DiscographyTrack(i + 1, entry.m.Position, entry.t.Position, entry.t.Title, entry.t.LengthMs,
                    string.IsNullOrEmpty(entry.t.RecordingId) ? null : entry.t.RecordingId, Artist: credit.Text,
                    ArtistMbid: credit.Mbid, RecordingDurationMs: entry.t.RecordingLengthMs,
                    RelatedDurationsMs: durations?.GetValueOrDefault(entry.t.RecordingId)) { CreditedArtists = credit.Artists };
            }).ToList();
        var album = MbCreditText.Tags(release.Credits);
        return new(release.Id, group.Id, release.Title, album.Text ?? artist.Name,
            release.Date, release.Country, release.IsOfficial, tracks, album.Text is null ? mbid : album.Mbid, group.Types,
            DiscCount: Math.Max(1, release.Media.Count), PrimaryType: group.PrimaryType) { CreditedArtists = album.Artists };
    }

    public async Task<DiscographyEdition?> SelectedEditionAsync(CatalogRelease group, IReadOnlyList<DiscographyEdition> editions) =>
        DiscographyMatching.SelectEdition(editions, group.IsMusicBrainz ? await store.SelectedEditionAsync(group.Id).ConfigureAwait(false) : null);

    internal string? CachedEditionCover(DiscographyEdition edition) =>
        covers.CachedEditionCover(edition);

    /// <summary>
    /// Finds artwork for a public search result with an unambiguous artist and album in MusicBrainz.
    /// </summary>
    /// <param name="artist">
    /// The artist name supplied by the search result.
    /// </param>
    /// <param name="album">
    /// The album title supplied by the search result.
    /// </param>
    /// <param name="artworkIntent">
    /// The search's artwork permission and journal run, or <see langword="null"/> to read only from cache.
    /// </param>
    /// <param name="token">
    /// Cancels the lookup.
    /// </param>
    /// <returns>
    /// The path of the album cover, if available.
    /// </returns>
    public async Task<string?> FindAlbumCoverAsync(string artist, string album, OutboundIntent? artworkIntent, CancellationToken token)
    {
        var artistKey = NameNormalizer.Normalize(artist);
        var albumKey = DiscographyMatching.AlbumKey(album);
        if (artistKey.Length == 0 || albumKey.Length == 0)
            return null;

        var intent = services?.IsEnabled(OutboundProvider.CoverArtArchive) == false ? null : artworkIntent?.ForSearchAlbumArtwork();
        // Keep at most one search artwork lookup in the MusicBrainz queue. Cache-only reads never wait for it.
        if (intent is not null)
            await _searchCoverLookup.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var artists = await musicBrainz.TryGetRememberedArtistsAsync(artist, token).ConfigureAwait(false);
            var metadataIntent = services?.IsEnabled(OutboundProvider.MusicBrainz) == false ? null : intent;
            if (artists is null && metadataIntent is not null)
                artists = (await musicBrainz.SearchArtistsAsync(artist, metadataIntent, token).ConfigureAwait(false)).Value;
            var matches = artists?.Where(candidate => NameNormalizer.Normalize(candidate.Name) == artistKey).Take(2).ToList();
            if (matches is not [var matchedArtist])
                return null;

            var groups = await musicBrainz.RememberedReleaseGroupsAsync(matchedArtist.Id, token, allowPartial: true).ConfigureAwait(false);
            if (groups is null && metadataIntent is not null)
                groups = (await musicBrainz.BrowseDiscographyAsync(matchedArtist.Id, false, token,
                    limit: SearchArtworkCatalogPageSize, intent: metadataIntent).ConfigureAwait(false)).Groups;
            var albums = groups?.Where(group => DiscographyMatching.AlbumKey(group.Title) == albumKey).Take(2).ToList();
            if (albums is not [var matchedAlbum])
                return null;

            var editions = await musicBrainz.RememberedEditionsAsync(matchedAlbum.Id, token).ConfigureAwait(false);
            var saved = covers.CachedGroupCover(matchedAlbum.Id) ??
                editions.Select(edition => covers.CachedEditionPreview(edition.Id)).FirstOrDefault(path => path is not null);
            return saved ?? (intent is null ? null : await CoverAsync(matchedAlbum.Id, intent, token).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is MetadataUnavailableException or OutboundServiceDisabledException or OutboundBlockedException or JsonException)
        {
            logger.LogDebug("The search result's album cover was unavailable ({Error}).", ex.GetType().Name);
            return null;
        }
        finally
        {
            if (intent is not null)
                _searchCoverLookup.Release();
        }
    }

    public async Task<string?> EditionCoverAsync(DiscographyEdition edition, CancellationToken token)
    {
        try
        {
            if (edition.IsMusicBrainz)
                return await covers.GetEditionPreviewAsync(edition.Id, OutboundIntent.ArtistDiscography, token).ConfigureAwait(false)
                    ?? await CoverAsync(edition.GroupId, token).ConfigureAwait(false);
            if (Uri.TryCreate(edition.CoverUrl ?? edition.SearchCoverUrl, UriKind.Absolute, out var image))
                return edition.Source is SourceIds.Bandcamp or SoundCloudParser.SourceName
                    ? await covers.GetArtistPictureAsync(edition.Id, image, token).ConfigureAwait(false)
                    : await covers.GetOpenedAlbumArtAsync(edition.Id, image, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MetadataUnavailableException or OutboundServiceDisabledException or OutboundBlockedException)
        {
            logger.LogDebug("The album cover was unavailable ({Error}).", ex.GetType().Name);
        }
        return null;
    }

    public async Task<string?> ReleaseCoverAsync(CatalogRelease release, CancellationToken token)
    {
        // A group without a cover in the archive has the picture its source gave with the release, if any.
        var id = release.Id;
        if (release.IsMusicBrainz)
        {
            var archived = await CoverAsync(release.Id, token).ConfigureAwait(false);
            if (archived is not null || release.CoverUrl is null)
                return archived;
            id = release.Aliases.FirstOrDefault() ?? id;
        }

        try
        {
            var image = release.ArtworkUrl ?? release.CoverUrl;
            if (image is null && release.AllIds.FirstOrDefault(id => id.StartsWith("OLAK5uy", StringComparison.Ordinal)) is { } playlist &&
                YouTubeCoverSource.IsAlbumId(playlist))
            {
                var answer = await cache.GetAsync("youtube-playlist-thumbnail", playlist, TimeSpan.FromDays(7),
                    async ct => await albums.PlaylistThumbnailAsync(playlist, ct).ConfigureAwait(false) ?? string.Empty, token).ConfigureAwait(false);
                image = answer.Payload;
            }
            if (!Uri.TryCreate(image, UriKind.Absolute, out var url))
                return null;
            return release.Source == SourceIds.Bandcamp || !YouTubeCoverSource.IsAlbumId(id)
                ? await covers.GetArtistPictureAsync(id, url, token).ConfigureAwait(false)
                : await covers.GetOpenedAlbumArtAsync(id, url, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MetadataUnavailableException || DiscographyDownloads.IsSourceFailure(ex) ||
            ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            logger.LogDebug("The release cover could not be opened ({Error}).", ex.GetType().Name);
            return null;
        }
    }

    public Task<string?> CoverAsync(string group, CancellationToken token) =>
        CoverAsync(group, OutboundIntent.ArtistDiscography, token);

    private async Task<string?> CoverAsync(string group, OutboundIntent intent, CancellationToken token)
    {
        try
        {
            return await covers.GetGroupFrontAsync(group, intent, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MetadataUnavailableException or OutboundServiceDisabledException)
        {
            logger.LogDebug("The release group cover was unavailable ({Error}).", ex.GetType().Name);
            return null;
        }
    }

    private async Task<IReadOnlyList<string>> ArtistCoversAsync(string mbid, OutboundIntent intent, CancellationToken token)
    {
        try
        {
            var (groups, _, _) = await musicBrainz.BrowseDiscographyAsync(mbid, false, token, limit: 3, intent: intent).ConfigureAwait(false);
            var files = await Task.WhenAll(groups.Select(g => CoverAsync(g.Id, token))).ConfigureAwait(false);
            return files.OfType<string>().ToList();
        }
        catch (MetadataUnavailableException)
        {
            return [];
        }
    }

    internal async Task<IReadOnlyList<CatalogRelease>> ChannelAsync(string artist, OutboundIntent intent, CancellationToken token)
    {
        var answer = await cache.GetAsync(ChannelProvider, NameNormalizer.Normalize(artist), TimeSpan.FromDays(7), async ct =>
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                var releases = await youtube.CatalogAsync(artist, intent, ct).ConfigureAwait(false);
                return JsonSerializer.Serialize(releases, DiscographyJson.Default.IReadOnlyListCatalogRelease);
            }
            catch (Exception ex) when (YouTubeDiagnostics.IsFailure(ex, ct))
            {
                YouTubeDiagnostics.Write(logger, YouTubeDiagnostics.Catalog, "channel", ex, started);
                throw;
            }
        }, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize(answer.Payload, DiscographyJson.Default.IReadOnlyListCatalogRelease) ?? [];
    }
}
