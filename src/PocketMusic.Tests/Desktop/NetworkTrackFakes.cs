using System.Net;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Desktop.Playback;

namespace PocketMusic.Tests.Desktop;

/// <summary>
/// A source of tracks without a network.
/// </summary>
internal sealed class FakeTrackStreams : ITrackStreams
{
    private readonly Lock _gate = new();
    private readonly List<long> _asked = [];

    /// <summary>
    /// The bytes of every track.
    /// </summary>
    internal byte[] Sound { get; set; } = Bytes(300_000);

    /// <summary>
    /// The positions the requests asked for.
    /// </summary>
    internal long[] Asked
    {
        get
        {
            lock (_gate)
                return [.. _asked];
        }
    }

    /// <summary>
    /// The addresses the source has refused, as they were told to the search.
    /// </summary>
    internal List<string> Refused { get; } = [];

    /// <summary>
    /// Changes the answer to a request: its number from 1 on and the bytes from the asked position on.
    /// </summary>
    internal Func<int, byte[], Stream>? Answer { get; set; }

    public bool Allowed { get; set; } = true;

    internal int First { get; private set; }

    public Task<NetworkStream> FindAsync(string id, string? refused, TimeSpan patience, CancellationToken token)
    {
        if (refused is not null)
            Refused.Add(refused);
        return Task.FromResult(new NetworkStream(id, $"https://source.example/{Refused.Count}", new Dictionary<string, string>(), DateTimeOffset.MaxValue));
    }

    public Task<OpenBody> SendAsync(NetworkStream stream, long position, CancellationToken token)
    {
        int number;
        lock (_gate)
        {
            _asked.Add(position);
            number = _asked.Count;
        }

        var rest = Sound[(int)position..];
        return Task.FromResult(new OpenBody(Answer?.Invoke(number, rest) ?? new MemoryStream(rest), Sound.Length));
    }

    public void Received(string id) => First++;

    /// <summary>
    /// Bytes that tell their place.
    /// </summary>
    internal static byte[] Bytes(int count)
    {
        var bytes = new byte[count];
        new Random(count).NextBytes(bytes);
        return bytes;
    }

    internal static StreamRefusedException Forbidden() => new(HttpStatusCode.Forbidden);
}

/// <summary>
/// A body that gives nothing after its bytes until it is closed.
/// </summary>
internal sealed class SilentStream(byte[] bytes) : ForwardStream
{
    private int _position;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_position >= bytes.Length)
            await Task.Delay(Timeout.Infinite, cancellationToken);
        var count = Math.Min(buffer.Length, bytes.Length - _position);
        bytes.AsMemory(_position, count).CopyTo(buffer);
        _position += count;
        return count;
    }
}
