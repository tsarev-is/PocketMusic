using Microsoft.Extensions.Logging;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Platform;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Soulseek;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// The owner's side of the downloads: adds them, pauses, continues, cancels, retries, chooses copies, and asks the system to
/// run the executor (only from the visible app). At the start of the app it tells «Стоп» of the owner from a restart by the
/// system.
/// </summary>
public sealed class DownloadCoordinator
{
    /// <summary>
    /// The setting «Только по Wi-Fi» of the header of «Загрузки».
    /// </summary>
    public const string WifiOnlyKey = "downloads.wifi-only";

    // The switches the sources had of their own up to 0.9.0.
    private static readonly string[] OldWifiOnlyKeys = ["source.soundcloud.wifi-only", "source.bandcamp.wifi-only"];

    private readonly DownloadJobStore _store;
    private readonly Analysis.DecodeGuard? _decodes;
    private readonly DownloadRunner _runner;
    private readonly IBackgroundWork _work;
    private readonly INetworkStatus _network;
    private readonly IStorageAccess _storage;
    private readonly IDownloadFiles _files;
    private readonly IAppDirectories _directories;
    private readonly IAppSettings _settings;
    private readonly ILogger<DownloadCoordinator> _logger;
    private readonly Lock _gate = new();
    private Task? _reconciled;
    // The jobs the owner stopped with the last process, kept until every one of them is written: the first write takes the evidence away.
    private List<long>? _stoppedByOwner;
    private Task? _wifiRule;

    /// <summary>
    /// Creates the coordinator.
    /// </summary>
    /// <param name="store">
    /// The jobs.
    /// </param>
    /// <param name="runner">
    /// The executor of this process.
    /// </param>
    /// <param name="work">
    /// The system job of the downloads.
    /// </param>
    /// <param name="network">
    /// The network now.
    /// </param>
    /// <param name="storage">
    /// The access to the collection.
    /// </param>
    /// <param name="files">
    /// Staging operations.
    /// </param>
    /// <param name="directories">
    /// Private folders.
    /// </param>
    /// <param name="settings">
    /// Keeps «Только по Wi-Fi».
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    /// <param name="services">
    /// The switches of the sources the whole app shares, so that a switch turned here is heard by every screen; a private copy over
    /// <paramref name="settings"/> when <see langword="null"/>.
    /// </param>
    public DownloadCoordinator(DownloadJobStore store, DownloadRunner runner, IBackgroundWork work, INetworkStatus network,
        IStorageAccess storage, IDownloadFiles files, IAppDirectories directories, IAppSettings settings, ILogger<DownloadCoordinator> logger,
        Metadata.Outbound.ExternalServices? services = null, SoulseekSession? soulseek = null,
        Analysis.DecodeGuard? decodes = null)
    {
        _decodes = decodes;
        _store = store;
        _runner = runner;
        _work = work;
        _network = network;
        _storage = storage;
        _files = files;
        _directories = directories;
        _settings = settings;
        _sources = services ?? new(settings);
        _soulseek = soulseek;
        _logger = logger;
        // The job without a network leaves a track to the ordinary one when its cached copy could not be taken.
        runner.LeftToNetwork = () => ScheduleAsync();
        foreach (var key in OldWifiOnlyKeys.Where(k => settings.Get(k) == "on"))
        {
            settings.Set(WifiOnlyKey, "on");
            settings.Set(key, "off");
        }
    }

    /// <summary>
    /// Gets the jobs.
    /// </summary>
    public DownloadJobStore Store => _store;

    /// <summary>
    /// Gets the switches of the sources.
    /// </summary>
    public Metadata.Outbound.ExternalServices Sources => _sources;

    /// <summary>
    /// Gets whether the downloads of every source wait for Wi-Fi («Только по Wi-Fi», off by default).
    /// </summary>
    public bool WifiOnly => _settings.Get(WifiOnlyKey) == "on";

    /// <summary>
    /// Raised on any thread when <see cref="WifiOnly"/> was set.
    /// </summary>
    public event Action? WifiOnlyChanged;

    private readonly Metadata.Outbound.ExternalServices _sources;
    private readonly SoulseekSession? _soulseek;

    /// <summary>
    /// Whether downloads from either YouTube host are enabled.
    /// </summary>
    public bool YouTubeEnabled => _sources.IsEnabled(Metadata.Outbound.OutboundProvider.YouTube);

    /// <summary>
    /// Applies the shared source preference and updates affected jobs.
    /// </summary>
    public Task SetYouTubeAsync(bool enabled) => SetSourceAsync(Metadata.Outbound.OutboundProvider.YouTube, enabled);

    /// <summary>
    /// Whether Bandcamp is enabled.
    /// </summary>
    public bool BandcampEnabled => _sources.IsEnabled(Metadata.Outbound.OutboundProvider.Bandcamp);

    /// <summary>
    /// Changes the Bandcamp preference and updates waiting jobs.
    /// </summary>
    public Task SetBandcampAsync(bool enabled) => SetSourceAsync(Metadata.Outbound.OutboundProvider.Bandcamp, enabled);

