using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Background;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Background;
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
    public async Task TheJobThatMadeTheMixesReceivesOnlyTheirTracksAndLeavesTheRestToTheStock()
    {
        await using var rig = await Rig.CreateAsync(network: 80);
        var made = await rig.PublishAsync();
        var mix = (await rig.Editions.ShownAsync(EditionCatalog.Mix, 1))!;
        var ofMix = mix.Rows.Where(r => r.NetworkId is not null).Select(r => r.NetworkId!).ToArray();
        Assert.That(ofMix, Is.Not.Empty);

        var run = await rig.RunAsync(stock => stock.RunForEditionsAsync(made, TimeSpan.FromMinutes(1), default));

        Assert.That(rig.Cache.Filled, Is.SupersetOf(ofMix).And.EquivalentTo(await rig.TracksOfAsync(made)), "the tracks of every new list, and nothing for the radio");
        Assert.That((run.Wait, run.Added, rig.Searches), Is.EqualTo((NetworkStock.GoOn, rig.Cache.Filled.Count, 0)), "the search and the radio go on in a run of the stock");
        Assert.That(rig.Cache.Kept, Is.SupersetOf(ofMix).And.Count.GreaterThan(rig.Cache.Filled.Count), "the stock keeps what it has for the radio");

        rig.Cache.Filled.Clear();
        var stock = await rig.RunAsync();
        Assert.That((rig.Cache.Filled.Count, rig.Cache.Filled.Intersect(ofMix).Count()), Is.EqualTo((stock.Added, 0)), "nothing is received twice");
        Assert.That(stock.Wait, Is.EqualTo(NetworkStock.Full));
        Assert.That(stock.Added, Is.Positive);
    }

    [Test]
    public async Task TheNewMixesComeBeforeOlderOnesWhenThereIsRoomOnlyForThem()
    {
        await using var rig = await Rig.CreateAsync(network: 80);
        await rig.Editions.MakeAsync(EditionCatalog.Mix, 1);
        rig.Editions.At(3, 3, 3);
        var made = await rig.PublishAsync();
        var fresh = await rig.TracksOfAsync(made);
        var older = (await rig.TracksOfAsync(null)).Except(fresh).ToArray();
        Assert.That(older, Is.Not.Empty, "yesterday's mixes are not here whole");
        Assert.That(fresh, Has.Count.GreaterThan(1));

        // The smallest stock holds the tracks of the new lists and not one more: one of them is here whole and takes the rest of the room.
        await rig.Editions.Taste.Settings.SetAsync(NetworkTrackSettings.CacheLimit, 250);
        var room = (long)(250 * 1024L * 1024 * NetworkStock.Share);
        rig.Cache.Sizes[fresh[0]] = room - (fresh.Count - 1) * 4_000_000L;

        var run = await rig.RunAsync(stock => stock.RunForEditionsAsync(made, TimeSpan.FromMinutes(1), default));

        Assert.That(rig.Cache.Filled, Is.EquivalentTo(fresh.Skip(1)));
        Assert.That(rig.Cache.Kept, Is.EquivalentTo(fresh), "the room went to the new mixes");
        Assert.That(run.Wait, Is.EqualTo(NetworkStock.GoOn));
    }

    [TestCase("address")]
    [TestCase("stream")]
    public async Task WhenTheTimeOfTheJobIsOverTheWorkStopsAndNoTrackIsToBlame(string what)
    {
        await using var rig = await Rig.CreateAsync(network: 80);
        var made = await rig.PublishAsync();
        var time = rig.Editions.Taste.Library.Time;
        if (what == "address")
        {
            rig.Source.Answering = token => Task.Delay(TimeSpan.FromMinutes(2), time, token);
        }
        else
        {
            rig.Cache.Filling = async (_, token) =>
            {
                await Task.Delay(TimeSpan.FromMinutes(2), time, token);
                return true;
            };
        }

        // The job has used six and a half of its eight minutes: an address or a stream would take two.
        var run = await rig.RunAsync(stock => stock.RunForEditionsAsync(made, TimeSpan.FromMinutes(6.5), default));

        Assert.That((run.Wait, run.Added, rig.Source.Asked), Is.EqualTo((NetworkStock.GoOn, 0, 1)));
        Assert.That(rig.Cache.Filled, Has.Count.EqualTo(what == "address" ? 0 : 1));
        Assert.That(rig.Editions.Taste.Library.Count("SELECT count(*) FROM network_track WHERE failures > 0"), Is.Zero, "the track is not to blame");

        // Less than a minute is not worth beginning: the stock jobs go on at once.
        Assert.That(await rig.Stock.RunForEditionsAsync(made, TimeSpan.FromMinutes(7.5), default), Is.EqualTo(new StockRun(TimeSpan.Zero, 0)));
        Assert.That(rig.Source.Asked, Is.EqualTo(1));
    }

    [Test]
    public async Task AfterTheMixesNothingIsReceivedOnAWifiWithATariffAndAReceivingEndsWhenItGetsOne()
    {
        await using var rig = await Rig.CreateAsync(network: 80);
        var made = await rig.PublishAsync();

        rig.Network.TariffFree = false;
        Assert.That((await rig.RunAsync(stock => stock.RunForEditionsAsync(made, TimeSpan.Zero, default))).Wait, Is.EqualTo(NetworkStock.Busy));
        Assert.That((rig.Source.Asked, rig.Cache.Filled.Count), Is.EqualTo((0, 0)), "nothing begins");

        rig.Network.TariffFree = null;
        var asked = new List<bool>();
        rig.Cache.Filling = async (_, token) =>
        {
            asked.Add(rig.Cache.Holds!());
            rig.Network.TariffFree = false;
            asked.Add(rig.Cache.Holds!());
            rig.Network.Raise();
            await Task.Delay(Timeout.Infinite, token);
            return true;
        };
        var run = await rig.RunAsync(stock => stock.RunForEditionsAsync(made, TimeSpan.Zero, default));

        Assert.That((run.Wait, run.Added, rig.Cache.Filled.Count), Is.EqualTo((NetworkStock.Busy, 0, 1)), "the stream ends at once");
        Assert.That(asked, Is.EqualTo(new[] { true, false }), "a request asks the network itself, before the change is told");

        // A request refused before the calm heard of the change: the track is not to blame.
        rig.Network.TariffFree = null;
        rig.Cache.Filled.Clear();
        rig.Cache.Filling = (_, _) =>
        {
            rig.Network.TariffFree = false;
            return Task.FromResult(false);
        };
        run = await rig.RunAsync(stock => stock.RunForEditionsAsync(made, TimeSpan.Zero, default));
        Assert.That((run.Wait, rig.Cache.Filled.Count), Is.EqualTo((NetworkStock.Busy, 1)));
        Assert.That(rig.Editions.Taste.Library.Count("SELECT count(*) FROM network_track WHERE failures > 0"), Is.Zero);
    }

    [Test]
    public async Task AfterTheMixesTheConditionsOfTheStockHoldToo()
    {
        await using var rig = await Rig.CreateAsync();
        var made = await rig.PublishAsync();

        rig.Presence.IsVisible = true;
        Assert.That((await rig.RunAsync(stock => stock.RunForEditionsAsync(made, TimeSpan.Zero, default))).Wait, Is.EqualTo(NetworkStock.Busy));
        rig.Presence.IsVisible = false;
        rig.Network.IsUnmetered = false;
        Assert.That((await rig.RunAsync(stock => stock.RunForEditionsAsync(made, TimeSpan.Zero, default))).Wait, Is.EqualTo(NetworkStock.Busy));

        Assert.That((rig.Source.Asked, rig.Cache.Filled.Count), Is.EqualTo((0, 0)));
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

    [TestCase("level")]
    [TestCase("saver")]
    public async Task TheRunEndsBetweenTwoTracksWithThePowerAndTheNextOneGoesOn(string what)
    {
        await using var rig = await Rig.CreateAsync();
        rig.Power.Unplug(31);
        rig.Cache.Filling = (_, _) =>
        {
            (rig.Power.Phone.BatteryLevel, rig.Power.Phone.IsSaving) = what == "level" ? (30, false) : (31, true);
            return Task.FromResult(true);
        };

        var run = await rig.RunAsync();
        Assert.That((run.Wait, rig.Cache.Filled.Count), Is.EqualTo((NetworkStock.Busy, 1)), "the track that has come stays");
        Assert.That((await rig.RunAsync()).Added, Is.Zero, "nothing begins without the power");

        // The charger comes, or the battery is full again and the battery saver is off.
        rig.Power.Phone.IsCharging = what == "level";
        (rig.Power.Phone.BatteryLevel, rig.Power.Phone.IsSaving) = what == "level" ? (30, true) : (80, false);
        rig.Cache.Filling = (_, _) => Task.FromResult(true);
        run = await rig.RunAsync();
        Assert.That(run.Wait, Is.EqualTo(NetworkStock.Full));
        Assert.That(run.Added, Is.GreaterThan(1));
        Assert.That(rig.Cache.Filled, Is.Unique, "the first track is not received again");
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
                new BackgroundCalm(Presence, Playing, Network, Power.Power), editions.Taste.Settings, new MemorySettings(), library.Time, NullLogger<NetworkStock>.Instance, _ =>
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

        internal PowerRig Power { get; } = new();

        internal FakeNetwork Network { get; } = new();

        internal AddressSource Source { get; } = new();

        internal int Searches { get; private set; }

        internal bool IsWarm { get; set; }

        // Makes the editions that are due, as the night job does, and tells which ones it wrote.
        internal async Task<IReadOnlyList<long>> PublishAsync()
        {
            var published = new List<long>();
            await Editions.Service.RunDueAsync(ahead: true, published);
            return published;
        }

        // The tracks from the network of some editions, or of all.
        internal async Task<IReadOnlyList<string>> TracksOfAsync(IReadOnlyCollection<long>? issues) => await Editions.Taste.Library.Writer.Database.ReadAsync(c => c.Query(
            "SELECT i.issue_id, i.network_track_id FROM generated_issue_item i WHERE i.network_track_id IS NOT NULL",
            r => (Issue: r.GetInt64(0), Id: r.GetString(1)))
            .Where(item => issues?.Contains(item.Issue) != false).Select(item => item.Id).Distinct().ToArray());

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
        internal Task<StockRun> RunAsync() => RunAsync(stock => stock.RunAsync(default));

        internal async Task<StockRun> RunAsync(Func<NetworkStock, Task<StockRun>> start)
        {
            var run = start(Stock);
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
