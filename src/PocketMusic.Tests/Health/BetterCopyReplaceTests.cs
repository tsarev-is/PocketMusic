using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Sources;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Analysis;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Health;

/// <summary>
/// «Скачать и заменить» of «Найти копию лучше»: the downloaded copy is checked, its quality confirmed, and the file replaced, held for
/// «Нужна проверка» or refused; an album is replaced whole or not at all.
/// </summary>
public sealed class BetterCopyReplaceTests
{
    // The fixture the fake engine downloads is Opus at about 82 kbit/s.
    private static readonly QualityFacts Opus160 = new("opus", 160) { Evidence = QualityEvidence.Declared };
    private static readonly QualityFacts Opus80 = new("opus", 80) { Evidence = QualityEvidence.Declared };

    [Test]
    public async Task ACheckedCopyReplacesTheFile_TellsCopyReplaced_AndCanBeUndone()
    {
        await using var rig = await Rig.CreateAsync(verify: false);
        var track = await rig.PublishAsync("Кукушка");
        var version = await rig.VersionAsync(track);
        var told = new List<CopyReplaced>();
        rig.Outcomes.Replaced += told.Add;

        var job = await rig.DownloadAsync(track, version, Opus80);

        await DownloadHarness.WaitUntilAsync(() => told.Count == 1, "the snackbar «Копия заменена»");
        Assert.Multiple(() =>
        {
            Assert.That(rig.PrimaryFile(track), Is.Not.EqualTo(version.FileId), "the file is replaced, the track keeps its ID");
            Assert.That(told.Single().Album, Is.False);
            Assert.That(rig.Origin(track), Is.EqualTo(("download", "YouTubeMusic:better1", "https://music.youtube.com/watch?v=better1")),
                "«О треке» shows the source and the link of the copy");
        });
        Assert.That((await rig.H.JobAsync(job)).State, Is.EqualTo(DownloadState.Imported));

        var undo = await rig.Swaps.UndoAsync(told.Single().SwapId);
        Assert.That(undo.Switched, Is.True);
        Assert.That(rig.PrimaryFile(track), Is.EqualTo(version.FileId), "«Отменить» returns the previous file");
        Assert.That(rig.Origin(track), Is.EqualTo(("download", "YouTubeMusic:original", (string?)null)), "and its origin");
    }

    [Test]
    public async Task ACopyBelowItsDeclaredQualityIsRefusedWithoutAQuestion()
    {
        await using var rig = await Rig.CreateAsync(verify: false);
        var track = await rig.PublishAsync("Кукушка");
        rig.SetDeclared(track, "mp3", 128);
        var version = await rig.VersionAsync(track);
        var told = 0;
        rig.Outcomes.Replaced += _ => told++;

        var job = await rig.DownloadAsync(track, version, Opus160);

        var settled = await rig.H.JobAsync(job);
        Assert.Multiple(() =>
        {
            Assert.That((settled.State, settled.Reason), Is.EqualTo((DownloadState.Imported, DownloadReason.QualityNotConfirmed)));
            Assert.That(DownloadTexts.Status(settled), Is.EqualTo(Replacement.NotConfirmed));
            Assert.That(rig.PrimaryFile(track), Is.EqualTo(version.FileId), "nothing is replaced");
            Assert.That(rig.H.Library.Count("SELECT count(*) FROM file_swap WHERE state = 'review'"), Is.Zero, "not in «Нужна проверка»");
            Assert.That(Directory.Exists(rig.H.StagingOf(job)), Is.False, "the copy leaves staging");
            Assert.That(rig.Rejection(track), Is.EqualTo("not_confirmed"), "the candidate is not offered again for this file");
            Assert.That(told, Is.Zero);
        });
    }

    [TestCase(null, TestName = "ACopyWhoseQualityCannotBeMeasuredIsNotConfirmed")]
    [TestCase(40, TestName = "TheEffectiveBitrateOfTheDecoderDecides_NotTheContainer")]
    public async Task ACopyIsConfirmedOnlyByWhatTheDecoderMeasures(int? effective)
    {
        await using var rig = await Rig.CreateAsync(verify: false, measure: new Effective(_ => effective));
        var track = await rig.PublishAsync("Кукушка");
        rig.SetDeclared(track, "mp3", 128);
        var version = await rig.VersionAsync(track);

        var job = await rig.DownloadAsync(track, version, Opus80);

        Assert.Multiple(async () =>
        {
            Assert.That((await rig.H.JobAsync(job)).Reason, Is.EqualTo(DownloadReason.QualityNotConfirmed),
                "the container of the fixture says 82 kbit/s, as declared");
            Assert.That(rig.PrimaryFile(track), Is.EqualTo(version.FileId));
            Assert.That(rig.Rejection(track), Is.EqualTo("not_confirmed"));
        });
    }

    [Test]
    public async Task ATrackOfAnAlbumBelowItsDeclaredQualityKeepsItsFile()
    {
        await using var rig = await Rig.CreateAsync(verify: false, measure: new Effective(call => call == 0 ? 82 : 40));
        var tracks = new[] { await rig.PublishAsync("Кукушка"), await rig.PublishAsync("Звезда") };
        var versions = new List<FileSwapVersion>();
        foreach (var track in tracks)
        {
            rig.SetDeclared(track, "mp3", 128);
            versions.Add(await rig.VersionAsync(track));
        }

        var album = await rig.DownloadAlbumAsync(tracks);

        await DownloadHarness.WaitUntilAsync(() => rig.Albums.StatusAsync(album).Result?.State == AlbumReplacementState.Replaced, "the other track");
        Assert.Multiple(() =>
        {
            // The copies are measured as they come: either may be the weak one.
            var kept = tracks.Zip(versions).Where(pair => rig.PrimaryFile(pair.First) == pair.Second.FileId).Select(pair => pair.First).ToList();
            Assert.That(kept, Has.Count.EqualTo(1));
            Assert.That(tracks.Select(track => rig.Rejection(track) == "not_confirmed"), Is.EqualTo(tracks.Select(kept.Contains)));
        });
    }

