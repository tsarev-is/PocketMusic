using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Background;
using PocketMusic.Core.Library.Health;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Health;

/// <summary>
/// What the report shows.
/// </summary>
public enum HealthReportState
{
    /// <summary>
    /// The counts are not there yet.
    /// </summary>
    Loading,

    /// <summary>
    /// The counts could not be read.
    /// </summary>
    Error,

    /// <summary>
    /// «В библиотеке пока нет треков».
    /// </summary>
    EmptyLibrary,

    /// <summary>
    /// «Проблем не найдено»: no category has a problem and the analysis is complete.
    /// </summary>
    Clean,

    /// <summary>
    /// The categories.
    /// </summary>
    Data,
}

/// <summary>
/// Where «Исправлять названия и обложки» stands.
/// </summary>
internal enum HealthTidyState
{
    /// <summary>
    /// The work is switched off.
    /// </summary>
    Off,

    /// <summary>
    /// Something is left to look at.
    /// </summary>
    Due,

    /// <summary>
    /// Something is left, and the analysis has not reached every track yet: only a track it reached is recognized by sound.
    /// </summary>
    Analyzing,

    /// <summary>
    /// The work has done what it could by itself: the rest waits for the owner.
    /// </summary>
    Asks,

    /// <summary>
    /// Nothing is left.
    /// </summary>
    Tidy,
}

/// <summary>
/// One row of the report.
/// </summary>
/// <param name="Count">
/// The category and its count.
/// </param>
/// <param name="Caption">
/// «проверено 1 240 из 5 000», «Не проверено: 40», «Обложки: 5 из 12», «Ждёт сети», what the owner has to decide, or <see langword="null"/>.
/// </param>
/// <param name="Opens">
/// Whether a touch opens the list (a category with problems).
/// </param>
public sealed record HealthRow(HealthCount Count, string? Caption, bool Opens);

