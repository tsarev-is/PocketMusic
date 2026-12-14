using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Background;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Recommendations;

namespace PocketMusic.Tests.NetworkTracks;

/// <summary>
/// Receiving new tracks before anybody plays them: what comes first, how much, and that the screen and the music always win.
/// </summary>
public sealed class NetworkStockTests
{
    [Test]
    public async Task TheTracksOfTheMixesAreReadyFirstAndThenThoseOfTheRadio()
    {
        await using var rig = await Rig.CreateAsync(network: 80);
        var mix = (await rig.Editions.MakeAsync(EditionCatalog.Mix, 1))!;
        var ofMix = mix.Rows.Where(r => r.NetworkId is not null).Select(r => r.NetworkId!).ToArray();
        Assert.That(ofMix, Is.Not.Empty);

        var run = await rig.RunAsync();

        Assert.That(rig.Cache.Filled.Take(ofMix.Length), Is.EqualTo(ofMix), "in the order they play");
        Assert.That(rig.Cache.Filled, Has.Count.GreaterThan(ofMix.Length).And.Count.LessThanOrEqualTo(ofMix.Length + NetworkStock.RadioTracks).And.Unique);
        Assert.That((run.Wait, run.Added), Is.EqualTo((NetworkStock.Full, rig.Cache.Filled.Count)));
        Assert.That(rig.Cache.Kept, Is.EqualTo(rig.Cache.Filled));

        // Nothing is received twice.
        rig.Cache.Filled.Clear();
        Assert.That((await rig.RunAsync()).Added, Is.Zero);
        Assert.That(rig.Cache.Filled, Is.Empty);
    }

    [Test]
    public async Task OnTheScreenWithMusicOrWithoutWifiNothingBegins()
    {
        await using var rig = await Rig.CreateAsync();

        rig.Presence.IsVisible = true;
        Assert.That((await rig.RunAsync()).Wait, Is.EqualTo(NetworkStock.Busy));
        rig.Presence.IsVisible = false;
        rig.Playing.Play(1);
        Assert.That((await rig.RunAsync()).Wait, Is.EqualTo(NetworkStock.Busy));
        rig.Playing.Pause();
        rig.Network.IsUnmetered = false;
        Assert.That((await rig.RunAsync()).Wait, Is.EqualTo(NetworkStock.Busy));

        Assert.That((rig.Source.Asked, rig.Cache.Filled, rig.Searches), Is.EqualTo((0, Array.Empty<string>(), 0)));
    }

    [Test]
    public async Task WhatTheOwnerStartsGoesOnWhileTheAppIsOnTheScreen()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Presence.IsVisible = true;
        rig.Cache.Filling = (_, _) =>
        {
            // The owner leaves the app and comes back: no reason to stop, also not for the one who hears of it.
            using (ExecutionContext.SuppressFlow())
            {
                Task.Run(() => rig.Presence.IsVisible = !rig.Presence.IsVisible).Wait();
            }

            return Task.FromResult(true);
        };

        using (OwnerRun.Begin())
        {
            var run = await rig.RunAsync();
            Assert.That((run.Wait, run.Added), Is.EqualTo((NetworkStock.Full, rig.Cache.Filled.Count)));
            Assert.That(run.Added, Is.GreaterThan(2));
        }

