using AndroidX.Media3.Session;

namespace Com.Pocketmusic.Playback;

public abstract partial class PlaybackLibraryService
{
    // javac supplies this bridge in the Java peer. The binding omits synthetic methods.
    public override MediaSession? OnGetSession(MediaSession.ControllerInfo? controller) => PlaybackSession;
}
