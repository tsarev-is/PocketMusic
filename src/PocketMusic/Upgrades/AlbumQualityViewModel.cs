using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.Resources;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Upgrades;

/// <summary>
/// «Искать музыку в лучшем качестве» with «Достаточное качество» in «Фоновые процессы» and, until the owner answered once, at the top of
/// «Загрузки». The first time it turns on only by the sheet «Что уходит наружу».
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
    private readonly OfferReplacement? _replacement;
    private bool _saving;

    /// <summary>
    /// Initializes a new instance of the <see cref="AlbumQualityViewModel"/> class.
    /// </summary>
    public AlbumQualityViewModel(ExternalServices services, AlbumQualityOffers offers, IAppSettings settings, ILogger<AlbumQualityViewModel> logger,
        SoulseekSession? soulseek = null, QualitySettings? quality = null, OfferReplacement? replacement = null, QualityReplacements? replacements = null)
    {
        Replacements = replacements;
        _services = services;
        _settings = settings;
        _logger = logger;
        _soulseek = soulseek;
        _replacement = replacement;
        Offers = offers;
        Quality = quality ?? new QualitySettings(settings);
        Grant.Changed += (_, _) => _ = RefreshAsync();
        Replacement.Changed += (_, _) => _ = RefreshAsync();
        Quality.Changed += () =>
        {
            offers.Refresh();
            UiThread.Run(() => OnPropertyChanged(nameof(Goal)));
        };
        _ = RefreshAsync();
    }

    /// <summary>
    /// The better copies found.
    /// </summary>
    internal AlbumQualityOffers Offers { get; }

    /// <summary>
    /// What «Заменять автоматически» replaced, or <see langword="null"/> where nothing is replaced by itself.
    /// </summary>
    internal QualityReplacements? Replacements { get; }

    /// <summary>
    /// «Достаточное качество».
    /// </summary>
    internal QualitySettings Quality { get; }

    /// <summary>
    /// «Достаточное качество».
    /// </summary>
    internal QualityGoal Goal => Quality.Goal;

    /// <summary>
    /// Saves «Достаточное качество»; the offers that are no longer needed go at once.
    /// </summary>
    internal void SetGoal(QualityGoal goal) => Quality.SetGoal(goal);

    /// <summary>
    /// «Заменить» of an offer: the copy it keeps is downloaded and replaces the files.
    /// </summary>
    /// <param name="offer">
    /// The offer.
    /// </param>
    /// <returns>
    /// What happened, or <see langword="null"/> when the sheet has to search again.
    /// </returns>
    internal Task<BetterCopyStart?> ReplaceAsync(QualityOffer offer) =>
        _replacement is null ? Task.FromResult<BetterCopyStart?>(null) : _replacement.ReplaceAsync(offer);

    private OperationGrant Grant => _services.AlbumQuality;

    private OperationGrant Replacement => _services.QualityReplacement;

    /// <summary>
    /// «Когда найдена копия лучше»: whether a sure copy replaces the files by itself («Заменять автоматически») or waits as an offer.
    /// </summary>
    [ObservableProperty]
    public partial bool ReplacesAutomatically { get; private set; }

    /// <summary>
    /// Saves «Когда найдена копия лучше»: «Заменять автоматически» after its sheet, «Предлагать» at once. It holds only while the check is on.
    /// </summary>
    /// <param name="automatic">
    /// Whether a sure copy replaces the files by itself.
    /// </param>
    /// <returns>
    /// A task that completes when the choice is saved.
    /// </returns>
    internal async Task SetReplacesAsync(bool automatic)
    {
        try
        {
            await Replacement.SetAsync(automatic).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OutboundServiceDisabledException or Microsoft.Data.Sqlite.SqliteException or IOException
            or InvalidOperationException)
        {
            _logger.LogWarning(exception, "«When a better copy is found» could not be saved.");
        }

        await RefreshAsync().ConfigureAwait(false);
    }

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
            await Replacement.Ready.ConfigureAwait(false);
            var asks = !Grant.Enabled && NeedsSheet && _settings.Get(PromptClosedKey) != "yes" && await Offers.HasAlbumsAsync().ConfigureAwait(false);
            UiThread.Run(() =>
            {
                IsOn = Grant.Enabled;
                ReplacesAutomatically = Grant.Enabled && Replacement.Enabled;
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
