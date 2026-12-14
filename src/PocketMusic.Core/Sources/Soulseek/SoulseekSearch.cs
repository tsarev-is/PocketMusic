using System.Runtime.CompilerServices;
using System.Threading.Channels;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Matching;

namespace PocketMusic.Core.Sources.Soulseek;

public sealed class SoulseekSearch(SoulseekSession session, TimeProvider clock) : ISearchSource
{
    internal static readonly TimeSpan Window = TimeSpan.FromSeconds(18);
    internal static readonly TimeSpan AlbumBrowseBudget = TimeSpan.FromSeconds(15);
    internal const int AlbumFolderLimit = 10;
    private readonly SemaphoreSlim _albumFolderSlots = new(SoulseekDownload.MaxPeers, SoulseekDownload.MaxPeers);

    public string Id => SourceIds.Soulseek;
    public string DisplayName => Id;
    public OutboundProvider Provider => OutboundProvider.Soulseek;
    public bool IsEnabled => session.CanUse;
    public bool CanPreview => false;
    public TimeSpan? SearchTimeout => TimeSpan.FromMinutes(3);

    /// <summary>
    /// Soulseek plans its own variants of the query: its transliterations and the phrases its server excludes.
    /// </summary>
    public bool PlansOwnVariants => true;

    public async IAsyncEnumerable<RawResult> SearchAsync(string query, OutboundIntent intent, [EnumeratorCancellation] CancellationToken token)
    {
        if (intent.Operation is not (OutboundOperation.SourceSearch or OutboundOperation.CopyLookup or OutboundOperation.ArtistCatalog))
            throw new SourceSearchException(SourceFailure.Disabled);
        await foreach (var hit in FindAsync(SoulseekQuery.FromText(query), token).ConfigureAwait(false))
            yield return ToRaw(hit.Hit, hit.PhrasesReceived);
    }

    // A file of a peer is a copy like any other of the federated search: its path, size and peer feed the shared cleaning, clustering and
    // ranking, and a file is never official (a tagged file is 0,5, another one is a reupload).
    internal static RawResult ToRaw(SoulseekHit hit, bool phrasesReceived)
    {
        var parsed = SoulseekPaths.Parse(hit.File);
        return new(RawKind.Track, SourceIds.Soulseek, SoulseekReference.Id(hit), parsed.Title,
            parsed.Artist is { } artist ? [artist] : [], parsed.Album, parsed.DurationMs, Officiality.OfFile(parsed.Recognized))
        {
            AlbumId = SoulseekReference.Id(hit with { File = new(SoulseekPaths.ReleaseFolder(hit.File.Path), 0) }),
            Format = new(parsed.Extension, parsed.Bitrate),
            Year = parsed.Year,
            Url = SoulseekReference.Address(hit),
            Soulseek = new(hit, phrasesReceived),
            FilePath = hit.File.Path,
            SizeBytes = hit.File.Size,
            FullTags = parsed.Recognized,
            Peer = hit.Peer.State,
        };
    }

    internal async IAsyncEnumerable<(SoulseekHit Hit, bool PhrasesReceived)> FindAsync(SoulseekQuery query,
        [EnumeratorCancellation] CancellationToken token)
    {
        if (!session.CanUse)
            throw new SourceSearchException(SourceFailure.Disabled);

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var channel = Channel.CreateUnbounded<(SoulseekHit, bool)>(new() { SingleReader = true, SingleWriter = true });
        var work = PumpAsync(query, channel.Writer, lifetime.Token);
        try
        {
            await foreach (var result in channel.Reader.ReadAllAsync(token).ConfigureAwait(false))
                yield return result;
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            await work.ConfigureAwait(false);
        }
    }

