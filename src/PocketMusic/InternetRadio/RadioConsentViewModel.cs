using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.InternetRadio;
using PocketMusic.ViewModels;

namespace PocketMusic.InternetRadio;

/// <summary>
/// The consent «Интернет-радио» (off by default) and «Радио только по Wi-Fi»: the row of «Внешние сервисы» and the section «Радио».
/// Switching it on goes through the sheet «Что уходит наружу»; switching it off stops the station that plays and every request.
/// </summary>
public sealed partial class RadioConsentViewModel : ObservableObject, IDisposable
{
    private readonly ExternalServices _services;
    private readonly IAppSettings _settings;
    private readonly ILogger<RadioConsentViewModel> _logger;

    /// <summary>
    /// Whether the consent is given.
    /// </summary>
    [ObservableProperty]
    public partial bool IsOn { get; private set; }

    /// <summary>
    /// Whether stations play on Wi-Fi only.
    /// </summary>
    [ObservableProperty]
    public partial bool WifiOnly { get; private set; }

    /// <summary>
    /// Creates the model and follows the consent.
    /// </summary>
    /// <param name="services">
    /// The consents of the outbound boundary.
    /// </param>
    /// <param name="settings">
    /// The settings of the app.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    public RadioConsentViewModel(ExternalServices services, IAppSettings settings, ILogger<RadioConsentViewModel>? logger = null)
    {
        _services = services;
        _settings = settings;
        _logger = logger ?? NullLogger<RadioConsentViewModel>.Instance;
        _services.InternetRadio.Changed += OnChanged;
        Read();
        _ = ReadWhenReadyAsync();
    }

    /// <summary>
    /// Raised when the consent changes.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Gets the consent is known: the stored one is read.
    /// </summary>
    public Task Ready => _services.InternetRadio.Ready;

    /// <summary>
    /// A press of the switch: off goes off at once, on needs the sheet.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> when the sheet «Что уходит наружу» must open.
    /// </returns>
    public async Task<bool> ToggleAsync()
    {
        if (!_services.InternetRadio.Enabled)
            return false;
        await SaveAsync(false).ConfigureAwait(true);
        return true;
    }

    /// <summary>
    /// «Включить» on the sheet.
    /// </summary>
    /// <returns>
    /// A task that completes when the consent is stored.
    /// </returns>
    public Task AcceptAsync() => SaveAsync(true);

    /// <summary>
    /// Switches «Радио только по Wi-Fi».
    /// </summary>
    public void ToggleWifiOnly()
    {
        _settings.Set(RadioStreamGuard.WifiOnlyKey, WifiOnly ? "off" : "on");
        Read();
    }

    /// <inheritdoc />
    public void Dispose() => _services.InternetRadio.Changed -= OnChanged;

    private async Task SaveAsync(bool enabled)
    {
        try
        {
            await _services.InternetRadio.SetAsync(enabled).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException)
        {
            _logger.LogWarning(exception, "The consent of internet radio could not be saved.");
        }

        Read();
    }

    private async Task ReadWhenReadyAsync()
    {
        try
        {
            await _services.InternetRadio.Ready.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning("The consent of internet radio could not be read ({ErrorType}).", exception.GetType().Name);
            return;
        }

        UiThread.Run(Read);
    }

    private void OnChanged(object? sender, EventArgs e) => UiThread.Run(Read);

    private void Read()
    {
        var was = IsOn;
        IsOn = _services.InternetRadio.Enabled;
        WifiOnly = _settings.Get(RadioStreamGuard.WifiOnlyKey) == "on";
        if (was != IsOn)
            Changed?.Invoke();
    }
}
