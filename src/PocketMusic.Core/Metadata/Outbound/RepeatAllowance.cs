namespace PocketMusic.Core.Metadata.Outbound;

/// <summary>
/// The time the requests of one screen may spend in all on the pauses of a service that asked to slow down. The owner looks at the
/// screen: it says that the service does not answer instead of waiting through the long pauses the background work keeps.
/// </summary>
/// <param name="total">
/// The whole time.
/// </param>
public sealed class RepeatAllowance(TimeSpan total)
{
    private readonly Lock _gate = new();
    private TimeSpan _left = total;

    /// <summary>
    /// Takes a pause out of the time that is left.
    /// </summary>
    /// <param name="pause">
    /// The pause before the next attempt.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when the pause is longer than the time that is left: the request gives up instead of waiting.
    /// </returns>
    internal bool TryTake(TimeSpan pause)
    {
        lock (_gate)
        {
            if (pause > _left)
                return false;
            _left -= pause;
            return true;
        }
    }
}
