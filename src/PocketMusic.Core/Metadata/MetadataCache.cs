using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Metadata;

/// <summary>
/// An answer read through the cache.
/// </summary>
/// <param name="Payload">
/// The answer.
/// </param>
/// <param name="FromCache">
/// Whether it came from the cache (an answer that is current, or one that is shown while it is being refreshed).
/// </param>
/// <param name="Refresh">
/// The refresh of a cached answer whose time was up; <see langword="null"/> when nothing is refreshed.
/// </param>
public sealed record CachedAnswer(string Payload, bool FromCache, Task? Refresh);

/// <summary>
/// The answers of the metadata services kept on the phone (<c>metadata_cache</c>): within the time of an answer a repeated request
/// is served without the network, and an answer whose time is up is shown at once and refreshed.
/// </summary>
public sealed class MetadataCache(LibraryDbWriter writer, TimeProvider time, ILogger<MetadataCache> logger)
{
    /// <summary>
    /// How far ahead of the clock a stored time may be: the phone corrects its clock by a little now and then. A time further ahead was stored while the
    /// clock was wrong, and says nothing.
    /// </summary>
    internal static readonly TimeSpan ClockSkew = TimeSpan.FromHours(1);

    /// <summary>
    /// Reads an answer from the cache, or fetches and stores it.
    /// </summary>
    /// <param name="provider">
    /// The service.
    /// </param>
    /// <param name="key">
    /// The key of the request.
    /// </param>
    /// <param name="ttl">
    /// How long the answer is current; <see langword="null"/> keeps it for good.
    /// </param>
    /// <param name="fetch">
    /// Asks the service; its answer is stored.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The answer.
    /// </returns>
    public async Task<CachedAnswer> GetAsync(string provider, string key, TimeSpan? ttl, Func<CancellationToken, Task<string>> fetch, CancellationToken cancellationToken)
    {
        var cached = await TryGetAsync(provider, key, cancellationToken).ConfigureAwait(false);
        if (cached is null)
        {
            var payload = await fetch(cancellationToken).ConfigureAwait(false);
            await PutAsync(provider, key, payload, ttl, cancellationToken).ConfigureAwait(false);
            return new CachedAnswer(payload, false, null);
        }

        if (!cached.Value.IsExpired(time.GetUtcNow()))
        {
            return new CachedAnswer(cached.Value.Payload, true, null);
        }

        // The answer is shown at once; the owner of the call may wait for the refresh or leave it.
        return new CachedAnswer(cached.Value.Payload, true, RefreshAsync(provider, key, ttl, fetch));
    }

    /// <summary>
    /// Reads a stored answer without asking the service.
    /// </summary>
    /// <param name="provider">
    /// The service.
    /// </param>
    /// <param name="key">
    /// The key of the request.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The stored answer, or <see langword="null"/>.
    /// </returns>
    public async Task<StoredAnswer?> TryGetAsync(string provider, string key, CancellationToken cancellationToken = default)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var rows = await writer.Database.ReadAsync(c => c.Query(
            "SELECT payload, fetched_at, ttl FROM metadata_cache WHERE provider = @p AND key = @k",
            r => new StoredAnswer(r.GetString(0), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(1)), r.GetInt64OrNull(2) is { } ttl ? TimeSpan.FromSeconds(ttl) : null),
            ("@p", provider), ("@k", key)), cancellationToken).ConfigureAwait(false);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>
    /// Stores an answer.
    /// </summary>
    /// <param name="provider">
    /// The service.
    /// </param>
    /// <param name="key">
    /// The key of the request.
    /// </param>
    /// <param name="payload">
    /// The answer.
    /// </param>
    /// <param name="ttl">
    /// How long it is current; <see langword="null"/> keeps it for good.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// A task that completes when the answer is stored.
    /// </returns>
    public Task PutAsync(string provider, string key, string payload, TimeSpan? ttl, CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        return writer.ExecuteAsync(c => Put(c, provider, key, payload, ttl, now), cancellationToken);
    }

    /// <summary>
    /// Stores an answer inside a transaction that also writes what was made of it: the answer is not fresh without its results.
    /// </summary>
    /// <param name="connection">
    /// The write connection.
    /// </param>
    /// <param name="provider">
    /// The service.
    /// </param>
    /// <param name="key">
    /// The key of the request.
    /// </param>
    /// <param name="payload">
    /// The answer.
    /// </param>
    /// <param name="ttl">
    /// How long it is current; <see langword="null"/> keeps it for good.
    /// </param>
    /// <param name="now">
    /// The time of the answer.
    /// </param>
    internal static void Put(SqliteConnection connection, string provider, string key, string payload, TimeSpan? ttl, DateTimeOffset now) => connection.Execute(
        """
        INSERT INTO metadata_cache (provider, key, payload, fetched_at, ttl) VALUES (@p, @k, @v, @at, @ttl)
        ON CONFLICT (provider, key) DO UPDATE SET payload = excluded.payload, fetched_at = excluded.fetched_at, ttl = excluded.ttl
        """,
        ("@p", provider), ("@k", key), ("@v", payload), ("@at", now.ToUnixTimeMilliseconds()), ("@ttl", ttl is { } t ? (long)t.TotalSeconds : null));

    /// <summary>
    /// Removes an answer.
    /// </summary>
    /// <param name="provider">
    /// The service.
    /// </param>
    /// <param name="key">
    /// The key of the request.
    /// </param>
    /// <returns>
    /// A task that completes when the answer is gone.
    /// </returns>
    public Task DeleteAsync(string provider, string key)
    {
        return writer.ExecuteAsync(c => c.Execute("DELETE FROM metadata_cache WHERE provider = @p AND key = @k", ("@p", provider), ("@k", key)));
    }

    private async Task RefreshAsync(string provider, string key, TimeSpan? ttl, Func<CancellationToken, Task<string>> fetch)
    {
        try
        {
            var payload = await fetch(CancellationToken.None).ConfigureAwait(false);
            await PutAsync(provider, key, payload, ttl).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The old answer stays; the next request tries again (a service that is down or switched off, an answer that is gone).
            logger.LogInformation("The cached answer {Provider}/{Kind} could not be refreshed ({ErrorType}).", provider, key.Split(':')[0], exception.GetType().Name);
        }
    }
}

/// <summary>
/// A stored answer with its age.
/// </summary>
/// <param name="Payload">
/// The answer.
/// </param>
/// <param name="FetchedAt">
/// When it was received.
/// </param>
/// <param name="Ttl">
/// How long it is current; <see langword="null"/> for good.
/// </param>
public readonly record struct StoredAnswer(string Payload, DateTimeOffset FetchedAt, TimeSpan? Ttl)
{
    /// <summary>
    /// Tells whether the time of the answer is up.
    /// </summary>
    /// <param name="now">
    /// The current time.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the answer should be refreshed.
    /// </returns>
    public bool IsExpired(DateTimeOffset now) => Ttl is { } ttl && (now - FetchedAt >= ttl || FetchedAt - now > MetadataCache.ClockSkew);
}
