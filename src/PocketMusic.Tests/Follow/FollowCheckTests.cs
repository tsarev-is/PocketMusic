using System.Net;
using PocketMusic.Core.Acquisition.Follow;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Tests.Metadata;
using static PocketMusic.Tests.Follow.FollowAnswers;

namespace PocketMusic.Tests.Follow;

public sealed class FollowCheckTests
{
    [Test]
    public async Task TheFirstCheckLearnsTheReleasesAndFindsNothingNew()
    {
        await using var rig = await FollowRig.CreateAsync();
        var followed = await rig.Follows.FollowAsync(new FollowTarget("Radiohead", Mbid: Radiohead));
        var recent = new Group("group-recent", "Recent", "2026-02-27");
        ReleaseGroups(rig.Web, [OkComputer, recent]);

        var result = await rig.Check.RunAsync(default);

        var state = rig.Follows.Find(followed.Id)!;
        Assert.Multiple(async () =>
        {
            Assert.That(result.Outcome, Is.EqualTo(FollowCheckOutcome.Done));
            Assert.That(result.Found, Is.Empty, "a release of the last days the first check finds is already out when the owner subscribes");
            Assert.That((await rig.Follows.ReleasesAsync(followed.Id)).Select(r => r.Title), Is.EquivalentTo(new[] { "OK Computer", "Recent" }));
            Assert.That(state.CheckState, Is.EqualTo(FollowCheckState.Checked));
            Assert.That(state.LastOkAt, Is.EqualTo(rig.Time.GetUtcNow()));
            Assert.That(PocketMusic.Texts.FollowTexts.Check(state, rig.Time.GetUtcNow()), Does.StartWith("Проверено сегодня, "));
        });
    }

    [Test]
    public async Task AnAlbumOutYesterdayIsANewReleaseMarkedNewInTheDiscography()
    {
        await using var rig = await FollowRig.CreateAsync();
        var followed = await rig.FollowAndLearnAsync(OkComputer);
        rig.NextDay();
        var album = new Group("group-new", "New Album", "2026-03-01");
        ReleaseGroups(rig.Web, [OkComputer, album]);

        var result = await rig.Check.RunAsync(default);

        Assert.Multiple(async () =>
        {
            Assert.That(result.Found.Select(r => (r.Artist, r.Title, r.IsNew)), Is.EqualTo(new[] { ("Radiohead", "New Album", true) }));
            Assert.That(rig.Follows.IsNew("group-new"), Is.True);
            Assert.That(rig.Follows.IsNew(OkComputer.Id), Is.False);
            Assert.That((await rig.Follows.NewReleasesAsync()).Select(r => r.Key), Is.EqualTo(new[] { "group-new" }));
            Assert.That(PocketMusic.Texts.FollowTexts.Notification(result.Found), Is.EqualTo("Radiohead · New Album"));
        });

        rig.Time.Advance(TimeSpan.FromDays(15));
        await rig.Follows.LoadAsync();
        Assert.That(rig.Follows.IsNew("group-new"), Is.False, "the mark goes after 14 days");
        _ = followed;
    }

    [Test]
    public async Task AnOldReleaseFoundLaterOnlyJoinsTheDiscography()
    {
        await using var rig = await FollowRig.CreateAsync();
        var followed = await rig.FollowAndLearnAsync(OkComputer);
        rig.NextDay();
        var old = new Group("group-old", "Found Late", "2023-04-01");
        ReleaseGroups(rig.Web, [OkComputer, old]);

        var result = await rig.Check.RunAsync(default);

        Assert.Multiple(async () =>
        {
            Assert.That(result.Found, Is.Empty);
            Assert.That((await rig.Follows.ReleasesAsync(followed.Id)).Single(r => r.Key == "group-old").IsNew, Is.False);
            Assert.That(rig.Follows.IsNew("group-old"), Is.False);
            Assert.That(rig.Metadata.Cache.TryGetAsync("musicbrainz", $"discography:{Radiohead}:website-default:100:0").Result?.Payload,
                Does.Contain("Found Late"), "the check keeps its answer where the discography reads it");
        });
    }

