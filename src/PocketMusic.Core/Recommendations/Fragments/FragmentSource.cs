using System.Net;
using System.Net.Http.Headers;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;

namespace PocketMusic.Core.Recommendations.Fragments;

/// <summary>
/// Loads what a fragment needs of a stream, and nothing more: the decoder asks for the bytes it wants, and they come over the outbound boundary under
/// the operation of the caller. They lie in a folder of the cache for as long as the fragment is decoded.
/// </summary>
/// <param name="http">
/// The outbound clients.
/// </param>
/// <param name="directories">
/// The folders of the app.
/// </param>
/// <param name="decorate">
/// Wraps the transport (a test seam).
/// </param>
public sealed class FragmentSource(OutboundHttpClientFactory http, IAppDirectories directories, Func<HttpMessageHandler, HttpMessageHandler>? decorate = null)
{
    private const int MostPlaylist = 512 * 1024;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private HttpClient? _client;

    private HttpClient Client => _client ??= decorate is null ? http.CreateClient() : http.CreateClient(decorate);

    internal string Folder => Path.Combine(directories.CacheDirectory, "discovery");

    /// <summary>
    /// Removes what an interrupted run left.
    /// </summary>
    public void Clear()
    {
        if (!Directory.Exists(Folder))
        {
            return;
        }

        // The folder stays: a run that begins at the same moment writes into it.
        foreach (var file in Directory.EnumerateFiles(Folder))
        {
            File.Delete(file);
        }
    }

    /// <summary>
    /// Opens a stream.
    /// </summary>
    /// <param name="stream">
    /// The stream with its address and headers.
    /// </param>
    /// <param name="intent">
    /// The declared operation.
    /// </param>
    /// <param name="token">
    /// Stops the loading, also while the audio is decoded.
    /// </param>
    /// <returns>
    /// The audio; dispose it to remove it from the cache.
    /// </returns>
    /// <exception cref="FragmentExpiredException">
    /// The address has to be resolved again.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// The server gives the track only as a whole, or in parts that make no fragment.
    /// </exception>
    internal async Task<FragmentMedia> OpenAsync(PreviewItem stream, OutboundIntent intent, CancellationToken token)
    {
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, Guid.NewGuid().ToString("N") + ".part");
        var request = new Request(Client, stream.Headers, intent, token);
        var address = new Uri(stream.StreamUrl);
        if (stream.Hls)
        {
            return await SegmentsAsync(request, address, path).ConfigureAwait(false);
        }

