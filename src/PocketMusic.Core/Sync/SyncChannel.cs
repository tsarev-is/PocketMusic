using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace PocketMusic.Core.Sync;

internal enum SyncFrame : byte
{
    // The other side is alive and busy.
    Beat = 1,
    Hello,
    Welcome,
    Proof,
    Accepted,
    Stop,
    Clock,
    Start,
    Base,
    List,
    Sounds,
    // The two words of a talk.
    Greeting,
    News,
    Want,
    File,
    Data,
    // The end of a list, of the wishes or of a phase.
    End,
    Finished,
    // The uids of the tracks that arrived.
    Received,
    // The guest has stored the key of the new pairing.
    Saved,
    // A remote control: what the player of the host does, what the guest wants of it, what became of that, and what the player says.
    Playing,
    Command,
    Answer,
    Message,
    // The computer takes the connection a phone has left with it, and controls the player of the phone from now on.
    Begin,
    // Over the same connection, until then: whether the player of the sender sounds.
    Sounding,
}

/// <summary>
/// A sync that ends for a reason the owner can be told.
/// </summary>
internal sealed class SyncException(SyncFailure reason, Exception? inner = null) : Exception($"The sync ended: {reason}.", inner)
{
    public SyncFailure Reason => reason;
}

/// <summary>
/// Messages over one connection. Every frame has a kind and a length with a limit; a side that is silent too long is given up.
/// </summary>
internal sealed class SyncChannel(Stream stream) : IAsyncDisposable
{
    // A part of a list, in bytes. Before the other side has proved who it is, a message is as small as a greeting.
    private const int MaxMessage = 8 * 1024 * 1024;
    private const int MaxGreeting = 8 * 1024;
    internal const int MaxData = 256 * 1024;

    internal static readonly TimeSpan BeatEvery = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(30);

    // The other side takes nothing any more.
    private static readonly TimeSpan Stuck = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly byte[] _head = new byte[5];
    private readonly CancellationTokenSource _lifetime = new();
    private Task _beating = Task.CompletedTask;
    private Task<(SyncFrame Kind, byte[] Body)>? _ahead;
    private bool _known;

    /// <summary>
    /// The other side is known now: longer messages are read, and this side tells that it is alive.
    /// </summary>
    public void Open()
    {
        _known = true;
        _beating = BeatAsync();
    }

