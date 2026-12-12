using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Sources.YouTube;

namespace PocketMusic.Core.Diagnostics;

internal sealed record DiagnosticEntry(DateTimeOffset Ts, string Level, string Category, string? Code, string Message,
    Dictionary<string, string> Props);

/// <summary>
/// Writes redacted JSON lines in a bounded rotation on a background worker.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider, IAsyncDisposable
{
    /// <summary>
    /// The largest size of one ordinary log file.
    /// </summary>
    public const int FileLimit = 864 * 1024;
    /// <summary>
    /// The number of ordinary log files kept in rotation.
    /// </summary>
    public const int FileCount = 4;
    /// <summary>
    /// The largest size of one crash file.
    /// </summary>
    public const int CrashFileLimit = 256 * 1024;
    /// <summary>
    /// The number of crash files kept in rotation.
    /// </summary>
    public const int CrashFileCount = 2;

    private readonly Lock _crashLock = new();
    private bool _crashTrimmed;
    private const int MessageLimit = 4 * 1024;
    private const int PropLimit = 2 * 1024;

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

    /// <summary>
    /// Waits until the records queued so far reach the file, or until the timeout ends.
    /// </summary>
    /// <remarks>
    /// A crash handler calls this before the process ends. It must not block the process for long.
    /// </remarks>
    public bool Drain(TimeSpan timeout)
    {
        var flushed = new TaskCompletionSource<IReadOnlyList<(string Name, byte[] Bytes)>>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.Writer.TryWrite(new Work(null, null, flushed))) return false;
        try { return flushed.Task.Wait(timeout); }
        catch (AggregateException) { return false; }
    }

    /// <summary>
    /// Appends a record to the crash file on the calling thread, before the method returns.
    /// </summary>
    /// <remarks>
    /// The background writer can lose its queue when the process dies, so crash reports and exit records bypass it. A
    /// record larger than one crash file is split into numbered parts that each carry its metadata.
    /// </remarks>
    /// <returns>
    /// Whether every part reached the disk.
    /// </returns>
    internal bool WriteNow(DiagnosticEntry entry)
    {
        lock (_crashLock)
        {
            try
            {
                Directory.CreateDirectory(_directory);
                if (!_crashTrimmed)
                {
                    // Files of an older version may be larger than today's limits; the total stays within the budget.
                    Trim(CrashPath, CrashFileCount, CrashFileLimit);
                    _crashTrimmed = true;
                }
                foreach (var bytes in Parts(entry))
                {
                    var path = CrashPath(0);
                    if (File.Exists(path) && new FileInfo(path).Length + bytes.Length + 1 > CrashFileLimit)
                    {
                        for (var index = CrashFileCount - 1; index > 0; index--)
                        {
                            var previous = CrashPath(index - 1);
                            if (File.Exists(previous)) File.Move(previous, CrashPath(index), overwrite: true);
                        }
                    }
                    using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                    stream.Write(bytes);
                    stream.WriteByte((byte)'\n');
                    stream.Flush(flushToDisk: true);
                }
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A full or read-only disk must not replace the original crash.
                return false;
            }
        }
    }

    /// <summary>
    /// Serializes a record, splitting its longest property into parts so that every serialized line fits one crash file.
    /// </summary>
    internal static IEnumerable<byte[]> Parts(DiagnosticEntry entry)
    {
        var whole = JsonSerializer.SerializeToUtf8Bytes(entry, DiagnosticJson.Default.DiagnosticEntry);
        if (whole.Length + 1 <= CrashFileLimit)
        {
            yield return whole;
            yield break;
        }

        var detail = entry.Props.Count == 0 ? null : entry.Props.MaxBy(prop => prop.Value.Length).Key;
        var text = detail is null ? "" : entry.Props[detail];
        var props = entry.Props.Where(prop => prop.Key != detail)
            .ToDictionary(prop => prop.Key, prop => Clip(prop.Value, PropLimit), StringComparer.Ordinal);
        var template = entry with { Message = Clip(entry.Message, MessageLimit), Props = props };
        if (detail is null)
        {
            yield return JsonSerializer.SerializeToUtf8Bytes(template, DiagnosticJson.Default.DiagnosticEntry);
            yield break;
        }

        props[detail] = "";
        props["Part"] = "0000/0000";
        var budget = CrashFileLimit - 1 - JsonSerializer.SerializeToUtf8Bytes(template, DiagnosticJson.Default.DiagnosticEntry).Length - 16;
        var chunks = new List<string>();
        for (var start = 0; start < text.Length;)
        {
            var length = LargestFit(text, start, budget);
            chunks.Add(text.Substring(start, length));
            start += length;
        }
        for (var index = 0; index < chunks.Count; index++)
        {
            var part = new Dictionary<string, string>(props, StringComparer.Ordinal)
            {
                [detail] = chunks[index],
                ["Part"] = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{index + 1}/{chunks.Count}"),
            };
            yield return JsonSerializer.SerializeToUtf8Bytes(template with { Props = part }, DiagnosticJson.Default.DiagnosticEntry);
        }
    }

    // The longest prefix of the rest whose escaped JSON form fits the budget, without splitting a surrogate pair.
    private static int LargestFit(string text, int start, int budget)
    {
        int low = 1, high = Math.Min(text.Length - start, budget);
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (JsonEncodedText.Encode(text.AsSpan(start, middle)).EncodedUtf8Bytes.Length <= budget) low = middle;
            else high = middle - 1;
        }
        if (low > 1 && start + low < text.Length && char.IsHighSurrogate(text[start + low - 1])) low--;
        return low;
    }

    private static string Clip(string text, int limit) => text.Length > limit ? text[..limit] + " [truncated]" : text;

    // Keeps the newest whole lines of each file within the limit and removes files beyond the count.
    private void Trim(Func<int, string> name, int count, int limit)
    {
        foreach (var path in Directory.EnumerateFiles(_directory, Path.GetFileName(name(0)).Replace("-0.", "-*.", StringComparison.Ordinal)))
        {
            var suffix = Path.GetFileNameWithoutExtension(path).Split('-').Last();
            if (!int.TryParse(suffix, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index)) continue;
            if (index >= count)
            {
                File.Delete(path);
                continue;
            }
            var length = new FileInfo(path).Length;
            if (length <= limit) continue;
            var tail = new byte[limit];
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                input.Seek(length - limit, SeekOrigin.Begin);
                input.ReadExactly(tail);
            }
            var first = Array.IndexOf(tail, (byte)'\n') + 1;
            var temporary = path + ".tmp";
            File.WriteAllBytes(temporary, tail[first..]);
            File.Move(temporary, path, overwrite: true);
        }
    }

    internal TimeProvider Clock => _clock;

    public void Dispose() => _queue.Writer.TryComplete();

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await _writer.ConfigureAwait(false);
    }

    private async Task ConsumeAsync()
    {
        FileStream? stream = null;
        var repeats = new Dictionary<(string Code, string Part, string Failure), (long Offset, DiagnosticEntry First, int Count)>();
        try
        {
            try
            {
                if (Directory.Exists(_directory)) Trim(FilePath, FileCount, FileLimit);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The budget is enforced again by the next rotation.
            }
            await foreach (var work in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    if (work.Flushed is { } flushed)
                    {
                        stream?.Flush();
                        flushed.TrySetResult([]);
                        continue;
                    }

                    if (work.Snapshot is { } snapshot)
                    {
                        stream?.Flush();
                        snapshot.TrySetResult(ReadSnapshot());
                        continue;
                    }

                    var entry = work.Entry!;
                    var key = RepeatKey(entry, out var increment);
                    if (key != null) entry = WithCount(entry, increment);
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(entry, DiagnosticJson.Default.DiagnosticEntry);
                    if (bytes.Length >= FileLimit) continue;
                    stream ??= Open();
                    // A fixed-width counter keeps the line immediately available to crash dumps and exports.
                    if (key is { } group && repeats.TryGetValue(group, out var previous)
                        && entry.Ts - previous.First.Ts < TimeSpan.FromMinutes(1))
                    {
                        var count = previous.Count + increment;
                        var updated = WithCount(previous.First, count);
                        var replacement = JsonSerializer.SerializeToUtf8Bytes(updated, DiagnosticJson.Default.DiagnosticEntry);
                        try
                        {
                            stream.Position = previous.Offset;
                            stream.Write(replacement);
                        }
                        finally { stream.Seek(0, SeekOrigin.End); }
                        repeats[group] = (previous.Offset, previous.First, count);
                        continue;
                    }
                    if (stream.Length + bytes.Length + 1 > FileLimit)
                    {
                        stream.Dispose();
                        stream = null;
                        repeats.Clear();
                        Rotate();
                        stream = Open();
                    }
                    if (key is { } first)
                        repeats[first] = (stream.Position, entry, increment);
                    stream.Write(bytes);
                    stream.WriteByte((byte)'\n');
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    work.Snapshot?.TrySetException(exception);
                    work.Flushed?.TrySetResult([]);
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

    private static (string Code, string Part, string Failure)? RepeatKey(DiagnosticEntry entry, out int increment)
    {
        increment = 0;
        if (entry.Code is not (YouTubeDiagnostics.Search or YouTubeDiagnostics.Catalog)
            || !entry.Props.TryGetValue("Part", out var part) || !entry.Props.TryGetValue("Failure", out var failure)
            || !entry.Props.TryGetValue("Count", out var count)
            || !int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out increment) || !entry.Message.EndsWith(count, StringComparison.Ordinal)) return null;
        return (entry.Code, part, failure);
    }

    private static DiagnosticEntry WithCount(DiagnosticEntry first, int count)
    {
        var value = count.ToString(CultureInfo.InvariantCulture).PadRight(10);
        return first with
        {
            Props = new(first.Props) { ["Count"] = value },
            Message = first.Message[..^first.Props["Count"].Length] + value,
        };
    }

    private string FilePath(int index) => Path.Combine(_directory, $"pm-{index}.log");

    private string CrashPath(int index) => Path.Combine(_directory, $"crash-{index}.log");

    private (string Name, byte[] Bytes)[] ReadSnapshot()
    {
        List<(string Name, byte[] Bytes)> files;
        lock (_crashLock)
        {
            files = Enumerable.Range(0, CrashFileCount).Reverse().Select(CrashPath).Where(File.Exists)
                .Select(path => (Path.GetFileName(path), File.ReadAllBytes(path))).ToList();
        }
        files.AddRange(Enumerable.Range(0, FileCount).Reverse().Select(FilePath).Where(File.Exists)
            .Select(path => (Path.GetFileName(path), File.ReadAllBytes(path))));
        return files.ToArray();
    }

    private FileStream Open()
    {
        Directory.CreateDirectory(_directory);
        var stream = new FileStream(FilePath(0), FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        stream.Seek(0, SeekOrigin.End);
        return stream;
    }

    private void Rotate()
    {
        for (var index = FileCount - 1; index > 0; index--)
        {
            var previous = FilePath(index - 1);
            if (File.Exists(previous)) File.Move(previous, FilePath(index), overwrite: true);
        }
    }

    private sealed record Work(DiagnosticEntry? Entry, TaskCompletionSource<IReadOnlyList<(string Name, byte[] Bytes)>>? Snapshot,
        TaskCompletionSource<IReadOnlyList<(string Name, byte[] Bytes)>>? Flushed = null);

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
