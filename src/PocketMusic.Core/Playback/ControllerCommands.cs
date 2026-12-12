namespace PocketMusic.Core.Playback;

/// <summary>
/// Groups of playback commands granted to media controllers.
/// </summary>
[Flags]
public enum ControllerCommands
{
    Read = 1, Transport = 2, ShuffleAndRepeat = 4, EditQueue = 8, AppCommands = 16,

    /// <summary>
    /// The tree of the collection and the search.
    /// </summary>
    Browse = 32,

    /// <summary>
    /// Starting an item of the tree or a voice query.
    /// </summary>
    PlayItems = 64,

    /// <summary>
    /// The ♥ of the current track.
    /// </summary>
    Favorite = 128,
}
