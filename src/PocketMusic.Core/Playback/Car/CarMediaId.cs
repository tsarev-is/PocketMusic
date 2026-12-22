using System.Globalization;
using PocketMusic.Core.Playback.Journal;

namespace PocketMusic.Core.Playback.Car;

/// <summary>
/// A list in the tree of Android Auto.
/// </summary>
public enum CarPlace
{
    /// <summary>
    /// The parent of the tabs.
    /// </summary>
    Root,

    /// <summary>
    /// «Главная».
    /// </summary>
    Home,

    /// <summary>
    /// «Продолжить».
    /// </summary>
    Continue,

    /// <summary>
    /// «Плейлисты».
    /// </summary>
    Playlists,

    /// <summary>
    /// «Библиотека».
    /// </summary>
    Library,

    /// <summary>
    /// «Любимое».
    /// </summary>
    Liked,

    /// <summary>
    /// «Недавно добавлено».
    /// </summary>
    Recent,

    /// <summary>
    /// «Исполнители».
    /// </summary>
    Artists,

    /// <summary>
    /// «Альбомы».
    /// </summary>
    Albums,

    /// <summary>
    /// The tracks of an artist.
    /// </summary>
    Artist,

    /// <summary>
    /// The tracks of an album.
    /// </summary>
    Album,

    /// <summary>
    /// The tracks of a playlist.
    /// </summary>
    Playlist,

    /// <summary>
    /// The tracks of an edition of a generated list.
    /// </summary>
    Mix,

    /// <summary>
    /// The tracks found by a query.
    /// </summary>
    Search,
}

/// <summary>
/// One list of the tree.
/// </summary>
/// <param name="Place">
/// The kind of the list.
/// </param>
/// <param name="Id">
/// The artist, album, playlist or edition.
/// </param>
/// <param name="Query">
/// The query of <see cref="CarPlace.Search"/>.
/// </param>
public sealed record CarFolder(CarPlace Place, long Id = 0, string? Query = null)
{
    private static readonly (CarPlace Place, string Id)[] Fixed =
    [
        (CarPlace.Root, "root"), (CarPlace.Home, "home"), (CarPlace.Continue, "home/continue"), (CarPlace.Playlists, "playlists"), (CarPlace.Library, "library"),
        (CarPlace.Liked, "library/liked"), (CarPlace.Recent, "library/recent"), (CarPlace.Artists, "library/artists"), (CarPlace.Albums, "library/albums"),
    ];

    private static readonly (CarPlace Place, string Prefix)[] Objects =
        [(CarPlace.Artist, "artist:"), (CarPlace.Album, "album:"), (CarPlace.Playlist, "playlist:"), (CarPlace.Mix, "mix:")];

    private const string SearchPrefix = "search:";

    /// <summary>
    /// Whether the list consists of tracks and can play as a whole.
    /// </summary>
    public bool HasTracks => Place is CarPlace.Liked or CarPlace.Artist or CarPlace.Album or CarPlace.Playlist or CarPlace.Mix or CarPlace.Search;

    /// <summary>
    /// The media ID.
    /// </summary>
    /// <returns>
    /// <c>library/albums</c>, <c>album:5</c>.
    /// </returns>
    public override string ToString()
    {
        if (Place == CarPlace.Search)
        {
            return SearchPrefix + Query;
        }

        var found = Objects.FirstOrDefault(o => o.Place == Place);
        return found.Prefix is { } prefix ? prefix + Id.ToString(CultureInfo.InvariantCulture) : Fixed.First(f => f.Place == Place).Id;
    }

    internal static CarFolder? Parse(string id)
    {
        if (id.StartsWith(SearchPrefix, StringComparison.Ordinal))
        {
            return new CarFolder(CarPlace.Search, Query: id[SearchPrefix.Length..]);
        }

        foreach (var (place, name) in Fixed)
        {
            if (name == id)
            {
                return new CarFolder(place);
            }
        }

        foreach (var (place, prefix) in Objects)
        {
            if (id.StartsWith(prefix, StringComparison.Ordinal) && CarMediaId.Number(id[prefix.Length..]) is { } number)
            {
                return new CarFolder(place, number);
            }
        }

        return null;
    }
}

/// <summary>
/// A part of a list that is too long for one answer.
/// </summary>
/// <param name="From">
/// The first item, from 0.
/// </param>
/// <param name="Span">
/// How many items it covers.
/// </param>
public readonly record struct CarPart(int From, int Span);

/// <summary>
/// What an item of the tree does.
/// </summary>
public enum CarAction
{
    /// <summary>
    /// Opens a list.
    /// </summary>
    Open,

    /// <summary>
    /// «Играть».
    /// </summary>
    Play,

    /// <summary>
    /// «Перемешать».
    /// </summary>
    Shuffle,

    /// <summary>
    /// Plays a track in its list.
    /// </summary>
    Track,

    /// <summary>
    /// «Моё радио».
    /// </summary>
    Radio,

    /// <summary>
    /// Goes on with an object of «Продолжить».
    /// </summary>
    Resume,
}

