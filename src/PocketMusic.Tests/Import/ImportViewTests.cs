using PocketMusic.Shell;
using PocketMusic.Tests.Shell;
using Avalonia.Automation;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Settings;
using PocketMusic.ViewModels;
using PocketMusic.Views;

namespace PocketMusic.Tests.Import;

internal sealed class RecordingAnnouncer : IAccessibilityAnnouncer
{
    public List<string> Messages { get; } = [];

    public void Announce(string message)
    {
        Messages.Add(message);
    }
}

internal sealed class RecordingNavigator : IImportNavigator
{
    public List<(IReadOnlyList<long> Tracks, IReadOnlyList<long> Releases)> Opened { get; } = [];

    public bool CanOpen { get; set; } = true;

    public void OpenTracks(IReadOnlyList<long> trackIds, IReadOnlyList<long> releaseIds)
    {
        Opened.Add((trackIds, releaseIds));
    }
}

internal sealed class FakePicker : IImportPicker
{
    public List<PickedFile> Files { get; } = [];

    public int Asked { get; private set; }

    public Exception? Failure { get; set; }

    public Task<IReadOnlyList<PickedFile>> PickAsync()
    {
        Asked++;
        if (Failure is { } failure)
            return Task.FromException<IReadOnlyList<PickedFile>>(failure);
        return Task.FromResult<IReadOnlyList<PickedFile>>(Files.ToList());
    }
}

internal sealed record UndoMark(Action Action) : IUndoableOperation
{
    public void Undo()
    {
        Action();
    }
}

/// <summary>
/// The import on the main screen: the strip, the sheet, the summary, the entry points and the pending counter.
/// </summary>
public sealed class ImportViewTests
{
    private ImportFixture _fx = null!;
    private FakeCollectionStatus _status = null!;
    private RecordingAnnouncer _announcer = null!;
    private RecordingNavigator _navigator = null!;
    private FakePicker _picker = null!;
    private SnackbarQueue _snackbars = null!;

    [SetUp]
    public void Create()
    {
        _fx = Task.Run(() => ImportFixture.CreateAsync()).GetAwaiter().GetResult();
        _status = new FakeCollectionStatus { Status = CollectionStatus.Ready };
        _announcer = new RecordingAnnouncer();
        _navigator = new RecordingNavigator();
        _picker = new FakePicker();
        _snackbars = new SnackbarQueue(_fx.Library.Time, new DesignBehaviorTests.Timeout());
    }

    [TearDown]
    public async Task Dispose()
    {
        _snackbars.Dispose();
        await _fx.DisposeAsync();
    }

