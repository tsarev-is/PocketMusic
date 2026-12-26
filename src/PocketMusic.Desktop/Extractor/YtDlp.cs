using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Extractor;

namespace PocketMusic.Desktop.Extractor;

/// <summary>
/// The yt-dlp installed on this computer.
/// </summary>
/// <param name="Path">
/// The program.
/// </param>
/// <param name="Version">
/// Its version.
/// </param>
/// <param name="Runtime">
/// The JavaScript runtime it is told to use besides its own choice, or <c>null</c>.
/// </param>
internal sealed record YtDlpProgram(string Path, string Version, string? Runtime)
{
    // The first version with a choice of the JavaScript runtime.
    private static readonly Version Runtimes = new(2025, 11, 12);

    /// <summary>
    /// Looks for the program beside the app and in the search path, and asks it for its version. Nothing is sent.
    /// </summary>
    /// <returns>
    /// The program, or <c>null</c> when there is none or it is not usable.
    /// </returns>
    public static YtDlpProgram? Find()
    {
        if (Locate("yt-dlp") is not { } path)
            return null;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(path, ["--ignore-config", "--version"])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (process is null)
                return null;
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(20)))
            {
                process.Kill(entireProcessTree: true);
                return null;
            }

            return From(path, output.GetAwaiter().GetResult(), Locate("deno") is not null, Locate("node"));
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads the answer of the program.
    /// </summary>
    /// <param name="path">
    /// The program.
    /// </param>
    /// <param name="output">
    /// What it printed for its version.
    /// </param>
    /// <param name="hasDeno">
    /// Whether the runtime it takes by itself is installed.
    /// </param>
    /// <param name="node">
    /// The program of Node, or <c>null</c>.
    /// </param>
    /// <returns>
    /// The program, or <c>null</c> when the version is not one of yt-dlp.
    /// </returns>
    public static YtDlpProgram? From(string path, string output, bool hasDeno, string? node)
    {
        var version = output.Trim();
        // Builds of other channels add a word after the date: only the numbers name a version here.
        var end = version.IndexOfAny([' ', '-', '+', '@']);
        if (end > 0)
            version = version[..end];
        if (!ExtractorVersionStore.IsTag(version))
            return null;
        return new(path, version, !hasDeno && node is not null && System.Version.Parse(version) >= Runtimes ? "node:" + node : null);
    }

    /// <summary>
    /// The whole command line of a run.
    /// </summary>
    /// <param name="cache">
    /// Where the program keeps its cache.
    /// </param>
    /// <param name="args">
    /// The arguments of the run.
    /// </param>
    /// <returns>
    /// The arguments with the ones every run has.
    /// </returns>
    public IReadOnlyList<string> Arguments(string cache, IReadOnlyList<string> args) =>
    [
        // The settings of the owner for their own yt-dlp are not the settings of the app.
        "--ignore-config", "--cache-dir", cache, .. Runtime is null ? Array.Empty<string>() : ["--js-runtimes", Runtime], .. args,
    ];

    private static string? Locate(string name)
    {
        var file = OperatingSystem.IsWindows() ? name + ".exe" : name;
        return new[] { AppContext.BaseDirectory }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            // A relative entry would depend on the working directory.
            .Where(System.IO.Path.IsPathFullyQualified)
            .Select(folder => System.IO.Path.Combine(folder, file)).FirstOrDefault(File.Exists);
    }
}

/// <summary>
/// Runs the yt-dlp of this computer for the shared extractor. Its versions are the matter of the owner: the app neither downloads nor
/// changes the program.
/// </summary>
internal sealed class YtDlpHost(YtDlpProgram program, string folder, Func<bool> hasNetwork, ILogger<YtDlpHost> logger) : IExtractorHost, IDisposable
{
    private const int GraceMs = 3000;

    private readonly ConcurrentDictionary<Process, bool> _running = new();
    private volatile bool _closed;

    /// <summary>
    /// Where the shared code keeps what it knows about the versions.
    /// </summary>
    public string Versions { get; } = Path.Combine(folder, "versions");

