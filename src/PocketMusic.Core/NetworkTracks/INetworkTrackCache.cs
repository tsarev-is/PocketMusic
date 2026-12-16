namespace PocketMusic.Core.NetworkTracks;

/// <summary>
/// The received parts of the streams of network tracks, kept on the phone by the ID of the track.
/// </summary>
public interface INetworkTrackCache
{
    /// <summary>
    /// How much of a track is here from its beginning without a gap, in bytes.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    /// <returns>
    /// The bytes; 0 without any.
    /// </returns>
    long CachedBytes(string id);

    /// <summary>
    /// How long the whole stream of a track is.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    /// <returns>
    /// The bytes, or <see langword="null"/> before the source has told it.
    /// </returns>
    long? Length(string id);

    /// <summary>
    /// How much of a track is not here, wherever the gaps are.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    /// <returns>
    /// The bytes, or <see langword="null"/> while the length of the stream is not known.
    /// </returns>
    long? Missing(string id);

    /// <summary>
    /// Whether the whole stream of a track is here: then it plays and is kept without a network.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when nothing of it is missing.
    /// </returns>
    bool IsWhole(string id);

    /// <summary>
    /// Writes the whole stream of a track into a file.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    /// <param name="path">
    /// The file, which does not exist yet.
    /// </param>
    /// <param name="token">
    /// Stops the copying.
    /// </param>
    /// <returns>
    /// Whether the file was written; <see langword="false"/> when a part of the stream is missing. The caller removes what a failed copy has left.
    /// </returns>
    Task<bool> CopyAsync(string id, string path, CancellationToken token);

    /// <summary>
    /// Forgets what was received of a track: another format of it cannot follow the first bytes of this one.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    void Remove(string id);

    /// <summary>
    /// The tracks whose whole streams are here, asked for at once: a radio looks at hundreds of candidates.
    /// </summary>
    /// <returns>
    /// Their stable IDs.
    /// </returns>
    IReadOnlySet<string> Whole();

    /// <summary>
    /// Names the tracks that were or will be received ahead: they leave after everything else. The names replace the ones before.
    /// </summary>
    /// <param name="ids">
    /// Their stable IDs.
    /// </param>
    void Keep(IReadOnlyCollection<string> ids);

    /// <summary>
    /// Keeps the track that plays and the one after it out of the eviction.
    /// </summary>
    /// <param name="current">
    /// The stable ID of the track that plays, or <see langword="null"/> for a file.
    /// </param>
    /// <param name="next">
    /// The stable ID of the track after it, or <see langword="null"/> for a file.
    /// </param>
    void Hold(string? current, string? next);

    /// <summary>
    /// How much the cache takes, in bytes.
    /// </summary>
    /// <returns>
    /// The size.
    /// </returns>
    long Size();

    /// <summary>
    /// «Очистить»: removes everything except the track that plays; what is being received of the others ends.
    /// </summary>
    /// <returns>
    /// How many bytes were freed.
    /// </returns>
    long Clear();

    /// <summary>
    /// Changes the limit; what is above a smaller one is evicted at once.
    /// </summary>
    /// <param name="bytes">
    /// The limit.
    /// </param>
    void SetLimit(long bytes);
}

/// <summary>
/// Receives whole streams before anybody plays them.
/// </summary>
public interface INetworkStockFiller
{
    /// <summary>
    /// Receives what is missing of a stream, on a thread that gives way to everything else.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    /// <param name="token">
    /// Ends the receiving at once, also a search for the address and a request under way; what came stays.
    /// </param>
    /// <param name="holds">
    /// Whether the conditions of the work hold now: asked again before the address is asked for and before every request leaves.
    /// </param>
    /// <returns>
    /// Whether the whole stream is here now.
    /// </returns>
    /// <exception cref="OperationCanceledException">
    /// The receiving was ended.
    /// </exception>
    Task<bool> FillAsync(string id, CancellationToken token, Func<bool> holds);
}