    [AvaloniaTest]
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    public async Task RetryRowUsesEveryCornerAndDoesNotStartADuplicateRetry(int corner)
    {
        var (_, model) = Strips();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int retries = 0;
        var row = new ImportRowViewModel(new(1, "Трек.mp3", ImportItemState.Failed, ImportReasons.NoSpace, null, null),
            _ =>
            {
                retries++;
                return gate.Task;
            }, _ => Assert.Fail("Retry row opened the track"));
        model.Rows.Add(row);
        var view = new ImportSheetView { DataContext = model };
        var window = DesignTestApp.Show(view);
        try
        {
            var buttons = view.GetVisualDescendants().OfType<Button>().ToList();
            var body = buttons.Single(button => button.Classes.Contains("row"));
            var retry = buttons.Single(button => button.Name == "RetryButton");
            try
            {
                var center = new Point(retry.Bounds.Width / 2, retry.Bounds.Height / 2);
                DesignControlTests.Tap(window, retry.TranslatePoint(center, window)!.Value);
                Assert.That(retries, Is.EqualTo(1));
                DesignControlTests.TapRowCorner(window, body, corner, rightInset: retry.Bounds.Width);
                Assert.That(retries, Is.EqualTo(1));
            }
            finally { gate.TrySetResult(); }
            await row.RetryCommand.ExecutionTask!;
            PumpUntil(() => row.ActivateCommand.CanExecute(null) && row.RetryCommand.CanExecute(null));
            DesignControlTests.TapRowCorner(window, body, corner, rightInset: retry.Bounds.Width);
            Assert.That(retries, Is.EqualTo(2));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void ARowIsReadOnce_AndStaysTheSameRowWhenItsFileIsDone()
    {
        var (_, model) = Strips();
        var row = new ImportRowViewModel(new(1, "Трек.mp3", ImportItemState.Publishing, null, null, null), _ => Task.CompletedTask, _ => { });
        model.Rows.Add(row);
        var view = new ImportSheetView { DataContext = model };
        var window = DesignTestApp.Show(view);
        try
        {
            var line = view.GetVisualDescendants().OfType<ItemRow>().Single();
            var text = line.GetVisualDescendants().OfType<Border>().Single(text => text.Name == "RowText");
            Assert.That(line.Surface.IsVisible, Is.False);
            Assert.That(text.Focusable, Is.True, "a line with nothing to do can still be read");
            text.Focus();
            Assert.That(text.IsFocused, Is.True);
            AssertRead(row.AccessibleName);

            row.Update(row.Row with { State = ImportItemState.Done, TrackId = 7 });
            Pump();

            Assert.That(view.GetVisualDescendants().OfType<ItemRow>().Single(), Is.SameAs(line));
            Assert.That(line.Surface.IsVisible, Is.True);
            Assert.That(line.Surface.IsFocused, Is.True, "the focus stays on the line");
            Assert.That(AutomationProperties.GetAccessibilityView(text), Is.EqualTo(Avalonia.Automation.AccessibilityView.Raw));
            AssertRead(row.AccessibleName, "Открыть");
        }
        finally { window.Close(); }

        void AssertRead(params string[] names) => Assert.That(
            Tree(Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(view.FindControl<ItemsControl>("RowList")!)).Where(peer => peer.IsContentElement())
                .Select(peer => peer.GetName()).Where(name => name.Length > 0), Is.EqualTo(names));

        static IEnumerable<Avalonia.Automation.Peers.AutomationPeer> Tree(Avalonia.Automation.Peers.AutomationPeer peer) =>
            peer.GetChildren().SelectMany(child => Tree(child).Prepend(child));
    }

    [AvaloniaTest]
    public void Strip_ShowsTheCountWhileFilesAreOnTheirWay_AndHidesAtTheEnd()
    {
        var (strip, _) = Strips();
        var items = Batch(12);
        for (var i = 0; i < 3; i++)
        {
            Run(_fx.Store.SetStateAsync(items[i], ImportItemState.Done));
        }

        Run(_fx.Progress.RefreshAsync());
        var running = (strip.IsVisible, strip.Text);
        foreach (var item in items.Skip(3))
        {
            Run(_fx.Store.SetStateAsync(item, ImportItemState.Done));
        }

        Run(_fx.Progress.RefreshAsync());

        Assert.Multiple(() =>
        {
            Assert.That(running, Is.EqualTo((true, "Импорт: 3 из 12")));
            Assert.That(strip.IsVisible, Is.False);
        });
    }

    [AvaloniaTest]
    public void Strip_SaysTheErrorsUntilTheSheetIsOpened_AndTheSheetListsThem()
    {
        var (strip, sheet) = Strips();
        var items = Batch(3);
        Run(_fx.Store.SetStateAsync(items[0], ImportItemState.Done));
        Run(_fx.Store.SetStateAsync(items[1], ImportItemState.Failed, ImportReasons.Unreadable));
        Run(_fx.Store.SetStagingPathAsync(items[2], Path.Combine(Path.GetTempPath(), "staged.mp3")));
        Run(_fx.Store.SetStateAsync(items[2], ImportItemState.Failed, ImportReasons.NoSpace));
        Run(_fx.Progress.RefreshAsync());
        var withErrors = (strip.IsVisible, strip.Text);

        strip.OpenCommand.Execute(null);
        PumpUntil(() => !strip.IsVisible);
        var rows = sheet.Rows.Select(r => (r.Name, r.StatusText, r.CanRetry)).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(withErrors, Is.EqualTo((true, "Ошибки импорта: 2 · Подробнее")));
            Assert.That(sheet.IsOpen, Is.True);
            Assert.That(strip.IsVisible, Is.False, "the owner has seen the failures");
            Assert.That(rows, Is.EqualTo(new[]
            {
                ("3.mp3", "Не хватает места", true),
                ("2.mp3", "Файл повреждён или не читается", false),
                ("1.mp3", "Готово", false),
            }), "the newest failures come first, the finished files last");
        });
    }

    [AvaloniaTest]
    public void Sheet_ClearEmptiesItAndTheStripStaysHidden()
    {
        var (strip, sheet) = Strips();
        var items = Batch(2);
        Run(_fx.Store.SetStateAsync(items[0], ImportItemState.Done));
        Run(_fx.Store.SetStateAsync(items[1], ImportItemState.Failed, ImportReasons.Unreadable));
        Run(_fx.Progress.RefreshAsync());
        strip.OpenCommand.Execute(null);
        PumpUntil(() => !strip.IsVisible);

        sheet.ClearCommand.Execute(null);
        PumpUntil(() => sheet.Rows.Count == 0 || Refresh());

        Assert.Multiple(() =>
        {
            Assert.That(sheet.Rows, Is.Empty);
            Assert.That(sheet.IsEmpty, Is.True);
            Assert.That(strip.IsVisible, Is.False);
            Assert.That(sheet.ClearCommand.CanExecute(null), Is.False);
        });
    }

