using System.Net;
using System.Text.Json;
using PocketMusic.Core.Metadata.Outbound;
using static PocketMusic.Tests.Podcasts.PodcastRig;

namespace PocketMusic.Tests.Podcasts;

public sealed class PodcastSearchClientTests
{
    [Test]
    public async Task OnlyTheTypedTermAndFixedParametersReachApple()
    {
        await using var rig = await CreateAsync(search: true);
        Assert.That(await rig.Search.FindAsync("  ", default), Is.Empty);
        Assert.That(rig.Http.Calls, Is.Empty);
        var hit = (await rig.Search.FindAsync("  история & +  ", default)).Single();
        Assert.That(rig.Http.Calls.Single().AbsoluteUri, Is.EqualTo("https://itunes.apple.com/search?term=" +
            Uri.EscapeDataString("история & +") + "&media=podcast&entity=podcast&limit=25"));
        Assert.That((hit.Title, hit.Author, hit.Feed.Host), Is.EqualTo(("Nerdcast", "Nerdcast", "feeds.soundcloud.com")));
        var log = (await rig.Journal.ReadAsync()).Single();
        Assert.That((log.Operation, log.Host, log.Ok), Is.EqualTo((OutboundOperation.PodcastSearch, "itunes.apple.com", true)));
        await rig.Search.FindAsync(new string('x', 201), default);
        Assert.That(rig.Http.Calls.Last().Query, Is.EqualTo("?term=" + new string('x', 200) + "&media=podcast&entity=podcast&limit=25"));
        rig.Http.Results = "missing";
        Assert.That(await rig.Search.FindAsync("test", default), Is.Empty);
        rig.Http.Results = "empty";
        Assert.That(await rig.Search.FindAsync("test", default), Is.Empty);
    }

    [TestCase(403)]
    [TestCase(429)]
    [TestCase(503)]
    [TestCase(200)]
    public async Task NoRetryOnErrorOrOverOneMiB(int status)
    {
        await using var rig = await CreateAsync(search: true);
        rig.Http.Handler = (_, _) => Task.FromResult(Reply(status == 200 ? new byte[1024 * 1024 + 1] : [],
            "application/json", (HttpStatusCode)status));
        Assert.ThrowsAsync<InvalidDataException>(() => rig.Search.FindAsync("test", default));
        Assert.That(rig.Http.Calls.Count, Is.EqualTo(1));
    }

    [Test]
    public async Task UnreadableJson()
    {
        await using var rig = await CreateAsync(search: true);
        rig.Http.Results = "broken";
        Assert.CatchAsync<JsonException>(() => rig.Search.FindAsync("test", default));
        Assert.That(rig.Http.Calls.Count, Is.EqualTo(1));
    }

    [TestCase("timeout")]
    [TestCase("search")]
    [TestCase("all")]
    public async Task FifteenSecondsOrRevocationStopTheSearch(string cause)
    {
        await using var rig = await CreateAsync(search: true);
        await rig.Refresh.SubscribeAsync(Link);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Http.Handler = async (_, token) =>
        {
            sent.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return Reply([]);
        };
        var task = rig.Search.FindAsync("test", default);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rig.Library.Time.Advance(TimeSpan.FromSeconds(14));
        Assert.That(task.IsCompleted, Is.False);
        if (cause == "timeout")
            rig.Library.Time.Advance(TimeSpan.FromSeconds(1));
        else
            await (cause == "search" ? rig.Services.PodcastSearch : rig.Services.Podcasts).SetAsync(false);
        Assert.CatchAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.That(await rig.Store.ShowsAsync(), Has.Count.EqualTo(1));
        Assert.That(rig.Http.Calls.Count, Is.EqualTo(2));
    }
}
