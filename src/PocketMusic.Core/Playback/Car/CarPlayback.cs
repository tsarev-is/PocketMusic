using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Endless;
using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Index;

namespace PocketMusic.Core.Playback.Car;

/// <summary>
/// What a touch or a voice query in the car has to play. Without <see cref="Queue"/> and <see cref="Resume"/> nothing changes and the
/// car shows why.
/// </summary>
public sealed record CarRequest
{
    /// <summary>
    /// The queue to start.
    /// </summary>
    public QueueContext? Queue { get; init; }

    /// <summary>
    /// Goes on with the queue that is already there.
    /// </summary>
    public bool Resume { get; init; }

    /// <summary>
    /// Why a radio has no tracks.
    /// </summary>
    public RecommendationOutcome? NoRadio { get; init; }

    /// <summary>
    /// The text of the error.
    /// </summary>
    public string? Error { get; init; }
}

/// <summary>
/// Turns the items of the tree and voice queries into queues. Searches only the collection and never asks the network.
/// </summary>
/// <param name="catalogue">
/// The library as the car may see it.
/// </param>
/// <param name="files">
/// Tells whether the files can be read now.
/// </param>
/// <param name="resume">
/// «Продолжить».
/// </param>
/// <param name="radio">
/// «Моё радио».
/// </param>
/// <param name="exposures">
/// The places of the tracks of a generated list in the journal of recommendations.
/// </param>
public sealed class CarPlayback(CarCatalogue catalogue, IPlaybackCatalogue files, ContinueService resume, EndlessQueue radio, ExposureLog exposures)
{
    private static CarRequest Unavailable => new() { Error = CarTexts.Unavailable };

    /// <summary>
    /// What an item of the tree plays.
    /// </summary>
    /// <param name="mediaId">
    /// The media ID.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The queue or the error.
    /// </returns>
    public async Task<CarRequest> ResolveAsync(string mediaId, CancellationToken cancellationToken = default)
    {
        if (CarMediaId.Parse(mediaId) is not { } id || !files.CanReadFiles)
        {
            return Unavailable;
        }

        await catalogue.ReadyAsync(cancellationToken).ConfigureAwait(false);
        if (id.Action == CarAction.Radio)
        {
            return await RadioAsync(cancellationToken).ConfigureAwait(false);
        }

        var queue = id.Action == CarAction.Resume ? await resume.ContextAsync(id.Target, catalogue.ShownAsync, cancellationToken).ConfigureAwait(false)
            : await ListAsync(id.Folder, id, cancellationToken).ConfigureAwait(false);
        return queue is not null && CanPlay(queue, cancellationToken) ? new CarRequest { Queue = queue } : Unavailable;
    }

    /// <summary>
    /// What an item of the tree or a query adds to the queue: a track alone, anything else whole.
    /// </summary>
    /// <param name="mediaId">
    /// The media ID, or an empty string for a query.
    /// </param>
    /// <param name="query">
    /// The query.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The tracks; none when there is nothing to add.
    /// </returns>
    public async Task<IReadOnlyList<long>> TracksToAddAsync(string? mediaId, string? query, CancellationToken cancellationToken = default)
    {
        var request = !string.IsNullOrEmpty(mediaId) ? await ResolveAsync(mediaId, cancellationToken).ConfigureAwait(false)
            : string.IsNullOrWhiteSpace(query) ? Unavailable : await ResolveQueryAsync(query, () => Task.FromResult(false), cancellationToken).ConfigureAwait(false);
        if (request.Queue is not { } queue)
        {
            return [];
        }

        if (CarMediaId.Parse(mediaId)?.Action == CarAction.Track)
        {
            return [queue.TrackIds[queue.StartIndex]];
        }

        if (!RecommendationSurfaces.IsAutomatic(queue.Source.Type))
        {
            return queue.TrackIds;
        }

        // What the app chose comes without the tracks the owner disliked; one of them alone was pressed.
        var disliked = files.DislikedTracks();
        return [.. queue.TrackIds.Where(id => !disliked.Contains(id))];
    }

    /// <summary>
    /// What a voice query plays: the best result of the search, an artist shuffled, an album or a playlist in order.
    /// </summary>
    /// <param name="query">
    /// The query; empty for «Включи музыку».
    /// </param>
    /// <param name="hasQueue">
    /// Tells whether there is a queue to go on with; asked only for an empty query.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the search.
    /// </param>
    /// <returns>
    /// The queue, going on with the last one, or the error.
    /// </returns>
    public async Task<CarRequest> ResolveQueryAsync(string? query, Func<Task<bool>> hasQueue, CancellationToken cancellationToken = default)
    {
        if (!files.CanReadFiles)
        {
            return Unavailable;
        }

        await catalogue.ReadyAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(query))
        {
            return await hasQueue().ConfigureAwait(false) ? new CarRequest { Resume = true } : await RadioAsync(cancellationToken).ConfigureAwait(false);
        }

