using Android.Content;
using Android.Content.PM;
using Android.Net;
using Android.OS;
using Android.Systems;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Extractor;

namespace PocketMusic.Android.Extractor;

internal sealed class AndroidExtractorHost : IExtractorHost, IDisposable
{
    // Use Python's zipfile reader for the zipapp's leading shebang. Keep sources alongside the bytecode so
    // that a new APK can self-test a downloaded version even if Python's bytecode format changes.
    private const string Compile = """
        import compileall, os, sys, zipfile
        if os.getpgrp() != os.getpid():
            os.setsid()
        with zipfile.ZipFile(sys.argv[1]) as archive:
            archive.extractall(sys.argv[2])
        if not compileall.compile_dir(sys.argv[2], quiet=2, stripdir=sys.argv[2]):
            sys.exit(1)
        """;

    private readonly Context _context;
    private readonly ILogger<AndroidExtractorHost> _logger;
    private readonly string _native;
    private readonly string _prefix;
    private readonly string _home;
    private readonly PythonPrefixInstaller _installer;
    private readonly ResidentExtractor _resident;
    private readonly SandboxScriptEngine _scripts;
    private readonly string _residentStaging;
    private readonly SemaphoreSlim _prefixGate = new(1, 1);
    private TaskCompletionSource? _prefixIdle;
    private int _prefixUsers;
    private bool _prefixReady;

    public AndroidExtractorHost(Context context, ILogger<AndroidExtractorHost> logger)
    {
        _context = context;
        _logger = logger;
        _native = context.ApplicationInfo!.NativeLibraryDir!;
        var package = context.PackageManager!.GetPackageInfo(context.PackageName!, PackageManager.PackageInfoFlags.Of(0L))!;
        ApkKey = FormattableString.Invariant($"{package.LongVersionCode}-{package.LastUpdateTime}");
        var root = Path.Combine(context.NoBackupFilesDir!.AbsolutePath, "extractor");
        var python = Path.Combine(root, "python");
        _prefix = Path.Combine(python, ApkKey, "usr");
        _home = Path.Combine(root, "home");
        Versions = Path.Combine(root, "ytdlp");
        Staging = Path.Combine(context.CacheDir!.AbsolutePath, "extractor-self-test");
        _installer = new PythonPrefixInstaller(new PrefixFiles(python), python, ApkKey,
            () => File.OpenRead(Path.Combine(_native, "libpython.zip.so")));
        _residentStaging = Path.Combine(context.CacheDir!.AbsolutePath, "extractor-resident");
        // The JavaScript challenges of YouTube go to V8 in the sandbox of the WebView; QuickJS stays for a device without it.
        _scripts = new SandboxScriptEngine((timeout, token) => WebViewScriptSandbox.ConnectAsync(context, timeout, token), TimeProvider.System,
            logger, () => WebViewScriptSandbox.IsClosing);
        _resident = new ResidentExtractor(version => ExtractorCommand.Server(_native, _prefix, _home, _residentStaging, version), Launch,
            TimeProvider.System, logger, _scripts);
    }

    public string ApkKey { get; }
    public string Versions { get; }
    public string Staging { get; }

    public bool HasNetwork()
    {
        var manager = (ConnectivityManager?)_context.GetSystemService(Context.ConnectivityService);
        using var network = manager?.ActiveNetwork;
        using var capabilities = manager?.GetNetworkCapabilities(network);
        return capabilities?.HasCapability(NetCapability.Internet) == true;
    }

    public Task PreparePythonAsync(CancellationToken cancellationToken) =>
        Task.Run(() => PreparePrefixAsync(forProcess: false, cancellationToken), cancellationToken);

    public async Task CompileAsync(string versionDirectory, CancellationToken cancellationToken)
    {
        var modules = Path.Combine(versionDirectory, "modules");
        ExtractorVersionStore.Delete(modules);
        var command = new ExtractorCommand(
            ["-P", "-s", "-c", Compile, Path.Combine(versionDirectory, ExtractorVersionStore.Zipapp), modules],
            ExtractorCommand.BuildEnvironment(_native, _prefix, _home, Staging));
        var exit = await RunProcessAsync(command, Staging, _ => { }, cancellationToken).ConfigureAwait(false);
        if (exit != 0 || !File.Exists(Path.Combine(modules, "yt_dlp", "__init__.py"))
            || !Directory.EnumerateFiles(Path.Combine(modules, "yt_dlp"), "__init__.*.pyc", SearchOption.AllDirectories).Any())
        {
            throw new IOException("Could not compile the extractor version.");
        }
    }

