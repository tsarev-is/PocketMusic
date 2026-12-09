using Microsoft.Data.Sqlite;

namespace PocketMusic.Core.Library.Data;

/// <summary>
/// One schema script <c>NNNN_&lt;name&gt;.sql</c>.
/// </summary>
/// <param name="Version">
/// Number of the script; <c>PRAGMA user_version</c> equals it after the script is applied.
/// </param>
/// <param name="Name">
/// Name part of the file name.
/// </param>
/// <param name="Sql">
/// Statements of the script.
/// </param>
public sealed record Migration(int Version, string Name, string Sql);

/// <summary>
/// Brings the library schema forward to the latest version; never backwards.
/// </summary>
public interface IMigrationRunner
{
    /// <summary>
    /// Version of the newest script.
    /// </summary>
    int LatestVersion { get; }

    /// <summary>
    /// Scripts newer than the database's <c>user_version</c>, in order.
    /// </summary>
    /// <param name="connection">
    /// Open connection to the database.
    /// </param>
    /// <returns>
    /// The scripts still to apply.
    /// </returns>
    IReadOnlyList<Migration> GetPending(SqliteConnection connection);

    /// <summary>
    /// Applies the pending scripts one by one, each in its own transaction together with its <c>user_version</c>.
    /// </summary>
    /// <param name="connection">
    /// Open writing connection.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops before the next script.
    /// </param>
    /// <returns>
    /// A task that completes when every script is applied; a failing script is rolled back and its exception rethrown.
    /// </returns>
    Task ApplyAsync(SqliteConnection connection, CancellationToken cancellationToken);
}
