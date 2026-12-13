namespace PocketMusic.Core.Platform;

/// <summary>
/// One turn at the network for the work the app starts by itself. The traffic of an upgrade step is counted for the whole app, so batches of
/// enrichment and covers wait for the end of the step and the step waits for the item they are at. Work the owner asked for never waits here.
/// </summary>
public sealed class BackgroundNetwork
{
    private readonly SemaphoreSlim _turn = new(1, 1);

    /// <summary>
    /// Waits for the turn.
    /// </summary>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The turn; disposing it lets the next one go.
    /// </returns>
    public async Task<IDisposable> EnterAsync(CancellationToken token)
    {
        await _turn.WaitAsync(token).ConfigureAwait(false);
        return new Turn(_turn);
    }

    private sealed class Turn(SemaphoreSlim turn) : IDisposable
    {
        private SemaphoreSlim? _turn = turn;

        public void Dispose() => Interlocked.Exchange(ref _turn, null)?.Release();
    }
}
