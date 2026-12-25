using PocketMusic.Core.Sources;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Crypto;
using PocketMusic.Core.Library;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Settings;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Recommendations;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.ViewModels;

namespace PocketMusic.Settings;

/// <summary>
/// Coordinates the preferences, storage, backup and diagnostics sections of Settings.
/// </summary>
public sealed class SettingsViewModel(ISettingsStore settings, IStorageSettings storage, IStorageAccess access,
    IBackupService backups, ISettingsRestore restore, INavigator navigator, ISettingsDiagnostics diagnostics,
    InstalledVersion version, SnackbarQueue messages, LibraryEvents library, TimeProvider clock,
    ILogger<SettingsViewModel> logger, Core.Acquisition.DownloadCoordinator? downloads = null, Core.Sources.YouTube.YouTubeHealth? health = null,
    Core.Sources.Bandcamp.BandcampClient? bandcamp = null, Core.Preview.PreviewController? preview = null, INetworkStatus? network = null,
    Core.Analysis.AnalysisStore? analysis = null,
    CoverPolicy? covers = null, ExternalServices? externalServices = null, Core.Sources.SoundCloud.SoundCloudHealth? soundCloud = null,
    IAppSettings? appSettings = null, RecommendationSettingsViewModel? recommendations = null, EqualizerViewModel? equalizer = null,
    CarModeController? carMode = null, Core.Podcasts.PodcastDownloads? podcasts = null,
    Core.NetworkTracks.NetworkCacheLimit? networkCache = null, IAppLanguage? language = null, AppUpdateViewModel? updates = null) : ObservableObject
{
    /// <summary>
    /// The update of the app, for its rows in «О приложении».
    /// </summary>
    internal AppUpdateViewModel? Updates => updates;

    /// <summary>
    /// Gets whether the row «Язык» is shown: the platform can open its choice of the app language.
    /// </summary>
    public bool HasLanguage => language is not null;

    /// <summary>
    /// Gets the value of «Язык»: «Как в системе: English», «Как в системе: Русский», «English» or «Русский».
    /// </summary>
    public string LanguageValue => language is null ? "" : SettingsText.Language(language.Chosen, language.Current);

    /// <summary>
    /// Opens the system choice of the language of Pocket Music.
    /// </summary>
    public void OpenLanguage() => language?.OpenSystemSettings();

    /// <summary>
    /// Whether the language is chosen on the page of the app itself.
    /// </summary>
    public bool ChoosesLanguage => language?.ChoosesInApp == true;

    /// <summary>
    /// The language chosen for the app, or <see langword="null"/> when it follows the system.
    /// </summary>
    public string? ChosenLanguage => language?.Chosen;

    /// <summary>
    /// The language the system has.
    /// </summary>
    public string SystemLanguage => language?.OfSystem ?? "";

    /// <summary>
    /// Chooses the language of the app.
    /// </summary>
    /// <param name="chosen">
    /// The language, or <see langword="null"/> to follow the system.
    /// </param>
    public void ChooseLanguage(string? chosen) => language?.Choose(chosen);

    internal ISettingsStore Store => settings;
    internal Core.Podcasts.PodcastDownloads? Podcasts => podcasts;
    internal CarModeController? CarMode => carMode;
    internal RecommendationSettingsViewModel? Recommendations => recommendations;

    /// <summary>
    /// The equalizer, for the value of its row.
    /// </summary>
    internal EqualizerViewModel? Equalizer => equalizer;

    /// <summary>
    /// «Приоритет источников для альбомов»: «официальные» or «качество».
    /// </summary>
    public Core.Acquisition.Discography.AlbumSourcePriority AlbumPriority => Core.Acquisition.Discography.AlbumSourcePolicy.Read(appSettings);

    /// <summary>
    /// Changes «Приоритет источников для альбомов»; the next choices of the source of an album follow it, a download that runs does not.
    /// </summary>
    /// <param name="priority">
    /// The priority.
    /// </param>
    public void SetAlbumPriority(Core.Acquisition.Discography.AlbumSourcePriority priority)
    {
        if (appSettings is null || priority == AlbumPriority)
            return;
        Core.Acquisition.Discography.AlbumSourcePolicy.Write(appSettings, priority);
        OnPropertyChanged(nameof(AlbumPriority));
    }

    /// <summary>
    /// Whether SoundCloud is switched on.
    /// </summary>
    public bool SoundCloudEnabled => downloads?.SoundCloudEnabled ?? true;

    /// <summary>
    /// Switches SoundCloud on or off; the next search follows without a restart.
    /// </summary>
    /// <returns>
    /// A task that completes when the waiting downloads follow.
    /// </returns>
    public Task ToggleSoundCloudAsync() => ToggleAsync(d => d.SetSoundCloudAsync(!SoundCloudEnabled));

    /// <summary>
    /// Whether the downloads of every source wait for Wi-Fi.
    /// </summary>
    public bool WifiOnly => downloads?.WifiOnly ?? false;

    /// <summary>
    /// Switches «Только по Wi-Fi», the same switch as in «Загрузки».
    /// </summary>
    /// <returns>
    /// A task that completes when the downloads follow.
    /// </returns>
    public Task ToggleWifiOnlyAsync() => ToggleAsync(d => d.SetWifiOnlyAsync(!WifiOnly));

    // The preference is stored first and the downloads follow it: when that part fails the owner is told, and the switch shows what is stored.
    private Task ToggleAsync(Func<Core.Acquisition.DownloadCoordinator, Task> change) =>
        downloads is { } coordinator ? GuardAsync(() => change(coordinator)) : Task.CompletedTask;

    /// <summary>
    /// Reads the state of SoundCloud for its row.
    /// </summary>
    /// <returns>
    /// The state from the last operation.
    /// </returns>
    public async Task<Core.Sources.SoundCloud.SoundCloudState> SoundCloudStateAsync()
    {
        if (soundCloud is not null)
        {
            try { return await soundCloud.ReadAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException)
            {
                logger.LogWarning(ex, "SoundCloud health is unavailable.");
            }
        }
        return Core.Sources.SoundCloud.SoundCloudState.None;
    }

    /// <summary>
    /// Whether either YouTube host can be used.
    /// </summary>
    public bool YouTubeEnabled => downloads?.YouTubeEnabled ?? true;
    /// <summary>
    /// Changes the shared YouTube preference and updates waiting jobs.
    /// </summary>
    public Task ToggleYouTubeAsync() => ToggleAsync(d => d.SetYouTubeAsync(!YouTubeEnabled));
    /// <summary>
    /// Reads the source outcomes for the settings row.
    /// </summary>
    public async Task<Core.Sources.YouTube.SourceHealth> YouTubeHealthAsync()
    {
        if (health is not null)
        {
            try { return await health.ReadAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException)
            {
                logger.LogWarning(ex, "YouTube health is unavailable.");
            }
        }
        return new(0, 0, 0, false);
    }

    /// <summary>
    /// Whether the local library has a cover settings row.
    /// </summary>
    public bool HasCoverSettings => covers is not null;
    /// <summary>
    /// The last measured album cover counts.
    /// </summary>
    public CoverCounts? CoverCounts { get; private set; }
    /// <summary>
    /// The progress of the active cover refresh.
    /// </summary>
    public (int Done, int Total)? CoverProgress { get; private set; }
    /// <summary>
    /// Whether a cover refresh is running.
    /// </summary>
    public bool RefreshingCovers { get; private set; }
    /// <summary>
    /// Whether a cover lookup service is enabled.
    /// </summary>
    public bool CoverRefreshEnabled => covers?.Enabled == true;
    /// <summary>
    /// Whether the owner can start a cover refresh.
    /// </summary>
    public bool CanRefreshCovers => HasAccess && CoverRefreshEnabled && !RefreshingCovers;

    /// <summary>
    /// Reloads the missing and small cover counts.
    /// </summary>
    public async Task RefreshCoverCountsAsync()
    {
        if (covers is null)
            return;
        await GuardAsync(async () =>
        {
            CoverCounts = await covers.CountsAsync();
            OnPropertyChanged(nameof(CoverCounts));
        });
    }

    /// <summary>
    /// Refreshes album covers and updates the storage row.
    /// </summary>
    public async Task RefreshCoversAsync()
    {
        if (covers is null || !CanRefreshCovers)
            return;
        RefreshingCovers = true;
        OnPropertyChanged(nameof(RefreshingCovers));
        try
        {
            var progress = new Progress<(int Done, int Total)>(value =>
            {
                if (!RefreshingCovers)
                    return;
                CoverProgress = value;
                OnPropertyChanged(nameof(CoverProgress));
            });
            await GuardAsync(() => covers.RefreshAsync(progress: progress));
        }
        finally
        {
            RefreshingCovers = false;
            CoverProgress = null;
            OnPropertyChanged(nameof(RefreshingCovers));
        }
        await RefreshCoverCountsAsync();
    }

    private void OnCoverSourceChanged(object? sender, EventArgs e) =>
        UiThread.Run(() => OnPropertyChanged(nameof(CoverRefreshEnabled)));

    private void OnExternalServiceChanged(object? sender, ServiceToggledEventArgs e)
    {
        if (e.Provider == OutboundProvider.CoverArtArchive)
            OnCoverSourceChanged(sender, e);
    }

    internal bool BandcampEnabled => downloads?.BandcampEnabled ?? true;
    internal Task ToggleBandcampAsync() => ToggleAsync(async coordinator =>
    {
        var enabled = !BandcampEnabled;
        await coordinator.SetBandcampAsync(enabled).ConfigureAwait(true);
        if (!enabled && preview is { } activePreview && (activePreview.Playing?.Raw.Source == SourceIds.Bandcamp ||
            activePreview.PendingRef?.StartsWith(SourceIds.Bandcamp + ":", StringComparison.Ordinal) == true))
            await activePreview.CloseAsync().ConfigureAwait(true);
    });

    internal string? BandcampStatus => !BandcampEnabled ? null : network?.IsConnected == false ? Strings.Settings_BandcampNoNetwork : bandcamp?.Failure switch
    {
        SourceFailure.Blocked => Strings.Settings_BandcampBlocked,
        SourceFailure.Unreachable => Strings.Settings_BandcampUnreachable,
        SourceFailure.Broken => Strings.Settings_BandcampBroken,
        _ => bandcamp?.HasOutcome == true ? Strings.Settings_BandcampWorks : Strings.Settings_BandcampNoOperations,
    };

    /// <summary>
    /// Localized file counts while analysis is incomplete.
    /// </summary>
    public string? AnalysisProgress { get; private set; }

    private async Task RefreshProgressAsync()
    {
        if (analysis == null || !HostFeatures.Current.AnalyzesMusic) return;
        await GuardAsync(async () =>
        {
            var (done, total) = await analysis.ProgressAsync();
            AnalysisProgress = done == total ? null : Texts.Loc.Format(PocketMusic.Resources.Strings.AnalysisProgress, done, total);
            OnPropertyChanged(nameof(AnalysisProgress));
        });
    }

    private bool _clearing;
    private bool _makingBackup;
    private int _usageRequest;
    private int _cacheRequest;
    private int _statusRequest;
    private readonly SettingsRefreshDelay _libraryRefresh = new(clock);
    private readonly Dictionary<SettingsParts, int> _observers = [];
    private SettingsParts _parts;

    /// <summary>
    /// The current ReplayGain mode.
    /// </summary>
    public LoudnessMode Loudness => settings.Get(SettingsKeys.LoudnessMode);
    /// <summary>
    /// The current preamp adjustment in decibels.
    /// </summary>
    public decimal Preamp => settings.Get(SettingsKeys.Preamp);
    /// <summary>
    /// The current appearance preference.
    /// </summary>
    public ThemeChoice Theme => settings.Get(SettingsKeys.Theme);
    /// <summary>
    /// Whether artwork supplies the accent.
    /// </summary>
    public bool CoverAccent => settings.Get(SettingsKeys.CoverAccent);

    /// <summary>
    /// «Автопродолжение по умолчанию»: whether a new queue goes on with similar tracks of the collection.
    /// </summary>
    public bool Autoplay => settings.Get(SettingsKeys.Autoplay);

    /// <summary>
    /// «Кроссфейд»: the overlap of two tracks in seconds, 0 while it is off.
    /// </summary>
    public int Crossfade => settings.Get(SettingsKeys.Crossfade);

    /// <summary>
    /// Whether «Плавные переходы» is enabled.
    /// </summary>
    public bool Smooth => settings.Get(SettingsKeys.Smooth);

    /// <summary>
    /// «Мягкая пауза и перемотка»: whether pause, resume, skips and seeks fade.
    /// </summary>
    public bool SoftFades => settings.Get(SettingsKeys.SoftFades);
    /// <summary>
    /// Whether exports remove paths and names.
    /// </summary>
    public bool Scrub => settings.Get(SettingsKeys.ScrubExport);
    /// <summary>
    /// Whether the shared collection is readable.
    /// </summary>
    public bool HasAudioPermission => access.HasAudioPermission;

    /// <summary>
    /// The folder with the music.
    /// </summary>
    public string MusicFolder => access.LibraryRoot;

    /// <summary>
    /// Whether the disk of the chosen folder is not connected.
    /// </summary>
    public bool MusicFolderIsAway => access.FolderIsAway;

    /// <summary>
    /// The folder with the backups, as the page names it.
    /// </summary>
    public string BackupFolder => HostFeatures.Current.IsPhone ? SettingsText.BackupFolder : SnapshotCatalog.BackupDirectory(access.CollectionRoot);

    public bool HasAccess => access.HasCollectionAccess && access.IsMounted;
    /// <summary>
    /// The installed app version for display.
    /// </summary>
    public string Version => version.Display;
    /// <summary>
    /// The most recently loaded collection and volume usage.
    /// </summary>
    public StorageUsage? Usage { get; private set; }
    /// <summary>
    /// The last measured cache size, when available.
    /// </summary>
    public long? CacheBytes { get; private set; }
    /// <summary>
    /// Whether a collection usage placeholder is visible.
    /// </summary>
    public bool IsUsageLoading { get; private set; }
    /// <summary>
    /// Whether a cache usage placeholder is visible.
    /// </summary>
    public bool IsCacheLoading { get; private set; }
    /// <summary>
    /// Whether there are cache files to clear.
    /// </summary>
    public bool CanClearCache => CacheBytes > 0 && !_clearing;
    /// <summary>
    /// Whether a snapshot is running.
    /// </summary>
    public bool IsMakingBackup => _makingBackup || backups.IsRunning;
    /// <summary>
    /// The current snapshot progress, when known.
    /// </summary>
    public double? BackupProgress { get; private set; }
    /// <summary>
    /// Whether the private-copy password has been set.
    /// </summary>
    public bool HasPassword { get; private set; }
    /// <summary>
    /// Whether the next snapshot should include a private part.
    /// </summary>
    public bool PrivateEnabled { get; private set; }
    /// <summary>
    /// The most recently loaded status of the backup parts.
    /// </summary>
    public IReadOnlyList<BackupPartStatus> Status { get; private set; } = [];

    /// <summary>
    /// Starts updating a page while it is attached.
    /// </summary>
    /// <param name="parts">
    /// What the page shows: only these are read, now and after later changes.
    /// </param>
    public void StartObserving(SettingsParts parts)
    {
        var first = _observers.Count == 0;
        var added = parts & ~_parts;
        _observers[parts] = _observers.GetValueOrDefault(parts) + 1;
        _parts |= parts;
        if (first) Subscribe();
        Refresh(added);
    }

    private void Subscribe()
    {
        settings.Changed += OnSettingChanged;
        backups.StatusChanged += OnBackupChanged;
        restore.Restored += OnRestored;
        access.Changed += OnAccessChanged;
        library.Changed += OnLibraryChanged;
        if (downloads is not null)
        {
            downloads.Sources.Toggled += OnSourceToggled;
            downloads.WifiOnlyChanged += OnWifiOnlyChanged;
        }
        if (externalServices is not null)
        {
            externalServices.Toggled += OnExternalServiceChanged;
            externalServices.CoverFromSourcesChanged += OnCoverSourceChanged;
        }
        if (bandcamp is not null) bandcamp.HealthChanged += OnBandcampHealthChanged;
        if (network is not null) network.Changed += OnBandcampNetworkChanged;
        library.AnalysisChanged += OnAnalysisChanged;
    }

    private void Refresh(SettingsParts changed)
    {
        changed &= _parts;
        if (changed.HasFlag(SettingsParts.Usage)) _ = RefreshUsageAsync();
        if (changed.HasFlag(SettingsParts.Analysis)) _ = RefreshProgressAsync();
        if (changed.HasFlag(SettingsParts.Cache)) _ = RefreshCacheAsync();
        if (changed.HasFlag(SettingsParts.Covers) && !RefreshingCovers) _ = RefreshCoverCountsAsync();
        if (changed.HasFlag(SettingsParts.Backups)) _ = RefreshBackupAsync();
    }

    /// <summary>
    /// Stops observing the parts requested by the departing page.
    /// </summary>
    /// <param name="parts">
    /// What the page showed.
    /// </param>
    public void StopObserving(SettingsParts parts)
    {
        if (!_observers.TryGetValue(parts, out var count)) return;
        if (count > 1)
        {
            _observers[parts] = count - 1;
            return;
        }

        _observers.Remove(parts);
        _parts = _observers.Keys.Aggregate(SettingsParts.None, (all, active) => all | active);
        if ((_parts & (SettingsParts.Usage | SettingsParts.Covers | SettingsParts.Analysis)) == 0)
            _libraryRefresh.Cancel();
        if (_observers.Count != 0) return;
        settings.Changed -= OnSettingChanged;
        backups.StatusChanged -= OnBackupChanged;
        restore.Restored -= OnRestored;
        access.Changed -= OnAccessChanged;
        library.Changed -= OnLibraryChanged;
        if (downloads is not null)
        {
            downloads.Sources.Toggled -= OnSourceToggled;
            downloads.WifiOnlyChanged -= OnWifiOnlyChanged;
        }
        if (externalServices is not null)
        {
            externalServices.Toggled -= OnExternalServiceChanged;
            externalServices.CoverFromSourcesChanged -= OnCoverSourceChanged;
        }
        if (bandcamp is not null) bandcamp.HealthChanged -= OnBandcampHealthChanged;
        if (network is not null) network.Changed -= OnBandcampNetworkChanged;
        library.AnalysisChanged -= OnAnalysisChanged;
    }

    private void OnBandcampNetworkChanged(object? sender, EventArgs args) => OnBandcampHealthChanged();

    private void OnBandcampHealthChanged() => UiThread.Run(() => OnPropertyChanged(nameof(BandcampStatus)));

    /// <summary>
    /// Raised when a source or «Только по Wi-Fi» was switched anywhere in the app (in «Загрузки» too): the corresponding switch follows.
    /// </summary>
    public event EventHandler? SourcesChanged;

    private void OnWifiOnlyChanged() => SourcesChanged?.Invoke(this, EventArgs.Empty);

    private void OnSourceToggled(object? sender, Core.Metadata.Outbound.ServiceToggledEventArgs e) => SourcesChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Applies and saves a preference.
    /// </summary>
    public Task SetAsync<T>(SettingKey<T> key, T value) => GuardAsync(() => settings.SetAsync(key, value));
    /// <summary>
    /// Opens a settings subpage in the current stack.
    /// </summary>
    public void Navigate(NavRef target) => navigator.Open(target);
    /// <summary>
    /// Offers the system control for granting collection access.
    /// </summary>
    public void RequestAccess() => access.RequestAccess();

    /// <summary>
    /// Refreshes collection and volume usage.
    /// </summary>
    public async Task RefreshUsageAsync()
    {
        _libraryRefresh.Cancel();
        var request = ++_usageRequest;
        await GuardAsync(async () =>
        {
            void ShowLoading(bool showing)
            {
                if (request != _usageRequest) return;
                IsUsageLoading = showing && Usage is null;
                OnPropertyChanged(nameof(IsUsageLoading));
            }

            StorageUsage result;
            try { result = await new DelayedLoading(clock).RunAsync(storage.ReadUsageAsync(), ShowLoading); }
            // A read that ended before its placeholder was due still takes away the one of the slower read it replaced.
            finally { if (IsUsageLoading) ShowLoading(false); }
            if (request != _usageRequest) return;
            Usage = result;
            OnPropertyChanged(nameof(Usage));
        });
    }

    /// <summary>
    /// Refreshes the size of the regenerable cache.
    /// </summary>
    public async Task RefreshCacheAsync()
    {
        var request = ++_cacheRequest;
        await GuardAsync(async () =>
        {
            void ShowLoading(bool showing)
            {
                if (request != _cacheRequest) return;
                IsCacheLoading = showing && CacheBytes is null;
                OnPropertyChanged(nameof(IsCacheLoading));
            }

            long result;
            try { result = await new DelayedLoading(clock).RunAsync(storage.ReadCacheAsync(), ShowLoading); }
            finally { if (IsCacheLoading) ShowLoading(false); }
            if (request != _cacheRequest) return;
            CacheBytes = result;
            OnPropertyChanged(nameof(CacheBytes));
        });
    }

    /// <summary>
    /// Counts the tracks outside the collection that play at once, or <see langword="null"/> where there are none to count.
    /// </summary>
    internal Func<Task<int>>? ReadyTracks => networkCache is null ? null : networkCache.CountReadyAsync;

    /// <summary>
    /// Saves «Запас новой музыки»; a smaller limit frees its place at once, so the size is read again.
    /// </summary>
    /// <param name="save">
    /// Writes the setting.
    /// </param>
    /// <returns>
    /// A task that completes with the new size shown.
    /// </returns>
    internal async Task ApplyNetworkCacheAsync(Func<Task> save)
    {
        await GuardAsync(async () =>
        {
            await save();
            await (networkCache?.Pending ?? Task.CompletedTask);
        });
        await RefreshCacheAsync();
    }

    /// <summary>
    /// Clears regenerable files and reports the bytes freed.
    /// </summary>
    public async Task ClearCacheAsync()
    {
        if (!CanClearCache) return;
        _clearing = true;
        OnPropertyChanged(nameof(CacheBytes));
        await GuardAsync(async () =>
        {
            var removed = await storage.ClearCacheAsync();
            messages.Show(new(string.Format(Strings.SettingsCacheCleared, SettingsText.Size(removed))));
        });
        _clearing = false;
        await RefreshCacheAsync();
        await RefreshUsageAsync();
    }

    /// <summary>
    /// Starts a snapshot and refreshes the status when it finishes.
    /// </summary>
    public async Task MakeBackupAsync()
    {
        if (IsMakingBackup) return;
        _makingBackup = true;
        OnPropertyChanged(nameof(IsMakingBackup));
        await GuardAsync(async () =>
        {
            var progress = new Progress<BackupProgress>(value =>
            {
                if (!_makingBackup) return;
                BackupProgress = value.Fraction;
                OnPropertyChanged(nameof(BackupProgress));
            });
            await backups.RunNowAsync(progress);
        });
        _makingBackup = false;
        BackupProgress = null;
        OnPropertyChanged(nameof(IsMakingBackup));
        await RefreshBackupAsync();
    }

    /// <summary>
    /// Refreshes the backup parts, password and switch state.
    /// </summary>
    public async Task RefreshBackupAsync()
    {
        OnPropertyChanged(nameof(IsMakingBackup));
        var request = ++_statusRequest;
        await GuardAsync(async () =>
        {
            var state = await backups.GetSettingsStateAsync();
            if (request != _statusRequest) return;
            Status = state.Parts;
            HasPassword = state.KeyState != BackupKeyState.NotSet;
            PrivateEnabled = state.PrivateEnabled;
            OnPropertyChanged(nameof(Status));
        });
    }

    /// <summary>
    /// Toggles the private backup and refreshes its status.
    /// </summary>
    public Task SetPrivateAsync() => GuardAsync(async () =>
    {
        var enabled = !PrivateEnabled;
        if (backups.SetPrivateEnabled(enabled))
        {
            PrivateEnabled = enabled;
            OnPropertyChanged(nameof(Status));
        }
        await RefreshBackupAsync();
    });

    /// <summary>
    /// Opens restore or displays the appropriate access or empty state.
    /// </summary>
    public async Task OpenRestoreAsync()
    {
        if (!HasAccess)
        {
            RequestAccess();
            return;
        }
        await GuardAsync(async () =>
        {
            if (!await restore.OpenLatestAsync()) messages.Show(new(HostFeatures.Current.IsPhone ? Strings.SettingsNoSnapshots : Strings.SettingsNoSnapshotsComputer));
        });
    }

    /// <summary>
    /// Offers a diagnostics archive using the saved privacy preference.
    /// </summary>
    public Task ExportAsync() => GuardAsync(() => diagnostics.ExportAsync(Scrub));

    /// <summary>
    /// Raised, on a background thread, when the exits of this start have been recorded.
    /// </summary>
    public event Action? ExitsChanged
    {
        add => diagnostics.ExitsChanged += value;
        remove => diagnostics.ExitsChanged -= value;
    }

    /// <summary>
    /// The latest ends of the app for «Диагностика», newest first; an unreadable record list shows as empty.
    /// </summary>
    public IReadOnlyList<string> RecentExits()
    {
        try
        {
            return diagnostics.RecentExits().Take(Texts.DiagnosticsTexts.Shown)
                .Select(exit => Texts.DiagnosticsTexts.Exit(exit, clock.GetUtcNow())).ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Earlier process exits could not be read ({ErrorType}).", exception.GetType().Name);
            return [];
        }
    }

    internal PasswordSheetViewModel PasswordSheet(bool unlock) => new(backups, unlock, logger);

    internal (string Value, string? Reason, string? Action) StatusLine(SnapshotPart part)
    {
        var status = Status.FirstOrDefault(entry => entry.Part == part);
        var code = status?.ErrorCode;
        var emptyValue = code == BackupCodes.Disabled && HasPassword ? Strings.SettingsDisabledBackup : Strings.SettingsNotYet;
        var value = status?.LastSuccessAt is { } date
            ? string.Format(Strings.SettingsBackupLast, SettingsText.BackupDate(date, clock)) : emptyValue;
        var (reason, action) = code switch
        {
            BackupCodes.NoAccess => (Strings.SettingsNoAccess, Strings.SettingsGiveAccess),
            BackupCodes.NoSpace => (Strings.SettingsNoSpace, null),
            BackupCodes.NeedPassword => (Strings.SettingsNeedPassword, Strings.SettingsEnterPassword),
            BackupCodes.IoError => (Strings.SettingsIoError, Strings.SettingsRetry),
            BackupCodes.Disabled when HasPassword => (Strings.SettingsDisabledBackup, null),
            _ => (null, null),
        };
        return (value, reason == value ? null : reason, action);
    }

    internal string BackupSummary()
    {
        foreach (var status in Status.OrderByDescending(entry => entry.LastAttemptAt))
        {
            var (_, reason, _) = StatusLine(status.Part);
            if (reason is null || status.ErrorCode == BackupCodes.Disabled) continue;
            var part = status.Part == SnapshotPart.Open ? Strings.SettingsOpenBackup : Strings.SettingsPrivateStatus;
            return $"{part} · {reason}";
        }

        var last = Status.Max(entry => entry.LastSuccessAt);
        return last is { } date
            ? string.Format(Strings.SettingsBackupLast, SettingsText.BackupDate(date, clock))
            : Strings.SettingsNotYet;
    }

    private void OnSettingChanged(string key)
    {
        var property = key switch
        {
            var name when name == SettingsKeys.LoudnessMode.Name => nameof(Loudness),
            var name when name == SettingsKeys.Preamp.Name => nameof(Preamp),
            var name when name == SettingsKeys.Theme.Name => nameof(Theme),
            var name when name == SettingsKeys.CoverAccent.Name => nameof(CoverAccent),
            var name when name == SettingsKeys.Autoplay.Name => nameof(Autoplay),
            var name when name == SettingsKeys.Smooth.Name => nameof(Smooth),
            var name when name == SettingsKeys.Crossfade.Name => nameof(Crossfade),
            var name when name == SettingsKeys.SoftFades.Name => nameof(SoftFades),
            var name when name == SettingsKeys.ScrubExport.Name => nameof(Scrub),
            _ => null,
        };
        if (property is not null) UiThread.Run(() => OnPropertyChanged(property));
    }
    private void OnAccessChanged(object? sender, EventArgs e) => UiThread.Run(() =>
    {
        OnPropertyChanged(nameof(HasAccess));
        Refresh(SettingsParts.Usage);
    });
    private void OnAnalysisChanged(IReadOnlyList<long> tracks, bool measurements)
    {
        if (measurements) UiThread.Run(() => Refresh(SettingsParts.Analysis));
    }
    private void OnLibraryChanged(object? sender, LibraryChange e) => UiThread.Run(() =>
    {
        const SettingsParts parts = SettingsParts.Usage | SettingsParts.Covers | SettingsParts.Analysis;
        if ((_parts & parts) != 0) _libraryRefresh.Schedule(() => Refresh(parts));
    });
    private void OnBackupChanged() => UiThread.Run(() => Refresh(SettingsParts.Backups));
    private void OnRestored(object? sender, EventArgs e) => UiThread.Run(() =>
        Refresh(SettingsParts.Usage | SettingsParts.Backups | SettingsParts.Covers));

    private async Task GuardAsync(Func<Task> work)
    {
        try { await work(); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "A settings operation failed.");
            messages.Show(new(Strings.SettingsFailed));
        }
    }
}
