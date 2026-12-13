using System.Net;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Sources.Bandcamp;

/// <summary>
/// One open of a Bandcamp preview stream. Disposing it cancels both the opening request and pending reads.
/// </summary>
internal sealed class BandcampPreviewStream : IDisposable
{
    private readonly BandcampClient _client;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _token;
    private readonly Lock _gate = new();
    private HttpResponseMessage? _response;
    private Stream? _stream;
    private long _remaining = -1;
    private bool _disposed;

    internal BandcampPreviewStream(BandcampClient client)
    {
        _client = client;
        _token = _lifetime.Token;
    }

    internal async Task<long> OpenAsync(string address, long position, long length)
    {
        var response = await _client.OpenMediaAsync(address, position, length > 0 ? position + length - 1 : null,
            OutboundIntent.SelectedPreview, _token).ConfigureAwait(false);
        try
        {
            if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
                return -(int)response.StatusCode;
            var content = response.Content;
            if (response.StatusCode == HttpStatusCode.PartialContent && content.Headers.ContentRange?.From != position)
                return -416;

            var body = await content.ReadAsStreamAsync(_token).ConfigureAwait(false);
            var skip = response.StatusCode == HttpStatusCode.OK ? position : 0;
            if (skip > 0)
                await SkipAsync(body, skip).ConfigureAwait(false);

            var available = content.Headers.ContentLength - skip;
            var remaining = length >= 0 ? Math.Min(length, available ?? length) : available ?? -1;
            lock (_gate)
            {
                _token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_disposed, this);
                _response = response;
                _stream = body;
                _remaining = remaining;
            }
            return remaining;
        }
        finally
        {
            if (!ReferenceEquals(response, _response))
                response.Dispose();
        }
    }

    internal async Task<int> ReadAsync(Memory<byte> buffer)
    {
        Stream? stream;
        lock (_gate)
        {
            _token.ThrowIfCancellationRequested();
            stream = _stream;
        }
        if (stream is null || _remaining == 0)
            return -1;

        var count = _remaining < 0 ? buffer.Length : (int)Math.Min(buffer.Length, _remaining);
        var read = await ReadWithTimeoutAsync(stream, buffer[..count]).ConfigureAwait(false);
        if (_remaining >= 0)
            _remaining -= read;
        return read == 0 ? -1 : read;
    }

    public void Dispose()
    {
        HttpResponseMessage? response;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            response = _response;
            _stream = null;
        }
        _lifetime.Cancel();
        response?.Dispose();
        _lifetime.Dispose();
    }

    private async Task SkipAsync(Stream stream, long position)
    {
        var buffer = new byte[16 * 1024];
        while (position > 0)
        {
            var read = await ReadWithTimeoutAsync(stream, buffer.AsMemory(0, (int)Math.Min(buffer.Length, position))).ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException();
            position -= read;
        }
    }

    private async ValueTask<int> ReadWithTimeoutAsync(Stream stream, Memory<byte> buffer)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        return await stream.ReadAsync(buffer, limit.Token).ConfigureAwait(false);
    }
}
