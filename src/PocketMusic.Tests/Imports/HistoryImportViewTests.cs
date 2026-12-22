using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Imports;
using PocketMusic.Tests.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Tests.Imports;

public sealed class HistoryImportViewTests
{
    [Test]
    public void Copy_MatchesTheScenarios()
    {
        var summary = HistoryImportTexts.Summary(new Core.Sources.Imports.PreviewNumbers(12, 1840, 37, 410, 0, 960, 0, 0, false, false));

        Assert.Multiple(() =>
        {
            Assert.That(summary, Is.EqualTo("12 плейлистов · 1\u00A0840 треков найдено · 37 проверьте · 410 нет в коллекции · 960 любимых"));
            Assert.That(HistoryImportTexts.Progress(42_000, 120_000), Is.EqualTo("Разбираем: 42\u00A0000 из ~120\u00A0000 записей"));
            Assert.That(HistoryImportTexts.Progress(0, 0), Is.EqualTo("Читаем файл"), "An empty file in front of the history has nothing to count.");
            Assert.That(HistoryImportTexts.UnrecognizedLines(3), Is.EqualTo("3 строки не распознаны"));
            Assert.That(HistoryImportTexts.FindMissing(410), Is.EqualTo("Найти и скачать недостающее (410)"));
            Assert.That(HistoryImportTexts.Unrecognized, Does.StartWith("Не похоже на выгрузку Spotify, Google Takeout или список треков"));
            Assert.That(HistoryImportTexts.HtmlHistory, Is.EqualTo("История в формате HTML не поддерживается · При выгрузке выберите формат JSON"));
            Assert.That(HistoryImportTexts.UnsafeArchive, Is.EqualTo("Архив повреждён или небезопасен"));
            Assert.That(HistoryImportTexts.Empty, Is.EqualTo("В выгрузке нет музыки для импорта"));
            Assert.That(HistoryImportTexts.AlreadyEverything, Is.EqualTo("Уже импортировано: всё"));
            Assert.That(HistoryImportTexts.Interrupted, Is.EqualTo("Импорт прерван · Начать снова"));
        });
    }

    [AvaloniaTest]
    public async Task Screen_ShowsParsePreviewColumnsEmptyErrorAndResult()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Song", duration: 180_000);
        await library.SeedAsync(2, "Other", "Close", duration: 180_000);
        var model = new HistoryImportViewModel(library.Service);
        var view = new HistoryImportView(model);
        var window = DesignTestApp.Show(view);
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.That(ShellHarness.Find<TextBlock>(window, "ImportPageTitle")!.Text, Is.EqualTo(HistoryImportTexts.SettingsEntry));
            Assert.That(ShellHarness.Find<TextBlock>(window, "SupportedFormats")!.Text, Does.Contain("Поддерживаются:"));
            Assert.That(ShellHarness.Find<Button>(window, "PickFile")!.IsVisible, Is.True);

            var empty = library.File("empty.json", """{"tracks":[]}""");
            await model.OpenFileAsync(empty);
            Dispatcher.UIThread.RunJobs();
            Assert.That(ShellHarness.Find<TextBlock>(window, "ImportSummary")!.Text, Is.EqualTo(HistoryImportTexts.Empty));
            Assert.That(ShellHarness.Find<Button>(window, "Import")!.IsVisible, Is.False);

            var bad = library.File("bad.json", """{"nope":true}""");
            await model.OpenFileAsync(bad);
            Dispatcher.UIThread.RunJobs();
            Assert.That(ShellHarness.Find<TextBlock>(window, "ImportError")!.Text, Is.EqualTo(HistoryImportTexts.Unrecognized));

