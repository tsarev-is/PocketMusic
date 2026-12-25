using PocketMusic.Core.Playback;

namespace PocketMusic.Android.Playback;

/// <summary>
/// The in-process stream of full queue snapshots and messages. Transport still goes through MediaSession.
/// </summary>
internal sealed class PlaybackSessionState
{
    public PlaybackState State { get; private set; } = PlaybackState.Empty;
    public event EventHandler<PlaybackState>? Changed;
    public event EventHandler<PlaybackMessage>? Message;

    /// <summary>
    /// The queue of a paired device on its way into the engine; it is too large for a command of the session.
    /// </summary>
    public QueueArrival? Arrival { get; set; }

    /// <summary>
    /// The media session of the system while the service runs.
    /// </summary>
    public global::Android.Media.Session.MediaSession.Token? Token { get; set; }

    public void Publish(object? sender, PlaybackState state)
    {
        State = state;
        Changed?.Invoke(sender, state);
    }

    public void Publish(object? sender, PlaybackMessage message) => Message?.Invoke(sender, message);
}

/// <summary>
/// A queue that is to take the place of the one here.
/// </summary>
internal sealed record QueueArrival(PlaybackSnapshot Queue)
{
    /// <summary>
    /// Gets whether it sounds at once.
    /// </summary>
    public bool Plays { get; init; }

    /// <summary>
    /// Whether it did, and was written down.
    /// </summary>
    public bool IsTaken { get; set; }
}
