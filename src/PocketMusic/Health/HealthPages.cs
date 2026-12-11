using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Playback;
using PocketMusic.Library;
using PocketMusic.Player;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Health;

/// <summary>
/// Registers the pages of «Здоровье библиотеки» and the tag editors.
/// </summary>
public static class HealthPages
{
    /// <summary>
    /// Adds the routes and their view factories.
    /// </summary>
    /// <param name="pages">
    /// The page registry.
    /// </param>
    /// <param name="services">
    /// The container.
    /// </param>
    public static void Register(PageRegistry pages, IServiceProvider services)
    {
        pages.Register<HealthReportRef>(_ => services.GetRequiredService<HealthReportViewModel>(),
            model => new HealthReportView((HealthReportViewModel)model));
        pages.Register<HealthCategoryRef>(target =>
        {
            var model = services.GetRequiredService<HealthCategoryViewModel>();
            model.Category = target.Category;
            return model;
        }, model => new HealthCategoryView((HealthCategoryViewModel)model));
        pages.Register<TrackTagsRef>(target =>
        {
            var model = services.GetRequiredService<TagEditorViewModel>();
            _ = model.OpenTrackAsync(target.TrackId);
            return model;
        }, model => new TagEditorView((TagEditorViewModel)model));
        pages.Register<AlbumTagsRef>(target =>
        {
            var model = services.GetRequiredService<TagEditorViewModel>();
            _ = model.OpenAlbumAsync(target.ReleaseId);
            return model;
        }, model => new TagEditorView((TagEditorViewModel)model));
    }
}

/// <summary>
/// The report's ways into the rest of the app.
/// </summary>
public sealed class HealthNavigation(IServiceProvider services) : IHealthNavigation
{
    /// <inheritdoc />
    public void Open(NavRef target) => services.GetRequiredService<INavigator>().Open(target);

    /// <inheritdoc />
    public void FindCopy(string query)
    {
        var shell = services.GetRequiredService<ShellViewModel>();
        shell.OpenFindAndDownload();
        if (shell.Tabs.First(tab => tab.Id == TabId.Search).Stack.Root.ViewModel is IChannelLookupRoot lookup)
        {
            _ = lookup.FindArtistAsync(query);
        }
    }

    /// <inheritdoc />
    public void FindBetterCopy(long trackId) => _ = FindBetterCopyAsync(trackId);

    /// <inheritdoc />
    public void Listen(long trackId) => _ = services.GetRequiredService<IPlaybackService>().PlayContext(
        new QueueContext(new QueueSource(PlaybackSurfaces.Tracks, "health", HealthTexts.Title), [trackId], OriginSurface: PlaybackSurfaces.Tracks));

    /// <inheritdoc />
    public void AddFiles() => services.GetRequiredService<ShellViewModel>().ImportEntry?.AddFilesCommand.Execute(null);

    /// <inheritdoc />
    public void OpenServices() => Open(new SettingsExternalServicesRef());

    /// <inheritdoc />
    public void OpenTrackDetails(long trackId) => services.GetService<ITrackDetailsPresenter>()?.Show(trackId);

    /// <inheritdoc />
    public async Task<byte[]?> PickImageAsync() => services.GetService<IImagePicker>() is { } picker
        ? await picker.PickImageBytesAsync(PocketMusic.Core.Metadata.Enrichment.OwnerTagEditor.MaxPictureBytes)
        : null;

    private async Task FindBetterCopyAsync(long trackId)
    {
        // Until the sheet «Найти копию лучше» of the federated search is there, the search «Найти и скачать» opens with the track.
        if (await services.GetRequiredService<PocketMusic.Core.Library.Health.HealthQueries>().SearchQueryAsync(trackId) is { Length: > 0 } query)
        {
            PocketMusic.ViewModels.UiThread.Run(() => FindCopy(query));
        }
    }
}

/// <summary>
/// Why the analysis of the library waits, from the state of its scheduler: access, temperature, the owner's choice «только при зарядке» and
/// the pause of playback a slow decode waits for. The conditions have no events of their own, so the reason is polled while someone listens.
/// </summary>
public sealed class AnalysisWaitReason : IAnalysisWait, IDisposable
{
    /// <summary>
    /// How often the conditions are looked at while the report is open.
    /// </summary>
    internal static readonly TimeSpan Poll = TimeSpan.FromSeconds(2);

    private readonly IAnalysisConditions _conditions;
    private readonly AnalysisPreferences _preferences;
    private readonly AnalysisWork? _work;
    private readonly TimeProvider _clock;
    private readonly Lock _lock = new();
    private Action? _changed;
    private ITimer? _timer;
    private string? _last;

    /// <summary>
    /// Creates the reason.
    /// </summary>
    /// <param name="conditions">
    /// The conditions of the device.
    /// </param>
    /// <param name="preferences">
    /// «Только при зарядке».
    /// </param>
    /// <param name="work">
    /// The analysis, which knows whether it waits for a pause of playback.
    /// </param>
    /// <param name="clock">
    /// The clock of the polling.
    /// </param>
    public AnalysisWaitReason(IAnalysisConditions conditions, AnalysisPreferences preferences, AnalysisWork? work = null, TimeProvider? clock = null)
    {
        _conditions = conditions;
        _preferences = preferences;
        _work = work;
        _clock = clock ?? TimeProvider.System;
        _preferences.Changed += Check;
    }

    /// <inheritdoc />
    public string? Reason => !_conditions.CanRead ? HealthTexts.WaitingAccess
        : _conditions.Hot ? HealthTexts.WaitingCool
        : _preferences.OnlyCharging && !_conditions.Charging ? HealthTexts.WaitingCharge
        : _work?.WaitingForPause == true ? HealthTexts.WaitingPause
        : null;

    /// <inheritdoc />
    public event Action? Changed
    {
        add
        {
            lock (_lock)
            {
                _changed += value;
                if (_timer is null)
                {
                    _last = Reason;
                    _timer = _clock.CreateTimer(_ => Check(), null, Poll, Poll);
                }
            }
        }

        remove
        {
            lock (_lock)
            {
                _changed -= value;
                if (_changed is null)
                {
                    _timer?.Dispose();
                    _timer = null;
                }
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _preferences.Changed -= Check;
        lock (_lock)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    private void Check()
    {
        Action? changed;
        lock (_lock)
        {
            var reason = Reason;
            if (reason == _last)
            {
                return;
            }

            _last = reason;
            changed = _changed;
        }

        changed?.Invoke();
    }
}

/// <summary>
/// «Найти копию лучше» and «Изменить теги» at the end of the sheet «О треке».
/// </summary>
public sealed class HealthTrackFileActions(IHealthNavigation navigation) : ITrackFileActions
{
    /// <inheritdoc />
    public void FindBetterCopy(long trackId) => navigation.FindBetterCopy(trackId);

    /// <inheritdoc />
    public void EditTags(long trackId) => navigation.Open(new TrackTagsRef(trackId));
}
