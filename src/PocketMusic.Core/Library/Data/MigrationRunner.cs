using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace PocketMusic.Core.Library.Data;

/// <summary>
/// Applies the embedded schema scripts and records their stable names in <c>schema_migration</c>.
/// <c>PRAGMA user_version</c> holds the highest applied number. A database without a migration record
/// is assumed to have run every script up to that version. <c>SafeMigrator</c> handles backups,
/// rollback and refusal of a newer schema.
/// </summary>
public sealed partial class MigrationRunner : IMigrationRunner
{
    /// <summary>
    /// The table that records the applied scripts.
    /// </summary>
    public const string RecordTable = "schema_migration";

    private const string ResourcePrefix = "PocketMusic.Core.Library.Migrations.";

    // The history of a development build that held numbers 16 and 17 with empty scripts (see AppliedVersions).
    private const int PlaceholderHistoryVersion = 18;
    private const int PlaceholderHistoryFirst = 16;
    private const string PlaceholderHistoryLyrics = "lyrics_and_credits";

    private readonly IReadOnlyList<Migration> _migrations;

    /// <summary>
    /// Creates the runner over the scripts embedded in PocketMusic.Core.
    /// </summary>
    public MigrationRunner()
        : this(LoadEmbedded())
    {
    }

    /// <summary>
    /// Creates the runner over the given scripts.
    /// </summary>
    /// <param name="migrations">
    /// Ordered scripts with distinct numbers and names, starting at version 1.
    /// </param>
    public MigrationRunner(IEnumerable<Migration> migrations)
    {
        _migrations = migrations.OrderBy(m => m.Version).ToList();
        if (_migrations.Count > 0 && _migrations[0].Version != 1)
        {
            throw new ArgumentException($"Migration numbers must start at 1; found {_migrations[0].Version}.", nameof(migrations));
        }

        if (_migrations.Select(m => m.Name).Distinct(StringComparer.Ordinal).Count() != _migrations.Count)
        {
            throw new ArgumentException("Migration names must be unique.", nameof(migrations));
        }

        for (var i = 1; i < _migrations.Count; i++)
        {
            if (_migrations[i].Version <= _migrations[i - 1].Version)
            {
                throw new ArgumentException($"Migration numbers must increase; found {_migrations[i].Version} after {_migrations[i - 1].Version}.", nameof(migrations));
            }
        }
    }

    /// <inheritdoc />
    public int LatestVersion => _migrations.Count == 0 ? 0 : _migrations[^1].Version;

