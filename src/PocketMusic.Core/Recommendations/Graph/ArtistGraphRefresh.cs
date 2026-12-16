using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Background;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.ListenBrainz;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Recommendations.Graph;

/// <summary>
/// How a run of <see cref="ArtistGraphRefresh"/> ended.
/// </summary>
public enum GraphRefreshOutcome
{
    /// <summary>
    /// Everything that was due was asked, or the portion of the day is over.
    /// </summary>
    Done,

    /// <summary>
    /// The owner switched the operation off: nothing was asked.
    /// </summary>
    Disabled,

    /// <summary>
    /// The run waits for Wi-Fi or for the end of the music and should run again.
    /// </summary>
    Deferred,
}

/// <summary>
/// The daily batch of «Похожесть и новые релизы»: asks ListenBrainz and MusicBrainz about the artists of the library by their MusicBrainz
/// IDs, in portions. The order is the age of the saved answer, never the taste, so that the choice of the artists tells nothing about it.
/// </summary>
public sealed class ArtistGraphRefresh
{
    /// <summary>
    /// How many artists one run asks about at most.
    /// </summary>
    internal const int Portion = 250;

    internal static readonly TimeSpan Fresh = TimeSpan.FromDays(30);

    private const double SimilarWeight = 1;
    private const double MemberWeight = 1;
    private const double CollaborationWeight = 0.7;

    // Artists of the library are always kept; of the others only the closest, which the owner may meet as a similar artist.
    private const int OtherArtists = 20;

    private readonly LibraryDbWriter _writer;
    private readonly ListenBrainzClient _listenBrainz;
    private readonly MusicBrainzClient _musicBrainz;
    private readonly ExternalServices _services;
    private readonly TimeProvider _clock;
    private readonly ILogger<ArtistGraphRefresh> _logger;
    private readonly IPlayingTracks? _playing;

    internal ArtistGraphRefresh(LibraryDbWriter writer, ListenBrainzClient listenBrainz, MusicBrainzClient musicBrainz, ExternalServices services,
        TimeProvider clock, ILogger<ArtistGraphRefresh> logger, IPlayingTracks? playing = null)
    {
        _writer = writer;
        _listenBrainz = listenBrainz;
        _musicBrainz = musicBrainz;
        _services = services;
        _clock = clock;
        _logger = logger;
        _playing = playing;
    }

    private bool MayAsk() => _playing is not { IsPlaying: true };

    /// <summary>
    /// Asks about the artists whose answers are missing or older than 30 days.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops the run; the answers received so far are kept.
    /// </param>
    /// <returns>
    /// How the run ended.
    /// </returns>
    public async Task<GraphRefreshOutcome> RunAsync(CancellationToken cancellationToken)
    {
        if (!_services.IsOperationEnabled(OutboundOperation.ArtistSimilarity))
        {
            return GraphRefreshOutcome.Disabled;
        }

        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);

        // One intent for the run: «Что приложение отправляло» shows one line for each service, not one for each artist.
        var intent = OutboundIntent.Similarity(MayAsk);
        bool listenBrainz = true, musicBrainz = _services.IsEnabled(OutboundProvider.MusicBrainz);
        var asked = 0;
        try
        {
            // Each service has its own queue: while one is down, the other still gets to every artist.
            var similarDue = await DueAsync(ListenBrainzClient.CacheProvider, cancellationToken).ConfigureAwait(false);
            var relationsDue = await DueAsync(MusicBrainzClient.RelationsProvider, cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < Math.Max(listenBrainz ? similarDue.Count : 0, musicBrainz ? relationsDue.Count : 0); i++)
            {
                ScheduledRun.Check(cancellationToken);
                if (listenBrainz && i < similarDue.Count)
                {
                    var mbid = similarDue[i];
                    listenBrainz = await TryAsync("ListenBrainz", async () =>
                    {
                        var (similar, answer) = await _listenBrainz.LoadSimilarAsync(mbid, intent, cancellationToken).ConfigureAwait(false);
                        await StoreSimilarAsync(mbid, similar, answer, cancellationToken).ConfigureAwait(false);
                        asked++;
                    }).ConfigureAwait(false);
                }

                if (musicBrainz && i < relationsDue.Count)
                {
                    var mbid = relationsDue[i];
                    musicBrainz = await TryAsync("MusicBrainz", async () =>
                    {
                        var (relations, answer) = await _musicBrainz.LoadArtistRelationsAsync(mbid, intent, cancellationToken).ConfigureAwait(false);
                        await StoreRelationsAsync(mbid, relations, answer, cancellationToken).ConfigureAwait(false);
                        asked++;
                    }).ConfigureAwait(false);
                }
            }
        }
        catch (Exception exception) when (exception is OutboundWifiRequiredException or PlaybackDeferredException)
        {
            return GraphRefreshOutcome.Deferred;
        }
        catch (OutboundServiceDisabledException)
        {
            return GraphRefreshOutcome.Disabled;
        }

