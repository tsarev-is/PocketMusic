using Microsoft.Data.Sqlite;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Search;

namespace PocketMusic.Core.Library.Data;

/// <summary>
/// The library database file and its connections. Writes go only through <see cref="LibraryDbWriter"/>;
/// readers open their own pooled connections.
/// </summary>
public sealed class LibraryDatabase
{
    private readonly string _connectionString;
    private readonly string _existingOnly;

    /// <summary>
    /// Creates the factory for the database at <paramref name="path"/>; the folder is created when missing.
    /// </summary>
    /// <param name="path">
    /// Absolute path of <c>library.db</c> (on Android <c>filesDir/db/library.db</c>).
    /// </param>
    public LibraryDatabase(string path)
    {
        Path = path;
        var directory = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var settings = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = 30,
        };
        _connectionString = settings.ToString();
        settings.Mode = SqliteOpenMode.ReadWrite;
        _existingOnly = settings.ToString();
    }

    private LibraryDatabase(string path, string connectionString) => (Path, _connectionString, _existingOnly) = (path, connectionString, connectionString);

    /// <summary>
    /// The library of another process: it is only read, and no connection stays open after a read.
    /// </summary>
    /// <param name="path">
    /// Absolute path of <c>library.db</c>.
    /// </param>
    /// <returns>
    /// The factory; it creates neither the file nor its folder.
    /// </returns>
    internal static LibraryDatabase ForReading(string path) => new(path, new SqliteConnectionStringBuilder
    {
        DataSource = path,
        Mode = SqliteOpenMode.ReadOnly,
        Pooling = false,
        DefaultTimeout = 30,
    }.ToString());

    /// <summary>
    /// Absolute path of the database file.
    /// </summary>
    public string Path { get; }

    /// <summary>
    /// Closes the idle pooled connections to this database and to no other.
    /// </summary>
    internal void ClearPool()
    {
        using var connection = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(connection);
    }

    /// <summary>
    /// Opens a connection for reading. Read inside a transaction (<see cref="ReadAsync{T}"/>) to see one consistent snapshot.
    /// </summary>
    /// <returns>
    /// An open connection with the library's pragmas applied.
    /// </returns>
    public SqliteConnection OpenConnection()
    {
        // While an unfinished restore keeps the library under its other name, a new empty file here would be taken for it.
        var connection = new SqliteConnection(RestoreSwitcher.IsLibraryAway(Path) ? _existingOnly : _connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        command.ExecuteNonQuery();
        SearchSql.Register(connection);
        return connection;
    }

    /// <summary>
    /// Opens the single writing connection: WAL journal, <c>synchronous = NORMAL</c>, foreign keys, busy timeout.
    /// </summary>
    /// <returns>
    /// An open connection for <see cref="LibraryDbWriter"/>.
    /// </returns>
    internal SqliteConnection OpenWriteConnection()
    {
        var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL;";
        command.ExecuteNonQuery();
        return connection;
    }

    /// <summary>
    /// Runs <paramref name="read"/> on a background thread inside a read transaction, so that all its queries see one snapshot.
    /// </summary>
    /// <typeparam name="T">
    /// Type of the result.
    /// </typeparam>
    /// <param name="read">
    /// Queries to run.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the read before it starts.
    /// </param>
    /// <returns>
    /// The result of <paramref name="read"/>.
    /// </returns>
    public Task<T> ReadAsync<T>(Func<SqliteConnection, T> read, CancellationToken cancellationToken = default)
    {
        return Task.Run(() => Read(read), cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="read"/> on the calling thread inside a read transaction.
    /// </summary>
    /// <typeparam name="T">
    /// Type of the result.
    /// </typeparam>
    /// <param name="read">
    /// Queries to run.
    /// </param>
    /// <returns>
    /// The result of <paramref name="read"/>.
    /// </returns>
    public T Read<T>(Func<SqliteConnection, T> read)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        var result = read(connection);
        transaction.Commit();
        return result;
    }
}
