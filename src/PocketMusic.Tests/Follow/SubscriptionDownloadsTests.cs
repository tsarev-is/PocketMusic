using System.Text.Json;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Acquisition.Follow;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Discography;
using PocketMusic.Tests.Metadata;
using static PocketMusic.Tests.Follow.FollowAnswers;

namespace PocketMusic.Tests.Follow;

public sealed class SubscriptionDownloadsTests
{
    // «Kid A» of the channel of the artist on YouTube Music is the copy of a new album of that name.
    private static readonly Group NewAlbum = new("group-kid", "Kid A", "2026-03-01");

    private sealed class Rig : IAsyncDisposable
    {
        private Rig(DiscographyRig discography)
        {
            Discography = discography;
            var time = discography.Work.Library.Time;
            Follows = new ArtistFollows(discography.Work.Library.Writer, time, discography.Metadata.Client);
            Downloads = new SubscriptionDownloads(Follows, discography.Catalog, discography.Downloads, discography.Wishlist,
                discography.Metadata.Services, time, discography.Work.Network, Playing);
            Check = new FollowCheck(Follows, discography.Work.Library.Writer, discography.Metadata.Client, discography.Metadata.Services, time,
                downloads: Downloads);
            discography.Runtime.Reply = args => args[^1].Contains("/results?", StringComparison.Ordinal)
                ? [DiscographyRig.Read("yt-channel.json")]
                : args[^1].EndsWith("/releases", StringComparison.Ordinal)
                    ? [DiscographyRig.Read("yt-releases.json")]
                    : args.SkipWhile(a => a != "--").Skip(1).Select(a =>
                    {
                        var id = a.Split('=')[^1];
                        return JsonSerializer.Serialize(new
                        {
                            id,
                            entries = Enumerable.Range(1, CopyTracks).Select(i => new { id = "vid" + id + "-" + i, title = "Track " + i, duration = 120 + i * 10 }),
                        });
                    });
            discography.Metadata.Network.Json(FakeWeb.Path("/youtubei/v1/search"), DiscographyRig.SearchPage("radiohead-albums.json"));
        }

        internal DiscographyRig Discography { get; }
        internal FakePlaying Playing { get; } = new();

        // The tracks of the copy of the channel of the artist.
        internal int CopyTracks { get; set; } = 1;
        internal ArtistFollows Follows { get; }
        internal SubscriptionDownloads Downloads { get; }
        internal FollowCheck Check { get; }
        internal FakeWeb Web => Discography.Metadata.Network;
        internal DownloadJobStore Jobs => Discography.Work.Store;

        internal static async Task<Rig> CreateAsync() => new(await DiscographyRig.CreateAsync());

        // Follows Radiohead with the automatic downloads (OK Computer is the last known release), then a day later the check finds
        // the release groups of the artist.
        internal Task<FollowCheckResult> FindAsync(FollowMode mode, params Group[] found) => FindAsync(mode, 1, found);

        internal async Task<FollowCheckResult> FindAsync(FollowMode mode, int tracks, params Group[] found)
        {
            var followed = await Follows.FollowAsync(new FollowTarget("Radiohead", Mbid: Radiohead));
            ReleaseGroups(Web, [OkComputer]);
            await Check.RunAsync(default);
            await Follows.SetModeAsync(followed.Id, mode);
            Discography.Work.Library.Time.Advance(TimeSpan.FromDays(1));
            ReleaseGroups(Web, [OkComputer, .. found]);
            foreach (var group in found)
                Edition(Web, group, tracks);
            return await Check.RunAsync(default);
        }

        internal async Task<IReadOnlyList<DownloadJob>> AlbumsAsync() =>
            (await Jobs.GetAllAsync()).Where(j => j.Kind == DownloadKind.Album).ToList();

        internal async Task<IReadOnlyList<DownloadJob>> TracksOfAsync(long album) =>
            (await Jobs.GetAllAsync()).Where(j => j.ParentId == album).ToList();

        internal async Task<FollowedRelease> ReleaseAsync(string key)
        {
            var artist = Follows.Current.Single();
            return (await Follows.ReleasesAsync(artist.Id)).Single(r => r.Key == key);
        }

