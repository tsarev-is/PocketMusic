using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace PocketMusic.Core.Worker;

/// <summary>
/// The side of the app of one connection to a worker: requests go out from any thread, and one thread takes the answers in.
/// </summary>
internal sealed class WorkerChannel : IDisposable
{
    private readonly WorkerWire _wire;
    private readonly ILoggerFactory _loggers;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<WorkerFrame?>> _waiting = new();
    private volatile bool _lost;
    private int _last;

    public WorkerChannel(Stream stream, ILoggerFactory loggers)
    {
        _wire = new WorkerWire(stream);
        _loggers = loggers;
        new Thread(Receive) { IsBackground = true, Name = "Worker answers" }.UnsafeStart();
    }

    /// <summary>
    /// Whether the worker is gone.
    /// </summary>
    public bool IsLost => _lost;

    /// <summary>
    /// Sends a request and waits for the answer on this thread.
    /// </summary>
    /// <returns>
    /// The answer or the failure, or <see langword="null"/> when the worker is gone or says nothing for <paramref name="limit"/>.
    /// </returns>
    public WorkerFrame? Ask(WorkerMessage kind, WorkerRequest request, TimeSpan limit, CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _last);
        var answer = new TaskCompletionSource<WorkerFrame?>();
        _waiting[id] = answer;
        try
        {
            if (!_wire.Send(kind, id, request, WorkerJson.Default.WorkerRequest))
            {
                _lost = true;
            }

            // The look at IsLost comes after the request is in the list: the thread that takes the answers empties it once.
            return !_lost && answer.Task.Wait(limit, cancellationToken) ? answer.Task.Result : null;
        }
        catch (OperationCanceledException)
        {
            _wire.Send(WorkerMessage.Cancel, id, []);
            throw;
        }
        finally
        {
            _waiting.TryRemove(id, out _);
        }
    }

    public void Dispose() => _wire.Dispose();

    private void Receive()
    {
        try
        {
            while (_wire.TryReceive(out var frame))
            {
                if (frame.Kind == WorkerMessage.Log)
                {
                    var line = frame.Read(WorkerJson.Default.WorkerLogLine);
                    frame.Release();
                    _loggers.CreateLogger(line.Category).Log(line.Level, line.Template, line.Values);
                }
                else if (!_waiting.TryRemove(frame.Id, out var answer) || !answer.TrySetResult(frame))
                {
                    frame.Release();
                }
            }
        }
        catch (Exception exception)
        {
            // Nobody stands above this thread: what escaped it would end the app.
            _loggers.CreateLogger<WorkerChannel>().LogError(exception, "The answers of the worker could not be taken in.");
        }

        _lost = true;
        foreach (var answer in _waiting.Values)
        {
            answer.TrySetResult(null);
        }
    }
}
