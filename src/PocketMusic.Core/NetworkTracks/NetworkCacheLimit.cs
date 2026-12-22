using PocketMusic.Core.Settings;

namespace PocketMusic.Core.NetworkTracks;

/// <summary>
/// Keeps the stream cache within «Запас новой музыки»: a smaller limit evicts what is above it at once.
/// </summary>
public sealed class NetworkCacheLimit : IDisposable
{
    private readonly ISettingsStore _settings;
    private readonly INetworkTrackCache _cache;
    private readonly Lock _lock = new();

    /// <summary>
    /// Applies the limit and begins to follow the setting.
    /// </summary>
    /// <param name="settings">
    /// The store of the setting.
    /// </param>
    /// <param name="cache">
    /// The cache.
    /// </param>
    public NetworkCacheLimit(ISettingsStore settings, INetworkTrackCache cache)
    {
        (_settings, _cache) = (settings, cache);
        settings.Changed += OnChanged;
        Pending = ApplyAsync();
    }

    /// <summary>
    /// The last change of the limit, which removes files.
    /// </summary>
    public Task Pending { get; private set; }

    /// <summary>
    /// Counts the tracks that play at once, away from the caller: the first question opens the cache.
    /// </summary>
    /// <returns>
    /// How many whole streams are here.
    /// </returns>
    public Task<int> CountReadyAsync() => Task.Run(() => _cache.Whole().Count);

    /// <inheritdoc />
    public void Dispose() => _settings.Changed -= OnChanged;

    private void OnChanged(string key)
    {
        if (key == NetworkTrackSettings.CacheLimit.Name)
        {
            Pending = ApplyAsync();
        }
    }

    // Of two quick changes the second may come first: each applies what is set when its turn comes, so the last one always wins.
    private Task ApplyAsync() => Task.Run(() =>
    {
        lock (_lock)
        {
            _cache.SetLimit(_settings.Get(NetworkTrackSettings.CacheLimit) * 1024L * 1024);
        }
    });
}
