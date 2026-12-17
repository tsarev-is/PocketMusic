using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Background;

/// <summary>
/// The work the app does by itself, as «Фоновые процессы» shows it. The numbers are the numbers of the jobs: they do not change.
/// </summary>
public enum BackgroundProcess
{
    /// <summary>
    /// Makes the mixes.
    /// </summary>
    Editions = 0,

    /// <summary>
    /// Looks for music outside the collection and receives it ahead.
    /// </summary>
    NewMusic = 1,

    /// <summary>
    /// Looks for new releases and similar artists.
    /// </summary>
    Releases = 2,

    /// <summary>
    /// Looks for better copies of the downloaded albums.
    /// </summary>
    AlbumQuality = 3,

    /// <summary>
    /// Looks for the tracks of «Желаемое».
    /// </summary>
    Wishlist = 4,

    /// <summary>
    /// Refreshes the podcasts.
    /// </summary>
    Podcasts = 5,

    /// <summary>
    /// Analyzes the collection.
    /// </summary>
    Analysis = 6,

    /// <summary>
    /// Looks for a new version of the app.
    /// </summary>
    AppUpdate = 7,

    /// <summary>
    /// Looks for a new version of yt-dlp.
    /// </summary>
    Extractor = 8,

    /// <summary>
    /// Tidies untidy names and replaces poor covers.
    /// </summary>
    Tidy = 9,
}

/// <summary>
/// What came of the wish to run a process now.
/// </summary>
public enum BackgroundStart
{
    /// <summary>
    /// It starts.
    /// </summary>
    Started,

    /// <summary>
    /// It runs already.
    /// </summary>
    Running,

    /// <summary>
    /// It needs Wi-Fi.
    /// </summary>
    NoWifi,

    /// <summary>
    /// It leaves the network to the music that plays.
    /// </summary>
    Music,

    /// <summary>
    /// The system has refused it.
    /// </summary>
    Refused,
}

/// <summary>
/// How a process the owner has started ended.
/// </summary>
public enum BackgroundResult
{
    /// <summary>
    /// It did all it could now.
    /// </summary>
    Done,

    /// <summary>
    /// The rest goes on by itself, at its usual time.
    /// </summary>
    Later,

    /// <summary>
    /// It failed.
    /// </summary>
    Failed,
}

/// <summary>
/// Runs a process outside of its schedule, also when the app leaves the screen.
/// </summary>
public interface IBackgroundRunner
{
    /// <summary>
    /// Asks the system to run a process right now.
    /// </summary>
    /// <param name="process">
    /// The process.
    /// </param>
    /// <returns>
    /// Whether the system has agreed.
    /// </returns>
    bool Run(BackgroundProcess process);
}

/// <summary>
/// The processes the owner starts by hand.
/// </summary>
/// <param name="runner">
/// Runs them.
/// </param>
/// <param name="network">
/// The network.
/// </param>
/// <param name="playing">
/// Whether music plays.
/// </param>
public sealed class BackgroundProcesses(IBackgroundRunner runner, INetworkStatus network, IPlayingTracks playing)
{
    private readonly HashSet<BackgroundProcess> _running = [];

    /// <summary>
    /// Raised on any thread when a process has ended.
    /// </summary>
    public event Action<BackgroundProcess, BackgroundResult>? Finished;

    /// <summary>
    /// Starts a process unless something stands in its way.
    /// </summary>
    /// <param name="process">
    /// The process.
    /// </param>
    /// <returns>
    /// What came of it.
    /// </returns>
    public BackgroundStart Start(BackgroundProcess process)
    {
        if (UsesNetwork(process) && network is not { IsConnected: true, IsUnmetered: true })
        {
            return BackgroundStart.NoWifi;
        }

        if (WaitsForSilence(process) && playing.IsPlaying)
        {
            return BackgroundStart.Music;
        }

        lock (_running)
        {
            if (!_running.Add(process))
            {
                return BackgroundStart.Running;
            }
        }

        if (runner.Run(process))
        {
            return BackgroundStart.Started;
        }

        lock (_running)
        {
            _running.Remove(process);
        }

        return BackgroundStart.Refused;
    }

    /// <summary>
    /// Tells how a process ended.
    /// </summary>
    /// <param name="process">
    /// The process.
    /// </param>
    /// <param name="result">
    /// How it ended.
    /// </param>
    public void End(BackgroundProcess process, BackgroundResult result)
    {
        lock (_running)
        {
            _running.Remove(process);
        }

        Finished?.Invoke(process, result);
    }

    private static bool UsesNetwork(BackgroundProcess process) => process is not (BackgroundProcess.Editions or BackgroundProcess.Analysis);

    private static bool WaitsForSilence(BackgroundProcess process) => UsesNetwork(process) && process is not (BackgroundProcess.AppUpdate or BackgroundProcess.Extractor);
}
