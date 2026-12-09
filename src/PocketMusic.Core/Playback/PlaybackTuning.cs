namespace PocketMusic.Core.Playback;

/// <summary>
/// Shared limits and intervals for playback.
/// </summary>
public static class PlaybackTuning
{
    public const int WindowBehind = 20;
    public const int WindowAhead = 50;
    public const long PreviousThresholdMs = 3_000;
    public static readonly TimeSpan PositionCheckpoint = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan FocusTimeout = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan FadeDuration = TimeSpan.FromSeconds(10);
}
