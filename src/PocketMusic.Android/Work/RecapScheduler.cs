using Android.App.Job;
using Android.Content;
using Android.OS;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Recommendations.Recaps;

namespace PocketMusic.Android.Work;

/// <summary>
/// The job of «Итоги» in <see cref="MaintenanceJobService"/>: once at six in the morning of the next day a recap comes out, on a battery that
/// is not low, without the network. It runs once and is armed again when it has ended.
/// </summary>
internal static class RecapScheduler
{
    internal const int JobId = 7018;

    private const string Moment = "at";
    private static readonly Lock Gate = new();

    /// <summary>
    /// Arms the job when it is missing or stands at the hour of another time zone.
    /// </summary>
    /// <param name="context">
    /// The context.
    /// </param>
    /// <param name="services">
    /// The services.
    /// </param>
    internal static void EnsureScheduled(Context context, IServiceProvider services) => WithScheduler(context, services, (scheduler, clock) =>
    {
        using var pending = scheduler.GetPendingJob(JobId);
        return RecapSchedule.Arm(pending is null ? null : DateTimeOffset.FromUnixTimeMilliseconds(pending.Extras.GetLong(Moment)), clock.GetUtcNow(), clock.LocalTimeZone);
    });

    /// <summary>
    /// Arms the next issue after the job has ended: the system has let its number go by then.
    /// </summary>
    /// <param name="context">
    /// The context.
    /// </param>
    /// <param name="services">
    /// The services.
    /// </param>
    internal static void Ended(Context context, IServiceProvider services) =>
        WithScheduler(context, services, (_, clock) => RecapSchedule.Next(clock.GetUtcNow(), clock.LocalTimeZone));

    /// <summary>
    /// Makes the recaps that are due.
    /// </summary>
    /// <param name="services">
    /// The services.
    /// </param>
    /// <param name="token">
    /// Stops the run.
    /// </param>
    /// <returns>
    /// Whether the job has to come back soon: the library was not open yet, or a recap could not be made.
    /// </returns>
    internal static async Task<bool> RunAsync(IServiceProvider services, CancellationToken token)
    {
        if (!await EditionScheduler.IsReadyAsync(services, token).ConfigureAwait(false))
            return true;

        return (await services.GetRequiredService<RecapService>().RunDueAsync(token).ConfigureAwait(false)).Remains;
    }

    /// <summary>
    /// Makes up for a recap the phone has missed, and takes off «Главная» what has had its days. Called when the app comes to the front and
    /// when the phone changes the time zone.
    /// </summary>
    /// <param name="context">
    /// The context.
    /// </param>
    /// <param name="services">
    /// The services.
    /// </param>
    /// <returns>
    /// A task that completes when nothing is missing.
    /// </returns>
    internal static async Task CatchUpAsync(Context context, IServiceProvider services)
    {
        try
        {
            await Task.Delay(EditionScheduler.CatchUpDelay).ConfigureAwait(false);
            if (!await EditionScheduler.IsReadyAsync(services, default).ConfigureAwait(false))
                return;

            EnsureScheduled(context, services);

            // A late recap shows its mark before the new one is counted.
            var store = services.GetRequiredService<RecapStore>();
            await store.RefreshShelfAsync().ConfigureAwait(false);
            if ((await services.GetRequiredService<RecapService>().RunDueAsync().ConfigureAwait(false)).Remains)
            {
                // The job may stand at the next issue already: it takes the retries over, also after the app is closed.
                WithScheduler(context, services, (_, clock) => clock.GetUtcNow());
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            services.GetRequiredService<ILogger<MaintenanceJobService>>().LogWarning(exception, "The delayed recaps could not be made.");
        }
    }

    private static void WithScheduler(Context context, IServiceProvider services, Func<JobScheduler, TimeProvider, DateTimeOffset?> choose)
    {
        var logger = services.GetRequiredService<ILogger<MaintenanceJobService>>();
        try
        {
            if (context.GetSystemService(Context.JobSchedulerService) is not JobScheduler scheduler)
                return;

            lock (Gate)
            {
                var clock = services.GetRequiredService<TimeProvider>();
                if (choose(scheduler, clock) is not { } at)
                    return;

                using var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(MaintenanceJobService)));
                using var builder = new JobInfo.Builder(JobId, component);
                using var extras = new PersistableBundle();
                extras.PutLong(Moment, at.ToUnixTimeMilliseconds());
                builder.SetExtras(extras);
                builder.SetRequiresBatteryNotLow(true);
                builder.SetMinimumLatency(Math.Max(0, (long)(at - clock.GetUtcNow()).TotalMilliseconds));
                builder.SetPersisted(true);
                using var job = builder.Build()!;
                if (scheduler.Schedule(job) != JobScheduler.ResultSuccess)
                    logger.LogWarning("The job of the recaps could not be scheduled.");
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning("The recaps could not be scheduled ({ErrorType}).", exception.GetType().Name);
        }
    }
}
