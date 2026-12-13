using Microsoft.Data.Sqlite;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.DataSafety.Migrations;

/// <summary>
/// Reads the last committed library during the folder gate, without opening a writer or completing a pending restore.
/// </summary>
internal static class UpgradeDatabasePreview
{
    internal static bool RequiresFolderGrant(LibraryDatabase database)
    {
        if (File.Exists(Path.Combine(Path.GetDirectoryName(database.Path)!, RestoreSwitcher.StateFileName))) return true;
        if (!File.Exists(database.Path)) return false;
        // 0.3.0 (schema 19) was the last release with all-files access.
        return Read(database, MigrationRunner.GetVersion) <= 19;
    }

    internal static T Read<T>(LibraryDatabase database, Func<SqliteConnection, T> read)
    {
        var path = RestoreSwitcher.CommittedDatabasePath(database.Path);
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        connection.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var result = read(connection);
        transaction.Commit();
        return result;
    }
}
