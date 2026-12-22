using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Imports;

/// <summary>
/// Which part of the import screen is on top.
/// </summary>
public enum HistoryImportPhase
{
    /// <summary>
    /// The supported formats, past imports and «Выбрать файл».
    /// </summary>
    Intro,

    /// <summary>
    /// A file is being read. «Отменить» stops it and writes nothing.
    /// </summary>
    Parsing,

    /// <summary>
    /// The owner confirmed and the write has started. Review answers and «Отмена» no longer apply.
    /// </summary>
    Applying,

    /// <summary>
    /// The file was not an export, or the archive was refused.
    /// </summary>
    Error,

    /// <summary>
    /// A CSV whose headers were not recognised.
    /// </summary>
    Columns,

    /// <summary>
    /// The counts, the switches and «Проверьте».
    /// </summary>
    Preview,

    /// <summary>
    /// What was written, and «Найти и скачать недостающее».
    /// </summary>
    Result,
}

/// <summary>
/// One row of «Проверьте».
/// </summary>
/// <param name="Key">
/// The pair identity.
/// </param>
/// <param name="ExportLabel">
/// The pair as the export wrote it.
/// </param>
/// <param name="Candidate">
/// The collection track it might be.
/// </param>
public sealed record HistoryReviewRow(string Key, string ExportLabel, string Candidate, string Album = "", long? DurationMs = null)
{
    /// <summary>
    /// The words TalkBack reads for the row.
    /// </summary>
    public string AccessibleName => HistoryImportTexts.InExport(ExportLabel) + ". " + HistoryImportTexts.InCollection(Candidate, Album, DurationMs);

    /// <inheritdoc />
    public override string ToString() => AccessibleName;
}

/// <summary>
/// The import screen: pick a file, read it off the network, preview, then write in one transaction.
/// </summary>
public sealed partial class HistoryImportViewModel : ObservableObject, IDismissOnReturn
{
    private readonly HistoryImportService _service;
    private readonly ILogger<HistoryImportViewModel> _logger;
    private readonly WishlistDownloads? _downloads;
    private readonly IHistoryFilePicker? _picker;
    private readonly TaskCompletionSource _initialPastRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _parse;
    private ParsedExport? _export;
    private ImportPlan? _plan;
    private string? _path;
    private string? _displayName;
    private string? _cachedExport;
    private long _appliedId;
    private long _deleteId;
    private int _operation;

    private int _pastGeneration;

    /// <summary>
    /// A test holds the first past-import read here so a newer read can finish first.
    /// </summary>
    internal static Task? RefreshPastBarrier;
    private bool _applying;

    [ObservableProperty]
    private HistoryImportPhase _phase = HistoryImportPhase.Intro;

    [ObservableProperty]
    private string _progressText = "";

    [ObservableProperty]
    private string _message = "";

    [ObservableProperty]
    private string _summary = "";

    [ObservableProperty]
    private string _unrecognized = "";

    [ObservableProperty]
    private bool _showHtmlNotice;

    [ObservableProperty]
    private bool _hearts = true;

    [ObservableProperty]
    private bool _toWishlist = true;

    [ObservableProperty]
    private bool _showInterrupted;

    [ObservableProperty]
    private bool _confirmingDelete;

    [ObservableProperty]
    private string _findLabel = "";

    [ObservableProperty]
    private string _searchNote = "";

    [ObservableProperty]
    private string _deleteDetail = HistoryImportTexts.DeleteQuestion;

    [ObservableProperty]
    private IReadOnlyList<HistoryReviewRow> _reviews = [];

    [ObservableProperty]
    private IReadOnlyList<PastImport> _past = [];

    [ObservableProperty]
    private IReadOnlyList<string> _headers = [];

    [ObservableProperty]
    private string _sample = "";

    [ObservableProperty]
    private int _artistColumn;

    [ObservableProperty]
    private int _titleColumn = 1;

    [ObservableProperty]
    private int _whenColumn = -1;

