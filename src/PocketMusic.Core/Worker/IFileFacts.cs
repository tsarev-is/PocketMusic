using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Lyrics;

namespace PocketMusic.Core.Worker;

/// <summary>
/// What is read out of an audio file. The reading leaves behind so much garbage that Android does it in a process of its own, away from the
/// memory of the interface.
/// </summary>
public interface IFileFacts
{
    /// <inheritdoc cref="TagReader.Sniff(string)" />
    SniffResult Sniff(string path);

    /// <inheritdoc cref="TagReader.Read(string, SniffResult, bool)" />
    TagSnapshot Read(string path, SniffResult sniff, bool withArtwork);

    /// <inheritdoc cref="LyricsTagReader.TryRead" />
    LyricsRead ReadLyrics(string path);

    /// <inheritdoc cref="TagReader.ReadPicture" />
    byte[]? ReadPicture(string path, string sha256);

    /// <inheritdoc cref="TagReader.ReadLegacyFields" />
    IReadOnlyDictionary<string, string> ReadLegacyFields(string path);

    /// <summary>
    /// Computes the SHA-256 of a file.
    /// </summary>
    /// <param name="path">
    /// Absolute path of the file.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives the file up in the middle.
    /// </param>
    /// <returns>
    /// The hash in lowercase hex.
    /// </returns>
    string Hash(string path, CancellationToken cancellationToken);
}
