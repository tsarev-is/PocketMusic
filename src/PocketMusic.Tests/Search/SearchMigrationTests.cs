using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Search.Index;

namespace PocketMusic.Tests.Search;

/// <summary>
/// The migration that adds the search index on a database of the previous schema.
/// </summary>
public sealed class SearchMigrationTests
{
    private string _directory = null!;

    [SetUp]
    public void Create()
    {
        _directory = Path.Combine(Path.GetTempPath(), "pm-search-migration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void Delete()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, recursive: true);
    }

    private static string Normalise(string sql) => Regex.Replace(sql, @"\s+", " ").Trim().ToLowerInvariant();

    [Test]
    public async Task Migration_FromTheVersionBefore_CreatesTheSearchTablesAndKeepsTheLibrary()
    {
        var path = Path.Combine(_directory, "library.db");
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        var all = MigrationRunner.LoadEmbedded();
        var previous = all.Single(m => m.Name == "local_search").Version - 1;
        await new MigrationRunner(all.Where(m => m.Version <= previous)).ApplyAsync(connection, CancellationToken.None);
        connection.Execute("INSERT INTO artist(id, name, name_norm, sort_name) VALUES (1, 'Земфира', 'земфира', '0земфира')");

        await new MigrationRunner(all).ApplyAsync(connection, CancellationToken.None);

        var tables = TableClasses.ListTables(connection);
        Assert.Multiple(() =>
        {
            Assert.That(tables, Is.SupersetOf(new[]
            {
                "track_fts", "artist_fts", "album_fts", "playlist_fts", "folder_fts", "name_tri", "lyrics_fts", "search_name", "search_meta", "search_history", "search_recent_object",
            }));
            Assert.That(connection.Scalar<long>("SELECT count(*) FROM artist"), Is.EqualTo(1));
            Assert.That(SearchIndexWriter.Meta(connection, "build_state"), Is.EqualTo("pending"), "the first build runs in the background");
            Assert.That(TableClasses.FindUnclassified(connection), Is.Empty);
        });
    }

    [Test]
    public async Task TrigramAndPrefixIndexes_WorkInTheSameSqliteBuild()
    {
        using var connection = await MigratedAsync();
        connection.Execute("INSERT INTO name_tri(rowid, kind, ref_id, name) VALUES (1, 1, 1, 'radiohead')");
        connection.Execute("INSERT INTO artist_fts(rowid, name, aliases, translit, stems) VALUES (1, 'radiohead', '', 'radiohead', 'radiohead')");
        Assert.Multiple(() =>
        {
            Assert.That(connection.Query("SELECT ref_id FROM name_tri WHERE name_tri MATCH '\"head\"'", r => r.GetInt64(0)), Is.EqualTo(new[] { 1L }));
            Assert.That(connection.Query("SELECT rowid FROM artist_fts WHERE artist_fts MATCH '{name} : (\"ra\"*)'", r => r.GetInt64(0)), Is.EqualTo(new[] { 1L }));
            Assert.That(connection.Query("SELECT rowid FROM artist_fts WHERE artist_fts MATCH '{name} : (\"rad\"*)'", r => r.GetInt64(0)), Is.EqualTo(new[] { 1L }));
        });
    }

    [Test]
    public async Task SchemaConstants_MatchTheMigration()
    {
        using var connection = await MigratedAsync();
        foreach (var statement in SearchSchema.CreateStatements)
        {
            var table = Regex.Match(statement, @"CREATE VIRTUAL TABLE (\w+)").Groups[1].Value;
            var stored = connection.Scalar<string>("SELECT sql FROM sqlite_master WHERE name = @n", ("@n", table))!;
            Assert.That(Normalise(stored), Is.EqualTo(Normalise(statement)), table);
        }
    }

    [Test]
    public async Task HistoryTables_ArePrivateAndTheIndexIsExcluded()
    {
        using var connection = await MigratedAsync();
        Assert.Multiple(() =>
        {
            Assert.That(TableClasses.Classify("search_history"), Is.EqualTo(TableClass.Private));
            Assert.That(TableClasses.Classify("search_recent_object"), Is.EqualTo(TableClass.Private));
            Assert.That(TableClasses.Classify("track_fts"), Is.EqualTo(TableClass.Excluded));
            Assert.That(TableClasses.Classify("track_fts_data"), Is.EqualTo(TableClass.Excluded));
            Assert.That(TableClasses.Classify("name_tri"), Is.EqualTo(TableClass.Excluded));
            Assert.That(TableClasses.Classify("search_meta"), Is.EqualTo(TableClass.Excluded));
            Assert.That(TableClasses.Classify("search_dirty"), Is.EqualTo(TableClass.Excluded));
        });
    }

    private async Task<SqliteConnection> MigratedAsync()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(_directory, "m.db"), Pooling = false }.ToString());
        connection.Open();
        await new MigrationRunner().ApplyAsync(connection, CancellationToken.None);
        return connection;
    }
}