    /// <summary>
    /// Creates the screen.
    /// </summary>
    /// <param name="service">
    /// Reading, matching and writing. It does not open the network.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="picker">
    /// The system document picker.
    /// </param>
    /// <param name="downloads">
    /// Runs explicit copy searches on the shared wishlist.
    /// </param>
    public HistoryImportViewModel(HistoryImportService service, ILogger<HistoryImportViewModel>? logger = null, IHistoryFilePicker? picker = null,
        WishlistDownloads? downloads = null)
    {
        _service = service;
        _logger = logger ?? NullLogger<HistoryImportViewModel>.Instance;
        _picker = picker;
        _downloads = downloads;
        InitialPastRefresh = RefreshPastAsync(_initialPastRead);
    }

    internal bool IsVkArchive => _export?.Problem == ExportProblem.VkNoHistory;

    internal Task InitialPastRefresh { get; }

    /// <summary>
    /// Whether «Импортировать» is shown. An empty export and an already-imported file do not offer it.
    /// </summary>
    public bool CanImport => Phase == HistoryImportPhase.Preview && _plan is { } plan && !plan.Numbers().Empty && !plan.FileAlreadyImported;

    /// <inheritdoc />
    public bool DismissOnReturn => Phase == HistoryImportPhase.Result;

    /// <inheritdoc />
    public void Dismiss()
    {
        if (Phase == HistoryImportPhase.Applying)
        {
            return;
        }

        _operation++;
        ReleaseCachedExport();
        _parse?.Cancel();
        _plan = null;
        _export = null;
        _applying = false;
        UiThread.Run(() =>
        {
            Phase = HistoryImportPhase.Intro;
            Summary = "";
            Reviews = [];
            FindLabel = "";
            SearchNote = "";
            Message = "";
            ConfirmingDelete = false;
            OnPropertyChanged(nameof(CanImport));
            OnPropertyChanged(nameof(DismissOnReturn));
        });
    }

    /// <summary>
    /// How many network clients the import has asked for. Stays zero.
    /// </summary>
    public int NetworkCreations => _service.NetworkCreations;

    /// <summary>
    /// The apply that just finished, for the result and for «Удалить импортированное».
    /// </summary>
    public long AppliedId => _appliedId;

    /// <summary>
    /// «Выбрать файл».
    /// </summary>
    /// <returns>
    /// A task that completes when the file has been read, or when the owner cancelled the picker.
    /// </returns>
    [RelayCommand]
    public async Task PickAsync()
    {
        try
        {
            var operation = _operation;
            if (_picker is null || await _picker.PickAsync() is not { } file)
                return;
            if (operation == _operation)
                await OpenFileAsync(file.Path, file.DeleteAfterRead, file.DisplayName).ConfigureAwait(false);
            else if (file.DeleteAfterRead)
                TryDelete(file.Path);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            _logger.LogWarning(ex, "The selected history export could not be opened.");
            UiThread.Run(() =>
            {
                Phase = HistoryImportPhase.Error;
                Message = HistoryImportTexts.ReadFailed;
            });
        }
    }

