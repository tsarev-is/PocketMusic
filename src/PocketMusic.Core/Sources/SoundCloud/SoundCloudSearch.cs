using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Text;

namespace PocketMusic.Core.Sources.SoundCloud;

/// <summary>
/// The search of SoundCloud for «Найти и скачать»: tracks, albums, playlists and accounts through api-v2. A Cyrillic query is sent
/// once more in Latin letters; a copy that both answers give is given once.
/// </summary>
/// <param name="client">
/// The client of api-v2.
/// </param>
/// <param name="services">
/// The switches of the services.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
/// <param name="aliases">
/// The names of the artists the phone knows, or <see langword="null"/>.
/// </param>
public sealed class SoundCloudSearch(SoundCloudClient client, ExternalServices services, ILogger<SoundCloudSearch> logger, IArtistAliases? aliases = null)
    : ISearchSource, ICandidateSource
{
    // The answers end a little before the time of the source, so that a late answer is not cut by the search in the middle.
    private static readonly TimeSpan Margin = TimeSpan.FromMilliseconds(250);

    private sealed record Request(string Endpoint, string Query);

    private sealed record Outcome(IReadOnlyList<RawResult>? Results, SoundCloudException? Error);

    /// <summary>
    /// The ID in references of copies.
    /// </summary>
    public string Id => SoundCloudParser.SourceName;

    /// <summary>
    /// «SoundCloud».
    /// </summary>
    public string DisplayName => "SoundCloud";

    /// <summary>
    /// The journal provider.
    /// </summary>
    public OutboundProvider Provider => OutboundProvider.SoundCloud;

    /// <summary>
    /// The switch of SoundCloud in «Настройки > Источники».
    /// </summary>
    public bool IsEnabled => services.IsEnabled(OutboundProvider.SoundCloud);

    /// <summary>
    /// A copy that is not restricted has a stream to preview.
    /// </summary>
    public bool CanPreview => true;

    /// <summary>
    /// SoundCloud asks for the Latin spelling of a Cyrillic query itself (tracks and accounts only).
    /// </summary>
    public bool PlansOwnVariants => true;

    /// <summary>
    /// The variants of a query: the query, and for a Cyrillic one also its Latin spelling.
    /// </summary>
    /// <param name="query">
    /// The owner's text.
    /// </param>
    /// <returns>
    /// One or two queries.
    /// </returns>
    public static IReadOnlyList<string> Variants(string query)
    {
        var text = query.Trim();
        return TranslitKey.HasCyrillic(text) ? [text, TranslitKey.Romanize(text)] : [text];
    }

    /// <summary>
    /// Reads the key of the web API when the app has none yet (the first search after the install, or after the key was turned), in its
    /// own time: the page of the site and its scripts take seconds that the time of the search does not have.
    /// </summary>
    /// <param name="intent">
    /// The label of the explicit trigger.
    /// </param>
    /// <param name="token">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// A task that completes when the key is there or could not be read; the search then says why.
    /// </returns>
    public async Task PrepareAsync(OutboundIntent intent, CancellationToken token)
    {
        if (!IsEnabled)
            return;
        try
        {
            await client.EnsureKeyAsync(intent, client.Deadline(client.Tuning.RequestTimeout), token).ConfigureAwait(false);
        }
        catch (SoundCloudException ex)
        {
            logger.LogInformation("SRC-SC-KEY The key of SoundCloud could not be read before the search ({Error}).", ex.Error);
        }
    }

    /// <summary>
    /// Sends the searches of every kind at once and yields each answer as it arrives.
    /// </summary>
    /// <param name="query">
    /// The owner's text.
    /// </param>
    /// <param name="intent">
    /// The label of the explicit trigger.
    /// </param>
    /// <param name="token">
    /// Cancels the search.
    /// </param>
    /// <returns>
    /// The results; a <see cref="SourceSearchException"/> ends the sequence when the source did not answer in full.
    /// </returns>
    public async IAsyncEnumerable<RawResult> SearchAsync(string query, OutboundIntent intent, [EnumeratorCancellation] CancellationToken token)
    {
        if (!IsEnabled)
            throw new SourceSearchException(SourceFailure.Disabled);
        var deadline = client.Deadline(client.Tuning.SearchTime - Margin);
        var variants = Variants(query);
        // Tracks first: they are what the owner looks for most; the Latin variant asks for tracks and accounts only.
        var requests = new List<Request> { new("tracks", variants[0]) };
        if (variants.Count > 1)
            requests.Add(new("tracks", variants[1]));
        requests.AddRange([new("users", variants[0]), new("albums", variants[0]), new("playlists", variants[0])]);
        if (variants.Count > 1)
            requests.Add(new("users", variants[1]));

        var names = aliases is null ? null : new Lazy<Task<ArtistNames>>(() => aliases.LoadAsync(token));
        var pending = requests.Select(r => FetchAsync(r, intent, deadline, names, token)).ToList();
        var outcomes = new List<Outcome>();
        // Tracks, accounts and playlists have IDs of their own: one copy is given once per kind.
        var given = new HashSet<(RawKind, string)>();
        while (pending.Count > 0)
        {
            var done = await Task.WhenAny(pending).ConfigureAwait(false);
            pending.Remove(done);
            var outcome = await done.ConfigureAwait(false);
            outcomes.Add(outcome);
            foreach (var result in outcome.Results ?? [])
            {
                if (given.Add((result.Kind, result.Ref)))
                    yield return result;
            }
        }

        var errors = outcomes.Select(o => o.Error).OfType<SoundCloudException>().ToList();
        // The search is one operation for the row of the settings: it worked only when every answer was read.
        await client.RecordAsync(errors.Count == 0 ? null : Worst(errors).Error).ConfigureAwait(false);
        if (errors.Count == 0)
            yield break;
        // What arrived was given; the source still says that it did not answer in full. The most telling reason wins.
        var worst = Worst(errors);
        throw new SourceSearchException(worst.Failure, worst);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RawResult>> FindTracksAsync(string query, Func<RawResult, bool> suits, OutboundIntent intent, CancellationToken token)
    {
        if (!IsEnabled)
            throw new SourceSearchException(SourceFailure.Disabled);
        var names = aliases is null ? null : new Lazy<Task<ArtistNames>>(() => aliases.LoadAsync(token));
        var found = new List<RawResult>();
        // The Latin spelling is asked for only when the text itself found nothing that suits.
        foreach (var variant in Variants(query))
        {
            var outcome = await FetchAsync(new("tracks", variant), intent, client.Deadline(client.Tuning.SearchTime - Margin), names, token)
                .ConfigureAwait(false);
            await client.RecordAsync(outcome.Error?.Error).ConfigureAwait(false);
            if (outcome.Error is { } error)
                throw new SourceSearchException(error.Failure, error);
            found.AddRange(outcome.Results ?? []);
            if (found.Any(suits))
                break;
        }

        return found.DistinctBy(result => result.Id).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RawResult>> FindTracksAsync(string query, OutboundIntent intent, CancellationToken token)
    {
        if (!IsEnabled)
            throw new SourceSearchException(SourceFailure.Disabled);
        var outcome = await FetchAsync(new("tracks", query.Trim()), intent, client.Deadline(client.Tuning.SearchTime - Margin), null, token).ConfigureAwait(false);
        return outcome.Results ?? throw new SourceSearchException(outcome.Error!.Failure, outcome.Error);
    }

    private static SoundCloudException Worst(IEnumerable<SoundCloudException> errors) => errors.OrderBy(e => e.Error switch
    {
        SoundCloudError.Disabled => 0,
        SoundCloudError.SiteChanged => 1,
        SoundCloudError.Blocked => 2,
        SoundCloudError.NoAnswer => 3,
        _ => 4,
    }).First();

    private async Task<Outcome> FetchAsync(Request request, OutboundIntent intent, DateTimeOffset deadline, Lazy<Task<ArtistNames>>? names,
        CancellationToken token)
    {
        try
        {
            var path = "search/" + request.Endpoint + "?q=" + Uri.EscapeDataString(request.Query) + "&limit=" + client.Tuning.SearchLimit +
                "&offset=0&linked_partitioning=1";
            var json = await client.GetAsync(path, intent, deadline, token).ConfigureAwait(false);
            IReadOnlyList<RawResult> results = request.Endpoint switch
            {
                "tracks" => await TracksAsync(json, names).ConfigureAwait(false),
                "users" => SoundCloudParser.Page(json, SoundCloudParser.User).Items.Select(SoundCloudResults.Account).ToList(),
                _ => SoundCloudParser.Page(json, SoundCloudParser.Playlist).Items.Select(SoundCloudResults.Playlist).ToList(),
            };
            return new Outcome(results, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (SoundCloudException ex)
        {
            return new Outcome(null, ex);
        }
        catch (SoundCloudFormatException ex)
        {
            logger.LogWarning("SRC-SC-FORMAT The answer of the SoundCloud search ({Endpoint}) cannot be read: {Message}", request.Endpoint, ex.Message);
            return new Outcome(null, new SoundCloudException(SoundCloudError.Broken, "format", ex));
        }
    }

    // The account of a track is the artist's when its name is the artist of the record or one of the names the phone knows for it.
    private static async Task<IReadOnlyList<RawResult>> TracksAsync(string json, Lazy<Task<ArtistNames>>? names)
    {
        var tracks = SoundCloudParser.Page(json, SoundCloudParser.Track).Items.Where(t => !t.IsStub).ToList();
        var known = names is null ? ArtistNames.None : await names.Value.ConfigureAwait(false);
        return tracks.Select(t => SoundCloudResults.Track(t, known.Of(SoundCloudResults.NamedArtists(t)))).ToList();
    }
}
