using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Reconciliation;

namespace PocketMusic.Core.DataSafety.Publishing;

/// <summary>
/// The queue of publications: two workers (the volume's input and output is the limit), started after the reconciliation of
/// the journal, which can be paused while a restored database takes over.
/// </summary>
public sealed class PublishQueue : IPublishRequests, IDisposable
{
    private const int Workers = 2;

    private readonly Publisher _publisher;
    private readonly Reconciler _reconciler;
    private int _disposed;
    private readonly ILogger<PublishQueue> _logger;
    private readonly Channel<Item> _channel = Channel.CreateUnbounded<Item>();
    private readonly SemaphoreSlim _slots = new(Workers, Workers);
    private readonly CancellationTokenSource _lifetime = new();

    /// <summary>
    /// Creates the queue and starts its workers; they wait for the reconciliation.
    /// </summary>
    /// <param name="publisher">
    /// The publisher.
    /// </param>
    /// <param name="reconciler">
    /// The reconciliation that must finish before the first publication starts.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    public PublishQueue(Publisher publisher, Reconciler reconciler, ILogger<PublishQueue> logger)
    {
        _publisher = publisher;
        _reconciler = reconciler;
        _logger = logger;
        for (var i = 0; i < Workers; i++)
        {
            _ = Task.Run(RunWorkerAsync);
        }
    }

    /// <inheritdoc />
    public Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken cancellationToken = default)
    {
        return Enqueue(token => _publisher.PublishAsync(request, token), cancellationToken);
    }

    /// <summary>
    /// Publishes a failed job again («Повторить»).
    /// </summary>
    /// <param name="jobId">
    /// The failed job.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the wait in the queue.
    /// </param>
    /// <returns>
    /// The result of the publication.
    /// </returns>
    public Task<PublishResult> RetryAsync(long jobId, CancellationToken cancellationToken = default)
    {
        return Enqueue(token => _publisher.RetryAsync(jobId, token), cancellationToken);
    }

    /// <summary>
    /// Waits until no publication is running and lets none start until <see cref="Resume"/>.
    /// </summary>
    /// <returns>
    /// A task that completes when the workers are idle.
    /// </returns>
    public async Task PauseAsync()
    {
        for (var i = 0; i < Workers; i++)
        {
            await _slots.WaitAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Lets publications start again after <see cref="PauseAsync"/>.
    /// </summary>
    public void Resume()
    {
        _slots.Release(Workers);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // The container disposes an instance once for every registration that returns it.
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _channel.Writer.TryComplete();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private Task<PublishResult> Enqueue(Func<CancellationToken, Task<PublishResult>> work, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<PublishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_channel.Writer.TryWrite(new Item(work, completion, cancellationToken)))
        {
            throw new ObjectDisposedException(nameof(PublishQueue));
        }

        return completion.Task;
    }

    private async Task RunWorkerAsync()
    {
        try
        {
            await _reconciler.Completion.WaitAsync(_lifetime.Token).ConfigureAwait(false);
            await foreach (var item in _channel.Reader.ReadAllAsync(_lifetime.Token).ConfigureAwait(false))
            {
                await _slots.WaitAsync(_lifetime.Token).ConfigureAwait(false);
                try
                {
                    item.Completion.TrySetResult(await item.Work(item.Token).ConfigureAwait(false));
                }
                catch (OperationCanceledException)
                {
                    item.Completion.TrySetCanceled(item.Token);
                }
                catch (Exception exception)
                {
                    _logger.LogError(exception, "A publication failed unexpectedly.");
                    item.Completion.TrySetException(exception);
                }
                finally
                {
                    _slots.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private sealed record Item(Func<CancellationToken, Task<PublishResult>> Work, TaskCompletionSource<PublishResult> Completion, CancellationToken Token);
}