        public ValueTask DisposeAsync() => Discography.DisposeAsync();
    }

    [Test]
    public async Task ANewAlbumIsQueuedInItsOriginalEditionOnWifiOnlyAsASubscription()
    {
        await using var rig = await Rig.CreateAsync();

        var result = await rig.FindAsync(FollowMode.AutoDownload, NewAlbum);

        var album = (await rig.AlbumsAsync()).Single();
        var release = await rig.ReleaseAsync(NewAlbum.Id);
        Assert.Multiple(() =>
        {
            Assert.That(result.Found.Select(r => r.Title), Is.EqualTo(new[] { "Kid A" }));
            Assert.That(album.Discography?.Edition?.Id, Is.EqualTo("edition-" + NewAlbum.Id), "the original official edition");
            Assert.That(album.Discography?.Subscription, Is.True);
            Assert.That(album.WifiOnly, Is.True, "Wi-Fi only, though «Только по Wi-Fi» is off");
            Assert.That(rig.Discography.Work.Coordinator.WifiOnly, Is.False);
            Assert.That(PocketMusic.Texts.DownloadTexts.SourceLine(album), Does.StartWith("Подписка · "));
            Assert.That((release.AutoState, release.JobId), Is.EqualTo(("queued", (long?)album.Id)));
        });
    }

    [Test]
    public async Task ASingleOfATypeNotChosenIsShownButNotDownloaded()
    {
        await using var rig = await Rig.CreateAsync();
        var single = new Group("group-single", "Kid A", "2026-03-01", "Single");

        var result = await rig.FindAsync(FollowMode.AutoDownload, single);

        Assert.Multiple(async () =>
        {
            Assert.That(result.Found.Select(r => r.Title), Is.EqualTo(new[] { "Kid A" }), "the radar shows it");
            Assert.That(await rig.AlbumsAsync(), Is.Empty);
            Assert.That((await rig.ReleaseAsync("group-single")).AutoState, Is.EqualTo("skipped"));
        });
    }

    [Test]
    public async Task AnAlbumOutBeforeTheLastKnownReleaseIsNotDownloaded()
    {
        await using var rig = await Rig.CreateAsync();
        var followed = await rig.Follows.FollowAsync(new FollowTarget("Radiohead", Mbid: Radiohead));
        ReleaseGroups(rig.Web, [OkComputer, new Group("group-last", "Last", "2026-02-25")]);
        await rig.Check.RunAsync(default);
        await rig.Follows.SetModeAsync(followed.Id, FollowMode.AutoDownload);
        rig.Discography.Work.Library.Time.Advance(TimeSpan.FromDays(1));
        var earlier = NewAlbum with { Date = "2026-02-20" };
        ReleaseGroups(rig.Web, [OkComputer, new Group("group-last", "Last", "2026-02-25"), earlier]);
        Edition(rig.Web, earlier);

        var result = await rig.Check.RunAsync(default);

        Assert.Multiple(async () =>
        {
            Assert.That(result.Found.Select(r => r.Title), Is.EqualTo(new[] { "Kid A" }), "new to the radar: out 9 days ago");
            Assert.That(await rig.AlbumsAsync(), Is.Empty, "out before «Last», the last release known when the downloads were switched on");
        });
    }

    [Test]
    public async Task AnAlbumTheOwnerAlreadyDownloadedIsNotQueued()
    {
        await using var rig = await Rig.CreateAsync();
        var owned = EditionAndCandidateTests.Edition(1, "edition-" + NewAlbum.Id, NewAlbum.Title, NewAlbum.Id) with { Date = NewAlbum.Date };
        await rig.Discography.SeedAlbumAsync(owned with { Tracks = [owned.Tracks[0] with { RecordingMbid = NewAlbum.Id + "-recording-1" }] }, 1);

        await rig.FindAsync(FollowMode.AutoDownload, NewAlbum);

        Assert.Multiple(async () =>
        {
            Assert.That(await rig.AlbumsAsync(), Is.Empty);
            Assert.That((await rig.ReleaseAsync(NewAlbum.Id)).AutoState, Is.EqualTo("owned"));
        });
    }

