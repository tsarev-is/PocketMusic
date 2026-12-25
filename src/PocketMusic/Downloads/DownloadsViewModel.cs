using PocketMusic.Core.Sources;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Acquisition.Follow;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Discography;
using PocketMusic.Library;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Search;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Downloads;

/// <summary>
/// The segments of «Загрузки».
/// </summary>
public enum DownloadSegment
{
    /// <summary>
    /// «Загрузки».
    /// </summary>
    Downloads,

    /// <summary>
    /// «Желаемое».
    /// </summary>
    Wishlist,
}

/// <summary>
/// A section header of the list.
/// </summary>
/// <param name="Section">
/// The section.
/// </param>
/// <param name="CanClear">
/// Whether the header has «Очистить»: the section «Готово», when it has a row that goes.
/// </param>
public sealed record DownloadSectionHeader(DownloadSection Section, bool CanClear)
{
    /// <summary>
    /// Gets the title.
    /// </summary>
    public string Title => DownloadTexts.SectionTitle(Section);
}

/// <summary>
/// Adds an item to «Желаемое»; without it «В список желаний» is not offered.
/// </summary>
public interface IWishlistSink
{
    /// <summary>
    /// Adds the item of a job.
    /// </summary>
    /// <param name="job">
    /// The job.
    /// </param>
    /// <returns>
    /// A task that completes when the item is added.
    /// </returns>
    Task AddAsync(DownloadJob job);
}

/// <summary>
/// Plays a short fragment of a copy; without it «Послушать фрагмент» is not offered.
/// </summary>
public interface ICandidatePreview
{
    /// <summary>
    /// Plays a fragment of a copy, keeping the queue to restore it.
    /// </summary>
    /// <param name="candidate">
    /// The copy.
    /// </param>
    void Play(DownloadCandidate candidate);

    /// <summary>
    /// Whether the source of a copy has fragments: a file of a Soulseek peer has none.
    /// </summary>
    /// <param name="candidate">
    /// The copy.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when «Послушать фрагмент» is offered.
    /// </returns>
    bool CanPlay(DownloadCandidate candidate) => PocketMusic.Core.Preview.PreviewController.CanPreview(candidate.Source);
}

/// <summary>
/// The page «Загрузки»: segments «Загрузки | Желаемое», the banner after «Стоп», the header actions, the sections in the
/// order «Нужно ваше действие», «Ошибки», «Активные», «Ожидают», «Готово», and the actions of each row. One model serves the page in
/// every tab, and counts what waits for the owner also while no page is open.
/// </summary>
public sealed partial class DownloadsViewModel : ObservableObject, IDisposable
{
    /// <summary>
    /// The setting that keeps the chosen segment.
    /// </summary>
    public const string SegmentKey = "downloads.segment";

    private static readonly TimeSpan RefreshDelay = TimeSpan.FromMilliseconds(200);

    // Under a moving list only the number on the button changes: every read of hundreds of jobs brings the next pause for memory nearer.
    private static readonly TimeSpan ScrollingRefreshDelay = TimeSpan.FromSeconds(1);

    private const int CoverSize = 96;

