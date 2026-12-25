using System.Text.Json;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Sources.YouTube;

/// <summary>
/// Reads lists of YouTube with the extractor: titles, durations and IDs, no page of a video is opened.
/// </summary>
/// <param name="runtime">
/// The extractor runtime.
/// </param>
/// <param name="directories">
/// The folders of the app.
/// </param>
/// <param name="folder">
/// The folder in staging the extractor works in.
/// </param>
internal sealed class YouTubeListing(IExtractorRuntime runtime, IAppDirectories directories, string folder)
{
    /// <summary>
    /// What came of a listing.
    /// </summary>
    /// <param name="Pages">
    /// The lists that were read.
    /// </param>
    /// <param name="Error">
    /// The last error line of the extractor, or <see langword="null"/>.
    /// </param>
    /// <param name="Failure">
    /// Why the listing ended before its end: it took too long, or the extractor gave up some of the lists; <see langword="null"/> otherwise.
    /// </param>
    internal sealed record Answer(IReadOnlyList<JsonElement> Pages, string? Error, Exception? Failure);

    internal async Task<Answer> ReadAsync(IReadOnlyList<string> urls, OutboundIntent intent, OutboundProvider provider, TimeSpan patience,
        CancellationToken token, IReadOnlyList<string>? options = null)
    {
        await runtime.EnsureReadyAsync(token).ConfigureAwait(false);
        var pages = new List<JsonElement>();
        string? error = null;
        var staging = Path.Combine(directories.StagingDirectory, folder);
        Directory.CreateDirectory(staging);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(patience);
        try
        {
            await foreach (var line in runtime.RunAsync(intent, provider,
                ["--flat-playlist", "--dump-single-json", "--ignore-errors", "--socket-timeout", "8",
                    "--retries", "1", "--extractor-retries", "1", .. options ?? [], "--", .. urls], staging, runtime.ActiveVersion.Id, limit.Token).ConfigureAwait(false))
            {
                if (line.Stream == ExtractorStream.Stdout && line.Text.StartsWith('{'))
                {
                    using var doc = JsonDocument.Parse(line.Text);
                    pages.Add(doc.RootElement.Clone());
                }
                else if (line.Text.StartsWith("ERROR:", StringComparison.Ordinal))
                {
                    error = line.Text;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException && !token.IsCancellationRequested || ex is ExtractorProcessException)
        {
            return new(pages, error, ex);
        }
        return new(pages, error, null);
    }
}
