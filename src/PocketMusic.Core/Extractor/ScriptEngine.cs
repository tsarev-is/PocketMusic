using System.Text;
using Microsoft.Extensions.Logging;

namespace PocketMusic.Core.Extractor;

/// <summary>
/// Runs the programs with which yt-dlp solves the JavaScript challenges of YouTube, in place of the JavaScript runtime that yt-dlp starts
/// itself. The resident extractor hands them over; without an engine, or when it fails, yt-dlp solves the challenges with QuickJS.
/// </summary>
internal interface IScriptEngine
{
    /// <summary>
    /// Whether the engine takes programs now.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Runs a program that prints its result with <c>console.log</c>, as yt-dlp writes it for a JavaScript runtime.
    /// </summary>
    /// <param name="program">
    /// The program.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the program.
    /// </param>
    /// <param name="patient">
    /// Whether nobody waits for the program, so that it may take longer.
    /// </param>
    /// <returns>
    /// What the program printed.
    /// </returns>
    Task<string> RunAsync(string program, CancellationToken cancellationToken, bool patient = false);

    /// <summary>
    /// yt-dlp took what the last program printed: the failures in a row start again from none.
    /// </summary>
    void Accept();

    /// <summary>
    /// What the last program printed was rejected, by yt-dlp or because the address that came of it was refused: the engine counts it as a
    /// failure and starts the next program afresh.
    /// </summary>
    void Reject();

    /// <summary>
    /// Lets go of the memory of the engine: the system is short of it.
    /// </summary>
    void Unload();
}

