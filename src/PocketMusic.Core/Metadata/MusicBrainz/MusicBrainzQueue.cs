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
    private Task? _shutdown;

    // Until when MusicBrainz asked to slow down (a 503 or 429): no request of any feature is sent before. Changed under the lock.
    private DateTimeOffset _cooldownUntil;

    // The requests of open screens behind the one that runs: a pause longer than they may wait ends them at once.
    private readonly List<Item> _limited = [];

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
    /// <param name="repeat">
    /// Whether a 503 or 429 is repeated in place after its pause. An automatic request passes <see langword="false"/>: it fails at
    /// once and frees the queue, so the work behind it is not held for the pause; the pause still holds every later request.
    /// </param>
    /// <param name="repeats">
    /// The time the screen that waits for the answer gives to such pauses, its own and those of the requests before it: a pause that does
    /// not fit in it ends the request at once. <see langword="null"/> keeps every pause.
    /// </param>
    /// <returns>
    /// The answer with any status except 503 and 429; the caller disposes it.
    /// </returns>
    /// <exception cref="MetadataUnavailableException">
    /// There was no answer: no network, a time-out, a 503 of a request that is not repeated, or the repeats or their time ran out.
    /// </exception>
    public Task<HttpResponseMessage> SendAsync(Func<CancellationToken, Task<HttpResponseMessage>> send, CancellationToken cancellationToken = default, bool repeat = true,
        Outbound.RepeatAllowance? repeats = null)
    {
        lock (_gate)
        {
            if (_shutdown is not null || cancellationToken.IsCancellationRequested)
                return Task.FromCanceled<HttpResponseMessage>(cancellationToken.IsCancellationRequested ? cancellationToken : new(true));

            var item = new Item(send, cancellationToken, repeat, Outbound.OutboundIntent.CurrentAutomatic, repeats);
            if (repeats is not null)
            {
                var pause = _cooldownUntil - _time.GetUtcNow();
                if (pause > TimeSpan.Zero && !repeats.TryTake(pause))
                    return Task.FromException<HttpResponseMessage>(Busy());
                _limited.Add(item);
            }

            var result = item.WaitAsync(_stop.Token);
            _consumer ??= Task.Run(ConsumeAsync);
            if (!_items.Writer.TryWrite(item))
                item.Result.TrySetCanceled();
            return result;
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        lock (_gate)
            return new(_shutdown ??= StopAsync());
    }

    private async Task StopAsync()
    {
        _items.Writer.TryComplete();
        await _stop.CancelAsync().ConfigureAwait(false);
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

    private static MetadataUnavailableException Busy() => new("MusicBrainz asked to slow down for longer than the screen waits.");

    // MusicBrainz asked for a pause: it holds every request, and the waiting requests of open screens it is too long for end now.
    private void Pause(TimeSpan pause)
    {
        List<Item> ended;
        lock (_gate)
        {
            _cooldownUntil = _time.GetUtcNow() + pause;
            ended = _limited.Where(item => !item.Repeats!.TryTake(pause)).ToList();
            _limited.RemoveAll(ended.Contains);
        }

        foreach (var item in ended)
        {
            item.Result.TrySetException(Busy());
        }
    }

    private async Task ConsumeAsync()
    {
        try
        {
            await foreach (var item in _items.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                lock (_gate)
                {
                    _limited.Remove(item);
                }

                if (item.Result.Task.IsCompleted)
                {
                    continue;
                }

                try
                {
                    var response = await RunAsync(item).ConfigureAwait(false);
                    if (!item.Result.TrySetResult(response))
                        response.Dispose();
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
        // The consumer runs in the flow of whoever started it: each request runs as the work that asked it does.
        Outbound.OutboundIntent.CurrentAutomatic = item.Automatic;
        Background.ScheduledRun.Current = item.Scheduled;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(item.Token, _stop.Token);
        for (var attempt = 0; ; attempt++)
        {
            request.Token.ThrowIfCancellationRequested();

            // The pause MusicBrainz asked for holds every request, of whatever feature, until it is over.
            var cooldown = _cooldownUntil - _time.GetUtcNow();
            if (cooldown > TimeSpan.Zero)
            {
                await Task.Delay(cooldown, _time, request.Token).ConfigureAwait(false);
            }

            HttpResponseMessage response;
            try
            {
                using var expiry = new CancellationTokenSource(_tuning.RequestTimeout, _time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(request.Token, expiry.Token);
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
            var pause = _tuning.RetryPauses.Count == 0 ? TimeSpan.Zero : _tuning.RetryPauses[Math.Min(attempt, _tuning.RetryPauses.Count - 1)];
            Pause(pause);
            if (!item.Repeat)
            {
                _logger.LogInformation("MusicBrainz answered {Status}; the automatic request waits for a later portion.", (int)response.StatusCode);
                throw new MetadataUnavailableException("MusicBrainz answered " + (int)response.StatusCode + ".");
            }

            if (attempt >= _tuning.RetryPauses.Count)
            {
                throw new MetadataUnavailableException("MusicBrainz kept answering " + (int)response.StatusCode + ".");
            }

            if (item.Repeats?.TryTake(pause) == false)
            {
                _logger.LogInformation("MusicBrainz answered {Status}; the open screen does not wait for {Pause}.", (int)response.StatusCode, pause);
                throw Busy();
            }

            _logger.LogInformation("MusicBrainz answered {Status}; the request is repeated after {Pause}.", (int)response.StatusCode, pause);
        }
    }

    private sealed class Item(Func<CancellationToken, Task<HttpResponseMessage>> send, CancellationToken token, bool repeat, Outbound.AutomaticWork? automatic,
        Outbound.RepeatAllowance? repeats)
    {
        public Outbound.RepeatAllowance? Repeats { get; } = repeats;

        public Outbound.AutomaticWork? Automatic { get; } = automatic;

        public Background.ScheduledRun.Scope? Scheduled { get; } = Background.ScheduledRun.Current;

        public bool Repeat { get; } = repeat;

        public Func<CancellationToken, Task<HttpResponseMessage>> Send { get; } = send;

        public CancellationToken Token { get; } = token;

        public TaskCompletionSource<HttpResponseMessage> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<HttpResponseMessage> WaitAsync(CancellationToken stop)
        {
            // A cancelled caller must not wait for an earlier request or its retry pause.
            using var caller = Token.Register(() => Result.TrySetCanceled(Token));
            using var shutdown = stop.Register(() => Result.TrySetCanceled(stop));
            return await Result.Task.ConfigureAwait(false);
        }
    }
}
