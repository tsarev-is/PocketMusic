using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.SmartPlaylists;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Index;

namespace PocketMusic.Core.Playback.Car;

/// <summary>
/// An artist, an album, a playlist or an edition in a list of the tree.
/// </summary>
/// <param name="Id">
/// Its ID.
/// </param>
/// <param name="Title">
/// Its name.
/// </param>
/// <param name="Detail">
/// The artist of an album.
/// </param>
/// <param name="Tracks">
/// How many of its tracks can play.
/// </param>
/// <param name="Letter">
/// The letter it stands under in an alphabetical list.
/// </param>
internal sealed record CarRow(long Id, string Title, string? Detail, int Tracks, string Letter);

/// <summary>
/// A list of tracks that plays as a whole.
/// </summary>
/// <param name="Source">
/// What the queue is named after.
/// </param>
/// <param name="TrackIds">
/// Its tracks that can play, in their order.
/// </param>
/// <param name="IsEdition">
/// Whether the app made the list.
/// </param>
internal sealed record CarTrackList(QueueSource Source, IReadOnlyList<long> TrackIds, bool IsEdition = false)
{
    /// <summary>
    /// The entries of a playlist, beside <see cref="TrackIds"/>; <see langword="null"/> for a list that has every track once.
    /// </summary>
    internal IReadOnlyList<long>? Entries { get; init; }

    /// <summary>
    /// Finds a touched row. An entry that is gone falls back to the first place of its track.
    /// </summary>
    /// <returns>
    /// The index, or -1 when the list does not have the track.
    /// </returns>
    internal int IndexOf(long track, long? entry)
    {
        var first = -1;
        for (var i = 0; i < TrackIds.Count; i++)
        {
            if (TrackIds[i] != track)
            {
                continue;
            }

            if (entry is null || Entries?[i] == entry)
            {
                return i;
            }

            first = first < 0 ? i : first;
        }

        return first;
    }
}

/// <summary>
/// The library cannot be read now: it waits for access to the folder, could not be upgraded, or takes too long to open.
/// </summary>
public sealed class CarUnavailableException() : Exception("The library is not available to the car.");

/// <summary>
/// What Android Auto may see of the library: only tracks with a file that are neither hidden nor excluded with «Никогда». Nothing here
/// uses the network.
/// </summary>
public sealed class CarCatalogue
{
    /// <summary>
    /// How many albums «Недавно добавлено» shows, as on the home screen.
    /// </summary>
    internal const int RecentLimit = 20;

    /// <summary>
    /// How long a request of the car waits for the library to open after the process was started.
    /// </summary>
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    // A track (t) that the tree shows. «Никогда» covers the recording, each of its artists and its styles, as in the recommendations.
    private const string Shown = """
        EXISTS (SELECT 1 FROM track_file tf JOIN file f ON f.id = tf.file_id WHERE tf.track_id = t.id AND f.publish_state = 'published')
        AND NOT EXISTS (SELECT 1 FROM feedback n WHERE n.target_type = 'recording' AND n.target_id = t.recording_id AND n.kind = 'never')
        AND NOT EXISTS (SELECT 1 FROM recording_artist na JOIN feedback n ON n.target_type = 'artist' AND n.target_id IN (na.artist_id, na.credit_id) AND n.kind = 'never'
            WHERE na.recording_id = t.recording_id)
        AND (NOT EXISTS (SELECT 1 FROM feedback n WHERE n.target_type = 'style' AND n.kind = 'never')
            OR NOT EXISTS (SELECT 1 FROM track nt JOIN track_genre g ON g.track_id = nt.id WHERE nt.recording_id = t.recording_id
                AND pm_norm(g.genre) IN (SELECT s.key FROM feedback n JOIN style s ON s.id = n.target_id WHERE n.target_type = 'style' AND n.kind = 'never')))
        """;

    private const string WithShown = $"WITH shown AS MATERIALIZED (SELECT t.id, t.recording_id, t.release_id, t.added_at FROM v_track_visible t WHERE {Shown}) ";

    private readonly LibraryDbWriter _writer;
    private readonly LibraryCatalogue _lists;
    private readonly EditionStore _editions;
    private readonly SearchService _search;
    private readonly TimeProvider _clock;
    private readonly Func<bool>? _closed;
    private readonly INetworkTrackAccess? _network;

