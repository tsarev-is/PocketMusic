using PocketMusic.Core.Presentation;

namespace PocketMusic.Core.Playback;

/// <summary>
/// The picture that the MediaSession (lock screen, notification) shows for a track: its cover thumbnail, or the placeholder picture of
/// its album.
/// </summary>
/// <param name="ThumbnailPath">
/// The thumbnail file of the cover, or <see langword="null"/> when the track has none (yet).
/// </param>
/// <param name="Placeholder">
/// The placeholder picture of the track's album, shown when <paramref name="ThumbnailPath"/> is <see langword="null"/>.
/// </param>
public sealed record MediaArtwork(string? ThumbnailPath, PlaceholderArt Placeholder);

/// <summary>
/// Chooses the MediaSession picture of every queued track. A cover whose thumbnail is still rendering gets the placeholder and is looked
/// up again after <see cref="RetryDelay"/>; clearing the thumbnail cache (a new <c>generation</c>) forgets every lookup.
/// </summary>
public sealed class MediaSessionArtwork
{
    /// <summary>
    /// How long a missing thumbnail is not looked up again: one placeholder for the whole batch of items.
    /// </summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    private readonly Func<string, string> _thumbnailPath;
    private readonly Func<long> _generation;
    private readonly Func<string, bool> _exists;
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, (string? Path, long RetryAt)> _known = new(StringComparer.Ordinal);
    private long _knownGeneration;

    /// <summary>
    /// Creates the chooser.
    /// </summary>
    /// <param name="thumbnailPath">
    /// The path of the small thumbnail of a cover by its SHA-256.
    /// </param>
    /// <param name="generation">
    /// The generation of the thumbnail cache; it grows when the cache is cleared.
    /// </param>
    /// <param name="clock">
    /// Time source of the retry delay.
    /// </param>
    /// <param name="exists">
    /// Tells whether a file exists; <see cref="File.Exists(string)"/> by default.
    /// </param>
    public MediaSessionArtwork(Func<string, string> thumbnailPath, Func<long> generation, TimeProvider clock, Func<string, bool>? exists = null)
    {
        _thumbnailPath = thumbnailPath;
        _generation = generation;
        _clock = clock;
        _exists = exists ?? File.Exists;
        _knownGeneration = generation();
    }

    /// <summary>
    /// Forgets every lookup (a cover changed).
    /// </summary>
    public void Invalidate() => _known.Clear();

    /// <summary>
    /// Chooses the picture of a track.
    /// </summary>
    /// <param name="track">
    /// The track.
    /// </param>
    /// <returns>
    /// The thumbnail when it is on disk, and the placeholder of the track's album in any case.
    /// </returns>
    public MediaArtwork For(PlaybackTrack track)
    {
        var placeholder = ArtworkPlaceholders.ForTrack(track.TrackId, track.ReleaseId);
        return new MediaArtwork(track.ArtworkHash is { } hash ? Thumbnail(hash) : null, placeholder);
    }

    private string? Thumbnail(string hash)
    {
        var generation = _generation();
        if (_knownGeneration != generation)
        {
            _knownGeneration = generation;
            Invalidate();
        }

        var now = _clock.GetTimestamp();
        if (_known.TryGetValue(hash, out var known) && (known.Path is not null || now < known.RetryAt))
        {
            return known.Path;
        }

        var path = _thumbnailPath(hash);
        if (!_exists(path))
        {
            // The thumbnail may still be rendering: the placeholder for now, another look later.
            _known[hash] = (null, now + (long)(RetryDelay.TotalSeconds * _clock.TimestampFrequency));
            return null;
        }

        _known[hash] = (path, 0);
        return path;
    }
}
