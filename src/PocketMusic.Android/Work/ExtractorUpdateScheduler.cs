using Android.App.Job;
using Android.Content;
using Android.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Extractor;

namespace PocketMusic.Android.Work;

internal static class ExtractorUpdateScheduler
{
    internal const int JobId = 7002;

    internal static bool HasWifi(Context context)
    {
        var manager = (ConnectivityManager?)context.GetSystemService(Context.ConnectivityService);
        using var network = manager?.ActiveNetwork;
        using var capabilities = manager?.GetNetworkCapabilities(network);
        return capabilities?.HasTransport(TransportType.Wifi) == true;
    }

    public static void EnsureScheduled(Context context)
    {
        if (context.GetSystemService(Context.JobSchedulerService) is not JobScheduler scheduler
            || scheduler.GetPendingJob(JobId) is not null)
        {
            return;
        }

        using var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(MaintenanceJobService)));
        using var networkBuilder = new NetworkRequest.Builder();
        networkBuilder.AddTransportType(TransportType.Wifi);
        networkBuilder.AddCapability(NetCapability.NotMetered);
        using var network = networkBuilder.Build();
        using var builder = new JobInfo.Builder(JobId, component);
        builder.SetRequiredNetwork(network);
        // An explicit flex keeps the first job out of the initial launch's network activity.
        builder.SetPeriodic((long)ExtractorRuntime.CheckInterval.TotalMilliseconds, (long)ExtractorRuntime.CheckFlex.TotalMilliseconds);
        builder.SetPersisted(true);
        using var job = builder.Build()!;
        if (scheduler.Schedule(job) != JobScheduler.ResultSuccess)
            MainApplication.Services.GetRequiredService<ILogger<MaintenanceJobService>>()
                .LogWarning("The daily extractor update check could not be scheduled.");
    }
}
