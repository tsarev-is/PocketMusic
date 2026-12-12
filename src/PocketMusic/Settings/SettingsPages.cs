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
/// The folder search opened from storage settings.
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
/// The settings hub opened at «Хранилище» («Освободить место» of a download).
/// </summary>
public sealed record SettingsStorageRef : NavRef;

/// <summary>
/// The Soulseek account and sharing settings.
/// </summary>
public sealed record SettingsSoulseekRef : NavRef;

/// <summary>
/// The Telegram sign-in and settings.
/// </summary>
public sealed record SettingsTelegramRef : NavRef;

/// <summary>
/// «Мои каналы»: the channels of the account and the selected ones.
/// </summary>
public sealed record SettingsTelegramChannelsRef : NavRef;

/// <summary>
/// The feed of a selected channel.
/// </summary>
/// <param name="Channel">
/// The channel.
/// </param>
public sealed record SettingsTelegramChannelRef(PocketMusic.Core.Sources.Telegram.TelegramChannel Channel) : NavRef;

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
        pages.Register<SettingsStorageRef>(_ => services.GetRequiredService<SettingsViewModel>(),
            model => new SettingsView((SettingsViewModel)model, focusStorage: true), availableWithoutCollection: true);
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
        pages.Register<SettingsSoulseekRef>(_ => services.GetRequiredService<SoulseekSettingsViewModel>(),
            model => new SoulseekSettingsView((SoulseekSettingsViewModel)model), availableWithoutCollection: true);
        pages.Register<SettingsTelegramRef>(_ => services.GetRequiredService<TelegramSettingsViewModel>(),
            model => new TelegramSettingsView((TelegramSettingsViewModel)model), availableWithoutCollection: true);
        pages.Register<SettingsTelegramChannelsRef>(_ => services.GetRequiredService<TelegramChannelsViewModel>(),
            model => new TelegramChannelsView((TelegramChannelsViewModel)model), availableWithoutCollection: true);
        pages.Register<SettingsTelegramChannelRef>(target => ActivatorUtilities.CreateInstance<TelegramChannelViewModel>(services, target.Channel),
            model => new TelegramChannelView((TelegramChannelViewModel)model), availableWithoutCollection: true);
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
