namespace PocketMusic.Core.Playback;

/// <summary>
/// Shares the native player's current and prepared next file paths with storage workflows.
/// </summary>
public sealed class PlaybackFileLeases
{
    private readonly object _gate = new();
    private HashSet<string> _held = new(StringComparer.Ordinal);

    internal event Action? Released;

    internal void Update(params string?[] paths)
    {
        var next = paths.OfType<string>().ToHashSet(StringComparer.Ordinal);
        bool released;
        lock (_gate)
        {
            released = !_held.IsSubsetOf(next);
            _held = next;
        }
        if (released) Released?.Invoke();
    }

    internal void Hold(string? current, string? next)
    {
        lock (_gate)
        {
            if (current is not null) _held.Add(current);
            if (next is not null) _held.Add(next);
        }
    }

    internal bool IsHeld(string path)
    {
        lock (_gate) return _held.Contains(path);
    }

    internal bool TryRunUnleased(string path, Action action)
    {
        lock (_gate)
        {
            if (_held.Contains(path)) return false;
            action();
            return true;
        }
    }

    /// <summary>
    /// Releases the paths after the native player has been released.
    /// </summary>
    public void Clear() => Update();
}
