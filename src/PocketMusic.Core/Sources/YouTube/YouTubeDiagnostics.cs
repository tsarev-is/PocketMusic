using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Sources.YouTube;

/// <summary>
/// Only fixed adapter labels and failure metadata cross the logging boundary. Never pass the exception
/// itself to a logger: the message and inner exceptions may contain a request or a response.
/// </summary>
internal static class YouTubeDiagnostics
{
    internal const string Search = "SRC-YTM-SEARCH";
    internal const string Catalog = "SRC-YTM-CATALOG";

    internal static bool IsFailure(Exception error, CancellationToken token) => !token.IsCancellationRequested &&
        error is HttpRequestException or IOException or OperationCanceledException or TimeoutException or JsonException
            or InnerTubeFormatException or InvalidOperationException or FormatException or SourceSearchException;

    internal static string Class(Exception error) => error switch
    {
        OutboundServiceDisabledException or SourceSearchException { Failure: SourceFailure.Disabled } => "Disabled",
        OutboundWifiRequiredException => "WifiRequired",
        OutboundBlockedException or HttpRequestException { StatusCode: HttpStatusCode.UnavailableForLegalReasons or HttpStatusCode.Forbidden } => "Blocked",
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => "RateLimited",
        OperationCanceledException or TimeoutException or IOException { InnerException: OperationCanceledException } or HttpRequestException { StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout } => "Timeout",
        HttpRequestException or IOException or SourceSearchException { Failure: SourceFailure.Unreachable } => "Unreachable",
        _ => "Broken",
    };

    internal static void Write(ILogger logger, string code, string part, Exception error, long started, int count = 1, int? status = null)
    {
        var failure = Class(error);
        var level = failure is "Disabled" or "WifiRequired" ? LogLevel.Information : LogLevel.Warning;
        if (error is HttpRequestException { StatusCode: { } http }) status = (int)http;
        var retry = (error as SourceRateLimitException)?.RetryAfter?.TotalSeconds;
        // Method names only, without arguments, file paths or exception text.
        var stack = failure == "Broken" ? string.Join(" | ", new StackTrace(error, false).ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('(')[0]).Take(12)) : "";
        logger.Log(level, "{Code} {Part} class={Failure} status={Status} type={ErrorType} durationMs={DurationMs} Retry-After={RetryAfter} {Stack} count={Count}",
            code, part, failure, status, error.GetType().Name, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, retry, stack, count);
    }
}
