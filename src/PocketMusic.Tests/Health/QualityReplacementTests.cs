using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Tests.Acquisition;

namespace PocketMusic.Tests.Health;

/// <summary>
/// «Заменять автоматически»: a sure copy an offer keeps is downloaded without a press, under a consent of its own that only the check can have,
/// in the background and out of the owner's queue; an album whole or not at all, and quietly; «Вернуть прежнюю» brings the files back.
/// </summary>
public sealed class QualityReplacementTests
{
    [Test]
    public async Task ItIsChosenOnlyUnderTheCheck_AndItsOperationDownloadsOnly()
    {
        await using var rig = await AlbumQualityRig.CreateAsync(on: false);
        var services = rig.Services;
        Assert.ThrowsAsync<OutboundServiceDisabledException>(() => services.QualityReplacement.SetAsync(true), "not without the check");

        await services.AlbumQuality.SetAsync(true);
        await services.QualityReplacement.SetAsync(true);
        Assert.That(services.QualityReplacement.Enabled, Is.True);
        await services.AlbumQuality.SetAsync(false);
        Assert.That(services.QualityReplacement.Enabled, Is.False, "the check takes it along");

        const OutboundOperation op = OutboundOperation.QualityReplacement;
        Assert.Multiple(() =>
        {
            Assert.That(OutboundRegistry.HttpProvider(op, new("https://music.youtube.com/youtubei/v1/search"), HttpMethod.Post, false), Is.Null, "no search");
            Assert.That(OutboundRegistry.HttpProvider(op, new("https://musicbrainz.org/ws/2/release?release-group=x"), HttpMethod.Get, false), Is.Null);
            Assert.That(OutboundRegistry.HttpProvider(op, new("https://coverartarchive.org/release/x"), HttpMethod.Get, false), Is.Null);
            Assert.That(OutboundRegistry.HttpProvider(op, new("https://bandcamp.com" + Core.Sources.Bandcamp.BandcampAddresses.Search), HttpMethod.Post, false), Is.Null);
            Assert.That(OutboundRegistry.AllowsProcess(op, OutboundProvider.YouTubeMusic), Is.True, "yt-dlp downloads the copy");
            // Whatever the download of the owner may reach, this one may too, and nothing more.
            foreach (var uri in new[] { "https://music.youtube.com/youtubei/v1/browse", "https://example.bandcamp.com/track/x", "https://api-v2.soundcloud.com/tracks/1" })
                foreach (var method in new[] { HttpMethod.Get, HttpMethod.Post })
                {
                    var download = OutboundRegistry.HttpProvider(OutboundOperation.Download, new(uri), method, false);
                    var replacement = OutboundRegistry.HttpProvider(op, new(uri), method, false);
                    Assert.That(replacement is null || replacement == download, $"{method} {uri}");
                }

            // The check itself still downloads nothing.
            Assert.That(OutboundRegistry.AllowsProcess(OutboundOperation.AlbumQualityCheck, OutboundProvider.YouTubeMusic), Is.False);
        });

        using (OutboundIntent.BeginAutomatic(new AutomaticWork(() => true) { Intent = new OutboundIntent(op) }))
            Assert.That(OutboundIntent.MayConnectSoulseek, Is.True, "a copy of a peer needs the sign-in");
    }

