using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Import;

namespace PocketMusic.Tests.Health;

/// <summary>
/// A sent file as a candidate of replacement and the owner's choice for it: a file that improves a track of the library waits
/// in its own staging instead of being published, an album sent whole is one decision, and nothing is published twice or lost.
/// </summary>
public sealed class ImportHoldTests
{
    private const string Album = "Группа крови";

    [Test]
    public void AFileImprovesATrackByAGainOrAFixOfTheSource()
    {
        var mp3 = new QualityFacts("mp3", 128) { Evidence = QualityEvidence.Declared };
        Assert.Multiple(() =>
        {
            Assert.That(ImportHold.Improves(mp3, new QualityFacts("mp3", 320) { Evidence = QualityEvidence.Measured }), Is.True, "MP3 320 for 128");
            Assert.That(ImportHold.Improves(mp3, new QualityFacts("mp3", 192) { Evidence = QualityEvidence.Measured }), Is.False,
                "better but below the target is only offered by hand");
            Assert.That(ImportHold.Improves(mp3, new QualityFacts("flac", null) { Evidence = QualityEvidence.Measured }), Is.False,
                "a FLAC takes more space and is never applied by itself");
            Assert.That(ImportHold.Improves(new QualityFacts("opus", 160) { Evidence = QualityEvidence.Declared, FromClip = true },
                new QualityFacts("mp3", 32) { Evidence = QualityEvidence.Measured, LinkedAlbumTrack = true }), Is.True,
                "the file of an album for the sound of a clip");
            Assert.That(ImportHold.Improves(new QualityFacts("mp3", 128) { Evidence = QualityEvidence.NotAnalyzed },
                new QualityFacts("mp3", 320) { Evidence = QualityEvidence.Measured }),
                Is.False, "nothing is weighed before the analysis of the track");
        });
    }

    [Test]
    public async Task AnArchiveWithBetterCopiesPublishesTheNewTracksAndHoldsTheRest()
    {
        await using var fx = await ImportFixture.CreateAsync();
        var titles = Titles(6);
        await LibraryAlbumAsync(fx, titles[..4]);
        fx.HoldBetterCopies();

        var batch = await fx.ShareAsync(fx.Source("album.zip", Zip(fx, titles)));

        var summary = fx.Summaries.Last();
        Assert.Multiple(async () =>
        {
            Assert.That(fx.Tracks(), Is.EqualTo(6), "2 new tracks are in the library at once, the 4 others are not published");
            Assert.That((summary.Added, summary.Held), Is.EqualTo((2, 4)), "«Найдены копии лучше для 4 треков»");
            Assert.That(await fx.Hold!.WaitingAsync(batch), Is.EqualTo(4));
            Assert.That(fx.Library.Count("SELECT count(*) FROM file_swap WHERE parent_id IS NULL AND state = 'review' AND kind = 'import'"),
                Is.EqualTo(4), "the album is not whole: one decision per track");
            Assert.That(fx.Library.Count("SELECT count(*) FROM import_hold WHERE released = 0"), Is.EqualTo(4));
            Assert.That(Held(fx).All(File.Exists), Is.True, "the files wait in staging");
        });
    }

    [Test]
    public async Task ARestartBeforeTheChoiceKeepsTheFilesWaiting_AndPublishesNothingTwice()
    {
        await using var fx = await ImportFixture.CreateAsync();
        var titles = Titles(6);
        await LibraryAlbumAsync(fx, titles[..4]);
        fx.HoldBetterCopies();
        var batch = await fx.ShareAsync(fx.Source("album.zip", Zip(fx, titles)));
        var files = fx.Files();

        fx.Restart();
        await fx.Service.ResumeAsync();
        await fx.Service.WaitIdleAsync();

        Assert.Multiple(async () =>
        {
            Assert.That((fx.Tracks(), fx.Files()), Is.EqualTo((6L, files)), "nothing is published again");
            Assert.That(await fx.Hold!.WaitingAsync(batch), Is.EqualTo(4), "the same choice waits");
            Assert.That(Held(fx).All(File.Exists), Is.True);
        });
    }

