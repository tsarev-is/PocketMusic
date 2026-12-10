using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace PocketMusic.Core.Diagnostics;

internal sealed record DiagnosticEntry(DateTimeOffset Ts, string Level, string Category, string? Code, string Message,
    Dictionary<string, string> Props);

/// <summary>
/// Writes redacted JSON lines in a bounded rotation on a background worker.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider, IAsyncDisposable
{
    public const int FileLimit = 1024 * 1024;
    public const int FileCount = 4;

    private readonly string _directory;
    private readonly TimeProvider _clock;
    private readonly LogLevel _minimum;
    private readonly Channel<Work> _queue = Channel.CreateBounded<Work>(new BoundedChannelOptions(4096) { SingleReader = true });
    private readonly Task _writer;

    public FileLoggerProvider(string directory, TimeProvider clock, LogLevel minimum = LogLevel.Information, DiagnosticPrivacy? privacy = null)
    {
        _directory = directory;
        _clock = clock;
        _minimum = minimum;
        Privacy = privacy;
        _writer = Task.Run(ConsumeAsync);
    }

    internal DiagnosticPrivacy? Privacy { get; }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    internal async Task<IReadOnlyList<(string Name, byte[] Bytes)>> SnapshotAsync()
    {
        var snapshot = new TaskCompletionSource<IReadOnlyList<(string Name, byte[] Bytes)>>(TaskCreationOptions.RunContinuationsAsynchronously);
        await _queue.Writer.WriteAsync(new Work(null, snapshot)).ConfigureAwait(false);
        return await snapshot.Task.ConfigureAwait(false);
    }

    public void Dispose() => _queue.Writer.TryComplete();

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await _writer.ConfigureAwait(false);
    }

    private async Task ConsumeAsync()
    {
        FileStream? stream = null;
        try
        {
            await foreach (var work in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    if (work.Snapshot is { } snapshot)
                    {
                        stream?.Flush();
                        snapshot.TrySetResult(Enumerable.Range(0, FileCount).Reverse().Select(FilePath).Where(File.Exists)
                            .Select(path => (Path.GetFileName(path), File.ReadAllBytes(path))).ToArray());
                        continue;
                    }

                    var bytes = JsonSerializer.SerializeToUtf8Bytes(work.Entry, DiagnosticJson.Default.DiagnosticEntry);
                    if (bytes.Length >= FileLimit) continue;
                    stream ??= Open();
                    if (stream.Length + bytes.Length + 1 > FileLimit)
                    {
                        stream.Dispose();
                        stream = null;
                        Rotate();
                        stream = Open();
                    }
                    stream.Write(bytes);
                    stream.WriteByte((byte)'\n');
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    work.Snapshot?.TrySetException(exception);
                }

                if (!_queue.Reader.TryPeek(out _))
                {
                    try { stream?.Flush(); }
                    catch (IOException) { }
                }
            }
        }
        finally
        {
            stream?.Dispose();
        }
    }

    private string FilePath(int index) => Path.Combine(_directory, $"pm-{index}.log");

    private FileStream Open()
    {
        Directory.CreateDirectory(_directory);
        return new FileStream(FilePath(0), FileMode.Append, FileAccess.Write, FileShare.Read);
    }

    private void Rotate()
    {
        for (var index = FileCount - 1; index > 0; index--)
        {
            var previous = FilePath(index - 1);
            if (File.Exists(previous)) File.Move(previous, FilePath(index), overwrite: true);
        }
    }

    private sealed record Work(DiagnosticEntry? Entry, TaskCompletionSource<IReadOnlyList<(string Name, byte[] Bytes)>>? Snapshot);

    private sealed class FileLogger(FileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level != LogLevel.None && level >= owner._minimum;

        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(level)) return;
            var (message, props) = LogRedactor.Capture(state, formatter(state, exception), owner.Privacy);
            if (exception is not null) props["ExceptionType"] = exception.GetType().Name;
            var code = props.GetValueOrDefault("Code") ?? eventId.Name ??
                (eventId.Id == 0 ? null : eventId.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            owner._queue.Writer.TryWrite(new Work(new DiagnosticEntry(owner._clock.GetUtcNow(), level.ToString(),
                category, code, message, props), null));
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DiagnosticEntry))]
[JsonSerializable(typeof(DiagnosticInfo))]
internal sealed partial class DiagnosticJson : JsonSerializerContext;