/// <summary>
/// «Здоровье библиотеки»: the counts of the categories, read in the background and read again after every change of the library, so that a
/// fixed problem is already gone when the owner comes back.
/// </summary>
public sealed class HealthReportViewModel(HealthQueries queries, LibraryEvents library, HealthSignals signals, IHealthNavigation navigation,
    SnackbarQueue messages, TimeProvider clock, ILogger<HealthReportViewModel> logger, IAnalysisWait? wait = null, HealthBatch? batch = null,
    BackgroundSettingsViewModel? background = null)
    : ObservableObject
{
    private readonly SettingsRefreshDelay _refresh = new(clock);
    private int _request;
    private int _busy;
    private bool _observing;
    private ReportRelay? _relay;
    private IReadOnlyDictionary<HealthBatchKind, HealthBatchProgress> _batches = new Dictionary<HealthBatchKind, HealthBatchProgress>();

    /// <summary>
    /// The last report read.
    /// </summary>
    public HealthReport? Report { get; private set; }

    /// <summary>
    /// Whether the counting took longer than 150 ms and the skeletons show.
    /// </summary>
    public bool ShowSkeleton { get; private set; }

    /// <summary>
    /// Whether the last read failed.
    /// </summary>
    public bool Failed { get; private set; }

    /// <summary>
    /// What the screen shows.
    /// </summary>
    public HealthReportState State => Failed ? HealthReportState.Error
        : Report is not { } report ? HealthReportState.Loading
        // Files the library could not take are found also when no track is there: they keep the report open.
        : report.Tracks == 0 && report.Counts.All(count => count.Count == 0) ? HealthReportState.EmptyLibrary
        : report.Clean && report.Analysis.Complete && LyricsUnchecked(report) == 0 ? HealthReportState.Clean
        : HealthReportState.Data;

    /// <summary>
    /// Where «Исправлять названия и обложки» stands, or <see langword="null"/> where the work is not there:
    /// on a computer the folder is the owner's own, and its files are not renamed.
    /// </summary>
    internal HealthTidyState? Tidy => background is null || !HostFeatures.Current.IsPhone ? null
        : !background.Switches.Tidy ? HealthTidyState.Off
        : !(Report?.TidyDue ?? LastTidyDue) ? (Report is null ? LastAsked.Count : Asked.Count) > 0 ? HealthTidyState.Asks : HealthTidyState.Tidy
        : (Report is { } report ? !report.Analysis.Complete : LastAnalysisPending) ? HealthTidyState.Analyzing : HealthTidyState.Due;

    /// <summary>
    /// «Включить» or «Разобрать сейчас»: the pass begins at once, not at night.
    /// </summary>
    internal void StartTidy()
    {
        if (background is null)
        {
            return;
        }

        background.Switches.Tidy = true;
        background.Start(BackgroundProcess.Tidy, isOn: true);
    }

    /// <summary>
    /// The order of the categories of the last report read (in this process): the skeletons stand where the counts will be.
    /// </summary>
    internal static IReadOnlyList<HealthCategory> LastOrder { get; private set; } = Enum.GetValues<HealthCategory>();

    /// <summary>
    /// The categories that waited for the owner in the last report read.
    /// </summary>
    internal static IReadOnlyList<HealthCategory> LastAsked { get; private set; } = [];

    // On the first open allow for pending work. Later skeletons follow the last successful count.
    internal static bool LastAnalysisPending { get; private set; } = true;

    private static bool LastTidyDue { get; set; }

    /// <summary>
    /// Forgets the report read in this process, as at the first open after a start (tests of the cold report).
    /// </summary>
    internal static void ForgetLast()
    {
        LastOrder = Enum.GetValues<HealthCategory>();
        LastAsked = [];
        LastAnalysisPending = true;
        LastTidyDue = false;
    }

    /// <summary>
    /// «Анализ библиотеки: N из M, часть проверок ещё не готова», or the reason it waits; <see langword="null"/> once it is complete.
    /// </summary>
    public string? AnalysisLine => Report?.Analysis is { Complete: false } analysis ? HealthTexts.Analysis(analysis.Done, analysis.Total, wait?.Reason) : null;

    /// <summary>
    /// «Нужно ваше решение»: the categories Home asks about, each with the number of decisions. They stand above the others and not among them.
    /// </summary>
    public IReadOnlyList<HealthRow> Asked => Report is not { } report ? []
        : [.. HealthQuestion.Order.Where(category => report.Questions.GetValueOrDefault(category) > 0)
            .Select(category => new HealthRow(report[category] with { Count = report.Questions[category] }, HealthTexts.Ask(category), Opens: true))];

    /// <summary>
    /// The rows: the categories with problems first, those still being checked next, «В порядке» last.
    /// </summary>
    public IReadOnlyList<HealthRow> Rows
    {
        get
        {
            if (Report is not { } report)
            {
                return [];
            }

            var analysis = report.Analysis;
            return report.Counts.Where(count => report.Questions.GetValueOrDefault(count.Category) == 0).Select(count =>
            {
                var waiting = count.NeedsAnalysis && !analysis.Complete;
                string? caption = waiting ? HealthTexts.Checked(analysis.Done, analysis.Total)
                    : count.Category == HealthCategory.NoLyrics && count.Unchecked > 0 ? HealthTexts.Unchecked(count.Unchecked)
                    : null;
                var batchKind = count.Category switch
                {
                    HealthCategory.NoCover => HealthBatchKind.Covers,
                    HealthCategory.NoLyrics => HealthBatchKind.Lyrics,
                    _ => (HealthBatchKind?)null,
                };
                if (batchKind is { } kind && _batches.TryGetValue(kind, out var progress) && !progress.Finished)
                {
                    // A search switched off half-way does not go on: its progress would stand still with no word why.
                    caption = kind == HealthBatchKind.Covers && batch?.CoversEnabled == false ? HealthTexts.CoversDisabled
                        : kind == HealthBatchKind.Lyrics && batch?.LyricsEnabled == false ? ShellTexts.LyricsDisabled
                        : progress.WaitingNetwork ? HealthTexts.WaitingNetwork : HealthTexts.BatchProgress(kind, progress.Done, progress.Total);
                }

                // «Нет текста» opens also with nothing found yet while tracks were never looked up: «Найти тексты» is there.
                return new HealthRow(count, caption, count.Count > 0 || count.Category == HealthCategory.NoLyrics && count.Unchecked > 0);
            })
            .OrderBy(row => row.Opens ? 0 : row.Count.NeedsAnalysis && !analysis.Complete ? 1 : 2)
            .ThenBy(row => row.Count.Category)
            .ToList();
        }
    }

    /// <summary>
    /// Whether nothing is in flight: no change of the library waits to be taken, no read runs and none waits for a burst of changes
    /// to settle.
    /// </summary>
    internal bool Idle => Volatile.Read(ref _busy) == 0 && !_refresh.Pending;

    /// <summary>
    /// Replaces the read of the report (tests that hold it open to see the skeletons).
    /// </summary>
    internal Func<Task<HealthReport>>? ReadOverride { get; set; }

    /// <summary>
    /// «Повторить» of the error state.
    /// </summary>
    public ICommand RetryCommand => new RelayCommand(() => _ = LoadAsync());

    /// <summary>
    /// «Добавить файлы» of the empty library.
    /// </summary>
    public ICommand AddFilesCommand => new RelayCommand(navigation.AddFiles);

    /// <summary>
    /// Opens the list of a category.
    /// </summary>
    /// <param name="category">
    /// The category.
    /// </param>
    public void Open(HealthCategory category) => navigation.Open(new HealthCategoryRef(category));

    /// <summary>
    /// Starts following the library and reads the report.
    /// </summary>
    public void StartObserving()
    {
        if (_observing)
        {
            return;
        }

        _observing = true;

        // The counts follow the library also while the report is covered by a category list, so that «назад» shows them fresh at once;
        // the relay holds the report weakly and lets go once the page is gone.
        _relay ??= new ReportRelay(this, library, signals);
        if (wait is not null)
        {
            wait.Changed += WaitChanged;
        }

        if (batch is not null)
        {
            batch.Finished += BatchFinished;

            // The owner may come back from the settings, where the search was switched on again: a batch left half-way goes on.
            batch.Resume();
        }

        if (background is not null)
        {
            background.Switches.Changed += TidyChanged;
        }

        _ = LoadAsync();
    }

    /// <summary>
    /// Stops following the library.
    /// </summary>
    public void StopObserving()
    {
        _observing = false;
        if (wait is not null)
        {
            wait.Changed -= WaitChanged;
        }

        if (batch is not null)
        {
            batch.Finished -= BatchFinished;
        }

        if (background is not null)
        {
            background.Switches.Changed -= TidyChanged;
        }
    }

    /// <summary>
    /// Reads the report; the skeletons show only when it takes longer than 150 ms.
    /// </summary>
    /// <returns>
    /// A task that completes when the report is read.
    /// </returns>
    public async Task LoadAsync()
    {
        Interlocked.Increment(ref _busy);
        try
        {
            await ReadAsync();
        }
        finally
        {
            Interlocked.Decrement(ref _busy);
        }
    }

    private async Task ReadAsync()
    {
        _refresh.Cancel();
        var request = ++_request;
        try
        {
            var report = await new DelayedLoading(clock).RunAsync(ReadOverride?.Invoke() ?? queries.ReadReportAsync(), show =>
            {
                // The skeletons stay until the rows take their place (the end of this read): the progress of the batches is read after the
                // counts, and the page would stand empty in between.
                if (!show || request != _request || Report is not null)
                {
                    return;
                }

                ShowSkeleton = show;
                OnPropertyChanged(nameof(ShowSkeleton));
            });
            var batches = new Dictionary<HealthBatchKind, HealthBatchProgress>();
            if (batch is not null)
            {
                foreach (var kind in Enum.GetValues<HealthBatchKind>())
                {
                    if (await batch.ProgressAsync(kind) is { } progress)
                    {
                        batches[kind] = progress;
                    }
                }
            }

            if (request != _request)
            {
                return;
            }

            // What only the analysis of the sound can tell would be waited for forever where there is none. Copies are found by their names as well.
            if (!HostFeatures.Current.AnalyzesMusic)
            {
                report = report with
                {
                    Counts = [.. report.Counts.Where(count => !count.NeedsAnalysis || count.Category == HealthCategory.Duplicates)
                        .Select(count => count with { NeedsAnalysis = false })],
                    Analysis = new(0, 0),
                };
            }

            Report = report;
            _batches = batches;
            Failed = false;
            LastOrder = Rows.Select(row => row.Count.Category).ToList();
            LastAsked = Asked.Select(row => row.Count.Category).ToList();
            LastAnalysisPending = !report.Analysis.Complete;
            LastTidyDue = report.TidyDue;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "The library health report could not be read.");
            if (request != _request)
            {
                return;
            }

            Failed = Report is null;
        }

        ShowSkeleton = false;
        OnPropertyChanged(string.Empty);
    }

    private static long LyricsUnchecked(HealthReport report) =>
        report.Counts.FirstOrDefault(count => count.Category == HealthCategory.NoLyrics)?.Unchecked ?? 0;

    private void TidyChanged() => UiThread.Run(() => OnPropertyChanged(nameof(Tidy)));

    // Only the line changes: the counts stay as they are.
    private void WaitChanged() => UiThread.Run(() => OnPropertyChanged(nameof(AnalysisLine)));

    private void BatchFinished(HealthBatchProgress progress) => UiThread.Run(() =>
        messages.Show(new SnackbarMessage(HealthTexts.BatchDone(progress.Kind, progress.Found, progress.NotFound))));

    // Busy from the notification (often on the writer's thread) until the read again is armed: no moment looks idle while it is queued.
    private void Schedule()
    {
        Interlocked.Increment(ref _busy);
        UiThread.Run(() =>
        {
            try
            {
                _refresh.Schedule(() => _ = LoadAsync());
            }
            finally
            {
                Interlocked.Decrement(ref _busy);
            }
        });
    }

    /// <summary>
    /// Follows the library for a report without keeping it alive.
    /// </summary>
    private sealed class ReportRelay
    {
        private readonly WeakReference<HealthReportViewModel> _report;
        private readonly LibraryEvents _library;
        private readonly HealthSignals _signals;

        public ReportRelay(HealthReportViewModel report, LibraryEvents library, HealthSignals signals)
        {
            _report = new(report);
            _library = library;
            _signals = signals;
            library.Changed += LibraryChanged;
            library.AnalysisChanged += AnalysisChanged;
            library.UnsupportedChanged += Changed;
            signals.Changed += Changed;
        }

        private void LibraryChanged(object? sender, LibraryChange change) => Changed();

        private void AnalysisChanged(IReadOnlyList<long> tracks, bool measurements) => Changed();

        private void Changed()
        {
            if (_report.TryGetTarget(out var report))
            {
                report.Schedule();
                return;
            }

            _library.Changed -= LibraryChanged;
            _library.AnalysisChanged -= AnalysisChanged;
            _library.UnsupportedChanged -= Changed;
            _signals.Changed -= Changed;
        }
    }
}

