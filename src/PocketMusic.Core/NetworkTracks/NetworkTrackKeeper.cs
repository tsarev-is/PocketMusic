using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Settings;

namespace PocketMusic.Core.NetworkTracks;

/// <summary>
/// Keeps network tracks in the collection: a ♥ or «Скачать» puts the exact copy that played into the downloads. When the whole stream is in the
/// cache, the job takes the file from there (<see cref="NetworkTrackFiles"/>). A track the owner has played twice stays by itself.
/// </summary>
public sealed class NetworkTrackKeeper : IDisposable
{
    private readonly NetworkTrackStore _tracks;
    private readonly DownloadCoordinator _downloads;
    private readonly LibraryDbWriter _writer;
    private readonly FavoritesService? _favorites;
    private readonly DownloadJobStore? _jobs;
    private readonly ILogger<NetworkTrackKeeper> _logger;
    private readonly PlayEventRepository? _plays;
    private readonly ISettingsStore? _settings;
    private readonly INetworkTrackCache? _cache;
    private readonly SemaphoreSlim _keeping = new(1, 1);

    // So many counted plays say that a track is worth keeping.
    private const int Plays = 2;

    /// <summary>
    /// Begins to follow the hearts.
    /// </summary>
    /// <param name="tracks">
    /// The network tracks.
    /// </param>
    /// <param name="downloads">
    /// The downloads.
    /// </param>
    /// <param name="writer">
    /// The library, for the recommendation the track came from.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="favorites">
    /// Tells when a ♥ was given, and takes the hearts that moved to the library.
    /// </param>
    /// <param name="jobs">
    /// Tells when a download has made a network track a track of the library.
    /// </param>
    /// <param name="plays">
    /// Tells when a listen to a network track has counted.
    /// </param>
    /// <param name="settings">
    /// The store of «Добавлять в коллекцию, если переслушали».
    /// </param>
    /// <param name="cache">
    /// The streams that are here: only they are kept without being asked for.
    /// </param>
    public NetworkTrackKeeper(NetworkTrackStore tracks, DownloadCoordinator downloads, LibraryDbWriter writer, ILogger<NetworkTrackKeeper> logger, FavoritesService? favorites = null,
        DownloadJobStore? jobs = null, PlayEventRepository? plays = null, ISettingsStore? settings = null, INetworkTrackCache? cache = null)
    {
        (_tracks, _downloads, _writer, _logger, _favorites, _jobs) = (tracks, downloads, writer, logger, favorites, jobs);
        (_plays, _settings, _cache) = (plays, settings, cache);
        if (plays is not null)
        {
            plays.NetworkPlayCounted += OnCounted;
        }

        if (favorites is not null)
        {
            favorites.NetworkTrackLiked += OnLiked;
        }

        if (jobs is not null)
        {
            jobs.NetworkTrackAdopted += OnAdopted;
        }
    }

    /// <summary>
    /// The work a ♥ has started, for the tests.
    /// </summary>
    internal Task Pending { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// «Скачать»: queues the download of a network track. A job that is already under way is not doubled.
    /// </summary>
    /// <param name="trackId">
    /// The negative number of the track.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels before the job is queued.
    /// </param>
    /// <param name="automatic">
    /// Whether the app itself keeps the track, without a touch of the owner.
    /// </param>
    /// <returns>
    /// The job, or <see langword="null"/> when the collection has the track or it is not known.
    /// </returns>
    public async Task<long?> KeepAsync(long trackId, CancellationToken cancellationToken = default, bool automatic = false)
    {
        if ((await _tracks.ReadAsync([trackId], cancellationToken).ConfigureAwait(false)).FirstOrDefault() is not { OwnedTrackId: null } track)
        {
            return null;
        }

        var exposure = await _writer.Database.ReadAsync(
            c => c.Scalar<long?>("SELECT id FROM exposure WHERE track_id = @track ORDER BY shown_at DESC, id DESC LIMIT 1", ("@track", trackId)), cancellationToken).ConfigureAwait(false);
        var copy = NetworkTrackTable.CopyOf(track);
        return await _downloads.EnqueueAsync(NetworkDownloads.Track(copy) with
        {
            Recommendation = exposure is { } shown ? new RecommendedDownload(shown, copy.Raw.Popularity) : null,
        }, automatic).ConfigureAwait(false);
    }

    /// <summary>
    /// Keeps every track that has played twice and whose whole stream is here. One that had a download before is left as the owner left it.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops between two tracks.
    /// </param>
    /// <returns>
    /// How many tracks were added to the downloads.
    /// </returns>
    public async Task<int> KeepReplayedAsync(CancellationToken cancellationToken = default)
    {
        if (_settings?.Get(NetworkTrackSettings.KeepRelistened) != true || _cache is null || _jobs is null)
        {
            return 0;
        }

        // Two listens may end one after the other: each track is looked at once.
        await _keeping.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
            var replayed = await _writer.Database.ReadAsync(Replayed, cancellationToken).ConfigureAwait(false);
            var here = replayed.Where(t => _cache.IsWhole(t.Id)).Select(t => t.TrackId).ToArray();
            var known = await _jobs.OfNetworkTracksAsync(here).ConfigureAwait(false);
            var kept = 0;
            foreach (var track in here.Where(id => !known.ContainsKey(id)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                kept += await KeepAsync(track, cancellationToken, automatic: true).ConfigureAwait(false) is null ? 0 : 1;
            }

            return kept;
        }
        finally
        {
            _keeping.Release();
        }
    }

    /// <summary>
    /// The tracks outside the collection that have played twice and were not refused. Listens of a session that does not count say nothing.
    /// </summary>
    internal static IReadOnlyList<(long TrackId, string Id)> Replayed(SqliteConnection connection) => connection.Query(
        $"""
        SELECT -n.num, n.id FROM network_track n {NetworkTrackTable.ArtistJoin}
        JOIN (SELECT network_track_id id, count(*) plays, max(id) last FROM play_event WHERE network_track_id IS NOT NULL AND counted = 1 AND excluded = 0 GROUP BY network_track_id) e
            ON e.id = n.id
        WHERE e.plays >= {Plays} AND n.owned_track_id IS NULL AND NOT {NetworkTrackTable.Never}
            AND NOT {NetworkTrackTable.Disliked} AND -n.num NOT IN (SELECT value FROM json_each(@excluded))
        ORDER BY e.last DESC
        """, r => (r.GetInt64(0), r.GetString(1)), ("@excluded", Recommendations.Control.ExcludedArtists.TracksJson(connection)));

    /// <summary>
    /// The copy of a track as the search would have shown it, for a download or «Желаемое».
    /// </summary>
    /// <param name="track">
    /// The track.
    /// </param>
    /// <returns>
    /// The copy.
    /// </returns>
    public static NormalizedCopy CopyOf(NetworkTrack track) => NetworkTrackTable.CopyOf(track);

    /// <inheritdoc />
    public void Dispose()
    {
        if (_favorites is not null)
        {
            _favorites.NetworkTrackLiked -= OnLiked;
        }

        if (_jobs is not null)
        {
            _jobs.NetworkTrackAdopted -= OnAdopted;
        }

        if (_plays is not null)
        {
            _plays.NetworkPlayCounted -= OnCounted;
        }
    }

    private void OnLiked(long trackId) => Pending = QuietlyAsync(() => KeepAsync(trackId), "The download of a liked track could not be queued.");

    private void OnCounted(string id) => Pending = QuietlyAsync(async () =>
    {
        await KeepReplayedAsync().ConfigureAwait(false);
        return null;
    }, "A track that has played again could not be kept.");

    private void OnAdopted(long from, long to)
    {
        if (_favorites is { } favorites)
        {
            Pending = QuietlyAsync(async () =>
            {
                await favorites.RefreshAsync().ConfigureAwait(false);
                return null;
            }, "The hearts could not be read again.");
        }
    }

    private async Task QuietlyAsync(Func<Task<long?>> work, string failure)
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "{Failure}", failure);
        }
    }
}

