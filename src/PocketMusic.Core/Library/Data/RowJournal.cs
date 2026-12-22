using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace PocketMusic.Core.Library.Data;

/// <summary>
/// What a piece of work changed in the library, row by row, so that it can be taken back exactly, whatever tables it went through: rows it
/// deleted come back with every column, also those a foreign key or a trigger removed.
/// </summary>
internal sealed class RowJournal
{
    // What the end of a transaction or a later pass works off. The one who takes the work back says anew what changed.
    private const string Queues = "'search_dirty', 'affinity_dirty', 'graph_stale'";

    // These change by themselves while music plays. Such a row gets back only what the work had changed in it, and nothing when the owner has
    // cleared the list since.
    private static readonly HashSet<string> _restless =
    [
        "queue_entry", "play_event", "resume_point", "search_recent_object", "exposure", "graph_artist", "artist_edge", "network_artist", "taste_signal",
    ];

    // Counted anew at the end of a transaction from the measurements of the tracks: a new value is no change of the row.
    private static readonly HashSet<string> _counted = ["\"analysis_dirty\"", "\"rg_album_gain_calc\"", "\"rg_album_peak_calc\""];

    private readonly IReadOnlyList<Step> _steps;
    private readonly Dictionary<string, string> _columns;
    private readonly Dictionary<(string Table, long Id), string?> _after;
    private readonly Dictionary<string, long> _counts;

    private sealed record Step(string Table, string Kind, long Id, string? Was);

    private RowJournal(IReadOnlyList<Step> steps, Dictionary<string, string> columns, Dictionary<(string Table, long Id), string?> after,
        Dictionary<string, long> counts)
    {
        _steps = steps;
        _columns = columns;
        _after = after;
        _counts = counts;
    }

    /// <summary>
    /// Does the work and writes down what it changes.
    /// </summary>
    /// <param name="c">
    /// The writer's connection, inside a transaction.
    /// </param>
    /// <param name="work">
    /// The work.
    /// </param>
    /// <returns>
    /// The journal.
    /// </returns>
    internal static RowJournal Record(SqliteConnection c, Action work)
    {
        var tables = c.Query(
            $"SELECT name FROM pragma_table_list WHERE schema = 'main' AND type = 'table' AND NOT wr AND name NOT LIKE 'sqlite!_%' ESCAPE '!' AND name NOT IN ({Queues})",
            r => r.GetString(0));
        var columns = tables.ToDictionary(table => table, table => string.Join(", ", c.Query("SELECT name FROM pragma_table_info(@t)", r => $"\"{r.GetString(0)}\"", ("@t", table))));
        c.Execute("CREATE TEMP TABLE row_journal (seq INTEGER PRIMARY KEY, tbl TEXT, kind TEXT, id INTEGER, was TEXT)");
        for (var i = 0; i < tables.Count; i++)
        {
            var (table, was) = (tables[i], Image(columns[tables[i]], "OLD."));
            c.Execute(
                $"""
                CREATE TEMP TRIGGER row_journal_i{i} AFTER INSERT ON "{table}" BEGIN INSERT INTO row_journal (tbl, kind, id) VALUES ('{table}', 'i', NEW.rowid); END;
                CREATE TEMP TRIGGER row_journal_u{i} AFTER UPDATE ON "{table}" BEGIN INSERT INTO row_journal (tbl, kind, id, was) VALUES ('{table}', 'u', NEW.rowid, {was}); END;
                CREATE TEMP TRIGGER row_journal_d{i} AFTER DELETE ON "{table}" BEGIN INSERT INTO row_journal (tbl, kind, id, was) VALUES ('{table}', 'd', OLD.rowid, {was}); END;
                """);
        }

        work();
        var steps = c.Query("SELECT tbl, kind, id, was FROM row_journal ORDER BY seq", r => new Step(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetStringOrNull(3)));
        for (var i = 0; i < tables.Count; i++)
        {
            c.Execute($"DROP TRIGGER temp.row_journal_i{i}; DROP TRIGGER temp.row_journal_u{i}; DROP TRIGGER temp.row_journal_d{i};");
        }

        c.Execute("DROP TABLE temp.row_journal");
        return new RowJournal(steps, columns, Now(c, steps, columns),
            steps.Select(step => step.Table).Where(_restless.Contains).Distinct().ToDictionary(table => table, table => Count(c, table)));
    }