        rig.Presence.IsVisible = true;
        Assert.That((await rig.RunAsync()).Wait, Is.EqualTo(NetworkStock.Busy), "the schedule still waits");
    }

    [TestCase("screen")]
    [TestCase("music")]
    [TestCase("mobile")]
    public async Task TheReceivingEndsAtOnceWhenTheCalmEnds(string what)
    {
        await using var rig = await Rig.CreateAsync();
        var ended = new TaskCompletionSource();
        rig.Cache.Filling = async (_, token) =>
        {
            token.Register(() => ended.TrySetResult());
            switch (what)
            {
                case "screen":
                    rig.Presence.IsVisible = true;
                    break;
                case "music":
                    rig.Playing.Play(1);
                    break;
                default:
                    rig.Network.IsUnmetered = false;
                    rig.Network.Raise();
                    break;
            }

            await ended.Task.WaitAsync(TimeSpan.FromSeconds(10));
            token.ThrowIfCancellationRequested();
            return true;
        };

        var run = await rig.RunAsync();

        Assert.That((run.Wait, run.Added, rig.Cache.Filled.Count), Is.EqualTo((NetworkStock.Busy, 0, 1)));
        Assert.That(rig.Editions.Taste.Library.Count("SELECT count(*) FROM network_track WHERE failures > 0"), Is.Zero, "the track is not to blame");
    }

    [Test]
    public async Task ASourceThatRefusesThreeTracksIsLeftAloneForHours()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Cache.Filling = (_, _) => Task.FromResult(false);

        Assert.That((await rig.RunAsync()).Wait, Is.EqualTo(NetworkStock.Rest));
        Assert.That(rig.Cache.Filled, Has.Count.EqualTo(3));

        // Also after the process has ended: the moment is written down.
        rig.Cache.Filling = null;
        var again = await rig.RunAsync();
        Assert.That(again.Wait, Is.GreaterThan(TimeSpan.FromHours(5)).And.LessThanOrEqualTo(NetworkStock.Rest));
        Assert.That(rig.Cache.Filled, Has.Count.EqualTo(3));

        rig.Editions.Taste.Library.Time.Advance(NetworkStock.Rest);
        Assert.That((await rig.RunAsync()).Added, Is.Positive);
    }

    [Test]
    public async Task AddressesThatTakeTooLongAreNoRefusal()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Source.Answering = token => Task.Delay(Timeout.Infinite, token);

        var run = await rig.RunAsync();
        Assert.That((run.Wait, run.Added, rig.Source.Asked), Is.EqualTo((NetworkStock.Slow, 0, 2)));
        Assert.That(rig.Editions.Taste.Library.Count("SELECT count(*) FROM network_track WHERE failures > 0"), Is.Zero, "the track is not to blame");

        // Slow, but within its time.
        rig.Source.Answering = token => Task.Delay(TimeSpan.FromSeconds(70), rig.Editions.Taste.Library.Time, token);
        Assert.That((await rig.RunAsync()).Added, Is.Positive, "no rest for hours");
    }

    [Test]
    public async Task TheOwnerDoesNotWaitForTheRestOfTheSource()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Cache.Filling = (_, _) => Task.FromResult(false);
        Assert.That((await rig.RunAsync()).Wait, Is.EqualTo(NetworkStock.Rest));
        rig.Cache.Filling = null;

        using (OwnerRun.Begin())
        {
            Assert.That((await rig.RunAsync()).Added, Is.Positive);
        }

        Assert.That((await rig.RunAsync()).Wait, Is.EqualTo(NetworkStock.Full), "the source gives again: the schedule does not rest either");
    }

    [Test]
    public async Task ASlowStreamIsNoRefusalAndGoesOnInTheNextRun()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Cache.Filling = async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return true;
        };

        var run = await rig.RunAsync();
        Assert.That((run.Wait, run.Added, rig.Cache.Filled.Count), Is.EqualTo((NetworkStock.GoOn, 0, 1)));
        Assert.That(rig.Editions.Taste.Library.Count("SELECT count(*) FROM network_track WHERE failures > 0"), Is.Zero);

        var first = rig.Cache.Filled.Single();
        rig.Cache.Filling = null;
        await rig.RunAsync();
        Assert.That(rig.Cache.Filled[1], Is.EqualTo(first));
    }

    [Test]
    public async Task AWarmPhoneEndsTheRunBetweenTwoTracks()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Cache.Filling = (_, _) =>
        {
            rig.IsWarm = true;
            return Task.FromResult(true);
        };

        var run = await rig.RunAsync();
        Assert.That((run.Wait, run.Added), Is.EqualTo((NetworkStock.Busy, 1)));
        Assert.That((await rig.RunAsync()).Added, Is.Zero);
    }

    [Test]
    public async Task TheStockLeavesRoomForWhatHasPlayed()
    {
        await using var rig = await Rig.CreateAsync(network: 80);
        await rig.Editions.Taste.Settings.SetAsync(NetworkTrackSettings.CacheLimit, 250);

        // 200 seconds at 160 kbit/s are 4 MB: 70 % of 250 MB hold 45 of them.
        var plan = await rig.Stock.PlanAsync(default);

        Assert.That(plan.Count * 4_000_000L, Is.LessThanOrEqualTo(250L * 1024 * 1024 * 7 / 10));
    }

    [Test]
    public async Task ALongRunGoesOnInTheNextOne()
    {
        await using var rig = await Rig.CreateAsync(network: 40);
        rig.Cache.Filling = (_, _) =>
        {
            rig.Editions.Taste.Library.Time.Advance(TimeSpan.FromMinutes(2));
            return Task.FromResult(true);
        };

        var run = await rig.RunAsync();

        Assert.That(run.Wait, Is.EqualTo(NetworkStock.GoOn));
        Assert.That(run.Added, Is.InRange(2, 5));
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly NetworkStreamResolver _streams;
        private readonly NetworkTrackKeeper _keeper;

        private Rig(EditionRig editions)
        {
            Editions = editions;
            var library = editions.Taste.Library;
            var tracks = new NetworkTrackStore(library.Writer, library.Time);
            _streams = new NetworkStreamResolver(Source, tracks, editions.Taste.Network, Cache, () => false, library.Time, NullLogger<NetworkStreamResolver>.Instance);
            _keeper = new NetworkTrackKeeper(tracks, null!, library.Writer, NullLogger<NetworkTrackKeeper>.Instance);
            Stock = new NetworkStock(library.Writer, editions.Taste.Recommender, _streams, Cache, Cache, editions.Taste.Network, tracks, _keeper,
                new BackgroundCalm(Presence, Playing, Network), editions.Taste.Settings, new MemorySettings(), library.Time, NullLogger<NetworkStock>.Instance, _ =>
                {
                    Searches++;
                    return Task.CompletedTask;
                }, () => IsWarm);
        }

        internal EditionRig Editions { get; }

        internal NetworkStock Stock { get; }

        internal FakeStreamCache Cache => Editions.Taste.Streams;

        internal AppPresence Presence { get; } = new();

        internal FakePlaying Playing { get; } = new();

        internal FakeNetwork Network { get; } = new();

        internal AddressSource Source { get; } = new();

        internal int Searches { get; private set; }

        internal bool IsWarm { get; set; }

        internal static async Task<Rig> CreateAsync(int network = 10)
        {
            var editions = await EditionRig.CreateAsync();
            for (var i = 0; i < 12; i++)
            {
                await editions.ArtistAsync("Рок " + i, 10, i < 3 ? 1 : 0, "рок");
            }

            for (var i = 0; i < network; i++)
            {
                await editions.Taste.NetworkTrackAsync("Из сети " + i, "Сеть " + i % 20, ["рок"], id: "n" + i);
            }

            editions.At(3, 2, 12);
            return new Rig(editions);
        }

        // The pauses between the tracks pass by the clock of the test.
        internal async Task<StockRun> RunAsync()
        {
            var run = Stock.RunAsync(default);
            for (var i = 0; i < 20_000 && !run.IsCompleted; i++)
            {
                Editions.Taste.Library.Time.Advance(TimeSpan.FromMilliseconds(100));
                await Task.Delay(1);
            }

            return await run;
        }

        public async ValueTask DisposeAsync()
        {
            _keeper.Dispose();
            _streams.Dispose();
            await Editions.DisposeAsync();
        }
    }

    private sealed class AddressSource : INetworkStreamSource
    {
        internal int Asked { get; private set; }

        internal Func<CancellationToken, Task>? Answering { get; set; }

        public async Task<PreviewItem> ResolveAsync(NormalizedCopy copy, OutboundIntent intent, string selector, CancellationToken token, string? known = null)
        {
            Asked++;
            Assert.That(intent.Interactive, Is.False, "the owner's requests go first");
            if (Answering is not null)
            {
                await Answering(token);
            }

            return new PreviewItem(copy.Ref, "https://r1.googlevideo.com/videoplayback?itag=251&id=" + copy.Raw.Id, new Dictionary<string, string>(), copy.Title, null, null);
        }
    }
}
