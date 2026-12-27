using System.Net.Sockets;
using Android.OS;

namespace PocketMusic.Android.Worker;

/// <summary>
/// Makes a stream of one end of the pair of sockets between the app and its worker. The pair has no address: nothing outside the two
/// processes can be reached through it.
/// </summary>
internal static class WorkerSocket
{
    /// <summary>
    /// Takes the socket over from <paramref name="end"/>.
    /// </summary>
    /// <param name="end">
    /// The end of the pair; it holds nothing afterwards.
    /// </param>
    /// <returns>
    /// The stream, which closes the socket.
    /// </returns>
    public static Stream Take(ParcelFileDescriptor end) =>
        new NetworkStream(new Socket(new SafeSocketHandle(end.DetachFd(), ownsHandle: true)), ownsSocket: true);
}
