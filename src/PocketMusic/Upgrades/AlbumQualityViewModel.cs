using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.Resources;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Upgrades;

/// <summary>
/// «Искать альбомы в лучшем качестве» in «Улучшения» and, until the owner answered once, at the top of «Загрузки». The first time it turns
/// on only by the sheet «Что уходит наружу».
/// </summary>
public sealed partial class AlbumQualityViewModel : ObservableObject
{
    /// <summary>
    /// Set by «Включить» on the sheet: from then on the switch turns on without it.
    /// </summary>
    internal const string SheetSeenKey = "album-quality.sheet-seen";

    /// <summary>
    /// Set by «Не сейчас» in «Загрузки»: the row does not come back there.
    /// </summary>
    internal const string PromptClosedKey = "album-quality.prompt-closed";

    private readonly ExternalServices _services;
    private readonly IAppSettings _settings;
    private readonly ILogger<AlbumQualityViewModel> _logger;
    private readonly SoulseekSession? _soulseek;
    private bool _saving;

    /// <summary>
    /// Initializes a new instance of the <see cref="AlbumQualityViewModel"/> class.
    /// </summary>
    public AlbumQualityViewModel(ExternalServices services, AlbumQualityOffers offers, IAppSettings settings, ILogger<AlbumQualityViewModel> logger,
        SoulseekSession? soulseek = null)
    {
        _services = services;
        _settings = settings;
        _logger = logger;
        _soulseek = soulseek;
        Offers = offers;
        Grant.Changed += (_, _) => _ = RefreshAsync();
        _ = RefreshAsync();
    }

    /// <summary>
    /// The better copies found.
    /// </summary>
    internal AlbumQualityOffers Offers { get; }

    private OperationGrant Grant => _services.AlbumQuality;

    internal bool NeedsSheet => _settings.Get(SheetSeenKey) != "yes";

    /// <summary>
    /// Whether the check is on.
    /// </summary>
    [ObservableProperty]
    public partial bool IsOn { get; private set; }

    /// <summary>
    /// Whether «Загрузки» asks the owner about the check: never answered, and there is an album to check.
    /// </summary>
    [ObservableProperty]
    public partial bool IsPromptVisible { get; private set; }

    /// <summary>
    /// The services of the sheet, each with what the check does with it now.
    /// </summary>
    internal IReadOnlyList<string> ServiceLines =>
    [
        Line("YouTube Music", _services.IsEnabled(OutboundProvider.YouTubeMusic)),
        Line("Bandcamp", _services.IsEnabled(OutboundProvider.Bandcamp)),
        "Soulseek: " + (_soulseek is not { SignedIn: true } ? Strings.Recheck_ServiceSignedOut
            : _soulseek.Preferences.Enabled ? AlbumQualityTexts.ServiceConnects : Strings.Recheck_ServiceOff),
        Line("MusicBrainz", _services.IsEnabled(OutboundProvider.MusicBrainz)),
    ];

    /// <summary>
    /// Turns the check on or off.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> when the sheet has to come first.
    /// </returns>
    internal async Task<bool> ToggleAsync()
    {
        if (!Grant.Enabled && NeedsSheet)
            return false;
        await SaveAsync(!Grant.Enabled).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// «Включить» on the sheet.
    /// </summary>
    internal Task AcceptAsync()
    {
        _settings.Set(SheetSeenKey, "yes");
        return SaveAsync(true);
    }

    /// <summary>
    /// «Не сейчас» in «Загрузки»; the switch stays in «Улучшения».
    /// </summary>
    internal void ClosePrompt()
    {
        _settings.Set(PromptClosedKey, "yes");
        IsPromptVisible = false;
    }

    internal async Task RefreshAsync()
    {
        try
        {
            await Grant.Ready.ConfigureAwait(false);
            var asks = !Grant.Enabled && NeedsSheet && _settings.Get(PromptClosedKey) != "yes" && await Offers.HasAlbumsAsync().ConfigureAwait(false);
            UiThread.Run(() =>
            {
                IsOn = Grant.Enabled;
                // The owner may have answered while the library was read.
                IsPromptVisible = asks && !Grant.Enabled && _settings.Get(PromptClosedKey) != "yes";
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The check of the albums could not be read.");
        }
    }

    private async Task SaveAsync(bool enabled)
    {
        if (_saving)
            return;
        _saving = true;
        try
        {
            await Grant.SetAsync(enabled).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException)
        {
            _logger.LogWarning(exception, "The switch of the check of the albums could not be saved.");
        }
        finally
        {
            _saving = false;
        }

        await RefreshAsync().ConfigureAwait(false);
    }

    private static string Line(string name, bool enabled) => name + ": " + (enabled ? Strings.Recheck_ServiceUsed : Strings.Recheck_ServiceOff);
}