            var odd = library.File("odd.csv", "col_a,col_b\nKept,Song\n");
            await model.OpenFileAsync(odd);
            Dispatcher.UIThread.RunJobs();
            Assert.That(ShellHarness.Find<TextBlock>(window, "ColumnSample")!.IsVisible, Is.True);
            model.ArtistColumn = 0;
            model.TitleColumn = 1;
            ShellHarness.Find<Button>(window, "ApplyColumns")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            await Wait(model, HistoryImportPhase.Preview);
            Assert.That(ShellHarness.Find<ToggleSwitch>(window, "HeartsSwitch")!.IsChecked, Is.True);
            Assert.That(ShellHarness.Find<ToggleSwitch>(window, "HeartsSwitch")!.OnContent, Is.EqualTo("вкл"));
            Assert.That(ShellHarness.Find<ToggleSwitch>(window, "HeartsSwitch")!.Parent, Is.InstanceOf<Grid>());
            Assert.That(ShellHarness.Find<ToggleSwitch>(window, "WishlistSwitch")!.IsChecked, Is.True);
            var heartSwitch = ShellHarness.Find<ToggleSwitch>(window, "HeartsSwitch")!;
            var heartLabel = ((Grid)heartSwitch.Parent!).Children.OfType<Button>().Single(button => button.Classes.Contains("row"));
            window.UpdateLayout();
            var corner = heartLabel.TranslatePoint(new Point(2, heartLabel.Bounds.Height - 2), window)!.Value;
            DesignControlTests.Tap(window, corner);
            Assert.That(model.Hearts, Is.False);
            DesignControlTests.Tap(window, corner);
            Assert.That(model.Hearts, Is.True);

            var preview = library.File("preview.json", """
                {"playlists":[{"name":"Morning","items":[
                  {"track":{"trackName":"Song","artistName":"Kept"}},
                  {"track":{"trackName":"Gone","artistName":"Nobody"}}
                ]}],"tracks":[{"artist":"Kept","track":"Song"}]}
                """);
            await model.OpenFileAsync(preview);
            Dispatcher.UIThread.RunJobs();
            Assert.That(ShellHarness.Find<TextBlock>(window, "ImportSummary")!.Text, Does.Contain("найдено").And.Contain("нет в коллекции").And.Contain("любим"));
            Assert.That(ShellHarness.Find<Button>(window, "Import")!.IsVisible, Is.True);
            Assert.That(ShellHarness.Find<Button>(window, "Import")!.Classes, Does.Contain("primary"));
            Assert.That(ShellHarness.Find<Button>(window, "CancelImport")!.Content, Is.EqualTo(HistoryImportTexts.Cancel));
            ShellHarness.Find<Button>(window, "CancelImport")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.That(model.Phase, Is.EqualTo(HistoryImportPhase.Intro));
            Assert.That(library.Database.Read(connection => connection.Scalar<long>("SELECT COUNT(*) FROM history_import")), Is.EqualTo(0));

