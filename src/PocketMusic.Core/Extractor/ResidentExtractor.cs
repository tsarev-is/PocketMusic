using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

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
/// for the next command. The arguments, the output and the checks of the requests are those of a process of its own.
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
    public ResidentExtractor(Func<string, ExtractorCommand> command, ResidentLauncher launch, TimeProvider clock, ILogger logger)
    {
        (_command, _launch, _logger) = (command, launch, logger);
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
            command = _busy = new Command(_process!, onLine);
        }

        try
        {
            checkBeforeStart?.Invoke();
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(stagingDir);
            try
            {
                command.Process.Handle.Send(Request(args, stagingDir));
            }
            catch (IOException exception)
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

    // The JSON of one command, written without reflection.
    internal static string Request(IReadOnlyList<string> args, string stagingDir)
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
    }

    private void OnLine(Process process, string line)
    {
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
        // Nothing was said yet: the extraction can run in a process of its own without repeating a line.
        if (command.Said)
            command.Done.TrySetException(new IOException("The resident extractor ended during an extraction."));
        else
            command.Done.TrySetResult(null);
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

        public bool Said { get => Volatile.Read(ref _said); set => Volatile.Write(ref _said, value); }

        public bool Cancelled { get; set; }

        // The system asked for the memory back while the command ran.
        public bool Trimmed { get; set; }

        private bool _said;
    }
}
