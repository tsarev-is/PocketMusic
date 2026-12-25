using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Podcasts;
using static PocketMusic.Tests.Podcasts.PodcastRig;

namespace PocketMusic.Tests.Podcasts;

/// <summary>
/// A channel that lives its life while the app reads it by night, by day and as the owner scrolls, in an order nobody has thought of.
/// </summary>
public sealed class PodcastVideoModelTests
{
    private const int Steps = 45;

    [Test]
    public async Task NothingIsLostAndNothingOldIsNew([Range(1, 10)] int seed)
    {
        await using var rig = await CreateAsync();
        await rig.Services.PodcastNightRefresh.SetAsync(true);
        var random = new Random(seed);
        var tube = new FakeTube(rig, videos: random.Next(5, 400));
        // Without deletions every video after the subscription is known to be new.
        var hasDeletions = seed % 4 != 0;
        for (var i = random.Next(2) * random.Next(60); i > 0; i--)
            tube.Streams.Insert(0, new($"s{i:D10}", "Эфир", rig.Library.Time.GetUtcNow().AddDays(-i).AddHours(-5), 7200));
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        var since = rig.Library.Time.GetUtcNow();
        var number = 0;
        var log = new List<string>();
        var starts = 0;

        for (var step = 0; step < Steps; step++)
        {
            rig.Library.Time.Advance(TimeSpan.FromMinutes(random.Next(5, 600)));
            rig.Runtime.Calls.Clear();
            var show = (await rig.Store.ShowsAsync()).Single();
            var isRefreshed = false;
            // The extractor fails at once, or after some pages, or breaks a list off.
            var fails = random.Next(5) == 0;
            tube.Readings = fails && random.Next(2) == 0 ? random.Next(3) : null;
            tube.IsCut = fails && tube.Readings is null;
            var action = random.Next(12);
            log.Add($"{action}{(tube.Readings is { } left ? $" fails after {left}" : tube.IsCut ? " cut" : "")}");
            switch (action)
            {
                case 0 or 1 or 2:
                    Publish(tube.Videos, random.Next(3) == 0 ? random.Next(15, 120) : random.Next(1, 6));
                    break;
                case 3:
                    Publish(tube.Streams, random.Next(4) == 0 ? random.Next(10, 40) : 1);
                    break;
                case 4 when hasDeletions:
                    Delete(random.Next(4) == 0 ? 60 : 5);
                    break;
                case 5:
                    rig.Restart();
                    break;
                case 6 when step % 5 == 0:
                    // A backup keeps the subscription without its episodes.
                    await rig.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM podcast_episode"));
                    rig.Restart();
                    await rig.Videos.RefreshAsync(show, true, () => true, default);
                    since = rig.Library.Time.GetUtcNow();
                    break;
                case 7 or 8:
                    await rig.Videos.RefreshAsync(show, true, () => true, default);
                    Assert.That(rig.Runtime.Calls, Is.Empty, Story());
                    break;
                case 9:
                    try
                    {
                        if (rig.Videos.HasOlder(show))
                            await rig.Videos.OlderAsync(show, default);
                    }
                    catch (Exception ex) when (fails && ex is IOException or VideoException) { }
                    break;
                default:
                    isRefreshed = await rig.Refresh.RefreshAsync(true);
                    Assert.That(isRefreshed || fails, Story());
                    break;
            }
            Assert.That(rig.Runtime.Calls, Has.Count.LessThanOrEqualTo(12), Story());
            starts += rig.Runtime.Calls.Count;
            if (action > 9 && !isRefreshed)
            {
                rig.Runtime.Calls.Clear();
                await rig.Refresh.RefreshAsync(false);
                Assert.That(rig.Runtime.Calls, Is.Empty, "a failure waits. " + Story());
            }
            await CheckAsync(isRefreshed);
        }
        TestContext.Out.WriteLine($"{starts} starts of the extractor");
        Assert.That(starts, Is.LessThan(Steps * 2), Story());

        void Publish(List<FakeTube.Item> list, int count)
        {
            for (var i = 0; i < count; i++)
            {
                rig.Library.Time.Advance(TimeSpan.FromMinutes(random.Next(1, 200)));
                tube.Add(list, "n" + number++, "Новое");
            }
        }

        void Delete(int count)
        {
            var from = random.Next(Math.Min(10, tube.Videos.Count));
            for (var i = 0; i < count && tube.Videos.Count > from + 1; i++)
                tube.Videos.RemoveAt(from);
            if (tube.Streams.Count > 0)
                tube.Streams.RemoveAt(random.Next(tube.Streams.Count));
        }

        string Story() => $"Seed {seed}: " + string.Join(", ", log);

        async Task CheckAsync(bool isRefreshed)
        {
            var known = await rig.Store.VideosAsync((await rig.Store.ShowsAsync()).Single().Id, default);
            var episodes = (await rig.Store.EpisodesAsync()).ToDictionary(item => item.Video!);
            foreach (var isStream in (bool[])[false, true])
            {
                var list = isStream ? tube.Streams : tube.Videos;
                var stored = list.Select((video, place) => (video, place)).Where(row => known.ContainsKey(row.video.Id)).ToList();
                // Within a run nothing is missing at any time, and after a refresh by day there is one run.
                foreach (var run in stored.GroupBy(row => known[row.video.Id].Run).Where(run => run.Key is not null))
                    Assert.That(Missing(list, [.. run]), Is.Empty, Story());
                if (isRefreshed)
                    Assert.That(Missing(list, stored), Is.Empty, Story());
                foreach (var (video, _) in stored)
                    if (episodes[video.Id].Arrived is not null)
                        Assert.That(video.At, Is.GreaterThan(since), $"{video.Id} is old. " + Story());
                    // The date of the first streams of a channel is known only from its feed, which they may have left.
                    else if (isRefreshed && !hasDeletions && !isStream)
                        Assert.That(video.At, Is.LessThanOrEqualTo(since), $"{video.Id} is new. " + Story());
            }
        }

        List<string> Missing(List<FakeTube.Item> list, IReadOnlyList<(FakeTube.Item Video, int Place)> stored)
        {
            if (stored.Count == 0)
                return [];
            var here = stored.Select(row => row.Place).ToHashSet();
            return [.. Enumerable.Range(here.Min(), here.Max() - here.Min() + 1).Where(place => !here.Contains(place)).Select(place => $"{place}:{list[place].Id}")];
        }
    }
}
