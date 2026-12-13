using Avalonia.Animation.Easings;

namespace PocketMusic.DesignSystem.Motion;

/// <summary>
/// Closed-form critically damped unit mass. The initial velocity is in units per second.
/// Sampling absolute elapsed time makes dropped frames independent of earlier steps.
/// </summary>
internal sealed class SpringEasing(double from, double to, double velocity, TimeSpan duration) : Easing
{
    private static readonly double Frequency = Math.Sqrt(380);

    internal double At(TimeSpan elapsed)
    {
        if (elapsed >= duration) return to;
        var t = Math.Max(0, elapsed.TotalSeconds);
        var distance = from - to;
        var value = to + (distance + (velocity + Frequency * distance) * t) * Math.Exp(-Frequency * t);
        return Math.Clamp(value, Math.Min(from, to), Math.Max(from, to));
    }

    public override double Ease(double progress) => At(duration * progress);
}
