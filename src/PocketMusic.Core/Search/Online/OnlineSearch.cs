using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.YouTube;

namespace PocketMusic.Core.Search.Online;

/// <summary>
/// The numbers of the network search that are tuned, not promised.
/// </summary>
/// <param name="SourceTimeout">
/// How long a source may take before it is given up (about 5 s); results that came stay.
/// </param>
/// <param name="RankingWindow">
/// How long the first cards wait for the other answers of the sources, so that the first portion is ordered over all of them; zero
/// shows the first cards at once.
/// </param>
public sealed record OnlineSearchTuning(TimeSpan SourceTimeout, TimeSpan RankingWindow = default)
{
    /// <summary>
    /// The values of the release.
    /// </summary>
    public static OnlineSearchTuning Default { get; } = new(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(1500));
}

/// <summary>
/// The MBID of a recording that the app already knows, without asking the network.
/// </summary>
public interface IRecordingIdentity
{
    /// <summary>
    /// Looks up copies for one search. The decisions may share a remembered answer.
    /// </summary>
    Func<NormalizedCopy, CancellationToken, Task<(string? Mbid, long? Length)>> CreateLookup() =>
        async (copy, token) => (await MbidOfAsync(copy, token).ConfigureAwait(false), await CanonicalLengthAsync(copy, token).ConfigureAwait(false));

    /// <summary>
    /// Looks the recording up in what the app remembers.
    /// </summary>
    /// <param name="copy">
    /// The recording.
    /// </param>
    /// <param name="token">
    /// Cancels the look-up.
    /// </param>
    /// <returns>
    /// The MBID, or <see langword="null"/>.
    /// </returns>
    Task<string?> MbidOfAsync(NormalizedCopy copy, CancellationToken token);

    /// <summary>
    /// Looks up the canonical duration of the recording in what the app remembers, to mark a copy «длительность отличается».
    /// </summary>
    /// <param name="copy">
    /// The recording.
    /// </param>
    /// <param name="token">
    /// Cancels the look-up.
    /// </param>
    /// <returns>
    /// The duration in milliseconds, or <see langword="null"/>.
    /// </returns>
    Task<long?> CanonicalLengthAsync(NormalizedCopy copy, CancellationToken token) => Task.FromResult<long?>(null);