    [Test]
    public async Task ACopyTheAppClosedOnWhileMeasuringItWaitsForRetry_AndIsNotRefused()
    {
        // On the emulator a kill while the copy of «Нам с тобой» was measured left it held back; the next start read that as «measured
        // nothing» and refused the copy for good as «Качество не подтвердилось».
        var held = true;
        await using var rig = await Rig.CreateAsync(verify: false, measure: new Effective(_ => held
            ? throw new InvalidDataException("The file is held back after a crash.", new DecodeInterruptedException("staged"))
            : 82));
        var track = await rig.PublishAsync("Кукушка");
        rig.SetDeclared(track, "mp3", 64);
        var version = await rig.VersionAsync(track);

        var job = await rig.DownloadAsync(track, version, Opus80);

        var waiting = await rig.H.JobAsync(job);
        Assert.Multiple(() =>
        {
            Assert.That((waiting.State, waiting.Reason), Is.EqualTo((DownloadState.Failed, DownloadReason.CheckInterrupted)));
            Assert.That(DownloadActions.For(waiting)[0], Is.EqualTo(DownloadAction.Retry));
            Assert.That(waiting.StagedFile is { } staged && File.Exists(staged), Is.True, "the copy stays for «Повторить»");
            Assert.That(rig.Rejection(track), Is.Null, "the candidate is not refused");
            Assert.That(rig.PrimaryFile(track), Is.EqualTo(version.FileId));
        });

        held = false;
        await rig.H.Coordinator.RetryAsync(job);
        await rig.H.RunAsync();
        Assert.Multiple(async () =>
        {
            Assert.That((await rig.H.JobAsync(job)).State, Is.EqualTo(DownloadState.Imported));
            Assert.That(rig.PrimaryFile(track), Is.Not.EqualTo(version.FileId), "«Повторить» measures it again and replaces the file");
            Assert.That(rig.H.Engine.Units, Has.Count.EqualTo(1), "nothing is downloaded again");
        });
    }

    // The decoder of the outcomes: the effective bitrate of each file it measures, by the order of the calls.
    private sealed class Effective(Func<int, int?> kbps) : IAudioAnalyzer
    {
        private int _calls;

        public AudioMeasurements Analyze(string path, CancellationToken token) => CopyVerdictTests.Audio() with
        {
            Profile = kbps(_calls++) is { } effective ? new AudioFileProfile(effective, new NominalAudioProfile("opus", 80)) : null,
        };
    }

    [Test]
    public async Task ACopyWhoseMeasureKeepsItsOutcomeGoesOn()
    {
        await using var rig = await Rig.CreateAsync(verify: false);
        var track = await rig.PublishAsync("Кукушка");
        rig.SetDeclared(track, "mp3", 128);
        var version = await rig.VersionAsync(track);

        await rig.DownloadAsync(track, version, Opus80);

        Assert.That(rig.PrimaryFile(track), Is.Not.EqualTo(version.FileId), "«лучше, но ниже цели» declared and measured");
    }

