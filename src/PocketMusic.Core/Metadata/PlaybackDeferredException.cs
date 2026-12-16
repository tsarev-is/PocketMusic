namespace PocketMusic.Core.Metadata;

/// <summary>
/// An automatic request was not sent because music started to play: the time of a request must not tell what is being listened to. The same holds
/// for a job of the schedule that may not go on (<see cref="Background.ScheduledRun"/>). The step that asked waits for the next portion.
/// </summary>
public sealed class PlaybackDeferredException : Exception
{
    /// <summary>
    /// Creates the exception.
    /// </summary>
    public PlaybackDeferredException()
        : base("The automatic request waits: music plays, or its job may not go on now.")
    {
    }

    /// <summary>
    /// Throws when the guard says no request may go out now.
    /// </summary>
    /// <param name="mayAsk">
    /// Tells whether an automatic request may go out; <see langword="null"/> for a request the owner asked for.
    /// </param>
    /// <exception cref="PlaybackDeferredException">
    /// Music plays.
    /// </exception>
    public static void ThrowIfHeld(Func<bool>? mayAsk)
    {
        if (mayAsk is not null && !mayAsk())
        {
            throw new PlaybackDeferredException();
        }
    }
}
