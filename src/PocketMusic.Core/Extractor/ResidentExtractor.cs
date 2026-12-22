using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Networking;

namespace PocketMusic.Core.Extractor;

/// <summary>
/// A process of the resident extractor as the platform started it.
/// </summary>
internal interface IResidentProcess
{
    /// <summary>
    /// Writes one line to the standard input of the process.
    /// </summary>
    /// <param name="line">
    /// The line without its end.
    /// </param>
    void Send(string line);

    /// <summary>
    /// Ends the process and the processes it started, at once.
    /// </summary>
    void Kill();
}

/// <summary>
/// Starts a process of the resident extractor.
/// </summary>
/// <param name="command">
/// The command of the process.
/// </param>
/// <param name="onLine">
/// Hears every line of its standard output, on any thread.
/// </param>
/// <param name="onExit">
/// Hears that it ended, after its last line.
/// </param>
/// <returns>
/// The process.
/// </returns>
internal delegate IResidentProcess ResidentLauncher(ExtractorCommand command, Action<string> onLine, Action onExit);

/// <summary>
/// The resident extractor: a Python that has imported yt-dlp once runs the extractions the owner waits for, one after another, instead of a
/// process per extraction. It is started ahead while the app is on the screen and there is a network, and it ends after
/// <see cref="Idle"/> without a command or when the system is short of memory. A cancelled command ends its process, and a new one is started
/// for the next command. The arguments, the output and the checks of the requests are those of a process of its own. With a script engine,
/// the extractor solves the JavaScript challenges of YouTube in it instead of in QuickJS.
/// </summary>
internal sealed class ResidentExtractor : IDisposable
{
    /// <summary>
    /// How long the extractor waits for the next command.
    /// </summary>
    internal static readonly TimeSpan Idle = TimeSpan.FromMinutes(2);

    private readonly Func<string, ExtractorCommand> _command;
    private readonly ResidentLauncher _launch;
    private readonly ILogger _logger;
    private readonly IScriptEngine? _scripts;
    private readonly Lock _lock = new();
    private readonly ITimer _idle;
    private Process? _process;
    private Command? _busy;
    private bool _trim;
    private bool _disposed;

