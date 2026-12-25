using System.Net;
using PocketMusic.Core.NetworkTracks;

namespace PocketMusic.Desktop.Playback;

/// <summary>
/// A track outside the collection cannot be read on: its source has no stream, or the patience with it is over.
/// </summary>
internal sealed class TrackUnavailableException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>
/// Reads the stream of one track: what is in the cache from there, everything else from the network and into the cache on its way. A
/// connection that breaks is opened again at the same place, within the patience of <see cref="NetworkStreamStall" />.
/// </summary>
/// <param name="id">
/// The stable ID.
/// </param>
/// <param name="cache">
/// The cache.
/// </param>
/// <param name="streams">
/// The addresses and the requests.
/// </param>
/// <param name="clock">
/// The clock.
/// </param>
internal sealed class NetworkTrackReader(string id, NetworkTrackCache cache, ITrackStreams streams, TimeProvider clock) : IDisposable
{
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(500);

    // A connection that gives nothing for so long is given up for another one; the patience with the stream is longer.
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(5);

    private readonly NetworkStreamStall _stall = new(clock);
    private readonly Lock _gate = new();
    private TrackFile? _file;
    private TrackFile.Incoming? _incoming;
    private OpenBody? _body;
    private CancellationTokenSource? _connection;
    private long? _length;
    private bool _silent;
    private bool _delivered;
    private bool _over;
    private bool _disposed;

    /// <summary>
    /// The place of the next byte.
    /// </summary>
    public long Position { get; set; }

    /// <summary>
    /// The length of the whole stream, or <c>null</c> before the source has told it.
    /// </summary>
    public long? Length => _length;

    /// <summary>
    /// The received parts of the track, once the reader has begun.
    /// </summary>
    public TrackFile? File => _file;