    [AvaloniaTest]
    public void Sheet_ShowsAtMostTwoHundredRows_FailuresFirst_AndEmptiesWhenClosed()
    {
        var (strip, sheet) = Strips();
        var items = Batch(250);
        Run(_fx.Store.SetStateAsync(items[249], ImportItemState.Failed, ImportReasons.Unreadable));
        Run(_fx.Progress.RefreshAsync());
        var closedRows = sheet.Rows.Count;

        strip.OpenCommand.Execute(null);
        Pump();
        var opened = sheet.Rows.ToList();
        var more = sheet.MoreText;
        sheet.Close();
        Pump();

        Assert.Multiple(() =>
        {
            Assert.That(closedRows, Is.Zero, "a closed sheet builds nothing");
            Assert.That(opened, Has.Count.EqualTo(ImportSheetViewModel.MaxRows));
            Assert.That(opened.Any(r => r.Name == "250.mp3"), Is.True, "the failed file is among the shown ones");
            Assert.That(more, Is.EqualTo(PocketMusic.Texts.ImportTexts.MoreRows(50)));
            Assert.That(sheet.Rows, Is.Empty);
        });
    }

    [AvaloniaTest]
    public void DeclinedMoveOpensTheSheetWithItsWarningAheadOfOlderSuccesses()
    {
        var (_, sheet) = Strips();
        using var presenter = Presenter(sheet);
        var items = Enumerable.Range(1, ImportSheetViewModel.MaxRows + 1)
            .Select(n => new NewImportItem($"{n}.mp3", $"source-{n}", 10, ImportItemState.Done, Kind: ImportKind.Audio)).ToList();
        var batch = Run(_fx.Store.CreateBatchAsync(ImportOrigin.FirstRunMove, items));
        Run(_fx.Store.SetStateAsync(batch.ItemIds[^1], ImportItemState.Done, ImportReasons.SourceNotRemoved));
        Run(_fx.Progress.RefreshAsync());

        var message = presenter.Message(new ImportSummary(batch.BatchId, ImportOrigin.FirstRunMove, 1, 0, 0, 0, [], [], OriginalsKept: true))!;
        Assert.That(message.Text, Does.Contain("Оригиналы не удалены"));
        Assert.That(message.ActionLabel, Is.EqualTo("Подробнее"));
        message.Action!();
        Pump();

        Assert.That(sheet.Rows[0].StatusText, Does.Contain("Оригиналы не удалены"));
    }

    [AvaloniaTest]
    public void Strip_AnAbandonedNoSpaceFileWithoutItsCopy_CannotBeRetriedAndSaysWhatToDo()
    {
        var (strip, sheet) = Strips();
        var items = Batch(1);
        Run(_fx.Store.SetStateAsync(items[0], ImportItemState.Failed, ImportReasons.NoSpace));
        Run(_fx.Progress.RefreshAsync());

        strip.OpenCommand.Execute(null);
        Pump();

        var row = sheet.Rows.Single();
        Assert.Multiple(() =>
        {
            Assert.That(row.CanRetry, Is.False);
            Assert.That(row.StatusText, Is.EqualTo("Не хватает места. Освободите место и отправьте файл ещё раз"));
        });
    }

    [AvaloniaTest]
    public void Summary_WithoutALibraryScreen_HasNoOpenAction_AndTheRowsHaveNoOpenButton()
    {
        var (strip, sheet) = Strips();
        _navigator.CanOpen = false;
        var presenter = new ImportSummaryPresenter(_fx.Service, _snackbars, sheet, _navigator);
        var items = Batch(1);
        Run(_fx.Store.SetStateAsync(items[0], ImportItemState.Done, trackId: 7));
        Run(_fx.Progress.RefreshAsync());
        strip.OpenCommand.Execute(null);
        Pump();
        var message = presenter.Message(new ImportSummary(1, ImportOrigin.Share, 3, 0, 0, 0, [1, 2, 3], [7]))!;

        Assert.Multiple(() =>
        {
            Assert.That(message.Text, Is.EqualTo("Добавлено 3 трека"));
            Assert.That(message.ActionLabel, Is.Null, "a dead action is not shown");
            Assert.That(sheet.Rows.Single().CanOpen, Is.False);
        });
    }

