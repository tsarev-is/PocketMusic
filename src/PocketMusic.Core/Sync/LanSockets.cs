using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PocketMusic.Core.Sync;

/// <summary>
/// The only place that opens a connection to another device of the owner. It knows no names and no addresses of the internet: only private
/// IPv4 addresses, on both ends. Everything that goes outside stays with the factory of the outbound clients and its journal.
/// </summary>
internal static class LanSockets
{
    /// <summary>
    /// The port the desktop listens on when it is free: a firewall may need a rule for it.
    /// </summary>
    public const int UsualPort = 47816;

    /// <summary>
    /// Whether an address belongs to a home network.
    /// </summary>
    /// <param name="address">
    /// The address.
    /// </param>
    /// <returns>
    /// Whether it is private; the address of the device itself counts too.
    /// </returns>
    public static bool IsLocal(IPAddress? address)
    {
        if (address?.IsIPv4MappedToIPv6 == true)
            address = address.MapToIPv4();
        if (address?.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var b = address.GetAddressBytes();
        return b[0] is 10 or 127 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 169 && b[1] == 254;
    }

    /// <summary>
    /// The addresses of this device in its networks, those of a network with a router first.
    /// </summary>
    /// <returns>
    /// At most four addresses.
    /// </returns>
    public static IReadOnlyList<IPAddress> Addresses()
    {
        try
        {
            return [.. NetworkInterface.GetAllNetworkInterfaces()
                .Where(card => card.OperationalStatus == OperationalStatus.Up && card.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
                .Select(card => card.GetIPProperties())
                .OrderByDescending(card => card.GatewayAddresses.Any(gateway => !gateway.Address.Equals(IPAddress.Any)))
                .SelectMany(card => card.UnicastAddresses.Select(address => address.Address)).Where(IsLocal).Distinct().Take(4)];
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }

    /// <summary>
    /// Connects to a device in the home network.
    /// </summary>
    /// <param name="address">
    /// Its private address.
    /// </param>
    /// <param name="port">
    /// The port.
    /// </param>
    /// <param name="token">
    /// Stops the attempt.
    /// </param>
    /// <returns>
    /// The stream; disposing of it closes the connection.
    /// </returns>
    public static async Task<Stream> ConnectAsync(IPAddress address, int port, CancellationToken token)
    {
        if (!IsLocal(address))
            throw new IOException("The address is not in the local network.");
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), token).ConfigureAwait(false);
            return new LanStream(socket);
        }
        catch (SocketException exception)
        {
            socket.Dispose();
            throw new IOException("The device does not answer.", exception);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens a socket for the short questions and answers that find a paired device in the home network.
    /// </summary>
    /// <param name="port">
    /// The port to listen on, or 0 for any and the right to ask everyone.
    /// </param>
    /// <returns>
    /// The socket.
    /// </returns>
    public static Letters Datagrams(int port)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.EnableBroadcast = port == 0;
            socket.Bind(new IPEndPoint(IPAddress.Any, port));
            return new(socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Begins to listen.
    /// </summary>
    /// <param name="ports">
    /// The ports to try, in their order; 0 is any free one.
    /// </param>
    /// <returns>
    /// The open door.
    /// </returns>
    public static Door Listen(params int[] ports)
    {
        SocketException? last = null;
        foreach (var port in ports)
        {
            var listener = new TcpListener(IPAddress.Any, port);
            try
            {
                listener.Start(4);
                return new(listener);
            }
            catch (SocketException exception)
            {
                last = exception;
                listener.Dispose();
            }
        }

        throw new IOException("No port can be listened on.", last);
    }

    // Bytes that come to a closed socket reset the connection, and the other side, about to speak, never reads the last word of this one:
    // the reason why it ends. So this side only stops to speak at first, and drops what still comes until the other one has closed too.
    private sealed class LanStream(Socket socket) : NetworkStream(socket, ownsSocket: true)
    {
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);

        private int _isClosing;

        /// <inheritdoc />
        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _isClosing, 1) == 0)
            {
                try
                {
                    Socket.Shutdown(SocketShutdown.Send);
                    using var limit = new CancellationTokenSource(Patience);
                    var dropped = new byte[16 * 1024];
                    while (await Socket.ReceiveAsync(dropped, limit.Token).ConfigureAwait(false) > 0)
                    {
                    }
                }
                catch (Exception exception) when (exception is SocketException or ObjectDisposedException or OperationCanceledException)
                {
                    // The other side is gone or does not close: nothing is left to wait for.
                }
            }

            await base.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Short packets that neither leave the home network nor come from outside of it.
    /// </summary>
    /// <param name="socket">
    /// The socket.
    /// </param>
    internal sealed class Letters(Socket socket) : IDisposable
    {
        /// <summary>
        /// Sends a packet. One for an address outside of the home network is not sent.
        /// </summary>
        /// <param name="letter">
        /// The packet.
        /// </param>
        /// <param name="to">
        /// Who gets it.
        /// </param>
        /// <param name="token">
        /// Stops it.
        /// </param>
        /// <returns>
        /// A task that ends when it is sent.
        /// </returns>
        public async Task SendAsync(byte[] letter, IPEndPoint to, CancellationToken token)
        {
            if (IsLocal(to.Address))
                await socket.SendToAsync(letter, SocketFlags.None, to, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Waits for the next packet from the home network.
        /// </summary>
        /// <param name="buffer">
        /// Takes the packet.
        /// </param>
        /// <param name="token">
        /// Stops the wait.
        /// </param>
        /// <returns>
        /// Its length and who sent it.
        /// </returns>
        public async Task<(int Length, IPEndPoint From)> ReceiveAsync(byte[] buffer, CancellationToken token)
        {
            while (true)
            {
                var got = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), token).ConfigureAwait(false);
                if (got.RemoteEndPoint is IPEndPoint from && IsLocal(from.Address))
                    return (got.ReceivedBytes, from);
            }
        }

        /// <inheritdoc/>
        public void Dispose() => socket.Dispose();
    }

    /// <summary>
    /// A port that listens.
    /// </summary>
    internal sealed class Door(TcpListener listener) : IDisposable
    {
        public int Port { get; } = ((IPEndPoint)listener.LocalEndpoint).Port;

        /// <summary>
        /// Waits for the next connection from the home network; one from anywhere else is closed at once.
        /// </summary>
        /// <param name="token">
        /// Stops the wait.
        /// </param>
        /// <returns>
        /// The stream of the connection.
        /// </returns>
        public async Task<Stream> AcceptAsync(CancellationToken token)
        {
            while (true)
            {
                Socket socket;
                try
                {
                    socket = await listener.AcceptSocketAsync(token).ConfigureAwait(false);
                }
                catch (SocketException) when (!token.IsCancellationRequested)
                {
                    // The other end gave up before it was let in.
                    await Task.Delay(100, token).ConfigureAwait(false);
                    continue;
                }

                if (IsLocal((socket.RemoteEndPoint as IPEndPoint)?.Address) && IsLocal((socket.LocalEndPoint as IPEndPoint)?.Address))
                {
                    socket.NoDelay = true;
                    return new LanStream(socket);
                }

                socket.Dispose();
            }
        }

        public void Dispose() => listener.Dispose();
    }
}
