namespace PocketMusic.Core.Library.Scanning;

/// <summary>
/// Serializes a scan's file listing and indexing with replacements that preserve the existing catalogue entry.
/// </summary>
public sealed class CollectionScanGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal async Task<T> RunAsync<T>(Func<Task<T>> work, CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await work().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }
}
