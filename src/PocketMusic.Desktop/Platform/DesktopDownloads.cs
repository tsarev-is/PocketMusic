using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Podcasts;

namespace PocketMusic.Desktop.Platform;

/// <summary>
/// Runs the downloads inside the app: a desktop has no jobs of the system, and the queue goes on at the next start.
/// </summary>
internal sealed class DesktopDownloads(IServiceProvider services, ILogger<DesktopDownloads> logger) : IBackgroundWork, IDisposable
{
    private readonly Lock _gate = new();
    private CancellationTokenSource? _run;
    private DownloadRunner? _runner;
    private Task _task = Task.CompletedTask;
    private bool _again;
    private bool _closed;

    /// <inheritdoc />
    public bool IsDownloadJobPending
    {
        get
        {
            lock (_gate)
                return _run is not null;
        }
    }

    /// <inheritdoc />
    public ScheduleResult ScheduleDownloads(DownloadNetwork network, long estimatedBytes) => Start();

    /// <inheritdoc />
    public ScheduleResult ScheduleAutomaticDownloads(long estimatedBytes) => Start();

    /// <inheritdoc />
    public ScheduleResult ScheduleLocalDownloads() => Start();

    /// <inheritdoc />
    public void CancelDownloads()
    {
        // Nothing is left: a run that is under way finds that out by itself.
    }

    /// <summary>
    /// Stops what runs; the app is being closed.
    /// </summary>
    /// <returns>
    /// A task that completes when the downloads have written down where they are.
    /// </returns>
    public Task StopAsync()
    {
        lock (_gate)
        {
            _closed = true;
            // Not asked for from the container: that is being closed as well.
            _runner?.RequestStop(StopCause.System);
            _run?.Cancel();
            return _task;
        }
    }

    /// <inheritdoc />
    public void Dispose() => _ = StopAsync();

    private ScheduleResult Start()
    {
        lock (_gate)
        {
            if (_closed)
                return ScheduleResult.Refused;
            // A press that comes while the queue is ending must not be lost.
            _again = true;
            if (_run is null)
            {
                _run = new();
                var token = _run.Token;
                _task = Task.Run(() => RunAsync(token), CancellationToken.None);
            }

            return ScheduleResult.Accepted;
        }
    }

    private async Task RunAsync(CancellationToken token)
    {
        while (true)
        {
            lock (_gate)
            {
                if (!_again || token.IsCancellationRequested)
                {
                    _run?.Dispose();
                    _run = null;
                    return;
                }

                _again = false;
            }

            try
            {
                await services.GetRequiredService<DownloadCoordinator>().ReconcileAtStartAsync().WaitAsync(token).ConfigureAwait(false);
                var runner = services.GetRequiredService<DownloadRunner>();
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    _runner = runner;
                }

                var music = runner.RunAsync(token, DownloadScope.All);
                try
                {
                    await EpisodesAsync(token).ConfigureAwait(false);
                }
                finally
                {
                    // It ends by itself after a stop, and writes down what is left to do.
                    await music.ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                logger.LogInformation("The downloads stopped.");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                logger.LogError(exception, "The downloads failed.");
            }
        }
    }

    private async Task EpisodesAsync(CancellationToken token)
    {
        try
        {
            await services.GetRequiredService<PodcastDownloads>().RunAsync(token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or OutboundServiceDisabledException)
        {
            token.ThrowIfCancellationRequested();
        }
    }
}
