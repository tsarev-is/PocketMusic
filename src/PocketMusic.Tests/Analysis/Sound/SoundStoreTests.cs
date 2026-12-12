using PocketMusic.Core.Analysis;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.SmartPlaylists;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.LibraryUi;

namespace PocketMusic.Tests.Analysis.Sound;

/// <summary>
/// The table of the vectors: the upgrade, two versions of the models side by side, the packed form, and the parts of a backup.
/// </summary>
public sealed class SoundStoreTests
{
    [Test]
    public async Task ALibraryOfTheVersionBeforeKeepsItsAnalysisAndItsTracksWaitForAModel()
    {
        await using var library = TempLibrary.CreateUnmigrated();
        var before = MigrationRunner.LoadEmbedded().TakeWhile(m => m.Name != "audio_embeddings").ToArray();
        await library.Writer.MigrateAsync(new MigrationRunner(before));
        await UiCollection.Seed(library, 4, 4);
        await library.Writer.ExecuteAsync(c => c.Execute("UPDATE file_analysis SET state='done', loudness_lufs=-9"));
        Assert.That(library.Count("SELECT count(*) FROM sqlite_master WHERE name = 'track_vec'"), Is.Zero);

        await library.Writer.MigrateAsync(new MigrationRunner());

        Assert.That(library.Read(TableClasses.FindUnclassified), Is.Empty);
        Assert.That(library.Read(MigrationRunner.GetVersion), Is.EqualTo(new MigrationRunner().LatestVersion));
        Assert.That(library.Count("SELECT count(*) FROM file_analysis WHERE loudness_lufs=-9"), Is.EqualTo(4));
        var store = new SoundStore(library.Writer, library.Time, library.Events);
        Assert.That(await store.ProgressAsync("test-1"), Is.EqualTo((0L, 4L)));
    }

    [Test]
    public async Task ANewVersionIsWrittenBesideTheOldOneAndTakesOverOnlyWhenItHasHeardEverything()
    {
        var old = await SoundRig.CreateAsync(model: "test-1");
        await using var library = old.Library;
        for (var i = 1; i <= 30; i++) await old.AddAsync(i, analyzed: true);
        await old.Sound.RunAsync(default);
        await old.Sound.RunAsync(default);
        Assert.That((await old.Store.ReadVectorsAsync("test-1")).Vectors, Has.Count.EqualTo(30));

        // The update of the app pins another set with longer vectors.
        var next = await SoundRig.CreateAsync(installed: false, model: "test-22", library: library);
        Assert.That(next.Installer.State, Is.EqualTo(SoundModelState.Outdated));
        Assert.That((await next.Store.ReadVectorsAsync("test-22")).Model, Is.EqualTo("test-1"), "before the download the old vectors work");
        await next.Installer.DownloadAsync();
        next.Answer = (path, _) => SoundRig.Describe(path, bpm: 90) with { Vector = [1, 2, 3, 4, 5, 6] };
        await next.Sound.RunAsync(default);

        Assert.That(await next.Store.ProgressAsync("test-22"), Is.EqualTo((25L, 30L)));
        Assert.That(next.State(1, "test-1"), Is.EqualTo(SoundState.Done), "both rows are there");
        Assert.That(next.State(1), Is.EqualTo(SoundState.Done));
        var during = await next.Store.ReadVectorsAsync("test-22");
        Assert.That(during.Model, Is.EqualTo("test-1"));
        Assert.That(during.Vectors, Has.Count.EqualTo(30).And.All.Matches<KeyValuePair<long, float[]>>(v => v.Value.Length == 4), "no vector of the new version among them");
        // A track that came meanwhile is known only to the new version.
        var added = await next.AddAsync(31, imported: true);
        await next.Work.RunAsync(priority: true, default);
        Assert.That((await next.Store.ReadVectorsAsync("test-22")).Vectors, Has.Count.EqualTo(30));
        Assert.That((await next.Store.ReadAsync(added.TrackId!.Value, "test-22")).Bpm, Is.EqualTo(90));

        await next.Sound.RunAsync(default);

        var after = await next.Store.ReadVectorsAsync("test-22");
        Assert.That(after.Model, Is.EqualTo("test-22"));
        Assert.That(after.Vectors, Has.Count.EqualTo(31).And.All.Matches<KeyValuePair<long, float[]>>(v => v.Value.Length == 6));
        Assert.That(library.Count("SELECT count(*) FROM track_vec WHERE model = 'test-1'"), Is.Zero);
    }

