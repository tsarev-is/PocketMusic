using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Networking;

/// <summary>
/// Keeps the requests that reach the network apart: never two requests to the configured host closer than the interval, counted on
/// the moment the request is handed to the transport. It sits below the outbound audit, so the time spent in the audit does not count,
/// and a request that follows a redirect to the same host is paced like any other.
/// </summary>
public sealed class HostRequestSpacing : DelegatingHandler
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
    /// <param name="interval">
    /// The shortest time between two requests.
    /// </param>
    /// <param name="time">
    /// The clock; the interval is measured on its monotonic timestamps.
    /// </param>
    /// <param name="host">
    /// The provider whose requests share this interval.
    /// </param>
    /// <param name="allowed">
    /// Asked again when the wait is over: a request that waited for its turn while the owner switched the service off is not sent.
    /// </param>
    public HostRequestSpacing(HttpMessageHandler inner, TimeSpan interval, TimeProvider time, string host, Func<bool>? allowed = null)
        : base(inner)
    {
        _host = host;
        _interval = interval;
        _time = time;
        _allowed = allowed;
    }

    /// <inheritdoc />
    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        return SendAsync(request, cancellationToken).GetAwaiter().GetResult();
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Task<HttpResponseMessage> response;
        if (request.RequestUri is { Host: var host } && (host == _host || host.EndsWith("." + _host, StringComparison.Ordinal)))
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

                if (_allowed is not null && !_allowed())
                {
                    throw new OutboundServiceDisabledException();
                }

                // An automatic request whose music started during the wait does not leave.
                OutboundHttpClientFactory.ThrowIfHeld(request);

                // Include synchronous transport work in the handoff, without holding the gate for the response.
                try
                {
                    response = base.SendAsync(request, cancellationToken);
                }
                finally
                {
                    _last = _time.GetTimestamp();
                }
            }
            finally
            {
                _gate.Release();
            }
        }
        else
        {
            response = base.SendAsync(request, cancellationToken);
        }

        return await response.ConfigureAwait(false);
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
