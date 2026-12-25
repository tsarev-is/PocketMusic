using Microsoft.Extensions.Logging;

namespace PocketMusic.Composition;

/// <summary>
/// Runs the steps of the start and the work that goes on beside the app: a step that fails is written to the log and does not hold the others,
/// and the end of the app stops them all without a word.
/// </summary>
/// <param name="logger">
/// The log.
/// </param>
/// <param name="token">
/// Ends with the app.
/// </param>
public sealed class StartSteps(ILogger logger, CancellationToken token = default)
{
    private readonly Lock _gate = new();
    private readonly List<Task> _beside = [];

    /// <summary>
    /// Ends with the app.
    /// </summary>
    public CancellationToken Token => token;

    /// <summary>
    /// The log.
    /// </summary>
    public ILogger Logger => logger;

    /// <summary>
    /// Runs one step.
    /// </summary>
    /// <param name="step">
    /// The step in the words of the log.
    /// </param>
    /// <param name="run">
    /// The step itself.
    /// </param>
    /// <returns>
    /// A task that completes with the step, or is cancelled when the app is being closed: nothing after it may begin.
    /// </returns>
    public async Task RunAsync(string step, Func<Task> run)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            await run().ConfigureAwait(false);
        }
        catch (ObjectDisposedException) when (token.IsCancellationRequested)
        {
            // The services were closed under it: what it left is settled at the next start.
            token.ThrowIfCancellationRequested();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !(exception is OperationCanceledException && token.IsCancellationRequested))
        {
            logger.LogError(exception, $"A step of the start failed: {step}.");
        }
    }

    /// <summary>
    /// Runs one step that is over at once.
    /// </summary>
    /// <param name="step">
    /// The step in the words of the log.
    /// </param>
    /// <param name="run">
    /// The step itself.
    /// </param>
    /// <returns>
    /// A task that completes with the step, or is cancelled when the app is being closed.
    /// </returns>
    public Task RunAsync(string step, Action run) => RunAsync(step, () =>
    {
        run();
        return Task.CompletedTask;
    });

    /// <summary>
    /// Begins work that goes on beside the steps after it.
    /// </summary>
    /// <param name="step">
    /// The work in the words of the log.
    /// </param>
    /// <param name="run">
    /// The work itself, which may have steps of its own.
    /// </param>
    public void Beside(string step, Func<Task> run)
    {
        // Known before it begins: the close must also wait for work that has not come to its first pause yet.
        var over = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _beside.RemoveAll(task => task.IsCompleted);
            _beside.Add(over.Task);
        }

        _ = GoAsync();

        async Task GoAsync()
        {
            try
            {
                await RunAsync(step, run).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The app is being closed.
            }
            finally
            {
                over.SetResult();
            }
        }
    }

    /// <summary>
    /// Waits for everything that was begun, also by the work itself.
    /// </summary>
    /// <returns>
    /// A task that completes when nothing goes on any more.
    /// </returns>
    public async Task WhenOverAsync()
    {
        while (true)
        {
            Task[] begun;
            lock (_gate)
                begun = [.. _beside.Where(task => !task.IsCompleted)];
            if (begun.Length == 0)
                return;
            await Task.WhenAll(begun).ConfigureAwait(false);
        }
    }
}
