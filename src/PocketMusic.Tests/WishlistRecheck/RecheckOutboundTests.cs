using System.Net;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.WishlistRecheck;
using PocketMusic.Core.Background;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Core.Upgrades;
using PocketMusic.Tests.Background;
using PocketMusic.Tests.Discography;
using PocketMusic.Tests.Health;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Search;
using PocketMusic.ViewModels;

namespace PocketMusic.Tests.WishlistRecheck;

/// <summary>
/// The operation «Перепроверка желаемого» at the boundary: where it may go, under which permission, what it says and what the journal keeps.
/// </summary>
public sealed class RecheckOutboundTests
{
    private const string Search = "https://music.youtube.com/youtubei/v1/search";

    [Test]
    public void ItReachesTheSearchAndTheDownloadsOfItsThreeServicesOnly()
    {
        const OutboundOperation op = OutboundOperation.WishlistRecheck;
        Assert.Multiple(() =>
        {
            Assert.That(OutboundRegistry.HttpProvider(op, new(Search), HttpMethod.Post, false), Is.EqualTo(OutboundProvider.YouTubeMusic));
            foreach (var foreign in new[] { "https://musicbrainz.org/ws/2/recording", "https://coverartarchive.org/release/x", "https://lrclib.net/api/get", "https://example.org/" })
                Assert.That(OutboundRegistry.HttpProvider(op, new(foreign), HttpMethod.Get, false), Is.Null, foreign);
            foreach (var provider in Enum.GetValues<OutboundProvider>())
                Assert.That(OutboundRegistry.AllowsProcess(op, provider),
                    Is.EqualTo(provider is OutboundProvider.YouTube or OutboundProvider.YouTubeMusic or OutboundProvider.SoundCloud), provider.ToString());
        });
    }

    [Test]
    public async Task ARequestNeedsTheConsentOfItsOwnNumber()
    {
        await using var rig = await MetadataRig.CreateAsync();
        rig.Network.Route(uri => uri.AbsolutePath == "/youtubei/v1/search", _ => FakeWeb.JsonAnswer("{}"));
        using var client = new OutboundHttpClientFactory(Boundary(rig)).CreateClient(rig.Network);
        var grant = rig.Services.WishlistRecheck;
        Assert.That(await grant.StartAsync(false, default, tariffFree: true), Is.Null);
        Assert.CatchAsync(() => client.SendAsync(Request(new OutboundIntent(OutboundOperation.WishlistRecheck))));

        await grant.SetAsync(true);
        var old = (await grant.StartAsync(false, default, tariffFree: true))!;
        using (await client.SendAsync(Request(old)))
            Assert.That(rig.Network.Requests, Has.Count.EqualTo(1));
        await grant.SetAsync(false);
        await grant.SetAsync(true);
        Assert.CatchAsync(() => client.SendAsync(Request(old)));

        Assert.That(rig.Network.Requests, Has.Count.EqualTo(1), "nothing goes out under an old number");
    }

