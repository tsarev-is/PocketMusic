using System.Text.Json;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Restore;

namespace PocketMusic.Core.Worker;

/// <summary>
/// The life of the worker: it starts with the first request, ends when nobody has asked for a while, and is not started again after it was
/// lost too often. While a backup is being restored there is none: it may have the library open.
/// </summary>
internal sealed class WorkerClient : IRestoreParticipant, IDisposable
{
    private const int MostAttempts = 2;
    private const int MostLosses = 3;
    private static readonly TimeSpan LossWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan EndLimit = TimeSpan.FromSeconds(10);

    private readonly IWorkerLauncher _launcher;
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
    private bool _held;

    /// <summary>
    /// Creates the client; the worker is not started yet.
    /// </summary>
    /// <param name="launcher">
    /// Starts the worker.
    /// </param>
    /// <param name="loggers">
    /// Loggers, also for the lines of the worker.
    /// </param>
    /// <param name="time">
    /// The clock.
    /// </param>
    public WorkerClient(IWorkerLauncher launcher, ILoggerFactory loggers, TimeProvider time)
    {
        _launcher = launcher;
        _loggers = loggers;
        _logger = loggers.CreateLogger<WorkerClient>();
        _time = time;
        _idle = time.CreateTimer(_ => EndIdle(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// How long the worker stays without a request.
    /// </summary>
    internal static TimeSpan IdleTime { get; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long one answer may take: far more than the hash of a large file or the comparison of a large library needs.
    /// </summary>
    internal TimeSpan AnswerLimit { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Whether a request would find the worker started.
    /// </summary>
    public bool IsRunning => _channel is not null;

    /// <summary>
    /// Ends the worker and waits for its process: what follows replaces the file of the library.
    /// </summary>
    /// <returns>
    /// A task that ends when the process is gone.
    /// </returns>
    /// <exception cref="IOException">
    /// The process is still there; the restore must not go on.
    /// </exception>
    public Task BeforeSwitchAsync() => Task.Run(() =>
    {
        lock (_gate)
        {
            _held = true;
            End();
        }

        if (!_launcher.WaitForEnd(EndLimit))
        {
            throw new IOException("The worker did not end, and it may have the library open.");
        }
    });

    /// <inheritdoc />
    public Task AfterSwitchAsync(bool switched)
    {
        lock (_gate)
        {
            _held = false;
        }

        return Task.CompletedTask;
    }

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

    /// <summary>
    /// Asks the worker, which starts when it is not there, and waits for the answer on this thread.
    /// </summary>
    /// <typeparam name="T">
    /// What the answer is read into.
    /// </typeparam>
    /// <param name="kind">
    /// What is asked for.
    /// </param>
    /// <param name="request">
    /// Its arguments.
    /// </param>
    /// <param name="read">
    /// Reads the answer.
    /// </param>
    /// <param name="cancellationToken">
    /// Frees the caller at once and tells the worker to stop.
    /// </param>
    /// <returns>
    /// The answer, or <see langword="null"/> when the work has to be done here.
    /// </returns>
    public T? Ask<T>(WorkerMessage kind, WorkerRequest request, Func<WorkerFrame, T?> read, CancellationToken cancellationToken = default)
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

                var died = channel.IsLost;
                lock (_gate)
                {
                    Lose(channel);
                }

                // A worker that says nothing for so long is not waited for twice.
                if (!died)
                {
                    break;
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
            if (_channel is null && !_off && !_held && _starts == starts)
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
