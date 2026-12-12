using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.WishlistRecheck;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Bandcamp;
using PocketMusic.Core.Sources.SoundCloud;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Sources;
using PocketMusic.Tests.Sources.Bandcamp;

namespace PocketMusic.Tests.WishlistRecheck;

/// <summary>
/// The requests of the pass where they leave: the pace of every source, the end of a shared reading with its pass, and the bytes of a
/// transfer.
/// </summary>
public sealed class RecheckTrafficTests
{
    private const string Media = "https://bandcamp.com/stream_redirect?enc=mp3-128&track_id=10101";

    [Test]
    public async Task EveryRequestWaitsForItsSource_WhoeverSendsIt()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var sent = 0;
        rig.Network.Route(_ => true, _ =>
        {
            sent++;
            return FakeWeb.JsonAnswer("{}");
        });
        var intent = await IntentAsync(rig);
        using var client = new OutboundHttpClientFactory(Boundary(rig)).CreateClient(rig.Network);
        async Task SendAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://music.youtube.com/youtubei/v1/search") { Content = new StringContent("{}") };
            request.Options.Set(OutboundHttpClientFactory.Operation, intent);
            using var response = await client.SendAsync(request);
        }

        // A turn taken ahead is the turn of the request, not one more.
        await intent.WaitForTurnAsync(OutboundProvider.YouTubeMusic, default);
        for (var i = 0; i < RecheckSources.PerMinute; i++)
            await SendAsync();
        var sixth = SendAsync();
        await Task.Delay(50);
        Assert.That((sent, sixth.IsCompleted), Is.EqualTo((5, false)));
        rig.Library.Time.Advance(TimeSpan.FromMinutes(1));
        await sixth.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.That(sent, Is.EqualTo(6));
    }

    [Test]
    public async Task TheKeyOfSoundCloudTakesTurnsToo_AndTheSearchOutlivesTheWait()
    {
        var clock = new FakeTimeProvider(RecheckRig.Night);
        await using var rig = await SoundCloudRig.CreateAsync(clock: clock);
        rig.Search("tracks", "search-tracks.json");
        var sources = new RecheckSources(new MemorySettings(), clock, NullLogger<RecheckSources>.Instance);
        var intent = new OutboundIntent(OutboundOperation.SourceSearch) { Pace = sources.PaceAsync };
        // Three turns of the minute are gone: the page and the script of the key take the last two, and the search waits.
        for (var i = 0; i < 3; i++)
            await sources.PaceAsync(OutboundProvider.SoundCloud, default);

        var search = rig.NewSearch().FindTracksAsync("burial archangel", _ => true, intent, default);
        await DownloadHarness.WaitUntilAsync(() => rig.Web.Requests.Count == 2, "the key");
        await Task.Delay(50);
        Assert.That((rig.KeyPages, rig.Api.Count), Is.EqualTo((1, 0)));
        clock.Advance(TimeSpan.FromMinutes(1));

        Assert.That(await search.WaitAsync(TimeSpan.FromSeconds(20)), Is.Not.Empty);
        Assert.That(rig.Api, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task TheReadingOfTheKeyEndsWithThePass_AndTheOwnerReadsItAnew()
    {
        await using var rig = await MetadataRig.CreateAsync();
        await using var sound = await SoundCloudRig.CreateAsync();
        sound.Search("tracks", "search-tracks.json");
        var pages = 0;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var web = new HttpMessageInvoker(sound.Web);
        var transport = new BandcampTransport(async (request, token) =>
        {
            if (request.RequestUri!.Host == "soundcloud.com" && Interlocked.Increment(ref pages) == 1)
            {
                waiting.SetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                finally
                {
                    stopped.SetResult();
                }
            }

            return await web.SendAsync(request, token);
        });
        var client = new SoundCloudClient(new OutboundHttpClientFactory(Boundary(rig)), sound.Cache, sound.Health, TimeProvider.System, NullLogger<SoundCloudClient>.Instance,
            SoundCloudRig.Fast with { RequestTimeout = TimeSpan.FromMinutes(1) }, _ => transport);
        var intent = await IntentAsync(rig);
        using var pass = new CancellationTokenSource();
        var nightly = client.GetAsync("search/tracks?q=x", intent, client.Deadline(TimeSpan.FromMinutes(1)), pass.Token);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var owner = client.GetAsync("search/tracks?q=y", new OutboundIntent(OutboundOperation.SourceSearch), client.Deadline(TimeSpan.FromMinutes(1)), default);

        pass.Cancel();

        Assert.CatchAsync<OperationCanceledException>(() => nightly);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.That(await owner.WaitAsync(TimeSpan.FromSeconds(20)), Is.Not.Empty);
        Assert.That(pages, Is.EqualTo(2));
    }

    [Test]
    public async Task ABandcampLookUpOfTheNightIsOneRequest()
    {
        await using var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Status(_ => true, HttpStatusCode.ServiceUnavailable);
        var intent = new OutboundIntent(OutboundOperation.SourceSearch) { Pace = (_, _) => Task.CompletedTask };

        Assert.ThrowsAsync<SourceSearchException>(() => fixture.Client().SearchResultsAsync("Artist One", intent, default));

        Assert.That(fixture.Web.Requests, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AResumedTransferKeepsItsPlaceThroughARedirect()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var ranges = new List<string?>();
        rig.Network.Route(_ => true, request =>
        {
            ranges.Add(request.Headers.Range?.ToString());
            return request.RequestUri!.Host == "bandcamp.com"
                ? new(HttpStatusCode.Found) { Headers = { Location = new Uri("https://t4.bcbits.com/stream/abc/mp3-128/10101?token=x") } }
                : new(HttpStatusCode.PartialContent) { Content = new ByteArrayContent([4, 5]) { Headers = { ContentRange = new ContentRangeHeaderValue(3, 4, 5) } } };
        });
        using var client = new OutboundHttpClientFactory(Boundary(rig)).CreateClient(rig.Network);
        using var request = new HttpRequestMessage(HttpMethod.Get, Media);
        request.Headers.Range = new RangeHeaderValue(3, null);
        request.Options.Set(OutboundHttpClientFactory.Operation, await IntentAsync(rig));

        using var response = await client.SendAsync(request);

        Assert.That((response.StatusCode, ranges), Is.EqualTo((HttpStatusCode.PartialContent, new List<string?> { "bytes=3-", "bytes=3-" })));
    }

    // The server answers at once, the reader of the events is slow: the transfer itself keeps the limit.
    [TestCase(false)]
    [TestCase(true)]
    public async Task AFastServerGetsNoFurtherThanTheBudget(bool declared)
    {
        await using var work = await DownloadHarness.CreateAsync();
        var fixture = new BandcampFixture(work);
        fixture.Web.Json(BandcampFixture.Release("103"), BandcampFixture.Read("release-purchase-only"));
        var body = new CountedBody(20_000_000);
        fixture.Web.Route(FakeWeb.Path("/stream_redirect"), _ =>
        {
            var content = new StreamContent(body);
            content.Headers.ContentLength = declared ? 20_000_000 : null;
            return new(HttpStatusCode.OK) { Content = content };
        });
        var client = fixture.Client();
        var release = (await client.ReleaseAsync("12", "103", "a", OutboundIntent.SelectedDownload(false), default))!;
        var track = release.Tracks.First(t => t.Available);
        var job = new DownloadJob
        {
            Id = 1, Kind = DownloadKind.Track, Source = SourceIds.Bandcamp, SourceId = track.Id, Title = track.Title,
            Link = new LinkMetadata(LinkType.Track) { BandId = "12", ReleaseId = "103" },
        };
        var folder = Directory.CreateDirectory(Path.Combine(work.Library.Root, "transfer")).FullName;
        var unit = new DownloadUnit(job, [job])
        {
            Upgrade = new UpgradeTransfer(OutboundIntent.SelectedDownload(false), new CountedBudget(() => body.Taken, 2_000_000)) { LargestFile = 2_000_000 },
        };

        await foreach (var item in new BandcampSource(client, new FakeDownloadFiles()).RunAsync(unit, folder, "bandcamp-http", default))
        {
            await Task.Delay(300);
            if (item is ItemStarted { Size: > 2_000_000 } || item is ItemProgress { BytesDone: >= 2_000_000 })
                break;
        }

        Assert.That(body.Taken, declared ? Is.Zero : Is.InRange(2_000_000, 3_000_000));
    }

    private static async Task<OutboundIntent> IntentAsync(MetadataRig rig)
    {
        await rig.Services.WishlistRecheck.SetAsync(true);
        var intent = (await rig.Services.WishlistRecheck.StartAsync(false, default, tariffFree: true))!;
        intent.Pace = new RecheckSources(new MemorySettings(), rig.Library.Time, NullLogger<RecheckSources>.Instance).PaceAsync;
        return intent;
    }

    private static OutboundBoundary Boundary(MetadataRig rig) =>
        new(rig.Journal, rig.Services, () => true, rig.Library.Log.For<OutboundBoundary>(), () => true);

    private sealed class CountedBudget(Func<long> read, long limit) : ITransferBudget
    {
        public long Remaining => Math.Max(0, limit - read());

        public Task<bool> ObserveAsync() => Task.FromResult(Remaining > 0);
    }

    private sealed class CountedBody(long length) : Stream
    {
        private long _read;

        public long Taken => Interlocked.Read(ref _read);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => Taken; set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => Take(count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromResult(Take(buffer.Length));

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int Take(int count)
        {
            var taken = (int)Math.Min(count, length - Taken);
            Interlocked.Add(ref _read, taken);
            return taken;
        }
    }
}
