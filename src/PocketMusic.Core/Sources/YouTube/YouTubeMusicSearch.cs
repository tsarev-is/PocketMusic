using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Sources.YouTube;

/// <summary>
/// The search of YouTube Music: a narrow InnerTube adapter (songs, videos, albums, artists), with yt-dlp as the reserve when the
/// answer cannot be read.
/// </summary>
/// <param name="client">
/// The InnerTube client.
/// </param>
/// <param name="fallback">
/// The yt-dlp listing.
/// </param>
/// <param name="services">
/// The switches of the services.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
public sealed class YouTubeMusicSearch(YouTubeMusicClient client, YtDlpSearchFallback fallback, ExternalServices services, ILogger<YouTubeMusicSearch> logger)
    : ISearchSource
{
    // Filters of the search page: songs, videos, albums, artists (the same strings the music site sends).
    private const string AlbumFilter = "EgWKAQIYAWoMEA4QChADEAQQCRAF";
    private static readonly (string Name, string Params)[] Filters =
    [
        ("songs", "EgWKAQIIAWoMEA4QChADEAQQCRAF"),
        ("videos", "EgWKAQIQAWoMEA4QChADEAQQCRAF"),
        ("albums", AlbumFilter),
        ("artists", "EgWKAQIgAWoMEA4QChADEAQQCRAF"),
    ];

    /// <summary>
    /// The ID in references of copies.
    /// </summary>
    public string Id => InnerTubeSearchParser.SourceName;

    /// <summary>
    /// «YouTube Music».
    /// </summary>
    public string DisplayName => "YouTube Music";

    /// <summary>
    /// The journal provider.
    /// </summary>
    public OutboundProvider Provider => OutboundProvider.YouTubeMusic;

    /// <summary>
    /// The shared switch of both YouTube hosts.
    /// </summary>
    public bool IsEnabled => services.IsEnabled(OutboundProvider.YouTubeMusic);

    /// <summary>
    /// Every copy has a stream the extractor can resolve.
    /// </summary>
    public bool CanPreview => true;

    private sealed record Outcome(IReadOnlyList<RawResult>? Results, SourceFailure? Failure, Exception? Error);

    /// <summary>
    /// Sends the four filtered searches at once and yields each answer as it arrives.
    /// </summary>
    public async IAsyncEnumerable<RawResult> SearchAsync(string query, OutboundIntent intent, [EnumeratorCancellation] CancellationToken token)
    {
        if (!IsEnabled)
            throw new SourceSearchException(SourceFailure.Disabled);

        var pending = Filters.Select(f => Fetch(f.Params, query, intent, token)).ToList();
        var outcomes = new List<Outcome>();
        while (pending.Count > 0)
        {
            var done = await Task.WhenAny(pending).ConfigureAwait(false);
            pending.Remove(done);
            var outcome = await done.ConfigureAwait(false);
            outcomes.Add(outcome);
            foreach (var result in outcome.Results ?? [])
                yield return result;
        }

        if (outcomes.Any(o => o.Results is not null))
        {
            // Some filters answered and the others did not: what arrived was given, and the source still reports that it did not
            // answer in full, so the screen keeps the cards and says so.
            if (outcomes.Where(o => o.Results is null).Select(o => o.Failure).OfType<SourceFailure>().ToList() is { Count: > 0 } failures)
            {
                var failed = outcomes.First(o => o.Results is null);
                throw new SourceSearchException(failures.Contains(SourceFailure.Disabled) ? SourceFailure.Disabled
                    : failures.Contains(SourceFailure.Unreachable) ? SourceFailure.Unreachable : SourceFailure.Broken, failed.Error);
            }

            yield break;
        }

        if (outcomes.Any(o => o.Failure == SourceFailure.Disabled))
            throw new SourceSearchException(SourceFailure.Disabled);
        if (outcomes.All(o => o.Failure == SourceFailure.Unreachable))
            throw new SourceSearchException(SourceFailure.Unreachable, outcomes[0].Error);

        // The answers were readable by none: the format changed. The reserve gives titles only.
        logger.LogWarning("SRC-SEARCH-FORMAT The answer of the YouTube Music search cannot be read; the yt-dlp listing is used.");
        IReadOnlyList<RawResult> reserve;
        try
        {
            reserve = await fallback.SearchAsync(query, intent, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new SourceSearchException(SourceFailure.Broken, ex);
        }

        if (reserve.Count == 0)
            throw new SourceSearchException(SourceFailure.Broken);
        foreach (var result in reserve)
            yield return result;
    }

    /// <summary>
    /// Looks for the copies of one recording: only songs and videos, for a download of a known target.
    /// </summary>
    /// <param name="query">
    /// The artist and the title.
    /// </param>
    /// <param name="intent">
    /// The label of the explicit request (<see cref="OutboundIntent.FindSelectedCopies"/>).
    /// </param>
    /// <param name="token">
    /// Cancels the search.
    /// </param>
    /// <returns>
    /// The recordings found.
    /// </returns>
    /// <exception cref="SourceSearchException">
    /// The source is switched off or did not answer.
    /// </exception>
    public async Task<IReadOnlyList<RawResult>> FindCopiesAsync(string query, OutboundIntent intent, CancellationToken token)
    {
        if (!IsEnabled)
            throw new SourceSearchException(SourceFailure.Disabled);
        var outcomes = await Task.WhenAll(Filters.Take(2).Select(f => Fetch(f.Params, query, intent, token))).ConfigureAwait(false);
        // Work without a press stops at the first sign of a limit, also when the other request was answered.
        if (intent.Operation == OutboundOperation.QualityUpgrade
            && outcomes.Select(o => SourceRateLimitException.Find(o.Error)).OfType<SourceRateLimitException>().MaxBy(e => e.RetryAfter ?? TimeSpan.Zero) is { } limited)
            throw new SourceSearchException(SourceFailure.Unreachable, limited);
        if (outcomes.All(o => o.Results is null))
            throw new SourceSearchException(outcomes.Any(o => o.Failure == SourceFailure.Disabled) ? SourceFailure.Disabled
                : outcomes.All(o => o.Failure == SourceFailure.Unreachable) ? SourceFailure.Unreachable : SourceFailure.Broken, outcomes[0].Error);
        return outcomes.SelectMany(o => o.Results ?? []).Where(r => r.Kind == RawKind.Track).ToList();
    }

    internal async Task<IReadOnlyList<RawResult>> FindAlbumsAsync(string query, OutboundIntent intent, CancellationToken token)
    {
        if (!IsEnabled)
            throw new SourceSearchException(SourceFailure.Disabled);
        var result = await Fetch(AlbumFilter, query, intent, token).ConfigureAwait(false);
        if (result.Results is null)
            throw new SourceSearchException(result.Failure ?? SourceFailure.Broken, result.Error);
        return result.Results.Where(r => r.Kind == RawKind.Album).ToList();
    }

    private async Task<Outcome> Fetch(string filter, string query, OutboundIntent intent, CancellationToken token)
    {
        try
        {
            using var doc = await client.PostAsync("search", "query", query, intent, token, filter).ConfigureAwait(false);
            return new Outcome(InnerTubeSearchParser.Parse(doc.RootElement), null, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (OutboundServiceDisabledException ex)
        {
            return new Outcome(null, SourceFailure.Disabled, ex);
        }
        catch (Exception ex) when (ex is JsonException or InnerTubeFormatException)
        {
            return new Outcome(null, SourceFailure.Broken, ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or OutboundWifiRequiredException)
        {
            return new Outcome(null, SourceFailure.Unreachable, ex);
        }
        catch (OutboundBlockedException ex)
        {
            logger.LogError(ex, "OUT-001 The search request was blocked by the outbound list.");
            return new Outcome(null, SourceFailure.Broken, ex);
        }
    }
}