    [Test]
    public async Task AReleaseOfTheFutureIsNotRecordedUntilItIsOut()
    {
        await using var rig = await FollowRig.CreateAsync();
        var followed = await rig.FollowAndLearnAsync(OkComputer);
        rig.NextDay();
        var announced = new Group("group-next", "Announced", "2026-03-10");
        ReleaseGroups(rig.Web, [OkComputer, announced]);

        var early = await rig.Check.RunAsync(default);
        rig.Time.Advance(TimeSpan.FromDays(9));
        var out_ = await rig.Check.RunAsync(default);

        Assert.Multiple(() =>
        {
            Assert.That(early.Found, Is.Empty);
            Assert.That(out_.Found.Select(r => r.Title), Is.EqualTo(new[] { "Announced" }), "out on its day, it is new");
        });
        _ = followed;
    }

    [Test]
    public async Task MusicBrainzAnswering503MarksTheCheckFailedAndASoonRunRepeatsIt()
    {
        await using var rig = await FollowRig.CreateAsync();
        var followed = await rig.FollowAndLearnAsync(OkComputer);
        var learned = rig.Time.GetUtcNow();
        rig.NextDay();
        rig.Web.Status(u => u.AbsolutePath == "/ws/2/release-group", HttpStatusCode.ServiceUnavailable);

        var failed = await rig.Check.RunAsync(default);
        var state = rig.Follows.Find(followed.Id)!;

        Assert.Multiple(() =>
        {
            Assert.That(failed.Outcome, Is.EqualTo(FollowCheckOutcome.Deferred), "the job runs again soon");
            Assert.That(state.CheckState, Is.EqualTo(FollowCheckState.Failed));
            Assert.That(state.LastOkAt, Is.EqualTo(learned), "the last good check stays");
            Assert.That(PocketMusic.Texts.FollowTexts.Check(state, rig.Time.GetUtcNow()), Does.StartWith("Последняя проверка не удалась · сегодня, "));
        });

        rig.NextDay();
        ReleaseGroups(rig.Web, [OkComputer, new Group("group-new", "New Album", "2026-03-02")]);
        var repeated = await rig.Check.RunAsync(default);
        Assert.Multiple(() =>
        {
            Assert.That(repeated.Found.Select(r => r.Title), Is.EqualTo(new[] { "New Album" }));
            Assert.That(rig.Follows.Find(followed.Id)!.CheckState, Is.EqualTo(FollowCheckState.Checked));
        });
    }

    [Test]
    public async Task AnArtistCheckedInTheLast20HoursIsNotAskedAgain()
    {
        await using var rig = await FollowRig.CreateAsync();
        await rig.FollowAndLearnAsync(OkComputer);
        var browses = Browses(rig.Web);

        rig.Time.Advance(TimeSpan.FromHours(19));
        await rig.Check.RunAsync(default);
        Assert.That(Browses(rig.Web), Is.EqualTo(browses));

        rig.Time.Advance(TimeSpan.FromHours(2));
        await rig.Check.RunAsync(default);
        Assert.That(Browses(rig.Web), Is.EqualTo(browses + 1));
    }

    [Test]
    public async Task SwitchedOffInPrivacyTheCheckSendsNothing()
    {
        await using var rig = await FollowRig.CreateAsync();
        await rig.Follows.FollowAsync(new FollowTarget("Radiohead", Mbid: Radiohead));
        ReleaseGroups(rig.Web, [OkComputer]);
        rig.Metadata.Services.SetNewReleasesEnabled(false);

        var result = await rig.Check.RunAsync(default);

        Assert.Multiple(async () =>
        {
            Assert.That(result.Outcome, Is.EqualTo(FollowCheckOutcome.Disabled));
            Assert.That(rig.Web.Requests, Is.Empty);
            Assert.That(await rig.Metadata.Journal.ReadAsync(), Is.Empty);
        });
    }

