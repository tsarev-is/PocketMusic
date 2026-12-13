using Android.App.Job;
using Android.Content;
using AndroidX.Core.Content;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Android.Work;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Updates;
using PocketMusic.Settings;

namespace PocketMusic.Android.Updates;

/// <summary>
/// Registers the update of the app from its releases on GitHub.
/// </summary>
internal static class AppUpdateRegistration
{
    internal static void AddAppUpdates(this IServiceCollection services, Context context)
    {
        services.AddSingleton(provider => new AppUpdater(provider.GetRequiredService<OutboundHttpClientFactory>().CreateClient(),
            Path.Combine(context.CacheDir!.AbsolutePath, "updates"), provider.GetRequiredService<InstalledVersion>().Name,
            provider.GetRequiredService<INetworkStatus>(), provider.GetRequiredService<ExternalServices>(),
            provider.GetRequiredService<IAppSettings>(), provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<ILogger<AppUpdater>>()));
        services.AddSingleton<IAppInstaller, AndroidAppInstaller>();
        services.AddSingleton<AppUpdateViewModel>();
        services.AddSingleton<AppUpdateNotifications>();
    }
}

/// <summary>
/// Hands a package to the installer of the system. Android itself refuses a package signed with another key or of an older version.
/// </summary>
/// <param name="context">
/// The context of the app.
/// </param>
/// <param name="logger">
/// Log.
/// </param>
internal sealed class AndroidAppInstaller(Context context, ILogger<AndroidAppInstaller> logger) : IAppInstaller
{
    /// <inheritdoc />
    public bool Install(string package)
    {
        try
        {
            using var file = new Java.IO.File(package);
            using var uri = FileProvider.GetUriForFile(context, context.PackageName + ".diagnostics", file);
            using var intent = new Intent(Intent.ActionView);
            intent.SetDataAndType(uri, "application/vnd.android.package-archive");
            intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
            context.StartActivity(intent);
            return true;
        }
        catch (Exception exception) when (exception is ActivityNotFoundException or Java.Lang.SecurityException or Java.Lang.IllegalArgumentException)
        {
            logger.LogWarning("The installation of the update could not be opened ({ErrorType}).", exception.GetType().Name);
            return false;
        }
    }
}

/// <summary>
/// The daily check of a new version: a periodic job of <see cref="MaintenanceJobService"/> on an unmetered network.
/// </summary>
internal static class AppUpdateScheduler
{
    internal const int JobId = 7027;

    internal static void EnsureScheduled(Context context)
    {
        if (context.GetSystemService(Context.JobSchedulerService) is not JobScheduler scheduler || scheduler.GetPendingJob(JobId) is not null)
            return;

        using var component = new ComponentName(context, Java.Lang.Class.FromType(typeof(MaintenanceJobService)));
        using var builder = new JobInfo.Builder(JobId, component);
        builder.SetRequiredNetworkType(NetworkType.Unmetered);
        builder.SetRequiresBatteryNotLow(true);
        builder.SetPeriodic((long)TimeSpan.FromDays(1).TotalMilliseconds, (long)TimeSpan.FromHours(6).TotalMilliseconds);
        builder.SetPersisted(true);
        using var job = builder.Build()!;
        if (scheduler.Schedule(job) != JobScheduler.ResultSuccess)
            MainApplication.Services.GetRequiredService<ILogger<MaintenanceJobService>>().LogWarning("The check of app updates could not be scheduled.");
    }
}