    private async Task PumpAsync(SoulseekQuery query, ChannelWriter<(SoulseekHit, bool)> output, CancellationToken token)
    {
        using var use = session.Use(download: false);
        try
        {
            var wire = await session.ConnectAsync(token).ConfigureAwait(false);
            await session.WaitForPhrasesAsync(token).ConfigureAwait(false);
            var attempted = new HashSet<string>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var excluded = false;
            foreach (var (text, match) in query.Steps())
            {
                var phrases = session.LatestPhrases;
                var variants = new List<string>();
                foreach (var variant in SoulseekQuery.Transliterations(text).Distinct())
                {
                    if (!SoulseekShares.Excludes(phrases, variant))
                    {
                        variants.Add(variant);
                        continue;
                    }
                    excluded = true;
                    // Free-form searches have no explicit artist or release to try as a separate step.
                    if (query.Artist is null && query.Album is null)
                    {
                        var remaining = phrases.Where(phrase => !string.IsNullOrWhiteSpace(phrase)).Aggregate(variant,
                            (value, phrase) => value.Replace(phrase, " ", StringComparison.OrdinalIgnoreCase));
                        variants.AddRange(SoulseekQuery.Variants(remaining));
                    }
                }
                var ready = variants.Where(variant => !SoulseekShares.Excludes(phrases, variant) && attempted.Add(variant)).ToArray();
                if (ready.Length == 0)
                    continue;

                var hits = Channel.CreateUnbounded<SoulseekHit>();
                var search = SearchStepAsync(wire, ready, hits.Writer, token);
                await foreach (var hit in hits.Reader.ReadAllAsync(token).ConfigureAwait(false))
                {
                    if (SoulseekPaths.IsAudio(hit.File.Path) && hit.File.Size > 0 && match(SoulseekPaths.Parse(hit.File), hit.File) &&
                        seen.Add(SoulseekReference.Id(hit)))
                        output.TryWrite((hit, session.PhrasesReceived));
                }
                wire = await search.ConfigureAwait(false);
                if (seen.Count != 0)
                    break;
            }
            if (attempted.Count == 0 && excluded)
                throw new SourceSearchException(SourceFailure.ExcludedPhrase);
            output.TryComplete();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            output.TryComplete(ex switch
            {
                OperationCanceledException or SourceSearchException => ex,
                SoulseekTransferException => new SourceSearchException(SourceFailure.ConnectionLost),
                _ => new SourceSearchException(SourceFailure.Unreachable),
            });
        }
    }

    private async Task<ISoulseekWire> SearchStepAsync(ISoulseekWire wire, string[] variants, ChannelWriter<SoulseekHit> hits, CancellationToken token)
    {
        try
        {
            try
            {
                await CollectAsync(wire).ConfigureAwait(false);
            }
            catch (Exception ex) when (!token.IsCancellationRequested && !wire.Connected && ex is not OutOfMemoryException)
            {
                wire = await session.ConnectAsync(token).ConfigureAwait(false);
                await CollectAsync(wire).ConfigureAwait(false);
            }
            hits.TryComplete();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            hits.TryComplete(ex);
        }
        return wire;

        Task CollectAsync(ISoulseekWire connected) => session.SendAsync(OutboundOperation.SoulseekSearch, async () =>
        {
            using var timeout = new CancellationTokenSource(Window, clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, token);
            try
            {
                await Task.WhenAll(variants.Where(variant => !SoulseekShares.Excludes(session.LatestPhrases, variant))
                    .Select(variant => connected.SearchAsync(variant, Window, hit => hits.TryWrite(hit), linked.Token)))
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !token.IsCancellationRequested)
            {
            }
            return true;
        }, ok => ok, token);
    }

