using System.Net;

namespace PocketMusic.Core.Sources;

/// <summary>
/// The source limits the rate of the requests (HTTP 429), with the wait it asked for.
/// </summary>
/// <param name="retryAfter">
/// The wait of <c>Retry-After</c>, when the source named one.
/// </param>
public sealed class SourceRateLimitException(TimeSpan? retryAfter)
    : HttpRequestException("The source limits the rate of the requests.", null, HttpStatusCode.TooManyRequests)
{
    /// <summary>
    /// The wait the source asked for.
    /// </summary>
    public TimeSpan? RetryAfter { get; } = retryAfter;

    /// <summary>
    /// Finds the limit in an error or in what caused it.
    /// </summary>
    /// <param name="exception">
    /// The error.
    /// </param>
    /// <returns>
    /// The limit, or <see langword="null"/>.
    /// </returns>
    internal static SourceRateLimitException? Find(Exception? exception) =>
        exception is null ? null : exception as SourceRateLimitException ?? Find(exception.InnerException);
}
