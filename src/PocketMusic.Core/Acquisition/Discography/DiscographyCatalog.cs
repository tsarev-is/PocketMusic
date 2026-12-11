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
    BandcampDiscography? bandcamp = null, SoundCloudCatalog? soundCloud = null)
{
    private const string ChannelProvider = "youtube-discography";

    /// <summary>
    /// The prefix of the IDs of the releases of SoundCloud in a catalog.
    /// </summary>
    public const string SoundCloudPrefix = "soundcloud:";

    public async Task<ArtistCatalog> OpenAsync(DiscographyArtist artist, DiscographyOptions options, bool chooseAgain, CancellationToken token, ArtistPage? network = null)
    {
        if (bandcamp is not null && artist.Source == SourceIds.Bandcamp && artist.NetworkId is { } page)
        {
            var releases = await bandcamp.CatalogAsync(page, token).ConfigureAwait(false);
            return new(null, releases, releases.Count, [], Source: SourceIds.Bandcamp);
        }

        var mbid = chooseAgain ? null : options.ArtistMbid;
        if (mbid is null && (chooseAgain || !options.UseYouTube))
        {
            var artists = (await musicBrainz.SearchArtistsAsync(artist.Name, OutboundIntent.ArtistDiscography, token).ConfigureAwait(false)).Value;
            var exact = artists.Where(a => NameNormalizer.Normalize(a.Name) == NameNormalizer.Normalize(artist.Name)).ToList();
            var matches = (exact.Count > 0 ? exact : artists.Where(a => a.Score is >= 85).ToList()).Take(5).ToList();
            if (!chooseAgain && matches.Count > 1 && network is { Releases.Count: > 0 })
                mbid = await MatchCatalogAsync(matches, network, token).ConfigureAwait(false);
            if (mbid is null && (matches.Count > 1 || matches.Count > 0 && (chooseAgain || exact.Count == 0)))
            {
                var choices = new List<ArtistChoice>();
                foreach (var candidate in matches)
                    choices.Add(new(candidate, await ArtistCoversAsync(candidate.Id, token).ConfigureAwait(false)));
                return new(null, [], 0, choices);
            }
            if (mbid is null && matches.FirstOrDefault() is { } single)
                mbid = single.Id;
        }

        if (mbid is null)
        {
            // An artist without an MBID: the releases of its YouTube channel, of Bandcamp and of its SoundCloud account. A failed channel is
            // passed over when another source found releases.
            var channelTask = ChannelAsync(artist.Name, OutboundIntent.ArtistDiscography, token);
            var bandcampTask = artist.NetworkId is null
                ? FindBandcampAsync(artist.Name, token) : Task.FromResult<IReadOnlyList<CatalogRelease>>([]);
            var soundCloudTask = SoundCloudReleasesAsync(artist.Name, token);

            try { await Task.WhenAll(channelTask, bandcampTask, soundCloudTask).ConfigureAwait(false); }
            catch (Exception ex) when (channelTask.IsFaulted && bandcampTask.IsCompletedSuccessfully && soundCloudTask.IsCompletedSuccessfully &&
                bandcampTask.Result.Count + soundCloudTask.Result.Count > 0 && DiscographyDownloads.IsSourceFailure(ex))
            {
                logger.LogInformation("The YouTube discography could not be opened ({Error}).", ex.GetType().Name);
            }

            // Keep each source's edition until the shared copy chooser can compare their tracklists; a release of SoundCloud that
            // YouTube Music or Bandcamp already gives is listed once, from them (YouTube Music, Bandcamp, SoundCloud).
            IReadOnlyList<CatalogRelease> youtubeReleases = channelTask.IsCompletedSuccessfully ? channelTask.Result : [];
            var listed = youtubeReleases.DistinctBy(r => DiscographyMatching.AlbumKey(r.Title))
                .Concat(bandcampTask.Result.DistinctBy(r => (DiscographyMatching.AlbumKey(r.Title), r.SourceType))).ToList();
            var keys = listed.Select(r => DiscographyMatching.AlbumKey(r.Title)).ToHashSet(StringComparer.Ordinal);
            var channel = listed.Concat(soundCloudTask.Result.Where(r => !keys.Contains(DiscographyMatching.AlbumKey(r.Title)))
                .DistinctBy(r => DiscographyMatching.AlbumKey(r.Title))).ToList();
            return new(null, channel, channel.Count, [], YouTube: true);
        }
        var result = await musicBrainz.BrowseDiscographyAsync(mbid, options.IncludeUnofficial, token).ConfigureAwait(false);
        var official = options.IncludeUnofficial
            ? (await musicBrainz.BrowseDiscographyAsync(mbid, false, token).ConfigureAwait(false)).Groups.Select(g => g.Id).ToHashSet()
            : null;
        return new(mbid, result.Groups.Select(g => new CatalogRelease(g.Id, g.Title, DiscographyMatching.TypeOf(g), g.FirstReleaseDate,
            official?.Contains(g.Id) ?? true, g.PrimaryType)).ToList(), result.Total, [], Capped: result.Capped);
    }

    private async Task<IReadOnlyList<CatalogRelease>> FindBandcampAsync(string artist, CancellationToken token)
    {
        if (bandcamp is null)
            return [];
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        try { return await bandcamp.FindArtistAsync(artist, limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return [];
        }
        catch (Exception ex) when (DiscographyDownloads.IsSourceFailure(ex))
        {
            logger.LogInformation("The Bandcamp discography could not be opened ({Error}).", ex.GetType().Name);
            return [];
        }
    }

    public string? CachedBatchPicture(string? artistId, IEnumerable<string> groups) =>
        (artistId is null ? null : covers.CachedArtistPicture(artistId)) ??
        groups.Select(covers.CachedGroupCover).FirstOrDefault(path => path is not null);

    public async Task<ArtistPage?> ArtistPageAsync(DiscographyArtist artist, CancellationToken token)
    {
        if (artist.Source == SourceIds.Bandcamp || artistPage is null || artist.NetworkId is not { } id)
            return null;
        try { return await artistPage.OpenAsync(id, token).ConfigureAwait(false); }
        catch (Exception ex) when (DiscographyDownloads.IsSourceFailure(ex))
        {
            logger.LogInformation("The artist's YouTube Music page could not be opened ({Error}).", ex.GetType().Name);
            return null;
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

    private async Task<string?> MatchCatalogAsync(IReadOnlyList<MbArtist> candidates, ArtistPage network, CancellationToken token)
    {
        var titles = network.Releases.Select(r => DiscographyMatching.AlbumKey(r.Title)).ToHashSet(StringComparer.Ordinal);
        string? match = null;
        try
        {
            foreach (var candidate in candidates)
            {
                var (groups, _, _) = await musicBrainz.BrowseDiscographyAsync(candidate.Id, false, token, limit: 100).ConfigureAwait(false);
                if (!groups.Any(g => titles.Contains(DiscographyMatching.AlbumKey(g.Title))))
                    continue;
                if (match is not null)
                    return null;
                match = candidate.Id;
            }
        }
        catch (MetadataUnavailableException)
        {
            return null;
        }
        return match;
    }

    public Task ChooseArtistAsync(DiscographyArtist artist, DiscographyOptions options, string? mbid) =>
        store.SaveOptionsAsync(artist, options with { ArtistMbid = mbid, UseYouTube = mbid is null });

    public async Task<IReadOnlyList<DiscographyEdition>> EditionsAsync(DiscographyArtist artist, CatalogRelease release,
        string? mbid, bool fetch, CancellationToken token)
    {
        if (release.IsMusicBrainz)
        {
            var releases = fetch
                ? await musicBrainz.BrowseEditionsAsync(release.Id, token).ConfigureAwait(false)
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
        if (!fromChannel)
            return [];
        var source = (await youtube.SourceEditionAsync(release, artist.Name, token).ConfigureAwait(false)).FirstOrDefault();
        return source is null ? [] : [await IdentifyAsync(new(release.Id, release.Id, release.Title, artist.Name, null, null, true,
            source.Tracks.Select((t, i) => new DiscographyTrack(i + 1, 1, i + 1, t.Title, t.DurationMs, VideoId: t.Id)).ToList()))];

        async Task<DiscographyEdition> IdentifyAsync(DiscographyEdition edition)
        {
            if (!fromChannel || edition.BrowseId is not null)
                return edition;
            return edition with { BrowseId = await store.LegacyBrowseIdAsync(edition, token).ConfigureAwait(false) };
        }
    }

    // The releases of the account of the artist on SoundCloud; nothing when SoundCloud is off, has no such account or does not answer.
    private async Task<IReadOnlyList<CatalogRelease>> SoundCloudReleasesAsync(string artist, CancellationToken token)
    {
        if (soundCloud is not { IsEnabled: true } source)
            return [];
        try
        {
            // Finding the account and reading its releases is one action of the owner: one row of the journal.
            var intent = OutboundIntent.ArtistDiscography;
            if (await source.FindAccountAsync(artist, token, intent).ConfigureAwait(false) is not { } account)
                return [];
            var catalog = await source.OpenAsync(account.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), token, intent)
                .ConfigureAwait(false);
            return catalog.Albums.Select(a => new CatalogRelease(SoundCloudPrefix + a.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), a.Title,
                ReleaseTypes.None, a.Year?.ToString(System.Globalization.CultureInfo.InvariantCulture), PrimaryType: SoundCloudResults.Playlist(a).ReleaseType)
            {
                Source = SoundCloudParser.SourceName,
                SourceId = a.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            }).ToList();
        }
        catch (Exception ex) when (ex is SoundCloudException or SoundCloudFormatException)
        {
            logger.LogInformation("The artist's SoundCloud releases could not be read ({Error}).", ex.GetType().Name);
            return [];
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
            return new DiscographyTrack(i + 1, 1, i + 1, track.IsStub ? $"Трек {i + 1}" : track.Title, track.DurationMs,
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
            .Select((entry, i) => new DiscographyTrack(i + 1, entry.m.Position, entry.t.Position, entry.t.Title, entry.t.LengthMs,
                string.IsNullOrEmpty(entry.t.RecordingId) ? null : entry.t.RecordingId,
                Artist: entry.t.Credits.Count > 0 ? MbCreditText.Join(entry.t.Credits) : null,
                ArtistMbid: entry.t.Credits.FirstOrDefault()?.ArtistId, RecordingDurationMs: entry.t.RecordingLengthMs,
                RelatedDurationsMs: durations?.GetValueOrDefault(entry.t.RecordingId))).ToList();
        return new(release.Id, group.Id, release.Title, release.Credits.Count > 0 ? MbCreditText.Join(release.Credits) : artist.Name,
            release.Date, release.Country, release.IsOfficial, tracks, release.Credits.FirstOrDefault()?.ArtistId ?? mbid, group.Types,
            DiscCount: Math.Max(1, release.Media.Count), PrimaryType: group.PrimaryType);
    }

    public async Task<DiscographyEdition?> SelectedEditionAsync(CatalogRelease group, IReadOnlyList<DiscographyEdition> editions) =>
        DiscographyMatching.SelectEdition(editions, group.IsMusicBrainz ? await store.SelectedEditionAsync(group.Id).ConfigureAwait(false) : null);

    internal string? CachedEditionCover(DiscographyEdition edition) =>
        covers.CachedEditionCover(edition);

    public async Task<string?> EditionCoverAsync(DiscographyEdition edition, CancellationToken token)
    {
        try
        {
            if (edition.IsMusicBrainz)
                return await covers.GetEditionPreviewAsync(edition.Id, OutboundIntent.ArtistDiscography, token).ConfigureAwait(false)
                    ?? await CoverAsync(edition.GroupId, token).ConfigureAwait(false);
            if (Uri.TryCreate(edition.CoverUrl, UriKind.Absolute, out var image))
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
        if (release.IsMusicBrainz)
            return await CoverAsync(release.Id, token).ConfigureAwait(false);
        if (!Uri.TryCreate(release.ArtworkUrl, UriKind.Absolute, out var url))
            return null;
        try
        {
            return release.Source == SourceIds.Bandcamp
                ? await covers.GetArtistPictureAsync(release.Id, url, token).ConfigureAwait(false)
                : await covers.GetOpenedAlbumArtAsync(release.Id, url, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MetadataUnavailableException or OutboundServiceDisabledException or OutboundBlockedException)
        {
            logger.LogDebug("The release cover could not be opened ({Error}).", ex.GetType().Name);
            return null;
        }
    }

    public async Task<string?> CoverAsync(string group, CancellationToken token)
    {
        try
        {
            return await covers.GetGroupFrontAsync(group, OutboundIntent.ArtistDiscography, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MetadataUnavailableException or OutboundServiceDisabledException)
        {
            logger.LogDebug("The release group cover was unavailable ({Error}).", ex.GetType().Name);
            return null;
        }
    }

    private async Task<IReadOnlyList<string>> ArtistCoversAsync(string mbid, CancellationToken token)
    {
        try
        {
            var (groups, _, _) = await musicBrainz.BrowseDiscographyAsync(mbid, false, token, limit: 3).ConfigureAwait(false);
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
            JsonSerializer.Serialize(await youtube.CatalogAsync(artist, intent, ct).ConfigureAwait(false), DiscographyJson.Default.IReadOnlyListCatalogRelease),
            token).ConfigureAwait(false);
        return JsonSerializer.Deserialize(answer.Payload, DiscographyJson.Default.IReadOnlyListCatalogRelease) ?? [];
    }
}
