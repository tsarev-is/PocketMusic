namespace PocketMusic.Core.Metadata;

/// <summary>
/// A metadata service did not answer: no network, a time-out, or the repeats of 503 and 429 ran out. It is not «не найдено».
/// </summary>
public sealed class MetadataUnavailableException : Exception
{
    /// <summary>
    /// Creates the exception.
    /// </summary>
    /// <param name="message">
    /// What happened.
    /// </param>
    /// <param name="inner">
    /// The failure of the last request.
    /// </param>
    public MetadataUnavailableException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }

    /// <summary>
    /// Gets the pause the service asked for, when it told one that is too long to be waited out.
    /// </summary>
    public TimeSpan? RetryAfter { get; init; }
}
