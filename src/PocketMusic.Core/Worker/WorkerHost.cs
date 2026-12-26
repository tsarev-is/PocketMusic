using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Worker;

/// <summary>
/// The side of the worker: answers the requests that come over a stream. It keeps nothing between them and writes neither to the library nor
/// to the settings.
/// </summary>
public sealed class WorkerHost : ILoggerFactory
{
    private readonly WorkerWire _wire;
    private readonly LocalFileFacts _facts;
    private readonly ConcurrentDictionary<int, CancellationTokenSource> _running = new();

    /// <summary>
    /// Creates the host.
    /// </summary>
    /// <param name="stream">
    /// The stream to the app; the host closes it.
    /// </param>
    /// <param name="files">
    /// The file system of the worker.
    /// </param>
    public WorkerHost(Stream stream, IPublishFileSystem files)
    {
        _wire = new WorkerWire(stream);
        _facts = new LocalFileFacts(files, this);
    }

    /// <summary>
    /// How many requests are being answered.
    /// </summary>
    internal int Running => _running.Count;

    /// <summary>
    /// Answers requests on the quiet threads until the app is gone.
    /// </summary>
    public void Run()
    {
        while (_wire.TryReceive(out var frame))
        {
            var (kind, id) = (frame.Kind, frame.Id);
            if (kind == WorkerMessage.Cancel)
            {
                frame.Release();
                if (_running.TryGetValue(id, out var running))
                {
                    running.Cancel();
                }

                continue;
            }

            var request = frame.Read(WorkerJson.Default.WorkerRequest);
            frame.Release();
            var stop = _running[id] = new CancellationTokenSource();
            _ = QuietThreads.RunAsync(() => Answer(kind, id, request, stop.Token));
        }

        foreach (var running in _running.Values)
        {
            running.Cancel();
        }

        _wire.Dispose();
    }

    private bool Answer(WorkerMessage kind, int id, WorkerRequest request, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (path, json) = (request.Path, WorkerJson.Default);
            return kind switch
            {
                WorkerMessage.Sniff => _wire.Send(WorkerMessage.Answer, id, _facts.Sniff(path), json.SniffResult),
                WorkerMessage.Tags => _wire.Send(WorkerMessage.Answer, id, _facts.Read(path, request.Sniff!, request.WithArtwork), json.TagSnapshot),
                WorkerMessage.Lyrics => _wire.Send(WorkerMessage.Answer, id, _facts.ReadLyrics(path), json.LyricsRead),
                WorkerMessage.Picture => _wire.Send(WorkerMessage.Answer, id, _facts.ReadPicture(path, request.Sha256!)),
                WorkerMessage.LegacyFields => _wire.Send(WorkerMessage.Answer, id, new Dictionary<string, string>(_facts.ReadLegacyFields(path)),
                    json.DictionaryStringString),
                WorkerMessage.Hash => _wire.Send(WorkerMessage.Answer, id, _facts.Hash(path, cancellationToken), json.String),
                _ => _wire.Send(WorkerMessage.Failure, id, []),
            };
        }
        catch (Exception)
        {
            // Whatever it is, the app reads the file itself and meets the same trouble there, if it is one of the file.
            return _wire.Send(WorkerMessage.Failure, id, []);
        }
        finally
        {
            _running.TryRemove(id, out _);
        }
    }

    ILogger ILoggerFactory.CreateLogger(string categoryName) => new Forwarding(_wire, categoryName);

    void ILoggerFactory.AddProvider(ILoggerProvider provider)
    {
    }

    void IDisposable.Dispose() => _wire.Dispose();

    // The file of the log has one writer, the app.
    private sealed class Forwarding(WorkerWire wire, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel is >= LogLevel.Information and not LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var values = state as IReadOnlyList<KeyValuePair<string, object?>> ?? [];
            var line = values is [.., ("{OriginalFormat}", string template)]
                ? new WorkerLogLine(category, logLevel, template, [.. values.SkipLast(1).Select(value => value.Value?.ToString())])
                : new WorkerLogLine(category, logLevel, "{Message}", [formatter(state, exception)]);
            wire.Send(WorkerMessage.Log, 0, line, WorkerJson.Default.WorkerLogLine);
        }
    }
}
