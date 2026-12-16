using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Sources;

namespace PocketMusic.Tests.Health;

/// <summary>
/// The offers of «Есть копии лучше» keep the copy the check found and follow «Достаточное качество»; single tracks are checked as tracks.
/// </summary>
public sealed class QualityOfferTests
{
    [Test]
    public async Task ReplaceQueuesTheCopyTheCheckFound_WithoutANewSearch()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var release = await rig.AlbumAsync("Группа крови");
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.FoundCopy(album, "mp3", 320));
        await rig.RunAsync();
        await rig.HashAsync();
        var offer = (await rig.Offers.ListAsync()).Single();
        var probes = new List<int>();

        var start = await rig.Replacement(probes: probes).ReplaceAsync(offer);

        Assert.Multiple(async () =>
        {
            Assert.That((offer.HasCopy, offer.Unavailable), Is.EqualTo((true, false)));
            Assert.That(start, Is.EqualTo(BetterCopyStart.Queued));
            Assert.That(rig.Asked, Has.Count.EqualTo(1), "no new search");
            Assert.That(probes, Is.EqualTo(new[] { 3 }), "the folder of the peer is looked at first");
            Assert.That(rig.Library.Read(c => c.Query("SELECT b.track_id FROM better_copy_job b JOIN track t ON t.id = b.track_id WHERE t.release_id = @r ORDER BY 1",
                r => r.GetInt64(0), ("@r", release))), Has.Count.EqualTo(3), "every track of the copy");
            Assert.That((await rig.H.Store.GetAllAsync()).Where(job => job.IsReplacement).Select(job => job.Source).Distinct(), Is.EqualTo(new[] { SourceIds.Soulseek }));
            Assert.That(await rig.Offers.ListAsync(), Is.Empty, "the offer waits while the copy comes");
        });
    }

    [Test]
    public async Task ACopyOfAnotherSourceIsQueuedWithoutALook()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        await rig.AlbumAsync("Группа крови", "opus", 70);
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.FoundCopy(album, "opus", 160, "YouTubeMusic"));
        await rig.RunAsync();
        await rig.HashAsync();
        var probes = new List<int>();

        var start = await rig.Replacement(probes: probes).ReplaceAsync((await rig.Offers.ListAsync()).Single());

        Assert.That((start, probes.Count), Is.EqualTo((BetterCopyStart.Queued, 0)));
    }

    [Test]
    public async Task ACopyWhosePeerIsOfflineIsUnavailable_TheOfferStays_AndNothingIsQueued()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var release = await rig.AlbumAsync("Группа крови");
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.FoundCopy(album, "mp3", 320));
        await rig.RunAsync();
        await rig.HashAsync();
        var told = 0;
        rig.Offers.Changed += () => told++;

        var start = await rig.Replacement(reachable: false).ReplaceAsync((await rig.Offers.ListAsync()).Single());

        var offer = (await rig.Offers.ListAllAsync()).Single();
        Assert.Multiple(async () =>
        {
            Assert.That(start, Is.EqualTo(BetterCopyStart.Unavailable));
            Assert.That((offer.Unavailable, offer.HasCopy, told), Is.EqualTo((true, true, 1)));
            Assert.That(await rig.H.Store.GetAllAsync(), Is.Empty);
        });

        // When the peer is back, the same offer queues its copy and is no longer marked.
        Assert.That(await rig.Replacement().ReplaceAsync(offer), Is.EqualTo(BetterCopyStart.Queued));
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE album_replacement SET state = 'cancelled' WHERE release_id = @r", ("@r", release)));
        Assert.That((await rig.Offers.ListAsync()).Single().Unavailable, Is.False);
    }

    [Test]
    public async Task ACopyThatDidNotComeLeavesTheOfferUnavailable_AReplacementEndsIt()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var lost = await rig.AlbumAsync("Потерян");
        var replaced = await rig.AlbumAsync("Заменён");
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.FoundCopy(album, "mp3", 320));
        await rig.RunAsync();
        rig.Time.Advance(TimeSpan.FromMinutes(1));

        await rig.Library.Writer.ExecuteAsync(c =>
        {
            foreach (var (release, state, reason) in new[] { (lost, "rejected", "lost"), (replaced, "replaced", (string?)null) })
                c.Execute("INSERT INTO album_replacement (release_id, candidate_key, state, reason, created_at) VALUES (@r, 'x', @s, @reason, @now)",
                    ("@r", release), ("@s", state), ("@reason", reason), ("@now", rig.Time.GetUtcNow().ToUnixTimeMilliseconds()));
        });

        Assert.That((await rig.Offers.ListAsync()).Select(offer => (offer.ReleaseId, offer.Unavailable)), Is.EqualTo(new[] { (lost, true) }));
    }

    [Test]
    public async Task AnOfferOfAnEarlierVersionSearchesAgain()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        await rig.AlbumAsync("Группа крови");
        await rig.RunAsync();
        var offer = (await rig.Offers.ListAsync()).Single();

        Assert.That((offer.HasCopy, await rig.Replacement().ReplaceAsync(offer)), Is.EqualTo((false, (BetterCopyStart?)null)));
    }

    [Test]
    public async Task WithoutTheClientOfSoulseekTheSheetSearchesAgain()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        await rig.AlbumAsync("Группа крови");
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.FoundCopy(album, "mp3", 320));
        await rig.RunAsync();
        var replacement = new OfferReplacement(rig.Offers, rig.Copies, rig.Library.Log.For<OfferReplacement>()) { SoulseekUsable = () => false };

        Assert.That(await replacement.ReplaceAsync((await rig.Offers.ListAsync()).Single()), Is.Null);
    }

    [Test]
    public async Task WhatReachesTheGoalIsNotAskedAbout_AHigherGoalAsksAtOnce()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        await rig.AlbumAsync("Хороший", "mp3", 256);
        await rig.AlbumAsync("Слабый", "mp3", 128);

        await rig.RunAsync();
        Assert.That(rig.Asked, Is.EqualTo(new[] { "Слабый" }));

        rig.Asked.Clear();
        rig.Quality.SetGoal(QualityGoal.High);
        await rig.RunLaterAsync(1);
        Assert.That(rig.Asked, Is.EquivalentTo(new[] { "Хороший", "Слабый" }), "both were checked under a lower goal");

        rig.Asked.Clear();
        rig.Quality.SetGoal(QualityGoal.Standard);
        await rig.RunLaterAsync(1);
        Assert.That(rig.Asked, Is.Empty, "a lower goal asks nothing again");
    }

    [Test]
    public async Task AnOfferTheOwnerNoLongerNeedsUnderTheGoalGoes()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        rig.Quality.SetGoal(QualityGoal.High);
        var release = await rig.AlbumAsync("Альбом", "mp3", 192);
        await rig.LooseTrackAsync("Сингл", "mp3", 192);
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.FoundCopy(album, "mp3", 320));
        rig.TrackAnswer = (track, _) => Task.FromResult(AlbumQualityRig.ForTrack(track, copies: [("Soulseek", "mp3", 320)]));
        await rig.RunAsync();
        Assert.That(await rig.Offers.ListAllAsync(), Has.Count.EqualTo(2));

        // The files turn out better than they seemed, but still below «MP3 320».
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET bitrate = 256"));
        Assert.That(await rig.Offers.ListAllAsync(), Has.Count.EqualTo(2));

        rig.Quality.SetGoal(QualityGoal.Standard);
        Assert.Multiple(async () =>
        {
            Assert.That(await rig.Offers.ListAllAsync(), Is.Empty, "MP3 256 reaches «Обычное»");
            Assert.That(await rig.Offers.FindAsync(release), Is.Null);
        });
    }

    [Test]
    public async Task ASingleTrackIsCheckedAsATrack_ItsOfferKeepsTheCopy_AndReplaceQueuesIt()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var track = await rig.LooseTrackAsync("Сингл");
        await rig.AlbumAsync("Альбом");
        rig.TrackAnswer = (facts, _) => Task.FromResult(AlbumQualityRig.ForTrack(facts, copies: [("YouTubeMusic", "opus", 160), ("Soulseek", "flac", 0)]));

        Assert.That(await rig.RunAsync(), Is.EqualTo(AlbumQualityOutcome.Done));
        await rig.HashAsync();

        var offer = (await rig.Offers.ListAllAsync()).OfType<TrackQualityOffer>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(rig.AskedTracks, Is.EqualTo(new[] { "Сингл 1" }), "the tracks of an album are no single tracks");
            Assert.That(rig.Asked, Is.EqualTo(new[] { "Альбом" }));
            Assert.That((offer.TrackId, offer.Title, offer.Artist, offer.Quality, offer.CurrentQuality, offer.HasCopy),
                Is.EqualTo((track, "Сингл 1", "Кино", "Opus 160", "MP3 128", true)), "the copy that reaches the goal, not the FLAC");
        });

        var start = await rig.Replacement().ReplaceAsync(offer);

        Assert.Multiple(async () =>
        {
            Assert.That(start, Is.EqualTo(BetterCopyStart.Queued));
            Assert.That((await rig.H.Store.GetAllAsync()).Single(job => job.IsReplacement).Replacement!.TrackId, Is.EqualTo(track));
            Assert.That((await rig.Offers.ListAllAsync()).OfType<TrackQualityOffer>(), Is.Empty, "the offer waits while the copy comes");
        });
    }

    [Test]
    public async Task SingleTracksHaveADayOfTheirOwn_ThoseNotMeasuredWait_AndRefusedQualityIsNotOfferedAgain()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var tracks = new List<long>();
        for (var i = 1; i <= AlbumQualityCheck.PerDay + 1; i++)
            tracks.Add(await rig.LooseTrackAsync("Сингл " + i));
        var unmeasured = await rig.LooseTrackAsync("Не измерен");
        await rig.Library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE file SET bitrate = NULL WHERE id = (SELECT file_id FROM track_file WHERE track_id = @t)", ("@t", unmeasured)));
        for (var i = 1; i <= AlbumQualityCheck.PerDay; i++)
            await rig.AlbumAsync("Альбом " + i);
        rig.TrackAnswer = (facts, _) => Task.FromResult(AlbumQualityRig.ForTrack(facts, copies: [("Soulseek", "mp3", 192)]));

        await rig.RunAsync();
        Assert.That((rig.Asked.Count, rig.AskedTracks.Count), Is.EqualTo((AlbumQualityCheck.PerDay, AlbumQualityCheck.PerDay)));
        Assert.That(rig.AskedTracks, Does.Not.Contain("Не измерен 1"));

        var first = (await rig.Offers.ListAllAsync()).OfType<TrackQualityOffer>().Single(offer => offer.TrackId == tracks[0]);
        await rig.Offers.RefuseAsync(first);
        rig.AskedTracks.Clear();
        await rig.RunLaterAsync(31);
        Assert.Multiple(async () =>
        {
            Assert.That(rig.AskedTracks, Does.Contain("Сингл 1 1"));
            Assert.That((await rig.Offers.ListAllAsync()).OfType<TrackQualityOffer>().Select(offer => offer.TrackId), Does.Not.Contain(tracks[0]),
                "MP3 192 was refused");
        });
    }

    [Test]
    public async Task ATrackSearchWithoutAnAnswerIsNoCheck()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        await rig.LooseTrackAsync("Сингл");
        rig.TrackAnswer = (facts, _) => Task.FromResult(AlbumQualityRig.ForTrack(facts, failed: true));

        await rig.RunAsync();

        Assert.That(rig.Library.Read(c => (c.Scalar<long>("SELECT count(asked_at) FROM track_quality_check"), c.Scalar<long>("SELECT count(checked_at) FROM track_quality_check"))),
            Is.EqualTo((1L, 0L)));
    }

    [Test]
    public async Task ReplaceAndRefuseTakeTheOfferThatWasShown_NotOneALaterLookFound()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var release = await rig.AlbumAsync("Группа крови");
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.FoundCopy(album, "mp3", 320));
        await rig.RunAsync();
        await rig.HashAsync();
        var shown = (await rig.Offers.ListAsync()).Single();

        // A month later the check found another copy.
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.FoundCopy(album, "aac", 256));
        await rig.RunLaterAsync(31);
        var now = (await rig.Offers.ListAsync()).Single();
        Assert.That(now.Quality, Is.EqualTo("AAC 256"));

        Assert.That(await rig.Replacement().ReplaceAsync(shown), Is.EqualTo(BetterCopyStart.Changed));
        await rig.Offers.RefuseAsync(shown);
        Assert.Multiple(async () =>
        {
            Assert.That(await rig.H.Store.GetAllAsync(), Is.Empty, "nothing is queued");
            Assert.That(rig.Library.Read(c => c.Scalar<string?>("SELECT refused_codec FROM album_quality_check WHERE release_id = @r", ("@r", release))),
                Is.Null, "the answer was about the copy shown");
            Assert.That((await rig.Offers.ListAsync()).Single().Quality, Is.EqualTo("AAC 256"));
        });

        // The files changed since the copy was weighed.
        await rig.ReplaceFileAsync(release);
        Assert.That(await rig.Replacement().ReplaceAsync(now), Is.EqualTo(BetterCopyStart.Changed));
    }

    [Test]
    public async Task AnAlbumIsWeighedByEachTrack_OneBelowTheGoalIsEnough()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var release = await rig.AlbumAsync("Смесь", "opus", 130);
        await rig.Library.Writer.ExecuteAsync(c =>
        {
            var file = c.Scalar<long>("SELECT tf.file_id FROM track_file tf WHERE tf.track_id = (SELECT min(id) FROM track WHERE release_id = @r)",
                ("@r", release));
            c.Execute("UPDATE file SET codec = 'aac', bitrate = 230 WHERE id = @f", ("@f", file));
            c.Execute("UPDATE file_analysis SET state = 'done', effective_bitrate_kbps = 230 WHERE file_id = @f", ("@f", file));
        });
        var album = (await rig.Copies.ReadAlbumAsync(release))!;
        rig.Answer = (facts, _) => Task.FromResult(AlbumQualityRig.FoundCopy(facts, "mp3", 320));

        await rig.RunAsync();

        Assert.Multiple(async () =>
        {
            Assert.That((album.Quality.Caption, album.QualityFor(QualityGoal.Standard).Caption), Is.EqualTo(("Opus 130", "AAC 230")));
            Assert.That(rig.Asked, Is.EqualTo(new[] { "Смесь" }), "the AAC track is below «Обычное»");
            Assert.That((await rig.Offers.ListAsync()).Single().CurrentQuality, Is.EqualTo("AAC 230"));
        });
    }

    [TestCase("pending", TestName = "AFileWhoseAnalysisIsToComeWaits_ItsContainerBitrateIsNoMeasure")]
    [TestCase("failed", TestName = "AFileTheAnalysisCouldNotMeasureIsNotWeighedByItsContainer")]
    public async Task AFileTheAnalysisHasNotMeasuredWaits(string analysis)
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var track = await rig.LooseTrackAsync("Сингл", "mp3", 320);
        // A scanned file: the container says MP3 320, the analysis finds 128 (or could not read it).
        await rig.Library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE file_analysis SET state = @s WHERE file_id = (SELECT file_id FROM track_file WHERE track_id = @t)", ("@s", analysis), ("@t", track)));
        rig.TrackAnswer = (facts, _) => Task.FromResult(AlbumQualityRig.ForTrack(facts, copies: [("YouTubeMusic", "opus", 160)]));

        await rig.RunAsync();
        Assert.Multiple(() =>
        {
            Assert.That(rig.AskedTracks, Is.Empty);
            Assert.That(rig.Library.Read(c => c.Scalar<long>("SELECT count(*) FROM track_quality_check")), Is.Zero, "not even marked checked");
        });

        await rig.Library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE file_analysis SET state = 'done', effective_bitrate_kbps = 128 WHERE file_id = (SELECT file_id FROM track_file WHERE track_id = @t)",
            ("@t", track)));
        await rig.RunAsync();
        Assert.That(rig.AskedTracks, Is.EqualTo(new[] { "Сингл 1" }));
    }

    [Test]
    public async Task ATrackOfferTellsWhatBecameOfItsDownload()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var track = await rig.LooseTrackAsync("Сингл");
        rig.TrackAnswer = (facts, _) => Task.FromResult(AlbumQualityRig.ForTrack(facts, copies: [("YouTubeMusic", "opus", 160)]));
        await rig.RunAsync();
        await rig.HashAsync();
        Assert.That(await rig.Replacement().ReplaceAsync((await rig.Offers.ListAllAsync()).Single()), Is.EqualTo(BetterCopyStart.Queued));
        var job = (await rig.H.Store.GetAllAsync()).Single(job => job.IsReplacement).Id;
        async Task<TrackQualityOffer?> Offer() => (await rig.Offers.ListAllAsync()).OfType<TrackQualityOffer>().SingleOrDefault();
        Task SetAsync(string state, string reason) => rig.Library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE download_job SET state = @s, reason = @r WHERE id = @j", ("@s", state), ("@r", reason), ("@j", job)));

        Assert.That(await Offer(), Is.Null, "the copy is on its way");
        await SetAsync("waiting_for_user", "choice_required");
        Assert.That((await Offer())?.Unavailable, Is.True, "its peer went: another file is asked for");
        await SetAsync("failed", "other");
        Assert.That((await Offer())?.Unavailable, Is.True, "the download failed");
        Assert.That((await Offer())!.TrackId, Is.EqualTo(track));

        // The owner stopped it, then downloaded the same copy from the sheet, which failed: that download is not the offer's.
        await SetAsync("cancelled", "target_revoked");
        var key = rig.Library.Read(c => c.Scalar<string>("SELECT candidate_key FROM track_quality_offer"))!;
        var sheet = (await rig.H.Coordinator.EnqueueReplacementAsync(track, (await rig.Swaps.GetVersionAsync(track))!,
            Core.DataSafety.Publishing.FileSwapKind.Manual, Acquisition.ReplacementTargetTests.Candidate("sheet"),
            created: (c, id) => BetterCopySearch.Remember(c, id, track,
                new CopyCandidate(new CandidateRef(key), "YouTube Music", new QualityFacts("opus", 160) { Evidence = QualityEvidence.Declared }), null, 0)))!.Value;
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE download_job SET state = 'failed', reason = 'other' WHERE id = @j", ("@j", sheet)));
        Assert.That((await Offer())?.Unavailable, Is.False, "only the download «Заменить» queued tells of the offer");
    }

    [Test]
    public async Task AnOfferRefusedOrLookedAtAgainWhileItsPeerIsAsked_OrWhoseFileWasRewritten_QueuesNothing()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var release = await rig.AlbumAsync("Группа крови");
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.FoundCopy(album, "mp3", 320));
        await rig.RunAsync();
        await rig.HashAsync();
        OfferReplacement Probing(Func<Task> meanwhile) => new(rig.Offers, rig.Copies, rig.Library.Log.For<OfferReplacement>())
        {
            Reachable = async (_, _) =>
            {
                await meanwhile();
                return true;
            },
            SoulseekUsable = () => true,
        };
        long Queued() => rig.Library.Read(c => c.Scalar<long>("SELECT (SELECT count(*) FROM download_job) + (SELECT count(*) FROM album_replacement)"));

        // «Не предлагать» while the folder of the peer is listed.
        var shown = (await rig.Offers.ListAsync()).Single();
        Assert.That(await Probing(() => rig.Offers.RefuseAsync(shown)).ReplaceAsync(shown), Is.EqualTo(BetterCopyStart.Changed));
        Assert.That(Queued(), Is.Zero);

        // A later look kept another copy meanwhile.
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM album_quality_check"));
        await rig.RunAsync();
        shown = (await rig.Offers.ListAsync()).Single();
        Assert.That(await Probing(() => rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE album_quality_offer SET found_at = found_at + 1")))
            .ReplaceAsync(shown), Is.EqualTo(BetterCopyStart.Changed));
        Assert.That(Queued(), Is.Zero);

        // A file of the album was rewritten in place since the look: the same file, other bytes.
        shown = (await rig.Offers.ListAsync()).Single();
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE file SET size = size + 1 WHERE id = (SELECT tf.file_id FROM track_file tf WHERE tf.is_primary = 1
                AND tf.track_id = (SELECT min(id) FROM track WHERE release_id = @r))
            """, ("@r", release)));
        Assert.That(await rig.Replacement().ReplaceAsync(shown), Is.EqualTo(BetterCopyStart.Changed));
        Assert.That(Queued(), Is.Zero);
    }

    [Test]
    public async Task AnOfferOfAnAlbumIsQueuedWholeOrNotAtAll_ItsLastTrackChangedWhileItIsQueuedStopsIt()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var release = await rig.AlbumAsync("Группа крови");
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.FoundCopy(album, "mp3", 320));
        await rig.RunAsync();
        await rig.HashAsync();
        var shown = (await rig.Offers.ListAsync()).Single();
        // The last track gets another file right after the download of the track before it is queued.
        var last = rig.Library.Read(c => c.Scalar<long>("SELECT max(id) FROM track WHERE release_id = @r", ("@r", release)));
        var queued = 0;
        rig.H.Store.Changed += () =>
        {
            if (Interlocked.Increment(ref queued) != 2)
                return;
            rig.Library.Writer.ExecuteAsync(c =>
            {
                var file = c.Insert("""
                    INSERT INTO file (path, size, mtime, sha256, container, codec, bitrate, duration_ms, tags_read_at)
                    VALUES ('edited.mp3', 1, 0, @sha, 'mp3', 'mp3', 128, 200000, 0)
                    """, ("@sha", new string('e', 64)));
                c.Execute("UPDATE track_file SET is_primary = 0 WHERE track_id = @t", ("@t", last));
                c.Execute("INSERT INTO track_file (track_id, file_id, is_primary) VALUES (@t, @f, 1)", ("@t", last), ("@f", file));
            }).GetAwaiter().GetResult();
        };

        Assert.That(await rig.Replacement().ReplaceAsync(shown), Is.EqualTo(BetterCopyStart.Changed));
        Assert.Multiple(() =>
        {
            Assert.That(queued, Is.GreaterThanOrEqualTo(2), "two tracks were queued before the last one changed");
            Assert.That(rig.Library.Read(c => c.Query("SELECT state, reason FROM album_replacement", r => (r.GetString(0), r.GetStringOrNull(1)))),
                Is.EqualTo(new[] { ("cancelled", (string?)Core.DataSafety.Publishing.FileSwapService.Changed) }));
            Assert.That(rig.Library.Read(c => c.Scalar<long>("SELECT count(*) FROM download_job WHERE state NOT IN ('cancelled', 'failed', 'imported')")),
                Is.Zero, "no track of the album goes on by itself");
        });
    }

    [Test]
    public async Task ATrackOfferWhoseFileWasRewrittenQueuesNothing()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var track = await rig.LooseTrackAsync("Сингл");
        rig.TrackAnswer = (facts, _) => Task.FromResult(AlbumQualityRig.ForTrack(facts, copies: [("YouTubeMusic", "opus", 160)]));
        await rig.RunAsync();
        await rig.HashAsync();
        var shown = (await rig.Offers.ListAllAsync()).OfType<TrackQualityOffer>().Single();
        await rig.Library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE file SET mtime = mtime + 1000 WHERE id = (SELECT file_id FROM track_file WHERE track_id = @t AND is_primary = 1)", ("@t", track)));

        Assert.That(await rig.Replacement().ReplaceAsync(shown), Is.EqualTo(BetterCopyStart.Changed));
        Assert.That(await rig.H.Store.GetAllAsync(), Is.Empty);
    }

    [Test]
    public async Task AnAutomaticCopyThatWaitsForTheOwnerIsWithdrawn_AndItsOfferSaysSo()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        await rig.LooseTrackAsync("Сингл");
        rig.TrackAnswer = (facts, _) => Task.FromResult(AlbumQualityRig.ForTrack(facts, copies: [("YouTubeMusic", "opus", 160)]));
        await rig.RunAsync();
        await rig.HashAsync();
        await rig.Services.QualityReplacement.SetAsync(true);
        var replacements = new QualityReplacements(rig.Offers, rig.Copies, rig.Replacement(), rig.Services, rig.Calm, rig.H.Coordinator, rig.H.Store,
            rig.Swaps, rig.Library.Writer, rig.Time, rig.Library.Log.For<QualityReplacements>())
        {
            Step = _ => Task.FromResult<ITransferStep?>(new FreeStep()),
            // The source asks to sign in.
            Run = async (id, _, _) =>
            {
                await rig.Library.Writer.ExecuteAsync(c => c.Execute(
                    "UPDATE download_job SET state = 'waiting_for_user', reason = 'sign_in_required' WHERE id = @j", ("@j", id)));
                return UpgradeRunEnd.Finished;
            },
        };

        await replacements.RunAsync(default);

        var job = rig.Library.Read(c => c.Scalar<long>("SELECT job_id FROM quality_replacement"));
        Assert.Multiple(async () =>
        {
            Assert.That((await rig.H.Store.GetAsync(job))!.State, Is.EqualTo(DownloadState.Cancelled), "nobody sees a hidden download");
            Assert.That((await rig.Offers.ListAllAsync()).OfType<TrackQualityOffer>().Single().Unavailable, Is.True);
        });
    }

    [Test]
    public async Task ADatabaseOfTheVersionBeforeGetsTheTablesOfTheTracks()
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        connection.Open();
        await new MigrationRunner(MigrationRunner.LoadEmbedded().Where(m => m.Version <= 57)).ApplyAsync(connection, CancellationToken.None);
        connection.Execute("""
            INSERT INTO artist (id, name, name_norm, sort_name) VALUES (1000, 'Кино', 'кино', 'кино');
            INSERT INTO release (id, title, title_norm, album_artist_id, created_at) VALUES (7, 'Альбом', 'альбом', 1000, 0);
            INSERT INTO album_quality_offer (release_id, files, source, codec, kbps, quality, current_quality, found_at) VALUES (7, 'x', 'Soulseek', 'mp3', 320, 'MP3 320', 'MP3 128', 1);
            """);

        await new MigrationRunner().ApplyAsync(connection, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(connection.Scalar<long>("SELECT count(*) FROM album_quality_offer WHERE copy_json IS NULL AND unavailable_at IS NULL"), Is.EqualTo(1),
                "an offer of the version before keeps no copy: the sheet searches again");
            Assert.That(connection.Scalar<long>("SELECT (SELECT count(*) FROM track_quality_check) + (SELECT count(*) FROM track_quality_offer)"), Is.Zero);
            Assert.That(new[] { "track_quality_check", "track_quality_offer" }.Select(Core.DataSafety.TableClasses.Classify),
                Is.All.EqualTo(Core.DataSafety.TableClass.Open));
            Assert.That(Core.DataSafety.TableClasses.FindUnclassified(connection), Is.Empty);
        });
    }
}
