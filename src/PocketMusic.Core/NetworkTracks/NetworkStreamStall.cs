namespace PocketMusic.Core.NetworkTracks;

/// <summary>
/// The patience with one stream: from the moment nothing comes any more it has ten seconds for everything, the requests under way, another
/// address and the pauses between the attempts. The first byte ends the count.
/// </summary>
/// <param name="clock">
/// The clock.
/// </param>
public sealed class NetworkStreamStall(TimeProvider clock)
{
    private readonly Lock _lock = new();
    private long? _since;
    private bool _renewed;

    /// <summary>
    /// Nothing comes: begins to count, or goes on counting.
    /// </summary>
    /// <param name="already">
    /// How long the request that failed has waited before it was told.
    /// </param>
    /// <returns>
    /// How much of the ten seconds is left; zero when they are over.
    /// </returns>
    public TimeSpan Stalled(TimeSpan already = default)
    {
        lock (_lock)
        {
            _since ??= clock.GetTimestamp() - (long)(already.TotalSeconds * clock.TimestampFrequency);
            var left = NetworkStreamResolver.Patience - clock.GetElapsedTime(_since.Value);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    /// <summary>
    /// Whether the address may be asked for again after the source refused it.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> once, until bytes come again.
    /// </returns>
    public bool Renew()
    {
        lock (_lock)
        {
            var first = !_renewed;
            _renewed = true;
            return first;
        }
    }

    /// <summary>
    /// Bytes have come.
    /// </summary>
    public void GoesOn()
    {
        lock (_lock)
        {
            _since = null;
            _renewed = false;
        }
    }
}
