using System.Text.Json;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Matching;

namespace PocketMusic.Core.Upgrades;

/// <summary>
/// The stream yt-dlp would download for an element of YouTube Music.
/// </summary>
/// <param name="FormatId">
/// The format.
/// </param>
/// <param name="Quality">
/// What the source declares.
/// </param>
/// <param name="Size">
/// The size of the file, if declared.
/// </param>
/// <param name="DurationMs">
/// The length, if declared.
/// </param>
public sealed record ProbedStream(string FormatId, QualityFacts Quality, long? Size, long? DurationMs);

/// <summary>
/// A look at a candidate that failed.
/// </summary>
public sealed class UpgradeProbeException(EngineError error, string code) : IOException("The look at a candidate failed: " + code.Split('\n')[0] + ".")
{
    /// <summary>
    /// The kind of the failure.
    /// </summary>
    public EngineError Error { get; } = error;

    /// <summary>
    /// Whether the source wants fewer requests, whatever is asked for.
    /// </summary>
    public bool RateLimited { get; } = YtDlpProtocol.IsRateLimit(code);

    /// <summary>
    /// How long the source asked to wait, when it did.
    /// </summary>
    public TimeSpan? RetryAfter { get; init; }
}

/// <summary>
/// Looks at the streams of a candidate without downloading it: the first of the two separate yt-dlp processes of an upgrade.
/// </summary>
public interface IUpgradeProbe
{
    /// <summary>
    /// Asks for the stream of an element.
    /// </summary>
    /// <param name="videoId">
    /// The element.
    /// </param>
    /// <param name="intent">
    /// The permission of the request.
    /// </param>
    /// <param name="token">
    /// Stops the process.
    /// </param>
    /// <returns>
    /// The stream, or <see langword="null"/> when the element has no audio stream the app takes.
    /// </returns>
    Task<ProbedStream?> LookAsync(string videoId, OutboundIntent intent, CancellationToken token);
}

/// <summary>
/// The look at the streams through the extractor.
/// </summary>
public sealed class UpgradeProbe(IExtractorRuntime runtime, IAppDirectories directories, ILogger<UpgradeProbe> logger) : IUpgradeProbe
{
    /// <summary>
    /// The address of an element of YouTube Music.
    /// </summary>
    /// <param name="videoId">
    /// The element.
    /// </param>
    /// <returns>
    /// The address.
    /// </returns>
    public static string Address(string videoId) => "https://music.youtube.com/watch?v=" + videoId;

    /// <summary>
    /// The command line: the formats of an ordinary download, nothing is downloaded.
    /// </summary>
    /// <param name="videoId">
    /// The element.
    /// </param>
    /// <returns>
    /// The arguments.
    /// </returns>
    public static IReadOnlyList<string> Arguments(string videoId) =>
    [
        "--simulate", "--no-playlist", "--no-warnings", "-f", YtDlpProtocol.DefaultFormat, "-S", "abr",
        "--print", "%(.{webpage_url,format_id,acodec,abr,filesize,filesize_approx,duration})j", "--", Address(videoId),
    ];

    /// <inheritdoc />
    public async Task<ProbedStream?> LookAsync(string videoId, OutboundIntent intent, CancellationToken token)
    {
        var staging = Path.Combine(directories.StagingDirectory, "upgrade-probe");
        Directory.CreateDirectory(staging);
        ItemFailed? failed = null;
        TimeSpan? retryAfter = null;
        ProbedStream? stream = null;
        try
        {
            await foreach (var line in runtime.RunAsync(intent, OutboundProvider.YouTubeMusic, Arguments(videoId), staging, runtime.ActiveVersion.Id, token)
                .ConfigureAwait(false))
            {
                if (line.Stream == ExtractorStream.Stdout && YtDlpProtocol.RetryAfter(line.Text) is { } wait)
                    retryAfter = wait > retryAfter ? wait : retryAfter ?? wait;
                else if (line.Stream == ExtractorStream.Stdout && line.Text.StartsWith('{'))
                    stream = Parse(line.Text);
                else if (YtDlpProtocol.Parse(line.Text, line.Stream == ExtractorStream.Stderr) is ItemFailed error)
                    failed = error;
            }
        }
        catch (ExtractorProcessException exception)
        {
            // A process that ended without saying why tells nothing about the candidate: it is looked at again later.
            failed ??= new ItemFailed(EngineError.Other, "exit_" + exception.ExitCode);
        }
        catch (JsonException exception)
        {
            logger.LogWarning(exception, "The streams of a candidate could not be read.");
            failed = new ItemFailed(EngineError.ExtractorBroken, "json");
        }

        if (stream is not null)
            return stream;
        return failed switch
        {
            null or { Error: EngineError.FormatUnsupported or EngineError.Unavailable or EngineError.Protected or EngineError.AgeRestricted
                or EngineError.Live or EngineError.SignInRequired or EngineError.RegionRestricted } => null,
            // An address the app does not talk to: this element has nothing for it.
            { Error: EngineError.Blocked } when !YtDlpProtocol.IsRateLimit(failed.Code) => null,
            _ => throw new UpgradeProbeException(failed.Error, failed.Code) { RetryAfter = retryAfter },
        };
    }

    internal static ProbedStream? Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (Text("format_id") is not { } format || !DownloadRepairTarget.IsFormat(format) || Text("acodec") is not { } codec)
            return null;
        var name = codec.StartsWith("mp4a", StringComparison.OrdinalIgnoreCase) ? "aac" : codec.ToLowerInvariant();
        return new ProbedStream(format, new QualityFacts(name, Number("abr")) { Evidence = QualityEvidence.Declared },
            (long?)(Number("filesize") ?? Number("filesize_approx")), (long?)(Number("duration") * 1000));

        string? Text(string property) => root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        double? Number(string property) => root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;
    }
}