    /// <summary>
    /// Creates the extractor without starting it.
    /// </summary>
    /// <param name="command">
    /// The command of the process of a version directory.
    /// </param>
    /// <param name="launch">
    /// Starts a process.
    /// </param>
    /// <param name="clock">
    /// Measures the idle time.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="scripts">
    /// Solves the JavaScript challenges of YouTube, or <see langword="null"/> to leave them to QuickJS.
    /// </param>
    public ResidentExtractor(Func<string, ExtractorCommand> command, ResidentLauncher launch, TimeProvider clock, ILogger logger,
        IScriptEngine? scripts = null)
    {
        (_command, _launch, _logger, _scripts) = (command, launch, logger, scripts);
        _idle = clock.CreateTimer(_ => OnIdle(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// How many processes were started, for the tests.
    /// </summary>
    internal int Started { get; private set; }

    /// <summary>
    /// Whether a process runs now.
    /// </summary>
    internal bool IsRunning
    {
        get
        {
            lock (_lock)
            {
                return _process is not null;
            }
        }
    }

    /// <summary>
    /// Starts the process of a version ahead, unless it runs already.
    /// </summary>
    /// <param name="versionDirectory">
    /// The directory of the version.
    /// </param>
    public void Warm(string versionDirectory)
    {
        lock (_lock)
        {
            if (_disposed || _busy is not null)
                return;
            _trim = false;
            if (_process is { } running && running.Version != versionDirectory)
                Stop();
            if (_process is null && !TryStart(versionDirectory))
                return;
            _idle.Change(Idle, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// Runs one extraction in the resident process.
    /// </summary>
    /// <param name="versionDirectory">
    /// The directory of the version.
    /// </param>
    /// <param name="args">
    /// The arguments of yt-dlp after the fixed ones.
    /// </param>
    /// <param name="stagingDir">
    /// The working and temporary directory of the extraction.
    /// </param>
    /// <param name="onLine">
    /// Hears every line of the output; it may throw to stop the extraction.
    /// </param>
    /// <param name="token">
    /// Stops the extraction; its process ends with it.
    /// </param>
    /// <param name="checkBeforeStart">
    /// Runs right before the command is sent; throws to keep it back.
    /// </param>
    /// <param name="started">
    /// Hears that the process has taken the command.
    /// </param>
    /// <returns>
    /// The exit code, or <see langword="null"/> when the extractor cannot take the command (it is busy, it could not start, or it ended
    /// before it said anything): the caller then starts a process of its own.
    /// </returns>
    public async Task<int?> TryRunAsync(string versionDirectory, IReadOnlyList<string> args, string stagingDir, Action<ExtractorLine> onLine,
        CancellationToken token, Action? checkBeforeStart = null, Action? started = null)
    {
        token.ThrowIfCancellationRequested();
        var solving = ChallengeSolving.Current;
        Command command;
        lock (_lock)
        {
            if (_disposed || _busy is not null)
                return null;
            if (_process is { } running && running.Version != versionDirectory)
                Stop();
            if (_process is null && !TryStart(versionDirectory))
                return null;
            _idle.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            command = _busy = new Command(_process!, onLine) { Solving = solving };
        }

        try
        {
            checkBeforeStart?.Invoke();
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(stagingDir);
            try
            {
                command.Process.Handle.Send(Request(args, stagingDir, _scripts?.IsAvailable == true && solving?.WithoutV8 != true, solving?.WithoutV8 == true));
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                _logger.LogInformation("The resident extractor did not take a command ({ErrorType}).", exception.GetType().Name);
                lock (_lock)
                {
                    if (_process == command.Process)
                        Stop();
                }

                return null;
            }

            started?.Invoke();
            await using var cancel = token.Register(() => Cancel(command));
            return await command.Done.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        finally
        {
            // A program of the command that still runs in the script engine is given up with it.
            command.Abort.Cancel();
            lock (_lock)
            {
                if (_busy == command)
                    _busy = null;
                if (_process is not null && (_trim || _disposed))
                    Stop();
                // After a cancelled command the next one finds a process ready again, unless the system asked for the memory back.
                else if (_process is not null || command.Cancelled && !command.Trimmed && !_disposed && TryStart(command.Process.Version))
                    _idle.Change(Idle, Timeout.InfiniteTimeSpan);
            }
        }
    }

    /// <summary>
    /// Ends the process because the system is short of memory: at once when it waits, after its extraction when it runs one.
    /// </summary>
    public void Unload()
    {
        lock (_lock)
        {
            if (_busy is not null)
            {
                _trim = true;
                return;
            }

            if (_process is not null)
            {
                _logger.LogInformation("The resident extractor was unloaded to free memory.");
                Stop();
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            if (_busy is null)
                Stop();
        }

        _idle.Dispose();
    }

    // The JSON of one command, written without reflection. «scripts» tells the server that the host solves the JavaScript challenges;
    // «afresh» that what yt-dlp worked out for them and kept in its cache led to a refused address, so it is dropped before the command.
    internal static string Request(IReadOnlyList<string> args, string stagingDir, bool scripts = false, bool afresh = false)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteStartArray("args");
            foreach (var arg in args)
                json.WriteStringValue(arg);
            json.WriteEndArray();
            json.WriteString("cwd", stagingDir);
            json.WriteString("tmp", stagingDir);
            if (scripts)
                json.WriteBoolean("scripts", true);
            if (afresh)
                json.WriteBoolean("afresh", true);
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private bool TryStart(string versionDirectory)
    {
        Process? process = null;
        try
        {
            process = new Process(versionDirectory);
            process.Handle = _launch(_command(versionDirectory), line => OnLine(process, line), () => OnExit(process));
            Started++;
            if (process.Exited)
                return false;
            _process = process;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogInformation("The resident extractor could not start ({ErrorType}).", exception.GetType().Name);
            return false;
        }
    }

    // Under the lock.
    private void Stop()
    {
        if (_process is not { } process)
            return;
        _process = null;
        _trim = false;
        _idle.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        try
        {
            process.Handle.Kill();
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException)
        {
            _logger.LogInformation("The resident extractor could not be stopped ({ErrorType}).", exception.GetType().Name);
        }
    }

    private void OnIdle()
    {
        lock (_lock)
        {
            if (_busy is not null || _process is null)
                return;
            _logger.LogInformation("The resident extractor was unloaded after {Minutes} minutes without a command.", Idle.TotalMinutes);
            Stop();
        }
    }

    private void Cancel(Command command)
    {
        lock (_lock)
        {
            if (_busy != command)
                return;
            // A command cannot be taken back from yt-dlp: its process ends, and the next command gets a new one. The outcome is set first,
            // so that the end of the process does not hand the command to a process of its own.
            command.Cancelled = true;
            command.Trimmed = _trim;
            command.Done.TrySetCanceled();
            if (_process == command.Process)
                Stop();
        }

        // Outside the lock: ending the program of a challenge reaches the sandbox of the script engine.
        command.Abort.Cancel();
    }

    private void OnLine(Process process, string line)
    {
        // A report of a connection is no output of the command: one that has said nothing else can still run in a process of its own.
        if (RouteCounters.Extractor.TryTake(line))
            return;
        Command? command;
        lock (_lock)
        {
            command = _busy?.Process == process ? _busy : null;
        }

        // «PMREADY» and whatever Python says outside a command are no lines of an extraction.
        if (command is null || line.Length < 2 || line[1] != '\t')
            return;
        try
        {
            switch (line[0])
            {
                case 'J':
                    // yt-dlp waits for the answer before it says anything else.
                    _ = Task.Run(() => SolveAsync(command, line));
                    break;
                case 'S':
                    LogSolved(command, line);
                    break;
                case 'O':
                    command.Said = true;
                    command.OnLine(new ExtractorLine(ExtractorStream.Stdout, line[2..]));
                    break;
                case 'E':
                    command.Said = true;
                    command.OnLine(new ExtractorLine(ExtractorStream.Stderr, line[2..]));
                    break;
                case 'X':
                    command.Done.TrySetResult(int.TryParse(line.AsSpan(2), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var code) ? code : 1);
                    break;
            }
        }
        catch (Exception exception)
        {
            // The listener refused what yt-dlp found: the extraction stops with its process.
            lock (_lock)
            {
                command.Done.TrySetException(exception);
                if (_process == process)
                    Stop();
            }
        }
    }

    private void OnExit(Process process)
    {
        Command? command;
        lock (_lock)
        {
            process.Exited = true;
            if (_process == process)
            {
                _process = null;
                _idle.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }

            command = _busy?.Process == process ? _busy : null;
        }

        if (command is null)
            return;
        Ended(command);
    }

    // The process of the command is gone. Nothing was said yet: the extraction can run in a process of its own without repeating a line.
    private static void Ended(Command command)
    {
        command.Abort.Cancel();
        if (command.Said)
            command.Done.TrySetException(new IOException("The resident extractor ended during an extraction."));
        else
            command.Done.TrySetResult(null);
    }

    // «J<tab>program»: yt-dlp asks the host to run the program of a JavaScript challenge and waits for one line on its standard input,
    // {"output": "…"} with what the program printed, or {"error": "…"} to solve the challenge with QuickJS.
    private async Task SolveAsync(Command command, string line)
    {
        string answer;
        try
        {
            if (_scripts is not { } scripts)
                throw new InvalidOperationException("The host has no script engine.");
            string program;
            using (var json = JsonDocument.Parse(line.AsMemory(2)))
                program = json.RootElement.GetString() ?? throw new JsonException("The program is not a string.");
            answer = Answer("output", await scripts.RunAsync(program, command.Abort.Token, command.Solving?.Patient == true).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (command.Abort.IsCancellationRequested)
        {
            // The command has ended, and its process with it.
            return;
        }
        catch (Exception exception)
        {
            answer = Answer("error", exception.GetType().Name);
        }

        lock (_lock)
        {
            if (_busy != command)
                return;
        }

        try
        {
            command.Process.Handle.Send(answer);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // yt-dlp waits for the answer: a process that does not take it is ended, and the command ends with it at once.
            _logger.LogInformation("The resident extractor did not take the answer of a JS challenge ({ErrorType}).", exception.GetType().Name);
            lock (_lock)
            {
                if (_process == command.Process)
                    Stop();
            }

            Ended(command);
        }
    }

    internal static string Answer(string name, string value)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString(name, value);
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    // «S<tab>engine<tab>milliseconds<tab>ok|partial|rejected|failed»: one batch of challenges, the time its runtime took, and whether yt-dlp
    // took every result, some of them or none. A result of V8 that yt-dlp rejected is a failure of the script engine. One it took is a success
    // once the address that came of it answered, when a resolution waits for the extraction, and at once otherwise.
    private void LogSolved(Command command, string line)
    {
        var parts = line.Split('\t');
        if (parts.Length != 4 || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var ms))
            return;
        var v8 = parts[1] == "V8" ? _scripts : null;
        switch (parts[3])
        {
            case "ok":
                _logger.LogInformation("JS challenges solved by {Engine} in {Ms} ms", parts[1], ms);
                if (v8 is null)
                    break;
                if (command.Solving is { } solving)
                    solving.TookFromV8(v8.Accept, v8.Reject);
                else
                    v8.Accept();
                break;
            case "partial":
                _logger.LogInformation("JS challenges partly solved by {Engine} in {Ms} ms: yt-dlp rejected the rest", parts[1], ms);
                // yt-dlp built the address with the results it took: the resolution still learns that V8 had a part in it.
                if (v8 is not null)
                {
                    v8.Reject();
                    command.Solving?.MissedByV8(took: true);
                }

                break;
            case "rejected":
                _logger.LogInformation("JS challenges failed in {Engine} after {Ms} ms: yt-dlp rejected the result", parts[1], ms);
                if (v8 is not null)
                {
                    v8.Reject();
                    command.Solving?.MissedByV8(took: false);
                }

                break;
            default:
                // The engine has counted its own failure.
                _logger.LogInformation("JS challenges failed in {Engine} after {Ms} ms", parts[1], ms);
                if (v8 is not null)
                    command.Solving?.MissedByV8(took: false);
                break;
        }
    }

    private sealed class Process(string version)
    {
        public string Version { get; } = version;

        public IResidentProcess Handle { get; set; } = null!;

        public bool Exited { get; set; }
    }

    private sealed class Command(Process process, Action<ExtractorLine> onLine)
    {
        public Process Process { get; } = process;

        public Action<ExtractorLine> OnLine { get; } = onLine;

        public TaskCompletionSource<int?> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Ends what the command left running in the script engine.
        public CancellationTokenSource Abort { get; } = new();

        // How the resolution that runs the command wants its challenges solved, and hears that V8 solved them.
        public ChallengeSolving? Solving { get; init; }

        public bool Said { get => Volatile.Read(ref _said); set => Volatile.Write(ref _said, value); }

        public bool Cancelled { get; set; }

        // The system asked for the memory back while the command ran.
        public bool Trimmed { get; set; }

        private bool _said;
    }
}