    [Test]
    public async Task ASureCopyOfAnAlbumIsQueuedForTheBackground_OutOfTheQueue_AndTriedOnce()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var release = await rig.AlbumAsync("Группа крови");
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.FoundCopy(album, "mp3", 320));
        await rig.RunAsync();
        await rig.HashAsync();
        await rig.Services.QualityReplacement.SetAsync(true);
        var ran = new List<long>();
        var replacements = Replacements(rig, ran);
        var changed = 0;
        replacements.Changed += () => changed++;

        Assert.That(await replacements.RunAsync(default), Is.EqualTo(QualityReplacementOutcome.Done));

        var jobs = await Task.WhenAll(ran.Distinct().Select(rig.H.Store.GetAsync));
        Assert.Multiple(async () =>
        {
            Assert.That(ran, Has.Count.EqualTo(3), "every track of the album, in the background");
            Assert.That(jobs.Select(job => (job!.AutoReplace, job.RunsAtNight, job.GrantEpoch is not null)), Is.All.EqualTo((true, true, true)));
            Assert.That(await rig.H.Store.GetAllAsync(), Is.Empty, "neither the queue nor «Загрузки» has them");
            Assert.That(rig.Library.Read(c => c.Scalar<long>("SELECT count(*) FROM album_replacement WHERE release_id = @r AND grant_epoch IS NOT NULL",
                ("@r", release))), Is.EqualTo(1));
            Assert.That(rig.Library.Read(c => c.Query("SELECT source, quality, previous_quality FROM quality_replacement",
                r => (r.GetString(0), r.GetString(1), r.GetString(2)))), Is.EqualTo(new[] { ("Soulseek", "MP3 320", "MP3 128") }));
            Assert.That((await replacements.TodayAsync()).Items, Is.EqualTo(3), "each track of the album counts, as the limits of a day do");
            Assert.That(await rig.Offers.ListAllAsync(), Is.Empty, "the offer waits while the copy comes");
            Assert.That(changed, Is.GreaterThanOrEqualTo(1));
        });

        // The next run goes on with the same downloads and starts nothing new.
        Assert.That(await replacements.RunAsync(default), Is.EqualTo(QualityReplacementOutcome.Done));
        Assert.That(rig.Library.Read(c => (c.Scalar<long>("SELECT count(*) FROM album_replacement"), c.Scalar<long>("SELECT count(*) FROM quality_replacement"))),
            Is.EqualTo((1L, 1L)));
        Assert.That(ran, Has.Count.EqualTo(6));
    }

    [Test]
    public async Task ASureCopyOfASingleTrackIsQueuedTheSameWay()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var track = await rig.LooseTrackAsync("Сингл");
        rig.TrackAnswer = (facts, _) => Task.FromResult(AlbumQualityRig.ForTrack(facts, copies: [("YouTubeMusic", "opus", 160)]));
        await rig.RunAsync();
        await rig.HashAsync();
        await rig.Services.QualityReplacement.SetAsync(true);
        var ran = new List<long>();

        Assert.That(await Replacements(rig, ran).RunAsync(default), Is.EqualTo(QualityReplacementOutcome.Done));

        var job = (await rig.H.Store.GetAsync(ran.Single()))!;
        Assert.Multiple(() =>
        {
            Assert.That((job.AutoReplace, job.RunsAtNight, job.Replacement!.TrackId), Is.EqualTo((true, true, track)));
            Assert.That(rig.Library.Read(c => c.Query("SELECT track_id, job_id, quality FROM quality_replacement",
                r => (r.GetInt64(0), r.GetInt64(1), r.GetString(2)))), Is.EqualTo(new[] { (track, job.Id, "Opus 160") }));
        });
    }

    [Test]
    public async Task TheCopyTheOwnerChoseComesBeforeTheAutomaticOne()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var track = await rig.LooseTrackAsync("Сингл");
        rig.TrackAnswer = (facts, _) => Task.FromResult(AlbumQualityRig.ForTrack(facts, copies: [("YouTubeMusic", "opus", 160)]));
        await rig.RunAsync();
        await rig.HashAsync();
        await rig.Services.QualityReplacement.SetAsync(true);
        var ran = new List<long>();
        await Replacements(rig, ran).RunAsync(default);
        var automatic = ran.Single();

        var chosen = await rig.H.Coordinator.EnqueueReplacementAsync(track, await ReplacementTargetTests.Version(rig.H, track), FileSwapKind.Manual,
            ReplacementTargetTests.Candidate("chosen"));

        var job = await rig.H.JobAsync(chosen!.Value);
        Assert.Multiple(async () =>
        {
            Assert.That((await rig.H.JobAsync(automatic)).State, Is.EqualTo(DownloadState.Cancelled));
            Assert.That((job.SourceId, job.AutoReplace, job.RunsAtNight), Is.EqualTo(("chosen", false, false)), "it downloads now");
        });
    }

    [Test]
    public async Task TheCopyTheOwnerChoseComesBeforeAFindOfTheNight()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var track = await rig.LooseTrackAsync("Сингл");
        await rig.HashAsync();
        var version = await ReplacementTargetTests.Version(rig.H, track);
        var find = (await rig.H.Coordinator.EnqueueReplacementAsync(track, version, FileSwapKind.Manual, ReplacementTargetTests.Candidate("night")))!.Value;
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE download_job SET origin='recheck', grant_epoch=1 WHERE id=@id", ("@id", find)));
        var remembered = 0L;

        var chosen = await rig.H.Coordinator.EnqueueReplacementAsync(track, version, FileSwapKind.Manual, ReplacementTargetTests.Candidate("chosen"),
            created: (_, job) => remembered = job);

        Assert.Multiple(async () =>
        {
            Assert.That((await rig.H.JobAsync(find)).State, Is.EqualTo(DownloadState.Cancelled));
            Assert.That((chosen, (await rig.H.JobAsync(chosen!.Value)).SourceId), Is.EqualTo((remembered, "chosen")));
        });
    }

    [Test]
    public async Task AFindOfTheNightThatWaitsForTheReviewStays()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var track = await rig.LooseTrackAsync("Сингл");
        await rig.HashAsync();
        var version = await ReplacementTargetTests.Version(rig.H, track);
        var find = (await rig.H.Coordinator.EnqueueReplacementAsync(track, version, FileSwapKind.Manual, ReplacementTargetTests.Candidate("night")))!.Value;
        await rig.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE download_job SET origin='recheck', grant_epoch=1, state='publishing' WHERE id=@id", ("@id", find));
            c.Execute("""
                INSERT INTO file_swap (track_id, kind, state, created_at, expected_file_id, expected_sha256, download_job_id)
                VALUES (@track, 'manual', 'review', 1, @file, @sha, @job)
                """, ("@track", track), ("@file", version.FileId), ("@sha", version.Sha256), ("@job", find));
        });

        Assert.That(await rig.H.Coordinator.EnqueueReplacementAsync(track, version, FileSwapKind.Manual, ReplacementTargetTests.Candidate("chosen")),
            Is.EqualTo(find), "the owner decides about it first");
        Assert.That((await rig.H.JobAsync(find)).State, Is.EqualTo(DownloadState.Publishing));
    }

    [TestCase("guard")]
    [TestCase("version")]
    [TestCase("cancelled")]
    public async Task ARefusedChoiceOfTheOwnerLeavesTheAutomaticCopy(string refusal)
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var track = await rig.LooseTrackAsync("Сингл");
        rig.TrackAnswer = (facts, _) => Task.FromResult(AlbumQualityRig.ForTrack(facts, copies: [("YouTubeMusic", "opus", 160)]));
        await rig.RunAsync();
        await rig.HashAsync();
        await rig.Services.QualityReplacement.SetAsync(true);
        var ran = new List<long>();
        await Replacements(rig, ran).RunAsync(default);
        var automatic = ran.Single();
        Directory.CreateDirectory(rig.H.StagingOf(automatic));
        var version = await ReplacementTargetTests.Version(rig.H, track);
        if (refusal == "version")
            version = version with { Sha256 = new string('0', 64) };

        try
        {
            Assert.That(await rig.H.Coordinator.EnqueueReplacementAsync(track, version, FileSwapKind.Manual, ReplacementTargetTests.Candidate("chosen"),
                new CancellationToken(refusal == "cancelled"), guard: _ => refusal != "guard"), Is.Null);
        }
        catch (OperationCanceledException) when (refusal == "cancelled")
        {
        }

        Assert.Multiple(async () =>
        {
            Assert.That((await rig.H.JobAsync(automatic)).RunsAtNight, Is.True);
            Assert.That((await rig.H.JobAsync(automatic)).IsFinished, Is.False);
            Assert.That(Directory.Exists(rig.H.StagingOf(automatic)), Is.True, "its bytes stay too");
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AnotherCopyOfAnAlbumTakesThePlaceOfTheFirstOnlyWhenItIsQueued(bool holds)
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var release = await rig.AlbumAsync("Группа крови");
        await rig.HashAsync();
        var album = (await rig.Copies.ReadAlbumAsync(release))!;
        var first = AlbumQualityRig.FoundCopy(album, "mp3", 320);
        Assert.That(await rig.Copies.ReplaceAsync(album, first, first.Choices.Offered.Concat(first.Choices.Others).First()), Is.EqualTo(BetterCopyStart.Queued));
        var waiting = (await rig.H.Store.GetAllAsync()).Select(job => job.Id).ToList();
        var second = AlbumQualityRig.FoundCopy(album, "opus", 160, "YouTubeMusic");

        var start = await rig.Copies.ReplaceAsync(album, second, second.Choices.Offered.Concat(second.Choices.Others).First(), holds: _ => holds);

        var states = (await Task.WhenAll(waiting.Select(rig.H.JobAsync))).Select(job => job.State);
        Assert.That(waiting, Has.Count.EqualTo(3));
        Assert.That(start == BetterCopyStart.Queued, Is.EqualTo(holds));
        Assert.That(states, Is.All.EqualTo(holds ? DownloadState.Cancelled : DownloadState.Queued));
    }

    [Test]
    public async Task TheCopyTheOwnerChoseComesBeforeATrackOfAnAutomaticAlbumThatIsHereAlready()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var (album, folder, members) = await StagedAlbumAsync(rig);
        var track = rig.Library.Read(c => c.Scalar<long>("SELECT track_id FROM better_copy_job WHERE job_id = @j", ("@j", members[0])));

        var chosen = (await rig.H.Coordinator.EnqueueReplacementAsync(track, await ReplacementTargetTests.Version(rig.H, track), FileSwapKind.Manual,
            ReplacementTargetTests.Candidate("chosen")))!.Value;
        await rig.H.Coordinator.PauseAsync(chosen);
        await rig.Albums.SubmitAsync(album);

        Assert.Multiple(async () =>
        {
            Assert.That(rig.Library.Read(c => c.Query("SELECT state, reason FROM album_replacement", r => (r.GetString(0), r.GetStringOrNull(1)))),
                Is.EqualTo(new[] { ("cancelled", (string?)FileSwapService.Revoked) }), "whole or not at all");
            Assert.That((await Task.WhenAll(members.Select(rig.H.JobAsync))).Select(job => (job.IsFinished, job.Reason)),
                Is.All.EqualTo((true, DownloadReason.TargetRevoked)));
            Assert.That(Directory.Exists(folder), Is.False);
            Assert.That((await rig.H.JobAsync(chosen)).State, Is.EqualTo(DownloadState.Paused), "the copy of the owner waits for them");
            Assert.That((await rig.Offers.ListAsync()).Select(offer => offer.Unavailable), Is.EqualTo(new[] { false }), "the offer stays");
        });
    }

    // An album «Заменять автоматически» queued, with the file of its first track in its folder already.
    private static async Task<(long Album, string Folder, IReadOnlyList<long> Members)> StagedAlbumAsync(AlbumQualityRig rig)
    {
        await rig.AlbumAsync("Группа крови");
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.FoundCopy(album, "mp3", 320));
        await rig.RunAsync();
        await rig.HashAsync();
        await rig.Services.QualityReplacement.SetAsync(true);
        await rig.Automatic().RunAsync(default);
        var id = rig.Library.Read(c => c.Scalar<long>("SELECT id FROM album_replacement"));
        var members = rig.Library.Read(c => c.Query("SELECT job_id FROM better_copy_job WHERE album_id = @a ORDER BY job_id", r => r.GetInt64(0), ("@a", id)));
        var folder = Path.Combine(rig.H.Safety.Directories.StagingDirectory, "better-copy", "album-" + id);
        Directory.CreateDirectory(folder);
        await rig.Library.Writer.ExecuteAsync(c =>
        {
            var path = Path.Combine(folder, members[0] + ".mp3");
            File.WriteAllBytes(path, [1, 2, 3]);
            c.Execute("UPDATE better_copy_job SET staged_path = @p WHERE job_id = @j", ("@p", path), ("@j", members[0]));
            c.Execute("UPDATE download_job SET state = 'imported', reason = 'album_waiting' WHERE id = @j", ("@j", members[0]));
        });
        return (id, folder, members);
    }

    [Test]
    public async Task OnlyASureCopyIsReplacedByItself()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var release = await rig.AlbumAsync("Группа крови");
        var album = (await rig.Copies.ReadAlbumAsync(release))!;
        var found = AlbumQualityRig.FoundCopy(album, "mp3", 320);
        var stored = AlbumBetterCopy.Keep(found, found.Choices.Offered.Single().Candidate)!;
        var candidate = stored.Candidate;
        AlbumCopyTrack Longer(AlbumCopyTrack track) => track with { DurationMs = track.DurationMs + 5000 };

        Assert.Multiple(() =>
        {
            Assert.That(QualityReplacements.IsSure(album, stored, QualityGoal.Standard), Is.True);
            Assert.That(QualityReplacements.IsSure(album, stored with { Candidate = candidate with
                { Matches = candidate.Matches.Where(match => match.Key != 2).ToDictionary() } }, QualityGoal.Standard), Is.False, "a track missing");
            Assert.That(QualityReplacements.IsSure(album, stored with { Candidate = candidate with
                { Matches = candidate.Matches.ToDictionary(match => match.Key, match => match.Key == 3 ? Longer(match.Value) : match.Value) } },
                QualityGoal.Standard), Is.False, "a track five seconds longer");
            Assert.That(QualityReplacements.IsSure(album, stored, QualityGoal.Lossless), Is.False, "below «Без потерь» a lossy copy gains nothing");
        });

        var single = (await rig.Copies.Tracks.ReadTrackAsync(await rig.LooseTrackAsync("Сингл")))!;
        RawResult Raw(long? duration, string title = "Сингл 1") =>
            new(RawKind.Track, "YouTubeMusic", "id", title, single.Artists, single.Album, duration, 1) { Format = new AudioFormat("opus", 160) };
        bool Sure(RawResult raw)
        {
            var copy = ResultNormalizer.Normalize(raw);
            return QualityReplacements.IsSure(single, BetterCopySearch.Candidate(copy, single, raw.Source), copy, QualityGoal.Standard);
        }

        Assert.Multiple(() =>
        {
            Assert.That(Sure(Raw(single.DurationMs)), Is.True);
            Assert.That(Sure(Raw(null)), Is.False, "a length nobody knows");
            Assert.That(Sure(Raw(single.DurationMs + 5000)), Is.False);
            Assert.That(Sure(Raw(single.DurationMs, "Сингл 1 (Live)")), Is.False, "another version");
        });
    }

    [Test]
    public async Task TheDayThePreviousCopiesAndThePhoneLimitIt_TheOfferStays()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var release = await rig.AlbumAsync("Группа крови");
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.FoundCopy(album, "mp3", 320));
        await rig.RunAsync();
        await rig.HashAsync();
        await rig.Services.QualityReplacement.SetAsync(true);
        long Started() => rig.Library.Read(c => c.Scalar<long>("SELECT count(*) FROM album_replacement"));

        // The phone is not charging: no step starts.
        Assert.That(await Replacements(rig, stepped: false).RunAsync(default), Is.EqualTo(QualityReplacementOutcome.Deferred));
        rig.Presence.IsVisible = true;
        Assert.That(await Replacements(rig).RunAsync(default), Is.EqualTo(QualityReplacementOutcome.Deferred), "the app is on the screen");
        rig.Presence.IsVisible = false;
        Assert.That(Started(), Is.Zero);

        // The previous copies cannot take the files of the album.
        await rig.Library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE file SET size = @size WHERE id IN (SELECT tf.file_id FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE t.release_id = @r)",
            ("@size", QualityReplacements.PreviousCopiesLimit / 2), ("@r", release)));
        Assert.That(await Replacements(rig).RunAsync(default), Is.EqualTo(QualityReplacementOutcome.Done));
        Assert.That(Started(), Is.Zero);
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET size = 5000000"));

        // The day has no copy left.
        var today = rig.Time.GetLocalNow().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO quality_replacement_budget (day_local, items) VALUES (@day, @items)",
            ("@day", today), ("@items", QualityReplacements.Limit.Items)));
        Assert.That(await Replacements(rig).RunAsync(default), Is.EqualTo(QualityReplacementOutcome.Deferred));

        Assert.Multiple(async () =>
        {
            Assert.That(Started(), Is.Zero);
            Assert.That((await rig.Offers.ListAsync()).Single().ReleaseId, Is.EqualTo(release), "the offer stays an offer");
        });
    }

    [Test]
    public async Task OfferStopsWhatIsOnItsWay()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        await rig.AlbumAsync("Группа крови");
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.FoundCopy(album, "mp3", 320));
        await rig.RunAsync();
        await rig.HashAsync();
        await rig.Services.QualityReplacement.SetAsync(true);
        var ran = new List<long>();
        var replacements = Replacements(rig, ran);
        await replacements.RunAsync(default);

        await rig.Services.QualityReplacement.SetAsync(false);

        Assert.That(await replacements.RunAsync(default), Is.EqualTo(QualityReplacementOutcome.Disabled));
        Assert.That((await Task.WhenAll(ran.Distinct().Select(rig.H.Store.GetAsync))).Select(job => job!.State), Is.All.EqualTo(DownloadState.Cancelled));
    }

    [Test]
    public async Task AnAlbumIsReplacedWholeOrNotAtAll_Quietly_AndItsOfferStays()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var release = await rig.AlbumAsync("Группа крови");
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.FoundCopy(album, "mp3", 320));
        await rig.RunAsync();
        await rig.HashAsync();
        await rig.Services.QualityReplacement.SetAsync(true);
        var ran = new List<long>();
        var replacements = Replacements(rig, ran);
        await replacements.RunAsync(default);
        var lost = 0;
        rig.Albums.Lost += () => lost++;
        var albumId = rig.Library.Read(c => c.Scalar<long>("SELECT id FROM album_replacement"));

        // One track of the copy did not come.
        await rig.H.Store.CancelReplacementAsync(ran[0], DownloadReason.PeerUnavailable, check: false);
        await rig.Albums.SubmitAsync(albumId);

        Assert.Multiple(async () =>
        {
            Assert.That(rig.Library.Read(c => c.Query("SELECT state, reason FROM album_replacement", r => (r.GetString(0), r.GetStringOrNull(1)))),
                Is.EqualTo(new[] { ("rejected", (string?)"lost") }));
            Assert.That((await Task.WhenAll(ran.Distinct().Select(rig.H.Store.GetAsync))).Select(job => job!.IsFinished), Is.All.True, "the others stop too");
            Assert.That(lost, Is.Zero, "no message");
            Assert.That((await rig.Offers.ListAsync()).Select(offer => (offer.ReleaseId, offer.Unavailable)), Is.EqualTo(new[] { (release, true) }));
        });

        // It is not tried again by itself.
        await replacements.RunAsync(default);
        Assert.That(rig.Library.Read(c => c.Scalar<long>("SELECT count(*) FROM album_replacement")), Is.EqualTo(1));
    }

    [Test]
    public async Task ReplacedAutomaticallyIsListed_AndRestorePreviousRefusesTheCopy()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var release = await rig.AlbumAsync("Группа крови");
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.FoundCopy(album, "mp3", 320));
        await rig.RunAsync();
        await rig.HashAsync();
        await rig.Services.QualityReplacement.SetAsync(true);
        var undone = new List<long>();
        var replacements = rig.Automatic(undone: undone);
        await replacements.RunAsync(default);
        Assert.That(await replacements.ListAsync(), Is.Empty, "not before the files are replaced");

        // The journal replaced the files: the previous ones are kept.
        var swap = await rig.SwappedAsync(release);

        var replaced = (await replacements.ListAsync()).Single();
        Assert.That((replaced.ReleaseId, replaced.Title, replaced.Artist, replaced.Quality, replaced.PreviousQuality, replaced.Source, replaced.SwapId),
            Is.EqualTo(((long?)release, "Группа крови", "Кино", "MP3 320", "MP3 128", "Soulseek", swap)));

        var result = await replacements.RestoreAsync(replaced);

        Assert.Multiple(async () =>
        {
            Assert.That((result.Switched, undone), Is.EqualTo((true, new List<long> { swap })));
            Assert.That(await replacements.ListAsync(), Is.Empty);
            Assert.That(rig.Library.Read(c => c.Query("SELECT refused_codec, refused_kbps FROM album_quality_check WHERE release_id = @r",
                r => (r.GetString(0), r.GetDouble(1)), ("@r", release))), Is.EqualTo(new[] { ("mp3", 320.0) }), "this copy is not offered again");
            Assert.That(rig.Library.Read(c => c.Scalar<long>("SELECT count(*) FROM album_quality_offer")), Is.Zero);
        });

        // Thirty days later the previous files are gone, and so is the row.
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE quality_replacement SET restored_at = NULL"));
        rig.Time.Advance(TimeSpan.FromDays(31));
        Assert.That(await replacements.ListAsync(), Is.Empty);
    }

    [Test]
    public async Task AnAlbumOfMixedQualityIsNoSureCopy_OnlyAWholeGainIs()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var release = await rig.AlbumAsync("Смесь");
        // The first track already reaches «Обычное»: the copy would replace the album only in part.
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE file_analysis SET effective_bitrate_kbps = 256 WHERE file_id = (SELECT tf.file_id FROM track_file tf
                WHERE tf.track_id = (SELECT min(id) FROM track WHERE release_id = @r))
            """, ("@r", release)));
        var album = (await rig.Copies.ReadAlbumAsync(release))!;
        var found = AlbumQualityRig.FoundCopy(album, "mp3", 320);
        var stored = AlbumBetterCopy.Keep(found, found.Choices.Offered.Single().Candidate)!;

        Assert.That(QualityReplacements.IsSure(album, stored, QualityGoal.Standard), Is.False);

        rig.Answer = (facts, _) => Task.FromResult(AlbumQualityRig.FoundCopy(facts, "mp3", 320));
        await rig.RunAsync();
        await rig.HashAsync();
        await rig.Services.QualityReplacement.SetAsync(true);
        Assert.That(await rig.Automatic().RunAsync(default), Is.EqualTo(QualityReplacementOutcome.Done));
        Assert.That((rig.Library.Read(c => c.Scalar<long>("SELECT count(*) FROM album_replacement")), (await rig.Offers.ListAsync()).Count),
            Is.EqualTo((0L, 1)), "it stays an offer");
    }

    [Test]
    public async Task ATrackWhoseMeasureFallsShortRefusesTheWholeAutomaticAlbum()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var release = await rig.AlbumAsync("Группа крови");
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.FoundCopy(album, "mp3", 320));
        await rig.RunAsync();
        await rig.HashAsync();
        await rig.Services.QualityReplacement.SetAsync(true);
        var ran = new List<long>();
        await rig.Automatic(ran).RunAsync(default);
        var albumId = rig.Library.Read(c => c.Scalar<long>("SELECT id FROM album_replacement"));

        await rig.Albums.RefuseAsync(albumId, ran[0]);

        Assert.Multiple(async () =>
        {
            Assert.That(rig.Library.Read(c => c.Query("SELECT state, reason FROM album_replacement", r => (r.GetString(0), r.GetStringOrNull(1)))),
                Is.EqualTo(new[] { ("rejected", (string?)DownloadFileReplacement.QualityNotConfirmed) }));
            Assert.That((await Task.WhenAll(ran.Skip(1).Distinct().Select(rig.H.Store.GetAsync))).Select(job => job!.IsFinished), Is.All.True,
                "the other tracks stop: the album keeps every file");
            Assert.That(await rig.Offers.FindAsync(release), Is.Null, "the copy is not what it declared");
        });
    }

    [Test]
    public async Task AStagedAutomaticAlbumIsTakenOnlyByItsWork_NotByAReconciliation()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        await rig.AlbumAsync("Группа крови");
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.FoundCopy(album, "mp3", 320));
        await rig.RunAsync();
        await rig.HashAsync();
        await rig.Services.QualityReplacement.SetAsync(true);
        await rig.Automatic().RunAsync(default);
        var albumId = rig.Library.Read(c => c.Scalar<long>("SELECT id FROM album_replacement"));
        // Every track came: its file waits in staging.
        var folder = Path.Combine(rig.H.Safety.Directories.StagingDirectory, "auto-" + albumId);
        Directory.CreateDirectory(folder);
        await rig.Library.Writer.ExecuteAsync(c =>
        {
            foreach (var job in c.Query("SELECT job_id FROM better_copy_job WHERE album_id = @a", r => r.GetInt64(0), ("@a", albumId)))
            {
                var path = Path.Combine(folder, job + ".mp3");
                File.WriteAllBytes(path, [1, 2, 3]);
                c.Execute("UPDATE better_copy_job SET staged_path = @p WHERE job_id = @j", ("@p", path), ("@j", job));
            }
        });

        await rig.Albums.ReconcileAsync();
        await rig.Albums.SubmitAsync(albumId);

        Assert.Multiple(() =>
        {
            Assert.That(rig.Library.Read(c => c.Scalar<string>("SELECT state FROM album_replacement")), Is.EqualTo("downloading"));
            Assert.That(rig.Library.Read(c => c.Scalar<long>("SELECT count(*) FROM file_swap")), Is.Zero, "nothing is taken outside the work");
        });
    }

    [Test]
    public async Task TheStartIsRecordedAndPaidWithItsDownloads_EvenWhenTheRunStopsRightAfter()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        await rig.AlbumAsync("Группа крови");
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.FoundCopy(album, "mp3", 320));
        await rig.RunAsync();
        await rig.HashAsync();
        await rig.Services.QualityReplacement.SetAsync(true);
        var stopped = new QualityReplacements(rig.Offers, rig.Copies, rig.Replacement(), rig.Services, rig.Calm, rig.H.Coordinator, rig.H.Store, rig.Swaps,
            rig.Library.Writer, rig.Time, rig.Library.Log.For<QualityReplacements>())
        {
            Step = _ => Task.FromResult<ITransferStep?>(new FreeStep()),
            Run = (_, _, _) => throw new OperationCanceledException(),
        };

        Assert.That(await stopped.RunAsync(default), Is.EqualTo(QualityReplacementOutcome.Deferred));
        Assert.Multiple(async () =>
        {
            Assert.That(rig.Library.Read(c => c.Scalar<long>("SELECT album_replacement_id FROM quality_replacement")),
                Is.EqualTo(rig.Library.Read(c => c.Scalar<long>("SELECT id FROM album_replacement WHERE grant_epoch IS NOT NULL"))));
            Assert.That((await stopped.TodayAsync()).Items,
                Is.EqualTo(rig.Library.Read(c => c.Scalar<long>("SELECT count(*) FROM download_job WHERE auto_replace = 1"))), "each queued track is paid");
        });
    }

    [Test]
    public async Task ACopyTooLargeForWhatTheDayHasLeftStaysAnOffer_ASmallerOneGoes()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var large = await rig.AlbumAsync("Двойной", tracks: QualityReplacements.Limit.Items + 1);
        var small = await rig.AlbumAsync("Группа крови");
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.FoundCopy(album, "mp3", 320));
        await rig.RunAsync();
        await rig.HashAsync();
        await rig.Services.QualityReplacement.SetAsync(true);

        Assert.That(await rig.Automatic().RunAsync(default), Is.EqualTo(QualityReplacementOutcome.Done));
        Assert.That(rig.Library.Read(c => c.Query("SELECT release_id FROM album_replacement", r => r.GetInt64(0))), Is.EqualTo(new[] { small }));
        Assert.That((await rig.Offers.ListAsync()).Select(offer => offer.ReleaseId), Is.EqualTo(new[] { large }));
    }

    [Test]
    public async Task TheJournalAsksTheWorkOnceMore_ItsConsentItsCalmAndThePreviousCopies()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var release = await rig.AlbumAsync("Группа крови");
        await rig.Services.QualityReplacement.SetAsync(true);
        var replacements = rig.Automatic();
        var epoch = rig.Library.Read(c => c.Scalar<long>("SELECT grant_epoch FROM operation_grant WHERE operation = 'QualityReplacement'"));
        var tracks = rig.Library.Read(c => c.Query("SELECT id FROM track WHERE release_id = @r", r => r.GetInt64(0), ("@r", release)));
        string? Ask(long grant) => rig.Library.Read(c => replacements.Guard(c, tracks, grant, CancellationToken.None));

        Assert.Multiple(() =>
        {
            Assert.That(Ask(epoch), Is.Null);
            Assert.That(Ask(epoch - 1), Is.EqualTo(FileSwapService.Deferred), "another permission");
        });
        rig.Presence.IsVisible = true;
        Assert.That(Ask(epoch), Is.EqualTo(FileSwapService.Deferred), "the app came to the screen");
        rig.Presence.IsVisible = false;

        // A replacement that switched keeps its previous file in place until it is retired: it counts already.
        var waiting = await rig.Library.Writer.ExecuteAsync(c =>
        {
            var file = c.Insert("""
                INSERT INTO file (path, size, mtime, container, codec, bitrate, duration_ms, tags_read_at)
                VALUES ('music/old.mp3', @size, 0, 'mp3', 'mp3', 128, 200000, 0)
                """, ("@size", QualityReplacements.PreviousCopiesLimit - 1000));
            return c.Insert("""
                INSERT INTO file_swap (kind, state, created_at, track_id, expected_file_id, expected_sha256, previous_path, trash_path)
                VALUES ('manual', 'switched', 0, @t, @f, 'x', 'music/old.mp3', 'trash/old-1.mp3')
                """, ("@t", tracks[0]), ("@f", file));
        });
        Assert.That(Ask(epoch), Is.EqualTo(FileSwapService.PreviousFull), "a previous file on its way to the previous copies");
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file_swap SET previous_removed = 1 WHERE id = @w", ("@w", waiting)));
        Assert.That(Ask(epoch), Is.Null);

        // The previous copies hold almost all they may.
        await rig.Library.Writer.ExecuteAsync(c =>
        {
            var file = c.Insert("""
                INSERT INTO file (path, size, mtime, container, codec, bitrate, duration_ms, tags_read_at)
                VALUES ('trash/old.mp3', @size, 0, 'mp3', 'mp3', 128, 200000, 0)
                """, ("@size", QualityReplacements.PreviousCopiesLimit - 1000));
            c.Execute("INSERT INTO file_swap (kind, state, created_at, expected_file_id, trash_path) VALUES ('manual', 'done', 0, @f, 'trash/old.mp3')",
                ("@f", file));
        });
        Assert.That(Ask(epoch), Is.EqualTo(FileSwapService.PreviousFull), "the files of the album do not fit any more");
    }

    [Test]
    public async Task ADatabaseOfTheVersionBeforeGetsTheTables()
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        connection.Open();
        await new MigrationRunner(MigrationRunner.LoadEmbedded().Where(m => m.Version <= 58)).ApplyAsync(connection, CancellationToken.None);
        connection.Execute("INSERT INTO download_job (kind, target_ref, source, url, title, state, created_at, updated_at) VALUES ('track', 'x', 'YouTubeMusic', 'u', 't', 'queued', 0, 0)");

        await new MigrationRunner().ApplyAsync(connection, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(connection.Scalar<long>("SELECT auto_replace FROM download_job"), Is.Zero, "a download of the owner stays one");
            Assert.That(connection.Scalar<long>("SELECT (SELECT count(*) FROM quality_replacement) + (SELECT count(*) FROM quality_replacement_budget)"), Is.Zero);
            Assert.That(new[] { "quality_replacement", "quality_replacement_budget" }.Select(Core.DataSafety.TableClasses.Classify),
                Is.All.EqualTo(Core.DataSafety.TableClass.Excluded));
            Assert.That(Core.DataSafety.TableClasses.FindUnclassified(connection), Is.Empty);
        });
    }

    [Test]
    public async Task RestorePreviousStaysWhileTheJournalKeepsThePreviousFiles()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var release = await rig.AlbumAsync("Группа крови");
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.FoundCopy(album, "mp3", 320));
        await rig.RunAsync();
        await rig.HashAsync();
        await rig.Services.QualityReplacement.SetAsync(true);
        var replacements = rig.Automatic();
        await replacements.RunAsync(default);
        rig.Time.Advance(TimeSpan.FromDays(20));
        // The files were replaced days after the download started.
        var swap = await rig.SwappedAsync(release);
        rig.Time.Advance(TimeSpan.FromDays(15));
        Assert.That(await replacements.ListAsync(), Has.Count.EqualTo(1), "a month counts from the replacement, not from the download");

        // An album comes back whole or not at all: a track whose previous file is gone, or that has another file now, takes it off the list.
        var member = rig.Library.Read(c => c.Scalar<long>(
            "SELECT id FROM file_swap WHERE parent_id = @g AND track_id = (SELECT min(id) FROM track WHERE release_id = @r)", ("@g", swap), ("@r", release)));
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file_swap SET previous_removed = 1 WHERE id = @m", ("@m", member)));
        Assert.That(await replacements.ListAsync(), Is.Empty, "one previous file is gone");
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file_swap SET previous_removed = 0 WHERE id = @m", ("@m", member)));
        await rig.ReplaceFileAsync(release);
        Assert.That(await replacements.ListAsync(), Is.Empty, "a track has another file since");
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE track_file SET is_primary = 0 WHERE track_id = (SELECT track_id FROM file_swap WHERE id = @m);
            UPDATE track_file SET is_primary = 1 WHERE track_id = (SELECT track_id FROM file_swap WHERE id = @m)
                AND file_id = (SELECT new_file_id FROM file_swap WHERE id = @m);
            """, ("@m", member)));
        Assert.That(await replacements.ListAsync(), Has.Count.EqualTo(1));

        var undo = await rig.Library.Writer.ExecuteAsync(c => c.Insert(
            "INSERT INTO file_swap (kind, state, created_at, undo_of) VALUES ('manual', 'pending', 0, @s)", ("@s", swap)));
        Assert.That(await replacements.ListAsync(), Has.Count.EqualTo(1), "a return that waits can be tried again");
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file_swap SET state = 'done' WHERE id = @u", ("@u", undo)));
        Assert.That(await replacements.ListAsync(), Is.Empty, "the files are back");
    }

    [Test]
    public async Task AnAlbumWhoseQueueDidNotComeWholeIsNotTried_TheNextRunTriesItAgain()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var release = await rig.AlbumAsync("Группа крови");
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.FoundCopy(album, "mp3", 320));
        await rig.RunAsync();
        await rig.HashAsync();
        await rig.Services.QualityReplacement.SetAsync(true);
        // The owner queued a copy of the second track by itself: the album cannot be queued whole.
        var second = rig.Library.Read(c => c.Scalar<long>("SELECT id FROM track WHERE release_id = @r ORDER BY id LIMIT 1 OFFSET 1", ("@r", release)));
        var own = (await rig.H.Coordinator.EnqueueReplacementAsync(second, (await rig.Swaps.GetVersionAsync(second))!, FileSwapKind.Manual,
            Acquisition.ReplacementTargetTests.Candidate("own")))!.Value;
        var replacements = rig.Automatic();

        Assert.That(await replacements.RunAsync(default), Is.EqualTo(QualityReplacementOutcome.Done));
        Assert.Multiple(async () =>
        {
            Assert.That(rig.Library.Read(c => c.Query("SELECT state, reason FROM album_replacement", r => (r.GetString(0), r.GetStringOrNull(1)))),
                Is.EqualTo(new[] { ("cancelled", (string?)AlbumReplacement.AlreadyQueued) }));
            Assert.That(rig.Library.Read(c => c.Scalar<long>("SELECT count(*) FROM quality_replacement")), Is.Zero, "a start without its whole queue is no try");
            Assert.That((await rig.Offers.ListAsync()).Select(offer => (offer.ReleaseId, offer.Unavailable)), Is.EqualTo(new[] { (release, false) }));
        });

        // The copy of the owner went its way: the next run queues the album whole, and that is its try.
        await rig.H.Store.CancelReplacementAsync(own, DownloadReason.TargetRevoked, check: false);
        Assert.That(await replacements.RunAsync(default), Is.EqualTo(QualityReplacementOutcome.Done));
        Assert.That(rig.Library.Read(c => (c.Scalar<long>("SELECT count(*) FROM album_replacement WHERE state = 'downloading'"),
            c.Scalar<long>("SELECT count(*) FROM quality_replacement q JOIN album_replacement a ON a.id = q.album_replacement_id AND a.state = 'downloading'"))),
            Is.EqualTo((1L, 1L)));
    }

    [Test]
    public async Task OfferTakesBackTheWholeAlbum_ItsStagedTracksToo_AndTheOfferStays()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var release = await rig.AlbumAsync("Группа крови");
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.FoundCopy(album, "mp3", 320));
        await rig.RunAsync();
        await rig.HashAsync();
        await rig.Services.QualityReplacement.SetAsync(true);
        var replacements = rig.Automatic();
        await replacements.RunAsync(default);
        var albumId = rig.Library.Read(c => c.Scalar<long>("SELECT id FROM album_replacement"));
        var members = rig.Library.Read(c => c.Query("SELECT job_id FROM better_copy_job WHERE album_id = @a ORDER BY job_id", r => r.GetInt64(0),
            ("@a", albumId)));
        // Two tracks came: their files wait in the folder of the album, and their downloads are done.
        var folder = Path.Combine(rig.H.Safety.Directories.StagingDirectory, "better-copy", "album-" + albumId);
        Directory.CreateDirectory(folder);
        await rig.Library.Writer.ExecuteAsync(c =>
        {
            foreach (var job in members.Take(2))
            {
                var path = Path.Combine(folder, job + ".mp3");
                File.WriteAllBytes(path, [1, 2, 3]);
                c.Execute("UPDATE better_copy_job SET staged_path = @p WHERE job_id = @j", ("@p", path), ("@j", job));
                c.Execute("UPDATE download_job SET state = 'imported', reason = 'album_waiting' WHERE id = @j", ("@j", job));
            }
        });

        // «Предлагать».
        await rig.Services.QualityReplacement.SetAsync(false);
        Assert.That(await replacements.RunAsync(default), Is.EqualTo(QualityReplacementOutcome.Disabled));
        // The choice itself withdraws in the background too: the state of the album is written before its folder goes.
        await DownloadHarness.WaitUntilAsync(() => !Directory.Exists(folder), "the staged tracks go with the album");

        Assert.Multiple(async () =>
        {
            Assert.That(rig.Library.Read(c => c.Query("SELECT state, reason FROM album_replacement", r => (r.GetString(0), r.GetStringOrNull(1)))),
                Is.EqualTo(new[] { ("cancelled", (string?)FileSwapService.Revoked) }), "the album goes as a whole");
            Assert.That(Directory.Exists(folder), Is.False, "the staged tracks go with it");
            Assert.That((await Task.WhenAll(members.Select(rig.H.Store.GetAsync))).Select(job => (job!.IsFinished, job.Reason)),
                Is.All.EqualTo((true, DownloadReason.TargetRevoked)));
            Assert.That((await rig.Offers.ListAsync()).Select(offer => (offer.ReleaseId, offer.Unavailable)), Is.EqualTo(new[] { (release, false) }),
                "the offer stays an offer");
        });
    }

    [TestCase(false, TestName = "ACopyThePreviousCopiesCannotTakeEndsQuietly_TheOfferStaysForTheOwner")]
    [TestCase(true, TestName = "ACopyOfASourceSwitchedOffIsWithdrawn_TheOfferStaysForTheOwner")]
    public async Task ACopyThatEndsThroughNoFaultOfItsOwnLeavesTheOfferAsItWas(bool sourceOff)
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var track = await rig.LooseTrackAsync("Сингл");
        rig.TrackAnswer = (facts, _) => Task.FromResult(AlbumQualityRig.ForTrack(facts, copies: [("YouTubeMusic", "opus", 160)]));
        await rig.RunAsync();
        await rig.HashAsync();
        await rig.Services.QualityReplacement.SetAsync(true);
        var replacements = new QualityReplacements(rig.Offers, rig.Copies, rig.Replacement(), rig.Services, rig.Calm, rig.H.Coordinator, rig.H.Store, rig.Swaps,
            rig.Library.Writer, rig.Time, rig.Library.Log.For<QualityReplacements>())
        {
            Step = _ => Task.FromResult<ITransferStep?>(new FreeStep()),
            Run = async (id, _, _) =>
            {
                // The source is switched off, or the journal answered that the previous copies cannot take the file (the runner cancels it so).
                if (sourceOff)
                    await rig.H.Store.ApplyAsync(id, DownloadTrigger.WaitForUser, DownloadReason.SourceDisabled);
                else
                    await rig.H.Store.CancelReplacementAsync(id, DownloadReason.TargetRevoked, check: false);
                return UpgradeRunEnd.Finished;
            },
        };

        Assert.That(await replacements.RunAsync(default), Is.EqualTo(QualityReplacementOutcome.Done));

        var job = rig.Library.Read(c => c.Scalar<long>("SELECT job_id FROM quality_replacement"));
        Assert.Multiple(async () =>
        {
            Assert.That((await rig.H.Store.GetAsync(job))!.IsFinished, Is.True, "nothing waits hidden");
            Assert.That((await rig.Offers.ListAllAsync()).OfType<TrackQualityOffer>().Select(offer => (offer.TrackId, offer.Unavailable)),
                Is.EqualTo(new[] { (track, false) }), "the copy is not out of reach: the owner can take it");
        });
    }

    [Test]
    public async Task AnAlbumTrackWhoseSourceIsSwitchedOffStopsTheAlbum_ItsOfferStaysForTheOwner()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var release = await rig.AlbumAsync("Группа крови");
        rig.Answer = (album, _) => Task.FromResult(AlbumQualityRig.FoundCopy(album, "mp3", 320));
        await rig.RunAsync();
        await rig.HashAsync();
        await rig.Services.QualityReplacement.SetAsync(true);
        var first = true;
        var replacements = new QualityReplacements(rig.Offers, rig.Copies, rig.Replacement(), rig.Services, rig.Calm, rig.H.Coordinator, rig.H.Store, rig.Swaps,
            rig.Library.Writer, rig.Time, rig.Library.Log.For<QualityReplacements>())
        {
            Step = _ => Task.FromResult<ITransferStep?>(new FreeStep()),
            Run = async (id, _, _) =>
            {
                // The source of the first track is switched off.
                if (first)
                {
                    first = false;
                    await rig.H.Store.ApplyAsync(id, DownloadTrigger.WaitForUser, DownloadReason.SourceDisabled);
                }

                return UpgradeRunEnd.Finished;
            },
        };

        Assert.That(await replacements.RunAsync(default), Is.EqualTo(QualityReplacementOutcome.Done));

        Assert.Multiple(async () =>
        {
            Assert.That(rig.Library.Read(c => c.Query("SELECT state, reason FROM album_replacement", r => (r.GetString(0), r.GetStringOrNull(1)))),
                Is.EqualTo(new[] { ("cancelled", (string?)AlbumReplacement.SourceOff) }), "the album keeps why it stopped");
            Assert.That((await rig.Offers.ListAsync()).Select(offer => (offer.ReleaseId, offer.Unavailable)), Is.EqualTo(new[] { (release, false) }),
                "the copy is not out of reach: the owner can take it");
        });
    }

    private static QualityReplacements Replacements(AlbumQualityRig rig, List<long>? ran = null, bool stepped = true) => rig.Automatic(ran, stepped);
}