    /// <summary>
    /// Looks up the artists of MusicBrainz with a name in what the app remembers.
    /// </summary>
    /// <param name="name">
    /// The name.
    /// </param>
    /// <param name="token">
    /// Cancels the look-up.
    /// </param>
    /// <returns>
    /// The artists with exactly this name and their disambiguation.
    /// </returns>
    Task<IReadOnlyList<ArtistIdentityChoice>> ArtistChoicesAsync(string name, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<ArtistIdentityChoice>>([]);
}

/// <summary>
/// The pipeline of the network search: the sources, then cleaning, version marks, the remembered MBID, clustering into cards, the
/// choice of the copy and the mark «есть». The sources answer at once and the results are published as they come.
/// </summary>
/// <param name="sources">
/// The sources of the search.
/// </param>
/// <param name="collection">
/// The check «есть».
/// </param>
/// <param name="network">
/// The state of the network.
/// </param>
/// <param name="clock">
/// The clock of the timeouts.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
/// <param name="identity">
/// The remembered MBIDs, or <see langword="null"/>.
/// </param>
/// <param name="tuning">
/// The timeouts.
/// </param>
/// <param name="artwork">
/// The pictures of the results, or <see langword="null"/> when the rows keep their placeholders.
/// </param>
/// <param name="aliases">
/// The names of the artists the phone knows, for the variant of a Cyrillic query with the Latin name; <see langword="null"/> sends none.
/// </param>
/// <param name="popularity">
/// Receives the counts of plays the results carry, for the journal of recommendations; <see langword="null"/> keeps none.
/// </param>
public sealed class OnlineSearch(
    IEnumerable<ISearchSource> sources,
    CollectionMatcher collection,
    INetworkStatus? network,
    TimeProvider clock,
    ILogger<OnlineSearch> logger,
    IRecordingIdentity? identity = null,
    OnlineSearchTuning? tuning = null,
    IArtworkSource? artwork = null,
    IArtistAliases? aliases = null,
    IPopularityObserver? popularity = null)
{
    private readonly List<ISearchSource> _sources = sources.ToList();
    private readonly OnlineSearchTuning _tuning = tuning ?? OnlineSearchTuning.Default;
    private long _sequence;

    private abstract record Signal(long Query, ISearchSource Source);

    private sealed record Found(long Query, ISearchSource Source, RawResult Result) : Signal(Query, Source);

    private sealed record Finished(long Query, ISearchSource Source, SourceFailure? Failure) : Signal(Query, Source);

    /// <summary>
    /// The sources of the search, in their order.
    /// </summary>
    public IReadOnlyList<ISearchSource> Sources => _sources;

    /// <summary>
    /// Gets the name a source is shown under.
    /// </summary>
    /// <param name="sourceId">
    /// The ID of the source in references.
    /// </param>
    /// <returns>
    /// «YouTube Music», or the ID when the source is not known.
    /// </returns>
    public string DisplayNameOf(string sourceId) => _sources.FirstOrDefault(s => s.Id == sourceId)?.DisplayName ?? sourceId;

    /// <summary>
    /// Whether the phone has a network now: without it the search is not sent.
    /// </summary>
    public bool HasNetwork => network?.IsConnected ?? true;

    /// <summary>
    /// Records a search stopped before dispatch because the phone is offline.
    /// </summary>
    public void ReportOffline()
    {
        if (_sources.Any(source => source.Provider == OutboundProvider.YouTubeMusic && source.IsEnabled))
            YouTubeDiagnostics.Write(logger, YouTubeDiagnostics.Search, "filters", new HttpRequestException(), System.Diagnostics.Stopwatch.GetTimestamp());
    }

    /// <summary>
    /// Raised when the phone's network changes.
    /// </summary>
    public event EventHandler? NetworkChanged
    {
        add
        {
            if (network is not null)
            {
                network.Changed += value;
            }
        }
        remove
        {
            if (network is not null)
            {
                network.Changed -= value;
            }
        }
    }

    /// <summary>
    /// Whether the sources can search: at least one is switched on.
    /// </summary>
    public bool AnySourceEnabled => _sources.Any(s => s.IsEnabled);

    /// <summary>
    /// Gets the picture of a result for the size a row shows.
    /// </summary>
    /// <param name="intent">
    /// The intent for the search or restored artwork, or <see langword="null"/> to read only cached pictures.
    /// </param>
    /// <param name="url">
    /// The address of the picture from the result.
    /// </param>
    /// <param name="sizePx">
    /// The size in pixels.
    /// </param>
    /// <param name="token">
    /// Cancels the load.
    /// </param>
    /// <returns>
    /// The encoded picture, or <see langword="null"/>.
    /// </returns>
    public Task<byte[]?> ArtworkAsync(OutboundIntent? intent, string url, int sizePx, CancellationToken token) =>
        artwork is null ? Task.FromResult<byte[]?>(null) : artwork.LoadAsync(HasNetwork ? intent : null, url, sizePx, token);

    /// <summary>
    /// Tells whether a copy of a source has a stream that can be previewed.
    /// </summary>
    /// <param name="sourceId">
    /// The ID of the source in references (<c>YouTubeMusic</c>).
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the source is known and previews its copies.
    /// </returns>
    public bool CanPreview(string sourceId) => _sources.Any(s => s.IsEnabled && s.CanPreview && s.Id == sourceId);

    /// <summary>
    /// Runs one search. The first snapshot says that the sources are asked; every answer gives the next one.
    /// </summary>
    /// <param name="query">
    /// The owner's text.
    /// </param>
    /// <param name="intent">
    /// The label of the explicit trigger.
    /// </param>
    /// <param name="token">
    /// Cancels the search: the next search of the owner does.
    /// </param>
    /// <param name="openedFrom">
    /// The copy to mark and show after other copies in its card.
    /// </param>
    /// <returns>
    /// The snapshots of the results.
    /// </returns>
    public async IAsyncEnumerable<OnlineResults> SearchAsync(string query, OutboundIntent intent, [EnumeratorCancellation] CancellationToken token,
        SearchCopyOrigin? openedFrom = null)
    {
        intent.OwnerCancellation = token;
        var sequence = Interlocked.Increment(ref _sequence);
        var builder = new OnlineResultsBuilder(sequence, query, openedFrom);
        var lookup = identity?.CreateLookup();
        var found = new Dictionary<string, int>(StringComparer.Ordinal);
        var running = 0;
        var channel = Channel.CreateUnbounded<Signal>();
        // A source the owner switched off is not in the line of the sources while another one searches; when every source is off, the
        // line says so, without Bandcamp, which is never listed while it is off.
        var asked = _sources.Where(s => s.IsEnabled).ToList();
        var anyEnabled = asked.Count > 0;
        foreach (var source in _sources.Where(s => asked.Contains(s) || !anyEnabled && s.Provider is not (OutboundProvider.Bandcamp or OutboundProvider.Soulseek)))
        {
            builder.SetSource(asked.Contains(source)
                ? new SourceState(source.DisplayName, SourceStatus.Searching, null, 0) { Id = source.Id }
                : new SourceState(source.DisplayName, SourceStatus.Failed, SourceFailure.Disabled, 0) { Id = source.Id });
        }

        yield return builder.Publish();

        // The Latin name of the artist of a Cyrillic query comes from the names the phone knows; they are read once for the search.
        var names = aliases is not null && Text.TranslitKey.HasCyrillic(query)
            ? await SafeAsync(() => aliases.LoadAsync(token), ArtistNames.None).ConfigureAwait(false)
            : null;
        var pumps = new List<Task>();
        foreach (var source in asked)
        {
            running++;
            // Switched off while the names were read: it is not asked any more, and its place in the line says so.
            if (!source.IsEnabled)
            {
                channel.Writer.TryWrite(new Finished(sequence, source, SourceFailure.Disabled));
                continue;
            }

            var variants = SourceQueryPlanner.Variants(query, source.QueryStyle, source.PlansOwnVariants, names);
            pumps.Add(Pump(sequence, source, variants, intent, channel.Writer, token));
        }

        // The first cards wait a moment for the other answers of the sources, so that the order of the first portion is over all of them.
        // Nothing shows while they wait: the owner sees «Ищем», as before the first answer.
        Task<Signal>? pending = null;
        DateTimeOffset? holdUntil = null;
        var shown = false;
        while (running > 0)
        {
            // The caller asks for the next snapshot from the interface thread. Matching and ordering hundreds of copies belongs elsewhere.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            pending ??= channel.Reader.ReadAsync(token).AsTask();
            if (holdUntil is { } until)
            {
                var left = until - clock.GetUtcNow();
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
                if (left <= TimeSpan.Zero || await Task.WhenAny(pending, Task.Delay(left, clock, wait.Token)).ConfigureAwait(false) != pending)
                {
                    holdUntil = null;
                    shown = true;
                    yield return builder.Publish();
                    continue;
                }

                await wait.CancelAsync().ConfigureAwait(false);
            }

            var batch = new List<Signal> { await pending.ConfigureAwait(false) };
            pending = null;
            while (channel.Reader.TryRead(out var more))
                batch.Add(more);
            var tracks = new List<(string Key, NormalizedCopy Copy)>();
            foreach (var signal in batch)
            {
                // An answer of an earlier search never reaches the results of this one.
                if (signal.Query != sequence)
                    continue;
                switch (signal)
                {
                    case Found result:
                        // A result that another variant of the query already gave is not counted twice.
                        var raw = result.Result;
                        if (openedFrom is { } origin && origin.Matches(raw))
                            raw = raw with { CopyOrigin = origin.Reason };
                        // Another artist may be one of the cards under another name: the names the phone knows are read for it once.
                        if (aliases is not null && builder.Names is null && raw.Kind == RawKind.Artist && builder.HasCards)
                            builder.Names = names ??= await SafeAsync(() => aliases.LoadAsync(token), ArtistNames.None).ConfigureAwait(false);
                        if (raw.Kind == RawKind.Track)
                        {
                            if (builder.ContainsTrack(raw.Ref))
                                break;
                            var copy = ResultNormalizer.Normalize(raw);
                            if (lookup is not null)
                            {
                                var (mbid, length) = await SafeAsync(() => lookup(copy, token), default).ConfigureAwait(false);
                                copy = copy.WithIdentity(mbid, length);
                            }
                            tracks.Add((builder.AddTrack(copy), copy));
                        }
                        else if (!await AddArtistOrAlbumAsync(builder, raw, token).ConfigureAwait(false))
                            break;
                        found[result.Source.DisplayName] = found.GetValueOrDefault(result.Source.DisplayName) + 1;
                        builder.SetSource(new SourceState(result.Source.DisplayName, SourceStatus.Searching, null, found.GetValueOrDefault(result.Source.DisplayName))
                            { Id = result.Source.Id });
                        break;
                    case Finished done:
                        running--;
                        builder.SetSource(new SourceState(done.Source.DisplayName, done.Failure is null ? SourceStatus.Done : SourceStatus.Failed, done.Failure,
                            found.GetValueOrDefault(done.Source.DisplayName)) { Id = done.Source.Id });
                        break;
                }
            }

            if (tracks.Count > 0)
            {
                var marks = await SafeAsync(() => collection.TracksAsync(tracks.Select(t => t.Copy).ToList(), token), []).ConfigureAwait(false);
                foreach (var (key, copy) in tracks)
                    if (marks.TryGetValue(copy.Ref, out var mark))
                        builder.SetOwned(key, mark);
            }

            if (!shown && running > 0 && _tuning.RankingWindow > TimeSpan.Zero && builder.HasCards)
            {
                holdUntil ??= clock.GetUtcNow() + _tuning.RankingWindow;
                continue;
            }

            holdUntil = null;
            shown = true;
            yield return builder.Publish();
        }

        await Task.WhenAll(pumps).ConfigureAwait(false);
    }

    private async Task<bool> AddArtistOrAlbumAsync(OnlineResultsBuilder builder, RawResult raw, CancellationToken token)
    {
        if (builder.Add(raw) is not { } key)
            return false;
        if (raw.Kind == RawKind.Artist)
        {
            // Resolve the card before its first snapshot. Later sources add copies to the card already shown.
            if (key == raw.Ref)
            {
                var local = await LocalArtistsAsync(raw.Title, token).ConfigureAwait(false);
                var choices = await ArtistChoicesAsync(raw.Title, token).ConfigureAwait(false);
                builder.SetArtistCards(key, ArtistCards(raw, local, choices));
            }
            return true;
        }

        var mark = await SafeAsync(() => collection.AlbumAsync(raw, token), OwnedMark.None).ConfigureAwait(false);
        if (mark.State != OwnedState.No)
            builder.SetOwned(key, mark);
        return true;
    }

    internal static IReadOnlyList<ArtistCard> ArtistCards(RawResult raw, IReadOnlyList<CollectionMatcher.LocalArtist> local,
        IReadOnlyList<ArtistIdentityChoice> choices)
    {
        var card = new ArtistCard(raw, OwnedMark.None);
        return choices.Count > 1
            ? choices.Select(choice => ResolveArtistCard(card with { Mbid = choice.Mbid, Detail = choice.Detail, ArtistType = choice.Type }, local)).ToList()
            : [ResolveArtistCard(card, local, choices.FirstOrDefault()?.Mbid)];
    }

    private static ArtistCard ResolveArtistCard(ArtistCard card, IReadOnlyList<CollectionMatcher.LocalArtist> local, string? rememberedMbid = null)
    {
        var mbid = card.Mbid ?? rememberedMbid;
        var match = MatchLocalArtist(local, mbid, allowUntagged: card.Mbid is null);
        return card with
        {
            Owned = match is not null || (mbid is null && local.Count > 0) ? new(OwnedState.Yes) : OwnedMark.None,
            ArtworkFallback = match?.Placeholder ?? ArtworkPlaceholders.ForArtist(card.Raw.Title, mbid, card.Raw.Source, card.Raw.Id),
        };
    }

    private static CollectionMatcher.LocalArtist? MatchLocalArtist(IReadOnlyList<CollectionMatcher.LocalArtist> local, string? mbid, bool allowUntagged)
    {
        if (mbid is not null && local.FirstOrDefault(artist => string.Equals(artist.Mbid, mbid, StringComparison.OrdinalIgnoreCase)) is { } tagged)
            return tagged;
        return local.Count == 1 && (mbid is null || (allowUntagged && string.IsNullOrWhiteSpace(local[0].Mbid))) ? local[0] : null;
    }

    private Task<IReadOnlyList<CollectionMatcher.LocalArtist>> LocalArtistsAsync(string name, CancellationToken token) =>
        SafeAsync(() => collection.FindArtistsAsync(name, token), []);

    private Task<IReadOnlyList<ArtistIdentityChoice>> ArtistChoicesAsync(string name, CancellationToken token) =>
        identity is not null && !string.IsNullOrWhiteSpace(name)
            ? SafeAsync(() => identity.ArtistChoicesAsync(name, token), [])
            : Task.FromResult<IReadOnlyList<ArtistIdentityChoice>>([]);

    /// <summary>
    /// Chooses the artwork for an artist opened by a track copy when no matching artist card is available.
    /// </summary>
    public async Task<PlaceholderArt> ArtistPlaceholderAsync(string name, string source, string sourceId, CancellationToken token = default)
    {
        var local = await LocalArtistsAsync(name, token).ConfigureAwait(false);
        var choices = await ArtistChoicesAsync(name, token).ConfigureAwait(false);
        var mbid = choices.Count == 1 ? choices[0].Mbid : null;
        return MatchLocalArtist(local, mbid, allowUntagged: true)?.Placeholder
            ?? ArtworkPlaceholders.ForArtist(name, mbid, source, sourceId);
    }

    /// <summary>
    /// Fills in the artwork of artist cards saved by an earlier version, using only on-device data.
    /// </summary>
    public async Task<OnlineResults> RestoreArtistArtworkAsync(OnlineResults results)
    {
        if (results.Artists.All(card => card.ArtworkFallback is not null))
            return results;

        var artists = new List<ArtistCard>(results.Artists.Count);
        foreach (var card in results.Artists)
        {
            if (card.ArtworkFallback is not null)
            {
                artists.Add(card);
                continue;
            }

            var local = await LocalArtistsAsync(card.Raw.Title, default).ConfigureAwait(false);
            var choices = card.Mbid is null ? await ArtistChoicesAsync(card.Raw.Title, default).ConfigureAwait(false) : [];
            var restored = ResolveArtistCard(card, local, choices.Count == 1 ? choices[0].Mbid : null);
            artists.Add(card with { ArtworkFallback = restored.ArtworkFallback });
        }
        return results with { Artists = artists };
    }

    /// <summary>
    /// Compares the tracks of saved results with the collection again: since they were saved, tracks were downloaded or removed.
    /// </summary>
    /// <param name="results">
    /// The saved results.
    /// </param>
    /// <returns>
    /// The results with the marks of today.
    /// </returns>
    public async Task<OnlineResults> RefreshOwnedTracksAsync(OnlineResults results)
    {
        if (results.Tracks.Count == 0)
            return results;
        var copies = results.Tracks.SelectMany(card => card.Alternatives.Prepend(card.Primary)).DistinctBy(copy => copy.Ref).ToList();
        if (await SafeAsync<Dictionary<string, OwnedMark>?>(async () => await collection.TracksAsync(copies, default).ConfigureAwait(false), null)
            .ConfigureAwait(false) is not { } marks)
            return results;
        return results with
        {
            Tracks = [.. results.Tracks.Select(card => card with
            {
                Owned = card.Alternatives.Prepend(card.Primary).Select(copy => marks.GetValueOrDefault(copy.Ref)).FirstOrDefault(mark => mark is not null)
                    ?? OwnedMark.None,
            })],
        };
    }

    private async Task<T> SafeAsync<T>(Func<Task<T>> work, T fallback)
    {
        try
        {
            return await work().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "SRCH-OWNED The mark of a result could not be computed.");
            return fallback;
        }
    }

