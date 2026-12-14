using System.Diagnostics;
using Avalonia.Threading;

namespace PocketMusic.DesignSystem;

/// <summary>
/// Knows whether a list moves now, under the finger or by its own speed. What only refreshes the screen waits until it stands still: a
/// download reports its progress several times a second, and a report in the middle of a fling costs a frame.
/// </summary>
internal sealed class ScrollActivity
{
    private static readonly TimeSpan Rest = TimeSpan.FromMilliseconds(150);

    private readonly Dictionary<object, Action> _waiting = [];
    private DispatcherTimer? _timer;
    private long _moved;

    /// <summary>
    /// Whether a list moved a moment ago.
    /// </summary>
    internal bool IsActive => _moved != 0 && Stopwatch.GetElapsedTime(_moved) < Rest;

    /// <summary>
    /// A list moved by some distance.
    /// </summary>
    internal void Moved() => _moved = Stopwatch.GetTimestamp();

    /// <summary>
    /// Runs an update now, or as soon as the lists stand still. Called on the UI thread.
    /// </summary>
    /// <param name="key">
    /// Names the update: only the latest one of a key is kept.
    /// </param>
    /// <param name="update">
    /// The update. It checks itself whether it is still wanted.
    /// </param>
    internal void AtRest(object key, Action update)
    {
        if (!IsActive)
        {
            _waiting.Remove(key);
            update();
            return;
        }

        _waiting[key] = update;
        if (_timer is null)
        {
            _timer = new DispatcherTimer { Interval = Rest };
            _timer.Tick += (_, _) => Continue();
        }

        _timer.Start();
    }

    private void Continue()
    {
        if (IsActive)
        {
            return;
        }

        _timer!.Stop();
        var updates = _waiting.Values.ToArray();
        _waiting.Clear();
        foreach (var update in updates)
        {
            update();
        }
    }
}
