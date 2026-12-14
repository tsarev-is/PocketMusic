using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Crypto;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.State;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Settings;
using PocketMusic.DesignSystem;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Settings;

internal sealed class SettingsViewFixture : IDisposable
{
    internal FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 9, 3, 12, 0, TimeSpan.Zero));
    internal ISettingsStore Store { get; }
    internal FakeBackupService Backup { get; } = new();
    internal FakeUsage Usage { get; } = new();
    internal FakeRestore Restore { get; } = new();
    internal FakeDiagnostics Diagnostics { get; } = new();
    internal FakeStorageAccess Access { get; }
    internal SnackbarQueue Messages { get; }
    internal LibraryEvents Library { get; } = new();
    internal SettingsViewModel Model { get; }

    internal SettingsViewFixture(INavigator? navigator = null, FakeStorageAccess? access = null, ISettingsStore? store = null,
        Core.Acquisition.DownloadCoordinator? downloads = null, Core.Sources.YouTube.YouTubeHealth? health = null,
        Core.Sources.Bandcamp.BandcampClient? bandcamp = null, INetworkStatus? network = null,
        Core.Analysis.AnalysisPreferences? analysisPreferences = null, Core.Analysis.AnalysisStore? analysis = null, LibraryEvents? library = null,
        Core.Metadata.CoverArt.CoverPolicy? covers = null, Core.Metadata.Outbound.ExternalServices? externalServices = null,
        Core.Sources.SoundCloud.SoundCloudHealth? soundCloud = null, IAppSettings? appSettings = null,
        PocketMusic.Recommendations.RecommendationSettingsViewModel? recommendations = null, EqualizerViewModel? equalizer = null, CarModeController? carMode = null,
        Core.NetworkTracks.NetworkCacheLimit? networkCache = null, IAppLanguage? language = null, AppUpdateViewModel? updates = null,
        Core.Podcasts.PodcastDownloads? podcasts = null)
    {
        Store = store ?? new TestSettingsStore();
        Access = access ?? new FakeStorageAccess("/storage/emulated/0/Music/PocketMusic");
        Messages = new SnackbarQueue(Clock, new DesignBehaviorTests.Timeout());
        Model = new SettingsViewModel(Store, Usage, Access, Backup, Restore, navigator ?? new NoNavigation(), Diagnostics,
            new InstalledVersion("0.2.0", 200, "85880f0d"), Messages, library ?? Library, Clock, NullLogger<SettingsViewModel>.Instance, downloads, health, bandcamp, network: network,
            analysisPreferences: analysisPreferences, analysis: analysis, covers: covers, externalServices: externalServices,
            soundCloud: soundCloud, appSettings: appSettings, recommendations: recommendations, equalizer: equalizer, carMode: carMode, podcasts: podcasts, networkCache: networkCache, language: language, updates: updates);
    }

    public void Dispose() => Messages.Dispose();

    internal sealed class FakeUsage : IStorageSettings
    {
        internal TaskCompletionSource<StorageUsage>? Loading { get; set; }
        internal TaskCompletionSource<long>? CacheLoading { get; set; }
        internal long Cache { get; set; }
        internal StoredItems Items { get; set; } = new([], []);
        internal Exception? ItemsFailure { get; set; }
        internal int UsageReads { get; private set; }
        internal int CacheReads { get; private set; }
        internal int ItemReads { get; private set; }

        public Task<long> ClearCacheAsync()
        {
            var removed = Cache;
            Cache = 0;
            return Task.FromResult(removed);
        }

        public Task<long> ReadCacheAsync()
        {
            CacheReads++;
            return CacheLoading?.Task ?? Task.FromResult(Cache);
        }
        public Task<StoredItems> ReadItemsAsync(bool trash)
        {
            ItemReads++;
            if (ItemsFailure is { } failure) return Task.FromException<StoredItems>(failure);
            return Task.FromResult(trash ? Items with { Albums = [] } : Items);
        }

        public Task<StorageUsage> ReadUsageAsync()
        {
            UsageReads++;
            return Loading?.Task ?? Task.FromResult(new StorageUsage(true, 42_100_000_000, 5120,
                18_300_000_000, 0, Items.Tracks.Count, Items.Tracks.Count + Items.Albums.Count));
        }
    }

    internal sealed class FakeBackupService : IBackupService
    {
        internal TaskCompletionSource<SnapshotResult>? Pending { get; set; }
        internal int Calls { get; private set; }
        internal BackupKeyState State { get; set; }
        internal List<bool> EnabledChanges { get; } = [];
        internal BackupPartStatus[] Status { get; set; } =
            [new(SnapshotPart.Open, null, null, null), new(SnapshotPart.Private, null, null, null)];

        public event Action? StatusChanged;
        public bool IsRunning { get; private set; }
        public bool PrivateEnabled { get; private set; }
        public BackupKeyState KeyState => State;

        public async Task<SnapshotResult> RunNowAsync(IProgress<BackupProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            IsRunning = true;
            StatusChanged?.Invoke();
            progress?.Report(new BackupProgress(BackupStage.OpenPart, .1));
            try { return await (Pending?.Task ?? Task.FromResult(new SnapshotResult("test", new(true), new(false)))); }
            finally
            {
                IsRunning = false;
                StatusChanged?.Invoke();
            }
        }

        public Task<IReadOnlyList<BackupPartStatus>> GetStatusAsync() => Task.FromResult<IReadOnlyList<BackupPartStatus>>(Status);

        internal int StateReads { get; private set; }

        public Task<BackupSettingsState> GetSettingsStateAsync()
        {
            StateReads++;
            return Task.FromResult(new BackupSettingsState(Status, State, PrivateEnabled));
        }

        internal void RaiseStatusChanged() => StatusChanged?.Invoke();

        public PasswordResult SetPassword(string password, string confirmation)
        {
            var validation = BackupPasswordService.Validate(password, confirmation);
            if (validation != PasswordResult.Accepted) return validation;
            State = BackupKeyState.Ready;
            PrivateEnabled = true;
            StatusChanged?.Invoke();
            return validation;
        }

        public bool SetPrivateEnabled(bool enabled)
        {
            EnabledChanges.Add(enabled);
            PrivateEnabled = enabled;
            Status[1] = Status[1] with { ErrorCode = enabled ? null : BackupCodes.Disabled };
            StatusChanged?.Invoke();
            return true;
        }

        public bool UnlockWithPassword(string password) => password == "correct password";
    }

    internal sealed class FakeRestore : ISettingsRestore
    {
        public event EventHandler? Restored { add { } remove { } }
        public bool HasSnapshots { get; set; }
        public int Opens { get; private set; }

        public Task<bool> OpenLatestAsync()
        {
            Opens++;
            return Task.FromResult(HasSnapshots);
        }
    }

    internal sealed class FakeDiagnostics : ISettingsDiagnostics
    {
        public List<bool> Calls { get; } = [];

        public List<PocketMusic.Core.Diagnostics.ProcessExit> Exits { get; } = [];

        public IReadOnlyList<PocketMusic.Core.Diagnostics.ProcessExit> RecentExits() => Exits;

        public event Action? ExitsChanged;

        public void RaiseExitsChanged() => ExitsChanged?.Invoke();

        public Task ExportAsync(bool scrub, string? databaseReport = null)
        {
            Calls.Add(scrub);
            return Task.CompletedTask;
        }
    }

    private sealed class NoNavigation : INavigator
    {
        public bool CanOpen(NavRef target) => false;
        public bool Open(NavRef target) => false;
    }
}

