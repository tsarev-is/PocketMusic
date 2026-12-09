using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;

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
    private RestoreRig(BackupFixture fixture, ICrashPoint crash, IReadOnlyList<Migration>? migrations)
    {
        Fixture = fixture;
        var files = fixture.Data.Files;
        var runner = new MigrationRunner(migrations ?? TestSchema.Migrations());
        var binder = new FileBinder(files);
        Builder = new RestoreBuilder(
            fixture.Data.Library.Database, runner, fixture.Data.Directories, fixture.Data.Library.Storage, fixture.Keys, binder,
            fixture.Data.Library.Time, NullLogger<RestoreBuilder>.Instance);
        Switcher = new RestoreSwitcher(
            fixture.Data.Library.Writer, fixture.Data.Directories, fixture.Keys,
            [new RecordingParticipant("one", Log), new RecordingParticipant("two", Log)], crash, NullLogger<RestoreSwitcher>.Instance);
        Service = new RestoreService(
            fixture.Catalog, Builder, Switcher, fixture.Data.Library.Storage, fixture.Data.Directories, files, fixture.Data.Library.Database);
    }

    public BackupFixture Fixture { get; }

    public RestoreBuilder Builder { get; }

    public RestoreSwitcher Switcher { get; }

    public RestoreService Service { get; }

    public List<string> Log { get; } = [];

    public static RestoreRig For(BackupFixture fixture, ICrashPoint? crash = null, IReadOnlyList<Migration>? migrations = null)
    {
        return new RestoreRig(fixture, crash ?? new NoCrashPoint(), migrations);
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

        fixture.Data.Library.Storage.HasAllFilesAccess = false;
        Assert.That(probe.Latest(), Is.Null, "nothing is offered without access to the files");
    }
}

public sealed class RestoreSwitchTests
{
    private const string Password = "correct horse";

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
