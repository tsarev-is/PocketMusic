using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Playback;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Recommendations;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Tests.Recommendations;
using PocketMusic.Tests.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Analysis.Sound;

/// <summary>
/// The page «Анализ звучания» in every state of the model, its row in «Рекомендации», and the part «Звучание» of the sheet «О треке».
/// </summary>
public sealed class SoundViewTests
{
    private sealed class Navigation : INavigator
    {
        internal List<NavRef> Opened { get; } = [];

        public bool CanOpen(NavRef target) => true;

        public bool Open(NavRef target)
        {
            Opened.Add(target);
            return true;
        }
    }

    private sealed class Page : IAsyncDisposable
    {
        private readonly Window _window;

        private Page(SoundRig rig)
        {
            Rig = rig;
            Model = new(rig.Installer, rig.Store, rig, rig.Library.Events, Navigator, rig.Library.Time, rig.Library.Log.For<SoundAnalysisViewModel>());
            View = new(Model);
            _window = DesignTestApp.Show(View);
            Dispatcher.UIThread.RunJobs();
        }

        internal static async Task<Page> OpenAsync(bool installed = false) => new(await SoundRig.CreateAsync(installed));

        internal SoundRig Rig { get; }
        internal Navigation Navigator { get; } = new();
        internal SoundAnalysisViewModel Model { get; }
        internal SoundAnalysisView View { get; }

        internal T Get<T>(string name) where T : Control => View.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

        internal string? Status => Get<SettingsRow>("SoundModelStatus").Value;

        internal Button Action => Get<Button>("SoundModelAction");

        internal string? ActionLabel => AutomationProperties.GetName(Action);

        internal void Click()
        {
            Action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }

        internal void Until(string status) => ShellHarness.PumpUntil(() => Status == status);

        public async ValueTask DisposeAsync()
        {
            _window.Close();
            await Rig.DisposeAsync();
        }
    }

    [AvaloniaTest]
    public async Task TheOwnerSeesTheSizeDownloadsFollowsTheProgressAndDeletes()
    {
        await using var page = await Page.OpenAsync();
        for (var i = 1; i <= 2; i++) await page.Rig.AddAsync(i, analyzed: true);
        Assert.That((page.Status, page.ActionLabel), Is.EqualTo(("Модель не установлена", "Скачать модель (≈ 600 КБ)")));
        Assert.That(page.Get<ProgressIndicator>("SoundModelProgress").IsVisible, Is.False);
        Assert.That(page.Get<TextBlock>("SoundProgress").IsVisible, Is.False);
        Assert.That(page.Rig.Server.Requests, Is.Empty, "opening the page asks for nothing");

        page.Rig.Server.HangsAfter = 150_000;
        page.Click();
        ShellHarness.PumpUntil(() => page.Status == "Скачивание: 150 КБ из 600 КБ");
        Assert.That(page.ActionLabel, Is.EqualTo("Отменить"));
        Assert.That(page.Get<ProgressIndicator>("SoundModelProgress").IsVisible, Is.True);
        Assert.That(page.Get<ProgressIndicator>("SoundModelProgress").GetVisualDescendants().OfType<ProgressBar>().Single().Value, Is.EqualTo(0.25).Within(0.001));
        page.Click();
        page.Until("Модель не установлена");

        page.Rig.Server.HangsAfter = null;
        page.Click();
        page.Until("Модель установлена");
        Assert.That(page.ActionLabel, Is.EqualTo("Удалить модель"));
        string? Progress() => page.Get<TextBlock>("SoundProgress").Text;
        page.Rig.Library.Time.Advance(TimeSpan.FromSeconds(1));
        ShellHarness.PumpUntil(() => Progress() == "Анализ звучания: 0 из 2");
        await page.Rig.Sound.RunAsync(default);
        ShellHarness.PumpUntil(() =>
        {
            page.Rig.Library.Time.Advance(TimeSpan.FromSeconds(1));
            return Progress() == "Анализ звучания: 2 из 2";
        });

        page.Click();
        page.Until("Модель не установлена");
        // The label changes as soon as deletion starts; the files go a moment later, off the UI thread.
        ShellHarness.PumpUntil(() => !Directory.Exists(page.Rig.Server.Root));
        Assert.That(Directory.Exists(page.Rig.Server.Root), Is.False);
    }