    public async Task<int> RunAsync(string versionDirectory, bool compiled, IReadOnlyList<string> args, string stagingDir,
        Action<ExtractorLine> onLine, CancellationToken cancellationToken,
        Action? checkBeforeStart = null, ExtractorStopMode stopMode = ExtractorStopMode.Graceful, bool resident = false, Action? started = null,
        bool quiet = false)
    {
        if (resident && compiled && await RunResidentAsync(versionDirectory, args, stagingDir, onLine, cancellationToken, checkBeforeStart, started)
                .ConfigureAwait(false) is { } exit)
        {
            return exit;
        }

        var command = ExtractorCommand.Create(_native, _prefix, _home, stagingDir, versionDirectory, compiled, args);
        return await RunProcessAsync(command, stagingDir, onLine, cancellationToken, checkBeforeStart, stopMode, started, quiet).ConfigureAwait(false);
    }

    public async Task WarmAsync(string versionDirectory, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(Path.Combine(versionDirectory, "modules")))
            return;
        await Task.Run(() => PreparePrefixAsync(forProcess: false, cancellationToken), cancellationToken).ConfigureAwait(false);
        await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            _resident.Warm(versionDirectory);
        }, cancellationToken).ConfigureAwait(false);
    }

    public void Unload()
    {
        _resident.Unload();
        _scripts.Unload();
    }

    public void Dispose()
    {
        _resident.Dispose();
        _scripts.Dispose();
        _prefixGate.Dispose();
    }

    // The resident process uses the prefix like a process of its own while it runs a command; null leaves the command to one.
    private async Task<int?> RunResidentAsync(string versionDirectory, IReadOnlyList<string> args, string stagingDir,
        Action<ExtractorLine> onLine, CancellationToken cancellationToken, Action? checkBeforeStart, Action? started)
    {
        await PreparePrefixAsync(forProcess: true, cancellationToken).ConfigureAwait(false);
        var failed = false;
        try
        {
            var exit = await Task.Run(() => _resident.TryRunAsync(versionDirectory, args, stagingDir, onLine, cancellationToken, checkBeforeStart, started),
                cancellationToken).ConfigureAwait(false);
            failed = exit is not (null or 0);
            return exit;
        }
        catch (IOException)
        {
            failed = true;
            throw;
        }
        finally
        {
            await ReleasePrefixAsync(failed && !cancellationToken.IsCancellationRequested).ConfigureAwait(false);
        }
    }

    // Starts the resident Python with its standard input open; its standard output is read line by line until it ends.
    private IResidentProcess Launch(ExtractorCommand command, Action<string> onLine, Action onExit)
    {
        Directory.CreateDirectory(_residentStaging);
        Directory.CreateDirectory(_home);
        using var builder = new Java.Lang.ProcessBuilder([Path.Combine(_native, "libpython.so"), .. command.Arguments]);
        var environment = builder.Environment()!;
        environment.Clear();
        foreach (var (name, value) in command.Environment)
            environment[name] = value;

        using var workingDirectory = new Java.IO.File(_residentStaging);
        builder.Directory(workingDirectory);
        Java.Lang.Process process;
        try
        {
            process = builder.Start() ?? throw new IOException("Could not start Python.");
        }
        catch (Java.IO.IOException exception)
        {
            throw new IOException("The resident extractor could not start.", exception);
        }

        var resident = ResidentProcess(process, ReadPid(process));
        _ = Task.Run(async () =>
        {
            try
            {
                using var reader = new StreamReader(process.InputStream!);
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                    onLine(line);
            }
            catch (Exception exception) when (exception is IOException or Java.IO.IOException or ObjectDisposedException)
            {
                // Ending the process can interrupt the read of its pipe.
            }
            finally
            {
                resident.Kill();
                await Task.Run(() => process.WaitFor()).ConfigureAwait(false);
                // A write that is under way still uses the handle: it is let go after that write.
                resident.Release(process.Dispose);
                onExit();
            }
        });
        _ = Task.Run(async () =>
        {
            try
            {
                // Python's own errors outside a command: a broken prefix or a version that does not import.
                using var reader = new StreamReader(process.ErrorStream!);
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                    _logger.LogDebug("Resident extractor: {ExtractorMessage}", line);
            }
            catch (Exception exception) when (exception is IOException or Java.IO.IOException or ObjectDisposedException)
            {
            }
        });
        return resident;
    }

    private async Task<int> RunProcessAsync(ExtractorCommand command, string staging, Action<ExtractorLine> onLine,
        CancellationToken cancellationToken, Action? checkBeforeStart = null, ExtractorStopMode stopMode = ExtractorStopMode.Graceful, Action? started = null,
        bool quiet = false)
    {
        await PreparePrefixAsync(forProcess: true, cancellationToken).ConfigureAwait(false);
        var failed = false;
        try
        {
            var exitCode = await RunChildAsync(command, staging, onLine, cancellationToken, checkBeforeStart, stopMode, started, quiet).ConfigureAwait(false);
            failed = exitCode != 0;
            return exitCode;
        }
        catch (Java.IO.IOException exception)
        {
            failed = true;
            throw new IOException("The Android extractor process could not run.", exception);
        }
        catch (IOException)
        {
            failed = true;
            throw;
        }
        finally
        {
            await ReleasePrefixAsync(failed && !cancellationToken.IsCancellationRequested).ConfigureAwait(false);
        }
    }

    private async Task PreparePrefixAsync(bool forProcess, CancellationToken cancellationToken)
    {
        while (true)
        {
            await _prefixGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            Task idle;
            try
            {
                if (_prefixReady || _prefixUsers == 0)
                {
                    if (!_prefixReady)
                    {
                        _installer.EnsureReady(cancellationToken);
                        _prefixReady = true;
                    }

                    if (forProcess && _prefixUsers++ == 0)
                        _prefixIdle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                    return;
                }

                // Replacing an invalid prefix must wait until all processes using it have exited.
                idle = _prefixIdle!.Task;
            }
            finally
            {
                _prefixGate.Release();
            }

            await idle.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ReleasePrefixAsync(bool failed)
    {
        await _prefixGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (failed && _prefixReady && !_installer.IsIntact(CancellationToken.None))
            {
                // The resident Python of the broken prefix ends too; the replacement waits for the commands that still run.
                _resident.Unload();
                _installer.Invalidate();
                _prefixReady = false;
                _logger.LogWarning("The Python prefix will be reinstalled after an integrity check failed.");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Could not check the Python prefix ({ErrorType}).", exception.GetType().Name);
        }
        finally
        {
            if (--_prefixUsers == 0)
                _prefixIdle!.SetResult();

            _prefixGate.Release();
        }
    }

    private async Task<int> RunChildAsync(ExtractorCommand command, string staging, Action<ExtractorLine> onLine,
        CancellationToken cancellationToken, Action? checkBeforeStart, ExtractorStopMode stopMode, Action? started, bool quiet)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(_home);

        using var builder = new Java.Lang.ProcessBuilder([Path.Combine(_native, "libpython.so"), .. command.Arguments]);
        var environment = builder.Environment()!;
        environment.Clear();
        foreach (var (name, value) in command.Environment)
            environment[name] = value;

        using var workingDirectory = new Java.IO.File(staging);
        builder.Directory(workingDirectory);
        checkBeforeStart?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
        using var process = builder.Start() ?? throw new IOException("Could not start Python.");
        started?.Invoke();
        var pid = ReadPid(process);
        if (quiet)
            Quieten(pid);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = stop.Token;
        using (var input = process.OutputStream!)
            input.Close();

        var exit = Task.Run(() => process.WaitFor());
        var stdout = Task.Run(() => PumpAsync(process.InputStream!, ExtractorStream.Stdout));
        var stderr = Task.Run(() => PumpAsync(process.ErrorStream!, ExtractorStream.Stderr));
        var completion = Task.WhenAll(exit, stdout, stderr);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => cancelled.TrySetResult());
        await Task.WhenAny(completion, cancelled.Task).ConfigureAwait(false);
        if (token.IsCancellationRequested)
        {
            await TerminateAsync(process, pid, completion, stopMode).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
                _logger.LogInformation("Extractor process cancelled.");
        }

        await completion.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return await exit.ConfigureAwait(false);

        async Task PumpAsync(Stream stream, ExtractorStream kind)
        {
            using var reader = new StreamReader(stream);
            try
            {
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    if (line.StartsWith("ERROR:", StringComparison.Ordinal) || line.StartsWith("WARNING:", StringComparison.Ordinal))
                        _logger.LogDebug("yt-dlp {Stream}: {ExtractorMessage}", kind, line);

                    onLine(new ExtractorLine(kind, line));
                }
            }
            catch (Exception exception) when (token.IsCancellationRequested && exception is IOException or Java.IO.IOException
                or System.OperationCanceledException)
            {
                // Destroying a process can interrupt a pipe read on Android.
            }
            catch
            {
                await stop.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    private static async Task TerminateAsync(Java.Lang.Process process, int pid, Task completion, ExtractorStopMode stopMode)
    {
        if (stopMode == ExtractorStopMode.Graceful)
        {
            if (!SignalGroup(pid, 15) && process.IsAlive)
                process.Destroy();

            await Task.WhenAny(completion, Task.Delay(TimeSpan.FromMilliseconds(500))).ConfigureAwait(false);
        }
        // The group includes QuickJS, even if Python has already exited.
        if (!SignalGroup(pid, 9) && process.IsAlive)
            process.DestroyForcibly();
    }

    private static bool SignalGroup(int pid, int signal)
    {
        if (pid <= 0)
            return false;

        try
        {
            Os.Kill(-pid, signal);
            return true;
        }
        catch (ErrnoException)
        {
            return false;
        }
    }

    // Right after the start Python has one thread: what it starts later, QuickJS included, inherits the priority.
    private void Quieten(int pid)
    {
        if (pid <= 0)
            return;

        try
        {
            global::Android.OS.Process.SetThreadPriority(pid, global::Android.OS.ThreadPriority.Background);
        }
        catch (Java.Lang.RuntimeException exception)
        {
            // It has ended already, or the system does not allow it: the run goes on as it is.
            _logger.LogDebug("The extractor keeps the ordinary priority ({ErrorType}).", exception.GetType().Name);
        }
    }

    private static int ReadPid(Java.Lang.Process process)
    {
        // Android's ProcessImpl exposes the PID in its string representation.
        var text = process.ToString() ?? string.Empty;
        var marker = text.IndexOf("pid=", StringComparison.Ordinal);
        if (marker < 0)
            return -1;

        var value = text.AsSpan(marker + 4);
        return int.TryParse(value[..PidLength(value)], out var pid) ? pid : -1;
    }

    private static int PidLength(ReadOnlySpan<char> text)
    {
        var length = 0;
        while (length < text.Length && char.IsAsciiDigit(text[length]))
            length++;

        return length;
    }

    // The standard input of the resident Python and the end of its process group, which includes QuickJS. Ending it does not wait for a
    // write that blocks on a full pipe.
    private static ResidentInput ResidentProcess(Java.Lang.Process process, int pid) => new(bytes =>
    {
        try
        {
            var input = process.OutputStream!;
            input.Write(bytes, 0, bytes.Length);
            input.Flush();
        }
        catch (Java.IO.IOException exception)
        {
            throw new IOException("The resident extractor did not take a line.", exception);
        }
    }, () =>
    {
        if (!SignalGroup(pid, 9) && process.IsAlive)
            process.DestroyForcibly();
    });

    private sealed class PrefixFiles(string root) : IPythonPrefixFiles
    {
        public IEnumerable<string> Directories(string path) => Directory.GetDirectories(path);
        public void CreateDirectory(string path) => Directory.CreateDirectory(path);
        public void DeleteDirectory(string path) => Directory.Delete(path, recursive: true);
        public void MoveDirectory(string source, string destination) => Directory.Move(source, destination);
        public void DeleteFile(string path) => File.Delete(path);
        public long FileLength(string path) => new FileInfo(path).Length;
        public Stream Read(string path) => File.OpenRead(path);
        public Stream Create(string path) => File.Create(path);
        public string? ReadLink(string path) => new FileInfo(path).LinkTarget;
        public void CreateLink(string path, string target) => Os.Symlink(target, path);
        public long AvailableBytes()
        {
            using var storage = new StatFs(root);
            return storage.AvailableBytes;
        }
    }
}
