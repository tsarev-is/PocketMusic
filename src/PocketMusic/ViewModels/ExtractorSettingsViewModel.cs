using PocketMusic.Core.Text;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Platform;
using PocketMusic.Resources;

namespace PocketMusic.ViewModels;

/// <summary>
/// Presents the runtime state and immediate preferences for the yt-dlp settings page.
/// </summary>
public sealed partial class ExtractorSettingsViewModel : ObservableObject
{
    private readonly IExtractorRuntime _runtime;
    private readonly TimeProvider _clock;
    private readonly ILogger<ExtractorSettingsViewModel> _logger;
    private ExtractorStatus _status;

    [ObservableProperty]
    public partial bool IsRollingBack { get; set; }

    [ObservableProperty]
    public partial string? RollbackError { get; set; }

    public ExtractorSettingsViewModel(IExtractorRuntime runtime, TimeProvider clock, ILogger<ExtractorSettingsViewModel> logger)
    {
        _runtime = runtime;
        _clock = clock;
        _logger = logger;
        _status = runtime.Status;
        _runtime.StatusChanged += (_, _) => UiThread.Run(Refresh);
    }

    public string Title => Strings.ExtractorTitle;
    public string ChannelLabel => Strings.ExtractorChannel;
    public string StableLabel => Strings.ExtractorStable;
    public string NightlyLabel => Strings.ExtractorNightly;
    public string AutomaticLabel => Strings.ExtractorAutomatic;
    public string CheckLabel => Strings.ExtractorCheck;
    public string RollbackLabel => Strings.ExtractorRollback;

    public string Active => Format(Strings.ExtractorActive, _status.Active.Number,
        _status.Active.IsBundled ? Strings.ExtractorBundled : Strings.ExtractorDownloaded);
    public string? Previous => _status.Previous is { } previous
        ? Format(Strings.ExtractorPrevious, previous.Number) : null;
    public bool HasPrevious => Previous is not null;
    public string? RollbackHint => _status.CanRollback ? null : Strings.ExtractorNoRollback;

    public bool CanChangeSettings => !_status.IsChecking && !IsRollingBack;
    public bool AutomaticUpdates
    {
        get => _status.AutomaticUpdates;
        set
        {
            if (value != _status.AutomaticUpdates)
                _runtime.SetAutomaticUpdates(value);
        }
    }

    public bool IsStable
    {
        get => _status.Channel == ExtractorChannel.Stable;
        set
        {
            if (value && !IsStable)
                _runtime.SetChannel(ExtractorChannel.Stable);
        }
    }

    public bool IsNightly
    {
        get => _status.Channel == ExtractorChannel.Nightly;
        set
        {
            if (value && !IsNightly)
                _runtime.SetChannel(ExtractorChannel.Nightly);
        }
    }

    public string CheckResult
    {
        get
        {
            if (_status.IsChecking)
                return Strings.ExtractorChecking;

            var check = _status.LastCheck;
            if (_status.LastRollback is { } rollback &&
                (check is null || rollback.Time is null || check.Time <= rollback.Time.Value))
            {
                return rollback.Automatic
                    ? Format(Strings.ExtractorAutoRolledBack, rollback.From, rollback.To)
                    : Format(Strings.ExtractorRolledBack, rollback.To);
            }

            return check is null ? Strings.ExtractorNeverChecked : $"{FormatCheckTime(check.Time)} · {FormatCheckResult(check.Result)}";
        }
    }

    private string FormatCheckResult(ExtractorUpdateResult result) => result switch
    {
        ExtractorUpdateResult.Current => Strings.ExtractorCurrent,
        ExtractorUpdateResult.Activated => Strings.ExtractorActivated,
        ExtractorUpdateResult.NoNetwork => Strings.ExtractorNoNetwork,
        ExtractorUpdateResult.TryLater => Strings.ExtractorTryLater,
        ExtractorUpdateResult.MissingAsset => Strings.ExtractorMissingAsset,
        ExtractorUpdateResult.BadSignature => Strings.ExtractorBadSignature,
        ExtractorUpdateResult.HashMismatch => Strings.ExtractorHashMismatch,
        ExtractorUpdateResult.SelfTestFailed => Format(Strings.ExtractorSelfTestFailed, _status.Active.Number),
        ExtractorUpdateResult.WaitingForNetwork => Strings.ExtractorWaitingForNetwork,
        ExtractorUpdateResult.Rejected => Strings.ExtractorRejected,
        _ => Strings.ExtractorCheckFailed,
    };

    private string FormatCheckTime(DateTimeOffset time)
    {
        var local = TimeZoneInfo.ConvertTime(time, _clock.LocalTimeZone);
        return local.Date == _clock.GetLocalNow().Date
            ? Format(Strings.ExtractorCheckedToday, local.ToString("HH:mm", CultureInfo.InvariantCulture))
            : Format(Strings.ExtractorCheckedAt,
                TextFormat.Current.Date(local.DateTime, withYear: false) + ", " + local.ToString("HH:mm", CultureInfo.InvariantCulture));
    }

    public bool HasRollbackHint => RollbackHint is not null;
    public bool HasRollbackError => RollbackError is not null;

    private bool CanCheck() => CanChangeSettings;
    private bool CanRollback() => CanChangeSettings && _status.CanRollback;

    [RelayCommand(CanExecute = nameof(CanCheck))]
    private async Task CheckAsync()
    {
        RollbackError = null;
        await _runtime.CheckForUpdateAsync();
    }

    [RelayCommand(CanExecute = nameof(CanRollback))]
    private async Task RollbackAsync()
    {
        RollbackError = null;
        IsRollingBack = true;
        try
        {
            await _runtime.RollbackAsync();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Could not roll back yt-dlp ({ErrorType}).", exception.GetType().Name);
            RollbackError = Strings.ExtractorRollbackFailed;
        }
        finally
        {
            IsRollingBack = false;
        }
    }

    partial void OnIsRollingBackChanged(bool value)
    {
        OnPropertyChanged(nameof(CanChangeSettings));
        CheckCommand.NotifyCanExecuteChanged();
        RollbackCommand.NotifyCanExecuteChanged();
    }

    partial void OnRollbackErrorChanged(string? value) => OnPropertyChanged(nameof(HasRollbackError));

    private void Refresh()
    {
        _status = _runtime.Status;
        foreach (var property in new[]
        {
            nameof(Active), nameof(Previous), nameof(HasPrevious), nameof(RollbackHint), nameof(HasRollbackHint),
            nameof(IsStable), nameof(IsNightly), nameof(AutomaticUpdates), nameof(CheckResult), nameof(CanChangeSettings),
        })
        {
            OnPropertyChanged(property);
        }

        CheckCommand.NotifyCanExecuteChanged();
        RollbackCommand.NotifyCanExecuteChanged();
    }

    private static string Format(string template, params object[] values) => string.Format(TextFormat.Current.Culture, template, values);
}
