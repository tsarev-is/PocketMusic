using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.Core.Upgrades;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Shell;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Health;
using PocketMusic.Tests.Shell;
using PocketMusic.Tests.Sources.Soulseek;
using PocketMusic.Texts;
using PocketMusic.Upgrades;

namespace PocketMusic.Tests.Upgrades;

/// <summary>
/// The screens of «Улучшения»: the list and the consent of the pilot, its report, the section without passed routes and the Soulseek marks.
/// </summary>
public sealed class UpgradeViewTests
{
    [AvaloniaTest]
    public async Task ThePilotGoesFromTheListThroughTheConsentToTheReport()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        await rig.PublishAsync("Кукушка", "video000001");
        await rig.PublishAsync("Звезда", "video000002");
        await rig.MeasuredAsync();
        using var page = Page.Show(new UpgradePilotView(new UpgradePilotViewModel(rig.Pilot, NullLogger<UpgradePilotViewModel>.Instance)));
        await page.WaitAsync("PilotConfirm");

        // The list is chosen by the owner, with the traffic it may take; nothing is asked for.
        Assert.That(page.Find<TextBlock>("PilotChosen").Text, Does.StartWith("Выбрано: 2 трека · около "));
        Assert.That(page.All<TrackRow>().Count(), Is.EqualTo(2));
        foreach (var check in page.All<CheckBox>())
            check.IsChecked = false;
        Assert.That((page.Find<TextBlock>("PilotChosen").Text, page.Find<Button>("PilotConfirm").IsEnabled), Is.EqualTo(("Ничего не выбрано", false)));
        Assert.That(page.Find<Button>("PilotConfirm").IsEffectivelyVisible, Is.False);
        page.All<CheckBox>().First().IsChecked = true;
        page.Click("PilotConfirm");
        await page.WaitAsync("PilotAllow");
        Assert.That(page.Text, Has.Some.Contains("Список готов: 1 трек. Нужно ваше согласие"));

        // The consent tells what goes out; closing it gives nothing.
        page.Click("PilotAllow");
        var consent = string.Join(" ", page.TextOf(page.Find<Control>("PilotConsent")));
        Assert.That(consent, Does.Contain("исполнитель и название").And.Contain("Когда трек уже звучит хорошо, Pocket Music больше не ищет копию")
            .And.Contain("5 треков и 50 МБ в сутки"));
        Assert.That((rig.Services.QualityUpgrades.Enabled, rig.Source.Requests), Is.EqualTo((false, 0)));
        page.Click("PilotConsentAllow");
        await page.WaitAsync("PilotStop");
        Assert.That(rig.Services.QualityUpgrades.Enabled, Is.True);

        rig.Source.Stream = _ => UpgradeRig.Opus();
        rig.H.Engine.Scripts.Enqueue(rig.Download());
        await Task.Run(() => rig.Work.RunAsync(CancellationToken.None));
        await page.WaitAsync("PilotClose");
        Assert.Multiple(() =>
        {
            Assert.That(page.Find<SettingsRow>("PilotRouteFormat").Description,
                Is.EqualTo("Ниже цели: 1 · найдены копии: 1 · та же версия: 1 · заменены: 1 · трафик 3,1 МБ · запросы для треков на цели: 0"));
            Assert.That(page.Find<SettingsRow>("PilotRouteFormat").Value, Does.StartWith("Улучшены 100 % треков"));
            Assert.That(page.Find<SettingsRow>("PilotDecisionFormat").Value,
                Is.EqualTo("Не включится, нет данных: проверка на ложные замены, скорость обычных загрузок"));
            Assert.That(page.Find<SettingsRow>("PilotSpeed").Value, Is.EqualTo("до пробы 10 с · во время пробы не измерено"));
        });

