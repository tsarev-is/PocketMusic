using PocketMusic.Core.Networking;
using System.Net;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace PocketMusic.Core.Metadata.MusicBrainz;

/// <summary>
/// The one queue of the requests to MusicBrainz for every feature of the app (enrichment, discography, artist search): one request
/// at a time in the order they came, and a 503 or 429 is repeated after a growing pause while the other requests wait. The interval
/// between two requests is kept by <see cref="HostRequestSpacing"/> at the transport, where every request and redirect passes.
/// </summary>
public sealed class MusicBrainzQueue : IAsyncDisposable
{
    private readonly MetadataTuning _tuning;
    private readonly TimeProvider _time;
    private readonly ILogger<MusicBrainzQueue> _logger;
    private readonly Channel<Item> _items = Channel.CreateUnbounded<Item>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private Task? _consumer;

    /// <summary>
    /// Creates the queue.
    /// </summary>
    /// <param name="tuning">
    /// The pauses and the time-out.
    /// </param>
    /// <param name="time">
    /// The clock.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    public MusicBrainzQueue(MetadataTuning tuning, TimeProvider time, ILogger<MusicBrainzQueue> logger)
    {
        _tuning = tuning;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Sends a request in its turn.
    /// </summary>
    /// <param name="send">
    /// Makes and sends the request; called again for every repeat.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up the request.
    /// </param>
    /// <returns>
    /// The answer with any status except 503 and 429; the caller disposes it.
    /// </returns>
    /// <exception cref="MetadataUnavailableException">
    /// There was no answer: no network, a time-out, or the repeats ran out.
    /// </exception>
    public Task<HttpResponseMessage> SendAsync(Func<CancellationToken, Task<HttpResponseMessage>> send, CancellationToken cancellationToken = default)
    {
        var item = new Item(send, cancellationToken);
        StartConsumer();
        _items.Writer.TryWrite(item);
        return item.Result.Task;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _items.Writer.TryComplete();
        if (_consumer is not null)
        {
            try
            {
                await _consumer.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The queue is stopping.
            }
        }

        _stop.Dispose();
    }

    private void StartConsumer()
    {
        lock (_gate)
        {
            _consumer ??= Task.Run(ConsumeAsync);
        }
    }

    private async Task ConsumeAsync()
    {
        try
        {
            await foreach (var item in _items.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                try
                {
                    item.Result.TrySetResult(await RunAsync(item).ConfigureAwait(false));
                }
                catch (OperationCanceledException exception)
                {
                    item.Result.TrySetCanceled(exception.CancellationToken);
                }
                catch (Exception exception)
                {
                    item.Result.TrySetException(exception);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The queue is stopping: the requests still waiting are cancelled below.
        }

        while (_items.Reader.TryRead(out var rest))
        {
            rest.Result.TrySetCanceled();
        }
    }

    private async Task<HttpResponseMessage> RunAsync(Item item)
    {
        for (var attempt = 0; ; attempt++)
        {
            item.Token.ThrowIfCancellationRequested();
            HttpResponseMessage response;
            try
            {
                using var expiry = new CancellationTokenSource(_tuning.RequestTimeout, _time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(item.Token, _stop.Token, expiry.Token);
                response = await item.Send(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!item.Token.IsCancellationRequested && !_stop.IsCancellationRequested)
            {
                throw new MetadataUnavailableException("MusicBrainz did not answer in time.");
            }
            catch (HttpRequestException exception)
            {
                throw new MetadataUnavailableException("MusicBrainz could not be reached.", exception);
            }

            if (response.StatusCode is not (HttpStatusCode.ServiceUnavailable or HttpStatusCode.TooManyRequests))
            {
                return response;
            }

            response.Dispose();
            if (attempt >= _tuning.RetryPauses.Count)
            {
                throw new MetadataUnavailableException("MusicBrainz kept answering " + (int)response.StatusCode + ".");
            }

            _logger.LogInformation("MusicBrainz answered {Status}; the request is repeated after {Pause}.", (int)response.StatusCode, _tuning.RetryPauses[attempt]);
            await Task.Delay(_tuning.RetryPauses[attempt], _time, item.Token).ConfigureAwait(false);
        }
    }

    private sealed class Item(Func<CancellationToken, Task<HttpResponseMessage>> send, CancellationToken token)
    {
        public Func<CancellationToken, Task<HttpResponseMessage>> Send { get; } = send;

        public CancellationToken Token { get; } = token;

        public TaskCompletionSource<HttpResponseMessage> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
