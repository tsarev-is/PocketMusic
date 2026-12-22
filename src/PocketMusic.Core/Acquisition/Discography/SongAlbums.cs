using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.SoundCloud;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Acquisition.Discography;

/// <summary>
/// An album of a source that holds a song.
/// </summary>
/// <param name="Source">
/// The source.
/// </param>
/// <param name="Id">
/// The ID of the album on the source.
/// </param>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="Artist">
/// The artist, or the account that uploaded the album.
/// </param>
/// <param name="ArtistId">
/// The ID of the artist on the source.
/// </param>
/// <param name="ThumbnailUrl">
/// The picture.
/// </param>
public sealed record SongAlbum(string Source, string Id, string Title, string? Artist, string? ArtistId = null, string? ThumbnailUrl = null);

/// <summary>
/// Finds the whole album of one song, of the collection or outside it: first where the song came from, then by its names.
/// </summary>
/// <param name="writer">
/// The library.
/// </param>
/// <param name="network">
/// The tracks outside the collection.
/// </param>
/// <param name="songs">
/// The search of songs that names the album of each: YouTube Music.
/// </param>
/// <param name="soundCloud">
/// The accounts and sets of SoundCloud.
/// </param>
/// <param name="countTracks">
/// Reads how many tracks an album has.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
public sealed class SongAlbums(LibraryDbWriter writer, NetworkTrackStore network, ICandidateSource songs, SoundCloudCatalog? soundCloud,
    Func<SongAlbum, CancellationToken, Task<int>> countTracks, ILogger<SongAlbums> logger)
{
    // An album under the name of the song may be its single: only the number of the tracks tells.
    private const int TracksOfAlbum = 4;
    private const int MostCounted = 3;

    private sealed record Song(string Title, string? Artist, string? Album, string? Source, string? Id)
    {
        public string? AccountId { get; init; }

        public string? AlbumId { get; init; }

        public string? ThumbnailUrl { get; init; }
    }

    /// <summary>
    /// Finds the album of a song.
    /// </summary>
    /// <param name="trackId">
    /// The track: of the collection, or a negative number of a track outside it.
    /// </param>
    /// <param name="token">
    /// The cancellation token.
    /// </param>
    /// <returns>
    /// The album, or <see langword="null"/> when no source knows one. A source that did not answer throws its error when no other one found the album.
    /// </returns>
    public async Task<SongAlbum?> FindAsync(long trackId, CancellationToken token)
    {
        if (await ReadAsync(trackId, token).ConfigureAwait(false) is not { } song)
            return null;

        Exception? failure = null;
        SongAlbum? single = null;
        var account = song.AccountId;
        var intent = OutboundIntent.ArtistDiscography;
        intent.OwnerCancellation = token;
        foreach (var way in new Func<Task<(SongAlbum? Album, bool Whole)>>[]
        {
            () => Task.FromResult((OfBandcamp(song), true)),
            () => OfSoundCloudAsync(albums: true),
            () => ByNamesAsync(song, intent, token),
            // Many artists keep an album as a plain playlist.
            () => OfSoundCloudAsync(albums: false),
        })
        {
            try
            {
                var (album, whole) = await way().ConfigureAwait(false);
                if (album is not null && whole)
                    return album;
                single ??= album;
            }
            catch (Exception exception) when (DiscographyDownloads.IsSourceFailure(exception))
            {
                logger.LogInformation("A source did not name the album of a song ({Error}).", exception.GetType().Name);
                failure ??= exception;
            }
        }

        if (single is null && failure is not null)
            ExceptionDispatchInfo.Throw(failure);
        return single;

        // Only the sets of the account that uploaded the song: the sets other people put it into are not its album.
        async Task<(SongAlbum? Album, bool Whole)> OfSoundCloudAsync(bool albums)
        {
            if (song.Source != SoundCloudParser.SourceName || song.Id is not { Length: > 0 } id || !id.All(char.IsAsciiDigit) || soundCloud?.IsEnabled != true)
                return default;
            account ??= await soundCloud.UploaderAsync(id, intent, token).ConfigureAwait(false);
            if (account is null)
                return default;
            var sets = await soundCloud.SetsWithAsync(account, id, albums, intent, token).ConfigureAwait(false);
            return (sets.Select(SoundCloudResults.Playlist).OrderByDescending(set => IsNamed(song, set.Title))
                .Select(set => new SongAlbum(set.Source, set.Id, set.Title, set.Artists.FirstOrDefault(), set.ArtistId, set.ThumbnailUrl)).FirstOrDefault(), true);
        }
    }

    /// <summary>
    /// Finds the whole album of an album of the collection by its first song.
    /// </summary>
    /// <param name="releaseId">
    /// The album.
    /// </param>
    /// <param name="token">
    /// The cancellation token.
    /// </param>
    /// <returns>
    /// The album, as <see cref="FindAsync"/> gives it.
    /// </returns>
    public async Task<SongAlbum?> FindOfReleaseAsync(long releaseId, CancellationToken token)
    {
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        var track = await writer.Database.ReadAsync(c => c.Scalar<long>(
            "SELECT id FROM track WHERE release_id = @r AND state = 'active' ORDER BY coalesce(disc_no, 1), coalesce(track_no, 9999), id LIMIT 1", ("@r", releaseId)), token)
            .ConfigureAwait(false);
        return track == 0 ? null : await FindAsync(track, token).ConfigureAwait(false);
    }

    private async Task<Song?> ReadAsync(long trackId, CancellationToken token)
    {
        if (NetworkTrackIds.IsNetwork(trackId))
        {
            if ((await network.ReadAsync([trackId], token).ConfigureAwait(false)).FirstOrDefault() is not { } track)
                return null;
            var raw = NetworkTrackTable.CopyOf(track).Raw;
            return new(track.Title, track.Artist, raw.Album ?? track.Album, raw.Source, raw.Id)
            {
                AccountId = raw.ArtistId, AlbumId = raw.AlbumId, ThumbnailUrl = raw.ThumbnailUrl,
            };
        }

        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Query("""
            SELECT coalesce(t.title_override, rec.title),
                (SELECT a.name FROM recording_credit ra JOIN artist a ON a.id = ra.artist_id
                 WHERE ra.recording_id = rec.id AND ra.role = 'primary' AND a.kind <> 'unknown' ORDER BY ra.position LIMIT 1),
                f.fact_album, p.source_id,
                CASE WHEN json_valid(p.verification_json) THEN json_extract(p.verification_json, '$.bandId') END,
                CASE WHEN json_valid(p.verification_json) THEN json_extract(p.verification_json, '$.releaseId') END
            FROM track t JOIN recording rec ON rec.id = t.recording_id
            LEFT JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1
            LEFT JOIN file f ON f.id = tf.file_id
            LEFT JOIN provenance p ON p.id = (SELECT max(o.id) FROM provenance o WHERE o.file_id = f.id AND o.source = 'download')
            WHERE t.id = @t
            """, r =>
            {
                var origin = r.GetStringOrNull(3)?.Split(':', 2);
                return new Song(r.GetString(0), r.GetStringOrNull(1), r.GetStringOrNull(2), origin?[0], origin is [_, var id] ? id : null)
                {
                    AccountId = r.GetStringOrNull(4), AlbumId = r.GetStringOrNull(5),
                };
            }, ("@t", trackId)).FirstOrDefault(), token).ConfigureAwait(false);
    }

    // A track sold by itself is its own release there.
    private static SongAlbum? OfBandcamp(Song song) => song is { Source: SourceIds.Bandcamp, AlbumId.Length: > 0, AccountId.Length: > 0 } && song.AlbumId != song.Id
        ? new(SourceIds.Bandcamp, song.AlbumId, song.Album ?? song.Title, song.Artist, song.AccountId, song.ThumbnailUrl) : null;

    // An album that is not whole is the single of the song: better than nothing.
    private async Task<(SongAlbum? Album, bool Whole)> ByNamesAsync(Song song, OutboundIntent intent, CancellationToken token)
    {
        SongAlbum? single = null;
        var most = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (song.Source == songs.Id && song.AlbumId is { Length: > 0 } known && song.Album is { Length: > 0 } title &&
            await WholeAsync(new(songs.Id, known, title, song.Artist, song.AccountId, song.ThumbnailUrl)).ConfigureAwait(false) is { } own)
            return (own, true);
        if (!songs.IsEnabled || string.IsNullOrWhiteSpace(song.Artist))
            return (single, false);

        var found = await songs.FindTracksAsync(song.Artist + " " + song.Title, intent, token).ConfigureAwait(false);
        foreach (var copy in found.Where(copy => copy is { AlbumId.Length: > 0, Album.Length: > 0 } &&
                RecordingMatcher.TitleSimilarity(song.Title, copy.Title) >= RecordingClusterer.TitleThreshold &&
                RecordingMatcher.ArtistSimilarity([song.Artist], copy.Artists) >= RecordingClusterer.ArtistThreshold)
            .OrderByDescending(copy => IsNamed(song, copy.Album!))
            // «Song (Live)» is on another album than «Song».
            .ThenByDescending(copy => NameNormalizer.Normalize(copy.Title) == NameNormalizer.Normalize(song.Title)))
        {
            if (await WholeAsync(new(copy.Source, copy.AlbumId!, copy.Album!, copy.Artists.FirstOrDefault(), copy.ArtistId, copy.ThumbnailUrl)).ConfigureAwait(false) is { } album)
                return (album, true);
        }

        return (single, false);

        async Task<SongAlbum?> WholeAsync(SongAlbum album)
        {
            if (!seen.Add(album.Id))
                return null;
            if (!IsNamedAs(song.Title, album.Title))
                return album;
            if (seen.Count > MostCounted)
                return null;
            var count = await CountAsync(album, token).ConfigureAwait(false);
            if (single is null || count > most)
                (single, most) = (album, count);
            return count >= TracksOfAlbum ? album : null;
        }
    }

    private async Task<int> CountAsync(SongAlbum album, CancellationToken token)
    {
        try
        {
            return await countTracks(album, token).ConfigureAwait(false);
        }
        catch (Exception exception) when (DiscographyDownloads.IsSourceFailure(exception))
        {
            logger.LogInformation("The tracks of an album could not be counted ({Error}).", exception.GetType().Name);
            return 0;
        }
    }

    // The album tag of a song tells its album, unless the song is an album by itself.
    private static bool IsNamed(Song song, string album) => song.Album is { Length: > 0 } known && !IsNamedAs(song.Title, known) && IsNamedAs(known, album);

    private static bool IsNamedAs(string title, string album) => RecordingMatcher.TitleSimilarity(title, album) >= RecordingClusterer.TitleThreshold;
}