/// <summary>
/// A JavaScript sandbox of the platform: one V8 isolate that keeps its globals from one script to the next. Disposing it returns at once; the
/// platform ends its process in the background.
/// </summary>
internal interface IScriptSandbox : IDisposable
{
    /// <summary>
    /// Evaluates a script.
    /// </summary>
    /// <param name="script">
    /// The script; its last expression is a string.
    /// </param>
    /// <param name="timeout">
    /// The longest the platform lets the script run, even when the cancellation does not reach it.
    /// </param>
    /// <param name="cancellationToken">
    /// Ends the evaluation, also before it starts.
    /// </param>
    /// <returns>
    /// The string the script ends with. The task ends only when the script has let go of the isolate: after a cancellation, the next script
    /// cannot be ended by it any more.
    /// </returns>
    Task<string> EvaluateAsync(string script, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>
/// The engine over a sandbox of the platform. The sandbox starts at the first program and serves the next ones; it ends after
/// <see cref="Idle"/> without a program, when memory is short and after a failure, and the next program starts a new one. Starting the
/// sandbox and running a program share one deadline, so that QuickJS still has time after a V8 that does not answer. A device without a
/// sandbox leaves the challenges to QuickJS until the app starts again; <see cref="FailuresInARow"/> failures in a row leave them to QuickJS for
/// <see cref="Cooldown"/>, after which a new sandbox is tried.
/// </summary>
internal sealed class SandboxScriptEngine : IScriptEngine, IDisposable
{
    /// <summary>
    /// How long the sandbox waits for the next program.
    /// </summary>
    internal static readonly TimeSpan Idle = ResidentExtractor.Idle;

    /// <summary>
    /// The time for starting the sandbox and running the first program together. Playback waits 30 s for the first address of a network
    /// track; after a V8 that does not answer, QuickJS keeps more than 20 s for its 8 to 15.
    /// </summary>
    internal static readonly TimeSpan FirstBudget = TimeSpan.FromSeconds(8);

    /// <summary>
    /// The time for a program in a sandbox that runs already: V8 solves the challenges of a player in about a second.
    /// </summary>
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The time for a program nobody waits for, with the start of its sandbox. The system gives an app in the background little of the
    /// processor: V8 takes 5 to 8 s there and QuickJS more than a minute, which still fits after it into the two minutes the ready stock
    /// waits for an address.
    /// </summary>
    internal static readonly TimeSpan PatientBudget = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a program that was given up may take to let go of its isolate before the whole sandbox is given up instead.
    /// </summary>
    internal static readonly TimeSpan Retire = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How many failures in a row pause the engine.
    /// </summary>
    internal const int FailuresInARow = 3;

    /// <summary>
    /// How long the engine pauses after failures in a row; after the pause, one more failure is enough for the next one.
    /// </summary>
    internal static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(10);

    private readonly Func<TimeSpan, CancellationToken, Task<IScriptSandbox>> _connect;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly Func<bool> _closing;

    // Held by a program from the start of its sandbox to its end, and by whoever closes the sandbox.
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Guards the fields below and every handoff of the gate, so that a request to close finds the gate either held or free.
    private readonly Lock _lock = new();
    private readonly ITimer _idle;
    private IScriptSandbox? _sandbox;
    private int _failures;
    private DateTimeOffset _coolUntil = DateTimeOffset.MinValue;
    private bool _unsupported;
    private bool _disposed;
    private bool _closeRequested;

    /// <summary>
    /// Creates the engine without starting a sandbox.
    /// </summary>
    /// <param name="connect">
    /// Starts a sandbox within the time given; throws <see cref="NotSupportedException"/> when the device cannot run the programs in one.
    /// </param>
    /// <param name="clock">
    /// Measures the idle time, the deadlines and the pause.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="closing">
    /// Whether the last sandbox is still closing on the platform, which binds no new one until then; meanwhile QuickJS solves the challenges.
    /// </param>
    public SandboxScriptEngine(Func<TimeSpan, CancellationToken, Task<IScriptSandbox>> connect, TimeProvider clock, ILogger logger,
        Func<bool>? closing = null)
    {
        (_connect, _clock, _logger, _closing) = (connect, clock, logger, closing ?? (() => false));
        _idle = clock.CreateTimer(_ => Close(Closing.Idle), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private enum Closing
    {
        Idle,
        Memory,
        Rejected,
        Disposed,
    }

    /// <summary>
    /// Whether a sandbox runs now, for the tests.
    /// </summary>
    internal bool IsRunning => Volatile.Read(ref _sandbox) is not null;

    /// <summary>
    /// Runs under the lock right before a program lets go of the gate, for the tests of that boundary.
    /// </summary>
    internal Action? Handoff { get; set; }

    /// <inheritdoc />
    public bool IsAvailable
    {
        get
        {
            lock (_lock)
            {
                if (_unsupported || _disposed || _clock.GetUtcNow() < _coolUntil)
                    return false;
            }

            // A new sandbox could not be bound before the last one has closed: no waiting for it, and no failure either.
            return Volatile.Read(ref _sandbox) is not null || !_closing();
        }
    }

    /// <inheritdoc />
    public async Task<string> RunAsync(string program, CancellationToken cancellationToken, bool patient = false)
    {
        if (!IsAvailable)
            throw new InvalidOperationException("The script engine is not available.");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_lock)
                ObjectDisposedException.ThrowIf(_disposed, this);
            Arm(Timeout.InfiniteTimeSpan);
            var started = _clock.GetTimestamp();
            var budget = patient ? PatientBudget : _sandbox is null ? FirstBudget : Budget;
            using var deadline = new CancellationTokenSource(budget, _clock);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            try
            {
                var sandbox = _sandbox ?? await ConnectAsync(budget, stop.Token).ConfigureAwait(false);
                var evaluation = sandbox.EvaluateAsync(ScriptProgram.ReturningOutput(program), budget - _clock.GetElapsedTime(started), stop.Token);
                try
                {
                    // Whether the output counts as a success, yt-dlp tells afterwards.
                    return await evaluation.WaitAsync(stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    Observe(evaluation);
                    // The abort of a program that was given up closes the isolate it runs in: the next program may have the isolate only
                    // once this one has let go of it, or a late abort would end the next program. A program that does not end is left behind
                    // with its sandbox.
                    if (cancellationToken.IsCancellationRequested && !await EndedAsync(evaluation).ConfigureAwait(false))
                    {
                        _logger.LogInformation("A given-up JS challenge did not end in V8; its sandbox is closed.");
                        End();
                    }

                    throw;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The extraction was given up: the sandbox has ended the program and serves the next one.
                throw;
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                var timeout = new TimeoutException("V8 did not answer in " + budget.TotalSeconds + " s.");
                Failed(timeout);
                throw timeout;
            }
            catch (ScriptSandboxClosingException)
            {
                // The last sandbox closed later than it was asked for: this challenge goes to QuickJS, and V8 is no worse for it.
                throw;
            }
            catch (NotSupportedException exception)
            {
                lock (_lock)
                    _unsupported = true;
                End();
                _logger.LogInformation("V8 cannot solve JS challenges on this device ({Reason}); QuickJS solves them.", Reason(exception));
                throw;
            }
            catch (Exception exception)
            {
                Failed(exception);
                throw;
            }
        }
        finally
        {
            Finish();
        }
    }

    /// <inheritdoc />
    public void Accept()
    {
        lock (_lock)
            _failures = 0;
    }

    /// <inheritdoc />
    public void Reject()
    {
        _logger.LogInformation("A result of V8 for the JS challenges was rejected; the next ones get a new sandbox.");
        CountFailure();
        Close(Closing.Rejected);
    }

    /// <inheritdoc />
    public void Unload() => Close(Closing.Memory);

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lock)
            _disposed = true;
        Close(Closing.Disposed);
        _idle.Dispose();
    }

    // The first line of a message: the error of a script ends with its stack.
    private static string Reason(Exception exception)
    {
        var message = exception.Message;
        var end = message.IndexOfAny(['\r', '\n']);
        message = end < 0 ? message : message[..end];
        return message.Length <= 200 ? message : message[..200];
    }

    // Whether a given-up program has ended within the time it has to let go of its isolate.
    private async Task<bool> EndedAsync(Task evaluation) =>
        await Task.WhenAny(evaluation, Task.Delay(Retire, _clock)).ConfigureAwait(false) == evaluation;

    // A program left behind may still fail; its error is of no interest then.
    private static void Observe(Task task) => task.ContinueWith(static ended => _ = ended.Exception, CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    // Under the gate. A sandbox that connects after the deadline is closed at once.
    private async Task<IScriptSandbox> ConnectAsync(TimeSpan budget, CancellationToken cancellationToken)
    {
        var starting = _clock.GetTimestamp();
        var connecting = _connect(budget, cancellationToken);
        IScriptSandbox sandbox;
        try
        {
            sandbox = await connecting.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = connecting.ContinueWith(task => task.Result.Dispose(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion,
                TaskScheduler.Default);
            throw;
        }

        Volatile.Write(ref _sandbox, sandbox);
        _logger.LogInformation("The V8 sandbox started in {Ms} ms.", (long)_clock.GetElapsedTime(starting).TotalMilliseconds);
        return sandbox;
    }

    // Under the gate.
    private void Failed(Exception exception)
    {
        End();
        _logger.LogInformation("V8 could not solve the JS challenges ({ErrorType}: {Reason}).", exception.GetType().Name, Reason(exception));
        CountFailure();
    }

    private void CountFailure()
    {
        bool pause;
        lock (_lock)
        {
            pause = ++_failures >= FailuresInARow;
            if (pause)
            {
                _coolUntil = _clock.GetUtcNow() + Cooldown;
                _failures = FailuresInARow - 1;
            }
        }

        if (pause)
            _logger.LogWarning("V8 keeps failing; QuickJS solves the JS challenges for the next {Minutes} minutes.", Cooldown.TotalMinutes);
    }

    // Lets go of the gate. A request to close that came meanwhile is carried out first: the check and the handoff are one step under the lock.
    private void Finish()
    {
        while (true)
        {
            lock (_lock)
            {
                var close = (_closeRequested || _disposed) && Volatile.Read(ref _sandbox) is not null;
                _closeRequested = false;
                if (!close)
                {
                    if (!_disposed && Volatile.Read(ref _sandbox) is not null)
                        Arm(Idle);
                    Handoff?.Invoke();
                    _gate.Release();
                    return;
                }
            }

            End();
        }
    }

    // At once when no program runs; otherwise the program ends the sandbox before it lets go of the gate. The idle timer does not wait.
    private void Close(Closing reason)
    {
        lock (_lock)
        {
            if (!_gate.Wait(0))
            {
                if (reason != Closing.Idle)
                    _closeRequested = true;
                return;
            }
        }

        try
        {
            if (Volatile.Read(ref _sandbox) is null)
                return;
            if (reason == Closing.Idle)
                _logger.LogInformation("The V8 sandbox was closed after {Minutes} minutes without a JS challenge.", Idle.TotalMinutes);
            else if (reason == Closing.Memory)
                _logger.LogInformation("The V8 sandbox was closed to free memory.");
            End();
        }
        finally
        {
            Finish();
        }
    }

    // Under the gate.
    private void End()
    {
        Arm(Timeout.InfiniteTimeSpan);
        var sandbox = Interlocked.Exchange(ref _sandbox, null);
        try
        {
            sandbox?.Dispose();
        }
        catch (Exception exception)
        {
            _logger.LogInformation("The V8 sandbox could not be closed ({ErrorType}).", exception.GetType().Name);
        }
    }

    private void Arm(TimeSpan due)
    {
        try
        {
            _idle.Change(due, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // The engine was disposed meanwhile.
        }
    }
}

/// <summary>
/// Turns a program for a JavaScript runtime into a script for a V8 isolate.
/// </summary>
internal static class ScriptProgram
{
    /// <summary>
    /// A script that runs the program and ends with what it printed. An isolate has no output of its own: the script gives the program a
    /// <c>console</c> that collects its lines, and fails as a runtime fails when the program writes to its error output.
    /// </summary>
    /// <param name="program">
    /// The program.
    /// </param>
    /// <returns>
    /// The script.
    /// </returns>
    /// <remarks>
    /// The program runs in a function of its own, so its declarations do not stay in the isolate for the next program. The line break before
    /// the end keeps a comment on the last line of the program from swallowing it. An isolate has only the language, while the solver of
    /// yt-dlp needs <c>structuredClone</c> since its version 0.9; what the program itself puts in its place stays inside that function, so the
    /// script gives the isolate a global one first.
    /// </remarks>
    public static string ReturningOutput(string program) => new StringBuilder(program.Length + 1024)
        .Append(
            """
            if (typeof globalThis.structuredClone !== 'function')
              globalThis.structuredClone = function (value) { return value === undefined ? value : JSON.parse(JSON.stringify(value)); };
            (function () {
            var __hostOutput = [], __hostErrors = [];
            function __hostLine(args) { return Array.prototype.join.call(args, ' '); }
            var console = {
              log: function () { __hostOutput.push(__hostLine(arguments)); },
              info: function () { __hostOutput.push(__hostLine(arguments)); },
              debug: function () { __hostOutput.push(__hostLine(arguments)); },
              warn: function () { __hostErrors.push(__hostLine(arguments)); },
              error: function () { __hostErrors.push(__hostLine(arguments)); }
            };

            """)
        .Append(program)
        .Append(
            """

            ;
            if (__hostErrors.length) throw new Error(__hostErrors.join('\n'));
            return __hostOutput.join('\n');
            }).call(globalThis)
            """)
        .ToString();
}

/// <summary>
/// The last sandbox of the platform is still closing, and no new one can be bound until it has.
/// </summary>
/// <param name="message">
/// What the platform said.
/// </param>
internal sealed class ScriptSandboxClosingException(string message) : Exception(message);

/// <summary>
/// A script failed in the sandbox of the platform, or the sandbox failed under it.
/// </summary>
/// <param name="message">
/// What failed.
/// </param>
/// <param name="inner">
/// The error of the platform.
/// </param>
internal sealed class ScriptFailedException(string message, Exception? inner = null) : Exception(message, inner);