    /// <summary>
    /// Waits until the next byte can be read: it is here, or a server has answered.
    /// </summary>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// A task that completes when the stream is open.
    /// </returns>
    /// <exception cref="TrackUnavailableException">
    /// The stream cannot be had.
    /// </exception>
    public async Task OpenAsync(CancellationToken token)
    {
        while (!AtEnd && Take().From(Position) == 0 && !IsConnected)
            await ConnectAsync(token).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the next bytes.
    /// </summary>
    /// <param name="buffer">
    /// The place for them.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// How many were read; 0 at the end of the stream.
    /// </returns>
    /// <exception cref="TrackUnavailableException">
    /// The stream cannot be had any more.
    /// </exception>
    public async Task<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var file = Take();
            if (AtEnd)
                return 0;
            if (ReadKept(file, buffer.Span) is > 0 and var kept)
                return kept;
            if (!IsConnected)
            {
                Disconnect();
                if (!await file.WaitForOthersAsync(Position, clock, token).ConfigureAwait(false))
                    await ConnectAsync(token).ConfigureAwait(false);
                continue;
            }

            if (await ReceiveAsync(file, buffer, token).ConfigureAwait(false) is { } received)
                return received;
        }
    }

    /// <summary>
    /// Ends the open connection, when streams are not allowed any more: the reader goes on with what is here, and asks again when they are.
    /// </summary>
    public void Break()
    {
        lock (_gate)
            _connection?.Cancel();
    }

    /// <summary>
    /// Ends the open connection; the next read opens another one when it needs it.
    /// </summary>
    public void Disconnect()
    {
        OpenBody? body;
        lock (_gate)
        {
            (body, _body) = (_body, null);
            _connection?.Dispose();
            _connection = null;
        }

        body?.Body.Dispose();
        if (_incoming is { } incoming)
            _file!.End(incoming);
        _incoming = null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        Disconnect();
        cache.Leave(this, _file);
    }

    private bool AtEnd => _length is { } length && Position >= length;

    // The connection brings the byte that is needed next, and not one before it.
    private bool IsConnected => _body is not null && _incoming?.Position == Position;

    private TrackFile Take()
    {
        if (_file is { } known)
            return known;
        lock (_gate)
            ObjectDisposedException.ThrowIf(_disposed, this);
        var file = cache.Enter(this, id);
        lock (_gate)
        {
            // Closed while the disk was slow: nobody else would give the track back.
            if (!_disposed)
                _file = file;
        }

        if (_file is null)
        {
            cache.Leave(this, file);
            throw new ObjectDisposedException(nameof(NetworkTrackReader));
        }

        _length ??= file.Length;
        return file;
    }

    private int ReadKept(TrackFile file, Span<byte> buffer)
    {
        int read;
        try
        {
            read = file.Read(Position, buffer);
        }
        catch (IOException)
        {
            // Somebody has emptied the folder of the cache: the network has the bytes.
            Replace(file);
            return 0;
        }

        if (read == 0)
            return 0;
        Position += read;
        _delivered = true;
        _stall.Began();
        if (!IsConnected)
            Disconnect();
        return read;
    }

    // Null when the connection broke and may be opened again.
    private async Task<int?> ReceiveAsync(TrackFile file, Memory<byte> buffer, CancellationToken token)
    {
        var asked = clock.GetTimestamp();
        int read;
        try
        {
            using var limit = Limit(Silence, token);
            read = await _body!.Body.ReadAsync(buffer, limit.Token).ConfigureAwait(false);
            if (read == 0 && _length is not null)
                throw new IOException("The stream ended early.");
        }
        catch (Exception exception) when (IsBreak(exception, token))
        {
            await RestAsync(asked, exception, token).ConfigureAwait(false);
            return null;
        }

        if (read == 0)
        {
            // The source did not say how long the stream is: it ends here.
            file.Tell(Position);
            _length = Position;
            return 0;
        }

        cache.Add(file, _incoming!, buffer.Span[..read]);
        Position += read;
        _delivered = true;
        _stall.GoesOn();
        if (_silent)
        {
            _silent = false;
            streams.Received(id);
        }

        return read;
    }

    private async Task ConnectAsync(CancellationToken token)
    {
        Disconnect();
        var asked = clock.GetTimestamp();
        if (_over || _stall.Stalled() <= TimeSpan.Zero)
            throw GiveUp("The stream has stopped.", null);
        try
        {
            if (!streams.Allowed)
                throw new IOException("Streams are not allowed now.");
            var stream = await streams.FindAsync(id, null, _stall.Stalled(), token).ConfigureAwait(false);
            try
            {
                await SendAsync(stream, token).ConfigureAwait(false);
            }
            catch (StreamRefusedException refused) when (refused.Status is HttpStatusCode.Forbidden or HttpStatusCode.Gone && _stall.Renew())
            {
                // The address has expired, or belongs to another network: another one, once until bytes come.
                stream = await streams.FindAsync(id, stream.Url, _stall.Stalled(), token).ConfigureAwait(false);
                await SendAsync(stream, token).ConfigureAwait(false);
            }
        }
        catch (NetworkStreamException exception) when (streams.Allowed)
        {
            throw GiveUp("The source gives no stream.", exception);
        }
        catch (Exception exception) when (exception is NetworkStreamException || IsBreak(exception, token))
        {
            // The network may come back within the patience.
            await RestAsync(asked, exception, token).ConfigureAwait(false);
        }
    }

    private async Task SendAsync(NetworkStream stream, CancellationToken token)
    {
        OpenBody body;
        using (var limit = Limit(Silence * 2, token))
            body = await streams.SendAsync(stream, Position, limit.Token).ConfigureAwait(false);
        try
        {
            var file = Take();
            if (body.Length is { } length)
            {
                if ((_length ?? file.Length) is { } known && known != length)
                {
                    // The source gives another file now: the bytes of two files make no track.
                    Replace(file);
                    _length = null;
                    if (_delivered)
                        throw GiveUp("The stream is another one now.", null);
                    file = Take();
                }

                file.Tell(length);
                _length = length;
            }

            _incoming = file.Begin(Position);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _body = body;
                _connection = new();
            }

            _silent = true;
            // Streams may have been forbidden before the connection could be ended.
            if (!streams.Allowed)
                throw new IOException("Streams are not allowed any more.");
        }
        catch
        {
            await body.Body.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    // The track leaves the cache and begins anew there.
    private void Replace(TrackFile file)
    {
        Disconnect();
        cache.Remove(file);
        cache.Leave(this, file);
        _file = null;
    }

    private bool IsBreak(Exception exception, CancellationToken token) =>
        exception is not TrackUnavailableException && (exception is IOException or HttpRequestException || exception is OperationCanceledException && !token.IsCancellationRequested);

    private async Task RestAsync(long asked, Exception exception, CancellationToken token)
    {
        Disconnect();
        if (_stall.Stalled(clock.GetElapsedTime(asked)) <= Pause)
            throw GiveUp("The stream has stopped.", exception);
        await Task.Delay(Pause, clock, token).ConfigureAwait(false);
    }

    private TrackUnavailableException GiveUp(string reason, Exception? exception)
    {
        _over = true;
        return new(reason, exception);
    }

    private Limited Limit(TimeSpan most, CancellationToken token)
    {
        var left = _stall.Stalled();
        lock (_gate)
            return new(left < most ? left : most, clock, token, _connection?.Token ?? CancellationToken.None);
    }

    // The timer of a linked source goes by the clock of the system: this one goes by the clock of the reader.
    private sealed class Limited : IDisposable
    {
        private readonly CancellationTokenSource _late;
        private readonly CancellationTokenSource _any;

        public Limited(TimeSpan most, TimeProvider clock, CancellationToken token, CancellationToken connection)
        {
            _late = new(most > TimeSpan.Zero ? most : TimeSpan.Zero, clock);
            _any = CancellationTokenSource.CreateLinkedTokenSource(_late.Token, token, connection);
        }

        public CancellationToken Token => _any.Token;

        public void Dispose()
        {
            _any.Dispose();
            _late.Dispose();
        }
    }
}
