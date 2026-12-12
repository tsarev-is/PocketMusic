using System.Text;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Diagnostics;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Analysis;

/// <summary>
/// The file was being decoded when the previous process died, so background work does not take it again by itself.
/// </summary>
/// <remarks>
/// The guard throws it as the inner exception of an <see cref="InvalidDataException"/>, so callers without their own
/// handling treat the file as undecodable.
/// </remarks>
public sealed class DecodeInterruptedException(string path) : Exception("The previous process ended while it decoded this file.")
{
    /// <summary>
    /// The file that is held back.
    /// </summary>
    public string Path { get; } = path;

    /// <summary>
    /// Whether an exception says that the file is held back.
    /// </summary>
    public static bool Is(Exception exception) => exception is InvalidDataException { InnerException: DecodeInterruptedException };
}

/// <summary>
/// Marks each file on disk before a background decode starts and removes the mark after it ends. A mark that is still
/// there when a new process starts means the process died during the decode: the file is held back until the owner retries
/// it, unless the system says the owner or an app update stopped that process, or the system took its memory.
/// </summary>
/// <remarks>
/// A decode can itself eat the memory the system then takes back. So a file goes back to the queue after such an end only where the queue
/// counts the attempts and gives up after three (<c>analysis</c>, <c>sound</c>); the mark of any other work still holds it back.
/// The first instance in a process reads the marks left by the previous process; the host registers it as a singleton.
/// A mark is written and flushed to disk before the decoder opens the file; without a durable mark the decode does not run.
/// Marks of the previous process are deleted only after the list of held files that includes them is saved. A held file
/// leaves the list only when the owner retries it or when the file is gone.
/// </remarks>
public sealed class DecodeGuard
{
    private const string HeldFile = "held.txt";
    private readonly string _directory;
    private readonly Func<int, ProcessExit?> _exit;
    private readonly ILogger<DecodeGuard> _logger;
    private readonly Lock _lock = new();
    private readonly List<string> _held = [];
    private readonly List<string> _recovered = [];

    /// <summary>
    /// Opens the guard and holds back the files whose decode the previous process did not finish.
    /// </summary>
    /// <param name="directory">
    /// Where the marks and the list of held files live.
    /// </param>
    /// <param name="logger">
    /// The diagnostic log.
    /// </param>
    /// <param name="exists">
    /// Whether a held file still exists: <see langword="false"/> forgets it, <see langword="null"/> (unknown, for example
    /// while the collection is not mounted) keeps it.
    /// </param>
    /// <param name="exit">
    /// How the system says the process with this ID ended, or <see langword="null"/> when it has no record. Without an answer
    /// a leftover mark holds its file back.
    /// </param>
    public DecodeGuard(string directory, ILogger<DecodeGuard> logger, Func<string, bool?>? exists = null, Func<int, ProcessExit?>? exit = null)
    {
        _directory = directory;
        _logger = logger;
        _exit = exit ?? (_ => null);
        Recover(exists ?? (_ => null));
    }

    /// <summary>
    /// The files that are held back, oldest first.
    /// </summary>
    public IReadOnlyList<string> Held
    {
        get { lock (_lock) return _held.ToArray(); }
    }

    /// <summary>
    /// The files this start found marks for: the previous process died while it decoded them.
    /// </summary>
    public IReadOnlyList<string> Recovered
    {
        get { lock (_lock) return _recovered.ToArray(); }
    }

    /// <summary>
    /// Whether a file is held back.
    /// </summary>
    public bool IsHeld(string path)
    {
        lock (_lock) return _held.Contains(path, StringComparer.Ordinal);
    }

    /// <summary>
    /// Refuses work on a set of files before any of them is opened, for example both copies of a comparison.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// One of the files is held back; the inner exception is a <see cref="DecodeInterruptedException"/>.
    /// </exception>
    public void ThrowIfHeld(params string[] paths)
    {
        lock (_lock)
        {
            if (paths.FirstOrDefault(path => _held.Contains(path, StringComparer.Ordinal)) is { } held)
                throw new InvalidDataException("The file is held back after a crash.", new DecodeInterruptedException(held));
        }
    }