    [Test]
    public async Task TheCheckIsWrittenToTheJournalAsSimilarityAndNewReleases()
    {
        await using var rig = await FollowRig.CreateAsync();
        await rig.FollowAndLearnAsync(OkComputer);

        var entries = await rig.Metadata.Journal.ReadAsync();

        Assert.Multiple(() =>
        {
            Assert.That(entries, Is.Not.Empty);
            Assert.That(entries.Select(e => (e.Operation, e.Provider)), Is.All.EqualTo((OutboundOperation.NewReleases, OutboundProvider.MusicBrainz)));
            Assert.That(ViewModels.OutboundLogViewModel.Format(entries[0], default).Text, Does.Contain("Похожесть и новые релизы"));
            Assert.That(rig.Web.Requests.Select(r => r.Uri.Query), Has.All.Contain("artist=" + Radiohead),
                "only the MBID of the artist is sent");
        });
    }

    [Test]
    public async Task WithoutWifiOrWhileMusicPlaysTheCheckWaits()
    {
        await using var rig = await FollowRig.CreateAsync();
        var followed = await rig.Follows.FollowAsync(new FollowTarget("Radiohead", Mbid: Radiohead));
        ReleaseGroups(rig.Web, [OkComputer]);

        rig.Network.IsUnmetered = false;
        var mobile = await rig.Check.RunAsync(default);
        rig.Network.IsUnmetered = true;
        rig.Playing.Play(1);
        var playing = await rig.Check.RunAsync(default);

        Assert.Multiple(() =>
        {
            Assert.That(mobile.Outcome, Is.EqualTo(FollowCheckOutcome.Deferred));
            Assert.That(playing.Outcome, Is.EqualTo(FollowCheckOutcome.Deferred));
            Assert.That(rig.Web.Requests, Is.Empty);
            Assert.That(rig.Follows.Find(followed.Id)!.CheckState, Is.EqualTo(FollowCheckState.NotChecked));
        });
    }

