using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.Core.Upgrades;

namespace PocketMusic.Core.Acquisition.WishlistRecheck;

/// <summary>
/// What «Перепроверка желаемого» does with a service now, for the sheet «Что уходит наружу».
/// </summary>
public enum RecheckService
{
    /// <summary>
    /// The service is asked.
    /// </summary>
    Used,

    /// <summary>
    /// The owner switched the source off.
    /// </summary>
    Off,

    /// <summary>
    /// Soulseek without a sign-in: not asked.
    /// </summary>
    SignedOut,

    /// <summary>
    /// Soulseek with a sign-in: asked only while the app is connected to it for another reason.
    /// </summary>
    WhileConnected,
}

/// <summary>
/// «Перепроверка желаемого» as the screens see it: the consent, the limit of the day, the last pass, and the job that follows the consent.
/// </summary>
public sealed class WishlistRecheckService
{
    /// <summary>
    /// Set by «Включить» on the sheet «Что уходит наружу»: from then on the switch turns on without it.
    /// </summary>
    internal const string SheetSeenKey = "wishlist.recheck.sheet-seen";

    private readonly ExternalServices _services;
    private readonly RecheckBudget _budget;
    private readonly RecheckRuns _runs;
    private readonly RecheckNight _night;
    private readonly RecheckPass _pass;
    private readonly RecheckConditions _conditions;
    private readonly IRecheckScheduler _scheduler;
    private readonly DownloadCoordinator _downloads;
    private readonly IAppSettings _settings;
    private readonly SoulseekSession? _soulseek;
    private readonly ILogger<WishlistRecheckService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="WishlistRecheckService"/> class.
    /// </summary>
    public WishlistRecheckService(ExternalServices services, RecheckBudget budget, RecheckRuns runs, RecheckNight night, RecheckPass pass, RecheckConditions conditions,
        IRecheckScheduler scheduler, DownloadCoordinator downloads, IAppSettings settings, ILogger<WishlistRecheckService> logger, SoulseekSession? soulseek = null)
    {
        _services = services;
        _budget = budget;
        _runs = runs;
        _night = night;
        _pass = pass;
        _conditions = conditions;
        _scheduler = scheduler;
        _downloads = downloads;
        _settings = settings;
        _soulseek = soulseek;
        _logger = logger;
        Grant.Changed += (_, _) => Changed?.Invoke();
        pass.Changed += () => Changed?.Invoke();
    }

    private OperationGrant Grant => _services.WishlistRecheck;

    // The consent is looked at and the job is set or withdrawn as one step: a pass that ends while the owner switches the recheck off never
    // brings the job back.
    private readonly Lock _scheduling = new();

    /// <summary>
    /// Asks for the next run, unless the owner switched the recheck off meanwhile.
    /// </summary>
    /// <param name="delay">
    /// The shortest wait.
    /// </param>
    public void ScheduleNext(TimeSpan delay)
    {
        lock (_scheduling)
        {
            // Until the consent is read nothing is known: the job comes back and asks again.
            if (Grant.Enabled || !Grant.Ready.IsCompletedSuccessfully)
                _scheduler.Schedule(delay);
        }
    }

    private void CancelWithoutConsent()
    {
        lock (_scheduling)
        {
            if (!Grant.Enabled)
                _scheduler.Cancel();
        }
    }

    /// <summary>
    /// Raised when the consent, the limit or the last pass changes; on any thread.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Completes when the stored consent is read.
    /// </summary>
    public Task Ready => Grant.Ready;

    /// <summary>
    /// Whether the owner allows the nightly recheck.
    /// </summary>
    public bool Enabled => Grant.Enabled;

    /// <summary>
    /// Whether the sheet «Что уходит наружу» comes before the switch turns on.
    /// </summary>
    public bool NeedsSheet => _settings.Get(SheetSeenKey) != "yes";

    /// <summary>
    /// Whether a pass runs now.
    /// </summary>
    public bool IsRunning => _pass.IsRunning;

    /// <summary>
    /// The limit of the day.
    /// </summary>
    public DailyLimitPreset Limit => _budget.Limit;

    /// <summary>
    /// Chooses the limit of the day.
    /// </summary>
    /// <param name="preset">
    /// «Экономный» or «Обычный».
    /// </param>
    public void SetLimit(DailyLimitPreset preset)
    {
        _budget.Limit = preset;
        Changed?.Invoke();
    }

    /// <summary>
    /// Reads the last pass.
    /// </summary>
    /// <returns>
    /// The pass, or <see langword="null"/> before the first one.
    /// </returns>
    public Task<RecheckRun?> LastRunAsync() => _runs.LastAsync();

    /// <summary>
    /// What the recheck does with a service now.
    /// </summary>
    /// <param name="provider">
    /// YouTube Music, SoundCloud, Bandcamp or Soulseek.
    /// </param>
    /// <returns>
    /// The state for the sheet.
    /// </returns>
    public RecheckService StateOf(OutboundProvider provider) => provider != OutboundProvider.Soulseek
        ? _services.IsEnabled(provider) ? RecheckService.Used : RecheckService.Off
        : _soulseek is not { SignedIn: true } ? RecheckService.SignedOut
        : _soulseek.Preferences.Enabled ? RecheckService.WhileConnected : RecheckService.Off;

    /// <summary>
    /// «Включить» on the sheet «Что уходит наружу», the only way to turn the recheck on for the first time.
    /// </summary>
    /// <returns>
    /// A task that completes when the consent is saved and the job is asked for.
    /// </returns>
    public async Task AcceptSheetAsync()
    {
        _settings.Set(SheetSeenKey, "yes");
        await EnableAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Turns the recheck on without the sheet; nothing happens until the sheet was accepted once.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> when the sheet has to come first.
    /// </returns>
    public async Task<bool> EnableAsync()
    {
        if (NeedsSheet)
            return false;
        await Grant.SetAsync(true).ConfigureAwait(false);
        ScheduleNext(_night.UntilOpen);
        return true;
    }

    /// <summary>
    /// Turns the recheck off: the new number of the permission is saved first, then the requests, the processes and the job stop. What is
    /// downloaded and what waits for a choice stay.
    /// </summary>
    /// <returns>
    /// A task that completes when everything is told.
    /// </returns>
    public async Task DisableAsync()
    {
        await Grant.SetAsync(false).ConfigureAwait(false);
        CancelWithoutConsent();
        var stopped = await _downloads.WithdrawRechecksAsync().ConfigureAwait(false);
        _logger.LogInformation("The recheck of the wishlist is switched off; {Count} unfinished downloads were withdrawn.", stopped);
    }

    /// <summary>
    /// Follows the consent after the start of the app: what a withdrawn one left unfinished goes, and a job the system lost is asked for
    /// again. The start itself never begins a pass.
    /// </summary>
    /// <returns>
    /// A task that completes when the job agrees with the consent.
    /// </returns>
    public async Task ResumeAsync()
    {
        await Grant.Ready.ConfigureAwait(false);
        // The silence of the player is watched from now on.
        _ = _conditions.Blocker;
        await _downloads.WithdrawRechecksAsync().ConfigureAwait(false);
        CancelWithoutConsent();
        if (!_scheduler.IsScheduled)
            ScheduleNext(_night.UntilNext);
    }
}
