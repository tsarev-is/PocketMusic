namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// Tells which files of the collection are being sent to other people: such a file is neither rewritten nor renamed until the transfer ends.
/// </summary>
public interface IUploadingFiles
{
    /// <summary>
    /// Raised when a transfer has ended, whatever became of it.
    /// </summary>
    event Action? TransferEnded;

    /// <summary>
    /// Tells whether a peer receives the file now or waits for it in the queue.
    /// </summary>
    /// <param name="path">
    /// Absolute path of the file.
    /// </param>
    /// <returns>
    /// <see langword="true"/> while the file has to stay as it is.
    /// </returns>
    bool IsUploading(string path);

    /// <summary>
    /// Keeps files for a change of several files at once: while they are kept, no new transfer of them begins.
    /// </summary>
    /// <param name="paths">
    /// Absolute paths of the files.
    /// </param>
    /// <returns>
    /// What ends the keeping when it is disposed, or <see langword="null"/> when a peer receives one of the files or waits for it.
    /// </returns>
    IUploadHold? TryHold(IReadOnlyCollection<string> paths);
}

/// <summary>
/// Files that are kept from peers while they change. After <see cref="Changed"/> they stay unavailable until peers are shown what the library has now.
/// </summary>
public interface IUploadHold : IDisposable
{
    /// <summary>
    /// Says that the files are about to change: what was shown to peers of them is out of date from now on.
    /// </summary>
    void Changed();
}
