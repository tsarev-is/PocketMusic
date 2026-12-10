using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Crypto;
using PocketMusic.Core.DataSafety.Inbox;
using PocketMusic.Core.DataSafety.Migrations;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.DataSafety.Reconciliation;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Library.State;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Settings;
using PocketMusic.Tests.Library;
using PocketMusic.ViewModels;

namespace PocketMusic.Tests.DataSafety;

/// <summary>
/// The container of the Android host (the data safety block of <c>MainApplication</c>), rebuilt with the platform ports faked:
/// every service resolves, the placeholders of the library change are replaced, and the screens' view models get their sources.
/// </summary>
public sealed class CompositionTests
{
    private string _root = null!;

    [SetUp]
    public void Create()
    {
        _root = Path.Combine(Path.GetTempPath(), "pocketmusic-di-" + Guid.NewGuid().ToString("N"));
    }

    [TearDown]
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Test]
    public async Task EveryServiceResolvesAndThePlaceholdersAreReplaced()
    {
        await using var provider = Build();

        Assert.Multiple(() =>
        {
            Assert.That(provider.GetRequiredService<IPathReservations>(), Is.InstanceOf<PublishJournal>());
            Assert.That(provider.GetRequiredService<IStartupReconciliation>(), Is.InstanceOf<Reconciler>());
            Assert.That(provider.GetRequiredService<IInboxSink>(), Is.InstanceOf<InboxStabilityTracker>());
            Assert.That(provider.GetRequiredService<IPublishRequests>(), Is.InstanceOf<PublishQueue>());
            Assert.That(provider.GetRequiredService<IBackupService>(), Is.InstanceOf<BackupService>());
            Assert.That(provider.GetRequiredService<IBackupProbe>(), Is.InstanceOf<BackupProbe>());
            Assert.That(provider.GetRequiredService<RestoreService>(), Is.Not.Null);
            Assert.That(provider.GetRequiredService<IEnumerable<IRestoreParticipant>>().Count(), Is.EqualTo(3));
            Assert.That(provider.GetRequiredService<SafetyOverlaysViewModel>().Restore, Is.SameAs(provider.GetRequiredService<RestoreViewModel>()));
            Assert.That(provider.GetRequiredService<IRestoreOffers>(), Is.SameAs(provider.GetRequiredService<LibraryStartup>()));
        });
    }

    [Test]
    public async Task TheStartupGetsTheSafeMigratorTheSwitcherAndTheProbe()
    {
        await using var provider = Build();
        var startup = provider.GetRequiredService<LibraryStartup>();

        await startup.StartAsync();

        Assert.Multiple(() =>
        {
            Assert.That(startup.Status, Is.EqualTo(CollectionStatus.Ready));
            Assert.That(Directory.GetFiles(Path.Combine(_root, "files", "db"), "library.pre-v*"), Is.Empty, "a fresh database needs no copy");
            Assert.That(provider.GetRequiredService<Reconciler>().IsComplete, Is.True, "the reconciliation ran before the scan");
        });
    }

    private ServiceProvider Build()
    {
        var storage = new FakeStorageAccess(Path.Combine(_root, "Music", "PocketMusic"));
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(Microsoft.Extensions.Logging.Abstractions.NullLogger<>));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IStorageAccess>(storage);
        services.AddSingleton<IThumbnailRenderer, FakeThumbnailRenderer>();
        services.AddSingleton<IMediaIndexNotifier, FakeMediaIndexNotifier>();
        services.AddSingleton<IPathReservations, NoPathReservations>();
        services.AddSingleton<IInboxSink, LoggingInboxSink>();
        services.AddSingleton<IStartupReconciliation, CompletedStartupReconciliation>();
        services.AddSingleton(_ => new LibraryDatabase(Path.Combine(_root, "files", "db", "library.db")));
        services.AddSingleton<LibraryDbWriter>();
        services.AddSingleton<IMigrationRunner>(_ => new MigrationRunner());
        services.AddSingleton<AppStateStore>();
        services.AddSingleton<LibraryEvents>();
        services.AddSingleton<ScanProgressReporter>();
        services.AddSingleton<IScanProgress>(sp => sp.GetRequiredService<ScanProgressReporter>());
        services.AddSingleton<TagReader>();
        services.AddSingleton<ILibraryIndexer, LibraryIndexer>();
        services.AddSingleton(sp => new ThumbnailCache(
            Path.Combine(_root, "cache", "thumbnails"),
            sp.GetRequiredService<LibraryDbWriter>(),
            sp.GetRequiredService<IThumbnailRenderer>(),
            sp.GetRequiredService<TagReader>(),
            sp.GetRequiredService<ILogger<ThumbnailCache>>(), new Core.Platform.LocalFileSystem()));
        services.AddSingleton<IArtworkProvider>(sp => sp.GetRequiredService<ThumbnailCache>());
        services.AddSingleton<IThumbnailQueue>(sp => sp.GetRequiredService<ThumbnailCache>());
        services.AddSingleton<ILibraryScanner, LibraryScanner>();
        services.AddSingleton<ITrashPurger, TrashPurger>();
        services.AddSingleton<CollectionFolders>();
        services.AddSingleton<LibraryStartup>();
        services.AddSingleton<ICollectionStatus>(sp => sp.GetRequiredService<LibraryStartup>());

        // The data safety block of MainApplication.BuildServices, with the Android classes replaced by fakes.
        services.AddSingleton<IAppDirectories>(_ => new AppDirectories(Path.Combine(_root, "files"), Path.Combine(_root, "nobackup")));
        services.AddSingleton<IPublishFileSystem, LocalFileSystem>();
        services.AddSingleton<ICrashPoint, NoCrashPoint>();
        services.AddSingleton<IDeviceKeyWrapper, FakeDeviceKeyWrapper>();
        services.AddSingleton<IAeadCipher>(_ => new BclAeadCipher());
        services.AddSingleton<IDiagnosticsExport, FakeDiagnostics>();
        services.AddSingleton<ISettingsStore, SettingsStore>();
        services.AddSingleton<PublishJournal>();
        services.AddSingleton<IPathReservations>(sp => sp.GetRequiredService<PublishJournal>());
        services.AddSingleton<Publisher>();
        services.AddSingleton<Reconciler>();
        services.AddSingleton<IStartupReconciliation>(sp => sp.GetRequiredService<Reconciler>());
        services.AddSingleton<PublishQueue>();
        services.AddSingleton<IPublishRequests>(sp => sp.GetRequiredService<PublishQueue>());
        services.AddSingleton<InboxStabilityTracker>();
        services.AddSingleton<IInboxSink>(sp => sp.GetRequiredService<InboxStabilityTracker>());
        services.AddSingleton<SafeMigrator>();
        services.AddSingleton<BackupKeys>();
        services.AddSingleton<BackupPasswordService>();
        services.AddSingleton<BackupStatusStore>();
        services.AddSingleton<M3u8Exporter>();
        services.AddSingleton<SnapshotCatalog>();
        services.AddSingleton<BackupService>();
        services.AddSingleton<IBackupService>(sp => sp.GetRequiredService<BackupService>());
        services.AddSingleton<IBackupProbe, BackupProbe>();
        services.AddSingleton<FileBinder>();
        services.AddSingleton<RestoreBuilder>();
        services.AddSingleton<IRestoreParticipant, PlaybackRestoreParticipant>();
        services.AddSingleton<IRestoreParticipant, PublishQueueRestoreParticipant>();
        services.AddSingleton<IRestoreParticipant, ScannerRestoreParticipant>();
        services.AddSingleton<RestoreSwitcher>();
        services.AddSingleton<RestoreService>();
        services.AddSingleton<IDatabaseProblemSource>(sp => sp.GetRequiredService<LibraryStartup>());
        services.AddSingleton<IRestoreOffers>(sp => sp.GetRequiredService<LibraryStartup>());
        services.AddSingleton<DatabaseProblemViewModel>();
        services.AddSingleton<RestoreViewModel>();
        services.AddSingleton<RestoreOfferViewModel>();
        services.AddSingleton<SafetyOverlaysViewModel>();
        return services.BuildServiceProvider();
    }
}
