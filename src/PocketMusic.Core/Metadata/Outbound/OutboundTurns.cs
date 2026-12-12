namespace PocketMusic.Core.Metadata.Outbound;

/// <summary>
/// The queue of the requests and the processes of each source. A request the owner waits for (a track they started to play) goes at once: it waits
/// neither for the pace of the background work nor for its requests, and one of them that already runs goes on. While it runs, the next
/// background request of the same source waits; none is lost. Everything else goes as before.
/// </summary>
internal sealed class OutboundTurns
{
    private readonly Lock _lock = new();
    private readonly Dictionary<OutboundProvider, Source> _sources = [];

    /// <summary>
    /// How many interactive requests of a source run now, for the tests.
    /// </summary>
    /// <param name="provider">
    /// The source.
    /// </param>
    /// <returns>
    /// The number.
    /// </returns>
    internal int Interactive(OutboundProvider provider)
    {
        lock (_lock)
        {
            return _sources.TryGetValue(OutboundIntent.SourceOf(provider), out var source) ? source.Interactive : 0;
        }
    }

    /// <summary>
    /// Takes the turn of an interactive request: at once. The background requests of the source wait until it is disposed.
    /// </summary>
    /// <param name="provider">
    /// The source.
    /// </param>
    /// <returns>
    /// The turn; disposing it lets the background go on.
    /// </returns>
    internal IDisposable EnterInteractive(OutboundProvider provider)
    {
        var key = OutboundIntent.SourceOf(provider);
        lock (_lock)
        {
            if (!_sources.TryGetValue(key, out var source))
                _sources[key] = source = new Source();
            if (source.Interactive++ == 0)
                source.Free = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        return new Turn(this, key);
    }

    /// <summary>
    /// Waits until no interactive request of the source runs: the turn of a background request comes after them.
    /// </summary>
    /// <param name="provider">
    /// The source.
    /// </param>
    /// <param name="token">
    /// Gives up waiting.
    /// </param>
    /// <returns>
    /// A task that completes when the background request may leave.
    /// </returns>
    internal async Task WaitForInteractiveAsync(OutboundProvider provider, CancellationToken token)
    {
        var key = OutboundIntent.SourceOf(provider);
        while (true)
        {
            Task free;
            lock (_lock)
            {
                if (!_sources.TryGetValue(key, out var source) || source.Interactive == 0)
                    return;
                free = source.Free.Task;
            }

            await free.WaitAsync(token).ConfigureAwait(false);
        }
    }

    private void Leave(OutboundProvider key)
    {
        TaskCompletionSource? free = null;
        lock (_lock)
        {
            var source = _sources[key];
            if (--source.Interactive == 0)
                free = source.Free;
        }

        free?.TrySetResult();
    }

    private sealed class Source
    {
        public int Interactive { get; set; }

        public TaskCompletionSource Free { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Turn(OutboundTurns turns, OutboundProvider key) : IDisposable
    {
        private int _left;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _left, 1) == 0)
                turns.Leave(key);
        }
    }
}
