using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.WishlistRecheck;
using PocketMusic.Core.Upgrades;
using PocketMusic.Tests.Acquisition;

namespace PocketMusic.Tests.WishlistRecheck;

/// <summary>
/// «Дневной лимит» of the recheck: the items and the bytes of a day, and how often a source is asked.
/// </summary>
public sealed class WishlistRecheckBudgetTests
{
    [Test]
    public void ThePresetsAreThoseOfTheUpgrades()
    {
        Assert.Multiple(() =>
        {
            Assert.That((DailyLimitPreset.Economy.Items, DailyLimitPreset.Economy.Bytes), Is.EqualTo((5, 50 * RecheckRig.Mb)));
            Assert.That((DailyLimitPreset.Normal.Items, DailyLimitPreset.Normal.Bytes), Is.EqualTo((20, 250 * RecheckRig.Mb)));
            Assert.That((UpgradeLimits.Pilot.Tracks, UpgradeLimits.Pilot.Bytes), Is.EqualTo((DailyLimitPreset.Economy.Items, DailyLimitPreset.Economy.Bytes)));
        });
    }

    [Test]
    public async Task FiveFindsEndTheDay_AndTheSecondPresetAllowsMore()
    {
        await using var rig = await RecheckRig.CreateAsync();
        var titles = Enumerable.Range(1, 7).Select(i => "Song " + i).ToArray();
        foreach (var title in titles)
            await rig.WishAsync(title);
        rig.Answers(titles: titles);
        Assert.That(rig.Service.Limit, Is.EqualTo(DailyLimitPreset.Economy));

        await rig.RunAsync();

        var run = await rig.LastAsync();
        Assert.That((run.Queued, run.Stop), Is.EqualTo((5, (RecheckStop?)RecheckStop.Limit)));
        rig.Service.SetLimit(DailyLimitPreset.Normal);
        rig.Build();
        Assert.That(rig.Service.Limit, Is.EqualTo(DailyLimitPreset.Normal), "the choice is kept");
        await rig.RunAsync();
        Assert.That((await rig.LastAsync()).Queued, Is.EqualTo(7));
    }

    [Test]
    public async Task ANewDayHasItsOwnLimit()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.Library.Writer.ExecuteAsync(rig.Budget.TakeItem);
        await rig.Library.Writer.ExecuteAsync(rig.Budget.TakeItem);
        Assert.That(await rig.Budget.TodayAsync(), Is.EqualTo(new RecheckDay(2, 0)));

