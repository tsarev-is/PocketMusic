using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Recommendations;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Tests.Recommendations;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Settings;

/// <summary>
/// The settings section «Рекомендации».
/// </summary>
public sealed class RecommendationSettingsViewTests
{
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly Window _window;

        internal Fixture(TasteRig rig, Func<RecommendationSettingsViewModel, Control> content)
        {
            Rig = rig;
            var playback = new CoordinatorPlayback();
            Messages = new SnackbarQueue(playback.Clock, new DesignBehaviorTests.Timeout());
            var actions = new RecommendationActions(rig.Reactions, rig.Exposures, rig.Session, rig.Settings, playback, Messages, NullLogger<RecommendationActions>.Instance);
            Model = new RecommendationSettingsViewModel(actions, new TasteReset(rig.Affinities, rig.Graph), Navigator, Messages);
            Sheets = new SheetHost { Page = content(Model) };
            _window = DesignTestApp.Show(Sheets);
            Pump();
        }

        internal TasteRig Rig { get; }

        internal SnackbarQueue Messages { get; }

        internal Navigation Navigator { get; } = new();

        internal RecommendationSettingsViewModel Model { get; }

        internal SheetHost Sheets { get; }

        internal static void Pump() => Dispatcher.UIThread.RunJobs();

        internal T Get<T>(string name) where T : Control => _window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

        internal SettingsRow Row(string name) => Get<SettingsRow>(name);

        internal void Open(string row) => Click((Button)Row(row).FocusTarget);

