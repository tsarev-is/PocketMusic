using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace PocketMusic.Core.Sync;

/// <summary>
/// Finds a paired computer that has another address now. The question goes to everyone in the home network and holds nothing but a random
/// number and its seal: only the paired computer can tell that it is meant, and only its answer is believed. Who it really is, the
/// connection that follows proves anew.
/// </summary>
internal static class LanProbe
{
    private const int Nonce = 16;
    private const int Seal = 32;
    private static readonly byte[] Mark = "PMLINK2"u8.ToArray();
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// Answers the questions until it is stopped. Without a free port nothing is answered, and the known address has to do.
    /// </summary>
    /// <param name="port">
    /// The port to listen on.
    /// </param>
    /// <param name="door">
    /// The port the connections are taken on.
    /// </param>
    /// <param name="keys">
    /// Gives the keys of the paired devices.
    /// </param>
    /// <param name="token">
    /// Stops it.
    /// </param>
    /// <returns>
    /// A task that ends when it is stopped.
    /// </returns>
    public static async Task AnswerAsync(int port, int door, Func<IEnumerable<string>> keys, CancellationToken token)
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(IPAddress.Any, port));
            var buffer = new byte[256];
            while (true)
            {
                SocketReceiveFromResult got;
                try
                {
                    got = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), token).ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    // A longer packet than ours, or an answer that found nobody.
                    await Task.Delay(50, token).ConfigureAwait(false);
                    continue;
                }

                if (got.ReceivedBytes != Mark.Length + Nonce + Seal || !buffer.AsSpan(0, Mark.Length).SequenceEqual(Mark) || got.RemoteEndPoint is not IPEndPoint { } from
                    || !LanSockets.IsLocal(from.Address))
                    continue;
                var nonce = buffer.AsSpan(Mark.Length, Nonce).ToArray();
                var seal = buffer.AsSpan(Mark.Length + Nonce, Seal).ToArray();
                foreach (var key in keys())
                {
                    if (!CryptographicOperations.FixedTimeEquals(seal, SealOf(key, "where", nonce, 0)))
                        continue;
                    byte[] answer = [.. Mark, (byte)(door >> 8), (byte)door, .. SealOf(key, "here", nonce, door)];
                    await socket.SendToAsync(answer, SocketFlags.None, from, token).ConfigureAwait(false);
                    break;
                }
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException or SyncException)
        {
            // Stopped, or the port belongs to somebody else.
        }
    }

    /// <summary>
    /// Asks for a computer.
    /// </summary>
    /// <param name="key">
    /// The key of the pairing.
    /// </param>
    /// <param name="ports">
    /// The ports it may listen on.
    /// </param>
    /// <param name="token">
    /// Stops the search.
    /// </param>
    /// <returns>
    /// Where it is, or <c>null</c> when nobody answered.
    /// </returns>
    public static async Task<IPEndPoint?> FindAsync(string key, IReadOnlyList<int> ports, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(Patience);
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
            socket.Bind(new IPEndPoint(IPAddress.Any, 0));
            var nonce = RandomNumberGenerator.GetBytes(Nonce);
            byte[] question = [.. Mark, .. nonce, .. SealOf(key, "where", nonce, 0)];
            foreach (var target in Everyone().SelectMany(address => ports.Select(port => new IPEndPoint(address, port))))
            {
                try
                {
                    await socket.SendToAsync(question, SocketFlags.None, target, limit.Token).ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    // This network lets nobody ask everyone.
                }
            }

            var buffer = new byte[256];
            while (true)
            {
                var got = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), limit.Token).ConfigureAwait(false);
                if (got.ReceivedBytes != Mark.Length + 2 + Seal || !buffer.AsSpan(0, Mark.Length).SequenceEqual(Mark) || got.RemoteEndPoint is not IPEndPoint { } from
                    || !LanSockets.IsLocal(from.Address))
                    continue;
                var door = buffer[Mark.Length] << 8 | buffer[Mark.Length + 1];
                if (door != 0 && CryptographicOperations.FixedTimeEquals(buffer.AsSpan(Mark.Length + 2, Seal), SealOf(key, "here", nonce, door)))
                    return new(from.Address, door);
            }
        }
        catch (Exception exception) when (exception is SocketException || exception is OperationCanceledException && !token.IsCancellationRequested)
        {
            return null;
        }
    }

    // The last address of each home network this device is in.
    private static List<IPAddress> Everyone()
    {
        try
        {
            return [.. NetworkInterface.GetAllNetworkInterfaces()
                .Where(card => card.OperationalStatus == OperationalStatus.Up && card.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                .SelectMany(card => card.GetIPProperties().UnicastAddresses)
                .Where(address => LanSockets.IsLocal(address.Address) && address.PrefixLength is >= 16 and < 31)
                .Select(address =>
                {
                    var bytes = address.Address.GetAddressBytes();
                    for (var bit = address.PrefixLength; bit < 32; bit++)
                        bytes[bit / 8] |= (byte)(0x80 >> bit % 8);
                    return new IPAddress(bytes);
                }).Distinct().Take(8)];
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }

    private static byte[] SealOf(string key, string word, byte[] nonce, int door) =>
        HMACSHA256.HashData(Convert.FromHexString(key), (byte[])[.. Encoding.ASCII.GetBytes(word), .. nonce, (byte)(door >> 8), (byte)door]);
}
