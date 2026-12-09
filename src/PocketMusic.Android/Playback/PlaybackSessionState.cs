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

    public void Publish(object? sender, PlaybackState state)
    {
        State = state;
        Changed?.Invoke(sender, state);
    }

    public void Publish(object? sender, PlaybackMessage message) => Message?.Invoke(sender, message);
}
