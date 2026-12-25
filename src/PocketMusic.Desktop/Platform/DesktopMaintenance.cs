using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Background;
using PocketMusic.Core.DataSafety.Reconciliation;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Recommendations.Editions;

namespace PocketMusic.Desktop.Platform;

/// <summary>
/// The automatic work of a computer, which has no jobs of the system: it goes on beside the app, one work at a time with a rest after each, so that
/// neither the window nor the music feels it. What a phone does at night, a computer does while it is in use.
/// </summary>
/// <param name="services">
/// The container.
/// </param>
/// <param name="time">
/// The clock.
/// </param>
/// <param name="logger">
/// Log.
/// </param>
internal sealed class DesktopMaintenance(IServiceProvider services, TimeProvider time, ILogger<DesktopMaintenance> logger) : IMaintenanceScheduler, IBackgroundRunner
{
    // The start of the app belongs to the owner.
    internal static readonly TimeSpan FirstWork = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan Rest = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan Retry = TimeSpan.FromMinutes(5);

    private readonly Lock _gate = new();
    private readonly List<IMaintenanceWork> _waiting = [];
    private readonly SemaphoreSlim _added = new(0);

    // The owner may start by hand what goes on by itself.
    private readonly SemaphoreSlim _turn = new(1, 1);
    private CancellationToken _closing;

    /// <inheritdoc />
    public void Schedule(IMaintenanceWork work)
    {
        lock (_gate)
        {
            if (_waiting.Exists(w => w.Name == work.Name))
                return;
            _waiting.Add(work);
        }

        _added.Release();
    }

    /// <summary>
    /// Does the work that waits, until the app is closed.
    /// </summary>
    /// <param name="token">
    /// The end of the app.
    /// </param>
    /// <returns>
    /// A task that completes with the app.
    /// </returns>
    public async Task RunAsync(CancellationToken token)
    {
        _closing = token;
        foreach (var work in services.GetServices<IMaintenanceWork>())
            Schedule(work);
        try
        {
            await Task.Delay(FirstWork, time, token).ConfigureAwait(false);
            while (true)
            {
                await _added.WaitAsync(token).ConfigureAwait(false);
                await RunNextAsync(token).ConfigureAwait(false);
                await Task.Delay(Rest, time, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The app is being closed.
        }
    }

    // What cannot be done now comes back later, and the works behind it have their turn meanwhile.
    private async Task RunNextAsync(CancellationToken token)
    {
        IMaintenanceWork work;
        lock (_gate)
        {
            work = _waiting[0];
            _waiting.RemoveAt(0);
        }

        var outcome = MaintenanceOutcome.Deferred;
        try
        {
            if (IsReady(work))
            {
                await _turn.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    outcome = await services.GetRequiredService<MaintenanceBatches>().RunAfterRecoveryAsync(work, services.GetRequiredService<IStorageAccess>(),
                        services.GetRequiredService<Reconciler>().Completion, token).ConfigureAwait(false);
                }
                finally
                {
                    _turn.Release();
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // A request that ran out of its time: the work comes back.
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            // One work never stops the others. It is asked for again by what it follows.
            logger.LogWarning(exception, "The automatic work {Work} failed.", work.Name);
            return;
        }

        token.ThrowIfCancellationRequested();
        if (outcome != MaintenanceOutcome.Done)
            _ = ComeBackAsync(work, token);
    }

    private bool IsReady(IMaintenanceWork work)
    {
        var network = services.GetRequiredService<INetworkStatus>();
        return services.GetRequiredService<ICollectionStatus>().Status == CollectionStatus.Ready && work.Constraints.Network switch
        {
            MaintenanceNetwork.Any => network.IsConnected,
            MaintenanceNetwork.Unmetered => network is { IsConnected: true, IsUnmetered: true },
            _ => true,
        };
    }

    private async Task ComeBackAsync(IMaintenanceWork work, CancellationToken token)
    {
        try
        {
            await Task.Delay(Retry, time, token).ConfigureAwait(false);
            Schedule(work);
        }
        catch (OperationCanceledException)
        {
            // The app is being closed.
        }
    }

    /// <inheritdoc />
    public bool Run(BackgroundProcess process)
    {
        if (process is not (BackgroundProcess.Tidy or BackgroundProcess.Editions) || services.GetRequiredService<ICollectionStatus>().Status != CollectionStatus.Ready)
            return false;
        _ = Task.Run(() => RunAskedAsync(process, _closing));
        return true;
    }

    private async Task RunAskedAsync(BackgroundProcess process, CancellationToken token)
    {
        var result = BackgroundResult.Failed;
        using var asked = OwnerRun.Begin();
        try
        {
            result = process == BackgroundProcess.Tidy ? await TidyAsync(token).ConfigureAwait(false) : await RemakeAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            result = BackgroundResult.Later;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogError(exception, "{Process} failed.", process);
        }
        finally
        {
            services.GetRequiredService<BackgroundProcesses>().End(process, result);
        }
    }

    private async Task<BackgroundResult> RemakeAsync(CancellationToken token)
    {
        await services.GetRequiredService<EditionService>().RemakeAsync(token).ConfigureAwait(false);
        return BackgroundResult.Done;
    }

    // The names first and from the first file, then the albums.
    private async Task<BackgroundResult> TidyAsync(CancellationToken token)
    {
        await _turn.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var batches = services.GetRequiredService<MaintenanceBatches>();
            var names = services.GetRequiredService<TidyWork>();
            batches.ResetCursor(names.Name);
            return await batches.RunAsync(names, token).ConfigureAwait(false) == MaintenanceOutcome.Done
                && await batches.RunAsync(services.GetRequiredService<AlbumRegroupWork>(), token).ConfigureAwait(false) == MaintenanceOutcome.Done
                    ? BackgroundResult.Done : BackgroundResult.Later;
        }
        finally
        {
            _turn.Release();
        }
    }
}
