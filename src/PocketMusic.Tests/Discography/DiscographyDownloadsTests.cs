using System.Net;
using System.Runtime.CompilerServices;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources;
using PocketMusic.Texts;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Library;
using static PocketMusic.Tests.Discography.EditionAndCandidateTests;

namespace PocketMusic.Tests.Discography;

public sealed class DiscographyDownloadsTests
{
    internal static PreparedAlbum Prepare(DiscographyEdition edition, params AlbumCopy[] copies) =>
        new(edition, new(new Dictionary<int, OwnedTrack>(), edition.Tracks.Count), DiscographyMatching.Rank(edition, copies));

    private static DiscographyEdition BatchEdition(string id, int count = 2) => Edition(count, id, "Album " + id, "group-" + id) with
    {
        Tracks = Edition(count, id).Tracks.Select(t => t with { DurationMs = 120_000 }).ToList(),
    };

    [TestCase(true)]
    [TestCase(false)]
    public async Task RetryingAnAlbumReplacesOnlyUnfinishedTracksInItsOriginalBatch(bool missingSingles)
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var original = Edition(2);
        var edition = original with { Tracks = [original.Tracks[0], original.Tracks[1] with { Title = "Creep", DurationMs = 239_000 }] };
        rig.Work.Verifier.Probe = _ => new MediaProbe(true, 239_000);
        await rig.SeedAlbumAsync(edition, 1);
        rig.RecordingSearch();
        rig.ChannelPlaylists(Copy(edition, "OLAK5uy_ok"));
        var root = (await rig.Downloads.StartAsync(new(edition.Artist), null, [Prepare(edition, Copy(edition, "first"))], false, false))!.Value;
        var album = (await rig.Work.ChildrenAsync(root)).Single();
        var children = await rig.Work.ChildrenAsync(album.Id);
        var owned = children.Single(j => j.Discography?.Position == 1);
        var failed = children.Single(j => j.Discography?.Position == 2);
        await rig.Work.Store.ApplyAsync(failed.Id, DownloadTrigger.Fail, DownloadReason.Unavailable);

        if (missingSingles)
        {
            var ready = await rig.Downloads.PrepareAsync(edition, missingSingles: true, default);
            Assert.That(ready.Singles!.Keys, Is.EqualTo(new[] { 2 }));
            Assert.That(ready.Singles[2].Item.SourceId, Is.EqualTo("9RfVp-GhKfs"));
        }
        Assert.That(await rig.Downloads.RetryAsync(await rig.Work.JobAsync(album.Id), missingTracks: missingSingles), Is.Zero);

        Assert.That((await rig.Work.ChildrenAsync(root)).Single().Id, Is.EqualTo(album.Id));
        var retried = await rig.Work.ChildrenAsync(album.Id);
        Assert.That(retried.Single(j => j.Discography?.Position == 1).Id, Is.EqualTo(owned.Id));
        var replacement = retried.Single(j => j.Discography?.Position == 2);
        Assert.That(replacement.Id, Is.Not.EqualTo(failed.Id));
        Assert.That(replacement.SourceId, Is.EqualTo(missingSingles ? "9RfVp-GhKfs" : "OLAK5uy_ok_2"));
        Assert.That((await rig.Work.JobAsync(root)).State, Is.EqualTo(DownloadState.Queued));