/// <summary>
/// The report reuses one row per category as the counts and their order change.
/// </summary>
public sealed class HealthReportView : UserControl
{
    private readonly HealthReportViewModel _model;
    private readonly StackPanel _list = new() { Margin = new Thickness(16, 8, 16, 0), Spacing = 0 };
    private readonly TextBlock _askedHeading = SettingsLayout.SectionHeading(HealthTexts.Asked);
    private readonly SettingsCard _asked = new() { Name = "HealthAsked", Margin = new Thickness(0, 0, 0, 12) };
    private readonly SettingsCard _categories = new();
    private readonly TextBlock _analysis = SettingsLayout.Text(string.Empty, "Subhead");
    private readonly TextRoom _analysisRoom;
    private readonly Dictionary<HealthCategory, (SettingsRow Open, SettingsRow Info)> _rows = [];
    private readonly Dictionary<HealthCategory, (SettingsRow Row, TextBlock Reserve)> _skeletons = [];

    // What the rows of the last report showed (in this process): a skeleton takes the room of the text that will stand in its place.
    private static readonly Dictionary<HealthCategory, (string Description, string Value)> LastTexts = [];
    private readonly SettingsRow _tidy = new(BackgroundTexts.Tidy) { Name = "HealthTidy" };
    private readonly Button _tidyStart;
    private readonly SettingsCard _tidyCard;
    private HealthTidyState? _tidyShown;
    private readonly Control _clean;
    private readonly Control _empty;
    private readonly Control _error;

