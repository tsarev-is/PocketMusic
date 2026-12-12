using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition.WishlistRecheck;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Upgrades;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Downloads;

/// <summary>
/// The switch of the nightly recheck: «Перепроверять ночью» in «Желаемое» and «Перепроверка желаемого» in «Внешние сервисы» show this one
/// model, so both tell and change the same consent.
/// </summary>
public sealed partial class WishlistRecheckViewModel : ObservableObject
{
    private static readonly OutboundProvider[] Services =
        [OutboundProvider.YouTubeMusic, OutboundProvider.SoundCloud, OutboundProvider.Bandcamp, OutboundProvider.Soulseek];

    private readonly WishlistRecheckService _recheck;
    private readonly TimeProvider _time;
    private readonly ILogger<WishlistRecheckViewModel> _logger;
    private bool _saving;
    private RecheckRun? _lastRun;

    /// <summary>
    /// Creates the model.
    /// </summary>
    public WishlistRecheckViewModel(WishlistRecheckService recheck, TimeProvider time, ILogger<WishlistRecheckViewModel> logger)
    {
        _recheck = recheck;
        _time = time;
        _logger = logger;
        recheck.Changed += () => _ = RefreshAsync();
        _ = RefreshAsync();
    }

    /// <summary>
    /// Whether the sheet «Что уходит наружу» has to come before the switch turns on.
    /// </summary>
    internal bool NeedsSheet => _recheck.NeedsSheet;

    /// <summary>
    /// Whether the recheck is allowed.
    /// </summary>
    [ObservableProperty]
    public partial bool IsOn { get; private set; }

    /// <summary>
    /// The last pass, or <see langword="null"/> before the first one.
    /// </summary>
    public string? Summary => _lastRun is { } run ? RecheckTexts.Summary(run, _recheck.IsRunning, _time.GetLocalNow()) : null;

    /// <summary>
    /// The limit of the day.
    /// </summary>
    [ObservableProperty]
    public partial DailyLimitPreset Limit { get; private set; } = DailyLimitPreset.Economy;

    /// <summary>
    /// What the recheck does with each service now, for the sheet.
    /// </summary>
    internal IReadOnlyList<string> ServiceLines => Services.Select(provider => RecheckTexts.Service(provider, _recheck.StateOf(provider))).ToList();

    /// <summary>
    /// Turns the switch over.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> when the sheet has to come first: nothing changed.
    /// </returns>
    internal async Task<bool> ToggleAsync()
    {
        if (!_recheck.Enabled && _recheck.NeedsSheet)
            return false;
        await SaveAsync(() => _recheck.Enabled ? _recheck.DisableAsync() : _recheck.EnableAsync()).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// «Включить» on the sheet.
    /// </summary>
    internal Task AcceptAsync() => SaveAsync(_recheck.AcceptSheetAsync);

    internal void SetLimit(DailyLimitPreset preset) => _recheck.SetLimit(preset);

    internal async Task RefreshAsync()
    {
        try
        {
            await _recheck.Ready.ConfigureAwait(false);
            var run = await _recheck.LastRunAsync().ConfigureAwait(false);
            UiThread.Run(() =>
            {
                IsOn = _recheck.Enabled;
                Limit = _recheck.Limit;
                _lastRun = run;
                OnPropertyChanged(nameof(Summary));
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The recheck of the wishlist could not be read.");
        }
    }

    private async Task SaveAsync(Func<Task> change)
    {
        if (_saving)
            return;
        _saving = true;
        try
        {
            await change().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException)
        {
            _logger.LogWarning(exception, "The switch of the wishlist recheck could not be saved.");
        }
        finally
        {
            _saving = false;
        }

        await RefreshAsync().ConfigureAwait(false);
    }
}
