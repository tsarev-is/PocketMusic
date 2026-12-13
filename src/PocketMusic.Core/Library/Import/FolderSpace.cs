namespace PocketMusic.Core.Library.Import;

/// <summary>
/// What the owner does with a found folder.
/// </summary>
public enum FolderAction
{
    /// <summary>
    /// Nothing yet: the folder is not part of the import.
    /// </summary>
    None,

    /// <summary>
    /// «Перенести в коллекцию»: publish, then delete the original.
    /// </summary>
    Move,

    /// <summary>
    /// «Скопировать в коллекцию»: publish, the original stays.
    /// </summary>
    Copy,
}

/// <summary>
/// A found folder with the owner's choice.
/// </summary>
/// <param name="Folder">
/// The folder.
/// </param>
/// <param name="Action">
/// What to do with it.
/// </param>
public sealed record FolderChoice(FoundFolder Folder, FolderAction Action);

/// <summary>
/// How much space the chosen folders need.
/// </summary>
/// <param name="NeededBytes">
/// What the choice needs, reserve included.
/// </param>
/// <param name="FreeBytes">
/// What is free.
/// </param>
/// <param name="SuggestMove">
/// Copying does not fit but moving the same folders would.
/// </param>
public sealed record FolderSpaceEstimate(long NeededBytes, long FreeBytes, bool SuggestMove)
{
    /// <summary>
    /// Whether the choice fits.
    /// </summary>
    public bool Fits => NeededBytes <= FreeBytes;
}

/// <summary>
/// The estimate of space for the folder step: a copy needs the sum of the sizes, a move only the largest file (the copy is made,
/// then the original is deleted), both with a reserve.
/// </summary>
public static class FolderSpace
{
    /// <summary>
    /// The reserve kept free: 256 MB or 5 % of what is free, whichever is larger.
    /// </summary>
    /// <param name="freeBytes">
    /// What is free.
    /// </param>
    /// <returns>
    /// The reserve in bytes.
    /// </returns>
    public static long Reserve(long freeBytes)
    {
        return Math.Max(256L * 1024 * 1024, freeBytes / 20);
    }

    /// <summary>
    /// Estimates the space for a choice.
    /// </summary>
    /// <param name="choices">
    /// The folders with their actions.
    /// </param>
    /// <param name="freeBytes">
    /// Free space of the storage.
    /// </param>
    /// <returns>
    /// What is needed, what is free, and whether moving would fit when copying does not.
    /// </returns>
    public static FolderSpaceEstimate Estimate(IReadOnlyList<FolderChoice> choices, long freeBytes, bool batchDelete = false)
    {
        var reserve = Reserve(freeBytes);
        if (batchDelete)
            return new FolderSpaceEstimate(choices.Where(c => c.Action != FolderAction.None).Sum(c => c.Folder.TotalBytes) + reserve, freeBytes, false);
        var copyBytes = choices.Where(c => c.Action == FolderAction.Copy).Sum(c => c.Folder.TotalBytes);
        var largestMove = choices.Where(c => c.Action == FolderAction.Move).Select(c => c.Folder.LargestBytes).DefaultIfEmpty(0).Max();
        var needed = copyBytes + largestMove + reserve;
        var allMoved = choices.Where(c => c.Action != FolderAction.None).Select(c => c.Folder.LargestBytes).DefaultIfEmpty(0).Max() + reserve;
        return new FolderSpaceEstimate(needed, freeBytes, needed > freeBytes && allMoved <= freeBytes);
    }
}
