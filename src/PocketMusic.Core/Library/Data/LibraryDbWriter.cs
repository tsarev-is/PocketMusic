using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace PocketMusic.Core.Library.Data;

/// <summary>
/// The only write path into the library database: one consumer of a queue, one connection, every operation in its own
/// <c>BEGIN IMMEDIATE</c> transaction. Callers never touch the writing connection directly.
/// </summary>
public sealed class LibraryDbWriter : IAsyncDisposable
{
    private readonly LibraryDatabase _database;
    private readonly ILogger<LibraryDbWriter> _logger;
    private readonly Channel<WriteItem> _queue = Channel.CreateUnbounded<WriteItem>(new UnboundedChannelOptions { SingleReader = true });
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _startLock = new();
    private Task? _consumer;

    public LibraryDbWriter(LibraryDatabase database, ILogger<LibraryDbWriter> logger)
    {
        _database = database;
        _logger = logger;
    }

    /// <summary>
    /// Completes once the schema has been brought to the current version by <see cref="MigrateAsync"/>.
    /// </summary>
    public Task Ready => _ready.Task;

    /// <summary>
    /// The database this writer writes to.
    /// </summary>
    public LibraryDatabase Database => _database;

    /// <summary>
    /// Applies pending migrations on the writing connection; each script runs in its own transaction.
    /// </summary>
    /// <param name="migrations">
    /// The migration runner.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops before the next script.
    /// </param>
    /// <returns>
    /// A task that completes when the schema is current; <see cref="Ready"/> completes with it.
    /// </returns>
    public async Task MigrateAsync(IMigrationRunner migrations, CancellationToken cancellationToken = default)
    {
        try
        {
            await EnqueueAsync<bool>(async connection =>
            {
                await migrations.ApplyAsync(connection, cancellationToken).ConfigureAwait(false);
                return true;
            }, cancellationToken).ConfigureAwait(false);
            _ready.TrySetResult();
        }
        catch (Exception exception)
        {
            _ready.TrySetException(exception);
            throw;
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/> in one write transaction; an exception rolls it back and is rethrown to the caller.
    /// </summary>
    /// <typeparam name="T">
    /// Type of the result.
    /// </typeparam>
    /// <param name="work">
    /// Statements to run on the writing connection.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the operation while it waits in the queue.
    /// </param>
    /// <returns>
    /// The result of <paramref name="work"/> after the commit.
    /// </returns>
    public Task<T> ExecuteAsync<T>(Func<SqliteConnection, T> work, CancellationToken cancellationToken = default)
    {
        return EnqueueAsync(connection =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var transaction = connection.BeginTransaction(deferred: false);
            var result = work(connection);
            transaction.Commit();
            return Task.FromResult(result);
        }, cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="work"/> in one write transaction.
    /// </summary>
    /// <param name="work">
    /// Statements to run on the writing connection.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels the operation while it waits in the queue.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    public Task ExecuteAsync(Action<SqliteConnection> work, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(connection =>
        {
            work(connection);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        if (_consumer is not null)
        {
            await _consumer.ConfigureAwait(false);
        }
    }

    private Task<T> EnqueueAsync<T>(Func<SqliteConnection, Task<T>> work, CancellationToken cancellationToken)
    {
        EnsureStarted();
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
        if (!_queue.Writer.TryWrite(new WriteItem(Run, exception => completion.TrySetException(exception))))
        {
            registration.Dispose();
            throw new ObjectDisposedException(nameof(LibraryDbWriter));
        }

        return completion.Task;

        async Task Run(SqliteConnection connection)
        {
            try
            {
                if (completion.Task.IsCompleted)
                {
                    return;
                }

                var result = await work(connection).ConfigureAwait(false);
                completion.TrySetResult(result);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                completion.TrySetCanceled(cancellationToken);
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
            finally
            {
                registration.Dispose();
            }
        }
    }

    private void EnsureStarted()
    {
        lock (_startLock)
        {
            _consumer ??= Task.Factory.StartNew(ConsumeAsync, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
        }
    }

    private async Task ConsumeAsync()
    {
        SqliteConnection? connection = null;
        try
        {
            await foreach (var item in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    connection ??= _database.OpenWriteConnection();
                }
                catch (Exception exception)
                {
                    _logger.LogError(exception, "The library database could not be opened for writing.");
                    item.Fail(exception);
                    continue;
                }

                await item.Run(connection).ConfigureAwait(false);
            }
        }
        finally
        {
            connection?.Dispose();
        }
    }

    private sealed record WriteItem(Func<SqliteConnection, Task> Run, Action<Exception> Fail);
}
