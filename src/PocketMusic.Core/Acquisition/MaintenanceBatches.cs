using System.Globalization;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Background;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// Automatic work done in portions with a saved cursor (enrichment after import and similar): it runs as an ordinary job with
/// conditions and may be stopped at any moment.
/// </summary>
public interface IMaintenanceWork
{
    /// <summary>
    /// Gets the name of the work; its cursor is kept under it.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Reads the next items after the cursor.
    /// </summary>
    /// <param name="after">
    /// The last processed item, or <see langword="null"/> from the start.
    /// </param>
    /// <param name="count">
    /// The size of the portion.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the read.
    /// </param>
    /// <returns>
    /// The items in their order.
    /// </returns>
    Task<IReadOnlyList<long>> NextAsync(long? after, int count, CancellationToken cancellationToken);

    /// <summary>
    /// Processes one item.
    /// </summary>
    /// <param name="item">
    /// The item.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the work.
    /// </param>
    /// <returns>
    /// A task that completes when the item is done.
    /// </returns>
    Task ProcessAsync(long item, CancellationToken cancellationToken);

    /// <summary>
    /// Gets the conditions the system job of this work waits for (network, idle); a battery that is not low is always one.
    /// </summary>
    MaintenanceConstraints Constraints => MaintenanceConstraints.Default;

    /// <summary>
    /// Called once when a run starts, before its first portion: the work puts into its queue what has become due since the last
    /// run (an answer whose time is up, a pause that is over).
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops the work.
    /// </param>
    /// <returns>
    /// A task that completes when the queue is ready.
    /// </returns>
    Task PrepareAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// The network a kind of automatic work needs.
/// </summary>
public enum MaintenanceNetwork
{
    /// <summary>
    /// Local work: no network.
    /// </summary>
    None,

    /// <summary>
    /// Any network.
    /// </summary>
    Any,

    /// <summary>
    /// A network that is not metered (Wi-Fi).
    /// </summary>
    Unmetered,
}

/// <summary>
/// The conditions of an ordinary background job of automatic work.
/// </summary>
/// <param name="Network">
/// The network the work needs.
/// </param>
/// <param name="RequiresIdle">
/// Whether the work waits until the phone is idle.
/// </param>
public sealed record MaintenanceConstraints(MaintenanceNetwork Network = MaintenanceNetwork.None, bool RequiresIdle = false)
{
    /// <summary>
    /// Gets the conditions of local work: a battery that is not low, nothing else.
    /// </summary>
    public static MaintenanceConstraints Default { get; } = new();
}

/// <summary>
/// Schedules the system job of a kind of automatic work with its conditions.
/// </summary>
public interface IMaintenanceScheduler
{
    /// <summary>
    /// Makes sure a job runs the work when its conditions hold; a job already waiting is kept.
    /// </summary>
    /// <param name="work">
    /// The work that has something to do.
    /// </param>
    void Schedule(IMaintenanceWork work);
}

/// <summary>
/// How a maintenance run ended.
/// </summary>
public enum MaintenanceOutcome
{
    /// <summary>
    /// Nothing is left.
    /// </summary>
    Done,

    /// <summary>
    /// The phone is close to overheating: the work waits and continues later from the cursor.
    /// </summary>
    Deferred,

