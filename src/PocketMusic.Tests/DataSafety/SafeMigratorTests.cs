using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.DataSafety.Migrations;
using PocketMusic.Core.Library.Data;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.DataSafety;

public sealed class SafeMigratorTests
{
    private string _folder = null!;
    private string _path = null!;
    private FaultyFileSystem _files = null!;

    [SetUp]
    public void Create()
    {
        _folder = Path.Combine(Path.GetTempPath(), "pocketmusic-migr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        _path = Path.Combine(_folder, "library.db");
        _files = new FaultyFileSystem();
    }

    [TearDown]
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }

    [Test]
    public async Task Migrate_OldSchema_MakesACopyMigratesAndKeepsTheRows()
    {
        MakeV1();
        var before = Rows(_path);

        var result = await Migrator(Embedded()).MigrateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(MigrationStatus.Ready));
            Assert.That(result.DatabaseVersion, Is.EqualTo(1));
            Assert.That(Version(_path), Is.EqualTo(Embedded().Max(m => m.Version)));
            Assert.That(File.Exists(result.CopyPath), Is.True);
            Assert.That(Version(result.CopyPath!), Is.EqualTo(1), "the copy is the database as it was before");
            foreach (var (table, content) in before)
            {
                Assert.That(Rows(_path)[table], Is.EqualTo(content), table);
            }
        });
    }

    [Test]
    public async Task Migrate_FailingMigration_PutsTheDatabaseBackFromTheCopy()
    {
        MakeV1();
        var before = Rows(_path);
        var latest = Embedded().Max(m => m.Version);
        var broken = Embedded().Append(new Migration(latest + 1, "broken", "ALTER TABLE track ADD COLUMN extra INTEGER; SELECT * FROM no_such_table;"));

        var result = await Migrator(broken).MigrateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(MigrationStatus.Failed));
            Assert.That(result.Error, Does.Contain("no_such_table"));
            Assert.That(Version(_path), Is.EqualTo(1), "all migrations are undone, not only the failed one");
            Assert.That(Rows(_path), Is.EqualTo(before));
            Assert.That(Tables(_path), Does.Not.Contain("publish_job"));
        });
    }

    [Test]
    public async Task Migrate_AfterAFailure_TheNextRunMigrates()
    {
        MakeV1();
        var latest = Embedded().Max(m => m.Version);
        var broken = Embedded().Append(new Migration(latest + 1, "broken", "SELECT * FROM no_such_table;"));
        Assert.That((await Migrator(broken).MigrateAsync()).Status, Is.EqualTo(MigrationStatus.Failed));
        var fixedList = Embedded().Append(new Migration(latest + 1, "fixed", "ALTER TABLE track ADD COLUMN extra INTEGER;"));

        var result = await Migrator(fixedList).MigrateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(MigrationStatus.Ready));
            Assert.That(Version(_path), Is.EqualTo(latest + 1));
        });
    }

    [Test]
    public async Task Migrate_ExceptionInTheMiddle_PutsTheDatabaseBackAndTheNextRunMigrates()
    {
        MakeV1();
        var before = Rows(_path);
        var latest = Embedded().Max(m => m.Version);

        var failed = await Migrator(new KillingRunner(new MigrationRunner(Embedded()))).MigrateAsync();
        var versionAfterFailure = Version(_path);
        var rowsAfterFailure = Rows(_path);
        var result = await Migrator(Embedded()).MigrateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(failed.Status, Is.EqualTo(MigrationStatus.Failed));
            Assert.That(versionAfterFailure, Is.EqualTo(1));
            Assert.That(rowsAfterFailure, Is.EqualTo(before));
            Assert.That(rowsAfterFailure.Keys, Does.Not.Contain("half_done"));
            Assert.That(result.Status, Is.EqualTo(MigrationStatus.Ready));
            Assert.That(Version(_path), Is.EqualTo(latest));
            Assert.That(Rows(_path)["artist"], Does.Contain("Кино"));
        });
    }

    [Test]
    public async Task Migrate_ProcessKilledInTheMiddle_TheNextStartRollsBackAndKeepsTheOriginalCopy()
    {
        MakeV1();
        var before = Rows(_path);
        var latest = Embedded().Max(m => m.Version);
        var copy = Path.Combine(_folder, $"library.pre-v{latest}.db");

        // A kill is not an exception the migrator can handle: the marker and the copy stay behind.
        Assert.ThrowsAsync<OutOfMemoryException>(() => Migrator(new DyingRunner()).MigrateAsync());
        var copyBytes = File.ReadAllBytes(copy);
        Assert.That(File.Exists(_path + ".updating"), Is.True, "the interrupted upgrade is marked");

        var result = await Migrator(Embedded()).MigrateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(MigrationStatus.Ready));
            Assert.That(Version(_path), Is.EqualTo(latest));
            Assert.That(Rows(_path)["artist"], Is.EqualTo(before["artist"]));
            Assert.That(File.Exists(_path + ".updating"), Is.False);
            Assert.That(Version(result.CopyPath!), Is.EqualTo(1), "the copy of the original survived the restart");
            Assert.That(copyBytes, Is.Not.Empty);
        });
    }

    [Test]
    public async Task Migrate_NewerSchema_IsRefusedAndTheFileIsNotChanged()
    {
        MakeV1();
        using (var connection = Open(_path))
        {
            connection.Execute("PRAGMA user_version = 99");
        }

        SqliteConnection.ClearAllPools();
        var before = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(_path)));

        var result = await Migrator(Embedded()).MigrateAsync();

        SqliteConnection.ClearAllPools();
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(MigrationStatus.NewerSchema));
            Assert.That(result.DatabaseVersion, Is.EqualTo(99));
            Assert.That(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(_path))), Is.EqualTo(before));
            Assert.That(Directory.EnumerateFiles(_folder, "library.pre-*"), Is.Empty);
        });
    }

    [Test]
    public async Task Migrate_NotEnoughSpaceForTheCopy_DoesNotStartAndSaysHowMuchToFree()
    {
        MakeV1();
        var before = Rows(_path);
        _files.FreeSpace = 1000;

        var result = await Migrator(Embedded()).MigrateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(MigrationStatus.NoSpace));
            Assert.That(result.BytesToFree, Is.GreaterThan(SafeMigrator.SpaceReserve - 1000));
            Assert.That(Version(_path), Is.EqualTo(1));
            Assert.That(Rows(_path), Is.EqualTo(before));
            Assert.That(Directory.EnumerateFiles(_folder, "library.pre-*"), Is.Empty);
        });
    }

    [Test]
    public async Task Migrate_KeepsOnlyTheLastCopy()
    {
        MakeV1();
        var latest = Embedded().Max(m => m.Version);
        var firstStep = Embedded().Take(latest).ToList();
        var oldCopy = Path.Combine(_folder, "library.pre-v1.db");
        File.WriteAllText(oldCopy, "old");

        await Migrator(firstStep).MigrateAsync();
        var second = Embedded().Append(new Migration(latest + 1, "more", "ALTER TABLE track ADD COLUMN extra INTEGER;")).ToList();
        await Migrator(second).MigrateAsync();

        Assert.That(Directory.EnumerateFiles(_folder, "library.pre-v*.db").Select(Path.GetFileName), Is.EqualTo(new[] { $"library.pre-v{latest + 1}.db" }));
    }

    [Test]
    public async Task Migrate_NewDatabase_NeedsNoCopy()
    {
        var result = await Migrator(Embedded()).MigrateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(MigrationStatus.Ready));
            Assert.That(File.Exists(_path), Is.False, "the writer creates it");
        });
    }

    [Test]
    public async Task Migrate_CurrentDatabase_IsLeftAlone()
    {
        MakeV1();
        await Migrator(Embedded()).MigrateAsync();
        var copies = Directory.EnumerateFiles(_folder, "library.pre-*").ToList();
        File.Delete(copies.Single());

        var result = await Migrator(Embedded()).MigrateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(MigrationStatus.Ready));
            Assert.That(Directory.EnumerateFiles(_folder, "library.pre-*"), Is.Empty);
        });
    }

    [Test]
    public async Task Fixtures_EveryReleasedDatabase_MigratesToTheCurrentSchemaKeepingItsRows()
    {
        var fixtures = Directory.EnumerateFiles(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "db"), "*.db").ToList();
        Assert.That(fixtures, Is.Not.Empty);
        var latest = Embedded().Max(m => m.Version);

        foreach (var fixture in fixtures)
        {
            var copy = Path.Combine(_folder, "fx-" + Path.GetFileName(fixture));
            File.Copy(fixture, copy);
            var before = Counts(copy);

            var result = await new SafeMigrator(new LibraryDatabase(copy), new MigrationRunner(Embedded()), _files, NullLogger<SafeMigrator>.Instance).MigrateAsync();

            var after = Counts(copy);
            Assert.Multiple(() =>
            {
                Assert.That(result.Status, Is.EqualTo(MigrationStatus.Ready), fixture);
                Assert.That(Version(copy), Is.EqualTo(latest), fixture);
                foreach (var (table, count) in before)
                {
                    Assert.That(after[table], Is.EqualTo(count), $"{Path.GetFileName(fixture)}: {table}");
                }
            });
        }
    }

    private SafeMigrator Migrator(IEnumerable<Migration> migrations)
    {
        return Migrator(new MigrationRunner(migrations));
    }

    private SafeMigrator Migrator(IMigrationRunner runner)
    {
        return new SafeMigrator(new LibraryDatabase(_path), runner, _files, NullLogger<SafeMigrator>.Instance);
    }

    private static List<Migration> Embedded()
    {
        return MigrationRunner.LoadEmbedded().ToList();
    }

    private void MakeV1()
    {
        using var connection = Open(_path);
        var runner = new MigrationRunner(Embedded().Where(m => m.Version == 1));
        runner.ApplyAsync(connection, CancellationToken.None).GetAwaiter().GetResult();
        connection.Execute("INSERT INTO artist (id, name, name_norm, sort_name) VALUES (1, 'Кино', 'кино', 'кино')");
        connection.Execute("INSERT INTO recording (id, title) VALUES (1, 'Кукушка')");
        connection.Execute("INSERT INTO track (id, recording_id, title_norm, added_at) VALUES (1, 1, 'кукушка', 5)");
        connection.Execute("INSERT INTO app_state (key, value) VALUES ('k', 'v')");
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static long Version(string path)
    {
        using var connection = Open(path);
        return connection.Scalar<long>("PRAGMA user_version");
    }

    private static List<string> Tables(string path)
    {
        using var connection = Open(path);
        return connection.Query("SELECT name FROM sqlite_master WHERE type = 'table'", r => r.GetString(0));
    }

    private static Dictionary<string, long> Counts(string path)
    {
        using var connection = Open(path);
        return connection.Query("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'", r => r.GetString(0))
            .ToDictionary(t => t, t => connection.Scalar<long>($"SELECT COUNT(*) FROM \"{t}\""));
    }

    /// <summary>
    /// The content of every table of the database as text, to compare databases.
    /// </summary>
    private static Dictionary<string, string> Rows(string path)
    {
        using var connection = Open(path);
        var result = new Dictionary<string, string>();
        foreach (var table in connection.Query("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name", r => r.GetString(0)))
        {
            using var command = connection.CreateCommand();
            var fields = string.Join(",", connection.Query($"PRAGMA table_info(\"{table}\")", r => r.GetString(1)));
            command.CommandText = $"SELECT {fields} FROM \"{table}\" ORDER BY rowid";
            using var reader = command.ExecuteReader();
            var rows = new List<string>();
            while (reader.Read())
            {
                rows.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "∅" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
            }

            result[table] = string.Join('\n', rows);
        }

        return result;
    }

    /// <summary>
    /// Applies the first pending migration and then dies, as the process does when it is killed.
    /// </summary>
    private sealed class KillingRunner(IMigrationRunner inner) : IMigrationRunner
    {
        public int LatestVersion => inner.LatestVersion;

        public IReadOnlyList<Migration> GetPending(SqliteConnection connection)
        {
            return inner.GetPending(connection);
        }

        public async Task ApplyAsync(SqliteConnection connection, CancellationToken cancellationToken)
        {
            // The first migration is half done when the process dies: its transaction never commits.
            await Task.Yield();
            using var command = connection.CreateCommand();
            command.CommandText = "BEGIN IMMEDIATE; CREATE TABLE half_done (x INTEGER);";
            command.ExecuteNonQuery();
            throw new SimulatedCrash("migration");
        }
    }

    private sealed class DyingRunner : IMigrationRunner
    {
        public int LatestVersion => MigrationRunner.LoadEmbedded().Max(m => m.Version);

        public IReadOnlyList<Migration> GetPending(SqliteConnection connection)
        {
            return MigrationRunner.LoadEmbedded().Where(m => m.Version > 1).ToList();
        }

        public async Task ApplyAsync(SqliteConnection connection, CancellationToken cancellationToken)
        {
            await Task.Yield();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE half_done (x INTEGER);";
            command.ExecuteNonQuery();
            throw new OutOfMemoryException("the process is gone");
        }
    }
}
