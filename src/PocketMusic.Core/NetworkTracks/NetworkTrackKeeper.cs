using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Search.Online;

namespace PocketMusic.Core.NetworkTracks;

/// <summary>
/// Keeps network tracks in the collection: a ♥ or «Скачать» puts the exact copy that played into the downloads. When the whole stream is in the
/// cache, the job takes the file from there (<see cref="NetworkTrackFiles"/>).
/// </summary>
public sealed class NetworkTrackKeeper : IDisposable
{
    private readonly NetworkTrackStore _tracks;
    private readonly DownloadCoordinator _downloads;
    private readonly LibraryDbWriter _writer;
    private readonly FavoritesService? _favorites;
    private readonly DownloadJobStore? _jobs;
    private readonly ILogger<NetworkTrackKeeper> _logger;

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
    public NetworkTrackKeeper(NetworkTrackStore tracks, DownloadCoordinator downloads, LibraryDbWriter writer, ILogger<NetworkTrackKeeper> logger, FavoritesService? favorites = null,
        DownloadJobStore? jobs = null)
    {
        (_tracks, _downloads, _writer, _logger, _favorites, _jobs) = (tracks, downloads, writer, logger, favorites, jobs);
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
    /// <returns>
    /// The job, or <see langword="null"/> when the collection has the track or it is not known.
    /// </returns>
    public async Task<long?> KeepAsync(long trackId, CancellationToken cancellationToken = default)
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
        }).ConfigureAwait(false);
    }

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
    }

    private void OnLiked(long trackId) => Pending = QuietlyAsync(() => KeepAsync(trackId), "The download of a liked track could not be queued.");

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
        var part = Path.Combine(folder, id[(id.IndexOf(':', StringComparison.Ordinal) + 1)..] + Mark + ".part");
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
            File.Delete(part);
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogInformation("A cached stream could not be taken ({ErrorType}); the track is downloaded.", exception.GetType().Name);
            return null;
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
