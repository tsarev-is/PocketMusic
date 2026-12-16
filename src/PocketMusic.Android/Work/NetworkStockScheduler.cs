using Android.App.Job;
using Android.Content;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;

namespace PocketMusic.Android.Work;

/// <summary>
/// The jobs that receive new tracks ahead (<see cref="NetworkStock"/>) in <see cref="MaintenanceJobService"/>: one as soon as the phone has the power and one
/// while it is idle, both on an unmetered network. Whichever runs arms both again, as soon as its work says. The night job that makes new
/// editions receives their tracks itself and arms both too (<see cref="FollowEditionsAsync"/>).
/// </summary>
internal static class NetworkStockScheduler
{
    // 7027 belongs to the updates of the app.
    internal const int ChargingJobId = 7028;
    internal const int IdleJobId = 7029;

    // After the start of the app the owner is using it.
    private static readonly TimeSpan First = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Whether a job belongs to the stock.
    /// </summary>
    /// <param name="jobId">
    /// The job.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for the two jobs of this class.
    /// </returns>
    internal static bool IsJob(int jobId) => jobId is ChargingJobId or IdleJobId;

    /// <summary>
    /// Schedules the jobs, which exist only while the owner lets new music be looked for.
    /// </summary>
    /// <param name="context">
    /// The context.
    /// </param>
    /// <param name="services">
    /// The services.
    /// </param>
    internal static void Start(Context context, IServiceProvider services)
    {
        services.GetRequiredService<ExternalServices>().OperationToggled += (_, _) => Arm(context, services, null, First);
        Arm(context, services, null, First);
    }

    /// <summary>
    /// Arms both jobs after one of them has ended.
    /// </summary>
    /// <param name="context">
    /// The context.
    /// </param>
    /// <param name="services">
    /// The services.
    /// </param>
    /// <param name="jobId">
    /// The job that ends.
    /// </param>
    /// <param name="wait">
    /// How long they wait at least.
    /// </param>
    internal static void Ended(Context context, IServiceProvider services, int jobId, TimeSpan wait) => Arm(context, services, jobId, wait);

    /// <summary>
    /// Runs the work.
    /// </summary>
    /// <param name="services">
    /// The services.
    /// </param>
    /// <param name="token">
    /// Stops the run.
    /// </param>
    /// <returns>
    /// How long to wait before the next run.
    /// </returns>
    internal static async Task<TimeSpan> RunAsync(IServiceProvider services, CancellationToken token)
    {
        if (!await EditionScheduler.IsReadyAsync(services, token).ConfigureAwait(false))
            return NetworkStock.Busy;

        return await WatchedAsync(services, (stock, stop) => stock.RunAsync(stop), token).ConfigureAwait(false);
    }

    /// <summary>
    /// Receives the tracks of the editions a night job has just made, in the same run of that job, so that the mixes of the morning do not
    /// wait for the next run of the stock. Whatever becomes of this run, both jobs are armed to go on soon.
    /// </summary>
    /// <param name="context">
    /// The job service.
    /// </param>
    /// <param name="services">
    /// The services.
    /// </param>
    /// <param name="jobId">
    /// The job of the editions.
    /// </param>
    /// <param name="started">
    /// When the job began, by the clock of the services.
    /// </param>
    /// <param name="published">
    /// The numbers of the editions the job has written: their tracks are received first.
    /// </param>
    /// <param name="token">
    /// Stops the run.
    /// </param>
    /// <returns>
    /// A task that completes when the tracks are here or the run has ended earlier.
    /// </returns>
    internal static async Task FollowEditionsAsync(Context context, IServiceProvider services, int jobId, long started, IReadOnlyCollection<long> published,
        CancellationToken token)
    {
        if (!IsAllowed(services))
            return;

        // The system may stop the job at any moment (the charger is taken away): the stock jobs do not wait for the time their last run named.
        Arm(context, services, jobId, NetworkStock.Busy);
        var clock = services.GetRequiredService<TimeProvider>();
        var left = NetworkStock.Portion - clock.GetElapsedTime(started);
        if (left <= TimeSpan.Zero)
        {
            Arm(context, services, jobId, TimeSpan.Zero);
            return;
        }

        IDisposable turn;
        using (var waiting = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            // One automatic load of the network at a time, as for the jobs of the stock; not for longer than the job may run.
            waiting.CancelAfter(left);
            try
            {
                turn = await services.GetRequiredService<PocketMusic.Core.Platform.BackgroundNetwork>().EnterAsync(waiting.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                Arm(context, services, jobId, TimeSpan.Zero);
                return;
            }
        }

        using (turn)
        {
            var wait = await WatchedAsync(services, (stock, stop) => stock.RunForEditionsAsync(published, clock.GetElapsedTime(started), stop), token).ConfigureAwait(false);
            Arm(context, services, jobId, wait);
        }
    }

    // A run of the stock that ends as soon as the owner switches the search off.
    private static async Task<TimeSpan> WatchedAsync(IServiceProvider services, Func<NetworkStock, CancellationToken, Task<StockRun>> run, CancellationToken token)
    {
        var external = services.GetRequiredService<ExternalServices>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        external.OperationToggled += Look;
        try
        {
            return IsAllowed(services) ? (await run(services.GetRequiredService<NetworkStock>(), stop.Token).ConfigureAwait(false)).Wait : NetworkStock.Full;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return NetworkStock.Full;
        }
        finally
        {
            external.OperationToggled -= Look;
        }

        void Look(object? sender, EventArgs args)
        {
            if (IsAllowed(services))
                return;
            try
            {
                // Away from the caller: it is the thread of the screen.
                _ = stop.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
                // The work has ended at the same moment.
            }
        }
    }

    // One choice for the search and for the receiving: «Кандидаты "Открытий"».
    private static bool IsAllowed(IServiceProvider services) =>
        services.GetRequiredService<ExternalServices>().IsOperationEnabled(OutboundOperation.DiscoveryCandidates);

    private static void Arm(Context context, IServiceProvider services, int? ended, TimeSpan wait)
    {
        if (context.GetSystemService(Context.JobSchedulerService) is not JobScheduler scheduler)
            return;

        lock (PowerJobs.Gate)
        {
            if (!IsAllowed(services))
            {
                scheduler.Cancel(ChargingJobId);
                scheduler.Cancel(IdleJobId);
                return;
            }

            foreach (var id in new[] { ChargingJobId, IdleJobId })
            {
                // At the start of the app a waiting job keeps its time; after a run the other one waits as long as the one that ran.
                if (ended is null && scheduler.GetPendingJob(id) is not null)
                    continue;

                using var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(MaintenanceJobService)));
                using var builder = new JobInfo.Builder(id, component);
                builder.SetRequiredNetworkType(NetworkType.Unmetered);
                builder.SetPersisted(true);
                if (id == IdleJobId)
                    builder.SetRequiresDeviceIdle(true)!.SetRequiresBatteryNotLow(true);
                services.GetRequiredService<PowerJobs>().AskOnce(builder, wait);
                using var job = builder.Build()!;
                if (scheduler.Schedule(job) != JobScheduler.ResultSuccess)
                    services.GetRequiredService<ILogger<MaintenanceJobService>>().LogWarning("The job {JobId} of the stock could not be scheduled.", id);
            }
        }
    }
}