    private readonly DownloadCoordinator _coordinator;
    private readonly ArtistFollows? _follows;
    private readonly INavigator _navigator;
    private readonly FileSwapService? _swaps;
    private readonly Core.Library.Health.ImportHold? _hold;
    private readonly IAppSettings _settings;
    private readonly IStorageAccess? _storage;
    private readonly ISystemPanels? _panels;
    private readonly IAccessibilityAnnouncer? _announcer;
    private readonly TimeProvider _time;
    private readonly ILogger<DownloadsViewModel> _logger;
    private readonly HashSet<long> _expanded = [];
    private readonly Dictionary<long, DownloadRowModel> _rows = [];
    private readonly HashSet<DownloadRowModel> _pendingCovers = [];
    private bool _disposed;
    private Dictionary<long, DownloadJob> _snapshot = [];
    private IReadOnlyList<FileSwapReview> _reviews = [];
    private readonly PocketMusic.Core.Upgrades.SoulseekMarks? _marks;
    private IReadOnlyList<PocketMusic.Core.Upgrades.MarkFind> _finds = [];
    private IReadOnlyList<QualityOffer> _offers = [];
    private IReadOnlyList<AutoReplaced> _replaced = [];
    private readonly ITrackDetailsPresenter? _details;
    private readonly ITrackInfoSource? _covers;
    private readonly LibraryEvents? _libraryEvents;
    private int _refreshing;
    private long _readVersion;
    private long _displayedVersion;
    private long? _jobToReveal;
    private ITimer? _expiry;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDownloadsSegment))]
    private DownloadSegment _segment;

    [ObservableProperty]
    private bool _canResumeAll;

    [ObservableProperty]
    private bool _canPauseAll;

    [ObservableProperty]
    private bool _hasStopBanner;

    [ObservableProperty]
    private bool _isEmpty = true;

    [ObservableProperty]
    private bool _wifiOnly;

    [ObservableProperty]
    private bool _isLoaded;

    // How many downloads and copies wait for the owner: the number on the button «Загрузки».
    [ObservableProperty]
    private int _attentionCount;

    /// <summary>
    /// Creates the model of «Загрузки».
    /// </summary>
    /// <param name="coordinator">
    /// The downloads.
    /// </param>
    /// <param name="navigator">
    /// Opens albums, settings and other screens over «Загрузки».
    /// </param>
    /// <param name="settings">
    /// Keeps the segment.
    /// </param>
    /// <param name="storage">
    /// «Дать доступ».
    /// </param>
    /// <param name="panels">
    /// «Настройки сети».
    /// </param>
    /// <param name="announcer">
    /// TalkBack announcements of «готово» and «ошибка».
    /// </param>
    /// <param name="time">
    /// Clock of the section «Готово».
    /// </param>
    /// <param name="wishlist">
    /// «В список желаний».
    /// </param>
    /// <param name="preview">
    /// «Послушать фрагмент».
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    public DownloadsViewModel(DownloadCoordinator coordinator, INavigator navigator, IAppSettings settings, IStorageAccess? storage = null,
        ISystemPanels? panels = null, IAccessibilityAnnouncer? announcer = null, TimeProvider? time = null, IWishlistSink? wishlist = null,
        ICandidatePreview? preview = null, ILogger<DownloadsViewModel>? logger = null, ITrackInfoSource? covers = null,
        WishlistStore? wishlistStore = null, WishlistDownloads? wishlistDownloads = null, DiscographyPages? discographyPages = null,
        ITrackDetailsPresenter? details = null, LibraryEvents? libraryEvents = null, FileSwapService? swaps = null,
        ArtistFollows? follows = null, PocketMusic.Core.Upgrades.SoulseekMarks? marks = null,
        WishlistRecheckViewModel? recheck = null, Upgrades.AlbumQualityViewModel? albumQuality = null,
        Core.Library.Health.ImportHold? hold = null)
    {
        _hold = hold;
        Recheck = recheck;
        AlbumQuality = albumQuality;
        if (albumQuality is not null)
            albumQuality.Offers.Changed += OnStoreChanged;
        if (albumQuality?.Replacements is { } replacements)
            replacements.Changed += OnStoreChanged;
        _marks = marks;
        if (marks is not null)
            marks.Changed += OnStoreChanged;
        _follows = follows;
        if (follows is not null)
        {
            follows.Changed += OnStoreChanged;
            if (!follows.Loaded)
                _ = follows.LoadAsync();
        }
        _details = details;
        _swaps = swaps;
        _covers = covers;
        _libraryEvents = libraryEvents;
        _coordinator = coordinator;
        _navigator = navigator;
        _settings = settings;
        _storage = storage;
        _panels = panels;
        _announcer = announcer;
        _time = time ?? TimeProvider.System;
        Wishlist = wishlist;
        Preview = preview;
        _logger = logger ?? NullLogger<DownloadsViewModel>.Instance;
        _segment = settings.Get(SegmentKey) == nameof(DownloadSegment.Wishlist) ? DownloadSegment.Wishlist : DownloadSegment.Downloads;
        _wifiOnly = coordinator.WifiOnly;
        coordinator.WifiOnlyChanged += OnWifiOnlyChanged;
        coordinator.Store.Changed += OnStoreChanged;
        if (_libraryEvents is not null && _covers is not null)
            _libraryEvents.Changed += OnLibraryChanged;
        if (_swaps is not null)
        {
            _swaps.ReviewsChanged += OnReviewsChanged;
            _swaps.Comparing += OnComparing;
        }
        DiscographyPages = discographyPages;
        AttachWishlist(wishlistStore, wishlistDownloads);
        _ = RefreshSafeAsync();
    }

    /// <summary>
    /// Raised to open «Поиск» in the mode «Найти и скачать», with what to look for when it is known.
    /// </summary>
    public event EventHandler? FindAndDownloadRequested;

    /// <summary>
    /// Raised when the list may have the row the page was opened for; the page on the screen takes it.
    /// </summary>
    internal event Action? RevealRequested;

    /// <summary>
    /// Raised when a row asks for the sheet «Нужен ваш выбор».
    /// </summary>
    public event Action<DownloadRowModel>? ChoiceRequested;

    /// <summary>
    /// Raised when the cancel of an album or a discography needs a confirmation; the number is the tracks it stops.
    /// </summary>
    public event Action<DownloadRowModel, int>? CancelConfirmationRequested;

    /// <summary>
    /// Raised when a row asks for «Подробности».
    /// </summary>
    public event Action<DownloadRowModel>? DetailsRequested;

    /// <summary>
    /// Raised when a candidate that waits for review asks for its row in «Нужна проверка» («Открыть»).
    /// </summary>
    public event Action<FileSwapReview>? ReviewRequested;

    /// <summary>
    /// Gets the items of the list: section headers and rows, with the tracks of expanded albums below them.
    /// </summary>
    public ObservableCollection<object> Items { get; } = [];

    /// <summary>
    /// Gets «В список желаний», when available.
    /// </summary>
    public IWishlistSink? Wishlist { get; }
    internal DiscographyPages? DiscographyPages { get; }

    /// <summary>
    /// Gets «Послушать фрагмент», when available.
    /// </summary>
    public ICandidatePreview? Preview { get; }

    /// <summary>
    /// The check of the quality of the downloaded albums, with the better copies it found.
    /// </summary>
    internal Upgrades.AlbumQualityViewModel? AlbumQuality { get; }

    /// <summary>
    /// The covers of the library.
    /// </summary>
    internal ITrackInfoSource? Covers => _covers;

    /// <summary>
    /// Gets the coordinator.
    /// </summary>
    public DownloadCoordinator Coordinator => _coordinator;

    /// <summary>
    /// Gets whether the segment «Загрузки» is chosen.
    /// </summary>
    public bool IsDownloadsSegment => Segment == DownloadSegment.Downloads;

    /// <summary>
    /// Gets the rows by job ID.
    /// </summary>
    public IReadOnlyDictionary<long, DownloadRowModel> Rows => _rows;

    /// <summary>
    /// The page is being opened: the segment and the row follow what opened it.
    /// </summary>
    /// <param name="target">
    /// What to show.
    /// </param>
    public void Enter(DownloadsRef target)
    {
        if ((target.Segment ?? (AttentionCount > 0 ? DownloadSegment.Downloads : null)) is { } segment)
        {
            SelectSegment(segment);
        }

        _jobToReveal = target.JobId;
        RevealRequested?.Invoke();
    }

    /// <summary>
    /// Takes the row of the job the page was opened for: its own, or the one of its album while the album is closed.
    /// </summary>
    /// <returns>
    /// The row, once; <see langword="null"/> when there is none, or while the list does not have a job queued a moment ago.
    /// </returns>
    internal DownloadRowModel? TakeRowToReveal()
    {
        for (var id = _jobToReveal; id is { } job; id = _snapshot.GetValueOrDefault(job)?.ParentId)
        {
            if (_rows.TryGetValue(job, out var row) && Items.Contains(row))
            {
                _jobToReveal = null;
                return row;
            }
        }

        return null;
    }

    /// <summary>
    /// Reads the jobs again and rebuilds the sections.
    /// </summary>
    /// <returns>
    /// A task that completes when the list shows the jobs.
    /// </returns>
    public async Task RefreshAsync()
    {
        var version = Interlocked.Increment(ref _readVersion);
        var jobs = await ReadJobsAsync().ConfigureAwait(true);
        var reviews = _swaps is null ? [] : await _swaps.GetReviewsAsync().ConfigureAwait(true);
        var finds = _marks is null ? [] : await _marks.FindsAsync().ConfigureAwait(true);
        var offers = AlbumQuality is null ? [] : await AlbumQuality.Offers.ListAllAsync().ConfigureAwait(true);
        var replaced = AlbumQuality?.Replacements is { } replacements ? await replacements.ListAsync().ConfigureAwait(true) : [];
        ApplySnapshot(jobs, reviews, finds, offers, replaced, version);
    }

    /// <summary>
    /// «Пауза всех» or «Продолжить все».
    /// </summary>
    /// <returns>
    /// A task that completes when the jobs changed.
    /// </returns>
    /// <summary>
    /// The screen became visible again (also on the way back from the storage page after «Освободить место» or a sign-in): waits whose
    /// cause is gone end, and the list is read again.
    /// </summary>
    /// <returns>
    /// A task that completes when the list is current.
    /// </returns>
    public async Task ActivatedAsync()
    {
        try
        {
            await _coordinator.RecheckAsync().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The downloads could not be checked again.");
        }

        await RefreshAsync().ConfigureAwait(true);
        if (AlbumQuality is not null)
            await AlbumQuality.RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// «Пауза всех»: every download that runs or waits stops.
    /// </summary>
    /// <returns>
    /// A task that completes when the jobs are paused.
    /// </returns>
    public Task PauseAllAsync() => ActAsync(_coordinator.PauseAllAsync);

    /// <summary>
    /// «Продолжить все»: every download the owner paused or stopped goes on, also while others still run.
    /// </summary>
    /// <returns>
    /// A task that completes when the jobs are queued.
    /// </returns>
    public Task ResumeAllAsync() => ActAsync(_coordinator.ResumeAllAsync);

    /// <summary>
    /// Switches «Только по Wi-Fi».
    /// </summary>
    /// <returns>
    /// A task that completes when the jobs follow the rule.
    /// </returns>
    public async Task ToggleWifiOnlyAsync()
    {
        WifiOnly = !_coordinator.WifiOnly;
        if (!await ActAsync(() => _coordinator.SetWifiOnlyAsync(WifiOnly)).ConfigureAwait(true))
            WifiOnly = _coordinator.WifiOnly;
    }

    /// <summary>
    /// «Очистить» of «Готово».
    /// </summary>
    /// <returns>
    /// A task that completes when the section is empty.
    /// </returns>
    public Task ClearDoneAsync() => ActAsync(_coordinator.ClearDoneAsync);

    /// <summary>
    /// «Найти музыку»: opens «Поиск» in the mode «Найти и скачать».
    /// </summary>
    public void FindMusic() => FindAndDownloadRequested?.Invoke(this, EventArgs.Empty);

    private void OtherSource(DownloadJob job) =>
        FindAndDownloadRequested?.Invoke(this, SearchIntent.FromDownload(job));

    /// <summary>
    /// Chooses a segment; the choice is kept between openings and restarts.
    /// </summary>
    /// <param name="segment">
    /// The segment.
    /// </param>
    public void SelectSegment(DownloadSegment segment)
    {
        Segment = segment;
    }

    /// <summary>
    /// A touch on a row: an album or a discography opens or closes its tracks; a finished track or album opens in the library.
    /// </summary>
    /// <param name="row">
    /// The row.
    /// </param>
    /// <returns>
    /// A task that completes when the touch is handled.
    /// </returns>
    public async Task TouchAsync(DownloadRowModel row)
    {
        // A candidate that waits for review opens its row in «Нужна проверка», not the track.
        if (row.Actions.Contains(DownloadAction.OpenReview))
        {
            await OpenReviewAsync(row.Job).ConfigureAwait(true);
            return;
        }

        // A candidate that stopped because its track changed still opens that track, like a finished row.
        if (row.Job.State == DownloadState.Imported
            || row.Job is { State: DownloadState.Cancelled, IsReplacement: true } && row.Actions.Contains(DownloadAction.Open))
        {
            if (row.Job.OtherRecording && row.Job.TrackId is { } track && _details != null)
            {
                _details.Show(track);
                return;
            }
            await OpenAsync(row.Job).ConfigureAwait(true);
            return;
        }

        if (row.IsExpandable)
        {
            if (!_expanded.Remove(row.Id))
            {
                _expanded.Add(row.Id);
            }

            // A touch is answered at once, also right after a fling.
            _touched = true;
            Apply(_pendingJobs ?? _snapshot.Values.ToArray());
        }
        else
        {
            row.IsDetailOpen = !row.IsDetailOpen;
        }
    }

    /// <summary>
    /// Runs an action of a row.
    /// </summary>
    /// <param name="row">
    /// The row.
    /// </param>
    /// <param name="action">
    /// The action.
    /// </param>
    /// <returns>
    /// A task that completes when the action is done.
    /// </returns>
    public async Task ExecuteAsync(DownloadRowModel row, DownloadAction action)
    {
        var job = row.Job;
        if (job.Kind != DownloadKind.Track && action is DownloadAction.ChooseVersion or DownloadAction.SignIn
            && job is not { Kind: DownloadKind.Album, Discography.CandidateCount: > 0 }
            && TrackNeeding(job, job.Reason) is { } track)
        {
            // An album that waits for the owner waits for one of its tracks: the choice (its candidates) and the sign-in (its
            // source) are that track's.
            row = RowOf(track);
            job = track;
        }

        try
        {
            switch (action)
            {
                case DownloadAction.EnableSource:
                    // The source of this job, and only it: the other switches stay as the owner left them.
                    if (job.Source == "SoundCloud")
                        await _coordinator.SetSoundCloudAsync(true);
                    else if (job.Source == SourceIds.Soulseek)
                        await _coordinator.SetSoulseekAsync(true);
                    else if (job.Source == SourceIds.Bandcamp)
                        await _coordinator.SetBandcampAsync(true);
                    else
                        await _coordinator.SetYouTubeAsync(true);
                    break;
                case DownloadAction.FindArtist:
                    FindAndDownloadRequested?.Invoke(this, new ChannelLookupEventArgs(job.Artist));
                    return;
                case DownloadAction.ChooseVersion when job.Source == SourceIds.Soulseek &&
                    job.Kind == DownloadKind.Track && DownloadCandidates.Read(job.CandidatesJson).Count == 0:
                    FindMusic();
                    return;
                case DownloadAction.ChooseVersion:
                    ChoiceRequested?.Invoke(row);
                    return;
                case DownloadAction.OtherSource when job is { Kind: DownloadKind.Album, Discography.CandidateCount: > 0 }:
                    ChoiceRequested?.Invoke(row);
                    return;
                case DownloadAction.OtherSource when DownloadCandidates.Read(job.CandidatesJson).Count > 1:
                    ChoiceRequested?.Invoke(row);
                    return;
                case DownloadAction.OtherSource:
                    OtherSource(job);
                    return;
                case DownloadAction.FindAndDownload:
                    FindMusic();
                    return;
                case DownloadAction.Details:
                    DetailsRequested?.Invoke(row);
                    return;
                case DownloadAction.Follow:
                    Discography.ArtistFollowUi.ShowOffer(null, FollowTargetOf(job));
                    return;
                case DownloadAction.Cancel when job.Kind is DownloadKind.Album or DownloadKind.Discography or DownloadKind.Link:
                    CancelConfirmationRequested?.Invoke(row, await _coordinator.CountUnfinishedAsync(job.Id).ConfigureAwait(true));
                    return;
                case DownloadAction.Cancel:
                    await _coordinator.CancelAsync(job.Id).ConfigureAwait(true);
                    break;
                case DownloadAction.Pause:
                    await _coordinator.PauseAsync(job.Id).ConfigureAwait(true);
                    break;
                case DownloadAction.Resume:
                    await _coordinator.ResumeAsync(job.Id).ConfigureAwait(true);
                    break;
                case DownloadAction.DownloadMissingTracks when DiscographyPages is { } albumPages:
                    await albumPages.RetryAsync(job, missingTracks: true).ConfigureAwait(true);
                    break;
                case DownloadAction.RetryAlbum when job.Discography is not null && DiscographyPages is { } discography:
                    if (job.Kind == DownloadKind.Album)
                        await discography.RetryAsync(job).ConfigureAwait(true);
                    else
                    {
                        foreach (var child in (await _coordinator.Store.GetOverviewAsync().ConfigureAwait(true)).Where(j => j.ParentId == job.Id && j is { State: DownloadState.Failed, Discography.Handled: false }))
                            await discography.RetryAsync(child).ConfigureAwait(true);
                    }
                    break;
                case DownloadAction.Retry or DownloadAction.RetryLater or DownloadAction.RetryAlbum or DownloadAction.DownloadAgain:
                    await _coordinator.RetryAsync(job.Id).ConfigureAwait(true);
                    break;
                case DownloadAction.ContinueNow when job.RunsAtNight:
                    await _coordinator.ContinueNowAsync(job.Id).ConfigureAwait(true);
                    break;
                case DownloadAction.AddAnyway:
                    await _coordinator.AcceptMismatchAsync(job.Id).ConfigureAwait(true);
                    break;
                case DownloadAction.ListenNew:
                    if (job.StagedFile is { } staged)
                        PocketMusic.DesignSystem.Controls.Ui.Service<IStagedCopyPreview>()?.Play(staged, row.Title);
                    return;
                case DownloadAction.StartAgain or DownloadAction.ContinueNow:
                    await _coordinator.StartAgainAsync().ConfigureAwait(true);
                    break;
                case DownloadAction.DownloadOverMobile:
                    await _coordinator.AllowMobileAsync(job.Id).ConfigureAwait(true);
                    break;
                case DownloadAction.NetworkSettings:
                    _panels?.OpenNetworkSettings();
                    return;
                case DownloadAction.GrantAccess:
                    _storage?.RequestAccess();
                    return;
                case DownloadAction.FreeSpace:
                    _navigator.Open(new SettingsStorageRef());
                    return;
                case DownloadAction.SignIn:
                    // The sign-in of the source that asked for it; the jobs go on through DownloadCoordinator.SignedInAsync.
                    if (job.Source == SourceIds.Soulseek)
                        _navigator.Open(new SettingsSoulseekRef());
                    else if (job.Source is not { } source || !_navigator.Open(new SourceSignInRef(source)))
                    {
                        _navigator.Open(new SettingsExternalServicesRef());
                    }

                    return;
                case DownloadAction.UpdateExtractor:
                    _navigator.Open(new SettingsExtractorRef());
                    return;
                case DownloadAction.Remove when job is { Kind: DownloadKind.Album, ParentId: not null, State: DownloadState.Failed, Discography: not null }:
                    await _coordinator.Store.MarkDiscographyHandledAsync(job.Id).ConfigureAwait(true);
                    break;
                case DownloadAction.Remove:
                    // Only this row: a protected track leaves its album, the rest of the album stays.
                    await _coordinator.RemoveAsync([job.Id]).ConfigureAwait(true);
                    break;
                case DownloadAction.AddToWishlist when job.Discography?.Edition is not null && DiscographyPages is { } wishlistPages:
                    await wishlistPages.WishAsync(job).ConfigureAwait(true);
                    break;
                case DownloadAction.AddToWishlist when Wishlist is not null:
                    await Wishlist.AddAsync(job).ConfigureAwait(true);
                    await _coordinator.RemoveAsync([job.Id]).ConfigureAwait(true);
                    break;
                case DownloadAction.Open:
                    await OpenAsync(job).ConfigureAwait(true);
                    return;
                case DownloadAction.OpenReview:
                    await OpenReviewAsync(job).ConfigureAwait(true);
                    return;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "Download action {Action} failed.", action);
            TellFailure();
        }

        await RefreshAfterActionAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// The owner confirmed the cancel of an album or a discography.
    /// </summary>
    /// <param name="row">
    /// The row.
    /// </param>
    /// <returns>
    /// A task that completes when the jobs are cancelled.
    /// </returns>
    public Task ConfirmCancelAsync(DownloadRowModel row) => ActAsync(() => _coordinator.CancelAsync(row.Id));

    /// <summary>
    /// The owner chose a copy.
    /// </summary>
    /// <param name="row">
    /// The row.
    /// </param>
    /// <param name="candidate">
    /// The copy.
    /// </param>
    /// <returns>
    /// A task that completes when the job is queued.
    /// </returns>
    public Task ChooseAsync(DownloadRowModel row, DownloadCandidate candidate) => ActAsync(() => _coordinator.ChooseAsync(row.Id, candidate));

    /// <summary>
    /// «Ни один не подходит».
    /// </summary>
    /// <param name="row">
    /// The row.
    /// </param>
    /// <returns>
    /// A task that completes when the job failed.
    /// </returns>
    public Task RejectCandidatesAsync(DownloadRowModel row) => ActAsync(() => _coordinator.RejectCandidatesAsync(row.Id));

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var row in _rows.Values) ReleaseCover(row);
        if (_follows is not null) _follows.Changed -= OnStoreChanged;
        _coordinator.WifiOnlyChanged -= OnWifiOnlyChanged;
        _coordinator.Store.Changed -= OnStoreChanged;
        if (_marks is not null)
            _marks.Changed -= OnStoreChanged;
        if (AlbumQuality is { Offers: { } offers })
            offers.Changed -= OnStoreChanged;
        if (AlbumQuality?.Replacements is { } replacements)
            replacements.Changed -= OnStoreChanged;
        if (_libraryEvents is not null && _covers is not null)
            _libraryEvents.Changed -= OnLibraryChanged;
        if (_swaps is not null)
        {
            _swaps.ReviewsChanged -= OnReviewsChanged;
            _swaps.Comparing -= OnComparing;
        }
        if (_wishlistStore is not null)
            _wishlistStore.Changed -= OnWishlistChanged;
        if (_wishlistDownloads is not null)
            _wishlistDownloads.SearchActivityChanged -= OnWishlistSearchActivity;
        _expiry?.Dispose();
    }

    partial void OnSegmentChanged(DownloadSegment value)
    {
        _settings.Set(SegmentKey, value.ToString());
    }

    private async Task OpenAsync(DownloadJob job)
    {
        if (job.Link?.Type == LinkType.Playlist && job.Url is { } url && await _coordinator.Store.ImportedPlaylistAsync(url) is { } playlist)
        {
            _navigator.Open(new PlaylistRef(playlist));
            return;
        }
        var tracks = (job.IsWorkItem ? new List<DownloadJob> { job } : Descendants(job).Where(j => j.Kind == DownloadKind.Track).ToList())
            .Select(j => j.Replacement?.TrackId ?? j.TrackId).OfType<long>().Distinct().ToList();
        if (tracks.Count == 0)
        {
            return;
        }

        var release = await _coordinator.Store.ReleaseOfAsync(tracks[0]).ConfigureAwait(true);
        // A track opens its album at that track; an album opens its album. A replacement candidate opens the track it is for.
        var album = release is { } releaseId ? new AlbumRef(releaseId, job.IsWorkItem ? tracks[0] : null) : null;
        if (album is null || !_navigator.Open(album))
        {
            _navigator.Open(new RecentlyAddedRef(tracks));
        }
    }

    private IEnumerable<DownloadJob> Descendants(DownloadJob job)
    {
        foreach (var child in _snapshot.Values.Where(j => j.ParentId == job.Id))
        {
            yield return child;
            foreach (var below in Descendants(child))
            {
                yield return below;
            }
        }
    }

    private DownloadJob? TrackNeeding(DownloadJob parent, DownloadReason reason)
    {
        return Descendants(parent).FirstOrDefault(j => j.Kind == DownloadKind.Track && j.State == DownloadState.WaitingForUser && j.Reason == reason);
    }

    private DownloadRowModel RowOf(DownloadJob job)
    {
        if (!_rows.TryGetValue(job.Id, out var row))
        {
            row = new DownloadRowModel(this);
            row.Update(job, null, false, false, 0, Wishlist is not null);
        }

        return row;
    }

    private void OnLibraryChanged(object? sender, LibraryChange change)
    {
        UiThread.Run(() =>
        {
            foreach (var row in _rows.Values.Where(row => row.CoverTrackId is { } id && change.TrackIds.Contains(id)))
                RequestCover(row);
        });
        OnStoreChanged();
    }

    /// <summary>
    /// Whether a finished discography offers the subscription to its artist, also one with albums not found («Скачано 8 из 9 · 1 не
    /// найден»): not for an artist the owner already follows.
    /// </summary>
    /// <param name="job">
    /// The root job of the discography.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when «Подписаться» is offered.
    /// </returns>
    internal bool OffersFollow(DownloadJob job) =>
        _follows is { Loaded: true } follows && job is { Kind: DownloadKind.Discography, Discography.Subscription: false }
        && (job.State == DownloadState.Imported || job is { State: DownloadState.Failed, Reason: DownloadReason.PartialAlbum })
        && follows.Find(FollowTargetOf(job)) is null;

    /// <summary>
    /// The artist of a discography job.
    /// </summary>
    /// <param name="job">
    /// The root job of the discography.
    /// </param>
    /// <returns>
    /// The artist with the artist of MusicBrainz and the page of the source the discography had.
    /// </returns>
    internal static FollowTarget FollowTargetOf(DownloadJob job)
    {
        // The key of a discography is its artist (the MBID, «artist:<id>» of the library or the page of the source) and its editions.
        long? local = null;
        if (job.SourceId is { } key && key.StartsWith("artist:", StringComparison.Ordinal))
        {
            var rest = key[7..];
            var colon = rest.IndexOf(':');
            if (long.TryParse(colon < 0 ? rest : rest[..colon], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var id))
                local = id;
        }

        var browse = job.Discography?.ArtistBrowseId;
        // A plan written before the source was kept is one of YouTube Music, the only page a discography had then.
        return new(job.Artist ?? job.Title, local, job.Discography?.ArtistMbid, browse is null ? null : job.Discography?.ArtistSource ?? "YouTubeMusic", browse);
    }

    private void OnStoreChanged()
    {
        if (Interlocked.Exchange(ref _refreshing, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(Ui.Scrolling ? ScrollingRefreshDelay : RefreshDelay).ConfigureAwait(false);
            Interlocked.Exchange(ref _refreshing, 0);
            await RefreshSafeAsync().ConfigureAwait(false);
        });
    }

    // The downloads that left «Готово» stay in the database for good: the list does not read them after every step of a transfer.
    private Task<IReadOnlyList<DownloadJob>> ReadJobsAsync() => _coordinator.Store.GetListedAsync(_time.GetUtcNow() - DownloadActions.DoneWindow);

    /// <summary>
    /// Runs an action of the page. One that fails is logged and told; the list then shows what the jobs are now.
    /// </summary>
    /// <param name="action">
    /// The action.
    /// </param>
    /// <param name="name">
    /// Its name in the log.
    /// </param>
    /// <returns>
    /// Whether it succeeded.
    /// </returns>
    private async Task<bool> ActAsync(Func<Task> action, [System.Runtime.CompilerServices.CallerMemberName] string name = "")
    {
        var done = false;
        try
        {
            await action().ConfigureAwait(true);
            done = true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, $"The action {name} of the downloads failed.");
            TellFailure();
        }

        await RefreshAfterActionAsync().ConfigureAwait(true);
        return done;
    }

    // Nobody waits for a button: a list that cannot be read now keeps what it shows.
    private async Task RefreshAfterActionAsync()
    {
        try
        {
            await RefreshAsync().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The downloads could not be read.");
        }
    }

    private static void TellFailure() => Ui.Service<SnackbarQueue>()?.Show(new SnackbarMessage(Strings.LibActionFailed));

    private void OnWifiOnlyChanged() => UiThread.Run(() => WifiOnly = _coordinator.WifiOnly);

    private async Task RefreshSafeAsync()
    {
        try
        {
            var version = Interlocked.Increment(ref _readVersion);
            var jobs = await ReadJobsAsync().ConfigureAwait(false);
            var reviews = _swaps is null ? [] : await _swaps.GetReviewsAsync().ConfigureAwait(false);
            var finds = _marks is null ? [] : await _marks.FindsAsync().ConfigureAwait(false);
            var offers = AlbumQuality is null ? [] : await AlbumQuality.Offers.ListAllAsync().ConfigureAwait(false);
            var replaced = AlbumQuality?.Replacements is { } replacements ? await replacements.ListAsync().ConfigureAwait(false) : [];
            UiThread.Run(() => ApplySnapshot(jobs, reviews, finds, offers, replaced, version));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The downloads could not be read.");
        }
    }

    private bool _comparing;
    internal sealed record ComparingCopy
    {
        internal static ComparingCopy Instance { get; } = new();
    }

    private void OnComparing(bool comparing) => UiThread.Run(() =>
    {
        _comparing = comparing;
        Apply(_pendingJobs ?? _snapshot.Values.ToArray());
    });

    // The copies the owner chose «Заменить всё равно» for, while they are measured and moved: up to half a minute.
    private readonly Dictionary<long, ReplacingCopy> _replacing = [];

    /// <summary>
    /// The row of a copy that takes the place of the file after the owner's answer.
    /// </summary>
    /// <param name="Id">
    /// The review.
    /// </param>
    /// <param name="Title">
    /// Its title.
    /// </param>
    internal sealed record ReplacingCopy(long Id, string Title);

    internal sealed record ReviewHeading
    {
        internal static ReviewHeading Instance { get; } = new();
    }

    internal sealed record OffersHeading
    {
        internal static OffersHeading Instance { get; } = new();
    }

    internal sealed record ReplacedHeading
    {
        internal static ReplacedHeading Instance { get; } = new();
    }

    /// <summary>
    /// «Вернуть прежнюю» of an automatic replacement: the previous files come back, and the copy is not offered again.
    /// </summary>
    /// <param name="replaced">
    /// The replacement.
    /// </param>
    /// <returns>
    /// What the journal answered.
    /// </returns>
    internal async Task<FileSwapResult> RestoreReplacedAsync(AutoReplaced replaced)
    {
        try
        {
            var result = await AlbumQuality!.Replacements!.RestoreAsync(replaced).ConfigureAwait(true);
            await RefreshAsync().ConfigureAwait(true);
            return result;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "An automatic replacement could not be undone.");
            return new(replaced.SwapId, "unavailable");
        }
    }

    internal void OpenAlbum(long releaseId) => _navigator.Open(new AlbumRef(releaseId));

    /// <summary>
    /// A press on an automatic replacement: the page of its album, or the details of a single track.
    /// </summary>
    internal void OpenReplaced(AutoReplaced replaced)
    {
        if (replaced.ReleaseId is { } release)
            OpenAlbum(release);
        else if (replaced.TrackId is { } track)
            _details?.Show(track);
    }

    /// <summary>
    /// A press on an offer: the page of its album, or the details of a track without one.
    /// </summary>
    internal void OpenOffer(QualityOffer offer)
    {
        switch (offer)
        {
            case AlbumQualityOffer album:
                OpenAlbum(album.ReleaseId);
                break;
            case TrackQualityOffer { ReleaseId: { } release }:
                OpenAlbum(release);
                break;
            case TrackQualityOffer track:
                _details?.Show(track.TrackId);
                break;
        }
    }

    /// <summary>
    /// «Не предлагать» of a better copy of an album or a track.
    /// </summary>
    internal async Task RefuseOfferAsync(QualityOffer offer)
    {
        try
        {
            await AlbumQuality!.Offers.RefuseAsync(offer).ConfigureAwait(true);
            await RefreshAsync().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "A better copy could not be refused.");
        }
    }

    /// <summary>
    /// «Заменить» of an offer: the copy it keeps is downloaded; without one, or when it cannot be had, the sheet searches again.
    /// </summary>
    /// <param name="offer">
    /// The offer.
    /// </param>
    /// <returns>
    /// What happened, or <see langword="null"/> when the offer had no copy and the sheet was opened. The sheet is open also after
    /// <see cref="BetterCopyStart.Unavailable"/>.
    /// </returns>
    internal async Task<BetterCopyStart?> ReplaceOfferAsync(QualityOffer offer)
    {
        // The row says that its copy could not be had: the same one is not asked for again.
        if (offer.Unavailable)
        {
            SearchOfferAgain(offer);
            return null;
        }

        BetterCopyStart? start;
        try
        {
            start = AlbumQuality is null ? null : await AlbumQuality.ReplaceAsync(offer).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The copy of an offer could not be queued.");
            return BetterCopyStart.Changed;
        }

        if (start is not null)
            await RefreshAsync().ConfigureAwait(true);
        // The owner may have answered «Не предлагать» while the peer was asked.
        if (start is null || start is BetterCopyStart.Unavailable && _offers.Any(known => IsSame(known, offer)))
            SearchOfferAgain(offer);
        return start;
    }

    private static bool IsSame(QualityOffer one, QualityOffer other) => (one, other) switch
    {
        (AlbumQualityOffer a, AlbumQualityOffer b) => a.ReleaseId == b.ReleaseId,
        (TrackQualityOffer a, TrackQualityOffer b) => a.TrackId == b.TrackId,
        _ => false,
    };

    /// <summary>
    /// The sheet «Найти копию лучше» of the album or the track searches the sources again.
    /// </summary>
    private void SearchOfferAgain(QualityOffer offer)
    {
        switch (offer)
        {
            case AlbumQualityOffer album:
                Ui.Service<IAlbumFileActions>()?.FindBetterCopy(album.ReleaseId);
                break;
            case TrackQualityOffer track:
                Ui.Service<ITrackFileActions>()?.FindBetterCopy(track.TrackId);
                break;
        }
    }

    internal Task<FileSwapResult> ApplySwapReviewAsync(FileSwapReview review, bool asNew)
    {
        if (!asNew && _swaps is not null)
        {
            // The row answers the press at once: without it nothing would change on the screen until the file is replaced.
            _replacing[review.Id] = new(review.Id, review.Title);
            _touched = true;
            Apply(_pendingJobs ?? _snapshot.Values.ToArray());
        }

        return ApproveAsync(review, asNew);
    }

    private Task<FileSwapResult> ApproveAsync(FileSwapReview review, bool asNew) => RunSwapActionAsync(async () =>
    {
        if (asNew) return await _swaps!.AddReviewAsNewAsync(review.Id);
        // A sent file is weighed against the file the track has now, as everywhere else.
        if (review.Kind == FileSwapKind.Import && _hold is not null && await _hold.ApproveAsync(review.Id) is { } approved) return approved;
        Dictionary<long, FileSwapVersion>? revised = null;
        if (review.Kind == FileSwapKind.Import && review.Status.Reason == FileSwapService.Changed)
        {
            revised = [];
            foreach (var candidate in review.Candidates)
            {
                if (await _swaps!.GetVersionAsync(candidate.TrackId) is not { } version)
                    return review.Status;
                revised[candidate.TrackId] = version;
            }
        }
        return await _swaps!.ApproveReviewAsync(review.Id, revised);
    }, review.Id);

    internal Task<FileSwapResult> KeepSwapReviewAsync(FileSwapReview review) =>
        RunSwapActionAsync(() => _swaps!.KeepReviewAsync(review.Id), review.Id);

    // The review of a candidate is found by its job; a review already decided updates the row instead.
    private async Task OpenReviewAsync(DownloadJob job)
    {
        if (_reviews.FirstOrDefault(review => review.DownloadJobId == job.Id) is { } open)
        {
            if (!_replacing.ContainsKey(open.Id)) ReviewRequested?.Invoke(open);
            return;
        }
        await RefreshAsync().ConfigureAwait(true);
        if (_reviews.FirstOrDefault(review => review.DownloadJobId == job.Id) is { } read)
        {
            ReviewRequested?.Invoke(read);
            return;
        }
        await SettleReviewsSafeAsync().ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
    }

    // The owner's decision (or an expiry) ends «Ждёт проверки» of the candidate's row.
    private void OnReviewsChanged()
    {
        OnStoreChanged();
        _ = Task.Run(SettleReviewsSafeAsync);
    }

    private async Task SettleReviewsSafeAsync()
    {
        try
        {
            await _coordinator.SettleReviewsAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The candidates that waited for review could not be updated.");
        }
    }

    /// <summary>
    /// «Скачать и заменить» of a copy a mark for Soulseek found.
    /// </summary>
    internal async Task<PocketMusic.Core.Library.Health.BetterCopyStart?> DownloadFindAsync(PocketMusic.Core.Upgrades.MarkFind find)
    {
        try
        {
            var start = await _marks!.ReplaceAsync(find).ConfigureAwait(true);
            await RefreshAsync().ConfigureAwait(true);
            return start;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The copy found for a mark could not be queued.");
            return null;
        }
    }

    /// <summary>
    /// «Не подходит» of a copy a mark for Soulseek found.
    /// </summary>
    internal async Task<bool> RejectFindAsync(PocketMusic.Core.Upgrades.MarkFind find)
    {
        try
        {
            var refused = await _marks!.RejectAsync(find).ConfigureAwait(true);
            await RefreshAsync().ConfigureAwait(true);
            return refused;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The copy found for a mark could not be refused.");
            return false;
        }
    }

    internal Task<FileSwapResult> UndoSwapAsync(long id) => RunSwapActionAsync(() => _swaps!.UndoAsync(id), id);

    internal Task<FileSwapResult> DismissSwapReviewAsync(FileSwapReview review) => RunSwapActionAsync(async () =>
    {
        await _swaps!.DismissReviewAsync(review.Id);
        return review.Status;
    }, review.Id);

    private async Task<FileSwapResult> RunSwapActionAsync(Func<Task<FileSwapResult>> action, long id)
    {
        if (_swaps is null) return new(id, "unavailable");
        var replacing = _replacing.ContainsKey(id);
        try
        {
            var result = await action();
            await SettleReviewsSafeAsync();
            _replacing.Remove(id);
            await RefreshAsync();
            return result;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "A replacement action could not be completed.");
            if (replacing)
            {
                _replacing.Remove(id);
                Apply(_pendingJobs ?? _snapshot.Values.ToArray());
            }

            return new(id, "unavailable");
        }
    }

    private void ApplySnapshot(IReadOnlyList<DownloadJob> jobs, IReadOnlyList<FileSwapReview> reviews,
        IReadOnlyList<PocketMusic.Core.Upgrades.MarkFind> finds, IReadOnlyList<QualityOffer> offers, IReadOnlyList<AutoReplaced> replaced, long version)
    {
        if (version < _displayedVersion)
            return;
        _displayedVersion = version;
        _reviews = reviews;
        _finds = finds;
        _offers = offers;
        _replaced = replaced;
        Apply(jobs);
    }

    // Two tabs can show the same downloads. Keep only the latest update until the finger lifts.
    internal HashSet<PointerInteraction> Interactions { get; } = [];
    private IReadOnlyList<DownloadJob>? _pendingJobs;
    private bool _touched;

    internal void ResumeUpdates()
    {
        if (_pendingJobs != null) Apply(_pendingJobs);
    }

    private void Apply(IReadOnlyList<DownloadJob> jobs, bool atRest = false)
    {
        if (_disposed) return;
        // The number on the button, and where the page opens by it, do not wait.
        // A copy whose time to decide is over only says so: there is nothing to check any more.
        AttentionCount = DownloadAggregation.CountForOwner(jobs) + _finds.Count + _offers.Count
            + _reviews.Count(review => review.Status.State != "expired" && !_replacing.ContainsKey(review.Id));
        if (Interactions.Any(interaction => interaction.IsActive))
        {
            _pendingJobs = jobs;
            return;
        }
        if (!atRest && !_touched)
        {
            // The latest state waits for the end of a fling: the list is compared and its rows are written anew for it.
            _pendingJobs = jobs;
            Ui.AtRest(this, () =>
            {
                if (_pendingJobs is { } latest) Apply(latest, atRest: true);
            });
            return;
        }

        _touched = false;
        _pendingJobs = null;
        var previous = _snapshot;
        _snapshot = jobs.ToDictionary(j => j.Id);
        var children = jobs.Where(j => j.ParentId is not null).ToLookup(j => j.ParentId!.Value);
        var items = new List<object>();
        if (_comparing) items.Add(ComparingCopy.Instance);
        var seen = new HashSet<long>();
        // A nightly find that came as another recording waits for the owner with the other copies to check.
        var mismatches = jobs.Where(j => j is { IsWorkItem: true, State: DownloadState.WaitingForUser, Reason: DownloadReason.RecheckMismatch }).ToList();
        if (_reviews.Count + _replacing.Count + _finds.Count + mismatches.Count > 0)
        {
            items.Add(ReviewHeading.Instance);
            items.AddRange(_reviews.Select(review => _replacing.TryGetValue(review.Id, out var replacing) ? replacing : (object)review));
            // The journal lists a copy no more once it moves the files.
            items.AddRange(_replacing.Values.Where(copy => _reviews.All(review => review.Id != copy.Id)));
            items.AddRange(_finds);
            foreach (var job in mismatches)
                AddRow(items, seen, job, children, 0);
        }

        if (_offers.Count > 0)
        {
            items.Add(OffersHeading.Instance);
            items.AddRange(_offers);
        }

        // What «Заменять автоматически» replaced waits for nobody: it is told here, with «Вернуть прежнюю», and not counted on the button.
        if (_replaced.Count > 0)
        {
            items.Add(ReplacedHeading.Instance);
            items.AddRange(_replaced);
        }
        var now = _time.GetUtcNow();
        foreach (var (section, sectionJobs) in DownloadActions.Group(jobs, now))
        {
            items.Add(new DownloadSectionHeader(section, sectionJobs.Any(DownloadActions.CanClear)));
            foreach (var job in sectionJobs)
            {
                AddRow(items, seen, job, children, 0);
            }
        }

        // Only what the list shows is spoken: a collapsed album says «готово» once, not once per track; the tracks of an open
        // album, and a track listed under «Нужно ваше действие», speak for themselves.
        if (previous.Count > 0)
        {
            foreach (var id in seen)
            {
                if (DownloadTexts.Announcement(previous.GetValueOrDefault(id), _snapshot[id]) is { } phrase)
                {
                    _announcer?.Announce(phrase);
                }
            }
        }

        foreach (var gone in _rows.Keys.Where(id => !seen.Contains(id)).ToList())
        {
            ReleaseCover(_rows[gone]);
            _rows.Remove(gone);
        }

        KeyedRows.Apply(Items, items, item => item, Equals);
        var tracks = jobs.Where(j => j.IsWorkItem).ToList();
        HasStopBanner = tracks.Any(j => j.State == DownloadState.Paused && j.StopKind == StopKind.UserStop);
        CanPauseAll = tracks.Any(j => DownloadStateMachine.Transitions.ContainsKey((j.State, DownloadTrigger.Pause)));
        // The same pauses «Продолжить все» lifts: the waits for the network or the system end by themselves.
        CanResumeAll = tracks.Any(j => j is { State: DownloadState.Paused, StopKind: StopKind.UserPause or StopKind.UserStop });
        IsEmpty = items.Count == 0;
        IsLoaded = true;
        ScheduleExpiry(jobs, now);
        if (_jobToReveal is not null)
        {
            RevealRequested?.Invoke();
        }
    }

    private void ScheduleExpiry(IReadOnlyList<DownloadJob> jobs, DateTimeOffset now)
    {
        // «Готово» keeps a job for 7 days: the list is read again when the next one leaves, also without any change of the jobs.
        var next = jobs.Where(j => j.ParentId is null && DownloadActions.SectionOf(j) == DownloadSection.Done)
            .Select(j => (j.FinishedAt ?? j.UpdatedAt) + DownloadActions.DoneWindow)
            .Where(t => t > now)
            .DefaultIfEmpty(DateTimeOffset.MaxValue)
            .Min();
        _expiry?.Dispose();
        _expiry = null;
        if (next == DateTimeOffset.MaxValue)
        {
            return;
        }

        var due = next - now + TimeSpan.FromSeconds(1);
        _expiry = _time.CreateTimer(_ => UiThread.Run(() => Apply(_pendingJobs ?? _snapshot.Values.ToArray())), null, due, Timeout.InfiniteTimeSpan);
    }

    private void AddRow(List<object> items, HashSet<long> seen, DownloadJob job, ILookup<long, DownloadJob> children, int depth)
    {
        if (!seen.Add(job.Id))
        {
            // Already listed under «Нужно ваше действие».
            return;
        }

        var own = children[job.Id].ToList();
        var tracks = Tracks(job, children);
        var progress = job.IsWorkItem ? null
            : DownloadAggregation.ProgressOf(tracks, job.Kind == DownloadKind.Discography ? own : null);
        if (!_rows.TryGetValue(job.Id, out var row))
        {
            row = new DownloadRowModel(this);
            _rows[job.Id] = row;
        }

        var coverArrived = row.Job is { CoverMissing: true } && !job.CoverMissing;
        row.Update(job, progress, own.Count > 0, _expanded.Contains(job.Id), depth, Wishlist is not null,
            !job.IsWorkItem && DownloadAggregation.MissingOf(tracks).Count > 0);
        var track = job.TrackId ?? tracks.Select(t => t.TrackId).FirstOrDefault(t => t is not null);
        if (row.CoverTrackId != track || coverArrived)
        {
            if (row.CoverTrackId != track) ReleaseCover(row);
            row.CoverTrackId = track;
            RequestCover(row);
        }
        items.Add(row);
        if (row.IsExpanded)
        {
            foreach (var child in own.OrderBy(c => c.ItemIndex ?? 0).ThenBy(c => c.Id))
            {
                AddRow(items, seen, child, children, depth + 1);
            }
        }
    }

    internal void RequestCover(DownloadRowModel row)
    {
        if (_disposed || _rows.GetValueOrDefault(row.Id) != row) return;
        if (!row.Observed)
        {
            // The picture that waits for the row is the one before the change.
            ReleaseCover(row);
            return;
        }

        if ((_covers == null || row.CoverTrackId == null) && row.Job.Kind != DownloadKind.Discography) return;

        row.CoverLoadVersion++;
        row.CoverIsRead = false;
        // Rows entering the window in one layout pass share a single catalogue read.
        if (_pendingCovers.Add(row) && _pendingCovers.Count == 1)
            UiThread.Post(() => _ = LoadCoversAsync());
    }

    // The covers of the rows that left the screen last wait there: a list goes back and forth under the finger.
    private const int MostResting = 48;
    private readonly LinkedList<DownloadRowModel> _resting = new();

    internal bool TakeRestingCover(DownloadRowModel row) => _resting.Remove(row) && row.Cover is not null;

    internal void RestCover(DownloadRowModel row)
    {
        // A row that leaves while its new cover is read must not come back with the old one.
        if (_disposed || row.Cover is null || !row.CoverIsRead || _rows.GetValueOrDefault(row.Id) != row)
        {
            ReleaseCover(row);
            return;
        }

        _resting.AddLast(row);
        if (_resting.Count > MostResting) ReleaseCover(_resting.First!.Value);
    }

    internal void ReleaseRestingCovers()
    {
        while (_resting.First is { } oldest) ReleaseCover(oldest.Value);
    }

    internal void ReleaseCover(DownloadRowModel row)
    {
        _resting.Remove(row);
        _pendingCovers.Remove(row);
        row.CoverLoadVersion++;
        var previous = row.Cover;
        row.Cover = null;
        (previous as CoverImage)?.Dispose();
    }

    private async Task LoadCoversAsync()
    {
        var requests = _pendingCovers.Select(row => (Row: row, Version: row.CoverLoadVersion)).ToArray();
        _pendingCovers.Clear();
        var ids = requests.Select(r => r.Row.CoverTrackId).OfType<long>().Distinct().ToList();
        IReadOnlyDictionary<long, PlaybackTrack>? tracks = null;
        if (_covers != null && ids.Count > 0)
        {
            try { tracks = await _covers.GetTracksAsync(ids); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogDebug(ex, "The covers of the visible downloads could not be read.");
            }
        }

        foreach (var (row, version) in requests)
        {
            if (!Current(row, version)) continue;
            var hash = row.CoverTrackId is long id ? tracks?.GetValueOrDefault(id)?.ArtworkHash : null;
            _ = LoadCoverAsync(row, version, hash);
        }
    }

    private bool Current(DownloadRowModel row, long version) =>
        !_disposed && row.Observed && row.CoverLoadVersion == version && _rows.GetValueOrDefault(row.Id) == row;

    private async Task LoadCoverAsync(DownloadRowModel row, long version, string? hash)
    {
        try
        {
            var bitmap = hash == null ? null : await _covers!.LoadCoverAsync(hash, CoverSize);
            if (bitmap == null && Current(row, version) && row.Job is { Kind: DownloadKind.Discography } job && DiscographyPages is { } pages)
            {
                var snapshot = _snapshot;
                bitmap = await Task.Run(() =>
                {
                    var groups = snapshot.Values.Where(child => child.ParentId == job.Id)
                        .Select(child => child.Discography?.Edition?.GroupId).OfType<string>();
                    if (pages.Catalog.CachedBatchPicture(job.Discography?.ArtistBrowseId, groups) is not { } path)
                        return null;
                    using var stream = File.OpenRead(path);
                    return Avalonia.Media.Imaging.Bitmap.DecodeToWidth(stream, CoverSize);
                });
            }

            if (bitmap == null) return;
            if (!Current(row, version))
            {
                bitmap.Dispose();
                return;
            }
            var previous = row.Cover;
            row.CoverIsRead = true;
            row.Cover = new CoverImage(bitmap);
            (previous as CoverImage)?.Dispose();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogDebug(exception, "The cover of download {Job} could not be shown.", row.Id);
        }
    }

    private static List<DownloadJob> Tracks(DownloadJob job, ILookup<long, DownloadJob> children)
    {
        if (job.IsWorkItem)
        {
            return [job];
        }

        var result = new List<DownloadJob>();
        foreach (var child in children[job.Id])
        {
            result.AddRange(Tracks(child, children));
        }

        return result;
    }
}

