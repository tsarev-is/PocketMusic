using Microsoft.Extensions.Logging;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Playback;

namespace PocketMusic.Core.NetworkTracks;

/// <summary>
/// Measures the loudness of network tracks as soon as the whole stream of one is in the cache, with the analysis the files of the
/// library get, so that «Выравнивание громкости» levels a network track as a downloaded one. Until then it is taken as a loud master
/// (<see cref="LoudnessPlanner.UnmeasuredLufs"/>).
/// </summary>
/// <remarks>
/// The playing track and the next one are watched: a track of the ready stock is whole before it starts, a track that streams
/// becomes whole while it plays, and its later plays are leveled. A copy is measured once.
/// </remarks>
public sealed class NetworkLoudness : IDisposable
{
    /// <summary>
    /// How often the watched copies are looked at.
    /// </summary>
    public static readonly TimeSpan Poll = TimeSpan.FromSeconds(5);

    // The playing, the next and the tracks just before them: one that is skipped early may never become whole.
    private const int Watched = 6;

    // A copy that cannot be measured so often is left until the app starts again.
    private const int Attempts = 2;

    // A copy that does not become whole in this time was left early: it is not looked at any more, and the looks stop.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(20);

    private readonly NetworkTrackFiles _files;
    private readonly IAudioAnalyzer _analyzer;
    private readonly LibraryDbWriter _writer;
    private readonly IAnalysisConditions? _device;
    private readonly DecodeGuard? _guard;
    private readonly string _folder;
    private readonly TimeProvider _clock;
    private readonly ILogger<NetworkLoudness> _logger;
    private readonly Lock _lock = new();
    private readonly List<(string Id, DateTimeOffset Since)> _watched = [];
    private readonly HashSet<string> _settled = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _failures = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private readonly ITimer _timer;
    private bool _busy;

    /// <summary>
    /// Creates the measurement.
    /// </summary>
    /// <param name="files">
    /// The whole streams of the cache.
    /// </param>
    /// <param name="analyzer">
    /// The analysis of the library.
    /// </param>
    /// <param name="writer">
    /// The library.
    /// </param>
    /// <param name="folder">
    /// Where a stream is copied for the analysis; it is deleted after.
    /// </param>
    /// <param name="clock">
    /// The time.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="device">
    /// The phone: nothing is measured while it is hot.
    /// </param>
    /// <param name="guard">
    /// Knows the streams the app ended on.
    /// </param>
    public NetworkLoudness(NetworkTrackFiles files, IAudioAnalyzer analyzer, LibraryDbWriter writer, string folder, TimeProvider clock,
        ILogger<NetworkLoudness> logger, IAnalysisConditions? device = null, DecodeGuard? guard = null)
    {
        (_files, _analyzer, _writer, _folder, _clock, _logger, _device, _guard) = (files, analyzer, writer, folder, clock, logger, device, guard);
        _timer = clock.CreateTimer(_ => _ = TickAsync(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// Raised with the negative numbers of the tracks whose loudness was kept.
    /// </summary>
    public event Action<IReadOnlyList<long>>? Measured;

    /// <summary>
    /// The work of the last look, for tests.
    /// </summary>
    internal Task Pending { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Takes note of the copies of the playing and the next track.
    /// </summary>
    /// <param name="ids">
    /// Copies, <c>Source:Id</c>; <see langword="null"/> stands for a track of the library.
    /// </param>
    public void Watch(params string?[] ids)
    {
        var now = _clock.GetUtcNow();
        lock (_lock)
        {
            foreach (var id in ids)
            {
                if (id is null || _settled.Contains(id))
                    continue;
                _watched.RemoveAll(watched => watched.Id == id);
                _watched.Add((id, now));
            }

            if (_watched.Count > Watched)
                _watched.RemoveRange(0, _watched.Count - Watched);
            if (_watched.Count == 0)
                return;
        }

        _timer.Change(TimeSpan.Zero, Poll);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _stop.Cancel();
        _timer.Dispose();
    }

    private Task TickAsync()
    {
        var expired = _clock.GetUtcNow() - Patience;
        lock (_lock)
        {
            if (_busy || _stop.IsCancellationRequested)
                return Pending;
            _watched.RemoveAll(watched => watched.Since < expired);
            if (_watched.Count == 0)
            {
                _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                return Pending;
            }

            _busy = true;
            var ids = _watched.Select(watched => watched.Id).ToArray();
            var token = _stop.Token;
            return Pending = Task.Run(() => LookAsync(ids, token), CancellationToken.None);
        }
    }

    private async Task LookAsync(string[] ids, CancellationToken token)
    {
        try
        {
            await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
            foreach (var id in ids)
            {
                if (_device?.Hot == true)
                    return;
                if (!await _writer.Database.ReadAsync(c => NetworkTrackTable.NeedsLoudness(c, id), token).ConfigureAwait(false))
                {
                    Settle(id);
                    continue;
                }

                if (_files.Has(id))
                    await MeasureAsync(id, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The loudness of network tracks could not be measured.");
        }
        finally
        {
            lock (_lock)
                _busy = false;
        }
    }

    private async Task MeasureAsync(string id, CancellationToken token)
    {
        string? path = null;
        AudioMeasurements? measured = null;
        var held = false;
        try
        {
            // One stream is measured at a time: what lies here was left by an app that ended in the middle of it. The guard forgets a held file that is
            // gone, so such a one stays until its own stream is asked for again and marked below.
            Directory.CreateDirectory(_folder);
            foreach (var left in Directory.EnumerateFiles(_folder).Where(left => _guard?.IsHeld(left) != true))
                File.Delete(left);
            path = await _files.TakeAsync(id, _folder, token).ConfigureAwait(false);
            if (path is not null)
                measured = await Task.Run(() => _analyzer.Analyze(path, token), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (DecodeInterruptedException.Is(exception))
        {
            // The app ended while it decoded this stream before: it is not decoded again, the track stays estimated.
            held = true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogInformation("A network stream could not be measured ({ErrorType}).", exception.GetType().Name);
        }
        finally
        {
            if (path is not null && !held)
                File.Delete(path);
        }

        if (held)
        {
            var at = _clock.GetUtcNow().ToUnixTimeMilliseconds();
            await _writer.ExecuteAsync(c => NetworkTrackTable.SaveLoudness(c, id, null, null, at), token).ConfigureAwait(false);
            File.Delete(path!);
            Settle(id);
            return;
        }

        if (measured is null)
        {
            lock (_lock)
            {
                if ((_failures[id] = _failures.GetValueOrDefault(id) + 1) >= Attempts)
                    SettleLocked(id);
            }

            return;
        }

        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var track = await _writer.ExecuteAsync(c => NetworkTrackTable.SaveLoudness(c, id, measured.LoudnessLufs,
            double.IsFinite(measured.TruePeak) && measured.TruePeak > 0 ? measured.TruePeak : null, now), token).ConfigureAwait(false);
        Settle(id);
        if (track is { } number)
            Measured?.Invoke([number]);
    }

    private void Settle(string id)
    {
        lock (_lock)
            SettleLocked(id);
    }

    private void SettleLocked(string id)
    {
        _settled.Add(id);
        _watched.RemoveAll(watched => watched.Id == id);
        _failures.Remove(id);
    }
}