    [Test]
    public async Task MusicHoldsEveryRequestOfThePass()
    {
        await using var rig = await MetadataRig.CreateAsync();
        rig.Network.Route(uri => uri.AbsolutePath == "/youtubei/v1/search", _ => FakeWeb.JsonAnswer("{}"));
        using var client = new OutboundHttpClientFactory(Boundary(rig)).CreateClient(rig.Network);
        await rig.Services.WishlistRecheck.SetAsync(true);
        var intent = (await rig.Services.WishlistRecheck.StartAsync(false, default, tariffFree: true))!;
        var playing = true;
        intent.MayDispatch = () => !playing;

        Assert.CatchAsync<PlaybackDeferredException>(() => client.SendAsync(Request(intent)));
        Assert.That(rig.Network.Requests, Is.Empty);
        playing = false;
        using var answer = await client.SendAsync(Request(intent));
        Assert.That(answer.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task AJobOfTheScheduleAsksNothingMoreOnceItMayNotWork()
    {
        await using var rig = await MetadataRig.CreateAsync();
        rig.Network.Route(uri => uri.AbsolutePath == "/youtubei/v1/search", _ => FakeWeb.JsonAnswer("{}"));
        using var client = new OutboundHttpClientFactory(Boundary(rig)).CreateClient(rig.Network);
        await rig.Services.WishlistRecheck.SetAsync(true);
        var intent = (await rig.Services.WishlistRecheck.StartAsync(false, default, tariffFree: true))!;
        var power = new PowerRig();
        power.Unplug(50);
        power.Phone.IsQuiet = true;
        using (var run = power.Calm.FollowWork(default))
        using (ScheduledRun.Begin(() => run.Holds))
        {
            using (await client.SendAsync(Request(intent)))
                Assert.That(rig.Network.Requests, Has.Count.EqualTo(1));
            power.Phone.BatteryLevel = 30;
            Assert.CatchAsync<PlaybackDeferredException>(() => client.SendAsync(Request(intent)));
        }

        Assert.That(rig.Network.Requests, Has.Count.EqualTo(1));
    }

    // The whole pass over the real client of YouTube Music: six wishes, with a library the owner listens to and likes.
    [Test]
    public async Task APassSendsOnlyArtistsAndTitles_AndLeavesOneEntryAService()
    {
        await using var rig = await RecheckRig.CreateAsync();
        var asked = new List<string>();
        rig.Albums.Metadata.Network.Route(uri => uri.AbsolutePath == "/youtubei/v1/search", request =>
        {
            asked.Add(request.RequestUri + " " + request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return FakeWeb.JsonAnswer("{}");
        });
        var titles = Enumerable.Range(1, 6).Select(i => "Wished " + i).ToArray();
        foreach (var title in titles)
            await rig.WishAsync(title);
        var (track, _) = await rig.Library.TrackAsync("Secret favourite", artist: "Hidden artist");
        await rig.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("""
                INSERT INTO feedback (target_type, target_id, kind, created_at_utc, surface)
                SELECT 'recording', recording_id, 'like', 1, 'player' FROM track WHERE id = @t
                """, ("@t", track));
            c.Execute("INSERT INTO listen_stats (track_id, play_count, last_played_at_utc) VALUES (@t, 50, 1)", ("@t", track));
            c.Execute("INSERT INTO search_history (query, query_norm, at) VALUES ('private query', 'private query', 1)");
        });
        var pass = new RecheckPass(rig.Wishlist, rig.Wishes,
            new RecheckSearch(OnlineRig.Create(rig.Library, [rig.Albums.Search], rig.H.Network), rig.Wishlist, new ReplacementRejections(rig.Library.Writer, rig.Time), rig.Sources,
                rig.Settings, rig.Time, rig.Library.Log.For<RecheckSearch>()),
            rig.Sources, rig.Conditions, rig.Budget, rig.Runs, rig.Hours, rig.H.Store, rig.H.Runner, rig.H.Coordinator, rig.Albums.Downloads, rig.Services, rig.Meter,
            new BackgroundNetwork(), rig.Time, rig.Library.Log.For<RecheckPass>());

        var running = pass.RunAsync(CancellationToken.None);
        for (var i = 0; i < 2000 && !running.IsCompleted; i++)
        {
            await Task.Delay(5);
            // The pace of the source waits on the clock of the test.
            if (i % 20 == 19)
                rig.Time.Advance(TimeSpan.FromSeconds(10));
        }

        await running;
        Assert.Multiple(async () =>
        {
            Assert.That(asked, Is.Not.Empty);
            Assert.That(titles.All(title => asked.Any(text => text.Contains(title, StringComparison.Ordinal))), Is.True);
            foreach (var secret in new[] { "Secret favourite", "Hidden artist", "private query", "play_count", "like" })
                Assert.That(asked, Has.None.Contains(secret));
            var entries = await rig.Albums.Metadata.Journal.ReadAsync();
            Assert.That(entries.Select(e => (e.Operation, e.Provider)),
                Is.EqualTo(new (OutboundOperation?, OutboundProvider?)[] { (OutboundOperation.WishlistRecheck, OutboundProvider.YouTubeMusic) }), "one entry of the pass");
            var model = new OutboundLogViewModel(rig.Albums.Metadata.Journal, rig.Time, rig.Library.Log.For<OutboundLogViewModel>());
            await model.RefreshCommand.ExecuteAsync(null);
            Assert.That(model.Rows[1].Text, Is.EqualTo("Перепроверка желаемого"));
            Assert.That(model.Rows[1].Detail, Does.StartWith("YouTube Music · "));
        });
    }

    [Test]
    public async Task A429NamesItsPauseToThePass()
    {
        await using var rig = await MetadataRig.CreateAsync();
        rig.Network.Route(uri => uri.AbsolutePath == "/youtubei/v1/search", _ =>
        {
            var answer = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            answer.Headers.RetryAfter = new(TimeSpan.FromHours(48));
            return answer;
        });
        using var client = new OutboundHttpClientFactory(Boundary(rig)).CreateClient(rig.Network);
        await rig.Services.WishlistRecheck.SetAsync(true);
        var intent = (await rig.Services.WishlistRecheck.StartAsync(false, default, tariffFree: true))!;
        (OutboundProvider, TimeSpan?)? told = null;
        intent.Limited = (provider, wait) => told = (provider, wait);

        try
        {
            using var answer = await client.SendAsync(Request(intent));
        }
        catch (HttpRequestException)
        {
            // The client may tell the limit as an error too.
        }

        Assert.That(told, Is.EqualTo((OutboundProvider.YouTubeMusic, (TimeSpan?)TimeSpan.FromHours(48))));
    }

    private static OutboundBoundary Boundary(MetadataRig rig) =>
        new(rig.Journal, rig.Services, () => true, rig.Library.Log.For<OutboundBoundary>(), () => true);

    private static HttpRequestMessage Request(OutboundIntent intent)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Search) { Content = new StringContent("{}") };
        request.Options.Set(OutboundHttpClientFactory.Operation, intent);
        return request;
    }
}
