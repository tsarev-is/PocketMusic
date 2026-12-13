namespace PocketMusic.Core.Library.Import;

/// <summary>
/// A sent file that is a better copy of a track of the library waits for the owner instead of being published («Присланный файл как
/// кандидат замены»).
/// </summary>
public interface IImportCandidates
{
    /// <summary>
    /// Takes the staged file of an item over when it is a better copy of one track of the library: it moves to its own staging.
    /// </summary>
    /// <param name="item">
    /// The item, before its publication.
    /// </param>
    /// <param name="token">
    /// Stops the work.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the file is held and must not be published.
    /// </returns>
    Task<bool> HoldAsync(ImportItem item, CancellationToken token);

    /// <summary>
    /// Hands the files held from a finished batch to the logical replace journal: an album covered whole as one group, other tracks one by
    /// one. A file the check finds to be another recording is released to be published as a new track.
    /// </summary>
    /// <param name="batchId">
    /// The batch.
    /// </param>
    /// <param name="token">
    /// Stops the work.
    /// </param>
    /// <returns>
    /// The released items and their files, already back in the queue in the transaction of their release.
    /// </returns>
    Task<IReadOnlyList<(long ItemId, string Path)>> SubmitAsync(long batchId, CancellationToken token);

    /// <summary>
    /// The number of files of a batch that wait for the owner.
    /// </summary>
    /// <param name="batchId">
    /// The batch.
    /// </param>
    /// <returns>
    /// The count.
    /// </returns>
    Task<int> WaitingAsync(long batchId);
}
