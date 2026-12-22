using System.Diagnostics;
using System.Runtime.CompilerServices;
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
    : ISearchSource, ICandidateSource
{
    // Filters of the search page: songs, videos, albums, artists (the same strings the music site sends).
    private const string AlbumFilter = "EgWKAQIYAWoMEA4QChADEAQQCRAF";
    internal const string SongFilter = "EgWKAQIIAWoMEA4QChADEAQQCRAF";
    private static readonly (string Name, string Params)[] Filters =
    [
        ("songs", SongFilter),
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

    private sealed record Outcome(IReadOnlyList<RawResult>? Results, SourceFailure? Failure, Exception? Error,
        string Part = "", long Started = 0, int? Status = null);

    private void CheckEnabled(string part)
    {
        if (IsEnabled) return;
        var error = new SourceSearchException(SourceFailure.Disabled);
        YouTubeDiagnostics.Write(logger, YouTubeDiagnostics.Search, part, error, Stopwatch.GetTimestamp());
        throw error;
    }

    private void Report(IEnumerable<Outcome> outcomes)
    {
        foreach (var group in outcomes.Where(o => o.Error != null).GroupBy(o => YouTubeDiagnostics.Class(o.Error!)))
        {
            var first = group.MinBy(o => o.Started)!;
            var part = string.Join(",", group.OrderBy(o => o.Started).Select(o => o.Part).Distinct());
            YouTubeDiagnostics.Write(logger, YouTubeDiagnostics.Search, part, first.Error!, first.Started, group.Count(), first.Status);
        }
    }

    /// <summary>
    /// Sends the four filtered searches at once and yields each answer as it arrives.
    /// </summary>
    public async IAsyncEnumerable<RawResult> SearchAsync(string query, OutboundIntent intent, [EnumeratorCancellation] CancellationToken token)
    {
        CheckEnabled("filters");

        var pending = Filters.Select(f => Fetch("filter=" + f.Name, f.Params, query, intent, token)).ToList();
        var outcomes = new List<Outcome>();
        try
        {
            while (pending.Count > 0)
            {
                var done = await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(done);
                var outcome = await done.ConfigureAwait(false);
                outcomes.Add(outcome);
                foreach (var result in outcome.Results ?? [])
                    yield return result;
            }
        }
        finally
        {
            Report(outcomes);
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

        if (outcomes.Any(o => o.Error is OutboundBlockedException))
            throw new SourceSearchException(SourceFailure.Blocked);

        // The answers were readable by none: the format changed. The reserve gives titles only.
        var started = Stopwatch.GetTimestamp();
        IReadOnlyList<RawResult> reserve;
        try
        {
            reserve = await fallback.SearchAsync(query, intent, token).ConfigureAwait(false);
            if (reserve.Count == 0) throw new InnerTubeFormatException("Empty listing.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            YouTubeDiagnostics.Write(logger, YouTubeDiagnostics.Search, "yt-dlp", ex, started);
            throw new SourceSearchException(SourceFailure.Broken, ex);
        }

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
        CheckEnabled("copies");
        var outcomes = await Task.WhenAll(Filters.Take(2).Select(f => Fetch("copies", f.Params, query, intent, token))).ConfigureAwait(false);
        Report(outcomes);
        // Work without a press stops at the first sign of a limit, also when the other request was answered.
        if (intent.Operation is OutboundOperation.QualityUpgrade or OutboundOperation.WishlistRecheck
            && outcomes.Select(o => SourceRateLimitException.Find(o.Error)).OfType<SourceRateLimitException>().MaxBy(e => e.RetryAfter ?? TimeSpan.Zero) is { } limited)
            throw new SourceSearchException(SourceFailure.Unreachable, limited);
        if (outcomes.All(o => o.Results is null))
            throw new SourceSearchException(outcomes.Any(o => o.Failure == SourceFailure.Disabled) ? SourceFailure.Disabled
                : outcomes.All(o => o.Failure == SourceFailure.Unreachable) ? SourceFailure.Unreachable : SourceFailure.Broken, outcomes[0].Error);
        return outcomes.SelectMany(o => o.Results ?? []).Where(r => r.Kind == RawKind.Track).ToList();
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<RawResult>> FindTracksAsync(string query, Func<RawResult, bool> suits, OutboundIntent intent, CancellationToken token) =>
        FindCopiesAsync(query, intent, token);

    /// <inheritdoc />
    public async Task<IReadOnlyList<RawResult>> FindTracksAsync(string query, OutboundIntent intent, CancellationToken token)
    {
        CheckEnabled("tracks");
        var result = await Fetch("tracks", Filters[0].Params, query, intent, token).ConfigureAwait(false);
        Report([result]);
        if (result.Results is null)
            throw new SourceSearchException(result.Failure ?? SourceFailure.Broken, result.Error);
        return result.Results.Where(r => r.Kind == RawKind.Track).ToList();
    }

    internal async Task<IReadOnlyList<RawResult>> FindAlbumsAsync(string query, OutboundIntent intent, CancellationToken token)
    {
        CheckEnabled("albums");
        var result = await Fetch("albums", AlbumFilter, query, intent, token).ConfigureAwait(false);
        Report([result]);
        if (result.Results is null)
            throw new SourceSearchException(result.Failure ?? SourceFailure.Broken, result.Error);
        return result.Results.Where(r => r.Kind == RawKind.Album).ToList();
    }

    private async Task<Outcome> Fetch(string part, string filter, string query, OutboundIntent intent, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        int? status = null;
        try
        {
            using var doc = await client.PostAsync("search", "query", query, intent, token, filter, code => status = code).ConfigureAwait(false);
            return new Outcome(InnerTubeSearchParser.Parse(doc.RootElement), null, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (YouTubeDiagnostics.IsFailure(ex, token))
        {
            var failure = ex switch
            {
                OutboundServiceDisabledException => SourceFailure.Disabled,
                HttpRequestException or OperationCanceledException or TimeoutException or IOException or OutboundWifiRequiredException => SourceFailure.Unreachable,
                _ => SourceFailure.Broken,
            };
            return new Outcome(null, failure, ex, part, started, status);
        }
    }
}
