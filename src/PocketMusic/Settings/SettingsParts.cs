namespace PocketMusic.Settings;

/// <summary>
/// What a page of the settings shows and therefore reads while it is open.
/// </summary>
[Flags]
public enum SettingsParts
{
    /// <summary>
    /// Only the stored preferences.
    /// </summary>
    None = 0,

    /// <summary>
    /// The size of the collection, the free space, the trash and the hidden items.
    /// </summary>
    Usage = 1,

    /// <summary>
    /// The size of the cache.
    /// </summary>
    Cache = 2,

    /// <summary>
    /// The counts of missing and small covers.
    /// </summary>
    Covers = 4,

    /// <summary>
    /// The progress of the analysis.
    /// </summary>
    Analysis = 8,

    /// <summary>
    /// The state of the backups.
    /// </summary>
    Backups = 16,

    /// <summary>
    /// Everything.
    /// </summary>
    All = Usage | Cache | Covers | Analysis | Backups,
}
