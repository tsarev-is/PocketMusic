using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Crypto;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;

namespace PocketMusic.Tests.DataSafety;

/// <summary>
/// A test-only migration with the tables that sibling changes add (playlists, listening history, settings), shaped as their
/// designs describe them. Its version is the next free one, so it never collides with real migrations.
/// </summary>
internal static class TestSchema
{
    public const string Sql = """
        CREATE TABLE playlist (id INTEGER PRIMARY KEY, name TEXT NOT NULL, name_norm TEXT, kind TEXT NOT NULL DEFAULT 'manual', created_at INTEGER);
        CREATE TABLE playlist_item (playlist_id INTEGER NOT NULL, pos INTEGER NOT NULL, track_id INTEGER NOT NULL, added_at INTEGER, PRIMARY KEY (playlist_id, pos));
        CREATE TABLE play_event (id INTEGER PRIMARY KEY, track_id INTEGER NOT NULL, started_at INTEGER NOT NULL, listened_ms INTEGER);
        CREATE TABLE search_history (id INTEGER PRIMARY KEY, query TEXT NOT NULL, at INTEGER);
        CREATE TABLE resume_point (track_id INTEGER PRIMARY KEY, position_ms INTEGER NOT NULL);
        CREATE TABLE app_setting (key TEXT PRIMARY KEY, value TEXT);
        CREATE TABLE feedback (track_id INTEGER PRIMARY KEY, kind TEXT NOT NULL);
        """;

    public static IReadOnlyList<Migration> Migrations()
    {
        var embedded = MigrationRunner.LoadEmbedded().ToList();
        return [.. embedded, new Migration(embedded.Max(m => m.Version) + 1, "test_sibling_tables", Sql)];
    }
}

/// <summary>
/// A library with published tracks, sibling tables, the backup service and everything it needs, over temporary folders.
/// </summary>
internal sealed class BackupFixture : IAsyncDisposable
{
    public const string SecretQuery = "секретный запрос про лечение";

    private readonly FakeDeviceKeyWrapper _device = new();

    private BackupFixture(DataSafetyFixture data)
    {
        Data = data;
        Keys = new BackupKeys(data.Directories, _device, new BclAeadCipher(), NullLogger<BackupKeys>.Instance)
        {
            NewKdf = () => new KdfParameters(Kdf.Argon2id, 1024, 1, 1, RandomNumberGenerator.GetBytes(16)),
        };
        Passwords = new BackupPasswordService(Keys);
        Statuses = new BackupStatusStore(data.Library.Writer, data.Library.Time);
        Catalog = new SnapshotCatalog(data.Files, new MigrationRunner(TestSchema.Migrations()));
        Playlists = new M3u8Exporter(data.Library.Database, data.Library.AppState, data.Files, NullLogger<M3u8Exporter>.Instance);
        Service = CreateService(null);
    }

    public DataSafetyFixture Data { get; }

    public BackupKeys Keys { get; }

    public BackupPasswordService Passwords { get; }

    public BackupStatusStore Statuses { get; }

    public SnapshotCatalog Catalog { get; }

    public M3u8Exporter Playlists { get; }

    public BackupService Service { get; private set; }

    public FakeDeviceKeyWrapper Device => _device;

    public string BackupDirectory => SnapshotCatalog.BackupDirectory(Data.Library.CollectionRoot);

    public string PlaylistsDirectory => Path.Combine(Data.Library.CollectionRoot, M3u8Exporter.FolderName);

    public static async Task<BackupFixture> CreateAsync(int tracks = 3, bool password = true)
    {
        var data = await DataSafetyFixture.CreateAsync();
        await data.Library.Writer.MigrateAsync(new MigrationRunner(TestSchema.Migrations()));
        var fixture = new BackupFixture(data);
        for (var i = 1; i <= tracks; i++)
        {
            var result = await data.Publisher.PublishAsync(data.Share(data.Stage("Песня " + i, "Группа", "Альбом", i)));
            Assert.That(result.Outcome, Is.EqualTo(PocketMusic.Core.DataSafety.Publishing.PublishOutcome.Published), "seed track " + i);
        }

        if (password)
        {
            Assert.That(fixture.Passwords.TrySet("correct horse", "correct horse"), Is.EqualTo(PasswordResult.Accepted));
        }

        if (tracks > 0)
        {
            await fixture.SeedAsync();
        }

        return fixture;
    }

    /// <summary>
    /// Service with a crash point; the fixture's own service has none.
    /// </summary>
    public BackupService CreateService(ICrashPoint? crash)
    {
        Service = new BackupService(
            Data.Library.Database, Keys, Passwords, Statuses, Playlists, Catalog, Data.Files, Data.Library.Storage, Data.Directories,
            crash ?? new NoCrashPoint(), Data.Library.Time, NullLogger<BackupService>.Instance);
        return Service;
    }

    /// <summary>
    /// Fills the sibling tables: an owner playlist, a generated one, history, resume positions, settings, favourites.
    /// </summary>
    public Task SeedAsync()
    {
        var now = Data.Library.Time.GetUtcNow().ToUnixTimeMilliseconds();
        return Data.Library.Writer.ExecuteAsync(connection =>
        {
            connection.Execute("INSERT INTO playlist (id, name, kind, created_at) VALUES (1, 'Дорога', 'manual', @now), (2, 'Подборка дня', 'generated', @now)", ("@now", now));
            connection.Execute("INSERT INTO playlist_item (playlist_id, pos, track_id) VALUES (1, 0, 3), (1, 1, 1), (2, 0, 2)");
            connection.Execute("INSERT INTO play_event (track_id, started_at, listened_ms) VALUES (1, @now, 180000), (2, @now, 90000)", ("@now", now));
            connection.Execute("INSERT INTO search_history (query, at) VALUES (@q, @now)", ("@q", SecretQuery), ("@now", now));
            connection.Execute("INSERT INTO resume_point (track_id, position_ms) VALUES (2, 61000)");
            connection.Execute("INSERT INTO app_setting (key, value) VALUES ('theme', 'dark')");
            connection.Execute("INSERT INTO feedback (track_id, kind) VALUES (1, 'favorite')");
            connection.Execute("INSERT INTO app_state (key, value) VALUES ('first_run.access_done', '1') ON CONFLICT (key) DO NOTHING");
        });
    }

    /// <summary>
    /// Reads one number from a database file that is not the library.
    /// </summary>
    public static long Count(string databaseFile, string sql)
    {
        using var connection = PartBuilder.Open(databaseFile, create: false);
        return connection.Scalar<long>(sql);
    }

    /// <summary>
    /// Reads one text from a database file that is not the library.
    /// </summary>
    public static string? Text(string databaseFile, string sql)
    {
        using var connection = PartBuilder.Open(databaseFile, create: false);
        return connection.Scalar<string>(sql);
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        return Data.DisposeAsync();
    }
}
