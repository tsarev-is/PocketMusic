namespace PocketMusic.Core.Sources.SoundCloud;

/// <summary>
/// Why a request to SoundCloud failed (the classes of errors of a source).
/// </summary>
public enum SoundCloudError
{
    /// <summary>
    /// The connection breaks or is refused the way a block of the provider does: «недоступен из текущей сети».
    /// </summary>
    Blocked,

    /// <summary>
    /// SoundCloud kept answering 429 or 5xx within the time of the operation, or refused the new key too: «не ответил».
    /// </summary>
    NoAnswer,

    /// <summary>
    /// The item is gone: a deleted track, a closed account.
    /// </summary>
    NotFound,

    /// <summary>
    /// The answer has a shape the adapter does not understand.
    /// </summary>
    Broken,

    /// <summary>
    /// The page of the site has no key of the web API: the site changed.
    /// </summary>
    SiteChanged,

    /// <summary>
    /// The owner switched SoundCloud off.
    /// </summary>
    Disabled,

    /// <summary>
    /// The operation waits for Wi-Fi.
    /// </summary>
    WifiRequired,
}

/// <summary>
/// A request to SoundCloud failed.
/// </summary>
/// <param name="error">
/// The class of the error.
/// </param>
/// <param name="code">
/// A short technical code for «Подробности» and the log.
/// </param>
/// <param name="inner">
/// The error that caused it.
/// </param>
public sealed class SoundCloudException(SoundCloudError error, string code, Exception? inner = null)
    : Exception("SoundCloud: " + error + " (" + code + ").", inner)
{
    /// <summary>
    /// The class of the error.
    /// </summary>
    public SoundCloudError Error { get; } = error;

    /// <summary>
    /// The technical code.
    /// </summary>
    public string Code { get; } = code;

    /// <summary>
    /// The reason the search line shows for this error.
    /// </summary>
    public SourceFailure Failure => Error switch
    {
        SoundCloudError.Blocked => SourceFailure.Blocked,
        SoundCloudError.NoAnswer => SourceFailure.NoAnswer,
        SoundCloudError.SiteChanged => SourceFailure.SiteChanged,
        SoundCloudError.Disabled => SourceFailure.Disabled,
        SoundCloudError.WifiRequired => SourceFailure.Unreachable,
        _ => SourceFailure.Broken,
    };
}
