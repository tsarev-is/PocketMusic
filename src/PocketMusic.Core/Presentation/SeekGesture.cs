namespace PocketMusic.Core.Presentation;

/// <summary>
/// Tracks a playback preview until the user commits or cancels the gesture.
/// </summary>
public sealed class SeekGesture
{
    private double lastX, startY, secondsPerDip, duration;

    /// <summary>
    /// Indicates whether a pointer gesture owns the preview.
    /// </summary>
    public bool Active { get; private set; }

    /// <summary>
    /// Gets the preview position in seconds.
    /// </summary>
    public double Preview { get; private set; }

    /// <summary>
    /// Begins a preview at the horizontal position within the track.
    /// </summary>
    public void Start(double x, double y, double width, double seconds)
    {
        duration = Math.Max(0, seconds);
        secondsPerDip = duration / Math.Max(1, width);
        lastX = x; startY = y; Active = true;
        Preview = Math.Clamp(x * secondsPerDip, 0, duration);
    }

    /// <summary>
    /// Adjusts the preview and reports a crossing back to zero.
    /// </summary>
    public bool Move(double x, double y)
    {
        if (!Active) return false;
        double previous = Preview;
        double factor = startY - y >= 48 ? .25 : 1;
        Preview = Math.Clamp(Preview + (x - lastX) * secondsPerDip * factor, 0, duration);
        lastX = x;
        return previous > 0 && Preview == 0;
    }

    /// <summary>
    /// Returns the selected position in seconds, or null if the gesture was canceled.
    /// </summary>
    public double? Release() { bool active = Active; Cancel(); return active ? Preview : null; }

    /// <summary>
    /// Discards the preview without committing a seek.
    /// </summary>
    public void Cancel() => Active = false;
}
