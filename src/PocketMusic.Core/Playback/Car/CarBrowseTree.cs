using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Index;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Playback.Car;

/// <summary>
/// The tree that Android Auto browses: «Главная», «Плейлисты» and «Библиотека». Sections without content are left out.
/// </summary>
/// <remarks>
/// Android Auto asks for a whole list at once (the old browser protocol without pages), so a list that does not fit into one page is
/// answered with folders, one for each hundred: «А…Г», «Г…К». A controller that asks for pages gets the list itself page by page.
/// </remarks>
/// <param name="catalogue">
/// The library as the car may see it.
/// </param>
/// <param name="resume">
/// «Продолжить», without what the car may not see.
/// </param>
/// <param name="clock">
/// The clock of the phone, for «Новый выпуск».
/// </param>
public sealed class CarBrowseTree(CarCatalogue catalogue, ContinueService resume, TimeProvider clock)
{
    /// <summary>
    /// The greatest number of items in one answer.
    /// </summary>
    public const int PageSize = 100;

    // A list before it is cut into pages: the rows above it («Играть», «Перемешать»), its length and the reading of a range.
    private sealed record Listing(IReadOnlyList<CarNode> Head, int Count, Func<int, int, Task<IReadOnlyList<CarNode>>> Read, Func<int, int, (string Title, string? Subtitle)> Part);

    /// <summary>
    /// The parent of the tabs.
    /// </summary>
    public static CarNode Root { get; } = Folder(CarPlace.Root, CarTexts.Home);

    /// <summary>
    /// Reads the items of a list.
    /// </summary>
    /// <param name="parentId">
    /// The media ID of the list.
    /// </param>
    /// <param name="page">
    /// The page, from 0.
    /// </param>
    /// <param name="pageSize">
    /// The size of a page; more than <see cref="PageSize"/> means that the controller does not turn pages.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The items, or <see langword="null"/> when there is no such list.
    /// </returns>
    public async Task<IReadOnlyList<CarNode>?> ChildrenAsync(string parentId, int page = 0, int pageSize = int.MaxValue, CancellationToken cancellationToken = default)
    {
        await catalogue.ReadyAsync(cancellationToken).ConfigureAwait(false);
        if (CarMediaId.Parse(parentId) is not { Action: CarAction.Open } id || await ListAsync(id.Folder, cancellationToken).ConfigureAwait(false) is not { } list)
        {
            return null;
        }

        return await PageAsync(list, id, Math.Max(0, page), pageSize).ConfigureAwait(false);
    }

