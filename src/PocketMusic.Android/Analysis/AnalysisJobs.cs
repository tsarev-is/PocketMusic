using Android.App.Job;
using Android.Content;
using Android.OS;
using Microsoft.Extensions.Logging;
using PocketMusic.Android.Work;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Background;
using PocketMusic.Core.DataSafety.Reconciliation;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.AcoustId;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;

namespace PocketMusic.Android.Analysis;

/// <summary>
/// Reads storage, playback and thermal conditions between files on the analysis worker.
/// </summary>
internal sealed class AnalysisConditions(Context context, IStorageAccess storage, IPlaybackService playback, IThermalStatus thermal) : IAnalysisConditions
{
    public bool CanRead => storage.HasCollectionAccess && storage.IsMounted;
    public bool Playing => playback.State.IsPlaying;
    public bool Hot => (context.GetSystemService(Context.PowerService) as PowerManager)?.CurrentThermalStatus >= ThermalStatus.Moderate
        || thermal.Headroom(TimeSpan.FromSeconds(10)) >= AnalysisTuning.ThermalLimit;
}

/// <summary>
/// Schedules and runs the import (7200), collection (7201), AcoustID (7202) and sound (7203) jobs on background workers.
/// </summary>
internal sealed class AnalysisJobs(Context context, AnalysisJobQueue queue, AnalysisStore store, Reconciler reconciler,
    AcoustIdAccount account, LibraryEvents events, BackgroundPower power, BackgroundCalm calm, IAnalysisConditions device,
    IStorageAccess storage, ExternalServices services, IPlaybackService playback, LibraryDbWriter writer,
    TimeProvider time, BackgroundNetwork network, PocketMusic.Core.Analysis.Sound.SoundModelInstaller soundModel, BackgroundSwitches switches, ILogger<AnalysisJobs> logger)
{
    internal const int Imports = AnalysisJobQueue.Imports, Collection = AnalysisJobQueue.Collection, Lookup = AnalysisJobQueue.Lookup, Sound = AnalysisJobQueue.Sound;

    /// <summary>
    /// Whether a job ID belongs to this scheduler.
    /// </summary>
    internal static bool IsJob(int job) => AnalysisJobQueue.IsJob(job);

    // A track that has just arrived is measured in any case: its volume and its quality are needed at once.
    private bool IsOff(int job) => job is Collection or Sound && !switches.Analysis;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<int, long> _due = [];
    private readonly int[] _running = new int[4];
    private int _queued;
    private (bool Playing, long? Track) _lastPlayback;

    private sealed class ThermalListener(Action cooled) : Java.Lang.Object, PowerManager.IOnThermalStatusChangedListener
    {
        public void OnThermalStatusChanged(ThermalStatus status)
        {
            if (status < ThermalStatus.Moderate) cooled();
        }
    }

    internal void Start()
    {
        if (context.GetSystemService(Context.PowerService) is PowerManager manager)
            manager.AddThermalStatusListener(new ThermalListener(() => _ = RefreshAsync(null, default, checkCooling: true)));
        events.Changed += (_, _) => Refresh();
        calm.FollowChanges(() => { if (calm.MayWork) Refresh(); });
        switches.Changed += () => Refresh();
        store.WorkAdded += () => Refresh();
        account.Changed += () => Refresh();
        // The download reports its progress too; only a model that came or went changes the work.
        var hadModel = soundModel.IsInstalled;
        soundModel.Changed += () =>
        {
            var has = soundModel.IsInstalled;
            if (has == hadModel) return;
            hadModel = has;
            Refresh();
        };
        storage.Changed += (_, _) => Refresh();
        services.Toggled += (_, e) => { if (e.Provider == OutboundProvider.AcoustID) Refresh(); };
        playback.StateChanged += (_, state) =>
        {
            var current = (state.IsPlaying, state.Queue.Current?.TrackId);
            if (current == _lastPlayback) return;
            _lastPlayback = current;
            Refresh();
        };
        Refresh();
    }

    /// <summary>
    /// Whether some of the collection waits for its turn right now.
    /// </summary>
    internal async Task<bool> HasMoreAsync()
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        return await queue.NextDueAsync(Collection).ConfigureAwait(false) <= now || await queue.NextDueAsync(Sound).ConfigureAwait(false) <= now;
    }

    internal async Task<TimeSpan> RunAsync(int job, CancellationToken token, CancellationToken activeFileToken)
    {
        Interlocked.Increment(ref _running[job - Imports]);
        try
        {
            // The AcoustID lookups wait while a step of the upgrades counts the traffic of the app; the other jobs stay on the phone.
            using var turn = job == Lookup ? await network.EnterAsync(token).ConfigureAwait(false) : null;
            using var watch = switches.Follow(() => !IsOff(job), token);
            using var file = switches.Follow(() => !IsOff(job), activeFileToken);
            try
            {
                return await queue.RunAsync(job, writer.Ready, reconciler.Completion, watch.Token, file.Token).ConfigureAwait(false);
            }
            catch (System.OperationCanceledException) when (!token.IsCancellationRequested && !activeFileToken.IsCancellationRequested)
            {
                // The owner has switched the work off.
                return TimeSpan.Zero;
            }
        }
        finally
        {
            // A refresh passes over a job that runs. One the system has stopped tells nobody its end, and what it asks for may have changed meanwhile.
            if (Interlocked.Decrement(ref _running[job - Imports]) == 0 && token.IsCancellationRequested) Refresh();
        }
    }

    // A persisted minimum-latency job remains the fallback if Android reclaims the process.
    private async Task RecheckCoolingAsync()
    {
        await Task.Delay(AnalysisWork.ThermalRetry, time).ConfigureAwait(false);
        await RefreshAsync(null, default, checkCooling: true).ConfigureAwait(false);
    }

    internal void Refresh(int? finished = null, TimeSpan delay = default)
    {
        if (finished == null && Interlocked.Exchange(ref _queued, 1) == 1) return;
        _ = RefreshAsync(finished, delay);
    }

    private async Task RefreshAsync(int? finished, TimeSpan delay, bool checkCooling = false)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (finished == null) Interlocked.Exchange(ref _queued, 0);
            if (context.GetSystemService(Context.JobSchedulerService) is not JobScheduler scheduler) return;
            long now = time.GetUtcNow().ToUnixTimeMilliseconds();
            if (finished is { } id) _due[id] = now + (long)delay.TotalMilliseconds;
            foreach (var job in new[] { Imports, Collection, Lookup, Sound })
            {
                var when = IsOff(job) ? null : await queue.NextDueAsync(job).ConfigureAwait(false);
                // Replacing an active JobScheduler job stops it. Let its current file finish.
                if (Volatile.Read(ref _running[job - Imports]) != 0) continue;
                using var pending = scheduler.GetPendingJob(job);
                if (when == null)
                {
                    if (pending != null) scheduler.Cancel(job);
                    continue;
                }
                bool resume = checkCooling && pending?.Extras.GetBoolean("thermal") == true && !device.Hot
                    || pending?.Extras.GetBoolean("calm") == true && calm.MayWork;
                if (resume) _due.Remove(job);
                bool charging = job is Collection or Sound && power.NeedsCharger;
                long earliest = Math.Max(when.Value, _due.GetValueOrDefault(job));
                if (!resume && finished != job && pending != null && pending.IsRequireCharging == charging &&
                    pending.Extras.GetLong("due") <= Math.Max(earliest, now)) continue;
                using var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(MaintenanceJobService)));
                using var extras = new PersistableBundle();
                bool thermal = !resume && (finished == job ? delay == AnalysisWork.ThermalRetry : pending?.Extras.GetBoolean("thermal") == true);
                extras.PutBoolean("thermal", thermal);
                // The end of what the collection waits for brings it back before its time.
                extras.PutBoolean("calm", !resume && (finished == job ? delay == AnalysisWork.CalmRetry : pending?.Extras.GetBoolean("calm") == true));
                extras.PutLong("due", earliest);
                using var builder = new JobInfo.Builder(job, component);
                builder.SetExtras(extras);
                builder.SetRequiresBatteryNotLow(true);
                builder.SetRequiresCharging(charging);
                builder.SetPersisted(true);
                if (job == Lookup) builder.SetRequiredNetworkType(NetworkType.Any);
                if (earliest > now) builder.SetMinimumLatency(earliest - now);
                using var info = builder.Build()!;
                if (thermal && finished == job)
                    _ = RecheckCoolingAsync();
                if (scheduler.Schedule(info) != JobScheduler.ResultSuccess)
                    logger.LogWarning("Android declined analysis job {Job}.", job);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogWarning("Could not schedule audio analysis ({ErrorType}).", ex.GetType().Name);
        }
        finally { _gate.Release(); }
    }
}
