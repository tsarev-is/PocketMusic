using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Library.Ui;
using PocketMusic.DesignSystem;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Health;

/// <summary>
/// The services that fix what the report finds; each may be missing in a build that does not have it.
/// </summary>
/// <param name="Dismissals">
/// «Не показывать» and «Это разные треки».
/// </param>
/// <param name="Merger">
/// The merge of a group of duplicates.
/// </param>
/// <param name="Fixes">
/// «Распознать», «В корзину», «Проверить снова».
/// </param>
/// <param name="Batch">
/// «Найти обложки» and «Найти тексты».
/// </param>
/// <param name="Enrichment">
/// The MusicBrainz enrichment, whose outcomes («Не удалось распознать», «Нужна проверка») reach the open list.
/// </param>
/// <param name="LegacyTags">
/// «Исправить теги» of «Теги в старой кодировке».
/// </param>
/// <param name="Tidy">
/// «Исправить», «Оставить как есть» and «Вернуть как было» of untidy names.
/// </param>
/// <param name="TidyCovers">
/// «Вернуть как было» of a replaced cover.
/// </param>
/// <param name="Albums">
/// The choice of an edition for scattered tracks and «Вернуть как было» of a gathered album.
/// </param>
public sealed record HealthServices(HealthDismissals Dismissals, DuplicateMerger Merger, HealthFixes? Fixes = null, HealthBatch? Batch = null,
    PocketMusic.Core.Metadata.Enrichment.ITrackEnrichment? Enrichment = null, LegacyTagsFix? LegacyTags = null, TidyFixes? Tidy = null,
    TidyCovers? TidyCovers = null, AlbumRegroups? Albums = null);