    /// <summary>
    /// Finds one item.
    /// </summary>
    /// <param name="mediaId">
    /// The media ID.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The item, or <see langword="null"/> when there is none.
    /// </returns>
    public async Task<CarNode?> ItemAsync(string mediaId, CancellationToken cancellationToken = default)
    {
        await catalogue.ReadyAsync(cancellationToken).ConfigureAwait(false);
        if (CarMediaId.Parse(mediaId) is not { } id)
        {
            return null;
        }

        switch (id.Action)
        {
            case CarAction.Radio:
                return Radio;
            case CarAction.Resume:
                return (await ResumeAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(n => n.Id.Target == id.Target);
            case CarAction.Track:
                var list = await catalogue.TracksAsync(id.Folder, cancellationToken).ConfigureAwait(false);
                return list?.IndexOf(id.TrackId, id.EntryId) is >= 0 and var index
                    ? (await TracksAsync(list, index, 1, id.Folder, null, cancellationToken).ConfigureAwait(false)).FirstOrDefault() : null;
        }

        if (id.Folder.Place == CarPlace.Root)
        {
            return Root;
        }

        if (await catalogue.TitleAsync(id.Folder, cancellationToken).ConfigureAwait(false) is not { } title)
        {
            return null;
        }

        return id.Action switch
        {
            CarAction.Play => PlayRow(id.Folder),
            CarAction.Shuffle => ShuffleRow(id.Folder),
            _ when id.Part is { } part => await ListAsync(id.Folder, cancellationToken).ConfigureAwait(false) is { } parts && part.From < parts.Count
                ? PartOf(parts, id, part, parts.Count) : null,
            _ => await ListedAsync(id.Folder, cancellationToken).ConfigureAwait(false) ?? Folder(id.Folder.Place, title, id: id.Folder.Id),
        };
    }

    // The same item as in the list it stands in, with its picture and its second line.
    private async Task<CarNode?> ListedAsync(CarFolder folder, CancellationToken cancellationToken)
    {
        var siblings = folder.Place switch
        {
            CarPlace.Home or CarPlace.Playlists or CarPlace.Library => Tabs,
            CarPlace.Continue or CarPlace.Mix => await HomeAsync(cancellationToken).ConfigureAwait(false),
            CarPlace.Liked or CarPlace.Recent or CarPlace.Artists or CarPlace.Albums => await LibraryAsync(cancellationToken).ConfigureAwait(false),
            CarPlace.Artist or CarPlace.Album or CarPlace.Playlist => await ObjectsAsync(folder.Place, [folder.Id], null, cancellationToken).ConfigureAwait(false),
            _ => [],
        };
        return siblings.FirstOrDefault(n => n.Browsable && n.Id.Folder == folder);
    }

    // Artists, albums or playlists as their lists show them; those without anything to play are not there.
    private async Task<IReadOnlyList<CarNode>> ObjectsAsync(CarPlace place, IEnumerable<long> ids, string? group, CancellationToken cancellationToken)
    {
        var rows = await (place switch
        {
            CarPlace.Artist => catalogue.ArtistsAsync(cancellationToken),
            CarPlace.Album => catalogue.AlbumsAsync(cancellationToken),
            _ => catalogue.PlaylistsAsync(cancellationToken),
        }).ConfigureAwait(false);
        return ids.Select(id => rows.FirstOrDefault(r => r.Id == id)).OfType<CarRow>().Select(row => (place switch
        {
            CarPlace.Artist => Artist(row),
            CarPlace.Album => Album(row),
            _ => Playlist(row),
        }) with { Group = group }).ToArray();
    }

    /// <summary>
    /// Searches the collection: artists, albums, playlists and tracks under their headings, the kind of the best result first.
    /// </summary>
    /// <param name="query">
    /// The query.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the search.
    /// </param>
    /// <returns>
    /// At most <see cref="PageSize"/> items.
    /// </returns>
    public async Task<IReadOnlyList<CarNode>> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var found = await catalogue.QueryAsync(query, SearchChip.All, cancellationToken).ConfigureAwait(false);
        var folder = new CarFolder(CarPlace.Search, Query: query.Trim());
        var tracks = (await catalogue.TracksAsync(folder, cancellationToken).ConfigureAwait(false))!;
        var groups = new List<(SearchKind Kind, IReadOnlyList<CarNode> Items)>
        {
            (SearchKind.Artist, await ObjectsAsync(CarPlace.Artist, found.Artists.Select(a => a.Id), CarTexts.Artists, cancellationToken).ConfigureAwait(false)),
            (SearchKind.Album, await ObjectsAsync(CarPlace.Album, found.Albums.Select(a => a.Id), CarTexts.Albums, cancellationToken).ConfigureAwait(false)),
            (SearchKind.Playlist, await ObjectsAsync(CarPlace.Playlist, found.Playlists.Select(p => p.Id), CarTexts.Playlists, cancellationToken).ConfigureAwait(false)),
            (SearchKind.Track, await TracksAsync(tracks, 0, PageSize, folder, CarTexts.Tracks, cancellationToken).ConfigureAwait(false)),
        };
        return groups.OrderBy(g => g.Kind == found.Best?.Kind ? 0 : 1).SelectMany(g => g.Items).Take(PageSize).ToArray();
    }

    /// <summary>
    /// What the car says about an answer of <see cref="SearchAsync"/>.
    /// </summary>
    /// <param name="query">
    /// The query.
    /// </param>
    /// <param name="found">
    /// The answer.
    /// </param>
    /// <returns>
    /// The error, or <see langword="null"/> when something was found or nothing was asked.
    /// </returns>
    public static string? SearchError(string? query, IReadOnlyList<CarNode> found) =>
        found.Count == 0 && !string.IsNullOrWhiteSpace(query) ? CarTexts.NotFound(query) : null;

    /// <summary>
    /// Cuts one page out of the found items.
    /// </summary>
    /// <param name="items">
    /// The found items.
    /// </param>
    /// <param name="page">
    /// The page, from 0.
    /// </param>
    /// <param name="pageSize">
    /// The size of a page.
    /// </param>
    /// <returns>
    /// The items of the page.
    /// </returns>
    public static IReadOnlyList<CarNode> PageOf(IReadOnlyList<CarNode> items, int page, int pageSize)
    {
        var size = pageSize <= 0 ? PageSize : pageSize;
        var from = (long)Math.Max(0, page) * size;
        return from >= items.Count ? [] : items.Skip((int)from).Take(size).ToArray();
    }

    private static CarNode Radio { get; } = new(CarMediaId.MyRadio, CarTexts.MyRadio) { Icon = CarIcon.Radio };

    // Covers stand in a grid; the tabs themselves and the sections of the library are short lists of names.
    private static IReadOnlyList<CarNode> Tabs { get; } =
    [
        Folder(CarPlace.Home, CarTexts.Home) with { Icon = CarIcon.Home, OpensGrid = true, PlaysGrid = true },
        Folder(CarPlace.Playlists, CarTexts.Playlists) with { Icon = CarIcon.Playlists },
        Folder(CarPlace.Library, CarTexts.Library) with { Icon = CarIcon.Library },
    ];