internal sealed class RecordingLibraryCommands : ILibraryCommands
{
    internal List<(string Action, long Id)> Calls { get; } = [];

    public Task HideTracksAsync(IReadOnlyList<long> ids) => Record("hide", ids[0]);
    public Task HideReleaseAsync(long id) => Record("hide album", id);
    public Task UnhideTracksAsync(IReadOnlyList<long> ids) => Record("unhide", ids[0]);
    public Task UnhideReleaseAsync(long id) => Record("unhide album", id);
    public Task TrashTracksAsync(IReadOnlyList<long> ids) => Record("trash", ids[0]);
    internal DateTimeOffset? UndoTrashTime { get; private set; }

    public Task UndoRestoreTrackAsync(long id, DateTimeOffset? trashedAt)
    {
        UndoTrashTime = trashedAt;
        return Record("trash", id);
    }

    public Task RestoreTracksAsync(IReadOnlyList<long> ids) => Record("restore", ids[0]);

    public Task<PurgeResult> PurgeNowAsync(IReadOnlyList<long> ids)
    {
        Calls.AddRange(ids.Select(id => ("purge", id)));
        return Task.FromResult(new PurgeResult(ids.Count, ids.Count, 0, false));
    }

    public Task<PurgeResult> EmptyTrashAsync() => throw new AssertionException("Deletion needs explicit confirmed IDs.");
    public Task<FindFileResult> FindFileAsync(long id) => throw new NotSupportedException();
    public Task RemoveMissingAsync(long id) => throw new NotSupportedException();
    public Task TrashReleaseAsync(long id) => throw new NotSupportedException();
    public Task<PocketMusic.Core.Library.Ui.LibraryUndo> UnhideWithUndoAsync(IReadOnlyList<long> trackIds, long? releaseId) => throw new NotSupportedException();

    public Task<PocketMusic.Core.Library.Ui.LibraryUndo> ChangeVisibilityAsync(IReadOnlyList<long> trackIds, bool trash, long? albumToHide = null) => throw new NotSupportedException();

    private Task Record(string action, long id)
    {
        Calls.Add((action, id));
        return Task.CompletedTask;
    }
}