    // The old version has heard the whole collection; the new one is on the phone and has heard nothing.
    private static async Task<SoundRig> UpdatedAsync(int tracks)
    {
        var old = await SoundRig.CreateAsync(model: "test-1");
        for (var i = 1; i <= tracks; i++) await old.AddAsync(i, analyzed: true);
        while (await old.Queue.NextDueAsync(AnalysisJobQueue.Sound) is not null) await old.Sound.RunAsync(default);
        var next = await SoundRig.CreateAsync(model: "test-22", library: old.Library);
        next.Answer = (path, _) => SoundRig.Describe(path, bpm: 90);
        return next;
    }

    [TestCase(25)]
    [TestCase(50)]
    public async Task ARecalculationWhoseLastPortionIsFullEndsWithIt(int tracks)
    {
        await using var rig = await UpdatedAsync(tracks);
        for (var i = 0; i < tracks / 25; i++)
        {
            Assert.That((await rig.Store.ReadVectorsAsync("test-22")).Model, Is.EqualTo("test-1"));
            Assert.That(await rig.Queue.NextDueAsync(AnalysisJobQueue.Sound), Is.Zero);
            await rig.Sound.RunAsync(default);
        }

        Assert.That((await rig.Store.ReadVectorsAsync("test-22")).Model, Is.EqualTo("test-22"));
        Assert.That(rig.Library.Count("SELECT count(*) FROM track_vec WHERE model = 'test-1'"), Is.Zero);
        Assert.That(await rig.Queue.NextDueAsync(AnalysisJobQueue.Sound), Is.Null);
    }

    [Test]
    public async Task ARecalculationWhoseLastTrackWasHeardWithItsImportIsStillFinished()
    {
        await using var rig = await UpdatedAsync(3);
        for (var i = 1; i <= 3; i++)
            await rig.Analysis.CheckAgainAsync(rig.Library.Read(c => c.Scalar<long>("SELECT id FROM file WHERE path = @p", ("@p", rig.Library.Lib(i + ".mp3")))));
        await rig.Work.RunAsync(priority: true, default);
        Assert.That(await rig.Store.PendingAsync("test-22", 100), Is.Empty, "no recording is left for the job of the sound");
        Assert.That((await rig.Store.ReadVectorsAsync("test-22")).Model, Is.EqualTo("test-1"));

        Assert.That(await rig.Queue.NextDueAsync(AnalysisJobQueue.Sound), Is.Zero, "the end of the work is work, too");
        rig.Device.Charging = false;
        Assert.That(await rig.Sound.RunAsync(default), Is.EqualTo(TimeSpan.FromMinutes(1)), "under the same conditions");
        rig.Device.Charging = true;
        await rig.Sound.RunAsync(default);

        Assert.That((await rig.Store.ReadVectorsAsync("test-22")).Model, Is.EqualTo("test-22"));
        Assert.That(await rig.Queue.NextDueAsync(AnalysisJobQueue.Sound), Is.Null);
    }

    [Test]
    public async Task TheTempoOfListsChangesOnlyWithTheSwitch()
    {
        await using var rig = await UpdatedAsync(30);
        using var smart = new SmartPlaylistService(rig.Library.Writer, rig.Library.Time, new(rig.Library.Writer, rig.Library.Time), rig.Library.Events,
            new PocketMusic.Tests.Shell.MemoryFavorites());
        var fast = new SmartRules("all", [SmartRule.Number("bpm", "gte", 120)], new());
        var slow = new SmartRules("all", [SmartRule.Number("bpm", "lte", 119)], new());
        async Task<(int Fast, int Slow, int? Known)> Read() =>
            ((await smart.PreviewAsync(fast)).Count, (await smart.PreviewAsync(slow)).Count, await smart.TempoPercentAsync());
        Assert.That(await Read(), Is.EqualTo((30, 0, (int?)100)), "the old version: 124 everywhere");

        await rig.Sound.RunAsync(default);
        await rig.AddAsync(31, imported: true);
        await rig.Work.RunAsync(priority: true, default);
        Assert.That(await Read(), Is.EqualTo((30, 0, (int?)97)), "26 tracks have a new tempo, the lists do not mix them in");
        rig.Announced.Clear();

        await rig.Sound.RunAsync(default);

        Assert.That(await Read(), Is.EqualTo((0, 31, (int?)100)));
        Assert.That(rig.Announced.Distinct().Count(), Is.EqualTo(31), "the track only the new version knew enters the lists now");
    }

