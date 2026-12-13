namespace PocketMusic.Core.Library.Health;

/// <summary>
/// Tells the report that something only it shows changed (a hidden row, a step of a batch), apart from the library changes.
/// </summary>
public sealed class HealthSignals
{
    /// <summary>
    /// Raised after such a change is committed (on any thread).
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Raises <see cref="Changed"/>.
    /// </summary>
    public void Raise() => Changed?.Invoke();
}
