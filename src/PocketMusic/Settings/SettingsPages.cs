using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Recommendations;
using PocketMusic.Shell;
using PocketMusic.ViewModels;
using PocketMusic.Views;

namespace PocketMusic.Settings;

/// <summary>
/// The trash page.
/// </summary>
public sealed record SettingsTrashRef : NavRef;
/// <summary>
/// The hidden tracks and albums page.
/// </summary>
public sealed record SettingsHiddenRef : NavRef;
/// <summary>
/// The list of bundled licenses.
/// </summary>
public sealed record SettingsLicensesRef : NavRef;
/// <summary>
/// The text of one bundled license.
/// </summary>
public sealed record SettingsLicenseRef(LicenseEntry Entry) : NavRef;
/// <summary>
/// The folder search opened from «Дополнительно».
/// </summary>
public sealed record SettingsFolderSearchRef : NavRef;

/// <summary>
/// The extractor version and update settings.
/// </summary>
public sealed record SettingsExtractorRef : NavRef;

/// <summary>
/// The controls for external services.
/// </summary>
public sealed record SettingsExternalServicesRef : NavRef;

/// <summary>
/// The journal of outbound operations.
/// </summary>
public sealed record SettingsOutboundLogRef : NavRef;

/// <summary>
/// Storage settings, also opened by «Освободить место».
/// </summary>
public sealed record SettingsStorageRef : NavRef;

/// <summary>
/// Playback and equalizer settings.
/// </summary>
public sealed record SettingsPlaybackRef : NavRef;

/// <summary>
/// Music sources and extractor settings.
/// </summary>
public sealed record SettingsSourcesRef : NavRef;

/// <summary>
/// Recommendation settings.
/// </summary>
public sealed record SettingsRecommendationsRef : NavRef;

/// <summary>
/// Backup and restore settings.
/// </summary>
public sealed record SettingsBackupsRef : NavRef;

/// <summary>
/// Car mode settings.
/// </summary>
public sealed record SettingsCarRef : NavRef;

/// <summary>
/// Collection tools and other settings.
/// </summary>
public sealed record SettingsMoreRef : NavRef;

/// <summary>
/// What the app does by itself.
/// </summary>
public sealed record SettingsBackgroundRef : NavRef;

/// <summary>
/// Version, updates, privacy, licenses and diagnostics.
/// </summary>
public sealed record SettingsAboutRef : NavRef;

/// <summary>
/// The Soulseek account and sharing settings.
/// </summary>
public sealed record SettingsSoulseekRef : NavRef;

/// <summary>
/// The equalizer of «Звук».
/// </summary>
public sealed record SettingsEqualizerRef : NavRef;

/// <summary>
/// «Анализ звучания» of «Рекомендации».
/// </summary>
public sealed record SettingsSoundRef : NavRef;

