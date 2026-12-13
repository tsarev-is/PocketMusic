namespace PocketMusic.Core.Platform;

/// <summary>
/// Whether the owner has the app on the screen. Work nobody waits for gives way to it: a list that scrolls smoothly is worth more than a track that
/// is ready a little earlier.
/// </summary>
public sealed class AppPresence
{
    private volatile bool _visible;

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
}