    /// <summary>
    /// Creates the screen.
    /// </summary>
    /// <param name="model">
    /// The report.
    /// </param>
    public HealthReportView(HealthReportViewModel model)
    {
        _model = model;
        Name = "HealthReport";
        _askedHeading.Margin = new Thickness(0, 0, 0, 8);
        _analysis.Name = "HealthAnalysisLine";
        _analysis.Margin = new Thickness(0, 0, 0, 8);

        // Reserve space while analysis is pending so changing the wait reason does not shift the rows.
        _analysisRoom = new TextRoom(_analysis, AnalysisReserves());
        var (names, descriptions, values) = RowReserves();
        foreach (var category in Enum.GetValues<HealthCategory>())
        {
            var name = HealthTexts.Name(category);
            var open = new SettingsRow(name, activate: () => _model.Open(category)) { Name = "HealthRow" + category };
            var info = new SettingsRow(name) { Name = "HealthOk" + category };
            open.ReserveRoom(names, descriptions, values);
            info.ReserveRoom(names, descriptions, values);
            _rows[category] = (open, info);
            var placeholder = new SettingsRow(name) { Name = "HealthSkeleton" + category, Description = HealthTexts.Hint(category) };
            placeholder.ReserveRoom(names, descriptions, values);
            var skeleton = new Skeleton { Height = 14, MinHeight = 14, Width = 48, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
            var reserve = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0, IsHitTestVisible = false, Classes = { "TextBody" } };
            AutomationProperties.SetAccessibilityView(reserve, AccessibilityView.Raw);
            AutomationProperties.SetName(skeleton, HealthTexts.Loading);
            placeholder.AddValuePlaceholder(new Panel { Children = { reserve, skeleton } }, 1);
            _skeletons[category] = (placeholder, reserve);
        }

        _tidyStart = Ui.Button("", model.StartTidy, "secondary");
        _tidyStart.Name = "HealthTidyStart";
        _tidy.SetAction(_tidyStart);
        _tidyCard = new SettingsCard(_tidy) { Margin = new Thickness(0, 0, 0, 12) };

        _clean = new EmptyState(Icons.CheckCircle, HealthTexts.Clean, HealthTexts.CleanHint) { Name = "HealthClean" };
        _empty = new EmptyState(Icons.LibraryMusic, HealthTexts.EmptyLibrary, HealthTexts.EmptyLibraryHint, HealthTexts.AddFiles, model.AddFilesCommand)
        {
            Name = "HealthEmpty",
        };
        _error = new ErrorState(HealthTexts.LoadFailed, HealthTexts.LoadFailedHint, string.Empty, model.RetryCommand) { Name = "HealthError" };
        Content = SettingsLayout.PageWithList(HealthTexts.Title, new ScrollViewer { Content = _list }, statusAtBottom: true);
        Update();
        AttachedToVisualTree += (_, _) =>
        {
            // The model followed the library while the screen was covered: «назад» shows what it holds now, not the rows it had then.
            Update();
            _model.PropertyChanged += ModelChanged;
            _model.StartObserving();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _model.PropertyChanged -= ModelChanged;
            _model.StopObserving();
        };
    }

