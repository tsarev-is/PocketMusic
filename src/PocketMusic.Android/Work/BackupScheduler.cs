using Android.App.Job;
using Android.Content;

namespace PocketMusic.Android.Work;

/// <summary>
/// Schedules the nightly snapshot: <c>backup.daily</c>, every 24 hours with a flex of 6 hours, when the battery is not low,
/// kept across reboots (<c>RECEIVE_BOOT_COMPLETED</c>).
/// </summary>
internal static class BackupScheduler
{
    /// <summary>
    /// Identifier of the job.
    /// </summary>
    public const int BackupJobId = 7001;

    private const long Day = 24L * 60 * 60 * 1000;
    private const long Flex = 6L * 60 * 60 * 1000;

    /// <summary>
    /// Schedules the job when it is not scheduled yet; an existing job keeps its time.
    /// </summary>
    /// <param name="context">
    /// The application context.
    /// </param>
    public static void EnsureScheduled(Context context)
    {
        if (context.GetSystemService(Context.JobSchedulerService) is not JobScheduler scheduler || scheduler.GetPendingJob(BackupJobId) is not null)
        {
            return;
        }

        var service = new ComponentName(context, Java.Lang.Class.FromType(typeof(MaintenanceJobService)));
        var job = new JobInfo.Builder(BackupJobId, service)
            .SetPeriodic(Day, Flex)!
            .SetRequiresBatteryNotLow(true)!
            .SetPersisted(true)!
            .Build()!;
        scheduler.Schedule(job);
    }
}