    /// <summary>
    /// Marks one file before its decode. Dispose the result when the decode ends, with or without an error.
    /// </summary>
    /// <param name="kind">
    /// The kind of work, for the log: <c>analysis</c>, <c>sound</c>, <c>copy</c> or <c>probe</c>.
    /// </param>
    /// <param name="path">
    /// The file the decode opens.
    /// </param>
    /// <exception cref="InvalidDataException">
    /// The file is held back; the inner exception is a <see cref="DecodeInterruptedException"/>.
    /// </exception>
    /// <exception cref="AnalysisEnvironmentException">
    /// The mark could not be made durable. The decode must not run; the caller retries later.
    /// </exception>
    public IDisposable Enter(string kind, string path)
    {
        ThrowIfHeld(path);
        // The ID of the process is in the name, so the next start can ask the system how this process ended.
        var mark = System.IO.Path.Combine(_directory, $"active-{Environment.ProcessId}-{Guid.NewGuid():N}.txt");
        try
        {
            Directory.CreateDirectory(_directory);
            using var stream = new FileStream(mark, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(Encoding.UTF8.GetBytes(kind + "\n" + path + "\n"));
            stream.Flush(flushToDisk: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(mark); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            _logger.LogWarning("The decode mark could not be written ({ErrorType}); the decode waits.", exception.GetType().Name);
            throw new AnalysisEnvironmentException("The decode mark could not be written.", exception);
        }
        return new Mark(mark);
    }

    /// <summary>
    /// Lets automatic work take a held-back file again, after the owner asked to retry it.
    /// </summary>
    public void Release(string path)
    {
        lock (_lock)
        {
            if (_held.RemoveAll(held => held == path) > 0) SaveHeld();
        }
    }

    private void Recover(Func<string, bool?> exists)
    {
        lock (_lock)
        {
            string[] marks = [];
            try
            {
                var heldPath = System.IO.Path.Combine(_directory, HeldFile);
                if (File.Exists(heldPath))
                    _held.AddRange(File.ReadAllLines(heldPath).Where(line => line.Length > 0).Distinct(StringComparer.Ordinal));
                if (Directory.Exists(_directory)) marks = Directory.GetFiles(_directory, "active-*.txt");
                foreach (var mark in marks.OrderBy(File.GetLastWriteTimeUtc))
                {
                    var lines = File.ReadAllLines(mark);
                    var kind = lines.FirstOrDefault() ?? "?";
                    if (ProcessOf(mark) is { } pid && ExitOf(pid) is { } exit &&
                        (exit.IsStoppedFromOutside || exit.IsReclaimedBySystem && kind is ("analysis" or "sound")))
                    {
                        _logger.LogInformation("The previous process was stopped from outside (reason {Reason}) while it decoded a file ({Kind}); the file stays in the queue.",
                            exit.Reason, kind);
                        continue;
                    }

                    foreach (var path in lines.Skip(1).Where(line => line.Length > 0))
                    {
                        _logger.LogWarning("The previous process ended while it decoded a file ({Kind}). The file {Path} is held back until the owner retries it.",
                            kind, path);
                        _recovered.Add(path);
                        if (!_held.Contains(path, StringComparer.Ordinal)) _held.Add(path);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Whatever was read stays held in this process; the marks stay on disk for the next start.
                _logger.LogWarning("Decode marks could not be read ({ErrorType}).", exception.GetType().Name);
                return;
            }

            var gone = _held.Where(path => !_recovered.Contains(path, StringComparer.Ordinal) && exists(path) == false).ToArray();
            foreach (var path in gone) _held.Remove(path);
            if (marks.Length == 0 && gone.Length == 0) return;
            // The marks are the only record of the crash until the list that includes them is on disk.
            if (!SaveHeld()) return;
            foreach (var mark in marks)
            {
                try { File.Delete(mark); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning("A decode mark could not be removed ({ErrorType}).", exception.GetType().Name);
                }
            }
        }
    }

    private static int? ProcessOf(string mark)
    {
        // active-<pid>-<guid>.txt; marks written before the process ID was recorded have none.
        var parts = System.IO.Path.GetFileNameWithoutExtension(mark).Split('-');
        return parts.Length == 3 && int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var pid)
            ? pid
            : null;
    }

    private ProcessExit? ExitOf(int pid)
    {
        try
        {
            return _exit(pid);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Without the system's answer the mark counts as a death on the file.
            _logger.LogWarning("How the previous process ended could not be read ({ErrorType}).", exception.GetType().Name);
            return null;
        }
    }

    private bool SaveHeld()
    {
        try
        {
            Directory.CreateDirectory(_directory);
            var path = System.IO.Path.Combine(_directory, HeldFile);
            var temporary = path + ".tmp";
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(Encoding.UTF8.GetBytes(string.Concat(_held.Select(line => line + "\n"))));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Held-back files could not be saved ({ErrorType}).", exception.GetType().Name);
            return false;
        }
    }

    private sealed class Mark(string? path) : IDisposable
    {
        private string? _path = path;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _path, null) is not { } path) return;
            try { File.Delete(path); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A stale mark holds back one file at the next start; the owner can retry it.
            }
        }
    }
}

/// <summary>
/// Wraps the download check so that a file that killed the process is not probed again after a restart.
/// </summary>
public sealed class GuardedMediaVerifier(DecodeGuard guard, IMediaVerifier verifier) : IMediaVerifier
{
    /// <summary>
    /// The probe code of a file held back after the process died on it.
    /// </summary>
    public const string InterruptedCode = "app_exited";

    /// <inheritdoc />
    public async Task<MediaProbe> ProbeAsync(string path, CancellationToken cancellationToken)
    {
        IDisposable mark;
        try { mark = guard.Enter("probe", path); }
        catch (InvalidDataException exception) when (DecodeInterruptedException.Is(exception))
        {
            return new MediaProbe(false, null, InterruptedCode);
        }
        using (mark) return await verifier.ProbeAsync(path, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Applies the held files to the library once per start, before any analysis runs: a pending file shows «Анализ прервался:
/// приложение закрылось» at once, also while analysis waits for the charger. A held collection file the library no longer
/// has is released.
/// </summary>
/// <remarks>
/// A file whose analysis is already done keeps its measurements: the crash happened in another check of it (a copy
/// comparison), whose own row says so, and only a pending analysis would decode it again.
/// </remarks>
public sealed class DecodeRecovery(DecodeGuard guard, AnalysisStore store, Func<string, bool> isPrivate, ILogger<DecodeRecovery> logger)
{
    private readonly Lazy<Task> _completion = new(() => Task.Run(() => RunAsync(guard, store, isPrivate, logger)));

    /// <summary>
    /// Starts the recovery once and returns its completion. It never faults.
    /// </summary>
    public Task EnsureAsync() => _completion.Value;

    private static async Task RunAsync(DecodeGuard guard, AnalysisStore store, Func<string, bool> isPrivate, ILogger logger)
    {
        try
        {
            var unknown = await store.ApplyHeldAsync(guard.Held).ConfigureAwait(false);
            foreach (var path in unknown.Where(path => !isPrivate(path)))
                guard.Release(path);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning("Held files could not be applied to the library ({ErrorType}).", exception.GetType().Name);
        }
    }
}
