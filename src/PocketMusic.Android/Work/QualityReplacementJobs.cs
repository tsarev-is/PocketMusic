using Android.App.Job;
using Android.Content;
using Android.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Reconciliation;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Android.Work;

/// <summary>
/// «Заменять автоматически»: a periodic job of <see cref="MaintenanceJobService"/> on a network without a tariff while the phone has the
/// power and its battery is not low, scheduled while the owner chose it. It downloads the sure copies the check of the quality found.
/// </summary>
internal static class QualityReplacementJobs
{
    internal const int JobId = 7050;

    private static readonly TimeSpan Period = TimeSpan.FromHours(6);

    /// <summary>
    /// Schedules the job while «Заменять автоматически» is on, and cancels it otherwise.
    /// </summary>
    /// <param name="context">
    /// The context.
    /// </param>
    /// <param name="services">
    /// The consents.
    /// </param>
    /// <param name="power">
    /// What the job asks for.
    /// </param>
    internal static void Sync(Context context, ExternalServices services, PowerJobs power)
    {
        if (context.GetSystemService(Context.JobSchedulerService) is not JobScheduler scheduler)
            return;
        lock (PowerJobs.Gate)
        {
            // Until the consent is read nothing is known about it: a job that waits stays.
            if (!services.QualityReplacement.Ready.IsCompleted)
                return;
            if (!services.QualityReplacement.Enabled)
            {
                scheduler.Cancel(JobId);
                return;
            }

            if (scheduler.GetPendingJob(JobId) is not null)
                return;
            using var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(MaintenanceJobService)));
            using var requestBuilder = new NetworkRequest.Builder();
            requestBuilder.AddCapability(NetCapability.Internet);
            requestBuilder.AddCapability(NetCapability.NotMetered);
            using var request = requestBuilder.Build();
            using var builder = new JobInfo.Builder(JobId, component);
            builder.SetRequiredNetwork(request);
            power.Ask(builder);
            builder.SetRequiresBatteryNotLow(true);
            builder.SetPeriodic((long)Period.TotalMilliseconds, (long)TimeSpan.FromHours(2).TotalMilliseconds);
            builder.SetPersisted(true);
            using var job = builder.Build()!;
            if (scheduler.Schedule(job) != JobScheduler.ResultSuccess)
                MainApplication.Services.GetRequiredService<ILogger<MaintenanceJobService>>()
                    .LogWarning("The automatic replacement could not be scheduled.");
        }
    }

    /// <summary>
    /// Replaces what may be replaced now, once the library is open and its journal is settled.
    /// </summary>
    /// <param name="services">
    /// The services.
    /// </param>
    /// <param name="token">
    /// Stops the run; a copy on its way keeps its bytes for the next one.
    /// </param>
    /// <returns>
    /// Whether the job asks to run again before its next period.
    /// </returns>
    internal static async Task<bool> RunAsync(IServiceProvider services, CancellationToken token)
    {
        await services.GetRequiredService<LibraryDbWriter>().Ready.WaitAsync(token).ConfigureAwait(false);
        await services.GetRequiredService<Reconciler>().Completion.WaitAsync(token).ConfigureAwait(false);
        return await services.GetRequiredService<QualityReplacements>().RunAsync(token).ConfigureAwait(false) == QualityReplacementOutcome.Deferred;
    }
}
