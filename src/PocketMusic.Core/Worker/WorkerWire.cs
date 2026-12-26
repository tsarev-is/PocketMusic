using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Recommendations.Editions;

namespace PocketMusic.Core.Worker;

/// <summary>
/// What a message between the app and its worker is.
/// </summary>
internal enum WorkerMessage : byte
{
    Sniff,
    Tags,
    Lyrics,
    Picture,
    LegacyFields,
    Hash,
    Editions,
    Duplicates,

    /// <summary>
    /// The app no longer waits for the request with this number.
    /// </summary>
    Cancel,
    Answer,

    /// <summary>
    /// The request could not be answered; the app does the work itself and sees the reason there.
    /// </summary>
    Failure,

    /// <summary>
    /// A line for the log, which only the app writes.
    /// </summary>
    Log,
}

/// <summary>
/// The arguments of any request; the path is that of the file to read, the library itself for a calculation. The culture is that of the
/// interface: the name of a mood is kept as it was made, and the copies come in the order of the language.
/// </summary>
internal sealed record WorkerRequest(string Path, SniffResult? Sniff = null, bool WithArtwork = false, string? Sha256 = null, EditionRequest? Editions = null, string? Culture = null);

/// <summary>
/// A log line with its values apart from the text: the log hides paths and names by the names of the values.
/// </summary>
internal sealed record WorkerLogLine(string Category, LogLevel Level, string Template, string?[] Values);

/// <summary>
/// One received message; its buffer goes back to the pool with <see cref="Release"/>.
/// </summary>
internal readonly record struct WorkerFrame(WorkerMessage Kind, int Id, byte[] Buffer, int Length)
{
    public ReadOnlySpan<byte> Body => Buffer.AsSpan(0, Length);

    public T Read<T>(JsonTypeInfo<T> type) => JsonSerializer.Deserialize(Body, type)!;

    public void Release() => ArrayPool<byte>.Shared.Return(Buffer);
}

/// <summary>
/// Messages over a stream: the length, the number of the request, the kind and the body. Any thread sends, one receives.
/// </summary>
internal sealed class WorkerWire(Stream stream) : IDisposable
{
    private const int HeaderSize = 9;

    private readonly Lock _sending = new();
    private readonly ArrayBufferWriter<byte> _buffer = new(4096);
    private readonly byte[] _received = new byte[HeaderSize];
    private readonly Utf8JsonWriter _json = new(Stream.Null);

    /// <summary>
    /// Sends a message.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> when the other end is gone.
    /// </returns>
    public bool Send<T>(WorkerMessage kind, int id, T body, JsonTypeInfo<T> type)
    {
        lock (_sending)
        {
            _buffer.ResetWrittenCount();
            _buffer.GetSpan(HeaderSize);
            _buffer.Advance(HeaderSize);
            _json.Reset(_buffer);
            JsonSerializer.Serialize(_json, body, type);
            _json.Flush();
            var message = System.Runtime.InteropServices.MemoryMarshal.AsMemory(_buffer.WrittenMemory).Span;
            WriteHeader(message, kind, id, message.Length - HeaderSize);
            return TryWrite(message, []);
        }
    }

    /// <summary>
    /// Sends a message whose body is bytes as they are.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> when the other end is gone.
    /// </returns>
    public bool Send(WorkerMessage kind, int id, ReadOnlySpan<byte> body)
    {
        Span<byte> header = stackalloc byte[HeaderSize];
        WriteHeader(header, kind, id, body.Length);
        lock (_sending)
        {
            return TryWrite(header, body);
        }
    }

    /// <summary>
    /// Waits for the next message.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> when the other end is gone.
    /// </returns>
    public bool TryReceive(out WorkerFrame frame)
    {
        frame = default;
        try
        {
            stream.ReadExactly(_received);
            var length = BinaryPrimitives.ReadInt32LittleEndian(_received);
            var body = ArrayPool<byte>.Shared.Rent(length);
            stream.ReadExactly(body, 0, length);
            frame = new WorkerFrame((WorkerMessage)_received[8], BinaryPrimitives.ReadInt32LittleEndian(_received.AsSpan(4)), body, length);
            return true;
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            return false;
        }
    }

    public void Dispose() => stream.Dispose();

    private static void WriteHeader(Span<byte> header, WorkerMessage kind, int id, int length)
    {
        BinaryPrimitives.WriteInt32LittleEndian(header, length);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], id);
        header[8] = (byte)kind;
    }

    private bool TryWrite(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second)
    {
        try
        {
            stream.Write(first);
            stream.Write(second);
            return true;
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            return false;
        }
    }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault, IgnoreReadOnlyProperties = true)]
[JsonSerializable(typeof(WorkerRequest))]
[JsonSerializable(typeof(WorkerLogLine))]
[JsonSerializable(typeof(SniffResult))]
[JsonSerializable(typeof(TagSnapshot))]
[JsonSerializable(typeof(LyricsRead))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(string))]
internal sealed partial class WorkerJson : JsonSerializerContext;

// Every value is written: some of these records begin with others than the defaults of the types.
[JsonSourceGenerationOptions(IncludeFields = true, IgnoreReadOnlyProperties = true)]
[JsonSerializable(typeof(IReadOnlyList<EditionDraft>[]))]
[JsonSerializable(typeof(DuplicateReport))]
internal sealed partial class HeavyJson : JsonSerializerContext;