            await model.OpenFileAsync(preview);
            Dispatcher.UIThread.RunJobs();
            await model.ImportAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.That(ShellHarness.Find<TextBlock>(window, "ImportSummary")!.Text, Does.Contain("Добавлено"));
            Assert.That(ShellHarness.Find<Button>(window, "FindMissing")!.IsVisible, Is.True);
            Assert.That(ShellHarness.Find<Button>(window, "FindMissing")!.Content as string, Does.StartWith("Найти и скачать недостающее"));
            Assert.Multiple(() =>
            {
                Assert.That(library.Network.Creations, Is.EqualTo(0));
                Assert.That(model.NetworkCreations, Is.EqualTo(0));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task CancelWhileTheParseMarkerCommitsRemovesIt()
    {
        var markerWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var commit = new ManualResetEventSlim();
        await using var library = await HistoryLibrary.Create(connection =>
        {
            if (connection.Scalar<long>("SELECT COUNT(*) FROM history_import WHERE phase = 'parsing'") == 1
                && markerWritten.TrySetResult() && !commit.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("The test did not release the parse marker.");
        });
        var model = new HistoryImportViewModel(library.Service);
        var window = DesignTestApp.Show(new HistoryImportView(model));
        try
        {
            var path = library.File("StreamingHistory_music_0.json",
                """[{"endTime":"2024-01-02 03:04","artistName":"A","trackName":"T","msPlayed":1}]""");
            var open = model.OpenFileAsync(path);
            try
            {
                await markerWritten.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var cancel = ShellHarness.Find<Button>(window, "CancelParse")!;
                Assert.That(cancel.Content, Is.EqualTo("Отменить"));
                model.CancelParse();
            }
            finally
            {
                commit.Set();
            }

            await open;
            Dispatcher.UIThread.RunJobs();
            Assert.That(model.Phase, Is.EqualTo(HistoryImportPhase.Intro));
            Assert.That(library.Database.Read(connection => connection.Scalar<long>("SELECT COUNT(*) FROM history_import")), Is.Zero);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task RowNames_DoNotReadTheRecordText()
    {
        await using var library = await HistoryLibrary.Create();
        var model = new HistoryImportViewModel(library.Service);
        var window = DesignTestApp.Show(new HistoryImportView(model));
        try
        {
            await model.InitialPastRefresh;
            Dispatcher.UIThread.RunJobs();

            var past = new PastImport(1, "spotify", DateTimeOffset.Parse("2026-12-10T12:00:00Z").ToUnixTimeMilliseconds(), 1, 2, 1, 3, "applied");
            model.Past = [past];
            Dispatcher.UIThread.RunJobs();
            model.AskDelete(1);
            Dispatcher.UIThread.RunJobs();
            model.Phase = HistoryImportPhase.Preview;
            model.Reviews = [new HistoryReviewRow("k", "Тестовый Исполнитель — Утро 1", "Тестовый Исполнитель — Утро 1", "Рассвет", 140_000)];
            Dispatcher.UIThread.RunJobs();
            var names = window.GetVisualDescendants().OfType<Control>()
                .Select(control => AutomationProperties.GetName(control))
                .Where(name => !string.IsNullOrEmpty(name))
                .Append(model.Reviews[0].ToString())
                .Append(past.ToString())
                .ToList();
            Assert.That(names.Any(name => name!.Contains('{')), Is.False);
            Assert.That(ShellHarness.Find<TextBlock>(window, "ReviewExport")!.Text, Does.StartWith("В выгрузке:"));
            Assert.That(ShellHarness.Find<TextBlock>(window, "ReviewCandidate")!.Text, Does.StartWith("В коллекции:").And.Contain("Рассвет").And.Contain("2:20"));
            Assert.That(ShellHarness.Find<TextBlock>(window, "PastImport")!.Text, Does.Contain("плейлист").And.Contain("прослушиван"));
            Assert.That(ShellHarness.Find<TextBlock>(window, "DeleteQuestion")!.Text, Does.Contain("Будут удалены").And.Contain("Треки коллекции останутся"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Reimport_ShowsNothingToReview()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Song", duration: 180_000);
        var model = new HistoryImportViewModel(library.Service);
        var window = DesignTestApp.Show(new HistoryImportView(model));
        try
        {
            var path = library.File("once.json", """[{"endTime":"2024-01-02 03:04","artistName":"Kept","trackName":"Song","msPlayed":180000}]""");
            await model.OpenFileAsync(path);
            Dispatcher.UIThread.RunJobs();
            await model.ImportAsync();
            Dispatcher.UIThread.RunJobs();
            model.Dismiss();
            Dispatcher.UIThread.RunJobs();
            await model.OpenFileAsync(path);
            Dispatcher.UIThread.RunJobs();
            Assert.Multiple(() =>
            {
                Assert.That(model.Phase, Is.EqualTo(HistoryImportPhase.Preview));
                Assert.That(model.Summary, Is.EqualTo(HistoryImportTexts.AlreadyEverything));
                Assert.That(model.Reviews, Is.Empty);
                Assert.That(window.GetVisualDescendants().OfType<Button>().Any(button => button.Name == "ThisOne" && button.IsVisible), Is.False);
                Assert.That(model.DismissOnReturn, Is.False);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void MissingRow_HidesAZeroDuration()
    {
        var row = new TrackRow
        {
            Model = new TrackRowModel("Never Go Back", "Nobody", "", TimeSpan.Zero, UnavailableReason: "Нет в коллекции"),
        };
        var window = DesignTestApp.Show(row);
        try
        {
            Dispatcher.UIThread.RunJobs();
            var times = window.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text).Where(text => text == "0:00");
            Assert.That(times, Is.Empty);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task StalePastRefresh_DoesNotEraseANewerOne()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Song", duration: 180_000);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        HistoryImportViewModel.RefreshPastBarrier = hold.Task;
        try
        {
            var model = new HistoryImportViewModel(library.Service);
            var window = DesignTestApp.Show(new HistoryImportView(model));
            try
            {
                for (var i = 0; i < 30 && HistoryImportViewModel.RefreshPastBarrier is not null; i++)
                {
                    await Task.Delay(20);
                    Dispatcher.UIThread.RunJobs();
                }

                var path = library.File("one.json", """[{"endTime":"2024-01-02 03:04","artistName":"Kept","trackName":"Song","msPlayed":180000}]""");
                await model.OpenFileAsync(path);
                Dispatcher.UIThread.RunJobs();
                await model.ImportAsync();
                Dispatcher.UIThread.RunJobs();
                Assert.That(model.Past, Has.Count.EqualTo(1));
                hold.TrySetResult();
                await Task.Delay(50);
                Dispatcher.UIThread.RunJobs();
                Assert.That(model.Past, Has.Count.EqualTo(1));
                model.Phase = HistoryImportPhase.Intro;
                Dispatcher.UIThread.RunJobs();
                Assert.That(ShellHarness.Find<TextBlock>(window, "PastImport")!.Text, Does.Contain("прослушиван"));
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            HistoryImportViewModel.RefreshPastBarrier = null;
            hold.TrySetResult();
        }
    }

    [Test]
    public void UiUpdatesBeforeTheDispatcher_WaitUntilItIsReady()
    {
        var ran = false;
        UiThread.HoldUntilReady();
        try
        {
            UiThread.Run(() => ran = true);
            Assert.That(ran, Is.False);
            UiThread.MarkReady();
            Assert.That(ran, Is.True);
        }
        finally
        {
            UiThread.MarkReady();
        }
    }

    [AvaloniaTest]
    public async Task ImportThatCannotStart_ShowsTheInterruptedBannerInsteadOfWaitingForEver()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Song", duration: 180_000);
        var model = new HistoryImportViewModel(library.Service);
        var window = DesignTestApp.Show(new HistoryImportView(model));
        try
        {
            await model.OpenFileAsync(library.File("once.json", """[{"endTime":"2024-01-02 03:04","artistName":"Kept","trackName":"Song","msPlayed":180000}]"""));
            Dispatcher.UIThread.RunJobs();
            await library.Writer.ExecuteAsync(connection => connection.Execute(
                "CREATE TRIGGER refuse BEFORE INSERT ON history_import BEGIN SELECT RAISE(ABORT,'disk full'); END"));

            await model.ImportAsync();
            Dispatcher.UIThread.RunJobs();

            Assert.Multiple(() =>
            {
                Assert.That(model.Phase, Is.EqualTo(HistoryImportPhase.Intro));
                Assert.That(ShellHarness.Find<Button>(window, "InterruptedBanner")!.IsVisible, Is.True);
                Assert.That(ShellHarness.Find<Button>(window, "PickFile")!.IsVisible, Is.True);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task ColumnStep_NamesItsListsAndReportsAFileThatIsGone()
    {
        await using var library = await HistoryLibrary.Create();
        var model = new HistoryImportViewModel(library.Service);
        var window = DesignTestApp.Show(new HistoryImportView(model));
        try
        {
            var path = library.File("odd.csv", "col_a,col_b\nKept,Song\n");
            await model.OpenFileAsync(path);
            Dispatcher.UIThread.RunJobs();
            Assert.Multiple(() =>
            {
                Assert.That(AutomationProperties.GetName(ShellHarness.Find<ComboBox>(window, "ArtistColumn")!), Is.EqualTo("Исполнитель"));
                Assert.That(AutomationProperties.GetName(ShellHarness.Find<ComboBox>(window, "TitleColumn")!), Is.EqualTo("Название"));
                Assert.That(window.GetVisualDescendants().OfType<TextBlock>().Where(label => label.IsEffectivelyVisible).Select(label => label.Text),
                    Does.Contain("Исполнитель").And.Contain("Название"));
            });

            File.Delete(path);
            await model.ApplyColumnsAsync();
            Dispatcher.UIThread.RunJobs();

            Assert.That(model.Phase, Is.EqualTo(HistoryImportPhase.Error));
            Assert.That(ShellHarness.Find<TextBlock>(window, "ImportError")!.Text, Is.EqualTo(HistoryImportTexts.ReadFailed));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task CancelInTheColumnStep_LeavesThePageAtOnceAndTheReadingDeletesItsCopy()
    {
        await using var library = await HistoryLibrary.Create();
        var model = new HistoryImportViewModel(library.Service);
        var path = library.File("odd.csv", "col_a,col_b\nKept,Song\n");
        await model.OpenFileAsync(path, deleteAfterRead: true);
        Dispatcher.UIThread.RunJobs();
        Assert.That(model.Phase, Is.EqualTo(HistoryImportPhase.Columns));

        var reading = model.ApplyColumnsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(model.Phase, Is.EqualTo(HistoryImportPhase.Parsing));
            Assert.That(model.ProgressText, Is.EqualTo("Читаем файл"), "Nothing is counted yet.");
        });
        model.CancelParse();
        Assert.That(model.Phase, Is.EqualTo(HistoryImportPhase.Intro));

        await reading;
        Dispatcher.UIThread.RunJobs();
        Assert.Multiple(() =>
        {
            Assert.That(model.Phase, Is.EqualTo(HistoryImportPhase.Intro));
            Assert.That(File.Exists(path), Is.False);
        });
    }

    [AvaloniaTest]
    public async Task WritingAndAFailedRemoval_AreShown()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Song", duration: 180_000);
        var model = new HistoryImportViewModel(library.Service);
        var window = DesignTestApp.Show(new HistoryImportView(model));
        try
        {
            model.Phase = HistoryImportPhase.Applying;
            Dispatcher.UIThread.RunJobs();
            Assert.That(window.GetVisualDescendants().OfType<ProgressBar>().Any(bar => bar.IsEffectivelyVisible), Is.True);

            model.Phase = HistoryImportPhase.Intro;
            await model.OpenFileAsync(library.File("once.json", """[{"endTime":"2024-01-02 03:04","artistName":"Kept","trackName":"Song","msPlayed":180000}]"""));
            Dispatcher.UIThread.RunJobs();
            await model.ImportAsync();
            Dispatcher.UIThread.RunJobs();
            await library.Writer.ExecuteAsync(connection => connection.Execute(
                "CREATE TRIGGER refuse BEFORE DELETE ON play_event BEGIN SELECT RAISE(ABORT,'disk full'); END"));
            model.AskDelete(model.AppliedId);
            await model.ConfirmDeleteAsync();
            Dispatcher.UIThread.RunJobs();

            Assert.That(model.Past, Has.Count.EqualTo(1));
            Assert.That(ShellHarness.Find<TextBlock>(window, "ImportError")!.IsVisible, Is.True);
            Assert.That(model.Message, Is.EqualTo(Resources.Strings.LibActionFailed));
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task Wait(HistoryImportViewModel model, HistoryImportPhase phase)
    {
        for (var i = 0; i < 50 && model.Phase != phase; i++)
        {
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
        }
    }

}
