using Android.OS;

namespace PocketMusic.Android.Playback;

/// <summary>
/// <see cref="TimeProvider"/> whose monotonic timestamp uses <see cref="SystemClock.ElapsedRealtime"/> (including device
/// sleep/Doze) while wall-clock UTC and local time zone come from the system clock.
/// </summary>
internal sealed class AndroidElapsedClock : TimeProvider
{
    /// <summary>
    /// Shared singleton instance.
    /// </summary>
    public static AndroidElapsedClock Instance { get; } = new();

    /// <inheritdoc />
    public override long TimestampFrequency => 1_000;

    /// <inheritdoc />
    public override long GetTimestamp() => SystemClock.ElapsedRealtime();
}
