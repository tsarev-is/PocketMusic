namespace PocketMusic.Core.Presentation;

/// <summary>
/// Models the displacement and velocity of a settling gesture in device-independent units.
/// </summary>
public readonly record struct Spring(double Position, double Velocity)
{
    /// <summary>
    /// Advances the spring toward its target by the given time step in seconds.
    /// </summary>
    public Spring Step(double target, double seconds)
    {
        // Integrate in bounded steps even after a slow frame.
        var (x, v) = this;
        for (double left = Math.Clamp(seconds, 0, 1); left > 0;)
        {
            double dt = Math.Min(1d / 120, left);
            v += (400 * (target - x) - 2 * .85 * 20 * v) * dt;
            x += v * dt;
            left -= dt;
        }
        return new(x, v);
    }

    /// <summary>
    /// Decides gesture completion from displacement and release velocity.
    /// </summary>
    public static bool Complete(double fraction, double velocity) =>
        Math.Abs(velocity) > 1000 ? velocity > 0 : fraction >= .5;
}
