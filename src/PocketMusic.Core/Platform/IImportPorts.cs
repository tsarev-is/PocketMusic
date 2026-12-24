namespace PocketMusic.Core.Platform;

/// <summary>
/// Opens the data of a file offered to an import: on Android a <c>content://</c> address read through the content resolver.
/// </summary>
public interface IImportStreams
{
    /// <summary>
    /// Opens the data for reading.
    /// </summary>
    /// <param name="reference">
    /// The address the sender gave (<c>content://</c> or a file path).
    /// </param>
    /// <returns>
    /// A readable stream; the caller disposes it.
    /// </returns>
    Stream OpenRead(string reference);
}

/// <summary>
/// Writes a stream into a staging file and flushes it to the disk; the fakes of the tests fail at a chosen point.
/// </summary>
public interface IStagingWriter
{
    /// <summary>
    /// Copies the stream into a new file and calls <c>fsync</c>.
    /// </summary>
    /// <param name="source">
    /// The data to copy.
    /// </param>
    /// <param name="destination">
    /// Absolute path of the new file; its folder is created, an existing file is replaced.
    /// </param>
    /// <param name="onChunk">
    /// Called with every chunk that was written, in order.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the copy.
    /// </param>
    /// <returns>
    /// The number of bytes written.
    /// </returns>
    long Write(Stream source, string destination, Action<ReadOnlyMemory<byte>> onChunk, CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="IStagingWriter"/> over <c>FileStream</c> with a buffer of 1 MB and <c>Flush(true)</c>.
/// </summary>
public sealed class LocalStagingWriter : IStagingWriter
{
    private const int BufferSize = 1024 * 1024;

    /// <inheritdoc />
    public long Write(Stream source, string destination, Action<ReadOnlyMemory<byte>> onChunk, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize);
        var buffer = new byte[BufferSize];
        long written = 0;
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            output.Write(buffer, 0, read);
            onChunk(buffer.AsMemory(0, read));
            written += read;
        }

        output.Flush(flushToDisk: true);
        return written;
    }
}

/// <summary>
/// <see cref="IImportStreams"/> for plain file paths (the folders of the first-run step and the tests).
/// </summary>
public sealed class LocalImportStreams : IImportStreams
{
    /// <inheritdoc />
    public Stream OpenRead(string reference)
    {
        return new FileStream(reference, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1024 * 1024);
    }
}

/// <summary>
/// A file the owner picked in the system file picker.
/// </summary>
/// <param name="Reference">
/// The <c>content://</c> address.
/// </param>
/// <param name="DisplayName">
/// Name of the file.
/// </param>
/// <param name="Size">
/// Size when the picker reports it.
/// </param>
public sealed record PickedFile(string Reference, string DisplayName, long? Size);

/// <summary>
/// The system file picker of «Добавить файлы»: several audio files and ZIP archives.
/// </summary>
public interface IImportPicker
{
    /// <summary>
    /// Opens the picker and waits for the owner's choice.
    /// </summary>
    /// <returns>
    /// The chosen files; empty when the picker was closed without a choice.
    /// </returns>
    Task<IReadOnlyList<PickedFile>> PickAsync();

    /// <summary>
    /// Asks for a folder with music; only where the app may read the folders of the owner.
    /// </summary>
    /// <returns>
    /// The path of the folder; <see langword="null"/> when none was chosen.
    /// </returns>
    Task<string?> PickFolderAsync() => Task.FromResult<string?>(null);
}
