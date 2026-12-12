namespace PocketMusic.Core.Acquisition;

/// <summary>
/// Which jobs a caller of the executor runs: each job of the system has its own, because each waits for something else.
/// </summary>
[Flags]
public enum DownloadScope
{
    /// <summary>
    /// None.
    /// </summary>
    None = 0,

    /// <summary>
    /// The downloads of subscriptions.
    /// </summary>
    Subscriptions = 1,

    /// <summary>
    /// Downloads whose files are on the phone already and need no network.
    /// </summary>
    Local = 2,

    /// <summary>
    /// The downloads the owner asked for.
    /// </summary>
    Owner = 4,

    /// <summary>
    /// Every download.
    /// </summary>
    All = Subscriptions | Local | Owner,
}
