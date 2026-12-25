namespace PocketMusic.Desktop.Playback;

/// <summary>
/// An open answer of a server.
/// </summary>
/// <param name="Body">
/// The bytes from the asked position on.
/// </param>
/// <param name="Length">
/// The length of the whole stream, or <c>null</c> when the server does not tell.
/// </param>
internal sealed record OpenBody(Stream Body, long? Length);

/// <summary>
/// A stream of the network the player reads from its own thread. A connection that breaks in the middle is opened once more at the
/// same place.
/// </summary>
/// <param name="open">
/// Opens the stream at a position.
/// </param>
/// <param name="seekable">
/// Whether another position can be asked for.
/// </param>
/// <param name="openLimit">
/// How long the server may take to answer; <c>null</c> is 20 seconds.
/// </param>
internal sealed class NetworkSource(Func<long, CancellationToken, Task<OpenBody>> open, bool seekable, TimeSpan? openLimit = null) : IDisposable
{
    private static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan OpenLimit = TimeSpan.FromSeconds(20);

    private readonly CancellationTokenSource _lifetime = new();
    private OpenBody? _body;
    private long _position;
    private bool _failed;

    /// <summary>
    /// The length of the whole stream, or <c>null</c> while it is unknown.
    /// </summary>
    public long? Length { get; private set; }

    /// <summary>
    /// Whether another position can be asked for.
    /// </summary>
    public bool CanSeek => seekable;

    /// <summary>
    /// Called when the server did not answer in time.
    /// </summary>
    public Action? Late { get; init; }

    /// <summary>
    /// Called when the stream is closed.
    /// </summary>
    public Action? Closed { get; set; }

    /// <summary>
    /// Called when the stream cannot be read on, unless it was cancelled: for the player that is the same as its end.
    /// </summary>
    public Action? Broken { get; set; }

    /// <summary>
    /// Frees what the opener of the stream holds.
    /// </summary>
    public Action? Ended { get; init; }

    /// <summary>
    /// Opens the stream at its beginning.
    /// </summary>
    /// <returns>
    /// Whether the server answered.
    /// </returns>
    public bool Open()
    {
        var open = Reach();
        if (!open)
            Break();
        return open;
    }

    /// <summary>
    /// Reads the next bytes.
    /// </summary>
    /// <param name="buffer">
    /// The place for them.
    /// </param>
    /// <returns>
    /// How many were read; 0 at the end, -1 after an error.
    /// </returns>
    public int Read(Span<byte> buffer)
    {
        var bytes = new byte[Math.Min(buffer.Length, 64 * 1024)];
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (_body is null && !Reach())
                break;
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                limit.CancelAfter(ReadLimit);
                var read = _body!.Body.ReadAsync(bytes, limit.Token).AsTask().GetAwaiter().GetResult();
                if (read == 0 && seekable && Length is { } length && _position < length)
                    throw new IOException("The stream ended early.");
                _position += read;
                bytes.AsSpan(0, read).CopyTo(buffer);
                return read;
            }
            catch (Exception exception) when (exception is IOException or HttpRequestException or OperationCanceledException)
            {
                Release();
                if (_lifetime.IsCancellationRequested || !seekable)
                    break;
            }
        }

        Break();
        return -1;
    }

    /// <summary>
    /// Goes on at another position.
    /// </summary>
    /// <param name="position">
    /// The position from the beginning.
    /// </param>
    /// <returns>
    /// The new position, or -1 when the stream only goes forward.
    /// </returns>
    public long Seek(long position)
    {
        if (position == _position)
            return position;
        if (!seekable || position < 0)
            return -1;
        Release();
        _position = position;
        return position;
    }

    /// <summary>
    /// Ends an opening or a read that is under way; nothing can be read after it.
    /// </summary>
    public void Cancel() => _lifetime.Cancel();

    /// <inheritdoc />
    public void Dispose()
    {
        _lifetime.Cancel();
        Release();
        Ended?.Invoke();
        Closed?.Invoke();
    }

    private void Break()
    {
        if (!_lifetime.IsCancellationRequested)
            Broken?.Invoke();
    }

    private bool Reach()
    {
        if (_failed || _lifetime.IsCancellationRequested)
            return false;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        limit.CancelAfter(openLimit ?? OpenLimit);
        var opening = Task.Run(() => open(_position, limit.Token));
        try
        {
            // The wait ends with the limit also when the opener does not listen to it.
            _body = opening.WaitAsync(limit.Token).GetAwaiter().GetResult();
            Length = _body.Length ?? Length;
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // An answer that comes after all is not needed any more.
            _ = opening.ContinueWith(static late => late.Result.Body.Dispose(), CancellationToken.None,
                TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            // The opener has written down why, unless it had no time to.
            if (limit.IsCancellationRequested && !_lifetime.IsCancellationRequested)
                Late?.Invoke();
            _failed = true;
            return false;
        }
    }

    private void Release()
    {
        _body?.Body.Dispose();
        _body = null;
    }
}