/// <summary>
/// Registers the Settings routes in the app shell.
/// </summary>
public static class SettingsPages
{
    /// <summary>
    /// Adds the Settings routes and their view factories.
    /// </summary>
    public static void Register(PageRegistry pages, IServiceProvider services)
    {
        pages.Register<SettingsRef>(_ => services.GetRequiredService<SettingsViewModel>(),
            model => new SettingsView((SettingsViewModel)model), availableWithoutCollection: true);
        pages.Register<QuickSetupRef>(_ => new QuickSetupPage(services.GetRequiredService<QuickSetupViewModel>(), services.GetRequiredService<SoulseekSettingsViewModel>(),
                services.GetRequiredService<SettingsViewModel>(), services.GetRequiredService<BackgroundSettingsViewModel>()),
            model => new QuickSetupView((QuickSetupPage)model), availableWithoutCollection: true);
        pages.Register<SettingsStorageRef>(_ => services.GetRequiredService<SettingsViewModel>(),
            model => new StorageSettingsView((SettingsViewModel)model), availableWithoutCollection: true);
        pages.Register<SettingsPlaybackRef>(_ => services.GetRequiredService<SettingsViewModel>(),
            model => new SoundSettingsView((SettingsViewModel)model), availableWithoutCollection: true);
        pages.Register<SettingsSourcesRef>(_ => services.GetRequiredService<SettingsViewModel>(),
            model => new SourcesSettingsView((SettingsViewModel)model), availableWithoutCollection: true);
        pages.Register<SettingsRecommendationsRef>(_ => services.GetRequiredService<SettingsViewModel>(),
            model => new RecommendationsSettingsView((SettingsViewModel)model), availableWithoutCollection: true);
        pages.Register<SettingsBackupsRef>(_ => services.GetRequiredService<SettingsViewModel>(),
            model => new BackupSettingsView((SettingsViewModel)model), availableWithoutCollection: true);
        pages.Register<Sync.DeviceSyncRef>(_ => services.GetRequiredService<Sync.DeviceSyncViewModel>(),
            model => new Sync.DeviceSyncView((Sync.DeviceSyncViewModel)model), availableWithoutCollection: true);
        pages.Register<SettingsCarRef>(_ => services.GetRequiredService<SettingsViewModel>(),
            model => new CarSettingsView((SettingsViewModel)model), availableWithoutCollection: true);
        pages.Register<SettingsMoreRef>(_ => services.GetRequiredService<SettingsViewModel>(),
            model => new MoreSettingsView((SettingsViewModel)model), availableWithoutCollection: true);
        pages.Register<SettingsBackgroundRef>(_ => services.GetRequiredService<BackgroundSettingsViewModel>(),
            model => new BackgroundSettingsView((BackgroundSettingsViewModel)model), availableWithoutCollection: true);
        pages.Register<SettingsAboutRef>(_ => services.GetRequiredService<SettingsViewModel>(),
            model => new AboutSettingsView((SettingsViewModel)model, services.GetService<Core.Platform.ISourceLinkLauncher>(),
                services.GetService<Core.Platform.ISystemFacts>()), availableWithoutCollection: true);
        pages.Register<SettingsTrashRef>(_ => services.GetRequiredService<StoredItemsViewModel>(),
            model => new StoredItemsView((StoredItemsViewModel)model, trash: true), availableWithoutCollection: true);
        pages.Register<SettingsHiddenRef>(_ => services.GetRequiredService<StoredItemsViewModel>(),
            model => new StoredItemsView((StoredItemsViewModel)model, trash: false), availableWithoutCollection: true);
        pages.Register<SettingsLicensesRef>(_ => services.GetRequiredService<INavigator>(),
            model => LicenseViews.List((INavigator)model), availableWithoutCollection: true);
        pages.Register<SettingsLicenseRef>(target => target.Entry,
            model => LicenseViews.Text((LicenseEntry)model), availableWithoutCollection: true);
        pages.Register<SettingsFolderSearchRef>(_ => services.GetRequiredService<FolderSearchViewModel>(),
            model => new FolderSearchView((FolderSearchViewModel)model), availableWithoutCollection: true);
        pages.Register<SettingsEqualizerRef>(_ => services.GetRequiredService<EqualizerViewModel>(),
            model => new EqualizerView((EqualizerViewModel)model), availableWithoutCollection: true);
        pages.Register<SettingsSoundRef>(_ => services.GetRequiredService<SoundAnalysisViewModel>(),
            model => new SoundAnalysisView((SoundAnalysisViewModel)model), availableWithoutCollection: true);
        pages.Register<SettingsSoulseekRef>(_ => services.GetRequiredService<SoulseekSettingsViewModel>(),
            model => new SoulseekSettingsView((SoulseekSettingsViewModel)model), availableWithoutCollection: true);
        pages.Register<SettingsExtractorRef>(_ => services.GetRequiredService<ExtractorSettingsViewModel>(),
            model => new ExtractorSettingsView { DataContext = model }, availableWithoutCollection: true);
        pages.Register<SettingsExternalServicesRef>(_ => services.GetRequiredService<ExternalServicesViewModel>(),
            model => new ExternalServicesView((ExternalServicesViewModel)model), availableWithoutCollection: true);
        pages.Register<NeverListRef>(_ => services.GetRequiredService<RecommendationSettingsViewModel>(),
            model => new NeverListView((RecommendationSettingsViewModel)model), availableWithoutCollection: true);
        pages.Register<SettingsOutboundLogRef>(_ => services.GetRequiredService<OutboundLogViewModel>(),
            model => new OutboundLogView { DataContext = model }, availableWithoutCollection: true);
    }
}
