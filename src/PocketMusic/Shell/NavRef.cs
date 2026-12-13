namespace PocketMusic.Shell;

/// <summary>
/// A screen a transition can open in the stack of the current tab.
/// </summary>
public abstract record NavRef;

/// <summary>
/// The screen of an artist.
/// </summary>
/// <param name="ArtistId">
/// Artist ID.
/// </param>
public sealed record ArtistRef(long ArtistId) : NavRef;

/// <summary>
/// The screen of an album.
/// </summary>
/// <param name="ReleaseId">
/// Album (release) ID.
/// </param>
/// <param name="FocusTrackId">
/// A track the screen scrolls to when it opens (a finished download), or <see langword="null"/>.
/// </param>
public sealed record AlbumRef(long ReleaseId, long? FocusTrackId = null) : NavRef;

/// <summary>
/// The screen of a playlist.
/// </summary>
/// <param name="PlaylistId">
/// Playlist ID.
/// </param>
public sealed record PlaylistRef(long PlaylistId) : NavRef;

/// <summary>
/// The screen «Любимое».
/// </summary>
public sealed record FavoritesRef : NavRef;

/// <summary>
/// The screen of a folder of the collection.
/// </summary>
/// <param name="Path">
/// Absolute path of the folder.
/// </param>
/// <param name="FocusTrackId">
/// A track the screen scrolls to when it opens, or <see langword="null"/>.
/// </param>
public sealed record FolderRef(string Path, long? FocusTrackId = null) : NavRef;

/// <summary>
/// The settings.
/// </summary>
public sealed record SettingsRef : NavRef;

/// <summary>
/// The screen «Недавно добавлено», optionally scrolled to the given tracks (the result of an import).
/// </summary>
/// <param name="TrackIds">
/// Tracks to show first, or empty.
/// </param>
public sealed record RecentlyAddedRef(IReadOnlyList<long> TrackIds) : NavRef
{
    /// <summary>
    /// Creates the reference without tracks to show first.
    /// </summary>
    public RecentlyAddedRef()
        : this([])
    {
    }
}
