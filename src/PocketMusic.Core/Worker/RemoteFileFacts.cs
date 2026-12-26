using System.Text.Json;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Worker;

/// <summary>
/// Has the files read by the worker, which starts with the first request and ends when nobody has asked for a while. The worker only saves
/// this process the garbage: whatever it does not answer, and every answer that a file cannot be read, is read again here. So neither its
/// death nor its silence says anything about a file.
/// </summary>
public sealed class RemoteFileFacts : IFileFacts, IDisposable
{
    private const int MostAttempts = 2;
    private const int MostLosses = 3;
    private static readonly TimeSpan LossWindow = TimeSpan.FromMinutes(10);

    private readonly IWorkerLauncher _launcher;
    private readonly LocalFileFacts _here;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly ITimer _idle;
    private readonly Lock _gate = new();
    private readonly Queue<long> _losses = [];
    private volatile WorkerChannel? _channel;
    private int _starts;
    private int _active;
    private bool _off;

    /// <summary>
    /// Creates the reader; the worker is not started yet.
    /// </summary>
    /// <param name="launcher">
    /// Starts the worker.
    /// </param>
    /// <param name="files">
    /// The file system of this process.
    /// </param>
    /// <param name="loggers">
    /// Loggers, also for the lines of the worker.
    /// </param>
    /// <param name="time">
    /// The clock.
    /// </param>
    public RemoteFileFacts(IWorkerLauncher launcher, IPublishFileSystem files, ILoggerFactory loggers, TimeProvider time)
    {
        _launcher = launcher;
        _here = new LocalFileFacts(files, loggers);
        _loggers = loggers;
        _logger = loggers.CreateLogger<RemoteFileFacts>();
        _time = time;
        _idle = time.CreateTimer(_ => EndIdle(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// How long the worker stays without a request.
    /// </summary>
    internal static TimeSpan IdleTime { get; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long one answer may take: far more than the hash of a large file needs.
    /// </summary>
    internal TimeSpan AnswerLimit { get; init; } = TimeSpan.FromMinutes(2);

    /// <inheritdoc />
    public SniffResult Sniff(string path) =>
        Ask(WorkerMessage.Sniff, new(path), frame => frame.Read(WorkerJson.Default.SniffResult) is { IoError: false } sniff ? sniff : null)
        ?? _here.Sniff(path);

    /// <inheritdoc />
    public TagSnapshot Read(string path, SniffResult sniff, bool withArtwork) =>
        Ask(WorkerMessage.Tags, new(path, sniff, withArtwork), frame => frame.Read(WorkerJson.Default.TagSnapshot) is { ReadInterrupted: false } tags ? tags : null)
        ?? _here.Read(path, sniff, withArtwork);

    /// <inheritdoc />
    public LyricsRead ReadLyrics(string path) =>
        Ask(WorkerMessage.Lyrics, new(path), frame => frame.Read(WorkerJson.Default.LyricsRead) is { Readable: true } read ? (LyricsRead?)read : null)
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
        (_channel is null ? null : Ask(WorkerMessage.Picture, new(path, Sha256: sha256), frame => frame.Length > 0 ? frame.Body.ToArray() : null))
        ?? _here.ReadPicture(path, sha256);

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string> ReadLegacyFields(string path) =>
        Ask(WorkerMessage.LegacyFields, new(path), frame => frame.Read(WorkerJson.Default.DictionaryStringString) is { Count: > 0 } fields ? fields : null)
        ?? _here.ReadLegacyFields(path);

    /// <inheritdoc />
    public string Hash(string path, CancellationToken cancellationToken) =>
        Ask(WorkerMessage.Hash, new(path), frame => frame.Read(WorkerJson.Default.String), cancellationToken) ?? _here.Hash(path, cancellationToken);

    /// <inheritdoc />
    public void Dispose()
    {
        _idle.Dispose();
        lock (_gate)
        {
            _off = true;
            End();
        }
    }

    // Null when the file has to be read here.
    private T? Ask<T>(WorkerMessage kind, WorkerRequest request, Func<WorkerFrame, T?> read, CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; attempt < MostAttempts && _launcher.MayWait; attempt++)
        {
            if (Enter() is not { } channel)
            {
                break;
            }

            try
            {
                if (channel.Ask(kind, request, AnswerLimit, cancellationToken) is { } frame)
                {
                    var answer = frame.Kind == WorkerMessage.Answer ? read(frame) : default;
                    frame.Release();
                    return answer;
                }

                lock (_gate)
                {
                    Lose(channel);
                }
            }
            catch (Exception exception) when (exception is JsonException or NotSupportedException)
            {
                _logger.LogWarning(exception, "An answer of the worker does not parse.");
                break;
            }
            finally
            {
                Leave();
            }
        }

        return default;
    }

    private WorkerChannel? Enter()
    {
        var starts = Volatile.Read(ref _starts);
        lock (_gate)
        {
            if (_channel is { IsLost: true } gone)
            {
                Lose(gone);
            }

            // Who waited here while another start failed does not wait for one more.
            if (_channel is null && !_off && _starts == starts)
            {
                _starts++;
                if (_launcher.Start() is { } stream)
                {
                    _channel = new WorkerChannel(stream, _loggers);
                }
                else
                {
                    _logger.LogWarning("The worker did not start.");
                    End();
                    CountLoss();
                }
            }

            if (_channel is not null)
            {
                _active++;
            }

            return _channel;
        }
    }

    private void Leave()
    {
        lock (_gate)
        {
            if (--_active == 0 && !_off)
            {
                _idle.Change(IdleTime, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void EndIdle()
    {
        lock (_gate)
        {
            if (_active == 0)
            {
                End();
            }
        }
    }

    private void End()
    {
        _channel?.Dispose();
        _channel = null;
        _launcher.Stop();
    }

    private void Lose(WorkerChannel channel)
    {
        if (_channel != channel)
        {
            return;
        }

        End();

        // The system may take an idle worker whenever it needs the memory.
        if (_active > 0)
        {
            _logger.LogWarning("The worker was lost during its work.");
            CountLoss();
        }
    }

    private void CountLoss()
    {
        _losses.Enqueue(_time.GetTimestamp());
        while (_time.GetElapsedTime(_losses.Peek()) > LossWindow)
        {
            _losses.Dequeue();
        }

        if (_losses.Count >= MostLosses)
        {
            _off = true;
            _logger.LogWarning("The worker is off until the next start of the app.");
        }
    }
}