    private async Task<Listing?> ListAsync(CarFolder folder, CancellationToken cancellationToken)
    {
        switch (folder.Place)
        {
            case CarPlace.Root:
                return Short(Tabs);
            case CarPlace.Home:
                return Short(await HomeAsync(cancellationToken).ConfigureAwait(false));
            case CarPlace.Continue:
                return Short(await ResumeAsync(cancellationToken).ConfigureAwait(false));
            case CarPlace.Library:
                return Short(await LibraryAsync(cancellationToken).ConfigureAwait(false));
            case CarPlace.Playlists:
                return Rows(await catalogue.PlaylistsAsync(cancellationToken).ConfigureAwait(false), Playlist, alphabetical: false);
            case CarPlace.Recent:
                return Rows(await catalogue.RecentAlbumsAsync(cancellationToken).ConfigureAwait(false), Album, alphabetical: false);
            case CarPlace.Artists:
                return Rows(await catalogue.ArtistsAsync(cancellationToken).ConfigureAwait(false), Artist, alphabetical: true);
            case CarPlace.Albums:
                return Rows(await catalogue.AlbumsAsync(cancellationToken).ConfigureAwait(false), Album, alphabetical: true);
            default:
                if (await catalogue.TracksAsync(folder, cancellationToken).ConfigureAwait(false) is not { } tracks)
                {
                    return null;
                }

                return new Listing(tracks.TrackIds.Count == 0 ? [] : [PlayRow(folder), ShuffleRow(folder)], tracks.TrackIds.Count,
                    (from, count) => TracksAsync(tracks, from, count, folder, null, cancellationToken),
                    (first, last) => (CarTexts.Tracks + " " + CarTexts.Range(first + 1, last + 1), null));
        }
    }

    private static Listing Short(IReadOnlyList<CarNode> items) => new([], items.Count, (from, count) => Task.FromResult<IReadOnlyList<CarNode>>(items.Skip(from).Take(count).ToArray()),
        (first, last) => (CarTexts.Range(first + 1, last + 1), null));

    private static Listing Rows(IReadOnlyList<CarRow> rows, Func<CarRow, CarNode> node, bool alphabetical) => new([], rows.Count,
        (from, count) => Task.FromResult<IReadOnlyList<CarNode>>(rows.Skip(from).Take(count).Select(node).ToArray()),
        (first, last) => alphabetical ? (CarTexts.Letters(rows[first].Letter, rows[last].Letter), CarTexts.Range(first + 1, last + 1)) : (CarTexts.Range(first + 1, last + 1), null));

    private static async Task<IReadOnlyList<CarNode>> PageAsync(Listing list, CarMediaId id, int page, int pageSize)
    {
        var whole = pageSize is <= 0 or > PageSize;
        var (head, start, end) = (list.Head, 0, list.Count);
        if (id.Part is { } part)
        {
            (head, start, end) = ([], Math.Min(part.From, list.Count), (int)Math.Min((long)part.From + part.Span, list.Count));
        }

        if (whole && head.Count + end - start > PageSize)
        {
            if (page > 0)
            {
                return [];
            }

            // Folders of folders when even the folders of a hundred do not fit.
            var span = PageSize;
            while (head.Count + (end - start + span - 1) / span > PageSize)
            {
                span *= 10;
            }

            return [.. head, .. Enumerable.Range(0, (end - start + span - 1) / span).Select(i => PartOf(list, id, new CarPart(start + i * span, span), end))];
        }

        var size = whole ? PageSize : pageSize;
        var offset = (long)page * size;
        if (offset >= head.Count + end - start)
        {
            return [];
        }

        var above = head.Skip((int)offset).Take(size).ToArray();
        var from = start + (int)Math.Max(0, offset - head.Count);
        var count = Math.Min(size - above.Length, end - from);
        return count > 0 ? [.. above, .. await list.Read(from, count).ConfigureAwait(false)] : above;
    }

    private static CarNode PartOf(Listing list, CarMediaId id, CarPart part, int end)
    {
        var (title, subtitle) = list.Part(part.From, (int)Math.Min((long)part.From + part.Span, end) - 1);
        return new CarNode(id with { Part = part }, title, subtitle) { OpensGrid = true };
    }