    private async Task BeatAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(BeatEvery, _lifetime.Token).ConfigureAwait(false);
                await WriteAsync(SyncFrame.Beat, ReadOnlyMemory<byte>.Empty, _lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or SyncException or ObjectDisposedException)
        {
            // The reading side finds out by itself.
        }
    }

    public Task SendAsync<T>(SyncFrame kind, T message, JsonTypeInfo<T> type, CancellationToken token) =>
        WriteAsync(kind, JsonSerializer.SerializeToUtf8Bytes(message, type), token);

    public Task SendAsync(SyncFrame kind, CancellationToken token) => WriteAsync(kind, ReadOnlyMemory<byte>.Empty, token);

    public async Task WriteAsync(SyncFrame kind, ReadOnlyMemory<byte> body, CancellationToken token)
    {
        await _writing.WaitAsync(token).ConfigureAwait(false);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(Stuck);
        try
        {
            var head = new byte[5];
            head[0] = (byte)kind;
            BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(1), body.Length);
            await stream.WriteAsync(head, limit.Token).ConfigureAwait(false);
            if (body.Length > 0)
                await stream.WriteAsync(body, limit.Token).ConfigureAwait(false);
            await stream.FlushAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException
            || exception is OperationCanceledException && !token.IsCancellationRequested)
        {
            throw new SyncException(SyncFailure.Lost, exception);
        }
        finally
        {
            _writing.Release();
        }
    }

    /// <summary>
    /// Watches a connection on which nothing is said yet. What comes is kept for the next <see cref="ReadAsync"/>.
    /// </summary>
    /// <returns>
    /// A task that ends with the first message or with the connection.
    /// </returns>
    public Task<(SyncFrame Kind, byte[] Body)> WatchAsync()
    {
        _ahead = ReadNextAsync(_lifetime.Token);
        // Nobody may ask for its end.
        _ = _ahead.ContinueWith(static task => task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        return _ahead;
    }

    /// <summary>
    /// Reads the next message; the signs of life of a busy side are not messages.
    /// </summary>
    /// <param name="token">
    /// Stops the wait.
    /// </param>
    /// <returns>
    /// The kind and the bytes.
    /// </returns>
    public Task<(SyncFrame Kind, byte[] Body)> ReadAsync(CancellationToken token) =>
        Interlocked.Exchange(ref _ahead, null) is { } ahead ? ahead.WaitAsync(token) : ReadNextAsync(token);

    private async Task<(SyncFrame Kind, byte[] Body)> ReadNextAsync(CancellationToken token)
    {
        while (true)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(Silence);
            try
            {
                await stream.ReadExactlyAsync(_head, limit.Token).ConfigureAwait(false);
                var kind = (SyncFrame)_head[0];
                var length = BinaryPrimitives.ReadInt32BigEndian(_head.AsSpan(1));
                if (length < 0 || length > (!_known ? MaxGreeting : kind == SyncFrame.Data ? MaxData : MaxMessage))
                    throw new SyncException(_known ? SyncFailure.Unexpected : SyncFailure.Version);
                // The memory grows with what has really come, not with what the head promises.
                var body = length <= MaxData ? new byte[length] : null;
                if (body is not null)
                {
                    await stream.ReadExactlyAsync(body, limit.Token).ConfigureAwait(false);
                }
                else
                {
                    using var grown = new MemoryStream();
                    var part = new byte[MaxData];
                    while (grown.Length < length)
                    {
                        var read = await stream.ReadAsync(part.AsMemory(0, (int)Math.Min(part.Length, length - grown.Length)), limit.Token).ConfigureAwait(false);
                        if (read == 0)
                            throw new EndOfStreamException();
                        grown.Write(part, 0, read);
                        limit.CancelAfter(Silence);
                    }

                    body = grown.ToArray();
                }

                if (kind == SyncFrame.Stop)
                    throw new SyncException(Read(body, SyncJson.Default.SyncStop).Reason switch
                    {
                        SyncFailure.Cancelled => SyncFailure.CancelledThere,
                        SyncFailure.NoFolder => SyncFailure.NoFolderThere,
                        SyncFailure.None or SyncFailure.Lost => SyncFailure.Unexpected,
                        var reason => reason,
                    });
                if (kind != SyncFrame.Beat)
                    return (kind, body);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new SyncException(SyncFailure.Lost);
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                throw new SyncException(SyncFailure.Lost, exception);
            }
        }
    }

    public async Task<T> ReceiveAsync<T>(SyncFrame kind, JsonTypeInfo<T> type, CancellationToken token)
    {
        var (found, body) = await ReadAsync(token).ConfigureAwait(false);
        return found == kind ? Read(body, type) : throw new SyncException(SyncFailure.Unexpected);
    }

    public async Task ReceiveAsync(SyncFrame kind, CancellationToken token)
    {
        if ((await ReadAsync(token).ConfigureAwait(false)).Kind != kind)
            throw new SyncException(SyncFailure.Unexpected);
    }

    public static T Read<T>(byte[] body, JsonTypeInfo<T> type)
    {
        try
        {
            return JsonSerializer.Deserialize(body, type) ?? throw new SyncException(SyncFailure.Unexpected);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            throw new SyncException(SyncFailure.Unexpected, exception);
        }
    }

    /// <summary>
    /// Tells the other side why this one ends, if it still can.
    /// </summary>
    /// <param name="reason">
    /// The reason.
    /// </param>
    /// <returns>
    /// A task that ends soon in any case.
    /// </returns>
    public async Task StopAsync(SyncFailure reason)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await SendAsync(SyncFrame.Stop, new(reason), SyncJson.Default.SyncStop, limit.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is SyncException or OperationCanceledException)
        {
            // It learns it from the closed connection.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        await stream.DisposeAsync().ConfigureAwait(false);
        await _beating.ConfigureAwait(false);
    }
}
