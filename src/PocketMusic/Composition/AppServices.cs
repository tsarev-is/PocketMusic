using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Crypto;
using PocketMusic.Core.DataSafety.Inbox;
using PocketMusic.Core.DataSafety.Migrations;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.DataSafety.Reconciliation;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Diagnostics;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Library.State;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Library;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Podcasts;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Core.Settings;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.DesignSystem;
using PocketMusic.Home;
using PocketMusic.Player;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.ViewModels;
using PocketMusic.Views;

namespace PocketMusic.Composition;

/// <summary>
/// The private folders of the app.
/// </summary>
/// <param name="Files">
/// The data of the app: the database, the secrets, the logs.
/// </param>
/// <param name="NoBackup">
/// The data the system neither clears nor copies: the journals, the staging copies.
/// </param>
/// <param name="Cache">
/// What can be made again.
/// </param>
public sealed record AppFolders(string Files, string NoBackup, string Cache);

/// <summary>
/// The services of the app that do not depend on the system. A head calls this first and adds its ports after it: the last
/// registration of a service wins.
/// </summary>
public static class AppServices
{
    /// <summary>
    /// Registers the shared services.
    /// </summary>
    /// <param name="services">
    /// The services of the head.
    /// </param>
    /// <param name="folders">
    /// The private folders of the app.
    /// </param>
    public static void AddPocketMusic(this IServiceCollection services, AppFolders folders)
    {
        services.AddSingleton<ISecretStore>(sp => sp.GetRequiredService<SecretStore>());
        services.AddSingleton(sp =>
        {
            // The store writes to the log itself, so it is asked for with the first message. It is kept: the last ones come after the services are closed.
            SecretStore? secrets = null;
            return new DiagnosticPrivacy(message => (secrets ??= sp.GetRequiredService<SecretStore>()).Redact(message), folders.Files);
        });
        services.AddSingleton<OutboundJournal>();
        services.AddSingleton<PocketMusic.Core.Analysis.CopyVerifier>();
        services.AddSingleton<PocketMusic.Core.Analysis.AnalysisStore>();
        services.AddSingleton<PocketMusic.Core.Analysis.Sound.SoundStore>();
        services.AddSingleton<PocketMusic.Core.Analysis.Sound.SoundAnalysis>();
        services.AddSingleton<PocketMusic.Core.Analysis.Sound.SoundWork>();
        services.AddSingleton<PocketMusic.Core.Analysis.AnalysisWork>();
        services.AddSingleton<PocketMusic.Core.Analysis.AnalysisJobQueue>();
        services.AddSingleton<PocketMusic.Core.Metadata.AcoustId.IAcoustIdLookup, PocketMusic.Core.Metadata.AcoustId.AcoustIdClient>();
        services.AddSingleton<PocketMusic.Core.Metadata.AcoustId.AcoustIdAccount>();
        services.AddSingleton<PocketMusic.Core.Metadata.AcoustId.AcoustIdWork>();
        services.AddSingleton<ExternalServices>();
        services.AddSingleton(sp =>
        {
            var external = sp.GetRequiredService<ExternalServices>();
            return new PocketMusic.Core.Settings.StreamingConsents(external.Podcasts, external.InternetRadio, new VideoPodcastConsent(external));
        });
        services.AddTransient<ExternalServicesViewModel>();
        services.AddTransient<OutboundLogViewModel>();
        services.AddSingleton(sp => new FileLoggerProvider(Path.Combine(folders.Files, "logs"),
            sp.GetRequiredService<TimeProvider>(), privacy: sp.GetRequiredService<DiagnosticPrivacy>()));
        services.AddSingleton<ILoggerProvider>(sp => sp.GetRequiredService<FileLoggerProvider>());
        services.AddSingleton<CrashReporter>();
        services.AddSingleton(sp => new ProcessExitLog(Path.Combine(folders.Files, "logs"),
            sp.GetRequiredService<FileLoggerProvider>(), sp.GetRequiredService<ILogger<ProcessExitLog>>()));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<SnackbarQueue>();
        services.AddSingleton<IPathReservations, NoPathReservations>();
        services.AddSingleton<IInboxSink, LoggingInboxSink>();
        services.AddSingleton<IStartupReconciliation, CompletedStartupReconciliation>();
        services.AddSingleton(_ => new LibraryDatabase(Path.Combine(folders.Files, "db", "library.db")));
        services.AddSingleton<PocketMusic.Core.Analysis.AlbumAnalysisRefresh>();
        services.AddSingleton<Action<Microsoft.Data.Sqlite.SqliteConnection>>(sp => sp.GetRequiredService<PocketMusic.Core.Analysis.AlbumAnalysisRefresh>().Flush);
        services.AddSingleton<LibraryDbWriter>();
        // Explicit: the container would pick the constructor taking IEnumerable<Migration> and pass an empty list.
        services.AddSingleton<IMigrationRunner>(_ => new MigrationRunner());
        services.AddSingleton<AppStateStore>();
        services.AddSingleton<LibraryEvents>();
        services.AddSingleton<ScanProgressReporter>();
        services.AddSingleton<IScanProgress>(sp => sp.GetRequiredService<ScanProgressReporter>());
        services.AddSingleton<TagReader>();
        services.AddSingleton<ILibraryIndexer, LibraryIndexer>();
        services.AddSingleton(sp => new ThumbnailCache(
            Path.Combine(folders.Cache, "thumbnails"),
            sp.GetRequiredService<LibraryDbWriter>(),
            sp.GetRequiredService<IThumbnailRenderer>(),
            sp.GetRequiredService<TagReader>(),
            sp.GetRequiredService<ILogger<ThumbnailCache>>(), sp.GetRequiredService<IPublishFileSystem>()));
        services.AddSingleton<IArtworkProvider>(sp => sp.GetRequiredService<ThumbnailCache>());
        services.AddSingleton<IThumbnailQueue>(sp => sp.GetRequiredService<ThumbnailCache>());
        services.AddSingleton<CollectionScanGate>();
        services.AddSingleton<ILibraryScanner, LibraryScanner>();
        services.AddSingleton<ITrashPurger, TrashPurger>();
        services.AddSingleton<ILibraryCommands, LibraryCommands>();
        services.AddSingleton<LibraryQueries>();
        services.AddSingleton<CollectionFolders>();
        services.AddSingleton<CollectionPathRepair>();
        services.AddSingleton<TelegramLeftovers>();
        services.AddSingleton<LibraryStartup>();
        services.AddSingleton<ICollectionStatus>(sp => sp.GetRequiredService<LibraryStartup>());
        services.AddSingleton<CollectionChangeHints>();
        services.AddSingleton<ScanStatusStripViewModel>();
        services.AddSingleton<AccessGateViewModel>();

        services.AddSingleton<PlaybackFileLeases>();
        services.AddSingleton<IPlaybackSnapshotStore, PlaybackSnapshotStore>();
        services.AddSingleton<IPlaybackCatalogue, LibraryPlaybackCatalogue>();
        services.AddSingleton<PlaybackChoices>();

        // Data safety. The registrations below replace the placeholders above: the last one for a service wins.
        services.AddSingleton<IAppDirectories>(_ => new AppDirectories(folders.Files, folders.NoBackup, folders.Cache));
        services.AddSingleton(sp => new ReplacementJournal(sp.GetRequiredService<IAppDirectories>().NoBackupDirectory,
            sp.GetRequiredService<ICrashPoint>(), sp.GetRequiredService<ILogger<ReplacementJournal>>()));
        services.AddSingleton(sp => new DocumentRenameJournal(sp.GetRequiredService<IAppDirectories>().NoBackupDirectory,
            sp.GetRequiredService<ICrashPoint>(), sp.GetRequiredService<ILogger<DocumentRenameJournal>>()));
        services.AddSingleton<PublishJournal>();
        services.AddSingleton<IPathReservations>(sp => sp.GetRequiredService<PublishJournal>());
        services.AddSingleton<Publisher>();
        services.AddSingleton<FileSwapService>();
        services.AddSingleton<PocketMusic.Core.Library.SharingIndex>();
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
        // Playback stops first (the playback service is the IPlaybackReset registered above).
        services.AddSingleton<IRestoreParticipant, PlaybackRestoreParticipant>();
        // A sync publishes files and writes into the library: it ends before the queue is paused.
        services.AddSingleton<PocketMusic.Core.Sync.SyncLibrary>();
        services.AddSingleton<PocketMusic.Core.Sync.SyncMoments>();
        services.AddSingleton<PocketMusic.Core.Sync.SyncSwitches>();
        services.AddSingleton<PocketMusic.Core.Sync.DeviceSync>();
        services.AddSingleton<PocketMusic.Core.Sync.DeviceLink>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Editions.IEditionPartner>(sp => sp.GetRequiredService<PocketMusic.Core.Sync.DeviceLink>());
        services.AddSingleton<IRestoreParticipant>(sp => sp.GetRequiredService<PocketMusic.Core.Sync.DeviceSync>());
        services.AddTransient<PocketMusic.Sync.DeviceSyncViewModel>();
        services.AddSingleton<PocketMusic.Sync.QueueArrivals>();
        // The import goes first: it waits for its publications, which the paused queue would never finish.
        services.AddSingleton<IRestoreParticipant, ImportRestoreParticipant>();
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

        // File import.
        services.AddSingleton<IStagingWriter, LocalStagingWriter>();
        services.AddSingleton<ImportStore>();
        services.AddSingleton<ImportTypeDetector>();
        services.AddSingleton<DeferredShares>();
        services.AddSingleton<ImportIntake>();
        services.AddSingleton<ZipExtractor>();
        services.AddSingleton<AlbumCoverPublisher>();
        services.AddSingleton<IImportPublishing, QueueImportPublishing>();
        services.AddSingleton<ImportService>();
        services.AddSingleton<ImportProgressService>();
        services.AddSingleton<FolderFinder>();
        services.AddSingleton<IImportPicker, AvaloniaImportPicker>();
        services.AddSingleton<PocketMusic.Core.Sources.Imports.HistoryExportCache>();
        services.AddSingleton<PocketMusic.Imports.IHistoryFilePicker, PocketMusic.Views.AvaloniaHistoryFilePicker>();
        services.AddSingleton<PocketMusic.Core.Library.Ui.LibraryCatalogue>();
        services.AddSingleton<PocketMusic.Core.Library.Ui.ListStateStore>();
        services.AddSingleton<PocketMusic.Core.Library.Ui.PinService>();
        services.AddSingleton<PocketMusic.Core.Library.Ui.PlaylistService>();
        services.AddSingleton<PocketMusic.Core.Library.SmartPlaylists.SmartPlaylistService>();
        services.AddSingleton<IPlaylistRepository>(sp => sp.GetRequiredService<PocketMusic.Core.Library.Ui.PlaylistService>());
        services.AddSingleton<PocketMusic.Library.LibraryActions>();
        services.AddSingleton<IPlaylistLookup, PocketMusic.Library.PlaylistLookup>();
        services.AddSingleton<SaveQueueViewModel>();
        services.AddSingleton<ITrackMenuPresenter>(sp => sp.GetRequiredService<PocketMusic.Library.LibraryActions>());
        services.AddSingleton<ImportSheetViewModel>();
        services.AddSingleton<ImportStatusStripViewModel>();
        services.AddSingleton<ImportSummaryPresenter>();
        services.AddSingleton<FolderStepViewModel>();
        services.AddSingleton<ImportEntryViewModel>();

        // Listening journal, Continue positions and Favorites.
        services.AddSingleton(JournalTuning.Default);
        services.AddSingleton<ListeningJournal>();
        services.AddSingleton<PlayEventRepository>();
        services.AddSingleton<ListenStatsRepository>();
        services.AddSingleton<ResumePointRepository>();
        services.AddSingleton<FeedbackRepository>();
        services.AddSingleton<ReactionSignalService>();
        services.AddSingleton<ResumePointStore>();
        services.AddSingleton<DatabaseContinuePlaylistSource>();
        services.AddSingleton<IContinuePlaylistSource>(sp => sp.GetRequiredService<DatabaseContinuePlaylistSource>());
        services.AddSingleton<ContinueService>();
        services.AddSingleton<IContinueProvider>(sp => sp.GetRequiredService<ContinueService>());
        services.AddSingleton<FavoritesService>();
        services.AddSingleton<IFavoritesService>(sp => sp.GetRequiredService<FavoritesService>());
        // After the playback participant: its reset closes the open event on the player thread before the journal is paused.
        services.AddSingleton<IRestoreParticipant, JournalRestoreParticipant>();
        services.AddTransient<FavoriteStateViewModel>();

        // Recommendations v1: the taste, the graph of artists, the ranking, the reactions and the measures. Only the
        // graph asks the network, about the artists of the library by their MusicBrainz IDs, and for these by the name and one track.
        services.AddSingleton<PocketMusic.Core.Recommendations.Taste.AffinityStore>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Graph.ArtistGraphStore>();
        services.AddSingleton(sp => new PocketMusic.Core.Metadata.ListenBrainz.ListenBrainzClient(
            sp.GetRequiredService<PocketMusic.Core.Networking.OutboundHttpClientFactory>().CreateClient(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.MetadataCache>(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.MetadataUserAgent>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PocketMusic.Core.Metadata.ListenBrainz.ListenBrainzClient>>()));
        services.AddSingleton(sp => new PocketMusic.Core.Recommendations.Graph.ArtistGraphRefresh(
            sp.GetRequiredService<LibraryDbWriter>(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.ListenBrainz.ListenBrainzClient>(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.MusicBrainz.MusicBrainzClient>(),
            sp.GetRequiredService<ExternalServices>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PocketMusic.Core.Recommendations.Graph.ArtistGraphRefresh>>(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.Enrichment.IPlayingTracks>()));
        // The facets of the taste by the sound and the moods of «Моё радио»; without the model of the sound both are empty.
        services.AddSingleton<PocketMusic.Core.Recommendations.Facets.FacetStore>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Facets.MoodCatalog>();
        services.AddTransient<MoodChipsViewModel>();
        services.AddSingleton<PocketMusic.Core.Recommendations.RecommendationService>();
        // Tracks outside the collection in the radio and the mixes: a night search fills the pool; only
        // the stream of a chosen track is asked for while it plays, and it is kept in the cache of the app.
        services.AddSingleton<NetworkTrackAccess>();
        services.AddSingleton<INetworkTrackAccess>(sp => sp.GetRequiredService<NetworkTrackAccess>());
        services.AddSingleton<NetworkTrackStore>();
        // What the editions and the radio will play is received ahead, only while the app is not on the screen and no music plays.
        services.AddSingleton<PocketMusic.Core.Platform.AppPresence>();
        // «Фоновые процессы»: what the app does by itself, and what the owner starts by hand.
        services.AddSingleton<PocketMusic.Core.Background.BackgroundSwitches>();
        services.AddSingleton<PocketMusic.Core.Background.BackgroundPower>();
        services.AddSingleton<PocketMusic.Core.Background.BackgroundProcesses>();
        services.AddSingleton<PocketMusic.Settings.BackgroundSettingsViewModel>();
        services.AddSingleton<PocketMusic.Settings.QuickSetupViewModel>();
        services.AddSingleton<LibraryQuestionsViewModel>();
        services.AddSingleton<BackgroundCalm>();
        services.AddSingleton<NetworkPoolJob>();
        services.AddSingleton<INetworkStreamSource>(sp => sp.GetRequiredService<PocketMusic.Core.Sources.YouTube.YouTubeStreamResolver>());
        services.AddSingleton<EpisodeStream>();
        // The start of a track from the network, measured by stages for the log and the debug command.
        services.AddSingleton<NetworkStartTimeline>();
        services.AddSingleton(sp => new NetworkStreamResolver(sp.GetRequiredService<INetworkStreamSource>(), sp.GetRequiredService<NetworkTrackStore>(),
            sp.GetRequiredService<INetworkTrackAccess>(), sp.GetRequiredService<INetworkTrackCache>(), () => sp.GetRequiredService<NetworkTrackAccess>().WifiOnly,
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<NetworkStreamResolver>>(), sp.GetRequiredService<NetworkStartTimeline>()));
        services.AddSingleton<NetworkStreamGuard>();
        services.AddSingleton<INetworkPlayback, NetworkPlayback>();
        services.AddSingleton<NetworkCacheLimit>();
        services.AddSingleton<NetworkTrackFiles>();
        services.AddSingleton(sp => new NetworkLoudness(sp.GetRequiredService<NetworkTrackFiles>(), sp.GetRequiredService<PocketMusic.Core.Analysis.IAudioAnalyzer>(),
            sp.GetRequiredService<LibraryDbWriter>(), Path.Combine(folders.Cache, "network-loudness"), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<NetworkLoudness>>(), sp.GetRequiredService<PocketMusic.Core.Analysis.IAnalysisConditions>(),
            sp.GetRequiredService<PocketMusic.Core.Analysis.DecodeGuard>()));
        services.AddSingleton(sp => new NetworkTrackKeeper(sp.GetRequiredService<NetworkTrackStore>(), sp.GetRequiredService<PocketMusic.Core.Acquisition.DownloadCoordinator>(),
            sp.GetRequiredService<LibraryDbWriter>(), sp.GetRequiredService<ILogger<NetworkTrackKeeper>>(), sp.GetRequiredService<FavoritesService>(),
            sp.GetRequiredService<PocketMusic.Core.Acquisition.DownloadJobStore>(), sp.GetRequiredService<PlayEventRepository>(), sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<INetworkTrackCache>()));
        services.AddSingleton<PocketMusic.Core.Sharing.TrackSharing>();
        services.AddSingleton<PocketMusic.Sharing.TrackShareActions>();
        services.AddSingleton(sp => new PocketMusic.Core.Acquisition.Discography.SongAlbums(sp.GetRequiredService<LibraryDbWriter>(), sp.GetRequiredService<NetworkTrackStore>(),
            sp.GetRequiredService<PocketMusic.Core.Sources.YouTube.YouTubeMusicSearch>(), sp.GetRequiredService<PocketMusic.Core.Sources.SoundCloud.SoundCloudCatalog>(),
            async (album, token) => (await sp.GetRequiredService<PocketMusic.Core.Acquisition.Discography.DiscographyCatalog>().EditionsAsync(new(album.Artist ?? ""),
                new(album.Id, album.Title, PocketMusic.Core.Acquisition.Discography.ReleaseTypes.None), null, true, token).ConfigureAwait(false)).Select(e => e.Tracks.Count).FirstOrDefault(),
            sp.GetRequiredService<ILogger<PocketMusic.Core.Acquisition.Discography.SongAlbums>>()));
        services.AddSingleton<PocketMusic.NetworkTracks.SongAlbumFlow>();
        services.AddSingleton<PocketMusic.Core.Library.Indexing.ArtistJoins>();
        services.AddSingleton<PocketMusic.Library.ArtistCorrectionFlow>();
        services.AddSingleton<PocketMusic.NetworkTracks.NetworkTrackActions>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Control.TasteReactions>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Control.TasteReset>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Evaluation.ExposureLog>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Evaluation.RecommendationMetrics>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Evaluation.IPopularityObserver, PocketMusic.Core.Recommendations.Evaluation.PopularityScale>();
        services.AddSingleton<PocketMusic.Recommendations.RecommendationActions>();
        services.AddTransient<PocketMusic.Settings.SoundAnalysisViewModel>();
        services.AddTransient<PocketMusic.Recommendations.RecommendationSettingsViewModel>();

        // Generated lists, radio, smart shuffle and «Автопродолжение». Only the feed of new releases and the night
        // search for «Можно скачать» ask the network, each under its own operation.
        services.AddSingleton<PocketMusic.Core.Recommendations.Editions.EditionStore>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Editions.EditionService>();
        services.AddSingleton(sp => new PocketMusic.Core.Recommendations.Editions.FreshReleases(sp.GetRequiredService<LibraryDbWriter>(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.ListenBrainz.ListenBrainzClient>(), sp.GetRequiredService<ExternalServices>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PocketMusic.Core.Recommendations.Editions.FreshReleases>>(), sp.GetRequiredService<PocketMusic.Core.Metadata.Enrichment.IPlayingTracks>()));
        services.AddSingleton(sp => new PocketMusic.Core.Recommendations.Fragments.FragmentSource(sp.GetRequiredService<PocketMusic.Core.Networking.OutboundHttpClientFactory>(),
            sp.GetRequiredService<IAppDirectories>()));
        services.AddSingleton<PocketMusic.Core.Recommendations.Fragments.ICandidateSound, PocketMusic.Core.Recommendations.Fragments.CandidateSound>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Editions.DiscoveryShelf>();
        services.AddSingleton<PocketMusic.Core.Sources.ICandidateSource>(sp => sp.GetRequiredService<PocketMusic.Core.Sources.YouTube.YouTubeMusicSearch>());
        services.AddSingleton<PocketMusic.Core.Sources.ICandidateSource>(sp => sp.GetRequiredService<PocketMusic.Core.Sources.Bandcamp.BandcampClient>());
        services.AddSingleton<PocketMusic.Core.Sources.ICandidateSource>(sp => sp.GetRequiredService<PocketMusic.Core.Sources.SoundCloud.SoundCloudSearch>());
        services.AddSingleton<PocketMusic.Core.Sources.IStyleReleases>(sp => sp.GetRequiredService<PocketMusic.Core.Sources.Bandcamp.BandcampClient>());
        services.AddSingleton<PocketMusic.Core.Recommendations.Endless.EndlessQueue>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Editions.IReleaseOffers, PocketMusic.Core.Recommendations.Editions.ReleaseOffers>();
        services.AddSingleton<PocketMusic.Editions.OfferActions>();
        services.AddSingleton<PocketMusic.Editions.RadioActions>();

        // «Итоги» of a month and «Мой год»: made of the listening journal on the phone; a picture only by a press.
        services.AddSingleton<PocketMusic.Core.Recommendations.Recaps.RecapStore>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Recaps.RecapService>();

        // App shell: tabs, mini player, «Сейчас играет», queue, home, lyrics. ShellNavigator replaces NoImportNavigator.
        services.AddSingleton<ShellQueries>();
        services.AddSingleton<LyricsTagReader>();
        services.AddSingleton<LyricsRepository>();
        services.AddSingleton<ILyricsSource>(sp => sp.GetRequiredService<LyricsRepository>());
        services.AddSingleton<LyricsIndexer>();
        services.AddSingleton<ITrackFacts, LibraryTrackFacts>();
        services.AddSingleton(sp => new NetworkCovers(sp.GetRequiredService<PocketMusic.Core.Sources.IArtworkSource>(), sp.GetRequiredService<INetworkTrackAccess>(),
            () => sp.GetRequiredService<NetworkTrackAccess>().WifiOnly, sp.GetRequiredService<ThumbnailCache>()));
        services.AddSingleton<ITrackInfoSource, CatalogueTrackInfoSource>();
        services.AddSingleton<PlaybackSession>();
        services.AddSingleton(sp => PocketMusic.Library.LibraryPages.Register(new PageRegistry(), sp));
        services.AddSingleton<ShellNavigator>();
        services.AddSingleton<INavigator>(sp => sp.GetRequiredService<ShellNavigator>());
        services.AddSingleton<IImportNavigator, PocketMusic.Library.LibraryImportNavigator>();
        services.AddSingleton<MiniPlayerViewModel>();
        services.AddSingleton<QueueSheetViewModel>();
        services.AddSingleton<ITrackSoundSource, LibraryTrackSound>();
        services.AddSingleton<Func<PocketMusic.Health.TagEditorViewModel>>(sp => sp.GetRequiredService<PocketMusic.Health.TagEditorViewModel>);
        services.AddSingleton<NowPlayingViewModel>();
        services.AddSingleton<ITrackDetailsPresenter>(sp => sp.GetRequiredService<NowPlayingViewModel>());
        services.AddSingleton<PlaybackMessagePresenter>();
        services.AddSingleton<IHomeSource, LibraryHomeSource>();
        services.AddSingleton<HomeArtwork>();
        services.AddSingleton<HomeViewModel>();
        services.AddSingleton<PocketMusic.Core.Recommendations.Stats.IStatistics, PocketMusic.Core.Recommendations.Stats.StatisticsReader>();
        services.AddTransient<PocketMusic.Stats.StatisticsViewModel>();
        // Local search: the FTS5 index, the search service, the history, on-device voice input and the tab root.
        services.AddSingleton<PocketMusic.Core.Search.Index.SearchIndexMaintainer>();
        services.AddSingleton<PocketMusic.Core.Search.Index.ISearchIndexStatus>(sp => sp.GetRequiredService<PocketMusic.Core.Search.Index.SearchIndexMaintainer>());
        services.AddSingleton<IRestoreParticipant, PocketMusic.Core.Search.Index.SearchRestoreParticipant>();
        services.AddSingleton<PocketMusic.Core.Search.SearchService>();
        services.AddSingleton<PocketMusic.Core.Search.SearchHistory>();

        // Android Auto: the tree, the voice and the covers over the collection only.
        services.AddSingleton(sp => new PocketMusic.Core.Playback.Car.CarCatalogue(sp.GetRequiredService<LibraryDbWriter>(),
            sp.GetRequiredService<PocketMusic.Core.Library.Ui.LibraryCatalogue>(), sp.GetRequiredService<PocketMusic.Core.Recommendations.Editions.EditionStore>(),
            sp.GetRequiredService<PocketMusic.Core.Search.Index.ISearchIndexStatus>(), sp.GetRequiredService<ILogger<PocketMusic.Core.Search.SearchService>>(),
            sp.GetRequiredService<TimeProvider>(),
            () => sp.GetRequiredService<IStorageAccess>().AwaitingUpgradeGrant || sp.GetRequiredService<IDatabaseProblemSource>().Problem is not null,
            sp.GetRequiredService<INetworkTrackAccess>()));
        services.AddSingleton<PocketMusic.Core.Playback.Car.CarBrowseTree>();
        services.AddSingleton<PocketMusic.Core.Playback.Car.CarPlayback>();
        services.AddSingleton<PocketMusic.Search.ISearchHost, PocketMusic.Search.SearchHost>();
        services.AddSingleton<PocketMusic.Core.Sources.Links.IMusicLinkResolver>(sp =>
            new PocketMusic.Core.Sources.Links.MusicLinkResolver(
                sp.GetRequiredService<PocketMusic.Core.Networking.OutboundHttpClientFactory>().CreateClient(),
                sp.GetRequiredService<PocketMusic.Core.Metadata.MetadataUserAgent>(), sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<PocketMusic.Core.Sources.Links.MusicLinkResolver>>()));
        services.AddSingleton<PocketMusic.Search.SearchViewModel>();
        services.AddSingleton(sp => PocketMusic.Search.SearchPages.Root(PocketMusic.Library.LibraryPages.Root(ShellRoots.Register(new TabRootRegistry(), sp.GetRequiredService<HomeViewModel>()), sp.GetRequiredService<PocketMusic.Library.LibraryActions>()), sp));
        services.AddSingleton<ShellViewModel>();

        // Settings and local diagnostics.
        services.AddSingleton<ISettingsStore, SettingsStore>();
        services.AddSingleton<IRestoreParticipant>(sp => (SettingsStore)sp.GetRequiredService<ISettingsStore>());
        services.AddSingleton<IRestoreParticipant>(sp => sp.GetRequiredService<TelegramLeftovers>());
        services.AddSingleton<PlaybackSettingsBridge>();
        services.AddSingleton<BackgroundCache>();
        services.AddSingleton<IStorageSettings, StorageSettings>();
        services.AddSingleton(sp => new DiagnosticsArchive(sp.GetRequiredService<FileLoggerProvider>(),
            Path.Combine(folders.Cache, "export")));
        services.AddSingleton<ISettingsRestore>(sp => sp.GetRequiredService<RestoreViewModel>());
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<StoredItemsViewModel>();
        services.AddTransient(sp => new FolderSearchViewModel(
            ActivatorUtilities.CreateInstance<FolderStepViewModel>(sp, ActivatorUtilities.CreateInstance<FolderFinder>(sp), false),
            sp.GetRequiredService<AccessGateViewModel>(), sp.GetRequiredService<IStorageAccess>()));

        // Downloads: jobs in the database, one UIDT executor, the page «Загрузки» and automatic work in portions.
        services.AddSingleton<PocketMusic.Core.Sources.YouTube.ChannelSearch>();
        services.AddSingleton<PocketMusic.Core.Sources.ISource, PocketMusic.Core.Sources.YouTube.YouTubeSource>();
        services.AddSingleton<PocketMusic.Core.Sources.Bandcamp.BandcampClient>();
        services.AddSingleton<PocketMusic.Core.Sources.Bandcamp.BandcampDiscography>();
        services.AddSingleton<PocketMusic.Core.Sources.ISource, PocketMusic.Core.Sources.Bandcamp.BandcampSource>();
        services.AddSingleton<PocketMusic.Core.Sources.ISearchSource>(sp => sp.GetRequiredService<PocketMusic.Core.Sources.Bandcamp.BandcampClient>());
        services.AddSingleton<PocketMusic.Downloads.ILinkIntake, PocketMusic.Downloads.LinkIntake>();
        services.AddSingleton<PocketMusic.Core.Acquisition.DownloadJobStore>();
        services.AddSingleton<PocketMusic.Core.Extractor.IExtractorVersionReferences>(sp => sp.GetRequiredService<PocketMusic.Core.Acquisition.DownloadJobStore>());
        services.AddSingleton<PocketMusic.Core.Acquisition.IDownloadEngine, PocketMusic.Core.Acquisition.YtDlpDownloadEngine>();
        services.AddSingleton<PocketMusic.Core.Acquisition.IDownloadFiles, PocketMusic.Core.Acquisition.LocalDownloadFiles>();
        services.AddSingleton<PocketMusic.Core.Acquisition.DownloadFileReplacement>();
        services.AddSingleton<PocketMusic.Core.Acquisition.IMaintenanceWork, PocketMusic.Core.Acquisition.DownloadedWebmCheck>();
        services.AddSingleton(sp => new PocketMusic.Core.Acquisition.DownloadRunner(
            sp.GetRequiredService<PocketMusic.Core.Acquisition.DownloadJobStore>(),
            sp.GetRequiredService<PocketMusic.Core.Acquisition.IDownloadEngine>(),
            sp.GetRequiredService<IMediaVerifier>(),
            sp.GetRequiredService<IPublishRequests>(),
            sp.GetRequiredService<IStorageAccess>(),
            sp.GetRequiredService<INetworkStatus>(),
            sp.GetRequiredService<PocketMusic.Core.Acquisition.IDownloadFiles>(),
            sp.GetRequiredService<IAppDirectories>(),
            sp.GetRequiredService<ILogger<PocketMusic.Core.Acquisition.DownloadRunner>>(),
            enrichment: sp.GetService<PocketMusic.Core.Acquisition.IDownloadEnrichment>(),
            covers: sp.GetRequiredService<PocketMusic.Core.Acquisition.Discography.DiscographyCovers>(),
            tags: sp.GetRequiredService<PocketMusic.Core.Metadata.Enrichment.TagWriter>(),
            replacement: sp.GetRequiredService<PocketMusic.Core.Acquisition.DownloadFileReplacement>(),
            downloadCovers: sp.GetRequiredService<PocketMusic.Core.Metadata.CoverArt.DownloadCoverService>(),
            trackSearch: sp.GetRequiredService<PocketMusic.Core.Sources.YouTube.YouTubeMusicSearch>(),
            startupGate: token => AppStart.WaitForDownloadStartupAsync(sp, token),
            cached: sp.GetRequiredService<NetworkTrackFiles>(), calm: sp.GetRequiredService<BackgroundCalm>()));
        services.AddSingleton<PocketMusic.Core.Acquisition.DownloadCoordinator>();
        services.AddSingleton<PocketMusic.Core.Acquisition.MaintenanceBatches>();
        services.AddSingleton<PocketMusic.Downloads.DownloadsViewModel>();

        // Search of the network: sources, the pipeline of results, the wishlist and the preview of a copy.
        services.AddSingleton<PocketMusic.Core.Sources.YouTube.YouTubeArtistPage>();
        services.AddSingleton<PocketMusic.Core.Sources.ISearchSource>(sp => sp.GetRequiredService<PocketMusic.Core.Sources.YouTube.YouTubeMusicSearch>());
        CoverServices.Register(services);
        services.AddSingleton<PocketMusic.Core.Search.Online.AlbumTotals>();
        services.AddSingleton<PocketMusic.Core.Search.Online.CollectionMatcher>();
        services.AddSingleton<PocketMusic.Core.Search.Online.IRecordingIdentity, PocketMusic.Core.Search.Online.CachedRecordingIdentity>();
        services.AddSingleton<PocketMusic.Core.Search.Online.OnlineSearch>();
        services.AddSingleton<PocketMusic.Core.Search.Online.SearchSessionStore>();
        services.AddSingleton<PocketMusic.Discography.DiscographyPages>();
        services.AddSingleton<PocketMusic.Core.Acquisition.Discography.DiscographyStore>();
        services.AddSingleton<PocketMusic.Core.Acquisition.Discography.YouTubeDiscography>();
        services.AddSingleton<PocketMusic.Core.Acquisition.Discography.IAlbumTracklists>(sp =>
            sp.GetRequiredService<PocketMusic.Core.Acquisition.Discography.YouTubeDiscography>());
        services.AddSingleton<PocketMusic.Core.Acquisition.Discography.DiscographyCatalog>();
        services.AddSingleton<PocketMusic.Core.Sources.YouTube.YouTubeVideoChannels>();
        services.AddSingleton<PocketMusic.Core.Acquisition.Discography.ArtistSongSearch>();
        services.AddSingleton<PocketMusic.Core.Acquisition.Discography.DiscographyDownloads>();
        services.AddSingleton<PocketMusic.Core.Acquisition.Discography.DiscographyCovers>();
        services.AddSingleton<PocketMusic.Core.Acquisition.WishlistStore>();
        services.AddSingleton<PocketMusic.Core.Acquisition.Follow.ArtistFollows>();
        services.AddSingleton<PocketMusic.Core.Acquisition.Follow.ISubscriptionDownloads, PocketMusic.Core.Acquisition.Follow.SubscriptionDownloads>();
        services.AddSingleton<PocketMusic.Core.Acquisition.Follow.FollowCheck>();
        services.AddSingleton<PocketMusic.Core.Acquisition.WishlistDownloads>();
        services.AddSingleton<PocketMusic.Core.Acquisition.WishlistOwnership>();
        services.AddSingleton<PocketMusic.Core.Acquisition.NetworkTrackDownloads>();
        services.AddSingleton<PocketMusic.Downloads.IWishlistSink, PocketMusic.Downloads.WishlistSink>();
        services.AddSingleton<PocketMusic.Core.Sources.YouTube.YouTubeStreamResolver>();
        services.AddSingleton<PocketMusic.Core.Preview.IPreviewStreamResolver, PocketMusic.Core.Sources.Bandcamp.SourcePreviewResolver>();
        services.AddSingleton<PocketMusic.Core.Playback.IPreviewMarker, PocketMusic.Core.Playback.PreviewMarkerStore>();
        services.AddSingleton<PocketMusic.Core.Preview.PreviewController>();
        services.AddSingleton<PocketMusic.Downloads.ICandidatePreview, PocketMusic.Downloads.CandidatePreview>();
        services.AddSingleton<PocketMusic.Downloads.IStagedCopyPreview, PocketMusic.Downloads.StagedCopyPreview>();
        services.AddSingleton<PocketMusic.Search.NetworkSearchActions>();

        services.AddSingleton<SoulseekShares>();
        services.AddSingleton<PocketMusic.Core.Metadata.Enrichment.IUploadingFiles>(sp => sp.GetRequiredService<SoulseekShares>());
        services.AddSingleton(sp => new SoulseekSession(sp.GetRequiredService<LibraryDbWriter>(), sp.GetRequiredService<ISecretStore>(),
            sp.GetRequiredService<OutboundBoundary>(), sp.GetRequiredService<INetworkStatus>(), sp.GetRequiredService<IStorageAccess>(),
            sp.GetRequiredService<LibraryEvents>(), sp.GetRequiredService<SoulseekShares>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<SoulseekSession>>(), () => new SoulseekWire(sp.GetRequiredService<SoulseekShares>(),
                sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<SoulseekWire>>())));
        services.AddSingleton<SoulseekSearch>();
        services.AddSingleton<PocketMusic.Core.Sources.ISearchSource>(sp => sp.GetRequiredService<SoulseekSearch>());
        services.AddSingleton<PocketMusic.Core.Sources.ISource, SoulseekDownload>();
        services.AddTransient<SoulseekSettingsViewModel>();

        // SoundCloud: search, account catalog and preview through api-v2, downloads of streams through yt-dlp.
        services.AddSingleton<PocketMusic.Core.Sources.SoundCloud.SoundCloudHealth>();
        services.AddSingleton<PocketMusic.Core.Sources.SoundCloud.SoundCloudClient>();
        services.AddSingleton<PocketMusic.Core.Sources.SoundCloud.SoundCloudSearch>();
        services.AddSingleton<PocketMusic.Core.Sources.ISearchSource>(sp => sp.GetRequiredService<PocketMusic.Core.Sources.SoundCloud.SoundCloudSearch>());
        services.AddSingleton<PocketMusic.Core.Sources.SoundCloud.SoundCloudCatalog>();
        services.AddSingleton<PocketMusic.Core.Sources.ISource, PocketMusic.Core.Sources.SoundCloud.SoundCloudSource>();
        services.AddSingleton<PocketMusic.Core.Preview.ISourcePreviewResolver, PocketMusic.Core.Sources.SoundCloud.SoundCloudStreamResolver>();
        services.AddSingleton<PocketMusic.Core.Sources.IArtistAliases, PocketMusic.Core.Sources.LibraryArtistAliases>();
        services.AddSingleton<PocketMusic.Core.Preview.PreviewStreamGuard>();

        services.AddSingleton(sp => new PodcastStore(sp.GetRequiredService<LibraryDbWriter>(), sp.GetRequiredService<TimeProvider>(),
            Path.Combine(folders.Files, "podcasts")));
        services.AddSingleton(sp =>
        {
            var podcasts = new PodcastDownloads(sp.GetRequiredService<PodcastStore>(),
                sp.GetRequiredService<Core.Networking.OutboundHttpClientFactory>().CreateClient(), sp.GetRequiredService<ExternalServices>(),
                sp.GetRequiredService<IAppSettings>(), sp.GetRequiredService<ILogger<PodcastDownloads>>(), sp.GetRequiredService<IBackgroundWork>(),
                sp.GetRequiredService<VideoAudio>());
            sp.GetRequiredService<PocketMusic.Core.Acquisition.DownloadCoordinator>().WifiOnlyChanged += podcasts.FollowWifiRule;
            return podcasts;
        });
        services.AddSingleton<VideoAudio>();
        services.AddSingleton(sp =>
        {
            var outbound = sp.GetRequiredService<Core.Networking.OutboundHttpClientFactory>();
            return new VideoPodcasts(sp.GetRequiredService<PodcastStore>(), outbound.CreateClient(), outbound, sp.GetRequiredService<ExternalServices>(),
                sp.GetRequiredService<PocketMusic.Core.Platform.IExtractorRuntime>(), sp.GetRequiredService<IAppDirectories>(),
                sp.GetRequiredService<PocketMusic.Core.Sources.YouTube.YouTubeVideoChannels>(), sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<VideoPodcasts>>());
        });
        services.AddSingleton(sp => new PodcastRefresh(sp.GetRequiredService<PodcastStore>(),
            sp.GetRequiredService<Core.Networking.OutboundHttpClientFactory>().CreateClient(), sp.GetRequiredService<ExternalServices>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<PodcastDownloads>(), sp.GetRequiredService<ILogger<PodcastRefresh>>(),
            sp.GetRequiredService<VideoPodcasts>()));
        services.AddSingleton(sp => new PodcastSearchClient(sp.GetRequiredService<Core.Networking.OutboundHttpClientFactory>().CreateClient(),
            sp.GetRequiredService<ExternalServices>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<PocketMusic.Podcasts.PodcastConsent>();
        services.AddTransient<PocketMusic.Podcasts.PodcastViewModel>();

        // Internet radio: the catalog of Radio Browser and the streams of the stations, under «Интернет-радио».
        services.AddSingleton(sp => new PocketMusic.Core.InternetRadio.RadioStations(sp.GetRequiredService<LibraryDbWriter>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => new PocketMusic.Core.InternetRadio.RadioBrowserClient(
            sp.GetRequiredService<PocketMusic.Core.Networking.OutboundHttpClientFactory>().CreateClient(),
            sp.GetRequiredService<ExternalServices>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PocketMusic.Core.InternetRadio.RadioBrowserClient>>()));
        services.AddSingleton(sp => new PocketMusic.Core.InternetRadio.RadioStreamGuard(sp.GetRequiredService<ExternalServices>(),
            sp.GetRequiredService<OutboundJournal>(), sp.GetRequiredService<ILogger<PocketMusic.Core.InternetRadio.RadioStreamGuard>>(),
            sp.GetRequiredService<PocketMusic.Core.InternetRadio.RadioStations>(), sp.GetRequiredService<IAppSettings>()));
        services.AddSingleton<PocketMusic.InternetRadio.RadioConsentViewModel>();
        services.AddSingleton<PocketMusic.InternetRadio.RadioActions>();
        services.AddSingleton<PocketMusic.InternetRadio.RadioViewModel>();
        services.AddSingleton(sp => new PocketMusic.Core.InternetRadio.RadioLinkCheck(
            sp.GetRequiredService<PocketMusic.Core.Networking.OutboundHttpClientFactory>().CreateClient(),
            sp.GetRequiredService<ExternalServices>(), sp.GetRequiredService<PocketMusic.Core.InternetRadio.RadioStations>(),
            sp.GetRequiredService<ILogger<PocketMusic.Core.InternetRadio.RadioLinkCheck>>(), sp.GetRequiredService<IAppSettings>()));

        // Metadata enrichment: MusicBrainz and Cover Art Archive through the outbound boundary, identification of imported tracks and tag writes.
        services.AddSingleton(PocketMusic.Core.Metadata.MetadataTuning.Default);
        services.AddSingleton(sp => PocketMusic.Core.Metadata.MetadataUserAgent.ForBuild(sp.GetRequiredService<InstalledVersion>().Name));
        services.AddSingleton<PocketMusic.Core.Metadata.MetadataCache>();
        services.AddSingleton<PocketMusic.Core.Metadata.MusicBrainz.MusicBrainzQueue>();
        services.AddSingleton(sp => new PocketMusic.Core.Metadata.MusicBrainz.MusicBrainzClient(
            sp.GetRequiredService<PocketMusic.Core.Networking.OutboundHttpClientFactory>().CreateClient(transport =>
                new PocketMusic.Core.Networking.HostRequestSpacing(transport, sp.GetRequiredService<PocketMusic.Core.Metadata.MetadataTuning>().RequestInterval, sp.GetRequiredService<TimeProvider>(), "musicbrainz.org")),
            sp.GetRequiredService<PocketMusic.Core.Metadata.MusicBrainz.MusicBrainzQueue>(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.MetadataCache>(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.MetadataUserAgent>(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.MetadataTuning>(),
            sp.GetRequiredService<ILogger<PocketMusic.Core.Metadata.MusicBrainz.MusicBrainzClient>>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => new PocketMusic.Core.Metadata.CoverArt.CoverArtClient(
            sp.GetRequiredService<PocketMusic.Core.Networking.OutboundHttpClientFactory>().CreateClient(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.MetadataCache>(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.MetadataUserAgent>(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.MetadataTuning>(),
            sp.GetRequiredService<IPublishFileSystem>(),
            Path.Combine(folders.Files, "covers"),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PocketMusic.Core.Metadata.CoverArt.CoverArtClient>>()));
        services.AddSingleton<PocketMusic.Core.Acquisition.IMaintenanceWork>(sp => sp.GetRequiredService<PocketMusic.Core.Metadata.CoverArt.CoverRefreshWork>());
        services.AddSingleton<PocketMusic.Core.Metadata.Enrichment.Identifier>();
        services.AddSingleton<PocketMusic.Core.Metadata.Enrichment.TagWriter>();
        services.AddSingleton<PocketMusic.Core.Metadata.Enrichment.IPlayingTracks, PocketMusic.Core.Metadata.Enrichment.PlaybackInUse>();
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<PocketMusic.Core.Metadata.Enrichment.FileRewriter>(sp,
            Path.Combine(folders.NoBackup, "album-pictures")));
        services.AddSingleton<PocketMusic.Core.Metadata.Enrichment.EnrichmentStore>();
        services.AddSingleton<PocketMusic.Core.Metadata.Enrichment.EnrichmentEngine>();
        services.AddSingleton<PocketMusic.Core.Metadata.Enrichment.EnrichmentWork>();
        services.AddSingleton<PocketMusic.Core.Acquisition.IMaintenanceWork>(sp => sp.GetRequiredService<PocketMusic.Core.Metadata.Enrichment.EnrichmentWork>());
        services.AddSingleton<PocketMusic.Core.Metadata.Enrichment.EnrichmentCoordinator>();
        services.AddSingleton<PocketMusic.Core.Metadata.Enrichment.ITrackEnrichment>(sp => sp.GetRequiredService<PocketMusic.Core.Metadata.Enrichment.EnrichmentCoordinator>());

        // Library health: the report, its fixes and the owner's tag editors.
        services.AddSingleton<PocketMusic.Core.Library.Health.HealthSignals>();
        services.AddSingleton<PocketMusic.Core.Library.Health.HealthQueries>();
        services.AddSingleton<PocketMusic.Core.Library.Health.HealthDismissals>();
        services.AddSingleton<PocketMusic.Core.Library.Health.DuplicateMerger>();
        services.AddSingleton<PocketMusic.Core.Library.Health.ReplacementRejections>();
        // «Достаточное качество»: every weighing of a copy reads it.
        services.AddSingleton<PocketMusic.Core.Search.Matching.QualitySettings>();
        services.AddSingleton<PocketMusic.Core.Library.Health.BetterCopySearch>();
        services.AddSingleton<PocketMusic.Core.Library.Health.AlbumReplacement>();
        services.AddSingleton<PocketMusic.Core.Library.Health.AlbumBetterCopy>();
        // The monthly check of the albums and the single tracks: it offers the copy it found, kept with the offer.
        services.AddSingleton<PocketMusic.Core.Library.Health.AlbumQualityOffers>();
        services.AddSingleton<PocketMusic.Core.Library.Health.OfferReplacement>();
        services.AddSingleton(sp => new PocketMusic.Core.Library.Health.AlbumQualityCheck(sp.GetRequiredService<PocketMusic.Core.Library.Health.AlbumQualityOffers>(),
            sp.GetRequiredService<PocketMusic.Core.Library.Health.AlbumBetterCopy>(), sp.GetRequiredService<ExternalServices>(), sp.GetRequiredService<BackgroundCalm>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<PocketMusic.Core.Library.Health.AlbumQualityCheck>>(),
            sp.GetService<PocketMusic.Core.Sources.Soulseek.SoulseekSession>(), () => sp.GetRequiredService<PocketMusic.Core.Acquisition.MaintenanceBatches>().IsTooWarm));
        // «Заменять автоматически»: the sure copies of the offers, downloaded by a job of their own.
        services.AddSingleton(sp => new PocketMusic.Core.Library.Health.QualityReplacements(sp.GetRequiredService<PocketMusic.Core.Library.Health.AlbumQualityOffers>(),
            sp.GetRequiredService<PocketMusic.Core.Library.Health.AlbumBetterCopy>(), sp.GetRequiredService<PocketMusic.Core.Library.Health.OfferReplacement>(),
            sp.GetRequiredService<ExternalServices>(), sp.GetRequiredService<BackgroundCalm>(), sp.GetRequiredService<PocketMusic.Core.Acquisition.DownloadCoordinator>(),
            sp.GetRequiredService<PocketMusic.Core.Acquisition.DownloadJobStore>(), sp.GetRequiredService<PocketMusic.Core.DataSafety.Publishing.FileSwapService>(),
            sp.GetRequiredService<LibraryDbWriter>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PocketMusic.Core.Library.Health.QualityReplacements>>(), sp.GetRequiredService<PocketMusic.Core.Acquisition.DownloadRunner>(),
            sp.GetRequiredService<PocketMusic.Core.Upgrades.IUpgradeConditions>(), sp.GetRequiredService<ITrafficMeter>(), sp.GetRequiredService<BackgroundNetwork>()));
        services.AddSingleton<PocketMusic.Upgrades.AlbumQualityViewModel>();
        services.AddSingleton<PocketMusic.Core.Library.Health.AlbumCompletion>();
        services.AddSingleton<PocketMusic.Core.Library.Health.ImportHold>();
        services.AddSingleton<PocketMusic.Core.Library.Import.IImportCandidates>(sp => sp.GetRequiredService<PocketMusic.Core.Library.Health.ImportHold>());
        services.AddSingleton<PocketMusic.Core.Library.Health.BetterCopyOutcomes>();
        services.AddSingleton<PocketMusic.Core.Acquisition.IReplacementCandidates>(sp =>
            sp.GetRequiredService<PocketMusic.Core.Library.Health.BetterCopyOutcomes>());
        services.AddSingleton<PocketMusic.Core.Library.Health.HealthFixes>();
        services.AddSingleton<PocketMusic.Core.Library.Health.HealthBatch>();
        services.AddSingleton<PocketMusic.Core.Library.Health.LegacyTagsFix>();
        // «Исправлять названия и обложки»: untidy names by the fingerprint first, then by the safe rules; poor covers of identified albums.
        services.AddSingleton(sp => new PocketMusic.Core.Library.Health.TidyFixes(sp.GetRequiredService<LibraryDbWriter>(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.Enrichment.FileRewriter>(), sp.GetRequiredService<PocketMusic.Core.Library.Tags.TagReader>(),
            sp.GetRequiredService<ExternalServices>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PocketMusic.Core.Library.Health.TidyFixes>>(),
            sp.GetRequiredService<PocketMusic.Core.Metadata.MusicBrainz.MusicBrainzClient>(), sp.GetRequiredService<PocketMusic.Core.Analysis.AnalysisStore>(),
            sp.GetRequiredService<PocketMusic.Core.Library.Health.HealthSignals>(),
            () => HostFeatures.Current.AnalyzesMusic && sp.GetRequiredService<PocketMusic.Core.Background.BackgroundSwitches>().Analysis, gathersAlbums: true));
        services.AddSingleton<PocketMusic.Core.Library.Health.DuplicateCopies>();
        services.AddSingleton<PocketMusic.Core.Library.Health.AlbumRegroups>();
        services.AddSingleton<PocketMusic.Core.Library.Health.AlbumRegroupWork>();
        services.AddSingleton<PocketMusic.Core.Acquisition.IMaintenanceWork>(sp => sp.GetRequiredService<PocketMusic.Core.Library.Health.AlbumRegroupWork>());
        services.AddSingleton<PocketMusic.Core.Library.Health.TidyCovers>();
        services.AddSingleton<PocketMusic.Core.Library.Health.TidyWork>();
        services.AddSingleton<PocketMusic.Core.Acquisition.IMaintenanceWork>(sp => sp.GetRequiredService<PocketMusic.Core.Library.Health.TidyWork>());
        services.AddSingleton<PocketMusic.Core.Library.Health.TidyCoordinator>();
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<PocketMusic.Core.Metadata.Enrichment.OwnerTagEditor>(sp,
            Path.Combine(folders.NoBackup, PocketMusic.Core.Metadata.Enrichment.OwnerEditBackup.CoverFolder)));
        services.AddSingleton(sp => new PocketMusic.Health.HealthServices(
            sp.GetRequiredService<PocketMusic.Core.Library.Health.HealthDismissals>(), sp.GetRequiredService<PocketMusic.Core.Library.Health.DuplicateMerger>(),
            sp.GetRequiredService<PocketMusic.Core.Library.Health.HealthFixes>(), sp.GetRequiredService<PocketMusic.Core.Library.Health.HealthBatch>(),
            sp.GetService<PocketMusic.Core.Metadata.Enrichment.ITrackEnrichment>(), sp.GetRequiredService<PocketMusic.Core.Library.Health.LegacyTagsFix>(),
            sp.GetRequiredService<PocketMusic.Core.Library.Health.TidyFixes>(), sp.GetRequiredService<PocketMusic.Core.Library.Health.TidyCovers>(),
            sp.GetRequiredService<PocketMusic.Core.Library.Health.AlbumRegroups>()));
        services.AddSingleton<PocketMusic.Health.IHealthNavigation, PocketMusic.Health.HealthNavigation>();
        services.AddSingleton<PocketMusic.Shell.SheetPresenter>();
        services.AddSingleton<PocketMusic.Downloads.MobileDownloadPrompt>();
        services.AddSingleton<PocketMusic.Health.BetterCopyFlow>();
        services.AddSingleton<PocketMusic.Player.IAlbumFileActions, PocketMusic.Health.HealthAlbumFileActions>();
        services.AddSingleton<PocketMusic.Health.IAnalysisWait, PocketMusic.Health.AnalysisWaitReason>();
        services.AddSingleton<PocketMusic.Player.ITrackFileActions, PocketMusic.Health.HealthTrackFileActions>();
        services.AddTransient<PocketMusic.Health.HealthReportViewModel>();
        services.AddTransient<PocketMusic.Health.HealthCategoryViewModel>();
        services.AddTransient<PocketMusic.Health.TagEditorViewModel>();

        // Quality upgrades: the pilot on the confirmed list with its traffic budget, and the marks for Soulseek.
        services.AddSingleton<BackgroundNetwork>();
        services.AddSingleton(PocketMusic.Core.Upgrades.CopyCheckEvidence.Shipped);
        services.AddSingleton<PocketMusic.Core.Upgrades.UpgradeBudget>();
        services.AddSingleton<PocketMusic.Core.Upgrades.UpgradeSteps>();
        services.AddSingleton<PocketMusic.Core.Upgrades.IUpgradeSearch, PocketMusic.Core.Upgrades.YouTubeUpgradeSearch>();
        services.AddSingleton<PocketMusic.Core.Upgrades.IUpgradeProbe, PocketMusic.Core.Upgrades.UpgradeProbe>();
        services.AddSingleton<PocketMusic.Core.Upgrades.UpgradePilot>();
        services.AddSingleton<PocketMusic.Core.Upgrades.UpgradePilotWork>();
        services.AddSingleton<PocketMusic.Core.Upgrades.SoulseekMarks>();
        // The nightly recheck of the wishlist, with the traffic count and the conditions of the upgrades.
        services.AddSingleton<PocketMusic.Core.Acquisition.WishlistRecheck.RecheckNight>();
        services.AddSingleton<PocketMusic.Core.Acquisition.WishlistRecheck.RecheckConditions>();
        services.AddSingleton<PocketMusic.Core.Acquisition.WishlistRecheck.RecheckBudget>();
        services.AddSingleton<PocketMusic.Core.Acquisition.WishlistRecheck.RecheckRuns>();
        services.AddSingleton<PocketMusic.Core.Acquisition.WishlistRecheck.RecheckSources>();
        services.AddSingleton<PocketMusic.Core.Acquisition.WishlistRecheck.RecheckSearch>();
        services.AddSingleton<PocketMusic.Core.Acquisition.WishlistRecheck.RecheckPass>();
        services.AddSingleton<PocketMusic.Core.Acquisition.WishlistRecheck.WishlistRecheckService>();
        services.AddSingleton<PocketMusic.Downloads.WishlistRecheckViewModel>();
        services.AddTransient<PocketMusic.Upgrades.SoulseekMarksViewModel>();

        // Lyrics and credits: LRCLIB through the outbound boundary, two requests per second at most; the
        // credits through the one queue of MusicBrainz. The enrichment engine takes both for its steps.
        PocketMusic.Metadata.MetadataServices.AddLyricsAndCredits(services);

        // History imports. The factory is never asked for a client by the import itself.
        services.AddSingleton<PocketMusic.Core.Sources.Imports.IImportNetworkFactory, PocketMusic.Core.Sources.Imports.IdleImportNetworkFactory>();
        services.AddSingleton<PocketMusic.Core.Sources.Imports.HistoryImportService>();
        services.AddTransient<PocketMusic.Imports.HistoryImportViewModel>();
        services.AddSingleton<PocketMusic.Core.Sources.Imports.AccountTransferService>();
        services.AddTransient<PocketMusic.Imports.AccountTransferViewModel>();
        services.AddTransient<PocketMusic.Imports.TransferredArtistsViewModel>();

    }
}