    [Test]
    public async Task AKillAfterTheJournalTookTheFiles_AdoptsItsRowsOnTheNextStart_AndPublishesNothing()
    {
        await using var fx = await ImportFixture.CreateAsync();
        var titles = Titles(6);
        await LibraryAlbumAsync(fx, titles[..4]);
        var files = fx.Files();
        fx.HoldBetterCopies(new ThrowingCrashPoint("file-swap-recorded"));
        var batch = await fx.ShareAsync(fx.Source("album.zip", Zip(fx, titles)));
        Assert.That(fx.Library.Count("SELECT count(*) FROM file_swap WHERE state = 'review'"), Is.EqualTo(1),
            "the journal committed the first track's row, then the process died");
        Assert.That(fx.Library.Count("SELECT count(*) FROM import_hold WHERE swap_id IS NOT NULL"), Is.Zero, "the hold did not hear of them");

        fx.Restart();
        await fx.Service.ResumeAsync();
        await fx.Service.WaitIdleAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(fx.Files(), Is.EqualTo(files + 2), "only the 2 new tracks are published, the held files are not published as new");
            Assert.That(await fx.Hold!.WaitingAsync(batch), Is.EqualTo(4), "the same 4 decisions wait");
            Assert.That(fx.Library.Count("SELECT count(*) FROM file_swap"), Is.EqualTo(4), "the first file is adopted, not handed to the journal twice");
            Assert.That(Held(fx).All(File.Exists), Is.True);
        });
    }

    [Test]
    public async Task AKillAfterAReleaseLeavesTheFileInTheQueue()
    {
        await using var fx = await ImportFixture.CreateAsync();
        var titles = Titles(4);
        await LibraryAlbumAsync(fx, titles);
        fx.HoldBetterCopies(new ThrowingCrashPoint("file-swap-recording"));
        var batch = await fx.ShareAsync(fx.Source("one.zip", Zip(fx, titles[..1])));
        var held = Held(fx).Single();
        var item = fx.Library.Read(c => c.Scalar<long>("SELECT item_id FROM import_hold"));
        File.WriteAllBytes(held, [1, 2, 3, 4]);

        // The journal refuses the file (it is not audio any more) and the hold releases it; the process dies right after.
        fx.Restart();
        var released = await fx.Hold!.SubmitAsync(batch, default);
        Assert.That(released, Has.Count.EqualTo(1));
        Assert.That(fx.Library.Read(c => c.Scalar<string>("SELECT state FROM import_item WHERE id = @i", ("@i", item))), Is.EqualTo("staged"),
            "the release and the return to the queue are one commit");

        fx.Restart();
        await fx.Service.ResumeAsync();
        await fx.Service.WaitIdleAsync();

        Assert.Multiple(() =>
        {
            Assert.That(fx.Publishing.Requests.Select(r => r.SourcePath), Does.Contain(held), "the file goes to the publication, not lost in staging");
            Assert.That(fx.Library.Read(c => c.Scalar<string?>("SELECT reason FROM import_item WHERE id = @i", ("@i", item))),
                Is.Not.EqualTo(ImportReasons.HeldForReplacement));
        });
    }

    [Test]
    public async Task AnotherRecordingIsRefusedByItsBytesWithTheRelease_AndIsNotHeldWhenSentAgain()
    {
        await using var fx = await ImportFixture.CreateAsync();
        var titles = Titles(1);
        var library = await LibraryAlbumAsync(fx, titles);
        var decoder = new Analysis.CopyVerificationStorageTests.Decoder
        {
            Alignment = Analysis.CopyVerdictTests.Agreement with { StartShift = 0, MiddleShift = 0, EndShift = 900 },
        };
        fx.HoldBetterCopies(decoder: decoder);
        var files = fx.Files();

        await fx.ShareAsync(fx.Source("one.zip", Zip(fx, titles)));

        var rejection = fx.Library.Read(c => c.Query("SELECT candidate_key, reason FROM replacement_rejection", r => (r.GetString(0), r.GetString(1))));
        Assert.Multiple(() =>
        {
            Assert.That(fx.Files(), Is.EqualTo(files + 1), "the other recording is published as a new track");
            Assert.That(rejection.Select(row => row.Item1), Has.All.StartsWith("sha256:"));
            Assert.That(rejection.Select(row => row.Item2), Is.EqualTo(new[] { "different_recording" }));
        });

        // The owner deletes the new track and sends the same file again: it is not held and checked again.
        await fx.Library.Writer.ExecuteAsync(c =>
        {
            var added = c.Scalar<long>("SELECT id FROM track WHERE id NOT IN (" + string.Join(",", library.Select(t => t.Track)) + ")");
            var file = c.Scalar<long>("SELECT file_id FROM track_file WHERE track_id = @t", ("@t", added));
            c.Execute("DELETE FROM track_file WHERE track_id = @t", ("@t", added));
            c.Execute("UPDATE track SET state = 'deleted' WHERE id = @t", ("@t", added));
            c.Execute("DELETE FROM file WHERE id = @f", ("@f", file));
        });
        var compared = decoder.Staged.Count;
        var again = await fx.ShareAsync(fx.Source("again.zip", Zip(fx, titles)));

        Assert.Multiple(() =>
        {
            Assert.That(fx.Library.Count($"SELECT count(*) FROM import_hold WHERE batch_id = {again}"), Is.Zero, "published as before");
            Assert.That(decoder.Staged, Has.Count.EqualTo(compared), "nothing is compared again");
            Assert.That(fx.Files(), Is.EqualTo(files + 1));
        });
    }

    [Test]
    public async Task ReplacingPartOfAnAlbumReplacesTrackByTrack_AndLeavesTheOthers()
    {
        await using var fx = await ImportFixture.CreateAsync();
        var titles = Titles(6);
        var library = await LibraryAlbumAsync(fx, titles);
        fx.HoldBetterCopies();
        var batch = await fx.ShareAsync(fx.Source("part.zip", Zip(fx, titles[..2])));
        Assert.That((await fx.Hold!.ReviewsAsync(batch)).Count, Is.EqualTo(2), "2 of 6: by track");

        var result = await fx.Hold.ChooseAsync(batch, replace: true);

        Assert.Multiple(() =>
        {
            Assert.That((result.Replaced, result.Added, result.Failed), Is.EqualTo((2, 0, 0)), "«Заменить копиями лучше (2)»");
            Assert.That(result.Swaps, Has.Count.EqualTo(2), "each replacement can be undone");
            Assert.That(fx.Tracks(), Is.EqualTo(6), "the tracks keep their IDs");
            Assert.That(library.Take(2).Select(t => Primary(fx, t.Track)).Zip(library.Take(2)).All(p => p.First != p.Second.File), Is.True);
            Assert.That(library.Skip(2).All(t => Primary(fx, t.Track) == t.File), Is.True, "the other tracks are not touched");
        });

        Assert.That(await fx.Hold.UndoAsync(result.Swaps), Is.True);
        Assert.That(library.All(t => Primary(fx, t.Track) == t.File), Is.True, "«Отменить» returns the previous files");
    }

    [Test]
    public async Task AnAlbumSentWholeIsOneDecision_AndAddingAsNewKeepsEveryFile()
    {
        await using var fx = await ImportFixture.CreateAsync();
        var titles = Titles(3);
        var library = await LibraryAlbumAsync(fx, titles);
        fx.HoldBetterCopies();
        var batch = await fx.ShareAsync(fx.Source("album.zip", Zip(fx, titles)));

        var files = fx.Files();
        var reviews = await fx.Hold!.ReviewsAsync(batch);
        Assert.That(fx.Library.Count($"SELECT count(*) FROM file_swap WHERE parent_id = {reviews.Single()}"), Is.EqualTo(3),
            "12 of 12: one replacement of the album");

        var result = await fx.Hold.ChooseAsync(batch, replace: false);

        Assert.Multiple(() =>
        {
            Assert.That(result.Added, Is.EqualTo(3));
            Assert.That(fx.Files(), Is.EqualTo(files + 3), "«Добавить как новые»: every file is in the library");
            Assert.That(library.All(t => Primary(fx, t.Track) == t.File), Is.True);
        });
    }

    [Test]
    public async Task WithoutAChoiceFor30DaysTheFilesAreAddedAsNew()
    {
        await using var fx = await ImportFixture.CreateAsync();
        var titles = Titles(3);
        await LibraryAlbumAsync(fx, titles);
        fx.HoldBetterCopies();
        var batch = await fx.ShareAsync(fx.Source("album.zip", Zip(fx, titles[..2])));
        var files = fx.Files();

        fx.Library.Time.Advance(TimeSpan.FromDays(30));
        await new Core.DataSafety.Reconciliation.Reconciler(fx.Data.Journal, fx.Data.Publisher, fx.Data.Files, fx.Library.Storage,
            fx.Library.Log.For<Core.DataSafety.Reconciliation.Reconciler>(), swaps: fx.Swaps).ReconcileAsync(default);

        Assert.Multiple(async () =>
        {
            Assert.That(fx.Files(), Is.EqualTo(files + 2), "the owner's files are not lost");
            Assert.That(await fx.Hold!.WaitingAsync(batch), Is.Zero);
        });
    }

    [Test]
    public async Task AFileThatImprovesNothingIsPublishedAsBefore()
    {
        await using var fx = await ImportFixture.CreateAsync();
        var titles = Titles(2);
        await LibraryAlbumAsync(fx, titles, clip: false);
        fx.HoldBetterCopies();

        await fx.ShareAsync(fx.Source("album.zip", Zip(fx, titles)));

        Assert.Multiple(() =>
        {
            Assert.That(fx.Library.Count("SELECT count(*) FROM import_hold"), Is.Zero);
            Assert.That(fx.Summaries.Last().Held, Is.Zero);
        });
    }

    private static string[] Titles(int count) => Enumerable.Range(1, count).Select(i => "Песня " + i).ToArray();

    private static byte[] Zip(ImportFixture fx, IReadOnlyList<string> titles) =>
        ZipBuilder.Create(titles.Select((title, i) => ($"{i + 1:00} {title}.mp3", fx.Mp3(title, album: Album, trackNo: i + 1, comment: "archive"))).ToArray());

    // The album in the library: the sound of clips whose album tracks are known, so that a file of the album fixes their source.
    private static async Task<IReadOnlyList<(long Track, long File)>> LibraryAlbumAsync(ImportFixture fx, IReadOnlyList<string> titles, bool clip = true)
    {
        await fx.ShareAsync(titles.Select((title, i) => fx.Source(title + ".mp3", fx.Mp3(title, album: Album, trackNo: i + 1))).ToArray());
        await fx.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE file SET codec = 'opus', bitrate = 160");
            if (clip)
                c.Execute("INSERT INTO clip_counterpart (file_id, file_sha256, album_video_id, found_at) SELECT id, sha256, 'album-' || id, 0 FROM file");
        });
        return fx.Library.Read(c => c.Query("SELECT track_id, file_id FROM track_file WHERE is_primary = 1 ORDER BY track_id",
            r => (r.GetInt64(0), r.GetInt64(1))));
    }

    private static long Primary(ImportFixture fx, long track) =>
        fx.Library.Read(c => c.Scalar<long>("SELECT file_id FROM track_file WHERE track_id = @t AND is_primary = 1", ("@t", track)));

    private static IReadOnlyList<string> Held(ImportFixture fx) =>
        fx.Library.Read(c => c.Query("SELECT staging_path FROM import_hold WHERE released = 0", r => r.GetString(0)));
}