    /// <summary>
    /// Forgets what the rows of the last report showed, as at the first open after a start (tests of the cold report).
    /// </summary>
    internal static void ForgetLast()
    {
        LastTexts.Clear();
        HealthReportViewModel.ForgetLast();
    }

    private void ModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => Update();

    private void Update()
    {
        var children = new List<Control>();
        var asked = new List<Control>();
        var categories = new List<Control>();
        switch (_model.State)
        {
            case HealthReportState.Loading:
                if (_model.ShowSkeleton)
                {
                    // Match both the analysis line and the row order of the previous report.
                    SetAnalysisLine(null, reserve: HealthReportViewModel.LastAnalysisPending);
                    children.Add(_analysisRoom);
                    ShowAsked(HealthReportViewModel.LastAsked.Count);
                    ShowTidy(children);
                    foreach (var category in HealthReportViewModel.LastAsked.Concat(HealthReportViewModel.LastOrder))
                    {
                        var (skeletonRow, reserve) = _skeletons[category];
                        var last = LastTexts.TryGetValue(category, out var texts) ? texts : (Description: HealthTexts.Hint(category), Value: HealthTexts.Ok);
                        skeletonRow.Description = last.Description;
                        reserve.Text = last.Value;
                        (HealthReportViewModel.LastAsked.Contains(category) ? asked : categories).Add(skeletonRow);
                    }
                }

                break;
            case HealthReportState.Error:
                children.Add(_error);
                break;
            case HealthReportState.EmptyLibrary:
                children.Add(_empty);
                break;
            case HealthReportState.Clean:
                children.Add(_clean);
                ShowTidy(children);
                break;
            default:
                SetAnalysisLine(_model.AnalysisLine);
                children.Add(_analysisRoom);
                asked.AddRange(_model.Asked.Select(Row));
                ShowAsked(asked.Count);
                ShowTidy(children);
                foreach (var row in _model.Rows)
                {
                    categories.Add(Row(row));
                }

                break;
        }

        // A decided category goes back to the others: its row leaves one card before the other takes it.
        _asked.Children.RemoveAll(_asked.Children.Except(asked).ToList());
        _categories.Children.RemoveAll(_categories.Children.Except(categories).ToList());
        _asked.Children.SetTo(asked);
        _categories.Children.SetTo(categories);
        if (categories.Count > 0) children.Add(_categories);
        _list.SetChildren(children);

        void ShowAsked(int count)
        {
            if (count > 0)
            {
                children.Add(_askedHeading);
                children.Add(_asked);
            }
        }
    }

