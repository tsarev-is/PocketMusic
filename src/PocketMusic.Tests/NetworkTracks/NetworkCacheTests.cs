using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Settings;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Settings;

namespace PocketMusic.Tests.NetworkTracks;

/// <summary>
/// Which streams stay on the phone.
/// </summary>
public sealed class NetworkCacheTests
{
    private const long Megabyte = 1024 * 1024;

    [Test]
    public void WhatHasNotPlayedForLongLeavesFirstAndTheLimitHolds()
    {
        var time = new FakeTimeProvider();
        var policy = new NetworkCachePolicy(500 * Megabyte, time);
        for (var i = 0; i < 50; i++)
        {
            policy.Added("t" + i, 10 * Megabyte);
            time.Advance(TimeSpan.FromMinutes(3));
        }

        Assert.That(policy.MakeRoom(0), Is.Empty);
        policy.Hold("t0", null);
        policy.Hold(null, null);
        Receive(policy, "new", 25);

        Assert.That(policy.Size, Is.EqualTo(495 * Megabyte));
        Assert.That(policy.MakeRoom(long.MaxValue / 4), Does.Contain("t0").And.Contain("t4").And.None.AnyOf("t1", "t2", "t3"), "t0 has played again");
    }

    [Test]
    public void TheTrackThatPlaysAndTheNextOneStay()
    {
        var policy = new NetworkCachePolicy(20 * Megabyte, new FakeTimeProvider());
        Receive(policy, "playing", 10);
        Receive(policy, "next", 5);
        policy.Hold("playing", "next");
        Receive(policy, "old", 5);

        Assert.That(policy.MakeRoom(10 * Megabyte), Is.EqualTo(new[] { "old" }));
        Assert.That(policy.SetLimit(1 * Megabyte), Is.EqualTo(new[] { "old" }), "also when the limit shrinks under them");
        Assert.That(policy.Clear(), Is.EquivalentTo(new[] { "old", "next" }), "«Очистить» spares only the one that plays");
    }

    [Test]
    public void WhatWasReceivedAheadLeavesAfterEverythingElse()
    {
        var time = new FakeTimeProvider();
        var policy = new NetworkCachePolicy(30 * Megabyte, time);
        foreach (var id in new[] { "mix", "radio", "played" })
        {
            policy.Added(id, 10 * Megabyte);
            time.Advance(TimeSpan.FromMinutes(3));
        }

        policy.Keep(["mix", "radio"]);
        Assert.That(policy.MakeRoom(Megabyte), Is.EqualTo(new[] { "played" }), "though it is the youngest");
        Assert.That(policy.MakeRoom(15 * Megabyte), Is.EqualTo(new[] { "played", "mix" }), "the stock is no reason to grow over the limit");

        policy.Keep([]);
        Assert.That(policy.MakeRoom(Megabyte), Is.EqualTo(new[] { "mix" }), "yesterday's stock is like any other track");
    }

    [Test]
    public void ASmallerLimitLetsTheOldestGoAtOnce()
    {
        var policy = new NetworkCachePolicy(500 * Megabyte, new FakeTimeProvider());
        foreach (var id in new[] { "a", "b", "c", "d" })
        {
            Receive(policy, id, 100);
        }

        Assert.That(policy.SetLimit(250 * Megabyte), Is.EqualTo(new[] { "a", "b" }));
    }

    [Test]
    public void TheOrderSurvivesTheProcess()
    {
        // The cache tells the spans of the last run with their times, in any order.
        var policy = new NetworkCachePolicy(20 * Megabyte, new FakeTimeProvider());
        policy.Added("new", 10 * Megabyte, 2_000);
        policy.Added("old", 5 * Megabyte, 1_000);
        policy.Added("old", 5 * Megabyte, 900);

        Assert.That(policy.MakeRoom(1), Is.EqualTo(new[] { "old" }));
    }

    [Test]
    public async Task TheLimitFollowsItsSetting()
    {
        var settings = new TestSettingsStore();
        var cache = new FakeStreamCache();
        using var limit = new NetworkCacheLimit(settings, cache);
        await limit.Pending;
        Assert.That(cache.Limit, Is.EqualTo(500 * Megabyte), "the beginning");

        await settings.SetAsync(NetworkTrackSettings.CacheLimit, 250);
        await limit.Pending;
        Assert.That(cache.Limit, Is.EqualTo(250 * Megabyte));
        Assert.That(NetworkTrackSettings.CacheLimit.Parse("77"), Is.EqualTo(500), "only the offered limits");
    }

    [Test]
    public async Task OfTwoQuickChangesOfTheLimitTheLastOneStays()
    {
        var settings = new TestSettingsStore();
        var cache = new FakeStreamCache();
        using var limit = new NetworkCacheLimit(settings, cache);
        await limit.Pending;

        // The second change comes while the first one removes files. It may not overtake it: the wait below ends early only when it does.
        var second = new TaskCompletionSource<(Task Change, bool Overtook)>();
        cache.Limiting = () =>
        {
            cache.Limiting = null;
            settings.SetAsync(NetworkTrackSettings.CacheLimit, 1024).GetAwaiter().GetResult();
            second.SetResult((limit.Pending, limit.Pending.Wait(TimeSpan.FromMilliseconds(500))));
        };
        await settings.SetAsync(NetworkTrackSettings.CacheLimit, 250);
        var (change, overtook) = await second.Task;
        await change;

        Assert.That(overtook, Is.False);
        Assert.That(cache.Limit, Is.EqualTo(1024 * Megabyte));
    }

    [Test]
    public async Task TheCacheOfTheSettingsCountsTheStreamsAndClearingKeepsTheTrackThatPlays()
    {
        await using var library = await TempLibrary.CreateAsync();
        var streams = new FakeStreamCache();
        streams.Tracks["playing"] = (new byte[300], 1000);
        streams.Tracks["old"] = (new byte[700], 700);
        streams.Tracks["next"] = (new byte[200], 1000);
        streams.Hold("playing", "next");
        var cache = new SettingsCache(Path.Combine(library.Root, "cache"), library.Thumbnails, () => { }, library.Log.For<SettingsCache>(), streams);

        Assert.That(await cache.ReadAsync(), Is.EqualTo(1200));
        Assert.That(await cache.ClearAsync(), Is.EqualTo(900), "the next track goes too");
        Assert.That(await cache.ReadAsync(), Is.EqualTo(300));
    }

    private static void Receive(NetworkCachePolicy policy, string id, int megabytes)
    {
        for (var i = 0; i < megabytes; i += 5)
        {
            foreach (var leaving in policy.MakeRoom(5 * Megabyte))
            {
                policy.Removed(leaving, long.MaxValue);
            }

            policy.Added(id, 5 * Megabyte);
        }
    }
}
