using System.Net;
using System.Text.Json;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Podcasts;
using PocketMusic.Core.Sources;
using static PocketMusic.Tests.Podcasts.PodcastRig;

namespace PocketMusic.Tests.Podcasts;

/// <summary>
/// Channels and playlists of YouTube among the podcasts: subscribing, new and older videos, the audio.
/// </summary>
public sealed class PodcastVideoTests
{
    [TestCase("https://www.youtube.com/@space", VideoLinkKind.Page, "https://www.youtube.com/@space")]
    [TestCase("https://m.youtube.com/@space/videos?si=x", VideoLinkKind.Page, "https://www.youtube.com/@space")]
    [TestCase("@space", VideoLinkKind.Page, "https://www.youtube.com/@space")]
    [TestCase("https://www.youtube.com/c/Space", VideoLinkKind.Page, "https://www.youtube.com/c/Space")]
    [TestCase("https://www.youtube.com/user/Space", VideoLinkKind.Page, "https://www.youtube.com/user/Space")]
    [TestCase("https://www.youtube.com/channel/" + FakeTube.Channel + "/streams", VideoLinkKind.Channel, FakeTube.Channel)]
    [TestCase(FakeTube.Feed, VideoLinkKind.Channel, FakeTube.Channel)]
    [TestCase("https://www.youtube.com/feeds/videos.xml/?channel_id=" + FakeTube.Channel, VideoLinkKind.Channel, FakeTube.Channel)]
    [TestCase("https://www.youtube.com/feeds/videos.xml/?channel_id=nobody", null, null)]
    [TestCase("https://www.youtube.com/feeds/videos.xml?user=Space", VideoLinkKind.Page, "https://www.youtube.com/user/Space")]
    [TestCase("Look: https://youtu.be/dQw4w9WgXcQ?si=abc", VideoLinkKind.Video, "dQw4w9WgXcQ")]
    [TestCase("https://www.youtube.com/playlist?list=" + FakeTube.List, VideoLinkKind.Playlist, FakeTube.List)]
    [TestCase("https://show.example/feed", null, null)]
    public void WhatALinkNames(string text, VideoLinkKind? kind, string? value)
    {
        var link = VideoLink.Parse(text);
        Assert.That((link?.Kind, link?.Value), Is.EqualTo((kind, value)));
    }

    [Test]
    public void TheAnswersOfYouTube()
    {
        var feed = VideoFeed.Parse(Fixture("YouTube/channel.xml"));
        Assert.That((feed.Title, feed.Author, feed.Videos.Count), Is.EqualTo(("NASA", "NASA", 3)));
        Assert.That(feed.Videos.Select(video => video.IsShort), Is.EqualTo(new[] { false, false, true }));
        Assert.That(feed.Videos[0].Published, Is.EqualTo(new DateTimeOffset(2026, 12, 22, 18, 50, 34, TimeSpan.Zero).ToUnixTimeMilliseconds()));

        using var page = JsonDocument.Parse(Fixture("YouTube/channel.json"));
        var list = VideoList.Parse(page.RootElement);
        Assert.That((list.ChannelId, list.Author), Is.EqualTo(("UCLA_DiR1FfKNvjuUpBHmylQ", "NASA")));
        Assert.That(list.Image!.Host, Is.EqualTo("yt3.googleusercontent.com"));
        Assert.That(list.Videos.Select(video => video.Id), Does.Contain("blvm-NcYuoA").And.Not.Contain("k5Z7sFwFF7Q"));
        Assert.That(list.Videos[0].Duration, Is.EqualTo(145000));
        // The stream is only announced.
        Assert.That(list.Streams.Single(video => video.Id == "PhI1EBqEcmc").IsReady, Is.False);

        using var found = JsonDocument.Parse(Fixture("YouTube/channels.json"));
        Assert.That(VideoList.Channels(found.RootElement).Select(hit => (hit.Title, hit.Author)),
            Is.EqualTo(new[] { ("Space Channel", "@space"), ("Space Clips", "@spaceclips") }));
    }