/// <summary>
/// Gives the downloads the whole files of the stream cache.
/// </summary>
/// <param name="cache">
/// The cache.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
public sealed class NetworkTrackFiles(INetworkTrackCache cache, ILogger<NetworkTrackFiles> logger)
{
    /// <summary>
    /// Whether the whole file of a copy is here.
    /// </summary>
    /// <param name="id">
    /// The copy, <c>Source:Id</c>.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when nothing has to be downloaded.
    /// </returns>
    public bool Has(string? id) => id is not null && cache.IsWhole(id);

    /// <summary>
    /// Whether a staged file was copied from the cache.
    /// </summary>
    internal static bool IsFromCache(string? path) => path is not null && Path.GetFileNameWithoutExtension(path).EndsWith(Mark, StringComparison.Ordinal);

    private const string Mark = ".cache";

    /// <summary>
    /// Copies the file of a copy into the folder of its job, under the name the downloader would have given it.
    /// </summary>
    /// <param name="id">
    /// The copy, <c>Source:Id</c>.
    /// </param>
    /// <param name="folder">
    /// The staging folder, which exists.
    /// </param>
    /// <param name="token">
    /// Stops the copying.
    /// </param>
    /// <returns>
    /// The file, or <see langword="null"/> when it has to be downloaded after all.
    /// </returns>
    public async Task<string?> TakeAsync(string id, string folder, CancellationToken token)
    {
        var part = Path.Combine(folder, NameOf(id) + Mark + ".part");
        try
        {
            File.Delete(part);
            if (!await cache.CopyAsync(id, part, token).ConfigureAwait(false) || await ExtensionAsync(part, token).ConfigureAwait(false) is not { } extension)
            {
                File.Delete(part);
                return null;
            }

            var file = part[..^".part".Length] + extension;
            File.Move(part, file, overwrite: true);
            return file;
        }
        catch (OperationCanceledException)
        {
            Discard(part);
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogInformation("A cached stream could not be taken ({ErrorType}); the track is downloaded.", exception.GetType().Name);
            Discard(part);
            return null;
        }
    }

    // The ID may have come from another device: one that could mean a path gives no name.
    private static string NameOf(string id)
    {
        var own = id[(id.IndexOf(':', StringComparison.Ordinal) + 1)..];
        return own.Length is > 0 and <= 64 && own.All(letter => char.IsAsciiLetterOrDigit(letter) || letter is '-' or '_') ? own
            : Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id)));
    }

    // Nobody asks for the copy again when it could not be read or named. That it cannot be deleted either changes nothing about how the taking ended.
    private static void Discard(string part)
    {
        try
        {
            File.Delete(part);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    // The bytes tell the container: the cache knows only the track.
    private static async Task<string?> ExtensionAsync(string path, CancellationToken token)
    {
        var head = new byte[12];
        await using var stream = File.OpenRead(path);
        return await stream.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, token).ConfigureAwait(false) < head.Length ? null
            : head.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x1A, 0x45, 0xDF, 0xA3]) ? ".webm"
            : head.AsSpan(4).StartsWith("ftyp"u8) ? ".m4a"
            : head.AsSpan().StartsWith("ID3"u8) || head[0] == 0xFF && (head[1] & 0xE0) == 0xE0 ? ".mp3" : null;
    }
}
