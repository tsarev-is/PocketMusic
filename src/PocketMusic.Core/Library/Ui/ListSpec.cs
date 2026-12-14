using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Library.Ui;

public enum Section { Tracks, Albums, Artists, Playlists, Folders, History }
public enum ListSort { Name, Artist, Album, Year, Added, LastPlayed, PlayCount, Duration, Quality, Modified, Position, Liked, Path }
public sealed record FilterSet(string[]? Formats = null, bool OnlyFavorite = false, bool WithLyrics = false, bool ShowHidden = false, bool SavedInServices = false)
{
    public int Count => Convert.ToInt32(Formats?.Length > 0) + Convert.ToInt32(OnlyFavorite)
        + Convert.ToInt32(WithLyrics) + Convert.ToInt32(ShowHidden) + Convert.ToInt32(SavedInServices);
}
public sealed record ListState(ListSort Sort, bool Descending = false, bool Grid = false, FilterSet? Filters = null)
{
    public FilterSet Active => Filters ?? new();
}
public sealed record ListSpec(Section Section, ListState State, string Query = "", long? Album = null,
    long? Artist = null, long? Playlist = null, bool Favorites = false, string? Folder = null,
    bool Recursive = false, string? ReleaseType = null, long? Track = null, int? Limit = null, string? Genre = null,
    long? PlaylistFolder = null, bool EditablePlaylists = false)
{
    /// <summary>
    /// Of the tracks of an album only the hidden ones; an album itself also when all its tracks are hidden.
    /// </summary>
    public bool Hidden { get; init; }
}

public static class SortCatalog
{
    public static ListSort[] Options(Section section) => section switch
    {
        Section.Tracks => [ListSort.Name, ListSort.Artist, ListSort.Album, ListSort.Year, ListSort.Added,
            ListSort.LastPlayed, ListSort.PlayCount, ListSort.Duration, ListSort.Quality],
        Section.Albums => [ListSort.Name, ListSort.Artist, ListSort.Year, ListSort.Added, ListSort.LastPlayed],
        Section.Artists => [ListSort.Name, ListSort.Added, ListSort.LastPlayed],
        Section.Playlists => [ListSort.Name, ListSort.Modified],
        _ => [ListSort.Name],
    };

    public static ListState Default(Section section) => section switch
    {
        Section.Albums => new(ListSort.Added, true, true),
        Section.Playlists => new(ListSort.Modified, true),
        _ => new(ListSort.Name),
    };
}

[JsonSerializable(typeof(FilterSet))]
internal partial class FilterJson : JsonSerializerContext;

public sealed class ListStateStore(LibraryDbWriter writer)
{
    public Task<ListState> ReadAsync(string key, ListState fallback) => writer.Database.ReadAsync(c => Read(c, key, fallback));

    internal static ListState Read(SqliteConnection c, string key, ListState fallback) => c.Query(
        "SELECT sort, descending, view, filters_json FROM ui_list_state WHERE screen_key=@key",
        r => new ListState(Enum.TryParse<ListSort>(r.GetString(0), out var sort) ? sort : fallback.Sort,
            r.GetBoolean(1), r.GetString(2) == "grid", JsonSerializer.Deserialize(r.GetString(3), FilterJson.Default.FilterSet)),
        ("@key", key)).FirstOrDefault() ?? fallback;

    public Task SaveAsync(string key, ListState state) => writer.ExecuteAsync(c => c.Execute(
        "INSERT OR REPLACE INTO ui_list_state VALUES (@key,@sort,@desc,@filters,@view)",
        ("@key", key), ("@sort", state.Sort.ToString()), ("@desc", state.Descending),
        ("@filters", JsonSerializer.Serialize(state.Active, FilterJson.Default.FilterSet)), ("@view", state.Grid ? "grid" : "list")));
}

public sealed record ListRow(long Id, string Title, string Subtitle, Section Kind, long Duration = 0, string Status = "visible",
    long? ReleaseId = null, string Album = "", string AlbumArtist = "", int Disc = 0, int Number = 0, string? Cover = null,
    int Tracks = 0, int Albums = 0, string? Path = null, string? Date = null, long Timestamp = 0, string? ReleaseType = null,
    long? PlaylistEntryId = null, string? ArtistMbid = null);

public sealed record ListTotals(int Count, long Duration)
{
    public string Format(Section section) => section switch
    {
        Section.Tracks => Nouns.Track.Count(Count) + " · " + TextFormat.TotalTime(TimeSpan.FromMilliseconds(Duration)),
        Section.Albums => Nouns.Album.Count(Count),
        Section.Playlists => Nouns.Playlist.Count(Count),
        Section.Artists => Nouns.Artist.Count(Count),
        Section.Folders => Resources.CoreText.Plural("Library.Folders").Count(Count),
        _ => TextFormat.Number(Count),
    };
}
