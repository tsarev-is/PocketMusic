using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Settings;

/// <summary>
/// Cached preferences with immediate change notifications and asynchronous persistence.
/// </summary>
public interface ISettingsStore
{
    /// <summary>
    /// Raised with the key name after its cached value changes.
    /// </summary>
    event Action<string>? Changed;

    /// <summary>
    /// Returns the cached preference or its default.
    /// </summary>
    T Get<T>(SettingKey<T> key);

    /// <summary>
    /// Applies a preference immediately and completes when the database write commits.
    /// </summary>
    Task SetAsync<T>(SettingKey<T> key, T value);

    /// <summary>
    /// Reads the current database and announces any preferences whose effective values changed.
    /// </summary>
    void Reload();
}

/// <summary>
/// Holds the current preferences and serializes changes through the library writer.
/// </summary>
public sealed class SettingsStore(LibraryDbWriter writer, TimeProvider clock, ILogger<SettingsStore> logger)
    : ISettingsStore, IRestoreParticipant
{
    private readonly Lock _lock = new();
    private readonly HashSet<string> _dirty = new(StringComparer.Ordinal);
    private Dictionary<string, string> _values = new(StringComparer.Ordinal);
    private TaskCompletionSource? _restore;

    /// <inheritdoc />
    public event Action<string>? Changed;

    /// <inheritdoc />
    public T Get<T>(SettingKey<T> key)
    {
        key.EnsurePublic();
        lock (_lock)
        {
            return _values.TryGetValue(key.Name, out var value) ? key.Parse(value) : key.Default;
        }
    }

    /// <inheritdoc />
    public async Task SetAsync<T>(SettingKey<T> key, T value)
    {
        key.EnsurePublic();
        var next = key.FormatOverride(value);
        Task wait;
        while (true)
        {
            lock (_lock)
            {
                if (_restore is null)
                {
                    if (_values.GetValueOrDefault(key.Name) == next && !_dirty.Contains(key.Name))
                    {
                        return;
                    }

                    if (next is null) _values.Remove(key.Name);
                    else _values[key.Name] = next;
                    _dirty.Add(key.Name);

                    // Queue this operation before notifying subscribers, but keep the write behind the notification.
                    var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    wait = PersistAsync(notified.Task, key.Name, next);
                    try
                    {
                        Notify(key.Name);
                    }
                    finally
                    {
                        notified.SetResult();
                    }
                    break;
                }
                wait = _restore.Task;
            }
            await wait.ConfigureAwait(false);
        }
        await wait.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Reload()
    {
        lock (_lock)
        {
            var next = Read();
            var changed = _values.Keys.Union(next.Keys).Where(key => _values.GetValueOrDefault(key) != next.GetValueOrDefault(key)).ToArray();
            _values = next;
            _dirty.Clear();
            foreach (var key in changed) Notify(key);
        }
    }

    Task IRestoreParticipant.BeforeSwitchAsync()
    {
        lock (_lock)
        {
            _restore = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        return Task.CompletedTask;
    }

    Task IRestoreParticipant.AfterSwitchAsync(bool switched)
    {
        lock (_lock)
        {
            try
            {
                if (switched) Reload();
            }
            finally
            {
                var ready = _restore;
                _restore = null;
                ready?.SetResult();
            }
        }
        return Task.CompletedTask;
    }

    private async Task PersistAsync(Task notified, string key, string? value)
    {
        await writer.Ready.ConfigureAwait(false);
        await writer.ExecuteAsync(connection =>
        {
            notified.GetAwaiter().GetResult();
            if (value is null)
            {
                connection.Execute("DELETE FROM app_setting WHERE key = @key", ("@key", key));
            }
            else
            {
                connection.Execute("""
                    INSERT INTO app_setting(key, value, updated_at) VALUES(@key, @value, @now)
                    ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at
                    """, ("@key", key), ("@value", value), ("@now", clock.GetUtcNow().ToUnixTimeMilliseconds()));
            }
        }).ConfigureAwait(false);
        lock (_lock)
        {
            if (_values.GetValueOrDefault(key) == value) _dirty.Remove(key);
        }
    }

    private Dictionary<string, string> Read()
    {
        if (!File.Exists(writer.Database.Path)) return new(StringComparer.Ordinal);

        // Startup only reads an existing database. Recovery and migrations still run through LibraryStartup.
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = writer.Database.Path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        connection.Open();
        if (connection.Scalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'app_setting'") == 0)
            return new(StringComparer.Ordinal);

        return connection.Query("SELECT key, value FROM app_setting", row => (Name: row.GetString(0), Value: row.GetString(1)))
            .Where(item => !Diagnostics.LogRedactor.IsSecret(item.Name))
            .Select(item => (item.Name, Value: SettingsKeys.Normalize(item.Name, item.Value)))
            .Where(item => item.Value is not null)
            .ToDictionary(item => item.Name, item => item.Value!, StringComparer.Ordinal);
    }

    private void Notify(string key)
    {
        if (Changed is not { } changed) return;
        foreach (Action<string> subscriber in changed.GetInvocationList())
        {
            try
            {
                subscriber(key);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                logger.LogWarning(exception, "A settings subscriber failed.");
            }
        }
    }
}