    [Test]
    public async Task ACollectionThatIsAwayDoesNotEndTheOldVersion()
    {
        var old = await SoundRig.CreateAsync(model: "test-1");
        await using var library = old.Library;
        for (var i = 1; i <= 3; i++) await old.AddAsync(i, analyzed: true);
        await old.Sound.RunAsync(default);
        await library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET publish_state='missing'"));

        Assert.That(await old.Store.SwitchAsync("test-22"), Is.False);

        Assert.That((await old.Store.ReadVectorsAsync("test-22")).Vectors, Has.Count.EqualTo(3));
    }

    [Test]
    public async Task AThousandVectorsArePackedAndLaterOnesComeInTheSameForm()
    {
        await using var library = await TempLibrary.CreateAsync();
        await library.Writer.ExecuteAsync(c => c.Execute("""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<1001)
            INSERT INTO recording(id,title) SELECT i,'r'||i FROM n;
            INSERT INTO track(id,recording_id,title_norm,added_at) SELECT id,id,title,1 FROM recording;
            INSERT INTO file(id,path,size,mtime,container,codec,tags_read_at) SELECT id,'/'||id||'.mp3',1,1,'mp3','mp3',1 FROM recording;
            INSERT INTO track_file(track_id,file_id,is_primary) SELECT id,id,1 FROM recording;
            UPDATE file_analysis SET state='done'
            """));
        var store = new SoundStore(library.Writer, library.Time, library.Events);
        var random = new Random(2);
        var kinds = Enumerable.Range(0, 20).Select(_ => Enumerable.Range(0, 400).Select(_ => random.NextSingle() - 0.5f).ToArray()).ToArray();
        float[] Vector(long recording) => [.. kinds[recording % 20].Zip(kinds[recording * 7 % 20], (a, b) => a + b * (recording % 5) / 5f)];
        async Task Save(SoundJob job)
        {
            await store.BeginAsync("m", job);
            await store.SaveAsync("m", job, SoundRig.Describe("1.mp3") with { Vector = Vector(job.Recording) });
        }
        var jobs = await store.PendingAsync("m", 2000);
        Assert.That(jobs, Has.Count.EqualTo(1001));
        foreach (var job in jobs.Take(999)) await Save(job);
        Assert.That(await store.PackAsync("m", default), Is.False, "too few to tell the directions");
        await Save(jobs[999]);

        Assert.That(await store.CanFinishAsync("m"), Is.True, "due, though the thousandth may have come with an import");

        // The vectors are packed beside the stored ones. What another hand writes meanwhile is not lost and not mixed in.
        var packed = (await store.PrepareAsync("m", default))!;
        Assert.That(library.Count("SELECT (SELECT count(*) FROM sound_basis) + (SELECT count(*) FROM track_vec WHERE length(emb_f16) <> 800)"), Is.Zero, "only read");
        library.Time.Advance(TimeSpan.FromSeconds(1));
        await library.Writer.ExecuteAsync(c => c.Execute("UPDATE file_analysis SET generation = generation + 1 WHERE file_id = @f", ("@f", jobs[0].File)));
        var again = (await store.PendingAsync("m", 1)).Single();
        Assert.That(again.Recording, Is.EqualTo(jobs[0].Recording));
        await Save(again);
        Assert.That(await store.PublishAsync(packed), Is.False, "made from a description that is gone");
        Assert.That(library.Count("SELECT (SELECT count(*) FROM sound_basis) + (SELECT count(*) FROM track_vec WHERE length(emb_f16) <> 800)"), Is.Zero, "nothing by halves");
        Assert.That(await store.CanFinishAsync("m"), Is.True);

        Assert.That(await store.PackAsync("m", default), Is.True);
        Assert.That(await store.CanFinishAsync("m"), Is.False);
        await Save(jobs[1000]);

        var vectors = (await store.ReadVectorsAsync("m")).Vectors;
        Assert.That(vectors, Has.Count.EqualTo(1001).And.All.Matches<KeyValuePair<long, float[]>>(v => v.Value.Length == 128));
        Assert.That(library.Count("SELECT max(length(emb_f16)) FROM track_vec"), Is.EqualTo(256));
        for (long other = 1; other <= 1000; other += 37)
            Assert.That(SoundMath.Cosine(vectors[1001], vectors[other]), Is.EqualTo(SoundMath.Cosine(Vector(1001), Vector(other))).Within(0.01), "the new vector among the packed ones");
        Assert.That(await store.PackAsync("m", default), Is.False, "once");
    }

