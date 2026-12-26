using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.Core.Sources;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.DataSafety;

internal sealed class RecordingParticipant(string name, List<string> log) : IRestoreParticipant
{
    public Task BeforeSwitchAsync()
    {
        log.Add("before " + name);
        return Task.CompletedTask;
    }

    public Task AfterSwitchAsync(bool switched)
    {
        log.Add("after " + name + " " + switched);
        return Task.CompletedTask;
    }
}

internal sealed class IoFailureAt(string step) : ICrashPoint
{
    public void Reach(string reached)
    {
        if (reached == step)
        {
            throw new IOException("disk error at " + step);
        }
    }
}

/// <summary>
/// The restore objects wired over a <see cref="BackupFixture"/>.
/// </summary>
internal sealed class RestoreRig
{
    private RestoreRig(BackupFixture fixture, ICrashPoint crash, IReadOnlyList<Migration>? migrations, IRestoreParticipant? last)
    {
        Fixture = fixture;
        var files = fixture.Data.Files;
        var runner = new MigrationRunner(migrations ?? TestSchema.Migrations());
        var binder = new FileBinder(files);
        Builder = new RestoreBuilder(
            fixture.Data.Library.Database, runner, fixture.Data.Directories, fixture.Data.Library.Storage, fixture.Keys, binder,
            fixture.Data.Library.Time, NullLogger<RestoreBuilder>.Instance, new Core.Platform.LocalFileSystem());
        Switcher = new RestoreSwitcher(
            fixture.Data.Library.Writer, fixture.Data.Directories, fixture.Keys,
            [new RecordingParticipant("one", Log), new RecordingParticipant("two", Log), .. last is null ? [] : new[] { last }], crash, NullLogger<RestoreSwitcher>.Instance);
        Service = new RestoreService(
            fixture.Catalog, Builder, Switcher, fixture.Data.Library.Storage, fixture.Data.Directories, files, fixture.Data.Library.Database);
    }

    public BackupFixture Fixture { get; }

    public RestoreBuilder Builder { get; }

    public RestoreSwitcher Switcher { get; }

    public RestoreService Service { get; }

    public List<string> Log { get; } = [];

    public static RestoreRig For(BackupFixture fixture, ICrashPoint? crash = null, IReadOnlyList<Migration>? migrations = null, IRestoreParticipant? last = null)
    {
        return new RestoreRig(fixture, crash ?? new NoCrashPoint(), migrations, last);
    }

    public SnapshotEntry Latest()
    {
        return SnapshotCatalog.Preferred(Fixture.Catalog.Scan(Fixture.BackupDirectory))!;
    }

    public string LibraryDb => Fixture.Data.Library.Database.Path;

    public string RestoreDb => Builder.RestorePath;

    public string DatabaseFolder => Fixture.Data.Directories.DatabaseDirectory;
}

public sealed class RestoreBuildTests
{
    private const string Password = "correct horse";

    [Test]
    public async Task Preview_ShowsHeaderCountsAndHowManyFilesAreOnThePhone()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        var rig = RestoreRig.For(fixture);
        File.Delete(fixture.Data.LibraryFiles()[0]);

        var preview = await rig.Service.PreviewAsync(rig.Latest());

