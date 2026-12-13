using PocketMusic.Core.Search.Index;

namespace PocketMusic.Core.Search;

/// <summary>
/// The type filter above the results.
/// </summary>
public enum SearchChip
{
    /// <summary>
    /// «Всё»: the best result and a few of every type.
    /// </summary>
    All,

    /// <summary>
    /// «Исполнители».
    /// </summary>
    Artists,

    /// <summary>
    /// «Альбомы».
    /// </summary>
    Albums,

    /// <summary>
    /// «Треки».
    /// </summary>
    Tracks,

    /// <summary>
    /// «Плейлисты».
    /// </summary>
    Playlists,

    /// <summary>
    /// The full list of folders («Показать все» of the folders section; there is no chip for it).
    /// </summary>
    Folders,

    /// <summary>
    /// «Тексты»: only the tracks found by a line of their lyrics.
    /// </summary>
    Lyrics,
}

/// <summary>
/// A run of characters in a line of lyrics that matched the query.
/// </summary>
/// <param name="Start">
/// Index of the first character.
/// </param>
/// <param name="Length">
/// Number of characters.
/// </param>
public readonly record struct TextRange(int Start, int Length);

/// <summary>
/// A track found by a line of its lyrics.
/// </summary>
/// <param name="Track">
/// The track.
/// </param>
/// <param name="Line">
/// The line of the lyrics with the match, as it is written.
/// </param>
/// <param name="Matches">
/// The parts of <paramref name="Line"/> that matched; empty when they could not be placed in the written line.
/// </param>
/// <param name="LineIndex">
/// Number of the line among the lines of the lyrics screen.
/// </param>
/// <param name="TimeMs">
/// When the line starts, for synchronized lyrics; <see langword="null"/> for plain ones («Играть с этой строки» starts from the beginning).
/// </param>
public sealed record SearchLyricsHit(SearchTrack Track, string Line, IReadOnlyList<TextRange> Matches, int LineIndex, long? TimeMs);

/// <summary>
/// A found track.
/// </summary>
/// <param name="Id">
/// Track ID.
/// </param>
/// <param name="Title">
/// Title as shown.
/// </param>
/// <param name="Artist">
/// Artists as shown.
/// </param>
/// <param name="Album">
/// Album title, empty for a track without an album.
/// </param>
/// <param name="DurationMs">
/// Duration in milliseconds.
/// </param>
/// <param name="Cover">
/// Hash of the cover of the album, or <see langword="null"/>.
/// </param>
/// <param name="IsMissing">
/// <see langword="true"/> when the track has no file.
/// </param>
/// <param name="ReleaseId">
/// Album ID, or <see langword="null"/>.
/// </param>
public sealed record SearchTrack(long Id, string Title, string Artist, string Album, long DurationMs, string? Cover, bool IsMissing, long? ReleaseId);

/// <summary>
/// A found artist.
/// </summary>
/// <param name="Id">
/// Artist ID.
/// </param>
/// <param name="Name">
/// Name as shown.
/// </param>
/// <param name="Tracks">
/// Visible tracks of the artist.
/// </param>
/// <param name="Albums">
/// Albums with tracks of the artist.
/// </param>
/// <param name="Mbid">
/// The MusicBrainz ID when known.
/// </param>
public sealed record SearchArtist(long Id, string Name, int Tracks, int Albums, string? Mbid = null);

/// <summary>
/// A found album.
/// </summary>
/// <param name="Id">
/// Release ID.
/// </param>
/// <param name="Title">
/// Title as shown.
/// </param>
/// <param name="Artist">
/// Album artist as shown.
/// </param>
/// <param name="Cover">
/// Hash of the cover, or <see langword="null"/>.
/// </param>
/// <param name="Tracks">
/// Visible tracks of the album.
/// </param>
/// <param name="Date">
/// Release date as tagged, or <see langword="null"/>.
/// </param>
public sealed record SearchAlbum(long Id, string Title, string Artist, string? Cover, int Tracks, string? Date);

/// <summary>
/// A found playlist of the owner.
/// </summary>
/// <param name="Id">
/// Playlist ID.
/// </param>
/// <param name="Name">
/// Name as shown.
/// </param>
/// <param name="Tracks">
/// Tracks in the playlist.
/// </param>
/// <param name="CoverPath">
/// Path of the cover picked by the owner, or <see langword="null"/>.
/// </param>
public sealed record SearchPlaylist(long Id, string Name, int Tracks, string? CoverPath)
{
    /// <summary>
    /// Indicates that the track count comes from the current smart playlist selection.
    /// </summary>
    public bool Smart { get; init; }
}

/// <summary>
/// A found folder of the collection.
/// </summary>
/// <param name="Id">
/// Search ID of the folder.
/// </param>
/// <param name="Path">
/// Absolute path of the folder.
/// </param>
/// <param name="Name">
/// Name of the folder as shown.
/// </param>
/// <param name="Tracks">
/// Visible tracks inside.
/// </param>
public sealed record SearchFolder(long Id, string Path, string Name, int Tracks);