    [AvaloniaTest]
    public void Summary_WithALibraryScreen_HasOpenOnTheSnackbarAndOnTheRows()
    {
        var (strip, sheet) = Strips();
        _navigator.CanOpen = true;
        var presenter = new ImportSummaryPresenter(_fx.Service, _snackbars, sheet, _navigator);
        var items = Batch(1);
        Run(_fx.Store.SetStateAsync(items[0], ImportItemState.Done, trackId: 7));
        Run(_fx.Progress.RefreshAsync());
        strip.OpenCommand.Execute(null);
        Pump();

        var message = presenter.Message(new ImportSummary(1, ImportOrigin.Share, 3, 0, 0, 0, [1, 2, 3], [7]))!;

        Assert.Multiple(() =>
        {
            Assert.That(message.ActionLabel, Is.EqualTo("Открыть"));
            Assert.That(sheet.Rows.Single().CanOpen, Is.True);
        });
    }

    [AvaloniaTest]
    public void Strip_AndSnackbar_CountTheSameWay_SkippedFilesAreNotErrors()
    {
        var (strip, sheet) = Strips();
        var presenter = new ImportSummaryPresenter(_fx.Service, _snackbars, sheet, _navigator);
        var items = Batch(3);
        Run(_fx.Store.SetStateAsync(items[0], ImportItemState.Done));
        Run(_fx.Store.SetStateAsync(items[1], ImportItemState.Skipped, ImportReasons.UnsupportedFormat));
        Run(_fx.Store.SetStateAsync(items[2], ImportItemState.Skipped, ImportReasons.UnsupportedFormat));
        Run(_fx.Progress.RefreshAsync());

        // The strip applies the snapshots posted from the store's threads; the last one may still be queued.
        PumpUntil(() => !strip.IsVisible);
        var message = presenter.Message(new ImportSummary(1, ImportOrigin.Share, 1, 0, 0, 2, [1], []))!;

        Assert.Multiple(() =>
        {
            Assert.That(strip.IsVisible, Is.False, "no error: the strip has nothing to report");
            Assert.That(_fx.Progress.Current.UnseenErrors, Is.Zero);
            Assert.That(message.Text, Is.EqualTo("Добавлен 1 трек, 2 пропущено"));
            Assert.That(message.ActionLabel, Is.EqualTo("Подробнее"), "a batch of only unsupported files stays visible");
            Assert.That(presenter.Message(new ImportSummary(2, ImportOrigin.Share, 0, 0, 0, 1, [], []))!.ActionLabel, Is.EqualTo("Подробнее"));
        });
    }

    [AvaloniaTest]
    public void Sheet_ANamelessFile_ShowsAReadableName()
    {
        var (strip, sheet) = Strips();
        var ids = Run(_fx.Store.CreateBatchAsync(ImportOrigin.Share, [new NewImportItem(string.Empty, "content://media/3625", null, ImportItemState.Failed, Reason: ImportReasons.ReceiveFailed)])).ItemIds;
        Run(_fx.Progress.RefreshAsync());

        strip.OpenCommand.Execute(null);
        Pump();

        Assert.Multiple(() =>
        {
            Assert.That(ids, Has.Count.EqualTo(1));
            Assert.That(sheet.Rows.Single().Name, Is.EqualTo("Файл из другого приложения"));
            Assert.That(sheet.Rows.Single().AccessibleName, Does.StartWith("Файл из другого приложения, "));
        });
    }

    [AvaloniaTest]
    public void Sheet_RetryPutsANoSpaceFileBackIntoTheQueue()
    {
        var (strip, sheet) = Strips();
        _fx.Library.Storage.HasCollectionAccess = false;
        var items = Batch(1);
        Run(_fx.Store.SetStagingPathAsync(items[0], Path.Combine(Path.GetTempPath(), "staged.mp3")));
        Run(_fx.Store.SetStateAsync(items[0], ImportItemState.Failed, ImportReasons.NoSpace));
        Run(_fx.Progress.RefreshAsync());
        strip.OpenCommand.Execute(null);
        Pump();

        sheet.Rows.Single().RetryCommand.Execute(null);
        PumpUntil(() => Run(_fx.Store.GetItemAsync(items[0]))?.State != ImportItemState.Failed);

        Assert.That(Run(_fx.Store.GetItemAsync(items[0]))!.State, Is.Not.EqualTo(ImportItemState.Failed));
    }

    [AvaloniaTest]
    public void Strip_AnnouncesOnlyTheStartAndTheEndOfABatch()
    {
        Strips();
        var items = Batch(20);
        Run(_fx.Progress.RefreshAsync());
        foreach (var item in items)
        {
            Run(_fx.Store.SetStateAsync(item, ImportItemState.Done));
            Run(_fx.Progress.RefreshAsync());
        }

        Assert.That(_announcer.Messages, Is.EqualTo(new[] { "Импорт начался", "Импорт завершён" }));
    }

