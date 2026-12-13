using System.Net;
using System.Net.Http.Headers;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Sources.Bandcamp;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Sources.Bandcamp;

public sealed class BandcampPreviewStreamTests
{
    private const string StreamUrl = "https://bandcamp.com/stream_redirect?enc=mp3-128&track_id=10101";

    [TestCase(403, PlaybackIssue.StreamExpired)]
    [TestCase(410, PlaybackIssue.StreamExpired)]
    [TestCase(402, PlaybackIssue.StreamRestricted)]
    [TestCase(429, PlaybackIssue.StreamRestricted)]
    [TestCase(500, PlaybackIssue.DecodeFailed)]
    public async Task PreviewHttpFailuresKeepTheStatusForThePlayer(int code, PlaybackIssue issue)
    {
        await using var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Status(FakeWeb.Path("/stream_redirect"), (HttpStatusCode)code);
        using var stream = new BandcampPreviewStream(fixture.Client());

        var result = await stream.OpenAsync(StreamUrl, 0, -1);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(-code));
            Assert.That(PreviewStreamPolicy.BandcampHttpFailure((int)-result), Is.EqualTo(issue));
        });
    }

    [Test]
    public async Task PreviewRespectsRangeAcrossRedirectAndRecordsPreviewInsteadOfDownload()
    {
        await using var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        RangeHeaderValue? range = null;
        fixture.Web.Route(FakeWeb.Path("/stream_redirect"), _ => new(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri("https://t4.bcbits.com/stream/abc/mp3-128/10101") },
        });
        fixture.Web.Route(FakeWeb.Path("/stream/abc/mp3-128/10101"), request =>
        {
            range = request.Headers.Range;
            return new(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent([4, 5]) { Headers = { ContentRange = new ContentRangeHeaderValue(3, 4, 20) } },
            };
        });
        using var stream = new BandcampPreviewStream(fixture.Client());
        var buffer = new byte[8];

        var length = await stream.OpenAsync(StreamUrl, 3, 2);
        var read = await stream.ReadAsync(buffer);
        var end = await stream.ReadAsync(buffer);
        var entry = (await fixture.Journal.ReadAsync()).Single();

        Assert.Multiple(() =>
        {
            Assert.That(length, Is.EqualTo(2));
            Assert.That(read, Is.EqualTo(2));
            Assert.That(end, Is.EqualTo(-1));
            Assert.That(buffer[..read], Is.EqualTo(new byte[] { 4, 5 }));
            Assert.That(range?.ToString(), Is.EqualTo("bytes=3-4"));
            Assert.That(entry.Operation, Is.EqualTo(OutboundOperation.Preview));
            Assert.That(entry.Ok, Is.True);
        });
    }

    [Test]
    public async Task CloseCancelsAPendingOpen()
    {
        await using var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var transport = new BandcampTransport(async (_, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException();
        });
        using var stream = new BandcampPreviewStream(fixture.Client(transport));

        var opening = stream.OpenAsync(StreamUrl, 0, -1);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stream.Dispose();

        Assert.CatchAsync<OperationCanceledException>(() => opening.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Test]
    public async Task CloseCancelsAPendingRead()
    {
        await using var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        var input = new BlockingStream();
        fixture.Web.Route(FakeWeb.Path("/stream_redirect"), _ => new(HttpStatusCode.OK)
        {
            Content = new StreamContent(input) { Headers = { ContentLength = 16 } },
        });
        using var stream = new BandcampPreviewStream(fixture.Client());
        await stream.OpenAsync(StreamUrl, 0, -1);

        var reading = stream.ReadAsync(new byte[8]);
        await input.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stream.Dispose();

        Assert.CatchAsync<OperationCanceledException>(() => reading.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private sealed class BlockingStream : MemoryStream
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
