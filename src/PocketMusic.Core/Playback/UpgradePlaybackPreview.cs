using Microsoft.Data.Sqlite;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Playback;

/// <summary>
/// Reads the last committed library during the folder gate, without opening a writer or completing a pending restore.
/// </summary>
internal static class UpgradePlaybackPreview
{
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
