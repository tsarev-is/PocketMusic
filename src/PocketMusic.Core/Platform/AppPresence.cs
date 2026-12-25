namespace PocketMusic.Core.Platform;

/// <summary>
/// Whether the owner has the app on the screen. Work nobody waits for gives way to it: a list that scrolls smoothly is worth more than a track that
/// is ready a little earlier.
/// </summary>
public sealed class AppPresence
{
    private volatile bool _visible;

    /// <summary>
    /// Gets whether the work nobody waits for goes on beside the app: a computer has the power for both, so neither its window nor its music holds it up.
    /// </summary>
    public bool WorksBeside { get; init; }

    /// <summary>
    /// Raised on any thread when the app came to the screen or left it.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Gets or sets whether the app is on the screen. A process the system started for a job has none.
    /// </summary>
    public bool IsVisible
    {
        get => _visible;
        set
        {
            if (_visible == value)
            {
                return;
            }

            _visible = value;
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Whether the work nobody waits for has to wait for the app.
    /// </summary>
    /// <param name="isPlaying">
    /// Whether music plays.
    /// </param>
    /// <returns>
    /// <see langword="true"/> while the owner uses the app on a device that does not do both.
    /// </returns>
    public bool HoldsWork(bool isPlaying) => !WorksBeside && (IsVisible || isPlaying);
}
