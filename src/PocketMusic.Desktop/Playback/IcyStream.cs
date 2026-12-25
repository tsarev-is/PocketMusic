namespace PocketMusic.Desktop.Playback;

/// <summary>
/// The sound of a station without the blocks with the names of its songs, which are handed over separately.
/// </summary>
/// <param name="source">
/// The answer of the station.
/// </param>
/// <param name="interval">
/// How many bytes of sound lie between two blocks.
/// </param>
/// <param name="onBlock">
/// Hears each block that is not empty.
/// </param>
internal sealed class IcyStream(Stream source, int interval, Action<byte[]> onBlock) : ForwardStream
{
    private readonly int _interval = interval;
    private int _left = interval;

    /// <inheritdoc />
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_left == 0)
        {
            var size = new byte[1];
            await source.ReadExactlyAsync(size, cancellationToken).ConfigureAwait(false);
            var block = new byte[size[0] * 16];
            await source.ReadExactlyAsync(block, cancellationToken).ConfigureAwait(false);
            if (block.Length > 0)
                onBlock(block);
            _left = _interval;
        }

        var read = await source.ReadAsync(buffer[..Math.Min(buffer.Length, _left)], cancellationToken).ConfigureAwait(false);
        _left -= read;
        return read;
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
            source.Dispose();
        base.Dispose(disposing);
    }
}