    [Test]
    public async Task UnfollowingKeepsTheStartedDownloadAndStopsNewOnes()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.FindAsync(FollowMode.AutoDownload, NewAlbum);
        var started = (await rig.AlbumsAsync()).Single();

        var artist = rig.Follows.Current.Single().Id;
        var next = new Group("group-next", "Kid A", "2026-03-02");
        await PendingAsync(rig, artist, next);
        await rig.Follows.UnfollowAsync(artist);
        await rig.Downloads.QueueAsync(default);

        var albums = await rig.AlbumsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(albums.Select(a => a.Id), Is.EqualTo(new[] { started.Id }));
            Assert.That(DownloadStateMachine.IsUnfinished(albums[0].State), Is.True, "the started download goes on");
        });
    }

    [Test]
    public async Task ASubscriptionSwitchedToTheRadarWhileTheCandidatesAreSearchedQueuesNothing()
    {
        await using var rig = await Rig.CreateAsync();
        var followed = await rig.Follows.FollowAsync(new FollowTarget("Radiohead", Mbid: Radiohead));
        ReleaseGroups(rig.Web, [OkComputer]);
        await rig.Check.RunAsync(default);
        await rig.Follows.SetModeAsync(followed.Id, FollowMode.AutoDownload);
        rig.Discography.Work.Library.Time.Advance(TimeSpan.FromDays(1));
        ReleaseGroups(rig.Web, [OkComputer, NewAlbum]);
        Edition(rig.Web, NewAlbum);
        var page = DiscographyRig.SearchPage("radiohead-albums.json");
        // The owner switches the subscription to the radar while the copies of the album are searched.
        rig.Web.Route(FakeWeb.Path("/youtubei/v1/search"), _ =>
        {
            rig.Follows.SetModeAsync(followed.Id, FollowMode.RadarOnly).GetAwaiter().GetResult();
            return FakeWeb.JsonAnswer(page);
        });

        var result = await rig.Check.RunAsync(default);

        Assert.Multiple(async () =>
        {
            Assert.That(result.Found, Has.Count.EqualTo(1));
            Assert.That(await rig.AlbumsAsync(), Is.Empty);
        });
    }

    [Test]
    public async Task OnlyAnOfficialEditionIsDownloaded()
    {
        await using var rig = await Rig.CreateAsync();
        var bootleg = new Group("group-bootleg", "Kid A", "2026-03-01");
        var followed = await rig.Follows.FollowAsync(new FollowTarget("Radiohead", Mbid: Radiohead));
        ReleaseGroups(rig.Web, [OkComputer]);
        await rig.Check.RunAsync(default);
        await rig.Follows.SetModeAsync(followed.Id, FollowMode.AutoDownload);
        rig.Discography.Work.Library.Time.Advance(TimeSpan.FromDays(1));
        ReleaseGroups(rig.Web, [OkComputer, bootleg]);
        Edition(rig.Web, bootleg, status: "Bootleg");

        await rig.Check.RunAsync(default);

        Assert.Multiple(async () =>
        {
            Assert.That(await rig.AlbumsAsync(), Is.Empty, "a release with unofficial editions only is not downloaded unattended");
            Assert.That(await rig.Discography.Wishlist.ListAsync(), Is.Empty);
            Assert.That((await rig.ReleaseAsync(bootleg.Id)).AutoState, Is.EqualTo("skipped"));
        });
    }

    [Test]
    public async Task AFailureOfMusicBrainzLeavesTheReleaseForTheNextRun()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Web.Status(u => u.AbsolutePath == "/ws/2/release", System.Net.HttpStatusCode.ServiceUnavailable);
        var followed = await rig.Follows.FollowAsync(new FollowTarget("Radiohead", Mbid: Radiohead));
        ReleaseGroups(rig.Web, [OkComputer]);
        await rig.Check.RunAsync(default);
        await rig.Follows.SetModeAsync(followed.Id, FollowMode.AutoDownload);
        rig.Discography.Work.Library.Time.Advance(TimeSpan.FromDays(1));
        ReleaseGroups(rig.Web, [OkComputer, NewAlbum]);

        await rig.Check.RunAsync(default);
        var failed = await rig.ReleaseAsync(NewAlbum.Id);
        Edition(rig.Web, NewAlbum);
        await rig.Downloads.QueueAsync(default);

        Assert.Multiple(async () =>
        {
            Assert.That(failed.AutoState, Is.Null, "a failure decides nothing");
            Assert.That(await rig.AlbumsAsync(), Has.Count.EqualTo(1), "the next run queues it");
            Assert.That((await rig.ReleaseAsync(NewAlbum.Id)).AutoState, Is.EqualTo("queued"));
        });
    }

    [Test]
    public async Task OnMobileDataOrWhileMusicPlaysNothingIsAskedAndTheReleaseWaits()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Discography.Work.Network.IsUnmetered = false;

        await rig.FindAsync(FollowMode.AutoDownload, NewAlbum);
        var mobile = rig.Web.Requests.Count(r => r.Uri.AbsolutePath is "/ws/2/release" or "/youtubei/v1/search");
        rig.Discography.Work.Network.IsUnmetered = true;
        rig.Playing.Play(1);
        await rig.Downloads.QueueAsync(default);
        var playing = rig.Web.Requests.Count(r => r.Uri.AbsolutePath is "/ws/2/release" or "/youtubei/v1/search");
        var waiting = (await rig.ReleaseAsync(NewAlbum.Id)).AutoState;
        rig.Playing.Pause();
        await rig.Downloads.QueueAsync(default);

        Assert.Multiple(async () =>
        {
            Assert.That((mobile, playing, waiting), Is.EqualTo((0, 0, (string?)null)));
            Assert.That(await rig.AlbumsAsync(), Has.Count.EqualTo(1), "on Wi-Fi with no music the waiting release is queued");
        });
    }

    [Test]
    public async Task MusicThatStartsDuringThePreparationStopsItsRequests()
    {
        await using var rig = await Rig.CreateAsync();
        var followed = await rig.Follows.FollowAsync(new FollowTarget("Radiohead", Mbid: Radiohead));
        ReleaseGroups(rig.Web, [OkComputer]);
        await rig.Check.RunAsync(default);
        await rig.Follows.SetModeAsync(followed.Id, FollowMode.AutoDownload);
        rig.Discography.Work.Library.Time.Advance(TimeSpan.FromDays(1));
        ReleaseGroups(rig.Web, [OkComputer, NewAlbum]);
        Edition(rig.Web, NewAlbum);
        var editions = rig.Web.Requests.Count;
        // Music starts while MusicBrainz answers about the editions: the search of the copies is an automatic request too.
        rig.Web.Route(u => u.AbsolutePath == "/ws/2/release", request =>
        {
            rig.Playing.Play(1);
            editions = rig.Web.Requests.Count;
            return FakeWeb.JsonAnswer("{\"releases\":[{\"id\":\"edition-group-kid\",\"title\":\"Kid A\",\"date\":\"2026-03-01\",\"status\":\"Official\"," +
                "\"media\":[{\"tracks\":[{\"position\":1,\"title\":\"Track 1\",\"length\":130000,\"recording\":{\"id\":\"r1\"}}]}]}]}");
        });

        await rig.Check.RunAsync(default);

        Assert.Multiple(async () =>
        {
            Assert.That(rig.Web.Requests.Skip(editions).Select(r => r.Uri.AbsolutePath), Has.None.EqualTo("/youtubei/v1/search"));
            Assert.That(await rig.AlbumsAsync(), Is.Empty);
            Assert.That((await rig.ReleaseAsync(NewAlbum.Id)).AutoState, Is.Null);
        });
    }

    [Test]
    public async Task ARadarOnlySubscriptionDownloadsNothing()
    {
        await using var rig = await Rig.CreateAsync();

        var result = await rig.FindAsync(FollowMode.RadarOnly, NewAlbum);

        Assert.Multiple(async () =>
        {
            Assert.That(result.Found, Has.Count.EqualTo(1));
            Assert.That(await rig.AlbumsAsync(), Is.Empty);
        });
    }

    [Test]
    public async Task SwitchedOffInPrivacyTheSubscriptionsOnlyShowTheirNewReleases()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Discography.Metadata.Services.SetSubscriptionDownloadsEnabled(false);

        var result = await rig.FindAsync(FollowMode.AutoDownload, NewAlbum);

        Assert.Multiple(async () =>
        {
            Assert.That(result.Found, Has.Count.EqualTo(1));
            Assert.That(await rig.AlbumsAsync(), Is.Empty);
            Assert.That((await rig.ReleaseAsync(NewAlbum.Id)).AutoState, Is.Null);
        });
    }

    [Test]
    public async Task OnMobileDataTheDownloadWaitsForWifiWhateverThePreferencesSay()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.FindAsync(FollowMode.AutoDownload, NewAlbum);
        var album = (await rig.AlbumsAsync()).Single();
        var coordinator = rig.Discography.Work.Coordinator;

        rig.Discography.Work.Network.IsUnmetered = false;
        await coordinator.SetWifiOnlyAsync(true);
        await coordinator.SetWifiOnlyAsync(false);
        await coordinator.AllowMobileAsync(album.Id);
        await coordinator.ScheduleAsync(force: true);

        var tracks = await rig.TracksOfAsync(album.Id);
        Assert.Multiple(() =>
        {
            Assert.That(tracks.Select(t => t.WifiOnly), Is.All.True, "«Только по Wi-Fi» switched off does not take the subscription off Wi-Fi");
            Assert.That(tracks.Select(t => (t.State, t.Reason)), Is.All.EqualTo((DownloadState.WaitingForNetwork, DownloadReason.WifiRequired)));
            Assert.That(PocketMusic.Texts.DownloadTexts.Status(tracks[0]), Is.EqualTo("Ждёт Wi-Fi"));
            Assert.That(DownloadActions.For(tracks[0]), Does.Not.Contain(DownloadAction.DownloadOverMobile));
        });
    }

    [Test]
    public async Task WithSpaceForOneTrackButNotForTheAlbumTheTracksWaitTogether()
    {
        await using var rig = await Rig.CreateAsync();
        rig.CopyTracks = 3;
        rig.Discography.Work.Files.Free = _ => 1_000;
        await rig.FindAsync(FollowMode.AutoDownload, 3, NewAlbum);
        var album = (await rig.AlbumsAsync()).Single();
        var tracks = await rig.TracksOfAsync(album.Id);
        var coordinator = rig.Discography.Work.Coordinator;

        rig.Discography.Work.Files.Free = _ => SpacePolicy.Required(SpacePolicy.ExpectedSize(tracks[0])) + 1;
        await coordinator.RecheckAsync();
        var one = await rig.TracksOfAsync(album.Id);
        rig.Discography.Work.Files.Free = _ => SpacePolicy.Required(tracks.Sum(SpacePolicy.ExpectedSize)) + 1;
        await coordinator.RecheckAsync();
        var all = await rig.TracksOfAsync(album.Id);

        Assert.Multiple(() =>
        {
            Assert.That(tracks, Has.Count.EqualTo(3));
            Assert.That(tracks.Select(t => (t.State, t.Reason)), Is.All.EqualTo((DownloadState.WaitingForUser, DownloadReason.LowSpace)),
                "they wait from the moment they are queued");
            Assert.That(one.Select(t => t.State), Is.All.EqualTo(DownloadState.WaitingForUser), "the space of one track is not the space of the album");
            Assert.That(all.Select(t => t.State), Is.All.EqualTo(DownloadState.Queued));
        });
    }

    [Test]
    public async Task ARetriedAlbumStaysADownloadOfTheSubscription()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.FindAsync(FollowMode.AutoDownload, NewAlbum);
        var album = (await rig.AlbumsAsync()).Single();
        await rig.Discography.Work.Library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE download_job SET state='failed', reason='no_matching_copy' WHERE id=@id OR parent_id=@id", ("@id", album.Id)));

        await rig.Discography.Downloads.RetryAsync((await rig.Jobs.GetAsync(album.Id))!);

        var retried = (await rig.Jobs.GetAsync(album.Id))!;
        var tracks = await rig.TracksOfAsync(album.Id);
        Assert.Multiple(() =>
        {
            Assert.That(retried.Discography?.Subscription, Is.True);
            Assert.That(PocketMusic.Texts.DownloadTexts.SourceLine(retried), Does.StartWith("Подписка · "));
            Assert.That(tracks, Is.Not.Empty);
            Assert.That(tracks.Select(t => (t.Discography?.Subscription, t.WifiOnly)), Is.All.EqualTo(((bool?)true, true)));
        });
    }

    [Test]
    public async Task WithoutTheSpaceTheDownloadWaitsWithLowSpaceAndNothingIsRemoved()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Discography.Work.Files.Free = _ => 1_000;

        await rig.FindAsync(FollowMode.AutoDownload, NewAlbum);

        var album = (await rig.AlbumsAsync()).Single();
        var tracks = await rig.TracksOfAsync(album.Id);
        Assert.Multiple(() =>
        {
            Assert.That(tracks.Select(t => (t.State, t.Reason)), Is.All.EqualTo((DownloadState.WaitingForUser, DownloadReason.LowSpace)));
            Assert.That(DownloadActions.SectionOf(tracks[0]), Is.EqualTo(DownloadSection.Waiting));
            Assert.That(DownloadActions.For(tracks[0]), Does.Contain(DownloadAction.FreeSpace));
            Assert.That(PocketMusic.Texts.DownloadTexts.ActionLabel(DownloadAction.FreeSpace), Is.EqualTo("Освободить место"));
        });
    }

    [Test]
    public async Task AReleaseWithoutASourceGoesToTheWishlistFromTheSubscription()
    {
        await using var rig = await Rig.CreateAsync();
        var nowhere = new Group("group-nowhere", "Nowhere To Be Found", "2026-03-01");

        await rig.FindAsync(FollowMode.AutoDownload, nowhere);

        var wished = (await rig.Discography.Wishlist.ListAsync()).Single();
        Assert.Multiple(async () =>
        {
            Assert.That(await rig.AlbumsAsync(), Is.Empty);
            Assert.That((wished.Title, wished.Origin, wished.SearchState), Is.EqualTo(("Nowhere To Be Found", "subscription", WishlistSearchState.NoSource)));
            Assert.That((await rig.ReleaseAsync(nowhere.Id)).AutoState, Is.EqualTo("wishlist"));
        });
    }

    [Test]
    public async Task TheAutomaticDownloadsGoToAnOrdinaryBackgroundJobBesideTheOwnersDownloads()
    {
        await using var rig = await Rig.CreateAsync();
        var work = rig.Discography.Work.Work;
        work.Result = ScheduleResult.NotVisible;
        await rig.Discography.Work.EnqueueTrackAsync("vid1", "Track");

        await rig.FindAsync(FollowMode.AutoDownload, NewAlbum);
        var hidden = work.AutomaticScheduled.Count;
        work.Result = ScheduleResult.Accepted;
        work.Scheduled.Clear();
        await rig.Discography.Work.Coordinator.ScheduleAsync();

        Assert.Multiple(() =>
        {
            Assert.That(hidden, Is.GreaterThanOrEqualTo(1), "a hidden app with an owner's download waiting does not hold the subscription");
            Assert.That(work.Scheduled, Has.Count.EqualTo(1), "the owner's download goes to the user-initiated job");
            Assert.That(work.AutomaticScheduled, Has.Count.GreaterThan(hidden), "the subscription goes to its own job also while the app is visible");
        });
    }

    [Test]
    public async Task AnOwnersDownloadIsNotMovedToTheBackgroundJob()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Discography.Work.Work.Result = ScheduleResult.NotVisible;

        await rig.Discography.Work.EnqueueTrackAsync("vid1", "Track");

        Assert.That(rig.Discography.Work.Work.AutomaticScheduled, Is.Empty);
    }

    private static Task PendingAsync(Rig rig, long artist, Group group) => rig.Discography.Work.Library.Writer.ExecuteAsync(c => c.Execute("""
        INSERT INTO follow_release(artist_id,release_key,title,types,first_release_date,found_at,is_new) VALUES(@id,@key,@title,1,@date,@now,1)
        """, ("@id", artist), ("@key", group.Id), ("@title", group.Title), ("@date", group.Date),
        ("@now", rig.Discography.Work.Library.Time.GetUtcNow().ToUnixTimeMilliseconds())));
}