/// <summary>
/// One row of «Загрузки»: cover, title, source and quality, short status, progress, the actions; the bytes and the speed only
/// when the row is open.
/// </summary>
public sealed partial class DownloadRowModel : ObservableObject, IObservedRow
{
    private readonly DownloadsViewModel _owner;

    [ObservableProperty]
    private DownloadJob _job = new();

    /// <summary>
    /// Gets whether the row keeps the place of the bar while it shows none: a download that waits, is paused or goes on has the
    /// same height in each of these states.
    /// </summary>
    public bool KeepsProgressPlace => Job.State is DownloadState.Queued or DownloadState.Resolving or DownloadState.WaitingForNetwork
        or DownloadState.Downloading or DownloadState.Paused or DownloadState.Verifying or DownloadState.Publishing;

    [ObservableProperty]
    private string _status = "";

    [ObservableProperty]
    private string _sourceLine = "";

    [ObservableProperty]
    private string _percent = "";

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private bool _showProgress;

    [ObservableProperty]
    private bool _isIndeterminate;

    [ObservableProperty]
    private string _transfer = "";

    [ObservableProperty]
    private bool _isDetailOpen;

    [ObservableProperty]
    private bool _isExpandable;

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private int _depth;

    [ObservableProperty]
    private string _accessibleName = "";

