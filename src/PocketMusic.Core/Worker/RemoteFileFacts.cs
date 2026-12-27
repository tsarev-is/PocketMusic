using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Worker;

/// <summary>
/// Has the files read by the worker. The worker only saves this process the garbage: whatever it does not answer, and every answer that a
/// file cannot be read, is read again here. So neither its death nor its silence says anything about a file.
/// </summary>
/// <param name="worker">
/// The worker.
/// </param>
/// <param name="files">
/// The file system of this process.
/// </param>
/// <param name="loggers">
/// Loggers.
/// </param>
internal sealed class RemoteFileFacts(WorkerClient worker, IPublishFileSystem files, ILoggerFactory loggers) : IFileFacts
{
    private readonly LocalFileFacts _here = new(files, loggers);

    /// <inheritdoc />
    public SniffResult Sniff(string path) =>
        worker.Ask(WorkerMessage.Sniff, new(path), frame => frame.Read(WorkerJson.Default.SniffResult) is { IoError: false } sniff ? sniff : null)
        ?? _here.Sniff(path);

    /// <inheritdoc />
    public TagSnapshot Read(string path, SniffResult sniff, bool withArtwork) =>
        worker.Ask(WorkerMessage.Tags, new(path, sniff, withArtwork), frame => frame.Read(WorkerJson.Default.TagSnapshot) is { ReadInterrupted: false } tags ? tags : null)
        ?? _here.Read(path, sniff, withArtwork);

    /// <inheritdoc />
    public LyricsRead ReadLyrics(string path) =>
        worker.Ask(WorkerMessage.Lyrics, new(path), frame => frame.Read(WorkerJson.Default.LyricsRead) is { Readable: true } read ? (LyricsRead?)read : null)
        ?? _here.ReadLyrics(path);

    /// <summary>
    /// Reads the embedded picture with the given SHA-256 from a file. The screen waits for it, so it does not wait for the start of a worker.
    /// </summary>
    /// <param name="path">
    /// Absolute path of the audio file.
    /// </param>
    /// <param name="sha256">
    /// SHA-256 of the wanted picture.
    /// </param>
    /// <returns>
    /// The picture bytes, or <see langword="null"/> when the file no longer has it.
    /// </returns>
    public byte[]? ReadPicture(string path, string sha256) =>
        (!worker.IsRunning ? null : worker.Ask(WorkerMessage.Picture, new(path, Sha256: sha256), frame => frame.Length > 0 ? frame.Body.ToArray() : null))
        ?? _here.ReadPicture(path, sha256);

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string> ReadLegacyFields(string path) =>
        worker.Ask(WorkerMessage.LegacyFields, new(path), frame => frame.Read(WorkerJson.Default.DictionaryStringString) is { Count: > 0 } fields ? fields : null)
        ?? _here.ReadLegacyFields(path);

    /// <inheritdoc />
    public string Hash(string path, CancellationToken cancellationToken) =>
        worker.Ask(WorkerMessage.Hash, new(path), frame => frame.Read(WorkerJson.Default.String), cancellationToken) ?? _here.Hash(path, cancellationToken);
}
