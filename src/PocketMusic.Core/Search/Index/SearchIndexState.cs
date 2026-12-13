namespace PocketMusic.Core.Search.Index;

/// <summary>
/// Whether the search index is complete.
/// </summary>
/// <param name="IsBuilding">
/// <see langword="true"/> while the index is being rebuilt or the first scan of the collection is running.
/// </param>
/// <param name="Progress">
/// Share of the work done, from 0 to 1; negative when it is not known.
/// </param>
public readonly record struct SearchIndexState(bool IsBuilding, double Progress)
{
    /// <summary>
    /// The index is complete.
    /// </summary>
    public static SearchIndexState Ready { get; } = new(false, 1);
}