    /// <summary>
    /// The folder of the self-test.
    /// </summary>
    public string Staging { get; } = Path.Combine(folder, "self-test");

    /// <summary>
    /// Changes with the program, so that another version of it is looked at anew.
    /// </summary>
    public string Key { get; } = program.Version;

    /// <summary>
    /// The version of the program.
    /// </summary>
    public string Version => program.Version;

    /// <summary>
    /// Whether there is a network.
    /// </summary>
    /// <returns>
    /// <c>true</c> when there is one.
    /// </returns>
    public bool HasNetwork() => hasNetwork();

    /// <summary>
    /// Ends the runs with everything they have started; the app is being closed.
    /// </summary>
    public void Dispose()
    {
        _closed = true;
        foreach (var process in _running.Keys)
            End(process);
    }

    /// <inheritdoc />
    public Task PreparePythonAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task CompileAsync(string versionDirectory, CancellationToken cancellationToken)
    {
        // The store looks for the modules of the phone to tell a whole version: here the program is outside, a mark is enough.
        var modules = Path.Combine(versionDirectory, "modules", "yt_dlp");
        Directory.CreateDirectory(modules);
        File.WriteAllText(Path.Combine(modules, "__init__.py"), "");
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task<int> RunAsync(string versionDirectory, bool compiled, IReadOnlyList<string> args, string stagingDir, Action<ExtractorLine> onLine,
        CancellationToken cancellationToken, Action? checkBeforeStart = null, ExtractorStopMode stopMode = ExtractorStopMode.Graceful, bool resident = false,
        Action? started = null, bool quiet = false)
    {
        Directory.CreateDirectory(stagingDir);
        if (!File.Exists(program.Path))
            throw new IOException("yt-dlp is not there any more.");
        var (file, arguments) = ChildGuard.Command(program.Path, program.Arguments(Path.Combine(folder, "cache"), args));
        var start = new ProcessStartInfo(file, arguments)
        {
            WorkingDirectory = stagingDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        start.Environment["PYTHONUTF8"] = "1";
        cancellationToken.ThrowIfCancellationRequested();
        checkBeforeStart?.Invoke();
        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new IOException("yt-dlp could not start.", exception);
        }

        ChildGuard.Watch(process);
        _running[process] = true;
        // The app was closed while the program started.
        if (_closed)
            End(process);
        started?.Invoke();
        // A line that is refused ends the run like a cancellation.
        using var refused = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var output = ReadAsync(process.StandardOutput, ExtractorStream.Stdout);
        var errors = ReadAsync(process.StandardError, ExtractorStream.Stderr);
        try
        {
            await process.WaitForExitAsync(refused.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await StopAsync(process, stopMode).ConfigureAwait(false);
        }
        finally
        {
            _running.TryRemove(process, out _);
            // What the program left behind goes too, and with it the last writers of the output.
            ChildGuard.Release(process);
        }

        await Task.WhenAll(output, errors).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return process.ExitCode;

        async Task ReadAsync(StreamReader reader, ExtractorStream stream)
        {
            try
            {
                while (await reader.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
                    onLine(new(stream, line));
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                logger.LogDebug($"The output of yt-dlp ended early ({exception.GetType().Name}).");
            }
            catch
            {
                await refused.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    private static void End(Process process)
    {
        try
        {
            // The guard lets yt-dlp close its files and works on when the app is gone.
            if (!ChildGuard.Release(process))
                process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // It ended by itself.
        }
    }

    private static async Task StopAsync(Process process, ExtractorStopMode mode)
    {
        if (mode == ExtractorStopMode.Graceful && !OperatingSystem.IsWindows() && Interrupt(process.Id))
        {
            // yt-dlp closes its files on an interrupt: a partial download can go on later.
            using var limit = new CancellationTokenSource(GraceMs);
            try
            {
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException)
            {
                // It did not listen.
            }
        }

        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // It ended by itself.
        }

        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static bool Interrupt(int id)
    {
        const int Interruption = 2;
        return Kill(id, Interruption) == 0;
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "kill")]
    private static extern int Kill(int id, int signal);
}