        // The closed report is the end: no new list is offered.
        page.Click("PilotClose");
        await page.WaitAsync(() => page.All<Button>().All(b => b.Name != "PilotClose"), "the closed report");
        Assert.That(page.All<Button>().Any(b => b.Name is "PilotConfirm" or "PilotAllow"), Is.False);
        Assert.That((page.Text.Contains("Закончена"), rig.Services.QualityUpgrades.Enabled), Is.EqualTo((true, false)));
    }

    [AvaloniaTest]
    public async Task StopIsOfferedWhileThePilotRuns_AndWithdrawsTheConsent()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        await rig.StartAsync(await rig.PublishAsync("Кукушка", "video000001"));
        using var page = Page.Show(new UpgradePilotView(new UpgradePilotViewModel(rig.Pilot, NullLogger<UpgradePilotViewModel>.Instance)));
        await page.WaitAsync("PilotStop");

        page.Click("PilotStop");
        await page.WaitAsync("PilotAllow");

        Assert.That(rig.Services.QualityUpgrades.Enabled, Is.False);
    }

    [AvaloniaTest]
    public async Task WithoutATrackBelowTheTargetThePilotSaysSo()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        using var page = Page.Show(new UpgradePilotView(new UpgradePilotViewModel(rig.Pilot, NullLogger<UpgradePilotViewModel>.Instance)));

        await page.WaitAsync(() => page.Text.Contains("Подходящих треков нет"), "the empty state");

        Assert.That(page.All<Button>().Any(b => b.Name == "PilotConfirm"), Is.False);
    }

    [AvaloniaTest]
    public async Task UntilTheCopyCheckIsCalibratedThePilotExplainsItself()
    {
        await using var rig = await UpgradeRig.CreateAsync(calibration: Core.Analysis.CopyCalibration.FromRun(1, 1, 1, 1));
        await rig.PublishAsync("Кукушка", "video000001");
        using var page = Page.Show(new UpgradePilotView(new UpgradePilotViewModel(rig.Pilot, NullLogger<UpgradePilotViewModel>.Instance)));

        await page.WaitAsync(() => page.Text.Contains("Пока недоступна"), "the stage");

        Assert.That(page.Text, Has.Some.Contains("Сравнение копий ещё настраивается"));
        Assert.That(page.All<Button>().Any(b => b.Name?.StartsWith("Pilot", StringComparison.Ordinal) == true), Is.False);
    }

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

    // 6.3: no route passed, so there is no switch of the upgrades; the marks alone are left.
    [AvaloniaTest]
    public async Task AfterThePilotWithoutAPassedRouteOnlyTheSoulseekMarksAreLeft()
    {
        await using var rig = await UpgradeRig.CreateAsync();
        using var marks = new MarksRig(await SoulseekFixture.CreateAsync());
        await rig.StartAsync(await rig.PublishAsync("Кукушка", "video000001"));
        var navigator = new Navigation();
        using var page = Page.Show(new UpgradesView(new UpgradesViewModel(rig.Pilot, marks.Marks, navigator, NullLogger<UpgradesViewModel>.Instance)));
        await page.WaitAsync(() => page.Rows.Contains("Проба улучшений"), "the pilot");

        Assert.That(page.All<SettingsCard>().Single().Children, Has.Count.EqualTo(2));

        // The look finds nothing better: 0 % of the tracks.
        await Task.Run(() => rig.Work.RunAsync(CancellationToken.None));
        await page.WaitAsync(() => page.Find<SettingsRow>("UpgradePilotRow").Value == "Закончена", "the end of the pilot");
        await Task.Run(() => rig.Pilot.CloseAsync());
        await page.WaitAsync(() => !page.Rows.Contains("Проба улучшений"), "the closed report");

        Assert.Multiple(() =>
        {
            Assert.That(page.Rows, Is.EqualTo(new[] { "Отметки Soulseek" }));
            Assert.That(page.Text, Has.None.Contains("Улучшать качество"));
        });
        page.ClickRow("SoulseekMarksRow");
        Assert.That(navigator.Opened, Is.EqualTo(new NavRef[] { new SoulseekMarksRef() }));
    }

    [AvaloniaTest]
    public async Task TheSwitchIsInTheUpgrades_AndTurnsOnByTheSheetTheFirstTime()
    {
        await using var pilot = await UpgradeRig.CreateAsync();
        using var marks = new MarksRig(await SoulseekFixture.CreateAsync());
        await using var rig = await AlbumQualityRig.CreateAsync(on: false);
        var quality = new AlbumQualityViewModel(rig.Services, rig.Offers, new MemorySettings(), NullLogger<AlbumQualityViewModel>.Instance);
        var view = new UpgradesView(new UpgradesViewModel(pilot.Pilot, marks.Marks, new Navigation(), NullLogger<UpgradesViewModel>.Instance, quality));
        var host = new SheetHost { Page = view };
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