    private async Task<IReadOnlyList<CarNode>> HomeAsync(CancellationToken cancellationToken)
    {
        var nodes = new List<CarNode>();
        if ((await ResumeAsync(cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            nodes.Add(Folder(CarPlace.Continue, CarTexts.Continue) with { PlaysGrid = true, Icon = CarIcon.Play });
        }

        if (await catalogue.HasTracksAsync(cancellationToken).ConfigureAwait(false))
        {
            nodes.Add(Radio);
        }

        var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        foreach (var (state, issue, title) in await catalogue.EditionsAsync(cancellationToken).ConfigureAwait(false))
        {
            var detail = string.Join(" · ", new[] { state.Day == today ? CarTexts.NewEdition : null, state.Subtitle }.Where(s => !string.IsNullOrEmpty(s)));
            nodes.Add(Folder(CarPlace.Mix, title, detail.Length > 0 ? detail : null, issue) with { Artwork = new(CarArtworkKind.Mix, issue) });
        }

        return nodes;
    }

    private async Task<IReadOnlyList<CarNode>> LibraryAsync(CancellationToken cancellationToken)
    {
        var nodes = new List<CarNode>();
        if (await catalogue.TracksAsync(new CarFolder(CarPlace.Liked), cancellationToken).ConfigureAwait(false) is { TrackIds.Count: > 0 and var liked })
        {
            nodes.Add(Folder(CarPlace.Liked, CarTexts.Liked, RuPlural.Track.Count(liked)));
        }

        if ((await catalogue.RecentAlbumsAsync(cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            nodes.Add(Folder(CarPlace.Recent, CarTexts.Recent));
        }

        if ((await catalogue.ArtistsAsync(cancellationToken).ConfigureAwait(false)).Count is > 0 and var artists)
        {
            nodes.Add(Folder(CarPlace.Artists, CarTexts.Artists, RuPlural.Artist.Count(artists)));
        }

        if ((await catalogue.AlbumsAsync(cancellationToken).ConfigureAwait(false)).Count is > 0 and var albums)
        {
            nodes.Add(Folder(CarPlace.Albums, CarTexts.Albums, RuPlural.Album.Count(albums)));
        }

        return nodes;
    }

    private async Task<IReadOnlyList<CarNode>> ResumeAsync(CancellationToken cancellationToken)
    {
        var nodes = new List<CarNode>();
        foreach (var item in await resume.GetRecentAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            if (await resume.ContextAsync(item.Target, catalogue.ShownAsync, cancellationToken).ConfigureAwait(false) is not { } queue)
            {
                continue;
            }

            nodes.Add(new CarNode(new CarMediaId(CarAction.Resume, new CarFolder(CarPlace.Continue)) { Target = item.Target }, item.Title, item.Subtitle)
            {
                Artwork = item.ObjectType switch
                {
                    ResumeObjectType.Album => new(CarArtworkKind.Album, item.ObjectId),
                    ResumeObjectType.Playlist => new(CarArtworkKind.Playlist, item.ObjectId),
                    _ => new(CarArtworkKind.Track, queue.TrackIds[queue.StartIndex]),
                },
            });
        }

        return nodes;
    }

    private async Task<IReadOnlyList<CarNode>> TracksAsync(CarTrackList list, int from, int count, CarFolder folder, string? group, CancellationToken cancellationToken)
    {
        var ids = list.TrackIds.Skip(from).Take(count).ToArray();
        var known = (await catalogue.DescribeAsync(ids.Distinct().ToArray(), cancellationToken).ConfigureAwait(false)).ToDictionary(t => t.Id);
        return ids.Select((id, i) => (Id: id, Entry: list.Entries?[from + i])).Where(t => known.ContainsKey(t.Id)).Select(t =>
            new CarNode(new CarMediaId(CarAction.Track, folder) { TrackId = t.Id, EntryId = t.Entry }, known[t.Id].Title, known[t.Id].Artist)
            {
                Artwork = new(CarArtworkKind.Track, t.Id),
                Group = group,
            }).ToArray();
    }

    private static CarNode Artist(CarRow row) =>
        Folder(CarPlace.Artist, row.Title, RuPlural.Track.Count(row.Tracks), row.Id) with { Artwork = new(CarArtworkKind.Artist, row.Id) };

    private static CarNode Album(CarRow row) => Folder(CarPlace.Album, row.Title, row.Detail, row.Id) with { Artwork = new(CarArtworkKind.Album, row.Id) };

    private static CarNode Playlist(CarRow row) =>
        Folder(CarPlace.Playlist, row.Title, RuPlural.Track.Count(row.Tracks), row.Id) with { Artwork = new(CarArtworkKind.Playlist, row.Id) };

    private static CarNode PlayRow(CarFolder folder) => new(new CarMediaId(CarAction.Play, folder), CarTexts.Play) { Icon = CarIcon.Play };

    private static CarNode ShuffleRow(CarFolder folder) => new(new CarMediaId(CarAction.Shuffle, folder), CarTexts.Shuffle) { Icon = CarIcon.Shuffle };

    private static CarNode Folder(CarPlace place, string title, string? subtitle = null, long id = 0) => new(new CarMediaId(CarAction.Open, new CarFolder(place, id)), title, subtitle)
    {
        OpensGrid = place is CarPlace.Playlists or CarPlace.Recent or CarPlace.Artists or CarPlace.Albums,
    };
}