        await rig.Work.RunAsync();
        Assert.That((await rig.Work.JobAsync(root)).State, Is.EqualTo(DownloadState.Imported));
        Assert.That((await rig.Work.ChildrenAsync(album.Id)).Select(j => j.State), Has.All.EqualTo(DownloadState.Imported));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task RetryingAnAlbumOfTheNightTakesTheWifiRuleSetNow(bool night)
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var edition = Edition(2);
        var root = (await rig.Downloads.StartAsync(new(edition.Artist), null, [Prepare(edition, Copy(edition, "first"))], false, false))!.Value;
        var album = (await rig.Work.ChildrenAsync(root)).Single();
        await rig.Work.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE download_job SET state='failed', reason='unavailable'");
            if (night)
                c.Execute("UPDATE download_job SET origin='recheck', grant_epoch=1");
        });
        await rig.Work.Coordinator.SetWifiOnlyAsync(true);
        rig.RecordingSearch();
        rig.ChannelPlaylists(Copy(edition, "OLAK5uy_ok"));

        await rig.Downloads.RetryAsync(await rig.Work.JobAsync(album.Id));

        var jobs = (await rig.Work.ChildrenAsync(album.Id)).Append(await rig.Work.JobAsync(album.Id)).ToList();
        Assert.That(jobs, Has.Count.EqualTo(3));
        Assert.That(jobs.Select(j => (j.State, j.RunsAtNight, j.WifiOnly)), Is.All.EqualTo((DownloadState.Queued, false, night)),
            "an album the owner started keeps the rule of its sheet");
    }

    [Test]
    public async Task MissingTrackLookupDoesNotAutomaticallySelectALiveVersion()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.RecordingSearch(videos: "live-videos.json");
        var original = Edition(1);
        var edition = original with { Tracks = [original.Tracks[0] with { Title = "Karma Police", DurationMs = 261_000 }] };
        var prepared = await rig.Downloads.PrepareAsync(edition, missingSingles: true, default);

        Assert.That(prepared.Singles!.Values.All(copy => copy.Item.Url is null), Is.True);
        Assert.That(rig.Metadata.Network.Requests, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task UndatedAlbumsEnterTheBatchAfterDatedAlbums()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var unknown = BatchEdition("unknown") with { Date = "" };
        var dated = BatchEdition("known") with { Date = "1997" };
        var id = (await rig.Downloads.StartAsync(new(dated.Artist), null,
            [Prepare(unknown, Copy(unknown, "new")), Prepare(dated, Copy(dated, "old"))], false, false))!.Value;
        var albums = await rig.Work.ChildrenAsync(id);
        Assert.That(albums.OrderBy(j => j.Id).Select(j => j.Title), Is.EqualTo(new[] { dated.Title, unknown.Title }));
    }

    [Test]
    public async Task StartingStoresTheTreeAndUsesOneProcessPerAlbumWithACommonLimit()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Work.Verifier.Probe = _ => new MediaProbe(true, 120_000);
        var releases = Enumerable.Range(1, 3).Select(i => BatchEdition(i.ToString()) with { Date = (1996 + i).ToString() }).ToList();
        var prepared = releases.Select(e => Prepare(e, Copy(e, "first-" + e.Id))).Reverse().ToList();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Work.Engine.Scripts.Enqueue((unit, root, token) => Held(unit, root, gate.Task, token));
        rig.Work.Engine.Scripts.Enqueue((unit, root, token) => Held(unit, root, gate.Task, token));
        var root = await rig.Downloads.StartAsync(new("Radiohead"), CatalogTests.Nirvana, prepared, true, false);
        var tree = await rig.Work.Store.GetAllAsync();
        Assert.That(tree, Has.Count.EqualTo(1 + 3 + 6));
        Assert.That(tree.All(j => j.WifiOnly), Is.True);
        Assert.That(tree[0].Discography?.Budget, Is.EqualTo(DiscographyDownloads.BudgetFor(prepared.Sum(a => a.Estimate))));
        Assert.That(tree.Where(j => j.ParentId == root).Select(j => j.Discography!.Edition!.Id), Is.EqualTo(new[] { "1", "2", "3" }));

        var run = rig.Work.Runner.RunAsync();
        try
        {
            await DownloadHarness.WaitUntilAsync(() => rig.Work.Engine.Units.Count == 2, "two album processes");
            Assert.That(rig.Work.Engine.Units.Select(u => u.Owner.Discography!.Edition!.Id), Is.EquivalentTo(new[] { "1", "2" }));
            Assert.That(rig.Work.Engine.Units.All(u => u.IsPlaylist && u.Indexes.SequenceEqual(new[] { 1, 2 })), Is.True);
        }
        finally
        {
            gate.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(15));
        }
        var result = await rig.Work.Store.GetAllAsync();
        Assert.That(result[0].State, Is.EqualTo(DownloadState.Imported));
        Assert.That(rig.Work.Engine.Units, Has.Count.EqualTo(3));
        Assert.That(result.Where(j => j.Kind == DownloadKind.Album).Select(j => j.Discography!.Format), Is.All.EqualTo("MP3"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task UnavailableFirstPlaylistRetriesTheSameEditionOrStopsForABudgetChoice(bool beyondBudget)
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Work.Verifier.Probe = _ => new MediaProbe(true, 120_000);
        var edition = BatchEdition("edition");
        var first = Copy(edition, "first", officiality: 1);
        var next = Copy(edition, "next", format: beyondBudget ? new("mp3", 320) : null, officiality: 0.8);
        var ready = Prepare(edition, first, next);
        rig.Work.Engine.Scripts.Enqueue((unit, _, token) => Unavailable(unit, token));
        rig.Work.Engine.Scripts.Enqueue((unit, path, token) => Preferred(unit, path, token));
        var id = await rig.Downloads.StartAsync(new(edition.Artist), CatalogTests.Nirvana, [ready], true, false);
        var root = (await rig.Work.Store.GetAsync(id!.Value))!;

        await rig.Work.RunAsync();

        var jobs = await rig.Work.Store.GetAllAsync();
        var album = jobs.Single(j => j.Kind == DownloadKind.Album);
        Assert.Multiple(() =>
        {
            Assert.That(album.Discography!.Edition!.Id, Is.EqualTo(edition.Id));
            Assert.That(album.Discography.Profile, Is.EqualTo(root.Discography!.Profile));
            Assert.That(album.Discography.CandidateIndex, Is.EqualTo(1));
            Assert.That(jobs[0].Discography!.Budget, Is.EqualTo(root.Discography!.Budget));
            Assert.That(album.State, Is.EqualTo(beyondBudget ? DownloadState.WaitingForUser : DownloadState.Imported));
            Assert.That(rig.Work.Engine.Units.Select(u => u.Owner.Url), Is.EqualTo(beyondBudget ? new[] { first.Url } : new[] { first.Url, next.Url }));
        });
        if (beyondBudget)
        {
            Assert.That(album.Reason, Is.EqualTo(DownloadReason.ChoiceRequired));
            rig.Work.Files.Free = _ => 1;
            Assert.That(await rig.Downloads.ChooseAsync(album, 1), Is.GreaterThan(0));
            Assert.That((await rig.Work.JobAsync(album.Id)).State, Is.EqualTo(DownloadState.WaitingForUser));
            rig.Work.Files.Free = _ => 50L * 1024 * 1024 * 1024;
            await rig.Downloads.ChooseAsync(album, 1);
            await rig.Work.RunAsync();
            Assert.That((await rig.Work.JobAsync(album.Id)).State, Is.EqualTo(DownloadState.Imported));
        }
    }

    [Test]
    public async Task ProgressReadsKeepAlbumIdentityAndLeaveCandidateMapsOnTheAlbum()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var edition = BatchEdition("overview") with { RelatedMbids = ["release-a", "release-b"] };
        var prepared = Prepare(edition, Copy(edition, "candidate"));
        var albumId = (await rig.Downloads.StartAsync(new(edition.Artist), null, [prepared], false, true))!.Value;
        var full = await rig.Work.JobAsync(albumId);
        var overview = (await rig.Work.Store.GetAlbumOverviewAsync([edition.GroupId], default)).Single();
        var child = (await rig.Work.ChildrenAsync(albumId))[0];
        Assert.Multiple(() =>
        {
            Assert.That(full.Discography!.Candidates, Has.Count.EqualTo(1));
            Assert.That(full.Discography.Edition!.RelatedMbids, Has.Count.EqualTo(2));
            Assert.That(overview.Discography!.Candidates, Is.Null);
            Assert.That(overview.Discography.CandidateCount, Is.EqualTo(1));
            Assert.That(overview.Discography.Edition!.Id, Is.EqualTo(edition.Id));
            Assert.That(overview.Discography.Edition.Tracks, Is.Empty);
            Assert.That(child.Discography!.Edition, Is.Null);
            Assert.That(child.Discography.Track!.RecordingMbid, Is.EqualTo(edition.Tracks[0].RecordingMbid));
        });
        Assert.That(await rig.Work.Store.GetAlbumOverviewAsync(["another-group"], default), Is.Empty);
    }

    [Test]
    public async Task AnAutomaticallySelectedCopyBelowTheProfileWaitsForPermission()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Work.Verifier.Probe = _ => new MediaProbe(true, 120_000);
        var edition = BatchEdition("needs-quality-choice");
        var first = Copy(edition, "first");
        var next = Copy(edition, "next", officiality: 0.8);
        var albumId = (await rig.Downloads.StartAsync(new(edition.Artist), null,
            [Prepare(edition, first, next)], false, true))!.Value;
        rig.Work.Engine.Scripts.Enqueue((unit, _, token) => Unavailable(unit, token));

        await rig.Work.RunAsync();

        var album = await rig.Work.JobAsync(albumId);
        Assert.That(album.State, Is.EqualTo(DownloadState.WaitingForUser));
        Assert.That(album.Reason, Is.EqualTo(DownloadReason.ChoiceRequired));
        Assert.That((await rig.Downloads.PresenceAsync(edition)).Tracks, Is.Empty);

        await rig.Downloads.ChooseAsync(album, 1);
        await rig.Work.RunAsync();
        Assert.That((await rig.Work.JobAsync(albumId)).State, Is.EqualTo(DownloadState.Imported));
    }

    [Test]
    public async Task OpenedYouTubeEditionWithoutPlaylistUsesOneProcessForItsIndividualSources()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Work.Verifier.Probe = _ => new MediaProbe(true, 120_000);
        var edition = BatchEdition("MPREb_local", 3) with { Types = ReleaseTypes.None, ArtistMbid = null };
        edition = edition with { Tracks = edition.Tracks.Select(t => t with { RecordingMbid = null, VideoId = "video_" + t.Position }).ToList() };
        var prepared = await rig.Downloads.PrepareAsync(edition, false, default);
        Assert.That(prepared.Candidate?.Copy.IsPlaylist, Is.False);
        var id = (await rig.Downloads.StartAsync(new(edition.Artist), null, [prepared], false, true))!.Value;
        await rig.Work.RunAsync();

        var unit = rig.Work.Engine.Units.Single();
        Assert.That(unit.Tracks, Has.Count.EqualTo(3));
        Assert.That(YtDlpProtocol.Arguments(unit, rig.Work.StagingOf(id)).TakeLast(3),
            Is.EqualTo(edition.Tracks.Select(t => "https://music.youtube.com/watch?v=" + t.VideoId)));
        Assert.That((await rig.Work.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
    }

    [Test]
    public async Task TrackTheFirstCandidateNeverHadIsTakenFromTheNextOne()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Work.Verifier.Probe = _ => new MediaProbe(true, 120_000);
        var edition = BatchEdition("eleven-and-one", 12);
        var eleven = DiscographyMatching.Rank(edition, [Copy(edition, "eleven", edition.Tracks.Take(11))]).Single();
        var whole = DiscographyMatching.Rank(edition, [Copy(edition, "whole", officiality: 0.9)]).Single();
        var ready = new PreparedAlbum(edition, new(new Dictionary<int, OwnedTrack>(), edition.Tracks.Count), [eleven, whole]);
        rig.Work.Engine.Scripts.Enqueue((unit, path, token) => Preferred(unit, path, token));
        rig.Work.Engine.Scripts.Enqueue((unit, path, token) => Preferred(unit, path, token));
        var id = await rig.Downloads.StartAsync(new(edition.Artist), null, [ready], false, true);

        await rig.Work.RunAsync();

        var album = await rig.Work.JobAsync(id!.Value);
        Assert.Multiple(() =>
        {
            Assert.That(album.Discography!.CandidateIndex, Is.EqualTo(1), "«Нет подходящей копии» of the twelfth track moves the album on");
            Assert.That(rig.Work.Engine.Units.Select(u => u.Owner.Url), Is.EqualTo(new[] { eleven.Copy.Url, whole.Copy.Url }));
            Assert.That(rig.Work.Engine.Units[1].Tracks, Has.Count.EqualTo(1), "the eleven finished tracks are not downloaded again");
            Assert.That(album.State, Is.EqualTo(DownloadState.Imported));
        });
        Assert.That((await rig.Downloads.PresenceAsync(edition)).Complete, Is.True);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task AHiddenTrackIsNotDownloadedAgainWhetherItsFileIsThereOrGone(bool hasFile)
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Work.Verifier.Probe = _ => new MediaProbe(true, 120_000);
        var edition = BatchEdition("hidden", 4);
        var release = await rig.SeedAlbumAsync(edition, 2);
        var hidden = rig.Work.Library.Read(c => c.Scalar<long>("SELECT id FROM track WHERE release_id=@r AND track_no=2", ("@r", release)));
        await rig.Work.Library.Commands.HideTracksAsync([hidden]);
        if (!hasFile)
            await rig.Work.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET publish_state='missing' WHERE id=(SELECT file_id FROM track_file WHERE track_id=@t)", ("@t", hidden)));

        var presence = await rig.Downloads.PresenceAsync(edition);
        Assert.Multiple(() =>
        {
            Assert.That(presence.Tracks.Keys, Is.EquivalentTo(hasFile ? new[] { 1, 2 } : [1]), "a file that is gone is not told as downloaded");
            Assert.That((presence.Tracks.Count, presence.Wanted), Is.EqualTo(hasFile ? (2, 4) : (1, 3)));
            Assert.That(edition.Tracks.Select(t => t.Position).Where(presence.IsMissing), Is.EqualTo(new[] { 3, 4 }));
        });

        // The first copy fails, the next one is tried: none of the two asks for the hidden track.
        var ready = Prepare(edition, Copy(edition, "first"), Copy(edition, "next", officiality: 0.8));
        Assert.That((ready with { Presence = presence }).Missing, Is.EqualTo(new[] { 3, 4 }));
        rig.Work.Engine.Scripts.Enqueue((unit, _, token) => Unavailable(unit, token));
        rig.Work.Engine.Scripts.Enqueue((unit, path, token) => Preferred(unit, path, token));
        var id = await rig.Downloads.StartAsync(new(edition.Artist), null, [ready], false, true);
        await rig.Work.RunAsync();

        Assert.That(rig.Work.Engine.Units.Select(u => u.Tracks.Select(t => t.Discography!.Position)), Is.All.EqualTo(new int?[] { 3, 4 }));
        Assert.That(rig.Work.Engine.Units, Has.Count.EqualTo(2));
        Assert.That((await rig.Work.JobAsync(id!.Value)).State, Is.EqualTo(DownloadState.Imported));
        Assert.That((await rig.Downloads.PresenceAsync(edition)).Complete, Is.True);
        Assert.That(rig.Work.Library.Read(c => c.Scalar<long>("SELECT count(*) FROM track WHERE hidden_at IS NOT NULL")), Is.EqualTo(1));
    }

    [TestCase(2)]
    [TestCase(3)]
    public async Task MissingPositionsHiddenWhileQueuedOrDownloadingAreSkipped(int count)
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Work.Verifier.Probe = _ => new MediaProbe(true, 120_000);
        var edition = BatchEdition("hidden", count);
        var release = await rig.SeedAlbumAsync(edition, 2);
        var library = rig.Work.Library;
        var tracks = library.Read(c => c.Query("SELECT id FROM track WHERE release_id=@r ORDER BY track_no", r => r.GetInt64(0), ("@r", release)));
        await library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET publish_state='missing'"));
        var album = (await rig.Downloads.StartAsync(new(edition.Artist), null, [Prepare(edition, Copy(edition, "first"))], false, true))!.Value;
        if (count == 2)
        {
            var first = (await rig.Work.ChildrenAsync(album)).First();
            var staged = AudioFiles.Copy("plain.mp3", Path.Combine(rig.Work.StagingOf(first.Id), "track.mp3"));
            await rig.Work.Store.UpdateAsync(first.Id, j => j with { StagedFile = staged });
        }

        await library.Commands.HideTracksAsync([tracks[0]]);
        rig.Work.Engine.Scripts.Enqueue((unit, root, token) => Held(unit, root,
            count == 2 ? library.Commands.HideReleaseAsync(release) : library.Commands.HideTracksAsync([tracks[1]]), token));
        await rig.Work.RunAsync();

        var progress = DownloadAggregation.ProgressOf(await rig.Work.ChildrenAsync(album));
        Assert.That(rig.Work.Engine.Units.Single().Indexes, Is.EqualTo(Enumerable.Range(2, count - 1)));
        Assert.That(rig.Work.Verifier.Calls, Is.EqualTo(count - 1));
        Assert.That(rig.Work.Publishing.Requests, Has.Count.EqualTo(count - 2));
        Assert.That((progress.Imported, progress.Total), Is.EqualTo((count - 2, count - 2)));
        Assert.That((await rig.Work.JobAsync(album)).State, Is.EqualTo(count == 2 ? DownloadState.Cancelled : DownloadState.Imported));
        Assert.That((await rig.Downloads.PresenceAsync(edition)).HiddenMissing.Keys, Is.EquivalentTo(new[] { 1, 2 }));
    }

    [Test]
    public async Task UnsuitableNextCandidateIsPassedOverForASuitableOneAfterIt()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Work.Verifier.Probe = _ => new MediaProbe(true, 120_000);
        var edition = BatchEdition("passes-over");
        var first = DiscographyMatching.Rank(edition, [Copy(edition, "first")]).Single();
        var poor = DiscographyMatching.Rank(edition, [Copy(edition, "poor", format: new("mp3", 128), officiality: 0.9)]).Single();
        var third = DiscographyMatching.Rank(edition, [Copy(edition, "third", officiality: 0.8)]).Single();
        var ready = new PreparedAlbum(edition, new(new Dictionary<int, OwnedTrack>(), edition.Tracks.Count), [first, poor, third]);
        rig.Work.Engine.Scripts.Enqueue((unit, _, token) => Unavailable(unit, token));
        rig.Work.Engine.Scripts.Enqueue((unit, path, token) => Preferred(unit, path, token));
        var id = await rig.Downloads.StartAsync(new(edition.Artist), null, [ready], false, true);

        await rig.Work.RunAsync();

        var album = await rig.Work.JobAsync(id!.Value);
        Assert.Multiple(() =>
        {
            Assert.That(album.Discography!.CandidateIndex, Is.EqualTo(2), "MP3 128 is not taken without the owner, the next candidate is");
            Assert.That(rig.Work.Engine.Units.Select(u => u.Owner.Url), Is.EqualTo(new[] { first.Copy.Url, third.Copy.Url }));
            Assert.That(album.State, Is.EqualTo(DownloadState.Imported));
        });
    }

    [Test]
    public async Task ElevenTracksArePartialAndTheStoredEditionGoesIntoTheLibrary()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Work.Verifier.Probe = _ => new MediaProbe(true, 120_000);
        rig.Work.Runner = new DownloadRunner(rig.Work.Store, rig.Work.Engine, rig.Work.Verifier, rig.Work.Publishing, rig.Work.Library.Storage,
            rig.Work.Network, rig.Work.Files, rig.Work.Safety.Directories, rig.Work.Library.Log.For<DownloadRunner>(), DownloadHarness.Fast,
            covers: new DiscographyCovers(rig.Metadata.Coordinator), tags: new TagWriter(rig.Work.Library.Log.For<TagWriter>(), new Core.Platform.LocalFileSystem()));
        var edition = BatchEdition("3e5a8f0c-1b6c-4b6e-9b0e-6a2f7c1d9e01", 12) with
        {
            GroupId = "b1392450-e666-3926-a536-22c65f834433",
        };
        edition = edition with { Tracks = edition.Tracks.Select(t => t with { RecordingMbid = Guid.NewGuid().ToString() }).ToList() };
        var candidate = Copy(edition, "first", edition.Tracks.Take(11));
        var id = await rig.Downloads.StartAsync(new(edition.Artist), CatalogTests.Nirvana, [Prepare(edition, candidate)], false, true);

        await rig.Work.RunAsync();

        var album = (await rig.Work.Store.GetAsync(id!.Value))!;
        Assert.That(rig.Metadata.Scheduler.Scheduled, Does.Contain(EnrichmentWork.WorkName));
        var presence = await rig.Downloads.PresenceAsync(edition);
        Assert.Multiple(() =>
        {
            Assert.That(album.State, Is.EqualTo(DownloadState.Failed));
            Assert.That(album.Reason, Is.EqualTo(DownloadReason.PartialAlbum));
            Assert.That(presence.Tracks, Has.Count.EqualTo(11));
            Assert.That(presence.Complete, Is.False);
            Assert.That(rig.Work.Library.Read(c => c.Scalar<long>("SELECT count(*) FROM enrichment_item WHERE known_release_mbid=@edition AND outcome='pending' AND cover_pending=1",
                ("@edition", edition.Id))), Is.EqualTo(11));
            Assert.That(rig.Work.Library.Read(c => c.Scalar<long>("SELECT count(*) FROM release WHERE mbid=@edition", ("@edition", edition.Id))), Is.EqualTo(1));
        });
        var path = rig.Work.Library.Read(c => c.Scalar<string>("SELECT path FROM file ORDER BY id LIMIT 1"))!;
        var tags = rig.Work.Library.Tags.Read(path, PocketMusic.Core.Library.Tags.ContainerSniffer.Sniff(path));
        Assert.That(tags.ReleaseMbid, Is.EqualTo(edition.Id));

        var file = rig.Work.Library.Read(c => c.Scalar<long>("SELECT file_id FROM enrichment_item ORDER BY file_id LIMIT 1"));
        rig.Metadata.Network.Status(u => u.Host == "coverartarchive.org", HttpStatusCode.InternalServerError);
        await rig.Metadata.Engine.EnrichAsync(file, default);
        Assert.That((await rig.Metadata.Store.LoadAsync(file))?.Outcome, Is.EqualTo(EnrichmentOutcome.Unavailable));

        await rig.Metadata.Store.RequeueAsync(EnrichmentOutcome.Unavailable);
        rig.Metadata.Network.Route(u => u.Host == "coverartarchive.org", _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(File.ReadAllBytes(AudioFiles.Fixture("cover-blue.png"))),
        });
        await rig.Metadata.Engine.EnrichAsync(file, default);
        var enriched = await rig.Metadata.Store.LoadAsync(file);
        Assert.Multiple(() =>
        {
            Assert.That(enriched?.Outcome, Is.EqualTo(EnrichmentOutcome.Found));
            Assert.That(rig.Metadata.Network.MusicBrainzIdentificationCalls, Is.Zero, "the stored edition is not searched for again");
            Assert.That(rig.Metadata.Network.CreditsCalls, Is.EqualTo(1),
                "the credits of the recording the download brought are looked up once");
            Assert.That(rig.Metadata.Network.MusicBrainzCalls, Is.EqualTo(1), "and that is the only MusicBrainz request");
        });
    }

    [Test]
    public async Task AnAlbumImportedAfterConfirmationIsSkippedAtProcessStart()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var edition = BatchEdition("already");
        var root = await rig.Downloads.StartAsync(new(edition.Artist), null, [Prepare(edition, Copy(edition, "first"))], false, false);
        await rig.SeedAlbumAsync(edition, edition.Tracks.Count);

        await rig.Work.RunAsync();

        var album = (await rig.Work.ChildrenAsync(root!.Value)).Single();
        Assert.Multiple(() =>
        {
            Assert.That(rig.Work.Engine.Units, Is.Empty);
            Assert.That(album.State, Is.EqualTo(DownloadState.Imported));
            Assert.That(album.Reason, Is.EqualTo(DownloadReason.AlreadyInCollection));
        });
    }

    [Test]
    public async Task PausingAnAlbumLeavesTheOtherRunningAndCancellingLeavesPublishedTracks()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Work.Verifier.Probe = _ => new MediaProbe(true, 120_000);
        var first = BatchEdition("slow");
        var second = BatchEdition("normal");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeEngine.Script transfer = (unit, root, token) => unit.Owner.Title == first.Title
            ? Held(unit, root, gate.Task, token) : FakeEngine.DownloadAll(unit, root, "251", token);
        rig.Work.Engine.Scripts.Enqueue(transfer);
        rig.Work.Engine.Scripts.Enqueue(transfer);
        var id = (await rig.Downloads.StartAsync(new(first.Artist), null,
            [Prepare(first, Copy(first, "one")), Prepare(second, Copy(second, "two"))], false, false))!.Value;
        var albums = await rig.Work.ChildrenAsync(id);
        var run = rig.Work.Runner.RunAsync();
        try
        {
            await DownloadHarness.WaitUntilAsync(() => rig.Work.Engine.Units.Any(u => u.Owner.Id == albums[0].Id), "the running album");
            await rig.Work.Coordinator.PauseAsync(albums[0].Id);
            await rig.Work.WaitForStateAsync(albums[1].Id, DownloadState.Imported);
            Assert.That((await rig.Work.JobAsync(albums[0].Id)).State, Is.EqualTo(DownloadState.Paused));
            Assert.That(await rig.Work.Coordinator.CountUnfinishedAsync(id), Is.EqualTo(1));
            await rig.Work.Coordinator.CancelAsync(id);
            Assert.That((await rig.Downloads.PresenceAsync(second)).Complete, Is.True);
            Assert.That((await rig.Work.JobAsync(id)).State, Is.EqualTo(DownloadState.Cancelled));
        }
        finally
        {
            gate.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    [Test]
    public async Task FailureStaysInTheSummaryAfterMovingTheAlbumToWishlist()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Work.Verifier.Probe = _ => new MediaProbe(true, 120_000);
        var found = BatchEdition("found");
        var absent = BatchEdition("absent");
        var id = (await rig.Downloads.StartAsync(new(found.Artist), null,
            [Prepare(found, Copy(found, "copied")), Prepare(absent)], false, false))!.Value;

        await rig.Work.RunAsync();

        var jobs = await rig.Work.Store.GetAllAsync();
        var first = jobs.Single(j => j.Id == id);
        var albums = jobs.Where(j => j.Kind == DownloadKind.Album).ToList();
        var missing = albums.Single(j => j.Reason == DownloadReason.NoMatchingCopy);
        var progress = DownloadAggregation.ProgressOf(jobs.Where(j => j.Kind == DownloadKind.Track).ToList(), albums);
        Assert.Multiple(() =>
        {
            Assert.That(DownloadActions.SectionOf(first), Is.EqualTo(DownloadSection.Errors));
            Assert.That(DownloadTexts.Status(first, progress), Is.EqualTo("Скачано 1 из 2 · 1 не найден"));
            Assert.That(DownloadActions.For(missing), Does.Contain(DownloadAction.AddToWishlist));
        });
        await rig.Wishlist.AddAsync(WishlistItem.ForEdition(missing.Discography!.Edition!));
        await rig.Work.Store.MarkDiscographyHandledAsync(missing.Id);
        var updated = await rig.Work.JobAsync(id);
        Assert.That(DownloadActions.SectionOf(updated), Is.EqualTo(DownloadSection.Done));
        Assert.That(DownloadTexts.Status(updated, progress), Is.EqualTo("Скачано 1 из 2 · 1 не найден"));
        Assert.That((await rig.Wishlist.ListAsync()).Single().Edition!.Id, Is.EqualTo(absent.Id));
    }

    [Test]
    public void DownloadsNamesTheDiscographyInRussian()
    {
        Assert.That(DownloadTexts.SourceLine(new DownloadJob { Kind = DownloadKind.Discography, Source = "Discography" }),
            Is.EqualTo("Дискография"));
    }

    [Test]
    public void NotificationAndStoredSummaryUseAlbumAndTrackTotals()
    {
        var root = new DownloadJob { Id = 1, Kind = DownloadKind.Discography, State = DownloadState.Downloading,
            Title = "Radiohead", Artist = "Radiohead", Discography = new() };
        var albums = Enumerable.Range(0, 9).Select(i => new DownloadJob { Id = 2 + i, ParentId = root.Id, Kind = DownloadKind.Album,
            State = i < 6 ? DownloadState.Imported : DownloadState.Downloading }).ToList();
        var tracks = Enumerable.Range(0, 112).Select(i => new DownloadJob { Id = 20 + i, ParentId = albums[i % 9].Id,
            Kind = DownloadKind.Track, State = i < 71 ? DownloadState.Imported : DownloadState.Downloading }).ToList();
        var other = new DownloadJob { Id = 200, Kind = DownloadKind.Track, State = DownloadState.Downloading };
        Assert.That(DownloadTexts.Notification([other, root, .. albums, .. tracks]), Is.EqualTo("Дискография Radiohead: 6/9 альбомов · 71/112 треков"));
    }

    private static async IAsyncEnumerable<EngineEvent> Held(DownloadUnit unit, string root, Task gate, [EnumeratorCancellation] CancellationToken token)
    {
        await gate.WaitAsync(token);
        await foreach (var item in FakeEngine.DownloadAll(unit, root, "251", token))
            yield return item;
    }

    private static async IAsyncEnumerable<EngineEvent> Preferred(DownloadUnit unit, string root, [EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var item in FakeEngine.DownloadAll(unit, root, "251", token))
            yield return item is ItemStarted started ? started with { Quality = "MP3 320" } : item;
    }

    private static async IAsyncEnumerable<EngineEvent> Unavailable(DownloadUnit unit, [EnumeratorCancellation] CancellationToken token)
    {
        await Task.Yield();
        token.ThrowIfCancellationRequested();
        foreach (var track in unit.Tracks)
            yield return new ItemFailed(EngineError.Unavailable, "playlist_removed") { SourceId = track.SourceId, Index = track.ItemIndex };
    }
}
