using Android.App.Job;
using Android.Content;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;

namespace PocketMusic.Android.Work;

/// <summary>
/// The jobs that receive new tracks ahead (<see cref="NetworkStock"/>) in <see cref="MaintenanceJobService"/>: one on the charger and one while the
/// phone is idle, both on an unmetered network. Whichever runs arms both again, as soon as its work says.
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

        var external = services.GetRequiredService<ExternalServices>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        external.OperationToggled += Look;
        try
        {
            return IsAllowed(services) ? (await services.GetRequiredService<NetworkStock>().RunAsync(stop.Token).ConfigureAwait(false)).Wait : NetworkStock.Full;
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
            builder.SetMinimumLatency((long)wait.TotalMilliseconds);
            builder.SetPersisted(true);
            if (id == ChargingJobId)
                builder.SetRequiresCharging(true);
            else
                builder.SetRequiresDeviceIdle(true)!.SetRequiresBatteryNotLow(true);
            using var job = builder.Build()!;
            if (scheduler.Schedule(job) != JobScheduler.ResultSuccess)
                services.GetRequiredService<ILogger<MaintenanceJobService>>().LogWarning("The job {JobId} of the stock could not be scheduled.", id);
        }
    }
}