    [Test]
    public async Task TheQueueOfTwentyThousandRecordingsAnswersAtOnce()
    {
        await using var library = await TempLibrary.CreateAsync();
        await library.Writer.ExecuteAsync(c => c.Execute("""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<20000)
            INSERT INTO recording(id,title) SELECT i,'r'||i FROM n;
            INSERT INTO track(id,recording_id,title_norm,added_at) SELECT id,id,title,1 FROM recording;
            INSERT INTO file(id,path,size,mtime,container,codec,tags_read_at) SELECT id,'/'||id||'.mp3',1,1,'mp3','mp3',1 FROM recording;
            INSERT INTO track_file(track_id,file_id,is_primary) SELECT id,id,1 FROM recording;
            UPDATE file_analysis SET state='done';
            INSERT INTO track_vec(recording_id,model,state,emb_f16,bpm) SELECT id,'m','done',zeroblob(256),120 FROM recording WHERE id<19990;
            """));
        var store = new SoundStore(library.Writer, library.Time, library.Events);
        await store.NextDueAsync("m");

        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.That(await store.NextDueAsync("m"), Is.Zero);
        var due = clock.Elapsed;
        Assert.That(await store.PendingAsync("m", 25), Has.Count.EqualTo(11));
        Assert.That(await store.ProgressAsync("m"), Is.EqualTo((19989L, 20000L)));

        TestContext.Out.WriteLine($"next due {due.TotalMilliseconds:0} ms, all {clock.Elapsed.TotalMilliseconds:0} ms");
        Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(3)));
    }

    [Test]
    public async Task TheSoundFollowsATrackWhoseRecordingIsIdentified()
    {
        await using var rig = await SoundRig.CreateAsync();
        var item = await rig.AddAsync(1, analyzed: true);
        await rig.Sound.RunAsync(default);

        await rig.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO recording(id,title,mbid) VALUES(900,'Song','d5d9c2c0-637a-4055-a07e-b6704fe9b51b');
            UPDATE track SET recording_id=900 WHERE id=@t;
            DELETE FROM recording WHERE NOT EXISTS (SELECT 1 FROM track WHERE recording_id=recording.id);
            """, ("@t", item.TrackId)));

        Assert.That((await rig.Store.ReadAsync(item.TrackId!.Value, rig.Spec.Id)).Bpm, Is.EqualTo(124));
        Assert.That(rig.Library.Count("SELECT count(*) FROM track_vec"), Is.EqualTo(1), "the row of the nameless recording is gone with it");
        Assert.That(await rig.Queue.NextDueAsync(AnalysisJobQueue.Sound), Is.Null, "nothing is heard twice");
    }

    private static async Task<SoundStore> DescribeAllAsync(TempLibrary library)
    {
        var store = new SoundStore(library.Writer, library.Time, library.Events);
        await library.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE file_analysis SET state='done';
            INSERT INTO sound_basis(model,dims,basis_f16,fitted_at) VALUES('other',1,x'003c',1)
            """));
        foreach (var job in await store.PendingAsync("test-1", 100))
        {
            await store.BeginAsync("test-1", job);
            await store.SaveAsync("test-1", job, SoundRig.Describe("5.mp3"));
        }
        return store;
    }

    [Test]
    public async Task TheSoundIsOnlyInTheEncryptedPart()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var library = fixture.Data.Library;
        await DescribeAllAsync(library);
        var work = fixture.Data.Directories.WorkDirectory;
        Directory.CreateDirectory(work);
        var (open, closed) = (Path.Combine(work, "open.db"), Path.Combine(work, "private.db"));

        PartBuilder.BuildDatabase(library.Database.Path, TableClass.Open, open);
        PartBuilder.BuildDatabase(library.Database.Path, TableClass.Private, closed);

        Assert.That((TableClasses.Classify("track_vec"), TableClasses.Classify("sound_basis")), Is.EqualTo(((TableClass?)TableClass.Private, (TableClass?)TableClass.Private)));
        Assert.That(BackupFixture.Count(open, "SELECT (SELECT count(*) FROM track_vec) + (SELECT count(*) FROM sound_basis)"), Is.Zero);
        Assert.That(File.ReadAllText(open, System.Text.Encoding.Latin1), Does.Not.Contain("Synth-pop"), "not in a free page either");
        Assert.That(BackupFixture.Count(closed, "SELECT count(*) FROM track_vec WHERE state='done' AND emb_f16 IS NOT NULL AND bpm=124"), Is.EqualTo(3));
        Assert.That(BackupFixture.Count(closed, "SELECT count(*) FROM sound_basis"), Is.EqualTo(1));
    }

    [Test]
    public async Task BothPartsBringTheSoundBackAndNothingIsHeardAgain()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var store = await DescribeAllAsync(fixture.Data.Library);
        await fixture.Service.RunNowAsync();
        var rig = RestoreRig.For(fixture);

        Assert.That((await rig.Builder.BuildAsync(rig.Latest(), null, includeHistory: false)).Status, Is.EqualTo(RestoreStatus.Ready));
        Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT count(*) FROM track_vec"), Is.Zero, "without the history there is no sound");
        Assert.That(await rig.Service.RestoreAsync(rig.Latest(), null, includeHistory: true), Is.EqualTo(RestoreStatus.Ready));

        Assert.That((await store.ReadVectorsAsync("test-1")).Vectors, Has.Count.EqualTo(3));
        Assert.That(await store.NextDueAsync("test-1"), Is.Null);
    }

    [Test]
    public async Task UpgradingThreeThousandRecordingsKeepsTheirMeasurementsAndPrioritizesUpcomingTracks()
    {
        var library = TempLibrary.CreateUnmigrated();
        var before = MigrationRunner.LoadEmbedded().TakeWhile(m => m.Name != "smooth_transitions");
        await library.Writer.MigrateAsync(new MigrationRunner(before));
        await UiCollection.Seed(library, 3000);
        await library.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE file_analysis SET state='done',analyzer_version=1,loudness_lufs=-9,priority=1,fingerprint='old';
            INSERT INTO track_vec(recording_id,model,state,bpm,emb_f16) SELECT id,'test-1','done',124,X'1234' FROM recording;
            INSERT INTO queue_entry(entry_id,seq,track_id,part,source_index) VALUES(1,0,1,'source',0);
            INSERT INTO generated_issue(id,generator,issue_date,visible_from,visible_utc,state,created_at)
                VALUES(1,'mix','today','today',@now+3600000,'ready',@now),(2,'mix','later','later',@now+86400001,'ready',@now);
            INSERT INTO generated_issue_item(issue_id,pos,track_id) VALUES(1,0,2),(2,0,3);
            """, ("@now", library.Time.GetUtcNow().ToUnixTimeMilliseconds())));
        await library.Writer.MigrateAsync(new MigrationRunner());
        Assert.That(library.Read(MigrationRunner.GetVersion), Is.EqualTo(new MigrationRunner().LatestVersion));
        Assert.That(library.Read(TableClasses.FindUnclassified), Is.Empty);
        Assert.That(TableClasses.Classify("track_transition"), Is.EqualTo(TableClass.Open));

        await using var rig = await SoundRig.CreateAsync(library: library);
        rig.Plain.Measure = _ => AnalysisWorkTests.Measure() with { Transition = new(9, true, 0.9, 2000, 55000, 50000) };
        Task<TimeSpan> Run() => rig.Queue.RunAsync(AnalysisJobQueue.Collection, Task.CompletedTask, Task.CompletedTask, default, default);
        Assert.That(await rig.Queue.NextDueAsync(AnalysisJobQueue.Imports), Is.Null);
        Assert.That(await rig.Queue.NextDueAsync(AnalysisJobQueue.Collection), Is.Zero);
        rig.Device.Charging = false;
        await Run();
        rig.Device.Charging = true;
        rig.Device.Hot = true;
        await Run();
        Assert.That(rig.Plain.TransitionCalls, Is.Empty);
        rig.Device.Hot = false;
        await Run();
        var files = rig.Plain.TransitionCalls;
        Assert.That(files, Has.Count.EqualTo(25));
        Assert.That(files.Take(4).Select(Path.GetFileName), Is.EqualTo(new[] { "song 000002.mp3", "song 000001.mp3", "song 003000.mp3", "song 002999.mp3" }));
        Assert.That(library.Count("SELECT count(*) FROM file_analysis WHERE state='done' AND transition_pending=1"), Is.EqualTo(2975));
        for (var i = 1; i < 120; i++) await Run();
        Assert.That(await rig.Queue.NextDueAsync(AnalysisJobQueue.Collection), Is.Null);
        Assert.That(files, Has.Count.EqualTo(3000).And.Unique);
        Assert.That(rig.Plain.Calls, Is.Empty);
        Assert.That(rig.Decoded, Is.Empty);
        Assert.That(rig.Opened, Is.Zero);
        Assert.That(library.Count("SELECT count(*) FROM file_analysis WHERE analyzer_version=3 AND loudness_lufs=-9 AND fingerprint='old'"), Is.EqualTo(3000));
        Assert.That(library.Count("SELECT count(*) FROM track_transition WHERE analyzer_version=3 AND audible_end_ms=55000"), Is.EqualTo(3000));
        Assert.That(library.Count("SELECT count(*) FROM track_vec WHERE stale=0 AND bpm=124 AND emb_f16=X'1234'"), Is.EqualTo(3000));
    }
}
