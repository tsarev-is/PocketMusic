using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Background;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.Core.Upgrades;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Background;
using PocketMusic.Tests.Health;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Shell;
using PocketMusic.Tests.Sources.Soulseek;
using PocketMusic.Texts;
using PocketMusic.Upgrades;

namespace PocketMusic.Tests.Upgrades;

/// <summary>
/// The search of better copies on its screens: the switch of the albums and the Soulseek marks.
/// </summary>
public sealed class UpgradeViewTests
{
    [AvaloniaTest]
    public async Task ALongListOfMarksKeepsOnlyTheRowsInSight()
    {
        using var rig = new MarksRig(await SoulseekFixture.CreateAsync());
        var tracks = new List<long>();
        for (var i = 0; i < 400; i++)
            tracks.Add(await rig.TrackAsync("Песня " + i));
        await rig.MarkAllAsync();
        using var page = Page.Show(new SoulseekMarksView(new SoulseekMarksViewModel(rig.Marks, NullLogger<SoulseekMarksViewModel>.Instance)));
        await page.WaitAsync(() => page.Text.Contains("Песня 0"), "the first mark");

        var list = page.Find<ItemsControl>("MarkedTracks");
        Assert.That(list.ItemCount, Is.EqualTo(401), "the heading and the marks");
        Assert.That(page.All<SettingsRow>(), Has.Count.LessThan(40));
        var row = page.Row("Песня 3");

        await Task.Run(() => rig.Marks.MarkAsync(tracks[1], false));
        await page.WaitAsync(() => !page.Text.Contains("Песня 1"), "the mark taken away");
        Assert.That(page.Row("Песня 3"), Is.SameAs(row), "the other rows are not made anew");

        list.ScrollIntoView(list.ItemCount - 1);
        await page.WaitAsync(() => page.Text.Contains("Песня 399"), "the last mark");
        list.ScrollIntoView(0);
        await page.WaitAsync(() => page.All<SettingsRow>().Any(r => r.Name == "MarksEnabled" && r.IsEffectivelyVisible), "the switch again");
    }

    // «Отметки Soulseek» are a row of the Soulseek settings; the page behind it has the switch and the list.
    [AvaloniaTest]
    public async Task TheMarksAreOpenedFromTheSoulseekSettings_WhichTellWhetherTheyAreOn()
    {
        var fixture = await SoulseekFixture.CreateAsync();
        using var rig = new MarksRig(fixture);
        fixture.BuildRunner();
        var navigator = new Navigation();
        using var page = Page.Show(new SoulseekSettingsView(new SoulseekSettingsViewModel(fixture.Session, fixture.Coordinator, rig.Marks, navigator)));
        await page.WaitAsync(() => page.Find<SettingsRow>("SoulseekMarksRow").Value == "Выключены", "the marks as they are");

        await Task.Run(() => rig.Marks.SetEnabledAsync(true));
        await page.WaitAsync(() => page.Find<SettingsRow>("SoulseekMarksRow").Value == "Включены", "the consent given on the other page");
        page.ClickRow("SoulseekMarksRow");
        Assert.That(navigator.Opened, Is.EqualTo(new NavRef[] { new SoulseekMarksRef() }));
    }