    private async Task SetSourceAsync(Metadata.Outbound.OutboundProvider provider, bool enabled)
    {
        _sources.SetEnabled(provider, enabled);
        var jobs = (await _store.GetQueueAsync().ConfigureAwait(false))
            .Where(j => j.IsWorkItem && provider switch
            {
                Metadata.Outbound.OutboundProvider.Bandcamp => j.Source == SourceIds.Bandcamp,
                Metadata.Outbound.OutboundProvider.SoundCloud => j.Source == SoundCloudSource,
                _ => j.Source is "YouTube" or "YouTubeMusic",
            }).ToList();
        if (enabled)
            await _store.ApplyManyAsync(jobs.Where(j => j.Reason == DownloadReason.SourceDisabled).Select(j => j.Id), DownloadTrigger.Unblock).ConfigureAwait(false);
        else
        {
            var waiting = await _store.ApplyManyAsync(jobs.Where(j => j.StagedFile is null &&
                j.State is DownloadState.Queued or DownloadState.Resolving or DownloadState.Downloading or DownloadState.WaitingForNetwork).Select(j => j.Id),
                DownloadTrigger.WaitForUser, DownloadReason.SourceDisabled).ConfigureAwait(false);
            await _runner.ReleaseAsync(waiting.Select(j => j.Id).ToList()).ConfigureAwait(false);
        }
        await ScheduleAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Adds a download the owner asked for and asks the system to run it.
    /// </summary>
    /// <param name="request">
    /// The download.
    /// </param>
    /// <param name="automatic">
    /// Whether the app itself started the download: nobody is asked about the mobile network then.
    /// </param>
    /// <returns>
    /// The root job; an unfinished job for the same item is returned instead of a second one.
    /// </returns>
    public async Task<long> EnqueueAsync(DownloadRequest request, bool automatic = false)
    {
        var prepared = await WithPreferencesAsync(request).ConfigureAwait(false);
        var (id, created) = await _store.EnqueueAsync(prepared).ConfigureAwait(false);
        // The nightly check may have found this copy already: the press of the owner does not wait for the night.
        if (!created && !automatic)
            await TakeOverAsync(id, prepared.WifiOnly).ConfigureAwait(false);
        await _runner.StageCachedAsync(id).ConfigureAwait(false);
        await ScheduleAsync().ConfigureAwait(false);
        // An album or a discography was confirmed on a sheet that has its own switch of the Wi-Fi rule.
        if (!automatic && request.Kind == DownloadKind.Track)
            await ReportHeldAsync(id).ConfigureAwait(false);
        return id;
    }

    /// <summary>
    /// Raised when a download the owner has just asked for waits for Wi-Fi while the phone is on a mobile network.
    /// </summary>
    public event Action<long>? HeldForWifi;

    private async Task ReportHeldAsync(long id)
    {
        if (await IsHeldForWifiAsync(id).ConfigureAwait(false))
            HeldForWifi?.Invoke(id);
    }

    /// <summary>
    /// Tells whether a download waits only because of «Только по Wi-Fi»: the mobile network could take it now.
    /// </summary>
    /// <param name="id">
    /// The root job.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when <see cref="AllowMobileAsync"/> would start it.
    /// </returns>
    public async Task<bool> IsHeldForWifiAsync(long id) =>
        await _store.GetAsync(id).ConfigureAwait(false) is { IsUpgrade: false, RunsAtNight: false, StagedFile: null } job
        && job.Discography?.Subscription != true
        && job.State is DownloadState.Queued or DownloadState.Resolving or DownloadState.WaitingForNetwork
        && _runner.BlockerOf(job) == DownloadReason.WifiRequired;

    /// <summary>
    /// Queues a download of automatic work only when its condition still holds in the transaction that queues it.
    /// </summary>
    /// <param name="request">
    /// The download.
    /// </param>
    /// <param name="guard">
    /// Reads the condition in the transaction.
    /// </param>
    /// <param name="queued">
    /// Writes what follows from the queued root job in the same transaction.
    /// </param>
    /// <returns>
    /// The root job, or <see langword="null"/> when the condition no longer held.
    /// </returns>
    internal async Task<long?> EnqueueGuardedAsync(DownloadRequest request, Func<SqliteConnection, bool> guard, Action<SqliteConnection, long> queued)
    {
        var id = await _store.EnqueueGuardedAsync(await WithPreferencesAsync(request).ConfigureAwait(false), guard, queued).ConfigureAwait(false);
        if (id is not null)
            await ScheduleAsync().ConfigureAwait(false);
        return id;
    }

    internal async Task<long> EnqueueWishlistAsync(DownloadRequest request, long wishlistId)
    {
        var prepared = await WithPreferencesAsync(request).ConfigureAwait(false);
        var id = await _store.EnqueueWishlistAsync(prepared, wishlistId).ConfigureAwait(false);
        await TakeOverAsync(id, prepared.WifiOnly).ConfigureAwait(false);
        await _runner.StageCachedAsync(id).ConfigureAwait(false);
        await ScheduleAsync().ConfigureAwait(false);
        return id;
    }

    /// <summary>
    /// Queues a find of the nightly recheck; only its pass runs it, so the system is asked for nothing.
    /// </summary>
    internal async Task<(long Id, bool Created)?> EnqueueRecheckAsync(DownloadRequest request, WishlistItem wish, long grant, Func<SqliteConnection, bool> hasRoom,
        Action<SqliteConnection> take) =>
        await _store.EnqueueRecheckAsync(await WithPreferencesAsync(request).ConfigureAwait(false), wish, grant, hasRoom, take).ConfigureAwait(false);

    internal async Task EnqueueRepairAsync(long fileId, string path, string originalHash, CancellationToken token)
    {
        await WifiRuleAsync().ConfigureAwait(false);
        if (await _store.EnqueueRepairAsync(fileId, path, originalHash, WithPreferences, token).ConfigureAwait(false))
            await ScheduleAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Queues a replacement candidate for an existing track («Найти копию лучше», a manual or background upgrade). The job
    /// downloads into staging, checks the file and hands it to the logical replacement journal; the track is never duplicated.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="expected">
    /// The version of its primary file the decision was made against.
    /// </param>
    /// <param name="kind">
    /// <see cref="FileSwapKind.Manual"/>; upgrade candidates arrive with their privacy grant in quality upgrades.
    /// </param>
    /// <param name="request">
    /// The source of the candidate.
    /// </param>
    /// <param name="token">
    /// Stops the wait for the database.
    /// </param>
    /// <param name="created">
    /// Runs in the transaction that creates the job (not for a job found unfinished), before the job can run.
    /// </param>
    /// <param name="automatic">
    /// The number of the permission of «Заменять автоматически» for a copy nobody pressed for; it must be the stored one.
    /// </param>
    /// <param name="guard">
    /// What the decision still needs, asked in the transaction that would create the job: nothing is queued when it fails.
    /// </param>
    /// <param name="overtaken">
    /// Names further jobs the copy takes the place of, asked in that transaction after every check: they stop with it.
    /// </param>
    /// <returns>
    /// The job, or <see langword="null"/> when the track or its primary file changed since the decision, or the guard failed: nothing is
    /// downloaded.
    /// </returns>
    public async Task<long?> EnqueueReplacementAsync(long trackId, FileSwapVersion expected, FileSwapKind kind, DownloadRequest request,
        CancellationToken token = default, Action<Microsoft.Data.Sqlite.SqliteConnection, long>? created = null, long? automatic = null,
        Func<Microsoft.Data.Sqlite.SqliteConnection, bool>? guard = null,
        Func<Microsoft.Data.Sqlite.SqliteConnection, IReadOnlyList<long>>? overtaken = null)
    {
        // A copy of «Заменять автоматически» carries its permission and waits for the background work, which runs it.
        var mark = automatic is null ? created : (c, job) =>
        {
            DownloadJobStore.MarkAutoReplace(c, job);
            created?.Invoke(c, job);
        };
        // The copy the owner chose comes first: an upgrade of the same track that is still on its way stops, and so does a copy that would
        // wait for the night in its place («Заменять автоматически», a find of the nightly recheck).
        var retired = new List<DownloadJob>();
        var queued = await _store.EnqueueReplacementAsync(trackId, expected, kind, await WithPreferencesAsync(request).ConfigureAwait(false), mark, token,
            automatic, DownloadJobStore.AutoReplaceOperation, guard, retired, overtaken).ConfigureAwait(false);
        await LetGoAsync(retired).ConfigureAwait(false);
        if (queued is { Created: true } && automatic is null)
            await ScheduleAsync().ConfigureAwait(false);
        return queued?.Id;
    }

    /// <summary>
    /// Stops every copy of the automatic replacement whose permission is withdrawn: its process ends and its staged bytes go, the files of the
    /// album or the track stay.
    /// </summary>
    /// <returns>
    /// How many stopped.
    /// </returns>
    internal async Task<int> WithdrawAutoReplacementsAsync() =>
        await WithdrawAsync(await _store.AutoReplacementsToWithdrawAsync().ConfigureAwait(false)).ConfigureAwait(false);

    /// <summary>
    /// Withdraws the unfinished replacement candidates of a track («Замена отозвана»). A candidate the journal already holds is
    /// settled by the journal; every other one stops without further requests and its staging is deleted.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="token">
    /// Stops the wait for the database.
    /// </param>
    /// <returns>
    /// The number of cancelled candidates.
    /// </returns>
    public async Task<int> RevokeReplacementsAsync(long trackId, CancellationToken token = default)
    {
        return await WithdrawAsync(await _store.ReplacementsOfAsync(trackId, token).ConfigureAwait(false)).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops every upgrade whose permission is withdrawn: its process ends, its staged bytes go, the file of the track stays.
    /// </summary>
    /// <returns>
    /// How many stopped.
    /// </returns>
    internal async Task<int> WithdrawUpgradesAsync() =>
        await WithdrawAsync(await _store.UpgradesToWithdrawAsync().ConfigureAwait(false)).ConfigureAwait(false);

    /// <summary>
    /// Stops one upgrade and deletes its staged bytes.
    /// </summary>
    /// <param name="id">
    /// The job.
    /// </param>
    /// <returns>
    /// How many stopped.
    /// </returns>
    internal Task<int> WithdrawUpgradeAsync(long id) => WithdrawAsync([id]);

    /// <summary>
    /// Stops every find of the nightly recheck whose permission is withdrawn: its process ends and its staged bytes go. What is already in
    /// the collection, and a file that waits for the owner in «Нужна проверка», stay.
    /// </summary>
    /// <returns>
    /// How many stopped.
    /// </returns>
    internal async Task<int> WithdrawRechecksAsync()
    {
        var jobs = await _store.RechecksToWithdrawAsync().ConfigureAwait(false);
        foreach (var job in jobs)
            await StopRecheckAsync(job).ConfigureAwait(false);
        return jobs.Count;
    }

    /// <summary>
    /// Stops one find of the nightly recheck and deletes its staged bytes.
    /// </summary>
    internal async Task StopRecheckAsync(DownloadJob job)
    {
        if (job.IsReplacement)
        {
            await WithdrawAsync([job.Id]).ConfigureAwait(false);
            return;
        }

        var tree = await TreeAsync(job.Id).ConfigureAwait(false);
        var others = tree.Where(j => j is { IsWorkItem: true, IsTerminal: false, RunsAtNight: false }).ToList();
        if (others.Count == 0)
        {
            await CancelAsync(job.Id).ConfigureAwait(false);
            return;
        }

        // A track of the album waits in «Нужна проверка», or the owner took it over: only what still belongs to the recheck stops, and the
        // files of the others stay.
        var changed = await _store.ApplyManyAsync(tree.Where(j => j is { IsWorkItem: true, IsTerminal: false, RunsAtNight: true }).Select(j => j.Id),
            DownloadTrigger.Cancel, update: j => j with { StagedFile = null, Speed = null }).ConfigureAwait(false);
        await _store.ReleaseFromRecheckAsync(job.Id).ConfigureAwait(false);
        await _runner.ReleaseAsync(changed.Select(j => j.Id).ToList()).ConfigureAwait(false);
        var root = DownloadStaging.Of(_directories.StagingDirectory, job.Id);
        foreach (var track in changed)
        {
            // The folder of the album holds the files of the others too; the folder of the track is named by its copy or its place.
            var folder = track.StagingPath is { } own && own != root ? own : null;
            foreach (var path in new[] { folder, DownloadStaging.Of(_directories.StagingDirectory, track.Id),
                track.SourceId is { } copy ? Path.Combine(root, copy) : null, track.ItemIndex is { } index
                    ? Path.Combine(root, index.ToString(System.Globalization.CultureInfo.InvariantCulture)) : null }.OfType<string>().Distinct())
            {
                if (!others.Any(other => other.StagedFile?.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.Ordinal) == true))
                    DeleteQuietly(path);
            }
        }
    }

    /// <summary>
    /// «Продолжить сейчас» of a find of the nightly recheck: it becomes an ordinary download of the owner and does not wait for the night.
    /// </summary>
    /// <param name="id">
    /// The job.
    /// </param>
    /// <returns>
    /// A task that completes when the job is queued.
    /// </returns>
    public async Task ContinueNowAsync(long id)
    {
        await TakeOverAsync(id).ConfigureAwait(false);
        await ScheduleAsync(force: true).ConfigureAwait(false);
    }

    /// <summary>
    /// «Добавить в библиотеку» of a nightly find that came as another recording: the owner listened and wants it.
    /// </summary>
    /// <param name="id">
    /// The job.
    /// </param>
    /// <returns>
    /// A task that completes when the staged file goes on to its publication.
    /// </returns>
    public async Task AcceptMismatchAsync(long id)
    {
        if (await _store.GetAsync(id).ConfigureAwait(false) is not { State: DownloadState.WaitingForUser, Reason: DownloadReason.RecheckMismatch })
            return;
        await ReconcileAtStartAsync().ConfigureAwait(false);
        // The length the source told does not count any more; the file is still decoded before it is published.
        await _store.ApplyAsync(id, DownloadTrigger.Unblock, update: j => j with { ExpectedDurationMs = null, ErrorDetail = null }).ConfigureAwait(false);
        await ScheduleAsync().ConfigureAwait(false);
    }

    // A press of the owner on a nightly find makes it an ordinary download, with the network rule of the press or of the owner's downloads.
    private async Task TakeOverAsync(long id, bool? wifiOnly = null)
    {
        // The check of the start judges the queue of the owner as the last process left it: what is taken over now is not a part of it.
        await ReconcileAtStartAsync().ConfigureAwait(false);
        // A file a killed process left may be in the collection already: its journal is asked first.
        await _runner.RecoverRecheckAsync(id).ConfigureAwait(false);
        var taken = await _store.TakeOverAsync(id, wifiOnly ?? WifiOnly, GoesOn).ConfigureAwait(false);
        // The nightly pass lets go of what it downloads for the work of the owner; only then the job is in the queue and can be scheduled.
        await _runner.GiveWayAsync(taken.Select(j => j.Id).ToList()).ConfigureAwait(false);
    }

    // How a job taken over from the nightly pass goes on: one its process works on is left to it.
    private DownloadTrigger? GoesOn(DownloadJob job) => job.State switch
    {
        DownloadState.WaitingForNetwork => DownloadTrigger.NetworkBack,
        DownloadState.WaitingForUser when IsCauseGone(job) => DownloadTrigger.Unblock,
        _ when DownloadStateMachine.IsActive(job.State) && job.StagedFile is null && !_runner.IsBusy(job.Id) => DownloadTrigger.Recover,
        _ => null,
    };

    // Whether what a job waits for the owner with is over without them.
    private bool IsCauseGone(DownloadJob job) => job.Reason switch
    {
        DownloadReason.FileAccessRequired => _storage.HasCollectionAccess,
        DownloadReason.LowSpace => HasSpaceFor(job),
        DownloadReason.SourceDisabled => SourceEnabled(job.Source),
        _ => false,
    };

    // Stops replacement candidates; the reason they end with is «Замена отозвана» unless the caller names why (its source was switched off).
    internal async Task<int> WithdrawAsync(IReadOnlyList<long> ids, DownloadReason reason = DownloadReason.TargetRevoked)
    {
        var cancelled = new List<DownloadJob>();
        foreach (var id in ids)
        {
            if (await _store.CancelReplacementAsync(id, reason, check: false).ConfigureAwait(false) is { } job)
                cancelled.Add(job);
        }
        await LetGoAsync(cancelled).ConfigureAwait(false);
        return cancelled.Count;
    }

    // The processes of the cancelled candidates end, then their staged bytes go.
    private async Task LetGoAsync(IReadOnlyList<DownloadJob> cancelled)
    {
        if (cancelled.Count == 0)
            return;
        await _runner.ReleaseAsync(cancelled.Select(j => j.Id).ToList()).ConfigureAwait(false);
        foreach (var job in cancelled)
            DeleteQuietly(job.StagingPath ?? DownloadStaging.Of(_directories.StagingDirectory, job.Id));
    }

    private async Task<DownloadRequest> WithPreferencesAsync(DownloadRequest request)
    {
        await WifiRuleAsync().ConfigureAwait(false);
        return WithPreferences(request);
    }

    private DownloadRequest WithPreferences(DownloadRequest request)
    {
        request = WithBandcampPreferences(request);
        return request with { WifiOnly = request.WifiOnly || request.Item.Discography is null && WifiOnly };
    }

    private DownloadRequest WithBandcampPreferences(DownloadRequest request)
    {
        if (request.Children is { Count: > 0 } children)
            request = request with { Children = children.Select(WithBandcampPreferences).ToList() };
        if (request.Item.Source != SourceIds.Bandcamp)
            return request;
        var item = request.Item;
        if (!BandcampEnabled && item.InitialReason == DownloadReason.None && request.Kind == DownloadKind.Track)
            item = item with { InitialReason = DownloadReason.SourceDisabled };
        return request with { Item = item };
    }

    /// <summary>
    /// Receives a shared link and returns its collected track when a download is unnecessary.
    /// </summary>
    public async Task<long?> ReceiveLinkAsync(DownloadLink link)
    {
        // A link this phone sent itself: the file is here.
        if (link.Soulseek is { } file && _soulseek is not null && await _soulseek.OwnTrackAsync(file).ConfigureAwait(false) is { } own)
            return own;
        await WifiRuleAsync().ConfigureAwait(false);
        var (id, track) = await _store.ReceiveLinkAsync(link.Request(YouTubeEnabled, SoundCloudEnabled) with { WifiOnly = WifiOnly }).ConfigureAwait(false);
        // As in EnqueueAsync: the copy may wait for the night.
        if (id is { } found)
        {
            await TakeOverAsync(found).ConfigureAwait(false);
            await _runner.StageCachedAsync(found).ConfigureAwait(false);
        }

        if (track is null && link.Soulseek is not null && _soulseek?.CanUse == false)
            // The job says what it waits for and goes on after «Soulseek» is on and signed in.
            await RefreshSoulseekJobsAsync().ConfigureAwait(false);
        else if (track is null)
            await ScheduleAsync().ConfigureAwait(false);
        if (id is { } job)
            await ReportHeldAsync(job).ConfigureAwait(false);
        return track;
    }

    /// <summary>
    /// «Пауза» of a job and its tracks.
    /// </summary>
    /// <param name="id">
    /// The job.
    /// </param>
    /// <returns>
    /// A task that completes when the jobs are paused.
    /// </returns>
    public async Task PauseAsync(long id)
    {
        var tree = await TreeAsync(id).ConfigureAwait(false);
        var changed = await _store.ApplyManyAsync(tree.Where(j => j.IsWorkItem).Select(j => j.Id), DownloadTrigger.Pause)
            .ConfigureAwait(false);
        await _runner.ReleaseAsync(changed.Select(j => j.Id).ToList()).ConfigureAwait(false);
    }

    /// <summary>
    /// «Продолжить» of a job and its tracks: continues from the saved partial data.
    /// </summary>
    /// <param name="id">
    /// The job.
    /// </param>
    /// <returns>
    /// A task that completes when the jobs are queued.
    /// </returns>
    public async Task ResumeAsync(long id)
    {
        await TakeOverAsync(id).ConfigureAwait(false);
        var tree = await TreeAsync(id).ConfigureAwait(false);
        await _store.ApplyManyAsync(tree.Where(j => j.IsWorkItem).Select(j => j.Id), DownloadTrigger.Resume).ConfigureAwait(false);
        await ScheduleAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// «Пауза всех»: every unfinished job.
    /// </summary>
    /// <returns>
    /// A task that completes when the jobs are paused.
    /// </returns>
    public async Task PauseAllAsync()
    {
        var jobs = await _store.GetQueueAsync().ConfigureAwait(false);
        var changed = await _store.ApplyManyAsync(
            jobs.Where(j => j.IsWorkItem && DownloadStateMachine.IsUnfinished(j.State) && j.State != DownloadState.Paused).Select(j => j.Id),
            DownloadTrigger.Pause).ConfigureAwait(false);
        // A publishing track is past the commit point and ends in the collection by itself; everything else waits for «Продолжить».
        await _runner.ReleaseAsync(changed.Select(j => j.Id).ToList()).ConfigureAwait(false);
    }

    /// <summary>
    /// «Продолжить все»: lifts only the pauses of the owner (manual and «Стоп»), not the waits.
    /// </summary>
    /// <returns>
    /// A task that completes when the jobs are queued.
    /// </returns>
    public Task ResumeAllAsync() => ResumeWhereAsync(j => j.StopKind is StopKind.UserPause or StopKind.UserStop);

    /// <summary>
    /// «Продолжить» of the banner «Загрузки приостановлены»: the jobs stopped by «Стоп» continue from their partial data.
    /// </summary>
    /// <returns>
    /// A task that completes when the jobs are queued.
    /// </returns>
    public Task ContinueAfterStopAsync() => ResumeWhereAsync(j => j.StopKind == StopKind.UserStop);

    /// <summary>
    /// «Отменить»: the unfinished tracks of the job are cancelled and their staging is deleted; imported tracks stay.
    /// </summary>
    /// <param name="id">
    /// The job.
    /// </param>
    /// <returns>
    /// A task that completes when the jobs are cancelled.
    /// </returns>
    public async Task CancelAsync(long id)
    {
        var tree = await TreeAsync(id).ConfigureAwait(false);
        var tracks = tree.Where(j => j.IsWorkItem && !j.IsTerminal).ToList();
        var released = new List<long>();
        if (tree.FirstOrDefault(j => j.Id == id) is { IsWorkItem: false } root)
        {
            released.Add(root.Id);
            // The parent first: once cancelled it stays cancelled, so tracks already imported do not turn it into «Готово».
            await _store.ApplyAsync(root.Id, DownloadTrigger.Cancel).ConfigureAwait(false);
        }

        var changed = await _store.ApplyManyAsync(tracks.Select(j => j.Id), DownloadTrigger.Cancel,
            update: j => j with { StagedFile = null, Speed = null }).ConfigureAwait(false);

        // Staging is deleted only after the processes that held these tracks have ended: a live extractor or a check under way
        // could still write there. A track already publishing was not cancelled (the commit point) and keeps its files.
        // A track whose cancel was refused (it is publishing) is not waited for.
        released.AddRange(changed.Select(j => j.Id));
        await _runner.ReleaseAsync(released).ConfigureAwait(false);
        foreach (var job in changed)
        {
            DeleteQuietly(job.StagingPath ?? DownloadStaging.Of(_directories.StagingDirectory, job.Id));
        }

        // A row read before its candidate went to «Нужна проверка» may still be cancelled: the journal's staged copy stays.
        if (changed.Count == tracks.Count && tree.All(j => !j.IsWorkItem || j.IsTerminal || tracks.Contains(j))
            && !await _store.JournalHoldsStagingAsync(tree.Select(j => j.Id)).ConfigureAwait(false))
        {
            DeleteQuietly(DownloadStaging.Of(_directories.StagingDirectory, id));
        }
    }

    /// <summary>
    /// Counts the tracks a cancel would stop, for the confirmation «Не скачано 7 треков».
    /// </summary>
    /// <param name="id">
    /// The album or discography.
    /// </param>
    /// <returns>
    /// The unfinished tracks below the job.
    /// </returns>
    public async Task<int> CountUnfinishedAsync(long id)
    {
        var tree = await TreeAsync(id).ConfigureAwait(false);
        return tree.FirstOrDefault(j => j.Id == id) is { Kind: DownloadKind.Discography, Discography: not null }
            ? tree.Count(j => j.ParentId == id && j.State != DownloadState.Imported)
            : tree.Count(j => j.IsWorkItem && !j.IsTerminal && j.State != DownloadState.Failed);
    }

    /// <summary>
    /// «Повторить»: a failed track is queued again; for an album, a link or a discography only the tracks that failed or were
    /// cancelled are queued again («Повторить альбом»), imported tracks are never downloaded again.
    /// </summary>
    /// <param name="id">
    /// The job.
    /// </param>
    /// <returns>
    /// A task that completes when the jobs are queued.
    /// </returns>
    public async Task RetryAsync(long id)
    {
        var tree = await TreeAsync(id).ConfigureAwait(false);
        if (tree.FirstOrDefault(j => j.Id == id) is not { } job)
        {
            return;
        }

        await TakeOverAsync(id).ConfigureAwait(false);
        if (job.IsWorkItem)
        {
            // «Повторить» after «Проверка прервалась» is the owner's consent to decode the kept file again.
            if (job is { Reason: DownloadReason.CheckInterrupted, StagedFile: { } staged }) _decodes?.Release(staged);
            await _store.ApplyAsync(id, DownloadTrigger.Retry).ConfigureAwait(false);
        }
        else
        {
            await _store.RetryMissingAsync(id).ConfigureAwait(false);
        }

        await ScheduleAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// The owner chose a copy in «Нужен ваш выбор»: the job downloads exactly this copy.
    /// </summary>
    /// <param name="id">
    /// The job.
    /// </param>
    /// <param name="candidate">
    /// The chosen copy.
    /// </param>
    /// <returns>
    /// A task that completes when the job is queued.
    /// </returns>
    public async Task ChooseAsync(long id, DownloadCandidate candidate)
    {
        await TakeOverAsync(id).ConfigureAwait(false);
        // The chosen copy is its own download: its address, its source and its ID (the outbound request and the provenance of
        // the file name it), and none of the partial data of another copy.
        var transition = await _store.ApplyAsync(id, DownloadTrigger.Chosen, update: j => j with
        {
            CandidateRef = candidate.Url ?? candidate.Ref,
            Source = candidate.Source,
            SourceId = DownloadCandidates.SourceIdOf(candidate) ?? j.SourceId,
            Artwork = j.Artwork is { } artwork ? artwork with { Thumbnails = null } : null,
            // A copy of Bandcamp is read from the page of its release.
            Link = candidate.PageId is { } page ? (j.Link ?? new(LinkType.Track)) with { BandId = page, ReleaseId = candidate.ReleaseId } : j.Link,
            Url = candidate.Url ?? j.Url,
            ExpectedDurationMs = j.Discography is not null ? j.ExpectedDurationMs : candidate.DurationMs ?? j.ExpectedDurationMs,
            Quality = candidate.Quality ?? j.Quality,
            FormatId = null,
            BytesDone = 0,
            BytesTotal = null,
            StagedFile = null,
        }).ConfigureAwait(false);
        if (transition is { Accepted: true, Job.StagingPath: { } staging })
        {
            DeleteQuietly(staging);
        }

        await ScheduleAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// The owner signed in to a source: the jobs that waited for it («Нужен вход») continue.
    /// </summary>
    /// <param name="source">
    /// The source, as the jobs name it.
    /// </param>
    /// <returns>
    /// A task that completes when the jobs are queued.
    /// </returns>
    public async Task SignedInAsync(string source)
    {
        var jobs = await _store.GetQueueAsync().ConfigureAwait(false);
        await _store.ApplyManyAsync(
            jobs.Where(j => j.IsWorkItem && j.State == DownloadState.WaitingForUser && j.Reason == DownloadReason.SignInRequired
                && string.Equals(j.Source, source, StringComparison.Ordinal)).Select(j => j.Id),
            DownloadTrigger.Unblock).ConfigureAwait(false);
        await ScheduleAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// «Ни один не подходит»: the job ends with «Подходящей копии нет».
    /// </summary>
    /// <param name="id">
    /// The job.
    /// </param>
    /// <returns>
    /// A task that completes when the job failed.
    /// </returns>
    public Task RejectCandidatesAsync(long id) => _store.ApplyAsync(id, DownloadTrigger.Fail, DownloadReason.NoMatchingCopy);

    /// <summary>
    /// «Скачать по мобильной сети»: the Wi-Fi rule is lifted for this job only.
    /// </summary>
    /// <param name="id">
    /// The job.
    /// </param>
    /// <returns>
    /// A task that completes when the job is queued.
    /// </returns>
    public async Task AllowMobileAsync(long id)
    {
        await TakeOverAsync(id, wifiOnly: false).ConfigureAwait(false);
        // A download of a subscription runs on Wi-Fi only: no tap moves it to the mobile network.
        var tree = (await TreeAsync(id).ConfigureAwait(false)).Where(j => j.Discography?.Subscription != true).ToList();
        await _store.SetWifiOnlyAsync(tree.Select(j => j.Id), false).ConfigureAwait(false);

        await _store.ApplyManyAsync(tree.Where(j => j.State == DownloadState.WaitingForNetwork).Select(j => j.Id), DownloadTrigger.NetworkBack)
            .ConfigureAwait(false);
        await ScheduleAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Switches «Только по Wi-Fi»: on a mobile network the running downloads stop and wait with «Ждёт Wi-Fi». When the rule cannot be written
    /// for the downloads, the switch goes back: it says what holds.
    /// </summary>
    /// <param name="on">
    /// The new value.
    /// </param>
    /// <returns>
    /// A task that completes when the jobs follow the rule.
    /// </returns>
    public async Task SetWifiOnlyAsync(bool on)
    {
        await WifiRuleAsync().ConfigureAwait(false);
        var before = WifiOnly;
        SetRule(on);
        try
        {
            await RefreshWifiAsync().ConfigureAwait(false);
        }
        catch
        {
            SetRule(before);
            throw;
        }

        await ScheduleAsync().ConfigureAwait(false);

        void SetRule(bool value)
        {
            _settings.Set(WifiOnlyKey, value ? "on" : "off");
            WifiOnlyChanged?.Invoke();
        }
    }

    private const string SoundCloudSource = "SoundCloud";

    /// <summary>
    /// Gets whether SoundCloud is switched on.
    /// </summary>
    public bool SoundCloudEnabled => _sources.IsEnabled(Metadata.Outbound.OutboundProvider.SoundCloud);

    /// <summary>
    /// Switches SoundCloud on or off: its waiting downloads go on, or wait with «Источник SoundCloud выключен».
    /// </summary>
    /// <param name="enabled">
    /// Whether SoundCloud is on.
    /// </param>
    /// <returns>
    /// A task that completes when the jobs follow.
    /// </returns>
    public Task SetSoundCloudAsync(bool enabled) => SetSourceAsync(Metadata.Outbound.OutboundProvider.SoundCloud, enabled);

    /// <summary>
    /// Switches Soulseek on or off and updates the queued jobs.
    /// </summary>
    /// <param name="enabled">
    /// Whether the source is enabled.
    /// </param>
    public async Task SetSoulseekAsync(bool enabled)
    {
        if (_soulseek is null)
            return;
        await _soulseek.SetEnabledAsync(enabled).ConfigureAwait(false);
        await RefreshSoulseekJobsAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Reconciles pending Soulseek transfers with the current source and sign-in state.
    /// </summary>
    public async Task RefreshSoulseekJobsAsync()
    {
        if (_soulseek is null)
            return;
        var jobs = (await _store.GetQueueAsync().ConfigureAwait(false)).Where(j => j.IsWorkItem && j.Source == SourceIds.Soulseek
            && j.StagedFile is null).ToList();
        var waiting = !_soulseek.Preferences.Enabled ? DownloadReason.SourceDisabled :
            !_soulseek.SignedIn ? DownloadReason.SignInRequired : DownloadReason.None;
        if (waiting == DownloadReason.None)
            await _store.ApplyManyAsync(jobs.Where(j => j.State == DownloadState.WaitingForUser &&
                j.Reason is DownloadReason.SourceDisabled or DownloadReason.SignInRequired).Select(j => j.Id),
                DownloadTrigger.Unblock).ConfigureAwait(false);
        else
        {
            var stopped = await _store.ApplyManyAsync(jobs.Where(j => j.State is DownloadState.Queued or DownloadState.Resolving or
                DownloadState.Downloading or DownloadState.WaitingForNetwork ||
                j.State == DownloadState.WaitingForUser && j.Reason is DownloadReason.SourceDisabled or DownloadReason.SignInRequired)
                .Select(j => j.Id), DownloadTrigger.WaitForUser, waiting).ConfigureAwait(false);
            await _runner.ReleaseAsync(stopped.Select(j => j.Id).ToArray()).ConfigureAwait(false);
        }
        await ScheduleAsync().ConfigureAwait(false);
    }

    public bool SourceEnabled(string? source) => source switch
    {
        SoundCloudSource => SoundCloudEnabled,
        SourceIds.Soulseek => _soulseek?.CanUse == true,
        SourceIds.Bandcamp => BandcampEnabled,
        _ => YouTubeEnabled,
    };

    private async Task RefreshWifiAsync()
    {
        var blocker = _network.IsUnmetered ? DownloadReason.None : _network.IsConnected ? DownloadReason.WifiRequired : DownloadReason.NoNetwork;
        _runner.Replan(await _store.FollowWifiRuleAsync(WifiOnly, blocker).ConfigureAwait(false));
    }

    /// <summary>
    /// «Запустить снова» after <c>schedule()</c> refused, or «Продолжить сейчас» of a job the system stopped.
    /// </summary>
    /// <returns>
    /// A task that completes when the system answered.
    /// </returns>
    public async Task StartAgainAsync()
    {
        var jobs = await _store.GetQueueAsync().ConfigureAwait(false);
        await _store.ApplyManyAsync(jobs.Where(j => j.Reason == DownloadReason.ScheduleRefused).Select(j => j.Id), DownloadTrigger.Unblock)
            .ConfigureAwait(false);
        await ScheduleAsync(force: true).ConfigureAwait(false);
    }

    /// <summary>
    /// «Убрать» or «Очистить»: the jobs leave the list; tracks stay in the library.
    /// </summary>
    /// <param name="ids">
    /// Root jobs.
    /// </param>
    /// <returns>
    /// A task that completes when they are removed.
    /// </returns>
    public async Task RemoveAsync(IReadOnlyCollection<long> ids)
    {
        foreach (var id in ids)
        {
            var tree = await TreeAsync(id).ConfigureAwait(false);
            await _store.ApplyManyAsync(tree.Where(j => !j.IsFinished).Select(j => j.Id), DownloadTrigger.Cancel).ConfigureAwait(false);
            await _runner.ReleaseAsync(tree.Select(j => j.Id).ToList()).ConfigureAwait(false);
            // A candidate waiting for review keeps its staged copy: «Нужна проверка» still decides about it.
            if (await _store.JournalHoldsStagingAsync(tree.Select(j => j.Id)).ConfigureAwait(false))
                continue;
            DeleteQuietly(DownloadStaging.Of(_directories.StagingDirectory, id));
            foreach (var job in tree.Where(j => j.StagingPath is not null))
            {
                DeleteQuietly(job.StagingPath!);
            }
        }

        await _store.RemoveAsync(ids).ConfigureAwait(false);
    }

    /// <summary>
    /// «Очистить» of «Готово»: removes the finished jobs from the list.
    /// </summary>
    /// <returns>
    /// A task that completes when they are removed.
    /// </returns>
    public async Task ClearDoneAsync()
    {
        var jobs = await _store.GetAllAsync().ConfigureAwait(false);
        // Everything «Готово» shows, also a replacement candidate that stopped because its track changed. A candidate that waits
        // for review stays: its row leads to «Нужна проверка» and shows the owner's decision.
        await _store.RemoveAsync(jobs.Where(j => j.ParentId is null && DownloadActions.SectionOf(j) == DownloadSection.Done
                && j.Reason is not (DownloadReason.AwaitingReview or DownloadReason.AlbumWaiting)).Select(j => j.Id).ToList())
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Updates the replacement candidates that waited for review («Ждёт проверки») once the owner decided in «Нужна проверка»,
    /// or the decision expired: «Заменено» or «Оставлен прежний файл».
    /// </summary>
    /// <returns>
    /// A task that completes when the rows are updated.
    /// </returns>
    public Task SettleReviewsAsync() => _runner.SettleReviewsAsync();

    /// <summary>
    /// Ends the waits whose cause is gone: space freed, access granted, the network back. Called when the app comes to the front,
    /// when the access or the network changes. Then asks the system to run what can run.
    /// </summary>
    /// <returns>
    /// A task that completes when the jobs are queued.
    /// </returns>
    public async Task RecheckAsync()
    {
        await ReconcileAtStartAsync().ConfigureAwait(false);
        await SettleReviewsAsync().ConfigureAwait(false);
        var jobs = await _store.GetQueueAsync().ConfigureAwait(false);
        var unblock = new List<long>();
        var albums = jobs.Where(j => j.Kind == DownloadKind.Album).ToDictionary(j => j.Id);
        var unfinished = jobs.Where(j => j.IsWorkItem && j.ParentId is not null && !j.IsFinished).ToLookup(j => j.ParentId!.Value);
        foreach (var job in jobs.Where(j => j.IsWorkItem && j.State == DownloadState.WaitingForUser))
        {
            // The tracks of an album of a subscription go on together, when the space of the whole album is there.
            var free = job is { Reason: DownloadReason.LowSpace, ParentId: { } parent } && albums.GetValueOrDefault(parent) is { Discography.Subscription: true }
                ? HasSpaceFor(unfinished[parent].Sum(SpacePolicy.ExpectedSize))
                : IsCauseGone(job);
            if (free)
            {
                unblock.Add(job.Id);
            }
        }

        await _store.ApplyManyAsync(unblock, DownloadTrigger.Unblock).ConfigureAwait(false);
        var back = jobs.Where(j => j.State == DownloadState.WaitingForNetwork && _runner.BlockerOf(j) == DownloadReason.None);
        await _store.ApplyManyAsync(back.Select(j => j.Id), DownloadTrigger.NetworkBack).ConfigureAwait(false);
        // A running executor looks at the network itself (it stops a Wi-Fi-only transfer on mobile data).
        _runner.Nudge();
        await ScheduleAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Reconciles jobs left active after a process exit. An interruption can resume automatically. An owner stop
    /// pauses work until «Продолжить», even if Android retained the transfer. The check never starts a second executor.
    /// </summary>
    /// <returns>
    /// A task that completes when the jobs are checked.
    /// </returns>
    public Task ReconcileAtStartAsync()
    {
        // Once per process, and before anything is scheduled: a resume or a network change that came first would start a job
        // for the queue and make an interrupted download look like one the system restarts (no banner, no consent).
        lock (_gate)
        {
            // One that failed (the database was busy, the disk full) is made again: with it kept, nothing would start until the app is closed.
            return _reconciled = _reconciled is null or { IsFaulted: true } or { IsCanceled: true } ? ReconcileOnceAsync() : _reconciled;
        }
    }

    // A replacement candidate that waits (paused, for the network, for the owner) is checked at the start too: once its track
    // changed or left the library, it stops and its staged bytes go, without a request to the source. A job in a working state
    // is checked by its recovery; a candidate whose target is current keeps its state.
    private async Task CancelStaleReplacementsAsync()
    {
        var cancelled = new List<DownloadJob>();
        foreach (var job in (await _store.GetQueueAsync().ConfigureAwait(false))
            .Where(j => j.IsReplacement && !j.IsFinished && !DownloadStateMachine.IsActive(j.State)))
        {
            var reason = DownloadJobStore.ReasonOf(await _store.GetTargetStateAsync(job).ConfigureAwait(false));
            if (reason != DownloadReason.None && await _store.CancelReplacementAsync(job.Id, reason).ConfigureAwait(false) is { } stopped)
                cancelled.Add(stopped);
        }
        foreach (var job in cancelled)
            DeleteQuietly(job.StagingPath ?? DownloadStaging.Of(_directories.StagingDirectory, job.Id));
    }

    // The common rule is known only after the account of Soulseek was read: no download is queued by it before that.
    internal Task WifiRuleAsync()
    {
        lock (_gate)
            return _wifiRule ??= TakeOverSoulseekWifiAsync();
    }

    // Soulseek kept to Wi-Fi by itself up to 0.9.0: an account that did so switches the common rule on, once, signed in or not.
    private async Task TakeOverSoulseekWifiAsync()
    {
        if (_soulseek is null)
            return;
        try
        {
            await _soulseek.Ready.ConfigureAwait(false);
            if (!_soulseek.Preferences.WifiOnly)
                return;
            _settings.Set(WifiOnlyKey, "on");
            WifiOnlyChanged?.Invoke();
            await _soulseek.ClearWifiOnlyAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The Wi-Fi rule of Soulseek could not be taken over; the next start tries again.");
        }
    }

    private async Task ReconcileOnceAsync()
    {
        await WifiRuleAsync().ConfigureAwait(false);
        if (_runner.IsRunning)
        {
            return;
        }

        var pending = _work.IsDownloadJobPending;
        if (_stoppedByOwner is not null)
        {
            await PauseStoppedAsync(pending).ConfigureAwait(false);
            return;
        }

        await CancelStaleReplacementsAsync().ConfigureAwait(false);
        // A find of the nightly recheck is brought back by its next pass.
        var jobs = (await _store.GetQueueAsync().ConfigureAwait(false)).Where(j => j is { IsWorkItem: true, RunsAtNight: false }).ToList();
        var working = jobs.Where(j => DownloadStateMachine.IsActive(j.State)).ToList();
        var exit = _work.PreviousDownloadProcessExit;
        if (exit == DownloadProcessExit.Interrupted || pending && exit != DownloadProcessExit.OwnerStopped)
        {
            await _runner.RecoverIfIdleAsync(working, DownloadTrigger.Recover).ConfigureAwait(false);
            return;
        }

        var stoppedByOwner = exit == DownloadProcessExit.OwnerStopped || working.Count > 0 ||
            jobs.Any(j => j.State == DownloadState.Queued && j.StopKind == StopKind.SystemStopped);
        if (stoppedByOwner)
        {
            _logger.LogInformation("The download job was stopped by the owner: {Count} active jobs wait for Continue.", working.Count);
            _stoppedByOwner = [.. working.Concat(jobs.Where(j => j.State is DownloadState.Queued or DownloadState.WaitingForNetwork)).Select(j => j.Id)];
            await PauseStoppedAsync(pending).ConfigureAwait(false);
        }
    }

    // Writes the stop of the owner for the jobs it was read from; made again from the start when a write failed.
    private async Task PauseStoppedAsync(bool pending)
    {
        var jobs = await _store.GetByIdsAsync(_stoppedByOwner!).ConfigureAwait(false);
        if (await _runner.RecoverIfIdleAsync([.. jobs.Values.Where(j => DownloadStateMachine.IsActive(j.State))], DownloadTrigger.UserStop).ConfigureAwait(false))
        {
            await _store.ApplyManyAsync(_stoppedByOwner!, DownloadTrigger.UserStop).ConfigureAwait(false);
            if (pending)
                _work.CancelDownloads();
        }

        _stoppedByOwner = null;
    }

    /// <summary>
    /// Asks the system to run the executor when there is work for it; a refusal moves the queued jobs to «Нужно ваше действие».
    /// </summary>
    /// <param name="force">
    /// Reevaluate network requirements even when the executor runs.
    /// </param>
    /// <returns>
    /// The answer of the system, or <see langword="null"/> when nothing was asked.
    /// </returns>
    public async Task<ScheduleResult?> ScheduleAsync(bool force = false)
    {
        await ReconcileAtStartAsync().ConfigureAwait(false);
        if (_runner.RunsAll && !force)
        {
            // The running executor takes new jobs itself; scheduling the same job again would stop it. The subscriptions it may not take now
            // have their own job.
            if (!_runner.MayRunSubscriptions)
                ScheduleSubscriptions([.. (await QueueAsync().ConfigureAwait(false)).Where(j => j.IsWorkItem && IsSubscription(j) && j.State is DownloadState.Queued or DownloadState.WaitingForNetwork)]);
            return null;
        }

        var jobs = await QueueAsync().ConfigureAwait(false);
        if (_runner.IsRunning && !force && !jobs.Any(j => j.IsWorkItem && !IsSubscription(j) && j.State is DownloadState.Queued or DownloadState.WaitingForNetwork))
        {
            // The executor of the background job of subscriptions runs: it takes their new jobs, and there is no other work.
            return null;
        }

        // The system starts the job only when its network is there, so the wait is shown now: «Ждёт Wi-Fi» with «Скачать по
        // мобильной сети», or «Нет сети», instead of a queue that seems stuck.
        foreach (var blocked in jobs
            .Where(j => j.IsWorkItem && j.State == DownloadState.Queued && j.StagedFile is null)
            .Select(j => (Job: j, Blocker: _runner.BlockerOf(j)))
            .Where(x => x.Blocker != DownloadReason.None)
            .GroupBy(x => x.Blocker))
        {
            await _store.ApplyManyAsync(blocked.Select(x => x.Job.Id), DownloadTrigger.WaitForNetwork, blocked.Key).ConfigureAwait(false);
        }

        jobs = await QueueAsync().ConfigureAwait(false);
        var pending = jobs.Where(j => j.IsWorkItem && j.State is DownloadState.Queued or DownloadState.WaitingForNetwork).ToList();
        // The owner's downloads go to the user-initiated job; those of subscriptions to an ordinary background job of their own, so
        // neither waits for the other: one hidden app does not hold the subscriptions, one subscription does not run the owner's work.
        var owner = pending.Where(j => !IsSubscription(j)).ToList();
        var subscriptions = pending.Where(IsSubscription).ToList();
        ScheduleResult? result = null;

        // A track of the radio that is here whole waits for no network: what is left of it is done by a job of its own.
        if (owner.Any(_runner.IsLocal) && _work.ScheduleLocalDownloads() is var local and ScheduleResult.Accepted)
        {
            result = local;
            owner.RemoveAll(_runner.IsLocal);
        }

        if (owner.Count > 0)
        {
            // Where the platform has no such job, at least not for Wi-Fi.
            result = _work.ScheduleDownloads(NetworkPolicy.For([.. owner.Select(j => j.WifiOnly && _runner.IsLocal(j) ? j with { WifiOnly = false } : j)]), owner.Sum(j => SpacePolicy.ExpectedSize(j) + ResolveOverhead));
            if (result == ScheduleResult.Refused)
            {
                _logger.LogWarning("The system refused to schedule the downloads.");
                await _store.ApplyManyAsync(owner.Select(j => j.Id), DownloadTrigger.ScheduleRefused).ConfigureAwait(false);
            }
        }

        if (!(result == ScheduleResult.Accepted && _runner.RunsAll && _runner.MayRunSubscriptions) && ScheduleSubscriptions(subscriptions) is { } automatic)
            result ??= automatic;
        return result;
    }

    private ScheduleResult? ScheduleSubscriptions(IReadOnlyCollection<DownloadJob> subscriptions)
    {
        if (subscriptions.Count == 0)
            return null;
        var automatic = _work.ScheduleAutomaticDownloads(subscriptions.Sum(j => SpacePolicy.ExpectedSize(j) + ResolveOverhead));
        if (automatic == ScheduleResult.Refused)
            _logger.LogWarning("The system refused to schedule the automatic downloads; they wait for the app.");
        return automatic;
    }

    // The jobs the executor of the downloads runs: the finds of the nightly recheck have a job of the system of their own.
    private async Task<IReadOnlyList<DownloadJob>> QueueAsync() =>
        (await _store.GetQueueAsync().ConfigureAwait(false)).Where(j => !j.RunsAtNight).ToList();

    private static bool IsSubscription(DownloadJob job) => job.Discography?.Subscription == true;

    /// <summary>
    /// The bytes an extractor spends to resolve one track.
    /// </summary>
    public const long ResolveOverhead = 1_400_000;

    private bool HasSpaceFor(long expected) =>
        SpacePolicy.IsEnough(expected, 0, _files.FreeSpace(_directories.StagingDirectory), _files.FreeSpace(_storage.CollectionRoot));

    private bool HasSpaceFor(DownloadJob job)
    {
        // A staged file needs its real size in the collection (and nothing more in staging); a download needs its expected size
        // in both, less what staging already holds.
        if (job.StagedFile is { } staged)
        {
            var size = _files.FileSize(staged);
            return SpacePolicy.IsEnough(size, size, _files.FreeSpace(_directories.StagingDirectory), _files.FreeSpace(_storage.CollectionRoot));
        }

        var partial = job.StagingPath is { } folder ? _files.SizeOf(folder) : 0;
        return SpacePolicy.IsEnough(SpacePolicy.ExpectedSize(job), partial, _files.FreeSpace(_directories.StagingDirectory),
            _files.FreeSpace(_storage.CollectionRoot));
    }

    private async Task ResumeWhereAsync(Func<DownloadJob, bool> filter)
    {
        var jobs = await _store.GetQueueAsync().ConfigureAwait(false);
        await _store.ApplyManyAsync(jobs.Where(j => j.IsWorkItem && j.State == DownloadState.Paused && filter(j)).Select(j => j.Id),
            DownloadTrigger.Resume).ConfigureAwait(false);
        await ScheduleAsync().ConfigureAwait(false);
    }

    // A job with everything below it, as the owner sees it: the upgrades and the automatic replacements have no buttons.
    private async Task<IReadOnlyList<DownloadJob>> TreeAsync(long id) =>
        (await _store.GetTreeAsync(id).ConfigureAwait(false)).Where(j => j is { IsUpgrade: false, AutoReplace: false, Superseded: false }).ToList();

    private void DeleteQuietly(string folder)
    {
        try
        {
            _files.DeleteTree(folder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Staging {Folder} could not be deleted ({Error}).", folder, exception.GetType().Name);
        }
    }
}