    /// <summary>
    /// Takes the work back.
    /// </summary>
    /// <param name="c">
    /// The writer's connection, inside a transaction. A row that points to one the work had made fails its commit.
    /// </param>
    /// <exception cref="InvalidOperationException">
    /// One of the rows has changed since: nothing is taken back, and the transaction must not be committed.
    /// </exception>
    internal void Revert(SqliteConnection c)
    {
        var now = Now(c, _steps, _columns);
        var changed = _after.Where(row => now[row.Key] != row.Value).Select(row => row.Key).ToHashSet();
        if (changed.FirstOrDefault(row => !_restless.Contains(row.Table)) is { Table: not null } first)
        {
            throw new InvalidOperationException($"A row of {first.Table} has changed since.");
        }

        var cleared = changed.Where(row => now[row] is null).Select(row => row.Table).Concat(_counts.Where(table => Count(c, table.Key) < table.Value).Select(table => table.Key)).ToHashSet();
        // A parent comes back after its children when a foreign key had removed them.
        c.Execute("PRAGMA defer_foreign_keys = ON");
        Triggers(c, false);
        try
        {
            foreach (var row in changed.Where(row => !cleared.Contains(row.Table)))
            {
                RevertColumns(c, row, now[row]!);
            }

            foreach (var step in _steps.Reverse().Where(step => !changed.Contains((step.Table, step.Id)) && !cleared.Contains(step.Table)))
            {
                var columns = _columns[step.Table];
                c.Execute(step.Kind switch
                {
                    "i" => $"DELETE FROM \"{step.Table}\" WHERE rowid = @id",
                    "u" => $"UPDATE \"{step.Table}\" SET ({columns}) = ({step.Was}) WHERE rowid = @id",
                    // An INTEGER PRIMARY KEY is the rowid itself, and has its own value among the columns.
                    _ => $"INSERT INTO \"{step.Table}\" ({columns}) VALUES ({step.Was}); UPDATE \"{step.Table}\" SET rowid = @id WHERE rowid = last_insert_rowid() AND rowid <> @id",
                }, ("@id", step.Id));
            }
        }
        finally
        {
            Triggers(c, true);
        }
    }

    private static long Count(SqliteConnection c, string table) => c.Scalar<long>($"SELECT count(*) FROM \"{table}\"");

    // Nothing in the values has a comma: texts are written as bytes.
    private void RevertColumns(SqliteConnection c, (string Table, long Id) row, string now)
    {
        if (_steps.First(step => step.Table == row.Table && step.Id == row.Id).Was is not { } was || _after[row] is not { } after)
        {
            return;
        }

        var (columns, before, left, current) = (_columns[row.Table].Split(", "), was.Split(", "), after.Split(", "), now.Split(", "));
        for (var i = 0; i < columns.Length; i++)
        {
            if (before[i] != left[i] && current[i] == left[i])
            {
                c.Execute($"UPDATE \"{row.Table}\" SET {columns[i]} = {before[i]} WHERE rowid = @id", ("@id", row.Id));
            }
        }
    }

    // The triggers of the library have done their part already: it stands in the journal.
    private static void Triggers(SqliteConnection c, bool on) => raw.sqlite3_db_config(c.Handle!, raw.SQLITE_DBCONFIG_ENABLE_TRIGGER, on ? 1 : 0, out _);

    private static Dictionary<(string Table, long Id), string?> Now(SqliteConnection c, IEnumerable<Step> steps, Dictionary<string, string> columns)
    {
        var rows = new Dictionary<(string Table, long Id), string?>();
        foreach (var table in steps.GroupBy(step => step.Table))
        {
            var ids = table.Select(step => step.Id).Distinct().ToList();
            ids.ForEach(id => rows[(table.Key, id)] = null);
            var compared = string.Join(", ", columns[table.Key].Split(", ").Where(column => !_counted.Contains(column)));
            foreach (var (id, image) in c.Query($"SELECT rowid, {Image(compared, "")} FROM \"{table.Key}\" WHERE rowid IN (SELECT value FROM json_each(@ids))",
                r => (r.GetInt64(0), r.GetString(1)), ("@ids", Sql.IdArray(ids))))
            {
                rows[(table.Key, id)] = image;
            }
        }

        return rows;
    }

    // The values of a row as SQL. quote() ends a text at a zero character, and tags with several values are kept with one between them.
    private static string Image(string columns, string row) => string.Join(" || ', ' || ", columns.Split(", ").Select(column =>
        $"iif(typeof({row}{column}) = 'text', 'CAST(x''' || hex({row}{column}) || ''' AS TEXT)', quote({row}{column}))"));
}