    [Test]
    public async Task AnotherRecordingIsRefusedAndRemembered()
    {
        await using var rig = await Rig.CreateAsync(verify: true, new CopyVerificationStorageTests.Decoder
        {
            Alignment = CopyVerdictTests.Agreement with { StartShift = 0, MiddleShift = 0, EndShift = 900 },
        });
        var track = await rig.PublishAsync("Кукушка");
        var version = await rig.VersionAsync(track);

        var job = await rig.DownloadAsync(track, version, Opus80);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That((await rig.H.JobAsync(job)).Reason, Is.EqualTo(DownloadReason.DifferentRecording));
            Assert.That(rig.PrimaryFile(track), Is.EqualTo(version.FileId));
            Assert.That(rig.Rejection(track), Is.EqualTo("different_recording"));
            Assert.That(rig.H.Library.Count("SELECT count(*) FROM file_swap WHERE state = 'review'"), Is.Zero);
        });
    }

    [Test]
    public async Task TheCheckTakesWhatTheSourceShowed_TheRemasterInItsTitle()
    {
        await using var rig = await Rig.CreateAsync(verify: true);
        var track = await rig.PublishAsync("Кукушка");
        var version = await rig.VersionAsync(track);

        var job = await rig.DownloadAsync(track, version, Opus80, sourceTitle: "Кукушка (Remastered 2011)");

        Assert.Multiple(async () =>
        {
            Assert.That((await rig.H.JobAsync(job)).Reason, Is.EqualTo(DownloadReason.DifferentRecording),
                "the remaster is named only by the source, not by the tags of the file");
            Assert.That(rig.H.Library.Read(c => c.Scalar<string>("SELECT copy_reason FROM file_swap")), Is.EqualTo("versionlabels"));
            Assert.That(rig.PrimaryFile(track), Is.EqualTo(version.FileId));
        });
    }

    [Test]
    public async Task TheCheckTakesWhatTheSourceShowed_ARecordingThatConflicts()
    {
        await using var rig = await Rig.CreateAsync(verify: true);
        var track = await rig.PublishAsync("Кукушка");
        var version = await rig.VersionAsync(track);
        await rig.H.Library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE file_analysis SET acoustid_state = 'confirmed', acoustid_recording_mbid = @m WHERE file_id = @f",
            ("@m", "11111111-1111-1111-1111-111111111111"), ("@f", version.FileId)));

        await rig.DownloadAsync(track, version, Opus80, recording: "22222222-2222-2222-2222-222222222222");

        Assert.That(rig.H.Library.Read(c => c.Scalar<string>("SELECT copy_reason FROM file_swap")), Is.EqualTo("recordingconflict"));
    }

    [Test]
    public async Task AChosenCopyOfTheSameSoundReplacesTheFileWithoutAnotherQuestion()
    {
        await using var rig = await Rig.CreateAsync(verify: true);
        var track = await rig.PublishAsync("Кукушка");
        var version = await rig.VersionAsync(track);
        var told = new List<CopyReplaced>();
        rig.Outcomes.Replaced += told.Add;

        await rig.DownloadAsync(track, version, Opus80);

        await DownloadHarness.WaitUntilAsync(() => told.Count == 1, "the snackbar «Копия заменена»");
        Assert.That(rig.PrimaryFile(track), Is.Not.EqualTo(version.FileId), "nobody knows the rating or the edition of either file, and the owner chose");
        Assert.That(await rig.Swaps.GetReviewsAsync(), Is.Empty);
    }

    [Test]
    public async Task AnUncertainCopyWaits_AndKeepingTheFileRefusesTheCandidate()
    {
        await using var rig = await Rig.CreateAsync(verify: true, CopyVerificationStorageTests.Decoder.Doubtful());
        var track = await rig.PublishAsync("Кукушка");
        var version = await rig.VersionAsync(track);
        var told = 0;
        rig.Outcomes.Replaced += _ => told++;

        var job = await rig.DownloadAsync(track, version, Opus80);
        var review = (await rig.Swaps.GetReviewsAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(review.Candidates.Single().Decision?.Decision, Is.EqualTo(CopyDecision.NeedsReview), "the reason is kept for the section");
            Assert.That(rig.PrimaryFile(track), Is.EqualTo(version.FileId), "the previous file stays primary until the owner decides");
        });

        var kept = await rig.Swaps.KeepReviewAsync(review.Id);

        Assert.That(kept.Reason, Is.EqualTo(FileSwapService.Kept));
        await DownloadHarness.WaitUntilAsync(() => rig.Rejection(track) == "owner", "the refusal of «Оставить как есть»");
        // The row of the job follows the journal in the background.
        await DownloadHarness.WaitUntilAsync(() => rig.H.JobAsync(job).GetAwaiter().GetResult().Reason == DownloadReason.ReviewKept, "the row of the job");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(File.Exists(review.Candidates.Single().StagingPath), Is.False, "the copy leaves staging");
            Assert.That((await rig.H.JobAsync(job)).Reason, Is.EqualTo(DownloadReason.ReviewKept));
            Assert.That(told, Is.Zero);
        });
    }

    [Test]
    public async Task AKillRightAfterKeepingTheFileStillRefusesTheCandidate()
    {
        await using var rig = await Rig.CreateAsync(verify: true, CopyVerificationStorageTests.Decoder.Doubtful(), crash: new ThrowingCrashPoint("file-swap-kept"));
        var track = await rig.PublishAsync("Кукушка");
        var version = await rig.VersionAsync(track);
        await rig.DownloadAsync(track, version, Opus80);
        var review = (await rig.Swaps.GetReviewsAsync()).Single();

        Assert.ThrowsAsync<SimulatedCrash>(() => rig.Swaps.KeepReviewAsync(review.Id));

        Assert.Multiple(() =>
        {
            Assert.That(rig.H.Library.Read(c => c.Scalar<string>("SELECT error_code FROM file_swap WHERE id = @id", ("@id", review.Id))),
                Is.EqualTo(FileSwapService.Kept), "the choice is committed");
            Assert.That(rig.Rejection(track), Is.EqualTo("owner"), "the refusal is committed with it, nothing after the commit runs");
        });
    }

    [Test]
    public async Task AnApprovedReviewIsNotToldTwice()
    {
        await using var rig = await Rig.CreateAsync(verify: true, CopyVerificationStorageTests.Decoder.Doubtful());
        var track = await rig.PublishAsync("Кукушка");
        var version = await rig.VersionAsync(track);
        var told = 0;
        rig.Outcomes.Replaced += _ => told++;
        await rig.DownloadAsync(track, version, Opus80);
        var review = (await rig.Swaps.GetReviewsAsync()).Single();

        var approved = await rig.Swaps.ApproveReviewAsync(review.Id);

        Assert.That(approved.Switched, Is.True);
        await Task.Delay(200);
        Assert.That(told, Is.Zero, "«Нужна проверка» tells «Копии заменены» itself");
    }

    // 4.3: an album replaced whole.

    [Test]
    public async Task AnAlbumReplacesTheTracksItIsSureOf_AsksAboutTheDoubtful_AndLeavesTheOthers()
    {
        var decoder = new CopyVerificationStorageTests.Decoder();
        var compared = 0;
        decoder.OnCompare = () =>
        {
            // The second copy is another recording; the third, also when it is looked at again, has another number of channels.
            compared++;
            decoder.Alignment = compared == 2 ? CopyVerdictTests.Agreement with { StartShift = 0, MiddleShift = 0, EndShift = 900 } : CopyVerdictTests.Agreement;
            decoder.Current = CopyVerdictTests.Audio(channels: compared >= 3 ? 1 : 2);
        };
        await using var rig = await Rig.CreateAsync(verify: true, decoder);
        var tracks = new[] { await rig.PublishAsync("Кукушка"), await rig.PublishAsync("Звезда"), await rig.PublishAsync("Пачка сигарет"), await rig.PublishAsync("Спокойная ночь") };
        var versions = new List<FileSwapVersion>();
        foreach (var track in tracks)
            versions.Add(await rig.VersionAsync(track));
        var told = new List<CopyReplaced>();
        rig.Outcomes.Replaced += told.Add;

        var album = await rig.StartAlbumAsync(tracks);
        await rig.H.Coordinator.CancelAsync((await rig.AlbumJobsAsync(album))[3].Id);
        for (var i = 0; i < 3; i++)
            rig.H.Engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));
        await rig.H.RunAsync();

        await DownloadHarness.WaitUntilAsync(() => told.Count == 1 && rig.Swaps.GetReviewsAsync().Result.Count == 1, "the sure track and the question");
        var review = (await rig.Swaps.GetReviewsAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That((told[0].Album, told[0].Tracks), Is.EqualTo((true, 1)));
            Assert.That(tracks.Select(rig.PrimaryFile).Zip(versions).Select(pair => pair.First != pair.Second.FileId), Is.EqualTo(new[] { true, false, false, false }));
            Assert.That(rig.Rejection(tracks[1]), Is.EqualTo("different_recording"));
            Assert.That(review.Candidates.Select(candidate => candidate.TrackId), Is.EqualTo(new[] { tracks[2] }));
            Assert.That(File.Exists(review.Candidates[0].StagingPath), Is.True, "the copy waits with the question");
        });

        Assert.That((await rig.Swaps.ApproveReviewAsync(review.Id)).Switched, Is.True);
        Assert.That(rig.PrimaryFile(tracks[2]), Is.Not.EqualTo(versions[2].FileId));
    }

    [Test]
    public async Task AnAlbumWithAGapTakesTheTracksTheCopyMakesBetter()
    {
        await using var rig = await Rig.CreateAsync(verify: false);
        var titles = new[] { "Кукушка", "Звезда", "Пачка сигарет", "Спокойная ночь" };
        var tracks = new List<long>();
        foreach (var title in titles)
            tracks.Add(await rig.PublishAsync(title));
        foreach (var track in tracks)
            rig.SetDeclared(track, "opus", 130);
        // The last one is as good as the copy; the album of the source also has a track the library does not.
        rig.SetDeclared(tracks[3], "mp3", 320);
        await rig.H.Library.Commands.HideTracksAsync([tracks[1]]);
        var release = rig.H.Library.Read(c => c.Scalar<long>("SELECT release_id FROM track WHERE id = @t", ("@t", tracks[0])));
        await rig.H.Library.Writer.ExecuteAsync(c =>
        {
            for (var i = 0; i < tracks.Count; i++)
                c.Execute("UPDATE track SET release_id = @r, track_no = @n WHERE id = @t", ("@r", release), ("@n", i * 2 + 1), ("@t", tracks[i]));
        });
        var search = new BetterCopySearch(rig.H.Library.Writer, null!, rig.Rejections, rig.Swaps, rig.H.Coordinator, rig.H.Library.Time, NullLogger<BetterCopySearch>.Instance);
        var albums = new AlbumBetterCopy(rig.H.Library.Writer, null!, rig.Rejections, rig.Albums, search, rig.H.Coordinator, NullLogger<AlbumBetterCopy>.Instance);

        var album = (await albums.ReadAlbumAsync(release))!;
        var edition = album.Edition;
        var files = edition.Tracks.Select(t => new AlbumCopyTrack(t.Position, "file" + t.Position, t.Title, t.DurationMs)).Append(new(9, "extra", "Бонус", 200_000)).ToList();
        var copy = new AlbumCandidate(new AlbumCopy("folder", edition.Title, edition.Artist, files, 1, new AudioFormat("mp3", 320), SourceIds.Soulseek),
            edition.Tracks.ToDictionary(t => t.Position, t => files[t.Position - 1]), edition.Tracks.Count);
        var candidate = AlbumBetterCopy.Candidates(edition, [copy]).Single();
        var choice = BetterCopyChoices.Choose(album.Quality, null, [candidate], new HashSet<string>()).Offered.Single();
        var found = new AlbumCopyChoices(new(BetterCopyState.Offered, [choice], [], []),
            new(edition, new(new Dictionary<int, OwnedTrack>(), edition.Tracks.Count), [copy]))
        {
            Pairs = edition.Tracks.ToDictionary(t => t.Position, t => album.Tracks[t.Position - 1].TrackId),
        };

        // Another copy of the album waits for its peer: the one chosen now takes its tracks, the rest goes on.
        var earlier = await rig.StartAlbumAsync([tracks[0], tracks[3]]);
        var waiting = await rig.AlbumJobsAsync(earlier);

        var start = await albums.ReplaceAsync(album, found, choice);
        var again = await albums.ReplaceAsync(album, found, choice);

        Assert.That((await rig.H.JobAsync(waiting[0].Id)).State, Is.EqualTo(DownloadState.Cancelled));
        Assert.That((await rig.H.JobAsync(waiting[1].Id)).State, Is.EqualTo(DownloadState.Queued));
        Assert.That(again, Is.EqualTo(BetterCopyStart.AlreadyQueued));
        await DownloadHarness.WaitUntilAsync(() => rig.AlbumJobsAsync(earlier).Result.Count == 1, "the earlier copy goes on without the track");
        Assert.Multiple(() =>
        {
            Assert.That(album.Tracks.Select(t => t.TrackId), Is.EqualTo(new[] { tracks[0], tracks[2], tracks[3] }), "the hidden track is left alone");
            Assert.That(edition.Tracks.Select(t => t.Number), Is.EqualTo(new[] { 1, 5, 7 }));
            Assert.That(candidate.Coverage, Is.EqualTo("3/3"));
            Assert.That(start, Is.EqualTo(BetterCopyStart.Queued));
            Assert.That(rig.H.Library.Read(c => c.Query("SELECT track_id FROM better_copy_job WHERE job_id > @j ORDER BY track_id", r => r.GetInt64(0), ("@j", waiting[1].Id))),
                Is.EqualTo(new[] { tracks[0], tracks[2] }), "an MP3 320 is not downloaded for an MP3 320");
        });
    }

    [Test]
    public void OnlyACopyOfEveryTrackReplacesAnAlbum()
    {
        long[] album = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];

        Assert.Multiple(() =>
        {
            Assert.That(AlbumReplacement.IsComplete(album, album), Is.True, "12 из 12");
            Assert.That(AlbumReplacement.IsComplete(album, album[..11]), Is.False, "11 из 12 is not offered");
            Assert.That(AlbumReplacement.IsComplete(album, [.. album[..11], 11]), Is.False, "a track twice is not the twelfth");
            Assert.That(AlbumReplacement.IsComplete([], []), Is.False);
        });
    }

    [Test]
    public async Task AnAlbumIsReplacedWholeOnceEveryTrackIsChecked_AndUndoneWhole()
    {
        await using var rig = await Rig.CreateAsync(verify: false);
        var tracks = new[] { await rig.PublishAsync("Кукушка"), await rig.PublishAsync("Звезда"), await rig.PublishAsync("Пачка сигарет") };
        var versions = new List<FileSwapVersion>();
        foreach (var track in tracks)
            versions.Add(await rig.VersionAsync(track));
        var told = new List<CopyReplaced>();
        rig.Outcomes.Replaced += told.Add;

        var album = await rig.DownloadAlbumAsync(tracks);

        await DownloadHarness.WaitUntilAsync(() => told.Count == 1, "the snackbar «Альбом заменён»");
        var status = await rig.Albums.StatusAsync(album);
        Assert.Multiple(() =>
        {
            Assert.That(status!.State, Is.EqualTo(AlbumReplacementState.Replaced));
            Assert.That(told.Single().Album, Is.True);
            Assert.That(tracks.Select(rig.PrimaryFile), Is.Not.EqualTo(versions.Select(v => v.FileId)).AsCollection);
            Assert.That(tracks.Select(rig.PrimaryFile).Zip(versions).All(pair => pair.First != pair.Second.FileId), Is.True, "every track");
            Assert.That(rig.H.Safety.TrackCount(), Is.EqualTo(3), "the IDs are kept");
            Assert.That(tracks.Select(track => rig.Origin(track).Item2).Distinct().Count(), Is.EqualTo(3),
                "every file names the download of its own track");
            Assert.That(tracks.Select(track => rig.Origin(track).Item2), Has.All.StartsWith("YouTubeMusic:better"));
        });

        var undo = await rig.Swaps.UndoAsync(told.Single().SwapId);
        Assert.That(undo.Switched, Is.True);
        Assert.That(tracks.Select(rig.PrimaryFile), Is.EqualTo(versions.Select(v => v.FileId)), "«Отменить» returns all of them");
    }

    [Test]
    public async Task AnAlbumOfDoubtfulCopiesWaitsWithOneQuestion()
    {
        await using var rig = await Rig.CreateAsync(verify: true, CopyVerificationStorageTests.Decoder.Doubtful());
        var tracks = new[] { await rig.PublishAsync("Кукушка"), await rig.PublishAsync("Звезда") };
        var versions = new List<FileSwapVersion>();
        foreach (var track in tracks)
            versions.Add(await rig.VersionAsync(track));

        var album = await rig.DownloadAlbumAsync(tracks);

        await DownloadHarness.WaitUntilAsync(() => rig.Albums.StatusAsync(album).Result?.State == AlbumReplacementState.Waiting, "the album waits");
        var status = await rig.Albums.StatusAsync(album);
        var review = (await rig.Swaps.GetReviewsAsync()).Single();
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(status!.Position, Is.EqualTo(1), "the track that needs the owner's look");
            Assert.That(review.Candidates, Has.Count.EqualTo(2), "one decision for the album");
            Assert.That(tracks.Select(rig.PrimaryFile), Is.EqualTo(versions.Select(v => v.FileId)), "no track is replaced");
            foreach (var job in await rig.AlbumJobsAsync(album))
                Assert.That((job.State, job.Reason), Is.EqualTo((DownloadState.Imported, DownloadReason.AlbumWaiting)));
        });
    }

    [Test]
    public async Task AnAlbumOfOtherRecordingsIsRefused()
    {
        await using var rig = await Rig.CreateAsync(verify: true, new CopyVerificationStorageTests.Decoder
        {
            Alignment = CopyVerdictTests.Agreement with { StartShift = 0, MiddleShift = 0, EndShift = 900 },
        });
        var tracks = new[] { await rig.PublishAsync("Кукушка"), await rig.PublishAsync("Звезда") };
        var versions = new List<FileSwapVersion>();
        foreach (var track in tracks)
            versions.Add(await rig.VersionAsync(track));

        var album = await rig.DownloadAlbumAsync(tracks);

        var staging = Path.Combine(rig.H.Safety.Directories.StagingDirectory, "better-copy", "album-" + album);
        // The refusal is recorded first and the copies are deleted right after it.
        await DownloadHarness.WaitUntilAsync(() => rig.Albums.StatusAsync(album).Result?.State == AlbumReplacementState.Rejected
            && !Directory.Exists(staging), "the refusal");
        Assert.Multiple(() =>
        {
            Assert.That(tracks.Select(rig.PrimaryFile), Is.EqualTo(versions.Select(v => v.FileId)));
            Assert.That(tracks.Select(rig.Rejection), Is.All.EqualTo("different_recording"), "no track of the candidate is offered again");
            Assert.That(Directory.Exists(staging), Is.False, "the copies leave staging");
            Assert.That(rig.H.Library.Count("SELECT count(*) FROM file_swap WHERE state = 'review'"), Is.Zero);
        });
    }

    [Test]
    public async Task ATrackChangedBeforeTheAlbumIsCheckedKeepsItsFile()
    {
        await using var rig = await Rig.CreateAsync(verify: false);
        var tracks = new[] { await rig.PublishAsync("Кукушка"), await rig.PublishAsync("Звезда") };
        var versions = new List<FileSwapVersion>();
        foreach (var track in tracks)
            versions.Add(await rig.VersionAsync(track));
        var album = await rig.StartAlbumAsync(tracks);
        // The owner edits the second track while the copies download.
        await rig.H.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET sha256 = @s WHERE id = @id",
            ("@s", new string('b', 64)), ("@id", versions[1].FileId)));

        for (var i = 0; i < tracks.Length; i++)
            rig.H.Engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));
        await rig.H.RunAsync();

        await DownloadHarness.WaitUntilAsync(() => rig.Albums.StatusAsync(album).Result?.State is AlbumReplacementState.Replaced, "the other track");
        Assert.That(rig.PrimaryFile(tracks[0]), Is.Not.EqualTo(versions[0].FileId));
        Assert.That(rig.PrimaryFile(tracks[1]), Is.EqualTo(versions[1].FileId));
    }

    [Test]
    public async Task ATrackDownloadedWhileTheAlbumIsQueued_WaitsForTheRest_AndNeverReplacesAlone()
    {
        await using var rig = await Rig.CreateAsync(verify: false);
        var tracks = new[] { await rig.PublishAsync("Кукушка"), await rig.PublishAsync("Звезда") };
        var versions = new List<FileSwapVersion>();
        foreach (var track in tracks)
            versions.Add(await rig.VersionAsync(track));
        long? firstJob = null;

        // The worker runs between the two enqueues: the first copy is downloaded before the second track is queued.
        var album = await rig.StartAlbumAsync(tracks, async index =>
        {
            if (index != 0)
                return;
            firstJob = rig.H.Library.Read(c => c.Scalar<long>("SELECT max(job_id) FROM better_copy_job"));
            Assert.That(rig.H.Library.Read(c => c.Scalar<long?>("SELECT album_id FROM better_copy_job WHERE job_id = @j", ("@j", firstJob))),
                Is.Not.Null, "the job is a member of the album from the transaction that made it");
            rig.H.Engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));
            await rig.H.RunAsync();
            await DownloadHarness.WaitUntilAsync(() => rig.H.JobAsync(firstJob.Value).Result.Reason == DownloadReason.AlbumWaiting, "the first track waits");
            Assert.Multiple(() =>
            {
                Assert.That(rig.Albums.StatusAsync(rig.H.Library.Read(c => c.Scalar<long>("SELECT max(id) FROM album_replacement"))).Result!.State,
                    Is.EqualTo(AlbumReplacementState.Downloading), "one staged track of two is not the album");
                Assert.That(rig.PrimaryFile(tracks[0]), Is.EqualTo(versions[0].FileId), "the track is not replaced alone");
            });
        });

        rig.H.Engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));
        await rig.H.RunAsync();
        await DownloadHarness.WaitUntilAsync(() => rig.Albums.StatusAsync(album).Result?.State == AlbumReplacementState.Replaced, "the album");
        Assert.That(tracks.Select(rig.PrimaryFile).Zip(versions).All(pair => pair.First != pair.Second.FileId), Is.True, "both tracks at once");
    }

    [Test]
    public async Task AnAlbumWhosePeerLeft_TakesTheTracksItGot_AndAsksNothing()
    {
        await using var rig = await Rig.CreateAsync(verify: false);
        var tracks = new[] { await rig.PublishAsync("Кукушка"), await rig.PublishAsync("Звезда"), await rig.PublishAsync("Пачка сигарет") };
        var versions = new List<FileSwapVersion>();
        foreach (var track in tracks)
            versions.Add(await rig.VersionAsync(track));
        var told = new List<CopyReplaced>();
        rig.Outcomes.Replaced += told.Add;

        var album = await rig.StartAlbumAsync(tracks);
        var members = await rig.AlbumJobsAsync(album);
        rig.H.Engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));
        rig.PeerIsAway(10);
        await rig.H.RunAsync();

        await DownloadHarness.WaitUntilAsync(() => told.Count == 1, "the album goes on without the lost tracks");
        var ended = new List<DownloadJob>();
        foreach (var member in members)
            ended.Add(await rig.H.JobAsync(member.Id));
        var lost = ended.Where(job => job.Reason != DownloadReason.ReviewReplaced).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(told[0].Tracks, Is.EqualTo(1));
            Assert.That(tracks.Select(rig.PrimaryFile).Zip(versions).Count(pair => pair.First != pair.Second.FileId), Is.EqualTo(1));
            Assert.That(lost, Has.Count.EqualTo(2));
            Assert.That(lost.Select(job => (job.State, job.Reason)), Is.All.EqualTo((DownloadState.Cancelled, DownloadReason.PeerUnavailable)));
            Assert.That(rig.H.Engine.Units, Has.Count.EqualTo(7), "each lost track is asked for three times");
        });

        // A copy that did not come stays in the list and says that the file is the old one.
        var lostTracks = lost.Select(job => job.Replacement!.TrackId).ToArray();
        async Task<List<DownloadJob>> ListedAsync() =>
            [.. (await rig.H.Store.GetOverviewAsync()).Where(job => DownloadActions.SectionOf(job) == DownloadSection.Errors)];
        var listed = await ListedAsync();
        Assert.Multiple(() =>
        {
            Assert.That(listed.Select(job => job.Id), Is.EquivalentTo(lost.Select(job => job.Id)));
            Assert.That(listed.Select(job => PocketMusic.Texts.DownloadTexts.Status(job)), Is.All.EqualTo("Не заменён: копия не скачалась"));
            Assert.That(listed.Select(job => DownloadActions.For(job)), Is.All.EqualTo(new[] { DownloadAction.Open, DownloadAction.Remove }));
            Assert.That(DownloadActions.Group(listed, rig.H.Library.Time.GetUtcNow() + TimeSpan.FromDays(8)), Is.Empty, "a week is enough");
        });
        await rig.StartAlbumAsync([lostTracks[0]]);
        Assert.That((await ListedAsync()).Select(job => job.Replacement!.TrackId), Is.EqualTo(new[] { lostTracks[1] }), "another copy of the track is tried");
    }

    [Test]
    public async Task AnAlbumWhosePeerCameBack_IsReplacedWhole()
    {
        await using var rig = await Rig.CreateAsync(verify: false);
        var tracks = new[] { await rig.PublishAsync("Кукушка"), await rig.PublishAsync("Звезда") };
        var told = new List<CopyReplaced>();
        rig.Outcomes.Replaced += told.Add;

        await rig.StartAlbumAsync(tracks);
        rig.PeerIsAway(1);
        for (var i = 0; i < tracks.Length; i++)
            rig.H.Engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));
        await rig.H.RunAsync();

        await DownloadHarness.WaitUntilAsync(() => told.Count == 1, "the album");
        Assert.That(told[0].Tracks, Is.EqualTo(2));
    }

    [Test]
    public async Task AnAlbumWithoutASingleTrackDownloaded_KeepsItsFiles_AndTheOwnerIsTold()
    {
        await using var rig = await Rig.CreateAsync(verify: false);
        var tracks = new[] { await rig.PublishAsync("Кукушка"), await rig.PublishAsync("Звезда") };
        var versions = new List<FileSwapVersion>();
        foreach (var track in tracks)
            versions.Add(await rig.VersionAsync(track));
        var lost = 0;
        rig.Outcomes.AlbumLost += () => Interlocked.Increment(ref lost);

        var album = await rig.StartAlbumAsync(tracks);
        rig.PeerIsAway(10);
        await rig.H.RunAsync();

        await DownloadHarness.WaitUntilAsync(() => Volatile.Read(ref lost) == 1, "the message");
        Assert.That((await rig.Albums.StatusAsync(album))!.State, Is.EqualTo(AlbumReplacementState.Rejected));
        Assert.That(tracks.Select(rig.PrimaryFile), Is.EqualTo(versions.Select(v => v.FileId)));
    }

    [Test]
    public async Task AnAlbumStoppedByTheOwner_EndsWithoutAMessage()
    {
        await using var rig = await Rig.CreateAsync(verify: false);
        var tracks = new[] { await rig.PublishAsync("Кукушка"), await rig.PublishAsync("Звезда") };
        var lost = 0;
        rig.Outcomes.AlbumLost += () => Interlocked.Increment(ref lost);

        var album = await rig.StartAlbumAsync(tracks);
        foreach (var job in await rig.AlbumJobsAsync(album))
            await rig.H.Coordinator.CancelAsync(job.Id);

        await DownloadHarness.WaitUntilAsync(() => rig.Albums.StatusAsync(album).Result?.State == AlbumReplacementState.Rejected, "the end");
        Assert.That(lost, Is.Zero);
    }

    [Test]
    public async Task ATrackThatAskedForAnotherCopyBefore_NoLongerHoldsItsAlbum()
    {
        await using var rig = await Rig.CreateAsync(verify: false);
        var tracks = new[] { await rig.PublishAsync("Кукушка"), await rig.PublishAsync("Звезда") };
        var album = await rig.StartAlbumAsync(tracks);
        var members = await rig.AlbumJobsAsync(album);
        await rig.H.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE download_job SET state='waiting_for_user', reason='choice_required' WHERE id=@id",
            ("@id", members[1].Id)));

        await rig.Albums.ReconcileAsync();

        var asked = await rig.H.JobAsync(members[1].Id);
        Assert.That((asked.State, asked.Reason), Is.EqualTo((DownloadState.Cancelled, DownloadReason.PeerUnavailable)));
        Assert.That(await rig.AlbumJobsAsync(album), Has.Count.EqualTo(1), "the album goes on with the other track");
    }

    [Test]
    public async Task AnAlbumCutOffWhileQueued_IsCancelledAtTheNextStart()
    {
        await using var rig = await Rig.CreateAsync(verify: false);
        var tracks = new[] { await rig.PublishAsync("Кукушка"), await rig.PublishAsync("Звезда") };
        var album = 0L;
        try
        {
            await rig.StartAlbumAsync(tracks, index =>
            {
                album = rig.H.Library.Read(c => c.Scalar<long>("SELECT max(id) FROM album_replacement"));
                // The process ends after the first track is queued.
                throw new OperationCanceledException();
            });
        }
        catch (OperationCanceledException)
        {
        }

        rig.H.Library.Time.Advance(TimeSpan.FromSeconds(1));
        var next = new AlbumReplacement(rig.H.Library.Writer, rig.Swaps, rig.H.Store, rig.H.Safety.Directories, rig.Rejections, rig.H.Library.Time,
            rig.H.Library.Log.For<AlbumReplacement>());
        await next.ReconcileAsync();

        var status = await next.StatusAsync(album);
        Assert.That(status!.State, Is.EqualTo(AlbumReplacementState.Cancelled));
    }

    [Test]
    public async Task AnAlbumDoesNotTakeOverACopyQueuedForOneOfItsTracks()
    {
        await using var rig = await Rig.CreateAsync(verify: false);
        var tracks = new[] { await rig.PublishAsync("Кукушка"), await rig.PublishAsync("Звезда") };
        var alone = (await rig.H.Coordinator.EnqueueReplacementAsync(tracks[1], await rig.VersionAsync(tracks[1]), FileSwapKind.Manual,
            ReplacementTargetTests.Candidate("alone")))!.Value;

        var album = await rig.TryStartAlbumAsync(tracks);

        Assert.Multiple(() =>
        {
            Assert.That(rig.H.Library.Read(c => c.Scalar<long>("SELECT track_count FROM album_replacement WHERE id = @a", ("@a", album))), Is.EqualTo(1),
                "the album goes on with the other track");
            Assert.That(rig.H.Library.Read(c => c.Scalar<long?>("SELECT album_id FROM better_copy_job WHERE job_id = @j", ("@j", alone))), Is.Null);
            Assert.That(rig.H.JobAsync(alone).Result.State, Is.EqualTo(DownloadState.Queued), "the copy queued alone goes on");
        });
    }

    private sealed class Rig : IAsyncDisposable
    {
        private int _published;

        private Rig(DownloadHarness h, ICrashPoint? crash, IAudioAnalyzer? measure)
        {
            H = h;
            Swaps = h.Swaps(crash);
            h.SharedSwaps = Swaps;
            Rejections = new ReplacementRejections(h.Library.Writer, h.Library.Time);
            Albums = new AlbumReplacement(h.Library.Writer, Swaps, h.Store, h.Safety.Directories, Rejections, h.Library.Time,
                h.Library.Log.For<AlbumReplacement>());
            Outcomes = new BetterCopyOutcomes(h.Library.Writer, Swaps, Rejections, h.Library.Tags, Albums, h.Library.Log.For<BetterCopyOutcomes>(),
                measure);
            h.Candidates = Outcomes;
            h.BuildRunner();
        }

        public DownloadHarness H { get; }

        public FileSwapService Swaps { get; }

        public ReplacementRejections Rejections { get; }

        public AlbumReplacement Albums { get; }

        public BetterCopyOutcomes Outcomes { get; }

        public static async Task<Rig> CreateAsync(bool verify, CopyVerificationStorageTests.Decoder? decoder = null, ICrashPoint? crash = null,
            IAudioAnalyzer? measure = null)
        {
            var h = await DownloadHarness.CreateAsync();
            if (verify)
            {
                decoder ??= new CopyVerificationStorageTests.Decoder();
                h.SwapAudio = decoder;
                h.SwapVerifier = new CopyVerifier(decoder, new ReplacementReviewStateTests.Conditions(), h.Library.Time,
                    NullLogger<CopyVerifier>.Instance);
            }

            return new Rig(h, crash, measure);
        }

        public Task<long> PublishAsync(string title) => ReplacementTargetTests.PublishAsync(H, title);

        public Task<FileSwapVersion> VersionAsync(long track) => ReplacementTargetTests.Version(H, track);

        public void SetDeclared(long track, string codec, int kbps) => H.Library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE file SET codec = @c, bitrate = @b WHERE id = (SELECT file_id FROM track_file WHERE track_id = @t AND is_primary = 1)",
            ("@c", codec), ("@b", kbps), ("@t", track))).GetAwaiter().GetResult();

        public long PrimaryFile(long track) => H.Library.Read(c => c.Scalar<long>(
            "SELECT file_id FROM track_file WHERE track_id = @t AND is_primary = 1", ("@t", track)));

        // The origin «О треке» shows for the primary file of a track.
        public (string, string?, string?) Origin(long track) => H.Library.Read(c => c.Query(
            """
            SELECT p.source, p.source_id, p.url FROM provenance p JOIN track_file tf ON tf.file_id = p.file_id
            WHERE tf.track_id = @t AND tf.is_primary = 1 ORDER BY (p.source = 'download') DESC, p.fetched_at DESC, p.id DESC LIMIT 1
            """, r => (r.GetString(0), r.GetStringOrNull(1), r.GetStringOrNull(2)), ("@t", track)).Single());

        public string? Rejection(long track) => H.Library.Read(c => c.Scalar<string?>(
            "SELECT reason FROM replacement_rejection WHERE track_id = @t ORDER BY id DESC LIMIT 1", ("@t", track)));

        public async Task<long> DownloadAsync(long track, FileSwapVersion version, QualityFacts declared, string? sourceTitle = null,
            string? recording = null)
        {
            H.Engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));
            var candidate = Candidate(declared) with { SourceTitle = sourceTitle, RecordingMbid = recording };
            var id = (await H.Coordinator.EnqueueReplacementAsync(track, version, FileSwapKind.Manual, Request(),
                created: (c, job) => BetterCopySearch.Remember(c, job, track, candidate, null, 0)))!.Value;
            await H.RunAsync();
            return id;
        }

        public async Task<long> StartAlbumAsync(IReadOnlyList<long> tracks, Func<int, Task>? afterQueued = null) =>
            (await TryStartAlbumAsync(tracks, afterQueued))!.Value;

        public async Task<long?> TryStartAlbumAsync(IReadOnlyList<long> tracks, Func<int, Task>? afterQueued = null)
        {
            var release = H.Library.Read(c => c.Scalar<long>("SELECT release_id FROM track WHERE id = @t", ("@t", tracks[0])));
            var copies = tracks.Select(track => new AlbumTrackCopy(track, Request(), Candidate(Opus80))).ToList();
            var queued = 0;
            return await Albums.StartAsync(release, "soulseek:peer:album", copies,
                async (track, version, request, created) =>
                {
                    var job = await H.Coordinator.EnqueueReplacementAsync(track, version, FileSwapKind.Manual, request, created: created);
                    if (afterQueued is not null)
                        await afterQueued(queued++);
                    return job;
                },
                (c, job, copy, album) => BetterCopySearch.Remember(c, job, copy.TrackId, copy.Candidate, album, 0));
        }

        public async Task<long> DownloadAlbumAsync(IReadOnlyList<long> tracks)
        {
            var album = await StartAlbumAsync(tracks);
            for (var i = 0; i < tracks.Count; i++)
                H.Engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));
            await H.RunAsync();
            return album;
        }

        public void PeerIsAway(int times)
        {
            for (var i = 0; i < times; i++)
                H.Engine.Scripts.Enqueue((unit, _, _) => Away(unit));
        }

        private static async IAsyncEnumerable<EngineEvent> Away(DownloadUnit unit)
        {
            await Task.Yield();
            foreach (var track in unit.Tracks)
                yield return new ItemFailed(EngineError.PeerUnavailable, "peer_unavailable") { SourceId = track.SourceId };
        }

        public async Task<IReadOnlyList<DownloadJob>> AlbumJobsAsync(long album)
        {
            var ids = H.Library.Read(c => c.Query("SELECT job_id FROM better_copy_job WHERE album_id = @a ORDER BY job_id", r => r.GetInt64(0),
                ("@a", album)));
            var jobs = new List<DownloadJob>();
            foreach (var id in ids)
                jobs.Add(await H.JobAsync(id));
            return jobs;
        }

        public async ValueTask DisposeAsync() => await H.DisposeAsync();

        private DownloadRequest Request() => ReplacementTargetTests.Candidate("better" + Interlocked.Increment(ref _published));

        private static CopyCandidate Candidate(QualityFacts declared) =>
            new(CandidateRef.FromSource("YouTubeMusic", "better"), "YouTube Music", declared);
    }
}