    /// <summary>
    /// The system stopped the job; the cursor of the last finished portion is kept.
    /// </summary>
    Stopped,
}

/// <summary>
/// Runs automatic work in portions of 50 items, saving the cursor after each portion, and checks the thermal headroom before
/// each portion.
/// </summary>
public sealed class MaintenanceBatches(IAppSettings settings, IThermalStatus thermal, ILogger<MaintenanceBatches> logger,
    IMaintenanceScheduler? scheduler = null, BackgroundNetwork? network = null)
{
    private readonly object _gate = new();
    private readonly HashSet<string> _running = [];
    private readonly HashSet<string> _again = [];
    private readonly HashSet<string> _restart = [];

    /// <summary>
    /// The size of a portion.
    /// </summary>
    public const int PortionSize = 50;

    /// <summary>
    /// The thermal headroom from which the work waits: 1.0 is the start of throttling.
    /// </summary>
    public const float ThermalLimit = 0.9f;

    /// <summary>
    /// How far ahead the headroom is forecast.
    /// </summary>
    public static readonly TimeSpan ThermalForecast = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Tells whether the work must wait because of heat.
    /// </summary>
    /// <param name="headroom">
    /// The forecast headroom, or <see langword="null"/> when the phone does not tell.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the work is deferred.
    /// </returns>
    public static bool ShouldDefer(float? headroom)
    {
        return headroom is { } value && !float.IsNaN(value) && value >= ThermalLimit;
    }

    /// <summary>
    /// Gets whether the phone is too warm for automatic work now (the check before every portion, also for the automatic update
    /// of the extractor).
    /// </summary>
    public bool IsTooWarm => ShouldDefer(thermal.Headroom(ThermalForecast));

    /// <summary>
    /// Tells that new items of a work were committed (after an import, for example): a job is scheduled for them, also when an
    /// earlier job of this work has already drained its queue and ended.
    /// </summary>
    /// <param name="work">
    /// The work.
    /// </param>
    public void WorkAdded(IMaintenanceWork work) => WorkAdded(work, restart: false);

    internal void WorkAdded(IMaintenanceWork work, bool restart)
    {
        lock (_gate)
        {
            if (restart)
                ResetCursor(work.Name);

            if (_running.Contains(work.Name))
            {
                // A run is going: it looks again before it ends, so that an item that arrives after its last empty read is not lost
                // (a job that is running counts as pending for the system and would not be scheduled again).
                _again.Add(work.Name);
                if (restart)
                    _restart.Add(work.Name);
            }
        }

        if (scheduler is null)
        {
            logger.LogWarning("{Work} has new items, but nothing schedules automatic work.", work.Name);
            return;
        }

        scheduler.Schedule(work);
    }

    /// <summary>
    /// Reads the cursor of a work.
    /// </summary>
    /// <param name="name">
    /// The work.
    /// </param>
    /// <returns>
    /// The last processed item, or <see langword="null"/>.
    /// </returns>
    public long? CursorOf(string name)
    {
        return long.TryParse(settings.Get(Key(name)), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    /// <summary>
    /// Waits for startup file recovery before processing a system job. A missing grant leaves scheduling to the next grant.
    /// </summary>
    internal async Task<MaintenanceOutcome> RunAfterRecoveryAsync(IMaintenanceWork work, IStorageAccess storage,
        Task recovery, CancellationToken token)
    {
        if (!storage.HasCollectionAccess) return MaintenanceOutcome.Stopped;
        await recovery.WaitAsync(token).ConfigureAwait(false);
        return storage.HasCollectionAccess ? await RunAsync(work, token).ConfigureAwait(false) : MaintenanceOutcome.Stopped;
    }

    /// <summary>
    /// Runs the work from its cursor.
    /// </summary>
    /// <param name="work">
    /// The work.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the run (the system stopped the job).
    /// </param>
    /// <returns>
    /// How the run ended.
    /// </returns>
    public async Task<MaintenanceOutcome> RunAsync(IMaintenanceWork work, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _running.Add(work.Name);
            _again.Remove(work.Name);
        }

        // An item that a portion has processed and that comes back is not processed again in this run: a work whose item did not
        // leave its queue would otherwise never end.
        var processed = new HashSet<long>();
        try
        {
            await work.PrepareAsync(cancellationToken).ConfigureAwait(false);
            while (true)
            {
                if (IsTooWarm)
                {
                    logger.LogInformation("{Work} waits: the phone is warm.", work.Name);
                    return MaintenanceOutcome.Deferred;
                }

                bool restart;
                long? cursor;
                lock (_gate)
                {
                    restart = _restart.Remove(work.Name);
                    cursor = CursorOf(work.Name);
                }
                if (restart)
                {
                    processed.Clear();
                    await work.PrepareAsync(cancellationToken).ConfigureAwait(false);
                }
                var portion = await work.NextAsync(cursor, PortionSize, cancellationToken).ConfigureAwait(false);
                if (portion.Count == 0 || portion.All(processed.Contains))
                {
                    lock (_gate)
                    {
                        if (_again.Remove(work.Name))
                        {
                            continue;
                        }

                        _running.Remove(work.Name);
                    }

                    return MaintenanceOutcome.Done;
                }

                foreach (var item in portion)
                {
                    ScheduledRun.Check(cancellationToken);
                    // An item that goes to the network waits while a step of the upgrades counts the traffic of the app.
                    using (network is not null && work.Constraints.Network != MaintenanceNetwork.None
                        ? await network.EnterAsync(cancellationToken).ConfigureAwait(false) : null)
                    {
                        await work.ProcessAsync(item, cancellationToken).ConfigureAwait(false);
                    }

                    // A step that could not ask its source any more leaves the item in its queue: the next run begins with it.
                    if (!ScheduledRun.MayGoOn)
                        throw new OperationCanceledException(cancellationToken);
                    processed.Add(item);
                    // The cursor moves after every item: a stop in the middle of a portion repeats nothing that was finished.
                    lock (_gate)
                    {
                        if (_restart.Contains(work.Name))
                            break;
                        settings.Set(Key(work.Name), item.ToString(CultureInfo.InvariantCulture));
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || !ScheduledRun.MayGoOn)
        {
            return MaintenanceOutcome.Stopped;
        }
        finally
        {
            lock (_gate)
            {
                _running.Remove(work.Name);
                _again.Remove(work.Name);
                _restart.Remove(work.Name);
            }
        }
    }

    /// <summary>
    /// Starts a work over from the first item (its items were queued again, for example after a service came back).
    /// </summary>
    /// <param name="name">
    /// The work.
    /// </param>
    public void ResetCursor(string name)
    {
        settings.Set(Key(name), string.Empty);
    }

    private static string Key(string name) => "maintenance.cursor." + name;
}
