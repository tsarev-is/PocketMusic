namespace PocketMusic.Core.Platform;

/// <summary>
/// Stores small string preferences shared by screens.
/// </summary>
public interface IAppSettings
{
    /// <summary>
    /// Gets a saved preference or null if the key is absent.
    /// </summary>
    string? Get(string key);

    /// <summary>
    /// Saves the preference for subsequent reads.
    /// </summary>
    void Set(string key, string value);
}