    [AvaloniaTest]
    public async Task TheCountFollowsTheAudioAnalysisAndTheLibraryToo()
    {
        await using var page = await Page.OpenAsync(installed: true);
        for (var i = 1; i <= 2; i++) await page.Rig.AddAsync(i, analyzed: i == 1);
        await page.Rig.Sound.RunAsync(default);
        void Until(string text) => ShellHarness.PumpUntil(() =>
        {
            page.Rig.Library.Time.Advance(TimeSpan.FromSeconds(1));
            return page.Get<TextBlock>("SoundProgress").Text == text;
        });
        Until("Анализ звучания: 1 из 2");
        page.Rig.Announced.Clear();

        // The last file cannot be read: only the audio analysis says so.
        page.Rig.Plain.Measure = _ => throw new InvalidDataException();
        page.Rig.BeforeDecode = _ => throw new InvalidDataException();
        await page.Rig.Work.RunAsync(priority: false, default);
        Until("Анализ звучания: 2 из 2");

        var added = await page.Rig.AddAsync(3);
        page.Rig.Library.Events.Raise(new([added.TrackId!.Value], LibraryChangeKind.Added));
        Until("Анализ звучания: 2 из 3");
        await page.Rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET publish_state='missing' WHERE id=@f", ("@f", added.FileId)));
        page.Rig.Library.Events.Raise(new([added.TrackId!.Value], LibraryChangeKind.Missing));
        Until("Анализ звучания: 2 из 2");
        Assert.That(page.Rig.Announced, Is.Empty, "without one event of the sound");
    }

    [AvaloniaTest]
    public async Task EveryProblemNamesItsReasonAndItsAction()
    {
        await using var page = await Page.OpenAsync();
        var server = page.Rig.Server;

        server.Network.IsConnected = false;
        page.Click();
        page.Until("Нет сети");
        Assert.That(page.ActionLabel, Is.EqualTo("Повторить"));

        server.Network.IsConnected = true;
        server.Unreachable = true;
        page.Click();
        page.Until("Сервер недоступен");
        Assert.That(page.ActionLabel, Is.EqualTo("Повторить"));

        server.Unreachable = false;
        server.BreaksAfter = 100_000;
        page.Click();
        page.Until("Скачивание прервано");
        Assert.That(page.ActionLabel, Is.EqualTo("Продолжить"));

        server.BreaksAfter = null;
        server.FreeSpace = 1000;
        page.Click();
        page.Until("Мало места: нужно ≈ 600 КБ");
        Assert.That(page.ActionLabel, Is.EqualTo("Освободить место"));
        page.Click();
        Assert.That(page.Navigator.Opened, Is.EqualTo(new NavRef[] { new SettingsStorageRef() }));

        // Back from «Хранилище» with space again.
        server.FreeSpace = 10_000_000_000;
        page.Model.StopObserving();
        page.Model.StartObserving();
        Dispatcher.UIThread.RunJobs();
        Assert.That(page.ActionLabel, Is.EqualTo("Повторить"));
        server.Changed = 1;
        page.Click();
        page.Until("Файл модели повреждён");
        Assert.That(page.ActionLabel, Is.EqualTo("Скачать снова"));

        server.Changed = null;
        page.Click();
        page.Until("Модель установлена");
    }

