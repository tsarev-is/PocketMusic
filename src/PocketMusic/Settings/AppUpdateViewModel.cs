using PocketMusic.Core.Updates;
using PocketMusic.DesignSystem;
using PocketMusic.Resources;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Settings;

/// <summary>
/// Opens the system dialog that installs a package of the app.
/// </summary>
public interface IAppInstaller
{
    /// <summary>
    /// Offers the package to the system; the owner confirms or declines.
    /// </summary>
    /// <param name="package">
    /// The path of the APK.
    /// </param>
    /// <returns>
    /// Whether the dialog was opened.
    /// </returns>
    bool Install(string package);
}

/// <summary>
/// The rows of the app update in «О приложении»: the state, the one action it allows and the switch of the daily check.
/// </summary>
public sealed class AppUpdateViewModel(AppUpdater updater, IAppInstaller installer, SnackbarQueue messages)
{
    /// <summary>
    /// Raised on the UI thread when something shown changed.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// The state in words.
    /// </summary>
    public string Status => updater.State switch
    {
        AppUpdateState.Checking => Strings.Updates_Checking,
        AppUpdateState.Current => Strings.Updates_Current,
        AppUpdateState.Available => Loc.Format(Strings.Updates_Available, updater.Version!, SettingsText.Size(updater.Size)),
        AppUpdateState.Downloading => Loc.Format(Strings.Updates_Downloading, updater.Version!, SettingsText.Size(updater.Received), SettingsText.Size(updater.Size)),
        AppUpdateState.Ready => Loc.Format(Strings.Updates_Ready, updater.Version!),
        AppUpdateState.NoNetwork => Strings.Updates_NoNetwork,
        AppUpdateState.NotFound => Strings.Updates_NotFound,
        AppUpdateState.Failed => Strings.Updates_Failed,
        _ => Strings.Updates_Unknown,
    };

    /// <summary>
    /// The label of the action, or <see langword="null"/> while the app works.
    /// </summary>
    public string? Action => updater.State switch
    {
        AppUpdateState.Checking or AppUpdateState.Downloading => null,
        AppUpdateState.Available => Strings.Updates_Download,
        AppUpdateState.Ready => Strings.Updates_Install,
        _ => Strings.Updates_Check,
    };

    /// <summary>
    /// Whether Home shows the card of the new version.
    /// </summary>
    public bool IsOffered => updater.IsOffered;

    /// <summary>
    /// The title of the card.
    /// </summary>
    public string Title => Loc.Format(Strings.Updates_Card, updater.Version ?? "");

    /// <summary>
    /// The text under the title of the card.
    /// </summary>
    public string Detail => updater.State switch
    {
        AppUpdateState.Available => SettingsText.Size(updater.Size),
        AppUpdateState.Ready => Strings.Updates_CardReady,
        AppUpdateState.Downloading => Loc.Format(Strings.Updates_CardDownloading, SettingsText.Size(updater.Received), SettingsText.Size(updater.Size)),
        _ => Status,
    };

    /// <summary>
    /// Hides the card until the next version.
    /// </summary>
    public void Dismiss() => updater.Dismiss();

    /// <summary>
    /// Whether new versions are found and downloaded without a press.
    /// </summary>
    public bool Automatic
    {
        get => updater.Automatic;
        set => updater.Automatic = value;
    }

    /// <summary>
    /// Checks, downloads or installs, as <see cref="Action"/> says.
    /// </summary>
    /// <returns>
    /// A task that completes with the action.
    /// </returns>
    public Task RunAsync() => updater.State switch
    {
        AppUpdateState.Checking or AppUpdateState.Downloading => Task.CompletedTask,
        AppUpdateState.Available => updater.DownloadAsync(),
        AppUpdateState.Ready => InstallAsync(),
        _ => updater.CheckAsync(),
    };

    /// <summary>
    /// Opens the installation of the downloaded version. A package the system removed from the cache is looked for again.
    /// </summary>
    /// <returns>
    /// A task that completes when the dialog is open or the check ended.
    /// </returns>
    public async Task InstallAsync()
    {
        if (await updater.TakePackageAsync() is not { } package)
        {
            await updater.CheckAsync();
            return;
        }

        if (!installer.Install(package))
            messages.Show(new SnackbarMessage(Strings.Updates_CannotInstall));
    }

    internal void StartObserving() => updater.Changed += Raise;

    internal void StopObserving() => updater.Changed -= Raise;

    private void Raise() => UiThread.Run(() => Changed?.Invoke());
}