    [AvaloniaTest]
    public void MainScreen_StripOpensTheSheet_TheRowAndItsActionAreSeparateFocusStops()
    {
        var (model, view, window) = ShowMain();
        var items = Batch(2);
        Run(_fx.Store.SetStagingPathAsync(items[0], Path.Combine(Path.GetTempPath(), "staged.mp3")));
        Run(_fx.Store.SetStateAsync(items[0], ImportItemState.Failed, ImportReasons.NoSpace));
        Run(_fx.Progress.RefreshAsync());
        Pump();
        var strip = view.FindControl<ImportStatusStripView>("ImportStatus")!;
        var button = strip.FindControl<Button>("StripButton")!;

        button.Command!.Execute(null);
        Pump();
        var sheet = window.GetVisualDescendants().OfType<ImportSheetView>().Single();
        var retry = sheet.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RetryButton" && b.IsEffectivelyVisible);
        var rowText = sheet.GetVisualDescendants().OfType<Border>().First(p => p.Name == "RowText");
        var rowSurface = sheet.GetVisualDescendants().OfType<ItemSurface>().First(b => b.IsEffectivelyVisible);

        Assert.Multiple(() =>
        {
            Assert.That(strip.IsEffectivelyVisible || model.ImportStatus!.Sheet.IsOpen, Is.True);
            Assert.That(model.ImportStatus!.Sheet.IsOpen, Is.True);
            Assert.That(rowText.Focusable, Is.False);
            Assert.That(rowSurface.Focusable, Is.True);
            Assert.That(AutomationProperties.GetName(rowSurface), Does.StartWith("1.mp3, "));
            Assert.That(retry.Content, Is.EqualTo("Повторить"));
            Assert.That(retry.Focusable, Is.True);
        });
        DesignControlTests.AssertItemFeedback(window, (Control)rowSurface.Parent!, rowSurface);
    }

    [AvaloniaTest]
    public void MainScreen_StripNamesItsCountForTheScreenReader()
    {
        var (_, view, _) = ShowMain();
        Batch(2);
        Run(_fx.Progress.RefreshAsync());
        Pump();

        var strip = view.FindControl<ImportStatusStripView>("ImportStatus")!;

        Assert.Multiple(() =>
        {
            Assert.That(strip.IsEffectivelyVisible, Is.True);
            Assert.That(AutomationProperties.GetName(strip.FindControl<Button>("StripButton")!), Is.EqualTo("Импорт: 0 из 2"));
        });
    }

    [AvaloniaTest]
    public void MainScreen_TheOpenSheetIsThereInTheShellOfARecreatedActivity()
    {
        var (model, _, window) = ShowMain();
        Batch(1);
        Run(_fx.Progress.RefreshAsync());
        model.ImportStatus!.OpenCommand.Execute(null);
        PumpUntil(() => model.ImportStatus.Sheet.IsOpen);

        window.Content = null;
        Pump();
        Assert.That(model.ImportStatus.Sheet.IsOpen, Is.True, "the model of the sheet lives on");
        var again = new ShellView { DataContext = model };
        window.Content = again;
        Pump();

        Assert.That(again.GetVisualDescendants().OfType<ImportSheetView>().Any(sheet => sheet.IsEffectivelyVisible), Is.True);
        Assert.That(again.HandleBack(), Is.True);
        Pump();
        Assert.That(model.ImportStatus.Sheet.IsOpen, Is.False);
    }

    [AvaloniaTest]
    public void MainScreen_BackClosesTheSheetAndNothingElse()
    {
        var (model, view, _) = ShowMain();
        var items = Batch(1);
        Run(_fx.Store.SetStateAsync(items[0], ImportItemState.Failed, ImportReasons.Unreadable));
        Run(_fx.Progress.RefreshAsync());
        model.ImportStatus!.OpenCommand.Execute(null);
        PumpUntil(() => model.ImportStatus.Sheet.IsOpen);

        var first = view.HandleBack();
        Pump();
        var sheetClosed = !model.ImportStatus.Sheet.IsOpen;
        var stillOnLibrary = model.SelectedTab.Id == TabId.Library;
        var second = view.HandleBack();
        Pump();
        var third = view.HandleBack();

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.True);
            Assert.That(sheetClosed, Is.True);
            Assert.That(stillOnLibrary, Is.True, "one layer per gesture");