    [AvaloniaTest]
    public async Task TheSwitchOfTheAlbumsIsInTheBackgroundProcesses_AndTurnsOnByTheSheetTheFirstTime()
    {
        await using var rig = await AlbumQualityRig.CreateAsync(on: false);
        var quality = new AlbumQualityViewModel(rig.Services, rig.Offers, new MemorySettings(), NullLogger<AlbumQualityViewModel>.Instance);
        var host = new SheetHost { Page = new BackgroundSettingsView(Background(quality)) };
        var window = DesignTestApp.Show(host);
        try
        {
            SettingsRow Row() => window.GetVisualDescendants().OfType<SettingsRow>().Single(row => row.Name == "AlbumQualitySwitch");
            void Press(string name)
            {
                var button = name == "switch" ? (Button)Row().FocusTarget : window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name);
                button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                ShellHarness.Wait(TimeSpan.FromMilliseconds(30));
            }

            Assert.That((Row().Label, Row().Description, Row().IsOn), Is.EqualTo((AlbumQualityTexts.Switch, AlbumQualityTexts.SwitchHint, false)));
            Press("switch");
            Assert.That(host.IsOpen, Is.True);
            Press("AlbumQualityAccept");
            ShellHarness.PumpUntil(() => Row().IsOn);
            Assert.That(rig.Services.AlbumQuality.Enabled, Is.True);

            Press("switch");
            ShellHarness.PumpUntil(() => !Row().IsOn);
            Assert.That(rig.Services.AlbumQuality.Enabled, Is.False);
            Press("switch");
            ShellHarness.PumpUntil(() => Row().IsOn);
            Assert.That((rig.Services.AlbumQuality.Enabled, Row().IsOn), Is.EqualTo((true, true)), "the sheet comes once");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task UnderTheSwitchTheOwnerChoosesTheGoodEnoughQuality()
    {
        await using var rig = await AlbumQualityRig.CreateAsync();
        var quality = new AlbumQualityViewModel(rig.Services, rig.Offers, new MemorySettings(), NullLogger<AlbumQualityViewModel>.Instance, quality: rig.Quality);
        var host = new SheetHost { Page = new BackgroundSettingsView(Background(quality)) };
        var window = DesignTestApp.Show(host);
        try
        {
            SettingsRow Row(string name) => window.GetVisualDescendants().OfType<SettingsRow>().Single(row => row.Name == name);
            void Choose(string label)
            {
                window.GetVisualDescendants().OfType<RadioButton>().Single(option => Avalonia.Automation.AutomationProperties.GetName(option) == label)
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                ShellHarness.Wait(TimeSpan.FromMilliseconds(30));
            }

            var rows = window.GetVisualDescendants().OfType<SettingsRow>().Select(row => row.Name).ToList();
            Assert.That(rows.IndexOf("QualityGoalRow") - rows.IndexOf("QualityWhenFoundRow"), Is.EqualTo(1), "under «Когда найдена лучшая копия»");
            Assert.That((Row("QualityGoalRow").Label, Row("QualityGoalRow").Value, Row("QualityGoalRow").Description),
                Is.EqualTo(("Достаточное качество", "Обычное", AlbumQualityTexts.GoalHint)));

            Row("QualityGoalRow").FocusTarget.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            ShellHarness.PumpUntil(() => host.IsOpen);
            Assert.That(window.GetVisualDescendants().OfType<RadioButton>().Select(Avalonia.Automation.AutomationProperties.GetName), Is.EqualTo(new[]
            {
                "Обычное: Opus 128, MP3 и AAC 256", "MP3 320: также MP3 V0, AAC 256 и Opus 160", "Без потерь: только FLAC и другие форматы без потерь",
            }));
            Choose("MP3 320: также MP3 V0, AAC 256 и Opus 160");
            ShellHarness.PumpUntil(() => Row("QualityGoalRow").Value == "MP3 320");
            Assert.That((rig.Quality.Goal, host.IsOpen), Is.EqualTo((QualityGoal.High, false)));

        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task ReplaceAutomaticallyIsChosenAfterItsSheet_OnlyWhileTheCheckIsOn()
    {
        await using var rig = await AlbumQualityRig.CreateAsync(on: false);
        var quality = new AlbumQualityViewModel(rig.Services, rig.Offers, new MemorySettings(), NullLogger<AlbumQualityViewModel>.Instance, quality: rig.Quality);
        var host = new SheetHost { Page = new BackgroundSettingsView(Background(quality)) };
        var window = DesignTestApp.Show(host);
        try
        {
            SettingsRow Row(string name) => window.GetVisualDescendants().OfType<SettingsRow>().Single(row => row.Name == name);
            void Press(Control control)
            {
                control.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                ShellHarness.Wait(TimeSpan.FromMilliseconds(30));
            }

            // A sheet closed before may still be leaving: it takes no press any more.
            void Choose(string label) => Press(window.GetVisualDescendants().OfType<RadioButton>()
                .Single(option => Avalonia.Automation.AutomationProperties.GetName(option) == label && option.IsEffectivelyEnabled));

            var rows = window.GetVisualDescendants().OfType<SettingsRow>().Select(row => row.Name).ToList();
            Assert.That(rows.IndexOf("QualityWhenFoundRow") - rows.IndexOf("AlbumQualitySwitch"), Is.EqualTo(1), "next to the switch");
            Assert.That((Row("QualityWhenFoundRow").Label, Row("QualityWhenFoundRow").Value, Row("QualityWhenFoundRow").IsEnabled),
                Is.EqualTo(("Когда найдена копия лучше", "Предлагать", false)), "not without the check");

            await rig.Services.AlbumQuality.SetAsync(true);
            ShellHarness.PumpUntil(() => Row("QualityWhenFoundRow").IsEnabled);
            Press(Row("QualityWhenFoundRow").FocusTarget);
            ShellHarness.PumpUntil(() => host.IsOpen);
            Choose("Заменять автоматически");
            ShellHarness.PumpUntil(() => window.GetVisualDescendants().OfType<Control>().Any(control => control.Name == "QualityReplaceSheet"));
            var sheet = window.GetVisualDescendants().OfType<Control>().Single(control => control.Name == "QualityReplaceSheet")
                .GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text ?? "").ToList();
            Assert.That(sheet, Does.Contain(AlbumQualityTexts.ReplaceDownloads).And.Contain(AlbumQualityTexts.ReplaceKept)
                .And.Contain("Только на Wi-Fi без тарификации, пока телефоном не пользуются, не больше 20 треков и 250 МБ в день. Телефон на зарядке, либо заряд больше 30 %, энергосбережение выключено и включено «Работать от батареи»."));
            Assert.That(rig.Services.QualityReplacement.Enabled, Is.False, "nothing before the answer");

            Press(window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "QualityReplaceAccept" && button.IsEffectivelyEnabled));
            ShellHarness.PumpUntil(() => Row("QualityWhenFoundRow").Value == "Заменять автоматически");
            Assert.That(rig.Services.QualityReplacement.Enabled, Is.True);

            Press(Row("QualityWhenFoundRow").FocusTarget);
            ShellHarness.PumpUntil(() => host.IsOpen);
            Choose("Предлагать");
            ShellHarness.PumpUntil(() => Row("QualityWhenFoundRow").Value == "Предлагать");
            Assert.That((rig.Services.QualityReplacement.Enabled, host.IsOpen), Is.EqualTo((false, false)), "«Предлагать» asks nothing");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task MarksThatCannotBeReadOfferToTryAgain()
    {
        using var rig = new MarksRig(await SoulseekFixture.CreateAsync());
        await rig.TrackAsync("Кукушка");
        await rig.MarkAllAsync();
        await rig.Marks.Ready;
        await rig.ExecuteAsync("ALTER TABLE upgrade_mark_find RENAME TO upgrade_mark_find_away");
        using var page = Page.Show(new SoulseekMarksView(new SoulseekMarksViewModel(rig.Marks, NullLogger<SoulseekMarksViewModel>.Instance)));
        await page.WaitAsync(() => page.Text.Contains("Не удалось прочитать данные на телефоне."), "the failure");
        Assert.That(page.Text, Has.None.Contains("Отмеченных треков нет"));

        await rig.ExecuteAsync("ALTER TABLE upgrade_mark_find_away RENAME TO upgrade_mark_find");
        page.All<ErrorState>().Single().GetVisualDescendants().OfType<Button>().Single().Command!.Execute(null);
        await page.WaitAsync(() => page.Text.Contains("Кукушка"), "the marked track");
        Assert.That(page.Text, Has.None.Contains("Не удалось прочитать"));
    }

    [AvaloniaTest]
    public async Task TheMarksAskForTheirOwnConsent_AndListTheTracks()
    {
        using var rig = new MarksRig(await SoulseekFixture.CreateAsync());
        var track = await rig.TrackAsync("Кукушка");
        using var page = Page.Show(new SoulseekMarksView(new SoulseekMarksViewModel(rig.Marks, NullLogger<SoulseekMarksViewModel>.Instance)));
        await page.WaitAsync(() => page.Text.Contains("Отмеченных треков нет"), "the empty list");

        await Task.Run(() => rig.Marks.MarkAsync(track, true));
        await page.WaitAsync(() => page.Text.Contains("Кукушка"), "the marked track");
        Assert.That(page.Text, Has.Some.Contains("Artist · Ждёт поиска"));

        page.ClickRow("MarksEnabled");
        var consent = string.Join(" ", page.TextOf(page.Find<Control>("MarksConsent")));
        Assert.That(consent, Does.Contain("исполнитель и название отмеченных треков").And.Contain("Сам он клиент не подключает").And.Contain("по вашему нажатию"));
        Assert.That(rig.Marks.Enabled, Is.False);
        page.Click("MarksConsentAllow");
        await page.WaitAsync(() => page.Find<SettingsRow>("MarksEnabled").IsOn == true, "the switch");
        page.ClickRow("MarksEnabled");
        await page.WaitAsync(() => !rig.Marks.Enabled, "the withdrawal without a question");

        page.All<Button>().Single(b => Avalonia.Automation.AutomationProperties.GetName(b) == "Убрать отметку, Кукушка")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await page.WaitAsync(() => page.Text.Contains("Отмеченных треков нет"), "the empty list again");
    }

    [AvaloniaTest]
    public async Task ACopyFoundForAMarkWaitsInReview_AndIsDownloadedByThePress()
    {
        using var rig = new MarksRig(await SoulseekFixture.CreateAsync());
        var (kept, refused) = (await rig.TrackAsync("Кукушка"), await rig.TrackAsync("Звезда"));
        await rig.FoundAsync(kept, "Кукушка");
        await rig.FoundAsync(refused, "Звезда");
        using var model = rig.Downloads();
        using var page = Page.Show(new Downloads.DownloadsView(model));
        await model.RefreshAsync();
        await page.WaitAsync(() => page.Text.Contains("Artist - Кукушка"), "the copy in «Нужна проверка»");
        Assert.That(page.Text, Has.Exactly(2).EqualTo("Soulseek: MP3 320 вместо MP3 128 · 8 МБ"));

        page.ClickIn("Artist - Звезда");
        page.Click("FindReject");
        await page.WaitAsync(() => !page.Text.Contains("Artist - Звезда"), "the refused copy is gone");
        Assert.That(rig.Jobs, Is.Zero, "nothing is downloaded without the press");
        await page.WaitAsync(() => page.All<BottomSheet>().Count == 0, "the closed sheet");

        page.ClickIn("Artist - Кукушка");
        page.Click("FindReplace");
        await page.WaitAsync(() => rig.Jobs == 1, "the download");
        await page.WaitAsync(() => !page.Text.Contains("Soulseek: MP3 320 вместо MP3 128 · 8 МБ"), "the row of the mark is gone");
        Assert.That(await Task.Run(() => rig.Marks.IsMarkedAsync(refused)), Is.True, "the mark of a refused copy stays");
    }

    private static BackgroundSettingsViewModel Background(AlbumQualityViewModel? albums = null) =>
        new(new BackgroundSwitches(new MemorySettings()), new BackgroundProcesses(new BackgroundProcessesTests.Runner(), new FakeNetwork(), new FakePlaying()),
            new SnackbarQueue(TimeProvider.System, new DesignBehaviorTests.Timeout(60)), new ExternalServices(new MemorySettings()), albums);

    private sealed class Navigation : INavigator
    {
        public List<NavRef> Opened { get; } = [];

        public bool CanOpen(NavRef target) => true;

        public bool Open(NavRef target)
        {
            Opened.Add(target);
            return true;
        }
    }

    private sealed class MarksRig : IDisposable
    {
        private readonly SoulseekFixture _fixture;

        public MarksRig(SoulseekFixture fixture)
        {
            _fixture = fixture;
            fixture.BuildRunner();
            var library = fixture.Library;
            var rejections = new ReplacementRejections(library.Writer, library.Time);
            var copies = new BetterCopySearch(library.Writer, Search.OnlineRig.Create(library, new Search.FakeSource(), fixture.Network), rejections,
                fixture.Downloads.Swaps(), fixture.Coordinator, library.Time, library.Log.For<BetterCopySearch>());
            Marks = new SoulseekMarks(library.Writer, fixture.Session, fixture.Services, copies, rejections, new MemorySettings(), new BackgroundNetwork(), library.Time,
                library.Log.For<SoulseekMarks>());
        }

        public SoulseekMarks Marks { get; }

        public long Jobs => _fixture.Library.Count("SELECT count(*) FROM download_job");

        public Downloads.DownloadsViewModel Downloads() => new(_fixture.Coordinator, new Navigation(), _fixture.Downloads.Settings, _fixture.Library.Storage,
            time: _fixture.Library.Time, marks: Marks);

        public Task ExecuteAsync(string sql) => _fixture.Library.Writer.ExecuteAsync(c => c.Execute(sql));

        public Task MarkAllAsync() => _fixture.Library.Writer.ExecuteAsync(c => c.Execute(
            "INSERT INTO upgrade_mark (track_id, expected_file_id, created_at) SELECT track_id, file_id, track_id FROM track_file WHERE is_primary = 1"));

        /// <summary>
        /// A marked track with the copy a search of the mark found.
        /// </summary>
        public async Task FoundAsync(long track, string title)
        {
            await Marks.MarkAsync(track, true);
            var hit = new SoulseekHit(new("peer", true, 0, 200_000), new($@"Music\Artist\2003 - Album [MP3 320]\01. Artist - {title}.mp3", 8_000_000, Seconds: 200, Bitrate: 320));
            await _fixture.Library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO upgrade_mark_find (track_id, hit_json, found_at) VALUES (@t, @hit, 1)",
                ("@t", track), ("@hit", System.Text.Json.JsonSerializer.Serialize(hit, SoulseekJson.Default.SoulseekHit))));
        }

        public async Task<long> TrackAsync(string title)
        {
            var (track, file) = await _fixture.Library.TrackAsync(title);
            await _fixture.Library.AnalysedAsync(file, kbps: 128);
            return track;
        }

        public void Dispose()
        {
            Marks.Dispose();
            Task.Run(async () => await _fixture.DisposeAsync()).GetAwaiter().GetResult();
        }
    }

    /// <summary>
    /// A page in a window with the place for sheets.
    /// </summary>
    private sealed class Page : IDisposable
    {
        private readonly Window _window;

        private Page(Window window)
        {
            _window = window;
        }

        public IReadOnlyList<string> Text => TextOf(_window);

        public IReadOnlyList<string> Rows => All<SettingsRow>().Where(row => row.IsEffectivelyVisible).Select(row => TextOf(row)[0]).ToList();

        public static Page Show(Control view) => new(DesignTestApp.Show(new SheetHost { Page = view }));

        public IReadOnlyList<string> TextOf(Visual root) =>
            root.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible && !string.IsNullOrEmpty(text.Text)).Select(text => text.Text!).ToList();

        public IReadOnlyList<T> All<T>() => _window.GetVisualDescendants().OfType<T>().ToList();

        public T Find<T>(string name) where T : Control => All<T>().Single(control => control.Name == name);

        public void Click(string name) => Raise(Find<Button>(name));

        public void ClickRow(string name) => Raise((Button)Find<SettingsRow>(name).FocusTarget);

        public SettingsRow Row(string title) => All<SettingsRow>().Single(row => row.IsEffectivelyVisible && TextOf(row).Contains(title));

        /// <summary>
        /// Presses the action of the row with a title.
        /// </summary>
        public void ClickIn(string title) =>
            Raise(Row(title).GetVisualDescendants().OfType<Button>().Last());

        public Task WaitAsync(string name) => WaitAsync(() => All<Control>().Any(control => control.Name == name && control.IsEffectivelyVisible), name);

        public async Task WaitAsync(Func<bool> condition, string what)
        {
            await DownloadHarness.WaitUntilAsync(() =>
            {
                Dispatcher.UIThread.RunJobs();
                _window.UpdateLayout();
                return condition();
            }, what);
        }

        public void Dispose() => _window.Close();

        private void Raise(Button button)
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            _window.UpdateLayout();
        }
    }
}
