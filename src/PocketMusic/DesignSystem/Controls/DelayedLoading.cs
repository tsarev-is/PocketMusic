namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Shows a loading placeholder only when a pending operation exceeds the display delay.
/// </summary>
public sealed class DelayedLoading(TimeProvider clock)
{
    /// <summary>
    /// Shows the skeleton after the delay and hides it when the operation finishes.
    /// </summary>
    public async Task<T> RunAsync<T>(Task<T> result, Action<bool> showSkeleton, CancellationToken token = default)
    {
        using var delay = CancellationTokenSource.CreateLinkedTokenSource(token);
        var threshold = Task.Delay(TimeSpan.FromMilliseconds(150), clock, delay.Token);
        bool shown = false;
        try
        {
            await Task.WhenAny(result, threshold);
            token.ThrowIfCancellationRequested();
            if (!result.IsCompleted) { showSkeleton(true); shown = true; }
            return await result.WaitAsync(token);
        }
        finally { delay.Cancel(); if (shown) showSkeleton(false); }
    }
}
