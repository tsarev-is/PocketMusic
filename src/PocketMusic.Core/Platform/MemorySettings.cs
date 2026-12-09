namespace PocketMusic.Core.Platform;

/// <summary>
/// Keeps preferences in memory for the lifetime of the instance.
/// </summary>
public sealed class MemorySettings : IAppSettings
{
    private readonly Dictionary<string, string> values = [];

    /// <summary>
    /// Returns the stored string or null when the key is absent.
    /// </summary>
    public string? Get(string key) => values.GetValueOrDefault(key);

    /// <summary>
    /// Stores a string for the lifetime of this instance.
    /// </summary>
    public void Set(string key, string value) => values[key] = value;
}
