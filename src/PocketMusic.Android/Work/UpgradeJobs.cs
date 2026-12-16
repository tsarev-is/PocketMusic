using Android.App.Job;
using Android.Content;
using Android.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.DataSafety.Reconciliation;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Upgrades;

namespace PocketMusic.Android.Work;

/// <summary>
/// The traffic Android counted for the app: yt-dlp runs under the same UID, so its processes and their redirects are in it.
/// </summary>
internal sealed class AndroidTrafficMeter : ITrafficMeter
{
    /// <inheritdoc />
    public long? TotalBytes
    {
        get
        {
            var uid = global::Android.OS.Process.MyUid();
            long received = TrafficStats.GetUidRxBytes(uid), sent = TrafficStats.GetUidTxBytes(uid);
            return received < 0 || sent < 0 ? null : received + sent;
        }
    }
}

/// <summary>
/// The power, the metered flag of the network, the heat and the access to the collection.
/// </summary>
internal sealed class AndroidUpgradeConditions(Context context, IAnalysisConditions device, BackgroundCalm calm) : IUpgradeConditions
{
    /// <inheritdoc />
    public bool Metered => Capabilities()?.HasCapability(NetCapability.NotMetered) != true;

    /// <inheritdoc />
    public UpgradeBlocker Blocker
    {
        get
        {
            if (!calm.HasPower)
                return UpgradeBlocker.Charging;
            if (!calm.MayWork)
                return UpgradeBlocker.InUse;
            using var capabilities = Capabilities();
            if (capabilities?.HasTransport(TransportType.Wifi) != true || !capabilities.HasCapability(NetCapability.Internet) || !capabilities.HasCapability(NetCapability.NotMetered))
                return UpgradeBlocker.Network;
            if (!device.CanRead)
                return UpgradeBlocker.Access;
            return device.Hot ? UpgradeBlocker.Heat : UpgradeBlocker.None;
        }
    }

    private NetworkCapabilities? Capabilities()
    {
        var manager = context.GetSystemService(Context.ConnectivityService) as ConnectivityManager;
        using var network = manager?.ActiveNetwork;
        return network is null ? null : manager?.GetNetworkCapabilities(network);
    }
}

/// <summary>
/// The ordinary system job of the upgrades (background-work, «Фоновая задача улучшений»): the power, battery not low, Wi-Fi without a tariff. It
/// is never a user-initiated transfer and playback does not start it.
/// </summary>
internal sealed class UpgradeJobs(Context context, IServiceProvider services, ILogger<UpgradeJobs> logger) : IUpgradeScheduler
{
    internal const int JobId = 7010;

    /// <inheritdoc />
    public void Schedule(TimeSpan delay)
    {
        if (context.GetSystemService(Context.JobSchedulerService) is not JobScheduler scheduler)
            return;
        lock (PowerJobs.Gate)
        {
            // A run that ends while the owner withdraws the consent does not bring the job back.
            if (services.GetRequiredService<ExternalServices>().QualityUpgrades is { Enabled: false, Ready.IsCompleted: true })
                return;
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
                logger.LogWarning("Android declined the job of the upgrades.");
        }
    }

    /// <inheritdoc />
    public void Cancel()
    {
        lock (PowerJobs.Gate)
            (context.GetSystemService(Context.JobSchedulerService) as JobScheduler)?.Cancel(JobId);
    }

    /// <summary>
    /// Runs the pilot once the library is open and its journal is settled.
    /// </summary>
    /// <param name="token">
    /// Cancelled when the system stops the job.
    /// </param>
    /// <returns>
    /// When to run again, or <see langword="null"/>.
    /// </returns>
    internal async Task<TimeSpan?> RunAsync(CancellationToken token)
    {
        if (!services.GetRequiredService<IStorageAccess>().HasCollectionAccess)
            return UpgradePilotWork.ConditionsRetry;
        await services.GetRequiredService<PocketMusic.Core.Library.Data.LibraryDbWriter>().Ready.WaitAsync(token).ConfigureAwait(false);
        await services.GetRequiredService<Reconciler>().Completion.WaitAsync(token).ConfigureAwait(false);
        return await services.GetRequiredService<UpgradePilotWork>().RunAsync(token).ConfigureAwait(false);
    }
}