    [Test]
    public void TheRealModelSaysItsSizeAndANewVersionIsOffered()
    {
        var size = DiscogsEffNet.Spec.Size;

        Assert.That(SoundTexts.Action(SoundModelState.Missing, size), Is.EqualTo("Скачать модель (≈ 35 МБ)"));
        Assert.That(SoundTexts.Status(SoundModelState.Outdated, 0, size), Is.EqualTo("Доступна новая модель"));
        Assert.That(SoundTexts.Action(SoundModelState.Outdated, size), Is.EqualTo("Скачать (≈ 35 МБ)"));
        Assert.That(SoundTexts.Progress(1240, 5000), Is.EqualTo("Анализ звучания: 1 240 из 5 000"));
    }

    [AvaloniaTest]
    public async Task TheRowStandsInTheRecommendationsOnlyWhenTheBuildOffersTheModel()
    {
        await using var rig = await SoundRig.CreateAsync(installed: false);
        await using var taste = await TasteRig.CreateAsync();
        var playback = new CoordinatorPlayback();
        using var messages = new SnackbarQueue(playback.Clock, new DesignBehaviorTests.Timeout());
        var navigator = new Navigation();
        RecommendationSettingsGroup Group(SoundModelInstaller installer)
        {
            var actions = new RecommendationActions(taste.Reactions, taste.Exposures, taste.Session, taste.Settings, playback, messages,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<RecommendationActions>.Instance);
            var sound = new SoundAnalysisViewModel(installer, rig.Store, rig, rig.Library.Events, navigator, rig.Library.Time, rig.Library.Log.For<SoundAnalysisViewModel>());
            return new(new(actions, new(taste.Affinities, taste.Graph), navigator, messages, sound));
        }

        using var closed = rig.Server.Installer(mayDownload: false);
        Assert.That(Group(closed).GetVisualDescendants().OfType<SettingsRow>().Select(r => r.Label), Does.Not.Contain("Анализ звучания"));
        var group = Group(rig.Installer);
        var window = DesignTestApp.Show(group);
        try
        {
            var rows = group.GetVisualDescendants().OfType<SettingsRow>().ToList();
            var row = rows.Single(r => r.Name == "SoundAnalysisRow");
            Assert.That(rows[^1].Name, Is.EqualTo("ResetProfileRow"), "the dangerous row stays the last");
            Assert.That((row.Label, row.Value), Is.EqualTo(("Анализ звучания", "Модель не установлена")));
            ((Button)row.FocusTarget).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(navigator.Opened, Is.EqualTo(new NavRef[] { new SettingsSoundRef() }));

            await rig.Installer.DownloadAsync();
            ShellHarness.PumpUntil(() => row.Value == "Модель установлена");
        }
        finally { window.Close(); }
    }

    private static TrackSound Sound(double? bpm = 123.6, double relaxed = 0.2, double voice = 0.8, double? arousal = 6.4) => new(SoundState.Done, bpm,
        new(0.1, 0.3, 0.4, relaxed, 0.2), voice, arousal, [new("Electronic---Synth-pop", 0.5), new("Electronic---Electro", 0.2), new("Pop---Ballad", 0.05)]);

    [Test]
    public void TheSoundOfATrackIsOneLine()
    {
        Assert.That(SoundTexts.Describe(Sound()), Is.EqualTo("124 BPM · Энергичное · С вокалом · Synth-pop, Electro"));
        Assert.That(SoundTexts.Describe(Sound(bpm: null, relaxed: 0.9, voice: 0.1)), Is.EqualTo("Темп не определён · Спокойное · Инструментал · Synth-pop, Electro"));
        Assert.That(SoundTexts.Describe(Sound(arousal: 5)), Is.EqualTo("124 BPM · Настроение не определено · С вокалом · Synth-pop, Electro"), "no mood is likely");
        Assert.That(SoundTexts.Describe(Sound() with { Styles = [new("Non-Music---Spoken Word", 0.04)] }), Does.EndWith("· Spoken Word"));
    }

