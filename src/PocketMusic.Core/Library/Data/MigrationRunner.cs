using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace PocketMusic.Core.Library.Data;

/// <summary>
/// Applies the schema scripts embedded in the assembly (<c>Library/Migrations/NNNN_&lt;name&gt;.sql</c>) by <c>PRAGMA user_version</c>.
/// A copy of the database before migration, the rollback from it and the refusal of a newer schema belong to the
/// <c>SafeMigrator</c> wrapper of data safety.
/// </summary>
public sealed partial class MigrationRunner : IMigrationRunner
{
    private const string ResourcePrefix = "PocketMusic.Core.Library.Migrations.";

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
    /// Scripts numbered from 1 without gaps or repeats. History imports (0020) follow outbound cancellation (0019).
    /// </param>
    public MigrationRunner(IEnumerable<Migration> migrations)
    {
        _migrations = migrations.OrderBy(m => m.Version).ToList();
        for (var i = 0; i < _migrations.Count; i++)
        {
            if (_migrations[i].Version != i + 1)
            {
                throw new ArgumentException($"Migration numbers must run from 1 without gaps or repeats; found {_migrations[i].Version} at position {i + 1}.", nameof(migrations));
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

        return result.OrderBy(m => m.Version).ToList();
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
        var current = GetVersion(connection);
        return _migrations.Where(m => m.Version > current).ToList();
    }

    /// <inheritdoc />
    public Task ApplyAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        foreach (var migration in GetPending(connection))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var transaction = connection.BeginTransaction(deferred: false);
            using (var command = connection.CreateCommand())
            {
                command.CommandText = migration.Sql;
                command.ExecuteNonQuery();
            }

            using (var command = connection.CreateCommand())
            {
                command.CommandText = $"PRAGMA user_version = {migration.Version.ToString(CultureInfo.InvariantCulture)}";
                command.ExecuteNonQuery();
            }

            transaction.Commit();
        }

        return Task.CompletedTask;
    }

    [GeneratedRegex(@"^(?<version>[0-9]{4})_(?<name>[a-z0-9_]+)\.sql$")]
    private static partial Regex ScriptName();
}