    [ObservableProperty]
    private IReadOnlyList<DownloadAction> _actions = [];

    [ObservableProperty]
    private Avalonia.Media.IImage? _cover;

    /// <summary>
    /// Creates a row.
    /// </summary>
    /// <param name="owner">
    /// The screen.
    /// </param>
    public DownloadRowModel(DownloadsViewModel owner)
    {
        _owner = owner;
    }

    /// <summary>
    /// Gets the job ID.
    /// </summary>
    public long Id => Job.Id;

    internal long? CoverTrackId { get; set; }
    internal long CoverLoadVersion { get; set; }
    internal bool CoverIsRead { get; set; }
    private int _observers;
    internal bool Observed => _observers > 0;

    void IObservedRow.Attach()
    {
        if (++_observers == 1 && !_owner.TakeRestingCover(this)) _owner.RequestCover(this);
    }

    void IObservedRow.Detach()
    {
        if (--_observers == 0) _owner.RestCover(this);
    }

    /// <summary>
    /// Gets the title.
    /// </summary>
    public string Title => DownloadTexts.RowTitle(Job);

    /// <summary>
    /// Gets the screen.
    /// </summary>
    public DownloadsViewModel Owner => _owner;

    /// <summary>
    /// Gets whether a reason or an error is shown (the status takes the error color).
    /// </summary>
    public bool IsError => Job.State == DownloadState.Failed || DownloadActions.IsLostCopy(Job);