    public async Task<IReadOnlyList<SoulseekFile>> FolderAsync(SoulseekHit hit, CancellationToken token)
    {
        using var use = session.Use(download: false);
        var wire = await session.ConnectAsync(token).ConfigureAwait(false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15), clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, token);
        return await session.SendAsync(OutboundOperation.SoulseekSearch,
            () => wire.FolderAsync(hit.Peer.Name, SoulseekPaths.ReleaseFolder(hit.File.Path), linked.Token), _ => true, linked.Token)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AlbumCandidate>> AlbumsAsync(DiscographyEdition edition, CancellationToken token, bool owned = false)
    {
        if (!IsEnabled || !edition.IsMusicBrainz)
            return [];

        var folders = new Dictionary<(string Peer, string Path), (SoulseekHit Hit, HashSet<int> Matches)>();
        using (var searchLimit = new CancellationTokenSource(TimeSpan.FromSeconds(23), clock))
        using (var searchToken = CancellationTokenSource.CreateLinkedTokenSource(token, searchLimit.Token))
        {
            try
            {
                await foreach (var (hit, _) in FindAsync(new(edition.Artist, edition.Title, edition.Title), searchToken.Token).ConfigureAwait(false))
                {
                    var key = (hit.Peer.Name, SoulseekPaths.ReleaseFolder(hit.File.Path));
                    if (!folders.TryGetValue(key, out var folder))
                    {
                        folder = (hit, []);
                        folders.Add(key, folder);
                    }
                    var parsed = SoulseekPaths.Parse(hit.File);
                    foreach (var track in edition.Tracks.Where(track => SoulseekAlbums.TitleMatches(parsed, track)))
                        folder.Matches.Add(track.Position);
                }
            }
            catch (OperationCanceledException) when (searchLimit.IsCancellationRequested && !token.IsCancellationRequested)
            {
            }
        }

        using var limit = new CancellationTokenSource(AlbumBrowseBudget, clock);
        using var browseToken = CancellationTokenSource.CreateLinkedTokenSource(token, limit.Token);
        var ranked = folders.Values.OrderByDescending(folder => folder.Matches.Count)
            .ThenByDescending(folder => folder.Hit.Peer.FreeSlot).ThenBy(folder => folder.Hit.Peer.QueueLength)
            .ThenByDescending(folder => folder.Hit.Peer.Speed).Take(AlbumFolderLimit).Select(folder => folder.Hit);
        return (await Task.WhenAll(ranked.Select(BrowseAsync)).ConfigureAwait(false)).OfType<AlbumCandidate>().ToArray();

        async Task<AlbumCandidate?> BrowseAsync(SoulseekHit folder)
        {
            try
            {
                await _albumFolderSlots.WaitAsync(browseToken.Token).ConfigureAwait(false);
                try
                {
                    var files = await FolderAsync(folder, browseToken.Token).ConfigureAwait(false);
                    return SoulseekAlbums.Match(edition, folder.Peer, files, owned);
                }
                finally
                {
                    _albumFolderSlots.Release();
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                return null;
            }
        }
    }

    internal async Task<DownloadCandidate[]> CopiesAsync(DiscographyEdition edition, DiscographyTrack track, CancellationToken token)
    {
        if (!IsEnabled)
            return [];
        var hits = new List<SoulseekHit>();
        var artist = track.Artist ?? edition.Artist;
        await foreach (var (hit, _) in FindAsync(new(artist, track.Title, edition.Title), token).ConfigureAwait(false))
        {
            var parsed = SoulseekPaths.Parse(hit.File, track.DurationMs);
            if (SoulseekAlbums.TitleMatches(parsed, track) && SoulseekQuery.Matches(artist, parsed.Artist, hit.File.Path) &&
                (parsed.DurationMs is null || track.DurationMs is null || DiscographyMatching.DurationMatches(parsed.DurationMs, track.DurationMs)))
                hits.Add(hit);
        }
        var ranked = SoulseekReference.Order(hits).Select(hit => (Hit: hit, Track: SoulseekPaths.Parse(hit.File, track.DurationMs))).ToArray();
        if (ranked.Length == 0)
            return [];
        var selected = ranked[0].Track;
        var profile = QualityProfile.GroupOf(new(selected.Extension, selected.Bitrate));
        return ranked.Where(copy => copy.Track.Extension == selected.Extension &&
            QualityProfile.GroupOf(new(copy.Track.Extension, copy.Track.Bitrate)) == profile)
            .Select(copy => Candidate(copy.Hit, track.DurationMs)).ToArray();
    }

    internal static DownloadCandidate Candidate(SoulseekHit hit, long? duration)
    {
        var track = SoulseekPaths.Parse(hit.File, duration);
        return new(SourceIds.Soulseek + ":" + SoulseekReference.Id(hit), track.Title, null, track.Quality, SourceIds.Soulseek,
            track.DurationMs, SoulseekReference.Address(hit));
    }
}

public sealed record SoulseekResult(SoulseekHit Hit, bool PhrasesReceived);
