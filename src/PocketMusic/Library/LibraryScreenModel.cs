using CommunityToolkit.Mvvm.ComponentModel;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Playback;
using PocketMusic.Search;
using PocketMusic.Shell;

namespace PocketMusic.Library;

/// <summary>
/// Identifies a playlist folder page and its title.
/// </summary>
public sealed record PlaylistFolderRef(long Id, string Name) : NavRef;
public sealed record RecentlyPlayedRef : NavRef;
public sealed record AddTracksRef(long PlaylistId, string Name) : NavRef;
public sealed record TrackLyricsRef(long TrackId, int? Line = null) : NavRef;
public sealed record GenreRef(string Genre) : NavRef;

public sealed class LibraryScreenModel(LibraryActions actions, NavRef? target = null) : ObservableObject, ITabRoot
{
    internal LibraryActions Actions => actions;
    /// <summary>
    /// What the page shows. The page of an artist that became one with another goes over to that one.
    /// </summary>
    public NavRef? Target { get; internal set; } = target;
    public Section? RootSection { get; internal set; }
    public bool FavoriteAlbums { get; internal set; }
    /// <summary>
    /// The page shows a list the app made: it has reasons, and nothing in it can be edited.
    /// </summary>
    public bool Generated { get; internal set; }

    /// <summary>
    /// Indicates that rules determine the contents of the current playlist.
    /// </summary>
    public bool Smart { get; internal set; }
    internal bool EditablePlaylist => Target is PlaylistRef && !Generated && !Smart;
    internal long RowId(ListRow row) => EditablePlaylist ? row.PlaylistEntryId ?? row.Id : row.Id;
    internal bool RevealAddedTracks { get; set; }
    public bool Editing { get; internal set; }

    /// <summary>
    /// Whether the hidden tracks of the album are unfolded on its page.
    /// </summary>
    internal bool HiddenOpen { get; set; }

    public bool Searching { get; internal set; }
    public bool Selecting { get; internal set; } = target is AddTracksRef;
    public LibrarySelection Selection { get; } = new();
    public string Query { get; internal set; } = "";
    public string? ArtistType { get; internal set; }
    public ListState? State { get; internal set; }
    internal ListSpec? AnchorSpec { get; set; }
    public long? AnchorId { get; internal set; }
    internal event Action? ScrollRequested;
    internal event Action<Section>? SectionRequested;
    public void ScrollToTop() => ScrollRequested?.Invoke();

    /// <summary>
    /// Opens a section of the library root, as its chip does; the screen that shows the model applies it.
    /// </summary>
    /// <param name="section">
    /// The section.
    /// </param>
    internal void ShowSection(Section section)
    {
        if (SectionRequested is { } requested)
            requested(section);
        else
            RootSection = section;
    }
    public bool Overview => Target == null && RootSection == null;

    internal ListSpec MakeSpec()
    {
        var section = Target switch
        {
            AlbumRef or PlaylistRef or AddTracksRef or FolderRef or GenreRef => Section.Tracks,
            ArtistRef or RecentlyAddedRef => Section.Albums,
            RecentlyPlayedRef => Section.History,
            FavoritesRef => FavoriteAlbums ? Section.Albums : Section.Tracks,
            _ => RootSection ?? Section.Playlists,
        };
        var state = State ?? Default(section);
        return new(section, state, Query, (Target as AlbumRef)?.ReleaseId, (Target as ArtistRef)?.ArtistId,
            (Target as PlaylistRef)?.PlaylistId, Target is FavoritesRef,
            Target is FolderRef folder ? folder.Path : section == Section.Folders ? actions.LibraryPath : null,
            ReleaseType: Target is ArtistRef ? ArtistType : null, Genre: (Target as GenreRef)?.Genre,
            PlaylistFolder: (Target as PlaylistFolderRef)?.Id);
    }

    internal string Key => Target switch
    {
        PlaylistFolderRef => PlaylistFolder.StateKey,
        PlaylistRef p => "playlist." + p.PlaylistId,
        ArtistRef => "artist.albums",
        FavoritesRef => FavoriteAlbums ? "favorites.albums" : "favorites.tracks",
        null => "library." + (RootSection ?? Section.Playlists).ToString().ToLowerInvariant(),
        _ => Target.GetType().Name,
    };

    internal ListState Default(Section section) => Target switch
    {
        RecentlyPlayedRef => new(ListSort.LastPlayed, true),
        ArtistRef => new(ListSort.Year, true, Grid: true),
        AlbumRef or PlaylistRef => new(ListSort.Position),
        FavoritesRef => new(ListSort.Liked, true, FavoriteAlbums),
        FolderRef => new(ListSort.Path),
        _ => SortCatalog.Default(section),
    };

    internal static NavRef TargetOf(ListRow row) => row.Kind switch
    {
        Section.Albums => new AlbumRef(row.Id),
        // An artist outside the collection whose track a radio played.
        Section.Artists when row.Id < 0 => new NetworkArtistRef(string.Empty, row.Title, Mbid: row.ArtistMbid),
        Section.Artists => new ArtistRef(row.Id),
        Section.Folders => new FolderRef(row.Path!),
        Section.Playlists when row.Id == 0 => new FavoritesRef(),
        Section.Playlists => new PlaylistRef(row.Id),
        _ => throw new ArgumentOutOfRangeException(nameof(row)),
    };

    internal static ListSpec Contents(NavRef target) => target switch
    {
        AlbumRef a => new(Section.Tracks, new(ListSort.Position), Album: a.ReleaseId),
        PlaylistRef p => new(Section.Tracks, new(ListSort.Position), Playlist: p.PlaylistId),
        ArtistRef a => new(Section.Tracks, new(ListSort.Position), Artist: a.ArtistId),
        FolderRef f => new(Section.Tracks, new(ListSort.Path), Folder: f.Path, Recursive: true),
        FavoritesRef => new(Section.Tracks, new(ListSort.Liked, true), Favorites: true),
        _ => new(Section.Tracks, new(ListSort.Name)),
    };

    internal static QueueSource Source(ListSpec s, string? title) =>
        s.Album is long a ? new(PlaybackSurfaces.Album, a.ToString(), title) :
        s.Playlist is long p ? new(PlaybackSurfaces.Playlist, p.ToString(), title) :
        s.Artist is long ar ? new(PlaybackSurfaces.Artist, ar.ToString(), title) :
        s.Folder != null ? new(PlaybackSurfaces.Folder, s.Folder, title) :
        new(s.Favorites ? PlaybackSurfaces.Favorites : PlaybackSurfaces.Tracks, Title: title);
}
