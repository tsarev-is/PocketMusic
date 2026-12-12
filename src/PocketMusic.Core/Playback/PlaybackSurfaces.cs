namespace PocketMusic.Core.Playback;

/// <summary>
/// Canonical surface names recorded on queue entries, listening events, and reactions.
/// </summary>
public static class PlaybackSurfaces
{
    /// <summary>
    /// Album screen or card (<c>release.id</c>).
    /// </summary>
    public const string Album = "album";

    /// <summary>
    /// Artist screen (<c>artist.id</c>).
    /// </summary>
    public const string Artist = "artist";

    /// <summary>
    /// Playlist screen (<c>playlist.id</c>).
    /// </summary>
    public const string Playlist = "playlist";

    /// <summary>
    /// Favorites («Любимое») screen.
    /// </summary>
    public const string Favorites = "favorites";

    /// <summary>
    /// All-tracks list.
    /// </summary>
    public const string Tracks = "tracks";

    /// <summary>
    /// Folder view.
    /// </summary>
    public const string Folder = "folder";

    /// <summary>
    /// Local search results.
    /// </summary>
    public const string Search = "search";

    /// <summary>
    /// Resumed from a «Продолжить» tile.
    /// </summary>
    public const string Continue = "continue";

    /// <summary>
    /// Inserted manually into the queue («Играть следующим», «В конец очереди»).
    /// </summary>
    public const string QueueManual = "queue_manual";

    /// <summary>
    /// Now Playing («Сейчас играет») surface for reactions.
    /// </summary>
    public const string NowPlaying = "now_playing";

    /// <summary>
    /// A favorite changed from the home screen.
    /// </summary>
    public const string Widget = "widget";
}
