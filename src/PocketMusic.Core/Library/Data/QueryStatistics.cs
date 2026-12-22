using Microsoft.Data.Sqlite;

namespace PocketMusic.Core.Library.Data;

/// <summary>
/// Keeps the statistics SQLite chooses its indexes by. Without them it takes the state of a track, which nearly all tracks share, for as
/// good a key as the album, and a list of albums reads the whole library once for every album.
/// </summary>
internal static class QueryStatistics
{
    // In a small library every way is short.
    private const int SmallLibrary = 1_000;

    // Rows of an index that are looked at; an estimate is enough for the choice.
    private const int Sample = 1_000;

    // What the first scan of a library fills: counted anew when they have grown this many times.
    private const string Growing = "'track', 'file', 'recording', 'release'";
    private const int Growth = 4;

    /// <summary>
    /// Counts the tables that have no statistics yet or have become much larger since. Fast when there are none.
    /// </summary>
    /// <param name="connection">
    /// The writing connection, outside a transaction.
    /// </param>
    /// <returns>
    /// Whether any table was counted: connections opened before keep the old statistics.
    /// </returns>
    public static bool Refresh(SqliteConnection connection)
    {
        if (connection.Scalar<long>("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'track'") == 0
            || connection.Scalar<long>($"SELECT count(*) FROM (SELECT 1 FROM track LIMIT {SmallLibrary})") < SmallLibrary)
        {
            return false;
        }

        // 1: name the statements and run none; 2: tables worth an ANALYZE; 0x10000: all tables, not only those this connection has read.
        const string Analyze = "ANALYZE ";
        var due = connection.Query("PRAGMA optimize = 0x10003", row => row.GetString(0))
            .Where(statement => statement.StartsWith(Analyze, StringComparison.Ordinal)).Select(statement => statement[Analyze.Length..].Trim())
            .Union(Outgrown(connection)).ToList();
        var counted = false;
        foreach (var table in due)
        {
            // An empty table gets no statistics and would be named every time.
            if (connection.Scalar<long>($"SELECT EXISTS(SELECT 1 FROM {table})") == 0)
            {
                continue;
            }

            connection.Execute($"PRAGMA analysis_limit = {Sample}; ANALYZE {table}");
            counted = true;
        }

        return counted;
    }

    // SQLite itself waits for ten times the rows, and does not see that files get their hashes long after their rows: counted before, the index of
    // the hashes looks as if all files shared one.
    private static List<string> Outgrown(SqliteConnection connection)
    {
        if (connection.Scalar<long>("SELECT count(*) FROM sqlite_master WHERE name = 'sqlite_stat1'") == 0)
        {
            return [];
        }

        // A row of statistics begins with the rows of the table and the rows that share the first column of the index.
        var tables = connection.Query($"SELECT tbl, max(CAST(stat AS INTEGER)) FROM sqlite_stat1 WHERE tbl IN ({Growing}) GROUP BY tbl",
            row => (Name: row.GetString(0), Rows: row.GetInt64(1)));
        var outgrown = tables.Where(table => connection.Scalar<long>($"SELECT count(*) FROM {table.Name}") >= table.Rows * Growth)
            .Select(table => $"\"main\".\"{table.Name}\"").ToList();
        if (connection.Scalar<long>($"""
            SELECT EXISTS (SELECT 1 FROM sqlite_stat1 WHERE idx = 'ix_file_sha256' AND CAST(substr(stat, instr(stat, ' ') + 1) AS INTEGER) >= {Sample})
                AND (SELECT count(*) FROM (SELECT 1 FROM file WHERE sha256 IS NOT NULL LIMIT {Sample})) = {Sample}
            """) == 1)
        {
            outgrown.Add("\"main\".\"file\"");
        }

        return outgrown;
    }
}
