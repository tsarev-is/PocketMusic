using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Upgrades;

/// <summary>
/// The steps of the upgrades, one at a time: a search, a look at the formats, a full download. The
/// traffic of a step is what the system counted for the app from its start to its end.
/// </summary>
public sealed class UpgradeSteps(UpgradeBudget budget, ITrafficMeter meter, IUpgradeConditions conditions, BackgroundNetwork network,
    TimeProvider time, ILogger<UpgradeSteps> logger)
{
    internal static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Starts a step once the other background work of the app has left the network.
    /// </summary>
    /// <param name="limits">
    /// The limits of the day.
    /// </param>
    /// <param name="item">
    /// The track and the route the step is for.
    /// </param>
    /// <param name="token">
    /// Stops the step.
    /// </param>
    /// <returns>
    /// The step, or <see langword="null"/> when the day is spent, the conditions do not hold, or the system does not count traffic: without
    /// the count there are no upgrades.
    /// </returns>
    internal async Task<UpgradeStep?> StartAsync(UpgradeLimits limits, UpgradeItemKey? item, CancellationToken token)
    {
        var turn = await network.EnterAsync(token).ConfigureAwait(false);
        try
        {
            if (conditions.Blocker != UpgradeBlocker.None)
                return null;
            if (meter.TotalBytes is not { } start)
            {
                logger.LogWarning("The system does not count the traffic of the app: the upgrades do not run.");
                return null;
            }

            var left = limits.Bytes - (await budget.TodayAsync(token).ConfigureAwait(false)).Bytes;
            if (left <= 0)
                return null;
            var step = new UpgradeStep(budget, meter, conditions, limits, item, turn, start, left, time, logger, token);
            turn = null;
            return step;
        }
        finally
        {
            turn?.Dispose();
        }
    }
}

/// <summary>
/// A running step: it counts its traffic to the day it arrives on and stops itself at the limit of the day or when the phone leaves the
/// charger or the unmetered network.
/// </summary>
internal sealed class UpgradeStep : ITransferBudget, IAsyncDisposable
{
    // The database is written at most this often by the reports of a transfer.
    private const long FlushBytes = 1_000_000;

    private readonly UpgradeBudget _budget;
    private readonly ITrafficMeter _meter;
    private readonly IUpgradeConditions _conditions;
    private readonly UpgradeLimits _limits;
    private readonly UpgradeItemKey? _item;
    private readonly IDisposable _turn;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stop;
    private readonly SemaphoreSlim _counting = new(1, 1);
    private readonly ITimer _timer;
    private long _counted;
    private long _left;
    private long _lastFlush;
    private bool _ended;

    internal UpgradeStep(UpgradeBudget budget, ITrafficMeter meter, IUpgradeConditions conditions, UpgradeLimits limits, UpgradeItemKey? item,
        IDisposable turn, long start, long left, TimeProvider time, ILogger logger, CancellationToken token)
    {
        _budget = budget;
        _meter = meter;
        _conditions = conditions;
        _limits = limits;
        _item = item;
        _turn = turn;
        _counted = start;
        _left = left;
        _time = time;
        _lastFlush = time.GetTimestamp();
        _logger = logger;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        _timer = time.CreateTimer(_ => _ = TickAsync(), null, UpgradeSteps.Tick, UpgradeSteps.Tick);
    }

    /// <summary>
    /// Cancelled when the step must end.
    /// </summary>
    internal CancellationToken Token => _stop.Token;

    /// <summary>
    /// Whether the limit of the day ended the step.
    /// </summary>
    internal bool OverBudget { get; private set; }

    /// <summary>
    /// Whether the phone left the charger or the network, or got warm.
    /// </summary>
    internal bool ConditionsLost { get; private set; }

    /// <inheritdoc />
    public long Remaining => Math.Max(0, Interlocked.Read(ref _left) - Uncounted);

    private long Uncounted => _meter.TotalBytes is { } now ? Math.Max(0, now - Interlocked.Read(ref _counted)) : 0;

    /// <inheritdoc />
    public async Task<bool> ObserveAsync()
    {
        if (Remaining == 0 || Uncounted >= FlushBytes || _time.GetElapsedTime(Interlocked.Read(ref _lastFlush)) >= UpgradeSteps.Tick)
            await CountAsync().ConfigureAwait(false);
        return !_stop.IsCancellationRequested;
    }

    /// <summary>
    /// Counts the rest of the traffic and lets the other background work go on.
    /// </summary>
    /// <returns>
    /// A task that completes when the traffic is saved.
    /// </returns>
    public async ValueTask DisposeAsync()
    {
        await _timer.DisposeAsync().ConfigureAwait(false);
        try
        {
            await CountAsync(last: true).ConfigureAwait(false);
        }
        finally
        {
            _turn.Dispose();
            _stop.Dispose();
        }
    }

    private async Task TickAsync()
    {
        try
        {
            await CountAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Without the count the step must not go on.
            _logger.LogWarning(exception, "The traffic of an upgrade could not be counted.");
            Stop();
        }
    }

    private async Task CountAsync(bool last = false)
    {
        await _counting.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_ended)
                return;
            _ended = last;
            Interlocked.Exchange(ref _lastFlush, _time.GetTimestamp());
            if (_meter.TotalBytes is { } now && now > _counted)
            {
                var bytes = now - _counted;
                await _budget.AddAsync(bytes, _conditions.Metered, _item).ConfigureAwait(false);
                Interlocked.Exchange(ref _counted, now);
            }

            // The day is read again: after midnight the traffic goes to a new one.
            Interlocked.Exchange(ref _left, _limits.Bytes - (await _budget.TodayAsync().ConfigureAwait(false)).Bytes);
            if (last)
                return;
            if (_left <= 0)
            {
                OverBudget = true;
                Stop();
            }
            else if (_conditions.Blocker != UpgradeBlocker.None)
            {
                ConditionsLost = true;
                Stop();
            }
        }
        finally
        {
            _counting.Release();
        }
    }

    private void Stop()
    {
        try
        {
            _stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