    // The lists of objects, as of a revision of the library: every write but a checkpoint of the playback makes a new one.
    private readonly ConcurrentDictionary<string, (long Revision, Task<IReadOnlyList<CarRow>> Rows)> _rows = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates the catalogue.
    /// </summary>
    /// <param name="writer">
    /// The library; the tree waits until its schema is current.
    /// </param>
    /// <param name="lists">
    /// The lists of the library screens, for the same order of tracks.
    /// </param>
    /// <param name="editions">
    /// The generated lists.
    /// </param>
    /// <param name="index">
    /// The state of the search index.
    /// </param>
    /// <param name="logger">
    /// The log of the search.
    /// </param>
    /// <param name="clock">
    /// Measures how long the car waits for the library.
    /// </param>
    /// <param name="closed">
    /// Tells that the library will not open by itself (no access after an upgrade, a failed migration), so waiting is of no use.
    /// </param>
    /// <param name="network">
    /// Tells whether tracks outside the collection may play now; without it the lists leave them out.
    /// </param>
    public CarCatalogue(LibraryDbWriter writer, LibraryCatalogue lists, EditionStore editions, ISearchIndexStatus index, ILogger<SearchService> logger,
        TimeProvider clock, Func<bool>? closed = null, INetworkTrackAccess? network = null)
    {
        _network = network;
        _clock = clock;
        _closed = closed;
        _writer = writer;
        _lists = lists;
        _editions = editions;

        // Its own numbering of requests: a query in the car never makes the results on the phone stale.
        _search = new SearchService(writer.Database, index, logger, clock, lists.SmartLists);
    }

    /// <summary>
    /// Waits until the schema of the library is current, but never longer than <see cref="Patience"/>.
    /// </summary>
    /// <exception cref="CarUnavailableException">
    /// The library does not open.
    /// </exception>
    internal async Task ReadyAsync(CancellationToken cancellationToken)
    {
        var ready = _writer.Ready;
        if (ready.IsCompletedSuccessfully)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return;
        }

        if (ready.IsCompleted || _closed?.Invoke() == true)
        {
            throw new CarUnavailableException();
        }

        try
        {
            await ready.WaitAsync(Patience, _clock, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            throw new CarUnavailableException();
        }
    }

    // Without a network the lists hold the collection only, so nothing in the car fails.
    internal bool CanStream => _network?.Refusal == NetworkTrackRefusal.None;

    internal Task<bool> HasTracksAsync(CancellationToken cancellationToken) =>
        ReadAsync(c => c.Scalar<long>($"SELECT EXISTS (SELECT 1 FROM v_track_visible t WHERE {Shown})") != 0, cancellationToken);

    internal Task<IReadOnlyList<CarRow>> ArtistsAsync(CancellationToken cancellationToken) => RowsAsync(
        """
        SELECT a.id, a.name, NULL, count(DISTINCT s.id), substr(a.sort_name, 2, 1) FROM shown s
        JOIN recording_artist ra ON ra.recording_id = s.recording_id JOIN artist a ON a.id = ra.artist_id GROUP BY a.id ORDER BY a.sort_name, a.id
        """, cancellationToken);

    internal Task<IReadOnlyList<CarRow>> AlbumsAsync(CancellationToken cancellationToken) => RowsAsync(
        """
        SELECT r.id, r.title, a.name, count(*), r.alpha_bucket FROM shown s JOIN release r ON r.id = s.release_id JOIN artist a ON a.id = r.album_artist_id
        GROUP BY r.id ORDER BY r.sort_key, r.id
        """, cancellationToken);

    internal Task<IReadOnlyList<CarRow>> RecentAlbumsAsync(CancellationToken cancellationToken) => RowsAsync(
        $"""
        SELECT r.id, r.title, a.name, count(*), r.alpha_bucket FROM shown s JOIN release r ON r.id = s.release_id JOIN artist a ON a.id = r.album_artist_id
        GROUP BY r.id ORDER BY max(s.added_at) DESC, r.id DESC LIMIT {RecentLimit}
        """, cancellationToken);

