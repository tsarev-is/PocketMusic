using System.Buffers;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Worker;

/// <summary>
/// Reads the files in this very process.
/// </summary>
/// <param name="files">
/// The file system.
/// </param>
/// <param name="loggers">
/// Loggers of the readers.
/// </param>
public sealed class LocalFileFacts(IPublishFileSystem files, ILoggerFactory loggers) : IFileFacts
{
    private readonly TagReader _tags = new(loggers.CreateLogger<TagReader>(), files);
    private readonly LyricsTagReader _lyrics = new(loggers.CreateLogger<LyricsTagReader>(), files);

    /// <inheritdoc />
    public SniffResult Sniff(string path) => _tags.Sniff(path);

    /// <inheritdoc />
    public TagSnapshot Read(string path, SniffResult sniff, bool withArtwork) => _tags.Read(path, sniff, withArtwork);

    /// <inheritdoc />
    public LyricsRead ReadLyrics(string path) => _lyrics.TryRead(path);

    /// <inheritdoc />
    public byte[]? ReadPicture(string path, string sha256) => _tags.ReadPicture(path, sha256);

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string> ReadLegacyFields(string path) => _tags.ReadLegacyFields(path);

    /// <inheritdoc />
    public string Hash(string path, CancellationToken cancellationToken)
    {
        using var stream = files.OpenRead(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            int read;
            while ((read = stream.Read(buffer)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
