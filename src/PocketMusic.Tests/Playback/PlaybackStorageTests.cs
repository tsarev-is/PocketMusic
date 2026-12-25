using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Playback;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Playback;

public sealed class PlaybackStorageTests
{
    [Test]
    public async Task MigrationPreservesVersionOneCatalogueAndCreatesEmptyPlaybackState()
    {
        var path = Path.Combine(Path.GetTempPath(), $"pocketmusic-playback-{Guid.NewGuid():N}.db");
        var fixture = Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "db", "library-v1.db");
        File.Copy(fixture, path);
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        try
        {
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            var oldTracks = connection.Query("SELECT id, recording_id, release_id FROM track ORDER BY id",
                reader => (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64OrNull(2)));
            var oldPaths = connection.Query("SELECT id, path FROM file ORDER BY id",
                reader => (reader.GetInt64(0), reader.GetString(1)));
            Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(1));
            var runner = new MigrationRunner();
            await runner.ApplyAsync(connection, CancellationToken.None);
            await runner.ApplyAsync(connection, CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(runner.LatestVersion));
                Assert.That(connection.Query("SELECT id, recording_id, release_id FROM track ORDER BY id",
                    reader => (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64OrNull(2))), Is.EqualTo(oldTracks));
                Assert.That(connection.Query("SELECT id, path FROM file ORDER BY id",
                    reader => (reader.GetInt64(0), reader.GetString(1))), Is.EqualTo(oldPaths));
                Assert.That(connection.Scalar<long>("SELECT count(*) FROM playback_state"), Is.Zero);
                Assert.That(connection.Scalar<long>("SELECT count(*) FROM queue_entry"), Is.Zero);
                Assert.That(connection.Scalar<long>("SELECT count(*) FROM sqlite_schema WHERE name IN ('playlist', 'playlist_item')"),
                    Is.EqualTo(2));
                Assert.That(connection.Scalar<long>("PRAGMA foreign_key_check"), Is.Zero);
                Assert.That(connection.Query("PRAGMA table_info(playback_state)", reader => reader.GetString(1)),
                    Has.None.Contains("timer"));
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestCase(10, false)]
    [TestCase(10, true)]
    [TestCase(2, false)]
    [TestCase(19, false)]
    [TestCase(21, false)]
    public async Task UpgradePreviewReadsLastCommittedTrackWithoutMigrating(int version, bool interruptedRestore)
    {
        var folder = Directory.CreateTempSubdirectory("playback-upgrade-").FullName;
        try
        {
            var live = Path.Combine(folder, "library.db");
            var original = interruptedRestore ? Path.Combine(folder, Core.DataSafety.Restore.RestoreSwitcher.BeforeRestoreName) : live;
            var database = new LibraryDatabase(live);
            File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "db", "library-v1.db"), original);
            long track;
            string path;
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = original, Pooling = false }.ToString()))
            {
                connection.Open();
                await new MigrationRunner(MigrationRunner.LoadEmbedded().Where(m => m.Version <= version)).ApplyAsync(connection, default);
                track = connection.Scalar<long>("SELECT id FROM track ORDER BY id LIMIT 1");
                var file = connection.Scalar<long>("SELECT file_id FROM v_track_playable_file WHERE track_id=@track", ("@track", track));
                path = connection.Scalar<string>("SELECT path FROM file WHERE id=@file", ("@file", file))!;
                connection.Execute("""
                    UPDATE file SET container='webm',codec='opus',rg_track_gain=NULL,rg_track_peak=NULL,
                        rg_album_gain=-7.2,rg_album_peak=.9 WHERE id=@file;
                    INSERT INTO provenance(file_id,source,fetched_at) VALUES(@file,'download',0)
                    """, ("@file", file));
                if (version >= 21)
                    connection.Execute("""
                        UPDATE file_analysis SET state='done',rg_track_gain_calc=-3,true_peak=.5 WHERE file_id=@file
                        """, ("@file", file));
                connection.Execute("INSERT INTO queue_entry(entry_id,seq,track_id,part,source_index) VALUES (9,0,@id,'source',0)", ("@id", track));
                connection.Execute("""
                    INSERT INTO playback_state(id,current_entry_id,position_ms,shuffle,shuffle_seed,repeat_mode,updated_at)
                    VALUES (1,9,4532,0,0,0,0)
                    """);
            }
            if (interruptedRestore)
                File.WriteAllText(Path.Combine(folder, Core.DataSafety.Restore.RestoreSwitcher.StateFileName), "switching");
            var before = File.ReadAllBytes(original);
            await using var writer = new LibraryDbWriter(database, NullLogger<LibraryDbWriter>.Instance);
            var access = new FakeStorageAccess(folder) { AwaitingUpgradeGrant = true, HasCollectionAccess = false };
            var store = new PlaybackSnapshotStore(writer, TimeProvider.System, NullLogger<PlaybackSnapshotStore>.Instance, access);
            var snapshot = await store.ReadAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(snapshot.Queue.Current?.TrackId, Is.EqualTo(track));
            Assert.That(snapshot.PositionMs, Is.EqualTo(4532));
            var catalogue = new LibraryPlaybackCatalogue(database, access, null!, new Core.Platform.LocalFileSystem());
            var preview = catalogue.GetTracks([track])[track];
            Assert.That(preview.Path, Is.EqualTo(path));
            Assert.That(preview.IsDownloadedWebm, Is.True);
            Assert.That(preview.Gain, Is.EqualTo(version >= 21
                ? new ReplayGainTags(-3, .5, -7.2, .9)
                : new ReplayGainTags(null, null, -7.2, .9)));
            if (!interruptedRestore)
            {
                access.AwaitingUpgradeGrant = false;
                access.HasCollectionAccess = true;
                Assert.That(catalogue.GetTracks([track])[track], Is.EqualTo(preview));
            }
            Assert.That(writer.Ready.IsCompleted, Is.False);
            Assert.That(File.ReadAllBytes(original), Is.EqualTo(before));
            if (interruptedRestore) Assert.That(File.Exists(live), Is.False);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task FailedPausedSkipKeepsTickingUntilTheSelectionAndQueueAreSaved(bool editQueue)
    {
        await using var library = await TempLibrary.CreateAsync();
        var store = new PlaybackSnapshotStore(library.Writer, library.Time, NullLogger<PlaybackSnapshotStore>.Instance);
        var engine = new PlaybackCoordinator(new CoordinatorPlayback.FakePlayer(), new CoordinatorPlayback.FakeCatalogue(),
            null, store, library.Time, NullLogger<PlaybackCoordinator>.Instance);
        engine.PlayContext(new(new("album"), [1, 2, 3], 0), play: false);
        Assert.That(await engine.WaitForPendingWritesAsync(), Is.True);
        var write = editQueue ? "INSERT ON queue_entry" : "UPDATE ON playback_state";
        await library.Writer.ExecuteAsync(c => c.Execute($"""
            CREATE TRIGGER reject_checkpoint BEFORE {write}
            BEGIN SELECT RAISE(ABORT, 'Cannot save playback'); END
            """));

        if (editQueue)
            engine.Remove(engine.State.Queue.Entries[^1].EntryId);
        engine.Next();
        Assert.That(await engine.WaitForPendingWritesAsync(), Is.False);
        if (!editQueue)
            Assert.That((await store.ReadAsync()).Queue.Current?.TrackId, Is.EqualTo(1));
        Assert.That(engine.NeedsTick, Is.True);

        await library.Writer.ExecuteAsync(c => c.Execute("DROP TRIGGER reject_checkpoint"));
        library.Time.Advance(PlaybackTuning.PositionCheckpoint);
        engine.Tick();
        Assert.That(await engine.WaitForPendingWritesAsync(), Is.True);
        var saved = await store.ReadAsync();
        Assert.That(saved.Queue.Current?.TrackId, Is.EqualTo(2));
        Assert.That(saved.Queue.Entries, Is.EqualTo(engine.State.Queue.Entries));
        Assert.That(engine.NeedsTick, Is.False);
    }

    [Test]
    public async Task TwentyThousandEntriesAndPositionUpdatesRoundTripThroughSingleWriter()
    {
        await using var library = await TempLibrary.CreateAsync();
        var store = new PlaybackSnapshotStore(library.Writer, library.Time, NullLogger<PlaybackSnapshotStore>.Instance);
        Assert.That(await store.ReadAsync(), Is.EqualTo(PlaybackSnapshot.Empty));

        var tracks = Enumerable.Range(1, 19_997).Select(index => (long)index).ToArray();
        var source = new QueueSource("playlist", "18", "Evening");
        var queue = PlaybackQueue.Empty.Start(new(source, tracks, 8), new HashSet<long>(), false, 78);
        queue = queue.Insert([10, 10, 11], next: true, out _).SetShuffle(true, 56) with { Repeat = RepeatMode.All };
        await store.SaveAsync(new(queue, 120_000), writeQueue: true);
        var update = queue with { CurrentIndex = queue.CurrentIndex + 1 };
        await store.SaveAsync(new(update, 5000), writeQueue: false);

        var snapshot = await store.ReadAsync();
        Assert.Multiple(() =>
        {
            Assert.That(snapshot.Queue.Entries, Is.EqualTo(queue.Entries));
            Assert.That(snapshot.Queue.Current, Is.EqualTo(update.Current));
            Assert.That(snapshot.Queue.Shuffle, Is.True);
            Assert.That(snapshot.Queue.ShuffleSeed, Is.EqualTo(56));
            Assert.That(snapshot.Queue.Repeat, Is.EqualTo(RepeatMode.All));
            Assert.That(snapshot.Queue.Source, Is.EqualTo(source));
            Assert.That(snapshot.PositionMs, Is.EqualTo(5000));
        });
    }

    [Test]
    public async Task TheSectionAutoplayAndItsSwitchSurviveARestart()
    {
        await using var library = await TempLibrary.CreateAsync();
        var store = new PlaybackSnapshotStore(library.Writer, library.Time, NullLogger<PlaybackSnapshotStore>.Instance);
        var source = new QueueSource("album", "7", "Album");
        var queue = PlaybackQueue.Empty.Start(new(source, [1, 2]), new HashSet<long>(), false, 3) with { Autoplay = true };
        queue = queue.Refill(new QueueRefill(QueuePart.Autoplay, source, queue.Current!.EntryId, [new RefillTrack(5, new QueueOrigin("autoplay", ExposureId: 8, ListId: "a", ListRow: 1))], false),
            new HashSet<long>());
        await store.SaveAsync(new(queue, 0), writeQueue: true);

        var restored = (await store.ReadAsync()).Queue;
        Assert.That(restored.Autoplay, Is.True);
        Assert.That(restored.Entries, Is.EqualTo(queue.Entries));
        Assert.That(restored.Entries[^1].Part, Is.EqualTo(QueuePart.Autoplay));
    }

    [Test]
    public async Task AnEditOfAPausedQueueIsAUseOfIt_AndWhatTheAppDoesIsNot()
    {
        await using var library = await TempLibrary.CreateAsync();
        foreach (var name in new[] { "one", "two" })
            await library.IndexAsync(library.Lib(name + ".mp3"), new() { Title = name, Artists = ["Artist"] });
        var tracks = (await library.Queries.GetAllTracksAsync()).Select(track => track.Id).ToArray();
        var store = new PlaybackSnapshotStore(library.Writer, library.Time, NullLogger<PlaybackSnapshotStore>.Instance);
        var source = new QueueSource("album", "7", "Album");
        var queue = PlaybackQueue.Empty.Start(new(source, tracks), new HashSet<long>(), false, 3);
        async Task<bool> IsUsedAsync(PlaybackQueue next)
        {
            var before = library.Count("SELECT coalesce(max(updated_at), 0) FROM playback_state");
            library.Time.Advance(TimeSpan.FromSeconds(1));
            await store.SaveAsync(new(next, 5_000), writeQueue: true);
            return library.Count("SELECT updated_at FROM playback_state") != before;
        }

        Assert.That(await IsUsedAsync(queue), Is.True);
        Assert.That(await IsUsedAsync(queue), Is.False);
        var filled = queue with { Entries = queue.Entries.Add(new(9, tracks[0], QueuePart.Autoplay, 0)) };
        Assert.That(await IsUsedAsync(filled), Is.False);
        Assert.That(await IsUsedAsync(filled with { Repeat = RepeatMode.All }), Is.True);
        Assert.That(await IsUsedAsync(filled with { Repeat = RepeatMode.All, Entries = filled.Entries.RemoveAt(1) }), Is.True);
    }

    [TestCase(null)]
    [TestCase(99L)]
    public async Task MissingCurrentEntryRestoresAtFirstTrackWithZeroPosition(long? savedEntry)
    {
        await using var library = await TempLibrary.CreateAsync();
        var store = new PlaybackSnapshotStore(library.Writer, library.Time, NullLogger<PlaybackSnapshotStore>.Instance);
        var queue = PlaybackQueue.Empty.Start(new(new("album"), [1, 2], 1), new HashSet<long>(), false, 1);
        await store.SaveAsync(new(queue, 12345, Ended: true), writeQueue: true);
        await library.Writer.ExecuteAsync(connection => connection.Execute(
            "UPDATE playback_state SET current_entry_id = @entry", ("@entry", savedEntry)));

        var restored = await store.ReadAsync();
        Assert.That(restored.Queue.Current!.TrackId, Is.EqualTo(1));
        Assert.That(restored.PositionMs, Is.Zero);
        Assert.That(restored.Ended, Is.False);
        var inserted = restored.Queue.Insert([3], next: true, out _);
        Assert.That(inserted.Entries.Select(entry => entry.TrackId), Is.EqualTo(new long[] { 1, 3, 2 }));
    }

    [Test]
    public async Task PlaybackCatalogueReadsPublishedPathGainAndMetadataAndFiltersHidden()
    {
        await using var library = await TempLibrary.CreateAsync();
        var path = library.Lib("one.mp3");
        await library.IndexAsync(path, new()
        {
            Title = "One", Artists = ["Artist"], Album = "Album",
            RgTrackGain = -3, RgTrackPeak = .5, RgAlbumGain = -7.2, RgAlbumPeak = .9
        });
        var id = (await library.Queries.GetAllTracksAsync()).Single().Id;
        var catalogue = new LibraryPlaybackCatalogue(library.Database, library.Storage, library.Scanner, new Core.Platform.LocalFileSystem());
        var track = catalogue.GetTracks([id])[id];
        Assert.Multiple(() =>
        {
            Assert.That(track.Title, Is.EqualTo("One"));
            Assert.That(track.Path, Is.EqualTo(path));
            Assert.That(track.Artist, Is.EqualTo("Artist"));
            Assert.That(track.ReleaseId, Is.Not.Null);
            Assert.That(track.Album, Is.EqualTo("Album"));
            Assert.That(track.Gain, Is.EqualTo(new ReplayGainTags(-3, .5, -7.2, .9)));
            Assert.That(catalogue.ExcludedTracks(), Is.Empty);
        });
        await library.Commands.HideTracksAsync([id]);
        Assert.That(catalogue.ExcludedTracks(), Does.Contain(id));
    }

    [Test]
    public async Task TheOtherCopyOfATrackIsTheFirstOneThatOpens()
    {
        await using var library = await TempLibrary.CreateAsync();
        AudioFiles.Tagged(library.Lib("A", "song.mp3"), "Song", "Artist", "Album", trackNo: 1);
        AudioFiles.Tagged(library.Lib("B", "song.flac"), "Song", "Artist", "Album", trackNo: 1, basis: "plain.flac");
        await library.ScanAsync();
        var track = library.Count("SELECT DISTINCT track_id FROM track_file");
        var catalogue = new LibraryPlaybackCatalogue(library.Database, library.Storage, library.Scanner, new Core.Platform.LocalFileSystem());
        var main = catalogue.GetTracks([track])[track].Path!;
        var other = library.Read(c => c.Scalar<string>("SELECT path FROM file WHERE path <> @p", ("@p", main)))!;

        File.Delete(main);
        var copy = catalogue.FindOtherCopy(track);
        File.Delete(other);
        var none = catalogue.FindOtherCopy(track);

        Assert.Multiple(() =>
        {
            Assert.That(copy?.Path, Is.EqualTo(other));
            Assert.That(copy?.Title, Is.EqualTo("Song"));
            Assert.That(none, Is.Null);
        });
    }

    [Test]
    public async Task TheCopiesOfAListAreGroupedByTrack()
    {
        await using var library = await TempLibrary.CreateAsync();
        AudioFiles.Tagged(library.Lib("A", "song.mp3"), "Song", "Artist", "Album", trackNo: 1);
        AudioFiles.Tagged(library.Lib("B", "song.flac"), "Song", "Artist", "Album", trackNo: 1, basis: "plain.flac");
        AudioFiles.Tagged(library.Lib("A", "next.mp3"), "Next", "Artist", "Album", trackNo: 2);
        await library.ScanAsync();
        var catalogue = new LibraryPlaybackCatalogue(library.Database, library.Storage, library.Scanner, new Core.Platform.LocalFileSystem());
        var tracks = library.Read(c => c.Query("SELECT id FROM track", r => r.GetInt64(0)));

        var copies = catalogue.CopiesOf(tracks);

        Assert.That(tracks.Select(id => copies[id].Count()), Is.EquivalentTo(new[] { 2, 1 }));
        Assert.That(copies.SelectMany(group => group), Is.EquivalentTo(new[] { library.Lib("A", "song.mp3"), library.Lib("B", "song.flac"), library.Lib("A", "next.mp3") }));
    }
}
