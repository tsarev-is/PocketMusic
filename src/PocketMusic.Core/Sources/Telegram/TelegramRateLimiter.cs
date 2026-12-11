namespace PocketMusic.Core.Sources.Telegram;

/// <summary>
/// The shared limit of the rate of Telegram requests (careful mode): one request a second on average, a burst of up to five.
/// </summary>
internal sealed class TelegramRateLimiter(TimeProvider clock, double perSecond = 1, int burst = 5)
{
    private readonly Lock _gate = new();
    private double _tokens = burst;
    private DateTimeOffset _updated = clock.GetUtcNow();

    /// <summary>
    /// Waits for the turn of one request.
    /// </summary>
    /// <param name="token">
    /// Cancels the wait; a cancelled wait gives its turn back.
    /// </param>
    /// <returns>
    /// A task that completes when the request may be sent.
    /// </returns>
    internal async Task WaitAsync(CancellationToken token)
    {
        TimeSpan delay;
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            _tokens = Math.Min(burst, _tokens + Math.Max(0, (now - _updated).TotalSeconds) * perSecond);
            _updated = now;
            _tokens -= 1;
            delay = _tokens >= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(-_tokens / perSecond);
        }

        if (delay <= TimeSpan.Zero)
            return;
        try
        {
            await Task.Delay(delay, clock, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
                _tokens = Math.Min(burst, _tokens + 1);
            throw;
        }
    }
}