        internal static void Click(Button button)
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
        }

        internal void Click(string name) => Click(_window.GetVisualDescendants().OfType<Button>().Last(b => b.Name == name || AutomationProperties.GetName(b) == name));

        internal CheckBox Check(string label) => _window.GetVisualDescendants().OfType<CheckBox>().Single(c => AutomationProperties.GetName(c) == label);

        public async ValueTask DisposeAsync()
        {
            _window.Close();
            Messages.Dispose();
            await Rig.DisposeAsync();
        }
    }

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

    private static async Task<Fixture> GroupAsync() => new(await TasteRig.CreateAsync(), model => new ScrollViewer { Content = new RecommendationSettingsGroup(model) });

    [AvaloniaTest]
    public async Task TheSectionStandsInTheSettings()
    {
        await using var fixture = await GroupAsync();
        using var settings = new SettingsViewFixture(recommendations: fixture.Model);
        var window = DesignTestApp.Show(new RecommendationsSettingsView(settings.Model));
        try
        {
            Assert.That(window.GetVisualDescendants().OfType<RecommendationSettingsGroup>().Single().IsEffectivelyVisible, Is.True);
            Assert.That(window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Рекомендации" && AutomationProperties.GetHeadingLevel(t) == 1), Is.True);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task TheVoiceIsChosenFromTheFirstStateAndTheNextEditionsFollowIt()
    {
        // The descriptions came with a backup: this build cannot load a model, and the settings know nothing of the analysis.
        await using var fixture = await GroupAsync();
        var rig = fixture.Rig;
        List<long> sung = [], instrumental = [], unknown = [];
        for (var i = 0; i < 30; i++)
        {
            sung.Add(await rig.TrackAsync("Песня " + i, "Певец " + i % 8));
            await rig.SoundAsync(sung[^1], TasteRig.Near(0, i), voice: 0.9);
            instrumental.Add(await rig.TrackAsync("Пьеса " + i, "Пианист " + i % 8));
            await rig.SoundAsync(instrumental[^1], TasteRig.Near(1, i), voice: 0.05);
            unknown.Add(await rig.TrackAsync("Неизвестная " + i, "Некто " + i % 8));
        }

        var store = new EditionStore(rig.Library.Writer, rig.Library.Time);
        var service = new EditionService(rig.Library.Writer, store, rig.Affinities, rig.Graph, rig.Settings, rig.Library.Time, NullLogger<EditionService>.Instance, rig.Services, facets: rig.Facets);
        async Task<long[]> MadeAsync()
        {
            await rig.Library.Writer.ExecuteAsync(c => Core.Library.Data.Sql.Execute(c, "DELETE FROM generated_issue"));
            await service.RunDueAsync(ahead: true);
            return rig.Library.Read(c => Core.Library.Data.Sql.Query(c, "SELECT DISTINCT track_id FROM generated_issue_item WHERE track_id IS NOT NULL", r => r.GetInt64(0))).ToArray();
        }

        Assert.That(await MadeAsync(), Has.Some.Matches<long>(sung.Contains).And.Some.Matches<long>(instrumental.Contains));
        Assert.That(fixture.Model.Sound, Is.Null);
        Assert.That(fixture.Row("VoiceRow").IsEffectivelyVisible, Is.True);
        Assert.That(fixture.Row("VoiceRow").Value, Is.EqualTo("Любые"));
        fixture.Open("VoiceRow");
        fixture.Get<StackPanel>("VoiceChoices").Children.OfType<RadioButton>().ElementAt(2).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Fixture.Pump();
        Assert.That(fixture.Row("VoiceRow").Value, Is.EqualTo("Только инструментал"));

        Assert.That(await MadeAsync(), Has.None.Matches<long>(sung.Contains).And.Some.Matches<long>(instrumental.Contains).And.Some.Matches<long>(unknown.Contains));
        Assert.That((await rig.RadioAsync(90)).Any(sung.Contains), Is.False);
    }

    [AvaloniaTest]
    public async Task TheVoiceIsChosenInASheet()
    {
        await using var fixture = await GroupAsync();
        await fixture.Rig.Settings.SetAsync(RecommendationSettings.Voice, VoiceFilter.Vocal);
        Fixture.Pump();
        Assert.That(fixture.Row("VoiceRow").IsVisible, Is.True);
        Assert.That(fixture.Row("VoiceRow").Value, Is.EqualTo("Только с вокалом"));

        fixture.Open("VoiceRow");
        var options = fixture.Get<StackPanel>("VoiceChoices").Children.OfType<RadioButton>().ToArray();
        Assert.That(options.Select(AutomationProperties.GetName), Is.EqualTo(new[] { "Любые", "Только с вокалом", "Только инструментал" }));
        Assert.That(options.Select(o => o.IsChecked), Is.EqualTo(new bool?[] { false, true, false }));
        options[2].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Fixture.Pump();

        Assert.That(fixture.Model.Preferences.Voice, Is.EqualTo(VoiceFilter.Instrumental));
        Assert.That(fixture.Row("VoiceRow").Value, Is.EqualTo("Только инструментал"));
        Assert.That(fixture.Sheets.TryCloseTop(), Is.False, "the sheet closes with the choice");
    }

    [AvaloniaTest]
    public async Task TheTracksOfTheNetworkAreChosenUnderTheSlider()
    {
        await using var fixture = await GroupAsync();
        var row = fixture.Row("NetworkTracksRow");
        Assert.That(AutomationProperties.GetName(row.FocusTarget), Does.StartWith("Новое из сети, выбор, Wi-Fi и мобильные"));
        Assert.That(row.Description, Is.EqualTo("Треки, которых нет в коллекции, играют по сети. Наружу уходит только ID трека"));
        var rows = row.FindAncestorOfType<SettingsCard>()!.Children;
        Assert.That(rows.IndexOf(row), Is.EqualTo(rows.IndexOf(fixture.Row("NoveltyRow")) + 1));

        fixture.Open("NetworkTracksRow");
        var options = fixture.Get<StackPanel>("NetworkTrackChoices").Children.OfType<RadioButton>().ToArray();
        Assert.That(options.Select(AutomationProperties.GetName), Is.EqualTo(new[] { "Wi-Fi и мобильные", "Только Wi-Fi", "Выключено" }));
        options[2].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Fixture.Pump();

        Assert.That(row.Value, Is.EqualTo("Выключено"));
        Assert.That(fixture.Rig.Settings.Get(Core.NetworkTracks.NetworkTrackSettings.Mode), Is.EqualTo(Core.NetworkTracks.NetworkTrackMode.Off));
    }

    [AvaloniaTest]
    public async Task KeepingWhatWasPlayedTwiceIsOnUntilItIsSwitchedOff()
    {
        await using var fixture = await GroupAsync();
        var row = fixture.Row("KeepReplayedRow");
        Assert.That(row.IsOn, Is.True);

        fixture.Open("KeepReplayedRow");
        Fixture.Pump();

        Assert.That(row.IsOn, Is.False);
        Assert.That(fixture.Rig.Settings.Get(Core.NetworkTracks.NetworkTrackSettings.KeepRelistened), Is.False);
    }

    [AvaloniaTest]
    public async Task VersionsAndLanguagesAreChosenInSheets()
    {
        await using var fixture = await GroupAsync();
        Assert.That(fixture.Row("VersionsRow").Value, Is.EqualTo("Предлагать все"));
        Assert.That(fixture.Row("LanguagesRow").Value, Is.EqualTo("Все"));

        fixture.Open("VersionsRow");
        fixture.Check("Концертные").IsChecked = true;
        fixture.Check("Ремиксы").IsChecked = true;
        Fixture.Pump();
        Assert.That(fixture.Model.Preferences.ExcludedVersions, Is.EquivalentTo(new[] { "live", "remix" }));
        Assert.That(fixture.Row("VersionsRow").Value, Is.EqualTo("Концертные, Ремиксы"));
        fixture.Sheets.TryCloseTop();
        Fixture.Pump();

        fixture.Open("LanguagesRow");
        fixture.Check("Английский и другие на латинице").IsChecked = false;
        fixture.Check("Остальные").IsChecked = false;
        Fixture.Pump();
        Assert.That(fixture.Model.Preferences.Languages, Is.EquivalentTo(new[] { TrackLanguage.Russian }));
        Assert.That(fixture.Row("LanguagesRow").Value, Is.EqualTo("Русский"));
        fixture.Check("Английский и другие на латинице").IsChecked = true;
        fixture.Check("Остальные").IsChecked = true;
        Fixture.Pump();
        Assert.That(fixture.Model.Preferences.Languages, Is.Empty, "all of them is no filter");
    }

    [AvaloniaTest]
    public async Task TheSliderAndTheYearsAreSaved()
    {
        await using var fixture = await GroupAsync();
        Assert.That(fixture.Row("NoveltyRow").Value, Is.EqualTo("Знакомое\u00a070\u00a0%, новое\u00a030\u00a0%"));
        fixture.Open("NoveltyRow");
        fixture.Get<Slider>("NoveltySlider").Value = 80;
        Fixture.Pump();
        Assert.That(fixture.Row("NoveltyRow").Value, Is.EqualTo("Знакомое\u00a020\u00a0%, новое\u00a080\u00a0%"));
        fixture.Sheets.TryCloseTop();
        Fixture.Pump();

        fixture.Open("YearsRow");
        Assert.That(fixture.Get<TextBox>("YearFrom").IsFocused, Is.True);
        fixture.Get<TextBox>("YearFrom").Text = "2005";
        fixture.Get<TextBox>("YearTo").Text = "1990";
        fixture.Click("SaveYears");
        Assert.That(fixture.Model.Preferences.YearFrom, Is.Null, "a range the wrong way round is not saved");
        Assert.That(fixture.Sheets.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text?.StartsWith("Укажите годы", StringComparison.Ordinal) == true).IsVisible, Is.True);

        fixture.Get<TextBox>("YearFrom").Text = "1990";
        fixture.Get<TextBox>("YearTo").Text = "";
        fixture.Click("SaveYears");
        ShellHarness.PumpUntil(() => fixture.Row("YearsRow").Value == "с 1990");
        Assert.That((fixture.Model.Preferences.YearFrom, fixture.Model.Preferences.YearTo), Is.EqualTo(((int?)1990, (int?)null)));
    }

    [AvaloniaTest]
    public async Task TheProfileIsResetOnlyAfterTheQuestion()
    {
        await using var fixture = await GroupAsync();
        fixture.Open("ResetProfileRow");
        Assert.That(fixture.Sheets.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Сбросить профиль?"), Is.True);
        fixture.Click("CancelReset");
        Assert.That(fixture.Rig.Library.Read(AffinityStore.ResetAt), Is.Zero);

        fixture.Open("ResetProfileRow");
        fixture.Click("ConfirmReset");
        ShellHarness.PumpUntil(() => fixture.Messages.Current is not null);
        Assert.That(fixture.Messages.Current!.Text, Is.EqualTo("Профиль сброшен"));
        Assert.That(fixture.Rig.Library.Read(AffinityStore.ResetAt), Is.EqualTo(fixture.Rig.Now.ToUnixTimeMilliseconds()));
    }

    [AvaloniaTest]
    public async Task TheListOfNeverIsEmptyThenReturnsAnItem()
    {
        var rig = await TasteRig.CreateAsync();
        var track = await rig.TrackAsync("Песня", "Группа");
        await using var fixture = new Fixture(rig, model => new NeverListView(model));
        ShellHarness.PumpUntil(() => fixture.Model.Never is not null);
        string[] Texts() => fixture.Get<StackPanel>("NeverRows").GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").ToArray();
        Assert.That(Texts(), Is.SupersetOf(new[] { "Пока пусто", "Здесь будут исполнители, треки и стили, которые вы исключили" }));

        await rig.Reactions.NeverAsync((await rig.Reactions.TargetsAsync(track))!.Track, "test");
        ShellHarness.PumpUntil(() => fixture.Model.Never is { Count: 1 });
        Assert.That(Texts(), Is.SupersetOf(new[] { "Песня", "Трек · Группа" }));

        fixture.Click("Вернуть, Песня");
        ShellHarness.PumpUntil(() => fixture.Model.Never is { Count: 0 });
        Assert.That(Texts(), Has.Member("Пока пусто"));
        Assert.That(rig.Library.Count("SELECT count(*) FROM feedback"), Is.Zero);
    }

    [AvaloniaTest]
    public async Task TheRowOfNeverShowsTheCountAndOpensTheList()
    {
        var rig = await TasteRig.CreateAsync();
        await rig.Reactions.NeverAsync(new NeverTarget(FeedbackTargetType.Style, 0, "Шансон"), "test");
        await using var fixture = new Fixture(rig, model => new ScrollViewer { Content = new RecommendationSettingsGroup(model) });
        ShellHarness.PumpUntil(() => fixture.Row("NeverRow").Value == "1");
        Assert.That(fixture.Row("NeverRow").Value, Is.EqualTo("1"));

        fixture.Open("NeverRow");
        Assert.That(fixture.Navigator.Opened, Is.EqualTo(new NavRef[] { new NeverListRef() }));
    }
}
