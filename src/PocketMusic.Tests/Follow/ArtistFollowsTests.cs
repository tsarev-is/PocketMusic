using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Acquisition.Follow;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Tests.Follow;

public sealed class ArtistFollowsTests
{
    [Test]
    public async Task ANewSubscriptionIsRadarOnlyForAlbumsAndEp()
    {
        await using var rig = await FollowRig.CreateAsync();
        var local = await FollowAnswers.ArtistAsync(rig.Metadata.Library.Writer, "Radiohead");

        var followed = await rig.Follows.FollowAsync(new FollowTarget("Radiohead", local));

        Assert.Multiple(() =>
        {
            Assert.That(followed.Id, Is.EqualTo(local), "the artist of the collection is followed, not a new one");
            Assert.That(followed.Mode, Is.EqualTo(FollowMode.RadarOnly));
            Assert.That(followed.Types, Is.EqualTo(ReleaseTypes.Album | ReleaseTypes.Ep));
            Assert.That(followed.SinceDate, Is.Null);
            Assert.That(followed.FollowedAt, Is.EqualTo(rig.Time.GetUtcNow()));
            Assert.That(rig.Follows.Find(local), Is.Not.Null);
        });
    }

    [Test]
    public async Task AnArtistOfTheNetworkIsAddedWithTheChosenMbidAndFollowedOnce()
    {
        await using var rig = await FollowRig.CreateAsync();

        var followed = await rig.Follows.FollowAsync(new FollowTarget("Radiohead", Mbid: FollowAnswers.Radiohead, Source: "YouTubeMusic", SourceId: "UCradiohead"));
        var again = await rig.Follows.FollowAsync(new FollowTarget("Radiohead", Source: "YouTubeMusic", SourceId: "UCradiohead"));

        var row = rig.Metadata.Library.Read(c => c.Query("SELECT mbid, follow_source, follow_source_id, followed FROM artist WHERE id=@id",
            r => (Mbid: r.GetString(0), Source: r.GetString(1), SourceId: r.GetString(2), Followed: r.GetInt64(3)), ("@id", followed.Id)).Single());
        Assert.Multiple(() =>
        {
            Assert.That(row, Is.EqualTo((FollowAnswers.Radiohead, "YouTubeMusic", "UCradiohead", 1L)));
            Assert.That(again.Id, Is.EqualTo(followed.Id), "the page of the source finds the same artist");
            Assert.That(rig.Follows.Find(new FollowTarget("Radiohead", Mbid: FollowAnswers.Radiohead))?.Id, Is.EqualTo(followed.Id));
            Assert.That(rig.Metadata.Library.Read(c => c.Scalar<long>("SELECT count(*) FROM artist")), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task TheReleasesOfTheDiscographyOnThePhoneAreKnownAtOnceWithoutTheNetwork()
    {
        await using var rig = await FollowRig.CreateAsync();
        FollowAnswers.ReleaseGroups(rig.Web, [FollowAnswers.OkComputer, FollowAnswers.KidA]);
        await rig.Metadata.Client.BrowseDiscographyAsync(FollowAnswers.Radiohead, false, default);
        var asked = rig.Web.Requests.Count;

        var followed = await rig.Follows.FollowAsync(new FollowTarget("Radiohead", Mbid: FollowAnswers.Radiohead));

        Assert.Multiple(async () =>
        {
            Assert.That(rig.Web.Requests, Has.Count.EqualTo(asked), "a subscription sends nothing");
            Assert.That((await rig.Follows.ReleasesAsync(followed.Id)).Select(r => (r.Title, r.IsNew)),
                Is.EqualTo(new[] { ("OK Computer", false), ("Kid A", false) }));
        });
    }

    [Test]
    public async Task UndoOfAnUnfollowBringsBackTheModeAndTheTypes()
    {
        await using var rig = await FollowRig.CreateAsync();
        var followed = await rig.FollowAndLearnAsync(FollowAnswers.OkComputer, FollowAnswers.KidA);
        await rig.Follows.SetModeAsync(followed.Id, FollowMode.AutoDownload);
        var chosen = await rig.Follows.SetTypesAsync(followed.Id, ReleaseTypes.Album | ReleaseTypes.Single);

        var previous = await rig.Follows.UnfollowAsync(followed.Id);
        Assert.That(rig.Follows.Find(followed.Id), Is.Null);
        await rig.Follows.RestoreAsync(previous!);

        var restored = rig.Follows.Find(followed.Id)!;
        Assert.Multiple(() =>
        {
            Assert.That(restored.Mode, Is.EqualTo(FollowMode.AutoDownload));
            Assert.That(restored.Types, Is.EqualTo(ReleaseTypes.Album | ReleaseTypes.Single));
            Assert.That(restored.SinceTitle, Is.EqualTo(chosen!.SinceTitle));
            Assert.That(restored.SinceDate, Is.EqualTo("2000-10-02"));
        });
    }

    [Test]
    public async Task UndoAfterACleanupRemovedTheArtistFollowsItAgainByItsIdentity()
    {
        await using var rig = await FollowRig.CreateAsync();
        var followed = await rig.FollowAndLearnAsync(FollowAnswers.OkComputer);
        await rig.Follows.SetTypesAsync(followed.Id, ReleaseTypes.Album | ReleaseTypes.Live);
        var previous = (await rig.Follows.UnfollowAsync(followed.Id))!;
        var writer = rig.Metadata.Library.Writer;

        // The cleanup of the library removes the artist without tracks; SQLite gives its ID to the next artist.
        await writer.ExecuteAsync(c => c.Execute("DELETE FROM artist WHERE id=@id", ("@id", followed.Id)));
        await writer.ExecuteAsync(c => c.Execute("INSERT INTO artist(id,name,name_norm,sort_name) VALUES(@id,'Muse','muse','muse')", ("@id", followed.Id)));
        var restored = await rig.Follows.RestoreAsync(previous);

        Assert.Multiple(() =>
        {
            Assert.That(restored, Is.Not.Null);
            Assert.That(restored!.Id, Is.Not.EqualTo(followed.Id));
            Assert.That((restored.Name, restored.Mbid, restored.Types), Is.EqualTo(("Radiohead", (string?)FollowAnswers.Radiohead, ReleaseTypes.Album | ReleaseTypes.Live)));
            Assert.That(rig.Metadata.Library.Read(c => c.Scalar<long>("SELECT followed FROM artist WHERE id=@id", ("@id", followed.Id))), Is.Zero,
                "the artist that took the ID is not followed");
            Assert.That(rig.Follows.Current.Select(a => a.Name), Is.EqualTo(new[] { "Radiohead" }));
        });
    }

    [Test]
    public async Task DifferentMusicBrainzArtistsSharingAPageHaveIndependentSubscriptions()
    {
        await using var rig = await FollowRig.CreateAsync();
        var first = new FollowTarget("Nirvana", Mbid: "us", Source: "YouTubeMusic", SourceId: "shared");
        var second = first with { Mbid = "uk" };
        var us = await rig.Follows.FollowAsync(first);
        Assert.That(rig.Follows.Find(second), Is.Null);
        var uk = await rig.Follows.FollowAsync(second);
        Assert.That(uk.Id, Is.Not.EqualTo(us.Id));
        Assert.That(uk.Mbid, Is.EqualTo("uk"));
        Assert.That(uk.SourceId, Is.Null);
        Assert.That(rig.Follows.Find(first)?.Id, Is.EqualTo(us.Id));
        Assert.That(rig.Follows.Find(second)?.Id, Is.EqualTo(uk.Id));
        Assert.That((await rig.Follows.FollowAsync(first with { Mbid = null })).Id, Is.EqualTo(us.Id));
    }

    [Test]
    public async Task TransferredChannelCannotOverrideAConflictingMusicBrainzArtist()
    {
        await using var rig = await FollowRig.CreateAsync();
        var first = await rig.Follows.FollowAsync(new FollowTarget("Nirvana", Mbid: "us"));
        await rig.Metadata.Library.Writer.ExecuteAsync(c => c.Execute(
            "INSERT INTO transfer_follow_channel VALUES(@id,'shared')", ("@id", first.Id)));
        var second = await rig.Follows.FollowAsync(new FollowTarget("Nirvana", Mbid: "uk", Source: "YouTubeMusic", SourceId: "shared"));
        Assert.That(second.Id, Is.Not.EqualTo(first.Id));
        Assert.That(second.Mbid, Is.EqualTo("uk"));
        Assert.That(second.SourceId, Is.Null);
    }

    [Test]
    public async Task ArtistsOfOneNameWithOtherIdentifiersAreDistinctSubscriptions()
    {
        await using var rig = await FollowRig.CreateAsync();
        var first = await rig.Follows.FollowAsync(new FollowTarget("Nirvana", Source: "YouTubeMusic", SourceId: "UCnirvana-us"));
        var second = await rig.Follows.FollowAsync(new FollowTarget("Nirvana", Source: "YouTubeMusic", SourceId: "UCnirvana-uk"));
        var byMbid = await rig.Follows.FollowAsync(new FollowTarget("Nirvana", Mbid: "5b11f4ce-a62d-471e-81fc-a69a8278c7da"));
        var again = await rig.Follows.FollowAsync(new FollowTarget("Nirvana", Source: "YouTubeMusic", SourceId: "UCnirvana-uk"));

        Assert.Multiple(() =>
        {
            Assert.That(new[] { first.Id, second.Id, byMbid.Id }.Distinct().Count(), Is.EqualTo(3));
            Assert.That(again.Id, Is.EqualTo(second.Id));
            Assert.That(rig.Follows.Find(first.Id)!.SourceId, Is.EqualTo("UCnirvana-us"), "the source of a subscription is not overwritten");
            Assert.That(rig.Follows.Find(new FollowTarget("Nirvana", Source: "YouTubeMusic", SourceId: "UCnirvana-us"))!.Id, Is.EqualTo(first.Id));
            Assert.That(rig.Follows.Current, Has.Count.EqualTo(3));
        });
    }

    [Test]
    public async Task TwoTypesSwitchedOneRightAfterTheOtherAreBothKept()
    {
        await using var rig = await FollowRig.CreateAsync();
        var followed = await rig.Follows.FollowAsync(new FollowTarget("Radiohead", Mbid: FollowAnswers.Radiohead));

        // Neither tap waits for the other to be written and read back.
        await Task.WhenAll(rig.Follows.ToggleTypeAsync(followed.Id, ReleaseTypes.Single), rig.Follows.ToggleTypeAsync(followed.Id, ReleaseTypes.Live),
            rig.Follows.ToggleTypeAsync(followed.Id, ReleaseTypes.Ep));
        await rig.Follows.LoadAsync();

        Assert.That(rig.Follows.Find(followed.Id)!.Types, Is.EqualTo(ReleaseTypes.Album | ReleaseTypes.Single | ReleaseTypes.Live));
    }

    [Test]
    public async Task SwitchingTheAutomaticDownloadsOnRemembersTheLastKnownRelease()
    {
        await using var rig = await FollowRig.CreateAsync();
        var followed = await rig.FollowAndLearnAsync(FollowAnswers.OkComputer, FollowAnswers.KidA);

        var auto = await rig.Follows.SetModeAsync(followed.Id, FollowMode.AutoDownload);
        var radar = await rig.Follows.SetModeAsync(followed.Id, FollowMode.RadarOnly);

        Assert.Multiple(() =>
        {
            Assert.That((auto!.SinceTitle, auto.SinceDate), Is.EqualTo(("Kid A", "2000-10-02")));
            Assert.That(PocketMusic.Texts.FollowTexts.Since(auto), Is.EqualTo("Будут скачиваться релизы, вышедшие после «Kid A»"));
            Assert.That((radar!.SinceTitle, radar.SinceDate), Is.EqualTo(((string?)null, (string?)null)));
        });
    }

    [Test]
    public async Task WithoutAKnownReleaseTheAutomaticDownloadsTakeWhatComesOutAfterToday()
    {
        await using var rig = await FollowRig.CreateAsync();
        var followed = await rig.Follows.FollowAsync(new FollowTarget("Radiohead", Mbid: FollowAnswers.Radiohead), FollowMode.AutoDownload);

        Assert.Multiple(() =>
        {
            Assert.That((followed.SinceTitle, followed.SinceDate), Is.EqualTo(((string?)null, "2026-03-01")));
            Assert.That(PocketMusic.Texts.FollowTexts.Since(followed), Is.EqualTo("Будут скачиваться релизы, вышедшие после 1 марта 2026"));
        });
    }

    [TestCase("2026-03-02", "2026-03-01", true)]
    [TestCase("2026-03", "2026-03-01", false)]
    [TestCase("2027", "2026-12-31", true)]
    [TestCase("2026-03-01", "2026-03-01", false)]
    [TestCase(null, "2026-03-01", false)]
    [TestCase("2026-03-01", null, true)]
    public void AReleaseIsAfterADateOnlyWhenEveryDayItCanMeanIsLater(string? date, string? since, bool after) =>
        Assert.That(FollowDates.IsAfter(date, since), Is.EqualTo(after));

    [Test]
    public void TheNotificationNamesTheFirstReleaseAndCountsTheRest()
    {
        FollowedRelease Release(string title) => new(1, "Radiohead", title, title, ReleaseTypes.Album, "2026-02-25", DateTimeOffset.UnixEpoch, true);
        Assert.Multiple(() =>
        {
            Assert.That(PocketMusic.Texts.FollowTexts.Notification([]), Is.Null);
            Assert.That(PocketMusic.Texts.FollowTexts.Notification([Release("A"), Release("B"), Release("C")]), Is.EqualTo("Radiohead · A и ещё 2"));
        });
    }
}
