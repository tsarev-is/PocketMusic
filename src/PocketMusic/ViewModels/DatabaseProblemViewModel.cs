using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PocketMusic.Core.DataSafety.Migrations;
using PocketMusic.Core.Library;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Settings;
using PocketMusic.Texts;

namespace PocketMusic.ViewModels;

/// <summary>
/// What the database problem screen shows.
/// </summary>
public enum DatabaseProblemMode
{
    /// <summary>
    /// Nothing: the database is open.
    /// </summary>
    Hidden,

    /// <summary>
    /// The update failed and the old database was put back.
    /// </summary>
    MigrationFailed,

    /// <summary>
    /// Not enough free space to update safely.
    /// </summary>
    NoSpace,

    /// <summary>
    /// The database was made by a newer version of the app.
    /// </summary>
    NewerSchema,
}

/// <summary>
/// The screens «Не удалось обновить базу» and «База создана более новой версией PocketMusic», over the collection.
/// </summary>
public sealed partial class DatabaseProblemViewModel : ObservableObject, IDisposable
{
    private readonly ICollectionStatus _status;
    private readonly IDatabaseProblemSource _source;
    private readonly IDiagnosticsExport _diagnostics;
    private readonly ISettingsStore _settings;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVisible), nameof(Title), nameof(Explanation), nameof(CanRetry), nameof(CanExport))]
    private DatabaseProblemMode _mode;

    public DatabaseProblemViewModel(ICollectionStatus status, IDatabaseProblemSource source, IDiagnosticsExport diagnostics,
        ISettingsStore settings)
    {
        _status = status;
        _source = source;
        _diagnostics = diagnostics;
        _settings = settings;
        _status.StatusChanged += OnStatusChanged;
        Update();
    }

    /// <summary>
    /// Whether the screen covers the collection.
    /// </summary>
    public bool IsVisible => Mode != DatabaseProblemMode.Hidden;

    /// <summary>
    /// The heading.
    /// </summary>
    public string Title => Mode switch
    {
        DatabaseProblemMode.NoSpace => DataSafetyTexts.NoSpaceTitle,
        DatabaseProblemMode.NewerSchema => DataSafetyTexts.NewerSchemaTitle,
        _ => DataSafetyTexts.MigrationFailedTitle,
    };

    /// <summary>
    /// What happened and what to do.
    /// </summary>
    public string Explanation => Mode switch
    {
        DatabaseProblemMode.NoSpace => DataSafetyTexts.NoSpaceText(_source.Problem?.BytesToFree ?? 0),
        DatabaseProblemMode.NewerSchema => DataSafetyTexts.NewerSchemaText,
        _ => DataSafetyTexts.MigrationFailedText,
    };

    /// <summary>
    /// Text of «Повторить».
    /// </summary>
    public string RetryText => DataSafetyTexts.Retry;

    /// <summary>
    /// Text of «Экспорт диагностики».
    /// </summary>
    public string ExportText => DataSafetyTexts.ExportDiagnostics;

    /// <summary>
    /// Label for removing identifying details from an export.
    /// </summary>
    public string HideDetailsLabel => Resources.Strings.SettingsScrub;

    /// <summary>
    /// Whether to redact paths and channel names in the exported report.
    /// </summary>
    [ObservableProperty]
    public partial bool HidePathsAndChannels { get; set; }

    /// <summary>
    /// Label for including paths and channel names in an export.
    /// </summary>
    public string KeepDetailsLabel => Resources.Strings.PrivacyKeepDetails;

    /// <summary>
    /// Whether «Повторить» is offered.
    /// </summary>
    public bool CanRetry => Mode is DatabaseProblemMode.MigrationFailed or DatabaseProblemMode.NoSpace;

    /// <summary>
    /// Whether «Экспорт диагностики» is offered.
    /// </summary>
    public bool CanExport => Mode == DatabaseProblemMode.MigrationFailed;

    /// <inheritdoc />
    public void Dispose()
    {
        _status.StatusChanged -= OnStatusChanged;
    }

    [RelayCommand]
    private Task RetryAsync()
    {
        return _status.RetryAsync();
    }

    [RelayCommand]
    private void ExportDiagnostics()
    {
        var problem = _source.Problem;
        var report = new StringBuilder();
        report.AppendLine("PocketMusic: database update problem");
        report.AppendLine("Status: " + (problem?.Status.ToString() ?? "unknown"));
        report.AppendLine("Database version: " + problem?.DatabaseVersion.ToString(CultureInfo.InvariantCulture));
        report.AppendLine("App version: " + problem?.AppVersion.ToString(CultureInfo.InvariantCulture));
        report.AppendLine("Error: " + problem?.Error);
        _diagnostics.Export(report.ToString(), HidePathsAndChannels);
    }

    private void OnStatusChanged(object? sender, EventArgs e)
    {
        UiThread.Run(Update);
    }

    private void Update()
    {
        var mode = _status.Status switch
        {
            CollectionStatus.MigrationFailed => DatabaseProblemMode.MigrationFailed,
            CollectionStatus.MigrationNoSpace => DatabaseProblemMode.NoSpace,
            CollectionStatus.NewerSchema => DatabaseProblemMode.NewerSchema,
            _ => DatabaseProblemMode.Hidden,
        };
        if (mode == DatabaseProblemMode.MigrationFailed && Mode != mode)
            HidePathsAndChannels = _settings.Get(SettingsKeys.ScrubExport);
        Mode = mode;
        OnPropertyChanged(nameof(Explanation));
    }
}
