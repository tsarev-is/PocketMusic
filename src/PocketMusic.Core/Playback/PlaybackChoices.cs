namespace PocketMusic.Core.Playback;

/// <summary>
/// Numbers what the owner starts, in the order of the presses: a queue, another entry of it, a station, an episode, a preview. The stream of
/// a preview is found first, and a list is read first; by then the owner may have chosen something else. The queue going on by itself is not a choice.
/// </summary>
public sealed class PlaybackChoices
{
    private long _last;

    /// <summary>
    /// Raised after a number was taken, on the thread that took it: whatever was chosen before is no longer waited for.
    /// </summary>
    public event Action? Taken;

    /// <summary>
    /// Takes the next number.
    /// </summary>
    /// <returns>
    /// The number of the choice.
    /// </returns>
    public long Take()
    {
        var number = Interlocked.Increment(ref _last);
        Taken?.Invoke();
        return number;
    }

    /// <summary>
    /// Whether nothing was chosen after this.
    /// </summary>
    /// <param name="number">
    /// The number of a choice.
    /// </param>
    /// <returns>
    /// <see langword="false" /> when the owner has started something else since.
    /// </returns>
    public bool IsLast(long number) => Interlocked.Read(ref _last) == number;

    /// <summary>
    /// Whether something was chosen after a selection that arrives now: it then changes nothing.
    /// </summary>
    /// <param name="number">
    /// The number of its press, or <see langword="null" /> when it was sent at the press.
    /// </param>
    /// <returns>
    /// <see langword="true" /> when it comes too late.
    /// </returns>
    public bool IsLate(long? number) => number is { } choice && !IsLast(choice);
}
