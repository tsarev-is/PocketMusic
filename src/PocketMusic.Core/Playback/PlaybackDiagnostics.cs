using Microsoft.Extensions.Logging;

namespace PocketMusic.Core.Playback;

/// <summary>
/// Emits privacy-safe diagnostic timing entries for playback transport commands without logging track IDs, titles, or device names.
/// </summary>
public static class PlaybackDiagnostics
{
    /// <summary>
    /// Logs a Play command tap timestamp without identifying the current track.
    /// </summary>
    /// <param name="logger">
    /// Target diagnostic logger.
    /// </param>
    /// <param name="elapsedMs">
    /// Monotonic elapsed milliseconds since boot.
    /// </param>
    public static void LogPlayTap(ILogger logger, long elapsedMs)
    {
        logger.LogInformation("PM_PERF tap {ElapsedMs}", elapsedMs);
    }

    /// <summary>
    /// Logs a context launch tap timestamp with only the track count.
    /// </summary>
    /// <param name="logger">
    /// Target diagnostic logger.
    /// </param>
    /// <param name="elapsedMs">
    /// Monotonic elapsed milliseconds since boot.
    /// </param>
    /// <param name="trackCount">
    /// Number of tracks in the requested context.
    /// </param>
    public static void LogContextTap(ILogger logger, long elapsedMs, int trackCount)
    {
        logger.LogInformation("PM_PERF tap {ElapsedMs} tracks={Count}", elapsedMs, trackCount);
    }
}
