using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Tests.Search;

/// <summary>
/// The SQLite build that SQLitePCLRaw bundles has what the search index needs.
/// </summary>
public sealed class SqliteCapabilityTests
{
    private static SqliteConnection Open()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        return connection;
    }

    [Test]
    public void Bundle_HasFts5AndAModernSqlite()
    {
        using var connection = Open();
        var options = connection.Query("PRAGMA compile_options", r => r.GetString(0));
        var version = Version.Parse(connection.Scalar<string>("SELECT sqlite_version()")!);
        TestContext.Out.WriteLine("sqlite_version() = " + version);
        TestContext.Out.WriteLine("compile_options: " + string.Join(", ", options.Where(o => o.Contains("FTS", StringComparison.Ordinal))));
        Assert.Multiple(() =>
        {
            Assert.That(options, Does.Contain("ENABLE_FTS5"));
            Assert.That(version, Is.GreaterThanOrEqualTo(new Version(3, 34)));
        });
    }

    [Test]
    public void Fts5_CreatesTrigramAndUnicode61TablesWithPrefixIndexes()
    {
        using var connection = Open();
        connection.Execute("CREATE VIRTUAL TABLE tri USING fts5(x, tokenize='trigram')");
        connection.Execute("CREATE VIRTUAL TABLE words USING fts5(x, tokenize='unicode61 remove_diacritics 2', prefix='1 2')");
        connection.Execute("INSERT INTO tri(x) VALUES ('radiohead'), ('rammstein')");
        connection.Execute("INSERT INTO words(x) VALUES ('Beyoncé'), ('Radiohead'), ('Звезда')");
        Assert.Multiple(() =>
        {
            Assert.That(connection.Query("SELECT x FROM tri WHERE tri MATCH '\"head\"'", r => r.GetString(0)), Is.EqualTo(new[] { "radiohead" }));
            Assert.That(connection.Query("SELECT x FROM words WHERE words MATCH 'beyonce'", r => r.GetString(0)), Is.EqualTo(new[] { "Beyoncé" }));
            Assert.That(connection.Query("SELECT x FROM words WHERE words MATCH 'r*'", r => r.GetString(0)), Is.EqualTo(new[] { "Radiohead" }));
            Assert.That(connection.Query("SELECT x FROM words WHERE words MATCH 'ра*' OR words MATCH 'зв*'", r => r.GetString(0)), Is.EqualTo(new[] { "Звезда" }));
        });
    }

    [Test]
    public void Fts5_AppliesColumnFiltersToGroupsAndHonoursQuotedOperators()
    {
        using var connection = Open();
        connection.Execute("CREATE VIRTUAL TABLE t USING fts5(title, artist, tokenize='unicode61 remove_diacritics 2', prefix='1 2')");
        connection.Execute("INSERT INTO t(rowid, title, artist) VALUES (1, 'help', 'beatles'), (2, 'and', 'or'), (3, 'near', 'not')");
        Assert.Multiple(() =>
        {
            Assert.That(connection.Query("SELECT rowid FROM t WHERE t MATCH '{title} : (\"he\"*)'", r => r.GetInt64(0)), Is.EqualTo(new[] { 1L }));
            Assert.That(connection.Query("SELECT rowid FROM t WHERE t MATCH '{title artist} : (\"help\" \"beat\"*)'", r => r.GetInt64(0)), Is.EqualTo(new[] { 1L }));
            Assert.That(connection.Query("SELECT rowid FROM t WHERE t MATCH '{title artist} : (\"and\" \"or\"*)'", r => r.GetInt64(0)), Is.EqualTo(new[] { 2L }));
            Assert.That(connection.Query("SELECT rowid FROM t WHERE t MATCH '{title} : (\"near\"*)'", r => r.GetInt64(0)), Is.EqualTo(new[] { 3L }));
        });
    }
}