    [Test]
    public async Task AnArtistWithoutMbidIsNotSearchedByNameAndWaitsForTheChoiceOfTheOwner()
    {
        await using var rig = await FollowRig.CreateAsync();
        var channel = await rig.Follows.FollowAsync(new FollowTarget("Radiohead", Source: "YouTubeMusic", SourceId: "UCradiohead"));
        var named = await rig.Follows.FollowAsync(new FollowTarget("Muse"));
        rig.Web.Json(u => u.AbsolutePath == "/ws/2/artist", MusicBrainzAnswers.Read("artist-search-radiohead.json"));

        var result = await rig.Check.RunAsync(default);

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(FollowCheckOutcome.Done));
            Assert.That(rig.Web.Requests, Is.Empty, "neither the name nor the channel leaves the phone");
            Assert.That(rig.Follows.Find(channel.Id)!.CheckState, Is.EqualTo(FollowCheckState.NeedsChoice));
            Assert.That(rig.Follows.Find(named.Id)!.CheckState, Is.EqualTo(FollowCheckState.NeedsChoice));
            Assert.That(rig.Metadata.Library.Read(c => c.Scalar<string>("SELECT mbid FROM artist WHERE id=@id", ("@id", channel.Id))), Is.Null);
        });
    }

    [Test]
    public async Task AnArtistChosenLaterIsCheckedByTheChosenMbidOnly()
    {
        await using var rig = await FollowRig.CreateAsync();
        var followed = await rig.Follows.FollowAsync(new FollowTarget("Radiohead"));
        await rig.Check.RunAsync(default);

        await rig.Follows.ChooseArtistAsync(followed.Id, Radiohead);
        ReleaseGroups(rig.Web, [OkComputer]);
        await rig.Check.RunAsync(default);

        Assert.Multiple(async () =>
        {
            Assert.That(rig.Follows.Find(followed.Id)!.CheckState, Is.EqualTo(FollowCheckState.Checked));
            Assert.That((await rig.Follows.ReleasesAsync(followed.Id)).Select(r => r.Title), Is.EqualTo(new[] { "OK Computer" }));
            Assert.That(rig.Web.Requests.Select(r => (r.Uri.AbsolutePath, r.Uri.Query.Contains("artist=" + Radiohead, StringComparison.Ordinal))),
                Is.All.EqualTo(("/ws/2/release-group", true)), "only the browse by the MBID, never a search by the name");
        });
    }

    [Test]
    public async Task ASubscriptionWithoutACachedDiscographyFindsAReleaseOutTheNextDay()
    {
        await using var rig = await FollowRig.CreateAsync();
        var followed = await rig.Follows.FollowAsync(new FollowTarget("Radiohead", Mbid: Radiohead));
        rig.NextDay();
        // The first check comes a day after the subscription: what came out since it is new, what was out before is not.
        ReleaseGroups(rig.Web, [OkComputer, new Group("group-before", "Before", "2026-02-27"), new Group("group-new", "Next Day", "2026-03-02")]);

        var result = await rig.Check.RunAsync(default);

        Assert.Multiple(async () =>
        {
            Assert.That(result.Found.Select(r => r.Title), Is.EqualTo(new[] { "Next Day" }));
            Assert.That((await rig.Follows.ReleasesAsync(followed.Id)).Select(r => (r.Title, r.IsNew)),
                Is.EquivalentTo(new[] { ("OK Computer", false), ("Before", false), ("Next Day", true) }));
        });
    }

    [Test]
    public async Task AReleaseOfAYearOrAMonthIsNewOnlyWhenItsWholeDateBeganWithinTheWindow()
    {
        await using var rig = await FollowRig.CreateAsync();
        var followed = await rig.FollowAndLearnAsync(OkComputer);
        rig.NextDay();
        // 2 March 2026: «2026» began in January (too old to tell yet), «2026-02» began a month ago, «2026-03» began this month.
        ReleaseGroups(rig.Web, [OkComputer, new Group("group-year", "Year", "2026"), new Group("group-feb", "February", "2026-02"),
            new Group("group-march", "March", "2026-03"), new Group("group-old-year", "Old Year", "2024")]);

        var result = await rig.Check.RunAsync(default);
        var releases = await rig.Follows.ReleasesAsync(followed.Id);

        Assert.Multiple(() =>
        {
            Assert.That(result.Found.Select(r => r.Title), Is.EqualTo(new[] { "March" }));
            Assert.That(releases.Select(r => (r.Title, r.IsNew)), Is.EquivalentTo(new[] { ("OK Computer", false), ("March", true), ("Old Year", false) }),
                "«2026» and «2026-02» are partly within the 14 days: they wait until the date can tell");
        });

        rig.Time.Advance(TimeSpan.FromDays(400));
        await rig.Check.RunAsync(default);
        Assert.That((await rig.Follows.ReleasesAsync(followed.Id)).Where(r => r.Key is "group-year" or "group-feb").Select(r => r.IsNew),
            Is.EqualTo(new[] { false, false }), "once the whole date is past the window they join the discography, not as new");
    }

    [Test]
    public async Task AFailureOfOneArtistLeavesTheOthersDueForTheNextRun()
    {
        await using var rig = await FollowRig.CreateAsync();
        const string muse = "9c9f1380-2516-4fc9-a3e6-f9f61941d090";
        var first = await rig.Follows.FollowAsync(new FollowTarget("Radiohead", Mbid: Radiohead));
        var second = await rig.Follows.FollowAsync(new FollowTarget("Muse", Mbid: muse));
        rig.Web.Status(u => u.AbsolutePath == "/ws/2/release-group" && u.Query.Contains(Radiohead, StringComparison.Ordinal), HttpStatusCode.ServiceUnavailable);
        ReleaseGroups(rig.Web, [new Group("group-muse", "Showbiz", "1999-10-04")], muse);

        var failed = await rig.Check.RunAsync(default);

        Assert.Multiple(() =>
        {
            Assert.That(failed.Outcome, Is.EqualTo(FollowCheckOutcome.Deferred));
            Assert.That(rig.Follows.Find(first.Id)!.CheckState, Is.EqualTo(FollowCheckState.Failed));
            Assert.That(rig.Follows.Find(second.Id)!.CheckState, Is.EqualTo(FollowCheckState.NotChecked), "not asked, not marked failed");
            Assert.That(rig.Web.Requests.Count(r => r.Uri.Query.Contains(muse, StringComparison.Ordinal)), Is.Zero);
        });

        // The run the job asks for soon: the failed artist waits its interval, the other one is checked.
        rig.Time.Advance(TimeSpan.FromMinutes(30));
        var next = await rig.Check.RunAsync(default);
        Assert.Multiple(() =>
        {
            Assert.That(next.Outcome, Is.EqualTo(FollowCheckOutcome.Done));
            Assert.That(rig.Follows.Find(second.Id)!.CheckState, Is.EqualTo(FollowCheckState.Checked));
        });
    }

    [Test]
    public async Task FoundReleasesWaitInTheLibraryUntilTheNotificationTellsThem()
    {
        await using var rig = await FollowRig.CreateAsync();
        await rig.FollowAndLearnAsync(OkComputer);
        rig.NextDay();
        ReleaseGroups(rig.Web, [OkComputer, new Group("group-new", "New Album", "2026-03-02")]);
        var status = new Shell.ShellHarness.ReadyStatus();
        var told = new List<string>();

        // The run is stopped after the check (the system stopped the job before the notification): the release is told by the next run.
        using (var stop = new CancellationTokenSource())
        {
            var cut = await FollowCheckJob.RunAsync(status, _ => Task.CompletedTask, rig.Check, rig.Follows, _ => throw new OperationCanceledException(), stop.Token)
                .ContinueWith(t => t.IsCanceled || t.IsFaulted);
            Assert.That(cut, Is.True);
        }

        var first = await FollowCheckJob.RunAsync(status, _ => Task.CompletedTask, rig.Check, rig.Follows, found => told.AddRange(found.Select(r => r.Title)), default);
        var second = await FollowCheckJob.RunAsync(status, _ => Task.CompletedTask, rig.Check, rig.Follows, found => told.AddRange(found.Select(r => r.Title)), default);

        Assert.Multiple(() =>
        {
            Assert.That(told, Is.EqualTo(new[] { "New Album" }), "told once, by the run after the one cut short");
            Assert.That((first, second), Is.EqualTo((false, false)));
        });
    }

    [Test]
    public async Task AJobThatStartsTheProcessWaitsForTheLibraryAndAsksAgainWhenItDoesNotStartInTime()
    {
        await using var rig = await FollowRig.CreateAsync();
        await rig.Follows.FollowAsync(new FollowTarget("Radiohead", Mbid: Radiohead));
        ReleaseGroups(rig.Web, [OkComputer]);
        var status = new Shell.ShellHarness.ReadyStatus();
        status.Set(Core.Library.CollectionStatus.Starting);
        var reconciled = new TaskCompletionSource();

        var run = FollowCheckJob.RunAsync(status, _ => reconciled.Task, rig.Check, rig.Follows, _ => { }, default);
        await Task.Delay(50);
        Assert.That(run.IsCompleted, Is.False, "the start of the library is waited for");
        status.Set(Core.Library.CollectionStatus.Ready);
        await Task.Delay(50);
        Assert.That(Browses(rig.Web), Is.Zero, "nothing is checked before the reconciliation");
        reconciled.SetResult();
        Assert.That(await run, Is.False);
        Assert.That(Browses(rig.Web), Is.EqualTo(1));

        var slow = new Shell.ShellHarness.ReadyStatus();
        slow.Set(Core.Library.CollectionStatus.Starting);
        var late = await FollowCheckJob.RunAsync(slow, _ => Task.CompletedTask, rig.Check, rig.Follows, _ => { }, default, TimeSpan.FromMilliseconds(50));
        var noAccess = new Shell.ShellHarness.ReadyStatus();
        noAccess.Set(Core.Library.CollectionStatus.WaitingForAccess);
        var skipped = await FollowCheckJob.RunAsync(noAccess, _ => Task.CompletedTask, rig.Check, rig.Follows, _ => { }, default);
        Assert.Multiple(() =>
        {
            Assert.That(late, Is.True, "a start that takes too long asks for another run");
            Assert.That(skipped, Is.False);
        });
    }
}
