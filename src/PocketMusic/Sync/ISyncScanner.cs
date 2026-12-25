namespace PocketMusic.Sync;

/// <summary>
/// How a scan ended.
/// </summary>
public enum SyncScanEnd
{
    /// <summary>
    /// A code was read.
    /// </summary>
    Read,

    /// <summary>
    /// The owner went back.
    /// </summary>
    Closed,

    /// <summary>
    /// The camera is not allowed.
    /// </summary>
    Denied,

    /// <summary>
    /// The camera does not work.
    /// </summary>
    Failed,
}

/// <summary>
/// Reads the code of a computer with the camera; a device without one has none.
/// </summary>
public interface ISyncScanner
{
    /// <summary>
    /// Opens the camera until a code is seen or the owner goes back. The permission is asked for here.
    /// </summary>
    /// <returns>
    /// How it ended, and the text of the code.
    /// </returns>
    Task<(SyncScanEnd End, string? Text)> ScanAsync();
}
