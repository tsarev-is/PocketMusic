using System.Net;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.WishlistRecheck;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.Tests.Discography;
using PocketMusic.Tests.Health;

namespace PocketMusic.Tests.WishlistRecheck;

/// <summary>
/// Which items a night checks, what it makes of the answers of the sources, and what it leaves to the owner.
/// </summary>
public sealed class RecheckSearchTests
{
    [Test]
    public async Task AnItemIsCheckedOnceInSevenDays_TheOldestFirst()
    {
        await using var rig = await RecheckRig.CreateAsync();
        foreach (var title in new[] { "Old", "Recent", "New" })
            await rig.WishAsync(title);
        await CheckedAsync(rig, "Old", TimeSpan.FromDays(9));
        await CheckedAsync(rig, "Recent", TimeSpan.FromDays(4));

        await rig.RunAsync();

        Assert.That(Titles(rig), Is.EqualTo(new[] { "New", "Old" }), "never checked first, then the longest ago");
        await rig.RunNightAsync(2);
        Assert.That(Titles(rig), Has.Count.EqualTo(2));
        await rig.RunNightAsync(3);
        Assert.That(Titles(rig), Is.EqualTo(new[] { "New", "Old", "Recent" }));
    }

    [Test]
    public async Task WhatTheOwnerListensToChangesNothing()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("First", artist: "Quiet");
        await rig.WishAsync("Second", artist: "Loved");
        var (track, _) = await rig.Library.TrackAsync("Hit", artist: "Loved");
        await rig.Library.Writer.ExecuteAsync(c =>
        {
            var recording = c.Scalar<long>("SELECT recording_id FROM track WHERE id = @t", ("@t", track));
            c.Execute("INSERT INTO feedback (target_type, target_id, kind, created_at_utc, surface) VALUES ('recording', @r, 'like', 1, 'player')", ("@r", recording));
            c.Execute("INSERT INTO listen_stats (track_id, play_count, last_played_at_utc) VALUES (@t, 50, 1)", ("@t", track));
            for (var i = 0; i < 50; i++)
                c.Execute("""
                    INSERT INTO play_event (track_id, recording_id, session_id, started_at_utc, tz_offset_min, ended_at_utc, duration_ms, played_ms, max_pos_ms,
                        end_reason, surface_type, initiated_by, route, last_checkpoint_at_utc, counted)
                    VALUES (@t, @r, 's', @at, 0, @at + 200000, 200000, 200000, 200000, 'completed', 'album', 'user', 'speaker', @at, 1)
                    """, ("@t", track), ("@r", recording), ("@at", 1_000_000L * i));
        });
        foreach (var title in new[] { "First", "Second" })
            await CheckedAsync(rig, title, TimeSpan.FromDays(8));

        await rig.RunAsync();

