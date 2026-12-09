namespace PocketMusic.Core.Lyrics;

/// <summary>
/// Whether the synchronized lyrics follow the current line or the owner scrolls them: a manual scroll stops following, the chip
/// «Вернуться» or three seconds without touches resume it.
/// </summary>
public sealed class LyricsFollowState : IDisposable
{
    /// <summary>
    /// How long the lyrics stay where the owner left them.
    /// </summary>
    public static readonly TimeSpan ResumeAfter = TimeSpan.FromSeconds(3);

    private readonly TimeProvider clock;
    private ITimer? timer;
    private long generation;

    /// <summary>
    /// Creates the state, following.
    /// </summary>
    /// <param name="clock">
    /// Time source of the three seconds.
    /// </param>
    public LyricsFollowState(TimeProvider clock)
    {
        this.clock = clock;
    }

    /// <summary>
    /// Gets whether the lyrics follow the current line.
    /// </summary>
    public bool IsFollowing { get; private set; } = true;

    /// <summary>
    /// Raised on the timer thread or the caller's thread when <see cref="IsFollowing"/> changes.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// The owner scrolled or touched the lyrics: following stops and the three seconds start again.
    /// </summary>
    public void Touched()
    {
        var version = Interlocked.Increment(ref generation);
        timer?.Dispose();
        timer = clock.CreateTimer(_ => Resume(version), null, ResumeAfter, Timeout.InfiniteTimeSpan);
        Set(false);
    }

    /// <summary>
    /// A finger is on the lyrics: following stops and stays stopped however long the finger stays; the three seconds start when
    /// it lifts (<see cref="Touched"/>).
    /// </summary>
    public void Held()
    {
        Interlocked.Increment(ref generation);
        timer?.Dispose();
        timer = null;
        Set(false);
    }

    /// <summary>
    /// The chip «Вернуться»: following resumes at once.
    /// </summary>
    public void Return()
    {
        Interlocked.Increment(ref generation);
        timer?.Dispose();
        timer = null;
        Set(true);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Interlocked.Increment(ref generation);
        timer?.Dispose();
    }

    private void Resume(long version)
    {
        if (Interlocked.Read(ref generation) == version)
        {
            Set(true);
        }
    }

    private void Set(bool following)
    {
        if (IsFollowing == following)
        {
            return;
        }

        IsFollowing = following;
        Changed?.Invoke();
    }
}