    internal Task<IReadOnlyList<CarRow>> PlaylistsAsync(CancellationToken cancellationToken) =>
        ReadAsync<IReadOnlyList<CarRow>>(c =>
        {
            var rows = c.Query(WithShown + """
                SELECT p.id,p.name,p.kind,count(s.id) FROM playlist p
                LEFT JOIN playlist_item i ON i.playlist_id=p.id LEFT JOIN shown s ON s.id=i.track_id
                WHERE p.kind IN ('manual','imported','smart') GROUP BY p.id ORDER BY p.modified_at DESC,p.sort_key,p.id
                """, r => new CarRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt32(3), "#"));
            for (int i = 0; i < rows.Count; i++)
                if (rows[i].Detail == "smart")
                    rows[i] = rows[i] with { Tracks = SmartPlaylistService.Count(c, rows[i].Id, _clock, _lists.SmartLists) };
            rows.RemoveAll(row => row.Tracks == 0);
            return rows;
        }, cancellationToken);

    /// <summary>
    /// The current editions of the generated lists that have something to play.
    /// </summary>
    internal async Task<IReadOnlyList<(EditionState State, long Issue, string Title)>> EditionsAsync(CancellationToken cancellationToken)
    {
        var result = new List<(EditionState, long, string)>();
        foreach (var state in await _editions.StatesAsync(cancellationToken).ConfigureAwait(false))
        {
            if (state.IssueId is { } issue && await TracksAsync(new CarFolder(CarPlace.Mix, issue), cancellationToken).ConfigureAwait(false) is { TrackIds.Count: > 0 })
            {
                result.Add((state, issue, state.Title));
            }
        }

        return result;
    }

    /// <summary>
    /// The tracks of a list in the order the library shows them.
    /// </summary>
    /// <returns>
    /// The list, or <see langword="null"/> when the object is gone or is no list of tracks.
    /// </returns>
    internal async Task<CarTrackList?> TracksAsync(CarFolder folder, CancellationToken cancellationToken)
    {
        if (folder.Place == CarPlace.Mix)
        {
            if (await _editions.OpenAsync(folder.Id, cancellationToken).ConfigureAwait(false) is not { } edition)
            {
                return null;
            }

            var rows = edition.Rows.Where(r => r is { Playable: true, TrackId: not null }).Select(r => r.TrackId!.Value).ToArray();
            return new CarTrackList(EditionCatalog.Source(edition) with { Id = edition.PlaylistId?.ToString(CultureInfo.InvariantCulture) },
                await ShownAsync(rows, cancellationToken).ConfigureAwait(false), IsEdition: true);
        }

        if (folder.Place == CarPlace.Search)
        {
            var query = folder.Query ?? string.Empty;
            var found = await QueryAsync(query, SearchChip.Tracks, cancellationToken).ConfigureAwait(false);
            return new CarTrackList(new QueueSource(PlaybackSurfaces.Search, query.Trim(), CarTexts.SearchSource(query)),
                await ShownAsync(found.Tracks.Select(t => t.Id).ToArray(), cancellationToken).ConfigureAwait(false));
        }

        var (surface, spec) = folder.Place switch
        {
            CarPlace.Album => (PlaybackSurfaces.Album, new ListSpec(Section.Tracks, new(ListSort.Position), Album: folder.Id)),
            CarPlace.Artist => (PlaybackSurfaces.Artist, new ListSpec(Section.Tracks, new(ListSort.Position), Artist: folder.Id)),
            CarPlace.Playlist => (PlaybackSurfaces.Playlist, new ListSpec(Section.Tracks, new(ListSort.Position), Playlist: folder.Id)),
            CarPlace.Liked => (PlaybackSurfaces.Favorites, new ListSpec(Section.Tracks, new(ListSort.Liked, true), Favorites: true)),
            _ => (string.Empty, null),
        };
        if (spec is null || await TitleAsync(folder, cancellationToken).ConfigureAwait(false) is not { } title)
        {
            return null;
        }

        if (folder.Place == CarPlace.Playlist)
        {
            var entries = await _lists.List(spec).EntriesAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            var shown = (await ShownAsync(entries.Select(e => e.Track).ToArray(), cancellationToken).ConfigureAwait(false)).ToHashSet();
            entries.RemoveAll(e => !shown.Contains(e.Track));
            return new CarTrackList(new QueueSource(surface, folder.Id.ToString(CultureInfo.InvariantCulture), title), entries.Select(e => e.Track).ToArray())
            {
                Entries = entries.Select(e => e.Entry).ToArray(),
            };
        }

        var ids = await _lists.List(spec).IdsAsync(playable: true).WaitAsync(cancellationToken).ConfigureAwait(false);
        return new CarTrackList(new QueueSource(surface, folder.Place == CarPlace.Liked ? null : folder.Id.ToString(CultureInfo.InvariantCulture), title),
            await ShownAsync(ids, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// The name of a list, or <see langword="null"/> when its object is gone.
    /// </summary>
    internal async Task<string?> TitleAsync(CarFolder folder, CancellationToken cancellationToken)
    {
        var table = folder.Place switch
        {
            CarPlace.Album => "SELECT title FROM release WHERE id = @id",
            CarPlace.Artist => "SELECT name FROM artist WHERE id = @id",
            CarPlace.Playlist => "SELECT name FROM playlist WHERE id = @id AND kind IN ('manual', 'imported', 'smart')",
            _ => null,
        };
        return table is not null ? await ReadAsync(c => c.Scalar<string>(table, ("@id", folder.Id)), cancellationToken).ConfigureAwait(false) : folder.Place switch
        {
            CarPlace.Root or CarPlace.Home => CarTexts.Home,
            CarPlace.Continue => CarTexts.Continue,
            CarPlace.Playlists => CarTexts.Playlists,
            CarPlace.Library => CarTexts.Library,
            CarPlace.Liked => CarTexts.Liked,
            CarPlace.Recent => CarTexts.Recent,
            CarPlace.Artists => CarTexts.Artists,
            CarPlace.Albums => CarTexts.Albums,
            CarPlace.Mix => (await _editions.OpenAsync(folder.Id, cancellationToken).ConfigureAwait(false))?.Title,
            _ => folder.Query,
        };
    }

    /// <summary>
    /// The titles and artists of some tracks, in the order of the IDs.
    /// </summary>
    internal Task<IReadOnlyList<(long Id, string Title, string? Artist)>> DescribeAsync(IReadOnlyList<long> tracks, CancellationToken cancellationToken) =>
        ReadAsync<IReadOnlyList<(long, string, string?)>>(c =>
        {
            var known = Chunks(c, tracks, """
                SELECT t.id, coalesce(t.title_override, rec.title), (SELECT group_concat(name, ', ') FROM (SELECT a.name FROM recording_credit ra JOIN artist a ON a.id = ra.artist_id
                    WHERE ra.recording_id = t.recording_id ORDER BY ra.position))
                FROM track t JOIN recording rec ON rec.id = t.recording_id WHERE t.id IN
                """, r => (Id: r.GetInt64(0), Title: r.GetString(1), Artist: r.GetStringOrNull(2))).ToDictionary(t => t.Id);
            foreach (var track in NetworkTrackTable.Read(c, tracks))
            {
                known[track.TrackId] = (track.TrackId, track.Title, CarTexts.FromNetwork);
            }

            return tracks.Where(known.ContainsKey).Select(id => known[id]).ToArray();
        }, cancellationToken);

    /// <summary>
    /// Searches the collection.
    /// </summary>
    internal async Task<SearchResults> QueryAsync(string query, SearchChip chip, CancellationToken cancellationToken)
    {
        await ReadyAsync(cancellationToken).ConfigureAwait(false);
        return await _search.QueryAsync(query, chip, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Finds where the picture of an object is.
    /// </summary>
    /// <param name="artwork">
    /// The object.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The cover and the placeholder, or <see langword="null"/> when the library has no such object.
    /// </returns>
    public async Task<CarCover?> CoverAsync(CarArtwork artwork, CancellationToken cancellationToken = default)
    {
        await ReadyAsync(cancellationToken).ConfigureAwait(false);
        if (artwork.Kind == CarArtworkKind.Mix)
        {
            return await _editions.OpenAsync(artwork.Id, cancellationToken).ConfigureAwait(false) is { } edition
                ? new CarCover(edition.Rows.FirstOrDefault(r => r.Cover is not null)?.Cover, null, PlaceholderArt.Playlist) : null;
        }

        if (artwork.Kind == CarArtworkKind.Track && NetworkTrackIds.IsNetwork(artwork.Id))
        {
            return new CarCover(null, null, ArtworkPlaceholders.ForTrack(artwork.Id, null));
        }

        var id = ("@id", (object?)artwork.Id);
        var cover = await ReadAsync(c => artwork.Kind switch
        {
            CarArtworkKind.Album => c.Query("SELECT w.sha256 FROM release r LEFT JOIN artwork w ON w.id = r.artwork_id WHERE r.id = @id",
                r => new CarCover(r.GetStringOrNull(0), null, ArtworkPlaceholders.ForRelease(artwork.Id)), id),
            CarArtworkKind.Artist => c.Query("SELECT name, mbid FROM artist WHERE id = @id",
                r => new CarCover(null, null, ArtworkPlaceholders.ForArtist(r.GetString(0), r.GetStringOrNull(1))), id),
            CarArtworkKind.Playlist => c.Query("SELECT cover_path FROM playlist WHERE id = @id", r => new CarCover(null, r.GetStringOrNull(0), PlaceholderArt.Playlist), id),
            _ => c.Query(
                """
                SELECT w.sha256, t.release_id FROM track t LEFT JOIN release r ON r.id = t.release_id LEFT JOIN v_track_playable_file p ON p.track_id = t.id
                LEFT JOIN file f ON f.id = p.file_id LEFT JOIN artwork w ON w.id = coalesce(r.artwork_id, f.folder_artwork_id, f.artwork_id) WHERE t.id = @id
                """, r => new CarCover(r.GetStringOrNull(0), null, ArtworkPlaceholders.ForTrack(artwork.Id, r.GetInt64OrNull(1))), id),
        }, cancellationToken).ConfigureAwait(false);
        if (cover.FirstOrDefault() is not { } found || artwork.Kind != CarArtworkKind.Playlist)
        {
            return cover.FirstOrDefault();
        }

        var covers = await _lists.CoversAsync(artwork.Id, Section.Playlists).WaitAsync(cancellationToken).ConfigureAwait(false);
        return found with { Hash = covers.FirstOrDefault() };
    }

    /// <summary>
    /// Leaves the tracks that the car may see, in their order.
    /// </summary>
    internal Task<IReadOnlyList<long>> ShownAsync(IReadOnlyList<long> tracks, CancellationToken cancellationToken) => ReadAsync<IReadOnlyList<long>>(c =>
    {
        var shown = Chunks(c, tracks, $"SELECT t.id FROM v_track_visible t WHERE {Shown} AND t.id IN ", r => r.GetInt64(0)).ToHashSet();
        if (CanStream && tracks.Any(NetworkTrackIds.IsNetwork))
        {
            shown.UnionWith(Chunks(c, tracks.Where(NetworkTrackIds.IsNetwork).ToArray(),
                $"SELECT -n.num FROM network_track n {NetworkTrackTable.ArtistJoin} WHERE n.owned_track_id IS NULL AND NOT {NetworkTrackTable.Never} AND -n.num IN ", r => r.GetInt64(0)));
        }

        return tracks.Where(shown.Contains).ToArray();
    }, cancellationToken);

    private async Task<IReadOnlyList<CarRow>> RowsAsync(string sql, CancellationToken cancellationToken)
    {
        await ReadyAsync(cancellationToken).ConfigureAwait(false);
        var revision = _writer.ListeningRevision;
        if (!_rows.TryGetValue(sql, out var known) || known.Revision != revision || known.Rows.IsFaulted || known.Rows.IsCanceled)
        {
            // Read for whoever asks next too, so the one who asked first cannot cancel it.
            known = (revision, _writer.Database.ReadAsync<IReadOnlyList<CarRow>>(c => c.Query(WithShown + sql,
                r => new CarRow(r.GetInt64(0), r.GetString(1), r.GetStringOrNull(2), r.GetInt32(3), Letter(r.GetStringOrNull(4)))), CancellationToken.None));
            _rows[sql] = known;
        }

        return await known.Rows.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<T> ReadAsync<T>(Func<SqliteConnection, T> read, CancellationToken cancellationToken)
    {
        await ReadyAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(read, cancellationToken).ConfigureAwait(false);
    }

    private static string Letter(string? bucket) => bucket is { Length: 1 } letter && char.IsLetter(letter[0]) ? letter.ToUpperInvariant() : "#";

    private static List<T> Chunks<T>(SqliteConnection connection, IReadOnlyList<long> ids, string sql, Func<SqliteDataReader, T> row)
    {
        var result = new List<T>(ids.Count);
        foreach (var chunk in ids.Distinct().Chunk(500))
        {
            var (list, parameters) = Sql.InList(chunk);
            result.AddRange(connection.Query(sql + list, row, parameters));
        }

        return result;
    }
}
