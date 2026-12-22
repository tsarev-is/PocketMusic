using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace PocketMusic.Core.Networking;

public sealed partial class OutboundHttpClientFactory
{
    /// <summary>
    /// The lowest handler of the clients: it sends a request to a host of <see cref="ConnectionRoutes" /> by its route. The audit and the
    /// redirect check stand above and see the same <c>https://</c> address and the same answer. A route that does not connect, or whose
    /// server refuses the host, is followed by one ordinary attempt over the ordinary transport, which also serves every other host, so its
    /// timeouts, certificate check and errors are the usual ones. The host then keeps the ordinary way while <see cref="RouteMemory" /> has it.
    /// </summary>
    internal sealed class RoutedTransport : DelegatingHandler
    {
        // The time for the address, the TCP connection and the TLS handshake together.
        private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(10);

        private readonly HttpMessageInvoker _routes;
        private readonly RouteCounters _counters;
        private readonly RouteMemory _memory;
        private readonly Func<string, int, CancellationToken, ValueTask<Stream>> _open;
        private readonly IWebProxy? _proxy;
        private readonly X509ChainPolicy? _trust;
        private readonly TimeSpan _timeout;

        /// <summary>
        /// Puts the routes on top of the ordinary transport.
        /// </summary>
        /// <param name="ordinary">
        /// The ordinary transport.
        /// </param>
        /// <param name="counters">
        /// Counts the connections.
        /// </param>
        /// <param name="memory">
        /// The hosts whose route failed.
        /// </param>
        /// <param name="open">
        /// Opens a TCP connection to a name and a port; the tests lead it to a server of their own.
        /// </param>
        /// <param name="proxy">
        /// The system proxy; without it the one the ordinary transport uses.
        /// </param>
        /// <param name="trust">
        /// The trusted roots of the tests; without it those of the system.
        /// </param>
        /// <param name="timeout">
        /// The time for a connection by a route; ten seconds without it.
        /// </param>
        public RoutedTransport(HttpMessageHandler ordinary, RouteCounters counters, RouteMemory memory,
            Func<string, int, CancellationToken, ValueTask<Stream>>? open = null, IWebProxy? proxy = null, X509ChainPolicy? trust = null,
            TimeSpan? timeout = null) : base(ordinary)
        {
            (_counters, _memory, _open, _proxy, _trust, _timeout) = (counters, memory, open ?? OpenAsync, proxy, trust, timeout ?? ConnectionTimeout);
            var routes = Transport();
            // ConnectAsync has a limit of its own, and a request that has a proxy does not come here.
            routes.ConnectTimeout = Timeout.InfiniteTimeSpan;
            routes.UseProxy = false;
            routes.ConnectCallback = ConnectAsync;
            _routes = new HttpMessageInvoker(routes);
        }

        /// <inheritdoc />
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var address = request.RequestUri!;
            if (address.Scheme != Uri.UriSchemeHttps || ConnectionRoutes.Find(address.IdnHost) is not { } route || !IsDirect(address))
                return await base.SendAsync(request, token).ConfigureAwait(false);

            var host = address.IdnHost;
            if (_memory.Find(host) is null)
            {
                var asked = _memory.Begin();
                try
                {
                    var response = await SendByRouteAsync(request, address, token).ConfigureAwait(false);
                    if (response.StatusCode != HttpStatusCode.MisdirectedRequest)
                        return response;
                    Fail(route, host);
                    if (request.Content is not (null or ByteArrayContent or ReadOnlyMemoryContent))
                        return response;
                    response.Dispose();
                }
                catch (HttpRequestException exception) when (exception.InnerException is RouteFailedException)
                {
                    // The connection was not made, so nothing of the request has been sent or read.
                }
                catch when (token.IsCancellationRequested && _memory.IsStalled(asked))
                {
                    // Neither a connection nor an answer in all that time: the next request goes the ordinary way at once. This one may have
                    // been sent already and is not repeated.
                    Fail(route, host);
                    throw;
                }
            }

            token.ThrowIfCancellationRequested();
            var failure = _memory.Find(host);
            _counters.Add(route.Family, RouteOutcome.Ordinary);
            var began = _memory.Begin();
            try
            {
                return await base.SendAsync(request, token).ConfigureAwait(false);
            }
            catch when (failure is not null && (!token.IsCancellationRequested || _memory.IsStalled(began)))
            {
                _memory.Forget(host, failure.Value);
                throw;
            }
        }

        /// <inheritdoc />
        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _routes.Dispose();
            base.Dispose(disposing);
        }

        // TLS is already inside the stream that ConnectAsync returns, so for the time of the sending the request is one of plain HTTP to the
        // same host, port and path.
        private async Task<HttpResponseMessage> SendByRouteAsync(HttpRequestMessage request, Uri address, CancellationToken token)
        {
            var (version, policy, host) = (request.Version, request.VersionPolicy, request.Headers.Host);
            request.RequestUri = new Uri($"http://{address.IdnHost}:{address.Port}{address.PathAndQuery}");
            request.Version = HttpVersion.Version11;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
            // The port of HTTPS is the default one of the request, though not of the address it has now.
            request.Headers.Host ??= address.IsDefaultPort ? address.IdnHost : $"{address.IdnHost}:{address.Port}";
            try
            {
                return await _routes.SendAsync(request, token).ConfigureAwait(false);
            }
            finally
            {
                request.RequestUri = address;
                request.Version = version;
                request.VersionPolicy = policy;
                request.Headers.Host = host;
            }
        }

        private void Fail(ConnectionRoute route, string host)
        {
            _memory.Remember(host);
            _counters.Add(route.Family, RouteOutcome.Failed);
        }

        private bool IsDirect(Uri address)
        {
            var proxy = _proxy ?? HttpClient.DefaultProxy;
            return proxy.IsBypassed(address) || proxy.GetProxy(address) is null;
        }

        private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken token)
        {
            var (host, port) = (context.DnsEndPoint.Host, context.DnsEndPoint.Port);
            var route = ConnectionRoutes.Find(host)!;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            Stream? stream = null;
            try
            {
                limit.CancelAfter(_timeout);
                stream = await _open(route.AddressOf(host), port, limit.Token).ConfigureAwait(false);
                var secured = new SslStream(stream);
                stream = secured;
                await secured.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = route.Cover,
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                    CertificateChainPolicy = _trust,
                    RemoteCertificateValidationCallback = (_, certificate, _, errors) => RouteCertificate.IsTrusted(certificate, errors, host, route.Cover),
                }, limit.Token).ConfigureAwait(false);
                _counters.Add(route.Family, RouteOutcome.Routed);
                return secured;
            }
            catch (Exception exception)
            {
                if (stream is not null)
                    await stream.DisposeAsync().ConfigureAwait(false);
                // The connection is no longer wanted: its request has ended a few seconds ago, and judged the route by its own time.
                if (token.IsCancellationRequested)
                    throw;

                if (_memory.Find(host) is null)
                    Fail(route, host);
                throw new RouteFailedException(exception);
            }
        }

        private static async ValueTask<Stream> OpenAsync(string host, int port, CancellationToken token)
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new DnsEndPoint(host, port), token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        private sealed class RouteFailedException(Exception cause) : IOException("The connection by the route was not made.", cause);
    }
}