    [TestCase(null, true, "done", "Звучание ещё не проанализировано", false)]
    [TestCase(null, false, "done", "Скачайте модель анализа звучания", true)]
    [TestCase(SoundState.TooShort, false, "done", "Слишком короткий для анализа звучания", false)]
    [TestCase(SoundState.Failed, true, "done", "Звучание не определено: файл не читается", false)]
    [TestCase(null, true, "unsupported", "Звучание не определено: файл не читается", false)]
    public void ATrackWithoutADescriptionSaysWhy(string? state, bool hasModel, string analysis, string text, bool needsModel) =>
        Assert.That(SoundTexts.Line(new(state), hasModel, analysis), Is.EqualTo((text, needsModel)));

    [Test]
    public async Task AFileWhoseSoundCannotBeReadCanBeCheckedAgain()
    {
        await using var rig = await SoundRig.CreateAsync();
        var item = await rig.AddAsync(1, analyzed: true);
        var source = new LibraryTrackSound(rig.Store, rig.Installer, rig);
        Assert.That((await source.GetAsync(item.TrackId!.Value, AnalysisState.Done))!.CanRetry, Is.False);
        rig.BeforeDecode = _ => throw new InvalidDataException();
        await rig.Sound.RunAsync(default);
        Assert.That((await source.GetAsync(item.TrackId!.Value, AnalysisState.Done))!.CanRetry, Is.True);

        rig.BeforeDecode = null;
        await rig.Analysis.CheckAgainAsync(item.FileId);
        await rig.Work.RunAsync(priority: true, default);

        Assert.That((await source.GetAsync(item.TrackId!.Value, AnalysisState.Done))!.Measurements, Does.Contain(new TrackInfoLine("Темп", "124 BPM")));
    }

    [AvaloniaTest]
    public async Task TheSheetShowsTheSoundAndLeadsToTheModel()
    {
        await using var rig = await SoundRig.CreateAsync(installed: false);
        var item = await rig.AddAsync(1, analyzed: true);
        var track = item.TrackId!.Value;
        var source = new LibraryTrackSound(rig.Store, rig.Installer, rig);
        using (var closed = rig.Server.Installer(mayDownload: false))
            Assert.That(await new LibraryTrackSound(rig.Store, closed, rig).GetAsync(track, AnalysisState.Done), Is.Null, "a build without the model says nothing");
        var details = await new ShellQueries(rig.Library.Database).GetTrackDetailsAsync(track);
        var info = TrackInfo.Build(details, null, LoudnessMode.Auto) with { TrackId = track, Sound = await source.GetAsync(track, AnalysisState.Done) };
        var opened = new List<NavRef>();
        var sheets = new SheetHost();
        var sheet = PlayerSheets.About(info, actions: new TrackSheetActions(target => opened.Add(target), null, null), sheets: sheets);
        var window = DesignTestApp.Show(sheets);
        try
        {
            sheets.Show(sheet);
            Dispatcher.UIThread.RunJobs();
            string? Text() => sheet.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "TrackSound").Text;
            Assert.That(Text(), Is.EqualTo("Скачайте модель анализа звучания"));
            var settings = sheet.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "OpenSoundSettings");
            Assert.That(AutomationProperties.GetName(settings), Is.EqualTo("Настройки"));

            await rig.Installer.DownloadAsync();
            await rig.Sound.RunAsync(default);
            var body = (PlayerSheets.AboutBody)sheet.Body.Content!;
            body.Update(info with { Sound = await source.GetAsync(track, AnalysisState.Done) });
            Dispatcher.UIThread.RunJobs();
            Assert.That(Text(), Is.EqualTo("Энергичное · С вокалом · Synth-pop, Electro"));
            Assert.That(sheet.GetVisualDescendants().OfType<Grid>().Select(AutomationProperties.GetName), Does.Contain("Темп: 124 BPM"));
            Assert.That(sheet.GetVisualDescendants().OfType<Button>().Select(b => b.Name), Does.Not.Contain("OpenSoundSettings"));