/// <summary>
/// The media ID of an item of the tree. It carries everything needed to play the item, so it stays valid after the process was unloaded.
/// </summary>
/// <param name="Action">
/// What the item does.
/// </param>
/// <param name="Folder">
/// The list it opens, plays or stands in.
/// </param>
public sealed record CarMediaId(CarAction Action, CarFolder Folder)
{
    private const string Radio = "home/radio", PlayPrefix = "play:", ShufflePrefix = "shuffle:", TrackPrefix = "track:", ResumePrefix = "continue:";

    /// <summary>
    /// The track of <see cref="CarAction.Track"/>.
    /// </summary>
    public long TrackId { get; init; }

    /// <summary>
    /// The entry of the playlist the track stands in, as one track may stand there twice; <see langword="null"/> in other lists.
    /// </summary>
    public long? EntryId { get; init; }

    /// <summary>
    /// The opened part of a long list, or <see langword="null"/> for the whole list.
    /// </summary>
    public CarPart? Part { get; init; }

    /// <summary>
    /// The object of <see cref="CarAction.Resume"/>.
    /// </summary>
    public ContinueObjectRef Target { get; init; }

    /// <summary>
    /// The media ID of «Моё радио».
    /// </summary>
    public static CarMediaId MyRadio { get; } = new(CarAction.Radio, new CarFolder(CarPlace.Home));

    /// <summary>
    /// Writes the media ID.
    /// </summary>
    /// <returns>
    /// <c>album:5</c>, <c>library/artists#100</c>, <c>library/artists#0+1000</c>, <c>play:album:5</c>, <c>track:12@album:5</c>, <c>track:12:77@playlist:3</c>, <c>continue:album:5</c>.
    /// </returns>
    public override string ToString() => Action switch
    {
        CarAction.Play => PlayPrefix + Folder,
        CarAction.Shuffle => ShufflePrefix + Folder,
        CarAction.Track when EntryId is { } entry => FormattableString.Invariant($"{TrackPrefix}{TrackId}:{entry}@{Folder}"),
        CarAction.Track => FormattableString.Invariant($"{TrackPrefix}{TrackId}@{Folder}"),
        CarAction.Radio => Radio,
        CarAction.Resume => FormattableString.Invariant($"{ResumePrefix}{Target.ObjectType.ToCode()}:{Target.ObjectId}"),
        _ when Part is { } part => FormattableString.Invariant($"{Folder}#{part.From}") + (part.Span == CarBrowseTree.PageSize ? null : FormattableString.Invariant($"+{part.Span}")),
        _ => Folder.ToString(),
    };

    /// <summary>
    /// Reads a media ID that came from a controller.
    /// </summary>
    /// <param name="id">
    /// The media ID.
    /// </param>
    /// <returns>
    /// The parsed ID, or <see langword="null"/> when the tree has no such item.
    /// </returns>
    public static CarMediaId? Parse(string? id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }

        if (id == Radio)
        {
            return MyRadio;
        }

        if (id.StartsWith(PlayPrefix, StringComparison.Ordinal))
        {
            return Whole(CarAction.Play, id[PlayPrefix.Length..]);
        }

        if (id.StartsWith(ShufflePrefix, StringComparison.Ordinal))
        {
            return Whole(CarAction.Shuffle, id[ShufflePrefix.Length..]);
        }

        if (id.StartsWith(TrackPrefix, StringComparison.Ordinal))
        {
            var at = id.IndexOf('@', StringComparison.Ordinal);
            string[] numbers = at < 0 ? [] : id[TrackPrefix.Length..at].Split(':');
            if (numbers.Length is not (1 or 2) || TrackNumber(numbers[0]) is not { } track || Whole(CarAction.Track, id[(at + 1)..]) is not { } parent)
            {
                return null;
            }

            var entry = numbers.Length > 1 ? Number(numbers[1]) : null;
            return numbers.Length > 1 && entry is null ? null : parent with { TrackId = track, EntryId = entry };
        }

        if (id.StartsWith(ResumePrefix, StringComparison.Ordinal))
        {
            return id[ResumePrefix.Length..].Split(':') is ["album" or "playlist" or "edition" or "queue", _] parts && Number(parts[1]) is { } target
                ? new CarMediaId(CarAction.Resume, new CarFolder(CarPlace.Continue)) { Target = new(JournalCodes.ParseResumeObjectType(parts[0]), target) } : null;
        }

        if (CarFolder.Parse(id) is { } folder)
        {
            return new CarMediaId(CarAction.Open, folder);
        }

        var hash = id.LastIndexOf('#');
        return hash > 0 && CarFolder.Parse(id[..hash]) is { } list && ReadPart(id[(hash + 1)..]) is { } part ? new CarMediaId(CarAction.Open, list) { Part = part } : null;
    }

    private static CarPart? ReadPart(string text)
    {
        var plus = text.IndexOf('+', StringComparison.Ordinal);
        var span = plus < 0 ? CarBrowseTree.PageSize : Number(text[(plus + 1)..]);
        return Number(plus < 0 ? text : text[..plus]) is <= int.MaxValue and var from && span is > 0 and <= int.MaxValue ? new CarPart((int)from, (int)span) : null;
    }

    internal static long? Number(string text) => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

    // A track outside the collection has a number below zero.
    private static long? TrackNumber(string text) => text.StartsWith('-') ? -Number(text[1..]) : Number(text);

    private static CarMediaId? Whole(CarAction action, string folder) => CarFolder.Parse(folder) is { HasTracks: true } list ? new CarMediaId(action, list) : null;
}
