using System.Text.Json;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.SoundCloud;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Acquisition.Discography;

/// <summary>
/// Finds the songs of an opened artist that no catalog lists: on the channels its downloaded songs came from, on its own channels, and
/// among the uploads of others that credit it. Only the name of the artist and the IDs of its recordings and channels go out, under the
/// operation of the discography.
/// </summary>
/// <param name="library">
/// The collection.
/// </param>
/// <param name="sources">
/// The sources of the network search; Soulseek, whose files name no uploader, is not asked.
/// </param>
/// <param name="youtube">
/// Lists the uploads of channels.
/// </param>
/// <param name="channels">
/// Finds the channel of a downloaded video.
/// </param>
/// <param name="collection">
/// Tells which songs the collection has.
/// </param>
/// <param name="cache">
/// The remembered answers.
/// </param>
/// <param name="time">
/// The clock.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
/// <param name="soundCloud">
/// The accounts of SoundCloud, or <see langword="null"/>.
/// </param>
/// <param name="aliases">
/// The other spellings of the artists the phone knows, or <see langword="null"/>.
/// </param>
public sealed class ArtistSongSearch(LibraryDatabase library, IEnumerable<ISearchSource> sources, YouTubeDiscography youtube, YouTubeVideoChannels channels,
    CollectionMatcher collection, MetadataCache cache, TimeProvider time, ILogger<ArtistSongSearch> logger, SoundCloudCatalog? soundCloud = null,
    IArtistAliases? aliases = null)
{
    private const string Provider = "artist-songs";
    private const int MostChannels = 3;
    private const int KnownVideos = 3;
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    // Nothing found or a source that did not answer: worth another look sooner.
    private static readonly TimeSpan ShortLifetime = TimeSpan.FromDays(1);
    private static readonly TimeSpan SourceTime = TimeSpan.FromSeconds(12);

    private readonly List<ISearchSource> _sources = sources.Where(s => s.Provider != OutboundProvider.Soulseek).ToList();

    /// <summary>
    /// Tells whether the other songs of an artist are worth looking for without a press of the owner.
    /// </summary>
    /// <param name="artist">
    /// The artist.
    /// </param>
    /// <param name="catalog">
    /// What the catalogs know of it.
    /// </param>
    /// <param name="token">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when a source is on and the catalogs know little of the artist, or nothing of what the collection has of it.
    /// </returns>
    public async Task<bool> IsWorthAskingAsync(DiscographyArtist artist, ArtistCatalog catalog, CancellationToken token) =>
        _sources.Any(s => s.IsEnabled) && ArtistSongRules.IsPoor(catalog, await KnownAsync(artist, token).ConfigureAwait(false));

    /// <summary>
    /// Reads the songs of the artist in the collection, the newest downloads first.
    /// </summary>
    /// <param name="artist">
    /// The artist.
    /// </param>
    /// <param name="token">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The songs.
    /// </returns>
    // The page of an artist in a source is of that very artist; the collection may have only a namesake of it.
    internal Task<IReadOnlyList<KnownSong>> KnownAsync(DiscographyArtist artist, CancellationToken token) => artist is { LocalId: null, NetworkId.Length: > 0 }
        ? Task.FromResult<IReadOnlyList<KnownSong>>([]) : library.ReadAsync(
        IReadOnlyList<KnownSong> (c) => c.Query("""
            SELECT coalesce(t.title_override,r.title), coalesce(f.duration_ms,r.duration_ms),
                (SELECT p.source_id FROM provenance p WHERE p.file_id=f.id AND p.source='download' ORDER BY p.id DESC LIMIT 1), al.title
            FROM track t JOIN recording r ON r.id=t.recording_id
            LEFT JOIN release al ON al.id=t.release_id
            LEFT JOIN track_file tf ON tf.track_id=t.id AND tf.is_primary=1
            LEFT JOIN file f ON f.id=tf.file_id
            WHERE t.state='active' AND EXISTS (SELECT 1 FROM recording_artist ra WHERE ra.recording_id=r.id AND
                (ra.artist_id=@id OR @id IS NULL AND ra.artist_id IN (SELECT artist_id FROM artist_spelling WHERE name_norm=@name)))
            ORDER BY t.added_at DESC, t.id DESC LIMIT 500
            """, r => new KnownSong(r.GetString(0), r.GetInt64OrNull(1), r.GetStringOrNull(2), r.GetStringOrNull(3)),
            ("@id", artist.LocalId), ("@name", NameNormalizer.Normalize(artist.Name))), token);

    /// <summary>
    /// Gets what an earlier search found, without a request.
    /// </summary>
    /// <param name="artist">
    /// The artist.
    /// </param>
    /// <param name="token">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The songs, or <see langword="null"/> when nothing fresh is remembered.
    /// </returns>
    public async Task<ArtistSongs?> RememberedAsync(DiscographyArtist artist, CancellationToken token) =>
        await cache.TryGetAsync(Provider, KeyOf(artist), token).ConfigureAwait(false) is { } stored && !stored.IsExpired(time.GetUtcNow()) ? Read(stored.Payload) : null;

    /// <summary>
    /// Asks the sources for the songs of an artist and sorts them out.
    /// </summary>
    /// <param name="artist">
    /// The artist.
    /// </param>
    /// <param name="token">
    /// Cancels the search: the owner left the page.
    /// </param>
    /// <returns>
    /// The songs.
    /// </returns>
    /// <exception cref="SourceSearchException">
    /// No source is switched on, or none answered.
    /// </exception>
    public async Task<ArtistSongs> FindAsync(DiscographyArtist artist, CancellationToken token)
    {
        var enabled = _sources.Where(s => s.IsEnabled).ToList();
        if (enabled.Count == 0)
            throw new SourceSearchException(SourceFailure.Disabled);
        // One search is one action of the owner: one line of the journal for every source.
        var intent = OutboundIntent.ArtistDiscography;
        intent.OwnerCancellation = token;
        var known = await KnownAsync(artist, token).ConfigureAwait(false);
        var spellings = aliases is null ? ArtistNames.None : await aliases.LoadAsync(token).ConfigureAwait(false);
        var own = artist.LocalId is { } id ? spellings.Of(id) : spellings.Of([artist.Name]);
        IReadOnlyList<string> names = [artist.Name, .. own.Where(n => n != artist.Name)];

        var origins = OriginsAsync(known, intent, token);
        var answers = await Task.WhenAll(enabled.Select(s => AskAsync(s, artist.Name, names, spellings, intent, token))).ConfigureAwait(false);
        var found = answers.SelectMany(a => a.Results).ToList();
        var accounts = (await origins.ConfigureAwait(false)).ToList();
        var evidence = new ArtistEvidence(names, known,
        [
            .. accounts.Select(a => ArtistSongRules.Account(InnerTubeSearchParser.SourceName, a.Id)),
            // The account of a song the collection has is told by the search too, when it gave that very copy.
            .. found.Where(r => known.Any(k => k.SourceRef == r.Ref)).Select(ArtistSongRules.AccountOf).OfType<string>(),
            .. artist.NetworkId is { Length: > 0 } page ? [ArtistSongRules.Account(artist.Source, page)] : Array.Empty<string>(),
        ]);
        var listings = enabled.Any(s => s.Id == InnerTubeSearchParser.SourceName)
            ? await ListAsync(artist.Name, evidence, accounts, found, intent, token).ConfigureAwait(false) : [];
        // The channels of the downloaded songs answer also when the search by the name does not.
        if (listings.Count == 0 && answers.All(a => a.Failure is not null))
            throw new SourceSearchException(answers.Select(a => a.Failure!.Value).Contains(SourceFailure.Unreachable) ? SourceFailure.Unreachable : answers[0].Failure!.Value);
        found.AddRange(await SoundCloudAsync(names, found, intent, token).ConfigureAwait(false));

        var (songs, namesakes) = await Task.Run(() => ArtistSongRules.Sort(evidence, found, listings), token).ConfigureAwait(false);
        var result = new ArtistSongs(songs, namesakes, answers.Where(a => a.Failure is not null).Select(a => a.Source).ToList());
        logger.LogInformation("Other songs of an artist: {Found} results and {Channels} channels gave {Songs} songs and {Namesakes} of possible namesakes; {Failed} sources did not answer.",
            found.Count, listings.Count, songs.Count, namesakes.Count, result.FailedSources.Count);
        await cache.PutAsync(Provider, KeyOf(artist), JsonSerializer.Serialize(result, DiscographyJson.Default.ArtistSongs),
            result.IsEmpty || result.FailedSources.Count > 0 ? ShortLifetime : Lifetime, token).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Makes the cards of the songs: the copies of one recording share a card, and the songs the collection has are left out.
    /// </summary>
    /// <param name="songs">
    /// The songs.
    /// </param>
    /// <param name="token">
    /// Cancels the work.
    /// </param>
    /// <returns>
    /// The cards.
    /// </returns>
    public Task<IReadOnlyList<TrackCard>> CardsAsync(IReadOnlyList<RawResult> songs, CancellationToken token) => Task.Run(async Task<IReadOnlyList<TrackCard>>? () =>
    {
        var builder = new OnlineResultsBuilder(0, string.Empty);
        foreach (var song in songs)
        {
            token.ThrowIfCancellationRequested();
            builder.Add(song);
        }

        var cards = new List<TrackCard>();
        foreach (var card in builder.Publish().Tracks)
        {
            var owned = false;
            foreach (var copy in card.Copies)
                owned = owned || (await collection.TrackAsync(copy, token).ConfigureAwait(false)).State != OwnedState.No;
            if (!owned)
                cards.Add(card);
        }

        return cards;
    }, token);

    /// <summary>
    /// Tells whether the page of the artist already offers a song: on a release of the catalog, or as a single of it.
    /// </summary>
    /// <param name="catalog">
    /// The opened catalog.
    /// </param>
    /// <param name="card">
    /// The song.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the song is on the page without this search.
    /// </returns>
    public static bool IsListed(ArtistCatalog catalog, TrackCard card) => ArtistSongRules.IsListed(catalog, card);

    private static ArtistSongs? Read(string payload)
    {
        try { return JsonSerializer.Deserialize(payload, DiscographyJson.Default.ArtistSongs); }
        catch (JsonException) { return null; }
    }

    // Two artists of the collection may share a name: the one of the collection is its own key.
    private static string KeyOf(DiscographyArtist artist) => artist.Key + "|" + NameNormalizer.Normalize(artist.Name);

    private async Task<IReadOnlyList<VideoChannel>> OriginsAsync(IReadOnlyList<KnownSong> known, OutboundIntent intent, CancellationToken token)
    {
        if (!_sources.Any(s => s.Id == InnerTubeSearchParser.SourceName && s.IsEnabled))
            return [];
        const string prefix = InnerTubeSearchParser.SourceName + ":";
        var videos = known.Select(k => k.SourceRef).OfType<string>().Where(r => r.StartsWith(prefix, StringComparison.Ordinal))
            .Select(r => r[prefix.Length..]).Distinct(StringComparer.Ordinal).Take(KnownVideos);
        var found = await Task.WhenAll(videos.Select(id => channels.FindAsync(id, intent, token))).ConfigureAwait(false);
        return found.OfType<VideoChannel>().DistinctBy(c => c.Id).ToList();
    }

    private sealed record Answer(string Source, IReadOnlyList<RawResult> Results, SourceFailure? Failure);

    private async Task<Answer> AskAsync(ISearchSource source, string name, IReadOnlyList<string> names, ArtistNames spellings, OutboundIntent intent, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(SourceTime);
        var found = new List<RawResult>();
        bool Suits(RawResult raw) => ArtistSongRules.Credits(raw, names);
        try
        {
            await source.PrepareAsync(intent, limit.Token).ConfigureAwait(false);
            // The Latin spelling is asked for only when the name itself gave nothing of the artist.
            foreach (var query in SourceQueryPlanner.Variants(name, source.QueryStyle, source.PlansOwnVariants, spellings))
            {
                found.AddRange((await source.FindTracksAsync(query, Suits, intent, limit.Token).ConfigureAwait(false)).Select(WithPlainPicture));
                if (found.Any(Suits))
                    break;
            }

            return new(source.Id, found, null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            logger.LogInformation("{Source} did not answer for the songs of an artist ({Error}).", source.Id, ex.GetType().Name);
            return new(source.Id, found, found.Count > 0 ? null : (ex as SourceSearchException)?.Failure ?? SourceFailure.Unreachable);
        }
    }

    // The operation of the discography loads a still of a video by its plain address only, without the size and the signature of a search.
    private static RawResult WithPlainPicture(RawResult raw) =>
        Uri.TryCreate(raw.ThumbnailUrl, UriKind.Absolute, out var url) && url.IdnHost == "i.ytimg.com" && url.Query.Length > 0
            ? raw with { ThumbnailUrl = url.GetLeftPart(UriPartial.Path) } : raw;

    // The channels worth reading: where the songs of the collection came from, the ones named as the artist, and the ones that credit it in
    // more than one upload. Two pages of a channel are read in one run of yt-dlp.
    private async Task<IReadOnlyList<ChannelListing>> ListAsync(string name, ArtistEvidence artist, IReadOnlyList<VideoChannel> origins, IReadOnlyList<RawResult> found,
        OutboundIntent intent, CancellationToken token)
    {
        var uploads = found.Where(r => r is { Source: InnerTubeSearchParser.SourceName, ChannelId: not null }).GroupBy(r => r.ChannelId!, StringComparer.Ordinal).ToList();
        var chosen = origins.Where(c => !c.IsTopic).Select(c => (c.Id, Own: ArtistSongRules.IsChannelName(c.Name, artist.Names)))
            .Concat(uploads.Where(g => ArtistSongRules.IsChannelName(g.First().Artists.FirstOrDefault(), artist.Names)).Select(g => (Id: g.Key, Own: true)))
            .Concat(uploads.Where(g => g.Count(r => ArtistSongRules.Credits(r, artist.Names)) >= 2).OrderByDescending(g => g.Count()).Select(g => (Id: g.Key, Own: false)))
            .Where(c => c.Id.StartsWith("UC", StringComparison.Ordinal)).DistinctBy(c => c.Id).Take(MostChannels).Select(c => (c.Id, Search: !c.Own)).ToList();
        if (chosen.Count == 0)
            return [];
        var russian = artist.Names.Concat(artist.Known.Select(k => k.Title)).Concat(uploads.SelectMany(g => g).Select(r => r.Title)).Any(TranslitKey.HasCyrillic);
        try
        {
            return await youtube.UploadsAsync(chosen, name, russian ? "ru" : "en", intent, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            // A channel without a list of videos, or one that did not answer: the search by the name stands on its own.
            logger.LogInformation("The uploads of {Count} channels could not be read ({Error}).", chosen.Count, ex.GetType().Name);
            return [];
        }
    }

    // The account of the artist on SoundCloud holds more than the search by the name gives.
    private async Task<IReadOnlyList<RawResult>> SoundCloudAsync(IReadOnlyList<string> names, IReadOnlyList<RawResult> found, OutboundIntent intent, CancellationToken token)
    {
        if (soundCloud is not { IsEnabled: true } ||
            found.FirstOrDefault(r => r.Source == SoundCloudParser.SourceName && r.ArtistId is not null && ArtistSongRules.IsChannelName(r.SourceArtistName, names)) is not { } account)
            return [];
        try
        {
            return (await soundCloud.TracksAsync(account.ArtistId!, intent, token).ConfigureAwait(false)).Items.Select(t => SoundCloudResults.Track(t)).ToList();
        }
        catch (Exception ex) when (ex is SoundCloudException or SoundCloudFormatException)
        {
            logger.LogInformation("The tracks of a SoundCloud account could not be read ({Error}).", ex.GetType().Name);
            return [];
        }
    }
}
