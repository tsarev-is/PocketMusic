using Avalonia.Interactivity;
using PocketMusic.Tests.Shell;
using PocketMusic.Home;
using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Background;
using PocketMusic.Core.DataSafety.Migrations;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Health;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;
using static PocketMusic.Tests.Settings.SettingsViewTests;

namespace PocketMusic.Tests.Health;

/// <summary>
/// The screens of «Здоровье библиотеки»: the report in its states, a category list, the group of duplicates and the tag editors.
/// </summary>
public sealed class HealthViewTests
{
    [AvaloniaTest]
    public async Task AnEmptyLibrarySaysSoAndOffersToAddFiles()
    {
        await using var library = await TempLibrary.CreateAsync();
        using var fixture = new Fixture(library);
        var view = new HealthReportView(fixture.Report());
        var window = DesignTestApp.Show(view);
        try
        {
            await fixture.SettleAsync();
            Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("В библиотеке пока нет треков"));
            view.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Добавить файлы").Command!.Execute(null);
            Assert.That(fixture.Navigation.Calls, Is.EqualTo(new[] { "add-files" }));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task TheTidyRowTellsWhetherTheLibraryIsInOrder_AndStartsTheWork()
    {
        await using var rig = await AlbumRig.CreateAsync();
        await rig.AddAsync("Music/song.mp3", AlbumRig.Songs(1)[0], recognized: false);
        using var fixture = new Fixture(rig.Library);
        var runner = new Background.BackgroundProcessesTests.Runner();
        var switches = new BackgroundSwitches(new MemorySettings()) { Tidy = false };
        using var messages = new SnackbarQueue(TimeProvider.System, new DesignBehaviorTests.Timeout(60));
        var background = new BackgroundSettingsViewModel(switches, new BackgroundProcesses(runner, new Acquisition.FakeNetwork(), new FakePlaying()), messages,
            new Core.Metadata.Outbound.ExternalServices(new MemorySettings()));
        var view = new HealthReportView(fixture.Report(background));
        var window = DesignTestApp.Show(view);
        try
        {
            await fixture.SettleAsync();
            SettingsRow Row() => view.GetVisualDescendants().OfType<SettingsRow>().Single(row => row.Name == "HealthTidy");
            Button Start() => view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "HealthTidyStart");
            Assert.That((Row().Description, Start().Content), Is.EqualTo((HealthTexts.Tidy(HealthTidyState.Off), "Включить")));

            Start().RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await fixture.SettleAsync();
            Assert.That((switches.Tidy, runner.Started.Single()), Is.EqualTo((true, BackgroundProcess.Tidy)));
            Assert.That((Row().Description, Start().Content), Is.EqualTo((HealthTexts.Tidy(HealthTidyState.Due), "Разобрать")),
                "the folder of the track was not looked at yet");

            await rig.PassAsync();
            await fixture.ReloadAsync();
            Assert.That((Row().Description, Start().IsVisible), Is.EqualTo((HealthTexts.Tidy(HealthTidyState.Tidy), false)));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task TheHealthHeaderOnlyReservesScanSpaceWhileScanning()
    {
        await using var shell = PocketMusic.Tests.Shell.ShellHarness.Create(tracks: 0);
        await shell.Library.TrackAsync("Song");
        using var fixture = new Fixture(shell.Library);
        shell.Navigator.Pages.Register<HealthReportRef>(_ => fixture.Report(), m => new HealthReportView((HealthReportViewModel)m));
        shell.Navigator.Open(new HealthReportRef());
        shell.View.FinishTransitions();
        await fixture.SettleAsync();
        shell.Pump();
        var report = shell.View.GetVisualDescendants().OfType<HealthReportView>().Single();
        var header = report.GetVisualDescendants().OfType<RootHeader>().Single();
        var rows = Places(report);
        Assert.That(rows, Has.Count.EqualTo(12));
        Assert.That(header.StatusSlot.Bounds.Height, Is.Zero);
        shell.Shell.ScanStatus.Text = "Сканирование: 10 из ~100";
        shell.Shell.ScanStatus.IsVisible = true;
        shell.Pump();
        Assert.That(header.StatusSlot.Bounds.Height, Is.Positive);
        Assert.That(Places(report), Is.EqualTo(rows));
        shell.Shell.ScanStatus.IsVisible = false;
        shell.Pump();
        Assert.That(header.StatusSlot.Bounds.Height, Is.Zero);
        Assert.That(Places(report), Is.EqualTo(rows));
    }

    [AvaloniaTest]
    public async Task ProblemsComeFirstOkCategoriesLastAndATouchOpensTheList()
    {
        await using var library = await TempLibrary.CreateAsync();
        var good = await library.TrackAsync("Good");
        var broken = await library.TrackAsync("Broken");
        await library.AnalysedAsync(good.File);
        await library.AnalysedAsync(broken.File, state: "failed");
        await LyricsCheckedAsync(library);
        using var fixture = new Fixture(library);
        var view = new HealthReportView(fixture.Report());
        var window = DesignTestApp.Show(view);
        try
        {
            await fixture.SettleAsync();
            window.UpdateLayout();
            var header = view.GetVisualDescendants().OfType<RootHeader>().Single();
            var gap = Places(view).First().Top - header.TranslatePoint(new Point(0, header.Bounds.Height), view)!.Value.Y;
            Assert.That(gap, Is.InRange(0, 12), "only the page margin separates the report from its header");
            Assert.That(view.GetVisualDescendants().OfType<SettingsCard>().Single().Children, Has.Count.EqualTo(12));
            var first = Row(view, "Без обложки");
            var description = VisibleText(first).Single(t => t.Text == first.Description);
            var count = VisibleText(first).Single(t => t.Text == first.Value);
            var end = description.TranslatePoint(new Point(description.Bounds.Width, 0), first)!.Value.X;
            Assert.That(count.TranslatePoint(default, first)!.Value.X - end, Is.InRange(0, 16));
            var names = Names(view).ToList();
            Assert.Multiple(() =>
            {
                Assert.That(names.Take(2), Is.EqualTo(new[] { "Без обложки, 1 альбом", "Битые файлы, 1 файл" }), "one phrase for TalkBack");
                Assert.That(names.Skip(2), Has.All.Contains(", В порядке"));
                Assert.That(names, Has.Count.EqualTo(12));
                Assert.That(VisibleText(view).Any(t => t.Text?.StartsWith("Анализ библиотеки", StringComparison.Ordinal) == true), Is.False,
                    "the analysis is complete");
                Assert.That(AnalysisLine(view).Text, Is.Empty, "the place of the line has no text: TalkBack would stop on it and say «Space»");
            });

            Click((Button)Row(view, "Битые файлы").FocusTarget);
            Assert.That(fixture.Navigation.Opened, Is.EqualTo(new NavRef[] { new HealthCategoryRef(HealthCategory.Broken) }));
        }
        finally { window.Close(); }
    }

    private static TextBlock AnalysisLine(Control view) =>
        view.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Name == "HealthAnalysisLine");

    [AvaloniaTest]
    public async Task TheFirstOpenOfTheProcessMovesNothing_WithProblemsOnTopAndTheAnalysisLine([Values(1, 2)] int font)
    {
        await using var library = await TempLibrary.CreateAsync();
        var done = await library.TrackAsync("Done");
        var broken = await library.TrackAsync("Broken");
        await library.TrackAsync("Untagged", artist: null);
        await library.TrackAsync("Pending");
        await library.AnalysedAsync(done.File);
        await library.AnalysedAsync(broken.File, state: "failed");
        using var fixture = new Fixture(library) { Wait = "ждёт, пока телефон остынет" };

        // No report was read in this process: the skeletons cannot take the order of the last one.
        HealthReportView.ForgetLast();
        var model = fixture.Report();
        var pending = new TaskCompletionSource<HealthReport>();
        model.ReadOverride = () => pending.Task;
        var view = new HealthReportView(model);
        var window = DesignTestApp.Show(view, font: font == 1 ? null : new DesignControlTests.Font(font));
        try
        {
            Dispatcher.UIThread.RunJobs();
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(150));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.That(view.GetVisualDescendants().OfType<Skeleton>().Count(s => s.IsEffectivelyVisible), Is.EqualTo(12));
            Assert.That(AnalysisLine(view).Text, Is.Empty, "the kept place of the line is silent");
            var skeletons = Places(view);

            model.ReadOverride = null;
            pending.SetResult(await new HealthQueries(library.Database).ReadReportAsync());
            await fixture.SettleAsync();
            window.UpdateLayout();
            var rows = Places(view);
            Assert.Multiple(() =>
            {
                Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("Анализ библиотеки: 2 из 4, ждёт, пока телефон остынет"));
                Assert.That(rows.Select(r => r.Name), Is.Not.EqualTo(skeletons.Select(r => r.Name)), "the problems moved to the top: not the order of the skeletons");
                Assert.That(rows.Select(r => r.Top), Is.EqualTo(skeletons.Select(r => r.Top)).Within(0.5), "no row moves after the count");
                Assert.That(rows.Select(r => r.Height), Is.EqualTo(skeletons.Select(r => r.Height)).Within(0.5), "the rows keep their height");
            });
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task WhileTheAnalysisRunsTheChecksSayHowFarTheyAreAndWhyTheyWait()
    {
        await using var library = await TempLibrary.CreateAsync();
        var done = await library.TrackAsync("Done");
        await library.TrackAsync("Pending");
        await library.AnalysedAsync(done.File);
        using var fixture = new Fixture(library) { Wait = "ждёт зарядки" };
        var view = new HealthReportView(fixture.Report());
        var window = DesignTestApp.Show(view);
        try
        {
            await fixture.SettleAsync();
            Assert.Multiple(() =>
            {
                Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("Анализ библиотеки: 1 из 2, ждёт зарядки"));
                Assert.That(Row(view, "Возможные дубликаты").Value, Is.EqualTo("проверено 1 из 2"), "even with nothing found, not «В порядке»");
            });

            fixture.Wait = null;
            await fixture.ReloadAsync();
            Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("Анализ библиотеки: 1 из 2, часть проверок ещё не готова"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task AListThatCannotBeReadAtFirst_OffersToTryAgain()
    {
        await using var library = await TempLibrary.CreateAsync();
        await library.TrackAsync("Song");
        using var fixture = new Fixture(library);
        var model = fixture.Category(HealthCategory.NoCover);
        model.ReadOverride = () => Task.FromException<IReadOnlyList<HealthItem>>(new InvalidOperationException("closed"));
        var view = new HealthCategoryView(model);
        var window = DesignTestApp.Show(view);
        try
        {
            await fixture.SettleAsync();
            Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("Не удалось прочитать данные."));
            Assert.That(fixture.Messages.Current, Is.Null, "the page says it, not a message that goes away");

            model.ReadOverride = null;
            view.GetVisualDescendants().OfType<ErrorState>().Single().GetVisualDescendants().OfType<Button>().Single().Command!.Execute(null);
            await fixture.SettleAsync();
            Assert.That(view.GetVisualDescendants().OfType<ErrorState>(), Is.Empty);
            Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("Album"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task ASlowCountShowsSkeletonsOfTheSameRowsAndAFailureOffersRetry()
    {
        await using var library = await TempLibrary.CreateAsync();
        await library.TrackAsync("Song");
        using var fixture = new Fixture(library);

        // An earlier open of the report in this process: the skeletons take its order.
        await fixture.Report().LoadAsync();
        var model = fixture.Report();
        var pending = new TaskCompletionSource<HealthReport>();
        var reads = 0;
        model.ReadOverride = () =>
        {
            reads++;
            return pending.Task;
        };
        var view = new HealthReportView(model);
        var window = DesignTestApp.Show(view);
        try
        {
            // The clock stands still between the steps: the queued work runs, and the skeletons come exactly at 150 ms.
            Dispatcher.UIThread.RunJobs();
            Assert.That(reads, Is.EqualTo(1), "the read started with the screen");
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(149));
            Dispatcher.UIThread.RunJobs();
            Assert.That(view.GetVisualDescendants().OfType<Skeleton>().Count(s => s.IsEffectivelyVisible), Is.Zero, "nothing flashes before 150 ms");
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(1));
            Dispatcher.UIThread.RunJobs();
            Assert.That(view.GetVisualDescendants().OfType<Skeleton>().Count(s => s.IsEffectivelyVisible), Is.EqualTo(12), "the skeletons at 150 ms");
            window.UpdateLayout();
            var skeletons = Places(view);

            model.ReadOverride = null;
            pending.SetResult(await new HealthQueries(library.Database).ReadReportAsync());
            await fixture.SettleAsync();
            window.UpdateLayout();
            var rows = Places(view);
            Assert.Multiple(() =>
            {
                Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("Анализ библиотеки: 0 из 1, часть проверок ещё не готова"));
                Assert.That(rows.Select(r => r.Name), Is.EqualTo(skeletons.Select(r => r.Name)), "the skeletons stood in the order of the rows");
                Assert.That(rows.Select(r => r.Top), Is.EqualTo(skeletons.Select(r => r.Top)).Within(0.5), "no row moves after the count");
                Assert.That(rows.Select(r => r.Height), Is.EqualTo(skeletons.Select(r => r.Height)).Within(0.5), "the rows keep their height");
            });

            var failing = fixture.Report();
            failing.ReadOverride = () => Task.FromException<HealthReport>(new InvalidOperationException("closed"));
            var error = new HealthReportView(failing);
            window.Content = error;
            await fixture.SettleAsync();
            Assert.That(VisibleText(error).Select(t => t.Text), Does.Contain("Не удалось собрать отчёт"));
            failing.ReadOverride = null;
            error.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Повторить").Command!.Execute(null);
            await fixture.SettleAsync();
            Assert.That(Names(error).ToList(), Has.Count.EqualTo(12));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task ReopeningAfterAnalysisFinishesKeepsTheSkeletonsAtTheRowPositions()
    {
        await using var library = await TempLibrary.CreateAsync();
        var track = await library.TrackAsync("Song");
        using var fixture = new Fixture(library);
        await fixture.Report().LoadAsync();
        await library.AnalysedAsync(track.File);
        await fixture.Report().LoadAsync();
        var model = fixture.Report();
        var pending = new TaskCompletionSource<HealthReport>();
        model.ReadOverride = () => pending.Task;
        var view = new HealthReportView(model);
        var window = DesignTestApp.Show(view);
        try
        {
            Dispatcher.UIThread.RunJobs();
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(150));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.That(model.ShowSkeleton, Is.True);
            var skeletons = Places(view);
            Assert.That(skeletons, Has.Count.EqualTo(12));
            pending.SetResult(await new HealthQueries(library.Database).ReadReportAsync());
            await fixture.SettleAsync();
            window.UpdateLayout();
            Assert.That(model.AnalysisLine, Is.Null);
            Assert.That(Places(view).Select(r => r.Top), Is.EqualTo(skeletons.Select(r => r.Top)).Within(0.5));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task TheSkeletonsStayUntilTheRowsTakeTheirPlace()
    {
        await using var library = await TempLibrary.CreateAsync();
        await library.TrackAsync("Song");
        using var fixture = new Fixture(library);
        var model = fixture.Report();
        var pending = new TaskCompletionSource<HealthReport>();
        model.ReadOverride = () => pending.Task;
        var view = new HealthReportView(model);
        var window = DesignTestApp.Show(view);
        try
        {
            Dispatcher.UIThread.RunJobs();
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(150));
            Dispatcher.UIThread.RunJobs();
            Assert.That(model.ShowSkeleton, Is.True);

            // On the emulator the page stood empty for about 150 ms: the skeletons went as soon as the counts came, before the rows.
            var blank = new List<string>();
            model.PropertyChanged += (_, e) =>
            {
                if (model.State == HealthReportState.Loading && !model.ShowSkeleton)
                {
                    blank.Add(e.PropertyName ?? string.Empty);
                }
            };
            model.ReadOverride = null;
            pending.SetResult(await new HealthQueries(library.Database).ReadReportAsync());
            await fixture.SettleAsync();
            Assert.Multiple(() =>
            {
                Assert.That(blank, Is.Empty, "the page never stands empty between the skeletons and the rows");
                Assert.That(model.State, Is.EqualTo(HealthReportState.Data));
                Assert.That(model.ShowSkeleton, Is.False);
            });
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task ACleanLibraryHasOneLineAndNoButtons()
    {
        await using var library = await TempLibrary.CreateAsync();
        var song = await library.TrackAsync("Song");
        await library.AnalysedAsync(song.File);
        await library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO artwork (id, sha256, source_kind, source_path, mime) VALUES (1, 'a', 'folder', '/x/cover.jpg', 'image/jpeg');
            UPDATE release SET artwork_id = 1;
            """));
        await LyricsCheckedAsync(library);
        using var fixture = new Fixture(library);
        var view = new HealthReportView(fixture.Report());
        var window = DesignTestApp.Show(view);
        try
        {
            await fixture.SettleAsync();
            Assert.Multiple(() =>
            {
                Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("Проблем не найдено").And.Contain("Теги, обложки, файлы и тексты проверены"));
                Assert.That(Visible<SettingsRow>(view), Is.Empty);
                Assert.That(view.GetVisualDescendants().OfType<Button>().Count(b => b.IsEffectivelyVisible && b.Name != "SettingsBackButton"), Is.Zero);
            });
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task AFixedProblemIsGoneFromTheCountWhenTheOwnerComesBack()
    {
        await using var library = await TempLibrary.CreateAsync();
        AudioFiles.Copy("audio.wma", library.Lib("Artist - Song.wma"));
        AudioFiles.Tagged(library.Lib("Artist - Track.mp3"), title: "Track", artist: "Artist");
        await library.ScanAsync();
        using var fixture = new Fixture(library);
        var report = fixture.Report();
        var view = new HealthReportView(report);
        var window = DesignTestApp.Show(view);
        try
        {
            await fixture.SettleAsync();
            Assert.That(Row(view, "Неподдерживаемые форматы").Value, Is.EqualTo("1"));

            var category = fixture.Category(HealthCategory.Unsupported);
            await category.LoadAsync();
            await category.HideAsync(category.Items.Single());
            fixture.Clock.Advance(TimeSpan.FromSeconds(1));
            await fixture.SettleAsync();

            Assert.That(Row(view, "Неподдерживаемые форматы").Value, Is.EqualTo("В порядке"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task TheOwnerChoosesAnEditionForScatteredTracksAndTakesTheAlbumBack()
    {
        await using var rig = await AlbumRig.CreateAsync();
        rig.Knows("twice", "Twice", AlbumRig.Artist, ("short", "2001", [AlbumRig.Songs(3, "two")]), ("long", "2005", [AlbumRig.Songs(5, "two")]));
        var songs = AlbumRig.Songs(5, "two");
        var first = await rig.AddAsync("Mess/a.mp3", songs[0]);
        await rig.AddAsync("Mess/b.mp3", songs[1]);
        await rig.PassAsync();
        using var fixture = new Fixture(rig.Library);
        var view = new HealthCategoryView(fixture.Category(HealthCategory.ScatteredAlbums, albums: rig.Albums));
        var sheets = new SheetHost { Page = view };
        var window = DesignTestApp.Show(sheets);
        try
        {
            await fixture.SettleAsync();
            Assert.That(Row(view, "Twice").Description, Is.EqualTo("Brad Sucks · Подходит несколько изданий"));

            // «Оставить как есть» is undone from the message.
            Click(ButtonNamed(view, "Действия, Twice"));
            Click(ButtonNamed(sheets, "Оставить как есть"));
            await fixture.SettleAsync();
            Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("В порядке"));
            fixture.Messages.Activate(fixture.Messages.Current!);
            await fixture.SettleAsync();

            Click((Button)Row(view, "Twice").FocusTarget);
            var rows = sheets.GetVisualDescendants().OfType<SettingsRow>().Where(row => row.Name?.StartsWith("AlbumEdition", StringComparison.Ordinal) == true).ToList();
            Assert.That(rows.Select(row => (row.Description, row.IsOn)), Is.EqualTo(new[] { ("2001 · US · есть 2 из 3", (bool?)true), ("2005 · US · есть 2 из 5", false) }));
            Click((Button)rows[1].FocusTarget);
            Assert.That(rows.Select(row => row.IsOn), Is.EqualTo(new bool?[] { false, true }));
            Click(ButtonNamed(sheets, "Собрать альбом"));
            await fixture.SettleAsync();
            Assert.Multiple(() =>
            {
                Assert.That(rig.Relative(first), Is.EqualTo("Brad Sucks/2005 - Twice/01 - two song A.mp3"));
                Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("В порядке"));
            });
        }
        finally { window.Close(); }

        view = new HealthCategoryView(fixture.Category(HealthCategory.AutoFixed, albums: rig.Albums));
        sheets = new SheetHost { Page = view };
        window = DesignTestApp.Show(sheets);
        try
        {
            await fixture.SettleAsync();
            Assert.That(Row(view, "Twice").Description, Is.EqualTo("Brad Sucks · Собран из разбросанных треков: 2 из 5"));

            rig.Rig.Playing.Play(first.Track);
            Click(ButtonNamed(view, "Действия, Twice"));
            Click(ButtonNamed(sheets, "Вернуть как было"));
            await fixture.SettleAsync();
            Assert.That(rig.PathOf(first), Is.Not.EqualTo(first.Path));

            rig.Rig.Playing.Release();
            Click(ButtonNamed(view, "Действия, Twice"));
            Click(ButtonNamed(sheets, "Вернуть как было"));
            await fixture.SettleAsync();
            Assert.That(rig.PathOf(first), Is.EqualTo(first.Path));
            Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("В порядке"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task CopiesTheAppJoinedAreListedAndPutBack()
    {
        await using var library = await TempLibrary.CreateAsync();
        var kept = await library.TrackAsync("Song", album: "A");
        var spare = await library.TrackAsync("Song", album: "B");
        using var fixture = new Fixture(library);
        var merger = new DuplicateMerger(library.Writer, library.Events, fixture.Signals, library.Time);
        await new DuplicateCopies(library.Writer, merger, new FakePlaying(), fixture.Signals, library.Log.For<DuplicateCopies>()).RunAsync(() => true, default);
        var view = new HealthCategoryView(fixture.Category(HealthCategory.AutoFixed));
        var sheets = new SheetHost { Page = view };
        var window = DesignTestApp.Show(sheets);
        try
        {
            await fixture.SettleAsync();
            Assert.That(Row(view, "Song").Description, Is.EqualTo("Artist · Две копии стали одной, лишняя в корзине"));

            Click(ButtonNamed(view, "Действия, Song"));
            Click(ButtonNamed(sheets, "Вернуть как было"));
            await fixture.SettleAsync();
            Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("В порядке"));
            Assert.That(library.Read(c => c.Scalar<long>("SELECT count(*) FROM track WHERE state = 'active'")), Is.EqualTo(2));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task AComputerShowsTheCopiesFoundByTheirNamesAndNothingThatWaitsForTheAnalysis()
    {
        await using var library = await TempLibrary.CreateAsync();
        await library.TrackAsync("Song", album: "A");
        await library.TrackAsync("Song", album: "B");
        using var fixture = new Fixture(library);
        HostFeatures.Current = new(IsPhone: false, AnalyzesMusic: false);
        var report = fixture.Report();
        var view = new HealthReportView(report);
        var window = DesignTestApp.Show(view);
        try
        {
            await fixture.SettleAsync();
            Assert.That(Row(view, "Возможные дубликаты").Value, Is.EqualTo("2"));
            Assert.That(report.Rows.Select(row => row.Count.Category), Does.Not.Contain(HealthCategory.Upscale).And.Not.Contain(HealthCategory.Broken));
            Assert.That(report.AnalysisLine, Is.Null);
        }
        finally
        {
            window.Close();
            HostFeatures.Current = new();
        }
    }

    [AvaloniaTest]
    public async Task HomeOpenedBeforeTheDatabaseIsReadyAsksOnceItIs()
    {
        await using var library = await TempLibrary.CreateAsync();
        var database = new LibraryDatabase(library.Database.Path + ".new");
        await using var writer = new LibraryDbWriter(database, NullLogger<LibraryDbWriter>.Instance);
        var questions = new LibraryQuestionsViewModel(new HealthQueries(database), writer, new HealthSignals(), library.Events, new MemorySettings(),
            new ShellNavigator(new PageRegistry()), TimeProvider.System, NullLogger<LibraryQuestionsViewModel>.Instance);

        var read = questions.ReadAsync();
        Assert.That(read.IsCompleted, Is.False, "there are no tables yet");
        await writer.MigrateAsync(new MigrationRunner(DataSafety.TestSchema.Migrations()), afterMigration: c => c.Execute(
            "INSERT INTO album_change (kind, state, cohort, title, matched, total, created_at, updated_at) VALUES ('regroup', 'offer', 'k', 'Twice', 2, 5, 1, 1)"));
        await read;

        ShellHarness.PumpUntil(() => questions.IsOffered);
    }

    [AvaloniaTest]
    public async Task HomeAsksWhatTheAppDoesNotDecideUntilItIsPutOff()
    {
        await using var library = await TempLibrary.CreateAsync();
        using var fixture = new Fixture(library);
        var settings = new MemorySettings();
        LibraryQuestionsViewModel Questions() => new(library.Queries(), library.Writer, fixture.Signals, library.Events, settings, new ShellNavigator(new PageRegistry()), TimeProvider.System,
            NullLogger<LibraryQuestionsViewModel>.Instance);
        using var home = new HomeViewModel(new FakeHomeSource(), new ShellNavigator(new PageRegistry()), questions: Questions());
        var window = DesignTestApp.Show(new HomeView(home));
        try
        {
            var card = ShellHarness.Find<Border>(window, "LibraryQuestions")!;
            Assert.That(card.IsVisible, Is.False, "nothing to decide");

            await OfferAsync(await library.TrackAsync("Гранит", album: "A"), await library.TrackAsync("Гранит", album: "B"));
            ShellHarness.PumpUntil(() => card.IsVisible);
            Assert.That(Texts(), Is.SupersetOf(new[] { "Две копии одной песни?",
                "«Гранит», похоже, есть в библиотеке не один раз. Послушайте и выберите, какую копию оставить", "Посмотреть", "Позже" }));

            ShellHarness.Find<Button>(card, "LibraryQuestionsLater")!.RaiseEvent(new(Button.ClickEvent));
            Assert.That(card.IsVisible, Is.False);
            var restarted = Questions();
            await restarted.ReadAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.That(restarted.IsOffered, Is.False, "the answer outlives a restart");

            await library.Writer.ExecuteAsync(c => c.Execute(
                "INSERT INTO album_change (kind, state, cohort, title, matched, total, created_at, updated_at) VALUES ('regroup', 'offer', 'k', 'Twice', 2, 5, 1, 1)"));
            fixture.Signals.Raise();
            ShellHarness.PumpUntil(() => card.IsVisible);
            Assert.That(Texts(), Is.SupersetOf(new[] { "Библиотеке нужно ваше решение", "Возможные дубликаты: 1 · Несобранные альбомы: 1" }));
        }
        finally { window.Close(); }

        async Task OfferAsync((long Track, long File) a, (long Track, long File) b)
        {
            await library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO duplicate_offer (track_id, group_id) VALUES (@a, @a), (@b, @a)", ("@a", a.Track), ("@b", b.Track)));
            fixture.Signals.Raise();
        }

        string[] Texts() => [.. ShellHarness.Find<Border>(window, "LibraryQuestions")!.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? "")];
    }

    // The green check of the work the app does by itself stood over a report that did not say what Home was asking about.
    [AvaloniaTest]
    public async Task TheReportTellsWhatWaitsForTheOwnerAndTheCardOfHomeLeavesOnceItIsDecided()
    {
        await using var library = await TempLibrary.CreateAsync();
        using var fixture = new Fixture(library);
        var one = await library.TrackAsync("Гранит", album: "A");
        var two = await library.TrackAsync("Гранит", album: "B");
        await library.Writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO duplicate_offer (track_id, group_id) VALUES (@a, @a), (@b, @a)", ("@a", one.Track), ("@b", two.Track));
            c.Execute("INSERT INTO album_change (kind, state, cohort, title, matched, total, created_at, updated_at) VALUES ('regroup', 'offer', 'k', 'Twice', 2, 5, 1, 1)");
        });
        var questions = new LibraryQuestionsViewModel(library.Queries(), library.Writer, fixture.Signals, library.Events, new MemorySettings(), new ShellNavigator(new PageRegistry()),
            TimeProvider.System, NullLogger<LibraryQuestionsViewModel>.Instance);
        await questions.ReadAsync();
        ShellHarness.PumpUntil(() => questions.IsOffered);
        var report = fixture.Report();
        var view = new HealthReportView(report);
        var window = DesignTestApp.Show(view);
        try
        {
            await fixture.SettleAsync();
            Assert.That(Asked(), Is.EqualTo(new[] { ("Возможные дубликаты", "1", "Послушайте копии и выберите, какую оставить"),
                ("Несобранные альбомы", "1", "Выберите издание, и приложение соберёт альбом") }));
            Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("Нужно ваше решение"));
            Assert.That(report.Rows.Select(row => row.Count.Category), Does.Not.Contain(HealthCategory.Duplicates).And.Not.Contain(HealthCategory.ScatteredAlbums), "each stands once");

            await library.Writer.ExecuteAsync(c => c.Execute("UPDATE album_change SET state = 'cancelled'"));
            await fixture.ReloadAsync();
            Assert.That(Asked().Select(row => row.Item1), Is.EqualTo(new[] { "Возможные дубликаты" }));

            await fixture.Category(HealthCategory.Duplicates).SeparateAsync((await library.Queries().ReadDuplicatesAsync()).Single());
            await fixture.ReloadAsync();
            Assert.That(Asked(), Is.Empty);
            Assert.That(VisibleText(view).Select(t => t.Text), Does.Not.Contain("Нужно ваше решение"));
            await questions.ReadAsync();
            ShellHarness.PumpUntil(() => !questions.IsOffered);
        }
        finally { window.Close(); }

        (string, string?, string?)[] Asked() => [.. view.GetVisualDescendants().OfType<SettingsCard>().Where(card => card.Name == "HealthAsked")
            .SelectMany(card => card.Children.OfType<SettingsRow>()).Select(row => (row.Label, row.Value, row.Description))];
    }

    [AvaloniaTest]
    public async Task TheListOfCopiesPutsTheQuestionsFirstAndSaysWhichMayStay()
    {
        await using var library = await TempLibrary.CreateAsync();
        var album = await library.TrackAsync("Hit", album: "Album");
        var best = await library.TrackAsync("Hit", album: "The Best");
        await library.TrackAsync("Of the album", album: "Album");
        await library.TrackAsync("Of the best", album: "The Best");
        await library.AnalysedAsync(album.File, fingerprint: HealthSupport.Fingerprint(1), durationMs: 200_000);
        await library.AnalysedAsync(best.File, fingerprint: HealthSupport.Fingerprint(1), durationMs: 200_900);
        await library.TrackAsync("Zwei", album: "One");
        await library.TrackAsync("Zwei", album: "Two");
        using var fixture = new Fixture(library);
        var view = new HealthCategoryView(fixture.Category(HealthCategory.Duplicates));
        var window = DesignTestApp.Show(new SheetHost { Page = view });
        try
        {
            await fixture.SettleAsync();
            Assert.That(VisibleText(view).Select(t => t.Text).Where(t => t is "Нужно ваше решение" or "Zwei" or "Можно оставить как есть" or "Hit"),
                Is.EqualTo(new[] { "Нужно ваше решение", "Zwei", "Можно оставить как есть", "Hit" }));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task UnsupportedRowsFindACopyByTheFileNameAndHideWithUndo()
    {
        await using var library = await TempLibrary.CreateAsync();
        AudioFiles.Copy("audio.wma", library.Lib("Artist - Song.ape"));
        await library.ScanAsync();
        using var fixture = new Fixture(library);
        var model = fixture.Category(HealthCategory.Unsupported);
        var view = new HealthCategoryView(model);
        var sheets = new SheetHost { Page = view };
        var window = DesignTestApp.Show(sheets);
        try
        {
            await fixture.SettleAsync();
            var row = Row(view, "Artist - Song.ape");
            Assert.That(row.Description, Is.EqualTo("Music/\u2060PocketMusic/Library · WMA · 6,8 КБ"), "the folder from the collection, not the storage root");
            Click(ButtonNamed(view, "Действия, Artist - Song.ape"));
            Click(ButtonNamed(sheets, "Найти копию"));
            Assert.That(fixture.Navigation.Calls, Is.EqualTo(new[] { "find:Artist Song" }));

            Click(ButtonNamed(view, "Действия, Artist - Song.ape"));
            Click(ButtonNamed(sheets, "Не показывать"));
            await fixture.SettleAsync();
            Assert.Multiple(() =>
            {
                Assert.That(fixture.Messages.Current?.Text, Is.EqualTo("Скрыто из отчёта"));
                Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("В порядке"));
            });

            fixture.Messages.Activate(fixture.Messages.Current!);
            await fixture.SettleAsync();
            Assert.That(Names(view).Count(name => name!.StartsWith("Artist - Song.ape", StringComparison.Ordinal)), Is.EqualTo(1));
        }
        finally { window.Close(); }
    }

    [TestCase("/storage/emulated/0/Music/PocketMusic/Inbox/PM/pcm 10.wav", "Music/⁠PocketMusic/Inbox/PM")]
    [TestCase("/storage/emulated/0/Music/PocketMusic/song.ape", "Music/⁠PocketMusic")]
    [TestCase("/storage/emulated/0/Music/PocketMusicOld/song.ape", "/storage/emulated/0/Music/PocketMusicOld")]
    [TestCase("/tmp/root/Library/song.ape", "/tmp/root/Library")]
    public void AFileWithoutATrackShowsItsFolderFromTheCollection(string path, string folder)
    {
        // On the emulator the rows showed «/storage/emulated/0/Music/PocketMusic/Inbox/.../pcm 10.wav» under the name «pcm 10.wav».
        Assert.That(HealthCategoryView.Folder(path), Is.EqualTo(folder));
    }

    [TestCase("/storage/emulated/0/Music/PocketMusic/Library/PM/Set 012/copy 2 - Snow ocean.m4a", "Music/⁠PocketMusic/Library/PM/Set 012/copy 2 - Snow ocean.m4a")]
    [TestCase("/storage/emulated/0/Download/song.mp3", "/storage/emulated/0/Download/song.mp3")]
    public void ACopyOfADuplicateShowsItsPathFromTheCollection(string path, string shown)
    {
        // On the emulator «Возможно, это одно и то же» showed «/storage/emulated/0/Music/PocketMusic/...» under each copy.
        Assert.That(HealthCategoryView.InCollection(path), Is.EqualTo(shown));
    }

    [AvaloniaTest]
    public async Task BrokenRowsSayWhy_AFileWithoutATrackIsSearchedForAndTrashed_AndARowBeingCheckedStays()
    {
        await using var library = await TempLibrary.CreateAsync();
        var path = AudioFiles.Copy("truncated.mp3", library.Lib("Folder", "Artist - Song.mp3"));
        await library.ScanAsync();
        var broken = await library.TrackAsync("Broken");
        await library.AnalysedAsync(broken.File, state: "failed");
        using var fixture = new Fixture(library);
        var analysis = new PocketMusic.Core.Analysis.AnalysisStore(library.Writer, library.Time, library.Events);
        var fixes = new HealthFixes(library.Writer, library.Commands, null, analysis, null, new Acquisition.FakeNetwork(), library.Time,
            signals: fixture.Signals, scanner: library.Scanner, files: new PocketMusic.Core.Platform.LocalFileSystem(),
            directories: new PocketMusic.Core.Platform.AppDirectories(Path.Combine(library.Root, "files"), Path.Combine(library.Root, "nobackup")));
        var model = fixture.Category(HealthCategory.Broken, fixes: fixes);
        var view = new HealthCategoryView(model);
        var sheets = new SheetHost { Page = view };
        var window = DesignTestApp.Show(sheets);
        try
        {
            await fixture.SettleAsync();
            Assert.Multiple(() =>
            {
                Assert.That(Row(view, "Broken").Description, Does.Contain("Файл не декодируется"));
                Assert.That(Row(view, "Artist - Song.mp3").Description, Is.EqualTo("Music/\u2060PocketMusic/Library/Folder · Файл не декодируется"));
            });

            // «Проверить снова»: while the file waits for the analysis, its row stays and says so; it has no actions meanwhile.
            Click(ButtonNamed(view, "Действия, Broken"));
            Click(ButtonNamed(sheets, "Проверить снова"));
            await fixture.SettleAsync();
            Assert.Multiple(() =>
            {
                Assert.That(library.Read(c => c.Scalar<string>("SELECT state FROM file_analysis WHERE file_id = @f", ("@f", broken.File))),
                    Is.EqualTo("pending"));
                Assert.That(Row(view, "Broken").Description, Does.Contain("Проверяется").And.Not.Contain("Файл не декодируется"));
            });

            // The decoder fails on it again: the row is broken again, not checked.
            await library.AnalysedAsync(broken.File, state: "failed");
            fixture.Signals.Raise();
            await fixture.SettleAsync();
            Assert.That(Row(view, "Broken").Description, Does.Contain("Файл не декодируется").And.Not.Contain("Проверяется"));

            // A file the scanner could not read has no track: «Найти копию» searches by its name, «В корзину» takes the file with «Отменить».
            Click(ButtonNamed(view, "Действия, Artist - Song.mp3"));
            Click(ButtonNamed(sheets, "Найти копию"));
            Assert.That(fixture.Navigation.Calls, Is.EqualTo(new[] { "find:Artist Song" }));

            Click(ButtonNamed(view, "Действия, Artist - Song.mp3"));
            Click(ButtonNamed(sheets, "В корзину"));
            await fixture.SettleAsync();
            Assert.Multiple(() =>
            {
                Assert.That(fixture.Messages.Current?.Text, Is.EqualTo("Перемещено в корзину"));
                Assert.That(File.Exists(path), Is.False);
                Assert.That(Names(view).Count(name => name!.StartsWith("Artist - Song.mp3", StringComparison.Ordinal)), Is.Zero);
            });

            fixture.Messages.Activate(fixture.Messages.Current!);
            await fixture.SettleAsync();
            Assert.Multiple(() =>
            {
                Assert.That(File.Exists(path), Is.True, "«Отменить» puts the file back");
                Assert.That(Names(view).Count(name => name!.StartsWith("Artist - Song.mp3", StringComparison.Ordinal)), Is.EqualTo(1),
                    "the scanner reads it again and it is broken again");
            });
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void TheQueryOfAFileNameDropsTheExtensionAndTheSeparators()
    {
        Assert.Multiple(() =>
        {
            Assert.That(HealthCategoryViewModel.QueryOf("Artist - Song.ape"), Is.EqualTo("Artist Song"));
            Assert.That(HealthCategoryViewModel.QueryOf("01_Track_Name.wma"), Is.EqualTo("01 Track Name"));
        });
    }

    [AvaloniaTest]
    public async Task TheCoversCategoryExplainsSwitchedOffSearchesAndTheGroupSheetMergesWithUndo()
    {
        await using var library = await TempLibrary.CreateAsync();
        var low = await library.TrackAsync("Song", album: "Low");
        var high = await library.TrackAsync("Song", album: "High");
        await library.AnalysedAsync(low.File, kbps: 128, fingerprint: HealthSupport.Fingerprint(4));
        await library.AnalysedAsync(high.File, kbps: 320, fingerprint: HealthSupport.Fingerprint(4));
        using var fixture = new Fixture(library);

        var covers = new HealthCategoryView(fixture.Category(HealthCategory.NoCover));
        var window = DesignTestApp.Show(new SheetHost { Page = covers });
        try
        {
            await fixture.SettleAsync();
            Assert.That(Names(covers), Does.Contain("Поиск обложек выключен в настройках"));
            Click(ButtonNamed(covers, "Включить"));
            Assert.That(fixture.Navigation.Calls, Is.EqualTo(new[] { "services" }));
        }
        finally { window.Close(); }

        var model = fixture.Category(HealthCategory.Duplicates);
        var view = new HealthCategoryView(model);
        var sheets = new SheetHost { Page = view };
        window = DesignTestApp.Show(sheets);
        try
        {
            await fixture.SettleAsync();
            Click((Button)Row(view, "Song").FocusTarget);
            var copies = Visible<SettingsRow>(sheets).Where(row => row.Name?.StartsWith("DuplicateCopy", StringComparison.Ordinal) == true).ToList();
            Assert.Multiple(() =>
            {
                Assert.That(AutomationProperties.GetName(copies[0].FocusTarget),
                    Does.StartWith("MP3 320, Оставить эту, выбрана основной, High · коллекция · Music/\u2060PocketMusic/Library/High/"));
                Assert.That(AutomationProperties.GetName(copies[1].FocusTarget),
                    Does.StartWith("MP3 128, Оставить эту, не выбрана, Low · коллекция · Music/\u2060PocketMusic/Library/Low/"));
                Assert.That(ButtonNamed(sheets, "Послушать, MP3 128"), Is.Not.Null, "«Послушать» is an element of its own");
            });

            Click(ButtonNamed(sheets, "Послушать, MP3 128"));
            Assert.That(fixture.Navigation.Calls.Last(), Is.EqualTo("listen:" + low.Track));
            Click((Button)copies[1].FocusTarget);
            Assert.That(copies.Select(row => row.IsOn), Is.EqualTo(new[] { false, true }));
            Click(ButtonNamed(sheets, "Готово"));
            await fixture.SettleAsync();
            Assert.Multiple(() =>
            {
                Assert.That(fixture.Messages.Current?.Text, Is.EqualTo("Перемещено в корзину: 1"));
                Assert.That(library.Read(c => c.Scalar<string>("SELECT state FROM track WHERE id = @t", ("@t", high.Track))), Is.EqualTo("trashed"));
            });

            fixture.Messages.Activate(fixture.Messages.Current!);
            await fixture.SettleAsync();
            Assert.That(library.Read(c => c.Scalar<string>("SELECT state FROM track WHERE id = @t", ("@t", high.Track))), Is.EqualTo("active"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task AnEmptyLibraryWithFilesItCannotTakeShowsThemInsteadOfTheEmptyState()
    {
        await using var library = await TempLibrary.CreateAsync();
        AudioFiles.Copy("audio.wma", library.Lib("Artist - Song.wma"));
        await library.ScanAsync();
        using var fixture = new Fixture(library);
        var view = new HealthReportView(fixture.Report());
        var window = DesignTestApp.Show(view);
        try
        {
            await fixture.SettleAsync();
            Assert.Multiple(() =>
            {
                Assert.That(VisibleText(view).Select(t => t.Text), Does.Not.Contain("В библиотеке пока нет треков"));
                Assert.That(Row(view, "Неподдерживаемые форматы").Value, Is.EqualTo("1"));
            });
            Click((Button)Row(view, "Неподдерживаемые форматы").FocusTarget);
            Assert.That(fixture.Navigation.Opened, Is.EqualTo(new NavRef[] { new HealthCategoryRef(HealthCategory.Unsupported) }));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task NoLyricsOpensWhileTracksWereNeverLookedUpAndFindLyricsTakesThem()
    {
        await using var library = await TempLibrary.CreateAsync();
        var first = await library.TrackAsync("One");
        var second = await library.TrackAsync("Two");
        await library.AnalysedAsync(first.File);
        await library.AnalysedAsync(second.File);
        await library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO artwork (id, sha256, source_kind, source_path, mime) VALUES (1, 'a', 'folder', '/x/cover.jpg', 'image/jpeg');
            UPDATE release SET artwork_id = 1;
            """));
        using var fixture = new Fixture(library);
        var report = new HealthReportView(fixture.Report());
        var window = DesignTestApp.Show(report);
        try
        {
            await fixture.SettleAsync();
            Assert.Multiple(() =>
            {
                Assert.That(VisibleText(report).Select(t => t.Text), Does.Not.Contain("Проблем не найдено"), "the lyrics are not checked yet");
                Assert.That(Row(report, "Нет текста").Description, Is.EqualTo("Не проверено: 2"));
            });
            Click((Button)Row(report, "Нет текста").FocusTarget);
            Assert.That(fixture.Navigation.Opened, Is.EqualTo(new NavRef[] { new HealthCategoryRef(HealthCategory.NoLyrics) }));
        }
        finally { window.Close(); }

        using var batch = new HealthBatch(library.Writer, null, new NoLyrics(), new Acquisition.FakeNetwork { IsConnected = false }, fixture.Signals,
            library.Time, NullLogger<HealthBatch>.Instance);
        var model = fixture.Category(HealthCategory.NoLyrics, batch);
        var view = new HealthCategoryView(model);
        window = DesignTestApp.Show(new SheetHost { Page = view });
        try
        {
            await fixture.SettleAsync();
            Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("Не проверено: 2").And.Contain("Тексты этих треков ещё не искали")
                .And.Not.Contain("В порядке"));
            Click(ButtonNamed(view, "Найти тексты"));
            await fixture.SettleAsync();
            Assert.That(await batch.ProgressAsync(HealthBatchKind.Lyrics), Is.EqualTo(new HealthBatchProgress(HealthBatchKind.Lyrics, 0, 2, 0, true)),
                "the batch takes the tracks never looked up");
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task LegacyTags_AreCounted_AndFixTagsWritesThemWithUndo()
    {
        await using var library = await TempLibrary.CreateAsync();
        var path = library.Lib("Кино", "Группа крови", "01.mp3");
        AudioFiles.Copy("cp1251-id3v23.mp3", path);
        await library.ScanAsync();
        var original = await File.ReadAllBytesAsync(path);
        using var fixture = new Fixture(library);
        var report = new HealthReportView(fixture.Report());
        var window = DesignTestApp.Show(report);
        try
        {
            await fixture.SettleAsync();
            Assert.That(Row(report, "Теги в старой кодировке").Value, Is.EqualTo("1"));
        }
        finally { window.Close(); }

        var files = new PocketMusic.Core.Platform.LocalFileSystem();
        var fix = new LegacyTagsFix(library.Writer, files, library.Tags, new TagWriter(NullLogger<TagWriter>.Instance, files),
            new PocketMusic.Core.Platform.AppDirectories(Path.Combine(library.Root, "files"), Path.Combine(library.Root, "no-backup")), library.Storage,
            new FakePlaying(), library.MediaIndex, library.Events, library.Time, NullLogger<LegacyTagsFix>.Instance, library.ScanGate);
        var view = new HealthCategoryView(fixture.Category(HealthCategory.LegacyTags, legacyTags: fix));
        window = DesignTestApp.Show(new SheetHost { Page = view });
        try
        {
            await fixture.SettleAsync();
            Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("Группа крови"));
            Click(ButtonNamed(view, "Исправить теги"));
            await fixture.SettleAsync();
            await Assert.MultipleAsync(async () =>
            {
                Assert.That(fixture.Messages.Current?.Text, Is.EqualTo("Теги исправлены: 1"));
                Assert.That(fixture.Messages.Current?.Operation, Is.Not.Null, "«Отменить»");
                Assert.That(new ATL.Track(path).Artist, Is.EqualTo("Кино"));
                Assert.That(await File.ReadAllBytesAsync(path), Is.Not.EqualTo(original));
                Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("В порядке"));
            });

            fixture.Messages.Activate(fixture.Messages.Current!);
            await fixture.SettleAsync();
            await Assert.MultipleAsync(async () =>
            {
                Assert.That(await File.ReadAllBytesAsync(path), Is.EqualTo(original), "«Отменить» gives the tags back byte for byte");
                Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("Группа крови"));
            });
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task FixTags_DeletesTheCopiesWhenUndoIsNoLongerOffered(bool dismissed)
    {
        await using var library = await TempLibrary.CreateAsync();
        AudioFiles.Copy("cp1251-id3v23.mp3", library.Lib("Кино", "Группа крови", "01.mp3"));
        await library.ScanAsync();
        using var fixture = new Fixture(library);
        var files = new PocketMusic.Core.Platform.LocalFileSystem();
        var fix = new LegacyTagsFix(library.Writer, files, library.Tags, new TagWriter(NullLogger<TagWriter>.Instance, files),
            new PocketMusic.Core.Platform.AppDirectories(Path.Combine(library.Root, "files"), Path.Combine(library.Root, "no-backup")), library.Storage,
            new FakePlaying(), library.MediaIndex, library.Events, library.Time, NullLogger<LegacyTagsFix>.Instance, library.ScanGate);
        var model = fixture.Category(HealthCategory.LegacyTags, legacyTags: fix);
        await model.LoadAsync();
        await model.FixTagsAsync();
        var backups = Path.Combine(library.Root, "no-backup", "legacy-tags");
        Assert.That(Directory.GetFiles(backups), Has.Length.EqualTo(1), "kept while «Отменить» is offered");

        if (dismissed) fixture.Messages.Dismiss(fixture.Messages.Current!);
        else fixture.Messages.Show(new("Later", new DesignBehaviorTests.UndoAction(() => { })));

        Assert.That(() => Directory.GetFiles(backups), Is.Empty.After(5000, 20));
    }

    // The card is away right after the write: the file may carry the new tags, so the message still offers «Отменить».
    [AvaloniaTest]
    public async Task FixTags_OffersUndoForAFileItCouldNotReadAfterTheWrite()
    {
        await using var library = await TempLibrary.CreateAsync();
        var path = library.Lib("Кино", "Группа крови", "01.mp3");
        AudioFiles.Copy("cp1251-id3v23.mp3", path);
        await library.ScanAsync();
        var original = await File.ReadAllBytesAsync(path);
        using var fixture = new Fixture(library);
        var files = new LostAfterReplace(library);
        var fix = new LegacyTagsFix(library.Writer, files, library.Tags, new TagWriter(NullLogger<TagWriter>.Instance, files),
            new PocketMusic.Core.Platform.AppDirectories(Path.Combine(library.Root, "files"), Path.Combine(library.Root, "no-backup")), library.Storage,
            new FakePlaying(), library.MediaIndex, library.Events, library.Time, NullLogger<LegacyTagsFix>.Instance, library.ScanGate);
        var model = fixture.Category(HealthCategory.LegacyTags, legacyTags: fix);
        await model.LoadAsync();
        await model.FixTagsAsync();
        Assert.That(fixture.Messages.Current?.Operation, Is.Not.Null, "«Отменить»");

        library.Storage.IsMounted = true;
        fixture.Messages.Activate(fixture.Messages.Current!);
        await fixture.SettleAsync();
        Assert.That(await File.ReadAllBytesAsync(path), Is.EqualTo(original));
    }

    private sealed class LostAfterReplace(TempLibrary library) : PocketMusic.Core.Platform.LocalFileSystem
    {
        public override void Replace(string from, string to, string verifiedHash, string originalHash, Func<Action, bool>? exclusively = null)
        {
            base.Replace(from, to, verifiedHash, originalHash, exclusively);
            if (!_lost)
            {
                _lost = true;
                library.Storage.IsMounted = false;
                throw new IOException("the card was taken out");
            }
        }

        private bool _lost;
    }

    [AvaloniaTest]
    public async Task FixTags_ShowsHowFarItIsInPlaceOfTheButton_AndASecondPressWaitsForNothing()
    {
        await using var library = await TempLibrary.CreateAsync();
        AudioFiles.Copy("cp1251-id3v23.mp3", library.Lib("Кино", "Группа крови", "01.mp3"));
        AudioFiles.Copy("cp1251-id3v1.mp3", library.Lib("Аквариум", "Десять стрел", "01.mp3"));
        await library.ScanAsync();
        using var fixture = new Fixture(library);

        // The second file waits inside its replace: on the emulator 150 files took about nine minutes, with the button still there.
        var files = new HeldReplace(2);
        var fix = new LegacyTagsFix(library.Writer, files, library.Tags, new TagWriter(NullLogger<TagWriter>.Instance, files),
            new PocketMusic.Core.Platform.AppDirectories(Path.Combine(library.Root, "files"), Path.Combine(library.Root, "no-backup")), library.Storage,
            new FakePlaying(), library.MediaIndex, library.Events, library.Time, NullLogger<LegacyTagsFix>.Instance, library.ScanGate);
        var model = fixture.Category(HealthCategory.LegacyTags, legacyTags: fix);
        var view = new HealthCategoryView(model);
        var window = DesignTestApp.Show(new SheetHost { Page = view });
        try
        {
            await fixture.SettleAsync();
            Click(ButtonNamed(view, "Исправить теги"));
            var running = Task.Run(() => files.Reached.Wait(TimeSpan.FromSeconds(10)));
            while (!running.IsCompleted)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }

            Assert.That(await running, Is.True, "the second file is being written");
            Dispatcher.UIThread.RunJobs();
            Assert.Multiple(() =>
            {
                Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("Исправляем теги: 1 из 2"));
                Assert.That(view.GetVisualDescendants().OfType<Button>().Any(b => b.Content as string == "Исправить теги"), Is.False,
                    "no button to press twice while the files are written");
            });

            // A row's own «Исправить теги» in the meantime is not queued behind the run.
            var second = model.FixTagsAsync([model.Items[0]]);
            Assert.That(second.IsCompleted, Is.True);

            files.Release.Set();
            await fixture.SettleAsync();
            Assert.Multiple(() =>
            {
                Assert.That(fixture.Messages.Current?.Text, Is.EqualTo("Теги исправлены: 2"));
                Assert.That(model.TagsFix, Is.Null);
                Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("В порядке"));
            });
        }
        finally
        {
            files.Release.Set();
            window.Close();
        }
    }

    /// <summary>
    /// Holds the replace of the n-th file until released.
    /// </summary>
    private sealed class HeldReplace(int held) : PocketMusic.Core.Platform.LocalFileSystem
    {
        private int _count;

        public ManualResetEventSlim Reached { get; } = new();

        public ManualResetEventSlim Release { get; } = new();

        public override void Replace(string from, string to, string verifiedHash, string originalHash, Func<Action, bool>? exclusively = null)
        {
            if (Interlocked.Increment(ref _count) == held)
            {
                Reached.Set();
                Release.Wait(TimeSpan.FromSeconds(30));
            }

            base.Replace(from, to, verifiedHash, originalHash, exclusively);
        }
    }

    [AvaloniaTest]
    public async Task TheCountsAreFreshInTheFirstFrameAfterBackThroughTheRealStack()
    {
        await using var library = await TempLibrary.CreateAsync();
        AudioFiles.Copy("audio.wma", library.Lib("Artist - Song.wma"));
        AudioFiles.Tagged(library.Lib("Artist - Track.mp3"), title: "Track", artist: "Artist");
        await library.ScanAsync();
        using var fixture = new Fixture(library);
        var report = fixture.Report();
        var stack = new TabStack(new ShellPage(new object(), _ => new Panel()));
        var window = DesignTestApp.Show(new Panel());
        stack.Changed += _ => window.Content = stack.Top.GetOrCreateView();
        try
        {
            stack.Push(new ShellPage(report, m => new HealthReportView((HealthReportViewModel)m)));
            await fixture.SettleAsync();
            Assert.That(Row((Control)window.Content!, "Неподдерживаемые форматы").Value, Is.EqualTo("1"));

            var category = fixture.Category(HealthCategory.Unsupported);
            stack.Push(new ShellPage(category, m => new HealthCategoryView((HealthCategoryViewModel)m)));
            await fixture.SettleAsync();
            Assert.That(report.Report!.Counts.Single(c => c.Category == HealthCategory.Unsupported).Count, Is.EqualTo(1));
            await category.HideAsync(category.Items.Single());

            // While covered, the report reads the counts again by itself.
            await fixture.SettleAsync();

            Assert.That(report.Report!.Counts.Single(c => c.Category == HealthCategory.Unsupported).Count, Is.Zero,
                "the covered report followed the change");

            // The read that «назад» starts again does not land before the first frame: the frame shows the counts the covered report holds.
            var reread = new TaskCompletionSource<HealthReport>();
            report.ReadOverride = () => reread.Task;
            stack.Pop();
            Assert.That(((Control)window.Content!).IsAttachedToVisualTree(), Is.True);
            Assert.That(Row((Control)window.Content!, "Неподдерживаемые форматы").Value, Is.EqualTo("В порядке"),
                "the covered report read the counts again, so the first frame after «назад» is fresh");
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task TheListIsFreshInTheFirstFrameAfterBackToIt()
    {
        await using var library = await TempLibrary.CreateAsync();
        AudioFiles.Copy("audio.wma", library.Lib("Artist - Song.wma"));
        await library.ScanAsync();
        using var fixture = new Fixture(library);
        var model = fixture.Category(HealthCategory.Unsupported);
        var view = new HealthCategoryView(model);
        var window = DesignTestApp.Show(view);
        try
        {
            await fixture.SettleAsync();
            Assert.That(Names(view), Has.Some.StartsWith("Artist - Song.wma"));

            // Covered, the list does not listen; what its model does meanwhile (here a hide and the read after it) lands in the model only.
            window.Content = new Panel();
            await model.HideAsync(model.Items.Single());
            Assert.That(model.Items, Is.Empty);

            // The first frame after «назад»: laid out, before any queued work, so the read that the return starts cannot have landed.
            window.Content = view;
            Assert.That(view.IsAttachedToVisualTree(), Is.True);
            window.UpdateLayout();
            Assert.Multiple(() =>
            {
                Assert.That(Names(view), Has.None.StartsWith("Artist - Song.wma"));
                Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("В порядке"));
            });
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task TheReasonTheAnalysisWaitsChangesWithoutAFileBeingAnalysed()
    {
        await using var library = await TempLibrary.CreateAsync();
        await library.TrackAsync("Song");
        using var fixture = new Fixture(library) { Wait = "ждёт зарядки" };
        var model = fixture.Report();
        var view = new HealthReportView(model);
        var window = DesignTestApp.Show(view);
        try
        {
            await fixture.SettleAsync();
            Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("Анализ библиотеки: 0 из 1, ждёт зарядки"));
            var reads = 0;
            model.ReadOverride = () =>
            {
                reads++;
                return new HealthQueries(library.Database).ReadReportAsync();
            };

            fixture.Wait = "ждёт паузы в воспроизведении";
            fixture.RaiseWait();
            Dispatcher.UIThread.RunJobs();
            Assert.Multiple(() =>
            {
                Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("Анализ библиотеки: 0 из 1, ждёт паузы в воспроизведении"));
                Assert.That(reads, Is.Zero, "only the line changes, the counts are not read again");
            });
        }
        finally { window.Close(); }
    }

    [Test]
    public void TheWaitReasonFollowsTheConditionsWhileSomeoneListens()
    {
        var device = new Analysis.AnalysisWorkTests.Device { CanRead = true, Charging = false };
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        using var wait = new AnalysisWaitReason(device, device.Power.Calm, null, clock);
        var changes = 0;
        void Count() => changes++;
        Assert.That(wait.Reason, Is.EqualTo("ждёт зарядки"));
        wait.Changed += Count;

        device.Charging = true;
        clock.Advance(AnalysisWaitReason.Poll);
        Assert.That((wait.Reason, changes), Is.EqualTo(((string?)null, 1)));
        device.Hot = true;
        clock.Advance(AnalysisWaitReason.Poll);
        Assert.That((wait.Reason, changes), Is.EqualTo(("ждёт, пока телефон остынет", 2)));
        device.CanRead = false;
        clock.Advance(AnalysisWaitReason.Poll);
        Assert.That((wait.Reason, changes), Is.EqualTo(("ждёт доступа к папке", 3)));

        (device.CanRead, device.Hot) = (true, false);
        device.Power.Unplug(80);
        device.Power.Presence.IsVisible = true;
        clock.Advance(AnalysisWaitReason.Poll);
        Assert.That((wait.Reason, changes), Is.EqualTo(("ждёт, пока вы в приложении", 4)));

        wait.Changed -= Count;
        device.Charging = true;
        clock.Advance(AnalysisWaitReason.Poll * 3);
        Assert.That(changes, Is.EqualTo(4), "nothing is polled without a listener");
    }

    [AvaloniaTest]
    public async Task ABackgroundRefreshKeepsTheRowsAndTheFocusAndRowsFitAtDoubleFont()
    {
        await using var library = await TempLibrary.CreateAsync();
        var tracks = new List<(long Track, long File)>();
        foreach (var title in new[] { "Alpha", "Beta", "Gamma" })
        {
            var track = await library.TrackAsync(title);
            await library.AnalysedAsync(track.File, state: "failed");
            tracks.Add(track);
        }

        using var fixture = new Fixture(library);
        var model = fixture.Category(HealthCategory.Broken);
        var view = new HealthCategoryView(model);
        var window = DesignTestApp.Show(new SheetHost { Page = view }, font: new DesignControlTests.Font(2));
        try
        {
            await fixture.SettleAsync();
            var beta = (Button)Row(view, "Beta").FocusTarget;
            beta.Focus();
            var alpha = Row(view, "Alpha");

            // A file of another row decodes in the background.
            await library.AnalysedAsync(tracks[2].File, state: "done");
            fixture.Signals.Raise();
            await fixture.SettleAsync();
            window.UpdateLayout();

            var rows = Visible<SettingsRow>(view).ToList();
            Assert.Multiple(() =>
            {
                Assert.That(rows.Select(r => AutomationProperties.GetName(r.FocusTarget)).Count(n => n!.StartsWith("Gamma", StringComparison.Ordinal)), Is.Zero);
                Assert.That(Row(view, "Alpha"), Is.SameAs(alpha), "an unchanged row is the same control");
                Assert.That((Button)Row(view, "Beta").FocusTarget, Is.SameAs(beta));
                Assert.That(beta.IsFocused, Is.True, "TalkBack stays on its row");
                for (var i = 1; i < rows.Count; i++)
                {
                    var above = rows[i - 1].TranslatePoint(new Point(0, rows[i - 1].Bounds.Height), view)!.Value.Y;
                    Assert.That(rows[i].TranslatePoint(new Point(0, 0), view)!.Value.Y, Is.GreaterThanOrEqualTo(above - 0.5), "rows do not overlap at 200 %");
                }
            });
        }
        finally { window.Close(); }
    }

    [Test]
    public void TheRowDiffReplacesOnlyTheChangedMiddle()
    {
        var a = new HealthItem(HealthCategory.Broken, "A", "") { TrackId = 1 };
        var b = new HealthItem(HealthCategory.Broken, "B", "") { TrackId = 2 };
        var c = new HealthItem(HealthCategory.Broken, "C", "") { TrackId = 3 };
        var rows = new Avalonia.Collections.AvaloniaList<object> { a, b, c };
        var changes = new List<string>();
        rows.CollectionChanged += (_, e) => changes.Add(e.Action.ToString());

        HealthCategoryView.Apply(rows, [a, b with { Note = HealthNote.WaitingNetwork }, c]);
        Assert.Multiple(() =>
        {
            Assert.That(rows[0], Is.SameAs(a));
            Assert.That(rows[2], Is.SameAs(c));
            Assert.That(((HealthItem)rows[1]).Note, Is.EqualTo(HealthNote.WaitingNetwork));
            Assert.That(changes, Is.EqualTo(new[] { "Remove", "Add" }));
        });

        changes.Clear();
        HealthCategoryView.Apply(rows, [.. rows]);
        Assert.That(changes, Is.Empty, "nothing changed, nothing is touched");
    }

    [AvaloniaTest]
    public async Task AnAlbumWhoseServiceFailedCanBeRetriedAndTheResultShowsOnTheCategory()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var library = rig.Library;
        rig.Services.SetEnabled(OutboundProvider.CoverArtArchive, true);
        var song = await library.TrackAsync("Song", album: "Album");
        var release = library.Read(c => c.Scalar<long>("SELECT release_id FROM track WHERE id = @t", ("@t", song.Track)));
        await library.Writer.ExecuteAsync(c => c.Execute(
            "INSERT INTO health_batch_item (kind, subject_id, state, updated_at) VALUES ('covers', @r, 'failed', 1)", ("@r", release)));
        using var fixture = new Fixture(library);
        var network = new Acquisition.FakeNetwork { IsConnected = false };
        using var batch = new HealthBatch(library.Writer, rig.CoverPolicy, new NoLyrics(), network, fixture.Signals, library.Time, NullLogger<HealthBatch>.Instance);
        var model = fixture.Category(HealthCategory.NoCover, batch);
        var view = new HealthCategoryView(model);
        var sheets = new SheetHost { Page = view };
        var window = DesignTestApp.Show(sheets);
        try
        {
            await fixture.SettleAsync();
            Assert.That(Row(view, "Album").Description, Does.Contain("Сервис недоступен"));
            Click(ButtonNamed(view, "Действия, Album"));
            Click(ButtonNamed(sheets, "Повторить"));
            await fixture.SettleAsync();
            Assert.That(library.Read(c => c.Scalar<string>("SELECT state FROM health_batch_item WHERE kind = 'covers'")), Is.EqualTo("pending"),
                "only this album is asked again");
        }
        finally { window.Close(); }

        // «Найти тексты» started from «Нет текста» ends there with its result, the report is not on screen.
        await library.Writer.ExecuteAsync(c => c.Execute(
            "INSERT INTO lyrics (recording_id, source, fetched_at, outcome) SELECT recording_id, 'lrclib', 1, 'none' FROM track"));
        var lyrics = fixture.Category(HealthCategory.NoLyrics, batch);
        view = new HealthCategoryView(lyrics);
        window = DesignTestApp.Show(new SheetHost { Page = view });
        try
        {
            await fixture.SettleAsync();
            network.IsConnected = true;
            await lyrics.FindLyricsAsync();
            await batch.WhenIdleAsync();
            await fixture.SettleAsync();
            Assert.That(fixture.Messages.Current?.Text, Is.EqualTo(PocketMusic.Texts.HealthTexts.BatchDone(HealthBatchKind.Lyrics, 0, 1)));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task ASearchForLyricsSwitchedOffSaysSoAndGoesOnWhenTheOwnerComesBack()
    {
        await using var library = await TempLibrary.CreateAsync();
        await library.TrackAsync("Song");
        using var fixture = new Fixture(library);
        var lyrics = new NoLyrics { IsEnabled = false };
        using var batch = new HealthBatch(library.Writer, null, lyrics, new Acquisition.FakeNetwork(), fixture.Signals, library.Time,
            NullLogger<HealthBatch>.Instance);
        var model = fixture.Category(HealthCategory.NoLyrics, batch);
        var view = new HealthCategoryView(model);
        var sheets = new SheetHost { Page = view };
        var window = DesignTestApp.Show(sheets);
        try
        {
            await fixture.SettleAsync();
            await model.FindLyricsAsync();
            await batch.WhenIdleAsync();
            await fixture.SettleAsync();
            Assert.Multiple(() =>
            {
                Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("Поиск текстов выключен в настройках"));
                Assert.That(VisibleText(view).Select(t => t.Name), Does.Not.Contain("HealthBatchProgress"), "a progress that stands still says nothing");
            });
            Click(ButtonNamed(view, "Включить"));
            Assert.That(fixture.Navigation.Calls, Is.EqualTo(new[] { "services" }));

            // The settings cover the list; the owner turns the search on there and comes back.
            sheets.Page = new Border();
            lyrics.IsEnabled = true;
            sheets.Page = view;
            await batch.WhenIdleAsync();
            await fixture.SettleAsync();
            Assert.That(library.Read(c => c.Scalar<string>("SELECT state FROM health_batch_item WHERE kind = 'lyrics'")), Is.EqualTo("not_found"),
                "the batch goes on");
            Assert.That(VisibleText(view).Select(t => t.Text), Does.Not.Contain("Поиск текстов выключен в настройках"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task CoversSwitchedOffDuringTheSearchShowTheSwitchInsteadOfAStandingProgress()
    {
        await using var library = await TempLibrary.CreateAsync();
        var song = await library.TrackAsync("Song", album: "Album");
        var release = library.Read(c => c.Scalar<long>("SELECT release_id FROM track WHERE id = @t", ("@t", song.Track)));
        using var fixture = new Fixture(library);
        using var batch = new HealthBatch(library.Writer, null, new NoLyrics(), new Acquisition.FakeNetwork(), fixture.Signals, library.Time,
            NullLogger<HealthBatch>.Instance);
        await batch.StartAsync(HealthBatchKind.Covers, [release]);
        await batch.WhenIdleAsync();
        var view = new HealthCategoryView(fixture.Category(HealthCategory.NoCover, batch));
        var window = DesignTestApp.Show(new SheetHost { Page = view });
        try
        {
            await fixture.SettleAsync();
            Assert.Multiple(() =>
            {
                Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("Поиск обложек выключен в настройках"));
                Assert.That(VisibleText(view).Select(t => t.Name), Does.Not.Contain("HealthBatchProgress"));
            });
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task ARowWhoseSearchIsSwitchedOffLeadsToTheSwitchAndQueuesNothing()
    {
        await using var library = await TempLibrary.CreateAsync();
        var song = await library.TrackAsync("Song", album: "Album");
        var release = library.Read(c => c.Scalar<long>("SELECT release_id FROM track WHERE id = @t", ("@t", song.Track)));
        await library.Writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO health_batch_item (kind, subject_id, state, updated_at, in_batch) VALUES ('covers', @r, 'failed', 1, 0)", ("@r", release));
            c.Execute("INSERT INTO lyrics (recording_id, source, fetched_at, outcome) SELECT recording_id, 'lrclib', 1, 'none' FROM track");
        });
        using var fixture = new Fixture(library);
        using var batch = new HealthBatch(library.Writer, null, new NoLyrics { IsEnabled = false }, new Acquisition.FakeNetwork(), fixture.Signals, library.Time,
            NullLogger<HealthBatch>.Instance);
        foreach (var (category, title, action, text) in new[]
        {
            (HealthCategory.NoLyrics, "Song", "Найти тексты", "Поиск текстов выключен в настройках"),
            (HealthCategory.NoCover, "Album", "Повторить", "Поиск обложек выключен в настройках"),
        })
        {
            var view = new HealthCategoryView(fixture.Category(category, batch));
            var sheets = new SheetHost { Page = view };
            var window = DesignTestApp.Show(sheets);
            try
            {
                await fixture.SettleAsync();
                Click(ButtonNamed(view, "Действия, " + title));
                Click(ButtonNamed(sheets, action + ", " + text));
                await fixture.SettleAsync();
                Assert.That(fixture.Messages.Current?.Text, Is.EqualTo(text));
                Assert.That(fixture.Messages.Current?.ActionLabel, Is.EqualTo("Включить"));
                fixture.Messages.Activate(fixture.Messages.Current!);
            }
            finally { window.Close(); }
        }

        Assert.That(fixture.Navigation.Calls, Is.EqualTo(new[] { "services", "services" }));
        Assert.That(library.Count("SELECT count(*) FROM health_batch_item WHERE state = 'pending'"), Is.Zero);
    }

    [AvaloniaTest]
    public async Task TheReportSaysThatASearchIsSwitchedOffAndGoesOnOnceItIsOn()
    {
        await using var library = await TempLibrary.CreateAsync();
        var song = await library.TrackAsync("Song", album: "Album");
        var release = library.Read(c => c.Scalar<long>("SELECT release_id FROM track WHERE id = @t", ("@t", song.Track)));
        using var fixture = new Fixture(library);
        var lyrics = new NoLyrics { IsEnabled = false };
        using var batch = new HealthBatch(library.Writer, null, lyrics, new Acquisition.FakeNetwork(), fixture.Signals, library.Time,
            NullLogger<HealthBatch>.Instance);
        await batch.StartAsync(HealthBatchKind.Covers, [release]);
        await batch.StartAsync(HealthBatchKind.Lyrics, [song.Track]);
        await batch.WhenIdleAsync();
        var model = fixture.Report(batch: batch);
        await model.LoadAsync();
        Assert.Multiple(() =>
        {
            Assert.That(Caption(HealthCategory.NoCover), Is.EqualTo("Поиск обложек выключен в настройках"));
            Assert.That(Caption(HealthCategory.NoLyrics), Is.EqualTo("Поиск текстов выключен в настройках"));
        });

        lyrics.IsEnabled = true;
        model.StartObserving();
        await batch.WhenIdleAsync();
        await fixture.SettleAsync();
        Assert.That((await batch.ProgressAsync(HealthBatchKind.Lyrics))!.Done, Is.EqualTo(1), "the batch goes on");
        model.StopObserving();

        string? Caption(HealthCategory category) => model.Rows.Single(row => row.Count.Category == category).Caption;
    }

    [AvaloniaTest]
    public async Task ASecondReadOfTheTagsNeverTakesThePlaceOfWhatTheOwnerTyped()
    {
        await using var rig = await MetadataRig.CreateAsync();
        await rig.ImportAsync("Song", "Artist", album: "Album");
        var track = rig.Library.Read(c => c.Scalar<long>("SELECT id FROM track"));
        using var fixture = new Fixture(rig.Library);
        var editor = new OwnerTagEditor(rig.Library.Writer, rig.Rewriter, rig.Library.Tags, rig.Files, rig.Library.Storage,
            Path.Combine(rig.Library.Root, "covers"), rig.Library.Time, NullLogger<OwnerTagEditor>.Instance);
        var model = new TagEditorViewModel(editor, fixture.Navigation, fixture.Messages, NullLogger<TagEditorViewModel>.Instance);

        // «Повторить» pressed twice is one read: there is no second answer, late or early.
        var first = model.OpenTrackAsync(track);
        Assert.That(model.ReloadAsync(), Is.SameAs(first));
        await first;
        model.SetValue(PocketMusic.Health.TagField.Album, "Mine");

        // A press that was still on its way when the values came.
        await model.ReloadAsync();
        Assert.That(model.Value(PocketMusic.Health.TagField.Album), Is.EqualTo("Mine"));
        Assert.That(model.Failed, Is.False);
    }

    [AvaloniaTest]
    public async Task TagsThatCouldNotBeReadSaySoAndAreReadAgain()
    {
        await using var rig = await MetadataRig.CreateAsync();
        await rig.ImportAsync("Song", "Artist", album: "Album");
        var release = rig.Library.Read(c => c.Scalar<long>("SELECT id FROM release WHERE title = 'Album'"));
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET state = 'deleted'"));
        using var fixture = new Fixture(rig.Library);
        var editor = new OwnerTagEditor(rig.Library.Writer, rig.Rewriter, rig.Library.Tags, rig.Files, rig.Library.Storage,
            Path.Combine(rig.Library.Root, "covers"), rig.Library.Time, NullLogger<OwnerTagEditor>.Instance);
        var model = new TagEditorViewModel(editor, fixture.Navigation, fixture.Messages, NullLogger<TagEditorViewModel>.Instance);
        await model.OpenAlbumAsync(release);
        var view = new TagEditorView(model);
        var window = DesignTestApp.Show(view);
        try
        {
            Dispatcher.UIThread.RunJobs();
            var error = view.GetVisualDescendants().OfType<ErrorState>().Single();
            Assert.That(Visible<Button>(view).Select(b => b.Name), Does.Not.Contain("TagEditorSave"), "there is nothing to save");

            await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET state = 'active'"));
            error.GetVisualDescendants().OfType<Button>().Single().Command!.Execute(null);
            await Acquisition.DownloadHarness.WaitUntilAsync(() => model.Loaded, "the tags are read again");
            Dispatcher.UIThread.RunJobs();
            Assert.Multiple(() =>
            {
                Assert.That(view.GetVisualDescendants().OfType<ErrorState>(), Is.Empty);
                Assert.That(view.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "TagFieldAlbum").Text, Is.EqualTo("Album"));
                Assert.That(Visible<Button>(view).Select(b => b.Name), Does.Contain("TagEditorSave"));
            });
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task AnAlbumThatCannotBeReadForCompletionSaysSo()
    {
        await using var library = await TempLibrary.CreateAsync();
        using var fixture = new Fixture(library);
        await library.Writer.ExecuteAsync(c => c.Execute("DROP TABLE provenance"));
        await using var services = new ServiceCollection().AddSingleton(new AlbumCompletion(library.Writer)).AddSingleton(fixture.Messages)
            .BuildServiceProvider();

        new HealthAlbumFileActions(fixture.Navigation, services).Complete(1);

        await Acquisition.DownloadHarness.WaitUntilAsync(() =>
        {
            Dispatcher.UIThread.RunJobs();
            return fixture.Messages.Current is not null;
        }, "the message");
        Assert.That(fixture.Messages.Current!.Text, Is.EqualTo("Не получилось. Попробуйте ещё раз"));
    }

    [AvaloniaTest]
    public async Task AnOutcomeOfTheEnrichmentReachesTheOpenList()
    {
        await using var library = await TempLibrary.CreateAsync();
        var track = await library.TrackAsync("Song", artist: null);
        using var fixture = new Fixture(library);
        var enrichment = new ChangingEnrichment();
        var model = fixture.Category(HealthCategory.NoTags, enrichment: enrichment);
        var view = new HealthCategoryView(model);
        var window = DesignTestApp.Show(new SheetHost { Page = view });
        try
        {
            await fixture.SettleAsync();
            Assert.That(Row(view, "Song").Description, Does.Not.Contain("Нужна проверка"));

            await library.Writer.ExecuteAsync(c => c.Execute(
                "INSERT INTO enrichment_item (file_id, outcome, created_at, updated_at) VALUES (@f, 'needs_review', 1, 1)", ("@f", track.File)));
            enrichment.Raise();
            await fixture.SettleAsync();
            Assert.That(Row(view, "Song").Description, Does.Contain("Нужна проверка"), "close candidates show without reopening the list");
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task BackAfterTheQuestionWasClosedAnyWayAsksAgainInTheRealShell()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var (_, trackId, _) = await rig.ImportAsync("Song", "Artist", album: "Album");
        await using var shell = PocketMusic.Tests.Shell.ShellHarness.Create(tracks: 0);
        using var messages = new SnackbarQueue(TimeProvider.System, new DesignBehaviorTests.Timeout());
        var editor = new OwnerTagEditor(rig.Library.Writer, rig.Rewriter, rig.Library.Tags, rig.Files, rig.Library.Storage,
            Path.Combine(rig.Library.Root, "covers"), rig.Library.Time, NullLogger<OwnerTagEditor>.Instance);
        var model = new TagEditorViewModel(editor, new RecordingNavigation(), messages, NullLogger<TagEditorViewModel>.Instance);
        await model.OpenTrackAsync(trackId);
        var page = new ShellPage(model, m => new TagEditorView((TagEditorViewModel)m));
        shell.Shell.Show(page);
        shell.Pump();
        var view = (TagEditorView)page.View!;
        view.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "TagFieldArtist").Text = "Other";
        shell.Pump();

        // «назад» asks; the question is closed by another «назад» (as by a swipe or a touch outside).
        Assert.That(shell.Shell.HandleBack(), Is.True);
        shell.Pump();
        Assert.That(VisibleText(shell.Window).Select(t => t.Text), Does.Contain("Не сохранять изменения?"));
        Assert.That(shell.Shell.HandleBack(), Is.True);
        shell.Pump();
        Assert.That(VisibleText(shell.Window).Select(t => t.Text), Does.Not.Contain("Не сохранять изменения?"));

        // The next «назад» asks again instead of dropping the edit.
        Assert.That(shell.Shell.HandleBack(), Is.True);
        shell.Pump();
        Assert.Multiple(() =>
        {
            Assert.That(shell.Shell.SelectedTab.Stack.Top, Is.SameAs(page), "the editor is still open");
            Assert.That(VisibleText(shell.Window).Select(t => t.Text), Does.Contain("Не сохранять изменения?"));
        });

        Click(ButtonNamed(shell.Window, "Не сохранять"));
        shell.Pump();
        Assert.That(shell.Shell.SelectedTab.Stack.Top, Is.Not.SameAs(page), "«Не сохранять» leaves the editor");
    }

    [AvaloniaTest]
    public async Task AnUndoOfTagsThatCannotBeDoneSaysSo()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var (_, trackId, _) = await rig.ImportAsync("Song", "Artist", album: "Album");
        using var messages = new SnackbarQueue(TimeProvider.System, new DesignBehaviorTests.Timeout());
        var editor = new OwnerTagEditor(rig.Library.Writer, rig.Rewriter, rig.Library.Tags, rig.Files, rig.Library.Storage,
            Path.Combine(rig.Library.Root, "covers"), rig.Library.Time, NullLogger<OwnerTagEditor>.Instance);
        var model = new TagEditorViewModel(editor, new RecordingNavigation(), messages, NullLogger<TagEditorViewModel>.Instance);
        await model.OpenTrackAsync(trackId);
        model.SetValue(PocketMusic.Health.TagField.Artist, "Other");
        await model.SaveAsync();
        var saved = messages.Current!;
        Assert.That(saved.Operation, Is.Not.Null);
        rig.Files.HashHook = _ => throw new IOException("The card does not read the file.");

        messages.Activate(saved);
        for (var i = 0; i < 400 && messages.Current is null; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        Assert.That(messages.Current?.Text, Is.EqualTo(Resources.Strings.Health_Failed));
    }

    [AvaloniaTest]
    public async Task BackWhileTheFilesAreWrittenLeavesWithoutAskingAndTheSaveGoesOn()
    {
        // On the emulator a cover for an album of 10 files took two minutes; «назад» meanwhile asked «Не сохранять изменения?», though
        // the files were already being written and nothing could be dropped.
        await using var rig = await MetadataRig.CreateAsync();
        var (fileId, trackId, _) = await rig.ImportAsync("Song", "Artist", album: "Album");
        await using var shell = PocketMusic.Tests.Shell.ShellHarness.Create(tracks: 0);
        using var messages = new SnackbarQueue(TimeProvider.System, new DesignBehaviorTests.Timeout());
        var editor = new OwnerTagEditor(rig.Library.Writer, rig.Rewriter, rig.Library.Tags, rig.Files, rig.Library.Storage,
            Path.Combine(rig.Library.Root, "covers"), rig.Library.Time, NullLogger<OwnerTagEditor>.Instance);
        var model = new TagEditorViewModel(editor, new RecordingNavigation(), messages, NullLogger<TagEditorViewModel>.Instance);
        await model.OpenTrackAsync(trackId);
        var page = new ShellPage(model, m => new TagEditorView((TagEditorViewModel)m));
        shell.Shell.Show(page);
        shell.Pump();
        var view = (TagEditorView)page.View!;
        view.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "TagFieldArtist").Text = "Other";
        shell.Pump();
        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var blocked = false;
        rig.Files.HashHook = _ =>
        {
            // The file is held where the save writes it, off the UI thread, so the page can be used meanwhile.
            if (!reached.IsSet && !Dispatcher.UIThread.CheckAccess())
            {
                blocked = true;
                reached.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        };

        var saving = model.SaveAsync();
        for (var i = 0; i < 200 && !reached.IsSet; i++)
        {
            shell.Pump();
            await Task.Delay(25);
        }

        Assert.That(blocked, Is.True, "the save writes a file off the UI thread");
        shell.Pump();
        var save = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "TagEditorSave");
        Assert.Multiple(() =>
        {
            Assert.That(model.Saving, Is.True);
            Assert.That(AutomationProperties.GetName(save), Is.EqualTo("Сохраняем…"));
            Assert.That(save.IsEnabled, Is.False);
        });

        shell.Shell.HandleBack();
        shell.Pump();
        Assert.Multiple(() =>
        {
            Assert.That(VisibleText(shell.Window).Select(t => t.Text), Does.Not.Contain("Не сохранять изменения?"));
            Assert.That(shell.Shell.SelectedTab.Stack.Top, Is.Not.SameAs(page), "«назад» leaves the editor");
        });

        release.Set();
        var outcome = await saving;
        shell.Pump();
        Assert.Multiple(() =>
        {
            Assert.That(outcome!.Result, Is.EqualTo(OwnerTagResult.Saved), "the save goes on");
            Assert.That(rig.TagsOf(rig.Library.Read(c => c.Scalar<string>("SELECT path FROM file WHERE id = @f", ("@f", fileId)))!).Artists,
                Is.EqualTo(new[] { "Other" }));
        });
    }

    [AvaloniaTest]
    public async Task TheEditorChecksItsFieldsAsksBeforeDroppingAnEditAndOffersUndo()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var (fileId, trackId, _) = await rig.ImportAsync("Song", "Artist", album: "Album");
        using var fixture = new Fixture(rig.Library);
        var editor = new OwnerTagEditor(rig.Library.Writer, rig.Rewriter, rig.Library.Tags, rig.Files, rig.Library.Storage,
            Path.Combine(rig.Library.Root, "covers"), rig.Library.Time, NullLogger<OwnerTagEditor>.Instance);
        var model = new TagEditorViewModel(editor, fixture.Navigation, fixture.Messages, NullLogger<TagEditorViewModel>.Instance);
        await model.OpenTrackAsync(trackId);
        var view = new TagEditorView(model);
        var sheets = new SheetHost { Page = view };
        var window = DesignTestApp.Show(sheets, font: new DesignControlTests.Font(2));
        try
        {
            Dispatcher.UIThread.RunJobs();
            var save = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "TagEditorSave");
            var year = view.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "TagFieldYear");
            Assert.Multiple(() =>
            {
                Assert.That(save.IsEnabled, Is.False, "nothing changed yet");
                Assert.That(save.TranslatePoint(new Point(0, save.Bounds.Height), window)!.Value.Y, Is.LessThanOrEqualTo(window.Bounds.Height),
                    "«Сохранить» is visible without scrolling at 200 %");
            });

            year.Focus();
            year.Text = "20О3";
            Dispatcher.UIThread.RunJobs();
            Assert.That(VisibleText(view).Select(t => t.Text), Does.Not.Contain("Год: четыре цифры"));
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Assert.Multiple(() =>
            {
                Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("Год: четыре цифры"));
                Assert.That(save.IsEnabled, Is.False);
            });

            year.Text = "2003";
            var artist = view.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "TagFieldArtist");
            artist.Text = "Other";
            Dispatcher.UIThread.RunJobs();
            Assert.That(save.IsEnabled, Is.True);

            view.ConfirmLeave();
            Assert.That(VisibleText(sheets).Select(t => t.Text), Does.Contain("Не сохранять изменения?"));
            Click(ButtonNamed(sheets, "Продолжить правку"));
            Assert.That(artist.Text, Is.EqualTo("Other"), "the edit stays");

            var outcome = await model.SaveAsync();
            Assert.Multiple(() =>
            {
                Assert.That(outcome!.Result, Is.EqualTo(OwnerTagResult.Saved));
                Assert.That(fixture.Messages.Current?.Text, Is.EqualTo("Теги изменены"));
                Assert.That(fixture.Messages.Current?.Operation, Is.Not.Null, "«Отменить»");
                Assert.That(rig.TagsOf(rig.Library.Read(c => c.Scalar<string>("SELECT path FROM file WHERE id = @f", ("@f", fileId)))!).Artists,
                    Is.EqualTo(new[] { "Other" }));
            });
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task ATagTheFileHadWrongDoesNotStopTheChangeOfAnother()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var (_, trackId, _) = await rig.ImportAsync("Song", "Artist", album: "Album", trackNo: 1500);
        using var fixture = new Fixture(rig.Library);
        var editor = new OwnerTagEditor(rig.Library.Writer, rig.Rewriter, rig.Library.Tags, rig.Files, rig.Library.Storage,
            Path.Combine(rig.Library.Root, "covers"), rig.Library.Time, NullLogger<OwnerTagEditor>.Instance);
        var model = new TagEditorViewModel(editor, fixture.Navigation, fixture.Messages, NullLogger<TagEditorViewModel>.Instance);
        await model.OpenTrackAsync(trackId);
        Assert.That(model.Error(PocketMusic.Health.TagField.TrackNumber), Is.Not.Null);

        model.SetValue(PocketMusic.Health.TagField.Title, "Another");
        Assert.That(model.CanSave, Is.True);
        model.SetValue(PocketMusic.Health.TagField.TrackNumber, "1501");
        Assert.That(model.CanSave, Is.False);
    }

    [AvaloniaTest]
    public async Task TheEditorOfAWebmFileSaysItKeepsTheTagsInTheLibraryAndTheTitleIsRequired()
    {
        await using var rig = await MetadataRig.CreateAsync();
        AudioFiles.Copy("webm-opus.webm", rig.Library.Lib("Clip", "song.webm"));
        await rig.Library.ScanAsync();
        var trackId = rig.Library.Read(c => c.Scalar<long>("SELECT id FROM track"));
        using var fixture = new Fixture(rig.Library);
        var editor = new OwnerTagEditor(rig.Library.Writer, rig.Rewriter, rig.Library.Tags, rig.Files, rig.Library.Storage,
            Path.Combine(rig.Library.Root, "covers"), rig.Library.Time, NullLogger<OwnerTagEditor>.Instance);
        var model = new TagEditorViewModel(editor, fixture.Navigation, fixture.Messages, NullLogger<TagEditorViewModel>.Instance);
        await model.OpenTrackAsync(trackId);
        var view = new TagEditorView(model);
        var window = DesignTestApp.Show(view);
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("Теги этого формата хранятся только в библиотеке"));
            var title = view.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "TagFieldTitle");
            Assert.That(title.IsFocused, Is.True);
            title.Text = " ";
            Dispatcher.UIThread.RunJobs();
            Assert.That(VisibleText(view).Select(t => t.Text), Does.Not.Contain("Укажите название"));
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Assert.Multiple(() =>
            {
                Assert.That(VisibleText(view).Select(t => t.Text), Does.Contain("Укажите название"));
                Assert.That(model.CanSave, Is.False);
            });
        }
        finally { window.Close(); }
    }

    private static Task LyricsCheckedAsync(TempLibrary library) => library.Writer.ExecuteAsync(c => c.Execute(
        "INSERT OR REPLACE INTO lyrics (recording_id, source, fetched_at, outcome) SELECT id, 'lrclib', 1, 'instrumental' FROM recording"));

    private static List<(string? Name, double Top, double Height)> Places(Control view) => Visible<SettingsRow>(view)
        .Select(row => ((string?)Label(row), row.TranslatePoint(new Point(0, 0), view)!.Value.Y, row.Bounds.Height)).ToList();

    private static string? Label(SettingsRow row) => row.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault()?.Text;

    private sealed class NoLyrics : PocketMusic.Core.Metadata.Lrclib.ILyricsFinder
    {
        public bool IsEnabled { get; set; } = true;

        public void Enable()
        {
        }

        public Task<PocketMusic.Core.Metadata.Lrclib.LyricsFindResult> FindAsync(long trackId, CancellationToken cancellationToken = default) =>
            Task.FromResult(PocketMusic.Core.Metadata.Lrclib.LyricsFindResult.NotFound);
    }

    private sealed class ChangingEnrichment : ITrackEnrichment
    {
        public event EventHandler? Changed;

        public void Raise() => Changed?.Invoke(this, EventArgs.Empty);

        public Task<EnrichmentStatus?> GetStatusAsync(long trackId) => Task.FromResult<EnrichmentStatus?>(null);

        public Task SearchAgainAsync(long trackId) => Task.CompletedTask;

        public Task<bool> ChooseAsync(long trackId, EnrichmentCandidate candidate) => Task.FromResult(false);

        public Task KeepAsync(long trackId) => Task.CompletedTask;

        public void EnableMusicBrainz()
        {
        }

        public void EnableCoverArt()
        {
        }
    }

    private sealed class Fixture(TempLibrary library) : IDisposable, IAnalysisWait
    {
        public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UnixEpoch);

        public RecordingNavigation Navigation { get; } = new();

        public HealthSignals Signals { get; } = new();

        public string? Wait { get; set; }

        string? IAnalysisWait.Reason => Wait;

        public event Action? WaitChanged;

        event Action? IAnalysisWait.Changed
        {
            add => WaitChanged += value;
            remove => WaitChanged -= value;
        }

        public void RaiseWait() => WaitChanged?.Invoke();

        public SnackbarQueue Messages { get; } = new(TimeProvider.System, new DesignBehaviorTests.Timeout());

        private HealthReportViewModel? _report;

        private HealthCategoryViewModel? _category;

        public HealthReportViewModel Report(BackgroundSettingsViewModel? background = null, HealthBatch? batch = null) => _report = new HealthReportViewModel(new HealthQueries(library.Database), library.Events, Signals,
            Navigation, Messages, Clock, NullLogger<HealthReportViewModel>.Instance, this, batch, background);

        public HealthCategoryViewModel Category(HealthCategory category, HealthBatch? batch = null, ITrackEnrichment? enrichment = null,
            LegacyTagsFix? legacyTags = null, HealthFixes? fixes = null, AlbumRegroups? albums = null)
        {
            var services = new HealthServices(new HealthDismissals(library.Writer, library.Time, Signals),
                new DuplicateMerger(library.Writer, library.Events, Signals, library.Time), fixes, batch, enrichment, legacyTags, Albums: albums);
            return _category = new HealthCategoryViewModel(new HealthQueries(library.Database), services, library.Events, Signals, Navigation, Messages,
                Clock, NullLogger<HealthCategoryViewModel>.Instance) { Category = category };
        }

        public async Task ReloadAsync()
        {
            if (_report is not null)
            {
                await _report.LoadAsync();
            }

            await SettleAsync();
        }

        /// <summary>
        /// Lets the reads on the pool and the continuations on the UI thread finish: runs until the report and the list (the last made of
        /// each) have nothing in flight, and fails the test when they do not within ten seconds. A change of the library counts from the
        /// moment it is raised, so no queued notification looks idle; the fake clock moves on between the rounds, so that the waits for a
        /// burst of changes end. No fixed time: a read slowed down by a loaded machine is waited for.
        /// </summary>
        /// <returns>
        /// A task that completes when both screens are idle.
        /// </returns>
        public async Task SettleAsync()
        {
            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                Dispatcher.UIThread.RunJobs();
                if (Idle)
                {
                    return;
                }

                if (elapsed.Elapsed >= TimeSpan.FromSeconds(10))
                {
                    throw new AssertionException("The health screens did not settle in 10 s.");
                }

                await Task.Delay(1);
                Clock.Advance(TimeSpan.FromMilliseconds(600));
            }
        }

        private bool Idle => _report?.Idle != false && _category?.Idle != false;

        public void Dispose() => Messages.Dispose();
    }

    private sealed class RecordingNavigation : IHealthNavigation
    {
        public List<string> Calls { get; } = [];

        public List<NavRef> Opened { get; } = [];

        public void Open(NavRef target) => Opened.Add(target);

        public void FindCopy(string query) => Calls.Add("find:" + query);

        public void FindBetterCopy(long trackId) => Calls.Add("better:" + trackId);

        public void Listen(long trackId) => Calls.Add("listen:" + trackId);

        public void AddFiles() => Calls.Add("add-files");

        public void OpenServices() => Calls.Add("services");

        public void OpenTrackDetails(long trackId) => Calls.Add("details:" + trackId);

        public Task<byte[]?> PickImageAsync() => Task.FromResult<byte[]?>(null);
    }
}
