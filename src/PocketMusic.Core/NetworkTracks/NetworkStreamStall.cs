namespace PocketMusic.Core.NetworkTracks;

/// <summary>
/// The patience with one stream: from the moment nothing comes any more it has a time for everything, the requests under way, another
/// address and the pauses between the attempts. Until its first bytes the address may have to be found first, so the stream has
/// <see cref="NetworkStreamResolver.FirstPatience"/>; once bytes have come, from the network or from the cache, it has
/// <see cref="NetworkStreamResolver.Patience"/>, as the owner has heard it begin. Every byte ends the count.
/// </summary>
/// <param name="clock">
/// The clock.
/// </param>
public sealed class NetworkStreamStall(TimeProvider clock)
{
    private readonly Lock _lock = new();
    private long? _since;
    private bool _renewed;
    private bool _received;

    /// <summary>
    /// Nothing comes: begins to count, or goes on counting.
    /// </summary>
    /// <param name="already">
    /// How long the request that failed has waited before it was told.
    /// </param>
    /// <returns>
    /// How much of the patience is left; zero when it is over.
    /// </returns>
    public TimeSpan Stalled(TimeSpan already = default)
    {
        lock (_lock)
        {
            _since ??= clock.GetTimestamp() - (long)(already.TotalSeconds * clock.TimestampFrequency);
            var patience = _received ? NetworkStreamResolver.Patience : NetworkStreamResolver.FirstPatience;
            var left = patience - clock.GetElapsedTime(_since.Value);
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
    /// Bytes have come, from the cache or the network: the stream has begun, although its address may not be known yet.
    /// </summary>
    public void Began()
    {
        lock (_lock)
        {
            _since = null;
            _received = true;
        }
    }

    /// <summary>
    /// Bytes have come from the network.
    /// </summary>
    public void GoesOn()
    {
        lock (_lock)
        {
            _since = null;
            _renewed = false;
            _received = true;
        }
    }
}