    private async Task Pump(long sequence, ISearchSource source, IReadOnlyList<string> variants, OutboundIntent intent, ChannelWriter<Signal> writer,
        CancellationToken token)
    {
        // The time of the source counts from its start, its preparation (a key of its web API) included; the variants of the query
        // share it. Every source that was started ends with a state, whatever its preparation threw.
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        using var limit = new CancellationTokenSource(source.SearchTimeout ?? _tuning.SourceTimeout, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, limit.Token);
        try
        {
            await source.PrepareAsync(intent, linked.Token).ConfigureAwait(false);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("SRCH-SOURCE The source {Source} did not prepare in its time.", source.DisplayName);
            await writer.WriteAsync(new Finished(sequence, source, SourceFailure.Unreachable), CancellationToken.None).ConfigureAwait(false);
            return;
        }
        catch (Exception ex)
        {
            logger.LogInformation("SRCH-SOURCE The source {Source} could not prepare ({Error}).", source.DisplayName, ex.GetType().Name);
        }

        var outcomes = await Task.WhenAll(variants.Select(v => VariantAsync(sequence, source, v, intent, writer, linked.Token, token))).ConfigureAwait(false);
        if (token.IsCancellationRequested)
            return;
        // The per-source deadline cancels the adapter just like an owner action. Only the pump can distinguish them.
        if (limit.IsCancellationRequested && source.Provider == OutboundProvider.YouTubeMusic)
            YouTubeDiagnostics.Write(logger, YouTubeDiagnostics.Search, "filters", new TimeoutException(), started);
        // Only a failure of the main query makes the source unavailable.
        await writer.WriteAsync(new Finished(sequence, source, outcomes.FirstOrDefault()), CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<SourceFailure?> VariantAsync(long sequence, ISearchSource source, string query, OutboundIntent intent, ChannelWriter<Signal> writer,
        CancellationToken limited, CancellationToken token)
    {
        var counts = new List<long>();
        try
        {
            await foreach (var result in source.SearchAsync(query, intent, limited).ConfigureAwait(false))
            {
                if (result is { Kind: RawKind.Track, Popularity: { } count })
                    counts.Add(count);
                await writer.WriteAsync(new Found(sequence, source, result), token).ConfigureAwait(false);
            }
            popularity?.Observe(source.Id, counts);
            return null;
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            return SourceFailure.Unreachable;
        }
        catch (SourceSearchException ex)
        {
            return ex.Failure;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "SRCH-SOURCE The source {Source} failed in a way the adapter did not name.", source.DisplayName);
            return SourceFailure.Broken;
        }
    }
}
