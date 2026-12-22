namespace PocketMusic.Core.Playback;

/// <summary>
/// Shared limits and intervals for playback.
/// </summary>
public static class PlaybackTuning
{
    public const int WindowBehind = 20;
    public const int WindowAhead = 50;

    /// <summary>
    /// How many entries without a file the window looks past at once in each direction. Each one is a request to the storage, on the phone
    /// some milliseconds long, and the window is filled on the main thread.
    /// </summary>
    public const int WindowGap = 14;
    public const long PreviousThresholdMs = 3_000;
    public static readonly TimeSpan PositionCheckpoint = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan FocusTimeout = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan FadeDuration = TimeSpan.FromSeconds(10);
}
