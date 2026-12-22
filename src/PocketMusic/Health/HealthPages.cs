using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.NetworkTracks;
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

    private Task FindBetterCopyAsync(long trackId) => services.GetRequiredService<BetterCopyFlow>().OpenAsync(trackId);
}

/// <summary>
/// Why the analysis of the library waits, from the state of its scheduler: access, temperature, the power, the use of the
/// phone and the pause of playback a slow decode waits for. The conditions have no events of their own, so the reason is polled while someone listens.
/// </summary>
public sealed class AnalysisWaitReason : IAnalysisWait, IDisposable
{
    /// <summary>
    /// How often the conditions are looked at while the report is open.
    /// </summary>
    internal static readonly TimeSpan Poll = TimeSpan.FromSeconds(2);

    private readonly IAnalysisConditions _conditions;
    private readonly BackgroundCalm _calm;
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
    /// <param name="calm">
    /// Whether the phone has the power, and whether the owner needs it.
    /// </param>
    /// <param name="work">
    /// The analysis, which knows whether it waits for a pause of playback.
    /// </param>
    /// <param name="clock">
    /// The clock of the polling.
    /// </param>
    public AnalysisWaitReason(IAnalysisConditions conditions, BackgroundCalm calm, AnalysisWork? work = null, TimeProvider? clock = null)
    {
        _conditions = conditions;
        _calm = calm;
        _work = work;
        _clock = clock ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public string? Reason => !_conditions.CanRead ? HealthTexts.WaitingAccess
        : _conditions.Hot ? HealthTexts.WaitingCool
        : !_calm.HasPower ? HealthTexts.WaitingCharge
        : !_calm.MayWork ? HealthTexts.WaitingUse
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
public sealed class HealthTrackFileActions(IHealthNavigation navigation, IServiceProvider? services = null) : ITrackFileActions
{
    /// <inheritdoc />
    public void FindBetterCopy(long trackId) => navigation.FindBetterCopy(trackId);

    /// <inheritdoc />
    public void EditTags(long trackId) => navigation.Open(new TrackTagsRef(trackId));

    /// <inheritdoc />
    public async Task<bool?> ReadMarkAsync(long trackId)
    {
        // The marks are offered to an owner who signed in to Soulseek; a mark made before stays removable.
        if (services?.GetService<PocketMusic.Core.Upgrades.SoulseekMarks>() is not { } marks)
            return null;
        var marked = await marks.IsMarkedAsync(trackId);
        return marked || services.GetService<PocketMusic.Core.Sources.Soulseek.SoulseekSession>()?.SignedIn == true ? marked : null;
    }

    /// <inheritdoc />
    public async Task<bool> MarkAsync(long trackId, bool marked)
    {
        if (services?.GetService<PocketMusic.Core.Upgrades.SoulseekMarks>() is not { } marks)
            return false;
        try
        {
            var result = await marks.MarkAsync(trackId, marked);
            if (result)
                services.GetService<PocketMusic.DesignSystem.SnackbarQueue>()?.Show(marks.Enabled
                    ? new PocketMusic.DesignSystem.SnackbarMessage(PocketMusic.Texts.UpgradeTexts.Marked)
                    : new PocketMusic.DesignSystem.SnackbarMessage(PocketMusic.Texts.UpgradeTexts.MarkedButOff,
                        ActionLabel: PocketMusic.Texts.UpgradeTexts.OpenMarks, Action: () => navigation.Open(new PocketMusic.Upgrades.SoulseekMarksRef())));
            return result;
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            services.GetService<PocketMusic.DesignSystem.SnackbarQueue>()?.Show(new PocketMusic.DesignSystem.SnackbarMessage(PocketMusic.Texts.HealthTexts.Failed));
            return !marked;
        }
    }
}

/// <summary>
/// «Найти копию лучше», «Дополнить альбом» and «Изменить теги» at the end of the menu of an album.
/// </summary>
public sealed class HealthAlbumFileActions(IHealthNavigation navigation, IServiceProvider services) : IAlbumFileActions
{
    /// <inheritdoc />
    public void FindBetterCopy(long releaseId) => _ = services.GetRequiredService<BetterCopyFlow>().OpenAlbumAsync(releaseId);

    /// <inheritdoc />
    public void Complete(long releaseId) => _ = CompleteAsync(releaseId);

    /// <inheritdoc />
    public void EditTags(long releaseId) => navigation.Open(new AlbumTagsRef(releaseId));

    // The page of the album in the discography, where the missing tracks of the edition are gray rows with «Скачать».
    private async Task CompleteAsync(long releaseId)
    {
        var messages = services.GetService<PocketMusic.DesignSystem.SnackbarQueue>();
        try
        {
            if (await services.GetRequiredService<AlbumCompletion>().ReadAsync(releaseId).ConfigureAwait(false) is not { } album)
            {
                PocketMusic.ViewModels.UiThread.Post(() => messages?.Show(new(HealthTexts.Failed)));
                return;
            }

            var artist = new DiscographyArtist(album.Artist, album.ArtistId);
            var mbid = album.ArtistMbid;
            CatalogRelease? release = album.GroupMbid is { } group ? new CatalogRelease(group, album.Title, ReleaseTypes.Album) : null;
            if (release is null)
            {
                var catalog = await services.GetRequiredService<DiscographyCatalog>()
                    .OpenAsync(artist, new DiscographyOptions(album.ArtistMbid), false, CancellationToken.None).ConfigureAwait(false);
                release = AlbumCompletion.Match(catalog.Releases, album.Title);
                mbid ??= catalog.ArtistMbid;
            }

            PocketMusic.ViewModels.UiThread.Post(() =>
            {
                if (release is null)
                {
                    messages?.Show(new(HealthTexts.AlbumNotInCatalog));
                    return;
                }

                navigation.Open(new PocketMusic.Discography.DiscographyAlbumRef(artist, release, mbid) { Completion = album });
            });
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or System.Text.Json.JsonException
            or TaskCanceledException or InvalidOperationException)
        {
            services.GetService<Microsoft.Extensions.Logging.ILogger<HealthAlbumFileActions>>()?.LogInformation(
                "The album {Release} could not be found in the catalog ({Error}).", releaseId, exception.GetType().Name);
            PocketMusic.ViewModels.UiThread.Post(() => messages?.Show(new(HealthTexts.CatalogUnavailable)));
        }
        catch (Microsoft.Data.Sqlite.SqliteException exception)
        {
            // The library, not the catalog: without this the touch would do nothing at all.
            services.GetService<Microsoft.Extensions.Logging.ILogger<HealthAlbumFileActions>>()?.LogWarning(exception, $"The album {releaseId} could not be read.");
            PocketMusic.ViewModels.UiThread.Post(() => messages?.Show(new(HealthTexts.Failed)));
        }
    }
}