/// <summary>
/// The best result: the object with the best match of all types.
/// </summary>
/// <param name="Kind">
/// Type of the object.
/// </param>
/// <param name="Item">
/// The object: one of <see cref="SearchArtist"/>, <see cref="SearchAlbum"/>, <see cref="SearchTrack"/>,
/// <see cref="SearchPlaylist"/> or <see cref="SearchFolder"/>.
/// </param>
public sealed record SearchBest(SearchKind Kind, object Item);

/// <summary>
/// Results of a query.
/// </summary>
public sealed class SearchResults
{
    /// <summary>
    /// Results of an empty query.
    /// </summary>
    public static SearchResults None(long sequence = 0) => new() { Sequence = sequence };

    /// <summary>
    /// Number of the request; a result older than the latest request must not be shown.
    /// </summary>
    public long Sequence { get; init; }

    /// <summary>
    /// The query as typed.
    /// </summary>
    public string Query { get; init; } = "";

    /// <summary>
    /// The selected chip.
    /// </summary>
    public SearchChip Chip { get; init; }

    /// <summary>
    /// The best result; <see langword="null"/> under a type chip or when nothing was found.
    /// </summary>
    public SearchBest? Best { get; init; }

    /// <summary>
    /// Found artists in ranking order.
    /// </summary>
    public IReadOnlyList<SearchArtist> Artists { get; init; } = [];

    /// <summary>
    /// <see langword="true"/> when more artists were found than are listed.
    /// </summary>
    public bool MoreArtists { get; init; }

    /// <summary>
    /// Found albums in ranking order.
    /// </summary>
    public IReadOnlyList<SearchAlbum> Albums { get; init; } = [];

    /// <summary>
    /// <see langword="true"/> when more albums were found than are listed.
    /// </summary>
    public bool MoreAlbums { get; init; }

    /// <summary>
    /// Found tracks in ranking order.
    /// </summary>
    public IReadOnlyList<SearchTrack> Tracks { get; init; } = [];

    /// <summary>
    /// <see langword="true"/> when more tracks were found than are listed.
    /// </summary>
    public bool MoreTracks { get; init; }

    /// <summary>
    /// Found playlists in ranking order.
    /// </summary>
    public IReadOnlyList<SearchPlaylist> Playlists { get; init; } = [];

    /// <summary>
    /// <see langword="true"/> when more playlists were found than are listed.
    /// </summary>
    public bool MorePlaylists { get; init; }

    /// <summary>
    /// Found folders in ranking order.
    /// </summary>
    public IReadOnlyList<SearchFolder> Folders { get; init; } = [];

    /// <summary>
    /// <see langword="true"/> when more folders were found than are listed.
    /// </summary>
    public bool MoreFolders { get; init; }

    /// <summary>
    /// Tracks found by a line of their lyrics, best match first.
    /// </summary>
    public IReadOnlyList<SearchLyricsHit> Lyrics { get; init; } = [];

    /// <summary>
    /// <see langword="true"/> when more tracks were found by their lyrics than are listed.
    /// </summary>
    public bool MoreLyrics { get; init; }

    /// <summary>
    /// Adds the next page of a list under a type chip.
    /// </summary>
    /// <param name="page">
    /// The results of the request for the next page.
    /// </param>
    /// <returns>
    /// New results with the page appended and the flag of more taken from it.
    /// </returns>
    public SearchResults Append(SearchResults page) => new()
    {
        Sequence = Sequence, Query = Query, Chip = Chip, Best = Best,
        Artists = [.. Artists, .. page.Artists], MoreArtists = page.MoreArtists,
        Albums = [.. Albums, .. page.Albums], MoreAlbums = page.MoreAlbums,
        Tracks = [.. Tracks, .. page.Tracks], MoreTracks = page.MoreTracks,
        Playlists = [.. Playlists, .. page.Playlists], MorePlaylists = page.MorePlaylists,
        Folders = [.. Folders, .. page.Folders], MoreFolders = page.MoreFolders,
        Lyrics = [.. Lyrics, .. page.Lyrics], MoreLyrics = page.MoreLyrics,
        IndexBuilding = IndexBuilding, IndexProgress = IndexProgress, CollectionEmpty = CollectionEmpty,
    };

    /// <summary>
    /// <see langword="true"/> when nothing was found.
    /// </summary>
    public bool IsEmpty => Artists.Count + Albums.Count + Tracks.Count + Playlists.Count + Folders.Count + Lyrics.Count == 0;

    /// <summary>
    /// <see langword="true"/> when the index is still being built, so more may be found later.
    /// </summary>
    public bool IndexBuilding { get; init; }

    /// <summary>
    /// Progress of the index build from 0 to 1; negative when unknown.
    /// </summary>
    public double IndexProgress { get; init; } = -1;

    /// <summary>
    /// <see langword="true"/> when the collection has no tracks at all.
    /// </summary>
    public bool CollectionEmpty { get; init; }
}

/// <summary>
/// A search failed for a reason other than a damaged index.
/// </summary>
public sealed class SearchFailedException : Exception
{
    /// <summary>
    /// Creates the exception.
    /// </summary>
    /// <param name="inner">
    /// The cause.
    /// </param>
    public SearchFailedException(Exception inner)
        : base("The search failed.", inner)
    {
    }
}