    [TestCase(FakeTube.Page)]
    [TestCase("https://www.youtube.com/watch?v=v0000000003")]
    public async Task ASubscriptionStartsWithTheLastPageAndNothingNew(string link)
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, videos: 100);
        tube.Add(tube.Shorts, "short", "Короткое");
        tube.Add(tube.Streams, "soon", "Скоро", "is_upcoming");
        await rig.Refresh.SubscribeAsync(link);
        var show = (await rig.Store.ShowsAsync()).Single();
        Assert.That((show.Feed.AbsoluteUri, show.Title, show.Fresh, show.IsChannel), Is.EqualTo((FakeTube.Feed, "Космос", 0, true)));
        Assert.That(File.Exists(rig.Store.Cover(show.Id)));
        var items = await rig.Store.EpisodesAsync();
        Assert.That(items.Select(item => item.Video), Is.EqualTo(tube.Videos.Take(30).Select(video => video.Id)));
        Assert.That(items.Any(item => item.IsNew), Is.False);
        // The feed tells the exact dates of its entries, two of which are the Short and the announced stream; the list tells the durations.
        Assert.That(items.Select(item => item.IsDateRough), Is.EqualTo(Enumerable.Repeat(false, 13).Concat(Enumerable.Repeat(true, 17))));
        Assert.That(items[0].Published, Is.EqualTo(tube.Videos[0].At.ToUnixTimeMilliseconds()));
        Assert.That(items[0].Duration, Is.EqualTo(600000));
        Assert.That((await rig.Store.QueuedAsync(default)), Is.Empty);
        Assert.That(rig.Runtime.Calls.Single().Operation, Is.EqualTo(OutboundOperation.PodcastFeed));
    }

    [TestCase(FakeTube.Page)]
    [TestCase(FakeTube.Feed)]
    [TestCase("https://www.youtube.com/watch?v=v0000000003")]
    public async Task ASubscriptionIsFoundByEveryLinkOfItsChannel(string link)
    {
        await using var rig = await CreateAsync();
        _ = new FakeTube(rig, 5);
        await rig.Refresh.SubscribeAsync(link);
        var show = (await rig.Store.ShowsAsync()).Single().Id;
        Task<long?> Found(string text) => rig.Store.FindAsync(VideoLink.Parse(text)!);
        Assert.That(await Found("https://youtube.com/@Space/videos?si=x"), Is.EqualTo(show));
        Assert.That(await Found("https://www.youtube.com/channel/" + FakeTube.Channel), Is.EqualTo(show));
        Assert.That(await Found("https://www.youtube.com/@other"), Is.Null);
        await rig.Store.RemoveAsync(show);
        Assert.That(await Found(FakeTube.Page), Is.Null);
    }

    [Test]
    public async Task NewVideosAreCountedUntilTheOwnerLooks()
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, videos: 40);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        rig.Library.Time.Advance(TimeSpan.FromHours(2));
        tube.Add(tube.Videos, "one", "Первое");
        tube.Add(tube.Videos, "two", "Второе");
        tube.Add(tube.Shorts, "short", "Короткое");
        var live = tube.Add(tube.Streams, "live", "Эфир", "is_live");
        rig.Runtime.Calls.Clear();

        Assert.That(await rig.Refresh.RefreshAsync(false));
        Assert.That((await rig.Store.ShowsAsync()).Single().Fresh, Is.EqualTo(2));
        Assert.That((await rig.Store.EpisodesAsync()).Where(item => item.IsNew).Select(item => item.Title), Is.EqualTo(new[] { "Второе", "Первое" }).AsCollection
            .Or.EqualTo(new[] { "Первое", "Второе" }).AsCollection);
        Assert.That(tube.Pages, Is.EqualTo(new[] { $"https://www.youtube.com/channel/{FakeTube.Channel}/streams" }));

        // The stream goes on: it is not asked about at every refresh.
        rig.Library.Time.Advance(TimeSpan.FromHours(1.5));
        await rig.Refresh.RefreshAsync(false);
        Assert.That(tube.Pages.Count(), Is.EqualTo(1));

        rig.Library.Time.Advance(TimeSpan.FromHours(3));
        tube.Streams[0] = live with { Status = null, Seconds = 7200 };
        await rig.Refresh.RefreshAsync(false);
        var show = (await rig.Store.ShowsAsync()).Single();
        Assert.That(show.Fresh, Is.EqualTo(3));
        Assert.That((await rig.Store.EpisodesAsync()).Single(item => item.Title == "Эфир").Duration, Is.EqualTo(7200000));

        await rig.Store.LookedAsync(show.Id);
        Assert.That((await rig.Store.ShowsAsync()).Single().Fresh, Is.Zero);
        Assert.That((await rig.Store.EpisodesAsync()).Count(item => item.IsNew), Is.EqualTo(3));
        Assert.That(await rig.Store.QueuedAsync(default), Is.Empty);
    }

    [Test]
    public async Task MoreNewVideosThanAFeedHoldsAreAllFound()
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, videos: 40);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        for (var i = 0; i < 20; i++)
        {
            rig.Library.Time.Advance(TimeSpan.FromHours(5));
            tube.Add(tube.Videos, "late" + i, "Новое " + i);
        }
        await rig.Refresh.RefreshAsync(false);
        Assert.That((await rig.Store.ShowsAsync()).Single().Fresh, Is.EqualTo(20));
        Assert.That((await rig.Store.EpisodesAsync()).Take(20).Select(item => item.Video), Is.EqualTo(tube.Videos.Take(20).Select(video => video.Id)));
    }

    [Test]
    public async Task WhatTheNightCouldNotReadIsReadByDay()
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, videos: 40);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        await rig.Services.PodcastNightRefresh.SetAsync(true);
        for (var i = 0; i < 90; i++)
        {
            rig.Library.Time.Advance(TimeSpan.FromHours(5));
            tube.Add(tube.Videos, "late" + i, "Новое " + i);
        }
        await rig.Videos.RefreshAsync((await rig.Store.ShowsAsync()).Single(), true, () => true, default);
        Assert.That((await rig.Store.ShowsAsync()).Single().Fresh, Is.EqualTo(15));

        // The app was closed, and the list cannot be read at first.
        rig.Restart();
        tube.Readings = 1;
        Assert.That(await rig.Refresh.RefreshAsync(true), Is.False);
        tube.Readings = null;
        rig.Restart();
        rig.Runtime.Calls.Clear();
        Assert.That(await rig.Refresh.RefreshAsync(false));
        Assert.That(rig.Runtime.Calls, Is.Empty, "a list that could not be read waits");
        rig.Library.Time.Advance(TimeSpan.FromHours(3.1));
        Assert.That(await rig.Refresh.RefreshAsync(false));
        Assert.That(rig.Runtime.Calls.Single().Arguments, Does.Contain("66:125"), "it goes on where it stopped");
        Assert.That((await rig.Store.ShowsAsync()).Single().Fresh, Is.EqualTo(90));
        Assert.That((await rig.Store.EpisodesAsync()).Take(120).Select(item => item.Video), Is.EqualTo(tube.Videos.Take(120).Select(video => video.Id)));
        rig.Runtime.Calls.Clear();
        await rig.Refresh.RefreshAsync(true);
        Assert.That(rig.Runtime.Calls, Is.Empty, "the gap is closed");
    }

    [Test]
    public async Task VideosTheAuthorDeletedDoNotHideOlderOnes([Values(3, 28)] int deleted)
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, videos: 100);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        tube.Videos.RemoveRange(1, deleted);
        var show = (await rig.Store.ShowsAsync()).Single();
        while (rig.Videos.HasOlder(show))
            await rig.Videos.OlderAsync(show, default);
        Assert.That((await rig.Store.EpisodesAsync()).Select(item => item.Video), Is.SupersetOf(tube.Videos.Select(video => video.Id)));
    }

    [Test]
    public async Task ScrollingBetweenTheNightAndTheDayLosesNothing()
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, videos: 200);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        await rig.Services.PodcastNightRefresh.SetAsync(true);
        for (var i = 0; i < 90; i++)
        {
            rig.Library.Time.Advance(TimeSpan.FromMinutes(50));
            tube.Add(tube.Videos, "late" + i, "Новое " + i);
        }
        var show = (await rig.Store.ShowsAsync()).Single();
        await rig.Videos.RefreshAsync(show, true, () => true, default);
        await rig.Videos.OlderAsync(show, default);
        await rig.Refresh.RefreshAsync(true);
        await rig.Videos.OlderAsync(show, default);
        var items = await rig.Store.EpisodesAsync();
        Assert.That(items, Has.Count.GreaterThan(150));
        Assert.That(items.Select(item => item.Video), Is.EqualTo(tube.Videos.Take(items.Count).Select(video => video.Id)));
        Assert.That(items.Count(item => item.IsNew), Is.EqualTo(90));
    }

    [Test]
    public async Task AChannelWhoseVideosAreAllDeletedBeginsAgain()
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, videos: 2000);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        tube.Videos.RemoveRange(0, 30);
        rig.Runtime.Calls.Clear();
        rig.Library.Time.Advance(TimeSpan.FromHours(2));
        Assert.That(await rig.Refresh.RefreshAsync(false));
        Assert.That(rig.Runtime.Calls, Is.Empty);
        Assert.That((await rig.Store.ShowsAsync()).Single().Fresh, Is.Zero);
        await rig.Videos.OlderAsync((await rig.Store.ShowsAsync()).Single(), default);
        var items = (await rig.Store.EpisodesAsync()).Skip(30).ToList();
        Assert.That(items, Has.Count.GreaterThan(30));
        Assert.That(items.Select(item => item.Video), Is.EqualTo(tube.Videos.Take(items.Count).Select(video => video.Id)));
        Assert.That(items.Any(item => item.IsNew), Is.False);
    }

    [Test]
    public async Task ARestoredSubscriptionBeginsAgain([Values] bool night)
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, videos: 2000);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        await rig.Services.PodcastNightRefresh.SetAsync(true);
        for (var i = 0; i < 20; i++)
        {
            rig.Library.Time.Advance(TimeSpan.FromMinutes(50));
            tube.Add(tube.Videos, "late" + i, "Новое " + i);
        }
        await rig.Videos.RefreshAsync((await rig.Store.ShowsAsync()).Single(), true, () => true, default);
        // A backup keeps the subscriptions without their episodes.
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM podcast_episode"));
        rig.Restart();
        rig.Runtime.Calls.Clear();
        rig.Library.Time.Advance(TimeSpan.FromHours(4));
        if (night)
            await rig.Videos.RefreshAsync((await rig.Store.ShowsAsync()).Single(), true, () => true, default);
        Assert.That(await rig.Refresh.RefreshAsync(true));
        Assert.That(rig.Runtime.Calls, Is.Empty);
        Assert.That(await rig.Store.EpisodesAsync(), Has.Count.EqualTo(15));
        Assert.That((await rig.Store.ShowsAsync()).Single().Fresh, Is.Zero);
    }

    [Test]
    public async Task TheFeedsAreReadWhileAListIsBeingRead()
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, videos: 40);
        var answer = rig.Http.Handler!;
        rig.Http.Handler = (request, token) => request.RequestUri!.Host == "show.example" ? Task.FromResult(Reply(PodcastRig.Feed())) : answer(request, token);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        await rig.Refresh.SubscribeAsync(Link);
        rig.Library.Time.Advance(TimeSpan.FromHours(2));
        for (var i = 0; i < 20; i++)
            tube.Add(tube.Videos, "late" + i, "Новое " + i);
        using var goesOn = new ManualResetEventSlim();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lines = rig.Runtime.Reply;
        rig.Runtime.Reply = args =>
        {
            asked.TrySetResult();
            goesOn.Wait(TimeSpan.FromSeconds(20));
            return lines(args);
        };
        var first = Task.Run(() => rig.Refresh.RefreshAsync(true));
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        rig.Http.Calls.Clear();
        Assert.That((await rig.Refresh.RefreshFeedsAsync(true).WaitAsync(TimeSpan.FromSeconds(10))).IsComplete);
        Assert.That(rig.Http.Calls.Select(call => call.Host), Does.Contain("show.example"));
        Assert.That(first.IsCompleted, Is.False);
        goesOn.Set();
        Assert.That(await first.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Test]
    public async Task ANewVideoFoundWhileScrollingIsNew()
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, videos: 4);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        rig.Restart();
        rig.Library.Time.Advance(TimeSpan.FromMinutes(10));
        tube.Add(tube.Videos, "one", "Первое");
        await rig.Videos.OlderAsync((await rig.Store.ShowsAsync()).Single(), default);
        Assert.That((await rig.Store.EpisodesAsync()).Where(item => item.IsNew).Select(item => item.Title), Is.EqualTo(new[] { "Первое" }));
        Assert.That((await rig.Store.ShowsAsync()).Single().Fresh, Is.EqualTo(1));
    }

    [Test]
    public async Task AStreamThatIsOverIsFoundAfterItHasLeftTheFeed()
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, videos: 40);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        var live = tube.Add(tube.Streams, "live", "Эфир", "is_live");
        rig.Library.Time.Advance(TimeSpan.FromHours(2));
        await rig.Refresh.RefreshAsync(false);
        for (var i = 0; i < 14; i++)
        {
            rig.Library.Time.Advance(TimeSpan.FromHours(1));
            tube.Add(tube.Videos, "late" + i, "Новое " + i);
        }
        tube.Add(tube.Shorts, "short", "Короткое");
        tube.Streams[0] = live with { Status = null, Seconds = 7200 };
        rig.Restart();
        await rig.Refresh.RefreshAsync(false);
        var stream = (await rig.Store.EpisodesAsync()).Single(item => item.Title == "Эфир");
        Assert.That((stream.IsNew, stream.Duration), Is.EqualTo((true, 7200000L)));
        Assert.That((await rig.Store.ShowsAsync()).Single().Waiting, Is.Empty);
    }

    [Test]
    public async Task AStreamThatIsOverIsFoundBehindManyOthers()
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, videos: 40);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        while (rig.Videos.HasOlder((await rig.Store.ShowsAsync()).Single()))
            await rig.Videos.OlderAsync((await rig.Store.ShowsAsync()).Single(), default);
        rig.Library.Time.Advance(TimeSpan.FromHours(2));
        tube.Add(tube.Streams, "live", "Эфир", "is_live");
        await rig.Refresh.RefreshAsync(false);
        tube.Streams[0] = tube.Streams[0] with { Status = null, Seconds = 7200 };
        for (var i = 0; i < 45; i++)
        {
            rig.Library.Time.Advance(TimeSpan.FromHours(1));
            tube.Add(i < 30 ? tube.Streams : tube.Videos, "late" + i, "Новое " + i);
        }
        await rig.Refresh.RefreshAsync(false);
        Assert.That((await rig.Store.EpisodesAsync()).Single(item => item.Title == "Эфир").IsNew);
        Assert.That((await rig.Store.EpisodesAsync()).Count(item => tube.Streams.Any(video => video.Id == item.Video)), Is.EqualTo(31));
    }

    [Test]
    public async Task ARefreshWithoutTheVideosIsWrittenDownAsFailed()
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, videos: 20);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        rig.Library.Time.Advance(TimeSpan.FromHours(2));
        tube.Add(tube.Videos, "one", "Первое");
        tube.VideosStatus = HttpStatusCode.InternalServerError;
        Assert.That(await rig.Refresh.RefreshAsync(false), Is.False);
        Assert.That((await rig.Journal.ReadAsync())[0].Ok, Is.False);
        rig.Library.Time.Advance(TimeSpan.FromHours(2));
        tube.VideosStatus = null;
        Assert.That(await rig.Refresh.RefreshAsync(false));
        Assert.That((await rig.Journal.ReadAsync())[0].Ok, Is.True);
    }

    [Test]
    public async Task ACoverThatNeverComesDoesNotHoldTheSubscription()
    {
        await using var rig = await CreateAsync();
        _ = new FakeTube(rig, videos: 5);
        var answer = rig.Http.Handler!;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Http.Handler = async (request, token) =>
        {
            if (request.RequestUri!.Host != "yt3.googleusercontent.com")
                return await answer(request, token);
            asked.TrySetResult();
            await Task.Delay(-1, token);
            return Reply([]);
        };
        var task = rig.Refresh.SubscribeAsync(FakeTube.Page);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(task.IsCompleted, Is.False);
        rig.Library.Time.Advance(TimeSpan.FromSeconds(21));
        await task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(await rig.Store.EpisodesAsync(), Has.Count.EqualTo(5));
    }

    [Test]
    public async Task OlderVideosComeInPagesAndAreNotNew()
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, videos: 70);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        var show = (await rig.Store.ShowsAsync()).Single();
        Assert.That(rig.Videos.HasOlder(show));
        await rig.Videos.OlderAsync(show, default);
        Assert.That((await rig.Store.EpisodesAsync()).Count, Is.InRange(50, 60));
        while (rig.Videos.HasOlder(show))
            await rig.Videos.OlderAsync(show, default);
        var items = await rig.Store.EpisodesAsync();
        Assert.That(items.Select(item => item.Video), Is.EqualTo(tube.Videos.Select(video => video.Id)));
        Assert.That(items.Any(item => item.IsNew), Is.False);
        Assert.That((await rig.Store.ShowsAsync()).Single().Fresh, Is.Zero);
        await rig.Store.RemoveAsync(show.Id);
        Assert.That(rig.Videos.HasOlder(show), "nothing is kept of a subscription that was removed");
    }

    [Test]
    public async Task ALongPlaylistInAnyOrderIsReadToItsEnd()
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig);
        var now = rig.Library.Time.GetUtcNow();
        for (var i = 0; i < 1200; i++)
            tube.Playlist.Add(new($"p{i:D10}", $"Лекция {i}", now.AddDays(-1 - i * 7 % 100), 300));
        await rig.Refresh.SubscribeAsync("https://www.youtube.com/playlist?list=" + FakeTube.List);
        Assert.That(await rig.Store.EpisodesAsync(), Has.Count.EqualTo(1200));

        rig.Library.Time.Advance(TimeSpan.FromHours(1.5));
        tube.Playlist.Add(new("plast000000", "Последняя", rig.Library.Time.GetUtcNow(), 300));
        rig.Runtime.Calls.Clear();
        await rig.Refresh.RefreshAsync(false);
        Assert.That(rig.Runtime.Calls, Is.Empty, "its feed has nothing new, and it was read not long ago");
        await rig.Refresh.RefreshAsync(true);
        Assert.That((await rig.Store.EpisodesAsync()).Single(item => item.IsNew).Title, Is.EqualTo("Последняя"));
    }

    [Test]
    public async Task APlaylistIsReadToItsEndWhateverItHolds()
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig);
        var now = rig.Library.Time.GetUtcNow();
        for (var i = 0; i < 1200; i++)
            tube.Playlist.Add(new($"p{i:D10}", i is >= 100 and < 700 ? "[Private video]" : $"Лекция {i}", now.AddDays(-1), 300));
        await rig.Refresh.SubscribeAsync("https://www.youtube.com/playlist?list=" + FakeTube.List);
        Assert.That(await rig.Store.EpisodesAsync(), Has.Count.EqualTo(600));
    }

    [Test]
    public async Task AStreamInAPlaylistDoesNotMakeItReadAgainEveryTime()
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig);
        var now = rig.Library.Time.GetUtcNow();
        for (var i = 0; i < 5; i++)
            tube.Playlist.Add(new($"p{i:D10}", $"Лекция {i}", now.AddDays(-1 - i), 300, i == 2 ? "is_live" : null));
        await rig.Refresh.SubscribeAsync("https://www.youtube.com/playlist?list=" + FakeTube.List);
        rig.Runtime.Calls.Clear();
        for (var i = 0; i < 2; i++)
        {
            rig.Library.Time.Advance(TimeSpan.FromHours(2));
            await rig.Refresh.RefreshAsync(false);
        }
        Assert.That(rig.Runtime.Calls, Is.Empty);
        tube.Playlist[2] = tube.Playlist[2] with { Status = null };
        rig.Library.Time.Advance(TimeSpan.FromHours(3));
        await rig.Refresh.RefreshAsync(false);
        Assert.That((await rig.Store.EpisodesAsync()).Single(item => item.IsNew).Title, Is.EqualTo("Лекция 2"));
        // A part of a playlist would make its rest look new later.
        tube.IsCut = true;
        Assert.That(await rig.Refresh.RefreshAsync(true));
        tube.Playlist.Add(new("plast000000", "Последняя", rig.Library.Time.GetUtcNow(), 300));
        Assert.That(await rig.Refresh.RefreshAsync(true), Is.False);
        Assert.That(await rig.Store.EpisodesAsync(), Has.Count.EqualTo(5));
    }

    [Test]
    public async Task APlaylistThatGrowsAtItsEndTellsItsNewVideos()
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig);
        var now = rig.Library.Time.GetUtcNow();
        for (var i = 0; i < 20; i++)
            tube.Playlist.Add(new($"p{i:D10}", $"Лекция {i}", now.AddDays(i * 30 - 700), 300));
        await rig.Refresh.SubscribeAsync("https://www.youtube.com/playlist?list=" + FakeTube.List);
        var show = (await rig.Store.ShowsAsync()).Single();
        Assert.That((show.IsVideos, show.IsChannel, show.Fresh), Is.EqualTo((true, false, 0)));
        Assert.That((await rig.Store.EpisodesAsync()).Select(item => item.Title).First(), Is.EqualTo("Лекция 19"));
        Assert.That(rig.Videos.HasOlder(show), Is.False);

        rig.Library.Time.Advance(TimeSpan.FromHours(7));
        tube.Playlist.Add(new("plast000000", "Лекция 20", rig.Library.Time.GetUtcNow(), 300));
        await rig.Refresh.RefreshAsync(false);
        Assert.That((await rig.Store.ShowsAsync()).Single().Fresh, Is.EqualTo(1));
        Assert.That((await rig.Store.EpisodesAsync()).Single(item => item.IsNew).Title, Is.EqualTo("Лекция 20"));
    }

    [Test]
    public async Task WithEitherPermissionOffNothingIsAsked([Values] bool youTube)
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, videos: 5);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        var item = (await rig.Store.EpisodesAsync())[0];
        await rig.Downloads.EnqueueAsync(item);
        var consent = new VideoPodcastConsent(rig.Services);
        var changes = 0;
        consent.Changed += (_, _) => changes++;
        Assert.That(consent.Enabled);
        if (youTube)
            rig.Services.SetEnabled(OutboundProvider.YouTube, false);
        else
            await rig.Services.Podcasts.SetAsync(false);
        Assert.That((consent.Enabled, changes), Is.EqualTo((false, 1)));
        rig.Runtime.Calls.Clear();
        rig.Http.Calls.Clear();
        rig.Library.Time.Advance(TimeSpan.FromHours(2));

        var show = (await rig.Store.ShowsAsync()).Single();
        await rig.Refresh.RefreshAsync(true);
        await rig.Downloads.RunAsync(default);
        Assert.ThrowsAsync<OutboundServiceDisabledException>(() => rig.Refresh.SubscribeAsync(FakeTube.Page));
        Assert.ThrowsAsync<OutboundServiceDisabledException>(() => rig.Videos.FindAsync("космос", default));
        Assert.ThrowsAsync<OutboundServiceDisabledException>(() => rig.Videos.OlderAsync(show, default));
        Assert.ThrowsAsync<OutboundServiceDisabledException>(() => rig.Downloads.EnqueueAsync(item));
        Assert.That(rig.Stream.Open(item), Is.Null);
        Assert.That(rig.Runtime.Calls, Is.Empty);
        Assert.That(rig.Http.Calls, Is.Empty);
        // Nothing is said about the channel itself.
        Assert.That((await rig.Store.ShowsAsync()).Single().LastFailed, Is.False);
    }

    [TestCase("https://www.youtube.com/@space")]
    [TestCase("http://youtube.com./feeds/videos.xml?channel_id=x")]
    [TestCase("https://i.ytimg.com/vi/x/hq.jpg")]
    [TestCase("https://yt3.googleusercontent.com/picture")]
    [TestCase("https://yt3.ggpht.com/picture")]
    [TestCase("https://rr1---sn-a.googlevideo.com/videoplayback")]
    public void NothingOfYouTubeIsAskedForAsAnOrdinaryPodcast(string address)
    {
        foreach (var operation in new[] { OutboundOperation.PodcastFeed, OutboundOperation.PodcastEpisode })
        {
            Assert.That(OutboundRegistry.HttpProvider(operation, new(address), HttpMethod.Get, redirect: false, podcastAddress: new(address)), Is.Null);
            Assert.That(OutboundRegistry.HttpProvider(operation, new(address), HttpMethod.Get, redirect: true, podcastAddress: new(Link)), Is.Null);
        }
    }

    [Test]
    public async Task ThePageOfAChannelInAFileOrSavedEarlierIsNeverReadAsAFeed()
    {
        await using var rig = await CreateAsync();
        _ = new FakeTube(rig, videos: 40);
        var list = Opml.Read("<opml><body><outline title='Космос' xmlUrl='https://m.youtube.com/@space/videos'/></body></opml>"u8.ToArray());
        rig.Services.SetEnabled(OutboundProvider.YouTube, false);
        Assert.That((await rig.Refresh.ImportAsync(list)).LeftOut, Is.EqualTo(new[] { "Космос" }));
        Assert.That(await rig.Store.ShowsAsync(), Is.Empty);
        // One an earlier version of the app has saved as it was.
        await rig.Store.ImportAsync([new("Раньше", new(FakeTube.Page))]);
        var saved = (await rig.Store.ShowsAsync()).Single();
        await rig.Refresh.RefreshAsync(true);
        Assert.That(rig.Http.Calls, Is.Empty);
        Assert.That(rig.Runtime.Calls, Is.Empty);

        rig.Services.SetEnabled(OutboundProvider.YouTube, true);
        Assert.That(await rig.Refresh.RefreshAsync(true));
        var show = (await rig.Store.ShowsAsync()).Single();
        Assert.That((show.Id, show.Feed.AbsoluteUri, show.Title, show.Fresh), Is.EqualTo((saved.Id, FakeTube.Feed, "Космос", 0)));
        Assert.That(await rig.Store.EpisodesAsync(), Has.Count.EqualTo(30));

        await rig.Store.RemoveAsync(show.Id);
        Assert.That((await rig.Refresh.ImportAsync(list)).LeftOut, Is.Empty);
        Assert.That((await rig.Store.ShowsAsync()).Single().Feed.AbsoluteUri, Is.EqualTo(FakeTube.Feed));
    }

    [Test]
    public async Task AFeedThatMovesToYouTubeIsNotFollowed()
    {
        await using var rig = await CreateAsync();
        rig.Http.Handler = (_, _) =>
        {
            var moved = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
            moved.Headers.Location = new(FakeTube.Feed);
            return Task.FromResult(moved);
        };
        Assert.ThrowsAsync<OutboundBlockedException>(() => rig.Refresh.SubscribeAsync(Link));
        Assert.That(rig.Http.Calls.Select(call => call.Host), Is.EqualTo(new[] { "show.example" }));
    }

    [Test]
    public async Task TheFeedsOfOtherPodcastsAreReadWhileYouTubeIsOff()
    {
        await using var rig = await CreateAsync();
        rig.Services.SetEnabled(OutboundProvider.YouTube, false);
        await rig.Refresh.SubscribeAsync(Link);
        await rig.Downloads.EnqueueAsync((await rig.Store.EpisodesAsync()).Single());
        await rig.Downloads.RunAsync(default);
        Assert.That((await rig.Store.EpisodesAsync()).Single().Downloaded);
    }

    [Test]
    public async Task TheNightReadsFeedsOnly()
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, videos: 40);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        await rig.Services.PodcastNightRefresh.SetAsync(true);
        rig.Library.Time.Advance(TimeSpan.FromHours(2));
        tube.Add(tube.Videos, "one", "Первое");
        tube.Add(tube.Streams, "live", "Эфир", "is_live");
        rig.Runtime.Calls.Clear();
        await rig.Videos.RefreshAsync((await rig.Store.ShowsAsync()).Single(), false, () => true, default);
        Assert.That((await rig.Store.ShowsAsync()).Single().Fresh, Is.EqualTo(1));
        Assert.That(rig.Runtime.Calls, Is.Empty);
    }

    [Test]
    public async Task AChannelThatIsGoneIsSaidToBeAfterThreeAnswers()
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, videos: 3);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        tube.IsGone = true;
        for (var i = 1; i <= 3; i++)
        {
            Assert.That(await rig.Refresh.RefreshAsync(true), Is.False);
            Assert.That((await rig.Store.ShowsAsync()).Single().Failures, Is.EqualTo(i));
        }
        Assert.That(await rig.Store.EpisodesAsync(), Has.Count.EqualTo(3));
        tube.Error = "@nobody: YouTube said: This channel does not exist.";
        Assert.That(Assert.ThrowsAsync<VideoException>(() => rig.Refresh.SubscribeAsync("@nobody"))!.Reason, Is.EqualTo(VideoFailure.Gone));
    }

    [Test]
    public async Task ASubscriptionTravelsInAnOpmlFile()
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, videos: 40);
        var path = Path.Combine(rig.Library.Root, "list.opml");
        Opml.Save(rig.Files, path, [new("Космос", new(FakeTube.Feed))]);
        Assert.That(File.ReadAllText(path), Does.Contain(FakeTube.Feed));
        await rig.Refresh.ImportAsync(Opml.Read(File.ReadAllBytes(path)));
        // The import reads the feed only; the rest comes when the page is opened.
        Assert.That(rig.Runtime.Calls, Is.Empty);
        Assert.That(await rig.Store.EpisodesAsync(), Has.Count.EqualTo(15));
        var show = (await rig.Store.ShowsAsync()).Single();
        Assert.That((show.IsChannel, show.Fresh), Is.EqualTo((true, 0)));
        await rig.Videos.CompleteAsync(show, default);
        var items = await rig.Store.EpisodesAsync();
        Assert.That(items, Has.Count.EqualTo(30));
        Assert.That(items.All(item => item.Duration > 0 && !item.IsNew));
        Assert.That((await rig.Store.ShowsAsync()).Single().Fresh, Is.Zero);
    }

    [Test]
    public async Task ADownloadGoesOnWithAFreshAddressAndAlwaysAsksForARange()
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, videos: 1);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        await rig.Downloads.EnqueueAsync((await rig.Store.EpisodesAsync()).Single());
        // The connection breaks after three bytes.
        tube.Media = _ =>
        {
            var response = Reply("abc"u8.ToArray(), "audio/webm", HttpStatusCode.PartialContent);
            response.Content.Headers.ContentRange = new(0, 5, 6);
            response.Content.Headers.ContentLength = 6;
            return response;
        };
        Assert.That(await rig.Downloads.RunAsync(default), Is.True);
        rig.Library.Time.Advance(TimeSpan.FromHours(7));
        var refused = false;
        tube.Media = _ =>
        {
            if (refused)
                return null;
            refused = true;
            return new(HttpStatusCode.Forbidden);
        };
        Assert.That(await rig.Downloads.RunAsync(default), Is.False);
        var item = (await rig.Store.EpisodesAsync()).Single();
        Assert.That(File.ReadAllText(item.FilePath!), Is.EqualTo("abcdef"));
        Assert.That(item.FilePath, Does.StartWith(rig.Store.DirectoryPath));
        Assert.That(tube.Ranges, Is.EqualTo(new[] { "bytes=0-", "bytes=3-", "bytes=3-" }));
        Assert.That(tube.Addresses, Is.EqualTo(3));
        Assert.That(rig.Library.Count("SELECT count(*) FROM track"), Is.Zero);
    }

    [TestCase("x: Private video. Sign in if you've been granted access to this video", VideoFailure.Private)]
    [TestCase("x: Sign in to confirm your age. This video may be inappropriate for some users.", VideoFailure.AgeRestricted)]
    [TestCase("x: The uploader has not made this video available in your country", VideoFailure.RegionRestricted)]
    [TestCase("x: Video unavailable. This video has been removed by the uploader", VideoFailure.Gone)]
    [TestCase("x: Sign in to confirm you’re not a bot.", VideoFailure.Refused)]
    public async Task ARefusalIsKeptWithTheEpisodeAndNotAskedAgain(string error, VideoFailure reason)
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, videos: 1);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        await rig.Downloads.EnqueueAsync((await rig.Store.EpisodesAsync()).Single());
        tube.Error = error;
        Assert.That(await rig.Downloads.RunAsync(default), Is.False);
        var item = (await rig.Store.EpisodesAsync()).Single();
        Assert.That((item.Failed, item.Failure), Is.EqualTo((true, (VideoFailure?)reason)));
        tube.Error = null;
        Assert.That(await rig.Downloads.EnqueueAsync(item));
        await rig.Downloads.RunAsync(default);
        Assert.That((await rig.Store.EpisodesAsync()).Single().Downloaded);
    }

    [Test]
    public async Task ADownloadKeepsItsPartWhenYouTubeIsSwitchedOff()
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, videos: 1);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        var item = (await rig.Store.EpisodesAsync()).Single();
        await rig.Downloads.EnqueueAsync(item);
        tube.Media = _ =>
        {
            var response = Reply("abc"u8.ToArray(), "audio/webm", HttpStatusCode.PartialContent);
            response.Content.Headers.ContentRange = new(0, 5, 6);
            response.Content.Headers.ContentLength = 6;
            return response;
        };
        await rig.Downloads.RunAsync(default);
        tube.Media = null;
        var answer = rig.Http.Handler!;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Http.Handler = async (_, token) =>
        {
            asked.TrySetResult();
            await Task.Delay(-1, token);
            return Reply([]);
        };
        var run = rig.Downloads.RunAsync(default);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        rig.Services.SetEnabled(OutboundProvider.YouTube, false);
        Assert.That(await run.WaitAsync(TimeSpan.FromSeconds(10)), Is.False);

        rig.Services.SetEnabled(OutboundProvider.YouTube, true);
        rig.Http.Handler = answer;
        tube.Ranges.Clear();
        Assert.That(await rig.Downloads.EnqueueAsync(item));
        await rig.Downloads.RunAsync(default);
        Assert.That(tube.Ranges, Is.EqualTo(new[] { "bytes=3-" }));
        Assert.That(File.ReadAllText((await rig.Store.EpisodesAsync()).Single().FilePath!), Is.EqualTo("abcdef"));
    }

    [Test]
    public async Task APauseFindsTheWholeChoiceInTheQueue()
    {
        await using var rig = await CreateAsync();
        _ = new FakeTube(rig, videos: 10);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        Task? pause = null;
        rig.Downloads.Changed += () => pause ??= rig.Downloads.PauseAsync();
        Assert.That(await rig.Downloads.EnqueueAsync(await rig.Store.EpisodesAsync()));
        await pause!;
        Assert.That(await rig.Store.QueuedAsync(default), Is.Empty);
        Assert.That((await rig.Store.EpisodesAsync()).Count(item => item.Pending), Is.EqualTo(10));
    }

    [Test]
    public async Task AFreshAddressOfAnotherFileEndsTheStream()
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, videos: 1);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        var item = (await rig.Store.EpisodesAsync()).Single();
        var ticket = rig.Stream.Open(item)!;
        var first = ticket.Find(null)![0];
        tube.Audio = "another file";
        Assert.That(ticket.Find(first), Is.Null);
        Assert.That((ticket.HasChanged, ticket.Failure), Is.EqualTo((true, (VideoFailure?)null)));
        Assert.That(rig.Stream.Open(item)!.Find(null)![0], Does.Contain("clen=12"));
    }

    [Test]
    public async Task AClosedStreamDoesNotWaitForItsAddress()
    {
        await using var rig = await CreateAsync();
        _ = new FakeTube(rig, videos: 1);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        var ticket = rig.Stream.Open((await rig.Store.EpisodesAsync()).Single())!;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Http.Handler = async (_, token) =>
        {
            asked.TrySetResult();
            await Task.Delay(-1, token);
            return Reply([]);
        };
        var search = Task.Run(() => ticket.Find(null));
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        ticket.Close();
        Assert.That(await search.WaitAsync(TimeSpan.FromSeconds(10)), Is.Null);
    }

    [Test]
    public async Task AStreamTakesAFreshAddressAndIsWrittenDown()
    {
        await using var rig = await CreateAsync();
        var tube = new FakeTube(rig, videos: 1);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        var item = (await rig.Store.EpisodesAsync()).Single();
        var ticket = rig.Stream.Open(item)!;
        var first = ticket.Find(null)![0];
        Assert.That(ticket.Find(null)![0], Is.EqualTo(first));
        var next = ticket.Find(first)![0];
        Assert.That(next, Is.Not.EqualTo(first));
        Assert.That(ticket.Begin(item.Audio.AbsoluteUri), Is.Negative);
        Assert.That(ticket.Begin("https://audio.example/file"), Is.Negative);
        var attempt = ticket.Begin(next);
        Assert.That(attempt, Is.Positive);
        ticket.Opened(attempt, true);
        var entry = (await rig.Journal.ReadAsync()).First(e => e is { Operation: OutboundOperation.PodcastEpisode, Provider: OutboundProvider.YouTubeMusic });
        Assert.That(entry.Ok);
        Assert.That(ViewModels.OutboundLogViewModel.Format(entry, default).Detail, Does.StartWith("YouTube ·"));
        rig.Services.SetEnabled(OutboundProvider.YouTube, false);
        Assert.That(ticket.Begin(next), Is.Negative);

        rig.Services.SetEnabled(OutboundProvider.YouTube, true);
        tube.Error = "x: Private video";
        rig.Library.Time.Advance(TimeSpan.FromHours(7));
        ticket = rig.Stream.Open(item)!;
        Assert.That(ticket.Find(null), Is.Null);
        Assert.That(ticket.Failure, Is.EqualTo(VideoFailure.Private));
    }
}