        // 23:30 in Moscow and half past midnight there an hour later.
        rig.Time.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(3), "test", "test"));
        rig.Time.SetUtcNow(new DateTimeOffset(2026, 12, 10, 20, 30, 0, TimeSpan.Zero));
        Assert.That((await rig.Budget.TodayAsync()).Items, Is.EqualTo(2));
        rig.Time.Advance(TimeSpan.FromHours(1));
        Assert.That((await rig.Budget.TodayAsync()).Items, Is.Zero);
    }

    [Test]
    public async Task ACopyLargerThanTheRestWaitsForTheNextNightWithItsFind()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One");
        rig.Answers(size: 11 * RecheckRig.Mb, "One");
        await SpendAsync(rig, 42 * RecheckRig.Mb);

        await rig.RunAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(await rig.H.Store.GetAllAsync(), Is.Empty);
            Assert.That((await rig.ItemAsync("One")).SearchState, Is.EqualTo(WishlistSearchState.Found));
            Assert.That((await rig.Budget.TodayAsync()).Items, Is.Zero);
        });
        await rig.RunNightAsync(1);
        Assert.Multiple(async () =>
        {
            Assert.That(await rig.HasAsync("One"), Is.False);
            Assert.That(rig.YouTube.Calls, Has.Count.EqualTo(1), "the find is kept, nothing is searched again");
        });
    }

    [Test]
    public async Task ACopyOfAnUnknownSizeStopsAtTheLimitAndGoesOnTheNextNight()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One");
        rig.Answers(titles: "One");
        await SpendAsync(rig, 42 * RecheckRig.Mb);
        rig.H.Engine.Scripts.Enqueue(DownloadHarness.Endless("251", () => rig.Meter.Add(8 * RecheckRig.Mb)));

        await rig.RunAsync();

        var job = (await rig.JobAsync("One"))!;
        Assert.Multiple(async () =>
        {
            Assert.That((job.State, job.RunsAtNight), Is.EqualTo((DownloadState.Queued, true)));
            Assert.That((await rig.Budget.TodayAsync()).Bytes, Is.EqualTo(50 * RecheckRig.Mb));
            Assert.That((await rig.LastAsync()).Stop, Is.EqualTo(RecheckStop.Limit));
        });
        await rig.RunNightAsync(1);
        Assert.That((await rig.H.JobAsync(job.Id)).State, Is.EqualTo(DownloadState.Imported));
    }

    [Test]
    public async Task ACopyLargerThanAWholeDayIsOffered()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One");
        rig.Answers(size: 60 * RecheckRig.Mb, "One");

        await rig.RunAsync();

        var item = await rig.ItemAsync("One");
        Assert.Multiple(async () =>
        {
            Assert.That(await rig.H.Store.GetAllAsync(), Is.Empty);
            Assert.That(item.SearchState, Is.EqualTo(WishlistSearchState.NeedsChoice));
            Assert.That((await rig.Wishes.OptionsAsync(item)).Select(o => o.SourceId), Is.EqualTo(new[] { "yt-One" }));
        });
    }

    [Test]
    public async Task ANightChecksFiftyItemsAtMost()
    {
        await using var rig = await RecheckRig.CreateAsync();
        for (var i = 0; i < 52; i++)
            await rig.WishAsync("Song " + i);

        await rig.RunAsync();

        Assert.That(((await rig.LastAsync()).Checked, rig.YouTube.Calls.Count), Is.EqualTo((50, 50)));
    }

    [Test]
    public async Task ASourceGetsFiveRequestsAMinute()
    {
        await using var rig = await RecheckRig.CreateAsync();
        for (var i = 0; i < RecheckSources.PerMinute; i++)
            Assert.That(rig.Sources.PaceAsync(Core.Metadata.Outbound.OutboundProvider.SoundCloud, default).IsCompletedSuccessfully, Is.True);

        var sixth = rig.Sources.PaceAsync(Core.Metadata.Outbound.OutboundProvider.SoundCloud, default);
        Assert.That(rig.Sources.PaceAsync(Core.Metadata.Outbound.OutboundProvider.Bandcamp, default).IsCompletedSuccessfully, Is.True, "each source has its own pace");
        rig.Time.Advance(TimeSpan.FromSeconds(59));
        await Task.Delay(30);
        Assert.That(sixth.IsCompleted, Is.False);
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        await sixth.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static Task SpendAsync(RecheckRig rig, long bytes) => ((IDayTraffic)rig.Budget).AddAsync(bytes, metered: false);

    [Test]
    public async Task ASearchThatSpentTheDayQueuesNothing([Values] bool album)
    {
        await using var rig = await RecheckRig.CreateAsync();
        await SpendAsync(rig, 49 * RecheckRig.Mb);
        if (album)
        {
            await rig.Wishlist.AddAsync(WishlistItem.ForEdition(rig.HoldMe()));
            rig.Albums.Metadata.Network.Route(u => u.AbsolutePath == "/youtubei/v1/browse", _ =>
            {
                rig.Meter.Add(RecheckRig.Mb);
                return Metadata.FakeWeb.JsonAnswer(Discography.DiscographyRig.SearchPage("hold-album-page.json"));
            });
        }
        else
        {
            await rig.WishAsync("One");
            rig.Answers(titles: "One");
            rig.YouTube.BeforeAnswer = (_, _) =>
            {
                rig.Meter.Add(RecheckRig.Mb);
                return Task.CompletedTask;
            };
        }

        await rig.RunAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(await rig.H.Store.GetAllAsync(), Is.Empty);
            Assert.That(await rig.Budget.TodayAsync(), Is.EqualTo(new RecheckDay(0, 50 * RecheckRig.Mb)));
            Assert.That((await rig.Wishlist.ListAsync()).Single().SearchState, Is.EqualTo(WishlistSearchState.Found), "the find is kept for the next night");
        });
    }
}