        var media = new RangedMedia(request, address, path) { DurationMs = stream.DurationMs ?? 0 };
        try
        {
            await media.OpenAsync().ConfigureAwait(false);
            return media;
        }
        catch
        {
            media.Dispose();
            throw;
        }
    }

    private static async Task<FragmentMedia> SegmentsAsync(Request request, Uri address, string path)
    {
        var playlist = await PlaylistAsync(request, address).ConfigureAwait(false);
        if (playlist.Variant is { } variant)
        {
            playlist = await PlaylistAsync(request, variant).ConfigureAwait(false);
        }

        var parts = playlist.Middle();
        if (parts.Count == 0)
        {
            throw new NotSupportedException("The parts of the stream make no fragment.");
        }

        var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Delete, 4096, FileOptions.DeleteOnClose);
        try
        {
            foreach (var part in playlist.Header is { } header ? parts.Prepend(header) : parts)
            {
                using var response = await request.SendAsync(part, null, null).ConfigureAwait(false);
                await request.CopyAsync(response, file, FragmentTuning.MostBytes - file.Length).ConfigureAwait(false);
            }

            await file.FlushAsync(request.Token).ConfigureAwait(false);
            return new FileMedia(file) { DurationMs = (long)(playlist.Seconds * 1000) };
        }
        catch
        {
            await file.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<HlsPlaylist> PlaylistAsync(Request request, Uri address)
    {
        using var response = await request.SendAsync(address, null, null).ConfigureAwait(false);
        using var text = new MemoryStream();
        await request.CopyAsync(response, text, MostPlaylist).ConfigureAwait(false);
        return HlsPlaylist.Parse(System.Text.Encoding.UTF8.GetString(text.GetBuffer(), 0, (int)text.Length), address);
    }

    /// <summary>
    /// The requests of one fragment.
    /// </summary>
    private sealed class Request(HttpClient client, IReadOnlyDictionary<string, string> headers, OutboundIntent intent, CancellationToken token)
    {
        internal CancellationToken Token => token;

        internal async Task<HttpResponseMessage> SendAsync(Uri address, long? from, long? to)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Options.Set(OutboundHttpClientFactory.Operation, intent);
            request.Options.Set(OutboundHttpClientFactory.OwnerCancellation, token);
            foreach (var (name, value) in headers)
            {
                if (name is not ("Host" or "Range" or "Cookie" or "Authorization" or "Accept-Encoding"))
                {
                    request.Headers.TryAddWithoutValidation(name, value);
                }
            }

            if (from is not null)
            {
                request.Headers.Range = new RangeHeaderValue(from, to);
            }

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(Patience);
            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("The media server did not answer.");
            }

            if (response.IsSuccessStatusCode)
            {
                return response;
            }

            using (response)
            {
                throw response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone ? new FragmentExpiredException()
                    : new HttpRequestException("The media server refused the fragment.", null, response.StatusCode);
            }
        }

        /// <summary>
        /// Copies a body, at most so many bytes of it.
        /// </summary>
        internal async Task CopyAsync(HttpResponseMessage response, Stream target, long most, bool cut = false)
        {
            await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var buffer = new byte[64 * 1024];
            while (true)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(Patience);
                int read;
                try
                {
                    read = await body.ReadAsync(buffer, limit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new TimeoutException("The media server stopped answering.");
                }

                if (read == 0)
                {
                    return;
                }

                if (read > most)
                {
                    if (!cut)
                    {
                        throw new IOException("The fragment is larger than it may be.");
                    }

                    target.Write(buffer, 0, (int)most);
                    return;
                }

                target.Write(buffer, 0, read);
                most -= read;
            }
        }
    }

    /// <summary>
    /// The joined parts of an HLS stream.
    /// </summary>
    private sealed class FileMedia : FragmentMedia
    {
        private readonly FileStream _file;

        internal FileMedia(FileStream file)
        {
            _file = file;
            IsCut = true;
        }

        public override long Length => _file.Length;

        protected override int ReadCore(long position, Span<byte> buffer) => RandomAccess.Read(_file.SafeFileHandle, buffer, position);

        public override void Dispose() => _file.Dispose();
    }

    /// <summary>
    /// A file on a media server of which only the asked for blocks are loaded.
    /// </summary>
    private sealed class RangedMedia(Request request, Uri address, string path) : FragmentMedia
    {
        private const int Block = 256 * 1024;

        // The file leaves the folder when it is closed; one a killed process left goes with FragmentSource.Clear.
        private readonly FileStream _file = new(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Delete, 1, FileOptions.DeleteOnClose);
        private readonly HashSet<long> _blocks = [];
        private readonly Lock _turn = new();
        private long _length, _loaded, _most;

        public override long Length => _length;

        internal async Task OpenAsync()
        {
            using var response = await request.SendAsync(address, 0, Block - 1).ConfigureAwait(false);

            // A server that knows no ranges sends the track from its start: its middle would cost the half before it. The body is not read.
            if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange is not { From: 0 } range)
            {
                throw new NotSupportedException("The media server gives no ranges.");
            }

            _length = range.Length ?? throw new NotSupportedException("The media server does not tell the length.");
            _most = FragmentTuning.MostBytesOf(_length, DurationMs);
            await StoreAsync(response, 0, Math.Min(Block, _length)).ConfigureAwait(false);
        }

        protected override int ReadCore(long position, Span<byte> buffer)
        {
            lock (_turn)
            {
                var block = position / Block;
                if (!_blocks.Contains(block))
                {
                    LoadAsync(block).GetAwaiter().GetResult();
                }

                var end = Math.Min(_length, (block + 1) * Block);
                return RandomAccess.Read(_file.SafeFileHandle, buffer[..(int)Math.Min(buffer.Length, end - position)], position);
            }
        }

        private async Task LoadAsync(long block)
        {
            // Whoever reads on gets two blocks with a request.
            var from = block * Block;
            var to = Math.Min(_length, from + (_blocks.Contains(block - 1) && !_blocks.Contains(block + 1) ? 2 : 1) * Block);
            if (_loaded + to - from > _most)
            {
                throw new IOException("The fragment is larger than it may be.");
            }

            using var response = await request.SendAsync(address, from, to - 1).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From != from)
            {
                throw new NotSupportedException("The media server gives no ranges.");
            }

            await StoreAsync(response, from, to - from).ConfigureAwait(false);
        }

        private async Task StoreAsync(HttpResponseMessage response, long from, long count)
        {
            _file.Position = from;
            await request.CopyAsync(response, _file, count, cut: true).ConfigureAwait(false);
            await _file.FlushAsync(request.Token).ConfigureAwait(false);
            if (_file.Position - from < count)
            {
                throw new EndOfStreamException("The media server sent less than it promised.");
            }

            _loaded += count;
            for (var block = from / Block; block * Block < from + count; block++)
            {
                if (Math.Min(_length, (block + 1) * Block) <= from + count)
                {
                    _blocks.Add(block);
                }
            }
        }

        public override void Dispose() => _file.Dispose();
    }
}
