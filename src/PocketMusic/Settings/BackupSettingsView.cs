using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Shell;

namespace PocketMusic.Settings;

/// <summary>
/// Shows backup status, password controls and restore.
/// </summary>
internal sealed class BackupSettingsView : SettingsPageView
{
    private readonly SettingsRow _runBackup, _setPassword, _privateSwitch, _changePassword;
    private readonly ProgressBar _backupProgress = new() { Maximum = 1, Margin = new Thickness(SettingsCard.Inset, 0, SettingsCard.Inset, 8) };
    private readonly StackPanel _openStatus = new();
    private readonly StackPanel _privateStatus = new();

    internal BackupSettingsView(SettingsViewModel model) : base(model, SettingsParts.Backups)
    {
        _runBackup = new SettingsRow(Strings.SettingsRunBackup, Strings.SettingsAction, async () => await Model.MakeBackupAsync())
            { IsAction = true, PlaceValueBelowLabel = true };
        _setPassword = new SettingsRow(Strings.SettingsBackupToggle, Strings.SettingsAction, () => OpenPassword(false, _setPassword!.FocusTarget))
            { Value = $"{Strings.SettingsDisabledBackup} · {Strings.SettingsSetPassword}", OpensPage = true };
        _setPassword.PlaceValueBelowLabel = true;
        _privateSwitch = Toggle(Strings.SettingsBackupToggle, async () => await Model.SetPrivateAsync());
        _changePassword = new SettingsRow(Strings.SettingsChangePassword, Strings.SettingsAction,
            () => OpenPassword(false, _changePassword!.FocusTarget)) { OpensPage = true };
        var restore = new SettingsRow(Strings.SettingsRestore, Strings.SettingsAction, async () => await Model.OpenRestoreAsync())
            { OpensPage = true };
        AutomationProperties.SetName(_backupProgress, Strings.SettingsRunningBackup);
        Content = SettingsLayout.CardPage(Strings.SettingsBackups,
            new SettingsCard(_openStatus, _privateStatus, _runBackup, _backupProgress),
            new SettingsCard(_setPassword, _privateSwitch, _changePassword),
            new SettingsCard(restore, LongValue(Strings.SettingsBackupFolder, SettingsText.BackupFolder)));
        UpdateBackup();
        ViewLifetime.Observe(this, model, _ => UpdateBackup());
    }

    private void UpdateBackup()
    {
        _setPassword.IsVisible = !Model.HasPassword;
        _privateSwitch.IsVisible = _changePassword.IsVisible = Model.HasPassword;
        _privateSwitch.IsOn = Model.PrivateEnabled;

        var running = Model.IsMakingBackup;
        _runBackup.IsEnabled = !running;
        _runBackup.Value = running ? Strings.SettingsRunningBackup : null;
        _backupProgress.IsVisible = running;
        _backupProgress.IsIndeterminate = Model.BackupProgress is null;
        _backupProgress.Value = Model.BackupProgress ?? 0;
        UpdateStatus(_openStatus, Strings.SettingsOpenBackup, SnapshotPart.Open);
        UpdateStatus(_privateStatus, Strings.SettingsPrivateStatus, SnapshotPart.Private);
    }

    private void UpdateStatus(Panel panel, string title, SnapshotPart part)
    {
        var (value, reason, action) = Model.StatusLine(part);
        var current = (value, reason, action);
        if (Equals(panel.Tag, current)) return;
        panel.Tag = current;
        var row = Row(title, Strings.SettingsInfo);
        row.Description = reason is null ? value : $"{value} · {reason}";
        if (action is not null)
        {
            Button button = null!;
            button = SettingsLayout.TextAction(action, async () =>
            {
                if (action == Strings.SettingsGiveAccess) Model.RequestAccess();
                else if (action == Strings.SettingsRetry) await Model.MakeBackupAsync();
                else OpenPassword(action == Strings.SettingsEnterPassword, button);
            });
            row.SetAction(button);
        }
        panel.Children.Clear();
        panel.Children.Add(row);
    }

    private void OpenPassword(bool unlock, InputElement source)
    {
        if (SheetHost is { } host)
            SettingsSheets.OpenPassword(host, Model.PasswordSheet(unlock), source);
    }
}
