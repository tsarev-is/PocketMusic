using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.ListenBrainz;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Recommendations.Graph;

namespace PocketMusic.Core.Recommendations.Editions;

/// <summary>
/// The common feed of new releases of ListenBrainz for «Радар релизов» (operation «Похожесть и новые релизы»): once a day on Wi-Fi the whole
/// feed comes down, and only the releases of artists of the collection and of the graph stay. The request names nobody.
/// </summary>
public sealed class FreshReleases
{
    internal const string CacheProvider = "lb-fresh";

    private const string CacheKey = "feed";

    private static readonly TimeSpan Interval = TimeSpan.FromHours(20);

    private readonly LibraryDbWriter _writer;
    private readonly ListenBrainzClient _client;
    private readonly ExternalServices _services;
    private readonly TimeProvider _clock;
    private readonly ILogger<FreshReleases> _logger;
    private readonly IPlayingTracks? _playing;

    internal FreshReleases(LibraryDbWriter writer, ListenBrainzClient client, ExternalServices services, TimeProvider clock, ILogger<FreshReleases> logger,
        IPlayingTracks? playing = null)
    {
        _writer = writer;
        _client = client;
        _services = services;
        _clock = clock;
        _logger = logger;
        _playing = playing;
    }

    /// <summary>
    /// Loads the feed when the saved one is older than a day, and in the night of «Радар релизов» when it is of the day before.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops the request.
    /// </param>
    /// <returns>
    /// How the run ended.
    /// </returns>
    public async Task<GraphRefreshOutcome> RunAsync(CancellationToken cancellationToken)
    {
        if (!_services.IsOperationEnabled(OutboundOperation.NewReleases))
        {
            return GraphRefreshOutcome.Disabled;
        }

        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (await _writer.Database.ReadAsync(c => ArrivedSince(c, NeededSince()), cancellationToken).ConfigureAwait(false))
        {
            return GraphRefreshOutcome.Done;
        }

        try
        {
            var feed = await _client.LoadFreshAsync(OutboundIntent.NewReleases(() => _playing is not { IsPlaying: true }), cancellationToken).ConfigureAwait(false);
            var kept = await _writer.ExecuteAsync(c =>
            {
                MetadataCache.Put(c, CacheProvider, CacheKey, string.Empty, Interval, _clock.GetUtcNow());
                // An excluded artist is kept too: the radar leaves out what the artist made together with a known one.
                var known = c.Query(
                    $"""
                    SELECT mbid FROM (SELECT {ArtistIdentities.Of("a")} AS mbid FROM artist a WHERE a.kind = 'normal') WHERE mbid IS NOT NULL UNION SELECT substr(a, 6) FROM artist_edge WHERE a LIKE 'mbid:%'
                    UNION SELECT substr(b, 6) FROM artist_edge WHERE b LIKE 'mbid:%'
                    UNION SELECT mbid FROM network_artist WHERE mbid IS NOT NULL AND never_at IS NOT NULL
                    """, r => r.GetString(0)).ToHashSet(StringComparer.Ordinal);
                c.Execute("DELETE FROM fresh_release");
                var count = 0;
                foreach (var release in feed.Where(r => r.SecondaryType is not "Compilation"))
                {
                    foreach (var mbid in release.ArtistMbids.Where(known.Contains).Distinct(StringComparer.Ordinal))
                    {
                        count += c.Execute("INSERT INTO fresh_release VALUES (@group, @mbid, @artist, @title, @date, @type) ON CONFLICT DO NOTHING",
                            ("@group", release.ReleaseGroup), ("@mbid", mbid), ("@artist", release.Artist), ("@title", release.Title), ("@date", release.Date), ("@type", release.Type));
                    }
                }

                return count;
            }, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("The feed of new releases was read: {All} releases, {Kept} of known artists.", feed.Count, kept);
            return GraphRefreshOutcome.Done;
        }
        catch (Exception exception) when (exception is OutboundWifiRequiredException or PlaybackDeferredException)
        {
            return GraphRefreshOutcome.Deferred;
        }
        catch (OutboundServiceDisabledException)
        {
            return GraphRefreshOutcome.Disabled;
        }
        catch (Exception exception) when (exception is MetadataUnavailableException or ListenBrainzBusyException)
        {
            _logger.LogInformation("The feed of new releases is left for the next run ({ErrorType}).", exception.GetType().Name);
            return GraphRefreshOutcome.Done;
        }
    }

    /// <summary>
    /// Whether the saved feed is not older than a moment.
    /// </summary>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <param name="moment">
    /// The moment.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when nothing has to be loaded.
    /// </returns>
    internal static bool ArrivedSince(SqliteConnection connection, DateTimeOffset moment) => connection.Scalar<long?>(
        "SELECT fetched_at FROM metadata_cache WHERE provider = @provider AND key = @key", ("@provider", CacheProvider), ("@key", CacheKey)) >= moment.ToUnixTimeMilliseconds();

    private DateTimeOffset NeededSince()
    {
        var due = _clock.GetUtcNow() - Interval;
        var local = _clock.GetLocalNow().DateTime;
        var today = EditionSchedule.ToUtc(local.Date, _clock.LocalTimeZone);
        return EditionSchedule.Target(EditionCatalog.ReleaseRadar, local) == DateOnly.FromDateTime(local) && local.Hour < EditionCatalog.ReleaseRadar.Hour && today > due ? today : due;
    }
}
