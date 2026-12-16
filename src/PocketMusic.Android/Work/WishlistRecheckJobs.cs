using Android.App.Job;
using Android.Content;
using Android.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition.WishlistRecheck;
using PocketMusic.Core.DataSafety.Reconciliation;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.Work;

/// <summary>
/// The ordinary system job of the recheck of the wishlist (background-work, «Фоновая задача перепроверки желаемого»): an unmetered network,
/// the power, battery not low; it outlives a reboot. It is never a user-initiated transfer, and neither playback nor the start of the app
/// runs it. The night, the heat and the access to the folder are looked at by the pass.
/// </summary>
internal sealed class WishlistRecheckJobs(Context context, IServiceProvider services, ILogger<WishlistRecheckJobs> logger) : IRecheckScheduler
{
    internal const int JobId = 7017;

    private JobScheduler? Scheduler => context.GetSystemService(Context.JobSchedulerService) as JobScheduler;

    /// <inheritdoc />
    public bool IsScheduled => Scheduler?.GetPendingJob(JobId) is not null;

    /// <inheritdoc />
    public void Schedule(TimeSpan delay)
    {
        if (Scheduler is not { } scheduler)
            return;
        lock (PowerJobs.Gate)
        {
            using var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(MaintenanceJobService)));
            using var requestBuilder = new NetworkRequest.Builder();
            requestBuilder.AddTransportType(TransportType.Wifi);
            requestBuilder.AddCapability(NetCapability.Internet);
            requestBuilder.AddCapability(NetCapability.NotMetered);
            using var request = requestBuilder.Build();
            using var builder = new JobInfo.Builder(JobId, component);
            builder.SetRequiredNetwork(request);
            builder.SetRequiresBatteryNotLow(true);
            builder.SetPersisted(true);
            services.GetRequiredService<PowerJobs>().AskOnce(builder, delay);
            using var job = builder.Build()!;
            if (scheduler.Schedule(job) != JobScheduler.ResultSuccess)
                logger.LogWarning("Android declined the job of the wishlist recheck.");
        }
    }

    /// <inheritdoc />
    public void Cancel()
    {
        lock (PowerJobs.Gate)
            Scheduler?.Cancel(JobId);
    }

    /// <summary>
    /// Runs the pass once the library is open and its journal is settled; outside the night nothing is opened and nothing is asked.
    /// </summary>
    /// <param name="token">
    /// Cancelled when the system stops the job.
    /// </param>
    /// <returns>
    /// When to run again, or <see langword="null"/> without the consent.
    /// </returns>
    internal async Task<TimeSpan?> RunAsync(CancellationToken token)
    {
        var night = services.GetRequiredService<RecheckNight>();
        if (!night.IsOpen)
            return night.UntilNext;
        if (!services.GetRequiredService<IStorageAccess>().HasCollectionAccess)
            return night.UntilRetry;
        await services.GetRequiredService<PocketMusic.Core.Library.Data.LibraryDbWriter>().Ready.WaitAsync(token).ConfigureAwait(false);
        await services.GetRequiredService<Reconciler>().Completion.WaitAsync(token).ConfigureAwait(false);
        return await services.GetRequiredService<RecheckPass>().RunAsync(token).ConfigureAwait(false);
    }
}