    /// <summary>
    /// Gets the label of an action.
    /// </summary>
    /// <param name="action">
    /// The action.
    /// </param>
    /// <returns>
    /// The label.
    /// </returns>
    public static string LabelOf(DownloadAction action) => DownloadTexts.ActionLabel(action);

    private (DownloadJob, string?, int?, DownloadProgress?, bool, bool, int, bool, bool, bool, string) _shown;

    // A job read again holds new copies of the same lists: its plan is compared by what a row shows of it.
    private static DownloadJob Shown(DownloadJob job) => job.Discography is not { } plan ? job : job with
    {
        Discography = plan with { Edition = null, Candidates = null, Track = null },
    };

    internal void Update(DownloadJob job, DownloadProgress? progress, bool hasChildren, bool expanded, int depth, bool canWishlist, bool hasRetryableTracks = false)
    {
        // A download in progress reads the whole list again several times a second; the rows of the others show the same.
        var shown = (Shown(job), job.Discography?.Edition?.Id, job.Discography?.Candidates?.Count, progress, hasChildren, expanded, depth, canWishlist, hasRetryableTracks, _owner.OffersFollow(job),
            System.Globalization.CultureInfo.CurrentUICulture.Name);
        if (_shown.Equals(shown)) return;
        _shown = shown;
        // What is written below is one change for the row on the screen.
        _updating = true;
        try { Write(job, progress, hasChildren, expanded, depth, canWishlist, hasRetryableTracks); }
        finally { _updating = false; }
        OnPropertyChanged(string.Empty);
    }