        Assert.That(rig.YouTube.Calls.Select(c => c.Query), Is.EqualTo(new[] { "Quiet First", "Loved Second" }));
    }

    [Test]
    public async Task ASearchOfTheOwnerPutsTheCheckOff()
    {
        await using var rig = await RecheckRig.CreateAsync();
        rig.Albums.RecordingSearch();
        await rig.Wishlist.AddAsync(WishlistTests.Track("wish"));
        rig.Time.SetUtcNow(RecheckRig.Night.AddHours(13));
        await rig.Wishes.FindAsync((await rig.Wishlist.ListAsync()).Single());

        await rig.RunNightAsync(1);
        Assert.That(rig.Queries, Is.Empty);
        await rig.RunNightAsync(8);
        Assert.That(rig.Queries, Is.Not.Empty);
    }

    [Test]
    public async Task TheBestOfTheSureCopiesIsTaken()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One");
        rig.YouTube.Results = _ => [RecheckRig.Copy("YouTubeMusic", "low", "One", "opus", 70)];
        rig.SoundCloud.Results = _ => [RecheckRig.Copy("SoundCloud", "high", "One", "aac", 256)];

        await rig.RunAsync();

        Assert.That((await rig.JobAsync("One"))!.SourceId, Is.EqualTo("high"));
    }

    [Test]
    public async Task TwoCloseCopiesAndALiveOneWaitForTheChoice()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One", durationMs: null);
        rig.YouTube.Results = _ =>
        [
            RecheckRig.Copy("YouTubeMusic", "a", "One", durationMs: 200_000), RecheckRig.Copy("YouTubeMusic", "b", "One", durationMs: 260_000),
            RecheckRig.Copy("YouTubeMusic", "c", "One (Live)", durationMs: 300_000),
        ];

        await rig.RunAsync();

        var item = await rig.ItemAsync("One");
        Assert.Multiple(async () =>
        {
            Assert.That((item.SearchState, item.CopyCount), Is.EqualTo((WishlistSearchState.NeedsChoice, 2)));
            Assert.That((await rig.Wishes.OptionsAsync(item)).Select(o => o.SourceId), Is.EquivalentTo(new[] { "a", "b" }));
            Assert.That(await rig.H.Store.GetAllAsync(), Is.Empty);
            Assert.That((await rig.LastAsync()).Choice, Is.EqualTo(1));
        });

        // «Ни один не подходит»: a week later the source gives the same copies.
        await rig.Wishes.RejectOptionsAsync(item);
        await rig.RunNightAsync(8);
        item = await rig.ItemAsync("One");
        Assert.That((item.SearchState, rig.YouTube.Calls.Count), Is.EqualTo((WishlistSearchState.NoSource, 2)));
        rig.YouTube.Results = _ => [RecheckRig.Copy("YouTubeMusic", "d", "One")];
        await rig.RunNightAsync(16);
        Assert.That(await rig.HasAsync("One"), Is.False, "another copy is not refused");
    }

    [Test]
    public async Task ADerivedVersionIsNotDownloaded()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One");
        rig.YouTube.Results = _ => [RecheckRig.Copy("YouTubeMusic", "live", "One (Live)"), RecheckRig.Copy("YouTubeMusic", "remix", "One (Remix)")];

        await rig.RunAsync();

        var item = await rig.ItemAsync("One");
        Assert.That(await rig.H.Store.GetAllAsync(), Is.Empty);
        Assert.That((await rig.Wishes.OptionsAsync(item)).Select(o => o.SourceId), Is.EqualTo(new[] { "remix" }), "the remix is only offered");
    }

    [Test]
    public async Task AChosenCopyIsDownloadedByThePress()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One", durationMs: null);
        rig.YouTube.Results = _ => [RecheckRig.Copy("YouTubeMusic", "a", "One"), RecheckRig.Copy("YouTubeMusic", "b", "One", durationMs: 260_000)];
        await rig.RunAsync();
        var item = await rig.ItemAsync("One");

        var option = (await rig.Wishes.OptionsAsync(item)).Single(o => o.SourceId == "b");
        Assert.That(await rig.Wishes.DownloadOptionAsync(item, option), Is.EqualTo(WishlistOutcome.Started));

        var job = (await rig.JobAsync("One"))!;
        Assert.That((job.SourceId, job.FromRecheck), Is.EqualTo(("b", false)));
    }

    [Test]
    public async Task ACopyBelowTheTargetIsNotTakenForBetter_UntilThePress()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One", WishlistMode.Better);
        rig.Bandcamp.Results = _ => [RecheckRig.Copy(SourceIds.Bandcamp, "low", "One", "mp3", 128) with { Url = "https://artist.bandcamp.com/track/one" }];

        await rig.RunAsync();

        var item = await rig.ItemAsync("One");
        Assert.Multiple(async () =>
        {
            Assert.That((item.SearchState, item.FoundBelowTarget), Is.EqualTo((WishlistSearchState.BelowTarget, "MP3 128")));
            Assert.That(await rig.H.Store.GetAllAsync(), Is.Empty);
            Assert.That((await rig.LastAsync()).BelowTarget, Is.EqualTo(1));
            Assert.That(await rig.Wishes.DownloadFoundAsync(item), Is.EqualTo(WishlistOutcome.Started));
        });
    }

    [Test]
    public async Task ACopyThatReachesTheTargetIsTakenForBetter()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One", WishlistMode.Better);
        rig.YouTube.Results = _ => [RecheckRig.Copy("YouTubeMusic", "low", "One", "aac", 96)];
        rig.Bandcamp.Results = _ => [RecheckRig.Copy(SourceIds.Bandcamp, "high", "One", "mp3", 320) with { Url = "https://artist.bandcamp.com/track/one" }];

        await rig.RunAsync();

        Assert.That((await rig.JobAsync("One"))!.SourceId, Is.EqualTo("high"));
    }

    [Test]
    public async Task AnAlbumIsDownloadedOnlyWithEveryTrack()
    {
        await using var rig = await RecheckRig.CreateAsync();
        var edition = rig.HoldMe(more: 2);
        await rig.Wishlist.AddAsync(WishlistItem.ForEdition(edition));

        await rig.RunAsync();

        var item = (await rig.Wishlist.ListAsync()).Single();
        var options = await rig.Wishes.AlbumOptionsAsync(item);
        Assert.Multiple(async () =>
        {
            Assert.That(item.SearchState, Is.EqualTo(WishlistSearchState.NeedsChoice));
            Assert.That(options.Select(o => (o.Copy.Id, o.Matches.Count)), Is.EqualTo(new[] { (options[0].Copy.Id, edition.Tracks.Count - 2) }));
            Assert.That(await rig.H.Store.GetAllAsync(), Is.Empty);
        });

        await rig.Wishes.RejectOptionsAsync(item);
        await rig.RunNightAsync(8);
        Assert.That((await rig.Wishlist.ListAsync()).Single().SearchState, Is.EqualTo(WishlistSearchState.NoSource), "the refused copy is not offered again");
    }

    [Test]
    public async Task AWholeAlbumTakesOneItemOfTheLimit()
    {
        await using var rig = await RecheckRig.CreateAsync();
        var edition = rig.HoldMe();
        // The files are named after the videos of the tracks.
        rig.H.Verifier.Probe = path => new Core.Platform.MediaProbe(true, edition.Tracks.Single(t => Path.GetFileName(path).StartsWith(t.VideoId! + ".", StringComparison.Ordinal)).DurationMs);
        await rig.Wishlist.AddAsync(WishlistItem.ForEdition(edition));

        await rig.RunAsync();

        var jobs = await rig.H.Store.GetAllAsync();
        Assert.Multiple(async () =>
        {
            Assert.That(jobs.Where(j => j.IsWorkItem).Select(j => (j.State, j.FromRecheck)), Is.EqualTo(Enumerable.Repeat((DownloadState.Imported, true), edition.Tracks.Count)));
            Assert.That((await rig.Budget.TodayAsync()).Items, Is.EqualTo(1));
            Assert.That((await rig.LastAsync()).Queued, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task ASourceThatLimitsTheRateIsLeftForADayAndTheOthersGoOn()
    {
        await using var rig = await RecheckRig.CreateAsync();
        for (var i = 1; i <= 4; i++)
            await rig.WishAsync("Song " + i);
        rig.YouTube.BeforeAnswer = (_, _) =>
        {
            if (rig.YouTube.Calls.Count == 3)
                (rig.YouTube.Failure, rig.YouTube.Refusal) = (SourceFailure.Blocked, new SourceRateLimitException(TimeSpan.FromHours(30)));
            return Task.CompletedTask;
        };

        await rig.RunAsync();

        Assert.That((rig.YouTube.Calls.Count, rig.SoundCloud.Calls.Count, rig.Bandcamp.Calls.Count), Is.EqualTo((3, 4, 4)));
        rig.YouTube.Failure = null;
        rig.Build();
        Assert.That(rig.Sources.MayAsk(OutboundProvider.YouTubeMusic), Is.False, "the pause outlives the process");
        rig.Time.SetUtcNow(RecheckRig.Night.AddHours(29));
        Assert.That(rig.Sources.MayAsk(OutboundProvider.YouTubeMusic), Is.False, "the source asked for thirty hours");
        rig.Time.SetUtcNow(RecheckRig.Night.AddHours(31));
        Assert.That(rig.Sources.MayAsk(OutboundProvider.YouTubeMusic), Is.True);
    }

    [Test]
    public async Task ARefusalWithoutATermPausesTheSourceForADay()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One");
        (rig.SoundCloud.Failure, rig.SoundCloud.Refusal) = (SourceFailure.Unreachable, new HttpRequestException("refused", null, HttpStatusCode.Forbidden));

        await rig.RunAsync();

        rig.Time.Advance(TimeSpan.FromHours(23));
        Assert.That(rig.Sources.MayAsk(OutboundProvider.SoundCloud), Is.False);
        rig.Time.Advance(TimeSpan.FromHours(1));
        Assert.That(rig.Sources.MayAsk(OutboundProvider.SoundCloud), Is.True);
    }

    [Test]
    public async Task AnItemWithoutAnAnswerIsTriedThreeNightsAndThenWeekly()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One");
        foreach (var source in new[] { rig.YouTube, rig.SoundCloud, rig.Bandcamp })
            source.Failure = SourceFailure.Unreachable;
        rig.H.Network.IsConnected = false;

        for (var night = 0; night < 5; night++)
        {
            await rig.RunNightAsync(night);
            Assert.That(rig.YouTube.Calls, Has.Count.EqualTo(Math.Min(night + 1, 3)), "night " + night);
        }

        Assert.That((await rig.ItemAsync("One")).SearchState, Is.EqualTo(WishlistSearchState.Unavailable));
        await rig.RunNightAsync(9);
        Assert.That(rig.YouTube.Calls, Has.Count.EqualTo(4));
    }

    [Test]
    public async Task ASourceThatIsOffIsNotAsked()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One");
        rig.SoundCloud.IsEnabled = false;

        await rig.RunAsync();

        Assert.That((rig.YouTube.Calls.Count, rig.SoundCloud.Calls.Count, rig.Bandcamp.Calls.Count), Is.EqualTo((1, 0, 1)));
    }

    [Test]
    public async Task SoulseekIsNotAskedWithoutASignInOrAConnection()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One");
        await rig.RunAsync();
        Assert.That((rig.Wire.Logins.Count, rig.Wire.Wishes.Count), Is.EqualTo((0, 0)));

        await rig.ConnectSoulseekAsync();
        rig.Session.SetForeground(false);
        rig.Wire.Disconnect();
        await rig.WishAsync("Two");
        await rig.RunNightAsync(1);

        Assert.Multiple(() =>
        {
            Assert.That((rig.Wire.Logins.Count, rig.Wire.Wishes.Count, rig.Wire.Connected), Is.EqualTo((1, 0, false)));
            Assert.That(rig.YouTube.Calls.Select(c => c.Query), Does.Contain("Artist Two"));
        });
    }

    [Test]
    public async Task AConnectedSoulseekIsAskedOnceAnInterval_AndItsFindWaitsForTheChoice()
    {
        await using var rig = await RecheckRig.CreateAsync();
        rig.Wire.Search = (_, found, _) =>
        {
            found(new SoulseekHit(new("peer", true, 0, 200_000), new(@"Music\Artist\2003 - Album [FLAC]\01. Artist - One.flac", 25_000_000, Seconds: 200)));
            return Task.CompletedTask;
        };
        await rig.WishAsync("One");
        await rig.WishAsync("Two");
        await rig.ConnectSoulseekAsync();

        await rig.RunAsync();

        var item = await rig.ItemAsync("One");
        var options = await rig.Wishes.OptionsAsync(item);
        Assert.Multiple(async () =>
        {
            Assert.That(rig.Wire.Wishes, Has.Count.EqualTo(1), "the interval of the server is not over for the second item");
            Assert.That(item.SearchState, Is.EqualTo(WishlistSearchState.NeedsChoice));
            Assert.That(options.Select(o => o.Source), Is.EqualTo(new[] { SourceIds.Soulseek }));
            Assert.That(await rig.H.Store.GetAllAsync(), Is.Empty);
        });
    }

    // Finding nothing for an edition of MusicBrainz must not widen the question to the artist.
    [Test]
    public async Task AnAlbumThatIsNotFoundIsNeverSearchedByItsArtistAlone()
    {
        await using var rig = await RecheckRig.CreateAsync();
        rig.Albums.ChannelPlaylists();
        var asked = new List<string>();
        rig.Albums.Metadata.Network.Route(u => u.AbsolutePath == "/youtubei/v1/search", request =>
        {
            asked.Add(System.Text.Json.Nodes.JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!["query"]!.GetValue<string>());
            return Metadata.FakeWeb.JsonAnswer(DiscographyRig.SearchPage("rick-albums.json"));
        });
        var edition = EditionAndCandidateTests.Edition(4);
        await rig.Wishlist.AddAsync(WishlistItem.ForEdition(edition));

        await rig.RunAsync();

        var journal = await rig.Albums.Metadata.Journal.ReadAsync();
        Assert.Multiple(() =>
        {
            Assert.That(rig.Albums.Runtime.Calls, Is.Empty, "no channel page is read");
            Assert.That(asked, Is.Not.Empty.And.All.EqualTo("Radiohead OK Computer"));
            Assert.That(journal.Select(e => (e.Operation, e.Provider)),
                Is.EqualTo(new (OutboundOperation?, OutboundProvider?)[] { (OutboundOperation.WishlistRecheck, OutboundProvider.YouTubeMusic) }));
        });
    }

    [Test]
    public async Task ASearchOfTheOwnerJudgesAnAlbumAsTheNightDoes()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.Wishlist.AddAsync(WishlistItem.ForEdition(rig.HoldMe(more: 1)));

        await rig.Wishes.FindAsync((await rig.Wishlist.ListAsync()).Single());

        var item = (await rig.Wishlist.ListAsync()).Single();
        Assert.That(item.SearchState, Is.EqualTo(WishlistSearchState.NeedsChoice), "a copy without one track is no sure find");
        Assert.That(await rig.Wishes.DownloadFoundAsync(item), Is.EqualTo(WishlistOutcome.NeedsChoice), "«Скачать всё найденное» leaves it");
        await rig.Wishes.RejectOptionsAsync(item);
        await rig.Wishes.FindAsync(item);
        Assert.That((await rig.Wishlist.ListAsync()).Single().SearchState, Is.EqualTo(WishlistSearchState.NoSource), "a refused copy stays refused");
    }

    [TestCase(160, WishlistSearchState.Found)]
    [TestCase(96, WishlistSearchState.BelowTarget)]
    [TestCase(null, WishlistSearchState.NeedsChoice)]
    public async Task TheFormatYouTubeMusicDoesNotNameIsLookedAtBeforeBetterTakesIt(int? kbps, WishlistSearchState expected)
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One", WishlistMode.Better);
        rig.YouTube.Results = _ => [RecheckRig.Copy("YouTubeMusic", "yt", "One") with { Format = null }];
        rig.Probe.Stream = _ => kbps is { } found ? new("251", new("opus", found) { Evidence = Core.Search.Matching.QualityEvidence.Declared }, 3_000_000, 200_000) : null;

        await rig.RunAsync();

        Assert.That(rig.Probe.Looks, Is.EqualTo(new[] { "yt" }));
        if (expected == WishlistSearchState.Found)
            Assert.That((await rig.JobAsync("One"))!.State, Is.EqualTo(DownloadState.Imported));
        else
        {
            Assert.That(await rig.H.Store.GetAllAsync(), Is.Empty);
            Assert.That((await rig.ItemAsync("One")).SearchState, Is.EqualTo(expected));
        }
    }

    [Test]
    public async Task ASearchOfTheOwnerDuringTheCheckWins()
    {
        await using var rig = await RecheckRig.CreateAsync();
        var item = await rig.WishAsync("One");
        rig.Answers(titles: "One");
        rig.YouTube.BeforeAnswer = (_, _) => rig.Wishlist.SaveSearchAsync(item.Id, WishlistSearchState.NoSource, 0, item);

        await rig.RunAsync();

        item = await rig.ItemAsync("One");
        Assert.Multiple(async () =>
        {
            Assert.That((item.SearchState, item.RecheckedAt), Is.EqualTo((WishlistSearchState.NoSource, (DateTimeOffset?)null)));
            Assert.That(await rig.Wishes.FoundAsync(item), Is.Null, "the kept copy is not written either");
            Assert.That(await rig.H.Store.GetAllAsync(), Is.Empty);
            Assert.That(((await rig.LastAsync()).Checked, (await rig.Budget.TodayAsync()).Items), Is.EqualTo((0, 0)));
        });
    }

    [Test]
    public async Task ADownloadOfTheOwnerDuringTheCheckStaysLinked()
    {
        await using var rig = await RecheckRig.CreateAsync();
        var item = await rig.WishAsync("One");
        rig.Answers(titles: "One");
        long own = 0;
        rig.YouTube.BeforeAnswer = async (_, _) =>
        {
            own = await rig.H.EnqueueTrackAsync("own", "One");
            await rig.H.Store.ApplyAsync(own, DownloadTrigger.Pause);
            await rig.Library.Writer.ExecuteAsync(c => WishlistStore.AttachDownload(c, item.Id, own, null));
        };

        await rig.RunAsync();

        Assert.That((await rig.ItemAsync("One")).ActiveDownloadId, Is.EqualTo(own));
        Assert.That((await rig.H.Store.GetAllAsync()).Select(j => j.Id), Is.EqualTo(new[] { own }));
    }

    [Test]
    public async Task AModeChangedDuringTheCheckDropsItsOutcome()
    {
        await using var rig = await RecheckRig.CreateAsync();
        var item = await rig.WishAsync("One");
        rig.YouTube.Results = _ => [RecheckRig.Copy("YouTubeMusic", "low", "One", "mp3", 128)];
        rig.YouTube.BeforeAnswer = (_, _) => rig.Wishlist.SetModeAsync(item.Id, WishlistMode.Better);

        await rig.RunAsync();

        Assert.That(await rig.H.Store.GetAllAsync(), Is.Empty);
        Assert.That((await rig.ItemAsync("One")).SearchState, Is.EqualTo(WishlistSearchState.New));
    }

    [Test]
    public async Task ACopyKeptForAnyIsNotDownloadedForBetter()
    {
        await using var rig = await RecheckRig.CreateAsync();
        var item = await rig.WishAsync("One");
        rig.YouTube.Results = _ => [RecheckRig.Copy("YouTubeMusic", "low", "One", "mp3", 128, size: 11 * RecheckRig.Mb)];
        await ((Core.Upgrades.IDayTraffic)rig.Budget).AddAsync(45 * RecheckRig.Mb, metered: false);
        await rig.RunAsync();
        Assert.That((await rig.ItemAsync("One")).SearchState, Is.EqualTo(WishlistSearchState.Found));

        await rig.Wishlist.SetModeAsync(item.Id, WishlistMode.Better);
        await rig.RunNightAsync(1);

        Assert.That(await rig.H.Store.GetAllAsync(), Is.Empty);
    }

    [Test]
    public async Task TheInternetThatGoesAwayDuringACheckIsTheAnswerOfTheNight()
    {
        await using var rig = await RecheckRig.CreateAsync();
        await rig.WishAsync("One");
        rig.YouTube.BeforeAnswer = async (_, token) =>
        {
            rig.H.Network.IsConnected = false;
            rig.Phone.Blocker = Core.Upgrades.UpgradeBlocker.Network;
            rig.Time.Advance(Core.Upgrades.UpgradeSteps.Tick);
            await Task.Delay(Timeout.Infinite, token);
        };

        Assert.That(await rig.RunAsync(), Is.EqualTo(RecheckNight.Retry));

        var item = await rig.ItemAsync("One");
        Assert.That((item.SearchState, item.RecheckFailures), Is.EqualTo((WishlistSearchState.Unavailable, 1)));
        rig.YouTube.BeforeAnswer = null;
        rig.H.Network.IsConnected = true;
        rig.Phone.Blocker = Core.Upgrades.UpgradeBlocker.None;
        rig.Time.Advance(TimeSpan.FromMinutes(15));
        await rig.RunAsync();
        Assert.That(rig.YouTube.Calls, Has.Count.EqualTo(1), "the next try is the next night");
        await rig.RunNightAsync(1);
        Assert.That(rig.YouTube.Calls, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task ANightCountsItsFailuresOnce()
    {
        await using var rig = await RecheckRig.CreateAsync();
        var item = await rig.WishAsync("One");

        Assert.That(await rig.Wishlist.CountFailureAsync(item.Id, "2026-12-10"), Is.EqualTo(1));
        Assert.That(await rig.Wishlist.CountFailureAsync(item.Id, "2026-12-10"), Is.EqualTo(1));
        Assert.That(await rig.Wishlist.CountFailureAsync(item.Id, "2026-12-11"), Is.EqualTo(2));
    }

    private static IReadOnlyList<string> Titles(RecheckRig rig) => rig.YouTube.Calls.Select(c => c.Query[(RecheckRig.Artist.Length + 1)..]).ToList();

    private static async Task CheckedAsync(RecheckRig rig, string title, TimeSpan ago)
    {
        var item = await rig.ItemAsync(title);
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE external_item SET recheck_at = @at WHERE id = @id",
            ("@at", (rig.Time.GetUtcNow() - ago).ToUnixTimeMilliseconds()), ("@id", item.Id)));
    }
}