            // The root of «Библиотека» goes back to «Главная»; with no lifecycle port the root of «Главная» leaves it to the system.
            Assert.That(second, Is.True);
            Assert.That(model.SelectedTab.Id, Is.EqualTo(TabId.Home));
            Assert.That(third, Is.False);
        });
    }

    [AvaloniaTest]
    public void Summary_TextsAndTargets()
    {
        var (_, sheet) = Strips();
        var presenter = Presenter(sheet);
        var open = new ImportSummary(1, ImportOrigin.Share, 12, 0, 0, 0, [1, 2, 3], [7]);
        var errors = new ImportSummary(2, ImportOrigin.Share, 5, 0, 2, 0, [1], [7, 8]);
        var same = new ImportSummary(3, ImportOrigin.Share, 0, 4, 0, 0, [], []);
        var nothing = new ImportSummary(4, ImportOrigin.Share, 0, 0, 0, 0, [], []);
        var skipped = new ImportSummary(5, ImportOrigin.Share, 0, 0, 0, 1, [], []);

        var openMessage = presenter.Message(open)!;
        var errorMessage = presenter.Message(errors)!;
        openMessage.Action!();
        var sheetOpenedBefore = sheet.IsOpen;
        errorMessage.Action!();
        Pump();

        Assert.Multiple(() =>
        {
            Assert.That(openMessage.Text, Is.EqualTo("Добавлено 12 треков"));
            Assert.That(openMessage.ActionLabel, Is.EqualTo("Открыть"));
            Assert.That(_navigator.Opened.Single().Tracks, Is.EqualTo(new long[] { 1, 2, 3 }));
            Assert.That(_navigator.Opened.Single().Releases, Is.EqualTo(new long[] { 7 }));
            Assert.That(errorMessage.Text, Is.EqualTo("Добавлено 5 треков, 2 с ошибками"));
            Assert.That(errorMessage.ActionLabel, Is.EqualTo("Подробнее"));
            Assert.That(sheetOpenedBefore, Is.False);
            Assert.That(sheet.IsOpen, Is.True, "«Подробнее» opens the sheet");
            Assert.That(presenter.Message(same)!.Text, Is.EqualTo("Все файлы уже в коллекции"));
            Assert.That(presenter.Message(nothing), Is.Null);
            Assert.That(presenter.Message(skipped)!.Text, Is.EqualTo("Добавлено 0 треков, 1 пропущен"), "a skipped file is told, not hidden");
            Assert.That(presenter.Message(skipped)!.ActionLabel, Is.EqualTo("Подробнее"));
        });
    }

    [AvaloniaTest]
    public void Summary_WaitsForASnackbarWithUndo()
    {
        var (_, sheet) = Strips();
        var presenter = Presenter(sheet);
        var undone = false;
        _snackbars.Show(new SnackbarMessage("Удалено", new UndoMark(() => undone = true)));

        _snackbars.Show(presenter.Message(new ImportSummary(1, ImportOrigin.Share, 2, 0, 0, 0, [1, 2], [1]))!);

        Assert.That(_snackbars.Current!.Text, Is.EqualTo("Удалено"), "information does not push the undo away");
        _snackbars.Activate(_snackbars.Current);
        Assert.Multiple(() =>
        {
            Assert.That(undone, Is.True);
            Assert.That(_snackbars.Current!.Text, Is.EqualTo("Добавлено 2 трека"));
        });
    }

    [AvaloniaTest]
    public void Summary_IsShownWhenABatchEnds()
    {
        var (_, sheet) = Strips();
        using var presenter = Presenter(sheet);

        Run(_fx.ShareAsync(_fx.Source("a.mp3", _fx.Mp3("Песня"))));

        Assert.That(_snackbars.Current?.Text, Is.EqualTo("Добавлен 1 трек"));
    }

    [AvaloniaTest]
    public void AccessGate_CountsTheFilesThatWaitForAccess()
    {
        _fx.Library.Storage.HasCollectionAccess = false;
        _status.Status = CollectionStatus.WaitingForAccess;
        var gate = new AccessGateViewModel(_fx.Library.Storage, _status, _fx.Library.AppState, NullLogger<AccessGateViewModel>.Instance, _fx.Progress);
        Run(gate.Initialization);
        var view = new AccessGateView { DataContext = gate };
        var window = new Window { Content = view, Width = 400, Height = 800 };
        window.Show();
        Pump();
        var line = view.FindControl<TextBlock>("PendingFilesText")!;
        var none = line.IsEffectivelyVisible;

        Run(_fx.ShareAsync(_fx.Source("1.mp3", _fx.Mp3("A")), _fx.Source("2.mp3", _fx.Mp3("B")), _fx.Source("3.mp3", _fx.Mp3("C"))));
        Run(_fx.Progress.RefreshAsync());
        Pump();

        Assert.Multiple(() =>
        {
            Assert.That(none, Is.False, "no waiting files, no line");
            Assert.That(line.IsEffectivelyVisible, Is.True);
            Assert.That(line.Text, Is.EqualTo("3 файла ждут импорта"));
        });
    }

    [AvaloniaTest]
    public void AddFiles_ACancelledChoiceCreatesNoBatchAndSaysNothing()
    {
        var (model, _, _) = ShowMain();

        model.ImportEntry!.AddFilesCommand.Execute(null);
        PumpUntil(() => _picker.Asked > 0);
        Pump();

        Assert.Multiple(() =>
        {
            Assert.That(_picker.Asked, Is.EqualTo(1));
            Assert.That(Run(_fx.Store.GetBatchesAsync()), Is.Empty);
            Assert.That(_snackbars.Current, Is.Null);
        });
    }

    [AvaloniaTest]
    public void AddFiles_FiveChosenFilesMakeOneBatch()
    {
        var (model, _, _) = ShowMain();
        for (var i = 1; i <= 5; i++)
        {
            var source = _fx.Source($"{i}.mp3", _fx.Mp3("Песня " + i, "Кино", "Альбом", i));
            _picker.Files.Add(new PickedFile(source.Reference, source.DisplayName, source.Size));
        }

        model.ImportEntry!.AddFilesCommand.Execute(null);
        PumpUntil(() => _fx.Tracks() == 5);

        var batches = Run(_fx.Store.GetBatchesAsync());
        Assert.Multiple(() =>
        {
            Assert.That(batches, Has.Count.EqualTo(1));
            Assert.That(batches[0].Total, Is.EqualTo(5));
            Assert.That(batches[0].Origin, Is.EqualTo(ImportOrigin.Picker));
            Assert.That(_fx.Tracks(), Is.EqualTo(5));
        });
    }

    [AvaloniaTest]
    public void Summary_WithBetterCopies_OffersTheChoice_AndDecideLaterLeavesThemWaiting()
    {
        _fx.HoldBetterCopies();
        var (_, sheet) = Strips();
        var host = new SheetHost { Page = new Border() };
        var sheets = new SheetPresenter();
        sheets.Attach(host);
        var presenter = new ImportSummaryPresenter(_fx.Service, _snackbars, sheet, _navigator, _fx.Hold, sheets);
        var window = DesignTestApp.Show(host);
        try
        {
            presenter.ShowHeld(new ImportSummary(1, ImportOrigin.Share, 2, 0, 0, 0, [1, 2], [7]) { Held = 10 });
            var shown = host.Current!;
            var texts = shown.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
            var buttons = shown.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible)
                .Select(b => AutomationProperties.GetName(b) ?? b.Content as string).ToList();
            Assert.Multiple(() =>
            {
                Assert.That(texts, Does.Contain("Найдены копии лучше для 10 треков"));
                Assert.That(texts, Does.Contain("Добавлено 2 трека"), "what was published at once stays");
                Assert.That(buttons, Is.SupersetOf(new[] { "Заменить копиями лучше (10)", "Добавить как новые", "Решить позже" }));
                Assert.That(texts.Concat(buttons).Any(t => t is not null && (t.Contains('—') || t.Contains('→'))), Is.False);
            });

            SettingsViewTests.Click(shown.GetVisualDescendants().OfType<Button>()
                .Single(b => (AutomationProperties.GetName(b) ?? b.Content as string) == "Решить позже"));
            Assert.That(host.IsOpen, Is.False, "«Решить позже» closes the summary; the files wait in «Нужна проверка»");
        }
        finally { window.Close(); }
    }

    private (ImportStatusStripViewModel Strip, ImportSheetViewModel Sheet) Strips()
    {
        var sheet = new ImportSheetViewModel(_fx.Progress, _fx.Service, _navigator, NullLogger<ImportSheetViewModel>.Instance);
        return (new ImportStatusStripViewModel(_fx.Progress, _announcer, sheet), sheet);
    }

    private ImportSummaryPresenter Presenter(ImportSheetViewModel sheet)
    {
        return new ImportSummaryPresenter(_fx.Service, _snackbars, sheet, _navigator);
    }

    [AvaloniaTest]
    public async Task APickerThatFails_SaysSoOnTheMainScreen()
    {
        _picker.Failure = new InvalidOperationException("No app can open the documents.");
        var entry = new ImportEntryViewModel(_fx.Service, _picker, Folders(), NullLogger<ImportEntryViewModel>.Instance, _snackbars);

        await entry.AddFilesCommand.ExecuteAsync(null);
        ShellHarness.PumpUntil(() => _snackbars.Current is not null);

        Assert.That(_snackbars.Current?.Text, Is.EqualTo(PocketMusic.Resources.Strings.LibActionFailed));
    }

    [AvaloniaTest]
    public async Task AFolderAndAFile_AreCopiedIntoTheLibrary_AndTheOriginalsStay()
    {
        var folder = Path.Combine(_fx.Library.Root, "outside", "Album");
        Directory.CreateDirectory(Path.Combine(folder, "CD 2"));
        var first = Path.Combine(folder, "one.mp3");
        var second = Path.Combine(folder, "CD 2", "two.mp3");
        var single = Path.Combine(_fx.Library.Root, "outside", "three #1 100%.mp3");
        // Dropped from Inbox it is copied like any other file; only what the app itself takes in there is cleared away.
        var waiting = Path.Combine(PocketMusic.Core.Library.CollectionPaths.Inbox(_fx.Library.Storage.CollectionRoot), ".four.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(waiting)!);
        foreach (var (path, title) in new[] { (first, "One"), (second, "Two"), (single, "Three"), (waiting, "Four") })
            File.WriteAllBytes(path, _fx.Mp3(title));
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "text");
        var finder = new FolderFinder(_fx.Library.Storage, NullLogger<FolderFinder>.Instance, _fx.Library.Database);
        var entry = new ImportEntryViewModel(_fx.Service, _picker, Folders(), NullLogger<ImportEntryViewModel>.Instance, _snackbars, finder);

        await entry.AddAsync([folder, single, waiting]);
        await _fx.Service.WaitIdleAsync();

        var items = await _fx.Store.GetAllItemsAsync();
        Assert.That(items.Select(i => (i.DisplayName, i.State)), Is.EquivalentTo(new[]
        {
            ("one.mp3", ImportItemState.Done), ("two.mp3", ImportItemState.Done), ("three #1 100%.mp3", ImportItemState.Done), (".four.mp3", ImportItemState.Done),
        }));
        Assert.That(new[] { first, second, single, waiting }, Has.All.Exist);

        // The same folder again has nothing new.
        await entry.AddAsync([folder]);
        ShellHarness.PumpUntil(() => _snackbars.Current is not null);
        Assert.That(_snackbars.Current?.Text, Is.EqualTo(PocketMusic.Resources.Strings.Import_NothingNew));
        Assert.That(await _fx.Store.GetAllItemsAsync(), Has.Count.EqualTo(4));
    }

    private (ShellViewModel Model, ShellView View, Window Window) ShowMain()
    {
        var gate = new AccessGateViewModel(_fx.Library.Storage, _status, _fx.Library.AppState, NullLogger<AccessGateViewModel>.Instance, _fx.Progress);
        Run(gate.Initialization);
        var (strip, sheet) = Strips();
        var folders = Folders();
        var entry = new ImportEntryViewModel(_fx.Service, _picker, folders, NullLogger<ImportEntryViewModel>.Instance);
        var presenter = Presenter(sheet);
        var model = ShellSupport.Model(
            new ScanStatusStripViewModel(_fx.Library.Progress, _announcer), gate, null, strip, folders, entry, presenter, _snackbars, onLibrary: true);
        var view = new ShellView { DataContext = model };
        var window = new Window { Content = view, Width = 400, Height = 800 };
        window.Show();
        Pump();
        return (model, view, window);
    }

    private FolderStepViewModel Folders()
    {
        // A step that has been answered: these tests are about the strip and the entry points.
        Run(_fx.Library.AppState.SetAsync(PocketMusic.Core.Library.Data.AppStateStore.FoldersStepDone, "1"));
        return new FolderStepViewModel(
            _status,
            _fx.Library.AppState,
            new FolderFinder(_fx.Library.Storage, NullLogger<FolderFinder>.Instance),
            _fx.Service,
            _fx.Library.Storage,
            _fx.Data.Files,
            NullLogger<FolderStepViewModel>.Instance);
    }

    private IReadOnlyList<long> Batch(int count)
    {
        var items = Enumerable.Range(1, count).Select(n => new NewImportItem($"{n}.mp3", "content://x/" + n, 10, ImportItemState.Staged, Kind: ImportKind.Audio)).ToList();
        return Run(_fx.Store.CreateBatchAsync(ImportOrigin.Share, items)).ItemIds;
    }

    private bool Refresh()
    {
        Run(_fx.Progress.RefreshAsync());
        return false;
    }

    private static T Run<T>(Task<T> task)
    {
        PumpUntil(() => task.IsCompleted);
        return task.GetAwaiter().GetResult();
    }

    private static void Run(Task task)
    {
        PumpUntil(() => task.IsCompleted);
        task.GetAwaiter().GetResult();
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
    }

    private static void PumpUntil(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < until)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(1);
        }

        Dispatcher.UIThread.RunJobs();
    }
}