        _logger.LogInformation("The graph of artists was refreshed with {Count} answers.", asked);
        return GraphRefreshOutcome.Done;
    }

    // A service that does not answer ends its part of the run; the other one goes on, and the saved answers stay in use.
    private async Task<bool> TryAsync(string service, Func<Task> ask)
    {
        try
        {
            await ask().ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is MetadataUnavailableException or ListenBrainzBusyException)
        {
            _logger.LogInformation("{Service} is left for the next run ({ErrorType}).", service, exception.GetType().Name);
            return false;
        }
    }

    private Task<List<string>> DueAsync(string provider, CancellationToken cancellationToken) => _writer.Database.ReadAsync(c => c.Query(
        """
        SELECT a.mbid FROM (SELECT DISTINCT mbid FROM artist WHERE mbid IS NOT NULL AND kind = 'normal' AND id IN (
            SELECT ra.artist_id FROM recording_artist ra JOIN v_track_visible t ON t.recording_id = ra.recording_id)) a
        LEFT JOIN metadata_cache m ON m.provider = @provider AND m.key = a.mbid
        WHERE coalesce(m.fetched_at, 0) < @old ORDER BY coalesce(m.fetched_at, 0), a.mbid LIMIT @count
        """,
        r => r.GetString(0), ("@old", (_clock.GetUtcNow() - Fresh).ToUnixTimeMilliseconds()), ("@provider", provider), ("@count", Portion)), cancellationToken);

    // The answer becomes fresh in the transaction that writes the connections made of it: a run that is stopped in between asks again.
    private Task StoreSimilarAsync(string mbid, IReadOnlyList<LbSimilarArtist> similar, string answer, CancellationToken cancellationToken) => _writer.ExecuteAsync(c =>
    {
        MetadataCache.Put(c, ListenBrainzClient.CacheProvider, mbid, answer, Fresh, _clock.GetUtcNow());
        var node = ArtistGraph.Node(mbid);
        c.Execute("DELETE FROM artist_edge WHERE a = @node AND kind = 'lb_sim'", ("@node", node));
        var own = OwnArtists(c);
        var others = 0;
        var kept = similar.Where(s => own.Contains(s.Mbid) || others++ < OtherArtists).ToArray();
        ArtistGraphStore.Write(c, kept.Select(s => new ArtistEdge(node, ArtistGraph.Node(s.Mbid), ArtistEdgeKind.Similar, SimilarWeight * s.Score)), Now);
        Name(c, kept.Select(s => (s.Mbid, s.Name)));
    }, cancellationToken);

    private Task StoreRelationsAsync(string mbid, MbArtistDetails details, string answer, CancellationToken cancellationToken) => _writer.ExecuteAsync(c =>
    {
        MetadataCache.Put(c, MusicBrainzClient.RelationsProvider, mbid, answer, Fresh, _clock.GetUtcNow());
        StoreAliases(c, mbid, details.Aliases);
        var relations = details.Relations;
        var node = ArtistGraph.Node(mbid);
        c.Execute("DELETE FROM artist_edge WHERE (a = @node OR b = @node) AND kind IN ('mb_member', 'mb_collab')", ("@node", node));
        ArtistGraphStore.Write(c, relations.Select(relation => relation.Kind switch
        {
            MbArtistRelationKind.MemberOf => new ArtistEdge(node, ArtistGraph.Node(relation.ArtistId), ArtistEdgeKind.Member, MemberWeight),
            MbArtistRelationKind.HasMember => new ArtistEdge(ArtistGraph.Node(relation.ArtistId), node, ArtistEdgeKind.Member, MemberWeight),
            _ => new ArtistEdge(node, ArtistGraph.Node(relation.ArtistId), ArtistEdgeKind.Collaboration, CollaborationWeight),
        }), Now);
        Name(c, relations.Select(r => (r.ArtistId, r.Name)));
    }, cancellationToken);

    internal static void StoreAliases(SqliteConnection c, string mbid, IReadOnlyList<MbArtistAlias> aliases)
    {
        if (aliases.Count == 0) return;
        c.Execute("DELETE FROM artist_alias WHERE mbid=@m", ("@m", mbid));
        foreach (var alias in aliases)
        {
            var norm = NameNormalizer.Normalize(alias.Name);
            if (norm.Length == 0) continue;
            c.Execute("""
                INSERT OR IGNORE INTO artist_alias(mbid,name,name_norm,locale,kind) VALUES(@m,@name,@norm,@locale,@kind)
                """, ("@m", mbid), ("@name", alias.Name), ("@norm", norm), ("@locale", alias.Locale), ("@kind", alias.Kind));
        }
    }

    private long Now => _clock.GetUtcNow().ToUnixTimeMilliseconds();

    private static HashSet<string> OwnArtists(SqliteConnection connection) =>
        connection.Query("SELECT DISTINCT mbid FROM artist WHERE mbid IS NOT NULL", r => r.GetString(0)).ToHashSet(StringComparer.Ordinal);

    private static void Name(SqliteConnection connection, IEnumerable<(string Mbid, string Name)> artists)
    {
        foreach (var (mbid, name) in artists)
        {
            connection.Execute(
                "INSERT INTO graph_artist (key, mbid, name) VALUES (@key, @mbid, @name) ON CONFLICT (key) DO UPDATE SET name = excluded.name",
                ("@key", ArtistGraph.Node(mbid)), ("@mbid", mbid), ("@name", name));
        }
    }
}