            // No steady beat, no likely mood, an energy in the middle: the sheet says so instead of leaving them out.
            await rig.Analysis.CheckAgainAsync(item.FileId);
            rig.Answer = (path, _) => SoundRig.Describe(path) with { Bpm = null, Arousal = 5 };
            await rig.Work.RunAsync(priority: true, default);
            body.Update(info with { Sound = await source.GetAsync(track, AnalysisState.Done) });
            Dispatcher.UIThread.RunJobs();
            Assert.That(Text(), Is.EqualTo("Темп не определён · Настроение не определено · С вокалом · Synth-pop, Electro"));

            settings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(opened, Is.EqualTo(new NavRef[] { new SettingsSoundRef() }));
        }
        finally { window.Close(); }
    }

    [Test]
    public void AllTwentyFourKeysHaveRussianNames()
    {
        string[] names = ["до", "до-диез", "ре", "ми-бемоль", "ми", "фа", "фа-диез", "соль", "ля-бемоль", "ля", "си-бемоль", "си"];
        for (var i = 0; i < names.Length; i++)
        {
            Assert.That(SoundTexts.KeyName(new(i, false, 1, 0, 0, 0)), Is.EqualTo(names[i] + " мажор"));
            Assert.That(SoundTexts.KeyName(new(i, true, 1, 0, 0, 0)), Is.EqualTo(names[i] + " минор"));
        }
    }

    [AvaloniaTest]
    public async Task KeyAndTempoAreIndependentAndReadableAtTwiceTheFontSize()
    {
        await using var rig = await SoundRig.CreateAsync();
        var item = await rig.AddAsync(1, imported: true);
        var track = item.TrackId!.Value;
        await rig.Work.RunAsync(priority: true, default);
        var source = new LibraryTrackSound(rig.Store, rig.Installer, rig);
        var details = await new ShellQueries(rig.Library.Database).GetTrackDetailsAsync(track);
        var info = TrackInfo.Build(details, null, LoudnessMode.Auto) with { TrackId = track, Sound = await source.GetAsync(track, AnalysisState.Done) };
        var sheets = new SheetHost();
        var sheet = PlayerSheets.About(info, sheets: sheets);
        var window = DesignTestApp.Show(sheets, font: new DesignControlTests.Font(2));
        try
        {
            sheets.Show(sheet);
            Dispatcher.UIThread.RunJobs();
            IEnumerable<Grid> Rows() => sheet.GetVisualDescendants().OfType<Grid>();
            foreach (var name in new[] { "Темп: 124 BPM", "Тональность: ля минор" })
            {
                var row = Rows().Single(r => AutomationProperties.GetName(r) == name);
                row.BringIntoView();
                Dispatcher.UIThread.RunJobs();
                foreach (var text in row.Children.OfType<TextBlock>())
                {
                    Assert.That(text.TextLayout.TextLines.Any(l => l.HasCollapsed), Is.False);
                    Assert.That(text.Bounds.Width, Is.LessThanOrEqualTo(row.Bounds.Width));
                }
            }

            var body = (PlayerSheets.AboutBody)sheet.Body.Content!;
            await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE track_transition SET key_confidence=0.49"));
            body.Update(info with { Sound = await source.GetAsync(track, AnalysisState.Done) });
            Dispatcher.UIThread.RunJobs();
            Assert.That(Rows().Select(AutomationProperties.GetName), Does.Contain("Темп: 124 BPM"));
            Assert.That(sheet.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text), Does.Not.Contain("Тональность"));

            await rig.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM track_vec; UPDATE track_transition SET key_confidence=0.5"));
            using var closed = rig.Server.Installer(mayDownload: false);
            var withoutModel = new LibraryTrackSound(rig.Store, closed, rig);
            body.Update(info with { Sound = await withoutModel.GetAsync(track, AnalysisState.Done) });
            Dispatcher.UIThread.RunJobs();
            Assert.That(Rows().Select(AutomationProperties.GetName), Does.Contain("Тональность: ля минор"));
            Assert.That(sheet.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text), Does.Not.Contain("Темп"));
        }
        finally { window.Close(); }
    }
}