    /// <summary>
    /// Reads a file on a background thread and shows the preview, the column sheet or an error. Nothing is written.
    /// </summary>
    /// <param name="path">
    /// The file.
    /// </param>
    /// <param name="deleteAfterRead">
    /// Deletes the cache copy when the read ends, including when it is cancelled or refused.
    /// </param>
    /// <returns>
    /// A task that completes when the screen has moved on.
    /// </returns>
    public async Task OpenFileAsync(string path, bool deleteAfterRead = false, string? displayName = null)
    {
        _parse?.Cancel();
        ReleaseCachedExport();
        _parse = new CancellationTokenSource();
        var token = _parse.Token;
        var operation = ++_operation;
        _path = path;
        _displayName = displayName;
        if (deleteAfterRead)
            _cachedExport = path;
        var keepForColumns = false;
        long parseId = 0;
        try
        {
            parseId = await _service.BeginParseAsync(token).ConfigureAwait(false);
            Show(operation, () =>
            {
                Phase = HistoryImportPhase.Parsing;
                ProgressText = HistoryImportTexts.Reading;
                Message = "";
                OnPropertyChanged(nameof(CanImport));
            });
            var progress = new Progress<ParseProgress>(update => Show(operation, () => ProgressText = HistoryImportTexts.Progress(update.Done, update.EstimatedTotal)));
            var export = await Task.Run(async () =>
            {
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                return await _service.ReadAsync(path, null, progress, token, displayName).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
            if (token.IsCancellationRequested || operation != _operation)
            {
                throw new OperationCanceledException(token);
            }

            await _service.AbandonParseAsync(parseId, token).ConfigureAwait(false);
            await ShowAsync(export, token, operation).ConfigureAwait(false);
            keepForColumns = export.NeedsColumnChoice;
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("History import parse was cancelled.");
            if (parseId != 0)
                await _service.AbandonParseAsync(parseId).ConfigureAwait(false);
            Show(operation, () => Phase = HistoryImportPhase.Intro);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "History import could not be read.");
            if (parseId != 0)
                await _service.AbandonParseAsync(parseId).ConfigureAwait(false);
            Show(operation, () =>
            {
                Phase = HistoryImportPhase.Error;
                Message = HistoryImportTexts.ReadFailed;
                OnPropertyChanged(nameof(CanImport));
            });
        }
        finally
        {
            if (deleteAfterRead && (!keepForColumns || token.IsCancellationRequested))
            {
                Interlocked.CompareExchange(ref _cachedExport, null, path);
                TryDelete(path);
            }
            // Finish the initial database reads before the opened file's work is considered complete.
            await _initialPastRead.Task.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// «Отменить» during a parse.
    /// </summary>
    [RelayCommand]
    public void CancelParse()
    {
        if (_applying || Phase == HistoryImportPhase.Applying)
        {
            return;
        }

        // The reading that runs deletes the copy of the file itself, once it has let go of it; what it still has to say no longer counts.
        _operation++;
        _parse?.Cancel();
        Phase = HistoryImportPhase.Intro;
    }

    // Changes the page for a reading, unless it was cancelled or another one began since.
    private void Show(int operation, Action change) => UiThread.Run(() =>
    {
        if (operation == _operation)
            change();
    });

    /// <summary>
    /// Leaves the preview without writing.
    /// </summary>
    [RelayCommand]
    public void CancelPreview()
    {
        if (_applying || Phase == HistoryImportPhase.Applying)
        {
            return;
        }

        _operation++;
        ReleaseCachedExport();
        _plan = null;
        Phase = HistoryImportPhase.Intro;
        OnPropertyChanged(nameof(CanImport));
    }

    /// <summary>
    /// Reads the CSV again with the columns the owner picked.
    /// </summary>
    /// <returns>
    /// A task that completes when the preview is shown.
    /// </returns>
    [RelayCommand]
    public async Task ApplyColumnsAsync()
    {
        if (_path is null)
        {
            return;
        }

        var choice = new CsvColumnChoice(ArtistColumn, TitleColumn, null, WhenColumn < 0 ? null : WhenColumn);
        _parse?.Cancel();
        _parse = new CancellationTokenSource();
        var token = _parse.Token;
        var operation = ++_operation;
        var path = _path;
        var displayName = _displayName;
        Show(operation, () =>
        {
            Phase = HistoryImportPhase.Parsing;
            ProgressText = HistoryImportTexts.Reading;
        });
        try
        {
            var export = await Task.Run(() => _service.ReadAsync(path, choice, null, token, displayName), token).ConfigureAwait(false);
            await ShowAsync(export, token, operation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Show(operation, () => Phase = HistoryImportPhase.Intro);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The history export could not be read with the chosen columns.");
            Show(operation, () =>
            {
                Phase = HistoryImportPhase.Error;
                Message = HistoryImportTexts.ReadFailed;
                OnPropertyChanged(nameof(CanImport));
            });
        }
        finally
        {
            if (Interlocked.CompareExchange(ref _cachedExport, null, path) == path)
                TryDelete(path);
        }
    }

    /// <summary>
    /// «Это он» or «Не он».
    /// </summary>
    /// <param name="key">
    /// The pair.
    /// </param>
    /// <param name="accept">
    /// <see langword="true"/> for «Это он».
    /// </param>
    public void Answer(string key, bool accept)
    {
        _plan?.Find(key)?.Answer = accept;
        PublishPlan();
    }

    /// <summary>
    /// «Импортировать». One transaction; a fault rolls it back and shows «Импорт прерван».
    /// </summary>
    /// <returns>
    /// A task that completes when the result or the interrupted banner is shown.
    /// </returns>
    [RelayCommand]
    public async Task ImportAsync()
    {
        if (_applying || _plan is null || !CanImport)
        {
            return;
        }

        _applying = true;
        var frozen = _plan.Freeze();
        UiThread.Run(() =>
        {
            Phase = HistoryImportPhase.Applying;
            OnPropertyChanged(nameof(CanImport));
        });
        ApplyResult result;
        try
        {
            result = await Task.Run(() => _service.ApplyAsync(frozen, new ImportSwitches(Hearts, ToWishlist))).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Not even the record of the import could be written, for example on a full disk.
            _logger.LogError(exception, "The history import could not be written.");
            result = new ApplyResult(0, false, true);
        }
        _applying = false;
        if (result.Interrupted)
        {
            UiThread.Run(() =>
            {
                ShowInterrupted = true;
                Phase = HistoryImportPhase.Intro;
                Message = HistoryImportTexts.Interrupted;
                OnPropertyChanged(nameof(CanImport));
            });
            return;
        }

        _appliedId = result.Id;
        var numbers = frozen.Numbers();
        var resultText = HistoryImportTexts.Result(result.Playlists, result.Hearts, result.Listens, result.Wishlist, result.Unmatched, numbers.AlreadyPlaylists, numbers.AlreadyListens);
        UiThread.Run(() =>
        {
            Summary = resultText;
            FindLabel = result.Wishlist > 0 ? HistoryImportTexts.FindMissing(result.Wishlist) : "";
            SearchNote = "";
            Reviews = [];
            Phase = HistoryImportPhase.Result;
            OnPropertyChanged(nameof(CanImport));
            OnPropertyChanged(nameof(DismissOnReturn));
        });
        await RefreshPastAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// «Найти и скачать недостающее». Searches the wishes associated with this import.
    /// </summary>
    /// <returns>
    /// A task that completes when the searches finish.
    /// </returns>
    [RelayCommand]
    public async Task FindMissingAsync()
    {
        if (_downloads is null || _appliedId == 0)
            return;
        var id = _appliedId;
        UiThread.Run(() => SearchNote = HistoryImportTexts.SearchingCopy);
        string note;
        try
        {
            await _downloads.FindImportAsync(id).ConfigureAwait(false);
            note = HistoryImportTexts.SearchResults;
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            _logger.LogWarning(ex, "Copy search for history import {ImportId} failed.", id);
            note = HistoryImportTexts.SearchFailed;
        }
        UiThread.Run(() =>
        {
            if (_appliedId == id)
                SearchNote = note;
        });
    }

    /// <summary>
    /// Asks before deleting.
    /// </summary>
    [RelayCommand]
    public void AskDelete()
    {
        AskDelete(_appliedId);
    }

    /// <summary>
    /// Asks before deleting one past import. The confirmation stays bound to this id.
    /// </summary>
    /// <param name="id">
    /// The import.
    /// </param>
    public void AskDelete(long id)
    {
        if (id == 0)
        {
            return;
        }

        _deleteId = id;
        var row = Past.FirstOrDefault(import => import.Id == id);
        DeleteDetail = HistoryImportTexts.DeleteDetail(row);
        ConfirmingDelete = true;
    }

    /// <summary>
    /// «Удалить импортированное» after the confirmation. Tracks in the library stay.
    /// </summary>
    /// <returns>
    /// A task that completes when the rows are gone.
    /// </returns>
    [RelayCommand]
    public async Task ConfirmDeleteAsync()
    {
        ConfirmingDelete = false;
        var id = _deleteId != 0 ? _deleteId : _appliedId;
        _deleteId = 0;
        if (id == 0)
        {
            return;
        }

        try
        {
            await _service.DeleteAsync(id).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, $"History import {id} could not be deleted.");
            ShowActionFailed();
            return;
        }

        if (_appliedId == id)
        {
            _appliedId = 0;
        }
        await RefreshPastAsync().ConfigureAwait(false);
        UiThread.Run(() => Phase = HistoryImportPhase.Intro);
    }

    /// <summary>
    /// «Начать снова» after an interrupted import.
    /// </summary>
    /// <returns>
    /// A task that completes when the banner is gone.
    /// </returns>
    [RelayCommand]
    public async Task DismissInterruptedAsync()
    {
        try
        {
            await _service.DismissInterruptedAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The interrupted history import could not be dismissed.");
            ShowActionFailed();
            return;
        }

        UiThread.Run(() =>
        {
            ShowInterrupted = false;
            Message = "";
            Phase = HistoryImportPhase.Intro;
        });
    }

    private void ShowActionFailed() => UiThread.Run(() =>
    {
        Message = Resources.Strings.LibActionFailed;
        Phase = HistoryImportPhase.Intro;
        OnPropertyChanged(nameof(CanImport));
    });

    private async Task ShowAsync(ParsedExport export, CancellationToken cancellationToken, int operation)
    {
        if (cancellationToken.IsCancellationRequested || operation != _operation)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        _export = export;
        if (export.Problem is ExportProblem.Unrecognized or ExportProblem.VkNoHistory)
        {
            Show(operation, () =>
            {
                Phase = HistoryImportPhase.Error;
                Message = IsVkArchive ? AccountTransferTexts.VkNoHistory : HistoryImportTexts.Unrecognized;
                OnPropertyChanged(nameof(CanImport));
            });
            return;
        }

        if (export.Problem is ExportProblem.Unsafe or ExportProblem.Corrupt)
        {
            Show(operation, () =>
            {
                Phase = HistoryImportPhase.Error;
                Message = HistoryImportTexts.UnsafeArchive;
                OnPropertyChanged(nameof(CanImport));
            });
            return;
        }

        if (export.NeedsColumnChoice)
        {
            Show(operation, () =>
            {
                Headers = export.Headers;
                Sample = string.Join("\n", export.SampleRows.Select(row => string.Join(" · ", row)));
                Phase = HistoryImportPhase.Columns;
                OnPropertyChanged(nameof(CanImport));
            });
            return;
        }

        var plan = await _service.PlanAsync(export, cancellationToken).ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested || operation != _operation)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        _plan = plan;
        Show(operation, PublishPlan);
    }

    private void PublishPlan()
    {
        if (_plan is null)
        {
            return;
        }

        var numbers = _plan.Numbers();
        Summary = HistoryImportTexts.Summary(numbers);
        Unrecognized = numbers.Unrecognized > 0 ? HistoryImportTexts.UnrecognizedLines(numbers.Unrecognized) : "";
        ShowHtmlNotice = _export?.HtmlHistory == true;
        Reviews = numbers.EverythingAlready
            ? []
            : _plan.Pairs
                .Where(pair => pair.Shown == MatchBand.Review)
                .Select(pair => new HistoryReviewRow(pair.Key, pair.Artist + " · " + pair.Title, pair.Candidate, pair.CollectionAlbum ?? "", pair.DurationMs))
                .ToList();
        Phase = HistoryImportPhase.Preview;
        OnPropertyChanged(nameof(CanImport));
    }

    private async Task RefreshPastAsync(TaskCompletionSource? readComplete = null)
    {
        var generation = ++_pastGeneration;
        try
        {
            IReadOnlyList<PastImport> past;
            bool interrupted;
            try
            {
                past = await _service.ListPastAsync().ConfigureAwait(false);
                interrupted = await _service.HasInterruptedAsync().ConfigureAwait(false);
            }
            finally { readComplete?.TrySetResult(); }
            if (RefreshPastBarrier is { } barrier)
            {
                RefreshPastBarrier = null;
                await barrier.ConfigureAwait(false);
            }

            if (generation != _pastGeneration)
            {
                return;
            }

            UiThread.Run(() =>
            {
                if (generation != _pastGeneration)
                {
                    return;
                }

                Past = past;
                ShowInterrupted = interrupted;
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "Past history imports could not be read.");
        }
    }

    private void ReleaseCachedExport()
    {
        if (Interlocked.Exchange(ref _cachedExport, null) is { } path)
            TryDelete(path);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