    /// <summary>
    /// Reads the scripts embedded in PocketMusic.Core.
    /// </summary>
    /// <returns>
    /// The scripts in the order of their numbers.
    /// </returns>
    public static IReadOnlyList<Migration> LoadEmbedded()
    {
        var assembly = typeof(MigrationRunner).Assembly;
        var result = new List<Migration>();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal)))
        {
            var match = ScriptName().Match(name[ResourcePrefix.Length..]);
            if (!match.Success)
            {
                throw new InvalidOperationException($"Migration resource '{name}' is not named NNNN_<name>.sql.");
            }

            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            result.Add(new Migration(int.Parse(match.Groups["version"].Value, CultureInfo.InvariantCulture), match.Groups["name"].Value, reader.ReadToEnd()));
        }

        return ValidateBundledOrder(result);
    }

    internal static IReadOnlyList<Migration> ValidateBundledOrder(IEnumerable<Migration> migrations)
    {
        var ordered = migrations.OrderBy(m => m.Version).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            if (ordered[i].Version != i + 1)
                throw new ArgumentException($"Bundled migrations must be consecutive; expected {i + 1}, found {ordered[i].Version}.", nameof(migrations));
        }

        return ordered;
    }

    /// <summary>
    /// Reads <c>PRAGMA user_version</c>.
    /// </summary>
    /// <param name="connection">
    /// Open connection.
    /// </param>
    /// <returns>
    /// The schema version written in the database.
    /// </returns>
    public static int GetVersion(SqliteConnection connection)
    {
        return connection.Scalar<int>("PRAGMA user_version");
    }

    /// <inheritdoc />
    public IReadOnlyList<Migration> GetPending(SqliteConnection connection)
    {
        var applied = AppliedVersions(connection);
        return _migrations.Where(m => !applied.Contains(m.Version)).ToList();
    }

    /// <inheritdoc />
    public Task ApplyAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        // Upgrade and restore can open SQLite directly. The title index needs the same function as a library writer.
        Search.SearchSql.Register(connection);
        EnsureRecord(connection);
        foreach (var migration in GetPending(connection))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var transaction = connection.BeginTransaction(deferred: false);
            using (var command = connection.CreateCommand())
            {
                command.CommandText = migration.Sql;
                command.ExecuteNonQuery();
            }

            if (migration.Name == "m3_leftovers")
                Indexing.ArtistMerge.Flush(connection, null);

            connection.Execute(
                $"INSERT OR REPLACE INTO {RecordTable} (version, name) VALUES (@v, @n)", ("@v", migration.Version), ("@n", migration.Name));

            // user_version is the highest applied number: a script that arrives late does not lower it.
            var version = Math.Max(GetVersion(connection), migration.Version);
            using (var command = connection.CreateCommand())
            {
                command.CommandText = $"PRAGMA user_version = {version.ToString(CultureInfo.InvariantCulture)}";
                command.ExecuteNonQuery();
            }

            transaction.Commit();
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Reads the numbers of the scripts the database has run.
    /// </summary>
    /// <param name="connection">
    /// An open connection; nothing is written.
    /// </param>
    /// <returns>
    /// The numbers from the record, or, for a database from before the record, what its <c>user_version</c> tells.
    /// </returns>
    public IReadOnlySet<int> AppliedVersions(SqliteConnection connection)
    {
        var current = GetVersion(connection);
        if (HasTable(connection, RecordTable))
        {
            var recorded = connection.Query($"SELECT name FROM {RecordTable}", r => r.GetString(0)).ToHashSet(StringComparer.Ordinal);

            // An empty record in a database that has a schema is a record that was lost (a table emptied by a restore): the
            // database is read like one from before the record, never as one that has run nothing.
            if (recorded.Count > 0 || current == 0)
            {
                // Branch integration may renumber a script. Its stable name identifies the applied SQL.
                return _migrations.Where(m => recorded.Contains(m.Name)).Select(m => m.Version).ToHashSet();
            }
        }

        if (current == PlaceholderHistoryVersion && HasColumn(connection, "lyrics", "outcome"))
        {
            // A development build of lyrics and credits from before the record held the numbers 16 and 17 with empty scripts
            // and ran the lyrics script as number 18. Such a database has run the scripts up to 15 and the lyrics script; the real
            // scripts from 16 on are still to come.
            return _migrations.Where(m => m.Version < PlaceholderHistoryFirst || m.Name == PlaceholderHistoryLyrics).Select(m => m.Version).ToHashSet();
        }

        return _migrations.Where(m => m.Version <= current).Select(m => m.Version).ToHashSet();
    }

    /// <summary>
    /// Creates the record of applied scripts, and fills it for a database from before the record.
    /// </summary>
    private void EnsureRecord(SqliteConnection connection)
    {
        var applied = AppliedVersions(connection);
        using var transaction = connection.BeginTransaction(deferred: false);
        connection.Execute($"CREATE TABLE IF NOT EXISTS {RecordTable} (version INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        foreach (var migration in _migrations.Where(m => applied.Contains(m.Version)))
        {
            connection.Execute($"DELETE FROM {RecordTable} WHERE name=@n AND version<>@v", ("@v", migration.Version), ("@n", migration.Name));
            connection.Execute($"INSERT OR REPLACE INTO {RecordTable} (version, name) VALUES (@v, @n)", ("@v", migration.Version), ("@n", migration.Name));
        }

        if (applied.Count > 0 && applied.Max() > GetVersion(connection))
            connection.Execute($"PRAGMA user_version = {applied.Max().ToString(CultureInfo.InvariantCulture)}");
        transaction.Commit();
    }

    private static bool HasTable(SqliteConnection connection, string table) =>
        connection.Scalar<long>("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = @n", ("@n", table)) > 0;

    private static bool HasColumn(SqliteConnection connection, string table, string column) =>
        connection.Scalar<long>("SELECT count(*) FROM pragma_table_info(@t) WHERE name = @c", ("@t", table), ("@c", column)) > 0;

    [GeneratedRegex(@"^(?<version>[0-9]{4})_(?<name>[a-z0-9_]+)\.sql$")]
    private static partial Regex ScriptName();
}
