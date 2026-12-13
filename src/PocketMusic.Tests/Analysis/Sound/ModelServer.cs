using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Analysis.Sound;

/// <summary>
/// A set of three small files under addresses of its own, the servers that have them, and the installer that takes them through the outbound boundary.
/// </summary>
internal sealed class ModelServer : HttpMessageHandler
{
    private readonly string _storage;
    private readonly TempLibrary _library;
    private readonly Dictionary<string, byte[]> _files = [];

    internal ModelServer(TempLibrary library, string id = "test-1")
    {
        _library = library;
        Journal = new OutboundJournal(library.Writer, library.Time);
        Root = Path.Combine(library.Root, "models");
        var random = new Random(id.Length);
        SoundModelFile File(SoundModelFile pinned, int size)
        {
            var bytes = new byte[size];
            random.NextBytes(bytes);
            var source = new Uri($"https://{pinned.Source.Host}/{id}/{pinned.Name}");
            _files[source.AbsoluteUri] = bytes;
            return pinned with { Source = source, Size = size, Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)) };
        }
        Spec = new(id, [SpectrogramRecipe.MusiCnn], 4,
            [File(DiscogsEffNet.Spec.Files[0], 300_000), File(DiscogsEffNet.Spec.Files[1], 200_000), File(DiscogsEffNet.Spec.Files[^1], 100_000)],
            // A second at the start and one in the middle of every track.
            (_, frames) => [(0, 63), (frames / 2, 63)]);
        _storage = "https://us.aws.cdn.hf.co/xet/" + id;
        _files[_storage] = _files[Spec.Files[^1].Source.AbsoluteUri];
    }

    internal SoundModelSpec Spec { get; }

    internal string Root { get; }

    internal OutboundJournal Journal { get; }

    internal FakeNetwork Network { get; } = new();

    internal long FreeSpace { get; set; } = 10_000_000_000;

    /// <summary>
    /// Every request that reached a server: the host and the start of the asked part.
    /// </summary>
    internal List<(string Host, long? From)> Requests { get; } = [];

    internal HttpStatusCode? Refuses { get; set; }

    /// <summary>
    /// The number of the only file <see cref="Refuses"/> is about.
    /// </summary>
    internal int? RefusesFile { get; set; }

    internal bool Unreachable { get; set; }

    /// <summary>
    /// Breaks the connection after this many bytes of a file.
    /// </summary>
    internal int? BreaksAfter { get; set; }

    /// <summary>
    /// Stops sending after this many bytes and waits.
    /// </summary>
    internal int? HangsAfter { get; set; }

    internal TaskCompletionSource Hanging { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal bool IgnoresRanges { get; set; }

    /// <summary>
    /// The number of the file the server has other bytes for.
    /// </summary>
    internal int? Changed { get; set; }

    internal string PathOf(int file, string suffix = "") => Path.Combine(Root, Spec.Id, Spec.Files[file].Name + suffix);

    /// <summary>
    /// The installer of an app.
    /// </summary>
    /// <param name="mayDownload">
    /// Whether the build offers the download.
    /// </param>
    /// <param name="pinned">
    /// The set whose addresses the app allows, when it is another one.
    /// </param>
    internal SoundModelInstaller Installer(bool mayDownload = true, SoundModelSpec? pinned = null)
    {
        var boundary = new OutboundBoundary(Journal, new ExternalServices(new MemorySettings(), _library.Writer), () => false, _library.Log.For<OutboundBoundary>());
        return new(Spec, Root, new OutboundHttpClientFactory(boundary, new Pinned(pinned ?? Spec)).CreateClient(this), _ => FreeSpace, Network, _library.Time,
            _library.Log.For<SoundModelInstaller>(), mayDownload);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var from = request.Headers.Range?.Ranges.Single().From;
        lock (Requests) Requests.Add((request.RequestUri!.Host, from));
        if (Unreachable) throw new HttpRequestException(HttpRequestError.ConnectionError, "unreachable");
        if (Refuses is { } status && (RefusesFile is not { } refused || request.RequestUri == Spec.Files[refused].Source)) return Task.FromResult(new HttpResponseMessage(status));
        if (request.RequestUri.Host == "huggingface.co")
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new(_storage) } });

        var bytes = _files[request.RequestUri.AbsoluteUri];
        if (Changed is { } changed && bytes == _files[Spec.Files[changed].Source.AbsoluteUri]) bytes = [.. bytes.Select(b => (byte)~b)];
        var start = IgnoresRanges ? 0 : (int)(from ?? 0);
        var content = new StreamContent(new Body(this, bytes[start..]));
        content.Headers.ContentLength = bytes.Length - start;
        if (start > 0) content.Headers.ContentRange = new ContentRangeHeaderValue(start, bytes.Length - 1, bytes.Length);
        return Task.FromResult(new HttpResponseMessage(start > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = content });
    }

    private sealed record Pinned(SoundModelSpec Spec) : IEmbeddingModel
    {
        public IEmbeddingSession Open(string directory) => throw new NotSupportedException();
    }

    private sealed class Body(ModelServer server, byte[] bytes) : Stream
    {
        private int _position;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (server.BreaksAfter is { } limit && _position >= limit) throw new IOException("The connection was reset.");
            if (server.HangsAfter is { } pause && _position >= pause)
            {
                server.Hanging.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            var count = Math.Min(Math.Min(buffer.Length, 10_000), bytes.Length - _position);
            bytes.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
