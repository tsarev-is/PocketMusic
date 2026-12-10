namespace PocketMusic.Core.Metadata.Lrclib;

/// <summary>
/// Keeps the requests to one host apart: never two closer than the interval, counted on the moment the request is handed to the
/// transport. It sits below the outbound audit, like the pacing of MusicBrainz.
/// </summary>
public sealed class RequestSpacing : DelegatingHandler
{
    private readonly string _host;
    private readonly TimeSpan _interval;
    private readonly TimeProvider _time;
    private readonly Func<bool>? _allowed;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long? _last;

    /// <summary>
    /// Creates the handler.
    /// </summary>
    /// <param name="inner">
    /// The transport.
    /// </param>
    /// <param name="host">
    /// The host whose requests are paced.
    /// </param>
    /// <param name="interval">
    /// The shortest time between two requests.
    /// </param>
    /// <param name="time">
    /// The clock; the interval is measured on its monotonic timestamps.
    /// </param>
    /// <param name="allowed">
    /// Asked again when the wait is over, at the hand-over to the transport: a request that waited for its turn while the owner
    /// switched the service off is not sent.
    /// </param>
    public RequestSpacing(HttpMessageHandler inner, string host, TimeSpan interval, TimeProvider time, Func<bool>? allowed = null)
        : base(inner)
    {
        _allowed = allowed;
        _host = host;
        _interval = interval;
        _time = time;
    }

    /// <inheritdoc />
    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        return SendAsync(request, cancellationToken).GetAwaiter().GetResult();
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is { Host: var host } && host == _host)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_last is { } last)
                {
                    var wait = _interval - _time.GetElapsedTime(last);
                    if (wait > TimeSpan.Zero)
                    {
                        await Task.Delay(wait, _time, cancellationToken).ConfigureAwait(false);
                    }
                }

                // The outbound boundary checked the switch before the wait; the owner may have used it meanwhile. An automatic request
                // whose music started during the wait does not leave either.
                if (_allowed is not null && !_allowed())
                {
                    throw new Outbound.OutboundServiceDisabledException();
                }

                Networking.OutboundHttpClientFactory.ThrowIfHeld(request);

                _last = _time.GetTimestamp();
            }
            finally
            {
                _gate.Release();
            }
        }

        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _gate.Dispose();
        }

        base.Dispose(disposing);
    }
}
