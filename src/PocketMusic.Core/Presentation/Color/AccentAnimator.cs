namespace PocketMusic.Core.Presentation.Color;

/// <summary>
/// Samples the contrast-adjusted transition between consecutive accent colors.
/// </summary>
public sealed class AccentAnimator(Rgb initial)
{
    private Rgb[] frames = [initial];
    private TimeSpan started;

    /// <summary>
    /// Starts a transition from the color already visible at the given elapsed time.
    /// </summary>
    public void Retarget(TimeSpan now, Rgb target, bool dark)
    {
        var start = At(now);
        var from = start.ToLab();
        var to = target.ToLab();
        frames = new Rgb[8];
        frames[0] = start;
        frames[^1] = target;
        for (int i = 1; i < frames.Length - 1; i++)
            frames[i] = AccentResolver.Tune(from.Mix(to, i / 7d).Polar, dark);
        started = now;
    }

    /// <summary>
    /// Samples the current color at the supplied elapsed time.
    /// </summary>
    public Rgb At(TimeSpan now)
    {
        if (frames.Length == 1) return frames[0];
        double t = Math.Clamp((now - started).TotalMilliseconds / 400, 0, 1);
        // Invert the x coordinate of cubic-bezier(.2,0,0,1), then evaluate y.
        if (t <= 0) return frames[0];
        if (t >= 1) return frames[^1];
        double lo = 0, hi = 1;
        for (int i = 0; i < 16; i++)
        {
            double u = (lo + hi) / 2;
            if (.6 * u * (1 - u) * (1 - u) + u * u * u < t) lo = u; else hi = u;
        }
        double curve = (lo + hi) / 2;
        double position = curve * curve * (3 - 2 * curve) * 7;
        int segment = Math.Min(6, (int)position);
        return frames[segment].Mix(frames[segment + 1], position - segment);
    }
}
