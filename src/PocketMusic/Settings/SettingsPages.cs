using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Shell;
using PocketMusic.ViewModels;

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
    }
}