    // Green when nothing is left to tidy, yellow while something is, the owner is asked or the work is off.
    private void ShowTidy(List<Control> children)
    {
        if (_model.Tidy is not { } state)
        {
            return;
        }

        if (_tidyShown != state)
        {
            _tidyShown = state;
            _tidy.Icon = state == HealthTidyState.Tidy ? Icons.CheckCircle : Icons.Warning;
            _tidy.IconRole = state == HealthTidyState.Tidy ? "State.Success" : "State.Warning";
            _tidy.Description = HealthTexts.Tidy(state);
            _tidyStart.IsVisible = state is not (HealthTidyState.Tidy or HealthTidyState.Asks);
            var label = state == HealthTidyState.Off ? Strings.Recheck_TurnOn : Strings.Health_TidyStart;
            _tidyStart.Content = label;
            AutomationProperties.SetName(_tidyStart, label + ": " + BackgroundTexts.Tidy);
        }

        children.Add(_tidyCard);
    }

    // Counts far over the size of a phone library: the room of the longest numbers.
    private const int Large = 100_000;

    private static string[] AnalysisReserves() =>
        new string?[] { null, HealthTexts.WaitingAccess, HealthTexts.WaitingCool, HealthTexts.WaitingCharge, HealthTexts.WaitingUse, HealthTexts.WaitingPause }
            .Select(reason => HealthTexts.Analysis(Large, Large, reason)).ToArray();

    // The few longest texts of each place of a row: the width of the letters differs, so not only the very longest.
    private static (string[] Names, string[] Descriptions, string[] Values) RowReserves()
    {
        static string[] Longest(IEnumerable<string> texts) => texts.Distinct().OrderByDescending(text => text.Length).Take(3).ToArray();

        var categories = Enum.GetValues<HealthCategory>();
        return (
            Longest(categories.Select(HealthTexts.Name)),
            Longest(categories.Select(HealthTexts.Hint).Concat(HealthQuestion.Order.Select(HealthTexts.Ask)).Concat(new[]
            {
                HealthTexts.Unchecked(Large), HealthTexts.WaitingNetwork, HealthTexts.BatchProgress(HealthBatchKind.Covers, Large, Large),
                HealthTexts.BatchProgress(HealthBatchKind.Lyrics, Large, Large),
            })),
            Longest(new[] { HealthTexts.Ok, HealthTexts.Checked(Large, Large), Large.ToString(System.Globalization.CultureInfo.InvariantCulture) }));
    }

    /// <summary>
    /// Collapse the entire reservation when analysis finishes. Clear hidden text for TalkBack.
    /// </summary>
    private void SetAnalysisLine(string? line, bool reserve = false)
    {
        _analysisRoom.IsVisible = line is not null || reserve;
        _analysis.Text = line ?? string.Empty;
        _analysis.Opacity = line is null ? 0 : 1;
        AutomationProperties.SetName(_analysis, line ?? string.Empty);
        AutomationProperties.SetAccessibilityView(_analysis, line is null ? AccessibilityView.Raw : AccessibilityView.Content);
    }

    private SettingsRow Row(HealthRow row)
    {
        var (open, info) = _rows[row.Count.Category];
        var name = HealthTexts.Name(row.Count.Category);
        var hint = HealthTexts.Hint(row.Count.Category);
        SettingsRow target;
        if (row.Opens)
        {
            target = open;
            target.Value = row.Count.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            target.Description = row.Caption ?? hint;
            // One phrase for TalkBack: «Без обложки, 12 альбомов», then the role of the button.
            AutomationProperties.SetName(open.FocusTarget, string.Join(", ",
                new[] { name, HealthTexts.Count(row.Count.Category, row.Count.Count), row.Caption }.Where(part => !string.IsNullOrEmpty(part))));
        }
        else
        {
            // Every row has a value and a second line: «проверено N из M» stands where «В порядке» will, the rows keep their shape.
            target = info;
            var waiting = row.Caption is not null && row.Count.NeedsAnalysis;
            target.Value = waiting ? row.Caption : HealthTexts.Ok;
            target.Description = waiting ? hint : row.Caption ?? hint;
        }

        LastTexts[row.Count.Category] = (target.Description!, target.Value!);
        return target;
    }
}