    private bool _updating;

    /// <inheritdoc />
    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!_updating) base.OnPropertyChanged(e);
    }

    private void Write(DownloadJob job, DownloadProgress? progress, bool hasChildren, bool expanded, int depth, bool canWishlist, bool hasRetryableTracks)
    {
        Job = job;
        Depth = depth;
        IsExpandable = hasChildren;
        IsExpanded = hasChildren && expanded;
        Status = job is { State: DownloadState.Imported, OtherRecording: true } ? PocketMusic.Resources.Strings.DownloadVerificationMismatch : DownloadTexts.Status(job, progress);
        if (job.CoverMissing)
            Status += " · " + PocketMusic.Resources.Strings.DownloadCoverMissing;
        SourceLine = DownloadTexts.SourceLine(job);
        var downloading = job.State == DownloadState.Downloading;
        if (progress is { Total: > 0 } parent)
        {
            ShowProgress = job.State is not (DownloadState.Imported or DownloadState.Cancelled);
            IsIndeterminate = false;
            Progress = parent.Imported / (double)parent.Total;
            Percent = "";
            Transfer = DownloadTexts.Transfer(parent.BytesDone, parent.BytesTotal, null);
        }
        else
        {
            ShowProgress = downloading || job.State is DownloadState.Resolving or DownloadState.Verifying or DownloadState.Publishing;
            IsIndeterminate = !downloading || job.BytesTotal is not > 0;
            Progress = job.BytesTotal is > 0 ? Math.Clamp(job.BytesDone / (double)job.BytesTotal.Value, 0, 1) : 0;
            Percent = downloading ? DownloadTexts.Percent(job.BytesDone, job.BytesTotal) : "";
            Transfer = downloading || job.BytesDone > 0 ? DownloadTexts.Transfer(job.BytesDone, job.BytesTotal, job.Speed) : "";
        }

        var actions = DownloadActions.For(job, DownloadCandidates.Read(job.CandidatesJson).Count > 1, hasRetryableTracks,
            progress is { Imported: > 0 } result && result.Imported < result.Total).ToList();
        if (!canWishlist)
        {
            actions.Remove(DownloadAction.AddToWishlist);
        }

        // The summary of a finished discography offers the subscription to its artist.
        if (_owner.OffersFollow(job))
        {
            actions.Insert(0, DownloadAction.Follow);
        }

        if (!actions.SequenceEqual(Actions)) Actions = actions;
        AccessibleName = DownloadTexts.RowName(job, progress);
        if (job.CoverMissing)
            AccessibleName += ". " + PocketMusic.Resources.Strings.DownloadCoverMissing;
    }
}