/// <summary>
/// The list of one category with its actions. Every destructive action is undone from the snackbar.
/// </summary>
public sealed partial class HealthCategoryViewModel(HealthQueries queries, HealthServices services, LibraryEvents library, HealthSignals signals,
    IHealthNavigation navigation, SnackbarQueue messages, TimeProvider clock, ILogger<HealthCategoryViewModel> logger) : ObservableObject
{
    private readonly SettingsRefreshDelay _refresh = new(clock);

    // «Проверить снова» of «Повреждённые файлы»: the row stays with «Проверяется» until the check has an outcome; a file of the library
    // while its analysis waits, a file the scanner could not read while the scan of its folder runs.
    private readonly Dictionary<string, (HealthItem Item, Task? Scan)> _rechecking = [];
    private int _busy;
    private int _request;
    private bool _observing;

    /// <summary>
    /// The category of the list.
    /// </summary>
    public HealthCategory Category { get; set; }

    /// <summary>
    /// The rows (every category but the duplicates).
    /// </summary>
    public IReadOnlyList<HealthItem> Items { get; private set; } = [];

    /// <summary>
    /// The groups of «Возможные дубликаты».
    /// </summary>
    public IReadOnlyList<DuplicateGroup> Groups { get; private set; } = [];

    /// <summary>
    /// Whether the list was read at least once.
    /// </summary>
    public bool Loaded { get; private set; }

    /// <summary>
    /// Whether the first reading failed: there is no list to keep, so the page offers to read again.
    /// </summary>
    public bool Failed { get; private set; }

    /// <summary>
    /// Replaces the reading of the rows (tests of a failure).
    /// </summary>
    internal Func<Task<IReadOnlyList<HealthItem>>>? ReadOverride { get; set; }

    /// <summary>
    /// The progress of the batch of the category, when one runs.
    /// </summary>
    public HealthBatchProgress? Batch { get; private set; }

    /// <summary>
    /// How far «Исправить теги» is, while it runs.
    /// </summary>
    public (int Done, int Total)? TagsFix { get; private set; }

    /// <summary>
    /// How far «Исправить все» of «Неаккуратные названия» is, while it runs.
    /// </summary>
    public (int Done, int Total)? NamesFix { get; private set; }

    /// <summary>
    /// Whether an album is being gathered from its scattered tracks.
    /// </summary>
    public bool Gathering { get; private set; }

    /// <summary>
    /// «Нет текста»: tracks whose lyrics were never looked for; with no row yet the list says so instead of «В порядке».
    /// </summary>
    public int UncheckedLyrics { get; private set; }

    /// <summary>
    /// Whether «Найти обложки» can search; otherwise the list says «Поиск обложек выключен в настройках».
    /// </summary>
    public bool CoversEnabled => services.Batch?.CoversEnabled == true;

    /// <summary>
    /// Whether «Найти тексты» can search; otherwise the list says «Поиск текстов выключен в настройках».
    /// </summary>
    public bool LyricsEnabled => services.Batch is not { LyricsEnabled: false };

    /// <summary>
    /// The snackbar queue of the screen.
    /// </summary>
    internal SnackbarQueue Messages => messages;

    /// <summary>
    /// Starts following the library and reads the list.
    /// </summary>
    public void StartObserving()
    {
        if (_observing)
        {
            return;
        }

        _observing = true;
        library.Changed += LibraryChanged;
        library.AnalysisChanged += AnalysisChanged;
        signals.Changed += SignalsChanged;
        library.UnsupportedChanged += SignalsChanged;
        if (services.Enrichment is { } enrichment)
        {
            enrichment.Changed += EnrichmentChanged;
        }

        if (services.Batch is { } batch)
        {
            batch.Finished += BatchFinished;

            // The owner may come back from the settings, where the search was switched on again: a batch left half-way goes on.
            batch.Resume();
        }

        _ = LoadAsync();
    }

    /// <summary>
    /// Stops following the library.
    /// </summary>
    public void StopObserving()
    {
        _observing = false;
        library.Changed -= LibraryChanged;
        library.AnalysisChanged -= AnalysisChanged;
        signals.Changed -= SignalsChanged;
        library.UnsupportedChanged -= SignalsChanged;
        if (services.Enrichment is { } enrichment)
        {
            enrichment.Changed -= EnrichmentChanged;
        }

        if (services.Batch is { } batch)
        {
            batch.Finished -= BatchFinished;
        }

        _refresh.Cancel();
    }

    /// <summary>
    /// Reads the list.
    /// </summary>
    /// <returns>
    /// A task that completes when the list is read.
    /// </returns>
    public Task LoadAsync() => RunAsync(async () =>
    {
        _refresh.Cancel();
        var request = ++_request;
        try
        {
            await ReadAsync(request);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !Loaded)
        {
            // A message would go away and leave an empty page.
            logger.LogWarning(exception, "A list of the library health report could not be read.");
            if (request == _request)
            {
                Failed = true;
                OnPropertyChanged(string.Empty);
            }
        }
    });

    private async Task ReadAsync(int request)
    {
        IReadOnlyList<HealthItem> items = [];
        IReadOnlyList<DuplicateGroup> groups = [];
        if (Category == HealthCategory.Duplicates)
        {
            groups = await queries.ReadDuplicatesAsync();
        }
        else
        {
            items = await (ReadOverride?.Invoke() ?? queries.ReadItemsAsync(Category));
            if (Category == HealthCategory.Broken)
            {
                items = await WithRecheckingAsync(items);
            }
        }

        var kind = BatchKind;
        var progress = kind is { } batch && services.Batch is { } batches ? await batches.ProgressAsync(batch) : null;
        var notLooked = Category == HealthCategory.NoLyrics ? await queries.CountUncheckedLyricsAsync() : 0;
        if (request != _request)
        {
            return;
        }

        UncheckedLyrics = notLooked;
        Items = items;
        Groups = groups;
        Batch = progress is { Finished: false } ? progress : null;
        Loaded = true;
        Failed = false;
        OnPropertyChanged(string.Empty);
    }

    /// <summary>
    /// «Изменить теги».
    /// </summary>
    /// <param name="item">
    /// The track.
    /// </param>
    public void EditTags(HealthItem item)
    {
        if (item.TrackId is { } track)
        {
            navigation.Open(new TrackTagsRef(track));
        }
    }

    /// <summary>
    /// The touch of a row of «Без тегов» that waits for a choice: «Подробнее о треке» with the candidates.
    /// </summary>
    /// <param name="item">
    /// The track.
    /// </param>
    public void OpenDetails(HealthItem item)
    {
        if (item.TrackId is { } track)
        {
            navigation.OpenTrackDetails(track);
        }
    }

    /// <summary>
    /// «Распознать».
    /// </summary>
    /// <param name="item">
    /// The track.
    /// </param>
    /// <returns>
    /// A task that completes when the track is queued.
    /// </returns>
    public Task RecognizeAsync(HealthItem item) => RunAsync(async () =>
    {
        if (item.TrackId is not { } track || services.Fixes is not { } fixes)
        {
            return;
        }

        var result = await fixes.RecognizeAsync(track);
        messages.Show(result switch
        {
            RecognizeResult.Offline => new SnackbarMessage(HealthTexts.RecognizeOffline),
            RecognizeResult.Disabled => new SnackbarMessage(HealthTexts.NotRecognized, ActionLabel: HealthTexts.EditTags, Action: () => EditTags(item)),
            _ => new SnackbarMessage(HealthTexts.Recognizing),
        });
    });

    /// <summary>
    /// «Найти обложки» for the whole category.
    /// </summary>
    /// <returns>
    /// A task that completes when the batch is saved.
    /// </returns>
    public Task FindCoversAsync() => StartBatchAsync(HealthBatchKind.Covers, Items.Where(item => item.ReleaseId is not null).Select(item => item.ReleaseId!.Value));

    /// <summary>
    /// «Повторить» of one album whose cover search met an unavailable service.
    /// </summary>
    /// <param name="item">
    /// The album.
    /// </param>
    /// <returns>
    /// A task that completes when the album is queued again.
    /// </returns>
    public Task RetryCoverAsync(HealthItem item) =>
        StartBatchAsync(HealthBatchKind.Covers, item.ReleaseId is { } release ? [release] : []);

    /// <summary>
    /// «Найти тексты»: the tracks never looked up and those LRCLIB did not have, also when the list shows none of them yet.
    /// </summary>
    /// <param name="tracks">
    /// The tracks; by default every track without checked lyrics.
    /// </param>
    /// <returns>
    /// A task that completes when the batch is saved.
    /// </returns>
    public async Task FindLyricsAsync(IReadOnlyList<long>? tracks = null)
    {
        Interlocked.Increment(ref _busy);
        try
        {
            await FindLyricsCoreAsync(tracks);
        }
        finally
        {
            Interlocked.Decrement(ref _busy);
        }
    }

    /// <summary>
    /// Whether nothing is in flight: no change of the library waits to be taken, no read or action runs and no read waits for a burst
    /// of changes to settle.
    /// </summary>
    internal bool Idle => Volatile.Read(ref _busy) == 0 && !_refresh.Pending;

    private async Task FindLyricsCoreAsync(IReadOnlyList<long>? tracks)
    {
        IReadOnlyList<long> subjects;
        try
        {
            subjects = tracks ?? await queries.ReadLyricsSubjectsAsync();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "The tracks for Find lyrics could not be read.");
            messages.Show(new SnackbarMessage(HealthTexts.Failed));
            return;
        }

        await StartBatchAsync(HealthBatchKind.Lyrics, subjects);
    }

    /// <summary>
    /// «Включить» of the search for covers or lyrics that is switched off.
    /// </summary>
    public void EnableSearch() => navigation.OpenServices();

    /// <summary>
    /// «Выбрать обложку» of one album: its page, where the owner picks a picture.
    /// </summary>
    /// <param name="item">
    /// The album.
    /// </param>
    public void ChooseCover(HealthItem item)
    {
        if (item.ReleaseId is { } release)
        {
            navigation.Open(new AlbumTagsRef(release));
        }
    }

    /// <summary>
    /// «Найти копию лучше».
    /// </summary>
    /// <param name="item">
    /// The track.
    /// </param>
    public void FindBetterCopy(HealthItem item)
    {
        if (item.TrackId is { } track)
        {
            navigation.FindBetterCopy(track);
        }
    }

    /// <summary>
    /// «В корзину» of a broken file, with «Перемещено в корзину · Отменить».
    /// </summary>
    /// <param name="item">
    /// The track.
    /// </param>
    /// <returns>
    /// A task that completes when the track is in the trash.
    /// </returns>
    public Task TrashAsync(HealthItem item) => RunAsync(async () =>
    {
        if (item.TrackId is not { } track || services.Fixes is not { } fixes)
        {
            return;
        }

        var undo = await fixes.TrashAsync([track]);
        messages.Show(new SnackbarMessage(HealthTexts.MovedToTrash, new UndoAction(undo, this)));
        await LoadAsync();
    });

    /// <summary>
    /// «Проверить снова».
    /// </summary>
    /// <param name="item">
    /// The file.
    /// </param>
    /// <returns>
    /// A task that completes when the file is queued.
    /// </returns>
    public Task CheckAgainAsync(HealthItem item) => RunAsync(async () =>
    {
        if (services.Fixes is not { } fixes)
        {
            return;
        }

        if (item.FileId is { } file)
        {
            await fixes.CheckAgainAsync(file);
            _rechecking[KeyOf(item)] = (item, null);
        }
        else if (item.Path is { } path)
        {
            // A file the scanner could not read: the scanner reads its folder again; the row stays until the scan is over.
            var scan = fixes.RescanAsync(path);
            _rechecking[KeyOf(item)] = (item, scan);
            _ = ScanOverAsync(scan);
        }
        else
        {
            return;
        }

        messages.Show(new SnackbarMessage(HealthTexts.CheckQueued));
        await LoadAsync();
    });

    /// <summary>
    /// «В корзину» of a file the scanner could not read: it has no track, the file itself leaves the collection, with «Отменить».
    /// </summary>
    /// <param name="item">
    /// The file.
    /// </param>
    /// <returns>
    /// A task that completes when the file is in the trash.
    /// </returns>
    public Task TrashFileAsync(HealthItem item) => RunAsync(async () =>
    {
        if (item.Path is not { } path || services.Fixes is not { } fixes)
        {
            return;
        }

        var undo = await fixes.TrashFileAsync(path);
        messages.Show(undo is null ? new SnackbarMessage(HealthTexts.Failed) : new SnackbarMessage(HealthTexts.MovedToTrash, new UndoAction(undo, this)));
        await LoadAsync();
    });

    /// <summary>
    /// «Не показывать для этого файла» and «Не показывать», with «Скрыто из отчёта · Отменить».
    /// </summary>
    /// <param name="item">
    /// The row.
    /// </param>
    /// <returns>
    /// A task that completes when the row is hidden.
    /// </returns>
    public Task HideAsync(HealthItem item) => RunAsync(async () =>
    {
        var (kind, key) = item.Category == HealthCategory.Unsupported
            ? (DismissalKind.Unsupported, item.Path)
            : (DismissalKind.Upscale, HealthQueries.UpscaleKey(item));
        if (key is null)
        {
            return;
        }

        var undo = await services.Dismissals.HideAsync(kind, [key]);
        messages.Show(new SnackbarMessage(HealthTexts.HiddenFromReport, new UndoAction(undo, this)));
        await LoadAsync();
    });

    /// <summary>
    /// «Исправить теги»: the tags of the files are written in Unicode, «Отменить» gives the old bytes back.
    /// </summary>
    /// <param name="items">
    /// The rows; the whole list when <see langword="null"/>.
    /// </param>
    /// <returns>
    /// A task that completes when the files are written.
    /// </returns>
    public Task FixTagsAsync(IReadOnlyList<HealthItem>? items = null) => RunAsync(async () =>
    {
        if (services.LegacyTags is not { } fix)
        {
            return;
        }

        var files = (items ?? Items).Where(item => item.FileId is not null).Select(item => item.FileId!.Value).Distinct().ToList();
        if (files.Count == 0 || TagsFix is not null)
        {
            // A second press while the files are written would only queue them again.
            return;
        }

        // A list of hundreds of files takes minutes on a phone: the button gives way to how far the files are.
        SetTagsFix((0, files.Count));
        LegacyTagsResult result;
        try
        {
            result = await fix.FixAsync(files, progress: new Progress<int>(done => SetTagsFix(TagsFix is null ? null : (done, files.Count))));
        }
        finally
        {
            SetTagsFix(null);
        }

        // A file that could not be read after the write may carry the new tags: «Отменить» is offered for it as well.
        messages.Show(result.Fixed + result.Unsettled > 0
            ? new SnackbarMessage(HealthTexts.TagsFixed(result.Fixed, result.Failed), new UndoAction(result.Undo, this))
            : new SnackbarMessage(HealthTexts.TagsFixed(0, result.Failed)));
        await LoadAsync();
    });

    /// <summary>
    /// «Исправить» and «Исправить все» of «Неаккуратные названия»: the names the rows offer, «Отменить» puts back the tags of before.
    /// </summary>
    /// <param name="items">
    /// The rows; the whole list when <see langword="null"/>.
    /// </param>
    /// <returns>
    /// A task that completes when the names are fixed.
    /// </returns>
    public Task FixNamesAsync(IReadOnlyList<HealthItem>? items = null) => RunAsync(async () =>
    {
        if (services.Tidy is not { } tidy)
        {
            return;
        }

        var files = (items ?? Items).Where(item => item.FileId is not null).Select(item => item.FileId!.Value).Distinct().ToList();
        if (files.Count == 0 || NamesFix is not null)
        {
            return;
        }

        SetNamesFix((0, files.Count));
        TidyFixResult result;
        try
        {
            result = await tidy.FixAsync(files, progress: new Progress<int>(done => SetNamesFix(NamesFix is null ? null : (done, files.Count))));
        }
        finally
        {
            SetNamesFix(null);
        }

        messages.Show(result.Fixed > 0
            ? new SnackbarMessage(HealthTexts.NamesFixed(result.Fixed, result.Failed), new UndoAction(result.Undo, this))
            : new SnackbarMessage(HealthTexts.NamesFixed(0, result.Failed)));
        await LoadAsync();
    });

    /// <summary>
    /// «Оставить как есть» of an untidy track: it is not offered again, «Отменить» offers it again.
    /// </summary>
    /// <param name="item">
    /// The track.
    /// </param>
    /// <returns>
    /// A task that completes when the choice is stored.
    /// </returns>
    public Task KeepNamesAsync(HealthItem item) => RunAsync(async () =>
    {
        if (item.FileId is not { } file || services.Tidy is not { } tidy)
        {
            return;
        }

        var undo = await tidy.KeepAsync(file);
        messages.Show(new SnackbarMessage(HealthTexts.KeptAsIs, new UndoAction(undo, this)));
        await LoadAsync();
    });

    /// <summary>
    /// «Собрать альбом»: the scattered tracks become the edition the owner chose.
    /// </summary>
    /// <param name="item">
    /// The offer.
    /// </param>
    /// <param name="edition">
    /// The edition.
    /// </param>
    /// <returns>
    /// A task that completes when the album is gathered or waits for its files.
    /// </returns>
    public Task GatherAsync(HealthItem item, AlbumEdition edition) => RunAsync(async () =>
    {
        if (item.ChangeId is not { } offer || services.Albums is not { } albums || Gathering)
        {
            return;
        }

        SetGathering(true);
        AlbumGatherResult result;
        try
        {
            result = await Task.Run(() => albums.ChooseAsync(offer, edition));
        }
        finally
        {
            SetGathering(false);
        }

        messages.Show(new SnackbarMessage(result switch
        {
            AlbumGatherResult.Gathered => HealthTexts.AlbumGathered,
            AlbumGatherResult.Waiting => HealthTexts.AlbumWaits,
            _ => HealthTexts.Failed,
        }));
        await LoadAsync();
    });

    /// <summary>
    /// «Оставить как есть» of scattered tracks: they stay where they are, «Отменить» offers the editions again.
    /// </summary>
    /// <param name="item">
    /// The offer.
    /// </param>
    /// <returns>
    /// A task that completes when the choice is stored.
    /// </returns>
    public Task KeepScatteredAsync(HealthItem item) => RunAsync(async () =>
    {
        if (item.ChangeId is not { } offer || services.Albums is not { } albums)
        {
            return;
        }

        var undo = await albums.KeepAsync(offer);
        messages.Show(new SnackbarMessage(HealthTexts.KeptAsIs, new UndoAction(undo, this)));
        await LoadAsync();
    });

    /// <summary>
    /// «Вернуть как было» of a track or an album fixed automatically.
    /// </summary>
    /// <param name="item">
    /// The row.
    /// </param>
    /// <returns>
    /// A task that completes when the names or the cover of before are back.
    /// </returns>
    public Task RevertAsync(HealthItem item) => RunAsync(async () =>
    {
        TidyUndoResult result;
        if (item.MergeId is { } merge)
        {
            result = await services.Merger.UndoAsync(merge) ? TidyUndoResult.Restored : TidyUndoResult.Changed;
        }
        else if (item.ChangeId is { } change && services.Albums is { } albums)
        {
            result = await Task.Run(() => albums.UndoAsync(change));
        }
        else if (item.CoverReason is not null && item.ReleaseId is { } release && services.TidyCovers is { } covers)
        {
            result = await covers.UndoAsync(release);
        }
        else if (item.FileId is { } file && services.Tidy is { } tidy)
        {
            result = await tidy.UndoAsync(file);
        }
        else
        {
            return;
        }

        messages.Show(new SnackbarMessage(result switch
        {
            TidyUndoResult.Restored => HealthTexts.Reverted,
            TidyUndoResult.Changed => HealthTexts.RevertChanged,
            TidyUndoResult.Busy => HealthTexts.RevertBusy,
            _ => HealthTexts.Failed,
        }));
        await LoadAsync();
    });

    /// <summary>
    /// «Принять все» of «Исправлено автоматически»: the fixes stay and leave the list.
    /// </summary>
    /// <returns>
    /// A task that completes when the fixes are accepted.
    /// </returns>
    public Task AcceptAllAsync() => RunAsync(async () =>
    {
        if (services.Tidy is not { } tidy)
        {
            return;
        }

        await tidy.AcceptAllAsync();
        messages.Show(new SnackbarMessage(HealthTexts.AcceptedAll));
        await LoadAsync();
    });

    /// <summary>
    /// «Найти копию» of an unsupported file: the search «Найти и скачать» with the query from the file name.
    /// </summary>
    /// <param name="item">
    /// The file.
    /// </param>
    public void FindCopy(HealthItem item) => navigation.FindCopy(QueryOf(item.Title));

    /// <summary>
    /// «Послушать» of a copy.
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    public void Listen(DuplicateCopy copy) => navigation.Listen(copy.TrackId);

    /// <summary>
    /// «Готово» of a group: the other copies go to the trash, with «Перемещено в корзину: N · Отменить».
    /// </summary>
    /// <param name="group">
    /// The group.
    /// </param>
    /// <param name="kept">
    /// The copy to keep.
    /// </param>
    /// <returns>
    /// A task that completes when the group is merged.
    /// </returns>
    public Task MergeAsync(DuplicateGroup group, DuplicateCopy kept) => RunAsync(async () =>
    {
        var result = await services.Merger.MergeAsync(kept, group.Copies.Where(copy => copy.TrackId != kept.TrackId).ToList());
        if (result.Changed)
        {
            // A copy changed since the sheet was opened: nothing went to the trash, the group is read again and the owner chooses again.
            messages.Show(new SnackbarMessage(HealthTexts.GroupChanged));
        }
        else if (result.MergeId != 0)
        {
            messages.Show(new SnackbarMessage(HealthTexts.Trashed(result.Trashed.Count), new UndoAction(result.Undo, this)));
        }

        await LoadAsync();
    });

    /// <summary>
    /// «Это разные треки», with «Группа скрыта · Отменить».
    /// </summary>
    /// <param name="group">
    /// The group.
    /// </param>
    /// <returns>
    /// A task that completes when the group is hidden.
    /// </returns>
    public Task SeparateAsync(DuplicateGroup group) => RunAsync(async () =>
    {
        var undo = await services.Dismissals.SeparateAsync(group);
        messages.Show(new SnackbarMessage(HealthTexts.GroupHidden, new UndoAction(undo, this)));
        await LoadAsync();
    });

    /// <summary>
    /// The query of «Найти копию» from a file name: «Artist - Song.ape» gives «Artist Song».
    /// </summary>
    /// <param name="fileName">
    /// The file name.
    /// </param>
    /// <returns>
    /// The query.
    /// </returns>
    internal static string QueryOf(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        return Spaces().Replace(Separators().Replace(stem, " "), " ").Trim();
    }

    private static string KeyOf(HealthItem item) => item.FileId is { } file ? $"file:{file}" : $"path:{item.Path}";

    private async Task ScanOverAsync(Task scan)
    {
        try
        {
            await scan;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "The scan for Check again failed.");
        }

        if (_observing)
        {
            await LoadAsync();
        }
    }

    // The rows of «Проверить снова» that left the query while their check runs come back with «Проверяется»; a row the query shows again
    // (the check failed again) or whose check is over leaves the list of checks.
    private async Task<IReadOnlyList<HealthItem>> WithRecheckingAsync(IReadOnlyList<HealthItem> items)
    {
        if (_rechecking.Count == 0)
        {
            return items;
        }

        var shown = items.Select(KeyOf).ToHashSet();
        var files = _rechecking.Values.Where(entry => entry.Item.FileId is not null).Select(entry => entry.Item.FileId!.Value).ToList();
        var states = files.Count == 0 ? new Dictionary<long, string>() : await queries.ReadAnalysisStatesAsync(files);
        var merged = items.ToList();
        foreach (var (key, (item, scan)) in _rechecking.ToList())
        {
            var running = item.FileId is { } file
                ? states.TryGetValue(file, out var state) && state == "pending"
                : scan is { IsCompleted: false };
            if (shown.Contains(key) || !running)
            {
                _rechecking.Remove(key);
                continue;
            }

            merged.Add(item with { Note = HealthNote.Rechecking });
        }

        return merged;
    }

    private HealthBatchKind? BatchKind => Category switch
    {
        HealthCategory.NoCover => HealthBatchKind.Covers,
        HealthCategory.NoLyrics => HealthBatchKind.Lyrics,
        _ => null,
    };

    private Task StartBatchAsync(HealthBatchKind kind, IEnumerable<long> subjects) => RunAsync(async () =>
    {
        if (services.Batch is not { } batch)
        {
            return;
        }

        var list = subjects.ToList();
        if (list.Count == 0)
        {
            return;
        }

        await batch.StartAsync(kind, list);
        await LoadAsync();
    });

    private void LibraryChanged(object? sender, LibraryChange change) => Schedule();

    private void AnalysisChanged(IReadOnlyList<long> tracks, bool measurements) => Schedule();

    private void SignalsChanged() => Schedule();

    private void EnrichmentChanged(object? sender, EventArgs e) => Schedule();

    // The result reaches the screen the batch was started from, also when the report is not on screen.
    private void BatchFinished(HealthBatchProgress progress) => Take(() =>
    {
        if (_observing && progress.Kind == BatchKind)
        {
            messages.Show(new SnackbarMessage(HealthTexts.BatchDone(progress.Kind, progress.Found, progress.NotFound)));
            _ = LoadAsync();
        }
    });

    private void Schedule() => Take(() =>
    {
        if (_observing)
        {
            _refresh.Schedule(() => _ = LoadAsync());
        }
    });

    // Busy from the notification (often on the writer's thread) until the UI thread took it: no moment looks idle while it is queued.
    private void Take(Action action)
    {
        Interlocked.Increment(ref _busy);
        UiThread.Run(() =>
        {
            try
            {
                action();
            }
            finally
            {
                Interlocked.Decrement(ref _busy);
            }
        });
    }

    private void SetNamesFix((int Done, int Total)? value)
    {
        NamesFix = value;
        OnPropertyChanged(nameof(NamesFix));
    }

    private void SetGathering(bool value)
    {
        Gathering = value;
        OnPropertyChanged(nameof(Gathering));
    }

    private void SetTagsFix((int Done, int Total)? value)
    {
        TagsFix = value;
        OnPropertyChanged(nameof(TagsFix));
    }

    private async Task RunAsync(Func<Task> action)
    {
        Interlocked.Increment(ref _busy);
        try
        {
            await action();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "An action of the library health report failed.");
            messages.Show(new SnackbarMessage(HealthTexts.Failed));
        }
        finally
        {
            Interlocked.Decrement(ref _busy);
        }
    }

    [GeneratedRegex(@"[\s_\-–.,;:()\[\]]+")]
    private static partial Regex Separators();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    private sealed class UndoAction(LibraryUndo undo, HealthCategoryViewModel owner) : IUndoableOperation, IDisposable
    {
        // «Отменить» is gone with the message, and so are the copies of the files kept for it.
        public void Dispose() => undo.Dispose();

        public void Undo() => _ = owner.RunAsync(async () =>
        {
            await undo.UndoAsync();
            await owner.LoadAsync();
        });
    }
}
