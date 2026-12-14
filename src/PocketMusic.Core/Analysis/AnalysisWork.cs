using Microsoft.Extensions.Logging;
using PocketMusic.Core.Background;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Analysis;

/// <summary>
/// Device conditions checked between files in a background portion.
/// </summary>
public interface IAnalysisConditions
{
    /// <summary>
    /// Whether the collection is mounted and readable.
    /// </summary>
    bool CanRead { get; }
    /// <summary>
    /// Whether the phone is currently charging.
    /// </summary>
    bool Charging { get; }
    /// <summary>
    /// Whether the thermal status or headroom requires analysis to pause.
    /// </summary>
    bool Hot { get; }
    /// <summary>
    /// Whether audio playback is active.
    /// </summary>
    bool Playing { get; }
}

/// <summary>
/// Persists the collection analysis charging policy.
/// </summary>
public sealed class AnalysisPreferences(IAppSettings settings)
{
    /// <summary>
    /// Raised when the charging policy changes.
    /// </summary>
    public event Action? Changed;
    /// <summary>
    /// Whether collection jobs must run on external power.
    /// </summary>
    public bool OnlyCharging
    {
        get => settings.Get("analysis.charging") != "off";
        set
        {
            settings.Set("analysis.charging", value ? "on" : "off");
            Changed?.Invoke();
        }
    }
}

/// <summary>
/// Signals a device-wide decoder resource failure that a different file cannot resolve.
/// </summary>
internal sealed class AnalysisEnvironmentException(string message, Exception cause) : Exception(message, cause);