        Assert.Multiple(() =>
        {
            Assert.That(preview.Tracks, Is.EqualTo(3));
            Assert.That(preview.Playlists, Is.EqualTo(1));
            Assert.That(preview.Files, Is.EqualTo(3));
            Assert.That(preview.FoundOnDisk, Is.EqualTo(2));
            Assert.That(preview.HasPrivatePart, Is.True);
            Assert.That(preview.OpenPartOnly, Is.False);
            Assert.That(preview.ReplacesLibrary, Is.True);
            Assert.That(preview.CreatedAt, Is.EqualTo(fixture.Data.Library.Time.GetUtcNow()));
            Assert.That(File.Exists(rig.RestoreDb), Is.False);
        });
    }

    [Test]
    public async Task Preview_OfAnOpenPartAlone_SaysHistoryIsNotRestoredAndAnEmptyLibraryIsNotReplaced()
    {
        await using var fixture = await BackupFixture.CreateAsync(password: false);
        await fixture.Service.RunNowAsync();
        await fixture.Data.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM track_file; DELETE FROM track"));
        var rig = RestoreRig.For(fixture);

        var preview = await rig.Service.PreviewAsync(rig.Latest());

        Assert.Multiple(() =>
        {
            Assert.That(preview.HasPrivatePart, Is.False);
            Assert.That(preview.OpenPartOnly, Is.True);
            Assert.That(preview.ReplacesLibrary, Is.False);
        });
    }

    [Test]
    public async Task Build_WithThePasswordGivesTheLibraryWithHistoryAndResumePositions()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        var rig = RestoreRig.For(fixture);

        var build = await rig.Builder.BuildAsync(rig.Latest(), Password, includeHistory: true);

        Assert.That(build.Status, Is.EqualTo(RestoreStatus.Ready));
        Assert.Multiple(() =>
        {
            Assert.That(build.HistoryRestored, Is.True);
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT COUNT(*) FROM track"), Is.EqualTo(3));
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT COUNT(*) FROM play_event"), Is.EqualTo(2));
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT COUNT(*) FROM search_history"), Is.EqualTo(1));
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT COUNT(*) FROM resume_point"), Is.EqualTo(1));
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT COUNT(*) FROM playlist"), Is.EqualTo(1));
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT COUNT(*) FROM app_state WHERE key = 'first_run.restore_done'"), Is.EqualTo(1));
            Assert.That(Directory.GetFiles(fixture.Data.Directories.WorkDirectory), Is.Empty, "no decrypted copy is left");
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Build_TheTracksOfTheNetworkComeBackOnlyWithTheHistory(bool history)
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Data.Library.Writer.ExecuteAsync(c =>
        {
            foreach (var title in new[] { "Liked", "Refused" })
            {
                NetworkTrackTable.Add(c, new PoolTrack(new RawResult(RawKind.Track, "YouTubeMusic", title, title, ["Band"], null, 200_000, 1), title, "Band", "original", []),
                    NetworkTrackTable.ArtistNum(c, "Band", null), 1);
            }

            c.Execute("INSERT INTO feedback (target_type, target_id, kind, created_at_utc, surface) VALUES ('recording', -1, 'like', 5, 'radio'), ('recording', -2, 'never', 6, 'radio')");
        });
        await fixture.Service.RunNowAsync();
        var rig = RestoreRig.For(fixture);

        var build = await rig.Builder.BuildAsync(rig.Latest(), Password, includeHistory: history);

        Assert.That(build.Status, Is.EqualTo(RestoreStatus.Ready));
        var rows = history ? 1 : 0;
        Assert.Multiple(() =>
        {
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT COUNT(*) FROM network_track"), Is.EqualTo(2 * rows), "they follow from the taste");
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT COUNT(*) FROM feedback WHERE target_id = -1 AND kind = 'like' AND created_at_utc = 5"), Is.EqualTo(rows));
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT COUNT(*) FROM feedback WHERE target_id = -2 AND kind = 'never'"), Is.EqualTo(rows));
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT COUNT(*) FROM network_track WHERE refused = 1 AND pooled = 0"), Is.EqualTo(rows));
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT COUNT(*) FROM feedback WHERE target_id > 0"), Is.EqualTo(1), "the ♥ of the collection is in the open part");
        });
    }

    [Test]
    public async Task Build_WithThePhoneKeyNeedsNoPassword()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        var rig = RestoreRig.For(fixture);

        var build = await rig.Builder.BuildAsync(rig.Latest(), password: null, includeHistory: true);

        Assert.That(build.Status, Is.EqualTo(RestoreStatus.Ready));
        Assert.That(build.HistoryRestored, Is.True);
    }

    [Test]
    public async Task Build_WrongPasswordCreatesNothingAndChangesNothing()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        var rig = RestoreRig.For(fixture);
        var before = File.GetLastWriteTimeUtc(rig.LibraryDb);
        var tracks = fixture.Data.TrackCount();

        var build = await rig.Builder.BuildAsync(rig.Latest(), "not the password", includeHistory: true);

        Assert.Multiple(() =>
        {
            Assert.That(build.Status, Is.EqualTo(RestoreStatus.WrongPassword));
            Assert.That(File.Exists(rig.RestoreDb), Is.False);
            Assert.That(fixture.Data.TrackCount(), Is.EqualTo(tracks));
            Assert.That(File.GetLastWriteTimeUtc(rig.LibraryDb), Is.EqualTo(before));
        });
    }

    [Test]
    public async Task FirstLoadAfterOpenRestoreUsesHeartsAndPlaylistNeighbours()
    {
        await using var fixture = await BackupFixture.CreateAsync(password: false);
        var library = fixture.Data.Library;
        var artist = await library.Writer.ExecuteAsync(c =>
        {
            var other = c.Insert("INSERT INTO artist (name, name_norm, sort_name) VALUES ('Other', 'other', 'Other')");
            c.Execute("UPDATE recording_artist SET artist_id = @id WHERE recording_id = (SELECT recording_id FROM track WHERE id = 3)", ("@id", other));
            c.Execute("INSERT INTO playlist_item (playlist_id, pos, track_id) VALUES (1, 2, 2)");
            return other;
        });
        await fixture.Service.RunNowAsync();
        var rig = RestoreRig.For(fixture);
        Assert.That(await rig.Service.RestoreAsync(rig.Latest(), null, includeHistory: false), Is.EqualTo(RestoreStatus.Ready));

        var store = new AffinityStore(library.Writer, library.Time, NullLogger<AffinityStore>.Instance);
        var graph = new ArtistGraphStore(library.Writer, new ExternalServices(new HookedSettings(), library.Writer), library.Time);
        var recording = await library.Database.ReadAsync(c => c.Scalar<long>("SELECT recording_id FROM track WHERE id = 1"));
        var first = (await store.LoadAsync()).Track(recording, []);
        var neighbours = await graph.SimilarAsync(artist);

        await store.RebuildAsync();
        await graph.RebuildLocalAsync();
        var rebuilt = (await store.LoadAsync()).Track(recording, []);
        var expected = await graph.SimilarAsync(artist);
        Assert.That(rebuilt.Value, Is.GreaterThan(0.7));
        Assert.That(expected, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(first, Is.EqualTo(rebuilt));
            Assert.That(neighbours, Is.EqualTo(expected));
        });
    }

    [Test]
    public async Task Build_WithoutHistoryReadsOnlyTheOpenPart()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        var rig = RestoreRig.For(fixture);

        var build = await rig.Builder.BuildAsync(rig.Latest(), "not even asked", includeHistory: false);

        Assert.Multiple(() =>
        {
            Assert.That(build.Status, Is.EqualTo(RestoreStatus.Ready), "the password is not needed without history");
            Assert.That(build.HistoryRestored, Is.False);
            Assert.That(build.DataKey, Is.Null);
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT COUNT(*) FROM track"), Is.EqualTo(3));
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT COUNT(*) FROM play_event"), Is.Zero);
        });
    }

    [Test]
    public async Task Build_AnOldSchemaIsMigratedToTheCurrentOne()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        var current = TestSchema.Migrations().ToList();
        current.Add(new Migration(current.Max(m => m.Version) + 1, "later", "ALTER TABLE playlist ADD COLUMN note TEXT;"));
        var rig = RestoreRig.For(fixture, migrations: current);

        var build = await rig.Builder.BuildAsync(rig.Latest(), Password, includeHistory: true);

        Assert.Multiple(() =>
        {
            Assert.That(build.Status, Is.EqualTo(RestoreStatus.Ready));
            Assert.That(BackupFixture.Count(rig.RestoreDb, "PRAGMA user_version"), Is.EqualTo(current.Max(m => m.Version)));
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT COUNT(*) FROM pragma_table_info('playlist') WHERE name = 'note'"), Is.EqualTo(1));
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT COUNT(*) FROM track"), Is.EqualTo(3));
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT COUNT(*) FROM play_event"), Is.EqualTo(2));
        });
    }

    [Test]
    public async Task Build_ACopyOfANewerSchemaIsRefusedWithoutAnyFile()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        var rig = RestoreRig.For(fixture, migrations: MigrationRunner.LoadEmbedded());

        var build = await rig.Builder.BuildAsync(rig.Latest(), Password, includeHistory: true);

        Assert.Multiple(() =>
        {
            Assert.That(build.Status, Is.EqualTo(RestoreStatus.NewerVersion));
            Assert.That(File.Exists(rig.RestoreDb), Is.False);
        });
    }

    [Test]
    public async Task Build_ADamagedOpenPartIsCorruptAndLeavesNoFile()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        var rig = RestoreRig.For(fixture);
        var entry = rig.Latest();
        var bytes = File.ReadAllBytes(entry.Open!.Path);
        bytes[^4] ^= 0xFF;
        File.WriteAllBytes(entry.Open.Path, bytes);

        var damaged = fixture.Catalog.Scan(fixture.BackupDirectory).Single();
        var build = await rig.Builder.BuildAsync(damaged, Password, includeHistory: true);

        Assert.Multiple(() =>
        {
            Assert.That(build.Status, Is.EqualTo(RestoreStatus.Corrupt));
            Assert.That(File.Exists(rig.RestoreDb), Is.False);
        });
    }

    [Test]
    public async Task Build_KeepsThePhoneState_FirstRunFlagsUnfinishedPublicationsAndStatuses()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        await fixture.Data.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO app_state (key, value) VALUES ('first_run.access_done', '1') ON CONFLICT (key) DO UPDATE SET value = '1'");
            c.Execute("INSERT INTO publish_job (kind, source_path, source_sha256, source_size, staging, remove_source_after_publish, target_path, state, created_at, updated_at) VALUES ('share', '/s/a.mp3', 'abc', 1, 1, 0, '/t/a.mp3', 'copied', 1, 1)");
        });
        var rig = RestoreRig.For(fixture);

        await rig.Builder.BuildAsync(rig.Latest(), Password, includeHistory: true);

        // The phone's state is carried over by the switcher, once the old database is quiet.
        RestoreBuilder.CarryOverPhoneState(rig.RestoreDb, rig.LibraryDb);

        Assert.Multiple(() =>
        {
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT COUNT(*) FROM app_state WHERE key = 'first_run.access_done'"), Is.EqualTo(1));
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT COUNT(*) FROM publish_job WHERE state = 'copied'"), Is.EqualTo(1));
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT COUNT(*) FROM backup_status"), Is.EqualTo(2));
        });
    }

    [Test]
    public async Task Build_KeepsTheImportQueue_WithoutTheSessionAndTheTrackLinks()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        await fixture.Data.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO import_batch (id, origin, created_at, total, session) VALUES (1, 'share', 1, 1, 'old-process')");
            c.Execute("INSERT INTO import_item (batch_id, display_name, source_ref, staging_path, kind, state, track_id, created_at) VALUES (1, 'a.mp3', 'content://a', '/s/a.mp3', 'audio', 'staged', 5, 1)");
        });
        var rig = RestoreRig.For(fixture);

        await rig.Builder.BuildAsync(rig.Latest(), Password, includeHistory: true);
        RestoreBuilder.CarryOverPhoneState(rig.RestoreDb, rig.LibraryDb);

        Assert.Multiple(() =>
        {
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT COUNT(*) FROM import_item WHERE state = 'staged' AND staging_path = '/s/a.mp3'"), Is.EqualTo(1));
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT COUNT(*) FROM import_item WHERE track_id IS NOT NULL"), Is.Zero, "the tracks of the old database are not the new ones");
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT COUNT(*) FROM import_batch WHERE session IS NULL"), Is.EqualTo(1), "the batch counts as left by another process");
        });
    }

    [Test]
    public async Task Binding_AMovedFileKeepsItsTrackAMissingOneIsMarkedAndAnExtraFileIsLeftToTheScanner()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        var rig = RestoreRig.For(fixture);
        var files = fixture.Data.LibraryFiles();
        var moved = files[0];
        var movedTrack = fixture.Data.Library.Count($"SELECT track_id FROM track_file tf JOIN file f ON f.id = tf.file_id WHERE f.path = '{moved.Replace("'", "''")}'");
        var target = Path.Combine(fixture.Data.Library.LibraryRoot, "Elsewhere", "renamed.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Move(moved, target);
        File.Delete(files[1]);
        var extra = Path.Combine(fixture.Data.Library.LibraryRoot, "Extra", "new.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(extra)!);
        File.Copy(target, extra);
        File.WriteAllBytes(extra, File.ReadAllBytes(target).Concat(new byte[] { 0 }).ToArray());

        var build = await rig.Builder.BuildAsync(rig.Latest(), Password, includeHistory: true);

        Assert.Multiple(() =>
        {
            Assert.That(build.Binding, Is.EqualTo(new BindResult(Kept: 1, Moved: 1, Missing: 1)));
            Assert.That(BackupFixture.Count(rig.RestoreDb, $"SELECT track_id FROM track_file tf JOIN file f ON f.id = tf.file_id WHERE f.path = '{target.Replace("'", "''")}'"), Is.EqualTo(movedTrack), "the moved file keeps its track");
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT COUNT(*) FROM file WHERE publish_state = 'missing' AND missing_since IS NOT NULL"), Is.EqualTo(1));
            Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT COUNT(*) FROM file"), Is.EqualTo(3), "an unknown file has no row yet");
            Assert.That(BackupFixture.Count(rig.RestoreDb, $"SELECT COUNT(*) FROM file WHERE path = '{extra.Replace("'", "''")}'"), Is.Zero);
        });
    }

    [Test]
    public async Task Probe_OffersTheNewestGoodPair()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var probe = new BackupProbe(fixture.Catalog, fixture.Data.Library.Storage);
        Assert.That(probe.Latest(), Is.Null);

        var result = await fixture.Service.RunNowAsync();
        var offer = probe.Latest();

        Assert.Multiple(() =>
        {
            Assert.That(offer, Is.Not.Null);
            Assert.That(offer!.Snapshot.Id, Is.EqualTo(result.SnapshotId));
            Assert.That(offer.Tracks, Is.EqualTo(3));
        });

        fixture.Data.Library.Storage.HasCollectionAccess = false;
        Assert.That(probe.Latest(), Is.Null, "nothing is offered without access to the files");
    }
}

[Category("Smoke")]
public sealed class RestoreSwitchTests
{
    private const string Password = "correct horse";

    [Test]
    public async Task Restore_WhatTheOwnerDecidedAboutNamesCoversAndAlbumsStillHolds()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 5, password: false);
        await fixture.Data.Library.Writer.ExecuteAsync(c =>
        {
            var files = c.Query("SELECT id FROM file ORDER BY id", r => r.GetInt64(0));
            var release = c.Scalar<long>("SELECT min(id) FROM release");
            c.Execute("INSERT INTO owner_edit (file_id, revision, updated_at, cover) VALUES (@f, 3, 1, 1)", ("@f", files[0]));
            // That file is an album of its own, with an edition and a poor cover.
            var edited = c.Insert(
                "INSERT INTO release (title, title_norm, album_artist_id, created_at) SELECT 'Edited', 'edited', album_artist_id, 1 FROM release WHERE id = @r", ("@r", release));
            c.Execute("UPDATE track SET release_id = @r WHERE id = (SELECT track_id FROM track_file WHERE file_id = @f)", ("@r", edited), ("@f", files[0]));
            var poor = c.Insert("INSERT INTO artwork (sha256, source_kind, source_path, mime, width, height) VALUES ('poor', 'folder', '/poor.jpg', 'image/jpeg', 100, 100)");
            c.Execute("UPDATE release SET mbid = 'edition', artwork_id = @a WHERE id = @r", ("@a", poor), ("@r", edited));
            c.Execute("INSERT INTO tidy_name (file_id, state, undo_tags, created_at, updated_at) VALUES (@f, 'kept', '{\"title\":\"secret\"}', 1, 1)", ("@f", files[1]));
            c.Execute("INSERT INTO tidy_name (file_id, state, undo_pending, undo_tags, created_at, updated_at) VALUES (@f, 'fixed', 1, '{}', 1, 1)", ("@f", files[2]));
            c.Execute("INSERT INTO tidy_name (file_id, state, undo_tags, created_at, updated_at) VALUES (@f, 'fixed', '{}', 1, 1)", ("@f", files[3]));
            c.Execute("INSERT INTO tidy_cover (release_id, state, reason, created_at, updated_at) VALUES (@r, 'undone', 'small', 1, 1)", ("@r", release));
            foreach (var (id, decision, file) in new[] { (7, "undone", files[3]), (8, null, files[4]) })
            {
                c.Execute("INSERT INTO album_change (id, kind, state, decision, cohort, created_at, updated_at) VALUES (@id, 'regroup', 'done', @d, 'folder:/storage/x', 1, 1)",
                    ("@id", id), ("@d", decision));
                c.Execute("INSERT INTO album_change_member (change_id, file_id, edit, undo, old_path, new_path) VALUES (@id, @f, '{\"album\":\"A\"}', '{}', '/a', '/b')", ("@id", id), ("@f", file));
            }
        });
        await fixture.Service.RunNowAsync();
        var rig = RestoreRig.For(fixture);
        bool[] Decided() => [.. fixture.Data.Library.Read(c => c.Query("SELECT id FROM file ORDER BY id", r => r.GetInt64(0))
            .Select(f => Core.Metadata.Enrichment.AlbumChangeRules.IsDecided(c, f)).ToList())];
        var before = Decided();
        Assert.That(before, Is.EqualTo(new[] { true, true, true, true, false }));
        await fixture.Data.Library.Writer.ExecuteAsync(c => c.Execute(
            "DELETE FROM owner_edit; DELETE FROM tidy_name; DELETE FROM tidy_cover; DELETE FROM album_change_member; DELETE FROM album_change;"));

        Assert.That(await rig.Service.RestoreAsync(rig.Latest(), password: null, includeHistory: false), Is.EqualTo(RestoreStatus.Ready));

        var library = fixture.Data.Library;
        Assert.Multiple(() =>
        {
            Assert.That(Decided(), Is.EqualTo(before));
            Assert.That(library.Read(c => c.Query("SELECT state || undo_pending || coalesce(undo_tags, '-') FROM tidy_name ORDER BY file_id", r => r.GetString(0))),
                Is.EqualTo(new[] { "kept0-", "undone0-" }), "the fixes and what their undo needs belong to the phone that made them");
            Assert.That(library.Count("SELECT revision FROM owner_edit"), Is.EqualTo(3));
            Assert.That(library.Count("SELECT cover FROM owner_edit"), Is.EqualTo(1), "the cover is the choice of the owner");
            Assert.That(library.Count("SELECT count(*) FROM release WHERE mbid = 'edition'"), Is.EqualTo(1));
            Assert.That(library.Read(c => Core.Library.Health.TidyCovers.Candidates(c)), Is.Empty);
            Assert.That(library.Count("SELECT count(*) FROM tidy_cover WHERE state = 'undone' AND change_id IS NULL"), Is.EqualTo(1));
            Assert.That(library.Read(c => c.Query("SELECT g.id || coalesce(g.cohort, '-') || m.edit || coalesce(m.undo, '-') FROM album_change g JOIN album_change_member m ON m.change_id = g.id",
                r => r.GetString(0))), Is.EqualTo(new[] { "7-{}-" }));
        });
    }

    [TestCase(true)]
    [TestCase(false, Description = "the picture was gone when the backup was made")]
    public async Task Restore_AnEditThatWaitsForItsFileIsWrittenAfterIt(bool picture)
    {
        await using var fixture = await BackupFixture.CreateAsync(password: false);
        var library = fixture.Data.Library;
        await using var metadata = Metadata.MetadataRig.Over(library);
        var covers = Path.Combine(fixture.Data.Directories.NoBackupDirectory, "owner-covers");
        var editor = new Core.Metadata.Enrichment.OwnerTagEditor(library.Writer, metadata.Rewriter, library.Tags, metadata.Files, library.Storage, covers,
            library.Time, library.Log.For<Core.Metadata.Enrichment.OwnerTagEditor>());
        var release = library.Count("SELECT release_id FROM track WHERE id = 1");
        var form = (await editor.ReadAsync(1))!.Tags;
        var cover = Core.Metadata.Enrichment.OwnerTagEditor.PrepareCover(File.ReadAllBytes(Library.AudioFiles.Fixture("cover-blue.png")))!;
        library.Storage.HasCollectionAccess = false;
        Assert.That((await editor.SaveAlbumAsync(release, form with { Album = "Названный" }, form, cover)).Result,
            Is.EqualTo(Core.Metadata.Enrichment.OwnerTagResult.WaitingAccess));
        library.Storage.HasCollectionAccess = true;
        List<string?> Sources() => library.Read(c => c.Query("SELECT edit_source FROM owner_edit WHERE edit_tags IS NOT NULL ORDER BY file_id", r => r.GetStringOrNull(0)).ToList());
        var sources = Sources();
        Assert.That(sources, Has.Count.EqualTo(3).And.All.Length.EqualTo(64));
        if (!picture)
        {
            Directory.Delete(covers, recursive: true);
        }

        await fixture.Service.RunNowAsync();

        // The phone loses its own records and pictures.
        await library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM owner_edit; DELETE FROM enrichment_item;"));
        if (picture)
        {
            Directory.Delete(covers, recursive: true);
        }

        var rig = RestoreRig.For(fixture);
        Assert.That(await rig.Service.RestoreAsync(rig.Latest(), password: null, includeHistory: false), Is.EqualTo(RestoreStatus.Ready));

        Assert.Multiple(() =>
        {
            Assert.That(Sources(), Is.EqualTo(sources), "each edit is still for the bytes it was made for");
            Assert.That(library.Read(c => c.Query("SELECT write_source FROM enrichment_item WHERE write_state = 'pending' ORDER BY file_id", r => r.GetStringOrNull(0))),
                Is.EqualTo(sources));
            Assert.That(library.Count("SELECT count(*) FROM sqlite_master WHERE name = 'owner_edit_asset'"), Is.Zero, "the pictures do not stay in the library");
            Assert.That(Directory.Exists(covers) ? Directory.GetFiles(covers) : [], Has.Length.EqualTo(picture ? 1 : 0));
        });

        await metadata.Rewriter.RunWaitingAsync(CancellationToken.None);

        var files = library.Read(c => c.Query("SELECT path FROM file ORDER BY id", r => r.GetString(0)));
        var tags = files.Select(path => library.Tags.Read(path, library.Tags.Sniff(path))).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(tags.Select(t => t.Album), Is.All.EqualTo("Названный"));
            Assert.That(tags.Select(t => t.Artwork?.Sha256), Is.All.EqualTo(picture ? Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(cover)) : null));
            Assert.That(library.Count("SELECT count(*) FROM owner_edit WHERE edit_tags IS NOT NULL"), Is.Zero);
        });
    }

    [Test]
    public async Task Restore_OpenV10SnapshotMigratesBeforeTheSwitchAndKeepsTheLibrary()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 0, password: false);
        var work = fixture.Data.Directories.WorkDirectory;
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(fixture.BackupDirectory);
        var m1 = new LibraryDatabase(Path.Combine(work, "m1.db"));
        var migrations = MigrationRunner.LoadEmbedded().Where(migration => migration.Version <= 12).ToArray();
        using (var connection = m1.OpenWriteConnection())
        {
            await new MigrationRunner(migrations.Where(migration => migration.Version <= 10)).ApplyAsync(connection, CancellationToken.None);
            connection.Execute("""
                INSERT INTO recording (id, title) VALUES (1, 'Кукушка');
                INSERT INTO track (id, recording_id, title_norm, added_at) VALUES (1, 1, 'кукушка', 42);
                INSERT INTO playlist (id, name, kind) VALUES (1, 'Дорога', 'manual');
                INSERT INTO playlist_item (playlist_id, pos, track_id) VALUES (1, 0, 1);
                """);
        }
        var openDb = Path.Combine(work, "m1-open.db");
        var counts = PartBuilder.BuildDatabase(m1.Path, TableClass.Open, openDb);
        var snapshot = Path.Combine(fixture.BackupDirectory, "library-2026-03-01.pmbak");
        PartBuilder.WriteOpenPart(openDb, snapshot, "m1", fixture.Data.Library.Time.GetUtcNow(), counts, privateExpected: false, work, new Core.Platform.LocalFileSystem());
        var rig = RestoreRig.For(fixture, migrations: migrations);
        Assert.That(rig.Latest().Open!.Header!.UserVersion, Is.EqualTo(10));

        var status = await rig.Service.RestoreAsync(rig.Latest(), password: null, includeHistory: false);

        Assert.Multiple(() =>
        {
            Assert.That(status, Is.EqualTo(RestoreStatus.Ready));
            Assert.That(BackupFixture.Count(rig.LibraryDb, "PRAGMA user_version"), Is.EqualTo(12));
            Assert.That(BackupFixture.Text(rig.LibraryDb, "SELECT title FROM recording"), Is.EqualTo("Кукушка"));
            Assert.That(BackupFixture.Count(rig.LibraryDb, "SELECT track_id FROM playlist_item WHERE playlist_id = 1"), Is.EqualTo(1));
            Assert.That(BackupFixture.Count(rig.LibraryDb, "SELECT COUNT(*) FROM outbound_log"), Is.Zero);
            Assert.That(BackupFixture.Count(rig.LibraryDb, "SELECT COUNT(*) FROM source_account"), Is.Zero);
        });
    }

    [Test]
    public async Task Restore_KeepsTheLocalOutboundJournalAndItsInFlightRun()
    {
        await using var fixture = await BackupFixture.CreateAsync(password: false);
        var library = fixture.Data.Library;
        var journal = new OutboundJournal(library.Writer, library.Time);
        var search = new OutboundIntent(OutboundOperation.SourceSearch);
        var first = await journal.BeginAsync(search, OutboundProvider.YouTubeMusic, false, default);
        await journal.SucceedAsync(first);
        await fixture.Service.RunNowAsync();
        var second = await journal.BeginAsync(search, OutboundProvider.YouTubeMusic, false, default);
        var before = await journal.ReadAsync();
        var rig = RestoreRig.For(fixture);

        Assert.That(await rig.Service.RestoreAsync(rig.Latest(), password: null, includeHistory: false), Is.EqualTo(RestoreStatus.Ready));
        Assert.That(await journal.ReadAsync(), Is.EqualTo(before));
        Assert.That(BackupFixture.Count(rig.LibraryDb, "SELECT attempts FROM outbound_log"), Is.EqualTo(2));
        await journal.SucceedAsync(second);
        Assert.That((await journal.ReadAsync()).Single().Ok, Is.True);
    }

    [Test]
    public async Task Restore_KeepsLocalCredentialsAndMarksSnapshotOnlyAccountsAsNeedingSignIn()
    {
        await using var fixture = await BackupFixture.CreateAsync(password: false);
        var library = fixture.Data.Library;
        await library.Writer.ExecuteAsync(connection => connection.Execute("""
            INSERT INTO source_account (source, secret_ref) VALUES ('local', 'original-reference'), ('snapshot-only', 'old-device')
            """));
        await fixture.Service.RunNowAsync();
        var store = new SecretStore(Path.Combine(library.Root, "secrets.bin"), new FakeDeviceKeyWrapper(), NullLogger<SecretStore>.Instance);
        var reference = store.Save("current credential");
        await library.Writer.ExecuteAsync(connection => connection.Execute("""
            DELETE FROM source_account WHERE source = 'snapshot-only';
            UPDATE source_account SET secret_ref = @ref, settings_json = '{"enabled":true}' WHERE source = 'local';
            INSERT INTO source_account (source) VALUES ('local-only');
            """, ("@ref", reference)));
        var rig = RestoreRig.For(fixture);

        Assert.That(await rig.Service.RestoreAsync(rig.Latest(), password: null, includeHistory: false), Is.EqualTo(RestoreStatus.Ready));
        var restored = BackupFixture.Text(rig.LibraryDb, "SELECT secret_ref FROM source_account WHERE source = 'local'");
        Assert.That(restored, Is.EqualTo(reference));
        Assert.That(store.Read(restored!), Is.EqualTo("current credential"));
        Assert.That(BackupFixture.Text(rig.LibraryDb, "SELECT settings_json FROM source_account WHERE source = 'local'"),
            Is.EqualTo("""{"enabled":true}"""));
        Assert.That(BackupFixture.Text(rig.LibraryDb, "SELECT secret_ref FROM source_account WHERE source = 'snapshot-only'"),
            Is.EqualTo("needs-login"));
        Assert.That(BackupFixture.Count(rig.LibraryDb, "SELECT COUNT(*) FROM source_account WHERE source = 'local-only'"), Is.EqualTo(1));
    }

    [Test]
    public async Task Restore_ReplacesTheLibraryKeepsTheOldOneAndCallsParticipantsInOrder()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        await fixture.Data.Library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO search_history (query, at) VALUES ('after the snapshot', 1)"));
        var rig = RestoreRig.For(fixture);

        var status = await rig.Service.RestoreAsync(rig.Latest(), Password, includeHistory: true);

        Assert.Multiple(() =>
        {
            Assert.That(status, Is.EqualTo(RestoreStatus.Ready));
            Assert.That(rig.Log, Is.EqualTo(new[] { "before one", "before two", "after two True", "after one True" }));
            Assert.That(File.Exists(Path.Combine(rig.DatabaseFolder, RestoreSwitcher.StateFileName)), Is.False);
            Assert.That(File.Exists(rig.RestoreDb), Is.False);
            Assert.That(BackupFixture.Count(Path.Combine(rig.DatabaseFolder, RestoreSwitcher.BeforeRestoreName), "SELECT COUNT(*) FROM search_history"), Is.EqualTo(2), "the replaced library is kept");
            Assert.That(BackupFixture.Count(rig.LibraryDb, "SELECT COUNT(*) FROM search_history"), Is.EqualTo(1), "the snapshot's library is in place");
        });

        // The writer works on the new database.
        await fixture.Data.Library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO search_history (query, at) VALUES ('after the restore', 2)"));
        Assert.That(fixture.Data.Library.Count("SELECT COUNT(*) FROM search_history"), Is.EqualTo(2));
    }

    [TestCase(CrashSteps.RestoreStateWritten, 2)]
    [TestCase(CrashSteps.RestoreOldMoved, 2)]
    [TestCase(CrashSteps.RestoreNewMoved, 2)]
    [TestCase(CrashSteps.RestoreKeyAdopted, 2)]
    public async Task Restore_KilledBeforeItCommitsBringsTheOldDatabaseBack(string step, long historyRows)
    {
        const RecoveryOutcome expected = RecoveryOutcome.SwitchUndone;
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        await fixture.Data.Library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO search_history (query, at) VALUES ('after the snapshot', 1)"));
        var rig = RestoreRig.For(fixture, new ThrowingCrashPoint(step));

        Assert.ThrowsAsync<SimulatedCrash>(() => rig.Service.RestoreAsync(rig.Latest(), Password, includeHistory: true));

        // "Restart": a switcher over the same folders finds what the kill left.
        var restarted = RestoreRig.For(fixture);
        var outcome = restarted.Switcher.RecoverAtStartup();

        Assert.Multiple(() =>
        {
            Assert.That(outcome, Is.EqualTo(expected));
            Assert.That(File.Exists(rig.LibraryDb), Is.True);
            Assert.That(File.Exists(rig.RestoreDb), Is.False);
            Assert.That(File.Exists(Path.Combine(rig.DatabaseFolder, RestoreSwitcher.StateFileName)), Is.False);
            Assert.That(BackupFixture.Text(rig.LibraryDb, "PRAGMA integrity_check(1)"), Is.EqualTo("ok"));
            Assert.That(BackupFixture.Count(rig.LibraryDb, "SELECT COUNT(*) FROM track"), Is.EqualTo(3));
            Assert.That(BackupFixture.Count(rig.LibraryDb, "SELECT COUNT(*) FROM search_history"), Is.EqualTo(historyRows));
        });
    }

    [Test]
    public async Task Restore_AWriteErrorDuringTheSwitchPutsTheOldDatabaseBack()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        await fixture.Data.Library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO search_history (query, at) VALUES ('after the snapshot', 1)"));
        var rig = RestoreRig.For(fixture, new IoFailureAt(CrashSteps.RestoreOldMoved));

        var status = await rig.Service.RestoreAsync(rig.Latest(), Password, includeHistory: true);

        Assert.Multiple(() =>
        {
            Assert.That(status, Is.EqualTo(RestoreStatus.Failed));
            Assert.That(rig.Log.Last(), Is.EqualTo("after one False"));
            Assert.That(File.Exists(rig.RestoreDb), Is.False);
            Assert.That(File.Exists(Path.Combine(rig.DatabaseFolder, RestoreSwitcher.StateFileName)), Is.False);
            Assert.That(fixture.Data.Library.Count("SELECT COUNT(*) FROM search_history"), Is.EqualTo(2), "the old database is in place");
        });
    }

    [Test]
    public async Task Restore_AFailedBuildLeavesTheCurrentDatabaseAndSkipsTheSwitch()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        var rig = RestoreRig.For(fixture);

        var status = await rig.Service.RestoreAsync(rig.Latest(), "wrong", includeHistory: true);

        Assert.Multiple(() =>
        {
            Assert.That(status, Is.EqualTo(RestoreStatus.WrongPassword));
            Assert.That(rig.Log, Is.Empty, "participants were not touched");
            Assert.That(fixture.Data.TrackCount(), Is.EqualTo(3));
        });
    }

    [Test]
    public async Task Recover_AnUnfinishedBuildIsRemoved()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var rig = RestoreRig.For(fixture);
        Directory.CreateDirectory(rig.DatabaseFolder);
        File.WriteAllText(rig.RestoreDb, "half built");

        Assert.That(rig.Switcher.RecoverAtStartup(), Is.EqualTo(RecoveryOutcome.UnfinishedBuildRemoved));
        Assert.That(File.Exists(rig.RestoreDb), Is.False);
        Assert.That(rig.Switcher.RecoverAtStartup(), Is.EqualTo(RecoveryOutcome.Nothing));
    }

    [Test]
    public async Task NewPhone_PasswordRestoresEverythingThenTheNightlySnapshotNeedsNoPassword()
    {
        await using var oldPhone = await BackupFixture.CreateAsync();
        await oldPhone.Service.RunNowAsync();
        await using var newPhone = await BackupFixture.CreateAsync(tracks: 0, password: false);
        CopyFolder(oldPhone.BackupDirectory, newPhone.BackupDirectory);
        CopyFolder(oldPhone.Data.Library.LibraryRoot, newPhone.Data.Library.LibraryRoot);
        Directory.Delete(oldPhone.Data.Library.LibraryRoot, recursive: true);
        var rig = RestoreRig.For(newPhone);
        var entry = rig.Latest();

        var withoutKey = await rig.Service.RestoreAsync(entry, password: null, includeHistory: true);
        var wrong = await rig.Service.RestoreAsync(entry, "wrong", includeHistory: true);
        Assert.Multiple(() =>
        {
            Assert.That(withoutKey, Is.EqualTo(RestoreStatus.PasswordRequired), "a phone without the key asks for the password");
            Assert.That(wrong, Is.EqualTo(RestoreStatus.WrongPassword));
            Assert.That(newPhone.Data.TrackCount(), Is.Zero, "nothing changed");
        });

        var status = await rig.Service.RestoreAsync(entry, Password, includeHistory: true);

        Assert.Multiple(() =>
        {
            Assert.That(status, Is.EqualTo(RestoreStatus.Ready));
            Assert.That(newPhone.Data.TrackCount(), Is.EqualTo(3));
            Assert.That(newPhone.Data.Library.Count("SELECT COUNT(*) FROM play_event"), Is.EqualTo(2));
            Assert.That(newPhone.Data.Library.Count("SELECT COUNT(*) FROM file WHERE publish_state = 'published'"), Is.EqualTo(3), "bound to the copied files");
            Assert.That(newPhone.Keys.State, Is.EqualTo(PocketMusic.Core.DataSafety.Crypto.BackupKeyState.Ready));
            Assert.That(newPhone.Keys.PrivateEnabled, Is.True);
        });

        newPhone.Data.Library.Time.Advance(TimeSpan.FromDays(1));
        var nightly = await newPhone.CreateService(null).RunNowAsync();
        Assert.That(nightly.IsGoodPair, Is.True, "the new phone writes both parts without asking for a password");
    }

    private static void CopyFolder(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }
}