        var found = await catalogue.QueryAsync(query, SearchChip.All, cancellationToken).ConfigureAwait(false);
        foreach (var (kind, id) in Candidates(found))
        {
            var folder = kind switch
            {
                SearchKind.Artist => new CarFolder(CarPlace.Artist, id),
                SearchKind.Album => new CarFolder(CarPlace.Album, id),
                SearchKind.Playlist => new CarFolder(CarPlace.Playlist, id),
                _ => new CarFolder(CarPlace.Search, Query: query),
            };
            var action = kind switch { SearchKind.Artist => CarAction.Shuffle, SearchKind.Track => CarAction.Track, _ => CarAction.Play };
            if (await ListAsync(folder, new CarMediaId(action, folder) { TrackId = id }, cancellationToken).ConfigureAwait(false) is not { } queue)
            {
                continue;
            }

            // A track asked for by its name plays alone; «Автопродолжение» goes on after it when it is switched on.
            if (kind == SearchKind.Track)
            {
                queue = queue with { TrackIds = [id], StartIndex = 0 };
            }

            if (CanPlay(queue, cancellationToken))
            {
                return new CarRequest { Queue = queue };
            }
        }

        return new CarRequest { Error = CarTexts.NotFound(query) };
    }

    // The best result, then the others of its kind, then the other kinds in the order the search ranks equal ones: the best result may
    // have no file or be excluded. A folder is not something to ask for by voice.
    private static IEnumerable<(SearchKind Kind, long Id)> Candidates(SearchResults found)
    {
        if (found.Best is not { } best)
        {
            return [];
        }

        var all = found.Artists.Select(a => (Kind: SearchKind.Artist, a.Id)).Concat(found.Albums.Select(a => (Kind: SearchKind.Album, a.Id)))
            .Concat(found.Tracks.Select(t => (Kind: SearchKind.Track, t.Id))).Concat(found.Playlists.Select(p => (Kind: SearchKind.Playlist, p.Id)));
        (SearchKind Kind, long Id)[] first = best.Item switch
        {
            SearchArtist artist => [(SearchKind.Artist, artist.Id)],
            SearchAlbum album => [(SearchKind.Album, album.Id)],
            SearchTrack track => [(SearchKind.Track, track.Id)],
            SearchPlaylist playlist => [(SearchKind.Playlist, playlist.Id)],
            _ => [],
        };
        return first.Concat(all.OrderBy(c => c.Kind == best.Kind ? 0 : 1)).Distinct();
    }

    private async Task<CarRequest> RadioAsync(CancellationToken cancellationToken)
    {
        var (outcome, queue) = await radio.ComposeAsync(RadioSeed.MyRadio, CarTexts.MyRadio, cancellationToken).ConfigureAwait(false);
        return queue is null ? new CarRequest { NoRadio = outcome } : CanPlay(queue, cancellationToken) ? new CarRequest { Queue = queue } : Unavailable;
    }

    // The library may know a file that is gone from the folder. Starting such a queue would stop the music and lose the queue before it, so
    // the files are looked for first, as far as the player itself would go: from the first track on, or anywhere in a shuffled list. A list
    // the app made does not begin with a track the owner disliked, unless that row was touched.
    private bool CanPlay(QueueContext queue, CancellationToken cancellationToken)
    {
        IReadOnlySet<long> disliked = (queue.AsWhole || queue.Shuffle) && RecommendationSurfaces.IsAutomatic(queue.Source.Type) ? files.DislikedTracks() : new HashSet<long>();
        foreach (var chunk in queue.TrackIds.Skip(queue.Shuffle ? 0 : queue.StartIndex).Chunk(100))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tracks = files.GetTracks(chunk);
            var playable = new PlayableFiles(files, chunk);
            if (chunk.Any(id => !disliked.Contains(id) && tracks.GetValueOrDefault(id) is { } track && (track.NetworkId is not null ? catalogue.CanStream : track.Path is { } path && playable.Has(id, path))))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<QueueContext?> ListAsync(CarFolder folder, CarMediaId id, CancellationToken cancellationToken)
    {
        if (await catalogue.TracksAsync(folder, cancellationToken).ConfigureAwait(false) is not { TrackIds.Count: > 0 } list)
        {
            return null;
        }

        var start = id.Action == CarAction.Track ? list.IndexOf(id.TrackId, id.EntryId) : 0;
        if (start < 0)
        {
            return null;
        }

        // The surface of a generated list is the one its page on the phone records.
        var shuffle = id.Action == CarAction.Shuffle;
        var queue = new QueueContext(list.Source, list.TrackIds, start, shuffle, OriginSurface: list.IsEdition ? PlaybackSurfaces.Playlist : null,
            Order: shuffle ? QueueOrder.Owner : QueueOrder.AsListed) { AsWhole = id.Action != CarAction.Track };
        return list.PlaylistId is { } playlist &&
            await exposures.EditionAsync(playlist, list.TrackIds, cancellationToken).ConfigureAwait(false) is { } places
            ? queue with { ListId = places.ListId, ListRows = places.Rows } : queue;
    }
}
