using PocketMusic.Core.NetworkTracks;

namespace PocketMusic.Desktop.Playback;

/// <summary>
/// Finds the streams of the tracks outside the collection and asks for their bytes, for one kind of work.
/// </summary>
internal interface ITrackStreams
{
    /// <summary>
    /// Whether a request may leave now.
    /// </summary>
    bool Allowed { get; }

    /// <summary>
    /// Finds the address of a stream.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    /// <param name="refused">
    /// The address the source did not serve any more, or <c>null</c>.
    /// </param>
    /// <param name="patience">
    /// How long to wait for it.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The stream.
    /// </returns>
    /// <exception cref="NetworkStreamException">
    /// The source has no stream, or not now.
    /// </exception>
    Task<NetworkStream> FindAsync(string id, string? refused, TimeSpan patience, CancellationToken token);

    /// <summary>
    /// Asks for the bytes of a stream.
    /// </summary>
    /// <param name="stream">
    /// The stream.
    /// </param>
    /// <param name="position">
    /// The first byte.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The open answer.
    /// </returns>
    Task<OpenBody> SendAsync(NetworkStream stream, long position, CancellationToken token);

    /// <summary>
    /// The first bytes of a request have come from the source.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    void Received(string id);
}

/// <summary>
/// The streams of the player: the resolver finds them, and only requests to the hosts of the source leave.
/// </summary>
/// <param name="resolver">
/// Finds the addresses.
/// </param>
/// <param name="guard">
/// Knows the hosts, the setting and the network.
/// </param>
/// <param name="access">
/// Whether streams are allowed now.
/// </param>
/// <param name="http">
/// Sends the requests.
/// </param>
/// <param name="timeline">
/// Measures the start of a track.
/// </param>
internal sealed class NetworkTrackStreams(NetworkStreamResolver resolver, NetworkStreamGuard guard, INetworkTrackAccess access, AppStreams http,
    NetworkStartTimeline timeline) : ITrackStreams
{
    /// <inheritdoc />
    public bool Allowed => access.Refusal == NetworkTrackRefusal.None;

    /// <inheritdoc />
    public Task<NetworkStream> FindAsync(string id, string? refused, TimeSpan patience, CancellationToken token) =>
        refused is null ? resolver.GetAsync(id, patience, token) : resolver.RenewAsync(id, refused, patience, token);

    /// <inheritdoc />
    public Task<OpenBody> SendAsync(NetworkStream stream, long position, CancellationToken token) => http.OpenTrackAsync(stream, position, guard.Allows, token);

    /// <inheritdoc />
    public void Received(string id) => timeline.Mark(id, NetworkStartStage.Bytes);

    /// <summary>
    /// The streams the stock receives: its end and its conditions decide before an address is asked for and before every request leaves,
    /// and its search goes behind those of the owner.
    /// </summary>
    /// <param name="holds">
    /// Whether the conditions hold now.
    /// </param>
    /// <returns>
    /// The streams.
    /// </returns>
    public ITrackStreams ForStock(Func<bool> holds) => new Stock(this, holds);

    private sealed class Stock(NetworkTrackStreams streams, Func<bool> holds) : ITrackStreams
    {
        public bool Allowed => holds() && streams.Allowed;

        public Task<NetworkStream> FindAsync(string id, string? refused, TimeSpan patience, CancellationToken token) =>
            holds() ? streams.Ahead(id, refused, patience, token) : throw new NetworkStreamException("The conditions of the work have ended.");

        public Task<OpenBody> SendAsync(NetworkStream stream, long position, CancellationToken token) => streams.Send(stream, position, holds, token);

        // The start of a track the owner waits for is measured by the player alone.
        public void Received(string id)
        {
        }
    }

    private Task<NetworkStream> Ahead(string id, string? refused, TimeSpan patience, CancellationToken token) => resolver.AheadAsync(id, refused, patience, token);

    private Task<OpenBody> Send(NetworkStream stream, long position, Func<bool> holds, CancellationToken token) =>
        http.OpenTrackAsync(stream, position, address => holds() && guard.Allows(address), token);
}
