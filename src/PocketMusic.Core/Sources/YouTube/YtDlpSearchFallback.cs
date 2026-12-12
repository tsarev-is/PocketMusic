using System.Text.Json;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Sources.YouTube;

/// <summary>
/// The reserve path of the YouTube Music search: yt-dlp lists the songs of the search page, with titles only.
/// </summary>
/// <param name="runtime">
/// The extractor runtime.
/// </param>
/// <param name="directories">
/// The folders of the app.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
public sealed class YtDlpSearchFallback(IExtractorRuntime runtime, IAppDirectories directories, ILogger<YtDlpSearchFallback> logger)
{
    private const int MaxResults = 20;

    /// <summary>
    /// The arguments of the listing.
    /// </summary>
    /// <param name="query">
    /// The owner's text.
    /// </param>
    /// <returns>
    /// The arguments for yt-dlp.
    /// </returns>
    public static IReadOnlyList<string> Arguments(string query) =>
    [
        "--flat-playlist", "--dump-single-json", "--no-warnings", "-I", "1:" + MaxResults,
        "--", "https://music.youtube.com/search?q=" + Uri.EscapeDataString(query) + "#songs",
    ];

    /// <summary>
    /// Reads the JSON that yt-dlp printed for the search page.
    /// </summary>
    /// <param name="json">
    /// The JSON.
    /// </param>
    /// <returns>
    /// The songs with titles only: no artist and no duration.
    /// </returns>
    public static IReadOnlyList<RawResult> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var results = new List<RawResult>();
        if (!doc.RootElement.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
            return results;
        foreach (var entry in entries.EnumerateArray())
        {
            var id = entry.TryGetProperty("id", out var i) ? i.GetString() : null;
            var title = entry.TryGetProperty("title", out var t) ? t.GetString() : null;
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title) || id.Length != 11)
                continue;
            results.Add(new RawResult(RawKind.Track, InnerTubeSearchParser.SourceName, id, title.Trim(), [], null, null, 1.0));
        }

        return results.DistinctBy(r => r.Id).ToList();
    }

    /// <summary>
    /// Runs the listing.
    /// </summary>
    /// <param name="query">
    /// The owner's text.
    /// </param>
    /// <param name="intent">
    /// The label of the trigger.
    /// </param>
    /// <param name="token">
    /// Cancels the run.
    /// </param>
    /// <returns>
    /// The songs; empty when yt-dlp printed nothing readable.
    /// </returns>
    public async Task<IReadOnlyList<RawResult>> SearchAsync(string query, OutboundIntent intent, CancellationToken token)
    {
        var staging = Path.Combine(directories.StagingDirectory, "search");
        Directory.CreateDirectory(staging);
        try
        {
            await foreach (var line in runtime.RunAsync(intent, OutboundProvider.YouTubeMusic, Arguments(query), staging, runtime.ActiveVersion.Id, token)
                .ConfigureAwait(false))
            {
                if (line.Stream == ExtractorStream.Stdout && line.Text.StartsWith('{'))
                    return Parse(line.Text);
            }
        }
        catch (JsonException ex)
        {
            logger.LogDebug("The listing of yt-dlp is not JSON ({ErrorType}).", ex.GetType().Name);
        }

        return [];
    }
}
