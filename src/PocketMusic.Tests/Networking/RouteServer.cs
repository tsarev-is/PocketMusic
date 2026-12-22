using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace PocketMusic.Tests.Networking;

/// <summary>
/// One request a <see cref="RouteServer" /> got.
/// </summary>
/// <param name="Address">
/// The address the connection came to.
/// </param>
/// <param name="Shown">
/// The name the client showed in TLS.
/// </param>
/// <param name="Host">
/// The <c>Host</c> header without the port of the test.
/// </param>
/// <param name="Line">
/// The request line.
/// </param>
/// <param name="Range">
/// The <c>Range</c> header.
/// </param>
/// <param name="Body">
/// The body.
/// </param>
internal sealed record RouteRequest(string Address, string Shown, string Host, string Line, string? Range, string Body);

/// <summary>
/// HTTPS on two loopback addresses with one port: the address of the cover name and the address of the hosts themselves. It never leaves
/// the computer.
/// </summary>
internal sealed class RouteServer : IDisposable
{
    /// <summary>
    /// The address of the cover names.
    /// </summary>
    public const string Cover = "127.0.0.2";

    /// <summary>
    /// The address of the hosts themselves.
    /// </summary>
    public const string Own = "127.0.0.3";

    /// <summary>
    /// An address where nobody listens.
    /// </summary>
    public const string Nobody = "127.0.0.4";

    private readonly CancellationTokenSource _stop = new();
    private readonly TcpListener[] _listeners;

    /// <summary>
    /// Starts to listen.
    /// </summary>
    public RouteServer()
    {
        for (var attempt = 0; ; attempt++)
        {
            var first = new TcpListener(IPAddress.Parse(Cover), 0);
            first.Start();
            Port = ((IPEndPoint)first.LocalEndpoint).Port;
            var second = new TcpListener(IPAddress.Parse(Own), Port);
            try
            {
                second.Start();
                _listeners = [first, second];
                break;
            }
            catch (SocketException) when (attempt < 20)
            {
                first.Stop();
            }
        }

        foreach (var listener in _listeners)
            _ = AcceptAsync(listener);
    }

    /// <summary>
    /// The port of both addresses.
    /// </summary>
    public int Port { get; }

    /// <summary>
    /// The certificate for an address and the name shown there; <see langword="null" /> leaves the handshake without an answer.
    /// </summary>
    public Func<string, string, X509Certificate2?> Certificate { get; set; } = (_, _) => null;

    /// <summary>
    /// The status and the body of an answer, or the address of a redirect; the status 0 ends the connection instead.
    /// </summary>
    public Func<RouteRequest, (int Status, string Body)> Answer { get; set; } = request => (200, request.Host);

    /// <summary>
    /// The <c>Content-Range</c> header of the answers with the status 206.
    /// </summary>
    public string? ContentRange { get; set; }

    /// <summary>
    /// What an answer waits for after its request has been read.
    /// </summary>
    public Task Held { get; set; } = Task.CompletedTask;

    /// <summary>
    /// Whether a connection stays open for further requests.
    /// </summary>
    public bool KeepAlive { get; set; }

    /// <summary>
    /// The requests, in the order they came.
    /// </summary>
    public ConcurrentQueue<RouteRequest> Requests { get; } = new();

    /// <summary>
    /// The address and the shown name of every handshake that began.
    /// </summary>
    public ConcurrentQueue<(string Address, string Shown)> Handshakes { get; } = new();

    /// <inheritdoc />
    public void Dispose()
    {
        _stop.Cancel();
        foreach (var listener in _listeners)
            listener.Stop();
    }

    private async Task AcceptAsync(TcpListener listener)
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                using (client)
                {
                    try
                    {
                        await ServeAsync(client);
                    }
                    catch (Exception exception) when (exception is IOException or OperationCanceledException or System.Security.Authentication.AuthenticationException)
                    {
                        // The client went away or did not trust the certificate.
                    }
                }
            });
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        var address = ((IPEndPoint)client.Client.LocalEndPoint!).Address.ToString();
        var shown = "";
        await using var tls = new SslStream(client.GetStream());
        await tls.AuthenticateAsServerAsync(async (_, hello, _, token) =>
        {
            shown = hello.ServerName;
            Handshakes.Enqueue((address, shown));
            if (Certificate(address, shown) is not { } certificate)
            {
                await Task.Delay(Timeout.Infinite, token);
                throw new OperationCanceledException(token);
            }

            return new SslServerAuthenticationOptions { ServerCertificate = certificate, ApplicationProtocols = [SslApplicationProtocol.Http11] };
        }, null, _stop.Token);

        using var reader = new StreamReader(tls, Encoding.Latin1);
        while (await AnswerAsync(tls, reader, address, shown) && KeepAlive)
        {
        }
    }

    private async Task<bool> AnswerAsync(SslStream tls, StreamReader reader, string address, string shown)
    {
        if (await reader.ReadLineAsync(_stop.Token) is not { } line)
            return false;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadLineAsync(_stop.Token) is { Length: > 0 } header)
            headers[header[..header.IndexOf(':')]] = header[(header.IndexOf(':') + 1)..].Trim();
        var body = new char[int.Parse(headers.GetValueOrDefault("Content-Length", "0"))];
        // A read into an empty buffer would still wait for bytes.
        if (body.Length > 0)
            await reader.ReadBlockAsync(body, _stop.Token);
        var request = new RouteRequest(address, shown, headers["Host"].Replace(":" + Port, "", StringComparison.Ordinal), line,
            headers.GetValueOrDefault("Range"), new string(body));
        Requests.Enqueue(request);
        await Held.WaitAsync(_stop.Token);
        var (status, text) = Answer(request);
        if (status == 0)
            return false;
        var location = status is >= 300 and < 400 ? $"Location: {text}\r\n" : status == 206 && ContentRange is { } range ? $"Content-Range: {range}\r\n" : "";
        var connection = KeepAlive ? "keep-alive" : "close";
        await tls.WriteAsync(Encoding.Latin1.GetBytes(
            $"HTTP/1.1 {status} Status\r\n{location}Content-Length: {text.Length}\r\nConnection: {connection}\r\n\r\n{text}"), _stop.Token);
        await tls.FlushAsync(_stop.Token);
        return true;
    }
}