/// <summary>
/// Serializes decodes and persists each file outcome before advancing the portion.
/// </summary>
public sealed class AnalysisWork(AnalysisStore store, IAudioAnalyzer analyzer, IAnalysisConditions device,
    AnalysisPreferences preferences, TimeProvider time, ILogger<AnalysisWork> logger, Sound.SoundAnalysis? sound = null)
{
    private readonly SemaphoreSlim _decoder = new(1, 1);
    private readonly Queue<double> _durations = new();

    internal static readonly TimeSpan ThermalRetry = TimeSpan.FromMinutes(5);
    private volatile bool _slow;
    /// <summary>
    /// Whether representative decode times exceed the playback budget while music is playing.
    /// </summary>
    public bool WaitingForPause => _slow && device.Playing;

    /// <summary>
    /// Processes a bounded portion and returns the minimum delay before another portion.
    /// </summary>
    public async Task<TimeSpan> RunAsync(bool priority, CancellationToken token, CancellationToken? activeFileToken = null)
    {
        var decodeToken = activeFileToken ?? token;
        await _decoder.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var start = time.GetTimestamp();
            // With a sound model on the phone the same decode also feeds the models: a new track is heard once.
            using var portion = sound?.Begin();
            foreach (var (id, path, generation, transitionsOnly) in await store.PendingAsync(priority, 25).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (device.Hot) return ThermalRetry;
                if (!device.CanRead || (!priority && preferences.OnlyCharging && !device.Charging && !OwnerRun.IsAsked)) return TimeSpan.FromMinutes(1);
                if (WaitingForPause) break;
                if (time.GetElapsedTime(start) >= TimeSpan.FromMinutes(4)) break;

                var recordings = portion is null ? [] : await portion.ForFileAsync(id, token).ConfigureAwait(false);
                var attempt = await store.BeginAsync(id, generation).ConfigureAwait(false);
                if (attempt == 0) continue;
                if (attempt > 3)
                {
                    await store.CompleteAsync(id, generation, null, AnalysisState.Failed, token, "interrupted_repeatedly").ConfigureAwait(false);
                    continue;
                }
                var fileStart = time.GetTimestamp();
                Sound.SoundPass? pass = null;
                AudioMeasurements? result = null;
                string state = AnalysisState.Done;
                string? error = null;
                try
                {
                    if (recordings.Count > 0)
                    {
                        var measure = transitionsOnly ? Sound.SoundMeasurements.Transitions : Sound.SoundMeasurements.Full;
                        pass = await Task.Run(() => portion!.Decode(path, measure, decodeToken), decodeToken).ConfigureAwait(false);
                        result = pass.Measurements;
                    }
                    else result = await Task.Run(() => transitionsOnly
                        ? analyzer.AnalyzeTransitions(path, decodeToken)
                        : analyzer.Analyze(path, decodeToken), decodeToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!device.CanRead && ex is IOException or UnauthorizedAccessException)
                {
                    // A provider can report a missing document when the volume or its grant disappears.
                    // Retry on the next access change, even if the scanner sees the same file.
                    await store.RetryAsync(id, generation, countFailure: false, delay: false).ConfigureAwait(false);
                    return TimeSpan.Zero;
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    // The scanner wakes the row when the file is indexed again.
                    await store.WaitForScannerAsync(id, path, generation).ConfigureAwait(false);
                    continue;
                }
                catch (InvalidDataException ex) when (DecodeInterruptedException.Is(ex))
                {
                    // The previous process died on this file. Taking it again would end this process too.
                    state = AnalysisState.Failed;
                    error = AnalysisState.AppExited;
                    logger.LogWarning("Audio analysis skips file {FileId}: the app closed while it was being decoded.", id);
                }
                catch (NotSupportedException) { state = AnalysisState.Unsupported; error = "unsupported_codec"; }
                catch (InvalidDataException) { state = AnalysisState.Failed; error = "invalid_stream"; }
                catch (OperationCanceledException) when (decodeToken.IsCancellationRequested)
                {
                    await store.RetryAsync(id, generation, countFailure: false, delay: false).ConfigureAwait(false);
                    throw;
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                {
                    bool systemic = !device.CanRead || IsEnvironmentFailure(ex);
                    await store.RetryAsync(id, generation, countFailure: !systemic, delay: true).ConfigureAwait(false);
                    logger.LogWarning("Audio analysis failed for file {FileId} ({ErrorType}).", id, ex.GetType().Name);
                    if (systemic) return TimeSpan.FromMinutes(1);
                    continue;
                }

                await store.CompleteAsync(id, generation, result, state, CancellationToken.None, error).ConfigureAwait(false);
                // The measurements are safe before the models start: a crash of the runtime costs only the description.
                if (pass is not null && state == AnalysisState.Done)
                    await portion!.DescribeAsync(recordings, pass, decodeToken).ConfigureAwait(false);
                if (result is not null) Record(result.DurationMs, time.GetElapsedTime(fileStart));
            }
            return TimeSpan.Zero;
        }
        finally { _decoder.Release(); }
    }

    /// <summary>
    /// Waits until no other background decode runs. Dispose the result to let the next one go.
    /// </summary>
    internal async Task<IDisposable> EnterDecoderAsync(CancellationToken token)
    {
        await _decoder.WaitAsync(token).ConfigureAwait(false);
        return new DecoderTurn(_decoder);
    }

    private sealed class DecoderTurn(SemaphoreSlim decoder) : IDisposable
    {
        private SemaphoreSlim? _decoder = decoder;
        public void Dispose() => Interlocked.Exchange(ref _decoder, null)?.Release();
    }

    /// <summary>
    /// Counts the time a track of an ordinary length took, everything together, towards the decision to wait while music plays.
    /// </summary>
    internal void Record(long trackMs, TimeSpan took)
    {
        if (trackMs is < 180000 or > 300000) return;
        if (_durations.Count == 20) _durations.Dequeue();
        _durations.Enqueue(took.TotalSeconds);
        _slow = Slow();
    }

    internal static bool IsEnvironmentFailure(Exception exception)
    {
        // A storage provider may wrap an access denial or supply the Java cause of the denial.
        for (Exception? cause = exception; cause != null; cause = cause.InnerException)
        {
            if (cause is UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException
                or BadImageFormatException or AnalysisEnvironmentException) return true;
        }
        return false;
    }

    private bool Slow() => _durations.Count == 20 &&
        _durations.Order().ElementAt((int)Math.Ceiling(_durations.Count * 0.95) - 1) > 3.5;
}
