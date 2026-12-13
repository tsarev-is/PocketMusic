using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Crypto;
using PocketMusic.Resources;

namespace PocketMusic.Settings;

internal sealed partial class PasswordSheetViewModel(IBackupService backups, bool unlock, ILogger logger) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Validation), nameof(CanSave))]
    private string _password = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Validation), nameof(CanSave))]
    private string _confirmation = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private bool _isBusy;

    [ObservableProperty]
    private string? _error;

    internal bool Unlock => unlock;
    internal PasswordResult Validation => BackupPasswordService.Validate(Password, Confirmation);
    internal bool CanSave => !IsBusy && (unlock ? Password.Length > 0 : Validation == PasswordResult.Accepted);

    internal async Task<bool> TrySaveAsync()
    {
        if (!CanSave) return false;
        var password = Password;
        var confirmation = Confirmation;
        IsBusy = true;
        Error = null;
        try
        {
            var accepted = await Task.Run(() => unlock ? backups.UnlockWithPassword(password) :
                backups.SetPassword(password, confirmation) == PasswordResult.Accepted);
            if (!accepted) Error = Strings.SettingsWrongPassword;
            return accepted;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning("A backup password operation failed with {ExceptionType}.", exception.GetType().Name);
            Error = Strings.SettingsFailed;
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }
}
