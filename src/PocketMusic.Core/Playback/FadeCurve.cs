namespace PocketMusic.Core.Playback;

/// <summary>
/// The gains of crossfades and soft fades: equal power, so the sum of two uncorrelated tracks keeps its loudness.
/// </summary>
public static class FadeCurve
{
    /// <summary>
    /// The fade of a pause and of the resume after it, in milliseconds.
    /// </summary>
    public const int PauseMs = 200;

    /// <summary>
    /// The fade around a skip or a seek, in milliseconds.
    /// </summary>
    public const int SkipMs = 150;

    /// <summary>
    /// The interval between volume steps, in milliseconds.
    /// </summary>
    public const int StepMs = 10;

    /// <summary>
    /// The extra time before a crossfade in which the next track is prepared, in milliseconds.
    /// </summary>
    public const int PrepareAheadMs = 2_000;

    /// <summary>
    /// The first estimate of how long a started player takes to sound, in milliseconds; the crossfade starts that much earlier and then
    /// measures the delay itself. The release check of 12.12.2026 heard the next track 110 to 160 ms after the start.
    /// </summary>
    public const int StartLatencyMs = 150;

    /// <summary>
    /// The longest start delay of a player that is measured; a longer wait (buffering) is not taken for the delay of the output.
    /// </summary>
    public const int MaxStartLatencyMs = 500;

    /// <summary>
    /// The gain of a fade-out.
    /// </summary>
    /// <param name="fraction">
    /// The part of the fade that has passed, from 0 to 1.
    /// </param>
    /// <returns>
    /// 1 at the start, 0 at the end.
    /// </returns>
    public static float FadeOut(double fraction) => (float)Math.Cos(Math.Clamp(fraction, 0, 1) * Math.PI / 2);

    /// <summary>
    /// The gain of a fade-in.
    /// </summary>
    /// <param name="fraction">
    /// The part of the fade that has passed, from 0 to 1.
    /// </param>
    /// <returns>
    /// 0 at the start, 1 at the end.
    /// </returns>
    public static float FadeIn(double fraction) => (float)Math.Sin(Math.Clamp(fraction, 0, 1) * Math.PI / 2);

    /// <summary>
    /// The gains of both tracks during a crossfade.
    /// </summary>
    /// <param name="elapsedMs">
    /// The time since the start of the crossfade.
    /// </param>
    /// <param name="durationMs">
    /// The length of the crossfade.
    /// </param>
    /// <returns>
    /// The gain of the track that ends and of the track that starts.
    /// </returns>
    public static (float Outgoing, float Incoming) Crossfade(long elapsedMs, long durationMs)
    {
        var fraction = durationMs <= 0 ? 1 : (double)elapsedMs / durationMs;
        return (FadeOut(fraction), FadeIn(fraction));
    }

    /// <summary>
    /// The fraction of a fade at a gain, the inverse of <see cref="FadeOut"/>.
    /// </summary>
    /// <param name="gain">
    /// The gain, from 0 to 1.
    /// </param>
    /// <returns>
    /// The fraction from which a fade-out goes on without a jump.
    /// </returns>
    internal static double FadeOutFraction(float gain) => Math.Acos(Math.Clamp(gain, 0, 1)) * 2 / Math.PI;

    /// <summary>
    /// The fraction of a fade-in at a gain, the inverse of <see cref="FadeIn"/>.
    /// </summary>
    /// <param name="gain">
    /// The gain, from 0 to 1.
    /// </param>
    /// <returns>
    /// The fraction from which a fade-in goes on without a jump.
    /// </returns>
    internal static double FadeInFraction(float gain) => Math.Asin(Math.Clamp(gain, 0, 1)) * 2 / Math.PI;
}
