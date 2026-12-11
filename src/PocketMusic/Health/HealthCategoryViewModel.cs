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
public sealed record HealthServices(HealthDismissals Dismissals, DuplicateMerger Merger, HealthFixes? Fixes = null, HealthBatch? Batch = null,
    PocketMusic.Core.Metadata.Enrichment.ITrackEnrichment? Enrichment = null);

/// <summary>
/// The list of one category with its actions. Every destructive action is undone from the snackbar.
/// </summary>
public sealed partial class HealthCategoryViewModel(HealthQueries queries, HealthServices services, LibraryEvents library, HealthSignals signals,
    IHealthNavigation navigation, SnackbarQueue messages, TimeProvider clock, ILogger<HealthCategoryViewModel> logger) : ObservableObject
{
    private readonly SettingsRefreshDelay _refresh = new(clock);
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
    /// The progress of the batch of the category, when one runs.
    /// </summary>
    public HealthBatchProgress? Batch { get; private set; }

    /// <summary>
    /// «Нет текста»: tracks whose lyrics were never looked for; with no row yet the list says so instead of «В порядке».
    /// </summary>
    public int UncheckedLyrics { get; private set; }

    /// <summary>
    /// Whether «Найти обложки» can search; otherwise the list says «Поиск обложек выключен в настройках».
    /// </summary>
    public bool CoversEnabled => services.Batch?.CoversEnabled == true;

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
        IReadOnlyList<HealthItem> items = [];
        IReadOnlyList<DuplicateGroup> groups = [];
        if (Category == HealthCategory.Duplicates)
        {
            groups = await queries.ReadDuplicatesAsync();
        }
        else
        {
            items = await queries.ReadItemsAsync(Category);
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
        OnPropertyChanged(string.Empty);
    });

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
            logger.LogWarning(exception, "The tracks of «Найти тексты» could not be read.");
            messages.Show(new SnackbarMessage(HealthTexts.Failed));
            return;
        }

        await StartBatchAsync(HealthBatchKind.Lyrics, subjects);
    }

    /// <summary>
    /// «Включить» of the covers switched off.
    /// </summary>
    public void EnableCovers() => navigation.OpenServices();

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
        }
        else if (item.Path is { } path)
        {
            // A file the scanner could not read: the scanner reads its folder again.
            messages.Show(new SnackbarMessage(HealthTexts.CheckQueued));
            await fixes.RescanAsync(path);
            return;
        }
        else
        {
            return;
        }

        messages.Show(new SnackbarMessage(HealthTexts.CheckQueued));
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

    private sealed class UndoAction(LibraryUndo undo, HealthCategoryViewModel owner) : IUndoableOperation
    {
        public void Undo() => _ = owner.RunAsync(async () =>
        {
            await undo.UndoAsync();
            await owner.LoadAsync();
        });
    }
}
