namespace PocketMusic.Core.Platform;

/// <summary>
/// The answer of the system to a request to run the downloads.
/// </summary>
public enum ScheduleResult
{
    /// <summary>
    /// The system accepted the job.
    /// </summary>
    Accepted,

    /// <summary>
    /// The system refused it (<c>RESULT_FAILURE</c> or an exception).
    /// </summary>
    Refused,

    /// <summary>
    /// The app is not visible: a user-initiated job cannot be started now; nothing was asked.
    /// </summary>
    NotVisible,
}

/// <summary>
/// The network condition a download job runs under.
/// </summary>
public enum DownloadNetwork
{
    /// <summary>
    /// Any network.
    /// </summary>
    Any,

    /// <summary>
    /// An unmetered network (Wi-Fi).
    /// </summary>
    Unmetered,
}

/// <summary>
/// Describes how the previous process ended when the platform still has its exit record.
/// </summary>
public enum DownloadProcessExit
{
    /// <summary>
    /// The platform has no usable exit record.
    /// </summary>
    Unknown,

    /// <summary>
    /// The owner stopped the app and must continue the download explicitly.
    /// </summary>
    OwnerStopped,

    /// <summary>
    /// The process was interrupted without a stop requested by the owner.
    /// </summary>
    Interrupted,
}

/// <summary>
/// Background work of the platform: explicit downloads are a user-initiated data transfer job.
/// </summary>
public interface IBackgroundWork
{
    /// <summary>
    /// Gets whether the download job is in the system queue (scheduled or running).
    /// </summary>
    bool IsDownloadJobPending { get; }

    /// <summary>
    /// Gets the previous process exit, independently of whether the scheduler retained the job.
    /// </summary>
    DownloadProcessExit PreviousDownloadProcessExit => DownloadProcessExit.Unknown;

    /// <summary>
    /// Asks the system to run the downloads. Called only from the visible app; does not wait for the executor.
    /// </summary>
    /// <param name="network">
    /// The network condition of the job.
    /// </param>
    /// <param name="estimatedBytes">
    /// The bytes the job is expected to transfer.
    /// </param>
    /// <returns>
    /// The answer of the system.
    /// </returns>
    ScheduleResult ScheduleDownloads(DownloadNetwork network, long estimatedBytes);

    /// <summary>
    /// Asks the system to run automatic downloads (those of subscriptions) as an ordinary background job on Wi-Fi, when the app is
    /// not visible and a user-initiated job cannot be started.
    /// </summary>
    /// <param name="estimatedBytes">
    /// The bytes the job is expected to transfer.
    /// </param>
    /// <returns>
    /// The answer of the system; <see cref="ScheduleResult.NotVisible"/> when the platform has no such job.
    /// </returns>
    ScheduleResult ScheduleAutomaticDownloads(long estimatedBytes) => ScheduleResult.NotVisible;

    /// <summary>
    /// Asks the system to finish the downloads whose files are on the phone already (the check, the tags, the collection): an ordinary job that
    /// waits for no network.
    /// </summary>
    /// <returns>
    /// The answer of the system; <see cref="ScheduleResult.NotVisible"/> when the platform has no such job.
    /// </returns>
    ScheduleResult ScheduleLocalDownloads() => ScheduleResult.NotVisible;

    /// <summary>
    /// Removes the download job from the system queue (nothing is left to download, or every job is paused).
    /// </summary>
    void CancelDownloads();
}

/// <summary>
/// The network the phone has now.
/// </summary>
public interface INetworkStatus
{
    /// <summary>
    /// Gets whether any network with internet is connected.
    /// </summary>
    bool IsConnected { get; }

    /// <summary>
    /// Gets whether the connected network is Wi-Fi, by its transport: the condition of «Только по Wi-Fi» for scheduling, for the outbound
    /// boundary and for a running transfer alike.
    /// </summary>
    bool IsUnmetered { get; }

    /// <summary>
    /// Gets whether the connected network has no tariff, whatever its transport: the condition of the quality upgrades. A Wi-Fi with a
    /// tariff does not have it, an unlimited mobile network or a cable does.
    /// </summary>
    bool IsTariffFree => IsUnmetered;

    /// <summary>
    /// Raised when the network changes.
    /// </summary>
    event EventHandler? Changed;
}

/// <summary>
/// The thermal state of the phone, for automatic work.
/// </summary>
public interface IThermalStatus
{
    /// <summary>
    /// Forecasts the thermal headroom (<c>PowerManager.getThermalHeadroom</c>): 1.0 means throttling starts.
    /// </summary>
    /// <param name="forecast">
    /// How far ahead.
    /// </param>
    /// <returns>
    /// The headroom, or <see langword="null"/> when the phone does not tell.
    /// </returns>
    float? Headroom(TimeSpan forecast);
}

/// <summary>
/// The result of probing a downloaded file.
/// </summary>
/// <param name="Decodes">
/// Whether an audio track was found and its first and last seconds decode.
/// </param>
/// <param name="DurationMs">
/// The duration of the container.
/// </param>
/// <param name="Code">
/// A technical code of a failed probe, for «Подробности».
/// </param>
public sealed record MediaProbe(bool Decodes, long? DurationMs, string? Code = null);

/// <summary>
/// Opens a downloaded file and decodes its beginning and end (Android: <c>MediaExtractor</c> and <c>MediaCodec</c>).
/// </summary>
public interface IMediaVerifier
{
    /// <summary>
    /// Probes a file.
    /// </summary>
    /// <param name="path">
    /// The file in staging.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the probe.
    /// </param>
    /// <returns>
    /// What the probe found.
    /// </returns>
    Task<MediaProbe> ProbeAsync(string path, CancellationToken cancellationToken);
}

/// <summary>
/// System screens the downloads send the owner to.
/// </summary>
public interface ISystemPanels
{
    /// <summary>
    /// Opens the system panel of the internet connection («Настройки сети»).
    /// </summary>
    void OpenNetworkSettings();
}
